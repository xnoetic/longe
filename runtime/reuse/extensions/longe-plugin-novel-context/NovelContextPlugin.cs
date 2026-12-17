using Cordis;
using Longe.DurableTasks;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Context;

namespace LongePlugins.NovelContext;

/// <summary>
/// novel-context 插件：在 novel-core 的权威存储之上提供
/// <see cref="INovelContextService"/>（上下文编译）与 <see cref="IBiographyProjectionService"/>
/// （人物小传异步派生），并向 <see cref="IDurableTaskRegistry"/> 注册 <c>longe.novel.projection</c> 定义。
/// </summary>
/// <remarks>
/// <para>
/// <b>依赖边界：</b>必需依赖是 <see cref="INovelStore"/>、<see cref="IStoryArchiveService"/>、
/// <see cref="INovelMaintenanceService"/>、<see cref="IDurableTasks"/>、<see cref="IDurableTaskRegistry"/>；
/// <see cref="ILlmClient"/> <b>不进</b> <see cref="Inject"/>：它在每次提取调用时经 <c>context.Get</c> 读取，
/// 缺失时派生显示 <c>novel/unavailable</c> 而不是让插件反复重启。
/// </para>
/// <para>
/// <b>注册顺序：</b>先把 durable 定义注册进 required 子 scope，再在同一子 scope 里提供两个服务——
/// 服务对外可见时定义必然已登记，不会出现“能建任务但定义没登记”的窗口。子 scope 回收时
/// 先摘服务、再撤销定义，并等待派生调度 drain。
/// </para>
/// </remarks>
public sealed class NovelContextPlugin : Plugin, IConfigurablePlugin
{
    private NovelContextOptions _options = new();

    /// <summary>默认构造。</summary>
    public NovelContextPlugin()
    {
    }

    /// <summary>显式配置构造（测试用）。</summary>
    /// <param name="options">配置。</param>
    internal NovelContextPlugin(NovelContextOptions? options)
        => _options = options ?? new NovelContextOptions();

    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject { get; } =
        [
            typeof(INovelStore),
            typeof(IStoryArchiveService),
            typeof(INovelMaintenanceService),
            typeof(IDurableTasks),
            typeof(IDurableTaskRegistry),
        ];

    /// <inheritdoc />
    public void AcceptConfig(object? config)
    {
        if (config is NovelContextOptions options)
        {
            options.Validate();
            _options = options;
        }
        else if (config is not null)
        {
            throw new ArgumentException(
                $"unexpected novel-context config type {config.GetType().FullName}", nameof(config));
        }
    }

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        _options.Validate();
        var store = context.Require<INovelStore>();
        var archive = context.Require<IStoryArchiveService>();
        var maintenance = context.Require<INovelMaintenanceService>();
        var tasks = context.Require<IDurableTasks>();

        // 配置与服务都按调用解析：宿主热更新配置或换 provider 后立刻生效。
        NovelContextOptions Options() => _options;
        var extractor = new LlmBiographyExtractor(() => context.Get<ILlmClient>(), Options);

        var definition = new NovelProjectionDefinition(store, archive, extractor, Options);
        var compiler = new NovelContextCompiler(store, archive, extractor, Options);

        async ValueTask RegisterAsync(Context child)
        {
            var registry = child.Require<IDurableTaskRegistry>();
            await registry.RegisterAsync(child, definition, child.Scope.Cancellation).ConfigureAwait(false);

            var projection = new BiographyProjectionService(
                store,
                archive,
                extractor,
                tasks,
                Options,
                message => child.Events.EmitContained(
                    LifecycleEvents.Error,
                    new InvalidOperationException(message),
                    "novel/projection-listener"));
            var subscription = maintenance.SubscribeAll((maintenanceEvent, token) =>
            {
                _ = token;
                projection.OnDocumentCommitted(maintenanceEvent);
                return ValueTask.CompletedTask;
            });
            // 卸载顺序：先退订（不再安排新派生），再 drain 已排队的调度。
            child.Effect(async () =>
            {
                subscription.Dispose();
                await projection.DisposeAsync().ConfigureAwait(false);
            });

            child.Provide<INovelContextService>(compiler);
            child.Provide<IBiographyProjectionService>(projection);
        }

        context.Plugin(From(RegisterAsync, typeof(IDurableTaskRegistry)));
    }
}
