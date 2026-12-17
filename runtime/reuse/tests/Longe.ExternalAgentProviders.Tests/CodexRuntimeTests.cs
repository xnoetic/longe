using Longe.ExternalAgents;
using LongePlugins.AgentCodex;
using System.Text.Json.Nodes;

namespace LongeExternalAgentProvidersTests;

/// <summary>真实子进程假 codex app-server 的协议行为测试（#586 前半）。</summary>
public sealed class CodexRuntimeTests
{
    private static CodexRuntime RuntimeFor(string scenario)
        => new(
            "codex",
            FakeHarness.Runtime,
            new FakeHarness.RecordingApprovalBridge(),
            new AgentCodexOptions
            {
                AppServerArgv = [.. FakeHarness.Argv("fake-codex", scenario)],
            },
            new Dictionary<string, string>());

    private static async Task<List<ExternalAgentUpdate>> CollectAsync(
        IAsyncEnumerable<ExternalAgentUpdate> stream,
        CancellationToken cancellation = default)
    {
        var updates = new List<ExternalAgentUpdate>();
        await foreach (var update in stream.WithCancellation(cancellation))
        {
            updates.Add(update);
        }

        return updates;
    }

    [Fact]
    public async Task Multi_Turn_Conversation()
    {
        var runtime = RuntimeFor("default");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var first = await CollectAsync(runtime.PromptAsync(session, "one"));
        Assert.Contains(first, update => update.Text == "codex-a:one");
        var second = await CollectAsync(runtime.PromptAsync(session, "two"));
        Assert.Contains(second, update => update.Text == "codex-a:two");
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Native_item_lifecycle_distinguishes_messages_from_tool_calls_and_results()
    {
        var runtime = RuntimeFor("item-kinds");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var updates = await CollectAsync(runtime.PromptAsync(session, "item lifecycle"));
            foreach (var itemType in new[] { "userMessage", "reasoning", "futureItem" })
            {
                var lifecycle = updates.Where(update => update.Payload?["item"]?["type"]?.GetValue<string>() == itemType).ToArray();
                Assert.Equal(2, lifecycle.Length);
                Assert.All(lifecycle, update => Assert.Equal(ExternalAgentUpdateKind.Status, update.Kind));
            }
            Assert.Single(updates, update =>
                update.Payload?["item"]?["type"]?.GetValue<string>() == "agentMessage"
                && update.Kind == ExternalAgentUpdateKind.Status);
            Assert.Contains(updates, update =>
                update.Kind == ExternalAgentUpdateKind.TextDelta && update.Text == "item answer");

            foreach (var itemType in new[] { "commandExecution", "mcpToolCall", "fileChange" })
            {
                var lifecycle = updates.Where(update => update.Payload?["item"]?["type"]?.GetValue<string>() == itemType).ToArray();
                Assert.Equal([ExternalAgentUpdateKind.ToolCall, ExternalAgentUpdateKind.ToolResult], lifecycle.Select(update => update.Kind));
            }
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task Completed_agent_messages_select_latest_highest_priority_and_suppress_deltas()
    {
        var runtime = RuntimeFor("answers");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var updates = await CollectAsync(runtime.PromptAsync(session, "answer"));
            var text = Assert.Single(updates, update => update.Kind == ExternalAgentUpdateKind.TextDelta);
            Assert.Equal("selected final", text.Text);
            Assert.DoesNotContain(updates, update => update.Text is "commentary" or "codex-a:answer" or "codex-b");
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Theory]
    [InlineData("partial-only", "partial fallback")]
    [InlineData("unphased-only", "unphased fallback")]
    public async Task Completed_agent_message_falls_back_to_lower_priority_answer(
        string scenario,
        string expected)
    {
        var runtime = RuntimeFor(scenario);
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var updates = await CollectAsync(runtime.PromptAsync(session, "answer"));
            Assert.Equal(
                expected,
                Assert.Single(
                    updates,
                    update => update.Kind == ExternalAgentUpdateKind.TextDelta).Text);
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Theory]
    [InlineData("unknown-phase", "unsupported agent message phase")]
    [InlineData("blank-answer", "without an answer")]
    public async Task Completed_agent_message_phase_or_blank_answer_is_rejected(
        string scenario,
        string expected)
    {
        var runtime = RuntimeFor(scenario);
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var failure = await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
                await CollectAsync(runtime.PromptAsync(session, "answer")));
            Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task Completed_answer_before_turn_start_response_is_bound_to_active_turn()
    {
        var runtime = RuntimeFor("early-completion");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var updates = await CollectAsync(runtime.PromptAsync(session, "early"));
            Assert.Contains(updates, update =>
                update.Kind == ExternalAgentUpdateKind.TextDelta && update.Text == "codex-a:early");
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task Stale_completed_message_is_ignored_across_turns()
    {
        var runtime = RuntimeFor("stale-answer");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            _ = await CollectAsync(runtime.PromptAsync(session, "first"));
            var updates = await CollectAsync(runtime.PromptAsync(session, "second"));
            var text = Assert.Single(updates, update => update.Kind == ExternalAgentUpdateKind.TextDelta);
            Assert.Equal("current answer 1", text.Text);
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task Resume_Uses_Thread_Id()
    {
        var runtime = RuntimeFor("default");
        var session = await runtime.ResumeSessionAsync("thread-42", FakeHarness.Spec());
        Assert.Equal("thread-42", session.ProviderSessionId);
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Permission_Request_Forwarded()
    {
        var bridge = new FakeHarness.RecordingApprovalBridge();
        var runtime = new CodexRuntime(
            "codex", FakeHarness.Runtime, bridge,
            new AgentCodexOptions
            {
                AppServerArgv = [.. FakeHarness.Argv("fake-codex", "permission")],
            },
            new Dictionary<string, string>());
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var updates = await CollectAsync(runtime.PromptAsync(session, "x"));
        var deadline = Environment.TickCount64 + 10000;
        while (bridge.Requests.Count == 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Single(bridge.Requests);
        Assert.Equal("rm -rf /tmp/fake", bridge.Requests[0].Kind);
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Crash_Mid_Turn_Fails_Dead()
    {
        var runtime = RuntimeFor("crash-mid-turn");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var error = await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
            await CollectAsync(runtime.PromptAsync(session, "boom")));
        Assert.Equal(ExternalAgentErrorCodes.Dead, error.Code);
    }


    /// <summary>
    /// per-peer exact session 归属：A/B 两 session（两进程）并发存活，
    /// A 的 turn/completed/delta 不进入 B，A 进程退出只 fail A。
    /// </summary>
    [Fact]
    public async Task Per_Peer_Session_Isolation()
    {
        var runtime = RuntimeFor("default");
        var sessionA = await runtime.StartSessionAsync(FakeHarness.Spec());
        var sessionB = await runtime.StartSessionAsync(FakeHarness.Spec());
        Assert.NotEqual(sessionA.Id, sessionB.Id);

        var promptA = CollectAsync(runtime.PromptAsync(sessionA, "alpha"));
        var promptB = CollectAsync(runtime.PromptAsync(sessionB, "beta"));
        var updatesA = await promptA;
        var updatesB = await promptB;
        Assert.Contains(updatesA, u => u.Text == "codex-a:alpha");
        Assert.Contains(updatesB, u => u.Text == "codex-a:beta");
        await runtime.CloseSessionAsync(sessionA);
        Assert.False(sessionA.IsAlive);
        Assert.True(sessionB.IsAlive);
        var updatesB2 = await CollectAsync(runtime.PromptAsync(sessionB, "beta2"));
        Assert.Contains(updatesB2, u => u.Text == "codex-a:beta2");
        await runtime.CloseSessionAsync(sessionB);
    }

    /// <summary>
    /// buffer→live writer 原子交接：reader 在 prompt 消费前 buffer，
    /// prompt 开始时 DrainBuffer 原子取走；并发 Deliver 不丢不重。
    /// </summary>
    [Fact]
    public async Task Buffer_Drain_Is_Atomic()
    {
        var runtime = RuntimeFor("default");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var handle = (CodexRuntime.CodexSessionHandle)session;
        handle.Deliver(new ExternalAgentUpdate { Kind = ExternalAgentUpdateKind.TextDelta, Text = "early-1" });
        handle.Deliver(new ExternalAgentUpdate { Kind = ExternalAgentUpdateKind.TextDelta, Text = "early-2" });
        var updates = await CollectAsync(runtime.PromptAsync(session, "x"));
        Assert.Contains(updates, u => u.Text == "early-1");
        Assert.Contains(updates, u => u.Text == "early-2");
        Assert.Contains(updates, u => u.Text == "codex-a:x");
        await runtime.CloseSessionAsync(session);
    }




    /// <summary>turn/start response parked 期间 caller cancel：ActiveTurnId 未绑定
    /// 不等于 server 未开始——CancelAsync 走 fail-closed（DisposeAsync kill peer），
    /// session IsAlive 转 false 不可复用，不返回成功 Cancelled。</summary>
    [Fact]
    public async Task Cancel_During_TurnStart_Parks_Peer()
    {
        var runtime = RuntimeFor("hang");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var turn = Task.Run(async () =>
        {
            await foreach (var update in runtime.PromptAsync(session, "one"))
            {
            }
        });
        await Task.Delay(300);
        await runtime.CancelAsync(session);
        Assert.False(session.IsAlive);
        await Assert.ThrowsAnyAsync<Exception>(async () => await turn);
    }

    /// <summary>ACK 与 stale/missing-id 通知不能代替 exact turn 的真实终态。</summary>
    [Theory]
    [InlineData("interrupt-hold")]
    [InlineData("interrupt-wrong-terminal")]
    public async Task Cancel_Waits_For_Interrupt_Completed(string scenario)
    {
        var runtime = RuntimeFor(scenario);
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var handle = Assert.IsType<CodexRuntime.CodexSessionHandle>(session);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = Task.Run(async () =>
        {
            await foreach (var update in runtime.PromptAsync(session, "one", lifetime.Token))
            {
                entered.TrySetResult();
            }
        });
        Task? cancellation = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            lifetime.Cancel();
            cancellation = runtime.CancelAsync(session).AsTask();
            await handle.Peer.RequestAsync("test/interrupt-status", new JsonObject
            {
                ["threadId"] = handle.ProviderSessionId,
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var observed = await Task.WhenAny(cancellation, Task.Delay(200));
            Assert.NotSame(cancellation, observed);
            Assert.True(session.IsAlive);
            await handle.Peer.RequestAsync("test/release-terminal", new JsonObject
            {
                ["threadId"] = handle.ProviderSessionId,
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await turn.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(session.IsAlive);
            var next = await CollectAsync(runtime.PromptAsync(session, "two"))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(next, update => update.Text == "codex-a:two");
        }
        finally
        {
            lifetime.Cancel();
            await runtime.CloseSessionAsync(session).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await ObserveCleanupAsync(turn);
            if (cancellation is not null) await ObserveCleanupAsync(cancellation);
        }
    }

    /// <summary>ACK 或 terminal 永久缺失时必须有界关闭 exact peer，不能遗弃活进程。</summary>
    [Theory]
    [InlineData("interrupt-no-terminal")]
    [InlineData("interrupt-no-ack")]
    public async Task Cancel_Missing_Protocol_Phase_Closes_Only_The_Owning_Peer(string scenario)
    {
        var runtime = RuntimeFor(scenario);
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var other = await runtime.StartSessionAsync(FakeHarness.Spec());
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = Task.Run(async () =>
        {
            await foreach (var update in runtime.PromptAsync(session, "one", lifetime.Token))
            {
                entered.TrySetResult();
            }
        });
        Task? cancellation = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation = runtime.CancelAsync(session).AsTask();
            await cancellation.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(session.IsAlive);
            Assert.True(other.IsAlive);
            await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
                await turn.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            lifetime.Cancel();
            await runtime.CloseSessionAsync(session).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await runtime.CloseSessionAsync(other).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await ObserveCleanupAsync(turn);
            if (cancellation is not null) await ObserveCleanupAsync(cancellation);
        }
    }

    private static async Task ObserveCleanupAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException) { }
        catch (ExternalAgentsException) { }
    }
}
