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

    private sealed class Entry
    {
        internal required string Id;
        internal required TerminalView View;
        internal required string Own;
        internal readonly OutputRing Output=new();
        internal TerminalProcess? Process;
        internal SuggestionSocket? Socket;
        internal long IdleSince;
        internal bool Closing, Shown;
    }

    private readonly IReadOnlyList<string> helper;
    private readonly TimeProvider clock;
    private readonly Lock gate=new();
    private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    private readonly HashSet<string> clients=new(StringComparer.Ordinal);
    private readonly ITimer sweep;
    private string? root;
    private ShellChoice[]? shells;
    private TaskCompletionSource pulse=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long version=1;
    private bool closed;
    private AssistView assist=new(true,true,null,null,null);
    private Func<string,CancellationToken,Task<string?>>? model;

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
    public AssistView Assist { get { lock (gate) return assist; } }
    internal string? RunDirectory=>root;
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
        lock (gate)
        {
            Known(client);
            if (entries.Count>=MaxTerminals) throw new TerminalError("TERMINAL_LIMIT");
            if (root==null)
            {
                // Owner only. Temporary names are random and the directory must be new.
                var fresh=Directory.CreateTempSubdirectory("longe-").FullName;
                ShellCatalog.Publish(Path.Combine(fresh,"scripts"),helper);
                root=fresh;
            }
            var id=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var own=Path.Combine(root,id[..8]);
            Directory.CreateDirectory(own,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var mark=ShellCatalog.Reports(choice) ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : null;
            var entry=new Entry
            {
                Id=id,Own=own,IdleSince=clock.GetTimestamp(),
                View=new(id,choice.Name,folder,cols,rows,"running",null,client,scope,fallbackHome,mark)
            };
            WriteSources(entry);
            var (args,extra)=ShellCatalog.Launch(choice,Path.Combine(root,"scripts"),own,mark,Inherited);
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
                _=Discard(entry);
                throw new TerminalError("TERMINAL_FAILED");
            }
            entries.Add(id,entry);
            Changed();
            _=entry.Process.Finished.ContinueWith(t=>
            {
                lock (gate)
                {
                    entry.View=entry.View with {State="exited",ExitCode=t.Result,Control=null};
                    entry.IdleSince=clock.GetTimestamp();
                    Changed();
                }
            },TaskScheduler.Default);
            return entry.View;
        }
    }

    public void Input(string client,string id,byte[] data)
    {
        if (data.Length is 0 or >MaxInput) throw new TerminalError("BAD_INPUT");
        if (!Controlled(client,id).Process!.Write(data)) throw new TerminalError("INPUT_FULL");
    }

    public void Resize(string client,string id,int cols,int rows)
    {
        CheckSize(cols,rows);
        lock (gate)
        {
            var entry=Controlled(client,id);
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
            if (entry.View.State!="running") throw new TerminalError("TERMINAL_ENDED");
            if (entry.View.Control==client || entry.View.Control!=null && !force) return;
            entry.View=entry.View with {Control=client};
            Changed();
        }
    }

    public async Task CloseAsync(string id)
    {
        Entry entry;
        lock (gate)
        {
            entry=Find(id);
            if (entry.Closing) return;
            entry.Closing=true;
            entries.Remove(id);
            Changed();
        }
        await Discard(entry).ConfigureAwait(false);
    }

    /// <summary>R-23. Local sources only. They take effect at each terminal's next prompt.</summary>
    public AssistView Choose(bool history,bool completion)
    {
        lock (gate) return Update(assist with {History=history,Completion=completion});
    }

    /// <summary>R-23, S-48. The caller has already shown the destination and has the user's confirmation.</summary>
    public AssistView EnableModel(string label,string destination,Func<string,CancellationToken,Task<string?>> ask)
    {
        lock (gate)
        {
            model=ask;
            return Update(assist with {Label=label,Destination=destination,Issue=null});
        }
    }

    public AssistView DisableModel(string? issue=null)
    {
        lock (gate)
        {
            model=null;
            return Update(assist with {Label=null,Destination=null,Issue=issue});
        }
    }

    /// <summary>The state and output one window receives until it leaves. Slow windows skip to the latest screen.</summary>
    public async IAsyncEnumerable<TerminalFrame> FollowAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var client=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (gate)
        {
            if (closed) yield break;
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
                Entry[] current;
                TerminalFrame? state=null;
                lock (gate)
                {
                    if (closed) yield break;
                    next=pulse.Task;
                    current=entries.Values.ToArray();
                    if (seen!=version)
                    {
                        seen=version;
                        state=new("state",Terminals:current.Select(e=>e.View).ToArray(),Assist:assist);
                    }
                }
                foreach (var gone in positions.Keys.Except(current.Select(e=>e.Id)).ToArray()) positions.Remove(gone);
                if (state!=null) yield return state;
                var sent=false;
                foreach (var entry in current)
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
                    var view=entry.View;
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
                foreach (var entry in entries.Values.Where(e=>e.View.Control==client))
                {
                    entry.View=entry.View with {Control=null};
                    entry.IdleSince=clock.GetTimestamp();
                }
                Changed();
            }
        }
    }

    private async Task<string?> SuggestAsync(string line,CancellationToken token)
    {
        Func<string,CancellationToken,Task<string?>>? ask;
        lock (gate) ask=model;
        if (ask==null) return null;
        string? issue;
        try
        {
            var text=await ask(line,token).ConfigureAwait(false);
            lock (gate)
            {
                if (model!=ask) return null;
                if (assist.Issue!=null) Update(assist with {Issue=null});
            }
            return text;
        }
        catch (OperationCanceledException) { return null; }
        catch (TerminalError e) { issue=e.Code; }
        lock (gate)
            if (model==ask)
            {
                if (issue=="REVOKED") DisableModel(issue);
                else if (assist.Issue!=issue) Update(assist with {Issue=issue});
            }
        return null;
    }

    private AssistView Update(AssistView next)
    {
        assist=next;
        foreach (var entry in entries.Values) WriteSources(entry);
        Changed();
        return next;
    }

    // Read by the shell before each prompt. The Host still refuses the model source by itself.
    private void WriteSources(Entry entry)
    {
        var names=new List<string>();
        if (assist.History) names.AddRange(["history","match_prev_cmd"]);
        if (assist.Completion) names.Add("completion");
        if (model!=null) names.Add("model");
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
        if (closed || !clients.Contains(client)) throw new TerminalError("TERMINAL_WINDOW");
    }
    private Entry Find(string id)=>entries.GetValueOrDefault(id) ?? throw new TerminalError("TERMINAL_GONE");
    private Entry Controlled(string client,string id)
    {
        lock (gate)
        {
            Known(client);
            var entry=Find(id);
            if (entry.View.State!="running") throw new TerminalError("TERMINAL_ENDED");
            if (entry.View.Control!=client) throw new TerminalError("TERMINAL_READONLY");
            return entry;
        }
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
        Entry[] stale;
        lock (gate)
        {
            if (closed) return;
            foreach (var entry in entries.Values)
                if (clients.Count>0 || entry.View.State=="running" && !entry.Process!.Idle())
                    entry.IdleSince=clock.GetTimestamp();
            stale=entries.Values.Where(e=>clock.GetElapsedTime(e.IdleSince)>=Unattended).ToArray();
        }
        foreach (var entry in stale) _=CloseAsync(entry.Id);
    }

    private static async Task Discard(Entry entry)
    {
        if (entry.Process!=null) await entry.Process.CloseAsync().ConfigureAwait(false);
        if (entry.Socket!=null) await entry.Socket.DisposeAsync().ConfigureAwait(false);
        try { Directory.Delete(entry.Own,true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        Entry[] last;
        lock (gate)
        {
            if (closed) return;
            closed=true;
            model=null;
            last=entries.Values.ToArray();
            entries.Clear();
            Changed();
        }
        await sweep.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(last.Select(Discard)).ConfigureAwait(false);
        if (root!=null)
            try { Directory.Delete(root,true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
