using Cordis;
using Longe.Novel.Core;

namespace LongePlugins.NovelCore;

/// <summary>
/// novel-core 插件：提供 <see cref="INovelStore"/> 与 <see cref="IStoryArchiveService"/> 的
/// 本地持久化实现（<see cref="LocalNovelStore"/>）。根目录缺省
/// <c>${LONGE_HOME:-~/.longe}/novels</c>。
/// </summary>
public sealed class NovelCorePlugin : Plugin, IConfigurablePlugin
{
    private NovelCoreOptions _options = new();

    /// <summary>默认构造。</summary>
    public NovelCorePlugin()
    {
    }

    /// <summary>显式配置构造（测试用）。</summary>
    /// <param name="options">配置。</param>
    /// <param name="hooks">故障注入钩子。</param>
    internal NovelCorePlugin(NovelCoreOptions? options, NovelStoreTestHooks? hooks = null)
    {
        _options = options ?? new NovelCoreOptions();
        _hooks = hooks;
    }

    private readonly NovelStoreTestHooks? _hooks;

    /// <inheritdoc />
    public void AcceptConfig(object? config)
    {
        if (config is NovelCoreOptions options)
        {
            _options = options;
        }
        else if (config is not null)
        {
            throw new ArgumentException(
                $"unexpected novel-core config type {config.GetType().FullName}", nameof(config));
        }
    }

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var root = ResolveRoot(context, _options.Root);
        // 订阅回调异常必须可见：不传 log 时本地存储只能退化为 Trace，宿主看不到派发失败。
        var store = new LocalNovelStore(
            root,
            _hooks,
            log: message => context.Events.EmitContained(
                LifecycleEvents.Error,
                new InvalidOperationException(message),
                "novel/store-listener"));
        store.Startup();
        // 先登记 store 清理：EffectScope 是 LIFO，先撤服务、等消费者拆卸（含在途调用 drain），
        // 最后才销毁 store。顺序颠倒会先关 store 再排空依赖。
        context.Effect(async () => await store.DisposeAsync().ConfigureAwait(false));
        context.Provide<INovelStore>(store);
        context.Provide<IStoryArchiveService>(store);
        context.Provide<INovelMaintenanceService>(store);
    }

    private static string ResolveRoot(Context context, string? configured)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
        }

        // 复用批次：不读旧 Boot 的 ProfileContext/BootPaths；接入新宿主时由宿主经 configured 传入根目录。
        // headless 无宿主事实时才按文档 env 缺省。
        var fallback = Environment.GetEnvironmentVariable("LONGE_HOME")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".longe");
        return Path.GetFullPath(Path.Combine(fallback, "novels"));
    }
}

/// <summary>novel-core 插件配置。</summary>
public sealed class NovelCoreOptions
{
    /// <summary>作品根目录；缺省 <c>${LONGE_HOME:-.longe}/novels</c>。</summary>
    public string? Root { get; init; }
}
