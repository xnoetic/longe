using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// Host R-26, R-27, A-60 to A-62. The gate stands in for the Host. A full disk is an injected error at the
// exact write, never a filled one. Models are local scripts, so nothing is sent or paid for.
public sealed class StorageGateTests
{
    private sealed class DiskFull() : IOException("No space left on device",28);

    private sealed class Gate : IStorageGate
    {
        internal volatile bool Paused,Severe;
        internal readonly List<string> Reports=[];
        public bool AllowsRequest=>!Paused;
        public bool AllowsChange=>!Paused;
        public bool AllowsAutomatic=>!Paused && !Severe;
        public bool Report(Exception error,string domain)
        {
            for (var e=error;e!=null;e=e.InnerException)
                if (e is DiskFull) { lock (Reports) Reports.Add(domain); Paused=true; return true; }
            return false;
        }
    }

    private sealed class Model(params Func<Turn,Completion>[] steps) : IModel
    {
        internal int Calls;
        public ModelProfile Profile { get; init; }=new("practice","本机脚本","local",false,262144,2048,Dialogue:true);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)=>
            Task.FromResult(steps[Math.Min(Calls++,steps.Length-1)](turn));
    }
    private static Func<Turn,Completion> Say(string text)=>_=>new(text,[],new(1,1));
    private static string Code(Action act)=>Assert.Throws<DeskError>(act).Code;

    // D-127 / A-191, A-192. One receipt covers the first input, without changing the normal draft gate.
    [Fact]
    public async Task A192_CloseBlankComposerPersistsOnlyItsOwnInitialDraft()
    {
        var gate=new Gate();
        await using var t=new TestSession(storage:gate);
        var session=Wire.Id();
        var receipt=t.Call("create",new {session,initialDraft="关闭前的最后一句"});
        var saved=t.Call("snapshot",new {session});
        Assert.Equal("关闭前的最后一句",saved.GetProperty("draft").GetString());
        Assert.Equal(saved.GetProperty("draftVersion").GetInt64(),receipt.GetProperty("draftVersion").GetInt64());
        Assert.Equal("DRAFT_CHANGED",Code(()=>t.Call("create",new {session,initialDraft="覆盖已有会话"})));
        Assert.Equal("关闭前的最后一句",t.Call("snapshot",new {session}).GetProperty("draft").GetString());
        var fresh=Wire.Id();
        Assert.Equal("BAD_INPUT",Code(()=>t.Call("create",new {session=fresh,incognito=true,initialDraft="无痕"})));
        Assert.Equal("BAD_INPUT",Code(()=>t.Call("create",new {session=fresh,initialDraft=new string('字',32001)})));
        gate.Paused=true;
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Call("create",new {session=fresh,initialDraft="暂停"})));
        gate.Paused=false;
        t.Call("create",new {session=fresh,initialDraft="现在可以保存"});
        Assert.Equal("现在可以保存",t.Call("snapshot",new {session=fresh}).GetProperty("draft").GetString());
    }

    [Fact]
    public async Task A60_PausedRefusesNewWorkAndKeepsReadingReplayingAndStopping()
    {
        var gate=new Gate();
        var model=new Model(Say("完成"));
        await using var t=new TestSession([model],storage:gate);
        var sent=t.Send("第一条");
        await t.Wait();
        var next=t.Request("第二条");
        var seq=t.Seq;
        gate.Paused=true;
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Call("submit",next)));
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Call("submit",next with {Request=Wire.Id()})));
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Save("改过的草稿")));
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Call("create",new {session=Wire.Id()})));
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Call("organize",new {session=t.Id,expected=seq,action="pin"})));
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Route("practice",[])));
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Editor("install")));
        // R-27. The same request still has its original receipt. Nothing of this writes or sends.
        Assert.Equal("accepted",t.Call("submit",sent).GetProperty("state").GetString());
        Assert.Equal("accepted",t.Call("lookup",new {session=t.Id,request=sent.Request}).GetProperty("state").GetString());
        Assert.Equal("missing",t.Call("lookup",new {session=t.Id,request=next.Request}).GetProperty("state").GetString());
        Assert.Equal("第二条",t.Snapshot().GetProperty("draft").GetString());
        t.Call("list",new {});
        t.Call("editor",new {action="inspect"},true);
        Assert.Contains("第一条",AgentDesk.Export(t.Store,t.App.Identity));
        Assert.Equal((seq,1),(t.Seq,model.Calls));
        // A62. Recovery sends nothing by itself. The same request then goes through once.
        gate.Paused=false;
        await Task.Delay(50);
        Assert.Equal((seq,1),(t.Seq,model.Calls));
        t.Call("submit",next);
        await t.Wait();
        Assert.Equal(2,model.Calls);
    }

    [Theory]
    [InlineData("writing:accepted")]
    [InlineData("writing:draft")]
    public async Task A61_AFullDiskDuringAnAppendIsRefusedAndTheConversationStaysWritable(string cut)
    {
        var gate=new Gate();
        var model=new Model(Say("完成"));
        string? at=null;
        await using var t=new TestSession([model],logFault:p=>{if (p==at) throw new DiskFull();},storage:gate);
        var request=t.Request("内容");
        var (seq,size)=(t.Seq,new FileInfo(Path.Combine(t.Store,t.Id+".events")).Length);
        at=cut;
        Assert.Equal("STORAGE_PAUSED",Code(()=>{ if (cut=="writing:draft") t.Save("新的"); else t.Call("submit",request); }));
        Assert.Equal(["sessions"],gate.Reports.Distinct());
        Assert.Equal((seq,0),(t.Seq,model.Calls));
        Assert.Equal(size,new FileInfo(Path.Combine(t.Store,t.Id+".events")).Length);
        Assert.False(t.Snapshot().GetProperty("readOnly").GetBoolean());
        at=null;
        gate.Paused=false;
        t.Call("submit",request);
        Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        Assert.Equal(1,model.Calls);
    }

    [Fact]
    public async Task A61_ARecordThatLandedBeforeTheDiskFilledIsUnconfirmedAndNotSentTwice()
    {
        var gate=new Gate();
        var model=new Model(Say("完成"));
        var cut=false;
        await using var t=new TestSession([model],logFault:p=>{if (cut && p=="committed:accepted") throw new DiskFull();},storage:gate);
        var request=t.Request("内容");
        cut=true;
        // Durable, so a plain refusal would be false. The page looks it up by its own number.
        Assert.Equal("STORAGE",Code(()=>t.Call("submit",request)));
        Assert.True(gate.Paused);
        Assert.Equal("accepted",t.Call("lookup",new {session=t.Id,request=request.Request}).GetProperty("state").GetString());
        Assert.Equal("accepted",t.Call("submit",request).GetProperty("state").GetString());
        Assert.True(t.Snapshot().GetProperty("orphan").GetBoolean());
        cut=false;
        gate.Paused=false;
        t.Call("reconcile",new {session=t.Id,expected=t.Seq});
        Assert.Equal("interrupted",t.Snapshot().GetProperty("phase").GetString());
        Assert.Equal(0,model.Calls);
    }

    [Fact]
    public async Task A61_AConversationWhoseFirstRecordNeverLandedDoesNotExist()
    {
        var gate=new Gate();
        var cut=false;
        await using var t=new TestSession(logFault:p=>{if (cut && p.StartsWith("writing:",StringComparison.Ordinal)) throw new DiskFull();},storage:gate);
        cut=true;
        var fresh=Wire.Id();
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Call("create",new {session=fresh})));
        Assert.False(File.Exists(Path.Combine(t.Store,fresh+".events")));
        cut=gate.Paused=false;
        t.Call("create",new {session=fresh});
    }

    [Fact]
    public async Task A61_ATaskThatRunsWhenTheDiskFillsSettlesItsReplyAndStartsNoOtherRequest()
    {
        var gate=new Gate();
        var model=new Model(turn=>
        {
            gate.Paused=true; // Full while the reply is on its way.
            return new("",[new("c1",Dialogue.Todo,"{\"items\":[{\"text\":\"一\",\"status\":\"pending\"}]}")],new(1,1));
        },Say("不该出现"));
        await using var t=new TestSession([model],storage:gate);
        t.Send("做两步");
        var end=await t.Wait();
        Assert.Equal(("interrupted",1),(end.GetProperty("phase").GetString(),model.Calls));
        Assert.Single(t.Notes("settled")); // The usage of the request that was sent is not lost.
        Assert.Empty(t.Notes("tool"));
        Assert.Equal("STORAGE_PAUSED",Assert.Single(t.Notes("interrupt")).GetProperty("code").GetString());
    }

    [Fact]
    public async Task R27_AFinalReplyThatArrivesWhilePausedIsStillRecorded()
    {
        var gate=new Gate();
        var model=new Model(_=>{ gate.Paused=true; return new("答案",[],new(1,1)); });
        await using var t=new TestSession([model],storage:gate);
        t.Send("问");
        Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        Assert.Equal("答案",Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R27_NoRetryNobodyAskedForWhileSpaceIsSevere(bool severe)
    {
        var gate=new Gate {Severe=severe};
        var first=true;
        var model=new Model(_=>{ if (!first) return new("好",[],new(1,1)); first=false; throw new ModelError("SERVER",true); });
        await using var t=new TestSession([model],storage:gate);
        t.Send("问"); // D-82. The user's own message is still accepted.
        var end=await t.Wait();
        Assert.Equal(severe ? ("failed",1,0) : ("completed",2,1),
            (end.GetProperty("phase").GetString(),model.Calls,t.Notes("retry").Count()));
    }

    [Theory]
    [InlineData("reserved",false)]
    [InlineData("published",true)]
    public async Task A61_PublishingHasAtMostOneEffectAndItsResultStaysTrue(string cut,bool written)
    {
        var gate=new Gate();
        var armed=true;
        await using var t=new TestSession(docFault:p=>{if (armed && p==cut) throw new DiskFull();},storage:gate);
        t.Editor("install");t.Editor("enable");t.Grant();
        t.Send(write:true);
        t.Decide(await t.Wait("plan"),true);
        var preview=await t.Wait("document");
        Assert.Equal(written ? "RESULT_UNKNOWN" : "STORAGE_PAUSED",Code(()=>t.Decide(preview,true)));
        await t.Wait();
        Assert.Equal(written,File.Exists(t.FilePath));
        Assert.Contains("publication",gate.Reports);
        armed=gate.Paused=false;
        var content=written ? File.ReadAllText(t.FilePath) : null;
        if (written)
        {
            t.Call("reconcile",new {session=t.Id,expected=t.Seq});
            Assert.Equal(content,File.ReadAllText(t.FilePath));
        }
        Assert.ThrowsAny<DeskError>(()=>t.Decide(preview,true));
        Assert.True(t.Notes("issuing").Count()<=1);
    }

    [Fact]
    public async Task R27_AnApprovalWaitsWhilePausedAndARefusalDoesNot()
    {
        var gate=new Gate();
        await using var t=new TestSession(storage:gate);
        t.Editor("install");t.Editor("enable");t.Grant();
        t.Send(write:true);
        var plan=await t.Wait("plan");
        gate.Paused=true;
        Assert.Equal("STORAGE_PAUSED",Code(()=>t.Decide(plan,true)));
        Assert.Equal("plan",t.Snapshot().GetProperty("pending").GetString());
        t.Decide(plan,false);
        Assert.Equal("declined",(await t.Wait()).GetProperty("phase").GetString());
        Assert.False(File.Exists(t.FilePath));
    }
}
