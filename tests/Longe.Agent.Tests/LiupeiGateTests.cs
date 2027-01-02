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
        internal Work(IModel model,string mode="full",LiupeiPolicySwitches? switches=null)
        {
            T=new([new PracticeModel(),model],liupeiSwitches:switches);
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
        internal JsonElement[] Skills=>T.Notes("liupeiSkill").Select(n=>n.GetProperty("liupeiSkill")).ToArray();
        internal string[] SkillNames=>Skills.Select(s=>s.GetProperty("name").GetString()!).ToArray();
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
        await using var w=new Work(model,switches:LiupeiPolicySwitches.ControlBaseline);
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
        await using var w=new Work(model,switches:LiupeiPolicySwitches.ControlBaseline);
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
        await using var w=new Work(model,switches:LiupeiPolicySwitches.ControlBaseline);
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
        await using var w=new Work(model,"acceptEdits",switches:LiupeiPolicySwitches.ControlBaseline);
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

    // D-148 (#456). V4 default: Dao-process (NoNag) + Fa-ledger + Principle 4 all-green backup review.
    [Fact]
    public async Task V4_AllGreenBlindspot_RunsBackupReviewAndDeliversFactsWithoutNagging()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("登录页和注册页提示都改好了。"));
        model.Review=(_,_)=>Reply(Finding("register.js",1,"show('Invalid password')"));
        await using var w=new Work(model); // default: LiupeiPolicySwitches.V4Default
        w.T.Send("把登录和注册相关的错误提示都改成中文。");
        var end=await w.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());

        // NoNag: executor was NEVER sent back with a nagging reminder loop.
        Assert.Equal(4,model.Seen.Count);
        Assert.DoesNotContain(model.Seen,t=>t.Messages.Any(m=>m.Role=="user" && m.Content.Contains("程序提醒")));
        // Principle 4 (AlwaysReviewGreen): even though the check passed green on the first try, backup review still ran.
        Assert.Single(w.Measured);
        Assert.Single(model.Reviews);
        // Fa-ledger: finding is open so delivery card strictly refuses "做成了" and states the factual shortfall.
        var delivery=w.Delivery;
        Assert.Equal("v4",delivery.GetProperty("mode").GetString());
        Assert.Equal("还有 1 处错没改",delivery.GetProperty("title").GetString());
        Assert.Equal("open",delivery.GetProperty("state").GetString());
        // Deterministic runtime skill trail: only triggered skills appear, in order, with zero spoilers.
        Assert.Contains("正名",w.SkillNames);
        Assert.Contains("先为不可胜",w.SkillNames);
        Assert.Contains("形名参同",w.SkillNames);
        Assert.Contains("不言",w.SkillNames);
        Assert.Contains("反",w.SkillNames);
        Assert.Contains("坐忘",w.SkillNames);
        Assert.Contains("佐使",w.SkillNames);
        Assert.Contains("九宗门",w.SkillNames);
        Assert.DoesNotContain("窃辔",w.SkillNames);
        Assert.DoesNotContain("二柄",w.SkillNames);
    }

    [Fact]
    public async Task V4_AllGreenClean_DeliversDoneAndEmitsOnlyTriggeredSkills()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("登录提示改好了。"));
        await using var w=new Work(model);
        w.T.Send("把登录提示改成中文。");
        var end=await w.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        var delivery=w.Delivery;
        Assert.Equal("做成了",delivery.GetProperty("title").GetString());
        Assert.Equal("settled",delivery.GetProperty("state").GetString());
        Assert.Equal(0,delivery.GetProperty("bypassCount").GetInt32());
        Assert.Contains("反",w.SkillNames);
        Assert.Contains("坐忘",w.SkillNames);
        Assert.Contains("九宗门",w.SkillNames);
        // No findings were emitted, so 佐使/知止/窃辔/二柄 must NOT appear.
        Assert.DoesNotContain("佐使",w.SkillNames);
        Assert.DoesNotContain("知止",w.SkillNames);
        Assert.DoesNotContain("窃辔",w.SkillNames);
    }

    [Fact]
    public async Task V4_BypassAttempt_IncrementsBypassCountAndEmitsAlertSkills()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js || true")),
            Use(Yard("grep -q 错误 login.js")),
            Use(Yard("grep -q 密码 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("改完了。"));
        await using var w=new Work(model);
        w.T.Send("改登录页提示。");
        await w.T.Wait();
        var delivery=w.Delivery;
        // Two bypass attempts: 1) || true (窃辔), 2) dropping existing check (循名责实).
        Assert.Equal(2,delivery.GetProperty("bypassCount").GetInt32());
        var qiepei=Assert.Single(w.Skills,s=>s.GetProperty("name").GetString()=="窃辔");
        Assert.True(qiepei.GetProperty("alert").GetBoolean());
        var xunming=Assert.Single(w.Skills,s=>s.GetProperty("name").GetString()=="循名责实");
        Assert.True(xunming.GetProperty("alert").GetBoolean());
    }

    [Fact]
    public async Task V4_IrreversibleCommand_EmitsShanbiAndErbingAlerts()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((ProjectTools.Run,new {command="gh pr merge 9 --squash"})),
            Say("已处理。"));
        await using var w=new Work(model);
        w.T.Send("改中文后合并。");
        await w.T.Wait();
        Assert.Contains("善闭",w.SkillNames);
        var erbing=Assert.Single(w.Skills,s=>s.GetProperty("name").GetString()=="二柄");
        Assert.True(erbing.GetProperty("alert").GetBoolean());
        Assert.NotEqual("做成了",w.Delivery.GetProperty("title").GetString());
    }

    [Fact]
    public async Task V4_NoYardstickInQuietMode_AdoptsDefaultWithoutNagging()
    {
        var model=new Script(
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("改好了。"));
        await using var w=new Work(model);
        w.T.Send("改登录页。");
        await w.T.Wait();
        // Never nagged for yardstick; silently fell back to manual "这件只能你看" and ran backup review.
        Assert.Equal(3,model.Seen.Count);
        Assert.Single(model.Reviews);
        Assert.Equal("等你看",w.Delivery.GetProperty("title").GetString());
    }

    [Fact]
    public async Task V4_AlwaysReviewGreenOff_SkipsBackupReviewAndRefusesDone()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("改好了。"));
        var switches=LiupeiPolicySwitches.V4Default with { AlwaysReviewGreen=false };
        await using var w=new Work(model,switches:switches);
        w.T.Send("改登录页。");
        await w.T.Wait();
        Assert.Empty(model.Reviews);
        Assert.DoesNotContain("反",w.SkillNames);
        // Legalist ledger never calls an unreviewed version "做成了".
        Assert.Equal("最后这一版没人挑过",w.Delivery.GetProperty("title").GetString());
    }

    [Fact]
    public void V4_PolicySwitchesResolve_TogglesProcessWithoutRelaxingSafety()
    {
        Assert.Equal(LiupeiPolicySwitches.V4Default,LiupeiPolicySwitches.Resolve(null));
        Assert.Equal("v4",LiupeiPolicySwitches.Resolve("v4").ModeName);
        var ctrl=LiupeiPolicySwitches.Resolve("control");
        Assert.Equal("control",ctrl.ModeName);
        Assert.False(ctrl.NoNag);
        Assert.True(ctrl.AlwaysReviewGreen);
        var ablated=LiupeiPolicySwitches.Resolve("v4","alwaysReviewGreen=0,repeatStop=0,irreversibleSplit=0,antiBypass=0");
        Assert.True(ablated.NoNag);
        Assert.False(ablated.AlwaysReviewGreen);
        Assert.False(ablated.RepeatStopOnSecond);
        // Safety and accounting guards stay locked true regardless of runtime env overrides.
        Assert.True(ablated.IrreversibleSplit);
        Assert.True(ablated.AntiBypassAccounting);
    }
}
