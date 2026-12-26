using System.Globalization;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Agent.Ports;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record SessionInput(string Session);
internal sealed record CreateInput(string Session,bool Tutorial=false,string? ProjectSession=null,bool Exercise=false,string? Agent=null,bool Incognito=false);
internal sealed record NodInput(string Agent);
internal sealed record PageInput(string Session,long After=0);
internal sealed record RequestRef(string Session,string Request);
internal sealed record DraftInput(string Session,long Version,string Text);
internal sealed record Submission(string Session,string Request,long Expected,long DraftVersion,string Revision,
    string Model,string Text,bool Write=false,SkillChoice? Skill=null,string? Method=null,
    string[]? Attachments=null,string? Executor=null,LiupeiOptions? MethodOptions=null,
    long? ContinuePlanSeq=null);
// R-2, R-3, D-109 (#278). Minimal steering payload: Wire.Json rejects any authority-escalating field.
internal sealed record SteerInput(string Session,string Task,string Request,long DraftVersion,string Revision,
    string Text,string[]? Attachments=null);
internal sealed record StopInput(string Session,string Task);
internal sealed record ReviewInput(string Session,string Task,string Decision,bool Approve,string? Revise=null,AccessMode? Mode=null,
    string? ExpectedKind=null,string? PlanDigest=null,long? ExpectedSeq=null,string? PermissionRevision=null,long? Generation=null);
internal sealed record EditorInput(string Action,string? Revision=null);
internal sealed record RouteInput(string Session,long Expected,string Model,long[] References,bool External,
    string? ReasoningEffort=null,bool SetReasoningEffort=false,bool All=false);
internal sealed record SessionVersion(string Session,long Expected);
internal interface IConnectionSettings
{
    object Describe();
    object Update(JsonElement input);
}

internal sealed class Access(string workspace,string model,long from)
{
    internal AccessGrant Grant { get; private set; } = AccessGrant.Empty(workspace,model);
    internal long From { get; private set; } = from;
    internal long[] Handoff { get; private set; } = [];
    internal ProjectSelection? Selection { get; private set; }

    internal void SetSelection(ProjectSelection? selection) => Selection = selection;
    internal void ClearTarget()
    {
        Selection = null;
        if (Grant.Target != null || Grant.TargetId != null)
            Grant = Grant with { Target = null, TargetId = null };
    }
    internal void ClearTargetId(AccessGrant sourceGrant) => Grant = sourceGrant with { TargetId = null };
    internal void BindWorkspace(string workspace)
    {
        Grant = Grant with { Workspace = workspace, Revision = Wire.Id() };
        Selection = null;
    }
    internal void BumpRevision() => Grant = Grant with { Revision = Wire.Id() };
    internal void ApplyGrant(AccessGrant grant, long seq, bool clearHandoffIfHadMaterials)
    {
        From = seq;
        if (clearHandoffIfHadMaterials && Grant.Materials.Length > 0) Handoff = [];
        Grant = grant;
        Selection = null;
    }
    internal void ApplyRoute(AccessGrant grant, long seq, long[] handoff)
    {
        From = seq;
        Handoff = handoff;
        Grant = grant;
        Selection = null;
    }
    internal void BeginRoute(string workspace, string model, bool external, long seq)
    {
        From = seq;
        Handoff = [];
        Grant = AccessGrant.Empty(workspace, model) with { External = external };
        Selection = null;
    }
    internal void WithdrawExternal()
    {
        Selection = null;
        if (!Grant.External) return;
        Grant = AccessGrant.Empty(Grant.Workspace, Grant.Model);
        Handoff = [];
        From = long.MaxValue;
    }
    internal void ResetForRevoke(string workspace, string model)
    {
        Grant = AccessGrant.Empty(workspace, model);
        From = long.MaxValue;
        Selection = null;
        Handoff = [];
    }
    internal void CompleteRevoke(long seq) => From = seq;
}

// W04, W05, W08. All transitions occur under this scope's lock. The lifecycle gate is only
// reacquired in generation -> scope order. Long I/O and waiting for a decision never hold it.
public sealed partial class AgentDesk : IAsyncDisposable
{
    private readonly DeskBinding binding;
    private readonly TimeProvider time;
    private readonly Journal log;
    private readonly DocumentService documents;
    private readonly ArtifactStore artifacts;
    private readonly Dictionary<string,IModel> adapters;
    private readonly IConnectionSettings? settings;
    private readonly ProviderHub? providers;
    private readonly UsageService? usage;
    private readonly SkillCatalog skills;
    // D-88, R-1. Port 6 explicit default-deny operation whitelist backing desktop Invoke authorization.
    private readonly IOperationAuthorizer operationAuthorizer=DefaultOperationWhitelistAuthorizer.Instance;
    // R-22. Only the bundled workbench gets project tools. The Host decides which app that is.
    private readonly bool projectTools;
    private readonly int? inlineToolOutputBytes;
    private readonly int? inlineToolOutputLines;
    private readonly Func<Conversation,string,string,CancellationToken,Task<string>>? checkpointSummarizer;
    private readonly Dictionary<string,Access> access=[];
    // D-66: admission applies to a newly selected group until its first accepted task, not to resumed sessions.
    private readonly HashSet<string> freshGroups=[];
    private enum DeskState { Open, Draining, Disposed }
    private readonly Dictionary<string,Job> active=[];
    private readonly HashSet<Task> workers=[];
    private readonly object sync=new();
    private DeskState deskState=DeskState.Open;
    private Task? disposeTask;
    private bool closed=>deskState!=DeskState.Open;
    private DateTimeOffset Now=>time.GetUtcNow();
    private bool IsSessionBusy(string sessionId)=>
        active.ContainsKey(sessionId) || activeColdReviews.ContainsKey(sessionId) || activeHostVerifies.ContainsKey(sessionId);

    // R-13. The descriptor pins the exact workbench package and the reviewed embedded bytes.
    // Only the Host checks the developer signature. An app cannot opt itself in.
    public static byte[] BundledSkillDescriptor(string packageHash)=>Wire.Utf8.GetBytes("agent@1/skills/"+Wire.Digest(new
    {
        packageHash,skills=SkillCatalog.Bundled.Select(s=>new {s.Id,s.Version,s.Digest,s.Outputs})
    }));

    // R-13, R-22. The Host grants these independently. ProjectFor still checks the live directory and model.
    public AgentDesk(DeskBinding app,bool useBundledSkills=false,bool useWorkspaceTools=false)
        : this(app,app.Services.Contains("models@1") ? new ProviderHub(app) : null,useBundledSkills,useWorkspaceTools) { }
    private AgentDesk(DeskBinding app,ProviderHub? hub,bool useBundledSkills,bool useWorkspaceTools)
        : this(app,[new PracticeModel(),new PracticeModel(true),..LocalAgents.All.Select(k=>new LocalAgent(k,app.RunningApps))],catalog:useBundledSkills ? SkillCatalog.Bundled : [],
            directory:hub,workspaceTools:useWorkspaceTools,usageService:hub != null ? new UsageService(app,hub) : null) { }
    internal AgentDesk(DeskBinding app,IEnumerable<IModel> models,TimeProvider? clock=null,
        IConnectionSettings? connections=null,Journal? journal=null,DocumentService? effects=null,
        IEnumerable<SkillProfile>? catalog=null,ProviderHub? directory=null,bool workspaceTools=true,
        int? inlineToolBytes=null,int? inlineToolLines=null,
        Func<Conversation,string,string,CancellationToken,Task<string>>? summarizer=null,
        UsageService? usageService=null)
    {
        binding=app;
        time=clock ?? TimeProvider.System;
        adapters=models.ToDictionary(m=>m.Profile.Id,StringComparer.Ordinal);
        settings=connections;
        providers=directory;
        usage=usageService;
        projectTools=workspaceTools;
        skills=new SkillCatalog(app.Generation,app.PackageHash,catalog ?? SkillCatalog.Bundled);
        IReadOnlyList<string> owners=app.Owners is null ? new[]{app.Identity} :
            [..app.Owners.Append(app.Identity).Distinct(StringComparer.Ordinal)];
        log=journal ?? new Journal(app.Store,app.Identity,time,owners,app.Storage);
        documents=effects ?? new DocumentService(app.EffectStore ?? Path.Combine(app.Store,"effects"),app.Identity,time);
        artifacts=new ArtifactStore(Path.Combine(app.Store,"artifacts"),app.Identity,owners);
        inlineToolOutputBytes=inlineToolBytes;
        inlineToolOutputLines=inlineToolLines;
        checkpointSummarizer=summarizer;
        RestoreProjectRoots();
        RestoreSuggestions();
    }

    public static string? Export(string store,string identity,IReadOnlyList<string>? owners=null)
    {
        using var original=new Journal(store,identity,TimeProvider.System,owners);
        return original.Export();
    }

    public object Invoke(string operation,JsonElement input,bool trusted)
    {
        // D-88, R-1. Authorize every invocation against the Port 6 default-deny operation whitelist
        // instead of relying on an opaque boolean gate alone.
        if (!DesktopOperationPolicy.TryMap(operation,trusted,out var actor,out var opKind) ||
            !operationAuthorizer.IsAllowed(actor,opKind))
            throw new DeskError("DENIED");
        if (Browses(operation,trusted)) return Browse(operation,input);
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            try
            {
                if (StorageRules.Begins(operation,input)) binding.Space.RequireChange();
                object result=(trusted,operation) switch
                {
                    (false,"list")=>ListSessions(),
                    (false,"reference")=>Reference(input.Input<ReferenceInput>()),
                    (false,"search")=>Search(input.Input<SearchInput>()),
                    (false,"organize")=>Organize(input.Input<OrganizeInput>()),
                    (false,"fork")=>Fork(input.Input<ForkInput>()),
                    (false,"create")=>Create(input.Input<CreateInput>()),
                    (false,"snapshot")=>Snapshot(input.Input<PageInput>()),
                    (false,"skills")=>Skills(),
                    (false,"draft")=>Save(input.Input<DraftInput>()),
                    (false,"attach")=>Attach(input.Input<AttachInput>()),
                    (false,"detach")=>Detach(input.Input<DetachInput>()),
                    (false,"attachment")=>ReadAttachment(input.Input<AttachmentRef>()),
                    (false,"erase")=>Erase(input.Input<EraseInput>()),
                    (false,"lookup")=>Lookup(input.Input<RequestRef>()),
                    (false,"submit" or "void")=>Submit(input.Input<Submission>(),operation=="void"),
                    (false,"steer")=>Steer(input.Input<SteerInput>()),
                    (false,"stop")=>Stop(input.Input<StopInput>()),
                    (false,"answer")=>Answer(input.Input<AnswerInput>()),
                    (false,"output")=>Output(input.Input<OutputInput>()),
                    (false,"compress")=>Compress(input.Input<SessionVersion>()),
                    (false,"reconcile")=>Reconcile(input.Input<SessionVersion>()),
                    (false,"reattach")=>Reattach(input.Input<ReattachInput>()),
                    (false,"coldReviewStop")=>StopColdReview(input.Input<StopInput>()),
                    (false,"attributeDeviation")=>AttributeDeviation(input.Input<DeviationAttributionInput>()),
                    (false,"triageColdReview")=>TriageColdReview(input.Input<ColdReviewTriageInput>()),
                    (false,"memoryList")=>MemoryList(input.Input<MemoryListInput>()),
                    (false,"memorySave")=>MemorySave(input.Input<MemorySaveInput>()),
                    (false,"memoryDelete")=>MemoryDelete(input.Input<MemoryDeleteInput>()),
                    (false,"memoryMaintain")=>MemoryMaintain(input.Input<MemoryMaintainInput>()),
                    (true,"review")=>Review(input.Input<StopInput>()),
                    (true,"decide")=>Decide(input.Input<ReviewInput>()),
                    (true,"coldReviewPreview")=>PreviewColdReview(input.Input<ColdReviewPreviewInput>()),
                    (true,"coldReviewStart")=>StartColdReview(input.Input<ColdReviewStartInput>()),
                    (true,"hostVerifyPreview")=>PreviewHostVerify(input.Input<StopInput>()),
                    (true,"hostVerify")=>StartHostVerify(input.Input<HostVerifyInput>()),
                    (true,"normsCheckupPreview")=>PreviewNormsCheckup(input.Input<NormsCheckupPreviewInput>()),
                    (true,"normsCheckupStart")=>StartNormsCheckup(input.Input<NormsCheckupStartInput>()),
                    (true,"access")=>ChangeAccess(input.Input<AccessInput>()),
                    (true,"practice")=>Practice(input.Input<SessionInput>()),
                    (true,"picker")=>new {available=OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()},
                    (true,"publication")=>Publication(input.Input<SessionInput>()),
                    (true,"project")=>LinkProject(input.Input<ProjectLink>()),
                    (true,"folder")=>CurrentFolder(input.Input<SessionInput>()),
                    (true,"material")=>ViewMaterial(input.Input<MaterialRef>()),
                    (true,"artifact")=>ViewArtifact(input.Input<ArtifactInput>()),
                    (true,"select")=>Select(input.Input<ProjectInput>()),
                    (true,"grant")=>Grant(input.Input<GrantInput>()),
                    (true,"revoke")=>Revoke(input.Input<SessionInput>()),
                    (true,"editor")=>ConfigureEditor(input.Input<EditorInput>()),
                    (true,"providers")=>providers?.Describe() ?? new {available=false},
                    (true,"provider")=>Rechecked(()=>ConfigureProvider(input)),
                    (true,"connection")=>settings?.Describe() ?? new {available=false},
                    (true,"credential")=>ConfigureConnection(input),
                    (true,"handoff")=>PreviewRoute(input.Input<SessionInput>()),
                    (true,"route")=>Route(input.Input<RouteInput>()),
                    (true,"nod")=>Nod(input.Input<NodInput>()),
                    (true,"suggest")=>Suggestion(input.Input<SuggestionInput>()),
                    _=>throw new DeskError("DENIED")
                };
                return JsonSerializer.SerializeToElement(result,Wire.Json);
            }
            catch (ModelError e) { throw new DeskError(e.Code); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                ArgumentException or NotSupportedException)
            {
                // A journal record that landed before the disk filled up is marked by its writer. Its result
                // is unconfirmed, not refused, so the page looks it up instead of sending it again.
                throw new DeskError(binding.Space.Report(ex,"sessions") && !Journal.Landed(ex) ? StorageRules.Code : "STORAGE");
            }
        }
    }

    private Access View(Conversation s)
    {
        if (!access.TryGetValue(s.Id,out var view))
        {
            // A purely local conversation can reconstruct its derived context. A file-backed
            // or external session needs a fresh selection before any old text is transferred.
            var boundary=s.OwnEvents.LastOrDefault(e=>e.Item.Kind is "grant" or "revoke" or "route");
            var external=Resolve(s) is not { } m || m.Profile.External;
            var start=ContextView.RecoverFrom(s.Seq,boundary?.Seq ?? 0,external,
                boundary?.Item.Kind is "grant" or "route");
            access[s.Id]=view=new Access(s.Workspace,s.Model,Math.Max(start,s.Origin?.Through ?? 0));
        }
        return view;
    }
    // D-30. Offline practice (for tutorials), then every model of every configured provider, resolved from
    // live settings on each use. D-41: the metered W13 route comes last and only where a test adds it.
    private IModel? Resolve(string? model)=>model==null ? null : adapters.TryGetValue(model,out var m) ? m :
        providers?.Find(model);
    private IModel? Resolve(Conversation s)=>adapters.GetValueOrDefault(s.Model) ??
        providers?.Find(s.Model,s.Effort,freshGroups.Contains(s.Id));
    private IEnumerable<IModel> AllModels()=>[..adapters.Values.Where(m=>m is PracticeModel),
        ..providers?.Models() ?? [],..adapters.Values.Where(m=>m is not (PracticeModel or LocalAgent))];
    // R-51. A local agent is confirmed together with where the content goes, so the conversation's destination says
    // who sits in the seat. Longe's own two share the destinations the owner connected.
    private static string Seated(Conversation s)=>LocalAgents.Seat(s.Model) ?? s.Executor;
    private LocalAgent? Local(string? id)=>adapters.GetValueOrDefault(LocalAgents.Prefix+id) as LocalAgent;
    private bool RunningLocal(string id)=>Local(id)?.Running==true;
    // R-51. The one the owner has just named on the trusted surface. It covers the next new conversation only.
    private string? nod;
    private IModel Adapter(string? model)=>Resolve(model) ?? throw new DeskError("MODEL");
    private static void Fresh(Conversation s,long expected)
    {
        if (s.Seq!=expected) throw new DeskError("STALE");
        if (s.ReadOnly) throw new DeskError("READ_ONLY");
    }

    private string? ReadSteward()
    {
        try { return binding.Steward?.Invoke(); }
        catch { return null; }
    }

    /// <summary>R-50, R-52. Called when a local-agent shell stops running (disabled, removed, repair, or dev-mode close).
    /// Cancels in-flight tasks for that shell immediately while keeping idle session records untouched.</summary>
    public void PackageStopped(string packageId)
    {
        lock (sync)
        {
            if (closed) return;
            foreach (var job in active.Values.ToArray())
                if (job.Model is LocalAgent local && local.Kind.Package==packageId)
                    Cancel(job,"DISABLED");
        }
    }

    private object Create(CreateInput request)
    {
        var source=request.ProjectSession==null ? null : log.Read(Wire.RequireId(request.ProjectSession));
        if (source!=null && (source.ReadOnly || source.Archived || source.Tutorial || source.Workspace.Length==0 || request.Tutorial))
            throw new DeskError("WORKSPACE");
        if (request.Agent!=null && request.Agent is not ("longe" or "liupei") &&
            (request.Tutorial || Local(request.Agent)==null)) throw new DeskError("BAD_INPUT");
        var sessionId=Wire.RequireId(request.Session);
        var existed=log.Exists(sessionId);
        string? seat=null;
        // A repeated create finds its conversation already seated.
        if (!request.Tutorial && !existed)
        {
            (seat,var refused)=LocalAgentRules.Open(ReadSteward(),nod,request.Agent,RunningLocal);
            if (refused!=null) throw new DeskError(refused);
        }
        var s=log.Create(sessionId,request.Tutorial,source,request.Incognito);
        if (!request.Tutorial && !existed) nod=null;
        if (request.Agent is "liupei" && s.Seq==1) log.Append(s,new Note("agent","liupei",Code:"liupei"));
        if (!request.Tutorial && s.Seq<=2 && s.Model=="") Begin(s,seat);
        // D-40. Tutorial exercises bind and read their own local practice files automatically without a picker modal.
        if (request.Tutorial && request.Exercise && s.Workspace.Length==0) SetupPracticeProject(s);
        return new { session=s.Id,s.Seq };
    }

    // D-35. A new conversation starts on the default the user set on the trusted surface. It has no
    // history and no files, so nothing is handed over; the composer names the model before the first send.
    private void Begin(Conversation s,string? seat)
    {
        // R-51, R-53. The owner confirmed where this one sends content when choosing it to keep the desk, or named it
        // just now. There is no history and no file to hand over.
        if (Local(seat) is { } agent)
        {
            log.Append(s,new Note("route","这段会话由 "+agent.Profile.Label+" 来做",Model:agent.Profile.Id,References:[],Effort:""));
            var granted=new Access(s.Workspace,s.Model,s.Seq);
            granted.BeginRoute(s.Workspace,s.Model,true,s.Seq);
            access[s.Id]=granted;
            return;
        }
        if (providers?.Default is not { } preferred || providers.Find(preferred.Id,preferred.ReasoningEffort,forNew:true) is not { } model ||
            !providers.IsOffered(model)) return;
        try { model.Check(s.Id,null); }
        catch (DeskError) { return; }
        if (model is GroupModel) freshGroups.Add(s.Id);
        log.Append(s,new Note("route","已使用"+model.Profile.Label,Model:preferred.Id,References:[],
            Effort:preferred.ReasoningEffort ?? ""));
        var view=new Access(s.Workspace,s.Model,s.Seq);
        view.BeginRoute(s.Workspace,s.Model,model.Profile.External,s.Seq);
        access[s.Id]=view;
    }

    // What the composer shows. Never an address, a key state or a decision.
    private static object Naming(IModel? model,string id,string? effort)=>new
    {
        id,
        name=model switch {RouteModel r=>r.Descriptor.Name,null=>id=="" ? "选择模型" : "模型不可用",_=>model.Profile.Label},
        provider=model switch {RouteModel r=>r.ProviderLabel,GroupModel=>"智能路由",_=>null},
        group=model is GroupModel,
        effort=model switch {RouteModel r=>r.Effort,GroupModel g=>g.Efforts.Count==0 ? null : string.IsNullOrEmpty(effort) ? g.Group.Effort : effort,_=>null}
    };

    private object ListSessions()
    {
        var rows=new List<(DateTimeOffset Updated,object Row)>();
        var links=new HashSet<ProjectRelation>();
        foreach (var id in log.List())
        {
            try
            {
                var s=log.Read(id);
                // Opening an unread session must not move it to the top.
                var stamp=s.Events.Last(e=>e.Item.Kind is not ("read" or "unread")).Time;
                if (!s.Tutorial)
                    foreach (var entry in s.OwnEvents)
                        if (entry.Item.Links is { } edges) links.UnionWith(edges);
                var naming=s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="projectName");
                var grouping=s.OwnEvents.LastOrDefault(e=>e.Item.Kind is "ungroup" or "group" or "project");
                rows.Add((stamp,new {session=id,title=s.ListTitle,s.Seq,s.ReadOnly,updated=stamp,created=s.Events[0].Time,
                    s.Workspace,s.Project,s.Tutorial,s.Pinned,s.Unread,s.Archived,agent=Seated(s),
                    task=s.Task,orphan=s.Busy && !active.ContainsKey(id),
                    boundary=s.Events.LastOrDefault(Conversation.Ended)?.Seq,
                    alias=naming?.Item.Text,aliasTime=naming?.Time,
                    grouped=grouping==null ? null : grouping.Item.Kind=="ungroup" ? "ungroup" : "group",
                    groupTime=grouping?.Time,
                    busy=active.ContainsKey(id),hasDraft=s.Draft.Length+s.DraftFiles.Length!=0,blank=s.Blank,
                    pending=active.GetValueOrDefault(id)?.Pending?.Kind}));
            }
            catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException)
            { rows.Add((DateTimeOffset.MinValue,new {session=id,title="会话记录损坏",readOnly=true,broken=true})); }
        }
        var preferred=providers?.Default;
        var initial=preferred==null ? null : providers!.Find(preferred.Id,preferred.ReasoningEffort,forNew:true);
        if (initial!=null && !providers!.IsOffered(initial)) initial=null;
        if (initial!=null)
            try { initial.Check("",null); } catch (DeskError) { initial=null; }
        return new {locals=adapters.Values.OfType<LocalAgent>().Where(a=>a.Running)
                .Select(a=>new {id=a.Kind.Id,label=a.Kind.Label,description=a.Kind.Description,ready=a.Found}),
            steward=LocalAgentRules.Open(ReadSteward(),null,null,RunningLocal).Seat ?? "longe",
            model=initial==null ? null : Naming(initial,preferred!.Id,preferred.ReasoningEffort),sessions=rows.OrderByDescending(x=>x.Updated).Select(x=>x.Row),
            projectTree=links.OrderBy(t=>t.Distance).Select(t=>new {t.Parent,t.Child})};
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
        var unresolved=s.OwnEvents.Where(e=>e.Item.Document!=null).GroupBy(e=>e.Item.Document!.Id)
            .Select(g=>g.Last().Item.Document!).Where(d=>d.State is OperationState.Unknown or OperationState.Issuing).ToArray();
        var chosen=Resolve(s);
        var model=chosen?.Profile;
        var live=!s.Archived;
        var resolvedCapability=job?.Snapshot.ToStamp() ??
            (chosen is { } liveAdapter ?
                ResolveSnapshot(liveAdapter,grant,false,editor,executor:s.Executor).ToStamp() : null);
        var activeTurn=s.Task!=null && s.Turns.TryGetValue(s.Task,out var turnLedger) ? new
        {
            turnLedger.TaskId,turnLedger.AcceptedSeq,turnLedger.StartedSeq,turnLedger.StoppingSeq,
            turnLedger.TerminalSeq,turnLedger.Phase,turnLedger.TerminalCode,
            turnLedger.Generation,turnLedger.SnapshotId
        } : null;
        var turnChecks=TurnChecksFor(s,orphan);
        var steerSlot=job==null ? SteerSlot.Idle :
            TurnSteeringCore.SlotOf(job.Cancel.IsCancellationRequested ? SteerTurnPhase.Stopping : TurnPhaseOf(s.Phase),WaitKindOf(job));
        var canSteer=job!=null && !s.ReadOnly && !s.Archived &&
            job.Executor=="longe" && LocalAgents.Seat(s.Model)==null &&
            steerSlot is SteerSlot.Accepted or SteerSlot.Running or SteerSlot.WaitingActionApproval;
        return new
        {
            session=s.Id,s.Seq,s.Title,s.Draft,s.DraftVersion,attachments=s.DraftFiles,erased=ErasedIn(s),images=model?.Images,s.Model,s.Tutorial,executor=Seated(s),
            naming=Naming(chosen,s.Model,s.Effort),
            label=model?.Label ?? (s.Model=="" ? "选择模型" : "模型不可用"),
            destination=model?.Destination, external=model?.External,authorized=live && grant.External,
            readOnly=s.ReadOnly || s.Archived,s.Archived,s.Pinned,s.Origin,s.HasTurns,
            capacity=job?.Snapshot.Capacity ?? model?.Capacity,reserve=job?.Snapshot.Reserve ?? model?.Reserve,
            s.Torn,s.Task,phase=orphan ? JobState.Interrupted : s.Phase,orphan,
            document=orphan ? s.RecoveredDocument() : s.Document,unresolved,
            busy=job!=null,pending=job?.Pending?.Kind,
            canSteer,steerQueuedCount=job?.SteerQueue.Count ?? 0,steerQueueLimit=TurnSteeringCore.MaxQueue,
            ask=job?.Pending is {Questions:{} questions} wait ? new {decision=wait.Id,wait.Until,lead=wait.Lead,questions} : null,
            pendingProjectPlan=job?.Pending is {Kind:ProjectPlan.DecisionKind,ProjectPlan:{} draft} planWait ? new
            {
                decision=planWait.Id,
                planSeq=planWait.PlanSeq,
                digest=planWait.ProjectPlanDigest,
                until=planWait.Until,
                draft
            } : null,
            pendingProjectPlanAmend=job?.Pending is {Kind:ProjectPlan.AmendDecisionKind,ProjectPlan:{} amendDraft,PreviousPlan:{} prevPlan} amendWait ? new
            {
                decision=amendWait.Id,
                planSeq=amendWait.PlanSeq,
                supersedesPlanSeq=prevPlan.PlanSeq,
                reason=amendDraft.AmendReason,
                digest=amendWait.ProjectPlanDigest,
                until=amendWait.Until,
                draft=amendDraft,
                diff=ProjectPlan.ComputeDiff(prevPlan,amendDraft)
            } : null,
            // T-98, D-89 (#156, #178): the frozen criteria belong to the execution task (or amended plan) of
            // that contract. They stay visible while it runs and after it ends, until the owner sends the next
            // ordinary task (which is not held to the old plan unless continuePlanSeq was explicitly requested).
            activePlan=ActivePlanFor(s),
            action=job?.Pending?.Action?.Subject,
            access=projectTools && LocalAgents.Seat(s.Model)==null ? s.Mode : (AccessMode?)null,
            agent=Seated(s),
            folder=HasPresentWorkspace(s.Workspace,s.Tutorial),
            stream=job?.Visible.ToString() ?? "",
            streamCursor=job?.Visible.Length ?? 0,frame=job?.Frame ?? 0,
            attempt=job?.Step,generation=binding.Generation,
            capability=resolvedCapability,
            turn=activeTurn,
            turnChecks,
            hostVerifying=activeHostVerifies.ContainsKey(s.Id),
            deliveryMetrics=TurnCheck.ProjectMetrics(s,turnChecks),
            instructions=BuildInstructionHealth(s,job,chosen),
            skillCriteria=SkillLinkage.Project(s),
            coldReviews=ProjectColdReviews(s),
            normsCheckups=ProjectNormsCheckups(s),
            memory=ProjectMemorySummaryForSnapshot(s),
            resources=s.Resources.Values.ToArray(),
            checkpoints=s.Checkpoints.ToArray(),
            s.Project,s.Workspace,bound=s.Workspace.Length>0,grant.Revision,
            // S-17. Same schema as the actual wire serializer. No raw messages or tool arguments.
            toolSchemas=input.After==0 ? (object[])[GoModel.Tool(Contracts.Read),GoModel.Tool(Contracts.Graph),
                GoModel.Tool(Contracts.Harness),GoModel.Tool(Contracts.Propose),
                GoModel.Tool(Dialogue.Todo),GoModel.Tool(Dialogue.Ask),GoModel.Tool(ProjectPlan.Tool),
                GoModel.Tool(ProjectPlan.AmendTool),
                GoModel.Tool(Longe.Agent.Memory.DesktopMemoryTools.SaveMemory),
                GoModel.Tool(Longe.Agent.Memory.DesktopMemoryTools.ProposeMemory),
                GoModel.Tool(Longe.Agent.Memory.DesktopMemoryTools.SearchPastSessions),
                ..ProjectTools.Readers.Concat(ProjectTools.Writers).Select(GoModel.Tool)] : null,
            executors=input.After==0 ? new[]{
                new {id="longe",label="Longe Agent",description="默认执行者，按会话处理材料、对话与受控文档起草。"},
                new {id="liupei",label="六辔 Agent",description="独立可选执行者。用白话交代一件事，先交约定卡由你确认，再用只读探针取证，按账交付四段卡。不写文件，不运行命令。"}
            } : null,
            sources=live ? grant.Materials.Select(m=>m.Source) : [],target=live ? grant.Target?.Name : null,
            editor=editor.State,canWrite=live && editor.State==EditorState.Enabled && grant.TargetId!=null,
            history=history.Where(e=>e.Item.Kind is not ("draft" or "omitted")),through=history.LastOrDefault()?.Seq ?? input.After,
            available=ContextView.Authorized(s,view.From,view.Handoff).Select(i=>i.Seq)
        };
    }

    // #63. Resolve an immutable capability snapshot bound to this generation, adapter and tool catalog.
    private RuntimeCapabilitySnapshot ResolveSnapshot(IModel model,AccessGrant grant,bool write,Editor editor,
        MethodStamp? method=null,ProjectTools? project=null,bool extraGraph=false,string executor="longe",bool loading=false,bool hasActivePlan=false,bool memoryTools=false)
    {
        var dialogue=executor!="liupei" && model.Profile.Dialogue && model.Profile.SupportsTools &&
            model.Profile.Capabilities?.ToolCalling.Availability != CapabilityAvailability.Unavailable;
        // R-34 §2. The loading loop's catalogue is fixed for the task; every round offers a subset.
        var tools=loading ? Contracts.LiupeiTools(project!=null,grant.Materials.Length>0) :
            Contracts.Tools(write ? Stage.Propose : Stage.Answer,grant,method,dialogue,dialogue ? project : null,extraGraph,executor,hasActivePlan,memoryTools);
        var catalogDigest=Contracts.ToolCatalogDigest(tools);
        var hasEditor=binding.Services.Contains("documents@1") && editor.State==EditorState.Enabled;
        return RuntimeCapabilitySnapshot.Freeze(binding,model.Profile,hasEditor,
            hasEditor ? editor.Version : "",catalogDigest,Now);
    }

    // #61. Pure read-only reattachment using (resourceId, generation, cursor). Never mutates or cancels.
    private object Reattach(ReattachInput input)
    {
        var s=log.Read(input.Session);
        active.TryGetValue(s.Id,out var job);
        var liveId=job!=null && !string.IsNullOrEmpty(job.Step) ? $"model:{job.Id}:{job.Step}" : null;
        if (liveId!=null && liveId==input.ResourceId)
        {
            var head=job!.Visible.Length;
            var relation=input.Cursor<0 ? CursorRelation.Behind :
                input.Cursor>head ? CursorRelation.Ahead : CursorRelation.InRange;
            var outcome=HarnessDecisions.AttachCursor(relation,input.Generation==binding.Generation,true);
            if (outcome==AttachOutcome.RejectedGeneration) throw new DeskError("STALE");
            if (outcome==AttachOutcome.Delta)
            {
                var start=(int)input.Cursor;
                return new
                {
                    resourceId=liveId,outcome="delta",resync=false,generation=binding.Generation,
                    state=ResourceState.Running,cursor=head,
                    delta=job.Visible.ToString(start,head-start),frame=job.Frame,seq=s.Seq
                };
            }
            return new
            {
                resourceId=liveId,outcome="snapshotResync",resync=true,generation=binding.Generation,
                state=ResourceState.Running,cursor=head,text=job.Visible.ToString(),frame=job.Frame,seq=s.Seq
            };
        }
        if (s.Resources.TryGetValue(input.ResourceId,out var recorded))
        {
            var sameGen=input.Generation==binding.Generation ||
                (recorded.Generation!=null && input.Generation==recorded.Generation);
            var relation=input.Cursor<0 ? CursorRelation.Behind :
                input.Cursor>recorded.OutputCursor ? CursorRelation.Ahead : CursorRelation.InRange;
            var outcome=HarnessDecisions.AttachCursor(relation,sameGen,false);
            if (outcome==AttachOutcome.RejectedGeneration) throw new DeskError("STALE");
            return new
            {
                resourceId=recorded.ResourceId,outcome="snapshotResync",resync=true,
                generation=recorded.Generation ?? binding.Generation,
                recorded.State,cursor=recorded.OutputCursor,recorded.CompletionEvidence,
                recorded.ConflictDetected,recorded.Artifacts,seq=s.Seq
            };
        }
        throw new DeskError("STALE");
    }

    // #61 / R-5. Resolve a materialized tool artifact strictly within the current material grant.
    private object ViewArtifact(ArtifactInput input)
    {
        var s=log.Read(input.Session);
        var grant=View(s).Grant;
        if (grant.Revision!=input.Revision || s.Archived) throw new DeskError("REVOKED");
        var (reference,text)=artifacts.Resolve(s,grant,input.ArtifactId);
        return new {reference,text};
    }

    // R-13, R-14. Read only and app wide, so a blank composer (D-27) can list skills without
    // creating a journal. Whether an old task's digest is still present is decided by the page
    // from this list; the original stamp in the history is never rewritten.
    private object Skills()=>skills.Describe();

    private object Save(DraftInput input)
    {
        var s=log.Read(input.Session);
        if (s.Archived) throw new DeskError("READ_ONLY");
        if (input.Version!=s.DraftVersion) throw new DeskError("DRAFT_CHANGED");
        if (input.Text!=s.Draft)
        {
            log.Append(s,new Note("draft",Wire.Plain(input.Text,32000,true),
                Attachments:s.DraftFiles.Length==0 ? null : s.DraftFiles));
            ClearUploadsForSession(s.Id);
        }
        return new {s.DraftVersion,s.Seq};
    }

    private object Lookup(RequestRef input)
    {
        var s=log.Read(input.Session);
        var request=Wire.RequireId(input.Request);
        var note=s.Requests.GetValueOrDefault(request);
        var turn=note?.Task!=null ? s.Turns.GetValueOrDefault(note.Task) : null;
        var unresolved=note?.Task!=null ? s.UnresolvedFor(note.Task) : [];
        if (note?.Kind=="steerAccepted" && s.Steers.TryGetValue(request,out var steer))
        {
            return new
            {
                request,state=steer.StateKind,steerStatus=steer.Status,note.Task,note.DraftVersion,s.Seq,
                acceptedSeq=steer.AcceptedSeq,deliveredStep=steer.DeliveredStep,settledSeq=steer.SettledSeq,
                notDeliveredCode=steer.NotDeliveredCode,
                phase=turn?.Phase,terminalSeq=turn?.TerminalSeq,
                terminalCode=turn?.TerminalCode,generation=turn?.Generation,snapshotId=turn?.SnapshotId,
                unresolved
            };
        }
        return new
        {
            request,state=note?.Kind ?? "missing",note?.Task,note?.DraftVersion,s.Seq,
            acceptedSeq=turn?.AcceptedSeq,phase=turn?.Phase,terminalSeq=turn?.TerminalSeq,
            terminalCode=turn?.TerminalCode,generation=turn?.Generation,snapshotId=turn?.SnapshotId,
            unresolved
        };
    }

    // R-2, R-3, R-16, R-17, R-25, R-51, D-109 (#278).
    // Admit an in-turn steering message for an active Longe Agent task without interrupting the current step,
    // without escalating authority/access/approvals, and with strict idempotency + queue cap.
    private object Steer(SteerInput input)
    {
        var s=log.Read(input.Session);
        Wire.RequireId(input.Task);
        Wire.RequireId(input.Request);
        Wire.Plain(input.Text,32000,input.Attachments is {Length:>0});
        var fingerprint=Wire.Digest(new {binding.Identity,kind="steer",input});
        var prior=s.Requests.GetValueOrDefault(input.Request);
        var seen=prior==null ? SeenSteerKind.Missing :
            prior.Kind=="steerAccepted" && prior.Task==input.Task && prior.Fingerprint==fingerprint
                ? SeenSteerKind.Same : SeenSteerKind.Conflict;
        var activeJob=active.GetValueOrDefault(s.Id);
        var seat=LocalAgents.Seat(s.Model);
        var effectiveExecutor=activeJob?.Executor ?? s.Executor;
        var execKind=seat!=null ? SteerExecutorKind.LocalAgent :
            effectiveExecutor=="liupei" ? SteerExecutorKind.Liupei : SteerExecutorKind.Longe;
        var matchedJob=activeJob!=null && activeJob.Id==input.Task && s.Task==input.Task;
        var phase=matchedJob && activeJob!.Cancel.IsCancellationRequested
            ? SteerTurnPhase.Stopping
            : TurnPhaseOf(s.Phase);
        var slot=TurnSteeringCore.SlotOf(phase,matchedJob ? WaitKindOf(activeJob) : SteerWaitKind.None);
        var view=View(s);
        var grant=view.Grant;
        var validBinding=!s.ReadOnly && !s.Archived && matchedJob &&
            input.Revision==grant.Revision &&
            s.Model==activeJob!.Selection &&
            (!activeJob.Snapshot.External || grant.External) &&
            input.DraftVersion==s.DraftVersion &&
            s.Draft==input.Text &&
            s.DraftFiles.Select(f=>f.Id).SequenceEqual(input.Attachments ?? []);
        var queueFull=(matchedJob ? activeJob!.SteerQueue.Count : 0)>=TurnSteeringCore.MaxQueue;
        var verdict=TurnSteeringCore.DecideAccept(seen,execKind,slot,validBinding,queueFull);
        if (verdict==SteerAcceptVerdict.Replayed) return Lookup(new(s.Id,input.Request));
        if (verdict!=SteerAcceptVerdict.Accepted)
            throw new DeskError(TurnSteeringCore.RejectionErrorCode(verdict) ?? "STALE");

        // Host R-27: check storage gate after replay has been answered.
        binding.Space.RequireRequest();
        var job=activeJob!;
        var files=s.DraftFiles;
        // R-25 & R-51: validate attachments and egress binding BEFORE persisting steerAccepted.
        if (files.Any(f=>f.Image) && !job.Model.Profile.Images) throw new DeskError("NO_IMAGES");
        foreach (var stamp in files) _=Load(stamp);
        job.Grant.Check();
        ValidateModel(job.Model,job.Snapshot,job.Grant,job.Write,s.Id,job.Id);

        var order=++job.SteerOrder;
        var entry=log.Append(s,new Note("steerAccepted",input.Text,job.Id,
            Request:input.Request,Fingerprint:fingerprint,DraftVersion:input.DraftVersion,
            Step:order.ToString(CultureInfo.InvariantCulture),
            Attachments:files.Length==0 ? null : files,Generation:binding.Generation));
        job.SteerQueue.Add(new QueuedSteer(input.Request,fingerprint,input.Text,files,entry.Seq));
        ClearUploadsForSession(s.Id);
        return Lookup(new(s.Id,input.Request));
    }

    private object Submit(Submission input,bool retire)
    {
        var s=log.Read(input.Session);
        Wire.RequireId(input.Request);
        Wire.Plain(input.Text,32000,input.Attachments is {Length:>0});
        var view=View(s);
        var grant=view.Grant;
        var fingerprint=Wire.Digest(new {binding.Identity,input});
        var prior=s.Requests.GetValueOrDefault(input.Request);
        var state=prior==null ? RequestState.Missing :
            prior.Kind=="accepted" ? RequestState.Accepted : RequestState.Voided;
        // R-13. A stale catalogue revision or an unknown digest is an invalid request, not a new skill.
        var skill=skills.Resolve(input.Skill);
        // R-18, R-28, D-40. Explicit executor ("longe" default or "liupei") or persisted session executor.
        // Unknown executor or illegal combinations reject the submission without touching the journal.
        var executor=input.Executor ?? s.Executor;
        var executorOk=executor is "longe" or "liupei";
        // R-50. A local agent only reads and answers. What asks for more is refused as it stands, before anything is compared.
        var seat=LocalAgents.Seat(s.Model);
        var verdict=LocalAgentRules.Judge(seat,grant.External ? seat : null,input.Executor,input.Write,input.Skill!=null,
            input.Method!=null || input.MethodOptions!=null,input.ContinuePlanSeq!=null,RunningLocal,id=>Local(id)?.Found==true);
        if (verdict=="BAD_INPUT" && prior==null && !retire) throw new DeskError(verdict);
        if (seat!=null) { executor="longe"; executorOk=true; }
        LiupeiOptions? methodOptions=null;
        var optionsOk=true;
        if (input.MethodOptions!=null)
        {
            try { methodOptions=LiupeiHarness.NormalizeOptions(input.MethodOptions); }
            catch (DeskError) { optionsOk=false; }
        }
        // Per-request 六辔 kernel (D-31) under Longe Agent, or full 六辔 Harness under 六辔 Agent (D-38).
        var method=executor=="liupei"
            ? (input.Method==null || input.Method==LiupeiHarness.Id || input.Method==DependencyKernel.Id ? LiupeiHarness.Stamp : null)
            : (input.Method==null ? null : input.Method==DependencyKernel.Id ? DependencyKernel.Stamp : null);
        var methodOk=executor=="liupei" ? method!=null : (input.Method==null)==(method==null);
        // D-89 (#178). Explicit opt-in to carry forward a prior frozen plan contract into this follow-up turn.
        ProjectPlanRecord? carriedPlan=null;
        var carryPlanOk=true;
        if (input.ContinuePlanSeq is { } carrySeq)
        {
            carriedPlan=s.OwnEvents.LastOrDefault(e=>
                e.Item.Kind is "accepted" or "projectPlanAmended" &&
                e.Item.ProjectPlan is { } p && p.PlanSeq==carrySeq)?.Item.ProjectPlan;
            carryPlanOk=carriedPlan!=null && executor=="longe" && !input.Write && method==null && s.Workspace.Length>0;
        }
        var valid=!s.ReadOnly && !s.Archived && input.Revision==grant.Revision && s.Model==input.Model &&
            input.Expected==s.Seq && input.DraftVersion==s.DraftVersion && s.Draft==input.Text &&
            s.DraftFiles.Select(f=>f.Id).SequenceEqual(input.Attachments ?? []) &&
            executorOk && optionsOk && (input.Skill==null)==(skill==null) && methodOk && carryPlanOk &&
            // R-35 §4 (D-46). 六辔 Agent may take one of the semantic skills; the per-request kernel still may not.
            (executor=="liupei" || method==null || skill==null);
        var result=Decisions.Request(state,prior?.Fingerprint==fingerprint,valid,s.Busy || active.ContainsKey(s.Id),retire);
        switch (result)
        {
            case Admission.Replay: case Admission.Retired: return Lookup(new(s.Id,input.Request));
            case Admission.Conflict: throw new DeskError("CONFLICT");
            case Admission.Stale: throw new DeskError("STALE");
            case Admission.Busy: throw new DeskError("BUSY");
            case Admission.Seal:
                binding.Space.RequireChange();
                log.Append(s,new Note("voided",Request:input.Request,Fingerprint:fingerprint,DraftVersion:s.DraftVersion));
                return Lookup(new(s.Id,input.Request));
        }
        // Host R-27. Only a request that would start now is refused. A replay was answered above.
        binding.Space.RequireRequest();
        var model=Resolve(s) ?? throw new DeskError("MODEL");
        if (verdict!=null) throw new DeskError(verdict);
        var editor=ReadEditor();
        if (input.Write && (editor.State!=EditorState.Enabled || grant.TargetId==null || grant.Target==null || !binding.Services.Contains("documents@1")))
            throw new DeskError("NO_EDITOR");
        var files=s.DraftFiles;
        var graphInputs=method==null && executor!="liupei" ? null : CollectGraphInputs(files,input.Text,!model.Profile.External,executor=="liupei");
        var hasExtraGraph=graphInputs is {Count:>0};
        var memoryToolsEnabled=MemoryToolsEnabledFor(s,model,executor);
        var snapshot=ResolveSnapshot(model,grant,input.Write,editor,method,extraGraph:hasExtraGraph,executor:executor,memoryTools:memoryToolsEnabled);
        ValidateModel(model,snapshot,grant,input.Write,s.Id);
        // M11 D-107 #1: Once a session has injected high-sensitivity memory or matched a high-sensitivity past session,
        // switching to a lower-trust model in the same session rejects the turn to prevent assistant-reply leakage.
        if (executor=="longe" && !s.Tutorial && !s.Incognito && model is not GroupModel &&
            s.WatermarkLevel > Longe.Agent.Memory.DesktopEgressTrustMapper.MaxAllowedSensitivity(model))
            throw new DeskError("WATERMARK_EXCEEDED");
        if (files.Any(f=>f.Image) && !model.Profile.Images) throw new DeskError("NO_IMAGES");
        grant.Check();
        if (input.Write) grant.Target!.Check();
        // R-34 (D-46). 六辔 Agent without a sealed table loads the task in plain language. That needs a
        // model that calls tools; the offline practice model keeps the guidance of D-40.
        var loading=executor=="liupei" && !hasExtraGraph && !input.Write && model.Profile.Dialogue &&
            model.Profile.SupportsTools && snapshot.Capabilities.ToolCalling.Availability!=CapabilityAvailability.Unavailable &&
            !grant.Materials.Any(m=>!m.Source.Instruction && LiupeiHarness.HasBlock(grant.Read(m.Source.Id).Text));
        // R-34 §2. Only the three read probes, only inside the project, whatever the access mode.
        var project=executor=="liupei" ? loading ? ProjectFor(s,model,grant,false,true) : null :
            ProjectFor(s,model,grant,input.Write || method!=null);
        if (carriedPlan!=null && project==null) throw new DeskError("FOLDER");
        if (model is LocalAgent local) model=local.In(LocalFolder(s));
        if (project!=null || loading) snapshot=ResolveSnapshot(model,grant,input.Write,editor,method,project,hasExtraGraph,executor,loading,carriedPlan!=null,memoryToolsEnabled);
        if (model is GroupModel group)
        {
            var stage=input.Write ? Stage.Plan : Stage.Answer;
            var dialogue=executor!="liupei" && group.Profile.Dialogue && snapshot.Capabilities.ToolCalling.Availability != CapabilityAvailability.Unavailable;
            var activeProject=dialogue ? project : null;
            var extraStamps=hasExtraGraph ? graphInputs!.Values.Select(v=>v.Stamp).ToArray() : [];
            var instructionBytes=Wire.Utf8.GetByteCount(Contracts.Instruction(stage,grant,skill,method,dialogue,activeProject,extraStamps,executor,carriedPlan));
            var toolsBytes=Contracts.Tools(stage,grant,method,dialogue,activeProject,hasExtraGraph,executor,carriedPlan!=null,memoryToolsEnabled)
                .Sum(name=>Wire.Utf8.GetByteCount(Wire.Text(GoModel.Tool(name))));
            model=providers!.Start(group,s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="modelIntent")?.Item.Model,
                instructionBytes+toolsBytes+Wire.Utf8.GetByteCount(Wire.Text(ContextView.Lines(History(s,view))))+
                Wire.Utf8.GetByteCount(input.Text),s.Effort);
            snapshot=ResolveSnapshot(model,grant,input.Write,editor,method,project,hasExtraGraph,executor,loading,carriedPlan!=null,memoryToolsEnabled);
            ValidateModel(model,snapshot,grant,input.Write,s.Id);
            if (executor=="longe" && !s.Tutorial && !s.Incognito &&
                s.WatermarkLevel > Longe.Agent.Memory.DesktopEgressTrustMapper.MaxAllowedSensitivity(model))
                throw new DeskError("WATERMARK_EXCEEDED");
            if (files.Any(f=>f.Image) && !model.Profile.Images) throw new DeskError("NO_IMAGES");
        }
        var userInstructionsDir=executor!="liupei" && !s.Tutorial && model.Profile.Dialogue
            ? ReadUserInstructionsDir() : null;
        var effectiveMaxInput=snapshot.Capacity>0
            ? Math.Min(snapshot.MaxInput,Math.Max(0,snapshot.Capacity-snapshot.Reserve))
            : snapshot.MaxInput;
        var pinnedInstructions=executor!="liupei" && !s.Tutorial && model.Profile.Dialogue &&
            (project!=null || !string.IsNullOrEmpty(userInstructionsDir))
            ? PinnedInstructions.Discover(project?.Root,userInstructionsDir,effectiveMaxInput)
            : null;
        var job=new Job(s,Wire.Id(),grant,model,snapshot,input.Text,input.Write,editor.Revision,skill,method,project,files,executor,methodOptions,graphInputs,pinnedInstructions,carriedPlan,memoryToolsEnabled)
        {
            PreTurnWatermark=s.WatermarkLevel,
            TurnHadExternalOrToolOutput=HasExternalOrToolContext(s,files)
        };
        if (pinnedInstructions!=null) lockedInstructions[s.Id]=pinnedInstructions;
        else lockedInstructions.Remove(s.Id);
        if (loading)
        {
            // R-34. One case per task: a new message is a new 立问.
            job.Case=new LiupeiCase { ProjectBound=project!=null,HasMaterials=grant.Materials.Length>0,Question=input.Text };
            (job.Next,job.Reins,_)=job.Case.Compute();
        }
        // R-2. A refused admission leaves no durable trace: the summary is written only
        // after the adapter's preflight, immediately before the acceptance itself.
        var summary=Prepare(job,view);
        model.Preflight(job.NextTurn());
        (model as GroupTask)?.Commit();
        if (summary!=null) Summarize(s,summary);
        job.TurnStartSeq=s.Seq;
        CommitTurnMemorySnapshots(s,job);
        var acceptedEntry=log.Append(s,new Note("accepted",input.Text,job.Id,JobState.Accepted,input.Request,fingerprint,
            Model:s.Model,Sources:grant.Materials.Select(m=>m.Source).ToArray(),DraftVersion:input.DraftVersion,
            Skill:skill==null ? null : skills.Stamp(skill),Method:method,
            Attachments:files.Length==0 ? null : files,Generation:binding.Generation,
            Capability:snapshot.ToStamp(),Executor:executor=="longe" ? null : executor,MethodOptions:methodOptions,
            ProjectPlan:carriedPlan));
        job.AcceptedUserSeq=acceptedEntry.Seq;
        TagCurrentTurnUserMessage(job);
        freshGroups.Remove(s.Id);
        ClearUploadsForSession(s.Id);
        active.Add(s.Id,job);
        var worker=Task.Run(()=>DriveAsync(job));
        workers.Add(worker);
        _=worker.ContinueWith(t=>{lock(sync) workers.Remove(t);},CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return Lookup(new(s.Id,input.Request));
    }

    // R-52. The project's folder, or none: then it works in a new empty one that is deleted afterwards.
    // Re-verifies directory identity on disk every time so a swapped/moved/symlinked folder is caught as FOLDER.
    private string? LocalFolder(Conversation s)
    {
        if (s.Workspace.Length==0) return null;
        Reopen(s.Workspace);
        if (!TryGetPresentWorkspace(s.Workspace,false,out var root)) throw new DeskError("FOLDER");
        if (new ProjectBrowser(root,s.Workspace).Present()) return root;
        MarkWorkspaceMoved(s.Workspace,false,root);
        throw new DeskError("FOLDER");
    }

    private static ProjectPlanRecord? ActivePlanFor(Conversation s)
    {
        var lastAccepted=s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="accepted");
        if (lastAccepted==null || string.IsNullOrEmpty(lastAccepted.Item.Task)) return null;
        var taskId=lastAccepted.Item.Task;
        var amended=s.OwnEvents.LastOrDefault(e=>e.Seq>lastAccepted.Seq &&
            e.Item.Kind=="projectPlanAmended" && e.Item.Task==taskId)?.Item.ProjectPlan;
        return amended ?? lastAccepted.Item.ProjectPlan;
    }

    private static void ValidateModel(IModel model,RuntimeCapabilitySnapshot snapshot,AccessGrant grant,
        bool write,string session,string? task=null)
    {
        snapshot.RequireExecution(write,grant.Materials.Length!=0);
        if (snapshot.External && !grant.External) throw new DeskError("NO_ROUTE");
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

    // D-43 / R-33. Read-only provider usage queries run outside slot.Gate and sync lock; cancelled on dispose.
    public async Task<object> UsageAsync(JsonElement input,CancellationToken token)
    {
        UsageService service;
        lock (sync)
        {
            if (closed || usage==null) throw new DeskError("DENIED");
            service=usage;
        }
        if (input.ValueKind==JsonValueKind.Object && input.TryGetProperty("operation",out var action) &&
            action.ValueKind==JsonValueKind.String && action.GetString() is "save" or "remove" or "link" or "unlink")
            binding.Space.RequireChange();
        try
        {
            var result=await service.DispatchAsync(input,token).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(result,UsageService.ResponseJson);
        }
        // The workbench stopped while the query ran. A caller that went away itself is not told anything.
        catch (Exception e) when (e is ObjectDisposedException ||
            e is OperationCanceledException && !token.IsCancellationRequested) { throw new DeskError("DENIED"); }
        catch (IOException e) when (binding.Space.Report(e,"settings")) { throw new DeskError(StorageRules.Code); }
    }

    public ValueTask DisposeAsync()
    {
        Task[] tasks;
        TaskCompletionSource gate;
        lock (sync)
        {
            if (deskState==DeskState.Disposed) return ValueTask.CompletedTask;
            if (disposeTask!=null) return new ValueTask(disposeTask);
            deskState=DeskState.Draining;
            foreach (var job in active.Values) Cancel(job,"DISABLED");
            CancelAllColdReviews();
            CancelAllHostVerifies();
            uploads.Clear();
            tasks=workers.ToArray();
            gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disposeTask=gate.Task;
        }
        return new ValueTask(DrainDisposeAsync(tasks,gate));
    }

    private async Task DrainDisposeAsync(Task[] tasks,TaskCompletionSource gate)
    {
        try
        {
            // R-33. Usage queries stop at once. They do not wait for running tasks to wind down.
            var queries=usage?.DisposeAsync() ?? ValueTask.CompletedTask;
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            finally
            {
                await queries.ConfigureAwait(false);
                if (settings is IAsyncDisposable lifetime) await lifetime.DisposeAsync().ConfigureAwait(false);
                if (providers!=null) await providers.DisposeAsync().ConfigureAwait(false);
                lock (sync)
                {
                    access.Clear();
                    memoryEngine?.Dispose();
                    log.Dispose();
                    foreach (var adapter in adapters.Values.OfType<IDisposable>()) adapter.Dispose();
                    if (settings is IDisposable d) d.Dispose();
                    deskState=DeskState.Disposed;
                }
            }
            gate.TrySetResult();
        }
        catch (Exception ex)
        {
            gate.TrySetException(ex);
            throw;
        }
    }
}
