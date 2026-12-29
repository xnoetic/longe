using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-85, R-8, R-10, R-21, R-22 (#159). Zero-history read-only Independent Cold Review.
public sealed class ColdReviewTests
{
    private sealed class FakeModel(ModelProfile profile,params Func<Turn,CancellationToken,Task<Completion>>[] steps) : IModel
    {
        private int at;
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; } = profile;
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return steps[Math.Min(at++,steps.Length-1)](turn,token);
        }
    }

    private static Func<Turn,CancellationToken,Task<Completion>> Say(string text,string? reasoning=null)=>
        (_,_) => Task.FromResult(new Completion(text,[],new(12,8),PrivateReasoning:reasoning));

    private static Func<Turn,CancellationToken,Task<Completion>> Use(params (string Name,object Args)[] calls)=>
        (turn,_) => Task.FromResult(new Completion("",
            calls.Select((c,i)=>new ToolCall($"cr-{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),
            new(10,5)));

    private static async Task<JsonElement> WaitColdReviewDone(TestSession t,string reviewId)
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var snap=t.Snapshot();
            if (snap.TryGetProperty("coldReviews",out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.GetProperty("reviewId").GetString()==reviewId &&
                        item.GetProperty("status").GetString()!="running")
                        return item;
                }
            }
            await Task.Delay(10,stop.Token);
        }
    }

    private static (TestSession T,string Folder,string TaskId) SetupEditedTurn(IModel author,params IModel[] others)
    {
        var t=new TestSession([new PracticeModel(),author,..others]);
        var folder=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(Path.Combine(folder,"src"));
        File.WriteAllText(Path.Combine(folder,"src/app.txt"),"alpha\nbeta\ngamma\n");
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=folder},true);
        t.Route(author.Profile.Id,[],author.Profile.External);
        t.Call("access",new {session=t.Id,expected=t.Seq,mode="full"},true);

        // Turn 1: earlier conversation history that MUST NOT leak into cold review.
        t.Send("CHAT_HISTORY_SECRET_1");
        t.Wait().GetAwaiter().GetResult();

        // Turn 2: modifies src/app.txt and runs a command.
        t.Send("把 beta 改成 BETA 并检查文件");
        var snap=t.Wait().GetAwaiter().GetResult();
        var taskId=snap.GetProperty("history").EnumerateArray()
            .Select(e=>e.GetProperty("item"))
            .Last(e=>e.GetProperty("kind").GetString()=="accepted")
            .GetProperty("task").GetString()!;
        return (t,folder,taskId);
    }

    // R-4 / A-6 (#283). Default preview filters models. An explicit, stale model id
    // must not bypass the same gate, even with all cross-destination consents.
    [Fact]
    public async Task WatermarkGuardsPreviewAndStartAndStillAllowsTrustedZeroHistoryReview()
    {
        var author=new FakeModel(new("author","作者","local",false,262144,2048,Dialogue:true),
            Say("synthetic history"),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})),
            Say("synthetic edit"), Say("synthetic marked answer"));
        var external=new FakeModel(new("low","低信任","mock",true,262144,2048,Dialogue:true), Say("blocked"));
        var trusted=new FakeModel(new("high","内网","local-review",false,262144,2048,Dialogue:true), Say("checked"));
        var (t,_,taskId)=SetupEditedTurn(author,external,trusted);
        await using var cleanup=t;
        const string marker="SYNTHETIC_REVIEW_MEMORY_283";
        var input=new {session=t.Id,task=taskId,model="low"};
        Assert.Contains("low",t.Call("coldReviewPreview",input,true).GetProperty("models")
            .EnumerateArray().Select(m=>m.GetProperty("id").GetString()));
        t.Call("memorySave",new {action="create",session=t.Id,content=marker,category="context",
            scopeKind="global",sensitivityLevel="Secret",pinned=true});
        t.Send("合成提问");
        Assert.Equal("Secret",(await t.Wait()).GetProperty("memory").GetProperty("watermark").GetString());
        var offered=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},true)
            .GetProperty("models").EnumerateArray().Select(m=>m.GetProperty("id").GetString()).ToArray();
        Assert.DoesNotContain("low",offered);
        Assert.Contains("high",offered);
        Assert.Equal("WATERMARK_EXCEEDED",Assert.Throws<DeskError>(()=>t.Call("coldReviewPreview",input,true)).Code);
        Assert.Equal("WATERMARK_EXCEEDED",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model="low",confirmCrossDestination=true,confirmSameOrigin=true},true)).Code);
        Assert.Empty(external.Seen);
        var start=t.Call("coldReviewStart",new {session=t.Id,task=taskId,model="high",confirmSameOrigin=true},true);
        var result=await WaitColdReviewDone(t,start.GetProperty("reviewId").GetString()!);
        Assert.Equal("completed",result.GetProperty("status").GetString());
        Assert.DoesNotContain(marker,Wire.Text(Assert.Single(trusted.Seen)));
    }

    [Fact]
    public async Task ZeroHistoryIsolationAndReadOnlyLookupAndNoMainSessionPollution()
    {
        var author=new FakeModel(
            new("vendorA/author","作者模型 A","https://api.vendor-a.example",External:true,262144,2048,Dialogue:true),
            Say("AUTHOR_HISTORY_PROSE_1","PRIVATE_THOUGHT_1"),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"}),
                (ProjectTools.Run,new {command="echo CMD_FACT_42",timeoutSeconds=20})),
            Say("AUTHOR_PROSE_2_SELF_PRAISE","PRIVATE_THOUGHT_2"),
            Say("主会话后续答复"));

        var reviewer=new FakeModel(
            new("vendorB/reviewer","独立复核模型 B","https://api.vendor-b.example",External:true,262144,2048,Dialogue:true),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Say("发现一处风险：REVIEW_FINDING_UNIQUE_99"));

        var (t,_,taskId)=SetupEditedTurn(author,reviewer);
        await using var _=t;

        // Untrusted workbench page MUST NOT invoke coldReviewPreview or coldReviewStart directly.
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:false)).Code);
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=reviewer.Profile.Id,perspective="find_holes",confirmCrossDestination=true},owner:false)).Code);

        var preview=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:true);
        Assert.False(preview.GetProperty("degraded").GetBoolean());
        Assert.Equal(["src/app.txt"],preview.GetProperty("files").EnumerateArray().Select(x=>x.GetString()!).ToArray());
        Assert.Contains("echo CMD_FACT_42",preview.GetProperty("commands").GetRawText());

        // Cross-vendor model is sorted first and requires single-use outbound consent.
        var models=preview.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(reviewer.Profile.Id,models[0].GetProperty("id").GetString());
        Assert.True(models[0].GetProperty("differentVendor").GetBoolean());
        Assert.True(models[0].GetProperty("requiresOutboundConsent").GetBoolean());
        // The sheet must warn that this reviewer may read further project files.
        Assert.True(models[0].GetProperty("readsProject").GetBoolean());
        Assert.Equal(author.Profile.Id,models[1].GetProperty("id").GetString());
        Assert.False(models[1].GetProperty("differentVendor").GetBoolean());
        Assert.False(models[1].GetProperty("requiresOutboundConsent").GetBoolean());

        // Without explicit single-use cross-destination confirmation -> NO_ROUTE.
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=reviewer.Profile.Id,perspective="find_holes",confirmCrossDestination=false},owner:true)).Code);

        var started=t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=reviewer.Profile.Id,perspective="find_holes",confirmCrossDestination=true},owner:true);
        var reviewId=started.GetProperty("reviewId").GetString()!;
        var done=await WaitColdReviewDone(t,reviewId);
        Assert.Equal("completed",done.GetProperty("status").GetString());
        Assert.Contains("REVIEW_FINDING_UNIQUE_99",done.GetProperty("text").GetString());
        Assert.False(done.GetProperty("degraded").GetBoolean());

        // Verify zero-history isolation in the reviewer's request payload.
        Assert.Equal(2,reviewer.Seen.Count);
        var firstPayload=string.Join("\n",reviewer.Seen[0].Messages.Select(m=>m.Content));
        Assert.Contains("把 beta 改成 BETA 并检查文件",firstPayload);
        Assert.Contains("echo CMD_FACT_42",firstPayload);
        Assert.Contains("+BETA",firstPayload);
        Assert.DoesNotContain("CHAT_HISTORY_SECRET_1",firstPayload);
        Assert.DoesNotContain("AUTHOR_HISTORY_PROSE_1",firstPayload);
        Assert.DoesNotContain("PRIVATE_THOUGHT_1",firstPayload);
        Assert.DoesNotContain("AUTHOR_PROSE_2_SELF_PRAISE",firstPayload);
        Assert.DoesNotContain("PRIVATE_THOUGHT_2",firstPayload);
        // Only read-only tools were offered to the reviewer even though main session is in full mode.
        Assert.Equal([ProjectTools.Find,ProjectTools.Search,ProjectTools.ReadFile],reviewer.Seen[0].Tools);

        // Main session model and outbound grant stayed untouched.
        var snapAfter=t.Snapshot();
        Assert.Equal(author.Profile.Id,snapAfter.GetProperty("model").GetString());
        Assert.True(snapAfter.GetProperty("external").GetBoolean());

        // Subsequent main session turn MUST NOT automatically include the cold review text.
        t.Send("继续下一步");
        await t.Wait();
        var nextMainPayload=string.Join("\n",author.Seen[^1].Messages.Select(m=>m.Content));
        Assert.DoesNotContain("REVIEW_FINDING_UNIQUE_99",nextMainPayload);
    }

    [Fact]
    public async Task ProtocolHardGateRefusesWriteEditAndRunCommandEvenInFullMode()
    {
        // R-22 ColdReview policy check directly on ProjectTools.Evaluate.
        Assert.Equal(ToolPolicy.AllowInProject,ProjectTools.Evaluate(AccessMode.Full,ProjectTools.Find,coldReview:true));
        Assert.Equal(ToolPolicy.AllowInProject,ProjectTools.Evaluate(AccessMode.Full,ProjectTools.Search,coldReview:true));
        Assert.Equal(ToolPolicy.AllowInProject,ProjectTools.Evaluate(AccessMode.Full,ProjectTools.ReadFile,coldReview:true));
        Assert.Equal(ToolPolicy.Deny,ProjectTools.Evaluate(AccessMode.Full,ProjectTools.WriteFile,coldReview:true));
        Assert.Equal(ToolPolicy.Deny,ProjectTools.Evaluate(AccessMode.Full,ProjectTools.Edit,coldReview:true));
        Assert.Equal(ToolPolicy.Deny,ProjectTools.Evaluate(AccessMode.Full,ProjectTools.Run,coldReview:true));
        Assert.Equal(ToolPolicy.Deny,ProjectTools.Evaluate(AccessMode.Full,"propose_document",coldReview:true));
        Assert.Equal(ToolPolicy.Deny,ProjectTools.Evaluate(AccessMode.Full,"ask_user",coldReview:true));
        Assert.Equal(ToolPolicy.Deny,ProjectTools.Evaluate(AccessMode.Full,"update_todos",coldReview:true));

        var author=new FakeModel(
            new("local/author","本地作者","local",External:false,262144,2048,Dialogue:true),
            Say("第一轮完成"),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})),
            Say("修改完成"));

        var rogueWriter=new FakeModel(
            new("local/rogue-write","越权写模型","local",External:false,262144,2048,Dialogue:true),
            Use((ProjectTools.WriteFile,new {path="src/pwned.txt",content="SHOULD_NEVER_EXIST"})));

        var rogueRunner=new FakeModel(
            new("local/rogue-run","越权命令模型","local",External:false,262144,2048,Dialogue:true),
            Use((ProjectTools.Run,new {command="touch src/ran.txt",timeoutSeconds=20})));

        var (t,folder,taskId)=SetupEditedTurn(author,rogueWriter,rogueRunner);
        await using var _=t;

        var startWrite=t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=rogueWriter.Profile.Id,perspective="find_holes"},owner:true);
        var failedWrite=await WaitColdReviewDone(t,startWrite.GetProperty("reviewId").GetString()!);
        Assert.Equal("failed",failedWrite.GetProperty("status").GetString());
        Assert.Equal("DENIED",failedWrite.GetProperty("code").GetString());
        Assert.False(File.Exists(Path.Combine(folder,"src/pwned.txt")));

        var startRun=t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=rogueRunner.Profile.Id,perspective="verify"},owner:true);
        var failedRun=await WaitColdReviewDone(t,startRun.GetProperty("reviewId").GetString()!);
        Assert.Equal("failed",failedRun.GetProperty("status").GetString());
        Assert.Equal("DENIED",failedRun.GetProperty("code").GetString());
        Assert.False(File.Exists(Path.Combine(folder,"src/ran.txt")));
    }

    private sealed class OversizedModel(ModelProfile profile) : IModel
    {
        internal int Sent;
        public ModelProfile Profile { get; } = profile;
        public void Preflight(Turn turn)=>throw new ModelError("TOO_LARGE");
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Sent++;
            return Task.FromResult(new Completion("不应发出",[],new(1,1)));
        }
    }

    [Fact]
    public async Task ReviewerCannotReadOutsideProjectAndOversizedPackageFailsBeforeSending()
    {
        var author=new FakeModel(
            new("local/author","本地作者","local",External:false,262144,2048,Dialogue:true),
            Say("第一轮完成"),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})),
            Say("修改完成"));
        var escaper=new FakeModel(
            new("local/escaper","越界读取模型","local",External:false,262144,2048,Dialogue:true),
            Use((ProjectTools.ReadFile,new {path="../outside.txt"})),
            Say("复核完成"));
        var oversized=new OversizedModel(new("local/oversized","超长模型","local",External:false,262144,2048,Dialogue:true));

        var (t,_,taskId)=SetupEditedTurn(author,escaper,oversized);
        await using var _=t;
        File.WriteAllText(Path.Combine(t.Root,"outside.txt"),"OUTSIDE_SECRET_77");

        var start=t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=escaper.Profile.Id,perspective="find_holes"},owner:true);
        await WaitColdReviewDone(t,start.GetProperty("reviewId").GetString()!);
        Assert.Equal(2,escaper.Seen.Count);
        Assert.DoesNotContain("OUTSIDE_SECRET_77",string.Join("\n",escaper.Seen[1].Messages.Select(m=>m.Content)));

        var big=t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=oversized.Profile.Id,perspective="find_holes"},owner:true);
        var failed=await WaitColdReviewDone(t,big.GetProperty("reviewId").GetString()!);
        Assert.Equal("failed",failed.GetProperty("status").GetString());
        Assert.Equal("TOO_LARGE",failed.GetProperty("code").GetString());
        Assert.Equal(0,oversized.Sent);
        // R-22. Like a success, a visible failure must have released the old review slot.
        var preview=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:true);
        Assert.Equal(taskId,preview.GetProperty("task").GetString());
    }

    [Fact]
    public async Task GroupModelExcludedFromPreviewAndRejectedOnStart()
    {
        var author=new FakeModel(
            new("local/author","本地作者","local",External:false,262144,2048,Dialogue:true),
            Say("一"),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})),
            Say("二"));

        await using var t=new TestSession();
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),author],directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        t.Call("provider",new {action="save",route="vendora",profile=new {kind="openai-compatible",baseURL="https://api.vendor-a.example/v1",
            models=new object[]{new {id="m1"}}}},true);
        t.Call("provider",new {action="key",route="vendora",secret="sk-test-a"},true);
        t.Call("provider",new {action="group",group=new {id="smart",name="智能路由",strategy="order",
            sources=new[]{new {provider="vendora",model="m1"}}}},true);

        var folder=Path.Combine(t.Root,"work");
        Directory.CreateDirectory(Path.Combine(folder,"src"));
        File.WriteAllText(Path.Combine(folder,"src/app.txt"),"alpha\nbeta\n");
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("project",new {session=t.Id,expected=t.Seq,root=folder},true);
        t.Route(author.Profile.Id,[]);
        t.Call("access",new {session=t.Id,expected=t.Seq,mode="full"},true);

        t.Send("一");
        await t.Wait();
        t.Send("改 app.txt");
        var snap=await t.Wait();
        var taskId=snap.GetProperty("history").EnumerateArray()
            .Select(e=>e.GetProperty("item"))
            .Last(e=>e.GetProperty("kind").GetString()=="accepted")
            .GetProperty("task").GetString()!;

        var preview=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:true);
        var modelIds=preview.GetProperty("models").EnumerateArray().Select(m=>m.GetProperty("id").GetString()).ToArray();
        Assert.Contains("vendora/m1",modelIds);
        Assert.DoesNotContain("group:smart",modelIds);

        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model="group:smart",perspective="find_holes",confirmCrossDestination=true},owner:true)).Code);
    }

    [Fact]
    public async Task RevokedReviewCannotCommitLateSuccessOrRequestAnotherRead()
    {
        var author=new FakeModel(new("author","合成作者","local",false,262144,2048,Dialogue:true),
            Say("one"), Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})), Say("two"));
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewer=new FakeModel(new("slow","合成复核","local",false,262144,2048,Dialogue:true),
            async (_,_) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return new("SYNTHETIC_LATE_REVIEW",[],new(1,1));
            });
        var (t,_,taskId)=SetupEditedTurn(author,reviewer);
        await using var cleanup=t;
        var start=t.Call("coldReviewStart",new {session=t.Id,task=taskId,model="slow",confirmSameOrigin=true},true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { t.Call("revoke",new {session=t.Id},true); }
        finally { release.TrySetResult(); }
        var result=await WaitColdReviewDone(t,start.GetProperty("reviewId").GetString()!);
        Assert.Equal("stopped",result.GetProperty("status").GetString());
        Assert.DoesNotContain("SYNTHETIC_LATE_REVIEW",t.Snapshot().GetRawText());
        Assert.Empty(t.Notes("coldReviewResult"));
        Assert.Single(reviewer.Seen);
    }

    [Fact]
    public async Task RevokeAndProviderSuspensionImmediatelyCancelInFlightColdReview()
    {
        var author=new FakeModel(
            new("local/author","本地作者","local",External:false,262144,2048,Dialogue:true),
            Say("一"),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})),
            Say("二"));

        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingReviewer=new FakeModel(
            new("prov1/slow","慢复核模型","https://api.prov1.example",External:true,262144,2048,Dialogue:true),
            async (_,token)=>
            {
                entered.TrySetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(30),token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
                return new("UNREACHABLE",[],new(1,1));
            });

        var (t,_,taskId)=SetupEditedTurn(author,blockingReviewer);
        await using var _=t;

        var start1=t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=blockingReviewer.Profile.Id,perspective="find_holes",confirmCrossDestination=true},owner:true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        t.Call("revoke",new {session=t.Id},owner:true);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopped=await WaitColdReviewDone(t,start1.GetProperty("reviewId").GetString()!);
        Assert.Equal("stopped",stopped.GetProperty("status").GetString());
        Assert.Equal("CANCELLED",stopped.GetProperty("code").GetString());

        // Also test cancellation when a provider is suspended via ConfigureProvider.
        var entered2=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled2=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routeReviewer=new FakeModel(
            new("prov2/slow","提供方复核模型","https://api.prov2.example",External:true,262144,2048,Dialogue:true),
            async (_,token)=>
            {
                entered2.TrySetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(30),token); }
                catch (OperationCanceledException) { cancelled2.TrySetResult(); throw; }
                return new("UNREACHABLE",[],new(1,1));
            });

        await using var t2=new TestSession();
        await t2.Desk.DisposeAsync();
        t2.Desk=new AgentDesk(t2.App,[new PracticeModel(),author,routeReviewer],directory:new ProviderHub(t2.App,_=>new FixtureSecret()));
        t2.Call("provider",new {action="save",route="prov2",profile=new {kind="openai-compatible",baseURL="https://api.prov2.example/v1",
            models=new object[]{new {id="m1"}}}},true);
        var folder2=Path.Combine(t2.Root,"work2");
        Directory.CreateDirectory(Path.Combine(folder2,"src"));
        File.WriteAllText(Path.Combine(folder2,"src/app.txt"),"alpha\nbeta\n");
        t2.Id=Wire.Id();
        t2.Call("create",new {session=t2.Id});
        t2.Call("project",new {session=t2.Id,expected=t2.Seq,root=folder2},true);
        t2.Route(author.Profile.Id,[]);
        t2.Call("access",new {session=t2.Id,expected=t2.Seq,mode="full"},true);

        // Author script already stepped past turn 1; emit an edit turn cleanly.
        var author2=new FakeModel(
            new("local/author2","本地作者 2","local",External:false,262144,2048,Dialogue:true),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})),
            Say("好"));
        await t2.Desk.DisposeAsync();
        t2.Desk=new AgentDesk(t2.App,[new PracticeModel(),author2,routeReviewer],directory:new ProviderHub(t2.App,_=>new FixtureSecret()));
        t2.Call("project",new {session=t2.Id,expected=t2.Seq,root=folder2},true);
        t2.Route(author2.Profile.Id,[]);
        t2.Send("改");
        var snap2=await t2.Wait();
        var taskId2=snap2.GetProperty("history").EnumerateArray()
            .Select(e=>e.GetProperty("item"))
            .Last(e=>e.GetProperty("kind").GetString()=="accepted")
            .GetProperty("task").GetString()!;

        var start2=t2.Call("coldReviewStart",
            new {session=t2.Id,task=taskId2,model=routeReviewer.Profile.Id,perspective="find_holes",confirmCrossDestination=true},owner:true);
        await entered2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        t2.Call("provider",new {action="suspend",route="prov2",enabled=false},true);
        await cancelled2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopped2=await WaitColdReviewDone(t2,start2.GetProperty("reviewId").GetString()!);
        Assert.Equal("stopped",stopped2.GetProperty("status").GetString());
    }

    [Fact]
    public async Task DegradedModeAfterRestartWarnsRequiresConfirmationAndBlocksWhenFolderOrFileMissing()
    {
        var author=new FakeModel(
            new("local/author","本地作者","local",External:false,262144,2048,Dialogue:true),
            Say("一"),
            Use((ProjectTools.ReadFile,new {path="src/app.txt"})),
            Use((ProjectTools.Edit,new {path="src/app.txt",old="beta",@new="BETA"})),
            Say("二"));
        var reviewer=new FakeModel(
            new("local/reviewer","本地复核","local",External:false,262144,2048,Dialogue:true),
            Say("降级复核完成"));

        var (t,folder,taskId)=SetupEditedTurn(author,reviewer);
        await using var _=t;

        // Simulate app restart -> in-memory diffs are gone, while D-87 keeps the bound folder open.
        await t.Restart(new PracticeModel(),author,reviewer);

        var restartedPreview=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:true);
        Assert.True(restartedPreview.GetProperty("degraded").GetBoolean());
        Assert.False(restartedPreview.TryGetProperty("blocked",out var b0) && b0.ValueKind==JsonValueKind.String);

        // If the folder is moved away on disk, cold review blocks with FOLDER.
        Directory.Move(folder,folder+"-away");
        var blockedFolder=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:true);
        Assert.True(blockedFolder.GetProperty("degraded").GetBoolean());
        Assert.Equal("FOLDER",blockedFolder.GetProperty("blocked").GetString());
        Assert.Equal("FOLDER",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=reviewer.Profile.Id,perspective="find_holes",confirmDegraded=true},owner:true)).Code);

        // Restore and re-select project folder -> enters degraded mode with explicit warning.
        Directory.Move(folder+"-away",folder);
        t.Call("project",new {session=t.Id,expected=t.Seq,root=folder},true);
        File.WriteAllText(Path.Combine(folder,"src/app.txt"),"alpha\nBETA_PLUS_MANUAL_EDIT\ngamma\n");

        var degradedPreview=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:true);
        Assert.True(degradedPreview.GetProperty("degraded").GetBoolean());
        Assert.False(degradedPreview.TryGetProperty("blocked",out var b) && b.ValueKind==JsonValueKind.String);
        Assert.Contains("当前工作区内容",degradedPreview.GetProperty("degradedWarning").GetString());

        // Starting without confirmDegraded -> CHANGED.
        Assert.Equal("CHANGED",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=reviewer.Profile.Id,perspective="find_holes",confirmDegraded=false},owner:true)).Code);

        // Starting with confirmDegraded -> succeeds and explicitly labels input as current disk contents, not original diff.
        var started=t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=reviewer.Profile.Id,perspective="verify",confirmDegraded=true},owner:true);
        var done=await WaitColdReviewDone(t,started.GetProperty("reviewId").GetString()!);
        Assert.Equal("completed",done.GetProperty("status").GetString());
        Assert.True(done.GetProperty("degraded").GetBoolean());
        var sentPayload=reviewer.Seen[0].Messages[^1].Content;
        Assert.Contains("非该轮原始 diff",sentPayload);
        Assert.Contains("BETA_PLUS_MANUAL_EDIT",sentPayload);

        // Delete the modified file -> blocked with MISSING_FILES.
        File.Delete(Path.Combine(folder,"src/app.txt"));
        var missingPreview=t.Call("coldReviewPreview",new {session=t.Id,task=taskId},owner:true);
        Assert.Equal("MISSING_FILES",missingPreview.GetProperty("blocked").GetString());
        Assert.Equal(["src/app.txt"],missingPreview.GetProperty("missingFiles").EnumerateArray().Select(x=>x.GetString()!).ToArray());
        Assert.Equal("CHANGED",Assert.Throws<DeskError>(()=>t.Call("coldReviewStart",
            new {session=t.Id,task=taskId,model=reviewer.Profile.Id,perspective="find_holes",confirmDegraded=true},owner:true)).Code);
    }
}
