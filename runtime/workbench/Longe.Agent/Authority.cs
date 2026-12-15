using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

public sealed partial class AgentDesk
{
    private sealed record Editor(string Owner,string Version,string State,string Revision,long Generation=0);
    private string EditorFile=>Path.Combine(log.DirectoryPath,"editor.json");
    private Editor ReadEditor()
    {
        if (!binding.Services.Contains("documents@1") || string.IsNullOrEmpty(binding.EditorVersion))
            return new(binding.Identity,"","unavailable","");
        if (LocalPathProbe.InspectKind(EditorFile)==null)
            return new(binding.Identity,binding.EditorVersion,"absent","");
        try
        {
            var descriptor=JsonSerializer.Deserialize<Editor>(Wire.Read(EditorFile,4096),Wire.Json);
            if (descriptor?.Owner==binding.Identity && descriptor.Version==binding.EditorVersion &&
                descriptor.State is "absent" or "disabled" or "enabled" && Wire.ValidId(descriptor.Revision))
                return descriptor.State=="enabled" && descriptor.Generation!=binding.Generation ?
                    descriptor with {State="disabled"} : descriptor;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new(binding.Identity,binding.EditorVersion,"unavailable","");
    }

    private object ConfigureEditor(EditorInput input)
    {
        var current=ReadEditor();
        if (input.Action=="inspect") return current;
        if (current.Revision!=input.Revision) throw new DeskError("STALE");
        var state=(current.State,input.Action) switch
        {
            ("absent","install")=>"disabled",
            ("disabled","enable")=>"enabled",
            ("enabled","disable")=>"disabled",
            ("disabled" or "enabled","remove")=>"absent",
            _=>throw new DeskError("DENIED")
        };
        log.Own();
        var next=current with {Revision=Wire.Id(),State=state,Generation=binding.Generation};
        Wire.Write(EditorFile,JsonSerializer.SerializeToUtf8Bytes(next,Wire.Json));
        if (state!="enabled")
        {
            foreach (var view in access.Values)
            {
                view.Selection=null;
                if (view.Grant.Target!=null)
                    view.Grant=view.Grant with {Target=null,TargetId=null};
            }
            foreach (var job in active.Values.Where(x=>x.Write)) Cancel(job,"EDITOR_REMOVED");
        }
        return next;
    }

    // R-8, T-32. Editing/removing a provider or changing its credential immediately revokes active
    // tasks and cached external grants for that route so future sends must reconfirm the destination.
    private object ConfigureProvider(JsonElement input)
    {
        if (providers==null) throw new DeskError("DENIED");
        var request=input.Input<ProviderAction>();
        var result=providers.Update(input);
        if (request.Route is {Length:>0} route &&
            request.Action is "save" or "remove" or "key" or "clearKey" or "models" or "resetModels")
        {
            var reason=request.Action is "key" or "clearKey" ? "CREDENTIAL_CHANGED" : "REVOKED";
            var prefix=route+"/";
            foreach (var job in active.Values.Where(x=>x.Model is RouteModel rm && rm.Route==route)) Cancel(job,reason);
            foreach (var view in access.Values.Where(x=>x.Grant.Model.StartsWith(prefix,StringComparison.Ordinal)))
            {
                view.Selection=null;
                if (view.Grant.External)
                {
                    view.Grant=AccessGrant.Empty(view.Grant.Workspace,view.Grant.Model);
                    view.Handoff=[];
                    view.From=long.MaxValue;
                }
            }
        }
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
        {
            view.Grant=AccessGrant.Empty(view.Grant.Workspace,view.Grant.Model);
            view.Selection=null;
            view.Handoff=[];
            view.From=long.MaxValue;
        }
        return settings.Update(input);
    }

    private static void Idle(Conversation s)
    {
        if (s.Busy) throw new DeskError("BUSY");
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
    }

    // S-2. Explicit development exercise, maintained as user files outside the signed bundle.
    private object Practice(SessionInput input)
    {
        var s=log.Read(input.Session);
        Idle(s);
        if (!s.Tutorial || s.Workspace.Length!=0 || Adapter(s.Model).Profile.External) throw new DeskError("WORKSPACE");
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
        return new {root,files=new[]{"会议室规则.md","生效决议.md"},target="docs/turnaround.md"};
    }

    private object Select(ProjectInput input)
    {
        var s=log.Read(input.Session);
        Idle(s);
        if (input.Target!=null && !binding.Services.Contains("documents@1")) throw new DeskError("DENIED");
        var view=View(s);
        view.Selection=null;
        view.Selection=ProjectSelection.Prepare(input,s.Model,s.Workspace,Now);
        return view.Selection.Review();
    }

    private object Grant(GrantInput input)
    {
        var s=log.Read(input.Session);
        Idle(s);
        var view=View(s);
        var selected=view.Selection ?? throw new DeskError("STALE");
        if (input.Write && ReadEditor().State!="enabled") throw new DeskError("NO_EDITOR");
        var grant=selected.Accept(input,s.Model,Now);
        if (input.External && !Adapter(s.Model).Profile.External) throw new DeskError("DENIED");
        log.Append(s,new Note("grant","已选择材料",Workspace:grant.Workspace,Model:s.Model,
            Project:Path.GetFileName(selected.Root),Links:s.Tutorial ? null : ProjectLinks(selected),
            Sources:grant.Materials.Select(m=>m.Source).ToArray(),Step:grant.Revision));
        view.From=s.Seq;
        if (view.Grant.Materials.Length>0) view.Handoff=[];
        view.Grant=grant;
        view.Selection=null;
        projectRoots[s.Workspace]=(selected.Root,s.Tutorial);
        return new {s.Seq,grant.Revision};
    }

    private object Revoke(SessionInput input)
    {
        var s=log.Read(input.Session);
        var view=View(s);
        projectRoots.Remove(s.Workspace);
        view.Grant=AccessGrant.Empty(s.Workspace,s.Model);
        view.From=long.MaxValue;
        view.Selection=null;
        view.Handoff=[];
        if (active.TryGetValue(s.Id,out var job)) Cancel(job,"REVOKED");
        log.Append(s,new Note("revoke","已撤回材料、外发和本次修改授权。"));
        view.From=s.Seq;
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
        return new
        {
            s.Seq,s.Model,@default=preferred?.Id,defaultEffort=preferred?.ReasoningEffort,
            hasProviders=providers?.HasProviders ?? false,
            models=available.Select(DescribeRouteModel),
            snapshots=available.Select(m=>ResolveSnapshot(m,grant,false,editor)),
            history=ContextView.Candidates(s),
            sources=grant.Materials.Select(m=>m.Source)
        };
    }

    private static object DescribeRouteModel(IModel model)
    {
        var p=model.Profile;
        if (model is RouteModel rm)
            return new
            {
                p.Id,p.Label,p.Destination,p.External,p.Capacity,p.Reserve,p.SupportsTools,p.MaxInput,
                source="provider",provider=rm.Route,providerLabel=rm.ProviderLabel,modelName=rm.Descriptor.Name,
                modelId=rm.ModelId,description=rm.Descriptor.Description,recommended=rm.Descriptor.Recommended,
                reasoningEfforts=rm.Descriptor.ReasoningEfforts,defaultReasoningEffort=rm.Descriptor.DefaultReasoningEffort,
                key=rm.KeyState
            };
        var source=model is PracticeModel ? "practice" : "opencode-go";
        var group=model is PracticeModel ? "本机练习" : "OpenCode Go（计量验收）";
        return new
        {
            p.Id,p.Label,p.Destination,p.External,p.Capacity,p.Reserve,p.SupportsTools,p.MaxInput,
            source,provider=source,providerLabel=group,modelName=p.Label,modelId=p.Id,
            description=(string?)null,recommended=false,reasoningEfforts=Array.Empty<string>(),
            defaultReasoningEffort=(string?)null,key=(string?)null
        };
    }

    private object Route(RouteInput input)
    {
        var s=log.Read(input.Session);
        Fresh(s,input.Expected);
        Idle(s);
        var view=View(s);
        var model=Adapter(input.Model);
        if (!s.Tutorial && model is PracticeModel) throw new DeskError("NO_ROUTE");
        if (model.Profile.External!=input.External) throw new DeskError("NO_ROUTE");
        if (model is RouteModel checkedRoute && input.SetReasoningEffort && input.ReasoningEffort!=null &&
            !checkedRoute.SupportsEffort(input.ReasoningEffort)) throw new DeskError("UNSUPPORTED");
        model.Check(s.Id,null);
        var grant=AccessGrant.Empty(s.Workspace,input.Model) with {External=input.External};
        var rows=ContextView.Select(s,input.References);
        var snapshot=ResolveSnapshot(model,grant,false,ReadEditor());
        ValidateModel(model,snapshot,grant,false,s.Id);
        var trial=new Job(s,Wire.Id(),grant,model,snapshot,s.Draft,false,"");
        SetHistory(trial,rows);
        if (!Fits(trial,trial.NextTurn())) throw new DeskError("CAPACITY");
        log.Append(s,new Note("route","已切换至"+snapshot.Label,Model:input.Model,References:input.References,
            Generation:binding.Generation,Capability:snapshot.ToStamp()));
        // DSH selectModel: a confirmed provider model becomes the default offered to the next session.
        if (model is RouteModel routeModel)
        {
            if (input.SetReasoningEffort) providers?.Remember(routeModel.Route,routeModel.ModelId,input.ReasoningEffort);
            else providers?.Remember(input.Model);
        }
        view.From=s.Seq;
        view.Handoff=input.References;
        view.Grant=grant;
        view.Selection=null;
        return new {s.Seq,grant.Revision,snapshot=snapshot.ToStamp()};
    }

    private void Check(Job job,bool files=true)
    {
        var s=job.Session;
        if (closed || job.Cancel.IsCancellationRequested || s.Task!=job.Id || !s.Busy || s.ReadOnly ||
            !active.TryGetValue(s.Id,out var current) || !ReferenceEquals(current,job))
            throw new OperationCanceledException();
        if (s.Model!=job.Snapshot.ModelId || View(s).Grant.Revision!=job.Grant.Revision)
            throw new DeskError("REVOKED");
        if (job.Write && (ReadEditor() is not {State:"enabled"} editor || editor.Revision!=job.Editor))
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

    private object Review(StopInput input)
    {
        var job=Waiting(input.Session,input.Task);
        var wait=job.Pending!;
        var p=wait.Proposal;
        return new {wait.Kind,decision=wait.Id,wait.Text,wait.Until,
            model=job.Snapshot.Label, sources=job.Grant.Materials.Select(m=>m.Source),
            target=job.Grant.Target!.Name,create=p!=null && !p.File.Exists,original=p?.Bytes.Original,
            proposed=p?.Bytes.Proposed,bytes=p?.Bytes.Data.Length,fact=p?.Fact,
            provenance=wait.Provenance};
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
        if (existing.Grants.TryGetValue(input.Decision,out var prior) && prior.TaskId==input.Task)
        {
            var outcome=HarnessDecisions.StepGrant(prior.State,
                input.Approve ? GrantAction.Approve : GrantAction.Reject,true);
            if (outcome.Kind==GrantOutcomeKind.Replayed)
            {
                var doc=prior.OperationId==null ? existing.Document :
                    existing.OwnEvents.LastOrDefault(e=>e.Item.Document?.Id==prior.OperationId)?.Item.Document;
                return new {existing.Seq,existing.Phase,document=doc,replayed=true,provenance=prior.Provenance};
            }
            throw new DeskError("STALE");
        }
        var job=Waiting(input.Session,input.Task);
        var wait=job.Pending!;
        var s=job.Session;
        if (input.Decision!=wait.Id) throw new DeskError("STALE");
        try
        {
            Check(job,false);
            var expectedToolId=wait.Proposal!=null ? Contracts.Propose : "plan_approval";
            var expectedToolVersion=wait.Proposal!=null ? binding.EditorVersion : job.Snapshot.RuntimeVersion;
            var expectedSchemaDigest=wait.Proposal!=null ? Contracts.ToolSchemaDigest(Contracts.Propose) :
                job.Snapshot.ToolCatalogDigest;
            ApprovalVerifier.VerifyForExecution(binding,s,job.Grant,job.Snapshot,wait.Provenance,
                expectedToolId,expectedToolVersion,expectedSchemaDigest,wait.Proposal,wait.Until,
                Now,wait.State,input.Approve);
            if (!input.Approve)
            {
                var step=HarnessDecisions.StepGrant(wait.State,GrantAction.Reject,true);
                if (step.Kind!=GrantOutcomeKind.Next) throw new DeskError("STALE");
                wait.State=step.State!.Value;
                var rejected=wait.Proposal==null ? null :
                    DocumentService.Change(wait.Proposal.Fact,OperationCommand.Reject);
                Move(job,JobSignal.Decline,"declined",wait.Proposal==null ? "未采纳计划。" : "已拒绝修改，文件未变。",
                    document:rejected,provenance:wait.Provenance);
                wait.Answer.TrySetResult(false);
            }
            else if (wait.Proposal!=null)
            {
                var approved=HarnessDecisions.StepGrant(wait.State,GrantAction.Approve,true);
                if (approved.Kind!=GrantOutcomeKind.Next) throw new DeskError("STALE");
                var consumed=HarnessDecisions.StepGrant(approved.State!.Value,GrantAction.Consume,true);
                if (consumed.Kind!=GrantOutcomeKind.Next) throw new DeskError("STALE");
                wait.State=consumed.State!.Value;
                var consumedProvenance=wait.Provenance with { Consumed=true };
                var done=documents.Commit(binding,log,s,job.Grant,wait.Proposal);
                View(s).Grant=job.Grant with {TargetId=null};
                Move(job,JobSignal.Resume,"confirmed","已记录文档决定。",provenance:consumedProvenance);
                Move(job,JobSignal.Finish,"published","已写入 "+done.Target+"。可按操作号核对回执。");
                wait.Answer.TrySetResult(false);
            }
            else
            {
                Check(job);
                job.Grant.Target!.Check();
                var approved=HarnessDecisions.StepGrant(wait.State,GrantAction.Approve,true);
                if (approved.Kind!=GrantOutcomeKind.Next) throw new DeskError("STALE");
                var consumed=HarnessDecisions.StepGrant(approved.State!.Value,GrantAction.Consume,true);
                if (consumed.Kind!=GrantOutcomeKind.Next) throw new DeskError("STALE");
                wait.State=consumed.State!.Value;
                var consumedProvenance=wait.Provenance with { Consumed=true };
                Move(job,JobSignal.Resume,"approvedPlan","已接受计划，尚未批准写入。",provenance:consumedProvenance);
                wait.Answer.TrySetResult(true);
            }
            return new {s.Seq,s.Phase,s.Document,replayed=false,
                provenance=s.Grants.GetValueOrDefault(wait.Id)?.Provenance};
        }
        catch (Exception ex)
        {
            if (ex is DeskError { Code: "EXPIRED" }) wait.State=GrantState.Expired;
            wait.Answer.TrySetException(new DeskError(s.Document?.State==OperationState.Unknown ?
                "RESULT_UNKNOWN" : ex is DeskError de ? de.Code : "DECISION_FAILED"));
            throw;
        }
        finally { job.Pending=null; }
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
        catch (Exception e) when (e is not OutOfMemoryException) { s.Broken=true; }
        finally
        {
            if (job.Pending!=null) job.Pending.State=GrantState.Revoked;
            job.Pending?.Answer.TrySetCanceled();
            job.Pending=null;
            job.Cleanup=job.Cancel.CancelAsync();
        }
    }
}
