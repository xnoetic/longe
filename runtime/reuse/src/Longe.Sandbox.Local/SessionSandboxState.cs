using System.Runtime.CompilerServices;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Sandbox.Local;

internal enum NativeConfinementBackend
{
    None,
    Seatbelt,
    Landlock,
}

internal readonly record struct NativeConfinementStatus(
    NativeConfinementBackend Backend,
    string? HelperPath,
    string Reason)
{
    public bool Available => Backend != NativeConfinementBackend.None;
}

internal sealed class SessionSandboxState(
    ISandboxPolicyState policies,
    ISandboxState state,
    ISessionSandboxScopes? scopes = null,
    Func<NativeConfinementStatus>? confinementDetector = null,
    SessionSandboxScope? unboundScope = null)
{
    private sealed record Workspace(string Path, LocalPathIdentity Identity);

    private readonly Workspace _defaultWorkspace = Capture(state.WorkspaceRoot);
    private readonly ConditionalWeakTable<ISession, Workspace> _workspaces = new();
    private readonly Func<NativeConfinementStatus> _confinementDetector =
        confinementDetector ?? DetectHostConfinement;

    public string WorkspaceRoot => WorkspaceFor(AmbientSession.Current).Path;

    internal static bool NativeAvailable => DetectHostConfinement().Available;

    internal NativeConfinementStatus ConfinementStatus() => _confinementDetector();

    internal static NativeConfinementStatus DetectHostConfinement()
    {
        if (OperatingSystem.IsMacOS())
        {
            return File.Exists("/usr/bin/sandbox-exec")
                ? new NativeConfinementStatus(
                    NativeConfinementBackend.Seatbelt,
                    "/usr/bin/sandbox-exec",
                    "macOS sandbox-exec available")
                : new NativeConfinementStatus(
                    NativeConfinementBackend.None,
                    null,
                    "macOS /usr/bin/sandbox-exec is missing");
        }

        if (OperatingSystem.IsLinux())
        {
            var landlock = LandlockProfile.CurrentAvailability;
            return landlock.Available
                ? new NativeConfinementStatus(
                    NativeConfinementBackend.Landlock,
                    landlock.HelperPath,
                    landlock.Reason)
                : new NativeConfinementStatus(
                    NativeConfinementBackend.None,
                    landlock.HelperPath,
                    landlock.Reason);
        }

        return new NativeConfinementStatus(
            NativeConfinementBackend.None,
            null,
            $"no native confinement provider for {Environment.OSVersion.Platform}; a policy-aware execution world is required");
    }

    /// <summary>返回会话的收窄域；不触发策略可用性检查——读门查询是纯域查询。</summary>
    internal SessionSandboxScope? TryGetScope(ISession? session)
        => session is null ? unboundScope : scopes?.Get(session);

    internal SandboxStateSnapshot Snapshot(ISession? session)
    {
        // 无 ambient session 的世界策略由 sandbox-state 行声明——世界配置（含
        // danger-full-access 的免 confinement 语义），不是 session-policy 缺省地板。
        var policy = session is null ? state.Policy : policies.EffectivePolicy(session);
        var allowDangerFullAccess = state.AllowDangerFullAccess && policies.AllowDangerFullAccess;
        if (!allowDangerFullAccess && policy == SandboxPolicy.DangerFullAccess)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "danger-full-access is forbidden when allowDangerFullAccess is false");
        }

        policies.EnsurePolicyAvailable(policy);
        var scope = session is null ? unboundScope : scopes?.Get(session);
        var workspace = WorkspaceFor(session);
        // 收窄域只收窄、不放宽：登记域的会话仍是 workspace-write，读写根换用
        // 控制器声明的子集——「子集」在此兑现：声明的写根必须落在 workspace-write
        // 缺省授予面（workspace + 平台临时区）之内，越界声明是配置错误，fail closed。
        if (scope is { } declared)
        {
            var granted = SandboxWritableRoots.For(SandboxPolicy.WorkspaceWrite, workspace.Path);
            foreach (var root in declared.WriteRoots)
            {
                if (!granted.Any(allowed => SandboxedFileSystem.IsUnder(allowed, root)))
                {
                    throw new SandboxException(
                        SandboxErrorCodes.BadWorkspace,
                        $"sandbox scope write root must stay under the workspace-write surface: '{root}'");
                }
            }
        }

        var confinement = _confinementDetector();
        // 额外可写目录来自策略 authority 的显式部署授予，与会话 cwd 无关：工作目录切换
        // 不会改变它，收窄域在场时它也不进入派生（收窄域整体替换缺省写面）。
        return new(policy,
            confinement.Available ? SandboxEnforcement.Complete : SandboxEnforcement.None,
            workspace.Path,
            scope,
            policies.AdditionalWritableRoots,
            allowDangerFullAccess);
    }

    private Workspace WorkspaceFor(ISession? session)
    {
        Workspace workspace;
        if (session is null)
        {
            workspace = _defaultWorkspace;
        }
        else
        {
            string? cwd;
            try { cwd = session.Header.Cwd; }
            catch (InvalidOperationException) { cwd = null; }
            // header 未 finalize 的 provisional 回退不得进 CWT——GetValue 回调至多
            // 跑一次，否则早期一次调用会把会话永久钉在缺省工作区，Header 就绪后
            // 也不再重算。只有真实 cwd 才允许被钉住。
            workspace = string.IsNullOrEmpty(cwd)
                ? _defaultWorkspace
                : _workspaces.GetValue(session, _ => Capture(cwd));
        }
        try
        {
            OwnerOnlyPath.ValidateDirectory(workspace.Path, workspace.Identity, tightenPermissions: false);
            return workspace;
        }
        catch (IOException error)
        {
            throw new SandboxException(SandboxErrorCodes.BadWorkspace, "sandbox workspace identity changed", error);
        }
    }

    private static Workspace Capture(string path)
    {
        try
        {
            var canonical = SandboxState.CanonicalizeRoot(path);
            return new Workspace(canonical, OwnerOnlyPath.CaptureDirectory(canonical, tightenPermissions: false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new SandboxException(SandboxErrorCodes.BadWorkspace, "sandbox workspace is not a stable directory", error);
        }
    }
}
