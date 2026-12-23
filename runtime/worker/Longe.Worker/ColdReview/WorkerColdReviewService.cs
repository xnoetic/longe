using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.ColdReview;

// F-2, D-88, D-90 Q3 Option A, R-1, R-3 §4, R-7, S-6, A-3, A-6.
// Server-side independent cold review:
// - Rejects cross-client read-only sessions (must be origin client, R-1 §4).
// - Extracts strictly ONLY the latest turn's [TurnQuestion, ConclusionUnderReview, RawToolOutputs, VerifiableObjectRefs]
//   via Longe.Agent.Core's ServerColdReviewPackageExtractor — strictly ZERO prior chat history and ZERO personal memory.
// - Enforces WorkerTaintPolicy.CanColdReview against session sensitivity watermark (R-7).

public sealed record WorkerColdReviewRequest(
    string? ReviewerModelAlias = null,
    long? TargetTurnSeq = null);

public sealed record WorkerColdReviewOutcome(
    bool Succeeded,
    int StatusCode,
    string ReviewText = "",
    string ReviewerModelAlias = "",
    SensitivityLevel EffectiveWatermark = SensitivityLevel.Public,
    ServerColdReviewPackage? Package = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed class WorkerColdReviewService(
    IWorkerStore store,
    WorkerModelPoolService modelPool,
    IColdReviewPackageExtractor coldReviewExtractor,
    WorkerActiveCallRegistry activeCalls,
    TimeProvider? timeProvider = null)
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly WorkerModelPoolService modelPool = modelPool ?? throw new ArgumentNullException(nameof(modelPool));
    private readonly IColdReviewPackageExtractor coldReviewExtractor = coldReviewExtractor ?? throw new ArgumentNullException(nameof(coldReviewExtractor));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<WorkerColdReviewOutcome> RunColdReviewAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        WorkerColdReviewRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        request ??= new WorkerColdReviewRequest();

        var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null)
            return new(false, StatusCodes.Status404NotFound, ErrorCode: "NOT_FOUND", ErrorMessage: "会话不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var access = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
            WorkerDataOp.ColdReview,
            principal.Account.Status == WorkerAccountStatus.Active,
            principal.Account.AuthGeneration,
            tenant.CrossClientSessionRead);

        if (access != WorkerDataAccessResult.Allow)
        {
            var isSameAccountCrossClient =
                string.Equals(principal.Principal.TenantId, session.TenantId, StringComparison.Ordinal) &&
                string.Equals(principal.Principal.AccountId, session.AccountId, StringComparison.Ordinal) &&
                !string.Equals(principal.Principal.ClientAppId, session.OriginClientAppId, StringComparison.Ordinal);

            if (isSameAccountCrossClient && tenant.CrossClientSessionRead)
            {
                return new(false, StatusCodes.Status403Forbidden,
                    ErrorCode: "CROSS_CLIENT_READ_ONLY",
                    ErrorMessage: "跨客户端只读会话禁止发起独立冷复核（R-1、D-90 Q2）。");
            }

            return new(false, StatusCodes.Status404NotFound, ErrorCode: "NOT_FOUND", ErrorMessage: "会话不存在。");
        }

        var aliasId = string.IsNullOrWhiteSpace(request.ReviewerModelAlias)
            ? WorkerModelRegistry.DefaultInternalAlias
            : request.ReviewerModelAlias;
        var resolvedModel = await modelPool.ResolveAliasForTenantAsync(principal.Principal.TenantId, aliasId, ct).ConfigureAwait(false);
        if (resolvedModel is null)
        {
            return new(false, StatusCodes.Status400BadRequest,
                ErrorCode: "UNKNOWN_MODEL_ALIAS",
                ErrorMessage: $"未知复核模型别名：{aliasId}。");
        }

        // Load session entries and isolate strictly ONLY the target/latest turn (ZERO prior turns, ZERO personal memory).
        var entries = await store.GetEntriesAsync(sessionId, afterSeq: 0, ct).ConfigureAwait(false);
        var userEntries = entries
            .Where(e => WorkerEntryKinds.OpensTurn(e.Kind))
            .ToArray();

        if (userEntries.Length == 0)
        {
            return new(false, StatusCodes.Status400BadRequest,
                ErrorCode: "NO_TURN_TO_REVIEW",
                ErrorMessage: "会话尚无可供冷复核的回合。");
        }

        WorkerSessionEntryRecord targetUserEntry;
        if (request.TargetTurnSeq.HasValue)
        {
            var found = userEntries.FirstOrDefault(e => e.Seq == request.TargetTurnSeq.Value);
            if (found is null)
                return new(false, StatusCodes.Status404NotFound, ErrorCode: "TURN_NOT_FOUND", ErrorMessage: "指定复核回合不存在。");
            targetUserEntry = found;
        }
        else
        {
            targetUserEntry = userEntries[^1];
        }

        var nextUserEntry = userEntries.FirstOrDefault(e => e.Seq > targetUserEntry.Seq);
        var turnEndExclusiveSeq = nextUserEntry?.Seq ?? long.MaxValue;

        var turnEntries = entries
            .Where(e => e.Seq >= targetUserEntry.Seq && e.Seq < turnEndExclusiveSeq)
            .ToArray();

        var conclusion = turnEntries
            .LastOrDefault(e => string.Equals(e.Role, "assistant", StringComparison.Ordinal) && string.Equals(e.Kind, "assistant_message", StringComparison.Ordinal))
            ?.Content ?? string.Empty;

        var toolEvidence = new List<ColdReviewToolEvidence>();
        var objectRefs = new List<VerifiableObjectRef>();

        foreach (var entry in turnEntries.Where(e => string.Equals(e.Kind, "tool_result", StringComparison.Ordinal)))
            ExtractToolEvidence(entry, toolEvidence, objectRefs);

        // R-13: the kernel's result is evidence too. It is computed from the question itself, so it is no more sensitive.
        foreach (var entry in turnEntries.Where(e => e.Kind == WorkerEntryKinds.LiupeiResult))
            toolEvidence.Add(new ColdReviewToolEvidence($"call_{entry.Seq}", "六辔内核", entry.Content, session.WatermarkLevel));

        var effectiveWatermark = session.WatermarkLevel;
        foreach (var ev in toolEvidence)
            effectiveWatermark = WorkerTaintPolicy.SessionIngest(effectiveWatermark, ev.Sensitivity);

        // R-3 §4 / R-7 / D-90 Q3: Verify reviewer model satisfies session sensitivity watermark.
        if (!WorkerTaintPolicy.CanColdReview(effectiveWatermark, resolvedModel.EffectiveMaxSensitivity))
        {
            return new(
                Succeeded: false,
                StatusCode: StatusCodes.Status403Forbidden,
                ReviewerModelAlias: resolvedModel.AliasId,
                EffectiveWatermark: effectiveWatermark,
                ErrorCode: "TAINT_BLOCKED",
                ErrorMessage: $"当前会话敏感水位为 {effectiveWatermark}，超出复核模型 {resolvedModel.AliasId} 允许上限 {resolvedModel.EffectiveMaxSensitivity}（R-7）。");
        }

        // Delegate clean package extraction to Longe.Agent.Core's ServerColdReviewPackageExtractor.
        // Strictly ZERO ExcludedChatHistory and ZERO ExcludedPersonalMemory are ever forwarded to the model.
        var extracted = coldReviewExtractor.Extract(new ColdReviewExtractionRequest(
            TurnQuestion: string.Join('\n', turnEntries.Where(e => e == targetUserEntry || e.Kind == WorkerEntryKinds.InterviewFreeText).Select(e => e.Content)),
            ConclusionUnderReview: conclusion,
            CurrentTurnToolOutputs: toolEvidence,
            CurrentTurnObjectRefs: objectRefs,
            SessionWatermark: effectiveWatermark,
            ReviewerModelMaxSensitivity: resolvedModel.EffectiveMaxSensitivity));

        if (extracted.BlockedByWatermark || extracted.ServerPackage is null)
        {
            return new(
                Succeeded: false,
                StatusCode: StatusCodes.Status403Forbidden,
                ReviewerModelAlias: resolvedModel.AliasId,
                EffectiveWatermark: effectiveWatermark,
                ErrorCode: "TAINT_BLOCKED",
                ErrorMessage: extracted.BlockReason ?? "复核模型水位不满足当前会话敏感级别（R-7）。");
        }

        var reviewTaskId = $"cr_{Guid.NewGuid():N}"[..24];

        // D-90 Q3 A / A-6: Call reviewer model with strictly isolated single-message cold review package.
        // Registered for the account before its status is re-read, so a suspend or offboard at any point stops the review (R-9).
        using var lease = activeCalls.Register(
            new ActiveCallMetadata(
                CallId: reviewTaskId,
                TenantId: session.TenantId,
                AccountId: session.AccountId,
                SessionId: sessionId,
                TaskId: reviewTaskId,
                Kind: "cold_review",
                CurrentWatermark: effectiveWatermark),
            ct);

        CoreModelResponse modelResponse;
        try
        {
            if (!await IsAccountCurrentAsync(principal, lease.Token).ConfigureAwait(false))
                return AccountInactive();

            var routed = await modelPool.CompleteWithRoutingAsync(
                new RoutedModelCallRequest(
                    TenantId: session.TenantId,
                    AccountId: session.AccountId,
                    SessionId: sessionId,
                    TaskId: reviewTaskId,
                    ModelAliasId: resolvedModel.AliasId,
                    TurnWatermark: effectiveWatermark,
                    AcceptedBoundary: new WorkerBoundaryPolicy(
                        ToolAllowed: false,
                        ProviderEnabled: true,
                        SourceEgressCap: (int)resolvedModel.EffectiveMaxSensitivity,
                        CrossClientSessionRead: tenant.CrossClientSessionRead,
                        PersonalMcpEnabled: false),
                    SystemPrompt: ServerColdReviewPackageExtractor.ColdReviewSystemPrompt,
                    Messages: [new CoreModelMessage("user", extracted.FormattedPrompt)],
                    Tools: [],
                    AcceptedSources: resolvedModel.UsableSourceTrust),
                static (_, _) => Task.CompletedTask,
                lease.Token).ConfigureAwait(false);
            modelResponse = routed.Response;

            if (!await IsAccountCurrentAsync(principal, lease.Token).ConfigureAwait(false))
                return AccountInactive();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.CancellationReason is not null)
        {
            return await IsAccountCurrentAsync(principal, ct).ConfigureAwait(false)
                ? new(false, StatusCodes.Status409Conflict, ErrorCode: lease.CancellationReason, ErrorMessage: "冷复核已中止。")
                : AccountInactive();
        }
        catch (AgentCoreException ex)
        {
            if (!await IsAccountCurrentAsync(principal, ct).ConfigureAwait(false))
                return AccountInactive();
            return new(false, StatusCodes.Status502BadGateway,
                ReviewerModelAlias: resolvedModel.AliasId,
                EffectiveWatermark: effectiveWatermark,
                ErrorCode: ex.Code,
                ErrorMessage: ex.Message);
        }

        await store.AppendEntryAsync(
            sessionId: sessionId,
            expectedRevision: null,
            role: "system",
            kind: "cold_review_completed",
            content: modelResponse.Text,
            payloadJson: JsonSerializer.Serialize(new
            {
                reviewerModelAlias = resolvedModel.AliasId,
                targetTurnSeq = targetUserEntry.Seq,
                watermark = effectiveWatermark.ToString(),
                reviewText = modelResponse.Text
            }, CoreDigest.Json),
            taskId: reviewTaskId,
            raiseWatermark: effectiveWatermark,
            ct: ct).ConfigureAwait(false);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: principal.Principal.TenantId,
            ActorKind: "account",
            ActorId: principal.Principal.AccountId,
            Action: "session.cold_review",
            TargetRef: $"session:{sessionId}#turn:{targetUserEntry.Seq}",
            Outcome: "completed",
            DetailsJson: JsonSerializer.Serialize(new
            {
                reviewerModelAlias = resolvedModel.AliasId,
                watermark = effectiveWatermark.ToString(),
                toolEvidenceCount = toolEvidence.Count,
                objectRefCount = objectRefs.Count
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return new(
            Succeeded: true,
            StatusCode: StatusCodes.Status200OK,
            ReviewText: modelResponse.Text,
            ReviewerModelAlias: resolvedModel.AliasId,
            EffectiveWatermark: effectiveWatermark,
            Package: extracted.ServerPackage);
    }

    /// <summary>R-9: Same generation and still active, read from the store rather than from the request's own snapshot.</summary>
    private async Task<bool> IsAccountCurrentAsync(AuthenticatedDataPrincipal principal, CancellationToken ct)
    {
        var account = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        return account is { Status: WorkerAccountStatus.Active } && account.AuthGeneration == principal.Principal.AuthGeneration;
    }

    private static WorkerColdReviewOutcome AccountInactive() =>
        new(false, StatusCodes.Status403Forbidden, ErrorCode: "ACCOUNT_INACTIVE", ErrorMessage: "账号已停用或离职，冷复核已中止（R-9）。");

    private static void ExtractToolEvidence(
        WorkerSessionEntryRecord entry,
        List<ColdReviewToolEvidence> evidence,
        List<VerifiableObjectRef> objectRefs)
    {
        var toolCallId = $"call_{entry.Seq}";
        var toolName = "tool";
        var sensitivity = SensitivityLevel.Internal;
        var rawOutput = entry.Content;

        var metaSource = !string.IsNullOrWhiteSpace(entry.MetadataJson) ? entry.MetadataJson : entry.PayloadJson;
        if (!string.IsNullOrWhiteSpace(metaSource))
        {
            try
            {
                using var doc = JsonDocument.Parse(metaSource);
                var root = doc.RootElement;
                if (root.TryGetProperty("toolCallId", out var cid) && cid.ValueKind == JsonValueKind.String)
                    toolCallId = cid.GetString()!;
                if (root.TryGetProperty("toolName", out var tn) && tn.ValueKind == JsonValueKind.String)
                    toolName = tn.GetString()!;
                if (root.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.String)
                    rawOutput = outEl.GetString()!;
                if (root.TryGetProperty("sensitivity", out var sensEl) && sensEl.ValueKind == JsonValueKind.String &&
                    Enum.TryParse<SensitivityLevel>(sensEl.GetString(), ignoreCase: true, out var parsedSens))
                    sensitivity = parsedSens;
                if (root.TryGetProperty("objectRefs", out var refsEl) && refsEl.ValueKind == JsonValueKind.Array)
                {
                    var deserialized = refsEl.Deserialize<VerifiableObjectRef[]>(CoreDigest.Json);
                    if (deserialized is not null)
                        objectRefs.AddRange(deserialized);
                }
            }
            catch (JsonException)
            {
                // Preserve raw output even if metadata cannot be parsed.
            }
        }

        evidence.Add(new ColdReviewToolEvidence(toolCallId, toolName, rawOutput, sensitivity));
    }
}
