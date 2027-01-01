using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Tests;

// Issue #282 (unified with #227), Workbench R-8 & R-9.
// End-to-end loopback gateway replay tests for RefusedFieldFallback:
// - strict gateways refusing stream_options / tool_choice / reasoning_effort / thinking / native cache_control (400, 422, !emitted SSE)
// - up to 4 sequential retries, stopping cleanly on the 5th refusal
// - per-(profile.Fingerprint, wireModel) memory isolation and invalidation on config edit / Forget(route)
// - R-9 !emitted guard (never retry after any emitted output) and #227 bound watermark enforcement on retries
// - zero Health.Failures penalty, zero user-visible attemptFailed noise, R-8 zero upstream prose in logs/journal/UI
// - one-click compat solidification (action: "applyCompat") for stream_options, tool_choice, and cache_control persisted across reload
public sealed class RefusedFieldFallbackReplayTests
{
    private const string SecretUpstreamProse = "SECRET_GATEWAY_TRACE_ID_9F8E7D http://10.88.77.66:9000/internal";

    private static string SseData(object payload) => "data: " + JsonSerializer.Serialize(payload) + "\n\n";
    private static string AnthropicEvent(string type, object payload) => "event: " + type + "\n" + SseData(payload);

    private static Turn SampleTurn(string[]? tools = null, SensitivityLevel? watermark = SensitivityLevel.Public) => new(
        Wire.Id(),
        Wire.Id(),
        "1",
        Stage.Answer,
        "说明一下",
        [new("system", "policy"), new("user", "你好")],
        [],
        null,
        tools ?? [])
    {
        CacheRetryWatermark = watermark
    };

    private sealed class StrictGateway : IAsyncDisposable
    {
        private readonly HttpListener server;
        private readonly Task loop;
        private readonly Func<string, JsonElement, (int Status, string ContentType, string Body)> handler;
        private volatile bool closing;

        internal Uri Base { get; }
        internal ConcurrentQueue<(string Path, string Body)> Seen { get; } = new();

        internal StrictGateway(Func<string, JsonElement, (int Status, string ContentType, string Body)> handler)
        {
            this.handler = handler;
            (server, Base) = LoopbackHttpFixture.Start();
            loop = Task.Run(async () =>
            {
                try
                {
                    while (!closing && server.IsListening)
                    {
                        var ctx = await server.GetContextAsync();
                        using var resp = ctx.Response;
                        using var reader = new StreamReader(ctx.Request.InputStream);
                        var raw = await reader.ReadToEndAsync();
                        var path = ctx.Request.Url!.AbsolutePath;
                        Seen.Enqueue((path, raw));
                        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
                        var (status, contentType, body) = this.handler(path, doc.RootElement);
                        // A retry can reach a kept-alive connection before this response is closed, and
                        // HttpListener then drops it. Give every request its own connection.
                        resp.KeepAlive = false;
                        resp.StatusCode = status;
                        resp.ContentType = contentType;
                        var bytes = Wire.Utf8.GetBytes(body);
                        resp.ContentLength64 = bytes.Length;
                        await resp.OutputStream.WriteAsync(bytes);
                    }
                }
                catch (Exception ex) when (closing && ex is HttpListenerException or ObjectDisposedException or IOException) { }
            });
        }

        public async ValueTask DisposeAsync()
        {
            closing = true;
            try { server.Close(); } catch (HttpListenerException) { }
            await loop;
        }
    }

    private static string ChatOkStream(string text = "回复正常", bool includeUsage = false)
    {
        var sb = SseData(new
        {
            choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = "stop" } }
        });
        if (includeUsage)
        {
            sb += SseData(new
            {
                choices = Array.Empty<object>(),
                usage = new { prompt_tokens = 20, completion_tokens = 5 }
            });
        }
        return sb + "data: [DONE]\n\n";
    }

    private static string AnthropicOkStream(string text = "来自消息协议") =>
        AnthropicEvent("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 12, output_tokens = 1 } } }) +
        AnthropicEvent("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text } }) +
        AnthropicEvent("content_block_stop", new { type = "content_block_stop", index = 0 }) +
        AnthropicEvent("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 4 } }) +
        AnthropicEvent("message_stop", new { type = "message_stop" });

    // Skills R-11, A-31. A compatibility fallback sends the same skill data again without a new Agent step.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A31_CompatibilityRetryRechecksTheSkillLink(bool reconnect)
    {
        var library = new LocalSkillToolsTests.Library();
        await using var gw = new StrictGateway((path, root) =>
        {
            if (!root.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("role").GetString() == "tool"))
            {
                var call = new { index = 0, id = "list", type = "function", function = new { name = "list_local_skills", arguments = "{}" } };
                return (200, "text/event-stream", SseData(new {
                    choices = new[] { new { index = 0, delta = new { tool_calls = new[] { call } }, finish_reason = "tool_calls" } }
                }) + "data: [DONE]\n\n");
            }
            if (!root.TryGetProperty("stream_options", out _)) return (200, "text/event-stream", ChatOkStream());
            if (reconnect) library.Connected = library.Connected! with { Serial = 4 };
            return (400, "application/json", """{"error":{"message":"Unsupported parameter: 'stream_options'"}}""");
        });
        await using var t = new TestSession(library: library);
        await t.Desk.DisposeAsync();
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: new ProviderHub(t.App, _ => new FixtureSecret()));
        t.Call("provider", new { action = "save", route = "gw", profile = new {
            kind = "openai-compatible", baseURL = gw.Base + "v1", models = new[] { new { id = "m1" } }
        } }, true);
        t.Id = Wire.Id();
        t.Call("create", new { session = t.Id });
        t.Route("gw/m1", [], true);
        t.Send("列出本机技能");
        var end = await t.Wait();
        Assert.Single(library.Requests);
        Assert.Equal(reconnect ? 2 : 3, gw.Seen.Count);
        Assert.Equal(reconnect ? "failed" : "completed", end.GetProperty("phase").GetString());
        if (reconnect) Assert.Equal("REVOKED", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
    }

    [Fact]
    public async Task StrictGatewayRefusesStreamOptions_AutoDropsRemembersMarksUnreported_AndKeepsR8AndHealthClean()
    {
        await using var gw = new StrictGateway((path, root) =>
        {
            if (root.TryGetProperty("stream_options", out _))
            {
                return (400, "application/json",
                    "{\"error\":{\"message\":\"litellm.UnsupportedParamsError: anthropic does not support parameters: ['stream_options'], for model=m1 (" + SecretUpstreamProse + ")\"}}");
            }
            return (200, "text/event-stream", ChatOkStream("第一次成功", includeUsage: false));
        });

        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);

        t.Call("provider", new
        {
            action = "save",
            route = "acme",
            profile = new
            {
                kind = "openai-compatible",
                baseURL = gw.Base + "v1",
                models = new object[] { new { id = "m1" }, new { id = "m2" } }
            }
        }, true);
        t.Route("acme/m1", [], true);
        t.Grant(write: false, external: true);

        t.Send("第一问");
        var firstSnap = await t.Wait();
        Assert.Contains("第一次成功", firstSnap.GetRawText());
        Assert.Equal(2, gw.Seen.Count);
        var sent1 = gw.Seen.ToArray();
        Assert.Contains("\"stream_options\"", sent1[0].Body);
        Assert.DoesNotContain("\"stream_options\"", sent1[1].Body);

        // Usage without stream_options stays honestly marked as unreported
        var settled = firstSnap.GetProperty("history").EnumerateArray()
            .Last(e => e.GetProperty("item").GetProperty("kind").GetString() == "settled");
        Assert.Equal("unreported", settled.GetProperty("item").GetProperty("usage").GetProperty("billingSource").GetString());

        // Zero Health.Failures and zero user-visible attemptFailed noise
        Assert.Equal(0, hub.FailureCount("acme/m1"));
        Assert.DoesNotContain(firstSnap.GetProperty("history").EnumerateArray(),
            e => e.GetProperty("item").GetProperty("kind").GetString() == "attemptFailed");

        // R-8: upstream prose and internal URL never appear in journal, snapshot, or providers description
        var providersView = t.Call("providers", new { }, true);
        Assert.DoesNotContain("SECRET_GATEWAY_TRACE_ID", firstSnap.GetRawText());
        Assert.DoesNotContain("10.88.77.66", firstSnap.GetRawText());
        Assert.DoesNotContain("SECRET_GATEWAY_TRACE_ID", providersView.GetRawText());
        Assert.DoesNotContain("10.88.77.66", providersView.GetRawText());
        var rawEvents = string.Concat(Directory.GetFiles(t.Root, "*.events", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.DoesNotContain("SECRET_GATEWAY_TRACE_ID", rawEvents);
        Assert.DoesNotContain("10.88.77.66", rawEvents);

        // Settings surface reports the auto-dropped field, compat patch, and unreported-usage disclosure
        var acme = providersView.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("route").GetString() == "acme");
        var fb = Assert.Single(acme.GetProperty("refusedFallbacks").EnumerateArray());
        Assert.Equal("m1", fb.GetProperty("model").GetString());
        Assert.Equal(["stream_options"], fb.GetProperty("fields").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(fb.GetProperty("usageUnreported").GetBoolean());
        Assert.False(fb.GetProperty("compatPatch").GetProperty("supportsUsageInStreaming").GetBoolean());
        Assert.Contains("该来源不提供用量", fb.GetProperty("notice").GetString());

        // Second request skips stream_options immediately (only 1 additional HTTP call)
        t.Send("第二问");
        await t.Wait();
        Assert.Equal(3, gw.Seen.Count);
        Assert.DoesNotContain("\"stream_options\"", gw.Seen.ToArray()[2].Body);
    }

    [Fact]
    public async Task StrictGatewayRefusesToolChoiceAutoOn422AndReasoningEffortOn400_RemembersBoth()
    {
        await using var gw = new StrictGateway((path, root) =>
        {
            if (root.TryGetProperty("tool_choice", out _))
            {
                return (422, "application/json",
                    """{"detail":[{"type":"extra_forbidden","loc":["body","tool_choice"],"msg":"Extra inputs are not permitted"}]}""");
            }
            if (root.TryGetProperty("reasoning_effort", out _))
            {
                return (400, "application/json",
                    """{"error":{"message":"Unsupported parameter: 'reasoning_effort' is not supported with this model.","code":"unsupported_parameter"}}""");
            }
            return (200, "text/event-stream", ChatOkStream("工具与推理降级成功", includeUsage: true));
        });

        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);

        t.Call("provider", new
        {
            action = "save",
            route = "gw",
            profile = new
            {
                kind = "openai-compatible",
                baseURL = gw.Base + "v1",
                models = new object[]
                {
                    new { id = "r1", reasoningEfforts = new[] { "low", "high" }, defaultReasoningEffort = "high" }
                }
            }
        }, true);

        var model = (RouteModel)hub.Find("gw/r1", "high")!;
        var reply = await model.BeginAsync(SampleTurn(tools: [Contracts.Read]), _ => { }, default);
        Assert.Equal("工具与推理降级成功", reply.Text);
        Assert.Equal(0, hub.FailureCount("gw/r1"));

        var seen = gw.Seen.ToArray();
        Assert.Equal(3, seen.Length);
        Assert.Contains("\"tool_choice\":\"auto\"", seen[0].Body);
        Assert.Contains("\"reasoning_effort\":\"high\"", seen[0].Body);
        Assert.DoesNotContain("\"tool_choice\"", seen[1].Body);
        Assert.Contains("\"tools\"", seen[1].Body);
        Assert.Contains("\"reasoning_effort\":\"high\"", seen[1].Body);
        Assert.DoesNotContain("\"tool_choice\"", seen[2].Body);
        Assert.DoesNotContain("\"reasoning_effort\"", seen[2].Body);

        // Next call sends neither dropped field on the very first attempt
        var reply2 = await model.BeginAsync(SampleTurn(tools: [Contracts.Read]), _ => { }, default);
        Assert.Equal("工具与推理降级成功", reply2.Text);
        Assert.Equal(4, gw.Seen.Count);
        var fourth = gw.Seen.ToArray()[3].Body;
        Assert.DoesNotContain("\"tool_choice\"", fourth);
        Assert.DoesNotContain("\"reasoning_effort\"", fourth);

        t.Call("provider", new { action = "applyCompat", route = "gw", model = "r1" }, true);
        var edited = t.Call("provider", new { action = "models", route = "gw", models = new[] { "r1", "extra" } }, true);
        var saved = edited.GetProperty("providers").EnumerateArray().Single().GetProperty("profile").GetProperty("models")[0];
        Assert.Equal(["low", "high"], saved.GetProperty("reasoningEfforts").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("high", saved.GetProperty("defaultReasoningEffort").GetString());
    }

    [Fact]
    public async Task SequentialFieldRefusals_SucceedUpTo4Retries_AndStopOn5th()
    {
        // DeepSeek kind default on openai-completions natively emits 5 closed droppable fields:
        // stream_options, tool_choice, reasoning_effort, thinking, and cache_control (#227).
        var order4 = new[] { "stream_options", "tool_choice", "reasoning_effort", "thinking" };
        await using var gw4 = new StrictGateway((path, root) =>
        {
            foreach (var name in order4)
                if (root.TryGetProperty(name, out _))
                    return (400, "application/json", $"openai does not support parameters: ['{name}']");
            return (200, "text/event-stream", ChatOkStream("四轮回退成功"));
        });

        await using var t4 = new TestSession();
        await t4.Desk.DisposeAsync();
        var hub4 = new ProviderHub(t4.App, _ => new FixtureSecret());
        t4.Desk = new AgentDesk(t4.App, [new PracticeModel()], directory: hub4);
        t4.Call("provider", new
        {
            action = "save",
            route = "deepseek",
            profile = new { api = Protocols.Chat, baseURL = gw4.Base + "v1" }
        }, true);

        var m4 = (RouteModel)hub4.Find("deepseek/deepseek-flash", "high")!;
        var ok = await m4.BeginAsync(SampleTurn(tools: [Contracts.Read]), _ => { }, default);
        Assert.Equal("四轮回退成功", ok.Text);
        Assert.Equal(5, gw4.Seen.Count); // 1 initial + 4 retries
        Assert.Equal(0, hub4.FailureCount("deepseek/deepseek-flash"));

        // Now refuse all 5 native fields one by one -> 5th refusal must stop and fail with MODEL_ERROR
        var order5 = new[] { "stream_options", "tool_choice", "reasoning_effort", "thinking", "cache_control" };
        await using var gw5 = new StrictGateway((path, root) =>
        {
            foreach (var name in order5)
            {
                var present = name == "cache_control"
                    ? root.GetRawText().Contains("\"cache_control\"", StringComparison.Ordinal)
                    : root.TryGetProperty(name, out _);
                if (present)
                    return (400, "application/json", $"openai does not support parameters: ['{name}']");
            }
            return (200, "text/event-stream", ChatOkStream("不应该到达"));
        });

        await using var t5 = new TestSession();
        await t5.Desk.DisposeAsync();
        var hub5 = new ProviderHub(t5.App, _ => new FixtureSecret());
        t5.Desk = new AgentDesk(t5.App, [new PracticeModel()], directory: hub5);
        t5.Call("provider", new
        {
            action = "save",
            route = "deepseek",
            profile = new { api = Protocols.Chat, baseURL = gw5.Base + "v1" }
        }, true);

        var m5 = (RouteModel)hub5.Find("deepseek/deepseek-flash", "high")!;
        var err = await Assert.ThrowsAsync<ModelError>(() => m5.BeginAsync(SampleTurn(tools: [Contracts.Read]), _ => { }, default));
        Assert.Equal("MODEL_ERROR", err.Code);
        Assert.Equal(5, gw5.Seen.Count); // 1 initial + 4 retries; stops on 5th refusal
    }

    [Fact]
    public async Task MemoryIsolatesSiblingModels_AndInvalidatesOnConfigEditAndForget()
    {
        var refuseM1 = true;
        await using var gw = new StrictGateway((path, root) =>
        {
            var model = root.GetProperty("model").GetString();
            if (refuseM1 && model == "m1" && root.TryGetProperty("stream_options", out _))
                return (400, "application/json", "Unsupported parameter: 'stream_options'");
            return (200, "text/event-stream", ChatOkStream("ok-" + model));
        });

        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);

        t.Call("provider", new
        {
            action = "save",
            route = "acme",
            profile = new
            {
                kind = "openai-compatible",
                baseURL = gw.Base + "v1",
                models = new object[] { new { id = "m1" }, new { id = "m2" }, new { id = "locked" } },
                modelMap = new { locked = "m1" },
                modelCompat = new { locked = new { supportsUsageInStreaming = true } }
            }
        }, true);

        // m1 learns to drop stream_options
        var m1 = (RouteModel)hub.Find("acme/m1")!;
        Assert.Equal("ok-m1", (await m1.BeginAsync(SampleTurn(), _ => { }, default)).Text);
        Assert.Equal(2, gw.Seen.Count);

        // Sibling model m2 on the SAME route is unaffected and still sends stream_options
        var m2 = (RouteModel)hub.Find("acme/m2")!;
        Assert.Equal("ok-m2", (await m2.BeginAsync(SampleTurn(), _ => { }, default)).Text);
        Assert.Equal(3, gw.Seen.Count);
        Assert.Contains("\"stream_options\"", gw.Seen.ToArray()[2].Body);

        // Forget(route) invalidates m1's memory -> m1 tries stream_options again
        refuseM1 = false;
        hub.Forget("acme");
        Assert.Equal("ok-m1", (await m1.BeginAsync(SampleTurn(), _ => { }, default)).Text);
        Assert.Equal(4, gw.Seen.Count);
        Assert.Contains("\"stream_options\"", gw.Seen.ToArray()[3].Body);

        // Re-learn refusal, then edit provider config (save) -> fingerprint change invalidates memory
        refuseM1 = true;
        Assert.Equal("ok-m1", (await m1.BeginAsync(SampleTurn(), _ => { }, default)).Text);
        Assert.Equal(6, gw.Seen.Count);

        // #282: aliases share a wire model, but each explicit modelCompat still wins.
        refuseM1 = false;
        var locked = (RouteModel)hub.Find("acme/locked")!;
        Assert.Equal("ok-m1", (await locked.BeginAsync(SampleTurn(), _ => { }, default)).Text);
        Assert.Contains("\"stream_options\"", gw.Seen.Last().Body);
        var unchanged = t.Call("provider", new { action = "applyCompat", route = "acme", model = "locked" }, true);
        var profile = unchanged.GetProperty("providers")[0].GetProperty("profile");
        Assert.True(profile.GetProperty("modelCompat").GetProperty("locked").GetProperty("supportsUsageInStreaming").GetBoolean());

        t.Call("provider", new
        {
            action = "save",
            route = "acme",
            profile = new
            {
                kind = "openai-compatible",
                displayName = "Acme Updated",
                baseURL = gw.Base + "v1",
                models = new object[] { new { id = "m1" }, new { id = "m2" } }
            }
        }, true);
        var m1AfterSave = (RouteModel)hub.Find("acme/m1")!;
        Assert.Equal("ok-m1", (await m1AfterSave.BeginAsync(SampleTurn(), _ => { }, default)).Text);
        Assert.Equal(8, gw.Seen.Count);
        Assert.Contains("\"stream_options\"", gw.Seen.ToArray()[7].Body);
    }

    [Fact]
    public async Task R9_NeverRetriesAfterEmittedOutput_WhileSseFirstEventBeforeEmitFallsBackWithZeroByteLoss()
    {
        // Case A: emits text chunk first, THEN sends SSE error naming stream_options -> MUST NOT retry (R-9)
        await using var gwMidError = new StrictGateway((_, _) =>
        {
            var stream =
                SseData(new { choices = new[] { new { index = 0, delta = new { content = "已输出分片" } } } }) +
                "event: error\n" + SseData(new { message = "Unsupported parameter: 'stream_options'" });
            return (200, "text/event-stream", stream);
        });

        await using var t1 = new TestSession();
        await t1.Desk.DisposeAsync();
        var hub1 = new ProviderHub(t1.App, _ => new FixtureSecret());
        t1.Desk = new AgentDesk(t1.App, [new PracticeModel()], directory: hub1);
        t1.Call("provider", new
        {
            action = "save",
            route = "mid",
            profile = new
            {
                kind = "openai-compatible",
                baseURL = gwMidError.Base + "v1",
                retryPolicy = new { mode = "normal", maxRetries = 0 },
                models = new object[] { new { id = "m1" } }
            }
        }, true);

        var shown = new List<string>();
        var err = await Assert.ThrowsAsync<ModelError>(() =>
            ((RouteModel)hub1.Find("mid/m1")!).BeginAsync(SampleTurn(), shown.Add, default));
        Assert.Equal("SERVER", err.Code);
        Assert.False(err.Settled);
        Assert.Equal(["已输出分片"], shown);
        Assert.Single(gwMidError.Seen); // strictly zero retry after emitted

        // Case B (#227 + #282): native cache_control rejected on VERY FIRST SSE event (before emission) -> strips & retries
        await using var gwSseFirst = new StrictGateway((path, root) =>
        {
            if (root.GetRawText().Contains("\"cache_control\"", StringComparison.Ordinal))
            {
                var sseErr = SseData(new
                {
                    error = new { message = "messages[0].system.cache_control — Extra inputs are not permitted", type = "invalid_request_error" }
                });
                return (200, "text/event-stream", sseErr);
            }
            var multiChunk =
                SseData(new { choices = new[] { new { index = 0, delta = new { content = "第一段" } } } }) +
                SseData(new { choices = new[] { new { index = 0, delta = new { content = "第二段" }, finish_reason = "stop" } } }) +
                "data: [DONE]\n\n";
            return (200, "text/event-stream", multiChunk);
        });

        await using var t2 = new TestSession();
        await t2.Desk.DisposeAsync();
        var hub2 = new ProviderHub(t2.App, _ => new FixtureSecret());
        t2.Desk = new AgentDesk(t2.App, [new PracticeModel()], directory: hub2);
        t2.Call("provider", new
        {
            action = "save",
            route = "sse",
            profile = new
            {
                kind = "openai-compatible",
                baseURL = gwSseFirst.Base + "v1",
                models = new object[] { new { id = "m1" } }
            }
        }, true);

        var chunks = new List<string>();
        var reply = await ((RouteModel)hub2.Find("sse/m1")!).BeginAsync(SampleTurn(), chunks.Add, default);
        Assert.Equal("第一段第二段", reply.Text);
        Assert.Equal(["第一段", "第二段"], chunks);
        Assert.Equal(2, gwSseFirst.Seen.Count);
        Assert.Contains("\"cache_control\"", gwSseFirst.Seen.ToArray()[0].Body);
        Assert.DoesNotContain("\"cache_control\"", gwSseFirst.Seen.ToArray()[1].Body);
        Assert.Equal(0, hub2.FailureCount("sse/m1"));
    }

    [Fact]
    public async Task ExplicitCompatLocksAreNeverOverridden()
    {
        await using var gw = new StrictGateway((_, _) =>
            (400, "application/json", "does not support parameters: ['stream_options', 'tool_choice', 'reasoning_effort', 'cache_control']"));

        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);

        t.Call("provider", new
        {
            action = "save",
            route = "locked",
            profile = new
            {
                kind = "openai-compatible",
                baseURL = gw.Base + "v1",
                compat = new
                {
                    supportsUsageInStreaming = true,
                    supportsToolChoiceAuto = true,
                    supportsReasoningEffort = true,
                    supportsCacheControl = true
                },
                models = new object[]
                {
                    new { id = "m1", reasoningEfforts = new[] { "high" }, defaultReasoningEffort = "high" }
                }
            }
        }, true);

        var err = await Assert.ThrowsAsync<ModelError>(() =>
            ((RouteModel)hub.Find("locked/m1", "high")!).BeginAsync(SampleTurn(tools: [Contracts.Read]), _ => { }, default));
        Assert.Equal("MODEL_ERROR", err.Code);
        Assert.Single(gw.Seen); // never dropped or retried

        var view = t.Call("providers", new { }, true);
        var p = view.GetProperty("providers").EnumerateArray().Single(x => x.GetProperty("route").GetString() == "locked");
        Assert.Empty(p.GetProperty("refusedFallbacks").EnumerateArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnthropicWire_DropsNativeCacheControlAndThinkingWhenRefused_AndSolidifiesCompat(bool untypedSse)
    {
        await using var gw = new StrictGateway((path, root) =>
        {
            if (root.GetRawText().Contains("\"cache_control\"", StringComparison.Ordinal))
                return untypedSse
                    ? (200, "text/event-stream", SseData(new { error = new { message = "Unknown parameter: cache_control" } }))
                    : (422, "application/json", """{"detail":[{"type":"extra_forbidden","loc":["body","system",0,"cache_control"],"msg":"Extra inputs are not permitted"}]}""");
            if (root.TryGetProperty("thinking", out _))
                return (400, "application/json", "Unknown parameter: 'thinking'");
            return (200, "text/event-stream", AnthropicOkStream("Anthropic降级成功"));
        });

        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);

        t.Call("provider", new
        {
            action = "save",
            route = "claude-gw",
            profile = new
            {
                kind = "openai-compatible",
                api = Protocols.Messages,
                baseURL = gw.Base + "v1",
                models = new object[]
                {
                    new { id = "c1", reasoningEfforts = new[] { "low", "high" }, defaultReasoningEffort = "low" }
                }
            }
        }, true);

        var reply = await ((RouteModel)hub.Find("claude-gw/c1", "low")!).BeginAsync(SampleTurn(), _ => { }, default);
        Assert.Equal("Anthropic降级成功", reply.Text);
        Assert.Equal(3, gw.Seen.Count);
        var seen = gw.Seen.ToArray();
        Assert.Contains("\"cache_control\"", seen[0].Body);
        Assert.DoesNotContain("\"cache_control\"", seen[1].Body);
        // When cache_control is dropped, system reverts cleanly to a plain string
        using (var retryDoc = JsonDocument.Parse(seen[1].Body))
            Assert.Equal(JsonValueKind.String, retryDoc.RootElement.GetProperty("system").ValueKind);
        Assert.Contains("\"thinking\"", seen[1].Body);
        Assert.DoesNotContain("\"thinking\"", seen[2].Body);

        // Settings page sees cache_control + thinking and one-click applyCompat persists supportsCacheControl: false + thinkingFormat: "none"
        var before = t.Call("providers", new { }, true).GetProperty("providers").EnumerateArray().Single();
        var fb = Assert.Single(before.GetProperty("refusedFallbacks").EnumerateArray());
        Assert.Equal(["cache_control", "thinking"], fb.GetProperty("fields").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.False(fb.GetProperty("compatPatch").GetProperty("supportsCacheControl").GetBoolean());
        Assert.Equal("none", fb.GetProperty("compatPatch").GetProperty("thinkingFormat").GetString());

        var after = t.Call("provider", new { action = "applyCompat", route = "claude-gw", model = "c1" }, true);
        var pAfter = after.GetProperty("providers").EnumerateArray().Single();
        Assert.Empty(pAfter.GetProperty("refusedFallbacks").EnumerateArray());
        var c1Compat = pAfter.GetProperty("profile").GetProperty("modelCompat").GetProperty("c1");
        Assert.False(c1Compat.GetProperty("supportsCacheControl").GetBoolean());
        Assert.Equal("none", c1Compat.GetProperty("thinkingFormat").GetString());

        await using var reloaded = new ProviderHub(t.App, _ => new FixtureSecret());
        var countBefore = gw.Seen.Count;
        Assert.Equal("Anthropic降级成功", (await ((RouteModel)reloaded.Find("claude-gw/c1")!).BeginAsync(SampleTurn(), _ => { }, default)).Text);
        Assert.Equal(countBefore + 1, gw.Seen.Count);
        var reloadedBody = gw.Seen.ToArray().Last().Body;
        Assert.DoesNotContain("\"cache_control\"", reloadedBody);
        Assert.DoesNotContain("\"thinking\"", reloadedBody);
    }

    [Theory]
    [InlineData("output_config", "thinking")]
    [InlineData("thinking", "output_config")]
    public async Task DeepSeekMessages_ApplyCompatKeepsTheAcceptedSibling(string refused, string accepted)
    {
        await using var gw = new StrictGateway((path, root) =>
            root.TryGetProperty(refused, out _)
                ? (400, "application/json", $"Unknown parameter: '{refused}'")
                : (200, "text/event-stream", AnthropicOkStream()));
        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);
        t.Call("provider", new
        {
            action = "save", route = "ds-gw",
            profile = new
            {
                kind = "deepseek", api = Protocols.Messages, baseURL = gw.Base + "v1",
                models = new[] { new { id = "ds", reasoningEfforts = new[] { "off", "low", "high", "max" }, defaultReasoningEffort = "high" } }
            }
        }, true);
        await ((RouteModel)hub.Find("ds-gw/ds")!).BeginAsync(SampleTurn(), _ => { }, default);
        Assert.Equal(2, gw.Seen.Count);
        t.Call("provider", new { action = "applyCompat", route = "ds-gw", model = "ds" }, true);

        await using var reloaded = new ProviderHub(t.App, _ => new FixtureSecret());
        var model = (RouteModel)reloaded.Find("ds-gw/ds", "low")!;
        if (refused == "output_config")
            Assert.Equal(["off", "high"], model.Descriptor.ReasoningEfforts.ToArray());
        else
            Assert.Equal(["off", "low", "high", "max"], model.Descriptor.ReasoningEfforts.ToArray());
        await model.BeginAsync(SampleTurn(), _ => { }, default);
        Assert.Equal(3, gw.Seen.Count);
        foreach (var request in gw.Seen.Skip(1))
        {
            using var body = JsonDocument.Parse(request.Body);
            Assert.True(body.RootElement.TryGetProperty(accepted, out var kept));
            if (accepted == "thinking")
                Assert.Equal("enabled", kept.GetProperty("type").GetString());
            Assert.False(body.RootElement.TryGetProperty(refused, out _));
        }
    }

    [Fact]
    public async Task SwitchOnly_OffOnlySourceAlwaysSendsDisabled()
    {
        await using var gw = new StrictGateway((path, root) => (200, "text/event-stream", AnthropicOkStream()));
        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);
        t.Call("provider", new
        {
            action = "save", route = "ds-gw",
            profile = new
            {
                kind = "deepseek", api = Protocols.Messages, baseURL = gw.Base + "v1",
                models = new[] { new { id = "ds", reasoningEfforts = new[] { "off" } } },
                modelCompat = new { ds = new { supportsReasoningEffort = false } }
            }
        }, true);
        foreach (var wanted in new string?[] { "high", null, "" })
        {
            var model = (RouteModel)hub.Find("ds-gw/ds", wanted)!;
            await model.BeginAsync(SampleTurn(), _ => { }, default);
            using var body = JsonDocument.Parse(gw.Seen.Last().Body);
            Assert.Equal("disabled", body.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task SwitchOnly_PreservesSavedEnabledPreferenceWhenModelDefaultsOff()
    {
        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);
        var models = new[] { new { id = "ds", reasoningEfforts = new[] { "off", "low", "high" }, defaultReasoningEffort = "off" } };
        var profile = new { kind = "deepseek", api = Protocols.Messages, baseURL = "http://127.0.0.1:32109/v1", models };
        t.Call("provider", new { action = "save", route = "ds-gw", profile }, true);
        void SelectHigh() => t.Call("route", new
        {
            session = t.Id, expected = t.Snapshot().GetProperty("seq").GetInt64(),
            model = "ds-gw/ds", references = Array.Empty<long>(), external = true,
            reasoningEffort = "high", setReasoningEffort = true
        }, true);
        SelectHigh();
        t.Call("provider", new
        {
            action = "save", route = "ds-gw",
            profile = new { profile.kind, profile.api, profile.baseURL, models, modelCompat = new { ds = new { supportsReasoningEffort = false } } }
        }, true);
        Assert.False(t.Snapshot().GetProperty("authorized").GetBoolean());
        SelectHigh();
        Assert.True(t.Snapshot().GetProperty("authorized").GetBoolean());
        await using (var reloaded = new ProviderHub(t.App, _ => new FixtureSecret()))
        {
            Assert.Equal("high", reloaded.Default?.ReasoningEffort);
            Assert.Equal("low", ((RouteModel)reloaded.Find("ds-gw/ds", reloaded.Default?.ReasoningEffort)!).Effort);
            Assert.Equal("low", ((RouteModel)reloaded.Find("ds-gw/ds")!).Effort);
        }
        t.Call("provider", new { action = "save", route = "ds-gw", profile }, true);
        Assert.Equal("high", hub.Default?.ReasoningEffort);
    }

    [Theory]
    [InlineData(Protocols.Messages, "output_config")]
    [InlineData(Protocols.Chat, "reasoning_effort")]
    public async Task SavingThinkingWhileOff_StillAllowsFirstEffortRefusal(string api, string effortField)
    {
        await using var gw = new StrictGateway((path, root) =>
        {
            if (root.TryGetProperty("thinking", out _))
                return (400, "application/json", "Unknown field: thinking");
            if (root.TryGetProperty(effortField, out _))
                return (400, "application/json", $"Unknown field: {effortField}");
            return (200, "text/event-stream", api == Protocols.Messages ? AnthropicOkStream() : ChatOkStream("ok"));
        });
        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);
        t.Call("provider", new
        {
            action = "save", route = "ds-gw",
            profile = new
            {
                kind = "deepseek", api, baseURL = gw.Base + "v1",
                models = new[] { new { id = "ds", reasoningEfforts = new[] { "off", "high" } } }
            }
        }, true);
        await ((RouteModel)hub.Find("ds-gw/ds", "off")!).BeginAsync(SampleTurn(), _ => { }, default);
        t.Call("provider", new { action = "applyCompat", route = "ds-gw", model = "ds" }, true);
        await ((RouteModel)hub.Find("ds-gw/ds", "high")!).BeginAsync(SampleTurn(), _ => { }, default);
        var sent = gw.Seen.ToArray();
        Assert.Equal(4, sent.Length);
        Assert.Contains(effortField, sent[2].Body);
        Assert.DoesNotContain(effortField, sent[3].Body);
    }

    [Fact]
    public async Task ApplyCompat_PersistsModelCompatClearsMemoryAndSurvivesHubReload()
    {
        await using var gw = new StrictGateway((path, root) =>
        {
            if (root.TryGetProperty("stream_options", out _))
                return (400, "application/json", "Unsupported parameter: 'stream_options'");
            if (root.TryGetProperty("tool_choice", out _))
                return (422, "application/json", "tool_choice: Extra inputs are not permitted");
            return (200, "text/event-stream", ChatOkStream("固化成功"));
        });

        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        var hub = new ProviderHub(t.App, _ => new FixtureSecret());
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: hub);

        t.Call("provider", new
        {
            action = "save",
            route = "acme",
            profile = new
            {
                kind = "openai-compatible",
                baseURL = gw.Base + "v1",
                models = new object[] { new { id = "m1" }, new { id = "m2" } }
            }
        }, true);

        // Learn auto-drops for both m1 (stream_options + tool_choice) and m2 (stream_options)
        await ((RouteModel)hub.Find("acme/m1")!).BeginAsync(SampleTurn(tools: [Contracts.Read]), _ => { }, default);
        await ((RouteModel)hub.Find("acme/m2")!).BeginAsync(SampleTurn(), _ => { }, default);

        var before = t.Call("providers", new { }, true).GetProperty("providers").EnumerateArray().Single();
        Assert.Equal(2, before.GetProperty("refusedFallbacks").GetArrayLength());

        // One-click solidify m1 -> persists modelCompat.m1, clears m1 from in-memory fallbacks, keeps sibling m2
        var after = t.Call("provider", new { action = "applyCompat", route = "acme", model = "m1" }, true);
        var acmeAfter = after.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("route").GetString() == "acme");
        var remaining = acmeAfter.GetProperty("refusedFallbacks").EnumerateArray().ToArray();
        var sibling = Assert.Single(remaining);
        Assert.Equal("m2", sibling.GetProperty("model").GetString());

        var m1Compat = acmeAfter.GetProperty("profile").GetProperty("modelCompat").GetProperty("m1");
        Assert.False(m1Compat.GetProperty("supportsUsageInStreaming").GetBoolean());
        Assert.False(m1Compat.GetProperty("supportsToolChoiceAuto").GetBoolean());

        // Reload a brand-new ProviderHub from disk (zero in-process memory) -> m1 omits both fields on 1st HTTP call
        await using var reloaded = new ProviderHub(t.App, _ => new FixtureSecret());
        var countBefore = gw.Seen.Count;
        var reply = await ((RouteModel)reloaded.Find("acme/m1")!).BeginAsync(SampleTurn(tools: [Contracts.Read]), _ => { }, default);
        Assert.Equal("固化成功", reply.Text);
        Assert.Equal(countBefore + 1, gw.Seen.Count); // zero retry needed after reload
        var reloadedBody = gw.Seen.ToArray().Last().Body;
        Assert.DoesNotContain("\"stream_options\"", reloadedBody);
        Assert.DoesNotContain("\"tool_choice\"", reloadedBody);
    }
}
