using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Agent;

// R-2, R-3, R-6, R-7, R-12. These are internal decisions, never values accepted from a client.
// Identity, binding and authenticated receipts must already be checked by the writer.
internal enum RequestState { Missing, Accepted, Voided }
internal enum Admission { Accept, Seal, Replay, Retired, Conflict, Stale, Busy }
[JsonConverter(typeof(JobStateJson))]
internal enum JobState { Accepted, Running, Waiting, Stopping, Completed, Declined, Failed, Stopped, Interrupted }
internal sealed class JobStateJson() : JsonStringEnumConverter<JobState>(JsonNamingPolicy.CamelCase, false);
internal enum JobSignal { Start, Prompt, Resume, Finish, Decline, Fail, Stop, Halted, Interrupt }
[JsonConverter(typeof(OperationStateJson))]
internal enum OperationState { Review, Approved, Prepared, Issuing, Rejected, Expired, Unknown, Published, NotExecuted }
internal sealed class OperationStateJson() : JsonStringEnumConverter<OperationState>(JsonNamingPolicy.CamelCase, false);
internal enum OperationCommand { Approve, Reject, Prepare, Dispatch, Revoke, Recover, Lost, ProvePublished, ProveAbsent }
// R-3, R-12. How one model attempt ended, as the trajectory shows it. Formal.Harness.Close.
internal enum AttemptClose { Settled, Failed, Stopped, NotStarted, Unknown }
internal enum AttemptRecordKind { Intent, Close, Phase }
// One journal record of a task, reduced to attempts and phases. Formal.Harness.Rec.
internal readonly record struct AttemptRecord(AttemptRecordKind Kind, AttemptClose Close=default, JobState Phase=default);
// What a reader knows after a journal prefix. Formal.Harness.Track.
internal readonly record struct AttemptTrack(bool Live, JobState Phase);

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

    // R-3, R-12. The end of an attempt that did not settle normally. Formal.Harness.abandon.
    // sent: the adapter accepted the request, so it may have left the process.
    // definite: a complete reply or a model error arrived. cancelled: the task is being stopped.
    public static AttemptClose Abandon(bool sent, bool definite, bool cancelled) =>
        !sent ? AttemptClose.NotStarted :
        cancelled ? AttemptClose.Stopped :
        definite ? AttemptClose.Failed : AttemptClose.Unknown;

    // R-5, S-6. A revoked grant or a disabled application keeps no partial reply.
    public static bool KeepsText(AttemptClose close, bool guarded) =>
        !guarded && close is AttemptClose.Failed or AttemptClose.Stopped or AttemptClose.Unknown;

    private static bool Legal(JobState from, JobState to) =>
        Enum.GetValues<JobSignal>().Any(signal => Advance(from, signal) == to);

    private static bool ClosesIn(JobState phase, AttemptClose close) => (phase, close) switch
    {
        (JobState.Running, AttemptClose.Stopped) => false,
        (JobState.Running, _) => true,
        (JobState.Stopping, AttemptClose.Stopped or AttemptClose.NotStarted or AttemptClose.Unknown) => true,
        _ => false,
    };

    // R-3, R-12. Journal check for one task, shared by the replay and the integration tests.
    // Attempts alternate with their end records, start only while running, and only a stop
    // request may arrive while one is open. Formal.Harness.follow.
    public static AttemptTrack? Follow(AttemptTrack track, AttemptRecord record) => record.Kind switch
    {
        AttemptRecordKind.Intent => !track.Live && track.Phase == JobState.Running ? track with { Live = true } : null,
        AttemptRecordKind.Close => track.Live && ClosesIn(track.Phase, record.Close) ? track with { Live = false } : null,
        AttemptRecordKind.Phase => Legal(track.Phase, record.Phase) && (!track.Live || record.Phase == JobState.Stopping)
            ? track with { Phase = record.Phase } : null,
        _ => throw new InvalidDataException("Unknown attempt record."),
    };
}
