using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record SessionInput(string Session);
internal sealed record PageInput(string Session,long After=0);
internal sealed record RequestRef(string Session,string Request);
internal sealed record DraftInput(string Session,long Version,string Text);
internal sealed record Submission(string Session,string Request,long Expected,long DraftVersion,string Revision,
    string Model,string Text,bool Write=false,SkillChoice? Skill=null);
internal sealed record StopInput(string Session,string Task);
internal sealed record ReviewInput(string Session,string Task,string Decision,bool Approve);
internal sealed record EditorInput(string Action,string? Revision=null);
internal sealed record RouteInput(string Session,long Expected,string Model,long[] References,bool External);
internal sealed record SessionVersion(string Session,long Expected);
internal interface IConnectionSettings
{
    object Describe();
    object Update(JsonElement input);
}

internal sealed class Access(string workspace,string model,long from)
{
    internal AccessGrant Grant=AccessGrant.Empty(workspace,model);
    internal long From=from;
    internal long[] Handoff=[];
    internal string? RootLabel;
    internal ProjectSelection? Selection;
}

// W04, W05, W08. All transitions occur under this scope's lock. The lifecycle gate is only
// reacquired in generation -> scope order. Long I/O and waiting for a decision never hold it.
public sealed partial class AgentDesk : IAsyncDisposable
{
    private readonly DeskBinding binding;
    private readonly TimeProvider time;
    private readonly Journal log;
    private readonly DocumentService documents;
    private readonly Dictionary<string,IModel> adapters;
    private readonly IConnectionSettings? settings;
    private readonly SkillCatalog skills;
    private readonly Dictionary<string,Access> access=[];
    private readonly Dictionary<string,Job> active=[];
    private readonly HashSet<Task> workers=[];
    private readonly object sync=new();
    private bool closed;
    private DateTimeOffset Now=>time.GetUtcNow();

    public AgentDesk(DeskBinding app) : this(app,app.Services.Contains("models@1") ? new GoClient(app) : null) { }
    private AgentDesk(DeskBinding app,GoClient? client)
        : this(app,[new PracticeModel(),new PracticeModel(true),..client?.Models() ?? []],connections:client) { }
    internal AgentDesk(DeskBinding app,IEnumerable<IModel> models,TimeProvider? clock=null,
        IConnectionSettings? connections=null,Journal? journal=null,DocumentService? effects=null,
        IEnumerable<SkillProfile>? catalog=null)
    {
        binding=app;
        time=clock ?? TimeProvider.System;
        adapters=models.ToDictionary(m=>m.Profile.Id,StringComparer.Ordinal);
        settings=connections;
        skills=new SkillCatalog(app.Generation,app.PackageHash,catalog ?? SkillCatalog.Bundled);
        log=journal ?? new Journal(app.Store,app.Identity,time);
        documents=effects ?? new DocumentService(app.EffectStore ?? Path.Combine(app.Store,"effects"),app.Identity,time);
    }

    public static string? Export(string store,string identity)
    {
        using var original=new Journal(store,identity,TimeProvider.System);
        return original.Export();
    }

    public object Invoke(string operation,JsonElement input,bool trusted)
    {
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            try
            {
                object result=(trusted,operation) switch
                {
                    (false,"list")=>ListSessions(),
                    (false,"create")=>Create(input.Input<SessionInput>()),
                    (false,"snapshot")=>Snapshot(input.Input<PageInput>()),
                    (false,"skills")=>Skills(input.Input<SessionInput>()),
                    (false,"draft")=>Save(input.Input<DraftInput>()),
                    (false,"lookup")=>Lookup(input.Input<RequestRef>()),
                    (false,"submit" or "void")=>Submit(input.Input<Submission>(),operation=="void"),
                    (false,"stop")=>Stop(input.Input<StopInput>()),
                    (false,"compress")=>Compress(input.Input<SessionVersion>()),
                    (false,"reconcile")=>Reconcile(input.Input<SessionVersion>()),
                    (true,"review")=>Review(input.Input<StopInput>()),
                    (true,"decide")=>Decide(input.Input<ReviewInput>()),
                    (true,"practice")=>Practice(input.Input<SessionInput>()),
                    (true,"picker")=>new {available=OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()},
                    (true,"publication")=>Publication(input.Input<SessionInput>()),
                    (true,"select")=>Select(input.Input<ProjectInput>()),
                    (true,"grant")=>Grant(input.Input<GrantInput>()),
                    (true,"revoke")=>Revoke(input.Input<SessionInput>()),
                    (true,"editor")=>ConfigureEditor(input.Input<EditorInput>()),
                    (true,"connection")=>settings?.Describe() ?? new {available=false},
                    (true,"credential")=>ConfigureConnection(input),
                    (true,"handoff")=>PreviewRoute(input.Input<SessionInput>()),
                    (true,"route")=>Route(input.Input<RouteInput>()),
                    _=>throw new DeskError("DENIED")
                };
                return JsonSerializer.SerializeToElement(result,Wire.Json);
            }
            catch (ModelError e) { throw new DeskError(e.Code); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                ArgumentException or NotSupportedException) { throw new DeskError("STORAGE"); }
        }
    }

    private Access View(Conversation s)
    {
        if (!access.TryGetValue(s.Id,out var view))
        {
            // A purely local conversation can reconstruct its derived context. A file-backed
            // or external session needs a fresh selection before any old text is transferred.
            var boundary=s.Events.LastOrDefault(e=>e.Item.Kind is "grant" or "revoke" or "route");
            var external=!adapters.TryGetValue(s.Model,out var m) || m.Profile.External;
            var start=ContextView.RecoverFrom(s.Seq,boundary?.Seq ?? 0,external,
                boundary?.Item.Kind is "grant" or "route");
            access[s.Id]=view=new Access(s.Workspace,s.Model,start);
        }
        return view;
    }
    private IModel Adapter(string? model)=>model!=null && adapters.TryGetValue(model,out var m) ?
        m : throw new DeskError("MODEL");
    private static void Fresh(Conversation s,long expected)
    {
        if (s.Seq!=expected) throw new DeskError("STALE");
        if (s.ReadOnly) throw new DeskError("READ_ONLY");
    }

    private object Create(SessionInput request)
    {
        var s=log.Create(Wire.RequireId(request.Session));
        return new { session=s.Id,s.Seq };
    }

    private object ListSessions()
    {
        var rows=new List<(DateTimeOffset Updated,object Row)>();
        foreach (var id in log.List())
        {
            try
            {
                var s=log.Read(id);
                var stamp=s.Events[^1].Time;
                rows.Add((stamp,new {session=id,s.Title,s.Seq,s.ReadOnly,updated=stamp,
                    busy=active.ContainsKey(id),hasDraft=s.Draft.Length!=0}));
            }
            catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException)
            { rows.Add((DateTimeOffset.MinValue,new {session=id,title="会话记录损坏",readOnly=true,broken=true})); }
        }
        return new {sessions=rows.OrderByDescending(x=>x.Updated).Select(x=>x.Row)};
    }

    private object Snapshot(PageInput input)
    {
        var s=log.Read(input.Session);
        var view=View(s);
        if (input.After<0 || input.After>s.Seq) throw new DeskError("STALE");
        active.TryGetValue(s.Id,out var job);
        var orphan=job==null && s.Busy;
        var history=s.Events.Skip((int)input.After).Take(240).ToArray();
        var grant=view.Grant;
        var editor=ReadEditor();
        var unresolved=s.Events.Where(e=>e.Item.Document!=null).GroupBy(e=>e.Item.Document!.Id)
            .Select(g=>g.Last().Item.Document!).Where(d=>d.State is OperationState.Unknown or OperationState.Issuing).ToArray();
        var model=adapters.GetValueOrDefault(s.Model)?.Profile;
        return new
        {
            session=s.Id,s.Seq,s.Title,s.Draft,s.DraftVersion,s.Model,label=model?.Label ?? "模型不可用",
            destination=model?.Destination, external=model?.External,authorized=grant.External,
            s.ReadOnly,s.Torn,s.Task,phase=orphan ? JobState.Interrupted : s.Phase,orphan,
            document=orphan ? s.RecoveredDocument() : s.Document,unresolved,
            busy=job!=null,pending=job?.Pending?.Kind,stream=job?.Visible.ToString() ?? "",attempt=job?.Step,
            project=view.RootLabel,bound=s.Workspace.Length>0,grant.Revision,
            sources=grant.Materials.Select(m=>m.Source),target=grant.Target?.Name,
            editor=editor.State,canWrite=editor.State=="enabled" && grant.TargetId!=null,
            history=history.Where(e=>e.Item.Kind!="draft"),through=history.LastOrDefault()?.Seq ?? input.After,
            available=ContextView.Authorized(s,view.From,view.Handoff).Select(i=>i.Seq)
        };
    }

    // R-12, R-13. Read only. Whether an old task's digest is still present is decided by the page
    // from this list; the original stamp in the history is never rewritten.
    private object Skills(SessionInput input)
    {
        log.Read(input.Session);
        return skills.Describe();
    }

    private object Save(DraftInput input)
    {
        var s=log.Read(input.Session);
        if (input.Version!=s.DraftVersion) throw new DeskError("DRAFT_CHANGED");
        if (input.Text!=s.Draft) log.Append(s,new Note("draft",Wire.Plain(input.Text,32000,true)));
        return new {s.DraftVersion,s.Seq};
    }

    private object Lookup(RequestRef input)
    {
        var s=log.Read(input.Session);
        var request=Wire.RequireId(input.Request);
        var note=s.Requests.GetValueOrDefault(request);
        return new {request,state=note?.Kind ?? "missing",note?.Task,note?.DraftVersion,s.Seq};
    }

    private object Submit(Submission input,bool retire)
    {
        var s=log.Read(input.Session);
        Wire.RequireId(input.Request);
        Wire.Plain(input.Text,32000);
        var view=View(s);
        var grant=view.Grant;
        var fingerprint=Wire.Digest(new {binding.Identity,input});
        var prior=s.Requests.GetValueOrDefault(input.Request);
        var state=prior==null ? RequestState.Missing :
            prior.Kind=="accepted" ? RequestState.Accepted : RequestState.Voided;
        // R-12. A stale catalogue revision or an unknown digest is an invalid request, not a new skill.
        var skill=skills.Resolve(input.Skill);
        var valid=!s.ReadOnly && input.Revision==grant.Revision && s.Model==input.Model &&
            input.Expected==s.Seq && input.DraftVersion==s.DraftVersion && s.Draft==input.Text &&
            (input.Skill==null)==(skill==null);
        var result=Decisions.Request(state,prior?.Fingerprint==fingerprint,valid,s.Busy || active.ContainsKey(s.Id),retire);
        switch (result)
        {
            case Admission.Replay: case Admission.Retired: return Lookup(new(s.Id,input.Request));
            case Admission.Conflict: throw new DeskError("CONFLICT");
            case Admission.Stale: throw new DeskError("STALE");
            case Admission.Busy: throw new DeskError("BUSY");
            case Admission.Seal:
                log.Append(s,new Note("voided",Request:input.Request,Fingerprint:fingerprint,DraftVersion:s.DraftVersion));
                return Lookup(new(s.Id,input.Request));
        }
        var model=Adapter(s.Model);
        var editor=ReadEditor();
        if (input.Write && (editor.State!="enabled" || grant.TargetId==null || grant.Target==null || !binding.Services.Contains("documents@1")))
            throw new DeskError("NO_EDITOR");
        ValidateModel(model,grant,input.Write,s.Id);
        grant.Check();
        if (input.Write) grant.Target!.Check();
        var job=new Job(s,Wire.Id(),grant,model,input.Text,input.Write,editor.Revision,skill);
        Prepare(job,view);
        model.Preflight(job.NextTurn());
        log.Append(s,new Note("accepted",input.Text,job.Id,JobState.Accepted,input.Request,fingerprint,
            Model:s.Model,Sources:grant.Materials.Select(m=>m.Source).ToArray(),DraftVersion:input.DraftVersion,
            Skill:skill==null ? null : skills.Stamp(skill)));
        active.Add(s.Id,job);
        var worker=Task.Run(()=>DriveAsync(job));
        workers.Add(worker);
        _=worker.ContinueWith(t=>{lock(sync) workers.Remove(t);},CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return Lookup(new(s.Id,input.Request));
    }

    private static void ValidateModel(IModel model,AccessGrant grant,bool write,string session,string? task=null)
    {
        if (model.Profile.Capacity<=0 || model.Profile.Reserve<=0 || model.Profile.MaxInput<=0)
            throw new DeskError("CAPACITY");
        if (!model.Profile.SupportsTools && (write || grant.Materials.Length!=0)) throw new DeskError("UNSUPPORTED");
        if (model.Profile.External && !grant.External) throw new DeskError("NO_ROUTE");
        model.Check(session,task);
    }

    private object Reconcile(SessionVersion request)
    {
        var s=log.Read(request.Session);
        Fresh(s,request.Expected);
        if (active.ContainsKey(s.Id)) throw new DeskError("BUSY");
        log.Recover(s);
        documents.Reconcile(log,s);
        return new {s.Seq};
    }

    public async ValueTask DisposeAsync()
    {
        Task[] tasks;
        lock (sync)
        {
            if (closed) return;
            closed=true;
            foreach (var job in active.Values) Cancel(job,"DISABLED");
            tasks=workers.ToArray();
        }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        finally
        {
            if (settings is IAsyncDisposable lifetime) await lifetime.DisposeAsync().ConfigureAwait(false);
            lock (sync)
            {
                access.Clear();
                log.Dispose();
                foreach (var adapter in adapters.Values.OfType<IDisposable>()) adapter.Dispose();
                if (settings is IDisposable d) d.Dispose();
            }
        }
    }
}
