using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;
using Longe.Novel.Review;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// 方向关卡（#1049 缺口 / N13 场景 2）：计划步自报重大方向时，批次必须在下笔前停下等作者
/// 放行或否决；普通细节照常无人值守跑完。关卡不扩预算、不重跑已付费的计划、跨崩溃/重启仍生效，
/// 且没有绑定本计划指纹的作者放行记录时永远进不了正文起草。
/// </summary>
public sealed class NovelBatchDirectionGateTests : IAsyncLifetime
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

    /// <summary>计划信封：可声明方向影响（缺省 = 未声明）。</summary>
    private static string Plan(string? impact = null, params string[] notes)
        => impact is null
            ? ModelEnvelopes.Plan()
            : JsonSerializer.Serialize(new
            {
                plan = "本章把替人送终的活计推向旧案核心。",
                directionImpact = impact,
                directionNotes = notes,
            });

    /// <summary>把模型输出包进一层代码围栏（DeepSeek 一类模型的常见排版）。</summary>
    private static string Fence(string payload) => $"```json\n{payload}\n```";

    private NovelProductionService CreateService(RecordingDurableTasks? durable = null)
        => new(
            _fixture.Store,
            () => durable,
            () => _model,
            () => NovelModelStatus.AvailableOn("test", "scripted"),
            () => null,
            () => _context,
            () => durable is null ? null : new NovelBatchEngineAvailability(NovelTaskKinds.Batch, 1));

    private BatchProposal Proposal(
        int chapterEnd = 1, int maxModelCalls = 8, bool stopOnGateRequired = true)
        => new(
            _bookId, "main", _planRevision, _contractRevision,
            [
                new NovelDocumentRef("volume-outline", _planRevision),
                new NovelDocumentRef("creative-contract", _contractRevision),
            ],
            1, chapterEnd,
            new ProductionBudget(maxModelCalls, MaxRepairRounds: 1),
            new ProductionStopConditions(StopOnGateRequired: stopOnGateRequired),
            PovEntityId: "shen-yan",
            ContextTokenBudget: 6000);

    private DurableTaskHarness CreateHarness(string taskId, JsonElement input)
    {
        var harness = new DurableTaskHarness(
            new NovelBatchEngine(
                _fixture.Store, () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"),
                () => null, () => _context),
            taskId: taskId);
        harness.WithInput(input);
        return harness;
    }

    private sealed record Run(
        NovelProductionService Service,
        string BatchId,
        DurableTaskHarness Harness,
        RecordingDurableTasks Durable);

    private async Task<Run> PrepareAsync(BatchProposal proposal, string requestId = "gate-batch")
    {
        // 前一批次写过总纲后批准修订会前进：提案的读集必须取当前修订，否则批准必然 stale。
        var outline = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.OutlineDocumentId),
            _fixture.Scope, _fixture.Author);
        var contract = await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", "creative-contract"),
            _fixture.Scope, _fixture.Author);
        proposal = proposal with
        {
            ApprovedPlanRevision = outline?.Revision ?? proposal.ApprovedPlanRevision,
            ContractRevision = contract?.Revision ?? proposal.ContractRevision,
            ReadSet =
            [
                new NovelDocumentRef(NovelIds.OutlineDocumentId,
                    outline?.Revision ?? proposal.ApprovedPlanRevision),
                new NovelDocumentRef("creative-contract",
                    contract?.Revision ?? proposal.ContractRevision),
            ],
        };
        var durable = new RecordingDurableTasks();
        var service = CreateService(durable);
        var batch = await service.ProposeBatchAsync(requestId, Caller, proposal);
        await service.ApproveBatchAsync($"{requestId}-approve", Caller, _bookId, "main", batch.BatchId);
        var taskId = await service.StartBatchAsync(
            $"{requestId}-start", Caller, _bookId, "main", batch.BatchId);
        var harness = CreateHarness(taskId, durable.Creates[^1].Input);
        return new Run(service, batch.BatchId, harness, durable);
    }

    /// <summary>模型调用对应的步骤名（memo 键形如 <c>{batchId}:ch1:plan</c>）。</summary>
    private static string StepOf(NovelGenerationRequest request)
        => request.MemoKey[(request.MemoKey.LastIndexOf(':') + 1)..];

    private async Task<ProductionBatch> BatchAsync(Run run)
        => await run.Service.GetBatchAsync(Caller, _bookId, "main", run.BatchId);

    private async Task<NovelDocumentRevision?> ChapterAsync(int chapter)
        => await _fixture.Store.GetDocumentAsync(
            new NovelDocumentQuery(_bookId, "main", NovelIds.ChapterDocumentId(chapter)),
            _fixture.Scope, _fixture.Author);

    [Fact]
    public async Task MajorPlan_StopsBeforeDraft_WithoutSpendingAnotherCall()
    {
        _model.Reply(Plan("major", "主角这章就交出账册，旧案主线提前收束"))
            .Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());

        await run.Harness.RunAsync();

        // 计划之后立即停下：没有第二次模型调用，也没有落正文。
        Assert.Single(_model.Calls);
        Assert.Equal("plan", StepOf(_model.Calls[0]));
        Assert.Null(await ChapterAsync(1));

        var batch = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Paused, batch.State);
        Assert.Equal(ProductionHoldReason.GateRequired, batch.HoldReason);
        Assert.Equal(1, batch.Spend.ModelCalls);
        var gate = Assert.IsType<PendingDirectionGate>(batch.PendingDirectionGate);
        Assert.Equal(1, gate.Chapter);
        Assert.Equal(PlanDirectionImpact.Major, gate.Impact);
        Assert.Equal(NovelIds.Memo(run.BatchId, "ch1:plan"), gate.PlanMemoKey);
        Assert.Equal(64, gate.PlanFingerprint.Length);
        Assert.Contains(gate.Notes, note => note.Contains("旧案主线", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OrdinaryPlan_RunsUnattended_WithoutGate()
    {
        _model.Reply(Plan()).Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());

        var result = await run.Harness.RunAsync();

        Assert.IsType<DurableTaskStepResult.Done>(result);
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Completed, batch.State);
        Assert.Null(batch.PendingDirectionGate);
        Assert.Equal(2, batch.Spend.ModelCalls);
        Assert.NotNull(await ChapterAsync(1));
    }

    [Fact]
    public async Task UnrecognizedImpact_FailsClosedAsMajor()
    {
        _model.Reply(Plan("epic", "模型自造了一个未知等级")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());

        await run.Harness.RunAsync();

        Assert.Single(_model.Calls);
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionHoldReason.GateRequired, batch.HoldReason);
        Assert.Equal(PlanDirectionImpact.Major, batch.PendingDirectionGate!.Impact);
        Assert.Contains(batch.PendingDirectionGate.Notes,
            note => note.Contains("无法识别", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NonJsonPlan_FailsClosedAsMajor()
    {
        _model.Reply("本章照旧推进。").Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());

        await run.Harness.RunAsync();

        Assert.Single(_model.Calls);
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionHoldReason.GateRequired, batch.HoldReason);
    }

    [Fact]
    public async Task ApprovedGate_ResumesDraft_WithoutReplayingPlan()
    {
        _model.Reply(Plan("major", "让主角直接承认自己是凶手"))
            .Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        var decided = await run.Service.DecideDirectionGateAsync(
            "gate-approve-1", Caller, _bookId, "main", run.BatchId, gate.Chapter, gate.PlanFingerprint,
            DirectionGateDecision.Approve, "这个反转可以");

        Assert.Equal(ProductionBatchState.Running, decided.State);
        Assert.Null(decided.PendingDirectionGate);
        Assert.Null(decided.HoldReason);
        // 放行本身不产生模型调用：计划没有被重跑。
        Assert.Single(_model.Calls);

        var resumed = CreateHarness(decided.TaskIds[^1], run.Durable.Creates[^1].Input);
        var result = await resumed.RunAsync();

        Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.Equal(2, _model.Calls.Count);
        Assert.Equal(["plan", "draft"], _model.Calls.Select(StepOf).ToArray());
        Assert.NotNull(await ChapterAsync(1));
        Assert.Equal(ProductionBatchState.Completed, (await BatchAsync(run)).State);
    }

    [Fact]
    public async Task ApprovedGate_SurvivesRestart_BeforeDraftIsWritten()
    {
        _model.Reply(Plan("major", "主角阵营转换"))
            .Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;
        var decided = await run.Service.DecideDirectionGateAsync(
            "gate-approve-restart", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Approve);

        // 进程在起草任务提交任何东西之前崩溃：新一代任务从持久记录恢复。
        var crashed = CreateHarness(decided.TaskIds[^1], run.Durable.Creates[^1].Input);
        crashed.CrashBeforeCommitIndex = 1;
        await Assert.ThrowsAsync<SimulatedCrashException>(async () => await crashed.RunAsync());

        var restarted = CreateHarness(decided.TaskIds[^1], crashed.Record.Input).Restore(crashed.Record);
        var result = await restarted.RunAsync();

        Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.Equal(["plan", "draft"], _model.Calls.Select(StepOf).ToArray());
        Assert.NotNull(await ChapterAsync(1));
    }

    [Fact]
    public async Task RejectedGate_CancelsBatch_KeepingSpendAndExistingChapters()
    {
        _model.Reply(Plan("major", "把结局提前到第三章")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal(chapterEnd: 2));
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        var decided = await run.Service.DecideDirectionGateAsync(
            "gate-reject-1", Caller, _bookId, "main", run.BatchId, gate.Chapter, gate.PlanFingerprint,
            DirectionGateDecision.Reject, "结局不能提前");

        Assert.Equal(ProductionBatchState.Cancelled, decided.State);
        Assert.Equal("direction-rejected:ch1", decided.HoldDetail);
        Assert.Equal(1, decided.Spend.ModelCalls);
        Assert.Null(await ChapterAsync(1));
        Assert.Contains(run.Durable.Aborts, abort => abort.Id == run.Harness.Record.Id);
        // 取消后不再有任何调用：同一 durable 任务再跑也不会写稿。
        Assert.Single(_model.Calls);
    }

    [Fact]
    public async Task GateDecision_IsIdempotentPerRequestId_AndRejectsChangedPayload()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        var first = await run.Service.DecideDirectionGateAsync(
            "gate-replay", Caller, _bookId, "main", run.BatchId, gate.Chapter, gate.PlanFingerprint,
            DirectionGateDecision.Approve);
        var replay = await run.Service.DecideDirectionGateAsync(
            "gate-replay", Caller, _bookId, "main", run.BatchId, gate.Chapter, gate.PlanFingerprint,
            DirectionGateDecision.Approve);

        Assert.Equal(first.TaskIds, replay.TaskIds);
        // 重放只在批次仍停在等待态时才补续跑；已在执行/完成时不重复发续跑（否则会与在飞任务抢同一 claim）。
        Assert.NotEqual(ProductionBatchState.Paused, replay.State);
        // 放行只造出**一个**新一代任务：重放复用同一冻结身份（provider 按 TaskId 幂等）。
        Assert.Equal(2, run.Durable.Creates.Select(create => create.TaskId).Distinct().Count());
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await run.Service.DecideDirectionGateAsync(
                "gate-replay", Caller, _bookId, "main", run.BatchId, gate.Chapter,
                gate.PlanFingerprint, DirectionGateDecision.Reject));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
    }

    [Fact]
    public async Task Resume_WhileGateIsPending_IsRefusedWithGateRequired()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();

        var refused = await Assert.ThrowsAsync<NovelException>(async () =>
            await run.Service.ResumeBatchAsync("resume-past-gate", Caller, _bookId, "main", run.BatchId));

        Assert.Equal(NovelProductionErrorCodes.GateRequired, refused.Failure.Code);
        Assert.Single(run.Durable.Creates); // 没有偷偷建出新的执行任务
        Assert.Single(_model.Calls);
    }

    [Fact]
    public async Task AgentCannotDecideGate()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        var forbidden = await Assert.ThrowsAsync<NovelException>(async () =>
            await run.Service.DecideDirectionGateAsync(
                "gate-agent", new NovelCaller(_fixture.Scope, _fixture.Agent), _bookId, "main",
                run.BatchId, gate.Chapter, gate.PlanFingerprint, DirectionGateDecision.Approve));

        Assert.Equal(NovelErrorCodes.Forbidden, forbidden.Failure.Code);
        var unchanged = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Paused, unchanged.State);
        Assert.NotNull(unchanged.PendingDirectionGate);
        Assert.Single(run.Durable.Creates);
    }

    [Fact]
    public async Task StalePlanFingerprint_IsRefused()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        var stale = await Assert.ThrowsAsync<NovelException>(async () =>
            await run.Service.DecideDirectionGateAsync(
                "gate-stale", Caller, _bookId, "main", run.BatchId, gate.Chapter,
                new string('0', 64), DirectionGateDecision.Approve));

        Assert.Equal(NovelErrorCodes.StaleRevision, stale.Failure.Code);
        Assert.Single(run.Durable.Creates);
        Assert.Equal(ProductionBatchState.Paused, (await BatchAsync(run)).State);
    }

    [Fact]
    public async Task GateDoesNotExpandBudget()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal(maxModelCalls: 1));
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        await run.Service.DecideDirectionGateAsync(
            "gate-budget", Caller, _bookId, "main", run.BatchId, gate.Chapter, gate.PlanFingerprint,
            DirectionGateDecision.Approve);
        var resumed = CreateHarness((await BatchAsync(run)).TaskIds[^1], run.Durable.Creates[^1].Input);
        await resumed.RunAsync();

        // 预算仍是 1 次：放行只是解除关卡，没有给起草开新的额度。
        var batch = await BatchAsync(run);
        Assert.Equal(1, batch.Budget.MaxModelCalls);
        Assert.Equal(1, batch.Spend.ModelCalls);
        Assert.Equal(ProductionBatchState.Blocked, batch.State);
        Assert.Equal(ProductionHoldReason.BudgetExhausted, batch.HoldReason);
        Assert.Single(_model.Calls);
        Assert.Null(await ChapterAsync(1));
    }

    [Fact]
    public async Task PlanPrompt_TeachesDirectionFields()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal());

        await run.Harness.RunAsync();

        // 真实模型只会给提示里写出来的字段：字段契约必须逐字出现在计划步系统提示里，
        // 否则关卡只会在写着 directionImpact 的测试 fixture 里成立。
        var system = _model.Calls[0].SystemPrompt;
        Assert.Contains("directionImpact", system, StringComparison.Ordinal);
        Assert.Contains("directionNotes", system, StringComparison.Ordinal);
        Assert.Contains("major", system, StringComparison.Ordinal);
        Assert.Contains("minor", system, StringComparison.Ordinal);
        Assert.Contains("none", system, StringComparison.Ordinal);
        Assert.Contains("作者", system, StringComparison.Ordinal);
        // 提示只给字段契约与判据：写“标 major 会被拦下”会诱导模型为了不被拦而少报，
        // 那会让关卡在“模型学会了绕开它”的意义上变成死代码。
        Assert.DoesNotContain("不会起草", system, StringComparison.Ordinal);
        Assert.DoesNotContain("必须先确认", system, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FencedMajorPlan_GatesWithSameFingerprintAsUnfenced()
    {
        _model.Reply(Plan("major", "换主角"));
        var plainRun = await PrepareAsync(Proposal(), "plain-batch");
        await plainRun.Harness.RunAsync();
        var plain = (await BatchAsync(plainRun)).PendingDirectionGate!;

        _model.Reply(Fence(Plan("major", "换主角"))).Reply(ModelEnvelopes.Chapter());
        var fencedRun = await PrepareAsync(Proposal(), "fenced-batch");
        await fencedRun.Harness.RunAsync();

        // 围栏计划同样被判为 major 并停下，且指纹与无围栏的同一份计划一致（围栏不是内容）。
        Assert.Equal(2, _model.Calls.Count);
        var fencedBatch = await BatchAsync(fencedRun);
        Assert.Equal(ProductionHoldReason.GateRequired, fencedBatch.HoldReason);
        var fenced = Assert.IsType<PendingDirectionGate>(fencedBatch.PendingDirectionGate);
        Assert.Equal(PlanDirectionImpact.Major, fenced.Impact);
        Assert.Equal(plain.PlanFingerprint, fenced.PlanFingerprint);
        Assert.Equal(1, fencedBatch.Spend.ModelCalls);
    }

    [Fact]
    public async Task FencedOrdinaryPlan_RunsUnattended()
    {
        _model.Reply(Fence(Plan("none"))).Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());

        var result = await run.Harness.RunAsync();

        Assert.IsType<DurableTaskStepResult.Done>(result);
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Completed, batch.State);
        Assert.Null(batch.PendingDirectionGate);
        Assert.NotNull(await ChapterAsync(1));
    }

    [Fact]
    public async Task FencedDraftEnvelope_CommitsChapter()
    {
        _model.Reply(Plan("major", "换主角")).Reply(Fence(ModelEnvelopes.Chapter("第一章", "正文第一段。")));
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        var decided = await run.Service.DecideDirectionGateAsync(
            "gate-approve-fenced-draft", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Approve);
        var resumed = CreateHarness(decided.TaskIds[^1], run.Durable.Creates[^1].Input);
        await resumed.RunAsync();

        // 围栏正文信封必须正常提交；不能被判成“不是合法信封”而 Blocked。
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Completed, batch.State);
        Assert.NotNull(await ChapterAsync(1));
    }

    [Fact]
    public async Task FailureBetweenApprovalAndResume_ReplaysIntoRunningBatch()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;

        // 无 durable provider = 放行事务能落盘、续跑在解析 provider 时失败（模拟两步之间进程退出）。
        var crashing = CreateService();
        var failed = await Assert.ThrowsAsync<NovelException>(async () =>
            await crashing.DecideDirectionGateAsync(
                "gate-approve-crash", Caller, _bookId, "main", run.BatchId, gate.Chapter,
                gate.PlanFingerprint, DirectionGateDecision.Approve));
        Assert.Equal(NovelErrorCodes.Unavailable, failed.Failure.Code);
        var stuck = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Paused, stuck.State);
        Assert.Null(stuck.PendingDirectionGate);

        // 同一 requestId 重放：补上续跑，而不是把不动的批次原样交回。
        var replayed = await run.Service.DecideDirectionGateAsync(
            "gate-approve-crash", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Approve);
        Assert.Equal(ProductionBatchState.Running, replayed.State);

        var resumed = CreateHarness(replayed.TaskIds[^1], run.Durable.Creates[^1].Input);
        await resumed.RunAsync();

        Assert.Equal(ProductionBatchState.Completed, (await BatchAsync(run)).State);
        Assert.Equal(["plan", "draft"], _model.Calls.Select(StepOf).ToArray());
        Assert.NotNull(await ChapterAsync(1));
    }

    /// <summary>读该章关卡记录的原始体与修订：证明重放没有改写关卡。</summary>
    private async Task<(string Body, long Revision)> GateRecordAsync(Run run, int chapter)
    {
        var record = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.DirectionGate,
            NovelIds.DirectionGateId(run.BatchId, chapter), _fixture.Scope, _fixture.Author);
        Assert.NotNull(record);
        return (record!.BodyJson, record.Revision);
    }

    [Fact]
    public async Task ReplayingApprovalThatAlreadyResumedStopsAtTheNextGate()
    {
        _model.Reply(Plan("major", "换主角"))
            .Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"))
            .Reply(Plan("major", "第二章把旧案提前收束"))
            .Reply(ModelEnvelopes.Chapter("第二章", "正文第二段。"));
        var run = await PrepareAsync(Proposal(chapterEnd: 2, maxModelCalls: 12));
        await run.Harness.RunAsync();
        var first = (await BatchAsync(run)).PendingDirectionGate!;

        var approved = await run.Service.DecideDirectionGateAsync(
            "gate-first-approve", Caller, _bookId, "main", run.BatchId, first.Chapter,
            first.PlanFingerprint, DirectionGateDecision.Approve);
        Assert.Equal(ProductionBatchState.Running, approved.State);

        // 续跑写完第 1 章；第 2 章的计划又自报重大方向，批次停在新关卡上等裁决。
        var resumed = CreateHarness(approved.TaskIds[^1], run.Durable.Creates[^1].Input);
        await resumed.RunAsync();
        var waitingSecond = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Paused, waitingSecond.State);
        Assert.Equal(ProductionHoldReason.GateRequired, waitingSecond.HoldReason);
        Assert.Equal(2, waitingSecond.PendingDirectionGate!.Chapter);
        var firstGate = await GateRecordAsync(run, first.Chapter);
        var creates = run.Durable.Creates.Count;

        // 重放早已成功的那次放行：只返回当前批次（仍等第 2 章裁决），不能拿旧放行去闯新关卡。
        var replay = await run.Service.DecideDirectionGateAsync(
            "gate-first-approve", Caller, _bookId, "main", run.BatchId, first.Chapter,
            first.PlanFingerprint, DirectionGateDecision.Approve);

        Assert.Equal(ProductionBatchState.Paused, replay.State);
        Assert.Equal(ProductionHoldReason.GateRequired, replay.HoldReason);
        Assert.Equal(2, replay.PendingDirectionGate!.Chapter);
        Assert.Equal(firstGate, await GateRecordAsync(run, first.Chapter));
        Assert.Equal(creates, run.Durable.Creates.Count);
    }

    [Fact]
    public async Task ReplayingApprovalAfterAuthorPauseDoesNotResume()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;
        var approved = await run.Service.DecideDirectionGateAsync(
            "gate-approve-then-pause", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Approve);
        Assert.Equal(ProductionBatchState.Running, approved.State);

        // 作者手动暂停：暂停原因不是方向关卡，放行的崩溃窗口早就关上了。
        await run.Service.PauseBatchAsync("pause-after-approve", Caller, _bookId, "main", run.BatchId);
        var paused = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Paused, paused.State);
        Assert.Null(paused.HoldReason);

        // 用没有 durable provider 的服务重放：只要它还想“补续跑”就必然失败。
        var replay = await CreateService().DecideDirectionGateAsync(
            "gate-approve-then-pause", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Approve);

        Assert.Equal(ProductionBatchState.Paused, replay.State);
        Assert.Null(replay.HoldReason);
    }

    [Fact]
    public async Task PlainResume_AfterApprovalWithoutResume_Recovers()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;
        await Assert.ThrowsAsync<NovelException>(async () =>
            await CreateService().DecideDirectionGateAsync(
                "gate-approve-then-resume", Caller, _bookId, "main", run.BatchId, gate.Chapter,
                gate.PlanFingerprint, DirectionGateDecision.Approve));

        // 关卡已 approved 但没有 pending 关卡：作者点“继续创作”必须能恢复（引擎起草前会再核对一次）。
        var resumedTaskId = await run.Service.ResumeBatchAsync(
            "resume-after-gate-crash", Caller, _bookId, "main", run.BatchId);
        Assert.Equal(ProductionBatchState.Running, (await BatchAsync(run)).State);

        var resumed = CreateHarness(resumedTaskId, run.Durable.Creates[^1].Input);
        await resumed.RunAsync();
        Assert.Equal(ProductionBatchState.Completed, (await BatchAsync(run)).State);
        Assert.Single(_model.Calls, call => StepOf(call) == "plan");
    }

    [Fact]
    public async Task RejectedGate_ReplayReissuesAborts()
    {
        _model.Reply(Plan("major", "把结局提前")).Reply(ModelEnvelopes.Chapter());
        var run = await PrepareAsync(Proposal(chapterEnd: 2));
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;
        await run.Service.DecideDirectionGateAsync(
            "gate-reject-replay", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Reject, "结局不能提前");
        var abortedAtFirst = run.Durable.Aborts
            .Where(abort => abort.Reason == "direction-gate-rejected").ToArray();
        Assert.NotEmpty(abortedAtFirst);

        run.Durable.Aborts.Clear();
        await run.Service.DecideDirectionGateAsync(
            "gate-reject-replay", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Reject, "结局不能提前");

        // 否决重放必须按回执冻结的任务清单补发 abort，而不是静默返回。
        Assert.Equal(
            abortedAtFirst.Select(abort => abort.Id).OrderBy(id => id, StringComparer.Ordinal),
            run.Durable.Aborts.Select(abort => abort.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task DraftGuard_RewritesStaleApproval_WhenImpactFingerprintChanged()
    {
        _model.Reply(Plan("major", "换主角")).Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());
        await run.Harness.RunAsync();
        var gate = (await BatchAsync(run)).PendingDirectionGate!;
        var decided = await run.Service.DecideDirectionGateAsync(
            "gate-approve-fingerprint", Caller, _bookId, "main", run.BatchId, gate.Chapter,
            gate.PlanFingerprint, DirectionGateDecision.Approve);
        Assert.Equal(ProductionBatchState.Running, decided.State);

        // 放行绑的是旧版计划：把该章方向影响记录换成另一版指纹，旧放行必须立即失效。
        const string rewritten = "1111111111111111111111111111111111111111111111111111111111111111";
        var impact = await _fixture.Store.GetRecordAsync(
            _bookId, "main", NovelRecordKinds.DirectionImpact,
            NovelIds.DirectionImpactId(run.BatchId, 1), _fixture.Scope, _fixture.Author);
        var seeded = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "rewrite-impact", _bookId, "main",
                [new NovelRecordChange(
                    NovelRecordKinds.DirectionImpact, NovelIds.DirectionImpactId(run.BatchId, 1),
                    JsonSerializer.Serialize(new
                    {
                        batchId = run.BatchId,
                        chapter = 1,
                        impact = "major",
                        notes = new[] { "计划被改写" },
                        planMemoKey = gate.PlanMemoKey,
                        planFingerprint = rewritten,
                    }),
                    ExpectedRevision: impact!.Revision)]),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, seeded.Status);

        var resumed = CreateHarness(decided.TaskIds[^1], run.Durable.Creates[^1].Input);
        await resumed.RunAsync();

        // 不起草：关卡改回 pending（绑定新指纹）并停下等作者重新裁决。
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Paused, batch.State);
        Assert.Equal(ProductionHoldReason.GateRequired, batch.HoldReason);
        Assert.Equal(rewritten, batch.PendingDirectionGate!.PlanFingerprint);
        Assert.Contains(batch.PendingDirectionGate.Notes,
            note => note.Contains("计划被改写", StringComparison.Ordinal));
        Assert.Single(_model.Calls);
        Assert.Null(await ChapterAsync(1));
    }

    [Fact]
    public async Task DraftGuard_AfterCrashBeforePause_WritesPendingGateAndNeverDrafts()
    {
        // 计划步已提交并记账，但“即时暂停”的两次写入都没发生就崩溃：重启后任务直接进入起草步。
        _model.Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal());
        const string fingerprint = "2222222222222222222222222222222222222222222222222222222222222222";
        var seeded = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "seed-crash-window", _bookId, "main",
                [
                    new NovelRecordChange(
                        NovelRecordKinds.DirectionImpact, NovelIds.DirectionImpactId(run.BatchId, 1),
                        JsonSerializer.Serialize(new
                        {
                            batchId = run.BatchId,
                            chapter = 1,
                            impact = "major",
                            notes = new[] { "把结局提前" },
                            planMemoKey = NovelIds.Memo(run.BatchId, "ch1:plan"),
                            planFingerprint = fingerprint,
                        }),
                        CreateOnly: true),
                    new NovelRecordChange(
                        NovelRecordKinds.Progress, NovelIds.ProgressId(run.BatchId, 1, "plan"),
                        JsonSerializer.Serialize(new
                        {
                            batchId = run.BatchId,
                            chapter = 1,
                            step = "plan",
                            documentId = NovelIds.OutlineDocumentId,
                            revision = (long?)null,
                            spendDelta = 1,
                            skipped = false,
                            needsRevision = false,
                        }),
                        CreateOnly: true),
                ]),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, seeded.Status);

        var crashed = CreateHarness(run.Harness.Record.Id, run.Durable.Creates[^1].Input)
            .Restore(run.Harness.Record with
            {
                Checkpoint = new DurableTaskCheckpoint(BatchPhases.ChapterStep(1, "draft")),
            });
        var result = await crashed.RunAsync();

        // 第二道闸补写 pending 并停下：正文零字，计划调用仍只有 1 次。
        var done = Assert.IsType<DurableTaskStepResult.Done>(result);
        Assert.Equal(DurableTaskOutcome.DeadLetter, done.Outcome);
        Assert.Empty(_model.Calls);
        Assert.Null(await ChapterAsync(1));
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Paused, batch.State);
        Assert.Equal(ProductionHoldReason.GateRequired, batch.HoldReason);
        Assert.Equal(1, batch.Spend.ModelCalls);
        Assert.Equal(fingerprint, batch.PendingDirectionGate!.PlanFingerprint);
    }

    [Fact]
    public async Task WithoutGateStop_MajorDirectionIsListedAsOpenDecisionInBrief()
    {
        _model.Reply(Plan("major", "主角这章就交出账册")).Reply(ModelEnvelopes.Chapter("第一章", "正文第一段。"));
        var run = await PrepareAsync(Proposal(stopOnGateRequired: false));

        var result = await run.Harness.RunAsync();

        Assert.IsType<DurableTaskStepResult.Done>(result);
        var batch = await BatchAsync(run);
        Assert.Equal(ProductionBatchState.Completed, batch.State);
        Assert.Null(batch.PendingDirectionGate);
        var briefs = await run.Service.GetBriefsAsync(Caller, _bookId, "main", run.BatchId);
        var brief = Assert.Single(briefs);
        Assert.Contains(brief.OpenDecisions,
            decision => decision.Contains("未启用方向关卡", StringComparison.Ordinal) &&
                decision.Contains("交出账册", StringComparison.Ordinal));
    }
}
