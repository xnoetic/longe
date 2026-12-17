using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 批次生产服务（#1049）。业务记录经 core 附属记录事务持久（scope/actor 全程传递）；
/// 批准/处置 outcome-unknown 仅限 Human；启动把已验证 caller 固化进 durable input，
/// 后台写入由引擎以批次合成 AI 身份执行；恢复不重写已提交产物、不重复外部计费。
/// </summary>
public sealed partial class NovelProductionService : INovelProductionService
{
    private readonly INovelStore _store;
    private readonly Func<IDurableTasks?> _durableResolver;
    private readonly Func<INovelGenerationModel?> _modelResolver;
    private readonly Func<NovelModelStatus> _statusProbe;
    private readonly Func<Review.INovelReviewService?> _reviewResolver;
    private readonly Func<Longe.Novel.Context.INovelContextService?> _contextResolver;
    private readonly Func<NovelBatchEngineAvailability?> _engineRegistryResolver;

    /// <summary>构造服务（resolver 逐调用求值，避免缓存已卸载服务）。</summary>
    public NovelProductionService(
        INovelStore store,
        Func<IDurableTasks?> durableResolver,
        Func<INovelGenerationModel?> modelResolver,
        Func<NovelModelStatus> statusProbe,
        Func<Review.INovelReviewService?> reviewResolver,
        Func<Longe.Novel.Context.INovelContextService?> contextResolver,
        Func<NovelBatchEngineAvailability?>? engineRegistryResolver = null)
    {
        _engineRegistryResolver = engineRegistryResolver ?? (() => null);
        _store = store;
        _durableResolver = durableResolver;
        _modelResolver = modelResolver;
        _statusProbe = statusProbe;
        _reviewResolver = reviewResolver;
        _contextResolver = contextResolver;
    }

    /// <inheritdoc />
    public NovelModelStatus ModelStatus => _statusProbe();

    /// <summary>构造批次引擎（durable registry 注册用；resolver 逐调用求值）。</summary>
    public NovelBatchEngine CreateEngine()
        => new(_store, _modelResolver, _statusProbe, _reviewResolver, _contextResolver);

    /// <inheritdoc />
    public async ValueTask<ProductionBatch> ProposeBatchAsync(
        string requestId, NovelCaller caller, BatchProposal proposal,
        CancellationToken cancellation = default)
    {
        proposal.Budget.Validated();
        // 批准前的基线指针：Proposal 时固定 Canon/Intent，Approve 时再核对没有改指。
        var proposalSnapshot = await _store.GetSnapshotAsync(
            proposal.BookId, proposal.BranchId, caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");
        var approvedBaselines = new NovelBaselineDependency(
            proposalSnapshot.CanonRevision, proposalSnapshot.IntentRevision);
        var batchId = $"batch-{NovelHash.Sha256Hex(requestId)[..12]}";
        var fingerprint = NovelHash.CanonicalHash(new
        {
            operation = "propose-batch",
            proposal.BookId,
            proposal.BranchId,
            proposal.ApprovedPlanRevision,
            proposal.ContractRevision,
            proposal.ReadSet,
            proposal.ChapterStart,
            proposal.ChapterEnd,
            proposal.Budget,
            proposal.StopConditions,
            proposal.SceneNodeId,
            proposal.PovEntityId,
            proposal.ContextTokenBudget,
            approvedBaselines,
            caller.Scope,
            caller.Actor,
        });
        var existing = await _store.GetRecordAsync(
            proposal.BookId, proposal.BranchId, NovelRecordKinds.Batch, batchId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (existing is not null)
        {
            var body = BatchJson.FromJson<NovelBatchEngine.BatchRecordBody>(existing.BodyJson);
            if (body is not null && !string.Equals(body.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"batch requestId {requestId} was already used with a different proposal");
            }

            return await GetBatchAsync(
                caller, proposal.BookId, proposal.BranchId, batchId, cancellation).ConfigureAwait(false);
        }

        var appended = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                requestId, proposal.BookId, proposal.BranchId,
                [new NovelRecordChange(
                    NovelRecordKinds.Batch, batchId,
                    BatchJson.ToJson(new NovelBatchEngine.BatchRecordBody(
                        proposal.ApprovedPlanRevision, proposal.ContractRevision, [.. proposal.ReadSet],
                        proposal.ChapterStart, proposal.ChapterEnd, proposal.Budget, proposal.StopConditions,
                        proposal.SceneNodeId, proposal.PovEntityId, proposal.ContextTokenBudget,
                        requestId, fingerprint, approvedBaselines)),
                    CreateOnly: true)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (appended.Status != NovelCommitStatus.Committed)
        {
            throw new NovelException(
                appended.Conflict?.Code ?? appended.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
                $"batch proposal rejected: {appended.Conflict?.Message ?? appended.Denied?.Message}");
        }

        return await GetBatchAsync(
            caller, proposal.BookId, proposal.BranchId, batchId, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ProductionBatch> ApproveBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default)
    {
        caller.RequireHuman(nameof(ApproveBatchAsync));
        // 先读权威状态（记录 + 修订）作为 CAS 基准，再物化批次：即使两步之间发生
        // Pause/Resume（ABA），CAS 用的仍是入口那一刻的修订，旧动作不会落到新世代。
        var observed = await ReadStateForActionAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        var batch = await GetBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        RequireObservedState(batch, observed, "approve");
        if (await FindStateOperationAsync(caller, batch, requestId, "approve", detail: null, cancellation)
                .ConfigureAwait(false) is not null)
        {
            // 同 requestId 重放：返回当前批次，不改写状态、不重复执行校验（Approve 没有 abort 收尾）。
            return batch;
        }

        if (!BatchStateMachine.CanAct(batch.State, BatchAction.Approve))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState, $"batch {batchId} is {batch.State}");
        }

        // 启动前校验：计划/契约 revision 仍当前、职业目录完整、模型服务真正可用。
        var model = _modelResolver();
        if (!_statusProbe().Available || model is null)
        {
            throw new NovelException(
                NovelProductionErrorCodes.LlmUnavailable,
                $"model service unavailable: {_statusProbe().Reason ?? "not-provisioned"}");
        }

        var snapshot = await _store.GetSnapshotAsync(
            batch.BookId, batch.BranchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");
        if (snapshot.DocumentRevisions.GetValueOrDefault(NovelIds.OutlineDocumentId) != batch.ApprovedPlanRevision)
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                $"plan revision changed: expected {batch.ApprovedPlanRevision}, " +
                $"current {snapshot.DocumentRevisions.GetValueOrDefault(NovelIds.OutlineDocumentId)}");
        }

        if (snapshot.IntentRevision?.Revision != batch.ContractRevision)
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                $"contract revision changed: expected {batch.ContractRevision}, " +
                $"current {snapshot.IntentRevision?.Revision}");
        }

        // 提案时固定的基线指针必须仍是当前指针：只换 pin（文档未改）也算失效。
        if (batch.ApprovedBaselines is { } approved &&
            (approved.Canon != snapshot.CanonRevision || approved.Intent != snapshot.IntentRevision))
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                "approved canon/intent baseline pointers changed since the batch was proposed");
        }

        foreach (var professionId in new[]
        {
            NovelProfessions.Coordinator, NovelProfessions.PlotArchitect, NovelProfessions.LeadWriter,
            NovelProfessions.Reviewer, NovelProfessions.ContinuityEditor, NovelProfessions.StyleEditor,
        })
        {
            if (NovelProfessions.Find(professionId) is null)
            {
                throw new NovelException(
                    NovelProductionErrorCodes.InvalidState, $"profession catalog missing: {professionId}");
            }
        }

        // 回执 + Approved 状态在同一 core 事务里提交：任一失败都不留“回执已成功”的半态。
        await ApplyStateOperationAsync(
            caller, batch, requestId, "approve", ProductionBatchState.Approved,
            hold: null, detail: null, observed, expectedCurrent: ProductionBatchState.Proposed,
            cancellation).ConfigureAwait(false);
        return await GetBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<string> StartBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default)
    {
        var batch = await GetBatchAsync(caller, bookId, branchId, batchId, cancellation).ConfigureAwait(false);
        if (await FindOperationAsync(caller, batch, requestId, "start", cancellation)
                .ConfigureAwait(false) is { TaskId.Length: > 0 } replay)
        {
            return replay.TaskId!;
        }

        if (!BatchStateMachine.CanAct(batch.State, BatchAction.Start))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState, $"batch {batchId} is {batch.State}");
        }

        // engine 未登记就不允许创建任务：否则会产生没有定义的 orphan 任务。
        if (_engineRegistryResolver() is not { } availability ||
            !string.Equals(availability.Kind, NovelTaskKinds.Batch, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.Unavailable,
                "novel batch engine is not registered with the durable task registry yet");
        }

        if (_durableResolver() is not { } durableTasks)
        {
            throw new NovelException(
                NovelErrorCodes.Unavailable, "durable task provider not provisioned");
        }

        if (!durableTasks.IsPrimary)
        {
            throw new NovelException(
                NovelErrorCodes.Unavailable, "host is not the primary scheduler for durable tasks");
        }

        // 先争执行权（单条 active-task 记录 CAS），再按预生成 id 幂等建任务：
        // 并发的第二个 Start 拿到赢家的 taskId，不会产生第二个会执行模型的 orphan 任务。
        var candidateTaskId = $"novel-batch-{NovelHash.Sha256Hex($"{batchId}:{requestId}")[..16]}";
        var startInput = new BatchJson.BatchInput(
            batchId, batch.BookId, batch.BranchId,
            caller.Scope.OwnerId, caller.Scope.AuthorityRef, caller.Scope.TenantId,
            caller.Scope.WorkspaceId,
            caller.Actor.Kind.ToString(), caller.Actor.Id);
        var taskId = await ClaimActiveTaskAsync(
            caller, batch, requestId, nextEpoch: false, candidateTaskId, startInput, null, cancellation)
            .ConfigureAwait(false);
        // durable input 固化已验证调用域与来源 actor；后台写入一律 AI 身份（引擎侧）。
        await durableTasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = NovelTaskKinds.Batch,
            TaskId = taskId,
            Input = BatchJson.ToElement(new BatchJson.BatchInput(
                batchId, batch.BookId, batch.BranchId,
                caller.Scope.OwnerId, caller.Scope.AuthorityRef, caller.Scope.TenantId,
                caller.Scope.WorkspaceId,
                caller.Actor.Kind.ToString(), caller.Actor.Id)),
            RequestId = requestId,
            Producer = "novel.production",
        }, cancellation).ConfigureAwait(false);
        await RecordOperationAsync(
            caller, batch, requestId, "start", cancellation, taskId: taskId).ConfigureAwait(false);
        await SetStateAsync(
            caller, batch, $"{requestId}:running", ProductionBatchState.Running,
            expectedCurrent: ProductionBatchState.Approved).ConfigureAwait(false);
        return taskId;
    }

    /// <inheritdoc />
    public async ValueTask<ProductionBatch> GetBatchAsync(
        NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default)
    {
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelRecordKinds.Batch, batchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"batch {batchId} not found");
        return await MaterializeAsync(caller, bookId, branchId, record.BodyJson, batchId, cancellation)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ProductionBatch> PauseBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default)
    {
        var observed = await ReadStateForActionAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        var batch = await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        RequireObservedState(batch, observed, "pause");
        if (await FindStateOperationAsync(caller, batch, requestId, "pause", "user-request", cancellation)
                .ConfigureAwait(false) is { } replayed)
        {
            // 重放只补清理该动作当时冻结的任务；状态已被后续 Resume 推进时绝不改回 Paused。
            await ApplyPendingAbortsAsync(replayed.FrozenTaskIds, "user-pause", cancellation)
                .ConfigureAwait(false);
            return await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
                .ConfigureAwait(false);
        }

        if (!BatchStateMachine.CanAct(batch.State, BatchAction.Pause))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState, $"batch {batchId} is {batch.State}");
        }

        // 先做“回执 + Paused”单事务 fence；abort 在 fence 之后，且只用回执冻结的原任务。
        var (_, receipt) = await ApplyStateOperationAsync(
            caller, batch, requestId, "pause", ProductionBatchState.Paused,
            hold: null, detail: "user-request", observed,
            expectedCurrent: ProductionBatchState.Running,
            cancellation).ConfigureAwait(false);
        await ApplyPendingAbortsAsync(receipt.FrozenTaskIds, "user-pause", cancellation)
            .ConfigureAwait(false);
        return await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<string> ResumeBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default)
    {
        // 入口就把权威状态记录（含 revision）固定下来：之后的所有判断与 CAS 都只用这一代，
        // 绝不在窗口里重读“更新的 Pause”——那会让一个在 p2 之前发出的旧 Resume 覆盖 p2。
        var entryState = await ReadStateForActionAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        var batch = await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation).ConfigureAwait(false);
        RequireObservedState(batch, entryState, "resume");
        // 方向关卡未裁定前不得恢复：继续创作会直接进入正文起草，绕过作者的放行。
        // 只能走 batch-gate（放行后它自己按新一代任务恢复）。
        if (await FindOpenDirectionGateAsync(caller, bookId, branchId, batchId, cancellation)
                .ConfigureAwait(false) is { Body.Chapter: var gatedChapter })
        {
            throw new NovelException(
                NovelProductionErrorCodes.GateRequired,
                $"batch {batchId} waits for the author's direction decision on ch{gatedChapter}; " +
                "approve or reject it first (batch-gate)");
        }
        if (await FindOperationAsync(caller, batch, requestId, "resume", cancellation)
                .ConfigureAwait(false) is { TaskId.Length: > 0 } resumed)
        {
            // 回执可能早于 durable 实际创建（claim 已发布、创建失败/进程退出）：先按冻结身份
            // 幂等补建，确认任务真的存在后再返回，绝不直接返回一个可能不存在的 id。
            var durableForReplay = _durableResolver()
                ?? throw new NovelException(NovelErrorCodes.Unavailable, "durable task provider not provisioned");
            var replayIdentity = await ResolveTaskIdentityAsync(caller, batch, resumed.TaskId!, cancellation)
                .ConfigureAwait(false);
            return await EnsureResumeTaskCreatedAsync(
                caller, batch, replayIdentity, durableForReplay, cancellation).ConfigureAwait(false);
        }

        // 同一次暂停的并发 Resume：赢家已把状态推进到 Running，输家应拿回赢家的任务，
        // 而不是报 invalid-state（那会让客户端以为需要人工收拾）。
        var durableTasks = _durableResolver()
            ?? throw new NovelException(NovelErrorCodes.Unavailable, "durable task provider not provisioned");
        if (!BatchStateMachine.CanAct(batch.State, BatchAction.Resume))
        {
            // 并发的第二个 Resume 看到的是赢家已经推进出来的 Running：只能返回**同一世代**的
            // claim 任务（active 可能还没换，绝不能把上一代任务交回去）；终态报 invalid-state。
            if (batch.State == ProductionBatchState.Running)
            {
                // 已在跑：从权威 active 记录取冻结的执行身份（claim 键/epoch/input 都在里面），
                // 幂等补建 durable 任务；不按 stateRevision 反推，也不重新 claim active。
                var runningIdentity = await LoadActiveTaskIdentityAsync(caller, batch, cancellation)
                    .ConfigureAwait(false);
                var runningTask = await EnsureResumeTaskCreatedAsync(
                    caller, batch, runningIdentity, durableTasks, cancellation).ConfigureAwait(false);
                await RecordOperationAsync(
                    caller, batch, requestId, "resume", cancellation, taskId: runningTask).ConfigureAwait(false);
                return runningTask;
            }

            throw new NovelException(
                NovelProductionErrorCodes.InvalidState, $"batch {batchId} is {batch.State}");
        }

        // 恢复校验新的 readset：作者已改依赖则拒绝，提示重取上下文/计划。
        // 期望值 = 提案修订，但本批自己写过的文档以自身最新提交为准（写完全纲不算 stale）。
        var snapshot = await _store.GetSnapshotAsync(
            batch.BookId, batch.BranchId, caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");
        var written = await LoadWrittenRevisionsAsync(
            caller, batch.BookId, batch.BranchId, batch.BatchId, cancellation).ConfigureAwait(false);
        foreach (var entry in batch.ReadSet)
        {
            if (!snapshot.DocumentRevisions.TryGetValue(entry.DocumentId, out var current))
            {
                throw new NovelException(
                    NovelErrorCodes.ReadSetChanged,
                    $"document {entry.DocumentId} is missing from the branch; re-plan before resume");
            }

            var expected = written.TryGetValue(entry.DocumentId, out var own) ? own : entry.Revision;
            if (current != expected)
            {
                throw new NovelException(
                    NovelErrorCodes.StaleRevision,
                    $"document {entry.DocumentId} moved to r{current}; re-plan before resume");
            }
        }

        // engine 未登记就不允许创建任务：否则会产生没有定义的 orphan 任务。
        if (_engineRegistryResolver() is not { } availability ||
            !string.Equals(availability.Kind, NovelTaskKinds.Batch, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.Unavailable,
                "novel batch engine is not registered with the durable task registry yet");
        }

        // 恢复 = 新一代执行：**暂停世代的 claim + Paused→Running 状态 + active 换代**在同一个 core
        // 事务里发布（各自带 CAS：状态用暂停记录的 revision，active 用 active 记录自己的 revision）。
        // 这样赢家身份一次发布到位，不存在「Running 已落、active 未换」的中间态；
        // 世代的权威身份是**暂停状态记录的 revision**（claim 键），不需要从当前 stateRevision 反推
        // ——引擎每写一次 inflight/正文都会重写 Running 状态并递增 revision。
        // 只用入口读到的那一代记录：窗口里出现的更新 Pause（p2）不属于本次恢复，不能被它接管。
        var stateRecord = entryState.Record;
        var currentState = entryState.State.ToString();
        if (!string.Equals(currentState, ProductionBatchState.Paused.ToString(), StringComparison.Ordinal))
        {
            if (string.Equals(currentState, ProductionBatchState.Running.ToString(), StringComparison.Ordinal))
            {
                // 已经在跑：执行任务身份只能来自**权威 active 记录**里冻结的 claim/input，
                // 不能按 stateRevision 反推（引擎会不断改写 Running 状态），也不能拿上一代 active。
                var runningIdentity = await LoadActiveTaskIdentityAsync(caller, batch, cancellation)
                    .ConfigureAwait(false);
                var runningTask = await EnsureResumeTaskCreatedAsync(
                    caller, batch, runningIdentity, durableTasks, cancellation).ConfigureAwait(false);
                await RecordOperationAsync(
                    caller, batch, requestId, "resume", cancellation, taskId: runningTask)
                    .ConfigureAwait(false);
                return runningTask;
            }

            // 终态（Cancelled/Completed）等：按契约报 invalid-state，并且不写任何回执。
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState, $"batch {batchId} is {currentState}");
        }

        if (stateRecord is null)
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"batch {batchId} has no state record; resume was not claimed");
        }

        var epochKey = stateRecord.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var candidateTaskId = $"novel-batch-{NovelHash.Sha256Hex($"{batchId}:resume:{requestId}")[..16]}";
        // 冻结创建身份：之后（崩溃窗重试/别的调用者重放）一律用这份 input 建同一个 durable 任务。
        var frozenInput = new BatchJson.BatchInput(
            batchId, batch.BookId, batch.BranchId,
            caller.Scope.OwnerId, caller.Scope.AuthorityRef, caller.Scope.TenantId,
            caller.Scope.WorkspaceId,
            caller.Actor.Kind.ToString(), caller.Actor.Id);
        var activeRecord = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask,
            NovelIds.ActiveTaskId(batch.BatchId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        var activeBody = activeRecord is null ? null : BatchJson.FromJson<BatchTaskBody>(activeRecord.BodyJson);
        var nextEpoch = (activeBody?.Epoch ?? 0) + 1;
        var claimed = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"resume-claim:{batchId}:{epochKey}:{Guid.NewGuid():N}",
                batch.BookId, batch.BranchId,
                [
                    new NovelRecordChange(
                        NovelRecordKinds.BatchTask, NovelIds.ResumeClaimId(batchId, epochKey),
                        BatchJson.ToJson(new BatchTaskBody(candidateTaskId, requestId, nextEpoch, epochKey, frozenInput)),
                        CreateOnly: true),
                    new NovelRecordChange(
                        NovelRecordKinds.BatchState, NovelIds.BatchStateId(batch.BatchId),
                        BatchJson.ToJson(new NovelBatchEngine.BatchStateBody(
                            batch.BatchId, ProductionBatchState.Running.ToString(), null, null)),
                        ExpectedRevision: stateRecord.Revision),
                    new NovelRecordChange(
                        NovelRecordKinds.BatchTask, NovelIds.ActiveTaskId(batch.BatchId),
                        BatchJson.ToJson(new BatchTaskBody(candidateTaskId, requestId, nextEpoch, epochKey, frozenInput)),
                        ExpectedRevision: activeRecord?.Revision,
                        CreateOnly: activeRecord is null),
                    // 回执与 claim/state/active 同事务占用（与 Approve/Pause/Cancel 共用一个
                    // Operation 记录命名空间）：同一个 requestId 不能先被别的动作占走回执。
                    new NovelRecordChange(
                        NovelRecordKinds.Operation, OperationId(batch, requestId),
                        BatchJson.ToJson(new OperationBody(
                            requestId, "resume", Fingerprint(caller, batch, "resume", null), candidateTaskId)),
                        CreateOnly: true),
                ]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (claimed.Status != NovelCommitStatus.Committed)
        {
            var existingOperation = await FindOperationAsync(caller, batch, requestId, "resume", cancellation)
                .ConfigureAwait(false);
            if (existingOperation is { TaskId.Length: > 0 } sameRequest)
            {
                var sameIdentity = await ResolveTaskIdentityAsync(caller, batch, sameRequest.TaskId!, cancellation)
                    .ConfigureAwait(false);
                return await EnsureResumeTaskCreatedAsync(
                    caller, batch, sameIdentity, durableTasks, cancellation).ConfigureAwait(false);
            }

            // 输家：读回**这次暂停世代**的 claim 记录，用其中冻结的身份幂等补建同一个任务。
            var winnerClaim = await _store.GetRecordAsync(
                batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask,
                NovelIds.ResumeClaimId(batchId, epochKey), caller.Scope, caller.Actor, cancellation)
                .ConfigureAwait(false);
            var winnerBody = winnerClaim is null ? null : BatchJson.FromJson<BatchTaskBody>(winnerClaim.BodyJson);
            if (winnerBody is null || string.IsNullOrEmpty(winnerBody.TaskId))
            {
                // 这一代暂停**没有**赢家 claim：说明状态在我们读取之后被别的动作改过
                // （Cancel，或 Resume(y)+Pause(p2) 这样的 ABA），本次恢复的 CAS 基准已过期。
                // 绝不重读新记录接管新暂停，交给调用方重新读取后再决定。
                throw new NovelException(
                    NovelErrorCodes.StaleRevision,
                    $"batch {batchId} moved while resuming paused generation r{epochKey}; " +
                    "re-read the batch before resuming again");
            }

            // 同世代的赢家 claim 只说明“那一刻有人先恢复了”。必须确认这一代**现在仍在执行**：
            // 若赢家随后又被 Pause(p2)/Cancel 挡住，把它的任务当作“恢复成功”交回去就是撒谎。
            var stateNowRecord = await _store.GetRecordAsync(
                batch.BookId, batch.BranchId, NovelRecordKinds.BatchState,
                NovelIds.BatchStateId(batch.BatchId), caller.Scope, caller.Actor, cancellation)
                .ConfigureAwait(false);
            var stateNow = stateNowRecord is null
                ? null
                : BatchJson.FromJson<NovelBatchEngine.BatchStateBody>(stateNowRecord.BodyJson)?.State;
            var activeNowRecord = await _store.GetRecordAsync(
                batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask,
                NovelIds.ActiveTaskId(batch.BatchId), caller.Scope, caller.Actor, cancellation)
                .ConfigureAwait(false);
            var activeNow = activeNowRecord is null
                ? null
                : BatchJson.FromJson<BatchTaskBody>(activeNowRecord.BodyJson);
            if (!string.Equals(stateNow, ProductionBatchState.Running.ToString(), StringComparison.Ordinal) ||
                activeNow is null ||
                !string.Equals(activeNow.ClaimKey, epochKey, StringComparison.Ordinal) ||
                !string.Equals(activeNow.TaskId, winnerBody.TaskId, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.StaleRevision,
                    $"batch {batchId} paused generation r{epochKey} is no longer running; " +
                    "re-read the batch before resuming again");
            }

            var winnerTask = await EnsureResumeTaskCreatedAsync(
                caller, batch, ToIdentity(winnerBody), durableTasks, cancellation).ConfigureAwait(false);
            await RecordOperationAsync(
                caller, batch, requestId, "resume", cancellation, taskId: winnerTask)
                .ConfigureAwait(false);
            return winnerTask;
        }

        var winnerIdentity = new ResumeTaskIdentity(candidateTaskId, requestId, frozenInput);
        return await EnsureResumeTaskCreatedAsync(
            caller, batch, winnerIdentity, durableTasks, cancellation).ConfigureAwait(false);
    }

    /// <summary>恢复任务的冻结创建身份（TaskId + 创建 requestId + 冻结的调用域/actor）。</summary>
    private sealed record ResumeTaskIdentity(string TaskId, string RequestId, BatchJson.BatchInput Input);

    private static ResumeTaskIdentity ToIdentity(BatchTaskBody body)
        => new(body.TaskId, body.RequestId, body.Input
            ?? throw new NovelException(
                NovelErrorCodes.Unavailable,
                $"claim record {body.TaskId} has no frozen creation input; retry after the winner completes"));

    /// <summary>
    /// 按已知 TaskId 找它的冻结创建身份：先看权威 active 记录，再查同书的 claim 记录。
    /// 找不到就 fail closed（宁可让调用方稍后重试，也不返回一个身份不明的任务 id）。
    /// </summary>
    private async ValueTask<ResumeTaskIdentity> ResolveTaskIdentityAsync(
        NovelCaller caller, ProductionBatch batch, string taskId, CancellationToken cancellation)
    {
        var active = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask,
            NovelIds.ActiveTaskId(batch.BatchId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        var activeBody = active is null ? null : BatchJson.FromJson<BatchTaskBody>(active.BodyJson);
        if (activeBody is not null && string.Equals(activeBody.TaskId, taskId, StringComparison.Ordinal))
        {
            return ToIdentity(activeBody);
        }

        var claims = await _store.QueryRecordsAsync(
            new NovelRecordQuery(batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask, 200),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        foreach (var record in claims)
        {
            var body = BatchJson.FromJson<BatchTaskBody>(record.BodyJson);
            if (body is not null && string.Equals(body.TaskId, taskId, StringComparison.Ordinal))
            {
                return ToIdentity(body);
            }
        }

        throw new NovelException(
            NovelErrorCodes.Unavailable,
            $"resume receipt {taskId} has no persisted creation identity yet; retry shortly");
    }

    /// <summary>权威 active 记录里的执行任务身份（含冻结创建输入）。</summary>
    private async ValueTask<ResumeTaskIdentity> LoadActiveTaskIdentityAsync(
        NovelCaller caller, ProductionBatch batch, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask,
            NovelIds.ActiveTaskId(batch.BatchId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        var body = record is null ? null : BatchJson.FromJson<BatchTaskBody>(record.BodyJson);
        return body is { TaskId.Length: > 0 }
            ? ToIdentity(body)
            : throw new NovelException(
                NovelErrorCodes.Unavailable,
                $"batch {batch.BatchId} has no active execution task; retry shortly");
    }

    /// <summary>
    /// 用**冻结的创建身份**幂等补建 durable 任务（同一 TaskId + 同一 requestId + 同一 input）。
    /// 崩溃窗（claim/状态/active 已发布但创建失败）与并发输家都走这一条路径；
    /// 绝不在这里重新 claim active 换代，否则迟到的旧恢复会把新世代的 active 夺回。
    /// </summary>
    private async ValueTask<string> EnsureResumeTaskCreatedAsync(
        NovelCaller caller, ProductionBatch batch, ResumeTaskIdentity identity,
        IDurableTasks durableTasks, CancellationToken cancellation)
    {
        await durableTasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = NovelTaskKinds.Batch,
            TaskId = identity.TaskId,
            Input = BatchJson.ToElement(identity.Input),
            RequestId = identity.RequestId,
            Producer = "novel.production",
        }, cancellation).ConfigureAwait(false);
        return identity.TaskId;
    }

    /// <inheritdoc />
    public async ValueTask<ProductionBatch> CancelBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default)
    {
        // 取消是终态（与批准、结局裁定同类），只归作者：Agent 请求必须在任何读、回执、
        // durable abort 或状态写入之前就失败，不留任何痕迹。
        caller.RequireHuman(nameof(CancelBatchAsync));
        var observed = await ReadStateForActionAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        var batch = await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        RequireObservedState(batch, observed, "cancel");
        if (await FindStateOperationAsync(caller, batch, requestId, "cancel", "user-cancel", cancellation)
                .ConfigureAwait(false) is { } replayed)
        {
            await ApplyPendingAbortsAsync(replayed.FrozenTaskIds, "user-cancel", cancellation)
                .ConfigureAwait(false);
            return await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
                .ConfigureAwait(false);
        }

        if (!BatchStateMachine.CanAct(batch.State, BatchAction.Cancel))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState, $"batch {batchId} is {batch.State}");
        }

        // 回执 + Cancelled 原子提交；abort 在状态 fence 之后，只用回执冻结的原任务。
        var (_, receipt) = await ApplyStateOperationAsync(
            caller, batch, requestId, "cancel", ProductionBatchState.Cancelled,
            hold: null, detail: "user-cancel", observed,
            expectedCurrent: observed.State,
            cancellation).ConfigureAwait(false);
        await ApplyPendingAbortsAsync(receipt.FrozenTaskIds, "user-cancel", cancellation)
            .ConfigureAwait(false);
        return await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ProductionBatch> ResolveUnknownOutcomeAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        string memoKey, UnknownOutcomeResolution resolution, UnknownOutcomeAdoption? adoption = null,
        CancellationToken cancellation = default)
    {
        caller.RequireHuman(nameof(ResolveUnknownOutcomeAsync));
        var batch = await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation).ConfigureAwait(false);

        // 1) 先把请求归一成可哈希的处置决定（纯参数校验，不读批次状态）：
        //    重放必须能过，且指纹**覆盖完整 adopt 载荷**——同 requestId 换真实结果必须拒绝，
        //    否则作者会以为换上了新结果，实际服务端仍用旧结果。
        var action = resolution switch
        {
            UnknownOutcomeResolution.SkipStep => "skip",
            UnknownOutcomeResolution.RetryConfirmedUnbilled => "retry-confirmed-unbilled",
            UnknownOutcomeResolution.AdoptResult => "adopt",
            _ => throw new NovelException(NovelErrorCodes.InvalidRequest, "unknown resolution"),
        };
        string? adoptedResult = null;
        if (resolution == UnknownOutcomeResolution.AdoptResult)
        {
            if (adoption is null)
            {
                throw new NovelException(
                    NovelErrorCodes.InvalidRequest, "adopt resolution requires the actual provider result");
            }

            if (!string.Equals(adoption.MemoKey, memoKey, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.InvalidRequest,
                    $"adoption memoKey '{adoption.MemoKey}' does not match pending '{memoKey}'");
            }

            NovelBatchEngine.ValidateAdoptedResult(memoKey, adoption.ResultJson);
            adoptedResult = adoption.ResultJson;
        }
        else if (adoption is not null)
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                $"resolution '{action}' must not carry an adoption payload; forge-free contract");
        }

        var resolveDetail = NovelHash.CanonicalHash(new { memoKey, action, adoptedResult });
        if (await FindOperationAsync(caller, batch, requestId, "resolve", cancellation, resolveDetail)
                .ConfigureAwait(false) is not null)
        {
            // 同 requestId 同载荷重放：只读当前批次，不写任何状态。
            // 期间可能已经出现了**另一次**未知调用（新的 pending + 新的 hold），
            // 重放旧裁决绝不能把那次待核对清掉。
            return batch;
        }

        if (!BatchStateMachine.CanAct(batch.State, BatchAction.Resolve))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState, $"batch {batchId} is {batch.State}");
        }

        if (batch.HoldReason != ProductionHoldReason.OutcomeUnknown)
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"batch is blocked by {batch.HoldReason}, not outcome-unknown");
        }

        // 只允许处置服务端登记的真实待核对调用：不从文案解析、不接受非当前 memoKey。
        if (batch.PendingUnknownCall is null ||
            !string.Equals(batch.PendingUnknownCall.MemoKey, memoKey, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                $"memoKey '{memoKey}' is not the batch's pending unknown call; " +
                $"current is '{batch.PendingUnknownCall?.MemoKey ?? "<none>"}'");
        }

        // 2) 裁决记录 + 操作回执 + 状态 CAS 在**同一个 core 事务**里：要么三者都落盘，
        //    要么一个都不落。失败不再“先记成功再推进状态”，也就不会出现重放撞上 Blocked 卡死。
        //    状态写成 Paused 且 HoldReason = null（核对完成后作者应能直接继续创作）。
        var stateRecordId = NovelIds.BatchStateId(batchId);
        var stateRecord = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.BatchState, stateRecordId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);

        // 这份记录正是我们 CAS 的基准：必须以**它的 body**复核 Resolve 仍然允许，而不是只看
        // 之前 RequireBatch 读到的旧视图。否则 Cancel/Pause 恰好落在两读之间时，我们会用赢家的
        // 新 revision 把自己的 Paused/无 hold 写上去，覆盖赢家。
        var stateBody = stateRecord is null
            ? null
            : BatchJson.FromJson<NovelBatchEngine.BatchStateBody>(stateRecord.BodyJson);
        var stateAllowed =
            string.Equals(stateBody?.State, ProductionBatchState.Blocked.ToString(), StringComparison.Ordinal) &&
            string.Equals(stateBody?.HoldReason, ProductionHoldReason.OutcomeUnknown.ToString(), StringComparison.Ordinal);
        if (!stateAllowed)
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"batch {batchId} is no longer blocked on an unknown outcome " +
                $"({stateBody?.State ?? "<none>"}/{stateBody?.HoldReason ?? "<none>"}); resolve was not applied");
        }

        // 待核对调用的边界也必须与这次裁决一致：重新读一次批次视图，防止两读之间
        // 出现了新的 pending unknown call 或状态已经改变（此时同样不写）。
        var current = await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation)
            .ConfigureAwait(false);
        if (current.State != ProductionBatchState.Blocked ||
            current.HoldReason != ProductionHoldReason.OutcomeUnknown ||
            current.PendingUnknownCall is null ||
            !string.Equals(current.PendingUnknownCall.MemoKey, memoKey, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"batch {batchId} pending unknown call changed while resolving ({current.State}/" +
                $"{current.HoldReason}/{current.PendingUnknownCall?.MemoKey ?? "<none>"}); resolve was not applied");
        }

        var resolutionBody = BatchJson.ToJson(new NovelBatchEngine.ResolutionBody(action, memoKey, adoptedResult));
        var operationFingerprint = Fingerprint(caller, batch, "resolve", resolveDetail);
        var append = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{requestId}:resolve:{stateRecord?.Revision ?? 0}:{Guid.NewGuid():N}",
                batch.BookId, batch.BranchId,
                [
                    new NovelRecordChange(
                        NovelRecordKinds.LlmResolution, NovelIds.ResolutionId(batchId, memoKey),
                        resolutionBody, CreateOnly: true),
                    new NovelRecordChange(
                        NovelRecordKinds.Operation, OperationId(batch, requestId),
                        BatchJson.ToJson(new OperationBody(requestId, "resolve", operationFingerprint, null)),
                        CreateOnly: true),
                    new NovelRecordChange(
                        NovelRecordKinds.BatchState, stateRecordId,
                        BatchJson.ToJson(new NovelBatchEngine.BatchStateBody(
                            batchId, ProductionBatchState.Paused.ToString(), null,
                            $"resolved {memoKey}; ready to resume")),
                        ExpectedRevision: stateRecord?.Revision),
                ]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (append.Status == NovelCommitStatus.Committed)
        {
            return await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation).ConfigureAwait(false);
        }

        // 3) 事务失败：只有「同一 requestId 同载荷已被并发请求提交」才算幂等成功；
        //    并发 Pause/Cancel 赢家、别的载荷占用同一 requestId 一律显式失败，绝不推进状态。
        if (await FindOperationAsync(caller, batch, requestId, "resolve", cancellation, resolveDetail)
                .ConfigureAwait(false) is not null)
        {
            return await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation).ConfigureAwait(false);
        }

        // 拒绝（ScopeDenied）不是并发冲突：原样上抛授权失败码，调用方换 requestId 重试也不会成功，
        // 不能把它降级成 stale-revision 让人以为“再试一次就好”。
        if (append.Denied is { } denied)
        {
            throw new NovelException(denied.Code, denied.Message);
        }

        throw new NovelException(
            append.Conflict?.Code ?? NovelErrorCodes.StaleRevision,
            $"resolve of batch {batchId} was not applied: " +
            (append.Conflict?.Message ?? "concurrent writer changed the batch state"));
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ChapterBrief>> GetBriefsAsync(
        NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default)
    {
        var batch = await RequireBatchAsync(caller, bookId, branchId, batchId, cancellation).ConfigureAwait(false);
        var records = await _store.QueryRecordsAsync(
            new NovelRecordQuery(batch.BookId, batch.BranchId, NovelRecordKinds.ChapterBrief, Limit: 500),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var briefs = new List<ChapterBrief>();
        foreach (var record in records)
        {
            if (record.RecordId.StartsWith($"{batchId}:ch", StringComparison.Ordinal))
            {
                briefs.Add(BatchJson.FromJson<ChapterBrief>(record.BodyJson) ??
                    throw new NovelException(NovelErrorCodes.Corrupt, "malformed brief record"));
            }
        }

        return briefs.OrderBy(item => item.ChapterNumber).ToArray();
    }

    private async ValueTask<ProductionBatch> RequireBatchAsync(
        NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelRecordKinds.Batch, batchId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            throw new NovelException(NovelErrorCodes.NotFound, $"batch {batchId} not found");
        }

        return await MaterializeAsync(caller, bookId, branchId, record.BodyJson, batchId, cancellation)
            .ConfigureAwait(false);
    }

    private async ValueTask<ProductionBatch> MaterializeAsync(
        NovelCaller caller, string bookId, string branchId, string bodyJson, string batchId,
        CancellationToken cancellation)
    {
        var body = BatchJson.FromJson<NovelBatchEngine.BatchRecordBody>(bodyJson)
            ?? throw new NovelException(NovelErrorCodes.Corrupt, $"batch record {batchId} is malformed");
        ProductionBatchState state = ProductionBatchState.Proposed;
        ProductionHoldReason? hold = null;
        string? holdDetail = null;
        var spend = 0;
        var stateRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelRecordKinds.BatchState, NovelIds.BatchStateId(batchId),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (stateRecord is not null)
        {
            var stateBody = BatchJson.FromJson<NovelBatchEngine.BatchStateBody>(stateRecord.BodyJson);
            if (stateBody is not null &&
                Enum.TryParse<ProductionBatchState>(stateBody.State, out var parsed))
            {
                state = parsed;
                hold = Enum.TryParse<ProductionHoldReason>(stateBody.HoldReason ?? "", out var holdParsed)
                    ? holdParsed : null;
                holdDetail = stateBody.Detail;
            }
        }

        var progress = await QueryAllAsync(
            caller, bookId, branchId, NovelRecordKinds.Progress, cancellation).ConfigureAwait(false);
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in progress)
        {
            if (!item.RecordId.StartsWith($"{batchId}:", StringComparison.Ordinal))
            {
                continue;
            }

            var progressBody = BatchJson.FromJson<NovelBatchEngine.ProgressBody>(item.BodyJson);
            if (progressBody is not null)
            {
                spend += progressBody.SpendDelta;
                done.Add($"{progressBody.Chapter}:{progressBody.Step}");
            }
        }

        // 待处置的 outcome-unknown 调用：in-flight 意图存在、该步骤未完成、也没有人工裁决。
        PendingUnknownCall? pending = null;
        if (state == ProductionBatchState.Blocked || hold == ProductionHoldReason.OutcomeUnknown)
        {
            var inflight = await QueryAllAsync(
                caller, bookId, branchId, NovelRecordKinds.Inflight, cancellation).ConfigureAwait(false);
            var resolutions = await QueryAllAsync(
                caller, bookId, branchId, NovelRecordKinds.LlmResolution, cancellation).ConfigureAwait(false);
            foreach (var item in inflight)
            {
                if (!item.RecordId.StartsWith($"{batchId}:", StringComparison.Ordinal))
                {
                    continue;
                }

                var intent = BatchJson.FromJson<NovelBatchEngine.InflightBody>(item.BodyJson);
                if (intent is null || done.Contains($"{intent.Chapter}:{intent.Step}"))
                {
                    continue;
                }

                if (resolutions.Any(record => record.RecordId ==
                    NovelIds.ResolutionId(batchId, intent.MemoKey)))
                {
                    continue;
                }

                pending = new PendingUnknownCall(
                    intent.MemoKey, batchId, intent.DisplayName, intent.RequestFingerprint);
                break;
            }
        }

        var taskRecords = await QueryAllAsync(
            caller, bookId, branchId, NovelRecordKinds.BatchTask, cancellation).ConfigureAwait(false);
        var taskIds = taskRecords
            .Where(item => item.RecordId.StartsWith($"{batchId}:", StringComparison.Ordinal))
            .Select(item => BatchJson.FromJson<BatchTaskBody>(item.BodyJson)?.TaskId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToArray();

        // 待裁决的方向关卡：只有真实存在 pending 记录时才向 UI 暴露（不从 hold 文案反推）。
        PendingDirectionGate? pendingDirectionGate = null;
        if (hold == ProductionHoldReason.GateRequired)
        {
            var gateRecords = await QueryAllAsync(
                caller, bookId, branchId, NovelRecordKinds.DirectionGate, cancellation).ConfigureAwait(false);
            foreach (var item in gateRecords)
            {
                if (!item.RecordId.StartsWith($"{batchId}:gate:", StringComparison.Ordinal))
                {
                    continue;
                }

                var gateBody = BatchJson.FromJson<NovelBatchEngine.DirectionGateBody>(item.BodyJson);
                if (gateBody is not { IsPending: true })
                {
                    continue;
                }

                pendingDirectionGate = new PendingDirectionGate(
                    gateBody.Chapter,
                    Enum.TryParse<PlanDirectionImpact>(gateBody.Impact, out var impact)
                        ? impact
                        : PlanDirectionImpact.Major,
                    gateBody.PlanMemoKey,
                    gateBody.PlanFingerprint,
                    gateBody.Notes ?? []);
                break;
            }
        }

        return new ProductionBatch(
            batchId, bookId, branchId,
            body.PlanRevision, body.ContractRevision, body.ReadSet ?? [],
            body.ChapterStart, body.ChapterEnd, body.Budget, body.StopConditions,
            state, taskIds, new BatchSpend(spend), hold, holdDetail, pending,
            body.SceneNodeId, body.PovEntityId, body.ContextTokenBudget, body.Baselines,
            pendingDirectionGate);
    }

    /// <summary>
    /// active/claim 记录体：执行任务身份 + **冻结的创建身份**（requestId、恢复世代键与创建时的
    /// 调用域/actor）。崩溃窗重试必须用这份冻结输入补建 durable 任务，不能拿后来调用者的 actor。
    /// </summary>
    internal sealed record BatchTaskBody(
        string TaskId,
        string RequestId,
        long Epoch = 1,
        string? ClaimKey = null,
        BatchJson.BatchInput? Input = null);

    internal sealed record OperationBody(
        string RequestId, string Operation, string Fingerprint, string? TaskId);

    /// <summary>
    /// 操作幂等门（读）：同 requestId 同载荷返回既有回执（不因状态已推进而报错），
    /// 异载荷 <see cref="NovelErrorCodes.RequestConflict"/>。
    /// </summary>
    private async ValueTask<OperationBody?> FindOperationAsync(
        NovelCaller caller, ProductionBatch batch, string requestId, string operation,
        CancellationToken cancellation, string? detail = null)
    {
        var record = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.Operation, OperationId(batch, requestId),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        var body = BatchJson.FromJson<OperationBody>(record.BodyJson);
        if (body is not null &&
            !string.Equals(body.Fingerprint, Fingerprint(caller, batch, operation, detail),
                StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"batch {batch.BatchId} requestId {requestId} was already used for a different operation");
        }

        return body;
    }

    private async ValueTask RecordOperationAsync(
        NovelCaller caller, ProductionBatch batch, string requestId, string operation,
        CancellationToken cancellation, string? taskId = null, string? detail = null)
    {
        var recordId = OperationId(batch, requestId);
        var fingerprint = Fingerprint(caller, batch, operation, detail);
        var appended = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"op:{operation}:{batch.BatchId}:{requestId}:{Guid.NewGuid():N}",
                batch.BookId, batch.BranchId,
                [new NovelRecordChange(
                    NovelRecordKinds.Operation, recordId,
                    BatchJson.ToJson(new OperationBody(requestId, operation, fingerprint, taskId)),
                    CreateOnly: true)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (appended.Status == NovelCommitStatus.Committed)
        {
            return;
        }

        // 并发同载荷：只有**确实读到同指纹回执**才算成功；读不到（null 或别的载荷）必须把
        // 原始冲突/拒绝抛出去，不能当成功继续推进状态。
        var existing = await FindOperationAsync(caller, batch, requestId, operation, cancellation, detail)
            .ConfigureAwait(false);
        if (existing is not null &&
            string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }

        throw new NovelException(
            appended.Conflict?.Code ?? appended.Denied?.Code ?? NovelErrorCodes.RequestConflict,
            $"operation {operation} for requestId {requestId} was not recorded: " +
            (appended.Conflict?.Message ?? appended.Denied?.Message ?? "another writer holds this requestId"));
    }

    private static string OperationId(ProductionBatch batch, string requestId)
        => $"{batch.BatchId}:op:{requestId}";

    private static string Fingerprint(
        NovelCaller caller, ProductionBatch batch, string operation, string? detail)
        => NovelHash.CanonicalHash(new
        {
            operation,
            batch.BookId,
            batch.BranchId,
            batch.BatchId,
            detail,
            caller.Scope,
            caller.Actor,
        });
    /// <summary>
    /// 活跃执行任务登记：同一批次只有一条 <c>production.batch-task</c> 记录（recordId = batch），
    /// CreateOnly 作启动权 CAS、ExpectedRevision 作翻代 CAS。并发 Start/Resume 只有一个赢家，
    /// 输家拿到赢家的 taskId 而不是再建一个会执行模型的任务。
    /// </summary>
    private async ValueTask<string> ClaimActiveTaskAsync(
        NovelCaller caller, ProductionBatch batch, string requestId, bool nextEpoch,
        string candidateTaskId, BatchJson.BatchInput input, string? claimKey,
        CancellationToken cancellation)
    {
        var recordId = NovelIds.ActiveTaskId(batch.BatchId);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var current = await _store.GetRecordAsync(
                batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask, recordId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            var body = current is null ? null : BatchJson.FromJson<BatchTaskBody>(current.BodyJson);
            if (body is not null && (!nextEpoch || body.RequestId == requestId))
            {
                return body.TaskId;
            }

            var epoch = (body?.Epoch ?? 0) + 1;
            var appended = await _store.AppendRecordsAsync(
                new NovelRecordAppendRequest(
                    $"{requestId}:task:{current?.Revision ?? 0}:{Guid.NewGuid():N}",
                    batch.BookId, batch.BranchId,
                    [new NovelRecordChange(
                        NovelRecordKinds.BatchTask, recordId,
                        BatchJson.ToJson(new BatchTaskBody(candidateTaskId, requestId, epoch, claimKey, input)),
                        ExpectedRevision: current?.Revision,
                        CreateOnly: current is null)]),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (appended.Status == NovelCommitStatus.Committed)
            {
                return candidateTaskId;
            }
        }

        throw new NovelException(
            NovelProductionErrorCodes.InvalidState,
            $"batch {batch.BatchId} active task claim kept failing; another writer is active");
    }

    private async ValueTask<string?> LoadActiveTaskIdAsync(
        NovelCaller caller, ProductionBatch batch, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.BatchTask,
            NovelIds.ActiveTaskId(batch.BatchId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        return record is null ? null : BatchJson.FromJson<BatchTaskBody>(record.BodyJson)?.TaskId;
    }

    private async ValueTask<long> LoadStateRevisionAsync(
        NovelCaller caller, ProductionBatch batch, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            batch.BookId, batch.BranchId, NovelRecordKinds.BatchState,
            NovelIds.BatchStateId(batch.BatchId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        return record?.Revision ?? 0;
    }

    private async ValueTask<Dictionary<string, long>> LoadWrittenRevisionsAsync(
        NovelCaller caller, string bookId, string branchId, string batchId, CancellationToken cancellation)
    {
        var records = await QueryAllAsync(
            caller, bookId, branchId, NovelRecordKinds.Progress, cancellation).ConfigureAwait(false);
        var written = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in records)
        {
            if (!item.RecordId.StartsWith($"{batchId}:", StringComparison.Ordinal))
            {
                continue;
            }

            var body = BatchJson.FromJson<NovelBatchEngine.ProgressBody>(item.BodyJson);
            if (body?.DocumentId is { } documentId && body.Revision is { } revision &&
                (!written.TryGetValue(documentId, out var known) || known < revision))
            {
                written[documentId] = revision;
            }
        }

        return written;
    }

    private async ValueTask<List<NovelRecordView>> QueryAllAsync(
        NovelCaller caller, string bookId, string branchId, string kind, CancellationToken cancellation)
    {
        var results = new List<NovelRecordView>();
        string? after = null;
        while (true)
        {
            var page = await _store.QueryRecordsAsync(
                new NovelRecordQuery(bookId, branchId, kind, Limit: 100, AfterRecordId: after),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            results.AddRange(page);
            if (page.Count < 100)
            {
                return results;
            }

            after = page[^1].RecordId;
        }
    }

    /// <summary>
    /// 单一权威状态迁移（单条 batch-state 记录 + CAS，终态不可逆）。
    /// 引擎写稿提交会以同一记录作写入 fence，因此暂停/取消与落盘线性化。
    /// </summary>
    private async ValueTask SetStateAsync(
        NovelCaller caller, ProductionBatch batch, string requestId, ProductionBatchState state,
        ProductionHoldReason? reason = null, string? detail = null,
        ProductionBatchState? expectedCurrent = null)
    {
        var recordId = NovelIds.BatchStateId(batch.BatchId);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var current = await _store.GetRecordAsync(
                batch.BookId, batch.BranchId, NovelRecordKinds.BatchState, recordId,
                caller.Scope, caller.Actor).ConfigureAwait(false);
            var currentState = current is null
                ? ProductionBatchState.Proposed
                : Enum.TryParse<ProductionBatchState>(
                    BatchJson.FromJson<NovelBatchEngine.BatchStateBody>(current.BodyJson)?.State ?? "",
                    out var parsed)
                    ? parsed
                    : ProductionBatchState.Proposed;
            // 终态不可逆，且只允许合法迁移（并发 Pause/Blocked 不会被迟到的 Running 覆回）。
            if (!BatchStateMachine.CanTransition(currentState, state))
            {
                return;
            }

            // 调用方声明的期望当前状态（Start 期望 Approved、Resume 期望 Paused）：
            // 期间被 Pause/Cancel 抢先时不再写入，避免“建完任务又把它标成 Running”。
            if (expectedCurrent is { } expected && currentState != expected)
            {
                return;
            }

            var appended = await _store.AppendRecordsAsync(
                new NovelRecordAppendRequest(
                    $"{requestId}:state:{current?.Revision ?? 0}:{Guid.NewGuid():N}",
                    batch.BookId, batch.BranchId,
                    [new NovelRecordChange(
                        NovelRecordKinds.BatchState, recordId,
                        BatchJson.ToJson(new NovelBatchEngine.BatchStateBody(
                            batch.BatchId, state.ToString(), reason?.ToString(), detail)),
                        ExpectedRevision: current?.Revision)]),
                caller.Scope, caller.Actor).ConfigureAwait(false);
            if (appended.Status == NovelCommitStatus.Committed)
            {
                return;
            }
        }

        throw new NovelException(
            NovelProductionErrorCodes.InvalidState,
            $"batch {batch.BatchId} state CAS kept failing; another writer is active");
    }
}
