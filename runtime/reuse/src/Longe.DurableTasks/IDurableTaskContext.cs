using System.Text.Json;

namespace Longe.DurableTasks;

/// <summary>步骤处理函数返回的阶段裁决（#648 状态边界）。</summary>
/// <remarks>
/// 运行时在阶段返回后按以下顺序裁决：已持久化终态不再改变；等待/睡眠暂不继续但仍可被取消唤醒；
/// 未完成且 AbortRequested 时进入取消收尾；未捕获异常结算为 <c>terminal{faulted}</c>；
/// 检查点确有语义进展才进入下一阶段，仅更新时间/Revision 不算进展，否则 <c>task/no-progress</c>。
/// 本类型描述的是 commit 时的目标，由 <see cref="IDurableTaskContext.CommitAsync"/> 应用。
/// </remarks>
public abstract record DurableTaskStepResult
{
    private DurableTaskStepResult()
    {
    }

    /// <summary>推进到下一阶段检查点（检查点须构成语义进展）。</summary>
    public sealed record Advance(DurableTaskCheckpoint Checkpoint) : DurableTaskStepResult;

    /// <summary>
    /// 进入等待：<paramref name="Checkpoint"/> 须携带唤醒依据（如 UTC 唤醒时刻、
    /// 子任务等待清单）。可再叠加 <see cref="IDurableTaskContext.SleepUntilAsync"/>。
    /// </summary>
    public sealed record Waiting(DurableTaskCheckpoint Checkpoint, DurableTaskWait Wait) : DurableTaskStepResult;

    /// <summary>
    /// 进入 <c>completing{outcome}</c> 暂留态（有活跃子任务时结算前置）。
    /// <paramref name="Output"/> 为任意 JSON 的 detached 快照（实现方 Clone）。
    /// </summary>
    public sealed record Completing(DurableTaskOutcome Outcome, JsonElement? Output = null) : DurableTaskStepResult;

    /// <summary>直接结算终态（无活跃子任务约束时使用）。</summary>
    public sealed record Done(DurableTaskOutcome Outcome, JsonElement? Output = null) : DurableTaskStepResult;
}

/// <summary>
/// 处理函数拿到的运行时上下文面（#648）。每一代执行认领都拿新实例；
/// 旧世代（old generation）被隔离，严禁经此提交新阶段或启动新副作用——
/// 提交路径的 Revision/Etag/claim 核验是硬边界。
/// </summary>
public interface IDurableTaskContext
{
    /// <summary>当前任务 ID。</summary>
    string TaskId { get; }

    /// <summary>本世代的 claim generation；仅用于诊断与日志。</summary>
    long Generation { get; }

    /// <summary>
    /// 提交下一阶段、进入等待或终态。经 Revision/Etag 核验；
    /// 记录已被并发修改或本世代失效时抛 <see cref="DurableTaskConflictException"/>（<c>task/conflict</c>）。
    /// 未捕获异常与 AbortRequested 的裁决见规范文档「阶段返回后的裁决顺序」。
    /// </summary>
    ValueTask CommitAsync(DurableTaskStepResult next, CancellationToken cancellation = default);

    /// <summary>
    /// 在当前检查点上设置 UTC 唤醒时刻（<c>waiting{on: "time"}</c> 的底层基元）。
    /// 已过期时刻开机对账后立即就绪。
    /// </summary>
    ValueTask SleepUntilAsync(DateTimeOffset utcDateTime, CancellationToken cancellation = default);

    /// <summary>
    /// 异步先写者胜写入：<paramref name="key"/> 已存在时返回已存值（不改写）；
    /// 不存在时写入 <paramref name="candidateValue"/>。值可为任意 JSON（含对象/数组）；
    /// 传入与返回都是 detached 快照——落盘确认成功后才返回有效值，
    /// 返回前不得执行依赖该 memo 的副作用。
    /// </summary>
    ValueTask<JsonElement> MemoAsync(string key, JsonElement candidateValue, CancellationToken cancellation = default);

    /// <summary>
    /// 协作取消标记：取消只通知不强制；实际外部副作用（远程调用、已派生进程）
    /// 无法被托管代码强行终止，须由处理函数自行收尾。
    /// </summary>
    CancellationToken CancellationToken { get; }
}
