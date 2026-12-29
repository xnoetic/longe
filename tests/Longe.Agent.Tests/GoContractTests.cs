using System.Text.Json;
using Longe.Agent;
using static Longe.Agent.Tests.LoopbackGo;

namespace Longe.Agent.Tests;

public sealed partial class GoContractTests
{
    private sealed class ByteStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> target,CancellationToken ct=default)=>
            base.ReadAsync(target[..1],ct);
    }
    private static async Task<Completion> Stream(string frames,Action<string>? show=null)
    {
        await using var body=new ByteStream(Wire.Utf8.GetBytes(frames));
        return await GoStream.ReadAsync(body,GoClient.First,show ?? (_=>{}),default);
    }
    private static async Task<string> Configure(TestSession t,string model,string marker="local-only-test",
        string stage="normal",bool save=true,long[]? handoff=null)
    {
        if (save) t.Call("credential",new {action="save",secret=marker},true);
        t.Call("credential",new {action="check",session=t.Id,plan="go",balanceOff=true},true);
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonElement status;
        do
        {
            await Task.Delay(8,limit.Token);
            status=t.Call("connection",new {},true);
        } while (status.GetProperty("status").GetString()=="checking");
        if (status.TryGetProperty("issue",out var issue)) return issue.GetString()!;
        t.Call("credential",new {action="arm",model,session=t.Id,plan="go",stage,cap=1,confirmed=true,balanceOff=true,
            rechecked=stage is "smokeB" or "task" or "regression"},true);
        t.Route(model,handoff ?? [],true);
        return "armed";
    }

    private static async Task WireUp(TestSession t,LoopbackGo service,FixtureSecret marker)
    {
        await t.Desk.DisposeAsync();
        var client=new GoClient(t.App,marker,service.Endpoint);
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),..client.Models()],connections:client);
    }

    [Theory]
    [InlineData(GoClient.First)]
    [InlineData(GoClient.Second)]
    public async Task T14_G0_ActualLastHopSameConversationAcrossToolsReopenAndAnotherSession(string model)
    {
        await using var server=new LoopbackGo();
        await using var t=new TestSession();
        var secret=new FixtureSecret();
        await WireUp(t,server,secret);
        var state=t.Call("connection",new {},true);
        Assert.Equal(0,secret.Reads);
        Assert.Equal("unconfigured",state.GetProperty("status").GetString());
        Assert.Throws<DeskError>(()=>t.Call("credential",new {action="check",plan="go",balanceOff=false},true));
        Assert.Throws<DeskError>(()=>t.Call("credential",new {action="save",secret="bad value"},true));
        var original=t.Id;
        for (int n=0;n<4;n++)
        {
            if (n==2)
            {
                var reads=secret.Reads;
                await WireUp(t,server,secret);
                Assert.False(t.Snapshot().GetProperty("busy").GetBoolean());
                Assert.Equal(reads,secret.Reads);
                server.Expected="replaced-local-marker";
            }
            if (n==3)
            {
                t.Id=Wire.Id();
                t.Call("create",new {session=t.Id});
            }
            Assert.Equal("armed",await Configure(t,model,server.Expected,save:n is 0 or 2));
            if (n==1) t.Grant(write:false,external:true);
            t.Send("核对材料。");
            var result=await t.Wait();
            Assert.Equal("completed",result.GetProperty("phase").GetString());
        }
        Assert.NotEqual(original,t.Id);
        var requests=server.Received.ToArray();
        Assert.Equal(5,requests.Length);
        Assert.All(requests,r=>
        {
            Assert.True(r.UserAgent && r.ExpectedMarker);
            Assert.Equal(model,r.Model);
            Assert.False(r.Excluded);
            Assert.Equal(2048,r.Limit);
            Assert.Equal(64,r.Session!.Length);
        });
        Assert.Single(requests.Take(4).Select(r=>r.Session).Distinct());
        Assert.NotEqual(requests[0].Session,requests[^1].Session);
        Assert.True(requests[2].RoleTool && requests[2].PrivateReturned);
        Assert.DoesNotContain(requests.Skip(3),r=>r.PrivateReturned);
        Assert.Equal(8,server.Metadata.Count);
        for (int i=0;i<4;i++)
        {
            var session=(i==3 ? requests[^1] : requests[0]).Session;
            var probes=server.Metadata.Skip(2*i).Take(2).ToArray();
            Assert.Equal(new[]{"/v1/models","/v1/usage"},probes.Select(r=>r.Path));
            Assert.All(probes,p=>Assert.Equal(session,p.Session));
        }
        Assert.Equal(13,secret.Reads); // four two-step checks + five inference attempts
        var export=AgentDesk.Export(t.Store,t.App.Identity)!;
        Assert.DoesNotContain("PRIVATE_FIXTURE",export);
        Assert.DoesNotContain(server.Expected,export);
        Assert.DoesNotContain(server.Expected,t.Call("connection",new {},true).GetRawText());
        foreach (var path in new[]{"openai/v1/chat/completions","v1/models","v1/usage"})
        foreach (var omit in new[]{"user-agent","session"})
        {
            using var plain=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false});
            using var bad=new HttpRequestMessage(path.StartsWith("openai",StringComparison.Ordinal) ? HttpMethod.Post : HttpMethod.Get,new Uri(server.Endpoint,path));
            if (omit!="user-agent") bad.Headers.UserAgent.ParseAdd("Longe/0.1");
            if (omit!="session") bad.Headers.Add("x-opencode-session","fixture");
            if (bad.Method==HttpMethod.Post) bad.Content=new StringContent(TestWire.Text(new{model}));
            using var response=await plain.SendAsync(bad);
            Assert.Equal(400,(int)response.StatusCode);
        }
        Assert.Equal(6,server.Rejections);
        t.Call("credential",new {action="clear"},true);
        Assert.Throws<DeskError>(()=>secret.Resolve());
    }

    [Theory]
    [InlineData("rolling")]
    [InlineData("weekly")]
    [InlineData("monthly")]
    public async Task T14_BlockedWindowNoInference(string name)
    {
        await using var server=new LoopbackGo {Limited=name};
        await using var t=new TestSession();
        await WireUp(t,server,new());
        Assert.Equal("USAGE_LIMIT",await Configure(t,GoClient.First));
        Assert.Throws<DeskError>(()=>t.Route(GoClient.First,[],true));
        Assert.Empty(server.Received);
    }

    [Theory]
    [InlineData(302,"REDIRECT")]
    [InlineData(401,"AUTH")]
    [InlineData(403,"FORBIDDEN")]
    [InlineData(429,"RATE_LIMIT")]
    [InlineData(500,"SERVER")]
    [InlineData(200,"TRUNCATED")]
    public async Task T14_G1_MissingSettlementHoldsAcrossRestart(int status,string code)
    {
        await using var server=new LoopbackGo {InferenceStatus=status,Broken=true};
        await using var t=new TestSession();
        var secret=new FixtureSecret();
        await WireUp(t,server,secret);
        Assert.Equal("armed",await Configure(t,GoClient.First,stage:"smokeA"));
        t.Send("回复一个短词。");
        await t.Wait();
        Assert.Equal(code,Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        Assert.Empty(t.Notes("answer"));
        Assert.Empty(t.Notes("retry"));
        var row=Assert.Single(server.Received);
        Assert.True(row.Length<2048);
        Assert.Equal(512,row.Limit);
        await WireUp(t,server,secret);
        var statusNow=t.Call("connection",new {},true);
        Assert.True(statusNow.GetProperty("meter").GetProperty("blocked").GetBoolean());
        var rejected=await Assert.ThrowsAsync<DeskError>(()=>Configure(t,GoClient.First,stage:"smokeA",save:false));
        Assert.Equal("UNSETTLED",rejected.Code);
        Assert.Single(server.Received);
        // R-9, D-26. Only the owner's explicit confirmation closes the row, at the reserved amount.
        Assert.Throws<DeskError>(()=>t.Call("credential",new {action="settle",number=1,confirmed=true}));
        Assert.Equal("BAD_INPUT",Assert.Throws<DeskError>(()=>t.Call("credential",new {action="settle",number=1},true)).Code);
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("credential",
            new {action="settle",number=2,confirmed=true},true)).Code);
        Assert.True(t.Call("connection",new {},true).GetProperty("meter").GetProperty("blocked").GetBoolean());
        var closed=t.Call("credential",new {action="settle",number=1,confirmed=true},true);
        Assert.Equal("unverified",closed.GetProperty("status").GetString());
        var meter=closed.GetProperty("meter");
        Assert.False(meter.GetProperty("blocked").GetBoolean());
        var attempt=Assert.Single(meter.GetProperty("attempts").EnumerateArray());
        Assert.Equal("assumed",attempt.GetProperty("state").GetString());
        Assert.True(attempt.GetProperty("missing").GetBoolean());
        Assert.Equal(attempt.GetProperty("reservedPoints").GetDecimal(),meter.GetProperty("points").GetDecimal());
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>t.Call("credential",
            new {action="settle",number=1,confirmed=true},true)).Code);
        // The pause is lifted after a fresh account check. The calibration slot stays used and is not a pass.
        Assert.Equal("CHECK_ACCOUNT",Assert.Throws<DeskError>(()=>t.Call("credential",new {action="arm",model=GoClient.First,
            session=t.Id,plan="go",stage="normal",cap=1,confirmed=true,balanceOff=true},true)).Code);
        Assert.Equal("BUDGET",(await Assert.ThrowsAsync<DeskError>(()=>
            Configure(t,GoClient.First,stage:"smokeA",save:false))).Code);
        Assert.Equal("STAGE",(await Assert.ThrowsAsync<DeskError>(()=>
            Configure(t,GoClient.Second,stage:"smokeB",save:false))).Code);
        Assert.Equal("armed",await Configure(t,GoClient.First,save:false));
        Assert.Single(server.Received);
    }

    [Fact]
    public async Task T08_OneByteChunksUnicodeUsageAndInterleavedCalls()
    {
        const string model=GoClient.First;
        var visible="";
        var result=await Stream(Say(model),s=>visible+=s);
        Assert.Equal("材料🧭已核对",visible);
        Assert.Equal(80,result.Usage.Input);
        Assert.Equal(22,result.Usage.Output);
        Assert.Equal(10,result.Usage.Reasoning);
        var a=Wire.Id();
        var b=Wire.Id();
        object Start(int index)=>new {index,id="c"+index,type="function",
            function=new {name=Contracts.Read,arguments="{\"materialId\":\""}};
        object End(int index,string value)=>new {index,function=new {arguments=value+"\"}"}};
        var raw=Event(model,new {tool_calls=new[]{Start(0),Start(1)}})+
            Event(model,new {tool_calls=new[]{End(1,b),End(0,a)}},"tool_calls")+Final(model);
        var pair=await Stream(raw);
        Assert.Equal(2,pair.Calls.Length);
        Assert.Equal(a,Contracts.Parse<Contracts.ReadArgs>(pair.Calls[0]).MaterialId);
        Assert.Equal(b,Contracts.Parse<Contracts.ReadArgs>(pair.Calls[1]).MaterialId);
        var invalid=await Stream(Event(model,new {tool_calls=new[]{Start(0)}},"tool_calls")+Final(model));
        Assert.Throws<ModelError>(()=>Contracts.Parse<Contracts.ReadArgs>(invalid.Calls[0]));
        // Later fragments may repeat the header or send it blank. A different header is a second call.
        object Again(int index,string? callId,string? type,string? name,string value)=>new {index,id=callId,type,
            function=new {name,arguments=value+"\"}"}};
        foreach (var (callId,type,name) in new (string?,string?,string?)[]
                 {("c0","function",Contracts.Read),("",null,""),(null,"",null),("c0",null,null)})
        {
            var repeated=await Stream(Event(model,new {tool_calls=new[]{Start(0)}})+
                Event(model,new {tool_calls=new[]{Again(0,callId,type,name,a)}},"tool_calls")+Final(model));
            Assert.Equal("c0",Assert.Single(repeated.Calls).Id);
            Assert.Equal(a,Contracts.Parse<Contracts.ReadArgs>(repeated.Calls[0]).MaterialId);
        }
        foreach (var (callId,type,name,code) in new (string?,string?,string?,string)[]
                 {("c9",null,null,"DUPLICATE_CALL"),(null,null,Contracts.Propose,"DUPLICATE_CALL"),(null,"custom",null,"BAD_STREAM")})
        {
            var changed=Event(model,new {tool_calls=new[]{Start(0)}})+
                Event(model,new {tool_calls=new[]{Again(0,callId,type,name,a)}},"tool_calls")+Final(model);
            Assert.Equal(code,(await Assert.ThrowsAsync<ModelError>(()=>Stream(changed))).Code);
        }
        var nameless=Event(model,new {tool_calls=new[]{Again(0,"",null,"",a)}},"tool_calls")+Final(model);
        await Assert.ThrowsAsync<ModelError>(()=>Stream(nameless));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("gap")]
    [InlineData("duplicate")]
    [InlineData("json")]
    [InlineData("usage")]
    [InlineData("billing")]
    [InlineData("empty")]
    [InlineData("stop")]
    [InlineData("truncated")]
    [InlineData("refusal")]
    [InlineData("no-finish")]
    public async Task T08_IncompleteCannotProduceATool(string fault)
    {
        const string m=GoClient.First;
        var first=Event(m,new {content="片段"});
        var last=Event(m,new {},"stop");
        var frames=fault switch
        {
            "id"=>"id: 7\n"+first+"id: 7\n"+last+Final(m),
            "gap"=>"id: 1\n"+first+"id: 3\n"+last+Final(m),
            "duplicate"=>first+last+last+Final(m),
            "json"=>"data: {\"choices\":\n\n",
            "usage"=>first+last+"data: [DONE]\n",
            "billing"=>first+last+Final(m,"balance"),
            "empty"=>last+Final(m),
            "stop"=>first+last,
            "truncated"=>Event(m,new {content="partial"},"length")+Final(m),
            "refusal"=>Event(m,new {refusal="no"},"stop")+Final(m),
            _=>first+Final(m)
        };
        await Assert.ThrowsAsync<ModelError>(()=>Stream(frames));
    }

    [Fact]
    public void T14_RetryDelaysAndBatchOverride()
    {
        foreach (var code in new[]{"EMPTY_RESPONSE","INVALID_TOOL_ARGUMENTS","RATE_LIMIT","SERVER","TIMEOUT","TRANSPORT"})
        {
            var known=new ModelError(code,true);
            Assert.Equal([500d,1000,2000,4000,8000],Enumerable.Range(1,5)
                .Select(n=>Contracts.Backoff(known,n,true,.5)!.Value.TotalMilliseconds));
            Assert.Equal(450,Contracts.Backoff(known,1,true,0)!.Value.TotalMilliseconds);
            Assert.Equal(550,Contracts.Backoff(known,1,true,1)!.Value.TotalMilliseconds);
            Assert.Null(Contracts.Backoff(known,6,true,.5));
            Assert.Null(Contracts.Backoff(known,1,false,.5));
            Assert.Null(Contracts.Backoff(new ModelError(code),1,true,.5));
        }
        Assert.Null(Contracts.Backoff(new ModelError("SERVER",true,TimeSpan.FromSeconds(11)),1,true,0));
        Assert.Equal(TimeSpan.FromSeconds(9),Contracts.Backoff(new ModelError("SERVER",true,TimeSpan.FromSeconds(9)),1,true,0));
    }
}
