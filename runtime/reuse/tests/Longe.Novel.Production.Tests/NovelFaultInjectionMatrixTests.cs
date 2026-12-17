using Cordis;
using Longe.Novel.Context;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using LongePlugins.NovelCore;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// N13 后端故障注入矩阵（#1055）：七个注入点各至少一条端到端用例，全部跑在真实 core 权威
/// （novel-core 插件的 LocalNovelStore）与 durable 步骤语义之上，模型是确定性脚本替身。
/// <para>
/// 约束：每条用例结束时都断言批次处于显式状态（Completed / Paused / Blocked / Cancelled），
/// 不靠超时判成功；重启用例真的 dispose 再用同一 home 重建 store + 引擎。
/// 注入点与性质的完整映射见 <c>public/superpowers/specs/2026-10-31-novel-fault-matrix.md</c>。
/// </para>
/// </summary>
public sealed class NovelFaultInjectionMatrixTests : IAsyncLifetime
{
    private readonly ScriptedGenerationModel _model = new();
    private readonly RecordingDurableTasks _durable = new();
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "longe-novel-fault-matrix-tests", Guid.NewGuid().ToString("N"));

    private Cordis.Context? _context;
    private INovelStore _rawStore = null!;
    private InterceptingNovelStore _store = null!;
    private InjectingContextCompiler _compiler = null!;
    private NovelProductionService _service = null!;
    private string _bookId = string.Empty;
    private long _planRevision;
    private long _contractRevision;

    /// <summary>章提交前注入（true = 本次提交在提交点之前失败）。</summary>
    private Func<NovelCommitRequest, bool>? _rejectCommit;

    /// <summary>章提交后/回包前注入（true = 已提交但调用方拿不到回执）。</summary>
    private Func<NovelCommitRequest, NovelCommitResult, bool>? _loseCommitResult;

    /// <summary>检索（上下文编译）失败注入：返回非 null 即抛出。</summary>
    private Func<NovelContextRequest, Exception?>? _compilerFault;

    private NovelScope Scope { get; } =
        new(NovelScopeDefaults.LocalOwnerId, "longe.novel/fault-matrix-tests");

    private NovelActor Author => new(NovelActorKind.Human, Scope.OwnerId);

    private NovelCaller Caller => new(Scope, Author);

    private NovelModelStatus ModelStatus => NovelModelStatus.AvailableOn("test", "scripted");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        await OpenStoreAndEngineAsync();
        var book = await _rawStore.CreateBookAsync(
            new NovelCreateBookRequest("open-1", "雪落长街"), Scope, Author);
        _bookId = book.BookId;
        (_planRevision, _contractRevision) = await SeedApprovedPlanAsync();
    }

    public async Task DisposeAsync()
    {
        if (_context is not null)
        {
            await _context.DisposeAsync();
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 注入点 1/2：章提交

    /// <summary>
    /// 注入点「章提交前」：写章正文的提交在提交点之前失败。
    /// 必证：失败不落任何半成品（无正文、无进度、不记预算）；同代重放提交**恰好一次**；
    /// 最终恢复到 <see cref="ProductionBatchState.Completed"/>。
    /// </summary>
    [Fact]
    public async Task ChapterCommitRejectedBeforeCommit_WritesNothing_ThenReplayCommitsExactlyOnce()
    {
        var run = await PrepareAsync();
        var injected = 0;
        _rejectCommit = request =>
            request.RequestId.Contains(":draft:", StringComparison.Ordinal) && injected++ == 0;

        await Assert.ThrowsAsync<IOException>(() => run.Harness.RunAsync());

        // 提交点未过：正文没出现、进度没记、预算没被这次失败吃掉。
        Assert.Null(await ChapterDocumentAsync());
        var afterFailure = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Running, afterFailure.State);
        Assert.Equal(1, afterFailure.Spend.ModelCalls);
        // 模型调用在提交之前已经发生（起草那一次），失败的是提交本身：
        // 批次账只在提交标记里记账，所以这里费用仍是 1。
        Assert.Equal(2, _model.Calls.Count);

        // 同代重放：同一个 commit requestId，落一份修订。
        _rejectCommit = null;
        await run.Harness.RunAsync();

        var completed = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        Assert.Equal(2, completed.Spend.ModelCalls);
        Assert.Single(await ChapterHistoryAsync());
        Assert.Contains("雪落长街", await ChapterTextAsync() ?? string.Empty, StringComparison.Ordinal);
        // 重放用已持久的结果，不再产生新的模型调用。
        Assert.Equal(2, _model.Calls.Count);

        // 终态上再跑一次调度（重放）不产生第二份修订。
        await run.Harness.RunAsync();
        Assert.Single(await ChapterHistoryAsync());
        Assert.Equal(2, (await BatchAsync(run.BatchId)).Spend.ModelCalls);
    }

    /// <summary>
    /// 注入点「提交后/回包前」：正文已提交（提交点已过），返回值丢失。
    /// 必证：恢复靠同事务写入的提交标记，不多写第二份修订、不重复记账；
    /// 终态 <see cref="ProductionBatchState.Completed"/>。
    /// </summary>
    [Fact]
    public async Task ChapterCommitResultLostAfterCommit_RecoversFromCommitMarkerWithoutDuplicateRevision()
    {
        var run = await PrepareAsync();
        var injected = 0;
        _loseCommitResult = (request, _) =>
            request.RequestId.Contains(":draft:", StringComparison.Ordinal) && injected++ == 0;

        await Assert.ThrowsAsync<IOException>(() => run.Harness.RunAsync());

        // 已提交、未记进度：正文一份修订在案，预算仍停在章纲那一次。
        var document = await ChapterDocumentAsync();
        Assert.NotNull(document);
        Assert.Equal(1, document!.Revision);
        var afterLoss = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Running, afterLoss.State);
        Assert.Equal(1, afterLoss.Spend.ModelCalls);

        _loseCommitResult = null;
        await run.Harness.RunAsync();

        var completed = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        // 标记恢复按标记自己的修订与费用记账：第二次调用只记 1，总账 2，修订仍是一份。
        Assert.Equal(2, completed.Spend.ModelCalls);
        var recovered = await ChapterDocumentAsync();
        Assert.NotNull(recovered);
        Assert.Equal(1, recovered!.Revision);
        Assert.Single(await ChapterHistoryAsync());
    }

    // ---------------------------------------------------------------- 注入点 4：检索失败

    /// <summary>
    /// 注入点「检索失败」：起草步骤的上下文编译抛错（读归档/索引失败）。
    /// 必证：失败不写正文、不认领 in-flight（无付费意图）、不记预算；
    /// 恢复后重新编译并完成，终态 <see cref="ProductionBatchState.Completed"/>。
    /// </summary>
    [Fact]
    public async Task ContextRetrievalFailure_LeavesNoDraftOrSpend_AndRetryAfterRecoveryCompletes()
    {
        var run = await PrepareAsync();
        _compilerFault = request => request.Purpose == NovelContextPurpose.DraftScene
            ? new IOException("injected retrieval failure")
            : null;

        await Assert.ThrowsAsync<IOException>(() => run.Harness.RunAsync());

        Assert.Null(await ChapterDocumentAsync());
        var afterFailure = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Running, afterFailure.State);
        Assert.Equal(1, afterFailure.Spend.ModelCalls);
        Assert.Single(_model.Calls);
        // 检索失败发生在付费认领之前：核心权威里没有该步骤的 in-flight 意图。
        Assert.Null(await _rawStore.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.Inflight,
            NovelIds.InflightId(run.BatchId, NovelIds.Memo(run.BatchId, "ch1:draft")),
            Scope, Author));

        _compilerFault = null;
        await run.Harness.RunAsync();

        var completed = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        Assert.Equal(2, completed.Spend.ModelCalls);
        Assert.Single(await ChapterHistoryAsync());
        // 编译请求 3 次（章纲 + 失败那次 + 重试），其中 2 次真正落到了真实编译器。
        Assert.Equal(3, _compiler.Attempts);
        Assert.Equal(2, _compiler.CompiledPacks);
    }

    // ---------------------------------------------------------------- 注入点 5：预算耗尽

    /// <summary>
    /// 注入点「预算耗尽」：模型调用上限只够章纲。
    /// 必证：停在 <see cref="ProductionBatchState.Blocked"/> + BudgetExhausted 且不再调用模型；
    /// 服务重启后预算账不重置（重启不会让已花的钱退回），重新调度依旧阻塞、零新调用。
    /// </summary>
    [Fact]
    public async Task BudgetExhaustion_SurvivesServiceRestart_AndNoModelCallIsRetried()
    {
        var run = await PrepareAsync(maxModelCalls: 1);
        await run.Harness.RunAsync();

        var blocked = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, blocked.State);
        Assert.Equal(ProductionHoldReason.BudgetExhausted, blocked.HoldReason);
        Assert.Equal(1, blocked.Spend.ModelCalls);
        Assert.Single(_model.Calls);

        await RestartStoreAndEngineAsync();

        // 重启后：账本仍在（花费不退），批次仍是 Blocked。
        var afterRestart = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, afterRestart.State);
        Assert.Equal(1, afterRestart.Spend.ModelCalls);

        // 用持久 input 起一轮新调度：阻塞是显式终态，不得再花一次模型调用。
        var replay = NewHarness(run.TaskId, _durable.Creates[^1].Input);
        await replay.RunAsync();
        Assert.Single(_model.Calls);
        Assert.Equal(1, (await BatchAsync(run.BatchId)).Spend.ModelCalls);
        Assert.Null(await ChapterDocumentAsync());
    }

    // ---------------------------------------------------------------- 注入点 6：取消

    /// <summary>
    /// 注入点「取消」：起草步骤已认领执行权（in-flight 记录在案、尚未调用模型）时作者取消。
    /// 必证：取消后迟到执行不再调用模型、不写正文；已完成步骤的费用留在账上；
    /// 终态 <see cref="ProductionBatchState.Cancelled"/>，取消请求重放幂等。
    /// </summary>
    [Fact]
    public async Task CancelBeforeDraftCall_StopsLateExecution_AndKeepsCancelledLedger()
    {
        var run = await PrepareAsync();
        // 在“起草步骤认领完成、检查点未推进”处停住：in-flight 记录已写，模型还没调用。
        run.Harness.CrashBeforeCommitAtPhase = ("ch1.step:draft", 1);
        await Assert.ThrowsAsync<SimulatedCrashException>(() => run.Harness.RunAsync());
        Assert.Single(_model.Calls);

        var cancelled = await _service.CancelBatchAsync(
            "cancel-1", Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, cancelled.State);

        // 取消请求重放：同一 requestId 幂等，不产生第二份状态迁移。
        var replayCancel = await _service.CancelBatchAsync(
            "cancel-1", Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, replayCancel.State);

        await run.Harness.RunAsync();

        var final = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, final.State);
        Assert.Equal(1, final.Spend.ModelCalls);
        Assert.Single(_model.Calls);
        Assert.Null(await ChapterDocumentAsync());
    }

    // ---------------------------------------------------------------- 注入点 7：服务重启

    /// <summary>
    /// 注入点「服务重启」：章纲已提交、durable 检查点未推进时进程死亡，随后用同一 home
    /// 重建 store 与引擎，从同一持久任务记录继续。
    /// 必证：重启不产生重复修订、不重复记账（提交标记原样恢复），终态
    /// <see cref="ProductionBatchState.Completed"/>。
    /// </summary>
    [Fact]
    public async Task RestartAfterCommitBeforeCheckpoint_ReopensSameHome_AndCompletesWithoutDuplicateRevision()
    {
        var run = await PrepareAsync();
        run.Harness.CrashBeforeCommitAtPhase = ("apply:ch1:plan", 1);
        await Assert.ThrowsAsync<SimulatedCrashException>(() => run.Harness.RunAsync());

        // 章纲修订已落（作者 r1 → 批次 r2），但进度未记、预算未记。
        var historyBefore = await OutlineHistoryAsync();
        Assert.Equal(2, historyBefore.Count);
        var record = run.Harness.Record;
        Assert.Equal("apply:ch1:plan", record.Checkpoint.Phase);
        // 进度记录与提交同一步写入，崩在推进检查点之前：费用已按标记记了 1 次。
        Assert.Equal(1, (await BatchAsync(run.BatchId)).Spend.ModelCalls);

        await RestartStoreAndEngineAsync();

        var resumed = NewHarness(run.TaskId, input: null).Restore(record);
        await resumed.RunAsync();

        var completed = await BatchAsync(run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        Assert.Equal(2, completed.Spend.ModelCalls);
        // 重启没有把“已提交未记进度”的章纲再写一遍。
        var historyAfter = await OutlineHistoryAsync();
        Assert.Equal(
            historyBefore.Select(item => item.Revision).OrderBy(revision => revision),
            historyAfter.Select(item => item.Revision).OrderBy(revision => revision));
        Assert.Equal(2, historyAfter.Max(item => item.Revision));
        Assert.Single(await ChapterHistoryAsync());
        Assert.Contains("雪落长街", await ChapterTextAsync() ?? string.Empty, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 基建

    private sealed record Run(string BatchId, string TaskId, DurableTaskHarness Harness);

    /// <summary>挂载真实 core（novel-core 插件）+ 生产服务 + 上下文编译器。</summary>
    private async Task OpenStoreAndEngineAsync()
    {
        _context = new Cordis.Context();
        var core = _context.Plugin(
            new NovelCorePlugin(),
            new NovelCoreOptions { Root = Path.Combine(_root, "novels") });
        await core.Completion;
        _rawStore = _context.Require<INovelStore>();
        AttachEngine();
    }

    /// <summary>把注入装饰器、上下文编译器和生产服务绑到当前 store 上（重启后复用同一套装配）。</summary>
    private void AttachEngine()
    {
        _store = new InterceptingNovelStore(_rawStore)
        {
            BeforeCommitAsync = request => Task.FromResult(!(_rejectCommit?.Invoke(request) ?? false)),
            AfterCommitAsync = (request, result) =>
            {
                if (_loseCommitResult?.Invoke(request, result) == true)
                {
                    throw new IOException($"injected: commit result lost for {request.RequestId}");
                }

                return Task.CompletedTask;
            },
        };
        _compiler = new InjectingContextCompiler(new StoreContextCompiler(_rawStore))
        {
            Fault = request => _compilerFault?.Invoke(request),
        };
        _service = new NovelProductionService(
            _store,
            () => _durable,
            () => _model,
            () => ModelStatus,
            () => null,
            () => _compiler,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));
    }

    /// <summary>模拟服务重启：dispose 当前插件上下文，再用同一 home 重建 store + 引擎。</summary>
    private async Task RestartStoreAndEngineAsync()
    {
        await _context!.DisposeAsync();
        _context = null;
        await OpenStoreAndEngineAsync();
    }

    private DurableTaskHarness NewHarness(string taskId, System.Text.Json.JsonElement? input)
    {
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _store,
                () => _model,
                () => ModelStatus,
                () => null,
                () => _compiler),
            taskId);
        if (input is { } value)
        {
            harness.WithInput(value);
        }

        return harness;
    }

    private BatchProposal Proposal(int maxModelCalls)
        => new(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            1, 1,
            new ProductionBudget(maxModelCalls, MaxRepairRounds: 0),
            new ProductionStopConditions(),
            PovEntityId: "shen-yan",
            ContextTokenBudget: 6000);

    /// <summary>提出→批准→启动一个一批一章的批次，并把模型回复排好（章纲 + 正文）。</summary>
    private async Task<Run> PrepareAsync(int maxModelCalls = 8, string requestId = "batch-1")
    {
        _model
            .Reply(ModelEnvelopes.Plan())
            .Reply(ModelEnvelopes.Chapter("第一章", "雪落长街，第一具尸首不是活人送来的。"));
        var batch = await _service.ProposeBatchAsync(requestId, Caller, Proposal(maxModelCalls));
        await _service.ApproveBatchAsync($"{requestId}-approve", Caller, _bookId, "main", batch.BatchId);
        var taskId = await _service.StartBatchAsync(
            $"{requestId}-start", Caller, _bookId, "main", batch.BatchId);
        return new Run(batch.BatchId, taskId, NewHarness(taskId, _durable.Creates[^1].Input));
    }

    /// <summary>作者写总纲 + 创作契约，并把 AuthorIntent 基线钉到契约（批准批次的前提）。</summary>
    private async Task<(long PlanRevision, long ContractRevision)> SeedApprovedPlanAsync()
    {
        var snapshot = await _rawStore.GetSnapshotAsync(_bookId, "main", Scope, Author)
            ?? throw new InvalidOperationException("book snapshot missing");
        var outline = await _rawStore.CommitAsync(
            new NovelCommitRequest(
                "seed-plan",
                new NovelReadSet([]),
                new NovelWriteScope(
                    _bookId, "main", ["volume-outline"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: "volume-outline",
                        DocumentKind: NovelDocumentKind.Outline,
                        Title: "总纲",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("plan", "第一章：归乡")]),
                ],
                BaseSnapshot: snapshot),
            Scope, Author);
        var contract = await _rawStore.CommitAsync(
            new NovelCommitRequest(
                "seed-contract",
                new NovelReadSet([]),
                new NovelWriteScope(
                    _bookId, "main", ["creative-contract"],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: "creative-contract",
                        DocumentKind: NovelDocumentKind.Custom,
                        Title: "创作契约",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("clauses", "不使用：系统流")]),
                ],
                BaseSnapshot: await _rawStore.GetSnapshotAsync(_bookId, "main", Scope, Author),
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef("creative-contract", 0),
                    ExpectedIntent: null,
                    IntentFollowsWrite: true)),
            Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, outline.Status);
        Assert.Equal(NovelCommitStatus.Committed, contract.Status);
        return (outline.Receipt!.DocumentRevisions["volume-outline"],
            contract.Receipt!.DocumentRevisions["creative-contract"]);
    }

    private async Task<ProductionBatch> BatchAsync(string batchId)
        => await _service.GetBatchAsync(Caller, _bookId, "main", batchId);

    private async Task<NovelDocumentRevision?> ChapterDocumentAsync()
        => await _rawStore.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.ChapterDocumentId(1)), Scope, Author);

    private async Task<string?> ChapterTextAsync()
        => (await ChapterDocumentAsync()) is { } document
            ? string.Join("\n", document.Blocks.Select(block => block.Text))
            : null;

    private async Task<IReadOnlyList<NovelRevisionSummary>> ChapterHistoryAsync()
        => await _rawStore.GetHistoryAsync(
            _bookId, "main", NovelIds.ChapterDocumentId(1), Scope, Author);

    private async Task<IReadOnlyList<NovelRevisionSummary>> OutlineHistoryAsync()
        => await _rawStore.GetHistoryAsync(
            _bookId, "main", NovelIds.OutlineDocumentId, Scope, Author);

    /// <summary>上下文编译器装饰器：按需在真实编译之前注入检索失败。</summary>
    private sealed class InjectingContextCompiler(INovelContextService inner) : INovelContextService
    {
        /// <summary>返回非 null 时抛出（模拟检索/读取失败）。</summary>
        public Func<NovelContextRequest, Exception?>? Fault { get; init; }

        /// <summary>收到的编译请求次数（含被注入失败打断的）。</summary>
        public int Attempts { get; private set; }

        /// <summary>真正落到真实编译器的次数。</summary>
        public int CompiledPacks => inner is StoreContextCompiler compiler ? compiler.CompileCalls : 0;

        /// <inheritdoc />
        public ValueTask<NovelContextPack> CompileAsync(
            NovelContextRequest request, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
        {
            Attempts++;
            if (Fault?.Invoke(request) is { } failure)
            {
                return ValueTask.FromException<NovelContextPack>(failure);
            }

            return inner.CompileAsync(request, scope, actor, cancellation);
        }

        /// <inheritdoc />
        public ValueTask<NovelContextIndexStatus> GetIndexStatusAsync(
            string bookId, string branchId, NovelScope scope, NovelActor actor,
            CancellationToken cancellation = default)
            => inner.GetIndexStatusAsync(bookId, branchId, scope, actor, cancellation);
    }
}
