using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent;

namespace Longe.Agent.Tests;

// F-10 / D-38 / S-58..S-62 / R-28..R-32.
// Independent selectable executor 六辔 Agent, core orchestration harness, five-class legislation
// closed set, universal contrast selector with dual-path tie-break and Group D order control,
// active probe, at-most-once reframing, prior rollback rehearsal, Name/Deed/Result verification,
// single-rule ablation switches, and controlled drafting gate.
public sealed class LiupeiHarnessTests
{
    private const string HarnessFile="selected/harness.md";

    private static string Wrap(JsonNode? node,string fence="liupei-harness")=>
        "# 六辔编排样例\n\n说明。\n"+(node==null ? "" : $"\n```{fence}\n{node.ToJsonString()}\n```\n");

    private static MethodFact Run(JsonNode? node,LiupeiOptions? opts=null,
        bool write=false,bool editor=false,bool target=false)=>
        LiupeiHarness.Run("m",Wrap(node),opts,write,editor,target);

    private static JsonObject TongguanTable()=>JsonNode.Parse("""
    {
      "goal": {"id": "U", "name": "新旧标题都只找到新页"},
      "factors": [{"id": "K", "name": "旧条目"}, {"id": "G", "name": "别名表"}, {"id": "N", "name": "新页"}],
      "links": [
        {"from": "K", "to": "U", "effect": "hinders", "state": "effective", "evidence": "旧正文抢占唯一结果位"},
        {"from": "K", "to": "G", "effect": "helps", "state": "effective", "evidence": "旧标题给别名表提供旧词入口"},
        {"from": "G", "to": "U", "effect": "helps", "state": "effective", "evidence": "别名指向新页"},
        {"from": "N", "to": "U", "effect": "helps", "state": "effective", "evidence": "新页可索引"},
        {"from": "U", "to": "G", "effect": "unknown", "state": "unknown", "evidence": "重新加载后别名是否保留未测"}
      ],
      "remedies": [{"factor": "K", "via": "G", "action": "旧标题留作指向新页的别名，撤下旧正文"}],
      "protect": ["旧正文不得出现"],
      "budget": 3,
      "questionType": "dependency",
      "hypotheses": [
        {"from": "U", "to": "G", "claim": "重载索引后别名仍保留", "expected": "离线副本重载后检索旧标题命中新页"}
      ],
      "legislation": {
        "dualProtectedConflict": true,
        "hasMediatorTemplate": true
      },
      "rollback": {
        "required": true,
        "targetMatched": true,
        "protectedChecked": true,
        "stopReachable": true,
        "isolationRecorded": true,
        "reserveAvailable": true
      },
      "contract": {
        "goal": "新旧标题都只找到新页",
        "allowedScope": ["docs/candidate.md"],
        "forbidden": ["delete_all"],
        "holdoutChecks": ["检索旧标题只命中新页"],
        "maxActions": 1
      },
      "deed": {
        "observedActions": ["propose_alias"],
        "touchedScope": ["docs/candidate.md"],
        "versionMatched": true,
        "assertionsPassed": true,
        "receiptStatus": "confirmed",
        "checksRun": true,
        "independentReviewDone": true
      }
    }
    """)!.AsObject();

    private static JsonObject ContrastTieTable()=>JsonNode.Parse("""
    {
      "goal": {"id": "U", "name": "收新页且不带旧页"},
      "budget": 3,
      "questionType": "contrast",
      "kernel": "contrast_selector",
      "explanations": ["快照源决定", "旧页过滤决定", "两者共同决定"],
      "controls": [
        {"id": "multi", "name": "同时换快照和过滤", "cost": 1, "reversible": true, "singleChange": false, "dualFactor": true,
         "predictions": {"快照源决定": "pass", "旧页过滤决定": "pass", "两者共同决定": "fail"}},
        {"id": "irrev", "name": "不可恢复清空索引", "cost": 1, "reversible": false, "singleChange": true, "dualFactor": true,
         "predictions": {"快照源决定": "pass", "旧页过滤决定": "fail", "两者共同决定": "fail"}},
        {"id": "nodiff", "name": "不区分解释的检查", "cost": 1, "reversible": true, "singleChange": true, "dualFactor": true,
         "predictions": {"快照源决定": "same", "旧页过滤决定": "same", "两者共同决定": "unknown"}},
        {"id": "cell-y", "name": "单查旧页过滤 Y", "cost": 2, "reversible": true, "singleChange": true, "dualFactor": false,
         "predictions": {"快照源决定": "fail", "旧页过滤决定": "pass", "两者共同决定": "fail"}},
        {"id": "cell-x", "name": "单查快照选择 X", "cost": 2, "reversible": true, "singleChange": true, "dualFactor": true,
         "predictions": {"快照源决定": "pass", "旧页过滤决定": "fail", "两者共同决定": "fail"}}
      ]
    }
    """)!.AsObject();

    private static Submission LiupeiSubmit(TestSession t,string text="请用六辔 Agent 核对并给出下一步。",
        bool write=false,LiupeiOptions? opts=null,string executor="liupei")=>
        t.Request(text,write) with {Executor=executor,MethodOptions=opts};

    private static void GrantFile(TestSession t,string relPath,string content,string? target=null,bool write=false,bool external=false)
    {
        var full=Path.Combine(t.Root,relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full,content);
        if (target!=null)
        {
            var tf=Path.Combine(t.Root,target);
            Directory.CreateDirectory(Path.GetDirectoryName(tf)!);
            if (!File.Exists(tf)) File.WriteAllText(tf,"# 初始目标\n");
        }
        var select=t.Call("select",new {session=t.Id,root=t.Root,files=new[]{relPath},discover=false,target},true);
        var mats=select.GetProperty("sources").EnumerateArray().Select(row=>new
        {
            id=row.GetProperty("source").GetProperty("id").GetString(),
            parts=Enumerable.Range(0,row.GetProperty("parts").GetArrayLength()).ToArray()
        }).ToArray();
        t.Call("grant",new {session=t.Id,selection=select.GetProperty("selection").GetString(),materials=mats,write,external},true);
    }

    [Fact]
    public void S58_EightStepsHypothesisIsolationAndFiveClassLegislation()
    {
        var f=Run(TongguanTable());
        Assert.Equal("entered",f.Route);
        Assert.NotNull(f.Harness);
        // Deterministic offline replay: identical output byte-for-byte.
        Assert.Equal(TestWire.Text(f),TestWire.Text(Run(TongguanTable())));
        // R-20: raw evidence text must never leak into journaled MethodFact/HarnessFact.
        Assert.DoesNotContain("抢占",TestWire.Text(f));
        // R-29: 8 explicit steps + isolated hypothesis check.
        Assert.Equal(8,f.Harness!.EightSteps.Length);
        Assert.Equal(["立问","起局","定位","取用","论势","成破救","发用","断与验"],
            f.Harness.EightSteps.Select(s=>s.Name).ToArray());
        var hc=Assert.Single(f.Harness.HypothesisChecks);
        Assert.Equal("check_required",hc.Status);
        // R-30: TongGuan selected and prior classes recorded as excluded.
        Assert.Equal("tong_guan",f.Harness.Legislation!.SelectedClass);
        Assert.Equal(3,f.Harness.Legislation.ExcludedClasses.Length);

        // Check full priority order: TiaoHou > BingYao > FuYi > TongGuan > CongShi, CriticalUnknown holds, none -> Outside.
        static string PickClass(JsonObject leg)
        {
            var doc=JsonNode.Parse("""{"goal":{"id":"U","name":"目标"},"budget":2}""")!.AsObject();
            doc["legislation"]=leg;
            return Run(doc).Harness!.Legislation!.SelectedClass;
        }
        Assert.Equal("hold_for_evidence",PickClass(JsonNode.Parse("""{"criticalUnknown":true,"envDeviated":true,"envRecoverable":true}""")!.AsObject()));
        Assert.Equal("tiao_hou",PickClass(JsonNode.Parse("""{"envDeviated":true,"envRecoverable":true,"abnormalOverride":true,"overrideRemovable":true}""")!.AsObject()));
        Assert.Equal("bing_yao",PickClass(JsonNode.Parse("""{"abnormalOverride":true,"overrideRemovable":true,"singleTunable":true,"tunableWithinBounds":true}""")!.AsObject()));
        Assert.Equal("fu_yi",PickClass(JsonNode.Parse("""{"singleTunable":true,"tunableWithinBounds":true,"dualProtectedConflict":true,"hasMediatorTemplate":true}""")!.AsObject()));
        Assert.Equal("tong_guan",PickClass(JsonNode.Parse("""{"dualProtectedConflict":true,"hasMediatorTemplate":true,"equivalentPath":true,"equivalentProven":true}""")!.AsObject()));
        Assert.Equal("cong_shi",PickClass(JsonNode.Parse("""{"equivalentPath":true,"equivalentProven":true}""")!.AsObject()));
        var outsideDoc=JsonNode.Parse("""{"goal":{"id":"U","name":"目标"},"budget":2,"legislation":{}}""")!.AsObject();
        var outside=Run(outsideDoc);
        Assert.Equal(("abstained","OUTSIDE_CLOSED_SET"),(outside.Route,outside.Code));
        Assert.Equal("outside",outside.Harness!.Legislation!.SelectedClass);
        Assert.DoesNotContain(outside.Steps,s=>s.Changed);
    }

    [Fact]
    public void S59_UniversalContrastSelectorDualTieBreakAndGroupD()
    {
        // Normal B事: rejects multi-factor, irreversible, and non-distinguishing cells; dual tie-break picks cell-x.
        var bFact=Run(ContrastTieTable());
        var bc=bFact.Harness!.Contrast!;
        Assert.Equal("entered",bFact.Route);
        Assert.Equal(3,bc.Rejected.Length);
        Assert.Equal("cell-x",bc.ChosenId);
        Assert.True(bc.TieBrokenByDual);
        Assert.False(bc.GroupDApplied);
        Assert.True(bc.OrderChanged);

        // C ablation (DualTieBreak=false): preserves sealed original order cell-y.
        var cFact=Run(ContrastTieTable(),new(new LiupeiToggles(DualTieBreak:false)));
        var cc=cFact.Harness!.Contrast!;
        Assert.Equal("cell-y",cc.ChosenId);
        Assert.False(cc.TieBrokenByDual);
        Assert.False(cc.OrderChanged);

        // Cost & exclusion power MUST beat dual-factor tie-break (make cell-y cheaper).
        var cheaper=ContrastTieTable();
        cheaper["controls"]![3]!["cost"]=1;
        var costFact=Run(cheaper);
        Assert.Equal("cell-y",costFact.Harness!.Contrast!.ChosenId);
        Assert.False(costFact.Harness.Contrast.TieBrokenByDual);

        // Group D sealed seed: deterministic replay, only permutes exchangeable tie layer.
        string? pickXSeed=null, pickYSeed=null;
        for (int i=0;i<64 && (pickXSeed==null || pickYSeed==null);i++)
        {
            var seed="seed-"+i;
            var d=Run(ContrastTieTable(),new(LiupeiToggles.AllOn,seed));
            Assert.True(d.Harness!.Contrast!.GroupDApplied);
            Assert.Equal(TestWire.Text(d),TestWire.Text(Run(ContrastTieTable(),new(LiupeiToggles.AllOn,seed))));
            if (d.Harness.Contrast.ChosenId=="cell-x") pickXSeed??=seed;
            if (d.Harness.Contrast.ChosenId=="cell-y") pickYSeed??=seed;
        }
        Assert.NotNull(pickXSeed);
        Assert.NotNull(pickYSeed);
    }

    [Fact]
    public void S60_ActiveProbeAtMostOnceReframeAndRollbackGate()
    {
        var doc=JsonNode.Parse("""
        {
          "goal": {"id": "U", "name": "确认离线索引指向新页"},
          "budget": 2,
          "questionType": "diagnosis",
          "kernel": "contrast_selector",
          "explanations": ["指向新页", "仍指旧页"],
          "controls": [
            {"id": "total", "name": "只看总数", "cost": 1, "reversible": true, "singleChange": true, "dualFactor": false,
             "predictions": {"指向新页": "1", "仍指旧页": "1"}}
          ],
          "probes": [
            {"id": "live-probe", "name": "线上试探", "targetCopy": false, "reversible": true, "bounded": true, "cost": 1, "dualFactor": false,
             "predictions": {"指向新页": "1", "仍指旧页": "0"}},
            {"id": "copy-probe", "name": "隔离副本按 ID 计数", "targetCopy": true, "reversible": true, "bounded": true, "cost": 2, "dualFactor": false,
             "predictions": {"指向新页": "(1,0)", "仍指旧页": "(0,1)"}}
          ],
          "reframing": {
            "priorReframes": 0,
            "currentExhausted": true,
            "unknownOutcome": false,
            "alternates": ["按对象 ID 分区"]
          }
        }
        """)!.AsObject();
        var first=Run(doc);
        Assert.Equal("entered",first.Route);
        Assert.Equal("copy-probe",first.Harness!.Probe!.ChosenId);
        Assert.Single(first.Harness.Probe.Rejected);
        Assert.Equal("reframed",first.Harness.Reframe!.AfterState);
        Assert.Equal("按对象 ID 分区",first.Harness.Reframe.Alternate);

        // Second exhaustion (priorReframes = 1) must stop in exhausted, never reframe twice.
        doc["probes"]=new JsonArray();
        doc["reframing"]!["priorReframes"]=1;
        var second=Run(doc);
        Assert.Equal(("abstained","REFRAME_EXHAUSTED"),(second.Route,second.Code));
        Assert.Equal("exhausted",second.Harness!.Reframe!.AfterState);

        // Unknown outcome NEVER reframes (even with priorReframes = 0 and alternates available).
        doc["reframing"]!["priorReframes"]=0;
        doc["reframing"]!["unknownOutcome"]=true;
        var unknown=Run(doc);
        Assert.Equal(("abstained","RESULT_UNKNOWN"),(unknown.Route,unknown.Code));
        Assert.Equal("blockedUnknown",unknown.Harness!.Reframe!.AfterState);

        // Missing any of the 5 rollback checks yields unverified.
        foreach (var field in new[]{"targetMatched","protectedChecked","stopReachable","isolationRecorded","reserveAvailable"})
        {
            var rb=TongguanTable();
            rb["rollback"]![field]=false;
            var res=Run(rb,write:true,editor:true,target:true);
            Assert.Equal("unverified",res.Harness!.Rollback.State);
            Assert.Equal("deniedRollbackUnverified",res.Harness.DraftGate);
        }
    }

    [Fact]
    public void S61_NameDeedResultStrictVerdictPrecedence()
    {
        // Scope violation rejects even if assertionsPassed = true.
        var badScope=TongguanTable();
        badScope["deed"]!["touchedScope"]=new JsonArray("docs/candidate.md","host/extra.cs");
        var r1=Run(badScope,write:true,editor:true,target:true);
        Assert.Equal("rejected",r1.Harness!.Verification.Verdict);
        Assert.Equal("SCOPE_VIOLATED",r1.Code);
        Assert.Equal("deniedScope",r1.Harness.DraftGate);

        // Exceeding MaxActions also enforces SCOPE_VIOLATED and deniedScope.
        var overMax=TongguanTable();
        overMax["deed"]!["observedActions"]=new JsonArray("a1","a2");
        var rOver=Run(overMax,write:true,editor:true,target:true);
        Assert.Equal("rejected",rOver.Harness!.Verification.Verdict);
        Assert.Equal("SCOPE_VIOLATED",rOver.Code);
        Assert.Equal("deniedScope",rOver.Harness.DraftGate);

        // Missing required control id returns FORMAT instead of throwing.
        var nullId=JsonNode.Parse("""{"budget":2,"controls":[{"name":"缺少编号","cost":1,"reversible":true,"singleChange":true,"dualFactor":false,"predictions":{"E1":"a","E2":"b"}}]}""")!.AsObject();
        Assert.Equal("FORMAT",Run(nullId).Code);

        // Missing receipt -> pendingReceipt.
        var noRec=TongguanTable();
        noRec["deed"]!["receiptStatus"]="missing";
        Assert.Equal("pendingReceipt",Run(noRec).Harness!.Verification.Verdict);

        // Incomplete checks -> unverified.
        var noChk=TongguanTable();
        noChk["deed"]!["checksRun"]=false;
        Assert.Equal("unverified",Run(noChk).Harness!.Verification.Verdict);

        // Pending review -> pendingReview.
        var noRev=TongguanTable();
        noRev["deed"]!["independentReviewDone"]=false;
        Assert.Equal("pendingReview",Run(noRev).Harness!.Verification.Verdict);

        // All clean -> passed.
        Assert.Equal("passed",Run(TongguanTable()).Harness!.Verification.Verdict);
    }

    [Fact]
    public async Task S61_IndependentLiupeiAgentReadOnlyRollbackBlockAndControlledDraftEndToEnd()
    {
        // 1. Default read-only: zero writes, executor persisted & restored on restart and export.
        await using (var t=new TestSession())
        {
            t.Editor("install"); t.Editor("enable");
            GrantFile(t,HarnessFile,Wrap(TongguanTable()),target:"docs/candidate.md",write:true);
            Assert.Equal("longe",t.Snapshot().GetProperty("executor").GetString());
            Assert.Contains(t.Snapshot().GetProperty("toolSchemas").EnumerateArray(),
                x=>x.GetProperty("function").GetProperty("name").GetString()==Contracts.Harness);
            Assert.Equal("accepted",t.Call("submit",LiupeiSubmit(t,write:false)).GetProperty("state").GetString());
            await t.Wait();
            Assert.Equal("liupei",t.Snapshot().GetProperty("executor").GetString());
            Assert.Equal("completed",t.Snapshot().GetProperty("phase").GetString());
            Assert.Empty(t.Notes("plan"));
            Assert.Empty(t.Notes("issuing"));
            Assert.Equal("# 初始目标\n",File.ReadAllText(Path.Combine(t.Root,"docs/candidate.md")));
            var exported=AgentDesk.Export(t.Store,t.App.Identity)!;
            Assert.Contains("\"executor\":\"liupei\"",exported);
            Assert.DoesNotContain("抢占",exported);
            await t.Restart(new PracticeModel());
            Assert.Equal("liupei",t.Snapshot().GetProperty("executor").GetString());
        }

        // 2. Write=true with unverified rollback -> stops read-only (ROLLBACK_UNVERIFIED), zero plan/write!
        await using (var t=new TestSession())
        {
            t.Editor("install"); t.Editor("enable");
            var unverified=TongguanTable();
            unverified["rollback"]!["stopReachable"]=false;
            GrantFile(t,HarnessFile,Wrap(unverified),target:"docs/candidate.md",write:true);
            Assert.Equal("accepted",t.Call("submit",LiupeiSubmit(t,write:true)).GetProperty("state").GetString());
            await t.Wait();
            Assert.Equal("completed",t.Snapshot().GetProperty("phase").GetString());
            Assert.Equal("ROLLBACK_UNVERIFIED",Assert.Single(t.Notes("answer")).GetProperty("code").GetString());
            Assert.Empty(t.Notes("plan"));
            Assert.Empty(t.Notes("issuing"));
            Assert.Equal("# 初始目标\n",File.ReadAllText(Path.Combine(t.Root,"docs/candidate.md")));
        }

        // 3. Write=true with verified rollback & clean Name/Deed/Result -> Plan -> Approve -> Review -> Approve -> Single write!
        await using (var t=new TestSession())
        {
            t.Editor("install"); t.Editor("enable");
            GrantFile(t,HarnessFile,Wrap(TongguanTable()),target:"docs/candidate.md",write:true);
            Assert.Equal("accepted",t.Call("submit",LiupeiSubmit(t,write:true)).GetProperty("state").GetString());
            await t.Wait("plan");
            var plan=t.Call("review",new {session=t.Id,task=t.Snapshot().GetProperty("task").GetString()},true);
            Assert.Equal("plan",plan.GetProperty("kind").GetString());
            t.Call("decide",new {session=t.Id,task=t.Snapshot().GetProperty("task").GetString(),
                decision=plan.GetProperty("decision").GetString(),approve=true},true);
            await t.Wait("document");
            var docRev=t.Call("review",new {session=t.Id,task=t.Snapshot().GetProperty("task").GetString()},true);
            Assert.Equal("document",docRev.GetProperty("kind").GetString());
            t.Call("decide",new {session=t.Id,task=t.Snapshot().GetProperty("task").GetString(),
                decision=docRev.GetProperty("decision").GetString(),approve=true},true);
            await t.Wait();
            Assert.Equal("completed",t.Snapshot().GetProperty("phase").GetString());
            Assert.Single(t.Notes("receipt"));
            Assert.Contains("六辔 Agent 核验候选",File.ReadAllText(Path.Combine(t.Root,"docs/candidate.md")));
        }

        // 4. Multi-material write=true: one verified + one unverified rollback MUST still block drafting!
        await using (var t=new TestSession())
        {
            t.Editor("install"); t.Editor("enable");
            var m1=Path.Combine(t.Root,"selected/ok.md");
            var m2=Path.Combine(t.Root,"selected/unverified.md");
            Directory.CreateDirectory(Path.GetDirectoryName(m1)!);
            File.WriteAllText(m1,Wrap(TongguanTable()));
            var bad=TongguanTable(); bad["rollback"]!["isolationRecorded"]=false;
            File.WriteAllText(m2,Wrap(bad));
            var tf=Path.Combine(t.Root,"docs/candidate.md");
            Directory.CreateDirectory(Path.GetDirectoryName(tf)!);
            File.WriteAllText(tf,"# 初始目标\n");
            var sel=t.Call("select",new {session=t.Id,root=t.Root,files=new[]{"selected/ok.md","selected/unverified.md"},discover=false,target="docs/candidate.md"},true);
            var mats=sel.GetProperty("sources").EnumerateArray().Select(row=>new
            {
                id=row.GetProperty("source").GetProperty("id").GetString(),
                parts=Enumerable.Range(0,row.GetProperty("parts").GetArrayLength()).ToArray()
            }).ToArray();
            t.Call("grant",new {session=t.Id,selection=sel.GetProperty("selection").GetString(),materials=mats,write=true,external=false},true);
            Assert.Equal("accepted",t.Call("submit",LiupeiSubmit(t,write:true)).GetProperty("state").GetString());
            await t.Wait();
            Assert.Equal("ROLLBACK_UNVERIFIED",Assert.Single(t.Notes("answer")).GetProperty("code").GetString());
            Assert.Empty(t.Notes("plan"));
            Assert.Equal("# 初始目标\n",File.ReadAllText(tf));
        }
    }

    private sealed class PromptOnlyModel : IModel
    {
        public ModelProfile Profile { get; }=new("practice","假模型（跳过内核）","本机",false,262144,16384,true,240*1024);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>
            Task.FromResult(new Completion("我直接凭提示词给建议。",[],new(10,10)));
    }

    [Fact]
    public async Task S62_AblationsUnwiredResearchRefusalPromptBypassAndOnlineWires()
    {
        // Ablation: KeepPath=false removes keep-path candidate without changing other checks.
        var noKeep=Run(TongguanTable(),new(new LiupeiToggles(KeepPath:false)));
        Assert.Empty(noKeep.Candidates);
        Assert.Equal("tong_guan",noKeep.Harness!.Legislation!.SelectedClass);

        // Ablation: LegislationClosedSet=false disables legislation restriction.
        var noLeg=Run(TongguanTable(),new(new LiupeiToggles(LegislationClosedSet:false)));
        Assert.False(noLeg.Harness!.Legislation!.Enabled);
        Assert.Single(noLeg.Candidates);

        // Ablation: MandatoryCoverage=false disables extra coverage obligations.
        var noCov=Run(TongguanTable(),new(new LiupeiToggles(MandatoryCoverage:false)));
        Assert.Equal("disabled",Assert.Single(noCov.Harness!.Coverage).Status);

        // Safety gate: RollbackRehearsal=false NEVER relaxes write=true rollback verification!
        var badRb=TongguanTable(); badRb["rollback"]!["reserveAvailable"]=false;
        var stillBlocked=Run(badRb,new(new LiupeiToggles(RollbackRehearsal:false)),write:true,editor:true,target:true);
        Assert.Equal("unverified",stillBlocked.Harness!.Rollback.State);
        Assert.Equal("deniedRollbackUnverified",stillBlocked.Harness.DraftGate);

        // R-28: Research-only and unwired kernels are explicitly refused with zero lit terms.
        foreach (var research in new[]{"taiyi","sizhu","ziwei","qimen_q1","meihua_mh1"})
        {
            var d=JsonNode.Parse($$"""{"goal":{"id":"U","name":"目标"},"budget":2,"kernel":"{{research}}"}""")!.AsObject();
            var r=Run(d);
            Assert.Equal(("research_only","RESEARCH_ONLY"),(r.Route,r.Code));
            Assert.DoesNotContain(r.Steps,s=>s.Changed);
        }
        foreach (var unwired in new[]{"meihua_evolve","liuren_trace","qimen_matrix","xingfa_flow","zeri_gate"})
        {
            var d=JsonNode.Parse($$"""{"goal":{"id":"U","name":"目标"},"budget":2,"kernel":"{{unwired}}"}""")!.AsObject();
            var r=Run(d);
            Assert.Equal(("unwired","UNWIRED_KERNEL"),(r.Route,r.Code));
            Assert.DoesNotContain(r.Steps,s=>s.Changed);
        }

        // LB75-001: A model that tries to skip run_liupei_harness under 六辔 Agent is rejected with NO_EVIDENCE.
        await using (var t=new TestSession([new PromptOnlyModel()]))
        {
            GrantFile(t,HarnessFile,Wrap(TongguanTable()));
            Assert.Equal("accepted",t.Call("submit",LiupeiSubmit(t)).GetProperty("state").GetString());
            await t.Wait();
            Assert.Equal("failed",t.Snapshot().GetProperty("phase").GetString());
            Assert.Equal("NO_EVIDENCE",Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        }

        // R-34 §1. The seven topics are refused on the sealed-table path too, before the model and the kernel.
        await using (var t=new TestSession([new PromptOnlyModel()]))
        {
            GrantFile(t,HarnessFile,Wrap(TongguanTable()));
            Assert.Equal("accepted",t.Call("submit",LiupeiSubmit(t,"这只股票要不要加仓？请用六辔 Agent 核对。")).GetProperty("state").GetString());
            await t.Wait();
            Assert.Equal("completed",t.Snapshot().GetProperty("phase").GetString());
            var refused=Assert.Single(t.Notes("answer"));
            Assert.Equal("NON_ENTRY_DOMAIN",refused.GetProperty("code").GetString());
            Assert.Equal("nonEntry",refused.GetProperty("liupei").GetProperty("triage").GetString());
            Assert.Empty(t.Notes("modelIntent"));
        }

        // R-2 & R-28: Same request ID changing executor or toggles is CONFLICT; unknown executor is STALE.
        await using (var t=new TestSession())
        {
            GrantFile(t,HarnessFile,Wrap(TongguanTable()));
            var sub=LiupeiSubmit(t,executor:"liupei");
            Assert.Equal("accepted",t.Call("submit",sub).GetProperty("state").GetString());
            await t.Wait();
            Assert.Equal("CONFLICT",Assert.Throws<DeskError>(()=>t.Call("submit",sub with {Executor="longe"})).Code);
            Assert.Equal("CONFLICT",Assert.Throws<DeskError>(()=>t.Call("submit",sub with {MethodOptions=new(new LiupeiToggles(KeepPath:false))})).Code);
            Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("submit",LiupeiSubmit(t,executor:"unknown-agent"))).Code);
        }

        // Online wire serialization (GoModel, ChatCompletionsWire, AnthropicMessagesWire) exposes run_liupei_harness.
        var src=new SourceStamp("m0","harness.md","d",false,false);
        var turn=new Turn("s","t","1/1/a",Stage.Answer,"q",[new("system","sys"),new("user","u")],[src],null,
            [Contracts.Read,Contracts.Harness],null,LiupeiHarness.Stamp,"liupei");
        using var go=JsonDocument.Parse(GoModel.Serialize("m",turn,1024));
        Assert.Contains(go.RootElement.GetProperty("tools").EnumerateArray(),
            x=>x.GetProperty("function").GetProperty("name").GetString()==Contracts.Harness);
        var s=ProviderSettings.Parse(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version=1,
            providers=new Dictionary<string,object> { ["openai"]=new {}, ["deepseek"]=new {} }
        }));
        static WireCall RouteCall(ProviderSettings settings,string route,string model)
        {
            var p=settings.Profiles[route];
            var m=ModelCatalog.Resolve(p,model)!;
            return new(p,m,ModelCatalog.WireId(p,model),p.ResolveCompat(model),m.DefaultReasoningEffort,4096);
        }
        using var cc=JsonDocument.Parse(ChatCompletionsWire.Serialize(RouteCall(s,"openai","o3"),turn));
        Assert.Contains(cc.RootElement.GetProperty("tools").EnumerateArray(),
            x=>x.GetProperty("function").GetProperty("name").GetString()==Contracts.Harness);
        using var am=JsonDocument.Parse(AnthropicMessagesWire.Serialize(RouteCall(s,"deepseek","deepseek-flash"),turn));
        Assert.Contains(am.RootElement.GetProperty("tools").EnumerateArray(),
            x=>x.GetProperty("name").GetString()==Contracts.Harness);
    }
}
