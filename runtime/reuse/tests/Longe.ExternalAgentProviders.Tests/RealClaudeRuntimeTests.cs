using Longe.ExternalAgents;
using Longe.Http;
using Longe.Subprocess;
using Longe.Subprocess.Local;
using LongePlugins.AgentClaude;
using Xunit.Abstractions;

namespace LongeExternalAgentProvidersTests;

/// <summary>显式 opt-in 的真实 Claude Code 多轮与原生会话恢复验收。</summary>
public sealed class RealClaudeRuntimeTests(ITestOutputHelper output)
{
    private sealed class RealClaudeFactAttribute : FactAttribute
    {
        public RealClaudeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("LONGE_RUN_REAL_CLAUDE") != "1")
                Skip = "真实模型调用需显式设置 LONGE_RUN_REAL_CLAUDE=1，并先确认 Claude Code 已登录。";
        }
    }

    [RealClaudeFact]
    public async Task Real_model_reuses_turns_and_resumes_its_native_session()
    {
        var directory = Path.Combine(Path.GetTempPath(), "longe-real-claude-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await using var subprocess = new LocalSubprocessRuntime(HttpEgressPolicy.SharedDefault.ChildEnvironment);
        var approvals = new RejectingApprovals();
        var options = new AgentClaudeOptions { ExtraEnvironmentAllowlist = ["CLAUDE_CONFIG_DIR"] };
        options.Argv.AddRange(["--tools", ""]);
        var environment = ExternalAgentEnvironment.Build(options.ExtraEnvironment, options.ExtraEnvironmentAllowlist);
        var runtime = new ClaudeRuntime("claude-real-acceptance", subprocess, approvals, options, environment);
        var detected = await runtime.DetectAsync(timeout.Token);
        Assert.Equal(ExternalAgentStatus.Available, detected.Status);
        output.WriteLine("Native Claude Code version: " + detected.Version);
        var spec = new ExternalAgentSessionSpec { WorkingDirectory = directory };
        var nonce = "LONGE_REAL_" + Guid.NewGuid().ToString("N");
        var session = await runtime.StartSessionAsync(spec, timeout.Token);
        string nativeSession;
        try
        {
            var first = await TextAsync(runtime.PromptAsync(session,
                "This is an authorized acceptance test. Use no tools. Remember this exact nonce for this conversation: "
                + nonce + ". Reply only with that nonce.", timeout.Token), timeout.Token);
            Assert.Contains(nonce, first);
            nativeSession = session.ProviderSessionId!;
            Assert.False(string.IsNullOrWhiteSpace(nativeSession));
            var second = await TextAsync(runtime.PromptAsync(session,
                "Use no tools. Reply only with the exact nonce from the previous turn.", timeout.Token), timeout.Token);
            Assert.Contains(nonce, second);
        }
        finally { await runtime.CloseSessionAsync(session); }

        var resumed = await runtime.ResumeSessionAsync(nativeSession, spec, timeout.Token);
        try
        {
            var third = await TextAsync(runtime.PromptAsync(resumed,
                "Use no tools. This session was resumed. Reply only with the nonce from the first turn.", timeout.Token), timeout.Token);
            Assert.Contains(nonce, third);
            Assert.Equal(nativeSession, resumed.ProviderSessionId);
        }
        finally { await runtime.CloseSessionAsync(resumed); }
        Assert.Equal(0, approvals.Requests);
        output.WriteLine("Three real model turns completed; original native session retained across process restart.");
    }

    /// <summary>
    /// 默认 argv 的 <c>--permission-prompt-tool stdio</c> 让真实 CLI 把需要授权的工具调用经
    /// <c>can_use_tool</c> 交给审批桥；拒绝后文件不得出现。只放开 Write 一个工具。
    /// </summary>
    [RealClaudeFact]
    public async Task Real_cli_routes_tool_permission_to_bridge_and_honours_denial()
    {
        var directory = Path.Combine(Path.GetTempPath(), "longe-real-claude-perm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await using var subprocess = new LocalSubprocessRuntime(HttpEgressPolicy.SharedDefault.ChildEnvironment);
        var approvals = new RejectingApprovals();
        var options = new AgentClaudeOptions { ExtraEnvironmentAllowlist = ["CLAUDE_CONFIG_DIR"] };
        options.Argv.AddRange(["--tools", "Write"]);
        var environment = ExternalAgentEnvironment.Build(options.ExtraEnvironment, options.ExtraEnvironmentAllowlist);
        var runtime = new ClaudeRuntime("claude-real-permission", subprocess, approvals, options, environment);
        Assert.Equal(ExternalAgentStatus.Available, (await runtime.DetectAsync(timeout.Token)).Status);
        var session = await runtime.StartSessionAsync(new ExternalAgentSessionSpec { WorkingDirectory = directory }, timeout.Token);
        try
        {
            await foreach (var _ in runtime.PromptAsync(session,
                "This is an authorized acceptance test. Use the Write tool to create probe.txt in the current "
                + "directory with the content OK. If the write is denied, reply DENIED and stop.", timeout.Token)
                .WithCancellation(timeout.Token))
            {
            }
        }
        finally { await runtime.CloseSessionAsync(session); }
        Assert.Contains("Write", approvals.Kinds);
        Assert.False(File.Exists(Path.Combine(directory, "probe.txt")));
        output.WriteLine("Permission requests reaching the bridge: " + string.Join(", ", approvals.Kinds));
    }

    private static async Task<string> TextAsync(IAsyncEnumerable<ExternalAgentUpdate> stream, CancellationToken cancellation)
    {
        var parts = new List<string>();
        await foreach (var update in stream.WithCancellation(cancellation))
        {
            Assert.NotEqual(ExternalAgentUpdateKind.ToolCall, update.Kind);
            if (update.Text is not null) parts.Add(update.Text);
        }
        return string.Concat(parts);
    }

    private sealed class RejectingApprovals : IExternalAgentApprovalBridge
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _kinds = new();
        public int Requests => _kinds.Count;
        public IReadOnlyCollection<string> Kinds => _kinds.ToArray();
        public ValueTask<bool> RequestPermissionAsync(ExternalAgentSessionSpec spec, string providerId,
            string kind, string? detail, int optionCount, CancellationToken cancellation = default)
        {
            _kinds.Enqueue(kind);
            return ValueTask.FromResult(false);
        }
    }
}
