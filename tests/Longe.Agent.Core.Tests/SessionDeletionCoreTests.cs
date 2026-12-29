using Longe.Agent.Core;
using Xunit;

namespace Longe.Agent.Core.Tests;

// D-113, R-12, R-58 (#303). Direct unit tests for the pure two-phase session deletion state machine.
public sealed class SessionDeletionCoreTests
{
    [Fact]
    public void DecideReserve_EnforcesTrustedArchivedIdleAndUnpausedPreconditions()
    {
        var valid = new SessionDeletionReserveRequest(
            TrustedEntry: true, Archived: true, StoragePaused: false,
            Busy: false, HasUnresolvedOp: false, HasPendingDecision: false);

        Assert.Equal(SessionDeletionReserveOutcome.Allow,
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Present, valid));
        Assert.Null(SessionDeletionCore.ErrorCodeFor(SessionDeletionReserveOutcome.Allow));

        Assert.Equal("DENIED", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Present, valid with { TrustedEntry = false })));
        Assert.Equal("STORAGE_PAUSED", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Present, valid with { StoragePaused = true })));
        Assert.Equal("NO_SESSION", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Absent, valid)));
        Assert.Equal("DELETING", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Reserved, valid)));
        Assert.Equal("DELETING", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Committing, valid)));
        Assert.Equal("NOT_ARCHIVED", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Present, valid with { Archived = false })));
        Assert.Equal("BUSY", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Present, valid with { Busy = true })));
        Assert.Equal("RESULT_UNKNOWN", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Present, valid with { HasUnresolvedOp = true })));
        Assert.Equal("PENDING", SessionDeletionCore.ErrorCodeFor(
            SessionDeletionCore.DecideReserve(SessionDeletionLife.Present, valid with { HasPendingDecision = true })));
    }

    [Fact]
    public void FullTwoPhaseLifecycle_EveryStepCrashRecoveryAndShutdownConvergeWithoutCorruption()
    {
        var req = new SessionDeletionReserveRequest(
            TrustedEntry: true, Archived: true, StoragePaused: false,
            Busy: false, HasUnresolvedOp: false, HasPendingDecision: false);

        var s0 = new SessionDeletionState(
            SessionDeletionLife.Present,
            new SessionDeletionDiskState(HasEvents: true, HasHead: true, HasSidecar: true, HasDeletingMarker: false));
        var s1 = SessionDeletionCore.StepReserve(s0, req);
        var s2 = SessionDeletionCore.StepBeginCommit(s1);
        var s3 = SessionDeletionCore.StepCommit(s2, SessionDeletionCommitStep.RemoveSidecar);
        var s4 = SessionDeletionCore.StepCommit(s3, SessionDeletionCommitStep.RemoveHead);
        var s5 = SessionDeletionCore.StepCommit(s4, SessionDeletionCommitStep.RemoveEvents);
        var s6 = SessionDeletionCore.StepCommit(s5, SessionDeletionCommitStep.RemoveMarker);

        Assert.Equal(SessionDeletionCore.CleanAbsent, s6);

        // Removing marker out-of-order before events are deleted must be ignored.
        var premature = SessionDeletionCore.StepCommit(s3, SessionDeletionCommitStep.RemoveMarker);
        Assert.Equal(s3, premature);

        foreach (var state in new[] { s0, s1, s2, s3, s4, s5, s6 })
        {
            Assert.True(SessionDeletionCore.WellFormed(state));
            Assert.NotEqual(SessionDeletionObserverView.Broken, SessionDeletionCore.ObserveDisk(state.Disk));

            var recovered = SessionDeletionCore.StepCrashAndRecover(state);
            Assert.True(SessionDeletionCore.WellFormed(recovered));
            Assert.NotEqual(SessionDeletionObserverView.Broken, SessionDeletionCore.ObserveDisk(recovered.Disk));
            if (state.Disk.HasDeletingMarker)
                Assert.Equal(SessionDeletionCore.CleanAbsent, recovered);
            else if (state.Disk.HasEvents)
                Assert.Equal(SessionDeletionLife.Present, recovered.Life);
            else
                Assert.Equal(SessionDeletionCore.CleanAbsent, recovered);

            var drained = SessionDeletionCore.StepShutdown(state);
            Assert.True(SessionDeletionCore.WellFormed(drained));
            Assert.NotEqual(SessionDeletionLife.Reserved, drained.Life);
            Assert.NotEqual(SessionDeletionLife.Committing, drained.Life);
            Assert.False(drained.Disk.HasDeletingMarker);
        }

        // Release returns reserved back to present cleanly.
        var released = SessionDeletionCore.StepRelease(s1);
        Assert.Equal(s0, released);
    }

    [Fact]
    public void SharedAttachment_NeverDeleted()
    {
        Assert.Equal(SessionDeletionAttachmentAction.KeepShared,
            SessionDeletionCore.DecideAttachmentCleanup(referencedByDeletedSession: true, sharedByOtherSession: true));
        Assert.Equal(SessionDeletionAttachmentAction.KeepShared,
            SessionDeletionCore.DecideAttachmentCleanup(referencedByDeletedSession: false, sharedByOtherSession: true));
        Assert.Equal(SessionDeletionAttachmentAction.KeepShared,
            SessionDeletionCore.DecideAttachmentCleanup(referencedByDeletedSession: false, sharedByOtherSession: false));
        Assert.Equal(SessionDeletionAttachmentAction.DeleteExclusive,
            SessionDeletionCore.DecideAttachmentCleanup(referencedByDeletedSession: true, sharedByOtherSession: false));
    }
}
