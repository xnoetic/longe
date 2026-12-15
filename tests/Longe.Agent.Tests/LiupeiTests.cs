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
        Assert.DoesNotContain("抢占",Wire.Text(f));
    }

    [Fact]
    public void S33_SameTableGivesTheSameResult()
    {
        Assert.Equal(Wire.Text(Run(AliasCase())),Wire.Text(Run(AliasCase())));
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
        Assert.Equal("NO_TABLE",Assert.Throws<DeskError>(()=>t.Call("submit",Liupei(t))).Code);
        GrantTable(t,AliasCase());
        var list=t.Call("skills",new {session=t.Id});
        var skill=list.GetProperty("skills")[0];
        var both=Liupei(t) with {Skill=new(skill.GetProperty("id").GetString()!,skill.GetProperty("digest").GetString()!,
            list.GetProperty("catalog").GetString()!)};
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("submit",both)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("submit",Liupei(t) with {Method="other"})).Code);
        Assert.Empty(t.Notes("accepted"));
        Assert.Equal("旧条目能不能直接删？",t.Snapshot().GetProperty("draft").GetString());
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
            return new("",[new("graph-0",Contracts.Graph,Wire.Text(new Contracts.ReadArgs(turn.Sources[0].Id)))],new(1,1));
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
}
