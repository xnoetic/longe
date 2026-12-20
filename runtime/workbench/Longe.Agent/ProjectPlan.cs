using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// T-98, R-22, R-27 (#156). Structured project plan contract for Longe Agent (Plan mode only).
// Locks goal, acceptance criteria, out-of-scope items, planned files and verify commands as an
// execution reference and post-turn transparent comparison baseline. NEVER blocks edits or
// commands permitted by the user's chosen access mode (distinct from 六辔 名契 / 约定卡).
internal sealed record ProjectPlanDraft(
    string Goal,
    string[] Criteria,
    string[] OutOfScope,
    string[] PlannedFiles,
    string[] VerifyCommands);

internal sealed record ProjectPlanRecord(
    string DecisionId,
    string Digest,
    long PlanSeq,
    string Goal,
    string[] Criteria,
    string[] OutOfScope,
    string[] PlannedFiles,
    string[] VerifyCommands,
    AccessMode TargetMode,
    string ExecutionRequestId);

internal static partial class ProjectPlan
{
    internal const string Tool="propose_plan";
    internal const string DecisionKind="projectPlan";

    internal const string Guide="你当前处于项目「计划模式」。梳理清楚方案后，用 "+Tool
        +" 提交结构化计划契约草案（独占当前步）：写明 goal（1–2 句白话目标）、criteria（验收判据，鼓励含至少 1 条反例）、"
        +"outOfScope（明确不碰的范围）、plannedFiles（预计新增或修改的相对路径）与 verifyCommands（完成后拟跑的验证命令），"
        +"由用户在宿主受信确认页核对并决定是否按指定权限直接执行。";

    private sealed record PlanArgs(
        string Goal,
        string[] Criteria,
        string[] OutOfScope,
        string[] PlannedFiles,
        string[] VerifyCommands);

    [GeneratedRegex(@"\s+",RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"&&|\|\||;|\|")]
    private static partial Regex CommandSegments();

    private static ModelError Invalid()=>new("INVALID_TOOL_ARGUMENTS",true);
    private static bool ValidText(string? s,int max)=>!string.IsNullOrWhiteSpace(s) && s.Length<=max && !s.Contains('\0');

    internal static string NormalizeRelPath(string raw)
    {
        var clean=raw.Trim().Replace('\\','/');
        while (clean.StartsWith("./",StringComparison.Ordinal)) clean=clean[2..];
        clean=clean.TrimEnd('/');
        return clean;
    }

    private static string[] CleanList(string[]? items,int min,int maxCount,int maxLen,bool relativePaths=false)
    {
        if (items==null || items.Length<min || items.Length>maxCount) throw Invalid();
        var list=new List<string>(items.Length);
        foreach (var item in items)
        {
            if (!ValidText(item,maxLen)) throw Invalid();
            var value=relativePaths ? NormalizeRelPath(item) : item.Trim();
            if (value.Length==0) throw Invalid();
            if (relativePaths)
            {
                if (value.StartsWith('/') || value.Contains('\0') || value.Any(char.IsControl)) throw Invalid();
                var parts=value.Split('/');
                if (parts.Any(p=>p is "" or "." or "..")) throw Invalid();
            }
            list.Add(value);
        }
        return [..list];
    }

    internal static ProjectPlanDraft Parse(ToolCall call)
    {
        var args=Contracts.Parse<PlanArgs>(call);
        if (!ValidText(args.Goal,1000)) throw Invalid();
        return new ProjectPlanDraft(
            args.Goal.Trim(),
            CleanList(args.Criteria,1,20,400),
            CleanList(args.OutOfScope,0,20,400),
            CleanList(args.PlannedFiles,0,100,400,relativePaths:true).Distinct(StringComparer.Ordinal).ToArray(),
            CleanList(args.VerifyCommands,0,20,400).Distinct(StringComparer.Ordinal).ToArray());
    }

    internal static string Digest(ProjectPlanDraft draft)=>Wire.Digest(draft);

    // R-2 deterministic request ID derived from "exec:<decisionId>" so double-clicks,
    // concurrent dual-window submissions and refreshes replay or reject with zero duplicate tasks.
    internal static string ExecutionRequestId(string decisionId)=>
        Wire.Hash(Wire.Utf8.GetBytes("exec:"+decisionId))[..32];

    internal static string ExecutionText(long planSeq,string goal)
    {
        var compact=MultiSpaceRegex().Replace(goal.Trim()," ");
        if (compact.Length>160) compact=compact[..160]+"…";
        return $"按已确认计划（#{planSeq}）执行：{compact}";
    }

    internal static string ActiveContractPrompt(ProjectPlanRecord plan)
    {
        var sb=new StringBuilder();
        sb.AppendLine($"[当前计划契约 #{plan.PlanSeq}（仅作执行参考与事后核对基准，不替代实时访问模式）]");
        sb.AppendLine("目标："+plan.Goal);
        if (plan.Criteria.Length>0)
        {
            sb.AppendLine("验收判据：");
            foreach (var c in plan.Criteria) sb.Append("- ").AppendLine(c);
        }
        if (plan.OutOfScope.Length>0)
        {
            sb.AppendLine("明确不碰范围：");
            foreach (var o in plan.OutOfScope) sb.Append("- ").AppendLine(o);
        }
        if (plan.PlannedFiles.Length>0)
            sb.AppendLine("拟动文件："+string.Join("、",plan.PlannedFiles));
        if (plan.VerifyCommands.Length>0)
            sb.AppendLine("拟跑验证命令："+string.Join("；",plan.VerifyCommands));
        return sb.ToString().TrimEnd();
    }

    internal static bool MatchesCommand(string executedCommand,string plannedCommand)
    {
        var ran=MultiSpaceRegex().Replace(executedCommand.Trim()," ");
        var plan=MultiSpaceRegex().Replace(plannedCommand.Trim()," ");
        if (plan.Length==0) return false;
        // A planned command counts as run when one segment of the executed command line is that command,
        // alone or with further arguments: `make` does not match `cmake ..`, nor `echo dotnet test`.
        return CommandSegments().Split(ran).Select(part=>part.Trim())
            .Any(part=>part==plan || part.StartsWith(plan+" ",StringComparison.Ordinal));
    }

    internal static object Schema()=>new
    {
        type="function",
        function=new
        {
            name=Tool,
            description="在项目计划模式下提交结构化计划契约草案（严格只读、独占当前步），供用户在宿主受信确认页核对并决定是否按选定权限执行。",
            parameters=new
            {
                type="object",
                additionalProperties=false,
                required=new[]{"goal","criteria","outOfScope","plannedFiles","verifyCommands"},
                properties=new
                {
                    goal=new {type="string",description="本次要达成的目标（1–2 句白话）"},
                    criteria=new {type="array",description="验收判据列表（怎么算做对，鼓励含至少 1 条反例，1–20 项）",items=new {type="string"}},
                    outOfScope=new {type="array",description="明确不碰的范围或保留项（可为空数组）",items=new {type="string"}},
                    plannedFiles=new {type="array",description="预计新增或修改的项目相对路径清单（可为空数组）",items=new {type="string"}},
                    verifyCommands=new {type="array",description="计划执行完成后拟运行的验证命令清单（可为空数组）",items=new {type="string"}}
                }
            }
        }
    };
}
