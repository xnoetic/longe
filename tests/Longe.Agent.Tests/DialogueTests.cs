using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-44, S-38, S-39. R-27: progress notes, questions and plan revisions.
public sealed class DialogueTests
{
    private sealed class Scripted(params Func<Turn,Completion>[] steps) : IModel
    {
        private int at;
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; }=new("practice","对话模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return Task.FromResult(steps[Math.Min(at++,steps.Length-1)](turn));
        }
    }
    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(1,1));
    private static Func<Turn,Completion> Use(string name,object args)=>turn=>new("",
        [new("c"+turn.Messages.Length,name,JsonSerializer.Serialize(args,Wire.Json))],new(1,1));
    private static object List(params (string Text,string Status)[] rows)=>new {items=rows.Select(r=>new {text=r.Text,status=r.Status})};
    private static readonly object Where=new {questions=new object[]
    {
        new {question="发给谁？",options=new[]{new {label="全员"},new {label="负责人"}}},
        new {question="还有什么要注意？"}
    }};

    private static async Task<JsonElement> Asking(TestSession t)
    {
        for (int i=0;i<2000;i++)
        {
            var state=t.Snapshot();
            if (state.TryGetProperty("ask",out var ask)) return ask;
            Assert.True(state.GetProperty("busy").GetBoolean(),state.GetRawText());
            await Task.Delay(5);
        }
        throw new TimeoutException();
    }
    private static JsonElement Answer(TestSession t,JsonElement ask,object? answers)=>t.Call("answer",
        new {session=t.Id,task=t.Current,decision=ask.GetProperty("decision").GetString(),answers});
    private static string Code(Action act)=>Assert.Throws<DeskError>(act).Code;

    [Fact]
    public async Task S37_TodoListIsRecordedWholeAndAcceptsTheTextForm()
    {
        var rows=JsonSerializer.Serialize(new[]{new {text="核对",status="completed"},new {text="成稿",status="completed"}},Wire.Json);
        var model=new Scripted(Use(Dialogue.Todo,List(("核对","in_progress"),("成稿","pending"))),
            Use(Dialogue.Todo,new {items=rows}),Say("好了"));
        await using var t=new TestSession([model]);
        t.Send("分两步做");
        await t.Wait();
        var notes=t.Notes("tool").ToArray();
        Assert.Equal(["待办 0/2","待办 2/2"],notes.Select(n=>n.GetProperty("text").GetString()!));
        Assert.Equal("in_progress",notes[0].GetProperty("todos")[0].GetProperty("status").GetString());
        Assert.Equal(2,t.Notes("toolResult").Count());
        Assert.Equal("tool",model.Seen[1].Messages[^1].Role);
        Assert.Equal("好了",Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
    }

    [Fact]
    public async Task S38_AnswerContinuesTheSameTaskOnceAndGrantsNothing()
    {
        var model=new Scripted(Use(Dialogue.Ask,Where),Say("发给负责人"));
        await using var t=new TestSession([model]);
        t.Send("写一份通知");
        var ask=await Asking(t);
        var task=t.Current;
        Assert.Equal("question",t.Call("list",new {}).GetProperty("sessions")[0].GetProperty("pending").GetString());
        // Incomplete, out of range and double choices leave the question open.
        Assert.Equal("BAD_INPUT",Code(()=>Answer(t,ask,new[]{new {choices=new[]{1}}})));
        Assert.Equal("BAD_INPUT",Code(()=>Answer(t,ask,new object[]{new {choices=new[]{2}},new {choices=Array.Empty<int>(),text="无"}})));
        Assert.Equal("BAD_INPUT",Code(()=>Answer(t,ask,new object[]{new {choices=new[]{0,1}},new {choices=Array.Empty<int>(),text="无"}})));
        // Neither the confirmation page nor an approval can settle a question.
        Assert.Equal("STALE",Code(()=>t.Call("review",new {session=t.Id,task},true)));
        Assert.Equal("STALE",Code(()=>t.Call("decide",new {session=t.Id,task,
            decision=ask.GetProperty("decision").GetString(),approve=true},true)));
        Answer(t,ask,new object[]{new {choices=new[]{1}},new {choices=Array.Empty<int>(),text="附上时间"}});
        Assert.Equal("STALE",Code(()=>Answer(t,ask,null)));
        var end=await t.Wait();
        Assert.Equal(task,end.GetProperty("task").GetString());
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        var said=Assert.Single(t.Notes("answered")).GetProperty("text").GetString();
        Assert.Equal("发给谁？\n→ 负责人\n还有什么要注意？\n→ 附上时间",said);
        Assert.Equal(said,model.Seen[1].Messages[^1].Content);
        Assert.Empty(t.Notes("approvedPlan"));
        Assert.Empty(t.Notes("approved"));
        // The answer stays available to the next request of the same conversation.
        t.Send("再说一遍");
        await t.Wait();
        Assert.Contains(model.Seen[^1].Messages,m=>m.Role=="user" && m.Content==said);
    }

    [Fact]
    public async Task S38_SkippingIsToldToTheModelAndStoppingClosesTheQuestion()
    {
        var model=new Scripted(Use(Dialogue.Ask,Where),Say("按默认处理"),Use(Dialogue.Ask,Where));
        await using var t=new TestSession([model]);
        t.Send("写通知");
        Answer(t,await Asking(t),null);
        await t.Wait();
        Assert.StartsWith("未回答：",model.Seen[1].Messages[^1].Content);
        t.Send("再来一次");
        var ask=await Asking(t);
        t.Call("stop",new {session=t.Id,task=t.Current});
        Assert.Equal("STALE",Code(()=>Answer(t,ask,null)));
        Assert.Equal("stopped",(await t.Wait()).GetProperty("phase").GetString());
    }

    [Fact]
    public async Task S39_ReviseKeepsPlanningAndNeverCountsAsAcceptance()
    {
        Completion Read(Turn turn)=>new("",turn.Sources.Select((s,i)=>new ToolCall("r"+i,Contracts.Read,
            JsonSerializer.Serialize(new {materialId=s.Id}))).ToArray(),new(1,1));
        var model=new Scripted(Read,Say("先写规则"),Say("先写规则，再写例子"));
        await using var t=new TestSession([model]);
        t.Editor("install");
        t.Editor("enable");
        t.Grant();
        t.Send(write:true);
        var first=await t.Wait("plan");
        var decision=first.GetProperty("decision").GetString();
        Assert.Equal("BAD_INPUT",Code(()=>t.Call("decide",new {session=t.Id,task=t.Current,decision,approve=true,revise="加例子"},true)));
        t.Call("decide",new {session=t.Id,task=t.Current,decision,approve=false,revise="加例子"},true);
        var second=await t.Wait("plan");
        while (second.GetProperty("decision").GetString()==decision) second=await t.Wait("plan");
        Assert.Equal("先写规则，再写例子",second.GetProperty("text").GetString());
        Assert.Equal(Stage.Plan,model.Seen[^1].Stage);
        Assert.Contains("加例子",model.Seen[^1].Messages[^1].Content);
        Assert.Empty(t.Notes("approvedPlan"));
        t.Decide(second,false);
        Assert.Equal("declined",(await t.Wait()).GetProperty("phase").GetString());
    }

    [Fact]
    public async Task S38_StepLimitCountsWorkWithoutTheUser()
    {
        var model=new Scripted(Use(Dialogue.Todo,List(("循环","pending"))));
        await using var t=new TestSession([model]);
        t.Send("一直更新");
        Assert.Equal("failed",(await t.Wait()).GetProperty("phase").GetString());
        Assert.Equal(8,model.Seen.Count);
        Assert.Equal("STEP_LIMIT",Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("""{"questions":[]}""")]
    [InlineData("""{"questions":[{"question":"a","options":[{"label":"x"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","options":[{"label":"x"},{"label":"x"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","approve":true}]}""")]
    public void S38_MalformedQuestionsNeverReachTheUser(string args)=>
        Assert.Equal("INVALID_TOOL_ARGUMENTS",Assert.Throws<ModelError>(()=>Dialogue.Questions(new("c",Dialogue.Ask,args))).Code);

    [Fact]
    public void S37_PracticeAndMeteredRequestsStayUnchanged()
    {
        Assert.False(new PracticeModel().Profile.Dialogue);
        var grant=AccessGrant.Empty("","practice");
        Assert.Empty(Contracts.Tools(Stage.Answer,grant));
        Assert.Equal([Dialogue.Todo,Dialogue.Ask],Contracts.Tools(Stage.Answer,grant,dialogue:true));
        Assert.DoesNotContain(Dialogue.Ask,Contracts.Instruction(Stage.Answer,grant));
    }

    [Fact]
    public async Task S38_S39_DialogueHonorsChatOnlyDegradationAndTracksTodoResourceCompletion()
    {
        var chatOnly=new ChatOnlyDialogueModel();
        await using (var t=new TestSession([chatOnly]))
        {
            t.Send("纯对话");
            var end=await t.Wait();
            Assert.Equal("completed",end.GetProperty("phase").GetString());
            Assert.Empty(chatOnly.Seen.Single().Tools);
        }

        var todoModel=new Scripted(Use(Dialogue.Todo,List(("一步","completed"))),Say("完成"));
        await using (var t=new TestSession([todoModel]))
        {
            t.Send("记录进度");
            var end=await t.Wait();
            Assert.Equal("completed",end.GetProperty("phase").GetString());
            var toolRes=end.GetProperty("resources").EnumerateArray()
                .Single(r=>r.GetProperty("kind").GetString()=="toolCall");
            Assert.Equal("completed",toolRes.GetProperty("state").GetString());
        }
    }

    private sealed class ChatOnlyDialogueModel : IModel
    {
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; }=new("practice","纯对话","local",false,65536,1024,SupportsTools:false,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return Task.FromResult(new Completion("仅回复",[],new(1,1)));
        }
    }
}
