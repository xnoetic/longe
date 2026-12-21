using System.Globalization;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// T-94..T-97, #151. Deterministic runtime-only turn check summary projected strictly from the
// authoritative conversation journal. Never reads assistant answer prose, never grants permissions,
// and never runs for LiuPei sessions or pure-chat turns without project tool calls.
internal sealed record TurnCheckFile(string Path,bool Created,int Added,int Removed,long Seq,string LastCall,bool OutOfPlan=false);
internal sealed record TurnCheckCommand(string Command,int? ExitCode,bool TimedOut,bool Interrupted,bool Failed,
    string Duration,bool AfterLastWrite,long Seq,string StepKey);
internal sealed record TurnCheckFailure(long Seq,string StepKey,string Tool,string Text,string Detail);
internal sealed record TurnCheckDenied(long Seq,string? StepKey,string Text);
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
    string? SkillFactNote=null);

internal static partial class TurnCheck
{
    private sealed class ToolRecord(long seq,string stepKey,int? stepNumber,string tool,string text)
    {
        public long Seq { get; } = seq;
        public string StepKey { get; } = stepKey;
        public int? StepNumber { get; } = stepNumber;
        public string Tool { get; } = tool;
        public string Text { get; } = text;
        public long? StartedSeq { get; set; }
        public long? ResultSeq { get; set; }
        public string ResultText { get; set; } = "";
        public bool Failed { get; set; }
        public bool Interrupted { get; set; }
        public string? InterruptedCode { get; set; }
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
        public ProjectPlanRecord? Plan { get; } = plan;
        public string? SkillId { get; } = skillId;
        public long? BoundarySeq { get; set; }
        public JobState? EndPhase { get; set; }
        public List<ToolRecord> Tools { get; } = [];
        public Dictionary<string,ToolRecord> ToolsByStep { get; } = new(StringComparer.Ordinal);
        public List<DenialRecord> Denials { get; } = [];
        public TodoItem[]? LatestTodos { get; set; }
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

    internal static TurnCheckSummary[] Project(Conversation conversation,bool orphan=false)
    {
        var turns=new List<TurnAccumulator>();
        var byTask=new Dictionary<string,TurnAccumulator>(StringComparer.Ordinal);
        foreach (var entry in conversation.Events)
        {
            var item=entry.Item;
            if (item.Kind=="accepted" && !string.IsNullOrEmpty(item.Task))
            {
                // T-98: only the execution task admitted with the plan is checked against it; later tasks
                // in the same session are not marked 计划外 by an old plan.
                var turnPlan=item.ProjectPlan;
                var acc=new TurnAccumulator(item.Task,turns.Count+1,entry.Seq,
                    string.Equals(item.Executor,"liupei",StringComparison.Ordinal),turnPlan,item.Skill?.Id);
                turns.Add(acc);
                byTask[item.Task]=acc;
                continue;
            }
            if (string.IsNullOrEmpty(item.Task) || !byTask.TryGetValue(item.Task,out var turn))
                continue;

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
                started.StartedSeq=entry.Seq;
            }
            else if (item.Kind=="toolResult" && !string.IsNullOrEmpty(item.Step) &&
                turn.ToolsByStep.TryGetValue(item.Step,out var done))
            {
                done.ResultSeq=entry.Seq;
                done.ResultText=item.Text ?? "";
                done.Failed=string.Equals(item.Code,"TOOL_FAILED",StringComparison.Ordinal);
            }
            else if (item.Kind=="toolInterrupted" && !string.IsNullOrEmpty(item.Step) &&
                turn.ToolsByStep.TryGetValue(item.Step,out var cut))
            {
                cut.ResultSeq=entry.Seq;
                cut.ResultText=item.Text ?? "";
                cut.Interrupted=true;
                cut.InterruptedCode=item.Code;
                cut.Failed=true;
            }
            else if (item.Kind=="actionDenied")
            {
                turn.Denials.Add(new DenialRecord(entry.Seq,item.Text ?? "已拒绝操作"));
            }

            if (Conversation.Ended(entry))
            {
                turn.BoundarySeq=entry.Seq;
                turn.EndPhase=entry.Item.Phase;
            }
        }

        if (orphan && !string.IsNullOrEmpty(conversation.Task) &&
            byTask.TryGetValue(conversation.Task,out var orphanTurn) && orphanTurn.EndPhase==null)
        {
            orphanTurn.BoundarySeq=conversation.Seq;
            orphanTurn.EndPhase=JobState.Interrupted;
            // The host stopped before these tools reported back and nothing has reconciled them yet:
            // their outcome is unknown, never a clean exit (same reading as Journal.Recover).
            foreach (var open in orphanTurn.Tools.Where(t=>t.ResultSeq==null))
            {
                open.Interrupted=true;
                open.Failed=true;
                open.InterruptedCode=open.StartedSeq!=null ? "TOOL_OUTCOME_UNKNOWN" : "TOOL_NOT_STARTED";
            }
        }

        var results=new List<TurnCheckSummary>();
        foreach (var turn in turns)
        {
            if (turn.IsLiupei || turn.EndPhase==null || turn.Tools.Count==0)
                continue;
            results.Add(Summarize(turn));
        }
        return [..results];
    }

    // Planned files are project-relative; the model may write the same file by its absolute path.
    private static bool InPlan(HashSet<string> planned,string path)=>
        planned.Contains(path) ||
        (Path.IsPathRooted(path) && planned.Any(p=>path.EndsWith("/"+p,StringComparison.Ordinal)));

    private static TurnCheckSummary Summarize(TurnAccumulator turn)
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
                afterLastWrite,tool.Seq,tool.StepKey));
        }

        var plannedSet=turn.Plan is { PlannedFiles.Length: >0 }
            ? new HashSet<string>(turn.Plan.PlannedFiles.Select(ProjectPlan.NormalizeRelPath),StringComparer.Ordinal)
            : null;
        var files=fileOrder.Select(f=>
        {
            var outOfPlan=plannedSet!=null && !InPlan(plannedSet,ProjectPlan.NormalizeRelPath(f.Path));
            return new TurnCheckFile(f.Path,f.Created,f.Added,f.Removed,f.Seq,f.LastCall,outOfPlan);
        }).ToArray();
        var outOfPlanCount=files.Count(f=>f.OutOfPlan);
        var missingVerifyCommands=turn.Plan is { VerifyCommands.Length: >0 }
            ? turn.Plan.VerifyCommands
                .Where(planned=>!commands.Any(ran=>!ran.Failed && !ran.Interrupted && ProjectPlan.MatchesCommand(ran.Command,planned)))
                .ToArray()
            : Array.Empty<string>();
        var totalAdded=files.Sum(f=>f.Added);
        var totalRemoved=files.Sum(f=>f.Removed);
        var hasWrites=files.Length>0;

        // 6-level deterministic priority table (#151):
        // 1. hasWrites && afterLastWrite has failure -> danger
        // 2. hasWrites && afterLastWrite empty -> warning
        // 3. hasWrites && afterLastWrite all exit 0 -> neutral (never green / never "通过")
        // 4. !hasWrites && commands has failure -> danger
        // 5. !hasWrites && commands all exit 0 -> neutral (never green / never "通过")
        // 6. read-only -> omitted
        var afterLastWriteCmds=hasWrites ? commands.Where(c=>c.AfterLastWrite).ToArray() : commands.ToArray();
        var afterFailCount=afterLastWriteCmds.Count(c=>c.Failed);
        string statusKind,statusTone,statusLabel;
        if (hasWrites && afterFailCount>0)
        {
            statusKind="post_write_failed";
            statusTone="danger";
            statusLabel=$"改后命令失败 · {afterFailCount} 项";
        }
        else if (hasWrites && afterLastWriteCmds.Length==0)
        {
            statusKind="unverified_after_write";
            statusTone="warning";
            statusLabel="改后未运行命令";
        }
        else if (hasWrites && afterLastWriteCmds.Length>0)
        {
            statusKind="post_write_zero";
            statusTone="neutral";
            statusLabel=$"改后运行过 {afterLastWriteCmds.Length} 条命令，均退出 0";
        }
        else if (!hasWrites && afterFailCount>0)
        {
            statusKind="command_failed";
            statusTone="danger";
            statusLabel=$"命令失败 · {afterFailCount} 项";
        }
        else if (!hasWrites && afterLastWriteCmds.Length>0)
        {
            statusKind="command_zero";
            statusTone="neutral";
            statusLabel=$"运行过 {afterLastWriteCmds.Length} 条命令，均退出 0";
        }
        else
        {
            statusKind="read_only";
            statusTone="none";
            statusLabel="";
        }

        var changeLabel=hasWrites
            ? $"改 {files.Length} 文件 +{totalAdded} −{totalRemoved}"
            : unknownWrites>0
                ? $"写入结果未知 {unknownWrites} 项"
                : commands.Count>0
                    ? "仅运行命令"
                    : $"只读 {readCount} 次";

        var incompleteTodos=(turn.LatestTodos ?? [])
            .Where(t=>t.Status is not ("completed" or "cancelled"))
            .Select(t=>t.Text)
            .ToArray();

        var deniedActions=turn.Denials
            .Select(d=>new TurnCheckDenied(d.Seq,d.StepKey,d.Text))
            .ToArray();

        // #157. Pure factual note inside Turn Check Card for longe-verify-result when 0 commands ran.
        // Neutral factual statement only; never judges model prose or grants/restricts permissions.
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
            missingVerifyCommands.Length>0 ? missingVerifyCommands : null,
            skillFactNote);
    }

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
