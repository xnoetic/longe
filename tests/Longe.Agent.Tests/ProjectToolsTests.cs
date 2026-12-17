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
        public ModelProfile Profile { get; init; }=new("helper","项目模型","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            Seen.Add(turn);
            return Task.FromResult(steps[Math.Min(at++,steps.Length-1)](turn));
        }
        internal string Last(int turn)=>Seen[turn].Messages[^1].Content;
    }
    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(1,1));
    private static Func<Turn,Completion> Use(params (string Name,object Args)[] calls)=>turn=>new("",
        calls.Select((c,i)=>new ToolCall($"c{turn.Messages.Length}-{i}",c.Name,JsonSerializer.Serialize(c.Args,Wire.Json))).ToArray(),new(1,1));
    private static (string,object) Read(string path)=>(ProjectTools.ReadFile,new {path});
    private static (string,object) Edit(string path,string old,string @new)=>(ProjectTools.Edit,new {path,old,@new});
    private static (string,object) Run(string command,int timeoutSeconds=20)=>(ProjectTools.Run,new {command,timeoutSeconds});

    private sealed class Project : IAsyncDisposable
    {
        internal readonly TestSession T;
        internal readonly string Folder;
        internal Project(Scripted model,bool bind=true)
        {
            T=new([new PracticeModel(),model]);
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
        await p.Do();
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
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        var decision=first.GetProperty("decision").GetString();
        // Neither the signed page nor the question path can approve it.
        Assert.Equal("DENIED",Code(()=>p.T.Call("decide",new {session=p.T.Id,task=p.T.Current,decision,approve=true})));
        Assert.Equal("STALE",Code(()=>p.T.Call("answer",new {session=p.T.Id,task=p.T.Current,decision})));
        p.T.Decide(first,true);
        Assert.Equal("STALE",Code(()=>p.T.Decide(first,true)));
        var second=await p.T.Wait("action");
        Assert.Equal("touch ran",second.GetProperty("command").GetString());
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
        // The command is not offered, so the reply is refused as a whole.
        Assert.Equal("failed",(await p.Do()).GetProperty("phase").GetString());
        Assert.Equal(ProjectTools.Readers,model.Seen[0].Tools.Where(ProjectTools.Known));
        var results=model.Seen[1].Messages.Where(m=>m.Role=="tool").Select(m=>m.Content).ToArray();
        Assert.All(results[..3],r=>Assert.Contains("项目目录之外",r));
        Assert.DoesNotContain("OUTSIDE",string.Concat(results));
        Assert.Contains("2\t二",results[3]);
        Assert.False(File.Exists(p.At("ran")));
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
        Assert.Equal(mode=="plan" ? ProjectTools.Readers : [..ProjectTools.Readers,..ProjectTools.Writers],
            chosen.Tools.Where(ProjectTools.Known));
        Assert.Equal(plain.Tools,chosen.Tools);
        // Apart from the method itself, both messages carry the same instruction word for word.
        const string end="</skill>";
        var text=chosen.Messages[0].Content;
        var from=text.IndexOf("\n用户本次选择了语义技能",StringComparison.Ordinal);
        Assert.Equal(plain.Messages[0].Content,text.Remove(from,text.IndexOf(end,StringComparison.Ordinal)+end.Length-from));
    }

    [Fact]
    public async Task S21_ASkillInTheDefaultModeWaitsForEachChange()
    {
        // D-49. Choosing a skill is not an approval.
        var model=new Scripted(Use(Read("src/app.txt")),Use(Edit("src/app.txt","二","贰")),Use(Run("touch ran")),Say("写好了"));
        await using var p=new Project(model);
        SendWithSkill(p,"把第二行定下来");
        var change=await p.T.Wait("action");
        Assert.Equal("一\n二\n三\n",File.ReadAllText(p.At("src/app.txt")));
        p.T.Decide(change,true);
        p.T.Decide(await p.T.Wait("action"),false);
        Assert.Equal("completed",(await p.T.Wait()).GetProperty("phase").GetString());
        Assert.Equal("一\n贰\n三\n",File.ReadAllText(p.At("src/app.txt")));
        Assert.False(File.Exists(p.At("ran")));
    }

    [Fact]
    public async Task S42_TheModeIsFixedDuringATaskAndABranchKeepsIt()
    {
        var model=new Scripted(Use((Dialogue.Ask,new {questions=new[]{new {question="哪一处？"}}})),Say("好"));
        await using var p=new Project(model);
        p.Mode("plan");
        p.T.Send("看看");
        while (!p.T.Snapshot().TryGetProperty("ask",out _)) await Task.Delay(5);
        Assert.Equal("BUSY",Code(()=>p.Mode("full")));
        p.T.Call("answer",new {session=p.T.Id,task=p.T.Current,decision=p.T.Snapshot().GetProperty("ask").GetProperty("decision").GetString()});
        var end=await p.T.Wait();
        var child=Wire.Id();
        p.T.Call("fork",new {session=p.T.Id,expected=end.GetProperty("seq").GetInt64(),child});
        p.T.Id=child;
        Assert.Equal("plan",p.T.Snapshot().GetProperty("access").GetString());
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
        Assert.False(state.GetProperty("folder").GetBoolean());
        await p.Do("没有目录");
        Assert.DoesNotContain(model.Seen[^1].Tools,ProjectTools.Known);
        Assert.Equal("WORKSPACE",Code(()=>p.Bind(p.T.Root)));
        p.Bind();
        Assert.True(p.T.Snapshot().GetProperty("folder").GetBoolean());
        await p.Do("有目录");
        Assert.Contains(ProjectTools.Run,model.Seen[^1].Tools);
        Assert.Contains("默认权限",model.Seen[^1].Messages[0].Content);
        // A replaced folder is another folder.
        Directory.Move(p.Folder,p.Folder+"-old");
        Directory.CreateDirectory(p.Folder);
        Assert.Equal("FOLDER",Code(()=>p.T.Send("换过的目录")));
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
    }
}
