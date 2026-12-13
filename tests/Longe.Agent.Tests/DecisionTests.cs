using Longe.Agent;

namespace Longe.Agent.Tests;

// Independent counterexamples in workbench/06-acceptance.md. No model or file service.
public sealed class DecisionTests
{
    [Fact]
    public void T04_AcceptedAndVoidedRequestsDoNotRunAgain()
    {
        Assert.Equal(Admission.Accept, Decisions.Request(RequestState.Missing, true, true, false, false));
        Assert.Equal(Admission.Replay, Decisions.Request(RequestState.Accepted, true, true, true, true));
        Assert.Equal(Admission.Conflict, Decisions.Request(RequestState.Accepted, false, true, false, false));
        Assert.Equal(Admission.Seal, Decisions.Request(RequestState.Missing, true, true, false, true));
        Assert.Equal(Admission.Retired, Decisions.Request(RequestState.Voided, true, true, false, false));
        Assert.Equal(Admission.Stale, Decisions.Request(RequestState.Missing, true, false, false, false));
        Assert.Throws<InvalidDataException>(() => Decisions.Request((RequestState)999, true, true, false, false));
    }

    [Fact]
    public void T03_FirstValidDecisionWinsAndApprovalDoesNotPublish()
    {
        Assert.Null(Decisions.Step(OperationState.Review, OperationCommand.Approve, false));
        Assert.Null(Decisions.Step(OperationState.Rejected, OperationCommand.Approve, true));
        Assert.Null(Decisions.Step(OperationState.Approved, OperationCommand.Reject, true));
        Assert.Null(Decisions.Step(OperationState.Approved, OperationCommand.Dispatch, true));
        Assert.Null(Decisions.Step(OperationState.Prepared, OperationCommand.Dispatch, false));
        Assert.Null(Decisions.Step((OperationState)999, OperationCommand.Dispatch, true));
    }

    [Fact]
    public void T06_T07_RecoverySeparatesNeverIssuedFromPossiblyIssued()
    {
        Assert.Equal(OperationState.NotExecuted, Decisions.Step(OperationState.Prepared, OperationCommand.Recover, true));
        Assert.Equal(OperationState.Unknown, Decisions.Step(OperationState.Issuing, OperationCommand.Recover, true));
        Assert.Null(Decisions.Step(OperationState.Unknown, OperationCommand.ProvePublished, false));
        Assert.Equal(OperationState.Published, Decisions.Step(OperationState.Unknown, OperationCommand.ProvePublished, true));
        foreach (var state in Enum.GetValues<OperationState>())
        {
            var recovered = Decisions.Step(state, OperationCommand.Recover, true) ?? state;
            Assert.Null(Decisions.Step(recovered, OperationCommand.Dispatch, true));
        }
    }

    [Fact]
    public void T09_StopRequiresTerminationEvidenceAndLateCompletionCannotWin()
    {
        Assert.Equal(JobState.Stopping, Decisions.Advance(JobState.Waiting, JobSignal.Stop));
        Assert.Null(Decisions.Advance(JobState.Stopping, JobSignal.Finish));
        Assert.Equal(JobState.Stopped, Decisions.Advance(JobState.Stopping, JobSignal.Halted));
        Assert.Null(Decisions.Advance(JobState.Stopped, JobSignal.Start));
        Assert.Null(Decisions.Advance(JobState.Interrupted, JobSignal.Resume));
    }
}
