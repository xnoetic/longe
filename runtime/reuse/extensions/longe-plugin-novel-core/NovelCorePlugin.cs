using Cordis;
using Longe.Novel.Core;

namespace LongePlugins.NovelCore;

/// <summary>
/// novel-core 插件：提供 <see cref="INovelStore"/> 与 <see cref="IStoryArchiveService"/> 的
/// 本地持久化实现（<see cref="LocalNovelStore"/>）。根目录由宿主经 <see cref="NovelCoreOptions.Root"/> 显式传入绝对路径，
/// 未配置、只有空白或是相对路径时拒绝启动。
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
        // 复用批次：不读旧 Boot 的 ProfileContext/BootPaths，也不回退到 LONGE_HOME 或 ~/.longe。
        // 旧注释已指出只读进程 env 会把作品写进用户全局目录、破坏隔离；接入新宿主前一律由宿主显式传入根目录。
        // #122：只收绝对路径，环境变量不展开；空白和相对路径会跟着进程的当前工作目录走，一律拒绝。
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
        {
            throw new InvalidOperationException(
                "novel-core requires an explicit absolute root directory (NovelCoreOptions.Root) from the host.");
        }

        return Path.GetFullPath(configured);
    }
}

/// <summary>novel-core 插件配置。</summary>
public sealed class NovelCoreOptions
{
    /// <summary>作品根目录；必须由宿主显式配置为绝对路径，没有缺省。空白或相对路径拒绝启动。</summary>
    public string? Root { get; init; }
}
