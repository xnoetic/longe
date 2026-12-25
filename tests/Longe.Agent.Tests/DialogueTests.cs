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
        [new("c"+turn.Messages.Length,name,JsonSerializer.Serialize(args,TestWire.Json))],new(1,1));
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
        var rows=JsonSerializer.Serialize(new[]{new {text="核对",status="completed"},new {text="成稿",status="completed"}},TestWire.Json);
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
    [InlineData("""{"questions":[{"question":"a","layout":"grid","options":[{"label":"x"},{"label":"y"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"},{"label":"C","detail":"d","tradeOff":"t","rejectWhen":"r"},{"label":"D","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","rejectWhen":"r"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r","recommended":true},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r","recommendReason":"未推荐不能填"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r","recommended":true,"recommendReason":"r1"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r","recommended":true,"recommendReason":"r2"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","multiple":true,"options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"}]},{"question":"b"}]}""")]
    [InlineData("""{"questions":[{"question":"a","options":[{"label":"x","recommendReason":"未推荐"},{"label":"y"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","options":[{"label":"x","recommended":true,"recommendReason":"r1"},{"label":"y","recommended":true,"recommendReason":"r2"}]}]}""")]
    [InlineData("""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r","recommendReason":" "},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r"}]}]}""")]
    public void S38_MalformedQuestionsNeverReachTheUser(string args)=>
        Assert.Equal("INVALID_TOOL_ARGUMENTS",Assert.Throws<ModelError>(()=>Dialogue.Questions(new("c",Dialogue.Ask,args))).Code);

    [Fact]
    public void Issue158_WellFormedCompareQuestionIsAccepted()
    {
        var q=Assert.Single(Dialogue.Questions(new("c",Dialogue.Ask,"""{"questions":[{"question":"a","layout":"compare","options":[{"label":"A","detail":"d","tradeOff":"t","rejectWhen":"r","recommended":true,"recommendReason":"why"},{"label":"B","detail":"d","tradeOff":"t","rejectWhen":"r","scopeHint":"1 个文件"}]}]}""")));
        Assert.Equal("compare",q.Layout);
        Assert.True(q.Options![0].Recommended);
    }

    [Fact]
    public async Task Issue158_CompareOptionsRejectAllRequiresReasonResetsStepsAndGrantsNothing()
    {
        var compareArgs=new
        {
            questions=new[]
            {
                new
                {
                    question="采用哪种缓存失效策略？",
                    layout="compare",
                    options=new object[]
                    {
                        new {label="方案 A：写时失效",detail="每次写入同步失效缓存",tradeOff="写入链路多一次同步开销",rejectWhen="写远大于读且允许短暂旧值时别选",scopeHint="2 个文件",recommended=true,recommendReason="强一致且逻辑最直白"},
                        new {label="方案 B：短 TTL 过期",detail="固定 5 秒自动过期",tradeOff="存在最多 5 秒陈旧窗口",rejectWhen="不能容忍读到旧数据时别选",scopeHint="1 个配置项"},
                        new {label="方案 C：版本号对比",detail="每次读取附带版本号校验",tradeOff="需改造所有调用方接口",rejectWhen="外部调用方不可改时别选",scopeHint="全链路 8 个文件"}
                    }
                }
            }
        };
        // 7 todo steps + 1 compare ask + rejectAll with reason resets step budget so another 7 todo steps + final answer succeed.
        var steps=new List<Func<Turn,Completion>>();
        for (int i=0;i<7;i++) steps.Add(Use(Dialogue.Todo,List(($"准备 {i+1}","in_progress"))));
        steps.Add(Use(Dialogue.Ask,compareArgs));
        for (int i=0;i<7;i++) steps.Add(Use(Dialogue.Todo,List(($"重出 {i+1}","in_progress"))));
        steps.Add(Say("已按新标准重出并完成"));

        var model=new Scripted([..steps]);
        await using var t=new TestSession([model]);
        t.Send("对比缓存方案");
        var ask=await Asking(t);
        Assert.Equal("compare",ask.GetProperty("questions")[0].GetProperty("layout").GetString());
        // RejectAll without text or combined with a choice is rejected.
        Assert.Equal("BAD_INPUT",Code(()=>Answer(t,ask,new[]{new {choices=Array.Empty<int>(),text="",rejectAll=true}})));
        Assert.Equal("BAD_INPUT",Code(()=>Answer(t,ask,new[]{new {choices=new[]{0},text="理由",rejectAll=true}})));
        Assert.Equal("BAD_INPUT",Code(()=>Answer(t,ask,new[]{new {choices=Array.Empty<int>(),text="   ",rejectAll=true}})));
        // RejectAll with explicit reason is accepted, resets step budget, and grants no write.
        Answer(t,ask,new[]{new {choices=Array.Empty<int>(),text="三者都未覆盖跨进程崩溃恢复，请重出",rejectAll=true}});
        var end=await t.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        var said=Assert.Single(t.Notes("answered")).GetProperty("text").GetString();
        Assert.Equal("采用哪种缓存失效策略？\n→ 都不选，要求重出：三者都未覆盖跨进程崩溃恢复，请重出",said);
        Assert.Contains(model.Seen,turn=>turn.Messages.Any(m=>m.Role=="tool" && m.Content==said));
        Assert.Empty(t.Notes("approvedPlan"));
        Assert.Empty(t.Notes("approved"));
    }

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

    // D-87. Default interview mode supports counterexample, recommended/recommendReason, shortLabel,
    // assistant lead text, and coexisting update_todos + ask_user in the same step.
    [Fact]
    public async Task D87_DefaultModeInterviewSupportsCounterexampleRecommendedShortLabelAndTodoCoexistence()
    {
        var askArgs=new
        {
            questions=new object[]
            {
                new
                {
                    question="你希望先核对哪一块？",
                    shortLabel="范围",
                    options=new object[]
                    {
                        new {label="只改权限持久层",detail="保留现有 UI，只修重启丢权限",counterexample="如果前端还保留旧提示文案，用户仍可能被误导以为重启会失效",recommended=true,recommendReason="改动最小且直接解痛点"},
                        new {label="权限与访谈一并重做",detail="后端持久化和前端访谈卡一起改",counterexample="测试面更广，需要同步更新浏览器快照与回归用例"}
                    }
                }
            }
        };
        var model=new Scripted(
            turn=>new("我先记下进度，再向你确认范围。",[
                new("c-todo",Dialogue.Todo,JsonSerializer.Serialize(List(("核对范围","in_progress")),TestWire.Json)),
                new("c-ask",Dialogue.Ask,JsonSerializer.Serialize(askArgs,TestWire.Json))
            ],new(1,1)),
            Say("已按你选的范围继续。"));
        await using var t=new TestSession([model]);
        t.Send("帮我修一下 agent harness");
        var ask=await Asking(t);
        Assert.Equal("我先记下进度，再向你确认范围。",ask.GetProperty("lead").GetString());
        var todoNote=Assert.Single(t.Notes("tool"),n=>n.TryGetProperty("todos",out _));
        Assert.Equal("核对范围",Assert.Single(todoNote.GetProperty("todos").EnumerateArray()).GetProperty("text").GetString());
        var q=Assert.Single(ask.GetProperty("questions").EnumerateArray());
        Assert.Equal("范围",q.GetProperty("shortLabel").GetString());
        var first=q.GetProperty("options")[0];
        Assert.True(first.GetProperty("recommended").GetBoolean());
        Assert.Equal("改动最小且直接解痛点",first.GetProperty("recommendReason").GetString());
        Assert.Contains("旧提示文案",first.GetProperty("counterexample").GetString());
        // Overlong counterexample (> 240 chars) is rejected.
        var tooLong=JsonSerializer.Serialize(new {questions=new[]{new {question="q",options=new[]{
            new {label="A",counterexample=new string('反',241)},new {label="B",counterexample="短"}}}}},TestWire.Json);
        Assert.Equal("INVALID_TOOL_ARGUMENTS",Assert.Throws<ModelError>(()=>Dialogue.Questions(new("c",Dialogue.Ask,tooLong))).Code);

        // R-27. The lead stays in the record with the question, not only while the task waits.
        Assert.Equal("我先记下进度，再向你确认范围。",Assert.Single(t.Notes("question")).GetProperty("lead").GetString());

        Answer(t,ask,new[]{new {choices=new[]{0},text=""}});
        var end=await t.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        var toolMsgs=model.Seen[1].Messages.Where(m=>m.Role=="tool").ToArray();
        Assert.Equal(2,toolMsgs.Length);
        Assert.Equal("c-todo",toolMsgs[0].Correlation);
        Assert.Equal("c-ask",toolMsgs[1].Correlation);
        Assert.Contains("只改权限持久层",toolMsgs[1].Content);
    }

    // D-87. Malformed tool calls feed exact diagnostics back as role="tool" for self-healing;
    // more than 3 consecutive malformed steps trip the circuit immediately without extra retries.
    [Fact]
    public async Task D87_ToolValidationErrorsSelfHealAndTripCircuitAfterThree()
    {
        var selfHeal=new Scripted(
            Use(Dialogue.Ask,new {questions=Array.Empty<object>()}),
            Use(Dialogue.Ask,new {questions=new[]{new {question="确认方向？",options=new[]{
                new {label="方向 A",counterexample="若需求变更需重做"},new {label="方向 B",counterexample="周期更长"}}}}}),
            Say("已修正并完成"));
        await using (var t=new TestSession([selfHeal]))
        {
            t.Send("帮我定方向");
            var ask=await Asking(t);
            Assert.Empty(t.Notes("attemptFailed"));
            Assert.Contains(t.Notes("toolResult"),n=>n.TryGetProperty("code",out var c) && c.GetString()=="TOOL_FAILED");
            Assert.Contains("questions 须包含 1 到 4 个问题",selfHeal.Seen[1].Messages[^1].Content);
            Answer(t,ask,new[]{new {choices=new[]{0},text=""}});
            Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        }

        var broken=new Scripted(Use(Dialogue.Ask,new {questions=Array.Empty<object>()}));
        await using (var t=new TestSession([broken]))
        {
            t.Send("一直传错");
            var end=await t.Wait();
            Assert.Equal("failed",end.GetProperty("phase").GetString());
            Assert.Equal(4,broken.Seen.Count);
            Assert.Equal("INVALID_TOOL_ARGUMENTS",Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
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
