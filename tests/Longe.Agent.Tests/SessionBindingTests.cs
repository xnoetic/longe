using System.Text.Json;
using Longe.Agent;
namespace Longe.Agent.Tests;
// D-87, R-22. What the owner bound outlives tutorials, restarts and a folder that is away for a while.
public sealed class SessionBindingTests
{
    private sealed class M(string id,Func<Turn,CancellationToken,Task<Completion>> f) : IModel
    {
        public ModelProfile Profile { get; } = new(id,id,"local",External:false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>f(turn,token);
    }
    private static string Try(Action a){ try { a();return "OK"; } catch (DeskError e) { return e.Code; } }
    private static (TestSession,string) Two()
    {
        var m=new M("m",(_,_)=>Task.FromResult(new Completion("好",[],new(1,1))));
        var t=new TestSession([new PracticeModel(),m]);
        var folder=Path.Combine(t.Root,"work");Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder,"a.md"),"x\n");
        return (t,folder);
    }
    private static void TutorialGrant(TestSession t,string id,string folder)
    {
        var sel=t.Call("select",new{session=id,root=folder,files=new[]{"a.md"}},true);
        var mats=sel.GetProperty("sources").EnumerateArray().Select(r=>new{id=r.GetProperty("source").GetProperty("id").GetString(),parts=new[]{0}}).ToArray();
        t.Call("grant",new{session=id,selection=sel.GetProperty("selection").GetString(),materials=mats,write=false,external=false},true);
    }
    [Theory][InlineData("normal")][InlineData("tutorial")]
    public async Task RevokedFolderStaysRevokedAfterRestart(string who)
    {
        var (t,folder)=Two();await using var _=t;
        var tut=t.Id;var a=Wire.Id();
        t.Call("create",new{session=a});t.Id=a;
        t.Call("project",new{session=a,expected=t.Seq,root=folder},true);
        TutorialGrant(t,tut,folder);
        t.Call("revoke",new{session=who=="normal"?a:tut},true);
        var file=File.ReadAllText(Path.Combine(t.Store,"connection","project-roots-v1.json"));
        await t.Restart(new PracticeModel());
        var open=t.Snapshot().GetProperty("folder").GetBoolean();
        Assert.True(!open && !file.Contains(folder),$"open={open} file={file}");
    }
    [Fact]
    public async Task BindingSurvivesTutorialUseAndAnotherBind()
    {
        var (t,folder)=Two();await using var _=t;
        var tut=t.Id;var a=Wire.Id();
        t.Call("create",new{session=a});t.Id=a;
        t.Call("project",new{session=a,expected=t.Seq,root=folder},true);
        TutorialGrant(t,tut,folder);
        var filesNow=t.Call("files",new{session=a}).GetRawText();
        var b=Wire.Id();var o=Path.Combine(t.Root,"other");Directory.CreateDirectory(o);
        t.Call("create",new{session=b});t.Id=b;t.Call("project",new{session=b,expected=t.Seq,root=o},true);
        t.Id=a;await t.Restart(new PracticeModel());
        var after=t.Snapshot().GetProperty("folder").GetBoolean();
        Assert.True(after && !filesNow.Contains("reason"),$"files={filesNow} afterRestart={after}");
    }
    [Fact]
    public async Task TutorialFolderComesBack()
    {
        var (t,folder)=Two();await using var _=t;
        TutorialGrant(t,t.Id,folder);
        Directory.Move(folder,folder+"-x");
        var away=t.Call("files",new{session=t.Id}).GetRawText();
        Directory.Move(folder+"-x",folder);
        var back=t.Call("files",new{session=t.Id}).GetRawText();
        Assert.True(!back.Contains("reason"),$"{away} -> {back}");
    }
    [Fact]
    public async Task AReviewInProgressDoesNotHoldUpTheNextTurn()
    {
        var gate=new TaskCompletionSource<Completion>();
        var author=new M("author",(_,_)=>Task.FromResult(new Completion("好",[],new(1,1))));
        var rev=new M("rev",(_,_)=>gate.Task);
        var n=0;
        author=new M("author",(turn,_)=>Task.FromResult(n++==0 ? new Completion("",[new ToolCall("c1",ProjectTools.WriteFile,"{\"path\":\"b.md\",\"content\":\"y\"}")],new(1,1)) : new Completion("好",[],new(1,1))));
        var t=new TestSession([new PracticeModel(),author,rev]);await using var _=t;
        var folder=Path.Combine(t.Root,"work");Directory.CreateDirectory(folder);
        t.Id=Wire.Id();t.Call("create",new{session=t.Id});
        t.Call("project",new{session=t.Id,expected=t.Seq,root=folder},true);
        t.Route("author",[]);t.Call("access",new{session=t.Id,expected=t.Seq,mode="full"},true);
        t.Send("写文件");await t.Wait();
        t.Call("coldReviewStart",new{session=t.Id,task=t.Current,model="rev",perspective="find_holes",confirmSameOrigin=true},true);
        await Task.Delay(200);
        var busy=t.Snapshot().GetProperty("busy").GetBoolean();
        var handoff=Try(()=>t.Call("handoff",new{session=t.Id},true));
        var send=Try(()=>t.Send("下一轮"));
        gate.TrySetResult(new Completion("done",[],new(1,1)));
        await Task.Delay(200);
        Assert.True(send=="OK"&&handoff=="OK",$"snapshot.busy={busy} send={send} handoff={handoff}");
    }
}
