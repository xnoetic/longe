using Longe.LocalStorage;

namespace Longe.Sandbox.Local;

/// <summary>
/// Mutable-behind-a-gate <see cref="ISandboxState"/>. The workspace root is
/// fixed at construction; the policy only widens through
/// <see cref="EscalateAsync"/>, and every change is reported to the sink so the
/// session can log it for reconstruction.
/// </summary>
public sealed class SandboxState : ISandboxState
{
    private readonly Action<SandboxStateSnapshot>? _sink;
    private readonly Func<bool>? _externalAllowDangerFullAccess;
    private readonly bool _allowDangerFullAccess;
    private readonly object _gate = new();

    /// <summary>Creates the state.</summary>
    /// <param name="policy">Initial policy.</param>
    /// <param name="enforcement">Reported enforcement completeness.</param>
    /// <param name="workspaceRoot">Workspace root; canonicalized (symlinks resolved) at construction.</param>
    /// <param name="sink">Optional record sink invoked after construction and every escalation.</param>
    /// <param name="allowDangerFullAccess">Whether <see cref="SandboxPolicy.DangerFullAccess"/> is permitted; <see langword="false"/> fails closed at startup and escalation.</param>
    public SandboxState(
        SandboxPolicy policy,
        SandboxEnforcement enforcement,
        string workspaceRoot,
        Action<SandboxStateSnapshot>? sink = null,
        bool allowDangerFullAccess = true)
        : this(policy, enforcement, workspaceRoot, sink, allowDangerFullAccess, externalAllowDangerFullAccess: null)
    {
    }

    internal SandboxState(
        SandboxPolicy policy,
        SandboxEnforcement enforcement,
        string workspaceRoot,
        Action<SandboxStateSnapshot>? sink,
        bool allowDangerFullAccess,
        Func<bool>? externalAllowDangerFullAccess)
    {
        _allowDangerFullAccess = allowDangerFullAccess;
        _externalAllowDangerFullAccess = externalAllowDangerFullAccess;
        if (!AllowDangerFullAccess && policy == SandboxPolicy.DangerFullAccess)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "sandbox-state: danger-full-access is forbidden when allowDangerFullAccess is false");
        }

        WorkspaceRoot = CanonicalizeRoot(workspaceRoot);
        Policy = policy;
        Enforcement = enforcement;
        _sink = sink;
        _sink?.Invoke(Snapshot());
    }

    /// <summary>
    /// 把一个绝对 root 解析成与 Fs target key 同一的 realpath 身份，写门与 Seatbelt profile 因而
    /// 比较同一种拼写；缺席后缀保留在最近已存在祖先之下，留给后续使用方报错。
    /// </summary>
    public static string CanonicalizeRoot(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!Path.IsPathRooted(path))
        {
            throw new SandboxException(
                SandboxErrorCodes.BadWorkspace, $"workspace root \"{path}\" is not absolute");
        }

        try
        {
            // 与 Fs target key 同一 realpath 身份：祖先与链接链解析到底（macOS /var → /private/var
            // 之类中间链接也算），POSIX 的 `..` 按物理语义。
            return Path.TrimEndingDirectorySeparator(LocalRealPath.Canonicalize(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new SandboxException(
                SandboxErrorCodes.BadWorkspace, $"workspace root \"{path}\" cannot be resolved", error);
        }
    }

    /// <inheritdoc />
    public SandboxPolicy Policy { get; private set; }

    /// <inheritdoc />
    public SandboxEnforcement Enforcement { get; }

    /// <inheritdoc />
    public string WorkspaceRoot { get; }

    /// <inheritdoc />
    public bool AllowDangerFullAccess
        => _allowDangerFullAccess && (_externalAllowDangerFullAccess?.Invoke() ?? true);

    /// <inheritdoc />
    public ValueTask EscalateAsync(SandboxPolicy wider, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!AllowDangerFullAccess && wider == SandboxPolicy.DangerFullAccess)
            {
                throw new SandboxException(
                    SandboxErrorCodes.Unavailable,
                    "sandbox-state: escalation to danger-full-access is forbidden when allowDangerFullAccess is false");
            }

            // dsh approveEscalation 同模式语义（#4326）：重复请求已生效的目标
            // 是 no-op——模型在 danger-full-access 已生效时会重复请求它，拒绝
            // 会阻断已授权工作又不阻止任何权限提升。no-op 不记录新快照。
            if (wider == Policy)
            {
                return ValueTask.CompletedTask;
            }

            if (wider < Policy)
            {
                throw new SandboxException(
                    SandboxErrorCodes.NarrowDenied,
                    $"cannot move sandbox policy from {Policy} to {wider}");
            }

            Policy = wider;
            _sink?.Invoke(Snapshot());
        }

        return ValueTask.CompletedTask;
    }

    private SandboxStateSnapshot Snapshot()
        => new(Policy, Enforcement, WorkspaceRoot, allowDangerFullAccess: AllowDangerFullAccess);
}
