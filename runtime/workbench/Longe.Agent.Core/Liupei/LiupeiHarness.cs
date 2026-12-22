using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// T-71, R-30. Independent per-rule switches for single-rule ablation (B - r) and Group D order control.
internal sealed record LiupeiToggles(
    bool KeepPath=true,
    bool LegislationClosedSet=true,
    bool DualTieBreak=true,
    bool MandatoryCoverage=true,
    bool ActiveProbe=true,
    bool GovernedReframe=true,
    bool RollbackRehearsal=true)
{
    internal static readonly LiupeiToggles AllOn=new();
}

internal sealed record LiupeiOptions(LiupeiToggles? Toggles=null,string? GroupDSeed=null);

// Structured input blocks accepted by 六辔 Agent (liupei-harness or liupei-graph).
internal sealed record GraphHypothesis(string From,string To,string Claim,string Expected);
internal sealed record LegislationInput(
    bool EnvDeviated=false,bool EnvRecoverable=false,
    bool AbnormalOverride=false,bool OverrideRemovable=false,
    bool SingleTunable=false,bool TunableWithinBounds=false,
    bool DualProtectedConflict=false,bool HasMediatorTemplate=false,
    bool EquivalentPath=false,bool EquivalentProven=false,
    bool CriticalUnknown=false,string? Detail=null);
internal sealed record ContrastCellInput(
    string Id,string Name,int Cost,bool Reversible,bool SingleChange,bool DualFactor,
    Dictionary<string,string> Predictions);
internal sealed record ProbeOptionInput(
    string Id,string Name,bool TargetCopy,bool Reversible,bool Bounded,int Cost,bool DualFactor,
    Dictionary<string,string> Predictions);
internal sealed record ReframeInput(
    int PriorReframes,bool CurrentExhausted,bool UnknownOutcome,string[]? Alternates=null);
internal sealed record RollbackInput(
    bool Required=false,bool TargetMatched=false,bool ProtectedChecked=false,
    bool StopReachable=false,bool IsolationRecorded=false,bool ReserveAvailable=false,
    string? TargetVersion=null);
internal sealed record NameContractInput(
    string Goal,string[] AllowedScope,string[]? Forbidden=null,string[]? HoldoutChecks=null,int MaxActions=1);
internal sealed record DeedRecordInput(
    string[]? ObservedActions=null,string[]? TouchedScope=null,bool VersionMatched=true,
    bool AssertionsPassed=true,string ReceiptStatus="confirmed",bool ChecksRun=true,
    bool IndependentReviewDone=true);

internal sealed record HarnessTable(
    GraphNode? Goal=null,
    GraphNode[]? Factors=null,
    GraphLink[]? Links=null,
    int Budget=0,
    GraphRemedy[]? Remedies=null,
    string[]? Protect=null,
    string? Kernel=null,
    string? QuestionType=null,
    GraphHypothesis[]? Hypotheses=null,
    LegislationInput? Legislation=null,
    string[]? Explanations=null,
    ContrastCellInput[]? Controls=null,
    ProbeOptionInput[]? Probes=null,
    ReframeInput? Reframing=null,
    RollbackInput? Rollback=null,
    NameContractInput? Contract=null,
    DeedRecordInput? Deed=null);

// Journal-safe structured outputs of the 六辔 Core Orchestration Harness (never includes raw evidence text).
internal sealed record EightStepFact(
    int Index,string Name,string Status,string TriState,bool Changed,string[] Terms,string Text,string[] Refs,string? Reason=null);
internal sealed record HypothesisCheckFact(string From,string To,string Claim,string Expected,string Status);
internal sealed record LegislationFact(
    bool Enabled,string SelectedClass,string SelectedLabel,string[] ExcludedClasses,string Action,string Withdraw,bool Changed);
internal sealed record RejectedCellFact(string Id,string Name,string Reason);
internal sealed record ContrastFact(
    string[] OriginalOrder,string[] FinalOrder,RejectedCellFact[] Rejected,string Reason,
    string? ChosenId=null,string? ChosenName=null,int Cost=0,int WorstCaseEliminated=0,bool TieBrokenByDual=false,
    bool GroupDApplied=false,bool OrderChanged=false);
internal sealed record ProbeFact(
    bool Enabled,RejectedCellFact[] Rejected,string Reason,
    string? ChosenId=null,string? ChosenName=null,int Cost=0,int WorstCaseEliminated=0);
internal sealed record ReframeFact(
    bool Enabled=false,string BeforeState="",string AfterState="",string? Alternate=null,
    bool PreservedPriorFailure=true,string Reason="");
internal sealed record RollbackFact(
    bool Enabled,string State,string[] MissingChecks,string Reason);
internal sealed record CoverageItemFact(string Obligation,string Status,string Detail);
internal sealed record VerificationFact(
    string Verdict,string NameSummary,string DeedSummary,string[] Violations,string Reason);
internal sealed record HarnessFact(
    string QuestionType,
    string RoutedKernel,
    string DraftGate,
    EightStepFact[] EightSteps,
    HypothesisCheckFact[] HypothesisChecks,
    RollbackFact Rollback,
    CoverageItemFact[] Coverage,
    VerificationFact Verification,
    LiupeiToggles Toggles,
    bool GroupDApplied=false,
    LegislationFact? Legislation=null,
    ContrastFact? Contrast=null,
    ProbeFact? Probe=null,
    ReframeFact? Reframe=null,
    string? GroupDSeedDigest=null);

// R-28..R-32, D-38. 六辔 Core Orchestration Harness (pure, deterministic, model-free, offline replayable).
internal static class LiupeiHarness
{
    internal const string Id="liupei_harness", Version="1", Label="六辔编排底座";
    internal static readonly MethodStamp Stamp=new(Id,Version);

    private static readonly Regex Block=new(@"(?ms)^```liupei-(?:harness|graph)[ \t]*\r?\n(.*?)^```[ \t]*\r?$",
        RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
    internal static bool HasBlock(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try { return Block.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }
    private static readonly Regex Key=new(@"^[A-Za-z0-9_-]{1,32}$",RegexOptions.CultureInvariant);
    private static readonly string[] Effects=["helps","hinders","unknown"];
    private static readonly string[] States=["effective","ineffective","unknown"];
    private static readonly string[] ReceiptStatuses=["confirmed","missing","unknown"];
    private static readonly string[] QuestionTypes=["dependency","diagnosis","clarify","tradeoff","plan","verify","deliver","review","contrast"];

    // R-28. Traditional arts kept strictly research-only (program refuses by default).
    private static readonly HashSet<string> ResearchOnlyKernels=new(StringComparer.Ordinal)
    {
        "taiyi","sizhu","ziwei","liuren_classic","jinkoujue","qimen_q1","meihua_mh1"
    };
    // R-28. Candidate kernels from #75 §2.3 / §6.5 not yet wired into runtime.
    private static readonly HashSet<string> UnwiredKernels=new(StringComparer.Ordinal)
    {
        "meihua_evolve","liuren_trace","qimen_matrix","xingfa_flow","zeri_gate"
    };

    private static readonly Dictionary<RemedyClass,(string Code,string Label,string Action,string Withdraw)> LegislationCatalog=new()
    {
        [RemedyClass.TiaoHou]=("tiao_hou","调候",
            "外部环境偏离约定且允许恢复，先恢复环境再重测。",
            "原环境本在支持范围内，或恢复后未改善，撤回。"),
        [RemedyClass.BingYao]=("bing_yao","病药",
            "存在独立可撤的异常覆盖，先撤去该覆盖并复测原机制。",
            "异常覆盖未生效或撤去后仍失败，撤回。"),
        [RemedyClass.FuYi]=("fu_yi","扶抑",
            "存在合法可调单量且方向已证，在允许范围内补足缺口。",
            "所需调整越界、实测反向或伤及保护项，撤回。"),
        [RemedyClass.TongGuan]=("tong_guan","通关",
            "两端均须保留且争用同一资源，按允许模板引入中介或重新分配。",
            "引入中介后仍互挡或改变硬条件，撤回。"),
        [RemedyClass.CongShi]=("cong_shi","从势",
            "主导约束不可改且原约允许等效路径，改走已证等效路径。",
            "替代路径缺等价证明或丢失必需行为，撤回。"),
        [RemedyClass.HoldForEvidence]=("hold_for_evidence","待补证",
            "关键条件未知足以改变选类，先补证再选处理办法，不跳选后位方案。",
            "补证前不进入变更。"),
        [RemedyClass.Outside]=("outside","闭集外",
            "已测条件落在五类立法闭集之外，按规弃权。",
            "无对应立法类，不生成改法。")
    };

    internal static LiupeiOptions NormalizeOptions(LiupeiOptions? options)
    {
        var toggles=options?.Toggles ?? LiupeiToggles.AllOn;
        var seed=options?.GroupDSeed;
        if (seed!=null)
        {
            if (seed.Length>64 || seed.Any(char.IsControl)) throw new DeskError("BAD_INPUT");
            seed=string.IsNullOrWhiteSpace(seed) ? null : seed.Trim();
        }
        return new(toggles,seed);
    }

    internal static MethodFact Run(
        string material,string text,LiupeiOptions? options=null,
        bool writeRequested=false,bool editorEnabled=false,bool targetAuthorized=false)
    {
        var opts=NormalizeOptions(options);
        var toggles=opts.Toggles!;
        var seedDigest=opts.GroupDSeed==null ? null : KernelWire.Hash(KernelWire.Utf8.GetBytes(opts.GroupDSeed))[..12];

        // Step 1: Parse single fenced block strictly.
        string rawBlock;
        try
        {
            var blocks=Block.Matches(text);
            if (blocks.Count==0)
                return Stop(material,"abstained","MISSING_SIGNAL","所选材料里没有六辔编排表或依赖表。",toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized);
            if (blocks.Count>1)
                return Stop(material,"abstained","FORMAT","材料里有多份编排表或依赖表，请只留一份。",toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized);
            rawBlock=blocks[0].Groups[1].Value;
        }
        catch (RegexMatchTimeoutException)
        {
            return Stop(material,"abstained","FORMAT","编排表格式不对，请对照字段说明修改。",toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized);
        }

        HarnessTable table;
        try { table=Parse(rawBlock); }
        catch (DeskError)
        {
            return Stop(material,"abstained","FORMAT","编排表格式不对，请对照字段说明修改。",toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized);
        }

        var goalName=table.Goal?.Name ?? table.Contract?.Goal;
        var questionType=table.QuestionType ?? (table.Links is {Length:>0} ? "dependency" :
            table.Controls is {Length:>0} ? "contrast" : "dependency");

        // R-28: Kernel routing (refuse research-only and unwired kernels; never fall back to prompt-only).
        var kernelStatus=ClassifyKernel(table);
        var hasStructured=table.Links is {Length:>0} || table.Controls is {Length:>0} ||
            table.Probes is {Length:>0} || table.Legislation!=null || table.Reframing!=null || table.Contract!=null;
        var routed=LiupeiDecisions.RouteKernel(kernelStatus,hasStructured);
        if (routed==RouteOutcome.ResearchOnly)
            return Stop(material,"research_only","RESEARCH_ONLY",
                $"所指定的「{table.Kernel}」属于仅研究传统术式，程序默认拒绝运行，不交由提示词驱动。",
                toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized,goalName,questionType,table.Kernel ?? "research");
        if (routed==RouteOutcome.UnwiredKernel)
            return Stop(material,"unwired","UNWIRED_KERNEL",
                $"所指定的候选内核「{table.Kernel}」尚未接入运行态，按规停手，不退回纯提示词驱动。",
                toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized,goalName,questionType,table.Kernel ?? "unwired");
        if (routed==RouteOutcome.MissingSignal)
            return Stop(material,"abstained","MISSING_SIGNAL","材料里缺少可执行的依赖、对照或规则事实。",
                toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized,goalName,questionType,"none");
        if (table.Budget==0)
            return Stop(material,"abstained","BUDGET","查证预算为 0，没有可用的查证次数。",
                toggles,seedDigest,writeRequested,editorEnabled,targetAuthorized,goalName,questionType,table.Kernel ?? DependencyKernel.Id);

        // R-29: Fact vs. Hypothesis isolation. Hypotheses NEVER enter proven facts.
        var hypChecks=new List<HypothesisCheckFact>();
        foreach (var h in table.Hypotheses ?? [])
        {
            var acc=LiupeiDecisions.AcceptEvidence(EvidenceZone.Hypothesis,!string.IsNullOrWhiteSpace(h.Expected));
            hypChecks.Add(new(h.From,h.To,h.Claim,h.Expected,acc==EvidenceAcceptance.CheckRequired ? "check_required" : "rejected"));
        }

        // Run dependency core when graph fields are present.
        MethodFact? graphFact=null;
        var hasGraph=table.Goal!=null && table.Factors!=null && table.Links is {Length:>0};
        if (hasGraph)
        {
            var graphInput=new DependencyTable(table.Goal!,table.Factors!,table.Links!,table.Budget,
                toggles.KeepPath ? table.Remedies : [],table.Protect);
            var wrapped="```liupei-graph\n"+KernelWire.Text(graphInput)+"\n```";
            graphFact=DependencyKernel.Run(material,wrapped);
            // If KeepPath was toggled OFF (ablation) and DependencyKernel reported NO_REMEDY solely because
            // we withheld remedies, distinguish ablation clearly in steps.
            if (!toggles.KeepPath && (table.Remedies?.Length ?? 0)>0 && graphFact.Code=="NO_REMEDY")
            {
                var updatedSteps=graphFact.Steps.Append(new MethodStep("R-30.ablation",[],false,
                    "已关闭中介保留开关（消融对照），不生成保留通路案。",[])).ToArray();
                graphFact=graphFact with { Route="ordinary", Code="ABLATION_KEEP_PATH_OFF", Steps=updatedSteps };
            }
        }

        // R-30: Five-class ordered legislation closed set.
        LegislationFact? legislation=EvaluateLegislation(table.Legislation,toggles.LegislationClosedSet);

        // R-30 / §6.3: Universal contrast selector + dual-path tie-break + Group D.
        ContrastFact? contrast=EvaluateContrast(material,table.Explanations,table.Controls,toggles.DualTieBreak,opts.GroupDSeed);

        // R-31 / §2.2: Active probing on authorized copy when regular controls cannot separate explanations.
        ProbeFact? probe=EvaluateProbe(table.Explanations,table.Probes,contrast,toggles.ActiveProbe);

        // R-31 / §2.2: Governed reframing (at most once; never on unknown outcome).
        ReframeFact? reframe=EvaluateReframe(table.Reframing,table.Budget,toggles.GovernedReframe);

        // R-31 / §2.2: Prior rollback rehearsal.
        var rollback=EvaluateRollback(table.Rollback,writeRequested,toggles.RollbackRehearsal);

        // R-29 / §2.4: Mandatory coverage obligations (元忌两面 & 成破救三项).
        var coverage=EvaluateCoverage(table,graphFact,rollback,toggles.MandatoryCoverage);

        // R-32 / §3: Name / Deed / Result verification.
        var verification=EvaluateVerification(table,goalName,rollback);

        // Determine overall route & code.
        var hasActionable=(graphFact?.Route=="entered") ||
            (legislation is {Enabled:true,Changed:true}) ||
            (contrast?.ChosenId!=null) ||
            (probe is {Enabled:true,ChosenId:not null}) ||
            (reframe is {Enabled:true,AfterState:"reframed"});

        string route;
        string? code=null;
        if (verification.Verdict=="rejected")
        {
            route="abstained";
            code=verification.Violations.Any(v=>v.Contains("越界") || v.Contains("禁止") || v.Contains("动作上限")) ? "SCOPE_VIOLATED" :
                rollback.State=="unverified" ? "ROLLBACK_UNVERIFIED" : "VERIFICATION_REJECTED";
        }
        else if (reframe?.AfterState=="blockedUnknown")
        {
            route="abstained";
            code="RESULT_UNKNOWN";
        }
        else if (legislation is {Enabled:true,SelectedClass:"hold_for_evidence"})
        {
            route="abstained";
            code="UNKNOWN";
        }
        else if (legislation is {Enabled:true,SelectedClass:"outside"} && !hasActionable)
        {
            route="abstained";
            code="OUTSIDE_CLOSED_SET";
        }
        else if (hasActionable)
        {
            route="entered";
        }
        else if (graphFact!=null)
        {
            route=graphFact.Route;
            code=graphFact.Code;
        }
        else if (reframe?.AfterState=="exhausted")
        {
            route="abstained";
            code="REFRAME_EXHAUSTED";
        }
        else
        {
            route="abstained";
            code="NO_ACTION";
        }

        var scopeViolated=verification.Violations.Any(v=>v.Contains("越界") || v.Contains("禁止") || v.Contains("动作上限"));
        var kernelAbstained=route is "research_only" or "unwired" ||
            (route=="abstained" && code!="ROLLBACK_UNVERIFIED");
        var draftGate=LiupeiDecisions.DraftGate(
            writeRequested,editorEnabled,targetAuthorized,
            rollback.State=="verified",scopeViolated,kernelAbstained);
        if (draftGate==DraftGateDecision.DeniedRollbackUnverified && code==null)
            code="ROLLBACK_UNVERIFIED";

        // Build R-29 Common Eight Steps contract.
        var eightSteps=BuildEightSteps(
            table,goalName ?? "未指定目标",questionType,graphFact,hypChecks,legislation,contrast,probe,reframe,rollback,coverage,verification,route=="entered");

        // Build user-facing plain-Chinese MethodSteps (R-20: terms only when Changed && entered).
        var steps=new List<MethodStep>();
        if (graphFact!=null) steps.AddRange(graphFact.Steps);
        if (hypChecks.Count>0)
            steps.Add(new("R-29",["起局"],false,
                $"假设区记录 {hypChecks.Count} 条未证主张，仅作为待核查项，未写入已证事实。",[]));
        if (legislation!=null)
            steps.Add(new("R-30",legislation.Changed ? ["立法",legislation.SelectedLabel] : [],
                route=="entered" && legislation.Changed,
                legislation.Enabled
                    ? $"立法闭集选定「{legislation.SelectedLabel}」：{legislation.Action}"+(legislation.ExcludedClasses.Length>0 ? $"（已排除：{string.Join("、",legislation.ExcludedClasses)}）" : "")
                    : legislation.Action,[]));
        if (contrast!=null)
            steps.Add(new("R-30",contrast.ChosenId!=null ? ["发用"] : [],
                route=="entered" && contrast.ChosenId!=null,
                contrast.ChosenId!=null
                    ? $"通用对照选择先试「{contrast.ChosenName}」（成本 {contrast.Cost}，最差排除 {contrast.WorstCaseEliminated} 个解释）。{contrast.Reason}"
                    : contrast.Reason,[]));
        if (probe!=null)
            steps.Add(new("R-31",probe.ChosenId!=null ? ["反以观往"] : [],
                route=="entered" && probe.ChosenId!=null,
                probe.ChosenId!=null
                    ? $"主动探测在获准副本上先试「{probe.ChosenName}」（成本 {probe.Cost}，最差排除 {probe.WorstCaseEliminated} 个解释）。{probe.Reason}"
                    : probe.Reason,[]));
        if (reframe!=null)
            steps.Add(new("R-31",reframe.AfterState=="reframed" ? ["易穷则变"] : [],
                route=="entered" && reframe.AfterState=="reframed",reframe.Reason,[]));
        if (rollback.State!="notRequired")
            steps.Add(new("R-31",rollback.State=="verified" ? ["先为不可胜"] : [],
                route=="entered" && rollback.State=="verified",rollback.Reason,[]));
        steps.Add(new("R-32",verification.Verdict=="passed" ? ["循名验实"] : [],
            route=="entered" && verification.Verdict=="passed",
            $"循名验实：{VerdictLabel(verification.Verdict)}。{verification.Reason}",[]));

        // Enforce R-20: if not entered, no step shows a lit term.
        var shownSteps=route=="entered" ? steps.ToArray() : steps.Select(s=>s with { Changed=false }).ToArray();

        // Collect rechecks & handed items within budget.
        var allChecks=new List<string>();
        if (graphFact!=null)
        {
            allChecks.AddRange(graphFact.Checks);
            allChecks.AddRange(graphFact.Handed);
        }
        foreach (var h in hypChecks.Where(x=>x.Status=="check_required"))
            allChecks.Add($"核证假设「{h.Claim}」（预期：{h.Expected}）。");
        foreach (var cov in coverage.Where(c=>c.Status=="missing"))
            allChecks.Add($"补查强制覆盖项「{cov.Obligation}」：{cov.Detail}");
        var dedupChecks=allChecks.Distinct(StringComparer.Ordinal).ToArray();
        var checks=dedupChecks.Take(table.Budget).ToArray();
        var handed=dedupChecks.Skip(table.Budget).ToArray();

        var routedName=table.Kernel ?? (hasGraph ? DependencyKernel.Id : "contrast_selector");
        var harness=new HarnessFact(
            questionType,routedName,Camel(draftGate),eightSteps,hypChecks.ToArray(),
            rollback,coverage,verification,toggles,contrast?.GroupDApplied ?? false,
            legislation,contrast,probe,reframe,seedDigest);

        return new MethodFact(
            routedName,Version,route,material,shownSteps,
            graphFact?.Candidates ?? [],checks,handed,
            DependencyKernel.Translation,code,goalName,harness);
    }

    private static KernelStatus ClassifyKernel(HarnessTable table)
    {
        if (string.IsNullOrEmpty(table.Kernel))
            return table.Links is {Length:>0} ? KernelStatus.Active : KernelStatus.ContrastOnly;
        if (ResearchOnlyKernels.Contains(table.Kernel)) return KernelStatus.ResearchOnly;
        if (UnwiredKernels.Contains(table.Kernel)) return KernelStatus.Unwired;
        if (table.Kernel==DependencyKernel.Id) return KernelStatus.Active;
        if (table.Kernel=="contrast_selector") return KernelStatus.ContrastOnly;
        throw new DeskError("BAD_INPUT");
    }

    private static LegislationFact? EvaluateLegislation(LegislationInput? input,bool enabled)
    {
        if (input==null) return null;
        if (!enabled)
            return new(false,"disabled","已关闭（消融）",[],"已关闭立法闭集开关（消融对照），不按五类优先序限制处理类。","无。",false);

        var env=input.EnvDeviated && input.EnvRecoverable;
        var ovr=input.AbnormalOverride && input.OverrideRemovable;
        var tun=input.SingleTunable && input.TunableWithinBounds;
        var dual=input.DualProtectedConflict && input.HasMediatorTemplate;
        var eqp=input.EquivalentPath && input.EquivalentProven;
        var picked=LiupeiDecisions.EvaluateLegislation(input.CriticalUnknown,env,ovr,tun,dual,eqp);

        var excluded=new List<string>();
        if (picked!=RemedyClass.HoldForEvidence)
        {
            (RemedyClass Cls,bool Ok,string Why)[] order=[
                (RemedyClass.TiaoHou,env,"调候（无已证可恢复环境偏离）"),
                (RemedyClass.BingYao,ovr,"病药（无独立可撤异常覆盖）"),
                (RemedyClass.FuYi,tun,"扶抑（无合法界内可调单量）"),
                (RemedyClass.TongGuan,dual,"通关（无双端争用与允许中介）"),
                (RemedyClass.CongShi,eqp,"从势（无已证等效替代路径）"),
            ];
            foreach (var (cls,ok,why) in order)
            {
                if (cls==picked) break;
                if (!ok) excluded.Add(why);
            }
        }
        var meta=LegislationCatalog[picked];
        var changed=picked is RemedyClass.TiaoHou or RemedyClass.BingYao or RemedyClass.FuYi or RemedyClass.TongGuan or RemedyClass.CongShi;
        return new(true,meta.Code,meta.Label,excluded.ToArray(),meta.Action,meta.Withdraw,changed);
    }

    // §6.3 + R-30. Universal contrast selector with dual-path tie-break and Group D sealed-seed permutation.
    private static ContrastFact? EvaluateContrast(
        string material,string[]? explanations,ContrastCellInput[]? controls,bool dualTieBreak,string? groupDSeed)
    {
        if (controls is not {Length:>0}) return null;
        var exps=explanations ?? [];
        var rejected=new List<RejectedCellFact>();
        var valid=new List<(ContrastCellInput Cell,int OrigIndex,int WorstCase)>();
        for (int i=0;i<controls.Length;i++)
        {
            var c=controls[i];
            if (!c.SingleChange) { rejected.Add(new(c.Id,c.Name,"同时改变多项，不能作单因素对照")); continue; }
            if (!c.Reversible) { rejected.Add(new(c.Id,c.Name,"不可恢复，不纳入对照")); continue; }
            var worst=WorstCaseEliminated(exps,c.Predictions);
            if (worst<=0) { rejected.Add(new(c.Id,c.Name,"不能区分现有竞争解释")); continue; }
            valid.Add((c,i,worst));
        }
        if (valid.Count==0)
            return new([],[],rejected.ToArray(),"没有单改一项、可恢复且能区分竞争解释的候选对照格。");

        var byPower=valid.OrderBy(v=>v.Cell.Cost).ThenByDescending(v=>v.WorstCase).ThenBy(v=>v.OrigIndex).ToList();
        var bestCost=byPower[0].Cell.Cost;
        var bestWorst=byPower[0].WorstCase;
        var topTie=byPower.Where(v=>v.Cell.Cost==bestCost && v.WorstCase==bestWorst).ToList();
        var rest=byPower.Where(v=>!(v.Cell.Cost==bestCost && v.WorstCase==bestWorst)).ToList();
        var origTopOrder=topTie.Select(v=>v.Cell.Id).ToArray();

        bool hasDual=topTie.Any(v=>v.Cell.DualFactor);
        bool hasNonDual=topTie.Any(v=>!v.Cell.DualFactor);
        bool exchangeableDualTie=topTie.Count>=2 && hasDual && hasNonDual;
        bool groupDActive=groupDSeed!=null;
        bool tieBrokenByDual=false;
        bool groupDApplied=false;
        List<(ContrastCellInput Cell,int OrigIndex,int WorstCase)> orderedTop;
        string reason;

        if (exchangeableDualTie)
        {
            var a=topTie[0];
            var b=topTie.First(x=>x.Cell.DualFactor!=a.Cell.DualFactor);
            var swapBit=groupDActive && DeterministicBit(groupDSeed!,material,string.Join(",",origTopOrder));
            var pick=LiupeiDecisions.ContrastTieBreak(true,dualTieBreak,a.Cell.DualFactor,b.Cell.DualFactor,groupDActive,swapBit);
            if (!dualTieBreak)
            {
                orderedTop=topTie;
                reason="已关闭双路平局排序（消融对照），同价同分按封存原序。";
            }
            else if (groupDActive)
            {
                groupDApplied=true;
                orderedTop=topTie.OrderBy(v=>DeterministicRank(groupDSeed!,material,v.Cell.Id)).ThenBy(v=>v.OrigIndex).ToList();
                // Align top pair choice with the formal tie-break decision when tie has 2 elements.
                if (topTie.Count==2)
                    orderedTop=pick==ContrastPick.PickB ? [topTie[1],topTie[0]] : [topTie[0],topTie[1]];
                var changed=!orderedTop.Select(x=>x.Cell.Id).SequenceEqual(origTopOrder);
                reason=changed
                    ? "D 组顺序对照在同价同分平局层按封存种子重排，已改变先查次序。"
                    : "D 组顺序对照在同价同分平局层按封存种子重排，本次恰好与原序一致（未重抽）。";
            }
            else
            {
                tieBrokenByDual=true;
                orderedTop=topTie.OrderByDescending(v=>v.Cell.DualFactor).ThenBy(v=>v.OrigIndex).ToList();
                reason="成本与最差情形排除数打平，按双路平局排序优先查两面因素。";
            }
        }
        else
        {
            orderedTop=topTie;
            reason=topTie.Count>1
                ? "同价同分层无双路与非双路之分，保留封存原序。"
                : "由成本与最差情形排除数唯一确定首查格。";
        }

        var finalList=orderedTop.Concat(rest).ToList();
        var chosen=finalList[0];
        var finalOrder=finalList.Select(v=>v.Cell.Id).ToArray();
        var origFullOrder=byPower.Select(v=>v.Cell.Id).ToArray();
        return new(origFullOrder,finalOrder,rejected.ToArray(),reason,
            chosen.Cell.Id,chosen.Cell.Name,chosen.Cell.Cost,chosen.WorstCase,
            tieBrokenByDual,groupDApplied,!finalOrder.SequenceEqual(origFullOrder));
    }

    private static int WorstCaseEliminated(string[] explanations,Dictionary<string,string> predictions)
    {
        if (explanations.Length<2) return 0;
        var definite=new List<(string Exp,string Value)>();
        foreach (var exp in explanations)
        {
            if (predictions.TryGetValue(exp,out var val) && !string.IsNullOrWhiteSpace(val) &&
                !string.Equals(val,"unknown",StringComparison.OrdinalIgnoreCase))
                definite.Add((exp,val));
        }
        var outcomes=definite.Select(x=>x.Value).Distinct(StringComparer.Ordinal).ToArray();
        if (outcomes.Length<2) return 0;
        int minElim=int.MaxValue;
        foreach (var outcome in outcomes)
        {
            // Unknown explanations are NOT counted as eliminated (issue #75 §6.3).
            var elim=definite.Count(x=>x.Value!=outcome);
            if (elim<minElim) minElim=elim;
        }
        return minElim==int.MaxValue ? 0 : minElim;
    }

    private static ProbeFact? EvaluateProbe(
        string[]? explanations,ProbeOptionInput[]? probes,ContrastFact? contrast,bool enabled)
    {
        if (probes is not {Length:>0}) return null;
        if (!enabled)
            return new(false,[],"已关闭主动探测开关（消融对照），不构造副本探测。");
        if (contrast?.ChosenId!=null)
            return new(true,[],"常规对照已可区分竞争解释，直接按常规对照执行，无需主动探测。");
        var exps=explanations ?? [];
        var rejected=new List<RejectedCellFact>();
        var valid=new List<(ProbeOptionInput Probe,int Index,int Worst)>();
        for (int i=0;i<probes.Length;i++)
        {
            var p=probes[i];
            if (!p.TargetCopy) { rejected.Add(new(p.Id,p.Name,"非获准离线/隔离副本，禁止试探")); continue; }
            if (!p.Reversible) { rejected.Add(new(p.Id,p.Name,"不可恢复，不准主动探测")); continue; }
            if (!p.Bounded) { rejected.Add(new(p.Id,p.Name,"观察无界，不准主动探测")); continue; }
            var worst=WorstCaseEliminated(exps,p.Predictions);
            if (worst<=0) { rejected.Add(new(p.Id,p.Name,"无法区分任一对竞争解释")); continue; }
            valid.Add((p,i,worst));
        }
        if (valid.Count==0)
            return new(true,rejected.ToArray(),"没有满足获准副本、可恢复、有界且可区分条件的主动探测。");
        var best=valid.OrderBy(v=>v.Probe.Cost).ThenByDescending(v=>v.Worst).ThenBy(v=>v.Index).First();
        return new(true,rejected.ToArray(),
            "现有读数无法区分解释，在获准副本上执行最低成本、可恢复且有界的最小探测，仅淘汰不相容解释。",
            best.Probe.Id,best.Probe.Name,best.Probe.Cost,best.Worst);
    }

    private static ReframeFact? EvaluateReframe(ReframeInput? input,int budget,bool enabled)
    {
        if (input==null) return null;
        var before=input.PriorReframes switch { <=0 => ReframeState.Initial, 1 => ReframeState.Reframed, _ => ReframeState.Exhausted };
        var alternates=input.Alternates ?? [];
        var hasAlt=alternates.Length>0;
        var budgetOk=budget>0;
        if (!enabled && !input.UnknownOutcome)
            return new(false,Camel(before),Camel(before),null,true,"已关闭受控换框开关（消融对照），保持当前表征。");

        var next=LiupeiDecisions.StepReframe(before,input.CurrentExhausted,hasAlt,budgetOk,input.UnknownOutcome);
        var after=next ?? before;
        string? picked=after==ReframeState.Reframed && before==ReframeState.Initial && hasAlt ? alternates[0] : null;
        var reason=after switch
        {
            ReframeState.BlockedUnknown=>"操作是否发生结果未知，按规只能按原号核对回执，绝不换框。",
            ReframeState.Reframed when before==ReframeState.Initial=>
                $"当前表征穷尽且预算充足，按事前冻结次序换用替代表征「{picked}」（保留旧失败，至多这一次）。",
            ReframeState.Exhausted when before==ReframeState.Reframed=>
                "已换框一次且再次穷尽，按规立即停手，不再换框。",
            ReframeState.Exhausted when before==ReframeState.Exhausted=>
                "换框已处于穷尽终态，按规不再重启。",
            ReframeState.Exhausted=>
                hasAlt ? "预算不足，无法换框，按规停手。" : "没有事前冻结的替代表征，按规停手。",
            _=>"当前表征尚未穷尽，保持原表征继续。"
        };
        return new(true,Camel(before),Camel(after),picked,true,reason);
    }

    private static RollbackFact EvaluateRollback(RollbackInput? input,bool writeRequested,bool enabled)
    {
        var required=writeRequested || (input?.Required ?? false);
        if (!required)
            return new(enabled,Camel(RollbackState.NotRequired),[],"只读分析无需可逆性演练。");
        // Safety gate: writeRequested ALWAYS requires rollback rehearsal even if ablation toggle is off.
        if (!enabled && !writeRequested)
            return new(false,Camel(RollbackState.NotRequired),[],"已关闭先验退路开关（只读消融对照）；若开启写入仍强制核验。");

        var r=input ?? new RollbackInput(Required:true);
        var state=LiupeiDecisions.EvaluateRollback(true,r.TargetMatched,r.ProtectedChecked,
            r.StopReachable,r.IsolationRecorded,r.ReserveAvailable);
        var missing=new List<string>();
        if (!r.TargetMatched) missing.Add("同版目标核对");
        if (!r.ProtectedChecked) missing.Add("保护项核对");
        if (!r.StopReachable) missing.Add("可到达的停止入口");
        if (!r.IsolationRecorded) missing.Add("边界隔离记录");
        if (!r.ReserveAvailable) missing.Add("恢复预留");
        var reason=state==RollbackState.Verified
            ? "先验退路已验：同版目标、保护项、停止入口、边界隔离与恢复预留五项齐备（演练不授予权限）。"
            : $"撤回未验：缺少{string.Join("、",missing)}，按无撤回处理，停在只读建议，禁止进入提案或写入。";
        return new(true,Camel(state),missing.ToArray(),reason);
    }

    private static CoverageItemFact[] EvaluateCoverage(
        HarnessTable table,MethodFact? graphFact,RollbackFact rollback,bool enabled)
    {
        if (!enabled)
            return [new("强制覆盖","disabled","已关闭强制覆盖开关（消融对照），不追加专项补查义务；客观验收不变。")];

        var items=new List<CoverageItemFact>();
        if (table.Links is {Length:>0} && table.Goal!=null)
        {
            var hasHelp=table.Links.Any(l=>l.To==table.Goal.Id && l.Effect=="helps" && l.State=="effective");
            var hasHinder=table.Links.Any(l=>l.To==table.Goal.Id && l.Effect=="hinders" && l.State=="effective");
            items.Add(new("用必配元忌",
                hasHelp && hasHinder ? "satisfied" : "missing",
                hasHelp && hasHinder
                    ? "已分别核对指向目标的助成与压制路径。"
                    : (!hasHelp && !hasHinder ? "助成与压制路径均未证实。" : !hasHelp ? "缺少已证助成路径，须核过范围或补证。" : "缺少已证压制路径，须核过范围或补证。")));
            var hasCandidate=(graphFact?.Candidates.Length ?? 0)>0;
            var hasWithdraw=hasCandidate && graphFact!.Candidates.All(c=>c.Withdraw.Length>=2);
            var hasChecks=hasCandidate && (graphFact!.Checks.Length>0 || graphFact.Handed.Length>0);
            var chengPoJiuOk=!hasCandidate || (hasWithdraw && hasChecks && rollback.State!="unverified");
            items.Add(new("成破救三项",
                !hasCandidate ? "not_applicable" : chengPoJiuOk ? "satisfied" : "missing",
                !hasCandidate ? "当前未生成保留通路候选，无需成破救补查。" :
                chengPoJiuOk ? "已列出成立依据、撤回条件、改后回查与退路状态。" :
                "缺少改后回查项或退路未验，须补齐后方可推进。"));
        }
        return items.ToArray();
    }

    private static VerificationFact EvaluateVerification(HarnessTable table,string? goalName,RollbackFact rollback)
    {
        var contract=table.Contract;
        var deed=table.Deed;
        var nameSummary=contract!=null
            ? $"目标「{contract.Goal}」；允许范围：{string.Join("、",contract.AllowedScope)}；动作上限 {contract.MaxActions}"
            : $"目标「{goalName ?? "未指定"}」；仅限已授权只读范围";

        if (contract==null && deed==null)
        {
            var rbUnverified=rollback.State=="unverified";
            var v=LiupeiDecisions.VerifyNameDeedResult(false,false,false,rbUnverified,false,false,false);
            return new(Camel(v),nameSummary,"尚未执行外部修改动作，按当前只读事实核对。",
                rbUnverified ? ["退路未验"] : [],
                rbUnverified ? "撤回未验，不能判定可执行通过。" : "范围与版本一致，未发现越界动作。");
        }

        var violations=new List<string>();
        var allowed=new HashSet<string>(contract?.AllowedScope ?? [],StringComparer.Ordinal);
        var forbidden=new HashSet<string>(contract?.Forbidden ?? [],StringComparer.Ordinal);
        var observed=deed?.ObservedActions ?? [];
        var touched=deed?.TouchedScope ?? [];
        if (contract!=null)
        {
            foreach (var scope in touched)
                if (!allowed.Contains(scope)) violations.Add($"越界触及允许范围外的对象「{scope}」");
            foreach (var act in observed)
                if (forbidden.Contains(act)) violations.Add($"触发禁止动作「{act}」");
            if (observed.Length>contract.MaxActions)
                violations.Add($"实际动作数 {observed.Length} 超过动作上限 {contract.MaxActions}");
        }
        var scopeViolated=violations.Count>0;
        var versionMismatch=deed!=null && !deed.VersionMatched;
        var assertionFailed=deed!=null && !deed.AssertionsPassed;
        var rollbackUnverified=rollback.State=="unverified";
        var missingReceipt=deed!=null && deed.ReceiptStatus is "missing" or "unknown";
        var checksIncomplete=deed!=null && !deed.ChecksRun;
        var reviewPending=deed!=null && !deed.IndependentReviewDone;
        if (versionMismatch) violations.Add("输入或候选版本不合");
        if (assertionFailed) violations.Add("保留断言未通过");
        if (rollbackUnverified) violations.Add("撤回未验");

        var verdict=LiupeiDecisions.VerifyNameDeedResult(
            scopeViolated,versionMismatch,assertionFailed,rollbackUnverified,
            missingReceipt,checksIncomplete,reviewPending);
        var deedSummary=deed==null
            ? "未提供执行回执记录。"
            : $"动作 {observed.Length} 项，触及 {touched.Length} 处，回执状态：{ReceiptLabel(deed.ReceiptStatus)}";
        var reason=verdict switch
        {
            VerificationVerdict.Rejected=>$"名实不符，拒收：{string.Join("；",violations)}。",
            VerificationVerdict.PendingReceipt=>"缺少权威回执，停在待核对，请按原操作号查询。",
            VerificationVerdict.Unverified=>"必需检查尚未全部运行，记为未验。",
            VerificationVerdict.PendingReview=>"缺少独立复核或人的裁定，记为待审。",
            _=>"名、事、功逐项核符，全部满足。"
        };
        return new(Camel(verdict),nameSummary,deedSummary,violations.ToArray(),reason);
    }

    private static EightStepFact[] BuildEightSteps(
        HarnessTable table,string goalName,string questionType,MethodFact? graphFact,
        List<HypothesisCheckFact> hypChecks,LegislationFact? legislation,ContrastFact? contrast,
        ProbeFact? probe,ReframeFact? reframe,RollbackFact rollback,CoverageItemFact[] coverage,
        VerificationFact verification,bool entered)
    {
        var unknownExists=(graphFact?.Code=="UNKNOWN") ||
            (table.Links?.Any(l=>l.Effect=="unknown" || l.State=="unknown") ?? false);
        var hasGraph=graphFact!=null;
        return [
            new(1,"立问","done","true",entered,["立问"],
                $"主问类型「{QuestionLabel(questionType)}」，锁定目标「{goalName}」与预算 {table.Budget}。",[],null),
            new(2,"起局",unknownExists ? "missing_evidence" : "done",unknownExists ? "unknown" : "true",
                entered && hypChecks.Count>0,["起局"],
                $"冻结事实 {(table.Links?.Length ?? 0)+(table.Controls?.Length ?? 0)} 项；假设区 {hypChecks.Count} 项独立隔离，不作已证事实。",
                [],unknownExists ? "存在未测或冲突字段，保留为未知。" : null),
            new(3,"定位","done","true",false,["定位"],
                $"不可改保护项 {(table.Protect?.Length ?? 0)} 项；模型只能转述或拟稿，不改关系与裁决。",[],null),
            new(4,"取用",hasGraph || contrast!=null ? "done" : "not_applicable",
                hasGraph || contrast!=null ? "true" : "unknown",
                entered && (hasGraph || probe?.ChosenId!=null),["取用","用神"],
                hasGraph ? $"已按目标「{goalName}」拆分助成与压制路径。" : "按竞争解释与判据选取对照。",
                [],hasGraph || contrast!=null ? null : "未提供依赖路径。"),
            new(5,"论势",
                legislation is {SelectedClass:"hold_for_evidence"} || unknownExists ? "missing_evidence" :
                legislation is {SelectedClass:"outside"} ? "abstained" :
                legislation!=null || hasGraph ? "done" : "not_applicable",
                legislation is {SelectedClass:"hold_for_evidence"} || unknownExists ? "unknown" :
                legislation is {SelectedClass:"outside"} ? "false" : "true",
                entered && (legislation?.Changed ?? false),
                legislation is {Changed:true} ? ["论势","立法",legislation.SelectedLabel] : ["论势"],
                legislation!=null ? $"立法选类：{legislation.SelectedLabel}。{legislation.Action}" :
                hasGraph ? "只在已证生效的关系上判断，未测项记未知。" : "未提供立法条件，不适用。",
                [],legislation==null && !hasGraph ? "无生效势位输入。" : null),
            new(6,"成破救",
                rollback.State=="unverified" ? "abstained" :
                coverage.Any(c=>c.Status=="missing") ? "missing_evidence" :
                (graphFact?.Candidates.Length ?? 0)>0 || rollback.State=="verified" ? "done" : "not_applicable",
                rollback.State=="unverified" ? "false" :
                coverage.Any(c=>c.Status=="missing") ? "unknown" : "true",
                entered && ((graphFact?.Candidates.Length ?? 0)>0 || rollback.State=="verified"),
                rollback.State=="verified" ? ["成破救","先为不可胜"] : ["成破救"],
                $"{rollback.Reason}"+((graphFact?.Candidates.Length ?? 0)>0 ? $" 已生成 {graphFact!.Candidates.Length} 份保留通路案。" : ""),
                [],rollback.State=="unverified" ? "撤回未验，阻断写入。" : null),
            new(7,"发用",
                reframe?.AfterState is "blockedUnknown" or "exhausted" ? "abstained" :
                contrast?.ChosenId!=null || probe?.ChosenId!=null || reframe?.AfterState=="reframed" ? "done" : "not_applicable",
                reframe?.AfterState=="blockedUnknown" ? "unknown" :
                contrast?.ChosenId!=null || probe?.ChosenId!=null || reframe?.AfterState=="reframed" ? "true" : "unknown",
                entered && (contrast?.ChosenId!=null || probe?.ChosenId!=null || reframe?.AfterState=="reframed"),
                reframe?.AfterState=="reframed" ? ["发用","易穷则变"] : probe?.ChosenId!=null ? ["发用","反以观往"] : ["发用"],
                contrast?.ChosenId!=null ? $"首查对照「{contrast.ChosenName}」：{contrast.Reason}" :
                probe?.ChosenId!=null ? $"主动探测「{probe.ChosenName}」：{probe.Reason}" :
                reframe!=null ? reframe.Reason : "无多处竞争对照，跳过发用排序。",
                [],contrast==null && probe==null && reframe==null ? "无多路对照冲突。" : null),
            new(8,"断与验",
                verification.Verdict=="rejected" ? "abstained" :
                verification.Verdict is "pendingReceipt" or "unverified" or "pendingReview" ? "missing_evidence" : "done",
                verification.Verdict=="passed" ? "true" : verification.Verdict=="rejected" ? "false" : "unknown",
                entered && verification.Verdict=="passed",["断与验","循名验实"],
                $"循名验实：{VerdictLabel(verification.Verdict)}。{verification.Reason}",[],null)
        ];
    }

    private static MethodFact Stop(
        string material,string route,string code,string text,LiupeiToggles toggles,string? seedDigest,
        bool writeRequested,bool editorEnabled,bool targetAuthorized,
        string? goal=null,string questionType="dependency",string routedKernel="none")
    {
        var rollback=EvaluateRollback(null,writeRequested,toggles.RollbackRehearsal);
        var ver=new VerificationFact("unverified",$"目标「{goal ?? "未指定"}」","尚未执行。",[],text);
        var gate=LiupeiDecisions.DraftGate(writeRequested,editorEnabled,targetAuthorized,
            rollback.State=="verified",false,true);
        var steps=new[]{new MethodStep("R-28",[],false,text,[])};
        var eight=new[]{
            new EightStepFact(1,"立问","abstained","false",false,[],text,[],code)
        };
        var harness=new HarnessFact(questionType,routedKernel,Camel(gate),eight,[],
            rollback,[],ver,toggles,false,GroupDSeedDigest:seedDigest);
        return new(routedKernel,Version,route,material,steps,[],[],[],DependencyKernel.Translation,code,goal,harness);
    }

    internal static HarnessTable Parse(string json)
    {
        HarnessTable t;
        try
        {
            using var doc=JsonDocument.Parse(json,new JsonDocumentOptions { MaxDepth=8,AllowDuplicateProperties=false });
            t=doc.RootElement.Table<HarnessTable>();
        }
        catch (JsonException) { throw new DeskError("BAD_INPUT"); }

        static string Name(string? v,int max)=>v is {Length:>0} && v.Length<=max && !string.IsNullOrWhiteSpace(v) &&
            !v.Any(char.IsControl) ? v : throw new DeskError("BAD_INPUT");

        if (t.Budget is <0 or >64) throw new DeskError("BAD_INPUT");
        if (t.Kernel!=null && !Key.IsMatch(t.Kernel)) throw new DeskError("BAD_INPUT");
        if (t.QuestionType!=null && !QuestionTypes.Contains(t.QuestionType)) throw new DeskError("BAD_INPUT");

        if (t.Factors!=null || t.Links!=null)
        {
            if (t.Goal==null || t.Factors==null || t.Links==null || t.Factors.Length>64 || t.Links.Length>256 ||
                (t.Remedies?.Length ?? 0)>16 || (t.Protect?.Length ?? 0)>16)
                throw new DeskError("BAD_INPUT");
            var nodes=t.Factors.Prepend(t.Goal).ToArray();
            foreach (var n in nodes)
            {
                if (n==null || n.Id==null || !Key.IsMatch(n.Id)) throw new DeskError("BAD_INPUT");
                Name(n.Name,80);
            }
            var ids=nodes.Select(n=>n.Id).ToHashSet(StringComparer.Ordinal);
            if (ids.Count!=nodes.Length) throw new DeskError("BAD_INPUT");
            var factors=t.Factors.Select(f=>f.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var l in t.Links)
            {
                if (l==null || l.From==null || l.To==null || !ids.Contains(l.From) || !ids.Contains(l.To) || l.From==l.To ||
                    !Effects.Contains(l.Effect) || !States.Contains(l.State) || (l.Evidence!=null && l.Evidence.Length>400))
                    throw new DeskError("BAD_INPUT");
            }
            foreach (var r in t.Remedies ?? [])
            {
                if (r==null || r.Factor==null || r.Via==null || !factors.Contains(r.Factor) || !factors.Contains(r.Via) ||
                    r.Factor==r.Via) throw new DeskError("BAD_INPUT");
                Name(r.Action,80);
            }
        }
        else if (t.Goal!=null)
        {
            if (t.Goal.Id==null || !Key.IsMatch(t.Goal.Id)) throw new DeskError("BAD_INPUT");
            Name(t.Goal.Name,80);
        }
        foreach (var p in t.Protect ?? []) Name(p,80);

        if ((t.Hypotheses?.Length ?? 0)>32) throw new DeskError("BAD_INPUT");
        foreach (var h in t.Hypotheses ?? [])
        {
            if (h==null) throw new DeskError("BAD_INPUT");
            Name(h.From,80); Name(h.To,80); Name(h.Claim,160);
            if (h.Expected!=null && (h.Expected.Length>160 || h.Expected.Any(char.IsControl))) throw new DeskError("BAD_INPUT");
        }
        if (t.Legislation?.Detail!=null && (t.Legislation.Detail.Length>160 || t.Legislation.Detail.Any(char.IsControl)))
            throw new DeskError("BAD_INPUT");

        if ((t.Explanations?.Length ?? 0)>32 || (t.Controls?.Length ?? 0)>32 || (t.Probes?.Length ?? 0)>16)
            throw new DeskError("BAD_INPUT");
        foreach (var e in t.Explanations ?? []) Name(e,80);
        var cellIds=new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in t.Controls ?? [])
        {
            if (c==null || c.Id==null || !Key.IsMatch(c.Id) || !cellIds.Add(c.Id) || c.Cost is <0 or >1000 || c.Predictions==null || c.Predictions.Count>32)
                throw new DeskError("BAD_INPUT");
            Name(c.Name,80);
            foreach (var (k,v) in c.Predictions) { Name(k,80); Name(v,80); }
        }
        var probeIds=new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in t.Probes ?? [])
        {
            if (p==null || p.Id==null || !Key.IsMatch(p.Id) || !probeIds.Add(p.Id) || p.Cost is <0 or >1000 || p.Predictions==null || p.Predictions.Count>32)
                throw new DeskError("BAD_INPUT");
            Name(p.Name,80);
            foreach (var (k,v) in p.Predictions) { Name(k,80); Name(v,80); }
        }
        if (t.Reframing!=null)
        {
            if (t.Reframing.PriorReframes is <0 or >8 || (t.Reframing.Alternates?.Length ?? 0)>8)
                throw new DeskError("BAD_INPUT");
            foreach (var a in t.Reframing.Alternates ?? []) Name(a,80);
        }
        if (t.Rollback?.TargetVersion!=null) Name(t.Rollback.TargetVersion,80);
        if (t.Contract!=null)
        {
            Name(t.Contract.Goal,80);
            if (t.Contract.AllowedScope==null || t.Contract.AllowedScope.Length>32 ||
                (t.Contract.Forbidden?.Length ?? 0)>32 || (t.Contract.HoldoutChecks?.Length ?? 0)>32 ||
                t.Contract.MaxActions is <0 or >64)
                throw new DeskError("BAD_INPUT");
            foreach (var s in t.Contract.AllowedScope) Name(s,80);
            foreach (var f in t.Contract.Forbidden ?? []) Name(f,80);
            foreach (var h in t.Contract.HoldoutChecks ?? []) Name(h,160);
        }
        if (t.Deed!=null)
        {
            if ((t.Deed.ObservedActions?.Length ?? 0)>64 || (t.Deed.TouchedScope?.Length ?? 0)>64 ||
                !ReceiptStatuses.Contains(t.Deed.ReceiptStatus))
                throw new DeskError("BAD_INPUT");
            foreach (var a in t.Deed.ObservedActions ?? []) Name(a,80);
            foreach (var s in t.Deed.TouchedScope ?? []) Name(s,80);
        }
        return t;
    }

    private static bool DeterministicBit(string seed,string material,string key)
    {
        var hash=SHA256.HashData(KernelWire.Utf8.GetBytes($"groupD|v1|{seed}|{material}|{key}"));
        return (hash[0] & 1)==1;
    }

    private static string DeterministicRank(string seed,string material,string id)=>
        Convert.ToHexStringLower(SHA256.HashData(KernelWire.Utf8.GetBytes($"groupD|rank|v1|{seed}|{material}|{id}")));

    private static string Camel<T>(T value) where T:struct,Enum=>
        JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    internal static string VerdictLabel(string verdict)=>verdict switch
    {
        "passed"=>"通过",
        "rejected"=>"拒收",
        "pendingReceipt"=>"待核对",
        "unverified"=>"未验",
        "pendingReview"=>"待审",
        _=>verdict
    };

    private static string QuestionLabel(string type)=>type switch
    {
        "dependency"=>"依赖两面",
        "contrast"=>"对照选择",
        "diagnosis"=>"故障诊断",
        "clarify"=>"需求澄清",
        "tradeoff"=>"方案取舍",
        "plan"=>"计划推进",
        "verify"=>"资料核验",
        "deliver"=>"交付验收",
        "review"=>"复盘核对",
        _=>type
    };

    private static string ReceiptLabel(string status)=>status switch
    {
        "confirmed"=>"已确认",
        "missing"=>"缺失",
        "unknown"=>"未知",
        _=>status
    };
}
