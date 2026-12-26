namespace Longe.Core;

/// <summary>R-38. Where one worker process stands: started, ready for calls, or asked to stop.</summary>
public enum WorkerPhase { Starting, Ready, Stopping }

/// <summary>One worker process. <c>Run</c> numbers are never reused. <c>Taken</c> counts the calls handed to
/// it, which tells an idle timer that it is out of date. <c>Calls</c> are handed over and not ended yet.</summary>
public sealed record WorkerRun(long Run, long Generation, WorkerPhase Phase, bool Answered, long Taken, IReadOnlyList<long> Calls)
{
    public bool Equals(WorkerRun? other) => other != null && (Run,Generation,Phase,Answered,Taken) ==
        (other.Run,other.Generation,other.Phase,other.Answered,other.Taken) && Calls.SequenceEqual(other.Calls);
    public override int GetHashCode() => HashCode.Combine(Run,Phase,Taken,Calls.Count);
}

/// <summary>R-38..R-40, R-43. One application's worker as its supervisor sees it. <c>Live</c>: the application
/// is enabled, nothing is unresolved and Longe is not closing. <c>Waiting</c>: accepted, not handed over yet.
/// <c>Runs</c> and <c>Calls</c> are the next numbers. Mapping: Formal.AppWorker.State.</summary>
public sealed record WorkerState(bool Live, long Generation, bool Exporting, int Fails, WorkerRun? Run,
    IReadOnlyList<long> Waiting, long Runs, long Calls)
{
    /// <summary>R-40. After this many failed starts in a row Longe stops trying by itself.</summary>
    public const int Limit = 3;

    public static readonly WorkerState Initial = new(false,0,false,0,null,[],0,0);

    /// <summary>T-54.</summary>
    public bool Held => Fails >= Limit;

    /// <summary>R-39. Whether an application with a worker counts as running. Its pages do not matter.</summary>
    public bool Serving => Live && !Held;

    public bool Equals(WorkerState? other) => other != null && (Live,Generation,Exporting,Fails,Runs,Calls) ==
        (other.Live,other.Generation,other.Exporting,other.Fails,other.Runs,other.Calls) &&
        Equals(Run,other.Run) && Waiting.SequenceEqual(other.Waiting);
    public override int GetHashCode() => HashCode.Combine(Live,Generation,Fails,Runs,Calls,Waiting.Count);
}

/// <summary>What the supervisor is told. Mapping: Formal.AppWorker.Event.</summary>
public abstract record WorkerEvent
{
    /// <summary>This generation of the application began, or ended.</summary>
    public sealed record On(long Generation) : WorkerEvent;
    public sealed record Off : WorkerEvent;
    /// <summary>A call was accepted, from an interface or from the application's own page.</summary>
    public sealed record Call : WorkerEvent;
    public sealed record Ready(long Run) : WorkerEvent;
    public sealed record Answer(long Run, long Number) : WorkerEvent;
    /// <summary>The operating system reported that this process is gone.</summary>
    public sealed record Exit(long Run) : WorkerEvent;
    /// <summary>Not ready in time.</summary>
    public sealed record Late(long Run) : WorkerEvent;
    public sealed record Idle(long Run, long Taken) : WorkerEvent;
    /// <summary>Asked to stop and still there.</summary>
    public sealed record Patience(long Run) : WorkerEvent;
    /// <summary>A call has taken as long as a call may.</summary>
    public sealed record Expire(long Number) : WorkerEvent;
    /// <summary>The owner asked to try once more.</summary>
    public sealed record Retry : WorkerEvent;
    /// <summary>R-43. An export began, or ended.</summary>
    public sealed record Hold : WorkerEvent;
    public sealed record Release : WorkerEvent;
}

/// <summary>What the supervisor then does, in order. Mapping: Formal.AppWorker.Effect.</summary>
public abstract record WorkerEffect
{
    public sealed record Start(long Run) : WorkerEffect;
    public sealed record Send(long Run, long Number) : WorkerEffect;
    /// <summary>Ask it to stop. <c>Kill</c> ends it with whatever it started.</summary>
    public sealed record Stop(long Run) : WorkerEffect;
    public sealed record Kill(long Run) : WorkerEffect;
    /// <summary>One call ends: with its answer, or as PROVIDER_FAILED, PROVIDER_STOPPED, WIRING_ENDED.</summary>
    public sealed record Deliver(long Number) : WorkerEffect;
    public sealed record Lost(long Number) : WorkerEffect;
    public sealed record Refused(long Number) : WorkerEffect;
    public sealed record Dropped(long Number) : WorkerEffect;
}

/// <summary>R-38..R-40, R-43. Pure supervision decisions, replayed against formal/Formal/AppWorker.lean.</summary>
public static class WorkerMachine
{
    private static readonly WorkerEffect[] Nothing = [];

    /// <summary>Mapping: step. One event, then whatever it leaves to be done.</summary>
    public static (WorkerState State, WorkerEffect[] Effects) Step(WorkerState state, WorkerEvent change)
    {
        var (applied,first) = Apply(state,change);
        var (settled,then) = Settle(applied);
        return (settled,[..first,..then]);
    }

    private static (WorkerState,WorkerEffect[]) Begin(WorkerState s) =>
        (s with { Run=new WorkerRun(s.Runs,s.Generation,WorkerPhase.Starting,false,0,[]),Runs=s.Runs + 1 },
            [new WorkerEffect.Start(s.Runs)]);

    // Mapping: settle. Held: everything that waits is refused. No process: one starts when a call waits and no
    // export runs. Exporting: a process with nothing in hand is asked to stop. Otherwise a ready process gets
    // every call that waits.
    private static (WorkerState,WorkerEffect[]) Settle(WorkerState s)
    {
        if (s.Held) return (s with { Waiting=[] },[..s.Waiting.Select(c => new WorkerEffect.Refused(c))]);
        if (s.Run is not { } run) return s.Live && !s.Exporting && s.Waiting.Count > 0 ? Begin(s) : (s,Nothing);
        if (s.Exporting) return run.Phase != WorkerPhase.Stopping && run.Calls.Count == 0 ?
            (s with { Run=run with { Phase=WorkerPhase.Stopping } },[new WorkerEffect.Stop(run.Run)]) : (s,Nothing);
        return run.Phase == WorkerPhase.Ready ?
            (s with { Run=run with { Calls=[..run.Calls,..s.Waiting],Taken=run.Taken + s.Waiting.Count },Waiting=[] },
                [..s.Waiting.Select(c => new WorkerEffect.Send(run.Run,c))]) : (s,Nothing);
    }

    private static long[] Without(IReadOnlyList<long> calls, long number) => calls.Where(c => c != number).ToArray();

    // Mapping: apply. An event about a process or a call that is not there changes nothing.
    private static (WorkerState,WorkerEffect[]) Apply(WorkerState s, WorkerEvent change)
    {
        var run = s.Run;
        switch (change)
        {
            case WorkerEvent.On on when !s.Live:
                // R-40. The same generation again, after an upgrade that did not take, keeps the count.
                return (s with { Live=true,Generation=on.Generation,Fails=on.Generation == s.Generation ? s.Fails : 0 },Nothing);
            case WorkerEvent.Off:
                return (s with { Live=false,Waiting=[],Run=run == null ? null : run with { Phase=WorkerPhase.Stopping,Calls=[] } },
                    [..s.Waiting.Concat(run?.Calls ?? []).Select(c => new WorkerEffect.Dropped(c)),
                     ..run is { Phase: not WorkerPhase.Stopping } ? [new WorkerEffect.Stop(run.Run)] : Nothing]);
            case WorkerEvent.Call:
                return s.Serving ? (s with { Calls=s.Calls + 1,Waiting=[..s.Waiting,s.Calls] },Nothing) :
                    (s with { Calls=s.Calls + 1 },[new WorkerEffect.Refused(s.Calls)]);
            case WorkerEvent.Ready ready when run?.Run == ready.Run && run.Phase == WorkerPhase.Starting:
                return (s with { Run=run with { Phase=WorkerPhase.Ready } },Nothing);
            case WorkerEvent.Answer answer when run?.Run == answer.Run && run.Calls.Contains(answer.Number):
                return (s with { Fails=0,Run=run with { Calls=Without(run.Calls,answer.Number),Answered=true } },
                    [new WorkerEffect.Deliver(answer.Number)]);
            case WorkerEvent.Exit exit when run?.Run == exit.Run:
                // T-53. It ended before its first answer, and nobody had asked it to.
                return (s with { Run=null,Fails=run.Phase == WorkerPhase.Stopping || run.Answered ? s.Fails : s.Fails + 1 },
                    [..run.Calls.Select(c => new WorkerEffect.Lost(c))]);
            case WorkerEvent.Late late when run?.Run == late.Run && run.Phase == WorkerPhase.Starting:
                return (s with { Fails=s.Fails + 1,Run=run with { Phase=WorkerPhase.Stopping } },[new WorkerEffect.Kill(run.Run)]);
            case WorkerEvent.Idle idle when run?.Run == idle.Run && run.Taken == idle.Taken &&
                    run.Phase == WorkerPhase.Ready && run.Calls.Count == 0:
                return (s with { Run=run with { Phase=WorkerPhase.Stopping } },[new WorkerEffect.Stop(run.Run)]);
            case WorkerEvent.Patience patience when run?.Run == patience.Run && run.Phase == WorkerPhase.Stopping:
                return (s,[new WorkerEffect.Kill(run.Run)]);
            case WorkerEvent.Expire expire when s.Waiting.Contains(expire.Number):
                return (s with { Waiting=Without(s.Waiting,expire.Number) },[new WorkerEffect.Lost(expire.Number)]);
            case WorkerEvent.Expire expire when run != null && run.Calls.Contains(expire.Number):
                return (s with { Run=run with { Calls=Without(run.Calls,expire.Number) } },[new WorkerEffect.Lost(expire.Number)]);
            case WorkerEvent.Retry when s is { Live:true,Held:true,Exporting:false,Run:null }:
                return Begin(s with { Fails=WorkerState.Limit - 1 });
            case WorkerEvent.Hold:
                return (s with { Exporting=true },Nothing);
            case WorkerEvent.Release:
                return (s with { Exporting=false },Nothing);
            default:
                return (s,Nothing);
        }
    }
}
