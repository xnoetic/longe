using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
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

    private static Stream Body(string text)=>new MemoryStream(Wire.Utf8.GetBytes(text));
    private static string Data(object o)=>"data: "+Wire.Text(o)+"\n\n";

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
        Assert.Equal("policy",root.GetProperty("system").GetString());
        Assert.Equal("enabled",root.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("high",root.GetProperty("output_config").GetProperty("effort").GetString());
        var assistant=root.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal("thinking",assistant[0].GetProperty("type").GetString());
        Assert.Equal("sig",assistant[0].GetProperty("signature").GetString());
        Assert.Equal("m",assistant[1].GetProperty("input").GetProperty("materialId").GetString());
        Assert.Equal("tool_result",root.GetProperty("messages")[2].GetProperty("content")[0].GetProperty("type").GetString());
    }

    private sealed class Endpoint : IAsyncDisposable
    {
        private readonly HttpListener server=new();
        private readonly Task loop;
        internal readonly Uri Base;
        internal readonly ConcurrentQueue<(string Path,string? Auth,string Body)> Seen=new();
        internal Endpoint()
        {
            using var port=new TcpListener(IPAddress.Loopback,0);
            port.Start();
            Base=new Uri($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/");
            port.Stop();
            server.Prefixes.Add(Base.ToString());
            server.Start();
            loop=Task.Run(async ()=>
            {
                try
                {
                    while (server.IsListening)
                    {
                        var context=await server.GetContextAsync();
                        using var reply=context.Response;
                        using var reader=new StreamReader(context.Request.InputStream);
                        var body=await reader.ReadToEndAsync();
                        var path=context.Request.Url!.AbsolutePath;
                        Seen.Enqueue((path,context.Request.Headers["Authorization"],body));
                        var output="";
                        if (path=="/v1/models") { reply.ContentType="application/json"; output=Wire.Text(new {data=new[]{new {id="m1"},new {id="m2"}}}); }
                        else if (path=="/v1/chat/completions")
                        {
                            reply.ContentType="text/event-stream";
                            output=Data(new {choices=new[]{new {index=0,delta=new {content="来自提供方"},finish_reason="stop"}}})+
                                Data(new {choices=Array.Empty<object>(),usage=new {prompt_tokens=50,completion_tokens=5}})+"data: [DONE]\n\n";
                        }
                        else reply.StatusCode=404;
                        var bytes=Wire.Utf8.GetBytes(output);
                        reply.ContentLength64=bytes.Length;
                        await reply.OutputStream.WriteAsync(bytes);
                    }
                }
                catch (Exception ex) when (!server.IsListening && ex is HttpListenerException or ObjectDisposedException) { }
            });
        }
        public async ValueTask DisposeAsync()
        {
            server.Stop();
            server.Close();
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
        t.Call("provider",new {action="models",route="acme",models=new[]{"m1"}},true);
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
}
