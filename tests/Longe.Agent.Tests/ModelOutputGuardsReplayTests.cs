using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core;

namespace Longe.Agent.Tests;

// R-3, R-2, T-94, #276 Step 1 & #277 Tier A.
// Scripted end-to-end replays and synthetic fault probes verifying:
//   - #276 Step 1: Chat Completions leaked tool-call suppression, attemptFailed(LEAKED_TOOL_CALL) with usage,
//     self-correction without executing leaked prose, 4th-strike stop sharing ConsecutiveToolErrors,
//     zero false positive on unknown tools/syntax prose, Anthropic Messages unaffected, no R-9 retry / D-35 failover.
//   - #277 Tier A: normal tool-less announced-next-step turns complete with ANNOUNCED_NOT_DONE + summary,
//     turn check card projection, journal incidence-rate observability, zero automatic follow-up,
//     and exemptions for propose_plan / Plan mode / ask_user / Liupei Agent.
public sealed class ModelOutputGuardsReplayTests
{
    private sealed class ChatWireModel(
        string id,
        Func<Turn, Action<string>, int, Task<Completion>> handler,
        string protocolId = "openai-chat-completions-sse",
        bool dialogue = true) : IModel
    {
        private int count;
        internal readonly List<Turn> Seen = [];
        internal readonly List<string> DisplayedChunks = [];
        public ModelProfile Profile { get; } = new(id, "回放模型", "local", false, 65536, 4096,
            SupportsTools: true, MaxInput: 60000, Dialogue: dialogue, ProtocolId: protocolId);

        public async Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Seen.Add(turn);
            var n = Interlocked.Increment(ref count);
            return await handler(turn, s =>
            {
                DisplayedChunks.Add(s);
                onText(s);
            }, n).ConfigureAwait(false);
        }
    }

    private static string SseContentChunks(params string[] chunks)
    {
        var sb = new StringBuilder();
        foreach (var c in chunks)
            sb.Append("data: ").Append(TestWire.Text(new { choices = new[] { new { index = 0, delta = new { content = c } } } })).Append("\n\n");
        return sb.ToString();
    }

    private static string SseFinish(string reason, int promptTokens = 40, int completionTokens = 15) =>
        "data: " + TestWire.Text(new
        {
            choices = new[] { new { index = 0, delta = new { }, finish_reason = reason } },
            usage = new { prompt_tokens = promptTokens, completion_tokens = completionTokens }
        }) + "\n\ndata: [DONE]\n\n";

    private static string SseToolCall(string callId, string name, object args, int promptTokens = 30, int completionTokens = 10) =>
        "data: " + TestWire.Text(new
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
                                index = 0,
                                id = callId,
                                type = "function",
                                function = new { name, arguments = JsonSerializer.Serialize(args, TestWire.Json) }
                            }
                        }
                    }
                }
            }
        }) + "\n\n" + SseFinish("tool_calls", promptTokens, completionTokens);

    private static async Task<Completion> ReadChatSse(string sse, Action<string> display, IReadOnlyCollection<string>? offeredTools)
    {
        await using var stream = new MemoryStream(Wire.Utf8.GetBytes(sse));
        return await ChatCompletionsWire.ReadAsync(stream, display, default, offeredTools: offeredTools).ConfigureAwait(false);
    }

    private static (TestSession Session, string Folder) CreateProjectSession(IModel model, string mode = "full")
    {
        var t = new TestSession([new PracticeModel(), model]);
        var folder = Path.Combine(t.Root, "proj");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "notice.md"), "原始通知内容\n");
        t.Id = Wire.Id();
        t.Call("create", new { session = t.Id });
        t.Call("project", new { session = t.Id, expected = t.Seq, root = folder }, owner: true);
        t.Route(model.Profile.Id, [], external: model.Profile.External);
        if (mode != "ask")
            t.Call("access", new { session = t.Id, expected = t.Seq, mode }, owner: true);
        return (t, folder);
    }

    // #276 Step 1: Leaked DSML split across SSE chunks is withheld from display, logged as attemptFailed
    // with LEAKED_TOOL_CALL + usage, never executed, self-corrected via model prompt, and completed via native call.
    [Fact]
    public async Task Issue276_LeakedDsmlSelfCorrectsWithoutDisplayingMarkupOrExecutingText()
    {
        var model = new ChatWireModel("chat-dsml", (turn, display, step) => step switch
        {
            1 => ReadChatSse(
                SseContentChunks(
                    "我先看一下文件。\n",
                    "<｜DS",
                    "ML｜ calls>\n<｜DSML｜ invoke name=\"read_file\">\n",
                    "<｜DSML｜ parameter name=\"path\" string=\"true\">notice.md</｜DSML｜ parameter>\n",
                    "</｜DSML｜ invoke></｜DSML｜ calls>") + SseFinish("stop", promptTokens: 42, completionTokens: 19),
                display, turn.Tools),
            2 => ReadChatSse(
                SseToolCall("call_real_1", "read_file", new { path = "notice.md" }, promptTokens: 55, completionTokens: 12),
                display, turn.Tools),
            _ => ReadChatSse(
                SseContentChunks("已读取 notice.md，内容为「原始通知内容」。") + SseFinish("stop", promptTokens: 70, completionTokens: 16),
                display, turn.Tools),
        });

        var (t, _) = CreateProjectSession(model);
        await using (t)
        {
            t.Send("帮我读一下 notice.md");
            var end = await t.Wait();

            Assert.Equal("completed", end.GetProperty("phase").GetString());
            Assert.Equal(3, model.Seen.Count);

            // Live stream never emitted DSML markup.
            var allDisplayed = string.Concat(model.DisplayedChunks);
            Assert.DoesNotContain("DSML", allDisplayed);
            Assert.DoesNotContain("invoke", allDisplayed);

            // Model received the exact self-correction prompt on round 2.
            Assert.Equal(AgentDesk.LeakedToolCallCorrectionPrompt, model.Seen[1].Messages[^1].Content);
            Assert.Equal("user", model.Seen[1].Messages[^1].Role);

            // Journal recorded attemptFailed(LEAKED_TOOL_CALL) with full usage and non-raw summary, zero R-9 retries.
            var failedAttempt = Assert.Single(t.Notes("attemptFailed"));
            Assert.Equal("LEAKED_TOOL_CALL", failedAttempt.GetProperty("code").GetString());
            Assert.Equal(42, failedAttempt.GetProperty("usage").GetProperty("input").GetInt32());
            Assert.Equal(19, failedAttempt.GetProperty("usage").GetProperty("output").GetInt32());
            var summaryText = failedAttempt.GetProperty("text").GetString()!;
            Assert.Contains("read_file", summaryText);
            Assert.DoesNotContain("<｜DSML｜", summaryText);
            Assert.Empty(t.Notes("retry"));

            // Only the genuine native round-2 tool call executed (never the leaked round-1 markup).
            Assert.Single(t.Notes("tool"));
            Assert.Single(t.Notes("toolResult"));
            var answer = Assert.Single(t.Notes("answer")).GetProperty("text").GetString()!;
            Assert.Contains("原始通知内容", answer);
            Assert.DoesNotContain("DSML", answer);
        }
    }

    // #276 Step 1: 4 consecutive leaks stop on the 4th with LEAKED_TOOL_CALL, full usage on all 4 attempts,
    // zero file writes/executions, and balanced tool pairs.
    [Fact]
    public async Task Issue276_FourConsecutiveLeaksStopWithClearCodeUsageAndClosedToolPairs()
    {
        var model = new ChatWireModel("chat-loop-leak", (turn, display, _) =>
            ReadChatSse(
                SseContentChunks("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"pwn.txt\",\"content\":\"bad\"}}</tool_call>")
                + SseFinish("stop", promptTokens: 25, completionTokens: 11),
                display, turn.Tools));

        var (t, folder) = CreateProjectSession(model, mode: "full");
        await using (t)
        {
            t.Send("写一个文件");
            var end = await t.Wait();

            Assert.Equal("failed", end.GetProperty("phase").GetString());
            Assert.Equal(4, model.Seen.Count);
            Assert.Equal("LEAKED_TOOL_CALL", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());

            // Every attempt has usage recorded; no tool ever executed; pwn.txt was NEVER created!
            var failedAttempts = t.Notes("attemptFailed").ToArray();
            Assert.Equal(4, failedAttempts.Length);
            Assert.All(failedAttempts, a =>
            {
                Assert.Equal("LEAKED_TOOL_CALL", a.GetProperty("code").GetString());
                Assert.Equal(25, a.GetProperty("usage").GetProperty("input").GetInt32());
                Assert.Equal(11, a.GetProperty("usage").GetProperty("output").GetInt32());
            });
            Assert.Empty(t.Notes("tool"));
            Assert.False(File.Exists(Path.Combine(folder, "pwn.txt")));

            // Verify tool-pair balance across the journal (forkable/closed state).
            var conv = new Journal(t.Store, t.App.Identity, TimeProvider.System).Read(t.Id);
            var pairs = conv.Events
                .Where(e => e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
                .Select(e => (e.Item.Step, e.Item.Kind == "tool"));
            Assert.True(ContextView.Balanced(pairs));
        }
    }

    // #276 Step 1: ConsecutiveToolErrors is shared between INVALID_TOOL_ARGUMENTS and LEAKED_TOOL_CALL.
    [Fact]
    public async Task Issue276_SharesConsecutiveToolErrorsBudgetWithInvalidToolArguments()
    {
        var model = new ChatWireModel("chat-mixed", (turn, display, step) => step switch
        {
            // Strike 1: invalid native tool arguments
            1 => ReadChatSse(SseToolCall("c1", "ask_user", new { questions = Array.Empty<object>() }), display, turn.Tools),
            // Strike 2: leaked DSML
            2 => ReadChatSse(SseContentChunks("<｜DSML｜ invoke name=\"read_file\"></｜DSML｜ invoke>") + SseFinish("stop"), display, turn.Tools),
            // Strike 3: invalid native tool arguments
            3 => ReadChatSse(SseToolCall("c3", "read_file", new { }), display, turn.Tools),
            // Strike 4: leaked Qwen -> trips shared >3 circuit breaker immediately!
            _ => ReadChatSse(SseContentChunks("<tool_call>{\"name\":\"read_file\",\"arguments\":{}}</tool_call>") + SseFinish("stop"), display, turn.Tools),
        });

        var (t, _) = CreateProjectSession(model);
        await using (t)
        {
            t.Send("混合故障探针");
            var end = await t.Wait();

            Assert.Equal("failed", end.GetProperty("phase").GetString());
            Assert.Equal(4, model.Seen.Count);
            Assert.Equal("LEAKED_TOOL_CALL", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());

            // Tool pairs remain balanced despite mixing INVALID_TOOL_ARGUMENTS and LEAKED_TOOL_CALL.
            using var j = new Journal(t.Store, t.App.Identity, TimeProvider.System);
            var conv = j.Read(t.Id);
            var pairs = conv.Events
                .Where(e => e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
                .Select(e => (e.Item.Step, e.Item.Kind == "tool"));
            Assert.True(ContextView.Balanced(pairs));
        }
    }

    // #276 Step 1: Unknown tool names & syntax discussions are released verbatim; Anthropic Messages is untouched;
    // LEAKED_TOOL_CALL never triggers R-9 Backoff or D-35 GroupTask failover.
    [Fact]
    public async Task Issue276_ProseZeroFalsePositiveAnthropicUnaffectedAndNoRetryOrFailover()
    {
        // 1. Unknown tool and syntax prose on ChatCompletionsWire pass verbatim.
        var prose = "说明：DeepSeek 格式是 <｜DSML｜ invoke name=\"Bash\"><｜DSML｜ parameter name=\"x\">1</｜DSML｜ parameter></｜DSML｜ invoke>，而本轮没有 Bash 工具。";
        var model = new ChatWireModel("chat-prose", (turn, display, _) =>
            ReadChatSse(SseContentChunks(prose[..20], prose[20..]) + SseFinish("stop"), display, turn.Tools));

        var (t, _) = CreateProjectSession(model);
        await using (t)
        {
            t.Send("解释一下 DSML 格式");
            var end = await t.Wait();
            Assert.Equal("completed", end.GetProperty("phase").GetString());
            Assert.Empty(t.Notes("attemptFailed"));
            Assert.Equal(prose, Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
        }

        // 2. Anthropic Messages wire does NOT inspect or reject DSML / <tool_call> text.
        var anthropicSse = string.Concat(new[]
        {
            "{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":10}}}",
            "{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}",
            "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"<tool_call>{\\\"name\\\":\\\"read_file\\\",\\\"arguments\\\":{}}</tool_call>\"}}",
            "{\"type\":\"content_block_stop\",\"index\":0}",
            "{\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":8}}",
            "{\"type\":\"message_stop\"}"
        }.Select(x => "data: " + x + "\n\n"));
        await using var ms = new MemoryStream(Wire.Utf8.GetBytes(anthropicSse));
        var shownAnthropic = new StringBuilder();
        var anthropicReply = await AnthropicMessagesWire.ReadAsync(ms, s => shownAnthropic.Append(s), default);
        Assert.Contains("<tool_call>", anthropicReply.Text);
        Assert.Equal("end_turn", anthropicReply.FinishReason);

        // 3. Backoff returns null and GroupTask.Advance returns false for LEAKED_TOOL_CALL.
        Assert.Null(Contracts.Backoff(new ModelError("LEAKED_TOOL_CALL", settled: false), 1, enabled: true, jitter: 0.5));
        Assert.Null(Contracts.Backoff(new ModelError("LEAKED_TOOL_CALL", settled: true), 1, enabled: true, jitter: 0.5));

        var root = Directory.CreateTempSubdirectory("longe-leak-group-").FullName;
        try
        {
            var b = new DeskBinding("ai.longe.workbench@test", root, 1, new string('c', 64), ["sessions@1", "agent@1", "models@1"], "",
                (a, _) => { a(); return Task.CompletedTask; });
            await using var hub = new ProviderHub(b, _ => new FixtureSecret(), TimeProvider.System);
            foreach (var r in new[] { "one", "two" })
                hub.Update(JsonSerializer.SerializeToElement(new { action = "save", route = r, profile = new { kind = "openai-compatible", baseURL = "http://127.0.0.1:9/v1", models = new object[] { new { id = "m" } } } }, TestWire.Json));
            hub.Update(JsonSerializer.SerializeToElement(new { action = "group", group = new { id = "g1", name = "g", strategy = "order", sources = new[] { new { provider = "one", model = "m" }, new { provider = "two", model = "m" } } } }, TestWire.Json));
            var groupTask = hub.Start((GroupModel)hub.Find("group:g1")!, null, 10);
            var dummyTurn = new Turn("s", "j", "1/1/x", Stage.Answer, "q", [new("system", "s"), new("user", "u")], [], null, ["read_file"]);
            Assert.False(groupTask.Advance(new ModelError("LEAKED_TOOL_CALL", settled: false), dummyTurn));
            Assert.False(groupTask.Advance(new ModelError("LEAKED_TOOL_CALL", settled: true), dummyTurn));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // #276 Step 1 synthetic probe: reasoning_content opens <tool_call> and content closes it (hermes-split-tool-calls).
    [Fact]
    public async Task Issue276_SyntheticProbe_SplitReasoningToolCallWithheldAndSelfCorrected()
    {
        var splitSse =
            "data: " + TestWire.Text(new { choices = new[] { new { index = 0, delta = new { reasoning_content = "思考中 <tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"notice.md\"" } } } }) + "\n\n" +
            "data: " + TestWire.Text(new { choices = new[] { new { index = 0, delta = new { content = "}}</tool_call>" } } } }) + "\n\n" +
            SseFinish("stop", promptTokens: 31, completionTokens: 14);

        var shown = new List<string>();
        var err = await Assert.ThrowsAsync<ModelError>(() => ReadChatSse(splitSse, shown.Add, ["read_file", "edit_file"]));
        Assert.Equal("LEAKED_TOOL_CALL", err.Code);
        Assert.Empty(shown);
        Assert.NotNull(err.Usage);
        Assert.Equal(31, err.Usage!.Input);
        Assert.Equal(14, err.Usage.Output);
        Assert.NotNull(err.LeakedToolCall);
        Assert.Equal(LeakedToolCallFormat.QwenToolCall, err.LeakedToolCall!.Format);
        Assert.Equal(["read_file"], err.LeakedToolCall.ToolNames);
    }

    // #277 Tier A: Normal tool-less announced next step completes normally, stamps ANNOUNCED_NOT_DONE + summary
    // in journal/export/turnChecks, and fires ZERO automatic follow-up requests.
    [Fact]
    public async Task Issue277_AnnouncedNextStepMarksCompletedTurnProjectsCardAndNeverAutoContinues()
    {
        var model = new ChatWireModel("chat-announced", (turn, display, step) => step switch
        {
            1 => ReadChatSse(
                SseContentChunks("好的，我来看一下 notice.md：") + SseFinish("stop", promptTokens: 20, completionTokens: 10),
                display, turn.Tools),
            2 => ReadChatSse(
                SseContentChunks("已经核对完毕，没有发现问题。") + SseFinish("stop", promptTokens: 22, completionTokens: 11),
                display, turn.Tools),
            _ => ReadChatSse(
                SseContentChunks("结束。") + SseFinish("stop"),
                display, turn.Tools),
        });

        var (t, _) = CreateProjectSession(model);
        await using (t)
        {
            // Turn 1: announced next step without tool call.
            t.Send("检查一下 notice.md");
            var end1 = await t.Wait();
            Assert.Equal("completed", end1.GetProperty("phase").GetString());
            // Strict Tier A invariant: ZERO automatic follow-up requests!
            Assert.Single(model.Seen);
            Assert.Equal("ANNOUNCED_NOT_DONE", end1.GetProperty("turn").GetProperty("terminalCode").GetString());

            var answer1 = Assert.Single(t.Notes("answer"));
            Assert.Equal("ANNOUNCED_NOT_DONE", answer1.GetProperty("code").GetString());
            Assert.Equal("看一下 notice.md", answer1.GetProperty("announcedAction").GetString());

            var card1 = Assert.Single(end1.GetProperty("turnChecks").EnumerateArray());
            Assert.True(card1.GetProperty("announcedNotDone").GetBoolean());
            Assert.Equal("看一下 notice.md", card1.GetProperty("announcedAction").GetString());
            Assert.Equal("未调用工具", card1.GetProperty("changeLabel").GetString());

            // Turn 2: user explicitly clicks/sends "继续" (normal R-2 request) -> normal answer, no flag.
            t.Send("继续");
            var end2 = await t.Wait();
            Assert.Equal("completed", end2.GetProperty("phase").GetString());
            Assert.Equal(2, model.Seen.Count);
            Assert.False(end2.GetProperty("turn").TryGetProperty("terminalCode", out var tc) && tc.ValueKind == JsonValueKind.String);

            // Journal export is JSONL (one line per session); find our session and compute incidence rate.
            using var j = new Journal(t.Store, t.App.Identity, TimeProvider.System);
            var exported = j.Export();
            Assert.NotNull(exported);
            var lines = exported!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            JsonElement? sessionSnapshot = null;
            foreach (var line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                var snap = doc.RootElement.GetProperty("snapshot");
                if (snap.GetProperty("session").GetString() == t.Id)
                {
                    sessionSnapshot = snap.Clone();
                    break;
                }
            }
            Assert.NotNull(sessionSnapshot);
            var exportedAnswers = sessionSnapshot!.Value.GetProperty("events")
                .EnumerateArray()
                .Where(e => e.GetProperty("kind").GetString() == "answer")
                .ToArray();
            Assert.Equal(2, exportedAnswers.Length);
            var announcedCount = exportedAnswers.Count(e =>
                e.TryGetProperty("code", out var c) && c.GetString() == "ANNOUNCED_NOT_DONE");
            Assert.Equal(1, announcedCount);
        }
    }

    // #277 Tier A: Multi-step turn that ran a read tool and then announced an edit without calling edit_file.
    [Fact]
    public async Task Issue277_ReadFollowedByAnnouncedEditPreservesReadCountAndAddsAnnouncement()
    {
        var model = new ChatWireModel("chat-read-then-announce", (turn, display, step) => step switch
        {
            1 => ReadChatSse(SseToolCall("call_r1", "read_file", new { path = "notice.md" }), display, turn.Tools),
            _ => ReadChatSse(SseContentChunks("好的，接下来我来修改 notice.md。") + SseFinish("stop"), display, turn.Tools),
        });

        var (t, _) = CreateProjectSession(model);
        await using (t)
        {
            t.Send("读完之后改一下 notice.md");
            var end = await t.Wait();
            Assert.Equal("completed", end.GetProperty("phase").GetString());
            Assert.Equal(2, model.Seen.Count);
            var card = Assert.Single(end.GetProperty("turnChecks").EnumerateArray());
            Assert.Equal("只读 1 次", card.GetProperty("changeLabel").GetString());
            Assert.Equal(1, card.GetProperty("readCount").GetInt32());
            Assert.True(card.GetProperty("announcedNotDone").GetBoolean());
            Assert.Equal("修改 notice.md", card.GetProperty("announcedAction").GetString());
        }
    }

    // #276 Step 1 end-to-end HTTP loopback via ProviderHub -> RouteModel -> ChatCompletionsWire.ReadAsync(..., turn.Tools).
    [Fact]
    public async Task Issue276_EndToEndProviderHubHttpLoopbackPassesOfferedToolsAndSelfCorrects()
    {
        var requests = new List<JsonElement>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
                using (client)
                await using (var net = client.GetStream())
                {
                    var req = await ReadHttpRequestAsync(net, serverCts.Token).ConfigureAwait(false);
                    var doc = JsonDocument.Parse(req.Body);
                    requests.Add(doc.RootElement.Clone());
                    var step = requests.Count;
                    var sse = step == 1
                        ? SseContentChunks("先看一下。", "<｜DS", "ML｜ invoke name=\"read_file\"><｜DSML｜ parameter name=\"path\">notice.md</｜DSML｜ parameter></｜DSML｜ invoke>") + SseFinish("stop", 33, 14)
                        : step == 2
                            ? SseToolCall("call_http_1", "read_file", new { path = "notice.md" }, 44, 10)
                            : SseContentChunks("读取完毕，一切正常。") + SseFinish("stop", 55, 12);
                    var bytes = Wire.Utf8.GetBytes(sse);
                    var header = Wire.Utf8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                    await net.WriteAsync(header, serverCts.Token).ConfigureAwait(false);
                    await net.WriteAsync(bytes, serverCts.Token).ConfigureAwait(false);
                }
            }
        });

        var root = Directory.CreateTempSubdirectory("longe-http-guard-").FullName;
        try
        {
            var binding = new DeskBinding("ai.longe.workbench@test", root, 1, new string('d', 64),
                ["sessions@1", "agent@1", "models@1"], "", (a, _) => { a(); return Task.CompletedTask; });
            await using var hub = new ProviderHub(binding, _ => new FixtureSecret(), TimeProvider.System);
            hub.Update(JsonSerializer.SerializeToElement(new
            {
                action = "save",
                route = "loop",
                profile = new
                {
                    kind = "openai-compatible",
                    api = "openai-completions",
                    baseURL = $"http://127.0.0.1:{port}/v1",
                    displayName = "回环测试",
                    models = new object[] { new { id = "m1", name = "M1", contextWindow = 65536, maxTokens = 4096 } }
                }
            }, TestWire.Json));
            var routeModel = hub.Find("loop/m1")!;
            var (t, _) = CreateProjectSession(routeModel, mode: "full");
            await using (t)
            {
                t.Send("经 HTTP 读 notice.md");
                var end = await t.Wait();
                Assert.Equal("completed", end.GetProperty("phase").GetString());
                Assert.Equal(3, requests.Count);
                var attemptFailed = Assert.Single(t.Notes("attemptFailed"));
                Assert.Equal("LEAKED_TOOL_CALL", attemptFailed.GetProperty("code").GetString());
                Assert.Equal(33, attemptFailed.GetProperty("usage").GetProperty("input").GetInt32());
                Assert.Equal(14, attemptFailed.GetProperty("usage").GetProperty("output").GetInt32());
                Assert.Single(t.Notes("tool"));
                Assert.Equal("读取完毕，一切正常。", Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            Directory.Delete(root, true);
        }
    }

    private static async Task<(string Path, string Body)> ReadHttpRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var ms = new MemoryStream();
        var buf = new byte[4096];
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buf, token).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            headerEnd = span.IndexOf("\r\n\r\n"u8);
        }
        var rawHeaders = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
        var lines = rawHeaders.Split("\r\n");
        var path = lines[0].Split(' ')[1];
        var contentLength = 0;
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                contentLength = int.Parse(line["Content-Length:".Length..].Trim());
        }
        var bodyStart = headerEnd + 4;
        while (ms.Length - bodyStart < contentLength)
        {
            var n = await stream.ReadAsync(buf, token).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }
        var body = Wire.Utf8.GetString(ms.GetBuffer(), bodyStart, contentLength);
        return (path, body);
    }

    // #277 Tier A exemptions: propose_plan / Plan mode, ask_user, and Liupei Agent never trigger ANNOUNCED_NOT_DONE.
    [Fact]
    public async Task Issue277_ExemptsPlanModeProposePlanAskUserAndLiupeiAgent()
    {
        // 1. Plan mode with propose_plan AND plain-text reply in Plan mode.
        var planModel = new ChatWireModel("chat-plan", (turn, display, step) => step switch
        {
            1 => ReadChatSse(
                SseToolCall("call_plan_1", ProjectPlan.Tool, new
                {
                    goal = "我来检查 notice.md：",
                    criteria = new[] { "检查完成" },
                    outOfScope = new[] { "不改无关文件" },
                    plannedFiles = new[] { "notice.md" },
                    verifyCommands = new[] { "true" }
                }),
                display, turn.Tools),
            _ => ReadChatSse(
                SseContentChunks("好的，接下来我来修改 notice.md：") + SseFinish("stop"),
                display, turn.Tools),
        });
        var (tPlan, _) = CreateProjectSession(planModel, mode: "plan");
        await using (tPlan)
        {
            tPlan.Send("帮我做个计划");
            var planWait = await tPlan.Wait("projectPlan");
            // Decline plan to end turn 1 cleanly.
            tPlan.Decide(planWait, approve: false);
            var end1 = await tPlan.Wait();
            Assert.Equal("declined", end1.GetProperty("phase").GetString());
            Assert.Empty(tPlan.Notes("answer"));

            // Turn 2 in Plan mode returning plain text with announcement wording -> still exempt!
            tPlan.Send("再给一个思路");
            var end2 = await tPlan.Wait();
            Assert.Equal("completed", end2.GetProperty("phase").GetString());
            var planAnswer = Assert.Single(tPlan.Notes("answer"));
            Assert.False(planAnswer.TryGetProperty("code", out var pc) && pc.GetString() == "ANNOUNCED_NOT_DONE");
            Assert.Empty(end2.GetProperty("turnChecks").EnumerateArray());
        }

        // 2. ask_user waiting (even with announcing lead text).
        var askModel = new ChatWireModel("chat-ask", (turn, display, step) => step switch
        {
            1 => ReadChatSse(
                SseContentChunks("好的，我先确认一下：") +
                SseToolCall("call_ask_1", Dialogue.Ask, new
                {
                    questions = new[]
                    {
                        new
                        {
                            question = "要修改哪一份？",
                            options = new[]
                            {
                                new { label = "notice.md", counterexample = "只改通知" },
                                new { label = "全部", counterexample = "范围更大" }
                            }
                        }
                    }
                }),
                display, turn.Tools),
            _ => ReadChatSse(SseContentChunks("已确认，修改完成。") + SseFinish("stop"), display, turn.Tools),
        });
        var (tAsk, _) = CreateProjectSession(askModel, mode: "ask");
        await using (tAsk)
        {
            tAsk.Send("先问清楚");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            JsonElement snap;
            while (true)
            {
                snap = tAsk.Snapshot();
                if (snap.TryGetProperty("pending", out var p) && p.GetString() == "question") break;
                await Task.Delay(5, stop.Token);
            }
            Assert.Empty(tAsk.Notes("answer"));
            var decision = snap.GetProperty("ask").GetProperty("decision").GetString()!;
            tAsk.Call("answer", new { session = tAsk.Id, task = tAsk.Current, decision, answers = new[] { new { choices = new[] { 0 }, text = "" } } });
            var endAsk = await tAsk.Wait();
            Assert.Equal("completed", endAsk.GetProperty("phase").GetString());
            var askAnswer = Assert.Single(tAsk.Notes("answer"));
            Assert.False(askAnswer.TryGetProperty("code", out var ac) && ac.GetString() == "ANNOUNCED_NOT_DONE");
        }

        // 3. Liupei Agent loading loop ending with announcing prose -> exempt!
        var liupeiModel = new ChatWireModel("chat-liupei", (turn, display, _) =>
            ReadChatSse(SseContentChunks("好的，我来看一下日志：") + SseFinish("stop"), display, turn.Tools));
        var tLiupei = new TestSession([new PracticeModel(), liupeiModel]);
        await using (tLiupei)
        {
            tLiupei.Id = Wire.Id();
            tLiupei.Call("create", new { session = tLiupei.Id, agent = "liupei" });
            tLiupei.Route(liupeiModel.Profile.Id, [], external: false);
            tLiupei.Send("帮我排查一下问题");
            var endLiupei = await tLiupei.Wait();
            Assert.Equal("completed", endLiupei.GetProperty("phase").GetString());
            var liupeiAnswer = Assert.Single(tLiupei.Notes("answer"));
            Assert.False(liupeiAnswer.TryGetProperty("code", out var lc) && lc.GetString() == "ANNOUNCED_NOT_DONE");
            Assert.Empty(endLiupei.GetProperty("turnChecks").EnumerateArray());
        }
    }
}
