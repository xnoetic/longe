using Longe.ExternalAgents;
using Longe.Http;
using Longe.Subprocess;
using Longe.Subprocess.Local;
using LongePlugins.AgentCodex;
using Xunit.Abstractions;

namespace LongeExternalAgentProvidersTests;

/// <summary>显式 opt-in 的真实 Codex app-server 多轮与原生线程恢复验收。</summary>
public sealed class RealCodexRuntimeTests(ITestOutputHelper output)
{
    private sealed class RealCodexFactAttribute : FactAttribute
    {
        public RealCodexFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("LONGE_RUN_REAL_CODEX") != "1")
                Skip = "真实模型调用需显式设置 LONGE_RUN_REAL_CODEX=1，并先确认原生客户端已登录。";
        }
    }

    [RealCodexFact]
    public async Task Real_model_reuses_turns_and_resumes_its_native_thread()
    {
        var directory = Path.Combine(Path.GetTempPath(), "longe-real-codex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await using var subprocess = new LocalSubprocessRuntime(HttpEgressPolicy.SharedDefault.ChildEnvironment);
        var approvals = new RejectingApprovals();
        var executable = Environment.GetEnvironmentVariable("LONGE_REAL_CODEX_EXECUTABLE") ?? "codex";
        var options = new AgentCodexOptions
        {
            AppServerArgv = [executable, "app-server", "-c", "sandbox_mode=\"read-only\"", "-c", "approval_policy=\"never\""],
            ExtraEnvironmentAllowlist = ["CODEX_HOME"],
        };
        var environment = ExternalAgentEnvironment.Build(options.ExtraEnvironment, options.ExtraEnvironmentAllowlist);
        var runtime = new CodexRuntime("codex-real-acceptance", subprocess, approvals, options, environment);
        var detected = await runtime.DetectAsync(timeout.Token);
        Assert.Equal(ExternalAgentStatus.Available, detected.Status);
        output.WriteLine("Native Codex version: " + detected.Version);
        var spec = new ExternalAgentSessionSpec { WorkingDirectory = directory };
        var nonce = "LONGE_REAL_" + Guid.NewGuid().ToString("N");
        var session = await runtime.StartSessionAsync(spec, timeout.Token);
        string nativeThread;
        try
        {
            nativeThread = session.ProviderSessionId!;
            Assert.False(string.IsNullOrWhiteSpace(nativeThread));
            var first = await CollectAsync(runtime.PromptAsync(session,
                "This is an authorized acceptance test. Use no tools and make no filesystem changes. Remember this exact nonce for this conversation: "
                + nonce + ". Reply only with that nonce.", timeout.Token), timeout.Token);
            Assert.Contains(nonce, Text(first));
            var second = await CollectAsync(runtime.PromptAsync(session,
                "Use no tools. Reply only with the exact nonce you were asked to remember in the previous turn.", timeout.Token), timeout.Token);
            Assert.Contains(nonce, Text(second));
        }
        finally { await runtime.CloseSessionAsync(session); }

        var resumed = await runtime.ResumeSessionAsync(nativeThread, spec, timeout.Token);
        try
        {
            Assert.Equal(nativeThread, resumed.ProviderSessionId);
            var third = await CollectAsync(runtime.PromptAsync(resumed,
                "Use no tools. This thread was resumed. Reply only with the exact nonce from the first turn.", timeout.Token), timeout.Token);
            Assert.Contains(nonce, Text(third));
        }
        finally { await runtime.CloseSessionAsync(resumed); }
        Assert.Equal(0, approvals.Requests);
        output.WriteLine("Three real model turns completed; original native thread retained across process restart.");
    }

    private static async Task<IReadOnlyList<ExternalAgentUpdate>> CollectAsync(
        IAsyncEnumerable<ExternalAgentUpdate> stream, CancellationToken cancellation)
    {
        var updates = new List<ExternalAgentUpdate>();
        await foreach (var update in stream.WithCancellation(cancellation)) updates.Add(update);
        Assert.DoesNotContain(updates, update => update.Kind == ExternalAgentUpdateKind.ToolCall);
        return updates;
    }

    private static string Text(IReadOnlyList<ExternalAgentUpdate> updates)
        => string.Concat(updates.Select(update => update.Text));

    private sealed class RejectingApprovals : IExternalAgentApprovalBridge
    {
        public int Requests { get; private set; }
        public ValueTask<bool> RequestPermissionAsync(ExternalAgentSessionSpec spec, string providerId,
            string kind, string? detail, int optionCount, CancellationToken cancellation = default)
        {
            Requests++;
            return ValueTask.FromResult(false);
        }
    }
}
