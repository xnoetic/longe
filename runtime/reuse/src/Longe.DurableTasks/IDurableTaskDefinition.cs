using System.Text.Json;

namespace Longe.DurableTasks;

/// <summary>
/// 任务定义：一种 <see cref="Kind"/> 的可恢复执行代码（#648）。
/// 定义是无副作用的词汇——<see cref="Initial"/> 是纯函数，不得执行副作用、不得触碰存储；
/// 所有外部副作用只能出现在 <see cref="RunAsync"/> 内，且遵守 effect sandwich
/// （先提交意图检查点 → 执行副作用 → 提交结果）。
/// </summary>
public interface IDurableTaskDefinition
{
    /// <summary>任务类别标识；与记录 <see cref="DurableTaskRecord.Kind"/> 匹配。</summary>
    string Kind { get; }

    /// <summary>定义版本号，与代码逻辑版本对应；同 kind 多版本按已登记的兼容/迁移关系选取。</summary>
    int Version { get; }

    /// <summary>
    /// 由不可变输入生成初始检查点。纯函数：不得执行副作用，不得触碰存储。
    /// <paramref name="input"/> 是 detached <see cref="JsonElement"/>，实现方不负责保留它。
    /// </summary>
    DurableTaskCheckpoint Initial(JsonElement input);

    /// <summary>
    /// 按检查点 <c>phase</c> 分派执行当前阶段。返回 <see cref="DurableTaskStepResult"/>
    /// 声明下一步意图，由运行时经 CAS 落盘；本方法自身不得直接写存储。
    /// 外部副作用只允许出现在两次提交之间（effect sandwich）。
    /// 返回但检查点与状态均无语义进展按 <c>task/no-progress</c> 裁决。
    /// </summary>
    ValueTask<DurableTaskStepResult> RunAsync(DurableTaskRecord task, IDurableTaskContext ctx);
}

/// <summary>
/// 可选协作取消能力：定义实现了本接口才拥有自定义收尾；
/// 未实现时运行时仍执行通用取消收尾（撤销本代调度、结算
/// <c>terminal{cancelled}</c>），不会因为没有本接口而跳过取消。
/// </summary>
public interface IDurableTaskAbortDefinition : IDurableTaskDefinition
{
    /// <summary>
    /// 收到 abort 时先运行本方法收尾（撤销本代调度、通知外部对端等），
    /// 随后通用取消收尾仍会发生。
    /// </summary>
    ValueTask AbortAsync(DurableTaskCheckpoint checkpoint, string? reason, CancellationToken cancellation = default);
}

/// <summary>
/// 取消收尾的结算裁决（<see cref="IDurableTaskAbortSettlement"/> 的返回）。
/// </summary>
public enum DurableTaskAbortDisposition
{
    /// <summary>
    /// 定义侧副作用已收敛（外部对端确认停止，或从未开始）：运行时可以结算终态。
    /// </summary>
    Settled,

    /// <summary>
    /// 结局未确认（外部对端仍在执行、或 wire 失败）：运行时必须保留记录可观察，
    /// 在后续扫描中再次调用 <see cref="IDurableTaskAbortSettlement.AbortAsync"/>，
    /// 直到定义侧报告 <see cref="Settled"/> 才结算终态。
    /// </summary>
    AwaitingPeer,
}

/// <summary>
/// 取消收尾的结算裁决结果：裁决 + 可选「供运行时持久化的更新检查点」。
/// </summary>
/// <remarks>
/// 检查点槽位供定义侧记录**已完成的决定性副作用**（例如「决定审计已写」标记），
/// 运行时会把它（而非旧检查点）随 <see cref="DurableTaskAbortDisposition.AwaitingPeer"/> 的
/// 停车一起 CAS 落盘，于是后续重试不再重复副作用（#1197：决定审计恰好一条）。
/// </remarks>
public sealed record DurableTaskAbortSettlement
{
    /// <summary>收尾裁决。</summary>
    public required DurableTaskAbortDisposition Disposition { get; init; }

    /// <summary>
    /// 停车时要换成此检查点（<c>null</c> = 保留原检查点）。仅在
    /// <see cref="DurableTaskAbortDisposition.AwaitingPeer"/> 时有意义。
    /// </summary>
    public DurableTaskCheckpoint? Checkpoint { get; init; }

    /// <summary>已收尾：运行时可以结算终态。</summary>
    public static DurableTaskAbortSettlement Settled { get; } = new()
    {
        Disposition = DurableTaskAbortDisposition.Settled,
    };

    /// <summary>未确认：运行时保留记录可观察并继续重试。</summary>
    /// <param name="checkpoint">随停车一起落盘的更新检查点。</param>
    public static DurableTaskAbortSettlement AwaitingPeer(DurableTaskCheckpoint? checkpoint = null)
        => new()
        {
            Disposition = DurableTaskAbortDisposition.AwaitingPeer,
            Checkpoint = checkpoint,
        };
}

/// <summary>
/// 可选「未确认终止的撤销结算」能力：<see cref="IDurableTaskAbortDefinition.AbortAsync"/> 只
/// 请求撤销，无法宣称外部对端已停止，运行时会在它返回后立即结算 <c>terminal{cancelled}</c>——
/// 于是「远端未确认停止」的任务被终态化，其配额与会话占用只能靠对账兜底。实现本接口的
/// 定义改为**报告**收尾裁决：<see cref="DurableTaskAbortDisposition.AwaitingPeer"/> 时运行时
/// 把记录停在可观察的 waiting 态（保留 abort 标记与检查点），每轮扫描重试本方法，直至
/// 外部对端确认停止后才释放资源并结算。同时实现 <see cref="IDurableTaskAbortDefinition"/> 时
/// 以本接口的裁决为准。
/// </summary>
public interface IDurableTaskAbortSettlement : IDurableTaskDefinition
{
    /// <summary>
    /// 请求撤销并报告收尾裁决（幂等：重复调用与首次调用等价，副作用按定义自行去重）。
    /// 抛异常表示结局未知（例如审计写失败）：运行时会按
    /// <see cref="DurableTaskAbortDisposition.AwaitingPeer"/> 处理而不是终态化。
    /// </summary>
    ValueTask<DurableTaskAbortSettlement> AbortAsync(
        DurableTaskCheckpoint checkpoint, string? reason, CancellationToken cancellation = default);
}

/// <summary>
/// 可选跨版本迁移能力：同 kind 的旧版本记录需要迁移时，
/// 只有定义实现了本接口才允许迁移；未实现即无兼容路径，
/// 该版本选择按「无迁移关系」处理。
/// </summary>
public interface IDurableTaskMigrationDefinition : IDurableTaskDefinition
{
    /// <summary>
    /// 把 <paramref name="fromVersion"/> 版本的旧检查点迁移为当前版本的检查点。
    /// 纯函数、无副作用；运行时以单记录 CAS 固化后才运行新版本，
    /// 失败抛 <see cref="DurableTaskException"/>（<c>task/migration-failed</c>）且原字节保留。
    /// </summary>
    ValueTask<DurableTaskCheckpoint> MigrateAsync(
        JsonElement input,
        DurableTaskCheckpoint checkpoint,
        int fromVersion,
        CancellationToken cancellation = default);
}

/// <summary>注册返回的撤销句柄（#648）。</summary>
/// <remarks>
/// 撤销分两步：先封闭新阶段准入（新认领/新阶段分派立即停止），
/// 再由 <see cref="IAsyncDisposable.DisposeAsync"/> 可等待地排空已认领阶段。
/// 不允许用同步 <see cref="IDisposable.Dispose"/> 阻塞异步回收。
/// 句柄一经 <see cref="IDurableTaskRegistry.RegisterAsync"/> 返回即绑定注册方的
/// <see cref="Cordis.Context"/> scope：该 scope 回收（卸载/HMR）时强制撤销注册，
/// 不依赖调用方记得 dispose。
/// </remarks>
public interface IDurableTaskRegistration : IAsyncDisposable
{
    /// <summary>已注册的任务类别。</summary>
    string Kind { get; }

    /// <summary>已注册的定义版本。</summary>
    int Version { get; }

    /// <summary>
    /// 是否已封闭新阶段准入。封闭后到 <see cref="IAsyncDisposable.DisposeAsync"/>
    /// 返回前，已认领阶段仍在排空。
    /// </summary>
    bool IsSealed { get; }
}

/// <summary>任务定义注册表（#648）。同 kind、同版本重复注册失败。</summary>
public interface IDurableTaskRegistry
{
    /// <summary>
    /// 在 <paramref name="owner"/> 的 EffectScope 上注册一个定义版本：
    /// 句柄立即挂进该 scope，scope 回收时强制撤销（先封闭准入、再异步排空已认领阶段）。
    /// 同 <see cref="IDurableTaskDefinition.Kind"/> + <see cref="IDurableTaskDefinition.Version"/>
    /// 重复注册立即失败。
    /// </summary>
    /// <param name="owner">注册方的 Cordis context；scope 即所有权边界，不另设字符串 owner。</param>
    /// <param name="definition">待注册的定义版本。</param>
    /// <param name="cancellation">协作取消。</param>
    ValueTask<IDurableTaskRegistration> RegisterAsync(
        Cordis.Context owner,
        IDurableTaskDefinition definition,
        CancellationToken cancellation = default);
}
