using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Byok;
using Longe.Worker.ControlPlane;
using Longe.Worker.Mcp;
using Longe.Worker.Memory;
using Longe.Worker.Policy;
using Longe.Worker.Storage;

namespace Longe.Worker.Sessions;

// F-1, F-2, F-3, F-4, D-88, D-90 Q1–Q4, R-1..R-10, S-1..S-11, A-1..A-12, A-13a, A-14.
// Multi-account isolated session runtime integrating:
// - Per-session locking & decoupled background turn execution (S-1, S-2)
// - Programmatic `save_memory` provenance verification & bounded sensitivity-filtered injection (F-2)
// - Layered System Prompt & Profile revision text-freeze with immediate boundary tightening (F-3, R-4, R-5)
// - Unified Skills catalog revision validation & non-granting Layer 2 injection (F-3, R-4, R-6)
// - Per-actual-source model pool routing, failover re-check & instant cancellation (F-3, R-7, R-8)
// - Enterprise Controlled MCP Gateway, Confirmation Cards, watermark propagation & compaction (F-4, R-2, R-7, R-8, R-9).

public sealed record CreateSessionRequest(
    string? Title = null,
    string? ProfileId = null,
    bool Incognito = false,
    SensitivityLevel InitialWatermark = SensitivityLevel.Public);

public sealed record SaveDraftRequest(
    string Text,
    long? ExpectedDraftVersion = null,
    IReadOnlyList<string>? AttachmentIds = null);

public sealed record SubmitTurnRequest(
    string RequestId,
    string UserText,
    long? ExpectedSeq = null,
    string? ModelAlias = null,
    int MaxSteps = 12,
    long? SkillCatalogRevision = null,
    string? SkillCatalogDigest = null,
    IReadOnlyList<string>? SelectedSkillIds = null)
{
    /// <summary>
    /// R-5: Fields outside the contract. Kept only so a client that still sends the layer 1 prompt or white-label
    /// variables is refused instead of silently ignored; both belong to the administrator's published Profile.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownFields { get; init; }

    internal bool TriesToOverrideProfile =>
        UnknownFields is not null && UnknownFields.Keys.Any(k =>
            k.Equals("layer1BusinessPrompt", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("whiteLabelVariables", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// R-4 §2: The capability range frozen when a turn is accepted. Every tool call and model send uses this range intersected
/// with the live one, so loosening (a tool added, a source trusted more) only reaches later turns.
/// </summary>
internal sealed record AcceptedTurnScope(
    WorkerInFlightTurn Turn,
    WorkerAgentProfileRecord Profile,
    IReadOnlySet<string> EnabledEnterpriseTools,
    IReadOnlyDictionary<string, EgressTrustLevel> ModelSources)
{
    public bool AllowsTool(string toolName, bool isEnterpriseTool) =>
        Profile.AllowsTool(toolName) && (!isEnterpriseTool || EnabledEnterpriseTools.Contains(toolName));
}

public sealed record ForkSessionRequest(
    long? ThroughSeq = null,
    string? Title = null);

public sealed record CompactSessionRequest(
    string? SummaryText = null);

public sealed record UploadAttachmentRequest(
    string FileName,
    string ContentType,
    string ContentBase64,
    SensitivityLevel SensitivityLevel = SensitivityLevel.Internal);

public sealed record SubmitDecisionRequest(
    bool Approved,
    string PayloadSha256,
    string? ExpectedVersion = null,
    string? Reason = null);

public sealed record SubmitInterviewAnswerRequest(
    IReadOnlyList<string> SelectedOptions,
    string? FreeText = null,
    bool ContinueTurn = true,
    string? ModelAlias = null);

public sealed record SessionSummaryView(
    string SessionId,
    string TenantId,
    string OriginClientAppId,
    string AccountId,
    string ProfileId,
    string Title,
    SensitivityLevel WatermarkLevel,
    bool Incognito,
    long Revision,
    bool Archived,
    bool ReadOnlyCrossClient,
    long DraftVersion,
    string DraftText,
    string? ParentSessionId,
    long? ForkedThroughSeq,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record SessionDetailView(
    SessionSummaryView Session,
    long HeadSeq,
    long HeadEventSeq,
    string EventEpoch,
    bool TurnRunning,
    IReadOnlyList<WorkerSessionEntryRecord> Entries,
    IReadOnlyList<AttachmentMetaView> Attachments);

public sealed record AttachmentMetaView(
    string AttachmentId,
    string SessionId,
    string FileName,
    string ContentType,
    long ByteLength,
    string Sha256,
    SensitivityLevel SensitivityLevel,
    bool Erased,
    DateTimeOffset CreatedAtUtc);

public sealed record SubmitTurnResponse(
    string TaskId,
    string RequestId,
    long AcceptedSeq,
    string Status,
    bool WasIdempotentReplay,
    int SkippedHighSensitivityMemoryCount,
    SensitivityLevel SessionWatermark,
    string? ResultJson = null,
    long ProfileRevision = 0,
    string? ProfileDigest = null,
    long SkillCatalogRevision = 0);

public sealed record ServiceOutcome<T>(
    bool Succeeded,
    int StatusCode,
    T? Value = default,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    public static ServiceOutcome<T> Ok(T value, int statusCode = StatusCodes.Status200OK) =>
        new(true, statusCode, value);

    public static ServiceOutcome<T> Fail(int statusCode, string errorCode, string errorMessage) =>
        new(false, statusCode, default, errorCode, errorMessage);
}

public sealed record EventStreamAttachOutcome(
    bool Succeeded,
    int StatusCode,
    SessionDetailView? Snapshot = null,
    WorkerEventSubscription? Subscription = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed class WorkerSessionService(
    IWorkerStore store,
    WorkerEventBus eventBus,
    WorkerMemoryService memoryService,
    IPromptAssemblerPort promptAssembler,
    IToolGatewayPort toolGateway,
    ITokenExchangeClient tokenExchangeClient,
    WorkerProfileService profileService,
    WorkerSkillCatalogService skillCatalog,
    WorkerModelPoolService modelPool,
    EnterpriseMcpGateway mcpGateway,
    WorkerConfirmationCardService confirmationCards,
    WorkerActiveCallRegistry activeCalls,
    WorkerByokService byokService,
    PersonalMcpGateway personalMcpGateway,
    ILogger<WorkerSessionService> logger,
    TimeProvider? timeProvider = null)
{
    public const string SaveMemoryToolName = "save_memory";
    public const string AskUserToolName = "ask_user";
    public const string PersonalMcpToolPrefix = "personal_mcp:";

    private static readonly ToolDescriptor SaveMemoryToolDescriptor = new(
        Name: SaveMemoryToolName,
        Description: "保存用户本人亲口说明的长期偏好或背景。必须提供当前会话已落盘的 role=\"user\" 消息序号 sourceSeq，且 content 必须逐字取自该条用户原文。",
        IsWriteOrSideEffect: false,
        DefaultSensitivity: SensitivityLevel.Public,
        WriteContract: null,
        IsExternalPersonalMcp: false,
        ParametersSchemaJson: """{"type":"object","required":["sourceSeq","content"],"properties":{"sourceSeq":{"type":"integer"},"content":{"type":"string"}}}""");

    private static readonly ToolDescriptor AskUserToolDescriptor = new(
        Name: AskUserToolName,
        Description: "向用户发起结构化选择题访谈（ask_user），暂停当前回合等待用户选择后再继续。",
        IsWriteOrSideEffect: false,
        DefaultSensitivity: SensitivityLevel.Public,
        WriteContract: null,
        IsExternalPersonalMcp: false,
        ParametersSchemaJson: """{"type":"object","required":["question","options"],"properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}},"multiSelect":{"type":"boolean"}}}""");

    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly WorkerEventBus eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    private readonly WorkerMemoryService memoryService = memoryService ?? throw new ArgumentNullException(nameof(memoryService));
    private readonly IPromptAssemblerPort promptAssembler = promptAssembler ?? throw new ArgumentNullException(nameof(promptAssembler));
    private readonly IToolGatewayPort toolGateway = toolGateway ?? throw new ArgumentNullException(nameof(toolGateway));
    private readonly ITokenExchangeClient tokenExchangeClient = tokenExchangeClient ?? throw new ArgumentNullException(nameof(tokenExchangeClient));
    private readonly WorkerProfileService profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
    private readonly WorkerSkillCatalogService skillCatalog = skillCatalog ?? throw new ArgumentNullException(nameof(skillCatalog));
    private readonly WorkerModelPoolService modelPool = modelPool ?? throw new ArgumentNullException(nameof(modelPool));
    private readonly EnterpriseMcpGateway mcpGateway = mcpGateway ?? throw new ArgumentNullException(nameof(mcpGateway));
    private readonly WorkerConfirmationCardService confirmationCards = confirmationCards ?? throw new ArgumentNullException(nameof(confirmationCards));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly WorkerByokService byokService = byokService ?? throw new ArgumentNullException(nameof(byokService));
    private readonly PersonalMcpGateway personalMcpGateway = personalMcpGateway ?? throw new ArgumentNullException(nameof(personalMcpGateway));
    private readonly ILogger<WorkerSessionService> logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    // Per-session locks ensure concurrent accounts/sessions NEVER block each other (S-1, A-1).
    private readonly ConcurrentDictionary<string, SemaphoreSlim> sessionLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveTurnHandle> activeTurns = new(StringComparer.Ordinal);

    public async Task<ServiceOutcome<SessionSummaryView>> CreateSessionAsync(
        AuthenticatedDataPrincipal principal,
        CreateSessionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        request ??= new CreateSessionRequest();

        // R-4: Only a published Profile (or the implicit default) can back a session.
        var profile = await profileService.FindEffectiveProfileAsync(principal.Principal.TenantId, request.ProfileId, ct).ConfigureAwait(false);
        if (profile is null)
            return ServiceOutcome<SessionSummaryView>.Fail(StatusCodes.Status404NotFound, "PROFILE_NOT_FOUND", "配置不存在。");

        var now = clock.GetUtcNow();
        var session = new WorkerSessionRecord(
            SessionId: $"ses_{Guid.NewGuid():N}",
            TenantId: principal.Principal.TenantId,
            OriginClientAppId: principal.Principal.ClientAppId,
            AccountId: principal.Principal.AccountId,
            ProfileId: profile.ProfileId,
            Title: (request.Title ?? string.Empty).Trim(),
            WatermarkLevel: request.InitialWatermark,
            Incognito: request.Incognito,
            Revision: 1,
            Archived: false,
            DraftText: string.Empty,
            DraftVersion: 0,
            DraftAttachmentIds: [],
            ParentSessionId: null,
            ForkedThroughSeq: null,
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        await store.CreateSessionAsync(session, ct).ConfigureAwait(false);
        return ServiceOutcome<SessionSummaryView>.Ok(ToSummary(session, readOnlyCrossClient: false), StatusCodes.Status201Created);
    }

    public async Task<ServiceOutcome<IReadOnlyList<SessionSummaryView>>> ListSessionsAsync(
        AuthenticatedDataPrincipal principal,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        var accountActive = liveAccount is not null && liveAccount.Status == WorkerAccountStatus.Active;
        var currentGen = liveAccount?.AuthGeneration ?? -1;

        var candidates = await store.ListSessionsForAccountAsync(
            principal.Principal.TenantId,
            principal.Principal.AccountId,
            originClientAppId: tenant.CrossClientSessionRead ? null : principal.Principal.ClientAppId,
            ct).ConfigureAwait(false);

        var visible = new List<SessionSummaryView>(candidates.Count);
        foreach (var session in candidates)
        {
            var decision = WorkerIsolationPolicy.CheckDataAccess(
                principal.Principal,
                new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
                WorkerDataOp.SessionList,
                accountActive,
                currentGen,
                tenant.CrossClientSessionRead);

            if (decision == WorkerDataAccessResult.Allow)
                visible.Add(ToSummary(session, readOnlyCrossClient: false));
            else if (decision == WorkerDataAccessResult.AllowReadOnlyCrossClient)
                visible.Add(ToSummary(session, readOnlyCrossClient: true));
        }

        return ServiceOutcome<IReadOnlyList<SessionSummaryView>>.Ok(visible);
    }

    public async Task<ServiceOutcome<IReadOnlyList<SessionSummaryView>>> SearchSessionsAsync(
        AuthenticatedDataPrincipal principal,
        string query,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        var accountActive = liveAccount is not null && liveAccount.Status == WorkerAccountStatus.Active;
        var currentGen = liveAccount?.AuthGeneration ?? -1;

        var candidates = await store.SearchSessionsForAccountAsync(
            principal.Principal.TenantId,
            principal.Principal.AccountId,
            query,
            originClientAppId: tenant.CrossClientSessionRead ? null : principal.Principal.ClientAppId,
            ct).ConfigureAwait(false);

        var visible = new List<SessionSummaryView>(candidates.Count);
        foreach (var session in candidates)
        {
            var decision = WorkerIsolationPolicy.CheckDataAccess(
                principal.Principal,
                new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
                WorkerDataOp.SessionSearch,
                accountActive,
                currentGen,
                tenant.CrossClientSessionRead);

            if (decision == WorkerDataAccessResult.Allow)
                visible.Add(ToSummary(session, readOnlyCrossClient: false));
            else if (decision == WorkerDataAccessResult.AllowReadOnlyCrossClient)
                visible.Add(ToSummary(session, readOnlyCrossClient: true));
        }

        return ServiceOutcome<IReadOnlyList<SessionSummaryView>>.Ok(visible);
    }

    public async Task<ServiceOutcome<SessionDetailView>> GetSessionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionRead, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<SessionDetailView>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var detail = await BuildDetailAsync(gate.Session!, gate.ReadOnlyCrossClient, ct).ConfigureAwait(false);
        return ServiceOutcome<SessionDetailView>.Ok(detail);
    }

    public async Task<ServiceOutcome<SessionDetailView>> ExportSessionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionExport, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<SessionDetailView>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var detail = await BuildDetailAsync(gate.Session!, gate.ReadOnlyCrossClient, ct).ConfigureAwait(false);
        return ServiceOutcome<SessionDetailView>.Ok(detail);
    }

    public async Task<ServiceOutcome<SessionSummaryView>> SaveDraftAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        SaveDraftRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.DraftWrite, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<SessionSummaryView>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var sem = GetSessionLock(sessionId);
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var updated = await store.SaveDraftAsync(
                sessionId,
                request.ExpectedDraftVersion,
                request.Text,
                request.AttachmentIds,
                ct).ConfigureAwait(false);
            return ServiceOutcome<SessionSummaryView>.Ok(ToSummary(updated, readOnlyCrossClient: false));
        }
        catch (AgentCoreException ex) when (ex.Code is "STALE_DRAFT_VERSION" or "READ_ONLY")
        {
            return ServiceOutcome<SessionSummaryView>.Fail(StatusCodes.Status409Conflict, ex.Code, ex.Message);
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<ServiceOutcome<SessionSummaryView>> ForkSessionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        ForkSessionRequest request,
        CancellationToken ct = default)
    {
        request ??= new ForkSessionRequest();
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionFork, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<SessionSummaryView>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var sem = GetSessionLock(sessionId);
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var targetId = $"ses_{Guid.NewGuid():N}";
            var forked = await store.ForkSessionAsync(sessionId, targetId, request.Title, request.ThroughSeq, ct).ConfigureAwait(false);
            return ServiceOutcome<SessionSummaryView>.Ok(ToSummary(forked, readOnlyCrossClient: false), StatusCodes.Status201Created);
        }
        catch (AgentCoreException ex)
        {
            return ServiceOutcome<SessionSummaryView>.Fail(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>
    /// R-7 §3, A-11: Compacts session history into a summary entry while preserving session sensitivity
    /// watermark via <see cref="WorkerTaintPolicy.CompactSummaryLevel"/> (watermark NEVER drops!).
    /// </summary>
    public async Task<ServiceOutcome<SessionSummaryView>> CompactSessionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CompactSessionRequest request,
        CancellationToken ct = default)
    {
        request ??= new CompactSessionRequest();
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionWrite, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<SessionSummaryView>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var sem = GetSessionLock(sessionId);
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null)
                return ServiceOutcome<SessionSummaryView>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "会话不存在。");
            if (session.Archived)
                return ServiceOutcome<SessionSummaryView>.Fail(StatusCodes.Status409Conflict, "SESSION_ARCHIVED", "已归档会话禁止压缩。");

            var entries = await store.GetEntriesAsync(sessionId, 0, ct).ConfigureAwait(false);
            var preservedWatermark = WorkerTaintPolicy.CompactSummaryLevel(session.WatermarkLevel);
            var summary = !string.IsNullOrWhiteSpace(request.SummaryText)
                ? request.SummaryText.Trim()
                : $"[compaction_summary entries={entries.Count} watermark={preservedWatermark}]";

            var payloadJson = JsonSerializer.Serialize(new
            {
                compactedEntryCount = entries.Count,
                summary,
                watermark = preservedWatermark.ToString()
            }, CoreDigest.Json);

            await store.AppendEntryAsync(
                sessionId: sessionId,
                expectedRevision: null,
                role: "system",
                kind: "compaction_summary",
                content: summary,
                payloadJson: payloadJson,
                raiseWatermark: preservedWatermark,
                ct: ct).ConfigureAwait(false);

            var updated = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false) ?? session;
            return ServiceOutcome<SessionSummaryView>.Ok(ToSummary(updated, readOnlyCrossClient: false));
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<ServiceOutcome<SessionSummaryView>> ArchiveSessionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionWrite, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<SessionSummaryView>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        // R-2: archive serializes with turn submission under the session lock and refuses while a turn runs,
        // so a turn accepted just before archive cannot keep writing into an archived session.
        var sem = GetSessionLock(sessionId);
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (activeTurns.ContainsKey(sessionId))
                return ServiceOutcome<SessionSummaryView>.Fail(StatusCodes.Status409Conflict, "TURN_IN_PROGRESS", "当前会话有运行中的回合，请先停止或等待结束后再归档。");

            var archived = await store.ArchiveSessionAsync(sessionId, ct).ConfigureAwait(false);
            return ServiceOutcome<SessionSummaryView>.Ok(ToSummary(archived, readOnlyCrossClient: false));
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<ServiceOutcome<IReadOnlyList<WorkerDecisionRecord>>> ListSessionDecisionsAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionRead, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<IReadOnlyList<WorkerDecisionRecord>>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var decisions = await store.ListDecisionsForSessionAsync(sessionId, ct).ConfigureAwait(false);
        return ServiceOutcome<IReadOnlyList<WorkerDecisionRecord>>.Ok(decisions);
    }

    public async Task<ServiceOutcome<AttachmentMetaView>> UploadAttachmentAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        UploadAttachmentRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.AttachmentMutate, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<AttachmentMetaView>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        if (string.IsNullOrWhiteSpace(request.FileName))
            return ServiceOutcome<AttachmentMetaView>.Fail(StatusCodes.Status400BadRequest, "BAD_ATTACHMENT", "附件文件名不能为空。");

        byte[] bytes;
        try
        {
            bytes = string.IsNullOrEmpty(request.ContentBase64) ? [] : Convert.FromBase64String(request.ContentBase64);
        }
        catch (FormatException)
        {
            return ServiceOutcome<AttachmentMetaView>.Fail(StatusCodes.Status400BadRequest, "BAD_ATTACHMENT", "附件内容必须是合法的 Base64 编码。");
        }

        var session = gate.Session!;
        var att = new WorkerAttachmentRecord(
            AttachmentId: $"att_{Guid.NewGuid():N}",
            SessionId: sessionId,
            TenantId: session.TenantId,
            OriginClientAppId: session.OriginClientAppId,
            AccountId: session.AccountId,
            FileName: request.FileName.Trim(),
            ContentType: string.IsNullOrWhiteSpace(request.ContentType) ? "application/octet-stream" : request.ContentType.Trim(),
            ContentBytes: bytes,
            Sha256: CoreDigest.Sha256Hex(bytes),
            SensitivityLevel: request.SensitivityLevel,
            Erased: false,
            CreatedAtUtc: clock.GetUtcNow());

        await store.PutAttachmentAsync(att, ct).ConfigureAwait(false);
        return ServiceOutcome<AttachmentMetaView>.Ok(ToAttachmentMeta(att), StatusCodes.Status201Created);
    }

    public async Task<ServiceOutcome<WorkerAttachmentRecord>> GetAttachmentAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        string attachmentId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionRead, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<WorkerAttachmentRecord>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var att = await store.GetAttachmentByIdAsync(attachmentId, ct).ConfigureAwait(false);
        if (att is null || !string.Equals(att.SessionId, sessionId, StringComparison.Ordinal))
            return ServiceOutcome<WorkerAttachmentRecord>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "附件不存在。");
        if (att.Erased)
            return ServiceOutcome<WorkerAttachmentRecord>.Fail(StatusCodes.Status410Gone, "ATTACHMENT_ERASED", "附件已被擦除。");

        return ServiceOutcome<WorkerAttachmentRecord>.Ok(att);
    }

    public async Task<ServiceOutcome<bool>> EraseAttachmentAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        string attachmentId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.AttachmentMutate, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<bool>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var att = await store.GetAttachmentByIdAsync(attachmentId, ct).ConfigureAwait(false);
        if (att is null || !string.Equals(att.SessionId, sessionId, StringComparison.Ordinal))
            return ServiceOutcome<bool>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "附件不存在。");

        var erased = await store.EraseAttachmentAsync(attachmentId, ct).ConfigureAwait(false);
        return ServiceOutcome<bool>.Ok(erased);
    }

    /// <summary>
    /// Submits a confirmation card decision delegating to <see cref="WorkerConfirmationCardService"/>
    /// (R-1, R-2, R-7, R-8, R-9, A-3, A-11, A-12, A-13a).
    /// </summary>
    public Task<ServiceOutcome<ConfirmationDecisionOutcomeView>> SubmitDecisionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        string decisionId,
        SubmitDecisionRequest request,
        CancellationToken ct = default) =>
        confirmationCards.SubmitDecisionAsync(principal, sessionId, decisionId, request, ct);

    /// <summary>
    /// F-5, S-14, A-18: Records structured `ask_user` choice interview answer and optionally continues the turn.
    /// Blocked on cross-client read-only sessions (R-1 §4).
    /// </summary>
    public async Task<ServiceOutcome<object>> SubmitInterviewAnswerAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        string interviewId,
        SubmitInterviewAnswerRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionWrite, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<object>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var selected = (request.SelectedOptions ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray();
        var freeText = (request.FreeText ?? string.Empty).Trim();
        if (selected.Length == 0 && freeText.Length == 0)
            return ServiceOutcome<object>.Fail(StatusCodes.Status400BadRequest, "EMPTY_INTERVIEW_ANSWER", "请至少选择一项或填写补充内容。");

        var summaryText = selected.Length > 0
            ? (freeText.Length > 0 ? $"{string.Join("、", selected)}（补充：{freeText}）" : string.Join("、", selected))
            : freeText;

        var answerJson = JsonSerializer.Serialize(new
        {
            interviewId,
            selectedOptions = selected,
            freeText,
            summaryText
        }, CoreDigest.Json);

        await store.AppendEntryAsync(
            sessionId: sessionId,
            expectedRevision: null,
            role: "system",
            kind: "interview_answered",
            content: summaryText,
            payloadJson: answerJson,
            ct: ct).ConfigureAwait(false);

        eventBus.Publish(sessionId, "interview.answered", answerJson);

        SubmitTurnResponse? continuedTurn = null;
        if (request.ContinueTurn)
        {
            var turnOutcome = await SubmitTurnAsync(
                principal,
                sessionId,
                new SubmitTurnRequest(
                    RequestId: $"iv_{interviewId}_{Guid.NewGuid():N}"[..28],
                    UserText: $"[访谈回答:{interviewId}] {summaryText}",
                    ModelAlias: request.ModelAlias),
                ct).ConfigureAwait(false);

            if (!turnOutcome.Succeeded)
                return ServiceOutcome<object>.Fail(turnOutcome.StatusCode, turnOutcome.ErrorCode!, turnOutcome.ErrorMessage!);
            continuedTurn = turnOutcome.Value;
        }

        return ServiceOutcome<object>.Ok(new
        {
            interviewId,
            selectedOptions = selected,
            freeText,
            summaryText,
            continuedTurn
        });
    }

    /// <summary>
    /// Accepts and launches a decoupled background turn (S-1..S-11, R-1..R-9, A-1..A-13a).
    /// </summary>
    public async Task<ServiceOutcome<SubmitTurnResponse>> SubmitTurnAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        SubmitTurnRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionWrite, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<SubmitTurnResponse>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        if (string.IsNullOrWhiteSpace(request.UserText))
            return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status400BadRequest, "EMPTY_USER_TEXT", "消息内容不能为空。");

        if (request.TriesToOverrideProfile)
        {
            return ServiceOutcome<SubmitTurnResponse>.Fail(
                StatusCodes.Status400BadRequest,
                "PROFILE_OVERRIDE_FORBIDDEN",
                "第 1 层提示词与白标变量只能由管理员在配置中发布，提交回合时不可携带（R-5）。");
        }

        var requestId = string.IsNullOrWhiteSpace(request.RequestId) ? $"req_{Guid.NewGuid():N}" : request.RequestId.Trim();
        var modelAliasId = string.IsNullOrWhiteSpace(request.ModelAlias) ? WorkerModelRegistry.DefaultInternalAlias : request.ModelAlias.Trim();
        var isByokAlias = WorkerByokService.IsByokAlias(modelAliasId);
        ResolvedModelAlias? resolvedModel;
        if (isByokAlias)
        {
            var byokPolicy = await byokService.GetPolicyAsync(principal.Principal.TenantId, ct).ConfigureAwait(false);
            if (!byokPolicy.Enabled)
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status403Forbidden, "BYOK_DISABLED", "管理员未开启员工个人 BYOK 开关（R-12）。");

            resolvedModel = await byokService.ResolveByokAliasForAccountAsync(principal, modelAliasId, ct).ConfigureAwait(false);
            if (resolvedModel is null)
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status404NotFound, "BYOK_NOT_FOUND", $"个人 BYOK 模型 {modelAliasId} 不存在或无权使用。");
        }
        else
        {
            resolvedModel = await modelPool.ResolveAliasForTenantAsync(principal.Principal.TenantId, modelAliasId, ct).ConfigureAwait(false);
            if (resolvedModel is null)
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status400BadRequest, "UNKNOWN_MODEL_ALIAS", $"未知逻辑模型别名：{modelAliasId}。");
        }

        var fingerprint = CoreDigest.ObjectSha256(new
        {
            principal.Principal.TenantId,
            principal.Principal.ClientAppId,
            principal.Principal.AccountId,
            sessionId,
            requestId,
            userText = request.UserText,
            modelAlias = resolvedModel.AliasId,
            selectedSkillIds = request.SelectedSkillIds ?? []
        });

        var sem = GetSessionLock(sessionId);
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null)
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "会话不存在。");
            if (session.Archived)
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status409Conflict, "SESSION_ARCHIVED", "已归档会话禁止提交新回合。");

            // R-2 §1 / A-2: RequestId idempotency check BEFORE starting new work.
            var existingReceipt = await store.LookupRequestReceiptAsync(sessionId, requestId, ct).ConfigureAwait(false);
            if (existingReceipt is not null)
            {
                if (!string.Equals(existingReceipt.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return ServiceOutcome<SubmitTurnResponse>.Fail(
                        StatusCodes.Status409Conflict,
                        "REQUEST_CONFLICT",
                        "同一 requestId 携带了不同的请求内容指纹（R-2）。");
                }

                return ServiceOutcome<SubmitTurnResponse>.Ok(
                    new SubmitTurnResponse(
                        TaskId: existingReceipt.TaskId,
                        RequestId: existingReceipt.RequestId,
                        AcceptedSeq: existingReceipt.AcceptedSeq,
                        Status: existingReceipt.Status,
                        WasIdempotentReplay: true,
                        SkippedHighSensitivityMemoryCount: 0,
                        SessionWatermark: session.WatermarkLevel,
                        ResultJson: existingReceipt.ResultJson),
                    StatusCodes.Status200OK);
            }

            if (activeTurns.ContainsKey(sessionId))
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status409Conflict, "TURN_IN_PROGRESS", "当前会话已有运行中的回合。");

            var existingEntries = await store.GetEntriesAsync(sessionId, afterSeq: 0, ct).ConfigureAwait(false);
            var currentSeq = existingEntries.Count == 0 ? 0 : existingEntries[^1].Seq;
            if (request.ExpectedSeq.HasValue && request.ExpectedSeq.Value != currentSeq)
            {
                return ServiceOutcome<SubmitTurnResponse>.Fail(
                    StatusCodes.Status409Conflict,
                    "STALE_SEQ",
                    $"期望序号 {request.ExpectedSeq.Value} 与当前会话序号 {currentSeq} 不一致（R-2）。");
            }

            // F-3 / R-4 / R-5 / A-7: Load effective Agent Profile & freeze its text revision for this turn!
            var profile = await profileService.FindEffectiveProfileAsync(session.TenantId, session.ProfileId, ct).ConfigureAwait(false);
            if (profile is null)
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status404NotFound, "PROFILE_NOT_FOUND", "会话绑定的配置不存在。");
            if (!isByokAlias &&
                profile.CurrentRevision > 0 &&
                profile.AllowedModelAliases.Count > 0 &&
                !profile.AllowedModelAliases.Contains(resolvedModel.AliasId, StringComparer.Ordinal))
            {
                return ServiceOutcome<SubmitTurnResponse>.Fail(
                    StatusCodes.Status403Forbidden,
                    "MODEL_ALIAS_NOT_ALLOWED_BY_PROFILE",
                    $"Profile {profile.ProfileId} 不允许使用模型别名 {resolvedModel.AliasId}。");
            }

            // F-3 / R-4 §3 / R-6 / A-8: Validate SkillCatalogRevision & digest BEFORE modifying session or draft!
            var skillAdmission = await skillCatalog.ValidateTurnSkillSelectionAsync(
                profile,
                request.SkillCatalogRevision,
                request.SkillCatalogDigest,
                request.SelectedSkillIds,
                ct).ConfigureAwait(false);

            if (!skillAdmission.Accepted)
            {
                return ServiceOutcome<SubmitTurnResponse>.Fail(
                    skillAdmission.StatusCode,
                    skillAdmission.ErrorCode ?? "STALE_SKILL_CATALOG",
                    skillAdmission.ErrorMessage ?? "技能目录已失效，已原样保留草稿（R-4）。");
            }

            // F-2 / R-3 / R-7 / A-5 / A-6: Select bounded, sensitivity-filtered personal memories strictly for (T, C, A).
            var memorySelection = await memoryService.SelectForInjectionAsync(
                principal,
                session.Incognito,
                resolvedModel.EffectiveMaxSensitivity,
                resolvedModel.EffectiveMaxInputBytes,
                ct).ConfigureAwait(false);

            var attachments = await store.ListAttachmentsAsync(sessionId, ct).ConfigureAwait(false);
            var maxAttachmentLevel = SensitivityLevel.Public;
            foreach (var att in attachments.Where(a => !a.Erased))
                maxAttachmentLevel = WorkerTaintPolicy.SessionIngest(maxAttachmentLevel, att.SensitivityLevel);

            var startWatermark = WorkerTaintPolicy.TurnStartLevel(
                session.WatermarkLevel,
                memorySelection.MaxInjectedLevel,
                maxAttachmentLevel);

            // R-7 §4 / A-10 / A-11 / A-17: Verify at least one concrete enabled source of this alias satisfies startWatermark!
            if (!WorkerModelPoolService.HasAnyEligibleSourceForWatermark(resolvedModel, startWatermark))
            {
                var errCode = isByokAlias ? "EGRESS_WATERMARK_BLOCKED" : "TAINT_BLOCKED";
                return ServiceOutcome<SubmitTurnResponse>.Fail(
                    StatusCodes.Status403Forbidden,
                    errCode,
                    $"当前会话敏感水位为 {startWatermark}，超出所选模型别名 {resolvedModel.AliasId} 允许上限 {resolvedModel.EffectiveMaxSensitivity}（R-7）。");
            }

            // Port 4 (R-3, R-5, R-6, R-7): Assemble 4-layer system prompt (frozen for this in-flight turn!).
            PromptAssemblyResult assembledPrompt;
            try
            {
                assembledPrompt = promptAssembler.Assemble(new PromptAssemblyInput(
                    Layer0SafetyBase: promptAssembler.ImmutableLayer0SafetyBase,
                    Layer1BusinessPrompt: profile.Layer1Prompt,
                    WhiteLabelVariables: profile.WhiteLabelVariables,
                    ActiveSkills: skillAdmission.AllActiveSkills,
                    PersonalMemoryItems: memorySelection.IncludedMemories,
                    EffectiveMaxInputBytes: resolvedModel.EffectiveMaxInputBytes,
                    TargetModelMaxSensitivity: resolvedModel.EffectiveMaxSensitivity));
            }
            catch (AgentCoreException ex)
            {
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
            }

            var tenant = await store.EnsureTenantAsync(session.TenantId, false, ct).ConfigureAwait(false);
            var enterpriseToolsAtAcceptance = await mcpGateway.ListToolsAsync(session.TenantId, ct).ConfigureAwait(false);
            var acceptedSources = resolvedModel.UsableSourceTrust;
            var acceptedScope = new AcceptedTurnScope(
                new WorkerInFlightTurn(profile.CurrentRevision, new WorkerBoundaryPolicy(
                    ToolAllowed: true, // Evaluated per tool through AcceptedTurnScope.AllowsTool.
                    ProviderEnabled: true,
                    SourceEgressCap: acceptedSources.Values.Select(t => (int)SensitivityPolicy.MaxAllowedSensitivityFor(t)).DefaultIfEmpty(0).Max(),
                    CrossClientSessionRead: tenant.CrossClientSessionRead,
                    PersonalMcpEnabled: tenant.PersonalMcpEnabled)),
                profile,
                enterpriseToolsAtAcceptance.Where(t => t.Enabled).Select(t => t.ToolName).ToHashSet(StringComparer.Ordinal),
                acceptedSources);

            var taskId = $"tsk_{Guid.NewGuid():N}"[..24];
            var acceptPayload = JsonSerializer.Serialize(new
            {
                userText = request.UserText,
                modelAlias = resolvedModel.AliasId,
                profileId = profile.ProfileId,
                profileRevision = profile.CurrentRevision,
                profileDigest = profile.ContentDigest,
                skillCatalogRevision = skillAdmission.CatalogRevision,
                alwaysOnSkillIds = skillAdmission.AlwaysOnSkills.Select(s => s.Id).ToArray(),
                selectedManualSkillIds = skillAdmission.SelectedManualSkills.Select(s => s.Id).ToArray(),
                skippedHighSensitivityMemoryCount = memorySelection.SkippedHighSensitivityCount,
                includedMemoryCount = memorySelection.IncludedMemories.Count
            }, CoreDigest.Json);

            var appended = await store.AppendEntryAsync(
                sessionId: sessionId,
                expectedRevision: session.Revision,
                role: "user",
                kind: "turn_accepted",
                content: request.UserText,
                payloadJson: acceptPayload,
                requestId: requestId,
                requestFingerprint: fingerprint,
                taskId: taskId,
                raiseWatermark: startWatermark,
                ct: ct).ConfigureAwait(false);

            if (!appended.Committed || appended.Entry is null)
            {
                return ServiceOutcome<SubmitTurnResponse>.Fail(
                    StatusCodes.Status409Conflict,
                    appended.FailureCode ?? "STALE_REVISION",
                    "会话修订发生并发变化，请重试。");
            }

            var initialReceipt = new WorkerRequestReceiptRecord(
                SessionId: sessionId,
                RequestId: requestId,
                Fingerprint: fingerprint,
                TaskId: taskId,
                AcceptedSeq: appended.CurrentSeq,
                Status: "running",
                ResultJson: null,
                CreatedAtUtc: clock.GetUtcNow());
            await store.UpsertRequestReceiptAsync(initialReceipt, ct).ConfigureAwait(false);

            var stopCts = new CancellationTokenSource();
            var conversationHistory = BuildConversationMessages(existingEntries);
            conversationHistory.Add(new CoreModelMessage("user", request.UserText));

            var handle = new ActiveTurnHandle(session.TenantId, session.AccountId, sessionId, taskId, requestId, stopCts);
            activeTurns[sessionId] = handle;

            // S-2 / R-2: Decoupled background execution — HTTP disconnect NEVER cancels stopCts!
            handle.RunTask = Task.Run(async () =>
            {
                try
                {
                    await ExecuteTurnBackgroundAsync(
                        principal,
                        session,
                        handle,
                        fingerprint,
                        appended.CurrentSeq,
                        resolvedModel,
                        acceptedScope,
                        startWatermark,
                        assembledPrompt.SystemPrompt,
                        memorySelection.SkippedHighSensitivityCount,
                        conversationHistory,
                        Math.Clamp(request.MaxSteps, 1, 24),
                        stopCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    activeTurns.TryRemove(new KeyValuePair<string, ActiveTurnHandle>(sessionId, handle));
                    stopCts.Dispose();
                }
            }, CancellationToken.None);

            return ServiceOutcome<SubmitTurnResponse>.Ok(
                new SubmitTurnResponse(
                    TaskId: taskId,
                    RequestId: requestId,
                    AcceptedSeq: appended.CurrentSeq,
                    Status: "running",
                    WasIdempotentReplay: false,
                    SkippedHighSensitivityMemoryCount: memorySelection.SkippedHighSensitivityCount,
                    SessionWatermark: startWatermark,
                    ProfileRevision: profile.CurrentRevision,
                    ProfileDigest: profile.ContentDigest,
                    SkillCatalogRevision: skillAdmission.CatalogRevision),
                StatusCodes.Status202Accepted);
        }
        finally
        {
            sem.Release();
        }
    }

    public async Task<ServiceOutcome<object>> StopTurnAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionStop, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<object>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        if (!activeTurns.TryGetValue(sessionId, out var handle))
            return ServiceOutcome<object>.Ok(new { sessionId, stopped = false, status = "idle" });

        handle.StopReason = "explicit_stop";
        await handle.StopCts.CancelAsync().ConfigureAwait(false);
        activeCalls.CancelBySession(sessionId, "EXPLICIT_STOP");
        await AwaitTurnHandleQuietlyAsync(handle, ct).ConfigureAwait(false);

        return ServiceOutcome<object>.Ok(new { sessionId, taskId = handle.TaskId, stopped = true, status = "stopped" });
    }

    /// <summary>
    /// R-9, A-13a: Immediately cancels all running turns belonging to (TenantId, AccountId) upon Suspend or Offboard.
    /// </summary>
    public async Task<int> CancelActiveTurnsForAccountAsync(
        string tenantId,
        string accountId,
        string reason,
        CancellationToken ct = default)
    {
        var matching = activeTurns.Values
            .Where(h => string.Equals(h.TenantId, tenantId, StringComparison.Ordinal) &&
                        string.Equals(h.AccountId, accountId, StringComparison.Ordinal))
            .ToArray();

        foreach (var h in matching)
        {
            h.StopReason = reason;
            try
            {
                await h.StopCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Completed concurrently.
            }
        }

        foreach (var h in matching)
            await AwaitTurnHandleQuietlyAsync(h, ct).ConfigureAwait(false);

        return matching.Length;
    }

    public async Task<EventStreamAttachOutcome> AttachEventStreamAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        WorkerEventCursor cursor,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionRead, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return new EventStreamAttachOutcome(false, gate.StatusCode, null, null, gate.ErrorCode, gate.ErrorMessage);

        // R-2 §2: epoch-qualified cursor; R-1 / D-90 Q2: subscriber identity filters audience-scoped events.
        var subscription = eventBus.Subscribe(
            sessionId,
            cursor,
            new WorkerEventAudience(principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId));
        var snapshot = subscription.Mode == WorkerCursorMode.SnapshotResync
            ? await BuildDetailAsync(gate.Session!, gate.ReadOnlyCrossClient, ct).ConfigureAwait(false)
            : null;

        return new EventStreamAttachOutcome(true, StatusCodes.Status200OK, snapshot, subscription);
    }

    private async Task ExecuteTurnBackgroundAsync(
        AuthenticatedDataPrincipal principal,
        WorkerSessionRecord session,
        ActiveTurnHandle handle,
        string fingerprint,
        long acceptedSeq,
        ResolvedModelAlias resolvedModel,
        AcceptedTurnScope accepted,
        SensitivityLevel watermark,
        string frozenSystemPrompt,
        int skippedHighSensitivityMemoryCount,
        List<CoreModelMessage> messages,
        int maxSteps,
        CancellationToken stopCt)
    {
        var sessionId = session.SessionId;
        var taskId = handle.TaskId;
        var requestId = handle.RequestId;
        var completedToolSteps = 0;
        var inFlightTurn = accepted.Turn;
        var acceptedProfileDigest = accepted.Profile.ContentDigest;

        using var turnLease = activeCalls.Register(
            new ActiveCallMetadata(
                CallId: $"turn_{taskId}",
                TenantId: session.TenantId,
                AccountId: session.AccountId,
                SessionId: sessionId,
                TaskId: taskId,
                Kind: "turn",
                CurrentWatermark: watermark),
            stopCt);
        var turnCt = turnLease.Token;

        eventBus.Publish(sessionId, "turn.started", JsonSerializer.Serialize(new
        {
            taskId,
            requestId,
            userSeq = acceptedSeq,
            modelAlias = resolvedModel.AliasId,
            profileRevision = inFlightTurn.AcceptedTextRev,
            profileDigest = acceptedProfileDigest,
            skippedHighSensitivityMemoryCount,
            watermark = watermark.ToString()
        }, CoreDigest.Json));

        try
        {
            for (var step = 1; step <= maxSteps; step++)
            {
                if (turnCt.IsCancellationRequested)
                {
                    await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, handle.StopReason ?? turnLease.CancellationReason ?? "explicit_stop").ConfigureAwait(false);
                    return;
                }

                // R-9: Verify live account status & AuthGeneration before EVERY step!
                var liveAccount = await store.GetAccountAsync(session.TenantId, session.AccountId, CancellationToken.None).ConfigureAwait(false);
                if (liveAccount is null ||
                    !WorkerLifecyclePolicy.CanDispatch(
                        new WorkerAccountRecord(liveAccount.Status, liveAccount.AuthGeneration, liveAccount.DataRetained),
                        principal.Principal.AuthGeneration,
                        WorkerRuntimeOp.ModelCall))
                {
                    await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, "account_inactive").ConfigureAwait(false);
                    return;
                }

                // R-4 §1–§2: Prompt text revision stays FROZEN at AcceptedTextRev, while live tool/provider boundaries tighten immediately!
                var liveProfile = await profileService.FindEffectiveProfileAsync(session.TenantId, session.ProfileId, CancellationToken.None).ConfigureAwait(false);
                var liveTenant = await store.EnsureTenantAsync(session.TenantId, false, CancellationToken.None).ConfigureAwait(false);
                var liveConfig = new WorkerLiveConfig(
                    liveProfile?.CurrentRevision ?? inFlightTurn.AcceptedTextRev,
                    new WorkerBoundaryPolicy(true, true, (int)SensitivityLevel.Secret, liveTenant.CrossClientSessionRead, liveTenant.PersonalMcpEnabled));
                var effectiveTextRev = WorkerConfigPolicy.EffectiveTextRev(inFlightTurn, liveConfig);

                // Collect currently enabled offered tools (Profile EnabledToolNames + enabled MCP tools; skills NEVER grant tools!).
                var enterpriseTools = await mcpGateway.ListToolsAsync(session.TenantId, CancellationToken.None).ConfigureAwait(false);
                // S-13, R-12: read-only tools of the employee's own MCP servers; a switch opened after acceptance waits (R-4 §2).
                var personalTools = inFlightTurn.AcceptedBoundary.PersonalMcpEnabled
                    ? await personalMcpGateway.ListOfferedToolsAsync(principal, sessionId, watermark, turnCt).ConfigureAwait(false)
                    : [];
                var offeredTools = (IReadOnlyList<ToolDescriptor>)[.. BuildOfferedTools(watermark, accepted, liveProfile, enterpriseTools), .. personalTools];

                RoutedModelCallResult routed;
                try
                {
                    if (WorkerByokService.IsByokAlias(resolvedModel.AliasId))
                    {
                        // F-5 / R-7 / R-12 / A-17: Re-check BYOK Public egress watermark & rate limit BEFORE EVERY step!
                        routed = await byokService.CompleteWithByokAsync(
                            principal: principal,
                            modelAlias: resolvedModel.AliasId,
                            sessionId: sessionId,
                            taskId: taskId,
                            turnWatermark: watermark,
                            systemPrompt: frozenSystemPrompt,
                            messages: [..messages],
                            tools: offeredTools,
                            onTextDelta: (deltaText, _) =>
                            {
                                if (!string.IsNullOrEmpty(deltaText))
                                {
                                    eventBus.Publish(sessionId, "turn.delta", JsonSerializer.Serialize(new
                                    {
                                        taskId,
                                        step,
                                        delta = deltaText
                                    }, CoreDigest.Json));
                                }
                                return Task.CompletedTask;
                            },
                            ct: turnCt).ConfigureAwait(false);
                    }
                    else
                    {
                        routed = await modelPool.CompleteWithRoutingAsync(
                            new RoutedModelCallRequest(
                                TenantId: session.TenantId,
                                AccountId: session.AccountId,
                                SessionId: sessionId,
                                TaskId: taskId,
                                ModelAliasId: resolvedModel.AliasId,
                                TurnWatermark: watermark,
                                AcceptedBoundary: inFlightTurn.AcceptedBoundary,
                                SystemPrompt: frozenSystemPrompt,
                                Messages: [..messages],
                                Tools: offeredTools,
                                AcceptedSources: accepted.ModelSources),
                            (deltaText, _) =>
                            {
                                if (!string.IsNullOrEmpty(deltaText))
                                {
                                    eventBus.Publish(sessionId, "turn.delta", JsonSerializer.Serialize(new
                                    {
                                        taskId,
                                        step,
                                        delta = deltaText
                                    }, CoreDigest.Json));
                                }
                                return Task.CompletedTask;
                            },
                            turnCt).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                {
                    await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, handle.StopReason ?? turnLease.CancellationReason ?? "explicit_stop").ConfigureAwait(false);
                    return;
                }
                catch (AgentCoreException ex)
                {
                    await FinalizeFailedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, ex.Code, ex.Message)
                        .ConfigureAwait(false);
                    return;
                }

                var response = routed.Response;

                // Final text answer -> persist assistant_message + turn_completed (recording frozen v1 profileRevision & digest!)
                if (response.ToolCalls.Count == 0)
                {
                    var assistantAppend = await store.AppendEntryAsync(
                        sessionId: sessionId,
                        expectedRevision: null,
                        role: "assistant",
                        kind: "assistant_message",
                        content: response.Text,
                        payloadJson: JsonSerializer.Serialize(new
                        {
                            text = response.Text,
                            profileRevision = effectiveTextRev,
                            profileDigest = acceptedProfileDigest
                        }, CoreDigest.Json),
                        taskId: taskId,
                        raiseWatermark: watermark,
                        ct: CancellationToken.None).ConfigureAwait(false);

                    var completedAppend = await store.AppendEntryAsync(
                        sessionId: sessionId,
                        expectedRevision: null,
                        role: "system",
                        kind: "turn_completed",
                        content: "completed",
                        payloadJson: JsonSerializer.Serialize(new
                        {
                            inputTokens = response.Usage.InputTokens,
                            outputTokens = response.Usage.OutputTokens,
                            profileRevision = effectiveTextRev,
                            profileDigest = acceptedProfileDigest,
                            skippedHighSensitivityMemoryCount,
                            watermark = watermark.ToString()
                        }, CoreDigest.Json),
                        taskId: taskId,
                        raiseWatermark: watermark,
                        ct: CancellationToken.None).ConfigureAwait(false);

                    var finalResultJson = JsonSerializer.Serialize(new
                    {
                        taskId,
                        requestId,
                        status = "completed",
                        assistantText = response.Text,
                        finalSeq = completedAppend.CurrentSeq,
                        assistantSeq = assistantAppend.CurrentSeq,
                        profileRevision = effectiveTextRev,
                        profileDigest = acceptedProfileDigest,
                        watermark = watermark.ToString(),
                        skippedHighSensitivityMemoryCount
                    }, CoreDigest.Json);

                    await store.UpsertRequestReceiptAsync(
                        new WorkerRequestReceiptRecord(
                            sessionId, requestId, fingerprint, taskId, acceptedSeq, "completed", finalResultJson, clock.GetUtcNow()),
                        CancellationToken.None).ConfigureAwait(false);

                    eventBus.Publish(sessionId, "turn.completed", finalResultJson);
                    return;
                }

                // Execute each tool call in this step.
                var stepOutputs = new List<(string CallId, string Output)>();
                foreach (var call in response.ToolCalls)
                {
                    if (turnCt.IsCancellationRequested)
                    {
                        await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, handle.StopReason ?? turnLease.CancellationReason ?? "explicit_stop").ConfigureAwait(false);
                        return;
                    }

                    // Built-in F-2 `save_memory` with programmatic verbatim user-message provenance verification.
                    if (string.Equals(call.ToolName, SaveMemoryToolName, StringComparison.Ordinal))
                    {
                        var saveOutput = await HandleSaveMemoryToolCallAsync(principal, sessionId, call).ConfigureAwait(false);
                        stepOutputs.Add((call.CallId, saveOutput));
                        continue;
                    }

                    // Built-in F-5 `ask_user` structured choice interview card (S-14, A-18).
                    if (string.Equals(call.ToolName, AskUserToolName, StringComparison.Ordinal))
                    {
                        var (interviewId, question, options, multiSelect) = ParseAskUserArgs(call.ArgumentsJson);
                        var interviewJson = JsonSerializer.Serialize(new
                        {
                            taskId,
                            requestId,
                            status = "waiting_for_interview",
                            interviewId,
                            question,
                            options,
                            multiSelect
                        }, CoreDigest.Json);

                        await store.AppendEntryAsync(
                            sessionId: sessionId,
                            expectedRevision: null,
                            role: "system",
                            kind: "interview_requested",
                            content: question,
                            payloadJson: interviewJson,
                            taskId: taskId,
                            ct: CancellationToken.None).ConfigureAwait(false);

                        await store.UpsertRequestReceiptAsync(
                            new WorkerRequestReceiptRecord(
                                sessionId, requestId, fingerprint, taskId, acceptedSeq, "waiting_for_interview", interviewJson, clock.GetUtcNow()),
                            CancellationToken.None).ConfigureAwait(false);

                        eventBus.Publish(sessionId, "turn.interviewRequired", interviewJson);
                        return;
                    }

                    // Phase 2 Personal MCP tool invocation (`personal_mcp:<serverId>:<toolName>`, R-7, R-12, A-17).
                    if (call.ToolName.StartsWith(PersonalMcpToolPrefix, StringComparison.Ordinal))
                    {
                        // R-4 §2: The gateway checks the live switch; a switch opened after acceptance waits for the next turn.
                        if (!inFlightTurn.AcceptedBoundary.PersonalMcpEnabled)
                        {
                            var closedMsg = "错误：个人 MCP 在本回合受理时未开启，请在新回合使用（R-4、R-12）。";
                            await RecordToolEntryAsync(sessionId, taskId, step, call, false, "PERSONAL_MCP_DISABLED", closedMsg, watermark, []).ConfigureAwait(false);
                            stepOutputs.Add((call.CallId, closedMsg));
                            continue;
                        }

                        var rest = call.ToolName[PersonalMcpToolPrefix.Length..];
                        var sep = rest.IndexOf(':');
                        if (sep <= 0 || sep == rest.Length - 1)
                        {
                            var badMsg = $"错误：个人 MCP 工具名格式非法：{call.ToolName}。";
                            await RecordToolEntryAsync(sessionId, taskId, step, call, false, "INVALID_PERSONAL_MCP_TOOL", badMsg, watermark, []).ConfigureAwait(false);
                            stepOutputs.Add((call.CallId, badMsg));
                            continue;
                        }

                        var pmcpServerId = rest[..sep];
                        var pmcpToolName = rest[(sep + 1)..];
                        ServiceOutcome<PersonalMcpInvokeResult> pmcpOutcome;
                        try
                        {
                            pmcpOutcome = await personalMcpGateway.InvokeAsync(
                                principal,
                                pmcpServerId,
                                new InvokePersonalMcpRequest(pmcpToolName, call.ArgumentsJson, sessionId),
                                explicitWatermark: watermark,
                                ct: turnCt,
                                offeredTools: personalTools).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                        {
                            await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, handle.StopReason ?? turnLease.CancellationReason ?? "explicit_stop").ConfigureAwait(false);
                            return;
                        }

                        if (!pmcpOutcome.Succeeded || pmcpOutcome.Value is null)
                        {
                            var failMsg = $"错误：{pmcpOutcome.ErrorMessage ?? "个人 MCP 调用被拦截"}（{pmcpOutcome.ErrorCode}）";
                            await RecordToolEntryAsync(sessionId, taskId, step, call, false, pmcpOutcome.ErrorCode, failMsg, watermark, []).ConfigureAwait(false);
                            if (pmcpOutcome.ErrorCode is "EGRESS_WATERMARK_BLOCKED" or "PERSONAL_MCP_DISABLED")
                            {
                                await FinalizeFailedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, pmcpOutcome.ErrorCode, pmcpOutcome.ErrorMessage ?? failMsg).ConfigureAwait(false);
                                return;
                            }
                            stepOutputs.Add((call.CallId, failMsg));
                            continue;
                        }

                        completedToolSteps++;
                        await RecordToolEntryAsync(sessionId, taskId, step, call, true, null, pmcpOutcome.Value.Output, watermark, []).ConfigureAwait(false);
                        stepOutputs.Add((call.CallId, pmcpOutcome.Value.Output));
                        continue;
                    }

                    // R-4 §2 / A-7: Re-evaluate LIVE profile tool boundary BEFORE EVERY tool invocation!
                    var liveProfileForTool = await profileService.FindEffectiveProfileAsync(session.TenantId, session.ProfileId, CancellationToken.None).ConfigureAwait(false);
                    var enterpriseTool = await mcpGateway.GetToolAsync(session.TenantId, call.ToolName, CancellationToken.None).ConfigureAwait(false);
                    var liveToolBoundary = WorkerConfigPolicy.EffectiveBoundary(
                        inFlightTurn.AcceptedBoundary with { ToolAllowed = accepted.AllowsTool(call.ToolName, enterpriseTool is not null) },
                        new WorkerBoundaryPolicy(liveProfileForTool is not null && liveProfileForTool.AllowsTool(call.ToolName), true, (int)SensitivityLevel.Secret, liveTenant.CrossClientSessionRead, liveTenant.PersonalMcpEnabled));

                    if (!liveToolBoundary.ToolAllowed)
                    {
                        var deniedMsg = $"错误：工具 {call.ToolName} 已被管理员从当前 Profile 策略中停用（R-4）。";
                        await RecordToolEntryAsync(sessionId, taskId, step, call, false, "TOOL_DISABLED", deniedMsg, watermark, []).ConfigureAwait(false);
                        stepOutputs.Add((call.CallId, deniedMsg));
                        continue;
                    }

                    // Check tenant-registered Enterprise Controlled MCP tools first (F-4, S-10, A-11, A-12).
                    if (enterpriseTool is not null)
                    {
                        if (!enterpriseTool.Enabled)
                        {
                            var disabledMsg = $"错误：企业 MCP 工具 {enterpriseTool.ToolName} 已被管理员停用（R-4）。";
                            await RecordToolEntryAsync(sessionId, taskId, step, call, false, "TOOL_DISABLED", disabledMsg, watermark, []).ConfigureAwait(false);
                            stepOutputs.Add((call.CallId, disabledMsg));
                            continue;
                        }

                        // R-2 §3–§4, S-10, A-11: Every enterprise write tool ALWAYS pauses on a Confirmation Card!
                        if (enterpriseTool.IsWrite)
                        {
                            var cardOutcome = await confirmationCards.CreatePendingCardAsync(
                                session,
                                principal.Principal.AuthGeneration,
                                enterpriseTool,
                                call.ArgumentsJson,
                                taskId,
                                call.CallId,
                                CancellationToken.None).ConfigureAwait(false);

                            // R-2 §3, A-11: Missing required expectedVersion -> no card; self-heal error back to the model.
                            if (!cardOutcome.Succeeded || cardOutcome.Value is null)
                            {
                                var cardErr = cardOutcome.ErrorMessage ?? "错误：无法生成确认卡。";
                                await RecordToolEntryAsync(sessionId, taskId, step, call, false, cardOutcome.ErrorCode ?? "CARD_REJECTED", cardErr, watermark, []).ConfigureAwait(false);
                                stepOutputs.Add((call.CallId, cardErr));
                                continue;
                            }

                            var card = cardOutcome.Value;

                            var confirmJson = JsonSerializer.Serialize(new
                            {
                                taskId,
                                requestId,
                                status = "waiting_for_confirmation",
                                decisionId = card.DecisionId,
                                toolName = card.ToolName,
                                targetRef = card.TargetRef,
                                expectedVersion = card.ExpectedVersion,
                                payloadSha256 = card.PayloadSha256,
                                idempotencyKey = card.IdempotencyKey
                            }, CoreDigest.Json);

                            await store.AppendEntryAsync(
                                sessionId: sessionId,
                                expectedRevision: null,
                                role: "system",
                                kind: "confirmation_requested",
                                content: card.ToolName,
                                payloadJson: confirmJson,
                                taskId: taskId,
                                ct: CancellationToken.None).ConfigureAwait(false);

                            await store.UpsertRequestReceiptAsync(
                                new WorkerRequestReceiptRecord(
                                    sessionId, requestId, fingerprint, taskId, acceptedSeq, "waiting_for_confirmation", confirmJson, clock.GetUtcNow()),
                                CancellationToken.None).ConfigureAwait(false);

                            eventBus.Publish(sessionId, "turn.confirmationRequired", confirmJson);
                            return;
                        }

                        // Enterprise read tool via real-time single-use token exchange & fail-closed sensitivity classification!
                        EnterpriseReadInvocationResult mcpRes;
                        try
                        {
                            mcpRes = await mcpGateway.InvokeReadAsync(
                                principal.Principal,
                                enterpriseTool,
                                call.ArgumentsJson,
                                sessionId,
                                taskId,
                                watermark,
                                turnCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                        {
                            await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, handle.StopReason ?? turnLease.CancellationReason ?? "explicit_stop").ConfigureAwait(false);
                            return;
                        }

                        if (mcpRes.ReauthRequired)
                        {
                            await PauseForReauthAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, call.ToolName, mcpRes.ErrorCode ?? "REAUTH_REQUIRED", mcpRes.Output, completedToolSteps).ConfigureAwait(false);
                            return;
                        }

                        watermark = WorkerTaintPolicy.SessionIngest(watermark, mcpRes.EffectiveSensitivity);
                        completedToolSteps++;
                        await RecordToolEntryAsync(sessionId, taskId, step, call, mcpRes.Succeeded, mcpRes.ErrorCode, mcpRes.Output, mcpRes.EffectiveSensitivity, mcpRes.ObjectRefs, raiseWatermarkTo: watermark).ConfigureAwait(false);
                        stepOutputs.Add((call.CallId, mcpRes.Output));
                        continue;
                    }

                    // Fallback to in-process IToolGatewayPort (PR 3 delegate/test providers).
                    var descriptor = toolGateway.FindTool(call.ToolName);
                    string? singleUseDelegatedToken = null;

                    if (descriptor is not null && !descriptor.IsExternalPersonalMcp)
                    {
                        TokenExchangeResult exchange;
                        try
                        {
                            exchange = await tokenExchangeClient.ExchangeAsync(
                                new TokenExchangeRequest(
                                    TenantId: principal.Principal.TenantId,
                                    AccountId: principal.Principal.AccountId,
                                    AuthGeneration: principal.Principal.AuthGeneration,
                                    TargetTool: call.ToolName,
                                    Purpose: TokenExchangePurpose.Interactive),
                                turnCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                        {
                            await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, handle.StopReason ?? turnLease.CancellationReason ?? "explicit_stop").ConfigureAwait(false);
                            return;
                        }

                        if (!exchange.Succeeded || string.IsNullOrWhiteSpace(exchange.SingleUseToken))
                        {
                            await PauseForReauthAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, call.ToolName, exchange.ErrorCode ?? "REAUTH_REQUIRED", exchange.ErrorMessage ?? "需重新登录后继续", completedToolSteps).ConfigureAwait(false);
                            return;
                        }

                        singleUseDelegatedToken = exchange.SingleUseToken;
                    }

                    ToolExecutionResult toolResult;
                    var toolReq = new ToolExecutionRequest(
                        Partition: new AgentPartitionKey(principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId),
                        SessionId: sessionId,
                        TaskId: taskId,
                        ToolCallId: call.CallId,
                        ToolName: call.ToolName,
                        ArgumentsJson: call.ArgumentsJson,
                        CurrentSessionWatermark: watermark);

                    try
                    {
                        using var toolLease = activeCalls.Register(
                            new ActiveCallMetadata(
                                CallId: $"tool_{Guid.NewGuid():N}",
                                TenantId: session.TenantId,
                                AccountId: session.AccountId,
                                SessionId: sessionId,
                                TaskId: taskId,
                                Kind: "tool_call",
                                ToolName: call.ToolName,
                                CurrentWatermark: watermark),
                            turnCt);

                        if (singleUseDelegatedToken is not null)
                        {
                            using var _ = DelegatedToolTokenScope.Enter(singleUseDelegatedToken);
                            toolResult = await toolGateway.ExecuteAsync(toolReq, toolLease.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            toolResult = await toolGateway.ExecuteAsync(toolReq, toolLease.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (turnCt.IsCancellationRequested)
                    {
                        await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, handle.StopReason ?? turnLease.CancellationReason ?? "explicit_stop").ConfigureAwait(false);
                        return;
                    }

                    if (toolResult.RequiresConfirmation && toolResult.ConfirmationCard is { } card2)
                    {
                        await store.SaveDecisionAsync(
                            new WorkerDecisionRecord(
                                DecisionId: card2.CardId,
                                SessionId: sessionId,
                                TenantId: session.TenantId,
                                OriginClientAppId: session.OriginClientAppId,
                                AccountId: session.AccountId,
                                ToolName: card2.ToolName,
                                TargetRef: card2.TargetRef,
                                ExpectedVersion: card2.ExpectedVersion,
                                PayloadJson: card2.PayloadJson,
                                PayloadSha256: card2.PayloadSha256,
                                IdempotencyKey: card2.IdempotencyKey,
                                Status: "pending",
                                CreatedAtUtc: clock.GetUtcNow(),
                                AuthGeneration: principal.Principal.AuthGeneration),
                            CancellationToken.None).ConfigureAwait(false);

                        var confirmJson = JsonSerializer.Serialize(new
                        {
                            taskId,
                            requestId,
                            status = "waiting_for_confirmation",
                            decisionId = card2.CardId,
                            toolName = card2.ToolName,
                            targetRef = card2.TargetRef,
                            expectedVersion = card2.ExpectedVersion,
                            payloadSha256 = card2.PayloadSha256,
                            idempotencyKey = card2.IdempotencyKey
                        }, CoreDigest.Json);

                        await store.AppendEntryAsync(
                            sessionId: sessionId,
                            expectedRevision: null,
                            role: "system",
                            kind: "confirmation_requested",
                            content: card2.ToolName,
                            payloadJson: confirmJson,
                            taskId: taskId,
                            ct: CancellationToken.None).ConfigureAwait(false);

                        await store.UpsertRequestReceiptAsync(
                            new WorkerRequestReceiptRecord(
                                sessionId, requestId, fingerprint, taskId, acceptedSeq, "waiting_for_confirmation", confirmJson, clock.GetUtcNow()),
                            CancellationToken.None).ConfigureAwait(false);

                        eventBus.Publish(sessionId, "turn.confirmationRequired", confirmJson);
                        return;
                    }

                    watermark = WorkerTaintPolicy.SessionIngest(watermark, toolResult.EffectiveSensitivity);
                    completedToolSteps++;

                    await RecordToolEntryAsync(sessionId, taskId, step, call, toolResult.Succeeded, toolResult.ErrorCode, toolResult.Output, toolResult.EffectiveSensitivity, toolResult.ObjectRefs, raiseWatermarkTo: watermark).ConfigureAwait(false);
                    stepOutputs.Add((call.CallId, toolResult.Output));
                }

                messages.Add(new CoreModelMessage("assistant", response.Text, response.ToolCalls));
                foreach (var (callId, output) in stepOutputs)
                    messages.Add(new CoreModelMessage("tool", output, ToolCallId: callId));
            }

            await FinalizeFailedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, "STEP_LIMIT", "单回合步数达到上限。")
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // R-8: Unexpected exception text can carry upstream bodies or internal addresses; it goes to the operator log only.
            logger.LogError(ex, "Worker turn {TaskId} failed unexpectedly.", taskId);
            await FinalizeFailedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, "TURN_FAILED", "回合执行失败，请稍后重试。")
                .ConfigureAwait(false);
        }
    }

    private IReadOnlyList<ToolDescriptor> BuildOfferedTools(
        SensitivityLevel watermark,
        AcceptedTurnScope accepted,
        WorkerAgentProfileRecord? liveProfile,
        IReadOnlyList<WorkerEnterpriseMcpToolRecord> enterpriseTools)
    {
        bool Allowed(string name, bool isEnterpriseTool) =>
            accepted.AllowsTool(name, isEnterpriseTool) && liveProfile is not null && liveProfile.AllowsTool(name);

        var byName = new Dictionary<string, ToolDescriptor>(StringComparer.Ordinal);
        foreach (var d in toolGateway.ListTools(watermark))
        {
            if (Allowed(d.Name, isEnterpriseTool: false))
                byName[d.Name] = d;
        }

        foreach (var mcp in enterpriseTools)
        {
            if (!mcp.Enabled || !Allowed(mcp.ToolName, isEnterpriseTool: true))
                continue;
            byName[mcp.ToolName] = EnterpriseMcpGateway.ToToolDescriptor(mcp);
        }

        byName[SaveMemoryToolName] = SaveMemoryToolDescriptor;
        byName[AskUserToolName] = AskUserToolDescriptor;
        return byName.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
    }

    private static (string InterviewId, string Question, string[] Options, bool MultiSelect) ParseAskUserArgs(string argumentsJson)
    {
        var interviewId = $"iv_{Guid.NewGuid():N}"[..20];
        var question = "请选择您的偏好：";
        var options = new List<string>();
        var multiSelect = false;

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("interviewId", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString()))
                    interviewId = idEl.GetString()!.Trim();
                if (root.TryGetProperty("question", out var qEl) && qEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(qEl.GetString()))
                    question = qEl.GetString()!.Trim();
                if (root.TryGetProperty("multiSelect", out var mEl) && (mEl.ValueKind == JsonValueKind.True || mEl.ValueKind == JsonValueKind.False))
                    multiSelect = mEl.GetBoolean();
                if (root.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in optEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            options.Add(item.GetString()!.Trim());
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Keep defaults.
        }

        if (options.Count == 0)
            options.AddRange(["继续", "取消"]);

        return (interviewId, question, [..options], multiSelect);
    }

    private async Task RecordToolEntryAsync(
        string sessionId,
        string taskId,
        int step,
        CoreToolCall call,
        bool succeeded,
        string? errorCode,
        string output,
        SensitivityLevel itemSensitivity,
        IReadOnlyList<VerifiableObjectRef> objectRefs,
        SensitivityLevel? raiseWatermarkTo = null)
    {
        var toolMetaJson = JsonSerializer.Serialize(new
        {
            toolCallId = call.CallId,
            toolName = call.ToolName,
            succeeded,
            errorCode,
            sensitivity = itemSensitivity.ToString(),
            output,
            objectRefs
        }, CoreDigest.Json);

        await store.AppendEntryAsync(
            sessionId: sessionId,
            expectedRevision: null,
            role: "tool",
            kind: "tool_result",
            content: output,
            payloadJson: toolMetaJson,
            taskId: taskId,
            metadataJson: toolMetaJson,
            raiseWatermark: raiseWatermarkTo ?? itemSensitivity,
            ct: CancellationToken.None).ConfigureAwait(false);

        eventBus.Publish(sessionId, "turn.tool", JsonSerializer.Serialize(new
        {
            taskId,
            step,
            toolCallId = call.CallId,
            toolName = call.ToolName,
            succeeded,
            errorCode,
            sensitivity = itemSensitivity.ToString()
        }, CoreDigest.Json));
    }

    private async Task PauseForReauthAsync(
        string sessionId,
        string taskId,
        string requestId,
        string fingerprint,
        long acceptedSeq,
        string failedTool,
        string errorCode,
        string message,
        int completedToolSteps)
    {
        var reauthJson = JsonSerializer.Serialize(new
        {
            taskId,
            requestId,
            status = "reauth_required",
            code = errorCode,
            message,
            failedTool,
            completedToolSteps
        }, CoreDigest.Json);

        await store.AppendEntryAsync(
            sessionId: sessionId,
            expectedRevision: null,
            role: "system",
            kind: "turn_reauth_required",
            content: message,
            payloadJson: reauthJson,
            taskId: taskId,
            ct: CancellationToken.None).ConfigureAwait(false);

        await store.UpsertRequestReceiptAsync(
            new WorkerRequestReceiptRecord(
                sessionId, requestId, fingerprint, taskId, acceptedSeq, "reauth_required", reauthJson, clock.GetUtcNow()),
            CancellationToken.None).ConfigureAwait(false);

        eventBus.Publish(sessionId, "turn.reauthRequired", reauthJson);
    }

    private async Task<string> HandleSaveMemoryToolCallAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CoreToolCall call)
    {
        long sourceSeq;
        string? content;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("sourceSeq", out var seqEl) ||
                seqEl.ValueKind != JsonValueKind.Number ||
                !seqEl.TryGetInt64(out sourceSeq) ||
                !doc.RootElement.TryGetProperty("content", out var contentEl) ||
                contentEl.ValueKind != JsonValueKind.String)
            {
                return JsonSerializer.Serialize(new
                {
                    saved = false,
                    errorCode = "INVALID_SAVE_MEMORY_ARGS",
                    errorMessage = "save_memory 必须提供整数 sourceSeq 与字符串 content。"
                }, CoreDigest.Json);
            }
            content = contentEl.GetString();
        }
        catch (JsonException ex)
        {
            return JsonSerializer.Serialize(new
            {
                saved = false,
                errorCode = "INVALID_SAVE_MEMORY_ARGS",
                errorMessage = ex.Message
            }, CoreDigest.Json);
        }

        var result = await memoryService.AutoSaveFromModelAsync(
            principal,
            sessionId,
            sourceSeq,
            content ?? string.Empty,
            CancellationToken.None).ConfigureAwait(false);

        if (result.Succeeded && result.Memory is not null)
        {
            return JsonSerializer.Serialize(new
            {
                saved = true,
                memoryId = result.Memory.MemoryId,
                sourceSeq = result.Memory.SourceSeq,
                sensitivityLevel = result.Memory.SensitivityLevel.ToString()
            }, CoreDigest.Json);
        }

        return JsonSerializer.Serialize(new
        {
            saved = false,
            errorCode = result.ErrorCode,
            errorMessage = result.ErrorMessage
        }, CoreDigest.Json);
    }

    private async Task FinalizeStoppedAsync(
        string sessionId,
        string taskId,
        string requestId,
        string fingerprint,
        long acceptedSeq,
        SensitivityLevel watermark,
        string reason = "explicit_stop")
    {
        var payload = JsonSerializer.Serialize(new
        {
            taskId,
            requestId,
            status = "stopped",
            reason
        }, CoreDigest.Json);

        try
        {
            var stillExists = await store.GetSessionByIdAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            if (stillExists is not null)
            {
                await store.AppendEntryAsync(
                    sessionId: sessionId,
                    expectedRevision: null,
                    role: "system",
                    kind: "turn_stopped",
                    content: reason,
                    payloadJson: payload,
                    taskId: taskId,
                    raiseWatermark: watermark,
                    ct: CancellationToken.None).ConfigureAwait(false);

                await store.UpsertRequestReceiptAsync(
                    new WorkerRequestReceiptRecord(
                        sessionId, requestId, fingerprint, taskId, acceptedSeq, "stopped", payload, clock.GetUtcNow()),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Session may have been purged concurrently during permanent offboard (R-9).
        }

        eventBus.Publish(sessionId, "turn.stopped", payload);
    }

    private async Task FinalizeFailedAsync(
        string sessionId,
        string taskId,
        string requestId,
        string fingerprint,
        long acceptedSeq,
        SensitivityLevel watermark,
        string errorCode,
        string errorMessage)
    {
        var payload = JsonSerializer.Serialize(new
        {
            taskId,
            requestId,
            status = "failed",
            errorCode,
            errorMessage
        }, CoreDigest.Json);

        try
        {
            var stillExists = await store.GetSessionByIdAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            if (stillExists is not null)
            {
                await store.AppendEntryAsync(
                    sessionId: sessionId,
                    expectedRevision: null,
                    role: "system",
                    kind: "turn_failed",
                    content: errorMessage,
                    payloadJson: payload,
                    taskId: taskId,
                    raiseWatermark: watermark,
                    ct: CancellationToken.None).ConfigureAwait(false);

                await store.UpsertRequestReceiptAsync(
                    new WorkerRequestReceiptRecord(
                        sessionId, requestId, fingerprint, taskId, acceptedSeq, "failed", payload, clock.GetUtcNow()),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Session may have been purged concurrently during permanent offboard (R-9).
        }

        eventBus.Publish(sessionId, "turn.failed", payload);
    }

    private static async Task AwaitTurnHandleQuietlyAsync(ActiveTurnHandle handle, CancellationToken ct)
    {
        if (handle.RunTask is null)
            return;

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waitCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await handle.RunTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancellation already signaled.
        }
    }

    private async Task<SessionAccessGate> AuthorizeSessionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        WorkerDataOp op,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null)
            return new(false, StatusCodes.Status404NotFound, false, null, "NOT_FOUND", "会话不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        var accountActive = liveAccount is not null && liveAccount.Status == WorkerAccountStatus.Active;
        var currentGen = liveAccount?.AuthGeneration ?? -1;

        var decision = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
            op,
            accountActive,
            currentGen,
            tenant.CrossClientSessionRead);

        if (decision == WorkerDataAccessResult.Allow)
            return new(true, StatusCodes.Status200OK, false, session, null, null);

        if (decision == WorkerDataAccessResult.AllowReadOnlyCrossClient)
            return new(true, StatusCodes.Status200OK, true, session, null, null);

        var isSameAccountCrossClient =
            accountActive &&
            principal.Principal.AuthGeneration == currentGen &&
            string.Equals(principal.Principal.TenantId, session.TenantId, StringComparison.Ordinal) &&
            string.Equals(principal.Principal.AccountId, session.AccountId, StringComparison.Ordinal) &&
            !string.Equals(principal.Principal.ClientAppId, session.OriginClientAppId, StringComparison.Ordinal);

        if (isSameAccountCrossClient && tenant.CrossClientSessionRead && !WorkerIsolationPolicy.IsSessionReadOp(op))
        {
            return new(
                Succeeded: false,
                StatusCode: StatusCodes.Status403Forbidden,
                ReadOnlyCrossClient: true,
                Session: null,
                ErrorCode: "CROSS_CLIENT_READ_ONLY",
                ErrorMessage: "跨客户端只读会话禁止续聊、存草稿、改附件、分叉、停止或批准确认卡（R-1、D-90 Q2）。");
        }

        return new(false, StatusCodes.Status404NotFound, false, null, "NOT_FOUND", "会话不存在。");
    }

    private async Task<SessionDetailView> BuildDetailAsync(
        WorkerSessionRecord session,
        bool readOnlyCrossClient,
        CancellationToken ct)
    {
        var entries = await store.GetEntriesAsync(session.SessionId, afterSeq: 0, ct).ConfigureAwait(false);
        var attachments = await store.ListAttachmentsAsync(session.SessionId, ct).ConfigureAwait(false);
        var headSeq = entries.Count == 0 ? 0 : entries[^1].Seq;
        return new SessionDetailView(
            Session: ToSummary(session, readOnlyCrossClient),
            HeadSeq: headSeq,
            HeadEventSeq: eventBus.GetCurrentHeadSeq(session.SessionId),
            EventEpoch: eventBus.Epoch,
            TurnRunning: activeTurns.ContainsKey(session.SessionId),
            Entries: entries,
            Attachments: attachments.Select(ToAttachmentMeta).ToArray());
    }

    private SemaphoreSlim GetSessionLock(string sessionId) =>
        sessionLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));

    private static List<CoreModelMessage> BuildConversationMessages(IReadOnlyList<WorkerSessionEntryRecord> entries)
    {
        var list = new List<CoreModelMessage>();
        foreach (var e in entries)
        {
            if (string.Equals(e.Role, "user", StringComparison.Ordinal) && string.Equals(e.Kind, "turn_accepted", StringComparison.Ordinal))
                list.Add(new CoreModelMessage("user", e.Content));
            else if (string.Equals(e.Role, "assistant", StringComparison.Ordinal) && string.Equals(e.Kind, "assistant_message", StringComparison.Ordinal))
                list.Add(new CoreModelMessage("assistant", e.Content));
            else if (string.Equals(e.Role, "system", StringComparison.Ordinal) && string.Equals(e.Kind, "compaction_summary", StringComparison.Ordinal))
                list.Add(new CoreModelMessage("system", e.Content));
        }
        return list;
    }

    private static SessionSummaryView ToSummary(WorkerSessionRecord s, bool readOnlyCrossClient) =>
        new(
            SessionId: s.SessionId,
            TenantId: s.TenantId,
            OriginClientAppId: s.OriginClientAppId,
            AccountId: s.AccountId,
            ProfileId: s.ProfileId,
            Title: s.Title,
            WatermarkLevel: s.WatermarkLevel,
            Incognito: s.Incognito,
            Revision: s.Revision,
            Archived: s.Archived,
            ReadOnlyCrossClient: readOnlyCrossClient,
            DraftVersion: s.DraftVersion,
            DraftText: s.DraftText,
            ParentSessionId: s.ParentSessionId,
            ForkedThroughSeq: s.ForkedThroughSeq,
            CreatedAtUtc: s.CreatedAtUtc,
            UpdatedAtUtc: s.UpdatedAtUtc);

    private static AttachmentMetaView ToAttachmentMeta(WorkerAttachmentRecord a) =>
        new(
            AttachmentId: a.AttachmentId,
            SessionId: a.SessionId,
            FileName: a.FileName,
            ContentType: a.ContentType,
            ByteLength: a.Erased ? 0 : a.ContentBytes.LongLength,
            Sha256: a.Sha256,
            SensitivityLevel: a.SensitivityLevel,
            Erased: a.Erased,
            CreatedAtUtc: a.CreatedAtUtc);

    private sealed record SessionAccessGate(
        bool Succeeded,
        int StatusCode,
        bool ReadOnlyCrossClient,
        WorkerSessionRecord? Session,
        string? ErrorCode,
        string? ErrorMessage);

    private sealed class ActiveTurnHandle(
        string tenantId,
        string accountId,
        string sessionId,
        string taskId,
        string requestId,
        CancellationTokenSource stopCts)
    {
        public string TenantId { get; } = tenantId;
        public string AccountId { get; } = accountId;
        public string SessionId { get; } = sessionId;
        public string TaskId { get; } = taskId;
        public string RequestId { get; } = requestId;
        public CancellationTokenSource StopCts { get; } = stopCts;
        public string? StopReason { get; set; }
        public Task? RunTask { get; set; }
    }
}
