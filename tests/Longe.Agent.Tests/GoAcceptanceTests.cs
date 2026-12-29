using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent;
using static Longe.Agent.Tests.LoopbackGo;
using Xunit.Abstractions;

namespace Longe.Agent.Tests;

// W12. No real account. Count the actual HTTP body emitted by both product adapters,
// including escaped tool results, indexes, templates, reasoning and the user's handoff.
public sealed partial class GoContractTests(ITestOutputHelper output)
{
    private sealed record Measurement(int Request,int System,int Schema,int Material,int History,int Summary,
        int Bytes,int Bound,int Reserve);

    private static int Size(JsonElement value)=>Wire.Utf8.GetByteCount(value.GetRawText());

    private static Measurement Measure(JsonElement root,int ordinal)
    {
        var rows=root.GetProperty("messages").EnumerateArray().ToArray();
        var schemas=root.TryGetProperty("tools",out var tools) ? tools.GetArrayLength() : 0;
        int materials=0,history=0,summary=0;
        foreach (var row in rows[1..])
        {
            if (row.GetProperty("role").GetString()=="tool") materials+=Size(row);
            else if (row.GetProperty("content").GetString() is { } c &&
                (c.StartsWith("历史摘录",StringComparison.Ordinal) || c.StartsWith("## Active work",StringComparison.Ordinal)))
                summary+=Size(row);
            else history+=Size(row);
        }
        return new(ordinal,Size(rows[0]),schemas>0 ? Size(tools) : 0,materials,history,summary,
            Size(root),checked(Size(root)+128+rows.Length*24+schemas*32),root.GetProperty("max_tokens").GetInt32());
    }

    private static string Exercise(JsonElement root,string decision)
    {
        var model=root.GetProperty("model").GetString()!;
        if (!root.TryGetProperty("tools",out var tools)) return Say(model);
        var messages=root.GetProperty("messages").EnumerateArray().ToArray();
        var head=messages[0].GetProperty("content").GetString()!;
        if (!messages.Any(m=>m.GetProperty("role").GetString()=="tool"))
        {
            using var list=JsonDocument.Parse(head[head.IndexOf("[{",StringComparison.Ordinal)..]);
            var reads=list.RootElement.EnumerateArray().Select((s,i)=>new {index=i,id="read-"+i,
                type="function",function=new {name=Contracts.Read,
                arguments=TestWire.Text(new {materialId=s.GetProperty("materialId").GetString()})}}).ToArray();
            return Event(model,new {reasoning_content="PRIVATE_FIXTURE", tool_calls=reads},"tool_calls")+Final(model);
        }
        if (!messages.Any(m=>m.GetProperty("role").GetString()=="tool" &&
            m.GetProperty("content").GetString()!.Contains(decision,StringComparison.Ordinal)))
            return Event(model,new {content="需要确认依据。"},"stop")+Final(model);
        if (tools.GetArrayLength()==1)
            return Event(model,new {content="依据 "+decision+"，10:10 可开始，提前一分钟不行。"},"stop")+Final(model);
        const string marker="目标编号为 ";
        var target=head[(head.IndexOf(marker,StringComparison.Ordinal)+marker.Length)..].Split('。')[0];
        var args=TestWire.Text(new {targetId=target,text="依据 "+decision+"\n09:59、10:00、10:09 不可开始。10:10 可以。"});
        var call=new {index=0,id="write",type="function",function=new {name=Contracts.Propose,arguments=args}};
        return Event(model,new {tool_calls=new[]{call}},"tool_calls")+Final(model);
    }

    [Fact]
    public async Task T14_G2_WireBoundsReadRejectPublishThenReopenAndHandoff()
    {
        await using var server=new LoopbackGo();
        await using var t=new TestSession();
        var marker=new FixtureSecret();
        await WireUp(t,server,marker);
        var samples=new ConcurrentQueue<Measurement>();
        var seen=new ConcurrentQueue<bool>();
        var decision=t.Decision;
        server.Reply=root=>
        {
            var metrics=Measure(root,samples.Count+1);
            samples.Enqueue(metrics);
            seen.Enqueue(root.GetRawText().Contains(decision,StringComparison.Ordinal));
            return Exercise(root,decision);
        };
        foreach (var model in new[]{GoClient.First,GoClient.Second})
        {
            Assert.Equal("armed",await Configure(t,model,stage:model==GoClient.First ? "smokeA" : "smokeB",
                save:model==GoClient.First));
            t.Send("说一个词。");
            Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        }

        t.Editor("install");
        t.Editor("enable");
        for (var n=0;n<3;n++)
        {
            Assert.Equal("armed",await Configure(t,GoClient.First,stage:"task",save:false));
            t.Grant(write:n>0,external:true);
            t.Send(write:n>0);
            if (n>0)
            {
                var plan=await t.Wait("plan");
                Assert.Contains(decision,plan.GetProperty("text").GetString());
                foreach (var action in new[]{"check","arm","settle"})
                    Assert.Equal("BUSY",Assert.Throws<DeskError>(()=>t.Call("credential",
                        new {action,session=t.Id,plan="go",model=GoClient.Second,stage="normal",cap=1,
                            balanceOff=true,confirmed=true,number=1},true)).Code);
                t.Decide(plan,true);
                var candidate=await t.Wait("document");
                Assert.False(File.Exists(t.FilePath));
                Assert.Contains(decision,candidate.GetProperty("proposed").GetString());
                t.Decide(candidate,n==2);
            }
            var result=await t.Wait();
            Assert.Equal(n==1 ? "declined" : "completed",result.GetProperty("phase").GetString());
            Assert.Equal(n==2,File.Exists(t.FilePath));
            if (n==2) Assert.Equal(Wire.Hash(File.ReadAllBytes(t.FilePath)),
                result.GetProperty("document").GetProperty("after").GetString());
        }

        await WireUp(t,server,marker);
        var history=t.Call("handoff",new {session=t.Id},true).GetProperty("history").EnumerateArray();
        long planId=history.Last(row=>row.GetProperty("kind").GetString()=="plan").GetProperty("seq").GetInt64();
        Assert.Equal("armed",await Configure(t,GoClient.Second,stage:"task",save:false,handoff:[planId]));
        t.Send("上次的生效决议是什么？");
        Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        Assert.Single(t.Notes("issuing"));
        Assert.Single(t.Notes("receipt"));
        Assert.Empty(t.Notes("retry"));
        var all=server.Received.ToArray();
        Assert.Equal(11,all.Length);
        Assert.Equal(6,server.Probes);
        Assert.Single(all.Select(x=>x.Session).Distinct());
        Assert.All(all,x=>Assert.True(x.UserAgent && x.ExpectedMarker && !x.Excluded));
        Assert.Equal(GoClient.Second,all[^1].Model);
        Assert.False(all[^1].PrivateReturned);
        Assert.False(all[^1].RoleTool);
        Assert.True(seen.Last());
        var meter=t.Call("connection",new {},true).GetProperty("meter");
        Assert.Equal(all.Length,meter.GetProperty("requests").GetInt32());
        Assert.False(meter.GetProperty("blocked").GetBoolean());
        Assert.Equal(80*all.Length,meter.GetProperty("input").GetInt32());
        Assert.Equal(22*all.Length,meter.GetProperty("output").GetInt32());
        var attempts=meter.GetProperty("attempts").EnumerateArray().ToArray();
        Assert.Equal(11,attempts.Length);
        Assert.Equal(6,attempts.Select(x=>x.GetProperty("job").GetInt32()).Distinct().Count());
        Assert.All(attempts,attempt=>
        {
            Assert.Equal(1,attempt.GetProperty("conversation").GetInt32());
            Assert.False(attempt.GetProperty("missing").GetBoolean());
            Assert.Equal(0m,attempt.GetProperty("balanceCost").GetDecimal());
            Assert.True(attempt.GetProperty("elapsedMs").GetInt64()>=0);
            Assert.Equal(10,attempt.GetProperty("actual").GetProperty("reasoning").GetInt32());
        });
        Assert.Contains(attempts,x=>x.TryGetProperty("firstTextMs",out var elapsed) &&
            elapsed.GetInt64()<=x.GetProperty("elapsedMs").GetInt64());
        foreach (var privateValue in new[]{t.Id,t.Root,decision,server.Expected,all[0].Session!})
            Assert.DoesNotContain(privateValue,meter.GetRawText());
        var counts=samples.ToArray();
        Assert.Equal(all.Select(x=>x.Length),counts.Select(x=>x.Bytes));
        Assert.All(counts,x=>
        {
            Assert.InRange(x.Bound,1,x.Request<=2 ? 2048 : 4096);
            Assert.Equal(x.Request<=2 ? 512 : 1024,x.Reserve);
            Assert.InRange(x.System+x.Schema+x.Material+x.History+x.Summary,1,x.Bytes);
        });
        Assert.Equal(5,counts.Count(x=>x.Material!=0));
        Assert.Equal(0,counts[^1].Material);
        Assert.Equal(0,counts[^1].Schema);
        Assert.True(counts.Sum(x=>x.Bound+x.Reserve)<=87040);
        output.WriteLine("G2-METRICS "+TestWire.Text(counts));
    }

    [Fact]
    public async Task T12_T14_ConsentIsBoundToConversationAndOneTaskBeforeAcceptance()
    {
        await using var server=new LoopbackGo();
        await using var t=new TestSession();
        await WireUp(t,server,new());
        Assert.Equal("armed",await Configure(t,GoClient.First));
        var original=t.Id;
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Save("保留草稿");
        Assert.Equal("CHECK_ACCOUNT",Assert.Throws<DeskError>(()=>t.Route(GoClient.First,[],true)).Code);
        Assert.Equal("保留草稿",t.Snapshot().GetProperty("draft").GetString());
        Assert.Empty(t.Notes("route"));
        t.Id=original;
        t.Send();
        await t.Wait();
        var input=t.Request("新任务需要单独授权");
        Assert.Equal("CHECK_ACCOUNT",Assert.Throws<DeskError>(()=>t.Call("submit",input)).Code);
        Assert.Equal(input.Text,t.Snapshot().GetProperty("draft").GetString());
        Assert.Single(t.Notes("accepted"));
        Assert.Single(server.Received);
    }

    [Theory]
    [InlineData("normal",2)]
    [InlineData("smokeA",1)]
    public async Task T14_OnlyNormalRetriesAnAccountedEmptyAnswer(string stage,int expected)
    {
        await using var server=new LoopbackGo();
        await using var t=new TestSession();
        await WireUp(t,server,new());
        Assert.Equal("armed",await Configure(t,GoClient.First,stage:stage));
        server.Reply=_=>server.Received.Count==1 ?
            Event(GoClient.First,new {},"stop")+Final(GoClient.First) : Say(GoClient.First);
        t.Send("说一个短词。");
        await t.Wait();
        Assert.Equal(expected,server.Received.Count);
        Assert.Equal(expected-1,t.Notes("retry").Count());
        Assert.Equal(expected-1,t.Notes("answer").Count());
        Assert.Equal("EMPTY_RESPONSE",Assert.Single(t.Notes("attemptFailed")).GetProperty("code").GetString());
        Assert.False(t.Call("connection",new {},true).GetProperty("meter").GetProperty("blocked").GetBoolean());
    }

    [Fact]
    public async Task T08_NullUsageInDeltasNeverReplacesActualFinalAccounting()
    {
        var part=Event(GoClient.First,new {content="可读"},"stop").Replace("\"choices\":","\"usage\":null,\"choices\":");
        var reply=await Stream(part+Final(GoClient.First));
        Assert.Equal(80,reply.Usage.Input);
        var err=await Assert.ThrowsAsync<ModelError>(()=>Stream(part+"data: [DONE]\n"));
        Assert.Equal("UNKNOWN_USAGE",err.Code);
    }
}
