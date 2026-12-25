using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.ControlPlane;
using Longe.Worker.Mcp;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.Lifecycle;

// F-4, F-5, D-88, D-90 Q1 Option A, R-9, R-10, R-11, R-12, S-11, A-13a, A-13b.
// Two-state account lifecycle service driven strictly by Lean-verified WorkerLifecyclePolicy.StepAccount:
// - Suspend (reversible): stops active turns/routines/personal-MCP/BYOK, pauses active routines, voids pending cards,
//   retains sessions, memories, configs & secrets, collects in-flight writes as Unknown in reconciliation receipt.
// - Restore: rejects Offboarded with 409 ACCOUNT_OFFBOARDED_IRREVERSIBLE; transitions Suspended -> Active
//   with AuthGeneration + 1 so pre-suspend tokens, cards, and callbacks stay permanently rejected!
// - Offboard (irreversible): transitions to Offboarded (AuthGeneration + 1, DataRetained = false),
//   cancels active turns/routines/personal-MCP/BYOK, voids pending cards, purges sessions/memories/routines/
//   personal-MCP/BYOK/secrets (A-13b), and returns reconciliation receipt.

public sealed record UnknownWriteReconciliationItem(
    string DecisionId,
    string SessionId,
    string ToolName,
    string TargetRef,
    string IdempotencyKey,
    string Status);

public sealed record AccountLifecycleReceipt(
    string TenantId,
    string AccountId,
    WorkerAccountStatus PreviousStatus,
    WorkerAccountStatus CurrentStatus,
    long PreviousAuthGeneration,
    long CurrentAuthGeneration,
    bool DataRetained,
    int CancelledActiveTurns,
    int VoidedPendingCards,
    int DeletedSessions,
    int DeletedMemories,
    int DeletedSecrets,
    IReadOnlyList<UnknownWriteReconciliationItem> UnknownWrites,
    DateTimeOffset ProcessedAtUtc,
    int DisabledRoutines = 0,
    int DeletedPersonalMcpServers = 0,
    int DeletedPersonalByokModels = 0,
    int DeletedCandidates = 0,
    int DeletedVectors = 0);

public sealed class WorkerLifecycleService(
    IWorkerStore store,
    ISecretVaultPort secretVault,
    WorkerActiveCallRegistry activeCalls,
    WorkerConfirmationCardService confirmationCards,
    WorkerSessionService sessionService,
    WorkerAccessChangeSignal accessChanges,
    TimeProvider? timeProvider = null)
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ISecretVaultPort secretVault = secretVault ?? throw new ArgumentNullException(nameof(secretVault));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly WorkerConfirmationCardService confirmationCards = confirmationCards ?? throw new ArgumentNullException(nameof(confirmationCards));
    private readonly WorkerSessionService sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<ServiceOutcome<AccountLifecycleReceipt>> SuspendAccountAsync(
        string tenantId,
        string accountId,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        // R-9: once started, it finishes. A closed admin page or a gateway timeout must not leave it half done.
        ct = CancellationToken.None;
        // Persist transitioned status FIRST so concurrent dispatches fail closed immediately!
        var step = await TransitionAsync(tenantId, accountId, WorkerLifecycleAction.Suspend, ct).ConfigureAwait(false);
        if (step is null)
            return ServiceOutcome<AccountLifecycleReceipt>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "账号不存在。");
        var (prevRec, nextRec) = step.Value;

        // Cancel all active turns & calls (incl. routines, personal MCP, BYOK), pause active routines,
        // void pending cards, mark executing writes Unknown — RETAIN data!
        var cancelledCalls = activeCalls.CancelByAccount(tenantId, accountId, "ACCOUNT_SUSPENDED");
        var cancelledTurns = await sessionService.CancelActiveTurnsForAccountAsync(tenantId, accountId, "account_suspended", ct).ConfigureAwait(false);
        var pausedRoutines = await store.PauseActiveRoutinesForAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        var voidedPending = await store.VoidPendingDecisionsForAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        var unknownDecisions = await store.MarkExecutingDecisionsUnknownForAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        confirmationCards.InterruptInFlightWritesForAccount(tenantId, accountId);

        var unknownItems = unknownDecisions.Select(ToReconciliationItem).ToArray();
        var now = clock.GetUtcNow();

        await RecordUnknownWriteAuditsAsync(tenantId, actor, unknownItems, "suspend", now, ct).ConfigureAwait(false);
        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "account.suspend",
            TargetRef: $"account:{accountId}",
            Outcome: nextRec.Status.ToString().ToLowerInvariant(),
            DetailsJson: JsonSerializer.Serialize(new
            {
                accountId,
                previousStatus = prevRec.Status.ToString(),
                currentStatus = nextRec.Status.ToString(),
                authGeneration = nextRec.AuthGen,
                dataRetained = nextRec.DataRetained,
                cancelledActiveTurns = Math.Max(cancelledTurns, cancelledCalls),
                pausedRoutines,
                voidedPendingCards = voidedPending,
                unknownWrites = unknownItems
            }, CoreDigest.Json),
            CreatedAtUtc: now), ct).ConfigureAwait(false);

        return ServiceOutcome<AccountLifecycleReceipt>.Ok(new AccountLifecycleReceipt(
            TenantId: tenantId,
            AccountId: accountId,
            PreviousStatus: prevRec.Status,
            CurrentStatus: nextRec.Status,
            PreviousAuthGeneration: prevRec.AuthGen,
            CurrentAuthGeneration: nextRec.AuthGen,
            DataRetained: nextRec.DataRetained,
            CancelledActiveTurns: Math.Max(cancelledTurns, cancelledCalls),
            VoidedPendingCards: voidedPending,
            DeletedSessions: 0,
            DeletedMemories: 0,
            DeletedSecrets: 0,
            UnknownWrites: unknownItems,
            ProcessedAtUtc: now,
            DisabledRoutines: pausedRoutines));
    }

    public async Task<ServiceOutcome<AccountLifecycleReceipt>> RestoreAccountAsync(
        string tenantId,
        string accountId,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var step = await TransitionAsync(tenantId, accountId, WorkerLifecycleAction.Restore, ct).ConfigureAwait(false);
        if (step is null)
            return ServiceOutcome<AccountLifecycleReceipt>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "账号不存在。");
        var (prevRec, nextRec) = step.Value;

        // R-9 §2, D-90 Q1 A: Offboarded accounts are strictly irreversible! The step above left such an account unchanged.
        if (nextRec.Status == WorkerAccountStatus.Offboarded)
        {
            return ServiceOutcome<AccountLifecycleReceipt>.Fail(
                StatusCodes.Status409Conflict,
                "ACCOUNT_OFFBOARDED_IRREVERSIBLE",
                $"账号 {accountId} 已永久离职清理，不可恢复（R-9、D-90 Q1）。");
        }

        var now = clock.GetUtcNow();
        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "account.restore",
            TargetRef: $"account:{accountId}",
            Outcome: nextRec.Status.ToString().ToLowerInvariant(),
            DetailsJson: JsonSerializer.Serialize(new
            {
                accountId,
                previousStatus = prevRec.Status.ToString(),
                currentStatus = nextRec.Status.ToString(),
                previousAuthGeneration = prevRec.AuthGen,
                currentAuthGeneration = nextRec.AuthGen,
                dataRetained = nextRec.DataRetained
            }, CoreDigest.Json),
            CreatedAtUtc: now), ct).ConfigureAwait(false);

        return ServiceOutcome<AccountLifecycleReceipt>.Ok(new AccountLifecycleReceipt(
            TenantId: tenantId,
            AccountId: accountId,
            PreviousStatus: prevRec.Status,
            CurrentStatus: nextRec.Status,
            PreviousAuthGeneration: prevRec.AuthGen,
            CurrentAuthGeneration: nextRec.AuthGen,
            DataRetained: nextRec.DataRetained,
            CancelledActiveTurns: 0,
            VoidedPendingCards: 0,
            DeletedSessions: 0,
            DeletedMemories: 0,
            DeletedSecrets: 0,
            UnknownWrites: [],
            ProcessedAtUtc: now));
    }

    public async Task<ServiceOutcome<AccountLifecycleReceipt>> OffboardAccountAsync(
        string tenantId,
        string accountId,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        // R-9: once started, it finishes. A closed admin page or a gateway timeout must not leave it half done.
        ct = CancellationToken.None;
        // R-9 §2: Persist irreversible Offboarded state FIRST!
        var step = await TransitionAsync(tenantId, accountId, WorkerLifecycleAction.Offboard, ct).ConfigureAwait(false);
        if (step is null)
            return ServiceOutcome<AccountLifecycleReceipt>.Fail(StatusCodes.Status404NotFound, "NOT_FOUND", "账号不存在。");
        var (prevRec, nextRec) = step.Value;

        // Cancel all active turns & calls, void pending cards, mark executing writes Unknown.
        var cancelledCalls = activeCalls.CancelByAccount(tenantId, accountId, "ACCOUNT_OFFBOARDED");
        var cancelledTurns = await sessionService.CancelActiveTurnsForAccountAsync(tenantId, accountId, "account_offboarded", ct).ConfigureAwait(false);
        var voidedPending = await store.VoidPendingDecisionsForAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        var unknownDecisions = await store.MarkExecutingDecisionsUnknownForAccountAsync(tenantId, accountId, ct).ConfigureAwait(false);
        confirmationCards.InterruptInFlightWritesForAccount(tenantId, accountId);

        var sessions = await store.ListSessionsForAccountAsync(tenantId, accountId, originClientAppId: null, ct).ConfigureAwait(false);
        // A-13a + A-13b: Purge all sessions (cascading entries/drafts/attachments), personal memories,
        // routines (cascading runs), personal MCP servers, personal BYOK models, and ALL personal vault secrets!
        var purge = await store.PurgeAccountDataAsync(tenantId, accountId, ct).ConfigureAwait(false);
        await secretVault.DeleteScopeAsync(tenantId, accountId, ct).ConfigureAwait(false);
        // Message text must not outlive the rows either: drop the buffered events of every purged session.
        foreach (var session in sessions)
            sessionService.ForgetSession(session.SessionId);

        var unknownItems = unknownDecisions.Select(ToReconciliationItem).ToArray();
        var now = clock.GetUtcNow();

        await RecordUnknownWriteAuditsAsync(tenantId, actor, unknownItems, "offboard", now, ct).ConfigureAwait(false);
        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: "account.offboard",
            TargetRef: $"account:{accountId}",
            Outcome: "offboarded",
            // R-10: Sanitized counts and write reconciliation references ONLY (zero user session text or memory text).
            DetailsJson: JsonSerializer.Serialize(new
            {
                accountId,
                previousStatus = prevRec.Status.ToString(),
                currentStatus = nextRec.Status.ToString(),
                previousAuthGeneration = prevRec.AuthGen,
                currentAuthGeneration = nextRec.AuthGen,
                dataRetained = false,
                cancelledActiveTurns = Math.Max(cancelledTurns, cancelledCalls),
                voidedPendingCards = voidedPending,
                deletedSessions = purge.DeletedSessions,
                deletedMemories = purge.DeletedMemories,
                deletedCandidates = purge.DeletedCandidates,
                deletedVectors = purge.DeletedVectors,
                deletedSecrets = purge.DeletedSecrets,
                disabledRoutines = purge.DeletedRoutines,
                deletedPersonalMcpServers = purge.DeletedPersonalMcpServers,
                deletedPersonalByokModels = purge.DeletedPersonalByokModels,
                unknownWrites = unknownItems
            }, CoreDigest.Json),
            CreatedAtUtc: now), ct).ConfigureAwait(false);

        return ServiceOutcome<AccountLifecycleReceipt>.Ok(new AccountLifecycleReceipt(
            TenantId: tenantId,
            AccountId: accountId,
            PreviousStatus: prevRec.Status,
            CurrentStatus: nextRec.Status,
            PreviousAuthGeneration: prevRec.AuthGen,
            CurrentAuthGeneration: nextRec.AuthGen,
            DataRetained: false,
            CancelledActiveTurns: Math.Max(cancelledTurns, cancelledCalls),
            VoidedPendingCards: voidedPending,
            DeletedSessions: purge.DeletedSessions,
            DeletedMemories: purge.DeletedMemories,
            DeletedSecrets: purge.DeletedSecrets,
            UnknownWrites: unknownItems,
            ProcessedAtUtc: now,
            DisabledRoutines: purge.DeletedRoutines,
            DeletedPersonalMcpServers: purge.DeletedPersonalMcpServers,
            DeletedPersonalByokModels: purge.DeletedPersonalByokModels,
            DeletedCandidates: purge.DeletedCandidates,
            DeletedVectors: purge.DeletedVectors));
    }

    /// <summary>
    /// R-9: finishes what a stopped process left undone. Repeating a step is harmless: neither changes an account that is
    /// already in that state.
    /// </summary>
    public async Task ResumeUnfinishedTransitionsAsync(CancellationToken ct = default)
    {
        foreach (var account in await store.ListAccountsWithUnfinishedTransitionAsync(ct).ConfigureAwait(false))
        {
            if (account.Status == WorkerAccountStatus.Offboarded)
            {
                var system = new AuthenticatedAdminPrincipal(WorkerAdminKind.PlatformOps, "startup-recovery", account.TenantId);
                await OffboardAccountAsync(account.TenantId, account.AccountId, system, ct).ConfigureAwait(false);
            }
            else
            {
                await store.PauseActiveRoutinesForAccountAsync(account.TenantId, account.AccountId, ct).ConfigureAwait(false);
                await store.VoidPendingDecisionsForAccountAsync(account.TenantId, account.AccountId, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<(WorkerAccountRecord Previous, WorkerAccountRecord Next)?> TransitionAsync(
        string tenantId, string accountId, WorkerLifecycleAction action, CancellationToken ct)
    {
        var step = await store.TransitionAccountAsync(tenantId, accountId, action, ct).ConfigureAwait(false);
        if (step is null)
            return null;
        // R-1, R-9: open event streams check their right to stay open again, now.
        accessChanges.Raise();
        return (ToPolicyRecord(step.Previous), ToPolicyRecord(step.Current));
    }

    private static WorkerAccountRecord ToPolicyRecord(AccountRecord a) => new(a.Status, a.AuthGeneration, a.DataRetained);

    private async Task RecordUnknownWriteAuditsAsync(
        string tenantId,
        AuthenticatedAdminPrincipal actor,
        IReadOnlyList<UnknownWriteReconciliationItem> unknownItems,
        string trigger,
        DateTimeOffset now,
        CancellationToken ct)
    {
        foreach (var item in unknownItems)
        {
            await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
                AuditId: $"aud_{Guid.NewGuid():N}",
                TenantId: tenantId,
                ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
                ActorId: actor.AdminId,
                Action: "write.reconciliation_unknown",
                TargetRef: item.TargetRef,
                Outcome: "unknown",
                DetailsJson: JsonSerializer.Serialize(new
                {
                    trigger,
                    item.DecisionId,
                    item.SessionId,
                    item.ToolName,
                    item.TargetRef,
                    item.IdempotencyKey
                }, CoreDigest.Json),
                CreatedAtUtc: now), ct).ConfigureAwait(false);
        }
    }

    private static UnknownWriteReconciliationItem ToReconciliationItem(WorkerDecisionRecord d) =>
        new(d.DecisionId, d.SessionId, d.ToolName, d.TargetRef, d.IdempotencyKey, d.Status);
}
