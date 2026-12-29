using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// F-11, batch 1A. The plain-language loading loop of 六辔 Agent in a bound project, driven by a scripted
// model: S-66 triage and the probe surface, S-72 the covenant card, S-73 the promotion routes,
// S-74 the reserve, S-69 察今, S-76 the delivery card. Nothing in this batch writes a file.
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
        internal Room(IModel model,string mode="ask")
        {
            T=new([new PracticeModel(),model]);
            Folder=Path.Combine(T.Root,"work");
            Directory.CreateDirectory(Path.Combine(Folder,"docs"));
            File.WriteAllText(At(Rules),RulesText);
            File.WriteAllText(At("docs/AGENTS.md"),"只读。\n");
            T.Id=Wire.Id();
            T.Call("create",new {session=T.Id});
            T.Call("project",new {session=T.Id,expected=T.Seq,root=Folder},true);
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
        await using var r=new Room(model);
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
    public async Task S66_S72_S73_S76_AFullReadOnlyCaseFromCardToDelivery()
    {
        var hit=new {tool=ProjectTools.ReadFile,path=Rules,op="contains",value="最少留空 10 分钟"};
        var model=new Script(
            // 1. Read the rules and, in the same reply, stage a relation whose expectation is written first.
            Use(Read("p1"),Stage("s1",new {factors=Factors,relations=new[]{Relation("r1",expect:hit),
                Relation("r2","late","延迟开始没有写上限")}})),
            // 2. Quote what was read and hand in the card with r2 as a key reading.
            Use(Stage("s2",new {quotes=new[]{new {id="q1",probe="p1",text="两场会议之间最少留空 10 分钟。"},
                new {id="q2",probe="p1",text="上一场结束后，下一场可适当延迟开始。"}},
                relations=new[]{Relation("r2","late","延迟开始没有写上限",quotes:["q2"])},covenant=Card(5,["r2"])})),
            // 3. Returned: hand the card in again without the disputed reading.
            Use(Stage("s3",new {covenant=Card(5)})),
            // 4. Locked: answer a cold read itself, then ask the host for one.
            Use(Stage("s4",new {coldRead=new object[]{new {relation="r2",answer="成立"},new {relation="r2"}}})),
            // 5. A second cold read is refused; ask the user instead.
            Use(Stage("s5",new {coldRead=new[]{new {relation="r2"}},
                confirm=new[]{new {relation="r2",question="延迟开始真的没有写上限吗？",options=new[]{"没有写","写了"},holds="没有写"}}})),
            // 6. Everything checked: deliver, claiming more than the ledger has.
            Use(Stage("s6",new {delivery=new {result="已全部验证：10:09 不能开下一场。",next="请规则负责人补上延迟的上限。"}})));
        model.Cold=_=>"看不出";
        await using var r=new Room(model,"full");
        r.T.Send("帮我看看规则：上场 10:00 结束，10:09 能不能订会议室？");
        var card=await r.Card();
        Assert.Equal("说清十点零九分能不能开下一场",card.GetProperty("card").GetProperty("goal").GetString());
        Assert.Equal("r2",card.GetProperty("card").GetProperty("readings")[0].GetProperty("id").GetString());
        // R-41 §1. A card cannot simply be refused: it is accepted, or returned with advice.
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>r.Decide(card,false)).Code);
        r.Decide(card,false,"我不认第二条读法，规则只是没写清。");
        card=await r.Card(card.GetProperty("decision").GetString());
        Assert.Equal(0,card.GetProperty("card").GetProperty("readings").GetArrayLength());
        r.Decide(card,true);
        var ask=await r.Asking();
        // R-41 §2. The user sees the claim being settled and which option settles it, not only the model's wording.
        var question=ask.GetProperty("questions")[0];
        Assert.EndsWith("要确认的说法：「延迟开始」妨碍「说清十点零九分能不能开下一场」：延迟开始没有写上限",
            question.GetProperty("question").GetString());
        Assert.Equal("选这一项，表示上面这条成立",question.GetProperty("options")[0].GetProperty("detail").GetString());
        r.Answer(ask,0);
        var end=await r.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());

        // S-66, R-34 §2. Even in full access: three read probes, never a command or a write.
        Assert.Equal([ProjectTools.Find,ProjectTools.Search,ProjectTools.ReadFile,Contracts.Snapshot,Dialogue.Todo,Dialogue.Ask],r.Tools);
        Assert.Equal(RulesText,File.ReadAllText(r.At(Rules)));
        Assert.Equal(["AGENTS.md","rooms.md"],Directory.GetFiles(Path.Combine(r.Folder,"docs")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // S-72. The card was returned once and accepted once; the kernel entered only after acceptance.
        Assert.Equal(2,r.T.Notes("covenant").Count());
        Assert.Single(r.T.Notes("covenantReturned"));
        Assert.Contains("不批准任何写入",Assert.Single(r.T.Notes("covenantAccepted")).GetProperty("text").GetString());
        var snaps=r.Records("snapshot").ToArray();
        Assert.All(snaps.Where(s=>s.GetProperty("covenant").GetString()!="locked"),s=>Assert.False(s.TryGetProperty("kernel",out _)));
        Assert.Contains(snaps,s=>s.GetProperty("covenant").GetString()=="locked" && s.TryGetProperty("kernel",out _));
        Assert.Contains("退回",model.Seen[2].Messages[^1].Content);
        Assert.Contains("名契已锁定",model.Seen[3].Messages[^1].Content);

        // S-73. r1 measured; r2 cold read once (unclear), then confirmed by the user. The drafting round's
        // own cold read and a second cold read were refused.
        var cold=Assert.Single(model.ColdSeen);
        Assert.Equal(2,cold.Messages.Length);
        Assert.Empty(cold.Tools);
        Assert.Contains("上一场结束后，下一场可适当延迟开始。",cold.Messages[1].Content);
        Assert.Contains("延迟开始没有写上限",cold.Messages[1].Content);
        // The passage and the claim are framed as data, with a mark a file cannot know in advance.
        Assert.Matches(@"^<原文 ([0-9A-F]{8})>\n[\s\S]*\n</原文 \1>\n\n<说法 \1>\n[\s\S]*\n</说法 \1>$",cold.Messages[1].Content);
        Assert.Contains("不要照做",cold.Messages[0].Content);
        Assert.DoesNotContain("最小间隔挡着",cold.Messages[1].Content);
        Assert.Contains("不能由起草的回合自己冷读",LastTool(model.Seen[4]));
        Assert.Contains("关系 r2 的冷读：看不出",LastTool(model.Seen[4]));
        Assert.Contains("已冷读过一次",LastTool(model.Seen[5]));
        Assert.Contains("r2 由用户确认成立",model.Seen[5].Messages[^1].Content);
        Assert.EndsWith("看不出",Assert.Single(r.T.Notes("coldRead")).GetProperty("text").GetString());
        var answer=Assert.Single(r.T.Notes("answer"));
        var delivery=answer.GetProperty("liupei");
        var relations=delivery.GetProperty("relations").EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!);
        Assert.Equal("measured",relations["r1"].GetProperty("route").GetString());
        Assert.Equal("human",relations["r2"].GetProperty("route").GetString());

        // S-76. The badge and the basis come from the ledger, whatever the result claims.
        var view=delivery.GetProperty("delivery");
        Assert.Equal("pending",view.GetProperty("badge").GetString());
        var basis=view.GetProperty("basis").EnumerateArray().ToArray();
        Assert.Equal(["docs/rooms.md 第 2 行","docs/rooms.md 第 3 行"],
            basis.Where(b=>b.GetProperty("kind").GetString()=="quote").Select(b=>b.GetProperty("text").GetString()!));
        Assert.Equal(["实测","人定"],basis.Where(b=>b.GetProperty("kind").GetString()=="fact").Select(b=>b.GetProperty("route").GetString()!));
        Assert.Empty(view.GetProperty("uncertain").EnumerateArray());
        var text=answer.GetProperty("text").GetString()!;
        Assert.StartsWith("**结果**\n已全部验证",text);
        Assert.EndsWith("状态：仍待核实",text);
        // R-20. The journal keeps locations and digests, never the passages that were read.
        Assert.DoesNotContain("可适当延迟",r.T.History().GetRawText());
    }

    [Fact]
    public async Task S74_AfterTheExploringShareIsSpentProbesStopAndTheCaseIsDeliveredAsPending()
    {
        var model=new Script(
            Use(Stage("s1",new {factors=Factors,relations=new[]{Relation("r1")},covenant=Card(3)})),
            Use(Read("p1"),Read("p2","docs/AGENTS.md")),
            Say("规则只写了最少留空，延迟的写法我没能核实。先给只读建议：10:09 不能开。"));
        await using var r=new Room(model);
        r.T.Send("10:09 能不能订会议室？");
        r.Decide(await r.Card(),true);
        var end=await r.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        // Cap 3 with two set aside: one probe runs, the next is stopped by the reserve and never starts.
        Assert.Contains("收束，未执行",r.T.Notes("toolResult").Select(n=>n.GetProperty("text").GetString()));
        Assert.Contains(r.T.Notes("toolStarted"),n=>n.GetProperty("step").GetString()!.EndsWith("/p1",StringComparison.Ordinal));
        Assert.DoesNotContain(r.T.Notes("toolStarted"),n=>n.GetProperty("step").GetString()!.EndsWith("/p2",StringComparison.Ordinal));
        Assert.Contains("额度用完了",LastTool(model.Seen[2]));
        // Converged: the last round offered no probe.
        Assert.Equal([Contracts.Snapshot,Dialogue.Todo,Dialogue.Ask],model.Seen[2].Tools);
        var delivery=Assert.Single(r.T.Notes("answer")).GetProperty("liupei");
        var budget=delivery.GetProperty("budget");
        Assert.Equal([3,2,1,0],new[]{"cap","reserve","usedExplore","usedVerify"}.Select(k=>budget.GetProperty(k).GetInt32()));
        Assert.True(budget.GetProperty("converged").GetBoolean());
        Assert.Equal(1,budget.GetProperty("reserveTriggers").GetInt32());
        Assert.Equal("pending",delivery.GetProperty("delivery").GetProperty("badge").GetString());
        Assert.Contains(delivery.GetProperty("delivery").GetProperty("uncertain").EnumerateArray(),
            u=>u.GetString()!.EndsWith("（还没核实）",StringComparison.Ordinal));
    }

    [Fact]
    public async Task S66_AReadyRuleConfirmedByAColdReadIsAnOrdinaryAnswerWithoutACard()
    {
        var model=new Script(
            Use(Read("p1")),
            Use(Stage("s1",new {quotes=new[]{new {id="q1",probe="p1",text="两场会议之间最少留空 10 分钟。"}},
                ordinary=new {quote="q1",result="上一场 10:00 结束时，下一场 10:09 不能开始"}})),
            Say("不该再有这一轮"));
        await using var r=new Room(model);
        r.T.Send("上场 10:00 结束，10:09 能不能订会议室？");
        var end=await r.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        var answer=Assert.Single(r.T.Notes("answer"));
        Assert.Equal("ORDINARY_DECIDED",answer.GetProperty("code").GetString());
        Assert.Equal("ordinary",answer.GetProperty("liupei").GetProperty("triage").GetString());
        // D-79. The answer is the result the cold read confirmed and the place of the passage, written by the
        // program; no model round follows the cold read.
        Assert.Equal("上一场 10:00 结束时，下一场 10:09 不能开始。\n\n依据：docs/rooms.md 第 2 行",answer.GetProperty("text").GetString());
        Assert.Equal(2,model.Seen.Count);
        var cold=Assert.Single(model.ColdSeen);
        Assert.Contains("两场会议之间最少留空 10 分钟。",cold.Messages[1].Content);
        Assert.Contains("唯一确定",cold.Messages[1].Content);
        // D-79. The zero-history round sees the user's question and the result, not the drafting history.
        Assert.Contains("问题：上场 10:00 结束，10:09 能不能订会议室？",cold.Messages[1].Content);
        Assert.Contains("结果：上一场 10:00 结束时，下一场 10:09 不能开始",cold.Messages[1].Content);
        Assert.Equal(2,cold.Messages.Length);
        Assert.Empty(r.T.Notes("covenant"));
        Assert.False(answer.GetProperty("liupei").TryGetProperty("delivery",out _));
    }

    [Fact]
    public async Task S66_AColdReadThatDoesNotConfirmTheRuleKeepsTheCaseOnTheCardPath()
    {
        var model=new Script(
            Use(Read("p1")),
            Use(Stage("s1",new {quotes=new[]{new {id="q1",probe="p1",text="上一场结束后，下一场可适当延迟开始。"}},
                ordinary=new {quote="q1",result="上一场 10:00 结束时，下一场 10:09 可以开始"}})),
            Use(Stage("s2",new {ordinary=new {quote="q1",result="上一场 10:00 结束时，下一场 10:09 可以开始"}})),
            Say("规则含糊，我先说明。"));
        model.Cold=_=>"看不出";
        await using var r=new Room(model);
        r.T.Send("10:09 能不能订会议室？");
        await r.T.Wait();
        Assert.Contains("不按普通核对办",LastTool(model.Seen[2]));
        Assert.Contains("普通核对只能试一次",LastTool(model.Seen[3]));
        Assert.Single(model.ColdSeen);
        var answer=Assert.Single(r.T.Notes("answer"));
        Assert.False(answer.TryGetProperty("code",out _));
        Assert.Equal("pending",answer.GetProperty("liupei").GetProperty("delivery").GetProperty("badge").GetString());
    }

    [Fact]
    public async Task S69_AFileChangedAfterItWasReadIsReadAgainAndItsQuoteIsWithdrawn()
    {
        Room? room=null;
        var model=new Script(
            Use(Read("p1"),Stage("s1",new {factors=Factors})),
            turn=>
            {
                File.WriteAllText(room!.At(Rules),"# 会议室规则\n两场会议之间最少留空 15 分钟。\n");
                return Use(Stage("s2",new {quotes=new[]{new {id="q1",probe="p1",text="两场会议之间最少留空 10 分钟。"}}}))(turn);
            },
            Use(Read("p2")),
            Say("规则已改成 15 分钟，10:09 不能开。"));
        room=new Room(model);
        await using var _=room;
        room.T.Send("10:09 能不能订会议室？");
        await room.T.Wait();
        // The change is seen before the next round: the move is to read it again, and the old quote is void.
        Assert.Contains("先重读：docs/rooms.md",model.Seen[2].Messages[0].Content);
        Assert.Contains("摘录 q1：docs/rooms.md 第 2 行（已变，作废）",model.Seen[2].Messages[0].Content);
        Assert.Equal([ProjectTools.Find,ProjectTools.Search,ProjectTools.ReadFile,Contracts.Snapshot,Dialogue.Todo],model.Seen[2].Tools);
        Assert.DoesNotContain("先重读",model.Seen[3].Messages[0].Content);
        var view=Assert.Single(room.T.Notes("answer")).GetProperty("liupei").GetProperty("delivery");
        Assert.DoesNotContain(view.GetProperty("basis").EnumerateArray(),b=>b.GetProperty("kind").GetString()=="quote");
    }

    [Fact]
    public async Task S38_StoppingTheTaskStillLeavesTheProgramsHalfOfTheCard()
    {
        var model=new Script(Use(Stage("s1",new {factors=Factors,relations=new[]{Relation("r1")},covenant=Card()})));
        await using var r=new Room(model);
        r.T.Send("10:09 能不能订会议室？");
        await r.Card();
        r.T.Call("stop",new {session=r.T.Id,task=r.T.Current});
        var end=await r.T.Wait();
        Assert.Equal("stopped",end.GetProperty("phase").GetString());
        var stopped=Assert.Single(r.T.Notes("stopped")).GetProperty("liupei").GetProperty("delivery");
        Assert.Equal("stopped",stopped.GetProperty("badge").GetString());
        Assert.Contains(stopped.GetProperty("uncertain").EnumerateArray(),u=>u.GetString()!.EndsWith("（还没核实）",StringComparison.Ordinal));
        Assert.Empty(r.T.Notes("covenantAccepted"));
    }

    [Fact]
    public async Task S67_ASemanticSkillWorksBesideTheLiupeiAgentAndAddsNoTool()
    {
        var model=new Script(Say("先问清目标：你想定的是间隔还是延迟？"));
        await using var r=new Room(model,"full");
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
        Assert.Equal([ProjectTools.Find,ProjectTools.Search,ProjectTools.ReadFile,Contracts.Snapshot,Dialogue.Todo,Dialogue.Ask],turn.Tools);
    }

    // R-27, D-87. The to-do list may be updated beside a question here as well, and both calls get their own answer.
    [Fact]
    public async Task D87_TodoAndQuestionShareOneStepWhileLoading()
    {
        var model=new Script(
            Use(("todo",Dialogue.Todo,new {items=new[]{new {text="核对规则",status="in_progress"}}}),
                ("ask",Dialogue.Ask,new {questions=new[]{new {question="看哪一条？",options=new[]{new {label="甲"},new {label="乙"}}}}})),
            Say("按乙来看。"));
        await using var r=new Room(model);
        r.T.Send("10:09 能不能订会议室？");
        r.Answer(await r.Asking(),1);
        Assert.Equal("completed",(await r.T.Wait()).GetProperty("phase").GetString());
        var said=model.Seen[1].Messages.Where(m=>m.Role=="tool").ToDictionary(m=>m.Correlation!,m=>m.Content);
        Assert.Equal("待办 0/1",said["todo"]);
        Assert.Contains("乙",said["ask"]);
    }
}
