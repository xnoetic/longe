using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-11/S-12. Verify the same derived view on both sides of every real cold rebind.
public sealed class ContextTests
{
    private sealed class Counter : IModel
    {
        internal int Window=1_000_000;
        internal readonly List<Turn> Turns=[];
        public ModelProfile Profile=>new("practice","fixture","local",false,Window,512,true,800_000);
        public Task<Completion> BeginAsync(Turn input,Action<string> display,CancellationToken token)
        {
            Turns.Add(input);
            return Task.FromResult(new Completion("答复 "+input.Question[..6],[],new(17,14)));
        }
    }

    [Theory]
    [InlineData(11)]
    [InlineData(37)]
    [InlineData(93)]
    public async Task T11_OneHundredTurnsEveryTwentyReopen(int seed)
    {
        var adapter=new Counter();
        await using var t=new TestSession([adapter]);
        var original=new List<string>();
        var markers=new List<long>();
        for (int i=1;i<=100;i++)
        {
            var text=$"{seed}-{i:000} "+new string((char)('a'+(seed+i)%26),550)+" 🌐";
            original.Add(text);
            t.Send(text);
            Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
            if (i%20!=0)continue;
            var start=t.Seq;
            var result=t.Call("compress",new SessionVersion(t.Id,start));
            Assert.True(result.GetProperty("before").GetInt32()>result.GetProperty("after").GetInt32());
            Assert.Equal(i,adapter.Turns.Count);
            var snapshot=t.Snapshot();
            var active=snapshot.GetProperty("available").EnumerateArray().Select(n=>n.GetInt64()).ToArray();
            markers.Add(t.Seq);
            Assert.Equal(3,active.Length);
            Assert.Equal(t.Seq,active[0]);
            Assert.All(markers.SkipLast(1),m=>Assert.DoesNotContain(m,active));
            Assert.Throws<DeskError>(()=>t.Call("compress",new SessionVersion(t.Id,start)));
            var visible=snapshot.GetProperty("available").GetRawText();
            await t.Restart(adapter);
            Assert.Equal(visible,t.Snapshot().GetProperty("available").GetRawText());
            using var cold=new Journal(t.Store,t.App.Identity,TimeProvider.System);
            var session=cold.Read(t.Id);
            Assert.Equal(original,session.Events.Where(e=>e.Item.Kind=="accepted").Select(e=>e.Item.Text));
            Assert.Equal(i/20,session.Events.Count(e=>e.Item.Kind=="summary"));
            Assert.Equal(i,session.Events.Count(e=>e.Item.Kind=="dispatch"));
        }
        Assert.All(adapter.Turns,turn=>Assert.Equal("system",turn.Messages[0].Role));
        foreach (var jump in new[]{20,40,60,80})
        {
            var lines=adapter.Turns[jump].Messages;
            Assert.Equal(5,lines.Length);
            Assert.True(lines[1].Content.StartsWith("历史摘录",StringComparison.Ordinal) ||
                lines[1].Content.StartsWith("## Active work",StringComparison.Ordinal));
            Assert.Equal(original[jump-1],lines[2].Content);
            Assert.Equal(original[jump],lines[^1].Content);
        }
    }

    [Fact]
    public void T11_RepeatedCompactionKeepsThePlanSourceAndOutstandingQuestion()
    {
        var s=new Conversation(Wire.Id());
        void Add(Note n)=>s.Apply(new Entry(s.Seq+1,DateTimeOffset.UnixEpoch,n),Wire.Id());
        void Ask(int i)=>Add(new("accepted","Question "+i+": "+new string('x',1200),
            Request:Wire.Id(),Sources:[new(Wire.Id(),"not-for-handoff.txt",Wire.Id(),false,false)]));
        Add(new("created"));
        Ask(1);
        Add(new("plan",new string('p',300)+" active decision D-0123456789abcdef"));
        Add(new("approvedPlan","plan approved, no write"));
        Ask(2);
        Add(new("answer",new string('y',340)+" outstanding: check the timezone",Code:"NEEDS_INPUT"));
        Ask(3);
        Add(new("answer","third"));
        for (int i=4;i<=6;i++)
        {
            var rows=ContextView.Authorized(s,0,[]);
            var condensed=ContextView.Compact(s,rows);
            Assert.Contains("active decision D-0123456789abcdef",condensed.Text);
            Assert.Contains("plan approved, no write",condensed.Text);
            Assert.Contains("outstanding: check the timezone",condensed.Text);
            Assert.Contains("材料见 #2",condensed.Text);
            Assert.DoesNotContain("not-for-handoff",condensed.Text);
            Assert.Equal(rows[..^2].Select(row=>row.Seq),condensed.References);
            Assert.True(condensed.After<condensed.Before);
            Add(new("summary",condensed.Text,References:condensed.References));
            var next=ContextView.Authorized(s,0,[]);
            Assert.Equal(new[] {s.Seq,rows[^2].Seq,rows[^1].Seq},next.Select(r=>r.Seq));
            Ask(i);
            Add(new("answer","answer "+i));
        }
        Add(new("revoke"));
        Assert.Empty(ContextView.Authorized(s,0,[]));
    }

    [Fact]
    public async Task T11_WindowThresholdAutoCompactsOrPreservesDraft()
    {
        var adapter=new Counter();
        await using var t=new TestSession([adapter]);
        for (var i=0;i<7;i++)
        {
            t.Send("start-"+i+new string('a',1300));
            await t.Wait();
        }
        adapter.Window=6000;
        t.Send("verify-small");
        await t.Wait();
        Assert.Single(t.Notes("summary"));
        Assert.Single(adapter.Turns[^1].Messages,m=>m.Content.StartsWith("历史摘录",StringComparison.Ordinal) ||
            m.Content.StartsWith("## Active work",StringComparison.Ordinal));
        adapter.Window=0;
        Assert.Equal("CAPACITY",Assert.Throws<DeskError>(()=>t.Send("keep this")).Code);
        Assert.Equal("keep this",t.Snapshot().GetProperty("draft").GetString());
        Assert.Equal(8,adapter.Turns.Count);
    }

    [Fact]
    public async Task T11_T12_ShrinkingAuthorityExcludesDerivedHistoryAndOpenToolsRefuseCompaction()
    {
        var adapter=new Counter();
        await using var t=new TestSession([adapter]);
        for (var i=0;i<4;i++)
        {
            t.Send("SECRET_BUT_SYNTHETIC_"+i+new string('a',500));
            await t.Wait();
        }
        var summary=t.Call("compress",new SessionVersion(t.Id,t.Seq));
        Assert.True(summary.GetProperty("references").GetArrayLength()>0);
        var refId=t.Seq;
        t.Call("revoke",new SessionInput(t.Id),true);
        Assert.Throws<DeskError>(()=>t.Route("practice",[refId]));
        t.Send("verify-private");
        await t.Wait();
        Assert.DoesNotContain("SECRET_BUT_SYNTHETIC",TestWire.Text(adapter.Turns.Last().Messages));
        await t.Restart(adapter);
        t.Send("verify-reopen");
        await t.Wait();
        Assert.DoesNotContain("SECRET_BUT_SYNTHETIC",TestWire.Text(adapter.Turns.Last().Messages));
        var s=new Conversation(Wire.Id());
        s.Apply(new Entry(1,DateTimeOffset.UtcNow,new Note("created")),"1");
        s.Apply(new Entry(2,DateTimeOffset.UtcNow,new Note("tool",Step:"unpaired")),"2");
        HistoryItem[] rows=Enumerable.Range(3,7).Select(n=>new HistoryItem(n,"answer","")).ToArray();
        Assert.Equal("TOOL_OPEN",Assert.Throws<DeskError>(()=>ContextView.Compact(s,rows)).Code);
        s.Apply(new Entry(3,DateTimeOffset.UtcNow,new Note("toolResult",Step:"unpaired")),"3");
        Assert.Equal("NO_SAVING",Assert.Throws<DeskError>(()=>ContextView.Compact(s,rows)).Code);
    }

    [Fact]
    public void T19_ClosedVocabularyAndForeignToolNegativeControls()
    {
        var grant=AccessGrant.Empty("root","practice");
        Assert.Empty(Contracts.Tools(Stage.Answer,grant));
        Assert.Empty(Contracts.Tools(Stage.Propose,grant));
        var stage=new Turn(Wire.Id(),Wire.Id(),Wire.Id(),Stage.Answer,"",[],[],null,[]);
        foreach (var name in new[]{Contracts.Propose,Contracts.Read,"arbitrary_extension"})
        {
            var response=new Completion("",[new("c",name,"{}")],new(1,1));
            Assert.Throws<ModelError>(()=>Contracts.Verify(response,stage));
            Assert.Throws<ModelError>(()=>Contracts.Verify(response,stage with {Tools=[name]}));
        }
        Assert.Throws<ModelError>(()=>Contracts.Parse<Contracts.ProposalArgs>(new ToolCall("c",Contracts.Propose,
            TestWire.Text(new {targetId=Wire.Id(),text="x",path="other.md",approve=true}))));
        Assert.Throws<ModelError>(()=>Contracts.Parse<Contracts.ReadArgs>(new ToolCall("c",Contracts.Read,
            "{\"materialId\":\"a\",\"materialId\":\"b\"}")));
    }

    [Fact]
    public void Issue154_CompactKeeps144RuneClipAndAnnotatesTruncatedUserMessages()
    {
        var s=new Conversation(Wire.Id());
        void Add(Note n)=>s.Apply(new Entry(s.Seq+1,DateTimeOffset.UnixEpoch,n),Wire.Id());
        Add(new("created"));
        var longUser="第一段需求："+new string('甲',300)+"严禁修改公共接口";
        Add(new("accepted",longUser,Request:Wire.Id()));
        Add(new("answer","收到，已记录。"));
        Add(new("accepted","简短追问",Request:Wire.Id()));
        Add(new("answer","简短答复。"));
        Add(new("accepted","最新提问",Request:Wire.Id()));
        Add(new("answer","最新答复。"));

        var rows=ContextView.Authorized(s,0,[]);
        var condensed=ContextView.Compact(s,rows);
        var expectedRunes=longUser.EnumerateRunes().Count();
        Assert.Contains($"…（已截断，原文共 {expectedRunes} 字，见 #2）",condensed.Text);
        Assert.DoesNotContain("严禁修改公共接口",condensed.Text);
        Assert.Contains("#4 简短追问",condensed.Text);
        Assert.DoesNotContain("原文共 4 字",condensed.Text);
    }
}
