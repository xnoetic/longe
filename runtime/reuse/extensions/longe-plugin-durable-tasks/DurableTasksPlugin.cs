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
        // #122：目录先于任何存储和文件操作核对，不合格就拒绝启动，什么都不建。
        var home = RequireAbsolute(_options.Home, nameof(DurableTaskPluginOptions.Home));
        var tasksDirectory = _options.TasksDirectory is null
            ? Path.Combine(home, "tasks")
            : RequireAbsolute(_options.TasksDirectory, nameof(DurableTaskPluginOptions.TasksDirectory));
        var hub = context.Require<IStorageHub>();
        // 复用批次：不接旧 Boot 的组合信息，组合来源只取显式选项。
        var composition = _options.Composition ?? "unknown";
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
        // Effect 提到 Provide 之前，保证先移除服务、等依赖插件拆完，
        // 最后才排空调度器、释放租约、关闭存储。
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
    /// 目录只取宿主显式传入的绝对路径，结果归一为规范绝对路径（#122，与 novel-core、novel-export 相同）。
    /// </summary>
    private static string RequireAbsolute(string? configured, string option)
    {
        // 复用批次：新产品不用 LONGE_HOME。回退到它或 ~/.longe 会把任务记录和 tasks/scheduler.lock
        // 建进旧产品的目录，两边的任务混在一起（D-1）；进程没有 HOME 时还会落到当前工作目录。
        // 空白和相对路径会跟着进程的当前工作目录走，一律拒绝；环境变量不展开。接入新宿主时由宿主传入。
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
        {
            throw new InvalidOperationException(
                $"durable-tasks requires an explicit absolute directory in DurableTaskPluginOptions.{option} "
                + "from the host; it does not fall back to LONGE_HOME or ~/.longe.");
        }

        return Path.GetFullPath(configured);
    }
}
