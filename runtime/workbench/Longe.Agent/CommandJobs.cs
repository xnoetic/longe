using System.ComponentModel;
using Longe.Agent.Core;

namespace Longe.Agent;

internal sealed record BackgroundInput(string Session, string Task, string? ResourceId=null);

// S-9, S-41, R-3/R-22, #61. The tool request ends when a background handle is returned.
// The running command has its own durable resource, supervisor and terminal evidence.
public sealed partial class AgentDesk
{
    private const int BackgroundLimit = 4;
    private sealed class BackgroundCommand(string id, string command, CommandRun run, DateTimeOffset started)
    {
        internal readonly string Id = id;
        internal readonly string Command = command;
        internal readonly CommandRun Run = run;
        internal readonly DateTimeOffset Started = started;
        internal Task Settlement = Task.CompletedTask;
        internal string Status = "运行中";
        internal string ArtifactNotice = "";
        internal string OutputNotice => (Run.DroppedBytes>0 ? $" · 已达 4 MiB 上限，另有 {Run.DroppedBytes} 字节未保留" : "") + ArtifactNotice;
    }

    private bool CanDetach(Job job, bool explicitlyRequested, bool continued)
    {
        var s=job.Session;
        return CommandPolicy.Background(
            active.TryGetValue(s.Id,out var current) && ReferenceEquals(current,job) && s.Task==job.Id &&
                View(s).Grant.Revision==job.Grant.Revision && job.Project is {Profile:ToolProfile.Normal, Mode:not AccessMode.Plan},
            !closed && s.Phase==JobState.Running && !job.Cancel.IsCancellationRequested,
            binding.Space.AllowsChange,job.Commands.Count<BackgroundLimit,explicitlyRequested,continued);
    }

    private static ToolOutcome CommandFailure(string message) => new("失败："+message,message,Failed:true);

    private async Task<(ToolOutcome? Result,bool Asked)> RunProjectCommandAsync(Job job,ProjectTools project,
        ProjectAction action,string key,ToolCall call,bool asked,Func<Action,Task<bool>> begin)
    {
        var spec = action.Execution ?? throw new DeskError("DENIED");
        var token = job.Cancel.Token;
        if (TestGateCommandHook != null && job.Gate != null &&
            TestGateCommandHook(action.Command ?? "", spec.Workdir, token) is { } hookedTask)
        {
            if (!await begin(() => { }).ConfigureAwait(false)) return (null, asked);
            var hooked = await hookedTask.ConfigureAwait(false);
            return (hooked, asked);
        }
        CommandRun? run = null;
        string? detached = null;
        try
        {
            if (!await begin(() =>
            {
                // This callback shares the final grant, generation, directory and storage check with
                // the actual spawn. The match was consumed by PrepareCommand before the review.
                var scope = CommandPolicy.Decide(ProjectTools.AccessMeta(project.Mode).Code,
                    CommandSandbox.Available,action.EscalationReason!=null,action.MatchedFailure,asked);
                if (scope is CommandScope.Denied or CommandScope.Review)
                    throw new ToolRefusal("当前权限不能启动这条命令。");
                if (spec.Background && !CanDetach(job,true,false))
                    throw new ToolRefusal("本轮最多启动四条后台命令。当前不能再启动。");
                var reason = action.EscalationReason is { } why ? "。放宽理由："+why : "";
                log.Append(job.Session,new Note("commandScope",CommandRuntime.Label(scope)+reason,job.Id,
                    Step:key,Code:scope.ToString(),Generation:binding.Generation));
                var spawnToken = spec.Background ? job.CommandCancel.Token : token;
                run = CommandRun.Start(spec,scope,spawnToken);
                if (spec.Background) detached = DetachCommand(job,run,action.Command!);
            }).ConfigureAwait(false)) return (null,asked);
            if (run == null) throw new DeskError("DENIED");
            if (detached == null)
            {
                try { await run.Result.WaitAsync(TimeSpan.FromSeconds(spec.Seconds),token).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    if (run.Pause())
                    {
                        var choice = await AskToContinueAsync(job,run,action,call,key).ConfigureAwait(false);
                        asked |= choice.Asked;
                        detached = choice.Resource;
                    }
                    if (detached == null) await run.StopAsync(timedOut:true).ConfigureAwait(false);
                }
            }
            token.ThrowIfCancellationRequested();
            if (detached != null)
                return (new($"已转入本轮后台，resourceId={detached}。用 job_output 读取输出、job_kill 停止。回合结束自动停止。",
                    "已在后台启动 · "+detached[..8]),asked);
            var outcome = await run.Result.ConfigureAwait(false);
            if (run.PossibleDenial) project.MarkRestrictedFailure(spec);
            return (outcome,asked);
        }
        catch (Exception e) when (e is ToolRefusal or Win32Exception)
        {
            return (CommandFailure(CommandRuntime.StartError(e)),asked);
        }
        finally
        {
            if (run != null && detached == null) await run.StopAsync().ConfigureAwait(false);
        }
    }

    // Timeout is not consent. Pause the same process group first. Changing the session's mode
    // cannot answer this question, and resumption never changes the sandbox it was born with.
    private async Task<(bool Asked,string? Resource)> AskToContinueAsync(Job job,CommandRun run,
        ProjectAction action,ToolCall call,string key)
    {
        Decision decision;
        lock (sync)
        {
            Check(job);
            if (!CanDetach(job,false,true) || run.Result.IsCompleted) return (false,null);
            var until = Now + Dialogue.Patience;
            var follow = action with { ContinueInBackground=true, RunningScope=run.Scope,
                Subject="前台已超时，是否继续在后台跑？" };
            var grantId=Wire.Digest(new ActionGrantIdPayload(job.Id,key,follow,job.Grant.Revision,until));
            var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,
                job.Snapshot,grantId,action.Tool,job.Step,call.Id,null,action.Tool,
                job.Snapshot.RuntimeVersion,Contracts.ToolSchemaDigest(action.Tool),null,until);
            decision=new(grantId,"action",follow.Subject,null,until,provenance:provenance,action:follow);
            Move(job,JobSignal.Prompt,"actionReview",follow.Subject,provenance:provenance);
            job.Pending=decision;
        }
        Outcome answer;
        try { answer=await decision.Answer.Task.WaitAsync(decision.Until-Now,time,job.Cancel.Token).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            lock (sync)
            {
                if (job.Pending==decision && decision.State==GrantState.Pending)
                {
                    decision.ExpireGrant();
                    job.Pending=null;
                    Move(job,JobSignal.Resume,"actionDenied","等待已超时，结束命令。",provenance:decision.Provenance);
                }
            }
            return (true,null);
        }
        if (answer.Course!=Course.Approved) return (true,null);
        string? resource=null;
        await binding.AtBoundary(()=>
        {
            lock (sync)
            {
                Check(job);
                job.Project!.Check();
                if (CanDetach(job,false,true) && job.Project.AllowsAction(job.Project.Mode,action) && run.Resume())
                    resource=DetachCommand(job,run,action.Command!);
            }
        },job.Cancel.Token).ConfigureAwait(false);
        return (true,resource);
    }

    private string DetachCommand(Job job,CommandRun run,string command)
    {
        var id=Wire.Id();
        var background=new BackgroundCommand(id,command,run,Now);
        log.Append(job.Session,new Note("commandBackground",command,job.Id,Step:id,
            Code:run.Scope.ToString(),Generation:binding.Generation));
        job.Commands.Add(id,background);
        run.BoundLifetime();
        background.Settlement=SettleCommandAsync(job,background);
        return id;
    }

    private async Task SettleCommandAsync(Job job,BackgroundCommand entry)
    {
        var result=await entry.Run.Result.ConfigureAwait(false);
        lock (sync)
        {
            var run=entry.Run;
            entry.Status=run.Unknown ? "结果未知" : run.Stopped ? "已停止" :
                result.Failed ? "失败" + run.DenialNotice : "已完成";
            if (job.Session.ReadOnly) return;
            ArtifactRef[]? refs=null;
            var brief=result.Brief;
            if (run.PossibleDenial) job.Project!.MarkRestrictedFailure(run.Spec);
            if (result.Truncated) entry.ArtifactNotice=binding.Space.AllowsChange ? " · 输出未落盘" : " · 存储已暂停，输出未落盘";
            if (result.FullCapture is {Length:>0} full && !job.Cancel.IsCancellationRequested &&
                job.Grant.Revision==View(job.Session).Grant.Revision && binding.Space.AllowsChange)
            {
                try
                {
                    var (art,paused) = artifacts.MaterializeCommandOutput(job.Session,job.Grant,entry.Id,"后台命令",full,
                        result.DroppedBeyondCapBytes,result.InlineOmittedBytes,binding.Space);
                    if (art!=null) { refs=[art];job.Artifacts.Add(art);entry.ArtifactNotice=""; }
                    else if (paused) entry.ArtifactNotice=" · 存储已暂停，输出未落盘";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeskError or System.Text.Json.JsonException)
                { entry.ArtifactNotice=" · 输出未能落盘"; }
            }
            var code=run.Unknown ? "UNKNOWN" : run.Stopped ? "STOPPED" : result.Failed ? "FAILED" : "EXITED";
            log.Append(job.Session,new Note("commandEnd",brief+entry.OutputNotice,job.Id,Step:entry.Id,Code:code,
                Generation:binding.Generation,Artifacts:refs,CommandCursor:run.Cursor));
        }
    }

    private readonly Dictionary<string,BackgroundCommand> preservedCommandsAfterRevoke=new(StringComparer.Ordinal);

    private async Task DrainCommandsAsync(Job job)
    {
        BackgroundCommand[] all;
        bool preserve;
        lock (sync)
        {
            all=job.Commands.Values.ToArray();
            preserve=job.PreserveRunningCommandsOnStop;
            if (preserve)
            {
                foreach (var entry in all)
                {
                    if (!entry.Run.Result.IsCompleted)
                        preservedCommandsAfterRevoke[entry.Id]=entry;
                }
            }
        }
        if (preserve)
        {
            // M18 #427: Revoking a remote device stops its turn without force-killing already-started commands;
            // running commands are preserved in preservedCommandsAfterRevoke for the owner to inspect & stop manually.
            return;
        }
        try { job.CommandCancel.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var entry in all) _=entry.Run.StopAsync();
        foreach (var entry in all)
        {
            try { await entry.Settlement.ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                lock (sync) job.Session.MarkBroken();
            }
        }
    }

    private async Task<ToolOutcome> ControlCommandAsync(Job job,ToolCall call,string key)
    {
        var args=Contracts.Parse<ProjectTools.JobArgs>(call);
        BackgroundCommand entry;
        lock (sync)
        {
            Check(job);
            var project=job.Project!;
            if (project.Profile!=ToolProfile.Normal || project.Mode==AccessMode.Plan ||
                !job.Commands.TryGetValue(args.ResourceId,out var found)) return CommandFailure("当前回合没有可用的这条后台命令。");
            entry=found;
            log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
            if (call.Name==ProjectTools.JobOutput)
            {
                try
                {
                    var (text,cursor,more)=entry.Run.ReadFrom(args.Cursor);
                    var status=$"{entry.Status} · cursor={cursor}"+(more ? " · 还有输出" : "")+entry.OutputNotice;
                    if (job.Session.Resources.GetValueOrDefault(entry.Id)?.Artifacts?.FirstOrDefault() is { } artifact)
                        status+=" · 产物="+artifact.ArtifactId;
                    return new(status+"\n"+text,status,text);
                }
                catch (ToolRefusal e) { return CommandFailure(e.Message); }
            }
        }
        await entry.Run.StopAsync().ConfigureAwait(false);
        await entry.Settlement.ConfigureAwait(false);
        return new(entry.Status,entry.Status,Failed:entry.Run.Unknown);
    }

    private object BackgroundList(BackgroundInput input, bool stop)
    {
        if (!active.TryGetValue(input.Session,out var job) || job.Id!=input.Task) throw new DeskError("STALE");
        Check(job,false);
        if (stop)
        {
            if (input.ResourceId==null || !job.Commands.TryGetValue(input.ResourceId,out var entry)) throw new DeskError("STALE");
            if (!entry.Run.Result.IsCompleted) { entry.Status="正在停止"; _=entry.Run.StopAsync(); }
        }
        return new BackgroundListView(job.Commands.Values.Select(c=>new BackgroundCommandView(c.Id,c.Command,c.Started,
            c.Status,CommandRuntime.Label(c.Run.Scope),!c.Run.Result.IsCompleted)).ToArray());
    }
}
