using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// #195 review, R-2, R-2.4, S-2, D-87, D-90 Q3.
// Concurrency, pairing, terminal-state and gateway contract guarantees of CoreAgentEngine on in-memory ports.
public sealed class CoreAgentEngineHardeningTests
{
    private static readonly AgentPartitionKey Partition = new("tenant-alpha", "client-web", "emp-1001");

    private static readonly ToolDescriptor UpdateTicket = new(
        Name: "update_ticket",
        Description: "更新工单状态",
        IsWriteOrSideEffect: true,
        DefaultSensitivity: SensitivityLevel.Internal,
        WriteContract: new ToolWriteContract(RequiresExpectedVersion: true, RequiresIdempotencyKey: true),
        IsExternalPersonalMcp: false);

    private static readonly ToolDescriptor GetOrder = new(
        Name: "get_order",
        Description: "查询订单详情",
        IsWriteOrSideEffect: false,
        DefaultSensitivity: SensitivityLevel.Internal,
        WriteContract: null,
        IsExternalPersonalMcp: false);

    private const string WriteArgs = """{"targetRef":"ticket:TK-9","expectedVersion":"v7","status":"closed"}""";

    private static (CoreAgentEngine Engine, InMemoryStoragePort Storage, DefaultToolGateway Gateway, ScriptedCoreModelClient Model) Harness()
    {
        var storage = new InMemoryStoragePort();
        var gateway = new DefaultToolGateway();
        var model = new ScriptedCoreModelClient();
        var engine = new CoreAgentEngine(
            storage,
            new InMemorySecretVaultPort(),
            new InMemorySkillSourcePort(1),
            new LayeredPromptAssembler(),
            new ServerColdReviewPackageExtractor(),
            gateway,
            DefaultOperationWhitelistAuthorizer.Instance,
            model);
        return (engine, storage, gateway, model);
    }

    private static CoreTurnRequest Turn(string sessionId, string requestId, string text = "关闭工单 TK-9") =>
        new(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: Partition,
            SessionId: sessionId,
            RequestId: requestId,
            UserText: text,
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal);

    private static ConfirmationDecision Approve(ConfirmationCardProposal card) =>
        new(card.CardId, Approved: true, card.PayloadSha256, ExpectedVersion: card.ExpectedVersion);

    private static async Task AppendExternalEntryAsync(InMemoryStoragePort storage, string sessionId)
    {
        // Simulates a concurrent writer advancing the session revision.
        var snap = await storage.Sessions.GetSnapshotAsync(Partition, sessionId);
        var r = await storage.Sessions.AppendEntryAsync(Partition, sessionId, snap!.Revision, "external_note", "{}");
        Assert.True(r.Committed);
    }

    [Fact]
    public async Task ConcurrentApprovalsOfSameCard_ExecuteWriteExactlyOnce_R2()
    {
        var (engine, storage, gateway, model) = Harness();
        await storage.Sessions.CreateSessionAsync(Partition, "sess-race");

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        gateway.RegisterProvider(new FakeEnterpriseToolProvider("itsm", [UpdateTicket], async (_, _) =>
        {
            Interlocked.Increment(ref invocations);
            await gate.Task;
            return new RawToolInvocationOutput(true, "工单已更新", "internal");
        }));

        model.EnqueueToolCalls("准备更新工单", new CoreToolCall("call-w", "update_ticket", WriteArgs));
        model.EnqueueText("工单已更新完成。");

        var paused = await engine.ExecuteTurnAsync(Turn("sess-race", "req-race"));
        Assert.Equal(CoreTurnStatus.WaitingForConfirmation, paused.Status);
        var card = paused.PendingConfirmation!;

        // R-2: Replaying the paused request must not report Completed.
        var replayWhilePaused = await engine.ExecuteTurnAsync(Turn("sess-race", "req-race"));
        Assert.Equal(CoreTurnStatus.InProgress, replayWhilePaused.Status);
        Assert.True(replayWhilePaused.WasIdempotentReplay);
        Assert.Equal("REQUEST_IN_PROGRESS", replayWhilePaused.ErrorCode);

        var first = Task.Run(() => engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-race", Approve(card)));
        var second = Task.Run(() => engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-race", Approve(card)));

        // Whichever approval claimed the card is parked inside the tool; the other must already be refused.
        var loser = await Task.WhenAny(first, second);
        var loserResult = await loser;
        Assert.Equal(CoreTurnStatus.Rejected, loserResult.Status);
        Assert.Equal("CONFIRMATION_NOT_FOUND", loserResult.ErrorCode);

        gate.SetResult();
        var winnerResult = await (loser == first ? second : first);

        Assert.Equal(CoreTurnStatus.Completed, winnerResult.Status);
        Assert.Equal(1, Volatile.Read(ref invocations));
        var snap = await storage.Sessions.GetSnapshotAsync(Partition, "sess-race");
        Assert.Single(snap!.Entries, e => e.Kind == "confirmation_approved");
        await storage.Sessions.VerifyHashChainAsync(Partition, "sess-race");
    }

    [Fact]
    public async Task TamperedApproval_LeavesCardPendingForOwner_R2()
    {
        var (engine, storage, gateway, model) = Harness();
        await storage.Sessions.CreateSessionAsync(Partition, "sess-tamper");
        var provider = new FakeEnterpriseToolProvider("itsm", [UpdateTicket], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(true, "工单已更新", "internal")));
        gateway.RegisterProvider(provider);

        model.EnqueueToolCalls("准备更新工单", new CoreToolCall("call-w", "update_ticket", WriteArgs));
        model.EnqueueText("完成。");

        var paused = await engine.ExecuteTurnAsync(Turn("sess-tamper", "req-tamper"));
        var card = paused.PendingConfirmation!;

        var tampered = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-tamper",
            new ConfirmationDecision(card.CardId, true, new string('0', 64), card.ExpectedVersion));
        Assert.Equal("PAYLOAD_HASH_MISMATCH", tampered.ErrorCode);

        var approved = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-tamper", Approve(card));
        Assert.Equal(CoreTurnStatus.Completed, approved.Status);
        Assert.Equal(1, provider.InvocationCount);
    }

    [Fact]
    public async Task WritePauseMidStep_EveryReplayedToolCallGetsExactlyOneResult_R2_D87()
    {
        var (engine, storage, gateway, model) = Harness();
        await storage.Sessions.CreateSessionAsync(Partition, "sess-pair");

        var reads = new FakeEnterpriseToolProvider("erp", [GetOrder], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(true, "订单 ORD-1 已审批", "internal")));
        var writes = new FakeEnterpriseToolProvider("itsm", [UpdateTicket], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(true, "工单已更新", "internal")));
        gateway.RegisterProvider(reads);
        gateway.RegisterProvider(writes);

        model.EnqueueToolCalls(
            "先查再改",
            new CoreToolCall("call-r1", "get_order", """{"orderId":"ORD-1"}"""),
            new CoreToolCall("call-w", "update_ticket", WriteArgs),
            new CoreToolCall("call-r2", "get_order", """{"orderId":"ORD-2"}"""));
        model.EnqueueText("已完成。");

        var paused = await engine.ExecuteTurnAsync(Turn("sess-pair", "req-pair"));
        Assert.Equal(CoreTurnStatus.WaitingForConfirmation, paused.Status);
        Assert.Equal(1, reads.InvocationCount);

        var approved = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-pair", Approve(paused.PendingConfirmation!));
        Assert.Equal(CoreTurnStatus.Completed, approved.Status);

        // The call after the write was never executed.
        Assert.Equal(1, reads.InvocationCount);
        Assert.Equal(1, writes.InvocationCount);

        var resumed = model.RecordedRequests[1].Messages;
        var assistant = Assert.Single(resumed, m => m.Role == "assistant" && m.ToolCalls is { Count: > 0 });
        var callIds = assistant.ToolCalls!.Select(c => c.CallId).ToArray();
        var toolResults = resumed.Where(m => m.Role == "tool").ToArray();
        Assert.Equal(callIds.Order(StringComparer.Ordinal), toolResults.Select(m => m.ToolCallId!).Order(StringComparer.Ordinal));
        Assert.Contains("未执行", toolResults.Single(m => m.ToolCallId == "call-r2").Content);
        Assert.Equal("订单 ORD-1 已审批", toolResults.Single(m => m.ToolCallId == "call-r1").Content);
    }

    [Fact]
    public async Task InterviewAnswerWithWrongCount_KeepsInterviewPending_R2()
    {
        var (engine, storage, _, model) = Harness();
        await storage.Sessions.CreateSessionAsync(Partition, "sess-ask");

        model.EnqueueToolCalls("需要你定夺：", new CoreToolCall(
            "call-ask",
            CoreAgentEngine.AskUserToolName,
            """{"questions":[{"question":"排序方式？"}]}"""));
        model.EnqueueText("已按优先级排序。");

        var paused = await engine.ExecuteTurnAsync(Turn("sess-ask", "req-ask", "整理周报"));
        var interviewId = paused.PendingInterview!.InterviewId;

        var bad = await engine.SubmitInterviewAnswerAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-ask",
            new CoreInterviewAnswer(interviewId, ["按优先级", "多余回答"]));
        Assert.Equal(CoreTurnStatus.Rejected, bad.Status);
        Assert.Equal("BAD_INPUT", bad.ErrorCode);

        var good = await engine.SubmitInterviewAnswerAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-ask",
            new CoreInterviewAnswer(interviewId, ["按优先级"]));
        Assert.Equal(CoreTurnStatus.Completed, good.Status);

        var again = await engine.SubmitInterviewAnswerAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-ask",
            new CoreInterviewAnswer(interviewId, ["按优先级"]));
        Assert.Equal("INTERVIEW_NOT_FOUND", again.ErrorCode);
    }

    [Fact]
    public async Task RevisionConflictMidTurn_EndsTurnFailed_AndReplayIsNotCompleted_R2()
    {
        var (engine, storage, gateway, model) = Harness();
        await storage.Sessions.CreateSessionAsync(Partition, "sess-conflict");

        gateway.RegisterProvider(new FakeEnterpriseToolProvider("erp", [GetOrder], async (_, _) =>
        {
            await AppendExternalEntryAsync(storage, "sess-conflict");
            return new RawToolInvocationOutput(true, "订单 ORD-1 已审批", "internal");
        }));

        model.EnqueueToolCalls("查询中", new CoreToolCall("call-r", "get_order", """{"orderId":"ORD-1"}"""));

        var result = await engine.ExecuteTurnAsync(Turn("sess-conflict", "req-conflict", "查 ORD-1"));
        Assert.Equal(CoreTurnStatus.Failed, result.Status);
        Assert.Equal("STALE_REVISION", result.ErrorCode);

        var snap = await storage.Sessions.GetSnapshotAsync(Partition, "sess-conflict");
        Assert.Equal("turn_failed", snap!.Entries[^1].Kind);
        await storage.Sessions.VerifyHashChainAsync(Partition, "sess-conflict");

        var replay = await engine.ExecuteTurnAsync(Turn("sess-conflict", "req-conflict", "查 ORD-1"));
        Assert.True(replay.WasIdempotentReplay);
        Assert.Equal(CoreTurnStatus.Failed, replay.Status);
        Assert.Equal("STALE_REVISION", replay.ErrorCode);
    }

    [Fact]
    public async Task CancellationDuringToolExecution_StopsTurnDurably_S2()
    {
        var (engine, storage, gateway, model) = Harness();
        await storage.Sessions.CreateSessionAsync(Partition, "sess-cancel");
        using var cts = new CancellationTokenSource();

        gateway.RegisterProvider(new FakeEnterpriseToolProvider("erp", [GetOrder], (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new RawToolInvocationOutput(true, "不会到达", "internal"));
        }));

        model.EnqueueToolCalls("查询中", new CoreToolCall("call-r", "get_order", """{"orderId":"ORD-1"}"""));

        var result = await engine.ExecuteTurnAsync(Turn("sess-cancel", "req-cancel", "查 ORD-1"), ct: cts.Token);
        Assert.Equal(CoreTurnStatus.Stopped, result.Status);

        var snap = await storage.Sessions.GetSnapshotAsync(Partition, "sess-cancel");
        Assert.Equal("turn_stopped", snap!.Entries[^1].Kind);

        var replay = await engine.ExecuteTurnAsync(Turn("sess-cancel", "req-cancel", "查 ORD-1"));
        Assert.True(replay.WasIdempotentReplay);
        Assert.Equal(CoreTurnStatus.Stopped, replay.Status);
    }

    [Fact]
    public async Task ColdReview_RefusesWhileTurnPaused_AndSurfacesAppendConflict_D90Q3()
    {
        var (engine, storage, gateway, model) = Harness();
        await storage.Sessions.CreateSessionAsync(Partition, "sess-review");
        var provider = new FakeEnterpriseToolProvider("itsm", [UpdateTicket], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(true, "工单已更新", "internal")));
        gateway.RegisterProvider(provider);

        model.EnqueueToolCalls("准备更新工单", new CoreToolCall("call-w", "update_ticket", WriteArgs));
        model.EnqueueText("工单已更新完成。");
        var paused = await engine.ExecuteTurnAsync(Turn("sess-review", "req-review"));
        Assert.Equal(CoreTurnStatus.WaitingForConfirmation, paused.Status);

        Task<ColdReviewRunResult> Review() => engine.RunColdReviewAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-review",
            "关闭工单 TK-9", "工单已更新完成。", [], [],
            "internal-reviewer", SensitivityLevel.Internal);

        // 1. A paused turn makes the session busy: no model call, no journal write.
        var callsBefore = model.RecordedRequests.Count;
        var busy = await Review();
        Assert.False(busy.Succeeded);
        Assert.Equal("SESSION_BUSY", busy.ErrorCode);
        Assert.Equal(callsBefore, model.RecordedRequests.Count);

        // The paused turn is unaffected and still completes.
        var approved = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane, Partition, "sess-review", Approve(paused.PendingConfirmation!));
        Assert.Equal(CoreTurnStatus.Completed, approved.Status);

        // 2. A revision change during the review call is surfaced, not silently dropped.
        model.EnqueueCustom(async (_, _, _) =>
        {
            await AppendExternalEntryAsync(storage, "sess-review");
            return new CoreModelResponse("复核通过。", [], new CoreModelUsage(10, 5));
        });
        var conflicted = await Review();
        Assert.False(conflicted.Succeeded);
        Assert.Equal("STALE_REVISION", conflicted.ErrorCode);
        Assert.Equal("复核通过。", conflicted.ReviewText);
        var snap = await storage.Sessions.GetSnapshotAsync(Partition, "sess-review");
        Assert.DoesNotContain(snap!.Entries, e => e.Kind == "cold_review_completed");

        // 3. Idle session records the review.
        model.EnqueueText("复核通过。");
        var ok = await Review();
        Assert.True(ok.Succeeded);
    }

    [Fact]
    public async Task Gateway_VersionedWriteWithoutExpectedVersion_IsSelfHealingArgumentError_R2()
    {
        var gateway = new DefaultToolGateway();
        var provider = new FakeEnterpriseToolProvider("itsm", [UpdateTicket], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(true, "工单已更新", "internal")));
        gateway.RegisterProvider(provider);

        var result = await gateway.ExecuteAsync(new ToolExecutionRequest(
            Partition, "sess-g", "task-1", "call-1", "update_ticket",
            """{"targetRef":"ticket:TK-9","status":"closed"}""",
            SensitivityLevel.Public));

        Assert.False(result.Succeeded);
        Assert.Equal("INVALID_TOOL_ARGUMENTS", result.ErrorCode);
        Assert.True(result.SelfHealingEligible);
        Assert.False(result.RequiresConfirmation);
        Assert.Null(result.ConfirmationCard);
        Assert.Contains("expectedVersion", result.Output);
        Assert.Equal(0, provider.InvocationCount);
    }

    [Fact]
    public async Task Gateway_ApprovalWithCardOfOtherToolOrSession_IsStale_R2()
    {
        var gateway = new DefaultToolGateway();
        var provider = new FakeEnterpriseToolProvider("itsm", [UpdateTicket], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(true, "工单已更新", "internal")));
        gateway.RegisterProvider(provider);

        var issue = await gateway.ExecuteAsync(new ToolExecutionRequest(
            Partition, "sess-a", "task-1", "call-1", "update_ticket", WriteArgs, SensitivityLevel.Public));
        var card = issue.ConfirmationCard!;
        Assert.Equal("sess-a", card.SessionId);

        // Card bound to another tool name.
        var otherToolCard = card with { ToolName = "delete_ticket" };
        var wrongTool = await gateway.ExecuteAsync(new ToolExecutionRequest(
            Partition, "sess-a", "task-1", "call-1", "update_ticket", WriteArgs, SensitivityLevel.Public,
            ApprovedConfirmation: Approve(otherToolCard), PendingCard: otherToolCard));
        Assert.Equal("CONFIRMATION_STALE", wrongTool.ErrorCode);

        // Card issued in another session.
        var wrongSession = await gateway.ExecuteAsync(new ToolExecutionRequest(
            Partition, "sess-b", "task-1", "call-1", "update_ticket", WriteArgs, SensitivityLevel.Public,
            ApprovedConfirmation: Approve(card), PendingCard: card));
        Assert.Equal("CONFIRMATION_STALE", wrongSession.ErrorCode);

        Assert.Equal(0, provider.InvocationCount);

        // The genuine binding still executes exactly once.
        var ok = await gateway.ExecuteAsync(new ToolExecutionRequest(
            Partition, "sess-a", "task-1", "call-1", "update_ticket", WriteArgs, SensitivityLevel.Public,
            ApprovedConfirmation: Approve(card), PendingCard: card));
        Assert.True(ok.Succeeded);
        Assert.Equal(1, provider.InvocationCount);
    }
}
