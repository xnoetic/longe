using Cordis;
using Longe.Core;
using Longe.Core.Session;
using Longe.Http;
using Longe.LocalStorage;
using Longe.Subprocess;

namespace Longe.Sandbox.Local.Tests;

/// <summary>
/// 回归 #1187（复审 #33）：控制器登记的 <see cref="SessionSandboxScope"/> 是收窄上界，
/// 不得拓宽会话自身的有效策略——read-only 会话即使带 scope 也不能写 scope.WriteRoots。
/// </summary>
public sealed class Review1187ScopeNarrowingTests : IDisposable
{
    private static readonly HttpChildEnvironmentPolicy DefaultChildEnvironment =
        HttpEgressPolicy.CaptureDefault().ChildEnvironment;

    private readonly string _root = SandboxFixtureDirectory.Create("longe-scope-narrow-");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Read_only_session_with_a_scope_cannot_write_the_scope_write_root()
    {
        // scope 只收窄：会话策略 read-only 时没有任何可写根，scope 声明的写根也救不回来。
        await using var context = new Context();
        await context.Plugin(new InMemorySessionPlugin()).Completion;
        var session = CreateSession(context);
        using var ambient = AmbientSession.Bind(session);
        var state = CreateState(SandboxPolicy.ReadOnly, out var scopes);
        var canonicalRoot = LocalRealPath.Canonicalize(_root);
        scopes.Register(session, new SessionSandboxScope(
            [canonicalRoot], [canonicalRoot], new Dictionary<string, string>()));
        try
        {
            var fs = new SandboxedFileSystem(state);
            var target = await fs.ResolveAsync(Path.Combine(_root, "fs-write.txt"));
            var denied = await Assert.ThrowsAsync<SandboxException>(
                () => fs.WriteTextAsync(target, "must-not-write").AsTask());
            Assert.Equal(SandboxErrorCodes.WriteDenied, denied.Code);

            if (!OperatingSystem.IsMacOS()) return;
            await using var runtime = new SandboxedSubprocessRuntime(state, DefaultChildEnvironment);
            var path = Path.Combine(_root, "shell-write.txt");
            Assert.NotEqual(0, await WriteByShell(runtime, path));
            Assert.False(File.Exists(path));
        }
        finally
        {
            scopes.Clear(session);
        }
    }

    [Fact]
    public async Task Workspace_write_session_with_a_scope_writes_only_the_intersection()
    {
        // workspace-write 的有效写根 = 会话自身写根 ∩ scope 写根：scope 收窄到子目录时，
        // 项目根其余位置不可写，子目录内仍可写（与 fs 门同一份清单）。
        await using var context = new Context();
        await context.Plugin(new InMemorySessionPlugin()).Completion;
        var session = CreateSession(context);
        using var ambient = AmbientSession.Bind(session);
        var state = CreateState(SandboxPolicy.WorkspaceWrite, out var scopes);
        var nested = Path.Combine(_root, "nested");
        Directory.CreateDirectory(nested);
        var canonicalNested = LocalRealPath.Canonicalize(nested);
        scopes.Register(session, new SessionSandboxScope(
            [LocalRealPath.Canonicalize(_root)], [canonicalNested], new Dictionary<string, string>()));
        try
        {
            var fs = new SandboxedFileSystem(state);
            var allowed = await fs.ResolveAsync(Path.Combine(nested, "inside.txt"));
            await fs.WriteTextAsync(allowed, "yes");
            Assert.Equal("yes", await File.ReadAllTextAsync(Path.Combine(nested, "inside.txt")));

            var outsideScope = await fs.ResolveAsync(Path.Combine(_root, "sibling.txt"));
            var denied = await Assert.ThrowsAsync<SandboxException>(
                () => fs.WriteTextAsync(outsideScope, "must-not-write").AsTask());
            Assert.Equal(SandboxErrorCodes.WriteDenied, denied.Code);

            if (!OperatingSystem.IsMacOS()) return;
            await using var runtime = new SandboxedSubprocessRuntime(state, DefaultChildEnvironment);
            Assert.Equal(0, await WriteByShell(runtime, Path.Combine(nested, "shell-inside.txt")));
            Assert.NotEqual(0, await WriteByShell(runtime, Path.Combine(_root, "shell-sibling.txt")));
            Assert.False(File.Exists(Path.Combine(_root, "shell-sibling.txt")));
        }
        finally
        {
            scopes.Clear(session);
        }
    }

    private SessionSandboxState CreateState(SandboxPolicy policy, out SessionSandboxScopes scopes)
    {
        scopes = new SessionSandboxScopes();
        return new SessionSandboxState(
            new SessionSandboxPolicyState(policy),
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.Complete, _root),
            scopes);
    }

    private static async Task<int?> WriteByShell(ISubprocessRuntime runtime, string path)
    {
        var process = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", "printf yes > \"$1\"", "sh", path],
            Path.GetDirectoryName(path)!, SubprocessStdio.Collect(4096), graceMs: 500));
        return (await process.Done.WaitAsync(TimeSpan.FromSeconds(15))).ExitCode;
    }

    private static ISession CreateSession(Context context)
    {
        var id = SessionId.Create();
        return context.Require<ISessionFactory>().Create(id, header: new SessionHeader(id, 1, cwd: null));
    }
}
