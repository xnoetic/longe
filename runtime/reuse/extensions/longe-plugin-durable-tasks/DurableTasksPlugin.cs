using Cordis;
using Longe.DurableTasks;
using Longe.LocalStorage;
using Longe.Storage;

namespace LongePlugins.DurableTasks;

/// <summary>
/// durable task 运行时核心插件（#652）：
/// 提供 <see cref="IDurableTasks"/> 门面、<see cref="IDurableTaskRegistry"/> 定义注册表，
/// 并驱动单主调度器
/// （<c>{home}/tasks/scheduler.lock</c> 的 owner-only 内核租约裁决主控）。
/// </summary>
[Inject(typeof(IStorageHub))]
public sealed class DurableTasksPlugin : Plugin, IConfigurablePlugin
{
    private DurableTaskPluginOptions _options = new() { Backend = "main" };

    /// <inheritdoc />
    public void AcceptConfig(object? config)
    {
        if (config is DurableTaskPluginOptions options)
        {
            _options = options;
        }
        else if (config is not null)
        {
            throw new ArgumentException(
                $"unexpected durable-tasks config type {config.GetType().FullName}",
                nameof(config));
        }
    }

    /// <summary>供测试直接构造。</summary>
    public DurableTasksPlugin()
    {
    }

    /// <summary>供测试直接构造。</summary>
    public DurableTasksPlugin(DurableTaskPluginOptions options)
        => _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.Backend);
        var hub = context.Require<IStorageHub>();
        // 复用批次：不接旧 Boot 的组合信息，组合来源只取显式选项。
        var composition = _options.Composition ?? "unknown";
        var home = ResolveHome(_options.Home);
        var authority = new DurableTaskAuthority(
            home,
            _options.Profile,
            composition,
            _options.Cwd,
            _options.IdentityRef);

        var tasksDomain = hub.Domain(
            "durable-tasks",
            new StorageDomainOptions<DurableTaskRecord>(
                _options.Backend,
                DurableTasksJsonContext.Default.DurableTaskRecord,
                version: 1,
                kind: StorageDomainKind.AuthoritativeRecords));
        var tombstonesDomain = hub.Domain(
            "durable-task-tombstones",
            new StorageDomainOptions<DurableTaskTombstone>(
                _options.Backend,
                DurableTasksJsonContext.Default.DurableTaskTombstone,
                version: 1,
                kind: StorageDomainKind.AuthoritativeRecords));
        // 宿主可在 mount 前提供逻辑任务 clock；认证、内核租约与操作排空时限保持各自真实时间。
        var clock = context.Get<TimeProvider>() ?? TimeProvider.System;
        var store = new DurableTaskStore(
            tasksDomain,
            tombstonesDomain,
            clock,
            hub.Changes,
            _options.RecordCache && _options.RecordCacheTtlMs != 0);
        var registry = new DurableTaskRegistryService();

        var tasksDirectory = _options.TasksDirectory is not null
            ? Path.GetFullPath(_options.TasksDirectory)
            : Path.Combine(home, "tasks");
        OwnerOnlyPath.EnsureDirectory(tasksDirectory);
        var scheduler = new DurableTaskScheduler(
            _options,
            authority,
            store,
            registry,
            context.Events,
            tasksDirectory, clock);
        var service = new DurableTaskService(
            store,
            registry,
            scheduler,
            authority, clock);

        // #994：scheduler/存储的释放必须排在服务移除与依赖插件拆卸之后——
        // Provide 也是 scope effect，LIFO 回收时后注册的先回收；把资源释放的
        // Effect 提到 Provide 之前，保证先回收 admission 子作用域、移除服务、
        // 等依赖插件拆完，最后才排空调度器、释放租约、关闭存储。
        context.Effect(async () =>
        {
            await scheduler.DisposeAsync().ConfigureAwait(false);
            // 等待在途的合并读取轮次结束后才释放 domain。
            await store.DisposeAsync().ConfigureAwait(false);
            await tombstonesDomain.DisposeAsync().ConfigureAwait(false);
            await tasksDomain.DisposeAsync().ConfigureAwait(false);
        });

        context.Provide<IDurableTasks>(service);
        context.Provide<IDurableTaskRegistry>(registry);
        // 管理视图/测试用具体类型：注册表快照与调度器主控状态经同实例服务暴露。
        context.Provide(registry);
        context.Provide(scheduler);

        // 复用批次：会话耐久准入服务依赖旧会话运行时，未迁入；ISessionDurableAdmission 契约原样保留。

        scheduler.Start();
    }

    /// <summary>
    /// home 解析：显式选项 &gt; <c>LONGE_HOME</c> &gt; <c>~/.longe</c>（与 Boot 的优先级一致），
    /// 结果归一为规范绝对路径。
    /// </summary>
    private static string ResolveHome(string? configured)
    {
        var candidate = configured
            ?? Environment.GetEnvironmentVariable("LONGE_HOME")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".longe");
        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(candidate));
    }
}
