using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// T-98, R-22, R-27, D-89 (#156, #175, #178). Structured project plan contract for Longe Agent.
// Locks goal, 3-tier criteria (command / cold_review / manual), text out-of-scope + structured
// outOfScopePaths, planned files and verify commands as an execution reference and post-turn
// transparent comparison baseline. NEVER blocks edits or commands permitted by the user's chosen
// access mode (distinct from 六辔 名契 / 约定卡).
internal sealed record PlanCriterion(
    string Text,
    string Mode="manual",
    string? VerifyCommand=null);

internal sealed record ProjectPlanDraft(
    string Goal,
    string[] Criteria,
    string[] OutOfScope,
    string[] PlannedFiles,
    string[] VerifyCommands,
    PlanCriterion[]? StructuredCriteria=null,
    string[]? OutOfScopePaths=null,
    string? AmendReason=null,
    long? SupersedesPlanSeq=null)
{
    internal PlanCriterion[] EffectiveCriteria()=>
        StructuredCriteria is { Length:>0 }
            ? StructuredCriteria
            : Criteria.Select(c=>new PlanCriterion(c,"manual",null)).ToArray();

    internal string[] EffectiveOutOfScopePaths()=>OutOfScopePaths ?? [];
}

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
    string ExecutionRequestId,
    PlanCriterion[]? StructuredCriteria=null,
    string[]? OutOfScopePaths=null,
    long? SupersedesPlanSeq=null,
    string? AmendReason=null)
{
    internal PlanCriterion[] EffectiveCriteria()=>
        StructuredCriteria is { Length:>0 }
            ? StructuredCriteria
            : Criteria.Select(c=>new PlanCriterion(c,"manual",null)).ToArray();

    internal string[] EffectiveOutOfScopePaths()=>OutOfScopePaths ?? [];
}

internal sealed record PlanDiffSummary(
    bool GoalChanged,
    string[] AddedCriteria,
    string[] RemovedCriteria,
    string[] AddedOutOfScope,
    string[] RemovedOutOfScope,
    string[] AddedOutOfScopePaths,
    string[] RemovedOutOfScopePaths,
    string[] AddedPlannedFiles,
    string[] RemovedPlannedFiles,
    string[] AddedVerifyCommands,
    string[] RemovedVerifyCommands);

internal static partial class ProjectPlan
{
    internal const string Tool="propose_plan";
    internal const string AmendTool="amend_plan";
    internal const string DecisionKind="projectPlan";
    internal const string AmendDecisionKind="projectPlanAmend";

    internal const string Guide="你当前处于项目「计划模式」。梳理清楚方案后，用 "+Tool
        +" 提交结构化计划契约草案（独占当前步）：写明 goal（1–2 句白话目标）、criteria（三档结构化验收判据："
        +"command 机器实测并尽量绑定 verifyCommand / cold_review 独立冷复核 / manual 人工核对，鼓励含至少 1 条反例）、"
        +"outOfScope（文字说明的不碰范围）、outOfScopePaths（禁止触碰的相对文件路径或目录前缀清单）、"
        +"plannedFiles（预计新增或修改的相对路径）与 verifyCommands（完成后拟跑的验证命令），"
        +"由用户在宿主受信确认页核对并决定是否按指定权限直接执行。";

    internal const string AmendGuide="当前任务绑定了冻结计划契约。若执行中发现原计划有误或确需正当偏离，可调用只读独占工具 "+AmendTool
        +"（必填 reason 偏离理由及修订后的契约字段），由用户在宿主受信确认页对照新旧差异后决定是否批准修订；修订绝不扩大访问权限。";

    internal sealed record RawPlanArgs(
        string Goal,
        JsonElement[] Criteria,
        string[] OutOfScope,
        string[] PlannedFiles,
        string[] VerifyCommands,
        string[]? OutOfScopePaths=null,
        string? Reason=null);

    [GeneratedRegex(@"\s+",RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"^(?:\s+(?:\d*>&\d+|\d*>>?\s*[^\s|&;<>'""`$()]+|&>>?\s*[^\s|&;<>'""`$()]+))+\s*$",RegexOptions.CultureInvariant)]
    private static partial Regex OutputRedirectionsOnly();

    [GeneratedRegex(@"&&|\|\||;|\||\r?\n")]
    private static partial Regex RoughCommandSegments();

    private static ModelError Invalid()=>new("INVALID_TOOL_ARGUMENTS",true);
    private static bool ValidText(string? s,int max)=>!string.IsNullOrWhiteSpace(s) && s.Length<=max && !s.Contains('\0');

    internal static string NormalizeRelPath(string raw)
    {
        var clean=raw.Trim().Replace('\\','/');
        while (clean.StartsWith("./",StringComparison.Ordinal)) clean=clean[2..];
        clean=clean.TrimEnd('/');
        return clean;
    }

    // D-89 (#175). Resolve a recorded tool path relative to projectRoot without suffix false matches.
    // Outside-project rooted paths return null and are NEVER treated as in-plan.
    internal static string? TryRelativeToRoot(string raw,string? projectRoot)
    {
        var trimmed=raw.Trim().Replace('\\','/');
        if (trimmed.Length==0) return null;
        if (!Path.IsPathRooted(trimmed)) return NormalizeRelPath(trimmed);
        if (string.IsNullOrWhiteSpace(projectRoot)) return null;
        try
        {
            var normRoot=Wire.Absolute(projectRoot);
            var normPath=Wire.Absolute(trimmed);
            var prefix=normRoot.EndsWith('/') ? normRoot : normRoot+"/";
            if (!normPath.StartsWith(prefix,StringComparison.Ordinal)) return null;
            return NormalizeRelPath(normPath[prefix.Length..]);
        }
        catch (DeskError)
        {
            return null;
        }
    }

    // D-89 (#175). Exact file or directory prefix match for outOfScopePaths.
    internal static bool MatchesOutOfScope(string relPath,IReadOnlyList<string> outOfScopePaths)
    {
        if (string.IsNullOrEmpty(relPath) || outOfScopePaths.Count==0) return false;
        var norm=NormalizeRelPath(relPath);
        foreach (var rawRule in outOfScopePaths)
        {
            var rule=NormalizeRelPath(rawRule);
            if (rule.Length==0) continue;
            if (string.Equals(norm,rule,StringComparison.Ordinal) ||
                norm.StartsWith(rule+"/",StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool TryCleanList(string[]? items,string field,int min,int maxCount,int maxLen,
        out string[] result,out string? error,bool relativePaths=false,string? projectRoot=null,string tool=Tool)
    {
        result=[];
        error=null;
        if (items==null || items.Length<min || items.Length>maxCount)
        {
            error=$"{tool} 的 {field} 须包含 {min} 到 {maxCount} 项。";
            return false;
        }
        var realRoot=relativePaths && !string.IsNullOrEmpty(projectRoot) ? ProjectTools.Real(projectRoot) : null;
        var list=new List<string>(items.Length);
        foreach (var item in items)
        {
            if (!ValidText(item,maxLen))
            {
                error=$"{tool} 的 {field} 包含空项或超过 {maxLen} 字的项。";
                return false;
            }
            var value=relativePaths ? NormalizeRelPath(item) : item.Trim();
            if (relativePaths && value.StartsWith('/') && realRoot!=null)
            {
                try
                {
                    var real=ProjectTools.Real(value);
                    var prefix=realRoot.EndsWith('/') ? realRoot : realRoot+"/";
                    if (real.StartsWith(prefix,StringComparison.Ordinal))
                        value=NormalizeRelPath(Path.GetRelativePath(realRoot,real));
                }
                catch { }
            }
            if (value.Length==0)
            {
                error=$"{tool} 的 {field} 包含无效空路径。";
                return false;
            }
            if (relativePaths)
            {
                if (value.StartsWith('/') || value.Contains('\0') || value.Any(char.IsControl))
                {
                    error=$"{tool} 的 {field} 只能填写项目内的相对路径，不能使用项目外绝对路径：{item}";
                    return false;
                }
                var parts=value.Split('/');
                if (parts.Any(p=>p is "" or "." or ".."))
                {
                    error=$"{tool} 的 {field} 路径不能包含 . 或 ..：{item}";
                    return false;
                }
            }
            list.Add(value);
        }
        result=[..list];
        return true;
    }

    private static bool TryCleanCriteria(JsonElement[]? items,string tool,out PlanCriterion[] result,out string? error)
    {
        result=[];
        error=null;
        if (items==null || items.Length<1 || items.Length>20)
        {
            error=$"{tool} 的 criteria 须包含 1 到 20 项。";
            return false;
        }
        var list=new List<PlanCriterion>(items.Length);
        foreach (var el in items)
        {
            if (el.ValueKind==JsonValueKind.String)
            {
                var plain=el.GetString();
                if (!ValidText(plain,400))
                {
                    error=$"{tool} 的 criteria 包含空项或超过 400 字的项。";
                    return false;
                }
                list.Add(new PlanCriterion(plain!.Trim(),"manual",null));
                continue;
            }
            if (el.ValueKind!=JsonValueKind.Object)
            {
                error=$"{tool} 的 criteria 每项须为字符串或 {{text, mode, verifyCommand}} 对象。";
                return false;
            }
            string? text=null,mode=null,verifyCmd=null;
            foreach (var prop in el.EnumerateObject())
            {
                var ok=prop.Name switch
                {
                    "text"=>prop.Value.ValueKind==JsonValueKind.String,
                    "mode"=>prop.Value.ValueKind==JsonValueKind.String,
                    "verifyCommand"=>prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null,
                    _=>false
                };
                if (!ok)
                {
                    error=$"{tool} 的 criteria 含不支持的字段或类型：{prop.Name}";
                    return false;
                }
                if (prop.Name=="text") text=prop.Value.GetString();
                else if (prop.Name=="mode") mode=prop.Value.GetString();
                else verifyCmd=prop.Value.ValueKind==JsonValueKind.String ? prop.Value.GetString() : null;
            }
            if (!ValidText(text,400))
            {
                error=$"{tool} 的 criteria 每项须有非空 text（≤ 400 字）。";
                return false;
            }
            string? cleanCmd=null;
            if (!string.IsNullOrWhiteSpace(verifyCmd))
            {
                if (!ValidText(verifyCmd,400))
                {
                    error=$"{tool} 的 criteria.verifyCommand 超过 400 字或含非法字符。";
                    return false;
                }
                cleanCmd=verifyCmd.Trim();
            }
            var resolvedMode=string.IsNullOrWhiteSpace(mode)
                ? (cleanCmd!=null ? "command" : "manual")
                : mode.Trim();
            if (resolvedMode is not ("command" or "cold_review" or "manual"))
            {
                error=$"{tool} 的 criteria.mode 只能是 command、cold_review 或 manual。";
                return false;
            }
            if (resolvedMode!="command") cleanCmd=null;
            list.Add(new PlanCriterion(text!.Trim(),resolvedMode,cleanCmd));
        }
        result=[..list];
        return true;
    }

    internal static ProjectPlanDraft Parse(ToolCall call,string? projectRoot=null)=>
        TryParse(call,out var draft,out _,projectRoot) ? draft! : throw Invalid();

    internal static bool TryParse(ToolCall call,out ProjectPlanDraft? draft,out string? error,string? projectRoot=null)=>
        TryParseInternal(call,Tool,requireReason:false,supersedesPlanSeq:null,projectRoot,out draft,out error);

    internal static ProjectPlanDraft ParseAmend(ToolCall call,ProjectPlanRecord current,string? projectRoot=null)=>
        TryParseAmend(call,current,out var draft,out _,projectRoot) ? draft! : throw Invalid();

    internal static bool TryParseAmend(ToolCall call,ProjectPlanRecord current,out ProjectPlanDraft? draft,out string? error,string? projectRoot=null)=>
        TryParseInternal(call,AmendTool,requireReason:true,supersedesPlanSeq:current.PlanSeq,projectRoot,out draft,out error);

    private static bool TryParseInternal(ToolCall call,string tool,bool requireReason,long? supersedesPlanSeq,
        string? projectRoot,out ProjectPlanDraft? draft,out string? error)
    {
        draft=null;
        error=null;
        if (!Contracts.TryParse<RawPlanArgs>(call,out var args,out var parseErr))
        {
            error=tool+" 参数格式无效："+parseErr;
            return false;
        }
        if (!ValidText(args!.Goal,1000))
        {
            error=tool+" 必须提供非空 goal（≤ 1000 字）。";
            return false;
        }
        string? reason=null;
        if (requireReason)
        {
            if (!ValidText(args.Reason,1000))
            {
                error=tool+" 必须提供非空 reason 偏离理由（≤ 1000 字）。";
                return false;
            }
            reason=args.Reason!.Trim();
        }
        if (!TryCleanCriteria(args.Criteria,tool,out var structured,out error)) return false;
        if (!TryCleanList(args.OutOfScope,"outOfScope",0,20,400,out var outOfScope,out error,tool:tool)) return false;
        var outOfScopePaths=Array.Empty<string>();
        if (args.OutOfScopePaths!=null &&
            !TryCleanList(args.OutOfScopePaths,"outOfScopePaths",0,50,400,out outOfScopePaths,out error,relativePaths:true,projectRoot:projectRoot,tool:tool))
            return false;
        if (!TryCleanList(args.PlannedFiles,"plannedFiles",0,100,400,out var plannedFiles,out error,relativePaths:true,projectRoot:projectRoot,tool:tool)) return false;
        if (!TryCleanList(args.VerifyCommands,"verifyCommands",0,20,400,out var verifyCommands,out error,tool:tool)) return false;
        var distinctOos=outOfScopePaths.Distinct(StringComparer.Ordinal).ToArray();
        draft=new ProjectPlanDraft(
            args.Goal.Trim(),
            structured.Select(c=>c.Text).ToArray(),
            outOfScope,
            plannedFiles.Distinct(StringComparer.Ordinal).ToArray(),
            verifyCommands.Distinct(StringComparer.Ordinal).ToArray(),
            StructuredCriteria:structured,
            OutOfScopePaths:distinctOos.Length>0 ? distinctOos : null,
            AmendReason:reason,
            SupersedesPlanSeq:supersedesPlanSeq);
        return true;
    }

    internal static (int Total,int Command,int ColdReview,int Manual) CriteriaCounts(PlanCriterion[] criteria)
    {
        var cmd=criteria.Count(c=>c.Mode=="command");
        var cold=criteria.Count(c=>c.Mode=="cold_review");
        var manual=criteria.Length-cmd-cold;
        return (criteria.Length,cmd,cold,manual);
    }

    internal static PlanDiffSummary ComputeDiff(ProjectPlanRecord prior,ProjectPlanDraft next)
    {
        static (string[] Added,string[] Removed) DiffSet(IEnumerable<string> oldItems,IEnumerable<string> newItems)
        {
            var oldSet=oldItems.ToHashSet(StringComparer.Ordinal);
            var newSet=newItems.ToHashSet(StringComparer.Ordinal);
            return (newSet.Where(x=>!oldSet.Contains(x)).ToArray(),
                    oldSet.Where(x=>!newSet.Contains(x)).ToArray());
        }
        var (addCrit,remCrit)=DiffSet(prior.Criteria,next.Criteria);
        var (addOos,remOos)=DiffSet(prior.OutOfScope,next.OutOfScope);
        var (addOosP,remOosP)=DiffSet(prior.EffectiveOutOfScopePaths(),next.EffectiveOutOfScopePaths());
        var (addFiles,remFiles)=DiffSet(prior.PlannedFiles,next.PlannedFiles);
        var (addCmds,remCmds)=DiffSet(prior.VerifyCommands,next.VerifyCommands);
        return new PlanDiffSummary(
            !string.Equals(prior.Goal,next.Goal,StringComparison.Ordinal),
            addCrit,remCrit,addOos,remOos,addOosP,remOosP,addFiles,remFiles,addCmds,remCmds);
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

    internal static string FormatPlanMarkdown(ProjectPlanDraft draft,long? planSeq=null)
    {
        var sb=new StringBuilder();
        sb.AppendLine(planSeq.HasValue ? $"### 计划契约 #{planSeq.Value}" : "### 计划契约草案");
        sb.AppendLine("目标："+draft.Goal);
        var crit=draft.EffectiveCriteria();
        if (crit.Length>0)
        {
            sb.AppendLine("验收判据：");
            foreach (var c in crit)
            {
                var tag=c.Mode switch
                {
                    "command"=>string.IsNullOrEmpty(c.VerifyCommand) ? "[机器实测]" : $"[机器实测: `{c.VerifyCommand}`]",
                    "cold_review"=>"[独立冷复核]",
                    _=>"[人工核对]"
                };
                sb.Append("- ").Append(tag).Append(' ').AppendLine(c.Text);
            }
        }
        if (draft.OutOfScope.Length>0)
        {
            sb.AppendLine("明确不碰范围（说明）：");
            foreach (var o in draft.OutOfScope) sb.Append("- ").AppendLine(o);
        }
        var oosPaths=draft.EffectiveOutOfScopePaths();
        if (oosPaths.Length>0)
            sb.AppendLine("禁止触碰路径："+string.Join("、",oosPaths));
        if (draft.PlannedFiles.Length>0)
            sb.AppendLine("拟动文件："+string.Join("、",draft.PlannedFiles));
        if (draft.VerifyCommands.Length>0)
            sb.AppendLine("拟跑验证命令："+string.Join("；",draft.VerifyCommands));
        return sb.ToString().TrimEnd();
    }

    internal static string ActiveContractPrompt(ProjectPlanRecord plan)
    {
        var sb=new StringBuilder();
        var amendTag=plan.SupersedesPlanSeq is { } prev ? $" · 修订自 #{prev}" : "";
        sb.AppendLine($"[当前计划契约 #{plan.PlanSeq}{amendTag}（仅作执行参考与事后核对基准，不替代实时访问模式）]");
        sb.AppendLine("目标："+plan.Goal);
        var crit=plan.EffectiveCriteria();
        if (crit.Length>0)
        {
            sb.AppendLine("验收判据：");
            foreach (var c in crit)
            {
                var tag=c.Mode switch
                {
                    "command"=>string.IsNullOrEmpty(c.VerifyCommand) ? "[实测]" : $"[实测: {c.VerifyCommand}]",
                    "cold_review"=>"[冷复核]",
                    _=>"[人工]"
                };
                sb.Append("- ").Append(tag).Append(' ').AppendLine(c.Text);
            }
        }
        if (plan.OutOfScope.Length>0)
        {
            sb.AppendLine("明确不碰范围：");
            foreach (var o in plan.OutOfScope) sb.Append("- ").AppendLine(o);
        }
        var oosPaths=plan.EffectiveOutOfScopePaths();
        if (oosPaths.Length>0)
            sb.AppendLine("禁止触碰路径（硬核对）："+string.Join("、",oosPaths));
        if (plan.PlannedFiles.Length>0)
            sb.AppendLine("拟动文件："+string.Join("、",plan.PlannedFiles));
        if (plan.VerifyCommands.Length>0)
            sb.AppendLine("拟跑验证命令："+string.Join("；",plan.VerifyCommands));
        return sb.ToString().TrimEnd();
    }

    // D-89 (#175, #180). Classify whether an executed command matches a planned command cleanly
    // or uses a shell downgrade wrapper (||, ;, unguarded |, background &) or narrowed arguments (--filter).
    internal static (bool Matched,ShellWrapKind Wrap) ClassifyCommand(string executedCommand,string plannedCommand)
    {
        var ran=MultiSpaceRegex().Replace(executedCommand.Trim()," ");
        var plan=MultiSpaceRegex().Replace(plannedCommand.Trim()," ");
        if (plan.Length==0 || ran.Length==0) return (false,ShellWrapKind.Clean);
        // Verbatim exact match (also allows planned commands that legitimately contain pipes).
        if (string.Equals(ran,plan,StringComparison.Ordinal))
            return (true,ShellWrapKind.Clean);

        var unsafeWrap=DetectUnsafeShellWrap(executedCommand);
        if (unsafeWrap!=ShellWrapKind.Clean)
        {
            var mentions=RoughCommandSegments().Split(ran).Select(p=>p.Trim().TrimEnd('&').Trim())
                .Any(part=>string.Equals(part,plan,StringComparison.Ordinal) ||
                    part.StartsWith(plan+" ",StringComparison.Ordinal));
            return mentions ? (true,unsafeWrap) : (false,ShellWrapKind.Clean);
        }

        // Only safe `&&` chains remain. Every segment in `A && B` must exit 0 for bash to exit 0.
        var andSegments=SplitOnAnd(ran);
        // Output redirections (`2>&1`, `> build.log`) keep the exit status and the test scope, so they are
        // not narrowed arguments. Input redirection (`< file`) changes what the command reads and is not skipped.
        if (andSegments.Any(seg=>string.Equals(seg,plan,StringComparison.Ordinal) ||
                seg.StartsWith(plan+" ",StringComparison.Ordinal) && OutputRedirectionsOnly().IsMatch(seg[plan.Length..])))
            return (true,ShellWrapKind.Clean);
        if (andSegments.Any(seg=>seg.StartsWith(plan+" ",StringComparison.Ordinal)))
            return (true,ShellWrapKind.NarrowedArgs);
        return (false,ShellWrapKind.Clean);
    }

    internal static bool MatchesCommand(string executedCommand,string plannedCommand)=>
        ClassifyCommand(executedCommand,plannedCommand) is (true,ShellWrapKind.Clean);

    private static ShellWrapKind DetectUnsafeShellWrap(string raw)
    {
        var inSingle=false;
        var inDouble=false;
        var escaped=false;
        ShellWrapKind? detected=null;
        void Record(ShellWrapKind kind)
        {
            // Priority: orElse > semicolon > unguardedPipe > background.
            if (detected==null || kind<detected.Value) detected=kind;
        }
        for (int i=0;i<raw.Length;i++)
        {
            var ch=raw[i];
            if (escaped) { escaped=false; continue; }
            if (ch=='\\' && !inSingle) { escaped=true; continue; }
            if (ch=='\'' && !inDouble) { inSingle=!inSingle; continue; }
            if (ch=='"' && !inSingle) { inDouble=!inDouble; continue; }
            if (inSingle || inDouble) continue;

            if (ch=='\n' || ch==';') { Record(ShellWrapKind.Semicolon); continue; }
            if (ch=='|')
            {
                if (i+1<raw.Length && raw[i+1]=='|') { Record(ShellWrapKind.OrElse); i++; }
                else Record(ShellWrapKind.UnguardedPipe);
                continue;
            }
            if (ch=='&')
            {
                if (i+1<raw.Length && raw[i+1]=='&') { i++; continue; }
                // Allow fd redirections such as `2>&1`, `>&2`, `&>`.
                var prevIsRedirect=i>0 && raw[i-1] is '>' or '<';
                var nextIsRedirect=i+1<raw.Length && raw[i+1]=='>';
                if (!prevIsRedirect && !nextIsRedirect) Record(ShellWrapKind.Background);
            }
        }
        return detected ?? ShellWrapKind.Clean;
    }

    private static string[] SplitOnAnd(string text)
    {
        var parts=new List<string>();
        var cur=new StringBuilder();
        var inSingle=false;
        var inDouble=false;
        var escaped=false;
        for (int i=0;i<text.Length;i++)
        {
            var ch=text[i];
            if (escaped) { cur.Append(ch); escaped=false; continue; }
            if (ch=='\\' && !inSingle) { cur.Append(ch); escaped=true; continue; }
            if (ch=='\'' && !inDouble) { inSingle=!inSingle; cur.Append(ch); continue; }
            if (ch=='"' && !inSingle) { inDouble=!inDouble; cur.Append(ch); continue; }
            if (!inSingle && !inDouble && ch=='&' && i+1<text.Length && text[i+1]=='&')
            {
                var seg=cur.ToString().Trim();
                if (seg.Length>0) parts.Add(seg);
                cur.Clear();
                i++;
                continue;
            }
            cur.Append(ch);
        }
        var last=cur.ToString().Trim();
        if (last.Length>0) parts.Add(last);
        return [..parts];
    }

    private static JsonArray StrArr(params string[] values)=>new(values.Select(v=>(JsonNode)JsonValue.Create(v)!).ToArray());

    private static JsonObject CriteriaItemSchema()=>new()
    {
        ["type"]="object",
        ["additionalProperties"]=false,
        ["required"]=StrArr("text","mode"),
        ["properties"]=new JsonObject
        {
            ["text"]=new JsonObject { ["type"]="string", ["description"]="具体可判对错的验收判据（鼓励含至少 1 条反例）" },
            ["mode"]=new JsonObject { ["type"]="string", ["enum"]=StrArr("command","cold_review","manual"), ["description"]="核验方式：command（机器命令实测）、cold_review（独立冷复核）或 manual（人工核对）" },
            ["verifyCommand"]=new JsonObject { ["type"]="string", ["description"]="当 mode=command 时，绑定 verifyCommands 中对应的验证命令原文" }
        }
    };

    internal static JsonObject Schema()=>new()
    {
        ["type"]="function",
        ["function"]=new JsonObject
        {
            ["name"]=Tool,
            ["description"]="在项目计划模式下提交结构化计划契约草案（严格只读、独占当前步），供用户在宿主受信确认页核对并决定是否按选定权限执行。",
            ["parameters"]=new JsonObject
            {
                ["type"]="object",
                ["additionalProperties"]=false,
                ["required"]=StrArr("goal","criteria","outOfScope","plannedFiles","verifyCommands"),
                ["properties"]=new JsonObject
                {
                    ["goal"]=new JsonObject { ["type"]="string", ["description"]="本次要达成的目标（1–2 句白话）" },
                    ["criteria"]=new JsonObject { ["type"]="array", ["description"]="三档结构化验收判据列表（1–20 项，也兼容纯字符串）", ["items"]=CriteriaItemSchema() },
                    ["outOfScope"]=new JsonObject { ["type"]="array", ["description"]="明确不碰的范围说明（可为空数组）", ["items"]=new JsonObject { ["type"]="string" } },
                    ["outOfScopePaths"]=new JsonObject { ["type"]="array", ["description"]="明确禁止触碰的项目相对路径或目录前缀清单（可为空数组，供回合核对卡机械核对）", ["items"]=new JsonObject { ["type"]="string" } },
                    ["plannedFiles"]=new JsonObject { ["type"]="array", ["description"]="预计新增或修改的项目相对路径清单（可为空数组）", ["items"]=new JsonObject { ["type"]="string" } },
                    ["verifyCommands"]=new JsonObject { ["type"]="array", ["description"]="计划执行完成后拟运行的验证命令清单（可为空数组）", ["items"]=new JsonObject { ["type"]="string" } }
                }
            }
        }
    };

    internal static JsonObject AmendSchema()=>new()
    {
        ["type"]="function",
        ["function"]=new JsonObject
        {
            ["name"]=AmendTool,
            ["description"]="在绑定冻结计划契约的执行轮中提交修订草案（严格只读、独占当前步，必填偏离理由），供用户在宿主受信确认页核对与原计划的差异；批准仅更新契约基准，绝不扩大访问权限。",
            ["parameters"]=new JsonObject
            {
                ["type"]="object",
                ["additionalProperties"]=false,
                ["required"]=StrArr("reason","goal","criteria","outOfScope","plannedFiles","verifyCommands"),
                ["properties"]=new JsonObject
                {
                    ["reason"]=new JsonObject { ["type"]="string", ["description"]="为何需要修订原计划的客观理由（必填）" },
                    ["goal"]=new JsonObject { ["type"]="string", ["description"]="修订后的目标（1–2 句白话）" },
                    ["criteria"]=new JsonObject { ["type"]="array", ["description"]="修订后的三档结构化验收判据列表（1–20 项）", ["items"]=CriteriaItemSchema() },
                    ["outOfScope"]=new JsonObject { ["type"]="array", ["description"]="修订后的明确不碰范围说明（可为空数组）", ["items"]=new JsonObject { ["type"]="string" } },
                    ["outOfScopePaths"]=new JsonObject { ["type"]="array", ["description"]="修订后的禁止触碰相对路径或目录前缀清单（可为空数组）", ["items"]=new JsonObject { ["type"]="string" } },
                    ["plannedFiles"]=new JsonObject { ["type"]="array", ["description"]="修订后的预计改动项目相对路径清单（可为空数组）", ["items"]=new JsonObject { ["type"]="string" } },
                    ["verifyCommands"]=new JsonObject { ["type"]="array", ["description"]="修订后的验证命令清单（可为空数组）", ["items"]=new JsonObject { ["type"]="string" } }
                }
            }
        }
    };
}
