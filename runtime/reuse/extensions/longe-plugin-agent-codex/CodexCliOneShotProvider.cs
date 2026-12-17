using Longe.ExternalAgents;
using Longe.Subprocess;

namespace LongePlugins.AgentCodex;

/// <summary>
/// <c>codex exec</c> 一次性兜底 provider：每轮独立调用，不带原生会话。
/// prompt 走 <c>{prompt}</c> argv 占位替换（构造期校验占位存在）。
/// </summary>
internal sealed class CodexCliOneShotRuntime(
    string id,
    IReadOnlyList<string> argv,
    ISubprocessRuntime subprocess,
    AgentCodexOptions options,
    IReadOnlyDictionary<string, string> environment) : IExternalAgentRuntime
{
    private readonly ExternalAgentDescriptor _descriptor = new()
    {
        Id = id,
        DisplayName = "Codex (one-shot exec)",
        Protocol = "cli-oneshot",
        Status = ExternalAgentStatus.Unknown,
        SupportsSessions = false,
        SupportsDirectTurn = true,
        SupportsResume = false,
        SupportsPermissionForwarding = false,
    };

    public string Id => id;
    public ExternalAgentDescriptor Describe() => _descriptor;

    public async ValueTask<ExternalAgentDescriptor> DetectAsync(CancellationToken cancellation = default)
    {
        var probe = await ExternalAgentDetection.ProbeAsync(
            subprocess, argv[0], environment, options.DetectTimeout, cancellation)
            .ConfigureAwait(false);
        return _descriptor with
        {
            Status = probe.Available ? ExternalAgentStatus.Available : ExternalAgentStatus.Unavailable,
            Version = probe.Version,
            StatusDetail = probe.Failure,
        };
    }

    public ValueTask<IExternalAgentSessionHandle> StartSessionAsync(
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default)
        => ValueTask.FromResult<IExternalAgentSessionHandle>(
            new OneShotSession(spec));

    public ValueTask<IExternalAgentSessionHandle> ResumeSessionAsync(
        string providerSessionId,
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default)
        => throw new ExternalAgentsException(
            ExternalAgentErrorCodes.Unavailable,
            "one-shot codex exec provider does not support resume");

    public async IAsyncEnumerable<ExternalAgentUpdate> PromptAsync(
        IExternalAgentSessionHandle session,
        string prompt,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var oneShot = (OneShotSession)session;
        var argvExpanded = argv
            .Select(argument => argument.Replace("{prompt}", prompt, StringComparison.Ordinal))
            .ToArray();
        var spawn = new SubprocessSpawnSpec(
            argvExpanded,
            oneShot.Spec.WorkingDirectory,
            new SubprocessStdio(
                SubprocessStdinMode.Ignore,
                SubprocessOutputMode.Collect(256 * 1024),
                SubprocessOutputMode.Collect(64 * 1024)),
            graceMs: 2000,
            cancellation: cancellation,
            environment: environment.ToDictionary(kv => kv.Key, kv => (string?)kv.Value),
            inheritScrubbedEnvironment: false);
        var handle = subprocess.Spawn(spawn);
        var outcome = await handle.Done.WaitAsync(cancellation).ConfigureAwait(false);
        var stdout = handle.CollectedStdout?.ReadFrom(0).Text ?? "";
        if (outcome.ExitCode != 0)
        {
            var stderr = handle.CollectedStderr?.ReadFrom(0).Text.Trim();
            throw new ExternalAgentsException(
                ExternalAgentErrorCodes.Dead,
                $"codex exec exited {outcome.ExitCode}{(stderr is { Length: > 0 } ? $": {stderr}" : "")}");
        }

        yield return new ExternalAgentUpdate
        {
            Kind = ExternalAgentUpdateKind.TextDelta,
            Text = stdout,
        };
    }

    public ValueTask CancelAsync(IExternalAgentSessionHandle session, CancellationToken cancellation = default)
    {
        ((OneShotSession)session).Cancel();
        return ValueTask.CompletedTask;
    }

    public ValueTask CloseSessionAsync(IExternalAgentSessionHandle session, CancellationToken cancellation = default)
    {
        ((OneShotSession)session).Cancel();
        return ValueTask.CompletedTask;
    }

    private sealed class OneShotSession(ExternalAgentSessionSpec spec)
        : IExternalAgentSessionHandle
    {
        private readonly CancellationTokenSource _cancel = new();
        public string Id { get; } = $"codex-oneshot-{Guid.NewGuid():N}";
        public string? ProviderSessionId => null;
        public bool IsAlive => !_cancel.IsCancellationRequested;
        public ExternalAgentSessionSpec Spec => spec;
        public void Cancel() => _cancel.Cancel();
    }
}
