using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;
using Xunit.Abstractions;

namespace Longe.Agent.Tests;

// S-11, S-12 / R-9, R-10. Exercise admission, journal, cache boundaries and both wire vocabularies.
public sealed class ContextMeterTests(ITestOutputHelper output)
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now=new(2026,11,30,15,55,00,TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone=>TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
        public override DateTimeOffset GetUtcNow()=>now;
        internal void Advance(TimeSpan span)=>now+=span;
    }

    private sealed class Source : IAsyncDisposable
    {
        private readonly HttpListener listener;
        private readonly Task loop;
        // Close completes a pending accept before IsListening turns false on Linux.
        private volatile bool closing;
        internal readonly Uri Address;
        internal readonly ConcurrentQueue<string> Seen=[];
        internal Func<int,string> Next=i=>Reply(i==1 ? 1500 : 3100);
        internal Source()
        {
            (listener,Address)=LoopbackHttpFixture.Start();
            loop=Serve();
        }
        private async Task Serve()
        {
            try
            {
                while (listener.IsListening)
                {
                    var ctx=await listener.GetContextAsync();
                    using var r=ctx.Response;
                    using var reader=new StreamReader(ctx.Request.InputStream);
                    Seen.Enqueue(await reader.ReadToEndAsync());
                    r.ContentType="text/event-stream";
                    await r.OutputStream.WriteAsync(Wire.Utf8.GetBytes(Next(Seen.Count)));
                }
            }
            catch (Exception ex) when (closing && ex is HttpListenerException or ObjectDisposedException) { }
        }
        public async ValueTask DisposeAsync() { closing=true; listener.Close(); await loop; }
    }

    private static string Event(object item)=>"data: "+TestWire.Text(item)+"\n\n";
    private static string Reply(int? input)=>Event(new {
        choices=new[]{new {index=0,delta=new {content="已按本轮材料核对。"},finish_reason="stop"}},
        usage=input.HasValue ? new {prompt_tokens=input,completion_tokens=12,prompt_tokens_details=new {cached_tokens=350}} : null
    })+"data: [DONE]\n\n";
    private static string Tool(int index)=>Event(new {
        choices=new[]{new {index=0,delta=new {tool_calls=new[]{new {index=0,id="read-"+index,type="function",
            function=new {name="read_file",arguments=TestWire.Text(new {path="other.md"})}}}},finish_reason="tool_calls"}},
        usage=new {prompt_tokens=1100,completion_tokens=25}
    })+"data: [DONE]\n\n";

    private static async Task Configure(TestSession t,Source source,Clock clock,bool project=false)
    {
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],clock,directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        t.Call("provider",new {action="save",route="meter",profile=new {kind="openai-compatible",baseURL=source.Address+"v1",
            defaultContextWindow=32768,models=new object[]{new {id="m"}}}},true);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        if (project) t.Call("project",new {session=t.Id,expected=t.Seq,root=t.Root},true);
        t.Route("meter/m",[],true);
    }

    private static async Task Ask(TestSession t,string text)
    {
        t.Send(text);
        var done=await t.Wait();
        Assert.Equal("completed",done.GetProperty("phase").GetString());
    }

    [Fact]
    public void S11_S12_SourceGeneratedRecordsPreserveExistingBoundaryKeysAndClockFields()
    {
        // Production must recognize the same pre-AOT fingerprints after upgrading the desktop app.
        var source=new ContextRoutePayload("group:g1","route",7);
        var prefix=new ContextPrefixPayload(1,"wire",["a","b"]);
        Assert.Equal(TestWire.Digest(new {Selection="group:g1",RouteFingerprint="route",KeyRevision=7L}),Wire.Digest(source));
        Assert.Equal(TestWire.Digest(new {version=1,wire="wire",images=new[]{"a","b"}}),Wire.Digest(prefix));
        var accepted=new Note("accepted",RuntimeContext:new RuntimeStamp(DateTimeOffset.UnixEpoch,"UTC"));
        var intent=new Note("modelIntent",MeterBoundary:new ContextBoundary(Wire.Digest(source),Wire.Digest(prefix),2,800),
            Options:new RequestInfo(Stage.Answer,"模型","目的地",true,"",[],8192,1024,6144,800,2,
                EffectiveMaxTokens:1024,EffectiveMaxInput:6144,Context:new ContextReading(800,true,new(100,600,10,20,70))));
        var type=AgentJsonContext.GetStrictTypeInfo<Note>();
        var original=JsonSerializer.Deserialize(TestWire.Text(accepted),type)!;
        var recovered=JsonSerializer.Deserialize(TestWire.Text(intent),type)!;
        Assert.Equal(accepted.RuntimeContext,original.RuntimeContext);
        Assert.Equal(intent.MeterBoundary,recovered.MeterBoundary);
        Assert.Equal(intent.Options!.Context,recovered.Options!.Context);
        Assert.Equal(TestWire.Text(intent),Wire.Text(recovered));
        Assert.Null(JsonSerializer.Deserialize("{\"kind\":\"accepted\"}",type)!.RuntimeContext);
    }

    [Fact]
    public async Task S11_GroupRespectsTheCurrentSourcesCalibratedCountWhenOnlyItsWholeEstimateIsTooLarge()
    {
        var clock=new Clock();
        await using var first=new Source {Next=_=>Reply(1200)};
        await using var fallback=new Source();
        await using var t=new TestSession(time:clock);
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],clock,directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        foreach (var (route,source,window) in new[]{("small",first,8192),("large",fallback,65536)})
            t.Call("provider",new {action="save",route,profile=new {kind="openai-compatible",baseURL=source.Address+"v1",
                models=new[]{new {id="m",contextWindow=window,maxTokens=2048}}}},true);
        t.Call("provider",new {action="group",group=new {id="g1",name="日常",strategy="order",
            sources=new[]{new {provider="small",model="m"},new {provider="large",model="m"}}}},true);
        t.Route("group:g1",[],true);
        await Ask(t,new string('甲',1900));
        await Ask(t,new string('乙',1900));
        Assert.Empty(fallback.Seen);
        Assert.Equal(2,first.Seen.Count);
        var last=t.Notes("modelIntent").Last();
        var input=last.GetProperty("options");
        Assert.True(input.GetProperty("context").GetProperty("anchored").GetBoolean());
        var limit=input.GetProperty("effectiveMaxInput").GetInt32();
        Assert.True(input.GetProperty("estimatedInput").GetInt32()<limit);
        Assert.True(last.GetProperty("meterBoundary").GetProperty("localInput").GetInt32()>limit);
    }

    // S-11/S-12/S-13. A group must budget the real Web catalog and carry its admission clock through dispatch.
    [Fact]
    public async Task S13_GroupSelectionAndDispatchUseTheSameWebCatalogAndClock()
    {
        var clock=new Clock();
        await using var first=new Source {Next=_=>Reply(1200)};
        await using var fallback=new Source();
        await using var t=new TestSession(time:clock);
        await t.Desk.DisposeAsync();
        var key=new FixtureSecret();
        var web=new WebService(t.App,_=>key,new WebReader((_,_)=>throw new InvalidOperationException("unexpected DNS")));
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],clock,directory:new ProviderHub(t.App,_=>new FixtureSecret()),webService:web);
        foreach (var pair in new[]{(id:"small",source:first,window:8192),(id:"large",source:fallback,window:65536)})
            t.Call("provider",new {action="save",route=pair.id,profile=new {kind="openai-compatible",baseURL=pair.source.Address+"v1",
                models=new[]{new {id="m",contextWindow=pair.window,maxTokens=2048}}}},true);
        t.Call("provider",new {action="group",group=new {id="g1",name="日常",strategy="order",
            sources=new[]{new {provider="small",model="m"},new {provider="large",model="m"}}}},true);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Route("group:g1",[],true);
        t.Call("webSettingsChange",new {action="save",revision=web.Config.Revision,endpoint="https://search.example.test/query",secret="synthetic-only"},true);
        // Reserve room for the two additional schemas and their guide on the first uncalibrated admission.
        await Ask(t,new string('甲',1200));
        clock.Advance(TimeSpan.FromMinutes(65));
        await Ask(t,new string('乙',2200));
        Assert.Empty(fallback.Seen);
        Assert.Equal(2,first.Seen.Count);
        var last=t.Notes("modelIntent").Last().Deserialize<Note>(Wire.Json)!;
        var measured=last.Options!;
        Assert.True(measured.Context!.Value.Anchored);
        Assert.True(measured.EstimatedInput<measured.EffectiveMaxInput);
        Assert.True(last.MeterBoundary!.LocalInput>measured.EffectiveMaxInput);
        var stamp=t.Notes("accepted").Last().Deserialize<Note>(Wire.Json)!.RuntimeContext!;
        var sent=JsonDocument.Parse(first.Seen.Last()).RootElement;
        var names=sent.GetProperty("tools").EnumerateArray().Select(tool=>tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
        Assert.Equal(measured.Tools,names);
        Assert.Contains(WebTools.Search,names);
        Assert.Contains(WebTools.Fetch,names);
        Assert.Contains(WebTools.Guide,measured.Instruction);
        var contents=sent.GetProperty("messages").EnumerateArray().Select(m=>m.GetProperty("content"));
        Assert.Contains(contents,content=>content.ValueKind==JsonValueKind.String ? content.GetString()!.Contains(stamp.Describe(false)) :
            content.EnumerateArray().Any(part=>part.TryGetProperty("text",out var text) && text.GetString()!.Contains(stamp.Describe(false))));
        Assert.Null(stamp.Platform);
    }

    [Fact]
    public async Task S11_ChineseHistoryAndRingUseTheSameCalibratedEstimateAcrossMidnight()
    {
        var clock=new Clock();
        await using var source=new Source();
        await using var t=new TestSession(time:clock);
        await Configure(t,source,clock);
        const string paragraph="本轮要记录每次决定、尚未处理的例外和接下来的事项。";
        await Ask(t,string.Concat(Enumerable.Repeat(paragraph,130)));
        clock.Advance(TimeSpan.FromMinutes(65));
        await Ask(t,string.Concat(Enumerable.Repeat(paragraph,20)));
        var log=t.Notes("modelIntent").Select(n=>n.Deserialize<Note>(Wire.Json)!).ToArray();
        var first=log[0].Options!;
        var second=log[1].Options!;
        var r=second.Context!.Value;
        Assert.False(first.Context!.Value.Anchored);
        Assert.True(r.Anchored);
        Assert.Equal(1500+log[1].MeterBoundary!.LocalInput-log[0].MeterBoundary!.LocalInput,r.Input);
        Assert.Equal(second.EstimatedInput,r.Input);
        Assert.Equal(1500,r.Parts.Fixed+r.Parts.History);
        Assert.Equal(r.Input-1500,r.Parts.Added);
        Assert.True(r.Input<log[1].MeterBoundary!.LocalInput);
        var settled=t.Notes("settled").Select(n=>n.Deserialize<Note>(Wire.Json)!).ToArray();
        Assert.Equal(1500,settled[0].Usage!.Input);
        Assert.Equal(350,settled[0].Usage!.CacheRead);
        Assert.Equal(3100-r.Input,settled[1].Timing!.InputOverrun);
        output.WriteLine("Chinese replay: first reported {0}, whole {1}, calibrated {2}, next reported {3}, error {4}",
            1500,log[1].MeterBoundary!.LocalInput,r.Input,3100,3100-r.Input);
        Assert.Equal(2,source.Seen.Count);
        var sent=source.Seen.ToArray();
        Assert.Contains("2026-11-30 23:55:00 +08:00",sent[0]);
        Assert.Contains("2026-12-01 01:00:00 +08:00",sent[1]);
        Assert.Contains("距上一条消息 65 分钟",sent[1]);
        Assert.Contains("Asia/Shanghai",sent[1]);
        Assert.DoesNotContain(" · bash",sent[1]);
        var a=JsonDocument.Parse(sent[0]).RootElement.GetProperty("messages");
        var b=JsonDocument.Parse(sent[1]).RootElement.GetProperty("messages");
        Assert.Equal(a.EnumerateArray().Select(m=>m.GetRawText()),b.EnumerateArray().Take(a.GetArrayLength()).Select(m=>m.GetRawText()));
        Assert.Contains("cache_control",a[0].GetRawText());
        Assert.DoesNotContain("longe-runtime",a[0].GetRawText());
        Assert.Contains("longe-runtime",a[a.GetArrayLength()-2].GetRawText());
        Assert.Equal(sent[0].Split("cache_control").Length,sent[1].Split("cache_control").Length);
        clock.Advance(TimeSpan.FromDays(1));
        await t.Desk.DisposeAsync();
        string Replay()
        {
            using var journal=new Journal(t.Store,t.App.Identity,clock);
            var records=journal.Read(t.Id).Events.Select(e=>e.Item).Where(n=>n.Kind=="accepted").ToList();
            return Wire.Text(records.Select(r=>r.RuntimeContext!.Project(true,false,false,false)).ToArray());
        }
        var before=Replay();
        clock.Advance(TimeSpan.FromDays(10));
        Assert.Equal(before,Replay());
        Assert.Contains("2026-12-01 01:00:00 +08:00",before);
    }

    [Fact]
    public async Task S11_MissingUsageSupersedesTheOlderAnchorAndCompactionKeepsOnlyNewestClock()
    {
        var clock=new Clock();
        await using var source=new Source {Next=i=>Reply(i==2 ? null : 800)};
        await using var t=new TestSession(time:clock);
        await Configure(t,source,clock);
        for (int i=0;i<6;i++)
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            await Ask(t,$"第{i}轮"+new string('甲',450));
        }
        bool[] anchors=t.Notes("modelIntent").Select(n=>n.GetProperty("options").GetProperty("context").GetProperty("anchored").GetBoolean()).ToArray();
        Assert.Equal([false,true,false,true,true,true],anchors);
        t.Call("compress",new SessionVersion(t.Id,t.Seq));
        await Ask(t,"查看最近的进度");
        var current=t.Notes("modelIntent").Last().GetProperty("options").GetProperty("context");
        Assert.False(current.GetProperty("anchored").GetBoolean());
        Assert.Equal(7,source.Seen.Count);
        Assert.Equal(2,source.Seen.Last().Split("<longe-runtime").Length);
        Assert.Equal(7,t.Notes("accepted").Count(n=>n.TryGetProperty("runtimeContext",out _)));
        await Ask(t,"整理好以后再继续");
        Assert.True(t.Notes("modelIntent").Last().GetProperty("options").GetProperty("context").GetProperty("anchored").GetBoolean());
        Assert.Equal(3,source.Seen.Last().Split("<longe-runtime").Length);
    }

    [Fact]
    public async Task S12_ForkKeepsOldReadingsAndTakesItsOwnWithoutBorrowingAnchor()
    {
        var clock=new Clock();
        await using var source=new Source();
        await using var t=new TestSession(time:clock);
        await Configure(t,source,clock);
        await Ask(t,"核对今天的日期");
        var original=t.Notes("accepted").Single().GetProperty("runtimeContext").GetRawText();
        var child=Wire.Id();
        t.Call("fork",new { session=t.Id,expected=t.Seq,child });
        t.Id=child;
        clock.Advance(TimeSpan.FromHours(2));
        t.Route("meter/m",[],true);
        await Ask(t,"在分支里继续");
        var entries=t.Notes("accepted").ToArray();
        Assert.Equal(2,entries.Length);
        Assert.Equal(original,entries[0].GetProperty("runtimeContext").GetRawText());
        Assert.Contains("2026-12-01T01:55:00",entries[1].GetProperty("runtimeContext").GetRawText());
        Assert.Contains("2026-12-01 01:55:00",source.Seen.Last());
        Assert.False(t.Notes("modelIntent").Last().GetProperty("options").GetProperty("context").GetProperty("anchored").GetBoolean());
    }

    [Fact]
    public async Task S12_RoutePreflightIncludesTheClockWithoutWritingARejectedAttempt()
    {
        var clock=new Clock();
        await using var source=new Source();
        await using var t=new TestSession(time:clock);
        await Configure(t,source,clock);
        var definition=new {kind="openai-compatible",baseURL=source.Address+"v1",
            models=new[]{new {id="tiny",contextWindow=8192,maxTokens=1024}}};
        t.Call("provider",new {action="save",route="preview",profile=definition},true);
        var profile=ProviderSettings.Parse(JsonSerializer.SerializeToUtf8Bytes(new {version=1,providers=new {preview=definition}})).Profiles["preview"];
        var descriptor=ModelCatalog.Resolve(profile,"tiny")!;
        var reserve=descriptor.MaxOutputTokens;
        var call=new WireCall(profile,descriptor,"tiny",profile.ResolveCompat("tiny"),null,reserve);
        var grant=AccessGrant.Empty(t.Snapshot().GetProperty("workspace").GetString()!,"preview/tiny") with {External=true};
        Turn Draft(string text)=>new(t.Id,Wire.Id(),"",Stage.Answer,text,
            [new("system",Contracts.Instruction(Stage.Answer,grant,dialogue:true)),new("user",text)],
            [],null,Contracts.Tools(Stage.Answer,grant,dialogue:true));
        int Size(Turn turn)=>GoModel.EstimateTokens(ChatCompletionsWire.Serialize(call,turn),turn);
        var limit=ContextBudgetCore.EffectiveMaxInput(descriptor.ContextTokens,reserve);
        var draft=new string('甲',(limit-Size(Draft(""))-20)*2/3);
        var bare=Draft(draft);
        Assert.True(Size(bare)<limit);
        Assert.True(Size(AgentDesk.ProjectClocks(bare,1,RuntimeStamp.Capture(clock,false,null),[],false))>limit);
        t.Save(draft);
        var before=t.Seq;
        Assert.Equal("CAPACITY",Assert.Throws<DeskError>(()=>t.Route("preview/tiny",[],true)).Code);
        Assert.Equal(before,t.Seq);
        Assert.Equal(draft,t.Snapshot().GetProperty("draft").GetString());
        Assert.Empty(source.Seen);
        t.Save("短草稿");
        t.Route("preview/tiny",[],true);
        Assert.Empty(t.Notes("accepted"));
        Assert.Empty(t.Notes("runtimeContext"));
    }

    [Fact]
    public async Task S12_AdmissionSummaryDoesNotResurrectAClockWhenTheActualRequestIsSent()
    {
        var clock=new Clock();
        await using var source=new Source {Next=_=>Reply(null)};
        await using var t=new TestSession(time:clock);
        await Configure(t,source,clock);
        for (int n=0;n<12 && !t.Notes("summary").Any();n++)
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            await Ask(t,$"本轮第{n}项"+new string('乙',1900));
        }
        Assert.Single(t.Notes("summary"));
        var clockAtAcceptance=t.Notes("accepted").Last().GetProperty("runtimeContext").Deserialize<RuntimeStamp>(Wire.Json)!;
        var body=source.Seen.Last();
        Assert.Equal(2,body.Split("<longe-runtime").Length);
        Assert.Contains(clockAtAcceptance.Describe(false),body);
        clock.Advance(TimeSpan.FromMinutes(5));
        await Ask(t,"核对刚才的工作");
        Assert.Equal(3,source.Seen.Last().Split("<longe-runtime").Length);

        var child=Wire.Id();
        t.Call("fork",new {session=t.Id,expected=t.Seq,child});
        t.Id=child;
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],clock,directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        t.Call("route",new {session=t.Id,expected=t.Seq,model="meter/m",references=Array.Empty<long>(),external=true,all=true},true);
        clock.Advance(TimeSpan.FromMinutes(10));
        await Ask(t,"在分支内继续");
        // The last two post-compaction turns and the new question, never any pre-summary readings.
        Assert.Equal(4,source.Seen.Last().Split("<longe-runtime").Length);
        Assert.Contains(clockAtAcceptance.Describe(false),source.Seen.Last());
    }

    [Theory]
    [InlineData(Protocols.Chat)]
    [InlineData(Protocols.Messages)]
    public void S12_CheckpointAndRebuiltPrefixesNeverSeparateToolCallsFromResults(string api)
    {
        var settings=ProviderSettings.Parse(JsonSerializer.SerializeToUtf8Bytes(new {version=1,providers=new
        {
            meter=new {kind="openai-compatible",api,baseURL="https://example.com/v1",models=new[]{new {id="m"}}}
        }}));
        var profile=settings.Profiles["meter"];
        var call=new WireCall(profile,ModelCatalog.Resolve(profile,"m")!,"m",profile.ResolveCompat("m"),null,4096);
        var old=new RuntimeStamp(DateTimeOffset.UnixEpoch,"UTC");
        var first=old with {At=old.At.AddHours(1)};
        var fresh=old with {At=old.At.AddHours(2)};
        Line[] head=[new("system","fixed"),new("user","前轮",HistoricalClock:old),new("assistant","已读"),new("user","本轮")];
        Line[] pair=[new("assistant","",[new("read-2","read_file","{}")]),new("tool","结果",Correlation:"read-2")];
        var trial=new Turn(Wire.Id(),Wire.Id(),"3",Stage.Answer,"本轮",[..head,new("assistant","检查点"),..pair],[],null,[]);
        foreach (var compressed in new[]{true,false})
        {
            // Offset 2 was after the first pair. After rebuilding, it now points at a tool result.
            var projected=AgentDesk.ProjectClocks(trial,3,first,[(2,fresh)],compressed);
            var payload=api==Protocols.Messages ? AnthropicMessagesWire.Serialize(call,projected) : ChatCompletionsWire.Serialize(call,projected);
            using var doc=JsonDocument.Parse(payload);
            var messages=doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            var invocation=Array.FindIndex(messages,m=>m.GetProperty("role").GetString()=="assistant" && m.GetRawText().Contains("read-2",StringComparison.Ordinal));
            Assert.True(invocation>=0);
            var following=messages[invocation+1];
            var reply=api==Protocols.Messages ? following.GetProperty("content")[0].GetProperty("tool_use_id") : following.GetProperty("tool_call_id");
            Assert.Equal("read-2",reply.GetString());
            var text=Wire.Utf8.GetString(payload);
            Assert.Equal(compressed ? 2 : 4,text.Split("<longe-runtime").Length);
            Assert.Contains(fresh.Describe(false),text);
            if (compressed) Assert.True(text.IndexOf(fresh.Describe(false),StringComparison.Ordinal)<text.IndexOf("本轮",StringComparison.Ordinal));
        }
    }

    [Fact]
    public void S11_IntegerRoundingKeepsTheSumAndAnOverflowNeverWraps()
    {
        var valid=new ContextMatch(true,true,true,false,false);
        var reading=ContextMeter.Measure(10,5,3,valid,new(1,1,1,1,1),new(0,0,2,1,2));
        var p=reading.Parts;
        Assert.Equal(8,p.Fixed+p.History+p.Tools+p.Attachments+p.Added);
        var large=ContextMeter.Measure(10,5,int.MaxValue,valid,new(2,3,0,0,0),new(0,0,1,2,2));
        Assert.Equal(int.MaxValue,large.Input);
        Assert.False(ContextMeter.Fits(large.Input,int.MaxValue,1,int.MaxValue));
    }

    [Fact]
    public async Task S12_ToolStepsRefreshAfterThirtyMinutesAndExposeOnlyShellName()
    {
        var clock=new Clock();
        await using var source=new Source {Next=i=>
        {
            if (i==1) clock.Advance(TimeSpan.FromMinutes(29));
            if (i==2) clock.Advance(TimeSpan.FromMinutes(1));
            return i<=2 ? Tool(i) : Reply(1800);
        }};
        await using var t=new TestSession(time:clock);
        await Configure(t,source,clock,true);
        await Ask(t,"核对文件");
        var calls=source.Seen.ToArray();
        Assert.Equal(3,calls.Length);
        Assert.Equal(2,calls[0].Split("<longe-runtime").Length);
        Assert.Equal(2,calls[1].Split("<longe-runtime").Length);
        Assert.Equal(3,calls[2].Split("<longe-runtime").Length);
        Assert.Single(t.Notes("runtimeContext"));
        Assert.Single(t.Notes("accepted"));
        Assert.True(t.Notes("modelIntent").Last().GetProperty("options").GetProperty("context").GetProperty("parts").GetProperty("tools").GetInt32()>0);
        var stamp=t.Notes("accepted").Single().GetProperty("runtimeContext").Deserialize<RuntimeStamp>(Wire.Json)!;
        Assert.EndsWith(" · bash",stamp.Platform);
        Assert.DoesNotContain("/bin/",stamp.Platform!);
        Assert.DoesNotContain("bash",stamp.Project(true,false,true,false)!.Content);
    }

    [Fact]
    public async Task S11_ProtocolCacheUsageIsCountedExactlyOnce()
    {
        var frames=Event(new {type="message_start",message=new {usage=new {input_tokens=20,
                cache_read_input_tokens=80,cache_creation_input_tokens=50}}})+
            Event(new {type="content_block_start",index=0,content_block=new {type="text",text=""}})+
            Event(new {type="content_block_delta",index=0,delta=new {type="text_delta",text="答复"}})+
            Event(new {type="content_block_stop",index=0})+
            Event(new {type="message_delta",delta=new {stop_reason="end_turn"},usage=new {output_tokens=3}})+
            Event(new {type="message_stop"});
        var messages=await AnthropicMessagesWire.ReadAsync(new MemoryStream(Wire.Utf8.GetBytes(frames)),_=>{},default);
        Assert.Equal(150,messages.Usage.Input);
        Assert.Equal(80,messages.Usage.CacheRead);
        Assert.Equal(50,messages.Usage.Write5m);
        var chat=await ChatCompletionsWire.ReadAsync(new MemoryStream(Wire.Utf8.GetBytes(Reply(400))),_=>{},default);
        Assert.Equal(400,chat.Usage.Input);
        Assert.Equal(350,chat.Usage.CacheRead);
    }
}
