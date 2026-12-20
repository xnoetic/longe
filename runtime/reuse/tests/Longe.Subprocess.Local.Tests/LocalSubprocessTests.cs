using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Cordis;
using Longe.Subprocess;

namespace Longe.Subprocess.Local.Tests;

public class LocalSubprocessTests
{
    private static string Cwd => Path.GetTempPath();

    private static SubprocessStdio Collect(int maxBytes = 64 * 1024)
        => SubprocessStdio.Collect(maxBytes);

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(7)]
    public async Task Early_exit_with_unread_data_stdin_preserves_the_real_exit_code(int exitCode)
    {
        await using var runtime = new LocalSubprocessRuntime();
        var argv = OperatingSystem.IsWindows()
            ? new[] { "cmd.exe", "/d", "/c", $"echo denied & exit /b {exitCode}" }
            : new[] { "/bin/sh", "-c", $"printf denied; exit {exitCode}" };
        var handle = runtime.Spawn(new SubprocessSpawnSpec(argv, Cwd,
            new SubprocessStdio(SubprocessStdinMode.Data(new string('x', 1024 * 1024)),
                SubprocessOutputMode.Collect(1024), SubprocessOutputMode.Collect(1024)), graceMs: 1000));
        SubprocessOutcome? outcome = null;
        var failure = await Record.ExceptionAsync(async () => outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(failure is null, failure?.ToString());
        Assert.Equal(exitCode, outcome!.ExitCode);
        Assert.Contains("denied", handle.CollectedStdout!.ReadFrom(0).Text);
    }

    [Fact]
    public void Early_stdin_close_filter_does_not_hide_unrelated_io_failures()
    {
        Assert.False(LocalSubprocessRuntime.PeerClosedDataStdin(new IOException("disk error")));
        Assert.False(LocalSubprocessRuntime.PeerClosedDataStdin(new IOException("denied", new System.Net.Sockets.SocketException(13))));
    }

    [Fact]
    public async Task Argv_is_not_interpreted_by_a_shell()
    {
        await using var runtime = new LocalSubprocessRuntime();
        var spec = OperatingSystem.IsWindows()
            ? new SubprocessSpawnSpec(
                ["cmd.exe", "/d", "/c", "echo hello world"],
                Cwd,
                Collect(),
                graceMs: 1000)
            : new SubprocessSpawnSpec(
                ["/bin/echo", "hello world", "", "你好"],
                Cwd,
                Collect(),
                graceMs: 1000);

        var handle = runtime.Spawn(spec);
        var outcome = await handle.Done;

        Assert.Equal(0, outcome.ExitCode);
        var text = handle.CollectedStdout!.ReadFrom(0).Text;
        Assert.Contains("hello world", text);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("你好", text);
        }
    }

    [Fact]
    public async Task Explicit_env_survives_scrub_and_ambient_secrets_do_not()
    {
        Environment.SetEnvironmentVariable("LONGE_SECRET_TEST", "ambient-longe");
        Environment.SetEnvironmentVariable("UNIT_TEST_API_KEY", "ambient-key");
        try
        {
            await using var runtime = new LocalSubprocessRuntime();
            var spec = PrintEnvSpec(new Dictionary<string, string?>
            {
                ["UNIT_TEST_API_KEY"] = "explicit-key",
                ["VISIBLE_VAR"] = "ok",
            });
            var handle = runtime.Spawn(spec);
            await handle.Done;
            var text = handle.CollectedStdout!.ReadFrom(0).Text;
            Assert.Contains("VISIBLE_VAR=ok", text.Replace("\r\n", "\n"));
            Assert.Contains("UNIT_TEST_API_KEY=explicit-key", text.Replace("\r\n", "\n"));
            Assert.DoesNotContain("ambient-longe", text);
            Assert.DoesNotContain("ambient-key", text);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LONGE_SECRET_TEST", null);
            Environment.SetEnvironmentVariable("UNIT_TEST_API_KEY", null);
        }
    }

    [Fact]
    public async Task Collected_output_keeps_the_tail_and_marks_truncation()
    {
        await using var runtime = new LocalSubprocessRuntime();
        var spec = OperatingSystem.IsWindows()
            ? new SubprocessSpawnSpec(
                ["cmd.exe", "/d", "/c", "echo 0123456789ABCDEF"],
                Cwd,
                SubprocessStdio.Collect(maxBytes: 8),
                graceMs: 1000)
            : new SubprocessSpawnSpec(
                ["/bin/echo", "0123456789ABCDEF"],
                Cwd,
                SubprocessStdio.Collect(maxBytes: 8),
                graceMs: 1000);
        var handle = runtime.Spawn(spec);
        await handle.Done;
        var read = handle.CollectedStdout!.ReadFrom(0);
        Assert.True(read.Text.Length <= 16);
        Assert.EndsWith("ABCDEF", read.Text.TrimEnd());
        Assert.True(read.Lossy || read.Text.Contains('F'));
    }

    [Fact]
    public async Task Missing_executable_and_cwd_are_spawn_failures()
    {
        await using var runtime = new LocalSubprocessRuntime();
        Assert.Throws<SubprocessSpawnException>(() => runtime.Spawn(new(
            ["/this/does/not/exist"],
            Cwd,
            Collect(),
            graceMs: 1000)));
        Assert.Throws<SubprocessSpawnException>(() => runtime.Spawn(new(
            [OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/echo", "x"],
            Path.Combine(Cwd, Guid.NewGuid().ToString("N")),
            Collect(),
            graceMs: 1000)));
        var missing = await Assert.ThrowsAsync<SubprocessExecutableNotFoundException>(
            () => runtime.ResolveExecutableAsync("definitely-not-a-real-binary-xyz").AsTask());
        Assert.Equal("definitely-not-a-real-binary-xyz", missing.Command);
    }

    [Fact]
    public async Task Nonzero_exit_is_an_outcome_not_a_spawn_failure()
    {
        await using var runtime = new LocalSubprocessRuntime();
        var spec = OperatingSystem.IsWindows()
            ? new SubprocessSpawnSpec(["cmd.exe", "/d", "/c", "exit 7"], Cwd, Collect(), 1000)
            : new SubprocessSpawnSpec(["/bin/sh", "-c", "exit 7"], Cwd, Collect(), 1000);
        var handle = runtime.Spawn(spec);
        var outcome = await handle.Done;
        Assert.Equal(7, outcome.ExitCode);
        Assert.False(outcome.Succeeded);
    }

    [Fact]
    public async Task Cancel_and_dispose_join_the_process_tree()
    {
        await using var runtime = new LocalSubprocessRuntime();
        using var cancel = new CancellationTokenSource();
        var handle = runtime.Spawn(SleepSpec(30, cancel.Token));
        Assert.True(handle.ProcessId > 0);
        cancel.Cancel();
        handle.Terminate();
        Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));
        Assert.True(IsGone(handle.ProcessId));

        var leftover = runtime.Spawn(SleepSpec(30));
        await runtime.DisposeAsync();
        Assert.True(leftover.Done.IsCompleted);
    }

    [Fact]
    public async Task Cancel_waits_for_sigterm_resistant_descendant()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            [
                "/bin/sh",
                "-c",
                "/bin/sh -c 'trap \"\" TERM; while :; do :; done' & child=$!; echo $child; wait $child",
            ],
            Cwd,
            Collect(),
            graceMs: 100));
        var childPid = await WaitForChildPidAsync(handle);

        try
        {
            handle.Terminate();
            Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));
            Assert.True(IsGone(childPid), $"descendant {childPid} is still alive after handle completion");
        }
        finally
        {
            await KillIfAliveAsync(childPid);
        }
    }

    [Fact]
    public async Task Cancel_kills_descendant_spawned_by_term_handler_before_done()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var pidFile = Path.Combine(Cwd, $"longe-term-child-{Guid.NewGuid():N}.pid");
        int? childPid = null;
        try
        {
            await using var runtime = new LocalSubprocessRuntime();
            var handle = runtime.Spawn(new SubprocessSpawnSpec(
                [
                    "/bin/sh",
                    "-c",
                    """
                    pid_file=$1
                    spawn_on_term() {
                      trap - TERM
                      /bin/sh -c 'trap "" TERM; exec /bin/sleep 300' &
                      spawned=$!
                      printf '%s\n' "$spawned" > "$pid_file"
                      exit 0
                    }
                    trap spawn_on_term TERM
                    printf 'ready\n'
                    while :; do /bin/sleep 1; done
                    """,
                    "sh",
                    pidFile,
                ],
                Cwd,
                Collect(),
                graceMs: 100));
            await WaitForOutputAsync(handle, "ready");

            handle.Terminate();
            Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));
            childPid = await WaitForPidFileAsync(pidFile);
            Assert.True(IsGone(childPid.Value), $"descendant {childPid} is still alive after handle completion");
        }
        finally
        {
            if (childPid is { } pid)
            {
                await KillIfAliveAsync(pid);
            }

            File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task Direct_process_exit_is_not_group_quiescence()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            [
                "/bin/sh",
                "-c",
                "trap '' TERM; printf '%s\\n' $$; exec /bin/sleep 300",
            ],
            Cwd,
            Collect(),
            graceMs: 1200));
        var payloadPid = await WaitForChildPidAsync(handle);

        try
        {
            handle.Terminate();

            // SIGTERM kills the supervisor fence immediately (it installs no TERM
            // handler), while the TERM-ignoring payload keeps the group range
            // non-empty through grace: the direct PID being gone and reaped must
            // not settle the handle.
            await WaitForProcessGoneAsync(handle.ProcessId);
            Assert.False(handle.Done.IsCompleted);
            Assert.False(IsGone(payloadPid));

            Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));
            Assert.True(IsGone(payloadPid));
        }
        finally
        {
            handle.Terminate();
            _ = await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token);
            await KillIfAliveAsync(payloadPid);
        }
    }

    [Fact]
    public async Task Failed_group_kill_is_retained_until_the_range_proves_empty()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var killAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousKill = LocalSubprocessRuntime.KillSyscall;
        // Real deliveries pass through; only the group's SIGKILL reports EPERM —
        // the failure a zombie-only range produces transiently on Darwin.
        LocalSubprocessRuntime.KillSyscall = (pid, sig) =>
        {
            if (pid < 0 && sig == /* SIGKILL */ 9)
            {
                killAttempted.TrySetResult();
                Marshal.SetLastPInvokeError(1 /* EPERM */);
                return -1;
            }

            return previousKill(pid, sig);
        };

        int? payloadPid = null;
        try
        {
            await using var runtime = new LocalSubprocessRuntime();
            var handle = runtime.Spawn(new SubprocessSpawnSpec(
                [
                    "/bin/sh",
                    "-c",
                    "trap '' TERM; printf '%s\\n' $$; exec /bin/sleep 300",
                ],
                Cwd,
                Collect(),
                graceMs: 200));
            payloadPid = await WaitForChildPidAsync(handle);

            handle.Terminate();
            await killAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The failed delivery is retained while the range is still occupied:
            // the handle stays unsettled past the failed SIGKILL instead of
            // faulting on the spot.
            Assert.False(handle.Done.IsCompleted);
            Assert.False(IsGone(payloadPid.Value));

            // Once the range proves empty the retained failure is dropped and the
            // handle settles without a teardown error. The supervisor died with the
            // group before it could write an exit record, so the outcome carries no
            // exit code; the signal is the termination path's own SIGTERM attribution
            // (#340, pinned by LocalBashExecutorTests
            // .OnExpiry_none_leaves_the_process_running_past_the_deadline), not the
            // SIGKILL this test delivered to empty the range.
            Assert.Equal(0, kill(-handle.ProcessId, 9));
            var outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(outcome.ExitCode);
            Assert.Equal(15 /* SIGTERM */, outcome.Signal);
            Assert.True(IsGone(payloadPid.Value));
        }
        finally
        {
            LocalSubprocessRuntime.KillSyscall = previousKill;
            if (payloadPid is { } pid)
            {
                await KillIfAliveAsync(pid);
            }
        }
    }

    [Fact]
    public async Task Failed_group_kill_surfaces_when_the_range_never_empties()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var previousKill = LocalSubprocessRuntime.KillSyscall;
        LocalSubprocessRuntime.KillSyscall = (pid, sig) =>
        {
            if (pid < 0 && sig == /* SIGKILL */ 9)
            {
                Marshal.SetLastPInvokeError(1 /* EPERM */);
                return -1;
            }

            return previousKill(pid, sig);
        };

        int? payloadPid = null;
        try
        {
            await using var runtime = new LocalSubprocessRuntime();
            var handle = runtime.Spawn(new SubprocessSpawnSpec(
                [
                    "/bin/sh",
                    "-c",
                    "trap '' TERM; printf '%s\\n' $$; exec /bin/sleep 300",
                ],
                Cwd,
                Collect(),
                graceMs: 200));
            payloadPid = await WaitForChildPidAsync(handle);

            handle.Terminate();

            // The payload survives TERM and the injected SIGKILL failure never
            // reaches it, so the range stays occupied past the join budget and
            // the retained signal failure is what the handle reports.
            var error = await Assert.ThrowsAsync<SubprocessTeardownException>(
                () => handle.Done.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Contains("failed to signal local subprocess group", error.Message, StringComparison.Ordinal);
            Assert.Equal(1, Assert.IsType<System.ComponentModel.Win32Exception>(error.InnerException).NativeErrorCode);
        }
        finally
        {
            LocalSubprocessRuntime.KillSyscall = previousKill;
            if (payloadPid is { } pid)
            {
                await KillIfAliveAsync(pid);
            }
        }
    }

    [Fact]
    public async Task Exited_group_leader_remains_an_identity_fence_until_late_termination()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            [
                "/bin/sh",
                "-c",
                """
                /bin/sh -c 'trap "" TERM; exec /bin/sleep 300' &
                child=$!
                printf '%s %s\n' "$$" "$child"
                exit 0
                """,
            ],
            Cwd,
            Collect(),
            graceMs: 100));
        var (targetPid, childPid) = await WaitForProcessPairAsync(handle);

        try
        {
            await WaitForProcessGoneAsync(targetPid);
            var leaderState = await ReadProcessStateAsync(handle.ProcessId);

            Assert.NotNull(leaderState);
            handle.Terminate();
            Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));
            Assert.True(IsGone(childPid), $"descendant {childPid} is still alive after handle completion");
        }
        finally
        {
            handle.Terminate();
            _ = await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token);
            await KillIfAliveAsync(childPid);
        }
    }

    [Fact]
    public async Task Interrupting_the_public_process_id_reaches_the_command_and_keeps_the_fence()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            [
                "/bin/sh",
                "-c",
                "trap 'echo got-int; exit 0' INT; echo ready; while :; do /bin/sleep 1; done",
            ],
            Cwd,
            Collect(),
            graceMs: 100));
        await WaitForOutputAsync(handle, "ready");

        try
        {
            // Jobs.Local interrupts a job by signalling the public ProcessId with
            // SIGINT; the fence process must forward it to the command and survive.
            Assert.Equal(0, kill(handle.ProcessId, /* SIGINT */ 2));
            // 断言的是「fence 把 SIGINT 转给了命令且命令照常退出」，不是它的延迟；
            // 信号送达与 shell 调度在整机跑批下可能远超 5s。
            var outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(0, outcome.ExitCode);
            Assert.Contains("got-int", handle.CollectedStdout!.ReadFrom(0).Text);
        }
        finally
        {
            handle.Terminate();
            _ = await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token);
        }
    }

    [Fact]
    public async Task Concurrent_spawns_do_not_wait_for_sibling_process_exit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        using var start = new Barrier(participantCount: 9);
        var spawns = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                start.SignalAndWait();
                return runtime.Spawn(SleepSpec(5));
            }))
            .ToArray();
        start.SignalAndWait();
        var allSpawns = Task.WhenAll(spawns);

        try
        {
            var completed = await Task.WhenAny(allSpawns, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.Same(allSpawns, completed);
        }
        finally
        {
            await allSpawns.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Plugin_provides_and_tears_down_the_runtime()
    {
        await using var context = new Context();
        context.Plugin(new LocalSubprocessPlugin());
        var runtime = context.Require<ISubprocessRuntime>();
        var handle = runtime.Spawn(SleepSpec(30));
        await context.DisposeAsync();
        Assert.True(handle.Done.IsCompleted);
    }

    private static SubprocessSpawnSpec PrintEnvSpec(Dictionary<string, string?> extra)
    {
        return OperatingSystem.IsWindows()
            ? new(["cmd.exe", "/d", "/c", "set"], Cwd, Collect(), 2000, environment: extra)
            : new(["/usr/bin/env"], Cwd, Collect(), 2000, environment: extra);
    }

    private static bool IsGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static async Task<int> WaitForChildPidAsync(ISubprocessHandle handle)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var text = handle.CollectedStdout!.ReadFrom(0).Text.Trim();
            if (int.TryParse(text, out var pid))
            {
                return pid;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("descendant pid was not reported");
    }

    private static async Task WaitForOutputAsync(ISubprocessHandle handle, string expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (handle.CollectedStdout!.ReadFrom(0).Text.Contains(expected, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"subprocess did not report {expected}");
    }

    private static async Task WaitForFileAsync(string path)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"file {path} was not written");
    }

    private static async Task<(int TargetPid, int ChildPid)> WaitForProcessPairAsync(
        ISubprocessHandle handle)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var fields = handle.CollectedStdout!.ReadFrom(0).Text
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2
                && int.TryParse(fields[0], out var targetPid)
                && int.TryParse(fields[1], out var childPid))
            {
                return (targetPid, childPid);
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("subprocess did not report target and descendant pids");
    }

    private static async Task WaitForProcessGoneAsync(int pid)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (await ReadProcessStateAsync(pid) is null)
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"process {pid} did not exit");
    }

    private static async Task<string?> ReadProcessStateAsync(int pid)
    {
        var start = new ProcessStartInfo
        {
            FileName = "/bin/ps",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add("state=");
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("failed to start /bin/ps");
        var output = await process.StandardOutput.ReadToEndAsync();
        _ = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            return null;
        }

        var state = output.Trim();
        return state.Length == 0 ? null : state[..1];
    }

    private static async Task<int> WaitForPidFileAsync(string path)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var text = (await File.ReadAllTextAsync(path)).Trim();
                if (int.TryParse(text, out var pid))
                {
                    return pid;
                }
            }
            catch (FileNotFoundException)
            {
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("TERM handler descendant pid was not reported");
    }

    private static async Task KillIfAliveAsync(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(new CancellationTokenSource(5000).Token);
            }
        }
        catch (ArgumentException)
        {
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);



    /// <summary>只实现观察缝；进程派生不应被触达。</summary>
    private sealed class ObservationOnlySubprocessRuntime : ISubprocessRuntime, IProcessOwnershipObservationSource
    {
        private Action<ProcessOwnershipObservation>? _observer;

        public IDisposable Observe(Action<ProcessOwnershipObservation> observer)
        {
            _observer = observer;
            return new Detach(() => _observer = null);
        }

        public void Report(ProcessOwnershipObservation observation)
            => _observer?.Invoke(observation);

        public ValueTask<string> ResolveExecutableAsync(
            string command,
            IReadOnlyDictionary<string, string?>? environment = null,
            CancellationToken cancellation = default)
            => throw new NotSupportedException();

        public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
            => throw new NotSupportedException();

        private sealed class Detach(Action detach) : IDisposable
        {
            public void Dispose() => detach();
        }
    }

    private static SubprocessSpawnSpec SleepSpec(int seconds, CancellationToken cancellation = default)
    {
        return OperatingSystem.IsWindows()
            ? new(["ping.exe", "-n", (seconds + 1).ToString(), "127.0.0.1"], Cwd, Collect(), 200, cancellation)
            : new(["/bin/sleep", seconds.ToString()], Cwd, Collect(), 200, cancellation);
    }

    [Fact]
    public async Task Control_pipe_delivers_payload_bytes_on_fd7_without_touching_stdio()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            [
                "/bin/sh",
                "-c",
                "printf fd7-ok >&7; "
                    + "[ -n \"$LONGE_SUBPROCESS_CONTROL\" ] && echo marker; "
                    + "[ -n \"$LONGE_SPAWN_CONTROL_FD\" ] && echo leaked; exit 0",
            ],
            Cwd,
            new SubprocessStdio(
                SubprocessStdinMode.Ignore,
                SubprocessOutputMode.Collect(8192),
                SubprocessOutputMode.Collect(8192),
                SubprocessControlMode.Pipe),
            graceMs: 1000));

        Assert.NotNull(handle.Control);
        // Control 归 consumer 持有 close 语义（runtime 收尾不关它），测试自行释放。
        await using var control = handle.Control;
        using var timeout = new CancellationTokenSource(10_000);
        using var sink = new MemoryStream();
        var buffer = new byte[1024];
        while (true)
        {
            var read = await handle.Control.ReadAsync(buffer, timeout.Token);
            if (read == 0)
            {
                break;
            }

            sink.Write(buffer, 0, read);
        }

        var outcome = await handle.Done;
        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal("fd7-ok", System.Text.Encoding.UTF8.GetString(sink.ToArray()));

        // 通道字节永远不进 stdout/stderr；标记变量必须到达载荷环境
        // （OpenInherited 靠它发现通道），fd 坐标由 helper 剥离。
        var stdout = handle.CollectedStdout!.ReadFrom(0).Text;
        Assert.Contains("marker", stdout);
        Assert.DoesNotContain("leaked", stdout);
        Assert.DoesNotContain("fd7-ok", stdout);
        Assert.DoesNotContain("Bad file descriptor", handle.CollectedStderr!.ReadFrom(0).Text);
    }

    [WindowsOnlyFact]
    public async Task Windows_control_pipe_round_trips_token_then_payload_without_touching_stdio()
    {
        await using var runtime = new LocalSubprocessRuntime();
        // Windows 通道是命名管道 + 归属令牌（对 POSIX fd7 的 deviation）：
        // 载荷回连点名管道、先写令牌再写载荷；host 惰性校验令牌后才放行字节。
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            [
                "powershell.exe",
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "$p=New-Object System.IO.Pipes.NamedPipeClientStream('.',"
                    + "$env:LONGE_SUBPROCESS_CONTROL_PIPE,"
                    + "[System.IO.Pipes.PipeDirection]::InOut);"
                    + "$p.Connect(10000);"
                    + "$b=[System.Text.Encoding]::ASCII.GetBytes("
                    + "$env:LONGE_SUBPROCESS_CONTROL_TOKEN+'fd7-ok');"
                    + "$p.Write($b,0,$b.Length);$p.Flush();$p.Dispose();"
                    + "[Console]::Out.Write($env:LONGE_SUBPROCESS_CONTROL+'-marker')",
            ],
            Cwd,
            new SubprocessStdio(
                SubprocessStdinMode.Ignore,
                SubprocessOutputMode.Collect(8192),
                SubprocessOutputMode.Collect(8192),
                SubprocessControlMode.Pipe),
            graceMs: 1000));

        Assert.NotNull(handle.Control);
        // Control 归 consumer 持有 close 语义（runtime 收尾不关它），测试自行释放。
        await using var control = handle.Control;
        using var timeout = new CancellationTokenSource(15_000);
        using var sink = new MemoryStream();
        var buffer = new byte[1024];
        while (true)
        {
            var read = await handle.Control.ReadAsync(buffer, timeout.Token);
            if (read == 0)
            {
                break;
            }

            sink.Write(buffer, 0, read);
        }

        var outcome = await handle.Done;
        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal("fd7-ok", System.Text.Encoding.UTF8.GetString(sink.ToArray()));

        // 令牌与通道字节都不进 stdout；标记变量必须到达载荷环境。
        var stdout = handle.CollectedStdout!.ReadFrom(0).Text;
        Assert.Contains("pipe-marker", stdout);
        Assert.DoesNotContain("fd7-ok", stdout);
    }

    [Fact]
    public async Task Reserved_spawn_protocol_environment_is_rejected()
    {
        await using var runtime = new LocalSubprocessRuntime();
        foreach (var name in new[]
        {
            "LONGE_SPAWN_LIMITS",
            "LONGE_SPAWN_CONTROL_FD",
            SubprocessControl.MarkerVariable,
            SubprocessControl.PipeNameVariable,
            SubprocessControl.TokenVariable,
        })
        {
            foreach (var value in new string?[] { "x", null })
            {
                var spec = new SubprocessSpawnSpec(
                    [OperatingSystem.IsWindows() ? "cmd.exe" : "/usr/bin/env"],
                    Cwd,
                    Collect(),
                    graceMs: 1000,
                    environment: new Dictionary<string, string?> { [name] = value });
                Assert.Throws<SubprocessSpawnException>(() => runtime.Spawn(spec));
            }
        }
    }

    [Fact]
    public async Task Supervisor_eof_without_termination_faults_done_as_teardown_failure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // #537: supervisor 在写 exit 记录前异常消亡（kill fence）必须落成
        // SubprocessTeardownException——(null,null) 会被下游当 Completed 结算。
        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sleep", "30"],
            Cwd,
            Collect(),
            graceMs: 200));

        // kill 的是 fence（supervisor），不是 process group——与 Terminate 的
        // group SIGTERM 区别开来：_terminated 未置位，EOF 不能再当正常退出。
        Assert.Equal(0, kill(handle.ProcessId, /* SIGKILL */ 9));

        var error = await Assert.ThrowsAsync<SubprocessTeardownException>(
            () => handle.Done.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("supervisor channel", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Escalation_failure_still_reports_closed_and_leaves_no_owned_handle()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // #539: JoinEscalationAsync 抛错不得截断收尾——Closed 观测必须到达，
        // runtime 的 live 集必须清空（Forget 跑掉）。
        var previousKill = LocalSubprocessRuntime.KillSyscall;
        LocalSubprocessRuntime.KillSyscall = (pid, sig) =>
        {
            if (pid < 0 && sig == /* SIGKILL */ 9)
            {
                Marshal.SetLastPInvokeError(1 /* EPERM */);
                return -1;
            }

            return previousKill(pid, sig);
        };

        var observations = new List<ProcessOwnershipObservation>();
        int? payloadPid = null;
        try
        {
            await using var runtime = new LocalSubprocessRuntime();
            using var subscription = runtime.Observe(observations.Add);
            var handle = runtime.Spawn(new SubprocessSpawnSpec(
                [
                    "/bin/sh",
                    "-c",
                    "trap '' TERM; printf '%s\\n' $$; exec /bin/sleep 300",
                ],
                Cwd,
                Collect(),
                graceMs: 200));
            payloadPid = await WaitForChildPidAsync(handle);

            handle.Terminate();

            var error = await Assert.ThrowsAsync<SubprocessTeardownException>(
                () => handle.Done.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Contains("failed to signal local subprocess group", error.Message, StringComparison.Ordinal);

            // escalation 失败之后收尾仍完整：Spawned 有对应 Closed，provider
            // DisposeAsync 不再看到存活 handle。
            var kinds = observations.Select(o => o.Kind).ToArray();
            Assert.Contains(ProcessOwnershipObservationKind.Spawned, kinds);
            Assert.Contains(ProcessOwnershipObservationKind.Closed, kinds);
        }
        finally
        {
            LocalSubprocessRuntime.KillSyscall = previousKill;
            if (payloadPid is { } pid)
            {
                await KillIfAliveAsync(pid);
            }
        }
    }

    [UnixPython3Fact]
    public async Task Unix_spawn_handshake_timeout_fails_closed_and_cleans_up_process()
    {
        // #536：accept 之后的 startup-record 读必须带截止预算——helper 连上 socket
        // 但永久不写记录时 spawn 必须超时失败；已起的 helper 进程必须回收。
        var python3 = FindPython3()!;
        var shebang = python3.Contains(' ', StringComparison.Ordinal) ? "#!/usr/bin/env python3" : "#!" + python3;
        var helperPath = Path.Combine(Path.GetTempPath(), $"fake-hang-{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(helperPath,
            shebang + "\n" +
            "import socket,sys,time\n" +
            "s=socket.socket(socket.AF_UNIX,socket.SOCK_STREAM)\n" +
            "s.connect(sys.argv[1])\n" +
            "time.sleep(60)\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(helperPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        try
        {
            await using var runtime = new LocalSubprocessRuntime(
                spawnGroupHelperOverride: helperPath,
                handshakeTimeoutMs: 300);
            var spec = new SubprocessSpawnSpec(
                ["/bin/echo", "hi"],
                Cwd,
                new SubprocessStdio(
                    SubprocessStdinMode.Ignore,
                    SubprocessOutputMode.Collect(1024),
                    SubprocessOutputMode.Collect(1024),
                    SubprocessControlMode.Pipe),
                graceMs: 500);
            var sw = Stopwatch.StartNew();
            var error = await Assert.ThrowsAsync<SubprocessSpawnException>(
                () => Task.Run(() => runtime.Spawn(spec)).WaitAsync(TimeSpan.FromSeconds(10)));
            sw.Stop();
            Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"spawn did not fail closed in time: {sw.Elapsed}");

            // 握手超时后已启动的 helper 进程被终止回收，不留孤儿。
            // /proc 只在 Linux 存在；macOS 用 pgrep -f 按 helper 路径查存活进程。
            await Task.Delay(500);
            if (Directory.Exists("/proc"))
            {
                var survivors = Directory.GetDirectories("/proc")
                    .Select(d => Path.Combine(d, "cmdline"))
                    .Where(File.Exists)
                    .Select(p => File.ReadAllText(p).Replace('\0', ' '))
                    .Where(c => c.Contains(helperPath, StringComparison.Ordinal))
                    .ToArray();
                Assert.Empty(survivors);
            }
            else
            {
                // macOS 无 /proc：pgrep -f <helperPath>。退出码 1=无匹配（通过），
                // 0=有孤儿存活（失败），其它=检查本身故障（也不得放行）。
                var pgrepStart = new ProcessStartInfo
                {
                    FileName = "pgrep",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                pgrepStart.ArgumentList.Add("-f");
                pgrepStart.ArgumentList.Add(helperPath);
                using var pgrep = Process.Start(pgrepStart)!;
                var found = (await pgrep.StandardOutput.ReadToEndAsync()).Trim();
                await pgrep.WaitForExitAsync();
                Assert.True(
                    pgrep.ExitCode != 0,
                    $"orphan helper still running: {found}");
                Assert.True(
                    pgrep.ExitCode == 1,
                    $"pgrep check itself failed: exit {pgrep.ExitCode}, stderr={await pgrep.StandardError.ReadToEndAsync()}");
            }
        }
        finally
        {
            try { File.Delete(helperPath); } catch { }
        }
    }

    [UnixPython3Fact]
    public async Task Unix_spawn_handshake_cancellation_aborts_read_without_waiting_for_timeout()
    {
        // #536：握手读阶段取消 spec.Cancellation 必须立即中止 Spawn，不等满超时。
        var python3 = FindPython3()!;
        var shebang = python3.Contains(' ', StringComparison.Ordinal) ? "#!/usr/bin/env python3" : "#!" + python3;
        var helperPath = Path.Combine(Path.GetTempPath(), $"fake-hang-{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(helperPath,
            shebang + "\n" +
            "import socket,sys,time\n" +
            "s=socket.socket(socket.AF_UNIX,socket.SOCK_STREAM)\n" +
            "s.connect(sys.argv[1])\n" +
            "time.sleep(60)\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(helperPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        try
        {
            await using var runtime = new LocalSubprocessRuntime(
                spawnGroupHelperOverride: helperPath,
                handshakeTimeoutMs: 5000);
            using var cts = new CancellationTokenSource();
            var spec = new SubprocessSpawnSpec(
                ["/bin/echo", "hi"],
                Cwd,
                new SubprocessStdio(
                    SubprocessStdinMode.Ignore,
                    SubprocessOutputMode.Collect(1024),
                    SubprocessOutputMode.Collect(1024),
                    SubprocessControlMode.Pipe),
                graceMs: 500,
                cancellation: cts.Token);
            var spawnTask = Task.Run(() => runtime.Spawn(spec));
            // 握手读进行中取消——Spawn 必须立即中止，不等满 5s 握手超时。
            cts.CancelAfter(200);
            var sw = Stopwatch.StartNew();
            var completed = await Task.WhenAny(spawnTask, Task.Delay(TimeSpan.FromSeconds(3)));
            sw.Stop();
            if (completed != spawnTask)
            {
                Assert.Fail($"spawn did not abort on cancellation: {sw.Elapsed}");
            }

            // 取消在 Spawn 里被发现的位置不同，抛出的可能是 OperationCanceledException，也可能是
            // 它的子类 TaskCanceledException；两种都是调用方取消。机器负载高时会碰到后一种。
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await spawnTask);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took too long: {sw.Elapsed}");
        }
        finally
        {
            try { File.Delete(helperPath); } catch { }
        }
    }

    [Fact]
    public async Task Unix_spawn_gate_serializes_concurrent_process_start()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // #542：socketpair 的 childFd 非 CLOEXEC，并发 Process.Start 必须在
        // spawn 窗口内被同一进程级闸串行化，不能继承走控制通道端点。
        var gate = LocalSubprocessRuntime.SpawnGate;
        var gateHeld = new ManualResetEventSlim();
        var releaseGate = new ManualResetEventSlim();
        var gateTask = Task.Run(() =>
        {
            lock (gate)
            {
                gateHeld.Set();
                releaseGate.Wait(TimeSpan.FromSeconds(15));
            }
        });
        Assert.True(gateHeld.Wait(TimeSpan.FromSeconds(5)), "gate task did not acquire the lock");
        await using var runtime = new LocalSubprocessRuntime();
        var spec = new SubprocessSpawnSpec(
            ["/bin/echo", "hi"],
            Cwd,
            Collect(),
            graceMs: 500);
        var spawnTask = Task.Run(() => runtime.Spawn(spec));
        await Task.Delay(200);
        Assert.False(spawnTask.IsCompleted, "spawn must block on the process-level gate");
        releaseGate.Set();
        await gateTask;
        var handle = await spawnTask.WaitAsync(TimeSpan.FromSeconds(10));
        await handle.Done.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void OutputCollector_spills_to_private_directory_with_owner_only_permissions()
    {
        var collector = new OutputCollector(maxBytes: 10, spillMaxBytes: 1000, label: "test-label");
        try
        {
            var chunk = System.Text.Encoding.UTF8.GetBytes("hello secure spill\n");
            collector.Push(chunk);
            if (!OperatingSystem.IsWindows())
            {
                var dir = OutputCollector.EnsureSpillDirectory();
                var mode = File.GetUnixFileMode(dir);
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
                // Group and Other should have zero permissions
                Assert.Equal(
                    (UnixFileMode)0,
                    mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
            }
        }
        finally
        {
            collector.Dispose();
        }
    }

    [Fact]
    public void Spill_open_fails_when_directory_removed_keeps_tail_byte_exact()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        Directory.Delete(dir);
        var reported = 0;
        using var collector = new OutputCollector(
            maxBytes: 16,
            spillMaxBytes: 1_000_000,
            label: "stdout",
            spillDirectory: dir,
            onFailure: (_, _) => reported++);
        var body = new string('x', 4096);
        collector.Push(System.Text.Encoding.UTF8.GetBytes(body));

        var read = collector.ReadFrom(0);
        Assert.True(read.Lossy);
        Assert.Null(read.SpillPath);
        Assert.Equal(body[^16..], read.Text);
        Assert.Equal(1, reported);

        collector.Push(System.Text.Encoding.UTF8.GetBytes(body));
        Assert.Equal(1, reported);
    }

    [Fact]
    public void Spill_open_ENOTDIR_withdraws_path()
    {
        // spill 目录位置是普通文件：open 失败且不发布 spill 路径，宿主文件不被误删。
        var file = Path.GetTempFileName();
        try
        {
            var reported = new List<Exception>();
            using var collector = new OutputCollector(
                maxBytes: 8,
                spillMaxBytes: 1_000_000,
                label: "stdout",
                spillDirectory: file,
                onFailure: (error, _) => reported.Add(error));
            collector.Push(System.Text.Encoding.UTF8.GetBytes(new string('y', 64)));

            var read = collector.ReadFrom(0);
            Assert.Null(read.SpillPath);
            Assert.Single(reported);
            Assert.True(File.Exists(file));

            collector.Push(System.Text.Encoding.UTF8.GetBytes(new string('y', 64)));
            Assert.Single(reported);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Spill_append_failure_after_open_discards_file_and_reports_once()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        string? capturedPath = null;
        var reported = new List<Exception>();
        using var collector = new OutputCollector(
            maxBytes: 8,
            spillMaxBytes: 1_000_000,
            label: "stdout",
            spillDirectory: dir,
            onFailure: (error, _) => reported.Add(error),
            openSpill: path =>
            {
                capturedPath = path;
                return new FailAfterWritesStream(
                    new FileStream(path, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.Read,
                    }),
                    failAfter: 1);
            });
        try
        {
            collector.Push(System.Text.Encoding.UTF8.GetBytes(new string('a', 8)));
            // 溢出触发 open：backlog 写成功（第 1 次），本 chunk 追加失败（第 2 次）。
            collector.Push(System.Text.Encoding.UTF8.GetBytes(new string('b', 8)));

            Assert.NotNull(capturedPath);
            Assert.False(File.Exists(capturedPath));
            Assert.Null(collector.ReadFrom(0).SpillPath);
            Assert.Single(reported);

            collector.Push(System.Text.Encoding.UTF8.GetBytes(new string('c', 8)));
            Assert.Single(reported);
            var read = collector.ReadFrom(0);
            Assert.Equal(new string('c', 8), read.Text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Failed_open_never_publishes_or_deletes_spill_path()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        string? requested = null;
        var reported = 0;
        using var collector = new OutputCollector(
            maxBytes: 8,
            spillMaxBytes: 1_000_000,
            label: "stdout",
            spillDirectory: dir,
            onFailure: (_, _) => reported++,
            openSpill: path =>
            {
                requested = path;
                // 模拟别进程抢先创建的同名文件撞上 FileMode.CreateNew（EEXIST）。
                File.WriteAllText(path, "planted");
                throw new IOException("simulated EEXIST");
            });
        try
        {
            collector.Push(System.Text.Encoding.UTF8.GetBytes(new string('q', 32)));

            var read = collector.ReadFrom(0);
            Assert.Null(read.SpillPath);
            Assert.NotNull(requested);
            Assert.True(File.Exists(requested));
            Assert.Equal("planted", File.ReadAllText(requested));
            Assert.Equal(1, reported);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Drain_continues_and_subprocess_completes_after_spill_failure()
    {
        // spill 目录是已删除路径：open 失败不能中断 drain，子进程不因满管道阻塞。
        var removed = Directory.CreateTempSubdirectory().FullName;
        Directory.Delete(removed);
        var reports = 0;
        await using var runtime = new LocalSubprocessRuntime(
            spillDirectoryOverride: removed,
            spillFailureReporter: (_, _) => Interlocked.Increment(ref reports));
        var argv = OperatingSystem.IsWindows()
            ? new[] { "cmd.exe", "/d", "/c", "for /l %i in (1,1,3000) do @echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx" }
            : new[] { "/bin/sh", "-c", "yes xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx | head -n 3000" };
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            argv,
            Cwd,
            new SubprocessStdio(
                SubprocessStdinMode.Ignore,
                SubprocessOutputMode.Collect(1024, spillMaxBytes: 1_000_000),
                SubprocessOutputMode.Collect(1024, spillMaxBytes: 1_000_000)),
            graceMs: 5000));

        var outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, outcome.ExitCode);
        var read = handle.CollectedStdout!.ReadFrom(0);
        Assert.Null(read.SpillPath);
        Assert.True(read.Lossy);
        Assert.True(read.Text.Length > 0);
        Assert.Equal(1, Volatile.Read(ref reports));
    }

    /// <summary>在成功写满指定次数后以 IOException 拒绝追加的测试流。</summary>
    private sealed class FailAfterWritesStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _failAfter;
        private int _writes;

        public FailAfterWritesStream(Stream inner, int failAfter)
        {
            _inner = inner;
            _failAfter = failAfter;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
            => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void SetLength(long value) => _inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (++_writes > _failAfter)
            {
                throw new IOException("simulated append failure");
            }

            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (++_writes > _failAfter)
            {
                throw new IOException("simulated append failure");
            }

            _inner.Write(buffer);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Late_terminate_after_handle_completion_does_not_signal_process_group()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", "exit 0"],
            Cwd,
            Collect(),
            graceMs: 100));
        var outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, outcome.ExitCode);
        Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));

        var signalled = 0;
        var previousKill = LocalSubprocessRuntime.KillSyscall;
        LocalSubprocessRuntime.KillSyscall = (pid, sig) =>
        {
            if (sig != 0)
            {
                Interlocked.Increment(ref signalled);
            }

            return previousKill(pid, sig);
        };

        try
        {
            handle.Terminate();
            Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));
            Assert.Equal(0, Volatile.Read(ref signalled));
        }
        finally
        {
            LocalSubprocessRuntime.KillSyscall = previousKill;
        }
    }

    [Fact]
    public async Task Terminate_after_command_exit_still_delivers_the_pipe_tail_once()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // #1401 06.16：主命令退出不等于输出排空结束。同组后代仍持有 stdout，
        // 它在 TERM 时冲刷末段再继续存活；重复 Terminate 只认领一次升级，
        // 读泵按原限时策略读完后代的末段，归属回收不早于排空。
        var token = Guid.NewGuid().ToString("N");
        var goneFile = Path.Combine(Cwd, $".longe-tail-{token}.gone");
        var termFile = Path.Combine(Cwd, $".longe-tail-{token}.term");
        var script = $"""
            /bin/sh -c 'trap "printf tail-on-term; printf term >> .longe-tail-{token}.term" TERM
              while kill -0 "$1" 2>/dev/null; do /bin/sleep 0.02; done
              printf main-gone > .longe-tail-{token}.gone
              while :; do /bin/sleep 0.02; done' tail-writer "$$" &
            printf head
            exit 0
            """;

        ISubprocessHandle handle = null!;
        string? tailAtOwnershipRelease = null;
        try
        {
            await using var runtime = new LocalSubprocessRuntime();
            using var subscription = runtime.Observe(observation =>
            {
                if (observation.Kind == ProcessOwnershipObservationKind.Closed)
                {
                    tailAtOwnershipRelease = handle.CollectedStdout?.ReadFrom(0).Text;
                }
            });
            handle = runtime.Spawn(new SubprocessSpawnSpec(
                ["/bin/sh", "-c", script],
                Cwd,
                Collect(),
                graceMs: 100));

            await WaitForOutputAsync(handle, "head");
            await WaitForFileAsync(goneFile);
            Assert.False(handle.Done.IsCompleted, "the handle settled before the remaining pipe writers were resolved");

            handle.Terminate();
            handle.Terminate();

            await handle.Done.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(await handle.WaitForExitAsync(new CancellationTokenSource(5000).Token));

            // 升级只认领一次：TERM trap 每次都追加一条记录，重复终止不得再加一条。
            Assert.Equal("term", await File.ReadAllTextAsync(termFile));

            // 允许交付的末段（后代在 TERM 中冲刷的输出）仍归到原任务。
            var tail = handle.CollectedStdout!.ReadFrom(0).Text;
            Assert.Contains("head", tail, StringComparison.Ordinal);
            Assert.Contains("tail-on-term", tail, StringComparison.Ordinal);

            // 归还归属发生在排空之后：Closed 观测时末段已经在收集器里。
            Assert.Contains("tail-on-term", tailAtOwnershipRelease ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            handle?.Terminate();
            try { await handle!.WaitForExitAsync(new CancellationTokenSource(5000).Token); }
            catch (Exception) { }
            File.Delete(goneFile);
            File.Delete(termFile);
        }
    }

    [Fact]
    public void OutputCollector_clamps_out_of_range_cursor_and_preserves_utf8_boundaries()
    {
        using var collector = new OutputCollector(maxBytes: 6, spillMaxBytes: null, label: "stdout");

        // Split 3-byte UTF-8 '€' (0xE2 0x82 0xAC) across two pushes.
        collector.Push([0x41, 0xE2, 0x82]);
        var first = collector.ReadFrom(0);
        Assert.Equal("A", first.Text);
        Assert.Equal(1, first.NextOffset);
        Assert.False(first.Lossy);

        // Out-of-range cursor beyond total returns empty slice without throwing.
        var beyond = collector.ReadFrom(999);
        Assert.Equal(string.Empty, beyond.Text);
        Assert.Equal(3, beyond.NextOffset);
        Assert.False(beyond.Lossy);

        // Completing the codepoint advances from the held-back offset cleanly.
        collector.Push([0xAC, 0x42]);
        var second = collector.ReadFrom(first.NextOffset);
        Assert.Equal("€B", second.Text);
        Assert.Equal(5, second.NextOffset);
        Assert.DoesNotContain('\uFFFD', second.Text);

        // Head-trimming across a multi-byte UTF-8 character trims orphan leading continuation bytes:
        // Pushing 3 bytes ("CDE") brings total to 8 (> maxBytes 6), dropping 2 bytes ('A' + 0xE2)
        // and leaving orphan continuation bytes (0x82, 0xAC) before "BCDE".
        collector.Push([0x43, 0x44, 0x45]);
        var trimmed = collector.ReadFrom(0);
        Assert.True(trimmed.Lossy);
        Assert.DoesNotContain('\uFFFD', trimmed.Text);
        Assert.Equal("BCDE", trimmed.Text);
    }

    private static string? FindPython3()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, "python3");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var fallback in new[] { "/usr/bin/python3", "/usr/local/bin/python3", "/opt/homebrew/bin/python3" })
        {
            if (File.Exists(fallback))
            {
                return fallback;
            }
        }

        return null;
    }

    /// <summary>只在 Windows 上执行的测试；其他系统显式登记跳过（#125）。</summary>
    private sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Windows only: named control pipe test.";
            }
        }
    }

    /// <summary>Unix 且本机存在 python3 时执行；缺失时显式登记跳过，不静默 return（#125）。</summary>
    private sealed class UnixPython3FactAttribute : FactAttribute
    {
        public UnixPython3FactAttribute()
        {
            if (OperatingSystem.IsWindows())
            {
                Skip = "Unix only: AF_UNIX spawn handshake test.";
            }
            else if (FindPython3() is null)
            {
                Skip = "python3 not found on PATH or standard directories.";
            }
        }
    }
}
