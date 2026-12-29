using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-114, #304, R-10, R-25. Per-model single-side image dimension limits, pre-send refusal
// without mutating stored bytes, model switch & fork historical degradation, smart routing,
// and token estimation consistency.
public sealed class ImageDimensionLimitTests
{
    private static byte[] Png(int width,int height)=>AttachmentTests.Png(width,height);

    private static JsonElement Attach(TestSession t,string name,byte[] data,string type="image/png",string? id=null,string? session=null)
    {
        id??=Wire.Id();
        var sid=session ?? t.Id;
        var version=t.Call("snapshot",new {session=sid}).GetProperty("draftVersion").GetInt64();
        JsonElement result=default;
        for (int at=0;at<Math.Max(1,data.Length);at+=Attachments.Chunk)
            result=t.Call("attach",new {session=sid,id,version,name,type,size=data.Length,offset=at,
                data=Convert.ToBase64String(data.AsSpan(at,Math.Min(Attachments.Chunk,data.Length-at)))});
        return result;
    }

    private static JsonElement[] Draft(TestSession t,string? session=null)=>
        t.Call("snapshot",new {session=session ?? t.Id}).GetProperty("attachments").EnumerateArray().ToArray();

    private static Submission Request(TestSession t,string text,string? session=null)
    {
        var sid=session ?? t.Id;
        var snap=t.Call("snapshot",new {session=sid});
        if (snap.GetProperty("draft").GetString()!=text)
            t.Call("draft",new {session=sid,version=snap.GetProperty("draftVersion").GetInt64(),text});
        snap=t.Call("snapshot",new {session=sid});
        var ids=snap.GetProperty("attachments").EnumerateArray().Select(a=>a.GetProperty("id").GetString()!).ToArray();
        return new(sid,Wire.Id(),snap.GetProperty("seq").GetInt64(),snap.GetProperty("draftVersion").GetInt64(),
            snap.GetProperty("revision").GetString()!,snap.GetProperty("model").GetString()!,text,
            Attachments:ids.Length==0 ? null : ids);
    }

    private static async Task SendAsync(TestSession t,string text,string? session=null)
    {
        var sid=session ?? t.Id;
        var res=t.Call("submit",Request(t,text,sid));
        Assert.Equal("accepted",res.GetProperty("state").GetString());
        var prev=t.Id;
        t.Id=sid;
        try { Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString()); }
        finally { t.Id=prev; }
    }

    private static void RouteAll(TestSession t,string model,string? session=null)
    {
        var sid=session ?? t.Id;
        var seq=t.Call("snapshot",new {session=sid}).GetProperty("seq").GetInt64();
        t.Call("route",new {session=sid,expected=seq,model,references=Array.Empty<long>(),external=true,all=true},true);
    }

    private sealed class WireEndpoint : IAsyncDisposable
    {
        private readonly HttpListener server;
        private readonly Task loop;
        internal readonly Uri Base;
        internal readonly ConcurrentQueue<(string Path,string Body)> Seen=new();
        internal int Status=200;
        internal string ReplyText;
        private volatile bool closing;

        internal WireEndpoint(string replyText="收到")
        {
            ReplyText=replyText;
            (server,Base)=LoopbackHttpFixture.Start();
            loop=Task.Run(async ()=>
            {
                try
                {
                    while (!closing && server.IsListening)
                    {
                        var ctx=await server.GetContextAsync();
                        using var res=ctx.Response;
                        using var reader=new StreamReader(ctx.Request.InputStream);
                        var body=await reader.ReadToEndAsync();
                        var path=ctx.Request.Url!.AbsolutePath;
                        Seen.Enqueue((path,body));
                        res.StatusCode=Status;
                        if (Status!=200) continue;
                        res.ContentType="text/event-stream";
                        string output;
                        if (path.EndsWith("/messages",StringComparison.Ordinal))
                        {
                            output=
                                "event: message_start\ndata: "+TestWire.Text(new {type="message_start",message=new {usage=new {input_tokens=20,output_tokens=1}}})+"\n\n"+
                                "event: content_block_start\ndata: "+TestWire.Text(new {type="content_block_start",index=0,content_block=new {type="text",text=ReplyText}})+"\n\n"+
                                "event: content_block_stop\ndata: "+TestWire.Text(new {type="content_block_stop",index=0})+"\n\n"+
                                "event: message_delta\ndata: "+TestWire.Text(new {type="message_delta",delta=new {stop_reason="end_turn"},usage=new {output_tokens=5}})+"\n\n"+
                                "event: message_stop\ndata: "+TestWire.Text(new {type="message_stop"})+"\n\n";
                        }
                        else
                        {
                            output=
                                "data: "+TestWire.Text(new {choices=new[]{new {index=0,delta=new {content=ReplyText},finish_reason="stop"}}})+"\n\n"+
                                "data: "+TestWire.Text(new {choices=Array.Empty<object>(),usage=new {prompt_tokens=20,completion_tokens=5}})+"\n\n"+
                                "data: [DONE]\n\n";
                        }
                        var bytes=Wire.Utf8.GetBytes(output);
                        res.ContentLength64=bytes.Length;
                        await res.OutputStream.WriteAsync(bytes);
                    }
                }
                catch (Exception ex) when (closing && ex is HttpListenerException or ObjectDisposedException or IOException) { }
            });
        }

        public async ValueTask DisposeAsync()
        {
            closing=true;
            try { server.Close(); } catch (HttpListenerException) { }
            await loop;
        }
    }

    private static async Task<TestSession> CreateHubSession()
    {
        var t=new TestSession();
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        return t;
    }

    [Fact]
    public void D114_CatalogDefaultsPrecedencePersistenceAndValidation()
    {
        var raw=JsonSerializer.SerializeToUtf8Bytes(new
        {
            version=2,
            providers=new Dictionary<string,object>
            {
                ["anthropic"]=new {},
                ["openai"]=new {},
                ["google-gemini-api"]=new {},
                ["deepseek"]=new {},
                ["custom-default"]=new
                {
                    kind="openai-compatible",
                    baseURL="https://compat.example.com/v1",
                    models=new object[]{new {id="plain-vision",input=new[]{"text","image"}}}
                },
                ["custom-override"]=new
                {
                    kind="openai-compatible",
                    baseURL="https://override.example.com/v1",
                    defaultMaxImageDimension=4096,
                    models=new object[]
                    {
                        new {id="inherit-route",input=new[]{"text","image"}},
                        new {id="model-tight",input=new[]{"text","image"},maxImageDimension=64},
                        new {id="model-max",input=new[]{"text","image"},maxImageDimension=8192}
                    }
                },
                ["anthropic-custom"]=new
                {
                    kind="anthropic",
                    baseURL="https://anthropic.example.com",
                    models=new object[]{new {id="claude-custom",input=new[]{"text","image"}}}
                }
            }
        });
        var parsed=ProviderSettings.Parse(raw);

        // Built-in catalogues and template defaults (D-114).
        var anthropic=parsed.Profiles["anthropic"];
        var claude=ModelCatalog.Resolve(anthropic,"claude-sonnet-4-5")!;
        Assert.Equal(8000,claude.MaxImageDimension);
        Assert.Equal(8000,ModelCatalog.EffectiveMaxImageDimension(anthropic,claude));
        Assert.All(ModelCatalog.CatalogFor(ProviderKind.Anthropic)!,m=>Assert.Equal(8000,m.MaxImageDimension));

        var openai=parsed.Profiles["openai"];
        var gpt4o=ModelCatalog.Resolve(openai,"gpt-4o")!;
        Assert.Equal(2048,gpt4o.MaxImageDimension);
        Assert.Equal(2048,ModelCatalog.EffectiveMaxImageDimension(openai,gpt4o));
        Assert.All(ModelCatalog.CatalogFor(ProviderKind.OpenAi)!,m=>Assert.Equal(2048,m.MaxImageDimension));

        var gemini=parsed.Profiles["google-gemini-api"];
        Assert.Equal(3072,ProviderTemplates.Find("google-gemini-api")!.DefaultMaxImageDimension);
        var geminiModel=ModelCatalog.CatalogFor(gemini).First(m=>m.InputModalities.Contains("image"));
        Assert.Equal(3072,ModelCatalog.EffectiveMaxImageDimension(gemini,geminiModel));

        // Conservative default 2048 for undeclared providers/models.
        var ds=parsed.Profiles["deepseek"];
        Assert.Equal(2048,ModelCatalog.EffectiveMaxImageDimension(ds,ModelCatalog.Resolve(ds,"deepseek-flash")!));
        var compat=parsed.Profiles["custom-default"];
        Assert.Equal(2048,ModelCatalog.EffectiveMaxImageDimension(compat,ModelCatalog.Resolve(compat,"plain-vision")!));

        // Kind fallback when custom model omits maxImageDimension on Anthropic kind.
        var anthCustom=parsed.Profiles["anthropic-custom"];
        Assert.Equal(8000,ModelCatalog.EffectiveMaxImageDimension(anthCustom,ModelCatalog.Resolve(anthCustom,"claude-custom")!));

        // Priority: model.MaxImageDimension > profile.DefaultMaxImageDimension > template/kind > 2048.
        var ov=parsed.Profiles["custom-override"];
        Assert.Equal(4096,ov.DefaultMaxImageDimension);
        Assert.Equal(4096,ModelCatalog.EffectiveMaxImageDimension(ov,ModelCatalog.Resolve(ov,"inherit-route")!));
        Assert.Equal(64,ModelCatalog.EffectiveMaxImageDimension(ov,ModelCatalog.Resolve(ov,"model-tight")!));
        Assert.Equal(8192,ModelCatalog.EffectiveMaxImageDimension(ov,ModelCatalog.Resolve(ov,"model-max")!));

        // Persistence round-trip via Serialize().
        var roundTrip=ProviderSettings.Parse(parsed.Serialize());
        var rtOv=roundTrip.Profiles["custom-override"];
        Assert.Equal(4096,rtOv.DefaultMaxImageDimension);
        Assert.Equal(64,ModelCatalog.Resolve(rtOv,"model-tight")!.MaxImageDimension);
        Assert.Equal(8192,ModelCatalog.Resolve(rtOv,"model-max")!.MaxImageDimension);
    }

    [Theory]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"defaultMaxImageDimension\":63}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"defaultMaxImageDimension\":0}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"defaultMaxImageDimension\":-100}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"defaultMaxImageDimension\":8193}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"defaultMaxImageDimension\":2048.5}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"defaultMaxImageDimension\":\"2048\"}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"defaultMaxImageDimension\":null}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"models\":[{\"id\":\"m\",\"maxImageDimension\":63}]}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"models\":[{\"id\":\"m\",\"maxImageDimension\":8193}]}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"models\":[{\"id\":\"m\",\"maxImageDimension\":1024.25}]}")]
    [InlineData("{\"kind\":\"openai-compatible\",\"baseURL\":\"https://a.example/v1\",\"models\":[{\"id\":\"m\",\"maxImageDimension\":\"4096\"}]}")]
    public void D114_InvalidImageDimensionSettingsAreRejected(string profileJson)
    {
        var doc=$"{{\"version\":2,\"providers\":{{\"acme\":{profileJson}}}}}";
        Assert.Throws<ProviderSettingsException>(()=>ProviderSettings.Parse(Wire.Utf8.GetBytes(doc)));
    }

    [Fact]
    public async Task D114_DescribeAndModelsActionPreserveMaxImageDimension()
    {
        await using var t=await CreateHubSession();
        t.Call("provider",new
        {
            action="save",route="acme",
            profile=new
            {
                kind="openai-compatible",baseURL="https://acme.example/v1",defaultMaxImageDimension=3072,
                models=new object[]
                {
                    new {id="m1",input=new[]{"text","image"},maxImageDimension=4096},
                    new {id="m2",input=new[]{"text","image"}}
                }
            }
        },true);
        var described=t.Call("providers",new {},true);
        var acme=described.GetProperty("providers").EnumerateArray().Single(p=>p.GetProperty("route").GetString()=="acme");
        Assert.Equal(3072,acme.GetProperty("defaultMaxImageDimension").GetInt32());
        var models=acme.GetProperty("models").EnumerateArray().ToDictionary(m=>m.GetProperty("model").GetString()!,m=>m.GetProperty("maxImageDimension").GetInt32());
        Assert.Equal(4096,models["m1"]);
        Assert.Equal(3072,models["m2"]);

        // Updating model list via action="models" retains custom maxImageDimension on kept models.
        t.Call("provider",new {action="models",route="acme",models=new[]{"m1","m2"}},true);
        var after=t.Call("providers",new {},true).GetProperty("providers").EnumerateArray().Single(p=>p.GetProperty("route").GetString()=="acme");
        var afterModels=after.GetProperty("models").EnumerateArray().ToDictionary(m=>m.GetProperty("model").GetString()!,m=>m.GetProperty("maxImageDimension").GetInt32());
        Assert.Equal(4096,afterModels["m1"]);
        Assert.Equal(3072,afterModels["m2"]);

        // Invalid setting via ProviderHub returns SETTINGS error code.
        Assert.Equal("SETTINGS",Assert.Throws<DeskError>(()=>t.Call("provider",new
        {
            action="save",route="bad",
            profile=new {kind="openai-compatible",baseURL="https://bad.example/v1",defaultMaxImageDimension=9000}
        },true)).Code);
    }

    [Fact]
    public async Task D114_PreSendRefusalPreservesDraftAndOriginalBytesThenSucceedsAfterModelSwitchAndDegradesHistory()
    {
        await using var openaiEp=new WireEndpoint("来自 OpenAI");
        await using var anthropicEp=new WireEndpoint("来自 Anthropic");
        await using var t=await CreateHubSession();

        // Configure OpenAI-like (default 2048 px) and Anthropic (built-in 8000 px) on loopback endpoints.
        t.Call("provider",new
        {
            action="save",route="openai",
            profile=new {kind="openai",api=Protocols.Chat,baseURL=openaiEp.Base+"v1"}
        },true);
        t.Call("provider",new
        {
            action="save",route="anthropic",
            profile=new {kind="anthropic",api=Protocols.Messages,baseURL=anthropicEp.Base+"v1"}
        },true);

        // Route to openai/gpt-4o (limit 2048 px) and attach a 3000x400 panorama PNG (1.2M px < 4M MaxPixels).
        t.Route("openai/gpt-4o",[],true);
        var widePng=Png(3000,400);
        var expectedHash=Wire.Hash(widePng);
        var attachResp=Attach(t,"wide.png",widePng);
        var stampId=attachResp.GetProperty("attachments")[0].GetProperty("id").GetString()!;
        Assert.Equal(3000,attachResp.GetProperty("attachmentDimensions").GetProperty(stampId).GetProperty("width").GetInt32());
        Assert.Equal(400,attachResp.GetProperty("attachmentDimensions").GetProperty(stampId).GetProperty("height").GetInt32());

        var snap=t.Snapshot();
        Assert.Equal(2048,snap.GetProperty("maxImageDimension").GetInt32());
        Assert.Equal(3000,snap.GetProperty("attachmentDimensions").GetProperty(stampId).GetProperty("width").GetInt32());
        Assert.Equal(400,snap.GetProperty("attachmentDimensions").GetProperty(stampId).GetProperty("height").GetInt32());

        var storedPath=Path.Combine(t.Store,"attachments",stampId+".bin");
        var bytesBefore=File.ReadAllBytes(storedPath);
        Assert.Equal(expectedHash,Wire.Hash(bytesBefore));

        // 1) Pre-send refusal on 2048-px model: IMAGE_DIMENSION_LIMIT with filename, 3000×400, 2048 limit, model label, guidance.
        var err=Assert.Throws<DeskError>(()=>t.Call("submit",Request(t,"帮我看这张长图")));
        Assert.Equal("IMAGE_DIMENSION_LIMIT",err.Code);
        Assert.NotNull(err.Detail);
        Assert.Contains("wide.png",err.Detail);
        Assert.Contains("3000×400",err.Detail);
        Assert.Contains("2048",err.Detail);
        Assert.Contains("裁剪",err.Detail);
        Assert.DoesNotContain(t.Store,err.Detail);
        Assert.Empty(openaiEp.Seen);
        Assert.Empty(t.Notes("accepted"));
        Assert.Single(Draft(t));
        Assert.Equal("帮我看这张长图",t.Snapshot().GetProperty("draft").GetString());
        // Original bytes on disk must be 100% unchanged (zero decoding/resizing/mutation).
        var bytesAfterRefusal=File.ReadAllBytes(storedPath);
        Assert.Equal(bytesBefore,bytesAfterRefusal);
        Assert.Equal(expectedHash,Wire.Hash(bytesAfterRefusal));

        // 2) Switch same session to Anthropic (limit 8000 px): same 3000x400 image sends cleanly.
        RouteAll(t,"anthropic/claude-sonnet-4-5");
        Assert.Equal(8000,t.Snapshot().GetProperty("maxImageDimension").GetInt32());
        await SendAsync(t,"帮我看这张长图");
        var anthCall=Assert.Single(anthropicEp.Seen);
        Assert.Equal("/v1/messages",anthCall.Path);
        using (var doc=JsonDocument.Parse(anthCall.Body))
        {
            var userContent=doc.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToArray();
            var imageBlock=Assert.Single(userContent,b=>b.GetProperty("type").GetString()=="image");
            var sentBytes=Convert.FromBase64String(imageBlock.GetProperty("source").GetProperty("data").GetString()!);
            Assert.Equal(widePng,sentBytes);
        }
        var turn1Estimate=t.Notes("modelIntent").Last().GetProperty("options").GetProperty("estimatedInput").GetInt32();
        Assert.True(turn1Estimate>=Attachments.Tokens(widePng));

        // 3) Switch back to OpenAI (limit 2048 px) and send a new turn:
        //    historical 3000x400 image degrades to explicit placeholder with size & limit, not resent, zero image tokens, no error.
        RouteAll(t,"openai/gpt-4o");
        Assert.Equal(2048,t.Snapshot().GetProperty("maxImageDimension").GetInt32());
        await SendAsync(t,"基于刚才的结论继续");
        var oaiCall=Assert.Single(openaiEp.Seen);
        Assert.Equal("/v1/chat/completions",oaiCall.Path);
        Assert.DoesNotContain(Convert.ToBase64String(widePng)[..40],oaiCall.Body);
        Assert.DoesNotContain("image_url",oaiCall.Body);
        using (var doc=JsonDocument.Parse(oaiCall.Body))
        {
            var msgs=doc.RootElement.GetProperty("messages").EnumerateArray().Where(m=>m.GetProperty("role").GetString()=="user").ToArray();
            // S-12. The handoff preserves the historical host reading before the user's text.
            Assert.StartsWith("<longe-runtime",msgs[0].GetProperty("content").GetString());
            var firstUserText=msgs[1].GetProperty("content").GetString()!;
            Assert.Contains("wide.png",firstUserText);
            Assert.Contains("3000×400 px",firstUserText);
            Assert.Contains("2048 px",firstUserText);
        }
        var turn2Estimate=t.Notes("modelIntent").Last().GetProperty("options").GetProperty("estimatedInput").GetInt32();
        // Turn 2 carries more conversation text than Turn 1 (system + tools + Turn 1 + placeholder + Turn 2),
        // yet drops by ~1601 image tokens because the degraded 3000x400 image contributes zero image tokens.
        Assert.True(turn1Estimate-turn2Estimate>=1000,
            $"Degraded historical image must not contribute image tokens (turn1={turn1Estimate}, turn2={turn2Estimate}).");
        // Disk bytes still untouched.
        Assert.Equal(expectedHash,Wire.Hash(File.ReadAllBytes(storedPath)));
    }

    [Fact]
    public async Task D114_PortraitHeightExceedingLimitIsAlsoRefusedBeforeSend()
    {
        await using var ep=new WireEndpoint("ok");
        await using var t=await CreateHubSession();
        t.Call("provider",new
        {
            action="save",route="compat",
            profile=new
            {
                kind="openai-compatible",baseURL=ep.Base+"v1",
                models=new object[]{new {id="v",input=new[]{"text","image"}}}
            }
        },true);
        t.Route("compat/v",[],true);
        Attach(t,"tall.png",Png(400,3000));
        var err=Assert.Throws<DeskError>(()=>t.Call("submit",Request(t,"看竖图")));
        Assert.Equal("IMAGE_DIMENSION_LIMIT",err.Code);
        Assert.Contains("tall.png",err.Detail);
        Assert.Contains("400×3000",err.Detail);
        Assert.Contains("2048",err.Detail);
        Assert.Empty(ep.Seen);
    }

    [Fact]
    public async Task D114_ForkAndSwitchModelReChecksBothHistoryAndNewDraftImages()
    {
        await using var oaiEp=new WireEndpoint("来自 OpenAI");
        await using var anthEp=new WireEndpoint("来自 Anthropic");
        await using var t=await CreateHubSession();

        t.Call("provider",new {action="save",route="openai",profile=new {kind="openai",api=Protocols.Chat,baseURL=oaiEp.Base+"v1"}},true);
        t.Call("provider",new {action="save",route="anthropic",profile=new {kind="anthropic",api=Protocols.Messages,baseURL=anthEp.Base+"v1"}},true);

        // Send 3000x400 image on Anthropic in parent session.
        t.Route("anthropic/claude-sonnet-4-5",[],true);
        Attach(t,"diagram.png",Png(3000,400));
        await SendAsync(t,"分析这张架构图");

        // Fork to a child session and switch child to OpenAI (2048 px) carrying parent history.
        var child=Wire.Id();
        t.Call("fork",new {session=t.Id,expected=t.Seq,child});
        RouteAll(t,"openai/gpt-4o",child);

        // New text turn on child succeeds with historical oversize placeholder and zero image bytes.
        await SendAsync(t,"总结风险",child);
        var oaiCall=Assert.Single(oaiEp.Seen);
        Assert.DoesNotContain("image_url",oaiCall.Body);
        Assert.Contains("diagram.png",oaiCall.Body);
        Assert.Contains("3000×400 px",oaiCall.Body);
        Assert.Contains("2048 px",oaiCall.Body);

        // Attaching a new 3000x400 image on child while on OpenAI (2048 px) refuses pre-send.
        Attach(t,"child-wide.png",Png(3000,400),session:child);
        var err=Assert.Throws<DeskError>(()=>t.Call("submit",Request(t,"新长图",child)));
        Assert.Equal("IMAGE_DIMENSION_LIMIT",err.Code);
        Assert.Contains("child-wide.png",err.Detail);
        Assert.Single(oaiEp.Seen);

        // Switching child to Anthropic (8000 px) lets the draft send cleanly.
        RouteAll(t,"anthropic/claude-sonnet-4-5",child);
        await SendAsync(t,"新长图",child);
        Assert.Equal(2,anthEp.Seen.Count);
    }

    [Fact]
    public async Task D114_SmartRoutingPrefersHighLimitSourceFailsOverSafelyAndDegradesHistoricalImageOnLowerSource()
    {
        await using var smallEp=new WireEndpoint("来自 2048 源");
        await using var largeEp=new WireEndpoint("来自 8000 源");
        await using var largeBackupEp=new WireEndpoint("来自 8000 备用源");
        await using var t=await CreateHubSession();

        t.Call("provider",new
        {
            action="save",route="small",
            profile=new
            {
                kind="openai-compatible",baseURL=smallEp.Base+"v1",
                models=new object[]{new {id="m",input=new[]{"text","image"},maxImageDimension=2048}}
            }
        },true);
        t.Call("provider",new
        {
            action="save",route="large",
            profile=new
            {
                kind="openai-compatible",baseURL=largeEp.Base+"v1",
                models=new object[]{new {id="m",input=new[]{"text","image"},maxImageDimension=8000}}
            }
        },true);
        t.Call("provider",new
        {
            action="save",route="large2",
            profile=new
            {
                kind="openai-compatible",baseURL=largeBackupEp.Base+"v1",
                models=new object[]{new {id="m",input=new[]{"text","image"},maxImageDimension=8000}}
            }
        },true);

        // Strategy "order": small (2048) is listed first, large (8000) second.
        t.Call("provider",new
        {
            action="group",
            group=new
            {
                id="g1",name="看图路由",strategy="order",
                sources=new[]
                {
                    new {provider="small",model="m"},
                    new {provider="large",model="m"}
                }
            }
        },true);

        t.Route("group:g1",[],true);
        // GroupModel advertises the max dimension across available vision sources (8000).
        Assert.Equal(8000,t.Snapshot().GetProperty("maxImageDimension").GetInt32());

        // 1) Submitting a 3000x400 image skips small/m (2048) and routes directly to large/m (8000).
        var wide=Png(3000,400);
        Attach(t,"pano.png",wide);
        await SendAsync(t,"看这张全景");
        Assert.Empty(smallEp.Seen);
        var largeFirst=Assert.Single(largeEp.Seen);
        Assert.Contains("image_url",largeFirst.Body);

        // 2) Suspend large/m and send Turn 2 on the SAME group (so Turn 1's Files stay attached via same-route history!):
        //    Group picks small/m (2048); Materialize degrades Turn 1's 3000x400 image to placeholder with zero image tokens.
        t.Call("provider",new {action="suspend",route="large",enabled=false},true);
        // Re-confirm route (suspend revokes grant) or use rate-limit cooldown so same grant keeps Turn 1's Files!
        // Re-enable large, put it in cooldown via a separate failover test below; first verify same-grant cooldown!
        t.Call("provider",new {action="suspend",route="large",enabled=true},true);

        // Fresh session to verify same-grant Materialize degradation when group moves to small/m on Turn 2!
        var s2=Wire.Id();
        t.Call("create",new {session=s2});
        RouteAll(t,"group:g1",s2);
        Attach(t,"pano2.png",wide,session:s2);
        await SendAsync(t,"第一轮长图",s2);
        Assert.Equal(2,largeEp.Seen.Count);
        Assert.Empty(smallEp.Seen);

        // On Turn 2 (text-only), strategy "order" tries small/m (2048) first — same grant means Turn 1's pano2.png
        // enters Materialize as a historical (!current) image; Materialize degrades it cleanly instead of failing or sending!
        await SendAsync(t,"第二轮纯文本追问",s2);
        var smallTurn2=Assert.Single(smallEp.Seen);
        Assert.DoesNotContain("image_url",smallTurn2.Body);
        Assert.Contains("pano2.png",smallTurn2.Body);
        Assert.Contains("3000×400 px",smallTurn2.Body);
        Assert.Contains("2048 px",smallTurn2.Body);

        // 3) Failover check: group with [large(8000, 429), small(2048, 200), large2(8000, 200)] skips small on failover!
        largeEp.Status=429;
        t.Call("provider",new
        {
            action="group",
            group=new
            {
                id="gfail",name="容灾看图",strategy="order",
                sources=new[]
                {
                    new {provider="large",model="m"},
                    new {provider="small",model="m"},
                    new {provider="large2",model="m"}
                }
            }
        },true);
        var s3=Wire.Id();
        t.Call("create",new {session=s3});
        RouteAll(t,"group:gfail",s3);
        Attach(t,"failover.png",wide,session:s3);
        await SendAsync(t,"容灾测试",s3);
        Assert.Single(smallEp.Seen); // smallEp did NOT receive the 3000x400 failover request!
        Assert.Contains("image_url",Assert.Single(largeBackupEp.Seen).Body);

        // 4) Group where every source is capped at 2048 refuses 3000x400 pre-send with IMAGE_DIMENSION_LIMIT.
        t.Call("provider",new
        {
            action="group",
            group=new
            {
                id="gsmall",name="低上限路由",strategy="order",
                sources=new[]{new {provider="small",model="m"}}
            }
        },true);
        var s4=Wire.Id();
        t.Call("create",new {session=s4});
        RouteAll(t,"group:gsmall",s4);
        Assert.Equal(2048,t.Call("snapshot",new {session=s4}).GetProperty("maxImageDimension").GetInt32());
        Attach(t,"too-wide.png",wide,session:s4);
        var err=Assert.Throws<DeskError>(()=>t.Call("submit",Request(t,"发给低上限组",s4)));
        Assert.Equal("IMAGE_DIMENSION_LIMIT",err.Code);
        Assert.Contains("too-wide.png",err.Detail);
        Assert.Contains("3000×400",err.Detail);
        Assert.Contains("2048",err.Detail);
        Assert.Single(smallEp.Seen);
        Assert.Single(Draft(t,s4));
    }

    [Fact]
    public async Task D114_TokenEstimationMatchesActualSentImageDimensionsAndExcludesDegradedImages()
    {
        await using var t=await CreateHubSession();
        t.Call("provider",new
        {
            action="save",route="anth",
            profile=new
            {
                kind="anthropic",api=Protocols.Messages,baseURL="https://anth.example/v1",
                models=new object[]{new {id="claude",input=new[]{"text","image"},maxImageDimension=8000}}
            }
        },true);
        var hub=new ProviderHub(t.App,_=>new FixtureSecret());
        await using var _=hub;
        var model=(RouteModel)hub.Find("anth/claude")!;

        var smallImg=Png(640,480);     // 307,200 px -> floor 1372 tokens
        var wideImg=Png(3000,400);     // 1,200,000 px -> 1200000/750 + 1 = 1601 tokens
        var bigImg=Png(2000,2000);     // 4,000,000 px -> 4000000/750 + 1 = 5334 tokens
        Assert.Equal(1372,Attachments.Tokens(smallImg));
        Assert.Equal(1601,Attachments.Tokens(wideImg));
        Assert.Equal(5334,Attachments.Tokens(bigImg));

        Turn MakeTurn(Line[] messages)=>new(Wire.Id(),Wire.Id(),"1",Stage.Answer,"看图",messages,[],null,[]);
        var textOnly=MakeTurn([new("system","sys"),new("user","看图")]);
        var withSmall=MakeTurn([new("system","sys"),new("user","看图",Files:[new(new(Wire.Id(),"a.png","image/png",smallImg.Length,"d"),smallImg)])]);
        var withWide=MakeTurn([new("system","sys"),new("user","看图",Files:[new(new(Wire.Id(),"a.png","image/png",wideImg.Length,"d"),wideImg)])]);
        var withBig=MakeTurn([new("system","sys"),new("user","看图",Files:[new(new(Wire.Id(),"a.png","image/png",bigImg.Length,"d"),bigImg)])]);
        var degraded=MakeTurn([new("system","sys"),new("user","看图\n\n"+Attachments.OversizePlaceholder("a.png",3000,400,2048))]);

        Assert.Equal(0,Attachments.Outline(textOnly).Tokens);
        Assert.Equal(1372,Attachments.Outline(withSmall).Tokens);
        Assert.Equal(1601,Attachments.Outline(withWide).Tokens);
        Assert.Equal(5334,Attachments.Outline(withBig).Tokens);
        Assert.Equal(0,Attachments.Outline(degraded).Tokens);

        // RouteModel.Measure reflects exact token deltas between sent image sizes, and degraded image adds zero image tokens.
        var mSmall=model.Measure(withSmall);
        var mWide=model.Measure(withWide);
        var mBig=model.Measure(withBig);
        var mDegraded=model.Measure(degraded);
        Assert.Equal(1601-1372,mWide-mSmall);
        Assert.Equal(5334-1601,mBig-mWide);
        Assert.True(mDegraded<mSmall,"Degraded placeholder must not include image token cost.");
    }

    [Fact]
    public async Task D114_RestartBackwardsCompatMeasuresDraftImagesFromDiskWhenStampHasNoWidthHeight()
    {
        await using var ep=new WireEndpoint("ok");
        await using var t=await CreateHubSession();
        t.Call("provider",new
        {
            action="save",route="openai",
            profile=new {kind="openai",api=Protocols.Chat,baseURL=ep.Base+"v1"}
        },true);
        t.Route("openai/gpt-4o",[],true);
        var stampId=Attach(t,"legacy-wide.png",Png(3000,400)).GetProperty("attachments")[0].GetProperty("id").GetString()!;

        // Simulate restart with a brand new AgentDesk (empty in-memory imageDimensions cache; 5-field stamp in .events).
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:new ProviderHub(t.App,_=>new FixtureSecret()));

        // Snapshot measures from disk header without altering the 5-field stamp.
        var snap=t.Snapshot();
        var stamp=Assert.Single(snap.GetProperty("attachments").EnumerateArray());
        Assert.Equal(["id","name","type","size","digest"],stamp.EnumerateObject().Select(p=>p.Name));
        Assert.Equal(3000,snap.GetProperty("attachmentDimensions").GetProperty(stampId).GetProperty("width").GetInt32());
        Assert.Equal(400,snap.GetProperty("attachmentDimensions").GetProperty(stampId).GetProperty("height").GetInt32());

        // Re-confirm route after restart and verify IMAGE_DIMENSION_LIMIT is still enforced.
        RouteAll(t,"openai/gpt-4o");
        var err=Assert.Throws<DeskError>(()=>t.Call("submit",Request(t,"重启后发送")));
        Assert.Equal("IMAGE_DIMENSION_LIMIT",err.Code);
        Assert.Contains("legacy-wide.png",err.Detail);
        Assert.Contains("3000×400",err.Detail);
        Assert.Contains("2048",err.Detail);
        Assert.Empty(ep.Seen);
    }
}
