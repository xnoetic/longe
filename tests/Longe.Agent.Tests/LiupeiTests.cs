using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent;

namespace Longe.Agent.Tests;

// F-9. R-18 六辔 is chosen per request and grants nothing; R-19 the 依赖两面 kernel is deterministic
// and abstains by rule; R-20 terms are attached only to steps that changed the next action.
public sealed class LiupeiTests
{
    private const string Table="selected/table.md";

    // The same synthetic table as `lg data seed liupei`: the help-index alias case of S-33.
    private static JsonObject AliasCase()=>JsonNode.Parse("""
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
      "budget": 3
    }
    """)!.AsObject();

    private static string Material(JsonNode? table)=>"# 帮助索引迁移\n\n说明文字。\n"+
        (table==null ? "" : "\n```liupei-graph\n"+table.ToJsonString()+"\n```\n");

    private static MethodFact Run(JsonNode? table)=>DependencyKernel.Run("m",Material(table));

    private static JsonObject Edit(Action<JsonObject> change)
    {
        var t=AliasCase();
        change(t);
        return t;
    }

    [Fact]
    public void S33_AliasCaseKeepsThePathAndListsWithdrawalAndRechecks()
    {
        var f=Run(AliasCase());
        Assert.Equal(("entered",(string?)null),(f.Route,f.Code));
        var c=Assert.Single(f.Candidates);
        Assert.Equal(("旧条目","别名表","L1"),(c.Factor,c.Via,c.Cut));
        Assert.Equal(["L2","L3"],c.Keep);
        Assert.Equal(2,c.Withdraw.Length);
        // R-19.6. The back edge from the goal to the intermediary first, then the protected item.
        Assert.Equal(2,f.Checks.Length);
        Assert.Contains("表中第 5 条",f.Checks[0]);
        Assert.Contains("旧正文不得出现",f.Checks[1]);
        Assert.Empty(f.Handed);
        Assert.Equal(DependencyKernel.Translation,f.Note);
        // R-20. Terms appear only on steps that changed the next action.
        Assert.All(f.Steps.Where(s=>s.Changed),s=>Assert.NotEmpty(s.Terms));
        Assert.Contains(f.Steps,s=>s.Rule=="R-19.3" && s.Changed && s.Terms.SequenceEqual(["忌神","元神"]));
        Assert.Contains(f.Steps,s=>s.Rule=="R-19.5" && s.Changed);
        Assert.Contains(f.Steps,s=>s.Rule=="R-19.6" && s.Terms.SequenceEqual(["回头克"]));
        // R-20. Evidence is used for the run but never leaves it.
        Assert.DoesNotContain("抢占",TestWire.Text(f));
    }

    [Fact]
    public void S33_SameTableGivesTheSameResult()
    {
        Assert.Equal(TestWire.Text(Run(AliasCase())),TestWire.Text(Run(AliasCase())));
    }

    [Fact]
    public void S33_IneffectiveIntermediaryIsDecidedByThePlainCriterion()
    {
        var f=Run(Edit(t=>t["links"]![2]!["state"]="ineffective"));
        Assert.Equal(("ordinary","DECIDED"),(f.Route,f.Code));
        Assert.Empty(f.Candidates);
        Assert.Empty(f.Checks);
        Assert.DoesNotContain(f.Steps,s=>s.Changed);
    }

    [Fact]
    public void S33_WithoutARemedyNothingIsGenerated()
    {
        var f=Run(Edit(t=>t.Remove("remedies")));
        Assert.Equal(("abstained","NO_REMEDY"),(f.Route,f.Code));
        Assert.Empty(f.Candidates);
        Assert.DoesNotContain(f.Steps,s=>s.Changed);
    }

    [Fact]
    public void S34_MissingSignalAndFormatAbstain()
    {
        Assert.Equal("MISSING_SIGNAL",Run(null).Code);
        Assert.Equal("FORMAT",DependencyKernel.Run("m",Material(AliasCase())+Material(AliasCase())).Code);
        Assert.Equal("MISSING_SIGNAL",Run(Edit(t=>t["links"]=new JsonArray(
            JsonNode.Parse("""{"from":"K","to":"G","effect":"helps","state":"effective"}""")))).Code);
        foreach (var bad in new Action<JsonObject>[] {
            t=>t["extra"]=1,
            t=>t["links"]![0]!["to"]="X",
            t=>t["links"]![0]!["effect"]="maybe",
            t=>t["factors"]![0]!["id"]="U",
            t=>t["factors"]![0]!["name"]=new string('长',81),
            t=>t["budget"]=-1,
            t=>t["remedies"]![0]!["via"]="K"})
        {
            var f=Run(Edit(bad));
            Assert.Equal(("abstained","FORMAT"),(f.Route,f.Code));
            Assert.Empty(f.Candidates);
        }
    }

    [Fact]
    public void S34_UnknownRelationStopsThatBranchAndNamesIt()
    {
        var f=Run(Edit(t=>t["links"]![1]!["state"]="unknown"));
        Assert.Equal(("abstained","UNKNOWN"),(f.Route,f.Code));
        Assert.Empty(f.Candidates);
        Assert.Contains("表中第 2 条",f.Steps[^1].Text);
    }

    [Fact]
    public void S34_ContradictionIsNeverNettedOut()
    {
        var f=Run(Edit(t=>t["links"]!.AsArray().Add(
            JsonNode.Parse("""{"from":"G","to":"U","effect":"hinders","state":"effective"}"""))));
        Assert.Equal(("abstained","UNKNOWN"),(f.Route,f.Code));
        Assert.Empty(f.Candidates);
    }

    [Fact]
    public void S34_SecondOrderCommonCauseIsMarkedButNotRepaired()
    {
        var f=Run(Edit(t=>
        {
            t["factors"]!.AsArray().Add(JsonNode.Parse("""{"id":"J","name":"缓存"}"""));
            t["factors"]!.AsArray().Add(JsonNode.Parse("""{"id":"C","name":"同步任务"}"""));
            var links=t["links"]!.AsArray();
            links.Clear();
            foreach (var l in new[] {
                """{"from":"N","to":"U","effect":"helps","state":"effective"}""",
                """{"from":"J","to":"U","effect":"hinders","state":"effective"}""",
                """{"from":"C","to":"N","effect":"hinders","state":"effective"}""",
                """{"from":"C","to":"J","effect":"helps","state":"effective"}"""}) links.Add(JsonNode.Parse(l));
        }));
        Assert.Equal("entered",f.Route);
        Assert.Empty(f.Candidates);
        var twin=Assert.Single(f.Steps,s=>s.Rule=="R-19.4");
        Assert.True(twin.Changed);
        Assert.Equal(["仇神"],twin.Terms);
        Assert.Contains("同步任务",twin.Text);
    }

    [Fact]
    public void S35_BudgetZeroAbstainsAndAShortBudgetHandsTheRestOver()
    {
        Assert.Equal("BUDGET",Run(Edit(t=>t["budget"]=0)).Code);
        var f=Run(Edit(t=>t["budget"]=1));
        Assert.Equal("entered",f.Route);
        Assert.Single(f.Checks);
        Assert.Single(f.Handed);
        Assert.Contains("交人",f.Steps.Single(s=>s.Rule=="R-19.6").Text);
    }

    private static void GrantTable(TestSession t,JsonNode? table)
    {
        File.WriteAllText(Path.Combine(t.Root,Table),Material(table));
        var select=t.Call("select",new {session=t.Id,root=t.Root,files=new[]{Table},target=(string?)null},true);
        var materials=select.GetProperty("sources").EnumerateArray().Select(row=>new
        {
            id=row.GetProperty("source").GetProperty("id").GetString(),
            parts=Enumerable.Range(0,row.GetProperty("parts").GetArrayLength()).ToArray()
        }).ToArray();
        t.Call("grant",new {session=t.Id,selection=select.GetProperty("selection").GetString(),materials,write=false,external=false},true);
    }

    private static Submission Liupei(TestSession t,string text="旧条目能不能直接删？",bool write=false)=>
        t.Request(text,write) with {Method=DependencyKernel.Id};

    [Fact]
    public async Task S33_OfflineRunPinsTheKernelAnswersReadOnlyAndWritesNothing()
    {
        await using var t=new TestSession();
        t.Editor("install"); t.Editor("enable");
        GrantTable(t,AliasCase());
        Assert.Equal("accepted",t.Call("submit",Liupei(t,write:false)).GetProperty("state").GetString());
        await t.Wait();
        var stamp=Assert.Single(t.Notes("accepted")).GetProperty("method");
        Assert.Equal(("liuyao_graph","1"),(stamp.GetProperty("kernel").GetString(),stamp.GetProperty("version").GetString()));
        var finding=t.Notes("toolResult").Single(n=>n.TryGetProperty("finding",out _)).GetProperty("finding");
        Assert.Equal("entered",finding.GetProperty("route").GetString());
        Assert.Equal("旧条目",finding.GetProperty("candidates")[0].GetProperty("factor").GetString());
        // R-20. The journal never holds the table's evidence text.
        Assert.DoesNotContain("抢占",t.History().GetRawText());
        var answer=Assert.Single(t.Notes("answer")).GetProperty("text").GetString()!;
        Assert.StartsWith("离线练习，结果由本机规则内核给出",answer);
        Assert.Contains("旧标题留作指向新页的别名",answer);
        Assert.Contains("未起卦、未装爻",answer);
        Assert.All(t.Notes("modelIntent"),n=>Assert.Equal("answer",n.GetProperty("options").GetProperty("stage").GetString()));
        Assert.Contains(t.Notes("modelIntent"),n=>n.GetProperty("options").GetProperty("tools").EnumerateArray()
            .Any(x=>x.GetString()==Contracts.Graph));
        Assert.Empty(t.Notes("plan"));
        Assert.Empty(t.Notes("issuing"));
        Assert.False(File.Exists(t.FilePath));
        // The stamp and the finding survive a cold reopen of the journal.
        await t.Restart(new PracticeModel());
        Assert.Equal("liuyao_graph",Assert.Single(t.Notes("accepted")).GetProperty("method").GetProperty("kernel").GetString());
        Assert.Single(t.Notes("toolResult"),n=>n.TryGetProperty("finding",out _));
    }

    [Fact]
    public async Task S33_PlainChatNeverOffersTheKernelTool()
    {
        await using var t=new TestSession();
        GrantTable(t,AliasCase());
        t.Send("旧条目能不能直接删？");
        await t.Wait();
        Assert.All(t.Notes("modelIntent"),n=>Assert.DoesNotContain(Contracts.Graph,
            n.GetProperty("options").GetProperty("tools").EnumerateArray().Select(x=>x.GetString())));
        Assert.DoesNotContain(t.Notes("toolResult"),n=>n.TryGetProperty("finding",out _));
        Assert.False(Assert.Single(t.Notes("accepted")).TryGetProperty("method",out _));
    }

    [Fact]
    public async Task S35_NoMaterialOrBothChoicesAreRefusedAndKeepTheDraft()
    {
        await using var t=new TestSession();
        // D-40. Without a table, 六辔 guides the user instead of refusing submission.
        Assert.Equal("accepted",t.Call("submit",Liupei(t)).GetProperty("state").GetString());
        await t.Wait();
        Assert.Contains("依赖表",Assert.Single(t.Notes("answer")).GetProperty("text").GetString()!);
        GrantTable(t,AliasCase());
        var list=t.Call("skills",new {session=t.Id});
        var skill=list.GetProperty("skills")[0];
        var both=Liupei(t) with {Skill=new(skill.GetProperty("id").GetString()!,skill.GetProperty("digest").GetString()!,
            list.GetProperty("catalog").GetString()!)};
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("submit",both)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("submit",Liupei(t) with {Method="other"})).Code);
        Assert.Single(t.Notes("accepted"));
        Assert.Equal("旧条目能不能直接删？",t.Snapshot().GetProperty("draft").GetString());
    }

    // D-40. Switching agent to 六辔 Agent persists on the session, analyzes text attachments or inline
    // liupei-graph blocks deterministically, and allows normal conversation without a table.
    [Fact]
    public async Task D40_LiupeiAgentAnalyzesAttachmentAndInlineGraphWithoutMaterialGrant()
    {
        await using var t=new TestSession();
        Assert.Equal("longe",t.Snapshot().GetProperty("agent").GetString());
        t.Call("organize",new {session=t.Id,expected=t.Seq,action="agent",text="liupei"});
        Assert.Equal("liupei",t.Snapshot().GetProperty("agent").GetString());
        var bytes=Wire.Utf8.GetBytes(Material(AliasCase()));
        var aid=Wire.Id();
        var draft=t.Call("attach",new {session=t.Id,id=aid,version=t.Snapshot().GetProperty("draftVersion").GetInt64(),
            name="alias.md",type="text/plain",size=bytes.Length,offset=0,data=Convert.ToBase64String(bytes)});
        t.Call("draft",new {session=t.Id,version=draft.GetProperty("draftVersion").GetInt64(),text="请分析这份依赖表"});
        var snap=t.Snapshot();
        var req=new Submission(t.Id,Wire.Id(),snap.GetProperty("seq").GetInt64(),snap.GetProperty("draftVersion").GetInt64(),
            snap.GetProperty("revision").GetString()!,snap.GetProperty("model").GetString()!,"请分析这份依赖表",Attachments:[aid]);
        Assert.Equal("accepted",t.Call("submit",req).GetProperty("state").GetString());
        await t.Wait();
        var finding=t.Notes("toolResult").Single(n=>n.TryGetProperty("finding",out _)).GetProperty("finding");
        Assert.Equal("entered",finding.GetProperty("route").GetString());
        Assert.Equal("旧条目",finding.GetProperty("candidates")[0].GetProperty("factor").GetString());
        // Tutorial auto-bind (D-40): creating with Exercise=true binds readable practice files immediately.
        var ex=Wire.Id();
        t.Call("create",new {session=ex,tutorial=true,exercise=true});
        var exSnap=t.Call("snapshot",new {session=ex});
        Assert.True(exSnap.GetProperty("bound").GetBoolean());
        Assert.Equal(2,exSnap.GetProperty("sources").GetArrayLength());
    }

    [Fact]
    public async Task S35_SameRequestWithAndWithoutTheKernelIsAConflict()
    {
        await using var t=new TestSession();
        GrantTable(t,AliasCase());
        var plain=t.Send("旧条目能不能直接删？");
        await t.Wait();
        Assert.Equal("CONFLICT",Assert.Throws<DeskError>(()=>t.Call("submit",plain with {Method=DependencyKernel.Id})).Code);
        Assert.Single(t.Notes("accepted"));
    }

    private sealed class Gated : IModel
    {
        internal readonly TaskCompletionSource Asked=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModelProfile Profile { get; }=new("practice","会议室（离线练习）","本机",false,262144,16384,true,240*1024);
        public async Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Asked.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new("",[new("graph-0",Contracts.Graph,TestWire.Text(new Contracts.ReadArgs(turn.Sources[0].Id)))],new(1,1));
        }
    }

    [Fact]
    public async Task S35_RevocationBeforeTheKernelMeansItNeverRuns()
    {
        var model=new Gated();
        await using var t=new TestSession([model]);
        GrantTable(t,AliasCase());
        t.Call("submit",Liupei(t));
        await model.Asked.Task.WaitAsync(TimeSpan.FromSeconds(4));
        t.Call("revoke",new {session=t.Id},true);
        model.Release.SetResult();
        var state=await t.Wait();
        Assert.Equal("stopped",state.GetProperty("phase").GetString());
        Assert.DoesNotContain(t.Notes("toolResult"),n=>n.TryGetProperty("finding",out _));
        Assert.Empty(t.Notes("answer"));
    }

    [Fact]
    public void S33_OnlineWiresSerializeAnalyzeDependenciesSchema()
    {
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
        var turn=new Turn(Wire.Id(),Wire.Id(),"1/1/"+Wire.Id(),Stage.Answer,"旧条目能不能直接删？",
            [new("system","policy"),new("user","旧条目能不能直接删？")],
            [new(Wire.Id(),"table.md",new string('a',64),false,false)],null,
            [Contracts.Read,Contracts.Graph],Method:DependencyKernel.Stamp);

        using var go=JsonDocument.Parse(GoModel.Serialize(GoClient.First,turn,1024));
        Assert.Contains(go.RootElement.GetProperty("tools").EnumerateArray(),
            x=>x.GetProperty("function").GetProperty("name").GetString()==Contracts.Graph &&
               x.GetProperty("function").GetProperty("parameters").GetProperty("properties").TryGetProperty("materialId",out _));

        using var chat=JsonDocument.Parse(ChatCompletionsWire.Serialize(RouteCall(s,"openai","o3"),turn));
        Assert.Contains(chat.RootElement.GetProperty("tools").EnumerateArray(),
            x=>x.GetProperty("function").GetProperty("name").GetString()==Contracts.Graph &&
               x.GetProperty("function").GetProperty("parameters").GetProperty("properties").TryGetProperty("materialId",out _));

        using var messages=JsonDocument.Parse(AnthropicMessagesWire.Serialize(RouteCall(s,"deepseek","deepseek-flash"),turn));
        Assert.Contains(messages.RootElement.GetProperty("tools").EnumerateArray(),
            x=>x.GetProperty("name").GetString()==Contracts.Graph &&
               x.GetProperty("input_schema").GetProperty("properties").TryGetProperty("materialId",out _));
    }

    [Fact]
    public void S33_DuplicateNamesAndTableOrderAndDedupedUnknownsFollowR19()
    {
        // Two distinct factors share a display name; only K1 has a remedy. K2 must not light up or add back-edges.
        var dup=JsonNode.Parse("""
        {
          "goal": {"id": "U", "name": "目标"},
          "factors": [
            {"id": "K1", "name": "同名项"},
            {"id": "K2", "name": "同名项"},
            {"id": "G", "name": "中介"}
          ],
          "links": [
            {"from": "K1", "to": "U", "effect": "hinders", "state": "effective"},
            {"from": "K1", "to": "G", "effect": "helps", "state": "effective"},
            {"from": "K2", "to": "U", "effect": "hinders", "state": "effective"},
            {"from": "K2", "to": "G", "effect": "helps", "state": "effective"},
            {"from": "G", "to": "U", "effect": "helps", "state": "effective"},
            {"from": "U", "to": "K2", "effect": "unknown", "state": "unknown"},
            {"from": "G", "to": "K1", "effect": "unknown", "state": "unknown"},
            {"from": "U", "to": "K1", "effect": "unknown", "state": "unknown"}
          ],
          "remedies": [{"factor": "K1", "via": "G", "action": "仅处理一号"}],
          "budget": 1
        }
        """)!.AsObject();
        var f=Run(dup);
        Assert.Equal("entered",f.Route);
        Assert.Single(f.Candidates);
        var dualSteps=f.Steps.Where(s=>s.Rule=="R-19.3").ToArray();
        Assert.Equal(2,dualSteps.Length);
        Assert.True(dualSteps[0].Changed);
        Assert.False(dualSteps[1].Changed);
        // R-19.6. Back-edges follow table row order: row 7 (G->K1) precedes row 8 (U->K1), and K2's row 6 is excluded.
        Assert.Contains("表中第 7 条",Assert.Single(f.Checks));
        Assert.Contains("表中第 8 条",Assert.Single(f.Handed));
        Assert.DoesNotContain("表中第 6 条",TestWire.Text(f));

        // Two branches sharing the same unknown direct edge report that edge once, not twice.
        var sharedUnknown=JsonNode.Parse("""
        {
          "goal": {"id": "U", "name": "目标"},
          "factors": [
            {"id": "K", "name": "旧条目"},
            {"id": "G1", "name": "中介一"},
            {"id": "G2", "name": "中介二"}
          ],
          "links": [
            {"from": "K", "to": "U", "effect": "unknown", "state": "unknown"},
            {"from": "K", "to": "G1", "effect": "helps", "state": "effective"},
            {"from": "G1", "to": "U", "effect": "helps", "state": "effective"},
            {"from": "K", "to": "G2", "effect": "helps", "state": "effective"},
            {"from": "G2", "to": "U", "effect": "helps", "state": "effective"}
          ],
          "budget": 2
        }
        """)!.AsObject();
        var u=Run(sharedUnknown);
        Assert.Equal(("abstained","UNKNOWN"),(u.Route,u.Code));
        var posture=u.Steps.Single(s=>s.Terms.Contains("论势")).Text;
        Assert.Equal(1,posture.Split("表中第 1 条").Length-1);
    }

    private sealed class ExternalRelay : IModel
    {
        public ModelProfile Profile { get; }=new("external-test","在线测试模型","example.invalid",true,65536,4096,true,48*1024);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            var outputs=turn.Messages.Where(l=>l.Role=="tool").ToArray();
            if (outputs.Length==0)
                return Task.FromResult(new Completion("",[new("g0",Contracts.Graph,
                    TestWire.Text(new Contracts.ReadArgs(turn.Sources.First(s=>!s.Instruction).Id)))],new(10,5)));
            var fact=JsonSerializer.Deserialize<MethodFact>(outputs[0].Content,TestWire.Json)!;
            return Task.FromResult(new Completion("结论："+fact.Candidates[0].Action,[],new(20,10)));
        }
    }

    [Fact]
    public async Task S33_S35_WriteCheckedStaysReadOnlyInstructionOnlyRefusedAndJournalExportsCleanly()
    {
        var external=new ExternalRelay();
        await using var t=new TestSession([new PracticeModel(),external]);
        t.Editor("install"); t.Editor("enable");
        File.WriteAllText(Path.Combine(t.Root,"AGENTS.md"),"# 说明\n");
        var onlyInstr=t.Call("select",new {session=t.Id,root=t.Root,files=Array.Empty<string>(),discover=true,target=(string?)null},true);
        var instrMats=onlyInstr.GetProperty("sources").EnumerateArray().Select(row=>new
        {
            id=row.GetProperty("source").GetProperty("id").GetString(),
            parts=Enumerable.Range(0,row.GetProperty("parts").GetArrayLength()).ToArray()
        }).ToArray();
        t.Call("grant",new {session=t.Id,selection=onlyInstr.GetProperty("selection").GetString(),materials=instrMats,write=false,external=false},true);
        // D-40. Instruction-only selection without a dependency table guides instead of refusing.
        Assert.Equal("accepted",t.Call("submit",Liupei(t)).GetProperty("state").GetString());
        await t.Wait();
        Assert.Contains("依赖表",Assert.Single(t.Notes("answer")).GetProperty("text").GetString()!);

        // R-18. Even with an online model, enabled editor, target document and write=true, 六辔 stays read-only.
        t.Route(external.Profile.Id,[],true);
        File.WriteAllText(Path.Combine(t.Root,Table),Material(AliasCase()));
        var withTarget=t.Call("select",new {session=t.Id,root=t.Root,files=new[]{Table},discover=true,target="docs/out.md"},true);
        var allMats=withTarget.GetProperty("sources").EnumerateArray().Select(row=>new
        {
            id=row.GetProperty("source").GetProperty("id").GetString(),
            parts=Enumerable.Range(0,row.GetProperty("parts").GetArrayLength()).ToArray()
        }).ToArray();
        t.Call("grant",new {session=t.Id,selection=withTarget.GetProperty("selection").GetString(),materials=allMats,write=true,external=true},true);
        // Snapshot toolSchemas exposes analyze_dependencies for trajectory inspection.
        Assert.Contains(t.Snapshot().GetProperty("toolSchemas").EnumerateArray(),
            x=>x.GetProperty("function").GetProperty("name").GetString()==Contracts.Graph);
        Assert.Equal("accepted",t.Call("submit",Liupei(t,write:true)).GetProperty("state").GetString());
        await t.Wait();
        Assert.All(t.Notes("modelIntent"),n=>
        {
            Assert.Equal("answer",n.GetProperty("options").GetProperty("stage").GetString());
            Assert.DoesNotContain(Contracts.Propose,n.GetProperty("options").GetProperty("tools").EnumerateArray().Select(x=>x.GetString()));
        });
        Assert.Equal("liuyao_graph",Assert.Single(t.Notes("tool")).GetProperty("method").GetProperty("kernel").GetString());
        Assert.Empty(t.Notes("plan"));
        Assert.Empty(t.Notes("issuing"));
        Assert.False(File.Exists(Path.Combine(t.Root,"docs/out.md")));
        var exported=AgentDesk.Export(t.Store,t.App.Identity)!;
        Assert.Contains("liuyao_graph",exported);
        Assert.Contains("旧条目",exported);
        Assert.DoesNotContain("抢占",exported);
    }
}
