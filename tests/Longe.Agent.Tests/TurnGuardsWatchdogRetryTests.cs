// D-108, R-8, R-9, R-10, R-21, #273, #274, #275.
// End-to-end replay tests and synthetic fault probes covering:
//   - #273: RepeatedCallGuard (20x stop, #64 checkpoint continuation, Full access, polling exempt, tool-pair closure),
//           ReasoningLoopGuard (stream abort on Chat & Messages), RunawayArgsGuard (16 KiB stream abort with escaped unit),
//           zero retry / zero source switch, STEP_LIMIT semantics unchanged.
//   - #274: StreamInactivityWatchdog (60s idle with seconds in detail, >15m continuous stream not aborted,
//           4x reasoning tier vs 1x non-reasoning, keepalive-only vs keepalive-then-silent 30s,
//           local stall attribution rearms x3 + Timing.LocalStallMs + zero Health.Failures, !emitted vs emitted R-9 retry).
//   - #275: UNREACHABLE (1 attempt, zero retry, immediate group failover), mid-stream reset stays TRANSPORT,
//           QUOTA (1 attempt, cooldown until ResetAt, route skips until recovery, R-8 zero upstream body leakage).

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Longe.Agent;
using Longe.Agent.Core;

namespace Longe.Agent.Tests;

public sealed class TurnGuardsWatchdogRetryTests
{
    private sealed class ManualClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset utcNow = new(2026, 12, 26, 8, 0, 0, TimeSpan.Zero); // 16:00 UTC+8

        public override DateTimeOffset GetUtcNow() { lock (gate) return utcNow; }
        public override long GetTimestamp() { lock (gate) return utcNow.Ticks; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (gate) timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            var target = GetUtcNow() + delta;
            while (true)
            {
                ManualTimer? next = null;
                DateTimeOffset nextDue = default;
                lock (gate)
                {
                    foreach (var t in timers)
                    {
                        if (!t.Disposed && t.NextFire is { } due && due <= target)
                        {
                            if (next == null || due < nextDue)
                            {
                                next = t;
                                nextDue = due;
                            }
                        }
                    }
                    if (next == null)
                    {
                        utcNow = target;
                        return;
                    }
                    utcNow = nextDue;
                    next.ConsumeFire(utcNow);
                }
                next.Invoke();
            }
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan period = Timeout.InfiniteTimeSpan;
            internal DateTimeOffset? NextFire;
            internal bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    if (Disposed) return false;
                    this.period = period;
                    NextFire = dueTime == Timeout.InfiniteTimeSpan ? null : clock.utcNow + dueTime;
                    return true;
                }
            }

            internal void ConsumeFire(DateTimeOffset now) =>
                NextFire = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? null : now + period;

            internal void Invoke() => callback(state);

            public void Dispose()
            {
                lock (clock.gate)
                {
                    Disposed = true;
                    NextFire = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class PushStream : Stream
    {
        private readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>();
        private readonly object waitGate = new();
        private readonly TaskCompletionSource<bool> firstReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? current;
        private int offset;
        private int pushedCount;
        private int deliveredCount;
        private (int Target, TaskCompletionSource<bool> Tcs)? drainWaiter;

        public Task WaitForReaderAsync(int timeoutMs = 10000) =>
            firstReadEntered.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));

        public void Push(string text)
        {
            Interlocked.Increment(ref pushedCount);
            chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        }

        public void Complete() => chunks.Writer.TryComplete();
        public void Fail(Exception ex) => chunks.Writer.TryComplete(ex);

        public async Task PushAndWaitDrainedAsync(string text, int timeoutMs = 5000)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var target = Interlocked.Increment(ref pushedCount);
            lock (waitGate) { drainWaiter = (target, tcs); }
            chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
            await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (current != null && offset < current.Length)
                {
                    var take = Math.Min(buffer.Length, current.Length - offset);
                    current.AsSpan(offset, take).CopyTo(buffer.Span);
                    offset += take;
                    if (offset >= current.Length)
                    {
                        current = null;
                        offset = 0;
                        Interlocked.Increment(ref deliveredCount);
                    }
                    return take;
                }
                if (chunks.Reader.TryRead(out var immediate))
                {
                    current = immediate;
                    offset = 0;
                    continue;
                }
                TaskCompletionSource<bool>? ready = null;
                lock (waitGate)
                {
                    if (drainWaiter is { } w && Volatile.Read(ref deliveredCount) >= w.Target)
                    {
                        ready = w.Tcs;
                        drainWaiter = null;
                    }
                }
                ready?.TrySetResult(true);
                firstReadEntered.TrySetResult(true);
                if (!await chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (chunks.Reader.TryRead(out var next))
                {
                    current = next;
                    offset = 0;
                }
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int off, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(off, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ScriptedHttpHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        private int count;
        public int RequestCount => Volatile.Read(ref count);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref count);
            return handler(request, n, cancellationToken);
        }
    }

    private sealed class ScriptModel(ModelProfile profile, Func<Turn, int, Completion> step) : IModel
    {
        private int calls;
        public int CallCount => Volatile.Read(ref calls);
        public ModelProfile Profile { get; } = profile;
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            var n = Interlocked.Increment(ref calls);
            return Task.FromResult(step(turn, n));
        }
    }

    private static HttpResponseMessage SseResponse(Stream stream)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return resp;
    }

    private static HttpResponseMessage SseTextResponse(string body) =>
        SseResponse(new MemoryStream(Encoding.UTF8.GetBytes(body)));

    private static string ChatChunk(object payload) => "data: " + TestWire.Text(payload) + "\n\n";
    private static string MsgEvent(string type, object payload) => "event: " + type + "\ndata: " + TestWire.Text(payload) + "\n\n";
    private static JsonElement J(object v) => TestWire.Element(v);

    private static async Task<(TestSession Session, ProviderHub Hub, string Folder)> CreateProviderSessionAsync(
        HttpMessageHandler handler,
        TimeProvider? clock = null,
        LocalStallMonitor? stallMonitor = null,
        Func<AgentGuardSettings>? guardSettings = null,
        bool bindProject = false,
        string mode = "full")
    {
        var t = new TestSession(time: clock);
        await t.Desk.DisposeAsync();
        var app = t.App with { GuardSettings = guardSettings };
        var secrets = new ConcurrentDictionary<string, FixtureSecret>(StringComparer.Ordinal);
        var hub = new ProviderHub(app, r => secrets.GetOrAdd(r, _ => new FixtureSecret()), clock, null, handler, stallMonitor);
        t.Desk = new AgentDesk(app, [new PracticeModel()], clock, directory: hub, workspaceTools: true);
        t.Id = Wire.Id();
        t.Call("create", new { session = t.Id });
        var folder = Path.Combine(t.Root, "proj");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "note.txt"), "unchanged-content\n");
        if (bindProject)
        {
            t.Call("project", new { session = t.Id, expected = t.Seq, root = folder }, true);
            if (mode != "ask")
                t.Call("access", new { session = t.Id, expected = t.Seq, mode }, true);
        }
        return (t, hub, folder);
    }

    private static async Task AdvanceAfterFirstAttemptUntilAsync(
        ManualClock clock, Func<int> attempts, int targetAttempt, TimeSpan step, int timeoutSeconds = 30)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        while (attempts() < targetAttempt)
        {
            await Task.Delay(20, stop.Token);
            if (attempts() >= targetAttempt) return;
            if (attempts() >= 1)
                clock.Advance(step);
        }
    }

    private static async Task<JsonElement> WaitLongAsync(TestSession t, int seconds = 60)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (true)
        {
            var state = t.Snapshot();
            if (!state.GetProperty("busy").GetBoolean())
                return state;
            await Task.Delay(10, stop.Token);
        }
    }

    private static string ReadSharedText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // ==================== #273: 回合退化守卫 E2E ====================

    [Fact]
    public async Task Issue273_RepeatedCall_StopsAt20InFullMode_ClosesToolPairs_No21stRequest_CanFork()
    {
        var model = new ScriptModel(
            new("script/loop", "Script", "local", false, 262144, 2048, Dialogue: true),
            (_, n) => new Completion("", [new ToolCall($"call-{n}", ProjectTools.Run, "{\"command\":\"echo SAME_OUT\",\"timeoutSeconds\":15}")], new(10, 5)));

        await using var t = new TestSession([new PracticeModel(), model]);
        var folder = Path.Combine(t.Root, "work");
        Directory.CreateDirectory(folder);
        t.Id = Wire.Id();
        t.Call("create", new { session = t.Id });
        t.Call("project", new { session = t.Id, expected = t.Seq, root = folder }, true);
        t.Route(model.Profile.Id, [], external: false);
        // D-108: Explicitly test Full access mode ("完全访问")!
        t.Call("access", new { session = t.Id, expected = t.Seq, mode = "full" }, true);

        t.Send("开始执行");
        var done = await WaitLongAsync(t);

        Assert.Equal("failed", done.GetProperty("phase").GetString());
        // Stopped right after the 20th tool execution; zero 21st paid request!
        Assert.Equal(20, model.CallCount);
        var failed = Assert.Single(t.Notes("failed"));
        Assert.Equal("LOOP_REPEATED_CALL", failed.GetProperty("code").GetString());
        Assert.Contains("连续 20 次", failed.GetProperty("text").GetString());
        Assert.Contains("run_command", failed.GetProperty("text").GetString());
        Assert.Empty(t.Notes("retry"));

        // Tool pairs are completely balanced (R-10), so fork succeeds cleanly.
        var toolEvents = t.History().EnumerateArray()
            .Select(e => e.GetProperty("item"))
            .Where(i => i.GetProperty("kind").GetString() is "tool" or "toolResult" or "toolInterrupted")
            .Select(i => (i.GetProperty("step").GetString(), i.GetProperty("kind").GetString() == "tool"));
        Assert.True(ContextView.Balanced(toolEvents));
        Assert.Equal(20, t.Notes("toolResult").Count());

        var expectedSeq = done.GetProperty("seq").GetInt64();
        var failedSeq = t.History().EnumerateArray()
            .Last(e => e.GetProperty("item").GetProperty("kind").GetString() == "failed")
            .GetProperty("seq").GetInt64();
        var forked = t.Call("fork", new { session = t.Id, expected = expectedSeq, child = Wire.Id(), through = failedSeq });
        Assert.True(forked.GetProperty("seq").GetInt64() > 0);
    }

    [Fact]
    public async Task Issue273_RepeatedCall_ClosesAllCompletedReadsInTriggeringBatch()
    {
        // D-108. Read 20 trips the guard, but read 21 is already complete.
        var model = new ScriptModel(
            new("script/batch", "Script", "local", false, 262144, 2048, Dialogue: true),
            (_, n) => new Completion("", Enumerable.Range(0, 3)
                .Select(i => new ToolCall($"read-{n}-{i}", ProjectTools.ReadFile, "{\"path\":\"a.txt\"}"))
                .ToArray(), new(10, 5)));

        await using var t = new TestSession([new PracticeModel(), model]);
        var folder = Path.Combine(t.Root, "cpwork");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "constant-file-body\n");
        t.Id = Wire.Id();
        t.Call("create", new { session = t.Id });
        t.Call("project", new { session = t.Id, expected = t.Seq, root = folder }, true);
        t.Route(model.Profile.Id, [], external: false);

        t.Send("反复检查文件");
        var done = await WaitLongAsync(t);

        Assert.Equal("failed", done.GetProperty("phase").GetString());
        Assert.Equal("LOOP_REPEATED_CALL", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        Assert.Equal(7, model.CallCount);
        Assert.Equal(21, t.Notes("toolResult").Count());
        Assert.Empty(t.Notes("toolInterrupted"));
    }

    [Fact]
    public async Task Issue273_RepeatedCall_SpansAcrossTurnCheckpoint64_AndPollingIsExempt()
    {
        // Tight window so #64 TurnCheckpoint fires mid-turn around step ~10; RepeatedCallGuard must persist across it!
        var pad = new string('文', 400);
        var model = new ScriptModel(
            new("script/cp", "Script", "local", false, Capacity: 14000, Reserve: 2000, MaxInput: 10000, Dialogue: true),
            (_, n) => new Completion($"第 {n} 步检查：{pad}",
                [new ToolCall($"cp-{n}", ProjectTools.ReadFile, "{\"path\":\"a.txt\"}")], new(10, 5)));

        await using var t = new TestSession([new PracticeModel(), model]);
        var folder = Path.Combine(t.Root, "cpwork");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.txt"), "constant-file-body\n");
        t.Id = Wire.Id();
        t.Call("create", new { session = t.Id });
        t.Call("project", new { session = t.Id, expected = t.Seq, root = folder }, true);
        t.Route(model.Profile.Id, [], external: false);

        t.Send("反复检查文件");
        var done = await WaitLongAsync(t);

        Assert.Equal("failed", done.GetProperty("phase").GetString());
        Assert.Equal("LOOP_REPEATED_CALL", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        Assert.Equal(20, model.CallCount);
        Assert.NotEmpty(t.Notes("turnCheckpoint"));

        // Polling exemption: output changes each call -> exceeds 20 calls without triggering LOOP_REPEATED_CALL.
        var counterFile = Path.Combine(folder, "tick.txt");
        File.WriteAllText(counterFile, "0");
        var pollModel = new ScriptModel(
            new("script/poll", "Poll", "local", false, 262144, 2048, Dialogue: true),
            (_, n) =>
            {
                if (n <= 22)
                {
                    File.WriteAllText(counterFile, $"tick-{n}");
                    return new Completion("", [new ToolCall($"p-{n}", ProjectTools.ReadFile, "{\"path\":\"tick.txt\"}")], new(10, 5));
                }
                return new Completion("轮询完成", [], new(10, 5));
            });

        await using var t2 = new TestSession([new PracticeModel(), pollModel]);
        t2.Id = Wire.Id();
        t2.Call("create", new { session = t2.Id });
        t2.Call("project", new { session = t2.Id, expected = t2.Seq, root = folder }, true);
        t2.Route(pollModel.Profile.Id, [], external: false);
        t2.Send("轮询");
        var pollDone = await WaitLongAsync(t2);
        Assert.Equal("completed", pollDone.GetProperty("phase").GetString());
        Assert.Equal(23, pollModel.CallCount);
    }

    [Fact]
    public async Task Issue273_RaisedGuardSettings_AndStepLimitUnchanged()
    {
        // Raised repeatedCallThreshold = 22 stops at 22; lowered values clamp to 20.
        var loopModel = new ScriptModel(
            new("script/loop22", "Script", "local", false, 262144, 2048, Dialogue: true),
            (_, n) => new Completion("", [new ToolCall($"c-{n}", ProjectTools.ReadFile, "{\"path\":\"note.txt\"}")], new(10, 5)));

        var t = new TestSession([new PracticeModel(), loopModel]);
        await t.Desk.DisposeAsync();
        var appRaised = t.App with { GuardSettings = () => new AgentGuardSettings(RepeatedCallThreshold: 22) };
        t.Desk = new AgentDesk(appRaised, [new PracticeModel(), loopModel], workspaceTools: true);
        await using var _ = t;
        var folder = Path.Combine(t.Root, "proj22");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "note.txt"), "unchanged\n");
        t.Id = Wire.Id();
        t.Call("create", new { session = t.Id });
        t.Call("project", new { session = t.Id, expected = t.Seq, root = folder }, true);
        t.Route(loopModel.Profile.Id, [], external: false);

        t.Send("调高阈值到22");
        var done22 = await WaitLongAsync(t);
        Assert.Equal("failed", done22.GetProperty("phase").GetString());
        Assert.Equal("LOOP_REPEATED_CALL", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        Assert.Equal(22, loopModel.CallCount);

        // Distinct calls in a non-project session still hit STEP_LIMIT unchanged (MaxSteps = 8).
        var distinctModel = new ScriptModel(
            new("script/distinct", "Distinct", "local", false, 262144, 2048, Dialogue: true),
            (_, n) => new Completion("", [new ToolCall($"td-{n}", Dialogue.Todo, $"{{\"items\":[{{\"text\":\"step {n}\",\"status\":\"in_progress\"}}]}}")], new(10, 5)));
        await using var t3 = new TestSession([new PracticeModel(), distinctModel]);
        t3.Id = Wire.Id();
        t3.Call("create", new { session = t3.Id });
        t3.Route(distinctModel.Profile.Id, [], external: false);
        t3.Send("执行多步不同调用");
        var doneStep = await WaitLongAsync(t3);
        Assert.Equal("failed", doneStep.GetProperty("phase").GetString());
        Assert.Equal("STEP_LIMIT", Assert.Single(t3.Notes("failed")).GetProperty("code").GetString());
        Assert.Equal(8, distinctModel.CallCount);
    }

    [Fact]
    public async Task Issue273_StreamingReasoningLoopAndRunawayArgs_CancelInStream_ZeroRetry_ZeroSourceSwitch()
    {
        var mode = "reasoning";
        var handler = new ScriptedHttpHandler((req, _, _) =>
        {
            if (mode == "reasoning")
            {
                var passage = "Checking the exact lock ordering invariant across every branch before proceeding to write code in this repository.\n";
                var sb = new StringBuilder();
                for (var i = 0; i < 60; i++)
                    sb.Append(ChatChunk(new { choices = new[] { new { index = 0, delta = new { reasoning_content = passage } } } }));
                sb.Append(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "never reached" }, finish_reason = "stop" } } }));
                sb.Append("data: [DONE]\n\n");
                return Task.FromResult(SseTextResponse(sb.ToString()));
            }
            else
            {
                // Runaway tool arguments on Anthropic Messages wire (>16 KiB of "time ", well below 256 KiB LIMIT).
                var sb = new StringBuilder();
                sb.Append(MsgEvent("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 25, output_tokens = 1 } } }));
                sb.Append(MsgEvent("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "tu_1", name = "run_command" } }));
                sb.Append(MsgEvent("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = "{\"command\":\"" } }));
                var chunk = string.Concat(Enumerable.Repeat("time ", 200)); // 1000 chars per delta
                for (var i = 0; i < 30; i++)
                    sb.Append(MsgEvent("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = chunk } }));
                sb.Append(MsgEvent("content_block_stop", new { type = "content_block_stop", index = 0 }));
                sb.Append(MsgEvent("message_delta", new { type = "message_delta", delta = new { stop_reason = "tool_use" }, usage = new { output_tokens = 100 } }));
                sb.Append(MsgEvent("message_stop", new { type = "message_stop" }));
                return Task.FromResult(SseTextResponse(sb.ToString()));
            }
        });

        var (t, hub, _) = await CreateProviderSessionAsync(handler);
        await using var _ = t;

        hub.Update(J(new { action = "save", route = "p1", profile = new { kind = "openai-compatible", api = Protocols.Chat, baseURL = "http://127.0.0.1:9001/v1", models = new object[] { new { id = "m1" } } } }));
        hub.Update(J(new { action = "save", route = "p2", profile = new { kind = "openai-compatible", api = Protocols.Messages, baseURL = "http://127.0.0.1:9002/v1", models = new object[] { new { id = "m2" } } } }));
        hub.Update(J(new { action = "group", group = new { id = "g1", name = "双源组", strategy = "order", autoSwitch = true, sources = new object[] { new { provider = "p1", model = "m1" }, new { provider = "p2", model = "m2" } } } }));

        // Case 1: Reasoning loop on group -> aborts in-stream, NO retry, NO source switch to p2!
        t.Route("group:g1", [], external: true);
        t.Send("开始推理");
        var r1 = await t.Wait();
        Assert.Equal("failed", r1.GetProperty("phase").GetString());
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("LOOP_REASONING", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        Assert.Equal("LOOP_REASONING", Assert.Single(t.Notes("attemptFailed")).GetProperty("code").GetString());
        Assert.Empty(t.Notes("retry"));

        // Case 2: Runaway tool args on Anthropic Messages wire -> aborts at 16 KiB with LOOP_TOOL_INPUT + escaped unit!
        mode = "runaway";
        t.Route("p2/m2", [], external: true);
        t.Send("跑命令");
        var r2 = await t.Wait();
        Assert.Equal("failed", r2.GetProperty("phase").GetString());
        Assert.Equal(2, handler.RequestCount); // exactly 1 attempt for r2
        var f2 = t.Notes("failed").Last();
        Assert.Equal("LOOP_TOOL_INPUT", f2.GetProperty("code").GetString());
        Assert.Contains("\"time \"", f2.GetProperty("text").GetString());
        Assert.Empty(t.Notes("retry"));
    }

    // ==================== #274: 流式静默看门狗 E2E ====================

    [Fact]
    public async Task Issue274_StreamIdleTimeout_ContinuousOver15Min_Reasoning4x_Keepalive_LocalStall()
    {
        var clock = new ManualClock();
        using var stall = new LocalStallMonitor(clock);
        PushStream? activeStream = null;
        TaskCompletionSource<PushStream>? streamReady = null;

        var handler = new ScriptedHttpHandler((_, _, _) =>
        {
            activeStream = new PushStream();
            streamReady?.TrySetResult(activeStream);
            return Task.FromResult(SseResponse(activeStream));
        });

        var (t, hub, _) = await CreateProviderSessionAsync(handler, clock, stall);
        await using var _ = t;

        hub.Update(J(new
        {
            action = "save",
            route = "prov",
            profile = new
            {
                kind = "openai-compatible",
                api = Protocols.Chat,
                baseURL = "http://127.0.0.1:9010/v1",
                models = new object[]
                {
                    new { id = "plain" },
                    new { id = "thinker", reasoningEfforts = new[] { "off", "low", "high" }, defaultReasoningEffort = "high" }
                }
            }
        }));

        // 1. Mid-stream silence after text emitted -> STREAM_IDLE at 60s with "60 秒" in message, NO retry (R-9 !emitted).
        streamReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Route("prov/plain", [], external: true);
        t.Send("测试静默超时");
        var s1 = await streamReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await s1.PushAndWaitDrainedAsync(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "一半回答" } } } }));
        clock.Advance(TimeSpan.FromSeconds(60));
        var d1 = await WaitLongAsync(t);
        Assert.Equal("failed", d1.GetProperty("phase").GetString());
        var f1 = t.Notes("failed").Last();
        Assert.Equal("STREAM_IDLE", f1.GetProperty("code").GetString());
        Assert.Contains("60 秒", f1.GetProperty("text").GetString());
        Assert.Empty(t.Notes("retry")); // emitted == true -> zero retry!

        // 2. Continuous stream exceeding 15 minutes (20 simulated minutes, chunk every 30s) -> completes without abort!
        streamReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Send("长流二十多分钟");
        var s2 = await streamReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 40; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            await s2.PushAndWaitDrainedAsync(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "." } } } }));
        }
        s2.Push(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "完" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n");
        s2.Complete();
        var d2 = await WaitLongAsync(t);
        Assert.Equal("completed", d2.GetProperty("phase").GetString());

        // 3. Reasoning tier 4x: 90s gap between chunks succeeds on thinker (240s), fails on plain (60s).
        streamReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Route("prov/thinker", [], external: true);
        t.Send("深度思考");
        var s3 = await streamReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await s3.PushAndWaitDrainedAsync(ChatChunk(new { choices = new[] { new { index = 0, delta = new { reasoning_content = "思考中" } } } }));
        clock.Advance(TimeSpan.FromSeconds(90)); // between 1x (60s) and 4x (240s)
        s3.Push(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "想明白了" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n");
        s3.Complete();
        var d3 = await WaitLongAsync(t);
        Assert.Equal("completed", d3.GetProperty("phase").GetString());

        // 4. Keepalive followed by total silence -> times out at short 30s threshold with "30 秒".
        streamReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Route("prov/plain", [], external: true);
        t.Send("保活后断流");
        var s4 = await streamReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await s4.PushAndWaitDrainedAsync(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "开头" } } } }) + ": keepalive\n\n");
        clock.Advance(TimeSpan.FromSeconds(30));
        var d4 = await WaitLongAsync(t);
        Assert.Equal("failed", d4.GetProperty("phase").GetString());
        var f4 = t.Notes("failed").Last();
        Assert.Equal("STREAM_IDLE", f4.GetProperty("code").GetString());
        Assert.Contains("30 秒", f4.GetProperty("text").GetString());

        // 4b. Keepalive-only stream (continuous comments, zero data frames) -> times out at 60s main threshold!
        streamReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Send("只发保活不发数据");
        var s4b = await streamReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await s4b.PushAndWaitDrainedAsync(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "首字" } } } }));
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            await s4b.PushAndWaitDrainedAsync(": keepalive\n\n");
        }
        clock.Advance(TimeSpan.FromSeconds(15)); // 60s since last data frame!
        var d4b = await WaitLongAsync(t);
        Assert.Equal("failed", d4b.GetProperty("phase").GetString());
        var f4b = t.Notes("failed").Last();
        Assert.Equal("STREAM_IDLE", f4b.GetProperty("code").GetString());
        Assert.Contains("60 秒", f4b.GetProperty("text").GetString());

        // 5. Local stall attribution: 3 rearms without provider blame; 4th expiry records Timing.localStallMs and ZERO Health.Failures!
        // First reset prov/plain health by completing one quick call.
        streamReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Send("恢复健康");
        var sOk = await streamReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        sOk.Push(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "ok" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n");
        sOk.Complete();
        await WaitLongAsync(t);
        Assert.Equal(0, hub.HealthFailuresOf("prov/plain"));

        streamReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Send("本机阻塞测试");
        var s5 = await streamReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await s5.PushAndWaitDrainedAsync(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "先出一点" } } } }));
        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(50));
            stall.RecordStall(TimeSpan.FromSeconds(45), clock.GetUtcNow());
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        var d5 = await WaitLongAsync(t);
        Assert.Equal("failed", d5.GetProperty("phase").GetString());
        var af5 = t.Notes("attemptFailed").Last();
        Assert.Equal("STREAM_IDLE", af5.GetProperty("code").GetString());
        Assert.True(af5.GetProperty("timing").GetProperty("localStallMs").GetInt64() >= 180_000);
        // Critical D-108 invariant: local stall must NEVER poison provider route Health.Failures!
        Assert.Equal(0, hub.HealthFailuresOf("prov/plain"));

        // 6. R-9 !emitted STREAM_IDLE auto-retries and succeeds on attempt 2!
        var retryAttempt = 0;
        var firstSilentReady = new TaskCompletionSource<PushStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryHandler = new ScriptedHttpHandler((_, n, _) =>
        {
            Volatile.Write(ref retryAttempt, n);
            if (n == 1)
            {
                var silent = new PushStream();
                firstSilentReady.TrySetResult(silent);
                return Task.FromResult(SseResponse(silent));
            }
            var ok = ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "重试后答复" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n";
            return Task.FromResult(SseTextResponse(ok));
        });
        var retryClock = new ManualClock();
        using var retryStall = new LocalStallMonitor(retryClock);
        var (tRetry, hubRetry, _) = await CreateProviderSessionAsync(retryHandler, retryClock, retryStall);
        await using var _retry = tRetry;
        hubRetry.Update(J(new { action = "save", route = "p", profile = new { kind = "openai-compatible", api = Protocols.Chat, baseURL = "http://127.0.0.1:9011/v1", models = new object[] { new { id = "m" } } } }));
        tRetry.Route("p/m", [], external: true);
        tRetry.Send("未出字静默重试");
        var silentStream = await firstSilentReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await silentStream.WaitForReaderAsync();
        retryClock.Advance(TimeSpan.FromSeconds(60)); // fires STREAM_IDLE with settled=true (!emitted)
        await AdvanceAfterFirstAttemptUntilAsync(retryClock, () => Volatile.Read(ref retryAttempt), 2, TimeSpan.FromSeconds(5));
        var dRetry = await WaitLongAsync(tRetry);
        Assert.Equal("completed", dRetry.GetProperty("phase").GetString());
        Assert.Equal(2, retryHandler.RequestCount);
        Assert.Contains(tRetry.Notes("retry"), n => n.GetProperty("code").GetString() == "STREAM_IDLE");
        Assert.Equal("重试后答复", tRetry.Notes("answer").Last().GetProperty("text").GetString());
    }

    // ==================== #275: 重试分类补全 E2E ====================

    [Fact]
    public async Task Issue275_Unreachable_SingleAttemptNoRetry_AndImmediateGroupFailover()
    {
        var clock = new ManualClock();
        var callsByHost = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var handler = new ScriptedHttpHandler((req, _, _) =>
        {
            var host = req.RequestUri!.Authority;
            callsByHost.AddOrUpdate(host, 1, (_, v) => v + 1);
            if (host.EndsWith(":9101", StringComparison.Ordinal))
                throw new HttpRequestException(HttpRequestError.ConnectionError, "refused",
                    new SocketException((int)SocketError.ConnectionRefused));
            var ok = ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "备用源答复" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n";
            return Task.FromResult(SseTextResponse(ok));
        });

        var (t, hub, _) = await CreateProviderSessionAsync(handler, clock);
        await using var _ = t;

        hub.Update(J(new { action = "save", route = "dead", profile = new { kind = "openai-compatible", api = Protocols.Chat, baseURL = "http://127.0.0.1:9101/v1", models = new object[] { new { id = "m" } } } }));
        hub.Update(J(new { action = "save", route = "live", profile = new { kind = "openai-compatible", api = Protocols.Chat, baseURL = "http://127.0.0.1:9102/v1", models = new object[] { new { id = "m" } } } }));
        hub.Update(J(new { action = "group", group = new { id = "g1", name = "热备组", strategy = "order", autoSwitch = true, sources = new object[] { new { provider = "dead", model = "m" }, new { provider = "live", model = "m" } } } }));

        // 1. Single unreachable source -> exactly 1 attempt, zero retry notes, immediate UNREACHABLE.
        t.Route("dead/m", [], external: true);
        t.Send("直连死端口");
        var r1 = await t.Wait();
        Assert.Equal("failed", r1.GetProperty("phase").GetString());
        Assert.Equal("UNREACHABLE", Assert.Single(t.Notes("failed")).GetProperty("code").GetString());
        Assert.Equal(1, callsByHost["127.0.0.1:9101"]);
        Assert.Empty(t.Notes("retry"));

        // D-108, D-107. Refusal at connect time delivered no memory to the provider.
        var dead = Assert.IsType<RouteModel>(hub.Find("dead/m"));
        var unsent = await Assert.ThrowsAsync<ModelError>(() => dead.BeginAsync(
            new("s","j","1/1/x",Stage.Answer,"q",[new("user","q")],[],null,[]), _ => {}, default));
        Assert.True(ProviderHub.WasNotSent(unsent));

        // Clear cooldown so dead/m is tried first in the group test.
        clock.Advance(TimeSpan.FromMinutes(2));

        // 2. Group with unreachable primary + healthy secondary -> immediately fails over to live/m without backoff!
        t.Route("group:g1", [], external: true);
        t.Send("走智能路由");
        var r2 = await t.Wait();
        Assert.Equal("completed", r2.GetProperty("phase").GetString());
        Assert.Equal("备用源答复", t.Notes("answer").Last().GetProperty("text").GetString());
        Assert.Equal(3, callsByHost["127.0.0.1:9101"]); // tried once for group
        Assert.Equal(1, callsByHost["127.0.0.1:9102"]);
        Assert.Contains(t.Notes("retry"), n => n.GetProperty("code").GetString() == "SOURCE_SWITCH");
        Assert.DoesNotContain(t.Notes("retry"), n => n.GetProperty("code").GetString() == "UNREACHABLE");
    }

    [Fact]
    public async Task Issue275_QuotaExhausted_SingleAttempt_CooldownUntilResetAt_RouteSkipsAndR8ZeroBodyLeak()
    {
        const string secretCanary = "UPSTREAM_RAW_CANARY_DO_NOT_LEAK_7788";
        var clock = new ManualClock(); // 2026-12-26 08:00 UTC = 16:00 UTC+8
        var hits = 0;

        var handler = new ScriptedHttpHandler((req, _, _) =>
        {
            var host = req.RequestUri!.Authority;
            if (host.EndsWith(":9201", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref hits);
                var resp = new HttpResponseMessage((HttpStatusCode)429)
                {
                    Content = new StringContent(
                        $"{{\"error\":{{\"code\":\"insufficient_quota\",\"message\":\"{secretCanary} 本周用量已达上限，18:00 UTC+8 后恢复\"}}}}",
                        Encoding.UTF8, "application/json")
                };
                return Task.FromResult(resp);
            }
            var ok = ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "次选源成功" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n";
            return Task.FromResult(SseTextResponse(ok));
        });

        var (t, hub, _) = await CreateProviderSessionAsync(handler, clock);
        await using var _ = t;

        hub.Update(J(new { action = "save", route = "q1", profile = new { kind = "openai-compatible", api = Protocols.Chat, baseURL = "http://127.0.0.1:9201/v1", models = new object[] { new { id = "m" } } } }));
        hub.Update(J(new { action = "save", route = "q2", profile = new { kind = "openai-compatible", api = Protocols.Chat, baseURL = "http://127.0.0.1:9202/v1", models = new object[] { new { id = "m" } } } }));
        hub.Update(J(new { action = "group", group = new { id = "g1", name = "额度组", strategy = "order", autoSwitch = true, sources = new object[] { new { provider = "q1", model = "m" }, new { provider = "q2", model = "m" } } } }));

        // 1. Direct send to q1/m -> 1 attempt only, QUOTA, zero retries, carries formatted recovery time (18:00).
        t.Route("q1/m", [], external: true);
        t.Send("额度耗尽测试");
        var r1 = await t.Wait();
        Assert.Equal("failed", r1.GetProperty("phase").GetString());
        Assert.Equal(1, hits);
        Assert.Empty(t.Notes("retry"));

        var failed = Assert.Single(t.Notes("failed"));
        Assert.Equal("QUOTA", failed.GetProperty("code").GetString());
        Assert.Contains("18:00", failed.GetProperty("text").GetString());
        var expectedReset = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero); // 18:00 UTC+8
        Assert.Equal(expectedReset, failed.GetProperty("resetAt").GetDateTimeOffset());

        // 2. Smart routing skips q1/m before 18:00 UTC+8 and exposes block="quota" + until=resetAt!
        var desc = J(hub.Describe());
        var groupSrc = desc.GetProperty("groups")[0].GetProperty("sources")[0];
        Assert.Equal("quota", groupSrc.GetProperty("block").GetString());
        Assert.Equal(expectedReset, groupSrc.GetProperty("until").GetDateTimeOffset());

        t.Route("group:g1", [], external: true);
        t.Send("恢复前走智能路由");
        var r2 = await t.Wait();
        Assert.Equal("completed", r2.GetProperty("phase").GetString());
        Assert.Equal("次选源成功", t.Notes("answer").Last().GetProperty("text").GetString());
        Assert.Equal(1, hits); // q1/m was NOT touched while cooled down!

        // 3. R-8 strict audit: upstream raw body canary MUST NOT appear in snapshot or journal files on disk!
        Assert.DoesNotContain(secretCanary, t.Snapshot().GetRawText(), StringComparison.Ordinal);
        foreach (var file in Directory.GetFiles(t.Store, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) continue;
            Assert.DoesNotContain(secretCanary, ReadSharedText(file), StringComparison.Ordinal);
        }

        // 4. After recovery time passes, q1/m is no longer blocked.
        clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(1));
        var descAfter = J(hub.Describe());
        var srcAfter = descAfter.GetProperty("groups")[0].GetProperty("sources")[0];
        Assert.False(srcAfter.TryGetProperty("block", out var blockProp), blockProp.ToString());
        Assert.False(srcAfter.TryGetProperty("until", out var untilProp), untilProp.ToString());
    }

    // D-108 (#275). A weekly quota can rest for days. A request sent afterwards and answered shows a top-up worked.
    [Fact]
    public async Task Issue275_SuccessSentAfterQuotaLiftsTheCooldown()
    {
        var handler = new ScriptedHttpHandler((_, n, _) => Task.FromResult(n switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                { Content = new StringContent("{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"resets in 120 hours\"}}") },
            2 => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") },
            _ => SseTextResponse(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "ok" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n")
        }));
        var (t, hub, _) = await CreateProviderSessionAsync(handler, new ManualClock());
        await using var session = t;
        hub.Update(J(new { action = "save", route = "q1", profile = new { kind = "openai-compatible", api = Protocols.Chat,
            baseURL = "http://127.0.0.1:9201/v1", models = new object[] { new { id = "m" } } } }));
        var model = Assert.IsType<RouteModel>(hub.Find("q1/m"));
        var turn = new Turn("s","j","1/1/x",Stage.Answer,"q",[new("user","q")],[],null,[]);
        Assert.Equal("QUOTA", (await Assert.ThrowsAsync<ModelError>(() => model.BeginAsync(turn, _ => {}, default))).Code);
        // A short rate limit does not prove that the quota is back.
        Assert.Equal("RATE_LIMIT", (await Assert.ThrowsAsync<ModelError>(() => model.BeginAsync(turn, _ => {}, default))).Code);
        Assert.Equal("quota", hub.BlockOf(model));
        await model.BeginAsync(turn, _ => {}, default);
        Assert.Null(hub.BlockOf(model));
    }

    [Fact]
    public async Task Issue275_LateSuccessCannotClearConcurrentQuota()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptedHttpHandler((_, n, _) => n == 1 ? pending.Task :
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("{\"error\":{\"code\":\"insufficient_quota\"}}")
            }));
        var (t, hub, _) = await CreateProviderSessionAsync(handler, new ManualClock());
        await using var session = t;
        hub.Update(J(new { action = "save", route = "q1", profile = new { kind = "openai-compatible", api = Protocols.Chat,
            baseURL = "http://127.0.0.1:9201/v1", models = new object[] { new { id = "m" } } } }));
        var model = Assert.IsType<RouteModel>(hub.Find("q1/m"));
        var turn = new Turn("s","j","1/1/x",Stage.Answer,"q",[new("user","q")],[],null,[]);
        var first = model.BeginAsync(turn, _ => {}, default);
        var quota = await Assert.ThrowsAsync<ModelError>(() => model.BeginAsync(turn, _ => {}, default));
        Assert.Equal("QUOTA", quota.Code);
        pending.SetResult(SseTextResponse(ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "ok" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n"));
        await first;
        Assert.Equal("quota", hub.BlockOf(model));
    }

    [Fact]
    public async Task Issue275_Ordinary429StaysRateLimit_AndMidConnectionResetStaysTransport()
    {
        var clock = new ManualClock();
        var mode = "rate";
        var attempt = 0;
        var handler = new ScriptedHttpHandler((_, _, _) =>
        {
            var n = Interlocked.Increment(ref attempt);
            if (mode == "rate")
            {
                if (n == 1)
                {
                    var r = new HttpResponseMessage((HttpStatusCode)429)
                    {
                        Content = new StringContent("{\"error\":{\"message\":\"Too many requests per minute, please slow down\"}}", Encoding.UTF8, "application/json")
                    };
                    r.Headers.TryAddWithoutValidation("Retry-After", "1");
                    return Task.FromResult(r);
                }
                var ok = ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "限流重试成功" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n";
                return Task.FromResult(SseTextResponse(ok));
            }
            if (n == 1)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "reset by peer",
                    new SocketException((int)SocketError.ConnectionReset));
            var ok2 = ChatChunk(new { choices = new[] { new { index = 0, delta = new { content = "断连重试成功" }, finish_reason = "stop" } } }) + "data: [DONE]\n\n";
            return Task.FromResult(SseTextResponse(ok2));
        });

        var (t, hub, _) = await CreateProviderSessionAsync(handler, clock);
        await using var _ = t;
        hub.Update(J(new { action = "save", route = "p", profile = new { kind = "openai-compatible", api = Protocols.Chat, baseURL = "http://127.0.0.1:9210/v1", models = new object[] { new { id = "m" } } } }));
        t.Route("p/m", [], external: true);

        // Ordinary 429 stays RATE_LIMIT and retries via R-9 backoff.
        t.Send("普通限流");
        await AdvanceAfterFirstAttemptUntilAsync(clock, () => Volatile.Read(ref attempt), 2, TimeSpan.FromSeconds(2));
        var r1 = await WaitLongAsync(t);
        Assert.Equal("completed", r1.GetProperty("phase").GetString());
        Assert.Contains(t.Notes("retry"), n => n.GetProperty("code").GetString() == "RATE_LIMIT");
        Assert.Equal("限流重试成功", t.Notes("answer").Last().GetProperty("text").GetString());

        // ConnectionReset stays TRANSPORT and retries via R-9 backoff (not UNREACHABLE).
        mode = "reset";
        Interlocked.Exchange(ref attempt, 0);
        t.Send("中途断连");
        await AdvanceAfterFirstAttemptUntilAsync(clock, () => Volatile.Read(ref attempt), 2, TimeSpan.FromSeconds(2));
        var r2 = await WaitLongAsync(t);
        Assert.Equal("completed", r2.GetProperty("phase").GetString());
        Assert.Contains(t.Notes("retry"), n => n.GetProperty("code").GetString() == "TRANSPORT");
        Assert.Equal("断连重试成功", t.Notes("answer").Last().GetProperty("text").GetString());
    }

    // ==================== 综合合成故障探针（#273 / #274 / #275） ====================

    [Fact]
    public void SyntheticFaultProbes_BackoffAndGroupSwitchPolicyInvariants()
    {
        // #273: All three degeneration codes NEVER enter backoff retry.
        foreach (var code in new[] { "LOOP_REPEATED_CALL", "LOOP_REASONING", "LOOP_TOOL_INPUT" })
        {
            Assert.Null(Contracts.Backoff(new ModelError(code, settled: true), 1, true, 0.5));
            Assert.Null(Contracts.Backoff(new ModelError(code, settled: false), 1, true, 0.5));
        }

        // #274: STREAM_IDLE retries ONLY when settled == true (!emitted), NEVER when settled == false (emitted).
        Assert.NotNull(Contracts.Backoff(new ModelError("STREAM_IDLE", settled: true), 1, true, 0.5));
        Assert.Null(Contracts.Backoff(new ModelError("STREAM_IDLE", settled: false), 1, true, 0.5));

        // #275: UNREACHABLE and QUOTA NEVER enter backoff retry even when settled == true.
        Assert.Null(Contracts.Backoff(new ModelError("UNREACHABLE", settled: true), 1, true, 0.5));
        Assert.Null(Contracts.Backoff(new ModelError("QUOTA", settled: true), 1, true, 0.5));
        Assert.Null(Contracts.Backoff(new ModelError("QUOTA", settled: false), 1, true, 0.5));

        // Ordinary RATE_LIMIT & TRANSPORT keep R-9 backoff when settled == true.
        Assert.NotNull(Contracts.Backoff(new ModelError("RATE_LIMIT", settled: true), 1, true, 0.5));
        Assert.NotNull(Contracts.Backoff(new ModelError("TRANSPORT", settled: true), 1, true, 0.5));
    }
}
