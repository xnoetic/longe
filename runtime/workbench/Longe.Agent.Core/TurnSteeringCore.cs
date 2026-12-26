namespace Longe.Agent.Core;

// R-2 / R-3 / R-10 / R-16 / R-17 / R-25 / R-51 · D-109 · #278.
// Pure, deterministic turn-steering state machine mirrored 1-to-1 by Formal.TurnSteering.

public enum SteerExecutorKind
{
    Longe = 0,
    Liupei = 1,
    LocalAgent = 2
}

public enum SteerTurnPhase
{
    Idle = 0,
    Accepted = 1,
    Running = 2,
    Waiting = 3,
    Stopping = 4,
    Completed = 5,
    Declined = 6,
    Failed = 7,
    Stopped = 8,
    Interrupted = 9
}

public enum SteerWaitKind
{
    None = 0,
    PlanConfirm = 1,
    ActionApproval = 2,
    DocApproval = 3,
    Question = 4
}

public enum SteerSlot
{
    Idle = 0,
    Accepted = 1,
    Running = 2,
    WaitingPlanConfirm = 3,
    WaitingActionApproval = 4,
    WaitingDocApproval = 5,
    WaitingQuestion = 6,
    Stopping = 7,
    Terminal = 8
}

public enum SeenSteerKind
{
    Missing = 0,
    Same = 1,
    Conflict = 2
}

public enum SteerAcceptVerdict
{
    Accepted = 0,
    Replayed = 1,
    Conflict = 2,
    UnsupportedExecutor = 3,
    WaitingPlanConfirm = 4,
    WaitingDecision = 5,
    NotRunning = 6,
    Stale = 7,
    QueueFull = 8
}

public enum SteerDeliverDecision
{
    Deliver = 0,
    Empty = 1,
    UnsafeBoundary = 2,
    StaleEgress = 3
}

public enum SteerDeliverVerdictKind
{
    Delivered = 0,
    Empty = 1,
    UnsafeBoundary = 2,
    StaleEgress = 3
}

public readonly record struct SteerBoundaryFacts(
    bool ToolsBalanced,
    bool NoPendingApproval,
    bool NoActiveIssuing,
    bool NotStreaming,
    bool NotWaitingPlan);

public readonly record struct SteerAuthority(
    int AccessMode,
    int ApprovedGrants,
    int ModelId,
    int DestinationId);

public readonly record struct SteerEntry(int RequestId, int Fingerprint);

public readonly record struct SteerDeliveredEntry(SteerEntry Entry, int Step);

public readonly record struct SteerDeliverVerdict(SteerDeliverVerdictKind Kind, int Count = 0);

public sealed record SteerTurnState(
    SteerExecutorKind Executor,
    SteerTurnPhase Phase,
    SteerWaitKind Wait,
    SteerAuthority Authority,
    IReadOnlyList<SteerEntry> Queue,
    IReadOnlyList<SteerDeliveredEntry> Delivered,
    IReadOnlyList<SteerEntry> NotDelivered,
    int NewTurnsStarted);

public abstract record SteerEvent;

public sealed record AcceptSteerEvent(SteerEntry Request, bool ValidBinding) : SteerEvent;

public sealed record DeliverSteersEvent(SteerBoundaryFacts Boundary, int Step, bool ValidEgress) : SteerEvent;

public sealed record SetPhaseSteerEvent(SteerTurnPhase NextPhase, SteerWaitKind NextWait) : SteerEvent;

public sealed record TerminateSteerEvent(SteerTurnPhase TerminalPhase) : SteerEvent;

public static class TurnSteeringCore
{
    /// <summary>D-109, #278. Maximum undelivered steering inputs queued per active turn.</summary>
    public const int MaxQueue = 4;

    public static bool IsTerminal(SteerTurnPhase phase) => phase is
        SteerTurnPhase.Completed or
        SteerTurnPhase.Declined or
        SteerTurnPhase.Failed or
        SteerTurnPhase.Stopped or
        SteerTurnPhase.Interrupted;

    public static SteerSlot SlotOf(SteerTurnPhase phase, SteerWaitKind wait) => (phase, wait) switch
    {
        (SteerTurnPhase.Idle, _) => SteerSlot.Idle,
        (SteerTurnPhase.Accepted, SteerWaitKind.None) => SteerSlot.Accepted,
        (SteerTurnPhase.Running, SteerWaitKind.None) => SteerSlot.Running,
        (SteerTurnPhase.Waiting, SteerWaitKind.PlanConfirm) => SteerSlot.WaitingPlanConfirm,
        (SteerTurnPhase.Waiting, SteerWaitKind.ActionApproval) => SteerSlot.WaitingActionApproval,
        (SteerTurnPhase.Waiting, SteerWaitKind.DocApproval) => SteerSlot.WaitingDocApproval,
        (SteerTurnPhase.Waiting, SteerWaitKind.Question) => SteerSlot.WaitingQuestion,
        (SteerTurnPhase.Stopping, _) => SteerSlot.Stopping,
        (var p, _) when IsTerminal(p) => SteerSlot.Terminal,
        _ => SteerSlot.Idle
    };

    /// <summary>R-2 / D-109. Formal.TurnSteering.decideAccept.</summary>
    public static SteerAcceptVerdict DecideAccept(
        SeenSteerKind seen,
        SteerExecutorKind executor,
        SteerSlot slot,
        bool validBinding,
        bool queueFull) => seen switch
    {
        SeenSteerKind.Same => SteerAcceptVerdict.Replayed,
        SeenSteerKind.Conflict => SteerAcceptVerdict.Conflict,
        SeenSteerKind.Missing when executor != SteerExecutorKind.Longe => SteerAcceptVerdict.UnsupportedExecutor,
        SeenSteerKind.Missing when !validBinding => SteerAcceptVerdict.Stale,
        SeenSteerKind.Missing => slot switch
        {
            SteerSlot.WaitingPlanConfirm => SteerAcceptVerdict.WaitingPlanConfirm,
            SteerSlot.WaitingDocApproval or SteerSlot.WaitingQuestion => SteerAcceptVerdict.WaitingDecision,
            SteerSlot.Accepted or SteerSlot.Running or SteerSlot.WaitingActionApproval =>
                queueFull ? SteerAcceptVerdict.QueueFull : SteerAcceptVerdict.Accepted,
            _ => SteerAcceptVerdict.NotRunning
        },
        _ => throw new InvalidDataException("Unknown seen steer state.")
    };

    /// <summary>R-3 / R-10 / D-109. Formal.TurnSteering.isSafeBoundary.</summary>
    public static bool IsSafeBoundary(SteerSlot slot, SteerBoundaryFacts boundary) =>
        slot == SteerSlot.Running &&
        boundary.ToolsBalanced &&
        boundary.NoPendingApproval &&
        boundary.NoActiveIssuing &&
        boundary.NotStreaming &&
        boundary.NotWaitingPlan;

    /// <summary>R-3 / D-109. Formal.TurnSteering.decideDeliver.</summary>
    public static SteerDeliverDecision DecideDeliver(bool hasQueued, bool safeBoundary, bool validEgress)
    {
        if (!hasQueued) return SteerDeliverDecision.Empty;
        if (!safeBoundary) return SteerDeliverDecision.UnsafeBoundary;
        if (!validEgress) return SteerDeliverDecision.StaleEgress;
        return SteerDeliverDecision.Deliver;
    }

    public static SteerTurnState InitTurn(SteerExecutorKind executor, SteerAuthority authority) =>
        new(executor, SteerTurnPhase.Accepted, SteerWaitKind.None, authority, [], [], [], 0);

    public static SeenSteerKind SeenOf(SteerTurnState state, SteerEntry req)
    {
        foreach (var existing in state.Queue)
            if (existing.RequestId == req.RequestId)
                return existing.Fingerprint == req.Fingerprint ? SeenSteerKind.Same : SeenSteerKind.Conflict;
        foreach (var item in state.Delivered)
            if (item.Entry.RequestId == req.RequestId)
                return item.Entry.Fingerprint == req.Fingerprint ? SeenSteerKind.Same : SeenSteerKind.Conflict;
        foreach (var existing in state.NotDelivered)
            if (existing.RequestId == req.RequestId)
                return existing.Fingerprint == req.Fingerprint ? SeenSteerKind.Same : SeenSteerKind.Conflict;
        return SeenSteerKind.Missing;
    }

    public static (SteerAcceptVerdict Verdict, SteerTurnState State) Accept(
        SteerTurnState state, SteerEntry req, bool validBinding)
    {
        var verdict = DecideAccept(
            SeenOf(state, req),
            state.Executor,
            SlotOf(state.Phase, state.Wait),
            validBinding,
            state.Queue.Count >= MaxQueue);
        if (verdict != SteerAcceptVerdict.Accepted)
            return (verdict, state);
        return (SteerAcceptVerdict.Accepted, state with { Queue = [..state.Queue, req] });
    }

    public static (SteerDeliverVerdict Verdict, SteerTurnState State) Deliver(
        SteerTurnState state, SteerBoundaryFacts boundary, int stepNum, bool validEgress)
    {
        var decision = DecideDeliver(
            state.Queue.Count > 0,
            IsSafeBoundary(SlotOf(state.Phase, state.Wait), boundary),
            validEgress);
        return decision switch
        {
            SteerDeliverDecision.Empty => (new(SteerDeliverVerdictKind.Empty), state),
            SteerDeliverDecision.UnsafeBoundary => (new(SteerDeliverVerdictKind.UnsafeBoundary), state),
            SteerDeliverDecision.StaleEgress => (new(SteerDeliverVerdictKind.StaleEgress), state),
            SteerDeliverDecision.Deliver => (
                new(SteerDeliverVerdictKind.Delivered, state.Queue.Count),
                state with
                {
                    Queue = [],
                    Delivered = [..state.Delivered, ..state.Queue.Select(e => new SteerDeliveredEntry(e, stepNum))]
                }),
            _ => throw new InvalidDataException("Unknown deliver decision.")
        };
    }

    public static (bool Changed, SteerTurnState State) Terminate(
        SteerTurnState state, SteerTurnPhase terminalPhase)
    {
        if (!IsTerminal(terminalPhase) || IsTerminal(state.Phase) || state.Phase == SteerTurnPhase.Idle)
            return (false, state);
        return (true, state with
        {
            Phase = terminalPhase,
            Wait = SteerWaitKind.None,
            Queue = [],
            NotDelivered = [..state.NotDelivered, ..state.Queue]
        });
    }

    public static SteerTurnState Step(SteerTurnState state, SteerEvent ev) => ev switch
    {
        AcceptSteerEvent a => Accept(state, a.Request, a.ValidBinding).State,
        DeliverSteersEvent d => Deliver(state, d.Boundary, d.Step, d.ValidEgress).State,
        SetPhaseSteerEvent p =>
            IsTerminal(state.Phase) || IsTerminal(p.NextPhase) || p.NextPhase == SteerTurnPhase.Idle
                ? state
                : state with { Phase = p.NextPhase, Wait = p.NextWait },
        TerminateSteerEvent t => Terminate(state, t.TerminalPhase).State,
        _ => throw new InvalidDataException("Unknown steer event.")
    };

    public static SteerTurnState Run(SteerTurnState initial, IEnumerable<SteerEvent> events)
    {
        var current = initial;
        foreach (var ev in events)
            current = Step(current, ev);
        return current;
    }

    public static string? RejectionErrorCode(SteerAcceptVerdict verdict) => verdict switch
    {
        SteerAcceptVerdict.Accepted or SteerAcceptVerdict.Replayed => null,
        SteerAcceptVerdict.Conflict => "CONFLICT",
        SteerAcceptVerdict.UnsupportedExecutor => "UNSUPPORTED",
        SteerAcceptVerdict.WaitingPlanConfirm => "STEER_WAITING_PLAN",
        SteerAcceptVerdict.WaitingDecision => "STEER_WAITING_DECISION",
        SteerAcceptVerdict.QueueFull => "STEER_QUEUE_FULL",
        SteerAcceptVerdict.NotRunning or SteerAcceptVerdict.Stale => "STALE",
        _ => "STALE"
    };
}
