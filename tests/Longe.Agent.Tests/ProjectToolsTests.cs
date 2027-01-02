using System.Diagnostics;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-40 to S-43. R-22: project tools, access modes and one approval per change.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability","CA1416",Justification="Longe runs on macOS and Linux.")]
public sealed class ProjectToolsTests
{
    private sealed class Scripted(params Func<Turn,Completion>[] steps) : IModel
    {
        private int at;
        internal readonly List<Turn> Seen=[];
        internal bool Streams { get; init; }
        public ModelProfile Profile { get; init; }=new("helper","项目模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            var reply=steps[Math.Min(at++,steps.Length-1)](turn);
            return Streams ? StreamAsync() : Task.FromResult(reply);
            async Task<Completion> StreamAsync()
            {
                onText(reply.Text);
                await Task.Delay(200,token);
                return reply;
            }
        }
        internal string Last(int turn)=>Seen[turn].Messages[^1].Content;
    }
    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(1,1));
    private static Func<Turn,Completion> Use(params (string Name,object Args)[] calls)=>turn=>new("",
        calls.Select((c,i)=>new ToolCall($"c{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,TestWire.Json))).ToArray(),new(1,1));
    private static (string,object) Read(string path)=>(ProjectTools.ReadFile,new {path});
    private static (string,object) Edit(string path,string old,string @new)=>(ProjectTools.Edit,new {path,old,@new});
    private static (string,object) Run(string command,int timeoutSeconds=20)=>(ProjectTools.Run,new {command,timeoutSeconds});

    private sealed class Project : IAsyncDisposable
    {
        internal readonly TestSession T;
        internal readonly string Folder;
        internal Project(IModel model,bool bind=true,IEnumerable<SkillProfile>? catalog=null,IStorageGate? storage=null)
        {
            T=new([new PracticeModel(),model],catalog:catalog,storage:storage);
            Folder=Path.Combine(T.Root,"work");
            Directory.CreateDirectory(Path.Combine(Folder,"src"));
            File.WriteAllText(At("src/app.txt"),"一\n二\n三\n");
            T.Id=Wire.Id();
            T.Call("create",new {session=T.Id});
            if (bind) Bind();
            T.Route("helper",[]);
        }
        internal string At(string name)=>Path.Combine(Folder,name);
        internal void Bind(string? folder=null)=>T.Call("project",new {session=T.Id,expected=T.Seq,root=folder ?? Folder},true);
        internal void Mode(string mode)=>T.Call("access",new {session=T.Id,expected=T.Seq,mode},true);
        internal string[] Results=>T.Notes("toolResult").Select(n=>n.GetProperty("text").GetString()!).ToArray();
        internal async Task<JsonElement> Do(string text="改一下")
        {
            T.Send(text);
            return await T.Wait();
        }
        public ValueTask DisposeAsync()=>T.DisposeAsync();
    }
    private static string Code(Action act)=>Assert.Throws<DeskError>(act).Code;

    [Fact]
    public async Task S40_FullAccessWorksWithoutAskingAndTheJournalKeepsNoContent()
    {
        var model=new Scripted(
            Use((ProjectTools.Find,new {pattern="*.txt"}),(ProjectTools.Search,new {pattern="^二$"}),Read("src/app.txt")),
            Use(Edit("src/app.txt","二","贰"),Run("cat src/app.txt; echo SECRET_OUTPUT; exit 3")),Say("改好了"));
        await using var p=new Project(model);
        File.SetUnixFileMode(p.At("src/app.txt"),UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        // D-40. New sessions start on ask (默认权限) and can switch cleanly to full.
        Assert.Equal("ask",p.T.Snapshot().GetProperty("access").GetString());
        p.Mode("full");
        Assert.Equal("full",p.T.Snapshot().GetProperty("access").GetString());
        var end=await p.Do();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        Assert.Equal("一\n贰\n三\n",File.ReadAllText(p.At("src/app.txt")));
        Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute,File.GetUnixFileMode(p.At("src/app.txt")));
        Assert.Equal(["1 个文件","1 处，1 个文件","第 1 至 4 行，共 4 行","+1 −1"],p.Results[..4]);
        Assert.StartsWith("退出码 3",p.Results[4]);
        Assert.Contains("SECRET_OUTPUT",model.Last(2));
        Assert.Contains("贰",model.Last(2));
        Assert.Empty(p.T.Notes("actionReview"));
        // Public facts only. The command is recorded, its output and the change are not.
        var history=p.T.History().GetRawText();
        Assert.Contains("echo SECRET_OUTPUT",history);
        Assert.DoesNotContain("贰",history);
        var step=p.T.Notes("toolResult").ElementAt(3).GetProperty("step").GetString();
        Assert.Contains("+贰",p.T.Call("output",new {session=p.T.Id,step}).GetProperty("text").GetString());
        Assert.Empty(Directory.GetFiles(p.At("src"),".longe-*"));
    }

    [Fact]
    public async Task S40_AStaleUnreadOrAmbiguousChangeIsRefused()
    {
        Project? p=null;
        var model=new Scripted(
            Use((ProjectTools.WriteFile,new {path="src/app.txt",content="覆盖"})),
            Use(Read("src/app.txt")),
            turn=>{ File.WriteAllText(p!.At("src/app.txt"),"外\n外\n");return Use(Edit("src/app.txt","一","1"))(turn); },
            Use(Read("src/app.txt")),
            Use(Edit("src/app.txt","外","内")),
            Use((ProjectTools.WriteFile,new {path="new/a.txt",content="新"})),Say("完"));
        p=new(model);
        await using var _=p;
        p.Mode("full");
        await p.Do();
        Assert.Contains("请先读取",model.Last(1));
        Assert.Contains("被改动过",model.Last(3));
        Assert.Contains("2 处",model.Last(5));
        Assert.Equal("外\n外\n",File.ReadAllText(p.At("src/app.txt")));
        Assert.Equal("新",File.ReadAllText(p.At("new/a.txt")));
        Assert.Equal(3,p.T.Notes("toolResult").Count(n=>n.TryGetProperty("code",out var c) && c.GetString()=="TOOL_FAILED"));
    }

    private static async Task<int> Pid(string path)
    {
        for (int i=0;i<1000;i++)
        {
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path),out var id)) return id;
            await Task.Delay(10);
        }
        throw new TimeoutException();
    }
    private static async Task Gone(int pid)
    {
        for (int i=0;i<500;i++)
        {
            try { using var process=Process.GetProcessById(pid);if (process.HasExited) return; }
            catch (ArgumentException) { return; }
            await Task.Delay(10);
        }
        Assert.Fail("The command is still running.");
    }

    [Fact]
    public async Task S40_StopAndTimeoutEndTheCommandWithItsChildren()
    {
        const string hang="(sleep 60 & echo $! > child; wait)";
        var model=new Scripted(Use(Run(hang,1)),Say("超时了"),Use(Run("rm child; "+hang)),Say("不会到这里"));
        await using var p=new Project(model);
        p.Mode("full");
        p.T.Send("改一下");
        var timed=await p.T.Wait("action");
        Assert.True(timed.GetProperty("continueInBackground").GetBoolean());
        p.T.Decide(timed,false);
        await p.T.Wait();
        Assert.StartsWith("超过 1 秒，已结束",p.Results.Single());
        await Gone(await Pid(p.At("child")));
        File.Delete(p.At("child"));
        p.T.Send("再来");
        var child=await Pid(p.At("child"));
        p.T.Call("stop",new {session=p.T.Id,task=p.T.Current});
        Assert.Equal("stopped",(await p.T.Wait()).GetProperty("phase").GetString());
        await Gone(child);
        Assert.Equal("TOOL_OUTCOME_UNKNOWN",p.T.Notes("toolInterrupted").Single().GetProperty("code").GetString());
    }

    // S-41, #306. Also replayed with PATH=/usr/bin:/bin and an injected, harmless BASH_ENV.
    // Use the shell's builtin locator only; never run a machine's installed Homebrew commands.
    [Fact]
    public async Task S41_DesktopLookupUsesTheAgentPathAndDropsHostOnlyVariables()
    {
        var model=new Scripted(Use(Run("printf '%s\\n' \"$PATH\"; command -v brew || true; " +
            "test -z \"$BASH_ENV$LONGE_TEST_MARKER$GH_PAT$TEST_HOOK_RAN\" && echo CLEAN")),Say("完成"));
        await using var p=new Project(model);
        p.Mode("full");
        await p.Do();
        var text=model.Last(1);
        Assert.StartsWith("退出码 0",text);
        Assert.Contains(LocalAgents.SearchPath,text);
        Assert.Contains("/opt/homebrew/bin",text);
        if (LocalAgents.Find("brew") is { } brew) Assert.Contains(brew,text);
        Assert.Contains("CLEAN",text);
    }

    // R-22, #306. A trusted card binds the canonical folder, not a mutable link or same path.
    [Fact]
    public async Task S41_ResolvedDirectoryIsBoundAndEachNewCommandStartsFresh()
    {
        const string sub="含 空格";
        var model=new Scripted(Use((ProjectTools.Run,new {command="pwd; touch ran",workdir=sub})),
            Use((ProjectTools.Run,new {command="pwd; touch ok",workdir=sub})), Use(Run("pwd; touch back")),
            Use((ProjectTools.Run,new {command="touch bad",workdir="outside"})),Say("完"));
        await using var p=new Project(model);
        var folder=p.At(sub);
        Directory.CreateDirectory(folder);
        Directory.CreateSymbolicLink(p.At("outside"),p.T.Root);
        p.T.Send("检查");
        var first=await p.T.Wait("action");
        Assert.Equal("/bin/bash",first.GetProperty("shell").GetString());
        Assert.Equal(ProjectTools.Real(folder),first.GetProperty("workdir").GetString());
        Assert.DoesNotContain("environment",first.GetRawText(),StringComparison.OrdinalIgnoreCase);
        Directory.Move(folder,p.At("before"));
        Directory.CreateDirectory(folder);
        p.T.Decide(first,true);
        var second=await p.T.Wait("action");
        Assert.Contains("变化",model.Last(1));
        Assert.False(File.Exists(Path.Combine(folder,"ran")));
        p.T.Decide(second,true);
        var third=await p.T.Wait("action");
        Assert.Equal(ProjectTools.Real(p.Folder),third.GetProperty("workdir").GetString());
        p.T.Decide(third,true);
        await p.T.Wait();
        Assert.Contains("项目目录之外",model.Last(4));
        Assert.True(File.Exists(Path.Combine(folder,"ok")));
        Assert.True(File.Exists(p.At("back")));
        Assert.False(File.Exists(Path.Combine(p.T.Root,"bad")));
        Assert.Equal(CommandRuntime.Environment.Managed["PATH"],LocalAgents.SearchPath);
    }

    // S-9. The foreground process can already be gone when the host receives its exit status.
    [Fact]
    public async Task S9_OrphanFromNormalShellExitIsReapedBeforeReceipt()
    {
        var model=new Scripted(Use(Run("sleep 1000 & echo $! > child; exit 7")),Say("完"));
        await using var p=new Project(model);
        p.Mode("full");
        await p.Do();
        Assert.StartsWith("退出码 7",Assert.Single(p.Results));
        await Gone(await Pid(p.At("child")));
    }

    // #307. The output string can justify a request but can never itself authorize writing.
    [Theory]
    [InlineData("ask",true)]
    [InlineData("acceptEdits",false)]
    public async Task S41_SandboxExceptionBindsOneInvocationOnly(string mode,bool approve)
    {
        var outside=Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,"outside-"+Wire.Id()));
        var file=Path.Combine(outside.FullName,"marker");
        try
        {
            string command="echo one >> '"+file.Replace("'","'\\''")+"'";
            var reason="需要在项目外留下这一次的构建结果";
            var model=new Scripted(Use(Run(command)),
                Use((ProjectTools.Run,new {command="echo changed",timeoutSeconds=20,escalationReason=reason})),
                Use((ProjectTools.Run,new {command,timeoutSeconds=20,escalationReason=reason})),
                Use((ProjectTools.Run,new {command,timeoutSeconds=20,escalationReason=reason})),
                Use(Run(command)),Say("完成"));
            await using var p=new Project(model);
            p.Mode(mode);
            p.T.Send("检查");
            var first=await p.T.Wait("action");
            Assert.Contains("仅项目",first.GetProperty("writeScope").GetString());
            p.T.Decide(first,true);
            var once=await p.T.Wait("action");
            Assert.False(File.Exists(file));
            Assert.Contains("写入可能被范围挡住",model.Last(1));
            Assert.Contains("同一条命令",model.Last(2));
            Assert.Equal(reason,once.GetProperty("escalationReason").GetString());
            Assert.Contains("仅这一次",once.GetProperty("writeScope").GetString());
            p.T.Decide(once,approve);
            var last=await p.T.Wait("action");
            Assert.Contains("同一条命令",model.Last(4));
            Assert.Equal("STALE",Code(()=>p.T.Decide(once,true)));
            Assert.Contains("仅项目",last.GetProperty("writeScope").GetString());
            p.T.Decide(last,true);
            var snapshot=await p.T.Wait();
            Assert.Equal(mode,snapshot.GetProperty("access").GetString());
            Assert.Contains("写入可能被范围挡住",model.Last(5));
            Assert.Equal(approve,File.Exists(file));
            if (approve) Assert.Equal("one\n",File.ReadAllText(file));
            Assert.Equal(approve ? 1 : 0,p.T.Notes("commandScope").Count(n=>n.GetProperty("code").GetString()=="Once"));
        }
        finally { outside.Delete(true); }
    }

    private static string StartedId(Turn turn)
    {
        var text=turn.Messages.Last(m=>m.Role=="tool").Content;
        var start=text.IndexOf("resourceId=",StringComparison.Ordinal);
        Assert.True(start>=0,text);
        var id=text.Substring(start+11,32);
        Assert.True(Wire.ValidId(id));
        return id;
    }

    // S-9, R-3, R-22. A terminal tool receipt and a live background resource are different facts.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task S9_TrustedBackgroundControlAndTurnEndReapTheSameResource(bool promote)
    {
        const string command="echo HELLO; echo $$ > running; exec sleep 1000";
        string? id=null;
        var model=new Scripted(Use((ProjectTools.Run,new { command, runInBackground=!promote,timeoutSeconds=1 })),
            turn=>{id=StartedId(turn);return Use(Run("echo next"))(turn);}, Say("完成"));
        await using var p=new Project(model);
        p.T.Send("启动");
        var initial=await p.T.Wait("action");
        Assert.Equal(!promote,initial.GetProperty("background").GetBoolean());
        p.T.Decide(initial,true);
        if (promote)
        {
            var choice=await p.T.Wait("action");
            Assert.True(choice.GetProperty("continueInBackground").GetBoolean());
            Assert.Equal("STALE",Code(()=>p.T.Decide(initial,true)));
            p.T.Decide(choice,true);
        }
        var next=await p.T.Wait("action");
        var task=p.T.Current;
        var pid=await Pid(p.At("running"));
        var request=new {session=p.T.Id,task,resourceId=id};
        Assert.Equal("DENIED",Code(()=>p.T.Call("stopBackground",request)));
        Assert.Equal("STALE",Code(()=>p.T.Call("stopBackground",new {session=p.T.Id,task,resourceId=Wire.Id()},true)));
        var listed=p.T.Call("background",request,true).GetProperty("commands").EnumerateArray().Single();
        Assert.Equal(command,listed.GetProperty("command").GetString());
        Assert.True(listed.GetProperty("running").GetBoolean());
        var read=p.T.Call("reattach",new {session=p.T.Id,resourceId=id,generation=1,cursor=0});
        Assert.Contains("HELLO",read.GetProperty("delta").GetString());
        Assert.Equal("STALE",Code(()=>p.T.Call("reattach",new {session=p.T.Id,resourceId=id,generation=2,cursor=0})));
        if (promote) p.T.Call("stopBackground",request,true);
        p.T.Decide(next,false);
        await p.T.Wait();
        await Gone(pid);
        Assert.Equal("STOPPED",Assert.Single(p.T.Notes("commandEnd")).GetProperty("code").GetString());
        Assert.Single(p.T.Notes("commandBackground"));
        Assert.Equal("STALE",Code(()=>p.T.Call("background",request,true)));
        var snapshot=p.T.Call("reattach",new {session=p.T.Id,resourceId=id,generation=1,cursor=0});
        Assert.Equal("STOPPED",snapshot.GetProperty("completionEvidence").GetString());
        Assert.DoesNotContain("delta",snapshot.GetRawText());
    }

    // S-9. A turn ends only after its background commands have been stopped, and that takes a moment. The answer is in
    // view by then. It must not vanish before it is on record.
    [Fact]
    public async Task S9_TheAnswerStaysInViewUntilItIsOnRecord()
    {
        var model=new Scripted(Use((ProjectTools.Run,new {command="exec sleep 1000",runInBackground=true})),Say("都做完了。")) { Streams=true };
        await using var p=new Project(model);
        p.Mode("full");
        p.T.Send("后台");
        var seen=false;
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var now=p.T.Snapshot();
            var stream=now.GetProperty("stream").GetString();
            if (now.GetProperty("history").EnumerateArray().Any(x=>x.GetProperty("item").GetProperty("kind").GetString()=="answer"))
            {
                Assert.Equal("",stream);
                break;
            }
            var shown=stream=="都做完了。";
            Assert.True(shown || !seen,"The answer vanished before it was on record");
            seen|=shown;
            await Task.Delay(10,deadline.Token);
        }
        Assert.True(seen);
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.Single(p.T.Notes("commandBackground"));
        Assert.Equal("STOPPED",Assert.Single(p.T.Notes("commandEnd")).GetProperty("code").GetString());
        Assert.Equal("都做完了。",Assert.Single(p.T.Notes("answer")).GetProperty("text").GetString());
    }

    // R-22, S-9, S-41. The owner and job_output must see the same qualified hint as the receipt.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S9_BackgroundFailureDistinguishesPossibleWriteDenial(bool outsideWrite)
    {
        var outside = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "outside-" + Wire.Id()));
        try
        {
            var marker = Path.Combine(outside.FullName, "marker");
            var command = outsideWrite ? "echo one > '" + marker.Replace("'", "'\\''") + "'" : "exit 1";
            string? id = null;
            var model = new Scripted(Use((ProjectTools.Run, new { command, runInBackground = true })),
                turn => { id = StartedId(turn); return Use(Run("echo next"))(turn); },
                turn => Use((ProjectTools.JobOutput, new { resourceId = id }))(turn), Say("结束"));
            await using var p = new Project(model);
            p.T.Send("后台");
            p.T.Decide(await p.T.Wait("action"), true);
            var next = await p.T.Wait("action");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!p.T.Notes("commandEnd").Any()) await Task.Delay(50, deadline.Token);
            var list = p.T.Call("background", new { session = p.T.Id, task = p.T.Current }, true);
            var entry = Assert.Single(list.GetProperty("commands").EnumerateArray());
            var expected = outsideWrite ? "失败 · 写入可能被范围挡住" : "失败";
            Assert.Equal(expected, entry.GetProperty("status").GetString());
            Assert.False(File.Exists(marker));
            p.T.Decide(next, false);
            await p.T.Wait();
            Assert.Contains(expected + " · cursor=", model.Last(3));
        }
        finally { outside.Delete(true); }
    }

    [Fact]
    public async Task S9_ModelCanReadOnlyItsTurnAndStopOneJobWithoutReplayingOutput()
    {
        string? id=null;
        var model=new Scripted(Use((ProjectTools.Run,new {command="printf '开头'; echo $$ > running; exec sleep 1000",runInBackground=true})),
            turn=>{id=StartedId(turn);return Use(Run("echo next"))(turn);},
            turn=>Use((ProjectTools.JobOutput,new {resourceId=id}))(turn),
            turn=>Use((ProjectTools.JobOutput,new {resourceId=id,cursor=2}))(turn),
            turn=>Use((ProjectTools.JobKill,new {resourceId=id}))(turn),Say("结束"),
            turn=>Use((ProjectTools.JobOutput,new {resourceId=id}))(turn),Say("旧编号不可用"));
        await using var p=new Project(model);
        p.T.Send("后台");
        p.T.Decide(await p.T.Wait("action"),true);
        var next=await p.T.Wait("action");
        var pid=await Pid(p.At("running"));
        p.T.Decide(next,false);
        await p.T.Wait();
        Assert.Contains("开头",model.Last(3));
        Assert.Contains("cursor=2",model.Last(3));
        Assert.DoesNotContain("开头",model.Last(4));
        Assert.Contains("已停止",model.Last(5));
        await Gone(pid);
        await p.Do("再读");
        Assert.Contains("当前回合没有",model.Last(7));
    }

    [Fact]
    public async Task S9_BackgroundLimitRejectsBeforeStartingAndStopReapsAll()
    {
        Func<Turn,Completion> Start(int n)=>Use((ProjectTools.Run,new {command=$"echo $$ > pid{n}; exec sleep 1000",runInBackground=true}));
        var model=new Scripted(Start(1),Start(2),Start(3),Start(4),Start(5),Use(Run("echo keep")),Say("结束"));
        await using var p=new Project(model);
        p.T.Send("测试限额");
        for (var i=0;i<4;i++) p.T.Decide(await p.T.Wait("action"),true);
        Assert.Equal("echo keep",(await p.T.Wait("action")).GetProperty("command").GetString());
        Assert.Contains("最多启动四条",model.Last(5));
        Assert.False(File.Exists(p.At("pid5")));
        var pids=await Task.WhenAll(Enumerable.Range(1,4).Select(n=>Pid(p.At($"pid{n}"))));
        p.T.Call("stop",new {session=p.T.Id,task=p.T.Current});
        await p.T.Wait();
        await Task.WhenAll(pids.Select(Gone));
        Assert.Equal(4,p.T.Notes("commandEnd").Count());
    }

    [Fact]
    public async Task S9_PlanDecisionCannotCloseTurnBeforeItsBackgroundProcessesExit()
    {
        var model=new Scripted(Use((ProjectTools.Run,new {command="echo $$ > child; exec sleep 1000",runInBackground=true})),
            Use(Run("echo wait")), Use((ProjectPlan.Tool,new {goal="检查",criteria=new[]{"有记录"},outOfScope=Array.Empty<string>(),
                plannedFiles=new[]{"src/app.txt"},verifyCommands=Array.Empty<string>()})),Say("完成"));
        await using var p=new Project(model);
        p.T.Send("做计划");
        p.T.Decide(await p.T.Wait("action"),true);
        await p.T.Wait("action");
        var pid=await Pid(p.At("child"));
        p.Mode("plan");
        var plan=await p.T.Wait("projectPlan");
        Assert.Equal("STOPPED",Assert.Single(p.T.Notes("commandEnd")).GetProperty("code").GetString());
        await Gone(pid);
        p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision=plan.GetProperty("decision").GetString(),
            approve=false,expectedKind="projectPlan",planDigest=plan.GetProperty("digest").GetString(),
            expectedSeq=plan.GetProperty("expectedSeq").GetInt64(),permissionRevision=plan.GetProperty("permissionRevision").GetString(),
            generation=plan.GetProperty("generation").GetInt64()},true);
        Assert.Equal("declined",(await p.T.Wait()).GetProperty("phase").GetString());
    }

    private sealed class PausableSpace : IStorageGate
    {
        public volatile bool Paused;
        public bool AllowsRequest=>!Paused;
        public bool AllowsChange=>!Paused;
        public bool AllowsAutomatic=>!Paused;
        public bool Report(Exception error,string domain)=>false;
    }

    [Fact]
    public async Task S9_PausedStorageCannotLaunchAndRevocationReapsAnActiveJob()
    {
        var gate=new PausableSpace();
        var model=new Scripted(Use((ProjectTools.Run,new {command="echo $$ > child; exec sleep 1000",runInBackground=true})),
            Use(Run("touch next")),Say("结束"));
        await using var p=new Project(model,storage:gate);
        p.T.Send("启动");
        var review=await p.T.Wait("action");
        gate.Paused=true;
        Assert.Equal("STORAGE_PAUSED",Code(()=>p.T.Decide(review,true)));
        Assert.False(File.Exists(p.At("child")));
        gate.Paused=false;
        p.T.Decide(review,true);
        await p.T.Wait("action");
        var pid=await Pid(p.At("child"));
        p.T.Call("revoke",new {session=p.T.Id},true);
        await p.T.Wait();
        await Gone(pid);
        Assert.False(File.Exists(p.At("next")));
    }

    [Fact]
    public async Task S9_OverlongJobOutputPreservesBoundedCursorAndReportsMissingBytesWhenPaused()
    {
        var gate=new PausableSpace();
        string? id=null;
        var model=new Scripted(Use((ProjectTools.Run,new {command="while [ ! -f release ]; do sleep 0.05; done; head -c 4194327 /dev/zero | tr '\\000' A",runInBackground=true})),
            turn=>{id=StartedId(turn);return Use(Run("touch next"))(turn);},
            turn=>Use((ProjectTools.JobOutput,new {resourceId=id,cursor=4194304}))(turn),Say("结束"));
        await using var p=new Project(model,storage:gate);
        p.T.Send("启动");
        p.T.Decide(await p.T.Wait("action"),true);
        var review=await p.T.Wait("action");
        gate.Paused=true;
        File.WriteAllText(p.At("release"),"ready");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!p.T.Notes("commandEnd").Any()) await Task.Delay(50,deadline.Token);
        var receipt=p.T.Notes("commandEnd").Single().GetProperty("text").GetString();
        Assert.Contains("23 字节未保留",receipt);
        Assert.Contains("存储已暂停",receipt);
        var read=p.T.Call("reattach",new {session=p.T.Id,resourceId=id,generation=1,cursor=4194304});
        Assert.Equal(23,read.GetProperty("droppedBytes").GetInt64());
        Assert.Equal("",read.GetProperty("delta").GetString());
        gate.Paused=false;
        p.T.Decide(review,false);
        await p.T.Wait();
        Assert.Contains("23 字节未保留",model.Last(3));
    }

    [Fact]
    public void S9_RecoverUnknownBackgroundReceiptOnceAndNeverStartItAgain()
    {
        var folder=Directory.CreateTempSubdirectory("longe-recover-command-");
        try
        {
            var sid=Wire.Id();
            var task=Wire.Id();
            var id=Wire.Id();
            using (var journal=new Journal(folder.FullName,"signed@owner",TimeProvider.System))
            {
                var s=journal.Create(sid,tutorial:true);
                journal.Append(s,new Note("accepted","试运行",task,JobState.Accepted,Wire.Id(),"fp",Model:"practice",Generation:1));
                journal.Append(s,new Note("running",Task:task,Phase:JobState.Running,Generation:1));
                journal.Append(s,new Note("commandBackground","sleep 10",task,Step:id,Code:"Workspace",Generation:1));
                Assert.Equal(ResourceState.Running,s.Resources[id].State);
            }
            using (var next=new Journal(folder.FullName,"signed@owner",TimeProvider.System))
            {
                var s=next.Read(sid);
                next.Recover(s);
                Assert.Equal(JobState.Interrupted,s.Phase);
                Assert.Equal(ResourceState.Unknown,s.Resources[id].State);
                Assert.Equal("UNKNOWN",s.Resources[id].CompletionEvidence);
                var last=s.Seq;
                next.Recover(s);
                Assert.Equal(last,s.Seq);
                Assert.Single(s.Events,e=>e.Item.Kind=="commandBackground");
                Assert.Contains("未重新启动",s.Events.Single(e=>e.Item.Kind=="commandEnd").Item.Text);
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task S41_EachChangeNeedsItsOwnDecision()
    {
        var model=new Scripted(Use(Read("src/app.txt")),Use(Edit("src/app.txt","一","壹")),Use(Run("touch ran")),
            Use(Edit("src/app.txt","二","贰")),Say("完"));
        await using var p=new Project(model);
        p.Mode("ask");
        p.T.Send("改");
        var first=await p.T.Wait("action");
        Assert.Equal("一\n二\n三\n",first.GetProperty("before").GetString());
        Assert.Equal("壹\n二\n三\n",first.GetProperty("after").GetString());
        var change=first.GetProperty("change");
        Assert.Equal((1,1,0),(change.GetProperty("added").GetInt32(),change.GetProperty("removed").GetInt32(),change.GetProperty("hidden").GetInt32()));
        var spot=change.GetProperty("spots").EnumerateArray().Single();
        Assert.Equal(1,spot.GetProperty("line").GetInt32());
        Assert.Equal(["-一","+壹"," 二"," 三"," "],spot.GetProperty("rows").EnumerateArray().Select(r=>
            r.GetProperty("mark").GetString()+string.Concat(r.GetProperty("parts").EnumerateArray().Select(x=>x.GetString()))));
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        var decision=first.GetProperty("decision").GetString();
        // Neither the signed page nor the question path can approve it.
        Assert.Equal("DENIED",Code(()=>p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision,approve=true})));
        Assert.Equal("STALE",Code(()=>p.T.Call("answer",new {session=p.T.Id,task=p.T.Current,decision})));
        p.T.Decide(first,true);
        Assert.Equal("STALE",Code(()=>p.T.Decide(first,true)));
        var second=await p.T.Wait("action");
        Assert.Equal("touch ran",second.GetProperty("command").GetString());
        Assert.False(second.TryGetProperty("change",out _));
        p.T.Decide(second,false);
        var third=await p.T.Wait("action");
        Assert.Contains("拒绝",model.Last(3));
        File.WriteAllText(p.At("src/app.txt"),"别人改的\n");
        p.T.Decide(third,true);
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.False(File.Exists(p.At("ran")));
        Assert.Equal("别人改的\n",File.ReadAllText(p.At("src/app.txt")));
        Assert.Contains("没有写入",model.Last(4));
        Assert.Equal(2,p.T.Notes("actionApproved").Count());
        Assert.Single(p.T.Notes("actionDenied"));
    }

    [Fact]
    public async Task S42_ReadOnlyStaysInsideTheProjectAndOnlyTheOwnerChangesIt()
    {
        var model=new Scripted(Use(Read("link.txt"),Read("../outside.txt"),Read("folder/outside.txt"),Read("src/app.txt")),
            Use(Run("touch ran")),Say("完"));
        await using var p=new Project(model);
        File.WriteAllText(Path.Combine(p.T.Root,"outside.txt"),"OUTSIDE");
        File.CreateSymbolicLink(p.At("link.txt"),"../outside.txt");
        File.CreateSymbolicLink(p.At("folder"),p.T.Root);
        Assert.Equal("DENIED",Code(()=>p.T.Call("access",new {session=p.T.Id,expected=p.T.Seq,mode="plan"})));
        var old=p.T.Snapshot().GetProperty("revision").GetString();
        p.Mode("plan");
        Assert.NotEqual(old,p.T.Snapshot().GetProperty("revision").GetString());
        // D-87. An unoffered command in plan mode is refused via role="tool" feedback without executing,
        // letting the model self-correct and finish cleanly instead of aborting the whole task.
        Assert.Equal("completed",(await p.Do()).GetProperty("phase").GetString());
        Assert.Equal(ProjectTools.Readers,model.Seen[0].Tools.Where(ProjectTools.Known));
        var results=model.Seen[1].Messages.Where(m=>m.Role=="tool").Select(m=>m.Content).ToArray();
        Assert.All(results[..3],r=>Assert.Contains("项目目录之外",r));
        Assert.DoesNotContain("OUTSIDE",string.Concat(results));
        Assert.Contains("2\t二",results[3]);
        Assert.Equal(3,model.Seen.Count);
        Assert.Contains("当前不可用",model.Seen[2].Messages[^1].Content);
        Assert.Contains(p.T.Notes("toolResult"),n=>n.TryGetProperty("code",out var c) && c.GetString()=="TOOL_FAILED");
        Assert.False(File.Exists(p.At("ran")));
    }

    // S-21, R-22. Inspect what the model sees, not the static schemas in the session snapshot.
    [Theory]
    [InlineData("plan")]
    [InlineData("ask")]
    [InlineData("acceptEdits")]
    [InlineData("full")]
    public async Task S21_EmptySkillCatalogKeepsProjectAndModeBoundaries(string mode)
    {
        var model=new Scripted(Say("好"));
        await using var p=new Project(model,bind:false,catalog:[]);
        Assert.Empty(p.T.Call("skills",new {}).GetProperty("skills").EnumerateArray());
        p.Mode(mode);
        await p.Do();
        Assert.DoesNotContain(Assert.Single(model.Seen).Tools,ProjectTools.Known);
        p.Bind();
        await p.Do();
        Assert.Equal(mode=="plan" ? ProjectTools.Readers : [..ProjectTools.Readers,..ProjectTools.Writers,ProjectTools.JobOutput,ProjectTools.JobKill],
            model.Seen[1].Tools.Where(ProjectTools.Known));
    }

    [Fact]
    public async Task S21_AnAuthorizedProjectDoesNotGiveToolsToAChatOnlyModel()
    {
        var model=new Scripted(Say("好"))
            {Profile=new("helper","纯对话","local",false,262144,2048,SupportsTools:false,Dialogue:true)};
        await using var p=new Project(model,catalog:[]);
        p.Mode("full");
        Assert.Equal("completed",(await p.Do()).GetProperty("phase").GetString());
        Assert.Empty(Assert.Single(model.Seen).Tools);
    }

    private static void SendWithSkill(Project p,string text)
    {
        var list=p.T.Call("skills",new {session=p.T.Id});
        var skill=list.GetProperty("skills")[0];
        p.T.Call("submit",p.T.Request(text) with {Skill=new(skill.GetProperty("id").GetString()!,
            skill.GetProperty("digest").GetString()!,list.GetProperty("catalog").GetString()!)});
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("ask")]
    [InlineData("acceptEdits")]
    [InlineData("full")]
    public async Task S21_ASkillNeitherAddsNorTakesAwayATool(string mode)
    {
        // D-49, R-13, R-22. Only the mode of the conversation decides what a message may do.
        var model=new Scripted(Say("好"));
        await using var p=new Project(model);
        p.Mode(mode);
        SendWithSkill(p,"把第二行改清楚");
        await p.T.Wait();
        await p.Do();
        var (chosen,plain)=(model.Seen[0],model.Seen[1]);
        Assert.Equal(mode=="plan" ? ProjectTools.Readers : [..ProjectTools.Readers,..ProjectTools.Writers,ProjectTools.JobOutput,ProjectTools.JobKill],
            chosen.Tools.Where(ProjectTools.Known));
        Assert.Equal(plain.Tools,chosen.Tools);
        // Apart from the method itself, both messages carry the same instruction word for word.
        const string end="</skill>";
        var text=chosen.Messages[0].Content;
        var from=text.IndexOf("\n用户本次选择了语义技能",StringComparison.Ordinal);
        Assert.Equal(plain.Messages[0].Content,text.Remove(from,text.IndexOf(end,StringComparison.Ordinal)+end.Length-from));
    }

    [Fact]
    public async Task S21_ASkillInTheDefaultModeWaitsForEachChangeAndFollowsLiveModeSwitches()
    {
        // D-45, D-49. Choosing a skill is not an approval, and a live mode switch applies to a skill turn too.
        var model=new Scripted(
            Use(Read("src/app.txt")),
            Use(Edit("src/app.txt","一","壹"),Edit("src/app.txt","二","贰"),Run("touch ran")),
            Say("写好了"));
        await using var p=new Project(model);
        SendWithSkill(p,"把前两行定下来");
        var first=await p.T.Wait("action");
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        p.T.Decide(first,true);
        var second=await p.T.Wait("action");
        Assert.Equal("壹\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        // Upgrading to acceptEdits mid-turn unblocks edit #2 while still pausing at the command.
        p.Mode("acceptEdits");
        var cmd=await p.T.Wait("action");
        Assert.Equal("touch ran",cmd.GetProperty("command").GetString());
        Assert.Equal("STALE",Code(()=>p.T.Decide(second,true)));
        p.T.Decide(cmd,false);
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal("壹\n贰\n三\n",File.ReadAllText(p.At("src/app.txt")));
        Assert.False(File.Exists(p.At("ran")));
    }

    [Fact]
    public async Task D45_ModeChangesWhileWaitingForAnswerTakeEffectNextRoundAndBranchKeepsIt()
    {
        var model=new Scripted(
            Use((Dialogue.Ask,new {questions=new[]{new {question="哪一处？"}}})),
            Use(Read("src/app.txt")),
            Use(Edit("src/app.txt","二","贰")),
            Say("改好了"));
        await using var p=new Project(model);
        p.Mode("plan");
        var seqBeforeSend=p.T.Seq;
        p.T.Send("先看看再改");
        while (!p.T.Snapshot().TryGetProperty("ask",out _)) await Task.Delay(5);
        // Round 1 started in plan mode: only read tools offered.
        Assert.Equal(ProjectTools.Readers,model.Seen[0].Tools.Where(ProjectTools.Known));
        // Signed page still cannot change access while busy.
        Assert.Equal("DENIED",Code(()=>p.T.Call("access",new {session=p.T.Id,expected=p.T.Seq,mode="full"})));
        // Trusted Host can switch access while busy, even using a pre-progress sequence number.
        p.T.Call("access",new {session=p.T.Id,expected=seqBeforeSend,mode="full"},true);
        Assert.Equal("full",p.T.Snapshot().GetProperty("access").GetString());
        p.T.Call("answer",new {session=p.T.Id,task=p.T.Current,decision=p.T.Snapshot().GetProperty("ask").GetProperty("decision").GetString()});
        var end=await p.T.Wait();
        Assert.Equal("completed",end.GetProperty("phase").GetString());
        // Next round immediately gained write tools and updated system prompt.
        Assert.Contains(ProjectTools.Edit,model.Seen[1].Tools);
        Assert.Contains("完全访问",model.Seen[1].Messages[0].Content);
        Assert.Equal("一\n贰\n三\n",File.ReadAllText(p.At("src/app.txt")));
        var child=Wire.Id();
        p.T.Call("fork",new {session=p.T.Id,expected=end.GetProperty("seq").GetInt64(),child});
        p.T.Id=child;
        Assert.Equal("full",p.T.Snapshot().GetProperty("access").GetString());
    }

    [Fact]
    public async Task D45_SwitchingAccessWhileWaitingForActionResolvesPendingImmediately()
    {
        // Subcase A + B + C: ask -> acceptEdits unblocks pending edit & runs second edit, keeps command pending;
        // acceptEdits -> ask keeps command pending; ask -> full unblocks pending command.
        var model=new Scripted(
            Use(Read("src/app.txt")),
            Use(Edit("src/app.txt","一","壹"),Edit("src/app.txt","二","贰"),Run("touch ran")),
            Say("全部完成"));
        await using var p=new Project(model);
        p.T.Send("连续改两处再跑命令");
        var firstEdit=await p.T.Wait("action");
        Assert.Equal("ask",firstEdit.GetProperty("access").GetString());
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        // Upgrade to acceptEdits: immediately unblocks edit #1 and runs edit #2, stops at command.
        p.Mode("acceptEdits");
        var pendingCmd=await p.T.Wait("action");
        Assert.Equal("touch ran",pendingCmd.GetProperty("command").GetString());
        Assert.Equal("acceptEdits",pendingCmd.GetProperty("access").GetString());
        Assert.Equal("壹\n贰\n三\n",File.ReadAllText(p.At("src/app.txt")));
        // Stale approval for already auto-approved edit #1 is rejected.
        Assert.Equal("STALE",Code(()=>p.T.Decide(firstEdit,true)));
        // Switching back to ask while waiting on command keeps it pending.
        p.Mode("ask");
        Assert.Equal("action",p.T.Snapshot().GetProperty("pending").GetString());
        Assert.False(File.Exists(p.At("ran")));
        // Upgrading to full immediately unblocks and runs the pending command.
        p.Mode("full");
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.True(File.Exists(p.At("ran")));

        // Subcase D: downgrading ask -> plan while waiting on an edit immediately rejects it and continues read-only.
        var planModel=new Scripted(
            Use(Read("src/app.txt")),
            Use(Edit("src/app.txt","三","叁")),
            Say("已按计划模式说明"));
        await using var p2=new Project(planModel);
        p2.T.Send("改第三行");
        var pendingEdit=await p2.T.Wait("action");
        p2.Mode("plan");
        Assert.Equal("completed",(await p2.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p2.At("src/app.txt")));
        Assert.Contains("计划模式",planModel.Last(2));
        Assert.Equal(ProjectTools.Readers,planModel.Seen[2].Tools.Where(ProjectTools.Known));
        Assert.Equal("STALE",Code(()=>p2.T.Decide(pendingEdit,true)));

        // Subcase E: external file change while waiting still blocks write even after upgrading to acceptEdits.
        var digestModel=new Scripted(Use(Read("src/app.txt")),Use(Edit("src/app.txt","一","壹")),Say("收到"));
        await using var p3=new Project(digestModel);
        p3.T.Send("改第一行");
        await p3.T.Wait("action");
        File.WriteAllText(p3.At("src/app.txt"),"外部改动\n");
        p3.Mode("acceptEdits");
        Assert.Equal("completed",(await p3.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal("外部改动\n",File.ReadAllText(p3.At("src/app.txt")));
        Assert.Contains("没有写入",digestModel.Last(2));
    }

    [Fact]
    public async Task D45_DowngradingMidResponseAndDuringRunningCommandEnforcesNewMode()
    {
        // 1) Downgrade full -> plan while LLM is in-flight: returned write/run calls are refused cleanly without crashing.
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var round=0;
        var model=new BlockingModel(async (turn,ct)=>
        {
            if (Interlocked.Increment(ref round)==1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return Use(Read("src/app.txt"),Edit("src/app.txt","一","壹"),Run("touch never"))(turn);
            }
            return Say("收到计划模式")(turn);
        });
        await using var p=new Project(model);
        p.Mode("full");
        p.T.Send("读改跑");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        p.Mode("plan");
        release.TrySetResult();
        var done=await p.T.Wait();
        Assert.Equal("completed",done.GetProperty("phase").GetString());
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        Assert.False(File.Exists(p.At("never")));
        Assert.Equal(ProjectTools.Readers,model.Seen[1].Tools.Where(ProjectTools.Known));
        Assert.Contains("计划模式",model.Seen[1].Messages[0].Content);

        // 2) Downgrade full -> ask while LLM is in-flight: returned edit pauses for approval instead of running directly.
        var entered2=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release2=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var round2=0;
        var model2=new BlockingModel(async (turn,ct)=>
        {
            var r=Interlocked.Increment(ref round2);
            if (r==1) return Use(Read("src/app.txt"))(turn);
            if (r==2)
            {
                entered2.TrySetResult();
                await release2.Task.WaitAsync(ct);
                return Use(Edit("src/app.txt","一","壹"))(turn);
            }
            return Say("完成")(turn);
        });
        await using var p2=new Project(model2);
        p2.Mode("full");
        p2.T.Send("改文件");
        await entered2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        p2.Mode("ask");
        release2.TrySetResult();
        var pending=await p2.T.Wait("action");
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p2.At("src/app.txt")));
        p2.T.Decide(pending,true);
        Assert.Equal("completed",(await p2.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal("壹\n二\n三\n",File.ReadAllText(p2.At("src/app.txt")));

        // 3) D-45 A2: an already-started command finishes when downgraded to plan, while the very next edit in the same batch is refused.
        var cmdModel=new Scripted(
            Use(Read("src/app.txt")),
            Use(Run("echo STARTED > mark; while [ ! -f go ]; do sleep 0.02; done; echo DONE > finished"),
                Edit("src/app.txt","二","贰")),
            Say("完"));
        await using var p3=new Project(cmdModel);
        p3.Mode("full");
        p3.T.Send("先跑命令再改文件");
        for (int i=0;i<500 && !File.Exists(p3.At("mark"));i++) await Task.Delay(10);
        Assert.True(File.Exists(p3.At("mark")));
        p3.Mode("plan");
        File.WriteAllText(p3.At("go"),"1");
        Assert.Equal("completed",(await p3.T.Wait()).GetProperty("phase").GetString());
        Assert.True(File.Exists(p3.At("finished")));
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p3.At("src/app.txt")));
        Assert.Equal(ProjectTools.Readers,cmdModel.Seen[2].Tools.Where(ProjectTools.Known));
    }

    [Fact]
    public async Task D45_ReviewQuickSwitchAtomicallyChangesModeAndApproves()
    {
        var model=new Scripted(
            Use(Read("src/app.txt")),
            Use(Edit("src/app.txt","一","壹"),Edit("src/app.txt","二","贰"),Run("echo 1 > c1"),Run("echo 2 > c2")),
            Say("全好"));
        await using var p=new Project(model);
        p.T.Send("批量改文件并跑命令");
        var firstEdit=await p.T.Wait("action");
        var firstId=firstEdit.GetProperty("decision").GetString();
        // Invalid quick-switch modes are rejected without clearing the pending approval or changing mode.
        Assert.Equal("BAD_INPUT",Code(()=>p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision=firstId,approve=true,mode="plan"},true)));
        Assert.Equal("BAD_INPUT",Code(()=>p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision=firstId,approve=false,mode="acceptEdits"},true)));
        Assert.Equal("DENIED",Code(()=>p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision=firstId,approve=true,mode="acceptEdits"},false)));
        Assert.Equal("ask",p.T.Snapshot().GetProperty("access").GetString());
        // Atomic 允许编辑并批准: edits #1 and #2 both run, command #1 pauses.
        p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision=firstId,approve=true,mode="acceptEdits"},true);
        var firstCmd=await p.T.Wait("action");
        Assert.Equal("echo 1 > c1",firstCmd.GetProperty("command").GetString());
        Assert.Equal("acceptEdits",p.T.Snapshot().GetProperty("access").GetString());
        Assert.Equal("壹\n贰\n三\n",File.ReadAllText(p.At("src/app.txt")));
        // acceptEdits does not permit commands without asking -> rejected cleanly.
        var cmdId=firstCmd.GetProperty("decision").GetString();
        Assert.Equal("BAD_INPUT",Code(()=>p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision=cmdId,approve=true,mode="acceptEdits"},true)));
        // Atomic 完全访问并批准: command #1 and #2 both run.
        p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision=cmdId,approve=true,mode="full"},true);
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal("full",p.T.Snapshot().GetProperty("access").GetString());
        Assert.True(File.Exists(p.At("c1")));
        Assert.True(File.Exists(p.At("c2")));
    }

    [Fact]
    public async Task D45_ConcurrentAccessConflictsWhileTaskProgressDoesNotAndPolicyIsExhaustive()
    {
        var model=new Scripted(Use(Read("src/app.txt")),Use(Edit("src/app.txt","一","壹")),Say("好"));
        await using var p=new Project(model);
        var windowASeq=p.T.Seq;
        var windowBSeq=p.T.Seq;
        p.T.Send("改");
        await p.T.Wait("action");
        // Sequence has advanced due to accepted/running/tool/actionReview, yet no access event occurred -> Window A succeeds.
        Assert.True(p.T.Seq>windowASeq);
        p.T.Call("access",new {session=p.T.Id,expected=windowASeq,mode="acceptEdits"},true);
        // Window B still holds the stale pre-access sequence -> STALE, never overwrites Window A's choice.
        Assert.Equal("STALE",Code(()=>p.T.Call("access",new {session=p.T.Id,expected=windowBSeq,mode="full"},true)));
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal("acceptEdits",p.T.Snapshot().GetProperty("access").GetString());
        // Archived sessions remain read-only.
        p.T.Call("organize",new {session=p.T.Id,expected=p.T.Seq,action="archive"});
        Assert.Equal("READ_ONLY",Code(()=>p.Mode("full")));

        // Exhaustive check over all 4 AccessModes x 6 ProjectTools.
        var expected=new Dictionary<(AccessMode,string),ToolPolicy>
        {
            [(AccessMode.Plan,ProjectTools.Find)]=ToolPolicy.AllowInProject,
            [(AccessMode.Plan,ProjectTools.Search)]=ToolPolicy.AllowInProject,
            [(AccessMode.Plan,ProjectTools.ReadFile)]=ToolPolicy.AllowInProject,
            [(AccessMode.Plan,ProjectTools.WriteFile)]=ToolPolicy.Deny,
            [(AccessMode.Plan,ProjectTools.Edit)]=ToolPolicy.Deny,
            [(AccessMode.Plan,ProjectTools.Run)]=ToolPolicy.Deny,
            [(AccessMode.Ask,ProjectTools.Find)]=ToolPolicy.AllowInProject,
            [(AccessMode.Ask,ProjectTools.Search)]=ToolPolicy.AllowInProject,
            [(AccessMode.Ask,ProjectTools.ReadFile)]=ToolPolicy.AllowInProject,
            [(AccessMode.Ask,ProjectTools.WriteFile)]=ToolPolicy.AskInProject,
            [(AccessMode.Ask,ProjectTools.Edit)]=ToolPolicy.AskInProject,
            [(AccessMode.Ask,ProjectTools.Run)]=ToolPolicy.Ask,
            [(AccessMode.AcceptEdits,ProjectTools.Find)]=ToolPolicy.AllowInProject,
            [(AccessMode.AcceptEdits,ProjectTools.Search)]=ToolPolicy.AllowInProject,
            [(AccessMode.AcceptEdits,ProjectTools.ReadFile)]=ToolPolicy.AllowInProject,
            [(AccessMode.AcceptEdits,ProjectTools.WriteFile)]=ToolPolicy.AllowInProject,
            [(AccessMode.AcceptEdits,ProjectTools.Edit)]=ToolPolicy.AllowInProject,
            [(AccessMode.AcceptEdits,ProjectTools.Run)]=ToolPolicy.Ask,
            [(AccessMode.Full,ProjectTools.Find)]=ToolPolicy.AllowAny,
            [(AccessMode.Full,ProjectTools.Search)]=ToolPolicy.AllowAny,
            [(AccessMode.Full,ProjectTools.ReadFile)]=ToolPolicy.AllowAny,
            [(AccessMode.Full,ProjectTools.WriteFile)]=ToolPolicy.AllowAny,
            [(AccessMode.Full,ProjectTools.Edit)]=ToolPolicy.AllowAny,
            [(AccessMode.Full,ProjectTools.Run)]=ToolPolicy.AllowAny,
        };
        foreach (var ((m,tool),pol) in expected)
        {
            Assert.Equal(pol,ProjectTools.Evaluate(m,tool));
            Assert.Equal(pol is ToolPolicy.Ask or ToolPolicy.AskInProject,ProjectTools.NeedsApproval(m,tool));
            Assert.Equal(pol is ToolPolicy.AllowInProject or ToolPolicy.AllowAny,ProjectTools.AllowsWithoutAsking(m,tool));
        }
    }

    private sealed class BlockingModel(Func<Turn,CancellationToken,Task<Completion>> respond) : IModel
    {
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; init; }=new("helper","项目模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return respond(turn,token);
        }
    }

    [Fact]
    public async Task S43_AfterARestartTheFolderMustBeChosenAgain()
    {
        var model=new Scripted(Say("好"));
        await using var p=new Project(model);
        p.Mode("ask");
        await p.T.Restart(new PracticeModel(),model);
        var state=p.T.Snapshot();
        Assert.Equal("ask",state.GetProperty("access").GetString());
        // D-87. Once bound, project folder authority survives restarts without re-prompting.
        Assert.True(state.GetProperty("folder").GetBoolean());
        await p.Do("重启后直接用目录");
        Assert.Contains(ProjectTools.Run,model.Seen[^1].Tools);
        Assert.Contains("默认权限",model.Seen[^1].Messages[0].Content);
        Assert.Equal("WORKSPACE",Code(()=>p.Bind(p.T.Root)));
        // A replaced folder is another folder and fails fast with FOLDER instead of silently stripping tools.
        Directory.Move(p.Folder,p.Folder+"-old");
        Directory.CreateDirectory(p.Folder);
        Assert.Equal("FOLDER",Code(()=>p.T.Send("换过的目录")));
        await p.T.Restart(new PracticeModel(),model);
        Assert.False(p.T.Snapshot().GetProperty("folder").GetBoolean());
        Assert.Equal("FOLDER",Code(()=>p.T.Send("重启后仍拒绝替换目录")));
        // Restoring the original directory and rebinding restores full tool access.
        Directory.Delete(p.Folder);
        Directory.Move(p.Folder+"-old",p.Folder);
        p.Bind();
        Assert.True(p.T.Snapshot().GetProperty("folder").GetBoolean());
        await p.Do("找回目录");
        Assert.Contains(ProjectTools.Run,model.Seen[^1].Tools);
    }

    [Fact]
    public async Task S40_LongeRecordsAndSelectedMaterialsStayOutOfReach()
    {
        Project? p=null;
        string Shared()=>Path.Combine(p!.T.Root,"model-providers-v1");
        var model=new Scripted(turn=>Use(Read(p!.T.Store+"/x"),Read(p.T.Store.ToUpperInvariant()+"/x"),
            Read(Shared()+"/providers.json"))(turn),Say("完"));
        p=new(model,bind:false);
        await using var _=p;
        // D-41. The bundled workbench keeps its provider settings outside its own store.
        await p.T.Desk.DisposeAsync();
        p.T.Desk=new AgentDesk(p.T.App with {Providers=new(Shared(),[])},[new PracticeModel(),model]);
        p.Bind();
        p.Mode("full");
        await p.Do();
        Assert.Equal(3,model.Seen[1].Messages.Count(m=>m.Role=="tool"));
        Assert.All(model.Seen[1].Messages.Where(m=>m.Role=="tool"),m=>Assert.Contains("Longe 保存会话",m.Content));
    }

    // D-40. AcceptEdits allows project file writes directly while still asking before running commands,
    // and unbound sessions can switch access modes before choosing a folder.
    [Fact]
    public async Task D40_AcceptEditsRunsFileEditsDirectlyAsksOnCommandsAndWorksBeforeBinding()
    {
        var model=new Scripted(Use(Read("src/app.txt")),Use(Edit("src/app.txt","一","壹")),Use(Run("touch ran")),Say("完"));
        await using var p=new Project(model,bind:false);
        Assert.Equal("ask",p.T.Snapshot().GetProperty("access").GetString());
        p.Mode("acceptEdits");
        Assert.Equal("acceptEdits",p.T.Snapshot().GetProperty("access").GetString());
        p.Bind();
        Assert.Equal("acceptEdits",p.T.Snapshot().GetProperty("access").GetString());
        p.T.Send("修改并执行");
        var pending=await p.T.Wait("action");
        Assert.Equal("壹\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        Assert.Equal("touch ran",pending.GetProperty("command").GetString());
        p.T.Decide(pending,false);
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.False(File.Exists(p.At("ran")));
    }

    [Fact]
    public async Task S40_OldResultsMakeRoomAndEveryCallKeepsAnAnswer()
    {
        var model=new Scripted([..Enumerable.Range(0,9).Select(_=>Use(Read("big.txt"))),Say("完")])
            {Profile=new("helper","小模型","local",false,64*1024,2048,MaxInput:62*1024,Dialogue:true)};
        await using var p=new Project(model);
        File.WriteAllText(p.At("big.txt"),string.Concat(Enumerable.Repeat(new string('x',99)+"\n",80)));
        Assert.Equal("completed",(await p.Do()).GetProperty("phase").GetString());
        var last=model.Seen[^1].Messages;
        Assert.Equal(9,last.Count(m=>m.Role=="tool"));
        Assert.Contains(last,m=>m.Content.Contains("已省略"));
        Assert.Contains("xxx",last[^1].Content);
    }

    [Fact]
    public void LineDiffCountsAndShowsOnlyTheChange()
    {
        var (added,removed,text)=LineDiff.Between("a\nb\nc\nd\n","a\nB\nc\nd\ne\n");
        Assert.Equal((2,1),(added,removed));
        Assert.Contains("-b\n+B\n",text);
        Assert.Equal((1,0),(LineDiff.Between("","新").Added,LineDiff.Between("","新").Removed));
        Assert.Equal((0,0,"（内容没有变化）\n"),LineDiff.Between("同","同"));
    }

    private static string Lines(int from,int to)=>string.Concat(Enumerable.Range(from,to-from+1).Select(i=>$"第 {i} 条规定\n"));
    private static string[] Marked(LineDiff.Spot spot)=>[..spot.Rows.Select(r=>r.Mark+string.Join('|',r.Parts))];
    private static (string Gone,string Came) Edited(string before,string after)
    {
        var rows=Assert.Single(LineDiff.Compare(before,after).Spots).Rows;
        return (string.Join('|',Assert.Single(rows,r=>r.Mark=='-').Parts),string.Join('|',Assert.Single(rows,r=>r.Mark=='+').Parts));
    }

    [Fact]
    public void S41_ChangesFarApartAreListedOneByOneWithoutTheLinesBetween()
    {
        var before=Lines(1,900);
        var after=before.Replace("第 8 条规定\n","").Replace("第 700 条规定","第 700 条暂缓");
        var change=LineDiff.Compare(before,after);
        Assert.Equal((1,2,0),(change.Added,change.Removed,change.Hidden));
        Assert.Equal([5,697],change.Spots.Select(s=>s.Line));
        Assert.Equal([" 第 5 条规定"," 第 6 条规定"," 第 7 条规定","-|第 8 条规定"," 第 9 条规定"," 第 10 条规定"," 第 11 条规定"],Marked(change.Spots[0]));
        Assert.Equal(["-第 700 条|规定","+第 700 条|暂缓"],Marked(change.Spots[1])[3..5]);
        // The chat folds the same way. Its line numbers are those of the file as written.
        var text=LineDiff.Between(before,after).Text;
        Assert.Contains("@@ 第 5 行起\n",text);
        Assert.Contains("@@ 第 696 行起\n",text);
        Assert.DoesNotContain("第 300 条规定",text);
        // Changes whose surroundings touch stay together.
        Assert.Single(LineDiff.Compare(before,before.Replace("第 20 条规定","改").Replace("第 27 条规定","改")).Spots);
        Assert.Equal(2,LineDiff.Compare(before,before.Replace("第 20 条规定","改").Replace("第 28 条规定","改")).Spots.Length);
    }

    [Fact]
    public void S41_OnlyTheWordsThatChangeAreMarkedInsideALine()
    {
        var long1=string.Concat(Enumerable.Repeat("新会话输入时保留山水，",60));
        Assert.Equal(("| D-37 | "+long1+"输入框|继续|用毛玻璃 |","| D-37 | "+long1+"输入框|不再|用毛玻璃 |"),
            Edited("前\n| D-37 | "+long1+"输入框继续用毛玻璃 |\n后","前\n| D-37 | "+long1+"输入框不再用毛玻璃 |\n后"));
        // Latin words and emoji stay whole, and a lone match between two changes is not worth pointing out.
        Assert.Equal(("新会话默认 |ask|，可以切换","新会话默认 |acceptEdits|，可以切换"),Edited("新会话默认 ask，可以切换","新会话默认 acceptEdits，可以切换"));
        Assert.Equal(("核对后写上 |👩‍🏫| 再发出","核对后写上 |👩‍🔬| 再发出"),Edited("核对后写上 👩‍🏫 再发出","核对后写上 👩‍🔬 再发出"));
        Assert.Equal(("上一场结束，|甲的乙|开始","上一场结束，|丙的丁|开始"),Edited("上一场结束，甲的乙开始","上一场结束，丙的丁开始"));
        // Text that is only added leaves an empty part on the other side. So does a change nobody can see.
        Assert.Equal(("写文件前先问。|","写文件前先问。|命令也一样。"),Edited("写文件前先问。","写文件前先问。命令也一样。"));
        Assert.Equal(("十点集合。|\r","十点集合。|"),Edited("十点集合。\r","十点集合。"));
        // Lines with little in common are not one line edited.
        Assert.Equal(("|会议室规则","|完全不同的内容"),Edited("会议室规则","完全不同的内容"));
        // A new line in front does not take the place of the edited one.
        var rows=Assert.Single(LineDiff.Compare("写文件前先问用户。","上面新加的一段，与后文无关。\n写文件前先请用户批准。").Spots).Rows;
        Assert.Equal(["+|上面新加的一段，与后文无关。","-写文件前先|问用户|。","+写文件前先|请用户批准|。"],Marked(new(1,rows)));
        // Edited lines in a row are read in pairs, each line before and after.
        rows=Assert.Single(LineDiff.Compare("| 甲 | 可以写 |\n| 乙 | 可以写 |\n要删的一行","| 甲 | 不可以写 |\n| 乙 | 先问再写 |\n新加").Spots).Rows;
        Assert.Equal(["-| 甲 | ||可以写 |","+| 甲 | |不|可以写 |","-| 乙 | |可以|写 |","+| 乙 | |先问再|写 |","-|要删的一行","+|新加"],Marked(new(1,rows)));
    }

    // What is listed, applied to the original, gives exactly the text that will be written.
    internal static string Apply(string before,LineDiff.Change change)
    {
        string[] lines=before.Length==0 ? [] : before.Split('\n');
        var result=new List<string>();
        int at=0;
        foreach (var spot in change.Spots)
        {
            result.AddRange(lines[at..(spot.Line-1)]);
            at=spot.Line-1;
            foreach (var row in spot.Rows)
            {
                if (row.Mark!='+') Assert.Equal(lines[at++],string.Concat(row.Parts));
                if (row.Mark!='-') result.Add(string.Concat(row.Parts));
            }
        }
        result.AddRange(lines[at..]);
        return string.Join('\n',result);
    }

    [Fact]
    public void S41_WhatIsListedTurnsTheOriginalIntoExactlyTheNewText()
    {
        string[] words=["规定","批准","写入"," ","，","ask","D-37","。","\r","👩‍🏫","|","不"];
        for (int seed=0;seed<600;seed++)
        {
            var random=new Random(seed);
            string Line()=>string.Concat(Enumerable.Range(0,random.Next(0,9)).Select(_=>words[random.Next(words.Length)]));
            var lines=Enumerable.Range(0,random.Next(0,40)).Select(_=>Line()).ToList();
            var before=string.Join('\n',lines);
            for (int n=random.Next(0,7);n>0;n--)
            {
                var at=random.Next(lines.Count+1);
                if (at==lines.Count || random.Next(3)==0) lines.Insert(at,Line());
                else if (random.Next(2)==0) lines.RemoveAt(at);
                else lines[at]=lines[at].Insert(lines[at].Length/2,words[random.Next(words.Length)]);
            }
            var after=string.Join('\n',lines);
            var change=LineDiff.Compare(before,after);
            Assert.Equal(after,Apply(before,change));
            var rows=change.Spots.SelectMany(s=>s.Rows).ToArray();
            Assert.Equal((change.Added,change.Removed,0),(rows.Count(r=>r.Mark=='+'),rows.Count(r=>r.Mark=='-'),change.Hidden));
            Assert.All(rows.Where(r=>r.Mark==' '),r=>Assert.Single(r.Parts));
            // Both sides of an edited line agree on every part that stays.
            string[][] Kept(char mark)=>[..rows.Where(r=>r.Mark==mark && r.Parts is not ["",_]).Select(r=>r.Parts.Where((_,i)=>i%2==0).ToArray())];
            Assert.Equal(Kept('-'),Kept('+'));
        }
    }

    [Fact]
    public void S41_AListThatStopsEarlySaysHowMuchIsMissing()
    {
        var before=Lines(1,3000);
        var rewritten=LineDiff.Compare(before,Lines(5001,7500));
        Assert.Equal((2500,3000),(rewritten.Added,rewritten.Removed));
        var listed=rewritten.Spots.SelectMany(s=>s.Rows).ToArray();
        Assert.Equal(LineDiff.MaxRows,listed.Length);
        Assert.Equal(5500,rewritten.Hidden+listed.Count(r=>r.Mark!=' '));
        Assert.Equal((1000,1000),(listed.Count(r=>r.Mark=='-'),listed.Count(r=>r.Mark=='+')));
        // One word replaced all over a file too long to line up still lists only the lines it touches.
        var after=before.Replace("第 2 条规定","第 2 条暂缓").Replace("第 2999 条规定","第 2999 条暂缓");
        var replaced=LineDiff.Compare(before,after);
        Assert.Equal((2,2,0,2),(replaced.Added,replaced.Removed,replaced.Hidden,replaced.Spots.Length));
        Assert.Equal(after,Apply(before,replaced));
    }

    // D-87. Mixed read->edit->read preserves call order; glob expands {a,b}; search strips CRLF;
    // accepting a plan carries pinned instructions into the execution turn.
    [Fact]
    public async Task D87_WorkOrderGlobBraceCrlfSearchAndAcceptedPlanPinnedInstructions()
    {
        var model=new Scripted(
            // Step 1: read -> edit -> read in one batch must observe the edit in the second read.
            Use(
                Read("src/app.txt"),
                Edit("src/app.txt","一","壹"),
                Read("src/app.txt"),
                (ProjectTools.Find,new {pattern="**/*.{md,txt}"}),
                (ProjectTools.Search,new {pattern="alpha$",path="docs/crlf.txt"})),
            Say("顺序和工具核对完成"));
        await using var p=new Project(model);
        Directory.CreateDirectory(p.At("docs"));
        File.WriteAllText(p.At("docs/a.md"),"# a\n");
        File.WriteAllText(p.At("docs/crlf.txt"),"alpha\r\nbeta\r\n");
        File.WriteAllText(p.At("docs/skip.json"),"{}\n");
        p.Mode("full");
        Assert.Equal("completed",(await p.Do("测试顺序与工具")).GetProperty("phase").GetString());
        var tools=model.Seen[1].Messages.Where(m=>m.Role=="tool").Select(m=>m.Content).ToArray();
        Assert.Equal(5,tools.Length);
        Assert.Contains("1\t一",tools[0]);
        Assert.Contains("已写入",tools[1]);
        Assert.Contains("1\t壹",tools[2]);
        Assert.Contains("docs/a.md",tools[3]);
        Assert.Contains("docs/crlf.txt",tools[3]);
        Assert.DoesNotContain("docs/skip.json",tools[3]);
        Assert.Contains("1: alpha",tools[4]);

        // Plan acceptance carries project AGENTS.md pinned instructions into the execution job.
        var planModel=new Scripted(
            Use((ProjectPlan.Tool,new
            {
                goal="验证置顶指令继承",
                criteria=new[]{"执行回合收到置顶规范"},
                outOfScope=Array.Empty<string>(),
                plannedFiles=new[]{"src/app.txt"},
                verifyCommands=Array.Empty<string>()
            })),
            Say("已按规范执行"));
        await using var p2=new Project(planModel);
        File.WriteAllText(p2.At("AGENTS.md"),"D87-PINNED-SENTINEL: 必须先核对再动。\n");
        p2.Mode("plan");
        p2.T.Send("做一份计划");
        var preview=await p2.T.Wait("projectPlan");
        var taskId=p2.T.Current;
        p2.T.Call("decide",new
        {
            session=p2.T.Id,
            task=taskId,
            decision=preview.GetProperty("decision").GetString(),
            approve=true,
            mode="acceptEdits",
            expectedKind="projectPlan",
            planDigest=preview.GetProperty("digest").GetString(),
            expectedSeq=preview.GetProperty("expectedSeq").GetInt64(),
            permissionRevision=preview.GetProperty("permissionRevision").GetString(),
            generation=preview.GetProperty("generation").GetInt64()
        },true);
        Assert.Equal("completed",(await p2.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal(2,planModel.Seen.Count);
        Assert.Contains("D87-PINNED-SENTINEL",planModel.Seen[1].Messages[0].Content);
    }

    private static string RootsFile(Project p)=>Path.Combine(p.T.Store,"connection","project-roots-v1.json");

    // D-87, S-43. A folder that is only away keeps its binding, whatever else is bound meanwhile.
    [Fact]
    public async Task D87_FolderThatComesBackOpensAgainAndOtherProjectsNeverDropIt()
    {
        var model=new Scripted(Say("好"));
        await using var p=new Project(model);
        var first=p.T.Id;
        Directory.Move(p.Folder,p.Folder+"-away");
        await p.T.Restart(new PracticeModel(),model);
        Assert.Equal("FOLDER",Code(()=>p.T.Send("目录不在")));
        Assert.Empty(model.Seen);

        // Another project is bound while the first folder is away, which rewrites the record.
        var other=Path.Combine(p.T.Root,"other");
        Directory.CreateDirectory(other);
        p.T.Id=Wire.Id();
        p.T.Call("create",new {session=p.T.Id});
        p.Bind(other);
        await p.T.Restart(new PracticeModel(),model);
        p.T.Id=first;
        Assert.False(p.T.Snapshot().GetProperty("folder").GetBoolean());

        Directory.Move(p.Folder+"-away",p.Folder);
        Assert.Equal("completed",(await p.Do("放回来了")).GetProperty("phase").GetString());
        Assert.Contains(ProjectTools.ReadFile,model.Seen[^1].Tools);
        Assert.True(p.T.Snapshot().GetProperty("folder").GetBoolean());
    }

    // D-87. A withdrawn folder must not come back after a restart, even when the record cannot be rewritten.
    [Fact]
    public async Task D87_RevocationHoldsAfterRestartEvenWhenTheRecordCannotBeWritten()
    {
        var model=new Scripted(Say("好"));
        await using var p=new Project(model);
        var record=RootsFile(p);
        Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(record));
        // Neither rewriting nor deleting works while something else sits in its place.
        File.Move(record,record+".kept");
        Directory.CreateDirectory(record);
        Assert.Equal("STORAGE",Code(()=>p.T.Call("revoke",new {session=p.T.Id},true)));
        Assert.Equal("STORAGE",Code(()=>p.T.Call("revoke",new {session=p.T.Id},true)));
        Directory.Delete(record);
        File.Move(record+".kept",record);
        Assert.False(p.T.Snapshot().GetProperty("folder").GetBoolean());
        Assert.Equal("FOLDER",Code(()=>p.T.Send("撤回后")));
        // The owner is told, tries again, and this time the record is gone for good.
        p.T.Call("revoke",new {session=p.T.Id},true);
        await p.T.Restart(new PracticeModel(),model);
        Assert.False(p.T.Snapshot().GetProperty("folder").GetBoolean());
        Assert.Equal("FOLDER",Code(()=>p.T.Send("重启后")));
        Assert.Empty(model.Seen);
    }

    // D-87, R-27. Leaving plan mode withdraws the draft, so the model is not asked for another plan.
    [Fact]
    public async Task D87_LeavingPlanModeWithdrawsTheDraftWithoutAskingForARevision()
    {
        var model=new Scripted(Use((ProjectPlan.Tool,new {goal="改一处",criteria=new[]{"改好"},outOfScope=Array.Empty<string>(),
            plannedFiles=new[]{"src/app.txt"},verifyCommands=Array.Empty<string>()})),Say("直接改"));
        await using var p=new Project(model);
        p.Mode("plan");
        p.T.Send("先出计划");
        await p.T.Wait("projectPlan");
        p.Mode("acceptEdits");
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        var told=model.Last(1);
        Assert.Contains("按新的访问权限继续",told);
        Assert.DoesNotContain("propose_plan",told);
        Assert.DoesNotContain(ProjectPlan.Tool,model.Seen[1].Tools);
        Assert.Contains(ProjectTools.WriteFile,model.Seen[1].Tools);
    }

    // D-87, R-3. A refused call never started: the ledger, the turn check and the replay all say so.
    [Fact]
    public async Task D87_RefusedCallsAreNeverCountedAsRunAndStayReplayable()
    {
        var model=new Scripted(
            _=>new("",[new("bad",ProjectTools.Run,"{not json"),new("list",ProjectTools.ReadFile,"[1]"),
                new("odd",new string('x',300),"{}")],new(1,1)),
            Say("换个办法"));
        await using var p=new Project(model);
        p.Mode("full");
        Assert.Equal("completed",(await p.Do()).GetProperty("phase").GetString());
        var replayed=model.Seen[1].Messages.Single(m=>m.Calls is {Length:>0}).Calls!;
        Assert.All(replayed,c=>Assert.Equal("{}",c.Arguments));
        Assert.Empty(p.T.Notes("toolStarted"));
        Assert.All(p.T.Notes("tool"),n=>Assert.True(n.GetProperty("code").GetString()!.Length<=64));
        var state=p.T.Snapshot().GetRawText();
        Assert.DoesNotContain("\"command\":\"调用校验",state);
        using var body=JsonDocument.Parse(AnthropicMessagesWire.Serialize(ProviderTests.MessagesCall(),model.Seen[1]));
        Assert.True(body.RootElement.TryGetProperty("messages",out _));
    }

    // D-87. Alternatives keep their own wildcards, and long output keeps its order around a split character.
    [Fact]
    public async Task D87_GlobAlternativesHoldWildcardsAndLongOutputStaysInOrder()
    {
        // 8191 characters, then an emoji across the head limit, then text that must not slip in front of it.
        var model=new Scripted(Use((ProjectTools.Find,new {pattern="{*.md,app.*}"}),
            Run("printf 'a%.0s' $(seq 8191); printf '\\xf0\\x9f\\x98\\x80'; sleep 0.3; printf 'Z%.0s' $(seq 40000)")),Say("好"));
        await using var p=new Project(model);
        File.WriteAllText(p.At("read.md"),"x");
        File.WriteAllText(p.At("skip.json"),"x");
        p.Mode("full");
        await p.Do();
        var tools=model.Seen[1].Messages.Where(m=>m.Role=="tool").Select(m=>m.Content).ToArray();
        Assert.Contains("read.md",tools[0]);
        Assert.Contains("src/app.txt",tools[0]);
        Assert.DoesNotContain("skip.json",tools[0]);
        Assert.Contains("aaa",tools[1]);
        Assert.DoesNotContain("aZ",tools[1]);
    }
}
