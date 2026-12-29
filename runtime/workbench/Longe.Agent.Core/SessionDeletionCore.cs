namespace Longe.Agent.Core;

// D-113, R-12, R-58 (#303). Pure two-phase session deletion reservation, concurrent-op gate,
// crash-recovery convergence, clean shutdown drain, and cross-session shared-attachment guard.
// Mirrored 1-to-1 by formal/Formal/SessionDeletion.lean and replayed exhaustively via
// formal/vectors/session-deletion-vectors.json (652 vectors).

public enum SessionDeletionLife
{
    Absent,
    Present,
    Reserved,
    Committing
}

public readonly record struct SessionDeletionReserveRequest(
    bool TrustedEntry,
    bool Archived,
    bool StoragePaused,
    bool Busy,
    bool HasUnresolvedOp,
    bool HasPendingDecision);

public enum SessionDeletionReserveOutcome
{
    Allow,
    DenyUntrusted,
    DenyStoragePaused,
    DenyMissing,
    DenyAlreadyDeleting,
    DenyNotArchived,
    DenyBusy,
    DenyUnresolvedOp,
    DenyPendingDecision
}

public enum SessionDeletionConcurrentOp
{
    Create,
    Append,
    Fork,
    Organize,
    Read
}

public enum SessionDeletionOpVerdict
{
    Allow,
    RejectDeleting,
    RejectAbsent
}

public readonly record struct SessionDeletionDiskState(
    bool HasEvents,
    bool HasHead,
    bool HasSidecar,
    bool HasDeletingMarker);

public readonly record struct SessionDeletionState(
    SessionDeletionLife Life,
    SessionDeletionDiskState Disk);

public enum SessionDeletionCommitStep
{
    RemoveSidecar,
    RemoveHead,
    RemoveEvents,
    RemoveMarker
}

public enum SessionDeletionObserverView
{
    Absent,
    Present,
    Broken
}

public enum SessionDeletionAttachmentAction
{
    DeleteExclusive,
    KeepShared
}

public static class SessionDeletionCore
{
    public static SessionDeletionDiskState CleanAbsentDisk { get; } =
        new(HasEvents: false, HasHead: false, HasSidecar: false, HasDeletingMarker: false);

    public static SessionDeletionState CleanAbsent { get; } =
        new(SessionDeletionLife.Absent, CleanAbsentDisk);

    /// <summary>D-113, R-12. Precondition gate for reserving a session for permanent deletion.</summary>
    public static SessionDeletionReserveOutcome DecideReserve(
        SessionDeletionLife life,
        SessionDeletionReserveRequest req)
    {
        if (!req.TrustedEntry) return SessionDeletionReserveOutcome.DenyUntrusted;
        if (req.StoragePaused) return SessionDeletionReserveOutcome.DenyStoragePaused;
        return life switch
        {
            SessionDeletionLife.Absent => SessionDeletionReserveOutcome.DenyMissing,
            SessionDeletionLife.Reserved or SessionDeletionLife.Committing =>
                SessionDeletionReserveOutcome.DenyAlreadyDeleting,
            SessionDeletionLife.Present =>
                !req.Archived ? SessionDeletionReserveOutcome.DenyNotArchived :
                req.Busy ? SessionDeletionReserveOutcome.DenyBusy :
                req.HasUnresolvedOp ? SessionDeletionReserveOutcome.DenyUnresolvedOp :
                req.HasPendingDecision ? SessionDeletionReserveOutcome.DenyPendingDecision :
                SessionDeletionReserveOutcome.Allow,
            _ => SessionDeletionReserveOutcome.DenyMissing
        };
    }

    public static string? ErrorCodeFor(SessionDeletionReserveOutcome outcome) => outcome switch
    {
        SessionDeletionReserveOutcome.Allow => null,
        SessionDeletionReserveOutcome.DenyUntrusted => "DENIED",
        SessionDeletionReserveOutcome.DenyStoragePaused => "STORAGE_PAUSED",
        SessionDeletionReserveOutcome.DenyMissing => "NO_SESSION",
        SessionDeletionReserveOutcome.DenyAlreadyDeleting => "DELETING",
        SessionDeletionReserveOutcome.DenyNotArchived => "NOT_ARCHIVED",
        SessionDeletionReserveOutcome.DenyBusy => "BUSY",
        SessionDeletionReserveOutcome.DenyUnresolvedOp => "RESULT_UNKNOWN",
        SessionDeletionReserveOutcome.DenyPendingDecision => "PENDING",
        _ => "DENIED"
    };

    /// <summary>D-113, R-12. Concurrent operation gate while a deletion reservation is held.</summary>
    public static SessionDeletionOpVerdict CheckConcurrentOp(
        SessionDeletionLife life,
        SessionDeletionConcurrentOp op) => (life, op) switch
    {
        (SessionDeletionLife.Absent, SessionDeletionConcurrentOp.Create) => SessionDeletionOpVerdict.Allow,
        (SessionDeletionLife.Absent, _) => SessionDeletionOpVerdict.RejectAbsent,
        (SessionDeletionLife.Present, _) => SessionDeletionOpVerdict.Allow,
        (SessionDeletionLife.Reserved, SessionDeletionConcurrentOp.Read) => SessionDeletionOpVerdict.Allow,
        (SessionDeletionLife.Reserved, _) => SessionDeletionOpVerdict.RejectDeleting,
        (SessionDeletionLife.Committing, _) => SessionDeletionOpVerdict.RejectDeleting,
        _ => SessionDeletionOpVerdict.RejectDeleting
    };

    /// <summary>D-113. Read-only observer view across intermediate deletion disk states.</summary>
    public static SessionDeletionObserverView ObserveDisk(SessionDeletionDiskState disk)
    {
        if (disk.HasDeletingMarker)
            return disk.HasEvents ? SessionDeletionObserverView.Present : SessionDeletionObserverView.Absent;
        if (disk.HasEvents)
            return SessionDeletionObserverView.Present;
        return disk.HasHead ? SessionDeletionObserverView.Broken : SessionDeletionObserverView.Absent;
    }

    /// <summary>D-113. Startup recovery convergence rule matching Journal.CompletePendingDeletions.</summary>
    public static SessionDeletionState RecoverFromDisk(SessionDeletionDiskState disk)
    {
        if (disk.HasDeletingMarker) return CleanAbsent;
        if (disk.HasEvents) return new SessionDeletionState(SessionDeletionLife.Present, disk);
        return CleanAbsent;
    }

    /// <summary>D-113. Clean shutdown drain rule matching Journal.Dispose.</summary>
    public static SessionDeletionState DrainOnShutdown(SessionDeletionState state) => state.Life switch
    {
        SessionDeletionLife.Absent => CleanAbsent,
        SessionDeletionLife.Present => state,
        SessionDeletionLife.Reserved => new SessionDeletionState(
            SessionDeletionLife.Present,
            state.Disk with { HasDeletingMarker = false }),
        SessionDeletionLife.Committing => CleanAbsent,
        _ => CleanAbsent
    };

    public static SessionDeletionState StepReserve(
        SessionDeletionState state,
        SessionDeletionReserveRequest req) =>
        DecideReserve(state.Life, req) == SessionDeletionReserveOutcome.Allow
            ? new SessionDeletionState(SessionDeletionLife.Reserved, state.Disk with { HasDeletingMarker = true })
            : state;

    public static SessionDeletionState StepRelease(SessionDeletionState state) =>
        state.Life == SessionDeletionLife.Reserved
            ? new SessionDeletionState(SessionDeletionLife.Present, state.Disk with { HasDeletingMarker = false })
            : state;

    public static SessionDeletionState StepBeginCommit(SessionDeletionState state) =>
        state.Life == SessionDeletionLife.Reserved
            ? state with { Life = SessionDeletionLife.Committing }
            : state;

    public static SessionDeletionState StepCommit(
        SessionDeletionState state,
        SessionDeletionCommitStep step)
    {
        if (state.Life != SessionDeletionLife.Committing) return state;
        return step switch
        {
            SessionDeletionCommitStep.RemoveSidecar =>
                new SessionDeletionState(SessionDeletionLife.Committing, state.Disk with { HasSidecar = false }),
            SessionDeletionCommitStep.RemoveHead =>
                new SessionDeletionState(SessionDeletionLife.Committing, state.Disk with { HasHead = false }),
            SessionDeletionCommitStep.RemoveEvents =>
                new SessionDeletionState(SessionDeletionLife.Committing, state.Disk with { HasEvents = false }),
            SessionDeletionCommitStep.RemoveMarker =>
                !state.Disk.HasSidecar && !state.Disk.HasHead && !state.Disk.HasEvents
                    ? CleanAbsent
                    : state,
            _ => state
        };
    }

    public static SessionDeletionState StepCrashAndRecover(SessionDeletionState state) =>
        RecoverFromDisk(state.Disk);

    public static SessionDeletionState StepShutdown(SessionDeletionState state) =>
        DrainOnShutdown(state);

    public static bool WellFormed(SessionDeletionState state) => state.Life switch
    {
        SessionDeletionLife.Absent =>
            !state.Disk.HasEvents && !state.Disk.HasHead && !state.Disk.HasSidecar && !state.Disk.HasDeletingMarker,
        SessionDeletionLife.Present => state.Disk.HasEvents && !state.Disk.HasDeletingMarker,
        SessionDeletionLife.Reserved => state.Disk.HasEvents && state.Disk.HasDeletingMarker,
        SessionDeletionLife.Committing => state.Disk.HasDeletingMarker,
        _ => false
    };

    /// <summary>D-113. Shared attachment/artifact protection across surviving sessions.</summary>
    public static SessionDeletionAttachmentAction DecideAttachmentCleanup(
        bool referencedByDeletedSession,
        bool sharedByOtherSession) =>
        referencedByDeletedSession && !sharedByOtherSession
            ? SessionDeletionAttachmentAction.DeleteExclusive
            : SessionDeletionAttachmentAction.KeepShared;
}
