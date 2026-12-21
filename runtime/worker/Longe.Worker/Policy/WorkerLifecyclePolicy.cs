namespace Longe.Worker.Policy;

// D-88, D-90 Q1, R-9, R-11, S-11, S-12, A-13a, A-13b, A-16.
// Deterministic two-state account lifecycle, monotonic auth-generation bumping on restore,
// audit-only settlement of late write callbacks (Decisions.Step Unknown), and three-state
// fail-closed routine check matching `formal/Formal/WorkerLifecycle.lean` 1:1.

/// <summary>Worker R-9, D-90 Q1. Equivalent to <c>Formal.WorkerLifecycle.AccountStatus</c>.</summary>
public enum WorkerAccountStatus
{
    Active = 0,
    Suspended = 1,
    Offboarded = 2
}

/// <summary>Worker R-9. Equivalent to <c>Formal.WorkerLifecycle.AccountRecord</c>.</summary>
public sealed record WorkerAccountRecord(
    WorkerAccountStatus Status,
    long AuthGen,
    bool DataRetained);

/// <summary>Worker R-9, D-90 Q1. Equivalent to <c>Formal.WorkerLifecycle.LifecycleAction</c>.</summary>
public enum WorkerLifecycleAction
{
    Suspend = 0,
    Restore = 1,
    Offboard = 2
}

/// <summary>Worker R-9. Equivalent to <c>Formal.WorkerLifecycle.RuntimeOp</c>.</summary>
public enum WorkerRuntimeOp
{
    NewTurn = 0,
    ToolRead = 1,
    ToolWrite = 2,
    ModelCall = 3,
    ApproveCard = 4,
    RoutineDispatch = 5
}

/// <summary>Worker R-9 §3. Equivalent to <c>Formal.WorkerLifecycle.LateCallbackOutcome</c>.</summary>
public enum WorkerLateCallbackOutcome
{
    ContinueTurn = 0,
    AuditOnly = 1
}

/// <summary>Worker R-11. Equivalent to <c>Formal.WorkerLifecycle.RoutineCheckStatus</c>.</summary>
public enum WorkerRoutineCheckStatus
{
    ConfirmedActive = 0,
    ConfirmedInactive = 1,
    UnreachableOrError = 2
}

/// <summary>Worker R-11. Equivalent to <c>Formal.WorkerLifecycle.RoutineDecision</c>.</summary>
public enum WorkerRoutineDecision
{
    Run = 0,
    DisableAndStop = 1,
    SkipFailClosedPreserveData = 2
}

/// <summary>
/// Worker R-9, R-11, D-88, D-90 Q1. Pure deterministic account lifecycle and routine check decisions
/// matching <c>Formal.WorkerLifecycle</c> in Lean verbatim.
/// </summary>
public static class WorkerLifecyclePolicy
{
    /// <summary>
    /// Worker R-9, D-90 Q1. Equivalent to <c>Formal.WorkerLifecycle.stepAccount</c>:
    /// <list type="bullet">
    ///   <item><c>Suspend</c>: Active -> Suspended, preserving DataRetained and AuthGen (no-op if Suspended/Offboarded).</item>
    ///   <item><c>Restore</c>: Suspended -> Active with AuthGen + 1, preserving DataRetained (no-op if Active/Offboarded).</item>
    ///   <item><c>Offboard</c>: irreversible transition to Offboarded with AuthGen + 1 and DataRetained = false.</item>
    /// </list>
    /// </summary>
    public static WorkerAccountRecord StepAccount(
        WorkerAccountRecord record,
        WorkerLifecycleAction action)
    {
        ArgumentNullException.ThrowIfNull(record);

        return action switch
        {
            WorkerLifecycleAction.Suspend =>
                record.Status == WorkerAccountStatus.Active
                    ? record with { Status = WorkerAccountStatus.Suspended }
                    : record,

            WorkerLifecycleAction.Restore =>
                record.Status == WorkerAccountStatus.Suspended
                    ? record with { Status = WorkerAccountStatus.Active, AuthGen = record.AuthGen + 1 }
                    : record,

            WorkerLifecycleAction.Offboard =>
                new WorkerAccountRecord(
                    Status: WorkerAccountStatus.Offboarded,
                    AuthGen: record.AuthGen + 1,
                    DataRetained: false),

            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown lifecycle action.")
        };
    }

    /// <summary>
    /// Worker R-9, D-90 Q1. Equivalent to <c>Formal.WorkerLifecycle.runLifecycle</c>.
    /// </summary>
    public static WorkerAccountRecord RunLifecycle(
        WorkerAccountRecord initial,
        IEnumerable<WorkerLifecycleAction> actions)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(actions);

        var current = initial;
        foreach (var action in actions)
            current = StepAccount(current, action);
        return current;
    }

    /// <summary>
    /// Worker R-9. Equivalent to <c>Formal.WorkerLifecycle.canDispatch</c>.
    /// Every runtime dispatch requires an Active account AND exact current AuthGen.
    /// </summary>
    public static bool CanDispatch(
        WorkerAccountRecord record,
        long tokenGen,
        WorkerRuntimeOp op)
    {
        ArgumentNullException.ThrowIfNull(record);
        _ = op;
        return record.Status == WorkerAccountStatus.Active && tokenGen == record.AuthGen;
    }

    /// <summary>
    /// Worker R-9 §3. Equivalent to <c>Formal.WorkerLifecycle.handleLateWriteCallback</c>.
    /// Late callbacks from already-dispatched writes continue the turn ONLY if the account is Active
    /// and the callback's generation matches the live generation; otherwise settle as AuditOnly.
    /// </summary>
    public static WorkerLateCallbackOutcome HandleLateWriteCallback(
        WorkerAccountRecord record,
        long callbackGen)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Status == WorkerAccountStatus.Active && callbackGen == record.AuthGen
            ? WorkerLateCallbackOutcome.ContinueTurn
            : WorkerLateCallbackOutcome.AuditOnly;
    }

    /// <summary>
    /// Worker R-11. Equivalent to <c>Formal.WorkerLifecycle.evaluateRoutineCheck</c>.
    /// </summary>
    public static WorkerRoutineDecision EvaluateRoutineCheck(WorkerRoutineCheckStatus status) =>
        status switch
        {
            WorkerRoutineCheckStatus.ConfirmedActive => WorkerRoutineDecision.Run,
            WorkerRoutineCheckStatus.ConfirmedInactive => WorkerRoutineDecision.DisableAndStop,
            WorkerRoutineCheckStatus.UnreachableOrError => WorkerRoutineDecision.SkipFailClosedPreserveData,
            _ => WorkerRoutineDecision.SkipFailClosedPreserveData
        };
}
