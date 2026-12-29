using System.ComponentModel;
using System.Text.Json;
using System.Threading.Channels;

namespace Longe.Core;

/// <summary>R-38, R-40. How long a worker may take to get ready, stay without work, and take to stop.</summary>
internal sealed record WorkerLimits(TimeSpan Ready, TimeSpan Idle, TimeSpan Stop)
{
    internal static readonly WorkerLimits Default = new(TimeSpan.FromSeconds(10),TimeSpan.FromMinutes(5),TimeSpan.FromSeconds(3));
}

/// <summary>How a call to a worker ended: with an answer, or for one of the reasons in R-31, R-36 and R-40.</summary>
internal enum WorkerEnd { Answered, Failed, Refused, Dropped }

/// <summary>T-51, T-54. What the owner sees: <c>idle</c>, <c>running</c> or <c>held</c>. When held, why the last
/// start failed: <c>exited</c>, <c>late</c>, <c>program</c>, <c>files</c> or <c>runtime</c>.</summary>
public sealed record WorkerView(string State, string? Problem);

/// <summary>R-38..R-43. Looks after the worker of one application. Every decision is a step of
/// <see cref="WorkerMachine"/>, taken under one lock that is never held while waiting. What a step asks for is
/// done by a single loop, in order and holding no lock, so a callback may take the cross-application lock.</summary>
internal sealed class AppWorker : IAsyncDisposable
{
    private const string Folder = "private";

    private sealed record Asked(string? Interface, string Operation, JsonElement Input, string? CallerIdentity,
        bool CallerTrustedProxy, Action<WorkerEnd,JsonElement?> Done, Timer Expiry);

    private readonly Lock gate = new();
    private readonly string home;
    private readonly WorkerProgram program;
    private readonly WorkerLimits limits;
    private readonly Action<Exception> report;
    private readonly Channel<(WorkerEffect? Effect,JsonElement? Output)> work =
        Channel.CreateUnbounded<(WorkerEffect?,JsonElement?)>(new() { SingleReader=true });
    private readonly Task loop;

    // Guarded by gate.
    private readonly Dictionary<long,Asked> asked = [];
    private readonly List<(Func<WorkerState,bool> Reached,TaskCompletionSource Done)> watchers = [];
    private WorkerState state = WorkerState.Initial;
    private WorkerDeclaration? declaration;
    private string? problem;
    private (long Run,long Taken)? resting;
    private Timer? rest;
    private bool untidy;

    // Only the loop touches these.
    private WorkerProcess? process;
    private Timer? clock;

    /// <summary><c>place</c>: where its private folder is, the application's own folder or a fixed one (R-45).</summary>
    internal AppWorker(string application, string place, Func<string,byte[]?> supplied, Func<IEnumerable<string>> recorded,
        WorkerLimits limits, Action<Exception> report)
    {
        home = Path.Combine(place,Folder);
        program = new WorkerProgram(Path.Combine(application,WorkerProgram.Folder),supplied,recorded);
        (this.limits,this.report) = (limits,report);
        loop = Task.Run(RunAsync);
    }

    /// <summary>R-42. Its private folder. A worker holds the lock beside it while it runs.</summary>
    internal string Home => home;
    internal string LockFile => home + ".lock";

    /// <summary>R-42, R-45. Creates the private folder when it is missing.</summary>
    internal void Furnish()
    {
        DevelopmentProfile.EnsureFolder(Path.GetDirectoryName(home)!);
        DevelopmentProfile.EnsureFolder(home);
    }

    /// <summary>R-38. Follows the installation record: the generation that is enabled and the worker it brings.
    /// Null: not enabled, unresolved, or without a worker.</summary>
    internal void Follow(long generation, WorkerDeclaration? brings)
    {
        lock (gate)
        {
            if (state.Live && (brings == null || state.Generation != generation)) Tell(new WorkerEvent.Off());
            if (brings == null) return;
            declaration = brings;
            Tell(new WorkerEvent.On(generation));
        }
    }

    /// <summary>The record is settled. Programs it no longer refers to go as soon as no process uses them.</summary>
    internal void Settle()
    {
        program.Settle();
        lock (gate)
        {
            untidy = true;
            if (state.Run == null) work.Writer.TryWrite((null,null));
        }
    }

    /// <summary>R-39. The worker of this generation. Null when it has none, and its pages answer instead.</summary>
    internal WorkerState? Current(long generation)
    {
        lock (gate) return state.Live && state.Generation == generation ? state : null;
    }

    internal WorkerView? View()
    {
        lock (gate)
            return !state.Live ? null : state.Held ? new WorkerView("held",problem) :
                new WorkerView(state.Run == null ? "idle" : "running",null);
    }

    /// <summary>R-36, R-39 (#333). Asks the worker, starting it when needed. <c>callerIdentity</c> is filled by
    /// Longe Host for cross-application wiring calls and cannot be forged by caller input. <c>done</c> runs exactly
    /// once, later, on another thread and under no lock.</summary>
    internal void Call(string? name, string operation, JsonElement input, TimeSpan limit, Action<WorkerEnd,JsonElement?> done,
        string? callerIdentity = null, bool callerTrustedProxy = false)
    {
        lock (gate)
        {
            var number = state.Calls;
            asked.Add(number,new Asked(name,operation,input,callerIdentity,callerTrustedProxy,done,After(limit,new WorkerEvent.Expire(number))));
            Tell(new WorkerEvent.Call());
        }
    }

    /// <summary>R-40. One more try, once the last one is gone. Returns when it is ready or has failed.</summary>
    internal async Task RetryAsync()
    {
        await Until(s => (!s.Exporting && s.Run == null) || !s.Held || !s.Live);
        Tell(new WorkerEvent.Retry());
        await Until(s => s.Run is not { Phase:WorkerPhase.Starting });
    }

    /// <summary>R-43. Lets it finish what it has in hand, then keeps it away until <see cref="Release"/>.</summary>
    internal Task HoldAsync()
    {
        Tell(new WorkerEvent.Hold());
        return Until(s => s.Run == null);
    }

    internal void Release() => Tell(new WorkerEvent.Release());

    /// <summary>R-2, R-38. Starts a candidate's worker once, with an empty folder that is thrown away afterwards.
    /// It shows that the program starts, not that it can read what an older one left.</summary>
    internal async Task<bool> TryAsync(WorkerDeclaration candidate)
    {
        // The caller holds the cross-application lock until this returns.
        await Task.Yield();
        // One process at a time: the version in use goes first, and nothing starts it again before the record settles.
        Tell(new WorkerEvent.Off());
        await Until(s => s.Run == null);
        string? folder = null;
        try
        {
            folder = Directory.CreateTempSubdirectory("longe-trial-").FullName;
            var empty = Path.Combine(folder,Folder);
            DevelopmentProfile.EnsureFolder(empty);
            if (WorkerRuntime.Current() is not { } runtime || program.PrepareCandidate(candidate) is not { } files) return false;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var trial = WorkerProcess.Start(runtime.Starter,program.Settings(runtime.Settings),Path.Combine(files,candidate.Entry),
                empty,() => ready.TrySetResult(),(_,_) => { });
            var first = await Task.WhenAny(ready.Task,trial.Exited,Task.Delay(limits.Ready));
            trial.Stop();
            while (await Task.WhenAny(trial.Exited,Task.Delay(limits.Stop)) != trial.Exited) trial.Kill();
            return first == ready.Task;
        }
        catch (Exception error) when (Expected(error))
        {
            report(error);
            return false;
        }
        finally
        {
            try { if (folder != null) Directory.Delete(folder,recursive:true); }
            catch (Exception error) when (Expected(error)) { }
        }
    }

    /// <summary>R-38. Longe is closing: stop it, and return when it is gone.</summary>
    public async ValueTask DisposeAsync()
    {
        Tell(new WorkerEvent.Off());
        await Until(s => s.Run == null);
        work.Writer.TryComplete();
        await loop;
    }

    private static bool Expected(Exception error) =>
        error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or PlatformNotSupportedException;

    private Timer After(TimeSpan span, WorkerEvent change, string? cause = null) =>
        new(_ => Tell(change,cause:cause),null,span,Timeout.InfiniteTimeSpan);

    private Task Until(Func<WorkerState,bool> reached)
    {
        lock (gate)
        {
            if (reached(state)) return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            watchers.Add((reached,done));
            return done.Task;
        }
    }

    private void Tell(WorkerEvent change, JsonElement? output = null, string? cause = null)
    {
        lock (gate)
        {
            var before = state;
            (state,var effects) = WorkerMachine.Step(state,change);
            if (state.Fails > before.Fails) problem = cause ?? "exited";
            if (untidy && before.Run != null && state.Run == null) work.Writer.TryWrite((null,null));
            foreach (var effect in effects) work.Writer.TryWrite((effect,effect is WorkerEffect.Deliver ? output : null));
            // R-38. Counted from the moment it has nothing in hand.
            (long,long)? now = state is { Exporting:false,Run: { Phase:WorkerPhase.Ready,Calls.Count:0 } run } ? (run.Run,run.Taken) : null;
            if (now != resting)
            {
                rest?.Dispose();
                resting = now;
                rest = now is var (idle,taken) ? After(limits.Idle,new WorkerEvent.Idle(idle,taken)) : null;
            }
            foreach (var watcher in watchers.Where(w => w.Reached(state)).ToArray())
            {
                watchers.Remove(watcher);
                watcher.Done.TrySetResult();
            }
        }
    }

    private async Task RunAsync()
    {
        await foreach (var (effect,output) in work.Reader.ReadAllAsync())
        {
            try { Do(effect,output); }
            // Without this loop nothing would ever stop the process or end a call.
            catch (Exception error) when (error is not OutOfMemoryException) { report(error); }
        }
        clock?.Dispose();
    }

    private void Do(WorkerEffect? effect, JsonElement? output)
    {
        switch (effect)
        {
            case null: Tidy(); break;
            case WorkerEffect.Start start: Begin(start.Run); break;
            case WorkerEffect.Send send when Line(send.Number) is { } line: process?.Send(line); break;
            case WorkerEffect.Stop stop:
                process?.Stop();
                Clock(limits.Stop,new WorkerEvent.Patience(stop.Run));
                break;
            case WorkerEffect.Kill kill:
                process?.Kill();
                // Once more if it is still there. Everything that waits for it waits for its exit.
                Clock(limits.Stop,new WorkerEvent.Patience(kill.Run));
                break;
            case WorkerEffect.Deliver deliver: Finish(deliver.Number,WorkerEnd.Answered,output); break;
            case WorkerEffect.Lost lost: Finish(lost.Number,WorkerEnd.Failed); break;
            case WorkerEffect.Refused refused: Finish(refused.Number,WorkerEnd.Refused); break;
            case WorkerEffect.Dropped dropped: Finish(dropped.Number,WorkerEnd.Dropped); break;
        }
    }

    private void Clock(TimeSpan span, WorkerEvent change, string? cause = null)
    {
        clock?.Dispose();
        clock = After(span,change,cause);
    }

    // R-41. The files are compared with the signed digest here, before every start.
    private void Begin(long run)
    {
        WorkerDeclaration? brings;
        // Asked to stop before it was started.
        lock (gate) brings = state.Run is { Phase:WorkerPhase.Starting } now && now.Run == run ? declaration : null;
        string? cause = null;
        process = null;
        try
        {
            if (brings == null) { }
            else if (WorkerRuntime.Current() is not { } runtime) cause = "runtime";
            else if (program.Prepare(brings) is not { } files) cause = "program";
            else
            {
                Furnish();
                var started = WorkerProcess.Start(runtime.Starter,program.Settings(runtime.Settings),Path.Combine(files,brings.Entry),
                    home,() => Tell(new WorkerEvent.Ready(run)),(number,output) => Tell(new WorkerEvent.Answer(run,number),output));
                process = started;
                Clock(limits.Ready,new WorkerEvent.Late(run),"late");
                _ = started.Exited.ContinueWith(_ => Tell(new WorkerEvent.Exit(run)),TaskScheduler.Default);
                return;
            }
        }
        catch (Exception error) when (Expected(error))
        {
            report(error);
            cause = error is Win32Exception ? "runtime" : "files";
        }
        Tell(new WorkerEvent.Exit(run),cause:cause);
    }

    // R-36, R-39 (#333). Host fills callerIdentity (and trusted-proxy flag only for bundled workbench) on
    // cross-application wiring calls; caller input can never override it.
    private byte[]? Line(long number)
    {
        lock (gate)
            return !asked.TryGetValue(number,out var call) ? null : JsonSerializer.SerializeToUtf8Bytes(
                new WorkerCallMessage(number,call.Interface,call.Operation,call.Input,call.CallerIdentity,call.CallerTrustedProxy),
                CoreJsonContext.Strict.WorkerCallMessage);
    }

    private void Finish(long number, WorkerEnd end, JsonElement? output = null)
    {
        Asked? call;
        lock (gate)
            if (!asked.Remove(number,out call)) return;
        call.Expiry.Dispose();
        call.Done(end,output);
    }

    private void Tidy()
    {
        lock (gate)
        {
            // Its files are in use. This runs again when it is gone.
            if (!untidy || state.Run != null) return;
            untidy = false;
        }
        try { program.Tidy(); }
        // What cannot be removed now goes the next time the record changes.
        catch (Exception error) when (Expected(error) || error is HostError) { }
    }
}
