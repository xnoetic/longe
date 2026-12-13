using Cordis.PluginLoading;

namespace Cordis.Scripting;

/// <summary>
/// Dynamic registry：以 stable PluginId 管理 immutable package versions。
/// <c>Define</c> 验证并记录 source，不运行；<c>RunAsync</c>（first/restart/update）与
/// <c>RollbackAsync</c> 共用同一个事务化 swap 原语：dispose 旧 handle 到
/// quiescence → 挂载 candidate 并等待稳定 generation → 失败时从 source 恢复
/// exact 旧版本 → 只有 candidate 达到稳定状态才原子发布 current 与 client
/// half。candidate 与 restore 双失败进入显式 <see cref="DynamicPackagePhase.Faulted"/>，
/// 禁止继续假装 Running。
/// <para>
/// 生命周期入口分两层：Run/Rollback 事务在 registry 级异步线性化域内串行
/// （取消只在排队准入阶段生效）；Stop/Undefine/Dispose 先做无门协作——撤回
/// in-flight 事务的 publication 准入并 join 其完整 drain，exact package 自身
/// cleanup flow 内的重入请求立即返回不反向等待自己。启动候选先归 registry
/// 所有，再等待 Apply；停止与删除撤回准入后不能在异步 mount 窗口报告成功。
/// disposed 后全部入口 fail fast。编译产物（<see cref="CompiledScript"/>）由活跃
/// candidate 独占，Stop/Undefine/Dispose 返回前释放全部 owned scripts 并聚合
/// cleanup 失败。
/// </para>
/// </summary>
public sealed partial class DynamicPackageRegistry : IAsyncDisposable
{
    private sealed class Package
    {
        public required string OwnerKey { get; init; }

        public string? AgentId { get; init; }

        public List<DynamicPackageVersion> Versions { get; } = [];

        public int CurrentVersion { get; set; }

        public PluginHandle? Handle { get; set; }

        public CompiledScript? Script { get; set; }

        public string? RunId { get; set; }

        public long Generation { get; set; }

        public DynamicPackagePhase Phase { get; set; } = DynamicPackagePhase.Defined;

        public DynamicPackageFailure? LastFailure { get; set; }

        public long ObservedFiberGeneration { get; set; }

        public RunOperation? Starting { get; set; }

        public TaskCompletionSource? Stopping { get; set; }

        /// <summary>停在 <see cref="Stopping"/> 簿记上的 join 方数量（含排队期被取消的发起方）。</summary>
        public int StoppingJoiners { get; set; }

        public TaskCompletionSource<bool>? Removal { get; set; }

        /// <summary>停在 <see cref="Removal"/> 簿记上的 join 方数量。</summary>
        public int RemovalJoiners { get; set; }
    }

    /// <summary>一次 in-flight 挂载事务的身份与 join 通道（web dynamic runner 与 self-flow 判定共用）。</summary>
    private sealed class RunOperation(Package package)
    {
        public Package Package { get; } = package;

        public PluginHandle? Candidate { get; set; }

        public bool Retired { get; set; }

        public bool Published { get; set; }

        /// <summary>candidate handle 交付（或 mount 失败终态）时完成；身份交付等待者据此重判 self-flow。</summary>
        public TaskCompletionSource Handoff { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>事务终态结算（成功为 null）；join 方据此观察同一 candidate 的完整清理结果。</summary>
        public TaskCompletionSource<Exception?> Drain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? UnwindFailure { get; set; }
    }

    /// <summary>准入被 Stop/Undefine/Dispose 撤回时的事务终态异常；恢复路径据此区分撤回与真实失败。</summary>
    private sealed class PublicationWithdrawnException(string message, Exception? inner = null)
        : OperationCanceledException(message, inner)
    {
    }

    private sealed record PackageAuthority(
        PluginHandle? Handle,
        CompiledScript? Script,
        int CurrentVersion,
        string? RunId,
        long Generation,
        DynamicPackagePhase Phase,
        DynamicPackageFailure? LastFailure,
        long ObservedFiberGeneration);

    /// <summary>一次 in-flight 挂载的 exact handle 归属（retention fence 与共享 correlation 使用）。</summary>
    private sealed record AdmittedCandidate(string PluginId, Package Package, PluginHandle Handle);

    /// <summary>retention fence 的权威失败摘要；不携带异常对象。</summary>
    private const string RetentionFenceMessage =
        "Retired dynamic artifacts remain alive past the grace period; the registry is fenced. "
        + "Dispose and rebuild it; admitted and pending generations were terminated.";

    private const string WithdrawnMessage = "Dynamic package publication was withdrawn.";

    // 事务线性化域：Run/Rollback 事务与状态观察者串行；Stop/Undefine/Dispose 的
    // 协作层只用 _gate 做短临界区，永不在这把信号量上park in-flight 清理。
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    // 轻量簿记锁：packages 字典、Starting/Stopping/Removal、phase/handle 权威字段与快照发布。
    private readonly object _gate = new();
    private readonly Dictionary<string, Package> _packages = new(StringComparer.Ordinal);
    private readonly ScriptCompiler _compiler = new();
    private readonly RetiredArtifactTracker _retired = new();
    private readonly Func<string, CompiledScript, ValueTask<PluginHandle>> _mount;
    private readonly Action<Exception, string>? _alarm;
    private readonly Action<Exception, string, LifecycleCorrelation>? _lifecycleAlarm;
    private readonly string _identity = Guid.NewGuid().ToString("N");
    private LifecycleCorrelation? _operation;
    private long _operationGeneration;
    private int _retentionFaulted;
    private readonly object _fenceGate = new();
    private readonly List<AdmittedCandidate> _admitted = [];
    // in-flight 挂载的 flow-local 包身份：同步完成的 apply 失败会在 _mount 的
    // 同步链内派发 Failed fact（早于 handle 可被 track），前缀告警只能经由
    // ExecutionContext 继承的该值归属到正确包。
    private readonly AsyncLocal<string?> _mounting = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, object> s_compensationFailures = new();
    private readonly IDisposable? _statusSubscription;
    private readonly object _participantsGate = new();
    private readonly List<ParticipantRegistration> _participants = [];
    private Func<DynamicPackagePublication, ValueTask>? _publicationChanged;
    private DynamicPackageState[] _snapshot = [];
    private TaskCompletionSource? _disposal;
    private volatile bool _disposed;

    /// <summary>
    /// 创建 registry。
    /// </summary>
    /// <param name="mount">挂载回调：把编译产物挂为 Cordis 插件，立即交付原始 handle。</param>
    /// <param name="alarm">
    /// 事务内 cleanup 失败的告警缝（exception, 稳定 source label）。接入
    /// contained internal/error 后由统一 supervisor 观察；告警不改变事务结果。
    /// </param>
    /// <param name="subscribeStatus">
    /// 可选的 exact fiber status 订阅缝；用于观察已提交 pending handle 后续
    /// generation 的 Active/Pending 转换。返回值必须是可回收的订阅 lease。
    /// </param>
    /// <param name="lifecycleAlarm">携带 producer-owned correlation 与语义 outcome 的 contained 告警缝。</param>
    public DynamicPackageRegistry(
        Func<string, CompiledScript, ValueTask<PluginHandle>> mount,
        Action<Exception, string>? alarm = null,
        Func<Func<FiberStatusFact, ValueTask>, IDisposable>? subscribeStatus = null,
        Action<Exception, string, LifecycleCorrelation>? lifecycleAlarm = null)
    {
        ArgumentNullException.ThrowIfNull(mount);
        _mount = mount;
        _alarm = alarm;
        _lifecycleAlarm = lifecycleAlarm;
        _statusSubscription = subscribeStatus?.Invoke(ObserveStatusAsync);
    }

    /// <summary>所有成功请求卸载的 owned artifacts（含 validation）的有界弱诊断；Dispose 后仍可读取。</summary>
    public IReadOnlyList<RetiredArtifact> RetiredAssemblies => _retired.Snapshot();

    /// <summary>定义（或追加版本）一个动态插件：锁外预编译验证服务端 C#，入锁复核并分配单调版本号提交，但不运行。</summary>
    /// <param name="pluginId">stable PluginId。</param>
    /// <param name="serverSource">只供宿主编译执行的 C# 源码。</param>
    /// <param name="ownerKey">exact owner 身份；已有包只允许同一 owner 追加。</param>
    /// <param name="agentId">产品层传入的实际会话身份，纯 Cordis 为空；与 ownerKey 一起构成所有权边界。</param>
    /// <param name="clientSource">可选浏览器 JavaScript；缺席表示 host-only 包。</param>
    /// <returns>分配的版本号（提交临界区内分配，并发 Define 不重复且连续）。</returns>
    public int Define(
        string pluginId,
        string serverSource,
        string ownerKey,
        string? agentId = null,
        string? clientSource = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrEmpty(serverSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        if (clientSource is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(clientSource);
        }

        // 1) 短临界区预检：已处置、滞留熔断或 owner 不匹配的调用直接拒绝，不耗费 Roslyn 编译也不污染退休记账。
        int candidateVersion;
        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfRetentionFaulted();
            if (_packages.TryGetValue(pluginId, out var preExisting))
            {
                AssertOwnerAndAvailable(preExisting, pluginId, ownerKey, agentId);
                candidateVersion = preExisting.Versions.Count + 1;
            }
            else
            {
                candidateVersion = 1;
            }
        }

        // 2) 锁外执行 Roslyn 编译与验证产物同步卸载：长 CPU 工作期间不阻塞 List/Metadata/Stop/Dispose，且不走 sync-over-async。
        using (_compiler.Compile(
            serverSource,
            $"Cordis.Dynamic.{pluginId}.v{candidateVersion}",
            _retired,
            packageId: pluginId))
        {
        }

        // 3) 提交临界区：复检处置/熔断/owner/Removal 竞态，按当前权威长度分配最终版本号并原子构建发布快照。
        int version;
        lock (_gate)
        {
            ThrowIfDisposed();
            ThrowIfRetentionFaulted();
            if (_packages.TryGetValue(pluginId, out var existing))
            {
                AssertOwnerAndAvailable(existing, pluginId, ownerKey, agentId);
            }
            else
            {
                existing = new Package { OwnerKey = ownerKey, AgentId = agentId };
                _packages[pluginId] = existing;
            }

            version = existing.Versions.Count + 1;
            existing.Versions.Add(new DynamicPackageVersion(version, serverSource, clientSource));
            Volatile.Write(ref _snapshot, BuildSnapshotLocked());
        }

        CheckRetainedContexts();
        return version;
    }

    /// <summary>列出全部动态包状态（disposed 后 fail fast）。</summary>
    /// <returns>状态快照。</returns>
    public IReadOnlyList<DynamicPackageState> List()
    {
        ThrowIfDisposed();
        return Array.AsReadOnly(Volatile.Read(ref _snapshot));
    }

    /// <summary>实际版本与 owner/agent 元数据，不包含源码或编译产物。</summary>
    /// <returns>每个包的 detached 元数据投影。</returns>
    public IReadOnlyList<DynamicPackageMetadata> Metadata()
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            return _packages.Select(pair =>
            {
                var package = pair.Value;
                var latest = package.Versions.Count > 0 ? package.Versions[^1].Version : (int?)null;
                return new DynamicPackageMetadata(
                    pair.Key,
                    package.OwnerKey,
                    package.AgentId,
                    package.Versions.Select(version => version.Version).ToArray(),
                    package.CurrentVersion > 0 ? package.CurrentVersion : null,
                    latest is { } top && top != package.CurrentVersion ? top : null,
                    package.RunId,
                    package.Phase == DynamicPackagePhase.Active);
            }).ToArray();
        }
    }

    /// <summary>
    /// 读取某个已定义版本的不可变 source 记录（控制台版本历史/回滚视图用）。
    /// 只读簿记，不走事务线性化域；unknown id 与越界版本都返回 null。
    /// </summary>
    /// <param name="pluginId">目标插件。</param>
    /// <param name="version">目标版本号（1 起，按 <see cref="Define"/> 顺序）。</param>
    public DynamicPackageVersion? GetVersion(string pluginId, int version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ThrowIfDisposed();
        lock (_gate)
        {
            if (!_packages.TryGetValue(pluginId, out var package)
                || version < 1 || version > package.Versions.Count)
            {
                return null;
            }

            return package.Versions[version - 1];
        }
    }

    private void PublishSnapshot()
    {
        // 构建与写入必须在同一 _gate 临界区内完成：Stop/Undefine 的协作核心在
        // _lifecycle 之外并发发布，若锁外构建，较早构建的陈旧投影可能晚于较新
        // 投影写入，把已返回的生命周期结果覆盖回旧状态（且无后续发布纠正）。
        // 锁序即写序 ⇒ 最后写入的快照总是投影最后一次临界区的状态。
        lock (_gate)
        {
            Volatile.Write(ref _snapshot, BuildSnapshotLocked());
        }

        CheckRetainedContexts();
    }

    // 调用方必须持 _gate：读取 Versions/Phase/RunId/Generation 等权威字段。
    private DynamicPackageState[] BuildSnapshotLocked()
        => _packages.Select(pair =>
        {
            var package = pair.Value;
            var current = package.CurrentVersion > 0
                ? package.Versions[package.CurrentVersion - 1]
                : null;
            var latest = package.Versions.Count > 0 ? package.Versions[^1] : null;
            var next = latest is not null && latest.Version != package.CurrentVersion
                ? latest
                : null;
            return new DynamicPackageState(
                pair.Key,
                package.Phase,
                current,
                next,
                package.RunId,
                package.Generation,
                package.LastFailure);
        }).ToArray();

    private static void AssertOwnerAndAvailable(Package package, string pluginId, string ownerKey, string? agentId)
    {
        if (package.OwnerKey != ownerKey || package.AgentId != agentId)
            throw new UnauthorizedAccessException($"dynamic plugin '{pluginId}' belongs to a different owner");
        if (package.Removal is not null) throw new InvalidOperationException("The dynamic definition is being removed.");
    }

    private Package RequirePackage(string pluginId)
    {
        // _packages 的全部写入都在 _gate 内：无锁读碰上并发 Add/Remove 的
        // rehash/迁移可能错报 not defined 或损坏桶结构，必须与写入同锁。
        lock (_gate)
        {
            return _packages.TryGetValue(pluginId, out var package)
                ? package
                : throw new InvalidOperationException($"dynamic plugin '{pluginId}' is not defined");
        }
    }

    private void AssertNoLifecycleOperation(string pluginId, Package package)
    {
        lock (_gate)
        {
            if (package.Starting is not null || package.Stopping is not null || package.Removal is not null)
                throw new InvalidOperationException($"dynamic plugin '{pluginId}' has an in-flight lifecycle operation");
        }
    }

    private static void ThrowIfFaulted(Package package, string pluginId)
    {
        if (package.Phase == DynamicPackagePhase.Faulted)
        {
            throw new InvalidOperationException(
                $"dynamic plugin '{pluginId}' is faulted; undefine and redefine it to recover" +
                (package.LastFailure is null ? string.Empty : $": {package.LastFailure.Message}"));
        }
    }

    private void ThrowIfRetentionFaulted()
    {
        if (Volatile.Read(ref _retentionFaulted) != 0)
            throw new InvalidOperationException("Retired artifacts remain alive; dispose and rebuild the dynamic registry before loading another generation.");
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>
    /// Stop/Undefine 的 disposed fail-fast 判据：disposal 尚在飞行时，外部与
    /// cleanup-flow 调用都要能 join 同一清理结算（main 的所有权语义）；只有
    /// disposal 已结算后才按里程碑纪律对后续入口 fail fast。
    /// </summary>
    private void ThrowIfDisposedForLifecycleJoin()
    {
        if (!_disposed) return;
        lock (_gate)
        {
            if (_disposal is null || _disposal.Task.IsCompleted) ThrowIfDisposed();
        }
    }
}
