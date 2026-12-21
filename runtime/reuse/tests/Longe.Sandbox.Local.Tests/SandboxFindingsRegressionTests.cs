using Cordis;
using Longe.Core;
using Longe.Core.Session;
using Longe.Fs;
using Longe.Subprocess;

namespace Longe.Sandbox.Local.Tests;

/// <summary>
/// formal/lean/findings 下 sandbox 一组 finding 的复现回归：
/// 都不依赖 macOS seatbelt（进程准入门、环境覆写合并、CWT 工作区缓存、收窄域校验
/// 是纯进程内机制），在本机与全部 CI 平台都真实执行。
/// </summary>
public sealed class SandboxFindingsRegressionTests : IDisposable
{
    private readonly string _root = SandboxFixtureDirectory.Create("longe-finding-");
    private readonly string _outside = SandboxFixtureDirectory.Create("longe-finding-outside-");

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    [Fact]
    public void Unbound_enter_is_not_blocked_by_a_foreign_policy_transition()
    {
        // sandbox-unbound-enter-blocked：unbound spawn 解析的是 world 策略，
        // 与任何会话的 transition 无因果——会话 A 的变更窗口不得误拒 Enter(null)。
        var sessionA = CreateSession();
        using var change = SessionSandboxProcesses.PreparePolicyChange(
            sessionA, SandboxPolicy.ReadOnly, SandboxPolicy.WorkspaceWrite);

        using var unbound = SessionSandboxProcesses.Enter(null);

        // 变更会话自身仍被拒（state.Changing）；另一会话不受影响。
        var denied = Assert.Throws<SandboxException>(() => SessionSandboxProcesses.Enter(sessionA));
        Assert.Equal(SandboxErrorCodes.Unavailable, denied.Code);
        var sessionB = CreateSession();
        using var boundOther = SessionSandboxProcesses.Enter(sessionB);
    }

    [Fact]
    public async Task Spawn_environment_overrides_stick_to_the_prepared_scope()
    {
        // sandbox-spawn-env-scope-drift：env 覆写必须与烧进 launch 的文件边界同一次
        // 快照——prepare→spawn 之间 ambient 换会话或丢失，都不能换成别的 scope。
        var canonicalRoot = Longe.LocalStorage.LocalRealPath.Canonicalize(_root);
        var scopes = new SessionSandboxScopes();
        var state = new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.DangerFullAccess),
            new SandboxState(SandboxPolicy.DangerFullAccess, SandboxEnforcement.None, _root),
            scopes);
        await using var runtime = new SandboxedSubprocessRuntime(state);
        var sessionA = CreateSession();
        var sessionB = CreateSession();
        scopes.Register(sessionA, new SessionSandboxScope(
            readRoots: [canonicalRoot], writeRoots: [canonicalRoot],
            environment: new Dictionary<string, string> { ["LONGE_SBX_MARK"] = "scope-a" }));
        scopes.Register(sessionB, new SessionSandboxScope(
            readRoots: [canonicalRoot], writeRoots: [canonicalRoot],
            environment: new Dictionary<string, string> { ["LONGE_SBX_MARK"] = "scope-b" }));

        var argv = new[] { "/bin/sh", "-c", "printf '%s' \"$LONGE_SBX_MARK\"" };
        using (AmbientSession.Bind(sessionA))
        {
            var launch = await runtime.PrepareLaunch(argv, _root);
            using (AmbientSession.Bind(sessionB))
            {
                var process = runtime.SpawnPrepared(launch, new SubprocessSpawnSpec(
                    argv, _root, SubprocessStdio.Collect(4096), graceMs: 500));
                Assert.Equal(0, (await process.Done.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode);
                Assert.Equal("scope-a", process.CollectedStdout?.ReadFrom(0).Text ?? "");
            }
        }

        using (AmbientSession.Bind(sessionA))
        {
            var launch = await runtime.PrepareLaunch(argv, _root);
            // ambient 回落 null（AsyncLocal 丢失的另一面）：覆写仍应来自 prepare 的 scope。
            var process = runtime.SpawnPrepared(launch, new SubprocessSpawnSpec(
                argv, _root, SubprocessStdio.Collect(4096), graceMs: 500));
            Assert.Equal(0, (await process.Done.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode);
            Assert.Equal("scope-a", process.CollectedStdout?.ReadFrom(0).Text ?? "");
        }
    }

    [Fact]
    public void Workspace_resolution_does_not_pin_the_pre_finalization_fallback()
    {
        // sandbox-workspacefor-fallback-cache：Header.Cwd 未就绪期间的 provisional
        // default 不得被 ConditionalWeakTable 永久缓存——Header finalize 之后必须
        // 重新解析到会话真实 cwd。
        var state = new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.ReadOnly),
            new SandboxState(SandboxPolicy.ReadOnly, SandboxEnforcement.Complete, _root));
        var context = new Context();
        var id = SessionId.Create();
        var session = new InMemorySession(
            context, id, deferHeaderFinalization: true, requestedCwd: _outside);

        var early = state.Snapshot(session);
        var fallbackPath = Longe.LocalStorage.LocalRealPath.Canonicalize(_root);
        Assert.Equal(fallbackPath, early.WorkspaceRoot);

        session.FinalizeHeader(new SessionHeader(id, 1, cwd: _outside));
        var late = state.Snapshot(session);
        Assert.Equal(Longe.LocalStorage.LocalRealPath.Canonicalize(_outside), late.WorkspaceRoot);
    }

    [Fact]
    public async Task Scope_write_roots_outside_the_workspace_write_surface_fail_closed()
    {
        // sandbox-scope-writeroots-replace：收窄域只收窄——声明越过 workspace-write
        // 缺省授予面（workspace + 平台临时区）的写根是配置错误，按 BadWorkspace fail closed。
        var canonicalRoot = Longe.LocalStorage.LocalRealPath.Canonicalize(_root);
        var canonicalOutside = Longe.LocalStorage.LocalRealPath.Canonicalize(_outside);
        var scopes = new SessionSandboxScopes();
        var state = new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.WorkspaceWrite),
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.None, _root),
            scopes);
        var fs = new SandboxedFileSystem(state);
        var session = CreateSession();
        using var ambient = AmbientSession.Bind(session);
        scopes.Register(session, new SessionSandboxScope(
            readRoots: [canonicalRoot], writeRoots: [canonicalOutside],
            environment: new Dictionary<string, string>()));

        var target = await fs.ResolveAsync(Path.Combine(_outside, "widened.txt"));
        var denied = await Assert.ThrowsAsync<SandboxException>(
            () => fs.WriteTextAsync(target, "silent-widening").AsTask());
        Assert.Equal(SandboxErrorCodes.BadWorkspace, denied.Code);
        Assert.False(File.Exists(target.TargetKey));

        // 合法子集照常：写根落在 workspace 内的收窄域不受校验影响。
        var sessionB = CreateSession();
        scopes.Register(sessionB, new SessionSandboxScope(
            readRoots: [canonicalRoot], writeRoots: [canonicalRoot],
            environment: new Dictionary<string, string>()));
        using var ambientB = AmbientSession.Bind(sessionB);
        var inside = await fs.ResolveAsync(Path.Combine(_root, "inside.txt"));
        await fs.WriteTextAsync(inside, "ok");
        Assert.Equal("ok", await File.ReadAllTextAsync(inside.TargetKey));
    }

    private ISession CreateSession()
    {
        var id = SessionId.Create();
        return new InMemorySession(new Context(), id, header: new SessionHeader(id, 1, cwd: _root));
    }
}
