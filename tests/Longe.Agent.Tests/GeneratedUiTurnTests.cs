using Longe.Agent;

namespace Longe.Agent.Tests;

// D-135, R-68. Drive the real task loop and durable journal with a synthetic dialog model.
public sealed class GeneratedUiTurnTests
{
    private sealed class Model(Func<Turn,int,CancellationToken,Task<Completion>> run) : IModel
    {
        public ModelProfile Profile { get; }=new("ui-test","绘图用例","local",false,262144,2048,Dialogue:true);
        public List<Turn> Seen { get; }=[];
        public Func<Turn,int> Cost { get; init; }=_=>128;
        public int Measure(Turn turn)=>Cost(turn);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return run(turn,Seen.Count,token);
        }
    }

    private const string Drawing="""
        {"text":"还剩两个名额。","ui":{"version":"1.0","createSurface":{
          "catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
          "surfaceId":"seats","dataModel":{"seats":2},"components":[{"id":"root","component":"Stat",
          "label":"只在图内的数","value":{"@path":"/seats"}}]}}}
        """;
    private static readonly ToolCall Draw=new("draw","draw_ui",Drawing);
    private static readonly ToolCall Bad=Draw with {Arguments=Drawing.Replace("Stat","UnknownComponent",StringComparison.Ordinal)};
    private static Task<Completion> Result(string text,params ToolCall[] calls)=>
        Task.FromResult(new Completion(text,calls,new Usage(30,12)));

    private static async Task<TestSession> Create(Model model,bool desktop=true)
    {
        var t=new TestSession();
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App with {RunningApps=desktop ? ()=>[] : null},[model]);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Route(model.Profile.Id,[]);
        return t;
    }

    [Fact]
    public async Task GuideIsLazyDrawingSurvivesRestartAndOrdinaryHistoryContainsOnlyText()
    {
        var model=new Model((_,n,_)=>n switch
        {
            1=>Result("",new ToolCall("guide","ui_guide","{}")),
            2=>Result("",Draw),
            _=>Result("普通回答")
        });
        await using var t=await Create(model);
        var request=t.Send("做一张能看名额的表");
        await t.Wait();
        Assert.Contains("draw_ui",model.Seen[0].Tools);
        Assert.Contains("ui_guide",model.Seen[0].Tools);
        Assert.DoesNotContain("# 给 Agent 的白瓷说明",model.Seen[0].Messages[0].Content);
        Assert.Equal("guide",model.Seen[1].Messages[^1].Correlation);
        Assert.Contains("createSurface",model.Seen[1].Messages[^1].Content);
        var answer=Assert.Single(t.Notes("answer"));
        Assert.Equal("还剩两个名额。",answer.GetProperty("text").GetString());
        var ui=answer.GetProperty("ui").GetString();
        Assert.Contains("createSurface",ui);
        Assert.Equal(2,t.Notes("settled").Count());
        Assert.DoesNotContain("只在图内的数",string.Concat(t.Notes("toolResult").Select(e=>e.GetRawText())));
        t.Call("submit",request);
        Assert.Single(t.Notes("answer"));
        await t.Restart(model);
        var legacy=Assert.Single(t.Notes("answer"));
        Assert.False(legacy.TryGetProperty("ui",out _));
        Assert.Equal("还剩两个名额。",legacy.GetProperty("text").GetString());
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App with {RunningApps=()=>[]},[model]);
        Assert.Equal(ui,Assert.Single(t.Notes("answer")).GetProperty("ui").GetString());
        // R-10. A cold start still requires explicit handoff before resending any history.
        var reference=t.History().EnumerateArray().Single(e=>e.GetProperty("item").GetProperty("kind").GetString()=="answer");
        // R-104. The Host can copy the completed answer only. A user message or ordinary
        // answer in the same session cannot stand in for its event sequence.
        var original=t.Desk.SurfaceAnswer(t.Id,reference.GetProperty("seq").GetInt64());
        Assert.Equal(ui,original.Ui);
        Assert.Equal(t.App.Identity,original.Identity);
        Assert.Equal(t.App.Generation,original.Generation);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Desk.SurfaceAnswer(t.Id,1)).Code);
        t.Route(model.Profile.Id,[reference.GetProperty("seq").GetInt64()]);
        t.Send("普通问题");
        await t.Wait();
        Assert.Equal(3,model.Seen.Count);
        var replay=string.Join("\n",model.Seen[^1].Messages.Select(line=>line.Content));
        Assert.Contains("还剩两个名额。",replay);
        Assert.DoesNotContain("只在图内的数",replay);
        Assert.False(t.Notes("answer").Last().TryGetProperty("ui",out _));
    }

    [Theory]
    [InlineData("valid",true)]
    [InlineData("invalid",false)]
    [InlineData("malformed",false)]
    [InlineData("invalid-response",false)]
    [InlineData("capacity",false)]
    [InlineData("text",false)]
    [InlineData("other",false)]
    public async Task OnceOnlyRepairCannotExecuteOtherTools(string second,bool valid)
    {
        var model=new Model((_,n,_)=>n==1 ? Result("",Bad) : second switch
        {
            "valid"=>Result("",Draw),
            "capacity"=>Task.FromException<Completion>(new ModelError("CAPACITY",true)),
            "invalid-response"=>Result(""),
            "invalid"=>Result("",Bad),
            "text"=>Result("仍有两个空位。"),
            "other"=>Result("",new ToolCall("other","update_todos","{}")),
            _=>Result("",Bad with {Arguments="{"})
        });
        await using var t=await Create(model);
        t.Send("画名额图");
        await t.Wait();
        Assert.Equal(2,model.Seen.Count);
        Assert.Equal("draw_ui",Assert.Single(model.Seen[1].Tools));
        Assert.DoesNotContain("ui_guide",model.Seen[1].Messages[0].Content);
        Assert.DoesNotContain("UnknownComponent",Wire.Text(model.Seen[1]));
        var answer=Assert.Single(t.Notes("answer"));
        Assert.Equal(valid,answer.TryGetProperty("ui",out _));
        Assert.Equal(second=="text" ? "仍有两个空位。" : "还剩两个名额。",answer.GetProperty("text").GetString());
        Assert.Empty(t.Notes("todos"));
        Assert.DoesNotContain("UnknownComponent",t.History().GetRawText());
    }

    [Fact]
    public async Task MixedDrawingCannotExecuteItsNeighboursOrSpendMissingCorrectionBudget()
    {
        var model=new Model((_,_,_)=>Result("",Draw,new ToolCall("other","update_todos","{}")))
        {
            Cost=t=>t.Tools.Length==1 && t.Tools[0]=="draw_ui" ? 500000 : 128
        };
        await using var t=await Create(model);
        t.Send("画图");
        await t.Wait();
        Assert.Single(model.Seen);
        var answer=Assert.Single(t.Notes("answer"));
        Assert.False(answer.TryGetProperty("ui",out _));
        Assert.Equal("还剩两个名额。",answer.GetProperty("text").GetString());
        Assert.Empty(t.Notes("todos"));
    }

    [Fact]
    public async Task SteerDuringCorrectionKeepsTheCompletedDrawingAndDoesNotReplayItsData()
    {
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer=new TaskCompletionSource<Completion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model=new Model((_,n,token)=>
        {
            if (n==1) return Result("",Bad);
            if (n!=2) return Result("听到了。");
            started.SetResult();
            return answer.Task.WaitAsync(token);
        });
        await using var t=await Create(model);
        t.Send("画图");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        t.Save("再查一件事");
        var state=t.Snapshot();
        t.Call("steer",new {session=t.Id,task=t.Current,request=Wire.Id(),text="再查一件事",
            draftVersion=state.GetProperty("draftVersion").GetInt64(),revision=state.GetProperty("revision").GetString()});
        answer.SetResult(new Completion("",[Draw],new Usage(10,10)));
        await t.Wait();
        Assert.Collection(t.Notes("answer"),
            first=>Assert.True(first.TryGetProperty("ui",out _)),
            second=>Assert.False(second.TryGetProperty("ui",out _)));
        Assert.Equal(3,model.Seen.Count);
        var replay=model.Seen[^1].Messages;
        Assert.Contains(replay,line=>line.Content.Contains("还剩两个名额。",StringComparison.Ordinal));
        Assert.DoesNotContain(replay,line=>line.Content.Contains("只在图内的数",StringComparison.Ordinal));
        Assert.Contains("再查一件事",replay[^1].Content);
    }

    [Fact]
    public async Task StoppingAnInFlightCorrectionDiscardsTheLateSurface()
    {
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late=new TaskCompletionSource<Completion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model=new Model((_,n,_)=>
        {
            if (n==1) return Result("",Bad);
            started.SetResult();
            return late.Task;
        });
        await using var t=await Create(model);
        t.Send("画图");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try { t.Call("stop",new {session=t.Id,task=t.Current}); }
        finally { late.TrySetResult(new Completion("",[Draw],new Usage(10,10))); }
        await t.Wait();
        Assert.Empty(t.Notes("answer"));
        Assert.Equal(2,model.Seen.Count);
        Assert.DoesNotContain("只在图内的数",t.History().GetRawText());
    }

    [Fact]
    public async Task InvalidArgumentsWithNoUsableCaptionReturnAnExplicitTextFallback()
    {
        var model=new Model((_,_,_)=>Result("",Bad with {Arguments="{"}));
        await using var t=await Create(model);
        t.Send("画图");
        await t.Wait();
        var answer=Assert.Single(t.Notes("answer"));
        Assert.Equal(2,model.Seen.Count);
        Assert.Equal("这次没能画出界面。",answer.GetProperty("text").GetString());
        Assert.False(answer.TryGetProperty("ui",out _));
    }

    [Fact]
    public async Task UnsupportedWorkbenchAndPlainJsonNeverActivateDrawing()
    {
        var model=new Model((_,_,_)=>Result(Drawing));
        await using var t=await Create(model,desktop:false);
        t.Send(Drawing);
        await t.Wait();
        var turn=Assert.Single(model.Seen);
        Assert.DoesNotContain("draw_ui",turn.Tools);
        Assert.DoesNotContain("ui_guide",turn.Tools);
        Assert.False(Assert.Single(t.Notes("answer")).TryGetProperty("ui",out _));
    }

    [Fact]
    public async Task BadOrMixedGuideReturnsErrorAndRecoversWithoutExecutingNeighbours()
    {
        var model=new Model((_,n,_)=>n switch
        {
            1=>Result("",new ToolCall("g1","ui_guide","{\"example\":\"unknown\"}")),
            2=>Result("",new ToolCall("g2","ui_guide","{}"),new ToolCall("t1","update_todos","{\"items\":[]}")),
            3=>Result("",new ToolCall("g3","ui_guide","{\"example\":\"loan\"}")),
            _=>Result("",Draw)
        });
        await using var t=await Create(model);
        t.Send("先查画法再画图");
        await t.Wait();
        Assert.Equal(4,model.Seen.Count);
        Assert.Contains("loan",model.Seen[1].Messages[^1].Content);
        Assert.Contains("须单独调用",model.Seen[2].Messages[^1].Content);
        Assert.Contains("createSurface",model.Seen[3].Messages[^1].Content);
        Assert.Empty(t.Notes("todos"));
        var answer=Assert.Single(t.Notes("answer"));
        Assert.True(answer.TryGetProperty("ui",out _));
        Assert.Equal("还剩两个名额。",answer.GetProperty("text").GetString());
    }

    [Fact]
    public async Task GuideContextOverflowLetsModelFallbackToTextAnswer()
    {
        var model=new Model((_,n,_)=>n==1
            ? Result("",new ToolCall("g1","ui_guide","{\"example\":\"loan\"}"))
            : Result("当前空间紧张，这里直接用文字说明：月供约 3,547.85 元。"))
        {
            Cost=turn=>turn.Messages.Any(m=>m.Role=="tool" && m.Content.Contains("createSurface",StringComparison.Ordinal))
                ? 500000 : 128
        };
        await using var t=await Create(model);
        t.Send("画月供表");
        await t.Wait();
        Assert.Equal(2,model.Seen.Count);
        Assert.Contains("上下文余量不足",model.Seen[1].Messages[^1].Content);
        var answer=Assert.Single(t.Notes("answer"));
        Assert.False(answer.TryGetProperty("ui",out _));
        Assert.Contains("3,547.85",answer.GetProperty("text").GetString());
    }

    [Fact]
    public async Task IncognitoDrawingWorksInMemoryAndNeverWritesToDiskOrOrdinarySessions()
    {
        var model=new Model((_,n,_)=>n==1 ? Result("",Draw) : Result("普通回答"));
        await using var t=await Create(model);
        var normalId=t.Id;
        var incogId=Wire.Id();
        t.Call("create",new {session=incogId,incognito=true});
        t.Id=incogId;
        t.Route(model.Profile.Id,[]);
        t.Send("无痕里画一张表");
        await t.Wait();
        var answer=Assert.Single(t.Notes("answer"));
        Assert.Equal("还剩两个名额。",answer.GetProperty("text").GetString());
        Assert.Contains("createSurface",answer.GetProperty("ui").GetString());
        // Nothing from the incognito session is persisted to disk or leaked to ordinary sessions.
        Assert.False(File.Exists(Path.Combine(t.Store,incogId+".jsonl")));
        t.Id=normalId;
        Assert.Empty(t.Notes("answer"));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("tutorial")]
    [InlineData("liupei")]
    public async Task IneligibleModesDoNotOfferOrAdmitDrawingTools(string mode)
    {
        var model=new Model((_,n,_)=>n==1 ? Result("",Draw) : Result("只用文字答复。"));
        await using var t=await Create(model);
        if (mode=="tutorial")
        {
            t.Id=Wire.Id();
            t.Call("create",new {session=t.Id,tutorial=true});
            t.Route(model.Profile.Id,[]);
        }
        else if (mode=="liupei")
        {
            t.Id=Wire.Id();
            t.Call("create",new {session=t.Id,agent="liupei"});
            t.Route(model.Profile.Id,[]);
        }
        else
        {
            t.Call("access",new {session=t.Id,expected=t.Seq,mode="plan"},true);
        }
        var request=t.Request("画一张图");
        if (mode=="liupei") request=request with {Executor="liupei"};
        Assert.Equal("accepted",t.Call("submit",request).GetProperty("state").GetString());
        await t.Wait();
        Assert.DoesNotContain("draw_ui",model.Seen[0].Tools);
        Assert.DoesNotContain("ui_guide",model.Seen[0].Tools);
        foreach (var ans in t.Notes("answer")) Assert.False(ans.TryGetProperty("ui",out _));
    }
}
