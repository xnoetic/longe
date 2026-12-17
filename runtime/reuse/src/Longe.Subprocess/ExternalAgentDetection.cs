namespace Longe.Subprocess;

/// <summary>
/// 外部 agent 可执行文件探测：给 provider 插件共用的探测助手。
/// 从登录 shell PATH 与常见安装位置找可执行文件，再以有界超时跑
/// <c>--version</c>。只报告结果，不替用户升级。
/// </summary>
public static class ExternalAgentDetection
{
    /// <summary>
    /// 探测一个命令名（或绝对路径）：先经 <see cref="ISubprocessRuntime.ResolveExecutableAsync"/>
    /// 解析，再 spawn <c>--version</c> 收首行作为版本。
    /// </summary>
    /// <param name="runtime">subprocess 权威。</param>
    /// <param name="command">命令名或绝对路径。</param>
    /// <param name="environment">探测子进程环境（应经 <see cref="ExternalAgentEnvironment.Build"/>）。</param>
    /// <param name="timeout">版本探测超时。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>（可执行路径，版本行）；任一失败返回 <see langword="null"/> 字段与原因。</returns>
    public static async ValueTask<ExecutableProbeResult> ProbeAsync(
        ISubprocessRuntime runtime,
        string command,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrEmpty(command);
        var envArg = environment is null
            ? null
            : environment.ToDictionary(kv => kv.Key, kv => (string?)kv.Value, StringComparer.Ordinal);
        string resolved;
        try
        {
            resolved = await runtime
                .ResolveExecutableAsync(command, envArg, cancellation)
                .ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            return new ExecutableProbeResult(null, null, failure.Message);
        }

        var spec = new SubprocessSpawnSpec(
            [resolved, "--version"],
            Environment.CurrentDirectory,
            new SubprocessStdio(
                SubprocessStdinMode.Ignore,
                SubprocessOutputMode.Collect(64 * 1024),
                SubprocessOutputMode.Collect(64 * 1024)),
            graceMs: 1000,
            cancellation: default,
            environment: envArg,
            inheritScrubbedEnvironment: environment is null);
        var handle = runtime.Spawn(spec);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var outcome = await handle.Done
                .WaitAsync(timeoutSource.Token)
                .ConfigureAwait(false);
            var firstLine = handle.CollectedStdout?.ReadFrom(0).Text
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim();
            if (outcome.ExitCode == 0)
            {
                return new ExecutableProbeResult(resolved, firstLine, null);
            }

            var stderr = handle.CollectedStderr?.ReadFrom(0).Text.Trim();
            return new ExecutableProbeResult(
                resolved,
                null,
                $"--version exited {outcome.ExitCode}{(stderr is { Length: > 0 } ? $": {stderr}" : "")}");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            handle.Terminate();
            return new ExecutableProbeResult(
                resolved, null, $"--version timed out after {timeout.TotalSeconds:F0}s");
        }
    }
}

/// <summary>一次可执行性探测的结果。</summary>
public sealed record ExecutableProbeResult(
    string? ResolvedPath,
    string? Version,
    string? Failure)
{
    /// <summary>是否可用。</summary>
    public bool Available => ResolvedPath is not null && Failure is null;
}
