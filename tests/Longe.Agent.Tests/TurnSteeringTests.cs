using System.Text;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// R-2, R-3, R-10, R-16, R-17, R-25, R-51, D-109 (#278).
// End-to-end verification of Longe Agent in-turn steering: admission, idempotency, queue cap,
// safe-boundary delivery, non-interruption, R-25/R-51 attachments (Alma #588), plan-wait exclusion,
// non-escalation, terminal draft return, restart recovery, and R-16 dual-window draft isolation.
public sealed class TurnSteeringTests
{
    private sealed class ControlledModel : IModel
    {
        private readonly Func<Turn, int, Action<string>, CancellationToken, Task<Completion>> handler;
        private int stepCount;
        internal readonly List<Turn> Seen = [];
        public ModelProfile Profile { get; }

        internal ControlledModel(
            Func<Turn, int, Action<string>, CancellationToken, Task<Completion>> handler,
            string id = "steer-model",
            bool external = false,
            bool images = true,
            bool dialogue = true,
            int maxInput = 262144)
        {
            this.handler = handler;
            Profile = new ModelProfile(id, "插话测试模型", external ? "https://api.example.invalid" : "local",
                external, 300000, 2048, SupportsTools: true, MaxInput: maxInput, Dialogue: dialogue, Images: images);
        }

        public bool AllowRetry => false;
        public Func<Turn, int> MeasureInput { get; init; } = _ => 128;
        public int Measure(Turn turn) => MeasureInput(turn);

        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            var n = Interlocked.Increment(ref stepCount);
            lock (Seen) Seen.Add(turn);
            return handler(turn, n, onText, token);
        }
    }

    private static (TestSession T, string Folder) CreateProjectSession(
        IModel model,
        string mode = "ask",
        bool external = false,
        string? agent = null)
    {
        var t = new TestSession([new PracticeModel(), model]);
        var folder = Path.Combine(t.Root, "work");
        Directory.CreateDirectory(Path.Combine(folder, "src"));
        File.WriteAllText(Path.Combine(folder, "src/app.txt"), "hello\nworld\n");
        t.Id = Wire.Id();
        t.Call("create", agent == null ? new { session = t.Id } : new { session = t.Id, agent });
        t.Call("project", new { session = t.Id, expected = t.Seq, root = folder }, true);
        t.Route(model.Profile.Id, [], external: external);
        if (mode != "ask")
            t.Call("access", new { session = t.Id, expected = t.Seq, mode }, true);
        return (t, folder);
    }

    private static JsonElement Attach(TestSession t, string name, string type, byte[] data)
    {
        var id = Wire.Id();
        var version = t.Snapshot().GetProperty("draftVersion").GetInt64();
        return t.Call("attach", new
        {
            session = t.Id,
            id,
            version,
            name,
            type,
            size = data.Length,
            offset = 0,
            data = Convert.ToBase64String(data)
        });
    }

    private static JsonElement Steer(TestSession t, string text, string? requestId = null, string[]? attachments = null)
    {
        t.Save(text);
        var snap = t.Snapshot();
        var ids = attachments ?? snap.GetProperty("attachments").EnumerateArray()
            .Select(a => a.GetProperty("id").GetString()!).ToArray();
        return t.Call("steer", new
        {
            session = t.Id,
            task = snap.GetProperty("task").GetString()!,
            request = requestId ?? Wire.Id(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString()!,
            text,
            attachments = ids.Length == 0 ? null : ids
        });
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 8000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (!predicate())
            await Task.Delay(10, cts.Token);
    }

    [Fact]
    public async Task ToolRunning_SteerDoesNotCancelTool_AndDeliversAtSafeBoundaryAfterToolCloses()
    {
        var startedFlag = Path.Combine(Path.GetTempPath(), "longe-steer-started-" + Wire.Id());
        var releaseFlag = Path.Combine(Path.GetTempPath(), "longe-steer-release-" + Wire.Id());
        try
        {
            var cmd = $"touch \"{startedFlag}\" && while [ ! -f \"{releaseFlag}\" ]; do sleep 0.02; done && echo TOOL_DONE_OK";
            var model = new ControlledModel((turn, step, _, _) =>
            {
                if (step == 1)
                {
                    return Task.FromResult(new Completion("先跑工具",
                        [new ToolCall("c-1", ProjectTools.Run, JsonSerializer.Serialize(new { command = cmd }, TestWire.Json))],
                        new(10, 5)));
                }
                return Task.FromResult(new Completion("已按插话整理为列表", [], new(12, 8)));
            });

            var (t, _) = CreateProjectSession(model, mode: "full");
            await using var _ = t;
            t.Send("帮我检查目录");

            // Wait until the command tool has actually started executing (open tool boundary).
            await WaitUntilAsync(() => File.Exists(startedFlag));
            Assert.True(t.Snapshot().GetProperty("canSteer").GetBoolean());
            Assert.Empty(t.Notes("toolResult"));

            // Send steering while tool is still running.
            var reqId = Wire.Id();
            var receipt = Steer(t, "请顺便把结论用列表输出", reqId);
            Assert.Equal("steerAccepted", receipt.GetProperty("state").GetString());
            Assert.Equal("queued", receipt.GetProperty("steerStatus").GetString());
            Assert.Equal(1, t.Snapshot().GetProperty("steerQueuedCount").GetInt32());
            // Must NOT deliver while tool is still open!
            Assert.Empty(t.Notes("steerDelivered"));

            // Allow the tool to finish cleanly (verifies steering did NOT cancel the tool).
            File.WriteAllText(releaseFlag, "go");
            var finalState = await t.Wait();
            Assert.Equal("completed", finalState.GetProperty("phase").GetString());
            Assert.Equal(2, model.Seen.Count);

            // Verify journal ordering: toolStarted < steerAccepted < toolResult < step 2 modelIntent < dispatch < steerDelivered.
            var history = t.History().EnumerateArray().ToArray();
            long SeqOf(Func<JsonElement, bool> match) =>
                history.First(e => match(e.GetProperty("item"))).GetProperty("seq").GetInt64();
            var toolStartedSeq = SeqOf(i => i.GetProperty("kind").GetString() == "toolStarted");
            var steerAcceptedSeq = SeqOf(i => i.GetProperty("kind").GetString() == "steerAccepted");
            var toolResultSeq = SeqOf(i => i.GetProperty("kind").GetString() == "toolResult");
            var steerDeliveredSeq = SeqOf(i => i.GetProperty("kind").GetString() == "steerDelivered");
            var secondIntentSeq = history.Where(e => e.GetProperty("item").GetProperty("kind").GetString() == "modelIntent")
                .Skip(1).First().GetProperty("seq").GetInt64();
            Assert.True(toolStartedSeq < steerAcceptedSeq);
            var secondDispatchSeq = history.Where(e => e.GetProperty("item").GetProperty("kind").GetString() == "dispatch")
                .Skip(1).First().GetProperty("seq").GetInt64();
            Assert.True(toolResultSeq < secondIntentSeq);
            Assert.True(secondIntentSeq < secondDispatchSeq);
            Assert.True(secondDispatchSeq < steerDeliveredSeq);

            // Step 2 model turn receives the steered user message right after the closed tool result.
            var step2 = model.Seen[1];
            Assert.Equal("tool", step2.Messages[^2].Role);
            Assert.Contains("TOOL_DONE_OK", step2.Messages[^2].Content);
            Assert.Equal("user", step2.Messages[^1].Role);
            Assert.Contains("请顺便把结论用列表输出", step2.Messages[^1].Content);

            var deliveredNote = Assert.Single(t.Notes("steerDelivered"));
            Assert.Equal(step2.Step, deliveredNote.GetProperty("step").GetString());
            Assert.Empty(t.Notes("steerNotDelivered"));

            var lookup = t.Call("lookup", new { session = t.Id, request = reqId });
            Assert.Equal("steerDelivered", lookup.GetProperty("state").GetString());
            Assert.Equal("delivered", lookup.GetProperty("steerStatus").GetString());
            Assert.Equal(step2.Step, lookup.GetProperty("deliveredStep").GetString());
        }
        finally
        {
            if (File.Exists(startedFlag)) File.Delete(startedFlag);
            if (File.Exists(releaseFlag)) File.Delete(releaseFlag);
        }
    }

    [Fact]
    public void D109_PracticeMeeting_UsesLatestExplicitCorrection()
    {
        var question = PracticeModel.CorrectMeetingTime(TestSession.Prompt,
            ["上一场 10:30 结束", "更正，上一场会议 11:00 结束", "请列出依据"]);
        Assert.Contains("上一场会议 11:00 结束", question);
        Assert.DoesNotContain("上一场 10:00 结束", question);
        Assert.Contains("10:09、10:10", question);
    }

    [Fact]
    public async Task D109_TrimmingToolsKeepsEarlierImageOmitted()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ControlledModel(async (_, step, _, token) =>
        {
            if (step <= 2)
                return new Completion("读取文件", [new ToolCall($"read-{step}", ProjectTools.ReadFile,
                    JsonSerializer.Serialize(new { path = "src/app.txt" }, TestWire.Json))], new(10, 5));
            if (step == 3)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return new Completion("完成", [], new(10, 5));
        }, maxInput: 10000)
        {
            MeasureInput = turn => turn.Messages[^1].Content.Contains("补发截图") &&
                (turn.Messages.Count(m => m.Files is { Length: > 0 }) > 1 ||
                 turn.Messages.First(m => m.Role == "tool").Content.Contains("OLD_TOOL")) ? 400000 : 128
        };
        var (t, folder) = CreateProjectSession(model, mode: "full");
        await using var _ = t;
        File.WriteAllText(Path.Combine(folder, "src/app.txt"), "OLD_TOOL" + new string('x', 600));
        var image = AttachmentTests.Png(1500, 1500);
        Attach(t, "old.png", "image/png", image);
        var oldId = t.Snapshot().GetProperty("attachments")[0].GetProperty("id").GetString()!;
        t.Call("submit", t.Request("读文件") with { Attachments = [oldId] });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Attach(t, "new.png", "image/png", image);
        Steer(t, "补发截图");
        release.TrySetResult();
        await t.Wait();
        Assert.Single(t.Notes("steerDelivered"));
        var sent = model.Seen[^1].Messages;
        Assert.Contains(sent, line => line.Content.Contains("old.png") && line.Files == null);
        Assert.Equal("new.png", Assert.Single(sent[^1].Files!).Stamp.Name);
        Assert.DoesNotContain("OLD_TOOL", sent.First(m => m.Role == "tool").Content);
    }

    [Fact]
    public async Task D109_ContinuationOverBudget_PreservesAnswerAndReturnsSteer()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ControlledModel(async (_, _, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return new Completion("已完成的回复", [], new(10, 5));
        })
        {
            MeasureInput = turn => turn.Messages[^1].Content.Contains("超出预算的插话") ? 400000 : 128
        };
        var (t, _) = CreateProjectSession(model);
        await using var _ = t;
        t.Send("原问题");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Steer(t, "超出预算的插话");
        release.TrySetResult();
        var done = await t.Wait();
        Assert.Equal("completed", done.GetProperty("phase").GetString());
        Assert.Equal("已完成的回复", Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
        Assert.Equal("超出预算的插话", done.GetProperty("draft").GetString());
        Assert.Single(model.Seen);
    }

    [Fact]
    public async Task StreamingModel_SteerDoesNotInterruptStream_AndDeliversAtPostStreamSafeBoundary()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStep1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step1Cancelled = false;

        var model = new ControlledModel(async (turn, step, onText, token) =>
        {
            if (step == 1)
            {
                onText("正在流式输出前半段…");
                streamingStarted.TrySetResult();
                try { await releaseStep1.Task.WaitAsync(token); }
                catch (OperationCanceledException) { step1Cancelled = true; throw; }
                onText("后半段结束。");
                return new Completion("正在流式输出前半段…后半段结束。", [], new(10, 10));
            }
            return new Completion("已补充边界条件。", [], new(15, 10));
        });

        var (t, _) = CreateProjectSession(model, mode: "ask");
        await using var _ = t;
        t.Send("先给我一个方案");
        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var liveSnap = t.Snapshot();
        Assert.True(liveSnap.GetProperty("busy").GetBoolean());
        Assert.True(liveSnap.GetProperty("canSteer").GetBoolean());
        Assert.Contains("正在流式输出前半段", liveSnap.GetProperty("stream").GetString());

        Steer(t, "请补充边界条件");
        Assert.Empty(t.Notes("steerDelivered"));

        releaseStep1.TrySetResult();
        var done = await t.Wait();
        Assert.False(step1Cancelled);
        Assert.Equal("completed", done.GetProperty("phase").GetString());
        Assert.Equal(2, model.Seen.Count);
        Assert.Single(t.Notes("steerDelivered"));
        Assert.Empty(t.Notes("steerNotDelivered"));

        var step2 = model.Seen[1];
        Assert.Equal("assistant", step2.Messages[^2].Role);
        Assert.Contains("正在流式输出前半段", step2.Messages[^2].Content);
        Assert.Equal("user", step2.Messages[^1].Role);
        Assert.Contains("请补充边界条件", step2.Messages[^1].Content);
        // The finished first answer stays in the record, before the second one.
        Assert.Equal(["正在流式输出前半段…后半段结束。", "已补充边界条件。"],
            t.Notes("answer").Select(n => n.GetProperty("text").GetString()));
    }

    [Theory]
    [InlineData("fail", "failed")]
    [InlineData("stop", "stopped")]
    [InlineData("lostFile", "completed")]
    public async Task D109_CompletedAnswerSurvivesWhateverHappensToItsContinuation(string next, string phase)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ControlledModel(async (_, step, _, token) =>
        {
            if (step == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return new Completion("第一段完整答复", [], new(10, 5));
            }
            second.TrySetResult();
            if (next == "fail") throw new ModelError("SERVER");
            await Task.Delay(Timeout.Infinite, token);
            return new Completion("unreachable", [], new(1, 1));
        });
        var (t, _) = CreateProjectSession(model);
        await using var _ = t;
        t.Send("原问题");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (next == "lostFile") Attach(t, "名单.txt", "text/plain", "甲乙丙"u8.ToArray());
        Steer(t, "再补一句");
        if (next == "lostFile")
        {
            var id = t.Notes("steerAccepted").Single().GetProperty("attachments")[0].GetProperty("id").GetString()!;
            foreach (var path in Directory.GetFiles(t.Root, "*" + id + "*", SearchOption.AllDirectories)) File.Delete(path);
        }
        release.TrySetResult();
        if (next == "stop")
        {
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
            t.Call("stop", new { session = t.Id, task = t.Current });
        }
        var done = await t.Wait();
        Assert.Equal(phase, done.GetProperty("phase").GetString());
        Assert.Equal("第一段完整答复", Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
        if (next == "lostFile") Assert.Equal("再补一句", done.GetProperty("draft").GetString());
        else Assert.Single(t.Notes("steerDelivered"));
    }

    [Fact]
    public async Task UserStop_ReturnsQueuedSteersVerbatimToDraft_WithZeroNewTurnOrRequest()
    {
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ControlledModel(async (_, _, onText, token) =>
        {
            onText("开始处理");
            streaming.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new Completion("unreachable", [], new(1, 1));
        });

        var (t, _) = CreateProjectSession(model, mode: "ask");
        await using var _ = t;
        t.Send("主任务");
        await streaming.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var req1 = Wire.Id();
        var req2 = Wire.Id();
        Steer(t, "补话一", req1);
        Steer(t, "补话二", req2);
        Assert.Equal(2, t.Snapshot().GetProperty("steerQueuedCount").GetInt32());

        t.Call("stop", new { session = t.Id, task = t.Current });
        var stopped = await t.Wait();
        Assert.Equal("stopped", stopped.GetProperty("phase").GetString());

        // Never auto-starts a new turn or makes a second model request!
        Assert.Single(model.Seen);
        Assert.Single(t.Notes("accepted"));
        Assert.Empty(t.Notes("steerDelivered"));

        var returned = t.Notes("steerNotDelivered").ToArray();
        Assert.Equal(2, returned.Length);
        Assert.Equal("补话一", returned[0].GetProperty("text").GetString());
        Assert.Equal("USER_STOP", returned[0].GetProperty("code").GetString());
        Assert.Equal("补话二", returned[1].GetProperty("text").GetString());
        Assert.Equal("USER_STOP", returned[1].GetProperty("code").GetString());

        // Returned verbatim to composer draft.
        Assert.Equal("补话一\n\n补话二", stopped.GetProperty("draft").GetString());

        var lookup1 = t.Call("lookup", new { session = t.Id, request = req1 });
        Assert.Equal("steerNotDelivered", lookup1.GetProperty("state").GetString());
        Assert.Equal("USER_STOP", lookup1.GetProperty("notDeliveredCode").GetString());
    }

    [Fact]
    public async Task FailureOrEarlyEndBeforeBoundary_AndCrashRecovery_SettleSteersAsNotDeliveredAndReturnDraft()
    {
        // Case 1: Model failure before boundary.
        var startedFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var triggerFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failModel = new ControlledModel(async (_, _, onText, token) =>
        {
            onText("试探");
            startedFail.TrySetResult();
            await triggerFail.Task.WaitAsync(token);
            throw new ModelError("SERVER");
        });
        var (t1, _) = CreateProjectSession(failModel, mode: "ask");
        await using (t1)
        {
            t1.Send("会失败的任务");
            await startedFail.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Steer(t1, "别忘了检查空值");
            triggerFail.TrySetResult();
            var failed = await t1.Wait();
            Assert.Equal("failed", failed.GetProperty("phase").GetString());
            Assert.Single(failModel.Seen);
            Assert.Empty(t1.Notes("steerDelivered"));
            var nd = Assert.Single(t1.Notes("steerNotDelivered"));
            Assert.Equal("SERVER", nd.GetProperty("code").GetString());
            Assert.Equal("别忘了检查空值", failed.GetProperty("draft").GetString());
        }

        // Case 2: Task ends early before safe boundary (NEEDS_INPUT finishes turn immediately on step 1).
        var startedEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var triggerEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlyEndModel = new ControlledModel(async (_, _, onText, token) =>
        {
            onText("需要确认：范围是什么？");
            startedEnd.TrySetResult();
            await triggerEnd.Task.WaitAsync(token);
            return new Completion("需要确认：范围是什么？", [], new(5, 5), NeedsInput: true);
        });
        var (t2, _) = CreateProjectSession(earlyEndModel, mode: "ask");
        await using (t2)
        {
            t2.Send("会提前结束的任务");
            await startedEnd.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Steer(t2, "补充说明");
            triggerEnd.TrySetResult();
            var completed = await t2.Wait();
            Assert.Equal("completed", completed.GetProperty("phase").GetString());
            Assert.Single(earlyEndModel.Seen);
            Assert.Empty(t2.Notes("steerDelivered"));
            var nd = Assert.Single(t2.Notes("steerNotDelivered"));
            Assert.Equal("NEEDS_INPUT", nd.GetProperty("code").GetString());
            Assert.Equal("补充说明", completed.GetProperty("draft").GetString());
        }

        // Case 3: Crash / restart recovery (`Journal.Recover` via `reconcile`).
        await using var t3 = new TestSession();
        await t3.Desk.DisposeAsync();
        var crashSessionId = Wire.Id();
        var crashTaskId = Wire.Id();
        var crashReqId = Wire.Id();
        var crashSteerReqId = Wire.Id();
        using (var j = new Journal(t3.Store, t3.App.Identity, TimeProvider.System))
        {
            var s = j.Create(crashSessionId, tutorial: true);
            j.Append(s, new Note("accepted", "崩溃前任务", crashTaskId, JobState.Accepted, crashReqId, "fp-main", Model: "practice"));
            j.Append(s, new Note("running", "", crashTaskId, JobState.Running));
            j.Append(s, new Note("steerAccepted", "崩溃前排队的插话", crashTaskId, Request: crashSteerReqId, Fingerprint: "fp-steer", Step: "1"));
            // D-109. Simulate a crash after the first disposition, before writing the draft.
            j.Append(s, new Note("steerAccepted", "仍在排队", crashTaskId, Request: Wire.Id(), Fingerprint: "fp-second", Step: "2"));
            j.Append(s, new Note("steerNotDelivered", "崩溃前排队的插话", crashTaskId, Request: crashSteerReqId, Code: "USER_STOP"));
        }
        await t3.Restart();
        t3.Id = crashSessionId;
        Assert.True(t3.Snapshot().GetProperty("orphan").GetBoolean());
        t3.Call("reconcile", new { session = crashSessionId, expected = t3.Seq });
        var recovered = t3.Snapshot();
        Assert.Equal("interrupted", recovered.GetProperty("phase").GetString());
        Assert.Equal("崩溃前排队的插话\n\n仍在排队", recovered.GetProperty("draft").GetString());
        var recoveredNd = t3.Notes("steerNotDelivered").ToArray();
        Assert.Equal(2, recoveredNd.Length);
        Assert.Equal("RESTART", recoveredNd[1].GetProperty("code").GetString());
        Assert.Equal(crashSteerReqId, recoveredNd[0].GetProperty("request").GetString());
    }

    [Fact]
    public async Task Idempotency_QueueCap_AndFifoOrderMergeDelivery()
    {
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ControlledModel(async (_, step, onText, token) =>
        {
            if (step == 1)
            {
                onText("step1");
                streaming.TrySetResult();
                await release.Task.WaitAsync(token);
                return new Completion("step1", [], new(5, 5));
            }
            return new Completion("step2", [], new(8, 5));
        });

        var (t, _) = CreateProjectSession(model, mode: "ask");
        await using var _ = t;
        t.Send("开始");
        await streaming.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var req1 = Wire.Id();
        t.Save("第一条");
        var snap1 = t.Snapshot();
        var payload1 = new
        {
            session = t.Id,
            task = snap1.GetProperty("task").GetString()!,
            request = req1,
            draftVersion = snap1.GetProperty("draftVersion").GetInt64(),
            revision = snap1.GetProperty("revision").GetString()!,
            text = "第一条"
        };
        var first = t.Call("steer", payload1);
        Assert.Equal("steerAccepted", first.GetProperty("state").GetString());

        // Exact same requestId + payload -> idempotent replay, never enqueued twice.
        var replay = t.Call("steer", payload1);
        Assert.Equal("steerAccepted", replay.GetProperty("state").GetString());
        Assert.Equal(first.GetProperty("acceptedSeq").GetInt64(), replay.GetProperty("acceptedSeq").GetInt64());
        Assert.Equal(1, t.Snapshot().GetProperty("steerQueuedCount").GetInt32());

        // Same requestId + different text -> CONFLICT.
        var conflict = Assert.Throws<DeskError>(() => t.Call("steer", new
        {
            session = t.Id,
            task = snap1.GetProperty("task").GetString()!,
            request = req1,
            draftVersion = snap1.GetProperty("draftVersion").GetInt64(),
            revision = snap1.GetProperty("revision").GetString()!,
            text = "篡改内容"
        }));
        Assert.Equal("CONFLICT", conflict.Code);

        // D-109: 第一条 + two line breaks + this input would exceed the return draft by one.
        var tooLong = new string('文', 31996);
        Assert.Equal("STEER_QUEUE_FULL", Assert.Throws<DeskError>(() => Steer(t, tooLong)).Code);
        Assert.Equal(tooLong, t.Snapshot().GetProperty("draft").GetString());
        Assert.Equal(1, t.Snapshot().GetProperty("steerQueuedCount").GetInt32());

        // Fill remaining 3 slots (queue cap = 4).
        var req2 = Wire.Id();
        var req3 = Wire.Id();
        var req4 = Wire.Id();
        Steer(t, "第二条", req2);
        Steer(t, "第三条", req3);
        Steer(t, "第四条", req4);
        Assert.Equal(4, t.Snapshot().GetProperty("steerQueuedCount").GetInt32());

        // 5th steer must be rejected with STEER_QUEUE_FULL and leave draft intact!
        var fullErr = Assert.Throws<DeskError>(() => Steer(t, "第五条超限"));
        Assert.Equal("STEER_QUEUE_FULL", fullErr.Code);
        Assert.Equal("第五条超限", t.Snapshot().GetProperty("draft").GetString());

        // Release stream -> all 4 delivered in strict FIFO order on Step 2.
        release.TrySetResult();
        var done = await t.Wait();
        Assert.Equal("completed", done.GetProperty("phase").GetString());
        Assert.Equal(2, model.Seen.Count);

        var step2User = model.Seen[1].Messages[^1];
        Assert.Equal("user", step2User.Role);
        var p1 = step2User.Content.IndexOf("第一条", StringComparison.Ordinal);
        var p2 = step2User.Content.IndexOf("第二条", StringComparison.Ordinal);
        var p3 = step2User.Content.IndexOf("第三条", StringComparison.Ordinal);
        var p4 = step2User.Content.IndexOf("第四条", StringComparison.Ordinal);
        Assert.True(p1 >= 0 && p1 < p2 && p2 < p3 && p3 < p4);

        var delivered = t.Notes("steerDelivered").ToArray();
        Assert.Equal(4, delivered.Length);
        Assert.Equal([req1, req2, req3, req4], delivered.Select(d => d.GetProperty("request").GetString()!).ToArray());

        // Reusing a steer request ID on a later `submit` must also conflict.
        var submitReuse = t.Request("重用请求号") with { Request = req1 };
        Assert.Equal("CONFLICT", Assert.Throws<DeskError>(() => t.Call("submit", submitReuse)).Code);
    }

    [Fact]
    public async Task SteerNeverEscalatesAuthority_RejectsExtraFields_AndDoesNotApprovePendingAction()
    {
        var model = new ControlledModel((turn, step, _, _) =>
        {
            if (step == 1)
            {
                return Task.FromResult(new Completion("准备修改文件",
                    [new ToolCall("w-1", ProjectTools.WriteFile,
                        JsonSerializer.Serialize(new { path = "src/new.txt", content = "created" }, TestWire.Json))],
                    new(10, 5)));
            }
            return Task.FromResult(new Completion("已处理完文件和补充要求", [], new(10, 5)));
        });

        var (t, folder) = CreateProjectSession(model, mode: "ask");
        await using var _ = t;
        t.Send("新建 src/new.txt");

        // Wait until paused for owner action approval (`WaitingActionApproval`).
        var preview = await t.Wait("action");
        var snap = t.Snapshot();
        Assert.Equal("ask", snap.GetProperty("access").GetString());
        Assert.Equal("action", snap.GetProperty("pending").GetString());
        Assert.True(snap.GetProperty("canSteer").GetBoolean());

        // Extra authority-escalating fields must be structurally rejected by Wire.Json (`BAD_INPUT`).
        t.Save("越权测试");
        snap = t.Snapshot();
        foreach (object badPayload in new object[]
        {
            new { session = t.Id, task = t.Current, request = Wire.Id(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString()!, text = "越权测试", mode = "full" },
            new { session = t.Id, task = t.Current, request = Wire.Id(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString()!, text = "越权测试", approve = true },
            new { session = t.Id, task = t.Current, request = Wire.Id(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString()!, text = "越权测试", model = "practice" },
            new { session = t.Id, task = t.Current, request = Wire.Id(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString()!, text = "越权测试", write = true },
            new { session = t.Id, task = t.Current, request = Wire.Id(), draftVersion = snap.GetProperty("draftVersion").GetInt64(), revision = snap.GetProperty("revision").GetString()!, text = "越权测试", destination = "https://evil.invalid" }
        })
        {
            Assert.Equal("BAD_INPUT", Assert.Throws<DeskError>(() => t.Call("steer", badPayload)).Code);
        }

        // Valid steer while waiting on action approval: queues cleanly WITHOUT approving or widening mode!
        Steer(t, "写完后再检查一下格式");
        var afterSteer = t.Snapshot();
        Assert.Equal("ask", afterSteer.GetProperty("access").GetString());
        Assert.Equal("action", afterSteer.GetProperty("pending").GetString());
        Assert.False(File.Exists(Path.Combine(folder, "src/new.txt")));
        Assert.Empty(t.Notes("steerDelivered"));

        // Owner approves on trusted surface -> tool writes & closes -> Step 2 delivers queued steer!
        t.Decide(preview, approve: true);
        var done = await t.Wait();
        Assert.Equal("completed", done.GetProperty("phase").GetString());
        Assert.True(File.Exists(Path.Combine(folder, "src/new.txt")));
        Assert.Single(t.Notes("steerDelivered"));
        Assert.Contains("写完后再检查一下格式", model.Seen[1].Messages[^1].Content);
    }

    [Fact]
    public async Task SteerWithAttachments_EnforcesR25AndR51_AndDeliversBytesToBothWires_PreventingAlma588()
    {
        var png = AttachmentTests.Png(4, 3);
        var txt = Encoding.UTF8.GetBytes("LOG_LINE_42\n");

        // Case 1: Vision external model — steer carries both PNG image and UTF-8 text attachment.
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visionModel = new ControlledModel(async (_, step, onText, token) =>
        {
            if (step == 1)
            {
                onText("正在分析");
                streaming.TrySetResult();
                await release.Task.WaitAsync(token);
                return new Completion("第一步完成", [], new(10, 5));
            }
            return new Completion("看到了你补发的截图和日志", [], new(12, 8));
        }, id: "vision-ext", external: true, images: true);

        var (t1, _) = CreateProjectSession(visionModel, mode: "ask", external: true);
        await using (t1)
        {
            t1.Send("先看看情况");
            await streaming.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Attach(t1, "bug.png", "image/png", png);
            Attach(t1, "trace.log", Attachments.Text, txt);
            Steer(t1, "补发报错截图和日志");
            // R-25 / D-109: two queued files plus nine more cannot return to one draft.
            for (var i = 0; i < 9; ++i)
                Attach(t1, $"extra-{i}.log", Attachments.Text, Encoding.UTF8.GetBytes($"line {i}"));
            Assert.Equal("STEER_QUEUE_FULL", Assert.Throws<DeskError>(() => Steer(t1, "额外附件")).Code);
            Assert.Equal(9, t1.Snapshot().GetProperty("attachments").GetArrayLength());

            release.TrySetResult();
            var done = await t1.Wait();
            Assert.Equal("completed", done.GetProperty("phase").GetString());
            Assert.Equal(2, visionModel.Seen.Count);

            var step2 = visionModel.Seen[1];
            var steeredLine = step2.Messages[^1];
            Assert.Equal("user", steeredLine.Role);
            Assert.Contains("补发报错截图和日志", steeredLine.Content);
            Assert.Contains("LOG_LINE_42", steeredLine.Content);
            var imgFile = Assert.Single(steeredLine.Files!);
            Assert.Equal("bug.png", imgFile.Stamp.Name);
            Assert.Equal(png, imgFile.Data);

            // Prove BOTH Chat Completions and Anthropic Messages wires serialize the actual PNG base64 (Alma #588)!
            var expectedBase64 = Convert.ToBase64String(png);
            var wireCall = ProviderTests.MessagesCall();
            var chatJson = Encoding.UTF8.GetString(ChatCompletionsWire.Serialize(wireCall, step2));
            var anthropicJson = Encoding.UTF8.GetString(AnthropicMessagesWire.Serialize(wireCall, step2));
            Assert.Contains(expectedBase64, chatJson);
            Assert.Contains("LOG_LINE_42", chatJson);
            Assert.Contains(expectedBase64, anthropicJson);
            Assert.Contains("LOG_LINE_42", anthropicJson);
        }

        // Case 2: Non-vision model rejects image steer with NO_IMAGES and leaves draft intact.
        var streamingNoImg = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNoImg = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var textOnlyModel = new ControlledModel(async (_, _, onText, token) =>
        {
            onText("处理中");
            streamingNoImg.TrySetResult();
            await releaseNoImg.Task.WaitAsync(token);
            return new Completion("完成", [], new(5, 5));
        }, id: "text-only", external: false, images: false);

        var (t2, _) = CreateProjectSession(textOnlyModel, mode: "ask");
        await using (t2)
        {
            t2.Send("纯文本任务");
            await streamingNoImg.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Attach(t2, "pic.png", "image/png", png);
            Assert.Equal("NO_IMAGES", Assert.Throws<DeskError>(() => Steer(t2, "发张图")).Code);
            Assert.Empty(t2.Notes("steerAccepted"));
            Assert.Single(t2.Snapshot().GetProperty("attachments").EnumerateArray());
            releaseNoImg.TrySetResult();
            await t2.Wait();
        }

        // D-114. Reject an oversized image before accepting it or ending the active task.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limited = new ControlledModel(async (_, _, _, token) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(token);
            return new Completion("原任务完成", [], new(10, 5));
        });
        var (limitedSession, _) = CreateProjectSession(limited);
        await using (limitedSession)
        {
            limitedSession.Send("先看看");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Attach(limitedSession, "large.png", "image/png", AttachmentTests.Png(2049, 64));
            Assert.Equal("IMAGE_DIMENSION_LIMIT", Assert.Throws<DeskError>(() => Steer(limitedSession, "补图")).Code);
            Assert.Empty(limitedSession.Notes("steerAccepted"));
            Assert.Single(limitedSession.Snapshot().GetProperty("attachments").EnumerateArray());
            finish.TrySetResult();
            Assert.Equal("completed", (await limitedSession.Wait()).GetProperty("phase").GetString());
        }

        // Case 3: R-51 external revoke stops task and settles queued steer as steerNotDelivered (REVOKED).
        var streamingRevoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extModel = new ControlledModel(async (_, _, onText, token) =>
        {
            onText("外发中");
            streamingRevoke.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new Completion("unreachable", [], new(1, 1));
        }, id: "ext-revoke", external: true, images: true);

        var (t3, _) = CreateProjectSession(extModel, mode: "ask", external: true);
        await using (t3)
        {
            t3.Send("外发任务");
            await streamingRevoke.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Steer(t3, "外发补话");
            t3.Call("revoke", new { session = t3.Id }, true);
            var end = await t3.Wait();
            Assert.Equal("stopped", end.GetProperty("phase").GetString());
            Assert.Single(extModel.Seen);
            var nd = Assert.Single(t3.Notes("steerNotDelivered"));
            Assert.Equal("REVOKED", nd.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task PlanConfirmationWait_RejectsSteering_WithoutApprovingOrMixingIntoRevise()
    {
        // Case 1: Project Plan mode (`propose_plan` -> pending == "projectPlan").
        var planModel = new ControlledModel((_, step, _, _) =>
        {
            if (step == 1)
            {
                return Task.FromResult(new Completion("拟定计划",
                    [new ToolCall("pp-1", ProjectPlan.Tool, JsonSerializer.Serialize(new
                    {
                        goal = "更新 src/app.txt",
                        criteria = new[] { "文件包含 updated" },
                        outOfScope = new[] { "不碰其他文件" },
                        plannedFiles = new[] { "src/app.txt" },
                        verifyCommands = new[] { "echo ok" }
                    }, TestWire.Json))],
                    new(10, 5)));
            }
            return Task.FromResult(new Completion("完成", [], new(5, 5)));
        });

        var (t1, _) = CreateProjectSession(planModel, mode: "plan");
        await using (t1)
        {
            t1.Send("先做个计划");
            var planPreview = await t1.Wait(ProjectPlan.DecisionKind);
            var snap = t1.Snapshot();
            Assert.Equal(ProjectPlan.DecisionKind, snap.GetProperty("pending").GetString());
            Assert.False(snap.GetProperty("canSteer").GetBoolean());

            // Steering during plan confirmation must be rejected with STEER_WAITING_PLAN!
            var err = Assert.Throws<DeskError>(() => Steer(t1, "顺便把计划里第二步改成先跑测试"));
            Assert.Equal("STEER_WAITING_PLAN", err.Code);
            Assert.Equal(ProjectPlan.DecisionKind, t1.Snapshot().GetProperty("pending").GetString());
            Assert.Empty(t1.Notes("steerAccepted"));
            Assert.Empty(t1.Notes("projectPlanAccepted"));
            Assert.Empty(t1.Notes("reviseProjectPlan"));
            Assert.Equal("顺便把计划里第二步改成先跑测试", t1.Snapshot().GetProperty("draft").GetString());

            // Existing plan decline flow continues unaffected.
            t1.Decide(planPreview, approve: false);
            Assert.Equal("declined", (await t1.Wait()).GetProperty("phase").GetString());
        }

        // Case 2: Document Stage.Plan confirmation (`pending == "plan"`).
        await using var t2 = new TestSession();
        t2.Editor("install");
        t2.Editor("enable");
        t2.Grant(write: true);
        t2.Send(TestSession.Prompt, write: true);
        var docPlanPreview = await t2.Wait("plan");
        Assert.False(t2.Snapshot().GetProperty("canSteer").GetBoolean());
        Assert.Equal("STEER_WAITING_PLAN", Assert.Throws<DeskError>(() => Steer(t2, "别改错了")).Code);
        Assert.Equal("plan", t2.Snapshot().GetProperty("pending").GetString());
        t2.Decide(docPlanPreview, approve: false);
        Assert.Equal("declined", (await t2.Wait()).GetProperty("phase").GetString());
    }

    [Fact]
    public async Task UnsupportedExecutors_BusyOtherOperations_AndDualWindowDraftIsolation_R16()
    {
        // Case 1: 六辔 Agent rejects steering with UNSUPPORTED.
        var lpStreaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lpModel = new ControlledModel(async (_, _, onText, token) =>
        {
            onText("六辔处理中");
            lpStreaming.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new Completion("unreachable", [], new(1, 1));
        }, id: "lp-model");

        var (tLp, _) = CreateProjectSession(lpModel, mode: "ask", agent: "liupei");
        await using (tLp)
        {
            tLp.Send("用六辔查一下");
            await lpStreaming.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(tLp.Snapshot().GetProperty("canSteer").GetBoolean());
            Assert.Equal("UNSUPPORTED", Assert.Throws<DeskError>(() => Steer(tLp, "六辔插话")).Code);
            tLp.Call("stop", new { session = tLp.Id, task = tLp.Current });
            await tLp.Wait();
        }

        // Case 2: Local Agent (M7) rejects steering with UNSUPPORTED.
        var localDir = Directory.CreateTempSubdirectory("longe-steer-local-").FullName;
        try
        {
            var kind = LocalAgents.Named("codex")!;
            var scriptPath = Path.Combine(localDir, "codex");
            var readyFlag = Path.Combine(localDir, "ready");
            File.WriteAllText(scriptPath, $"#!/bin/sh\n: >'{readyFlag}'\nsleep 30\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(scriptPath, (UnixFileMode)0b111_000_000);
            var localAgent = new LocalAgent(kind, () => [kind.Package], _ => scriptPath);
            await using var tLocal = new TestSession([new PracticeModel(), localAgent]);
            tLocal.Call("nod", new { agent = "codex" }, true);
            tLocal.Id = Wire.Id();
            tLocal.Call("create", new { session = tLocal.Id, agent = "codex" });
            tLocal.Send("用本机 Codex 看看");
            await WaitUntilAsync(() => File.Exists(readyFlag));
            Assert.False(tLocal.Snapshot().GetProperty("canSteer").GetBoolean());
            Assert.Equal("UNSUPPORTED", Assert.Throws<DeskError>(() => Steer(tLocal, "本机外部 Agent 插话")).Code);
            tLocal.Call("stop", new { session = tLocal.Id, task = tLocal.Current });
            await tLocal.Wait();
        }
        finally
        {
            Directory.Delete(localDir, true);
        }

        // Case 3: Busy `submit`, `route`, `compress`, `fork` retain existing behavior AND R-16 dual-window draft isolation!
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ControlledModel(async (_, _, onText, token) =>
        {
            onText("运行中");
            streaming.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new Completion("unreachable", [], new(1, 1));
        }, id: "busy-model");

        var (t, _) = CreateProjectSession(model, mode: "ask");
        await using (t)
        {
            t.Send("主任务");
            await streaming.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Busy submit, route, compress still fail with BUSY; fork on unended seq fails with STALE.
            var busySubmit = t.Request("新任务");
            Assert.Equal("BUSY", Assert.Throws<DeskError>(() => t.Call("submit", busySubmit)).Code);
            Assert.Equal("BUSY", Assert.Throws<DeskError>(() => t.Call("route", new { session = t.Id, expected = t.Seq, model = "busy-model", references = Array.Empty<long>(), external = false }, true)).Code);
            Assert.Equal("BUSY", Assert.Throws<DeskError>(() => t.Call("compress", new { session = t.Id, expected = t.Seq })).Code);
            Assert.Equal("STALE", Assert.Throws<DeskError>(() => t.Call("fork", new { session = t.Id, expected = t.Seq, child = Wire.Id(), through = t.Seq })).Code);

            // R-16 dual-window isolation:
            // Window A sends steer -> server clears draft.
            Steer(t, "窗口A的插话");
            Assert.Equal("", t.Snapshot().GetProperty("draft").GetString());

            // Window B types and saves its own draft while the task is still running.
            t.Save("窗口B未发送的草稿");
            Assert.Equal("窗口B未发送的草稿", t.Snapshot().GetProperty("draft").GetString());

            // Task is stopped -> Window A's steer records steerNotDelivered with its text,
            // while Window B's saved server draft is NEVER clobbered!
            t.Call("stop", new { session = t.Id, task = t.Current });
            var end = await t.Wait();
            Assert.Equal("stopped", end.GetProperty("phase").GetString());
            var nd = Assert.Single(t.Notes("steerNotDelivered"));
            Assert.Equal("窗口A的插话", nd.GetProperty("text").GetString());
            Assert.Equal("窗口B未发送的草稿", end.GetProperty("draft").GetString());
        }
    }
}
