namespace Longe.Agent;

// R-22, S-40 to S-43. Runs project tools inside a task: one journal record per call, changes
// in order, and in "ask" mode one decision of the owner for each change.
public sealed partial class AgentDesk
{
    private const string Omitted="（较早的工具结果已省略，需要时请重新读取。）";
    // What a call returned, for the owner to look at. Never persisted.
    private readonly Dictionary<(string Session,string Step),string> outputs=[];
    private readonly Queue<(string Session,string Step)> outputOrder=new();
    private const int MaxOutputs=240;

    private void Keep(Job job,string step,string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var key=(job.Session.Id,step);
        if (outputs.TryAdd(key,text)) outputOrder.Enqueue(key);
        while (outputOrder.Count>MaxOutputs) outputs.Remove(outputOrder.Dequeue());
    }
    private void Forget(string session)
    {
        foreach (var key in outputs.Keys.Where(k=>k.Session==session).ToArray()) outputs.Remove(key);
    }

    private object Output(OutputInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        return new {text=outputs.GetValueOrDefault((s.Id,input.Step))};
    }

    private object ChangeAccess(AccessInput input)
    {
        var s=log.Read(input.Session);
        Fresh(s,input.Expected);
        Idle(s);
        if (!projectTools || !Enum.IsDefined(input.Mode)) throw new DeskError("DENIED");
        if (input.Mode==s.Mode) return new {s.Seq};
        var view=View(s);
        var (code,label)=input.Mode switch
        {
            AccessMode.Plan=>("plan","计划模式"),
            AccessMode.Ask=>("ask","默认权限"),
            AccessMode.AcceptEdits=>("acceptEdits","允许编辑"),
            _=>("full","完全访问")
        };
        log.Append(s,new Note("access","访问权限改为"+label,Code:code));
        // A request prepared under the old mode is stale.
        view.Grant=view.Grant with {Revision=Wire.Id()};
        return new {s.Seq};
    }

    // D-49. A chosen skill does not matter here: the message gets the tools of the conversation's mode.
    private ProjectTools? ProjectFor(Conversation s,IModel model,AccessGrant grant,bool excluded)
    {
        if (!projectTools || excluded || s.Tutorial || !model.Profile.Dialogue || !model.Profile.SupportsTools ||
            s.Workspace.Length==0 || !projectRoots.TryGetValue(s.Workspace,out var known) || known.Tutorial) return null;
        var tools=new ProjectTools(known.Root,s.Workspace,s.Mode,
            [binding.Store,log.DirectoryPath,..binding.EffectStore==null ? Array.Empty<string>() : [binding.EffectStore],
                ..binding.Providers==null ? Array.Empty<string>() : [binding.Providers.Folder]],
            grant.Materials.Select(m=>ProjectTools.Real(m.File.Path)).ToArray());
        try { tools.Check(); }
        catch (DeskError) { projectRoots.Remove(s.Workspace);movedRoots.Add(s.Workspace);throw; }
        movedRoots.Remove(s.Workspace);
        return tools;
    }

    // Drop old results first. Every call keeps its own answer, so the pairs stay complete.
    private static Turn Shorten(Job job,Turn turn)
    {
        var rows=job.Messages.Select((m,i)=>(m,i)).Where(x=>x.m.Role=="tool").SkipLast(4)
            .Where(x=>x.m.Content.Length>Omitted.Length*4).Select(x=>x.i).ToList();
        while (rows.Count>0 && !Fits(job,turn))
        {
            var count=Math.Max(1,rows.Count/2);
            foreach (var i in rows.Take(count)) job.Messages[i]=job.Messages[i] with {Content=Omitted};
            rows.RemoveRange(0,count);
            turn=job.NextTurn();
        }
        return turn;
    }

    // Returns whether the owner decided something, which renews the step budget.
    private async Task<bool> WorkAsync(Job job,Turn turn,Completion reply)
    {
        var project=job.Project ?? throw new DeskError("DENIED");
        await ReadAsync(job,turn,reply).ConfigureAwait(false);
        var calls=reply.Calls.Select((c,i)=>(Call:c,Key:turn.Step+"/"+i+"/"+c.Id)).Where(c=>ProjectTools.Known(c.Call.Name)).ToArray();
        var readers=calls.Where(c=>ProjectTools.Readers.Contains(c.Call.Name)).ToArray();
        lock (sync)
        {
            Check(job);
            foreach (var (call,key) in calls)
            {
                log.Append(job.Session,new Note("tool",ProjectTools.Describe(call),job.Id,Step:key,Code:call.Name,Generation:binding.Generation));
                job.PendingTools.Add(key);
            }
            foreach (var (_,key) in readers) log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
        }
        project.Check();
        var token=job.Cancel.Token;
        var done=await Task.WhenAll(readers.Select(r=>Task.Run(()=>project.Read(r.Call,token),token))).ConfigureAwait(false);
        lock (sync)
        {
            Check(job);
            for (int i=0;i<readers.Length;i++) Finish(job,readers[i].Call,readers[i].Key,done[i],done[i].Text);
        }
        var decided=false;
        foreach (var (call,key) in calls.Except(readers))
        {
            var (outcome,asked)=await ChangeAsync(job,project,call,key).ConfigureAwait(false);
            decided|=asked;
            lock (sync)
            {
                Check(job,false);
                Finish(job,call,key,outcome,outcome.Detail);
            }
        }
        return decided;
    }

    private void Finish(Job job,ToolCall call,string key,ToolOutcome outcome,string? detail)
    {
        if (!job.PendingTools.Remove(key)) throw new DeskError("CALL_MISMATCH");
        log.Append(job.Session,new Note("toolResult",outcome.Brief,job.Id,Step:key,Code:outcome.Failed ? "TOOL_FAILED" : null,Generation:binding.Generation));
        Keep(job,key,detail);
        job.Messages.Add(new("tool",outcome.Text,Correlation:call.Id));
    }

    private async Task<(ToolOutcome,bool)> ChangeAsync(Job job,ProjectTools project,ToolCall call,string key)
    {
        var token=job.Cancel.Token;
        ProjectAction action;
        try
        {
            project.Check();
            action=project.Prepare(call);
        }
        catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException) { return (ProjectTools.Refused(e),false); }
        var asked=project.Mode==AccessMode.Ask || (project.Mode==AccessMode.AcceptEdits && call.Name==ProjectTools.Run);
        if (asked)
        {
            Decision decision;
            lock (sync)
            {
                Check(job);
                var until=Now+Dialogue.Patience;
                // The identity covers the exact change, the version it replaces and this grant.
                var grantId=Wire.Digest(new {job.Id,key,action,job.Grant.Revision,until});
                var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,
                    job.Snapshot,grantId,action.Tool,job.Step,call.Id,null,action.Tool,
                    job.Snapshot.RuntimeVersion,Contracts.ToolSchemaDigest(action.Tool),null,until);
                decision=new(grantId,"action",action.Subject,null,until,provenance:provenance,action:action);
                Move(job,JobSignal.Prompt,"actionReview",action.Subject,provenance:provenance);
                job.Pending=decision;
            }
            var outcome=await decision.Answer.Task.WaitAsync(decision.Until-Now,time,token).ConfigureAwait(false);
            if (outcome.Course!=Course.Approved)
                return (new("用户拒绝了这次操作，没有执行。","用户已拒绝，未执行",Failed:true),true);
        }
        ToolOutcome? written=null;
        // R-7. The last check, the durable start and the effect share one boundary with revocation.
        Task Begin(Action effect)=>binding.AtBoundary(()=>
        {
            lock (sync)
            {
                Check(job);
                project.Check();
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
                effect();
            }
        },token);
        if (action.Tool==ProjectTools.Run) return (await project.RunAsync(action,Begin,token).ConfigureAwait(false),asked);
        await Begin(()=>written=project.Apply(action)).ConfigureAwait(false);
        return (written!,asked);
    }
}
