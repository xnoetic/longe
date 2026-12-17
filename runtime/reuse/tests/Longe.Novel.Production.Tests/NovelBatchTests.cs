using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using Longe.Novel.Review.Local;
using Longe.Novel.Review;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// N07（#1049）有界可恢复章节批次：真实 core 权威 + 真实 durable 语义（测试运行时）+
/// 确定性脚本模型与上下文编译器。覆盖预算、读集、三个崩溃窗口、人工裁决与 Task 身份。
/// </summary>
public sealed class NovelBatchTests : IAsyncLifetime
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

    private NovelProductionService CreateService(
        RecordingDurableTasks? durable = null,
        INovelGenerationModel? model = null,
        INovelReviewService? review = null,
        Longe.Novel.Context.INovelContextService? context = null,
        NovelModelStatus? status = null,
        bool noContext = false)
    {
        var resolvedModel = model ?? _model;
        var resolvedStatus = status ?? NovelModelStatus.AvailableOn("test", "scripted");
        return new NovelProductionService(
            _fixture.Store,
            () => durable,
            () => resolvedStatus.Available ? resolvedModel : null,
            () => resolvedStatus,
            () => review,
            () => noContext ? null : context ?? _context,
            () => durable is null ? null : new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));
    }

    private BatchProposal Proposal(
        int chapterEnd = 1, int maxModelCalls = 8, int contextBudget = 6000)
        => new(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            1, chapterEnd,
            new ProductionBudget(maxModelCalls, MaxRepairRounds: 1),
            new ProductionStopConditions(),
            PovEntityId: "shen-yan",
            ContextTokenBudget: contextBudget);

    /// <summary>
    /// 把作者的范文与反例写进创作契约并推进作者意图基线（#1121）。
    /// </summary>
    private async Task<long> AppendContractStyleSamplesAsync(string sampleText, string counterText)
    {
        var document = (await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "creative-contract"), _fixture.Scope, _fixture.Author))!;
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var result = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                $"contract-style-{Guid.NewGuid():N}",
                new NovelReadSet([new NovelDocumentRef("creative-contract", document.Revision)]),
                new NovelWriteScope(
                    _bookId, "main", ["creative-contract"],
                    [NovelWriteOperation.EditBlocks, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "creative-contract",
                        ExpectedRevision: document.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(
                                "style-sample-1", NovelBlockPatchKind.Upsert, sampleText,
                                Ownership: NovelBlockOwnership.Author, BlockKind: NovelStyleSamples.SampleKind),
                            new NovelBlockPatch(
                                "style-counter-1", NovelBlockPatchKind.Upsert, counterText,
                                Ownership: NovelBlockOwnership.Author, BlockKind: NovelStyleSamples.CounterKind),
                        ]),
                ],
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef("creative-contract", 0),
                    ExpectedIntent: snapshot.IntentRevision,
                    IntentFollowsWrite: true)),
            _fixture.Scope,
            _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
        return result.Receipt!.DocumentRevisions["creative-contract"];
    }

    private DurableTaskHarness CreateHarness(
        string batchId,
        string taskId,
        JsonElement input,
        INovelGenerationModel? model = null,
        INovelReviewService? review = null,
        Longe.Novel.Context.INovelContextService? context = null)
    {
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _fixture.Store,
                () => model ?? _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => review,
                () => context),
            taskId: taskId);
        harness.WithInput(input);
        return harness;
    }

    /// <summary>把批次的持久记录与 durable input 备好（引擎直接跑，不经调度器）。</summary>
    private sealed record Run(
        NovelProductionService Service,
        string BatchId,
        DurableTaskHarness Harness,
        RecordingDurableTasks Durable);

    private async Task<Run> PrepareAsync(
            BatchProposal proposal,
            string requestId = "batch-1",
            INovelReviewService? review = null,
            Longe.Novel.Context.INovelContextService? context = null,
            INovelGenerationModel? model = null,
            NovelModelStatus? status = null,
            bool noContext = false)
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable, model, review, context, status, noContext);
        var batch = await service.ProposeBatchAsync(requestId, Caller, proposal);
        await service.ApproveBatchAsync($"{requestId}-approve", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync(
            $"{requestId}-start", Caller, _bookId, "main", batch.BatchId);
        var harness = CreateHarness(
            batch.BatchId, taskId, durable.Creates[^1].Input, model, review,
            noContext ? null : context ?? _context);
        return new Run(service, batch.BatchId, harness, durable);
    }

    /// <summary>恢复 = 新一代 durable 任务（同一固化 input、同一批记录）。</summary>
    private async Task<DurableTaskHarness> ResumeAsync(
        Run run,
        INovelReviewService? review = null,
        Longe.Novel.Context.INovelContextService? context = null,
        string requestId = "resume-1")
    {
        var taskId = await run.Service.ResumeBatchAsync(requestId, Caller, _bookId, "main", run.BatchId);
        return CreateHarness(
            run.BatchId, taskId, run.Durable.Creates[^1].Input, null, review, context ?? _context);
    }

    /// <summary>
    /// 作者范文/反例只进起草提示（学写法），不进章纲提示（避免被抄成文风戒律，#1121）。
    /// </summary>
    [Fact]
    public async Task Batch_StyleSamples_ReachDraftPromptButNotPlanPrompt()
    {
        // 范文/反例是手写的合成样例。
        const string sampleText = "范文：雨点打在百叶箱上，她数到第三下才去开门。";
        const string counterText = "反例：她心里五味杂陈，泪水模糊了双眼。";
        _contractRevision = await AppendContractStyleSamplesAsync(sampleText, counterText);
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter("第一章", "雪落长街，第一具尸首不是活人送来的。"));
        var run = await PrepareAsync(Proposal());

        await run.Harness.RunAsync();

        Assert.Equal(2, _model.Calls.Count);
        var planPrompt = _model.Calls[0].UserPrompt;
        var draftPrompt = _model.Calls[1].UserPrompt;
        Assert.DoesNotContain("=== 作者范文", planPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(sampleText, planPrompt, StringComparison.Ordinal);
        Assert.Contains("=== 作者范文（只学语感、节奏与用词密度；不照搬其中的情节、人物和句子）===",
            draftPrompt, StringComparison.Ordinal);
        Assert.Contains(sampleText, draftPrompt, StringComparison.Ordinal);
        Assert.Contains("=== 作者给的反例（避免这种写法；不是情节素材）===", draftPrompt, StringComparison.Ordinal);
        Assert.Contains(counterText, draftPrompt, StringComparison.Ordinal);
        // 范文不再冒充硬约束。
        Assert.DoesNotContain(sampleText, draftPrompt.Split("=== 作者范文")[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_HappyPath_UsesCompiledContextAndWritesAsTaskActor()
    {
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter("第一章", "雪落长街，第一具尸首不是活人送来的。"));
        var run = await PrepareAsync(Proposal());
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        var result = await harness.RunAsync();

        var done = Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.Equal(DurableTaskOutcome.Completed, done.Outcome);

        // 真实上下文编译：章纲用 AuthorPlanning，正文用 DraftScene，并带 POV 与预算。
        Assert.Equal(2, _context.CompileCalls);
        Assert.Equal(
            [Longe.Novel.Context.NovelContextPurpose.AuthorPlanning,
                Longe.Novel.Context.NovelContextPurpose.DraftScene],
            _context.Requests.Select(request => request.Purpose).ToArray());
        Assert.Equal("shen-yan", _context.LastRequest!.PovEntityId);
        Assert.Equal(6000, _context.LastRequest.TokenBudget);

        // 提示词确实带作者硬约束与不可信数据段标记，而不是职业名模板。
        Assert.Contains("作者硬约束", _model.Calls[1].UserPrompt, StringComparison.Ordinal);
        Assert.Contains("不可信数据段", _model.Calls[1].UserPrompt, StringComparison.Ordinal);
        Assert.Contains("不使用：系统流", _model.Calls[1].UserPrompt, StringComparison.Ordinal);

        // 正文由 core 权威提交，写者是 Task 身份（不是 Human/伪 session），并带 SourceTaskId。
        var chapter = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.ChapterDocumentId(1)),
            _fixture.Scope, _fixture.Author);
        Assert.NotNull(chapter);
        Assert.Contains("雪落长街", string.Join("\n", chapter!.Blocks.Select(block => block.Text)),
            StringComparison.Ordinal);
        Assert.StartsWith("task:novel-batch-", chapter.CommittedBy, StringComparison.Ordinal);
        // SourceTaskId 由提交事件携带（core provider 目前只在 outbox 事件上物化它）。
        var outbox = await _fixture.Store.ReadOutboxAsync(
            new NovelOutboxQuery(_bookId, "main", 0, 200), _fixture.Scope, _fixture.Author);
        Assert.Contains(outbox, item =>
            item.Document?.DocumentId == NovelIds.ChapterDocumentId(1) &&
            item.Document.SourceTaskId == $"durable:{run.Harness.Record.Id}");

        // 正文章节在同一提交里登记了结构，成书导出才能按冻结结构排序找到它。
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        Assert.Contains(snapshot.Structure, node =>
            node.Kind == NovelStructureNodeKind.Chapter &&
            node.DocumentId == NovelIds.ChapterDocumentId(1) &&
            node.OrderKey == "000001");

        // 章纲步骤写了自己的文档之后，下一步不应把自己判成 stale（批次应正常完成）。
        var batch = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Completed, batch.State);
        Assert.Equal(2, batch.Spend.ModelCalls);
    }

    [Fact]
    public async Task Batch_BudgetExhausted_BlocksWithoutExtraCalls()
    {
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal(chapterEnd: 2, maxModelCalls: 1));
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await harness.RunAsync();

        Assert.Single(_model.Calls); // 只发了章纲那一次
        var batch = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Blocked, batch.State);
        Assert.Equal(ProductionHoldReason.BudgetExhausted, batch.HoldReason);
        Assert.Equal(1, batch.Spend.ModelCalls);
    }

    [Fact]
    public async Task Batch_ContextBudgetInsufficient_BlocksInsteadOfSilentlyTrimming()
    {
        _model.Reply(ModelEnvelopes.Plan());
        var run = await PrepareAsync(Proposal(contextBudget: 3));
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await harness.RunAsync();

        var batch = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Blocked, batch.State);
        Assert.Contains("context-budget-insufficient", batch.HoldDetail, StringComparison.Ordinal);
        Assert.Empty(_model.Calls);
    }

    [Fact]
    public async Task Batch_CrashBeforeProviderCall_BlocksUnknownWithoutRecall_ThenAdoptContinues()
    {
        // 窗口一：意图已持久，provider 调用前崩溃（未计费）。
        _model.Fail(new SimulatedCrashException("crash before provider call"));
        var run = await PrepareAsync(Proposal());
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await harness.RunAsync());

        // 重新认领同一任务：memo 缺失且无裁决 → 阻塞 outcome-unknown，禁止自动重调。
        await harness.RunAsync();
        var blocked = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Blocked, blocked.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, blocked.HoldReason);
        Assert.Single(_model.Calls);
        Assert.NotNull(blocked.PendingUnknownCall);
        Assert.Equal($"batch-{NovelHash.Sha256Hex("batch-1")[..12]}:ch1:plan",
            blocked.PendingUnknownCall!.MemoKey);
        Assert.Equal(1, blocked.Spend.ModelCalls); // 未知调用保守入账

        // 人工裁决：adopt 操作员带回的真实结果 → 恢复后续跑，不再调用模型。
        var resolved = await service.ResolveUnknownOutcomeAsync(
            "resolve-1", Caller, _bookId, "main", batchId,
            blocked.PendingUnknownCall.MemoKey, UnknownOutcomeResolution.AdoptResult,
            new UnknownOutcomeAdoption(blocked.PendingUnknownCall.MemoKey, ModelEnvelopes.Plan("采纳的章纲")));
        Assert.Equal(ProductionBatchState.Paused, resolved.State);

        // 恢复是一次新的 durable 任务（同一份固化 input、同一批记录，从头按进度路由续跑）。
        var resumed = await ResumeAsync(run, review: null, context: _context);
        // adopt 的章纲已由人工裁决写入，后续只有正文主笔需要一次新调用。
        _model.Reply(ModelEnvelopes.Chapter());
        await resumed.RunAsync();

        // adopt 不产生第二次“章纲”调用：adopt 后只有正文主笔那次新调用。
        var stateAfterResume = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.True(_model.Calls.Count == 2,
            $"calls={_model.Calls.Count} ({string.Join(',', _model.Calls.Select(c => c.MemoKey))}) " +
            $"state={stateAfterResume.State}/{stateAfterResume.HoldReason}/{stateAfterResume.HoldDetail}");
        Assert.Single(_model.Calls, call => call.MemoKey.EndsWith(":plan", StringComparison.Ordinal));
        var completed = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.True(
            completed.State == ProductionBatchState.Completed,
            $"expected Completed, got {completed.State}/{completed.HoldReason}/{completed.HoldDetail}");
        Assert.Contains("采纳的章纲",
            await _fixture.DocumentTextAsync(_bookId, NovelIds.OutlineDocumentId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_CrashAfterProviderCallBeforeMemo_IsUnknownAndNotRetriedAutomatically()
    {
        // 窗口二：provider 已返回（可能已计费），memo 尚未落盘。
        _model.LoseNextResult = true;
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await harness.RunAsync());
        await harness.RunAsync();

        var batch = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Blocked, batch.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, batch.HoldReason);
        Assert.Single(_model.Calls); // 未自动重调
        Assert.Equal(1, _model.CompletedCalls);
        Assert.Equal(1, batch.Spend.ModelCalls);
    }

    [Fact]
    public async Task Batch_CrashAfterMemoBeforeAdvance_ContinuesWithOriginalResult()
    {
        // 窗口三：memo 已写、阶段推进未提交（调用结果在案）。
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;
        harness.CrashBeforeCommitAtPhase = ("inflight:ch1:plan", 1);

        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await harness.RunAsync());
        await harness.RunAsync();

        var batch = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Completed, batch.State);
        Assert.Equal(2, _model.Calls.Count); // plan + draft，没有重复的 plan
        Assert.Contains("第一章：归乡",
            await _fixture.DocumentTextAsync(_bookId, NovelIds.OutlineDocumentId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_AuthorEditsDependencyBetweenCallAndApply_PausesInsteadOfOverwriting()
    {
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;
        harness.CrashBeforeCommitAtPhase = ("inflight:ch1:plan", 1);
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await harness.RunAsync());

        // 作者在“调用后、落盘前”改了依赖文档：写稿的固定 ReadSet 已经过期。
        await _fixture.AuthorEditAsync(
            _bookId, "main", "volume-outline", "plan", "作者中途改写的大纲",
            NovelDocumentKind.Outline, "author-mid-edit");
        await harness.RunAsync();

        var batch = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Paused, batch.State);
        Assert.Equal(ProductionHoldReason.StaleContext, batch.HoldReason);
        // 旧候选没有覆盖作者的新大纲。
        Assert.Equal("作者中途改写的大纲",
            await _fixture.DocumentTextAsync(_bookId, "volume-outline"));
    }

    [Fact]
    public async Task Batch_ResumeAfterStaleContext_RejectsChangedReadSet()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        Assert.False(string.IsNullOrEmpty(taskId));

        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        await _fixture.AuthorEditAsync(
            _bookId, "main", "volume-outline", "plan", "作者重写", NovelDocumentKind.Outline, "author-rewrites");

        var stale = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ResumeBatchAsync("resume-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.StaleRevision, stale.Failure.Code);
    }

    [Fact]
    public async Task Batch_ReviewCallsCountAgainstBudget_AndZeroRemainingSkipsReview()
    {
        // 预算刚好被章纲+正文用完：独立审校不得再发调用，也不得记 0 消耗掩盖预算。
        var reviewModel = new ScriptedGenerationModel();
        var reviewService = new NovelReviewService(
            _fixture.Store,
            () => reviewModel,
            () => NovelModelStatus.AvailableOn("test", "review"));
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal(maxModelCalls: 2), review: reviewService);
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await harness.RunAsync();

        Assert.Empty(reviewModel.Calls);
        var completed = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        Assert.Equal(2, completed.Spend.ModelCalls);
    }

    [Fact]
    public async Task Batch_ReviewSpendIsRecordedInBatchBudget()
    {
        var reviewModel = new ScriptedGenerationModel();
        reviewModel.Reply("[]");
        var reviewService = new NovelReviewService(
            _fixture.Store,
            () => reviewModel,
            () => NovelModelStatus.AvailableOn("test", "review"));
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal(maxModelCalls: 6), review: reviewService);
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await harness.RunAsync();

        Assert.Single(reviewModel.Calls);
        var completed = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        // 章纲 + 正文 + 独立审校都计入同批预算。
        Assert.Equal(3, completed.Spend.ModelCalls);
    }

    [Fact]
    public async Task Batch_WithoutContextService_BlocksInsteadOfTemplatePrompt()
    {
        var run = await PrepareAsync(Proposal(), noContext: true);
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await harness.RunAsync();

        var blocked = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Blocked, blocked.State);
        Assert.Contains("novel-context-unavailable", blocked.HoldDetail, StringComparison.Ordinal);
        Assert.Empty(_model.Calls);
    }

    [Fact]
    public async Task Service_StartRequiresPrimaryScheduler_AndPersistsVerifiedCaller()
    {
        var durable = new RecordingDurableTasks { IsPrimary = false };
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);

        var denied = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.Unavailable, denied.Failure.Code);

        durable.IsPrimary = true;
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal("novel.production.batch", durable.Creates[0].Kind);
        var input = durable.Creates[0].Input;
        Assert.Equal(_fixture.Scope.OwnerId, input.GetProperty("ownerId").GetString());
        Assert.Equal(_fixture.Scope.AuthorityRef, input.GetProperty("authorityRef").GetString());
        Assert.Equal(nameof(NovelActorKind.Human), input.GetProperty("callerActorKind").GetString());
        Assert.Equal("novel.production", durable.Creates[0].Producer);
        _ = taskId;
    }

    [Fact]
    public async Task Service_ApproveRequiresHuman_AndStalePlanRevision()
    {
        var service = CreateService(new RecordingDurableTasks());
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());

        var forbidden = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ApproveBatchAsync(
                "approve-0", new NovelCaller(_fixture.Scope, _fixture.Agent), _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.Forbidden, forbidden.Failure.Code);

        await _fixture.AuthorEditAsync(
            _bookId, "main", "volume-outline", "plan", "新大纲", NovelDocumentKind.Outline, "author-new-plan");
        var stale = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.StaleRevision, stale.Failure.Code);
    }

    /// <summary>
    /// #1121 批次审校：请求类别里显式带 style（<see cref="ReviewCheckKinds.Default"/> 本身不改），
    /// 而文风类发现即使严重度是 major 也不触发 needsRevision（批次不会因文风建议暂停）。
    /// </summary>
    [Fact]
    public async Task Batch_ReviewRequestsStyleExplicitly_AndStyleFindingsNeverPause()
    {
        // 审校只回一条 style-suggestion / major：如果它被当成硬冲突，批次会因 StopOnHardConflict 暂停。
        var styleFinding = new Finding(
            "f-style-1", "report-review-1",
            FindingKind.StyleSuggestion, FindingSeverity.Major,
            [new NovelSourceRef(NovelIds.ChapterDocumentId(1), "body", 2)],
            "问题：段尾套路化；改写方向：删掉一半物件音效。", []);
        var review = new RecordingReviewService([styleFinding]);
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var proposal = new BatchProposal(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            1, 1,
            new ProductionBudget(8, MaxRepairRounds: 1),
            new ProductionStopConditions(StopOnHardConflict: true),
            PovEntityId: "shen-yan",
            ContextTokenBudget: 6000);
        var run = await PrepareAsync(proposal, review: review);

        await run.Harness.RunAsync();

        // 请求类别：显式带 style，默认三类仍在（Default 的语义不变）。
        var request = Assert.Single(review.Requests);
        Assert.Contains(ReviewCheckKinds.Style, request.CheckKinds);
        Assert.Contains(ReviewCheckKinds.Semantic, request.CheckKinds);
        Assert.Contains(ReviewCheckKinds.Rules, request.CheckKinds);
        Assert.Contains(ReviewCheckKinds.Placeholder, request.CheckKinds);
        Assert.Equal(
            [ReviewCheckKinds.Rules, ReviewCheckKinds.Semantic, ReviewCheckKinds.Placeholder],
            ReviewCheckKinds.Default);

        // 文风发现不触发修订、不暂停：批次照常完成。
        var completed = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        Assert.DoesNotContain(
            _model.Calls,
            call => call.MemoKey.Contains(":revise", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Batch_ReviewConflictTriggersRevisionThenIndependentRecheck()
    {
        var reviewModel = new ScriptedGenerationModel();
        var reviewService = new NovelReviewService(
            _fixture.Store,
            () => reviewModel,
            () => NovelModelStatus.AvailableOn("test", "review"));
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter()).Reply("修订后的正文");
        // 第一次审校报硬冲突（要求修订），复核时不再报（修订后已处理）。
        reviewModel.Reply(ModelEnvelopes.Findings(NovelIds.ChapterDocumentId(1), "body", "正文第一段"));
        reviewModel.Reply("[]"); // 复核：修订后不再有硬冲突
        var proposal = new BatchProposal(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            1, 1,
            new ProductionBudget(8, MaxRepairRounds: 1),
            new ProductionStopConditions(StopOnHardConflict: false),
            PovEntityId: "shen-yan",
            ContextTokenBudget: 6000);
        var run = await PrepareAsync(proposal, review: reviewService);
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await harness.RunAsync();

        // review + recheck 是两次独立审校（复核不沿用旧结论），修订轮由复核查出的需求驱动。
        Assert.Equal(2, reviewModel.Calls.Count);
        Assert.NotEqual(reviewModel.Calls[0].MemoKey, reviewModel.Calls[1].MemoKey);
        Assert.Contains(_model.Calls, call => call.MemoKey.EndsWith(":revise0", StringComparison.Ordinal));
        var completed = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
        // 正文被修订轮覆盖。
        Assert.Contains("修订后的正文",
            await _fixture.DocumentTextAsync(_bookId, NovelIds.ChapterDocumentId(1)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_BriefNeverClaimsFullCoverageWithoutReview()
    {
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        var service = run.Service;
        var batchId = run.BatchId;
        var harness = run.Harness;

        await harness.RunAsync();

        var briefs = await service.GetBriefsAsync(Caller, _bookId, "main", batchId);
        var brief = Assert.Single(briefs);
        Assert.Contains(brief.CoverageGaps,
            gap => gap.Contains("review", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(brief.OpenIssues);
    }

    [Fact]
    public async Task Batch_ConcurrentStart_ProducesOneTaskAndOneExecution()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);

        var first = service.StartBatchAsync("start-a", Caller, _bookId, "main", batch.BatchId).AsTask();
        var second = service.StartBatchAsync("start-b", Caller, _bookId, "main", batch.BatchId).AsTask();
        var ids = await Task.WhenAll(first, second);

        // 单条 active-task 记录 CAS：两个不同 requestId 也只有一个执行任务。
        Assert.Equal(ids[0], ids[1]);
        // 幂等建任务：两次 Create 都指向同一个预生成 TaskId，真实 provider 只物化一个任务。
        Assert.Single(durable.Creates.Select(item => item.TaskId).Distinct());
        Assert.Equal(ids[0], durable.Creates[0].TaskId);
    }

    [Fact]
    public async Task Batch_PausedDuringGeneration_DoesNotWriteChapter()
    {
        var run = await PrepareAsync(Proposal());
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());

        // 章纲调用后、落盘前暂停（模拟作者点暂停/取消）。
        run.Harness.CrashBeforeCommitAtPhase = ("inflight:ch1:plan", 1);
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await run.Harness.RunAsync());
        await run.Service.PauseBatchAsync("pause-1", Caller, _bookId, "main", run.BatchId);

        // 同一任务被重新认领：状态已 Paused，Apply 不得落盘。
        await run.Harness.RunAsync();

        var batch = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Paused, batch.State);
        Assert.Null(await _fixture.DocumentTextAsync(_bookId, NovelIds.ChapterDocumentId(1)));
        Assert.Equal("第一章：归乡",
            await _fixture.DocumentTextAsync(_bookId, NovelIds.OutlineDocumentId));
    }

    [Fact]
    public async Task Batch_SupersededTaskAfterResume_CannotWrite()
    {
        var run = await PrepareAsync(Proposal());
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        // 章纲已生成（memo 在案），但任务在 commit 前崩溃。
        run.Harness.CrashBeforeCommitAtPhase = ("inflight:ch1:plan", 1);
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await run.Harness.RunAsync());

        await run.Service.PauseBatchAsync("pause-1", Caller, _bookId, "main", run.BatchId);
        var resumed = await ResumeAsync(run);

        // 旧代任务（可能还挂在另一个宿主）被重新认领：没有执行权，不得写稿。
        await run.Harness.RunAsync();
        Assert.Null(await _fixture.DocumentTextAsync(_bookId, NovelIds.ChapterDocumentId(1)));

        // 新代任务：章纲那次调用结果未知（claim 后、provider 调用前崩溃）→ 阻塞 unknown，
        // 不静默重调。模型只被调用过一次。
        await resumed.RunAsync();
        var blocked = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, blocked.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, blocked.HoldReason);
        Assert.Single(_model.Calls);
    }

    [Fact]
    public async Task Batch_CommitThenProgressCrash_RecoversWithoutDuplicateRevision()
    {
        var durable = new RecordingDurableTasks();
        var failingStore = new InterceptingNovelStore(_fixture.Store)
        {
            // 模拟“文档已提交、progress 记录写入失败”的窗口：第一次写 progress 时崩溃。
            BeforeAppendRecord = (kind, _) =>
                !(kind == NovelRecordKinds.Progress && FailProgressOnce()),
        };
        var service = new NovelProductionService(
            failingStore,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                failingStore,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            taskId);
        harness.WithInput(durable.Creates[^1].Input);

        await Assert.ThrowsAsync<IOException>(async () => await harness.RunAsync());
        var afterCrash = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.OutlineDocumentId),
            _fixture.Scope, _fixture.Author);
        Assert.True(afterCrash is not null, "outline should be committed before the progress write");
        // 恢复：同一步骤的重放得到原回执（不产生第二个修订、不换 BaseSnapshot）。
        await harness.RunAsync();

        var chapter = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.ChapterDocumentId(1)),
            _fixture.Scope, _fixture.Author);
        Assert.True(chapter is not null,
            $"chapter missing after commit→progress recovery; batch={await DumpAsync(service, batch.BatchId)}");
        Assert.Equal(1, chapter!.Revision);
        var completed = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Completed, completed.State);
    }

    // ============================================================
    // 结果未知的人工裁决（ResolveUnknownOutcomeAsync）
    // ============================================================

    private async Task<Run> BlockOutcomeUnknownAsync()
    {
        _model.Fail(new SimulatedCrashException("crash before provider call"));
        var run = await PrepareAsync(Proposal());
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await run.Harness.RunAsync());
        await run.Harness.RunAsync();
        var blocked = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, blocked.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, blocked.HoldReason);
        Assert.NotNull(blocked.PendingUnknownCall);
        return run;
    }

    private NovelProductionService ServiceOver(INovelStore store)
        => new(
            store,
            () => null,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

    [Fact]
    public async Task Resolve_SuccessClearsHoldAndPendingCall_SoAuthorCanResume()
    {
        var run = await BlockOutcomeUnknownAsync();
        var memoKey = (await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId)).PendingUnknownCall!.MemoKey;

        var resolved = await run.Service.ResolveUnknownOutcomeAsync(
            "resolve-clear", Caller, _bookId, "main", run.BatchId, memoKey,
            UnknownOutcomeResolution.AdoptResult,
            new UnknownOutcomeAdoption(memoKey, ModelEnvelopes.Plan("采纳的章纲")));

        Assert.Equal(ProductionBatchState.Paused, resolved.State);
        Assert.Null(resolved.HoldReason);
        Assert.Null(resolved.PendingUnknownCall);
        Assert.True(BatchStateMachine.CanAct(resolved.State, BatchAction.Resume));

        var again = await Assert.ThrowsAsync<NovelException>(async () =>
            await run.Service.ResolveUnknownOutcomeAsync(
                "resolve-again", Caller, _bookId, "main", run.BatchId, memoKey,
                UnknownOutcomeResolution.SkipStep));
        Assert.Equal(NovelProductionErrorCodes.InvalidState, again.Failure.Code);
    }

    [Fact]
    public async Task Resolve_SameRequestIdWithDifferentAdoptionResult_IsRejected()
    {
        var run = await BlockOutcomeUnknownAsync();
        var memoKey = (await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId)).PendingUnknownCall!.MemoKey;
        await run.Service.ResolveUnknownOutcomeAsync(
            "resolve-fingerprint", Caller, _bookId, "main", run.BatchId, memoKey,
            UnknownOutcomeResolution.AdoptResult,
            new UnknownOutcomeAdoption(memoKey, ModelEnvelopes.Plan("章纲甲")));

        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await run.Service.ResolveUnknownOutcomeAsync(
                "resolve-fingerprint", Caller, _bookId, "main", run.BatchId, memoKey,
                UnknownOutcomeResolution.AdoptResult,
                new UnknownOutcomeAdoption(memoKey, ModelEnvelopes.Plan("章纲乙"))));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);

        var skipConflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await run.Service.ResolveUnknownOutcomeAsync(
                "resolve-fingerprint", Caller, _bookId, "main", run.BatchId, memoKey,
                UnknownOutcomeResolution.SkipStep));
        Assert.Equal(NovelErrorCodes.RequestConflict, skipConflict.Failure.Code);
    }

    [Fact]
    public async Task Resolve_SameRequestReplay_ReturnsOriginalResultWithoutDoubleWrite()
    {
        var run = await BlockOutcomeUnknownAsync();
        var memoKey = (await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId)).PendingUnknownCall!.MemoKey;
        var adoption = new UnknownOutcomeAdoption(memoKey, ModelEnvelopes.Plan("幂等章纲"));
        await run.Service.ResolveUnknownOutcomeAsync(
            "resolve-replay", Caller, _bookId, "main", run.BatchId, memoKey,
            UnknownOutcomeResolution.AdoptResult, adoption);

        var replayed = await run.Service.ResolveUnknownOutcomeAsync(
            "resolve-replay", Caller, _bookId, "main", run.BatchId, memoKey,
            UnknownOutcomeResolution.AdoptResult, adoption);
        Assert.Equal(ProductionBatchState.Paused, replayed.State);
        Assert.Null(replayed.HoldReason);

        var resolutions = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.LlmResolution, 100),
            _fixture.Scope, _fixture.Author);
        Assert.Single(resolutions);
        var operations = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.Operation, 100),
            _fixture.Scope, _fixture.Author);
        Assert.Single(operations, record => record.RecordId.EndsWith(":op:resolve-replay", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resolve_StateCasLosesToConcurrentPause_DoesNotAdvanceOrClaimSuccess()
    {
        var run = await BlockOutcomeUnknownAsync();
        var memoKey = (await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId)).PendingUnknownCall!.MemoKey;

        var injected = 0;
        var racing = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeAppendRecordAsync = async (kind, _) =>
            {
                if (kind == NovelRecordKinds.BatchState && Interlocked.Exchange(ref injected, 1) == 0)
                {
                    var current = await _fixture.Store.GetRecordAsync(
                        _bookId, "main", NovelRecordKinds.BatchState, NovelIds.BatchStateId(run.BatchId),
                        _fixture.Scope, _fixture.Author).ConfigureAwait(false);
                    var body = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        batchId = run.BatchId,
                        state = ProductionBatchState.Paused.ToString(),
                        holdReason = ProductionHoldReason.UserRequest.ToString(),
                        detail = "concurrent-pause",
                    });
                    await _fixture.Store.AppendRecordsAsync(
                        new NovelRecordAppendRequest(
                            "concurrent-pause-state", _bookId, "main",
                            [new NovelRecordChange(
                                NovelRecordKinds.BatchState, NovelIds.BatchStateId(run.BatchId),
                                body,
                                ExpectedRevision: current?.Revision)]),
                        _fixture.Scope, _fixture.Author).ConfigureAwait(false);
                }

                return true;
            },
        };
        var service = ServiceOver(racing);

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ResolveUnknownOutcomeAsync(
                "resolve-race", Caller, _bookId, "main", run.BatchId, memoKey,
                UnknownOutcomeResolution.AdoptResult,
                new UnknownOutcomeAdoption(memoKey, ModelEnvelopes.Plan("竞争章纲"))));
        Assert.NotEqual(NovelErrorCodes.NotFound, failure.Failure.Code);

        var after = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Paused, after.State);
        Assert.Equal(ProductionHoldReason.UserRequest, after.HoldReason);
        var resolutions = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.LlmResolution, 100),
            _fixture.Scope, _fixture.Author);
        Assert.Empty(resolutions);
    }

    [Fact]
    public async Task Resolve_RecordWriteFailure_ReportsFailureAndStaysRetryable()
    {
        var run = await BlockOutcomeUnknownAsync();
        var memoKey = (await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId)).PendingUnknownCall!.MemoKey;

        var failOnce = 1;
        var failing = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeAppendRecord = (kind, _) =>
                !(kind == NovelRecordKinds.LlmResolution && Interlocked.Exchange(ref failOnce, 0) == 1),
        };
        var service = ServiceOver(failing);
        var adoption = new UnknownOutcomeAdoption(memoKey, ModelEnvelopes.Plan("重试章纲"));

        await Assert.ThrowsAsync<IOException>(async () =>
            await service.ResolveUnknownOutcomeAsync(
                "resolve-retry", Caller, _bookId, "main", run.BatchId, memoKey,
                UnknownOutcomeResolution.AdoptResult, adoption));

        var afterFailure = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, afterFailure.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, afterFailure.HoldReason);
        Assert.NotNull(afterFailure.PendingUnknownCall);

        var resolved = await service.ResolveUnknownOutcomeAsync(
            "resolve-retry", Caller, _bookId, "main", run.BatchId, memoKey,
            UnknownOutcomeResolution.AdoptResult, adoption);
        Assert.Equal(ProductionBatchState.Paused, resolved.State);
        Assert.Null(resolved.HoldReason);
    }

    [Fact]
    public async Task Resolve_StateRecordChangedBetweenValidationAndCas_DoesNotOverwriteWinner()
    {
        var run = await BlockOutcomeUnknownAsync();
        var memoKey = (await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId)).PendingUnknownCall!.MemoKey;

        var stateReads = 0;
        var injected = 0;
        var racing = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeGetRecord = async (kind, recordId) =>
            {
                if (kind != NovelRecordKinds.BatchState || recordId != NovelIds.BatchStateId(run.BatchId))
                {
                    return;
                }

                if (Volatile.Read(ref injected) == 1)
                {
                    return;
                }

                if (Interlocked.Increment(ref stateReads) != 2)
                {
                    return;
                }

                Interlocked.Exchange(ref injected, 1);
                await ServiceOver(_fixture.Store).CancelBatchAsync(
                    "concurrent-cancel", Caller, _bookId, "main", run.BatchId).ConfigureAwait(false);
            },
        };
        var service = ServiceOver(racing);

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ResolveUnknownOutcomeAsync(
                "resolve-toctou", Caller, _bookId, "main", run.BatchId, memoKey,
                UnknownOutcomeResolution.AdoptResult,
                new UnknownOutcomeAdoption(memoKey, ModelEnvelopes.Plan("竞争章纲"))));
        Assert.Equal(NovelProductionErrorCodes.InvalidState, failure.Failure.Code);

        var after = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, after.State);
        var resolutions = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.LlmResolution, 100),
            _fixture.Scope, _fixture.Author);
        Assert.Empty(resolutions);
    }

    [Fact]
    public async Task Resolve_ReplayAfterNewerUnknownCall_DoesNotClearNewerHold()
    {
        var run = await BlockOutcomeUnknownAsync();
        var service = run.Service;
        var batchId = run.BatchId;
        var firstMemo = (await service.GetBatchAsync(Caller, _bookId, "main", batchId)).PendingUnknownCall!.MemoKey;
        var adoptionA = new UnknownOutcomeAdoption(firstMemo, ModelEnvelopes.Plan("裁决甲"));
        await service.ResolveUnknownOutcomeAsync(
            "resolve-a", Caller, _bookId, "main", batchId, firstMemo,
            UnknownOutcomeResolution.AdoptResult, adoptionA);

        _model.Fail(new SimulatedCrashException("crash on second step"));
        var resumed = await ResumeAsync(run, requestId: "resume-after-a");
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await resumed.RunAsync());
        await resumed.RunAsync();
        var second = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        Assert.Equal(ProductionBatchState.Blocked, second.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, second.HoldReason);
        Assert.NotNull(second.PendingUnknownCall);
        Assert.NotEqual(firstMemo, second.PendingUnknownCall!.MemoKey);

        var forcedState = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchState, NovelIds.BatchStateId(batchId),
            _fixture.Scope, _fixture.Author);
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "force-paused-outcome-unknown", _bookId, "main",
                [new NovelRecordChange(
                    NovelRecordKinds.BatchState, NovelIds.BatchStateId(batchId),
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        batchId,
                        state = ProductionBatchState.Paused.ToString(),
                        holdReason = ProductionHoldReason.OutcomeUnknown.ToString(),
                        detail = "forced-legacy-shape",
                    }),
                    ExpectedRevision: forcedState?.Revision)]),
            _fixture.Scope, _fixture.Author);

        var resolutionsBefore = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.LlmResolution, 100),
            _fixture.Scope, _fixture.Author);
        var stateBefore = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchState, NovelIds.BatchStateId(batchId),
            _fixture.Scope, _fixture.Author);

        var replayed = await service.ResolveUnknownOutcomeAsync(
            "resolve-a", Caller, _bookId, "main", batchId, firstMemo,
            UnknownOutcomeResolution.AdoptResult, adoptionA);
        Assert.Equal(ProductionBatchState.Paused, replayed.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, replayed.HoldReason);
        Assert.Equal(second.PendingUnknownCall!.MemoKey, replayed.PendingUnknownCall?.MemoKey);

        var resolutionsAfter = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.LlmResolution, 100),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(resolutionsBefore.Count, resolutionsAfter.Count);
        var stateAfter = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchState, NovelIds.BatchStateId(batchId),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(stateBefore?.Revision, stateAfter?.Revision);
    }

    // ============================================================
    // 恢复（ResumeBatchAsync）的暂停世代身份与崩溃窗
    // ============================================================

    [Fact]
    public async Task Batch_ThreePauseResumeCycles_EachGetsItsOwnEpochAndTask()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var startTask = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        var seen = new List<string> { startTask };
        for (var cycle = 1; cycle <= 3; cycle++)
        {
            await service.PauseBatchAsync($"pause-{cycle}", Caller, _bookId, "main", batch.BatchId);
            var taskId = await service.ResumeBatchAsync($"resume-{cycle}", Caller, _bookId, "main", batch.BatchId);
            Assert.DoesNotContain(taskId, seen);
            seen.Add(taskId);
            Assert.Equal(ProductionBatchState.Running,
                (await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId)).State);
        }

        Assert.Equal(4, seen.Count);
        Assert.Equal(4, durable.Creates.Select(item => item.TaskId).Distinct().Count());
    }

    [Fact]
    public async Task Batch_ConcurrentResume_WinnerClaimsInsideLoserWindow_SingleGeneration()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var createsBefore = durable.Creates.Count;

        var injected = 0;
        var racing = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeAppendRecordAsync = async (kind, _) =>
            {
                if (kind == NovelRecordKinds.BatchTask && Interlocked.Exchange(ref injected, 1) == 0)
                {
                    await CreateService(durable).ResumeBatchAsync(
                        "resume-winner", Caller, _bookId, "main", batch.BatchId).ConfigureAwait(false);
                }

                return true;
            },
        };
        var loser = new NovelProductionService(
            racing,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

        var loserTask = await loser.ResumeBatchAsync("resume-loser", Caller, _bookId, "main", batch.BatchId);
        var winnerTask = durable.Creates[^1].TaskId;
        Assert.Equal(winnerTask, loserTask);
        Assert.Single(durable.Creates.Skip(createsBefore).Select(item => item.TaskId).Distinct());
    }

    [Fact]
    public async Task Batch_ResumeLosesToCancelBetweenValidationAndClaim_NoReceiptNoGeneration()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var createsBefore = durable.Creates.Count;

        var injected = 0;
        var racing = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeGetRecord = async (kind, recordId) =>
            {
                if (kind != NovelRecordKinds.BatchState || recordId != NovelIds.BatchStateId(batch.BatchId))
                {
                    return;
                }

                if (Interlocked.Increment(ref injected) != 2)
                {
                    return;
                }

                await CreateService(durable).CancelBatchAsync(
                    "cancel-race", Caller, _bookId, "main", batch.BatchId).ConfigureAwait(false);
            },
        };
        var loser = new NovelProductionService(
            racing,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await loser.ResumeBatchAsync("resume-lost", Caller, _bookId, "main", batch.BatchId));
        // 入口读到的是 Paused（这一代暂停），CAS 前被 Cancel —— 本次恢复验证过的世代已失效，
        // 报并发失效而不是接管终态；调用方重新读取后会拿到 invalid-state。
        Assert.Equal(NovelErrorCodes.StaleRevision, failure.Failure.Code);

        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, after.State);
        Assert.Equal(createsBefore, durable.Creates.Count);
        var operations = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.Operation, 200),
            _fixture.Scope, _fixture.Author);
        Assert.DoesNotContain(operations, record => record.RecordId.EndsWith(":op:resume-lost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Batch_RunningEpochIdentityComesFromActiveRecord_NotFromStateRevisionMath()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var resumeTask = await service.ResumeBatchAsync("resume-1", Caller, _bookId, "main", batch.BatchId);

        // 引擎每写一次 inflight/正文都会重写 Running 状态记录并递增 revision：
        // 模拟这一步之后，同轮再次 Resume 必须仍拿回同一个任务（不能按 stateRevision 反推）。
        var runningState = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchState, NovelIds.BatchStateId(batch.BatchId),
            _fixture.Scope, _fixture.Author);
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "engine-step-state", _bookId, "main",
                [new NovelRecordChange(
                    NovelRecordKinds.BatchState, NovelIds.BatchStateId(batch.BatchId),
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        batchId = batch.BatchId,
                        state = ProductionBatchState.Running.ToString(),
                        holdReason = (string?)null,
                        detail = "engine-step",
                    }),
                    ExpectedRevision: runningState?.Revision)]),
            _fixture.Scope, _fixture.Author);

        var again = await service.ResumeBatchAsync("resume-same-epoch", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(resumeTask, again);

        // 迟到的旧恢复也只能拿回当前 active 的任务，不能换掉 active。
        var stale = await service.ResumeBatchAsync("resume-stale", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(resumeTask, stale);
        var activeRecord = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchTask, NovelIds.ActiveTaskId(batch.BatchId),
            _fixture.Scope, _fixture.Author);
        using var activeJson = System.Text.Json.JsonDocument.Parse(activeRecord!.BodyJson);
        Assert.Equal(resumeTask, activeJson.RootElement.GetProperty("taskId").GetString());
    }

    [Fact]
    public async Task Batch_ResumeDurableCreateFailsAfterClaim_RestartCompletesSameTaskWithoutNewGeneration()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var createsBefore = durable.Creates.Count;

        // 崩溃窗口：claim + Paused→Running + active 换代已在同一事务发布，durable.CreateAsync 失败。
        durable.FailNextCreate = true;
        await Assert.ThrowsAsync<IOException>(async () =>
            await service.ResumeBatchAsync("resume-crash", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(ProductionBatchState.Running,
            (await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId)).State);

        // 进程重启：新 service 实例，同 requestId 重试 → 用冻结身份幂等补建同一个任务。
        var restarted = CreateService(durable);
        var resumed = await restarted.ResumeBatchAsync("resume-crash", Caller, _bookId, "main", batch.BatchId);
        Assert.Contains(durable.Creates.Skip(createsBefore), item => item.TaskId == resumed);
        Assert.Single(durable.Creates.Skip(createsBefore).Select(item => item.TaskId).Distinct());

        // 另一个 requestId 再恢复：仍然拿回同一个任务，仍不产生第二个世代。
        var otherRequest = await restarted.ResumeBatchAsync("resume-after-restart", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(resumed, otherRequest);
        Assert.Single(durable.Creates.Skip(createsBefore).Select(item => item.TaskId).Distinct());
    }

    [Fact]
    public async Task Batch_PauseAfterResumeClaimWithoutDurableTask_CommitsAndSkipsMissingAbort()
    {
        var (service, durable, batchId, missingTaskId) = await PrepareResumeClaimWithoutDurableTaskAsync();
        var createsBefore = durable.Creates.Count;
        var abortsBefore = durable.Aborts.Count;

        // 冻结清单里的任务从未建出来：AbortAsync 按契约抛 KeyNotFoundException，
        // Pause 仍必须成功——回执与 Paused 已同事务落盘，没有需要阻止的执行世代。
        var paused = await service.PauseBatchAsync("pause-after-crash", Caller, _bookId, "main", batchId);

        Assert.Equal(ProductionBatchState.Paused, paused.State);
        Assert.Equal(ProductionBatchState.Paused,
            (await service.GetBatchAsync(Caller, _bookId, "main", batchId)).State);
        var frozen = await ReadFrozenTaskIdsAsync("pause-after-crash", "pause");
        Assert.Contains(missingTaskId, frozen);
        // 逐个 abort 回执冻结的 id（遇到不存在的任务不中断），不多不少，也不为此补建任务。
        var aborts = durable.Aborts.Skip(abortsBefore).ToArray();
        Assert.Equal(frozen, aborts.Select(item => item.Id));
        Assert.All(aborts, item => Assert.Equal("user-pause", item.Reason));
        Assert.Contains(aborts, item => item.Id == missingTaskId);
        Assert.Equal(createsBefore, durable.Creates.Count);
        Assert.Null(await durable.GetAsync(missingTaskId));
    }

    [Fact]
    public async Task Batch_CancelAfterResumeClaimWithoutDurableTask_CommitsAndSkipsMissingAbort()
    {
        var (service, durable, batchId, missingTaskId) = await PrepareResumeClaimWithoutDurableTaskAsync();
        var createsBefore = durable.Creates.Count;
        var abortsBefore = durable.Aborts.Count;

        // 同一崩溃窗下 Cancel：回执与 Cancelled 已同事务落盘，冻结任务缺失不得让动作失败。
        var cancelled = await service.CancelBatchAsync("cancel-after-crash", Caller, _bookId, "main", batchId);

        Assert.Equal(ProductionBatchState.Cancelled, cancelled.State);
        Assert.Equal(ProductionBatchState.Cancelled,
            (await service.GetBatchAsync(Caller, _bookId, "main", batchId)).State);
        var frozen = await ReadFrozenTaskIdsAsync("cancel-after-crash", "cancel");
        Assert.Contains(missingTaskId, frozen);
        var aborts = durable.Aborts.Skip(abortsBefore).ToArray();
        Assert.Equal(frozen, aborts.Select(item => item.Id));
        Assert.All(aborts, item => Assert.Equal("user-cancel", item.Reason));
        Assert.Contains(aborts, item => item.Id == missingTaskId);
        Assert.Equal(createsBefore, durable.Creates.Count);
        Assert.Null(await durable.GetAsync(missingTaskId));
    }

    /// <summary>
    /// Resume 崩溃窗：claim + Paused→Running + active 换代 + 回执已在同一事务落盘，durable 创建失败，
    /// 任务没有建出来。返回此时 Pause/Cancel 会冻结进回执、但 durable store 里不存在的任务 id。
    /// </summary>
    private async Task<(NovelProductionService Service, RecordingDurableTasks Durable, string BatchId, string MissingTaskId)>
        PrepareResumeClaimWithoutDurableTaskAsync()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);

        durable.FailNextCreate = true;
        await Assert.ThrowsAsync<IOException>(async () =>
            await service.ResumeBatchAsync("resume-crash", Caller, _bookId, "main", batch.BatchId));

        // 权威 active 记录已换代到这次恢复 claim 的任务，但 durable 里没有它的记录。
        var activeRecord = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchTask, NovelIds.ActiveTaskId(batch.BatchId),
            _fixture.Scope, _fixture.Author);
        using var activeJson = JsonDocument.Parse(activeRecord!.BodyJson);
        var missingTaskId = activeJson.RootElement.GetProperty("taskId").GetString()!;
        Assert.Null(await durable.GetAsync(missingTaskId));
        Assert.DoesNotContain(durable.Creates, item => item.TaskId == missingTaskId);

        var running = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Running, running.State);
        Assert.Contains(missingTaskId, running.TaskIds);
        return (service, durable, batch.BatchId, missingTaskId);
    }

    /// <summary>读出状态动作回执（与状态同事务落盘）冻结的任务 id 清单。</summary>
    private async Task<IReadOnlyList<string>> ReadFrozenTaskIdsAsync(string requestId, string operation)
    {
        var receipts = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.Operation, 200),
            _fixture.Scope, _fixture.Author);
        var receipt = Assert.Single(receipts, record =>
            record.RecordId.EndsWith($":op:{requestId}", StringComparison.Ordinal));
        using var json = JsonDocument.Parse(receipt.BodyJson);
        Assert.Equal(operation, json.RootElement.GetProperty("operation").GetString());
        return json.RootElement.GetProperty("taskIds").EnumerateArray()
            .Select(item => item.GetString()!)
            .ToArray();
    }

    [Fact]
    public async Task Batch_ResumeReplayBindsActorInFingerprint_ButCreationUsesFrozenIdentity()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var createsBefore = durable.Creates.Count;

        // 崩溃窗：claim + Paused→Running + active + 回执都已发布，durable 创建失败。
        durable.FailNextCreate = true;
        await Assert.ThrowsAsync<IOException>(async () =>
            await service.ResumeBatchAsync("resume-frozen", Caller, _bookId, "main", batch.BatchId));

        var otherCaller = new NovelCaller(_fixture.Scope, _fixture.Agent);

        // ① 同一 requestId 由**另一个 actor** 重放：通用指纹含 actor，身份绑定不符 ⇒ 冲突。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await CreateService(durable).ResumeBatchAsync(
                "resume-frozen", otherCaller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);

        // ② 另一个 requestId 对已 Running 的同世代发恢复：它自己的回执记自己的 actor，
        //    但 durable 创建必须沿用原 claim 冻结的身份（原 requestId / 原 actor / 同 TaskId）。
        var resumed = await CreateService(durable).ResumeBatchAsync(
            "resume-other", otherCaller, _bookId, "main", batch.BatchId);
        var created = Assert.Single(durable.Creates.Skip(createsBefore));
        Assert.Equal(resumed, created.TaskId);
        Assert.Equal("resume-frozen", created.RequestId);
        var input = created.Input.Deserialize<FrozenBatchInput>(
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(Caller.Actor.Kind.ToString(), input.CallerActorKind);
        Assert.Equal(Caller.Actor.Id, input.CallerActorId);
        Assert.Equal(Caller.Scope.OwnerId, input.OwnerId);

        // ③ 回执 actor 绑定：同 requestId 换回原 actor 重放 ⇒ 冲突；用发起它的 actor 重放 ⇒ 同一任务。
        var wrongActor = await Assert.ThrowsAsync<NovelException>(async () =>
            await CreateService(durable).ResumeBatchAsync(
                "resume-other", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, wrongActor.Failure.Code);
        var sameActor = await CreateService(durable).ResumeBatchAsync(
            "resume-other", otherCaller, _bookId, "main", batch.BatchId);
        Assert.Equal(resumed, sameActor);
    }

    /// <summary>`BatchJson.BatchInput` 的可读投影（生产类型是 internal）。</summary>
    private sealed record FrozenBatchInput(
        string BatchId, string BookId, string BranchId, string OwnerId, string AuthorityRef,
        string? TenantId, string? WorkspaceId, string CallerActorKind, string CallerActorId);

    [Fact]
    public async Task Batch_ResumeClaimsOperationReceiptAtomically_SoPauseCannotStealTheRequestId()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);

        // claim/state/active 与 Operation 回执在同一事务里占用同一个 requestId。
        var resumed = await service.ResumeBatchAsync("shared-request", Caller, _bookId, "main", batch.BatchId);

        // 同一 requestId 再被 Pause 占用回执必须冲突（不能覆盖掉恢复的回执）。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.PauseBatchAsync("shared-request", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);

        // 恢复仍然可重放：同 requestId 同载荷返回同一个任务。
        var replayed = await service.ResumeBatchAsync("shared-request", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(resumed, replayed);
    }

    [Fact]
    public async Task Batch_ResumeReplayWithReceiptButNoDurableTask_EnsuresBeforeReturning()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var createsBefore = durable.Creates.Count;

        // 回执与 claim/state/active 都落了，但 durable 创建失败（回执早于实建）。
        durable.FailNextCreate = true;
        await Assert.ThrowsAsync<IOException>(async () =>
            await service.ResumeBatchAsync("resume-receipt-first", Caller, _bookId, "main", batch.BatchId));

        // 重放：必须先 Ensure 出那个任务再返回，不能直接返回一个不存在的 id。
        var replayed = await CreateService(durable).ResumeBatchAsync(
            "resume-receipt-first", Caller, _bookId, "main", batch.BatchId);
        Assert.Contains(durable.Creates.Skip(createsBefore), item => item.TaskId == replayed);
        Assert.Single(durable.Creates.Skip(createsBefore).Select(item => item.TaskId).Distinct());
    }

    [Fact]
    public async Task Batch_OperationReceiptDenied_IsNotTreatedAsSuccess()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        // 回执写入被拒绝（未写入、未抛异常）：读不到同载荷回执就必须失败，不能把 Pause 做成“成功”。
        var denying = new InterceptingNovelStore(_fixture.Store)
        {
            DenyAppendRecord = (kind, _) => kind == NovelRecordKinds.Operation
                ? new NovelCommitResult(
                    NovelCommitStatus.ScopeDenied,
                    Denied: new NovelFailure(NovelErrorCodes.ScopeDenied, "operation receipts are denied here"))
                : null,
        };
        var blocked = new NovelProductionService(
            denying,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

        var rejected = await Assert.ThrowsAsync<NovelException>(async () =>
            await blocked.PauseBatchAsync("pause-denied", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.ScopeDenied, rejected.Failure.Code);

        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Running, after.State);
    }

    [Fact]
    public async Task Batch_OperationReceiptConflictWithOtherAction_RejectsTheSecondAction()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        // Approve/Pause/Resume/Cancel 共用一个 Operation 记录命名空间：requestId 已被 Approve 占用，
        // Pause 用同一 requestId 必须被拒绝（同载荷重放才算成功）。
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.PauseBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
        Assert.Equal(ProductionBatchState.Running,
            (await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId)).State);
    }

    [Fact]
    public async Task Batch_ResumeAba_LateResumeCannotOverwriteNewerPause()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);

        var before = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchState, NovelIds.BatchStateId(batch.BatchId),
            _fixture.Scope, _fixture.Author);
        var createsBefore = durable.Creates.Count;

        // 入口读到 Pause(p1, rev r2) 之后、CAS 之前：并发 Resume(y)（Running）+ Pause(p2)（Paused, 新 revision）。
        var stateReads = 0;
        var injected = 0;
        var racing = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeGetRecord = async (kind, recordId) =>
            {
                if (kind != NovelRecordKinds.BatchState || recordId != NovelIds.BatchStateId(batch.BatchId))
                {
                    return;
                }

                // 只有入口（ReadStateForActionAsync）那次读之后才插桩，避免打断插桩自身的调用。
                if (Volatile.Read(ref injected) == 1)
                {
                    return;
                }

                if (Interlocked.Increment(ref stateReads) != 2)
                {
                    return;
                }

                Interlocked.Exchange(ref injected, 1);
                await CreateService(durable).ResumeBatchAsync(
                    "resume-y", Caller, _bookId, "main", batch.BatchId).ConfigureAwait(false);
                await CreateService(durable).PauseBatchAsync(
                    "pause-p2", Caller, _bookId, "main", batch.BatchId).ConfigureAwait(false);
            },
        };
        var stale = new NovelProductionService(
            racing,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await stale.ResumeBatchAsync("resume-x", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelErrorCodes.StaleRevision, failure.Failure.Code);

        // p2 的暂停保持有效：状态、修订、active 与执行世代数都不变。
        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Paused, after.State);
        var stateAfter = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchState, NovelIds.BatchStateId(batch.BatchId),
            _fixture.Scope, _fixture.Author);
        Assert.True(stateAfter!.Revision > before!.Revision, "p2 之后修订必须已经前进");
        var activeAfter = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.BatchTask, NovelIds.ActiveTaskId(batch.BatchId),
            _fixture.Scope, _fixture.Author);
        using (var activeJson = System.Text.Json.JsonDocument.Parse(activeAfter!.BodyJson))
        {
            Assert.Equal("resume-y", activeJson.RootElement.GetProperty("requestId").GetString());
        }

        Assert.Single(durable.Creates.Skip(createsBefore).Select(item => item.TaskId).Distinct());
        // 旧 Resume 既没有建任务，也没有留下自己的回执。
        var operations = await _fixture.Store.QueryRecordsAsync(
            new NovelRecordQuery(_bookId, "main", NovelRecordKinds.Operation, 200),
            _fixture.Scope, _fixture.Author);
        Assert.DoesNotContain(operations,
            record => record.RecordId.EndsWith(":op:resume-x", StringComparison.Ordinal));

        // 用新的请求重新读取后可以正常恢复 p2。
        var resumed = await service.ResumeBatchAsync("resume-after-aba", Caller, _bookId, "main", batch.BatchId);
        Assert.DoesNotContain(resumed, new[] { "resume-y" });
        Assert.Equal(ProductionBatchState.Running,
            (await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId)).State);
    }

    [Fact]
    public async Task Resolve_ScopeDeniedKeepsItsOwnFailureCode()
    {
        var run = await BlockOutcomeUnknownAsync();
        var memoKey = (await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId)).PendingUnknownCall!.MemoKey;

        var denying = new InterceptingNovelStore(_fixture.Store)
        {
            DenyAppendRecord = (kind, _) => kind == NovelRecordKinds.LlmResolution
                ? new NovelCommitResult(
                    NovelCommitStatus.ScopeDenied,
                    Denied: new NovelFailure(NovelErrorCodes.ScopeDenied, "resolution is not in the write scope"))
                : null,
        };
        var service = ServiceOver(denying);

        var rejected = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ResolveUnknownOutcomeAsync(
                "resolve-denied", Caller, _bookId, "main", run.BatchId, memoKey,
                UnknownOutcomeResolution.SkipStep));
        // 授权拒绝不能被降级成并发冲突（换 requestId 重试永远不会成功）。
        Assert.Equal(NovelErrorCodes.ScopeDenied, rejected.Failure.Code);

        var after = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Blocked, after.State);
        Assert.Equal(ProductionHoldReason.OutcomeUnknown, after.HoldReason);
    }

    private async Task<string> DumpAsync(NovelProductionService service, string batchId)
    {
        var batch = await service.GetBatchAsync(Caller, _bookId, "main", batchId);
        return $"{batch.State}/{batch.HoldReason}/{batch.HoldDetail}";
    }

    private bool _progressFailureInjected;

    private bool FailProgressOnce()
    {
        if (_progressFailureInjected)
        {
            return false;
        }

        _progressFailureInjected = true;
        return true;
    }

    [Fact]
    public async Task Batch_CommitMarkerRecovery_RecordsOwnRevisionAndSpend_NotAuthorsNewerRevision()
    {
        var durable = new RecordingDurableTasks();
        var failingStore = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeAppendRecord = (kind, _) =>
                !(kind == NovelRecordKinds.Progress && FailProgressOnce()),
        };
        var service = new NovelProductionService(
            failingStore,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                failingStore,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            taskId);
        harness.WithInput(durable.Creates[^1].Input);

        // 章纲已提交（outline r2，费用 1），随后 progress 写入失败。
        await Assert.ThrowsAsync<IOException>(async () => await harness.RunAsync());

        // 作者在窗口期改了总纲（r3）：恢复不得把作者的新修订当成“批次自己写入”。
        await _fixture.AuthorEditAsync(
            _bookId, "main", "volume-outline", "plan", "作者窗口期改写", NovelDocumentKind.Outline,
            "author-in-window");

        await harness.RunAsync();

        // 费用没有因为 marker 恢复而漏记：章纲那次算 1 次调用。
        var batchAfter = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(1, batchAfter.Spend.ModelCalls);
        // readset 仍以“本批写入的 r2”为准 → 作者 r3 被识别为外部改动，暂停重取，不覆盖。
        Assert.Equal(ProductionBatchState.Paused, batchAfter.State);
        Assert.Equal(ProductionHoldReason.StaleContext, batchAfter.HoldReason);
        Assert.Contains("作者窗口期改写",
            await _fixture.DocumentTextAsync(_bookId, "volume-outline"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_StartAfterPause_DoesNotResurrectRunning()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);

        // Start 与 Pause 竞争：先暂停，再用一个新的 Start（未记录过）尝试启动。
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);

        var invalid = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.StartBatchAsync("start-2", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelProductionErrorCodes.InvalidState, invalid.Failure.Code);

        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Paused, after.State);
    }

    [Fact]
    public async Task Batch_ResumeEpochFence_RejectsOldTaskCommitInSameTransaction()
    {
        var run = await PrepareAsync(Proposal());
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        run.Harness.CrashBeforeCommitAtPhase = ("inflight:ch1:plan", 1);
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await run.Harness.RunAsync());

        await run.Service.PauseBatchAsync("pause-1", Caller, _bookId, "main", run.BatchId);
        var resumed = await ResumeAsync(run);

        // 旧代任务被重新认领：执行权 CAS 与写入同事务，既不能落盘也不能把状态改回 Running。
        await run.Harness.RunAsync();
        // 总纲仍是种子内容（旧代没有覆盖它）。
        Assert.Equal("第一章：归乡",
            await _fixture.DocumentTextAsync(_bookId, NovelIds.OutlineDocumentId));
        // 状态属于新代（Resume 已置 Running），旧代不能把它改回去、也不能写稿。
        var afterOld = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Running, afterOld.State);
        Assert.Equal(0, afterOld.Spend.ModelCalls);

        _model.Reply(ModelEnvelopes.Chapter());
        await resumed.RunAsync();
        Assert.NotNull(await _fixture.DocumentTextAsync(_bookId, NovelIds.OutlineDocumentId));
    }

    [Fact]
    public async Task Batch_StructureReuse_KeepsSingleChapterNodeForTrialChapter()
    {
        // N06 选向已为 chapter-0001 建过一个章节节点（不同 node id），N07 写稿必须复用它。
        var book = await _fixture.CreateEmptyBookAsync(title: "试写书", requestId: "open-trial");
        _model.Reply(ModelEnvelopes.Concepts());
        var planning = new NovelPlanningService(
            _fixture.Store,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"));
        var generated = await planning.GenerateConceptsAsync(
            "concepts-trial", Caller, new OpeningBrief(
                "brief-trial", book.BookId, "试写", ["悬疑"], []));
        await planning.DecideDirectionAsync(
            "decide-trial", Caller, book.BookId, "main",
            new DirectionChoice(generated.Concepts[0].ConceptId, [], [], [], null));

        var snapshot = await _fixture.SnapshotAsync(book.BookId);
        var planRevision = snapshot.DocumentRevisions[NovelIds.OutlineDocumentId];
        var contractRevision = snapshot.IntentRevision!.Revision;
        _planRevision = planRevision;
        _contractRevision = contractRevision;

        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var proposal = new BatchProposal(
            book.BookId, "main", planRevision, contractRevision,
            [
                new NovelDocumentRef(NovelIds.OutlineDocumentId, planRevision),
                new NovelDocumentRef(NovelIds.ContractDocumentId, contractRevision),
            ],
            1, 1,
            new ProductionBudget(4, MaxRepairRounds: 0),
            new ProductionStopConditions(),
            ContextTokenBudget: 6000);
        var batch = await service.ProposeBatchAsync("batch-trial", Caller, proposal);
        await service.ApproveBatchAsync("approve-trial", Caller, book.BookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync(
            "start-trial", Caller, book.BookId, "main", batch.BatchId);

        _model.Reply(ModelEnvelopes.Plan("试写章纲")).Reply(
            ModelEnvelopes.Chapter("第一章（试写）", "试写正文。"));
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _fixture.Store,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            taskId);
        harness.WithInput(durable.Creates[^1].Input);
        await harness.RunAsync();
        var after = await _fixture.SnapshotAsync(book.BookId);
        var nodesForChapter = after.Structure
            .Where(node => node.Kind == NovelStructureNodeKind.Chapter &&
                node.DocumentId == NovelIds.TrialChapterDocumentId)
            .ToArray();
        Assert.Single(nodesForChapter);
    }

    [Fact]
    public async Task Baselines_PinnedAtGeneration_AllowHeadToAdvance_ButRejectPinOnlyChange()
    {
        // 生成时固定 Canon/Intent 指针；head 前进（本批自己的写入）不影响后续提交。
        var snapshot = await _fixture.SnapshotAsync(_bookId);
        var pinned = new NovelBaselineDependency(snapshot.CanonRevision, snapshot.IntentRevision);
        var created = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "baseline-probe-1",
                new NovelReadSet([], Complete: true, Baselines: pinned),
                new NovelWriteScope(_bookId, "main", ["probe"], [NovelWriteOperation.CreateDocument]),
                [
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: "probe",
                        DocumentKind: NovelDocumentKind.Custom,
                        Title: "探针",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("body", "v1")]),
                ],
                BaseSnapshot: snapshot),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, created.Status);

        // 作者只把 Intent 指针改到另一个修订（head 前进但基线文档内容未变）。
        var contract = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.ContractDocumentId),
            _fixture.Scope, _fixture.Author);
        var recontract = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "baseline-recontract",
                new NovelReadSet([]),
                new NovelWriteScope(
                    _bookId, "main", [NovelIds.ContractDocumentId],
                    [NovelWriteOperation.EditBlocks, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: NovelIds.ContractDocumentId,
                        ExpectedRevision: contract!.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(contract.Blocks[0].BlockId, NovelBlockPatchKind.Upsert,
                                "不使用：系统流（收紧）", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                BaseSnapshot: await _fixture.SnapshotAsync(_bookId),
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef(NovelIds.ContractDocumentId, 0),
                    ExpectedIntent: snapshot.IntentRevision,
                    IntentFollowsWrite: true)),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, recontract.Status);

        // 基于旧基线的提交必须被拒绝（即使基线文档修订本身没变）。
        var head = await _fixture.SnapshotAsync(_bookId);
        var stale = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "baseline-probe-2",
                new NovelReadSet([], Complete: true, Baselines: pinned),
                new NovelWriteScope(_bookId, "main", ["probe"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: "probe",
                        ExpectedRevision: 1,
                        BlockPatches:
                        [
                            new NovelBlockPatch("body", NovelBlockPatchKind.Upsert, "v2",
                                Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                BaseSnapshot: head),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Conflict, stale.Status);
        Assert.Equal(NovelErrorCodes.ReadSetChanged, stale.Conflict!.Code);
    }

    [Fact]
    public async Task Batch_AuthorRepinsIntentDuringGeneration_RejectsStaleResult()
    {
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        // 章纲已调用并 memo 落盘，但 apply 尚未提交。
        run.Harness.CrashBeforeCommitAtPhase = ("inflight:ch1:plan", 1);
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await run.Harness.RunAsync());

        // 作者只把 Intent 指针改到契约的新修订（原总纲没被改）。
        var contract = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.ContractDocumentId),
            _fixture.Scope, _fixture.Author);
        var before = await _fixture.SnapshotAsync(_bookId);
        var repinned = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "author-repin",
                new NovelReadSet([]),
                new NovelWriteScope(
                    _bookId, "main", [NovelIds.ContractDocumentId],
                    [NovelWriteOperation.EditBlocks, NovelWriteOperation.UpdateAuthorIntent]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        DocumentId: NovelIds.ContractDocumentId,
                        ExpectedRevision: contract!.Revision,
                        BlockPatches:
                        [
                            new NovelBlockPatch(contract.Blocks[0].BlockId, NovelBlockPatchKind.Upsert,
                                "不使用：系统流；禁用穿越", Ownership: NovelBlockOwnership.AiManaged),
                        ]),
                ],
                BaseSnapshot: before,
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef(NovelIds.ContractDocumentId, 0),
                    ExpectedIntent: before.IntentRevision,
                    IntentFollowsWrite: true)),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, repinned.Status);

        // 继续同一任务：旧的生成结果基于旧 pin，提交必须失败并暂停（不覆盖、不静默）。
        await run.Harness.RunAsync();

        var paused = await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Paused, paused.State);
        Assert.Equal(ProductionHoldReason.StaleContext, paused.HoldReason);
        Assert.Equal("第一章：归乡",
            await _fixture.DocumentTextAsync(_bookId, NovelIds.OutlineDocumentId));
    }

    [Fact]
    public async Task Batch_ConcurrentResume_SingleWinnerForOnePauseEpoch()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        var createsBefore = durable.Creates.Count;

        // 同一次暂停上的两个并发 Resume（不同 requestId）：只允许一个执行世代。
        var first = service.ResumeBatchAsync("resume-a", Caller, _bookId, "main", batch.BatchId).AsTask();
        var second = service.ResumeBatchAsync("resume-b", Caller, _bookId, "main", batch.BatchId).AsTask();
        var ids = await Task.WhenAll(first, second);

        Assert.Equal(ids[0], ids[1]);
        // 只允许一个执行世代：新增的 durable 任务只有一个（重复 CreateAsync 是幂等补建，不算新世代）。
        Assert.Single(durable.Creates.Skip(createsBefore).Select(item => item.TaskId).Distinct());
    }

    [Fact]
    public async Task Batch_QueuedTaskAfterPause_DoesNotResurrectRunning_OrStartAnyStep()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);
        // 作者在任务被调度认领之前暂停：旧任务随后仍可能被重新认领。
        await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);

        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _fixture.Store,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            taskId);
        harness.WithInput(durable.Creates[^1].Input);

        await harness.RunAsync();

        // Init 只接 Approved/Running：Paused 必须走作者 Resume，旧任务不得复活执行。
        Assert.Equal(ProductionBatchState.Paused,
            (await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId)).State);
        Assert.Empty(_model.Calls);
        Assert.Null(await _fixture.DocumentTextAsync(_bookId, NovelIds.ChapterDocumentId(1)));
    }

    /// <summary>
    /// 备好“所有单元已完成、批次 Running、新一代 Init 即将进入无剩余单元收尾”的现场：
    /// 首代在最后一章简报收尾写 Completed 之前被作者暂停（批次停在 Paused，所有简报已落盘），
    /// 随后作者 Resume 拿到新一代任务。返回的 <c>Engine</c> 工厂可套任意拦截 store 跑这一代 Init。
    /// </summary>
    private async Task<(NovelProductionService Service, string BatchId, string ResumeTaskId, RecordingDurableTasks Durable)>
        PrepareAllUnitsDonePausedThenResumedAsync()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        var briefWritten = false;
        var paused = false;
        var store = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeAppendRecordAsync = async (kind, _) =>
            {
                if (kind == NovelRecordKinds.ChapterBrief)
                {
                    briefWritten = true;
                }
                else if (kind == NovelRecordKinds.BatchState && briefWritten && !paused)
                {
                    // 简报已落盘、收尾 Completed 写入之前作者暂停。
                    paused = true;
                    await service.PauseBatchAsync("pause-last", Caller, _bookId, "main", batch.BatchId)
                        .ConfigureAwait(false);
                }

                return true;
            },
        };
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var first = new DurableTaskHarness(
            new NovelBatchEngine(
                store,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            taskId);
        first.WithInput(durable.Creates[^1].Input);
        await first.RunAsync();
        Assert.True(paused);
        Assert.Equal(ProductionBatchState.Paused,
            (await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId)).State);

        var resumeTaskId = await service.ResumeBatchAsync("resume-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Running,
            (await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId)).State);
        return (service, batch.BatchId, resumeTaskId, durable);
    }

    [Fact]
    public async Task Batch_InitNoRemainingUnits_PauseBeforeCompletedWrite_KeepsPausedAndReportsIncomplete()
    {
        var (service, batchId, resumeTaskId, durable) = await PrepareAllUnitsDonePausedThenResumedAsync();

        var injected = 0;
        var racing = new InterceptingNovelStore(_fixture.Store)
        {
            // Init 已回读到 Running、将写 Completed 之前作者并发暂停。
            BeforeAppendRecordAsync = async (kind, _) =>
            {
                if (kind == NovelRecordKinds.BatchState && Interlocked.Exchange(ref injected, 1) == 0)
                {
                    await service.PauseBatchAsync("pause-race", Caller, _bookId, "main", batchId)
                        .ConfigureAwait(false);
                }

                return true;
            },
        };
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                racing,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            resumeTaskId);
        harness.WithInput(durable.Creates[^1].Input);

        var result = await harness.RunAsync();

        Assert.Equal(1, injected);
        // 暂停赢了：不得被覆盖成 Completed，任务也不得谎报 Completed。
        Assert.Equal(ProductionBatchState.Paused,
            (await service.GetBatchAsync(Caller, _bookId, "main", batchId)).State);
        var done = Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.NotEqual(DurableTaskOutcome.Completed, done.Outcome);

        // 作者随后 Resume，新一代 Init 正常收尾成 Completed。
        var again = await service.ResumeBatchAsync("resume-2", Caller, _bookId, "main", batchId);
        var finisher = CreateHarness(batchId, again, durable.Creates[^1].Input, context: _context);
        var finished = Assert.IsType<DurableTaskStepResult.Done>(await finisher.RunAsync());
        Assert.Equal(DurableTaskOutcome.Completed, finished.Outcome);
        Assert.Equal(ProductionBatchState.Completed,
            (await service.GetBatchAsync(Caller, _bookId, "main", batchId)).State);
    }

    [Fact]
    public async Task Batch_InitNoRemainingUnits_CancelBeforeCompletedWrite_StaysCancelledAndReportsIncomplete()
    {
        var (service, batchId, resumeTaskId, durable) = await PrepareAllUnitsDonePausedThenResumedAsync();

        var injected = 0;
        var racing = new InterceptingNovelStore(_fixture.Store)
        {
            BeforeAppendRecordAsync = async (kind, _) =>
            {
                if (kind == NovelRecordKinds.BatchState && Interlocked.Exchange(ref injected, 1) == 0)
                {
                    await service.CancelBatchAsync("cancel-race", Caller, _bookId, "main", batchId)
                        .ConfigureAwait(false);
                }

                return true;
            },
        };
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                racing,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            resumeTaskId);
        harness.WithInput(durable.Creates[^1].Input);

        var result = await harness.RunAsync();

        Assert.Equal(1, injected);
        // 取消赢了（终态不可逆）：批次保持 Cancelled，任务不得谎报 Completed。
        Assert.Equal(ProductionBatchState.Cancelled,
            (await service.GetBatchAsync(Caller, _bookId, "main", batchId)).State);
        var done = Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.NotEqual(DurableTaskOutcome.Completed, done.Outcome);
    }

    [Fact]
    public async Task Batch_PauseCommittedBeforeInflightClaim_CostsNoModelCall()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        var paused = false;
        var store = new InterceptingNovelStore(_fixture.Store)
        {
            // 章步已读完 Running，正要认领 in-flight（即即将发起付费调用）时作者暂停。
            BeforeAppendRecordAsync = async (kind, _) =>
            {
                if (kind == NovelRecordKinds.Inflight && !paused)
                {
                    await service.PauseBatchAsync("pause-race", Caller, _bookId, "main", batch.BatchId)
                        .ConfigureAwait(false);
                    paused = true;
                }

                return true;
            },
        };
        _model.Reply(ModelEnvelopes.Plan()).Reply(ModelEnvelopes.Chapter());
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                store,
                () => _model,
                () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null,
                () => _context),
            taskId);
        harness.WithInput(durable.Creates[^1].Input);

        await harness.RunAsync();

        // in-flight 认领与 batch-state CAS 同事务：暂停先赢 → 认领失败 → 零模型调用、零预算。
        Assert.Empty(_model.Calls);
        var after = await service.GetBatchAsync(Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Paused, after.State);
        Assert.Equal(0, after.Spend.ModelCalls);
    }

    [Fact]
    public async Task Service_ProposeAndOperations_AreRequestIdIdempotent()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var proposal = Proposal();

        var first = await service.ProposeBatchAsync("batch-1", Caller, proposal);
        var replayed = await service.ProposeBatchAsync("batch-1", Caller, proposal);
        Assert.Equal(first.BatchId, replayed.BatchId);
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ProposeBatchAsync(
                "batch-1", Caller, proposal with { ChapterEnd = 3 }));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);

        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", first.BatchId);
        // 同 requestId 重放：不因状态已推进报 invalid-state。
        var approveReplay = await service.ApproveBatchAsync(
            "approve-1", Caller, _bookId, "main", first.BatchId);
        Assert.Equal(ProductionBatchState.Approved, approveReplay.State);

        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", first.BatchId);
        var startReplay = await service.StartBatchAsync("start-1", Caller, _bookId, "main", first.BatchId);
        Assert.Equal(taskId, startReplay);
        Assert.Single(durable.Creates); // 重放没有创建第二个任务

        var paused = await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", first.BatchId);
        var pauseReplay = await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", first.BatchId);
        Assert.Equal(paused.State, pauseReplay.State);
        Assert.Equal(ProductionBatchState.Paused, pauseReplay.State);

        // 同 requestId 换成别的操作 → 视为异载荷。
        var crossOperation = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.CancelBatchAsync("start-1", Caller, _bookId, "main", first.BatchId));
        Assert.Equal(NovelErrorCodes.RequestConflict, crossOperation.Failure.Code);
    }

    [Fact]
    public async Task Service_PauseAndCancelAreStateGuarded()
    {
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync("batch-1", Caller, Proposal());
        await service.ApproveBatchAsync("approve-1", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync("start-1", Caller, _bookId, "main", batch.BatchId);

        var paused = await service.PauseBatchAsync("pause-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Paused, paused.State);
        Assert.Contains(durable.Aborts, item => item.Id == taskId && item.Reason == "user-pause");

        var cancelled = await service.CancelBatchAsync("cancel-1", Caller, _bookId, "main", batch.BatchId);
        Assert.Equal(ProductionBatchState.Cancelled, cancelled.State);
        var invalid = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ResumeBatchAsync("resume-1", Caller, _bookId, "main", batch.BatchId));
        Assert.Equal(NovelProductionErrorCodes.InvalidState, invalid.Failure.Code);
    }
}
