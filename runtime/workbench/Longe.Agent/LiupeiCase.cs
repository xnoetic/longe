using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// R-34, R-36 §6, R-40..R-43 (D-46, D-47, D-58). 六辔 Agent plain-language loading, batch 1A (read-only).
// One case per task. The host owns this ledger: the model only stages drafts and hypotheses through
// stage_liupei_snapshot, probes are recorded by the host, and every promotion, reading, gate and the
// program-written half of the delivery card is computed here without the model.

// What the model may stage. Field names are a machine contract (04-agent.md).
internal sealed record LiupeiStageCovenant(string Goal,string? Target=null,string[]? Scope=null,string[]? Acceptance=null,
    string[]? Protect=null,int Budget=0,string[]? Readings=null);
internal sealed record LiupeiStageFactor(string Id,string Name);
// A program-checkable expectation, written before the probe runs (R-41 §2, measurement).
// read_file: contains | absent (absent only over a complete read). search_text, find_files: atLeast | none.
internal sealed record LiupeiStageExpect(string Tool,string? Path=null,string? Pattern=null,string? Include=null,
    string Op="contains",string? Value=null);
internal sealed record LiupeiStageRelation(string Id,string From,string To,string Effect,string Claim,string? Check=null,
    LiupeiStageExpect? Expect=null,string[]? Quotes=null);
// R-30 §2, R-40 势. Competing explanations and the read-only contrasts that tell them apart. Each
// explanation predicts whether the contrast's expectation is met: hit, miss or unknown.
internal sealed record LiupeiStageExplanation(string Id,string Name);
internal sealed record LiupeiStageContrast(string Id,string Name,LiupeiStageExpect Expect,Dictionary<string,string> Predictions);
internal sealed record LiupeiStageQuote(string Id,string Probe,string Text,string? Origin=null);
internal sealed record LiupeiStageRemedy(string Factor,string Via,string Action);
internal sealed record LiupeiStageColdRead(string Relation,string[]? Quotes=null,string? Answer=null);
// The target is a relation or an explanation.
internal sealed record LiupeiStageConfirm(string Relation,string Question,string[] Options,string Holds);
internal sealed record LiupeiStageOrdinary(string Quote,string Result);
internal sealed record LiupeiStageDelivery(string Result,string Next);
internal sealed record LiupeiStageArgs(LiupeiStageCovenant? Covenant=null,LiupeiStageFactor[]? Factors=null,
    LiupeiStageRelation[]? Relations=null,LiupeiStageExplanation[]? Explanations=null,LiupeiStageContrast[]? Contrasts=null,
    LiupeiStageQuote[]? Quotes=null,LiupeiStageRemedy[]? Remedies=null,LiupeiStageColdRead[]? ColdRead=null,
    LiupeiStageConfirm[]? Confirm=null,LiupeiStageOrdinary? Ordinary=null,LiupeiStageDelivery? Delivery=null);

// What a probe returned, recorded by the host (the deed account). Lines keep the original text the
// model was shown, without line-number prefixes; digests are of whole files at read time.
internal sealed record LiupeiProbeLine(string Path,int Line,string Text);
internal sealed record LiupeiProbe(string Call,string Tool,string? Path,string? Pattern,string? Include,
    LiupeiProbeLine[] Lines,IReadOnlyDictionary<string,string> Digests,int Count,bool Complete);

// The program's one permitted next move (R-34 §3).
[System.Text.Json.Serialization.JsonConverter(typeof(LiupeiMoveJson))]
internal enum LiupeiMove { Draft, Confirm, Reread, Check, Deliver }
internal sealed class LiupeiMoveJson() : System.Text.Json.Serialization.JsonStringEnumConverter<LiupeiMove>(System.Text.Json.JsonNamingPolicy.CamelCase, false);
internal sealed record LiupeiNext(LiupeiMove Move,string Text,string? Relation=null,string[]? Files=null,string? Contrast=null);

// Journal-safe views: names, claims, locations and digests, never the evidence text itself.
// Text is the claim as the user reads it, with both ends named (the covenant card shows it).
internal sealed record LiupeiRelationView(string Id,string From,string To,string Effect,string Claim,string Status,
    string? Route=null,bool ColdReadUsed=false,string? Text=null);
// R-41 §2. A quote enters the fact zone with its place and the digest of the file it was read from.
internal sealed record LiupeiQuoteView(string Id,string Path,int From,int To,bool Stale,string? Digest=null,string? Origin=null);
internal sealed record LiupeiExplanationView(string Id,string Name,bool Live);
internal sealed record LiupeiCovenantView(int Version,string Goal,string[] Scope,string[] Acceptance,
    string[] Protect,int Budget,LiupeiRelationView[] Readings,string? Target=null);
internal sealed record LiupeiBudgetView(int Cap,int Reserve,int UsedExplore,int UsedVerify,bool Converged,int ReserveTriggers);
// Check says what a measured fact was measured with, so the reader can judge whether it bears on the claim.
internal sealed record LiupeiBasisItem(string Kind,string Text,string? Path=null,int From=0,int To=0,string? Route=null,
    string? Digest=null,string? Check=null);
internal sealed record LiupeiCardView(string Badge,string Result,string Next,LiupeiBasisItem[] Basis,string[] Uncertain,
    int Sources);
internal sealed record LiupeiCaseRecord(string Kind,int Version,string Covenant,LiupeiNext? Next=null,string? Reins=null,
    LiupeiBudgetView? Budget=null,LiupeiRelationView[]? Relations=null,LiupeiExplanationView[]? Explanations=null,
    LiupeiCovenantView? Card=null,LiupeiCardView? Delivery=null,string? Triage=null,string[]? Rejected=null,
    string? Kernel=null,LiupeiQuoteView[]? Quotes=null);

internal sealed class LiupeiCase
{
    internal const string Goal="goal";
    internal const int MaxBudget=64;
    private static readonly Regex Key=new(@"^[A-Za-z][A-Za-z0-9_-]{0,31}\z",RegexOptions.CultureInvariant);
    private static readonly string[] Effects=["helps","hinders"];
    private static readonly string[] Outcomes=["hit","miss","unknown"];

    private sealed class QuoteEntry(string id,string path,int from,int to,string text,string? origin,string? digest)
    {
        internal string Id { get; }=id;
        internal string Path { get; }=path;
        internal int From { get; }=from;
        internal int To { get; }=to;
        // The digest of the file at the read the quote was taken from; null for granted materials.
        internal string? Digest { get; }=digest;
        // In memory only: the passage a cold read is shown. Never journalled.
        internal string Text { get; }=text;
        internal string? Origin { get; }=origin;
        internal bool Stale;
    }

    private sealed class RelationEntry(LiupeiStageRelation staged,string digest,int order)
    {
        internal LiupeiStageRelation Staged=staged;
        internal string Digest=digest;
        internal int Order { get; }=order;
        internal LiupeiRelation Status=LiupeiRelation.Hypothesis;
        // The probe sequence after which the expectation may be measured (R-41 §2: written first).
        internal int ExpectAfter;
        // Files whose cross-section a measured or cold-read fact rests on (察今).
        internal string[] Evidence=[];
        // A fact withdrawn because a file it rested on changed (R-36 §6).
        internal bool Withdrawn;
    }

    private sealed class ContrastEntry(LiupeiStageContrast staged,int order,int after)
    {
        internal LiupeiStageContrast Staged { get; }=staged;
        internal int Order { get; }=order;
        internal int ExpectAfter { get; }=after;
        internal string? Outcome;
        internal string[] Eliminated=[];
    }

    private readonly Dictionary<string,string> factors=new(StringComparer.Ordinal);
    private readonly Dictionary<string,RelationEntry> relations=new(StringComparer.Ordinal);
    private readonly Dictionary<string,(string Name,int Order,bool Out)> explanations=new(StringComparer.Ordinal);
    private readonly Dictionary<string,ContrastEntry> contrasts=new(StringComparer.Ordinal);
    private readonly Dictionary<string,QuoteEntry> quotes=new(StringComparer.Ordinal);
    private readonly List<LiupeiProbe> probes=[];
    private readonly List<LiupeiStageRemedy> remedies=[];
    // 察今: what each file looked like when it was read, keyed by its project path.
    private readonly Dictionary<string,string> readDigests=new(StringComparer.Ordinal);
    private readonly HashSet<string> staleFiles=new(StringComparer.Ordinal);
    // R-42 §4. Convergence is sticky within a case, so the reserve stops exploring at most once.
    private bool blockedCounted;

    private enum OrdinaryTriageState { NotTried, Pending, DecidedOrdinary, Rejected }

    private OrdinaryTriageState ordinaryState=OrdinaryTriageState.NotTried;

    internal LiupeiCovenant Covenant { get; private set; }=LiupeiCovenant.None;
    internal LiupeiStageCovenant? Draft { get; private set; }
    internal LiupeiStageCovenant? Locked { get; private set; }
    internal int CovenantVersion { get; private set; }
    internal int Version { get; private set; }
    internal int Cap { get; private set; }
    internal int UsedExplore { get; private set; }
    internal int UsedVerify { get; private set; }
    internal int ReserveTriggers { get; private set; }
    internal bool Ordinary=>ordinaryState==OrdinaryTriageState.DecidedOrdinary;
    // D-79. The program's answer when the ordinary cold read held: the verified result and the place of the passage.
    internal string? OrdinaryAnswer { get; private set; }
    internal bool OrdinaryTried=>ordinaryState!=OrdinaryTriageState.NotTried;
    internal bool QuestionPending { get; set; }
    internal bool PlanMode { get; set; }
    internal bool ProjectBound { get; init; }
    internal bool HasMaterials { get; init; }
    // The user's own words for this case (立问). The ordinary cold read sees them (D-79).
    internal string Question { get; init; }="";

    internal int Reserve=>LiupeiReins.Reserve(Cap);
    internal int Remaining=>Math.Max(0,Cap-UsedExplore-UsedVerify);
    internal bool CovenantLocked=>Covenant==LiupeiCovenant.Locked;
    // R-42 §2. Before locking there is no check limit; the task's own step limit governs probes.
    internal bool ExploreAllowed=>!CovenantLocked || LiupeiReins.ProbeAllowed(Cap,UsedExplore,UsedVerify);
    internal bool Converged=>CovenantLocked && !LiupeiReins.ProbeAllowed(Cap,UsedExplore,UsedVerify);
    internal int ProbeCount=>probes.Count;
    private string[] Live=>explanations.Where(e=>!e.Value.Out).OrderBy(e=>e.Value.Order).Select(e=>e.Key).ToArray();

    internal static string ToolName(LiupeiTool tool)=>tool switch
    {
        LiupeiTool.FindFiles=>ProjectTools.Find,
        LiupeiTool.SearchText=>ProjectTools.Search,
        LiupeiTool.ReadFile=>ProjectTools.ReadFile,
        LiupeiTool.ReadMaterial=>Contracts.Read,
        LiupeiTool.StageSnapshot=>Contracts.Snapshot,
        LiupeiTool.UpdateTodos=>Dialogue.Todo,
        LiupeiTool.AskUser=>Dialogue.Ask,
        _=>throw new DeskError("DENIED")
    };

    // ---------- Probes (the deed account, recorded by the host) ----------

    // R-42 §2. After the covenant locks every probe spends one check from the share outside the
    // reserve. A probe the reserve stops is counted as one trigger and never runs.
    internal bool ClaimProbe()
    {
        if (!CovenantLocked) return true;
        if (!LiupeiReins.ProbeAllowed(Cap,UsedExplore,UsedVerify))
        {
            Blocked();
            return false;
        }
        UsedExplore++;
        return true;
    }

    internal void Record(LiupeiProbe probe)
    {
        probes.Add(probe);
        Version++;
        foreach (var (path,digest) in probe.Digests)
        {
            // R-36 §6. A file read again that changed meanwhile withdraws what rested on the earlier read,
            // even when the change was never seen between rounds.
            if (readDigests.TryGetValue(path,out var before) && !LiupeiReins.StillCurrent(before,digest)) Withdraw(path);
            readDigests[path]=digest;
            staleFiles.Remove(path);
        }
        Measure(probe);
    }

    // R-41 §2. A relation or contrast whose expectation was written before this probe is measured by the program.
    private void Measure(LiupeiProbe probe)
    {
        var at=probes.Count;
        foreach (var r in relations.Values.OrderBy(r=>r.Order))
        {
            var e=r.Staged.Expect;
            if (e==null || r.ExpectAfter>=at || !Matches(e,probe) || Evaluate(e,probe) is not { } hit) continue;
            if (LiupeiReins.Promote(r.Status,new(LiupeiPromotionKind.Measure,ExpectationFirst:true,Hit:hit)) is not { } status) continue;
            if (status==LiupeiRelation.FactMeasured && r.Status!=LiupeiRelation.FactMeasured)
            {
                // A search or a find that matched no file still rests on what the case has read: any change withdraws it.
                r.Evidence=probe.Digests.Count>0 ? probe.Digests.Keys.ToArray() : readDigests.Keys.ToArray();
                r.Withdrawn=false;
            }
            r.Status=status;
        }
        foreach (var c in contrasts.Values.Where(c=>c.Outcome==null).OrderBy(c=>c.Order))
        {
            if (c.ExpectAfter>=at || !Matches(c.Staged.Expect,probe) || Evaluate(c.Staged.Expect,probe) is not { } hit) continue;
            c.Outcome=hit ? "hit" : "miss";
            var gone=new List<string>();
            foreach (var id in Live)
            {
                var said=c.Staged.Predictions.GetValueOrDefault(id);
                if (said is "hit" or "miss" && said!=c.Outcome)
                {
                    var e=explanations[id];
                    explanations[id]=(e.Name,e.Order,true);
                    gone.Add(id);
                }
            }
            c.Eliminated=[..gone];
        }
    }

    private static bool Matches(LiupeiStageExpect e,LiupeiProbe p)=>e.Tool==p.Tool && e.Tool switch
    {
        ProjectTools.ReadFile=>Same(e.Path,p.Path),
        ProjectTools.Search=>e.Pattern==p.Pattern && Same(e.Path,p.Path) && e.Include==p.Include,
        ProjectTools.Find=>e.Pattern==p.Pattern,
        _=>false
    };

    private static bool Same(string? a,string? b)=>Trim(a)==Trim(b);
    private static string Trim(string? path)
    {
        var p=(path ?? ".").Trim();
        while (p.StartsWith("./",StringComparison.Ordinal)) p=p[2..];
        return p.TrimEnd('/') is "" or "." ? "." : p.TrimEnd('/');
    }

    // Null means the probe cannot decide this expectation, for example a miss over a partial read.
    private static bool? Evaluate(LiupeiStageExpect e,LiupeiProbe p)=>e.Op switch
    {
        "contains"=>p.Lines.Any(l=>l.Text.Contains(e.Value!,StringComparison.Ordinal)) ? true : p.Complete ? false : null,
        "absent"=>p.Complete ? !p.Lines.Any(l=>l.Text.Contains(e.Value!,StringComparison.Ordinal)) : null,
        "atLeast"=>p.Count>=int.Parse(e.Value!,CultureInfo.InvariantCulture) ? true : p.Complete ? false : null,
        "none"=>p.Complete ? p.Count==0 : p.Count>0 ? false : null,
        _=>null
    };

    // ---------- 察今 (R-36 §6) ----------

    internal IEnumerable<string> ReadFiles=>readDigests.Keys.ToArray();

    // Compares what each read file looks like now with what was read. A changed file withdraws the
    // quotes and the measured or cold-read facts that rest on it, and must be read again.
    internal string[] CheckToday(Func<string,string?> digestNow)
    {
        foreach (var (path,digest) in readDigests.ToArray())
        {
            if (staleFiles.Contains(path)) continue;
            if (digestNow(path) is { } now && LiupeiReins.StillCurrent(digest,now)) continue;
            staleFiles.Add(path);
            Version++;
            Withdraw(path);
        }
        return staleFiles.Order(StringComparer.Ordinal).ToArray();
    }

    // The quotes from the earlier read of this file are void, and every measured or cold-read fact that
    // rested on it goes back to the hypothesis zone. A cold read once used stays used (D-58).
    private void Withdraw(string path)
    {
        foreach (var q in quotes.Values.Where(q=>q.Path==path)) q.Stale=true;
        foreach (var r in relations.Values.Where(r=>r.Evidence.Contains(path,StringComparer.Ordinal)))
        {
            if (r.Status is not (LiupeiRelation.FactColdRead or LiupeiRelation.FactMeasured))
            {
                r.Evidence=[];
                continue;
            }
            r.Status=r.Status==LiupeiRelation.FactColdRead
                ? LiupeiRelation.HypothesisColdReadUsed
                : LiupeiRelation.Hypothesis;
            r.Evidence=[];
            r.Withdrawn=true;
        }
    }

    // ---------- Staging ----------

    // Evidence names the files of the passages shown. An ordinary job carries the answer the program gives if it holds.
    internal sealed record ColdReadJob(string Relation,string Passage,string Claim,string[] Evidence,bool Ordinary=false,
        string? Answer=null);
    internal sealed record StageResult(string[] Rejected,ColdReadJob[] ColdReads,LiupeiStageConfirm[] Confirms,
        bool CardStaged,LiupeiStageDelivery? Delivery);

    // Applies one staging. Rejections are explained to the model; nothing the model says becomes a fact.
    internal StageResult Stage(LiupeiStageArgs args)
    {
        var rejected=new List<string>();
        var cardStaged=false;
        foreach (var f in Take(args.Factors,32,"因素",rejected))
        {
            if (f==null || !Key.IsMatch(f.Id ?? "") || f.Id==Goal || !Short(f.Name,80)) { rejected.Add("因素的编号或名称不合规。");continue; }
            if (factors.TryGetValue(f.Id!,out var name) && name!=f.Name) { rejected.Add($"因素 {f.Id} 已有名称，不能改。");continue; }
            if (factors.Count>=32 && !factors.ContainsKey(f.Id!)) { rejected.Add("因素最多三十二个。");continue; }
            factors[f.Id!]=f.Name;
        }
        foreach (var q in Take(args.Quotes,32,"摘录",rejected))
            if (AddQuote(q) is { } why) rejected.Add(why);
        foreach (var r in Take(args.Relations,32,"关系",rejected))
            if (AddRelation(r) is { } why) rejected.Add(why);
        foreach (var e in Take(args.Explanations,8,"解释",rejected))
        {
            if (e==null || !Key.IsMatch(e.Id ?? "") || !Short(e.Name,80) || relations.ContainsKey(e.Id!) || e.Id==Goal)
            { rejected.Add("解释的编号或名称不合规，编号不能与关系重复。");continue; }
            if (explanations.TryGetValue(e.Id!,out var known) && known.Name!=e.Name) { rejected.Add($"解释 {e.Id} 已有名称，不能改。");continue; }
            if (explanations.Where(x=>x.Key!=e.Id && x.Value.Name==e.Name).Select(x=>x.Key).FirstOrDefault() is { } clash)
            { rejected.Add($"解释 {e.Id} 的名称和 {clash} 重复，换一个名称。");continue; }
            if (explanations.Count>=8 && !explanations.ContainsKey(e.Id!)) { rejected.Add("解释最多八个。");continue; }
            if (!explanations.ContainsKey(e.Id!)) explanations[e.Id!]=(e.Name,explanations.Count,false);
        }
        foreach (var c in Take(args.Contrasts,16,"对照",rejected))
            if (AddContrast(c) is { } why) rejected.Add(why);
        foreach (var m in Take(args.Remedies,16,"办法",rejected))
        {
            if (m==null || !factors.ContainsKey(m.Factor ?? "") || !factors.ContainsKey(m.Via ?? "") || m.Factor==m.Via ||
                !Short(m.Action,80)) { rejected.Add("办法要指明两个已有因素和一句做法。");continue; }
            if (!remedies.Contains(m) && remedies.Count<16) remedies.Add(m);
        }
        if (args.Covenant is { } draft)
        {
            if (Ordinary) rejected.Add("这件事已按现成判据作答，不出约定卡。");
            else if (CheckCovenant(draft) is { } why) rejected.Add(why);
            else if (LiupeiReins.CovenantStep(Covenant,LiupeiCovenantEvent.StageDraft) is { } next)
            {
                Covenant=next;
                Draft=draft;
                cardStaged=true;
            }
            else rejected.Add("名契已锁定，执行者不能改名契；要改须由用户重新立问。");
        }
        var colds=new List<ColdReadJob>();
        var ordinaryAlone=false;
        foreach (var c in Take(args.ColdRead,4,"冷读",rejected))
        {
            // D-58. One cold read per relation, also within one staging.
            if (c!=null && colds.Any(j=>j.Relation==c.Relation)) { rejected.Add($"关系 {c.Relation} 这次已请过冷读。");continue; }
            var (job,why)=ColdRead(c!);
            if (why!=null) rejected.Add(why);
            else if (job!=null) colds.Add(job);
        }
        var confirms=new List<LiupeiStageConfirm>();
        foreach (var c in Take(args.Confirm,4,"确认",rejected))
        {
            var target=c?.Relation ?? "";
            var open=relations.TryGetValue(target,out var r) && !IsFact(r.Status) ||
                explanations.TryGetValue(target,out var e) && !e.Out && Live.Length>=2;
            if (!open) { rejected.Add("请用户确认的只能是没升为事实的关系，或还没分开的解释。");continue; }
            if (!Short(c!.Question,800) || c.Options is not {Length:>=2 and <=8} || c.Options.Any(o=>!Short(o,160)) ||
                c.Options.Distinct(StringComparer.Ordinal).Count()!=c.Options.Length || !c.Options.Contains(c.Holds))
            { rejected.Add("确认问题要有两到八个选项，并指明哪一项表示成立。");continue; }
            confirms.Add(c);
        }
        if (args.Ordinary is { } ordinary)
        {
            if (OrdinaryTried) rejected.Add("普通核对只能试一次。");
            else if (Covenant!=LiupeiCovenant.None || relations.Count>0) rejected.Add("已经开始装盘，不能再改走普通核对。");
            else if (!quotes.TryGetValue(ordinary.Quote ?? "",out var q) || q.Stale) rejected.Add("援引的原文不在已读的回执里。");
            else if (!Short(ordinary.Result,400)) rejected.Add("请写出这条记录决定的唯一结果。");
            else
            {
                ordinaryState=OrdinaryTriageState.Pending;
                // D-79. The zero-history round sees the passage, the user's question and the result only. If it
                // holds, the program answers with that result and the place of the passage; no model round follows.
                var result=Normalize(ordinary.Result);
                colds.Add(new("ordinary",q.Text,"只凭这段原文，就能唯一确定下面这个问题的结果。\n问题："+Normalize(Question)+
                    "\n结果："+result,[q.Path],true,result.TrimEnd('。','.')+"。\n\n依据："+Location(q)));
                if (confirms.Count>0 || args.Delivery!=null)
                {
                    rejected.Add("普通核对要单独交：等冷读有了结果，再决定问用户还是交付。");
                    confirms.Clear();
                    ordinaryAlone=true;
                }
            }
        }
        if (cardStaged && confirms.Count>0)
        {
            rejected.Add("约定卡和确认问题要分开交：先等用户确认约定卡，关键读法随卡一起确认。");
            confirms.Clear();
        }
        var delivery=ordinaryAlone ? null : args.Delivery;
        if (delivery!=null && (!Short(delivery.Result,4000) || delivery.Next==null || delivery.Next.Length>2000 ||
            delivery.Next.Contains('\0')))
        {
            rejected.Add("交付要写「结果」与「下一步」。");
            delivery=null;
        }
        if (delivery!=null && (cardStaged || confirms.Count>0))
        {
            rejected.Add("交付要单独交：先等约定卡或确认问题有了回答。");
            delivery=null;
        }
        Version++;
        return new(rejected.ToArray(),colds.ToArray(),confirms.ToArray(),cardStaged,delivery);
    }

    private static IEnumerable<T> Take<T>(T[]? items,int max,string what,List<string> rejected)
    {
        if (items==null) return [];
        if (items.Length>max) rejected.Add($"一次最多交 {max} 条{what}，多出的没有受理。");
        return items.Take(max);
    }

    private static bool Short(string? text,int max)=>!string.IsNullOrWhiteSpace(text) && text.Length<=max &&
        !text.Contains('\0');

    private static bool IsFact(LiupeiRelation r)=>
        r is LiupeiRelation.FactMeasured or LiupeiRelation.FactHuman or LiupeiRelation.FactColdRead;

    private string? CheckCovenant(LiupeiStageCovenant c)
    {
        if (!Short(c.Goal,80)) return "约定卡要用一句话（八十字以内）写做成什么。";
        if (c.Budget is <0 or >MaxBudget) return $"最多查几次要在 0 到 {MaxBudget} 之间。";
        if (c.Target!=null && !Short(c.Target,400)) return "动哪一份要写一个路径，或者不写。";
        foreach (var list in new[]{c.Scope,c.Acceptance})
            if (list is {Length:>16} || list?.Any(i=>!Short(i,400))==true) return "约定卡的每一栏最多十六条，每条一句。";
        if (c.Protect is {Length:>16} || c.Protect?.Any(i=>!Short(i,80))==true) return "不碰什么最多十六条，每条八十字以内。";
        if (c.Readings is {Length:>16}) return "关键读法最多十六条。";
        foreach (var id in c.Readings ?? [])
            if (!relations.TryGetValue(id ?? "",out var r) || r.Status==LiupeiRelation.Refuted)
                return "关键读法要引用已交来的、没被否的关系。";
        return null;
    }

    private string? AddQuote(LiupeiStageQuote q)
    {
        if (q==null || !Key.IsMatch(q.Id ?? "") || !Short(q.Text,4000)) return "原文摘录的编号或文字不合规。";
        if (quotes.ContainsKey(q.Id!)) return $"摘录 {q.Id} 已存在。";
        if (quotes.Count>=64) return "摘录最多六十四段。";
        var probe=probes.LastOrDefault(p=>p.Call==q.Probe);
        if (probe==null) return $"摘录 {q.Id} 引用的探针回执不存在。";
        if (Locate(probe,q.Text) is not var (path,from,to)) return $"摘录 {q.Id} 不在那次探针读到的原文里，摘录要逐字。";
        if (staleFiles.Contains(path)) return $"摘录 {q.Id} 所在的 {path} 在读过之后变了，先重读。";
        var digest=probe.Digests.GetValueOrDefault(path);
        // R-36 §6. A quote is taken from the latest read of its file, never from a cross-section since replaced.
        if (digest!=null && readDigests.TryGetValue(path,out var now) && !LiupeiReins.StillCurrent(digest,now))
            return $"摘录 {q.Id} 取自 {path} 变之前的那次读取，要从最近一次读到的原文里摘。";
        if (q.Origin!=null && (!quotes.TryGetValue(q.Origin,out var origin) || origin.Origin!=null))
            return $"摘录 {q.Id} 指向的原件不是已有的原文摘录。";
        quotes[q.Id!]=new(q.Id!,path,from,to,Normalize(q.Text),q.Origin,digest);
        return null;
    }

    private static string Location(QuoteEntry q)=>q.To>q.From ? $"{q.Path} 第 {q.From} 至 {q.To} 行" : $"{q.Path} 第 {q.From} 行";

    private static string Normalize(string text)=>Regex.Replace(text.Trim(),@"\s+"," ");

    // Finds the quote verbatim (whitespace collapsed) inside consecutive lines of one file of the probe.
    private static (string Path,int From,int To)? Locate(LiupeiProbe probe,string quote)
    {
        var needle=Normalize(quote);
        foreach (var file in probe.Lines.GroupBy(l=>l.Path))
        {
            var lines=file.ToArray();
            for (int i=0;i<lines.Length;i++)
            {
                var text=new StringBuilder();
                for (int j=i;j<lines.Length && (j==i || lines[j].Line==lines[j-1].Line+1);j++)
                {
                    if (j>i) text.Append(' ');
                    text.Append(Normalize(lines[j].Text));
                    var joined=text.ToString();
                    var at=joined.IndexOf(needle,StringComparison.Ordinal);
                    if (at<0) { if (joined.Length>needle.Length*4+4096) break; continue; }
                    // The match must begin in the first line, so the reported range is the smallest one.
                    if (at>=Normalize(lines[i].Text).Length) break;
                    return (file.Key,lines[i].Line,lines[j].Line);
                }
            }
        }
        return null;
    }

    private string? AddRelation(LiupeiStageRelation r)
    {
        if (r==null || !Key.IsMatch(r.Id ?? "") || r.Id==Goal || explanations.ContainsKey(r.Id!)) return "关系的编号不合规，编号不能与解释重复。";
        if (!Effects.Contains(r.Effect) || r.From==r.To || !Known(r.From) || !Known(r.To) || r.From==Goal)
            return $"关系 {r.Id} 要连接两个已有因素或目标，效果写 helps 或 hinders。";
        if (!Short(r.Claim,400) || (r.Check!=null && !Short(r.Check,400))) return $"关系 {r.Id} 要用一句话说明主张。";
        if (r.Quotes is {Length:>8} || r.Quotes?.Any(q=>!quotes.ContainsKey(q ?? ""))==true) return $"关系 {r.Id} 引用的摘录不存在。";
        if (r.Expect is { } e)
        {
            if (CheckExpect(e) is { } why) return $"关系 {r.Id} 的预期不可判：{why}";
            // R-41 §2. Written first means written before its answer was seen: a probe already run decides a
            // new expectation. One handed in again unchanged keeps its place.
            if (relations.GetValueOrDefault(r.Id!)?.Staged.Expect!=e && Seen(e))
                return $"关系 {r.Id} 的预期，前面的探针已经能判出结果，不算先写下的预期。可请用户确认，或请求冷读。";
        }
        var digest=Wire.Digest(new LiupeiRelationDigestPayload(r.From,r.To,r.Effect,r.Claim,r.Check,r.Expect,r.Quotes ?? []));
        // D-58. One pair of ends with one effect is one relation, whatever its number: a cold read once
        // used, or a refutation, cannot be shed by handing the same relation in under a new number.
        if (relations.Values.FirstOrDefault(x=>x.Staged.Id!=r.Id && x.Staged.From==r.From && x.Staged.To==r.To &&
            x.Staged.Effect==r.Effect) is { } same)
            return $"关系 {r.Id} 和 {same.Staged.Id} 连着同一对因素，效果也相同，算同一条关系。要改说法，用 {same.Staged.Id} 重交。";
        if (relations.TryGetValue(r.Id!,out var known))
        {
            if (known.Staged.From!=r.From || known.Staged.To!=r.To || known.Staged.Effect!=r.Effect)
                return $"关系 {r.Id} 已指向别的因素，换一个编号。";
            if (known.Digest==digest)
            {
                // D-58. A refuted relation handed in verbatim is not accepted.
                return LiupeiReins.Promote(known.Status,new(LiupeiPromotionKind.ResubmitVerbatim))==null
                    ? $"关系 {r.Id} 已被冷读否定，原样再交不受理。可改带一条程序可判的预期，或请用户确认。" : null;
            }
            // R-41 §2. A fact is about the claim that was checked: its claim, expectation and quotes stay as checked.
            if (IsFact(known.Status)) return $"关系 {r.Id} 已升为事实，不能再改说法、预期或摘录。";
            known.Staged=r;
            known.Digest=digest;
            if (r.Expect!=null) known.ExpectAfter=probes.Count;
            return null;
        }
        if (relations.Count>=64) return "关系最多六十四条。";
        relations[r.Id!]=new(r,digest,relations.Count) { ExpectAfter=probes.Count };
        return null;
    }

    private string? AddContrast(LiupeiStageContrast c)
    {
        if (c==null || !Key.IsMatch(c.Id ?? "") || !Short(c.Name,80) || c.Expect==null || c.Predictions==null)
            return "对照要有编号、名称、预期和各解释的预言。";
        if (contrasts.ContainsKey(c.Id!)) return $"对照 {c.Id} 已存在，不能改；要改换一个编号。";
        if (contrasts.Count>=16) return "对照最多十六个。";
        if (CheckExpect(c.Expect) is { } why) return $"对照 {c.Id} 的预期不可判：{why}";
        if (Seen(c.Expect)) return $"对照 {c.Id} 的预期，前面的探针已经能判出结果，不算先写下的预期。";
        if (c.Predictions.Count>8 || c.Predictions.Any(p=>!explanations.ContainsKey(p.Key) || !Outcomes.Contains(p.Value)))
            return $"对照 {c.Id} 的预言要逐条对应已交来的解释，写 hit、miss 或 unknown。";
        contrasts[c.Id!]=new(c,contrasts.Count,probes.Count);
        return null;
    }

    private bool Known(string? id)=>id==Goal || factors.ContainsKey(id ?? "");

    private bool Seen(LiupeiStageExpect e)=>probes.Any(p=>Matches(e,p) && Evaluate(e,p) is not null);

    private static string? CheckExpect(LiupeiStageExpect e)
    {
        static bool Name(string? v)=>!string.IsNullOrWhiteSpace(v) && v.Length<=4096 && !v.Contains('\0');
        return e.Tool switch
        {
            ProjectTools.ReadFile when !Name(e.Path)=>"要写读哪个文件。",
            ProjectTools.ReadFile when e.Op is not ("contains" or "absent") || !Short(e.Value,400)=>"读文件的预期写 contains 或 absent 和一段原文。",
            // Lines are compared one by one, so a value across lines could never match.
            ProjectTools.ReadFile when e.Value!.IndexOfAny(['\n','\r'])>=0=>"读文件的预期，原文要在一行之内。",
            ProjectTools.Search or ProjectTools.Find when !Name(e.Pattern)=>"要写查找或搜索的模式。",
            ProjectTools.Search or ProjectTools.Find when e.Op=="none"=>null,
            ProjectTools.Search or ProjectTools.Find when e.Op=="atLeast" &&
                int.TryParse(e.Value,NumberStyles.None,CultureInfo.InvariantCulture,out var n) && n is >=1 and <=250=>null,
            ProjectTools.Search or ProjectTools.Find=>"查找和搜索的预期写 none，或 atLeast 和一个 1 到 250 的数。",
            ProjectTools.ReadFile=>null,
            _=>"预期只能针对 read_file、search_text 或 find_files。"
        };
    }

    // R-41 §2, D-58. The host runs a cold read in a separate zero-history round. A cold read the
    // drafting round answers itself is refused, and each relation is cold read at most once.
    private (ColdReadJob?,string?) ColdRead(LiupeiStageColdRead c)
    {
        if (c==null || !relations.TryGetValue(c.Relation ?? "",out var r)) return (null,"请冷读的关系不存在。");
        if (IsFact(r.Status)) return (null,null);
        if (c.Answer!=null && LiupeiReins.Promote(r.Status,new(LiupeiPromotionKind.ColdRead,ByDrafter:true))==null)
            return (null,$"关系 {r.Staged.Id} 不能由起草的回合自己冷读，冷读由宿主另开零历史回合来做。");
        if (LiupeiReins.Promote(r.Status,new(LiupeiPromotionKind.ColdRead,Answer:LiupeiColdAnswer.Unclear))==null)
            return (null,r.Status==LiupeiRelation.Refuted
                ? $"关系 {r.Staged.Id} 已被冷读否定，不再冷读；可改走实测或请用户确认。"
                : $"关系 {r.Staged.Id} 已冷读过一次，不再冷读；可改走实测或请用户确认。");
        var ids=c.Quotes is {Length:>0} ? c.Quotes : r.Staged.Quotes ?? [];
        var passages=ids.Take(8).Select(id=>quotes.GetValueOrDefault(id ?? "")).ToArray();
        if (passages.Length==0 || passages.Any(p=>p==null || p.Stale)) return (null,$"冷读关系 {r.Staged.Id} 要附上已读到的原文摘录。");
        // R-42 §2, D-80. After locking, a cold read spends one check from the share outside the reserve.
        if (CovenantLocked)
        {
            if (!LiupeiReins.ProbeAllowed(Cap,UsedExplore,UsedVerify))
            {
                Blocked();
                return (null,"留给探查的额度用完了，进入收束，不再冷读。");
            }
            UsedExplore++;
        }
        return (new(r.Staged.Id,string.Join("\n",passages.Select(p=>p!.Text)),Claim(r.Staged),
            passages.Select(p=>p!.Path).Distinct(StringComparer.Ordinal).ToArray()),null);
    }

    private string Claim(LiupeiStageRelation r)=>
        "「"+Name(r.From)+"」"+(r.Effect=="hinders" ? "妨碍" : "帮助")+"「"+Name(r.To)+"」："+r.Claim;

    private string Name(string id)=>id==Goal ? Locked?.Goal ?? Draft?.Goal ?? "目标" : factors.GetValueOrDefault(id) ?? id;

    // Applies the answer of a host-run cold read. The ordinary question decides triage only.
    internal void ColdReadAnswered(ColdReadJob job,LiupeiColdAnswer answer)
    {
        if (job.Ordinary)
        {
            if (ordinaryState!=OrdinaryTriageState.Pending) return;
            if (answer==LiupeiColdAnswer.Holds && Covenant==LiupeiCovenant.None && relations.Count==0)
            {
                ordinaryState=OrdinaryTriageState.DecidedOrdinary;
                OrdinaryAnswer=job.Answer;
            }
            else
            {
                ordinaryState=OrdinaryTriageState.Rejected;
            }
            return;
        }
        if (!relations.TryGetValue(job.Relation,out var r)) return;
        if (LiupeiReins.Promote(r.Status,new(LiupeiPromotionKind.ColdRead,Answer:answer)) is not { } status) return;
        r.Status=status;
        r.Withdrawn=false;
        Version++;
        if (status==LiupeiRelation.FactColdRead) r.Evidence=job.Evidence;
    }

    // R-41 §2. 人定 through a question the host put to the user. Confirming one explanation separates
    // the competing ones.
    internal void Confirmed(string target,bool yes)
    {
        if (relations.TryGetValue(target,out var r))
        {
            if (LiupeiReins.Promote(r.Status,new(LiupeiPromotionKind.Confirm,Yes:yes)) is { } status && status!=r.Status)
            {
                r.Status=status;
                r.Withdrawn=false;
                Version++;
            }
            return;
        }
        if (!yes || !explanations.TryGetValue(target,out var chosen) || chosen.Out) return;
        var eliminated=false;
        foreach (var id in Live.Where(id=>id!=target))
        {
            var e=explanations[id];
            explanations[id]=(e.Name,e.Order,true);
            eliminated=true;
        }
        if (eliminated) Version++;
    }

    // R-41 §2. A question that settles a relation or an explanation by the user. The model writes the question
    // and the options; the program adds what is being confirmed and which option counts as confirming it.
    internal AskItem ConfirmItem(LiupeiStageConfirm c)
    {
        var said=relations.TryGetValue(c.Relation,out var r)
            ? "要确认的说法："+Claim(r.Staged)
            : "要确认的解释：「"+explanations[c.Relation].Name+"」，确认它就排除其余几种";
        return new(c.Question.Trim()+"\n"+said,c.Options.Select(o=>new AskOption(o,o==c.Holds ? "选这一项，表示上面这条成立" : null)).ToArray());
    }

    // ---------- Covenant card (R-41 §1) ----------

    internal LiupeiCovenantView CardView()
    {
        var c=Draft ?? Locked ?? throw new DeskError("STALE");
        return new(CovenantVersion+(CovenantLocked ? 0 : 1),c.Goal,c.Scope ?? [],c.Acceptance ?? [],
            c.Protect ?? [],c.Budget,(c.Readings ?? []).Distinct(StringComparer.Ordinal)
                .Select(id=>View(relations[id]) with {Text=Claim(relations[id].Staged)}).ToArray(),c.Target);
    }

    // The user accepted the card: the covenant locks, two verifications are set aside, and every key
    // reading listed on the card becomes a fact confirmed by the user. Acceptance grants no write.
    internal void Accept()
    {
        var next=LiupeiReins.CovenantStep(Covenant,LiupeiCovenantEvent.Accept) ?? throw new DeskError("STALE");
        Covenant=next;
        Locked=Draft;
        Draft=null;
        CovenantVersion++;
        Cap=Locked!.Budget;
        UsedExplore=0;
        UsedVerify=0;
        foreach (var id in Locked.Readings ?? []) Confirmed(id,true);
        Version++;
    }

    internal void Return()
    {
        Covenant=LiupeiReins.CovenantStep(Covenant,LiupeiCovenantEvent.ReturnWithComments) ?? throw new DeskError("STALE");
        Version++;
    }

    // ---------- Readings, gates and the next move (R-34 §3, R-40) ----------

    internal (LiupeiNext Next,LiupeiReinsReading Reins,MethodFact? Kernel) Compute()
    {
        // R-41 §1. The kernel enters only after the covenant locks.
        var kernel=CovenantLocked && relations.Count>0 ? Kernel() : null;
        var reins=LiupeiReins.Read(State(kernel));
        // R-34 §1, D-79. A ready rule decided the matter: an ordinary answer, no card, no reins.
        if (Ordinary)
            return (new(LiupeiMove.Deliver,"现成的判据已唯一定下结果。按普通核对直接用白话作答，引用那段原文；不出约定卡，不写交付卡。"),reins,null);
        if (Covenant==LiupeiCovenant.Drafted)
            return (new(LiupeiMove.Confirm,"约定卡已交给用户，等用户接受或附意见退回。"),reins,null);
        // R-36 §6, R-40 时, R-42 §2. A file read for the case changed: reread if exploration budget remains,
        // otherwise avoid deadlocking on an unexecutable Reread and deliver honestly with the stale files noted.
        if (staleFiles.Count>0)
        {
            var files=staleFiles.Order(StringComparer.Ordinal).ToArray();
            if (!ExploreAllowed)
            {
                Blocked();
                return (new(LiupeiMove.Deliver,"这些文件在读过之后变了，但留给探查的额度用完了，无法重读；按现有事实和未核实项照实交付："+string.Join("、",files),Files:files),reins,kernel);
            }
            return (new(LiupeiMove.Reread,"这些文件在读过之后变了，先重读："+string.Join("、",files),Files:files),reins,kernel);
        }
        if (!CovenantLocked)
            return (new(LiupeiMove.Draft,Covenant==LiupeiCovenant.Returned
                ? "用户附意见退回了约定卡。按意见重交约定卡。"
                : "先看材料，交来约定卡草案：做成什么、动哪一份、怎么算成、不碰什么、最多查几次，以及关键读法。"),reins,null);
        var live=Live;
        if (live.Length>=2)
        {
            var chosen=ChooseContrast(live);
            var names=string.Join("、",live.Select(id=>"「"+explanations[id].Name+"」"));
            var how=ExploreAllowed && chosen!=null
                ? $"先按对照 {chosen.Staged.Id}「{chosen.Staged.Name}」用探针实测（{Describe(chosen.Staged.Expect)}），"
                : ExploreAllowed ? "交来能区分它们的只读对照，" : "";
            Blocked();
            return (new(LiupeiMove.Check,$"还有几种解释没分开：{names}。{how}或请用户确认哪种成立；做不到就照实交付。",
                Contrast:chosen?.Staged.Id),reins,kernel);
        }
        var open=relations.Values.OrderBy(r=>r.Order).FirstOrDefault(r=>!IsFact(r.Status) && r.Status!=LiupeiRelation.Refuted);
        if (open!=null)
        {
            var how=new List<string>();
            if (ExploreAllowed) how.Add(open.Staged.Expect is { } e ? $"按预期用探针实测（{Describe(e)}）" : "补一条程序可判的预期再用探针实测");
            how.Add("请用户确认");
            if (open.Status==LiupeiRelation.Hypothesis && ExploreAllowed) how.Add("请求冷读");
            Blocked();
            return (new(LiupeiMove.Check,$"关系 {open.Staged.Id} 还在假设区。可以"+string.Join("、",how)+"；做不到就照实交付。",
                open.Staged.Id),reins,kernel);
        }
        if (relations.Count==0)
            return (new(LiupeiMove.Check,"还没有交来任何关系。把读到的因素和关系作为假设交来，写明去哪里查、预期看到什么。"),reins,null);
        return (new(LiupeiMove.Deliver,"关系都已核过。按内核的结论照实交付："+Conclusion(kernel)),reins,kernel);
    }

    // One trigger: the reserve stopped a probe or a cold read, or closed the look cell while the move still
    // wanted to check something.
    private void Blocked()
    {
        if (!Converged || blockedCounted) return;
        blockedCounted=true;
        ReserveTriggers++;
    }

    private static string Describe(LiupeiStageExpect e)=>e.Tool switch
    {
        ProjectTools.ReadFile=>$"read_file {e.Path}，{(e.Op=="absent" ? "不含" : "含")}「{e.Value}」",
        ProjectTools.Search=>$"search_text {e.Pattern}{(e.Path==null ? "" : " 于 "+e.Path)}，"+(e.Op=="none" ? "没有命中" : $"至少 {e.Value} 处"),
        _=>$"find_files {e.Pattern}，"+(e.Op=="none" ? "没有文件" : $"至少 {e.Value} 个")
    };

    private static string Conclusion(MethodFact? kernel)=>kernel==null ? "" :
        string.Join(" ",kernel.Steps.Select(s=>s.Text).Where(t=>!string.IsNullOrWhiteSpace(t)).TakeLast(3));

    private LiupeiCaseState State(MethodFact? kernel)=>new(
        CrossSectionStale:staleFiles.Count>0,CovenantLocked:CovenantLocked,VerifiedCandidate:false,
        BudgetForOneVerification:Remaining>=1,PlanMode:PlanMode,WritableTargetLocked:false,RollbackIssued:false,
        CardPending:Covenant==LiupeiCovenant.Drafted,QuestionPending:QuestionPending,AwaitingApproval:false,
        KernelAbstained:kernel?.Route is "abstained" or "research_only" or "unwired",
        LegislationHold:kernel?.Harness?.Legislation?.SelectedClass=="hold_for_evidence",
        ExplanationsUnseparated:Live.Length>=2,UnknownOutcome:false,ReframeExhausted:false);

    // R-40. The tools of this move: a tool appears only when its cell is open, and the move uses it.
    internal IEnumerable<LiupeiTool> Tools(LiupeiNext next,LiupeiReinsReading reins)
    {
        var lookReady=(ProjectBound || HasMaterials) && ExploreAllowed;
        bool Open(LiupeiTool t)=>LiupeiReins.Offered(t,false,reins,lookReady,Remaining>=1);
        var look=next.Move is LiupeiMove.Draft or LiupeiMove.Reread or LiupeiMove.Check;
        var ask=next.Move is LiupeiMove.Draft or LiupeiMove.Check;
        if (look && ProjectBound)
            foreach (var t in new[]{LiupeiTool.FindFiles,LiupeiTool.SearchText,LiupeiTool.ReadFile})
                if (Open(t)) yield return t;
        if (look && HasMaterials && Open(LiupeiTool.ReadMaterial)) yield return LiupeiTool.ReadMaterial;
        if (next.Move!=LiupeiMove.Confirm)
        {
            yield return LiupeiTool.StageSnapshot;
            yield return LiupeiTool.UpdateTodos;
        }
        if (ask && Open(LiupeiTool.AskUser)) yield return LiupeiTool.AskUser;
    }

    // R-19 via the harness: the program builds the table from the ledger. Facts are effective,
    // refuted relations ineffective, everything else unknown.
    internal MethodFact Kernel()
    {
        var goal=new GraphNode(Goal,Locked?.Goal ?? "目标");
        var nodes=factors.Select(f=>new GraphNode(f.Key,f.Value)).ToArray();
        var links=relations.Values.OrderBy(r=>r.Order).Select(r=>new GraphLink(r.Staged.From,r.Staged.To,r.Staged.Effect,
            IsFact(r.Status) ? "effective" : r.Status==LiupeiRelation.Refuted ? "ineffective" : "unknown")).ToArray();
        // The kernel here only reads the ledger and plans no probe: every probe claims its own check (R-42 §2).
        // A budget of at least one keeps its reading of the facts when the exploring share is spent.
        var table=new HarnessTable(goal,nodes,links,Math.Max(1,Remaining),
            remedies.Select(m=>new GraphRemedy(m.Factor,m.Via,m.Action)).ToArray(),Locked?.Protect);
        return LiupeiHarness.Run("快照 v"+Version,"```liupei-harness\n"+Wire.Text(table)+"\n```");
    }

    // R-30 §2. The general contrast selector picks the first read-only contrast that can tell the
    // live explanations apart: lowest cost, then the most eliminated in the worst case.
    private ContrastEntry? ChooseContrast(string[] live)
    {
        var open=contrasts.Values.Where(c=>c.Outcome==null).OrderBy(c=>c.Order).ToArray();
        if (open.Length==0) return null;
        var names=live.ToDictionary(id=>id,id=>explanations[id].Name,StringComparer.Ordinal);
        var cells=open.Select(c=>new ContrastCellInput(c.Staged.Id,c.Staged.Name,1,true,true,false,
            live.Where(id=>c.Staged.Predictions.ContainsKey(id)).ToDictionary(id=>names[id],id=>c.Staged.Predictions[id],StringComparer.Ordinal)))
            .ToArray();
        var table=new HarnessTable(Budget:Math.Max(1,Remaining),Kernel:"contrast_selector",
            Explanations:live.Select(id=>names[id]).ToArray(),Controls:cells);
        var fact=LiupeiHarness.Run("对照 v"+Version,"```liupei-harness\n"+Wire.Text(table)+"\n```");
        return fact.Harness?.Contrast?.ChosenId is { } id ? contrasts[id] : null;
    }

    // ---------- Views ----------

    private LiupeiRelationView View(RelationEntry r)=>new(r.Staged.Id,r.Staged.From,r.Staged.To,r.Staged.Effect,r.Staged.Claim,
        IsFact(r.Status) ? "fact" : r.Status==LiupeiRelation.Refuted ? "refuted" : "hypothesis",
        r.Status switch
        {
            LiupeiRelation.FactMeasured=>"measured",
            LiupeiRelation.FactHuman=>"human",
            LiupeiRelation.FactColdRead=>"coldRead",
            _=>null
        },
        r.Status is LiupeiRelation.HypothesisColdReadUsed or LiupeiRelation.FactColdRead or LiupeiRelation.Refuted);

    internal LiupeiRelationView[] Relations=>relations.Values.OrderBy(r=>r.Order).Select(View).ToArray();
    internal LiupeiQuoteView[] Quotes=>quotes.Values.Select(q=>new LiupeiQuoteView(q.Id,q.Path,q.From,q.To,q.Stale,q.Digest,q.Origin))
        .ToArray();
    internal LiupeiExplanationView[] Explanations=>explanations.OrderBy(e=>e.Value.Order)
        .Select(e=>new LiupeiExplanationView(e.Key,e.Value.Name,!e.Value.Out)).ToArray();
    internal LiupeiBudgetView Budget=>new(Cap,Reserve,UsedExplore,UsedVerify,Converged,ReserveTriggers);
    internal string CovenantCode=>Covenant switch
    {
        LiupeiCovenant.None=>"none",
        LiupeiCovenant.Drafted=>"drafted",
        LiupeiCovenant.Returned=>"returned",
        _=>"locked"
    };

    internal static string Bits(LiupeiReinsReading r)=>string.Concat(
        new[]{r.Time,r.Position,r.Human,r.Momentum,r.Change,r.Verify}.Select(b=>b ? '1' : '0'));

    internal LiupeiCaseRecord Snapshot(string kind,LiupeiNext? next=null,LiupeiReinsReading? reins=null,MethodFact? kernel=null,
        string[]? rejected=null,LiupeiCardView? delivery=null)=>new(kind,Version,CovenantCode,next,
        reins is { } r ? Bits(r) : null,CovenantLocked ? Budget : null,Relations,
        explanations.Count==0 ? null : Explanations,kind=="covenant" ? CardView() : null,delivery,
        Rejected:rejected is {Length:>0} ? rejected : null,Kernel:kernel?.Route,Quotes:quotes.Count==0 ? null : Quotes);

    private static string Place(LiupeiRelationView r)=>r.Status switch
    {
        "fact"=>"事实（"+Route(r.Route)+"）",
        "refuted"=>"被否",
        _=>r.ColdReadUsed ? "假设，已冷读过" : "假设"
    };

    internal static string Route(string? route)=>route switch
    {
        "measured"=>"实测",
        "human"=>"人定",
        "coldRead"=>"冷读",
        _=>"未定"
    };

    // What the drafting round is told about the case at the start of every round.
    internal string Summary(LiupeiNext next)
    {
        var text=new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,$"局：快照 v{Version}，名契 {CovenantCode switch {"none"=>"未立","drafted"=>"待用户确认","returned"=>"被退回",_=>"已锁定"}}");
        if (CovenantLocked)
            text.Append(CultureInfo.InvariantCulture,$"，查证上限 {Cap}，留出 {Reserve} 次验收，已用探查 {UsedExplore} 次{(Converged ? "，已收束" : "")}");
        text.Append("。\n");
        foreach (var f in factors) text.Append("因素 ").Append(f.Key).Append("：").Append(f.Value).Append('\n');
        foreach (var r in Relations) text.Append(CultureInfo.InvariantCulture,$"关系 {r.Id}（{r.From}→{r.To}，{r.Effect}）：{Place(r)}\n");
        foreach (var e in Explanations) text.Append(CultureInfo.InvariantCulture,$"解释 {e.Id}「{e.Name}」：{(e.Live ? "未排除" : "已排除")}\n");
        foreach (var c in contrasts.Values.OrderBy(c=>c.Order))
            text.Append(CultureInfo.InvariantCulture,$"对照 {c.Staged.Id}「{c.Staged.Name}」：{(c.Outcome==null ? "未测" : c.Outcome=="hit" ? "命中" : "未命中")}\n");
        foreach (var q in quotes.Values) text.Append(CultureInfo.InvariantCulture,$"摘录 {q.Id}：{q.Path} 第 {q.From} 行{(q.Stale ? "（已变，作废）" : "")}\n");
        text.Append("下一着：").Append(next.Text);
        return text.ToString();
    }

    // The tool result returned to the drafting round after every staging.
    internal string Reply(StageResult result,LiupeiNext next)
    {
        var lines=new StringBuilder();
        foreach (var why in result.Rejected) lines.Append("不受理：").Append(why).Append('\n');
        lines.Append(Summary(next));
        return lines.ToString();
    }

    // ---------- The delivery card (R-38 §3, R-43) ----------

    // The model writes the result and the next step. Basis, what is still uncertain and the badge
    // come from the ledger only.
    internal LiupeiCardView Card(string result,string next,bool userStopped)
    {
        var badge=LiupeiReins.Badge(false,userStopped,false,false);
        var basis=new List<LiupeiBasisItem>();
        foreach (var q in quotes.Values.Where(q=>!q.Stale).OrderBy(q=>q.Path,StringComparer.Ordinal).ThenBy(q=>q.From))
            if (!basis.Any(b=>b.Kind=="quote" && b.Path==q.Path && b.From==q.From && b.To==q.To))
                basis.Add(new("quote",Location(q),q.Path,q.From,q.To,Digest:q.Digest));
        foreach (var r in relations.Values.OrderBy(r=>r.Order).Where(r=>IsFact(r.Status)))
            basis.Add(new("fact",Claim(r.Staged),Route:Route(View(r).Route),
                Check:r.Status==LiupeiRelation.FactMeasured && r.Staged.Expect is { } e ? Normalize(Plain(e)) : null));
        foreach (var c in contrasts.Values.Where(c=>c.Outcome!=null).OrderBy(c=>c.Order))
            basis.Add(new("contrast",$"对照「{c.Staged.Name}」实测{(c.Outcome=="hit" ? "命中" : "未命中")}"+
                (c.Eliminated.Length==0 ? "" : "，排除了"+string.Join("、",c.Eliminated.Select(id=>"「"+explanations[id].Name+"」"))),
                Route:"实测"));
        var uncertain=new List<string>();
        foreach (var r in relations.Values.OrderBy(r=>r.Order))
        {
            var why=r.Status switch
            {
                _ when r.Withdrawn && !IsFact(r.Status)=>"依据的文件读过之后变了，已撤回",
                LiupeiRelation.Hypothesis=>"还没核实",
                LiupeiRelation.HypothesisColdReadUsed=>"冷读答看不出",
                LiupeiRelation.Refuted=>"冷读答不成立",
                _=>null
            };
            if (why!=null) uncertain.Add(Claim(r.Staged)+"（"+why+"）");
        }
        if (Live is {Length:>=2} live)
            uncertain.Add("还有几种解释没分开："+string.Join("、",live.Select(id=>"「"+explanations[id].Name+"」")));
        foreach (var path in staleFiles.Order(StringComparer.Ordinal))
            uncertain.Add(path+" 在读过之后变了，基于它的摘录不再作依据");
        var origins=quotes.Values.Where(q=>!q.Stale).Select(q=>(string?)(q.Origin ?? q.Id)).ToArray();
        // R-43. The model's two parts are one paragraph each, so they cannot pose as the program's sections.
        return new(BadgeCode(badge),Normalize(result),Normalize(next),basis.ToArray(),uncertain.ToArray(),
            LiupeiReins.IndependentSources(origins));
    }

    // What a measured fact was measured with, in plain words.
    private static string Plain(LiupeiStageExpect e)=>e.Tool switch
    {
        ProjectTools.ReadFile=>$"读 {e.Path}，{(e.Op=="absent" ? "没有" : "有")}「{e.Value}」",
        ProjectTools.Search=>$"在 {(e.Path ?? "项目")} 里搜「{e.Pattern}」，"+(e.Op=="none" ? "没有搜到" : $"至少 {e.Value} 处"),
        _=>$"找 {e.Pattern}，"+(e.Op=="none" ? "没有这样的文件" : $"至少 {e.Value} 个")
    };

    internal static string BadgeCode(LiupeiBadge badge)=>badge switch
    {
        LiupeiBadge.Published=>"published",
        LiupeiBadge.Stopped=>"stopped",
        LiupeiBadge.CopyChecked=>"copyChecked",
        LiupeiBadge.Draft=>"draft",
        _=>"pending"
    };

    internal static string BadgeLabel(string code)=>code switch
    {
        "published"=>"已发布",
        "stopped"=>"按要求停手",
        "copyChecked"=>"副本已核对",
        "draft"=>"草稿",
        _=>"仍待核实"
    };

    // The card as plain text, so every view of the conversation can read it.
    internal static string Render(LiupeiCardView card)
    {
        var text=new StringBuilder();
        text.Append("**结果**\n").Append(card.Result.Trim()).Append("\n\n**依据**\n");
        if (card.Basis.Length==0) text.Append("（账上没有可作依据的原文或事实）\n");
        foreach (var b in card.Basis)
            text.Append("- ").Append(b.Text).Append(b.Kind!="fact" ? "" : b.Check!=null ? "（"+b.Route+"："+b.Check+"）" : "（"+b.Route+"）")
                .Append('\n');
        text.Append("\n**还不确定**\n");
        if (card.Uncertain.Length==0) text.Append("（没有）\n");
        foreach (var u in card.Uncertain) text.Append("- ").Append(u).Append('\n');
        text.Append("\n**下一步**\n").Append(string.IsNullOrWhiteSpace(card.Next) ? "（没有）" : card.Next.Trim())
            .Append("\n\n状态：").Append(BadgeLabel(card.Badge));
        return text.ToString();
    }
}
