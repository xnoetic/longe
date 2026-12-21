using Cordis;
using Longe.Core;
using Longe.Core.Session;
using Longe.Http;
using Longe.LocalStorage;
using Longe.Subprocess;

namespace Longe.Sandbox.Local.Tests;

/// <summary>回归 #1176/#1187：会话 cwd 与控制器收窄域都不得被运行时覆盖。</summary>
public sealed class Review1176RegressionTests : IDisposable
{
    private static readonly HttpChildEnvironmentPolicy DefaultChildEnvironment =
        HttpEgressPolicy.CaptureDefault().ChildEnvironment;

    private readonly string _root = Directory.CreateTempSubdirectory("longe-review-1176-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("longe-review-1187-").FullName;

    [Fact]
    public async Task Session_runtime_preserves_the_callers_working_directory()
    {
        var nested = Path.Combine(_root, "nested");
        Directory.CreateDirectory(nested);
        await using var context = new Context();
        await context.Plugin(new InMemorySessionPlugin()).Completion;
        var session = CreateSession(context);
        using var ambient = AmbientSession.Bind(session);
        var state = CreateState(out _);
        await using var runtime = new SandboxedSubprocessRuntime(state, DefaultChildEnvironment);

        using var launch = await runtime.PrepareLaunch(["/bin/pwd"], nested);

        Assert.Equal(nested, launch.Cwd);
    }

    [Fact]
    public async Task Scoped_session_stays_confined_after_full_access_escalation()
    {
        await using var context = new Context();
        await context.Plugin(new InMemorySessionPlugin()).Completion;
        var session = CreateSession(context);
        using var ambient = AmbientSession.Bind(session);
        var state = CreateState(out var scopes);
        var canonicalRoot = LocalRealPath.Canonicalize(_root);
        scopes.Register(session, new SessionSandboxScope(
            [canonicalRoot], [canonicalRoot], new Dictionary<string, string>()));
        try
        {
            var fs = new SandboxedFileSystem(state);
            var outside = await fs.ResolveAsync(Path.Combine(_outside, "escape.txt"));
            var denied = await Assert.ThrowsAsync<SandboxException>(
                () => fs.WriteTextAsync(outside, "must-not-escape").AsTask());
            Assert.Equal(SandboxErrorCodes.WriteDenied, denied.Code);
            Assert.False(File.Exists(outside.TargetKey));

            if (OperatingSystem.IsMacOS())
            {
                await using var runtime = new SandboxedSubprocessRuntime(state, DefaultChildEnvironment);
                using var launch = await runtime.PrepareLaunch(["/bin/pwd"], _root);
                Assert.Equal("/usr/bin/sandbox-exec", launch.Argv[0]);
                Assert.Equal(SandboxEnforcement.Complete, launch.Enforcement);
            }
        }
        finally
        {
            scopes.Clear(session);
        }
    }

    private SessionSandboxState CreateState(out SessionSandboxScopes scopes)
    {
        scopes = new SessionSandboxScopes();
        return new SessionSandboxState(
            new SessionSandboxPolicyState(SandboxPolicy.DangerFullAccess),
            new SandboxState(SandboxPolicy.DangerFullAccess, SandboxEnforcement.None, _root),
            scopes);
    }

    private static ISession CreateSession(Context context)
    {
        var id = SessionId.Create();
        return context.Require<ISessionFactory>().Create(id, header: new SessionHeader(id, 1, cwd: null));
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }
}
