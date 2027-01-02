using System.Globalization;
using System.Text.RegularExpressions;

namespace Longe.Agent;

internal sealed record HostVerifyInput(string Session,string Task,string[]? Commands=null);
internal sealed record DeviationAttributionInput(string Session,string Task,string Path,string Kind,string? Note=null);
internal sealed record ColdReviewTriageInput(string Session,string ReviewId,string Task,string Status,string? Reason=null);

// R-22, S-40 to S-43. Runs project tools inside a task: one journal record per call, changes
// in order, and in "ask" mode one decision of the owner for each change.
public sealed partial class AgentDesk
{
    private const string Omitted="（较早的工具结果已省略，需要时请重新读取。）";
    // What a call returned, for the owner to look at. Never persisted.
    private readonly Dictionary<(string Session,string Step),string> outputs=[];
    private readonly Queue<(string Session,string Step)> outputOrder=new();
    private enum HostVerifyPhase { Running, Stopping, Finished }
    private sealed class HostVerifyRun(string runId)
    {
        internal string RunId { get; } = runId;
        internal CancellationTokenSource Cancel { get; } = new();
        internal HostVerifyPhase Phase { get; private set; } = HostVerifyPhase.Running;

        internal void RequestStop()
        {
            if (Phase!=HostVerifyPhase.Running) return;
            Phase=HostVerifyPhase.Stopping;
            try { Cancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        internal void MarkFinished() => Phase=HostVerifyPhase.Finished;
    }

    private readonly Dictionary<string,PinnedInstructionsSnapshot> lockedInstructions=new(StringComparer.Ordinal);
    private readonly Dictionary<string,HostVerifyRun> activeHostVerifies=new(StringComparer.Ordinal);
    private const int MaxOutputs=240;

    private void Keep(Job job,string step,string? text)=>KeepText(job.Session.Id,step,text);
    private void KeepText(string sessionId,string step,string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var key=(sessionId,step);
        if (outputs.TryAdd(key,text)) outputOrder.Enqueue(key);
        while (outputOrder.Count>MaxOutputs) outputs.Remove(outputOrder.Dequeue());
    }
    private void Forget(string session)
    {
        foreach (var key in outputs.Keys.Where(k=>k.Session==session).ToArray()) outputs.Remove(key);
        lockedInstructions.Remove(session);
        instructionHealthCache.Remove(session);
        turnCheckCache.Remove(session);
    }

    private InstructionHealthView? BuildInstructionHealth(Conversation s,Job? job,IModel? chosen)
    {
        if (!projectTools || s.Tutorial || s.Executor=="liupei") return null;
        var userDir=ReadUserInstructionsDir();
        string? projectRoot=null;
        if (s.Workspace.Length>0 && TryGetPresentWorkspace(s.Workspace,false,out var presentRoot))
            projectRoot=presentRoot;

        var cap=job?.Snapshot.Capacity ?? chosen?.Profile.Capacity ?? 0;
        var reserve=job?.Snapshot.Reserve ?? chosen?.Profile.Reserve ?? 0;
        var maxIn=job?.Snapshot.MaxInput ?? chosen?.Profile.MaxInput ?? 0;
        var isDynamic=job?.Snapshot.DynamicOutputCeiling ?? chosen?.Profile.DynamicOutputCeiling ?? false;
        // Same formula as admission in Submit, so the preview matches the budget a task will actually use.
        var effectiveMaxInput=Longe.Agent.Core.ContextBudgetCore.EffectiveMaxInputOfProfile(cap,reserve,maxIn,isDynamic);
        var isExternal=job?.Snapshot.External ?? chosen?.Profile.External ?? false;

        PinnedInstructionsSnapshot? pin=job?.PinnedInstructions;
        if (pin==null && lockedInstructions.TryGetValue(s.Id,out var lastPin))
        {
            // The last task's pin only describes the folders it was taken from. After the project is rebound
            // or the user folder is cleared or changed, it no longer applies and its files are not read again.
            if (lastPin.ProjectRoot!=SafeRoot(projectRoot) || lastPin.UserRoot!=SafeRoot(userDir))
                lockedInstructions.Remove(s.Id);
            else pin=lastPin;
        }
        if (pin==null && projectRoot==null && string.IsNullOrEmpty(userDir)) return null;

        // Snapshot() runs on every poll inside the desk lock. Reading and hashing the instruction files each
        // time would stall the worker, so the view is rebuilt at most every few seconds per session.
        // A locked pin is re-hashed only when a file's size or write time changed; a live discovery is
        // refreshed after a short interval.
        var cacheKey=(pin,projectRoot,userDir,effectiveMaxInput,isExternal,pin==null ? "" : StatSignature(pin));
        var now=Environment.TickCount64;
        if (instructionHealthCache.TryGetValue(s.Id,out var cached) && cached.Key.Equals(cacheKey) && (pin!=null || now-cached.At<InstructionHealthTtlMs))
            return cached.View;
        InstructionHealthView? view;
        if (pin!=null) view=PinnedInstructions.ToHealthView(pin with {UserDirConfigured=!string.IsNullOrEmpty(userDir)},locked:true,effectiveMaxInput,isExternal);
        else
        {
            var live=PinnedInstructions.Discover(projectRoot,userDir,effectiveMaxInput);
            view=live==null ? null : PinnedInstructions.ToHealthView(live,locked:false,effectiveMaxInput,isExternal);
        }
        instructionHealthCache[s.Id]=(cacheKey,now,view);
        return view;
    }

    // #151, #175. Snapshot() runs on every poll: the projection only changes when the journal, bound root, or live cold review changes.
    private readonly Dictionary<string,(long Seq,bool Orphan,string? Root,string? LiveColdReviewId,TurnCheckSummary[] Checks)> turnCheckCache=new(StringComparer.Ordinal);
    private string? PresentRoot(Conversation s)=>
        s.Workspace.Length>0 && TryGetPresentWorkspace(s.Workspace,false,out var root) ? root : null;
    private TurnCheckSummary[] TurnChecksFor(Conversation s,bool orphan)
    {
        var projectRoot=PresentRoot(s);
        var liveColdReviewId=activeColdReviews.GetValueOrDefault(s.Id)?.ReviewId;
        if (turnCheckCache.TryGetValue(s.Id,out var c) && c.Seq==s.Seq && c.Orphan==orphan &&
            c.Root==projectRoot && c.LiveColdReviewId==liveColdReviewId)
            return c.Checks;
        var checks=TurnCheck.Project(s,orphan,projectRoot,liveColdReviewId);
        turnCheckCache[s.Id]=(s.Seq,orphan,projectRoot,liveColdReviewId,checks);
        return checks;
    }

    private const long InstructionHealthTtlMs=3000;
    private readonly Dictionary<string,((PinnedInstructionsSnapshot?,string?,string?,int,bool,string) Key,long At,InstructionHealthView? View)> instructionHealthCache=new(StringComparer.Ordinal);

    private static string StatSignature(PinnedInstructionsSnapshot pin)
    {
        var sb=new System.Text.StringBuilder();
        foreach (var e in pin.Entries)
        {
            if (e.SkippedLink) continue;
            try
            {
                var info=new FileInfo(e.FullPath);
                sb.Append(info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-").Append('|');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { sb.Append("?|"); }
        }
        return sb.ToString();
    }

    private static string? SafeRoot(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try { return ProjectFile.RootPath(dir); }
        catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private object Output(OutputInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        var toolResult=s.Events.LastOrDefault(e=>e.Item.Kind is "toolResult" or "hostVerifyResult" && e.Item.Step==input.Step)?.Item;
        var cmdArtifact=toolResult?.Artifacts?.FirstOrDefault(a=>a.SourceId.StartsWith("cmd:",StringComparison.Ordinal));
        var mem=outputs.GetValueOrDefault((s.Id,input.Step));
        // Memory keeps only the inline head+tail; a materialized artifact holds the full output.
        if (cmdArtifact!=null)
        {
            try
            {
                var (_,text)=artifacts.ResolveCommandOutput(s,View(s).Grant,cmdArtifact.ArtifactId,requireWritableSession:false);
                return new OutputView(text,cmdArtifact.ArtifactId,null);
            }
            catch (Exception e) when (e is DeskError or IOException or System.Text.Json.JsonException)
            {
                return new OutputView(mem,cmdArtifact.ArtifactId,e is DeskError d ? d.Code : "NOT_FOUND");
            }
        }
        if (mem!=null) return new OutputView(mem,null,null);
        if (toolResult?.Text.Contains("存储已暂停，未落盘",StringComparison.Ordinal)==true)
            return new OutputView(null,null,"STORAGE_PAUSED");
        return new OutputView(null,null,null);
    }

    private static ProjectPlanRecord? EffectivePlanForTask(Conversation s,string taskId)
    {
        ProjectPlanRecord? plan=null;
        foreach (var entry in s.Events)
        {
            var e=entry.Item;
            if (e.Task!=taskId) continue;
            if (e.Kind=="accepted" && e.ProjectPlan!=null) plan=e.ProjectPlan;
            else if (e.Kind=="projectPlanAmended" && e.ProjectPlan!=null) plan=e.ProjectPlan;
        }
        return plan;
    }

    private void CancelHostVerify(string sessionId)
    {
        // Keep the slot occupied until RunHostVerifyAsync's finally observes subprocess exit.
        if (activeHostVerifies.TryGetValue(sessionId,out var run))
            run.RequestStop();
    }

    private void CancelAllHostVerifies()
    {
        foreach (var run in activeHostVerifies.Values.ToArray())
            run.RequestStop();
    }

    // D-89 (#177). Trusted preview of frozen plan verifyCommands for a completed turn.
    private object PreviewHostVerify(StopInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (!projectTools || s.Tutorial) throw new DeskError("DENIED");
        if (s.Busy || IsSessionBusy(s.Id))
            throw new DeskError("BUSY");
        var taskId=Wire.RequireId(input.Task);
        var plan=EffectivePlanForTask(s,taskId);
        if (plan==null || plan.VerifyCommands.Length==0) throw new DeskError("BAD_INPUT");
        if (s.Workspace.Length==0 || !TryGetPresentWorkspace(s.Workspace,false,out var root))
            throw new DeskError("FOLDER");
        return new HostVerifyPreviewView(
            s.Id,
            taskId,
            plan.PlanSeq,
            plan.Goal,
            root,
            plan.VerifyCommands);
    }

    // D-89 (#177). Host-only independent re-execution of frozen plan verifyCommands (never model-triggered,
    // strictly validated against the frozen plan, run verbatim under bash `set -o pipefail`).
    private object StartHostVerify(HostVerifyInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (!projectTools || s.Tutorial) throw new DeskError("DENIED");
        if (s.Busy || IsSessionBusy(s.Id))
            throw new DeskError("BUSY");
        binding.Space.RequireRequest();
        var taskId=Wire.RequireId(input.Task);
        var plan=EffectivePlanForTask(s,taskId);
        if (plan==null || plan.VerifyCommands.Length==0) throw new DeskError("BAD_INPUT");

        var allowed=new HashSet<string>(plan.VerifyCommands,StringComparer.Ordinal);
        string[] selected;
        if (input.Commands is { Length:>0 })
        {
            var picked=new List<string>();
            var seenCmd=new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in input.Commands)
            {
                var trimmed=(raw ?? "").Trim();
                if (!allowed.Contains(trimmed)) throw new DeskError("DENIED");
                if (seenCmd.Add(trimmed)) picked.Add(trimmed);
            }
            if (picked.Count==0) throw new DeskError("BAD_INPUT");
            selected=[..picked];
        }
        else selected=plan.VerifyCommands;

        if (s.Workspace.Length==0 || !TryGetPresentWorkspace(s.Workspace,false,out var root))
            throw new DeskError("FOLDER");
        var grant=View(s).Grant;
        var tools=new ProjectTools(root,s.Workspace,AccessMode.Ask,
            [binding.Store,log.DirectoryPath,..binding.EffectStore==null ? Array.Empty<string>() : [binding.EffectStore],
                ..binding.Providers==null ? Array.Empty<string>() : [binding.Providers.Folder]],
            grant.Materials.Select(m=>ProjectTools.Real(m.File.Path)).ToArray(),binding.Space);
        try { tools.Check(); }
        catch (DeskError) { MarkWorkspaceMoved(s.Workspace,false,root);throw; }

        var runId=Wire.Id();
        var run=new HostVerifyRun(runId);
        activeHostVerifies[s.Id]=run;
        var worker=Task.Run(()=>RunHostVerifyAsync(s,grant,tools,taskId,run,selected));
        workers.Add(worker);
        _=worker.ContinueWith(t=>{ lock (sync) { workers.Remove(t); } },CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return new HostVerifyStartView(runId,taskId,selected);
    }

    private static readonly Regex HostVerifyExitRegex=new(@"^退出码\s+(-?\d+)",RegexOptions.CultureInvariant|RegexOptions.Compiled);

    private async Task RunHostVerifyAsync(Conversation s,AccessGrant grant,ProjectTools tools,
        string taskId,HostVerifyRun run,string[] commands)
    {
        var token=run.Cancel.Token;
        try
        {
            for (int i=0;i<commands.Length;i++)
            {
                if (token.IsCancellationRequested) break;
                var cmd=commands[i];
                ToolOutcome? outcome;
                try
                {
                    outcome=await tools.VerifyCommandAsync("set -o pipefail\n"+cmd,token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                if (outcome==null) break;

                var timedOut=outcome.Brief.StartsWith("超过 ",StringComparison.Ordinal);
                var m=HostVerifyExitRegex.Match(outcome.Brief);
                int? exitCode=m.Success && int.TryParse(m.Groups[1].Value,NumberStyles.Integer,CultureInfo.InvariantCulture,out var ec)
                    ? ec : null;
                var dot=outcome.Brief.IndexOf(" · ",StringComparison.Ordinal);
                var duration=dot>=0 ? outcome.Brief[(dot+3)..].Trim() : "";
                var stepKey=$"hostverify/{run.RunId}/{i}";

                lock (sync)
                {
                    if (closed || token.IsCancellationRequested ||
                        !activeHostVerifies.TryGetValue(s.Id,out var live) || !ReferenceEquals(live,run))
                        break;
                    ArtifactRef[]? noteArtifacts=null;
                    var brief=outcome.Brief;
                    if (outcome.Truncated && !string.IsNullOrEmpty(outcome.FullCapture))
                    {
                        try
                        {
                            var (art,storagePaused)=artifacts.MaterializeCommandOutput(
                                s,grant,stepKey,"宿主独立复验 "+cmd,outcome.FullCapture,
                                outcome.DroppedBeyondCapBytes,outcome.InlineOmittedBytes,binding.Space);
                            if (art!=null) { noteArtifacts=[art];brief+=" · 已截断"; }
                            else if (storagePaused) brief+=" · 存储已暂停，未落盘";
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeskError or System.Text.Json.JsonException)
                        {
                            brief+=" · 未能落盘";
                        }
                    }
                    KeepText(s.Id,stepKey,outcome.Detail ?? outcome.Text);
                    try
                    {
                        log.Append(s,new Note("hostVerifyResult",brief,taskId,Step:stepKey,
                            Code:outcome.Failed ? "TOOL_FAILED" : null,Generation:binding.Generation,
                            Artifacts:noteArtifacts,
                            HostVerify:new HostVerifyRecord(cmd,timedOut,outcome.Failed,duration,exitCode)));
                    }
                    catch { }
                }
            }
        }
        finally
        {
            lock (sync)
            {
                run.MarkFinished();
                if (activeHostVerifies.TryGetValue(s.Id,out var live) && ReferenceEquals(live,run))
                    activeHostVerifies.Remove(s.Id);
                run.Cancel.Dispose();
            }
        }
    }

    // D-89 (#178). Owner manual attribution for an out-of-plan / unregistered file deviation. Never enters model context.
    private object AttributeDeviation(DeviationAttributionInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        var taskId=Wire.RequireId(input.Task);
        if (!s.Events.Any(e=>e.Item.Kind=="accepted" && e.Item.Task==taskId))
            throw new DeskError("NO_TURN");
        var path=ProjectPlan.NormalizeRelPath(input.Path);
        if (path.Length==0) throw new DeskError("BAD_INPUT");
        if (input.Kind is not ("justified" or "plan_omission" or "unintended"))
            throw new DeskError("BAD_INPUT");
        var note=string.IsNullOrWhiteSpace(input.Note) ? null : Wire.Plain(input.Note.Trim(),500,true);
        log.Append(s,new Note("deviationAttribution",$"{path}: {input.Kind}",taskId,
            Deviation:new DeviationAttributionRecord(taskId,path,input.Kind,note)));
        return new DeviationAttributionView(s.Seq,taskId,path,input.Kind,note);
    }

    // D-89 (#178). Independent owner triage of a cold review finding. Strictly excluded from ContextView (D-85).
    private object TriageColdReview(ColdReviewTriageInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        var reviewId=Wire.RequireId(input.ReviewId);
        var taskId=Wire.RequireId(input.Task);
        if (!s.Events.Any(e=>e.Item.Kind=="coldReviewResult" &&
            e.Item.Code==reviewId && e.Item.Task==taskId))
            throw new DeskError("NOT_FOUND");
        if (input.Status is not ("open" or "brought_to_draft" or "dismissed"))
            throw new DeskError("BAD_INPUT");
        var reason=string.IsNullOrWhiteSpace(input.Reason) ? null : Wire.Plain(input.Reason.Trim(),500,true);
        if (input.Status=="dismissed" && string.IsNullOrEmpty(reason))
            throw new DeskError("BAD_INPUT");
        log.Append(s,new Note("coldReviewTriage",$"{reviewId}: {input.Status}",taskId,Code:reviewId,
            Triage:new ColdReviewTriageRecord(reviewId,taskId,input.Status,reason)));
        return new ColdReviewTriageView(s.Seq,reviewId,taskId,input.Status,reason);
    }

    // R-22, D-45. The owner can switch access mode at any time (idle, running, waiting or stopping)
    // unless the conversation is archived or read-only. Task progress events do not make a picker stale,
    // while another window's concurrent access change or revocation still fails with STALE.
    private object ChangeAccess(AccessInput input)
    {
        var s=log.Read(input.Session);
        if (!projectTools || !Enum.IsDefined(input.Mode) || LocalAgents.Seat(s.Model)!=null) throw new DeskError("DENIED");
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (NeedsWorktreeChoice(s)!=null && input.Mode is AccessMode.AcceptEdits or AccessMode.Full)
            throw new DeskError("WORKTREE_CLEANED");
        if (input.Expected<0 || input.Expected>s.Seq ||
            s.Events.Skip((int)input.Expected).Any(e=>e.Item.Kind is "access" or "revoke" or "archive" ||
                e.Item.RemoteTurn?.Kind=="clamped"))
            throw new DeskError("STALE");
        var wasClamped=s.IsRemoteTurnClamped;
        if (input.Mode==s.Mode && !wasClamped) return new SeqView(s.Seq);
        var view=View(s);
        var (code,label)=ProjectTools.AccessMeta(input.Mode);
        RemoteTurnStamp? releaseStamp=null;
        var canRelease=true;
        if (wasClamped && input.Mode is AccessMode.AcceptEdits or AccessMode.Full)
        {
            var srcId=s.RemoteTurn!.DeviceId;
            var sourceRevoked=!string.IsNullOrEmpty(srcId) && (IsRemoteDeviceRevoked?.Invoke(srcId) ?? false);
            if (sourceRevoked)
            {
                canRelease=false;
            }
            else
            {
                releaseStamp=new RemoteTurnStamp("released",srcId,s.RemoteTurn.DeviceName,s.RemoteTurn.Gen,s.RemoteTurn.Cap,s.Seq+1);
            }
        }
        var accessNoteText=wasClamped && input.Mode==s.Mode && releaseStamp!=null
            ? $"本机确认恢复{label}并放行待审项（来源设备：{s.RemoteTurn!.DeviceName ?? s.RemoteTurn.DeviceId}）"
            : "访问权限改为"+label;
        log.Append(s,new Note("access",accessNoteText,Code:code,RemoteTurn:releaseStamp));
        if (active.TryGetValue(s.Id,out var job))
        {
            if (canRelease || input.Mode is AccessMode.Plan or AccessMode.Ask)
                ApplyLiveAccess(job,input.Mode,label);
        }
        else
            // A request prepared under the old mode while idle is stale.
            view.BumpRevision();
        return new SeqView(s.Seq);
    }

    // D-45, D-49. Immediately propagates a mode change into the active task (with or without a skill)
    // and any pending tool approval. Must be called under sync lock.
    private void ApplyLiveAccess(Job job,AccessMode nextMode,string label)
    {
        if (nextMode==AccessMode.Plan) RevokeWeb(job.Session.Id);
        if (job.Project==null) return;
        job.Project.SetMode(nextMode);
        var s=job.Session;
        // Only withdraw a Plan-mode propose_plan contract when leaving Plan mode; never withdraw amend_plan.
        if (job.Pending is { Kind: ProjectPlan.DecisionKind, ProjectPlan: not null } planWait && s.Phase==JobState.Waiting &&
            planWait.State==GrantState.Pending && !job.Cancel.IsCancellationRequested && nextMode!=AccessMode.Plan)
        {
            if (!planWait.TryStepGrant(GrantAction.Revoke)) return;
            job.Pending=null;
            Move(job,JobSignal.Resume,"reviseProjectPlan","访问权限已改为"+label+"，计划契约草案已取消。",
                code:"ACCESS_CHANGED",provenance:planWait.Provenance);
            planWait.Answer.TrySetResult(new(Course.Withdrawn,
                "用户已将访问权限改为"+label+"，离开了计划模式，计划契约草案已取消。请直接按新的访问权限继续。"));
            return;
        }
        if (job.Pending is not { Action: { } act } wait || s.Phase!=JobState.Waiting ||
            wait.State!=GrantState.Pending || job.Cancel.IsCancellationRequested)
            return;
        var policy=ProjectTools.Evaluate(nextMode,act.Tool);
        if (policy==ToolPolicy.Deny || !job.Project.AllowsAction(nextMode,act))
        {
            if (!wait.TryStepGrant(GrantAction.Revoke)) return;
            job.Pending=null;
            Move(job,JobSignal.Resume,"actionDenied","访问权限已改为"+label+"，未执行："+wait.Text,
                code:"ACCESS_CHANGED",provenance:wait.Provenance);
            wait.Answer.TrySetResult(new(Course.Denied,
                "用户已将访问权限改为"+label+"，没有执行这次操作。请按新的访问权限继续。"));
            return;
        }
        // A mode change is never an answer to a timeout or a one-command exception.
        if (!act.ContinueInBackground && act.EscalationReason==null && ProjectTools.AllowsWithoutAsking(nextMode,act.Tool) && Now<wait.Until)
        {
            if (!wait.TryApproveAndConsume()) return;
            job.Pending=null;
            Move(job,JobSignal.Resume,"actionApproved","访问权限已改为"+label+"，自动放行："+wait.Text,
                provenance:wait.Provenance is { } prov ? prov with { Consumed=true } : null);
            wait.Answer.TrySetResult(new(Course.Approved));
        }
    }

    // D-49, D-87. A chosen skill does not matter here: the message gets the tools of the conversation's mode.
    // A bound project whose folder is missing, moved or explicitly revoked fails fast with FOLDER instead
    // of silently downgrading the agent to tool-less read-only chat.
    private ProjectTools? ProjectFor(Conversation s,IModel model,AccessGrant grant,bool excluded,bool probesOnly=false,AccessMode? modeOverride=null,bool gate=false)
    {
        if (!projectTools || excluded || s.Tutorial || !model.Profile.Dialogue || !model.Profile.SupportsTools ||
            s.Workspace.Length==0) return null;
        string root;
        string effectiveWorkspace;
        if (TryResolveManagedWorktree(s,out var wtRoot,out var wtWorkspace))
        {
            root=wtRoot;
            effectiveWorkspace=wtWorkspace;
        }
        else
        {
            Reopen(s.Workspace);
            if (!TryGetPresentWorkspace(s.Workspace,false,out root))
            {
                // A bound folder that is away right now is reported, not silently left out of the task.
                if (probesOnly && !workspaces.ContainsKey((s.Workspace,false))) return null;
                throw new DeskError("FOLDER");
            }
            effectiveWorkspace=s.Workspace;
        }
        var tools=new ProjectTools(root,effectiveWorkspace,modeOverride ?? EffectiveModeForSession(s),
            [binding.Store,log.DirectoryPath,..binding.EffectStore==null ? Array.Empty<string>() : [binding.EffectStore],
                ..binding.Providers==null ? Array.Empty<string>() : [binding.Providers.Folder]],
            grant.Materials.Select(m=>ProjectTools.Real(m.File.Path)).ToArray(),binding.Space)
        {
            Profile=probesOnly ? ToolProfile.LiupeiProbes : ToolProfile.Normal,
            Gate=gate && !probesOnly
        };
        try { tools.Check(); }
        catch (DeskError)
        {
            if (effectiveWorkspace==s.Workspace) MarkWorkspaceMoved(s.Workspace,false,root);
            throw;
        }
        return tools;
    }

    private string? ReadUserInstructionsDir()
    {
        try
        {
            var dir=binding.UserInstructionsDir?.Invoke();
            return string.IsNullOrWhiteSpace(dir) ? null : dir.Trim();
        }
        catch { return null; }
    }

    // D-83, R-22, #153. 4-tier priority eviction keeping every tool_call/tool pair closed:
    // Tier 1: superseded earlier read_file of same path, plus bulky find_files / search_text listings;
    // Tier 2: earlier successful read_file, write_file, edit_file, and exit-0 run_command;
    // Tier 3: failed tool outputs and non-zero / timed-out run_command errors;
    // D-84: omitted command outputs keep their ArtifactId.
    // Tier 4 (protected): last 4 tool messages (SkipLast(4)) and pinned dual-chain instructions in system prompt.
    private static Turn Shorten(Job job,Turn turn,List<Line>? steerCandidate=null)
    {
        // D-109. Keep R-25 image omissions when replacing earlier tool results.
        Turn Rebuild()=>job.NextTurn(steerCandidate?.ToArray());
        var allTools=job.Messages.Select((m,i)=>(Message:m,Index:i))
            .Where(x=>x.Message.Role=="tool")
            .ToList();
        if (allTools.Count<=1) return turn;

        void ReplaceToolMessage(int index)
        {
            var msg=job.Messages[index];
            // D-84: an omitted command output keeps its ArtifactId so the model can still read it back.
            var replacement=job.ToolArtifacts.TryGetValue(msg,out var art)
                ? $"（较早的命令输出已省略，共 {art.Lines} 行 / {art.Bytes} 字节，省略 {art.OmittedBytes} 字节，如需查看请用 read_tool_output 读取 {art.ArtifactId}）"
                : Omitted;
            var updated=msg with {Content=replacement};
            if (job.ToolMeta.Remove(msg,out var meta)) job.ToolMeta[updated]=meta;
            if (job.ToolArtifacts.Remove(msg,out var keptArt)) job.ToolArtifacts[updated]=keptArt;
            job.Messages[index]=updated;
            if (steerCandidate!=null) steerCandidate[index]=updated;
        }

        // Track the latest message index per read_file target path to identify superseded reads.
        var latestReadByPath=new Dictionary<string,int>(StringComparer.Ordinal);
        foreach (var item in allTools)
        {
            if (job.ToolMeta.TryGetValue(item.Message,out var meta) &&
                meta.ToolName==ProjectTools.ReadFile && !meta.Failed && !string.IsNullOrEmpty(meta.TargetPath))
            {
                latestReadByPath[meta.TargetPath]=item.Index;
            }
        }

        var tier1=new List<int>();
        var tier2=new List<int>();
        var tier3=new List<int>();
        foreach (var item in allTools.SkipLast(4))
        {
            if (item.Message.Content.Length<=Omitted.Length*4 ||
                item.Message.Content.StartsWith("（较早的",StringComparison.Ordinal)) continue;
            var meta=job.ToolMeta.GetValueOrDefault(item.Message);
            if (meta?.Failed==true)
            {
                tier3.Add(item.Index);
            }
            else if (meta?.ToolName is ProjectTools.Find or ProjectTools.Search ||
                meta?.ToolName==ProjectTools.ReadFile && !string.IsNullOrEmpty(meta.TargetPath) &&
                latestReadByPath.TryGetValue(meta.TargetPath,out var latestIdx) && latestIdx>item.Index)
            {
                tier1.Add(item.Index);
            }
            else
            {
                tier2.Add(item.Index);
            }
        }

        foreach (var bucket in new[]{tier1,tier2,tier3})
        {
            foreach (var index in bucket)
            {
                if (Fits(job,turn)) return turn;
                ReplaceToolMessage(index);
                turn=Rebuild();
            }
        }

        // Fallback when <=4 giant tool outputs still exceed window: keep only the newest tool message intact.
        if (!Fits(job,turn))
        {
            foreach (var item in allTools.TakeLast(Math.Min(4,allTools.Count)).SkipLast(1))
            {
                if (Fits(job,turn)) return turn;
                if (item.Message.Content.Length<=Omitted.Length*4 ||
                    item.Message.Content.StartsWith("（较早的",StringComparison.Ordinal)) continue;
                ReplaceToolMessage(item.Index);
                turn=Rebuild();
            }
        }
        return turn;
    }

    // D-84, #152. Controlled read-only slice lookup for a materialized command output artifact.
    private ToolOutcome ReadCommandArtifact(Job job,ProjectTools project,ToolCall call)
    {
        if (project.ProbesOnly || ProjectTools.Evaluate(project.Mode,ProjectTools.ReadToolOutput,project.ProbesOnly)==ToolPolicy.Deny)
            return new("失败：当前模式不允许读取命令输出产物。","当前模式不允许",Failed:true);
        var args=Contracts.Parse<ProjectTools.ReadToolOutputArgs>(call);
        try
        {
            var (_,fullText)=artifacts.ResolveCommandOutput(job.Session,job.Grant,args.ArtifactId);
            return ProjectTools.FormatToolOutputSlice(args.ArtifactId,fullText,args);
        }
        catch (Exception ex) when (ex is DeskError or IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            var e=ex as DeskError ?? new DeskError("NOT_FOUND");
            var message=e.Code switch
            {
                "CLEANED"=>"失败：该命令输出产物已被存储清理释放（CLEANED），原始正文不再保留。",
                "REVOKED"=>"失败：该命令输出产物已随授权撤回失效（REVOKED）。",
                "READ_ONLY"=>"失败：当前会话只读，无法读取产物（READ_ONLY）。",
                _=>$"失败：无法读取命令输出产物 {args.ArtifactId}（{e.Code}）。"
            };
            return new(message,$"无法读取（{e.Code}）",Failed:true);
        }
    }

    // Returns whether the owner decided something, which renews the step budget.
    private async Task<bool> WorkAsync(Job job,Turn turn,Completion reply)
    {
        var project=job.Project ?? throw new DeskError("DENIED");
        await ReadAsync(job,turn,reply).ConfigureAwait(false);
        var calls=reply.Calls.Select((c,i)=>(Call:c,Key:turn.Step+"/"+i+"/"+c.Id)).Where(c=>ProjectTools.Known(c.Call.Name)).ToArray();
        lock (sync)
        {
            Check(job);
            foreach (var (call,key) in calls)
            {
                log.Append(job.Session,new Note("tool",ProjectTools.Describe(call),job.Id,Step:key,Code:call.Name,Generation:binding.Generation));
                job.PendingTools.Add(key);
            }
        }
        project.Check();
        var token=job.Cancel.Token;
        var decided=false;
        // R-22, D-87. Run contiguous read calls concurrently, preserving exact relative order around writes/commands.
        for (int idx=0;idx<calls.Length;)
        {
            if (ProjectTools.Readers.Contains(calls[idx].Call.Name))
            {
                var start=idx;
                while (idx<calls.Length && ProjectTools.Readers.Contains(calls[idx].Call.Name)) idx++;
                var batch=calls[start..idx];
                lock (sync)
                {
                    Check(job);
                    foreach (var (_,key) in batch)
                        log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
                }
                project.Check();
                var done=await Task.WhenAll(batch.Select(r=>Task.Run(()=>
                {
                    if (r.Call.Name==ProjectTools.ReadToolOutput)
                    {
                        lock (sync) { Check(job); return ReadCommandArtifact(job,project,r.Call); }
                    }
                    return project.Read(r.Call,token);
                },token))).ConfigureAwait(false);
                lock (sync)
                {
                    Check(job);
                    Longe.Agent.Core.RepeatedCallHit? batchHit=null;
                    for (int i=0;i<batch.Length;i++)
                    {
                        // D-108. Close every completed read before reporting the first hit.
                        var hit=Finish(job,batch[i].Call,batch[i].Key,done[i],done[i].Text);
                        batchHit??=hit;
                    }
                    if (batchHit!=null) throw RepeatedCallError(batchHit);
                }
            }
            else
            {
                var (call,key)=calls[idx++];
                var (outcome,asked)=call.Name is ProjectTools.JobOutput or ProjectTools.JobKill
                    ? (await ControlCommandAsync(job,call,key).ConfigureAwait(false),false)
                    : await ChangeAsync(job,project,call,key).ConfigureAwait(false);
                decided|=asked;
                lock (sync)
                {
                    Check(job,false);
                    var hit=Finish(job,call,key,outcome,outcome.Detail);
                    if (hit!=null) throw RepeatedCallError(hit);
                }
            }
        }
        return decided;
    }

    private Longe.Agent.Core.RepeatedCallHit? Finish(Job job,ToolCall call,string key,ToolOutcome outcome,string? detail)
    {
        if (!job.PendingTools.Contains(key)) throw new DeskError("CALL_MISMATCH");
        var modelText=outcome.Text;
        var brief=outcome.Brief;
        ArtifactRef[]? noteArtifacts=null;
        ArtifactRef? storedArtifact=null;
        if (call.Name==ProjectTools.Run && outcome.Truncated && !string.IsNullOrEmpty(outcome.FullCapture))
        {
            // The command has already run: failing to store its full output must never leave the call
            // without a result or end the task (D-84). Fall back to the inline view and say so.
            ArtifactRef? art=null;
            var storagePaused=false;
            var storeFailed=false;
            try
            {
                (art,storagePaused)=artifacts.MaterializeCommandOutput(
                    job.Session,job.Grant,key,ProjectTools.Describe(call),outcome.FullCapture,
                    outcome.DroppedBeyondCapBytes,outcome.InlineOmittedBytes,binding.Space);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeskError or System.Text.Json.JsonException)
            {
                storeFailed=true;
            }
            if (art!=null)
            {
                job.Artifacts.Add(art);
                storedArtifact=art;
                noteArtifacts=[art];
                var capNote=outcome.DroppedBeyondCapBytes>0
                    ? $"（超过 4 MiB 上限额外丢弃 {outcome.DroppedBeyondCapBytes} 字节）"
                    : "";
                modelText+=$"\n[完整输出已落盘 · 产物={art.ArtifactId} · 共 {art.Lines} 行 / {art.Bytes} 字节 · 省略 {art.OmittedBytes} 字节{capNote} · 可用 read_tool_output 按行或正则读取]";
                brief+=" · 已截断";
            }
            else if (storagePaused)
            {
                modelText+="\n[本机存储已暂停保护，完整输出未落盘，仅保留 32 KiB 内联片段]";
                brief+=" · 存储已暂停，未落盘";
            }
            else if (storeFailed)
            {
                modelText+="\n[完整输出未能落盘，仅保留 32 KiB 内联片段]";
                brief+=" · 未能落盘";
            }
        }
        log.Append(job.Session,new Note("toolResult",brief,job.Id,Step:key,
            Code:outcome.Failed ? "TOOL_FAILED" : null,Generation:binding.Generation,Artifacts:noteArtifacts));
        // R-51, R-52 (#225). Only closed waypoint + honest receipt mark; never tool name, args, path or output.
        binding.Trace.Mark(job.RearviewId,
            ProjectTools.Readers.Contains(call.Name) || WebTools.Known(call.Name) ? "tool_read" : "tool_write",
            outcome.Failed ? RearviewMark.Failed : RearviewMark.Ok);
        job.PendingTools.Remove(key);
        Keep(job,key,detail);
        string? targetPath=null;
        if (call.Name==ProjectTools.ReadFile)
        {
            try { targetPath=Contracts.Parse<ProjectTools.ReadArgs>(call).Path.Trim(); }
            catch { }
        }
        var line=new Line("tool",modelText,Correlation:call.Id);
        job.ToolMeta[line]=new ToolMessageMeta(call.Name,targetPath,outcome.Failed,++job.ToolSeq);
        if (storedArtifact!=null) job.ToolArtifacts[line]=storedArtifact;
        job.Messages.Add(line);
        ObserveGateTool(job,call,outcome);
        // R-9, D-108 (#273): hash output without volatile elapsed-seconds prefix from brief.
        var outputForHash=call.Name==ProjectTools.Run
            ? (outcome.Brief.StartsWith("超过 ",StringComparison.Ordinal) ? "timeout\0" : "")+(outcome.FullCapture ?? outcome.Detail ?? "")
            : outcome.Text;
        return job.RepeatedCalls.Observe(key,call.Name,call.Arguments,!outcome.Failed,outcome.ExitCode,outputForHash);
    }

    private enum BoundaryOutcomeKind { Pending, Applied, Refused, RetryForApproval }
    private readonly record struct BoundaryOutcome(BoundaryOutcomeKind Kind,ToolOutcome? Result=null);
    private const int MaxBoundaryRetries=8;

    private async Task<(ToolOutcome,bool)> ChangeAsync(Job job,ProjectTools project,ToolCall call,string key)
    {
        var token=job.Cancel.Token;
        var asked=false;
        for (int retries=0;retries<MaxBoundaryRetries;retries++)
        {
            AccessMode liveMode;
            ProjectAction action;
            try
            {
                lock (sync)
                {
                    Check(job);
                    liveMode=project.Mode;
                }
                project.Check();
                if (ProjectTools.Evaluate(liveMode,call.Name)==ToolPolicy.Deny)
                    return (new("失败：当前为计划模式，不能修改文件或运行命令。请保持只读规划或请用户调整访问权限。",
                        "计划模式，未执行",Failed:true),asked);
                // R-22. A fifth background task cannot run even if approved. Do not spend a
                // one-use exception request or prompt the user for an impossible action.
                if (call.Name==ProjectTools.Run && Contracts.Parse<ProjectTools.RunArgs>(call).RunInBackground &&
                    job.Commands.Count>=BackgroundLimit)
                    return (CommandFailure("本轮最多启动四条后台命令。当前不能再启动。"),asked);
                action=project.Prepare(call,liveMode);
                // R-48, D-148 (#418, #456). 六辔 Agent never runs a recognised irreversible action mid-turn;
                // it records it on the ledger so cell 11 can verify conditions + user authorization (or trusted override).
                if (liupeiSwitches.IrreversibleSplit && project.Gate && call.Name==ProjectTools.Run && job.Gate!=null &&
                    Irreversible(action.Command ?? "",WorkspaceAudit.Branch(project.Root)) is { } what)
                {
                    var runCwd=Contracts.Parse<ProjectTools.RunArgs>(call).Workdir;
                    lock (sync)
                    {
                        Check(job);
                        RegisterIrreversibleFromCommand(job,what,action.Command ?? "",runCwd);
                    }
                    return (new($"已登记收不回的动作（{what}：`{action.Command}`），当前尚未执行。程序将在收尾核账、确认条件齐且有用户明确准许后于第 11 格统一放行并核对，或交由用户在受信界面决定；请勿重复调用，直接收尾即可。",
                        "收不回的动作，待第 11 格核验",Failed:true),asked);
                }
            }
            catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException)
            { return (ProjectTools.Refused(e),asked); }

            if (!asked && ProjectTools.NeedsApproval(liveMode,call.Name))
            {
                Decision? decision=null;
                ToolOutcome? immediateRefusal=null;
                lock (sync)
                {
                    Check(job);
                    liveMode=project.Mode;
                    if (ProjectTools.Evaluate(liveMode,call.Name)==ToolPolicy.Deny)
                        immediateRefusal=new("失败：当前为计划模式，不能修改文件或运行命令。请保持只读规划或请用户调整访问权限。",
                            "计划模式，未执行",Failed:true);
                    else if (!project.AllowsAction(liveMode,action))
                        immediateRefusal=new("失败：这个路径在项目目录之外，当前访问模式不允许。",
                            "路径超出项目目录，未执行",Failed:true);
                    else if (ProjectTools.NeedsApproval(liveMode,call.Name))
                    {
                        var until=Now+Dialogue.Patience;
                        // The identity covers the exact change, the version it replaces and this grant.
                        var grantId=Wire.Digest(new ActionGrantIdPayload(job.Id,key,action,job.Grant.Revision,until));
                        var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,
                            job.Snapshot,grantId,action.Tool,job.Step,call.Id,null,action.Tool,
                            job.Snapshot.RuntimeVersion,Contracts.ToolSchemaDigest(action.Tool),null,until);
                        decision=new(grantId,"action",action.Subject,null,until,provenance:provenance,action:action);
                        Move(job,JobSignal.Prompt,"actionReview",action.Subject,provenance:provenance);
                        job.Pending=decision;
                    }
                }
                if (immediateRefusal!=null) return (immediateRefusal,asked);
                if (decision!=null)
                {
                    var outcome=await decision.Answer.Task.WaitAsync(decision.Until-Now,time,token).ConfigureAwait(false);
                    asked=true;
                    if (outcome.Course!=Course.Approved)
                    {
                        var reason=string.IsNullOrEmpty(outcome.Text) ? "用户拒绝了这次操作，没有执行。" : outcome.Text;
                        var brief=string.IsNullOrEmpty(outcome.Text) ? "用户已拒绝，未执行" : "权限已收紧，未执行";
                        return (new(reason,brief,Failed:true),true);
                    }
                }
            }

            var boundary=new BoundaryOutcome(BoundaryOutcomeKind.Pending);
            // R-7, D-45. The last check (including live access mode), the durable start and the effect share one boundary.
            async Task<bool> Begin(Action effect)
            {
                await binding.AtBoundary(()=>
                {
                    lock (sync)
                    {
                        Check(job);
                        project.Check();
                        var nowMode=project.Mode;
                        if (ProjectTools.Evaluate(nowMode,action.Tool)==ToolPolicy.Deny)
                        {
                            boundary=new(BoundaryOutcomeKind.Refused,new("失败：访问权限已改为计划模式，未执行这次操作。","计划模式，未执行",Failed:true));
                            return;
                        }
                        if (!project.AllowsAction(nowMode,action))
                        {
                            boundary=new(BoundaryOutcomeKind.Refused,action.EscalationReason!=null && nowMode==AccessMode.Full
                                ? CommandFailure("访问权限已改变，单次放宽申请已取消。")
                                : action.Tool==ProjectTools.Run
                                ? CommandFailure("工作目录或命令环境在核对后发生了变化，未执行。")
                                : CommandFailure("这个路径在项目目录之外，当前访问模式不允许。"));
                            return;
                        }
                        if (!asked && ProjectTools.NeedsApproval(nowMode,action.Tool))
                        {
                            boundary=new(BoundaryOutcomeKind.RetryForApproval);
                            return;
                        }
                        if (!binding.Space.AllowsChange)
                        {
                            boundary=new(BoundaryOutcomeKind.Refused,new("失败：本机存储已暂停保护，没有执行这次操作。","存储已暂停保护，未执行",Failed:true));
                            return;
                        }
                        log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
                        // Record entry into the boundary separately from success. A failed spawn
                        // is a tool failure, not a missing or rejected authorization.
                        boundary=new(BoundaryOutcomeKind.Applied);
                        effect();
                    }
                },token).ConfigureAwait(false);
                return boundary.Kind==BoundaryOutcomeKind.Applied;
            }

            if (action.Tool==ProjectTools.Run)
            {
                var (runOutcome,answered)=await RunProjectCommandAsync(job,project,action,key,call,asked,Begin).ConfigureAwait(false);
                asked|=answered;
                switch (boundary.Kind)
                {
                    case BoundaryOutcomeKind.Refused: return (boundary.Result!,asked);
                    case BoundaryOutcomeKind.RetryForApproval: continue;
                    case BoundaryOutcomeKind.Applied: return (runOutcome ?? throw new DeskError("DENIED"),asked);
                    default: throw new DeskError("DENIED");
                }
            }
            await Begin(()=>boundary=new(BoundaryOutcomeKind.Applied,project.Apply(action))).ConfigureAwait(false);
            switch (boundary.Kind)
            {
                case BoundaryOutcomeKind.Refused: return (boundary.Result!,asked);
                case BoundaryOutcomeKind.RetryForApproval: continue;
                case BoundaryOutcomeKind.Applied: return (boundary.Result ?? throw new DeskError("DENIED"),asked);
                default: throw new DeskError("DENIED");
            }
        }
        return (new("失败：访问权限连续切换，未能稳定执行本次操作。","权限连续变化，未执行",Failed:true),asked);
    }
}
