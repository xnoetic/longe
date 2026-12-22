using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Mcp;

// F-4, D-88, D-90 Q1, R-2 §3–§4, R-7, R-8 §2, R-9 §3, S-10, S-11, A-11, A-12, A-13a.
// Structured Confirmation Card engine for enterprise write / side-effect tools:
// - NO auto-approve tier; every write pauses on a version + SHA-256 + idempotencyKey bound card.
// - Reject -> 0 enterprise writes; tampered payloadSha256 -> 409 PAYLOAD_HASH_MISMATCH (0 writes).
// - Enterprise 409 VERSION_CONFLICT -> voids old card & automatically re-issues fresh card bound to currentVersion
//   (rebinding expectedVersion inside the payload + SHA-256); no currentVersion -> no re-issue.
// - Tools with requiresExpectedVersion never get a card without one (self-heal error to the model).
// - Approve/reject consume a card through an atomic pending -> executing|rejected claim (exactly one winner).
// - After the claim and again right before the wire, the live account/AuthGeneration/tool are re-checked;
//   a suspend/offboard landing in between voids the never-sent card (ZERO enterprise writes, R-9).
// - Account suspend/offboard while write is already dispatched on the wire -> marks card `unknown`,
//   reports in reconciliation receipt, and settles late HTTP response strictly via
//   WorkerLifecyclePolicy.HandleLateWriteCallback -> AuditOnly (NEVER resumes turn or starts new calls!).

public sealed record ConfirmationDecisionOutcomeView(
    WorkerDecisionRecord Decision,
    string Outcome,
    string? Output = null,
    SensitivityLevel? EffectiveSensitivity = null,
    IReadOnlyList<VerifiableObjectRef>? ObjectRefs = null,
    WorkerDecisionRecord? ReissuedDecision = null,
    string? CurrentVersion = null);

public sealed class WorkerConfirmationCardService(
    IWorkerStore store,
    WorkerEventBus eventBus,
    EnterpriseMcpGateway mcpGateway,
    ITokenExchangeClient tokenExchangeClient,
    TimeProvider? timeProvider = null)
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly WorkerEventBus eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    private readonly EnterpriseMcpGateway mcpGateway = mcpGateway ?? throw new ArgumentNullException(nameof(mcpGateway));
    private readonly ITokenExchangeClient tokenExchangeClient = tokenExchangeClient ?? throw new ArgumentNullException(nameof(tokenExchangeClient));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    private readonly ConcurrentDictionary<string, InFlightWriteEntry> inFlightWrites = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates and persists a pending structured confirmation card for an enterprise write tool call (R-2 §3–§4).
    /// </summary>
    public async Task<ServiceOutcome<WorkerDecisionRecord>> CreatePendingCardAsync(
        WorkerSessionRecord session,
        long authGeneration,
        WorkerEnterpriseMcpToolRecord tool,
        string argumentsJson,
        string taskId,
        string toolCallId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tool);

        var (targetRef, expectedVersion) = ExtractTargetAndVersion(argumentsJson, tool.ToolName);

        // R-2 §3, A-11: A tool registered with requiresExpectedVersion never gets a card without a bound version —
        // the model receives a self-heal error and must re-read the object before proposing the write again.
        if (tool.RequiresExpectedVersion && string.IsNullOrWhiteSpace(expectedVersion))
        {
            return ServiceOutcome<WorkerDecisionRecord>.Fail(
                StatusCodes.Status400BadRequest,
                "EXPECTED_VERSION_REQUIRED",
                $"错误：企业写工具 {tool.ToolName} 要求参数 expectedVersion（字符串），请先读取目标对象的当前版本后重新提交（R-2）。");
        }

        var payloadSha256 = CoreDigest.CanonicalJsonSha256(argumentsJson);
        var idempotencyKey = CoreDigest.ObjectSha256(new
        {
            session.SessionId,
            taskId,
            toolCallId,
            tool.ToolName,
            payloadSha256
        })[..32];

        var decisionId = $"dec_{CoreDigest.ObjectSha256(new { session.SessionId, taskId, toolCallId, tool.ToolName, expectedVersion, payloadSha256, idempotencyKey })[..24]}";
        var now = clock.GetUtcNow();

        var record = new WorkerDecisionRecord(
            DecisionId: decisionId,
            SessionId: session.SessionId,
            TenantId: session.TenantId,
            OriginClientAppId: session.OriginClientAppId,
            AccountId: session.AccountId,
            ToolName: tool.ToolName,
            TargetRef: targetRef,
            ExpectedVersion: expectedVersion,
            PayloadJson: argumentsJson,
            PayloadSha256: payloadSha256,
            IdempotencyKey: idempotencyKey,
            Status: "pending",
            CreatedAtUtc: now,
            AuthGeneration: authGeneration,
            LateResultJson: null,
            UpdatedAtUtc: now);

        return ServiceOutcome<WorkerDecisionRecord>.Ok(await store.SaveDecisionAsync(record, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Processes owner approval or rejection of a pending confirmation card (R-1, R-2, R-7, R-8, R-9, A-11, A-12, A-13a).
    /// </summary>
    public async Task<ServiceOutcome<ConfirmationDecisionOutcomeView>> SubmitDecisionAsync(
        AuthenticatedDataPrincipal principal,
        string sessionId,
        string decisionId,
        SubmitDecisionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(request);

        var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null)
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "会话不存在。");

        var tenant = await store.EnsureTenantAsync(principal.Principal.TenantId, false, ct).ConfigureAwait(false);
        var liveAccount = await store.GetAccountAsync(principal.Principal.TenantId, principal.Principal.AccountId, ct).ConfigureAwait(false);
        if (liveAccount is null)
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(StatusCodes.Status401Unauthorized, "ACCOUNT_INACTIVE", "账号不存在或已停用。");

        var lifecycleRec = new WorkerAccountRecord(liveAccount.Status, liveAccount.AuthGeneration, liveAccount.DataRetained);
        if (!WorkerLifecyclePolicy.CanDispatch(lifecycleRec, principal.Principal.AuthGeneration, WorkerRuntimeOp.ApproveCard))
        {
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status401Unauthorized,
                "ACCOUNT_INACTIVE_OR_STALE_GEN",
                "账号当前不可执行审批或令牌代次已失效（R-9）。");
        }

        var sessionAccess = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(session.TenantId, session.OriginClientAppId, session.AccountId),
            WorkerDataOp.CardApprove,
            liveAccount.Status == WorkerAccountStatus.Active,
            liveAccount.AuthGeneration,
            tenant.CrossClientSessionRead);

        if (sessionAccess != WorkerDataAccessResult.Allow)
        {
            var isCrossClient =
                string.Equals(principal.Principal.TenantId, session.TenantId, StringComparison.Ordinal) &&
                string.Equals(principal.Principal.AccountId, session.AccountId, StringComparison.Ordinal) &&
                !string.Equals(principal.Principal.ClientAppId, session.OriginClientAppId, StringComparison.Ordinal);

            if (isCrossClient && tenant.CrossClientSessionRead)
            {
                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                    StatusCodes.Status403Forbidden,
                    "CROSS_CLIENT_READ_ONLY",
                    "跨客户端只读会话禁止批准确认卡（R-1、D-90 Q2）。");
            }

            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "会话不存在。");
        }

        var decision = await store.GetDecisionByIdAsync(decisionId, ct).ConfigureAwait(false);
        if (decision is null || !string.Equals(decision.SessionId, sessionId, StringComparison.Ordinal))
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "待审确认卡不存在。");

        var cardAccess = WorkerIsolationPolicy.CheckDataAccess(
            principal.Principal,
            new WorkerTargetResource(decision.TenantId, decision.OriginClientAppId, decision.AccountId),
            WorkerDataOp.CardApprove,
            liveAccount.Status == WorkerAccountStatus.Active,
            liveAccount.AuthGeneration,
            tenant.CrossClientSessionRead);

        if (cardAccess != WorkerDataAccessResult.Allow)
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "待审确认卡不存在。");

        // R-9 §1 / A-13a: Cards issued before a suspend/restore cycle (older AuthGeneration) stay permanently rejected!
        if (decision.AuthGeneration != liveAccount.AuthGeneration)
        {
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status409Conflict,
                "STALE_CARD_AUTH_GENERATION",
                "该确认卡签发于账号停用前的旧主体代次，已永久失效（R-9）。");
        }

        if (!string.Equals(decision.Status, "pending", StringComparison.Ordinal))
        {
            var code = string.Equals(decision.Status, "voided", StringComparison.Ordinal)
                ? "DECISION_VOIDED"
                : "DECISION_ALREADY_CONSUMED";
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status409Conflict,
                code,
                $"该确认卡状态为 {decision.Status}，不可重复消费（R-2、R-9）。");
        }

        // R-2 §3 / A-11: Reject -> 0 enterprise writes!
        if (!request.Approved)
        {
            // R-2 §3: atomic claim — a concurrent approve/reject cannot both consume the same card.
            if (!await store.TryTransitionDecisionStatusAsync(decisionId, PendingOnly, "rejected", ct).ConfigureAwait(false))
                return await AlreadyConsumedAsync(decisionId, ct).ConfigureAwait(false);
            var rejected = decision with { Status = "rejected", UpdatedAtUtc = clock.GetUtcNow() };

            var rejJson = JsonSerializer.Serialize(new
            {
                decisionId,
                toolName = decision.ToolName,
                approved = false,
                reason = request.Reason
            }, CoreDigest.Json);

            await store.AppendEntryAsync(
                sessionId: sessionId,
                expectedRevision: null,
                role: "system",
                kind: "confirmation_rejected",
                content: request.Reason ?? "rejected",
                payloadJson: rejJson,
                ct: ct).ConfigureAwait(false);

            eventBus.Publish(sessionId, "decision.rejected", rejJson);
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                new ConfirmationDecisionOutcomeView(rejected, "rejected"));
        }

        // R-2 §3 / A-11: Strict payload SHA-256 tamper check — mismatch => 409, ZERO writes!
        if (!string.Equals(request.PayloadSha256, decision.PayloadSha256, StringComparison.Ordinal))
        {
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status409Conflict,
                "PAYLOAD_HASH_MISMATCH",
                "写操作载荷哈希与确认卡绑定哈希不一致，已拒绝执行（R-2）。");
        }

        // Check whether this decision maps to a tenant-registered Enterprise Controlled MCP write tool.
        var mcpTool = await mcpGateway.GetToolAsync(decision.TenantId, decision.ToolName, ct).ConfigureAwait(false);
        if (mcpTool is null)
        {
            // Non-MCP decision (preserves PR 3 behavior for local/seeded decisions).
            if (!await store.TryTransitionDecisionStatusAsync(decisionId, PendingOnly, "approved", ct).ConfigureAwait(false))
                return await AlreadyConsumedAsync(decisionId, ct).ConfigureAwait(false);
            var approved = decision with { Status = "approved", UpdatedAtUtc = clock.GetUtcNow() };
            await store.AppendEntryAsync(
                sessionId: sessionId,
                expectedRevision: null,
                role: "system",
                kind: "confirmation_approved",
                content: request.Reason ?? "approved",
                payloadJson: JsonSerializer.Serialize(new { decisionId, approved = true, request.PayloadSha256 }, CoreDigest.Json),
                ct: ct).ConfigureAwait(false);
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                new ConfirmationDecisionOutcomeView(approved, "approved"));
        }

        if (!mcpTool.Enabled)
        {
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status403Forbidden,
                "TOOL_DISABLED",
                $"企业工具 {mcpTool.ToolName} 已停用，拒绝执行写入（R-4）。");
        }

        if (!WorkerLifecyclePolicy.CanDispatch(lifecycleRec, principal.Principal.AuthGeneration, WorkerRuntimeOp.ToolWrite))
        {
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status401Unauthorized,
                "ACCOUNT_INACTIVE",
                "账号不可执行写入操作（R-9）。");
        }

        // R-2 §3, R-9 §3: Atomic claim pending -> executing. Exactly one concurrent approval wins; the rest get 409
        // and never reach token exchange or the enterprise endpoint.
        if (!await store.TryTransitionDecisionStatusAsync(decisionId, PendingOnly, "executing", ct).ConfigureAwait(false))
            return await AlreadyConsumedAsync(decisionId, ct).ConfigureAwait(false);
        var executingDecision = decision with { Status = "executing", UpdatedAtUtc = clock.GetUtcNow() };

        // R-9 §3: Register the claimed write BEFORE any await so a concurrent suspend/offboard can interrupt it.
        var callerInterruptCts = new CancellationTokenSource();
        var wireCompletion = new TaskCompletionSource<ServiceOutcome<ConfirmationDecisionOutcomeView>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new InFlightWriteEntry(
            decision.TenantId,
            decision.AccountId,
            decisionId,
            callerInterruptCts,
            wireCompletion.Task);
        inFlightWrites[decisionId] = entry;

        var dispatched = false;
        try
        {
            // R-9: Re-read the live account after the claim — a suspend that landed before registration is seen here.
            var postClaim = await RecheckBeforeDispatchAsync(principal, decision, callerInterruptCts.Token, ct).ConfigureAwait(false);
            if (postClaim is not null)
                return postClaim;

            // R-8 §2: Real-time single-use enterprise token exchange right before executing approved write!
            TokenExchangeResult exchange;
            using (var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(ct, callerInterruptCts.Token))
            {
                try
                {
                    exchange = await tokenExchangeClient.ExchangeAsync(
                        new TokenExchangeRequest(
                            TenantId: principal.Principal.TenantId,
                            AccountId: principal.Principal.AccountId,
                            AuthGeneration: principal.Principal.AuthGeneration,
                            TargetTool: mcpTool.ToolName,
                            Purpose: TokenExchangePurpose.Interactive,
                            RoutineId: null),
                        exchangeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (callerInterruptCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    return await VoidUndispatchedAsync(decision, "account_inactive_during_token_exchange").ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await ReleaseClaimAsync(decision).ConfigureAwait(false);
                    throw;
                }
            }

            if (!exchange.Succeeded || string.IsNullOrWhiteSpace(exchange.SingleUseToken))
            {
                // Nothing was sent: hand the card back (pending) so the owner can retry after re-login.
                await ReleaseClaimAsync(decision).ConfigureAwait(false);
                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                    StatusCodes.Status403Forbidden,
                    exchange.ErrorCode ?? "REAUTH_REQUIRED",
                    exchange.ErrorMessage ?? "需重新登录后继续");
            }

            // R-9, R-4 §2: Re-check account, generation and tool right before the wire — suspension, offboarding or
            // tool disable during the (async) exchange voids the card with ZERO enterprise writes.
            var preWire = await RecheckBeforeDispatchAsync(principal, decision, callerInterruptCts.Token, ct).ConfigureAwait(false);
            if (preWire is not null)
                return preWire;

            var liveTool = await mcpGateway.GetToolAsync(decision.TenantId, decision.ToolName, ct).ConfigureAwait(false);
            if (liveTool is null || !liveTool.Enabled)
            {
                await VoidUndispatchedAsync(decision, "tool_disabled_before_dispatch").ConfigureAwait(false);
                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                    StatusCodes.Status403Forbidden,
                    "TOOL_DISABLED",
                    $"企业工具 {decision.ToolName} 已停用，确认卡已作废，未发出写入（R-4）。");
            }

            var singleUseToken = exchange.SingleUseToken;
            dispatched = true;

            // Dispatch on the wire with CancellationToken.None so if Suspend/Offboard arrives mid-flight,
            // the already-sent enterprise HTTP response STILL lands and settles strictly as AuditOnly (R-9 §3, A-13a)!
            _ = Task.Run(async () =>
            {
                try
                {
                    var httpResp = await mcpGateway.DispatchApprovedWriteAsync(
                        liveTool, executingDecision, singleUseToken, CancellationToken.None).ConfigureAwait(false);

                    var outcome = await SettleWriteResponseAsync(liveTool, executingDecision, httpResp).ConfigureAwait(false);
                    wireCompletion.TrySetResult(outcome);
                }
                catch (Exception ex)
                {
                    var failedResp = new EnterpriseMcpHttpResponse(
                        Succeeded: false,
                        HttpStatusCode: StatusCodes.Status502BadGateway,
                        Output: $"企业 MCP 写入回调异常：{ex.Message}",
                        ErrorCode: "ENTERPRISE_MCP_TRANSPORT_ERROR");
                    var outcome = await SettleWriteResponseAsync(liveTool, executingDecision, failedResp).ConfigureAwait(false);
                    wireCompletion.TrySetResult(outcome);
                }
                finally
                {
                    inFlightWrites.TryRemove(new KeyValuePair<string, InFlightWriteEntry>(decisionId, entry));
                }
            }, CancellationToken.None);

            using var linkedCaller = CancellationTokenSource.CreateLinkedTokenSource(ct, callerInterruptCts.Token);
            try
            {
                return await wireCompletion.Task.WaitAsync(linkedCaller.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callerInterruptCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Account was suspended or offboarded while the write was already in flight!
                var latest = await store.GetDecisionByIdAsync(decisionId, CancellationToken.None).ConfigureAwait(false)
                    ?? executingDecision with { Status = "unknown" };
                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                    StatusCodes.Status409Conflict,
                    "WRITE_OUTCOME_UNKNOWN",
                    $"写操作已发出（idempotencyKey={latest.IdempotencyKey}），账号已停用/离职，结果将仅更新审计对账项（R-9）。");
            }
        }
        finally
        {
            if (!dispatched)
                inFlightWrites.TryRemove(new KeyValuePair<string, InFlightWriteEntry>(decisionId, entry));
            // Interrupt may race with disposal; InterruptInFlightWritesForAccount tolerates ObjectDisposedException.
            callerInterruptCts.Dispose();
        }
    }

    private static readonly string[] PendingOnly = ["pending"];

    private async Task<ServiceOutcome<ConfirmationDecisionOutcomeView>> AlreadyConsumedAsync(string decisionId, CancellationToken ct)
    {
        var latest = await store.GetDecisionByIdAsync(decisionId, ct).ConfigureAwait(false);
        var status = latest?.Status ?? "unknown";
        var code = string.Equals(status, "voided", StringComparison.Ordinal) ? "DECISION_VOIDED" : "DECISION_ALREADY_CONSUMED";
        return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
            StatusCodes.Status409Conflict,
            code,
            $"该确认卡状态为 {status}，不可重复消费（R-2、R-9）。");
    }

    /// <summary>
    /// R-9: Re-reads the live account and re-evaluates <see cref="WorkerLifecyclePolicy.CanDispatch"/> plus the card's
    /// AuthGeneration. On failure the claimed (never-sent) card is voided and an error outcome is returned.
    /// </summary>
    private async Task<ServiceOutcome<ConfirmationDecisionOutcomeView>?> RecheckBeforeDispatchAsync(
        AuthenticatedDataPrincipal principal,
        WorkerDecisionRecord decision,
        CancellationToken interruptToken,
        CancellationToken ct)
    {
        var live = await store.GetAccountAsync(decision.TenantId, decision.AccountId, ct).ConfigureAwait(false);
        var allowed = !interruptToken.IsCancellationRequested &&
                      live is not null &&
                      live.AuthGeneration == decision.AuthGeneration &&
                      WorkerLifecyclePolicy.CanDispatch(
                          new WorkerAccountRecord(live.Status, live.AuthGeneration, live.DataRetained),
                          principal.Principal.AuthGeneration,
                          WorkerRuntimeOp.ToolWrite);
        if (allowed)
            return null;

        return await VoidUndispatchedAsync(decision, "account_inactive_before_dispatch").ConfigureAwait(false);
    }

    /// <summary>
    /// R-9 §3: The card was claimed but nothing reached the enterprise endpoint. Settle it as `voided`
    /// (also when a concurrent suspend already marked it `unknown`) and record a redacted audit entry.
    /// </summary>
    private async Task<ServiceOutcome<ConfirmationDecisionOutcomeView>> VoidUndispatchedAsync(
        WorkerDecisionRecord decision,
        string reason)
    {
        await store.TryTransitionDecisionStatusAsync(
            decision.DecisionId, ClaimedStatuses, "voided", CancellationToken.None).ConfigureAwait(false);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: decision.TenantId,
            ActorKind: "system",
            ActorId: "lifecycle-reconciler",
            Action: "write.voided_before_dispatch",
            TargetRef: decision.TargetRef,
            Outcome: "not_sent",
            DetailsJson: JsonSerializer.Serialize(new
            {
                decisionId = decision.DecisionId,
                toolName = decision.ToolName,
                targetRef = decision.TargetRef,
                idempotencyKey = decision.IdempotencyKey,
                reason
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

        return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
            StatusCodes.Status401Unauthorized,
            "ACCOUNT_INACTIVE",
            "账号已停用、离职或令牌代次已失效，确认卡已作废，未发出任何企业写入（R-9）。");
    }

    private static readonly string[] ClaimedStatuses = ["executing", "unknown"];

    /// <summary>Hands a claimed-but-unsent card back to `pending` (only if no suspend has re-classified it).</summary>
    private async Task ReleaseClaimAsync(WorkerDecisionRecord decision)
    {
        if (await store.TryTransitionDecisionStatusAsync(decision.DecisionId, ["executing"], "pending", CancellationToken.None).ConfigureAwait(false))
            return;
        // A suspend/offboard marked it `unknown` meanwhile — but nothing was sent, so void it.
        await store.TryTransitionDecisionStatusAsync(decision.DecisionId, ["unknown"], "voided", CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// R-9 §3, A-13a: Called during account Suspend/Offboard to unblock caller waits while keeping
    /// the wire callback alive for AuditOnly settlement.
    /// </summary>
    public int InterruptInFlightWritesForAccount(string tenantId, string accountId)
    {
        var count = 0;
        foreach (var entry in inFlightWrites.Values)
        {
            if (string.Equals(entry.TenantId, tenantId, StringComparison.Ordinal) &&
                string.Equals(entry.AccountId, accountId, StringComparison.Ordinal))
            {
                try
                {
                    entry.CallerInterruptCts.Cancel();
                    count++;
                }
                catch (ObjectDisposedException)
                {
                    // Settled concurrently.
                }
            }
        }
        return count;
    }

    private async Task<ServiceOutcome<ConfirmationDecisionOutcomeView>> SettleWriteResponseAsync(
        WorkerEnterpriseMcpToolRecord tool,
        WorkerDecisionRecord decision,
        EnterpriseMcpHttpResponse httpResp)
    {
        // R-9 §3: Re-read LIVE account status & AuthGeneration and evaluate deterministic Lean decision!
        var liveAccount = await store.GetAccountAsync(decision.TenantId, decision.AccountId, CancellationToken.None).ConfigureAwait(false);
        var liveRec = liveAccount is null
            ? new WorkerAccountRecord(WorkerAccountStatus.Offboarded, decision.AuthGeneration + 1, DataRetained: false)
            : new WorkerAccountRecord(liveAccount.Status, liveAccount.AuthGeneration, liveAccount.DataRetained);

        var callbackOutcome = WorkerLifecyclePolicy.HandleLateWriteCallback(liveRec, decision.AuthGeneration);

        if (callbackOutcome == WorkerLateCallbackOutcome.AuditOnly)
        {
            // R-9 §3, A-13a: STRICTLY AuditOnly! Update decision final observed state & audit log ONLY;
            // NEVER write session entries, NEVER resume turn, NEVER trigger any new model or tool calls!
            var observed = httpResp.Succeeded
                ? "committed"
                : httpResp.VersionConflict ? "version_conflict" : "failed";
            var lateStatus = $"late_{observed}";
            var lateJson = JsonSerializer.Serialize(new
            {
                decisionId = decision.DecisionId,
                toolName = decision.ToolName,
                targetRef = decision.TargetRef,
                idempotencyKey = decision.IdempotencyKey,
                observedOutcome = observed,
                httpStatusCode = httpResp.HttpStatusCode,
                errorCode = httpResp.ErrorCode
            }, CoreDigest.Json);

            await store.UpdateDecisionOutcomeAsync(decision.DecisionId, lateStatus, lateJson, CancellationToken.None).ConfigureAwait(false);
            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: decision.TenantId,
                ActorKind: "system",
                ActorId: "lifecycle-reconciler",
                Action: "write.late_callback_reconciled",
                TargetRef: decision.TargetRef,
                Outcome: observed,
                DetailsJson: lateJson,
                CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status409Conflict,
                "LATE_CALLBACK_AUDIT_ONLY",
                $"写操作迟到回执已按仅审计终态记录（{observed}），未恢复回合（R-9）。");
        }

        // --- Active account at exact generation: normal ContinueTurn settlement ---

        // R-8 / A-11: Redirect blocked
        if (httpResp.RedirectBlocked)
        {
            await store.UpdateDecisionStatusAsync(decision.DecisionId, "failed", CancellationToken.None).ConfigureAwait(false);
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status502BadGateway,
                "REDIRECT_FORBIDDEN",
                httpResp.Output);
        }

        // R-8 §2 / A-12: Enterprise 403 Forbidden propagated verbatim (0 retries, no service account)
        if (httpResp.EnterpriseForbidden)
        {
            await store.UpdateDecisionStatusAsync(decision.DecisionId, "failed", CancellationToken.None).ConfigureAwait(false);
            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: decision.TenantId,
                ActorKind: "account",
                ActorId: decision.AccountId,
                Action: "enterprise_mcp.write",
                TargetRef: decision.TargetRef,
                Outcome: "enterprise_forbidden",
                DetailsJson: JsonSerializer.Serialize(new { decision.DecisionId, decision.ToolName, httpStatus = 403, errorCode = httpResp.ErrorCode }, CoreDigest.Json),
                CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                StatusCodes.Status403Forbidden,
                httpResp.ErrorCode ?? "ENTERPRISE_FORBIDDEN",
                httpResp.Output);
        }

        // R-2 §4 / S-10 / A-11: Enterprise 409 VERSION_CONFLICT -> void old card and re-issue new pending card bound to currentVersion!
        if (httpResp.VersionConflict)
        {
            await store.UpdateDecisionStatusAsync(decision.DecisionId, "version_conflict", CancellationToken.None).ConfigureAwait(false);
            var oldVoided = decision with { Status = "version_conflict", UpdatedAtUtc = clock.GetUtcNow() };

            var freshVersion = httpResp.LatestObjectVersion;

            // R-2 §4, A-11: The re-issued card must bind the NEW version inside the payload itself (and its hash);
            // without a usable current version from the enterprise, stop — never re-issue a card carrying the stale version.
            var freshPayloadJson = string.IsNullOrWhiteSpace(freshVersion)
                ? null
                : RebindExpectedVersion(decision.PayloadJson, freshVersion);
            if (freshPayloadJson is null)
            {
                var stopJson = JsonSerializer.Serialize(new
                {
                    status = "version_conflict",
                    voidedDecisionId = decision.DecisionId,
                    toolName = decision.ToolName,
                    targetRef = decision.TargetRef,
                    reissued = false
                }, CoreDigest.Json);

                await store.AppendEntryAsync(
                    sessionId: decision.SessionId,
                    expectedRevision: null,
                    role: "system",
                    kind: "confirmation_version_conflict",
                    content: $"版本冲突，已作废旧卡 {decision.DecisionId}；企业端未返回可用的最新版本，未重新出卡。",
                    payloadJson: stopJson,
                    ct: CancellationToken.None).ConfigureAwait(false);

                eventBus.Publish(decision.SessionId, "decision.versionConflict", stopJson);

                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                    new ConfirmationDecisionOutcomeView(
                        Decision: oldVoided,
                        Outcome: "version_conflict",
                        Output: httpResp.Output),
                    StatusCodes.Status409Conflict);
            }

            var freshPayloadSha256 = CoreDigest.CanonicalJsonSha256(freshPayloadJson);
            var freshIdempotencyKey = CoreDigest.ObjectSha256(new
            {
                decision.SessionId,
                decision.DecisionId,
                decision.ToolName,
                PayloadSha256 = freshPayloadSha256,
                version = freshVersion
            })[..32];

            var freshDecisionId = $"dec_{CoreDigest.ObjectSha256(new { decision.DecisionId, freshVersion, freshIdempotencyKey })[..24]}";
            var now = clock.GetUtcNow();
            var reissued = new WorkerDecisionRecord(
                DecisionId: freshDecisionId,
                SessionId: decision.SessionId,
                TenantId: decision.TenantId,
                OriginClientAppId: decision.OriginClientAppId,
                AccountId: decision.AccountId,
                ToolName: decision.ToolName,
                TargetRef: httpResp.TargetRef ?? decision.TargetRef,
                ExpectedVersion: freshVersion,
                PayloadJson: freshPayloadJson,
                PayloadSha256: freshPayloadSha256,
                IdempotencyKey: freshIdempotencyKey,
                Status: "pending",
                CreatedAtUtc: now,
                AuthGeneration: decision.AuthGeneration,
                LateResultJson: null,
                UpdatedAtUtc: now);

            await store.SaveDecisionAsync(reissued, CancellationToken.None).ConfigureAwait(false);

            var reissuePayload = JsonSerializer.Serialize(new
            {
                status = "waiting_for_confirmation",
                reason = "version_conflict",
                voidedDecisionId = decision.DecisionId,
                decisionId = reissued.DecisionId,
                toolName = reissued.ToolName,
                targetRef = reissued.TargetRef,
                expectedVersion = reissued.ExpectedVersion,
                payloadSha256 = reissued.PayloadSha256,
                idempotencyKey = reissued.IdempotencyKey
            }, CoreDigest.Json);

            await store.AppendEntryAsync(
                sessionId: decision.SessionId,
                expectedRevision: null,
                role: "system",
                kind: "confirmation_reissued",
                content: $"版本冲突，已作废旧卡 {decision.DecisionId} 并按最新版本 {freshVersion} 重新出卡 {reissued.DecisionId}。",
                payloadJson: reissuePayload,
                ct: CancellationToken.None).ConfigureAwait(false);

            eventBus.Publish(decision.SessionId, "turn.confirmationRequired", reissuePayload);

            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                new ConfirmationDecisionOutcomeView(
                    Decision: oldVoided,
                    Outcome: "version_conflict",
                    Output: httpResp.Output,
                    ReissuedDecision: reissued,
                    CurrentVersion: freshVersion),
                StatusCodes.Status409Conflict);
        }

        if (!httpResp.Succeeded)
        {
            await store.UpdateDecisionStatusAsync(decision.DecisionId, "failed", CancellationToken.None).ConfigureAwait(false);
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                httpResp.HttpStatusCode >= 400 ? httpResp.HttpStatusCode : StatusCodes.Status502BadGateway,
                httpResp.ErrorCode ?? "ENTERPRISE_WRITE_FAILED",
                httpResp.Output);
        }

        // Succeeded! Classify sensitivity fail-closed (R-7 §2) and monotonically raise session watermark!
        var effectiveSensitivity = WorkerTaintPolicy.ClassifyRawToolOutputTag(tool.DefaultSensitivity, httpResp.RawSensitivityTag);
        var resultJson = JsonSerializer.Serialize(new
        {
            decisionId = decision.DecisionId,
            toolName = decision.ToolName,
            targetRef = decision.TargetRef,
            expectedVersion = decision.ExpectedVersion,
            idempotencyKey = decision.IdempotencyKey,
            output = httpResp.Output,
            sensitivity = effectiveSensitivity.ToString(),
            objectRefs = httpResp.ObjectRefs ?? []
        }, CoreDigest.Json);

        await store.UpdateDecisionOutcomeAsync(decision.DecisionId, "completed", resultJson, CancellationToken.None).ConfigureAwait(false);
        var completed = decision with { Status = "completed", LateResultJson = resultJson, UpdatedAtUtc = clock.GetUtcNow() };

        await store.AppendEntryAsync(
            sessionId: decision.SessionId,
            expectedRevision: null,
            role: "tool",
            kind: "tool_result",
            content: httpResp.Output,
            payloadJson: resultJson,
            metadataJson: resultJson,
            raiseWatermark: effectiveSensitivity,
            ct: CancellationToken.None).ConfigureAwait(false);

        await store.AppendEntryAsync(
            sessionId: decision.SessionId,
            expectedRevision: null,
            role: "system",
            kind: "confirmation_completed",
            content: "completed",
            payloadJson: resultJson,
            raiseWatermark: effectiveSensitivity,
            ct: CancellationToken.None).ConfigureAwait(false);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: decision.TenantId,
            ActorKind: "account",
            ActorId: decision.AccountId,
            Action: "enterprise_mcp.write",
            TargetRef: decision.TargetRef,
            Outcome: "completed",
            DetailsJson: JsonSerializer.Serialize(new
            {
                decision.DecisionId,
                decision.ToolName,
                decision.TargetRef,
                decision.ExpectedVersion,
                decision.IdempotencyKey,
                effectiveSensitivity = effectiveSensitivity.ToString()
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

        eventBus.Publish(decision.SessionId, "decision.completed", resultJson);

        return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
            new ConfirmationDecisionOutcomeView(
                Decision: completed,
                Outcome: "completed",
                Output: httpResp.Output,
                EffectiveSensitivity: effectiveSensitivity,
                ObjectRefs: httpResp.ObjectRefs ?? []));
    }

    /// <summary>
    /// R-2 §4: Rewrites `expectedVersion` in the bound payload to the enterprise's current version.
    /// Returns null when the payload is not a JSON object (no safe place to bind a version).
    /// </summary>
    internal static string? RebindExpectedVersion(string payloadJson, string freshVersion)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(payloadJson) is not System.Text.Json.Nodes.JsonObject obj)
                return null;
            obj["expectedVersion"] = freshVersion;
            return obj.ToJsonString(CoreDigest.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (string TargetRef, string? ExpectedVersion) ExtractTargetAndVersion(string argumentsJson, string fallbackToolName)
    {
        var targetRef = fallbackToolName;
        string? expectedVersion = null;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("targetRef", out var tref) && tref.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tref.GetString()))
                    targetRef = tref.GetString()!;
                else if (doc.RootElement.TryGetProperty("targetId", out var tid) && tid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tid.GetString()))
                    targetRef = tid.GetString()!;

                if (doc.RootElement.TryGetProperty("expectedVersion", out var ver) && ver.ValueKind == JsonValueKind.String)
                    expectedVersion = ver.GetString();
            }
        }
        catch (JsonException)
        {
            // Keep fallbacks.
        }
        return (targetRef, expectedVersion);
    }

    private sealed record InFlightWriteEntry(
        string TenantId,
        string AccountId,
        string DecisionId,
        CancellationTokenSource CallerInterruptCts,
        Task WireTask);
}
