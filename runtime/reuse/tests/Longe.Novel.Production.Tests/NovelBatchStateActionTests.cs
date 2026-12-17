using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// Approve/Pause/Cancel 的“回执 + 状态”原子性与幂等收尾。
/// 独立于 NovelBatchTests / InterceptingNovelStore（worker11 在改），自带小型 store 包装器。
/// </summary>
public sealed class NovelBatchStateActionTests : IAsyncLifetime
{
    private NovelCoreFixture _fixture = null!;
    private ScriptedGenerationModel _model = null!;
    private StoreContextCompiler _context = null!;
    private string _bookId = string.Empty;
    private long _planRevision;
    private long _contractRevision;

    private NovelCaller Caller => new(_fixture.Scope, _fixture.Author);

    public async Task InitializeAsync()
    {
        _fixture = await NovelCoreFixture.CreateAsync();
        _model = new ScriptedGenerationModel();
        _context = new StoreContextCompiler(_fixture.Store);
        var book = await _fixture.CreateEmptyBookAsync();
        _bookId = book.BookId;
        (_planRevision, _contractRevision) = await _fixture.SeedApprovedPlanAsync(book.BookId);
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private BatchProposal Proposal()
        => new(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            1, 1,
            new ProductionBudget(4, MaxRepairRounds: 0),
            new ProductionStopConditions());

    private NovelProductionService CreateService(
        INovelStore? store = null,
        RecordingDurableTasks? durable = null,
        Longe.Novel.Context.INovelContextService? context = null)
        => new(
            store ?? _fixture.Store,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => context ?? _context,
            () => durable is null ? null : new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

    private async Task<ProductionBatch> PrepareAsync(
        RecordingDurableTasks durable, NovelProductionService service, string requestId = "batch-1")
    {
        var batch = await service.ProposeBatchAsync(requestId, Caller, Proposal());
        await service.ApproveBatchAsync($"{requestId}-approve", Caller, _bookId, "main", batch.BatchId);
        return batch;
    }

    [Fact]
    public async Task Pause_receipt_and_state_are_one_transaction_and_retry_completes_both()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        // 故障注入：让“回执 + 状态”的那次事务整体失败一次（不允许半提交）。
        var failing = new TransactionFailingStore(_fixture.Store);
        var faulted = CreateService(store: failing, durable: durable);
        var failure = await Assert.ThrowsAsync<IOException>(async () =>
            await faulted.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Contains("injected", failure.Message, StringComparison.Ordinal);

        // 回执与状态都没有落盘：重试同一个 requestId 不是“重放旧状态”，而是重新执行一次事务。
        var afterFailure = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Running, afterFailure.State);
        Assert.Empty(durable.Aborts);

        var paused = await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Paused, paused.State);
        Assert.NotEmpty(durable.Aborts);
    }

    [Fact]
    public async Task Pause_replay_after_resume_neither_restores_paused_nor_aborts_the_new_task()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var outbox = await _fixture.Store.ReadOutboxAsync(
            new NovelOutboxQuery(_bookId, "main", 0, 200), _fixture.Scope, _fixture.Author);
        _ = outbox;

        // 作者恢复（新执行世代 B），之后旧 Pause 请求被重放。
        var resumedTaskId = await service.ResumeBatchAsync("resume-2", Caller, _bookId, "main", batch.BatchId);
        var abortsBefore = durable.Aborts.Count;

        var replayed = await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);

        // 旧 Pause 不得把新世代改回 Paused，也不得 abort 新任务。
        Assert.Equal(ProductionBatchState.Running, replayed.State);
        Assert.DoesNotContain(durable.Aborts.Skip(abortsBefore),
            item => item.Id == resumedTaskId && item.Reason == "user-pause");
        // 它只能重放“当时冻结”的旧任务清理（重复 abort 幂等），不会引入新世代的任务 id。
        Assert.All(durable.Aborts.Skip(abortsBefore), item => Assert.NotEqual(resumedTaskId, item.Id));
    }

    [Fact]
    public async Task Cancel_replay_only_aborts_the_frozen_original_tasks()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        var firstTask = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        var cancelled = await service.CancelBatchAsync("cancel-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, cancelled.State);
        Assert.Contains(durable.Aborts, item => item.Id == firstTask && item.Reason == "user-cancel");

        var abortsBefore = durable.Aborts.Count;
        var replay = await service.CancelBatchAsync("cancel-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, replay.State);
        // 幂等重放只重复清理冻结任务，不会引入其它任务 id。
        Assert.All(durable.Aborts.Skip(abortsBefore), item => Assert.Equal(firstTask, item.Id));
    }

    [Fact]
    public async Task Agent_cancel_is_forbidden_and_leaves_no_record_state_or_abort()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        var firstTask = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        var agent = new NovelCaller(_fixture.Scope, _fixture.Agent);

        // 取消是终态，只归作者：Agent 的请求必须在任何读写之前就失败。
        var operationsBefore = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.Operation, 100),
            _fixture.Scope, _fixture.Author);
        var abortsBefore = durable.Aborts.Count;

        var denied = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.CancelBatchAsync("agent-cancel", agent, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.Forbidden, denied.Failure.Code);

        // 状态、回执、durable abort 一律没动：连“被拒绝的回执”都不留。
        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Running, after.State);
        Assert.Equal(abortsBefore, durable.Aborts.Count);
        Assert.DoesNotContain(durable.Aborts, item => item.Reason == "user-cancel");
        var operationsAfter = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.Operation, 100),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(operationsBefore.Count, operationsAfter.Count);
        Assert.DoesNotContain(operationsAfter, record =>
            record.RecordId.EndsWith(":op:agent-cancel", StringComparison.Ordinal));

        // 同一现场作者取消照常可用（门只看操作者身份，不看批次状态机）。
        var cancelled = await service.CancelBatchAsync("cancel-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, cancelled.State);
        Assert.Contains(durable.Aborts, item => item.Id == firstTask && item.Reason == "user-cancel");
    }

    [Fact]
    public async Task Agent_cancel_is_forbidden_even_when_the_state_machine_allows_cancel()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var agent = new NovelCaller(_fixture.Scope, _fixture.Agent);

        // Paused 是 Cancel 的合法前置状态：拒绝只能来自 actor 门。
        var denied = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.CancelBatchAsync("agent-cancel-paused", agent, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.Forbidden, denied.Failure.Code);

        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Paused, after.State);
    }

    [Fact]
    public async Task State_receipt_is_separate_from_other_operations_and_rejects_reuse()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.PauseBatchAsync("batch-1-approve", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);

        // 同 requestId 同载荷重放：返回当前批次，不重复写回执。
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var replay = await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Paused, replay.State);
    }


    [Fact]
    public async Task Request_id_is_shared_across_state_actions_and_start()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        // Start 先占用 requestId → Pause 复用同一 id 必须冲突（同 kind/同 RecordId 的 CreateOnly）。
        var startThenPause = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.PauseBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, startThenPause.Failure.Code);

        // Pause 先占用 requestId → Start 复用同一 id 也必须冲突（Start 仍读同一个 Operation 记录）。
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var pauseThenStart = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.StartBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, pauseThenStart.Failure.Code);
    }

    [Fact]
    public async Task Concurrent_cross_action_with_same_request_id_has_a_single_winner()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        // 两个不同状态动作并发用同一个 requestId：只允许一个占用成功。
        async Task<Exception?> Attempt(Func<Task> action)
        {
            try
            {
                await action();
                return null;
            }
            catch (Exception failure)
            {
                return failure;
            }
        }

        var pause = Attempt(() => service.PauseBatchAsync("race-1", Caller, _bookId, "main", batch.BatchId)
            .AsTask());
        var cancel = Attempt(() => service.CancelBatchAsync("race-1", Caller, _bookId, "main", batch.BatchId)
            .AsTask());
        var outcomes = await Task.WhenAll(pause, cancel);

        Assert.Single(outcomes, failure => failure is null);
        var loser = Assert.IsType<NovelException>(outcomes.OfType<Exception>().Single());
        Assert.Equal(NovelErrorCodes.RequestConflict, loser.Failure.Code);

        // 回执只有一条、状态只有一次迁移。
        var receipts = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.Operation, 100),
            _fixture.Scope, _fixture.Author);
        Assert.Single(receipts, record => record.RecordId.EndsWith(":op:race-1", StringComparison.Ordinal));
        var final = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Contains(final.State, new[] { ProductionBatchState.Paused, ProductionBatchState.Cancelled });
    }


    [Fact]
    public async Task Denied_receipt_write_surfaces_scope_denied_and_keeps_state()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        var abortsBefore = durable.Aborts.Count;

        // 回执写被范围拒绝（未写入、也未抛异常）：必须原样上抛 ScopeDenied，
        // 不能被降级成“状态冲突”让人以为换 requestId 就能重试。
        var denying = new TransactionFailingStore(_fixture.Store, request =>
            request.Records.Any(record => record.RecordKind == NovelRecordKinds.Operation)
                ? new NovelCommitResult(
                    NovelCommitStatus.ScopeDenied,
                    Denied: new NovelFailure(NovelErrorCodes.ScopeDenied, "operation receipts are denied here"))
                : null);
        var blocked = CreateService(store: denying, durable: durable);

        var rejected = await Assert.ThrowsAsync<NovelException>(async () =>
            await blocked.PauseBatchAsync("pause-denied", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.ScopeDenied, rejected.Failure.Code);
        Assert.Contains("denied", rejected.Failure.Message, StringComparison.Ordinal);

        // 状态与任务都没有动：Pause 的 abort 只在 fence 之后发，fence 未落就不该 abort。
        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Running, after.State);
        Assert.Equal(abortsBefore, durable.Aborts.Count);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("pause")]
    public async Task Aba_between_entry_read_and_cas_is_rejected_and_leaves_new_generation_alone(
        string action)
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable: durable);
        var batch = await PrepareAsync(durable, service);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        // 入口读到 A（Running, rev R）之后、CAS 之前：插入 Pause + Resume 形成 Running B（rev R+2）。
        InterleavingStore? interleaving = null;
        var interleaved = false;
        async Task InterleaveAsync(NovelRecordView? observedRecord)
        {
            if (interleaved)
            {
                return;
            }

            interleaved = true;
            // 入口读到的还是 A：先在真实 store 上完成 Pause → Resume B。
            await service.PauseBatchAsync($"aba-pause-{action}", Caller, _bookId, "main", batch.BatchId)
                .AsTask();
            await service.ResumeBatchAsync($"aba-resume-{action}", Caller, _bookId, "main", batch.BatchId)
                .AsTask();
            _ = observedRecord;
        }

        interleaving = new InterleavingStore(_fixture.Store, InterleaveAsync);
        var stale = CreateService(store: interleaving, durable: durable);
        var abortsBefore = durable.Aborts.Count;

        var failure = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            if (action == "cancel")
            {
                await stale.CancelBatchAsync("old-cancel", Caller, _bookId, "main", batch.BatchId);
            }
            else
            {
                await stale.PauseBatchAsync("old-pause", Caller, _bookId, "main", batch.BatchId);
            }
        });
        var novel = Assert.IsType<NovelException>(failure);
        Assert.Contains(novel.Failure.Code, new[]
        {
            NovelErrorCodes.StaleRevision, NovelProductionErrorCodes.InvalidState,
        });

        // 新世代 B 保持 Running；旧动作不得 abort 它。
        var afterAba = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Running, afterAba.State);
        var newGenerationTask = afterAba.TaskIds.LastOrDefault();
        Assert.DoesNotContain(durable.Aborts.Skip(abortsBefore), item =>
            item.Id == newGenerationTask &&
            item.Reason is not null &&
            item.Reason.StartsWith("user-", StringComparison.Ordinal));

        // 新 request 针对 B 正常工作。
        if (action == "cancel")
        {
            var cancelled = await service.CancelBatchAsync("new-cancel", Caller, _bookId, "main", batch.BatchId);
            Assert.Equal(ProductionBatchState.Cancelled, cancelled.State);
        }
        else
        {
            var paused = await service.PauseBatchAsync("new-pause", Caller, _bookId, "main", batch.BatchId);
            Assert.Equal(ProductionBatchState.Paused, paused.State);
        }
    }

    /// <summary>
    /// 只在第一次读 batch-state 记录时插入交错动作（返回的是**交错前**的旧记录，
    /// 从而确定性地复现 ABA：入口读到 A，随后 CAS 基准仍是 A 的修订）。
    /// </summary>
    private sealed class InterleavingStore(INovelStore inner, Func<NovelRecordView?, Task> onStateRead)
        : INovelStore
    {
        private bool _interleaved;

        public async ValueTask<NovelRecordView?> GetRecordAsync(
            string bookId, string branchId, string recordKind, string recordId,
            NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        {
            var record = await inner.GetRecordAsync(bookId, branchId, recordKind, recordId, scope, actor, cancellation)
                .ConfigureAwait(false);
            if (recordKind == NovelRecordKinds.BatchState && !_interleaved)
            {
                _interleaved = true;
                await onStateRead(record).ConfigureAwait(false);
            }

            return record;
        }

        public ValueTask<NovelBookView> CreateBookAsync(
            NovelCreateBookRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.CreateBookAsync(request, scope, actor, cancellation);

        public ValueTask<NovelBookView?> GetBookAsync(
            string bookId, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
            => inner.GetBookAsync(bookId, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelBookSummary>> ListBooksAsync(
            NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
            => inner.ListBooksAsync(scope, actor, cancellation);

        public ValueTask<NovelSnapshot?> GetSnapshotAsync(
            string bookId, string? branchId, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.GetSnapshotAsync(bookId, branchId, scope, actor, cancellation);

        public ValueTask<NovelDocumentRevision?> GetDocumentAsync(
            NovelDocumentQuery query, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.GetDocumentAsync(query, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelRevisionSummary>> GetHistoryAsync(
            string bookId, string branchId, string documentId, NovelScope scope, NovelActor actor,
            int limit = 50, CancellationToken cancellation = default)
            => inner.GetHistoryAsync(bookId, branchId, documentId, scope, actor, limit, cancellation);

        public ValueTask<NovelCommitResult> CommitAsync(
            NovelCommitRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.CommitAsync(request, scope, actor, cancellation);

        public ValueTask<NovelCommitResult> AppendRecordsAsync(
            NovelRecordAppendRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.AppendRecordsAsync(request, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelRecordView>> QueryRecordsAsync(
            NovelRecordQuery query, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.QueryRecordsAsync(query, scope, actor, cancellation);

        public ValueTask<NovelBranchView> CreateBranchAsync(
            NovelCreateBranchRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.CreateBranchAsync(request, scope, actor, cancellation);

        public ValueTask<NovelCommitResult> RestoreAsync(
            NovelRestoreRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.RestoreAsync(request, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelOutboxEvent>> ReadOutboxAsync(
            NovelOutboxQuery query, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.ReadOutboxAsync(query, scope, actor, cancellation);

        public IDisposable Subscribe(
            string bookId, string branchId, NovelScope scope, NovelActor actor,
            Func<NovelStoreEvent, CancellationToken, ValueTask> listener)
            => inner.Subscribe(bookId, branchId, scope, actor, listener);
    }

    /// <summary>
    /// 只让“回执 + batch-state”这种组合事务失败一次；其它写入（Propose/Start 等）照常。
    /// </summary>
    private sealed class TransactionFailingStore(
        INovelStore inner,
        Func<NovelRecordAppendRequest, NovelCommitResult?>? deny = null) : INovelStore
    {
        private bool _failed;

        private bool ShouldFail(NovelRecordAppendRequest request)
            => !_failed
                && request.Records.Any(record => record.RecordKind == NovelRecordKinds.Operation)
                && request.Records.Any(record => record.RecordKind == NovelRecordKinds.BatchState);

        public ValueTask<NovelCommitResult> AppendRecordsAsync(
            NovelRecordAppendRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
        {
            if (ShouldFail(request))
            {
                _failed = true;

                // 注入“未提交但没抛异常”的业务拒绝（ScopeDenied）：调用方必须如实上抛，
                // 不能把它当成并发冲突/成功。
                if (deny?.Invoke(request) is { } denied)
                {
                    return ValueTask.FromResult(denied);
                }

                throw new IOException("injected state-operation transaction failure");
            }

            return inner.AppendRecordsAsync(request, scope, actor, cancellation);
        }

        public ValueTask<NovelBookView> CreateBookAsync(
            NovelCreateBookRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.CreateBookAsync(request, scope, actor, cancellation);

        public ValueTask<NovelBookView?> GetBookAsync(
            string bookId, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
            => inner.GetBookAsync(bookId, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelBookSummary>> ListBooksAsync(
            NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
            => inner.ListBooksAsync(scope, actor, cancellation);

        public ValueTask<NovelSnapshot?> GetSnapshotAsync(
            string bookId, string? branchId, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.GetSnapshotAsync(bookId, branchId, scope, actor, cancellation);

        public ValueTask<NovelDocumentRevision?> GetDocumentAsync(
            NovelDocumentQuery query, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.GetDocumentAsync(query, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelRevisionSummary>> GetHistoryAsync(
            string bookId, string branchId, string documentId, NovelScope scope, NovelActor actor,
            int limit = 50, CancellationToken cancellation = default)
            => inner.GetHistoryAsync(bookId, branchId, documentId, scope, actor, limit, cancellation);

        public ValueTask<NovelCommitResult> CommitAsync(
            NovelCommitRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.CommitAsync(request, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelRecordView>> QueryRecordsAsync(
            NovelRecordQuery query, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.QueryRecordsAsync(query, scope, actor, cancellation);

        public ValueTask<NovelRecordView?> GetRecordAsync(
            string bookId, string branchId, string recordKind, string recordId,
            NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
            => inner.GetRecordAsync(bookId, branchId, recordKind, recordId, scope, actor, cancellation);

        public ValueTask<NovelBranchView> CreateBranchAsync(
            NovelCreateBranchRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.CreateBranchAsync(request, scope, actor, cancellation);

        public ValueTask<NovelCommitResult> RestoreAsync(
            NovelRestoreRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.RestoreAsync(request, scope, actor, cancellation);

        public ValueTask<IReadOnlyList<NovelOutboxEvent>> ReadOutboxAsync(
            NovelOutboxQuery query, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.ReadOutboxAsync(query, scope, actor, cancellation);

        public IDisposable Subscribe(
            string bookId, string branchId, NovelScope scope, NovelActor actor,
            Func<NovelStoreEvent, CancellationToken, ValueTask> listener)
            => inner.Subscribe(bookId, branchId, scope, actor, listener);
    }
}
