using Longe.Subprocess;

namespace Longe.Subprocess.Local.Tests;

/// <summary>
/// #198：OS resource envelope 的逐 gate 验收——每项都用真实 spawn 兑现：
/// POSIX 走 longe-spawn-group 的 fork→setrlimit→exec 路径，Windows 走 Job
/// Object。ulimit 读回的是子进程内部观察值，是 envelope 已落地的直接证据；
/// 不支持的 ceiling 必须在 spawn 前拒绝，绝不产出未设防进程。
/// </summary>
public class EnvelopeTests
{
    private static string Cwd => Path.GetTempPath();

    private static SubprocessStdio Collect(int maxBytes = 64 * 1024)
        => SubprocessStdio.Collect(maxBytes);

    [Fact]
    public async Task Nofile_and_core_ceilings_are_observed_inside_the_child()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows 没有 nofile/core 的 job 对应物——契约测试覆盖 fail-closed。
            Assert.False(new LocalSubprocessRuntime().EnvelopeSupport.FileDescriptors);
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", "ulimit -n; ulimit -c"],
            Cwd,
            Collect(),
            graceMs: 1000,
            envelope: new ProcessResourceEnvelope(
                maxFileDescriptors: 64,
                maxCoreFileBytes: 0)));
        var outcome = await handle.Done;

        Assert.Equal(0, outcome.ExitCode);
        var lines = handle.CollectedStdout!.ReadFrom(0).Text
            .Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("64", lines[0]);
        Assert.Equal("0", lines[1]);
    }

    [Fact]
    public async Task Address_space_ceiling_is_observed_inside_the_child()
    {
        if (OperatingSystem.IsWindows())
        {
            // Job 的 commit limit 由 worker 侧 QueryInformationJobObject 覆盖；
            // 这里只断言平台声明，不用 cmd 观察近似物冒充 rlimit 证据。
            Assert.True(new LocalSubprocessRuntime().EnvelopeSupport.AddressSpace);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            // Darwin 接受 setrlimit(RLIMIT_AS) 但内核从不兑现——声明不支持即可证模式。
            Assert.False(new LocalSubprocessRuntime().EnvelopeSupport.AddressSpace);
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", "ulimit -v"],
            Cwd,
            Collect(),
            graceMs: 1000,
            envelope: new ProcessResourceEnvelope(maxAddressSpaceBytes: 8L << 30)));
        var outcome = await handle.Done;

        Assert.Equal(0, outcome.ExitCode);
        // ulimit -v 以 KiB 报告：8 GiB = 8388608。
        Assert.Equal("8388608", handle.CollectedStdout!.ReadFrom(0).Text.Trim());
    }

    [Fact]
    public async Task Cpu_time_ceiling_kills_a_busy_loop()
    {
        await using var runtime = new LocalSubprocessRuntime();
        var spec = OperatingSystem.IsWindows()
            ? new SubprocessSpawnSpec(
                // cmd 的 for /l 步长 0 = 无限忙循环；job 的 per-process user-time
                // ceiling 触发后内核直接终止进程。
                ["cmd.exe", "/d", "/c", "for /l %i in (1,0,1) do @set /a _=1"],
                Cwd,
                Collect(),
                graceMs: 500,
                envelope: new ProcessResourceEnvelope(maxCpuTimeSeconds: 1))
            : new SubprocessSpawnSpec(
                ["/bin/sh", "-c", "while :; do :; done"],
                Cwd,
                Collect(),
                graceMs: 500,
                envelope: new ProcessResourceEnvelope(maxCpuTimeSeconds: 1));

        var handle = runtime.Spawn(spec);
        var outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(15));

        // POSIX 上是 SIGXCPU 信号死亡 → ExitCode 为 null；Windows job kill 同样非 0。
        Assert.False(outcome.Succeeded, "CPU ceiling 必须真正终止忙循环进程");
    }

    [Fact]
    public async Task Descriptor_ceiling_actually_denies_new_opens()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.False(new LocalSubprocessRuntime().EnvelopeSupport.FileDescriptors);
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        // 双侧边界探针：fd 15 信息性观察、fd 16 必须被拒。cap=16 时 dup2 到 16
        // 必然 EBADF——这是唯一的判别腿（正确 cap 下「leaked-16」不可能出现）。
        // fd 15 腿只作信息：macOS 上 exec 后的进程已占住若干 fd（dyld 等），
        // open() 会直接 EMFILE 同样打印 blocked-15，两种结果都与 cap=16 一致；
        // 上限的精确值由 ulimit 读回测试负责。用 /bin/bash 而不是 /bin/sh：
        // dash 把 fd≥10 的重定向静默丢弃，且 exec 是 POSIX special builtin，
        // 其重定向失败直接杀死 shell（rc=127），两种行为都掩盖 deny 证据；
        // /bin/true 是普通外部命令，重定向失败只让命令本身非零返回。
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/bash", "-c",
             "if /bin/true 15< /dev/null; then echo ok-15; else echo blocked-15; fi; " +
             "if /bin/true 16< /dev/null 2>/dev/null; then echo leaked-16; else echo denied-16; fi"],
            Cwd,
            Collect(),
            graceMs: 1000,
            envelope: new ProcessResourceEnvelope(maxFileDescriptors: 16)));
        var outcome = await handle.Done;

        Assert.Equal(0, outcome.ExitCode);
        var lines = handle.CollectedStdout!.ReadFrom(0).Text
            .Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines[0] is "ok-15" or "blocked-15", $"fd15 leg: {lines[0]}");
        Assert.DoesNotContain("leaked-16", lines);
        Assert.Contains("denied-16", lines);
    }

    [Fact]
    public async Task Unsupported_ceiling_refuses_the_spawn_before_any_child()
    {
        await using var runtime = new LocalSubprocessRuntime();

        // 每个平台各挑一个声明不支持的字段：macOS=AddressSpace、Windows=FileDescriptors、
        // 其它 Unix 全部支持则用 None-support stub 行使同一条拒绝路径。
        ProcessResourceEnvelope envelope;
        string field;
        if (OperatingSystem.IsMacOS())
        {
            envelope = new ProcessResourceEnvelope(maxAddressSpaceBytes: 1L << 20);
            field = nameof(ProcessResourceEnvelope.MaxAddressSpaceBytes);
        }
        else if (OperatingSystem.IsWindows())
        {
            envelope = new ProcessResourceEnvelope(maxFileDescriptors: 64);
            field = nameof(ProcessResourceEnvelope.MaxFileDescriptors);
        }
        else
        {
            envelope = new ProcessResourceEnvelope(maxCoreFileBytes: 0);
            field = nameof(ProcessResourceEnvelope.MaxCoreFileBytes);
            var stub = new NoneSupportRuntime();
            var refusal = Assert.Throws<SubprocessSpawnException>(() => stub.Spawn(
                new SubprocessSpawnSpec(["/bin/echo", "x"], Cwd, Collect(), graceMs: 1000, envelope: envelope)));
            Assert.Contains(field, refusal.Message);
            Assert.False(stub.Spawned, "不支持 envelope 的 runtime 不得产出任何进程");
            return;
        }

        var ex = Assert.Throws<SubprocessSpawnException>(() => runtime.Spawn(
            new SubprocessSpawnSpec(["/bin/echo", "x"], Cwd, Collect(), graceMs: 1000, envelope: envelope)));
        Assert.Contains(field, ex.Message);
        Assert.Contains("refused", ex.Message);
    }

    [Fact]
    public async Task Envelope_spec_never_leaks_into_the_child_environment()
    {
        if (OperatingSystem.IsWindows())
        {
            // LONGE_SPAWN_LIMITS 只在 Unix helper 路径存在；Windows 用 Job Object。
            return;
        }

        await using var runtime = new LocalSubprocessRuntime();
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/usr/bin/env"],
            Cwd,
            Collect(),
            graceMs: 1000,
            envelope: new ProcessResourceEnvelope(maxCoreFileBytes: 0)));
        var outcome = await handle.Done;

        Assert.Equal(0, outcome.ExitCode);
        Assert.DoesNotContain(
            "LONGE_SPAWN_LIMITS",
            handle.CollectedStdout!.ReadFrom(0).Text);
    }

    [LinuxOnlyFact]
    public async Task Request_above_the_hard_limit_reports_the_rlimit_stage()
    {
        // Linux 的 hard nofile 有限（典型 1048576）：请求 2^40 必 EPERM，
        // 且经 tagged stage 如实回传。macOS hard=unlimited 时同一请求合法，
        // Windows 无 nofile——两平台通过 LinuxOnlyFact 登记跳过，不静默 return（#125）。
        await using var runtime = new LocalSubprocessRuntime();
        var ex = Assert.Throws<SubprocessSpawnException>(() => runtime.Spawn(
            new SubprocessSpawnSpec(
                ["/bin/echo", "x"],
                Cwd,
                Collect(),
                graceMs: 1000,
                envelope: new ProcessResourceEnvelope(maxFileDescriptors: 1L << 40))));
        Assert.Contains("rlimit-nofile", ex.Message);
    }

    [Fact]
    public async Task Contract_coverage_check_names_every_missing_field()
    {
        var support = new SubprocessEnvelopeSupport(cpuTime: true, coreFileSize: true);
        var envelope = new ProcessResourceEnvelope(
            maxCpuTimeSeconds: 10,
            maxAddressSpaceBytes: 1L << 30,
            maxFileDescriptors: 32,
            maxCoreFileBytes: 0);

        var ex = Assert.Throws<SubprocessSpawnException>(
            () => support.RequireCoverage(envelope, "stub"));
        Assert.Contains(nameof(ProcessResourceEnvelope.MaxAddressSpaceBytes), ex.Message);
        Assert.Contains(nameof(ProcessResourceEnvelope.MaxFileDescriptors), ex.Message);
        Assert.DoesNotContain(nameof(ProcessResourceEnvelope.MaxCpuTimeSeconds), ex.Message);
        Assert.DoesNotContain(nameof(ProcessResourceEnvelope.MaxCoreFileBytes), ex.Message);
    }

    /// <summary>只在 Linux 上执行的测试；其他系统显式登记跳过（#125）。</summary>
    private sealed class LinuxOnlyFactAttribute : FactAttribute
    {
        public LinuxOnlyFactAttribute()
        {
            if (!OperatingSystem.IsLinux())
            {
                Skip = "Linux only: macOS hard nofile is unlimited and Windows has no RLIMIT_NOFILE.";
            }
        }
    }

    /// <summary>默认零支持声明：任何 envelope 都必须被拒绝且不得 spawn。</summary>
    private sealed class NoneSupportRuntime : ISubprocessRuntime
    {
        public bool Spawned { get; private set; }

        public ValueTask<string> ResolveExecutableAsync(
            string command,
            IReadOnlyDictionary<string, string?>? environment = null,
            CancellationToken cancellation = default)
            => ValueTask.FromResult(command);

        public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
        {
            SubprocessEnvelopeSupport.None.RequireCoverage(spec.Envelope, "none-support-stub");
            Spawned = true;
            throw new InvalidOperationException("unreachable");
        }
    }
}
