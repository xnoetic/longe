using System.Text;
using Longe.Core;
using Longe.Http;
using Longe.LocalStorage;
using Longe.Subprocess;
using Longe.Subprocess.Local;

namespace Longe.Sandbox.Local;

/// <summary>
/// 构造 macOS <c>sandbox-exec</c> 的文件访问策略。
/// 其它平台必须提供真正兑现权限策略的 execution world，不能仅凭容器标签宣称隔离。
/// </summary>
public static class SeatbeltProfile
{
    /// <summary>spawn-broker 握手目录的稳定前缀（<c>&lt;TMPDIR&gt;/longe-spawn</c>，不带尾分隔符）。
    /// seatbelt profile 的 unix-socket 放行统一按这个根取 path-prefix——收窄后不再放通整个
    /// 系统临时根；与 <c>Longe.Subprocess.Local.LocalSubprocessRuntime</c> 的握手目录选址一一对应。
    /// </summary>
    public static string SpawnHandshakeSocketRoot()
        => Path.Combine(Path.GetTempPath(), "longe-spawn");

    /// <summary>
    /// Builds the profile for one policy and canonical workspace root. 可写 subpath 授权取自
    /// <see cref="SandboxWritableRoots.For(SandboxPolicy, string, IReadOnlyList{string})"/>——与 fs 写门同一份
    /// 清单（dsh <c>seatbeltProfileArgs</c>），包括策略 authority 声明的显式额外目录。
    /// </summary>
    /// <param name="policy">受限策略（read-only 或 workspace-write）。</param>
    /// <param name="workspaceRoot">enforcing provider 已规范化的 workspace root。</param>
    /// <param name="additionalWritableRoots">显式额外可写目录；缺省为空。</param>
    /// <exception cref="SandboxException"><see cref="SandboxErrorCodes.InvalidRoot"/>：额外目录校验失败。</exception>
    public static string Build(
        SandboxPolicy policy, string workspaceRoot, IReadOnlyList<string>? additionalWritableRoots = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceRoot);
        if (policy is not (SandboxPolicy.ReadOnly or SandboxPolicy.WorkspaceWrite))
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                $"policy {policy} does not need a seatbelt profile");
        }

        var builder = new StringBuilder();
        builder.AppendLine("(version 1)");
        builder.AppendLine("(deny default)");
        builder.AppendLine("(allow process-exec)");
        builder.AppendLine("(allow process-fork)");
        builder.AppendLine("(allow signal (target self))");
        builder.AppendLine("(allow file-read*)");
        builder.AppendLine("(allow file-write* (literal \"/dev/null\"))");
        var roots = SandboxWritableRoots.For(policy, workspaceRoot, additionalWritableRoots ?? []);
        if (roots.Count > 0)
        {
            builder.Append("(allow file-write*");
            foreach (var root in roots)
            {
                builder.Append(" (subpath \"").Append(Escape(root)).Append("\")");
            }

            builder.AppendLine(")");
        }

        builder.AppendLine("(allow sysctl-read)");
        return builder.ToString();
    }

    /// <summary>
    /// 构造影子宿主（v0.24 #461）专用的整进程 seatbelt profile：包住整个
    /// <c>Longe.ShadowHost</c> 进程而非单条子命令。与 <see cref="Build"/> 的差异是
    /// 读取收窄（默认拒绝，只放行 <paramref name="readRoots"/>）与网络只放行 loopback
    /// （到控制器开的模型中继与 ui 场景的 Web 宿主）。候选插件因此读不到用户家目录的
    /// 凭证文件，也绕开出站通道直接联网。
    /// </summary>
    /// <param name="readRoots">允许读取的绝对路径前缀（.NET 运行时、宿主安装目录、临时目录、系统库）。</param>
    /// <param name="writeRoots">允许写入的绝对路径前缀（临时 home、临时工作区、结果目录）。</param>
    public static string BuildShadow(
        IReadOnlyList<string> readRoots,
        IReadOnlyList<string> writeRoots,
        IReadOnlyList<string>? unixSocketRoots = null)
    {
        ArgumentNullException.ThrowIfNull(readRoots);
        ArgumentNullException.ThrowIfNull(writeRoots);
        if (readRoots.Count == 0)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "shadow profile requires at least one readable root");
        }

        var builder = new StringBuilder();
        builder.AppendLine("(version 1)");
        builder.AppendLine("(deny default)");
        builder.AppendLine("(allow process-exec)");
        builder.AppendLine("(allow process-fork)");
        builder.AppendLine("(allow signal (target self) (target children))");
        builder.AppendLine("(allow process-info* (target self) (target children))");
        // macOS runtime loaders resolve every absolute path through the root vnode first.
        // This grants that exact directory entry only; descendants still require the narrow subpaths below.
        builder.AppendLine("(allow file-read* (literal \"/\"))");
        builder.Append("(allow file-read*");
        foreach (var root in readRoots.Concat(writeRoots)
            .SelectMany(Ancestors).Distinct(StringComparer.Ordinal))
        {
            builder.Append(" (literal \"").Append(Escape(root)).Append("\")");
        }
        builder.AppendLine(")");
        AppendSubpaths(builder, "file-read*", readRoots);
        // 数据打开元数据按 read 侧同一份清单放行（macOS 上 stat 走的是 file-read-metadata）。
        builder.AppendLine("(allow file-read-metadata)");
        if (writeRoots.Count > 0)
        {
            AppendSubpaths(builder, "file-write*", writeRoots);
        }

        builder.AppendLine("(allow file-read* file-write* (literal \"/dev/null\"))");
        builder.AppendLine("(allow file-read* (literal \"/dev/random\") (literal \"/dev/urandom\"))");
        // 网络只放行 loopback：模型中继与 ui 场景 Web 宿主都在 127.0.0.1。
        // seatbelt 的 network address 只接受 '*' 或 'localhost'——IP 字面量是解析错误
        // （sandbox-exec 直接退出 65，整份 profile 失效），localhost 已覆盖 127.0.0.1/::1。
        builder.AppendLine("(allow network-inbound (local ip \"localhost:*\"))");
        builder.AppendLine("(allow network-outbound (remote ip \"localhost:*\"))");
        builder.AppendLine("(allow network-bind (local ip \"localhost:*\"))");
        // 子进程 broker 使用 AF_UNIX 握手；只允许影子可写树内 + 显式 unixSocketRoots
        // （托管端把 longe-spawn-* 握手目录放进 Path.GetTempPath()，不属于任何影子
        // 写根，但必须能 bind/connect，否则载荷被杀死成 signal 死亡）的 socket。
        foreach (var root in writeRoots.Concat(unixSocketRoots ?? []))
        {
            var prefix = Escape(LocalRealPath.Canonicalize(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
            builder.Append("(allow network-bind (local unix-socket (path-prefix \"").Append(prefix).AppendLine("\")))");
            builder.Append("(allow network-inbound (local unix-socket (path-prefix \"").Append(prefix).AppendLine("\")))");
            builder.Append("(allow network-outbound (remote unix-socket (path-prefix \"").Append(prefix).AppendLine("\")))");
        }
        builder.AppendLine("(allow sysctl-read)");
        return builder.ToString();
    }

    /// <summary>
    /// 构建者收窄域（v0.24）：与 <see cref="BuildShadow"/> 同一套显式 deny + 显式
    /// 可读根语义，但**不放行 loopback**——构建者子进程不该有任何网络出栈。
    /// unix-socket 仍按 <paramref name="unixSocketRoots"/> 放行（spawn-broker 握手目录
    /// 在真实系统 temp，不在收窄写根内）。
    /// </summary>
    /// <param name="readRoots">允许读取的 canonical 绝对路径根；至少一条，否则 fail closed。</param>
    /// <param name="writeRoots">允许写入的 canonical 绝对路径根。</param>
    /// <param name="unixSocketRoots">允许 bind/connect 的 unix-socket 前缀（spawn-broker 握手目录）。</param>
    public static string BuildScoped(
        IReadOnlyList<string> readRoots,
        IReadOnlyList<string> writeRoots,
        IReadOnlyList<string> unixSocketRoots)
    {
        ArgumentNullException.ThrowIfNull(readRoots);
        ArgumentNullException.ThrowIfNull(writeRoots);
        ArgumentNullException.ThrowIfNull(unixSocketRoots);
        if (readRoots.Count == 0)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "scoped profile requires at least one readable root");
        }

        var builder = new StringBuilder();
        builder.AppendLine("(version 1)");
        builder.AppendLine("(deny default)");
        builder.AppendLine("(allow process-exec)");
        builder.AppendLine("(allow process-fork)");
        builder.AppendLine("(allow signal (target self) (target children))");
        builder.AppendLine("(allow process-info* (target self) (target children))");
        builder.AppendLine("(allow file-read* (literal \"/\"))");
        // 祖先目录只给 metadata（全局 file-read-metadata 已覆盖 stat）：收窄语义下
        // 构建者不能 readdir 读根祖先（/Users、/opt、宿主仓库顶层都不可枚举），
        // 知道确切路径才能读入域子树。目录枚举需求只能落在 read/write 根的 subpath 内。
        AppendSubpaths(builder, "file-read*", readRoots, includeAncestorRead: false);
        builder.AppendLine("(allow file-read-metadata)");
        if (writeRoots.Count > 0)
        {
            AppendSubpaths(builder, "file-write*", writeRoots);
        }
        builder.AppendLine("(allow file-read* file-write* (literal \"/dev/null\"))");
        builder.AppendLine("(allow file-read* (literal \"/dev/random\") (literal \"/dev/urandom\"))");
        // 没有任何 TCP 放行：构建者闭环证据（影子宿主断言、lint/build）都脱机可达。
        // 若将来需要联到某个 loopback 依赖，必须由承诺义务（propose 阶段）放行而非 builder 自决。
        foreach (var root in writeRoots.Concat(unixSocketRoots))
        {
            var prefix = Escape(LocalRealPath.Canonicalize(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
            builder.Append("(allow network-bind (local unix-socket (path-prefix \"").Append(prefix).AppendLine("\")))");
            builder.Append("(allow network-inbound (local unix-socket (path-prefix \"").Append(prefix).AppendLine("\")))");
            builder.Append("(allow network-outbound (remote unix-socket (path-prefix \"").Append(prefix).AppendLine("\")))");
        }
        builder.AppendLine("(allow sysctl-read)");
        return builder.ToString();
    }

    private static void AppendSubpaths(StringBuilder builder, string operation, IReadOnlyList<string> roots, bool includeAncestorRead = true)
    {
        var canonicalRoots = new List<string>(roots.Count);
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                throw new SandboxException(
                    SandboxErrorCodes.BadWorkspace,
                    $"shadow seatbelt root must be absolute: '{root}'");
            }

            var canonical = LocalRealPath.Canonicalize(root);
            canonicalRoots.Add(canonical);
            for (var parent = Path.GetDirectoryName(canonical); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                ancestors.Add(parent);
            }
        }

        builder.Append("(allow ").Append(operation);
        // Seatbelt 的 subpath 不隐含祖先目录的数据读取；dotnet 启动时会逐级读取
        // 可执行文件与 cwd 的祖先。只放行 exact ancestor，避免扩大到整个父树。
        if (operation == "file-read*" && includeAncestorRead)
        {
            foreach (var ancestor in ancestors.Order(StringComparer.Ordinal))
            {
                builder.Append(" (literal \"").Append(Escape(ancestor)).Append("\")");
            }
        }

        foreach (var root in canonicalRoots)
        {
            builder.Append(" (subpath \"").Append(Escape(root)).Append("\")");
        }

        builder.AppendLine(")");
    }

    private static string Escape(string path) => path.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static IEnumerable<string> Ancestors(string path)
    {
        var current = Path.GetFullPath(path);
        while ((current = Path.GetDirectoryName(current)) is { } parent)
        {
            yield return parent;
            if (parent == Path.GetPathRoot(parent)) yield break;
        }
    }
}

/// <summary>
/// 本地世界通过操作系统原生机制（macOS <c>sandbox-exec</c>、Linux Landlock ABI ≥ 3）约束进程和所有后代的文件访问。
/// 非受支持平台或内核能力不足的受限请求 fail closed（<see cref="SandboxErrorCodes.Unavailable"/>），绝不降级为普通本地进程。
/// </summary>
public sealed class SandboxedSubprocessRuntime : ISubprocessRuntime, IWorldBound, IAsyncDisposable,
    IProcessOwnershipObservationSource, ISandboxProcessRuntime, IWorldCapabilities
{
    /// <summary>seatbelt 的拒绝方言与 runner 失败证据（dsh <c>DENIAL_SIGNATURES.seatbelt</c> / <c>RUNNER_FAILURE_RULES.seatbelt</c>）。</summary>
    private static readonly string[] SeatbeltDenialSignatures = ["operation not permitted"];

    private static readonly RunnerFailureRule[] SeatbeltRunnerFailureRules =
        [new RunnerFailureRule { FatalSignatures = ["sandbox-exec: "] }];

    /// <summary>Landlock 的拒绝方言（<c>EACCES</c>）与启动器失败证据（exit 125 + <c>landlock-run: </c>）。</summary>
    private static readonly string[] LandlockDenialSignatures = ["permission denied", "operation not permitted"];

    private static readonly RunnerFailureRule[] LandlockRunnerFailureRules =
        [new RunnerFailureRule { AllowedExitCodes = [125], FatalSignatures = ["landlock-run: "] }];

    private readonly LocalSubprocessRuntime _inner;
    private readonly Func<SandboxStateSnapshot> _snapshot;
    private readonly Func<NativeConfinementStatus> _confinementDetector;
    private readonly bool _sessionAware;

    /// <summary>按当前沙箱策略与捕获的子进程环境 authority 创建运行时（非会话构造同样强制执行 <paramref name="policyState"/> / <paramref name="policyConfig"/> 的 <c>AllowDangerFullAccess</c> 禁令）。</summary>
    public SandboxedSubprocessRuntime(
        ISandboxState state,
        HttpChildEnvironmentPolicy? childEnvironment = null,
        ISandboxPolicyState? policyState = null,
        SandboxPolicyConfig? policyConfig = null)
        : this(
            () => CreateNonSessionSnapshot(state, policyState, policyConfig),
            childEnvironment ?? HttpEgressPolicy.SharedDefault.ChildEnvironment,
            SessionSandboxState.DetectHostConfinement)
    {
    }

    internal SandboxedSubprocessRuntime(
        ISandboxState state,
        Func<NativeConfinementStatus> confinementDetector,
        HttpChildEnvironmentPolicy? childEnvironment = null,
        ISandboxPolicyState? policyState = null,
        SandboxPolicyConfig? policyConfig = null)
        : this(
            () => CreateNonSessionSnapshot(state, policyState, policyConfig),
            childEnvironment ?? HttpEgressPolicy.SharedDefault.ChildEnvironment,
            confinementDetector)
    {
    }

    private static SandboxStateSnapshot CreateNonSessionSnapshot(
        ISandboxState state,
        ISandboxPolicyState? policyState,
        SandboxPolicyConfig? policyConfig)
    {
        ArgumentNullException.ThrowIfNull(state);
        var allowDangerFullAccess = state.AllowDangerFullAccess
            && (policyState?.AllowDangerFullAccess ?? true)
            && (policyConfig?.AllowDangerFullAccess ?? true);
        if (!allowDangerFullAccess && state.Policy == SandboxPolicy.DangerFullAccess)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "danger-full-access is forbidden when allowDangerFullAccess is false");
        }

        policyState?.EnsurePolicyAvailable(state.Policy);
        return new SandboxStateSnapshot(
            state.Policy,
            state.Enforcement,
            state.WorkspaceRoot,
            additionalWritableRoots: policyState?.AdditionalWritableRoots ?? policyConfig?.AdditionalWritableRoots,
            allowDangerFullAccess: allowDangerFullAccess);
    }

    internal SandboxedSubprocessRuntime(SessionSandboxState state, HttpChildEnvironmentPolicy? childEnvironment = null)
        : this(
            () => state.Snapshot(AmbientSession.Current),
            childEnvironment ?? HttpEgressPolicy.SharedDefault.ChildEnvironment,
            state.ConfinementStatus)
    {
        _sessionAware = true;
    }

    private SandboxedSubprocessRuntime(
        Func<SandboxStateSnapshot> snapshot,
        HttpChildEnvironmentPolicy childEnvironment,
        Func<NativeConfinementStatus> confinementDetector)
    {
        _snapshot = snapshot;
        _confinementDetector = confinementDetector ?? throw new ArgumentNullException(nameof(confinementDetector));
        var state = snapshot();
        if (!state.AllowDangerFullAccess && state.Policy == SandboxPolicy.DangerFullAccess)
        {
            throw new SandboxException(
                SandboxErrorCodes.Unavailable,
                "danger-full-access is forbidden when allowDangerFullAccess is false");
        }

        if (state.Policy != SandboxPolicy.DangerFullAccess)
        {
            var confinement = _confinementDetector();
            if (!confinement.Available)
            {
                // fail-closed：无同机 confinement provider 或 Landlock ABI < 3 的平台不得退化为 unconfined。
                throw new SandboxException(
                    SandboxErrorCodes.Unavailable,
                    confinement.Reason);
            }
        }

        _inner = new LocalSubprocessRuntime(childEnvironment);
    }

    /// <inheritdoc />
    public string WorldId => "local";

    /// <inheritdoc />
    /// <remarks>envelope 经 seatbelt 之外的本地 helper/Job 路径落地，支持集原样转发内层。</remarks>
    public SubprocessEnvelopeSupport EnvelopeSupport => _inner.EnvelopeSupport;

    /// <inheritdoc />
    /// <remarks>seatbelt 不改变世界的进程能力形状——PTY/管道声明原样转发内层。</remarks>
    public WorldCapabilities Capabilities
        => (_inner as IWorldCapabilities)?.Capabilities ?? WorldCapabilities.None;

    /// <inheritdoc />
    public IDisposable Observe(Action<ProcessOwnershipObservation> observer) => _inner.Observe(observer);

    /// <inheritdoc />
    public void Report(ProcessOwnershipObservation observation) => _inner.Report(observation);

    /// <inheritdoc />
    public ValueTask<string> ResolveExecutableAsync(
        string command,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken cancellation = default)
        => _inner.ResolveExecutableAsync(command, environment, cancellation);

    /// <inheritdoc />
    public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        // 覆盖检查先于 seatbelt admission 等副作用；envelope 原样进入重建 spec。
        EnvelopeSupport.RequireCoverage(spec.Envelope, "sandboxed-local");
        spec.Cancellation.ThrowIfCancellationRequested();
        var launch = PrepareLaunchCore(spec.Argv, spec.Cwd, null, spec.Cancellation);
        return SpawnPreparedCore(launch, spec);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 本地 confine 的准备工作是同步的（lease + seatbelt profile 拼装）；异步签名
    /// 是为远端 provider 保留的 seam 形状（dsh <c>confine(argv, policy, signal)</c>）。
    /// 取消在 admission 之前与租约发布之前各检查一次：已取消的调用不分配进程。
    /// </remarks>
    public ValueTask<SandboxProcessLaunch> PrepareLaunch(
        IReadOnlyList<string> argv,
        string cwd,
        SandboxPolicy? policy = null,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return ValueTask.FromResult(PrepareLaunchCore(argv, cwd, policy, cancellation));
    }

    /// <inheritdoc />
    public ISubprocessHandle SpawnPrepared(SandboxProcessLaunch launch, SubprocessSpawnSpec spec)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(spec);
        EnvelopeSupport.RequireCoverage(spec.Envelope, "sandboxed-local");
        spec.Cancellation.ThrowIfCancellationRequested();
        return SpawnPreparedCore(launch, spec);
    }

    private ISubprocessHandle SpawnPreparedCore(SandboxProcessLaunch launch, SubprocessSpawnSpec spec)
    {
        try
        {
            // 收窄域的环境覆写只在进入子进程的那一刻生效——调用方自己的 spec.Environment
            // 仍归调用方所有；HOME/TMPDIR 之类覆写不得回写宿主进程。覆写取自 prepare 时刻
            // 冻结在 launch 上的 scope（与 seatbelt 文件边界同一次快照），spawn 时刻不再
            // 回读 ambient——AsyncLocal 漂移不能让 env 与文件边界分属两个会话。
            var environment = spec.Environment;
            if (launch.EnvironmentOverrides is { Count: > 0 } overrides)
            {
                var merged = environment is null
                    ? new Dictionary<string, string?>(overrides.Count, StringComparer.Ordinal)
                    : new Dictionary<string, string?>(environment, StringComparer.Ordinal);
                foreach (var (key, value) in overrides)
                {
                    merged[key] = value;
                }
                environment = merged;
            }
            return new TrackedHandle(_inner.Spawn(new SubprocessSpawnSpec(
                launch.Argv, launch.Cwd, spec.Stdio, spec.GraceMs, spec.Cancellation, environment,
                spec.EnvironmentTrust, spec.InheritScrubbedEnvironment, spec.Envelope)), launch);
        }
        catch
        {
            launch.Dispose();
            throw;
        }
    }

    /// <summary>spawn-broker 握手目录的稳定前缀——见 <see cref="SeatbeltProfile.SpawnHandshakeSocketRoot"/>。</summary>
    internal static IReadOnlyList<string> BuilderUnixSocketRoots()
        => [SeatbeltProfile.SpawnHandshakeSocketRoot()];

    private SandboxProcessLaunch PrepareLaunchCore(
        IReadOnlyList<string> argv,
        string cwd,
        SandboxPolicy? policy,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(argv);
        var session = AmbientSession.Current;
        var admission = _sessionAware ? SessionSandboxProcesses.Enter(session) : null;
        try
        {
            var state = _snapshot();
            // 显式覆盖策略只作用于本次启动（dsh run_code sandbox_permissions）：
            // 会话策略不回写，enforcement 声明与实际包装一致。
            var effectivePolicy = policy ?? state.Policy;
            if (!state.AllowDangerFullAccess && effectivePolicy == SandboxPolicy.DangerFullAccess)
            {
                throw new SandboxException(
                    SandboxErrorCodes.Unavailable,
                    "danger-full-access is forbidden when allowDangerFullAccess is false");
            }

            IReadOnlyList<string> command = argv.ToArray();
            var enforcement = SandboxEnforcement.None;
            IReadOnlyList<string> denialSignatures = [];
            IReadOnlyList<RunnerFailureRule> runnerFailureRules = [];
            // 控制器登记的收窄域独立于权限预设：单次升级不能撤销它。
            if (effectivePolicy != SandboxPolicy.DangerFullAccess || state.Scope is not null)
            {
                var confinement = _confinementDetector();
                if (!confinement.Available)
                {
                    throw new SandboxException(
                        SandboxErrorCodes.Unavailable,
                        $"confined spawn requested without a native confinement provider: {confinement.Reason}");
                }

                // 收窄域只收窄、不放宽：可写根取会话自身有效策略的允许面 ∩ scope 声明的写根。
                // 直接传 scope.WriteRoots 会让 read-only 会话重新获得 scope 目录的写权限。
                switch (confinement.Backend)
                {
                    case NativeConfinementBackend.Seatbelt:
                    {
                        var profile = state.Scope is { } scope
                            ? SeatbeltProfile.BuildScoped(
                                scope.ReadRoots,
                                SandboxWritableRoots.ScopedFor(effectivePolicy, state.WorkspaceRoot, scope.WriteRoots),
                                BuilderUnixSocketRoots())
                            : SeatbeltProfile.Build(effectivePolicy, state.WorkspaceRoot, state.AdditionalWritableRoots);
                        command = [confinement.HelperPath ?? "/usr/bin/sandbox-exec", "-p", profile, "--", .. command];
                        enforcement = SandboxEnforcement.Complete;
                        denialSignatures = SeatbeltDenialSignatures;
                        runnerFailureRules = SeatbeltRunnerFailureRules;
                        break;
                    }
                    case NativeConfinementBackend.Landlock:
                    {
                        var helper = confinement.HelperPath ?? LandlockProfile.ResolveHelperPath();
                        var landlockArgs = state.Scope is { } scope
                            ? LandlockProfile.BuildScopedArguments(
                                scope.ReadRoots,
                                SandboxWritableRoots.ScopedFor(effectivePolicy, state.WorkspaceRoot, scope.WriteRoots))
                            : LandlockProfile.BuildArguments(
                                effectivePolicy,
                                state.WorkspaceRoot,
                                state.AdditionalWritableRoots);
                        command = [helper, .. landlockArgs, "--", .. command];
                        enforcement = SandboxEnforcement.Complete;
                        denialSignatures = LandlockDenialSignatures;
                        runnerFailureRules = LandlockRunnerFailureRules;
                        break;
                    }
                    default:
                        throw new SandboxException(
                            SandboxErrorCodes.Unavailable,
                            $"unsupported native confinement backend: {confinement.Backend}");
                }
            }
            var launch = new SandboxProcessLaunch(
                command,
                cwd,
                admission,
                enforcement,
                denialSignatures,
                runnerFailureRules,
                effectivePolicy,
                state.Scope?.Environment);
            // 取消必须阻止分配：即使 admission 已取，也不能把已取消的启动发布给调用方。
            cancellation.ThrowIfCancellationRequested();
            return launch;
        }
        catch
        {
            admission?.Dispose();
            throw;
        }
    }

    private sealed class TrackedHandle : ISubprocessHandle
    {
        private readonly ISubprocessHandle _inner;

        public TrackedHandle(ISubprocessHandle inner, SandboxProcessLaunch launch)
        {
            _inner = inner;
            Done = CompleteAsync(inner, launch);
        }

        public int ProcessId => _inner.ProcessId;
        public Stream? StandardInput => _inner.StandardInput;
        public Stream? StandardOutput => _inner.StandardOutput;
        public Stream? StandardError => _inner.StandardError;
        public Stream? Control => _inner.Control;
        public ISubprocessOutputReader? CollectedStdout => _inner.CollectedStdout;
        public ISubprocessOutputReader? CollectedStderr => _inner.CollectedStderr;
        public Task<SubprocessOutcome> Done { get; }
        public void Terminate() => _inner.Terminate();

        public async ValueTask<bool> WaitForExitAsync(CancellationToken cancellation = default)
        {
            if (!await _inner.WaitForExitAsync(cancellation).ConfigureAwait(false)) return false;
            await Done.ConfigureAwait(false);
            return true;
        }

        private static async Task<SubprocessOutcome> CompleteAsync(ISubprocessHandle inner, SandboxProcessLaunch launch)
        {
            try { return await inner.Done.ConfigureAwait(false); }
            finally { launch.Dispose(); }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
