using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Http;
using Longe.Sandbox;
using Longe.Subprocess;

namespace Longe.Subprocess.Local;

/// <summary>Local detached process-tree provider for <see cref="ISubprocessRuntime"/>.</summary>
public sealed partial class LocalSubprocessRuntime :
    ISubprocessRuntime,
    IWorldBound,
    IWorldCapabilities,
    IAsyncDisposable,
    IProcessOwnershipObservationSource
{
    private const int DefaultStartupHandshakeTimeoutMs = 5000;

    /// <inheritdoc />
    public string WorldId => "local";

    /// <inheritdoc />
    /// <remarks>本机世界兑现 PTY 与存活进程实时管道——这是 terminal/stdio LSP 的基线能力。</remarks>
    public WorldCapabilities Capabilities => WorldCapabilities.Pty | WorldCapabilities.LivePipes;

    /// <inheritdoc />
    /// <remarks>
    /// Unix enforcement lands in the child between fork and exec (rlimit); Windows
    /// enforcement is a Job Object assigned before <see cref="Spawn"/> returns, so
    /// in both cases the ceiling precedes any payload the child later receives.
    /// Darwin accepts <c>RLIMIT_AS</c> but never enforces it, so address space is
    /// declared unsupported there rather than claimed.
    /// </remarks>
    public SubprocessEnvelopeSupport EnvelopeSupport { get; } = OperatingSystem.IsWindows()
        ? new(cpuTime: true, addressSpace: true, processes: true)
        : OperatingSystem.IsMacOS()
            ? new(cpuTime: true, fileDescriptors: true, processes: true, coreFileSize: true)
            : new(cpuTime: true, addressSpace: true, fileDescriptors: true, processes: true, coreFileSize: true);

    private readonly object _gate = new();
    /// <summary>
    /// Serializes the POSIX spawn region (#542): between <c>socketpair()</c> and the
    /// parent's <c>close(childFd)</c> the payload-control endpoint must stay non-CLOEXEC
    /// in this process so the helper can fork-inherit it, and any concurrent
    /// <c>Process.Start</c> in that window would copy it into an unrelated child —
    /// permanently breaking the channel's EOF invariant. The gate is process-wide because
    /// separate runtime instances still share the same fork boundary.
    /// </summary>
    private static readonly object _spawnGate = new();
    private readonly HttpChildEnvironmentPolicy _childEnvironment;
    private readonly HashSet<LocalHandle> _live = [];
    private readonly HashSet<Action<ProcessOwnershipObservation>> _ownershipObservers = [];
    private int _disposed;
    private long _nextOwnershipId;

    /// <summary>Creates the provider over the process fallback child-environment authority.</summary>
    public LocalSubprocessRuntime()
        : this(HttpEgressPolicy.SharedDefault.ChildEnvironment)
    {
    }

    /// <summary>Creates the provider over one launch-time child-environment authority.</summary>
    public LocalSubprocessRuntime(HttpChildEnvironmentPolicy childEnvironment)
    {
        _childEnvironment = childEnvironment
            ?? throw new ArgumentNullException(nameof(childEnvironment));
    }

    /// <summary>
    /// 测试注入点：以假 helper 路径与握手超时替代 <c>longe-spawn-group</c>，
    /// 让启动握手失败路径（超时不写、写错误记录、不写直接退出）可被稳定复现。
    /// 缺省行为与无注入完全一致——两个值都为 null 时走生产路径。
    /// </summary>
    internal LocalSubprocessRuntime(
        string? spawnGroupHelperOverride = null,
        int? handshakeTimeoutMs = null,
        string? spillDirectoryOverride = null,
        Action<Exception, string>? spillFailureReporter = null)
        : this(HttpEgressPolicy.SharedDefault.ChildEnvironment)
    {
        _spawnGroupHelperOverride = spawnGroupHelperOverride;
        _handshakeTimeoutMs = handshakeTimeoutMs;
        _spillDirectoryOverride = spillDirectoryOverride;
        _spillFailureReporter = spillFailureReporter;
    }

    private readonly string? _spawnGroupHelperOverride;
    private readonly int? _handshakeTimeoutMs;
    private readonly string? _spillDirectoryOverride;
    private readonly Action<Exception, string>? _spillFailureReporter;

    /// <inheritdoc />
    public ValueTask<string> ResolveExecutableAsync(
        string command,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        cancellation.ThrowIfCancellationRequested();
        // upstream：仅 POSIX 把 '/' 视为相对路径证据；'\\' 只在 Windows 上是分隔符。
        if (!Path.IsPathRooted(command)
            && (command.Contains('/', StringComparison.Ordinal)
                || (OperatingSystem.IsWindows() && command.Contains('\\', StringComparison.Ordinal))))
        {
            throw new SubprocessSpawnException(
                $"subprocess-local: command {JsonSerializer.Serialize(command)} is a relative path; use an absolute path or a bare PATH name");
        }

        var env = EnvironmentScrub.ChildEnv(
            environment,
            HttpChildTrustTier.TrustedHost,
            _childEnvironment);
        foreach (var candidate in Candidates(command, env))
        {
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(candidate) && IsExecutable(candidate))
            {
                return ValueTask.FromResult(Path.GetFullPath(candidate));
            }
        }

        throw new SubprocessExecutableNotFoundException(
            Path.IsPathRooted(command)
                ? $"subprocess-local: command {JsonSerializer.Serialize(command)} is not an executable file"
                : $"subprocess-local: command {JsonSerializer.Serialize(command)} was not found on PATH",
            command);
    }

    /// <inheritdoc />
    public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        spec.Cancellation.ThrowIfCancellationRequested();
        // 先验覆盖，再产生任何副作用（startup socket、进程）：不支持的 envelope
        // 只能得到拒绝，得不到未设防的进程。
        EnvelopeSupport.RequireCoverage(spec.Envelope, "local");
        if (!Directory.Exists(spec.Cwd))
        {
            throw new SubprocessSpawnException($"working directory does not exist: {spec.Cwd}");
        }

        // 通道坐标由 provider 独占下发；调用方自带同名变量（含 tombstone）一律
        // 拒绝，而不是静默覆盖——坐标错乱会让载荷连上错误的通道或无声降级。
        RejectReservedEnvironment(spec);

        DirectoryInfo? startupDirectory = null;
        string? startupSocketPath = null;
        Socket? startupListener = null;
        var start = new ProcessStartInfo
        {
            FileName = spec.Argv[0],
            WorkingDirectory = spec.Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = spec.Stdio.Stdout is not SubprocessOutputMode.InheritMode,
            RedirectStandardError = spec.Stdio.Stderr is not SubprocessOutputMode.InheritMode,
        };

        var spawnGateTaken = false;
        var firstArgument = 1;
        if (!OperatingSystem.IsWindows())
        {
            start.FileName = _spawnGroupHelperOverride ?? UnixSpawnGroupHelper();
            try
            {
                startupListener = CreateUnixStartupListener(
                    out startupDirectory,
                    out startupSocketPath);
            }
            catch (Exception ex)
            {
                throw new SubprocessSpawnException(
                    $"failed to prepare native process-group helper: {ex.Message}",
                    ex);
            }

            start.ArgumentList.Add(startupSocketPath);
            firstArgument = 0;
        }

        for (var index = firstArgument; index < spec.Argv.Count; index++)
        {
            start.ArgumentList.Add(spec.Argv[index]);
        }

        start.Environment.Clear();
        foreach (var (key, value) in EnvironmentScrub.ChildEnv(
            spec.Environment,
            spec.EnvironmentTrust,
            _childEnvironment,
            spec.InheritScrubbedEnvironment))
        {
            start.Environment[key] = value;
        }

        // ambient 继承可能把宿主自身的通道坐标（如受控 worker 继承到的标记）
        // 带进子环境；协议变量先统一剥离，再由 provider 按需重新下发。
        foreach (var reserved in ReservedEnvironmentNames)
        {
            start.Environment.Remove(reserved);
        }

        // Unix envelope 经 helper 环境变量下发；helper 在子进程 exec 之前
        // setrlimit 并移除该变量，载荷环境永远看不到它。
        if (!OperatingSystem.IsWindows() && spec.Envelope is { IsEmpty: false } envelope)
        {
            start.Environment[SpawnLimitsVariable] = EncodeEnvelope(envelope);
        }

        Process? process = null;
        StreamReader? supervisorChannel = null;
        Stream? payloadControl = null;
        var payloadControlFd = -1;
        WindowsJobAssignment? job = null;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                // socketpair 的 childFd 非 CLOEXEC，必须从端点创建到 host close
                // 全程持有进程级闸，避免其他 runtime 的 Process.Start 继承它。
                Monitor.Enter(_spawnGate);
                spawnGateTaken = true;
            }

            var handshakeStarted = Stopwatch.GetTimestamp();
            if (spec.Stdio.Control is SubprocessControlMode.PipeMode)
            {
                // 通道建立必须早于 Process.Start：POSIX 的 socketpair 子端靠
                // fork 继承进 helper，Windows 的命名管道必须先于载荷回连开始监听。
                payloadControl = OperatingSystem.IsWindows()
                    ? CreateWindowsControlChannel(start)
                    : CreatePosixControlChannel(start, out payloadControlFd);
            }

            process = Process.Start(start)
                ?? throw new SubprocessSpawnException($"failed to start {spec.Argv[0]}");
            if (startupListener is not null)
            {
                supervisorChannel = ValidateUnixStartup(
                    startupListener,
                    process,
                    spec.Argv[0],
                    handshakeStarted,
                    _handshakeTimeoutMs ?? DefaultStartupHandshakeTimeoutMs,
                    spec.Cancellation);
            }

            // Windows envelope：Job Object 在 Spawn 返回前完成 assign；载荷只能
            // 经 host 之后的帧到达，因此 ceiling 一定先于 payload 打开/编译落地。
            if (OperatingSystem.IsWindows() && spec.Envelope is { IsEmpty: false } windowsEnvelope)
            {
                job = WindowsJobObject.Assign(process, windowsEnvelope);
            }
        }
        catch (OperationCanceledException) when (spec.Cancellation.IsCancellationRequested)
        {
            // 握手窗口内的取消（#536）走调用方取消语义：不经 spawn-failure 包装。
            job?.Dispose();
            supervisorChannel?.Dispose();
            payloadControl?.Dispose();
            StopFailedStart(process);
            throw;
        }
        catch (Exception ex) when (ex is not SubprocessSpawnException)
        {
            job?.Dispose();
            supervisorChannel?.Dispose();
            payloadControl?.Dispose();
            StopFailedStart(process);
            throw new SubprocessSpawnException($"failed to start {spec.Argv[0]}: {ex.Message}", ex);
        }
        catch
        {
            job?.Dispose();
            supervisorChannel?.Dispose();
            payloadControl?.Dispose();
            StopFailedStart(process);
            throw;
        }
        finally
        {
            startupListener?.Dispose();
            if (payloadControlFd >= 0)
            {
                // fork 已把子端描述符复制给 helper；host 副本即刻关闭，fd 7 的
                // EOF 只由 command 与 host 两端决定。close 之后再释放 spawn
                // 区域串行化：非 CLOEXEC 子端存活期间不接受任何并发 spawn。
                close(payloadControlFd);
            }

            if (spawnGateTaken)
            {
                Monitor.Exit(_spawnGate);
            }

            CleanupUnixStartupSocket(startupDirectory, startupSocketPath);
        }

        var handle = new LocalHandle(
            this, process, spec, Interlocked.Increment(ref _nextOwnershipId), supervisorChannel, payloadControl, job);
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                handle.Start();
                handle.Terminate();
                throw new ObjectDisposedException(nameof(LocalSubprocessRuntime));
            }

            _live.Add(handle);
        }

        try
        {
            Report(new ProcessOwnershipObservation(
                handle.OwnershipId,
                handle.ProcessId,
                ProcessOwnershipObservationKind.Spawned));
            handle.MarkOwnershipReported();
        }
        catch
        {
            handle.Start();
            handle.Terminate();
            throw;
        }

        handle.Start();
        return handle;
    }

    /// <inheritdoc />
    public IDisposable Observe(Action<ProcessOwnershipObservation> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_gate)
        {
            _ownershipObservers.Add(observer);
        }

        return new ObservationSubscription(this, observer);
    }

    /// <inheritdoc />
    public void Report(ProcessOwnershipObservation observation)
    {
        Action<ProcessOwnershipObservation>[] observers;
        lock (_gate)
        {
            observers = _ownershipObservers.ToArray();
        }

        foreach (var observer in observers)
        {
            observer(observation);
        }
    }

    /// <summary>Terminates every owned tree and waits for quiescence.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        LocalHandle[] live;
        lock (_gate)
        {
            live = _live.ToArray();
        }

        var failures = new List<Exception>();
        foreach (var handle in live)
        {
            try
            {
                handle.Terminate();
                await handle.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
            finally
            {
                // 兜底关闭仍存活 handle 的载荷通道；正常路径下 consumer 早已自行关闭，
                // 重复 Dispose 是幂等的。
                handle.Control?.Dispose();
            }
        }

        lock (_gate)
        {
            _live.Clear();
        }

        Report(new ProcessOwnershipObservation(0, 0, ProcessOwnershipObservationKind.ProviderDisposed));

        if (failures.Count == 1)
        {
            throw new SubprocessTeardownException("local subprocess teardown failed", failures[0]);
        }

        if (failures.Count > 1)
        {
            throw new SubprocessTeardownException(
                "local subprocess teardown failed",
                new AggregateException(failures));
        }
    }

    internal void Forget(LocalHandle handle)
    {
        lock (_gate)
        {
            _live.Remove(handle);
        }
    }

    private void StopObserving(Action<ProcessOwnershipObservation> observer)
    {
        lock (_gate)
        {
            _ownershipObservers.Remove(observer);
        }
    }

    /// <summary>upstream <c>access(candidate, X_OK)</c>：POSIX 按任一执行位判定，Windows 无执行位语义。</summary>
    private static bool IsExecutable(string candidate)
        => OperatingSystem.IsWindows()
            || (File.GetUnixFileMode(candidate)
                & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    // upstream executableCandidates：PATH 缺省退化为单条 cwd 候选（split('') → ['']），
    // 相对 PATH 目录相对 process.cwd() 解析；PATHEXT 只在 command 无扩展名时展开。
    private static IEnumerable<string> Candidates(string command, IReadOnlyDictionary<string, string> environment)
    {
        if (Path.IsPathRooted(command))
        {
            yield return command;
            yield break;
        }

        var path = EnvironmentValue(environment, "PATH") ?? "";
        var extensions = OperatingSystem.IsWindows() && Path.GetExtension(command).Length == 0
            ? (EnvironmentValue(environment, "PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';')
            : [""];
        var cwd = Directory.GetCurrentDirectory();
        foreach (var directory in path.Split(Path.PathSeparator))
        {
            foreach (var extension in extensions)
            {
                yield return Path.GetFullPath(Path.Combine(cwd, directory, command + extension));
            }
        }
    }

    /// <summary>Reads PATH/PATHEXT with Windows case-insensitive key semantics
    /// (upstream <c>environmentValue</c>); other platforms match exactly.</summary>
    private static string? EnvironmentValue(IReadOnlyDictionary<string, string> environment, string name)
    {
        if (environment.TryGetValue(name, out var exact) || !OperatingSystem.IsWindows())
        {
            return exact;
        }

        return environment
            .FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            .Value;
    }

    /// <summary>helper 环境变量名：分号分隔的 <c>name=value</c> rlimit 清单。</summary>
    internal const string SpawnLimitsVariable = "LONGE_SPAWN_LIMITS";

    /// <summary>
    /// kill(2) seam for group settlement: signal delivery and existence probes both
    /// route through it so tests can reproduce delivery failures a real group
    /// produces only transiently (e.g. EPERM while only zombie members remain).
    /// Process-level static is correct here because the syscall table itself is
    /// process-global; this field carries no authoritative state.
    /// </summary>
    internal static Func<int, int, int> KillSyscall = KillNative;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillNative(int pid, int sig);

    /// <summary>把 envelope 编码成 helper 的 <c>LONGE_SPAWN_LIMITS</c> 值。</summary>
    internal static string EncodeEnvelope(ProcessResourceEnvelope envelope)
    {
        var builder = new StringBuilder();
        void Append(string name, long? value)
        {
            if (value is { } v)
            {
                if (builder.Length > 0)
                {
                    builder.Append(';');
                }

                builder.Append(name).Append('=').Append(v);
            }
        }

        Append("cpu", envelope.MaxCpuTimeSeconds);
        Append("as", envelope.MaxAddressSpaceBytes);
        Append("nofile", envelope.MaxFileDescriptors);
        Append("nproc", envelope.MaxProcesses);
        Append("core", envelope.MaxCoreFileBytes);
        return builder.ToString();
    }

    /// <summary>helper 环境变量名：已打开的载荷控制描述符编号，helper 把它交付到 fd <see cref="SubprocessControl.PosixFd"/>。</summary>
    internal const string SpawnControlFdVariable = "LONGE_SPAWN_CONTROL_FD";

    /// <summary>provider 独占的协议环境变量：调用方自带一律拒绝，ambient 继承先剥离再按需重发。</summary>
    private static readonly string[] ReservedEnvironmentNames =
    [
        SpawnLimitsVariable,
        SpawnControlFdVariable,
        SubprocessControl.MarkerVariable,
        SubprocessControl.PipeNameVariable,
        SubprocessControl.TokenVariable,
    ];

    private static void RejectReservedEnvironment(SubprocessSpawnSpec spec)
    {
        if (spec.Environment is null)
        {
            return;
        }

        foreach (var key in spec.Environment.Keys)
        {
            foreach (var reserved in ReservedEnvironmentNames)
            {
                if (string.Equals(key, reserved, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SubprocessSpawnException(
                        $"environment variable {key} is reserved by the subprocess spawn protocol");
                }
            }
        }
    }

    internal static bool PeerClosedDataStdin(IOException error)
        => OperatingSystem.IsWindows()
            ? (error.HResult & 0xffff) is 109 or 232 // ERROR_BROKEN_PIPE / ERROR_NO_DATA
            : error.InnerException is SocketException { NativeErrorCode: 32 }; // POSIX EPIPE

    private const int PosixAfUnix = 1;
    private const int PosixSockStream = 1;
    private const int FcntlSetFd = 2;
    private const int FdCloexec = 1;

    [DllImport("libc", SetLastError = true)]
    private static extern int socketpair(int domain, int type, int protocol, int[] fds);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int command, int value);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    /// <summary>
    /// 建立 POSIX 载荷通道：socketpair 的 child 端刻意保持非 CLOEXEC，经 fork
    /// 进入 helper 后由它 dup2 到 fd <see cref="SubprocessControl.PosixFd"/>；
    /// host 端立刻 CLOEXEC，保证通道 EOF 只由 command 与 host 两端决定。
    /// </summary>
    private static Stream CreatePosixControlChannel(ProcessStartInfo start, out int childFd)
    {
        var fds = new int[2];
        if (socketpair(PosixAfUnix, PosixSockStream, 0, fds) != 0)
        {
            throw new SubprocessSpawnException(
                "failed to create the subprocess control channel",
                new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        }

        var hostFd = fds[0];
        childFd = fds[1];
        try
        {
            if (fcntl(hostFd, FcntlSetFd, FdCloexec) != 0)
            {
                throw new SubprocessSpawnException(
                    "failed to seal the subprocess control channel",
                    new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
            }

            start.Environment[SubprocessControl.MarkerVariable] = SubprocessControl.MarkerValuePipe;
            start.Environment[SpawnControlFdVariable] = childFd.ToString();
            var socket = new Socket(new SafeSocketHandle((IntPtr)hostFd, ownsHandle: true));
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            // childFd 已由 out 参数交给 Spawn 的 finally 统一 close，这里只回收
            // hostFd——重复 close 一个已归还的编号会命中期间被复用的无关 fd。
            close(hostFd);
            throw;
        }
    }

    /// <summary>
    /// 建立 Windows 载荷通道：单实例命名管道（默认 DACL 的写/连权限本就只授给
    /// creator owner 与 SYSTEM/Administrators，同 euid 属同一 authority；其他用户
    /// 的只读连接过不了令牌校验，最坏是把本次 spawn fail-closed 成 DoS）。载荷凭
    /// <see cref="SubprocessControl.PipeNameVariable"/> 回连后先写入
    /// <see cref="SubprocessControl.TokenVariable"/> 令牌完成按 spawn 的归属校验；
    /// 校验在校验壳首次 I/O 时惰性发生，spawn 不阻塞在载荷启动时序上。
    /// </summary>
    private static Stream CreateWindowsControlChannel(ProcessStartInfo start)
    {
        var pipeName = $"longe-ctl-{Guid.NewGuid():N}";
        var token = Convert.ToHexString(
            RandomNumberGenerator.GetBytes(SubprocessControl.TokenBytes / 2));
        var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        try
        {
            start.Environment[SubprocessControl.MarkerVariable] = SubprocessControl.MarkerValuePipe;
            start.Environment[SubprocessControl.PipeNameVariable] = pipeName;
            start.Environment[SubprocessControl.TokenVariable] = token;
            return new WindowsControlPipeStream(pipe, Encoding.ASCII.GetBytes(token));
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>测试注入点：暴露进程级 spawn 串行化闸，验证并发 <c>Process.Start</c> 窗口被关闭。</summary>
    internal static object SpawnGate => _spawnGate;

    private static string UnixSpawnGroupHelper()
    {
        var helper = Path.Combine(
            Path.GetDirectoryName(typeof(LocalSubprocessRuntime).Assembly.Location)
                ?? AppContext.BaseDirectory,
            "longe-spawn-group");
        if (!File.Exists(helper))
        {
            throw new SubprocessSpawnException($"native process-group helper is missing: {helper}");
        }

        return helper;
    }

    /// <summary>
    /// Completes the native helper handshake and returns the supervisor channel
    /// reader. The supervisor keeps this channel open after the startup record:
    /// it later delivers the command's exit record over the same connection, and
    /// the host releases the group identity fence by disposing the reader
    /// (socket EOF). This channel is host↔supervisor only — the payload control
    /// channel (<see cref="ISubprocessHandle.Control"/>) is a separate wire.
    /// </summary>
    private static StreamReader ValidateUnixStartup(
        Socket listener,
        Process process,
        string command,
        long started,
        int handshakeTimeoutMs,
        CancellationToken cancellation)
    {
        Socket connection = AcceptUnixStartupConnection(
            listener, process, command, started, handshakeTimeoutMs, cancellation);
        var reader = new StreamReader(
            new NetworkStream(connection, ownsSocket: true),
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 128);
        string? record = ReadStartupRecord(reader, process, command, started, handshakeTimeoutMs, cancellation);

        if (record == "ok")
        {
            return reader;
        }

        reader.Dispose();
        if (record is null)
        {
            throw new SubprocessSpawnException(
                $"native process-group helper exited before starting {command}");
        }

        var failure = record.Trim();
        var separator = failure.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0
            || !int.TryParse(failure.AsSpan(separator + 1), out var errorNumber))
        {
            throw new SubprocessSpawnException(
                $"native process-group helper returned an invalid startup record: {failure}");
        }

        var stage = failure[..separator];
        var error = new System.ComponentModel.Win32Exception(errorNumber);
        throw new SubprocessSpawnException(
            stage == "exec"
                ? $"failed to start {command}: {error.Message}"
                : $"native process-group helper failed during {stage}: {error.Message}",
            error);
    }

    /// <summary>
    /// 读 helper 的首行启动记录。该读没有独立预算（#536）：accept 之后的剩余握手
    /// 时间与 <paramref name="cancellation"/> 链成一个源交给 socket read——helper
    /// 在 exec 握手里停滞不退出时，截止时间以取消形式中断读；调用方取消的
    /// <see cref="OperationCanceledException"/> 原样上抛走取消语义，超时则落成
    /// spawn failure，两种路径都由 Spawn 的 catch fail-closed 回收进程。
    /// </summary>
    private static string? ReadStartupRecord(
        StreamReader reader,
        Process process,
        string command,
        long started,
        int handshakeTimeoutMs,
        CancellationToken cancellation)
    {
        var remaining = handshakeTimeoutMs
            - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // 复用批次：helper 先写失败阶段再退出时，旧实现在读之前看到 HasExited 就报「exited before」，
        // 已缓冲的阶段记录被丢掉（EnvelopeTests 的 rlimit 用例单独运行 30 次失败 8 次）。
        // 已退出也照常读：没写记录就退出时读到 EOF 返回 null，调用方仍报「exited before」。
        if (remaining <= 0)
        {
            reader.Dispose();
            throw new SubprocessSpawnException(
                $"native process-group helper timed out before starting {command}");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(remaining);
        try
        {
            // ReadLineAsync(cancellation) 经 NetworkStream 落到 socket 层取消：
            // 等待中的 read 被中断，不会悬挂在 helper 的内部阻塞里。
            return reader.ReadLineAsync(deadline.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
            when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            reader.Dispose();
            throw new SubprocessSpawnException(
                $"native process-group helper timed out before starting {command}");
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private static Socket AcceptUnixStartupConnection(
        Socket listener,
        Process process,
        string command,
        long started,
        int handshakeTimeoutMs,
        CancellationToken cancellation)
    {
        while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < handshakeTimeoutMs)
        {
            cancellation.ThrowIfCancellationRequested();
            if (listener.Poll(10_000, SelectMode.SelectRead))
            {
                return listener.Accept();
            }

            if (process.HasExited)
            {
                throw new SubprocessSpawnException(
                    $"native process-group helper exited before starting {command}");
            }
        }

        throw new SubprocessSpawnException(
            $"native process-group helper timed out before starting {command}");
    }

    private static Socket CreateUnixStartupListener(
        out DirectoryInfo directory,
        out string socketPath)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Unix startup sockets are not available on Windows");
        }

        // 握手目录集中放进稳定前缀 <TMPDIR>/longe-spawn/：seatbelt profile 按该前缀
        // 放行 unix-socket bind/connect，不再需要放通整个系统临时根（v0.24 收窄）。
        var parent = Path.Combine(Path.GetTempPath(), "longe-spawn");
        Directory.CreateDirectory(parent);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                parent,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var createdDirectory = Directory.CreateDirectory(
            Path.Combine(parent, Path.GetRandomFileName()));
        var createdSocketPath = Path.Combine(createdDirectory.FullName, "startup.sock");
        Socket? listener = null;
        try
        {
            File.SetUnixFileMode(
                createdDirectory.FullName,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            listener = new Socket(
                AddressFamily.Unix,
                SocketType.Stream,
                ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(createdSocketPath));
            listener.Listen(1);
            directory = createdDirectory;
            socketPath = createdSocketPath;
            return listener;
        }
        catch
        {
            listener?.Dispose();
            CleanupUnixStartupSocket(createdDirectory, createdSocketPath);
            throw;
        }
    }

    private static void StopFailedStart(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
        finally
        {
            process.Dispose();
        }
    }

    private static void CleanupUnixStartupSocket(DirectoryInfo? directory, string? socketPath)
    {
        try
        {
            if (socketPath is not null)
            {
                File.Delete(socketPath);
            }

            directory?.Delete();
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal sealed class LocalHandle : ISubprocessHandle
    {
        private const int KillJoinTimeoutMs = 5000;
        private const int NoSuchProcessError = 3;
        private const int PermissionDeniedError = 1;
        private const int SigKill = 9;
        private const int SigTerm = 15;

        private readonly LocalSubprocessRuntime _owner;
        private readonly Process _process;
        private readonly SubprocessSpawnSpec _spec;
        private readonly TaskCompletionSource<SubprocessOutcome> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _drainCancellation = new();
        private readonly object _terminationGate = new();
        private readonly TaskCompletionSource<Task> _escalationStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task[]? _drainPumps;
        private readonly OutputCollector? _stdout;
        private readonly OutputCollector? _stderr;
        private readonly StreamReader? _supervisorChannel;
        private readonly WindowsJobAssignment? _job;
        private int _terminated;
        private bool _closing;
        private int _ownershipReported;
        private CancellationTokenRegistration _cancel;

        public LocalHandle(
            LocalSubprocessRuntime owner,
            Process process,
            SubprocessSpawnSpec spec,
            long ownershipId,
            StreamReader? supervisorChannel,
            Stream? payloadControl,
            WindowsJobAssignment? job)
        {
            _owner = owner;
            _process = process;
            _spec = spec;
            _supervisorChannel = supervisorChannel;
            Control = payloadControl;
            _job = job;
            ProcessId = process.Id;
            OwnershipId = ownershipId;
            if (spec.Stdio.Stdout is SubprocessOutputMode.CollectMode collectOut)
            {
                _stdout = new OutputCollector(
                    collectOut.Limits.MaxBytes,
                    collectOut.Limits.SpillMaxBytes,
                    "stdout",
                    owner._spillDirectoryOverride,
                    owner._spillFailureReporter);
            }

            if (spec.Stdio.Stderr is SubprocessOutputMode.CollectMode collectErr)
            {
                _stderr = new OutputCollector(
                    collectErr.Limits.MaxBytes,
                    collectErr.Limits.SpillMaxBytes,
                    "stderr",
                    owner._spillDirectoryOverride,
                    owner._spillFailureReporter);
            }

            StandardInput = spec.Stdio.Stdin is SubprocessStdinMode.PipeMode ? process.StandardInput.BaseStream : null;
            StandardOutput = spec.Stdio.Stdout is SubprocessOutputMode.PipeMode ? process.StandardOutput.BaseStream : null;
            StandardError = spec.Stdio.Stderr is SubprocessOutputMode.PipeMode ? process.StandardError.BaseStream : null;
            CollectedStdout = _stdout;
            CollectedStderr = _stderr;
            Done = _done.Task;
        }

        public int ProcessId { get; }
        public long OwnershipId { get; }
        public Stream? StandardInput { get; }
        public Stream? StandardOutput { get; }
        public Stream? StandardError { get; }
        public Stream? Control { get; }
        public ISubprocessOutputReader? CollectedStdout { get; }
        public ISubprocessOutputReader? CollectedStderr { get; }
        public Task<SubprocessOutcome> Done { get; }

        public void Start()
        {
            _cancel = _spec.Cancellation.Register(Terminate);
            _ = DriveAsync();
        }

        public void MarkOwnershipReported()
        {
            Volatile.Write(ref _ownershipReported, 1);
        }

        public void Terminate()
        {
            bool lateJoin;
            lock (_terminationGate)
            {
                if (_terminated != 0)
                {
                    return;
                }

                _terminated = 1;
                // 收尾已经越过 escalation join 点时，这次 terminate 仍必须落地：
                // root 退出不等于进程组清空——后代可以持有管道与 fd 7 继续活着，
                // pgid 在最后一个成员退出前不会被回收，kill(-pgid) 依然精确命中本组；
                // 但若此时 kill(-pgid, 0) 已返回 ESRCH（GroupProbe.Empty），则直接跳过真实信号投递。
                lateJoin = _closing;
            }

            // 终止认领升级之前不能先掐读泵：主命令退出后仍可能有同组后代持有
            // 输出管道，它们在 TERM 中冲刷的末段属于原任务（#1401 06.16）。
            // 升级清空进程组会让所有写端关闭，读泵据 EOF 自行结束；只有组
            // 未能清空（升级失败）或既有 join 预算用尽时才取消读泵。
            var escalation = EscalateAsync(lateJoin);
            _escalationStarted.TrySetResult(escalation);
            _ = SettleDrainsAsync(escalation);

            if (lateJoin)
            {
                _ = ObserveLateEscalationAsync();
            }
        }

        /// <summary>
        /// 终止上的读泵收束：先等升级把进程组清空，再在既有 join 预算内让读泵
        /// 读到 EOF 并交付已经冲刷的末段；升级失败或预算用尽时取消读泵，
        /// 句柄不会被残余（或已逃出组）的写端无限挂住。
        /// </summary>
        private async Task SettleDrainsAsync(Task escalation)
        {
            var emptied = false;
            try
            {
                await escalation.ConfigureAwait(false);
                emptied = true;
            }
            catch
            {
                // 组仍被占用：升级失败已经作为收尾的 domain 失败上报。
            }

            if (emptied && Volatile.Read(ref _drainPumps) is { Length: > 0 } pumps)
            {
                try
                {
                    await Task.WhenAll(pumps)
                        .WaitAsync(TimeSpan.FromMilliseconds(KillJoinTimeoutMs))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // 读泵故障与预算用尽都只意味着“不再等待”：DriveAsync 仍然
                    // 拥有读泵结果与收尾错误的归属。
                }
            }

            try
            {
                _drainCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The process already completed and disposed its drain source.
            }
        }

        /// <summary>
        /// DriveAsync 收尾之后才到达的 terminate 没有 join 方：escalation 的信号照常发出，
        /// 结果（含 teardown 失败）在此落定，不留下悬空 fault。
        /// </summary>
        private async Task ObserveLateEscalationAsync()
        {
            try
            {
                await (await _escalationStarted.Task.ConfigureAwait(false))
                    .ConfigureAwait(false);
            }
            catch
            {
                // 迟到 terminate 的 escalation 结果没有可归属的调用方。
            }
        }

        public async ValueTask<bool> WaitForExitAsync(CancellationToken cancellation = default)
        {
            try
            {
                await Done.WaitAsync(cancellation).ConfigureAwait(false);
                // Done 落定后才到达的 Terminate 仍会启动 escalation（后代可能独占
                // 进程组继续活着）；等"exit"就是等进程树真正静止，已启动的 escalation
                // 一并 join。_terminated 置位后 TrySetResult 在同一同步调用内落地，
                // 因此这里的 outer await 不会悬挂。
                if (Volatile.Read(ref _terminated) != 0)
                {
                    var escalation = await _escalationStarted.Task
                        .WaitAsync(cancellation)
                        .ConfigureAwait(false);
                    await escalation.WaitAsync(cancellation).ConfigureAwait(false);
                }

                return true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return false;
            }
        }

        private async Task DriveAsync()
        {
            SubprocessOutcome? outcome = null;
            Exception? failure = null;
            try
            {
                var drains = new List<Task>();
                Task? stdinWrite = null;
                if (_spec.Stdio.Stdin is SubprocessStdinMode.DataMode data)
                {
                    stdinWrite = WriteStdinAsync(data.Payload);
                }
                else if (_spec.Stdio.Stdin is SubprocessStdinMode.IgnoreMode && _process.StartInfo.RedirectStandardInput)
                {
                    _process.StandardInput.Close();
                }

                if (_stdout is not null)
                {
                    drains.Add(DrainAsync(
                        _process.StandardOutput.BaseStream, _stdout, _drainCancellation.Token));
                }

                if (_stderr is not null)
                {
                    drains.Add(DrainAsync(
                        _process.StandardError.BaseStream, _stderr, _drainCancellation.Token));
                }

                if (drains.Count > 0)
                {
                    // 终止侧要等这两个读泵把已冲刷的末段读完（SettleDrainsAsync）。
                    Volatile.Write(ref _drainPumps, [.. drains]);
                }

                int? code;
                int? signal = null;
                if (_supervisorChannel is not null)
                {
                    // The native supervisor keeps holding the group identity fence
                    // after the command exits; the command's exit arrives over the
                    // supervisor channel instead of via the supervisor's own exit.
                    (code, signal) = await ReadExitCodeAsync().ConfigureAwait(false);
                }
                else
                {
                    await _process.WaitForExitAsync().ConfigureAwait(false);
                    code = _process.HasExited ? _process.ExitCode : (int?)null;
                }

                if (stdinWrite is not null)
                {
                    try { await stdinWrite.ConfigureAwait(false); }
                    catch (IOException error) when ((code is not null || signal is not null) && PeerClosedDataStdin(error))
                    {
                        // 已拿到权威子进程终态：合法程序可以忽略输入提前退出。只忽略 stdin 的
                        // EPIPE/ERROR_BROKEN_PIPE；stdout/stderr 或其它 I/O 失败仍向上失败。
                    }
                }

                if (drains.Count > 0)
                {
                    try
                    {
                        await Task.WhenAll(drains).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_drainCancellation.IsCancellationRequested)
                    {
                        // 终止路径在升级之后才取消读泵：组未能清空（残余或逃出
                        // 进程组的写端）时不再等待，否则上层 KillAsync 会被拖到超时。
                    }
                }

                outcome = new SubprocessOutcome(code, signal);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // 收尾逐步 best-effort 执行（#539）：escalation 抛出只提升为 primary
            // 失败，不得截断后续清理——通道、收集器、取消源、supervisor join 与 job
            // 释放各自兜底；清理失败附着到 primary domain error 之后上抛。
            List<Exception>? cleanupFailures = null;
            void NoteCleanupFailure(Exception ex)
            {
                (cleanupFailures ??= []).Add(ex);
            }

            try
            {
                await _cancel.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                NoteCleanupFailure(ex);
            }

            try
            {
                await JoinEscalationAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // escalation 是收尾的 domain 失败：清理之前先行捕获，保持其
                // primary 位置；其后的清理失败附着其下。
                failure ??= ex;
            }

            var supervised = _supervisorChannel is not null;
            try
            {
                _supervisorChannel?.Dispose();
            }
            catch (Exception ex)
            {
                NoteCleanupFailure(ex);
            }

            // Control 不在这里释放：ISubprocessHandle.Control 约定 consumer 持有
            // close 语义，command 退出只关闭它的那一端，host 侧缓冲区里可能还有
            // 尚未读取的尾帧（如 terminal）；由 consumer 收尾，provider DisposeAsync
            // 只对仍存活的 handle 兜底关闭。
            try
            {
                _stdout?.Dispose();
            }
            catch (Exception ex)
            {
                NoteCleanupFailure(ex);
            }

            try
            {
                _stderr?.Dispose();
            }
            catch (Exception ex)
            {
                NoteCleanupFailure(ex);
            }

            try
            {
                _drainCancellation.Dispose();
            }
            catch (Exception ex)
            {
                NoteCleanupFailure(ex);
            }

            if (supervised)
            {
                try
                {
                    // Disposing the control channel released the supervisor only
                    // after termination admission closed; join it so the fence PID
                    // is reaped before the handle reports closed.
                    await _process.WaitForExitAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    NoteCleanupFailure(ex);
                }
            }

            // Windows envelope 的句柄在最后关闭：KILL_ON_JOB_CLOSE 此时兜底
            // 清掉 job 内仍存活的后代，exact tree 才真正 settled。
            try
            {
                _job?.Dispose();
            }
            catch (Exception ex)
            {
                NoteCleanupFailure(ex);
            }

            try
            {
                if (Volatile.Read(ref _ownershipReported) != 0)
                {
                    _owner.Report(new ProcessOwnershipObservation(
                        OwnershipId,
                        ProcessId,
                        ProcessOwnershipObservationKind.Closed));
                }
            }
            catch (Exception ex)
            {
                NoteCleanupFailure(ex);
            }
            finally
            {
                _owner.Forget(this);
                _process.Dispose();
            }

            if (failure is not null && cleanupFailures is { Count: > 0 } cleanup)
            {
                // rollback/cleanup 失败只能附着到 primary domain error（基建纪律）：
                // 单条直接取 inner，多条聚合。escalation 抛错时它仍是 thrown error。
                var attached = cleanup.Count == 1
                    ? cleanup[0]
                    : new AggregateException(cleanup);
                failure = failure.InnerException is null
                    ? new SubprocessTeardownException(failure.Message, attached)
                    : new AggregateException(failure, attached);
            }
            else if (failure is null && cleanupFailures is { Count: > 0 } onlyCleanup)
            {
                failure = onlyCleanup.Count == 1
                    ? onlyCleanup[0]
                    : new AggregateException(onlyCleanup);
            }

            if (failure is not null)
            {
                _done.TrySetException(failure);
            }
            else
            {
                _done.TrySetResult(outcome!);
            }
        }

        private async Task<(int? ExitCode, int? Signal)> ReadExitCodeAsync()
        {
            var record = await _supervisorChannel!.ReadLineAsync().ConfigureAwait(false);
            if (record is null)
            {
                // The supervisor died before reporting (group termination path):
                // on POSIX our own group SIGTERM is that death, so the signal is
                // known — upstream reports 'SIGTERM' on the same kill path.
                if (_terminated != 0 && !OperatingSystem.IsWindows())
                {
                    return (null, SigTerm);
                }

                // Any other early EOF is provider-side loss: the command's real
                // exit fact is gone, so settle as a teardown failure (#537)
                // rather than a completed (null, null) outcome.
                throw new SubprocessTeardownException(
                    "native process-group helper closed the supervisor channel before reporting the exit record");
            }

            if (record.StartsWith("exit:", StringComparison.Ordinal)
                && int.TryParse(record.AsSpan(5), out var exitCode))
            {
                return (exitCode, null);
            }

            if (record.StartsWith("sig:", StringComparison.Ordinal)
                && int.TryParse(record.AsSpan(4), out var signal))
            {
                // SubprocessOutcome documents a null exit code for signal deaths.
                return (null, signal);
            }

            throw new SubprocessTeardownException(
                $"native process-group helper returned an invalid exit record: {record}");
        }

        private async Task JoinEscalationAsync()
        {
            Task<Task>? started = null;
            lock (_terminationGate)
            {
                _closing = true;
                if (_terminated != 0)
                {
                    started = _escalationStarted.Task;
                }
            }

            if (started is not null)
            {
                var escalation = await started.ConfigureAwait(false);
                await escalation.ConfigureAwait(false);
            }
        }

        private async Task EscalateAsync(bool lateJoin)
        {
            if (OperatingSystem.IsWindows())
            {
                TryKill(_process, entireProcessTree: true);
                return;
            }

            if (lateJoin && ProbeProcessGroup(ProcessId) == GroupProbe.Empty)
            {
                return;
            }

            // The supervisor never leaves the group it leads, so group delivery is
            // also the direct-PID signal upstream requires: range emptiness via
            // kill(-pgid, 0) ESRCH already proves the direct process is gone.
            _ = SignalProcessGroup(ProcessId, sigterm: true);
            var probe = await WaitForProcessGroupExitAsync(_spec.GraceMs).ConfigureAwait(false);
            if (probe == GroupProbe.Empty)
            {
                return;
            }

            // SIGKILL 只在仍有可信号成员时才有投递对象；Unsignalable（全部成员
            // 都在 exit 路径上，或 pgid 被回收成 foreign-uid 组）下 kill 只会
            // 得到 EPERM，直接进入硬等待。A failed SIGKILL delivery is retained
            // rather than final: the range can still prove empty right after
            // (e.g. the call raced a zombie member), in which case the failure
            // is dropped; it surfaces only if the range stays occupied past the
            // join budget.
            var killFailure = probe == GroupProbe.Live
                ? SignalProcessGroup(ProcessId, sigterm: false)
                : null;
            probe = await WaitForProcessGroupExitAsync(KillJoinTimeoutMs).ConfigureAwait(false);
            if (probe != GroupProbe.Empty)
            {
                throw killFailure
                    ?? new SubprocessTeardownException(
                        probe == GroupProbe.Live
                            ? "local subprocess group survived SIGKILL"
                            : "local subprocess group stayed occupied without a signalable member");
            }
        }

        /// <summary>
        /// 轮询直到组内没有任何成员。返回值是最后一次探测的结果：Empty 表示
        /// 组已消失；Unsignalable（EPERM）表示仍有成员但全部不可信号——成员
        /// 正在 exit 路径上释放资源时尚未清空，按"仍存在"继续等待；Live 表示
        /// 至少一个成员可信号，是真的还没死透。
        /// </summary>
        private async Task<GroupProbe> WaitForProcessGroupExitAsync(int timeoutMs)
        {
            using var timeout = new CancellationTokenSource(timeoutMs);
            try
            {
                while (true)
                {
                    var probe = ProbeProcessGroup(ProcessId);
                    if (probe == GroupProbe.Empty)
                    {
                        return GroupProbe.Empty;
                    }

                    await Task.Delay(10, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return ProbeProcessGroup(ProcessId);
            }
        }

        private enum GroupProbe
        {
            /// <summary>组不存在（ESRCH）：所有成员均已退出并被回收。</summary>
            Empty,

            /// <summary>至少一个成员可被本进程信号：组内还有活着的可负责成员。</summary>
            Live,

            /// <summary>
            /// 成员存在但全部不可信号（EPERM）：刚被杀死、仍在 exit 路径上的成员
            /// 或 pgid 被回收成的 foreign-uid 组都落在这里——"我们能信号的活着的
            /// 成员"恒为零，但前者尚未释放 fd，必须继续等到 ESRCH。
            /// </summary>
            Unsignalable,
        }

        private static GroupProbe ProbeProcessGroup(int groupId)
        {
            if (groupId <= 0)
            {
                return GroupProbe.Empty;
            }

            if (KillSyscall(-groupId, 0) == 0)
            {
                return GroupProbe.Live;
            }

            var error = Marshal.GetLastPInvokeError();
            return error == NoSuchProcessError
                ? GroupProbe.Empty
                : error == PermissionDeniedError
                    ? GroupProbe.Unsignalable
                    : GroupProbe.Live;
        }

        private static void TryKill(Process process, bool entireProcessTree)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree);
                }
            }
            catch (ObjectDisposedException)
            {
                // 迟到的 terminate 可能撞上已释放的 Process 句柄；组信号语义此时无意义。
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        private async Task WriteStdinAsync(string data)
        {
            await _process.StandardInput.WriteAsync(data).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            _process.StandardInput.Close();
        }

        private static async Task DrainAsync(
            Stream source, OutputCollector collector, CancellationToken cancellation)
        {
            var buffer = new byte[4096];
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                collector.Push(buffer.AsSpan(0, read));
            }
        }

        private static SubprocessTeardownException? SignalProcessGroup(int groupId, bool sigterm)
        {
            if (groupId <= 0 || OperatingSystem.IsWindows())
            {
                return null;
            }

            if (KillSyscall(-groupId, sigterm ? SigTerm : SigKill) == 0)
            {
                return null;
            }

            var error = Marshal.GetLastPInvokeError();
            return error == NoSuchProcessError
                ? null
                : new SubprocessTeardownException(
                    $"failed to signal local subprocess group {groupId}",
                    new System.ComponentModel.Win32Exception(error));
        }
    }

    private sealed class ObservationSubscription(
        LocalSubprocessRuntime owner,
        Action<ProcessOwnershipObservation> observer) : IDisposable
    {
        private LocalSubprocessRuntime? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.StopObserving(observer);
        }
    }
}
