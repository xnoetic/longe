using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Longe.Subprocess.Local;

/// <summary>Validated login-shell read settings.</summary>
public sealed record LoginShellConfig
{
    /// <summary>Deadline for each candidate shell, in milliseconds.</summary>
    public required int TimeoutMs { get; init; }
}

/// <summary>One candidate shell that did not produce an environment.</summary>
public sealed record LoginShellFailure(string Shell, string Reason);

/// <summary>Environment for the process and the candidate failures that preceded it.</summary>
public sealed record LoginShellResult(
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<LoginShellFailure> Failures);

/// <summary>
/// Inputs of <see cref="DesktopLoginShellEnvironment.ReadAsync"/> that callers other
/// than tests leave unset.
/// </summary>
public sealed record LoginShellReadOptions
{
    /// <summary>Candidates in trial order; defaults to
    /// <see cref="DesktopLoginShellEnvironment.Candidates"/>.</summary>
    public IReadOnlyList<string>? Shells { get; init; }

    /// <summary>Aborting kills the running candidate's process group and skips
    /// the remaining candidates.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>Override Windows detection (tests).</summary>
    public bool? IsWindows { get; init; }
}

/// <summary>
/// Login-shell environment read for POSIX launches that inherit only the session
/// manager's environment (dsh <c>login-shell-environment.ts</c> @ 5badb150):
/// each candidate runs <c>&lt;shell&gt; -ilc</c> with a NUL-delimited
/// <c>command env -0</c> dump; the first successful shell's variables overlay the
/// inherited environment, skipping probe-session keys and launcher-owned
/// <c>LONGE_*</c> prefixes. Never throws: each failing candidate is recorded and
/// <paramref name="base"/> is returned when all fail. Windows returns
/// <paramref name="base"/> unchanged.
/// </summary>
public static class DesktopLoginShellEnvironment
{
    internal const string Delimiter = "_LONGE_SHELL_ENV_DELIMITER_";

    internal static readonly string Dump =
        $"printf '\\0%s\\0' '{Delimiter}'; command env -0 || exit; printf '\\0%s\\0' '{Delimiter}'; exit";

    private static readonly byte[] Marker = Encoding.UTF8.GetBytes($"\0{Delimiter}\0");

    private static readonly string[] FallbackShells = ["/bin/zsh", "/bin/bash", "/bin/sh"];

    /// <summary>Keep oh-my-zsh update prompts and tmux autostart plugins from
    /// blocking a non-terminal read.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ProbeEnvironment =
        new Dictionary<string, string>
        {
            ["DISABLE_AUTO_UPDATE"] = "true",
            ["ZSH_TMUX_AUTOSTARTED"] = "true",
            ["ZSH_TMUX_AUTOSTART"] = "false",
        };

    /// <summary>Variables that describe the probe shell process rather than the
    /// user's configuration.</summary>
    private static readonly HashSet<string> ShellSessionKeys =
        new(["PWD", "OLDPWD", "SHLVL", "_", .. ProbeEnvironment.Keys], StringComparer.Ordinal);

    /// <summary>Desktop resolves paths such as <c>LONGE_HOME</c> before the read,
    /// so the process keeps the same inherited values.</summary>
    private const string LauncherOwnedPrefix = "LONGE_";

    /// <summary>
    /// Resolve read settings from the process environment.
    /// </summary>
    /// <param name="name">Variable to read; the validation error names it.</param>
    /// <returns>Validated per-candidate deadline;
    /// <paramref name="name"/> defaults to <c>LONGE_DESKTOP_LOGIN_SHELL_TIMEOUT_MS</c>
    /// at 10000.</returns>
    public static LoginShellConfig ResolveConfig(
        IReadOnlyDictionary<string, string?> environment,
        string name = "LONGE_DESKTOP_LOGIN_SHELL_TIMEOUT_MS",
        int fallback = 10_000)
    {
        var raw = environment.TryGetValue(name, out var value) ? value : null;
        var resolved = raw is null ? fallback : double.TryParse(raw, out var parsed) ? parsed : double.NaN;
        if (double.IsNaN(resolved) || resolved % 1 != 0 || resolved < 1_000 || resolved > 2_147_483_647)
        {
            throw new ArgumentException($"{name} must be an integer from 1000 through 2147483647", name);
        }

        return new LoginShellConfig { TimeoutMs = (int)resolved };
    }

    /// <summary>
    /// Candidate shells in order: the account record's login shell (not
    /// <c>$SHELL</c>), then fixed system shells.
    /// </summary>
    /// <returns>Distinct absolute candidates; only the fixed shells when the
    /// account record is unreadable or empty.</returns>
    public static IReadOnlyList<string> Candidates()
    {
        var candidates = new List<string>(4);
        var account = PosixUserInfo.UserShell();
        if (!string.IsNullOrEmpty(account))
        {
            candidates.Add(account);
        }

        foreach (var shell in FallbackShells)
        {
            if (!candidates.Contains(shell, StringComparer.Ordinal))
            {
                candidates.Add(shell);
            }
        }

        return candidates;
    }

    /// <summary>
    /// Extract the variables printed between the two delimiters of the dump
    /// command.
    /// </summary>
    /// <param name="stdout">Probe output, including anything rc files printed
    /// around the dump.</param>
    /// <returns>Variables, or null when both delimiters are not present.</returns>
    public static Dictionary<string, string>? ParseOutput(string stdout)
    {
        var parts = stdout.Split('\0');
        var first = Array.IndexOf(parts, Delimiter);
        var last = Array.LastIndexOf(parts, Delimiter);
        if (first < 0 || first == last)
        {
            return null;
        }

        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = first + 1; index < last; index++)
        {
            var entry = parts[index];
            var separator = entry.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0)
            {
                variables[entry[..separator]] = entry[(separator + 1)..];
            }
        }

        return variables;
    }

    /// <summary>
    /// Overlay login-shell variables on the inherited environment; shell values
    /// win except for probe-session variables, launcher-owned
    /// <c>LONGE_*</c> names and legacy-prefixed names, which are dropped from both sides (#1114).
    /// </summary>
    /// <param name="baseEnvironment">Environment the process inherited.</param>
    /// <param name="shell">Variables printed by the login shell.</param>
    /// <returns>A new environment; neither argument is modified.</returns>
    public static Dictionary<string, string> Merge(
        IReadOnlyDictionary<string, string> baseEnvironment,
        IReadOnlyDictionary<string, string> shell)
    {
        var merged = new Dictionary<string, string>(baseEnvironment, StringComparer.Ordinal);
        foreach (var (key, value) in shell)
        {
            if (ShellSessionKeys.Contains(key)
                || key.StartsWith(LauncherOwnedPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            merged[key] = value;
        }

        return merged;
    }

    /// <summary>
    /// Read the user's login-shell environment once; Windows GUI launches already
    /// inherit the registry environment, so Windows returns
    /// <paramref name="baseEnvironment"/> unchanged.
    /// </summary>
    /// <param name="baseEnvironment">Environment the process inherited.</param>
    /// <param name="config">Validated read settings.</param>
    /// <param name="options">Platform, candidates, and cancellation.</param>
    /// <returns>Process environment and the candidate failures that preceded it.</returns>
    public static async Task<LoginShellResult> ReadAsync(
        IReadOnlyDictionary<string, string> baseEnvironment,
        LoginShellConfig config,
        LoginShellReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(baseEnvironment);
        ArgumentNullException.ThrowIfNull(config);
        options ??= new LoginShellReadOptions();
        if (options.IsWindows ?? OperatingSystem.IsWindows())
        {
            return new LoginShellResult(baseEnvironment, []);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var shells = options.Shells ?? Candidates();
        var failures = new List<LoginShellFailure>();
        foreach (var shell in shells)
        {
            var result = await ReadShellAsync(
                shell, baseEnvironment, home, config.TimeoutMs, options.Cancellation)
                .ConfigureAwait(false);
            if (result.Environment is { } environment)
            {
                return new LoginShellResult(Merge(baseEnvironment, environment), failures);
            }

            failures.Add(new LoginShellFailure(shell, result.Reason!));
            if (result.Reason == "aborted")
            {
                break;
            }
        }

        return new LoginShellResult(baseEnvironment, failures);
    }

    /// <summary>Apply the merged login-shell environment to the current process;
    /// children inherit it through <see cref="System.Diagnostics.ProcessStartInfo"/>.</summary>
    public static void ApplyToCurrentProcess(LoginShellResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        foreach (var (key, value) in result.Environment)
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    private sealed record ShellRead(IReadOnlyDictionary<string, string>? Environment, string? Reason);

    private static async Task<ShellRead> ReadShellAsync(
        string shell,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string home,
        int timeoutMs,
        CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
        {
            return new ShellRead(null, "aborted");
        }

        PosixSpawnProbe? probe = null;
        try
        {
            probe = PosixSpawnProbe.Start(shell, baseEnvironment, home);
        }
        catch (Exception error)
        {
            return new ShellRead(null, error.Message);
        }

        var markers = 0;
        var output = new MemoryStream();
        var tail = Array.Empty<byte>();
        var completed = new TaskCompletionSource<ShellRead>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationRegistration = cancellation.Register(() =>
        {
            if (completed.TrySetResult(new ShellRead(null, "aborted")))
            {
                KillGroup(probe.Pid);
            }
        });
        var timer = new Timer(
            _ =>
            {
                if (completed.TrySetResult(new ShellRead(null, "timeout")))
                {
                    KillGroup(probe.Pid);
                }
            },
            null,
            timeoutMs,
            Timeout.Infinite);

        _ = Task.Run(async () =>
        {
            // Background children started by rc files inherit stdout and can hold it
            // open long after the shell exits, so the read completes at the closing
            // delimiter rather than at EOF.
            try
            {
                var buffer = new byte[8192];
                while (true)
                {
                    var read = await probe.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                    if (read == 0)
                    {
                        // 上游 close 语义：exit 0 无解析结果 → 'unparsed'；非零退出 → 'exit N'/信号。
                        var exitReason = probe.ExitReason();
                        completed.TrySetResult(
                            ParseOutput(Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length)) is { } parsed
                                ? new ShellRead(parsed, null)
                                : new ShellRead(null, exitReason == "exit 0" ? "unparsed" : exitReason));
                        return;
                    }

                    output.Write(buffer, 0, read);
                    var window = new byte[tail.Length + read];
                    tail.CopyTo(window, 0);
                    Buffer.BlockCopy(buffer, 0, window, tail.Length, read);
                    for (var index = IndexOf(window, Marker, 0);
                         index >= 0;
                         index = IndexOf(window, Marker, index + Marker.Length))
                    {
                        markers++;
                    }

                    tail = window[^Math.Min(window.Length, Marker.Length - 1)..];
                    if (markers >= 2
                        && completed.TrySetResult(
                            ParseOutput(Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length)) is { } finalParsed
                                ? new ShellRead(finalParsed, null)
                                : new ShellRead(null, "unparsed")))
                    {
                        // Keep draining so rc-started children that write to stdout
                        // do not fail with EPIPE.
                        while (await probe.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) > 0)
                        {
                        }

                        return;
                    }
                }
            }
            catch (Exception error)
            {
                completed.TrySetResult(new ShellRead(null, error.Message));
            }
        });

        var result = await completed.Task.ConfigureAwait(false);
        timer.Dispose();
        await cancellationRegistration.DisposeAsync().ConfigureAwait(false);
        probe.Dispose();
        return result;
    }

    private static void KillGroup(int pid)
    {
        // The probe was spawned with POSIX_SPAWN_SETSID, so its pid is also the
        // process-group id; kill(-pid) reaches rc-started children still in the
        // group.
        _ = PosixSpawnNative.Kill(-pid, PosixSpawnNative.SigKill);
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int from)
    {
        for (var index = from; index + needle.Length <= haystack.Length; index++)
        {
            var match = true;
            for (var offset = 0; offset < needle.Length; offset++)
            {
                if (haystack[index + offset] != needle[offset])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// A probe process spawned with <c>posix_spawn(2)</c> and
    /// <c>POSIX_SPAWN_SETSID</c>: the child is a session leader, so
    /// <c>kill(-pid)</c> is safe even though the parent never waits on it.
    /// </summary>
    private sealed class PosixSpawnProbe : IDisposable
    {
        private readonly object _gate = new();
        private readonly int _readFd;
        private readonly int _pid;
        private bool _fdClosed;
        private bool _reaped;

        private PosixSpawnProbe(int pid, int readFd)
        {
            _pid = pid;
            _readFd = readFd;
        }

        internal int Pid => _pid;

        public static PosixSpawnProbe Start(
            string shell,
            IReadOnlyDictionary<string, string> baseEnvironment,
            string home)
        {
            var pipeFds = new int[2];
            if (PosixSpawnNative.Pipe(pipeFds) != 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "pipe() failed for login-shell probe");
            }

            var devNull = PosixSpawnNative.Open("/dev/null", PosixSpawnNative.O_RDWR);
            if (devNull < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                PosixSpawnNative.Close(pipeFds[0]);
                PosixSpawnNative.Close(pipeFds[1]);
                throw new Win32Exception(error, "open(/dev/null) failed for login-shell probe");
            }

            IntPtr fileActions = IntPtr.Zero;
            IntPtr attributes = IntPtr.Zero;
            var argv = new List<IntPtr>();
            var envp = new List<IntPtr>();
            var allocated = new List<IntPtr>();
            try
            {
                fileActions = PosixSpawnNative.AllocInitFileActions();
                attributes = PosixSpawnNative.AllocInitAttributes();
                PosixSpawnNative.SetSpawnFlags(attributes, PosixSpawnNative.SetSid);
                PosixSpawnNative.FileActionsAddDup2(fileActions, devNull, 0);
                PosixSpawnNative.FileActionsAddDup2(fileActions, pipeFds[1], 1);
                PosixSpawnNative.FileActionsAddDup2(fileActions, devNull, 2);
                PosixSpawnNative.FileActionsAddClose(fileActions, devNull);
                PosixSpawnNative.FileActionsAddClose(fileActions, pipeFds[0]);
                PosixSpawnNative.FileActionsAddClose(fileActions, pipeFds[1]);
                PosixSpawnNative.FileActionsAddChdir(fileActions, home);

                AddArgument(argv, shell);
                AddArgument(argv, "-ilc");
                AddArgument(argv, Dump);
                foreach (var (key, value) in baseEnvironment)
                {
                    AddArgument(envp, $"{key}={value}");
                }

                foreach (var (key, value) in ProbeEnvironment)
                {
                    AddArgument(envp, $"{key}={value}");
                }

                var error = PosixSpawnNative.Spawn(
                    out var pid,
                    shell,
                    fileActions,
                    attributes,
                    Terminate(argv, allocated),
                    Terminate(envp, allocated));
                if (error != 0)
                {
                    throw new Win32Exception(error, $"posix_spawn({shell}) failed for login-shell probe");
                }

                PosixSpawnNative.Close(pipeFds[1]);
                return new PosixSpawnProbe(pid, pipeFds[0]);
            }
            catch
            {
                PosixSpawnNative.Close(pipeFds[0]);
                PosixSpawnNative.Close(pipeFds[1]);
                throw;
            }
            finally
            {
                PosixSpawnNative.Close(devNull);
                PosixSpawnNative.DestroyFileActions(fileActions);
                PosixSpawnNative.DestroyAttributes(attributes);
                FreeAll(argv);
                FreeAll(envp);
                FreeAll(allocated);
            }
        }

        public Task<int> ReadAsync(byte[] buffer, CancellationToken cancellation)
            => Task.Run(() => PosixSpawnNative.Read(_readFd, buffer, buffer.Length), cancellation);

        /// <summary>Maps the already-exited child status; used only after stdout EOF.</summary>
        public string ExitReason()
        {
            lock (_gate)
            {
                if (_reaped || _pid <= 0)
                {
                    return "unparsed";
                }

                var status = PosixSpawnNative.WaitPid(_pid, out var exitStatus, out var signal);
                if (status != 0)
                {
                    return "unparsed";
                }

                _reaped = true;
                return signal != 0 ? $"SIG{SignalName(signal)}" : $"exit {exitStatus}";
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (!_fdClosed)
                {
                    _fdClosed = true;
                    _ = PosixSpawnNative.Close(_readFd);
                }

                if (!_reaped && _pid > 0)
                {
                    var waited = PosixSpawnNative.WaitPid(_pid, out _, PosixSpawnNative.WNOHANG);
                    if (waited == 0)
                    {
                        KillGroup(_pid);
                        _ = PosixSpawnNative.WaitPid(_pid, out _, 0);
                    }

                    _reaped = true;
                }
            }
        }

        private static string SignalName(int signal) => signal switch
        {
            15 => "TERM",
            9 => "KILL",
            2 => "INT",
            _ => signal.ToString(),
        };

        private static void AddArgument(List<IntPtr> list, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var pointer = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            Marshal.WriteByte(pointer, bytes.Length, 0);
            list.Add(pointer);
        }

        private static IntPtr Terminate(List<IntPtr> list, List<IntPtr> allocated)
        {
            var array = Marshal.AllocHGlobal((list.Count + 1) * IntPtr.Size);
            allocated.Add(array);
            for (var index = 0; index < list.Count; index++)
            {
                Marshal.WriteIntPtr(array, index * IntPtr.Size, list[index]);
            }

            Marshal.WriteIntPtr(array, list.Count * IntPtr.Size, IntPtr.Zero);
            return array;
        }

        private static void FreeAll(List<IntPtr> list)
        {
            foreach (var pointer in list)
            {
                Marshal.FreeHGlobal(pointer);
            }
        }
    }

    /// <summary>Raw libc interop for the detached probe spawn.</summary>
    private static class PosixSpawnNative
    {
        internal const int SigKill = 9;
        internal const int O_RDWR = 0x0002;
        internal const int WNOHANG = 1;
        internal const int EINTR = 4;

        // POSIX_SPAWN_SETSID differs per libc: 0x0080 on glibc (>= 2.26), 0x0400 on
        // macOS (<sys/spawn.h>). On macOS 0x0080 is POSIX_SPAWN_START_SUSPENDED, which
        // would leave every probe stopped until the timeout kills it.
        internal static readonly short SetSid = OperatingSystem.IsMacOS() ? (short)0x0400 : (short)0x0080;

        // Attribute buffers are intentionally oversized: glibc's
        // posix_spawnattr_t is 336 bytes and posix_spawn_file_actions_t 80.
        private const int AttributeBytes = 512;
        private const int FileActionBytes = 512;

        internal static IntPtr AllocInitFileActions()
        {
            var pointer = Marshal.AllocHGlobal(FileActionBytes);
            unsafe
            {
                new Span<byte>((void*)pointer, FileActionBytes).Clear();
            }

            Check(posix_spawn_file_actions_init(pointer), "posix_spawn_file_actions_init");
            return pointer;
        }

        internal static IntPtr AllocInitAttributes()
        {
            var pointer = Marshal.AllocHGlobal(AttributeBytes);
            unsafe
            {
                new Span<byte>((void*)pointer, AttributeBytes).Clear();
            }

            Check(posix_spawnattr_init(pointer), "posix_spawnattr_init");
            return pointer;
        }

        internal static void SetSpawnFlags(IntPtr attributes, short flags)
            => Check(posix_spawnattr_setflags(attributes, flags), "posix_spawnattr_setflags");

        internal static void FileActionsAddDup2(IntPtr actions, int fd, int target)
            => Check(posix_spawn_file_actions_adddup2(actions, fd, target), "posix_spawn_file_actions_adddup2");

        internal static void FileActionsAddClose(IntPtr actions, int fd)
            => Check(posix_spawn_file_actions_addclose(actions, fd), "posix_spawn_file_actions_addclose");

        internal static void FileActionsAddChdir(IntPtr actions, string path)
            => Check(posix_spawn_file_actions_addchdir_np(actions, path), "posix_spawn_file_actions_addchdir_np");

        internal static void DestroyFileActions(IntPtr pointer)
        {
            if (pointer != IntPtr.Zero)
            {
                _ = posix_spawn_file_actions_destroy(pointer);
                Marshal.FreeHGlobal(pointer);
            }
        }

        internal static void DestroyAttributes(IntPtr pointer)
        {
            if (pointer != IntPtr.Zero)
            {
                _ = posix_spawnattr_destroy(pointer);
                Marshal.FreeHGlobal(pointer);
            }
        }

        internal static int Spawn(
            out int pid,
            string path,
            IntPtr fileActions,
            IntPtr attributes,
            IntPtr argv,
            IntPtr envp)
            => posix_spawn(out pid, path, fileActions, attributes, argv, envp);

        internal static int WaitPid(int pid, out int status, int options)
        {
            status = 0;
            while (true)
            {
                var result = waitpid(pid, ref status, options);
                if (result < 0 && Marshal.GetLastPInvokeError() == EINTR)
                {
                    continue;
                }

                return result;
            }
        }

        /// <summary>Non-blocking then blocking wait; returns 0 once the child reaped.</summary>
        internal static int WaitPid(int pid, out int exitStatus, out int signal)
        {
            exitStatus = 0;
            signal = 0;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var result = WaitPid(pid, out var status, WNOHANG);
                if (result == pid)
                {
                    if ((status & 0x7F) == 0)
                    {
                        exitStatus = (status >> 8) & 0xFF;
                    }
                    else
                    {
                        signal = status & 0x7F;
                    }

                    return 0;
                }

                if (result < 0)
                {
                    return -1;
                }

                Thread.Sleep(10);
            }

            return -1;
        }

        private static void Check(int error, string operation)
        {
            if (error != 0)
            {
                throw new Win32Exception(error, $"{operation} failed");
            }
        }

        [DllImport("libc", EntryPoint = "pipe", SetLastError = true)]
        internal static extern int Pipe(int[] fds);

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        internal static extern int Close(int fd);

        [DllImport("libc", EntryPoint = "read", SetLastError = true)]
        internal static extern int Read(int fd, byte[] buffer, int count);

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        internal static extern int Kill(int processId, int signal);

        [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
        private static extern int waitpid(int pid, ref int status, int options);

        [DllImport("libc", EntryPoint = "posix_spawnattr_init")]
        private static extern int posix_spawnattr_init(IntPtr attributes);

        [DllImport("libc", EntryPoint = "posix_spawnattr_destroy")]
        private static extern int posix_spawnattr_destroy(IntPtr attributes);

        [DllImport("libc", EntryPoint = "posix_spawnattr_setflags")]
        private static extern int posix_spawnattr_setflags(IntPtr attributes, short flags);

        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
        private static extern int posix_spawn_file_actions_init(IntPtr actions);

        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
        private static extern int posix_spawn_file_actions_destroy(IntPtr actions);

        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
        private static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int fd, int newFd);

        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_addclose")]
        private static extern int posix_spawn_file_actions_addclose(IntPtr actions, int fd);

        [DllImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np")]
        private static extern int posix_spawn_file_actions_addchdir_np(
            IntPtr actions,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport("libc", EntryPoint = "posix_spawn")]
        private static extern int posix_spawn(
            out int pid,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
            IntPtr fileActions,
            IntPtr attributes,
            IntPtr argv,
            IntPtr envp);
    }
}
