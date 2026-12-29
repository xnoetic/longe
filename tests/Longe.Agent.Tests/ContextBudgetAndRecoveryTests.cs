using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;

namespace Longe.Agent.Tests;

// D-111 · R-9 · R-10 · #299 · #300 · #301.
// Integration tests for unified dynamic max_tokens budget, bounded single-step overflow compaction
// recovery, and budgeted recent-tail retention on real AgentDesk, ProviderHub, RouteModel,
// GroupModel, TaskDriver, and ContextView.
public sealed class ContextBudgetAndRecoveryTests
{
    private sealed class SwitchableStorageGate : IStorageGate
    {
        internal bool Paused;
        public bool AllowsRequest => !Paused;
        public bool AllowsAutomatic => !Paused;
        public bool AllowsChange => !Paused;
        public bool Report(Exception error, string domain) => Paused;
    }

    private sealed class ScriptedHttpProvider : IAsyncDisposable
    {
        private readonly HttpListener server;
        private readonly Task loop;
        private volatile bool closing;
        internal readonly Uri Base;
        internal readonly ConcurrentQueue<string> Bodies = new();
        internal readonly Func<int, string, (int Status, string Body, string ContentType)> Handler;
        private int count;

        internal ScriptedHttpProvider(Func<int, string, (int Status, string Body, string ContentType)> handler)
        {
            Handler = handler;
            (server, Base) = LoopbackHttpFixture.Start();
            loop = Task.Run(async () =>
            {
                try
                {
                    while (!closing && server.IsListening)
                    {
                        var ctx = await server.GetContextAsync();
                        using var res = ctx.Response;
                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        var reqBody = await reader.ReadToEndAsync();
                        Bodies.Enqueue(reqBody);
                        var callIndex = Interlocked.Increment(ref count);
                        var (status, body, contentType) = Handler(callIndex, reqBody);
                        res.StatusCode = status;
                        res.ContentType = contentType;
                        var bytes = Wire.Utf8.GetBytes(body);
                        await res.OutputStream.WriteAsync(bytes);
                    }
                }
                catch (Exception ex) when (closing && ex is (HttpListenerException or ObjectDisposedException)) { }
            });
        }

        public async ValueTask DisposeAsync()
        {
            closing = true;
            try { server.Close(); } catch (HttpListenerException) { }
            await loop;
        }
    }

    private static string ChatOkSse(string text, int promptTokens = 100, int completionTokens = 20) =>
        "data: " + TestWire.Text(new
        {
            choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = "stop" } },
            usage = new { prompt_tokens = promptTokens, completion_tokens = completionTokens }
        }) + "\n\ndata: [DONE]\n\n";

    private static string ChatLengthTruncatedSse(string partial, int promptTokens = 1200, int completionTokens = 500) =>
        "data: " + TestWire.Text(new
        {
            choices = new[] { new { index = 0, delta = new { content = partial }, finish_reason = "length" } },
            usage = new { prompt_tokens = promptTokens, completion_tokens = completionTokens }
        }) + "\n\ndata: [DONE]\n\n";

    private static string ChatUnsettledTruncatedSse(string partial) =>
        "data: " + TestWire.Text(new
        {
            choices = new[] { new { index = 0, delta = new { content = partial } } }
        }) + "\n\n";

    private static string AnthropicOkSse(string text, int inputTokens = 100, int outputTokens = 20) =>
        "event: message_start\ndata: " + TestWire.Text(new { type = "message_start", message = new { usage = new { input_tokens = inputTokens, output_tokens = 1 } } }) + "\n\n" +
        "event: content_block_start\ndata: " + TestWire.Text(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }) + "\n\n" +
        "event: content_block_delta\ndata: " + TestWire.Text(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } }) + "\n\n" +
        "event: content_block_stop\ndata: " + TestWire.Text(new { type = "content_block_stop", index = 0 }) + "\n\n" +
        "event: message_delta\ndata: " + TestWire.Text(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = outputTokens } }) + "\n\n" +
        "event: message_stop\ndata: " + TestWire.Text(new { type = "message_stop" }) + "\n\n";

    private static string AnthropicMaxTokensSse(string partial, int inputTokens = 1200, int outputTokens = 2048) =>
        "event: message_start\ndata: " + TestWire.Text(new { type = "message_start", message = new { usage = new { input_tokens = inputTokens, output_tokens = 1 } } }) + "\n\n" +
        "event: content_block_start\ndata: " + TestWire.Text(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }) + "\n\n" +
        "event: content_block_delta\ndata: " + TestWire.Text(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = partial } }) + "\n\n" +
        "event: content_block_stop\ndata: " + TestWire.Text(new { type = "content_block_stop", index = 0 }) + "\n\n" +
        "event: message_delta\ndata: " + TestWire.Text(new { type = "message_delta", delta = new { stop_reason = "max_tokens" }, usage = new { output_tokens = outputTokens } }) + "\n\n" +
        "event: message_stop\ndata: " + TestWire.Text(new { type = "message_stop" }) + "\n\n";

    private static async Task<TestSession> CreateProviderDesk(
        ScriptedHttpProvider provider,
        string api,
        int contextWindow,
        int maxTokens,
        int maxRetries = 5,
        string[]? reasoningEfforts = null,
        string? defaultEffort = null,
        IStorageGate? storage = null,
        bool projectTools = false)
    {
        var t = new TestSession();
        await t.Desk.DisposeAsync();
        var binding = storage == null ? t.App : t.App with { Storage = storage };
        t.Desk = new AgentDesk(binding, [new PracticeModel()],
            directory: new ProviderHub(binding, _ => new FixtureSecret()),
            workspaceTools: projectTools);
        if (projectTools)
        {
            t.Id = Wire.Id();
            t.Call("create", new { session = t.Id });
        }
        var kind = api == Protocols.Messages ? "anthropic" : "openai-compatible";
        var baseUrl = api == Protocols.Messages ? provider.Base.AbsoluteUri.TrimEnd('/') : provider.Base + "v1";
        var modelObj = reasoningEfforts is { Length: > 0 }
            ? (object)new { id = "m1", contextWindow, maxTokens, reasoningEfforts, defaultReasoningEffort = defaultEffort }
            : new { id = "m1", contextWindow, maxTokens };
        t.Call("provider", new
        {
            action = "save",
            route = "gw",
            profile = new
            {
                kind,
                api,
                baseURL = baseUrl,
                retryPolicy = new { maxRetries },
                models = new[] { modelObj }
            }
        }, true);
        t.Route("gw/m1", [], true);
        return t;
    }

    // =========================================================================
    // #299: Dynamic per-request max_tokens, unified 3-site budget, Anthropic thinking floor, cache stability
    // =========================================================================

    [Fact]
    public async Task Issue299_DynamicMaxTokensClampsNearCapacityAndRecordsBothCeilingsInTrace()
    {
        // Window = 16,000, declared max_tokens = 10,000:
        // outputFloor = 2,048; safetyMargin = 800; fixedHeadroom = 4,000; effectiveMaxInput = 12,000.
        // Note: old W/2 formula would have capped maxInput at 8,000!
        await using var provider = new ScriptedHttpProvider((call, _) =>
            (200, AnthropicOkSse($"ok-{call}"), "text/event-stream"));
        await using var t = await CreateProviderDesk(
            provider, Protocols.Messages, contextWindow: 16_000, maxTokens: 10_000,
            reasoningEfforts: ["low", "medium", "high"], defaultEffort: "high");

        // Turn 1: short input (~2,200 tok <= 5,200 clamp threshold) -> unclamped (effectiveMaxTokens == 10,000).
        t.Send("short hello");
        Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());

        var body1 = JsonDocument.Parse(provider.Bodies.ElementAt(0)).RootElement;
        var intent1 = t.Notes("modelIntent").ElementAt(0).GetProperty("options");
        Assert.Equal(10_000, intent1.GetProperty("reserve").GetInt32());
        Assert.Equal(10_000, intent1.GetProperty("effectiveMaxTokens").GetInt32());
        Assert.False(intent1.GetProperty("maxTokensClamped").GetBoolean());
        Assert.Equal(10_000, body1.GetProperty("max_tokens").GetInt32());

        // Turn 2: ~7,500 tokens of ASCII (~22,500 chars) -> total ~9,800 tok fits in 12,000 (> old 8,000!),
        // and dynamically clamps max_tokens below 10,000 while keeping Anthropic thinking budget >= 1,024!
        t.Send("PAYLOAD " + new string('a', 22_500));
        Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());

        var body2 = JsonDocument.Parse(provider.Bodies.ElementAt(1)).RootElement;
        var intent2 = t.Notes("modelIntent").ElementAt(1).GetProperty("options");
        var sentMaxTokens = body2.GetProperty("max_tokens").GetInt32();
        var est2 = intent2.GetProperty("estimatedInput").GetInt32();
        var expectedBudget = ContextBudgetCore.EvaluateBudget(16_000, 10_000, est2);
        Assert.True(expectedBudget.Fits);
        Assert.True(expectedBudget.WasClamped);
        Assert.Equal(10_000, intent2.GetProperty("reserve").GetInt32());
        Assert.Equal(expectedBudget.EffectiveMaxTokens, intent2.GetProperty("effectiveMaxTokens").GetInt32());
        Assert.True(intent2.GetProperty("maxTokensClamped").GetBoolean());
        Assert.Equal(expectedBudget.EffectiveMaxTokens, sentMaxTokens);
        Assert.InRange(sentMaxTokens, 2_048, 9_999);
        // Anthropic thinking budget = min(Budget(high), max_tokens - 1024) >= 1024.
        Assert.Equal("enabled", body2.GetProperty("thinking").GetProperty("type").GetString());
        Assert.True(body2.GetProperty("thinking").GetProperty("budget_tokens").GetInt32() >= 1_024);
    }

    [Fact]
    public async Task Issue299_ShortenStaysOnHardLineToPreservePromptCachePrefix()
    {
        // Local replay observation comparing prefix stability before vs after crossing EffectiveMaxInput:
        // While inside EffectiveMaxInput (even when max_tokens IS dynamically clamped), ProjectWork.Shorten
        // must NOT rewrite earlier tool outputs, preserving the exact serialized prefix for #227 prompt caching.
        // Only once estimatedInput exceeds EffectiveMaxInput does Shorten evict older tool output.
        var projectDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "longe-299-cache-" + Wire.Id())).FullName;
        try
        {
            var f1Content = "PREFIX_STABLE_ALPHA\n" + string.Join('\n', Enumerable.Range(0, 75).Select(i => $"line1-{i:000} " + new string('x', 150)));
            var f2Content = "SECOND_CHUNK_BETA\n" + string.Join('\n', Enumerable.Range(0, 95).Select(i => $"line2-{i:000} " + new string('y', 150)));
            File.WriteAllText(Path.Combine(projectDir, "f1.txt"), f1Content, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(projectDir, "f2.txt"), f2Content, new UTF8Encoding(false));

            // Window = 16,000, declared max_tokens = 10,000 -> effectiveMaxInput = 12,000 (clamp starts at 5,200 tok).
            // Step 1 reads f1.txt (~4,000 tok) -> Step 2 total ~8,500 tok (clamped max_tokens, FITS -> prefix UNTOUCHED!).
            // Step 2 reads f2.txt (~5,000 tok) -> Step 3 total ~13,500 tok (> 12,000 -> Shorten omits f1.txt, ~9,500 tok FITS!).
            await using var provider = new ScriptedHttpProvider((call, _) =>
            {
                if (call == 1)
                {
                    var sse = "data: " + TestWire.Text(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                index = 0,
                                delta = new
                                {
                                    tool_calls = new[]
                                    {
                                        new { index = 0, id = "call_1", type = "function", function = new { name = "read_file", arguments = "{\"path\":\"f1.txt\"}" } }
                                    }
                                },
                                finish_reason = "tool_calls"
                            }
                        },
                        // #309. The calibrated base plus f1 must cross the 5,200-token clamp threshold.
                        usage = new { prompt_tokens = 4_000, completion_tokens = 20 }
                    }) + "\n\ndata: [DONE]\n\n";
                    return (200, sse, "text/event-stream");
                }
                if (call == 2)
                {
                    var sse = "data: " + TestWire.Text(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                index = 0,
                                delta = new
                                {
                                    tool_calls = new[]
                                    {
                                        new { index = 0, id = "call_2", type = "function", function = new { name = "read_file", arguments = "{\"path\":\"f2.txt\"}" } }
                                    }
                                },
                                finish_reason = "tool_calls"
                            }
                        },
                        usage = new { prompt_tokens = 8500, completion_tokens = 20 }
                    }) + "\n\ndata: [DONE]\n\n";
                    return (200, sse, "text/event-stream");
                }
                return (200, ChatOkSse("done reading"), "text/event-stream");
            });

            await using var t = await CreateProviderDesk(
                provider, Protocols.Chat, contextWindow: 16_000, maxTokens: 10_000, projectTools: true);
            t.Call("project", new { session = t.Id, expected = t.Seq, root = projectDir }, true);

            t.Send("read both files");
            var finalSnap = await t.Wait();
            Assert.Equal("completed", finalSnap.GetProperty("phase").GetString());

            var sentBodies = provider.Bodies.ToArray();
            Assert.Equal(3, sentBodies.Length);

            // Step 2: dynamically clamped (< 10000), but still fits -> f1.txt prefix intact & cache_control preserved!
            var step2Doc = JsonDocument.Parse(sentBodies[1]).RootElement;
            var option=t.Notes("modelIntent").ElementAt(1).GetProperty("options");
            Assert.True(option.GetProperty("context").GetProperty("anchored").GetBoolean());
            Assert.Equal(option.GetProperty("estimatedInput").GetInt32(),option.GetProperty("context").GetProperty("input").GetInt32());
            Assert.Equal(12_000,option.GetProperty("effectiveMaxInput").GetInt32());
            Assert.Equal(ContextBudgetCore.EvaluateBudget(16_000,10_000,option.GetProperty("estimatedInput").GetInt32()).EffectiveMaxTokens,
                step2Doc.GetProperty("max_tokens").GetInt32());
            Assert.True(step2Doc.GetProperty("max_tokens").GetInt32() < 10_000);
            Assert.Contains("PREFIX_STABLE_ALPHA", sentBodies[1]);
            Assert.Contains("\"cache_control\"", sentBodies[1]);

            // Step 3: crossed 12,000 hard line -> Shorten omitted earlier f1.txt output while keeping f2.txt intact!
            Assert.DoesNotContain("PREFIX_STABLE_ALPHA", sentBodies[2]);
            Assert.Contains("较早的工具结果已省略", sentBodies[2]);
            Assert.Contains("SECOND_CHUNK_BETA", sentBodies[2]);
        }
        finally
        {
            if (Directory.Exists(projectDir)) Directory.Delete(projectDir, true);
        }
    }

    // An accepted plan starts its own task outside Submit. It must see the same window: the declared output ceiling
    // is no longer half the window at most, so "capacity minus reserve" would leave the project instructions 150 bytes,
    // and a route's sources are compared in tokens, so Chinese history does not count three times.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue299_AcceptedPlanTaskUsesTheSameBudgetAsSubmit(bool grouped)
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "longe-299-plan-" + Wire.Id())).FullName;
        try
        {
            File.WriteAllText(Path.Combine(projectDir, "AGENTS.md"),
                "# Rules\n" + string.Concat(Enumerable.Repeat("- keep every line as it was\n", 40)) + "- END_OF_PINNED_RULES\n",
                new UTF8Encoding(false));
            var plan = "data: " + TestWire.Text(new
            {
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new
                                {
                                    index = 0, id = "p1", type = "function",
                                    function = new
                                    {
                                        name = ProjectPlan.Tool,
                                        arguments = TestWire.Text(new
                                        {
                                            goal = "整理说明", criteria = new[] { "完成整理" }, outOfScope = Array.Empty<string>(),
                                            plannedFiles = new[] { "a.txt" }, verifyCommands = Array.Empty<string>()
                                        })
                                    }
                                }
                            }
                        },
                        finish_reason = "tool_calls"
                    }
                },
                usage = new { prompt_tokens = 200, completion_tokens = 20 }
            }) + "\n\ndata: [DONE]\n\n";
            await using var provider = new ScriptedHttpProvider((call, _) =>
                (200, call == 1 ? plan : ChatOkSse("done"), "text/event-stream"));
            await using var t = await CreateProviderDesk(
                provider, Protocols.Chat, contextWindow: 64_000, maxTokens: 63_000, projectTools: true);
            if (grouped)
            {
                t.Call("provider", new
                {
                    action = "group",
                    group = new { id = "g1", name = "Route", strategy = "order", sources = new[] { new { provider = "gw", model = "m1" } } }
                }, true);
                t.Route("group:g1", [], true);
            }
            t.Call("project", new { session = t.Id, expected = t.Seq, root = projectDir }, true);
            t.Call("access", new { session = t.Id, expected = t.Seq, mode = "plan" }, true);

            t.Send("请先规划。" + new string('说', 14_000));
            var preview = await t.Wait("projectPlan");
            Assert.Contains("END_OF_PINNED_RULES", provider.Bodies.ElementAt(0));
            t.Call("decide", new
            {
                session = t.Id, task = t.Current, decision = preview.GetProperty("decision").GetString(),
                approve = true, mode = "ask", expectedKind = "projectPlan",
                planDigest = preview.GetProperty("digest").GetString(),
                expectedSeq = preview.GetProperty("expectedSeq").GetInt64(),
                permissionRevision = preview.GetProperty("permissionRevision").GetString(),
                generation = preview.GetProperty("generation").GetInt64()
            }, owner: true);
            Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
            Assert.Equal(2, provider.Bodies.Count);
            Assert.Contains("END_OF_PINNED_RULES", provider.Bodies.ElementAt(1));
        }
        finally
        {
            if (Directory.Exists(projectDir)) Directory.Delete(projectDir, true);
        }
    }

    [Fact]
    public void Issue299_ThreeCallSitesAgreeOn128kModelWith64kDeclaredOutput()
    {
        // RouteModel, ProviderHub.Facts (GroupPicker), and TaskDriver (ContextBudgetCore.EvaluateProfile)
        // must agree on identical capacity=128,000, declaredMaxOutput=64,000, input=80,000.
        var settings = ProviderSettings.Parse("""
            {"version":2,"providers":{
              "small":{"kind":"openai-compatible","baseURL":"https://small.example.com/v1",
                "models":[{"id":"m","contextWindow":64000,"maxTokens":32000}]},
              "wide":{"kind":"openai-compatible","baseURL":"https://wide.example.com/v1",
                "models":[{"id":"m","contextWindow":128000,"maxTokens":64000}]}
            },
            "groups":[{"id":"g1","name":"R","strategy":"order","sources":[
              {"provider":"small","model":"m"},{"provider":"wide","model":"m"}]}]}
            """u8.ToArray());
        var root = Path.Combine(Path.GetTempPath(), "longe-299-hub-" + Wire.Id());
        Directory.CreateDirectory(root);
        try
        {
            var binding = new DeskBinding("signed@owner", root, 1, "pkg", ["models@1"], "", (a, _) => { a(); return Task.CompletedTask; });
            var hub = new ProviderHub(binding, _ => new FixtureSecret());
            // Save both providers + group into hub.
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save",
                route = "small",
                profile = new { kind = "openai-compatible", baseURL = "http://127.0.0.1:1/v1", models = new[] { new { id = "m", contextWindow = 64_000, maxTokens = 32_000 } } }
            }, TestWire.Json));
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save",
                route = "wide",
                profile = new { kind = "openai-compatible", baseURL = "http://127.0.0.1:2/v1", models = new[] { new { id = "m", contextWindow = 128_000, maxTokens = 64_000 } } }
            }, TestWire.Json));
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "group",
                group = new
                {
                    id = "g1",
                    name = "R",
                    strategy = "order",
                    sources = new[] { new { provider = "small", model = "m" }, new { provider = "wide", model = "m" } }
                }
            }, TestWire.Json));

            var wide = (RouteModel)hub.Find("wide/m")!;
            var small = (RouteModel)hub.Find("small/m")!;
            Assert.True(wide.Profile.DynamicOutputCeiling);
            Assert.Equal(64_000, wide.Profile.Reserve);
            Assert.Equal(111_616, wide.Profile.MaxInput);
            Assert.Equal(48_000, small.Profile.MaxInput);

            // At 80,000 tokens: small does NOT fit (80k > 49,152), wide DOES fit (80k <= 111,616)!
            // Under old W/2 formula, wide would ALSO have been rejected because 80k + 64k > 128k!
            var group = (GroupModel)hub.Find("group:g1")!;
            var task = hub.Start(group, null, 80_000);
            Assert.Equal("wide/m", task.Current.Id);
            Assert.True(ContextBudgetCore.EvaluateProfile(
                wide.Profile.Capacity, wide.Profile.Reserve, wide.Profile.MaxInput, wide.Profile.DynamicOutputCeiling, 80_000).Fits);
            Assert.False(ContextBudgetCore.EvaluateProfile(
                small.Profile.Capacity, small.Profile.Reserve, small.Profile.MaxInput, small.Profile.DynamicOutputCeiling, 80_000).Fits);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // =========================================================================
    // #300: Bounded single-step overflow compaction recovery & all negative controls
    // =========================================================================

    [Fact]
    public async Task Issue300_CapacityOverflowCompactsAndRecoversOnceWithoutLeakingUpstream()
    {
        const string upstreamSecret = "UPSTREAM_SECRET_DETAIL context_length_exceeded limit=4096";
        var overflowTriggered = false;
        await using var provider = new ScriptedHttpProvider((call, body) =>
        {
            // First 6 turns establish history; turn 7 call 1 rejects with HTTP 400 context_length_exceeded!
            if (call == 7 && !overflowTriggered)
            {
                overflowTriggered = true;
                return (400, $"{{\"error\":{{\"message\":\"{upstreamSecret}\"}}}}", "application/json");
            }
            return (200, ChatOkSse($"reply-{call}"), "text/event-stream");
        });
        await using var t = await CreateProviderDesk(provider, Protocols.Chat, contextWindow: 16_000, maxTokens: 4_096);

        for (var i = 0; i < 6; i++)
        {
            t.Send($"turn-{i} " + new string('a', 1_200));
            Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        }

        // Turn 7 triggers provider CAPACITY -> compacts once -> retries once -> completes!
        t.Send("final question after overflow");
        var snap = await t.Wait();
        Assert.Equal("completed", snap.GetProperty("phase").GetString());
        Assert.Equal(8, provider.Bodies.Count);

        // Original failed attempt recorded with CAPACITY; retry note recorded with OVERFLOW_COMPACT_RETRY.
        var failed = Assert.Single(t.Notes("attemptFailed"));
        Assert.Equal("CAPACITY", failed.GetProperty("code").GetString());
        var retry = Assert.Single(t.Notes("retry"));
        Assert.Equal(ContextBudgetCore.OverflowCompactRetryCode, retry.GetProperty("code").GetString());
        Assert.Single(t.Notes("summary"));

        // Second request is strictly smaller than the rejected attempt.
        var bodies = provider.Bodies.ToArray();
        var records=t.Notes("modelIntent").ToArray();
        var attempts=records.Select(n=>n.GetProperty("options")).ToArray();
        Assert.True(attempts[6].GetProperty("context").GetProperty("anchored").GetBoolean());
        Assert.False(attempts[7].GetProperty("context").GetProperty("anchored").GetBoolean());
        // #309. The synthetic provider reports only 100 tokens on every prior success. The
        // rejected calibrated estimate is thus smaller than the compressed fresh estimate.
        // Net savings must compare two whole estimates; dispatch still obeys both output bounds.
        var rejected=attempts[6].GetProperty("estimatedInput").GetInt32();
        var resent=attempts[7].GetProperty("estimatedInput").GetInt32();
        Assert.True(rejected<resent);
        Assert.True(resent<records[6].GetProperty("meterBoundary").GetProperty("localInput").GetInt32());
        foreach (var i in new[]{6,7})
        {
            var budget=ContextBudgetCore.EvaluateBudget(16_000,4_096,attempts[i].GetProperty("estimatedInput").GetInt32());
            Assert.True(budget.Fits);
            Assert.Equal(budget.EffectiveMaxTokens,JsonDocument.Parse(bodies[i]).RootElement.GetProperty("max_tokens").GetInt32());
        }
        Assert.Equal(2,bodies[7].Split("<longe-runtime").Length);
        Assert.True(bodies[7].Length < bodies[6].Length);

        // Upstream raw error message MUST NEVER leak to journal or snapshot!
        Assert.DoesNotContain("UPSTREAM_SECRET_DETAIL", snap.GetRawText());
        Assert.DoesNotContain("context_length_exceeded", snap.GetRawText());
    }

    [Fact]
    public async Task Issue300_ClampedTruncatedRecoversOnceWhileUnclampedTruncatedAlwaysStops()
    {
        // Window = 10,000, declared = 8,000 -> effectiveMaxInput = 7,452, safetyMargin = 500.
        // Clamping starts as soon as estimatedInput > 1,500 (since 10,000 - 1,501 - 500 = 7,999 < 8,000).
        // Case A: Unclamped TRUNCATED WITH compressible history (40k window, 8k declared -> unclamped!) -> MUST STOP!
        await using var unclampedProvider = new ScriptedHttpProvider((call, _) =>
            call == 7
                ? (200, AnthropicMaxTokensSse("PARTIAL_KEPT_UNCLAMPED", 4_000, 8_000), "text/event-stream")
                : (200, AnthropicOkSse($"ok-{call}"), "text/event-stream"));
        await using var t1 = await CreateProviderDesk(unclampedProvider, Protocols.Messages, contextWindow: 40_000, maxTokens: 8_000);
        for (var i = 0; i < 6; i++)
        {
            t1.Send($"unclamped-hist-{i} " + new string('u', 1_200));
            Assert.Equal("completed", (await t1.Wait()).GetProperty("phase").GetString());
        }
        t1.Send("unclamped truncation probe");
        var s1 = await t1.Wait();
        Assert.Equal("failed", s1.GetProperty("phase").GetString());
        Assert.Equal(7, unclampedProvider.Bodies.Count);
        Assert.False(t1.Notes("modelIntent").Last().GetProperty("options").GetProperty("maxTokensClamped").GetBoolean());
        Assert.Empty(t1.Notes("retry"));
        var fail1 = Assert.Single(t1.Notes("attemptFailed"));
        Assert.Equal("TRUNCATED", fail1.GetProperty("code").GetString());
        Assert.Equal("PARTIAL_KEPT_UNCLAMPED", fail1.GetProperty("text").GetString());

        // Case B: Clamped TRUNCATED (settled max_tokens when wasClamped == true) -> compacts & recovers ONCE!
        var truncTriggered = false;
        await using var clampedProvider = new ScriptedHttpProvider((call, _) =>
        {
            if (call == 6 && !truncTriggered)
            {
                truncTriggered = true;
                return (200, AnthropicMaxTokensSse("PARTIAL_CLAMPED", 5_500, 3_500), "text/event-stream");
            }
            // #309. A constant 100-token anchor would leave even the sixth request unclamped.
            // Report the growing prefix so this exercises a real clamped truncation and recovery.
            return (200, AnthropicOkSse($"ok-{call}",1_700+call*670), "text/event-stream");
        });
        await using var t2 = await CreateProviderDesk(clampedProvider, Protocols.Messages, contextWindow: 10_000, maxTokens: 8_000);
        for (var i = 0; i < 5; i++)
        {
            t2.Send($"hist-{i} " + new string('b', 1_800));
            Assert.Equal("completed", (await t2.Wait()).GetProperty("phase").GetString());
        }
        // Turn 6 has ~4,000 tokens -> wasClamped == true -> truncated -> compacts -> retries once -> completes!
        t2.Send("clamped turn " + new string('c', 1_800));
        var s2 = await t2.Wait();
        Assert.Equal("completed", s2.GetProperty("phase").GetString());
        Assert.Equal(7, clampedProvider.Bodies.Count);

        var intent6 = t2.Notes("modelIntent").ElementAt(5).GetProperty("options");
        var intent7 = t2.Notes("modelIntent").ElementAt(6).GetProperty("options");
        Assert.True(intent6.GetProperty("maxTokensClamped").GetBoolean());
        Assert.True(intent7.GetProperty("effectiveMaxTokens").GetInt32() > intent6.GetProperty("effectiveMaxTokens").GetInt32());
        Assert.Equal(ContextBudgetCore.OverflowCompactRetryCode, Assert.Single(t2.Notes("retry")).GetProperty("code").GetString());
        Assert.Equal("TRUNCATED", Assert.Single(t2.Notes("attemptFailed")).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Issue300_NegativeControlsStopWithoutResend()
    {
        // 1. Second overflow in same step MUST STOP (at most 1 recovery per step).
        await using var doubleOverflow = new ScriptedHttpProvider((call, _) =>
            call >= 7
                ? (400, "{\"error\":{\"message\":\"maximum context length exceeded\"}}", "application/json")
                : (200, ChatOkSse($"ok-{call}"), "text/event-stream"));
        await using var tDouble = await CreateProviderDesk(doubleOverflow, Protocols.Chat, contextWindow: 16_000, maxTokens: 4_096);
        for (var i = 0; i < 6; i++)
        {
            tDouble.Send($"h-{i} " + new string('x', 1_200));
            Assert.Equal("completed", (await tDouble.Wait()).GetProperty("phase").GetString());
        }
        tDouble.Send("triggers double overflow");
        var doubleSnap = await tDouble.Wait();
        Assert.Equal("failed", doubleSnap.GetProperty("phase").GetString());
        Assert.Equal(8, doubleOverflow.Bodies.Count); // 6 history + 1 initial + 1 recovery = 8, NEVER 9!
        Assert.Single(tDouble.Notes("retry"));

        // 2. AllowRetry == false (maxRetries: 0 / W13 billing batch) MUST STOP with ZERO resend!
        await using var noRetryProvider = new ScriptedHttpProvider((call, _) =>
            call == 7
                ? (400, "{\"error\":{\"message\":\"prompt is too long\"}}", "application/json")
                : (200, ChatOkSse($"ok-{call}"), "text/event-stream"));
        await using var tNoRetry = await CreateProviderDesk(noRetryProvider, Protocols.Chat, contextWindow: 16_000, maxTokens: 4_096, maxRetries: 0);
        for (var i = 0; i < 6; i++)
        {
            tNoRetry.Send($"nr-{i} " + new string('y', 1_200));
            Assert.Equal("completed", (await tNoRetry.Wait()).GetProperty("phase").GetString());
        }
        tNoRetry.Send("overflow with retries disabled");
        Assert.Equal("failed", (await tNoRetry.Wait()).GetProperty("phase").GetString());
        Assert.Equal(7, noRetryProvider.Bodies.Count);
        Assert.Empty(tNoRetry.Notes("retry"));

        // 3. STORAGE_PAUSED (AllowsAutomatic == false) MUST STOP with ZERO resend!
        var gate = new SwitchableStorageGate();
        await using var pausedProvider = new ScriptedHttpProvider((call, _) =>
        {
            if (call == 7)
            {
                gate.Paused = true;
                return (400, "{\"error\":{\"message\":\"too many tokens\"}}", "application/json");
            }
            return (200, ChatOkSse($"ok-{call}"), "text/event-stream");
        });
        await using var tPaused = await CreateProviderDesk(pausedProvider, Protocols.Chat, contextWindow: 16_000, maxTokens: 4_096, storage: gate);
        for (var i = 0; i < 6; i++)
        {
            tPaused.Send($"sp-{i} " + new string('z', 1_200));
            Assert.Equal("completed", (await tPaused.Wait()).GetProperty("phase").GetString());
        }
        tPaused.Send("overflow while storage pauses");
        var pausedSnap = await tPaused.Wait();
        Assert.NotEqual("completed", pausedSnap.GetProperty("phase").GetString());
        Assert.Equal(7, pausedProvider.Bodies.Count);
        Assert.Empty(tPaused.Notes("retry"));

        // 4. Unsettled TRUNCATED (mid-stream disconnect even when clamped) MUST STOP with ZERO resend!
        await using var unsettledProvider = new ScriptedHttpProvider((call, _) =>
            call == 6
                ? (200, ChatUnsettledTruncatedSse("HALF_STREAM"), "text/event-stream")
                : (200, ChatOkSse($"ok-{call}"), "text/event-stream"));
        await using var tUnsettled = await CreateProviderDesk(unsettledProvider, Protocols.Chat, contextWindow: 10_000, maxTokens: 8_000);
        for (var i = 0; i < 5; i++)
        {
            tUnsettled.Send($"us-{i} " + new string('w', 1_800));
            Assert.Equal("completed", (await tUnsettled.Wait()).GetProperty("phase").GetString());
        }
        tUnsettled.Send("clamped disconnect " + new string('w', 1_800));
        Assert.Equal("failed", (await tUnsettled.Wait()).GetProperty("phase").GetString());
        Assert.Equal(6, unsettledProvider.Bodies.Count);
        Assert.Empty(tUnsettled.Notes("retry"));

        // 5. No compressible history (NO_SAVING) MUST STOP with ZERO resend!
        await using var noSaveProvider = new ScriptedHttpProvider((_, _) =>
            (400, "{\"error\":{\"message\":\"context_length_exceeded\"}}", "application/json"));
        await using var tNoSave = await CreateProviderDesk(noSaveProvider, Protocols.Chat, contextWindow: 16_000, maxTokens: 4_096);
        tNoSave.Send("single tiny prompt");
        Assert.Equal("failed", (await tNoSave.Wait()).GetProperty("phase").GetString());
        Assert.Single(noSaveProvider.Bodies);
        Assert.Empty(tNoSave.Notes("retry"));
    }

    [Fact]
    public async Task Issue300_GroupModelOverflowRecoversOnSameSourceWithoutSwitchingModels()
    {
        var oneCalls = 0;
        await using var one = new ScriptedHttpProvider((call, _) =>
        {
            oneCalls++;
            if (call == 7)
                return (400, "{\"error\":{\"message\":\"prompt is too long\"}}", "application/json");
            return (200, ChatOkSse($"from-one-{call}"), "text/event-stream");
        });
        await using var two = new ScriptedHttpProvider((call, _) =>
            (200, ChatOkSse($"from-two-{call}"), "text/event-stream"));

        await using var t = new TestSession();
        await t.Desk.DisposeAsync();
        t.Desk = new AgentDesk(t.App, [new PracticeModel()], directory: new ProviderHub(t.App, _ => new FixtureSecret()));
        foreach (var (route, ep) in new[] { ("one", one), ("two", two) })
            t.Call("provider", new
            {
                action = "save",
                route,
                profile = new
                {
                    kind = "openai-compatible",
                    baseURL = ep.Base + "v1",
                    models = new[] { new { id = "m1", contextWindow = 16_000, maxTokens = 4_096 } }
                }
            }, true);
        t.Call("provider", new
        {
            action = "group",
            group = new
            {
                id = "g1",
                name = "Route",
                strategy = "order",
                autoSwitch = true,
                sources = new[] { new { provider = "one", model = "m1" }, new { provider = "two", model = "m1" } }
            }
        }, true);
        t.Route("group:g1", [], true);

        for (var i = 0; i < 6; i++)
        {
            t.Send($"g-hist-{i} " + new string('m', 1_200));
            Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        }
        t.Send("overflow on source one");
        var snap = await t.Wait();
        Assert.Equal("completed", snap.GetProperty("phase").GetString());
        Assert.Equal(8, oneCalls);
        Assert.Empty(two.Bodies); // MUST NOT auto-switch to source two on CAPACITY!
        Assert.DoesNotContain("SOURCE_SWITCH", snap.GetRawText());
        Assert.Equal(ContextBudgetCore.OverflowCompactRetryCode, Assert.Single(t.Notes("retry")).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Issue300_IntraTurnMultiStepToolsOverflowPrefersSafeBoundaryCheckpoint()
    {
        var projectDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "longe-300-cp-" + Wire.Id())).FullName;
        try
        {
            File.WriteAllText(Path.Combine(projectDir, "a.txt"), "ALPHA_TOOL_RESULT " + new string('a', 3_000), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(projectDir, "b.txt"), "BETA_TOOL_RESULT " + new string('b', 3_000), new UTF8Encoding(false));

            await using var provider = new ScriptedHttpProvider((call, _) =>
            {
                if (call == 1)
                {
                    var sse = "data: " + TestWire.Text(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                index = 0,
                                delta = new
                                {
                                    tool_calls = new[]
                                    {
                                        new { index = 0, id = "c1", type = "function", function = new { name = "read_file", arguments = "{\"path\":\"a.txt\"}" } }
                                    }
                                },
                                finish_reason = "tool_calls"
                            }
                        },
                        usage = new { prompt_tokens = 200, completion_tokens = 20 }
                    }) + "\n\ndata: [DONE]\n\n";
                    return (200, sse, "text/event-stream");
                }
                if (call == 2)
                {
                    var sse = "data: " + TestWire.Text(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                index = 0,
                                delta = new
                                {
                                    tool_calls = new[]
                                    {
                                        new { index = 0, id = "c2", type = "function", function = new { name = "read_file", arguments = "{\"path\":\"b.txt\"}" } }
                                    }
                                },
                                finish_reason = "tool_calls"
                            }
                        },
                        usage = new { prompt_tokens = 1_500, completion_tokens = 20 }
                    }) + "\n\ndata: [DONE]\n\n";
                    return (200, sse, "text/event-stream");
                }
                if (call == 3)
                {
                    // Simulate provider rejecting accumulated 2-step turn with HTTP 400 CAPACITY even though locally it fit!
                    return (400, "{\"error\":{\"message\":\"context_length_exceeded\"}}", "application/json");
                }
                return (200, ChatOkSse("recovered via turn checkpoint"), "text/event-stream");
            });

            await using var t = await CreateProviderDesk(
                provider, Protocols.Chat, contextWindow: 32_000, maxTokens: 4_096, projectTools: true);
            t.Call("project", new { session = t.Id, expected = t.Seq, root = projectDir }, true);

            t.Send("read a and b then summarize");
            var snap = await t.Wait();
            Assert.Equal("completed", snap.GetProperty("phase").GetString());
            Assert.Equal(4, provider.Bodies.Count);
            Assert.Single(snap.GetProperty("checkpoints").EnumerateArray());
            Assert.Equal(ContextBudgetCore.OverflowCompactRetryCode, Assert.Single(t.Notes("retry")).GetProperty("code").GetString());
            Assert.Equal("CAPACITY", Assert.Single(t.Notes("attemptFailed")).GetProperty("code").GetString());

            // Retried request carries the structured TurnCheckpoint + recent closed tool unit b.txt!
            var retried = provider.Bodies.Last();
            Assert.Contains("## Original Goal", retried);
            Assert.Contains("BETA_TOOL_RESULT", retried);
        }
        finally
        {
            if (Directory.Exists(projectDir)) Directory.Delete(projectDir, true);
        }
    }

    // =========================================================================
    // #301: Budgeted recent-tail retention (16%, capped at 32,768 tokens), fallback, tool pair safety, filtering
    // =========================================================================

    [Fact]
    public void Issue301_CompactRetainsBudgetedRecentPairsAndFallsBackWhenWindowUnknown()
    {
        var s = new Conversation(Wire.Id());
        void Add(Note n) => s.Apply(new Entry(s.Seq + 1, DateTimeOffset.UnixEpoch, n), Wire.Id());
        Add(new("created"));

        // 10 turns = 20 rows, each user+assistant pair ~ 450 tokens (~1,200 ASCII chars + framing).
        for (var i = 1; i <= 10; i++)
        {
            Add(new("accepted", $"USER_TURN_{i:00} " + new string((char)('a' + i), 900), Request: Wire.Id()));
            Add(new("answer", $"ASST_TURN_{i:00} " + new string((char)('A' + i), 300)));
        }

        var rows = ContextView.Authorized(s, 0, []);
        Assert.Equal(20, rows.Length);

        // Unknown window (null or 0) -> falls back to fixed last 2 rows (summarizes first 18 rows).
        var fallback = ContextView.Compact(s, rows, effectiveMaxInputTokens: null);
        Assert.Equal(2, fallback.RetainedCount);
        Assert.Equal(18, fallback.References.Length);

        var zeroWin = ContextView.Compact(s, rows, effectiveMaxInputTokens: 0);
        Assert.Equal(2, zeroWin.RetainedCount);
        Assert.Equal(18, zeroWin.References.Length);

        // Known window effectiveMaxInput = 15,000 -> retain budget = 2,400 tokens (~5 pairs = 10 rows retained verbatim!).
        var budgeted = ContextView.Compact(s, rows, effectiveMaxInputTokens: 15_000);
        Assert.True(budgeted.RetainedCount > 2 && budgeted.RetainedCount < rows.Length,
            $"Expected budgeted tail between 3 and 19, got {budgeted.RetainedCount}");
        Assert.Equal(0, budgeted.RetainedCount % 2); // Retained whole user+assistant pairs!
        Assert.Equal(rows.Length - budgeted.RetainedCount, budgeted.References.Length);
        Assert.True(budgeted.After < budgeted.Before);
        // Zero <recent-messages> wrapper on desktop.
        Assert.DoesNotContain("<recent-messages>", budgeted.Text);

        // Verify ContextView.Authorized after appending summary preserves the exact retained recent pairs!
        Add(new("summary", budgeted.Text, Code: "LOCAL_BYTES", References: budgeted.References, Usage: new Usage(budgeted.Before, budgeted.After)));
        var visibleAfter = ContextView.Authorized(s, 0, []);
        Assert.Equal(1 + budgeted.RetainedCount, visibleAfter.Length);
        Assert.Equal("summary", visibleAfter[0].Kind);
        Assert.Equal("accepted", visibleAfter[1].Kind);
        Assert.Equal(rows[^budgeted.RetainedCount..].Select(r => r.Seq), visibleAfter[1..].Select(r => r.Seq));
    }

    [Fact]
    public void Issue301_CompactNeverSplitsUnbalancedToolBoundaryAndFiltersRevokedErasedAndIsolated()
    {
        var s = new Conversation(Wire.Id());
        void Add(Note n) => s.Apply(new Entry(s.Seq + 1, DateTimeOffset.UnixEpoch, n), Wire.Id());
        Add(new("created"));
        // Revoked prefix (must never survive).
        Add(new("accepted", "REVOKED_SECRET " + new string('r', 800), Request: Wire.Id()));
        Add(new("answer", "REVOKED_ANSWER " + new string('r', 400)));
        Add(new("revoke"));

        // Clean turns with an erased attachment and isolated D-85/D-89 records.
        var attId = Wire.Id();
        Add(new("accepted", "TURN_1 " + new string('a', 900), Request: Wire.Id(),
            Attachments: [new(attId, "secret.txt", "text/plain", 10, Wire.Hash([1]))]));
        Add(new("erased", "removed", Attachments: [new(attId, "secret.txt", "text/plain", 10, Wire.Hash([1]))]));
        Add(new("answer", "ANS_1 " + new string('b', 400)));
        Add(new("coldReviewResult", "ISOLATED_COLD_REVIEW"));
        Add(new("coldReviewTriage", "ISOLATED_TRIAGE"));
        Add(new("deviationAttribution", "ISOLATED_DEVIATION"));
        Add(new("normsCheckupResult", "ISOLATED_NORMS"));
        Add(new("coldRead", "ISOLATED_LIUPEI"));

        // Turn 2 opens a tool that stays open until after Turn 3 starts (simulates an unbalanced boundary between Turn 2 and Turn 3).
        Add(new("accepted", "TURN_2 " + new string('c', 900), Request: Wire.Id()));
        Add(new("tool", "open_read", Step: "t-open"));
        Add(new("answer", "ANS_2 " + new string('d', 400)));
        Add(new("accepted", "TURN_3 " + new string('e', 900), Request: Wire.Id()));
        Add(new("toolResult", "closed_read", Step: "t-open"));
        Add(new("answer", "ANS_3 " + new string('f', 400)));
        Add(new("accepted", "TURN_4 " + new string('g', 900), Request: Wire.Id()));
        Add(new("answer", "ANS_4 " + new string('h', 400)));

        var rows = ContextView.Authorized(s, 0, [], new HashSet<string>([attId], StringComparer.Ordinal));
        // Notice: at splitIdx before TURN_3, prefix includes seq of `tool(t-open)` without `toolResult(t-open)` -> UNBALANCED!
        // At splitIdx before TURN_2, prefix ends before `tool(t-open)` -> BALANCED!
        // At splitIdx before TURN_4, prefix includes both `tool` and `toolResult` -> BALANCED!
        // With budget = 1,200 tokens (~2.5 turns): TURN_3+TURN_4 (~900 tok) would fit in budget,
        // EXCEPT split before TURN_3 is UNBALANCED, so SelectRetainedTailCount MUST skip TURN_3 and pick TURN_4 (retained = 2)!
        var condensed = ContextView.Compact(s, rows, erasedIds: new HashSet<string>([attId], StringComparer.Ordinal),
            effectiveMaxInputTokens: 7_500); // 16% = 1,200 tokens
        var boundary = condensed.References.Max();
        var calls = s.Events.TakeWhile(e => e.Seq <= boundary)
            .Where(e => e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
            .Select(e => (e.Item.Step, e.Item.Kind == "tool"));
        Assert.True(ContextView.Balanced(calls));
        Assert.Equal(2, condensed.RetainedCount);
        Assert.DoesNotContain("REVOKED_SECRET", condensed.Text);
        Assert.DoesNotContain("ISOLATED_COLD_REVIEW", condensed.Text);
        Assert.DoesNotContain("ISOLATED_TRIAGE", condensed.Text);
        Assert.DoesNotContain("ISOLATED_DEVIATION", condensed.Text);
        Assert.DoesNotContain("ISOLATED_NORMS", condensed.Text);
        Assert.DoesNotContain("ISOLATED_LIUPEI", condensed.Text);
    }

    [Fact]
    public async Task Issue301_AgentDeskCompressUsesTargetExternalModelWindowToRetainRecentPairs()
    {
        // External provider model with 20,000 window -> effectiveMaxInput = 15,000 -> retain budget = 2,400 tokens.
        await using var provider = new ScriptedHttpProvider((call, _) =>
            (200, ChatOkSse($"reply-{call} " + new string('r', 300)), "text/event-stream"));
        await using var t = await CreateProviderDesk(provider, Protocols.Chat, contextWindow: 20_000, maxTokens: 4_096);

        for (var i = 1; i <= 10; i++)
        {
            t.Send($"QUESTION_{i:00} " + new string('q', 900));
            Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        }

        var res = t.Call("compress", new SessionVersion(t.Id, t.Seq));
        var refsCount = res.GetProperty("references").GetArrayLength();
        // 20 rows total; retain budget 2,400 tokens retains > 2 recent rows verbatim (fewer than 18 compressed).
        Assert.True(refsCount < 18 && refsCount >= 2, $"Expected budgeted tail retention (refsCount < 18), got {refsCount}");
        var available = t.Snapshot().GetProperty("available").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        Assert.Equal(1 + (20 - refsCount), available.Length);

        // Next turn receives the summary + all retained verbatim pairs!
        t.Send("follow up verifying retained verbatim turns");
        Assert.Equal("completed", (await t.Wait()).GetProperty("phase").GetString());
        var lastBody = provider.Bodies.Last();
        Assert.Contains("QUESTION_10", lastBody);
        Assert.Contains("QUESTION_09", lastBody);
    }
}
