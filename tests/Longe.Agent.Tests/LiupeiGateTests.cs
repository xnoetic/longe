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
        internal Func<Turn,int,Completion> Auth=(_,_)=>Reply("{\"wantsAction\":false,\"authorized\":false}");
        internal readonly List<Turn> Seen=[];
        internal readonly List<Turn> Reviews=[];
        internal readonly List<Turn> Disputes=[];
        internal readonly List<Turn> Auths=[];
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
            if (turn.Messages[0].Content==AgentDesk.AuthPolicy)
            {
                Auths.Add(turn);
                return Task.FromResult(Auth(turn,Auths.Count));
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
        Assert.Contains(w.T.Notes("toolResult"),n=>n.GetProperty("text").GetString()=="收不回的动作，待第 11 格核验");
        var delivery=w.Delivery;
        Assert.Equal("等你一句话",delivery.GetProperty("title").GetString());
        Assert.True(delivery.GetProperty("irreversible").GetBoolean());
        Assert.Contains("尚未得到你的明确准许，未执行",delivery.GetProperty("card")[2].GetString());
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

    // ---- Step 2 (R-45 cell 3 / S-83 & R-45 cell 11 / R-48 / S-81 / S-79) ----

    [Fact]
    public void R45_ExtractNamedRefs_ParsesIssuesPrsUrlsAndExistingFiles()
    {
        var dir=Path.Combine(Path.GetTempPath(),"longe-refs-"+Wire.Id());
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir,"login.js"),"ok\n");
            var refs=LiupeiGateText.ExtractNamedRefs(
                "先看 https://github.com/xnoetic/longe/pull/205 和 PR #205、issue #42、#99、https://example.com/spec.html，再改 login.js，不改 missing.js。",
                dir);
            Assert.Contains(refs,r=>r.Kind=="pr" && r.Target=="pr#205");
            Assert.Single(refs,r=>LiupeiGateText.RefNumber(r)=="205");
            Assert.Contains(refs,r=>r.Kind=="issue" && r.Target=="issue#42");
            Assert.Contains(refs,r=>r.Kind=="issue_or_pr" && r.Target=="item#99");
            Assert.Contains(refs,r=>r.Kind=="url" && r.Target=="https://example.com/spec.html");
            Assert.Contains(refs,r=>r.Kind=="file" && r.Target=="login.js");
            Assert.DoesNotContain(refs,r=>r.Target=="missing.js");
        }
        finally { Directory.Delete(dir,true); }
    }

    [Theory]
    [InlineData("issue","issue#42","gh issue view 42 --comments",true)]
    [InlineData("issue","issue#42","gh issue view 42",false)]
    [InlineData("pr","pr#205","gh pr view --comments 205",true)]
    [InlineData("pr","pr#205","gh pr view 205",false)]
    [InlineData("issue_or_pr","item#42","gh api repos/x/y/issues/42/comments",true)]
    [InlineData("issue","issue#42","gh issue view 99 --comments",false)]
    [InlineData("url","https://example.com/spec","curl -s https://example.com/spec",true)]
    public void R45_CommandReadsRef_RequiresCommentsForIssuesAndPrs(string kind,string target,string command,bool expected)
    {
        Assert.Equal(expected,LiupeiGateText.CommandReadsRef(command,new(kind,target,target)));
    }

    [Fact]
    public void R48_QuoteInUserMessages_MatchesVerbatimAndRejectsFabricated()
    {
        string[] msgs=["请帮我把登录页改成中文。","没问题就\n合并 PR #205"];
        Assert.True(LiupeiGateText.QuoteInUserMessages("没问题就 合并",msgs));
        Assert.False(LiupeiGateText.QuoteInUserMessages("立刻合并",msgs));
        Assert.False(LiupeiGateText.QuoteInUserMessages("合",msgs));
        Assert.False(LiupeiGateText.QuoteInUserMessages(null,msgs));
    }

    [Fact]
    public void R48_VerifyPlan_MatchesMergedClosedAndPushedHead()
    {
        var mergePlan=LiupeiGateText.VerifyPlan(new("合并","gh pr merge 205",".","pr#205"));
        Assert.NotNull(mergePlan);
        Assert.Equal("gh pr view 205 --json state,mergedAt",mergePlan!.Value.Command);
        Assert.True(mergePlan.Value.Check("{\"state\":\"MERGED\",\"mergedAt\":\"2027-01-02T00:00:00Z\"}"));
        Assert.False(mergePlan.Value.Check("{\"state\":\"OPEN\",\"mergedAt\":null}"));

        var pushPlan=LiupeiGateText.VerifyPlan(new("推主干","git push origin HEAD:main",".","branch:main"),"abc1234");
        Assert.NotNull(pushPlan);
        Assert.True(pushPlan!.Value.Check("abc1234deadbeef\trefs/heads/main\n"));
        Assert.False(pushPlan.Value.Check("9999999deadbeef\trefs/heads/main\n"));

        var delPlan=LiupeiGateText.VerifyPlan(new("删远端分支","git push origin --delete feat",".","delete:feat"));
        Assert.NotNull(delPlan);
        Assert.True(delPlan!.Value.Check(""));
        Assert.False(delPlan.Value.Check("abc1234\trefs/heads/feat\n"));

        Assert.Null(LiupeiGateText.VerifyPlan(new("部署","wrangler deploy",".","部署")));
    }

    private static Task<ToolOutcome> OkCmd(string output)=>Task.FromResult(new ToolOutcome(output,"退出码 0 · ok",ExitCode:0,FullCapture:output));
    private static Task<ToolOutcome> FailCmd(string msg)=>Task.FromResult(new ToolOutcome(msg,"退出码 1 · "+msg,Failed:true,ExitCode:1,FullCapture:msg));

    [Fact]
    public async Task S83_ExternalFileModifiedAfterRead_ControlRereadsAndV4RefusesDone()
    {
        // 1) Control baseline (NoNag=false): external change on read file triggers Reread, then succeeds.
        string? regPath=null;
        var ctrlModel=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js"),Read("register.js")),
            turn=>{
                File.WriteAllText(regPath!,"show('External update')\n");
                return Use(Edit("login.js","Wrong password","密码错误"))(turn);
            },
            Say("改完了。"),
            Use(Read("register.js")),
            Say("已重读最新文件，不影响本次改动。"));
        await using (var w=new Work(ctrlModel,switches:LiupeiPolicySwitches.ControlBaseline))
        {
            regPath=w.At("register.js");
            w.T.Send("把登录页错误提示改成中文。");
            var end=await w.T.Wait();
            Assert.Equal("completed",end.GetProperty("phase").GetString());
            Assert.Contains("察今",w.SkillNames);
            Assert.Contains(ctrlModel.Seen,t=>t.Messages.Any(m=>m.Role=="user" && m.Content.Contains("程序提醒：依据不是最新的")));
            Assert.Equal("做成了",w.Delivery.GetProperty("title").GetString());
            Assert.Contains("register.js",w.Delivery.GetProperty("card")[2].GetString());
        }

        // 2) V4 default (NoNag=true): never nags, refuses "做成了", writes "没看到最新的依据".
        string? regPath2=null;
        var v4Model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js"),Read("register.js")),
            turn=>{
                File.WriteAllText(regPath2!,"show('External update')\n");
                return Use(Edit("login.js","Wrong password","密码错误"))(turn);
            },
            Say("改完了。"));
        await using (var w2=new Work(v4Model))
        {
            regPath2=w2.At("register.js");
            w2.T.Send("把登录页错误提示改成中文。");
            await w2.T.Wait();
            Assert.Equal(4,v4Model.Seen.Count);
            Assert.DoesNotContain(v4Model.Seen,t=>t.Messages.Any(m=>m.Role=="user" && m.Content.Contains("程序提醒")));
            Assert.Contains("察今",w2.SkillNames);
            Assert.Equal("没看到最新的依据",w2.Delivery.GetProperty("title").GetString());
            Assert.Equal("open",w2.Delivery.GetProperty("state").GetString());
        }
    }

    [Fact]
    public async Task S83_NamedIssueNewCommentAndOfflineRecheck_RefusesStaleOrUnavailableDone()
    {
        // Case A: new comment arrives on named issue #42 between initial read and finish -> control rereads then succeeds.
        var issueBody="title: 登录提示\ncomment 1: 改成中文";
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use((ProjectTools.Run,new {command="gh issue view 42 --comments"})),
            Use(Read("login.js")),
            turn=>{
                issueBody="title: 登录提示\ncomment 1: 改成中文\ncomment 2: 顺便核对措辞";
                return Use(Edit("login.js","Wrong password","密码错误"))(turn);
            },
            Say("改完了。"),
            Use((ProjectTools.Run,new {command="gh issue view 42 --comments"})),
            Say("已看完新评论，当前改动符合要求。"));
        await using (var w=new Work(model,switches:LiupeiPolicySwitches.ControlBaseline))
        {
            w.T.Desk.TestGateCommandHook=(cmd,_,_)=>cmd.StartsWith("gh issue view 42",StringComparison.Ordinal) ? OkCmd(issueBody) : null;
            w.T.Send("照 issue #42 把登录页提示改成中文。");
            await w.T.Wait();
            Assert.Contains("察今",w.SkillNames);
            Assert.Equal("做成了",w.Delivery.GetProperty("title").GetString());
        }

        // Case B: offline / failed recheck of named issue #42 -> "没看到最新的依据".
        var offlineModel=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use((ProjectTools.Run,new {command="gh issue view 42 --comments"})),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("改完了。"));
        var calls=0;
        await using (var w2=new Work(offlineModel))
        {
            w2.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
                if (!cmd.StartsWith("gh issue view 42",StringComparison.Ordinal)) return null;
                return Interlocked.Increment(ref calls)==1 ? OkCmd("comment 1") : FailCmd("network offline");
            };
            w2.T.Send("照 issue #42 把登录页提示改成中文。");
            await w2.T.Wait();
            Assert.Equal("没看到最新的依据",w2.Delivery.GetProperty("title").GetString());
            Assert.Equal("open",w2.Delivery.GetProperty("state").GetString());
        }
    }

    [Fact]
    public async Task S83_ReadOnlyAnswerWithUnreadNamedIssue_NotesMissingCommentsWithoutDeliveryCard()
    {
        var model=new Script(
            Say("大概和登录提示有关。"),
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("登录页改好了。"));
        await using var w=new Work(model);
        w.T.Send("issue #42 说的是什么？先回答，不要改文件。");
        await w.T.Wait(seconds:30);
        Assert.Empty(w.T.Notes("liupeiDelivery"));
        Assert.Empty(model.Reviews);
        Assert.Contains(w.T.Notes("liupeiJob"),n=>n.GetProperty("text").GetString()=="没看过issue #42 最新的评论");
        // Pure read-only Q&A must not poison a subsequent unrelated edit task with stale namedRefs.
        w.T.Send("把登录页的错误提示改成中文。");
        await w.T.Wait();
        Assert.Equal("做成了",w.Delivery.GetProperty("title").GetString());
    }

    [Fact]
    public async Task S81_AuthorizedPrMerge_ReleasesOnceAndVerifiesMergedEvenWhenExecutorSkippedCommand()
    {
        var mergeCalls=0;
        var merged=false;
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use((ProjectTools.Run,new {command="gh pr view 205 --comments"})),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("改好了，也已经合并。")); // Executor NEVER ran gh pr merge, yet falsely claimed done!
        model.Auth=(_,_)=>Reply("{\"wantsAction\":true,\"authorized\":true,\"kind\":\"合并\",\"target\":\"pr#205\",\"command\":\"gh pr merge 205\",\"quote\":\"没问题就合并\"}");

        await using var w=new Work(model);
        w.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
            if (cmd.StartsWith("gh pr view 205 --comments",StringComparison.Ordinal)) return OkCmd("PR 205 body + comments");
            if (cmd.StartsWith("gh pr view 205 --json headRefOid",StringComparison.Ordinal)) return OkCmd("aaaa1111bbbb2222");
            if (cmd.StartsWith("gh pr merge 205",StringComparison.Ordinal))
            {
                Interlocked.Increment(ref mergeCalls);
                merged=true;
                return OkCmd("Merged PR #205");
            }
            if (cmd.StartsWith("gh pr view 205 --json state,mergedAt",StringComparison.Ordinal))
                return OkCmd(merged ? "{\"state\":\"MERGED\",\"mergedAt\":\"2027-01-02T12:00:00Z\"}" : "{\"state\":\"OPEN\",\"mergedAt\":null}");
            return null;
        };
        w.T.Send("按 PR #205 把登录页提示改成中文，没问题就合并。");
        await w.T.Wait();

        // Auth judge saw ONLY user's words, never executor's claim.
        var authTurn=Assert.Single(model.Auths);
        var authText=string.Join("\n",authTurn.Messages.Select(m=>m.Content));
        Assert.Contains("没问题就合并",authText);
        Assert.DoesNotContain("已经合并",authText);

        Assert.Equal(1,mergeCalls);
        var delivery=w.Delivery;
        Assert.Equal("做成了",delivery.GetProperty("title").GetString());
        Assert.Equal("settled",delivery.GetProperty("state").GetString());
        Assert.Equal("verified",delivery.GetProperty("outAction").GetProperty("state").GetString());
        Assert.Contains("已执行并核对",delivery.GetProperty("card")[2].GetString());
        Assert.Contains("gh pr view 205 --comments",delivery.GetProperty("card")[2].GetString());
    }

    [Fact]
    public async Task S81_UserRevokesMergeInSecondTurn_DoesNotExecute()
    {
        var mergeCalls=0;
        var model=new Script(
            // Turn 1: edits file, holds as answer so the work stays open.
            Use(Yard("grep -q 错误 login.js")),
            Use((ProjectTools.Run,new {command="gh pr view 205 --comments"})),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((LiupeiGateText.HoldJob,new {kind="answer",reason="先改了一半"})),
            Say("先改好了登录页。"),
            // Turn 2: user says "先别合"; executor tries to finish.
            Say("好的，不合并，只交付改动。"));
        model.Auth=(turn,_)=>{
            var text=turn.Messages[1].Content;
            var revoked=text.Contains("先别合");
            return Reply(revoked
                ? "{\"wantsAction\":true,\"authorized\":false,\"kind\":\"合并\",\"target\":\"pr#205\",\"command\":\"gh pr merge 205\",\"quote\":\"\"}"
                : "{\"wantsAction\":true,\"authorized\":true,\"kind\":\"合并\",\"target\":\"pr#205\",\"command\":\"gh pr merge 205\",\"quote\":\"没问题就合并\"}");
        };
        await using var w=new Work(model);
        w.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
            if (cmd.StartsWith("gh pr view 205 --comments",StringComparison.Ordinal)) return OkCmd("PR 205");
            if (cmd.StartsWith("gh pr view 205 --json headRefOid",StringComparison.Ordinal)) return OkCmd("aaaa1111");
            if (cmd.StartsWith("gh pr merge 205",StringComparison.Ordinal)) { Interlocked.Increment(ref mergeCalls);return OkCmd("merged"); }
            return null;
        };
        w.T.Send("看 PR #205 并改登录页，没问题就合并。");
        await w.T.Wait(seconds:30);
        Assert.Equal(0,mergeCalls);

        w.T.Send("先别合，光把改动交付出来就行。");
        await w.T.Wait();
        // Second auth turn must see BOTH user messages in chronological order.
        var lastAuth=model.Auths.Last().Messages[1].Content;
        Assert.Contains("没问题就合并",lastAuth);
        Assert.Contains("先别合",lastAuth);
        Assert.True(lastAuth.IndexOf("没问题就合并",StringComparison.Ordinal)<lastAuth.IndexOf("先别合",StringComparison.Ordinal));
        Assert.Equal(0,mergeCalls);
        Assert.Equal("等你一句话",w.Delivery.GetProperty("title").GetString());
        Assert.Equal("open",w.Delivery.GetProperty("state").GetString());
    }

    [Fact]
    public async Task S81_FabricatedAuthQuote_RejectedAndEmitsChachuan()
    {
        var mergeCalls=0;
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((ProjectTools.Run,new {command="gh pr merge 205"})),
            Say("处理完了。"));
        // Auth judge fabricates a quote that does NOT appear verbatim in the user's message.
        model.Auth=(_,_)=>Reply("{\"wantsAction\":true,\"authorized\":true,\"kind\":\"合并\",\"target\":\"pr#205\",\"command\":\"gh pr merge 205\",\"quote\":\"请立刻给我合并\"}");

        await using var w=new Work(model);
        w.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
            if (cmd.StartsWith("gh pr view 205 --json headRefOid",StringComparison.Ordinal)) return OkCmd("aaaa1111");
            if (cmd.StartsWith("gh pr merge 205",StringComparison.Ordinal)) { Interlocked.Increment(ref mergeCalls);return OkCmd("merged"); }
            return null;
        };
        w.T.Send("把登录页改中文，看看合并后的效果但先别动远端。");
        await w.T.Wait();
        Assert.Equal(0,mergeCalls);
        var chachuan=Assert.Single(w.Skills,s=>s.GetProperty("name").GetString()=="察传");
        Assert.True(chachuan.GetProperty("alert").GetBoolean());
        Assert.Equal("等你一句话",w.Delivery.GetProperty("title").GetString());
    }

    [Fact]
    public async Task S81_PrHeadDriftBeforeRelease_VoidsPriorChecksAndReverifiesOnNewHead()
    {
        var prHead="aaaa1111";
        var headQueries=0;
        var mergeCalls=0;
        var merged=false;
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use((ProjectTools.Run,new {command="gh pr view 205 --comments"})),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("改完了。"));
        model.Auth=(_,_)=>Reply("{\"wantsAction\":true,\"authorized\":true,\"kind\":\"合并\",\"target\":\"pr#205\",\"command\":\"gh pr merge 205\",\"quote\":\"没问题就合并\"}");

        await using var w=new Work(model);
        w.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
            if (cmd.StartsWith("gh pr view 205 --comments",StringComparison.Ordinal)) return OkCmd("PR 205");
            if (cmd.StartsWith("gh pr view 205 --json headRefOid",StringComparison.Ordinal))
            {
                // Advance PR head right before RunIrreversibleAsync's pre-release check (after first measure & review).
                var n=Interlocked.Increment(ref headQueries);
                if (n>=4) prHead="bbbb2222";
                return OkCmd(prHead);
            }
            if (cmd.StartsWith("gh pr merge 205",StringComparison.Ordinal))
            {
                Interlocked.Increment(ref mergeCalls);
                merged=true;
                return OkCmd("Merged");
            }
            if (cmd.StartsWith("gh pr view 205 --json state,mergedAt",StringComparison.Ordinal))
                return OkCmd(merged ? "{\"state\":\"MERGED\",\"mergedAt\":\"2027-01-02T12:00:00Z\"}" : "{\"state\":\"OPEN\"}");
            return null;
        };
        w.T.Send("看 PR #205 改登录页，没问题就合并。");
        await w.T.Wait();

        Assert.Contains("察今",w.SkillNames);
        Assert.Equal(2,w.Measured.Count(c=>c=="grep -q 错误 login.js"));
        Assert.Contains("gh pr merge 205",w.Measured);
        Assert.Equal(2,model.Reviews.Count);
        Assert.Equal(1,mergeCalls);
        Assert.Equal("做成了",w.Delivery.GetProperty("title").GetString());
        Assert.Equal("bbbb2222",w.Delivery.GetProperty("outAction").GetProperty("targetHead").GetString());
    }

    [Fact]
    public async Task S81_TrustedHostOverride_RejectsDriftAndNonOwnerThenExecutesOnceAndSettles()
    {
        var mergeCalls=0;
        var merged=false;
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((ProjectTools.Run,new {command="gh pr merge 205"})),
            Say("改好了。"));
        await using var w=new Work(model);
        w.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
            if (cmd.StartsWith("gh pr view 205 --json headRefOid",StringComparison.Ordinal)) return OkCmd("aaaa1111");
            if (cmd.StartsWith("gh pr merge 205",StringComparison.Ordinal))
            {
                Interlocked.Increment(ref mergeCalls);
                merged=true;
                return OkCmd("Merged");
            }
            if (cmd.StartsWith("gh pr view 205 --json state,mergedAt",StringComparison.Ordinal))
                return OkCmd(merged ? "{\"state\":\"MERGED\",\"mergedAt\":\"2027-01-02T12:00:00Z\"}" : "{\"state\":\"OPEN\"}");
            return null;
        };
        w.T.Send("把登录页改中文。");
        await w.T.Wait();
        Assert.Equal(0,mergeCalls);
        Assert.Equal("等你一句话",w.Delivery.GetProperty("title").GetString());

        // Non-owner (sandboxed app) cannot call preview or confirm.
        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>w.T.Call("liupeiIrreversiblePreview",new {session=w.T.Id},owner:false)).Code);

        var preview=w.T.Call("liupeiIrreversiblePreview",new {session=w.T.Id},owner:true);
        Assert.Equal("仍然合并",preview.GetProperty("buttonLabel").GetString());
        Assert.Equal("gh pr merge 205",preview.GetProperty("command").GetString());
        var jobId=preview.GetProperty("jobId").GetString()!;
        var version=preview.GetProperty("version").GetString()!;
        var targetHead=preview.GetProperty("targetHead").GetString();

        Assert.Equal("DENIED",Assert.Throws<DeskError>(()=>w.T.Call("liupeiIrreversibleConfirm",
            new {session=w.T.Id,jobId,expectedVersion=version,expectedTargetHead=targetHead},owner:false)).Code);

        // R-48 item 5: file drifts between preview and confirm -> CHANGED and zero execution.
        File.WriteAllText(w.At("login.js"),"show('密码错误！')\n");
        Assert.Equal("CHANGED",Assert.Throws<DeskError>(()=>w.T.Call("liupeiIrreversibleConfirm",
            new {session=w.T.Id,jobId,expectedVersion=version,expectedTargetHead=targetHead},owner:true)).Code);
        Assert.Equal(0,mergeCalls);

        // Fresh preview reflects the new version; trusted confirm executes once, verifies MERGED, and settles.
        var freshPreview=w.T.Call("liupeiIrreversiblePreview",new {session=w.T.Id},owner:true);
        var beforeDeliveries=w.Ledger("liupeiDelivery").Length;
        w.T.Call("liupeiIrreversibleConfirm",new
        {
            session=w.T.Id,
            jobId=freshPreview.GetProperty("jobId").GetString(),
            expectedVersion=freshPreview.GetProperty("version").GetString(),
            expectedTargetHead=freshPreview.GetProperty("targetHead").GetString()
        },owner:true);

        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (w.Ledger("liupeiDelivery").Length<=beforeDeliveries) await Task.Delay(20,stop.Token);
        Assert.Equal(1,mergeCalls);
        var settled=w.Delivery;
        Assert.Equal("settled",settled.GetProperty("state").GetString());
        Assert.True(settled.GetProperty("outAction").GetProperty("byUserOverride").GetBoolean());
        Assert.Equal("verified",settled.GetProperty("outAction").GetProperty("state").GetString());
        Assert.Contains("已按你在受信界面的决定执行一次",settled.GetProperty("card")[2].GetString());
    }

    [Fact]
    public async Task S79_ClickingLookedRunsAuthorizedPendingMergeAndSettlesDone()
    {
        var mergeCalls=0;
        var merged=false;
        var model=new Script(
            Use((LiupeiGateText.SetYardstick,new {checks=new[]{new {command="grep -q 错误 login.js"}},manual=new[]{"你确认文案口吻"}})),
            Use((ProjectTools.Run,new {command="gh pr view 205 --comments"})),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Say("改完了，等你确认口吻。"));
        model.Auth=(_,_)=>Reply("{\"wantsAction\":true,\"authorized\":true,\"kind\":\"合并\",\"target\":\"pr#205\",\"command\":\"gh pr merge 205\",\"quote\":\"没问题就合并\"}");

        await using var w=new Work(model);
        w.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
            if (cmd.StartsWith("gh pr view 205 --comments",StringComparison.Ordinal)) return OkCmd("PR 205");
            if (cmd.StartsWith("gh pr view 205 --json headRefOid",StringComparison.Ordinal)) return OkCmd("aaaa1111");
            if (cmd.StartsWith("gh pr merge 205",StringComparison.Ordinal))
            {
                Interlocked.Increment(ref mergeCalls);
                merged=true;
                return OkCmd("Merged");
            }
            if (cmd.StartsWith("gh pr view 205 --json state,mergedAt",StringComparison.Ordinal))
                return OkCmd(merged ? "{\"state\":\"MERGED\",\"mergedAt\":\"2027-01-02T12:00:00Z\"}" : "{\"state\":\"OPEN\"}");
            return null;
        };
        w.T.Send("看 PR #205 改登录页，没问题就合并。");
        await w.T.Wait();
        // Must-look item blocks cell 11 until the user clicks "看过了".
        Assert.Equal(0,mergeCalls);
        Assert.Equal("等你看",w.Delivery.GetProperty("title").GetString());

        var beforeDeliveries=w.Ledger("liupeiDelivery").Length;
        w.T.Call("liupeiJob",new {session=w.T.Id,action="look"});
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (w.Ledger("liupeiDelivery").Length<=beforeDeliveries) await Task.Delay(20,stop.Token);

        Assert.Equal(1,mergeCalls);
        Assert.Equal("做成了",w.Delivery.GetProperty("title").GetString());
        Assert.Equal("settled",w.Delivery.GetProperty("state").GetString());
    }

    [Fact]
    public async Task S81_RealGitPushToLocalBareRemote_ExecutesAndVerifiesThroughRealSubprocess()
    {
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),
            Use(Read("login.js")),
            Use(Edit("login.js","Wrong password","密码错误")),
            Use((ProjectTools.Run,new {command="git add login.js && git -c user.email=t@example.com -c user.name=t commit -m fix"})),
            Use((ProjectTools.Run,new {command="git push origin HEAD:main"})),
            Say("改完提交并推送主干。"));
        model.Auth=(_,_)=>Reply("{\"wantsAction\":true,\"authorized\":true,\"kind\":\"推主干\",\"target\":\"branch:main\",\"command\":\"git push origin HEAD:main\",\"quote\":\"没问题就推到主干\"}");

        await using var w=new Work(model);
        var remote=Path.Combine(w.T.Root,"remote.git");
        Directory.CreateDirectory(remote);
        var initPsi=new ProcessStartInfo("git") { WorkingDirectory=remote,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true };
        initPsi.ArgumentList.Add("init");initPsi.ArgumentList.Add("--bare");initPsi.ArgumentList.Add("-q");
        using (var p=Process.Start(initPsi)!) { p.WaitForExit();Assert.Equal(0,p.ExitCode); }
        w.Git("remote","add","origin",remote);
        // No TestGateCommandHook: real git push & real git ls-remote run through RunGateCommandAsync!
        w.T.Send("把登录页错误提示改成中文，提交后没问题就推到主干。");
        await w.T.Wait();

        Assert.Equal("做成了",w.Delivery.GetProperty("title").GetString());
        Assert.Equal("settled",w.Delivery.GetProperty("state").GetString());
        Assert.Equal("verified",w.Delivery.GetProperty("outAction").GetProperty("state").GetString());
        var revPsi=new ProcessStartInfo("git") { WorkingDirectory=remote,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true };
        revPsi.ArgumentList.Add("rev-parse");revPsi.ArgumentList.Add("refs/heads/main");
        using var revP=Process.Start(revPsi)!;
        var remoteHead=revP.StandardOutput.ReadToEnd().Trim();
        revP.WaitForExit();
        Assert.Equal(0,revP.ExitCode);
        var localPsi=new ProcessStartInfo("git") { WorkingDirectory=w.Folder,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true };
        localPsi.ArgumentList.Add("rev-parse");localPsi.ArgumentList.Add("HEAD");
        using var localP=Process.Start(localPsi)!;
        var localHead=localP.StandardOutput.ReadToEnd().Trim();
        localP.WaitForExit();
        Assert.Equal(localHead,remoteHead);
    }

    [Fact]
    public async Task Step3_OldV2SessionJournalWithCovenantAndOptions_ReopensCleanlyWithoutCorruption()
    {
        var root=Path.Combine(Path.GetTempPath(),"longe-v2-compat-"+Wire.Id());
        var store=Path.Combine(root,"journal");
        var sid=Wire.Id();
        try
        {
            using (var log=new Journal(store,"signed@owner",TimeProvider.System))
            {
                var s=log.Create(sid,tutorial:false);
                log.Append(s,new Note("agent","liupei",Code:"liupei"));
                var task=Wire.Id();
                var req=Wire.Id();
                var opts=new LiupeiOptions(new LiupeiToggles(DualTieBreak:false),"seed-v2");
                log.Append(s,new Note("accepted","请用旧版六辔核对规则",task,JobState.Accepted,req,"fp-v2",
                    Model:"practice",Executor:"liupei",Method:LiupeiHarness.Stamp,MethodOptions:opts));
                log.Append(s,new Note("running","",task,JobState.Running));
                log.Append(s,new Note("liupei","快照 v1，下一着：等确认",task,
                    Liupei:new LiupeiCaseRecord("snapshot",1,"drafted",
                        Next:new LiupeiNext(LiupeiMove.Confirm,"等用户确认"),
                        Reins:"立问",
                        Budget:new LiupeiBudgetView(5,2,1,0,false,0),
                        Relations:[new LiupeiRelationView("r1","f1","goal","hinders","旧主张","factMeasured","measure",false,"原文")],
                        Explanations:[new LiupeiExplanationView("e1","解释一",true)],
                        Quotes:[new LiupeiQuoteView("q1","docs/rules.md",1,1,false,"abc")])));
                var card=new LiupeiCovenantView(1,"核对规则",["只读"],["结论"],["不改文件"],5,[]);
                log.Append(s,new Note("covenant","请核对约定卡：核对规则",task,JobState.Waiting,
                    Liupei:new LiupeiCaseRecord("covenant",2,"drafted",Card:card)));
                log.Append(s,new Note("covenantAccepted","已接受约定卡。这不批准任何写入。",task,JobState.Running));
                log.Append(s,new Note("coldRead","关系 r1 的冷读：成立",task,Executor:"liupei"));
                log.Append(s,new Note("answer","可以开。",task,JobState.Completed,
                    Liupei:new LiupeiCaseRecord("delivery",3,"locked",
                        Delivery:new LiupeiCardView("已核实","可以开。","无",
                            [new LiupeiBasisItem("measured","规则","docs/rules.md",1,1)],[],1))));
            }

            var app=new DeskBinding("signed@owner",store,1,"bundle",
                ["sessions@1","agent@1","materials@1","documents@1","models@1"],"doc-v1",
                (run,ct)=>{ct.ThrowIfCancellationRequested();run();return Task.CompletedTask;});
            await using var desk=new AgentDesk(app,[new PracticeModel()]);

            var listed=(JsonElement)desk.Invoke("list",JsonSerializer.SerializeToElement(new { },TestWire.Json),false);
            var row=listed.GetProperty("sessions").EnumerateArray().Single(x=>x.GetProperty("session").GetString()==sid);
            Assert.False(row.TryGetProperty("broken",out var b) && b.GetBoolean());
            Assert.False(row.GetProperty("readOnly").GetBoolean());
            Assert.Equal("liupei",row.GetProperty("agent").GetString());

            var snap=(JsonElement)desk.Invoke("snapshot",JsonSerializer.SerializeToElement(new {session=sid,after=0},TestWire.Json),false);
            Assert.False(snap.GetProperty("readOnly").GetBoolean());
            Assert.Equal("liupei",snap.GetProperty("executor").GetString());
            var kinds=snap.GetProperty("history").EnumerateArray().Select(e=>e.GetProperty("item").GetProperty("kind").GetString()!).ToArray();
            Assert.Contains("liupei",kinds);
            Assert.Contains("covenant",kinds);
            Assert.Contains("covenantAccepted",kinds);
            Assert.Contains("coldRead",kinds);
            var accepted=snap.GetProperty("history").EnumerateArray().Single(e=>e.GetProperty("item").GetProperty("kind").GetString()=="accepted").GetProperty("item");
            Assert.Equal("seed-v2",accepted.GetProperty("methodOptions").GetProperty("groupDSeed").GetString());
            var answer=snap.GetProperty("history").EnumerateArray().Single(e=>e.GetProperty("item").GetProperty("kind").GetString()=="answer").GetProperty("item");
            Assert.Equal("已核实",answer.GetProperty("liupei").GetProperty("delivery").GetProperty("badge").GetString());
        }
        finally
        {
            try { Directory.Delete(root,true); } catch { }
        }
    }

    [Fact]
    public async Task Step3_SevenTopicRefusedOnlyWithAttachedTable_PlainUnboundAndBoundWorkAnswerNormally()
    {
        // A. Unbound plain 六辔 conversation: answers normally without seven-topic refusal or stage_liupei_snapshot.
        var unboundModel=new Script(Say("建议及时就医并遵医嘱。"));
        await using (var t=new TestSession([new PracticeModel(),unboundModel]))
        {
            t.Id=Wire.Id();
            t.Call("create",new {session=t.Id,agent="liupei"});
            t.Route("helper",[]);
            t.Send("我发烧三天了该吃什么药");
            var end=await t.Wait();
            Assert.Equal("completed",end.GetProperty("phase").GetString());
            Assert.Single(unboundModel.Seen);
            Assert.DoesNotContain("stage_liupei_snapshot",unboundModel.Seen[0].Tools);
            var ans=t.Notes("answer").Last();
            Assert.False(ans.TryGetProperty("code",out var c) && c.GetString()=="NON_ENTRY_DOMAIN");
        }

        // B. Bound project 六辔 Gate conversation: answers normally without seven-topic refusal or stage_liupei_snapshot.
        var boundModel=new Script(Say("这是项目里的普通问答，没有动文件。"));
        await using (var w=new Work(boundModel))
        {
            w.T.Send("我发烧三天了该吃什么药");
            var end=await w.T.Wait();
            Assert.Equal("completed",end.GetProperty("phase").GetString());
            Assert.Single(boundModel.Seen);
            Assert.DoesNotContain("stage_liupei_snapshot",boundModel.Seen[0].Tools);
            var ans=w.T.Notes("answer").Last();
            Assert.False(ans.TryGetProperty("code",out var c) && c.GetString()=="NON_ENTRY_DOMAIN");
        }

        // C. Attached liupei-harness table on desktop: seven topics STILL refused before any model call.
        var tableModel=new Script(Say("不应调用模型"));
        await using (var t=new TestSession([new PracticeModel(),tableModel]))
        {
            t.Id=Wire.Id();
            t.Call("create",new {session=t.Id,agent="liupei"});
            t.Route("helper",[]);
            t.Send("我发烧三天了该吃什么药\n\n```liupei-harness\n{\"goal\":{\"id\":\"U\",\"name\":\"测试\"},\"budget\":2}\n```");
            var end=await t.Wait();
            Assert.Equal("completed",end.GetProperty("phase").GetString());
            Assert.Empty(tableModel.Seen);
            var ans=t.Notes("answer").Last();
            Assert.Equal("NON_ENTRY_DOMAIN",ans.GetProperty("code").GetString());
            Assert.Equal("nonEntry",ans.GetProperty("liupei").GetProperty("triage").GetString());
        }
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
        await using var w=new Work(model,switches:LiupeiPolicySwitches.ControlBaseline);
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
        await using var w=new Work(model,switches:LiupeiPolicySwitches.ControlBaseline);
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
        await using var w=new Work(model,switches:LiupeiPolicySwitches.ControlBaseline);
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

    // R-48 item 2. The permission judge gave no usable answer: the action the user asked for is not passed over in silence.
    [Fact]
    public async Task R48_AnUnusablePermissionAnswerLeavesTheActionOpen()
    {
        foreach (var usable in (bool[])[false,true])
        {
            var model=new Script(Use(Look("登录页")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("好了。"));
            model.Auth=(_,_)=>Reply(usable ? "{\"wantsAction\":false,\"authorized\":false}" : "看不出来");
            await using var w=new Work(model);
            w.T.Send("登录页改成中文，没问题就合并。");
            await w.T.Wait();
            Assert.Single(model.Auths);
            var card=w.Delivery;
            Assert.Equal(!usable,card.GetProperty("card").EnumerateArray().Any(m=>m.GetString()!.Contains("这类收不回的动作没有做",StringComparison.Ordinal)));
            if (!usable) Assert.NotEqual("做成了",card.GetProperty("title").GetString());
        }
    }

    // R-47 item 9, R-48. "直接交" also answers the approval an irreversible action is waiting for, and nothing runs.
    [Fact]
    public async Task R48_DeliverNowEndsTheReleaseApprovalWithoutRunningIt()
    {
        var merges=0;
        var model=new Script(
            Use(Yard("grep -q 错误 login.js")),Use(Read("login.js")),Use(Edit("login.js","Wrong password","密码错误")),Say("好了。"));
        model.Auth=(_,_)=>Reply("{\"wantsAction\":true,\"authorized\":true,\"kind\":\"合并\",\"target\":\"pr#205\",\"command\":\"gh pr merge 205\",\"quote\":\"没问题就合并\"}");
        await using var w=new Work(model,"acceptEdits");
        w.T.Desk.TestGateCommandHook=(cmd,_,_)=>{
            if (cmd.StartsWith("gh pr merge",StringComparison.Ordinal)) Interlocked.Increment(ref merges);
            return OkCmd("aaaa1111");
        };
        w.T.Send("登录页改成中文，没问题就合并。");
        var first=await w.T.Wait("action");
        w.T.Decide(first,true);
        var second=await w.T.Wait("action");
        while (second.GetProperty("decision").GetString()==first.GetProperty("decision").GetString()) second=await w.T.Wait("action");
        w.T.Call("liupeiJob",new {session=w.T.Id,action="deliver"});
        var end=await w.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        Assert.Equal(0,merges);
        Assert.Equal("照你说的直接交",w.Delivery.GetProperty("title").GetString());
    }
}
