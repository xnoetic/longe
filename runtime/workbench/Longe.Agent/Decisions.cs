namespace Longe.Agent;

// R-2, R-3, R-6, R-7. These are internal decisions, never values accepted from a client.
// Identity, binding and authenticated receipts must already be checked by the writer.
internal enum RequestState { Missing, Accepted, Voided }
internal enum Admission { Accept, Seal, Replay, Retired, Conflict, Stale, Busy }
internal enum JobState { Accepted, Running, Waiting, Stopping, Completed, Declined, Failed, Stopped, Interrupted }
internal enum JobSignal { Start, Prompt, Resume, Finish, Decline, Fail, Stop, Halted, Interrupt }
internal enum OperationState { Review, Approved, Prepared, Issuing, Rejected, Expired, Unknown, Published, NotExecuted }
internal enum OperationCommand { Approve, Reject, Prepare, Dispatch, Revoke, Recover, Lost, ProvePublished, ProveAbsent }

internal static class Decisions
{
    public static Admission Request(RequestState state, bool same, bool valid, bool busy, bool retire) =>
        state switch
        {
            RequestState.Accepted => same ? Admission.Replay : Admission.Conflict,
            RequestState.Voided => same ? Admission.Retired : Admission.Conflict,
            RequestState.Missing when !valid => Admission.Stale,
            RequestState.Missing when busy => Admission.Busy,
            RequestState.Missing => retire ? Admission.Seal : Admission.Accept,
            _ => throw new InvalidDataException("Unknown request state."),
        };

    public static JobState? Advance(JobState state, JobSignal signal) => (state, signal) switch
    {
        (JobState.Accepted, JobSignal.Start) => JobState.Running,
        (JobState.Running, JobSignal.Prompt) => JobState.Waiting,
        (JobState.Waiting, JobSignal.Resume) => JobState.Running,
        (JobState.Running, JobSignal.Finish) => JobState.Completed,
        (JobState.Waiting, JobSignal.Decline) => JobState.Declined,
        (JobState.Running or JobState.Waiting, JobSignal.Fail) => JobState.Failed,
        (JobState.Accepted or JobState.Running or JobState.Waiting, JobSignal.Stop) => JobState.Stopping,
        (JobState.Stopping, JobSignal.Halted) => JobState.Stopped,
        (JobState.Accepted or JobState.Running or JobState.Waiting or JobState.Stopping,
            JobSignal.Interrupt) => JobState.Interrupted,
        _ => null,
    };

    // Null is a rejection, not an implicit transition or a successful no-op.
    // The caller must durably append Issuing before acting and recheck at publication.
    public static OperationState? Step(OperationState state, OperationCommand command, bool valid) =>
        (state, command) switch
        {
            (OperationState.Review, OperationCommand.Approve) when valid => OperationState.Approved,
            (OperationState.Review, OperationCommand.Reject) when valid => OperationState.Rejected,
            (OperationState.Approved, OperationCommand.Prepare) when valid => OperationState.Prepared,
            (OperationState.Prepared, OperationCommand.Dispatch) when valid => OperationState.Issuing,
            (OperationState.Review or OperationState.Approved, OperationCommand.Recover or
                OperationCommand.Revoke) => OperationState.Expired,
            (OperationState.Prepared, OperationCommand.Recover or OperationCommand.Revoke)
                => OperationState.NotExecuted,
            (OperationState.Issuing, OperationCommand.Lost or OperationCommand.Recover or
                OperationCommand.Revoke) => OperationState.Unknown,
            (OperationState.Issuing or OperationState.Unknown, OperationCommand.ProvePublished)
                when valid => OperationState.Published,
            (OperationState.Issuing or OperationState.Unknown, OperationCommand.ProveAbsent)
                when valid => OperationState.NotExecuted,
            _ => null,
        };
}
