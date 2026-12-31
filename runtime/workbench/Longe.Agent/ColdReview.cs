using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// D-85, D-89, R-8, R-10, R-21, R-22 (#159, #176, #178, #179, #180).
// Pure decision core mirrored 1-to-1 by formal/Formal/ColdReview.lean (308 exhaustive vectors).
internal enum ColdReviewOriginKind { CrossVendorCrossFamily, SameEndpointCrossFamily, SameOrigin }
internal enum ColdReviewAdmitVerdict { Allow, DenyGroup, DenyBlocked, DenyDegraded, DenyOutbound, DenySameOrigin }
internal enum ColdReviewRunStatus { None, Running, Completed, Stopped, Failed, Interrupted }

internal static class ColdReviewStatusRules
{
    internal static bool IsTerminal(ColdReviewRunStatus status)=>
        status is ColdReviewRunStatus.Completed or ColdReviewRunStatus.Stopped or ColdReviewRunStatus.Failed or ColdReviewRunStatus.Interrupted;

    internal static ColdReviewRunStatus Transition(ColdReviewRunStatus current,ColdReviewRunStatus next)=>
        IsTerminal(current) ? current : next;

    internal static string ToWire(ColdReviewRunStatus status)=>status switch
    {
        ColdReviewRunStatus.Running=>"running",
        ColdReviewRunStatus.Completed=>"completed",
        ColdReviewRunStatus.Stopped=>"stopped",
        ColdReviewRunStatus.Failed=>"failed",
        ColdReviewRunStatus.Interrupted=>"interrupted",
        _=>"none"
    };
}

internal static class ColdReviewDecisions
{
    internal static ColdReviewOriginKind ClassifyOrigin(bool sameEndpoint,bool sameFamily)=>
        sameFamily ? ColdReviewOriginKind.SameOrigin :
        sameEndpoint ? ColdReviewOriginKind.SameEndpointCrossFamily :
        ColdReviewOriginKind.CrossVendorCrossFamily;

    internal static ColdReviewAdmitVerdict Gate(
        bool isGroup,bool blocked,bool degraded,bool confirmDegraded,
        bool reqOutbound,bool confirmOutbound,bool sameOrigin,bool confirmSameOrigin)
    {
        if (isGroup) return ColdReviewAdmitVerdict.DenyGroup;
        if (blocked) return ColdReviewAdmitVerdict.DenyBlocked;
        if (degraded && !confirmDegraded) return ColdReviewAdmitVerdict.DenyDegraded;
        if (reqOutbound && !confirmOutbound) return ColdReviewAdmitVerdict.DenyOutbound;
        if (sameOrigin && !confirmSameOrigin) return ColdReviewAdmitVerdict.DenySameOrigin;
        return ColdReviewAdmitVerdict.Allow;
    }

    internal static (string Code,string Label) OriginMeta(ColdReviewOriginKind kind)=>kind switch
    {
        ColdReviewOriginKind.CrossVendorCrossFamily=>("cross_vendor_cross_family","跨厂商跨家族"),
        ColdReviewOriginKind.SameEndpointCrossFamily=>("same_endpoint_cross_family","同端点跨家族"),
        _=>("same_origin","同源同模型")
    };

    // #176. Extract canonical model family stripping aggregator/proxy route prefixes
    // (e.g. "openrouter/anthropic/claude-sonnet-4" and "anthropic/claude-sonnet-4" both -> "claude").
    internal static string ExtractModelFamily(string? modelId,string? label=null)
    {
        var raw=(modelId ?? "").Trim();
        if (raw.Length==0) return (label ?? "").Trim().ToLowerInvariant();
        var slash=raw.LastIndexOf('/');
        var leaf=(slash>=0 ? raw[(slash+1)..] : raw).Trim().ToLowerInvariant();
        var colon=leaf.IndexOf(':');
        if (colon>0) leaf=leaf[..colon];
        // Vendor-prefixed ids such as Bedrock's `us.anthropic.claude-sonnet-4-v1` or `meta.llama3-70b`
        // name the family in a later dot-separated segment; check every segment before falling back.
        foreach (var segment in leaf.Split('.',StringSplitOptions.RemoveEmptyEntries))
        {
            var family=KnownFamily(segment);
            if (family!=null) return family;
        }
        return leaf;
    }

    private static string? KnownFamily(string segment)
    {
        if (segment.StartsWith("claude",StringComparison.Ordinal) || segment=="anthropic") return "claude";
        if (segment.StartsWith("gpt-",StringComparison.Ordinal) || segment.StartsWith("chatgpt-",StringComparison.Ordinal) ||
            segment=="openai" || Regex.IsMatch(segment,@"^o[1-9](?:[-.]|$)")) return "openai";
        if (segment.StartsWith("deepseek",StringComparison.Ordinal)) return "deepseek";
        if (segment.StartsWith("gemini",StringComparison.Ordinal)) return "gemini";
        if (segment.StartsWith("qwen",StringComparison.Ordinal)) return "qwen";
        if (segment.StartsWith("glm",StringComparison.Ordinal)) return "glm";
        if (segment.StartsWith("kimi",StringComparison.Ordinal) || segment.StartsWith("moonshot",StringComparison.Ordinal)) return "kimi";
        if (segment.StartsWith("minimax",StringComparison.Ordinal)) return "minimax";
        if (segment.StartsWith("llama",StringComparison.Ordinal) || segment=="meta") return "llama";
        if (segment.StartsWith("mistral",StringComparison.Ordinal) || segment.StartsWith("codestral",StringComparison.Ordinal)) return "mistral";
        if (segment.StartsWith("grok",StringComparison.Ordinal)) return "grok";
        return null;
    }
}

// #176. Deterministic verbatim citation verifier (translating 六辔 R-41 / D-79).
// Checks every backticked file path (and optional inline quote) cited by the cold reviewer
// against the files actually present in the review package or read via read-only probes.
internal static partial class ColdReviewCitations
{
    [GeneratedRegex(@"`([A-Za-z0-9_.\-]+(?:/[A-Za-z0-9_.\-]+)+\.[A-Za-z0-9]+)(?::(\d+(?:-\d+)?))?`",RegexOptions.CultureInvariant)]
    private static partial Regex CitedPathRegex();

    [GeneratedRegex(@"「([^「」\r\n]{4,160})」",RegexOptions.CultureInvariant)]
    private static partial Regex QuoteRegex();

    internal static ColdReviewCitation[] Verify(string text,IReadOnlyDictionary<string,string> knownFiles)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var list=new List<ColdReviewCitation>();
        foreach (var rawLine in text.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n'))
        {
            var matches=CitedPathRegex().Matches(rawLine);
            if (matches.Count==0) continue;
            var quoteMatch=QuoteRegex().Match(rawLine);
            var quote=quoteMatch.Success ? quoteMatch.Groups[1].Value.Trim() : null;
            foreach (Match m in matches)
            {
                var norm=ProjectPlan.NormalizeRelPath(m.Groups[1].Value);
                if (norm.Length==0) continue;
                var key=quote==null ? norm : norm+"|"+quote;
                if (!seen.Add(key)) continue;

                if (!knownFiles.TryGetValue(norm,out var content))
                {
                    list.Add(new ColdReviewCitation(norm,Verified:false,"复核包与只读查证中未见此路径",quote));
                    continue;
                }
                if (quote!=null)
                {
                    var found=content.Contains(quote,StringComparison.Ordinal);
                    list.Add(new ColdReviewCitation(norm,Verified:found,
                        found ? "路径与原文片段已核实" : "路径存在，但未在已读内容中逐字找到该引文",quote));
                }
                else
                {
                    list.Add(new ColdReviewCitation(norm,Verified:true,"路径已核实存在于复核包或已读探针"));
                }
                if (list.Count>=30) return [..list];
            }
        }
        return [..list];
    }
}

internal sealed record ColdReviewPreviewInput(string Session,string Task,string? Model=null);
internal sealed record ColdReviewStartInput(
    string Session,
    string Task,
    string Model,
    string Perspective="find_holes",
    bool ConfirmCrossDestination=false,
    bool ConfirmDegraded=false,
    bool ConfirmSameOrigin=false);

internal sealed record NormsCheckupPreviewInput(string Session);
internal sealed record NormsCheckupStartInput(
    string Session,
    string Model,
    bool ConfirmCrossDestination=false);

internal sealed record ColdReviewCandidate(
    string Id,
    string Label,
    string Destination,
    bool External,
    bool DifferentVendor,
    bool RequiresOutboundConsent,
    bool ReadsProject=false,
    string OriginKind="cross_vendor_cross_family",
    string OriginLabel="跨厂商跨家族",
    bool SameOrigin=false,
    bool RequiresSameOriginConsent=false);

internal sealed record ColdReviewView(
    string ReviewId,
    string Task,
    string Perspective,
    string ModelId,
    string ModelLabel,
    string Destination,
    bool Degraded,
    string Status,
    string Text,
    string? Code,
    Usage? Usage,
    long Seq,
    string OriginKind="cross_vendor_cross_family",
    string OriginLabel="跨厂商跨家族",
    bool SameOrigin=false,
    string[]? TruncatedFiles=null,
    string[]? ReadAudit=null,
    ColdReviewCitation[]? Citations=null,
    string TriageStatus="open",
    string? TriageReason=null,
    long? PlanSeq=null);

internal sealed record NormsCheckupView(
    string CheckupId,
    string ModelId,
    string ModelLabel,
    string Destination,
    string Status,
    string Text,
    string? Code,
    Usage? Usage,
    long Seq,
    string[]? StalePaths=null,
    int ConflictCount=0);

public sealed partial class AgentDesk
{
    private sealed class ColdReviewRun(string reviewId,string task,string perspective,string modelId,
        string modelLabel,string destination,bool degraded,ColdReviewOriginKind originKind,
        string[] truncatedFiles,IReadOnlyDictionary<string,string> knownFiles,string grantRevision,bool isNormsCheckup=false)
    {
        internal string ReviewId { get; } = reviewId;
        internal string GrantRevision { get; } = grantRevision;
        internal string Task { get; } = task;
        internal string Perspective { get; } = perspective;
        internal string ModelId { get; } = modelId;
        internal string ModelLabel { get; } = modelLabel;
        internal string Destination { get; } = destination;
        internal bool Degraded { get; } = degraded;
        internal ColdReviewOriginKind OriginKind { get; } = originKind;
        internal string[] TruncatedFiles { get; } = truncatedFiles;
        internal Dictionary<string,string> KnownFiles { get; } = new(knownFiles,StringComparer.Ordinal);
        internal bool IsNormsCheckup { get; } = isNormsCheckup;
        internal CancellationTokenSource Cancel { get; } = new();
    }

    private readonly Dictionary<string,ColdReviewRun> activeColdReviews=new(StringComparer.Ordinal);
    private const int ColdReviewMaxSteps=12;
    private const int ColdReviewMaxFileBytes=256*1024;

    private sealed record TurnPackage(
        string Goal,
        string? PlanText,
        ProjectPlanRecord? ActivePlan,
        ProjectPlanDraft? PendingPlanDraft,
        (string Path,string[] StepKeys)[] ModifiedFiles,
        string[] UnregisteredFiles,
        (string Command,string Brief,bool Failed)[] Commands,
        string? AuthorDestination,
        string? AuthorModel,
        long? PlanSeq);

    private bool IsWaitingOnProjectPlan(Conversation s,string taskId)=>
        s.Phase==JobState.Waiting && active.TryGetValue(s.Id,out var liveJob) &&
        liveJob.Id==taskId && liveJob.Pending?.ProjectPlan!=null;

    private TurnPackage ExtractTurnPackage(Conversation s,string taskId)
    {
        var accepted=s.Events.FirstOrDefault(e=>e.Item.Kind=="accepted" && e.Item.Task==taskId)
            ?? throw new DeskError("NO_TURN");
        if (string.Equals(accepted.Item.Executor,"liupei",StringComparison.Ordinal))
            throw new DeskError("DENIED");
        var waitingPlan=IsWaitingOnProjectPlan(s,taskId);
        if (!waitingPlan && !s.Events.Any(e=>e.Item.Task==taskId && Conversation.Ended(e)))
            throw new DeskError("BUSY");

        var tools=new Dictionary<string,(string Code,string Text)>(StringComparer.Ordinal);
        var modifiedOrder=new List<string>();
        var modifiedSteps=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        var commands=new List<(string Command,string Brief,bool Failed)>();
        var unregistered=new List<string>();
        string? planText=null;
        ProjectPlanRecord? activePlan=accepted.Item.ProjectPlan;
        ProjectPlanDraft? pendingDraft=null;
        long? planSeq=activePlan?.PlanSeq;
        string? authorDestination=null;
        string? authorModel=null;

        foreach (var entry in s.Events)
        {
            var e=entry.Item;
            if (e.Task!=taskId) continue;
            if (e.Kind=="modelIntent")
            {
                authorDestination=e.Options?.Destination ?? authorDestination;
                authorModel=e.Model ?? authorModel;
            }
            else if (e.Kind=="plan" && !string.IsNullOrWhiteSpace(e.Text))
            {
                planText=e.Text;
            }
            else if (e.Kind=="projectPlanReview" && e.ProjectPlanDraft!=null)
            {
                pendingDraft=e.ProjectPlanDraft;
                planSeq=entry.Seq;
                planText=ProjectPlan.FormatPlanMarkdown(e.ProjectPlanDraft,entry.Seq);
            }
            else if (e.Kind=="projectPlanAmended" && e.ProjectPlan!=null)
            {
                activePlan=e.ProjectPlan;
                planSeq=e.ProjectPlan.PlanSeq;
            }
            else if (e.Kind=="workspaceDiff" && e.WorkspaceDiff is { GitAvailable:true, ChangedPaths.Length:>0 })
            {
                unregistered.Clear();
                unregistered.AddRange(e.WorkspaceDiff.ChangedPaths.Select(ProjectPlan.NormalizeRelPath));
            }
            else if (e.Kind=="hostVerifyResult" && e.HostVerify is { } hv)
            {
                commands.Add((hv.Command,$"[宿主独立复验] 退出码 {hv.ExitCode?.ToString() ?? "超时"} · {hv.Duration}",hv.Failed));
            }
            else if (e.Kind=="tool" && !string.IsNullOrEmpty(e.Step) && !string.IsNullOrEmpty(e.Code))
            {
                tools[e.Step]=(e.Code,e.Text);
            }
            else if (e.Kind=="toolResult" && !string.IsNullOrEmpty(e.Step) && tools.TryGetValue(e.Step,out var meta))
            {
                var failed=e.Code=="TOOL_FAILED";
                if (meta.Code is ProjectTools.WriteFile or ProjectTools.Edit && !failed)
                {
                    var prefix=meta.Code==ProjectTools.WriteFile ? "写入 " : "修改 ";
                    var rel=meta.Text.StartsWith(prefix,StringComparison.Ordinal) ? meta.Text[prefix.Length..].Trim() : meta.Text.Trim();
                    if (!modifiedSteps.TryGetValue(rel,out var steps))
                    {
                        steps=[];
                        modifiedSteps[rel]=steps;
                        modifiedOrder.Add(rel);
                    }
                    steps.Add(e.Step);
                }
                else if (meta.Code==ProjectTools.Run &&
                    (e.Text.StartsWith("退出码 ",StringComparison.Ordinal) || e.Text.StartsWith("超过 ",StringComparison.Ordinal)))
                {
                    var cmd=meta.Text.StartsWith("运行 ",StringComparison.Ordinal) ? meta.Text[3..].Trim() : meta.Text.Trim();
                    commands.Add((cmd,e.Text,failed));
                }
            }
        }

        var modified=modifiedOrder.Select(p=>(p,modifiedSteps[p].ToArray())).ToArray();
        var regSet=modifiedOrder.Select(ProjectPlan.NormalizeRelPath).ToHashSet(StringComparer.Ordinal);
        var extraUnreg=unregistered.Where(p=>p.Length>0 && !regSet.Contains(p)).Distinct(StringComparer.Ordinal).ToArray();
        if (modified.Length==0 && extraUnreg.Length==0 && string.IsNullOrWhiteSpace(planText))
            throw new DeskError("NO_TURN");
        return new TurnPackage(accepted.Item.Text,planText,activePlan,pendingDraft,modified,extraUnreg,
            [..commands],authorDestination,authorModel,planSeq);
    }

    private (bool Degraded,string? Blocked,string? BlockReason,string[] MissingFiles,string[] TruncatedFiles,
        Dictionary<string,string> KnownFiles,string PackageText)
        BuildColdReviewPackage(Conversation s,TurnPackage pkg)
    {
        var sb=new StringBuilder();
        var knownFiles=new Dictionary<string,string>(StringComparer.Ordinal);
        var truncatedFiles=new List<string>();

        sb.AppendLine("## 原始目标与约束");
        sb.AppendLine(string.IsNullOrWhiteSpace(pkg.Goal) ? "（无文字目标）" : pkg.Goal);
        sb.AppendLine();

        // #176. Always inject the full frozen ProjectPlanRecord (Goal, 3-tier Criteria, OutOfScope,
        // OutOfScopePaths, PlannedFiles, VerifyCommands) so the cold reviewer verifies against the contract.
        if (pkg.ActivePlan is { } plan)
        {
            sb.AppendLine("## 冻结计划契约（权威对照基准）");
            sb.AppendLine(ProjectPlan.ActiveContractPrompt(plan));
            sb.AppendLine();
        }

        sb.AppendLine("## 本轮命令执行记录");
        if (pkg.Commands.Length==0)
        {
            sb.AppendLine("（本轮未运行命令）");
        }
        else
        {
            foreach (var (cmd,brief,failed) in pkg.Commands)
                sb.Append("- `").Append(cmd).Append("` → ").Append(brief).AppendLine(failed ? " [失败]" : "");
        }
        sb.AppendLine();

        if (pkg.ModifiedFiles.Length==0 && pkg.UnregisteredFiles.Length==0)
        {
            sb.AppendLine("## 待复核计划草案");
            sb.AppendLine(pkg.PlanText);
            return (false,null,null,[],[],knownFiles,sb.ToString().TrimEnd());
        }

        var hasAllDiffs=pkg.ModifiedFiles.Length>0 &&
            pkg.UnregisteredFiles.Length==0 &&
            pkg.ModifiedFiles.All(f=>f.StepKeys.All(k=>outputs.ContainsKey((s.Id,k))));
        if (hasAllDiffs)
        {
            sb.AppendLine("## 本轮改动文件差异（内存 diff）");
            foreach (var (path,stepKeys) in pkg.ModifiedFiles)
            {
                var norm=ProjectPlan.NormalizeRelPath(path);
                var diffBuf=new StringBuilder();
                sb.AppendLine($"### {path}");
                foreach (var stepKey in stepKeys)
                {
                    var diff=outputs[(s.Id,stepKey)].TrimEnd();
                    diffBuf.AppendLine(diff);
                    sb.AppendLine("```diff");
                    sb.AppendLine(diff);
                    sb.AppendLine("```");
                }
                knownFiles[norm]=diffBuf.ToString();
            }
            return (false,null,null,[],[],knownFiles,sb.ToString().TrimEnd());
        }

        // Degraded mode (evicted/restarted diff OR unregistered command-modified files) -> read current files on disk.
        if (s.Workspace.Length==0 || !TryGetPresentWorkspace(s.Workspace,false,out var presentRoot))
        {
            return (true,"FOLDER","项目目录已移动、不可用或已撤权，无法读取改动文件。请重新选择项目文件夹。",[],[],knownFiles,"");
        }
        string validRoot;
        try
        {
            validRoot=ProjectFile.RootPath(presentRoot);
            if (validRoot!=presentRoot || Wire.Digest(new WorkspaceScopePayload(validRoot,Longe.LocalStorage.LocalPathProbe.Inspect(validRoot).Identity))!=s.Workspace)
                return (true,"FOLDER","项目目录已移动或不再可用，请重新选择项目文件夹。",[],[],knownFiles,"");
        }
        catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException)
        {
            return (true,"FOLDER","项目目录已移动或不再可用，请重新选择项目文件夹。",[],[],knownFiles,"");
        }

        var allRelFiles=pkg.ModifiedFiles.Select(f=>f.Path)
            .Concat(pkg.UnregisteredFiles)
            .Select(ProjectPlan.NormalizeRelPath)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var missing=new List<string>();
        sb.AppendLine("## 改动文件的当前工作区内容（注意：本轮原始 diff 已不在内存或包含命令产生的未登记改动，以下为受影响文件的当前文件内容，非该轮原始 diff，可能包含后续轮次或手动修改）");
        foreach (var rel in allRelFiles)
        {
            try
            {
                var full=ProjectTools.Real(Path.Combine(validRoot,rel));
                if (!(full==validRoot || full.StartsWith(validRoot.EndsWith('/') ? validRoot : validRoot+"/",StringComparison.Ordinal)) ||
                    !File.Exists(full))
                {
                    missing.Add(rel);
                    continue;
                }
                // Read at most a little past the cap: an unregistered change can be a large build output.
                long rawBytes;
                byte[] raw;
                using (var stream=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.ReadWrite))
                {
                    rawBytes=stream.Length;
                    raw=new byte[(int)Math.Min(rawBytes,ColdReviewMaxFileBytes+4L)];
                    stream.ReadExactly(raw);
                }
                // #176. UTF-8 rune-safe decoding & clipping (never slice mid-codepoint and never truncate silently).
                string decoded;
                try { decoded=Wire.Utf8.GetString(raw); }
                catch (DecoderFallbackException) { decoded=Encoding.UTF8.GetString(raw); }
                string text;
                var wasTruncated=false;
                var includedBytes=rawBytes;
                if (rawBytes>ColdReviewMaxFileBytes)
                {
                    text=PinnedInstructions.ClipUtf8(decoded,ColdReviewMaxFileBytes);
                    includedBytes=Wire.Utf8.GetByteCount(text);
                    wasTruncated=true;
                    truncatedFiles.Add($"{rel}（{includedBytes}/{rawBytes} 字节）");
                }
                else
                {
                    text=decoded;
                }
                knownFiles[rel]=text;
                var tag=wasTruncated
                    ? $"当前工作区文件 · 原始 {rawBytes} 字节，已截断至前 {includedBytes} 字节，省略 {Math.Max(0,rawBytes-includedBytes)} 字节"
                    : $"当前工作区文件 · {rawBytes} 字节";
                sb.AppendLine($"### {rel}（{tag}）");
                sb.AppendLine("```");
                sb.AppendLine(text.TrimEnd());
                sb.AppendLine("```");
            }
            catch
            {
                missing.Add(rel);
            }
        }
        if (missing.Count>0)
        {
            return (true,"MISSING_FILES","以下受影响文件已不存在或不可读取："+string.Join("、",missing),[..missing],[],knownFiles,"");
        }
        return (true,null,null,[],[..truncatedFiles],knownFiles,sb.ToString().TrimEnd());
    }

    // D-85, D-89, R-21. Concrete single models ONLY (strictly excludes GroupModel smart routing).
    // Classifies true 3-tier diversity (endpoint + model family) and sorts CrossVendorCrossFamily first.
    private ColdReviewCandidate[] ColdReviewModels(Conversation s,string? authorDestination,string? authorModel)
    {
        var grant=View(s).Grant;
        var currentModel=Resolve(s);
        var authorDest=authorDestination ?? currentModel?.Profile.Destination ?? "";
        var effectiveAuthorModel=authorModel ?? s.Model;
        var authorFamily=ColdReviewDecisions.ExtractModelFamily(effectiveAuthorModel,currentModel?.Profile.Label);
        var projectReadable=projectTools && s.Workspace.Length>0 && HasPresentWorkspace(s.Workspace,false);

        var singles=AllModels()
            .Where(m=>m is not GroupModel && (s.Tutorial || m is not PracticeModel))
            .Where(m=>AllowsMemoryEgress(s,m))
            .Where(m=>providers==null || providers.IsOffered(m))
            .Where(m=>
            {
                try { m.Check(s.Id,null); return true; }
                catch { return false; }
            })
            .Select(m=>
            {
                var p=m.Profile;
                var sameEndpoint=!string.IsNullOrEmpty(authorDest) &&
                    string.Equals(p.Destination,authorDest,StringComparison.OrdinalIgnoreCase);
                var candFamily=ColdReviewDecisions.ExtractModelFamily(p.Id,p.Label);
                var sameFamily=string.Equals(p.Id,effectiveAuthorModel,StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(authorFamily) && string.Equals(candFamily,authorFamily,StringComparison.OrdinalIgnoreCase));
                var origin=ColdReviewDecisions.ClassifyOrigin(sameEndpoint,sameFamily);
                var (originCode,originLabel)=ColdReviewDecisions.OriginMeta(origin);
                var isSameOrigin=origin==ColdReviewOriginKind.SameOrigin;
                var diffVendor=origin==ColdReviewOriginKind.CrossVendorCrossFamily;
                var requiresConsent=p.External &&
                    (!grant.External || !string.Equals(p.Destination,currentModel?.Profile.Destination,StringComparison.OrdinalIgnoreCase));
                return new ColdReviewCandidate(p.Id,p.Label,p.Destination,p.External,diffVendor,requiresConsent,
                    projectReadable && p.Dialogue && p.SupportsTools,
                    originCode,originLabel,isSameOrigin,isSameOrigin);
            })
            .OrderBy(c=>c.OriginKind switch
            {
                "cross_vendor_cross_family"=>0,
                "same_endpoint_cross_family"=>1,
                _=>2
            })
            .ThenBy(c=>c.Label,StringComparer.Ordinal)
            .ToArray();
        return singles;
    }

    // R-3, R-22. A reader of the terminal receipt may immediately request another review.
    // Publish the receipt and free the matching slot under the same desk lock. The worker's
    // finally block remains responsible for cancellation disposal and exceptional exits.
    private void PublishReview(Conversation session,ColdReviewRun run,Note receipt)
    {
        log.Append(session,receipt);
        if (activeColdReviews.GetValueOrDefault(session.Id)==run) activeColdReviews.Remove(session.Id);
    }

    private object PreviewColdReview(ColdReviewPreviewInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        var taskId=Wire.RequireId(input.Task);
        if (activeColdReviews.ContainsKey(s.Id) || activeHostVerifies.ContainsKey(s.Id)) throw new DeskError("BUSY");
        if ((s.Busy || active.ContainsKey(s.Id)) && !IsWaitingOnProjectPlan(s,taskId))
            throw new DeskError("BUSY");
        if (input.Model!=null)
        {
            var selected=Resolve(input.Model) ?? throw new DeskError("MODEL");
            if (selected is GroupModel) throw new DeskError("DENIED");
            RequireMemoryEgress(s,selected);
        }
        var pkg=ExtractTurnPackage(s,taskId);
        var (degraded,blocked,blockReason,missingFiles,truncatedFiles,_,_)=BuildColdReviewPackage(s,pkg);
        var candidates=ColdReviewModels(s,pkg.AuthorDestination,pkg.AuthorModel);
        var allFiles=pkg.ModifiedFiles.Select(f=>f.Path).Concat(pkg.UnregisteredFiles)
            .Distinct(StringComparer.Ordinal).ToArray();
        return new ColdReviewPreviewView(
            s.Id,
            taskId,
            pkg.Goal.Length>240 ? pkg.Goal[..240]+"…" : pkg.Goal,
            allFiles,
            pkg.UnregisteredFiles,
            !string.IsNullOrWhiteSpace(pkg.PlanText) || pkg.ActivePlan!=null,
            pkg.PendingPlanDraft!=null && pkg.ModifiedFiles.Length==0 && pkg.UnregisteredFiles.Length==0,
            pkg.PlanSeq,
            pkg.ActivePlan?.Goal ?? pkg.PendingPlanDraft?.Goal,
            pkg.Commands.Select(c=>new ColdReviewCommandView(c.Command,c.Brief,c.Failed)).ToArray(),
            degraded,
            degraded ? "本轮改动原文已不在内存或含命令产生的未登记改动，冷复核将改为发送受影响文件的当前工作区内容（可能包含后续轮次或手动修改）" : null,
            truncatedFiles,
            blocked,
            blockReason,
            missingFiles,
            candidates);
    }

    private object StartColdReview(ColdReviewStartInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        var taskId=Wire.RequireId(input.Task);
        if (activeColdReviews.ContainsKey(s.Id) || activeHostVerifies.ContainsKey(s.Id)) throw new DeskError("BUSY");
        if ((s.Busy || active.ContainsKey(s.Id)) && !IsWaitingOnProjectPlan(s,taskId))
            throw new DeskError("BUSY");
        binding.Space.RequireRequest();
        if (input.Perspective is not ("find_holes" or "verify")) throw new DeskError("BAD_INPUT");

        // R-21: never allow GroupModel smart routing in cold review.
        var model=Resolve(input.Model) ?? throw new DeskError("MODEL");
        if (!s.Tutorial && model is PracticeModel) throw new DeskError("DENIED");
        if (model is not GroupModel)
        {
            RequireMemoryEgress(s,model);
            if (providers!=null && !providers.IsOffered(model)) throw new DeskError("NO_ROUTE");
            model.Check(s.Id,null);
        }

        var pkg=ExtractTurnPackage(s,taskId);
        var (degraded,blocked,_,_,truncatedFiles,knownFiles,packageText)=BuildColdReviewPackage(s,pkg);
        var grant=View(s).Grant;
        var currentModel=Resolve(s);
        var currentDest=currentModel?.Profile.Destination;
        var authorDest=pkg.AuthorDestination ?? currentDest ?? "";
        var authorModel=pkg.AuthorModel ?? s.Model;
        var sameEndpoint=!string.IsNullOrEmpty(authorDest) &&
            string.Equals(model.Profile.Destination,authorDest,StringComparison.OrdinalIgnoreCase);
        var sameFamily=string.Equals(model.Profile.Id,authorModel,StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(ColdReviewDecisions.ExtractModelFamily(authorModel,currentModel?.Profile.Label)) &&
             string.Equals(ColdReviewDecisions.ExtractModelFamily(model.Profile.Id,model.Profile.Label),
                 ColdReviewDecisions.ExtractModelFamily(authorModel,currentModel?.Profile.Label),
                 StringComparison.OrdinalIgnoreCase));
        var origin=ColdReviewDecisions.ClassifyOrigin(sameEndpoint,sameFamily);
        var isSameOrigin=origin==ColdReviewOriginKind.SameOrigin;
        var requiresConsent=model.Profile.External &&
            (!grant.External || !string.Equals(model.Profile.Destination,currentDest,StringComparison.OrdinalIgnoreCase));

        // Formalized fail-closed admission gate (mirrors Formal/ColdReview.lean 1-to-1).
        var verdict=ColdReviewDecisions.Gate(
            isGroup:model is GroupModel,
            blocked:blocked!=null,
            degraded:degraded,
            confirmDegraded:input.ConfirmDegraded,
            reqOutbound:requiresConsent,
            confirmOutbound:input.ConfirmCrossDestination,
            sameOrigin:isSameOrigin,
            confirmSameOrigin:input.ConfirmSameOrigin);
        switch (verdict)
        {
            case ColdReviewAdmitVerdict.DenyGroup: throw new DeskError("DENIED");
            case ColdReviewAdmitVerdict.DenyBlocked: throw new DeskError(blocked=="FOLDER" ? "FOLDER" : "CHANGED");
            case ColdReviewAdmitVerdict.DenyDegraded: throw new DeskError("CHANGED");
            case ColdReviewAdmitVerdict.DenyOutbound: throw new DeskError("NO_ROUTE");
            case ColdReviewAdmitVerdict.DenySameOrigin: throw new DeskError("SAME_ORIGIN");
        }

        ProjectTools? readOnlyTools=null;
        if (projectTools && model.Profile.Dialogue && model.Profile.SupportsTools &&
            s.Workspace.Length>0 && TryGetPresentWorkspace(s.Workspace,false,out var reviewRoot))
        {
            readOnlyTools=new ProjectTools(reviewRoot,s.Workspace,AccessMode.Plan,
                [binding.Store,log.DirectoryPath,..binding.EffectStore==null ? Array.Empty<string>() : [binding.EffectStore],
                    ..binding.Providers==null ? Array.Empty<string>() : [binding.Providers.Folder]],
                grant.Materials.Select(m=>ProjectTools.Real(m.File.Path)).ToArray(),binding.Space)
            {
                Profile=ToolProfile.ColdReview
            };
            readOnlyTools.Check();
        }

        var reviewId=Wire.Id();
        var run=new ColdReviewRun(reviewId,taskId,input.Perspective,model.Profile.Id,
            model.Profile.Label,model.Profile.Destination,degraded,origin,truncatedFiles,knownFiles,grant.Revision);
        activeColdReviews[s.Id]=run;

        var worker=Task.Run(()=>RunColdReviewAsync(s,run,model,readOnlyTools,packageText));
        workers.Add(worker);
        _=worker.ContinueWith(t=>{ lock (sync) { workers.Remove(t); } },CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);

        var (originCode,originLabel)=ColdReviewDecisions.OriginMeta(origin);
        return new ColdReviewStartView(reviewId,taskId,model.Profile.Id,model.Profile.Label,degraded,
            originCode,originLabel,isSameOrigin);
    }

    // #179. On-demand manual "Norms Cold Checkup" (zero-history read-only check of pinned instruction files).
    private object PreviewNormsCheckup(NormsCheckupPreviewInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        if (s.Busy || IsSessionBusy(s.Id)) throw new DeskError("BUSY");

        var snap=BuildLiveNormsSnapshot(s);
        if (snap==null || snap.Entries.Length==0)
            throw new DeskError("NO_TURN");
        var candidates=ColdReviewModels(s,null,null);
        return new NormsCheckupPreviewView(
            s.Id,
            snap.Entries.Select(e=>new NormsCheckupFileView(e.Scope,e.RelativePath,e.RawBytes,e.SkippedLink,e.LastModifiedDays)).ToArray(),
            snap.StalePaths ?? [],
            snap.HardRules?.Conflicts ?? [],
            candidates);
    }

    private object StartNormsCheckup(NormsCheckupStartInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        if (s.Busy || IsSessionBusy(s.Id)) throw new DeskError("BUSY");
        binding.Space.RequireRequest();

        var snap=BuildLiveNormsSnapshot(s);
        if (snap==null || snap.Entries.Length==0) throw new DeskError("NO_TURN");

        var model=Resolve(input.Model) ?? throw new DeskError("MODEL");
        if (!s.Tutorial && model is PracticeModel) throw new DeskError("DENIED");
        if (model is not GroupModel)
        {
            RequireMemoryEgress(s,model);
            if (providers!=null && !providers.IsOffered(model)) throw new DeskError("NO_ROUTE");
            model.Check(s.Id,null);
        }

        var grant=View(s).Grant;
        var currentDest=Resolve(s)?.Profile.Destination;
        var requiresConsent=model.Profile.External &&
            (!grant.External || !string.Equals(model.Profile.Destination,currentDest,StringComparison.OrdinalIgnoreCase));
        var verdict=ColdReviewDecisions.Gate(
            isGroup:model is GroupModel,
            blocked:false,
            degraded:false,
            confirmDegraded:true,
            reqOutbound:requiresConsent,
            confirmOutbound:input.ConfirmCrossDestination,
            sameOrigin:false,
            confirmSameOrigin:true);
        switch (verdict)
        {
            case ColdReviewAdmitVerdict.DenyGroup: throw new DeskError("DENIED");
            case ColdReviewAdmitVerdict.DenyOutbound: throw new DeskError("NO_ROUTE");
        }

        var sb=new StringBuilder();
        sb.AppendLine("## 待体检的钉固规范文件（只读）");
        sb.AppendLine(snap.PinnedBlock);
        if (snap.StalePaths is { Length:>0 })
        {
            sb.AppendLine();
            sb.AppendLine("## 宿主确定性扫描发现的疑似失效路径");
            foreach (var sp in snap.StalePaths) sb.Append("- ").AppendLine(sp);
        }
        if (snap.HardRules is { Conflicts.Length:>0 } hr)
        {
            sb.AppendLine();
            sb.AppendLine("## 宿主确定性扫描发现的硬规则冲突");
            foreach (var c in hr.Conflicts)
                sb.AppendLine($"- `{c.Key}`：{c.SourceA} (`{c.ValueA}`) vs {c.SourceB} (`{c.ValueB}`)");
        }

        var checkupId=Wire.Id();
        var run=new ColdReviewRun(checkupId,checkupId,"norms_checkup",model.Profile.Id,
            model.Profile.Label,model.Profile.Destination,degraded:false,
            ColdReviewOriginKind.CrossVendorCrossFamily,[],new Dictionary<string,string>(StringComparer.Ordinal),
            grant.Revision,isNormsCheckup:true);
        activeColdReviews[s.Id]=run;

        var worker=Task.Run(()=>RunNormsCheckupAsync(s,run,model,sb.ToString().TrimEnd(),snap.StalePaths ?? [],snap.HardRules?.Conflicts.Length ?? 0));
        workers.Add(worker);
        _=worker.ContinueWith(t=>{ lock (sync) { workers.Remove(t); } },CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);

        return new NormsCheckupStartView(checkupId,model.Profile.Id,model.Profile.Label);
    }

    private PinnedInstructionsSnapshot? BuildLiveNormsSnapshot(Conversation s)
    {
        var userDir=ReadUserInstructionsDir();
        string? projectRoot=null;
        if (s.Workspace.Length>0 && TryGetPresentWorkspace(s.Workspace,false,out var presentRoot))
            projectRoot=presentRoot;
        return PinnedInstructions.Discover(projectRoot,userDir,PinnedInstructions.DualMaxBytes);
    }

    // A consent to a destination never overrides the session watermark. Check
    // the same live authorization at dispatch, at each tool round and on return,
    // including providers that ignore cancellation and complete late.
    private void CheckReview(Conversation s,ColdReviewRun run,IModel model,ProjectTools? tools=null)
    {
        run.Cancel.Token.ThrowIfCancellationRequested();
        if (closed || !activeColdReviews.TryGetValue(s.Id,out var live) || live!=run)
            throw new OperationCanceledException();
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        var grant=View(s).Grant;
        if (grant.Revision!=run.GrantRevision) throw new DeskError("REVOKED");
        grant.Check();
        tools?.Check();
        RequireMemoryEgress(s,model);
        if (providers!=null && !providers.IsOffered(model)) throw new DeskError("NO_ROUTE");
        model.Check(s.Id,run.ReviewId);
    }

    private async Task<Completion> DispatchReviewAsync(Conversation s,ColdReviewRun run,IModel model,Turn turn,
        ProjectTools? tools=null)
    {
        var token=run.Cancel.Token;
        Task<Completion>? pending=null;
        await binding.AtBoundary(()=>
        {
            lock (sync)
            {
                binding.Space.RequireRequest();
                CheckReview(s,run,model,tools);
                model.Preflight(turn);
                token.ThrowIfCancellationRequested();
                pending=model.BeginAsync(turn,_=>{},token);
            }
        },token).ConfigureAwait(false);
        return await (pending ?? throw new DeskError("DENIED")).ConfigureAwait(false);
    }

    private async Task RunNormsCheckupAsync(Conversation s,ColdReviewRun run,IModel model,string packageText,
        string[] stalePaths,int conflictCount)
    {
        var token=run.Cancel.Token;
        var systemPrompt="你正在执行一次【零历史只读规范冷体检】。\n"
            +"请核查下方钉固规范文件（AGENTS.md / CLAUDE.md 等）：\n"
            +"1) 指出多份文件或条款之间互相矛盾、需要人裁定哪条生效的地方；\n"
            +"2) 结合宿主扫描出的失效路径，指出过时/生锈或指向已不存在文件与命令的条款；\n"
            +"3) 指出空泛无法验证的口号式条款并给出最小收敛建议。\n"
            +"约束：只读分析，不修改任何文件，不编造未出现的内容。";
        var turn=new Turn(s.Id,run.ReviewId,$"norms/{run.ReviewId}/1",Stage.Answer,packageText,
            [new("system",systemPrompt),new("user",packageText)],[],null,[]) { CacheRetryWatermark=s.WatermarkLevel };
        Usage? totalUsage=null;
        try
        {
            token.ThrowIfCancellationRequested();
            lock (sync)
            {
                CheckReview(s,run,model);
                var p=model.Profile;
                var info=new RequestInfo(Stage.Answer,p.Label,p.Destination,p.External,
                    systemPrompt,[],p.Capacity,p.Reserve,p.MaxInput,model.Measure(turn),turn.Messages.Length);
                log.Append(s,new Note("normsCheckupIntent",$"规范冷体检（失效路径 {stalePaths.Length} · 硬规则冲突 {conflictCount}）",
                    Code:run.ReviewId,Step:$"norms/{run.ReviewId}/1",Model:p.Id,Options:info,Generation:binding.Generation));
            }
            var reply=await DispatchReviewAsync(s,run,model,turn).ConfigureAwait(false);
            totalUsage=reply.Usage;
            lock (sync)
            {
                if (!closed && activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                {
                    CheckReview(s,run,model);
                    PublishReview(s,run,new Note("normsCheckupResult",reply.Text,
                        Code:run.ReviewId,Step:$"norms/{run.ReviewId}/done",Model:run.ModelId,
                        Usage:totalUsage,Generation:binding.Generation));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var code=ex switch
            {
                OperationCanceledException=>"CANCELLED",
                DeskError de=>de.Code,
                ModelError me=>me.Code,
                _=>"FAILED"
            };
            lock (sync)
            {
                if (!closed && activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                {
                    try
                    {
                        var p=model.Profile;
                        var failInfo=new RequestInfo(Stage.Answer,run.ModelLabel,run.Destination,p.External,
                            "",[],p.Capacity,p.Reserve,p.MaxInput,0,0);
                        PublishReview(s,run,new Note("normsCheckupFailed",code,
                            Code:run.ReviewId,Step:$"norms/{run.ReviewId}/failed",Model:run.ModelId,
                            Options:failInfo,Usage:totalUsage,Generation:binding.Generation));
                    }
                    catch { }
                }
            }
        }
        finally
        {
            lock (sync)
            {
                if (activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                    activeColdReviews.Remove(s.Id);
                run.Cancel.Dispose();
            }
        }
    }

    private object StopColdReview(StopInput input)
    {
        var s=log.Read(Wire.RequireId(input.Session));
        if (activeColdReviews.TryGetValue(s.Id,out var run))
        {
            run.Cancel.Cancel();
            return new ColdReviewStopView(true,run.ReviewId);
        }
        return new ColdReviewStopView(false);
    }

    private void CancelColdReview(string sessionId)
    {
        if (activeColdReviews.TryGetValue(sessionId,out var run))
            run.Cancel.Cancel();
    }

    private void CancelAllColdReviews()
    {
        foreach (var run in activeColdReviews.Values.ToArray())
            run.Cancel.Cancel();
    }

    private async Task RunColdReviewAsync(Conversation s,ColdReviewRun run,IModel model,
        ProjectTools? readOnlyTools,string packageText)
    {
        var token=run.Cancel.Token;
        var perspectiveText=run.Perspective=="verify"
            ? "以「做验收」视角对照目标、冻结计划契约的每条判据、命令事实与改动差异逐条核对：第一句说明是否可算做完，明确指出未覆盖或未验证的项。"
            : "以「挑漏洞」视角审视目标、计划契约、命令事实与改动差异：挑出真正会出事的缺陷（最多五处），每处写明出事经过与具体修改建议，不评文风不找错别字。";
        var citationHint="证据引用要求：每条缺陷或核对结论请用反引号注明项目相对路径（如 `src/app.cs`），并尽量用「…」逐字引用包内或你读到的原文片段，宿主落盘前会机械核对引用存在性。";
        var systemPrompt="你正在执行一次【零历史独立冷复核】。\n"
            +"约束：仅依据下方客观目标、计划契约、命令执行记录与改动差异/当前文件独立判断，不要猜测未提供的历史上下文。\n"
            +"权限：当前为只读冷复核身份，严禁修改文件或运行命令；如需查证上下文，只允许在项目内使用只读查找与读取工具。\n"
            +perspectiveText+"\n"+citationHint;

        var messages=new List<Line>{new("user",packageText)};
        var allowedTools=readOnlyTools==null ? Array.Empty<string>() : readOnlyTools.Offered;
        Usage? totalUsage=null;
        var (originCode,originLabel)=ColdReviewDecisions.OriginMeta(run.OriginKind);
        var isSameOrigin=run.OriginKind==ColdReviewOriginKind.SameOrigin;

        try
        {
            for (var step=1;step<=ColdReviewMaxSteps;step++)
            {
                token.ThrowIfCancellationRequested();
                var stepKey=$"cold/{run.ReviewId}/{step}";
                var turn=new Turn(s.Id,run.ReviewId,stepKey,Stage.Answer,packageText,
                    [new("system",systemPrompt),..messages],
                    [],null,allowedTools) { CacheRetryWatermark=s.WatermarkLevel };

                lock (sync)
                {
                    CheckReview(s,run,model,readOnlyTools);
                    var p=model.Profile;
                    var info=new RequestInfo(Stage.Answer,p.Label,p.Destination,p.External,
                        systemPrompt,allowedTools,p.Capacity,p.Reserve,p.MaxInput,
                        model.Measure(turn),turn.Messages.Length);
                    var meta=new ColdReviewMeta(originCode,originLabel,isSameOrigin,
                        run.TruncatedFiles.Length>0 ? run.TruncatedFiles : null);
                    log.Append(s,new Note("coldReviewIntent",
                        $"{(run.Perspective=="verify" ? "做验收" : "挑漏洞")}{(run.Degraded ? " · 当前文件内容" : "")}",
                        run.Task,Code:run.ReviewId,Step:stepKey,Model:p.Id,Options:info,
                        Generation:binding.Generation,ColdReviewMeta:meta));
                }

                var reply=await DispatchReviewAsync(s,run,model,turn,readOnlyTools).ConfigureAwait(false);
                if (reply.Usage is { } u)
                {
                    totalUsage=totalUsage==null ? u : new Usage(
                        totalUsage.Input+u.Input,totalUsage.Output+u.Output,
                        totalUsage.Reasoning+u.Reasoning,null,totalUsage.CacheRead+u.CacheRead);
                }

                if (reply.Calls.Length==0)
                {
                    var citations=ColdReviewCitations.Verify(reply.Text,run.KnownFiles);
                    var finalMeta=new ColdReviewMeta(originCode,originLabel,isSameOrigin,
                        run.TruncatedFiles.Length>0 ? run.TruncatedFiles : null,
                        citations.Length>0 ? citations : null);
                    lock (sync)
                    {
                        if (!closed && activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                        {
                            CheckReview(s,run,model,readOnlyTools);
                            PublishReview(s,run,new Note("coldReviewResult",reply.Text,run.Task,
                                Code:run.ReviewId,Step:$"cold/{run.ReviewId}/done",Model:run.ModelId,
                                Usage:totalUsage,Generation:binding.Generation,ColdReviewMeta:finalMeta));
                            var findingCount = citations.Length;
                            EmitCheckCompletedSignal(s, "cold_review", passed: findingCount == 0,
                                unresolvedFindingCount: findingCount);
                        }
                    }
                    return;
                }

                // Protocol-level hard gate (R-22 ColdReview): ONLY project-local find_files / search_text / read_file allowed!
                foreach (var call in reply.Calls)
                {
                    if (readOnlyTools==null || ProjectTools.Evaluate(AccessMode.Plan,call.Name,coldReview:true)!=ToolPolicy.AllowInProject)
                        throw new DeskError("DENIED");
                    ProjectTools.Verify(call);
                }
                lock (sync) CheckReview(s,run,model,readOnlyTools);
                var outcomes=await Task.WhenAll(reply.Calls.Select(c=>Task.Run(()=>readOnlyTools!.Read(c,token),token))).ConfigureAwait(false);

                // #176. Record cross-vendor read-only outbound audit trail (path/pattern metadata only, NEVER file body)
                // and index shown read contents in-memory for verbatim citation verification.
                lock (sync)
                {
                    if (!closed && activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                    {
                        CheckReview(s,run,model,readOnlyTools);
                        for (int i=0;i<reply.Calls.Length;i++)
                        {
                            var call=reply.Calls[i];
                            var desc=ProjectTools.Describe(call);
                            var brief=outcomes[i].Brief;
                            log.Append(s,new Note("coldReviewRead",$"{desc}（{brief}）",run.Task,
                                Code:run.ReviewId,Step:$"{stepKey}/r{i}",Model:run.ModelId,Generation:binding.Generation));
                        }
                    }
                }
                for (int i=0;i<reply.Calls.Length;i++)
                {
                    var call=reply.Calls[i];
                    var outcome=outcomes[i];
                    if (outcome.Failed) continue;
                    if (call.Name==ProjectTools.ReadFile)
                    {
                        try
                        {
                            var rargs=Contracts.Parse<ProjectTools.ReadArgs>(call);
                            var norm=ProjectPlan.NormalizeRelPath(rargs.Path);
                            run.KnownFiles[norm]=run.KnownFiles.TryGetValue(norm,out var prev)
                                ? prev+"\n"+outcome.Text : outcome.Text;
                        }
                        catch { }
                    }
                    else if (outcome.Receipt is { Lines.Length:>0 } rec)
                    {
                        foreach (var grp in rec.Lines.GroupBy(l=>ProjectPlan.NormalizeRelPath(l.Path)))
                        {
                            var joined=string.Join("\n",grp.Select(l=>l.Text));
                            run.KnownFiles[grp.Key]=run.KnownFiles.TryGetValue(grp.Key,out var prev)
                                ? prev+"\n"+joined : joined;
                        }
                    }
                }

                messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                for (int i=0;i<reply.Calls.Length;i++)
                    messages.Add(new("tool",outcomes[i].Text,Correlation:reply.Calls[i].Id));
            }
            throw new DeskError("STEP_LIMIT");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var code=ex switch
            {
                OperationCanceledException=>"CANCELLED",
                DeskError de=>de.Code,
                ModelError me=>me.Code,
                _=>"FAILED"
            };
            lock (sync)
            {
                if (!closed && activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                {
                    try
                    {
                        var p=model.Profile;
                        var failInfo=new RequestInfo(Stage.Answer,run.ModelLabel,run.Destination,p.External,
                            $"{(run.Perspective=="verify" ? "做验收" : "挑漏洞")}{(run.Degraded ? " · 当前文件内容" : "")}",
                            [],p.Capacity,p.Reserve,p.MaxInput,0,0);
                        var failMeta=new ColdReviewMeta(originCode,originLabel,isSameOrigin,
                            run.TruncatedFiles.Length>0 ? run.TruncatedFiles : null);
                        PublishReview(s,run,new Note("coldReviewFailed",code,run.Task,
                            Code:run.ReviewId,Step:$"cold/{run.ReviewId}/failed",Model:run.ModelId,
                            Options:failInfo,Usage:totalUsage,Generation:binding.Generation,ColdReviewMeta:failMeta));
                    }
                    catch { }
                }
            }
        }
        finally
        {
            lock (sync)
            {
                if (activeColdReviews.TryGetValue(s.Id,out var live) && live==run)
                    activeColdReviews.Remove(s.Id);
                run.Cancel.Dispose();
            }
        }
    }

    private ColdReviewView[] ProjectColdReviews(Conversation s)
    {
        var byId=new Dictionary<string,(ColdReviewRunStatus Status,ColdReviewView View)>(StringComparer.Ordinal);
        var auditById=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        var planSeqByTask=new Dictionary<string,long>(StringComparer.Ordinal);
        var order=new List<string>();
        foreach (var entry in s.Events)
        {
            var e=entry.Item;
            if (e.Kind=="accepted" && !string.IsNullOrEmpty(e.Task) && e.ProjectPlan!=null)
                planSeqByTask[e.Task]=e.ProjectPlan.PlanSeq;
            else if (e.Kind=="projectPlanAmended" && !string.IsNullOrEmpty(e.Task) && e.ProjectPlan!=null)
                planSeqByTask[e.Task]=e.ProjectPlan.PlanSeq;
            else if (e.Kind=="projectPlanReview" && !string.IsNullOrEmpty(e.Task))
                planSeqByTask[e.Task]=entry.Seq;

            if (e.Kind=="coldReviewTriage" && e.Triage is { } tr && byId.TryGetValue(tr.ReviewId,out var triaged))
            {
                byId[tr.ReviewId]=(triaged.Status,triaged.View with {TriageStatus=tr.Status,TriageReason=tr.Reason});
                continue;
            }
            if (e.Kind=="coldReviewRead" && !string.IsNullOrEmpty(e.Code) && !string.IsNullOrWhiteSpace(e.Text))
            {
                if (!auditById.TryGetValue(e.Code,out var audits))
                {
                    audits=[];
                    auditById[e.Code]=audits;
                }
                audits.Add(e.Text);
                continue;
            }
            if (e.Kind is not ("coldReviewIntent" or "coldReviewResult" or "coldReviewFailed") ||
                string.IsNullOrEmpty(e.Code) || string.IsNullOrEmpty(e.Task))
                continue;
            var id=e.Code;
            if (e.Kind=="coldReviewIntent" && !byId.ContainsKey(id))
            {
                var degraded=e.Text.Contains("当前文件内容",StringComparison.Ordinal);
                var perspective=e.Text.StartsWith("做验收",StringComparison.Ordinal) ? "verify" : "find_holes";
                var meta=e.ColdReviewMeta;
                order.Add(id);
                byId[id]=(ColdReviewRunStatus.Running,new ColdReviewView(id,e.Task,perspective,e.Model ?? "",
                    e.Options?.Label ?? e.Model ?? "",e.Options?.Destination ?? "",
                    degraded,ColdReviewStatusRules.ToWire(ColdReviewRunStatus.Running),"",null,null,entry.Seq,
                    OriginKind:meta?.OriginKind ?? "cross_vendor_cross_family",
                    OriginLabel:meta?.OriginLabel ?? "跨厂商跨家族",
                    SameOrigin:meta?.SameOrigin ?? false,
                    TruncatedFiles:meta?.TruncatedFiles,
                    PlanSeq:planSeqByTask.TryGetValue(e.Task,out var ps) ? ps : null));
            }
            else if (e.Kind=="coldReviewResult" && byId.TryGetValue(id,out var cur))
            {
                var next=ColdReviewStatusRules.Transition(cur.Status,ColdReviewRunStatus.Completed);
                if (next!=ColdReviewRunStatus.Completed) continue;
                var meta=e.ColdReviewMeta;
                byId[id]=(next,cur.View with
                {
                    Status=ColdReviewStatusRules.ToWire(next),Text=e.Text,Usage=e.Usage,Seq=entry.Seq,
                    OriginKind=meta?.OriginKind ?? cur.View.OriginKind,
                    OriginLabel=meta?.OriginLabel ?? cur.View.OriginLabel,
                    SameOrigin=meta?.SameOrigin ?? cur.View.SameOrigin,
                    TruncatedFiles=meta?.TruncatedFiles ?? cur.View.TruncatedFiles,
                    Citations=meta?.Citations
                });
            }
            else if (e.Kind=="coldReviewFailed" && byId.TryGetValue(id,out var curFail))
            {
                var target=e.Text=="CANCELLED" ? ColdReviewRunStatus.Stopped : ColdReviewRunStatus.Failed;
                var next=ColdReviewStatusRules.Transition(curFail.Status,target);
                if (next!=target) continue;
                byId[id]=(next,curFail.View with {Status=ColdReviewStatusRules.ToWire(next),Code=e.Text,Usage=e.Usage,Seq=entry.Seq});
            }
            else if (e.Kind=="coldReviewFailed" && !byId.ContainsKey(id))
            {
                var target=e.Text=="CANCELLED" ? ColdReviewRunStatus.Stopped : ColdReviewRunStatus.Failed;
                var hint=e.Options?.Instruction ?? "";
                var degraded=hint.Contains("当前文件内容",StringComparison.Ordinal);
                var perspective=hint.StartsWith("做验收",StringComparison.Ordinal) ? "verify" : "find_holes";
                var meta=e.ColdReviewMeta;
                order.Add(id);
                byId[id]=(target,new ColdReviewView(id,e.Task,perspective,e.Model ?? "",
                    e.Options?.Label ?? e.Model ?? "",e.Options?.Destination ?? "",degraded,
                    ColdReviewStatusRules.ToWire(target),"",e.Text,e.Usage,entry.Seq,
                    OriginKind:meta?.OriginKind ?? "cross_vendor_cross_family",
                    OriginLabel:meta?.OriginLabel ?? "跨厂商跨家族",
                    SameOrigin:meta?.SameOrigin ?? false,
                    TruncatedFiles:meta?.TruncatedFiles,
                    PlanSeq:planSeqByTask.TryGetValue(e.Task,out var ps) ? ps : null));
            }
        }
        var liveId=activeColdReviews.GetValueOrDefault(s.Id)?.ReviewId;
        return order.Select(id=>
        {
            var (status,v)=byId[id];
            if (auditById.TryGetValue(id,out var audits) && audits.Count>0)
                v=v with {ReadAudit=[..audits]};
            return status==ColdReviewRunStatus.Running && id!=liveId
                ? v with {Status=ColdReviewStatusRules.ToWire(ColdReviewRunStatus.Interrupted),Code="INTERRUPTED"}
                : v;
        }).ToArray();
    }

    private NormsCheckupView[] ProjectNormsCheckups(Conversation s)
    {
        var byId=new Dictionary<string,(ColdReviewRunStatus Status,NormsCheckupView View)>(StringComparer.Ordinal);
        var order=new List<string>();
        foreach (var entry in s.Events)
        {
            var e=entry.Item;
            if (e.Kind is not ("normsCheckupIntent" or "normsCheckupResult" or "normsCheckupFailed") ||
                string.IsNullOrEmpty(e.Code))
                continue;
            var id=e.Code;
            if (e.Kind=="normsCheckupIntent" && !byId.ContainsKey(id))
            {
                order.Add(id);
                byId[id]=(ColdReviewRunStatus.Running,new NormsCheckupView(id,e.Model ?? "",
                    e.Options?.Label ?? e.Model ?? "",e.Options?.Destination ?? "",
                    ColdReviewStatusRules.ToWire(ColdReviewRunStatus.Running),"",null,null,entry.Seq));
            }
            else if (e.Kind=="normsCheckupResult" && byId.TryGetValue(id,out var cur))
            {
                var next=ColdReviewStatusRules.Transition(cur.Status,ColdReviewRunStatus.Completed);
                if (next!=ColdReviewRunStatus.Completed) continue;
                byId[id]=(next,cur.View with {Status=ColdReviewStatusRules.ToWire(next),Text=e.Text,Usage=e.Usage,Seq=entry.Seq});
            }
            else if (e.Kind=="normsCheckupFailed" && byId.TryGetValue(id,out var curFail))
            {
                var target=e.Text=="CANCELLED" ? ColdReviewRunStatus.Stopped : ColdReviewRunStatus.Failed;
                var next=ColdReviewStatusRules.Transition(curFail.Status,target);
                if (next!=target) continue;
                byId[id]=(next,curFail.View with {Status=ColdReviewStatusRules.ToWire(next),Code=e.Text,Usage=e.Usage,Seq=entry.Seq});
            }
            else if (e.Kind=="normsCheckupFailed" && !byId.ContainsKey(id))
            {
                var target=e.Text=="CANCELLED" ? ColdReviewRunStatus.Stopped : ColdReviewRunStatus.Failed;
                order.Add(id);
                byId[id]=(target,new NormsCheckupView(id,e.Model ?? "",
                    e.Options?.Label ?? e.Model ?? "",e.Options?.Destination ?? "",
                    ColdReviewStatusRules.ToWire(target),"",e.Text,e.Usage,entry.Seq));
            }
        }
        var liveId=activeColdReviews.GetValueOrDefault(s.Id)?.ReviewId;
        return order.Select(id=>
        {
            var (status,v)=byId[id];
            return status==ColdReviewRunStatus.Running && id!=liveId
                ? v with {Status=ColdReviewStatusRules.ToWire(ColdReviewRunStatus.Interrupted),Code="INTERRUPTED"}
                : v;
        }).ToArray();
    }
}
