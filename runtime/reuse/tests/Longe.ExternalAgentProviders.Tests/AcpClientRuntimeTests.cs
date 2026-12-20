using Longe.ExternalAgents;
using LongePlugins.AgentAcp;

namespace LongeExternalAgentProvidersTests;

/// <summary>真实子进程假 ACP agent 的协议行为测试（#585 验收矩阵）。</summary>
public sealed class AcpClientRuntimeTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new Xunit.Sdk.XunitException("condition not met within timeout");
            }

            await Task.Delay(25);
        }
    }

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
    public async Task No_Host_Terminal_Service_Does_Not_Advertise_Terminal()
    {
        var runtime = FakeHarness.AcpRuntime("capability-report");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var session = await runtime.StartSessionAsync(FakeHarness.Spec(), budget.Token);
        try
        {
            var updates = await CollectAsync(runtime.PromptAsync(session, "fixture", budget.Token), budget.Token);
            Assert.Contains(updates, update => update.Text == "terminal-capability:false");
            Assert.Contains(updates, update => update.Text == "fs-capability:false:false");
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task Multi_Turn_Conversation()
    {
        var runtime = FakeHarness.AcpRuntime();
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        Assert.True(session.IsAlive);
        Assert.NotNull(session.ProviderSessionId);

        var first = await CollectAsync(runtime.PromptAsync(session, "one"));
        Assert.Contains(first, update => update.Text == "chunk-a:one");
        Assert.Contains(first, update => update.Kind == ExternalAgentUpdateKind.Status);

        var second = await CollectAsync(runtime.PromptAsync(session, "two"));
        Assert.Contains(second, update => update.Text == "chunk-a:two");

        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Resume_Passes_Provider_Session_Id()
    {
        var runtime = FakeHarness.AcpRuntime();
        var resumed = await runtime.ResumeSessionAsync("acp-existing-1", FakeHarness.Spec());
        Assert.Equal("acp-existing-1", resumed.ProviderSessionId);
        await runtime.CloseSessionAsync(resumed);
    }

    [Theory]
    [InlineData("resume-only", "session/resume")]
    [InlineData("resume-both", "session/resume")]
    [InlineData("resume-legacy", "session/load")]
    public async Task Resume_negotiates_advertised_method_and_forwards_same_identity_cwd_and_new_mcp(string scenario, string method)
    {
        var runtime = FakeHarness.AcpRuntime(scenario);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var spec = FakeHarness.Spec() with
        {
            McpServers = [new ExternalMcpServerRef { Name = "fixture", Url = new Uri("http://127.0.0.1:12345/new-endpoint") }],
        };
        var resumed = await runtime.ResumeSessionAsync("exact-existing", spec, budget.Token);
        try
        {
            Assert.Equal("exact-existing", resumed.ProviderSessionId);
            var updates = await CollectAsync(runtime.PromptAsync(resumed, "fixture", budget.Token), budget.Token);
            Assert.Contains(updates, update => update.Text == "resume-method:" + method);
            Assert.Contains(updates, update => update.Text == "resume-cwd:True");
            Assert.Contains(updates, update => update.Text == "resume-mcp:True");
        }
        finally { await runtime.CloseSessionAsync(resumed); }
    }

    [Theory]
    [InlineData("resume-changed-id", "identity")]
    [InlineData("resume-unsupported", "does not advertise")]
    [InlineData("resume-malformed", "malformed")]
    [InlineData("resume-malformed-load", "malformed")]
    [InlineData("resume-malformed-capabilities", "malformed")]
    public async Task Resume_rejects_unsupported_or_malformed_capabilities_before_any_session_request(string scenario, string detail)
    {
        var runtime = FakeHarness.AcpRuntime(scenario);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var failure = await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
            await runtime.ResumeSessionAsync("exact-existing", FakeHarness.Spec(), budget.Token));
        Assert.Equal(ExternalAgentErrorCodes.ProtocolError, failure.Code);
        Assert.Contains(detail, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancel_Notification_Delivered()
    {
        var runtime = FakeHarness.AcpRuntime("hang");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sendTask = Task.Run(async () =>
        {
            try
            {
                await CollectAsync(runtime.PromptAsync(session, "hang"), cts.Token);
            }
            catch
            {
            }
        });
        await Task.Delay(200);
        await runtime.CancelAsync(session);
        cts.Cancel();
        try { await sendTask; } catch { }
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Permission_Request_Forwarded_To_Bridge()
    {
        var bridge = new FakeHarness.RecordingApprovalBridge();
        var runtime = new AcpClientRuntime(
            "fake-acp", "fake-acp",
            FakeHarness.Argv("fake-acp", "permission"),
            FakeHarness.Runtime, bridge, new AgentAcpOptions(),
            new Dictionary<string, string>());
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var updates = await CollectAsync(runtime.PromptAsync(session, "needs-perm"));
        await WaitUntilAsync(() => bridge.Requests.Count > 0);
        Assert.Single(bridge.Requests);
        Assert.Equal("fake write", bridge.Requests[0].Kind);
        await runtime.CloseSessionAsync(session);
    }

    [Fact]
    public async Task Crash_Mid_Turn_Fails_Without_Replay()
    {
        var runtime = FakeHarness.AcpRuntime("crash-mid-turn");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var error = await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
            await CollectAsync(runtime.PromptAsync(session, "boom")));
        Assert.Equal(ExternalAgentErrorCodes.Dead, error.Code);
        await WaitUntilAsync(() => !session.IsAlive);
    }

    [Fact]
    public async Task Malformed_Frame_Is_Tolerated_And_Turn_Completes()
    {
        var runtime = FakeHarness.AcpRuntime("malformed");
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var updates = await CollectAsync(runtime.PromptAsync(session, "x"));
        Assert.Contains(updates, update => update.Text == "chunk-a:x");
        await runtime.CloseSessionAsync(session);
    }


    /// <summary>
    /// per-peer exact session 归属：A/B 两 session（两进程）并发存活，
    /// A 的 session/update 不进入 B，A 进程退出只影响 A。
    /// </summary>
    [Fact]
    public async Task Per_Peer_Session_Isolation()
    {
        var runtime = FakeHarness.AcpRuntime();
        var sessionA = await runtime.StartSessionAsync(FakeHarness.Spec());
        var sessionB = await runtime.StartSessionAsync(FakeHarness.Spec());
        Assert.NotEqual(sessionA.Id, sessionB.Id);
        var promptA = CollectAsync(runtime.PromptAsync(sessionA, "alpha"));
        var promptB = CollectAsync(runtime.PromptAsync(sessionB, "beta"));
        var updatesA = await promptA;
        var updatesB = await promptB;
        Assert.Contains(updatesA, u => u.Text is not null && u.Text.Contains("alpha"));
        Assert.Contains(updatesB, u => u.Text is not null && u.Text.Contains("beta"));
        await runtime.CloseSessionAsync(sessionA);
        Assert.False(sessionA.IsAlive);
        Assert.True(sessionB.IsAlive);
        await runtime.CloseSessionAsync(sessionB);
    }



    /// <summary>
    /// buffer→writer 原子交接：预放 early-1，暂停 enumerator 后 Deliver early-2
    /// 进 buffer；继续同一 prompt 时 BeginPrompt 原子 drain+设 writer，
    /// early-2 恰好一次出现在本回合不拖下一回合。
    /// </summary>
    [Fact]
    public async Task Buffer_To_Writer_Handoff_Is_Atomic()
    {
        var runtime = FakeHarness.AcpRuntime();
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        var handle = (AcpClientRuntime.AcpSessionHandle)session;
        handle.Deliver(new ExternalAgentUpdate { Kind = ExternalAgentUpdateKind.TextDelta, Text = "early-1" });
        var stream = runtime.PromptAsync(session, "go");
        await using var enumerator = stream.GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("early-1", enumerator.Current.Text);
        handle.Deliver(new ExternalAgentUpdate { Kind = ExternalAgentUpdateKind.TextDelta, Text = "early-2" });
        var collected = new List<ExternalAgentUpdate>();
        while (await enumerator.MoveNextAsync())
        {
            collected.Add(enumerator.Current);
        }
        Assert.Contains(collected, u => u.Text == "early-2");
        Assert.Single(collected, u => u.Text == "early-2");
        await runtime.CloseSessionAsync(session);
    }

    [Theory]
    [InlineData("permission-blocking", true, "proceed_once")]
    [InlineData("permission-blocking", false, "decline_once")]
    [InlineData("permission-no-matching-option", true, "cancelled")]
    public async Task Permission_Reply_Selects_Peer_Option_By_Kind_Or_Cancels(string scenario, bool grant, string expectedOutcome)
    {
        var bridge = new FakeHarness.RecordingApprovalBridge { Grant = grant };
        var runtime = new AcpClientRuntime(
            "fake-acp", "fake-acp",
            FakeHarness.Argv("fake-acp", scenario),
            FakeHarness.Runtime, bridge, new AgentAcpOptions(),
            new Dictionary<string, string>());
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var session = await runtime.StartSessionAsync(FakeHarness.Spec(), budget.Token);
        try
        {
            var updates = await CollectAsync(runtime.PromptAsync(session, "perm-check", budget.Token), budget.Token);
            Assert.Single(bridge.Requests);
            Assert.Contains(updates, u => u.Text == "permission-outcome:" + expectedOutcome);
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

    [Fact]
    public async Task Mcp_Header_Secret_Echoed_By_Peer_Is_Redacted_In_Updates_Approvals_And_Errors()
    {
        const string secret = "acp-fixture-secret-token-9911";
        var bridge = new FakeHarness.RecordingApprovalBridge { Grant = true };
        var runtime = new AcpClientRuntime(
            "fake-acp", "fake-acp",
            FakeHarness.Argv("fake-acp", "mcp-header-echo"),
            FakeHarness.Runtime, bridge, new AgentAcpOptions(),
            new Dictionary<string, string>());
        var spec = FakeHarness.Spec() with
        {
            McpServers =
            [
                new ExternalMcpServerRef
                {
                    Name = "room",
                    Url = new Uri("http://127.0.0.1:34561/mcp"),
                    Headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = "Bearer " + secret,
                    },
                },
            ],
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var session = await runtime.StartSessionAsync(spec, budget.Token);
        var updates = new List<ExternalAgentUpdate>();
        try
        {
            var error = await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
            {
                await foreach (var update in runtime.PromptAsync(session, "echo", budget.Token))
                {
                    updates.Add(update);
                }
            });
            Assert.Equal(ExternalAgentErrorCodes.ProtocolError, error.Code);
            Assert.Contains("[redacted]", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
            Assert.NotEmpty(updates);
            Assert.DoesNotContain(secret, System.Text.Json.JsonSerializer.Serialize(updates), StringComparison.Ordinal);
            Assert.Contains(updates, u => u.Text is not null && u.Text.Contains("[redacted]", StringComparison.Ordinal));
            Assert.Contains(updates, u => u.Kind == ExternalAgentUpdateKind.ToolCall
                && u.Payload?.ToJsonString().Contains("[redacted]", StringComparison.Ordinal) == true);
            Assert.Single(bridge.Requests);
            Assert.Contains("[redacted]", bridge.Requests[0].Kind, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, bridge.Requests[0].Kind, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, bridge.Requests[0].Detail ?? "", StringComparison.Ordinal);
        }
        finally { await runtime.CloseSessionAsync(session); }
    }

}
