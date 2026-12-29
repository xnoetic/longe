using System.Security.Cryptography;
using System.Text;

namespace Longe.Terminal;

public sealed class TerminalError(string code) : Exception(code)
{
    public string Code { get; }=code;
}

/// <param name="Mark">R-23. The shell's own scripts put this in front of the typed line they report. Program
/// output cannot know it, so a window never offers to run text that a program merely printed.</param>
public sealed record TerminalView(string Id,string Shell,string Folder,int Cols,int Rows,string State,int? ExitCode,
    string? Control,string? Workspace=null,bool FallbackHome=false,string? Mark=null);
/// <summary>R-23. What every window shows about suggestions. The model part is null until the user turns it on.</summary>
public sealed record AssistView(bool History,bool Completion,string? Label,string? Destination,string? Issue);
public sealed record TerminalFrame(string Kind,string? Client=null,IReadOnlyList<TerminalView>? Terminals=null,
    AssistView? Assist=null,string? Id=null,byte[]? Data=null,bool Reset=false,bool Replay=false,int Cols=0,int Rows=0);

/// <summary>
/// S-45 to S-49. Every user terminal of this Host process. Windows only watch: a terminal outlives a
/// page reload and ends with its tab or with the Host. Nothing here is written to disk except the
/// start-up scripts in a private directory that is deleted on exit.
/// </summary>
public sealed class TerminalHub : IAsyncDisposable
{
    public const int MaxTerminals=16, MaxCols=500, MaxRows=200, MaxInput=64*1024;
    internal static readonly TimeSpan Unattended=TimeSpan.FromHours(2);

    private enum HubPhase { Idle, Active, Disposing, Closed }
    private enum EntryPhase { Running, Exited, Closing, Closed }
    private sealed record ModelBinding(string Label,string Destination,Func<string,CancellationToken,Task<string?>> Ask);
    private sealed record AssistState(bool History,bool Completion,ModelBinding? Model,string? Issue)
    {
        internal AssistView ToView()=>new(History,Completion,Model?.Label,Model?.Destination,Issue);
    }

    private sealed class Entry
    {
        internal required string Id;
        internal required TerminalView View;
        internal required string Own;
        internal readonly OutputRing Output=new();
        internal TerminalProcess? Process;
        internal SuggestionSocket? Socket;
        internal long IdleSince;
        internal EntryPhase Phase=EntryPhase.Running;
        internal bool Shown;
    }

    private readonly IReadOnlyList<string> helper;
    private readonly TimeProvider clock;
    private readonly Lock gate=new();
    private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    private readonly Dictionary<long,Task> discarding=new();
    private readonly HashSet<string> clients=new(StringComparer.Ordinal);
    private readonly ITimer sweep;
    private string? root;
    private ShellChoice[]? shells;
    private TaskCompletionSource pulse=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long version=1;
    private long discardSeq;
    private HubPhase hubPhase=HubPhase.Idle;
    private Task? disposeTask;
    private AssistState assist=new(true,true,null,null);

    /// <param name="helperCommand">How a shell without Unix sockets starts <see cref="SuggestionClient"/>.</param>
    public TerminalHub(IReadOnlyList<string> helperCommand,TimeProvider? time=null)
    {
        helper=helperCommand;
        clock=time ?? TimeProvider.System;
        sweep=clock.CreateTimer(_=>Sweep(),null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
    }

    /// <summary>Tests replace the inherited environment so that no real shell configuration is read.</summary>
    internal System.Collections.IDictionary? Inherited { get; init; }

    public IReadOnlyList<ShellChoice> Shells=>shells??=ShellCatalog.Find();
    public AssistView Assist { get { lock (gate) return assist.ToView(); } }
    public IReadOnlyList<TerminalView> ActiveTerminals()
    {
        lock (gate)
            return entries.Values
                .Where(e => e.Phase == EntryPhase.Running)
                .Select(e => e.View)
                .ToArray();
    }

    // R-55 (#230). Read-only snapshot of active terminal working directories for worktree cleanup protection.
    public IReadOnlyList<string> ActiveFolders()
    {
        lock (gate)
            return entries.Values
                .Where(e=>e.Phase==EntryPhase.Running && !string.IsNullOrWhiteSpace(e.View.Folder))
                .Select(e=>e.View.Folder)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
    }
    internal string? RunDirectory { get { lock (gate) return root; } }
    internal int Pid(string id) { lock (gate) return entries[id].Process!.Pid; }

    public TerminalView Open(string client,string? shell,string folder,int cols,int rows,string? workspace=null,bool fallbackHome=false)
    {
        var choice=shell==null ? Shells.FirstOrDefault() : Shells.FirstOrDefault(s=>s.Path==shell);
        if (choice==null || OperatingSystem.IsWindows()) throw new TerminalError("NO_SHELL");
        if (!Path.IsPathFullyQualified(folder) || folder.Contains('\0') || !Directory.Exists(folder))
            throw new TerminalError("NO_FOLDER");
        CheckSize(cols,rows);
        var scope=string.IsNullOrWhiteSpace(workspace) ? null : workspace.Trim();
        if (scope!=null && scope.Length>128) throw new TerminalError("BAD_INPUT");
        (long Key,Entry Entry,TaskCompletionSource Done)? failedDiscard=null;
        TerminalView opened=null!;
        lock (gate)
        {
            Known(client);
            if (entries.Count>=MaxTerminals) throw new TerminalError("TERMINAL_LIMIT");
            if (hubPhase==HubPhase.Idle)
            {
                // Owner only. Temporary names are random and the directory must be new.
                var fresh=Directory.CreateTempSubdirectory("longe-").FullName;
                try { ShellCatalog.Publish(Path.Combine(fresh,"scripts"),helper); }
                catch
                {
                    try { Directory.Delete(fresh,true); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    throw;
                }
                root=fresh;
                hubPhase=HubPhase.Active;
            }
            var id=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var own=Path.Combine(root!,id[..8]);
            Directory.CreateDirectory(own,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var mark=ShellCatalog.Reports(choice) ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : null;
            var entry=new Entry
            {
                Id=id,Own=own,IdleSince=clock.GetTimestamp(),
                View=new(id,choice.Name,folder,cols,rows,"running",null,client,scope,fallbackHome,mark)
            };
            WriteSources(entry);
            var (args,extra)=ShellCatalog.Launch(choice,Path.Combine(root!,"scripts"),own,mark,Inherited);
            var env=ShellCatalog.Environments(Inherited);
            foreach (var (key,value) in extra) env[key]=value;
            env["PWD"]=folder;
            try
            {
                entry.Socket=SuggestionSocket.Open(own,SuggestAsync);
                entry.Process=new TerminalProcess(choice.Path,args,env,folder,cols,rows,bytes=>
                {
                    entry.Output.Append(bytes);
                    Pulse();
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                entry.Phase=EntryPhase.Closing;
                var (dKey,dDone)=ReserveDiscardLocked();
                failedDiscard=(dKey,entry,dDone);
            }
            if (failedDiscard==null)
            {
                entries.Add(id,entry);
                Changed();
                _=entry.Process!.Finished.ContinueWith(t=>
                {
                    lock (gate)
                    {
                        if (hubPhase is HubPhase.Disposing or HubPhase.Closed || entry.Phase!=EntryPhase.Running) return;
                        entry.Phase=EntryPhase.Exited;
                        entry.View=entry.View with {State="exited",ExitCode=t.Result,Control=null};
                        entry.IdleSince=clock.GetTimestamp();
                        Changed();
                    }
                },TaskScheduler.Default);
                opened=entry.View;
            }
        }
        if (failedDiscard is { } failed)
        {
            _=RunDiscardAsync(failed.Key,failed.Entry,failed.Done);
            throw new TerminalError("TERMINAL_FAILED");
        }
        return opened;
    }

    public void Input(string client,string id,byte[] data)
    {
        if (data.Length is 0 or >MaxInput) throw new TerminalError("BAD_INPUT");
        TerminalProcess process;
        lock (gate) process=ControlledLocked(client,id).Process!;
        if (!process.Write(data)) throw new TerminalError("INPUT_FULL");
    }

    public void Resize(string client,string id,int cols,int rows)
    {
        CheckSize(cols,rows);
        lock (gate)
        {
            var entry=ControlledLocked(client,id);
            if (entry.View.Cols==cols && entry.View.Rows==rows) return;
            entry.Process!.Resize(cols,rows);
            entry.View=entry.View with {Cols=cols,Rows=rows};
            Changed();
        }
    }

    /// <summary>S-46. Typing belongs to one window. Without <paramref name="force"/> only a free terminal is taken.</summary>
    public void Claim(string client,string id,bool force)
    {
        lock (gate)
        {
            Known(client);
            var entry=Find(id);
            if (entry.Phase!=EntryPhase.Running) throw new TerminalError("TERMINAL_ENDED");
            if (entry.View.Control==client || entry.View.Control!=null && !force) return;
            entry.View=entry.View with {Control=client};
            Changed();
        }
    }

    public Task CloseAsync(string id)
    {
        Entry entry;
        long key;
        TaskCompletionSource done;
        lock (gate)
        {
            if (hubPhase is HubPhase.Disposing or HubPhase.Closed) return Task.CompletedTask;
            entry=Find(id);
            if (entry.Phase is EntryPhase.Closing or EntryPhase.Closed) return Task.CompletedTask;
            entry.Phase=EntryPhase.Closing;
            entries.Remove(id);
            Changed();
            (key,done)=ReserveDiscardLocked();
        }
        return RunDiscardAsync(key,entry,done);
    }

    /// <summary>R-23. Local sources only. They take effect at each terminal's next prompt.</summary>
    public AssistView Choose(bool history,bool completion)
    {
        lock (gate)
        {
            if (hubPhase is HubPhase.Disposing or HubPhase.Closed) return assist.ToView();
            return UpdateLocked(assist with {History=history,Completion=completion});
        }
    }

    /// <summary>R-23, S-48. The caller has already shown the destination and has the user's confirmation.</summary>
    public AssistView EnableModel(string label,string destination,Func<string,CancellationToken,Task<string?>> ask)
    {
        lock (gate)
        {
            if (hubPhase is HubPhase.Disposing or HubPhase.Closed) return assist.ToView();
            return UpdateLocked(assist with {Model=new ModelBinding(label,destination,ask),Issue=null});
        }
    }

    public AssistView DisableModel(string? issue=null)
    {
        lock (gate)
        {
            if (hubPhase is HubPhase.Disposing or HubPhase.Closed) return assist.ToView();
            return UpdateLocked(assist with {Model=null,Issue=issue});
        }
    }

    /// <summary>The state and output one window receives until it leaves. Slow windows skip to the latest screen.</summary>
    public async IAsyncEnumerable<TerminalFrame> FollowAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var client=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (gate)
        {
            if (hubPhase is HubPhase.Disposing or HubPhase.Closed) yield break;
            clients.Add(client);
        }
        try
        {
            yield return new("hello",client);
            var seen=0L;
            var positions=new Dictionary<string,long>(StringComparer.Ordinal);
            while (!token.IsCancellationRequested)
            {
                Task next;
                (Entry Entry,TerminalView View)[] current;
                TerminalFrame? state=null;
                lock (gate)
                {
                    if (hubPhase is HubPhase.Disposing or HubPhase.Closed) yield break;
                    next=pulse.Task;
                    current=entries.Values.Select(e=>(e,e.View)).ToArray();
                    if (seen!=version)
                    {
                        seen=version;
                        state=new("state",Terminals:current.Select(x=>x.View).ToArray(),Assist:assist.ToView());
                    }
                }
                foreach (var gone in positions.Keys.Except(current.Select(x=>x.Entry.Id)).ToArray()) positions.Remove(gone);
                if (state!=null) yield return state;
                var sent=false;
                foreach (var (entry,view) in current)
                {
                    var from=positions.GetValueOrDefault(entry.Id,-1);
                    var (bytes,to,reset)=entry.Output.Read(from,64*1024);
                    // A fresh screen is sent whole, so the window knows when the replay is over.
                    if (reset) (bytes,to,_)=entry.Output.Read(from,int.MaxValue);
                    if (!reset && bytes.Length==0) continue;
                    positions[entry.Id]=to;
                    sent=true;
                    // Questions a program asked its terminal are answered once, not again on every replay.
                    var replay=reset && Interlocked.Exchange(ref entry.Shown,true);
                    yield return new("data",Id:entry.Id,Data:bytes,Reset:reset,Replay:replay,Cols:view.Cols,Rows:view.Rows);
                }
                if (!sent && state==null) await next.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            lock (gate)
            {
                clients.Remove(client);
                if (hubPhase is HubPhase.Idle or HubPhase.Active)
                {
                    foreach (var entry in entries.Values.Where(e=>e.View.Control==client))
                    {
                        entry.View=entry.View with {Control=null};
                        entry.IdleSince=clock.GetTimestamp();
                    }
                    Changed();
                }
            }
        }
    }

    private async Task<string?> SuggestAsync(string line,CancellationToken token)
    {
        ModelBinding? binding;
        lock (gate) binding=hubPhase is HubPhase.Idle or HubPhase.Active ? assist.Model : null;
        if (binding==null) return null;
        string? issue;
        try
        {
            var text=await binding.Ask(line,token).ConfigureAwait(false);
            lock (gate)
            {
                if (hubPhase is HubPhase.Disposing or HubPhase.Closed || !ReferenceEquals(assist.Model,binding)) return null;
                if (assist.Issue!=null) UpdateLocked(assist with {Issue=null});
            }
            return text;
        }
        catch (OperationCanceledException) { return null; }
        catch (TerminalError e) { issue=e.Code; }
        lock (gate)
            if (hubPhase is HubPhase.Idle or HubPhase.Active && ReferenceEquals(assist.Model,binding))
            {
                if (issue=="REVOKED") UpdateLocked(assist with {Model=null,Issue=issue});
                else if (assist.Issue!=issue) UpdateLocked(assist with {Issue=issue});
            }
        return null;
    }

    private AssistView UpdateLocked(AssistState next)
    {
        assist=next;
        foreach (var entry in entries.Values) WriteSources(entry);
        Changed();
        return next.ToView();
    }

    // Read by the shell before each prompt. The Host still refuses the model source by itself.
    private void WriteSources(Entry entry)
    {
        var names=new List<string>();
        if (assist.History) names.AddRange(["history","match_prev_cmd"]);
        if (assist.Completion) names.Add("completion");
        if (assist.Model!=null) names.Add("model");
        if (names.Count==0) names.Add("off");
        try { File.WriteAllText(Path.Combine(entry.Own,"sources"),string.Join('\n',names)+"\n",new UTF8Encoding(false)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void CheckSize(int cols,int rows)
    {
        if (cols is <2 or >MaxCols || rows is <1 or >MaxRows) throw new TerminalError("BAD_INPUT");
    }
    private void Known(string client)
    {
        if (hubPhase is HubPhase.Disposing or HubPhase.Closed || !clients.Contains(client))
            throw new TerminalError("TERMINAL_WINDOW");
    }
    private Entry Find(string id)=>entries.GetValueOrDefault(id) ?? throw new TerminalError("TERMINAL_GONE");
    private Entry ControlledLocked(string client,string id)
    {
        Known(client);
        var entry=Find(id);
        if (entry.Phase!=EntryPhase.Running) throw new TerminalError("TERMINAL_ENDED");
        if (entry.View.Control!=client) throw new TerminalError("TERMINAL_READONLY");
        return entry;
    }

    private void Changed()
    {
        version++;
        Pulse();
    }
    private void Pulse()
    {
        TaskCompletionSource done;
        lock (gate)
        {
            done=pulse;
            pulse=new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        done.TrySetResult();
    }

    // R-23. Two hours with no window and only an idle shell. Anything running keeps its terminal.
    internal void Sweep()
    {
        (Entry Entry,TerminalProcess? Process)[] snapshot;
        bool hasClients;
        lock (gate)
        {
            if (hubPhase is HubPhase.Disposing or HubPhase.Closed) return;
            hasClients=clients.Count>0;
            snapshot=entries.Values.Select(e=>(e,e.Phase==EntryPhase.Running ? e.Process : null)).ToArray();
        }
        var busy=new HashSet<string>(StringComparer.Ordinal);
        if (!hasClients)
            foreach (var (entry,process) in snapshot)
                if (process!=null && !process.Idle()) busy.Add(entry.Id);
        List<(long Key,Entry Entry,TaskCompletionSource Done)>? closing=null;
        lock (gate)
        {
            if (hubPhase is HubPhase.Disposing or HubPhase.Closed) return;
            var activeClients=clients.Count>0;
            var now=clock.GetTimestamp();
            foreach (var entry in entries.Values.ToArray())
            {
                if (activeClients || busy.Contains(entry.Id))
                {
                    entry.IdleSince=now;
                    continue;
                }
                if (clock.GetElapsedTime(entry.IdleSince)>=Unattended && entry.Phase is EntryPhase.Running or EntryPhase.Exited)
                {
                    entry.Phase=EntryPhase.Closing;
                    entries.Remove(entry.Id);
                    Changed();
                    var (key,done)=ReserveDiscardLocked();
                    (closing ??= []).Add((key,entry,done));
                }
            }
        }
        if (closing!=null)
            foreach (var (key,entry,done) in closing)
                _=RunDiscardAsync(key,entry,done);
    }

    private (long Key,TaskCompletionSource Done) ReserveDiscardLocked()
    {
        var key=++discardSeq;
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        discarding[key]=done.Task;
        return (key,done);
    }

    private async Task RunDiscardAsync(long key,Entry entry,TaskCompletionSource done)
    {
        try { await Discard(entry).ConfigureAwait(false); }
        finally
        {
            lock (gate) discarding.Remove(key);
            done.TrySetResult();
        }
    }

    private async Task Discard(Entry entry)
    {
        try
        {
            if (entry.Process!=null) await entry.Process.CloseAsync().ConfigureAwait(false);
            if (entry.Socket!=null) await entry.Socket.DisposeAsync().ConfigureAwait(false);
            try { Directory.Delete(entry.Own,true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        finally
        {
            lock (gate) entry.Phase=EntryPhase.Closed;
        }
    }

    public ValueTask DisposeAsync()
    {
        Task? existing=null;
        TaskCompletionSource? gateTcs=null;
        List<(long Key,Entry Entry,TaskCompletionSource Done)>? toDiscard=null;
        lock (gate)
        {
            if (hubPhase==HubPhase.Closed) return ValueTask.CompletedTask;
            if (hubPhase==HubPhase.Disposing) existing=disposeTask!;
            else
            {
                hubPhase=HubPhase.Disposing;
                assist=assist with {Model=null};
                foreach (var entry in entries.Values)
                {
                    entry.Phase=EntryPhase.Closing;
                    var (key,done)=ReserveDiscardLocked();
                    (toDiscard ??= []).Add((key,entry,done));
                }
                entries.Clear();
                Changed();
                gateTcs=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                disposeTask=gateTcs.Task;
            }
        }
        if (existing!=null) return new ValueTask(existing);
        return new ValueTask(RunDisposeAsync(gateTcs!,toDiscard));
    }

    private async Task RunDisposeAsync(TaskCompletionSource gateTcs,List<(long Key,Entry Entry,TaskCompletionSource Done)>? toDiscard)
    {
        try { await DisposeCoreAsync(toDiscard).ConfigureAwait(false); }
        catch (Exception ex) { gateTcs.TrySetException(ex); throw; }
        gateTcs.TrySetResult();
    }

    private async Task DisposeCoreAsync(List<(long Key,Entry Entry,TaskCompletionSource Done)>? toDiscard)
    {
        if (toDiscard!=null)
            foreach (var (key,entry,done) in toDiscard)
                _=RunDiscardAsync(key,entry,done);
        await sweep.DisposeAsync().ConfigureAwait(false);
        Task[] pending;
        lock (gate) pending=discarding.Values.ToArray();
        if (pending.Length>0) await Task.WhenAll(pending).ConfigureAwait(false);
        string? dir;
        lock (gate)
        {
            dir=root;
            root=null;
            hubPhase=HubPhase.Closed;
        }
        if (dir!=null)
            try { Directory.Delete(dir,true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
