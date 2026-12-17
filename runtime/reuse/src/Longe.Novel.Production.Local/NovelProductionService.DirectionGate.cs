using Longe.Novel.Core;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 方向关卡的作者裁决（放行/否决）。与 outcome-unknown 的人工裁决同类：
/// 只有作者能拍板，放行绑定计划指纹且不重跑计划、不新增模型调用。
/// </summary>
/// <remarks>
/// <para>
/// 关卡记录（<see cref="NovelRecordKinds.DirectionGate"/>）是唯一权威：引擎在计划提交后写
/// <c>pending</c>，本服务用 CAS 把它改成 <c>approved</c>/<c>rejected</c>，与操作回执同一事务落盘。
/// 因此“放行记录已落、执行任务未建”的崩溃窗口可以用同一 requestId 重放补上，不会出现
/// 作者看到已放行、引擎却仍认为未放行的分叉。
/// </para>
/// <para>
/// 放行后不复用 <c>batch-resume</c> 的读集校验语义之外的东西：恢复本身就是新一代执行任务，
/// 计划步的进度与 memo 已在核心权威里，所以不会二次计费。
/// </para>
/// </remarks>
public sealed partial class NovelProductionService
{
    /// <inheritdoc />
    public async ValueTask<ProductionBatch> DecideDirectionGateAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        int chapter, string planFingerprint, DirectionGateDecision decision, string? note = null,
        CancellationToken cancellation = default)
    {
        // 关卡裁决是作者的判断：Agent/Task 请求必须在任何读、回执或状态写入之前失败。
        caller.RequireHuman(nameof(DecideDirectionGateAsync));
        ValidateGateRequest(requestId, chapter, planFingerprint, note);

        var action = decision == DirectionGateDecision.Approve ? "approve" : "reject";
        // 幂等指纹覆盖完整裁决载荷：同 requestId 换方向/换计划/换备注一律 409。
        var detail = NovelHash.CanonicalHash(new { chapter, planFingerprint, action, note });

        var observed = await ReadStateForActionAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        var batch = await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        RequireObservedState(batch, observed, "gate");
        if (await FindStateOperationAsync(caller, batch, requestId, "gate", detail, cancellation)
                .ConfigureAwait(false) is { } replayed)
        {
            // 同 requestId 同载荷重放：裁决本身已落盘（不重关、不重记），但要按裁决种类补齐
            // 它之后那一步——放行之后是续跑，否决之后是 abort 补发。否则“放行已落、续跑前崩溃”
            // 的窗口会把批次永久卡在 Paused，作者点同一请求也只能拿回一个不动的批次。
            return decision == DirectionGateDecision.Approve
                ? await ReplayApprovalAsync(requestId, caller, batch, chapter, cancellation)
                    .ConfigureAwait(false)
                : await ReplayRejectionAsync(caller, batch, replayed, cancellation).ConfigureAwait(false);
        }

        if (batch.HoldReason != ProductionHoldReason.GateRequired)
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"batch {batchId} is not waiting at a direction gate ({batch.HoldReason?.ToString() ?? "no hold"})");
        }

        var gate = await RequireOpenGateAsync(caller, batch, chapter, planFingerprint, cancellation)
            .ConfigureAwait(false);

        return decision == DirectionGateDecision.Approve
            ? await ApproveGateAsync(requestId, caller, batch, gate, detail, note, cancellation)
                .ConfigureAwait(false)
            : await RejectGateAsync(requestId, caller, batch, gate, detail, note, cancellation)
                .ConfigureAwait(false);
    }

    /// <summary>纯参数校验（重放也必须先过：不合法的载荷永远不是“已裁决”）。</summary>
    private static void ValidateGateRequest(string requestId, int chapter, string planFingerprint, string? note)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 256)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "requestId is required (max 256 chars)");
        }

        if (chapter < 1)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "chapter must be positive");
        }

        if (string.IsNullOrWhiteSpace(planFingerprint) || planFingerprint.Length > 128)
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest, "planFingerprint is required (max 128 chars)");
        }

        if (note is { Length: > 2048 })
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest, "note must be at most 2048 characters");
        }
    }

    /// <summary>读取批次当前未裁决的方向关卡（每批最多一个：引擎在首个关卡处就停下）。</summary>
    private async ValueTask<(NovelRecordView Record, NovelBatchEngine.DirectionGateBody Body)?>
        FindOpenDirectionGateAsync(
            NovelCaller caller, string bookId, string branchId, string batchId,
            CancellationToken cancellation)
    {
        var records = await QueryAllAsync(
            caller, bookId, branchId, NovelRecordKinds.DirectionGate, cancellation).ConfigureAwait(false);
        foreach (var record in records)
        {
            if (!record.RecordId.StartsWith($"{batchId}:gate:", StringComparison.Ordinal))
            {
                continue;
            }

            var body = BatchJson.FromJson<NovelBatchEngine.DirectionGateBody>(record.BodyJson);
            if (body is { IsPending: true })
            {
                return (record, body);
            }
        }

        return null;
    }

    /// <summary>关卡必须存在、且章号与计划指纹都与会话材料一致（否则客户端看到的是过期材料）。</summary>
    private async ValueTask<(NovelRecordView Record, NovelBatchEngine.DirectionGateBody Body)>
        RequireOpenGateAsync(
            NovelCaller caller, ProductionBatch batch, int chapter, string planFingerprint,
            CancellationToken cancellation)
    {
        var gate = await FindOpenDirectionGateAsync(
            caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation).ConfigureAwait(false);
        if (gate is not { } open)
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"batch {batch.BatchId} has no pending direction gate");
        }

        if (open.Body.Chapter != chapter)
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                $"batch {batch.BatchId} waits for a decision on ch{open.Body.Chapter}, not ch{chapter}");
        }

        if (!string.Equals(open.Body.PlanFingerprint, planFingerprint, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                $"the plan for ch{chapter} changed after this gate was opened; reload the batch");
        }

        return open;
    }

    /// <summary>
    /// 放行：把关卡记录 CAS 成 <c>approved</c>（绑定计划指纹与作者身份）并与操作回执同事务，
    /// 之后按新一代执行任务恢复。放行本身不产生模型调用，也不重跑计划步。
    /// </summary>
    private async ValueTask<ProductionBatch> ApproveGateAsync(
        string requestId, NovelCaller caller, ProductionBatch batch,
        (NovelRecordView Record, NovelBatchEngine.DirectionGateBody Body) gate, string detail,
        string? note, CancellationToken cancellation)
    {
        var receipt = new StateOperationReceipt(
            requestId, "gate", Fingerprint(caller, batch, "gate", detail), TaskId: null,
            TaskIds: batch.TaskIds.ToArray());
        var approved = new NovelBatchEngine.DirectionGateBody(
            batch.BatchId, gate.Body.Chapter, NovelBatchEngine.DirectionGateBody.Approved,
            gate.Body.Impact, gate.Body.Notes ?? [], gate.Body.PlanMemoKey, gate.Body.PlanFingerprint,
            caller.Actor.Id, note, DateTimeOffset.UtcNow.ToString("O"));
        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"gate-approve:{batch.BatchId}:{requestId}:{Guid.NewGuid():N}",
                batch.BookId, batch.BranchId,
                [
                    new NovelRecordChange(
                        NovelRecordKinds.Operation, OperationId(batch, requestId),
                        BatchJson.ToJson(receipt), CreateOnly: true),
                    new NovelRecordChange(
                        NovelRecordKinds.DirectionGate,
                        NovelIds.DirectionGateId(batch.BatchId, gate.Body.Chapter),
                        BatchJson.ToJson(approved), ExpectedRevision: gate.Record.Revision),
                ]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status != NovelCommitStatus.Committed)
        {
            // 只有“同一 requestId 已有原回执”才算重放成功；否则如实报告（含并发 CAS 输家）。
            var existing = await FindStateOperationAsync(
                caller, batch, requestId, "gate", detail, cancellation).ConfigureAwait(false);
            if (existing is null)
            {
                throw new NovelException(
                    result.Conflict?.Code ?? result.Denied?.Code ?? NovelErrorCodes.StaleRevision,
                    "direction gate approval was not recorded: " +
                    (result.Conflict?.Message ?? result.Denied?.Message ??
                        "another writer moved the batch; reload and retry"));
            }
        }

        // 放行 → 新一代执行任务（状态 Paused→Running 与 claim 由 Resume 原子发布）。
        // 读集在 Resume 里重新校验；校验失败时放行记录保留，作者可重取上下文后再继续。
        await ResumeBatchAsync($"{requestId}:resume", caller, batch.BookId, batch.BranchId,
            batch.BatchId, cancellation).ConfigureAwait(false);
        return await RequireBatchAsync(caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 放行重放：裁决记录已存在，只在“放行已落盘、续跑还没发生”的崩溃窗口里补续跑，
    /// 其余情况一律只如实返回当前批次。
    /// </summary>
    /// <remarks>
    /// 崩溃窗口的判据必须比“批次仍暂停”更窄——只看 <see cref="ProductionBatchState.Paused"/> 会把
    /// 两种与本次放行无关的暂停当成窗口：后续章节已经停在新关卡上等裁决（续跑会被
    /// <c>novel/gate-required</c> 拒绝，一次早已成功的放行重放反而报错），以及作者手动暂停
    /// （续跑分支当时只是靠 <c>{requestId}:resume</c> 的回执去重才没有真的续跑）。
    /// 因此这里要求四件事同时成立：批次暂停、暂停原因仍是方向关卡、当前没有任何待裁决关卡、
    /// 且本次请求那一章的关卡确实是 <c>approved</c>。
    /// </remarks>
    private async ValueTask<ProductionBatch> ReplayApprovalAsync(
        string requestId, NovelCaller caller, ProductionBatch batch, int chapter,
        CancellationToken cancellation)
    {
        if (await IsApprovalResumeWindowAsync(caller, batch, chapter, cancellation).ConfigureAwait(false))
        {
            await ResumeBatchAsync(
                $"{requestId}:resume", caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation)
                .ConfigureAwait(false);
        }

        return await RequireBatchAsync(caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>该请求是否正落在“放行已落盘、续跑未发生”的崩溃窗口里（判据见上）。</summary>
    private async ValueTask<bool> IsApprovalResumeWindowAsync(
        NovelCaller caller, ProductionBatch batch, int chapter, CancellationToken cancellation)
    {
        if (batch.State != ProductionBatchState.Paused ||
            batch.HoldReason != ProductionHoldReason.GateRequired)
        {
            return false;
        }

        // 后续章节已停下等新裁决：早先那次放行的重放不能抢跑，否则会被关卡守卫拒绝。
        if (await FindOpenDirectionGateAsync(
                caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation).ConfigureAwait(false)
            is not null)
        {
            return false;
        }

        var gate = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.DirectionGate,
            NovelIds.DirectionGateId(batch.BatchId, chapter),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        return gate is not null &&
            BatchJson.FromJson<NovelBatchEngine.DirectionGateBody>(gate.BodyJson)
                is { Status: NovelBatchEngine.DirectionGateBody.Approved };
    }

    /// <summary>
    /// 否决重放：状态与关卡都已在原事务里落定（Cancelled/rejected），只按原回执**冻结的**
    /// 任务清单补发 abort——与 <c>CancelBatchAsync</c> 的“先 fence 后 abort”同一条规则。
    /// </summary>
    private async ValueTask<ProductionBatch> ReplayRejectionAsync(
        NovelCaller caller, ProductionBatch batch, StateOperationReceipt replayed,
        CancellationToken cancellation)
    {
        await ApplyPendingAbortsAsync(replayed.FrozenTaskIds, "direction-gate-rejected", cancellation)
            .ConfigureAwait(false);
        return await RequireBatchAsync(caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 否决：关卡记录 CAS 成 <c>rejected</c>、批次置 Cancelled、操作回执三者同一事务，
    /// 之后按回执冻结的任务清单补发 abort。已成稿与成本账原样保留。
    /// </summary>
    private async ValueTask<ProductionBatch> RejectGateAsync(
        string requestId, NovelCaller caller, ProductionBatch batch,
        (NovelRecordView Record, NovelBatchEngine.DirectionGateBody Body) gate, string detail,
        string? note, CancellationToken cancellation)
    {
        var rejected = new NovelBatchEngine.DirectionGateBody(
            batch.BatchId, gate.Body.Chapter, NovelBatchEngine.DirectionGateBody.Rejected,
            gate.Body.Impact, gate.Body.Notes ?? [], gate.Body.PlanMemoKey, gate.Body.PlanFingerprint,
            caller.Actor.Id, note, DateTimeOffset.UtcNow.ToString("O"));
        var (_, receipt) = await ApplyStateOperationAsync(
            caller, batch, requestId, "gate", ProductionBatchState.Cancelled,
            hold: null, detail: detail,
            observed: await ReadStateForActionAsync(
                caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation).ConfigureAwait(false),
            expectedCurrent: ProductionBatchState.Paused,
            cancellation: cancellation,
            extra:
            [
                new NovelRecordChange(
                    NovelRecordKinds.DirectionGate,
                    NovelIds.DirectionGateId(batch.BatchId, gate.Body.Chapter),
                    BatchJson.ToJson(rejected), ExpectedRevision: gate.Record.Revision),
            ],
            stateDetail: $"direction-rejected:ch{gate.Body.Chapter}").ConfigureAwait(false);
        await ApplyPendingAbortsAsync(receipt.FrozenTaskIds, "direction-gate-rejected", cancellation)
            .ConfigureAwait(false);
        return await RequireBatchAsync(caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation)
            .ConfigureAwait(false);
    }
}
