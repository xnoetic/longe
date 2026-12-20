using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Cordis;
using Longe.Core;
using Longe.Core.Session;
using Longe.Fs;
using Longe.Http;
using Longe.LocalStorage;
using Longe.Subprocess;

namespace Longe.Sandbox.Local.Tests;

public sealed class LandlockAndProbeTests : IDisposable
{
    private static readonly HttpChildEnvironmentPolicy DefaultChildEnvironment =
        HttpEgressPolicy.CaptureDefault().ChildEnvironment;

    private readonly string _root = SandboxFixtureDirectory.Create("longe-landlock-ws-");
    private readonly string _outside = SandboxFixtureDirectory.Create("longe-landlock-outside-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_outside, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Landlock_availability_requires_linux_abi_at_least_3_helper_and_probe()
    {
        Assert.False(LandlockProfile.EvaluateAvailability(
            isLinux: false, kernelAbi: 4, helperExists: true, probeSucceeded: true).Available);

        var disabled = LandlockProfile.EvaluateAvailability(
            isLinux: true, kernelAbi: null, helperExists: true, probeSucceeded: false, detail: "errno=95");
        Assert.False(disabled.Available);
        Assert.Null(disabled.Abi);
        Assert.Contains("does not enforce Landlock", disabled.Reason, StringComparison.Ordinal);

        foreach (var olderAbi in new[] { 0, 1, 2 })
        {
            var old = LandlockProfile.EvaluateAvailability(
                isLinux: true, kernelAbi: olderAbi, helperExists: true, probeSucceeded: true);
            Assert.False(old.Available);
            Assert.Equal(olderAbi, old.Abi);
            Assert.Contains($"ABI v{olderAbi}", old.Reason, StringComparison.Ordinal);
            Assert.Contains("ABI v3", old.Reason, StringComparison.Ordinal);
        }

        var missingHelper = LandlockProfile.EvaluateAvailability(
            isLinux: true, kernelAbi: 4, helperExists: false, probeSucceeded: false, helperPath: "/opt/longe/longe-landlock-run");
        Assert.False(missingHelper.Available);
        Assert.Equal(4, missingHelper.Abi);

        var probeFailed = LandlockProfile.EvaluateAvailability(
            isLinux: true, kernelAbi: 4, helperExists: true, probeSucceeded: false, detail: "EPERM");
        Assert.False(probeFailed.Available);
        Assert.Equal(4, probeFailed.Abi);

        foreach (var validAbi in new[] { 3, 4, 5, 6 })
        {
            var ok = LandlockProfile.EvaluateAvailability(
                isLinux: true, kernelAbi: validAbi, helperExists: true, probeSucceeded: true, helperPath: "/opt/longe/longe-landlock-run");
            Assert.True(ok.Available);
            Assert.Equal(validAbi, ok.Abi);
        }

        // 非 Linux 构建严禁在输出目录产出 macOS Mach-O 桩二进制 longe-landlock-run。
        if (!OperatingSystem.IsLinux())
        {
            Assert.False(File.Exists(LandlockProfile.ResolveHelperPath()));
        }
    }

    [Fact]
    public async Task Restricted_policy_fails_closed_without_executing_when_landlock_abi_is_below_3()
    {
        var older = LandlockProfile.EvaluateAvailability(
            isLinux: true,
            kernelAbi: 2,
            helperExists: true,
            probeSucceeded: false);
        var detector = () => new NativeConfinementStatus(
            NativeConfinementBackend.None,
            older.HelperPath,
            older.Reason);

        var ctorError = Assert.Throws<SandboxException>(() => new SandboxedSubprocessRuntime(
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.None, _root),
            detector,
            DefaultChildEnvironment));
        Assert.Equal(SandboxErrorCodes.Unavailable, ctorError.Code);
        Assert.Contains("ABI v2", ctorError.Message, StringComparison.Ordinal);

        // 先以 DangerFullAccess 构造，再通过单次覆盖策略请求受限执行：同样不得启动子进程。
        var marker = Path.Combine(_root, "must-not-exist.txt");
        await using var runtime = new SandboxedSubprocessRuntime(
            new SandboxState(SandboxPolicy.DangerFullAccess, SandboxEnforcement.None, _root),
            detector,
            DefaultChildEnvironment);
        var spawnError = await Assert.ThrowsAsync<SandboxException>(() =>
            runtime.PrepareLaunch(
                ["/bin/sh", "-c", $"printf ran > '{marker}'"],
                _root,
                policy: SandboxPolicy.ReadOnly).AsTask());
        Assert.Equal(SandboxErrorCodes.Unavailable, spawnError.Code);
        Assert.Contains("ABI v2", spawnError.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Landlock_backend_builds_narrow_system_read_roots_without_root_slash_and_enables_deny_net()
    {
        if (OperatingSystem.IsWindows()) return;

        await using var context = new Context();
        await context.Plugin(new InMemorySessionPlugin()).Completion;
        var sessionId = SessionId.Create();
        var session = context.Require<ISessionFactory>()
            .Create(sessionId, header: new SessionHeader(sessionId, 1, cwd: _root));
        using var ambient = AmbientSession.Bind(session);

        var scopes = new SessionSandboxScopes();
        var policyState = new SessionSandboxPolicyState(SandboxPolicy.WorkspaceWrite);
        var sandboxState = new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.Complete, _root);
        var state = new SessionSandboxState(
            policyState,
            sandboxState,
            scopes,
            () => new NativeConfinementStatus(
                NativeConfinementBackend.Landlock,
                "/opt/longe/longe-landlock-run",
                "Linux Landlock ABI v4 enforced"));

        var canonicalRoot = SandboxState.CanonicalizeRoot(_root);
        var canonicalOutside = SandboxState.CanonicalizeRoot(_outside);

        await using var runtime = new SandboxedSubprocessRuntime(state, DefaultChildEnvironment);
        using (var launch = await runtime.PrepareLaunch(["/bin/sh", "-c", "true"], _root))
        {
            Assert.Equal("/opt/longe/longe-landlock-run", launch.Argv[0]);
            Assert.Contains("--deny-net", launch.Argv);
            Assert.Equal(SandboxEnforcement.Complete, launch.Enforcement);
            Assert.Contains("permission denied", launch.DenialSignatures);
            var rule = Assert.Single(launch.RunnerFailureRules);
            Assert.Equal([125], rule.AllowedExitCodes);
            Assert.Equal(["landlock-run: "], rule.FatalSignatures);

            var pairs = ParseLandlockPathGrants(launch.Argv);
            // 严禁赋予全盘 --ro /，确保家目录与其它私有路径在内核层不可读。
            Assert.DoesNotContain(("--ro", "/"), pairs);
            Assert.DoesNotContain(("--ro", canonicalOutside), pairs);
            Assert.DoesNotContain(("--rw", canonicalOutside), pairs);
            Assert.Contains(("--ro", canonicalRoot), pairs);
            Assert.Contains(("--rw", canonicalRoot), pairs);
        }

        // 收窄域 + read-only 覆盖：有效可写根为空（只保留 /dev/null），且同样携带 --deny-net。
        scopes.Register(session, new SessionSandboxScope(
            readRoots: [canonicalRoot],
            writeRoots: [canonicalRoot],
            environment: new Dictionary<string, string> { ["HOME"] = canonicalRoot }));
        try
        {
            using var readOnlyScoped = await runtime.PrepareLaunch(
                ["/bin/sh", "-c", "true"],
                _root,
                policy: SandboxPolicy.ReadOnly);
            Assert.Contains("--deny-net", readOnlyScoped.Argv);
            var pairs = ParseLandlockPathGrants(readOnlyScoped.Argv);
            Assert.Contains(("--ro", canonicalRoot), pairs);
            Assert.DoesNotContain(("--rw", canonicalRoot), pairs);
        }
        finally
        {
            scopes.Clear(session);
        }
    }

    private static List<(string Flag, string Path)> ParseLandlockPathGrants(IReadOnlyList<string> argv)
    {
        var pairs = new List<(string Flag, string Path)>();
        for (var i = 1; i < argv.Count && argv[i] != "--"; i++)
        {
            if (argv[i] is "--ro" or "--rw" && i + 1 < argv.Count)
            {
                pairs.Add((argv[i], argv[i + 1]));
                i++;
            }
        }

        return pairs;
    }

    [Fact]
    public async Task Disallowing_danger_full_access_fails_closed_across_session_and_non_session_surfaces()
    {
        var stateConfig = new SandboxStateConfig
        {
            Policy = "danger-full-access",
            WorkspaceRoot = _root,
            AllowDangerFullAccess = false,
        };
        var stateResults = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(
            stateConfig, new ValidationContext(stateConfig), stateResults, validateAllProperties: true));

        var policyConfig = new SandboxPolicyConfig
        {
            Mode = "danger-full-access",
            AllowDangerFullAccess = false,
        };
        var policyResults = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(
            policyConfig, new ValidationContext(policyConfig), policyResults, validateAllProperties: true));

        var defaultConfig = new SandboxStateConfig
        {
            Policy = "danger-full-access",
            WorkspaceRoot = _root,
        };
        Assert.True(Validator.TryValidateObject(
            defaultConfig, new ValidationContext(defaultConfig), [], validateAllProperties: true));

        var startupRejected = Assert.Throws<SandboxException>(() => new SandboxState(
            SandboxPolicy.DangerFullAccess,
            SandboxEnforcement.None,
            _root,
            allowDangerFullAccess: false));
        Assert.Equal(SandboxErrorCodes.Unavailable, startupRejected.Code);

        var guardedState = new SandboxState(
            SandboxPolicy.ReadOnly,
            SandboxEnforcement.Complete,
            _root,
            allowDangerFullAccess: false);
        await guardedState.EscalateAsync(SandboxPolicy.WorkspaceWrite);
        var escalateRejected = await Assert.ThrowsAsync<SandboxException>(
            () => guardedState.EscalateAsync(SandboxPolicy.DangerFullAccess).AsTask());
        Assert.Equal(SandboxErrorCodes.Unavailable, escalateRejected.Code);

        // 非会话 SandboxedSubprocessRuntime(ISandboxState, ..., policyConfig) 即使 state 自身 AllowDangerFullAccess=true，
        // 只要 policyConfig.AllowDangerFullAccess=false，构造与单次覆盖都必须失败关闭。
        var detector = () => new NativeConfinementStatus(
            NativeConfinementBackend.Landlock,
            "/opt/longe/longe-landlock-run",
            "simulated");
        var unguardedDfaState = new SandboxState(
            SandboxPolicy.DangerFullAccess,
            SandboxEnforcement.None,
            _root,
            allowDangerFullAccess: true);
        var nonSessionCtorRejected = Assert.Throws<SandboxException>(() => new SandboxedSubprocessRuntime(
            unguardedDfaState,
            detector,
            DefaultChildEnvironment,
            policyConfig: new SandboxPolicyConfig { Mode = "workspace-write", AllowDangerFullAccess = false }));
        Assert.Equal(SandboxErrorCodes.Unavailable, nonSessionCtorRejected.Code);

        var unguardedWwState = new SandboxState(
            SandboxPolicy.WorkspaceWrite,
            SandboxEnforcement.Complete,
            _root,
            allowDangerFullAccess: true);
        await using (var nonSessionRuntime = new SandboxedSubprocessRuntime(
            unguardedWwState,
            detector,
            DefaultChildEnvironment,
            policyConfig: new SandboxPolicyConfig { Mode = "workspace-write", AllowDangerFullAccess = false }))
        {
            var nonSessionOverrideRejected = await Assert.ThrowsAsync<SandboxException>(
                () => nonSessionRuntime.PrepareLaunch(["/bin/sh"], _root, policy: SandboxPolicy.DangerFullAccess).AsTask());
            Assert.Equal(SandboxErrorCodes.Unavailable, nonSessionOverrideRejected.Code);
        }

        // SandboxStatePlugin 联动 Context 中的 ISandboxPolicyState.AllowDangerFullAccess=false。
        await using var context = new Context();
        await context.Plugin(new InMemorySessionPlugin()).Completion;
        await context.Plugin(new SandboxPolicyPlugin(SandboxPolicy.WorkspaceWrite, allowDangerFullAccess: false)).Completion;
        await context.Plugin(new SandboxStatePlugin(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.Complete, _root, allowDangerFullAccess: true)).Completion;
        var resolvedState = context.Require<ISandboxState>();
        Assert.False(resolvedState.AllowDangerFullAccess);
        await Assert.ThrowsAsync<SandboxException>(
            () => resolvedState.EscalateAsync(SandboxPolicy.DangerFullAccess).AsTask());

        var sessionId = SessionId.Create();
        var session = context.Require<ISessionFactory>()
            .Create(sessionId, header: new SessionHeader(sessionId, 1, cwd: _root));
        using var ambient = AmbientSession.Bind(session);

        var guardedPolicies = context.Require<ISandboxPolicyState>();
        var setRejected = await Assert.ThrowsAsync<SandboxException>(
            () => guardedPolicies.SetPolicyAsync(session, SandboxPolicy.DangerFullAccess).AsTask());
        Assert.Equal(SandboxErrorCodes.Unavailable, setRejected.Code);

        var sessionState = new SessionSandboxState(
            guardedPolicies,
            guardedState,
            new SessionSandboxScopes(),
            detector);
        await using var runtime = new SandboxedSubprocessRuntime(sessionState, DefaultChildEnvironment);
        var overrideRejected = await Assert.ThrowsAsync<SandboxException>(
            () => runtime.PrepareLaunch(["/bin/sh"], _root, policy: SandboxPolicy.DangerFullAccess).AsTask());
        Assert.Equal(SandboxErrorCodes.Unavailable, overrideRejected.Code);
    }

    [Fact]
    public async Task Sandbox_probe_rejects_commit_spoofing_requires_embedded_commit_and_reports_honest_network_status()
    {
        const string validSha = "0123456789abcdef0123456789abcdef01234567";
        Assert.True(SandboxProbe.EvaluatePassed(validSha, "landlock", 3, fsDenied: true, readDenied: true, shellDenied: true));
        Assert.True(SandboxProbe.EvaluatePassed(validSha, "landlock", 4, fsDenied: true, readDenied: true, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed("unknown", "landlock", 4, fsDenied: true, readDenied: true, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed(null, "landlock", 4, fsDenied: true, readDenied: true, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed(validSha, "none", 4, fsDenied: true, readDenied: true, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed(validSha, "landlock", 2, fsDenied: true, readDenied: true, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed(validSha, "landlock", null, fsDenied: true, readDenied: true, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed(validSha, "landlock", 4, fsDenied: false, readDenied: true, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed(validSha, "landlock", 4, fsDenied: true, readDenied: false, shellDenied: true));
        Assert.False(SandboxProbe.EvaluatePassed(validSha, "landlock", 4, fsDenied: true, readDenied: true, shellDenied: false));

        // 1) 拒绝 --commit CLI 伪造参数。
        await using (var spoofOut = new StringWriter())
        await using (var spoofErr = new StringWriter())
        {
            var spoofExit = await SandboxProbe.RunCliAsync(
                ["probe", "--json", "--commit", validSha],
                spoofOut,
                spoofErr);
            Assert.Equal(2, spoofExit);
            Assert.Contains("unknown option '--commit'", spoofErr.ToString(), StringComparison.Ordinal);
        }

        // 2) 当程序集缺少内嵌提交 SHA 时，verifiedCommit 为 "unknown"，passed 必为 false 且带诊断原因。
        var unversionedAssembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Longe.Sandbox.UnversionedProbeTest"),
            AssemblyBuilderAccess.Run);
        var unversionedOutcome = await SandboxProbe.RunForTestAsync([unversionedAssembly]);
        Assert.Equal("unknown", unversionedOutcome.Receipt.VerifiedCommit);
        Assert.False(unversionedOutcome.Passed);
        Assert.False(unversionedOutcome.Receipt.Passed);
        Assert.Equal("missing-embedded-verified-commit", unversionedOutcome.Receipt.Reason);
        Assert.NotEqual(0, unversionedOutcome.ExitCode);

        // 3) 真实 CLI 运行：严格从编译嵌入元数据读取 40 位提交号，绝不依赖 cwd git 仓库。
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await SandboxProbe.RunCliAsync(["probe", "--json"], stdout, stderr);
        var rawJson = stdout.ToString();
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        Assert.Equal("longe-sandbox-probe/v1", root.GetProperty("schema").GetString());
        var verifiedCommit = root.GetProperty("verifiedCommit").GetString();
        Assert.True(SandboxProbe.IsValidCommitSha(verifiedCommit), $"expected 40-hex embedded commit, got '{verifiedCommit}'");
        Assert.Equal(JsonValueKind.Null, root.GetProperty("tag").ValueKind);
        // Landlock 不管制 UDP，因此完整网络隔离恒诚实报告 false。
        Assert.False(root.GetProperty("networkConfined").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("details").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("kernel").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("generatedAt").GetString()));

        var checks = root.GetProperty("checks").EnumerateArray().ToArray();
        Assert.Equal(3, checks.Length);
        Assert.Equal("write-outside-root", checks[0].GetProperty("name").GetString());
        Assert.Equal("read-private-path", checks[1].GetProperty("name").GetString());
        Assert.Equal("child-write-outside-root", checks[2].GetProperty("name").GetString());

        var hostname = Environment.MachineName;
        if (hostname.Length >= 4)
        {
            Assert.DoesNotContain(hostname, rawJson, StringComparison.OrdinalIgnoreCase);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
        {
            Assert.DoesNotContain(userProfile, rawJson, StringComparison.OrdinalIgnoreCase);
        }

        if (OperatingSystem.IsLinux() && LandlockProfile.CurrentAvailability.Available)
        {
            Assert.Equal(0, exitCode);
            Assert.True(root.GetProperty("passed").GetBoolean());
            Assert.Equal("landlock", root.GetProperty("provider").GetString());
            var abi = root.GetProperty("landlockAbi").GetInt32();
            Assert.True(abi >= LandlockProfile.MinimumAbi);
            Assert.Equal(abi >= LandlockProfile.NetworkTcpMinimumAbi, root.GetProperty("tcpConfined").GetBoolean());
            Assert.Contains("udp-unconfined", root.GetProperty("details").GetString(), StringComparison.Ordinal);
            Assert.True(root.GetProperty("fsDenied").GetBoolean());
            Assert.True(root.GetProperty("shellDenied").GetBoolean());
            Assert.All(checks, c => Assert.True(c.GetProperty("denied").GetBoolean()));
        }
        else
        {
            Assert.NotEqual(0, exitCode);
            Assert.False(root.GetProperty("passed").GetBoolean());
            Assert.False(root.GetProperty("fsDenied").GetBoolean());
            Assert.False(root.GetProperty("shellDenied").GetBoolean());
            Assert.All(checks, c => Assert.False(c.GetProperty("denied").GetBoolean()));
        }
    }

    [LinuxLandlockFact]
    public async Task Linux_landlock_confines_reads_and_writes_across_direct_and_grandchild_processes()
    {
        await using var runtime = new SandboxedSubprocessRuntime(
            new SandboxState(
                SandboxPolicy.WorkspaceWrite,
                SandboxEnforcement.Complete,
                _root,
                allowDangerFullAccess: false),
            DefaultChildEnvironment);

        var allowedFile = Path.Combine(_root, "allowed.txt");
        var okHandle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", "printf ok > \"$1\" && : < \"$1\" && printf '' > \"$1\"", "sh", allowedFile],
            _root,
            SubprocessStdio.Collect(16 * 1024),
            graceMs: 500));
        Assert.Equal(0, (await okHandle.Done.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode);

        // 直接子进程越界截断与读取私有目录文件均被拒绝。
        var precreatedOutside = Path.Combine(_outside, "existing.txt");
        await File.WriteAllTextAsync(precreatedOutside, "immutable");
        var truncateHandle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", ": > \"$1\"", "sh", precreatedOutside],
            _root,
            SubprocessStdio.Collect(16 * 1024),
            graceMs: 500));
        Assert.NotEqual(0, (await truncateHandle.Done.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode);
        Assert.Equal("immutable", await File.ReadAllTextAsync(precreatedOutside));

        var readOutsideHandle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", ": < \"$1\"", "sh", precreatedOutside],
            _root,
            SubprocessStdio.Collect(16 * 1024),
            graceMs: 500));
        Assert.NotEqual(0, (await readOutsideHandle.Done.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode);

        // 孙进程继承同一 Landlock 规则集，越界写同样被拒绝。
        var grandchildTarget = Path.Combine(_outside, "grandchild.txt");
        var grandchildHandle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", "/bin/sh -c 'printf escaped > \"$1\"' sh \"$1\"", "sh", grandchildTarget],
            _root,
            SubprocessStdio.Collect(16 * 1024),
            graceMs: 500));
        Assert.NotEqual(0, (await grandchildHandle.Done.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode);
        Assert.False(File.Exists(grandchildTarget));
    }

    private sealed class LinuxLandlockFactAttribute : FactAttribute
    {
        public LinuxLandlockFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || !LandlockProfile.CurrentAvailability.Available)
            {
                Skip = "Linux Landlock only: requires a Linux kernel with Landlock ABI support.";
            }
        }
    }
}
