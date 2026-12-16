using System.Text.Json.Serialization;
using System.Runtime.CompilerServices;
using Cordis;
using Longe.Core;

namespace Longe.Sandbox;

/// <summary>The session sandbox mode.</summary>
public enum SandboxPolicy
{
    /// <summary>Everything readable; only required sinks such as <c>/dev/null</c> are writable.</summary>
    [JsonStringEnumMemberName("read-only")]
    ReadOnly,

    /// <summary>
    /// Writes confined to the provider-normalized workspace root, the explicitly configured additional
    /// writable directories, and a provider-defined temp area (dsh <c>SandboxMode</c>). 本地世界的可写根由
    /// <c>Longe.Sandbox.Local.SandboxWritableRoots</c> 派生。
    /// </summary>
    [JsonStringEnumMemberName("workspace-write")]
    WorkspaceWrite,

    /// <summary>No confinement (explicit opt-in only).</summary>
    [JsonStringEnumMemberName("danger-full-access")]
    DangerFullAccess,
}

/// <summary>How completely the active provider enforces the policy.</summary>
public enum SandboxEnforcement
{
    /// <summary>The provider enforces every operation.</summary>
    Complete,

    /// <summary>Some operations escape confinement; callers must treat writes as advisory.</summary>
    Partial,

    /// <summary>No enforcement. Confined policies must never report this at runtime.</summary>
    None,
}

/// <summary>Stable sandbox failure codes.</summary>
public static class SandboxErrorCodes
{
    /// <summary>
    /// A confined policy was requested but no usable confinement backend exists
    /// on this host. Fail-closed: the command must not run unconfined. Aligned
    /// with dsh <c>SANDBOX_UNAVAILABLE</c>（<c>SandboxUnavailableError</c>）。
    /// </summary>
    public const string Unavailable = "SANDBOX_UNAVAILABLE";

    /// <summary>当前会话权限拒绝该文件写入。</summary>
    public const string WriteDenied = "SANDBOX_WRITE_DENIED";

    /// <summary>
    /// 收窄域（controller-registered <see cref="SessionSandboxScope"/>）拒绝该文件
    /// 读取：目标不在任何一条声明的读根之下。与 seatbelt 进程外的 refuse 同码，
    /// 构建者工具链在进程内 fs 也能看到这一拒绝。
    /// </summary>
    public const string ReadDenied = "SANDBOX_READ_DENIED";

    /// <summary>Escalation may only widen the policy, never narrow it.</summary>
    public const string NarrowDenied = "SANDBOX_NARROW_DENIED";

    /// <summary>The workspace root is missing, non-canonical, or escapes its base.</summary>
    public const string BadWorkspace = "SANDBOX_BAD_WORKSPACE";

    /// <summary>
    /// 显式额外可写根无法按调用方点名的路径兑现（dsh <c>SANDBOX_INVALID_ROOT</c>，
    /// <c>SandboxInvalidRootError</c>）：不是绝对路径、含 NUL、缺席、不是目录，或经符号链接到达
    /// （物理路径与点名拼写不同）。授予在每次派生可写根时校验，失败即拒绝本次调用，不降级为忽略该根。
    /// </summary>
    public const string InvalidRoot = "SANDBOX_INVALID_ROOT";

    /// <summary>
    /// Providers from different execution worlds were composed together.
    /// dsh 拒绝 world-label 元数据；longe 保留 <c>IWorldBound.WorldId</c> 与本码作为
    /// 未来远程执行世界（SSH 等）的 guard——#271 登记的 longe-only deviation。
    /// </summary>
    public const string SplitWorld = "SANDBOX_SPLIT_WORLD";
}

/// <summary>Structured sandbox failure.</summary>
public sealed class SandboxException : HarnessException
{
    /// <summary>Creates a structured failure.</summary>
    public SandboxException(string code, string message, Exception? inner = null)
        : base(code, message, inner)
    {
    }

    /// <inheritdoc />
    public override string ErrorName => "SandboxError";
}

/// <summary>
/// Session sandbox state. The workspace root is immutable for the session; the
/// policy only widens through an explicit escalation call. The current mode is
/// recorded in the session log so it can be reconstructed on resume.
/// </summary>
public interface ISandboxState
{
    /// <summary>Gets the active policy.</summary>
    SandboxPolicy Policy { get; }

    /// <summary>Gets how completely the active world enforces it.</summary>
    SandboxEnforcement Enforcement { get; }

    /// <summary>
    /// Gets the immutable workspace root as the enforcing provider normalized it.
    /// The seam preserves the execution world's path spelling and never resolves
    /// remote roots on the host——规范化（symlink 解析等）发生在文件所在的
    /// provider 侧，不在策略解析层。
    /// </summary>
    string WorkspaceRoot { get; }

    /// <summary>
    /// 当前执行世界是否允许 <see cref="SandboxPolicy.DangerFullAccess"/>（默认 <see langword="true"/>；
    /// 受控部署设为 <see langword="false"/> 时，请求或升级到无隔离策略一律失败关闭）。
    /// </summary>
    bool AllowDangerFullAccess => true;

    /// <summary>
    /// Widens the policy after approval. Same-policy calls are a no-op success
    /// （dsh <c>approveEscalation</c>：<c>mode === effectiveMode</c> 直接返回）；
    /// narrowing fails with <see cref="SandboxErrorCodes.NarrowDenied"/>.
    /// </summary>
    ValueTask EscalateAsync(SandboxPolicy wider, CancellationToken cancellation = default);
}

/// <summary>Provider-neutral per-session sandbox policy authority.</summary>
public interface ISandboxPolicyState
{
    /// <summary>Gets the deployment fallback beneath a session override.</summary>
    SandboxPolicy DefaultPolicy { get; }

    /// <summary>
    /// 当前策略 authority 是否允许选择 <see cref="SandboxPolicy.DangerFullAccess"/>（默认 <see langword="true"/>）。
    /// </summary>
    bool AllowDangerFullAccess => true;

    /// <summary>
    /// 部署显式声明的额外可写目录（dsh <c>sandboxPolicy.additionalWritableRoots</c>）：保序去重的绝对
    /// 执行世界路径，空表示没有额外授予。只在 <see cref="SandboxPolicy.WorkspaceWrite"/> 下扩大写面，
    /// 在 <see cref="SandboxPolicy.ReadOnly"/> 下不授予任何东西。它是与工作目录无关的独立授予：
    /// 会话切换工作目录不改变它，它也不随会话 header 的 cwd 推导；物理目录校验由 enforcing provider
    /// 在每次派生可写根时完成。
    /// </summary>
    IReadOnlyList<string> AdditionalWritableRoots => [];

    /// <summary>
    /// Folds the session's last
    /// <c>sandbox/mode</c>, or the deployment fallback.
    /// </summary>
    SandboxPolicy EffectivePolicy(ISession session);

    /// <summary>验证宿主当前仍能支持目标策略；未隔离动态代码的持久副作用必须 fail closed。</summary>
    void EnsurePolicyAvailable(SandboxPolicy policy) { }

    /// <summary>取得跨 Session 的权限提交租约，防止动态宿主代码与事实写入交错。</summary>
    ValueTask<IDisposable?> EnterPolicyChangeAsync(SandboxPolicy policy, CancellationToken cancellation = default)
        => ValueTask.FromResult<IDisposable?>(null);

    /// <summary>Appends one canonical per-session <c>sandbox/mode</c> fact.</summary>
    ValueTask SetPolicyAsync(
        ISession session,
        SandboxPolicy policy,
        CancellationToken cancellation = default);

    /// <summary>
    /// Fails closed when a confined effective policy has no active provider that enforces an
    /// equal or stricter policy. <see cref="SandboxPolicy.DangerFullAccess"/> needs no provider.
    /// </summary>
    void EnsureEnforced(ISession session);
}

/// <summary>由真实执行 world 提供的验证面；不能由配置中的 enforcement 标签代替。</summary>
public interface ISandboxEnforcement
{
    /// <summary>验证该会话请求的限制由当前 exact 文件与进程 provider 共同兑现。</summary>
    void EnsureEnforced(ISession session, SandboxPolicy policy);
}

/// <summary>Shared serialization gate for permission, sandbox, and approval policy writes.</summary>
public static class SessionPolicyGate
{
    private static readonly ConditionalWeakTable<ISession, SemaphoreSlim> Gates = new();

    /// <summary>Gets the exact-session gate used by every whole-state policy writer.</summary>
    public static SemaphoreSlim For(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Gates.GetValue(session, static _ => new SemaphoreSlim(1, 1));
    }
}

/// <summary>Marks a provider as belonging to one execution world.</summary>
public interface IWorldBound
{
    /// <summary>Gets the stable world id shared by every provider of the same world.</summary>
    string WorldId { get; }
}

/// <summary>Event payload recording one provider-neutral per-session sandbox mode.</summary>
public sealed class SandboxModeEventData
{
    /// <summary>Creates the payload.</summary>
    public SandboxModeEventData(SandboxPolicy mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        Mode = mode;
    }

    /// <summary>Gets the sandbox mode applied to this session.</summary>
    public SandboxPolicy Mode { get; }
}

/// <summary>Durable preset intent; sandbox and approval remain independent facts.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PermissionPresetEventData
{
    /// <summary>Creates a preset intent without implied policy changes.</summary>
    public PermissionPresetEventData(string preset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(preset);
        if (preset == PermissionBundleEvents.Custom)
            throw new ArgumentException("permission: custom is derived and cannot be persisted", nameof(preset));
        Preset = preset;
    }

    /// <summary>Gets the selected preset table key.</summary>
    public string Preset { get; }
}

/// <summary>Non-durable enforcement-provider snapshot.</summary>
public sealed class SandboxStateSnapshot
{
    /// <summary>Creates an enforcement snapshot.</summary>
    public SandboxStateSnapshot(
        SandboxPolicy policy,
        SandboxEnforcement enforcement,
        string workspaceRoot,
        SessionSandboxScope? scope = null,
        IReadOnlyList<string>? additionalWritableRoots = null,
        bool allowDangerFullAccess = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceRoot);
        Policy = policy;
        Enforcement = enforcement;
        WorkspaceRoot = workspaceRoot;
        Scope = scope;
        AdditionalWritableRoots = additionalWritableRoots ?? [];
        AllowDangerFullAccess = allowDangerFullAccess;
    }

    /// <summary>Gets the provider's current policy.</summary>
    public SandboxPolicy Policy { get; }

    /// <summary>Gets the provider's enforcement completeness.</summary>
    public SandboxEnforcement Enforcement { get; }

    /// <summary>Gets the workspace root as the enforcing provider normalized it.</summary>
    public string WorkspaceRoot { get; }

    /// <summary>
    /// 收窄域（非 null 时）：会话的读/写根由控制器声明的子集替代缺省
    /// workspace-write 集——仅作用于控制器登记的构建者会话，普通会话恒为
    /// <see langword="null"/>。
    /// </summary>
    public SessionSandboxScope? Scope { get; }

    /// <summary>
    /// 策略 authority 声明的额外可写目录（未校验的执行世界拼写）；只在
    /// <see cref="SandboxPolicy.WorkspaceWrite"/> 且无收窄域时进入可写根派生。
    /// </summary>
    public IReadOnlyList<string> AdditionalWritableRoots { get; }

    /// <summary>当前快照所属世界与策略 authority 是否允许 <see cref="SandboxPolicy.DangerFullAccess"/>。</summary>
    public bool AllowDangerFullAccess { get; }
}

/// <summary>Source-generated JSON metadata for sandbox payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SandboxModeEventData))]
[JsonSerializable(typeof(PermissionPresetEventData))]
public sealed partial class SandboxJsonContext : JsonSerializerContext
{
}

/// <summary>Sandbox session event descriptors.</summary>
public static class SandboxEvents
{
    /// <summary>
    /// Records the sandbox mode at session start and after every escalation. 写入纪律：
    /// <c>sandbox/mode</c> 事实只允许在 <see cref="SessionPolicyGate"/> 与
    /// <see cref="SessionSandboxProcesses.PreparePolicyChange"/> 双重保护下追加
    /// （<c>SetPolicyAsync</c> 与 PermissionPresets 的 ApplyPreset/InheritFromParent 正典路径；
    /// 同值补钉可在 host transition 内直接写）。裸 <c>AppendAsync</c> 不持门——
    /// 用它翻转 mode 会让 durable 策略与活跃 spawn 已烧入的 confinement profile 分叉。
    /// </summary>
    public static SessionEventType<SandboxModeEventData> Mode { get; } = new(
        "sandbox/mode",
        Utf16Json.CreateCodec(SandboxJsonContext.Default.SandboxModeEventData));
}

/// <summary>Provider-neutral preset intent event vocabulary.</summary>
public static class PermissionBundleEvents
{
    /// <summary>The reserved derived current-only value. Never a durable preset id.</summary>
    public const string Custom = "custom";

    /// <summary>
    /// The reserved name for the fixed Auto review integration preset. Not a configured
    /// preset-table entry: the tree-out <c>dev.longe.plugin.auto-review</c> package provides
    /// it while registered via <c>IPermissionPresets.RegisterAuto</c> (#794).
    /// </summary>
    public const string Auto = "auto";

    /// <summary>The selected preset and its complete sandbox/approval state.</summary>
    public static SessionEventType<PermissionPresetEventData> Preset { get; } = new(
        "permission/preset",
        Utf16Json.CreateCodec(SandboxJsonContext.Default.PermissionPresetEventData));
}

/// <summary>Pure session-log implementation of <see cref="ISandboxPolicyState"/>.</summary>
public sealed class SessionSandboxPolicyState : ISandboxPolicyState
{
    private readonly Func<ISandboxEnforcement?> _enforcementProvider;
    private readonly SandboxHostSafety? _hostSafety;

    /// <summary>Creates a policy state with its deployment fallback.</summary>
    /// <param name="defaultPolicy">会话无覆盖时的部署缺省策略。</param>
    /// <param name="enforcementProvider">当前执行世界的 enforcement 验证面。</param>
    /// <param name="hostSafety">宿主动态代码安全门。</param>
    /// <param name="additionalWritableRoots">
    /// 显式额外可写目录；构造时按 <see cref="NormalizeAdditionalWritableRoots"/> 校验并分离副本。
    /// </param>
    /// <param name="allowDangerFullAccess">是否允许 <see cref="SandboxPolicy.DangerFullAccess"/>；为 <see langword="false"/> 时拒绝缺省或会话级无隔离策略。</param>
    public SessionSandboxPolicyState(
        SandboxPolicy defaultPolicy,
        Func<ISandboxEnforcement?>? enforcementProvider = null,
        SandboxHostSafety? hostSafety = null,
        IEnumerable<string>? additionalWritableRoots = null,
        bool allowDangerFullAccess = true)
    {
        if (!Enum.IsDefined(defaultPolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultPolicy));
        }

        if (!allowDangerFullAccess && defaultPolicy == SandboxPolicy.DangerFullAccess)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "sandbox-policy: danger-full-access default policy is forbidden when allowDangerFullAccess is false");
        }

        DefaultPolicy = defaultPolicy;
        AllowDangerFullAccess = allowDangerFullAccess;
        _enforcementProvider = enforcementProvider ?? (() => null);
        _hostSafety = hostSafety;
        AdditionalWritableRoots = NormalizeAdditionalWritableRoots(additionalWritableRoots);
    }

    /// <inheritdoc />
    public SandboxPolicy DefaultPolicy { get; }

    /// <inheritdoc />
    public bool AllowDangerFullAccess { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> AdditionalWritableRoots { get; }

    /// <summary>
    /// 配置期校验并分离额外可写目录（dsh <c>resolveAdditionalWritableRoots</c>）：每项必须是不含 NUL 的
    /// 完整限定绝对路径，保序按 ordinal 去重并返回只读副本。这里保留执行世界拼写、不解析文件系统——
    /// 远程世界的路径不能在本机 realpath；存在性、目录性与符号链接拒绝由 enforcing provider 在每次
    /// 派生可写根时完成。
    /// </summary>
    /// <exception cref="SandboxException"><see cref="SandboxErrorCodes.InvalidRoot"/>：某项为空、相对或含 NUL。</exception>
    public static IReadOnlyList<string> NormalizeAdditionalWritableRoots(IEnumerable<string>? roots)
    {
        if (roots is null)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || root.Contains('\0') || !Path.IsPathFullyQualified(root))
            {
                throw new SandboxException(
                    SandboxErrorCodes.InvalidRoot,
                    "sandbox-policy: additionalWritableRoots entries must be absolute execution-world paths without NUL bytes");
            }

            if (!result.Contains(root, StringComparer.Ordinal))
            {
                result.Add(root);
            }
        }

        return result.AsReadOnly();
    }

    /// <inheritdoc />
    public void EnsurePolicyAvailable(SandboxPolicy policy)
    {
        if (!AllowDangerFullAccess && policy == SandboxPolicy.DangerFullAccess)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "sandbox-policy: danger-full-access is forbidden when allowDangerFullAccess is false");
        }

        _hostSafety?.EnsurePolicyAvailable(policy);
    }

    /// <inheritdoc />
    public ValueTask<IDisposable?> EnterPolicyChangeAsync(SandboxPolicy policy, CancellationToken cancellation = default)
    {
        EnsurePolicyAvailable(policy);
        return _hostSafety?.EnterPolicyChangeAsync(policy, cancellation) ?? ValueTask.FromResult<IDisposable?>(null);
    }

    /// <inheritdoc />
    public SandboxPolicy EffectivePolicy(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.LatestEvent(SandboxEvents.Mode)?.ReadData(SandboxEvents.Mode).Mode ?? DefaultPolicy;
    }

    /// <inheritdoc />
    public async ValueTask SetPolicyAsync(
        ISession session,
        SandboxPolicy policy,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy));
        }

        var gate = SessionPolicyGate.For(session);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using var hostTransition = await EnterPolicyChangeAsync(policy, cancellation).ConfigureAwait(false);
            using var transition = SessionSandboxProcesses.PreparePolicyChange(session, EffectivePolicy(session), policy);
            await session.AppendAsync(SandboxEvents.Mode, new SandboxModeEventData(policy))
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public void EnsureEnforced(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var requested = EffectivePolicy(session);
        EnsurePolicyAvailable(requested);
        if (requested == SandboxPolicy.DangerFullAccess)
        {
            return;
        }

        var world = _enforcementProvider() ?? throw new SandboxException(
            SandboxErrorCodes.Unavailable, "no execution world enforces the requested session policy");
        world.EnsureEnforced(session, requested);
    }
}

/// <summary>Registers the sandbox event vocabulary and per-session policy state.</summary>
/// <param name="defaultPolicy">会话无覆盖时的部署缺省策略。</param>
/// <param name="additionalWritableRoots">显式额外可写目录（<c>additionalWritableRoots</c> 配置）。</param>
/// <param name="allowDangerFullAccess">是否允许 <see cref="SandboxPolicy.DangerFullAccess"/>。</param>
public sealed class SandboxPolicyPlugin(
    SandboxPolicy defaultPolicy = SandboxPolicy.ReadOnly,
    IReadOnlyList<string>? additionalWritableRoots = null,
    bool allowDangerFullAccess = true) : Plugin
{
    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject { get; } = [typeof(SessionEventCatalog)];

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var catalog = context.Require<SessionEventCatalog>();
        catalog.TryRegister(SandboxEvents.Mode);
        catalog.TryRegister(PermissionBundleEvents.Preset);
        context.Provide<ISandboxPolicyState>(new SessionSandboxPolicyState(
            defaultPolicy,
            () => context.Get<ISandboxEnforcement>(),
            SandboxHostSafety.For(context),
            additionalWritableRoots,
            allowDangerFullAccess));
        // 构建者收窄域注册表：与策略状态同源提供——两者都是会话级事实，
        // provider 必须在同一个 world 里看到同一份。
        context.Provide<ISessionSandboxScopes>(new SessionSandboxScopes());
    }
}
