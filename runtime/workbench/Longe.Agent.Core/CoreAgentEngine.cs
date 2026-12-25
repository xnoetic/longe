using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core;

// D-87, D-88, D-90, R-1..R-10, S-2.
// Portable core agent engine built strictly on the 6 decoupled ports + ICoreModelClient.
// Zero dependency on Longe.LocalStorage, OS keychain, or local filesystem project directories.

[JsonConverter(typeof(CoreTurnStatusJson))]
public enum CoreTurnStatus
{
    Completed = 0,
    WaitingForConfirmation = 1,
    WaitingForInterview = 2,
    Stopped = 3,
    Rejected = 4,
    Failed = 5,
    // R-2: Same requestId replayed while the original turn has not reached a terminal receipt yet.
    InProgress = 6
}

internal sealed class CoreTurnStatusJson() : JsonStringEnumConverter<CoreTurnStatus>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

public sealed record CoreInterviewOption(
    string Label,
    string? Detail = null,
    string? Counterexample = null,
    bool Recommended = false);

public sealed record CoreInterviewQuestion(
    string Question,
    IReadOnlyList<CoreInterviewOption>? Options = null,
    bool Multiple = false);

public sealed record CoreInterviewProposal(
    string InterviewId,
    string SessionId,
    string TaskId,
    string ToolCallId,
    IReadOnlyList<CoreInterviewQuestion> Questions);

public sealed record CoreInterviewAnswer(
    string InterviewId,
    IReadOnlyList<string> Answers);

public sealed record CoreTurnRequest(
    OperationActorKind Actor,
    AgentPartitionKey Partition,
    string SessionId,
    string RequestId,
    string UserText,
    string ModelAlias,
    int EffectiveMaxInputBytes,
    SensitivityLevel ModelMaxSensitivity,
    string? Layer1BusinessPrompt = null,
    IReadOnlyDictionary<string, string>? WhiteLabelVariables = null,
    long? SubmittedSkillCatalogRevision = null,
    string? SubmittedSkillCatalogDigest = null,
    IReadOnlyList<string>? SelectedSkillIds = null,
    IReadOnlyList<MemoryReferenceItem>? PersonalMemoryItems = null,
    int MaxSteps = 8,
    int MaxSelfHealingRetries = 3);

public sealed record CoreTurnResult(
    CoreTurnStatus Status,
    string TaskId,
    string RequestId,
    bool WasIdempotentReplay,
    string AssistantText,
    long FinalSeq,
    SensitivityLevel SessionWatermark,
    PromptAssemblyResult? PromptAssembly = null,
    ConfirmationCardProposal? PendingConfirmation = null,
    CoreInterviewProposal? PendingInterview = null,
    IReadOnlyList<ColdReviewToolEvidence>? TurnToolEvidence = null,
    IReadOnlyList<VerifiableObjectRef>? TurnObjectRefs = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record ColdReviewRunResult(
    bool Succeeded,
    bool BlockedByWatermark,
    string ReviewText,
    ServerColdReviewPackage? Package = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed class CoreAgentEngine
{
    public const string AskUserToolName = "ask_user";

    private const string NotExecutedAfterConfirmationPause =
        "未执行：同一步中前序写操作在等待确认，本调用未执行；如仍需要请重新调用。";

    private const string SessionBusyMessage =
        "会话有进行中或待确认、待回答的回合，请在其结束后重试。";

    private static readonly ToolDescriptor AskUserDescriptor = new(
        Name: AskUserToolName,
        Description: "向用户发起结构化选择题访谈以澄清关键意图歧义，访谈回答不构成写操作批准。",
        IsWriteOrSideEffect: false,
        DefaultSensitivity: SensitivityLevel.Public,
        WriteContract: null,
        IsExternalPersonalMcp: false,
        ParametersSchemaJson: """{"type":"object","required":["questions"],"properties":{"questions":{"type":"array"}}}""");

    private readonly IAgentStoragePort storage;
    private readonly ISecretVaultPort secrets;
    private readonly ISkillSourcePort skills;
    private readonly IPromptAssemblerPort promptAssembler;
    private readonly IColdReviewPackageExtractor coldReviewExtractor;
    private readonly IToolGatewayPort toolGateway;
    private readonly IOperationAuthorizer authorizer;
    private readonly ICoreModelClient modelClient;
    private readonly TimeProvider clock;

    private readonly ConcurrentDictionary<string, SuspendedConfirmationState> pendingConfirmations =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SuspendedInterviewState> pendingInterviews =
        new(StringComparer.Ordinal);
    // R-2, S-2: One occupant per (partition, session). Taken atomically at admission, kept while the turn is
    // executing or paused on a card / interview, released when the turn reaches a terminal state.
    private readonly ConcurrentDictionary<string, SessionLease> occupiedSessions = new(StringComparer.Ordinal);

    public CoreAgentEngine(
        IAgentStoragePort storage,
        ISecretVaultPort secrets,
        ISkillSourcePort skills,
        IPromptAssemblerPort promptAssembler,
        IColdReviewPackageExtractor coldReviewExtractor,
        IToolGatewayPort toolGateway,
        IOperationAuthorizer authorizer,
        ICoreModelClient modelClient,
        TimeProvider? timeProvider = null)
    {
        this.storage = storage ?? throw new ArgumentNullException(nameof(storage));
        this.secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        this.skills = skills ?? throw new ArgumentNullException(nameof(skills));
        this.promptAssembler = promptAssembler ?? throw new ArgumentNullException(nameof(promptAssembler));
        this.coldReviewExtractor = coldReviewExtractor ?? throw new ArgumentNullException(nameof(coldReviewExtractor));
        this.toolGateway = toolGateway ?? throw new ArgumentNullException(nameof(toolGateway));
        this.authorizer = authorizer ?? throw new ArgumentNullException(nameof(authorizer));
        this.modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
        clock = timeProvider ?? TimeProvider.System;
    }

    public ISecretVaultPort Secrets => secrets;

    /// <summary>
    /// Executes one portable multi-step turn backed strictly by the 6 ports (D-87, D-88, R-1..R-7, S-2).
    /// </summary>
    public async Task<CoreTurnResult> ExecuteTurnAsync(
        CoreTurnRequest request,
        Func<AgentStreamDelta, CancellationToken, Task>? onDelta = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Port 6 (R-1): Default-deny operation whitelist check at entry.
        var auth = authorizer.Authorize(request.Actor, AgentOperationKind.SessionSubmitTurn);
        if (!auth.Allowed)
            return Rejected(request.RequestId, auth.ReasonCode, auth.Detail);

        // Port 1 (R-2): RequestId idempotency check BEFORE starting new work or charging storage gate.
        var fingerprint = ComputeRequestFingerprint(request);
        var existingReceipt = await storage.Sessions
            .LookupRequestAsync(request.Partition, request.SessionId, request.RequestId, ct)
            .ConfigureAwait(false);
        if (existingReceipt is not null)
            return await ReplayReceiptAsync(request, fingerprint, existingReceipt, ct).ConfigureAwait(false);

        // R-2: Occupy the session before any side effect; a second turn is refused instead of racing the first.
        var lease = new SessionLease(request.RequestId, fingerprint);
        var occupant = occupiedSessions.GetOrAdd(SessionKey(request.Partition, request.SessionId), lease);
        if (!ReferenceEquals(occupant, lease))
        {
            // The same requestId still answers as in progress even before its receipt becomes visible.
            return string.Equals(occupant.RequestId, request.RequestId, StringComparison.Ordinal)
                ? await ReplayReceiptAsync(
                    request,
                    fingerprint,
                    new IdempotentRequestReceipt(occupant.RequestId, occupant.RequestFingerprint, string.Empty, 0, "running"),
                    ct).ConfigureAwait(false)
                : Rejected(request.RequestId, "SESSION_BUSY", SessionBusyMessage);
        }

        return await HoldSessionAsync(
            request.Partition,
            request.SessionId,
            lease,
            () => AdmitAndRunTurnAsync(request, fingerprint, lease, onDelta, ct)).ConfigureAwait(false);
    }

    private async Task<CoreTurnResult> ReplayReceiptAsync(
        CoreTurnRequest request,
        string fingerprint,
        IdempotentRequestReceipt existingReceipt,
        CancellationToken ct)
    {
        if (!string.Equals(existingReceipt.RequestFingerprint, fingerprint, StringComparison.Ordinal))
            return Rejected(request.RequestId, "REQUEST_CONFLICT", "同一 requestId 携带了不同的请求内容指纹。");

        if (!string.IsNullOrWhiteSpace(existingReceipt.ResultJson))
        {
            CoreTurnResult? replayed = null;
            try
            {
                replayed = JsonSerializer.Deserialize(existingReceipt.ResultJson, AgentCoreJsonContext.Strict.CoreTurnResult);
            }
            catch (JsonException)
            {
                // Unreadable stored result is reported as missing below, never as Completed.
            }
            if (replayed is not null)
                return replayed with { WasIdempotentReplay = true };
        }

        // R-2: A receipt without a terminal result must never be reported as Completed.
        var currentSnap = await storage.Sessions
            .GetSnapshotAsync(request.Partition, request.SessionId, 0, ct)
            .ConfigureAwait(false);
        var inProgress = string.Equals(existingReceipt.Status, "running", StringComparison.Ordinal);
        return new CoreTurnResult(
            Status: inProgress ? CoreTurnStatus.InProgress : CoreTurnStatus.Failed,
            TaskId: existingReceipt.TaskId,
            RequestId: request.RequestId,
            WasIdempotentReplay: true,
            AssistantText: string.Empty,
            FinalSeq: currentSnap?.Seq ?? existingReceipt.AcceptedSeq,
            SessionWatermark: currentSnap?.SensitivityWatermark ?? SensitivityLevel.Public,
            ErrorCode: inProgress ? "REQUEST_IN_PROGRESS" : "RECEIPT_RESULT_MISSING",
            ErrorMessage: inProgress
                ? "该 requestId 对应的回合尚未结束（执行中或等待确认）。"
                : "该 requestId 的回执缺少结果，无法确认回合结局。");
    }

    private async Task<CoreTurnResult> AdmitAndRunTurnAsync(
        CoreTurnRequest request,
        string fingerprint,
        SessionLease lease,
        Func<AgentStreamDelta, CancellationToken, Task>? onDelta,
        CancellationToken ct)
    {
        // R-2: The same requestId may have finished between the first lookup and occupying the session.
        var finishedReceipt = await storage.Sessions
            .LookupRequestAsync(request.Partition, request.SessionId, request.RequestId, ct)
            .ConfigureAwait(false);
        if (finishedReceipt is not null)
            return await ReplayReceiptAsync(request, fingerprint, finishedReceipt, ct).ConfigureAwait(false);

        // Port 1 (R-27): Storage gate check before any new durable write.
        var gate = storage.Gate.CheckWrite("submit_turn");
        if (!gate.Allowed)
            return Rejected(request.RequestId, gate.ReasonCode ?? "STORAGE_PAUSED", gate.Message);

        // Load session snapshot & enforce partition visibility / read-only guard.
        var snapshot = await storage.Sessions
            .GetSnapshotAsync(request.Partition, request.SessionId, 0, ct)
            .ConfigureAwait(false);
        if (snapshot is null)
            return Rejected(request.RequestId, "NO_SESSION", "会话不存在或无权访问。");
        if (snapshot.ReadOnly || snapshot.Archived)
            return Rejected(request.RequestId, "READ_ONLY", "只读或已归档会话禁止提交新回合。");

        // R-7: Check existing session sensitivity watermark against target model egress ceiling.
        if (!SensitivityPolicy.AllowsEgress(snapshot.SensitivityWatermark, request.ModelMaxSensitivity))
        {
            return Rejected(
                request.RequestId,
                "TAINT_BLOCKED",
                $"会话当前敏感水位 {snapshot.SensitivityWatermark} 超出目标模型允许上限 {request.ModelMaxSensitivity}（R-7）。",
                snapshot.Seq,
                snapshot.SensitivityWatermark);
        }

        // Port 3 (R-4, R-6): Validate skill catalog revision/digest and resolve active skills.
        var catalog = await skills.GetCatalogAsync(ct).ConfigureAwait(false);
        IReadOnlyList<SkillPackageDescriptor> activeSkills;
        if (request.SubmittedSkillCatalogRevision.HasValue ||
            request.SubmittedSkillCatalogDigest is not null ||
            request.SelectedSkillIds is { Count: > 0 })
        {
            var validation = skills.ValidateSelection(
                request.SubmittedSkillCatalogRevision ?? -1,
                request.SubmittedSkillCatalogDigest,
                request.SelectedSkillIds ?? []);
            if (!validation.IsValid)
            {
                return Rejected(
                    request.RequestId,
                    validation.ErrorCode ?? "STALE_SKILL_CATALOG",
                    validation.ErrorMessage,
                    snapshot.Seq,
                    snapshot.SensitivityWatermark);
            }
            activeSkills = validation.AllActiveSkills;
        }
        else
        {
            activeSkills = catalog.Skills.Where(s => s.TriggerMode == SkillTriggerMode.AlwaysOn).ToArray();
        }

        // Port 4 (R-3, R-4, R-5, R-7): Assemble 4-layer prompt & enforce fixed-header budget and memory filtering.
        PromptAssemblyResult assembled;
        try
        {
            assembled = promptAssembler.Assemble(new PromptAssemblyInput(
                Layer0SafetyBase: promptAssembler.ImmutableLayer0SafetyBase,
                Layer1BusinessPrompt: request.Layer1BusinessPrompt,
                WhiteLabelVariables: request.WhiteLabelVariables,
                ActiveSkills: activeSkills,
                PersonalMemoryItems: request.PersonalMemoryItems ?? [],
                EffectiveMaxInputBytes: request.EffectiveMaxInputBytes,
                TargetModelMaxSensitivity: request.ModelMaxSensitivity));
        }
        catch (AgentCoreException ex)
        {
            return Rejected(request.RequestId, ex.Code, ex.Message, snapshot.Seq, snapshot.SensitivityWatermark);
        }

        // R-7: Turn starting watermark = max(session watermark, highest injected memory sensitivity).
        var watermark = SensitivityPolicy.Raise(snapshot.SensitivityWatermark, assembled.HighestIncludedMemorySensitivity);
        if (!SensitivityPolicy.AllowsEgress(watermark, request.ModelMaxSensitivity))
        {
            return Rejected(
                request.RequestId,
                "TAINT_BLOCKED",
                "本轮注入后的敏感水位超出目标模型允许上限（R-7）。",
                snapshot.Seq,
                watermark);
        }

        var taskId = CoreDigest.ObjectSha256(
            new TaskIdPayload(request.Partition, request.SessionId, request.RequestId, clock.GetUtcNow().UtcTicks),
            AgentCoreJsonContext.Strict.TaskIdPayload)[..32];

        // Persist hash-chained turn_accepted entry with optimistic revision check.
        var acceptPayload = JsonSerializer.Serialize(
            new TurnAcceptedPayload(request.UserText, request.ModelAlias, assembled.SkippedHighSensitivityMemoryCount),
            AgentCoreJsonContext.Strict.TurnAcceptedPayload);

        var accepted = await storage.Sessions.AppendEntryAsync(
            request.Partition,
            request.SessionId,
            snapshot.Revision,
            kind: "turn_accepted",
            payloadJson: acceptPayload,
            requestId: request.RequestId,
            requestFingerprint: fingerprint,
            taskId: taskId,
            raiseWatermark: watermark,
            ct: ct).ConfigureAwait(false);

        if (!accepted.Committed)
        {
            return Rejected(
                request.RequestId,
                accepted.OptimisticConcurrencyConflict ? "STALE_REVISION" : (accepted.FailureCode ?? "STORAGE_FAILED"),
                "会话修订已变化，无法受理当前回合。",
                accepted.CurrentSeq,
                watermark);
        }

        var messages = BuildConversationMessages(snapshot.Entries);
        messages.Add(new CoreModelMessage("user", request.UserText));

        var loopState = new TurnExecutionContext(
            Request: request,
            TaskId: taskId,
            RequestFingerprint: fingerprint,
            Lease: lease,
            AcceptedSeq: accepted.CurrentSeq,
            CurrentRevision: accepted.CurrentRevision,
            CurrentSeq: accepted.CurrentSeq,
            Watermark: watermark,
            PromptAssembly: assembled,
            Messages: messages,
            ToolEvidence: [],
            ObjectRefs: [],
            StepCount: 0,
            SelfHealCount: 0,
            StreamSequence: 0);

        return await GuardTurnAsync(loopState, async () =>
        {
            await storage.Sessions.CommitRequestReceiptAsync(
                request.Partition,
                request.SessionId,
                new IdempotentRequestReceipt(request.RequestId, fingerprint, taskId, accepted.CurrentSeq, "running"),
                ct).ConfigureAwait(false);

            return await RunLoopAsync(loopState, onDelta, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resumes or rejects a turn paused at a write-tool confirmation card (R-2).
    /// Reject => 0 executions; payload hash mismatch => denied with 0 executions; approve => 1 execution.
    /// </summary>
    public async Task<CoreTurnResult> SubmitConfirmationDecisionAsync(
        OperationActorKind actor,
        AgentPartitionKey partition,
        string sessionId,
        ConfirmationDecision decision,
        Func<AgentStreamDelta, CancellationToken, Task>? onDelta = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decision);

        var auth = authorizer.Authorize(actor, AgentOperationKind.DecisionApproveOrReject);
        if (!auth.Allowed)
            return Rejected(string.Empty, auth.ReasonCode, auth.Detail);

        var key = PendingKey(partition, sessionId, decision.CardId);
        if (!pendingConfirmations.TryGetValue(key, out var suspended))
            return Rejected(string.Empty, "CONFIRMATION_NOT_FOUND", "未找到对应的待审批确认卡或无权操作。");

        var ctx = suspended.Context;
        var card = suspended.Card;

        // R-2: Validate the binding before claiming, so a tampered / mismatched approval executes 0 writes,
        // journals nothing and leaves the card pending for the owner.
        if (decision.Approved)
        {
            var mismatch =
                !string.Equals(decision.SubmittedPayloadSha256, card.PayloadSha256, StringComparison.Ordinal)
                    ? ("PAYLOAD_HASH_MISMATCH", "写操作载荷哈希与确认卡绑定哈希不一致，已拒绝执行（R-2）。")
                : card.ExpectedVersion is not null && decision.ExpectedVersion is not null &&
                    !string.Equals(decision.ExpectedVersion, card.ExpectedVersion, StringComparison.Ordinal)
                    ? ("VERSION_MISMATCH", "期望对象版本与确认卡绑定版本不一致，已拒绝执行（R-2）。")
                : ((string Code, string Message)?)null;
            if (mismatch is var (code, message))
            {
                return new CoreTurnResult(
                    Status: CoreTurnStatus.Rejected,
                    TaskId: ctx.TaskId,
                    RequestId: ctx.Request.RequestId,
                    WasIdempotentReplay: false,
                    AssistantText: string.Empty,
                    FinalSeq: ctx.CurrentSeq,
                    SessionWatermark: ctx.Watermark,
                    PromptAssembly: ctx.PromptAssembly,
                    PendingConfirmation: card,
                    ErrorCode: code,
                    ErrorMessage: message);
            }
        }

        // R-2: Atomically claim the pending card before any execution so concurrent approvals of the same
        // card can never execute the write twice; only the claimant proceeds, others see NOT_FOUND.
        if (!pendingConfirmations.TryRemove(KeyValuePair.Create(key, suspended)))
            return Rejected(string.Empty, "CONFIRMATION_NOT_FOUND", "未找到对应的待审批确认卡或无权操作。");

        if (!decision.Approved)
        {
            return await ResumeTurnAsync(ctx, async () =>
            {
                var append = await AppendDurableAsync(
                    ctx,
                    kind: "confirmation_rejected",
                    payloadJson: JsonSerializer.Serialize(new CardRejectedPayload(decision.CardId, decision.Reason), AgentCoreJsonContext.Strict.CardRejectedPayload),
                    ct: CancellationToken.None).ConfigureAwait(false);

                var rejectedResult = new CoreTurnResult(
                    Status: CoreTurnStatus.Rejected,
                    TaskId: ctx.TaskId,
                    RequestId: ctx.Request.RequestId,
                    WasIdempotentReplay: false,
                    AssistantText: "已拒绝写操作确认卡，未执行任何写入。",
                    FinalSeq: append.CurrentSeq,
                    SessionWatermark: ctx.Watermark,
                    PromptAssembly: ctx.PromptAssembly,
                    TurnToolEvidence: [..ctx.ToolEvidence],
                    TurnObjectRefs: [..ctx.ObjectRefs],
                    ErrorCode: "DECISION_REJECTED",
                    ErrorMessage: decision.Reason ?? "用户拒绝确认卡。");

                await CommitFinalReceiptAsync(ctx, "rejected", rejectedResult, CancellationToken.None).ConfigureAwait(false);
                return rejectedResult;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return await ResumeTurnAsync(ctx, async () =>
        {
            // R-2, R-9.3: Journal the approval with its reconciliation fields before dispatch. The append also
            // verifies the session revision, so a stale session ends the turn with 0 writes.
            ct.ThrowIfCancellationRequested();
            await AppendDurableAsync(
                ctx,
                kind: "confirmation_approved",
                payloadJson: JsonSerializer.Serialize(new CardApprovedPayload(
                    card.CardId, card.ToolName, card.TargetRef, card.ExpectedVersion, card.IdempotencyKey),
                    AgentCoreJsonContext.Strict.CardApprovedPayload),
                ct: CancellationToken.None).ConfigureAwait(false);

            ToolExecutionResult toolResult;
            try
            {
                // Execute governed write tool with the bound pending card & owner's approval decision.
                toolResult = await toolGateway.ExecuteAsync(
                    new ToolExecutionRequest(
                        Partition: ctx.Request.Partition,
                        SessionId: ctx.Request.SessionId,
                        TaskId: ctx.TaskId,
                        ToolCallId: suspended.ToolCall.CallId,
                        ToolName: suspended.ToolCall.ToolName,
                        ArgumentsJson: suspended.ToolCall.ArgumentsJson,
                        CurrentSessionWatermark: ctx.Watermark,
                        ApprovedConfirmation: decision,
                        PendingCard: card),
                    ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // R-9.3: Dispatched without a result. Record it as unknown and end the turn: the write is never
                // retried and the model is never asked to decide whether it happened.
                await TryRecordWriteOutcomeAsync(ctx, card, "unknown", null).ConfigureAwait(false);
                var unknown = $"写操作已发出、结果未知，请到目标系统核对，不会自动重试：工具 {card.ToolName}，" +
                    $"对象 {card.TargetRef}，幂等键 {card.IdempotencyKey}（R-9）。";
                return ct.IsCancellationRequested
                    ? await HandleExplicitStopAsync(ctx, unknown).ConfigureAwait(false)
                    : await FailTurnAsync(ctx, "WRITE_OUTCOME_UNKNOWN", unknown).ConfigureAwait(false);
            }

            var reissued = toolResult.VersionConflict && toolResult.ConfirmationCard is not null;
            if (!reissued)
                ctx.Watermark = SensitivityPolicy.Raise(ctx.Watermark, toolResult.EffectiveSensitivity);
            var recorded = await TryRecordWriteOutcomeAsync(
                ctx,
                card,
                toolResult.Succeeded ? "succeeded" : reissued ? "version_conflict" : "failed",
                toolResult).ConfigureAwait(false);
            if (!recorded)
                throw new AgentCoreException("STORAGE_FAILED", "写操作已返回结果，但结果未能写入会话日志，请到目标系统核对。");

            // R-2.4: On version conflict, invalidate the old card and stage the newly issued card.
            if (toolResult.VersionConflict && toolResult.ConfirmationCard is { } freshCard)
            {
                await AppendDurableAsync(
                    ctx,
                    kind: "confirmation_reissued",
                    payloadJson: JsonSerializer.Serialize(new CardReissuedPayload(
                        card.CardId, freshCard.CardId, toolResult.LatestObjectVersion),
                        AgentCoreJsonContext.Strict.CardReissuedPayload),
                    ct: CancellationToken.None).ConfigureAwait(false);

                // Stage the fresh card only after the reissue entry is durable.
                pendingConfirmations[PendingKey(partition, sessionId, freshCard.CardId)] = suspended with { Card = freshCard };

                return new CoreTurnResult(
                    Status: CoreTurnStatus.WaitingForConfirmation,
                    TaskId: ctx.TaskId,
                    RequestId: ctx.Request.RequestId,
                    WasIdempotentReplay: false,
                    AssistantText: string.Empty,
                    FinalSeq: ctx.CurrentSeq,
                    SessionWatermark: ctx.Watermark,
                    PromptAssembly: ctx.PromptAssembly,
                    PendingConfirmation: freshCard,
                    TurnToolEvidence: [..ctx.ToolEvidence],
                    TurnObjectRefs: [..ctx.ObjectRefs],
                    ErrorCode: "VERSION_CONFLICT",
                    ErrorMessage: toolResult.Output);
            }

            // Approved and executed once: record evidence, resume model loop.
            ctx.ToolEvidence.Add(new ColdReviewToolEvidence(
                suspended.ToolCall.CallId,
                suspended.ToolCall.ToolName,
                toolResult.Output,
                toolResult.EffectiveSensitivity));
            ctx.ObjectRefs.AddRange(toolResult.ObjectRefs);

            // Every tool_call of the replayed assistant step gets exactly one tool result (R-2, D-87):
            // calls before the write keep their outputs, calls after it are reported as not executed.
            ctx.Messages.Add(new CoreModelMessage("assistant", suspended.AssistantLeadText, suspended.AssistantToolCalls));
            foreach (var priorResult in suspended.PriorToolOutputs)
                ctx.Messages.Add(new CoreModelMessage("tool", priorResult.Output, ToolCallId: priorResult.CallId));
            ctx.Messages.Add(new CoreModelMessage("tool", toolResult.Output, ToolCallId: suspended.ToolCall.CallId));
            foreach (var skipped in suspended.SkippedToolCalls)
                ctx.Messages.Add(new CoreModelMessage("tool", NotExecutedAfterConfirmationPause, ToolCallId: skipped.CallId));

            return await RunLoopAsync(ctx, onDelta, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resumes a turn paused at a structured <c>ask_user</c> interview (R-2, D-87).
    /// </summary>
    public async Task<CoreTurnResult> SubmitInterviewAnswerAsync(
        OperationActorKind actor,
        AgentPartitionKey partition,
        string sessionId,
        CoreInterviewAnswer answer,
        Func<AgentStreamDelta, CancellationToken, Task>? onDelta = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(answer);

        var auth = authorizer.Authorize(actor, AgentOperationKind.InterviewAnswer);
        if (!auth.Allowed)
            return Rejected(string.Empty, auth.ReasonCode, auth.Detail);

        var key = PendingKey(partition, sessionId, answer.InterviewId);
        if (!pendingInterviews.TryGetValue(key, out var suspended))
            return Rejected(string.Empty, "INTERVIEW_NOT_FOUND", "未找到对应的待回答访谈或无权操作。");

        var ctx = suspended.Context;
        // Validate before claiming so a malformed answer leaves the interview pending for a corrected answer.
        if (answer.Answers is null || answer.Answers.Count != suspended.Proposal.Questions.Count)
            return Rejected(ctx.Request.RequestId, "BAD_INPUT", "回答条数与访谈问题数量不一致。", ctx.CurrentSeq, ctx.Watermark);

        // Atomic claim: only one answer may resume the paused turn.
        if (!pendingInterviews.TryRemove(KeyValuePair.Create(key, suspended)))
            return Rejected(string.Empty, "INTERVIEW_NOT_FOUND", "未找到对应的待回答访谈或无权操作。");

        var summary = new StringBuilder();
        for (var i = 0; i < suspended.Proposal.Questions.Count; i++)
        {
            if (i > 0) summary.AppendLine();
            summary.Append(suspended.Proposal.Questions[i].Question)
                .Append(" => ")
                .Append(answer.Answers[i]);
        }

        var answerText = summary.ToString();
        return await ResumeTurnAsync(ctx, async () =>
        {
            await AppendDurableAsync(
                ctx,
                kind: "interview_answered",
                payloadJson: JsonSerializer.Serialize(new InterviewAnswerPayload(answer.InterviewId, answerText), AgentCoreJsonContext.Strict.InterviewAnswerPayload),
                ct: ct).ConfigureAwait(false);

            ctx.Messages.Add(new CoreModelMessage("assistant", suspended.AssistantLeadText, [suspended.AskToolCall]));
            ctx.Messages.Add(new CoreModelMessage("tool", answerText, ToolCallId: suspended.AskToolCall.CallId));

            return await RunLoopAsync(ctx, onDelta, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Explicitly stops a turn paused on a confirmation card or interview (S-2): executes no tool, writes the
    /// stopped entry and receipt, and frees the session. <paramref name="pendingId"/> is the card or interview id.
    /// </summary>
    public async Task<CoreTurnResult> StopPendingTurnAsync(
        OperationActorKind actor,
        AgentPartitionKey partition,
        string sessionId,
        string pendingId)
    {
        var auth = authorizer.Authorize(actor, AgentOperationKind.SessionStop);
        if (!auth.Allowed)
            return Rejected(string.Empty, auth.ReasonCode, auth.Detail);

        // Same atomic claim as approving or answering, so a stop and an approval can never both win.
        var key = PendingKey(partition, sessionId, pendingId);
        var ctx = pendingConfirmations.TryRemove(key, out var confirmation) ? confirmation.Context
            : pendingInterviews.TryRemove(key, out var interview) ? interview.Context
            : null;
        if (ctx is null)
            return Rejected(string.Empty, "PENDING_NOT_FOUND", "未找到对应的待确认或待回答回合，或无权操作。");

        return await HoldSessionAsync(partition, sessionId, ctx.Lease, () => HandleExplicitStopAsync(ctx)).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an independent server cold review with strictly zero chat history and zero personal memory,
    /// enforcing session sensitivity watermark checks against the reviewer model (D-90 Q3, R-3, R-7).
    /// </summary>
    public async Task<ColdReviewRunResult> RunColdReviewAsync(
        OperationActorKind actor,
        AgentPartitionKey partition,
        string sessionId,
        string turnQuestion,
        string conclusionUnderReview,
        IReadOnlyList<ColdReviewToolEvidence> turnToolEvidence,
        IReadOnlyList<VerifiableObjectRef> turnObjectRefs,
        string reviewerModelAlias,
        SensitivityLevel reviewerModelMaxSensitivity,
        IReadOnlyList<string>? excludedChatHistory = null,
        IReadOnlyList<MemoryReferenceItem>? excludedPersonalMemory = null,
        CancellationToken ct = default)
    {
        var auth = authorizer.Authorize(actor, AgentOperationKind.ColdReviewTrigger);
        if (!auth.Allowed)
            return new ColdReviewRunResult(false, false, string.Empty, null, auth.ReasonCode, auth.Detail);

        var snapshot = await storage.Sessions
            .GetSnapshotAsync(partition, sessionId, 0, ct)
            .ConfigureAwait(false);
        if (snapshot is null)
            return new ColdReviewRunResult(false, false, string.Empty, null, "NO_SESSION", "会话不存在或无权访问。");

        // S-2, R-2: Writing the review entry would advance the session revision underneath a turn that is
        // executing or paused in this engine and break its next append; refuse instead of racing it.
        if (IsSessionBusy(partition, sessionId))
            return new ColdReviewRunResult(false, false, string.Empty, null, "SESSION_BUSY", SessionBusyMessage);

        var extracted = coldReviewExtractor.Extract(new ColdReviewExtractionRequest(
            TurnQuestion: turnQuestion,
            ConclusionUnderReview: conclusionUnderReview,
            CurrentTurnToolOutputs: turnToolEvidence,
            CurrentTurnObjectRefs: turnObjectRefs,
            SessionWatermark: snapshot.SensitivityWatermark,
            ReviewerModelMaxSensitivity: reviewerModelMaxSensitivity,
            ExcludedChatHistory: excludedChatHistory,
            ExcludedPersonalMemory: excludedPersonalMemory));

        if (extracted.BlockedByWatermark)
        {
            return new ColdReviewRunResult(
                Succeeded: false,
                BlockedByWatermark: true,
                ReviewText: string.Empty,
                Package: null,
                ErrorCode: "TAINT_BLOCKED",
                ErrorMessage: extracted.BlockReason);
        }

        var reviewTaskId = CoreDigest.ObjectSha256(
            new ReviewTaskIdPayload(partition, sessionId, reviewerModelAlias, clock.GetUtcNow().UtcTicks),
            AgentCoreJsonContext.Strict.ReviewTaskIdPayload)[..32];

        // Strictly zero prior history and zero personal memory in the model request (D-90 Q3).
        var response = await modelClient.CompleteAsync(
            new CoreModelRequest(
                SessionId: sessionId,
                TaskId: reviewTaskId,
                ModelAlias: reviewerModelAlias,
                ModelMaxSensitivity: reviewerModelMaxSensitivity,
                SystemPrompt: ServerColdReviewPackageExtractor.ColdReviewSystemPrompt,
                Messages: [new CoreModelMessage("user", extracted.FormattedPrompt)],
                Tools: []),
            static (_, _) => Task.CompletedTask,
            ct).ConfigureAwait(false);

        // Occupy the session for the append so a turn admitted meanwhile cannot lose its revision to the review.
        var sessionKey = SessionKey(partition, sessionId);
        var lease = new SessionLease(string.Empty, string.Empty);
        if (!occupiedSessions.TryAdd(sessionKey, lease))
            return new ColdReviewRunResult(false, false, response.Text, extracted.ServerPackage, "SESSION_BUSY", SessionBusyMessage);

        SessionAppendResult recorded;
        try
        {
            recorded = await storage.Sessions.AppendEntryAsync(
                partition,
                sessionId,
                snapshot.Revision,
                kind: "cold_review_completed",
                payloadJson: JsonSerializer.Serialize(new ColdReviewPayload(
                    reviewerModelAlias, extracted.ServerPackage?.SessionWatermark.ToString(), response.Text),
                    AgentCoreJsonContext.Strict.ColdReviewPayload),
                taskId: reviewTaskId,
                ct: ct).ConfigureAwait(false);
        }
        finally
        {
            occupiedSessions.TryRemove(KeyValuePair.Create(sessionKey, lease));
        }

        if (!recorded.Committed)
        {
            // Surface the conflict instead of claiming a recorded review; the review text is still returned.
            return new ColdReviewRunResult(
                Succeeded: false,
                BlockedByWatermark: false,
                ReviewText: response.Text,
                Package: extracted.ServerPackage,
                ErrorCode: recorded.OptimisticConcurrencyConflict ? "STALE_REVISION" : (recorded.FailureCode ?? "STORAGE_FAILED"),
                ErrorMessage: "冷复核结果未能写入会话日志（会话修订已变化或存储失败），请重试。");
        }

        return new ColdReviewRunResult(
            Succeeded: true,
            BlockedByWatermark: false,
            ReviewText: response.Text,
            Package: extracted.ServerPackage);
    }

    private async Task<CoreTurnResult> RunLoopAsync(
        TurnExecutionContext ctx,
        Func<AgentStreamDelta, CancellationToken, Task>? onDelta,
        CancellationToken ct)
    {
        while (ctx.StepCount < ctx.Request.MaxSteps)
        {
            ctx.StepCount++;

            // S-2: Explicit stop check before each step.
            if (ct.IsCancellationRequested)
                return await HandleExplicitStopAsync(ctx).ConfigureAwait(false);

            // R-7: Re-verify sensitivity watermark before every outbound model call.
            if (!SensitivityPolicy.AllowsEgress(ctx.Watermark, ctx.Request.ModelMaxSensitivity))
            {
                await AppendTerminalAsync(
                    ctx,
                    "turn_failed",
                    JsonSerializer.Serialize(new CodeOnlyPayload("TAINT_BLOCKED"), AgentCoreJsonContext.Strict.CodeOnlyPayload)).ConfigureAwait(false);

                var blocked = new CoreTurnResult(
                    Status: CoreTurnStatus.Rejected,
                    TaskId: ctx.TaskId,
                    RequestId: ctx.Request.RequestId,
                    WasIdempotentReplay: false,
                    AssistantText: string.Empty,
                    FinalSeq: ctx.CurrentSeq,
                    SessionWatermark: ctx.Watermark,
                    PromptAssembly: ctx.PromptAssembly,
                    TurnToolEvidence: [..ctx.ToolEvidence],
                    TurnObjectRefs: [..ctx.ObjectRefs],
                    ErrorCode: "TAINT_BLOCKED",
                    ErrorMessage: $"工具调用后会话水位升至 {ctx.Watermark}，超出模型允许上限 {ctx.Request.ModelMaxSensitivity}（R-7）。");

                await CommitFinalReceiptAsync(ctx, "rejected", blocked, CancellationToken.None).ConfigureAwait(false);
                return blocked;
            }

            var offeredTools = toolGateway.ListTools(ctx.Watermark)
                .Append(AskUserDescriptor)
                .ToArray();

            CoreModelResponse response;
            try
            {
                response = await modelClient.CompleteAsync(
                    new CoreModelRequest(
                        SessionId: ctx.Request.SessionId,
                        TaskId: ctx.TaskId,
                        ModelAlias: ctx.Request.ModelAlias,
                        ModelMaxSensitivity: ctx.Request.ModelMaxSensitivity,
                        SystemPrompt: ctx.PromptAssembly.SystemPrompt,
                        Messages: [..ctx.Messages],
                        Tools: offeredTools),
                    async (deltaText, token) =>
                    {
                        if (onDelta is not null && deltaText.Length > 0)
                        {
                            var seq = ++ctx.StreamSequence;
                            await onDelta(new AgentStreamDelta(ctx.Request.SessionId, ctx.TaskId, seq, deltaText), token)
                                .ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return await HandleExplicitStopAsync(ctx).ConfigureAwait(false);
            }

            // Text-only final answer => persist assistant_message + turn_completed and finish.
            if (response.ToolCalls.Count == 0)
            {
                if (onDelta is not null)
                {
                    var seq = ++ctx.StreamSequence;
                    await onDelta(new AgentStreamDelta(ctx.Request.SessionId, ctx.TaskId, seq, string.Empty, IsFinal: true), ct)
                        .ConfigureAwait(false);
                }

                await AppendDurableAsync(
                    ctx,
                    kind: "assistant_message",
                    payloadJson: JsonSerializer.Serialize(new TextOnlyPayload(response.Text), AgentCoreJsonContext.Strict.TextOnlyPayload),
                    ct: ct).ConfigureAwait(false);

                await AppendDurableAsync(
                    ctx,
                    kind: "turn_completed",
                    payloadJson: JsonSerializer.Serialize(new UsagePayload(
                        response.Usage.InputTokens, response.Usage.OutputTokens),
                        AgentCoreJsonContext.Strict.UsagePayload),
                    ct: ct).ConfigureAwait(false);

                var completed = new CoreTurnResult(
                    Status: CoreTurnStatus.Completed,
                    TaskId: ctx.TaskId,
                    RequestId: ctx.Request.RequestId,
                    WasIdempotentReplay: false,
                    AssistantText: response.Text,
                    FinalSeq: ctx.CurrentSeq,
                    SessionWatermark: ctx.Watermark,
                    PromptAssembly: ctx.PromptAssembly,
                    TurnToolEvidence: [..ctx.ToolEvidence],
                    TurnObjectRefs: [..ctx.ObjectRefs]);

                await CommitFinalReceiptAsync(ctx, "completed", completed, CancellationToken.None).ConfigureAwait(false);
                return completed;
            }

            // Handle built-in ask_user structured interview pause.
            var askCall = response.ToolCalls.FirstOrDefault(c => string.Equals(c.ToolName, AskUserToolName, StringComparison.Ordinal));
            if (askCall is not null)
            {
                if (!TryParseInterviewQuestions(askCall.ArgumentsJson, out var questions, out var parseError))
                {
                    // D-87: Self-healing feedback on malformed ask_user payload.
                    if (++ctx.SelfHealCount > ctx.Request.MaxSelfHealingRetries)
                        return await FailTurnAsync(ctx, "SELF_HEAL_LIMIT", parseError ?? "ask_user 参数多次校验失败。").ConfigureAwait(false);

                    ctx.Messages.Add(new CoreModelMessage("assistant", response.Text, response.ToolCalls));
                    foreach (var c in response.ToolCalls)
                    {
                        var msg = c.CallId == askCall.CallId
                            ? $"错误：ask_user 参数无效：{parseError} 请修正后重新调用。"
                            : "未执行：同一步 ask_user 参数无效。";
                        ctx.Messages.Add(new CoreModelMessage("tool", msg, ToolCallId: c.CallId));
                    }
                    continue;
                }

                var interviewId = CoreDigest.ObjectSha256(
                    new InterviewIdPayload(ctx.Request.SessionId, ctx.TaskId, askCall.CallId, questions!),
                    AgentCoreJsonContext.Strict.InterviewIdPayload)[..32];

                var proposal = new CoreInterviewProposal(interviewId, ctx.Request.SessionId, ctx.TaskId, askCall.CallId, questions!);

                await AppendDurableAsync(
                    ctx,
                    kind: "interview_requested",
                    payloadJson: JsonSerializer.Serialize(new InterviewRequestedPayload(interviewId, questions!.Count), AgentCoreJsonContext.Strict.InterviewRequestedPayload),
                    ct: ct).ConfigureAwait(false);

                // Register the pause only after it is durable, so a failed append never leaves a resumable orphan.
                pendingInterviews[PendingKey(ctx.Request.Partition, ctx.Request.SessionId, interviewId)] =
                    new SuspendedInterviewState(ctx, proposal, askCall, response.Text);

                return new CoreTurnResult(
                    Status: CoreTurnStatus.WaitingForInterview,
                    TaskId: ctx.TaskId,
                    RequestId: ctx.Request.RequestId,
                    WasIdempotentReplay: false,
                    AssistantText: response.Text,
                    FinalSeq: ctx.CurrentSeq,
                    SessionWatermark: ctx.Watermark,
                    PromptAssembly: ctx.PromptAssembly,
                    PendingInterview: proposal,
                    TurnToolEvidence: [..ctx.ToolEvidence],
                    TurnObjectRefs: [..ctx.ObjectRefs]);
            }

            // Execute tool calls through Port 5 gateway.
            var executedInStep = new List<(string CallId, string Output)>();
            var needsSelfHeal = false;
            var selfHealErrorCode = string.Empty;

            for (var callIndex = 0; callIndex < response.ToolCalls.Count; callIndex++)
            {
                var call = response.ToolCalls[callIndex];
                if (ct.IsCancellationRequested)
                    return await HandleExplicitStopAsync(ctx).ConfigureAwait(false);

                var toolResult = await toolGateway.ExecuteAsync(
                    new ToolExecutionRequest(
                        Partition: ctx.Request.Partition,
                        SessionId: ctx.Request.SessionId,
                        TaskId: ctx.TaskId,
                        ToolCallId: call.CallId,
                        ToolName: call.ToolName,
                        ArgumentsJson: call.ArgumentsJson,
                        CurrentSessionWatermark: ctx.Watermark),
                    ct).ConfigureAwait(false);

                // R-2: Write tool requires structured confirmation card — pause turn immediately.
                if (toolResult.RequiresConfirmation && toolResult.ConfirmationCard is { } card)
                {
                    await AppendDurableAsync(
                        ctx,
                        kind: "confirmation_requested",
                        payloadJson: JsonSerializer.Serialize(new CardRequestedPayload(
                            card.CardId, card.ToolName, card.TargetRef, card.ExpectedVersion, card.PayloadSha256),
                            AgentCoreJsonContext.Strict.CardRequestedPayload),
                        ct: ct).ConfigureAwait(false);

                    // Register only after the request entry is durable. Calls later in this step are not executed;
                    // they are answered with a "not executed" tool result on resume so tool_calls stay paired.
                    pendingConfirmations[PendingKey(ctx.Request.Partition, ctx.Request.SessionId, card.CardId)] =
                        new SuspendedConfirmationState(
                            ctx,
                            card,
                            call,
                            response.Text,
                            response.ToolCalls,
                            [..executedInStep],
                            response.ToolCalls.Skip(callIndex + 1).ToArray());

                    return new CoreTurnResult(
                        Status: CoreTurnStatus.WaitingForConfirmation,
                        TaskId: ctx.TaskId,
                        RequestId: ctx.Request.RequestId,
                        WasIdempotentReplay: false,
                        AssistantText: response.Text,
                        FinalSeq: ctx.CurrentSeq,
                        SessionWatermark: ctx.Watermark,
                        PromptAssembly: ctx.PromptAssembly,
                        PendingConfirmation: card,
                        TurnToolEvidence: [..ctx.ToolEvidence],
                        TurnObjectRefs: [..ctx.ObjectRefs]);
                }

                // D-87: Tool validation / unknown-tool self-healing feedback.
                if (toolResult.SelfHealingEligible)
                {
                    // R-7: The raw tool output still reaches the next model request, so it raises the watermark too.
                    ctx.Watermark = SensitivityPolicy.Raise(ctx.Watermark, toolResult.EffectiveSensitivity);
                    needsSelfHeal = true;
                    selfHealErrorCode = toolResult.ErrorCode ?? "TOOL_VALIDATION_ERROR";
                    executedInStep.Add((call.CallId, toolResult.Output));
                    await AppendDurableAsync(
                        ctx,
                        kind: "tool_self_heal",
                        payloadJson: JsonSerializer.Serialize(new ToolSelfHealPayload(
                            call.CallId, call.ToolName, selfHealErrorCode, toolResult.EffectiveSensitivity.ToString()),
                            AgentCoreJsonContext.Strict.ToolSelfHealPayload),
                        raiseWatermark: ctx.Watermark,
                        ct: ct).ConfigureAwait(false);
                    continue;
                }

                // Regular read / executed tool result: propagate monotonic watermark (R-7) & collect cold review evidence.
                ctx.Watermark = SensitivityPolicy.Raise(ctx.Watermark, toolResult.EffectiveSensitivity);
                ctx.ToolEvidence.Add(new ColdReviewToolEvidence(
                    call.CallId,
                    call.ToolName,
                    toolResult.Output,
                    toolResult.EffectiveSensitivity));
                ctx.ObjectRefs.AddRange(toolResult.ObjectRefs);
                executedInStep.Add((call.CallId, toolResult.Output));

                await AppendDurableAsync(
                    ctx,
                    kind: "tool_result",
                    payloadJson: JsonSerializer.Serialize(new ToolResultPayload(
                        call.CallId, call.ToolName, toolResult.Succeeded, toolResult.ErrorCode, toolResult.EffectiveSensitivity.ToString()),
                        AgentCoreJsonContext.Strict.ToolResultPayload),
                    raiseWatermark: ctx.Watermark,
                    ct: ct).ConfigureAwait(false);
            }

            if (needsSelfHeal && ++ctx.SelfHealCount > ctx.Request.MaxSelfHealingRetries)
                return await FailTurnAsync(ctx, selfHealErrorCode, "工具调用错误超过最大自愈重试次数（D-87）。").ConfigureAwait(false);

            ctx.Messages.Add(new CoreModelMessage("assistant", response.Text, response.ToolCalls));
            foreach (var (callId, output) in executedInStep)
                ctx.Messages.Add(new CoreModelMessage("tool", output, ToolCallId: callId));
        }

        return await FailTurnAsync(ctx, "STEP_LIMIT", "单回合步数达到上限。").ConfigureAwait(false);
    }

    private async Task<CoreTurnResult> HandleExplicitStopAsync(TurnExecutionContext ctx, string? detail = null)
    {
        // S-2: Persist explicit stop terminal entry with CancellationToken.None so stop is durable.
        await AppendTerminalAsync(
            ctx,
            "turn_stopped",
            JsonSerializer.Serialize(new ReasonPayload("explicit_stop"), AgentCoreJsonContext.Strict.ReasonPayload)).ConfigureAwait(false);

        var stopped = new CoreTurnResult(
            Status: CoreTurnStatus.Stopped,
            TaskId: ctx.TaskId,
            RequestId: ctx.Request.RequestId,
            WasIdempotentReplay: false,
            AssistantText: string.Empty,
            FinalSeq: ctx.CurrentSeq,
            SessionWatermark: ctx.Watermark,
            PromptAssembly: ctx.PromptAssembly,
            TurnToolEvidence: [..ctx.ToolEvidence],
            TurnObjectRefs: [..ctx.ObjectRefs],
            ErrorCode: "STOPPED",
            ErrorMessage: "已按显式请求终止当前回合（S-2）。" + detail);

        await CommitFinalReceiptAsync(ctx, "stopped", stopped, CancellationToken.None).ConfigureAwait(false);
        return stopped;
    }

    private async Task<CoreTurnResult> FailTurnAsync(TurnExecutionContext ctx, string errorCode, string errorMessage)
    {
        await AppendTerminalAsync(
            ctx,
            "turn_failed",
            JsonSerializer.Serialize(new ErrorPayload(errorCode, errorMessage), AgentCoreJsonContext.Strict.ErrorPayload)).ConfigureAwait(false);

        var failed = new CoreTurnResult(
            Status: CoreTurnStatus.Failed,
            TaskId: ctx.TaskId,
            RequestId: ctx.Request.RequestId,
            WasIdempotentReplay: false,
            AssistantText: string.Empty,
            FinalSeq: ctx.CurrentSeq,
            SessionWatermark: ctx.Watermark,
            PromptAssembly: ctx.PromptAssembly,
            TurnToolEvidence: [..ctx.ToolEvidence],
            TurnObjectRefs: [..ctx.ObjectRefs],
            ErrorCode: errorCode,
            ErrorMessage: errorMessage);

        await CommitFinalReceiptAsync(ctx, "failed", failed, CancellationToken.None).ConfigureAwait(false);
        return failed;
    }

    /// <summary>
    /// Runs a turn body so that any exception still ends the turn with a terminal journal entry and a
    /// terminal receipt (S-2 stop on cancellation, failed otherwise) instead of leaving it "running" (R-2).
    /// </summary>
    private async Task<CoreTurnResult> GuardTurnAsync(
        TurnExecutionContext ctx,
        Func<Task<CoreTurnResult>> body,
        CancellationToken ct)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await HandleExplicitStopAsync(ctx).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var (code, message) = ex is AgentCoreException core
                ? (core.Code, core.Message)
                : ("TURN_EXCEPTION", "回合执行异常中止，已记录为失败。");
            return await FailTurnAsync(ctx, code, message).ConfigureAwait(false);
        }
    }

    private Task<CoreTurnResult> ResumeTurnAsync(
        TurnExecutionContext ctx,
        Func<Task<CoreTurnResult>> body,
        CancellationToken ct) =>
        HoldSessionAsync(ctx.Request.Partition, ctx.Request.SessionId, ctx.Lease, () => GuardTurnAsync(ctx, body, ct));

    /// <summary>
    /// Runs a body under the session occupancy (R-2) and releases it afterwards, unless the turn paused on a
    /// confirmation card or interview. Judged from the returned result, not from the pending tables, because
    /// another caller may already have claimed the pause by the time this returns.
    /// </summary>
    private async Task<CoreTurnResult> HoldSessionAsync(
        AgentPartitionKey partition,
        string sessionId,
        SessionLease lease,
        Func<Task<CoreTurnResult>> body)
    {
        var paused = false;
        try
        {
            var result = await body().ConfigureAwait(false);
            paused = result.PendingConfirmation is not null || result.PendingInterview is not null;
            return result;
        }
        finally
        {
            if (!paused)
                occupiedSessions.TryRemove(KeyValuePair.Create(SessionKey(partition, sessionId), lease));
        }
    }

    /// <summary>
    /// Records how a dispatched write ended, with the fields needed to reconcile it (R-9.3). Never cancellable.
    /// </summary>
    private Task<bool> TryRecordWriteOutcomeAsync(
        TurnExecutionContext ctx,
        ConfirmationCardProposal card,
        string outcome,
        ToolExecutionResult? result) =>
        AppendTerminalAsync(
            ctx,
            "write_outcome",
            JsonSerializer.Serialize(new WriteOutcomePayload(
                card.CardId, card.ToolName, card.TargetRef, card.IdempotencyKey,
                outcome, result?.ErrorCode, result?.EffectiveSensitivity.ToString()),
                AgentCoreJsonContext.Strict.WriteOutcomePayload),
            ctx.Watermark);

    /// <summary>
    /// Best-effort entry for a fact that must not be lost (turn end, write outcome): retries once against the
    /// latest revision after a conflict. Returns whether it was recorded; for turn ends the caller writes the
    /// terminal receipt regardless so the request never stays "running".
    /// </summary>
    private async Task<bool> AppendTerminalAsync(
        TurnExecutionContext ctx,
        string kind,
        string payloadJson,
        SensitivityLevel? raiseWatermark = null)
    {
        try
        {
            await AppendDurableAsync(ctx, kind, payloadJson, raiseWatermark, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // Fall through to one retry on the refreshed revision.
        }

        try
        {
            var latest = await storage.Sessions
                .GetSnapshotAsync(ctx.Request.Partition, ctx.Request.SessionId, 0, CancellationToken.None)
                .ConfigureAwait(false);
            if (latest is null)
                return false;
            ctx.CurrentRevision = latest.Revision;
            await AppendDurableAsync(ctx, kind, payloadJson, raiseWatermark, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // Journal unavailable: the terminal receipt still records how the turn ended.
            return false;
        }
    }

    private bool IsSessionBusy(AgentPartitionKey partition, string sessionId) =>
        occupiedSessions.ContainsKey(SessionKey(partition, sessionId));

    private async Task<SessionAppendResult> AppendDurableAsync(
        TurnExecutionContext ctx,
        string kind,
        string payloadJson,
        SensitivityLevel? raiseWatermark = null,
        CancellationToken ct = default)
    {
        var result = await storage.Sessions.AppendEntryAsync(
            ctx.Request.Partition,
            ctx.Request.SessionId,
            ctx.CurrentRevision,
            kind: kind,
            payloadJson: payloadJson,
            taskId: ctx.TaskId,
            raiseWatermark: raiseWatermark,
            ct: ct).ConfigureAwait(false);

        if (!result.Committed)
            throw new AgentCoreException(result.FailureCode ?? "STORAGE_FAILED", $"写入会话日志 {kind} 失败。");

        ctx.CurrentRevision = result.CurrentRevision;
        ctx.CurrentSeq = result.CurrentSeq;
        return result;
    }

    private Task CommitFinalReceiptAsync(
        TurnExecutionContext ctx,
        string status,
        CoreTurnResult result,
        CancellationToken ct) =>
        storage.Sessions.CommitRequestReceiptAsync(
            ctx.Request.Partition,
            ctx.Request.SessionId,
            new IdempotentRequestReceipt(
                ctx.Request.RequestId,
                ctx.RequestFingerprint,
                ctx.TaskId,
                ctx.AcceptedSeq,
                status,
                JsonSerializer.Serialize(result, AgentCoreJsonContext.Strict.CoreTurnResult)),
            ct);

    private static List<CoreModelMessage> BuildConversationMessages(IReadOnlyList<AgentSessionEntry> entries)
    {
        var messages = new List<CoreModelMessage>();
        foreach (var entry in entries)
        {
            if (entry.Kind == "turn_accepted")
            {
                using var doc = JsonDocument.Parse(entry.PayloadJson);
                if (doc.RootElement.TryGetProperty("userText", out var userProp) &&
                    userProp.ValueKind == JsonValueKind.String)
                    messages.Add(new CoreModelMessage("user", userProp.GetString()!));
            }
            else if (entry.Kind == "assistant_message")
            {
                using var doc = JsonDocument.Parse(entry.PayloadJson);
                if (doc.RootElement.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                    messages.Add(new CoreModelMessage("assistant", textProp.GetString()!));
            }
        }
        return messages;
    }

    private static bool TryParseInterviewQuestions(
        string argumentsJson,
        out IReadOnlyList<CoreInterviewQuestion>? questions,
        out string? error)
    {
        questions = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions
            {
                MaxDepth = 12,
                AllowDuplicateProperties = false
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("questions", out var qEl) ||
                qEl.ValueKind != JsonValueKind.Array)
            {
                error = "缺少 questions 数组。";
                return false;
            }

            var parsed = qEl.Deserialize(AgentCoreJsonContext.Strict.ListCoreInterviewQuestion);
            if (parsed is null || parsed.Count is < 1 or > 4 || parsed.Any(q =>
                    q is null || string.IsNullOrWhiteSpace(q.Question) || q.Options?.Any(o => o is null) == true))
            {
                error = "questions 必须包含 1 到 4 个非空问题，options 中不能有空选项。";
                return false;
            }

            questions = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string ComputeRequestFingerprint(CoreTurnRequest request) =>
        CoreDigest.ObjectSha256(
            new RequestFingerprintPayload(
                request.Partition,
                request.SessionId,
                request.RequestId,
                request.UserText,
                request.ModelAlias,
                request.SubmittedSkillCatalogRevision,
                request.SubmittedSkillCatalogDigest,
                request.SelectedSkillIds ?? []),
            AgentCoreJsonContext.Strict.RequestFingerprintPayload);

    private static string SessionKey(AgentPartitionKey partition, string sessionId) =>
        $"{partition.TenantId}\0{partition.ClientAppId}\0{partition.AccountId}\0{sessionId}";

    private static string PendingKey(AgentPartitionKey partition, string sessionId, string id) =>
        $"{SessionKey(partition, sessionId)}\0{id}";

    private static CoreTurnResult Rejected(
        string requestId,
        string errorCode,
        string? errorMessage,
        long seq = 0,
        SensitivityLevel watermark = SensitivityLevel.Public) =>
        new(
            Status: CoreTurnStatus.Rejected,
            TaskId: string.Empty,
            RequestId: requestId,
            WasIdempotentReplay: false,
            AssistantText: string.Empty,
            FinalSeq: seq,
            SessionWatermark: watermark,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage);

    // Compared by reference: only the turn that took the session may release it.
    private sealed class SessionLease(string requestId, string requestFingerprint)
    {
        public string RequestId { get; } = requestId;
        public string RequestFingerprint { get; } = requestFingerprint;
    }

    private sealed class TurnExecutionContext(
        CoreTurnRequest Request,
        string TaskId,
        string RequestFingerprint,
        SessionLease Lease,
        long AcceptedSeq,
        long CurrentRevision,
        long CurrentSeq,
        SensitivityLevel Watermark,
        PromptAssemblyResult PromptAssembly,
        List<CoreModelMessage> Messages,
        List<ColdReviewToolEvidence> ToolEvidence,
        List<VerifiableObjectRef> ObjectRefs,
        int StepCount,
        int SelfHealCount,
        long StreamSequence)
    {
        public CoreTurnRequest Request { get; } = Request;
        public string TaskId { get; } = TaskId;
        public string RequestFingerprint { get; } = RequestFingerprint;
        public SessionLease Lease { get; } = Lease;
        public long AcceptedSeq { get; } = AcceptedSeq;
        public long CurrentRevision { get; set; } = CurrentRevision;
        public long CurrentSeq { get; set; } = CurrentSeq;
        public SensitivityLevel Watermark { get; set; } = Watermark;
        public PromptAssemblyResult PromptAssembly { get; } = PromptAssembly;
        public List<CoreModelMessage> Messages { get; } = Messages;
        public List<ColdReviewToolEvidence> ToolEvidence { get; } = ToolEvidence;
        public List<VerifiableObjectRef> ObjectRefs { get; } = ObjectRefs;
        public int StepCount { get; set; } = StepCount;
        public int SelfHealCount { get; set; } = SelfHealCount;
        public long StreamSequence { get; set; } = StreamSequence;
    }

    private sealed record SuspendedConfirmationState(
        TurnExecutionContext Context,
        ConfirmationCardProposal Card,
        CoreToolCall ToolCall,
        string AssistantLeadText,
        IReadOnlyList<CoreToolCall> AssistantToolCalls,
        IReadOnlyList<(string CallId, string Output)> PriorToolOutputs,
        IReadOnlyList<CoreToolCall> SkippedToolCalls);

    private sealed record SuspendedInterviewState(
        TurnExecutionContext Context,
        CoreInterviewProposal Proposal,
        CoreToolCall AskToolCall,
        string AssistantLeadText);
}
