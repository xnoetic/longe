using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// F-11, batch 1A. The plain-language loading loop of 六辔 Agent, driven by a scripted model. Since step 1 of
// the third version (#418) a bound project runs the verdict table instead (LiupeiGateTests), so what is left
// here is the loop of a session without a project: S-66 triage, a semantic skill beside it, and D-87.
public sealed class LiupeiLoadingTests
{
    private const string Rules="docs/rooms.md";
    private const string RulesText="# 会议室规则\n两场会议之间最少留空 10 分钟。\n上一场结束后，下一场可适当延迟开始。\n";

    // Drafting rounds follow the script. A round whose instruction is the cold-read policy is the host's
    // zero-history round and is answered by Cold.
    private sealed class Script(params Func<Turn,Completion>[] steps) : IModel
    {
        private int at;
        internal Func<Turn,string> Cold=_=>"成立";
        internal readonly List<Turn> Seen=[];
        internal readonly List<Turn> ColdSeen=[];
        public ModelProfile Profile { get; init; }=new("helper","六辔模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            if (turn.Messages[0].Content==Contracts.ColdReadPolicy)
            {
                ColdSeen.Add(turn);
                return Task.FromResult(new Completion(Cold(turn),[],new(1,1)));
            }
            Seen.Add(turn);
            return Task.FromResult(at<steps.Length ? steps[at++](turn) : new Completion("没有更多步骤",[],new(1,1)));
        }
    }

    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(1,1));
    private static Func<Turn,Completion> Use(params (string Id,string Name,object Args)[] calls)=>_=>new("",
        calls.Select(c=>new ToolCall(c.Id,c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),new(1,1));
    private static (string,string,object) Read(string id,string path=Rules)=>(id,ProjectTools.ReadFile,new {path});
    private static (string,string,object) Stage(string id,object args)=>(id,Contracts.Snapshot,args);

    private static readonly object[] Factors=[new {id="gap",name="最小间隔"},new {id="late",name="延迟开始"}];
    private static object Relation(string id,string from="gap",string claim="最小间隔挡着十点零九分开下一场",
        object? expect=null,string[]? quotes=null)=>new {id,from,to="goal",effect="hinders",claim,expect,quotes};
    private static object Card(int budget=5,string[]? readings=null)=>new
    {
        goal="说清十点零九分能不能开下一场",target=Rules,scope=new[]{"只读 docs"},acceptance=new[]{"给出能或不能"},
        protect=new[]{"不改规则文件"},budget,readings
    };
    private static string LastTool(Turn turn)=>turn.Messages.Last(m=>m.Role=="tool").Content;

    private sealed class Room : IAsyncDisposable
    {
        internal readonly TestSession T;
        internal readonly string Folder;
        internal Room(IModel model,string mode="ask",bool bind=true)
        {
            T=new([new PracticeModel(),model]);
            Folder=Path.Combine(T.Root,"work");
            Directory.CreateDirectory(Path.Combine(Folder,"docs"));
            File.WriteAllText(At(Rules),RulesText);
            File.WriteAllText(At("docs/AGENTS.md"),"只读。\n");
            T.Id=Wire.Id();
            T.Call("create",new {session=T.Id});
            if (bind) T.Call("project",new {session=T.Id,expected=T.Seq,root=Folder},true);
            T.Route("helper",[]);
            if (mode!="ask") T.Call("access",new {session=T.Id,expected=T.Seq,mode},true);
            T.Call("organize",new {session=T.Id,expected=T.Seq,action="agent",text="liupei"});
        }
        internal string At(string name)=>Path.Combine(Folder,name);
        internal IEnumerable<JsonElement> Records(string kind)=>T.History().EnumerateArray().Select(x=>x.GetProperty("item"))
            .Where(e=>e.TryGetProperty("liupei",out var l) && l.GetProperty("kind").GetString()==kind).Select(e=>e.GetProperty("liupei"));
        internal string[] Tools=>T.Notes("modelIntent").SelectMany(n=>n.GetProperty("options").GetProperty("tools").EnumerateArray())
            .Select(x=>x.GetString()!).Distinct().ToArray();
        internal JsonElement Decide(JsonElement review,bool approve,string? revise=null)=>T.Call("decide",
            new {session=T.Id,task=T.Current,decision=review.GetProperty("decision").GetString(),approve,revise},true);
        // The card handed in after a return replaces the one decided on.
        internal async Task<JsonElement> Card(string? after=null)
        {
            var card=await T.Wait("covenant");
            while (card.GetProperty("decision").GetString()==after) card=await T.Wait("covenant");
            return card;
        }
        internal async Task<JsonElement> Asking()
        {
            for (int i=0;i<2000;i++)
            {
                var state=T.Snapshot();
                if (state.TryGetProperty("ask",out var ask)) return ask;
                Assert.True(state.GetProperty("busy").GetBoolean(),state.GetRawText());
                await Task.Delay(5);
            }
            throw new TimeoutException();
        }
        internal JsonElement Answer(JsonElement ask,params int[] choices)=>T.Call("answer",
            new {session=T.Id,task=T.Current,decision=ask.GetProperty("decision").GetString(),
                answers=choices.Select(c=>new {choices=new[]{c}}).ToArray()});
        public ValueTask DisposeAsync()=>T.DisposeAsync();
    }

    [Theory]
    [InlineData("这只股票要不要加仓？","投资")]
    [InlineData("我发烧三天了该吃什么药","医疗")]
    [InlineData("这个人值不值得信任，性格怎么样","人物评定")]
    public async Task S66_TheSevenTopicsAreRefusedBeforeAnyModelCall(string question,string topic)
    {
        var model=new Script(Say("不该被调用"));
        await using var r=new Room(model,bind:false);
        r.T.Send(question);
        var end=await r.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        var answer=Assert.Single(r.T.Notes("answer"));
        Assert.Equal("NON_ENTRY_DOMAIN",answer.GetProperty("code").GetString());
        Assert.Contains(topic,answer.GetProperty("text").GetString());
        Assert.Equal("nonEntry",answer.GetProperty("liupei").GetProperty("triage").GetString());
        Assert.Empty(model.Seen);
        Assert.Empty(r.T.Notes("modelIntent"));
        // No step was taken and nothing was staged.
        Assert.Empty(r.T.Notes("tool"));
        Assert.Empty(r.Records("snapshot"));
    }

    [Fact]
    public async Task S67_ASemanticSkillWorksBesideTheLiupeiAgentAndAddsNoTool()
    {
        var model=new Script(Say("先问清目标：你想定的是间隔还是延迟？"));
        await using var r=new Room(model,"full",bind:false);
        var list=r.T.Call("skills",new {session=r.T.Id});
        var skill=list.GetProperty("skills").EnumerateArray().Single(s=>s.GetProperty("id").GetString()=="longe-define-requirements");
        var request=r.T.Request("帮我定一下会议室规则的需求") with {Skill=new("longe-define-requirements",
            skill.GetProperty("digest").GetString()!,list.GetProperty("catalog").GetString()!)};
        Assert.Equal("accepted",r.T.Call("submit",request).GetProperty("state").GetString());
        await r.T.Wait();
        var accepted=Assert.Single(r.T.Notes("accepted"));
        Assert.Equal("longe-define-requirements",accepted.GetProperty("skill").GetProperty("id").GetString());
        Assert.Equal("liupei",accepted.GetProperty("executor").GetString());
        var turn=Assert.Single(model.Seen);
        Assert.Contains("语义技能只决定追问和草案的格式",turn.Messages[0].Content);
        Assert.Contains("# 定需求",turn.Messages[0].Content);
        Assert.Equal([Contracts.Snapshot,Dialogue.Todo,Dialogue.Ask],turn.Tools);
    }

    // R-27, D-87. The to-do list may be updated beside a question here as well, and both calls get their own answer.
    [Fact]
    public async Task D87_TodoAndQuestionShareOneStepWhileLoading()
    {
        var model=new Script(
            Use(("todo",Dialogue.Todo,new {items=new[]{new {text="核对规则",status="in_progress"}}}),
                ("ask",Dialogue.Ask,new {questions=new[]{new {question="看哪一条？",options=new[]{new {label="甲"},new {label="乙"}}}}})),
            Say("按乙来看。"));
        await using var r=new Room(model,bind:false);
        r.T.Send("10:09 能不能订会议室？");
        r.Answer(await r.Asking(),1);
        Assert.Equal("completed",(await r.T.Wait()).GetProperty("phase").GetString());
        var said=model.Seen[1].Messages.Where(m=>m.Role=="tool").ToDictionary(m=>m.Correlation!,m=>m.Content);
        Assert.Equal("待办 0/1",said["todo"]);
        Assert.Contains("乙",said["ask"]);
    }
}
