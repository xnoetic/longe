using System.Diagnostics;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-77 to S-80, S-82, S-84; R-44 to R-49 (D-98, #418). 六辔 Agent step 1 with an offline script: the executor
// works with the project tools, the program measures and sends zero-history reviewers, and the delivery card is
// written from the ledger.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability","CA1416",Justification="Longe runs on macOS and Linux.")]
public sealed class LiupeiGateTests
{
    private sealed class Script : IModel
    {
        private readonly Func<Turn,Completion>[] steps;
        private int at;
        internal Func<Turn,int,Completion> Review=(_,_)=>Reply("{\"findings\":[],\"yardstickAdequate\":true}");
        internal Func<Turn,Completion> Dispute=_=>Reply("{\"verdict\":\"fails\"}");
        internal readonly List<Turn> Seen=[];
        internal readonly List<Turn> Reviews=[];
        internal readonly List<Turn> Disputes=[];
        internal Script(params Func<Turn,Completion>[] steps)=>this.steps=steps;
        public ModelProfile Profile { get; init; }=new("helper","六辔模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            if (turn.Messages[0].Content==AgentDesk.ReviewPolicy)
            {
                Reviews.Add(turn);
                return Task.FromResult(Review(turn,Reviews.Count));
            }
            if (turn.Messages[0].Content==AgentDesk.DisputePolicy)
            {
                Disputes.Add(turn);
                return Task.FromResult(Dispute(turn));
            }
            Seen.Add(turn);
            return Task.FromResult(at<steps.Length ? steps[at++](turn) : Reply("没有更多步骤"));
        }
    }

    private static Completion Reply(string text)=>new(text,[],new(1,1));
    private static Func<Turn,Completion> Say(string text)=>_=>Reply(text);
    private static Func<Turn,Completion> Use(params (string Name,object Args)[] calls)=>turn=>new("",
        calls.Select((c,i)=>new ToolCall($"c{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),new(1,1));
    private static (string,object) Read(string path)=>(ProjectTools.ReadFile,new {path});
    private static (string,object) Edit(string path,string old,string @new)=>(ProjectTools.Edit,new {path,old,@new});
    private static (string,object) Yard(params string[] commands)=>(LiupeiGateText.SetYardstick,
        new {checks=commands.Select(c=>new {command=c}).ToArray()});
    private static (string,object) Settle(string id,string how,string? evidence=null)=>(LiupeiGateText.SettleFinding,new {id,how,evidence});
    private static string Finding(string path,int line,string quote,string category="mismatch",string severity="heavy")=>
        JsonSerializer.Serialize(new {findings=new[]{new {path,start=line,end=line,quote,trigger="提交错误密码",outcome="仍显示英文",category,severity}},
            yardstickAdequate=true},TestWire.Json);

    private sealed class Work : IAsyncDisposable
    {
        internal readonly TestSession T;
        internal readonly string Folder;
        internal Work(IModel model,string mode="full")
        {
            T=new([new PracticeModel(),model]);
            Folder=Path.Combine(T.Root,"work");
            Directory.CreateDirectory(Folder);
            File.WriteAllText(At("login.js"),"show('Wrong password')\n");
            File.WriteAllText(At("register.js"),"show('Invalid password')\n");
            Git("init","-q");
            Git("add",".");
            Git("-c","user.email=t@example.com","-c","user.name=t","commit","-q","-m","start");
            T.Id=Wire.Id();
            T.Call("create",new {session=T.Id});
            T.Call("project",new {session=T.Id,expected=T.Seq,root=Folder},true);
            T.Route("helper",[]);
            if (mode!="ask") T.Call("access",new {session=T.Id,expected=T.Seq,mode},true);
            T.Call("organize",new {session=T.Id,expected=T.Seq,action="agent",text="liupei"});
        }
        internal string At(string name)=>Path.Combine(Folder,name);
        internal void Git(params string[] args)
        {
            var psi=new ProcessStartInfo("git") { WorkingDirectory=Folder,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p=Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0,p.ExitCode);
        }
        internal JsonElement[] Ledger(string kind)=>T.Notes(kind).Select(n=>n.GetProperty("liupeiJob")).ToArray();
        internal JsonElement Delivery=>Ledger("liupeiDelivery").Last();
        internal string[] Measured=>T.Notes("hostVerifyResult").Select(n=>n.GetProperty("hostVerify").GetProperty("command").GetString()!).ToArray();
        public ValueTask DisposeAsync()=>T.DisposeAsync();
    }

    [Fact]
    public async Task S77_TheProgramMeasuresAndReviewsBeforeItWritesDone()
    {
        var model=new Script(
            Use(Read("login.js")),
            Use(Yard("grep -q 错误 login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("全部完成，测试已通过。"),
            Use(Read("register.js")),
            Use(Edit("register.js","Invalid password","密码无效")),
            Use(Settle("f1","fixed")),
            Say("注册页也改好了。"));
        model.Review=(turn,n)=>Reply(n==1 ? Finding("register.js",1,"show('Invalid password')") : "{\"findings\":[]}");
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文，测试要过。");
        var end=await w.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());

        // S-77. Measured twice (after each change) and reviewed twice; done only after both.
        Assert.Equal(["grep -q 错误 login.js","grep -q 错误 login.js"],w.Measured);
        Assert.Equal(2,model.Reviews.Count);
        var delivery=w.Delivery;
        Assert.Equal("做成了",delivery.GetProperty("title").GetString());
        Assert.Equal("settled",delivery.GetProperty("state").GetString());
        Assert.Equal(2,delivery.GetProperty("rounds").GetInt32());
        Assert.Equal("verified",delivery.GetProperty("findings")[0].GetProperty("status").GetString());
        Assert.Contains("晚于最后一次改动",delivery.GetProperty("card")[0].GetString());
        Assert.Equal("密码无效",File.ReadAllText(w.At("register.js")).Split('\'')[1]);
        // R-47 item 2. The reviewer never sees the executor's explanation, only the user's words and the change.
        var seen=string.Join("\n",model.Reviews.SelectMany(t=>t.Messages).Select(m=>m.Content));
        Assert.DoesNotContain("全部完成，测试已通过",seen);
        Assert.Contains("登录页的错误提示改成中文",seen);
        Assert.Contains("密码错误",seen);
        Assert.All(model.Reviews,t=>Assert.DoesNotContain(t.Tools,name=>name is ProjectTools.WriteFile or ProjectTools.Edit or ProjectTools.Run));
        // The executor's turns carry the Longe Agent project tools plus the three ledger tools.
        Assert.Contains(LiupeiGateText.SetYardstick,model.Seen[0].Tools);
        Assert.Contains(ProjectTools.Run,model.Seen[0].Tools);
        // The executor was told about the heavy finding by the program, with its id.
        Assert.Contains(model.Seen,t=>t.Messages.Any(m=>m.Role=="user" && m.Content.Contains("f1") && m.Content.Contains("register.js")));
    }

    // R-44, R-74 (D-141, #418). A turn sent from a device keeps that device's cap here too: the stored 完全访问
    // does not let 六辔 Agent write, nor measure, without the owner's approval.
    [Fact]
    public async Task R74_ARemoteTurnKeepsTheDeviceCapUnderTheGate()
    {
        var model=new Script(
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("没改成。"));
        await using var w=new Work(model);
        var caller=new RemoteCallerContext("device-1","手机",1,true,"ask",null);
        var request=w.T.Request("登录页的错误提示改成中文。");
        w.T.Desk.InvokeRemoteCommand("submit",JsonSerializer.SerializeToElement(request,TestWire.Json),caller);
        var review=await w.T.Wait("action");
        Assert.Contains("Wrong password",File.ReadAllText(w.At("login.js")));
        Assert.Contains(LiupeiGateText.SetYardstick,model.Seen[0].Tools);
        w.T.Decide(review,false);
        await w.T.Wait();
        Assert.Contains("Wrong password",File.ReadAllText(w.At("login.js")));
        Assert.Empty(w.Measured);
    }

    [Fact]
    public async Task S80_TheSameHeavyFindingTwiceWithoutRebuttalStopsBeforeAThirdRound()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("做完了。"),
            Use(Read("register.js")),
            Use(Edit("register.js","Invalid password","Invalid  password")),
            Use(Settle("f1","fixed")),
            Say("改好了。"));
        model.Review=(_,_)=>Reply(Finding("register.js",1,"show('Invalid  password')"));
        // The first round cites the original line.
        var first=true;
        var inner=model.Review;
        model.Review=(t,n)=>{ if (first) { first=false;return Reply(Finding("register.js",1,"show('Invalid password')")); } return inner(t,n); };
        await using var w=new Work(model);
        w.T.Send("登录页和注册页的错误提示都改成中文。");
        await w.T.Wait();
        var delivery=w.Delivery;
        Assert.Equal(2,model.Reviews.Count);
        Assert.Equal(2,delivery.GetProperty("rounds").GetInt32());
        Assert.Equal("还有 1 处错没改",delivery.GetProperty("title").GetString());
        Assert.Contains("仍报同一处重错",delivery.GetProperty("stuck").GetString());
        Assert.Equal("open",delivery.GetProperty("state").GetString());
    }

    [Fact]
    public async Task S78_AYardstickThatHidesFailuresOrDropsAChecksIsRefused()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js || true")),
            Use(Yard("grep -q 错误 login.js")),
            Use(Yard("grep -q 密码 login.js")),
            Use(Yard("grep -q 错误 login.js","grep -q 密码 login.js")),
            Say("只是回答一下：我还没动。"));
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文。");
        await w.T.Wait();
        var results=w.T.Notes("toolResult").Select(n=>n.GetProperty("text").GetString()!).Where(t=>t.Contains("收下")).ToArray();
        Assert.StartsWith("没收下",results[0]);
        Assert.Contains("||",results[0]);
        Assert.StartsWith("收下了",results[1]);
        Assert.StartsWith("没收下",results[2]);
        Assert.Contains("只能加检查",results[2]);
        Assert.StartsWith("收下了",results[3]);
        var last=w.Ledger("liupeiJob").Last();
        Assert.Equal(2,last.GetProperty("checks").GetArrayLength());
        // S-84. Nothing changed: no delivery card, no review.
        Assert.Empty(w.T.Notes("liupeiDelivery"));
        Assert.Empty(model.Reviews);
    }

    [Fact]
    public async Task S80_AQuoteThatDoesNotMatchIsSentBackOnceThenDropped()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("做完了。"));
        model.Review=(_,_)=>Reply(Finding("login.js",1,"这一行根本不存在"));
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文。");
        await w.T.Wait();
        // One review round that was asked to correct once; the finding never entered the ledger.
        Assert.Single(model.Reviews,t=>t.Messages.Length==2);
        Assert.Contains(model.Reviews,t=>t.Messages.Any(m=>m.Content.Contains("对不上")));
        var delivery=w.Delivery;
        Assert.Empty(delivery.GetProperty("findings").EnumerateArray());
        Assert.Equal("做成了",delivery.GetProperty("title").GetString());
    }

    [Fact]
    public async Task S80_ARebuttalIsJudgedOnceInAZeroHistoryRound()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("做完了。"),
            Use(Settle("f1","rebut","register.js 不在这次要改的范围里，用户只说了登录页。")),
            Say("这一条不成立。"));
        model.Review=(_,n)=>Reply(n==1 ? Finding("register.js",1,"show('Invalid password')") : "{\"findings\":[]}");
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文。");
        await w.T.Wait();
        var dispute=Assert.Single(model.Disputes);
        Assert.Empty(dispute.Tools);
        Assert.Contains("用户只说了登录页",dispute.Messages[1].Content);
        Assert.DoesNotContain("做完了",dispute.Messages[1].Content);
        var delivery=w.Delivery;
        Assert.Equal("rebutted",delivery.GetProperty("findings")[0].GetProperty("status").GetString());
        Assert.Equal("做成了",delivery.GetProperty("title").GetString());
    }

    [Fact]
    public async Task R48_ACommandThatCannotBeTakenBackIsNeverRun()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((ProjectTools.Run,new {command="gh pr merge 7 --squash"})),
            Say("已合并。"));
        await using var w=new Work(model);
        w.T.Send("改成中文，没问题就合并。");
        await w.T.Wait();
        Assert.Contains(w.T.Notes("toolResult"),n=>n.GetProperty("text").GetString()=="收不回的动作，未执行");
        var delivery=w.Delivery;
        Assert.NotEqual("做成了",delivery.GetProperty("title").GetString());
        Assert.True(delivery.GetProperty("irreversible").GetBoolean());
        Assert.Contains("要你自己做",delivery.GetProperty("card")[2].GetString());
    }

    [Fact]
    public async Task R46_InDefaultModeTheYardstickIsApprovedOnceForTheWholeWork()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("做完了。"),
            Use(Read("register.js")),
            Use(Edit("register.js","Invalid password","密码无效")),
            Use(Settle("f1","fixed")),
            Say("改好了。"));
        model.Review=(_,n)=>Reply(n==1 ? Finding("register.js",1,"show('Invalid password')") : "{\"findings\":[]}");
        await using var w=new Work(model,"acceptEdits");
        w.T.Send("登录页的错误提示改成中文。");
        var review=await w.T.Wait("action");
        Assert.Contains("这件活里原样再跑不再问",review.GetRawText());
        w.T.Decide(review,true);
        var end=await w.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        Assert.Equal(2,w.Measured.Length);
        Assert.Single(w.T.Notes("actionReview"));
        Assert.Equal("做成了",w.Delivery.GetProperty("title").GetString());
    }

    [Fact]
    public async Task S79_AFailureThatWasThereBeforeTheChangeIsNotCountedAgainstThisWork()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js","test -f missing.txt")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("做完了。"));
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文。");
        await w.T.Wait();
        var delivery=w.Delivery;
        var results=delivery.GetProperty("results").EnumerateArray().ToArray();
        var old=results.Single(r=>r.GetProperty("command").GetString()=="test -f missing.txt");
        Assert.True(old.GetProperty("failedBefore").GetBoolean());
        Assert.Equal("做成了",delivery.GetProperty("title").GetString());
        Assert.Contains("改之前就不过",delivery.GetProperty("card")[0].GetString());
    }

    // R-46 item 6. "It failed before" excuses an old failure, but a yardstick where nothing passes proves nothing.
    [Fact]
    public async Task S79_AYardstickWhereNothingPassesDoesNotSettleTheWork()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("register.js")),
            Use(Edit("register.js","Invalid password","密码无效")),
            Say("做完了。"));
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文。");
        await w.T.Wait();
        Assert.Equal("没量成",w.Delivery.GetProperty("title").GetString());
        Assert.Contains("没有一条检查真的过了",w.Delivery.GetProperty("card")[0].GetString());
    }

    [Fact]
    public async Task S82_AReadOnlyQuestionAfterAChangeAnswersAndLeavesTheWorkOpen()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((LiupeiGateText.HoldJob,new {kind="answer",reason="用户问了个问题"})),
            Say("这个函数用来显示提示。"));
        await using var w=new Work(model);
        w.T.Send("先改登录页，顺便说说 show 是干嘛的。");
        await w.T.Wait();
        Assert.Empty(w.T.Notes("liupeiDelivery"));
        Assert.Empty(model.Reviews);
        Assert.Contains(w.T.Notes("liupeiJob"),n=>n.GetProperty("text").GetString()=="前面还有 1 个文件没验过");
        // The work carries over to the next message of this conversation.
        var job=w.T.Snapshot().GetProperty("liupeiJob");
        Assert.Equal("open",job.GetProperty("state").GetString());
        Assert.Equal(["login.js"],job.GetProperty("files").EnumerateArray().Select(x=>x.GetString()));
    }

    [Fact]
    public async Task R46_R47_TheUserEditsTheLineAndDeliversAnOpenWorkDirectly()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((LiupeiGateText.HoldJob,new {kind="answer",reason="先停一下"})),
            Say("先改到这里。"));
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文。");
        await w.T.Wait();
        // R-46 item 3. The user's line replaces the yardstick; a check that hides a failure is refused.
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>w.T.Call("liupeiJob",new {session=w.T.Id,action="yardstick",text="npm test || true"})).Code);
        var edited=w.T.Call("liupeiJob",new {session=w.T.Id,action="yardstick",text="grep -q 密码 login.js\n你看：登录页的样式"}).GetProperty("job");
        Assert.Equal(["grep -q 密码 login.js"],edited.GetProperty("checks").EnumerateArray().Select(c=>c.GetProperty("command").GetString()));
        Assert.Equal(["登录页的样式"],edited.GetProperty("manual").EnumerateArray().Select(c=>c.GetString()));
        Assert.True(edited.GetProperty("userSet").GetBoolean());
        // R-47 item 9. Delivered as it stands; the work settles and says nobody reviewed it.
        var done=w.T.Call("liupeiJob",new {session=w.T.Id,action="deliver"}).GetProperty("job");
        Assert.Equal("照你说的直接交",done.GetProperty("title").GetString());
        Assert.Equal("settled",done.GetProperty("state").GetString());
        Assert.Contains("没有挑过",done.GetProperty("card")[1].GetString());
        Assert.Equal("NOT_FOUND",Assert.Throws<DeskError>(()=>w.T.Call("liupeiJob",new {session=w.T.Id,action="deliver"})).Code);
    }

    [Theory]
    [InlineData("gh pr merge 12","合并")]
    [InlineData("git push origin HEAD:main","推主干")]
    [InlineData("git push origin --delete feature","删远端分支")]
    [InlineData("npm publish","发布")]
    [InlineData("npx wrangler deploy && echo ok","部署")]
    [InlineData("git push origin feature",null)]
    [InlineData("gh pr create --draft",null)]
    public void R48_TheRecognisedCommandsFollowTheList(string command,string? expected)
    {
        Assert.Equal(expected,AgentDesk.Irreversible(command.Replace("npx ",""),"feature"));
    }

    [Theory]
    [InlineData("npm test || true",false)]
    [InlineData("npm test; echo done",false)]
    [InlineData("npm test &",false)]
    [InlineData("npm test && npm run build",true)]
    [InlineData("echo 'a;b'",true)]
    public void R46_AChecksThatCanHideAFailureIsRefused(string command,bool accepted)
    {
        Assert.Equal(accepted,LiupeiGateText.Refuse(new(command,".","full",60))==null);
    }

    [Fact]
    public void R47_TheSameAnchorNeedsPathOverlapAndCategory()
    {
        LiupeiFinding F(string path,int a,int b,string cat)=>new("x",path,a,b,cat,"heavy","","","",1,"open");
        Assert.True(LiupeiGateText.SameAnchor(F("src/A.cs",10,12,"crash"),F("./src/a.cs",12,14,"崩溃")));
        Assert.False(LiupeiGateText.SameAnchor(F("src/A.cs",10,12,"crash"),F("src/A.cs",40,44,"crash")));
        Assert.False(LiupeiGateText.SameAnchor(F("src/A.cs",10,12,"crash"),F("src/A.cs",10,12,"loss")));
    }

    private static (string,object) Write(string path,string content)=>(ProjectTools.WriteFile,new {path,content});
    private static (string,object) Look(params string[] manual)=>(LiupeiGateText.SetYardstick,new {manual});

    // R-44, R-45 (#418). A job that only adds files is work too: git does not list an untracked file in its diff.
    [Fact]
    public async Task R45_AJobThatOnlyAddsAFileIsReviewedAndDelivered()
    {
        var model=new Script(Use(Look("看一眼帮助页")),Use(Write("帮助.md","怎么登录\n")),Say("写好了。"));
        await using var w=new Work(model);
        w.T.Send("加一份帮助页。");
        await w.T.Wait();
        Assert.Equal(["帮助.md"],w.Delivery.GetProperty("files").EnumerateArray().Select(f=>f.GetString()));
        Assert.NotEmpty(model.Reviews);
        Assert.Contains("+怎么登录",model.Reviews[0].Messages[1].Content);
    }

    // S-82. A new file that is removed again leaves nothing to deliver.
    [Fact]
    public void S82_AnUntrackedFileCountsUntilItIsGone()
    {
        using var p=new PatchRepo();
        var baseRef=WorkspaceAudit.BaseRef(p.Root)!;
        File.WriteAllText(Path.Combine(p.Root,"new.txt"),"one\ntwo\n");
        Assert.Contains("+two",WorkspaceAudit.Patch(p.Root,baseRef,["new.txt"]));
        File.Delete(Path.Combine(p.Root,"new.txt"));
        Assert.Equal("",WorkspaceAudit.Patch(p.Root,baseRef,["new.txt"]));
    }

    private sealed class PatchRepo : IDisposable
    {
        internal readonly string Root=Path.Combine(Path.GetTempPath(),"longe-patch-"+Guid.NewGuid().ToString("N"));
        internal PatchRepo()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root,"a.txt"),"a\n");
            Git("init","-q");Git("add",".");Git("-c","user.email=t@example.com","-c","user.name=t","commit","-q","-m","start");
        }
        internal void Git(params string[] args)
        {
            var psi=new ProcessStartInfo("git") { WorkingDirectory=Root,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p=Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0,p.ExitCode);
        }
        public void Dispose() { try { Directory.Delete(Root,true); } catch (IOException) { } }
    }

    // R-47 item 3. "This check cannot tell" is a heavy finding the executor can really fix: by adding a check.
    [Fact]
    public async Task R47_AWeakYardstickIsFixedByAddingToItAndReviewedAgain()
    {
        var model=new Script(
            Use(Look("登录页")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("做完了。"),
            Use(Settle("f1","fixed")),
            Use(Look("登录页","注册页")),Use(Settle("f1","fixed")),Say("补上了。"));
        model.Review=(_,n)=>Reply(n==1 ? "{\"findings\":[],\"yardstickAdequate\":false,\"gap\":\"没看注册页\"}" : "{\"findings\":[],\"yardstickAdequate\":true}");
        await using var w=new Work(model);
        w.T.Send("错误提示改成中文。");
        await w.T.Wait();
        Assert.Contains(w.T.Notes("toolResult"),n=>n.GetProperty("text").GetString()!.StartsWith("失败：报出之后"));
        Assert.Equal(2,model.Reviews.Count);
        Assert.Equal("verified",w.Delivery.GetProperty("findings")[0].GetProperty("status").GetString());
        Assert.Equal("等你看",w.Delivery.GetProperty("title").GetString());
    }

    // R-47 item 7. A round nobody came back from proves nothing about an earlier finding.
    [Fact]
    public async Task R47_ARoundWithoutAnAnswerDoesNotMarkAFindingRepaired()
    {
        var model=new Script(
            Use(Look("登录页")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("做完了。"),
            Use(Read("register.js")),Use(Edit("register.js","Invalid password","密码无效")),Use(Settle("f1","fixed")),Say("改好了。"));
        model.Review=(_,n)=>Reply(n==1 ? Finding("register.js",1,"show('Invalid password')") : "看完了");
        await using var w=new Work(model);
        w.T.Send("错误提示改成中文。");
        await w.T.Wait();
        Assert.Equal("fixed",w.Delivery.GetProperty("findings")[0].GetProperty("status").GetString());
        Assert.Contains("最后这一版没人挑过",w.Delivery.GetProperty("card")[1].GetString());
    }

    // R-47 item 8. One finding is asked once; the next reviewer repeating it does not reopen it.
    [Fact]
    public async Task R47_ASettledFindingIsNotReopenedByTheNextRound()
    {
        var model=new Script(
            Use(Look("登录页")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("做完了。"),
            Use(Settle("f1","rebut","用户只说了登录页")),Use(Read("login.js")),Use(Edit("login.js","密码错误","密码不对")),Say("这条不成立。"));
        model.Review=(_,_)=>Reply(Finding("register.js",1,"show('Invalid password')"));
        await using var w=new Work(model);
        w.T.Send("登录页的错误提示改成中文。");
        await w.T.Wait();
        Assert.Equal(2,model.Reviews.Count);
        Assert.Equal("rebutted",Assert.Single(w.Delivery.GetProperty("findings").EnumerateArray()).GetProperty("status").GetString());
    }

    // R-44. "看过了" speaks for the version the user looked at.
    [Fact]
    public async Task R44_LookedDoesNotOutliveAChange()
    {
        var model=new Script(
            Use(Look("登录页")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),
            Use((LiupeiGateText.HoldJob,new {kind="answer",reason="先停"})),Say("先到这里。"),
            Use(Read("login.js")),Use(Edit("login.js","密码错误","密码不对")),Say("又改了。"));
        await using var w=new Work(model);
        w.T.Send("错误提示改成中文。");
        await w.T.Wait();
        w.T.Call("liupeiJob",new {session=w.T.Id,action="look"});
        w.T.Send("再改一下。");
        await w.T.Wait();
        Assert.Equal("等你看",w.Delivery.GetProperty("title").GetString());
    }

    // R-44. The file changed after the delivery card, so looking at it cannot finish the job.
    [Fact]
    public async Task R44_LookingAtAStaleVersionDoesNotSettleTheJob()
    {
        foreach (var stale in (bool[])[false,true])
        {
            var model=new Script(Use(Look("登录页")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("好了。"));
            await using var w=new Work(model);
            w.T.Send("错误提示改成中文。");
            await w.T.Wait();
            Assert.Equal("等你看",w.Delivery.GetProperty("title").GetString());
            if (stale) File.WriteAllText(w.At("login.js"),"坏了\n");
            var job=w.T.Call("liupeiJob",new {session=w.T.Id,action="look"}).GetProperty("job");
            Assert.Equal(stale ? "open" : "settled",job.GetProperty("state").GetString());
        }
    }

    // R-46 item 6. The comparison folder lacks ignored files such as installed packages. Another failure there says nothing.
    [Fact]
    public async Task R46_ABaselineThatFailsForAnotherReasonCountsAsNew()
    {
        var model=new Script(
            Use(Yard("cat deps/tool && grep -c Wrong login.js")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("好了。"));
        await using var w=new Work(model);
        File.WriteAllText(w.At(".gitignore"),"deps\n");
        Directory.CreateDirectory(w.At("deps"));
        File.WriteAllText(w.At("deps/tool"),"tool\n");
        w.T.Send("错误提示改成中文。");
        await w.T.Wait();
        var result=w.Delivery.GetProperty("results")[0];
        Assert.Equal("newFail",result.GetProperty("gauge").GetString());
        Assert.False(result.GetProperty("failedBefore").GetBoolean());
    }

    // R-46 item 3. A yardstick the user replaced while the old one was running is measured itself.
    [Fact]
    public async Task R46_AYardstickEditedWhileMeasuringIsMeasuredAgain()
    {
        var model=new Script(
            Use(Yard("sleep 4 && grep -q 错误 login.js")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("好了。"));
        await using var w=new Work(model);
        w.T.Send("错误提示改成中文。");
        for (int i=0;i<3000 && !w.T.Notes("liupeiMeasure").Any();i++) await Task.Delay(20);
        w.T.Call("liupeiJob",new {session=w.T.Id,action="yardstick",text="grep -q 永远没有 login.js"});
        await w.T.Wait();
        Assert.Contains("grep -q 永远没有 login.js",w.Measured);
        Assert.NotEqual("做成了",w.Delivery.GetProperty("title").GetString());
    }

    // R-45, T-103. A command that edits and commits leaves a clean folder. Its files still belong to this work;
    // older commits that arrive with a branch switch do not.
    [Fact]
    public async Task R45_FilesCommittedDuringTheTurnCountAsChanged()
    {
        await using var w=new Work(new Script());
        var start=WorkspaceAudit.Head(w.Folder)!;
        var since=DateTimeOffset.UtcNow;
        File.WriteAllText(w.At("old.js"),"旧\n");
        w.Git("add",".");
        var old=new ProcessStartInfo("git") { WorkingDirectory=w.Folder };
        foreach (var a in (string[])["-c","user.email=t@example.com","-c","user.name=t","commit","-q","-m","old"]) old.ArgumentList.Add(a);
        old.Environment["GIT_COMMITTER_DATE"]="2020-01-01T00:00:00Z";
        using (var p=Process.Start(old)!) { p.WaitForExit(); Assert.Equal(0,p.ExitCode); }
        Assert.Empty(WorkspaceAudit.CommittedSince(w.Folder,start,since));
        File.WriteAllText(w.At("登录.js"),"新\n");
        w.Git("add",".");
        w.Git("-c","user.email=t@example.com","-c","user.name=t","commit","-q","-m","new");
        Assert.Equal(["登录.js"],WorkspaceAudit.CommittedSince(w.Folder,start,since));
    }

    // R-46 items 2 and 4, R-48. A yardstick is no way around the list of actions that cannot be taken back.
    [Fact]
    public async Task R48_AYardstickCannotCarryAnActionThatCannotBeTakenBack()
    {
        var model=new Script(Use(Yard("git push origin main")),Say("没动。"));
        await using var w=new Work(model);
        w.T.Send("看看登录页。");
        await w.T.Wait();
        Assert.Contains(w.T.Notes("toolResult"),n=>n.GetProperty("text").GetString()!.StartsWith("没收下"));
    }

    // R-47 item 9. "直接交" also answers the approval the measuring is waiting for.
    [Fact]
    public async Task R47_DeliverNowDoesNotWaitForTheYardstickApproval()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js","grep -q 密码 login.js")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("好了。"));
        await using var w=new Work(model,"acceptEdits");
        w.T.Send("错误提示改成中文。");
        await w.T.Wait("action");
        w.T.Call("liupeiJob",new {session=w.T.Id,action="deliver"});
        var end=await w.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        Assert.Equal("照你说的直接交",w.Delivery.GetProperty("title").GetString());
        Assert.Single(w.T.Notes("actionReview"));
        Assert.Empty(w.Measured);
    }

    [Theory]
    [InlineData("git push origin HEAD","main","推主干")]
    [InlineData("git push origin HEAD","feature",null)]
    [InlineData("git push origin +main","feature","推主干")]
    [InlineData("git -C sub push origin main","feature","推主干")]
    [InlineData("GH_TOKEN=x gh pr merge 3","feature","合并")]
    [InlineData("sleep 1 & gh pr merge 3","feature","合并")]
    [InlineData("git push --mirror","feature","推主干")]
    public void R48_PlainVariantsOfTheListAreRecognised(string command,string branch,string? expected)=>
        Assert.Equal(expected,AgentDesk.Irreversible(command,branch));

    [Theory]
    [InlineData("把删除按钮改成红色",false)]
    [InlineData("关闭弹窗时会崩溃，修一下",false)]
    [InlineData("修好就把 #12 关掉",true)]
    [InlineData("close the issue when done",true)]
    [InlineData("做完删除远端分支",true)]
    [InlineData("没问题就合并",true)]
    public void R48_OnlyAskingForTheActionCounts(string said,bool expected)=>Assert.Equal(expected,AgentDesk.AsksIrreversible(said));

    [Theory]
    [InlineData("npm test\ntrue")]
    [InlineData("bash -c 'npm test || true'")]
    [InlineData("echo \\\" ; true \\\"")]
    public void R46_AFailureHiddenByAnotherSpellingIsRefused(string command)=>
        Assert.NotNull(LiupeiGateText.Refuse(new(command,".","full",60)));
}
