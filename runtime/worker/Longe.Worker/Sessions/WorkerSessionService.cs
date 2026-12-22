using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Memory;
using Longe.Worker.Policy;
using Longe.Worker.Storage;

namespace Longe.Worker.Sessions;

// F-1, F-2, D-88, D-90 Q2/Q4, R-1, R-2, R-3, R-4, R-7, R-8, S-1..S-6, A-1..A-6.
// Multi-account isolated session runtime with per-session locking, decoupled background turn execution,
// real-time single-use token exchange, programmatic `save_memory` provenance verification,
// immediate crossClientSessionRead toggle enforcement, and HarnessProtocol cursor streaming.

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
    string? Layer1BusinessPrompt = null,
    IReadOnlyDictionary<string, string>? WhiteLabelVariables = null,
    int MaxSteps = 12);

public sealed record ForkSessionRequest(
    long? ThroughSeq = null,
    string? Title = null);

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
    string? ResultJson = null);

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
    IWorkerModelRegistry modelRegistry,
    IPromptAssemblerPort promptAssembler,
    IToolGatewayPort toolGateway,
    ICoreModelClient modelClient,
    ITokenExchangeClient tokenExchangeClient,
    TimeProvider? timeProvider = null)
{
    public const string SaveMemoryToolName = "save_memory";

    private static readonly ToolDescriptor SaveMemoryToolDescriptor = new(
        Name: SaveMemoryToolName,
        Description: "保存用户本人亲口说明的长期偏好或背景。必须提供当前会话已落盘的 role=\"user\" 消息序号 sourceSeq，且 content 必须逐字取自该条用户原文。",
        IsWriteOrSideEffect: false,
        DefaultSensitivity: SensitivityLevel.Public,
        WriteContract: null,
        IsExternalPersonalMcp: false,
        ParametersSchemaJson: """{"type":"object","required":["sourceSeq","content"],"properties":{"sourceSeq":{"type":"integer"},"content":{"type":"string"}}}""");

    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly WorkerEventBus eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    private readonly WorkerMemoryService memoryService = memoryService ?? throw new ArgumentNullException(nameof(memoryService));
    private readonly IWorkerModelRegistry modelRegistry = modelRegistry ?? throw new ArgumentNullException(nameof(modelRegistry));
    private readonly IPromptAssemblerPort promptAssembler = promptAssembler ?? throw new ArgumentNullException(nameof(promptAssembler));
    private readonly IToolGatewayPort toolGateway = toolGateway ?? throw new ArgumentNullException(nameof(toolGateway));
    private readonly ICoreModelClient modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
    private readonly ITokenExchangeClient tokenExchangeClient = tokenExchangeClient ?? throw new ArgumentNullException(nameof(tokenExchangeClient));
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

        var now = clock.GetUtcNow();
        var session = new WorkerSessionRecord(
            SessionId: $"ses_{Guid.NewGuid():N}",
            TenantId: principal.Principal.TenantId,
            OriginClientAppId: principal.Principal.ClientAppId,
            AccountId: principal.Principal.AccountId,
            ProfileId: string.IsNullOrWhiteSpace(request.ProfileId) ? "default" : request.ProfileId.Trim(),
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

        // R-4: Always read live crossClientSessionRead switch so turning it OFF takes immediate effect.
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
    /// Submits a confirmation card decision with strict tenant/account/origin-client isolation (R-1, R-2, A-3).
    /// Cross-account/cross-tenant requests return 404 without leaking whether decisionId exists.
    /// </summary>
    public async Task<ServiceOutcome<WorkerDecisionRecord>> SubmitDecisionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        string decisionId,
        SubmitDecisionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.CardApprove, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<WorkerDecisionRecord>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        var decision = await store.GetDecisionByIdAsync(decisionId, ct).ConfigureAwait(false);
        if (decision is null || !string.Equals(decision.SessionId, sessionId, StringComparison.Ordinal))
            return ServiceOutcome<WorkerDecisionRecord>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "待审确认卡不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var cardAccess = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(decision.TenantId, decision.OriginClientAppId, decision.AccountId),
            WorkerDataOp.CardApprove,
            principal.Account.Status == WorkerAccountStatus.Active,
            principal.Account.AuthGeneration,
            tenant.CrossClientSessionRead);

        if (cardAccess != WorkerDataAccessResult.Allow)
            return ServiceOutcome<WorkerDecisionRecord>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "待审确认卡不存在。");

        if (!string.Equals(decision.Status, "pending", StringComparison.Ordinal))
            return ServiceOutcome<WorkerDecisionRecord>.Fail(StatusCodes.Status409Conflict, "DECISION_ALREADY_CONSUMED", "该确认卡已处理，不可重复消费（R-2）。");

        if (request.Approved && !string.Equals(request.PayloadSha256, decision.PayloadSha256, StringComparison.Ordinal))
            return ServiceOutcome<WorkerDecisionRecord>.Fail(StatusCodes.Status409Conflict, "PAYLOAD_HASH_MISMATCH", "写操作载荷哈希与确认卡绑定哈希不一致（R-2）。");

        var nextStatus = request.Approved ? "approved" : "rejected";
        // R-2: atomic pending -> approved/rejected; the loser of a concurrent approve/reject race gets 409.
        if (!await store.UpdateDecisionStatusAsync(decisionId, "pending", nextStatus, ct).ConfigureAwait(false))
            return ServiceOutcome<WorkerDecisionRecord>.Fail(StatusCodes.Status409Conflict, "DECISION_ALREADY_CONSUMED", "该确认卡已处理，不可重复消费（R-2）。");
        var updated = decision with { Status = nextStatus };

        await store.AppendEntryAsync(
            sessionId: sessionId,
            expectedRevision: null,
            role: "system",
            kind: request.Approved ? "confirmation_approved" : "confirmation_rejected",
            content: request.Reason ?? nextStatus,
            payloadJson: JsonSerializer.Serialize(new { decisionId, approved = request.Approved, request.PayloadSha256 }, CoreDigest.Json),
            ct: ct).ConfigureAwait(false);

        return ServiceOutcome<WorkerDecisionRecord>.Ok(updated);
    }

    /// <summary>
    /// Accepts and launches a decoupled background turn (S-1, S-2, R-1, R-2, R-3, R-7, R-8).
    /// HTTP disconnect or original login ticket expiry NEVER cancels the running background turn.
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

        var requestId = string.IsNullOrWhiteSpace(request.RequestId) ? $"req_{Guid.NewGuid():N}" : request.RequestId.Trim();
        var modelAliasId = string.IsNullOrWhiteSpace(request.ModelAlias) ? WorkerModelRegistry.DefaultInternalAlias : request.ModelAlias.Trim();
        var resolvedModel = modelRegistry.Resolve(modelAliasId);
        if (resolvedModel is null)
            return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status400BadRequest, "UNKNOWN_MODEL_ALIAS", $"未知逻辑模型别名：{modelAliasId}。");

        var fingerprint = CoreDigest.ObjectSha256(new
        {
            principal.Principal.TenantId,
            principal.Principal.ClientAppId,
            principal.Principal.AccountId,
            sessionId,
            requestId,
            userText = request.UserText,
            modelAlias = resolvedModel.AliasId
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

            // R-7 §4: Egress gate before accepting turn onto target model alias.
            if (!WorkerTaintPolicy.CanEgress(startWatermark, resolvedModel.EffectiveMaxSensitivity, isExternalPersonalMcp: false))
            {
                return ServiceOutcome<SubmitTurnResponse>.Fail(
                    StatusCodes.Status403Forbidden,
                    "TAINT_BLOCKED",
                    $"当前会话敏感水位为 {startWatermark}，超出所选模型别名 {resolvedModel.AliasId} 允许上限 {resolvedModel.EffectiveMaxSensitivity}（R-7）。");
            }

            // Port 4 (R-3, R-5, R-7): Assemble 4-layer system prompt with immutable Layer 0 and non-authoritative memory fence.
            PromptAssemblyResult assembledPrompt;
            try
            {
                assembledPrompt = promptAssembler.Assemble(new PromptAssemblyInput(
                    Layer0SafetyBase: promptAssembler.ImmutableLayer0SafetyBase,
                    Layer1BusinessPrompt: request.Layer1BusinessPrompt,
                    WhiteLabelVariables: request.WhiteLabelVariables,
                    ActiveSkills: [],
                    PersonalMemoryItems: memorySelection.IncludedMemories,
                    EffectiveMaxInputBytes: resolvedModel.EffectiveMaxInputBytes,
                    TargetModelMaxSensitivity: resolvedModel.EffectiveMaxSensitivity));
            }
            catch (AgentCoreException ex)
            {
                return ServiceOutcome<SubmitTurnResponse>.Fail(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
            }

            var taskId = $"tsk_{Guid.NewGuid():N}"[..24];
            var acceptPayload = JsonSerializer.Serialize(new
            {
                userText = request.UserText,
                modelAlias = resolvedModel.AliasId,
                skippedHighSensitivityMemoryCount = memorySelection.SkippedHighSensitivityCount,
                includedMemoryCount = memorySelection.IncludedMemories.Count
            }, CoreDigest.Json);

            // Commit role="user" turn_accepted entry durably BEFORE launching background turn
            // so `save_memory` provenance verification sees the committed entry immediately.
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

            var handle = new ActiveTurnHandle(taskId, requestId, stopCts);
            activeTurns[sessionId] = handle;

            // S-2 / R-2: Decoupled background execution — HTTP request abort NEVER cancels stopCts!
            handle.RunTask = Task.Run(async () =>
            {
                try
                {
                    await ExecuteTurnBackgroundAsync(
                        principal,
                        session,
                        taskId,
                        requestId,
                        fingerprint,
                        appended.CurrentSeq,
                        resolvedModel,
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
                    SessionWatermark: startWatermark),
                StatusCodes.Status202Accepted);
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>
    /// Explicitly stops a running background turn (S-2, R-1, R-2, A-2, A-3).
    /// Only allowed from the session's origin client app.
    /// </summary>
    public async Task<ServiceOutcome<object>> StopTurnAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        CancellationToken ct = default)
    {
        var gate = await AuthorizeSessionAsync(principal, sessionId, WorkerDataOp.SessionStop, ct).ConfigureAwait(false);
        if (!gate.Succeeded)
            return ServiceOutcome<object>.Fail(gate.StatusCode, gate.ErrorCode!, gate.ErrorMessage!);

        if (!activeTurns.TryGetValue(sessionId, out var handle))
        {
            return ServiceOutcome<object>.Ok(new { sessionId, stopped = false, status = "idle" });
        }

        await handle.StopCts.CancelAsync().ConfigureAwait(false);
        if (handle.RunTask is not null)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await handle.RunTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancellation already requested; turn will record terminal stopped state.
            }
        }

        return ServiceOutcome<object>.Ok(new { sessionId, taskId = handle.TaskId, stopped = true, status = "stopped" });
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
        string taskId,
        string requestId,
        string fingerprint,
        long acceptedSeq,
        ResolvedModelAlias resolvedModel,
        SensitivityLevel watermark,
        string systemPrompt,
        int skippedHighSensitivityMemoryCount,
        List<CoreModelMessage> messages,
        int maxSteps,
        CancellationToken stopCt)
    {
        var sessionId = session.SessionId;
        var completedToolSteps = 0;

        eventBus.Publish(sessionId, "turn.started", JsonSerializer.Serialize(new
        {
            taskId,
            requestId,
            userSeq = acceptedSeq,
            modelAlias = resolvedModel.AliasId,
            skippedHighSensitivityMemoryCount,
            watermark = watermark.ToString()
        }, CoreDigest.Json));

        try
        {
            for (var step = 1; step <= maxSteps; step++)
            {
                if (stopCt.IsCancellationRequested)
                {
                    await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark).ConfigureAwait(false);
                    return;
                }

                // R-7 §4: Re-verify sensitivity watermark before EVERY outbound model call.
                if (!WorkerTaintPolicy.CanEgress(watermark, resolvedModel.EffectiveMaxSensitivity, isExternalPersonalMcp: false))
                {
                    await FinalizeFailedAsync(
                        sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark,
                        "TAINT_BLOCKED",
                        $"会话敏感水位已升至 {watermark}，超出模型别名 {resolvedModel.AliasId} 允许上限 {resolvedModel.EffectiveMaxSensitivity}（R-7）。")
                        .ConfigureAwait(false);
                    return;
                }

                var offeredTools = toolGateway.ListTools(watermark)
                    .Append(SaveMemoryToolDescriptor)
                    .ToArray();

                CoreModelResponse response;
                try
                {
                    response = await modelClient.CompleteAsync(
                        new CoreModelRequest(
                            SessionId: sessionId,
                            TaskId: taskId,
                            ModelAlias: resolvedModel.AliasId,
                            ModelMaxSensitivity: resolvedModel.EffectiveMaxSensitivity,
                            SystemPrompt: systemPrompt,
                            Messages: [..messages],
                            Tools: offeredTools),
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
                        stopCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopCt.IsCancellationRequested)
                {
                    await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark).ConfigureAwait(false);
                    return;
                }

                // Final text answer -> persist assistant_message + turn_completed and finish.
                if (response.ToolCalls.Count == 0)
                {
                    var assistantAppend = await store.AppendEntryAsync(
                        sessionId: sessionId,
                        expectedRevision: null,
                        role: "assistant",
                        kind: "assistant_message",
                        content: response.Text,
                        payloadJson: JsonSerializer.Serialize(new { text = response.Text }, CoreDigest.Json),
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
                    if (stopCt.IsCancellationRequested)
                    {
                        await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark).ConfigureAwait(false);
                        return;
                    }

                    // Built-in F-2 `save_memory` with programmatic verbatim user-message provenance verification (D-90 Q4 B).
                    if (string.Equals(call.ToolName, SaveMemoryToolName, StringComparison.Ordinal))
                    {
                        var saveOutput = await HandleSaveMemoryToolCallAsync(principal, sessionId, call).ConfigureAwait(false);
                        stepOutputs.Add((call.CallId, saveOutput));
                        continue;
                    }

                    var descriptor = toolGateway.FindTool(call.ToolName);
                    string? singleUseDelegatedToken = null;

                    // R-8 §2 / S-2 / A-2: Enterprise tools ALWAYS perform real-time single-use token exchange
                    // right before invocation — independent of the client's original login ticket!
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
                                stopCt).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (stopCt.IsCancellationRequested)
                        {
                            await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark).ConfigureAwait(false);
                            return;
                        }

                        if (!exchange.Succeeded || string.IsNullOrWhiteSpace(exchange.SingleUseToken))
                        {
                            // S-2 / R-8 §2 / A-2: Pause cleanly with REAUTH_REQUIRED preserving completed steps; NEVER use service account!
                            var message = exchange.ErrorMessage ?? "需重新登录后继续";
                            var reauthJson = JsonSerializer.Serialize(new
                            {
                                taskId,
                                requestId,
                                status = "reauth_required",
                                code = exchange.ErrorCode ?? "REAUTH_REQUIRED",
                                message,
                                failedTool = call.ToolName,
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
                        if (singleUseDelegatedToken is not null)
                        {
                            using var _ = DelegatedToolTokenScope.Enter(singleUseDelegatedToken);
                            toolResult = await toolGateway.ExecuteAsync(toolReq, stopCt).ConfigureAwait(false);
                        }
                        else
                        {
                            toolResult = await toolGateway.ExecuteAsync(toolReq, stopCt).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (stopCt.IsCancellationRequested)
                    {
                        await FinalizeStoppedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark).ConfigureAwait(false);
                        return;
                    }

                    // R-2 / A-6: Write / side-effect tools pause behind structured confirmation card (never bypassed by memory!).
                    if (toolResult.RequiresConfirmation && toolResult.ConfirmationCard is { } card)
                    {
                        await store.SaveDecisionAsync(
                            new WorkerDecisionRecord(
                                DecisionId: card.CardId,
                                SessionId: sessionId,
                                TenantId: session.TenantId,
                                OriginClientAppId: session.OriginClientAppId,
                                AccountId: session.AccountId,
                                ToolName: card.ToolName,
                                TargetRef: card.TargetRef,
                                ExpectedVersion: card.ExpectedVersion,
                                PayloadJson: card.PayloadJson,
                                PayloadSha256: card.PayloadSha256,
                                IdempotencyKey: card.IdempotencyKey,
                                Status: "pending",
                                CreatedAtUtc: clock.GetUtcNow()),
                            CancellationToken.None).ConfigureAwait(false);

                        var confirmJson = JsonSerializer.Serialize(new
                        {
                            taskId,
                            requestId,
                            status = "waiting_for_confirmation",
                            decisionId = card.CardId,
                            toolName = card.ToolName,
                            targetRef = card.TargetRef,
                            expectedVersion = card.ExpectedVersion,
                            payloadSha256 = card.PayloadSha256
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

                    // R-7 §3: Monotonically raise session watermark with fail-closed tool sensitivity.
                    watermark = WorkerTaintPolicy.SessionIngest(watermark, toolResult.EffectiveSensitivity);
                    completedToolSteps++;

                    var toolMetaJson = JsonSerializer.Serialize(new
                    {
                        toolCallId = call.CallId,
                        toolName = call.ToolName,
                        succeeded = toolResult.Succeeded,
                        errorCode = toolResult.ErrorCode,
                        sensitivity = toolResult.EffectiveSensitivity.ToString(),
                        output = toolResult.Output,
                        objectRefs = toolResult.ObjectRefs
                    }, CoreDigest.Json);

                    await store.AppendEntryAsync(
                        sessionId: sessionId,
                        expectedRevision: null,
                        role: "tool",
                        kind: "tool_result",
                        content: toolResult.Output,
                        payloadJson: toolMetaJson,
                        taskId: taskId,
                        metadataJson: toolMetaJson,
                        raiseWatermark: watermark,
                        ct: CancellationToken.None).ConfigureAwait(false);

                    eventBus.Publish(sessionId, "turn.tool", JsonSerializer.Serialize(new
                    {
                        taskId,
                        step,
                        toolCallId = call.CallId,
                        toolName = call.ToolName,
                        succeeded = toolResult.Succeeded,
                        errorCode = toolResult.ErrorCode,
                        sensitivity = toolResult.EffectiveSensitivity.ToString()
                    }, CoreDigest.Json));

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
            await FinalizeFailedAsync(sessionId, taskId, requestId, fingerprint, acceptedSeq, watermark, "TURN_FAILED", ex.Message)
                .ConfigureAwait(false);
        }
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
        SensitivityLevel watermark)
    {
        var payload = JsonSerializer.Serialize(new
        {
            taskId,
            requestId,
            status = "stopped",
            reason = "explicit_stop"
        }, CoreDigest.Json);

        await store.AppendEntryAsync(
            sessionId: sessionId,
            expectedRevision: null,
            role: "system",
            kind: "turn_stopped",
            content: "explicit_stop",
            payloadJson: payload,
            taskId: taskId,
            raiseWatermark: watermark,
            ct: CancellationToken.None).ConfigureAwait(false);

        await store.UpsertRequestReceiptAsync(
            new WorkerRequestReceiptRecord(
                sessionId, requestId, fingerprint, taskId, acceptedSeq, "stopped", payload, clock.GetUtcNow()),
            CancellationToken.None).ConfigureAwait(false);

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

        eventBus.Publish(sessionId, "turn.failed", payload);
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

        // R-4: Always read live crossClientSessionRead and live account status/authGeneration.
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

        // R-1 §3–§4, A-3:
        // - Foreign tenant or foreign account: ALWAYS 404 NOT_FOUND (zero existence leak).
        // - Same account cross-client when switch is OFF: 404 NOT_FOUND (zero existence leak).
        // - Same account cross-client when switch is ON attempting any mutation: 403 CROSS_CLIENT_READ_ONLY.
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

    private sealed class ActiveTurnHandle(string taskId, string requestId, CancellationTokenSource stopCts)
    {
        public string TaskId { get; } = taskId;
        public string RequestId { get; } = requestId;
        public CancellationTokenSource StopCts { get; } = stopCts;
        public Task? RunTask { get; set; }
    }
}
