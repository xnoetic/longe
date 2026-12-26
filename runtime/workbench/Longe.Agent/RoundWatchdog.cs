namespace Longe.Agent;

// Collaboration CR-18, CR-19 · D-70 §7 · D-105 · #72.
// Cross-task round watchdog (does NOT replace TaskDriver's single-task step limit).
// Recognizes only objective state changes as progress; fails closed when watchdog exits.
internal enum ProgressEventKind
{
    HeartbeatOnly,
    SelfTickedTodo,
    NewEvidence,
    FailedAssertionExplained,
    ScopeCompleted,
    WaitingExternal,
    PendingApproval,
    DependencyFailure,
    PolicyDenied
}

internal enum RoundLifecycleState
{
    Running,
    Waiting,
    PausedByWatchdog,
    PausedByHuman,
    StoppedByHuman,
    Completed
}

internal sealed record WatchdogPolicy(
    int MaxStepsWithoutProgress = 4,
    decimal MaxBudgetShareWithoutProgress = 0.50m,
    bool FailClosedWhenWatchdogDown = true);

internal sealed record WatchdogAlert(string AlertKey, string ReasonCode, DateTimeOffset At, string? CheckpointId);

internal sealed record WatchdogStepResult(
    RoundLifecycleState RoundState,
    bool CountsAsProgress,
    bool ShouldPauseNextPaidStep,
    string? PauseReason,
    WatchdogAlert? NewAlert);

internal sealed record RoundTaskEntry(
    string TaskId,
    string Role,
    string State, // "inFlight" | "stopped" | "unknown" | "completed"
    string? OperationId = null);

internal sealed record RoundStatusView(
    string RunId,
    RoundLifecycleState State,
    string[] ActiveExecutors,
    string[] IndependentVerifiers,
    TimeSpan StuckDuration,
    string? StuckReason,
    long UsedRequests,
    long RemainingRequests,
    long UsedTokens,
    long RemainingTokens,
    string LatestEvidenceLabel,
    bool CanClaimNewWork,
    bool CanDispatchPaidRequest,
    bool InFlightReturnMayStartNextAction,
    RoundTaskEntry[] Tasks,
    bool WatchdogHealthy);

internal sealed record ResumeReviewSnapshot(
    bool CanResume,
    string[] BlockReasons,
    string[] Roles,
    long RemainingRequests,
    long RemainingTokens,
    string LatestEvidenceLabel,
    bool PermissionsValid,
    bool ConfigValid);

internal sealed class RoundWatchdog(string runId, WatchdogPolicy policy, TimeProvider clock)
{
    private readonly object sync = new();
    private readonly HashSet<string> progressReceipts = new(StringComparer.Ordinal);
    private ResumeReviewSnapshot? pendingReview;
    private DateTimeOffset? reviewedUntil;
    private CrossRoleBudgetSummary? reviewedBudget;
    private readonly HashSet<string> emittedAlerts = new(StringComparer.Ordinal);
    private DateTimeOffset lastProgressAt = clock.GetUtcNow();
    private DateTimeOffset? lastNonProgressAt;
    private int stepsSinceProgress;
    private long tokensAtLastProgress;

    internal RoundLifecycleState State { get; private set; } = RoundLifecycleState.Running;
    internal bool IsHealthy { get; private set; } = true;
    internal string? StuckReason { get; private set; }
    internal string? LastCheckpointId { get; private set; }
    internal List<WatchdogAlert> Alerts { get; } = [];

    // D-70 §7 conservative default: when watchdog exits, callers pass IsHealthy (= false)
    // to CrossRoleBudgetLedger.Reserve so paid steps remain fail-closed until Recover().
    internal void MarkExited()
    {
        lock (sync)
        {
            pendingReview = null;
            IsHealthy = false;
            EmitAlert("watchdog:exited", "WATCHDOG_EXITED", LastCheckpointId);
        }
    }

    internal void Recover()
    {
        lock (sync)
        {
            IsHealthy = true;
            emittedAlerts.Remove("watchdog:exited");
        }
    }

    internal bool EffectiveWatchdogOk => !policy.FailClosedWhenWatchdogDown || IsHealthy;

    internal WatchdogStepResult Observe(
        ProgressEventKind kind,
        long totalTokensUsed,
        long maxTokensCap,
        string? checkpointId = null,
        string? progressReceipt = null)
    {
        lock (sync)
        {
            if (State is RoundLifecycleState.PausedByHuman or RoundLifecycleState.StoppedByHuman or
                RoundLifecycleState.Completed or RoundLifecycleState.PausedByWatchdog || !EffectiveWatchdogOk)
                return new(State, false, true, StuckReason ?? State.ToString(), null);
            if (totalTokensUsed < 0 || maxTokensCap < 0 || policy.MaxStepsWithoutProgress < 1 ||
                policy.MaxBudgetShareWithoutProgress is < 0m or > 1m)
                throw new DeskError("BAD_INPUT");
            var now = clock.GetUtcNow();
            if (!string.IsNullOrWhiteSpace(checkpointId))
                LastCheckpointId = checkpointId;

            // CR-18: Explicit wait/approval is distinguished from true stalling.
            if (kind is ProgressEventKind.WaitingExternal or ProgressEventKind.PendingApproval)
            {
                State = RoundLifecycleState.Waiting;
                StuckReason = kind == ProgressEventKind.PendingApproval ? "PENDING_APPROVAL" : "WAITING_EXTERNAL";
                return new(State, false, false, null, null);
            }

            // CR-18: Only objective state changes count as progress. Self-ticked todos and heartbeats do NOT.
            if (kind is (ProgressEventKind.NewEvidence or ProgressEventKind.FailedAssertionExplained or ProgressEventKind.ScopeCompleted) &&
                EvidenceFields.Id(progressReceipt) && progressReceipts.Add(progressReceipt!))
            {
                stepsSinceProgress = 0;
                tokensAtLastProgress = totalTokensUsed;
                lastProgressAt = now;
                lastNonProgressAt = null;
                StuckReason = null;
                State = kind == ProgressEventKind.ScopeCompleted ? RoundLifecycleState.Completed : RoundLifecycleState.Running;
                return new(State, true, State == RoundLifecycleState.Completed, null, null);
            }

            if (kind == ProgressEventKind.HeartbeatOnly || State == RoundLifecycleState.Waiting)
                return new(State, false, State != RoundLifecycleState.Running, StuckReason, null);

            // Non-progress step (SelfTickedTodo, DependencyFailure, PolicyDenied).
            State = RoundLifecycleState.Running;
            stepsSinceProgress++;
            lastNonProgressAt ??= now;

            var budgetDelta = Math.Max(0, totalTokensUsed - tokensAtLastProgress);
            var budgetShare = maxTokensCap > 0 ? (decimal)budgetDelta / maxTokensCap : 0m;
            var hitSteps = stepsSinceProgress >= policy.MaxStepsWithoutProgress;
            var hitBudget = policy.MaxBudgetShareWithoutProgress > 0m && budgetShare >= policy.MaxBudgetShareWithoutProgress;

            if (hitSteps || hitBudget)
            {
                State = RoundLifecycleState.PausedByWatchdog;
                StuckReason = hitSteps ? "NO_PROGRESS_STEPS" : "NO_PROGRESS_BUDGET_SHARE";
                var alert = EmitAlert($"{runId}:{StuckReason}:{LastCheckpointId ?? "none"}", StuckReason, LastCheckpointId);
                return new(State, false, true, StuckReason, alert);
            }

            return new(State, false, false, null, null);
        }
    }

    private WatchdogAlert? EmitAlert(string key, string reason, string? checkpointId)
    {
        if (!emittedAlerts.Add(key)) return null;
        var alert = new WatchdogAlert(key, reason, clock.GetUtcNow(), checkpointId);
        Alerts.Add(alert);
        return alert;
    }

    // #66 待裁定 5 conservative default: stop new claims/requests immediately; in-flight task
    // finishes settlement or stays unknown, and its return NEVER opens a next action.
    internal void PauseByHuman(string reason = "HUMAN_PAUSED")
    {
        lock (sync)
        {
            if (State is RoundLifecycleState.StoppedByHuman or RoundLifecycleState.Completed) return;
            pendingReview = null;
            lastNonProgressAt ??= clock.GetUtcNow();
            State = RoundLifecycleState.PausedByHuman;
            StuckReason = reason;
        }
    }

    internal void StopByHuman(string reason = "HUMAN_STOPPED")
    {
        lock (sync)
        {
            if (State is RoundLifecycleState.StoppedByHuman or RoundLifecycleState.Completed) return;
            pendingReview = null;
            State = RoundLifecycleState.StoppedByHuman;
            StuckReason = reason;
        }
    }

    internal bool InFlightReturnMayStartNextAction =>
        EffectiveWatchdogOk && State is RoundLifecycleState.Running;

    // Pause/stop and admission share one critical section. A stale projection is
    // never a dispatch permit, and a replay never becomes a second paid call.
    internal CrossRoleReserveResult Reserve(CrossRoleBudgetLedger ledger, CrossRoleReserveRequest request)
    {
        lock (sync)
        {
            if (request.RunId != runId) throw new DeskError("DENIED");
            return ledger.Reserve(request with
            {
                WatchdogOk = request.WatchdogOk && EffectiveWatchdogOk,
                Paused = request.Paused || !InFlightReturnMayStartNextAction
            });
        }
    }

    internal (bool Accepted, LeaseRecord Lease) Claim(WorkItemOwnership ownership,
        string workItem, string target, string actor, bool canWrite, TimeSpan ttl)
    {
        lock (sync)
        {
            if (!InFlightReturnMayStartNextAction) return (false, ownership.InspectLease(target));
            return ownership.Claim(workItem, target, actor, canWrite, ttl);
        }
    }

    private static string EvidenceLabel(EvidenceBundle? bundle, EvidenceBaseline? expected) =>
        bundle != null && expected != null && EvidenceVerifier.Verify(bundle, expected).Pass
            ? $"{bundle.BundleId} ({bundle.CandidateSha})" : "缺证据";

    // CR-19: Read-only projection subscribing to #71 budget/task facts and #69 evidence bundle.
    // Explicitly displays "缺证据" when no evidence is present — never leaves blank.
    internal RoundStatusView BuildReadOnlyView(
        CrossRoleBudgetSummary budget,
        RoundTaskEntry[] tasks,
        EvidenceBundle? latestEvidence,
        string[] activeExecutors,
        string[] independentVerifiers,
        EvidenceBaseline? baseline = null)
    {
        lock (sync)
        {
            if (budget.RunId != runId) throw new DeskError("DENIED");
            var now = clock.GetUtcNow();
            var stuckDuration = State is RoundLifecycleState.PausedByWatchdog or RoundLifecycleState.PausedByHuman
                ? (now - (lastNonProgressAt ?? lastProgressAt))
                : TimeSpan.Zero;
            var evidenceLabel = EvidenceLabel(latestEvidence, baseline);
            var canAct = EffectiveWatchdogOk && State == RoundLifecycleState.Running;
            return new(
                runId,
                State,
                activeExecutors,
                independentVerifiers,
                stuckDuration < TimeSpan.Zero ? TimeSpan.Zero : stuckDuration,
                StuckReason,
                budget.UsedRequests,
                budget.RemainingRequests,
                budget.UsedTokens,
                budget.RemainingTokens,
                evidenceLabel,
                CanClaimNewWork: canAct,
                CanDispatchPaidRequest: canAct && budget.RemainingRequests > 0 && budget.RemainingTokens > 0,
                InFlightReturnMayStartNextAction: InFlightReturnMayStartNextAction,
                tasks,
                IsHealthy);
        }
    }

    internal ResumeReviewSnapshot EvaluateResume(
        CrossRoleBudgetSummary budget,
        EvidenceBundle? latestEvidence,
        string[] roles,
        bool configValid,
        bool permissionsValid,
        DateTimeOffset? charterExpiresAt = null,
        EvidenceBaseline? baseline = null)
    {
        lock (sync)
        {
            var reasons = new List<string>();
            var now = clock.GetUtcNow();
            if (!IsHealthy) reasons.Add("WATCHDOG_NOT_HEALTHY");
            if (runId != budget.RunId) throw new DeskError("DENIED");
            if (State is not (RoundLifecycleState.PausedByWatchdog or RoundLifecycleState.PausedByHuman))
                reasons.Add("ROUND_NOT_PAUSED");
            if (roles.Length == 0 || roles.Any(role => !EvidenceFields.Id(role))) reasons.Add("MISSING_ROLE");
            if (!configValid) reasons.Add("CONFIG_INVALID_OR_EXPIRED");
            if (!permissionsValid || charterExpiresAt == null || now >= charterExpiresAt)
                reasons.Add("PERMISSIONS_EXPIRED");
            if (State == RoundLifecycleState.StoppedByHuman)
                reasons.Add("ROUND_STOPPED_TERMINAL");
            if (budget.RemainingRequests <= 0 || budget.RemainingTokens <= 0)
                reasons.Add("BUDGET_EXHAUSTED");

            var evidenceLabel = EvidenceLabel(latestEvidence, baseline);
            reviewedBudget = budget;
            reviewedUntil = charterExpiresAt;
            return pendingReview = new(
                CanResume: reasons.Count == 0,
                BlockReasons: [.. reasons],
                Roles: [.. roles],
                RemainingRequests: budget.RemainingRequests,
                RemainingTokens: budget.RemainingTokens,
                LatestEvidenceLabel: evidenceLabel,
                PermissionsValid: permissionsValid && charterExpiresAt != null && now < charterExpiresAt,
                ConfigValid: configValid);
        }
    }

    internal bool TryResume(ResumeReviewSnapshot review, CrossRoleBudgetSummary currentBudget,
        bool configValid, bool permissionsValid)
    {
        lock (sync)
        {
            if (!ReferenceEquals(pendingReview, review)) return false;
            pendingReview = null;
            if (!review.CanResume || !configValid || !permissionsValid || !IsHealthy ||
                State is not (RoundLifecycleState.PausedByHuman or RoundLifecycleState.PausedByWatchdog) ||
                currentBudget != reviewedBudget || reviewedUntil == null || clock.GetUtcNow() >= reviewedUntil)
                return false;
            tokensAtLastProgress = currentBudget.UsedTokens;
            State = RoundLifecycleState.Running;
            StuckReason = null;
            stepsSinceProgress = 0;
            lastNonProgressAt = null;
            lastProgressAt = clock.GetUtcNow();
            return true;
        }
    }
}
