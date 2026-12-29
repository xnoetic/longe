using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// M14 (#298) / A10 / R-4, R-12. Forking a crashed, unrecovered session must cut strictly at
// stored terminal turn boundaries (aligned with DSH v0.4.0-alpha.2 session-fork-stored-cut)
// and never fabricate or cross an unended crashed turn or an unclosed tool call pair.
public sealed class CrashForkRegressionTests
{
    private static long AppendCrashedTurn(Journal raw,Conversation session,string prompt,string crashAfter)
    {
        var task=Wire.Id();
        var step=Wire.Id();
        raw.Append(session,new Note("accepted",prompt,task,JobState.Accepted,Wire.Id(),Wire.Id()));
        if (crashAfter=="accepted") return session.Seq;
        raw.Append(session,new Note("running",Task:task,Phase:JobState.Running));
        raw.Append(session,new Note("modelIntent",Task:task,Step:step));
        if (crashAfter=="modelIntent") return session.Seq;
        raw.Append(session,new Note("dispatch",Task:task,Step:step));
        if (crashAfter=="dispatch") return session.Seq;
        if (crashAfter is "tool" or "toolStarted")
        {
            var toolStep=Wire.Id();
            raw.Append(session,new Note("tool",Contracts.Read,task,Step:toolStep));
            if (crashAfter=="toolStarted")
                raw.Append(session,new Note("toolStarted",Task:task,Step:toolStep));
            return session.Seq;
        }
        throw new ArgumentOutOfRangeException(nameof(crashAfter),crashAfter,null);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("modelIntent")]
    [InlineData("dispatch")]
    public async Task A10_ForkWithoutThroughCutsAtStoredCompletedTurnAndOmitsUnrecoveredTurn(string crashAfter)
    {
        await using var t=new TestSession();
        t.Send("第一轮正常问题");
        await t.Wait();
        var turn1End=t.Seq;
        var crashedPrompt="崩溃未恢复的第二轮-"+crashAfter;

        // Simulate crash during turn 2 before any terminal event is persisted.
        await t.Desk.DisposeAsync();
        long crashedSeq;
        using (var raw=new Journal(t.Store,t.App.Identity,TimeProvider.System))
        {
            var live=raw.Read(t.Id);
            crashedSeq=AppendCrashedTurn(raw,live,crashedPrompt,crashAfter);
        }
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),new PracticeModel(true)]);

        // Cold snapshot displays orphan/interrupted in memory, without mutating the stored log.
        var parentSnap=t.Snapshot();
        Assert.Equal(crashedSeq,parentSnap.GetProperty("seq").GetInt64());
        Assert.True(parentSnap.GetProperty("orphan").GetBoolean());
        Assert.Equal("interrupted",parentSnap.GetProperty("phase").GetString());

        // Fork without specifying `through` cuts at turn 1's stored end event, omitting turn 2.
        var child=Wire.Id();
        var forkResult=t.Call("fork",new {session=t.Id,expected=crashedSeq,child});
        Assert.Equal(turn1End,forkResult.GetProperty("seq").GetInt64());

        var childSnap=t.Call("snapshot",new {session=child});
        Assert.Equal(turn1End,childSnap.GetProperty("seq").GetInt64());
        Assert.False(childSnap.GetProperty("orphan").GetBoolean());
        Assert.False(childSnap.GetProperty("busy").GetBoolean());
        var childHistory=childSnap.GetProperty("history");
        Assert.DoesNotContain(crashedPrompt,childHistory.GetRawText());
        Assert.Single(childHistory.EnumerateArray(),
            e=>e.GetProperty("item").GetProperty("kind").GetString()=="accepted");
        Assert.DoesNotContain(childHistory.EnumerateArray(),
            e=>e.GetProperty("item").GetProperty("kind").GetString()=="interrupt");
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("modelIntent")]
    [InlineData("dispatch")]
    public async Task A10_ForkWithoutThroughOnOnlyUnrecoveredTurnRejectsWithNoTurn(string crashAfter)
    {
        await using var t=new TestSession();
        await t.Desk.DisposeAsync();
        long crashedSeq;
        using (var raw=new Journal(t.Store,t.App.Identity,TimeProvider.System))
        {
            var live=raw.Read(t.Id);
            crashedSeq=AppendCrashedTurn(raw,live,"唯一未恢复的崩溃轮-"+crashAfter,crashAfter);
        }
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),new PracticeModel(true)]);

        var child=Wire.Id();
        var err=Assert.Throws<DeskError>(()=>t.Call("fork",new {session=t.Id,expected=crashedSeq,child}));
        Assert.Equal("NO_TURN",err.Code);
        Assert.False(File.Exists(Path.Combine(t.Store,child+".events")));
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("modelIntent")]
    [InlineData("dispatch")]
    [InlineData("tool")]
    [InlineData("toolStarted")]
    public async Task A10_ForkWithExplicitThroughIntoUnendedCrashedTurnRejectsWithStale(string crashAfter)
    {
        await using var t=new TestSession();
        t.Send("第一轮正常问题");
        await t.Wait();

        await t.Desk.DisposeAsync();
        long crashedSeq;
        using (var raw=new Journal(t.Store,t.App.Identity,TimeProvider.System))
        {
            var live=raw.Read(t.Id);
            crashedSeq=AppendCrashedTurn(raw,live,"显式指向崩溃轮-"+crashAfter,crashAfter);
        }
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),new PracticeModel(true)]);

        var child=Wire.Id();
        var err=Assert.Throws<DeskError>(()=>t.Call("fork",
            new {session=t.Id,expected=crashedSeq,child,through=crashedSeq}));
        Assert.Equal("STALE",err.Code);
        Assert.False(File.Exists(Path.Combine(t.Store,child+".events")));
    }

    [Fact]
    public async Task A10_ForkWithExplicitThroughAcrossUnclosedToolPairRejectsWithToolOpen()
    {
        await using var t=new TestSession();
        await t.Desk.DisposeAsync();
        long terminalWithOpenToolSeq;
        using (var raw=new Journal(t.Store,t.App.Identity,TimeProvider.System))
        {
            var live=raw.Read(t.Id);
            var task=Wire.Id();
            var toolStep=Wire.Id();
            raw.Append(live,new Note("accepted","带未闭合工具对的终止轮",task,JobState.Accepted,Wire.Id(),Wire.Id()));
            raw.Append(live,new Note("running",Task:task,Phase:JobState.Running));
            raw.Append(live,new Note("tool",Contracts.Read,task,Step:toolStep));
            raw.Append(live,new Note("interrupt","模拟缺少 toolInterrupted 的终态",task,JobState.Interrupted,Code:"RESTART"));
            terminalWithOpenToolSeq=live.Seq;
        }
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),new PracticeModel(true)]);

        var child=Wire.Id();
        var err=Assert.Throws<DeskError>(()=>t.Call("fork",
            new {session=t.Id,expected=terminalWithOpenToolSeq,child,through=terminalWithOpenToolSeq}));
        Assert.Equal("TOOL_OPEN",err.Code);
        Assert.False(File.Exists(Path.Combine(t.Store,child+".events")));
    }

    [Theory]
    [InlineData(true,"dispatch")]
    [InlineData(false,"dispatch")]
    [InlineData(false,"toolStarted")]
    public async Task A10_ForkAfterRecoverPersistsInterruptIncludesInterruptedTurn(bool hadPriorTurn,string crashAfter)
    {
        await using var t=new TestSession();
        if (hadPriorTurn)
        {
            t.Send("第一轮正常问题");
            await t.Wait();
        }
        var crashedPrompt="恢复后可分叉的中断轮-"+crashAfter;

        await t.Desk.DisposeAsync();
        long crashedSeq;
        using (var raw=new Journal(t.Store,t.App.Identity,TimeProvider.System))
        {
            var live=raw.Read(t.Id);
            crashedSeq=AppendCrashedTurn(raw,live,crashedPrompt,crashAfter);
        }
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),new PracticeModel(true)]);

        // Reconcile runs Journal.Recover, persisting toolInterrupted/modelInterrupted and interrupt terminal event.
        var reconciled=t.Call("reconcile",new {session=t.Id,expected=crashedSeq});
        var recoveredSeq=reconciled.GetProperty("seq").GetInt64();
        Assert.True(recoveredSeq>crashedSeq);

        var child=Wire.Id();
        var forkResult=t.Call("fork",new {session=t.Id,expected=recoveredSeq,child});
        Assert.Equal(recoveredSeq,forkResult.GetProperty("seq").GetInt64());

        var childSnap=t.Call("snapshot",new {session=child});
        var childHistory=childSnap.GetProperty("history");
        var items=childHistory.EnumerateArray().Select(e=>e.GetProperty("item")).ToArray();
        Assert.Contains(crashedPrompt,childHistory.GetRawText());
        Assert.Single(items,e=>e.GetProperty("kind").GetString()=="interrupt"
            && e.GetProperty("code").GetString()=="RESTART");
        Assert.Equal(hadPriorTurn ? 2 : 1,
            items.Count(e=>e.GetProperty("kind").GetString()=="accepted"));
        if (crashAfter=="toolStarted")
            Assert.Single(items,e=>e.GetProperty("kind").GetString()=="toolInterrupted"
                && e.GetProperty("code").GetString()=="TOOL_OUTCOME_UNKNOWN");
        else
            Assert.Single(items,e=>e.GetProperty("kind").GetString()=="modelInterrupted"
                && e.GetProperty("code").GetString()=="MODEL_OUTCOME_UNKNOWN");
    }
}
