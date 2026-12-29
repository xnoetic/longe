using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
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
// - After the claim and again right before the wire, the live account/AuthGeneration, tool and session Profile are
//   re-checked; a suspend/offboard or a tightened tool list voids the never-sent card (ZERO enterprise writes, R-4, R-9).
// - A failure before the wire hands the card back. After the wire only a definite rejection is `failed`; lost, timed-out
//   or ambiguous answers are `unknown`, audited for reconciliation, and never repeatable.
// - Cards still `executing` when the service starts belong to a dead process and become `unknown` (04-protocol).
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
    string? CurrentVersion = null,
    long? FinalSeq = null);

public sealed class WorkerConfirmationCardService(
    IWorkerStore store,
    WorkerEventBus eventBus,
    EnterpriseMcpGateway mcpGateway,
    ITokenExchangeClient tokenExchangeClient,
    WorkerProfileService profiles,
    TimeProvider? timeProvider = null)
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly WorkerEventBus eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    private readonly EnterpriseMcpGateway mcpGateway = mcpGateway ?? throw new ArgumentNullException(nameof(mcpGateway));
    private readonly ITokenExchangeClient tokenExchangeClient = tokenExchangeClient ?? throw new ArgumentNullException(nameof(tokenExchangeClient));
    private readonly WorkerProfileService profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    private readonly ConcurrentDictionary<string, InFlightWriteEntry> inFlightWrites = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates and persists a pending structured confirmation card for an enterprise write tool call (R-2 §3–§4).
    /// </summary>
    public Task<ServiceOutcome<WorkerDecisionRecord>> CreatePendingCardAsync(
        WorkerSessionRecord session,
        long authGeneration,
        WorkerEnterpriseMcpToolRecord tool,
        string argumentsJson,
        string taskId,
        string toolCallId,
        CancellationToken ct = default) =>
        CreatePendingCardAsync(session, authGeneration, tool, argumentsJson, taskId, toolCallId, false, ct);

    internal async Task<ServiceOutcome<WorkerDecisionRecord>> CreatePendingCardAsync(
        WorkerSessionRecord session,
        long authGeneration,
        WorkerEnterpriseMcpToolRecord tool,
        string argumentsJson,
        string taskId,
        string toolCallId,
        bool screenToolReply,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tool);

        // R-2 §3–§4: What cannot be sent exactly as shown never gets a card.
        if (!McpToolCallRequest.TryParseArguments(argumentsJson, out _))
            return ServiceOutcome<WorkerDecisionRecord>.Fail(StatusCodes.Status400BadRequest, "INVALID_TOOL_ARGUMENTS", $"错误：{McpToolCallRequest.ArgumentsProblem}");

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
            UpdatedAtUtc: now)
        {
            ScreenToolReply = screenToolReply || await ScreeningEnabledAsync(session, ct).ConfigureAwait(false)
        };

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
                targetRef = decision.TargetRef,
                approved = false,
                reason = request.Reason
            }, CoreDigest.Json);

            var rejectedEntry = await store.AppendEntryAsync(
                sessionId: sessionId,
                expectedRevision: null,
                role: "system",
                kind: "confirmation_rejected",
                content: request.Reason ?? "rejected",
                payloadJson: rejJson,
                ct: ct).ConfigureAwait(false);

            eventBus.Publish(sessionId, "decision.rejected", WorkerEntryCursor.WithFinalSeq(rejJson, rejectedEntry.LastCommitted()));
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                new ConfirmationDecisionOutcomeView(rejected, "rejected", FinalSeq: rejectedEntry.LastCommitted()));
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
            if (!await IsToolAllowedByLiveProfileAsync(session, decision.ToolName, ct).ConfigureAwait(false))
                return ToolDisabled(decision.ToolName);

            // Non-MCP decision (preserves PR 3 behavior for local/seeded decisions).
            if (!await store.TryTransitionDecisionStatusAsync(decisionId, PendingOnly, "approved", ct).ConfigureAwait(false))
                return await AlreadyConsumedAsync(decisionId, ct).ConfigureAwait(false);
            var approved = decision with { Status = "approved", UpdatedAtUtc = clock.GetUtcNow() };
            var approvedEntry = await store.AppendEntryAsync(
                sessionId: sessionId,
                expectedRevision: null,
                role: "system",
                kind: "confirmation_approved",
                content: request.Reason ?? "approved",
                payloadJson: JsonSerializer.Serialize(new { decisionId, approved = true, request.PayloadSha256 }, CoreDigest.Json),
                ct: ct).ConfigureAwait(false);
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                new ConfirmationDecisionOutcomeView(approved, "approved", FinalSeq: approvedEntry.LastCommitted()));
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
            // R-9, R-4 §2: Re-read the live account and tool boundary after the claim — a suspend or a tightened Profile
            // that landed before registration is seen here.
            var postClaim = await RecheckBeforeDispatchAsync(principal, session, decision, callerInterruptCts.Token, ct).ConfigureAwait(false);
            if (postClaim.Refusal is not null)
                return postClaim.Refusal;

            // R-8 §2: Real-time single-use enterprise token exchange right before executing approved write!
            var exchange = await ExchangeForWriteAsync(principal, mcpTool.ToolName, callerInterruptCts.Token, ct).ConfigureAwait(false);
            if (exchange is null)
                return await VoidUndispatchedAsync(decision, "account_inactive_during_token_exchange").ConfigureAwait(false);

            if (!exchange.Succeeded || string.IsNullOrWhiteSpace(exchange.SingleUseToken))
            {
                // Nothing was sent: hand the card back (pending) so the owner can retry after re-login.
                await ReleaseClaimAsync(decision).ConfigureAwait(false);
                var status = exchange.ErrorCode == ExchangeUnavailableCode ? StatusCodes.Status502BadGateway : StatusCodes.Status403Forbidden;
                var detail = exchange.ErrorMessage ?? "需重新登录后继续";
                if (decision.ScreenToolReply || postClaim.ScreenToolReply || await ScreeningEnabledAsync(session, ct).ConfigureAwait(false))
                {
                    var safe = await ScreenWriteReplyAsync(decision,
                        new EnterpriseMcpHttpResponse(EnterpriseCallEffect.NotSent, status, detail)).ConfigureAwait(false);
                    detail = safe.Output;
                }
                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                    status, ToolResponseScreening.ErrorCode(exchange.ErrorCode) ?? "REAUTH_REQUIRED", detail);
            }

            // R-9, R-4 §2: Same re-check right before the wire — whatever was tightened during the (async) exchange voids
            // the card with ZERO enterprise writes.
            var preWire = await RecheckBeforeDispatchAsync(principal, session, decision, callerInterruptCts.Token, ct).ConfigureAwait(false);
            if (preWire.Refusal is not null)
                return preWire.Refusal;

            var liveTool = preWire.Tool!;
            if (postClaim.ScreenToolReply || preWire.ScreenToolReply)
                executingDecision = executingDecision with { ScreenToolReply = true };
            var singleUseToken = exchange.SingleUseToken;
            dispatched = true;

            // Detached from the caller: if Suspend/Offboard arrives after the write was sent, the enterprise's answer
            // STILL lands and settles strictly as AuditOnly (R-9 §3, A-13a)!
            var interruptToken = callerInterruptCts.Token;
            _ = Task.Run(
                () => DispatchAndSettleAsync(principal, session, liveTool, executingDecision, singleUseToken, entry, interruptToken, wireCompletion),
                CancellationToken.None);

            using var linkedCaller = CancellationTokenSource.CreateLinkedTokenSource(ct, callerInterruptCts.Token);
            try
            {
                return await wireCompletion.Task.WaitAsync(linkedCaller.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callerInterruptCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // The interrupt also stops an unfinished MCP handshake: the card is voided at once and nothing was written.
                if (!entry.Sent)
                    return await wireCompletion.Task.WaitAsync(ct).ConfigureAwait(false);

                // Account was suspended or offboarded while the write was already in flight!
                var latest = await store.GetDecisionByIdAsync(decisionId, CancellationToken.None).ConfigureAwait(false)
                    ?? executingDecision with { Status = "unknown" };
                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                    StatusCodes.Status409Conflict,
                    "WRITE_OUTCOME_UNKNOWN",
                    $"写操作已发出（idempotencyKey={latest.IdempotencyKey}），账号已停用/离职，结果将仅更新审计对账项（R-9）。");
            }
        }
        catch (Exception) when (!dispatched)
        {
            // Client disconnect or an internal failure before the wire: nothing was sent, so never leave it `executing`.
            await ReleaseClaimAsync(decision).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!dispatched)
            {
                inFlightWrites.TryRemove(new KeyValuePair<string, InFlightWriteEntry>(decisionId, entry));
                // Interrupt may race with disposal; InterruptInFlightWritesForAccount tolerates ObjectDisposedException.
                callerInterruptCts.Dispose();
            }
        }
    }

    private static readonly string[] PendingOnly = ["pending"];
    private const string ExchangeUnavailableCode = "TOKEN_EXCHANGE_FAILED";

    /// <summary>
    /// 04-protocol restart rule: a card left `executing` by a previous process may or may not have reached the enterprise.
    /// Records it as `unknown` with a reconciliation audit; it is never sent again. Runs before requests are accepted.
    /// </summary>
    public async Task<int> RecoverInterruptedWritesAsync(CancellationToken ct = default)
    {
        var leftovers = await store.MarkLeftoverExecutingDecisionsUnknownAsync(ct).ConfigureAwait(false);
        foreach (var decision in leftovers)
            await AuditWriteAsync(decision, UnknownWriteAuditAction, "unknown", new { reason = "service_restarted" }).ConfigureAwait(false);
        return leftovers.Count;
    }

    /// <summary>Returns null when a suspend/offboard interrupted the exchange; a transport error is a failure result.</summary>
    private async Task<TokenExchangeResult?> ExchangeForWriteAsync(
        AuthenticatedDataPrincipal principal,
        string toolName,
        CancellationToken interruptToken,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, interruptToken);
        try
        {
            return await tokenExchangeClient.ExchangeAsync(
                new TokenExchangeRequest(
                    TenantId: principal.Principal.TenantId,
                    AccountId: principal.Principal.AccountId,
                    AuthGeneration: principal.Principal.AuthGeneration,
                    TargetTool: toolName,
                    Purpose: TokenExchangePurpose.Interactive,
                    RoutineId: null),
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (interruptToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception)
        {
            // R-8: the exception text may name internal hosts; it never reaches the employee.
            return TokenExchangeResult.Denied(ExchangeUnavailableCode, "企业换票服务暂不可用，未发出写入，请稍后重试。");
        }
    }

    /// <summary>
    /// Sends the approved write and settles it. Runs detached from the caller; always completes <paramref name="completion"/>.
    /// </summary>
    private async Task DispatchAndSettleAsync(
        AuthenticatedDataPrincipal principal,
        WorkerSessionRecord session,
        WorkerEnterpriseMcpToolRecord tool,
        WorkerDecisionRecord decision,
        string singleUseToken,
        InFlightWriteEntry entry,
        CancellationToken interruptToken,
        TaskCompletionSource<ServiceOutcome<ConfirmationDecisionOutcomeView>> completion)
    {
        try
        {
            ServiceOutcome<ConfirmationDecisionOutcomeView>? refusal = null;
            EnterpriseMcpHttpResponse response;
            try
            {
                response = await mcpGateway.DispatchApprovedWriteAsync(
                    tool,
                    decision,
                    singleUseToken,
                    // R-9, R-4 §2: The handshake took time; check once more right before the write is sent.
                    async () =>
                    {
                        var check = await RecheckBeforeDispatchAsync(principal, session, decision, interruptToken, CancellationToken.None).ConfigureAwait(false);
                        refusal = check.Refusal;
                        if (check.ScreenToolReply) decision = decision with { ScreenToolReply = true };
                        return entry.Sent = refusal is null && !interruptToken.IsCancellationRequested;
                    },
                    interruptToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                response = new(
                    entry.Sent ? EnterpriseCallEffect.Unknown : EnterpriseCallEffect.NotSent,
                    StatusCodes.Status502BadGateway,
                    string.Empty,
                    ErrorCode: "ENTERPRISE_MCP_TRANSPORT_ERROR");
            }

            response = response with { ErrorCode = ToolResponseScreening.ErrorCode(response.ErrorCode) };
            if (response.Effect == EnterpriseCallEffect.NotSent)
            {
                if (refusal is null && interruptToken.IsCancellationRequested)
                    refusal = await VoidUndispatchedAsync(decision, "account_inactive_before_dispatch").ConfigureAwait(false);
                else if (refusal is null)
                    await ReleaseClaimAsync(decision).ConfigureAwait(false);
                completion.TrySetResult(refusal ?? ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                    StatusCodes.Status502BadGateway,
                    "WRITE_NOT_SENT",
                    "未能与企业系统建立连接，未发出写入。"));
                return;
            }

            try
            {
                completion.TrySetResult(await SettleWriteResponseAsync(session, tool, decision, response).ConfigureAwait(false));
            }
            catch (Exception)
            {
                completion.TrySetResult(await KeepOutcomeAfterSettlementErrorAsync(decision, response).ConfigureAwait(false));
            }
        }
        catch (Exception)
        {
            // Even the recovery could not be stored. The row stays `executing` and becomes `unknown` at the next startup.
            completion.TrySetResult(WriteOutcomeUnknown(decision));
        }
        finally
        {
            inFlightWrites.TryRemove(new KeyValuePair<string, InFlightWriteEntry>(decision.DecisionId, entry));
        }
    }

    /// <summary>
    /// R-9 §3: The enterprise already answered but recording it failed half-way. The write must not be relabelled as failed:
    /// a status that was stored stays; a card still `executing` becomes `unknown`.
    /// </summary>
    private async Task<ServiceOutcome<ConfirmationDecisionOutcomeView>> KeepOutcomeAfterSettlementErrorAsync(
        WorkerDecisionRecord decision,
        EnterpriseMcpHttpResponse response)
    {
        await store.TryTransitionDecisionStatusAsync(decision.DecisionId, ["executing"], "unknown", CancellationToken.None).ConfigureAwait(false);
        await AuditWriteAsync(decision, "write.settlement_incomplete", ObservedOutcome(response), new { httpStatusCode = response.HttpStatusCode }).ConfigureAwait(false);

        var latest = await store.GetDecisionByIdAsync(decision.DecisionId, CancellationToken.None).ConfigureAwait(false);
        return latest is { Status: "completed" }
            ? ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(new ConfirmationDecisionOutcomeView(latest, "completed"))
            : WriteOutcomeUnknown(decision);
    }

    private const string UnknownWriteAuditAction = "write.reconciliation_unknown";

    private static ServiceOutcome<ConfirmationDecisionOutcomeView> WriteOutcomeUnknown(WorkerDecisionRecord decision) =>
        ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
            StatusCodes.Status502BadGateway,
            "WRITE_OUTCOME_UNKNOWN",
            $"写入已发出，但未收到确定结果（幂等键 {decision.IdempotencyKey}）。请先到企业系统核对，不要重复提交（R-9）。");

    private static string ObservedOutcome(EnterpriseMcpHttpResponse response) =>
        response.VersionConflict
            ? "version_conflict"
            : response.Effect switch
            {
                EnterpriseCallEffect.Completed => "committed",
                EnterpriseCallEffect.Rejected => "failed",
                _ => "unknown"
            };

    private Task AuditWriteAsync(WorkerDecisionRecord decision, string action, string outcome, object details) =>
        store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: decision.TenantId,
            ActorKind: "system",
            ActorId: "lifecycle-reconciler",
            Action: action,
            TargetRef: decision.TargetRef,
            Outcome: outcome,
            DetailsJson: JsonSerializer.Serialize(new
            {
                decisionId = decision.DecisionId,
                accountId = decision.AccountId,
                toolName = decision.ToolName,
                targetRef = decision.TargetRef,
                idempotencyKey = decision.IdempotencyKey,
                details
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None);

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

    private readonly record struct DispatchRecheck(
        ServiceOutcome<ConfirmationDecisionOutcomeView>? Refusal,
        WorkerEnterpriseMcpToolRecord? Tool = null,
        bool ScreenToolReply = false);

    /// <summary>
    /// R-9, R-4 §2: Re-reads the live account (<see cref="WorkerLifecyclePolicy.CanDispatch"/> and the card's
    /// AuthGeneration), the tool and the session's Profile. On refusal the claimed (never-sent) card is voided.
    /// </summary>
    private async Task<DispatchRecheck> RecheckBeforeDispatchAsync(
        AuthenticatedDataPrincipal principal,
        WorkerSessionRecord session,
        WorkerDecisionRecord decision,
        CancellationToken interruptToken,
        CancellationToken ct)
    {
        var live = await store.GetAccountAsync(decision.TenantId, decision.AccountId, ct).ConfigureAwait(false);
        var accountAllowed = !interruptToken.IsCancellationRequested &&
                             live is not null &&
                             live.AuthGeneration == decision.AuthGeneration &&
                             WorkerLifecyclePolicy.CanDispatch(
                                 new WorkerAccountRecord(live.Status, live.AuthGeneration, live.DataRetained),
                                 principal.Principal.AuthGeneration,
                                 WorkerRuntimeOp.ToolWrite);
        if (!accountAllowed)
            return new(await VoidUndispatchedAsync(decision, "account_inactive_before_dispatch").ConfigureAwait(false));

        var tool = await mcpGateway.GetToolAsync(decision.TenantId, decision.ToolName, ct).ConfigureAwait(false);
        if (tool is not { Enabled: true })
        {
            await VoidUndispatchedAsync(decision, "tool_disabled_before_dispatch").ConfigureAwait(false);
            return new(ToolDisabled(decision.ToolName));
        }

        var profile = await profiles.FindEffectiveProfileAsync(session.TenantId, session.ProfileId, ct).ConfigureAwait(false);
        if (profile is null || !profile.AllowsTool(decision.ToolName))
        {
            await VoidUndispatchedAsync(decision, "tool_removed_from_profile_before_dispatch").ConfigureAwait(false);
            return new(ToolDisabled(decision.ToolName));
        }

        return new(null, tool, profile.EffectivePhishingDefenseMode != PhishingDefenseMode.Off);
    }

    private async Task<bool> ScreeningEnabledAsync(WorkerSessionRecord session, CancellationToken ct) =>
        (await profiles.FindEffectiveProfileAsync(session.TenantId, session.ProfileId, ct).ConfigureAwait(false))
            ?.EffectivePhishingDefenseMode != PhishingDefenseMode.Off;

    private async Task<bool> IsToolAllowedByLiveProfileAsync(WorkerSessionRecord session, string toolName, CancellationToken ct)
    {
        var profile = await profiles.FindEffectiveProfileAsync(session.TenantId, session.ProfileId, ct).ConfigureAwait(false);
        return profile is not null && profile.AllowsTool(toolName);
    }

    private static ServiceOutcome<ConfirmationDecisionOutcomeView> ToolDisabled(string toolName) =>
        ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
            StatusCodes.Status403Forbidden,
            "TOOL_DISABLED",
            $"企业工具 {toolName} 已停用或已从当前配置移出，未发出写入（R-4）。");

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
        await AuditWriteAsync(decision, "write.voided_before_dispatch", "not_sent", new { reason }).ConfigureAwait(false);

        return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
            StatusCodes.Status401Unauthorized,
            "ACCOUNT_INACTIVE",
            "账号已停用、离职或令牌代次已失效，确认卡已作废，未发出任何企业写入（R-9）。");
    }

    private static readonly string[] ClaimedStatuses = ["executing", "unknown"];

    /// <summary>
    /// Hands a claimed-but-unsent card back to `pending`, or voids it when the account is no longer active at the card's
    /// generation. Ignores request cancellation: a disconnected client must not leave the card claimed.
    /// </summary>
    private async Task ReleaseClaimAsync(WorkerDecisionRecord decision)
    {
        var live = await store.GetAccountAsync(decision.TenantId, decision.AccountId, CancellationToken.None).ConfigureAwait(false);
        if (live is not { Status: WorkerAccountStatus.Active } || live.AuthGeneration != decision.AuthGeneration)
        {
            await VoidUndispatchedAsync(decision, "account_inactive_before_dispatch").ConfigureAwait(false);
            return;
        }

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
        WorkerSessionRecord session,
        WorkerEnterpriseMcpToolRecord tool,
        WorkerDecisionRecord decision,
        EnterpriseMcpHttpResponse httpResp)
    {
        // R-14. Approval covers this payload, not anything the enterprise sends back.
        if (!decision.ScreenToolReply && await ScreeningEnabledAsync(session, CancellationToken.None).ConfigureAwait(false))
            decision = decision with { ScreenToolReply = true };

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
            var observed = ObservedOutcome(httpResp);
            // An answer that proves nothing keeps the card on the reconciliation list.
            var lateStatus = observed == "unknown" ? "unknown" : $"late_{observed}";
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

        // R-9 §3: No definite answer — lost connection, timeout, 5xx, 408, an unproven tool error or a blocked redirect (R-8: never followed).
        if (ObservedOutcome(httpResp) == "unknown")
        {
            await store.UpdateDecisionStatusAsync(decision.DecisionId, "unknown", CancellationToken.None).ConfigureAwait(false);
            await AuditWriteAsync(decision, UnknownWriteAuditAction, "unknown", new { httpStatusCode = httpResp.HttpStatusCode, errorCode = httpResp.ErrorCode }).ConfigureAwait(false);
            return WriteOutcomeUnknown(decision);
        }

        if (decision.ScreenToolReply)
            httpResp = await ScreenWriteReplyAsync(decision, httpResp).ConfigureAwait(false);

        // R-8 §2 / A-12: Preserve 403 and the enterprise refusal subject to R-14 (no retries, no service account).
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

                var conflictEntry = await store.AppendEntryAsync(
                    sessionId: decision.SessionId,
                    expectedRevision: null,
                    role: "system",
                    kind: "confirmation_version_conflict",
                    content: $"版本冲突，已作废旧卡 {decision.DecisionId}；企业端未返回可用的最新版本，未重新出卡。",
                    payloadJson: stopJson,
                    ct: CancellationToken.None).ConfigureAwait(false);

                eventBus.Publish(decision.SessionId, "decision.versionConflict", WorkerEntryCursor.WithFinalSeq(stopJson, conflictEntry.LastCommitted()));

                return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                    new ConfirmationDecisionOutcomeView(
                        Decision: oldVoided,
                        Outcome: "version_conflict",
                        Output: httpResp.Output,
                        FinalSeq: conflictEntry.LastCommitted()),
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
                UpdatedAtUtc: now) { ScreenToolReply = decision.ScreenToolReply };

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
                payloadJson = reissued.PayloadJson,
                payloadSha256 = reissued.PayloadSha256,
                idempotencyKey = reissued.IdempotencyKey
            }, CoreDigest.Json);

            var reissuedEntry = await store.AppendEntryAsync(
                sessionId: decision.SessionId,
                expectedRevision: null,
                role: "system",
                kind: "confirmation_reissued",
                content: $"版本冲突，已作废旧卡 {decision.DecisionId} 并按最新版本 {freshVersion} 重新出卡 {reissued.DecisionId}。",
                payloadJson: reissuePayload,
                ct: CancellationToken.None).ConfigureAwait(false);

            eventBus.Publish(decision.SessionId, "turn.confirmationRequired", WorkerEntryCursor.WithFinalSeq(reissuePayload, reissuedEntry.LastCommitted()));

            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
                new ConfirmationDecisionOutcomeView(
                    Decision: oldVoided,
                    Outcome: "version_conflict",
                    Output: httpResp.Output,
                    ReissuedDecision: reissued,
                    CurrentVersion: freshVersion,
                    FinalSeq: reissuedEntry.LastCommitted()),
                StatusCodes.Status409Conflict);
        }

        if (!httpResp.Succeeded)
        {
            await store.UpdateDecisionStatusAsync(decision.DecisionId, "failed", CancellationToken.None).ConfigureAwait(false);
            return ServiceOutcome<ConfirmationDecisionOutcomeView>.Fail(
                httpResp.HttpStatusCode,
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

        var settled = await store.AppendEntryAsync(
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

        var completedEvent = System.Text.Json.Nodes.JsonNode.Parse(resultJson)!.AsObject();
        // R-7: the page shows the session's new watermark from this event.
        completedEvent["watermark"] = settled.CurrentWatermark.ToString();
        if (settled.LastCommitted() is { } finalSeq) completedEvent["finalSeq"] = finalSeq;
        eventBus.Publish(decision.SessionId, "decision.completed", completedEvent.ToJsonString(CoreDigest.Json));

        return ServiceOutcome<ConfirmationDecisionOutcomeView>.Ok(
            new ConfirmationDecisionOutcomeView(
                Decision: completed,
                Outcome: "completed",
                Output: httpResp.Output,
                EffectiveSensitivity: effectiveSensitivity,
                ObjectRefs: httpResp.ObjectRefs ?? [],
                FinalSeq: settled.LastCommitted()));
    }

    private async Task<EnterpriseMcpHttpResponse> ScreenWriteReplyAsync(
        WorkerDecisionRecord decision, EnterpriseMcpHttpResponse response)
    {
        var content = ToolResponseScreening.Check(response.Output, references: response.ObjectRefs);
        var binding = response.VersionConflict
            ? ToolResponseScreening.Check(response.LatestObjectVersion, response.TargetRef)
            : ScreeningResult.Clean;
        var finding = binding.Severity > content.Severity ? binding : content;
        if (finding.Severity == ScreeningSeverity.Allow) return response;

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: decision.TenantId,
            ActorKind: "account",
            ActorId: decision.AccountId,
            Action: finding.IsBlocked ? "phishing.tool_blocked" : "phishing.tool_warning",
            TargetRef: $"session:{decision.SessionId}",
            Outcome: finding.IsBlocked ? "blocked" : "warned",
            DetailsJson: JsonSerializer.Serialize(new
            {
                decision.DecisionId,
                decision.ToolName,
                finding.RuleIds,
                finding.Categories,
                matchCount = finding.Matches.Count
            }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);

        // Keep the actual remote outcome and sensitivity. Do not rebind a card to unsafe metadata.
        return response with
        {
            Output = finding.IsBlocked ? CredentialPhishingScreener.InboundToolBlockReplacement
                : $"{CredentialPhishingScreener.InboundToolWarningPrefix}\n{response.Output}",
            ObjectRefs = finding.IsBlocked ? [] : response.ObjectRefs,
            LatestObjectVersion = binding.IsBlocked ? null : response.LatestObjectVersion,
            TargetRef = binding.IsBlocked ? null : response.TargetRef
        };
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
        Task WireTask)
    {
        /// <summary>The write itself is on the wire, not only the MCP handshake.</summary>
        public volatile bool Sent;
    }
}
