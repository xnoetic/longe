using System.Globalization;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Longe.Agent.Ports;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record SessionInput(string Session);
internal sealed record CreateInput(string Session,bool Tutorial=false,string? ProjectSession=null,bool Exercise=false,
    string? Agent=null,bool Incognito=false,string? InitialDraft=null);
internal sealed record NodInput(string Agent);
internal sealed record PageInput(string Session,long After=0);
internal sealed record RequestRef(string Session,string Request);
internal sealed record DraftInput(string Session,long Version,string Text);
internal sealed record Submission(string Session,string Request,long Expected,long DraftVersion,string Revision,
    string Model,string Text,bool Write=false,SkillChoice? Skill=null,string? Method=null,
    string[]? Attachments=null,string? Executor=null,LiupeiOptions? MethodOptions=null,
    long? ContinuePlanSeq=null, OfferedSegment[]? Cards=null, SkillReviewIntent? SkillReview=null);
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
public sealed record LeaveTaskSummary(string Session, string Title, string Workspace, bool Busy,
    string? Pending, string[] Unresolved, string? Task = null, bool Stopping = false);
public sealed record ActiveTaskSummary(string SessionId,string TaskId,string Title,string? PendingKind);

public sealed partial class AgentDesk : IAsyncDisposable
{
    private readonly DeskBinding binding;
    private readonly TimeProvider time;
    private readonly Journal log;
    private readonly SessionOrganization org;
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
    private readonly HashSet<string> modelReselectPending=new(StringComparer.Ordinal);
    private long usageModuleEpoch;
    private DeskState deskState=DeskState.Open;
    private Task? disposeTask;
    private bool closed=>deskState!=DeskState.Open;
    private DateTimeOffset Now=>time.GetUtcNow();
    private bool IsSessionBusy(string sessionId)=>
        active.ContainsKey(sessionId) || activeColdReviews.ContainsKey(sessionId) || activeHostVerifies.ContainsKey(sessionId);

    // R-13. The descriptor pins the exact workbench package and the reviewed embedded bytes.
    // Only the Host checks the developer signature. An app cannot opt itself in.
    public static byte[] BundledSkillDescriptor(string packageHash)=>Wire.Utf8.GetBytes("agent@1/skills/"+Wire.Digest(
        new BundledSkillDescriptorPayload(packageHash,SkillCatalog.Bundled.Select(s=>new BundledSkillDigestItem(s.Id,s.Version,s.Digest,s.Outputs)).ToArray())));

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
        UsageService? usageService=null,
        Action<string>? orgFault=null,WebService? webService=null)
    {
        binding=app;
        time=clock ?? TimeProvider.System;
        adapters=models.ToDictionary(m=>m.Profile.Id,StringComparer.Ordinal);
        settings=connections;
        providers=directory;
        web=workspaceTools && app.Services.Contains("models@1") ? webService ?? new WebService(app) : null;
        usage=usageService;
        projectTools=workspaceTools;
        skills=new SkillCatalog(app.Generation,app.PackageHash,catalog ?? SkillCatalog.Bundled);
        IReadOnlyList<string> owners=app.Owners is null ? new[]{app.Identity} :
            [..app.Owners.Append(app.Identity).Distinct(StringComparer.Ordinal)];
        log=journal ?? new Journal(app.Store,app.Identity,time,owners,app.Storage);
        log.OnAppended=OnJournalAppended;
        org=new SessionOrganization(log.DirectoryPath,log.Own,binding.Space,time){ Fault=orgFault };
        documents=effects ?? new DocumentService(app.EffectStore ?? Path.Combine(app.Store,"effects"),app.Identity,time);
        artifacts=new ArtifactStore(Path.Combine(app.Store,"artifacts"),app.Identity,owners);
        managedWorktrees=new ManagedWorktreeStore(app.Store);
        inlineToolOutputBytes=inlineToolBytes;
        inlineToolOutputLines=inlineToolLines;
        checkpointSummarizer=summarizer;
        RestoreProjectRoots();
        RestoreSuggestions();
        RecoverPendingDeletionsOnBoot();
    }

    // D-113, R-12 (#303). Automatically finishes any *.deleting crash residuals on startup when
    // no other live writer holds writer.lock. Does nothing when the store has no *.deleting files.
    private void RecoverPendingDeletionsOnBoot()
    {
        try
        {
            if (!Directory.Exists(log.DirectoryPath)) return;
            if (!Directory.EnumerateFiles(log.DirectoryPath, "*.deleting").Any()) return;
            log.CompletePendingDeletions();
        }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException)
        {
            // Another live writer owns the partition or storage is read-only/paused; leave untouched.
        }
    }

    public static string? Export(string store,string identity,IReadOnlyList<string>? owners=null)
    {
        using var original=new Journal(store,identity,TimeProvider.System,owners);
        return original.Export();
    }

    private void AuthorizeOperation(string operation,bool trusted)
    {
        // D-88, R-1. Authorize every invocation against the Port 6 default-deny operation whitelist
        // instead of relying on an opaque boolean gate alone.
        if (!DesktopOperationPolicy.TryMap(operation,trusted,out var actor,out var opKind) ||
            !operationAuthorizer.IsAllowed(actor,opKind))
            throw new DeskError("DENIED");
    }

    public object Invoke(string operation,JsonElement input,bool trusted)=>InvokePrepared(operation,input,trusted,null);

    private object InvokePrepared(string operation,JsonElement input,bool trusted,PreparedLibrary? library,NoteProjection? notes=null)
    {
        AuthorizeOperation(operation,trusted);
        if (Browses(operation,trusted)) return Browse(operation,input);
        if (!trusted && operation=="memoryMaintain" && input.Input<MemoryMaintainInput>() is { Action:"consolidate" } request)
            return RunConsolidationAsync(request,CancellationToken.None).GetAwaiter().GetResult();
        // M17 (#404): External AG-UI network I/O runs strictly outside AgentDesk's sync lock.
        if (trusted && operation is "externalAgUiSend" or "externalAgUiStop")
            return ExternalAgUiHostAsync(operation, input, CancellationToken.None).GetAwaiter().GetResult();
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
                    (true,"resolveReference")=>ResolveReference(input.Input<ResolveReferenceInput>()),
                    (false,"search")=>Search(input.Input<SearchInput>()),
                    (false,"organize")=>Organize(input.Input<OrganizeInput>()),
                    (false,"organization")=>Organization(input.Input<OrganizationInput>()),
                    (false,"fork")=>Fork(input.Input<ForkInput>()),
                    (false,"create")=>Create(input.Input<CreateInput>()),
                    (false,"snapshot")=>Snapshot(input.Input<PageInput>()),
                    (false,"skills")=>Skills(library),
                    (false,"draft")=>Save(input.Input<DraftInput>()),
                    (false,"attach")=>Attach(input.Input<AttachInput>()),
                    (false,"detach")=>Detach(input.Input<DetachInput>()),
                    (false,"attachment")=>ReadAttachment(input.Input<AttachmentRef>()),
                    (false,"erase")=>Erase(input.Input<EraseInput>()),
                    (false,"lookup")=>Lookup(input.Input<RequestRef>()),
                    (false,"submit" or "void")=>LibrarySubmit(input.Input<Submission>(),operation=="void",library,notes),
                    (false,"steer")=>Steer(input.Input<SteerInput>()),
                    (false,"stop")=>Stop(input.Input<StopInput>()),
                    (false,"answer")=>Answer(input.Input<AnswerInput>()),
                    (false,"output")=>Output(input.Input<OutputInput>()),
                    (false,"compress")=>Compress(input.Input<SessionVersion>()),
                    (false,"reconcile")=>Reconcile(input.Input<SessionVersion>()),
                    (false,"reattach")=>Reattach(input.Input<ReattachInput>()),
                    (false,"materialCard")=>InspectCard(input.Input<MaterialQuery>()),
                    (false,"resourceState")=>ResourceStateFor(input.Input<ResourceStatusInput>()),
                    (false,"resourceWriteState")=>ResourceWriteStateFor(input.Input<ResourceStatusInput>()),
                    (false,"coldReviewStop")=>StopColdReview(input.Input<StopInput>()),
                    (false,"attributeDeviation")=>AttributeDeviation(input.Input<DeviationAttributionInput>()),
                    (false,"liupeiJob")=>LiupeiJobAction(input.Input<LiupeiJobInput>()),
                    (false,"triageColdReview")=>TriageColdReview(input.Input<ColdReviewTriageInput>()),
                    (false,"memoryList")=>MemoryList(input.Input<MemoryListInput>()),
                    (false,"memorySave")=>MemorySave(input.Input<MemorySaveInput>()),
                    (false,"memoryDelete")=>MemoryDelete(input.Input<MemoryDeleteInput>()),
                    (false,"memoryMaintain")=>MemoryMaintain(input.Input<MemoryMaintainInput>()),
                    (false,"taskBoard")=>TaskBoardInvoke(input.Input<TaskBoardInput>()),
                    (true,"taskBoardAuth")=>TaskBoardAuthInvoke(input.Input<TaskBoardAuthInput>()),
                    (false,"leadState")=>LeadState(input.Input<SessionInput>()),
                    (false,"legionState")=>LegionState(input.Input<SessionInput>()),
                    (false,"externalAgUiList")=>ExternalAgUiList(input.Input<ExternalAgUiListInput>()),
                    (true,"externalAgUiRegister")=>ExternalAgUiRegister(input.Input<ExternalAgUiRegisterInput>()),
                    (true,"review")=>Review(input.Input<StopInput>()),
                    (true,"background")=>BackgroundList(input.Input<BackgroundInput>(),false),
                    (true,"stopBackground")=>BackgroundList(input.Input<BackgroundInput>(),true),
                    (true,"decide")=>Decide(input.Input<ReviewInput>()),
                    (true,"leadConfigure")=>LeadConfigure(input.Input<LeadConfigureInput>()),
                    (true,"leadDispatch")=>LeadDispatch(input.Input<LeadDispatchInput>()),
                    (true,"leadStop")=>LeadStop(input.Input<LeadStopInput>()),
                    (true,"legionScan")=>LegionScan(input.Input<LegionScanInput>()),
                    (true,"legionConfirm")=>LegionConfirm(input.Input<LegionConfirmInput>()),
                    (true,"legionVerify")=>LegionVerify(input.Input<LegionVerifyInput>()),
                    (true,"legionAdopt")=>LegionAdopt(input.Input<LegionAdoptInput>()),
                    (true,"coldReviewPreview")=>PreviewColdReview(input.Input<ColdReviewPreviewInput>()),
                    (true,"coldReviewStart")=>StartColdReview(input.Input<ColdReviewStartInput>()),
                    (true,"hostVerifyPreview")=>PreviewHostVerify(input.Input<StopInput>()),
                    (true,"hostVerify")=>StartHostVerify(input.Input<HostVerifyInput>()),
                    (true,"normsCheckupPreview")=>PreviewNormsCheckup(input.Input<NormsCheckupPreviewInput>()),
                    (true,"normsCheckupStart")=>StartNormsCheckup(input.Input<NormsCheckupStartInput>()),
                    (true,"resourceProviders")=>ResourceProviders(input.Input<ResourceProvidersInput>()),
                    (true,"resourceGrant")=>GrantResource(input.Input<ResourceGrantInput>()),
                    (true,"resourceRevoke")=>RevokeResource(input.Input<ResourceRevokeInput>()),
                    (true,"resourceStatus")=>ResourceStateFor(input.Input<ResourceStatusInput>()),
                    (true,"resourceWriteProviders")=>ResourceWriteProviders(input.Input<ResourceProvidersInput>()),
                    (true,"resourceWriteGrant")=>GrantResourceWrite(input.Input<ResourceWriteGrantInput>()),
                    (true,"resourceWriteRevoke")=>RevokeResourceWrite(input.Input<ResourceWriteRevokeInput>()),
                    (true,"resourceWriteStatus")=>ResourceWriteStateFor(input.Input<ResourceStatusInput>()),
                    (true,"resourceWriteCard")=>ResourceWriteCardFor(input.Input<ResourceWriteCardInput>()),
                    (true,"access")=>ChangeAccess(input.Input<AccessInput>()),
                    (true,"practice")=>Practice(input.Input<SessionInput>()),
                    (true,"picker")=>new AvailabilityView(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()),
                    (true,"publication")=>Publication(input.Input<SessionInput>()),
                    (true,"project")=>LinkProject(input.Input<ProjectLink>()),
                    (true,"worktreePreview")=>WorktreePreview(input.Input<SessionInput>()),
                    (true,"worktreeChoice")=>ChooseWorktreeResume(input.Input<WorktreeChoiceInput>()),
                    (true,"folder")=>CurrentFolder(input.Input<SessionInput>()),
                    (true,"material")=>ViewMaterial(input.Input<MaterialRef>()),
                    (true,"artifact")=>ViewArtifact(input.Input<ArtifactInput>()),
                    (true,"select")=>Select(input.Input<ProjectInput>()),
                    (true,"grant")=>Grant(input.Input<GrantInput>()),
                    (true,"revoke")=>Revoke(input.Input<SessionInput>()),
                    (true,"editor")=>ConfigureEditor(input.Input<EditorInput>()),
                    (true,"webSettings")=>WebSettings(),
                    (true,"webSettingsChange")=>ChangeWebSettings(input.Input<WebSettingsInput>()),
                    (true,"providers")=>providers?.Describe() ?? new AvailabilityView(false),
                    (true,"provider")=>Rechecked(()=>ConfigureProvider(input)),
                    (true,"connection")=>settings?.Describe() ?? new AvailabilityView(false),
                    (true,"credential")=>ConfigureConnection(input),
                    (true,"handoff")=>PreviewRoute(input.Input<SessionInput>()),
                    (true,"route")=>Route(input.Input<RouteInput>()),
                    (true,"nod")=>Nod(input.Input<NodInput>()),
                    (true,"suggest")=>Suggestion(input.Input<SuggestionInput>()),
                    _=>throw new DeskError("DENIED")
                };
                return JsonSerializer.SerializeToElement(result,AgentJsonContext.GetStrictTypeInfo(result.GetType()));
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
            // S-12. Only an actual model choice in this conversation can renew chat access.
            // Changes to effort preserve the original selection and its history boundary.
            var boundary=s.OwnEvents.LastOrDefault(e=>e.Item.Kind is "grant" or "revoke" or "archive" ||
                e.Item.Kind=="route" && e.Item.EffortOnly!=true);
            var model=Resolve(s);
            var external=model==null || model.Profile.External;
            var start=ContextView.RecoverFrom(s.Seq,boundary?.Seq ?? 0,external,
                boundary?.Item.Kind is "grant" or "route");
            view=new Access(s.Workspace,s.Model,Math.Max(start,s.Origin?.Through ?? 0));
            if (boundary is {Item.Kind:"route" or "grant",Item.ChatReceipt:{ } saved} &&
                model is RouteModel or GroupModel && !s.ReadOnly && !s.Archived && !s.Tutorial &&
                providers?.ChatReceipt(s.Id,model,create:false) is { } live &&
                ContextView.ResumeChat(boundary.Item.Model==s.Model,saved.Binding,live.Binding) &&
                ContextView.CoveredSources(saved.Sources,live.Sources))
            {
                var grant=AccessGrant.Empty(s.Workspace,s.Model) with {External=true};
                view.ApplyRoute(grant,s.Seq,ContextView.ResumeReferences(s,boundary));
            }
            access[s.Id]=view;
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

    /// <summary>R-50, R-52. Called when a local-agent shell stops running (disabled, removed, or in repair).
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
        StopResourcesForPackage(packageId);
    }

    /// <summary>D-77, R-62. Snapshot of in-flight tasks for the native shell close/quit dialog.</summary>
    public IReadOnlyList<ActiveTaskSummary> ActiveTasks()
    {
        lock (sync)
            return active.Values
                .Select(job => new ActiveTaskSummary(job.Session.Id, job.Id, job.Session.Title, job.Pending?.Kind))
                .ToArray();
    }

    /// <summary>D-77, R-62. Cooperatively requests cancellation of every in-flight task without claiming completion.</summary>
    public int RequestStopAllTasks(string reason = "SHUTDOWN")
    {
        lock (sync)
        {
            var jobs = active.Values.ToArray();
            foreach (var job in jobs) Cancel(job, reason);
            return jobs.Length;
        }
    }

    /// <summary>M5 #135, R-92, D-71. Called when the effective answering provider of a replaceable workbench module
    /// changes (takeover, manual switch, revoke, disable, repair or uninstall). Never touches built-in settings or secrets (D-17).</summary>
    public void WorkbenchModuleChanged(string interfaceName,string? providerKey,bool isOwn,string reason)
    {
        _=(providerKey,isOwn,reason);
        lock (sync)
        {
            if (closed) return;
            if (interfaceName=="longe.workbench.usage@1")
            {
                usageModuleEpoch++;
                return;
            }
            if (interfaceName!="longe.workbench.models@1") return;
            // Before cancelling: a freed place must not start the next card on the old choice.
            TryNotifyTaskBoard(() => Board.WithdrawAuth());
            foreach (var job in active.Values.ToArray())
                Cancel(job,"MODULE_CHANGED");
            CancelAllColdReviews();
            CancelAllHostVerifies();
            foreach (var id in log.List())
            {
                try
                {
                    // R-92. Append to the job's live journal so its stop event follows the reset.
                    var s=active.TryGetValue(id,out var running) ? running.Session : log.Read(id);
                    if (s.Tutorial || s.ReadOnly) continue;
                    modelReselectPending.Add(s.Id);
                    if (access.TryGetValue(s.Id,out var view)) view.WithdrawExternal();
                    if (!s.Archived && s.Model.Length>0)
                    {
                        log.Append(s,new Note("route","模型配置提供方已切换，请重新选择模型",
                            Model:"",References:[],Effort:"",Code:"MODULE_CHANGED"));
                    }
                }
                catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>M5 #135, R-92. Whether a session must reselect its model before submitting again.</summary>
    public bool IsModelReselectRequired(string sessionId)
    {
        lock (sync)
        {
            if (modelReselectPending.Contains(sessionId)) return true;
            try
            {
                var s=log.Read(sessionId);
                return !s.Tutorial && s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="route")?.Item.Code=="MODULE_CHANGED";
            }
            catch (DeskError) { return false; }
        }
    }

    public long UsageModuleEpoch { get { lock (sync) return usageModuleEpoch; } }


    private object Create(CreateInput request)
    {
        var source=request.ProjectSession==null ? null : log.Read(Wire.RequireId(request.ProjectSession));
        if (source!=null && (source.ReadOnly || source.Archived || source.Tutorial || source.Workspace.Length==0 || request.Tutorial))
            throw new DeskError("WORKSPACE");
        if (request.Agent!=null && request.Agent is not ("longe" or "liupei") &&
            (request.Tutorial || Local(request.Agent)==null)) throw new DeskError("BAD_INPUT");
        var sessionId=Wire.RequireId(request.Session);
        if (log.IsDeletionReserved(sessionId) || (source!=null && log.IsDeletionReserved(source.Id)))
            throw new DeskError("DELETING");
        var existed=log.Exists(sessionId);
        // A-192. A blank composer closing before the debounce can create and save
        // in one service round trip. Never repurpose create to edit a prior session.
        if (request.InitialDraft is { } first)
        {
            AuthorizeOperation("draft",false);
            if (request.Incognito || request.Tutorial) throw new DeskError("BAD_INPUT");
            if (existed) throw new DeskError("DRAFT_CHANGED");
            Wire.Plain(first,32000,true);
        }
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
        if (request.InitialDraft is { } text)
        {
            Save(s,0,text);
            return new SessionSeqView(s.Id,s.Seq,s.DraftVersion);
        }
        return new SessionSeqView(s.Id,s.Seq);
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
            Effort:preferred.ReasoningEffort ?? "",ChatReceipt:providers.ChatReceipt(s.Id,model,create:true)));
        var view=new Access(s.Workspace,s.Model,s.Seq);
        view.BeginRoute(s.Workspace,s.Model,model.Profile.External,s.Seq);
        access[s.Id]=view;
    }

    // What the composer shows. Never an address, a key state or a decision.
    private static ModelNamingView Naming(IModel? model,string id,string? effort)=>new(
        id,
        model switch {RouteModel r=>r.Descriptor.Name,null=>id=="" ? "选择模型" : "模型不可用",_=>model.Profile.Label},
        model switch {RouteModel r=>r.ProviderLabel,GroupModel=>"智能路由",_=>null},
        model is GroupModel,
        model switch {RouteModel r=>r.Effort,GroupModel g=>g.Efforts.Count==0 ? null : string.IsNullOrEmpty(effort) ? g.Group.Effort : effort,_=>null});

    private string? ModelLabelFor(Conversation s)
    {
        if (string.IsNullOrEmpty(s.Model)) return null;
        return Resolve(s) switch
        {
            RouteModel r=>r.Descriptor.Name,
            GroupModel g=>g.Profile.Label,
            LocalAgent a=>a.Kind.Label,
            { } m=>m.Profile.Label,
            null=>null
        };
    }

    private OrganizationSessionFact FactFrom(string id,Conversation s,DateTimeOffset? updated=null)
    {
        var stamp=updated ?? s.Events.Last(e=>e.Item.Kind is not ("read" or "unread")).Time;
        var boundAt=s.OwnEvents.FirstOrDefault(e=>e.Item.Kind=="project")?.Time;
        return new OrganizationSessionFact(
            id,
            s.Workspace,
            s.Archived,
            s.Tutorial,
            Broken:false,
            Blank:s.Blank,
            Busy:IsSessionBusy(id) || s.Busy,
            Pending:active.GetValueOrDefault(id)?.Pending!=null,
            Updated:stamp,
            WorkspaceBoundAt:boundAt);
    }

    private Dictionary<string,OrganizationSessionFact> CollectOrganizationFacts(
        Dictionary<string,long>? seqs=null,
        HashSet<string>? orphans=null)
    {
        var facts=new Dictionary<string,OrganizationSessionFact>(StringComparer.Ordinal);
        foreach (var id in log.List())
        {
            try
            {
                var s=log.Read(id);
                var stamp=s.Events.Last(e=>e.Item.Kind is not ("read" or "unread")).Time;
                facts[id]=FactFrom(id,s,stamp);
                seqs?.Add(id,s.Seq);
                if (s.Busy && !active.ContainsKey(id)) orphans?.Add(id);
            }
            catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException)
            {
                facts[id]=new OrganizationSessionFact(id,"",false,false,Broken:true,Blank:false,Busy:false,Pending:false,DateTimeOffset.MinValue);
            }
        }
        return facts;
    }

    // D-77. Reading a leave summary must not consume list notices or change session state.
    public IReadOnlyList<LeaveTaskSummary> LeaveTasks()
    {
        var rows = new List<LeaveTaskSummary>();
        lock (sync)
        {
            foreach (var id in log.List())
            {
                try
                {
                    var s = log.Read(id);
                    var busy = active.TryGetValue(id, out var job);
                    var unresolved = s.UnresolvedFor(null);
                    if (busy || unresolved.Length != 0)
                        rows.Add(new(id, s.ListTitle, s.Workspace, busy, job?.Pending?.Kind,
                            unresolved.Select(d => d.Id).ToArray(), job?.Id, s.Phase == JobState.Stopping));
                }
                catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException)
                {
                    // As in ListSessions, a damaged record must not hide other sessions.
                    rows.Add(new(id, "会话记录损坏", "", false, "damaged", []));
                }
            }
        }
        return rows;
    }

    private object ListSessions()
    {
        var entries=new List<(string Id,DateTimeOffset Updated,Conversation? Conv,Note? Naming,DateTimeOffset? NamingTime,
            string? Grouped,DateTimeOffset? GroupTime,bool Broken)>();
        var facts=new Dictionary<string,OrganizationSessionFact>(StringComparer.Ordinal);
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
                facts[id]=FactFrom(id,s,stamp);
                entries.Add((id,stamp,s,naming?.Item,naming?.Time,
                    grouping==null ? null : grouping.Item.Kind=="ungroup" ? "ungroup" : "group",
                    grouping?.Time,false));
            }
            catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException)
            {
                facts[id]=new OrganizationSessionFact(id,"",false,false,Broken:true,Blank:false,Busy:false,Pending:false,DateTimeOffset.MinValue);
                entries.Add((id,DateTimeOffset.MinValue,null,null,null,null,null,true));
            }
        }
        var orgSnap=org.ReadSnapshot(facts,persistReconcile:true,consumeDetachNotice:true);
        var rows=new List<(DateTimeOffset Updated,SessionListRowView Row)>(entries.Count);
        // Only a presentation hint. Resolve again at the operation boundary before opening a path.
        var worktrees=new Dictionary<string,ManagedWorktreeEntry?>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            orgSnap.Memberships.TryGetValue(item.Id,out var groupId);
            var tagIds=orgSnap.SessionTags.GetValueOrDefault(item.Id) ?? [];
            if (item.Broken || item.Conv==null)
            {
                rows.Add((DateTimeOffset.MinValue,new SessionListRowView(item.Id,"会话记录损坏",true,
                    Broken:true,GroupId:groupId,TagIds:tagIds,PendingTagIds:[])));
                continue;
            }
            var s=item.Conv;
            if (!worktrees.TryGetValue(s.Workspace,out var wt))
                worktrees.Add(s.Workspace,wt=managedWorktrees.FindByWorkspace(s.Workspace));
            orgSnap.PendingIntents.TryGetValue(item.Id,out var pendingIntent);
            rows.Add((item.Updated,new SessionListRowView(item.Id,s.ListTitle,s.ReadOnly,s.Seq,item.Updated,
                s.Events[0].Time,s.Workspace,s.Project,s.Tutorial,s.Pinned,s.Unread,s.Archived,Seated(s),
                s.Task,s.Busy && !active.ContainsKey(item.Id),s.Events.LastOrDefault(Conversation.Ended)?.Seq,
                item.Naming?.Text,item.NamingTime,item.Grouped,item.GroupTime,active.ContainsKey(item.Id),
                s.Draft.Length+s.DraftFiles.Length!=0,s.Blank,active.GetValueOrDefault(item.Id)?.Pending?.Kind,
                ParentWorkspace:wt?.CleanedAt!=null ? wt.ParentWorkspaceId : null,
                ParentProject:wt?.CleanedAt!=null ? Path.GetFileName(wt.ParentRootPath) : null,
                WorktreeState:wt==null ? null : wt.CleanedAt!=null ? "cleaned" : "active",
                WorktreeBranch:wt?.BranchName,GroupId:groupId,TagIds:tagIds,
                PendingGroupId:pendingIntent?.GroupId,PendingTagIds:pendingIntent?.TagIds ?? [],
                ModelLabel:ModelLabelFor(s))));
        }
        var preferred=providers?.Default;
        var initial=preferred==null ? null : providers!.Find(preferred.Id,preferred.ReasoningEffort,forNew:true);
        if (initial!=null && !providers!.IsOffered(initial)) initial=null;
        if (initial!=null)
            try { initial.Check("",null); } catch (DeskError) { initial=null; }
        return new SessionListView(
            adapters.Values.OfType<LocalAgent>().Where(a=>a.Running)
                .Select(a=>new LocalAgentView(a.Kind.Id,a.Kind.Label,a.Kind.Description,a.Found)).ToArray(),
            LocalAgentRules.Open(ReadSteward(),null,null,RunningLocal).Seat ?? "longe",
            initial==null ? null : Naming(initial,preferred!.Id,preferred.ReasoningEffort),
            rows.OrderByDescending(x=>x.Updated).Select(x=>x.Row).ToArray(),
            links.OrderBy(t=>t.Distance).Select(t=>new ProjectEdgeView(t.Parent,t.Child)).ToArray(),
            orgSnap.OrgRevision, orgSnap.OrganizationBroken,
            orgSnap.ReconciledDetachments.Select(d=>new DetachmentView(d.SessionId,d.GroupId,d.GroupName)).ToArray(),
            orgSnap.Tags, orgSnap.Groups);
    }

    // R-68. Only the current bundled workbench receives both bindings from BuiltinServices.Bind.
    // A previous signature may share stored history, but cannot claim support for these tools.
    private bool DesktopUi=>projectTools && binding.RunningApps!=null;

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
        var unresolved=s.UnresolvedFor(null);
        var chosen=Resolve(s);
        var model=chosen?.Profile;
        var live=!s.Archived;
        var resolvedCapability=job?.Snapshot.ToStamp() ??
            (chosen is { } liveAdapter ?
                ResolveSnapshot(liveAdapter,grant,false,editor,executor:s.Executor,uiSession:s).ToStamp() : null);
        var activeTurn=s.Task!=null && s.Turns.TryGetValue(s.Task,out var turnLedger) ? new TurnView(
            turnLedger.TaskId,turnLedger.AcceptedSeq,turnLedger.StartedSeq,turnLedger.StoppingSeq,
            turnLedger.TerminalSeq,turnLedger.Phase,turnLedger.TerminalCode,
            turnLedger.Generation,turnLedger.SnapshotId) : null;
        var turnChecks=TurnChecksFor(s,orphan);
        var steerSlot=job==null ? SteerSlot.Idle :
            TurnSteeringCore.SlotOf(job.Cancel.IsCancellationRequested ? SteerTurnPhase.Stopping : TurnPhaseOf(s.Phase),WaitKindOf(job));
        var canSteer=job!=null && !s.ReadOnly && !s.Archived &&
            job.Executor=="longe" && job.Gate==null && LocalAgents.Seat(s.Model)==null &&
            steerSlot is SteerSlot.Accepted or SteerSlot.Running or SteerSlot.WaitingActionApproval;
        return new SnapshotView(
            s.Id,s.Seq,s.Title,s.Draft,s.DraftVersion,s.DraftFiles,DraftImageDimensions(s),ErasedIn(s),model?.Images,
            model is {Images:true} ? model.MaxImageDimension : null,s.Model,s.Tutorial,Seated(s),
            Naming(chosen,s.Model,s.Effort),
            model?.Label ?? (s.Model=="" ? "选择模型" : "模型不可用"),
            model?.Destination,model?.External,live && grant.External,
            s.ReadOnly || s.Archived,s.Archived,s.Pinned,s.Origin,s.HasTurns,
            job?.Snapshot.Capacity ?? model?.Capacity,job?.Snapshot.Reserve ?? model?.Reserve,
            s.Torn,s.Task,orphan ? JobState.Interrupted : s.Phase,orphan,
            orphan ? s.RecoveredDocument() : s.Document,unresolved,
            job!=null,job?.Pending?.Kind,
            canSteer,job?.SteerQueue.Count ?? 0,TurnSteeringCore.MaxQueue,
            job?.Pending is {Questions:{} questions} wait ? new AskWaitView(wait.Id,wait.Until,wait.Lead,questions) : null,
            job?.Pending is {Kind:ProjectPlan.DecisionKind,ProjectPlan:{} draft} planWait ? new PendingProjectPlanView(
                planWait.Id,planWait.PlanSeq,planWait.ProjectPlanDigest,planWait.Until,draft) : null,
            job?.Pending is {Kind:ProjectPlan.AmendDecisionKind,ProjectPlan:{} amendDraft,PreviousPlan:{} prevPlan} amendWait ? new PendingProjectPlanAmendView(
                amendWait.Id,amendWait.PlanSeq,prevPlan.PlanSeq,amendDraft.AmendReason,amendWait.ProjectPlanDigest,
                amendWait.Until,amendDraft,ProjectPlan.ComputeDiff(prevPlan,amendDraft)) : null,
            ActivePlanFor(s),
            job?.Pending?.Action?.Subject,
            job?.Commands.Values.Count(c=>!c.Run.Result.IsCompleted) ?? 0,job?.Commands.Count>0,
            projectTools && LocalAgents.Seat(s.Model)==null ? s.Mode : null,
            Seated(s),
            HasPresentWorkspace(s.Workspace,s.Tutorial),
            NeedsWorktreeChoice(s) is { } cleanedWt ? new WorktreeCleanedView(
                cleanedWt.ParentWorkspaceId,cleanedWt.BranchName) : null,
            job?.Visible.ToString() ?? "",
            job?.Visible.Length ?? 0,job?.Frame ?? 0,
            job?.Step,binding.Generation,
            resolvedCapability,
            DescribeResourceState(s),
            DescribeResourceWriteState(s),
            activeTurn,
            turnChecks,
            activeHostVerifies.ContainsKey(s.Id),
            TurnCheck.ProjectMetrics(s,turnChecks),
            BuildInstructionHealth(s,job,chosen),
            SkillLinkage.Project(s),
            ProjectColdReviews(s),
            !s.Tutorial && (modelReselectPending.Contains(s.Id) ||
                s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="route")?.Item.Code=="MODULE_CHANGED"),
            ProjectNormsCheckups(s),
            ProjectMemorySummaryForSnapshot(s),
            s.Resources.Values.ToArray(),
            s.Checkpoints.ToArray(),
            s.Project,s.Workspace,s.Workspace.Length>0,grant.Revision,
            input.After==0 ? [GoModel.Tool(Contracts.Read),GoModel.Tool(Contracts.Graph),
                GoModel.Tool(Contracts.Harness),GoModel.Tool(Contracts.Propose),
                GoModel.Tool(Dialogue.Todo),GoModel.Tool(Dialogue.Ask),GoModel.Tool(ProjectPlan.Tool),
                GoModel.Tool(ProjectPlan.AmendTool),
                ..chosen!=null && GeneratedUiTools.Offered(DesktopUi,chosen,s,s.Executor,false,null)
                    ? new[]{GoModel.Tool(GeneratedUiTools.Guide),GoModel.Tool(GeneratedUiTools.Draw)} : [],
                GoModel.Tool(Longe.Agent.Memory.DesktopMemoryTools.SaveMemory),
                GoModel.Tool(Longe.Agent.Memory.DesktopMemoryTools.ProposeMemory),
                GoModel.Tool(Longe.Agent.Memory.DesktopMemoryTools.SearchPastSessions),
                GoModel.Tool(BundledAppTools.ListContainersTool),
                GoModel.Tool(BundledAppTools.ReadContainerTool),
                GoModel.Tool(BundledAppTools.SearchContainerTool),
                GoModel.Tool(BundledAppTools.ReadItemTool),
                ..ProjectTools.Readers.Concat(ProjectTools.Writers).Select(GoModel.Tool)] : null,
            input.After==0 ? [
                new ExecutorView("longe","Longe Agent","默认执行者，按会话处理材料、对话与受控文档起草。"),
                new ExecutorView("liupei","六辔 Agent","做完先自己量、再换人挑错，改好才交。")
            ] : null,
            live ? grant.Materials.Select(m=>m.Source).ToArray() : [],live ? grant.Target?.Name : null,
            editor.State,live && editor.State==EditorState.Enabled && grant.TargetId!=null,
            history.Where(e=>e.Item.Kind is not ("draft" or "omitted")).Select(UiForDisplay).ToArray(),history.LastOrDefault()?.Seq ?? input.After,
            ContextView.Authorized(s,view.From,view.Handoff).Select(i=>i.Seq).ToArray(),
            // R-44, 05-ui (#418). The yardstick line, the current step and the ledger behind the delivery card.
            s.Executor=="liupei" ? job?.Gate ?? LatestGate(s) : null,job?.GateStepText,job?.GateStepText==null ? null : job.GateStepSince);
    }

    // #63. Resolve an immutable capability snapshot bound to this generation, adapter and tool catalog.
    private RuntimeCapabilitySnapshot ResolveSnapshot(IModel model,AccessGrant grant,bool write,Editor editor,
        MethodStamp? method=null,ProjectTools? project=null,bool extraGraph=false,string executor="longe",
        bool loading=false,bool hasActivePlan=false,bool memoryTools=false,ExternalToolCapability[]? externalResources=null,bool webTools=false,
        bool calendarReminderTool=false,bool calendarJournalTool=false,bool localSkillTools=false,SkillReviewIntent? review=null,
        ExternalResourceProvider[]? bundledReadApps=null,Conversation? uiSession=null,bool leadMode=false)
    {
        var dialogue=executor!="liupei" && model.Profile.Dialogue && model.Profile.SupportsTools &&
            model.Profile.Capabilities?.ToolCalling.Availability != CapabilityAvailability.Unavailable;
        // R-34 §2. The loading loop's catalogue is fixed for the task; every round offers a subset.
        var generatedUi=!leadMode && review==null && uiSession!=null && GeneratedUiTools.Offered(DesktopUi,model,uiSession,executor,write,method,project);
        var tools=loading ? Contracts.LiupeiTools(project!=null,grant.Materials.Length>0) :
            Contracts.Tools(write ? Stage.Propose : Stage.Answer,grant,method,dialogue,dialogue ? project : null,extraGraph,executor,hasActivePlan,memoryTools,externalResources,webTools,calendarReminderTool,calendarJournalTool,localSkillTools,review,bundledReadApps,generatedUi,leadMode);
        var catalogDigest=Contracts.ToolCatalogDigest(tools);
        var hasEditor=binding.Services.Contains("documents@1") && editor.State==EditorState.Enabled;
        var baseSnap=RuntimeCapabilitySnapshot.Freeze(binding,model.Profile,hasEditor,
            hasEditor ? editor.Version : "",catalogDigest,Now);
        return externalResources is { Length:>0 } && executor=="longe"
            ? RuntimeCapabilitySnapshot.FreezeWithExternal(baseSnap,externalResources)
            : baseSnap;
    }

    // #61. Pure read-only reattachment using (resourceId, generation, cursor). Never mutates or cancels.
    private object Reattach(ReattachInput input)
    {
        var s=log.Read(input.Session);
        active.TryGetValue(s.Id,out var job);
        var liveId=job!=null && !string.IsNullOrEmpty(job.Step) ? $"model:{job.Id}:{job.Step}" : null;
        if (job!=null && job.Commands.TryGetValue(input.ResourceId,out var command))
        {
            Check(job,false);
            if (input.Generation!=binding.Generation) throw new DeskError("STALE");
            var resync=input.Cursor<0 || input.Cursor>command.Run.Cursor;
            (string Text,int Cursor,bool More) slice;
            try { slice=command.Run.ReadFrom(resync ? 0 : (int)input.Cursor); }
            catch (ToolRefusal) { resync=true;slice=command.Run.ReadFrom(0); }
            return new ReattachCommandView(command.Id,resync ? "snapshotResync" : "delta",resync,
                binding.Generation,s.Resources[command.Id].State,slice.Cursor,
                resync ? null : slice.Text,resync ? slice.Text : null,slice.More,s.Seq,
                command.Run.DroppedBytes,command.OutputNotice);
        }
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
                return new ReattachDeltaView(
                    liveId,"delta",false,binding.Generation,
                    ResourceState.Running,head,
                    job.Visible.ToString(start,head-start),job.Frame,s.Seq);
            }
            return new ReattachLiveResyncView(
                liveId,"snapshotResync",true,binding.Generation,
                ResourceState.Running,head,job.Visible.ToString(),job.Frame,s.Seq);
        }
        if (s.Resources.TryGetValue(input.ResourceId,out var recorded))
        {
            var sameGen=input.Generation==binding.Generation ||
                (recorded.Generation!=null && input.Generation==recorded.Generation);
            var relation=input.Cursor<0 ? CursorRelation.Behind :
                input.Cursor>recorded.OutputCursor ? CursorRelation.Ahead : CursorRelation.InRange;
            var outcome=HarnessDecisions.AttachCursor(relation,sameGen,false);
            if (outcome==AttachOutcome.RejectedGeneration) throw new DeskError("STALE");
            return new ReattachRecordedResyncView(
                recorded.ResourceId,"snapshotResync",true,
                recorded.Generation ?? binding.Generation,
                recorded.State,recorded.OutputCursor,recorded.CompletionEvidence,
                recorded.ConflictDetected,recorded.Artifacts,s.Seq);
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
        return new ArtifactView(reference,text);
    }

    // R-13, R-14. Read only and app wide, so a blank composer (D-27) can list skills without
    // creating a journal. Whether an old task's digest is still present is decided by the page
    // from this list; the original stamp in the history is never rewritten.
    private object Skills(PreparedLibrary? reply)=>reply==null ? skills.Describe() : Present(reply);

    private object Save(DraftInput input)=>Save(log.Read(input.Session),input.Version,input.Text);

    private DraftVersionView Save(Conversation s,long version,string text)
    {
        if (s.Archived) throw new DeskError("READ_ONLY");
        if (version!=s.DraftVersion) throw new DeskError("DRAFT_CHANGED");
        if (text!=s.Draft)
        {
            log.Append(s,new Note("draft",Wire.Plain(text,32000,true),
                Attachments:s.DraftFiles.Length==0 ? null : s.DraftFiles));
            ClearUploadsForSession(s.Id);
        }
        return new DraftVersionView(s.DraftVersion,s.Seq);
    }

    private object Lookup(RequestRef input,SubmitOrgSyncResult? orgSync=null)
    {
        var s=log.Read(input.Session);
        var request=Wire.RequireId(input.Request);
        var note=s.Requests.GetValueOrDefault(request);
        var turn=note?.Task!=null ? s.Turns.GetValueOrDefault(note.Task) : null;
        var unresolved=note?.Task!=null ? s.UnresolvedFor(note.Task) : [];
        if (note?.Kind=="steerAccepted" && s.Steers.TryGetValue(request,out var steer))
        {
            return new SteerLookupView(
                request,steer.StateKind,steer.Status,note.Task,note.DraftVersion,s.Seq,
                steer.AcceptedSeq,steer.DeliveredStep,steer.SettledSeq,steer.NotDeliveredCode,
                turn?.Phase,turn?.TerminalSeq,turn?.TerminalCode,turn?.Generation,turn?.SnapshotId,
                unresolved);
        }
        var update=orgSync!=null && (orgSync.Promoted || orgSync.GroupAttachSkipped!=null) ? orgSync : null;
        return new LookupView(
            request,note?.Kind ?? "missing",note?.Task,note?.DraftVersion,s.Seq,
            turn?.AcceptedSeq,turn?.Phase,turn?.TerminalSeq,
            turn?.TerminalCode,turn?.Generation,turn?.SnapshotId,
            unresolved,update?.GroupId,update?.GroupAttachSkipped,update?.OrgRevision);
    }

    // R-2, R-3, R-16, R-17, R-25, R-51, D-109 (#278).
    // Admit an in-turn steering message for an active Longe Agent task without interrupting the current step,
    // without escalating authority/access/approvals, and with strict idempotency + queue cap.
    private static bool FitsReturnedDraft(List<QueuedSteer> queue,string text,AttachmentStamp[] files)
    {
        if (queue.Count>=TurnSteeringCore.MaxQueue) return false;
        var texts=queue.Select(st=>st.Text).Append(text).Where(t=>t.Length>0);
        if (string.Join("\n\n",texts).Length>32000) return false;
        var allFiles=queue.SelectMany(st=>st.Attachments).Concat(files).DistinctBy(f=>f.Id).ToArray();
        return allFiles.Length<=Attachments.MaxCount && allFiles.Sum(f=>f.Size)<=Attachments.MaxTotal;
    }

    private object Steer(SteerInput input)
    {
        var s=log.Read(input.Session);
        Wire.RequireId(input.Task);
        Wire.RequireId(input.Request);
        Wire.Plain(input.Text,32000,input.Attachments is {Length:>0});
        var fingerprint=Wire.Digest(new SteerFingerprintPayload(binding.Identity,"steer",input));
        var prior=s.Requests.GetValueOrDefault(input.Request);
        var seen=prior==null ? SeenSteerKind.Missing :
            prior.Kind=="steerAccepted" && prior.Task==input.Task && prior.Fingerprint==fingerprint
                ? SeenSteerKind.Same : SeenSteerKind.Conflict;
        var activeJob=active.GetValueOrDefault(s.Id);
        var seat=LocalAgents.Seat(s.Model);
        // R-16. 六辔 Agent does not take steering, also while its loop runs as Longe Agent (#418).
        var effectiveExecutor=activeJob?.Gate!=null ? "liupei" : activeJob?.Executor ?? s.Executor;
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
        // D-109: all queued inputs must fit in one draft on stop or restart.
        var queueFull=matchedJob && !FitsReturnedDraft(activeJob!.SteerQueue,input.Text,s.DraftFiles);
        var verdict=TurnSteeringCore.DecideAccept(seen,execKind,slot,validBinding,queueFull);
        if (verdict==SteerAcceptVerdict.Replayed) return Lookup(new(s.Id,input.Request));
        if (verdict!=SteerAcceptVerdict.Accepted)
            throw new DeskError(TurnSteeringCore.RejectionErrorCode(verdict) ?? "STALE");

        // Host R-27: check storage gate after replay has been answered.
        binding.Space.RequireRequest();
        var job=activeJob!;
        var files=s.DraftFiles;
        // R-25 & R-51: validate attachments and egress binding BEFORE persisting steerAccepted.
        var profile=job.Model.Profile;
        if (files.Any(f=>f.Image) && !profile.Images) throw new DeskError("NO_IMAGES");
        foreach (var stamp in files)
        {
            var data=Load(stamp);
            // D-114. The active route may have a lower limit than the selected group.
            if (!stamp.Image || profile.MaxImageDimension<=0) continue;
            var (width,height)=Attachments.Measure(data);
            if (Math.Max(width,height)>profile.MaxImageDimension)
                throw new DeskError("IMAGE_DIMENSION_LIMIT",
                    Attachments.DimensionLimitMessage(stamp.Name,width,height,profile.Label,profile.MaxImageDimension));
        }
        job.Grant.Check();
        ValidateModel(job.Model,job.Snapshot,job.Grant,job.Write,s.Id,job.Id);

        var order=++job.SteerOrder;
        var remoteStamp=currentRemoteCaller is { } steerRemote
            ? ComputeClampedStamp(s,steerRemote,s.Seq+1)
            : null;
        var entry=log.Append(s,new Note("steerAccepted",input.Text,job.Id,
            Request:input.Request,Fingerprint:fingerprint,DraftVersion:input.DraftVersion,
            Step:order.ToString(CultureInfo.InvariantCulture),
            Attachments:files.Length==0 ? null : files,Generation:binding.Generation,
            RemoteTurn:remoteStamp));
        if (remoteStamp!=null)
            job.Project?.SetMode(EffectiveModeFor(s.Mode,remoteStamp));
        job.SteerQueue.Add(new QueuedSteer(input.Request,fingerprint,input.Text,files,entry.Seq,currentRemoteCaller?.DeviceId));
        ClearUploadsForSession(s.Id);
        return Lookup(new(s.Id,input.Request));
    }

    private object Submit(Submission input,bool retire,PreparedLibrary? library,NoteProjection? notes)
    {
        var s=log.Read(input.Session);
        Wire.RequireId(input.Request);
        Wire.Plain(input.Text,32000,input.Attachments is {Length:>0});
        var view=View(s);
        var grant=view.Grant;
        var fingerprint=Wire.Digest(new SubmissionFingerprintPayload(binding.Identity,input));
        var prior=s.Requests.GetValueOrDefault(input.Request);
        var state=prior==null ? RequestState.Missing :
            prior.Kind=="accepted" ? RequestState.Accepted : RequestState.Voided;
        // R-13. A stale catalogue revision or an unknown digest is an invalid request, not a new skill.
        var skill=library?.Skill ?? skills.Resolve(input.Skill);
        // R-18, R-28, D-40. Explicit executor ("longe" default or "liupei") or persisted session executor.
        // Unknown executor or illegal combinations reject the submission without touching the journal.
        var executor=input.Executor ?? s.Executor;
        var executorOk=executor=="longe" || executor=="liupei" && input.Skill?.Library==null;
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
        // M5 #135, R-92 (workbench R-10, R-21). New submissions require explicit model reselection after provider change.
        if (prior==null && !retire && !s.Tutorial &&
            (modelReselectPending.Contains(s.Id) ||
             s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="route")?.Item.Code=="MODULE_CHANGED"))
            throw new DeskError("MODEL_RESELECT_REQUIRED");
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
        // R-55 (#230). After unarchiving a session whose managed worktree was cleaned, never silently
        // execute or write in parent main; require explicit rebuild or switch confirmation first.
        if (NeedsWorktreeChoice(s)!=null) throw new DeskError("WORKTREE_CLEANED");
        var model=Resolve(s) ?? throw new DeskError("MODEL");
        if (verdict!=null) throw new DeskError(verdict);
        var editor=ReadEditor();
        if (input.Write && (editor.State!=EditorState.Enabled || grant.TargetId==null || grant.Target==null || !binding.Services.Contains("documents@1")))
            throw new DeskError("NO_EDITOR");
        var files=s.DraftFiles;
        var graphInputs=method==null && executor!="liupei" ? null : CollectGraphInputs(files,input.Text,!model.Profile.External,executor=="liupei");
        var hasExtraGraph=graphInputs is {Count:>0};
        var memoryToolsEnabled=MemoryToolsEnabledFor(s,model,executor);
        var (calendarReminderEnabled,calendarJournalEnabled)=CalendarToolsEnabledFor(s,model,executor);
        var skillLink=SkillToolLink(s,model,grant,executor,input.Write,method);
        var extResources=executor=="longe" && input.SkillReview==null ? ResourceCapabilitiesFor(s,executor) : [];
        var bundledReadApps=input.SkillReview==null ? BundledReadProvidersFor(s,model,executor) : [];
        var webSession=input.SkillReview==null ? WebFor(s,model,executor,method) : null;
        bool offersWeb=webSession!=null && s.Mode!=AccessMode.Plan;
        var snapshot=ResolveSnapshot(model,grant,input.Write,editor,method,extraGraph:hasExtraGraph,executor:executor,memoryTools:memoryToolsEnabled,externalResources:extResources,webTools:offersWeb,calendarReminderTool:calendarReminderEnabled,calendarJournalTool:calendarJournalEnabled,localSkillTools:skillLink!=null,review:input.SkillReview,bundledReadApps:bundledReadApps,uiSession:s);
        ValidateModel(model,snapshot,grant,input.Write,s.Id);
        // Skills R-13. A review is a dialogue with only the audit tools, never a pending edit or a skill invocation.
        SkillReviewFinding? improve=null;
        if (input.SkillReview is { } review)
        {
            if (skillLink==null || snapshot.Capabilities.ToolCalling.Availability==CapabilityAvailability.Unavailable)
                throw new DeskError("SKILL_REVIEW_UNAVAILABLE");
            if (input.Skill!=null || input.ContinuePlanSeq!=null || files.Length!=0 || input.Cards is { Length:>0 })
                throw new DeskError("BAD_INPUT");
            improve=review.Target(s);
        }
        // D-107. All executors can carry history, even without memory tools.
        if (model is not GroupModel) RequireMemoryEgress(s,model);
        if (files.Any(f=>f.Image) && !model.Profile.Images) throw new DeskError("NO_IMAGES");
        grant.Check();
        if (input.Write) grant.Target!.Check();
        // R-34 (D-46). 六辔 Agent without a sealed table loads the task in plain language. That needs a
        // model that calls tools; the offline practice model keeps the guidance of D-40.
        var loading=executor=="liupei" && !hasExtraGraph && !input.Write && model.Profile.Dialogue &&
            model.Profile.SupportsTools && snapshot.Capabilities.ToolCalling.Availability!=CapabilityAvailability.Unavailable &&
            !grant.Materials.Any(m=>!m.Source.Instruction && LiupeiHarness.HasBlock(grant.Read(m.Source.Id).Text));
        var submitRemoteStamp=currentRemoteCaller is { } submitRemote
            ? ComputeClampedStamp(s,submitRemote,s.Seq+1)
            : null;
        AccessMode? submitModeOverride=submitRemoteStamp!=null
            ? EffectiveModeFor(s.Mode,submitRemoteStamp)
            : null;
        // R-44, R-22 (D-98, #418). Bound to a project, 六辔 Agent works with the same project tools as
        // Longe Agent, and the verdict table decides whether the work is done. The loop runs as Longe Agent.
        var gateProject=loading && LocalAgents.Seat(s.Model)==null ? ProjectFor(s,model,grant,false,modeOverride:submitModeOverride,gate:true) : null;
        var gate=gateProject!=null;
        if (gate) loading=false;
        var loopExecutor=gate ? "longe" : executor;
        // R-34 §2. Only the three read probes, only inside the project, whatever the access mode.
        var leadMode=executor=="longe" && IsLeadSession(s);
        if (leadMode && input.SkillReview!=null) throw new DeskError("SKILL_REVIEW_UNAVAILABLE");
        var project=leadMode ? null : gate ? gateProject : executor=="liupei" ? loading ? ProjectFor(s,model,grant,false,true) : null :
            ProjectFor(s,model,grant,input.Write || method!=null || input.SkillReview!=null,modeOverride:submitModeOverride);
        if (carriedPlan!=null && project==null) throw new DeskError("FOLDER");
        if (model is LocalAgent local) model=local.In(LocalFolder(s));
        if (project!=null || loading || leadMode) snapshot=ResolveSnapshot(model,grant,input.Write,editor,method,project,hasExtraGraph,loopExecutor,loading,carriedPlan!=null,memoryToolsEnabled,extResources,offersWeb,calendarReminderEnabled,calendarJournalEnabled,skillLink!=null,input.SkillReview,bundledReadApps,s,leadMode);
        RuntimeStamp? groupClock=null;
        if (model is GroupModel group)
        {
            var stage=input.Write ? Stage.Plan : Stage.Answer;
            var dialogue=loopExecutor!="liupei" && group.Profile.Dialogue && snapshot.Capabilities.ToolCalling.Availability != CapabilityAvailability.Unavailable;
            var activeProject=dialogue ? project : null;
            var extraStamps=hasExtraGraph ? graphInputs!.Values.Select(v=>v.Stamp).ToArray() : [];
            var generatedUi=!leadMode && input.SkillReview==null && GeneratedUiTools.Offered(DesktopUi,group,s,executor,input.Write,method,activeProject);
            var estimate=AdmissionMeter(s,group,
                Contracts.Instruction(stage,grant,skill,method,dialogue,activeProject,extraStamps,loopExecutor,carriedPlan,extResources,offersWeb,calendarReminderEnabled,calendarJournalEnabled,skillLink!=null,input.SkillReview,bundledReadApps,generatedUi,leadMode),
                Contracts.Tools(stage,grant,method,dialogue,activeProject,hasExtraGraph,loopExecutor,carriedPlan!=null,memoryToolsEnabled,extResources,offersWeb,calendarReminderEnabled,calendarJournalEnabled,skillLink!=null,input.SkillReview,bundledReadApps,generatedUi,leadMode),
                History(s,view),input.Text,out groupClock,memoryToolsEnabled);
            model=providers!.Start(group,s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="modelIntent")?.Item.Model,
                0,s.Effort,MaxDraftImageDimension(files),estimate);
            bundledReadApps=input.SkillReview==null ? BundledReadProvidersFor(s,model,executor) : [];
            snapshot=ResolveSnapshot(model,grant,input.Write,editor,method,project,hasExtraGraph,loopExecutor,loading,carriedPlan!=null,memoryToolsEnabled,extResources,offersWeb,calendarReminderEnabled,calendarJournalEnabled,skillLink!=null,input.SkillReview,bundledReadApps,s,leadMode);
            ValidateModel(model,snapshot,grant,input.Write,s.Id);
            RequireMemoryEgress(s,model);
            if (files.Any(f=>f.Image) && !model.Profile.Images) throw new DeskError("NO_IMAGES");
        }
        var userInstructionsDir=loopExecutor!="liupei" && !s.Tutorial && model.Profile.Dialogue
            ? ReadUserInstructionsDir() : null;
        var effectiveMaxInput=EffectiveMaxInputOf(snapshot);
        var pinnedInstructions=loopExecutor!="liupei" && !s.Tutorial && model.Profile.Dialogue &&
            (project!=null || !string.IsNullOrEmpty(userInstructionsDir))
            ? PinnedInstructions.Discover(project?.Root,userInstructionsDir,effectiveMaxInput)
            : null;
        var referencedUris=ReferenceContext.ExtractUris(input.Text,EffectiveReferenceRegistry);
        var modelMaxSens=ReferenceLimit(model);
        if (s.ReferenceWatermark>modelMaxSens) throw new DeskError("WATERMARK_EXCEEDED");
        if ((input.Cards?.Length ?? 0) != (notes?.Segments?.Length ?? 0)) throw new DeskError("REVOKED");
        var referencesBlock=BuildReferencesForTurn(s,referencedUris,modelMaxSens,notes);
        var job=new Job(s,Wire.Id(),grant,model,snapshot,input.Text,input.Write,editor.Revision,skill,method,project,files,loopExecutor,methodOptions,graphInputs,pinnedInstructions,carriedPlan,memoryToolsEnabled,referencesBlock,binding.GuardSettings?.Invoke(),calendarReminderEnabled,calendarJournalEnabled,bundledReadApps)
        {
            Web=webSession, Clock=groupClock, Notes=notes, DesktopUi=DesktopUi, LeadMode=leadMode,
            SkillLink=skillLink, ReviewIntent=input.SkillReview, ImprovementTarget=improve,
            TurnHadExternalOrToolOutput=HasExternalOrToolContext(s,files) || referencesBlock.Entries.Any(e=>e.Status==ReferenceOutcomeStatus.Card)
        };
        if (gate) StartGate(job);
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
        // From here a storage failure can leave an already accepted journal record. A repeated
        // request is resolved by the fingerprint above, never by spending the selection again.
        if (library?.Choice?.Library is { } use)
        {
            issuedLibrary.Remove(use.Ticket);
            if (!s.Incognito) binding.ExternalResources?.RecordAppTouch(use.Provider, "ai.longe.skills.library@1");
        }
        (model as GroupTask)?.Commit();
        var wasBlank=s.Blank;
        if (summary!=null) Summarize(s,summary);
        // R-58 (#228). Persist ONLY ordered URI pointers and raised watermark tag — never 600-char card summaries.
        Longe.Agent.Core.Ports.SensitivityLevel? raisedWatermark=referencesBlock.UpdatedWatermark>s.ReferenceWatermark
            ? referencesBlock.UpdatedWatermark
            : null;
        var acceptedEntry=log.Append(s,new Note("accepted",input.Text,job.Id,JobState.Accepted,input.Request,fingerprint,
            Model:s.Model,Sources:grant.Materials.Select(m=>m.Source).ToArray(),DraftVersion:input.DraftVersion,
            Skill:skill==null ? null : library?.Choice is { Library: { } origin } selection ?
                new(skill.Id,skill.Label,skill.Version,skill.Digest,selection.Catalog,origin.Provider,origin.Revision) :
                skills.Stamp(skill),Method:method,
            Attachments:files.Length==0 ? null : files,Generation:binding.Generation,
            Capability:snapshot.ToStamp(),Executor:executor=="longe" ? null : executor,MethodOptions:methodOptions,
            ProjectPlan:carriedPlan,RuntimeContext:job.Clock,
            Segments:notes?.Segments?.Select(x => x.Stamp).ToArray(),
            MaterialSources:notes?.Segments?.Select(x => x.Source).ToArray(),
            ReferencedUris:referencedUris.Length==0 ? null : referencedUris,
            ProjectInput:pinnedInstructions is { PinnedBlock.Length:>0 } ? true : null,
            ReferenceWatermark:raisedWatermark,Watermark:raisedWatermark,
            RemoteTurn:submitRemoteStamp is { } rs ? rs with { Seq=s.Seq+1 } : null,LiupeiJob:job.Gate));
        job.AcceptedUserSeq=acceptedEntry.Seq;
        TagCurrentTurnUserMessage(job);
        freshGroups.Remove(s.Id);
        ClearUploadsForSession(s.Id);
        active.Add(s.Id,job);
        // CR-26 / CR-27 (#234). Cancel pending 4s debounce or rework review -> doing on human follow-up.
        NotifyTaskBoardFollowUp(s.Id);
        // R-58 §3 & §4. Primary accepted record is already durable; pending intent promotion runs
        // only on initial blank -> first accepted transition (never on Replay) and must never fail Submit.
        SubmitOrgSyncResult? orgSync=null;
        if (wasBlank)
        {
            try { orgSync=org.PromotePendingIntentOnSubmit(s.Id,()=>CollectOrganizationFacts()); }
            catch { orgSync=new SubmitOrgSyncResult(false,null,[],"STORAGE",0); }
        }
        var worker=Task.Run(()=>DriveAsync(job));
        workers.Add(worker);
        _=worker.ContinueWith(t=>{lock(sync) workers.Remove(t);},CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return Lookup(new(s.Id,input.Request),orgSync);
    }

    private SensitivityLevel ReferenceLimit(IModel? model)
    {
        var limit=Longe.Agent.Memory.DesktopEgressTrustMapper.MaxAllowedSensitivity(model);
        if (model!=null && binding.ModelMaxSensitivity?.Invoke(model.Profile.Id,model.Profile.External) is { } cap && cap<limit)
            return cap;
        return limit;
    }

    // Never transfer a cached card across authorization, source or content changes. The next
    // submission projects the new state; changing a frozen request after preflight is forbidden.
    private void CheckReferences(Job job)
    {
        var s=job.Session;
        if (s.ReferenceWatermark==SensitivityLevel.Public && job.ReferencesBlock is not {BlockText.Length:>0}) return;
        var cap=ReferenceLimit(job.Model);
        if (s.ReferenceWatermark>cap) throw new DeskError("WATERMARK_EXCEEDED");
        if (job.ReferencesBlock is not {BlockText.Length:>0} frozen) return;
        var current=BuildReferencesForTurn(s,ReferenceContext.ExtractUris(job.Question,EffectiveReferenceRegistry),
            cap,job.Notes);
        if (!string.Equals(current.BlockText,frozen.BlockText,StringComparison.Ordinal) ||
            current.UpdatedWatermark>s.ReferenceWatermark)
            throw new DeskError("REVOKED");
    }

    // R-57, R-59, R-60 (#228). Structured read-only pointer resolution channel (never Bash).
    private object ResolveReference(ResolveReferenceInput input)
    {
        var missing=new ReferenceResolveResponse("missing",ReferencePolicy.MissingPlaceholder);
        if (!Wire.ValidId(input.Session)) return missing;
        Conversation s;
        try { s=log.Read(input.Session); }
        catch (DeskError) { return missing; }
        if (s.Archived || s.ReadOnly) return missing;
        var parsed=ReferenceParser.ParseUri(input.Uri,EffectiveReferenceRegistry);
        if (!parsed.Ok || parsed.Reference is not { } reference) return missing;
        var limit=ReferenceLimit(Resolve(s));
        if (reference.IsSlotAddress)
        {
            if (s.WatermarkLevel>limit ||
                !long.TryParse(reference.SlotId,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var slotId) ||
                ReferenceContext.ResolveSlot(s,reference.Id,slotId) is not { } slot) return missing;
            return new ReferenceResolveResponse("card","OK",Kind:reference.Kind,Title:$"逻辑槽位 {slot.SlotId}",
                Content:$"seq={slot.Seq} slot={slot.SlotId} session={slot.SessionId}");
        }
        if (binding.ReferenceResolver?.Invoke(reference) is not { } resolved) return missing;
        var ctx=resolved.Context with {
            ModelMaxSensitivity=resolved.Context.ModelMaxSensitivity<limit ? resolved.Context.ModelMaxSensitivity : limit,
            CallerSession=s.Id,CallerProject=s.Workspace,CallerIncognito=s.Incognito,SessionWatermark=s.WatermarkLevel
        };
        return ReferencePolicy.ToResponse(reference,ctx,resolved.Target,input.Full);
    }

    // R-52, R-55. The project's folder, or none: then it works in a new empty one that is deleted afterwards.
    // Re-verifies directory identity on disk every time so a swapped/moved/symlinked folder is caught as FOLDER.
    // Never silently falls back to a cleaned worktree's parent directory without explicit owner confirmation.
    private string? LocalFolder(Conversation s)
    {
        if (s.Workspace.Length==0) return null;
        if (TryResolveManagedWorktree(s,out var wtRoot,out _)) return wtRoot;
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
        var orphan=s.Busy;
        log.Recover(s);
        documents.Reconcile(log,s);
        // CR-26 (#234). The interruption is recorded here, not by the driver that was cut off.
        if (orphan) NotifyTaskBoardPhase(s.Id,JobState.Interrupted,"interrupted",s.Seq);
        return new SeqView(s.Seq);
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
            return JsonSerializer.SerializeToElement(result,UsageJsonContext.GetResponseTypeInfo(result.GetType()));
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
            externalAgUi.Close();
            foreach (var job in active.Values) Cancel(job,"DISABLED");
            CancelAllColdReviews();
            foreach (var run in consolidations.Values.ToArray()) run.Revoke();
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
            try { await StopAllPreservedCommandsOnDisposeAsync().ConfigureAwait(false); } catch { }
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
                    taskBoard?.Dispose();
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
