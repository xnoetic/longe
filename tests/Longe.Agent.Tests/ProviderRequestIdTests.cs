using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-112, R-8, R-12 (#302): Provider request ID & trace ID extraction, bounded ASCII sanitization,
// attempt-end persistence across success/error/disconnect/cancel/retry, incognito omission,
// export coverage, and zero-leakage into subsequent model requests.
public sealed class ProviderRequestIdTests
{
    private static string Data(object o)=>"data: "+TestWire.Text(o)+"\n\n";
    private static string SseEvent(string type,object payload)=>"event: "+type+"\n"+Data(payload);

    private static string AnthropicOkBody(string text="回复内容")=>
        SseEvent("message_start",new {type="message_start",message=new {usage=new {input_tokens=12,output_tokens=1}}})+
        SseEvent("content_block_start",new {type="content_block_start",index=0,content_block=new {type="text",text}})+
        SseEvent("content_block_stop",new {type="content_block_stop",index=0})+
        SseEvent("message_delta",new {type="message_delta",delta=new {stop_reason="end_turn"},usage=new {output_tokens=6}})+
        SseEvent("message_stop",new {type="message_stop"});

    private static string ChatOkBody(string text="回复内容")=>
        Data(new {choices=new[]{new {index=0,delta=new {content=text},finish_reason="stop"}}})+
        Data(new {choices=Array.Empty<object>(),usage=new {prompt_tokens=15,completion_tokens=6}})+
        "data: [DONE]\n\n";

    private sealed class ScriptedServer : IAsyncDisposable
    {
        private readonly HttpListener server;
        private readonly Task loop;
        private readonly Func<HttpListenerContext,int,Task> handle;
        private volatile bool closing;
        private int count;
        internal readonly Uri Base;
        internal readonly ConcurrentQueue<(string Path,string Body)> Requests=new();

        internal ScriptedServer(Func<HttpListenerContext,int,Task> handler)
        {
            handle=handler;
            (server,Base)=LoopbackHttpFixture.Start();
            loop=Task.Run(async ()=>
            {
                try
                {
                    while (!closing && server.IsListening)
                    {
                        var ctx=await server.GetContextAsync();
                        var seq=Interlocked.Increment(ref count);
                        _ = Task.Run(async ()=>
                        {
                            try
                            {
                                using var reader=new StreamReader(ctx.Request.InputStream);
                                var body=await reader.ReadToEndAsync();
                                Requests.Enqueue((ctx.Request.Url!.AbsolutePath,body));
                                await handle(ctx,seq);
                            }
                            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException or OperationCanceledException) { }
                            finally
                            {
                                try { ctx.Response.Close(); } catch { }
                            }
                        });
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

    private static async Task<(TestSession Session,ProviderHub Hub)> OpenDeskAsync(object providerProfile,
        string route="deepseek",bool incognito=false,TimeSpan? streamTimeout=null)
    {
        var t=new TestSession();
        var secrets=new ConcurrentDictionary<string,FixtureSecret>();
        await t.Desk.DisposeAsync();
        var hub=new ProviderHub(t.App,r=>secrets.GetOrAdd(r,_=>new FixtureSecret()))
        {
            StreamTimeout=streamTimeout
        };
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:hub);
        t.Call("provider",new {action="save",route,profile=providerProfile},true);
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id,tutorial=false,incognito});
        return (t,hub);
    }

    private static string? OptionalString(JsonElement obj,string prop)=>
        obj.TryGetProperty(prop,out var el) && el.ValueKind==JsonValueKind.String ? el.GetString() : null;

    [Fact]
    public void AllowlistAndSanitizerEnforceClosedHeaderTablesAndSafeAsciiBounds()
    {
        // DeepSeek: x-ds-request-id + x-ds-trace-id
        using (var resp=new HttpResponseMessage(HttpStatusCode.OK))
        {
            resp.Headers.TryAddWithoutValidation("X-DS-Request-Id","  ds_req-01:abc/def+ghi=jkl.123  ");
            resp.Headers.TryAddWithoutValidation("X-DS-Trace-Id","\t00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01\t");
            resp.Headers.TryAddWithoutValidation("x-request-id","ignored-openai");
            resp.Headers.TryAddWithoutValidation("request-id","ignored-anthropic");
            resp.Headers.TryAddWithoutValidation("x-secret-debug","do-not-read");
            var ids=ProviderResponseIds.Extract(ProviderKind.DeepSeek,Protocols.Messages,resp.Headers);
            Assert.Equal("ds_req-01:abc/def+ghi=jkl.123",ids.RequestId);
            Assert.Equal("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",ids.TraceId);
        }

        // Anthropic: request-id only
        using (var resp=new HttpResponseMessage(HttpStatusCode.OK))
        {
            resp.Headers.TryAddWithoutValidation("request-id","req_011CZ5x8Example123");
            resp.Headers.TryAddWithoutValidation("x-request-id","ignored-openai");
            resp.Headers.TryAddWithoutValidation("x-ds-trace-id","ignored-trace");
            var ids=ProviderResponseIds.Extract(ProviderKind.Anthropic,Protocols.Messages,resp.Headers);
            Assert.Equal("req_011CZ5x8Example123",ids.RequestId);
            Assert.Null(ids.TraceId);
        }

        // OpenAI: x-request-id only
        using (var resp=new HttpResponseMessage(HttpStatusCode.OK))
        {
            resp.Headers.TryAddWithoutValidation("request-id","ignored-anthropic");
            resp.Headers.TryAddWithoutValidation("x-request-id","req_openai_abc-123");
            resp.Headers.TryAddWithoutValidation("x-ds-trace-id","ignored-trace");
            var ids=ProviderResponseIds.Extract(ProviderKind.OpenAi,Protocols.Chat,resp.Headers);
            Assert.Equal("req_openai_abc-123",ids.RequestId);
            Assert.Null(ids.TraceId);
        }

        // OpenAiCompatible: protocol-dependent
        using (var resp=new HttpResponseMessage(HttpStatusCode.OK))
        {
            resp.Headers.TryAddWithoutValidation("request-id","compat_msg_req");
            resp.Headers.TryAddWithoutValidation("x-request-id","compat_chat_req");
            resp.Headers.TryAddWithoutValidation("x-ds-trace-id","ignored-trace");
            var msgIds=ProviderResponseIds.Extract(ProviderKind.OpenAiCompatible,Protocols.Messages,resp.Headers);
            Assert.Equal("compat_msg_req",msgIds.RequestId);
            Assert.Null(msgIds.TraceId);
            var chatIds=ProviderResponseIds.Extract(ProviderKind.OpenAiCompatible,Protocols.Chat,resp.Headers);
            Assert.Equal("compat_chat_req",chatIds.RequestId);
            Assert.Null(chatIds.TraceId);
        }

        // OpenAiCompatible Messages falls back to x-request-id when request-id is absent or invalid
        using (var resp=new HttpResponseMessage(HttpStatusCode.OK))
        {
            resp.Headers.TryAddWithoutValidation("request-id","<script>alert(1)</script>");
            resp.Headers.TryAddWithoutValidation("x-request-id","fallback_req_02");
            var ids=ProviderResponseIds.Extract(ProviderKind.OpenAiCompatible,Protocols.Messages,resp.Headers);
            Assert.Equal("fallback_req_02",ids.RequestId);
            Assert.Null(ids.TraceId);
        }

        // Multi-value header: skips invalid first value and picks first valid value
        using (var resp=new HttpResponseMessage(HttpStatusCode.OK))
        {
            resp.Headers.TryAddWithoutValidation("x-request-id","bad value with space");
            resp.Headers.TryAddWithoutValidation("x-request-id","valid_second_01");
            var ids=ProviderResponseIds.Extract(ProviderKind.OpenAi,Protocols.Chat,resp.Headers);
            Assert.Equal("valid_second_01",ids.RequestId);
        }

        // Sanitize boundaries
        Assert.Equal("a",ProviderResponseIds.Sanitize("a"));
        Assert.Equal(new string('x',128),ProviderResponseIds.Sanitize(new string('x',128)));
        Assert.Null(ProviderResponseIds.Sanitize(new string('x',129)));
        Assert.Null(ProviderResponseIds.Sanitize(null));
        Assert.Null(ProviderResponseIds.Sanitize(""));
        Assert.Null(ProviderResponseIds.Sanitize("   \t  "));
        Assert.Null(ProviderResponseIds.Sanitize("req_123\n"));
        Assert.Null(ProviderResponseIds.Sanitize("req_123\r\nX-Inject: 1"));
        Assert.Null(ProviderResponseIds.Sanitize("req 123"));
        Assert.Null(ProviderResponseIds.Sanitize("req\0null"));
        Assert.Null(ProviderResponseIds.Sanitize("req\x1fctrl"));
        Assert.Null(ProviderResponseIds.Sanitize("<script>x</script>"));
        Assert.Null(ProviderResponseIds.Sanitize("req_中文_1"));
    }

    [Theory]
    [InlineData("ds-req-both","ds-trace-both","ds-req-both","ds-trace-both")]
    [InlineData("ds-req-only",null,"ds-req-only",null)]
    [InlineData(null,"ds-trace-only",null,"ds-trace-only")]
    [InlineData(null,null,null,null)]
    public async Task SuccessRecordsAllPresenceCombinationsAndExportsThem(string? sentReq,string? sentTrace,
        string? expectedReq,string? expectedTrace)
    {
        await using var server=new ScriptedServer(async (ctx,_)=>
        {
            if (sentReq!=null) ctx.Response.Headers["x-ds-request-id"]=sentReq;
            if (sentTrace!=null) ctx.Response.Headers["x-ds-trace-id"]=sentTrace;
            ctx.Response.Headers["x-unrelated-secret"]="should-never-appear-anywhere";
            ctx.Response.ContentType="text/event-stream";
            var bytes=Wire.Utf8.GetBytes(AnthropicOkBody("你好"));
            await ctx.Response.OutputStream.WriteAsync(bytes);
        });
        var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri});
        await using var _t=t;
        t.Route("deepseek/deepseek-flash",[],external:true);
        t.Send("测试成功记录");
        var state=await t.Wait();
        Assert.Equal("completed",state.GetProperty("phase").GetString());

        var settled=Assert.Single(t.Notes("settled"));
        Assert.Equal(expectedReq,OptionalString(settled,"providerRequestId"));
        Assert.Equal(expectedTrace,OptionalString(settled,"providerTraceId"));
        if (expectedReq==null) Assert.False(settled.TryGetProperty("providerRequestId",out _));
        if (expectedTrace==null) Assert.False(settled.TryGetProperty("providerTraceId",out _));

        // Verify Journal.Export() includes both fields when present and never leaks unrelated headers.
        var exported=AgentDesk.Export(t.Store,t.App.Identity)!;
        Assert.DoesNotContain("should-never-appear-anywhere",exported);
        Assert.DoesNotContain("x-unrelated-secret",exported);
        if (expectedReq!=null) Assert.Contains(expectedReq,exported);
        if (expectedTrace!=null) Assert.Contains(expectedTrace,exported);
    }

    [Fact]
    public async Task AnthropicOpenAiAndDeepSeekUseClosedProviderHeaderAllowlists()
    {
        await using var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.Headers["request-id"]="anth-req-101";
            ctx.Response.Headers["x-request-id"]="oai-req-202";
            ctx.Response.Headers["x-ds-request-id"]="ds-req-303";
            ctx.Response.Headers["x-ds-trace-id"]="ds-trace-404";
            ctx.Response.ContentType="text/event-stream";
            var body=ctx.Request.Url!.AbsolutePath.EndsWith("/messages",StringComparison.Ordinal)
                ? AnthropicOkBody("消息回复")
                : ChatOkBody("对话回复");
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(body));
        });

        // Anthropic
        {
            var (t,_)=await OpenDeskAsync(new {kind="anthropic",baseURL=server.Base.AbsoluteUri},route:"anthropic");
            await using var _t=t;
            t.Route("anthropic/claude-sonnet-4-5",[],external:true);
            t.Send("Anthropic 测试");
            await t.Wait();
            var settled=Assert.Single(t.Notes("settled"));
            Assert.Equal("anth-req-101",OptionalString(settled,"providerRequestId"));
            Assert.Null(OptionalString(settled,"providerTraceId"));
        }

        // OpenAI
        {
            var (t,_)=await OpenDeskAsync(new {kind="openai",baseURL=server.Base+"v1"},route:"openai");
            await using var _t=t;
            t.Route("openai/gpt-4o",[],external:true);
            t.Send("OpenAI 测试");
            await t.Wait();
            var settled=Assert.Single(t.Notes("settled"));
            Assert.Equal("oai-req-202",OptionalString(settled,"providerRequestId"));
            Assert.Null(OptionalString(settled,"providerTraceId"));
        }

        // DeepSeek
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri},route:"deepseek");
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("DeepSeek 测试");
            await t.Wait();
            var settled=Assert.Single(t.Notes("settled"));
            Assert.Equal("ds-req-303",OptionalString(settled,"providerRequestId"));
            Assert.Equal("ds-trace-404",OptionalString(settled,"providerTraceId"));
        }
    }

    [Fact]
    public async Task FailuresAfterResponseHeadersRecordIdsWithoutLeakingErrorBody()
    {
        // 1) HTTP 401 refusal
        await using (var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.StatusCode=401;
            ctx.Response.Headers["x-ds-request-id"]="ds-401-req";
            ctx.Response.Headers["x-ds-trace-id"]="ds-401-trace";
            ctx.Response.ContentType="application/json";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes("{\"error\":\"SENSITIVE_UPSTREAM_AUTH_TEXT\"}"));
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试 401");
            var state=await t.Wait();
            Assert.Equal("failed",state.GetProperty("phase").GetString());
            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("AUTH",failed.GetProperty("code").GetString());
            Assert.Equal("ds-401-req",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-401-trace",OptionalString(failed,"providerTraceId"));
            Assert.DoesNotContain("SENSITIVE_UPSTREAM_AUTH_TEXT",AgentDesk.Export(t.Store,t.App.Identity)!);
        }

        // 2) HTTP 500 server error
        await using (var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.StatusCode=500;
            ctx.Response.Headers["x-ds-request-id"]="ds-500-req";
            ctx.Response.Headers["x-ds-trace-id"]="ds-500-trace";
            ctx.Response.ContentType="application/json";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes("{\"error\":\"INTERNAL_SECRET_TRACEBACK\"}"));
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试 500");
            await t.Wait();
            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("SERVER",failed.GetProperty("code").GetString());
            Assert.Equal("ds-500-req",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-500-trace",OptionalString(failed,"providerTraceId"));
            Assert.DoesNotContain("INTERNAL_SECRET_TRACEBACK",AgentDesk.Export(t.Store,t.App.Identity)!);
        }

        // 3) SSE error event
        await using (var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.Headers["x-ds-request-id"]="ds-sse-err-req";
            ctx.Response.Headers["x-ds-trace-id"]="ds-sse-err-trace";
            ctx.Response.ContentType="text/event-stream";
            var payload=SseEvent("error",new {type="error",error=new {type="rate_limit_error",message="UPSTREAM_RATE_LIMIT_RAW"}});
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(payload));
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试 SSE error");
            await t.Wait();
            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("RATE_LIMIT",failed.GetProperty("code").GetString());
            Assert.Equal("ds-sse-err-req",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-sse-err-trace",OptionalString(failed,"providerTraceId"));
            Assert.DoesNotContain("UPSTREAM_RATE_LIMIT_RAW",AgentDesk.Export(t.Store,t.App.Identity)!);
        }

        // 4) Truncated SSE stream (no message_stop)
        await using (var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.Headers["x-ds-request-id"]="ds-trunc-req";
            ctx.Response.Headers["x-ds-trace-id"]="ds-trunc-trace";
            ctx.Response.ContentType="text/event-stream";
            var partial=SseEvent("message_start",new {type="message_start",message=new {usage=new {input_tokens=8,output_tokens=1}}})+
                SseEvent("content_block_start",new {type="content_block_start",index=0,content_block=new {type="text",text="半截内容"}});
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(partial));
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试截断");
            await t.Wait();
            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("TRUNCATED",failed.GetProperty("code").GetString());
            Assert.Equal("ds-trunc-req",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-trunc-trace",OptionalString(failed,"providerTraceId"));
        }
    }

    [Fact]
    public async Task PostHeaderTimeoutDisconnectAndUserCancelPreserveProviderIds()
    {
        // 1) Stream timeout after headers flushed
        var releaseTimeout=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.Headers["x-ds-request-id"]="ds-timeout-req";
            ctx.Response.Headers["x-ds-trace-id"]="ds-timeout-trace";
            ctx.Response.ContentType="text/event-stream";
            ctx.Response.SendChunked=true;
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(": stall\n\n"));
            await ctx.Response.OutputStream.FlushAsync();
            await releaseTimeout.Task;
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}},
                streamTimeout:TimeSpan.FromMilliseconds(180));
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试流超时");
            var state=await t.Wait();
            releaseTimeout.TrySetResult();
            Assert.Equal("failed",state.GetProperty("phase").GetString());
            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("TIMEOUT",failed.GetProperty("code").GetString());
            Assert.Equal("ds-timeout-req",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-timeout-trace",OptionalString(failed,"providerTraceId"));
        }

        // 2) Abrupt TCP reset / IO disconnect mid-stream after headers flushed
        await using (var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.Headers["x-ds-request-id"]="ds-reset-req";
            ctx.Response.Headers["x-ds-trace-id"]="ds-reset-trace";
            ctx.Response.ContentType="text/event-stream";
            ctx.Response.SendChunked=true;
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(
                SseEvent("message_start",new {type="message_start",message=new {usage=new {input_tokens=5,output_tokens=1}}})+
                SseEvent("content_block_start",new {type="content_block_start",index=0,content_block=new {type="text",text="断开前"}})));
            await ctx.Response.OutputStream.FlushAsync();
            await Task.Delay(30);
            ctx.Response.Abort();
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试断流");
            var state=await t.Wait();
            Assert.Equal("failed",state.GetProperty("phase").GetString());
            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Contains(failed.GetProperty("code").GetString(),new[]{"TRANSPORT","TRUNCATED"});
            Assert.Equal("ds-reset-req",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-reset-trace",OptionalString(failed,"providerTraceId"));
        }

        // 3) User cancels while body is stalled after headers arrived
        var headersSent=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCancel=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.Headers["x-ds-request-id"]="ds-cancel-req";
            ctx.Response.Headers["x-ds-trace-id"]="ds-cancel-trace";
            ctx.Response.ContentType="text/event-stream";
            ctx.Response.SendChunked=true;
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(
                SseEvent("message_start",new {type="message_start",message=new {usage=new {input_tokens=5,output_tokens=1}}})+
                SseEvent("content_block_start",new {type="content_block_start",index=0,content_block=new {type="text",text="正在流式输出"}})));
            await ctx.Response.OutputStream.FlushAsync();
            headersSent.TrySetResult();
            await releaseCancel.Task;
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试取消");
            await headersSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Wait briefly until first visible text has arrived, guaranteeing headers were extracted.
            using (var dl=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                while (t.Snapshot().GetProperty("stream").GetString()!.Length==0) await Task.Delay(5,dl.Token);
            t.Call("stop",new {session=t.Id,task=t.Current});
            releaseCancel.TrySetResult();
            var state=await t.Wait();
            Assert.Equal("stopped",state.GetProperty("phase").GetString());
            var ended=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("CANCELLED",ended.GetProperty("code").GetString());
            Assert.Equal("ds-cancel-req",OptionalString(ended,"providerRequestId"));
            Assert.Equal("ds-cancel-trace",OptionalString(ended,"providerTraceId"));
        }
    }

    private sealed class AbandonModel : IModel
    {
        private readonly bool throwUnexpected;
        public ModelProfile Profile { get; }
        public bool AllowRetry=>false;
        public TaskCompletionSource Arrived { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal AbandonModel(bool unprovenCancel,bool throwUnexpected)
        {
            this.throwUnexpected=throwUnexpected;
            var baseProfile=new ModelProfile("abandon-mock","模拟故障","https://example.test",true,64_000,4_096);
            Profile=unprovenCancel
                ? baseProfile with
                {
                    Capabilities=ModelCapabilities.DefaultFor(baseProfile,false,"") with
                    {
                        Cancellation=new(CapabilityAvailability.Limited,VerificationStatus.Unverified,["no-termination-proof"])
                    }
                }
                : baseProfile;
        }

        public async Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            turn.OnResponseIds?.Invoke("ds-abandon-req","ds-abandon-trace");
            Arrived.TrySetResult();
            if (throwUnexpected)
                throw new InvalidOperationException("unexpected non-model failure after headers");
            await Task.Delay(Timeout.InfiniteTimeSpan,token);
            return new("",[],new(0,0));
        }
    }

    [Fact]
    public async Task AbandonWritesModelInterruptedWithCapturedProviderIds()
    {
        // 1) Unexpected non-ModelError exception after response headers -> modelInterrupted (MODEL_OUTCOME_UNKNOWN)
        {
            var mock=new AbandonModel(unprovenCancel:false,throwUnexpected:true);
            await using var t=new TestSession([new PracticeModel(),mock]);
            t.Route("abandon-mock",[],external:true);
            t.Send("触发未知中断");
            var state=await t.Wait();
            Assert.Equal("failed",state.GetProperty("phase").GetString());
            var interrupted=Assert.Single(t.Notes("modelInterrupted"));
            Assert.Equal("MODEL_OUTCOME_UNKNOWN",interrupted.GetProperty("code").GetString());
            Assert.Equal("ds-abandon-req",OptionalString(interrupted,"providerRequestId"));
            Assert.Equal("ds-abandon-trace",OptionalString(interrupted,"providerTraceId"));
        }

        // 2) Cancel without proven cancellation capability -> modelInterrupted (CANCELLATION_UNPROVEN)
        {
            var mock=new AbandonModel(unprovenCancel:true,throwUnexpected:false);
            await using var t=new TestSession([new PracticeModel(),mock]);
            t.Route("abandon-mock",[],external:true);
            t.Send("触发无证明取消");
            await mock.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            t.Call("stop",new {session=t.Id,task=t.Current});
            var state=await t.Wait();
            Assert.Equal("interrupted",state.GetProperty("phase").GetString());
            var interrupted=Assert.Single(t.Notes("modelInterrupted"));
            Assert.Equal("CANCELLATION_UNPROVEN",interrupted.GetProperty("code").GetString());
            Assert.Equal("ds-abandon-req",OptionalString(interrupted,"providerRequestId"));
            Assert.Equal("ds-abandon-trace",OptionalString(interrupted,"providerTraceId"));
        }
    }

    [Fact]
    public async Task AutomaticRetriesRecordIndependentIdsPerAttemptAndNeverBleedAcrossAttempts()
    {
        // Case A: Attempt 1 returns 500 (Retry-After: 0) with req-1/trace-1; Attempt 2 succeeds with req-2/trace-2.
        await using (var server=new ScriptedServer(async (ctx,seq)=>
        {
            if (seq==1)
            {
                ctx.Response.StatusCode=500;
                ctx.Response.Headers["Retry-After"]="0";
                ctx.Response.Headers["x-ds-request-id"]="ds-attempt-1";
                ctx.Response.Headers["x-ds-trace-id"]="ds-trace-1";
                await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes("{\"error\":\"temp\"}"));
                return;
            }
            ctx.Response.Headers["x-ds-request-id"]="ds-attempt-2";
            ctx.Response.Headers["x-ds-trace-id"]="ds-trace-2";
            ctx.Response.ContentType="text/event-stream";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(AnthropicOkBody("第二次成功")));
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=2}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试重试独立记录");
            var state=await t.Wait();
            Assert.Equal("completed",state.GetProperty("phase").GetString());

            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("ds-attempt-1",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-trace-1",OptionalString(failed,"providerTraceId"));

            var settled=Assert.Single(t.Notes("settled"));
            Assert.Equal("ds-attempt-2",OptionalString(settled,"providerRequestId"));
            Assert.Equal("ds-trace-2",OptionalString(settled,"providerTraceId"));
        }

        // Case B: Attempt 1 returns 500 with ids; Attempt 2 succeeds WITHOUT any headers -> attempt 2 must be null/null!
        await using (var server=new ScriptedServer(async (ctx,seq)=>
        {
            if (seq==1)
            {
                ctx.Response.StatusCode=500;
                ctx.Response.Headers["Retry-After"]="0";
                ctx.Response.Headers["x-ds-request-id"]="ds-only-on-attempt-1";
                ctx.Response.Headers["x-ds-trace-id"]="ds-trace-only-on-attempt-1";
                await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes("{\"error\":\"temp\"}"));
                return;
            }
            ctx.Response.ContentType="text/event-stream";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(AnthropicOkBody("无头成功")));
        }))
        {
            var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=2}});
            await using var _t=t;
            t.Route("deepseek/deepseek-flash",[],external:true);
            t.Send("测试不继承前次头");
            var state=await t.Wait();
            Assert.Equal("completed",state.GetProperty("phase").GetString());

            var failed=Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("ds-only-on-attempt-1",OptionalString(failed,"providerRequestId"));
            Assert.Equal("ds-trace-only-on-attempt-1",OptionalString(failed,"providerTraceId"));

            var settled=Assert.Single(t.Notes("settled"));
            Assert.Null(OptionalString(settled,"providerRequestId"));
            Assert.Null(OptionalString(settled,"providerTraceId"));
        }
    }

    [Fact]
    public async Task CacheControlFallbackRefreshesIdsToSecondPassWithoutMixingRejectedPass()
    {
        await using var server=new ScriptedServer(async (ctx,seq)=>
        {
            if (seq==1)
            {
                ctx.Response.StatusCode=400;
                ctx.Response.Headers["x-ds-request-id"]="ds-cache-rejected-pass0";
                ctx.Response.Headers["x-ds-trace-id"]="ds-cache-rejected-trace0";
                ctx.Response.ContentType="application/json";
                await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes("{\"error\":{\"message\":\"Unknown parameter: cache_control\"}}"));
                return;
            }
            // Pass 1 returns a new request id and NO trace id: pass 0's trace id must NOT linger.
            ctx.Response.Headers["x-ds-request-id"]="ds-cache-accepted-pass1";
            ctx.Response.ContentType="text/event-stream";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(AnthropicOkBody("兼容重传成功")));
        });

        var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}});
        await using var _t=t;
        t.Route("deepseek/deepseek-flash",[],external:true);
        t.Send("测试缓存重传头刷新");
        var state=await t.Wait();
        Assert.Equal("completed",state.GetProperty("phase").GetString());
        Assert.Equal(2,server.Requests.Count);
        Assert.Empty(t.Notes("attemptFailed"));

        var settled=Assert.Single(t.Notes("settled"));
        Assert.Equal("ds-cache-accepted-pass1",OptionalString(settled,"providerRequestId"));
        Assert.Null(OptionalString(settled,"providerTraceId"));
    }

    [Fact]
    public async Task InvalidAndOversizedHeadersAreDiscardedFromJournalAndExport()
    {
        var oversized=new string('a',129);
        var xss="<script>alert(1)</script>";
        await using var server=new ScriptedServer(async (ctx,_)=>
        {
            ctx.Response.Headers["x-ds-request-id"]=oversized;
            ctx.Response.Headers["x-ds-trace-id"]=xss;
            ctx.Response.ContentType="text/event-stream";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(AnthropicOkBody("清洗测试")));
        });

        var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri});
        await using var _t=t;
        t.Route("deepseek/deepseek-flash",[],external:true);
        t.Send("测试清洗");
        var state=await t.Wait();
        Assert.Equal("completed",state.GetProperty("phase").GetString());

        var settled=Assert.Single(t.Notes("settled"));
        Assert.False(settled.TryGetProperty("providerRequestId",out _));
        Assert.False(settled.TryGetProperty("providerTraceId",out _));
        var exported=AgentDesk.Export(t.Store,t.App.Identity)!;
        Assert.DoesNotContain(oversized,exported);
        Assert.DoesNotContain(xss,exported);
    }

    [Fact]
    public async Task IncognitoSessionsNeverPersistProviderIdsOnSuccessOrFailure()
    {
        await using var server=new ScriptedServer(async (ctx,seq)=>
        {
            ctx.Response.Headers["x-ds-request-id"]=$"ds-incog-req-{seq}";
            ctx.Response.Headers["x-ds-trace-id"]=$"ds-incog-trace-{seq}";
            if (seq==2)
            {
                ctx.Response.StatusCode=500;
                await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes("{\"error\":\"fail\"}"));
                return;
            }
            ctx.Response.ContentType="text/event-stream";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(AnthropicOkBody("无痕回复")));
        });

        var (t,_)=await OpenDeskAsync(
            new {kind="deepseek",baseURL=server.Base.AbsoluteUri,retryPolicy=new {mode="normal",maxRetries=0}},
            incognito:true);
        await using var _t=t;
        t.Route("deepseek/deepseek-flash",[],external:true);

        // Turn 1: success in incognito
        t.Send("无痕第一轮");
        Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
        var settled=Assert.Single(t.Notes("settled"));
        Assert.False(settled.TryGetProperty("providerRequestId",out _));
        Assert.False(settled.TryGetProperty("providerTraceId",out _));

        // Turn 2: failure in incognito
        t.Send("无痕第二轮");
        Assert.Equal("failed",(await t.Wait()).GetProperty("phase").GetString());
        var failed=Assert.Single(t.Notes("attemptFailed"));
        Assert.False(failed.TryGetProperty("providerRequestId",out _));
        Assert.False(failed.TryGetProperty("providerTraceId",out _));

        // Export must not contain any of the incognito provider ids
        var exported=AgentDesk.Export(t.Store,t.App.Identity)!;
        Assert.DoesNotContain("ds-incog-req-",exported);
        Assert.DoesNotContain("ds-incog-trace-",exported);
    }

    [Fact]
    public async Task ProviderIdsNeverEnterSubsequentOutboundModelPayloads()
    {
        const string req1="ds-req-sentinel-987654321";
        const string trace1="ds-trace-sentinel-123456789";
        await using var server=new ScriptedServer(async (ctx,seq)=>
        {
            ctx.Response.Headers["x-ds-request-id"]=seq==1 ? req1 : "ds-req-turn-2";
            ctx.Response.Headers["x-ds-trace-id"]=seq==1 ? trace1 : "ds-trace-turn-2";
            ctx.Response.ContentType="text/event-stream";
            await ctx.Response.OutputStream.WriteAsync(Wire.Utf8.GetBytes(AnthropicOkBody($"第 {seq} 轮答复")));
        });

        var (t,_)=await OpenDeskAsync(new {kind="deepseek",baseURL=server.Base.AbsoluteUri});
        await using var _t=t;
        t.Route("deepseek/deepseek-flash",[],external:true);

        t.Send("第一轮消息");
        await t.Wait();
        var firstSettled=Assert.Single(t.Notes("settled"));
        Assert.Equal(req1,OptionalString(firstSettled,"providerRequestId"));
        Assert.Equal(trace1,OptionalString(firstSettled,"providerTraceId"));

        t.Send("第二轮消息，回顾上文");
        await t.Wait();
        var bodies=server.Requests.ToArray();
        Assert.Equal(2,bodies.Length);
        Assert.DoesNotContain(req1,bodies[1].Body);
        Assert.DoesNotContain(trace1,bodies[1].Body);
        Assert.DoesNotContain("providerRequestId",bodies[1].Body);
        Assert.DoesNotContain("providerTraceId",bodies[1].Body);
    }

    [Fact]
    public async Task PracticeModelAndLocalAgentNeverFabricateProviderIds()
    {
        // PracticeModel
        {
            await using var t=new TestSession();
            t.Send("练习测试");
            await t.Wait();
            var settled=Assert.Single(t.Notes("settled"));
            Assert.False(settled.TryGetProperty("providerRequestId",out _));
            Assert.False(settled.TryGetProperty("providerTraceId",out _));
        }

        // LocalAgent (R-50..R-53)
        if (!OperatingSystem.IsWindows())
        {
            var dir=Directory.CreateTempSubdirectory("longe-local-reqid-");
            try
            {
                var script=Path.Combine(dir.FullName,"codex");
                File.WriteAllText(script,"#!/bin/sh\ncat >/dev/null\n"
                    +"printf '%s\\n' '{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"本机回答\"}}'\n"
                    +"printf '%s\\n' '{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":5,\"output_tokens\":2}}'\n");
                File.SetUnixFileMode(script,(UnixFileMode)0b111_000_000);
                var kind=LocalAgents.Named("codex")!;
                var local=new LocalAgent(kind,()=>[kind.Package],_=>script);
                var reply=await local.BeginAsync(new(Wire.Id(),Wire.Id(),"1/1/"+Wire.Id(),Stage.Answer,"q",
                    [new("system","s"),new("user","u")],[],null,[]),_=>{},default);
                Assert.Equal("本机回答",reply.Text);
                Assert.Null(reply.ProviderRequestId);
                Assert.Null(reply.ProviderTraceId);
            }
            finally { dir.Delete(true); }
        }
    }
}
