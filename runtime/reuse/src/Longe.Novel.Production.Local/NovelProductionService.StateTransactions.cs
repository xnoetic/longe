using Longe.Novel.Core;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 纯业务状态操作（Approve/Pause/Cancel）的**单事务**回执与状态迁移。
/// </summary>
/// <remarks>
/// <para>
/// 旧实现先写操作回执、再单独写 batch-state：第二次 I/O 失败时回执已成功，
/// 同一 requestId 重放会直接返回旧状态，动作永远补不上。
/// </para>
/// <para>
/// 本 helper 把“状态操作回执”和“batch-state CAS”放进同一个 <c>AppendRecordsAsync</c> 事务：
/// 要么都生效，要么都不生效。回执写进既有的 <see cref="NovelRecordKinds.Operation"/> 记录
/// （与 Start/Resume/Resolve 共用同一 requestId 命名空间，不新增第二个命名空间），
/// 额外冻结**动作发生时的任务 id 清单**：重放只补清理这些原任务，绝不动后来 Resume 产生的新世代。
/// </para>
/// <para>
/// 本 feature 尚未发布，因此不迁移旧格式回执、也不在重放时“补写状态”：重放只按原回执返回，
/// 期间状态已被后续动作推进（例如 Pause 后 Resume）时保持新世代不变。
/// </para>
/// </remarks>
public sealed partial class NovelProductionService
{
    /// <summary>
    /// 一次状态动作入口读到的权威状态：用于 exact 绑定（记录修订而不是只比枚举），
    /// 挡住 ABA（Running A → Pause → Resume B → Running B）——旧动作不能拿 B 的修订去 CAS。
    /// </summary>
    internal sealed record ObservedState(
        NovelRecordView? Record,
        ProductionBatchState State,
        long Revision);

    /// <summary>入口处读取权威 batch-state 记录（一次），保留其记录与修订供 helper 作为 CAS 基准。</summary>
    /// <param name="caller">可信调用者。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="batchId">批次 id。</param>
    /// <param name="cancellation">取消。</param>
    private async ValueTask<ObservedState> ReadStateForActionAsync(
        NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelRecordKinds.BatchState,
            NovelIds.BatchStateId(batchId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        var state = record is null
            ? ProductionBatchState.Proposed
            : Enum.TryParse<ProductionBatchState>(
                BatchJson.FromJson<NovelBatchEngine.BatchStateBody>(record.BodyJson)?.State ?? "",
                out var parsed)
                ? parsed
                : ProductionBatchState.Proposed;
        return new ObservedState(record, state, record?.Revision ?? 0);
    }

    /// <summary>
    /// 入口处“状态记录 + 批次物化”两次读必须一致：不一致说明中间发生了别的状态动作
    /// （含 Pause/Resume 换代），本次动作不得用旧意图去操作新世代。
    /// </summary>
    /// <param name="batch">由 core 物化的批次（状态来自同一权威记录）。</param>
    /// <param name="observed">入口单独读取的权威状态。</param>
    /// <param name="operation">操作名（诊断用）。</param>
    private static void RequireObservedState(
        ProductionBatch batch, ObservedState observed, string operation)
    {
        if (observed.State != batch.State)
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                $"batch {batch.BatchId} moved from {observed.State} to {batch.State} before {operation}; retry");
        }
    }

    /// <summary>状态操作事务结果。</summary>
    private enum StateOperationOutcome
    {
        /// <summary>本次提交成功（回执 + 状态同时落盘）。</summary>
        Applied,

        /// <summary>同 requestId 同载荷重放：动作已在本 helper 的事务里完成。</summary>
        Replayed,
    }

    /// <summary>
    /// 状态操作回执：写入既有 <see cref="NovelRecordKinds.Operation"/> 的同一 RecordId，
    /// 保留通用字段（RequestId/Operation/Fingerprint/TaskId），另冻结动作发生时的任务 id 清单。
    /// Start/Resume/Resolve 读同一记录时按通用字段占用，因此跨类同 requestId 也只能有一个赢家。
    /// </summary>
    internal sealed record StateOperationReceipt(
        string RequestId,
        string Operation,
        string Fingerprint,
        string? TaskId,
        IReadOnlyList<string>? TaskIds)
    {
        /// <summary>冻结的任务 id 清单（未冻结时为空列表，调用方只能用于收尾，不参与状态决定）。</summary>
        public IReadOnlyList<string> FrozenTaskIds => TaskIds ?? [];
    }

    /// <summary>读取本 helper 的状态操作回执；指纹不一致抛 <c>novel/request-conflict</c>。</summary>
    private async ValueTask<StateOperationReceipt?> FindStateOperationAsync(
        NovelCaller caller, ProductionBatch batch, string requestId, string operation,
        string? detail, CancellationToken cancellation)
    {
        var expectedFingerprint = Fingerprint(caller, batch, operation, detail);
        var record = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.Operation,
            OperationId(batch, requestId), caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        // 与 Start/Resume/Resolve 共用同一个 requestId 命名空间：Operation 名与载荷指纹都必须对得上；
        // 否则该 requestId 已被别的动作占用（含旧通用回执，不做迁移）。
        var receipt = BatchJson.FromJson<StateOperationReceipt>(record.BodyJson);
        if (receipt is null)
        {
            throw new NovelException(NovelErrorCodes.Corrupt, "malformed operation receipt");
        }

        if (!string.Equals(receipt.Operation, operation, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"batch {batch.BatchId} requestId {requestId} was already used by operation '{receipt.Operation}'");
        }

        if (!string.Equals(receipt.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"batch {batch.BatchId} requestId {requestId} was already used for a different operation payload");
        }

        if (receipt.TaskIds is null)
        {
            // 通用回执（Start/Resume/Resolve）没有冻结任务清单：本 feature 不迁移旧格式。
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"batch {batch.BatchId} requestId {requestId} has no frozen task list; use a new requestId");
        }

        return receipt;
    }

    /// <summary>
    /// 在一个 core 事务里写入状态操作回执与 batch-state CAS；冲突时不重试、不接管新一代。
    /// </summary>
    /// <param name="caller">可信调用者。</param>
    /// <param name="batch">目标批次（只读快照）。</param>
    /// <param name="requestId">幂等键。</param>
    /// <param name="operation">操作名（approve/pause/cancel）。</param>
    /// <param name="state">目标状态。</param>
    /// <param name="hold">可选的暂停/阻塞原因。</param>
    /// <param name="detail">可选的明细。</param>
    /// <param name="observed">入口处读到并保留的权威状态（记录 + 枚举 + 记录修订）。</param>
    /// <param name="expectedCurrent">本次动作要求的当前状态（并发防护）。</param>
    /// <param name="cancellation">取消。</param>
    /// <param name="extra">与回执/状态同事务落盘的额外记录（如方向关卡的裁决记录）；调用方负责带上各自的 CAS 修订。</param>
    /// <param name="stateDetail">写进 batch-state 的明细（缺省用 <paramref name="detail"/>；与幂等指纹解耦）。</param>
    /// <returns>事务结果；重放时返回原回执（含冻结的任务 id）。</returns>
    private async ValueTask<(StateOperationOutcome Outcome, StateOperationReceipt Receipt)>
        ApplyStateOperationAsync(
            NovelCaller caller, ProductionBatch batch, string requestId, string operation,
            ProductionBatchState state, ProductionHoldReason? hold, string? detail,
            ObservedState observed, ProductionBatchState? expectedCurrent,
            CancellationToken cancellation,
            IReadOnlyList<NovelRecordChange>? extra = null, string? stateDetail = null)
    {
        var stateRecord = observed.Record;
        var currentState = observed.State;

        var frozenTaskIds = batch.TaskIds.ToArray();
        // 绑定调用方**本次验证过**的状态体：helper 重新读到的状态必须仍是它，
        // 否则说明中间发生了别的状态动作（含 pause/resume 换代），本次动作不越世代接管。
        if (!BatchStateMachine.CanTransition(currentState, state)
            || currentState != batch.State
            || (expectedCurrent is { } expected && currentState != expected))
        {
            // 状态已不是本次动作的前提：只接受“同一 requestId 的原回执”，绝不把后续世代改回去。
            var earlier = await FindStateOperationAsync(
                caller, batch, requestId, operation, detail, cancellation).ConfigureAwait(false);
            if (earlier is not null)
            {
                return (StateOperationOutcome.Replayed, earlier);
            }

            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"batch {batch.BatchId} is {currentState}; {operation} is not allowed");
        }

        var receipt = new StateOperationReceipt(
            requestId, operation, Fingerprint(caller, batch, operation, detail), TaskId: null,
            TaskIds: frozenTaskIds);
        var changes = new List<NovelRecordChange>
        {
            new(
                NovelRecordKinds.Operation, OperationId(batch, requestId),
                BatchJson.ToJson(receipt), CreateOnly: true),
            new(
                NovelRecordKinds.BatchState, NovelIds.BatchStateId(batch.BatchId),
                BatchJson.ToJson(new NovelBatchEngine.BatchStateBody(
                    batch.BatchId, state.ToString(), hold?.ToString(), stateDetail ?? detail)),
                ExpectedRevision: stateRecord?.Revision,
                // 状态记录不存在（Proposed）时必须是“仅创建”：不能盲写覆盖并发写入。
                CreateOnly: stateRecord is null),
        };
        if (extra is { Count: > 0 })
        {
            changes.AddRange(extra);
        }

        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"state-op:{operation}:{batch.BatchId}:{state}:" +
                $"{stateRecord?.Revision ?? -1}:{Guid.NewGuid():N}",
                batch.BookId, batch.BranchId,
                changes),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status == NovelCommitStatus.Committed)
        {
            return (StateOperationOutcome.Applied, receipt);
        }

        // 事务未提交：同 requestId 已先到 → 重放原回执；否则如实向上报告原因。
        var existing = await FindStateOperationAsync(
            caller, batch, requestId, operation, detail, cancellation).ConfigureAwait(false);
        if (existing is not null)
        {
            return (StateOperationOutcome.Replayed, existing);
        }

        // 写范围被拒绝（如 ScopeDenied）：这是真实授权拒绝，必须原样上抛，不能被降级成
        // “状态冲突，重试新 requestId”——那样调用方会以为只是并发竞争而无限重试。
        if (result.Status == NovelCommitStatus.ScopeDenied)
        {
            throw new NovelException(
                result.Denied?.Code ?? NovelErrorCodes.ScopeDenied,
                result.Denied?.Message ??
                $"write scope denied while applying {operation} on batch {batch.BatchId}");
        }

        // 其余未提交只剩 CAS 冲突（并发状态写赢家）：如实报 stale-revision，可换新 requestId 重试。
        throw new NovelException(
            NovelErrorCodes.StaleRevision,
            $"batch {batch.BatchId} state moved while applying {operation}; retry with a new requestId");
    }

    /// <summary>
    /// 状态 fence 已持久之后，对回执冻结的 durable 任务补发 abort（幂等）。
    /// </summary>
    /// <remarks>
    /// <paramref name="taskIds"/> 必须来自回执，而不是当前 <c>batch.TaskIds</c>：
    /// 重放旧的 Pause/Cancel 只能清理它当时针对的任务，不能取消后来 Resume 产生的新世代。
    /// </remarks>
    /// <param name="taskIds">动作发生时冻结的任务 id。</param>
    /// <param name="reason">abort 原因（user-pause / user-cancel）。</param>
    /// <param name="cancellation">取消。</param>
    private async ValueTask ApplyPendingAbortsAsync(
        IReadOnlyList<string> taskIds, string reason, CancellationToken cancellation)
    {
        if (_durableResolver() is not { } durableTasks)
        {
            return;
        }

        foreach (var taskId in taskIds)
        {
            try
            {
                await durableTasks.AbortAsync(taskId, reason, cancellation).ConfigureAwait(false);
            }
            catch (KeyNotFoundException)
            {
                // 任务从未创建或已过留存窗口：没有需要阻止的执行世代。
            }
        }
    }
}
