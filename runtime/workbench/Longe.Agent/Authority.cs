using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

public sealed partial class AgentDesk
{
    private enum EditorState { Unavailable, Absent, Disabled, Enabled }
    private sealed record Editor(string Owner,string Version,EditorState State,string Revision,long Generation=0)
    {
        internal bool TryTransition(string action,out EditorState next)
        {
            var result=(State,action) switch
            {
                (EditorState.Absent,"install")=>(true,EditorState.Disabled),
                (EditorState.Disabled,"enable")=>(true,EditorState.Enabled),
                (EditorState.Enabled,"disable")=>(true,EditorState.Disabled),
                (EditorState.Disabled or EditorState.Enabled,"remove")=>(true,EditorState.Absent),
                _=>(false,State)
            };
            next=result.Item2;
            return result.Item1;
        }
    }
    private string EditorFile=>Path.Combine(log.DirectoryPath,"editor.json");
    private Editor ReadEditor()
    {
        if (!binding.Services.Contains("documents@1") || string.IsNullOrEmpty(binding.EditorVersion))
            return new(binding.Identity,"",EditorState.Unavailable,"");
        if (LocalPathProbe.InspectKind(EditorFile)==null)
            return new(binding.Identity,binding.EditorVersion,EditorState.Absent,"");
        try
        {
            var descriptor=JsonSerializer.Deserialize<Editor>(Wire.Read(EditorFile,4096),Wire.Json);
            // D-59. The bundled workbench keeps one store across development signatures. A choice made
            // under an earlier signature is not carried: the editor starts absent and can be chosen again.
            if (descriptor!=null && descriptor.Owner!=binding.Identity && binding.Owners?.Contains(descriptor.Owner)==true)
                return new(binding.Identity,binding.EditorVersion,EditorState.Absent,"");
            if (descriptor?.Owner==binding.Identity && descriptor.Version==binding.EditorVersion &&
                descriptor.State is EditorState.Absent or EditorState.Disabled or EditorState.Enabled && Wire.ValidId(descriptor.Revision))
                return descriptor.State==EditorState.Enabled && descriptor.Generation!=binding.Generation ?
                    descriptor with {State=EditorState.Disabled} : descriptor;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new(binding.Identity,binding.EditorVersion,EditorState.Unavailable,"");
    }

    private object ConfigureEditor(EditorInput input)
    {
        var current=ReadEditor();
        if (input.Action=="inspect") return current;
        if (current.Revision!=input.Revision) throw new DeskError("STALE");
        if (!current.TryTransition(input.Action,out var state))
            throw new DeskError("DENIED");
        log.Own();
        var next=current with {Revision=Wire.Id(),State=state,Generation=binding.Generation};
        Wire.Write(EditorFile,JsonSerializer.SerializeToUtf8Bytes(next,Wire.Json));
        if (state!=EditorState.Enabled)
        {
            foreach (var view in access.Values)
                view.ClearTarget();
            foreach (var job in active.Values.Where(x=>x.Write)) Cancel(job,"EDITOR_REMOVED");
        }
        return next;
    }

    // R-8, T-32. Changing a provider's connection, removing it or changing its credential immediately revokes active
    // tasks and cached external grants for that route so future sends must reconfirm the destination.
    private object ConfigureProvider(JsonElement input)
    {
        if (providers==null) throw new DeskError("DENIED");
        var request=input.Input<ProviderAction>();
        var before=providers.Reach();
        var groupsBefore=request.Route is {Length:>0} r ? providers.GroupsUsing(r).ToHashSet() : [];
        var result=providers.Update(input);
        if (request.Route is {Length:>0} route &&
            (request.Action is "save" or "remove" or "key" or "clearKey" ||
                request.Action=="suspend" && request.Enabled!=true))
        {
            var reason=request.Action is "key" or "clearKey" ? "CREDENTIAL_CHANGED" : "REVOKED";
            var prefix=route+"/";
            foreach (var job in active.Values.Where(x=>(x.Model as RouteModel ?? (x.Model as GroupTask)?.Current)?.Route==route))
                Cancel(job,reason);
            foreach (var run in activeColdReviews.Values.Where(r=>r.ModelId.StartsWith(prefix,StringComparison.Ordinal)).ToArray())
                run.Cancel.Cancel();
            groupsBefore.UnionWith(providers.GroupsUsing(route));
            foreach (var view in access.Values.Where(x=>x.Grant.Model.StartsWith(prefix,StringComparison.Ordinal) ||
                groupsBefore.Contains(x.Grant.Model))) view.WithdrawExternal();
        }
        if (request.Action=="removeGroup" && request.Id is {Length:>0} removedGroup)
        {
            var gid=ModelGroup.Prefix+removedGroup;
            foreach (var job in active.Values.Where(x=>x.Model.Selection==gid)) Cancel(job,"REVOKED");
            foreach (var view in access.Values.Where(x=>x.Grant.Model==gid)) view.WithdrawExternal();
        }
        // D-35. Choosing a group confirmed the addresses it could reach then. A new one needs a new choice.
        foreach (var group in providers.Widened(before))
            foreach (var view in access.Values.Where(x=>x.Grant.Model==group)) view.WithdrawExternal();
        return result;
    }

    private object ConfigureConnection(JsonElement input)
    {
        if (settings==null) throw new DeskError("UNSUPPORTED");
        var action=input.Input<GoAction>().Action;
        if (action is "arm" or "check" or "settle")
        {
            // R-4. Do not replace another window's consent between requests or during approval.
            if (active.Values.Any(job=>job.Snapshot.External)) throw new DeskError("BUSY");
            return settings.Update(input);
        }
        foreach (var job in active.Values.Where(x=>x.Snapshot.External)) Cancel(job,"CREDENTIAL_CHANGED");
        foreach (var view in access.Values.Where(x=>x.Grant.External))
            view.WithdrawExternal();
        return settings.Update(input);
    }

    private void Idle(Conversation s)
    {
        // An independent review or a host check reads the last turn. It never holds up the next one.
        if (s.Busy || active.ContainsKey(s.Id)) throw new DeskError("BUSY");
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
    }

    // S-2, D-40. Explicit development exercise, maintained as user files outside the signed bundle.
    private (string Root,string[] Files,string Target) EnsurePracticeFolder(Conversation s)
    {
        log.Own();
        var root=Path.Combine(log.DirectoryPath,"practice",s.Id);
        if (LocalPathProbe.InspectKind(root)==null)
        {
            OwnerOnlyPath.EnsureDirectory(Path.Combine(root,"docs"));
            var decision=Wire.Id()[..16];
            Wire.Write(Path.Combine(root,"会议室规则.md"),
                Wire.Utf8.GetBytes("# 会议室规则\n\n上一场结束后，下一场可适当延迟开始。\n"),true);
            Wire.Write(Path.Combine(root,"生效决议.md"),Wire.Utf8.GetBytes(
                "# 生效决议 D-"+decision+"\n\n两场会议之间最少留空 10 分钟。\n"),true);
        }
        return (root,["会议室规则.md","生效决议.md"],"docs/turnaround.md");
    }

    private void SetupPracticeProject(Conversation s)
    {
        var (root,files,_)=EnsurePracticeFolder(s);
        var selected=ProjectSelection.Prepare(new(s.Id,root,files),s.Model,"",Now);
        var picks=selected.Materials.Select(m=>new SelectedParts(m.Source.Id,Enumerable.Range(0,m.Parts.Length).ToArray())).ToArray();
        var grant=selected.Accept(new GrantInput(s.Id,selected.Id,picks,false,false),s.Model,Now);
        var view=View(s);
        log.Append(s,new Note("grant","已载入练习项目",Workspace:grant.Workspace,Model:s.Model,
            Project:"会议室练习",Sources:grant.Materials.Select(m=>m.Source).ToArray(),Step:grant.Revision));
        view.ApplyGrant(grant,s.Seq,clearHandoffIfHadMaterials:false);
        RememberTutorialWorkspace(s.Workspace,selected.Root);
    }

    private Dictionary<string,(SourceStamp Stamp,string Text)>? CollectGraphInputs(AttachmentStamp[] files,string text,bool offline,bool harness=false)
    {
        bool Matches(string value)=>harness ? LiupeiHarness.HasBlock(value) : DependencyKernel.HasBlock(value);
        var map=new Dictionary<string,(SourceStamp Stamp,string Text)>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            if (f.Image) continue;
            var content=Wire.Utf8.GetString(Load(f));
            if (offline || Matches(content))
                map[f.Id]=(new SourceStamp(f.Id,f.Name,f.Digest,false,false),content);
        }
        if (Matches(text))
            map[DependencyKernel.InlineGraphId]=(new SourceStamp(DependencyKernel.InlineGraphId,
                harness ? "消息中的编排表" : "消息中的依赖表",
                Wire.Hash(Wire.Utf8.GetBytes(text)),false,false),text);
        return map.Count==0 ? null : map;
    }

    private object Practice(SessionInput input)
    {
        var s=log.Read(input.Session);
        Idle(s);
        if (!s.Tutorial || s.Workspace.Length!=0 || Adapter(s.Model).Profile.External) throw new DeskError("WORKSPACE");
        var (root,files,target)=EnsurePracticeFolder(s);
        return new {root,files,target};
    }

    private object Select(ProjectInput input)
    {
        var s=log.Read(input.Session);
        Idle(s);
        if (input.Target!=null && !binding.Services.Contains("documents@1")) throw new DeskError("DENIED");
        var view=View(s);
        view.SetSelection(null);
        view.SetSelection(ProjectSelection.Prepare(input,s.Model,s.Workspace,Now));
        return view.Selection!.Review();
    }

    private object Grant(GrantInput input)
    {
        var s=log.Read(input.Session);
        Idle(s);
        var view=View(s);
        var selected=view.Selection ?? throw new DeskError("STALE");
        if (input.Write && ReadEditor().State!=EditorState.Enabled) throw new DeskError("NO_EDITOR");
        var grant=selected.Accept(input,s.Model,Now);
        if (input.External && !Adapter(s.Model).Profile.External) throw new DeskError("DENIED");
        log.Append(s,new Note("grant","已选择材料",Workspace:grant.Workspace,Model:s.Model,
            Project:Path.GetFileName(selected.Root),Links:s.Tutorial ? null : ProjectLinks(selected),
            Sources:grant.Materials.Select(m=>m.Source).ToArray(),Step:grant.Revision));
        view.ApplyGrant(grant,s.Seq,clearHandoffIfHadMaterials:true);
        if (s.Tutorial) RememberTutorialWorkspace(s.Workspace,selected.Root);
        else Remember(s.Workspace,selected.Root);
        return new {s.Seq,grant.Revision};
    }

    private object Revoke(SessionInput input)
    {
        var s=log.Read(input.Session);
        var view=View(s);
        var forgotten=ForgetRoot(s.Workspace);
        CancelColdReview(s.Id);
        CancelHostVerify(s.Id);
        ClearUploadsForSession(s.Id);
        Forget(s.Id);
        view.ResetForRevoke(s.Workspace,s.Model);
        if (active.TryGetValue(s.Id,out var job)) Cancel(job,"REVOKED");
        log.Append(s,new Note("revoke","已撤回材料、外发和本次修改授权。"));
        view.CompleteRevoke(s.Seq);
        // Closed for this run, but the saved binding could not be removed. Say so instead of claiming success.
        if (!forgotten) throw new DeskError("STORAGE");
        return new {s.Seq};
    }

    private object PreviewRoute(SessionInput input)
    {
        var s=log.Read(input.Session);
        Idle(s);
        var preferred=providers?.Default;
        var editor=ReadEditor();
        var grant=View(s).Grant;
        var available=AllModels().Where(m=>s.Tutorial || m is not PracticeModel).ToArray();
        // D-66: a hidden or disabled current selection stays visible for this session only.
        var selected=Resolve(s.Model);
        if (selected!=null && (s.Tutorial || selected is not PracticeModel) &&
            available.All(m=>m.Profile.Id!=selected.Profile.Id)) available=[..available,selected];
        return new
        {
            s.Seq,s.Model,s.Effort,authorized=View(s).Grant.External,@default=preferred?.Id,defaultEffort=preferred?.ReasoningEffort,
            hasProviders=providers?.HasProviders ?? false,
            models=available.Select(DescribeRouteModel),
            snapshots=available.Select(m=>ResolveSnapshot(m,grant,false,editor)),
            // R-51. Read by the trusted page that asks the owner before a conversation changes hands.
            seats=adapters.Values.OfType<LocalAgent>().Where(a=>a.Running)
                .Select(a=>new {a.Profile.Id,a.Profile.Label,a.Profile.Destination,ready=a.Found}),
            history=ContextView.Candidates(s),
            kept=grant.External ? History(s,View(s)).Select(h=>h.Seq) : null,
            sources=grant.Materials.Select(m=>m.Source)
        };
    }

    private static object DescribeRouteModel(IModel model)
    {
        var p=model.Profile;
        if (model is GroupModel bundle)
            return new
            {
                p.Id,p.Label,p.Destination,p.External,p.Capacity,p.Reserve,p.SupportsTools,p.MaxInput,
                source="group",provider="group",providerLabel="智能路由",modelName=bundle.Group.Name,modelId=bundle.Group.Id,
                description=bundle.Group.Note,reasoningEfforts=bundle.Efforts,
                defaultReasoningEffort=bundle.Group.Effort,disabled=bundle.Active.Count>0 && bundle.Active.All(s=>s.Disabled),
                key=bundle.Active.Any(s=>s.KeyState!="missing") ? "saved" : "missing",
                sources=bundle.Sources.Select(s=>new {name=s.Descriptor.Name,s.ProviderLabel,s.Profile.Destination})
            };
        if (model is RouteModel rm)
            return new
            {
                p.Id,p.Label,p.Destination,p.External,p.Capacity,p.Reserve,p.SupportsTools,p.MaxInput,
                source="provider",provider=rm.Route,providerLabel=rm.ProviderLabel,modelName=rm.Descriptor.Name,
                modelId=rm.ModelId,description=rm.Descriptor.Description,
                reasoningEfforts=rm.Descriptor.ReasoningEfforts,defaultReasoningEffort=rm.Descriptor.DefaultReasoningEffort,
                key=rm.KeyState,disabled=rm.Disabled,suspended=rm.Suspended,hidden=!rm.Visible
            };
        var source=model is PracticeModel ? "practice" : model is LocalAgent ? "local-agent" : "opencode-go";
        var group=model is PracticeModel ? "本机练习" : model is LocalAgent ? "本机 Agent" : "OpenCode Go（计量验收）";
        return new
        {
            p.Id,p.Label,p.Destination,p.External,p.Capacity,p.Reserve,p.SupportsTools,p.MaxInput,
            source,provider=source,providerLabel=group,modelName=p.Label,modelId=p.Id,
            description=(string?)null,reasoningEfforts=Array.Empty<string>(),
            defaultReasoningEffort=(string?)null,key=(string?)null
        };
    }

    // R-51. The owner named this one on the desk, where its destination was shown. The page then opens the
    // conversation; without this it cannot hand anything to a local agent by itself.
    private object Nod(NodInput input)
    {
        nod=Local(input.Agent)?.Kind.Id ?? throw new DeskError("BAD_INPUT");
        return new {agent=nod};
    }

    private object Route(RouteInput input)
    {
        var s=log.Read(input.Session);
        Fresh(s,input.Expected);
        Idle(s);
        var view=View(s);
        var previousModel=s.Model;
        // Null keeps the older meaning: whatever is saved as the default for this model.
        var effort=input.SetReasoningEffort ? input.ReasoningEffort ?? "" : null;
        var model=adapters.GetValueOrDefault(input.Model) ?? providers?.Find(input.Model,effort,forNew:input.Model!=s.Model) ??
            throw new DeskError("MODEL");
        if (!s.Tutorial && model is PracticeModel || s.Tutorial && model is LocalAgent) throw new DeskError("NO_ROUTE");
        // D-66: hidden models may be named explicitly; disabled ones only remain on their existing session.
        if (input.Model!=s.Model && providers!=null && model is not LocalAgent && !providers.IsOffered(model)) throw new DeskError("NO_ROUTE");
        if (model.Profile.External!=input.External) throw new DeskError("NO_ROUTE");
        if (model is RouteModel checkedRoute && input.SetReasoningEffort && input.ReasoningEffort!=null &&
            !checkedRoute.SupportsEffort(input.ReasoningEffort)) throw new DeskError("UNSUPPORTED");
        if (model is GroupModel && input.ReasoningEffort!=null && !ModelGroup.Efforts.Contains(input.ReasoningEffort))
            throw new DeskError("UNSUPPORTED");
        if (model is not (RouteModel or GroupModel) && input.SetReasoningEffort && input.ReasoningEffort!=null)
            throw new DeskError("UNSUPPORTED");
        model.Check(s.Id,null);
        if (input.SetReasoningEffort && input.Model==s.Model && view.Grant.External && model.Profile.External)
        {
            // Only the level changes: same destination, so the files and history already confirmed stay.
            log.Append(s,new Note("route","已调整推理强度",Model:input.Model,References:view.Handoff,Effort:effort));
            if (model is RouteModel or GroupModel) providers?.Remember(input.Model,input.ReasoningEffort);
            return new {s.Seq,view.Grant.Revision};
        }
        var grant=AccessGrant.Empty(s.Workspace,input.Model) with {External=input.External};
        var references=input.All ? ContextView.Candidates(s).Select(x=>x.Seq).ToArray() : input.References;
        var rows=input.All ? ContextView.Authorized(s,s.Seq,references) : ContextView.Select(s,input.References);
        var editor=ReadEditor();
        var snapshot=ResolveSnapshot(model,grant,false,editor);
        ValidateModel(model,snapshot,grant,false,s.Id);
        // A group is measured on its roomiest currently available source; the one a task starts on is checked again then.
        var trialModel=model is GroupModel bundle ?
            bundle.Active.Where(x=>providers?.BlockOf(x)==null).MaxBy(x=>x.Profile.Capacity) ??
            bundle.Active.MaxBy(x=>x.Profile.Capacity) ?? model : model;
        var trialSnapshot=ReferenceEquals(trialModel,model) ? snapshot : ResolveSnapshot(trialModel,grant,false,editor);
        var trial=new Job(s,Wire.Id(),grant,trialModel,trialSnapshot,s.Draft,false,"");
        SetHistory(trial,rows);
        if (!Fits(trial,trial.NextTurn()))
        {
            // Carrying everything may need the same local summary that sending would make (S-11).
            if (!input.All) throw new DeskError("CAPACITY");
            try { SetHistory(trial,[new(s.Seq+1,"summary",ContextView.Compact(s,rows).Text),..rows[^2..]]); }
            catch (DeskError) { throw new DeskError("CAPACITY"); }
            if (!Fits(trial,trial.NextTurn())) throw new DeskError("CAPACITY");
        }
        log.Append(s,new Note("route","已选用「"+model.Profile.Label+"」",Model:input.Model,References:references,Effort:effort,
            Generation:binding.Generation,Capability:snapshot.ToStamp()));
        // DSH selectModel: a confirmed provider model becomes the default offered to the next session.
        if (model is RouteModel or GroupModel)
        {
            if (input.SetReasoningEffort) providers?.Remember(input.Model,input.ReasoningEffort);
            else providers?.Remember(input.Model);
        }
        view.ApplyRoute(grant,s.Seq,references);
        if (model is GroupModel && input.Model!=previousModel) freshGroups.Add(s.Id);
        else if (input.Model!=previousModel) freshGroups.Remove(s.Id);
        return new {s.Seq,grant.Revision,snapshot=snapshot.ToStamp()};
    }

    private void Check(Job job,bool files=true)
    {
        var s=job.Session;
        if (closed || job.Cancel.IsCancellationRequested || s.Task!=job.Id || !s.Busy || s.ReadOnly ||
            !active.TryGetValue(s.Id,out var current) || !ReferenceEquals(current,job))
            throw new OperationCanceledException();
        if (s.Model!=job.Selection || View(s).Grant.Revision!=job.Grant.Revision)
            throw new DeskError("REVOKED");
        if (job.Model is LocalAgent local && !local.Running)
            throw new DeskError("AGENT_AWAY");
        if (job.Write && (ReadEditor() is not {State:EditorState.Enabled} editor || editor.Revision!=job.Editor))
            throw new DeskError("NO_EDITOR");
        if (files) job.Grant.Check();
    }

    private object Publication(SessionInput input)
    {
        var s=log.Read(input.Session);
        var grant=View(s).Grant;
        if (s.Document is not {State:OperationState.Published} fact || grant.Target is not { } target ||
            target.Key!=fact.TargetKey || !documents.Proven(fact)) throw new DeskError("DENIED");
        var current=ProjectFile.Read(target.Root,target.Name);
        if (current.Digest!=fact.After || current.Key!=fact.TargetKey) throw new DeskError("CHANGED");
        return new {fact,text=Wire.Utf8.GetString(current.Bytes).TrimStart('\ufeff')};
    }

    // S-41, S-31. The change is for the owner to read. The decision stays bound to the exact content (R-6, R-22).
    private static object? UsageHint(Conversation s)
    {
        long inputTokens=0,outputTokens=0;
        var count=0;
        foreach (var e in s.OwnEvents)
        {
            if (e.Item.Kind=="settled" && e.Item.Usage is { } u)
            {
                count++;
                inputTokens+=u.Input;
                outputTokens+=u.Output;
            }
        }
        return count==0 ? null : new {count,input=inputTokens,output=outputTokens};
    }

    private object Review(StopInput input)
    {
        var job=Waiting(input.Session,input.Task);
        var wait=job.Pending!;
        if (wait.Questions!=null) throw new DeskError("STALE");
        var usageHint=UsageHint(job.Session);
        // R-41 §1. The covenant card: accept or return with advice. Accepting grants no write.
        if (wait.Card is { } card)
            return new {wait.Kind,decision=wait.Id,wait.Text,wait.Until,model=job.Snapshot.Label,card,
                sources=job.Grant.Materials.Select(m=>m.Source),provenance=wait.Provenance,
                workspace=job.Session.Workspace,project=job.Session.Project,usageHint};
        if (wait.Action is { } act)
            return new {wait.Kind,decision=wait.Id,wait.Text,wait.Until,model=job.Snapshot.Label,
                sources=Array.Empty<SourceStamp>(),act.Tool,target=act.Path,act.Create,act.Before,act.After,act.Command,act.Seconds,
                change=act.Before==null ? null : LineDiff.Compare(act.Before,act.After!),
                folder=job.Project!.Root,access=job.Session.Mode,provenance=wait.Provenance,
                workspace=job.Session.Workspace,project=job.Session.Project,usageHint};
        if (wait.ProjectPlan is { } planDraft)
        {
            var crit=planDraft.EffectiveCriteria();
            var (total,cmdCount,coldCount,manualCount)=ProjectPlan.CriteriaCounts(crit);
            var criteriaCounts=new {total,command=cmdCount,coldReview=coldCount,manual=manualCount};
            if (wait.Kind==ProjectPlan.AmendDecisionKind && wait.PreviousPlan is { } prevPlan)
            {
                return new {wait.Kind,decision=wait.Id,wait.Text,wait.Until,model=job.Snapshot.Label,
                    planSeq=wait.PlanSeq,supersedesPlanSeq=prevPlan.PlanSeq,reason=planDraft.AmendReason,
                    digest=wait.ProjectPlanDigest,expectedSeq=job.Session.Seq,
                    permissionRevision=job.Grant.Revision,generation=binding.Generation,
                    access=job.Session.Mode,draft=planDraft,previousPlan=prevPlan,
                    diff=ProjectPlan.ComputeDiff(prevPlan,planDraft),criteriaCounts,provenance=wait.Provenance,
                    workspace=job.Session.Workspace,project=job.Session.Project,usageHint};
            }
            return new {wait.Kind,decision=wait.Id,wait.Text,wait.Until,model=job.Snapshot.Label,
                planSeq=wait.PlanSeq,digest=wait.ProjectPlanDigest,expectedSeq=job.Session.Seq,
                permissionRevision=job.Grant.Revision,generation=binding.Generation,
                access=job.Session.Mode,draft=planDraft,criteriaCounts,
                instructions=BuildInstructionHealth(job.Session,job,job.Model),
                provenance=wait.Provenance,
                workspace=job.Session.Workspace,project=job.Session.Project,usageHint};
        }
        var p=wait.Proposal;
        return new {wait.Kind,decision=wait.Id,wait.Text,wait.Until,
            model=job.Snapshot.Label, sources=job.Grant.Materials.Select(m=>m.Source),
            target=job.Grant.Target!.Name,create=p!=null && !p.File.Exists,original=p?.Bytes.Original,
            proposed=p?.Bytes.Proposed,bytes=p?.Bytes.Data.Length,fact=p?.Fact,
            change=p is {File.Exists:true} ? LineDiff.Compare(p.Bytes.Original,p.Bytes.Proposed) : null,
            provenance=wait.Provenance,
            workspace=job.Session.Workspace,project=job.Session.Project,usageHint};
    }

    // R-27. The signed page may carry an answer, because it only continues the conversation.
    // It can neither accept a plan nor approve a document: those kinds are refused here.
    private object Answer(AnswerInput input)
    {
        var job=Waiting(input.Session,input.Task);
        var wait=job.Pending!;
        if (input.Decision!=wait.Id || wait.Questions is not { } questions) throw new DeskError("STALE");
        if (Now>=wait.Until) throw new DeskError("EXPIRED");
        // An incomplete answer leaves the question open.
        var text=Dialogue.Summary(questions,input.Answers);
        try
        {
            Check(job);
            Move(job,JobSignal.Resume,"answered",text);
            wait.Answer.TrySetResult(new(Course.Answered,text,input.Answers));
            return new {job.Session.Seq,job.Session.Phase};
        }
        catch
        {
            wait.Answer.TrySetException(new DeskError("DECISION_FAILED"));
            throw;
        }
        finally { job.Pending=null; }
    }

    private Job Waiting(string session,string task)
    {
        if (!active.TryGetValue(session,out var job) || job.Id!=task || job.Pending==null ||
            job.Session.Phase!=JobState.Waiting) throw new DeskError("STALE");
        return job;
    }

    private object Decide(ReviewInput input)
    {
        var existing=log.Read(input.Session);
        // #62. Idempotent replay of the exact same durable decision returns the original receipt
        // with zero re-consumption; an opposite decision conflicts (STALE).
        if (existing.Grants.TryGetValue(input.Decision,out var prior) && prior.TaskId==input.Task && prior.State!=GrantState.Pending)
        {
            if (input.ExpectedKind!=null && input.ExpectedKind!=prior.Kind) throw new DeskError("DENIED");
            // S-41, D-45. Each project action change requires its own decision; stale or already-resolved
            // action grants are never idempotently replayed.
            if (prior.Kind=="action" || input.Revise!=null) throw new DeskError("STALE");
            if (prior.Kind==ProjectPlan.DecisionKind && input.Approve && input.Mode!=null &&
                existing.ActiveProjectPlan is { } activePlan && activePlan.DecisionId==input.Decision &&
                activePlan.TargetMode!=input.Mode.Value)
                throw new DeskError("STALE");
            var outcome=HarnessDecisions.StepGrant(prior.State,
                input.Approve ? GrantAction.Approve : GrantAction.Reject,true);
            if (outcome.Kind==GrantOutcomeKind.Replayed)
            {
                var doc=prior.OperationId==null ? existing.Document :
                    existing.OwnEvents.LastOrDefault(e=>e.Item.Document?.Id==prior.OperationId)?.Item.Document;
                string? execReq=prior.Kind==ProjectPlan.DecisionKind && input.Approve ? ProjectPlan.ExecutionRequestId(input.Decision) : null;
                string? execTask=execReq==null ? null : existing.Requests.GetValueOrDefault(execReq)?.Task;
                return new {existing.Seq,existing.Phase,document=doc,replayed=true,provenance=prior.Provenance,
                    executionRequestId=execReq,executionTaskId=execTask};
            }
            throw new DeskError("STALE");
        }
        var job=Waiting(input.Session,input.Task);
        var wait=job.Pending!;
        var s=job.Session;
        if (input.Decision!=wait.Id || wait.Questions!=null) throw new DeskError("STALE");
        // R-22, R-27 (#156). Four decision kinds (action / plan / document / projectPlan) are mutually incompatible.
        if (input.ExpectedKind!=null && input.ExpectedKind!=wait.Kind) throw new DeskError("DENIED");
        // Only a plan, projectPlan or a covenant card can be revised, and a revision is not an acceptance.
        if (input.Revise!=null && (wait.Proposal!=null || wait.Action!=null || input.Approve)) throw new DeskError("BAD_INPUT");
        // R-41 §1. A covenant card is either accepted or returned with advice; there is no bare refusal.
        if (wait.Card!=null && !input.Approve && input.Revise==null) throw new DeskError("BAD_INPUT");
        // D-45, D-89. Quick mode-switch + approve for project tool action, explicit target mode (ask / acceptEdits)
        // for projectPlan, OR non-widening approval for projectPlanAmend.
        if (wait.Kind==ProjectPlan.AmendDecisionKind && wait.ProjectPlan!=null)
        {
            if (input.Mode!=null) throw new DeskError("BAD_INPUT");
            if (input.Approve)
            {
                if (input.Revise!=null || !projectTools) throw new DeskError("BAD_INPUT");
                if (input.PlanDigest!=wait.ProjectPlanDigest || input.ExpectedSeq!=s.Seq ||
                    input.PermissionRevision!=job.Grant.Revision || input.Generation!=binding.Generation ||
                    job.Project==null || job.ActivePlan==null)
                    throw new DeskError("STALE");
                if (Now>=wait.Until) throw new DeskError("EXPIRED");
            }
            else if ((input.PlanDigest!=null && input.PlanDigest!=wait.ProjectPlanDigest) ||
                (input.ExpectedSeq!=null && input.ExpectedSeq!=s.Seq) ||
                (input.PermissionRevision!=null && input.PermissionRevision!=job.Grant.Revision) ||
                (input.Generation!=null && input.Generation!=binding.Generation))
            {
                throw new DeskError("STALE");
            }
        }
        else if (wait.ProjectPlan!=null)
        {
            if (input.Approve)
            {
                if (input.Revise!=null || input.Mode is not (AccessMode.Ask or AccessMode.AcceptEdits) || !projectTools)
                    throw new DeskError("BAD_INPUT");
                // Atomic freshness validation BEFORE touching job.Pending: any mismatch leaves pending untouched (zero side effects).
                if (input.PlanDigest!=wait.ProjectPlanDigest || input.ExpectedSeq!=s.Seq ||
                    input.PermissionRevision!=job.Grant.Revision || input.Generation!=binding.Generation ||
                    job.Project==null || job.Project.Mode!=AccessMode.Plan || s.Mode!=AccessMode.Plan)
                    throw new DeskError("STALE");
                if (Now>=wait.Until) throw new DeskError("EXPIRED");
                binding.Space.RequireRequest();
            }
            else
            {
                if (input.Mode!=null) throw new DeskError("BAD_INPUT");
                if ((input.PlanDigest!=null && input.PlanDigest!=wait.ProjectPlanDigest) ||
                    (input.ExpectedSeq!=null && input.ExpectedSeq!=s.Seq) ||
                    (input.PermissionRevision!=null && input.PermissionRevision!=job.Grant.Revision) ||
                    (input.Generation!=null && input.Generation!=binding.Generation))
                    throw new DeskError("STALE");
            }
        }
        else if (input.Mode!=null && (wait.Action==null || !input.Approve || input.Revise!=null ||
            !projectTools || !Enum.IsDefined(input.Mode.Value) ||
            !ProjectTools.AllowsWithoutAsking(input.Mode.Value,wait.Action.Tool) ||
            job.Project==null || !job.Project.AllowsAction(input.Mode.Value,wait.Action)))
            throw new DeskError("BAD_INPUT");
        // Host R-27. Refusing a change stays possible. The decision keeps waiting for its approval.
        if (input.Approve || input.Revise!=null) binding.Space.RequireChange();
        var advice=input.Revise==null ? null : Wire.Plain(input.Revise,4000).Trim();

        // T-98, R-2, R-22, R-27 (#156). Preflight the automatic execution turn BEFORE mutating the journal
        // or clearing job.Pending, so any admission failure leaves zero side effects.
        Job? execJob=null;
        IModel? execModel=null;
        Condensed? execSummary=null;
        ProjectPlanRecord? acceptedPlanRecord=null;
        string? execReqId=null;
        string? execFingerprint=null;
        string? execText=null;
        if (wait.Kind==ProjectPlan.DecisionKind && wait.ProjectPlan is { } planDraft && input.Approve)
        {
            Check(job);
            var nextMode=input.Mode!.Value;
            execReqId=ProjectPlan.ExecutionRequestId(wait.Id);
            if (s.Requests.ContainsKey(execReqId)) throw new DeskError("CONFLICT");
            var view=View(s);
            execModel=Resolve(s) ?? throw new DeskError("MODEL");
            var editor=ReadEditor();
            job.Grant.Check();
            var execProject=ProjectFor(s,execModel,job.Grant,excluded:false,probesOnly:false,modeOverride:nextMode)
                ?? throw new DeskError("FOLDER");
            var execSnapshot=ResolveSnapshot(execModel,job.Grant,write:false,editor,project:execProject,executor:"longe",hasActivePlan:true);
            ValidateModel(execModel,execSnapshot,job.Grant,write:false,s.Id);
            acceptedPlanRecord=new ProjectPlanRecord(wait.Id,wait.ProjectPlanDigest!,wait.PlanSeq,
                planDraft.Goal,planDraft.Criteria,planDraft.OutOfScope,planDraft.PlannedFiles,
                planDraft.VerifyCommands,nextMode,execReqId,
                planDraft.EffectiveCriteria(),planDraft.OutOfScopePaths);
            execText=ProjectPlan.ExecutionText(wait.PlanSeq,planDraft.Goal);
            // D-83, D-89 (#179). Lock fresh dual-chain pinned instructions for the derived execution job!
            var execUserDir=!s.Tutorial && execModel.Profile.Dialogue ? ReadUserInstructionsDir() : null;
            var preMaxIn=execSnapshot.Capacity>0
                ? Math.Min(execSnapshot.MaxInput,Math.Max(0,execSnapshot.Capacity-execSnapshot.Reserve))
                : execSnapshot.MaxInput;
            var execPinned=!s.Tutorial && execModel.Profile.Dialogue
                ? PinnedInstructions.Discover(execProject.Root,execUserDir,preMaxIn)
                : null;
            if (execModel is GroupModel group)
            {
                var dialogue=group.Profile.Dialogue && execSnapshot.Capabilities.ToolCalling.Availability!=CapabilityAvailability.Unavailable;
                var activeProject=dialogue ? execProject : null;
                var instructionBytes=Wire.Utf8.GetByteCount(Contracts.Instruction(Stage.Answer,job.Grant,null,null,dialogue,activeProject,null,"longe",acceptedPlanRecord))+
                    (execPinned is { PinnedBlock.Length:>0 } ? Wire.Utf8.GetByteCount(execPinned.PinnedBlock)+2 : 0);
                var toolsBytes=Contracts.Tools(Stage.Answer,job.Grant,null,dialogue,activeProject,false,"longe",hasActivePlan:true)
                    .Sum(name=>Wire.Utf8.GetByteCount(Wire.Text(GoModel.Tool(name))));
                execModel=providers!.Start(group,s.OwnEvents.LastOrDefault(e=>e.Item.Kind=="modelIntent")?.Item.Model,
                    instructionBytes+toolsBytes+Wire.Utf8.GetByteCount(Wire.Text(ContextView.Lines(History(s,view))))+
                    Wire.Utf8.GetByteCount(execText),s.Effort);
                execSnapshot=ResolveSnapshot(execModel,job.Grant,write:false,editor,project:execProject,executor:"longe",hasActivePlan:true);
                ValidateModel(execModel,execSnapshot,job.Grant,write:false,s.Id);
                var resolvedMaxIn=execSnapshot.Capacity>0
                    ? Math.Min(execSnapshot.MaxInput,Math.Max(0,execSnapshot.Capacity-execSnapshot.Reserve))
                    : execSnapshot.MaxInput;
                execPinned=!s.Tutorial && execModel.Profile.Dialogue
                    ? PinnedInstructions.Discover(execProject.Root,execUserDir,resolvedMaxIn)
                    : null;
            }
            execFingerprint=Wire.Digest(new {s.Id,execReqId,decision=wait.Id,digest=wait.ProjectPlanDigest,nextMode,s.Model});
            execJob=new Job(s,Wire.Id(),job.Grant,execModel,execSnapshot,execText,write:false,editor.Revision,
                project:execProject,executor:"longe",pinnedInstructions:execPinned,activePlan:acceptedPlanRecord);
            execSummary=Prepare(execJob,view,ignoreBusy:true);
            execModel.Preflight(execJob.NextTurn());
        }

        var seqBefore=s.Seq;
        var committed=false;
        try
        {
            Check(job,false);
            var expectedToolId=wait.Proposal!=null ? Contracts.Propose : wait.Action?.Tool ??
                (wait.Card!=null ? Contracts.Covenant :
                 wait.Kind==ProjectPlan.AmendDecisionKind ? ProjectPlan.AmendTool :
                 wait.ProjectPlan!=null ? ProjectPlan.Tool : "plan_approval");
            var expectedToolVersion=wait.Proposal!=null ? binding.EditorVersion : job.Snapshot.RuntimeVersion;
            var expectedSchemaDigest=wait.Proposal!=null ? Contracts.ToolSchemaDigest(Contracts.Propose) :
                wait.Action!=null ? Contracts.ToolSchemaDigest(wait.Action.Tool) :
                wait.Kind==ProjectPlan.AmendDecisionKind ? Contracts.ToolSchemaDigest(ProjectPlan.AmendTool) :
                wait.ProjectPlan!=null ? Contracts.ToolSchemaDigest(ProjectPlan.Tool) : job.Snapshot.ToolCatalogDigest;
            var provenance=wait.Provenance ?? throw new DeskError("STALE");
            ApprovalVerifier.VerifyForExecution(binding,s,job.Grant,job.Snapshot,provenance,
                expectedToolId,expectedToolVersion,expectedSchemaDigest,wait.Proposal,wait.Until,
                Now,wait.State,input.Approve);
            if (advice!=null)
            {
                Check(job);
                if (wait.Kind==ProjectPlan.DecisionKind) CancelColdReview(s.Id);
                var revNext=HarnessDecisions.StepGrant(wait.State,GrantAction.Revoke,true);
                if (revNext.Kind!=GrantOutcomeKind.Next) throw new DeskError("STALE");
                var kind=wait.Card!=null ? "covenantReturned" :
                    wait.Kind==ProjectPlan.AmendDecisionKind ? "reviseProjectPlanAmend" :
                    wait.ProjectPlan!=null ? "reviseProjectPlan" : "revisePlan";
                Move(job,JobSignal.Resume,kind,advice,provenance:provenance);
                wait.CommitGrantState(revNext.State!.Value);
                committed=true;
                wait.Answer.TrySetResult(new(Course.Revise,advice));
            }
            else if (wait.Kind==ProjectPlan.AmendDecisionKind && wait.ProjectPlan is { } amendDraft && wait.PreviousPlan is { } prevPlan)
            {
                if (!input.Approve)
                {
                    if (!wait.TryComputeReject(out var rejectedState)) throw new DeskError("STALE");
                    Move(job,JobSignal.Resume,"projectPlanAmendDeclined",
                        $"未采纳计划修订，原计划（#{prevPlan.PlanSeq}）保持不变。",provenance:provenance);
                    wait.CommitGrantState(rejectedState);
                    committed=true;
                    wait.Answer.TrySetResult(new(Course.Denied));
                }
                else
                {
                    Check(job);
                    if (!wait.TryComputeApproveAndConsume(out var consumedState)) throw new DeskError("STALE");
                    var amendedRecord=new ProjectPlanRecord(wait.Id,wait.ProjectPlanDigest!,wait.PlanSeq,
                        amendDraft.Goal,amendDraft.Criteria,amendDraft.OutOfScope,amendDraft.PlannedFiles,
                        amendDraft.VerifyCommands,job.Project!.Mode,prevPlan.ExecutionRequestId,
                        amendDraft.EffectiveCriteria(),amendDraft.OutOfScopePaths,
                        SupersedesPlanSeq:prevPlan.PlanSeq,AmendReason:amendDraft.AmendReason);
                    Move(job,JobSignal.Resume,"projectPlanAmended",
                        $"已批准计划修订（#{wait.PlanSeq}，修订自 #{prevPlan.PlanSeq}；理由：{amendDraft.AmendReason}）。",
                        provenance:provenance with { Consumed=true },projectPlan:amendedRecord);
                    job.ActivePlan=amendedRecord;
                    wait.CommitGrantState(consumedState);
                    committed=true;
                    wait.Answer.TrySetResult(new(Course.Approved));
                }
            }
            else if (wait.ProjectPlan!=null)
            {
                CancelColdReview(s.Id);
                if (!input.Approve)
                {
                    if (!wait.TryComputeReject(out var rejectedState)) throw new DeskError("STALE");
                    Move(job,JobSignal.Decline,"declined","未采纳计划契约。",provenance:provenance);
                    wait.CommitGrantState(rejectedState);
                    committed=true;
                    wait.Answer.TrySetResult(new(Course.End));
                }
                else
                {
                    Check(job);
                    var nextMode=input.Mode!.Value;
                    var (nextCode,nextLabel)=ProjectTools.AccessMeta(nextMode);
                    if (!wait.TryComputeApproveAndConsume(out var consumedState)) throw new DeskError("STALE");
                    var consumedProvenance=provenance with { Consumed=true };
                    Move(job,JobSignal.Resume,"projectPlanAccepted",
                        $"已接受计划契约（#{wait.PlanSeq}），切换至{nextLabel}并开始执行。",
                        provenance:consumedProvenance,projectPlan:acceptedPlanRecord);
                    wait.CommitGrantState(consumedState);
                    committed=true;
                    Move(job,JobSignal.Finish,"answer","已确认计划契约，开始按计划执行。");
                    log.Append(s,new Note("access","访问权限改为"+nextLabel,Code:nextCode));
                    (execModel as GroupTask)?.Commit();
                    if (execSummary!=null) Summarize(s,execSummary);
                    log.Append(s,new Note("accepted",execText!,execJob!.Id,JobState.Accepted,execReqId,execFingerprint,
                        Model:s.Model,Sources:job.Grant.Materials.Select(m=>m.Source).ToArray(),
                        Generation:binding.Generation,Capability:execJob.Snapshot.ToStamp(),
                        ProjectPlan:acceptedPlanRecord));
                    if (execJob.PinnedInstructions!=null) lockedInstructions[s.Id]=execJob.PinnedInstructions;
                    else lockedInstructions.Remove(s.Id);
                    freshGroups.Remove(s.Id);
                    active[s.Id]=execJob;
                    wait.Answer.TrySetResult(new(Course.End));
                    var worker=Task.Run(()=>DriveAsync(execJob));
                    workers.Add(worker);
                    _=worker.ContinueWith(t=>{ lock (sync) workers.Remove(t); },CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
                    return new {s.Seq,s.Phase,s.Document,replayed=false,
                        provenance=s.Grants.GetValueOrDefault(wait.Id)?.Provenance,
                        executionRequestId=execReqId,executionTaskId=execJob.Id,mode=nextCode};
                }
            }
            else if (wait.Card!=null)
            {
                Check(job);
                if (!wait.TryComputeApproveAndConsume(out var consumedState)) throw new DeskError("STALE");
                Move(job,JobSignal.Resume,"covenantAccepted","已接受约定卡。这不批准任何写入。",
                    provenance:provenance with { Consumed=true });
                wait.CommitGrantState(consumedState);
                committed=true;
                wait.Answer.TrySetResult(new(Course.Accepted));
            }
            else if (wait.Action!=null)
            {
                // R-22, D-45. A refusal is an answer to the agent, so the task goes on either way.
                if (input.Approve)
                {
                    Check(job);
                    if (job.Project==null || (job.Project.Mode==AccessMode.Plan && input.Mode==null))
                        throw new DeskError("STALE");
                    if (!wait.TryComputeApproveAndConsume(out var consumedState)) throw new DeskError("STALE");
                    if (input.Mode is { } nextMode && nextMode!=s.Mode)
                    {
                        var (code,label)=ProjectTools.AccessMeta(nextMode);
                        log.Append(s,new Note("access","访问权限改为"+label,Code:code));
                        job.Project.SetMode(nextMode);
                    }
                    Move(job,JobSignal.Resume,"actionApproved","已批准："+wait.Text,
                        provenance:provenance with { Consumed=true });
                    wait.CommitGrantState(consumedState);
                    committed=true;
                    wait.Answer.TrySetResult(new(Course.Approved));
                }
                else
                {
                    if (!wait.TryComputeReject(out var rejectedState)) throw new DeskError("STALE");
                    Move(job,JobSignal.Resume,"actionDenied","已拒绝："+wait.Text,provenance:provenance);
                    wait.CommitGrantState(rejectedState);
                    committed=true;
                    wait.Answer.TrySetResult(new(Course.Denied));
                }
            }
            else if (!input.Approve)
            {
                if (!wait.TryComputeReject(out var rejectedState)) throw new DeskError("STALE");
                var rejected=wait.Proposal==null ? null :
                    DocumentService.Change(wait.Proposal.Fact,OperationCommand.Reject);
                Move(job,JobSignal.Decline,"declined",wait.Proposal==null ? "未采纳计划。" : "已拒绝修改，文件未变。",
                    document:rejected,provenance:provenance);
                wait.CommitGrantState(rejectedState);
                committed=true;
                wait.Answer.TrySetResult(new(Course.End));
            }
            else if (wait.Proposal!=null)
            {
                if (!wait.TryComputeApproveAndConsume(out var consumedState)) throw new DeskError("STALE");
                var consumedProvenance=provenance with { Consumed=true };
                var done=documents.Commit(binding,log,s,job.Grant,wait.Proposal);
                View(s).ClearTargetId(job.Grant);
                Move(job,JobSignal.Resume,"confirmed","已记录文档决定。",provenance:consumedProvenance);
                wait.CommitGrantState(consumedState);
                committed=true;
                Move(job,JobSignal.Finish,"published","已写入 "+done.Target+"。可按操作号核对回执。");
                wait.Answer.TrySetResult(new(Course.End));
            }
            else
            {
                Check(job);
                job.Grant.Target!.Check();
                if (!wait.TryComputeApproveAndConsume(out var consumedState)) throw new DeskError("STALE");
                var consumedProvenance=provenance with { Consumed=true };
                Move(job,JobSignal.Resume,"approvedPlan","已接受计划，尚未批准写入。",provenance:consumedProvenance);
                wait.CommitGrantState(consumedState);
                committed=true;
                wait.Answer.TrySetResult(new(Course.Draft));
            }
            return new {s.Seq,s.Phase,s.Document,replayed=false,
                provenance=s.Grants.GetValueOrDefault(wait.Id)?.Provenance};
        }
        catch (Exception ex)
        {
            if (ex is DeskError { Code: "EXPIRED" }) wait.ExpireGrant();
            var keepPending=!committed && s.Seq==seqBefore && s.Phase==JobState.Waiting &&
                ex is IOException or UnauthorizedAccessException or DeskError { Code: "STORAGE_PAUSED" };
            if (!keepPending)
            {
                wait.Answer.TrySetException(new DeskError(s.Document?.State==OperationState.Unknown ?
                    "RESULT_UNKNOWN" : ex is DeskError de ? de.Code : "DECISION_FAILED"));
                job.Pending=null;
            }
            throw;
        }
        finally
        {
            if (committed) job.Pending=null;
        }
    }

    private object Stop(StopInput input)
    {
        if (!active.TryGetValue(input.Session,out var job) || job.Id!=input.Task) throw new DeskError("STALE");
        Cancel(job,"USER_STOP");
        return new {job.Session.Phase};
    }

    private void Cancel(Job job,string reason)
    {
        var s=job.Session;
        if (!s.Busy || s.Phase==JobState.Stopping || job.Cancel.IsCancellationRequested) return;
        try
        {
            var expired=s.Document is {State:OperationState.Review} pending ?
                DocumentService.Change(pending,OperationCommand.Revoke) : null;
            Move(job,JobSignal.Stop,"stopping","正在停止。",reason,expired);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { s.MarkBroken(); }
        finally
        {
            job.Pending?.RevokeGrant();
            job.Pending?.Answer.TrySetCanceled();
            job.Pending=null;
            job.Cleanup=job.Cancel.CancelAsync();
        }
    }
}
