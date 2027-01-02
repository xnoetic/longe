using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// R-44 to R-49, D-98, D-147, D-148 (#418, #456). The ledger of one piece of work (T-99). Every change appends a full snapshot
// note of kind "liupeiJob"; the latest one wins after a restart. No file contents, only names and digests.
internal sealed record LiupeiCheck(string Command,string Cwd,string Scope,int Seconds);
internal sealed record LiupeiCheckResult(string Command,string Scope,string Gauge,int? ExitCode=null,bool FailedBefore=false,string Note="",
    string? Baseline=null);
internal sealed record LiupeiFinding(string Id,string Path,int Start,int End,string Category,string Severity,string Quote,
    string Trigger,string Outcome,int Round,string Status,string? Evidence=null,string? Verdict=null,string? At=null);

// R-45 cell 3 (S-83). A file read during this work with its content digest at read time.
internal sealed record LiupeiReadFile(string Path,string Digest,bool Stale=false);

// R-45 cell 3 (S-83). An item explicitly named by the user (local file, URL, GitHub issue or PR).
// Kind: "file" | "url" | "issue" | "pr" | "issue_or_pr".
internal sealed record LiupeiNamedRef(
    string Kind,
    string Target,
    string Display,
    bool Seen=false,
    bool Stale=false,
    bool Unavailable=false,
    string? Command=null,
    string? Digest=null,
    string? PrHead=null,
    string? Note=null);

// R-45 cell 11, R-48 (S-81). An irreversible action tracked on the ledger.
// State: "pending" | "ranUnverified" | "verified". Auth: "unknown" | "authorized" | "denied".
internal sealed record LiupeiOutAction(
    string Kind,
    string? Command=null,
    string? Cwd=null,
    string? Target=null,
    string State="pending",
    string Auth="unknown",
    string? AuthQuote=null,
    long AuthUserSeq=0,
    string? AuthKey=null,
    bool OverrideOnce=false,
    bool ByUserOverride=false,
    string? TargetHead=null,
    string? ReleaseVersion=null,
    string? VerifyNote=null);

// D-148 (#456). Read-only runtime skill trigger record for the right-sidebar panel (longe.panel.liupei).
// Emitted only when a real boundary fires; never pre-enumerated to spoil un-triggered skills.
internal sealed record LiupeiSkillEvent(
    string Id,
    string Name,
    string Seal,
    string School,
    string Quote,
    string Source,
    string Effect,
    bool Alert=false,
    long? StepSeq=null,
    string? At=null);

internal static class LiupeiSkillCatalog
{
    private static readonly Dictionary<string,(string Seal,string School,string Quote,string Source)> Entries=new(StringComparer.Ordinal)
    {
        ["正名"]=("法","法家","名不正，则言不顺。","《荀子·正名》"),
        ["先为不可胜"]=("兵","兵家","先为不可胜，以待敌之可胜。","《孙子·军形》"),
        ["形名参同"]=("法","法家","审合形名，言事不参，不听自述。","《韩非子·主道》"),
        ["不言"]=("道","道家","行不言之教。","《老子》二章"),
        ["反"]=("道","道家","反者道之动——全绿不免审。","《老子》四十章"),
        ["坐忘"]=("道","道家","堕肢体，黜聪明，离形去知。","《庄子·大宗师》"),
        ["佐使"]=("医","医家","君主攻，佐纠偏，做者不自验。","《素问·至真要大论》"),
        ["察传"]=("吕","吕览","闻言必审，无据者剔。","《吕氏春秋·察传》"),
        ["察今"]=("吕","吕览","舟已行矣，而剑不行。","《吕氏春秋·察今》"),
        ["九宗门"]=("术","大六壬","按次取法，唯此一局。","《六壬大全》"),
        ["解牛"]=("道","道家","每至于族，视为止，行为迟。","《庄子·养生主》"),
        ["窃辔"]=("道","道家","加之衡扼，马知诡衔窃辔。","《庄子·马蹄》"),
        ["循名责实"]=("法","法家","循名而责实，越界则不计成。","《韩非子·定法》"),
        ["故法"]=("墨","墨家","以反证核真伪，不凭空辩。","《墨子·经说上》"),
        ["知止"]=("道","道家","知止不殆。","《老子》四十四章"),
        ["善闭"]=("道","道家","善闭，无关楗而不可开。","《老子》二十七章"),
        ["二柄"]=("法","法家","权柄分执，不得自批。","《韩非子·二柄》")
    };

    internal static LiupeiSkillEvent Create(string name,string effect,bool alert,long? stepSeq,DateTimeOffset now)
    {
        var meta=Entries.TryGetValue(name,out var found)
            ? found
            : (Seal:"道",School:"道家",Quote:"六辔在手，以少用为上。",Source:"《诗经·小戎》");
        return new(Wire.Id(),name,meta.Seal,meta.School,meta.Quote,meta.Source,effect,alert,stepSeq,now.ToString("O"));
    }
}

internal sealed record LiupeiJobRecord(
    string Job,
    string[] Files,
    LiupeiCheck[] Checks,
    string[] Manual,
    LiupeiCheckResult[] Results,
    LiupeiFinding[] Findings,
    string[] Approved,
    string State="open",
    string? BaseRef=null,
    string? Version=null,
    string? Head=null,
    bool Looked=false,
    bool UserSet=false,
    string Quick="notMeasured",
    string Full="notMeasured",
    string? MeasuredVersion=null,
    string Review="notReviewed",
    string? ReviewedVersion=null,
    int Rounds=0,
    string? Reminded=null,
    int Reminders=0,
    string? Stuck=null,
    bool Irreversible=false,
    bool Direct=false,
    string? Title=null,
    string[]? Card=null,
    string? YardstickNote=null,
    int BypassCount=0,
    string Mode="v4",
    string Freshness="fresh",
    string? FreshnessNote=null,
    LiupeiReadFile[]? ReadFiles=null,
    LiupeiNamedRef[]? NamedRefs=null,
    string[]? ExternalChanges=null,
    LiupeiOutAction? OutAction=null,
    string[]? CommandLog=null,
    // R-45. How many commands outside the read-only list ran where the folder cannot be read.
    int Commands=0)
{
    internal static LiupeiJobRecord Open(string job)=>new(job,[],[],[],[],[],[]);

    internal bool HasYardstick=>Checks.Length>0 || Manual.Length>0;
    internal bool Settled=>State!="open";
    internal GateFreshness FreshnessState=>Freshness switch
    {
        "stale"=>GateFreshness.Stale,
        "unavailable"=>GateFreshness.Unavailable,
        _=>GateFreshness.Fresh
    };
    internal GateGauge QuickGauge=>Parse(Quick);
    internal GateGauge FullGauge=>Parse(Full);
    internal GateReview ReviewState=>Review switch { "reviewed"=>GateReview.Reviewed, "unavailable"=>GateReview.Unavailable, _=>GateReview.NotReviewed };
    internal GateOutAction OutState=>OutAction?.State switch
    {
        "pending"=>GateOutAction.Pending,
        "ranUnverified"=>GateOutAction.RanUnverified,
        "verified"=>GateOutAction.Verified,
        _=>Irreversible ? GateOutAction.Pending : GateOutAction.None
    };
    internal bool OutAuthorized=>OutAction?.Auth=="authorized";
    internal bool OutOverrideOnce=>OutAction?.OverrideOnce==true;
    internal bool OpenHeavy=>Findings.Any(f=>f.Severity=="heavy" && f.Status=="open");
    internal bool Disputed=>Findings.Any(f=>f.Status=="disputed");
    internal bool MustLook=>Manual.Length>0 && !Looked;

    internal static GateGauge Parse(string value)=>value switch
    {
        "pass"=>GateGauge.Pass,
        "newFail"=>GateGauge.NewFail,
        "noResult"=>GateGauge.NoResult,
        _=>GateGauge.NotMeasured
    };
    internal static string Name(GateGauge gauge)=>gauge switch
    {
        GateGauge.Pass=>"pass",
        GateGauge.NewFail=>"newFail",
        GateGauge.NoResult=>"noResult",
        _=>"notMeasured"
    };
    internal static string Name(GateReview review)=>review switch
    {
        GateReview.Reviewed=>"reviewed",
        GateReview.Unavailable=>"unavailable",
        _=>"notReviewed"
    };
    internal static string Name(GateFreshness freshness)=>freshness switch
    {
        GateFreshness.Stale=>"stale",
        GateFreshness.Unavailable=>"unavailable",
        _=>"fresh"
    };
}

internal static partial class LiupeiGateText
{
    internal const string SetYardstick="set_yardstick",SettleFinding="settle_finding",HoldJob="hold_job";
    internal static readonly string[] Tools=[SetYardstick,SettleFinding,HoldJob];
    internal static bool Known(string name)=>name is SetYardstick or SettleFinding or HoldJob;
    internal const int MaxSeconds=4*60*60,DefaultSeconds=60*60;

    internal sealed record CheckArgs(string Command,string? Cwd=null,string? Scope=null,int? Seconds=null);
    internal sealed record YardstickArgs(CheckArgs[]? Checks=null,string[]? Manual=null);
    internal sealed record SettleArgs(string Id,string How,string? Evidence=null);
    internal sealed record HoldArgs(string Kind,string Reason);

    // Shown to the executor. Plain words; the words of the verdict table never reach the user.
    internal const string Policy="你是六辔 Agent。和 Longe Agent 一样用项目工具干活，只差一处：这件活做没做完，不由你说了算，由程序照账判断。"
        +"动第一笔前后，用 "+SetYardstick+" 写明「成没成看」：能跑的检查写命令和目录（scope 写 quick 或 full），要用户亲自看的写进 manual。"
        +"检查里不要用 ||、; 或 & 把失败盖过去，程序会拒收。没有用户的话时只能加检查，不能删、不能换。"
        +"用户点名的文件、网址、issue 或合并请求须连评论看最新（如 gh issue view / gh pr view 带 --comments）；读过的文件若被别处改了要重读。"
        +"你说做完了，程序先核依据新不新、在后台量、再派没看过过程的人挑错；挑出的错用 "+SettleFinding+" 了结：改了记 fixed，不成立记 rebut 并写可核对的证据。"
        +"这条只是回答、活还没完，或者这一步你做不了，用 "+HoldJob+" 说明；这只能让结论变弱。"
        +"合并、推主干、关 issue、发布、部署、删远端分支这类收不回的动作，程序会在条件齐且核实用户明确准许后于第 11 格统一放行并核对，未到放行时不会当场执行。";

    [GeneratedRegex(@"(\|\||(?<!\\);|(?<![&>])&(?![&>]))",RegexOptions.CultureInvariant)]
    private static partial Regex HidesFailure();

    [GeneratedRegex(@"https?://github\.com/[\w.-]+/[\w.-]+/(issues|pull)/(\d+)(?:[^\s)）\]】]*)?",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex GitHubItemUrl();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:pr|pull\s+request|合并请求)\s*#?(\d{1,6})(?!\d)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitPrRef();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:issue|议题)\s*#?(\d{1,6})(?!\d)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitIssueRef();

    [GeneratedRegex(@"(?<![A-Za-z0-9_/\\])#(\d{1,6})(?![0-9a-fA-F])",RegexOptions.CultureInvariant)]
    private static partial Regex BareItemRef();

    [GeneratedRegex(@"https?://[^\s<>'""()（）\[\]【】,，。；;]+",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex AnyUrl();

    [GeneratedRegex(@"(?<![A-Za-z0-9_/:])(?:\./)?([A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*\.[A-Za-z][A-Za-z0-9]{0,7})(?![A-Za-z0-9_/-])",RegexOptions.CultureInvariant)]
    private static partial Regex FileToken();

    // R-46 item 2. A check that can hide a failure is refused with the reason.
    internal static string? Refuse(LiupeiCheck check)
    {
        if (string.IsNullOrWhiteSpace(check.Command) || check.Command.Length>2000 || check.Command.Contains('\0'))
            return "命令为空或过长。";
        if (check.Command.Contains('\n') || check.Command.Contains('\r')) return "一条检查只写一行，换行会把前一行的失败盖过去。";
        if (HidesFailure().IsMatch(Unquoted(check.Command)) || NestsShell(check.Command) && HidesFailure().IsMatch(check.Command))
            return "命令带 ||、; 或 &，会把失败盖过去，不收。请拆成几条检查分别写。";
        if (check.Scope is not ("quick" or "full")) return "scope 只能写 quick 或 full。";
        if (check.Seconds is <1 or >MaxSeconds) return $"seconds 要在 1 至 {MaxSeconds} 之间。";
        if (check.Cwd.Contains("..",StringComparison.Ordinal) || check.Cwd.StartsWith('/') || check.Cwd.StartsWith('~'))
            return "cwd 要写项目里的相对目录。";
        return null;
    }

    // `sh -c "…"` and `eval "…"` run what is inside the quotes, so the quotes hide nothing there.
    [GeneratedRegex(@"\b(ba|z|da|k)?sh\s+(-\S+\s+)*-[A-Za-z]*c\b|\beval\b",RegexOptions.CultureInvariant)]
    private static partial Regex NestedShell();
    internal static bool NestsShell(string command)=>NestedShell().IsMatch(command);

    private static string Unquoted(string command)
    {
        var text=new StringBuilder();
        char quote='\0';
        for (int i=0;i<command.Length;i++)
        {
            var c=command[i];
            // A backslash takes the next character as it is, except inside single quotes.
            if (c=='\\' && quote!='\'') { i++;continue; }
            if (quote!='\0') { if (c==quote) quote='\0';continue; }
            if (c is '\'' or '"') { quote=c;continue; }
            text.Append(c);
        }
        return text.ToString();
    }

    internal static LiupeiCheck Normalize(CheckArgs args)=>new(args.Command.Trim(),
        string.IsNullOrWhiteSpace(args.Cwd) || args.Cwd.Trim() is "." or "./" ? "." : args.Cwd.Trim().TrimEnd('/'),
        string.IsNullOrWhiteSpace(args.Scope) ? "full" : args.Scope.Trim(),args.Seconds ?? DefaultSeconds);

    internal const string YardstickPath="（成没成看）",SaidPath="（用户原话）";
    internal static string YardstickMark(LiupeiJobRecord job)=>
        Wire.Hash(Wire.Utf8.GetBytes(string.Join("\n",job.Checks.Select(Key).Concat(job.Manual))));

    internal static string Key(LiupeiCheck check)=>check.Cwd+"\n"+check.Command;

    // The one line above the input box (UI item 1).
    internal static string Line(LiupeiJobRecord job)=>
        job.Checks.Length==0 && job.Manual.Length==0 ? "" :
        "成没成看："+string.Join("；",job.Checks.Select(c=>c.Command).Concat(job.Manual.Select(m=>"你看："+m)))
        +(job.Checks.Length==0 ? "（这件只能你看）" : "");

    // R-45 cell 3 (04-agent, S-83). Extract user-named issues, PRs, URLs and existing local project files.
    internal static LiupeiNamedRef[] ExtractNamedRefs(string text,string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list=new List<LiupeiNamedRef>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var ghNumbers=new HashSet<string>(StringComparer.Ordinal);
        var urlSpans=new List<(int Start,int End)>();

        void Add(string kind,string target,string display)
        {
            if (seen.Add(kind+":"+target)) list.Add(new(kind,target,display));
        }

        foreach (Match m in GitHubItemUrl().Matches(text))
        {
            urlSpans.Add((m.Index,m.Index+m.Length));
            var isPr=string.Equals(m.Groups[1].Value,"pull",StringComparison.OrdinalIgnoreCase);
            var num=m.Groups[2].Value;
            ghNumbers.Add(num);
            Add(isPr ? "pr" : "issue",(isPr ? "pr#" : "issue#")+num,(isPr ? "PR #" : "issue #")+num);
        }
        foreach (Match m in ExplicitPrRef().Matches(text))
        {
            var num=m.Groups[1].Value;
            ghNumbers.Add(num);
            Add("pr","pr#"+num,"PR #"+num);
        }
        foreach (Match m in ExplicitIssueRef().Matches(text))
        {
            var num=m.Groups[1].Value;
            ghNumbers.Add(num);
            Add("issue","issue#"+num,"issue #"+num);
        }
        foreach (Match m in BareItemRef().Matches(text))
        {
            var num=m.Groups[1].Value;
            if (!ghNumbers.Contains(num)) Add("issue_or_pr","item#"+num,"#"+num);
        }
        foreach (Match m in AnyUrl().Matches(text))
        {
            if (urlSpans.Any(s=>m.Index>=s.Start && m.Index<s.End)) continue;
            var url=m.Value.TrimEnd('.',',',';',':',')',']');
            urlSpans.Add((m.Index,m.Index+m.Length));
            Add("url",url,url);
        }
        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            string? realRoot=null;
            try { realRoot=ProjectTools.Real(projectRoot); } catch { }
            if (realRoot!=null)
            {
                foreach (Match m in FileToken().Matches(text))
                {
                    if (urlSpans.Any(s=>m.Index>=s.Start && m.Index<s.End)) continue;
                    var raw=m.Groups[1].Value;
                    var rel=ProjectPlan.NormalizeRelPath(raw);
                    if (rel.Length==0 || rel.Contains("..",StringComparison.Ordinal)) continue;
                    try
                    {
                        var full=Path.GetFullPath(Path.Combine(realRoot,rel));
                        if (full.StartsWith(realRoot.TrimEnd('/')+"/",StringComparison.Ordinal) && File.Exists(full))
                            Add("file",rel,rel);
                    }
                    catch { }
                }
            }
        }
        return [..list];
    }

    internal static string? RefNumber(LiupeiNamedRef named)
    {
        var hash=named.Target.LastIndexOf('#');
        return hash>=0 && hash<named.Target.Length-1 ? named.Target[(hash+1)..] : null;
    }

    // 04-agent "看过点名的东西 (R-45 cell 3)". Checks whether a succeeded shell command read a named ref (with comments for issues/PRs).
    internal static bool CommandReadsRef(string command,LiupeiNamedRef named)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (named.Kind=="url") return command.Contains(named.Target,StringComparison.Ordinal);
        if (named.Kind is not ("issue" or "pr" or "issue_or_pr")) return false;
        var num=RefNumber(named);
        if (string.IsNullOrEmpty(num)) return false;
        foreach (var raw in command.Split(["&&","||",";","|","\n"],StringSplitOptions.RemoveEmptyEntries))
        {
            var part=Regex.Replace(raw.Trim(),@"\s+"," ");
            var wantsIssue=named.Kind is "issue" or "issue_or_pr";
            var wantsPr=named.Kind is "pr" or "issue_or_pr";
            if (wantsIssue && Regex.IsMatch(part,$@"^gh\s+issue\s+view\b.*\b{Regex.Escape(num)}\b.*--comments\b|^gh\s+issue\s+view\b.*--comments\b.*\b{Regex.Escape(num)}\b",RegexOptions.CultureInvariant))
                return true;
            if (wantsPr && Regex.IsMatch(part,$@"^gh\s+pr\s+view\b.*\b{Regex.Escape(num)}\b.*--comments\b|^gh\s+pr\s+view\b.*--comments\b.*\b{Regex.Escape(num)}\b",RegexOptions.CultureInvariant))
                return true;
            if (part.StartsWith("gh api ",StringComparison.Ordinal) &&
                Regex.IsMatch(part,$@"(?:issues|pulls)/{Regex.Escape(num)}/comments\b",RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    // Read-only refresh command for a named GitHub issue/PR (S-83: re-check before delivering).
    internal static string? RecheckCommand(LiupeiNamedRef named)
    {
        if (named.Kind is not ("issue" or "pr" or "issue_or_pr")) return null;
        if (!string.IsNullOrWhiteSpace(named.Command)) return named.Command;
        var num=RefNumber(named);
        if (string.IsNullOrEmpty(num)) return null;
        return named.Kind=="pr" ? $"gh pr view {num} --comments" : $"gh issue view {num} --comments";
    }

    // R-48 §5. Extract target identifier from an irreversible command so PR head commits and status can be checked.
    internal static string? ParseIrreversibleTarget(string command,string kind,string? branch)
    {
        foreach (var raw in command.Split(["&&","||",";","|","\n"],StringSplitOptions.RemoveEmptyEntries))
        {
            var part=Regex.Replace(raw.Trim(),@"\s+"," ");
            if (part.StartsWith("gh pr merge",StringComparison.Ordinal) || part.StartsWith("gh pr close",StringComparison.Ordinal))
            {
                var m=Regex.Match(part,@"^gh pr (?:merge|close)\s+#?(\d+)\b",RegexOptions.CultureInvariant);
                return m.Success ? "pr#"+m.Groups[1].Value : "pr";
            }
            if (part.StartsWith("gh api",StringComparison.Ordinal) && part.Contains("/merge",StringComparison.Ordinal))
            {
                var m=Regex.Match(part,@"pulls/(\d+)/merge",RegexOptions.CultureInvariant);
                return m.Success ? "pr#"+m.Groups[1].Value : "pr";
            }
            if (part.StartsWith("gh issue close",StringComparison.Ordinal))
            {
                var m=Regex.Match(part,@"^gh issue close\s+#?(\d+)\b",RegexOptions.CultureInvariant);
                return m.Success ? "issue#"+m.Groups[1].Value : "issue";
            }
            if (part.StartsWith("gh release create",StringComparison.Ordinal))
            {
                var tokens=part.Split(' ').Skip(3).Where(t=>!t.StartsWith('-')).ToArray();
                return tokens.Length>0 ? "release:"+tokens[0] : "release";
            }
            if (part.StartsWith("git push",StringComparison.Ordinal))
            {
                var args=part.Split(' ').Skip(2).ToArray();
                if (args.Contains("--delete") || args.Contains("-d"))
                {
                    var refs=args.Where(a=>!a.StartsWith('-')).ToArray();
                    return refs.Length>=2 ? "delete:"+refs[1] : "delete";
                }
                var del=args.FirstOrDefault(a=>a.StartsWith(':') && a.Length>1);
                if (del!=null) return "delete:"+del[1..];
                var pos=args.Where(a=>!a.StartsWith('-')).ToArray();
                if (pos.Any(a=>Regex.IsMatch(a,@"(^|:)(refs/heads/)?(main|master)$")))
                    return "branch:"+(pos.Any(a=>a.EndsWith("master",StringComparison.Ordinal)) ? "master" : "main");
                if (pos.Length<=1 && branch is "main" or "master") return "branch:"+branch;
            }
        }
        return kind;
    }

    internal static string? PrNumber(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        var m=Regex.Match(target,@"^pr#(\d+)$",RegexOptions.CultureInvariant);
        return m.Success ? m.Groups[1].Value : null;
    }

    internal static string? IssueNumber(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        var m=Regex.Match(target,@"^issue#(\d+)$",RegexOptions.CultureInvariant);
        return m.Success ? m.Groups[1].Value : null;
    }

    // R-48 §7. Read-only verification command + deterministic predicate for checking post-action outcome.
    internal static (string Command,Func<string,bool> Check)? VerifyPlan(LiupeiOutAction oa,string? localHead=null)
    {
        if (oa.Kind=="合并" && PrNumber(oa.Target) is { } prNum)
            return ($"gh pr view {prNum} --json state,mergedAt",
                output=>Regex.IsMatch(output,@"""state""\s*:\s*""MERGED""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant) ||
                    Regex.IsMatch(output,@"""mergedAt""\s*:\s*""[^""]+""",RegexOptions.CultureInvariant));
        if (oa.Kind=="关掉 issue 或合并请求")
        {
            if (PrNumber(oa.Target) is { } closedPr)
                return ($"gh pr view {closedPr} --json state",
                    output=>Regex.IsMatch(output,@"""state""\s*:\s*""CLOSED""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant));
            if (IssueNumber(oa.Target) is { } closedIssue)
                return ($"gh issue view {closedIssue} --json state",
                    output=>Regex.IsMatch(output,@"""state""\s*:\s*""CLOSED""",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant));
        }
        if (oa.Kind=="发布" && oa.Target is { } rel && rel.StartsWith("release:",StringComparison.Ordinal) && rel.Length>8)
            return ($"gh release view {rel[8..]}",output=>!string.IsNullOrWhiteSpace(output));
        if (oa.Kind=="推主干" && oa.Target is { } br && br.StartsWith("branch:",StringComparison.Ordinal))
        {
            var b=br[7..];
            return ($"git ls-remote --heads origin {b}",output=>
                !string.IsNullOrWhiteSpace(output) &&
                (string.IsNullOrWhiteSpace(localHead) || output.Contains(localHead,StringComparison.OrdinalIgnoreCase)));
        }
        if (oa.Kind=="删远端分支" && oa.Target is { } del && del.StartsWith("delete:",StringComparison.Ordinal) && del.Length>7)
        {
            var b=del[7..];
            return ($"git ls-remote --heads origin {b}",output=>string.IsNullOrWhiteSpace(output));
        }
        return null;
    }

    internal static string OverrideButtonLabel(string kind)=>kind switch
    {
        "合并"=>"仍然合并",
        "推主干"=>"仍然推主干",
        "关掉 issue 或合并请求"=>"仍然关闭",
        "发布"=>"仍然发布",
        "部署"=>"仍然部署",
        "删远端分支"=>"仍然删远端分支",
        _=>"仍然执行"
    };

    // R-48 §4. Verbatim quote verification against only the user's own messages in this work.
    internal static bool QuoteInUserMessages(string? quote,IEnumerable<string> userMessages)
    {
        static string Squash(string s)=>Regex.Replace(s,@"\s+"," ").Trim();
        var q=Squash(quote ?? "");
        if (q.Length<2) return false;
        return userMessages.Any(m=>Squash(m).Contains(q,StringComparison.Ordinal));
    }

    // A finding is the same one when the normalized path, an overlapping range and the category match.
    internal static string NormalizePath(string path)=>ProjectPlan.NormalizeRelPath(path).ToLowerInvariant();
    internal static bool SameAnchor(LiupeiFinding a,LiupeiFinding b)=>
        NormalizePath(a.Path)==NormalizePath(b.Path) &&
        a.Start<=b.End+3 && b.Start<=a.End+3 &&
        // What is missing has no line to point at; there the quoted words tell two findings apart.
        (!a.Path.StartsWith('（') || Regex.Replace(a.Quote,@"\s+","")==Regex.Replace(b.Quote,@"\s+","")) &&
        string.Equals(Category(a.Category),Category(b.Category),StringComparison.Ordinal);
    internal static string Category(string text)=>text.Trim().ToLowerInvariant() switch
    {
        "loss" or "丢东西" or "data_loss" or "dataloss"=>"loss",
        "crash" or "hang" or "崩溃" or "卡死" or "崩溃或卡死"=>"crash",
        "privilege" or "越权" or "security"=>"privilege",
        "false_done" or "说成做成" or "把没做成说成做成"=>"false_done",
        "mismatch" or "与用户要的不符" or "requirement"=>"mismatch",
        var other=>other
    };
    internal static bool IsHeavy(string category)=>Category(category) is "loss" or "crash" or "privilege" or "false_done" or "mismatch";

    // R-47 item 3. Line-level quote check against the current file text.
    internal static bool QuoteMatches(string[] lines,int start,int end,string quote)
    {
        if (start<1 || end<start || start>lines.Length) return false;
        var slice=string.Join("\n",lines[(start-1)..Math.Min(lines.Length,end)]);
        static string Squash(string s)=>Regex.Replace(s,@"\s+"," ").Trim();
        var q=Squash(quote);
        return q.Length>0 && Squash(slice).Contains(q,StringComparison.Ordinal);
    }

    // R-47 item 7. The review budget follows the size of the change.
    internal static int ReviewSteps(int files,int lines)=>Math.Clamp(6+files*2+lines/40,6,24);

    // R-49. The title, from the top down.
    internal static string Title(LiupeiJobRecord job,GateMove move)
    {
        var newFails=job.Results.Count(r=>r.Gauge=="newFail");
        var openHeavy=job.Findings.Count(f=>f.Severity=="heavy" && f.Status=="open");
        var disputed=job.Findings.Count(f=>f.Status=="disputed");
        if (move==GateMove.DeliverDone) return "做成了";
        if (job.Direct) return "照你说的直接交";
        if (newFails>0) return $"检查有 {newFails} 项不过";
        if (openHeavy>0) return $"还有 {openHeavy} 处错没改";
        if (disputed>0) return $"有 {disputed} 处说不准，要你定";
        if (job.Checks.Length>0 && (job.QuickGauge is GateGauge.NoResult or GateGauge.NotMeasured || job.FullGauge is GateGauge.NoResult or GateGauge.NotMeasured))
            return "没量成";
        if (job.ReviewState!=GateReview.Reviewed) return "最后这一版没人挑过";
        if (job.FreshnessState!=GateFreshness.Fresh) return "没看到最新的依据";
        if (job.MustLook) return "等你看";
        if (job.OutState==GateOutAction.Pending) return "等你一句话";
        return "停在半路";
    }

    // R-49 paragraphs 2 to 4, written from the ledger only.
    internal static string[] Card(LiupeiJobRecord job,GateMove move,long? lastWriteSeq)
    {
        var measured=job.Results.Length==0 ? (job.Manual.Length>0 ? "没有能跑的检查，要你亲自看。" : "没量。") :
            string.Join("；",job.Results.Select(r=>$"`{r.Command}`（{(r.Scope=="quick" ? "小尺" : "全尺")}）"+r.Gauge switch
            {
                "pass" when r.FailedBefore=>"不过",
                "pass"=>"通过",
                "newFail"=>"不过",
                "noResult"=>"没有结果："+r.Note,
                _=>"没量"
            }+(r.FailedBefore ? "，改之前就不过" : "")))
            +(job.MeasuredVersion!=null && job.MeasuredVersion==job.Version ? "。晚于最后一次改动。" : "。最后一次改动之后没有重量。");
        var heavy=job.Findings.Where(f=>f.Severity=="heavy").ToArray();
        var fixedCount=job.Findings.Count(f=>f.Status is "fixed" or "verified");
        var reviewed=job.Rounds==0 ? "没有挑过。" :
            $"挑了 {job.Rounds} 轮，挑出 {job.Findings.Length} 处（重的 {heavy.Length} 处），改了 {fixedCount} 处。"
            +string.Concat(job.Findings.Where(f=>f.Status is not ("fixed" or "verified")).Select(f=>
                $"\n- {f.Path}:{f.Start}　{(f.Severity=="heavy" ? "重" : "轻")}　{f.Trigger} → {f.Outcome}　"+f.Status switch
                {
                    "rebutted"=>"不成立，已了结",
                    "disputed"=>"说不准，要你定",
                    "dismissed"=>"你定了不用改",
                    "open" when f.Severity!="heavy"=>"轻的，没改",
                    _=>"没了结"
                }))
            +(job.ReviewState!=GateReview.Reviewed ? "\n最后这一版没人挑过。" : "");
        var missing=new List<string>();
        if (job.Stuck!=null) missing.Add("走不动了："+job.Stuck);
        if (job.FreshnessState!=GateFreshness.Fresh)
            missing.Add("依据未确认最新："+(string.IsNullOrWhiteSpace(job.FreshnessNote) ? "存在过期或无法读取的依据。" : job.FreshnessNote));
        else if ((job.ReadFiles?.Length ?? 0)+(job.NamedRefs?.Length ?? 0)>0)
            missing.Add("依据已核对，均为最新。");
        if (job.ExternalChanges is { Length:>0 } ext)
            missing.Add("别处同时改过的文件（不算这件活的改动）："+string.Join("、",ext));
        if (job.MustLook) missing.Add("要你亲自看："+string.Join("；",job.Manual));
        if (job.OutAction is { } oa)
        {
            if (oa.State=="verified")
            {
                var who=oa.ByUserOverride ? "已按你在受信界面的决定执行一次" : "已执行并核对";
                missing.Add($"{who}（{oa.Kind}{(oa.Target!=null ? " "+oa.Target : "")}）"+(string.IsNullOrWhiteSpace(oa.VerifyNote) ? "。" : "："+oa.VerifyNote));
            }
            else if (oa.State=="ranUnverified")
                missing.Add($"收不回的动作（{oa.Kind}）已执行但未能核对结果，请亲自确认"+(string.IsNullOrWhiteSpace(oa.VerifyNote) ? "。" : "："+oa.VerifyNote));
            else if (oa.Auth=="authorized")
                missing.Add($"收不回的动作（{oa.Kind}{(oa.Target!=null ? " "+oa.Target : "")}）条件还不齐，尚未放行。");
            else
                missing.Add($"收不回的动作（{oa.Kind}{(oa.Target!=null ? " "+oa.Target : "")}）尚未得到你的明确准许，未执行。");
        }
        else if (job.Irreversible)
            missing.Add("你要的合并、推送、发布这类收不回的动作没有做，要你自己做。");
        if (job.Direct) missing.Add("你点了「直接交」。");
        if (job.CommandLog is { Length:>0 } cmds)
            missing.Add("这件活跑过的命令（脚本内部动作程序无法识别）："+string.Join("；",cmds.Take(12).Select(c=>$"`{c}`")));
        return [measured,reviewed,string.Join("\n",missing)];
    }

    internal static string Brief(LiupeiJobRecord job)=>
        $"量了 {job.Results.Length} 条，挑出 {job.Findings.Length} 处，改了 {job.Findings.Count(f=>f.Status is "fixed" or "verified")} 处";

    internal static string Invariant(FormattableString text)=>text.ToString(CultureInfo.InvariantCulture);
}

internal static partial class LiupeiGateText
{
    internal static System.Text.Json.Nodes.JsonObject? Schema(string name)
    {
        static System.Text.Json.Nodes.JsonObject Field(string type,string about)=>new() { ["type"]=type, ["description"]=about };
        static System.Text.Json.Nodes.JsonArray Names(params string[] values)=>
            new(values.Select(v=>(System.Text.Json.Nodes.JsonNode)System.Text.Json.Nodes.JsonValue.Create(v)!).ToArray());
        var (about,required,fields)=name switch
        {
            SetYardstick=>("写明这件活成没成看什么：能跑的检查，或要用户亲自看的。程序核过才收；没有用户的话时只能加，不能删、不能换",
                Array.Empty<string>(),new System.Text.Json.Nodes.JsonObject
                {
                    ["checks"]=new System.Text.Json.Nodes.JsonObject
                    {
                        ["type"]="array",
                        ["description"]="能跑的检查，每条一个命令",
                        ["items"]=new System.Text.Json.Nodes.JsonObject
                        {
                            ["type"]="object",
                            ["properties"]=new System.Text.Json.Nodes.JsonObject
                            {
                                ["command"]=Field("string","完整命令，不要用 ||、; 或 & 盖过失败"),
                                ["cwd"]=Field("string","相对项目根的目录，一般是仓库顶层，省略为项目根"),
                                ["scope"]=Field("string","quick（修的时候反复量）或 full（只量要交付的那一版），默认 full"),
                                ["seconds"]=Field("integer","最长秒数，默认 3600，最多 14400")
                            },
                            ["required"]=Names("command"),
                            ["additionalProperties"]=false
                        }
                    },
                    ["manual"]=new System.Text.Json.Nodes.JsonObject
                    {
                        ["type"]="array",
                        ["description"]="要用户亲自看的，每条一句",
                        ["items"]=new System.Text.Json.Nodes.JsonObject { ["type"]="string" }
                    }
                }),
            SettleFinding=>("了结一条挑出的错：fixed 表示改了；rebut 表示不成立，必须写可核对的证据",["id","how"],
                new System.Text.Json.Nodes.JsonObject
                {
                    ["id"]=Field("string","挑错回执里的编号"),
                    ["how"]=Field("string","fixed 或 rebut"),
                    ["evidence"]=Field("string","rebut 时必填：指出哪个文件哪几行已经处理了这种情形")
                }),
            HoldJob=>("这条只是回答、活还没完（answer），或这一步做不了（stuck）。只能让结论变弱",["kind","reason"],
                new System.Text.Json.Nodes.JsonObject
                {
                    ["kind"]=Field("string","answer 或 stuck"),
                    ["reason"]=Field("string","一句话说明")
                }),
            _=>default((string,string[],System.Text.Json.Nodes.JsonObject))
        };
        return about==null ? null : new System.Text.Json.Nodes.JsonObject
        {
            ["type"]="function",
            ["function"]=new System.Text.Json.Nodes.JsonObject
            {
                ["name"]=name,
                ["description"]=about,
                ["parameters"]=new System.Text.Json.Nodes.JsonObject
                {
                    ["type"]="object",
                    ["properties"]=fields,
                    ["required"]=Names(required),
                    ["additionalProperties"]=false
                }
            }
        };
    }

    internal static bool TryVerify(ToolCall call,out string? error)
    {
        error=null;
        switch (call.Name)
        {
            case SetYardstick:
                if (!Contracts.TryParse<YardstickArgs>(call,out var y,out error)) return false;
                if ((y!.Checks?.Length ?? 0)+(y.Manual?.Length ?? 0)==0) { error="至少写一条检查或一条要用户亲自看的。";return false; }
                if ((y.Checks?.Length ?? 0)>12 || (y.Manual?.Length ?? 0)>12) { error="检查和要用户看的各最多 12 条。";return false; }
                if (y.Manual?.Any(m=>string.IsNullOrWhiteSpace(m) || m.Length>300) == true) { error="要用户看的每条 1 至 300 字。";return false; }
                return true;
            case SettleFinding:
                if (!Contracts.TryParse<SettleArgs>(call,out var f,out error)) return false;
                if (f!.How is not ("fixed" or "rebut")) { error="how 只能是 fixed 或 rebut。";return false; }
                if (f.How=="rebut" && string.IsNullOrWhiteSpace(f.Evidence)) { error="rebut 必须写证据。";return false; }
                return true;
            case HoldJob:
                if (!Contracts.TryParse<HoldArgs>(call,out var h,out error)) return false;
                if (h!.Kind is not ("answer" or "stuck")) { error="kind 只能是 answer 或 stuck。";return false; }
                if (string.IsNullOrWhiteSpace(h.Reason) || h.Reason.Length>500) { error="reason 写 1 至 500 字。";return false; }
                return true;
            default:
                error="未知工具。";
                return false;
        }
    }
}

// R-47. What a review round hands back, and what a dispute round answers.
internal sealed record LiupeiReviewItem(string Path,int Start,int End,string Quote,string Trigger,string Outcome,
    string Category,string Severity);
internal sealed record LiupeiReviewAnswer(LiupeiReviewItem[] Findings,bool? YardstickAdequate=null,string? Gap=null);
internal sealed record LiupeiDisputeAnswer(string Verdict);

// R-48 §4. What a zero-history permission check round answers.
internal sealed record LiupeiAuthAnswer(bool WantsAction,bool Authorized,string? Kind=null,string? Target=null,
    string? Command=null,string? Quote=null);
