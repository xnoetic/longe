using System.Text.Json;
using Longe.ExternalAgents;
using Longe.Subprocess;
using LongePlugins.AgentClaude;
using LongePlugins.AgentCodex;

namespace LongeExternalAgentProvidersTests;

public sealed class NativeMcpTests
{
    [Theory]
    [InlineData(false, "mcp-unloaded")]
    [InlineData(true, "mcp-unloaded")]
    [InlineData(false, "mcp-foreign")]
    [InlineData(true, "mcp-foreign")]
    public async Task Codex_rejects_missing_or_foreign_thread_inventory_before_any_turn(bool resume, string scenario)
    {
        var runtime = new CodexRuntime("codex", FakeHarness.Runtime, new FakeHarness.RecordingApprovalBridge(),
            new AgentCodexOptions { AppServerArgv = [.. FakeHarness.Argv("fake-codex", scenario)] }, new Dictionary<string, string>());
        var spec = FakeHarness.Spec() with
        {
            McpServers =
            [
                new ExternalMcpServerRef
                {
                    Name = "room",
                    Url = new Uri("http://127.0.0.1:34560/mcp"),
                    Headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = "Bearer fixture-missing-inventory-secret"
                    }
                }
            ]
        };
        IExternalAgentSessionHandle? started = null;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var error = await Assert.ThrowsAsync<ExternalAgentsException>(async () =>
                started = resume ? await runtime.ResumeSessionAsync("existing", spec, budget.Token) : await runtime.StartSessionAsync(spec, budget.Token));
            Assert.Contains("MCP", error.Message);
            if (scenario == "mcp-foreign") Assert.Contains("foreign-owner-server", error.Message);
            Assert.DoesNotContain("fixture-missing-inventory-secret", error.ToString());
        }
        finally
        {
            if (started is not null) await runtime.CloseSessionAsync(started);
        }
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task Actual_Child_Receives_Scoped_Mcp_On_New_And_Resume_Without_Argv_Secrets(string provider)
    {
        var root = Directory.CreateTempSubdirectory("longe-native-mcp-").FullName;
        try
        {
            var subprocess = new CaptureRuntime();
            var receiptPath = Path.Combine(root, "receipt.json");
            var environment = new Dictionary<string, string> { ["LONGE_FAKE_MCP_RECEIPT"] = receiptPath };
            IExternalAgentRuntime runtime = provider == "codex"
                ? new CodexRuntime("codex", subprocess, new FakeHarness.RecordingApprovalBridge(), new AgentCodexOptions { AppServerArgv = [.. FakeHarness.Argv("fake-codex", "mcp-required")] }, environment)
                : new ClaudeRuntime("claude", subprocess, new FakeHarness.RecordingApprovalBridge(), new AgentClaudeOptions { Argv = [.. FakeHarness.Argv("fake-claude", "mcp-required")] }, environment);
            for (var index = 0; index < 2; index++)
            {
                if (File.Exists(receiptPath)) File.Delete(receiptPath);
                var secret = "fixture-private-header-" + index;
                var url = "http://127.0.0.1:" + (34560 + index) + "/mcp";
                var spec = FakeHarness.Spec(root) with
                {
                    McpServers = [new ExternalMcpServerRef
                    { Name = "room", Url = new Uri(url), Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret } }]
                };
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var session = index == 0 ? await runtime.StartSessionAsync(spec, budget.Token) : await runtime.ResumeSessionAsync("native-existing", spec, budget.Token);
                try
                {
                    var updates = new List<ExternalAgentUpdate>();
                    await foreach (var update in runtime.PromptAsync(session, "fixture", budget.Token)) updates.Add(update);
                    using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(receiptPath));
                    var config = receipt.RootElement.GetProperty("config");
                    var server = config.GetProperty(provider == "codex" ? "mcp_servers" : "mcpServers").GetProperty("room");
                    Assert.Equal(url, server.GetProperty("url").GetString());
                    Assert.Equal("Bearer " + secret, server.GetProperty(provider == "codex" ? "http_headers" : "headers").GetProperty("Authorization").GetString());
                    Assert.DoesNotContain(secret, JsonSerializer.Serialize(subprocess.Last!.Argv));
                    Assert.DoesNotContain(secret, JsonSerializer.Serialize(updates));
                    if (provider == "claude")
                    {
                        var path = receipt.RootElement.GetProperty("configPath").GetString()!;
                        Assert.True(File.Exists(path));
                        if (!OperatingSystem.IsWindows()) Assert.Equal(384, receipt.RootElement.GetProperty("mode").GetInt32());
                        await runtime.CloseSessionAsync(session);
                        Assert.False(File.Exists(path));
                    }
                }
                finally { await runtime.CloseSessionAsync(session); }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("native-exit")]
    [InlineData("spawn-failure")]
    public async Task Claude_Config_Is_Removed_When_Cancelled_Exited_Or_Start_Fails(string end)
    {
        var root = Directory.CreateTempSubdirectory("longe-native-cleanup-").FullName;
        try
        {
            var subprocess = new CaptureRuntime();
            var receiptPath = Path.Combine(root, "receipt.json");
            var runtime = new ClaudeRuntime("claude", subprocess, new FakeHarness.RecordingApprovalBridge(),
                new AgentClaudeOptions
                {
                    Argv = end == "spawn-failure" ? [Path.Combine(root, "missing-cli")]
                    : [.. FakeHarness.Argv("fake-claude", end == "native-exit" ? "mcp-start-crash" : "mcp-required")]
                },
                new Dictionary<string, string> { ["LONGE_FAKE_MCP_RECEIPT"] = receiptPath });
            var spec = FakeHarness.Spec(root) with
            {
                McpServers = [new ExternalMcpServerRef { Name = "room", Url = new Uri("http://127.0.0.1:34560/mcp"),
                Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer fixture-cleanup-secret" } }]
            };
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            if (end == "spawn-failure") await Assert.ThrowsAsync<SubprocessSpawnException>(() => runtime.StartSessionAsync(spec, budget.Token).AsTask());
            else
            {
                var session = await runtime.StartSessionAsync(spec, budget.Token);
                try
                {
                    if (end == "native-exit") await Assert.ThrowsAsync<ExternalAgentsException>(async () => { await foreach (var _ in runtime.PromptAsync(session, "fixture", budget.Token)) { } });
                    else
                    {
                        await foreach (var _ in runtime.PromptAsync(session, "fixture", budget.Token)) { }
                        await runtime.CancelAsync(session, budget.Token);
                    }
                }
                finally { await runtime.CloseSessionAsync(session); }
            }
            var argv = subprocess.Last!.Argv;
            var configPath = argv.SkipWhile(argument => argument != "--mcp-config").Skip(1).First();
            Assert.False(File.Exists(configPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(configPath)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Claude_Cleanup_Failure_Remains_Attached_To_The_Primary_Native_Failure()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("longe-native-fault-").FullName;
        string? configPath = null;
        try
        {
            var receiptPath = Path.Combine(root, "receipt.json");
            var runtime = new ClaudeRuntime("claude", FakeHarness.Runtime, new FakeHarness.RecordingApprovalBridge(),
                new AgentClaudeOptions { Argv = [.. FakeHarness.Argv("fake-claude", "mcp-cleanup-fault")] },
                new Dictionary<string, string> { ["LONGE_FAKE_MCP_RECEIPT"] = receiptPath });
            var spec = FakeHarness.Spec(root) with
            {
                McpServers = [new ExternalMcpServerRef { Name = "room", Url = new Uri("http://127.0.0.1:34560/mcp"),
                Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer fixture-fault-secret" } }]
            };
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var session = await runtime.StartSessionAsync(spec, budget.Token);
            var primary = await Assert.ThrowsAsync<ExternalAgentsException>(async () => { await foreach (var _ in runtime.PromptAsync(session, "fixture", budget.Token)) { } });
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(receiptPath));
            configPath = receipt.RootElement.GetProperty("configPath").GetString()!;
            var final = await Assert.ThrowsAsync<ExternalAgentsException>(() => runtime.CloseSessionAsync(session).AsTask());
            Assert.Same(primary, final);
            Assert.IsAssignableFrom<Exception>(final.Data["NativeMcpCleanupFailure"]);
            Assert.DoesNotContain("fixture-fault-secret", final.ToString());
        }
        finally
        {
            if (configPath is not null)
            {
                var directory = Path.GetDirectoryName(configPath)!;
                File.Delete(Path.Combine(directory, "fixture-symlink"));
                Directory.Delete(directory, true);
            }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Codex_Native_Config_Error_Cannot_Leak_Scoped_Header()
    {
        var runtime = new CodexRuntime("codex", FakeHarness.Runtime, new FakeHarness.RecordingApprovalBridge(),
            new AgentCodexOptions { AppServerArgv = [.. FakeHarness.Argv("fake-codex", "mcp-error")] },
            new Dictionary<string, string> { ["LONGE_FAKE_MCP_RECEIPT"] = Path.Combine(Path.GetTempPath(), "fixture-error-receipt-" + Guid.NewGuid().ToString("N") + ".json") });
        var spec = FakeHarness.Spec() with
        {
            McpServers = [new ExternalMcpServerRef { Name = "room", Url = new Uri("http://127.0.0.1:34560/mcp"),
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer fixture-error-secret" } }]
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var failure = await Assert.ThrowsAsync<ExternalAgentsException>(() => runtime.StartSessionAsync(spec, budget.Token).AsTask());
        Assert.DoesNotContain("fixture-error-secret", failure.ToString());
        Assert.Contains("[redacted]", failure.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Codex_Redacts_Foreign_Server_Secret_Before_Truncating_The_Reported_Name(bool bearer)
    {
        const string secret = "fixture-truncation-secret-0123456789abcd";
        var runtime = new CodexRuntime("codex", FakeHarness.Runtime, new FakeHarness.RecordingApprovalBridge(),
            new AgentCodexOptions { AppServerArgv = [.. FakeHarness.Argv("fake-codex", "mcp-foreign-secret-name")] },
            new Dictionary<string, string>());
        var spec = FakeHarness.Spec() with
        {
            McpServers =
            [
                new ExternalMcpServerRef
                {
                    Name = "room",
                    Url = new Uri("http://127.0.0.1:34560/mcp"),
                    Headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = bearer ? "Bearer " + secret : secret
                    }
                }
            ]
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var failure = await Assert.ThrowsAsync<ExternalAgentsException>(() => runtime.StartSessionAsync(spec, budget.Token).AsTask());
        Assert.Equal(ExternalAgentErrorCodes.ProtocolError, failure.Code);
        var text = failure.ToString();
        for (var start = 0; start + 8 <= secret.Length; start++)
            Assert.DoesNotContain(secret[start..(start + 8)], text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", failure.Message);
    }

    [Fact]
    public async Task Codex_Reports_Non_String_Foreign_Server_Name_As_Protocol_Error()
    {
        var runtime = new CodexRuntime("codex", FakeHarness.Runtime, new FakeHarness.RecordingApprovalBridge(),
            new AgentCodexOptions { AppServerArgv = [.. FakeHarness.Argv("fake-codex", "mcp-foreign-odd-name")] },
            new Dictionary<string, string>());
        var spec = FakeHarness.Spec() with
        {
            McpServers =
            [
                new ExternalMcpServerRef
                {
                    Name = "room",
                    Url = new Uri("http://127.0.0.1:34560/mcp"),
                    Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer fixture-odd-name-secret" }
                }
            ]
        };
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var failure = await Assert.ThrowsAsync<ExternalAgentsException>(() => runtime.StartSessionAsync(spec, budget.Token).AsTask());
        Assert.Equal(ExternalAgentErrorCodes.ProtocolError, failure.Code);
        Assert.Contains("(unnamed)", failure.Message);
    }

    private sealed class CaptureRuntime : ISubprocessRuntime
    {
        public SubprocessSpawnSpec? Last { get; private set; }
        public ValueTask<string> ResolveExecutableAsync(string command, IReadOnlyDictionary<string, string?>? environment = null, CancellationToken cancellation = default)
            => FakeHarness.Runtime.ResolveExecutableAsync(command, environment, cancellation);
        public ISubprocessHandle Spawn(SubprocessSpawnSpec spec) { Last = spec; return FakeHarness.Runtime.Spawn(spec); }
    }
}
