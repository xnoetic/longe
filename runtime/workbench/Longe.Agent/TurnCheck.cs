using System.Globalization;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// T-94..T-98, D-89 (#151, #175, #177, #178, #180).
// Pure decision core mirrored 1-to-1 by formal/Formal/TurnCheck.lean (950 exhaustive vectors, #419 work order included).
internal enum ShellWrapKind { Clean, OrElse, Semicolon, UnguardedPipe, Background, NarrowedArgs }
internal enum TurnCheckTone { Danger, Warning, Neutral, None }
internal enum TurnCheckKind
{
    OutOfScopeHit,
    PostWriteFailed,
    CommandFailed,
    UnverifiedAfterWrite,
    PlanVerifyMissing,
    PostWriteZero,
    CommandZero,
    ReadOnly
}

internal static class TurnCheckDecisions
{
    internal static bool IsCleanShell(ShellWrapKind wrap)=>wrap==ShellWrapKind.Clean;

    internal static bool VerifySatisfied(bool hasWrites,bool afterLastWrite,bool exitZero,ShellWrapKind wrap)=>
        exitZero && IsCleanShell(wrap) && (!hasWrites || afterLastWrite);

    internal static (TurnCheckKind Kind,TurnCheckTone Tone) Classify(
        bool hasWrites,bool outOfScopeHit,bool postWriteFailed,bool hasPostWriteCmd,
        bool missingPlanVerify,bool anyCmdFailed,bool hasAnyCmd)
    {
        if (outOfScopeHit) return (TurnCheckKind.OutOfScopeHit,TurnCheckTone.Danger);
        if (hasWrites && postWriteFailed) return (TurnCheckKind.PostWriteFailed,TurnCheckTone.Danger);
        if (!hasWrites && anyCmdFailed) return (TurnCheckKind.CommandFailed,TurnCheckTone.Danger);
        if (hasWrites && !hasPostWriteCmd) return (TurnCheckKind.UnverifiedAfterWrite,TurnCheckTone.Warning);
        if (missingPlanVerify) return (TurnCheckKind.PlanVerifyMissing,TurnCheckTone.Warning);
        if (hasWrites && hasPostWriteCmd) return (TurnCheckKind.PostWriteZero,TurnCheckTone.Neutral);
        if (!hasWrites && hasAnyCmd) return (TurnCheckKind.CommandZero,TurnCheckTone.Neutral);
        return (TurnCheckKind.ReadOnly,TurnCheckTone.None);
    }

    // R-27, S-108 (#419). At most one structured work order before a turn bound to a frozen plan ends,
    // and only for a gap in that plan's verification.
    internal static bool WorkOrder(bool hasActivePlan,bool missingVerify,bool postWriteFailed,int orders,
        bool denied,bool stopped,bool planMode,bool exhausted,bool noSandbox)=>
        hasActivePlan && (missingVerify || postWriteFailed) && orders==0 &&
        !denied && !stopped && !planMode && !exhausted && !noSandbox;
}

internal sealed record TurnCheckFile(
    string Path,
    bool Created,
    int Added,
    int Removed,
    long Seq,
    string LastCall,
    bool OutOfPlan=false,
    bool OutOfScopeHit=false,
    bool Unregistered=false,
    bool OutsideProject=false,
    string? Attribution=null,
    string? AttributionNote=null);

internal sealed record TurnCheckCommand(
    string Command,
    int? ExitCode,
    bool TimedOut,
    bool Interrupted,
    bool Failed,
    string Duration,
    bool AfterLastWrite,
    long Seq,
    string StepKey,
    bool HostVerified=false);

internal sealed record TurnCheckVariantCommand(string Planned,string Executed,string Reason);

internal sealed record TurnCheckCriterion(
    string Text,
    string Mode,
    string? VerifyCommand,
    string EvidenceKind,
    string EvidenceLabel);

internal sealed record TurnCheckFailure(long Seq,string StepKey,string Tool,string Text,string Detail);
internal sealed record TurnCheckDenied(long Seq,string? StepKey,string Text);

internal sealed record DeliveryMetricsSummary(
    int PlannedTurns,
    int AmendedPlans,
    int TotalModifiedFiles,
    int OutOfPlanFiles,
    int OutOfScopeHits,
    int UnregisteredWrites,
    int JustifiedDeviations,
    int VerifyFailThenRetryCount,
    int ColdReviewTotal,
    int ColdReviewBroughtToFix,
    int ColdReviewDismissed,
    int ColdReviewOpen);

internal sealed record TurnCheckSummary(
    string Task,
    int TurnNumber,
    long AcceptedSeq,
    long BoundarySeq,
    JobState Phase,
    string ChangeLabel,
    string StatusKind,
    string StatusTone,
    string StatusLabel,
    int ReadCount,
    int TotalAdded,
    int TotalRemoved,
    int? LastWriteStep,
    string? LastWritePath,
    bool HasCommandWarning,
    TurnCheckFile[] Files,
    TurnCheckCommand[] Commands,
    TurnCheckFailure[] FailedTools,
    TurnCheckDenied[] DeniedActions,
    int IncompleteTodoCount,
    string[] IncompleteTodos,
    long? PlanSeq=null,
    int OutOfPlanCount=0,
    string[]? MissingVerifyCommands=null,
    string? SkillFactNote=null,
    int OutOfScopeHitCount=0,
    int UnregisteredWriteCount=0,
    bool? WorkspaceGitAvailable=null,
    string[]? FailedVerifyCommands=null,
    TurnCheckVariantCommand[]? VariantVerifyCommands=null,
    TurnCheckCriterion[]? CriteriaChecks=null,
    string[]? PlanVerifyCommands=null,
    long? SupersedesPlanSeq=null,
    string ColdReviewStatus="none",
    bool AnnouncedNotDone=false,
    string? AnnouncedAction=null);

internal static partial class TurnCheck
{
    // R-27, S-108 (#419). The work order lists facts only: the frozen commands not yet run cleanly after the
    // last write, the latest failure or the reason a run did not count, the files outside the plan, and the exits.
    internal static string WorkOrderText(TurnCheckSummary c)
    {
        var text=new System.Text.StringBuilder("宿主核对计划契约：这一轮还不能算完，先处理下面几项。本回合只打回这一次。\n");
        var missing=c.MissingVerifyCommands ?? [];
        var step=c.LastWriteStep is int n ? $"（末次写入是第 {n.ToString(CultureInfo.InvariantCulture)} 步）" : "";
        if (missing.Length>0)
        {
            text.Append("① 末次写入之后还没按原写法跑通的冻结验证命令").Append(step).Append('：');
            foreach (var m in missing) text.Append("\n- `").Append(m).Append('`');
            text.Append('\n');
        }
        var failed=c.FailedVerifyCommands ?? [];
        var variants=c.VariantVerifyCommands ?? [];
        if (failed.Length>0 || variants.Length>0)
        {
            text.Append("② 最近一次没算数的运行：");
            foreach (var f in failed)
            {
                var ran=c.Commands.LastOrDefault(x=>x.Failed && ProjectPlan.ClassifyCommand(x.Command,f).Matched);
                text.Append("\n- `").Append(f).Append("` 失败").Append(ran?.ExitCode is int code
                    ? "，退出码 "+code.ToString(CultureInfo.InvariantCulture) : ran?.TimedOut==true ? "，超时" : "");
            }
            foreach (var v in variants) text.Append("\n- `").Append(v.Executed).Append("` 不算数：").Append(v.Reason);
            text.Append('\n');
        }
        var outside=c.Files.Where(f=>f.OutOfPlan || f.OutOfScopeHit).Select(f=>f.Path).ToArray();
        if (outside.Length>0) text.Append("③ 碰到的计划外或不碰范围里的文件：").AppendJoin("、",outside).Append('\n');
        text.Append("④ 请补跑或修好；确实做不到的，说明原因（缺权限、缺环境，或要用 amend_plan 修订计划），不要只说已完成。");
        return text.ToString();
    }

    private enum ToolExecutionPhase { Registered, Started, Succeeded, Failed, Interrupted }

    private sealed class ToolRecord(long seq,string stepKey,int? stepNumber,string tool,string text)
    {
        public long Seq { get; } = seq;
        public string StepKey { get; } = stepKey;
        public int? StepNumber { get; } = stepNumber;
        public string Tool { get; } = tool;
        public string Text { get; } = text;
        public ToolExecutionPhase Phase { get; private set; } = ToolExecutionPhase.Registered;
        public long? StartedSeq { get; private set; }
        public long? ResultSeq { get; private set; }
        public string ResultText { get; private set; } = "";
        public bool Failed => Phase is ToolExecutionPhase.Failed or ToolExecutionPhase.Interrupted;
        public bool Interrupted => Phase == ToolExecutionPhase.Interrupted;
        public string? InterruptedCode { get; private set; }

        private bool IsTerminal => Phase is ToolExecutionPhase.Succeeded or ToolExecutionPhase.Failed or ToolExecutionPhase.Interrupted;

        public void MarkStarted(long seq)
        {
            if (Phase == ToolExecutionPhase.Registered)
            {
                Phase = ToolExecutionPhase.Started;
                StartedSeq = seq;
            }
        }

        public void MarkResult(long seq,string text,bool failed)
        {
            if (IsTerminal) return;
            Phase = failed ? ToolExecutionPhase.Failed : ToolExecutionPhase.Succeeded;
            ResultSeq = seq;
            ResultText = text;
        }

        public void MarkInterrupted(long? seq,string text,string? code)
        {
            if (IsTerminal) return;
            Phase = ToolExecutionPhase.Interrupted;
            if (seq != null) ResultSeq = seq;
            ResultText = text;
            InterruptedCode = code;
        }
    }

    private sealed class DenialRecord(long seq,string text)
    {
        public long Seq { get; } = seq;
        public string Text { get; } = text;
        public string? StepKey { get; set; }
    }

    private sealed class TurnAccumulator(string task,int turnNumber,long acceptedSeq,bool isLiupei,ProjectPlanRecord? plan=null,string? skillId=null)
    {
        public string Task { get; } = task;
        public int TurnNumber { get; } = turnNumber;
        public long AcceptedSeq { get; } = acceptedSeq;
        public bool IsLiupei { get; } = isLiupei;
        public ProjectPlanRecord? Plan { get; set; } = plan;
        public string? SkillId { get; } = skillId;
        public long? BoundarySeq { get; set; }
        public JobState? EndPhase { get; set; }
        public List<ToolRecord> Tools { get; } = [];
        public Dictionary<string,ToolRecord> ToolsByStep { get; } = new(StringComparer.Ordinal);
        public List<DenialRecord> Denials { get; } = [];
        public TodoItem[]? LatestTodos { get; set; }
        public WorkspaceDiffSummary? WorkspaceDiff { get; set; }
        public List<(long Seq,string StepKey,HostVerifyRecord Record)> HostVerifies { get; } = [];
        public Dictionary<string,(string Kind,string? Note)> Attributions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string,ColdReviewRunStatus> ColdReviews { get; } = new(StringComparer.Ordinal);
        public string? LatestColdReviewId { get; set; }
        public string ColdReviewStatus { get; set; } = "none";
        public string? LatestColdReviewModel { get; set; }
        public int PlanAmendments { get; set; }
        public bool AnnouncedNotDone { get; set; }
        public string? AnnouncedAction { get; set; }
    }

    private sealed class FileAccumulator(string path,long seq,string lastCall)
    {
        public string Path { get; } = path;
        public bool Created { get; set; }
        public int Added { get; set; }
        public int Removed { get; set; }
        public long Seq { get; set; } = seq;
        public string LastCall { get; set; } = lastCall;
    }

    [GeneratedRegex(@"\+(\d+)\s*[−-](\d+)",RegexOptions.CultureInvariant)]
    private static partial Regex DiffCountsRegex();

    [GeneratedRegex(@"^退出码\s+(-?\d+)",RegexOptions.CultureInvariant)]
    private static partial Regex ExitCodeRegex();

    internal static TurnCheckSummary[] Project(Conversation conversation,bool orphan=false,string? projectRoot=null,string? activeColdReviewId=null,bool includeRunning=false,long? throughSeq=null,
        string? provisional=null)
    {
        var turns=new List<TurnAccumulator>();
        var byTask=new Dictionary<string,TurnAccumulator>(StringComparer.Ordinal);
        foreach (var entry in conversation.Events)
        {
            if (throughSeq.HasValue && entry.Seq > throughSeq.Value) break;
            var item=entry.Item;
            if (item.Kind=="accepted" && !string.IsNullOrEmpty(item.Task))
            {
                // T-98: only tasks explicitly admitted with a plan (initial or continuePlanSeq) are checked against it.
                var acc=new TurnAccumulator(item.Task,turns.Count+1,entry.Seq,
                    // R-49 (#418). A 六辔 Agent turn with a work ledger gets the same checklist inside its delivery card.
                    string.Equals(item.Executor,"liupei",StringComparison.Ordinal) && item.LiupeiJob==null,item.ProjectPlan,item.Skill?.Id);
                turns.Add(acc);
                byTask[item.Task]=acc;
                continue;
            }

            if (item.Kind=="deviationAttribution" && item.Deviation is { } dev &&
                byTask.TryGetValue(dev.Task,out var devTurn))
            {
                devTurn.Attributions[ProjectPlan.NormalizeRelPath(dev.Path)]=(dev.Kind,dev.Note);
                continue;
            }

            if (string.IsNullOrEmpty(item.Task) || !byTask.TryGetValue(item.Task,out var turn))
                continue;

            if (item.Kind=="projectPlanAmended" && item.ProjectPlan is { } amended)
            {
                turn.Plan=amended;
                turn.PlanAmendments++;
                continue;
            }
            if (item.Kind=="workspaceDiff" && item.WorkspaceDiff is { } wdiff)
            {
                turn.WorkspaceDiff=wdiff;
                continue;
            }
            if (item.Kind=="hostVerifyResult" && item.HostVerify is { } hv)
            {
                turn.HostVerifies.Add((entry.Seq,item.Step ?? $"hostverify/{entry.Seq}",hv));
                continue;
            }
            if (item.Kind=="coldReviewIntent")
            {
                var crId=string.IsNullOrEmpty(item.Code) ? $"intent/{entry.Seq}" : item.Code;
                if (!turn.ColdReviews.ContainsKey(crId))
                    turn.ColdReviews[crId]=ColdReviewRunStatus.Running;
                turn.LatestColdReviewId=crId;
                turn.LatestColdReviewModel=item.Options?.Label ?? item.Model ?? turn.LatestColdReviewModel;
                continue;
            }
            if (item.Kind=="coldReviewResult")
            {
                var crId=string.IsNullOrEmpty(item.Code) ? (turn.LatestColdReviewId ?? $"result/{entry.Seq}") : item.Code;
                var cur=turn.ColdReviews.GetValueOrDefault(crId,ColdReviewRunStatus.Running);
                turn.ColdReviews[crId]=ColdReviewStatusRules.Transition(cur,ColdReviewRunStatus.Completed);
                turn.LatestColdReviewId=crId;
                turn.LatestColdReviewModel=item.Model ?? turn.LatestColdReviewModel;
                continue;
            }
            if (item.Kind=="coldReviewFailed")
            {
                var crId=string.IsNullOrEmpty(item.Code) ? (turn.LatestColdReviewId ?? $"failed/{entry.Seq}") : item.Code;
                var target=item.Text=="CANCELLED" ? ColdReviewRunStatus.Stopped : ColdReviewRunStatus.Failed;
                var cur=turn.ColdReviews.GetValueOrDefault(crId,ColdReviewRunStatus.Running);
                turn.ColdReviews[crId]=ColdReviewStatusRules.Transition(cur,target);
                turn.LatestColdReviewId=crId;
                continue;
            }

            if (item.Kind=="tool")
            {
                if (item.Todos!=null)
                    turn.LatestTodos=item.Todos;
                if (!string.IsNullOrEmpty(item.Code) && ProjectTools.Known(item.Code) && !string.IsNullOrEmpty(item.Step))
                {
                    var rec=new ToolRecord(entry.Seq,item.Step,ParseStepNumber(item.Step),item.Code,item.Text ?? "");
                    turn.Tools.Add(rec);
                    turn.ToolsByStep[item.Step]=rec;
                }
            }
            else if (item.Kind=="toolStarted" && !string.IsNullOrEmpty(item.Step) &&
                turn.ToolsByStep.TryGetValue(item.Step,out var started))
            {
                started.MarkStarted(entry.Seq);
            }
            else if (item.Kind=="toolResult" && !string.IsNullOrEmpty(item.Step) &&
                turn.ToolsByStep.TryGetValue(item.Step,out var done))
            {
                done.MarkResult(entry.Seq,item.Text ?? "",string.Equals(item.Code,"TOOL_FAILED",StringComparison.Ordinal));
            }
            else if (item.Kind=="toolInterrupted" && !string.IsNullOrEmpty(item.Step) &&
                turn.ToolsByStep.TryGetValue(item.Step,out var cut))
            {
                cut.MarkInterrupted(entry.Seq,item.Text ?? "",item.Code);
            }
            else if (item.Kind=="actionDenied")
            {
                turn.Denials.Add(new DenialRecord(entry.Seq,item.Text ?? "已拒绝操作"));
            }

            if (Conversation.Ended(entry))
            {
                turn.BoundarySeq=entry.Seq;
                turn.EndPhase=entry.Item.Phase;
                if (entry.Item.Kind=="answer" && string.Equals(entry.Item.Code,"ANNOUNCED_NOT_DONE",StringComparison.Ordinal))
                {
                    turn.AnnouncedNotDone=true;
                    turn.AnnouncedAction=entry.Item.AnnouncedAction;
                }
            }
        }

        if (orphan && !string.IsNullOrEmpty(conversation.Task) &&
            byTask.TryGetValue(conversation.Task,out var orphanTurn) && orphanTurn.EndPhase==null)
        {
            orphanTurn.BoundarySeq=conversation.Seq;
            orphanTurn.EndPhase=JobState.Interrupted;
            foreach (var open in orphanTurn.Tools.Where(t=>t.ResultSeq==null))
            {
                open.MarkInterrupted(null,"",open.StartedSeq!=null ? "TOOL_OUTCOME_UNKNOWN" : "TOOL_NOT_STARTED");
            }
        }

        // R-27, S-108 (#419). The task still running is checked as if it ended now, without interrupting its tools.
        if (provisional!=null && byTask.TryGetValue(provisional,out var live) && live.EndPhase==null)
        {
            live.BoundarySeq=conversation.Seq;
            live.EndPhase=JobState.Running;
        }

        foreach (var turn in turns)
            turn.ColdReviewStatus=ResolveTurnColdReviewStatus(turn,activeColdReviewId);

        var results=new List<TurnCheckSummary>();
        foreach (var turn in turns)
        {
            if (turn.IsLiupei) continue;
            if (turn.EndPhase==null)
            {
                if (!includeRunning) continue;
                turn.BoundarySeq ??= throughSeq ?? conversation.Seq;
                turn.EndPhase = JobState.Running;
            }
            var hasUnregistered=turn.WorkspaceDiff is { GitAvailable:true, ChangedPaths.Length:>0 };
            if (turn.Tools.Count==0 && !hasUnregistered && turn.HostVerifies.Count==0 && !turn.AnnouncedNotDone)
                continue;
            results.Add(Summarize(turn,projectRoot));
        }
        return [..results];
    }

    private static string ResolveTurnColdReviewStatus(TurnAccumulator turn,string? activeColdReviewId)
    {
        if (turn.ColdReviews.Count==0) return "none";
        if (turn.ColdReviews.Values.Any(v=>v==ColdReviewRunStatus.Completed)) return "completed";
        if (activeColdReviewId!=null &&
            turn.ColdReviews.TryGetValue(activeColdReviewId,out var liveStatus) &&
            liveStatus==ColdReviewRunStatus.Running)
            return "running";
        if (turn.LatestColdReviewId!=null &&
            turn.ColdReviews.TryGetValue(turn.LatestColdReviewId,out var latest))
        {
            return latest switch
            {
                ColdReviewRunStatus.Running => "interrupted",
                ColdReviewRunStatus.Stopped => "stopped",
                ColdReviewRunStatus.Failed => "failed",
                ColdReviewRunStatus.Interrupted => "interrupted",
                _ => "none"
            };
        }
        return "failed";
    }

    // D-89 (#178). Project factual effective delivery and plan drift metrics directly from the journal.
    internal static DeliveryMetricsSummary ProjectMetrics(Conversation conversation,TurnCheckSummary[]? checks=null)
    {
        var summaries=checks ?? Project(conversation);
        var plannedTurns=summaries.Count(c=>c.PlanSeq!=null);
        var amendedPlans=conversation.OwnEvents.Count(e=>e.Item.Kind=="projectPlanAmended");
        var totalModified=summaries.Sum(c=>c.Files.Length);
        var outOfPlan=summaries.Sum(c=>c.OutOfPlanCount);
        var outOfScope=summaries.Sum(c=>c.OutOfScopeHitCount);
        var unregistered=summaries.Sum(c=>c.UnregisteredWriteCount);

        var latestAttr=new Dictionary<(string,string),string>();
        var coldReviewIds=new HashSet<string>(StringComparer.Ordinal);
        var latestTriage=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var entry in conversation.OwnEvents)
        {
            var e=entry.Item;
            if (e.Kind=="deviationAttribution" && e.Deviation is { } dev)
                latestAttr[(dev.Task,ProjectPlan.NormalizeRelPath(dev.Path))]=dev.Kind;
            else if (e.Kind=="coldReviewResult" && !string.IsNullOrEmpty(e.Code))
                coldReviewIds.Add(e.Code);
            else if (e.Kind=="coldReviewTriage" && e.Triage is { } tr)
                latestTriage[tr.ReviewId]=tr.Status;
        }
        var justified=latestAttr.Values.Count(v=>v=="justified");
        var verifyRetries=0;
        foreach (var c in summaries)
        {
            var sawFail=false;
            foreach (var cmd in c.Commands)
            {
                if (cmd.Failed) sawFail=true;
                else if (sawFail) { verifyRetries++; sawFail=false; }
            }
        }
        var crBrought=coldReviewIds.Count(id=>latestTriage.GetValueOrDefault(id)=="brought_to_draft");
        var crDismissed=coldReviewIds.Count(id=>latestTriage.GetValueOrDefault(id)=="dismissed");
        var crOpen=Math.Max(0,coldReviewIds.Count-crBrought-crDismissed);
        return new DeliveryMetricsSummary(
            plannedTurns,amendedPlans,totalModified,outOfPlan,outOfScope,unregistered,
            justified,verifyRetries,coldReviewIds.Count,crBrought,crDismissed,crOpen);
    }

    // D-89 (#175). Never use suffix-matching on rooted paths: an outside-project path with a matching
    // suffix (e.g. /tmp/evil/src/app.txt vs planned src/app.txt) is strictly OutOfPlan + OutsideProject.
    private static (bool InPlan,bool OutsideProject,string? RelPath) CheckPlanPath(
        HashSet<string>? planned,string rawPath,string? projectRoot)
    {
        var isRooted=Path.IsPathRooted(rawPath.Trim());
        var rel=ProjectPlan.TryRelativeToRoot(rawPath,projectRoot);
        if (isRooted && rel==null)
            return (false,true,null);
        var check=rel ?? ProjectPlan.NormalizeRelPath(rawPath);
        return (planned==null || planned.Contains(check),false,check);
    }

    private static TurnCheckSummary Summarize(TurnAccumulator turn,string? projectRoot)
    {
        var fileOrder=new List<FileAccumulator>();
        var filesByPath=new Dictionary<string,FileAccumulator>(StringComparer.Ordinal);
        long? lastWriteSeq=null;
        int? lastWriteStep=null;
        string? lastWritePath=null;
        var readCount=0;
        var unknownWrites=0;
        var failedTools=new List<TurnCheckFailure>();

        foreach (var tool in turn.Tools)
        {
            // D-87. A call refused for its arguments never started, so it is not a read.
            if (ProjectTools.Readers.Contains(tool.Tool) && tool.StartedSeq!=null)
                readCount++;

            var denied=IsDenialOutcome(tool);
            if (denied)
            {
                var match=turn.Denials.LastOrDefault(d=>d.StepKey==null && d.Seq<=(tool.ResultSeq ?? tool.Seq));
                if (match!=null) match.StepKey=tool.StepKey;
                else turn.Denials.Add(new DenialRecord(tool.Seq,tool.Text) { StepKey=tool.StepKey });
                continue;
            }

            if (tool.Tool is ProjectTools.WriteFile or ProjectTools.Edit && !tool.Failed && !tool.Interrupted && tool.ResultSeq!=null)
            {
                var path=StripToolPrefix(tool.Text,tool.Tool==ProjectTools.WriteFile ? "写入 " : "修改 ");
                var (created,added,removed)=ParseFileBrief(tool.ResultText);
                if (!filesByPath.TryGetValue(path,out var file))
                {
                    file=new FileAccumulator(path,tool.Seq,tool.StepKey);
                    filesByPath[path]=file;
                    fileOrder.Add(file);
                }
                file.Created|=created;
                file.Added+=added;
                file.Removed+=removed;
                file.Seq=tool.Seq;
                file.LastCall=tool.StepKey;

                lastWriteSeq=tool.ResultSeq.Value;
                lastWriteStep=tool.StepNumber;
                lastWritePath=path;
            }

            if (tool.Tool is ProjectTools.WriteFile or ProjectTools.Edit && tool.Interrupted && tool.InterruptedCode=="TOOL_OUTCOME_UNKNOWN")
                unknownWrites++;
            if (tool.Failed || tool.Interrupted)
            {
                var detail=string.IsNullOrWhiteSpace(tool.ResultText)
                    ? (tool.InterruptedCode=="TOOL_NOT_STARTED" ? "尚未执行" : "结果未知")
                    : tool.ResultText;
                failedTools.Add(new TurnCheckFailure(tool.Seq,tool.StepKey,tool.Tool,tool.Text,detail));
            }
        }

        var commands=new List<TurnCheckCommand>();
        foreach (var tool in turn.Tools)
        {
            if (tool.Tool!=ProjectTools.Run) continue;
            if (IsDenialOutcome(tool)) continue;

            var executed=tool.StartedSeq!=null ||
                tool.ResultText.StartsWith("退出码 ",StringComparison.Ordinal) ||
                tool.ResultText.StartsWith("超过 ",StringComparison.Ordinal);
            if (!executed) continue;

            var command=StripToolPrefix(tool.Text,"运行 ");
            var timedOut=tool.ResultText.StartsWith("超过 ",StringComparison.Ordinal);
            var exitCode=ParseExitCode(tool.ResultText);
            var duration=ParseDuration(tool.ResultText);
            var cmdFailed=timedOut || tool.Interrupted || tool.Failed || (exitCode.HasValue && exitCode.Value!=0);
            var startSeq=tool.StartedSeq ?? tool.Seq;
            var afterLastWrite=lastWriteSeq.HasValue && startSeq>lastWriteSeq.Value;
            commands.Add(new TurnCheckCommand(command,exitCode,timedOut,tool.Interrupted,cmdFailed,duration,
                afterLastWrite,tool.Seq,tool.StepKey,HostVerified:false));
        }

        // #177. Incorporate host-executed independent verification results (always strictly after the turn's last write).
        foreach (var (hvSeq,hvStep,hv) in turn.HostVerifies)
        {
            commands.Add(new TurnCheckCommand(hv.Command,hv.ExitCode,hv.TimedOut,Interrupted:false,hv.Failed,
                hv.Duration,AfterLastWrite:true,hvSeq,hvStep,HostVerified:true));
        }

        var plannedSet=turn.Plan is { PlannedFiles.Length:>0 }
            ? new HashSet<string>(turn.Plan.PlannedFiles.Select(ProjectPlan.NormalizeRelPath),StringComparer.Ordinal)
            : null;
        var outOfScopePaths=turn.Plan?.EffectiveOutOfScopePaths() ?? [];

        var registeredRelPaths=new HashSet<string>(StringComparer.Ordinal);
        var fileItems=new List<TurnCheckFile>(fileOrder.Count);
        foreach (var f in fileOrder)
        {
            var (inPlan,outsideProject,rel)=CheckPlanPath(plannedSet,f.Path,projectRoot);
            if (rel!=null) registeredRelPaths.Add(rel);
            var outOfPlan=plannedSet!=null && !inPlan;
            var oosHit=rel!=null && ProjectPlan.MatchesOutOfScope(rel,outOfScopePaths);
            var attrKey=rel ?? ProjectPlan.NormalizeRelPath(f.Path);
            turn.Attributions.TryGetValue(attrKey,out var attr);
            fileItems.Add(new TurnCheckFile(f.Path,f.Created,f.Added,f.Removed,f.Seq,f.LastCall,
                outOfPlan,oosHit,Unregistered:false,OutsideProject:outsideProject,
                Attribution:attr.Kind,AttributionNote:attr.Note));
        }

        // #177. Reconcile unregistered workspace changes detected via read-only Git probe (e.g. from run_command).
        var unregisteredCount=0;
        if (turn.WorkspaceDiff is { GitAvailable:true, ChangedPaths.Length:>0 })
        {
            foreach (var rawChanged in turn.WorkspaceDiff.ChangedPaths)
            {
                var norm=ProjectPlan.NormalizeRelPath(rawChanged);
                if (norm.Length==0 || registeredRelPaths.Contains(norm)) continue;
                unregisteredCount++;
                var outOfPlan=plannedSet!=null && !plannedSet.Contains(norm);
                var oosHit=ProjectPlan.MatchesOutOfScope(norm,outOfScopePaths);
                turn.Attributions.TryGetValue(norm,out var attr);
                fileItems.Add(new TurnCheckFile(norm,Created:false,Added:0,Removed:0,
                    turn.BoundarySeq ?? turn.AcceptedSeq,"workspace",
                    outOfPlan,oosHit,Unregistered:true,OutsideProject:false,
                    Attribution:attr.Kind,AttributionNote:attr.Note));
            }
        }

        var files=fileItems.ToArray();
        var outOfPlanCount=files.Count(f=>f.OutOfPlan);
        var outOfScopeHitCount=files.Count(f=>f.OutOfScopeHit);
        var totalAdded=files.Sum(f=>f.Added);
        var totalRemoved=files.Sum(f=>f.Removed);
        var hasWrites=files.Length>0;

        // D-89 (#175). Verify planned commands with strict timing (AfterLastWrite), exit-0, and shell-wrapper checks.
        var missingVerify=new List<string>();
        var failedVerify=new List<string>();
        var variantVerify=new List<TurnCheckVariantCommand>();
        var verifyStates=new Dictionary<string,(string Kind,string Label)>(StringComparer.Ordinal);
        if (turn.Plan is { VerifyCommands.Length:>0 })
        {
            foreach (var planned in turn.Plan.VerifyCommands)
            {
                TurnCheckCommand? exactSatisfied=null;
                TurnCheckCommand? matchedFail=null;
                (TurnCheckCommand Cmd,ShellWrapKind Wrap)? matchedVariant=null;
                var ranPreWriteOnly=false;

                foreach (var ran in commands)
                {
                    var (matched,wrap)=ProjectPlan.ClassifyCommand(ran.Command,planned);
                    if (!matched) continue;
                    var effectiveAfterWrite=ran.HostVerified || ran.AfterLastWrite;
                    if (hasWrites && !effectiveAfterWrite)
                    {
                        ranPreWriteOnly=true;
                        continue;
                    }
                    var exitZero=!ran.Failed && !ran.Interrupted && (ran.ExitCode==null || ran.ExitCode==0);
                    if (TurnCheckDecisions.VerifySatisfied(hasWrites,effectiveAfterWrite,exitZero,wrap))
                    {
                        exactSatisfied=ran;
                        break;
                    }
                    if (!exitZero) matchedFail ??= ran;
                    else if (!TurnCheckDecisions.IsCleanShell(wrap)) matchedVariant ??= (ran,wrap);
                }

                if (exactSatisfied!=null)
                {
                    var label=exactSatisfied.HostVerified ? "宿主独立复验退出 0" : "改后按原口径运行，退出 0";
                    verifyStates[planned]=("command_zero",label);
                }
                else if (matchedFail!=null)
                {
                    failedVerify.Add(planned);
                    missingVerify.Add(planned);
                    verifyStates[planned]=("command_failed",$"验证命令失败（退出码 {matchedFail.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "中断"}）");
                }
                else if (matchedVariant is { } v)
                {
                    var why=WrapReason(v.Wrap);
                    variantVerify.Add(new TurnCheckVariantCommand(planned,v.Cmd.Command,why));
                    missingVerify.Add(planned);
                    verifyStates[planned]=("command_variant",$"仅{why}（未满足原口径）");
                }
                else
                {
                    missingVerify.Add(planned);
                    verifyStates[planned]=("command_missing",ranPreWriteOnly ? "仅改前运行过，改后未重跑" : "改后尚未运行");
                }
            }
        }

        // #175. Per-criterion evidence projection.
        TurnCheckCriterion[]? criteriaChecks=null;
        if (turn.Plan!=null)
        {
            var eff=turn.Plan.EffectiveCriteria();
            if (eff.Length>0)
            {
                criteriaChecks=eff.Select(c=>
                {
                    if (c.Mode=="command")
                    {
                        if (!string.IsNullOrEmpty(c.VerifyCommand) && verifyStates.TryGetValue(c.VerifyCommand,out var st))
                            return new TurnCheckCriterion(c.Text,c.Mode,c.VerifyCommand,st.Kind,st.Label);
                        if (!string.IsNullOrEmpty(c.VerifyCommand))
                        {
                            // Bound command not in VerifyCommands list — check directly against executed commands.
                            var direct=commands.LastOrDefault(ran=>
                            {
                                var (m,w)=ProjectPlan.ClassifyCommand(ran.Command,c.VerifyCommand);
                                var aw=ran.HostVerified || ran.AfterLastWrite;
                                var ez=!ran.Failed && !ran.Interrupted && (ran.ExitCode==null || ran.ExitCode==0);
                                return m && TurnCheckDecisions.VerifySatisfied(hasWrites,aw,ez,w);
                            });
                            if (direct!=null)
                                return new TurnCheckCriterion(c.Text,c.Mode,c.VerifyCommand,"command_zero",
                                    direct.HostVerified ? "宿主独立复验退出 0" : "改后按原口径运行，退出 0");
                            return new TurnCheckCriterion(c.Text,c.Mode,c.VerifyCommand,"command_missing","改后未运行绑定命令");
                        }
                        return new TurnCheckCriterion(c.Text,c.Mode,null,"command_unbound","声明为实测但未绑定命令，靠人判断");
                    }
                    if (c.Mode=="cold_review")
                    {
                        var (ek,el)=turn.ColdReviewStatus switch
                        {
                            "completed"=>("cold_reviewed",string.IsNullOrEmpty(turn.LatestColdReviewModel) ? "已独立冷复核" : $"已独立冷复核 · {turn.LatestColdReviewModel}"),
                            "running"=>("cold_running","独立冷复核进行中"),
                            "failed" or "interrupted" or "stopped"=>("cold_failed","独立冷复核失败或中断"),
                            _=>("cold_pending","待独立冷复核")
                        };
                        return new TurnCheckCriterion(c.Text,c.Mode,null,ek,el);
                    }
                    return new TurnCheckCriterion(c.Text,"manual",null,"manual","无运行时证据，靠人判断");
                }).ToArray();
            }
        }

        // Formalized anomaly-bubbling priority table (mirrors Formal/TurnCheck.lean 1-to-1).
        // When a turn has unregistered writes via run_command (lastWriteSeq == null), only host-verified commands count as post-write.
        var afterLastWriteCmds=hasWrites
            ? commands.Where(c=>c.HostVerified || (lastWriteSeq.HasValue && c.AfterLastWrite)).ToArray()
            : commands.ToArray();
        var afterFailCount=afterLastWriteCmds.Count(c=>c.Failed);
        var anyFailCount=commands.Count(c=>c.Failed);
        var (kind,tone)=TurnCheckDecisions.Classify(
            hasWrites:hasWrites,
            outOfScopeHit:outOfScopeHitCount>0,
            postWriteFailed:afterFailCount>0 || failedVerify.Count>0,
            hasPostWriteCmd:afterLastWriteCmds.Length>0,
            missingPlanVerify:missingVerify.Count>0,
            anyCmdFailed:anyFailCount>0,
            hasAnyCmd:commands.Count>0);

        var (statusKind,statusTone,statusLabel)=(kind,tone) switch
        {
            (TurnCheckKind.OutOfScopeHit,TurnCheckTone.Danger)=>
                ("out_of_scope_hit","danger",$"碰了不碰范围 · {outOfScopeHitCount} 项"),
            (TurnCheckKind.PostWriteFailed,TurnCheckTone.Danger)=>
                ("post_write_failed","danger",failedVerify.Count>0 && afterFailCount==0
                    ? $"计划内验证失败 · {failedVerify.Count} 项"
                    : $"改后命令失败 · {Math.Max(afterFailCount,failedVerify.Count)} 项"),
            (TurnCheckKind.CommandFailed,TurnCheckTone.Danger)=>
                ("command_failed","danger",$"命令失败 · {anyFailCount} 项"),
            (TurnCheckKind.UnverifiedAfterWrite,TurnCheckTone.Warning)=>
                ("unverified_after_write","warning","改后未运行命令"),
            (TurnCheckKind.PlanVerifyMissing,TurnCheckTone.Warning)=>
                ("plan_verify_missing","warning",$"计划内未验 · {missingVerify.Count} 项"),
            (TurnCheckKind.PostWriteZero,TurnCheckTone.Neutral)=>
                ("post_write_zero","neutral",$"改后运行过 {afterLastWriteCmds.Length} 条命令，均退出 0"),
            (TurnCheckKind.CommandZero,TurnCheckTone.Neutral)=>
                ("command_zero","neutral",$"运行过 {commands.Count} 条命令，均退出 0"),
            _=>("read_only","none","")
        };

        var registeredCount=fileOrder.Count;
        var changeLabel=registeredCount>0
            ? $"改 {registeredCount} 文件 +{totalAdded} −{totalRemoved}"+(unregisteredCount>0 ? $"（另未登记 {unregisteredCount}）" : "")
            : unregisteredCount>0
                ? $"未登记改 {unregisteredCount} 文件"
                : unknownWrites>0
                    ? $"写入结果未知 {unknownWrites} 项"
                    : commands.Count>0
                        ? "仅运行命令"
                        : readCount==0 && turn.AnnouncedNotDone
                            ? "未调用工具"
                            : $"只读 {readCount} 次";

        var incompleteTodos=(turn.LatestTodos ?? [])
            .Where(t=>t.Status is not ("completed" or "cancelled"))
            .Select(t=>t.Text)
            .ToArray();

        var deniedActions=turn.Denials
            .Select(d=>new TurnCheckDenied(d.Seq,d.StepKey,d.Text))
            .ToArray();

        // #157. Pure factual note inside Turn Check Card for longe-verify-result when 0 commands ran.
        var skillFactNote=string.Equals(turn.SkillId,SkillLinkage.VerifyResultId,StringComparison.Ordinal) &&
            commands.Count==0 && !hasWrites && unknownWrites==0
            ? $"本轮没有运行命令（仅执行了只读查找/阅读 {readCount} 次）"
            : null;

        return new TurnCheckSummary(
            turn.Task,
            turn.TurnNumber,
            turn.AcceptedSeq,
            turn.BoundarySeq!.Value,
            turn.EndPhase!.Value,
            changeLabel,
            statusKind,
            statusTone,
            statusLabel,
            readCount,
            totalAdded,
            totalRemoved,
            lastWriteStep,
            lastWritePath,
            commands.Count>0,
            files,
            [..commands],
            [..failedTools],
            deniedActions,
            incompleteTodos.Length,
            incompleteTodos,
            turn.Plan?.PlanSeq,
            outOfPlanCount,
            missingVerify.Count>0 ? [..missingVerify] : null,
            skillFactNote,
            outOfScopeHitCount,
            unregisteredCount,
            turn.WorkspaceDiff?.GitAvailable,
            failedVerify.Count>0 ? [..failedVerify] : null,
            variantVerify.Count>0 ? [..variantVerify] : null,
            criteriaChecks,
            turn.Plan is { VerifyCommands.Length:>0 } ? turn.Plan.VerifyCommands : null,
            turn.Plan?.SupersedesPlanSeq,
            turn.ColdReviewStatus,
            turn.AnnouncedNotDone,
            turn.AnnouncedAction);
    }

    private static string WrapReason(ShellWrapKind wrap)=>wrap switch
    {
        ShellWrapKind.OrElse=>"含 || 兜底包装",
        ShellWrapKind.Semicolon=>"含分号串行包装",
        ShellWrapKind.UnguardedPipe=>"含未护管道包装",
        ShellWrapKind.Background=>"含后台 & 包装",
        ShellWrapKind.NarrowedArgs=>"含额外参数变体",
        _=>"变体执行"
    };

    private static bool IsDenialOutcome(ToolRecord tool)=>
        tool.Failed && tool.ResultText is "用户已拒绝，未执行" or "权限已收紧，未执行";

    private static int? ParseStepNumber(string stepKey)
    {
        var slash=stepKey.IndexOf('/');
        var first=slash>0 ? stepKey[..slash] : stepKey;
        return int.TryParse(first,NumberStyles.Integer,CultureInfo.InvariantCulture,out var n) && n>0 ? n : null;
    }

    private static string StripToolPrefix(string text,string prefix)=>
        text.StartsWith(prefix,StringComparison.Ordinal) ? text[prefix.Length..].Trim() : text.Trim();

    private static (bool Created,int Added,int Removed) ParseFileBrief(string brief)
    {
        var created=brief.StartsWith("新建 ",StringComparison.Ordinal);
        var m=DiffCountsRegex().Match(brief);
        if (!m.Success) return (created,0,0);
        return (created,
            int.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture),
            int.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture));
    }

    private static int? ParseExitCode(string brief)
    {
        var m=ExitCodeRegex().Match(brief);
        return m.Success && int.TryParse(m.Groups[1].Value,NumberStyles.Integer,CultureInfo.InvariantCulture,out var code)
            ? code : null;
    }

    private static string ParseDuration(string brief)
    {
        var dot=brief.IndexOf(" · ",StringComparison.Ordinal);
        return dot>=0 ? brief[(dot+3)..].Trim() : "";
    }
}
