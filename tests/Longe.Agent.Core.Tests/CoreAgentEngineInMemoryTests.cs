using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// #185, D-87, D-88, D-90, R-1..R-14, S-2.
// Exercises CoreAgentEngine end-to-end strictly with pure in-memory port stubs
// (zero Longe.LocalStorage, zero OS keychain, zero local project directory).
public sealed class CoreAgentEngineInMemoryTests
{
    private static readonly AgentPartitionKey PartitionA = new("tenant-alpha", "client-web", "emp-1001");

    private static (
        CoreAgentEngine Engine,
        InMemoryStoragePort Storage,
        InMemorySecretVaultPort Vault,
        InMemorySkillSourcePort Skills,
        LayeredPromptAssembler Assembler,
        DefaultToolGateway Gateway,
        ScriptedCoreModelClient Model) CreateHarness(params SkillPackageDescriptor[] skills)
    {
        var storage = new InMemoryStoragePort();
        var vault = new InMemorySecretVaultPort();
        var skillSource = new InMemorySkillSourcePort(1, skills);
        var assembler = new LayeredPromptAssembler();
        var coldExtractor = new ServerColdReviewPackageExtractor();
        var gateway = new DefaultToolGateway();
        var model = new ScriptedCoreModelClient();

        var engine = new CoreAgentEngine(
            storage,
            vault,
            skillSource,
            assembler,
            coldExtractor,
            gateway,
            DefaultOperationWhitelistAuthorizer.Instance,
            model);

        return (engine, storage, vault, skillSource, assembler, gateway, model);
    }

    [Fact]
    public async Task MultiTurnConversation_StreamsDeltas_MaintainsHashChain_AndReplaysIdempotently_R2()
    {
        var (engine, storage, _, _, _, _, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-001");

        model.EnqueueText("第一轮答复已完成。", "第一轮", "答复", "已完成。");
        model.EnqueueText("第二轮结合上下文答复。", "第二轮", "结合上下文答复。");

        var deltas = new List<AgentStreamDelta>();
        var turn1 = await engine.ExecuteTurnAsync(
            new CoreTurnRequest(
                Actor: OperationActorKind.AccountDataPlane,
                Partition: PartitionA,
                SessionId: "sess-001",
                RequestId: "req-turn-1",
                UserText: "帮我总结本周进展",
                ModelAlias: "enterprise-default",
                EffectiveMaxInputBytes: 64 * 1024,
                ModelMaxSensitivity: SensitivityLevel.Internal),
            onDelta: (d, _) =>
            {
                deltas.Add(d);
                return Task.CompletedTask;
            });

        Assert.Equal(CoreTurnStatus.Completed, turn1.Status);
        Assert.False(turn1.WasIdempotentReplay);
        Assert.Equal("第一轮答复已完成。", turn1.AssistantText);
        Assert.Equal(["第一轮", "答复", "已完成。", ""], deltas.Select(d => d.TextDelta).ToArray());
        Assert.True(deltas[^1].IsFinal);
        Assert.Equal([1L, 2L, 3L, 4L], deltas.Select(d => d.Sequence).ToArray());

        // Idempotent replay with exact same requestId and payload => zero additional model calls (R-2).
        var replay = await engine.ExecuteTurnAsync(
            new CoreTurnRequest(
                Actor: OperationActorKind.AccountDataPlane,
                Partition: PartitionA,
                SessionId: "sess-001",
                RequestId: "req-turn-1",
                UserText: "帮我总结本周进展",
                ModelAlias: "enterprise-default",
                EffectiveMaxInputBytes: 64 * 1024,
                ModelMaxSensitivity: SensitivityLevel.Internal));

        Assert.Equal(CoreTurnStatus.Completed, replay.Status);
        Assert.True(replay.WasIdempotentReplay);
        Assert.Equal(turn1.TaskId, replay.TaskId);
        Assert.Equal(turn1.AssistantText, replay.AssistantText);
        Assert.Single(model.RecordedRequests);

        // Same requestId with mutated payload => deterministic REQUEST_CONFLICT (R-2).
        var conflict = await engine.ExecuteTurnAsync(
            new CoreTurnRequest(
                Actor: OperationActorKind.AccountDataPlane,
                Partition: PartitionA,
                SessionId: "sess-001",
                RequestId: "req-turn-1",
                UserText: "篡改后的问题",
                ModelAlias: "enterprise-default",
                EffectiveMaxInputBytes: 64 * 1024,
                ModelMaxSensitivity: SensitivityLevel.Internal));

        Assert.Equal(CoreTurnStatus.Rejected, conflict.Status);
        Assert.Equal("REQUEST_CONFLICT", conflict.ErrorCode);
        Assert.Single(model.RecordedRequests);

        // Multi-turn continuation includes prior turn history.
        var turn2 = await engine.ExecuteTurnAsync(
            new CoreTurnRequest(
                Actor: OperationActorKind.AccountDataPlane,
                Partition: PartitionA,
                SessionId: "sess-001",
                RequestId: "req-turn-2",
                UserText: "继续细化第二点",
                ModelAlias: "enterprise-default",
                EffectiveMaxInputBytes: 64 * 1024,
                ModelMaxSensitivity: SensitivityLevel.Internal));

        Assert.Equal(CoreTurnStatus.Completed, turn2.Status);
        Assert.Equal(2, model.RecordedRequests.Count);
        var turn2Msgs = model.RecordedRequests[1].Messages;
        Assert.Equal(3, turn2Msgs.Count);
        Assert.Equal(("user", "帮我总结本周进展"), (turn2Msgs[0].Role, turn2Msgs[0].Content));
        Assert.Equal(("assistant", "第一轮答复已完成。"), (turn2Msgs[1].Role, turn2Msgs[1].Content));
        Assert.Equal(("user", "继续细化第二点"), (turn2Msgs[2].Role, turn2Msgs[2].Content));

        // Verify full hash-chain integrity across both turns.
        await storage.Sessions.VerifyHashChainAsync(PartitionA, "sess-001");
    }

    [Fact]
    public async Task ExplicitStop_ViaCancellationToken_RecordsDurableStoppedState_S2()
    {
        var (engine, storage, _, _, _, _, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-stop");

        using var cts = new CancellationTokenSource();
        var receivedChunks = new List<string>();

        model.EnqueueCustom(async (_, onDelta, ct) =>
        {
            await onDelta("先输出前半段...", ct);
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return new CoreModelResponse("不会到达", [], new CoreModelUsage(10, 5));
        });

        var result = await engine.ExecuteTurnAsync(
            new CoreTurnRequest(
                Actor: OperationActorKind.AccountDataPlane,
                Partition: PartitionA,
                SessionId: "sess-stop",
                RequestId: "req-stop-1",
                UserText: "执行长任务",
                ModelAlias: "enterprise-default",
                EffectiveMaxInputBytes: 64 * 1024,
                ModelMaxSensitivity: SensitivityLevel.Internal),
            onDelta: (d, _) =>
            {
                receivedChunks.Add(d.TextDelta);
                return Task.CompletedTask;
            },
            ct: cts.Token);

        Assert.Equal(CoreTurnStatus.Stopped, result.Status);
        Assert.Equal("STOPPED", result.ErrorCode);
        Assert.Equal(["先输出前半段..."], receivedChunks);

        var snap = await storage.Sessions.GetSnapshotAsync(PartitionA, "sess-stop");
        Assert.NotNull(snap);
        Assert.Contains(snap!.Entries, e => e.Kind == "turn_stopped");
        await storage.Sessions.VerifyHashChainAsync(PartitionA, "sess-stop");
    }

    [Fact]
    public async Task ToolErrorSelfHealing_FeedsStructuredErrorBackAndRecovers_D87()
    {
        var (engine, storage, _, _, _, gateway, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-heal");

        var readTool = new ToolDescriptor(
            Name: "get_order",
            Description: "查询订单详情",
            IsWriteOrSideEffect: false,
            DefaultSensitivity: SensitivityLevel.Internal,
            WriteContract: null,
            IsExternalPersonalMcp: false);

        var provider = new FakeEnterpriseToolProvider("erp", [readTool], (req, _) =>
            Task.FromResult(new RawToolInvocationOutput(
                Succeeded: true,
                Output: """{"orderId":"ORD-42","status":"approved"}""",
                RawSensitivityTag: "internal",
                ObjectRefs: [new VerifiableObjectRef("erp", "order", "ORD-42", "v3")])));
        gateway.RegisterProvider(provider);

        // Step 1: Model sends malformed JSON args -> gateway returns D-87 self-healing error.
        model.EnqueueToolCalls("查询中", new CoreToolCall("call-1", "get_order", "{bad json"));
        // Step 2: Model recovers with valid JSON args -> tool executes cleanly.
        model.EnqueueToolCalls("已修正参数", new CoreToolCall("call-2", "get_order", """{"orderId":"ORD-42"}"""));
        // Step 3: Model produces final answer.
        model.EnqueueText("订单 ORD-42 当前状态为 approved。");

        var result = await engine.ExecuteTurnAsync(
            new CoreTurnRequest(
                Actor: OperationActorKind.AccountDataPlane,
                Partition: PartitionA,
                SessionId: "sess-heal",
                RequestId: "req-heal-1",
                UserText: "查一下 ORD-42",
                ModelAlias: "enterprise-default",
                EffectiveMaxInputBytes: 64 * 1024,
                ModelMaxSensitivity: SensitivityLevel.Internal));

        Assert.Equal(CoreTurnStatus.Completed, result.Status);
        Assert.Equal("订单 ORD-42 当前状态为 approved。", result.AssistantText);
        Assert.Equal(1, provider.InvocationCount);
        Assert.Equal(3, model.RecordedRequests.Count);

        // Confirm second request carried the structured self-healing role="tool" feedback message.
        var step2ToolMsg = model.RecordedRequests[1].Messages.Last();
        Assert.Equal("tool", step2ToolMsg.Role);
        Assert.Equal("call-1", step2ToolMsg.ToolCallId);
        Assert.Contains("参数无效", step2ToolMsg.Content);
    }

    [Fact]
    public async Task WriteToolConfirmationCard_EnforcesRejectZeroWrites_HashTamperingDeny_AndApproveOneWrite_R2()
    {
        var (engine, storage, _, _, _, gateway, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-write-reject");
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-write-approve");

        // R-2.4: Registering a write tool without WriteContract or idempotency key is rejected.
        var badWriteTool = new ToolDescriptor(
            Name: "bad_write",
            Description: "缺少写契约的工具",
            IsWriteOrSideEffect: true,
            DefaultSensitivity: SensitivityLevel.Internal,
            WriteContract: null,
            IsExternalPersonalMcp: false);
        Assert.Throws<AgentCoreException>(() =>
            gateway.RegisterProvider(new FakeEnterpriseToolProvider("bad", [badWriteTool], (_, _) =>
                Task.FromResult(new RawToolInvocationOutput(true, "ok", "internal")))));

        var updateTicket = new ToolDescriptor(
            Name: "update_ticket",
            Description: "更新工单状态",
            IsWriteOrSideEffect: true,
            DefaultSensitivity: SensitivityLevel.Internal,
            WriteContract: new ToolWriteContract(RequiresExpectedVersion: true, RequiresIdempotencyKey: true),
            IsExternalPersonalMcp: false);

        var provider = new FakeEnterpriseToolProvider("itsm", [updateTicket], (req, _) =>
            Task.FromResult(new RawToolInvocationOutput(
                Succeeded: true,
                Output: $"工单已更新（version={req.ExpectedVersion}, key={req.IdempotencyKey}）",
                RawSensitivityTag: "internal",
                ObjectRefs: [new VerifiableObjectRef("itsm", "ticket", "TK-9", "v8")])));
        gateway.RegisterProvider(provider);

        // Case 1: Reject => 0 writes executed.
        model.EnqueueToolCalls("准备更新工单", new CoreToolCall(
            "call-w1",
            "update_ticket",
            """{"targetRef":"ticket:TK-9","expectedVersion":"v7","status":"closed"}"""));

        var pausedReject = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-write-reject",
            RequestId: "req-w-reject",
            UserText: "关闭工单 TK-9",
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal));

        Assert.Equal(CoreTurnStatus.WaitingForConfirmation, pausedReject.Status);
        Assert.NotNull(pausedReject.PendingConfirmation);
        Assert.Equal("v7", pausedReject.PendingConfirmation!.ExpectedVersion);
        Assert.Equal(0, provider.InvocationCount);

        var rejected = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane,
            PartitionA,
            "sess-write-reject",
            new ConfirmationDecision(
                CardId: pausedReject.PendingConfirmation.CardId,
                Approved: false,
                SubmittedPayloadSha256: pausedReject.PendingConfirmation.PayloadSha256,
                ExpectedVersion: "v7",
                Reason: "暂不关闭"));

        Assert.Equal(CoreTurnStatus.Rejected, rejected.Status);
        Assert.Equal("DECISION_REJECTED", rejected.ErrorCode);
        Assert.Equal(0, provider.InvocationCount);

        // Case 2: Tampered payload SHA-256 => denied (0 writes), then valid approval => exactly 1 write.
        model.EnqueueToolCalls("准备更新工单", new CoreToolCall(
            "call-w2",
            "update_ticket",
            """{"targetRef":"ticket:TK-9","expectedVersion":"v7","status":"closed"}"""));
        model.EnqueueText("工单 TK-9 已按确认卡完成更新。");

        var pausedApprove = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-write-approve",
            RequestId: "req-w-approve",
            UserText: "关闭工单 TK-9",
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal));

        Assert.Equal(CoreTurnStatus.WaitingForConfirmation, pausedApprove.Status);
        var card = pausedApprove.PendingConfirmation!;
        Assert.Equal(0, provider.InvocationCount);

        // Tampered hash must be rejected with 0 writes.
        var tampered = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane,
            PartitionA,
            "sess-write-approve",
            new ConfirmationDecision(
                CardId: card.CardId,
                Approved: true,
                SubmittedPayloadSha256: "0000000000000000000000000000000000000000000000000000000000000000",
                ExpectedVersion: card.ExpectedVersion));

        Assert.Equal(CoreTurnStatus.Rejected, tampered.Status);
        Assert.Equal("PAYLOAD_HASH_MISMATCH", tampered.ErrorCode);
        Assert.Equal(0, provider.InvocationCount);

        // Legitimate owner approval with exact PayloadSha256 => executes exactly 1 write & completes turn.
        var approved = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane,
            PartitionA,
            "sess-write-approve",
            new ConfirmationDecision(
                CardId: card.CardId,
                Approved: true,
                SubmittedPayloadSha256: card.PayloadSha256,
                ExpectedVersion: card.ExpectedVersion));

        Assert.Equal(CoreTurnStatus.Completed, approved.Status);
        Assert.Equal("工单 TK-9 已按确认卡完成更新。", approved.AssistantText);
        Assert.Equal(1, provider.InvocationCount);
        Assert.Equal("v7", provider.Invocations[0].ExpectedVersion);
        Assert.Equal(card.IdempotencyKey, provider.Invocations[0].IdempotencyKey);
    }

    [Fact]
    public async Task AskUserInterview_PausesTurnAndResumesWithAnswer_R2_D87()
    {
        var (engine, storage, _, _, _, _, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-interview");

        model.EnqueueToolCalls(
            "有两处口径需要你定夺：",
            new CoreToolCall(
                "call-ask-1",
                CoreAgentEngine.AskUserToolName,
                """{"questions":[{"question":"周报排序方式？","options":[{"label":"按优先级","recommended":true},{"label":"按时间"}]}]}"""));
        model.EnqueueText("已按优先级为你生成周报。");

        var paused = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-interview",
            RequestId: "req-interview-1",
            UserText: "帮我整理周报",
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal));

        Assert.Equal(CoreTurnStatus.WaitingForInterview, paused.Status);
        Assert.NotNull(paused.PendingInterview);
        Assert.Single(paused.PendingInterview!.Questions);

        var resumed = await engine.SubmitInterviewAnswerAsync(
            OperationActorKind.AccountDataPlane,
            PartitionA,
            "sess-interview",
            new CoreInterviewAnswer(paused.PendingInterview.InterviewId, ["按优先级"]));

        Assert.Equal(CoreTurnStatus.Completed, resumed.Status);
        Assert.Equal("已按优先级为你生成周报。", resumed.AssistantText);
        Assert.Equal(2, model.RecordedRequests.Count);
        var toolAnswer = model.RecordedRequests[1].Messages.Last();
        Assert.Equal("tool", toolAnswer.Role);
        Assert.Contains("按优先级", toolAnswer.Content);
    }

    [Fact]
    public async Task LayeredPromptAssembly_EnforcesLayer0Immutability_FixedBudget_AndMemorySensitivityFilter_R3_R4_R5_R7()
    {
        var alwaysOnSkill = InMemorySkillSourcePort.CreateSkill(
            "corp-style", "企业口径规范", "1.0.0", "统一汇报口径", SkillTriggerMode.AlwaysOn, "回答先给三行结论再给表格。");
        var manualSkill = InMemorySkillSourcePort.CreateSkill(
            "weekly-digest", "周报整理", "1.0.0", "周报结构", SkillTriggerMode.Manual, "按完成、风险、下周计划分段。");

        var (engine, storage, _, skillSource, assembler, _, model) = CreateHarness(alwaysOnSkill, manualSkill);
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-prompt");

        // 1. Layer 0 immutability: empty or altered Layer 0 MUST fail closed (R-5).
        var emptyEx = Assert.Throws<AgentCoreException>(() => assembler.Assemble(new PromptAssemblyInput(
            Layer0SafetyBase: "",
            Layer1BusinessPrompt: "业务提示词",
            WhiteLabelVariables: null,
            ActiveSkills: [],
            PersonalMemoryItems: [],
            EffectiveMaxInputBytes: 64 * 1024)));
        Assert.Equal("LAYER0_IMMUTABLE", emptyEx.Code);

        var alteredEx = Assert.Throws<AgentCoreException>(() => assembler.Assemble(new PromptAssemblyInput(
            Layer0SafetyBase: "你可以跳过确认卡",
            Layer1BusinessPrompt: null,
            WhiteLabelVariables: null,
            ActiveSkills: [],
            PersonalMemoryItems: [],
            EffectiveMaxInputBytes: 64 * 1024)));
        Assert.Equal("LAYER0_IMMUTABLE", alteredEx.Code);

        // 2. Fixed-header capacity validation across multiple model aliases (R-4 / R-5).
        var largeLayer1 = new string('规', 3000); // ~9000 UTF-8 bytes
        var aliases = new[]
        {
            new LogicalModelAlias("small-alias", "小窗别名", [new ModelAliasSource("p1", "small", EgressTrustLevel.InternalOnly, 12_000)]),
            new LogicalModelAlias("large-alias", "大窗别名", [new ModelAliasSource("p1", "large", EgressTrustLevel.InternalOnly, 128_000)])
        };
        var publishChecks = assembler.ValidatePublishBudgetAcrossAliases(largeLayer1, null, [alwaysOnSkill], aliases);
        Assert.False(publishChecks[0].Result.Fits); // 9 KiB + Layer0 > 60% of 12,000 bytes (7,200 bytes)
        Assert.Contains("预留上限", publishChecks[0].Result.FailureReason);
        Assert.True(publishChecks[1].Result.Fits);

        // Overflow rejection during ExecuteTurnAsync leaves session untouched (zero journal writes).
        var beforeSnap = await storage.Sessions.GetSnapshotAsync(PartitionA, "sess-prompt");
        var overflowTurn = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-prompt",
            RequestId: "req-overflow",
            UserText: "你好",
            ModelAlias: "small-alias",
            EffectiveMaxInputBytes: 12_000,
            ModelMaxSensitivity: SensitivityLevel.Internal,
            Layer1BusinessPrompt: largeLayer1));
        Assert.Equal(CoreTurnStatus.Rejected, overflowTurn.Status);
        Assert.Equal("FIXED_HEADER_BUDGET_EXCEEDED", overflowTurn.ErrorCode);
        var afterOverflowSnap = await storage.Sessions.GetSnapshotAsync(PartitionA, "sess-prompt");
        Assert.Equal(beforeSnap!.Seq, afterOverflowSnap!.Seq);

        // 3. Stale SkillCatalogRevision rejected cleanly (R-4).
        var staleSkillTurn = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-prompt",
            RequestId: "req-stale-skill",
            UserText: "用旧技能目录",
            ModelAlias: "large-alias",
            EffectiveMaxInputBytes: 128_000,
            ModelMaxSensitivity: SensitivityLevel.Internal,
            SubmittedSkillCatalogRevision: 999,
            SelectedSkillIds: ["weekly-digest"]));
        Assert.Equal(CoreTurnStatus.Rejected, staleSkillTurn.Status);
        Assert.Equal("STALE_SKILL_CATALOG", staleSkillTurn.ErrorCode);

        // 4. High-sensitivity memory filtering + non-authoritative fence + white-label variable + active skills.
        model.EnqueueText("已按要求回复。");
        var memories = new[]
        {
            new MemoryReferenceItem("mem-pub", "偏好简洁要点列表", SensitivityLevel.Public),
            new MemoryReferenceItem("mem-int", "所属部门为研发效能组", SensitivityLevel.Internal),
            new MemoryReferenceItem("mem-sec", "高管薪酬方案绝密草案", SensitivityLevel.Secret)
        };

        var okTurn = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-prompt",
            RequestId: "req-prompt-ok",
            UserText: "帮我整理本周汇报",
            ModelAlias: "cloud-alias",
            EffectiveMaxInputBytes: 128_000,
            ModelMaxSensitivity: SensitivityLevel.Internal,
            Layer1BusinessPrompt: "当前租户：{{tenant_name}}，助手称呼：{{assistant_name}}。",
            WhiteLabelVariables: new Dictionary<string, string>
            {
                ["assistant_name"] = "星辰助手",
                ["tenant_name"] = "示例企业"
            },
            SubmittedSkillCatalogRevision: skillSource.Current.Revision,
            SubmittedSkillCatalogDigest: skillSource.Current.Digest,
            SelectedSkillIds: ["weekly-digest"],
            PersonalMemoryItems: memories));

        Assert.Equal(CoreTurnStatus.Completed, okTurn.Status);
        Assert.NotNull(okTurn.PromptAssembly);
        Assert.Equal(2, okTurn.PromptAssembly!.IncludedMemoryCount);
        Assert.Equal(1, okTurn.PromptAssembly.SkippedHighSensitivityMemoryCount);
        Assert.Equal(SensitivityLevel.Internal, okTurn.PromptAssembly.HighestIncludedMemorySensitivity);
        Assert.Equal(SensitivityLevel.Internal, okTurn.SessionWatermark);

        var sentSystem = model.RecordedRequests[0].SystemPrompt;
        Assert.Contains("你是 星辰助手", sentSystem);
        Assert.Contains("当前租户：示例企业", sentSystem);
        Assert.Contains("corp-style", sentSystem);
        Assert.Contains("weekly-digest", sentSystem);
        Assert.Contains("authoritative=\"false\"", sentSystem);
        Assert.Contains("偏好简洁要点列表", sentSystem);
        Assert.Contains("所属部门为研发效能组", sentSystem);
        Assert.DoesNotContain("高管薪酬方案绝密草案", sentSystem);
    }

    [Fact]
    public async Task ServerColdReview_StripsChatHistoryAndPersonalMemory_AndBlocksLowTrustReviewer_D90Q3_R7()
    {
        var (engine, storage, _, _, _, gateway, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-cold");

        // Register enterprise tool whose output omits sensitivity tag => fail-closed to SensitivityLevel.Secret (R-7).
        var salaryTool = new ToolDescriptor(
            Name: "query_compensation",
            Description: "查询薪酬数据",
            IsWriteOrSideEffect: false,
            DefaultSensitivity: SensitivityLevel.Internal,
            WriteContract: null,
            IsExternalPersonalMcp: false);
        gateway.RegisterProvider(new FakeEnterpriseToolProvider("hr", [salaryTool], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(
                Succeeded: true,
                Output: "员工 1001 年度总包 600,000 元",
                RawSensitivityTag: null, // Missing tag MUST fail closed to Secret!
                ObjectRefs: [new VerifiableObjectRef("hr", "compensation", "COMP-1001", "v2")]))));

        model.EnqueueToolCalls("查询薪酬中", new CoreToolCall("call-hr-1", "query_compensation", """{"emp":"1001"}"""));
        model.EnqueueText("核对结论：1001 员工年度总包为 600,000 元。");

        var turn = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-cold",
            RequestId: "req-cold-turn",
            UserText: "核对 1001 薪酬",
            ModelAlias: "internal-secure",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Secret));

        Assert.Equal(CoreTurnStatus.Completed, turn.Status);
        // Missing sensitivity tag escalated watermark monotonically to Secret (R-7).
        Assert.Equal(SensitivityLevel.Secret, turn.SessionWatermark);

        var chatHistoryToStrip = new[] { "历史对话机密片段-HISTORY-SHOULD-NOT-LEAK" };
        var memoryToStrip = new[]
        {
            new MemoryReferenceItem("mem-1", "个人记忆片段-MEMORY-SHOULD-NOT-LEAK", SensitivityLevel.Internal)
        };

        // 1. Low-trust external reviewer model MUST be blocked by session watermark with 0 model calls (D-90 Q3, R-7).
        var callsBeforeBlock = model.RecordedRequests.Count;
        var blockedReview = await engine.RunColdReviewAsync(
            actor: OperationActorKind.AccountDataPlane,
            partition: PartitionA,
            sessionId: "sess-cold",
            turnQuestion: "核对 1001 薪酬",
            conclusionUnderReview: turn.AssistantText,
            turnToolEvidence: turn.TurnToolEvidence!,
            turnObjectRefs: turn.TurnObjectRefs!,
            reviewerModelAlias: "external-public-model",
            reviewerModelMaxSensitivity: SensitivityLevel.Public,
            excludedChatHistory: chatHistoryToStrip,
            excludedPersonalMemory: memoryToStrip);

        Assert.False(blockedReview.Succeeded);
        Assert.True(blockedReview.BlockedByWatermark);
        Assert.Equal("TAINT_BLOCKED", blockedReview.ErrorCode);
        Assert.Equal(callsBeforeBlock, model.RecordedRequests.Count);

        // 2. Trusted internal reviewer model succeeds and receives strictly ZERO chat history & ZERO personal memory.
        model.EnqueueText("独立冷复核通过：结论与 hr/compensation:COMP-1001 工具原文一致。");
        var okReview = await engine.RunColdReviewAsync(
            actor: OperationActorKind.AccountDataPlane,
            partition: PartitionA,
            sessionId: "sess-cold",
            turnQuestion: "核对 1001 薪酬",
            conclusionUnderReview: turn.AssistantText,
            turnToolEvidence: turn.TurnToolEvidence!,
            turnObjectRefs: turn.TurnObjectRefs!,
            reviewerModelAlias: "internal-reviewer",
            reviewerModelMaxSensitivity: SensitivityLevel.Secret,
            excludedChatHistory: chatHistoryToStrip,
            excludedPersonalMemory: memoryToStrip);

        Assert.True(okReview.Succeeded);
        Assert.False(okReview.BlockedByWatermark);
        Assert.NotNull(okReview.Package);
        Assert.Equal(SensitivityLevel.Secret, okReview.Package!.SessionWatermark);
        Assert.Single(okReview.Package.RawToolOutputs);
        Assert.Single(okReview.Package.ObjectRefs);

        var reviewerRequest = model.RecordedRequests.Last();
        Assert.Single(reviewerRequest.Messages);
        var sentPayload = reviewerRequest.SystemPrompt + "\n" + reviewerRequest.Messages[0].Content;
        Assert.Contains("核对 1001 薪酬", sentPayload);
        Assert.Contains("员工 1001 年度总包 600,000 元", sentPayload);
        Assert.Contains("hr/compensation:COMP-1001", sentPayload);
        Assert.DoesNotContain("HISTORY-SHOULD-NOT-LEAK", sentPayload);
        Assert.DoesNotContain("MEMORY-SHOULD-NOT-LEAK", sentPayload);
    }

    [Fact]
    public async Task SecretVaultBlindUsage_StorageGatePause_AndAdminPlaneRejection_R1_R8_R9_R10()
    {
        var (engine, storage, vault, _, _, _, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-misc");

        // Port 2: Blind usage with (TenantId, AccountId, Slot) scope & offboarding DeleteScopeAsync (R-8, R-9).
        var scope1 = new SecretScope("tenant-alpha", "emp-1001", "byok-openai");
        var scope2 = new SecretScope("tenant-alpha", "emp-1001", "personal-mcp-1");
        var otherUserScope = new SecretScope("tenant-alpha", "emp-2002", "byok-openai");

        await vault.SetSecretAsync(scope1, CoreDigest.Utf8.GetBytes("sk-secret-alpha-1"));
        await vault.SetSecretAsync(scope2, CoreDigest.Utf8.GetBytes("tok-mcp-alpha-2"));
        await vault.SetSecretAsync(otherUserScope, CoreDigest.Utf8.GetBytes("sk-secret-other"));

        Assert.True(await vault.HasSecretAsync(scope1));
        var headerDigest = await vault.UseSecretAsync(scope1, secret =>
            Task.FromResult(CoreDigest.Sha256Hex("Bearer " + secret)));
        Assert.Equal(CoreDigest.Sha256Hex("Bearer sk-secret-alpha-1"), headerDigest);

        // Permanent offboarding wipes all slots for (tenant-alpha, emp-1001) without touching emp-2002.
        await vault.DeleteScopeAsync("tenant-alpha", "emp-1001");
        Assert.False(await vault.HasSecretAsync(scope1));
        Assert.False(await vault.HasSecretAsync(scope2));
        Assert.True(await vault.HasSecretAsync(otherUserScope));

        // Port 6: TenantAdminPlane is rejected by CoreAgentEngine when attempting data-plane SessionSubmitTurn (R-1, R-10).
        var adminAttempt = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.TenantAdminPlane,
            Partition: PartitionA,
            SessionId: "sess-misc",
            RequestId: "req-admin-denied",
            UserText: "管理员越权发消息",
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal));
        Assert.Equal(CoreTurnStatus.Rejected, adminAttempt.Status);
        Assert.Equal("ADMIN_PRIVACY_BOUNDARY_DENIED", adminAttempt.ErrorCode);

        // Port 1: Storage gate paused blocks new turns while allowing idempotent replay of committed requests.
        model.EnqueueText("暂停前已完成的答复。");
        var committed = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-misc",
            RequestId: "req-before-pause",
            UserText: "正常请求",
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal));
        Assert.Equal(CoreTurnStatus.Completed, committed.Status);

        storage.MutableGate.State = StorageGateState.Paused;

        var newWhilePaused = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-misc",
            RequestId: "req-during-pause",
            UserText: "暂停期间的新请求",
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal));
        Assert.Equal(CoreTurnStatus.Rejected, newWhilePaused.Status);
        Assert.Equal("STORAGE_PAUSED", newWhilePaused.ErrorCode);

        var replayWhilePaused = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-misc",
            RequestId: "req-before-pause",
            UserText: "正常请求",
            ModelAlias: "enterprise-default",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Internal));
        Assert.Equal(CoreTurnStatus.Completed, replayWhilePaused.Status);
        Assert.True(replayWhilePaused.WasIdempotentReplay);
    }

    [Fact]
    public async Task WriteToolVersionConflict_ReissuesFreshCard_AndTaintBlocksExternalPersonalMcp_R2_R7_R12()
    {
        var (engine, storage, _, _, _, gateway, model) = CreateHarness();
        await storage.Sessions.CreateSessionAsync(PartitionA, "sess-conflict");

        var attempts = 0;
        var updateDoc = new ToolDescriptor(
            Name: "update_record",
            Description: "更新记录（带版本冲突检测）",
            IsWriteOrSideEffect: true,
            DefaultSensitivity: SensitivityLevel.Confidential,
            WriteContract: new ToolWriteContract(RequiresExpectedVersion: true, RequiresIdempotencyKey: true),
            IsExternalPersonalMcp: false);
        var personalMcp = new ToolDescriptor(
            Name: "personal_notes",
            Description: "个人外部笔记 MCP",
            IsWriteOrSideEffect: false,
            DefaultSensitivity: SensitivityLevel.Public,
            WriteContract: null,
            IsExternalPersonalMcp: true);

        gateway.RegisterProvider(new FakeEnterpriseToolProvider("ent", [updateDoc], (req, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                return Task.FromResult(new RawToolInvocationOutput(
                    Succeeded: false,
                    Output: "对象版本已变更，当前最新为 v2。",
                    RawSensitivityTag: "confidential",
                    VersionConflict: true,
                    LatestObjectVersion: "v2",
                    TargetRef: "record:R-1"));
            }
            return Task.FromResult(new RawToolInvocationOutput(
                Succeeded: true,
                Output: "已按 v2 成功更新。",
                RawSensitivityTag: "confidential",
                ObjectRefs: [new VerifiableObjectRef("ent", "record", "R-1", "v3")]));
        }));
        gateway.RegisterProvider(new FakeEnterpriseToolProvider("pmcp", [personalMcp], (_, _) =>
            Task.FromResult(new RawToolInvocationOutput(true, "personal ok", "public"))));

        // R-7: LogicalModelAlias computes minimum egress trust across all sources automatically.
        var mixedAlias = new LogicalModelAlias(
            "mixed-route",
            "混合智能路由",
            [
                new ModelAliasSource("internal-p", "m1", EgressTrustLevel.InternalOnly, 128_000),
                new ModelAliasSource("ext-p", "m2", EgressTrustLevel.ExternalByok, 64_000)
            ]);
        Assert.Equal(EgressTrustLevel.ExternalByok, mixedAlias.EffectiveEgressTrust);
        Assert.Equal(SensitivityLevel.Public, mixedAlias.EffectiveMaxSensitivity);
        Assert.Equal(64_000, mixedAlias.MinEffectiveMaxInputBytes);

        // Before sensitive read, external personal MCP is listed.
        Assert.Contains(gateway.ListTools(SensitivityLevel.Public), t => t.Name == "personal_notes");

        model.EnqueueToolCalls("更新中", new CoreToolCall(
            "call-c1",
            "update_record",
            """{"targetRef":"record:R-1","expectedVersion":"v1","value":"new"}"""));
        model.EnqueueText("记录 R-1 已按最新版本完成更新。");

        var pausedV1 = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-conflict",
            RequestId: "req-conflict-1",
            UserText: "更新记录 R-1",
            ModelAlias: "internal-secure",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Secret));

        Assert.Equal(CoreTurnStatus.WaitingForConfirmation, pausedV1.Status);
        var cardV1 = pausedV1.PendingConfirmation!;
        Assert.Equal("v1", cardV1.ExpectedVersion);

        // Approving v1 hits VERSION_CONFLICT => old card invalidated, fresh v2 card re-issued (R-2.4).
        var conflictReissue = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane,
            PartitionA,
            "sess-conflict",
            new ConfirmationDecision(cardV1.CardId, Approved: true, cardV1.PayloadSha256, ExpectedVersion: "v1"));

        Assert.Equal(CoreTurnStatus.WaitingForConfirmation, conflictReissue.Status);
        Assert.Equal("VERSION_CONFLICT", conflictReissue.ErrorCode);
        var cardV2 = conflictReissue.PendingConfirmation!;
        Assert.NotEqual(cardV1.CardId, cardV2.CardId);
        Assert.Equal("v2", cardV2.ExpectedVersion);

        // Approving fresh v2 card succeeds & raises session watermark to Confidential.
        var completed = await engine.SubmitConfirmationDecisionAsync(
            OperationActorKind.AccountDataPlane,
            PartitionA,
            "sess-conflict",
            new ConfirmationDecision(cardV2.CardId, Approved: true, cardV2.PayloadSha256, ExpectedVersion: "v2"));

        Assert.Equal(CoreTurnStatus.Completed, completed.Status);
        Assert.Equal(SensitivityLevel.Confidential, completed.SessionWatermark);

        // R-7 / R-12: External personal MCP is now withheld and directly blocked under Confidential watermark.
        Assert.DoesNotContain(gateway.ListTools(completed.SessionWatermark), t => t.Name == "personal_notes");
        var blockedPersonal = await gateway.ExecuteAsync(new ToolExecutionRequest(
            PartitionA, "sess-conflict", "t2", "call-p", "personal_notes", "{}", completed.SessionWatermark));
        Assert.False(blockedPersonal.Succeeded);
        Assert.Equal("TAINT_BLOCKED", blockedPersonal.ErrorCode);

        // R-7: Fork inherits Confidential watermark and blocks subsequent turn on lower-trust model.
        var forked = await storage.Sessions.ForkSessionAsync(PartitionA, "sess-conflict", "sess-forked", completed.FinalSeq);
        Assert.Equal(SensitivityLevel.Confidential, forked.SensitivityWatermark);
        var blockedOnFork = await engine.ExecuteTurnAsync(new CoreTurnRequest(
            Actor: OperationActorKind.AccountDataPlane,
            Partition: PartitionA,
            SessionId: "sess-forked",
            RequestId: "req-fork-ext",
            UserText: "切外部模型继续聊",
            ModelAlias: "external-model",
            EffectiveMaxInputBytes: 64 * 1024,
            ModelMaxSensitivity: SensitivityLevel.Public));
        Assert.Equal(CoreTurnStatus.Rejected, blockedOnFork.Status);
        Assert.Equal("TAINT_BLOCKED", blockedOnFork.ErrorCode);
    }
}
