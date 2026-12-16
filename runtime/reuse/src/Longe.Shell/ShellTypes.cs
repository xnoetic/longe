using Longe.Sandbox;
using Longe.Subprocess;

namespace Longe.Shell;

/// <summary>Model- or plugin-facing execution request. Optional fields are filled by <see cref="IShellExecutor.Resolve"/>.</summary>
public sealed class ShellExecRequest
{
    /// <summary>Creates a request.</summary>
    /// <param name="command">Shell text handed to <c>bash -c</c> or <c>pwsh -Command</c> as one argv element.</param>
    public ShellExecRequest(string command)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        Command = command;
    }

    /// <summary>Gets the shell command text.</summary>
    public string Command { get; }

    /// <summary>Gets a working-directory override.</summary>
    public string? Workdir { get; init; }

    /// <summary>Gets a timeout override in milliseconds. Implementations cap it.</summary>
    public int? TimeoutMs { get; init; }

    /// <summary>
    /// Gets the deadline policy at <see cref="TimeoutMs"/> expiry:
    /// <see cref="ShellExpiryPolicy.Kill"/> (the default) stops the command and
    /// classifies the result timed-out; <see cref="ShellExpiryPolicy.None"/>
    /// arms no deadline at all, leaving the caller's cancellation and
    /// <see cref="IShellProcess.Kill"/> as the only ways to stop the command.
    /// </summary>
    public ShellExpiryPolicy? OnExpiry { get; init; }

    /// <summary>Gets a trusted foreground stdout capture budget. The model-facing tools do not expose this.</summary>
    public int? StdoutMaxBytes { get; init; }

    /// <summary>Gets bytes written to stdin then closed. Absent leaves stdin empty.</summary>
    public string? Stdin { get; init; }

    /// <summary>Gets ordinary environment entries merged after the subprocess credential scrub.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Gets the fully resolved per-call sandbox policy; unconfining executors ignore it.</summary>
    public SandboxPolicy? SandboxPolicy { get; init; }
}

/// <summary>What the executor does when the resolved deadline expires (dsh <c>ShellExpiryPolicy</c>).</summary>
public enum ShellExpiryPolicy
{
    /// <summary>Stop the command and classify the result timed-out (the default).</summary>
    Kill,

    /// <summary>Arm no deadline; the caller bounds its own wait.</summary>
    None,
}

/// <summary>Fully resolved execution spec. <see cref="IShellExecutor.Execute"/> must not re-default these fields.</summary>
public sealed class ShellExecSpec
{
    /// <summary>Creates a resolved spec.</summary>
    public ShellExecSpec(string command, string workdir, int timeoutMs, int stdoutMaxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        ArgumentException.ThrowIfNullOrEmpty(workdir);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stdoutMaxBytes);
        Command = command;
        Workdir = workdir;
        TimeoutMs = timeoutMs;
        StdoutMaxBytes = stdoutMaxBytes;
    }

    /// <summary>Gets the shell command text.</summary>
    public string Command { get; }

    /// <summary>Gets the working directory.</summary>
    public string Workdir { get; }

    /// <summary>Gets the effective timeout in milliseconds.</summary>
    public int TimeoutMs { get; }

    /// <summary>Gets the foreground stdout capture budget in bytes.</summary>
    public int StdoutMaxBytes { get; }

    /// <summary>
    /// Gets the deadline policy at <see cref="TimeoutMs"/> expiry. Under
    /// <see cref="ShellExpiryPolicy.None"/> the resolved timeout arms no timer
    /// and is only echoed into <see cref="ShellRunResult.TimeoutMs"/>.
    /// </summary>
    public ShellExpiryPolicy OnExpiry { get; init; } = ShellExpiryPolicy.Kill;

    /// <summary>Gets stdin bytes, or <see langword="null"/> when stdin stays empty.</summary>
    public string? Stdin { get; init; }

    /// <summary>Gets ordinary extra environment entries, or <see langword="null"/> when none.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Gets the resolved sandbox policy for this execution, or <see langword="null"/> for the executor's default.</summary>
    public SandboxPolicy? SandboxPolicy { get; init; }
}

/// <summary>Lifecycle of one spawned command (dsh <c>ShellProcessStatus</c>).</summary>
public enum ShellProcessStatus
{
    /// <summary>The process is still running or settling.</summary>
    Running,

    /// <summary>The process exited on its own.</summary>
    Completed,

    /// <summary>The process was terminated: a kill, a deadline, or a signal.</summary>
    Killed,
}

/// <summary>Non-consuming offset readers over one process's captured streams (dsh <c>ShellObservedStreams</c>).</summary>
public interface IShellObservedStreams
{
    /// <summary>Gets the offset reader over captured stdout.</summary>
    ISubprocessOutputReader Stdout { get; }

    /// <summary>Gets the offset reader over captured stderr (the spawn-failure note after a rejected spawn).</summary>
    ISubprocessOutputReader Stderr { get; }
}

/// <summary>Sandbox facts for one run, present iff a confining executor handled it (dsh <c>ShellSandboxInfo</c>).</summary>
public sealed class ShellSandboxInfo
{
    /// <summary>Creates stamped sandbox facts.</summary>
    public ShellSandboxInfo(SandboxPolicy mode, bool denied)
    {
        Mode = mode;
        Denied = denied;
    }

    /// <summary>Gets the mode the command actually ran under.</summary>
    public SandboxPolicy Mode { get; }

    /// <summary>Gets whether the sandbox denied a file operation.</summary>
    public bool Denied { get; }

    /// <summary>Gets how completely the selected runner enforced the requested mode.</summary>
    public SandboxEnforcement? Enforcement { get; init; }

    /// <summary>Gets whether the sandbox runner failed before the command could run.</summary>
    public bool? RunnerFailed { get; init; }
}

/// <summary>One incremental <see cref="IShellProcess.ReadOutput"/> read (dsh <c>ShellProcessRead</c>).</summary>
public sealed class ShellProcessRead
{
    /// <summary>Creates one read.</summary>
    public ShellProcessRead(string delta, bool lossy)
    {
        Delta = delta ?? throw new ArgumentNullException(nameof(delta));
        Lossy = lossy;
    }

    /// <summary>Gets output produced since the previous read (stderr in a marked section).</summary>
    public string Delta { get; }

    /// <summary>Gets whether truncation dropped unread bytes the delta cannot include.</summary>
    public bool Lossy { get; }

    /// <summary>Gets the full stdout spill file when stdout truncated and a safe path is available.</summary>
    public string? StdoutSpillPath { get; init; }

    /// <summary>Gets the full stderr spill file when stderr truncated and a safe path is available.</summary>
    public string? StderrSpillPath { get; init; }
}

/// <summary>
/// A background process handle returned by <see cref="IShellExecutor.Execute"/>.
/// Buffered output remains readable after exit. Composition teardown (the
/// subprocess service's disposal) kills running processes and awaits
/// <see cref="Done"/>; an executor-only reload leaves them running.
/// </summary>
public interface IShellProcess
{
    /// <summary>Gets the process lifecycle state (settles exactly once).</summary>
    ShellProcessStatus Status { get; }

    /// <summary>Gets the exit code once finished (null = killed by signal or still running).</summary>
    int? ExitCode { get; }

    /// <summary>Gets the terminating signal name, when signal-killed.</summary>
    string? Signal { get; }

    /// <summary>
    /// Resolves when the underlying process settles. Never faults: provider
    /// rejection settles as <see cref="ShellProcessStatus.Killed"/> with a
    /// stage-neutral error on stderr.
    /// </summary>
    Task Done { get; }

    /// <summary>Gets sandbox facts, stamped once a confined process settles.</summary>
    ShellSandboxInfo? Sandbox { get; }

    /// <summary>
    /// Reads output produced since the previous read (consuming — consecutive
    /// reads never re-deliver). Reads that lost data flag
    /// <see cref="ShellProcessRead.Lossy"/> and point at full-stream spill
    /// files when available.
    /// </summary>
    ShellProcessRead ReadOutput();

    /// <summary>
    /// Gets non-consuming offset readers over the same captured streams the
    /// consuming <see cref="ReadOutput"/> cursor drains, including the
    /// provider-failure note a rejected spawn leaves on stderr.
    /// </summary>
    IShellObservedStreams Observed { get; }

    /// <summary>
    /// Terminates the provider-managed range. Returns false when it had
    /// already finished (no-op); idempotent.
    /// </summary>
    bool Kill();
}

/// <summary>The one execution handle <see cref="IShellExecutor.Execute"/> returns: the live process plus the foreground projection.</summary>
public interface IShellExecution : IShellProcess
{
    /// <summary>
    /// Foreground projection: settles when the process closes, with split
    /// collected streams and first-cause <see cref="ShellRunResult.TimedOut"/>/
    /// <see cref="ShellRunResult.Aborted"/> classification. Throws only for
    /// infrastructure failures (a spawn that never produced a process);
    /// nonzero exits, timeout kills, and abort kills resolve with a
    /// descriptive result. Created on demand and memoized — callers that
    /// never invoke it never observe the rejection either.
    /// </summary>
    ValueTask<ShellRunResult> ResultAsync();
}

/// <summary>One collected output stream.</summary>
public sealed class ShellCollectedOutput
{
    /// <summary>Creates a collected stream.</summary>
    public ShellCollectedOutput(string text, bool truncated, string? spillPath = null)
    {
        Text = text ?? throw new ArgumentNullException(nameof(text));
        Truncated = truncated;
        SpillPath = spillPath;
    }

    /// <summary>Gets the retained text (the tail when truncated).</summary>
    public string Text { get; }

    /// <summary>Gets whether the in-memory tail dropped earlier bytes.</summary>
    public bool Truncated { get; }

    /// <summary>Gets the full-stream spill path when one remains intact.</summary>
    public string? SpillPath { get; }
}

/// <summary>Outcome of one completed or killed foreground run.</summary>
public sealed class ShellRunResult
{
    /// <summary>Creates a run outcome.</summary>
    public ShellRunResult(
        int? exitCode,
        string? signal,
        bool timedOut,
        bool aborted,
        int timeoutMs,
        ShellCollectedOutput stdout,
        ShellCollectedOutput stderr,
        ShellSandboxInfo? sandbox = null)
    {
        if (timedOut && aborted)
        {
            throw new ArgumentException("timedOut and aborted are mutually exclusive.");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        ExitCode = exitCode;
        Signal = signal;
        TimedOut = timedOut;
        Aborted = aborted;
        TimeoutMs = timeoutMs;
        Stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
        Stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
        Sandbox = sandbox;
    }

    /// <summary>Gets the exit code, or <see langword="null"/> when the process has no code.</summary>
    public int? ExitCode { get; }

    /// <summary>Gets the terminating signal name, or <see langword="null"/> when none was reported.</summary>
    public string? Signal { get; }

    /// <summary>Gets whether the executor timeout was the first cause that cut the command short.</summary>
    public bool TimedOut { get; }

    /// <summary>Gets whether the caller token was the first cause that cut the command short.</summary>
    public bool Aborted { get; }

    /// <summary>Gets the effective timeout applied to this run.</summary>
    public int TimeoutMs { get; }

    /// <summary>Gets collected stdout.</summary>
    public ShellCollectedOutput Stdout { get; }

    /// <summary>Gets collected stderr.</summary>
    public ShellCollectedOutput Stderr { get; }

    /// <summary>Gets sandbox execution facts, absent for an unsandboxed executor.</summary>
    public ShellSandboxInfo? Sandbox { get; }
}

/// <summary>Stable infrastructure-failure codes. Command outcomes are not errors.</summary>
public static class ShellErrorCodes
{
    /// <summary>The configured shell executable could not be resolved.</summary>
    public const string MissingExecutable = "SHELL_MISSING";

    /// <summary>The resolved working directory does not exist.</summary>
    public const string BadCwd = "SHELL_BAD_CWD";

    /// <summary>The process could not be spawned.</summary>
    public const string SpawnFailed = "SHELL_SPAWN";
}

/// <summary>Infrastructure failure before a command outcome exists.</summary>
public sealed class ShellException : Longe.Core.HarnessException
{
    /// <summary>Creates a structured failure.</summary>
    public ShellException(string code, string message, Exception? inner = null)
        : base(code, message, inner)
    {
    }

    /// <inheritdoc />
    public override string ErrorName => "ShellError";
}
