using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-30. Multi-provider model settings ported from longe-legacy and aligned with DSH.
public sealed class ProviderTests
{
    private static ProviderSettings Settings(object document)=>ProviderSettings.Parse(JsonSerializer.SerializeToUtf8Bytes(document));
    private static Turn Ask(string question="说明一下",string[]? tools=null)=>new(Wire.Id(),Wire.Id(),"1",Stage.Answer,question,
        [new("system","policy"),new("user",question)],[],null,tools ?? []);

    [Fact]
    public async Task ParallelLoopbackFixturesServeTheirOwnRequests()
    {
        var active = new ConcurrentBag<(HttpListener Listener, Uri Address)>();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
                Task.Run(() => active.Add(LoopbackHttpFixture.Start()))));
            Assert.Equal(16, active.Select(x => x.Address).Distinct().Count());
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Task.WhenAll(active.Select(async item =>
            {
                var request = client.GetAsync(item.Address, deadline.Token);
                var context = await item.Listener.GetContextAsync().WaitAsync(deadline.Token);
                Assert.Equal(item.Address.Port, context.Request.LocalEndPoint.Port);
                context.Response.StatusCode = 204;
                context.Response.Close();
                using var reply = await request;
                Assert.Equal(HttpStatusCode.NoContent, reply.StatusCode);
            }));
        }
        finally
        {
            foreach (var item in active) item.Listener.Close();
        }
    }

    [Fact]
    public void ShippedTemplatesAllParseAndKeepLegacyIds()
    {
        Assert.Equal(43,ProviderTemplates.All.Count);
        var go=ProviderTemplates.Find("opencode-go")!;
        Assert.Equal(Protocols.Chat,go.Api);
        Assert.NotEmpty(go.Models);
        Assert.True(ProviderTemplates.Find("cloudflare-workers-ai")!.NeedsBaseUrl);
        Assert.Null(ProviderTemplates.Find("deepseek"));
    }

    [Fact]
    public void BuiltInKindsAndTemplatesResolveCatalogues()
    {
        var s=Settings(new {version=1,providers=new Dictionary<string,object>
        {
            ["deepseek"]=new {}, ["openrouter"]=new {}, ["openai"]=new {},
            ["gateway"]=new {kind="openai-compatible",baseURL="https://gateway.example/v1",defaultContextWindow=32768,
                models=new object[]{new {id="acme-think",reasoningEfforts=new[]{"low","high"}}}}
        }});
        var deepseek=s.Profiles["deepseek"];
        Assert.Equal(Protocols.Messages,deepseek.Api);
        Assert.Equal("https://api.deepseek.com/anthropic",deepseek.EffectiveBaseUrl().AbsoluteUri);
        Assert.Contains(ModelCatalog.CatalogFor(deepseek),m=>m.Id=="deepseek-flash" && m.DefaultReasoningEffort=="high");
        var router=s.Profiles["openrouter"];
        Assert.Equal("https://openrouter.ai/api/v1",router.EffectiveBaseUrl().AbsoluteUri);
        Assert.Equal(ProviderTemplates.Find("openrouter")!.Models.Count,ModelCatalog.CatalogFor(router).Count);
        Assert.Equal("max_completion_tokens",s.Profiles["openai"].ResolveCompat("gpt-4o").MaxTokensField);
        var acme=ModelCatalog.Resolve(s.Profiles["gateway"],"acme-think")!;
        Assert.Equal(32768,acme.ContextTokens);
        Assert.Equal(ProviderProfile.FallbackMaxOutputTokens,acme.MaxOutputTokens);
        Assert.Null(ModelCatalog.Resolve(s.Profiles["gateway"],"unlisted"));
    }

    [Theory]
    [InlineData("{\"apiKeyEnv\":\"OPENAI_API_KEY\"}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"http://gateway.example/v1\"}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://user:pw@gateway.example/v1\"}")]
    [InlineData("{\"kind\":\"openai-compatible\"}")]
    [InlineData("{\"retryPolicy\":{\"mode\":\"always\"}}")]
    [InlineData("{\"headers\":{\"Authorization\":\"Bearer x\"}}")]
    [InlineData("{\"headers\":{\"Transfer-Encoding\":\"chunked\"}}")]
    [InlineData("{\"headers\":{\"X-Bad\":\"a\\r\\nb\"}}")]
    [InlineData("{\"headers\":{\"Bad Header\":\"x\"}}")]
    [InlineData("{\"surprise\":1}")]
    [InlineData("{\"api\":\"google-generative-ai\"}")]
    public void UnsafeOrUnknownSettingsAreRejected(string profile)
    {
        var document=$"{{\"version\":1,\"providers\":{{\"acme\":{profile}}}}}";
        Assert.Throws<ProviderSettingsException>(()=>ProviderSettings.Parse(Wire.Utf8.GetBytes(document)));
    }

    [Fact]
    public void LoopbackHttpIsAllowedForLocalInference()
    {
        var s=Settings(new {version=1,providers=new {lmstudio=new {baseURL="http://127.0.0.1:1234/v1",models=new[]{new {id="local"}}}}});
        Assert.True(s.Profiles["lmstudio"].EffectiveBaseUrl().IsLoopback);
    }

    private static WireCall Call(ProviderSettings s,string route,string model,string? effort=null)
    {
        var p=s.Profiles[route];
        var m=ModelCatalog.Resolve(p,model)!;
        return new(p,m,ModelCatalog.WireId(p,model),p.ResolveCompat(model),effort ?? m.DefaultReasoningEffort,4096);
    }

    [Fact]
    public void ChatWireAppliesThinkingFormatsAndTokenField()
    {
        var s=Settings(new {version=1,providers=new Dictionary<string,object>
        {
            ["openai"]=new {},
            ["gw"]=new {kind="openai-compatible",baseURL="https://g.example/v1",compat=new {thinkingFormat="deepseek"},
                modelMap=new {fast="provider/fast-001"},
                models=new object[]{new {id="fast",reasoningEfforts=new[]{"off","high","max"},defaultReasoningEffort="max"}}}
        }});
        using var openai=JsonDocument.Parse(ChatCompletionsWire.Serialize(Call(s,"openai","o3"),Ask(tools:[Contracts.Read])));
        Assert.Equal(4096,openai.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("medium",openai.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.Equal("auto",openai.RootElement.GetProperty("tool_choice").GetString());
        using var gw=JsonDocument.Parse(ChatCompletionsWire.Serialize(Call(s,"gw","fast"),Ask()));
        Assert.Equal("provider/fast-001",gw.RootElement.GetProperty("model").GetString());
        Assert.Equal("enabled",gw.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("high",gw.RootElement.GetProperty("reasoning_effort").GetString());
        using var off=JsonDocument.Parse(ChatCompletionsWire.Serialize(Call(s,"gw","fast","off"),Ask()));
        Assert.Equal("disabled",off.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.False(off.RootElement.TryGetProperty("reasoning_effort",out _));
    }

    internal static WireCall MessagesCall()=>Call(Settings(new {version=1,providers=new {deepseek=new {}}}),"deepseek","deepseek-flash");
    private static Stream Body(string text)=>new MemoryStream(Wire.Utf8.GetBytes(text));
    private static string Data(object o)=>"data: "+TestWire.Text(o)+"\n\n";

    [Fact]
    public async Task ChatStreamCollectsTextToolsAndStandardUsage()
    {
        var shown=new List<string>();
        var frames=Data(new {id="a",choices=new[]{new {index=0,delta=new {content="你好"}}}})+
            Data(new {id="a",choices=new[]{new {index=0,delta=new {tool_calls=new[]{new {index=0,id="c1",type="function",
                function=new {name=Contracts.Read,arguments="{\"materialId\""}}}}}}})+
            Data(new {id="a",choices=new[]{new {index=0,delta=new {tool_calls=new[]{new {index=0,function=new {arguments=":\"x\"}"}}}},
                finish_reason="tool_calls"}}})+
            Data(new {id="a",choices=Array.Empty<object>(),usage=new {prompt_tokens=120,completion_tokens=30,
                prompt_tokens_details=new {cached_tokens=100},completion_tokens_details=new {reasoning_tokens=10}}})+"data: [DONE]\n\n";
        var reply=await ChatCompletionsWire.ReadAsync(Body(frames),shown.Add,default);
        Assert.Equal("你好",reply.Text);
        Assert.Equal("{\"materialId\":\"x\"}",Assert.Single(reply.Calls).Arguments);
        Assert.Equal(new Usage(120,30,10,CacheRead:100),reply.Usage);
        Assert.Equal(["你好"],shown);
        var bare=await ChatCompletionsWire.ReadAsync(Body(Data(new {choices=new[]{new {index=0,delta=new {content="ok"},
            finish_reason="stop"}}})+"data: [DONE]\n\n"),_=>{},default);
        Assert.Equal("unreported",bare.Usage.BillingSource);
        var cut=await Assert.ThrowsAsync<ModelError>(()=>ChatCompletionsWire.ReadAsync(
            Body(Data(new {choices=new[]{new {index=0,delta=new {content="半"}}}})),_=>{},default));
        Assert.Equal("TRUNCATED",cut.Code);
    }

    private static string Event(string type,object payload)=>"event: "+type+"\n"+Data(payload);

    [Fact]
    public async Task MessagesStreamKeepsSignedThinkingForTheNextStepOnly()
    {
        var frames=Event("message_start",new {type="message_start",message=new {usage=new {input_tokens=10,cache_read_input_tokens=90,output_tokens=1}}})+
            Event("content_block_start",new {type="content_block_start",index=0,content_block=new {type="thinking",thinking=""}})+
            Event("content_block_delta",new {type="content_block_delta",index=0,delta=new {type="thinking_delta",thinking="想一想"}})+
            Event("content_block_delta",new {type="content_block_delta",index=0,delta=new {type="signature_delta",signature="sig"}})+
            Event("content_block_stop",new {type="content_block_stop",index=0})+
            Event("content_block_start",new {type="content_block_start",index=1,content_block=new {type="tool_use",id="t1",name=Contracts.Read}})+
            Event("content_block_delta",new {type="content_block_delta",index=1,delta=new {type="input_json_delta",partial_json="{\"materialId\":\"m\"}"}})+
            Event("content_block_stop",new {type="content_block_stop",index=1})+
            Event("message_delta",new {type="message_delta",delta=new {stop_reason="tool_use"},usage=new {output_tokens=40}})+
            Event("message_stop",new {type="message_stop"});
        var reply=await AnthropicMessagesWire.ReadAsync(Body(frames),_=>{},default);
        Assert.Equal(new Usage(100,40,CacheRead:90),reply.Usage);
        var call=Assert.Single(reply.Calls);
        Assert.Contains("sig",reply.PrivateReasoning);

        var s=Settings(new {version=1,providers=new {deepseek=new {}}});
        var turn=Ask(tools:[Contracts.Read]) with
        {
            Messages=[new("system","policy"),new("user","q"),new("assistant","",[call],PrivateReasoning:reply.PrivateReasoning),
                new("tool","内容",Correlation:call.Id)]
        };
        using var body=JsonDocument.Parse(AnthropicMessagesWire.Serialize(Call(s,"deepseek","deepseek-flash"),turn));
        var root=body.RootElement;
        Assert.Equal("policy",root.GetProperty("system")[0].GetProperty("text").GetString());
        Assert.Equal("ephemeral",root.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("enabled",root.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("high",root.GetProperty("output_config").GetProperty("effort").GetString());
        var assistant=root.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal("thinking",assistant[0].GetProperty("type").GetString());
        Assert.Equal("sig",assistant[0].GetProperty("signature").GetString());
        Assert.Equal("m",assistant[1].GetProperty("input").GetProperty("materialId").GetString());
        Assert.Equal("tool_result",root.GetProperty("messages")[2].GetProperty("content")[0].GetProperty("type").GetString());
    }

    internal sealed class Endpoint : IAsyncDisposable
    {
        private readonly HttpListener server;
        private readonly Task loop;
        internal readonly Uri Base;
        internal readonly ConcurrentQueue<(string Path,string? Auth,string Body,string? UserAgent,string? AnthropicVersion,string? Session)> Seen=new();
        internal readonly TaskCompletionSource<bool> Hold=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Arrived=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool PauseChat,RequireSession;
        private volatile bool closing;
        internal Endpoint(bool pauseChat=false)
        {
            PauseChat=pauseChat;
            (server, Base) = LoopbackHttpFixture.Start();
            loop=Task.Run(async ()=>
            {
                try
                {
                    while (!closing && server.IsListening)
                    {
                        var context=await server.GetContextAsync();
                        using var reply=context.Response;
                        using var reader=new StreamReader(context.Request.InputStream);
                        var body=await reader.ReadToEndAsync();
                        var path=context.Request.Url!.AbsolutePath;
                        Seen.Enqueue((path,context.Request.Headers["Authorization"],body,
                            context.Request.Headers["User-Agent"],context.Request.Headers["anthropic-version"],
                            context.Request.Headers["x-opencode-session"]));
                        var output="";
                        // The live service answers 400 MissingSessionID before it looks at the key or the body.
                        if (RequireSession && path!="/v1/models" && context.Request.Headers["x-opencode-session"]==null)
                        {
                            reply.StatusCode=400;
                            reply.ContentType="application/json";
                            await reply.OutputStream.WriteAsync("{\"type\":\"error\",\"error\":{\"type\":\"MissingSessionID\"}}"u8.ToArray());
                            continue;
                        }
                        if (path=="/v1/models") { reply.ContentType="application/json"; output=TestWire.Text(new {data=new object[]{new {id="m1"},new {id="m2",name="Model Two",context_window=262144}}}); }
                        else if (path=="/v1/chat/completions")
                        {
                            if (PauseChat) { Arrived.TrySetResult(true); await Hold.Task; if (closing) break; }
                            reply.ContentType="text/event-stream";
                            output=Data(new {choices=new[]{new {index=0,delta=new {content="来自提供方"},finish_reason="stop"}}})+
                                Data(new {choices=Array.Empty<object>(),usage=new {prompt_tokens=50,completion_tokens=5}})+"data: [DONE]\n\n";
                        }
                        else if (path=="/v1/messages")
                        {
                            reply.ContentType="text/event-stream";
                            output=Event("message_start",new {type="message_start",message=new {usage=new {input_tokens=10,output_tokens=1}}})+
                                Event("content_block_start",new {type="content_block_start",index=0,content_block=new {type="text",text="来自消息协议"}})+
                                Event("content_block_stop",new {type="content_block_stop",index=0})+
                                Event("message_delta",new {type="message_delta",delta=new {stop_reason="end_turn"},usage=new {output_tokens=5}})+
                                Event("message_stop",new {type="message_stop"});
                        }
                        else reply.StatusCode=404;
                        var bytes=Wire.Utf8.GetBytes(output);
                        reply.ContentLength64=bytes.Length;
                        await reply.OutputStream.WriteAsync(bytes);
                    }
                }
                catch (Exception ex) when (closing && ex is HttpListenerException or ObjectDisposedException or IOException) { }
            });
        }
        public async ValueTask DisposeAsync()
        {
            closing=true;
            Hold.TrySetResult(true);
            try { server.Close(); } catch (HttpListenerException) { }
            await loop;
        }
    }

    [Fact]
    public async Task ConfiguredProviderRunsATaskAndBecomesTheDefault()
    {
        await using var endpoint=new Endpoint();
        await using var t=new TestSession();
        var secrets=new ConcurrentDictionary<string,FixtureSecret>();
        await t.Desk.DisposeAsync();
        var hub=new ProviderHub(t.App,route=>secrets.GetOrAdd(route,_=>new FixtureSecret()));
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:hub);

        // A loopback endpoint needs no key, but this one is given one to prove it is sent per route.
        var empty=t.Call("providers",new {},true);
        Assert.Empty(empty.GetProperty("providers").EnumerateArray());
        Assert.Equal("SETTINGS",Assert.Throws<DeskError>(()=>t.Call("provider",new {action="save",route="acme",
            profile=new {kind="openai-compatible",baseURL="http://example.com/v1"}},true)).Code);
        Assert.Contains("HTTPS",t.Call("providers",new {},true).GetProperty("rejected").GetString());
        t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",baseURL=endpoint.Base+"v1"}},true);
        t.Call("provider",new {action="discover",route="acme"},true);
        JsonElement acme;
        using (var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            do
            {
                await Task.Delay(10,limit.Token);
                acme=t.Call("providers",new {},true).GetProperty("providers")[0];
            } while (acme.GetProperty("discovery").GetProperty("state").GetString()=="running");
        Assert.Equal(["m1","m2"],acme.GetProperty("discovery").GetProperty("models").EnumerateArray().Select(x=>x.GetString()));
        var merged=acme.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(2,merged.Length);
        Assert.All(merged,m=>Assert.False(m.GetProperty("defaultEnabled").GetBoolean()));
        Assert.All(merged,m=>Assert.False(m.GetProperty("visible").GetBoolean()));
        t.Call("provider",new {action="visibility",route="acme",models=new[]{"m1"}},true);
        t.Call("provider",new {action="disable",route="acme",model="m2",enabled=false},true);
        // D-66: another discovery is additions-only and preserves existing visibility and disable overrides.
        t.Call("provider",new {action="discover",route="acme"},true);
        using (var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            do
            {
                await Task.Delay(10,limit.Token);
                acme=t.Call("providers",new {},true).GetProperty("providers")[0];
            } while (acme.GetProperty("discovery").GetProperty("state").GetString()=="running");
        Assert.Equal(2,acme.GetProperty("models").GetArrayLength());
        Assert.True(acme.GetProperty("models").EnumerateArray().Single(m=>m.GetProperty("model").GetString()=="m1")
            .GetProperty("visible").GetBoolean());
        var second=acme.GetProperty("models").EnumerateArray().Single(m=>m.GetProperty("model").GetString()=="m2");
        Assert.Equal("Model Two",second.GetProperty("name").GetString());
        Assert.Equal(262144,second.GetProperty("contextWindow").GetInt32());
        Assert.False(second.GetProperty("visible").GetBoolean());
        Assert.True(second.GetProperty("disabled").GetBoolean());
        Assert.Equal(1,acme.GetProperty("disableOverrideCount").GetInt32());
        Assert.Equal(1,acme.GetProperty("visibilityOverrideCount").GetInt32());
        t.Call("provider",new {action="models",route="acme",models=new[]{"m1"}},true);
        t.Call("provider",new {action="visibility",route="acme",models=new[]{"m1"}},true);
        t.Call("provider",new {action="key",route="acme",secret="local-only-key"},true);
        Assert.Equal("saved",t.Call("providers",new {},true).GetProperty("providers")[0].GetProperty("key").GetString());
        Assert.Equal(0,secrets["acme"].Reads);

        var handoff=t.Call("handoff",new {session=t.Id},true);
        Assert.Contains(handoff.GetProperty("models").EnumerateArray(),m=>m.GetProperty("id").GetString()=="acme/m1");
        t.Route("acme/m1",[],true);
        t.Grant(write:false,external:true);
        Assert.Equal("acme/m1",t.Call("providers",new {},true).GetProperty("default").GetProperty("id").GetString());
        Assert.Equal("acme/m1",t.Call("handoff",new {session=t.Id},true).GetProperty("default").GetString());

        t.Send("你好");
        var done=await t.Wait();
        Assert.Contains("来自提供方",done.GetRawText());
        var chat=endpoint.Seen.Where(x=>x.Path=="/v1/chat/completions").ToArray();
        Assert.NotEmpty(chat);
        Assert.All(chat,x=>Assert.Equal("Bearer local-only-key",x.Auth));
        Assert.Contains("\"model\":\"m1\"",chat[0].Body);

        // Changing the route revokes the binding; removing it also clears its key and the default.
        t.Call("provider",new {action="remove",route="acme"},true);
        var after=t.Call("providers",new {},true);
        Assert.Empty(after.GetProperty("providers").EnumerateArray());
        Assert.False(after.TryGetProperty("default",out var d) && d.ValueKind!=JsonValueKind.Null);
        Assert.Equal("NO_CREDENTIAL",Assert.Throws<DeskError>(()=>secrets["acme"].Resolve()).Code);
    }

    [Fact]
    public void AnthropicPathAvoidsDoubleV1AndThinkingRespectsModelCapabilities()
    {
        Assert.Equal("https://api.anthropic.com/v1/messages",AnthropicMessagesWire.Path(new Uri("https://api.anthropic.com")));
        Assert.Equal("https://api.anthropic.com/v1/messages",AnthropicMessagesWire.Path(new Uri("https://api.anthropic.com/v1")));
        Assert.Equal("https://api.deepseek.com/anthropic/v1/messages",AnthropicMessagesWire.Path(new Uri("https://api.deepseek.com/anthropic/v1/")));

        var s=Settings(new {version=1,providers=new Dictionary<string,object>
        {
            ["deepseek"]=new {models=new object[]{new {id="deepseek-plain"}}},
            ["anthropic"]=new {}
        }});
        using var plain=JsonDocument.Parse(AnthropicMessagesWire.Serialize(Call(s,"deepseek","deepseek-plain"),Ask()));
        Assert.False(plain.RootElement.TryGetProperty("thinking",out _));
        Assert.False(plain.RootElement.TryGetProperty("output_config",out _));

        using var disabled=JsonDocument.Parse(AnthropicMessagesWire.Serialize(Call(s,"anthropic","claude-sonnet-4-5","off"),Ask()));
        Assert.Equal("disabled",disabled.RootElement.GetProperty("thinking").GetProperty("type").GetString());

        // Unsigned thinking block replays without emitting a null signature property.
        var call=new ToolCall("t1",Contracts.Read,"{\"materialId\":\"m\"}");
        var turn=Ask(tools:[Contracts.Read]) with
        {
            Messages=[new("system","policy"),new("user","q"),
                new("assistant","",[call],PrivateReasoning:"[{\"type\":\"thinking\",\"thinking\":\"step\"}]"),
                new("tool","data",Correlation:"t1")]
        };
        using var replay=JsonDocument.Parse(AnthropicMessagesWire.Serialize(Call(s,"anthropic","claude-sonnet-4-5","low"),turn));
        var block=replay.RootElement.GetProperty("messages")[1].GetProperty("content")[0];
        Assert.Equal("thinking",block.GetProperty("type").GetString());
        Assert.False(block.TryGetProperty("signature",out _));
    }

    [Fact]
    public async Task ChatWireDeduplicatesReasoningSupportsDeveloperRoleAndAlternateUsage()
    {
        var s=Settings(new {version=1,providers=new Dictionary<string,object>
        {
            ["deepseek"]=new {api="openai-completions",baseURL="https://api.deepseek.com/v1"},
            ["dev"]=new {kind="openai-compatible",baseURL="https://g.example/v1",compat=new {supportsDeveloperRole=true},
                models=new object[]{new {id="m1"}}}
        }});
        using var ds=JsonDocument.Parse(ChatCompletionsWire.Serialize(Call(s,"deepseek","deepseek-flash"),Ask()));
        Assert.Equal("enabled",ds.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        using var dev=JsonDocument.Parse(ChatCompletionsWire.Serialize(Call(s,"dev","m1"),Ask()));
        Assert.Equal("developer",dev.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());

        var frames=Data(new {choices=new[]{new {index=0,delta=new {reasoning_content="只取一次",reasoning="只取一次",
            tool_calls=new[]{new {index=0,id="c1",type="function",function=new {name=Contracts.Read,arguments="{\"materialId\":\"m\"}"}}}},
            finish_reason="tool_calls",usage=new {prompt_tokens=80,completion_tokens=20,prompt_cache_hit_tokens=50}}}})
            +"data: [DONE]\n\n";
        var reply=await ChatCompletionsWire.ReadAsync(Body(frames),_=>{},default);
        Assert.Equal("只取一次",reply.PrivateReasoning);
        Assert.Equal(new Usage(80,20,CacheRead:50),reply.Usage);
    }

    [Fact]
    public async Task EditingProviderRevokesExternalGrantCancelsActiveTaskAndReconcilesDefault()
    {
        await using var endpointA=new Endpoint();
        await using var endpointB=new Endpoint();
        await using var t=new TestSession();
        var secrets=new ConcurrentDictionary<string,FixtureSecret>();
        await t.Desk.DisposeAsync();
        var hub=new ProviderHub(t.App,route=>secrets.GetOrAdd(route,_=>new FixtureSecret()));
        t.Desk=new AgentDesk(t.App,[new PracticeModel(),new GoModel(new GoClient(t.App,new FixtureSecret(),endpointA.Base),GoClient.First)],directory:hub);

        t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",baseURL=endpointA.Base+"v1",
            models=new object[]{new {id="m1",reasoningEfforts=new[]{"off","low","high"},defaultReasoningEffort="high"}}}},true);

        // User-configured provider models appear before OpenCode Go acceptance models.
        var handoff=t.Call("handoff",new {session=t.Id},true);
        var modelIds=handoff.GetProperty("models").EnumerateArray().Select(x=>x.GetProperty("id").GetString()).ToArray();
        Assert.True(Array.IndexOf(modelIds,"acme/m1")>=0 &&
            Array.IndexOf(modelIds,"acme/m1")<Array.IndexOf(modelIds,GoClient.First));

        // Selecting a model with an unsupported reasoning effort is rejected before writing to the journal.
        var beforeSeq=t.Snapshot().GetProperty("seq").GetInt64();
        Assert.Equal("UNSUPPORTED",Assert.Throws<DeskError>(()=>t.Call("route",new {session=t.Id,expected=beforeSeq,
            model="acme/m1",references=Array.Empty<long>(),external=true,reasoningEffort="max",setReasoningEffort=true},true)).Code);
        Assert.Equal(beforeSeq,t.Snapshot().GetProperty("seq").GetInt64());

        // Confirming route with reasoningEffort persists it as default.
        t.Call("route",new {session=t.Id,expected=beforeSeq,model="acme/m1",references=Array.Empty<long>(),external=true,
            reasoningEffort="low",setReasoningEffort=true},true);
        Assert.Equal("low",t.Call("providers",new {},true).GetProperty("default").GetProperty("reasoningEffort").GetString());

        // R-8 / T-32: Changing the provider's baseURL revokes the session's external authorization immediately.
        t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",baseURL=endpointB.Base+"v1",
            models=new object[]{new {id="m1",reasoningEfforts=new[]{"off","low","high"},defaultReasoningEffort="high"}}}},true);
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        Assert.Equal("NO_ROUTE",Assert.Throws<DeskError>(()=>t.Send("不应静默发往新地址")).Code);
        Assert.Empty(endpointB.Seen);

        // Removing the default model from the route clears the default selection.
        t.Call("provider",new {action="models",route="acme",models=new[]{"m2"}},true);
        var afterModels=t.Call("providers",new {},true);
        Assert.False(afterModels.TryGetProperty("default",out var def) && def.ValueKind!=JsonValueKind.Null);

        // Built-in provider custom models can be reset back to the built-in catalogue.
        t.Call("provider",new {action="save",route="deepseek",profile=new {}},true);
        t.Call("provider",new {action="models",route="deepseek",models=new[]{"custom-only"}},true);
        Assert.Equal(["custom-only"],t.Call("providers",new {},true).GetProperty("providers").EnumerateArray()
            .Single(p=>p.GetProperty("route").GetString()=="deepseek").GetProperty("models").EnumerateArray()
            .Select(m=>m.GetProperty("model").GetString()!).ToArray());
        t.Call("provider",new {action="resetModels",route="deepseek"},true);
        Assert.Contains("deepseek-flash",t.Call("providers",new {},true).GetProperty("providers").EnumerateArray()
            .Single(p=>p.GetProperty("route").GetString()=="deepseek").GetProperty("models").EnumerateArray()
            .Select(m=>m.GetProperty("model").GetString()));
    }

    // R-8, D-41. A new development signature gives the bundled workbench a new identity and an empty store.
    // Its provider settings, default model and saved key must still be there, and still be one key to clear.
    [Theory]
    [InlineData("use")]
    [InlineData("replace")]
    [InlineData("clear")]
    [InlineData("remove")]
    public async Task R8_SettingsAndKeysOutliveTheDevelopmentSigner(string then)
    {
        await using var endpoint=new Endpoint();
        await using var t=new TestSession();
        await t.Desk.DisposeAsync();
        // Stands for the device: the same place always gives the same secret.
        var device=new ConcurrentDictionary<string,FixtureSecret>();
        IDeviceSecret At(string place)=>device.GetOrAdd(place,_=>new FixtureSecret());
        static string Folder(string store)=>Path.Combine(Wire.Absolute(store),"connection");
        AgentDesk Open(DeskBinding app)=>new(app,[new PracticeModel()],directory:new ProviderHub(app,
            route=>At(app.Providers==null ? ProviderHub.Place(app.Identity,Folder(app.Store),route) : "shared/"+route),
            earlierSecrets:At));
        DeskBinding Signed(string name)=>t.App with {Identity="desk@"+name,Store=Path.Combine(t.Root,name)};
        void Configure(string model,string key)
        {
            t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",baseURL=endpoint.Base+"v1",
                models=new object[]{new {id=model}}}},true);
            t.Call("provider",new {action="key",route="acme",secret=key},true);
            t.Call("provider",new {action="default",provider="acme",model},true);
        }
        JsonElement Directory()=>t.Call("providers",new {},true);
        string KeyOf()=>Directory().GetProperty("providers")[0].GetProperty("key").GetString()!;

        DeskBinding first=Signed("first"),second=Signed("second"),third=Signed("third"),fourth=Signed("fourth");
        t.Desk=Open(first);
        Configure("old","key-of-first");
        await t.Desk.DisposeAsync();
        t.Desk=Open(second);
        Configure("m1","key-of-second");
        await t.Desk.DisposeAsync();
        File.SetLastWriteTimeUtc(Path.Combine(Folder(first.Store),"providers.json"),DateTime.UtcNow.AddHours(-1));
        var origin=ProviderHub.Place(second.Identity,Folder(second.Store),"acme");

        var shared=Path.Combine(t.Root,"model-providers-v1");
        DeskBinding Bundled(DeskBinding app,params DeskBinding[] earlier)=>app with
            {Providers=new(shared,[new(app.Identity,app.Store),..earlier.Select(e=>new EarlierStore(e.Identity,e.Store))])};
        t.Desk=Open(Bundled(third,first,second));
        Assert.Equal("acme/m1",Directory().GetProperty("default").GetProperty("id").GetString());
        Assert.Equal("saved",KeyOf());
        Assert.Equal(0,device[origin].Reads);

        if (then=="replace") t.Call("provider",new {action="key",route="acme",secret="key-of-third"},true);
        if (then=="clear") t.Call("provider",new {action="clearKey",route="acme"},true);
        if (then=="remove") t.Call("provider",new {action="remove",route="acme"},true);
        await t.Desk.DisposeAsync();

        // The next signature no longer looks at older partitions, whatever they hold.
        t.Desk=Open(Bundled(fourth,first,second,third));
        var kept=Record.Exception(()=>(object)At(origin).Resolve());
        if (then=="use") Assert.Null(kept); else Assert.Equal("NO_CREDENTIAL",Assert.IsType<DeskError>(kept).Code);
        if (then=="remove") { Assert.Empty(Directory().GetProperty("providers").EnumerateArray()); return; }
        if (then=="clear") { Assert.NotEqual("saved",KeyOf()); return; }
        Assert.Equal("saved",KeyOf());
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Send("你好");
        Assert.Contains("来自提供方",(await t.Wait()).GetRawText());
        Assert.All(endpoint.Seen.Where(x=>x.Path=="/v1/chat/completions"),
            x=>Assert.Equal(then=="use" ? "Bearer key-of-second" : "Bearer key-of-third",x.Auth));
        // No key value was written into the profile on the way.
        foreach (var file in System.IO.Directory.EnumerateFiles(t.Root,"*",SearchOption.AllDirectories)
            .Where(f=>Path.GetFileName(f)!="writer.lock"))
            Assert.DoesNotContain("key-of-",File.ReadAllText(file));
    }

    // R-8. A damaged file is reported. An older file never quietly picks another destination in its place.
    [Fact]
    public async Task R8_ADamagedLatestFileIsReportedInsteadOfAnOlderOne()
    {
        await using var t=new TestSession();
        await t.Desk.DisposeAsync();
        DeskBinding Signed(string name)=>t.App with {Identity="desk@"+name,Store=Path.Combine(t.Root,name)};
        AgentDesk Open(DeskBinding app)=>new(app,[new PracticeModel()],
            directory:new ProviderHub(app,_=>new FixtureSecret(),earlierSecrets:_=>new FixtureSecret()));
        DeskBinding older=Signed("older"),latest=Signed("latest");
        foreach (var app in new[]{older,latest})
        {
            t.Desk=Open(app);
            t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",
                baseURL="https://"+app.Identity["desk@".Length..]+".example/v1"}},true);
            await t.Desk.DisposeAsync();
        }
        string Of(DeskBinding app)=>Path.Combine(app.Store,"connection","providers.json");
        File.SetLastWriteTimeUtc(Of(older),DateTime.UtcNow.AddHours(-1));
        File.WriteAllText(Of(latest),"{");
        t.Desk=Open(Signed("next") with {Providers=new(Path.Combine(t.Root,"shared"),
            [new(older.Identity,older.Store),new(latest.Identity,latest.Store)])});
        var now=t.Call("providers",new {},true);
        Assert.Empty(now.GetProperty("providers").EnumerateArray());
        Assert.False(string.IsNullOrEmpty(now.GetProperty("issue").GetString()));
    }

    [Fact]
    public async Task InFlightTaskIsCancelledOnProviderKeyChangeAndCustomHeadersDoNotDuplicate()
    {
        await using var endpoint=new Endpoint(pauseChat:true);
        await using var t=new TestSession();
        var secrets=new ConcurrentDictionary<string,FixtureSecret>();
        await t.Desk.DisposeAsync();
        var hub=new ProviderHub(t.App,route=>secrets.GetOrAdd(route,_=>new FixtureSecret()));
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:hub);

        // Verify custom User-Agent and anthropic-version headers override defaults without duplication.
        t.Call("provider",new {action="save",route="msg",profile=new {kind="openai-compatible",api=Protocols.Messages,
            baseURL=endpoint.Base+"v1",
            headers=new Dictionary<string,string>{["User-Agent"]="CustomAgent/1.0",["anthropic-version"]="2024-01-01"},
            models=new object[]{new {id="m1"}}}},true);
        t.Route("msg/m1",[],true);
        t.Send("检查头");
        var msgDone=await t.Wait();
        Assert.Contains("来自消息协议",msgDone.GetRawText());
        var sentMsg=Assert.Single(endpoint.Seen,x=>x.Path=="/v1/messages");
        Assert.Equal("CustomAgent/1.0",sentMsg.UserAgent);
        Assert.Equal("2024-01-01",sentMsg.AnthropicVersion);

        // Now start a paused chat task and clear the provider's key mid-flight: the task must stop immediately (R-8).
        t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",baseURL=endpoint.Base+"v1",
            models=new object[]{new {id="m1"}}}},true);
        t.Call("provider",new {action="key",route="acme",secret="k1"},true);
        t.Route("acme/m1",[],true);
        t.Send("正在运行");
        await endpoint.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        t.Call("provider",new {action="clearKey",route="acme"},true);
        endpoint.Hold.TrySetResult(true);
        var stopped=await t.Wait();
        Assert.Equal("stopped",stopped.GetProperty("phase").GetString());
        Assert.False(stopped.GetProperty("authorized").GetBoolean());
    }

    [Theory]
    [InlineData("opencode-go",null,true)]
    [InlineData("mine","https://opencode.ai/zen/go/v1",true)]
    [InlineData("mine","https://opencode.ai/inference/go/openai/v1",true)]
    [InlineData("opencode",null,false)]
    [InlineData("mine","https://opencode.ai/zen/v1",false)]
    [InlineData("mine","https://opencode.ai.example/zen/go/v1",false)]
    [InlineData("openrouter",null,false)]
    public void R8_OnlyOpenCodeGoGetsAConversationId(string route,string? url,bool expected)
    {
        object profile=url==null ? new {} : new {kind="openai-compatible",baseURL=url};
        var s=Settings(new {version=1,providers=new Dictionary<string,object> {[route]=profile}});
        Assert.Equal(expected,s.Profiles[route].NeedsConversationId);
    }

    // R-8 / S-14. Every inference to OpenCode Go carries one opaque id per conversation, on both wires.
    [Theory]
    [InlineData(Protocols.Chat,"/v1/chat/completions")]
    [InlineData(Protocols.Messages,"/v1/messages")]
    public async Task R8_OpenCodeGoConversationIdIsStableAcrossRestartAndDiffersPerConversation(string api,string path)
    {
        await using var endpoint=new Endpoint {RequireSession=true};
        await using var t=new TestSession();
        var secrets=new ConcurrentDictionary<string,FixtureSecret>();
        async Task Restart()
        {
            await t.Desk.DisposeAsync();
            t.Desk=new AgentDesk(t.App,[new PracticeModel()],
                directory:new ProviderHub(t.App,route=>secrets.GetOrAdd(route,_=>new FixtureSecret())));
        }
        async Task Ask(string text)
        {
            t.Route("opencode-go/m1",[],true);
            t.Send(text);
            Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        }
        await Restart();
        t.Call("provider",new {action="save",route="opencode-go",profile=new {api,baseURL=endpoint.Base+"v1",
            models=new object[]{new {id="m1"}}}},true);
        t.Call("provider",new {action="key",route="opencode-go",secret="local-only-key"},true);
        await Ask("第一句");
        await Ask("第二句");
        await Restart();
        await Ask("重启之后");
        var first=t.Id;
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id,tutorial=true});
        await Ask("另一段对话");

        var sent=endpoint.Seen.Where(x=>x.Path==path).Select(x=>x.Session).ToArray();
        Assert.Equal(4,sent.Length);
        Assert.Single(sent.Take(3).Distinct());
        Assert.NotEqual(sent[0],sent[3]);
        Assert.All(sent,id=>Assert.Matches("^[0-9a-f]{64}$",id!));
        Assert.DoesNotContain(sent,id=>id!.Contains(first) || id.Contains(t.Id));
    }

    // Negative control: another provider gets no id, and a 400 ends the task as a refusal by the service.
    [Fact]
    public async Task R8_OtherProvidersGetNoConversationIdAndARefusalKeepsItsCode()
    {
        await using var endpoint=new Endpoint {RequireSession=true};
        await using var t=new TestSession();
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        t.Call("provider",new {action="save",route="acme",profile=new {kind="openai-compatible",baseURL=endpoint.Base+"v1",
            models=new object[]{new {id="m1"}}}},true);
        t.Route("acme/m1",[],true);
        t.Send("你好");
        Assert.Equal("failed",(await t.Wait()).GetProperty("phase").GetString());
        Assert.Null(Assert.Single(endpoint.Seen).Session);
        Assert.Equal("MODEL_ERROR",Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
    }

    // D-87. Token estimation avoids 5x CJK bloat, "off" effort never upgrades, and thinkingFormat keeps efforts.
    [Fact]
    public void D87_TokenEstimationAndReasoningEffortDefaults()
    {
        var chinese=new string('中',1000);
        var turn=Ask(chinese);
        var payload=Wire.Utf8.GetBytes("{\"content\":\""+chinese+"\"}");
        var upper=GoModel.UpperBound(payload,turn);
        var est=GoModel.EstimateTokens(payload,turn);
        Assert.True(upper>=3000);
        Assert.InRange(est,1500,2000);
        Assert.Null(ModelGroup.Nearest("off",["low","high"]));
        Assert.Equal("off",ModelGroup.Nearest("off",["off","high"]));

        var s=Settings(new {version=1,providers=new Dictionary<string,object>
        {
            ["ds"]=new {kind="openai-compatible",baseURL="https://ds.example/v1",
                compat=new {supportsReasoningEffort=false,thinkingFormat="deepseek"},
                models=new object[]{new {id="r1",reasoningEfforts=new[]{"off","high"},defaultReasoningEffort="high"}}}
        }});
        var m=ModelCatalog.Resolve(s.Profiles["ds"],"r1")!;
        Assert.Equal(["off","high"],m.ReasoningEfforts);
    }

    // D-87. ChatCompletionsWire outputs unescaped UTF-8, replays empty reasoning_content for DeepSeek,
    // and tolerates null errors, omitted tool_calls index, empty finish_reason, empty arguments, float usage, and EOF frames.
    [Fact]
    public async Task D87_ChatCompletionsWireEdgeCasesAndDeepSeekReasoning()
    {
        var s=Settings(new {version=1,providers=new Dictionary<string,object>
        {
            ["ds"]=new {kind="openai-compatible",baseURL="https://ds.example/v1",compat=new {thinkingFormat="deepseek"},
                models=new object[]{new {id="chat",reasoningEfforts=new[]{"off","high"},defaultReasoningEffort="high"}}}
        }});
        var call=new ToolCall("c1",Contracts.Read,"{\"materialId\":\"材料\"}");
        var turn=Ask("中文问题",tools:[Contracts.Read]) with
        {
            Messages=[new("system","规则"),new("user","中文问题"),new("assistant","",[call],PrivateReasoning:null),
                new("tool","结果",Correlation:"c1")]
        };
        var raw=Wire.Utf8.GetString(ChatCompletionsWire.Serialize(Call(s,"ds","chat"),turn));
        Assert.Contains("中文问题",raw);
        Assert.DoesNotContain("\\u4e2d",raw);
        using var doc=JsonDocument.Parse(raw);
        Assert.Equal("",doc.RootElement.GetProperty("messages")[2].GetProperty("reasoning_content").GetString());

        var frames=
            Data(new {error=(object?)null,choices=new[]{new {index=0,delta=new {tool_calls=new object[]{
                new {index=0,id="c1",type="function",function=new {name=Contracts.Read,arguments=""}}}},finish_reason=""}}})+
            Data(new {choices=new[]{new {index=0,delta=new {tool_calls=new object[]{
                new {function=new {arguments=""}}}},finish_reason="tool_calls"}}})+
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12.0,\"completion_tokens\":3.0}}";
        var reply=await ChatCompletionsWire.ReadAsync(Body(frames),_=>{},default);
        var tc=Assert.Single(reply.Calls);
        Assert.Equal("{}",tc.Arguments);
        Assert.Equal(new Usage(12,3),reply.Usage);
    }

    // D-87. AnthropicMessagesWire bridges leading-assistant and checkpoint-before-thinking messages,
    // outputs unescaped UTF-8, and accepts null text deltas, inline tool_use input, end_turn+tool_use, and float usage.
    [Fact]
    public async Task D87_AnthropicMessagesWireBridgesAndStreamEdgeCases()
    {
        var s=Settings(new {version=1,providers=new {deepseek=new {}}});
        var thinking=JsonSerializer.Serialize(new[]{new {type="thinking",thinking="先想",signature="sig1"}},TestWire.Json);
        var call=new ToolCall("t1",Contracts.Read,"{\"materialId\":\"m1\"}");
        var turn=Ask("问题",tools:[Contracts.Read]) with
        {
            Messages=[
                new("system","系统规则"),
                new("assistant","上文压缩摘要"),
                new("assistant","检查点进度"),
                new("assistant","",[call],PrivateReasoning:thinking),
                new("tool","已读结果",Correlation:"t1")
            ]
        };
        var raw=Wire.Utf8.GetString(AnthropicMessagesWire.Serialize(Call(s,"deepseek","deepseek-flash"),turn));
        Assert.Contains("系统规则",raw);
        Assert.DoesNotContain("\\u7cfb",raw);
        using var doc=JsonDocument.Parse(raw);
        var msgs=doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("user",msgs[0].GetProperty("role").GetString());
        // Strict role alternation and thinking block remains first in its assistant message.
        for (int i=1;i<msgs.Length;i++)
            Assert.NotEqual(msgs[i-1].GetProperty("role").GetString(),msgs[i].GetProperty("role").GetString());
        var thinkingMsg=msgs.Single(m=>m.GetProperty("role").GetString()=="assistant" &&
            m.GetProperty("content").ValueKind==JsonValueKind.Array &&
            m.GetProperty("content").EnumerateArray().Any(b=>b.GetProperty("type").GetString()=="thinking"));
        Assert.Equal("thinking",thinkingMsg.GetProperty("content")[0].GetProperty("type").GetString());

        var frames=
            Event("message_start",new {type="message_start",message=new {usage=new {input_tokens=15.0,output_tokens=1.0}}})+
            Event("content_block_start",new {type="content_block_start",index=0,content_block=new {type="text",text=(string?)null}})+
            Event("content_block_delta",new {type="content_block_delta",index=0,delta=new {type="text_delta",text=(string?)null}})+
            Event("content_block_stop",new {type="content_block_stop",index=0})+
            Event("content_block_start",new {type="content_block_start",index=1,content_block=new {type="tool_use",id="t2",name=Contracts.Read,input=new {materialId="inline"}}})+
            Event("content_block_stop",new {type="content_block_stop",index=1})+
            Event("message_delta",new {type="message_delta",delta=new {stop_reason="end_turn"},usage=new {output_tokens=9.0}})+
            Event("message_stop",new {type="message_stop"});
        var reply=await AnthropicMessagesWire.ReadAsync(Body(frames),_=>{},default);
        Assert.Equal(new Usage(15,9),reply.Usage);
        var tc=Assert.Single(reply.Calls);
        Assert.Equal("t2",tc.Id);
        Assert.Contains("inline",tc.Arguments);
    }

    // D-87. Without an index, a repeated id continues its own call and a new id opens the next one.
    [Fact]
    public async Task D87_FragmentsWithoutAnIndexStayWithTheirOwnCall()
    {
        string Part(string? id,string? name,string arguments,string? finish=null)=>Data(new {choices=new[]{new {index=0,
            delta=new {tool_calls=new object[]{new {id,function=new {name,arguments}}}},finish_reason=finish}}});
        var reply=await ChatCompletionsWire.ReadAsync(Body(Part("a","first","{\"x\":")+Part("a",null,"1}")+
            Part("b","second","{\"y\":")+Part(null,null,"2}","tool_calls")+"data: [DONE]\n\n"),_=>{},default);
        Assert.Equal([new ToolCall("a","first","{\"x\":1}"),new ToolCall("b","second","{\"y\":2}")],reply.Calls);
    }

    // D-87, R-9. Hidden reasoning and tool fragments are output too. A stream lost after them is not sent again by itself.
    [Fact]
    public async Task D87_HiddenOutputCountsAsGenerated()
    {
        async Task<int> Chat(object delta)
        {
            var count=0;
            await ChatCompletionsWire.ReadAsync(Body(Data(new {choices=new[]{new {index=0,delta,finish_reason=(string?)null}}})+
                Data(new {choices=new[]{new {index=0,delta=new {content="完"},finish_reason="stop"}}})+"data: [DONE]\n\n"),
                _=>{},default,()=>count++);
            return count;
        }
        Assert.Equal(1,await Chat(new {role="assistant",content=""}));
        Assert.Equal(2,await Chat(new {reasoning_content="先想"}));

        var blocks=0;
        await Assert.ThrowsAsync<ModelError>(()=>AnthropicMessagesWire.ReadAsync(Body(
            Event("message_start",new {type="message_start",message=new {usage=new {input_tokens=1,output_tokens=0}}})+
            Event("content_block_start",new {type="content_block_start",index=0,content_block=new {type="thinking",thinking=""}})),
            _=>{},default,()=>blocks++));
        Assert.Equal(1,blocks);
    }
}
