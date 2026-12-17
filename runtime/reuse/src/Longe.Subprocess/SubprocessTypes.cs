using Longe.Http;

namespace Longe.Subprocess;

/// <summary>stdin disposition for one spawn.</summary>
public abstract class SubprocessStdinMode
{
    private SubprocessStdinMode()
    {
    }

    /// <summary>Leave fd 0 on the null device.</summary>
    public static SubprocessStdinMode Ignore { get; } = new IgnoreMode();

    /// <summary>Expose a writable stdin pipe.</summary>
    public static SubprocessStdinMode Pipe { get; } = new PipeMode();

    /// <summary>Write <paramref name="data"/> and close stdin.</summary>
    public static SubprocessStdinMode Data(string data) => new DataMode(data);

    /// <summary>Ignore stdin.</summary>
    public sealed class IgnoreMode : SubprocessStdinMode
    {
        internal IgnoreMode()
        {
        }
    }

    /// <summary>Pipe stdin to the caller.</summary>
    public sealed class PipeMode : SubprocessStdinMode
    {
        internal PipeMode()
        {
        }
    }

    /// <summary>Write a finite stdin payload and close.</summary>
    public sealed class DataMode : SubprocessStdinMode
    {
        /// <summary>Creates a data stdin mode.</summary>
        /// <param name="data">UTF-8 text written then closed.</param>
        public DataMode(string data)
        {
            Payload = data ?? throw new ArgumentNullException(nameof(data));
        }

        /// <summary>Gets the payload written to stdin.</summary>
        public string Payload { get; }
    }
}

/// <summary>Bounded in-memory collection for one output stream.</summary>
public sealed class SubprocessCollect
{
    /// <summary>Creates a collect disposition.</summary>
    /// <param name="maxBytes">In-memory tail cap in bytes.</param>
    /// <param name="spillMaxBytes">Optional whole-stream spill cap.</param>
    public SubprocessCollect(int maxBytes, int? spillMaxBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        if (spillMaxBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(spillMaxBytes));
        }

        MaxBytes = maxBytes;
        SpillMaxBytes = spillMaxBytes;
    }

    /// <summary>Gets the in-memory tail cap in bytes.</summary>
    public int MaxBytes { get; }

    /// <summary>Gets the optional whole-stream spill cap.</summary>
    public int? SpillMaxBytes { get; }
}

/// <summary>stdout/stderr disposition for one spawn.</summary>
public abstract class SubprocessOutputMode
{
    private SubprocessOutputMode()
    {
    }

    /// <summary>Expose the raw readable pipe.</summary>
    public static SubprocessOutputMode Pipe { get; } = new PipeMode();

    /// <summary>Pass the parent descriptor through.</summary>
    public static SubprocessOutputMode Inherit { get; } = new InheritMode();

    /// <summary>Buffer a bounded tail, optionally spilling the full stream.</summary>
    public static SubprocessOutputMode Collect(int maxBytes, int? spillMaxBytes = null)
        => new CollectMode(new SubprocessCollect(maxBytes, spillMaxBytes));

    /// <summary>Pipe output to the caller.</summary>
    public sealed class PipeMode : SubprocessOutputMode
    {
        internal PipeMode()
        {
        }
    }

    /// <summary>Inherit the parent stream.</summary>
    public sealed class InheritMode : SubprocessOutputMode
    {
        internal InheritMode()
        {
        }
    }

    /// <summary>Collect a bounded tail.</summary>
    public sealed class CollectMode : SubprocessOutputMode
    {
        /// <summary>Creates a collect output mode.</summary>
        /// <param name="collect">Collection limits.</param>
        public CollectMode(SubprocessCollect collect)
        {
            Limits = collect ?? throw new ArgumentNullException(nameof(collect));
        }

        /// <summary>Gets the collection limits.</summary>
        public SubprocessCollect Limits { get; }
    }
}

/// <summary>
/// 带外控制通道 disposition（dsh <c>stdio.control</c> 移植）。<see cref="Pipe"/>
/// 要求 provider 为子进程建立一条与 stdout/stderr 完全分离的双工字节通道——
/// POSIX 上以固定 fd <see cref="SubprocessControl.PosixFd"/> 交付，Windows 上以
/// 环境变量点名的命名管道交付；通道字节永远不进 stdout/stderr。该通道只服务
/// 普通进程（PTY 路径不经此 seam），framing/校验/backpressure/关闭语义由
/// 消费方自行拥有。
/// </summary>
public abstract class SubprocessControlMode
{
    private SubprocessControlMode()
    {
    }

    /// <summary>No out-of-band control channel.</summary>
    public static SubprocessControlMode None { get; } = new NoneMode();

    /// <summary>Provide a dedicated duplex control channel; the handle exposes it as <see cref="ISubprocessHandle.Control"/>.</summary>
    public static SubprocessControlMode Pipe { get; } = new PipeMode();

    /// <summary>No control channel.</summary>
    public sealed class NoneMode : SubprocessControlMode
    {
        internal NoneMode()
        {
        }
    }

    /// <summary>Duplex control channel.</summary>
    public sealed class PipeMode : SubprocessControlMode
    {
        internal PipeMode()
        {
        }
    }
}

/// <summary>Per-stream stdio dispositions. This seam applies no defaults.</summary>
public sealed class SubprocessStdio
{
    /// <summary>Creates an explicit stdio triple.</summary>
    /// <param name="control">Out-of-band control channel disposition; defaults to <see cref="SubprocessControlMode.None"/>.</param>
    public SubprocessStdio(
        SubprocessStdinMode stdin,
        SubprocessOutputMode stdout,
        SubprocessOutputMode stderr,
        SubprocessControlMode? control = null)
    {
        Stdin = stdin ?? throw new ArgumentNullException(nameof(stdin));
        Stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
        Stderr = stderr ?? throw new ArgumentNullException(nameof(stderr));
        Control = control ?? SubprocessControlMode.None;
    }

    /// <summary>Gets the stdin disposition.</summary>
    public SubprocessStdinMode Stdin { get; }

    /// <summary>Gets the stdout disposition.</summary>
    public SubprocessOutputMode Stdout { get; }

    /// <summary>Gets the stderr disposition.</summary>
    public SubprocessOutputMode Stderr { get; }

    /// <summary>Gets the out-of-band control channel disposition.</summary>
    public SubprocessControlMode Control { get; }

    /// <summary>Ignore stdin and collect both output streams.</summary>
    public static SubprocessStdio Collect(int maxBytes, int? spillMaxBytes = null)
        => new(SubprocessStdinMode.Ignore, SubprocessOutputMode.Collect(maxBytes, spillMaxBytes), SubprocessOutputMode.Collect(maxBytes, spillMaxBytes));
}

/// <summary>
/// OS-level resource ceilings requested for one spawn. Every set field is a
/// requirement, not a hint: a provider that cannot enforce a requested ceiling
/// on this host must refuse the spawn with <see cref="SubprocessSpawnException"/>
/// instead of silently degrading. The ceilings land on the child before it
/// execs — i.e. before any payload the child will later receive opens or compiles.
/// </summary>
public sealed class ProcessResourceEnvelope
{
    /// <summary>Creates a ceiling set; unset fields request nothing.</summary>
    /// <param name="maxCpuTimeSeconds">Per-process CPU time ceiling (POSIX <c>RLIMIT_CPU</c>; Windows job per-process user time).</param>
    /// <param name="maxAddressSpaceBytes">Virtual address space ceiling (POSIX <c>RLIMIT_AS</c>; Windows job process commit). Darwin accepts but never enforces <c>RLIMIT_AS</c>, so providers on it declare this field unsupported.</param>
    /// <param name="maxFileDescriptors">Open-file ceiling (POSIX <c>RLIMIT_NOFILE</c>; no Windows job-object equivalent).</param>
    /// <param name="maxProcesses">Per-UID process/thread ceiling (POSIX <c>RLIMIT_NPROC</c>; Windows job active-process limit).</param>
    /// <param name="maxCoreFileBytes">Core-dump size ceiling; 0 disables dumps of the payload (POSIX <c>RLIMIT_CORE</c>; no Windows job-object equivalent).</param>
    public ProcessResourceEnvelope(
        long? maxCpuTimeSeconds = null,
        long? maxAddressSpaceBytes = null,
        long? maxFileDescriptors = null,
        long? maxProcesses = null,
        long? maxCoreFileBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCpuTimeSeconds ?? 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAddressSpaceBytes ?? 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFileDescriptors ?? 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxProcesses ?? 1);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCoreFileBytes ?? 0);
        MaxCpuTimeSeconds = maxCpuTimeSeconds;
        MaxAddressSpaceBytes = maxAddressSpaceBytes;
        MaxFileDescriptors = maxFileDescriptors;
        MaxProcesses = maxProcesses;
        MaxCoreFileBytes = maxCoreFileBytes;
    }

    /// <summary>Gets the per-process CPU seconds ceiling.</summary>
    public long? MaxCpuTimeSeconds { get; }

    /// <summary>Gets the address-space/commit ceiling in bytes.</summary>
    public long? MaxAddressSpaceBytes { get; }

    /// <summary>Gets the open-descriptor ceiling.</summary>
    public long? MaxFileDescriptors { get; }

    /// <summary>Gets the process/thread ceiling.</summary>
    public long? MaxProcesses { get; }

    /// <summary>Gets the core-dump bytes ceiling (0 = no dumps).</summary>
    public long? MaxCoreFileBytes { get; }

    /// <summary>Gets whether no ceiling was requested.</summary>
    public bool IsEmpty =>
        MaxCpuTimeSeconds is null
        && MaxAddressSpaceBytes is null
        && MaxFileDescriptors is null
        && MaxProcesses is null
        && MaxCoreFileBytes is null;
}

/// <summary>
/// Which <see cref="ProcessResourceEnvelope"/> ceilings one provider enforces on
/// the current host. The empty declaration is <see cref="None"/>: a provider
/// that does not declare coverage refuses every enveloped spawn, so the contract
/// can never degrade silently.
/// </summary>
public sealed class SubprocessEnvelopeSupport
{
    /// <summary>Creates a support declaration.</summary>
    public SubprocessEnvelopeSupport(
        bool cpuTime = false,
        bool addressSpace = false,
        bool fileDescriptors = false,
        bool processes = false,
        bool coreFileSize = false)
    {
        CpuTime = cpuTime;
        AddressSpace = addressSpace;
        FileDescriptors = fileDescriptors;
        Processes = processes;
        CoreFileSize = coreFileSize;
    }

    /// <summary>Gets whether a CPU-time ceiling is enforced.</summary>
    public bool CpuTime { get; }

    /// <summary>Gets whether an address-space/commit ceiling is enforced.</summary>
    public bool AddressSpace { get; }

    /// <summary>Gets whether an open-descriptor ceiling is enforced.</summary>
    public bool FileDescriptors { get; }

    /// <summary>Gets whether a process-count ceiling is enforced.</summary>
    public bool Processes { get; }

    /// <summary>Gets whether a core-dump ceiling is enforced.</summary>
    public bool CoreFileSize { get; }

    /// <summary>Gets the declaration that covers nothing.</summary>
    public static SubprocessEnvelopeSupport None { get; } = new();

    /// <summary>Lists the requested ceilings this declaration cannot enforce.</summary>
    public IReadOnlyList<string> UncoveredFields(ProcessResourceEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var missing = new List<string>(5);
        if (envelope.MaxCpuTimeSeconds is not null && !CpuTime)
        {
            missing.Add(nameof(envelope.MaxCpuTimeSeconds));
        }

        if (envelope.MaxAddressSpaceBytes is not null && !AddressSpace)
        {
            missing.Add(nameof(envelope.MaxAddressSpaceBytes));
        }

        if (envelope.MaxFileDescriptors is not null && !FileDescriptors)
        {
            missing.Add(nameof(envelope.MaxFileDescriptors));
        }

        if (envelope.MaxProcesses is not null && !Processes)
        {
            missing.Add(nameof(envelope.MaxProcesses));
        }

        if (envelope.MaxCoreFileBytes is not null && !CoreFileSize)
        {
            missing.Add(nameof(envelope.MaxCoreFileBytes));
        }

        return missing;
    }

    /// <summary>Gets whether every ceiling set on <paramref name="envelope"/> is covered.</summary>
    public bool Covers(ProcessResourceEnvelope? envelope)
        => envelope is null || envelope.IsEmpty || UncoveredFields(envelope).Count == 0;

    /// <summary>
    /// Throws <see cref="SubprocessSpawnException"/> when <paramref name="envelope"/>
    /// asks for any ceiling this declaration cannot enforce. Providers call this
    /// before touching the process so an unsupported envelope never produces one.
    /// </summary>
    public void RequireCoverage(ProcessResourceEnvelope? envelope, string providerId)
    {
        if (envelope is null || envelope.IsEmpty)
        {
            return;
        }

        var missing = UncoveredFields(envelope);
        if (missing.Count > 0)
        {
            throw new SubprocessSpawnException(
                $"{providerId} cannot enforce the requested resource envelope "
                + $"({string.Join(", ", missing)}); the spawn was refused rather than silently degraded");
        }
    }
}

/// <summary>A fully specified spawn request. This seam applies no defaults.</summary>
public sealed class SubprocessSpawnSpec
{
    /// <summary>Creates a spawn request.</summary>
    /// <param name="argv">Executable and literal argument vector.</param>
    /// <param name="cwd">Working directory for the child.</param>
    /// <param name="stdio">Explicit standard-stream dispositions.</param>
    /// <param name="graceMs">Tree termination grace before force kill.</param>
    /// <param name="cancellation">Abort signal for this process tree.</param>
    /// <param name="environment">Explicit environment entries or tombstones.</param>
    /// <param name="environmentTrust">Trust tier applied by the launch-time proxy authority.</param>
    /// <param name="inheritScrubbedEnvironment">
    /// Whether to merge the scrubbed ambient environment before explicit entries. False makes
    /// <paramref name="environment"/> the complete base environment.
    /// </param>
    /// <param name="envelope">
    /// OS-level ceilings the provider must establish before the child execs;
    /// every set field is required — uncovered fields refuse the spawn.
    /// </param>
    public SubprocessSpawnSpec(
        IReadOnlyList<string> argv,
        string cwd,
        SubprocessStdio stdio,
        int graceMs,
        CancellationToken cancellation = default,
        IReadOnlyDictionary<string, string?>? environment = null,
        HttpChildTrustTier environmentTrust = HttpChildTrustTier.TrustedHost,
        bool inheritScrubbedEnvironment = true,
        ProcessResourceEnvelope? envelope = null)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.Count == 0 || string.IsNullOrEmpty(argv[0]))
        {
            throw new ArgumentException("invalid argv: expected a non-empty program name at argv[0]", nameof(argv));
        }

        ArgumentException.ThrowIfNullOrEmpty(cwd);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(graceMs);
        Argv = argv.ToArray();
        Cwd = cwd;
        Stdio = stdio ?? throw new ArgumentNullException(nameof(stdio));
        GraceMs = graceMs;
        Cancellation = cancellation;
        Environment = environment;
        EnvironmentTrust = environmentTrust;
        InheritScrubbedEnvironment = inheritScrubbedEnvironment;
        Envelope = envelope;
    }

    /// <summary>Gets the executable and arguments. Never shell-interpreted.</summary>
    public IReadOnlyList<string> Argv { get; }

    /// <summary>Gets the working directory for the child.</summary>
    public string Cwd { get; }

    /// <summary>Gets the per-stream stdio dispositions.</summary>
    public SubprocessStdio Stdio { get; }

    /// <summary>Gets the SIGTERM-to-SIGKILL grace period in milliseconds.</summary>
    public int GraceMs { get; }

    /// <summary>Gets the abort signal that starts tree termination.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>Gets explicit environment entries merged after the ambient scrub.</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; }

    /// <summary>Gets the child trust tier governing proxy-variable inheritance.</summary>
    public HttpChildTrustTier EnvironmentTrust { get; }

    /// <summary>
    /// Gets whether the provider starts from the scrubbed ambient environment before
    /// merging explicit entries. False makes <see cref="Environment"/> the complete base.
    /// </summary>
    public bool InheritScrubbedEnvironment { get; }

    /// <summary>Gets the required OS-level resource ceilings, or none.</summary>
    public ProcessResourceEnvelope? Envelope { get; }
}

/// <summary>Exit facts of one closed process. No timeout or cancel classification.</summary>
public sealed class SubprocessOutcome
{
    /// <summary>Creates one outcome.</summary>
    /// <param name="exitCode">Exit code, or <see langword="null"/> when killed by a signal.</param>
    /// <param name="signal">杀死该进程的 Unix 信号编号；非信号死亡或平台无信号语义时为 null。</param>
    public SubprocessOutcome(int? exitCode, int? signal = null)
    {
        ExitCode = exitCode;
        Signal = signal;
    }

    /// <summary>Gets the exit code, or <see langword="null"/> when the process died from a signal.</summary>
    public int? ExitCode { get; }

    /// <summary>
    /// Gets the Unix signal number that killed the process, when the runtime observed a
    /// signal death; <see langword="null"/> for normal exits and platforms without signals.
    /// </summary>
    public int? Signal { get; }

    /// <summary>
    /// Gets the common signal name (<c>SIGTERM</c>, <c>SIGKILL</c>, …) for
    /// <see cref="Signal"/>; unknown numbers surface as <c>SIG{n}</c> and a
    /// null signal stays <see langword="null"/>. Mirrors Node's
    /// <c>NodeJS.Signals</c> vocabulary the dsh seam exposes.
    /// </summary>
    public string? SignalName => Signal switch
    {
        null => null,
        1 => "SIGHUP",
        2 => "SIGINT",
        9 => "SIGKILL",
        15 => "SIGTERM",
        var n => $"SIG{n}",
    };

    /// <summary>Gets whether the process exited with code 0.</summary>
    public bool Succeeded => ExitCode == 0;
}

/// <summary>One incremental collected-output read.</summary>
public sealed class SubprocessOutputRead
{
    /// <summary>Creates one read result.</summary>
    public SubprocessOutputRead(string text, long nextOffset, bool lossy, string? spillPath = null)
    {
        Text = text ?? throw new ArgumentNullException(nameof(text));
        NextOffset = nextOffset;
        Lossy = lossy;
        SpillPath = spillPath;
    }

    /// <summary>Gets stream text from the requested offset (the whole retained tail when lossy).</summary>
    public string Text { get; }

    /// <summary>Gets the whole-stream offset to resume from.</summary>
    public long NextOffset { get; }

    /// <summary>Gets whether the requested offset slid out of the in-memory tail.</summary>
    public bool Lossy { get; }

    /// <summary>Gets the full-stream spill path when one remains intact.</summary>
    public string? SpillPath { get; }
}

/// <summary>Offset-based incremental access to one collected output stream.</summary>
public interface ISubprocessOutputReader
{
    /// <summary>Reads everything captured since <paramref name="fromByte"/>.</summary>
    SubprocessOutputRead ReadFrom(long fromByte);
}

/// <summary>A live child process rooted in its own process tree.</summary>
public interface ISubprocessHandle
{
    /// <summary>
    /// Gets the process id, or -1 when spawn failed. On Unix this id names the
    /// group-leader supervisor that fences the process-group identity until
    /// termination admission closes; the command itself runs as a same-group
    /// child, so per-process signals (e.g. job-style SIGINT) sent to this id are
    /// forwarded to the command.
    /// </summary>
    int ProcessId { get; }

    /// <summary>Gets the child's stdin, present iff spawned with pipe stdin.</summary>
    Stream? StandardInput { get; }

    /// <summary>Gets the child's raw stdout, present iff spawned with pipe stdout.</summary>
    Stream? StandardOutput { get; }

    /// <summary>Gets the child's raw stderr, present iff spawned with pipe stderr.</summary>
    Stream? StandardError { get; }

    /// <summary>
    /// Gets the duplex out-of-band control channel, present iff spawned with
    /// <see cref="SubprocessControlMode.Pipe"/>. Bytes on this stream never appear
    /// on stdout/stderr; the consumer owns framing, validation, backpressure and
    /// close semantics.
    /// </summary>
    Stream? Control { get; }

    /// <summary>Gets the collect-mode reader for stdout, when collected.</summary>
    ISubprocessOutputReader? CollectedStdout { get; }

    /// <summary>Gets the collect-mode reader for stderr, when collected.</summary>
    ISubprocessOutputReader? CollectedStderr { get; }

    /// <summary>Resolves at process close with exit facts; rejects only for spawn-level failures.</summary>
    Task<SubprocessOutcome> Done { get; }

    /// <summary>Begins tree-scoped termination. Idempotent once the tree is gone.</summary>
    void Terminate();

    /// <summary>Waits until the process tree has exited.</summary>
    /// <returns><see langword="true"/> when the tree exited, <see langword="false"/> when cancelled first.</returns>
    ValueTask<bool> WaitForExitAsync(CancellationToken cancellation = default);
}

/// <summary>Stable subprocess failure codes (<c>SubprocessError</c>).</summary>
public static class SubprocessErrorCodes
{
    /// <summary>The executable file was not found.</summary>
    public const string SpawnNotFound = "SUBPROCESS_SPAWN_NOT_FOUND";

    /// <summary>The subprocess spawn failed before a live handle existed.</summary>
    public const string SpawnFailed = "SUBPROCESS_SPAWN_FAILED";

    /// <summary>Process-tree cleanup failed during teardown.</summary>
    public const string CleanupFailed = "SUBPROCESS_CLEANUP_FAILED";
}

/// <summary>Spawn-level failure before a live handle exists.</summary>
public class SubprocessSpawnException : Exception
{
    /// <summary>Creates a spawn failure.</summary>
    public SubprocessSpawnException(string message, Exception? inner = null, string code = SubprocessErrorCodes.SpawnFailed)
        : base(message, inner)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        Code = code;
    }

    /// <summary>Gets the stable subprocess failure code.</summary>
    public string Code { get; }

    /// <summary>Gets the canonical durable error name for <c>tool/result.error.name</c>.</summary>
    public string ErrorName => "SubprocessError";
}

/// <summary>
/// Executable lookup completed without finding an executable file
/// (upstream <c>SubprocessExecutableNotFoundError</c>): shell discovery swallows only
/// this subtype, while every other resolve failure still propagates.
/// </summary>
/// <remarks>
/// 留在 <see cref="SubprocessSpawnException"/> 之下：既有的 spawn-failure catch 继续命中，
/// 终端 shell 探测用精确类型判别区分"没有此可执行文件"与其他解析失败。
/// </remarks>
public sealed class SubprocessExecutableNotFoundException : SubprocessSpawnException
{
    /// <summary>Creates an executable-not-found failure.</summary>
    /// <param name="message">Provider-specific lookup diagnostic.</param>
    /// <param name="command">The command or path that failed to resolve.</param>
    /// <param name="inner">Original provider failure, when available.</param>
    public SubprocessExecutableNotFoundException(string message, string? command = null, Exception? inner = null)
        : base(message, inner, SubprocessErrorCodes.SpawnNotFound)
    {
        Command = command;
    }

    /// <summary>Gets the command or path that failed to resolve, when captured.</summary>
    public string? Command { get; }
}

/// <summary>Provider dispose failed to join one or more owned process trees.</summary>
public sealed class SubprocessTeardownException : Exception
{
    /// <summary>Creates a teardown failure.</summary>
    public SubprocessTeardownException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }

    /// <summary>Gets the stable subprocess cleanup failure code.</summary>
    public string Code => SubprocessErrorCodes.CleanupFailed;

    /// <summary>Gets the canonical durable error name for <c>tool/result.error.name</c>.</summary>
    public string ErrorName => "SubprocessError";
}
