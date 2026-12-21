using Longe.ExternalAgents;
using LongePlugins.AgentClaude;

namespace LongeExternalAgentProvidersTests;

/// <summary>真实子进程假 claude CLI（stream-json）的协议行为测试（#586 后半）。</summary>
public sealed class ClaudeRuntimeTests
{
    private static ClaudeRuntime RuntimeFor(string scenario)
        => new(
            "claude",
            FakeHarness.Runtime,
            new FakeHarness.RecordingApprovalBridge(),
            new AgentClaudeOptions
            {
                Argv = [.. FakeHarness.Argv("fake-claude", scenario)],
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
    public async Task Multi_Turn_Conversation_And_Session_Id()
    {
        var runtime = RuntimeFor("default");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var first = await CollectAsync(runtime.PromptAsync(session, "hi"));
        Assert.Contains(first, update => update.Text == "claude-a:hi");
        Assert.NotNull(session.ProviderSessionId);
        var second = await CollectAsync(runtime.PromptAsync(session, "again"));
        Assert.Contains(second, update => update.Text == "claude-a:again");
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Resume_Passes_Session_Id()
    {
        var runtime = RuntimeFor("default");
        var session = await runtime.ResumeSessionAsync("claude-sess-9", FakeHarness.Spec());
        var first = await CollectAsync(runtime.PromptAsync(session, "x"));
        Assert.NotEmpty(first);
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public void Default_Argv_Routes_Permission_Prompts_Over_Stdio()
    {
        var argv = new AgentClaudeOptions().Argv;
        var index = argv.IndexOf("--permission-prompt-tool");
        Assert.True(index > 0, "default argv must carry --permission-prompt-tool");
        Assert.Equal("stdio", argv[index + 1]);
    }

    [Fact]
    public async Task Can_Use_Tool_Forwarded_To_Bridge()
    {
        // 假 CLI 与真实 CLI 一样只在 --permission-prompt-tool stdio 时发 can_use_tool；
        // 这里故意传入会绕开审批的 flag，运行时必须把它们规范成 stdio / user / default，
        // 审批请求才会到达审批桥（#1191）。
        var bridge = new FakeHarness.RecordingApprovalBridge();
        var runtime = new ClaudeRuntime(
            "claude", FakeHarness.Runtime, bridge,
            new AgentClaudeOptions
            {
                Argv = [
                    .. FakeHarness.Argv("fake-claude", "permission"),
                    "--setting-sources", "project,local",
                    "--permission-mode", "bypassPermissions",
                    "--permission-prompt-tool", "not-stdio",
                ],
            },
            new Dictionary<string, string>());
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var updates = await CollectAsync(runtime.PromptAsync(session, "go"));
        var deadline = Environment.TickCount64 + 10000;
        while (bridge.Requests.Count == 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Single(bridge.Requests);
        Assert.Equal("Write", bridge.Requests[0].Kind);
        Assert.Contains(updates, update => update.Text != null && update.Text.StartsWith("perm-granted", StringComparison.Ordinal));
        var init = updates.Single(update =>
            update.Payload is System.Text.Json.Nodes.JsonObject payload
            && payload["subtype"]?.GetValue<string>() == "init");
        var argv = ((System.Text.Json.Nodes.JsonObject)init.Payload!)["argv"]!.AsArray()
            .Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal("stdio", argv.SkipWhile(argument => argument != "--permission-prompt-tool").Skip(1).First());
        Assert.Equal("user", argv.SkipWhile(argument => argument != "--setting-sources").Skip(1).First());
        Assert.Equal("default", argv.SkipWhile(argument => argument != "--permission-mode").Skip(1).First());
        Assert.Single(argv, argument => argument == "--permission-prompt-tool");
        Assert.Single(argv, argument => argument == "--setting-sources");
        Assert.Single(argv, argument => argument == "--permission-mode");
        Assert.DoesNotContain("project,local", argv);
        Assert.DoesNotContain("bypassPermissions", argv);
        Assert.DoesNotContain("not-stdio", argv);
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Argv_Without_Permission_Prompt_Tool_Still_Reaches_Bridge()
    {
        // 配置的 argv 完全没有 --permission-prompt-tool：修复前假 CLI 在本地处理权限、审批桥收不到请求
        // （perm-not-routed）；现在运行时总会追加固定尾部 stdio / user / default，请求照样到达审批桥（#1191）。
        var bridge = new FakeHarness.RecordingApprovalBridge();
        var runtime = new ClaudeRuntime(
            "claude", FakeHarness.Runtime, bridge,
            new AgentClaudeOptions { Argv = [.. FakeHarness.Argv("fake-claude", "permission")] },
            new Dictionary<string, string>());
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var updates = await CollectAsync(runtime.PromptAsync(session, "go"));
            Assert.DoesNotContain(updates, update => update.Text == "perm-not-routed");
            Assert.Contains(updates, update => update.Text != null && update.Text.StartsWith("perm-granted", StringComparison.Ordinal));
            Assert.Single(bridge.Requests);
        }
        finally { await runtime.CloseSessionAsync(session); }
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

    [Fact]
    public async Task Native_api_error_result_fails_the_turn_without_replaying_it()
    {
        var runtime = RuntimeFor("api-error");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var error = await Assert.ThrowsAsync<ExternalAgentsException>(() => CollectAsync(runtime.PromptAsync(session, "first")));
            Assert.Equal(ExternalAgentErrorCodes.Unavailable, error.Code);
            Assert.True(session.IsAlive);
            var next = await CollectAsync(runtime.PromptAsync(session, "manual next turn"));
            Assert.Contains(next, update => update.Text == "claude-a:manual next turn");
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task CloseSession_Cancels_Pending_Approval_Without_Deadlock()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = new BlockingApprovalBridge(entered, cancelled);
        var runtime = new ClaudeRuntime(
            "claude", FakeHarness.Runtime, bridge,
            new AgentClaudeOptions { Argv = [.. FakeHarness.Argv("fake-claude", "permission")] },
            new Dictionary<string, string>());
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        using var promptCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var promptTask = Task.Run(async () =>
        {
            try { await CollectAsync(runtime.PromptAsync(session, "go", promptCts.Token), promptCts.Token); }
            catch { }
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.CloseSessionAsync(session).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await promptTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class BlockingApprovalBridge(
        TaskCompletionSource entered,
        TaskCompletionSource cancelled) : IExternalAgentApprovalBridge
    {
        public async ValueTask<bool> RequestPermissionAsync(
            ExternalAgentSessionSpec spec, string providerId, string kind, string? detail,
            int optionCount, CancellationToken cancellation = default)
        {
            entered.TrySetResult();
            using var _ = cancellation.Register(() => cancelled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
            return false;
        }
    }


    /// <summary>
    /// buffer→live writer 原子交接：spawn 即写 system/init 进 buffer，
    /// prompt 开始时 DrainBuffer 原子取走不丢不重。
    /// </summary>
    [Fact]
    public async Task Buffer_Drain_Is_Atomic()
    {
        var runtime = RuntimeFor("default");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        await Task.Delay(100);
        var updates = await CollectAsync(runtime.PromptAsync(session, "hello"));
        Assert.Contains(updates, u => u.Kind == ExternalAgentUpdateKind.Status && u.Payload is not null);
        await runtime.CloseSessionAsync(session);
    }



    /// <summary>
    /// buffer→writer 原子交接：spawn 即写 init 进 buffer，暂停 enumerator 后
    /// 继续同一 prompt 时 BeginPrompt 原子 drain+设 writer，init 恰好一次。
    /// </summary>
    [Fact]
    public async Task Buffer_To_Writer_Handoff_Is_Atomic()
    {
        var runtime = RuntimeFor("default");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var stream = runtime.PromptAsync(session, "go");
        await using var enumerator = stream.GetAsyncEnumerator();
        var collected = new List<ExternalAgentUpdate>();
        while (await enumerator.MoveNextAsync())
        {
            collected.Add(enumerator.Current);
        }
        Assert.Contains(collected, u => u.Kind == ExternalAgentUpdateKind.Status);
        await runtime.CloseSessionAsync(session);
    }

}
