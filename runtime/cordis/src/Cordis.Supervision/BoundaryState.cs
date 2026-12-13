using Cordis;

namespace Cordis.Supervision;

/// <summary>
/// 外部边界（MCP server 连接、Wasm 包、Typert face 等）在宿主观察面上的生命周期
/// 投影状态。这是各适配器权威生命周期的只读投影词汇，不是第二套状态机：
/// 权威代次与失效判定仍在各适配器自己的锁与引用语义里。
/// </summary>
public enum BoundaryLifecycleState
{
    /// <summary>边界建立中：首个连接/装载/发布尚未得出结果。</summary>
    Starting,

    /// <summary>依赖与准入已成功，能力当前可调用。</summary>
    Ready,

    /// <summary>退休/处置进行中：新调用已被拒绝，在途调用与清理正在排干。</summary>
    Retiring,

    /// <summary>暂不可用（断链/预算重连中/装载失败），但边界尚未终态。</summary>
    Unavailable,

    /// <summary>终态：边界已处置，晚到事件不得再改变状态或复活能力。</summary>
    Disposed,
}

/// <summary>
/// 一个外部边界的身份投影。全部字段都是对适配器既有权威标识的映射：
/// adapter kind + instance id 定位边界本身；mount id 是拥有它的插件挂载
/// （fiber）；activation generation 是宿主激活代次轴；connection epoch 是
/// 该边界自己的连接/会话代次轴（与 activation generation 不同轴，不得互替）；
/// contract version 是协商出的协议/ABI/face 契约标识。未建立或不适用的字段
/// 为 <see langword="null"/>，不伪造。
/// </summary>
/// <param name="AdapterKind">适配器类别（如 "mcp"、"typert"、"wasm"）。</param>
/// <param name="InstanceId">边界实例的稳定标识（适配器自 mint，进程内唯一）。</param>
/// <param name="MountId">拥有该边界的挂载身份（如 Cordis fiber id）；未知为 null。</param>
/// <param name="ActivationGeneration">宿主激活代次（exact authority 是
/// context 自身 activation 的 <c>Context.ActivationGeneration</c>：每 activation
/// 冻结，重启后旧 context 仍报旧代、新 context 报新代）；不适用为 null。</param>
/// <param name="ConnectionEpoch">边界自己的连接/会话代次令牌（仅诊断排序，不是权威判定）。</param>
/// <param name="ContractVersion">协商契约标识（协议版本/ABI/face schema 摘要）；未知为 null。</param>
public sealed record BoundaryIdentityView(
    string AdapterKind,
    string InstanceId,
    string? MountId = null,
    long? ActivationGeneration = null,
    string? ConnectionEpoch = null,
    string? ContractVersion = null);

/// <summary>
/// 一个边界在某时刻的受控状态投影：只含身份、状态、观察时间、来源与结构化
/// 错误码，不包含 endpoint 凭据、原始 payload 或其他敏感值。
/// </summary>
/// <param name="Identity">边界身份投影。</param>
/// <param name="State">投影生命周期状态。</param>
/// <param name="ObservedAt">快照观察时间（UTC）。</param>
/// <param name="Source">投影来源描述（适配器类型与访问器名），供诊断回链。</param>
/// <param name="LastErrorCode">最近一次结构化错误码（无则为 null）。</param>
public sealed record BoundaryStateView(
    BoundaryIdentityView Identity,
    BoundaryLifecycleState State,
    DateTimeOffset ObservedAt,
    string Source,
    string? LastErrorCode = null);

/// <summary>
/// 边界状态投影的注册表：适配器把只读投影工厂注册进来，诊断消费者
/// （Console / 快照导出）经 <see cref="Snapshot"/> 读取。注册表由
/// <c>LifecycleSupervisorPlugin</c> 作为服务提供——适配器必须经
/// <c>ctx.Inject([typeof(IBoundaryStateRegistry)], …)</c> 子作用域订阅
/// （服务晚挂/重挂时自动补注册，服务消失时随子作用域清理），不得一次性
/// <c>Get</c> 为 null 后永久跳过。注册表只是诊断面，不是权威；适配器行为
/// 不依赖它存在。
/// </summary>
public interface IBoundaryStateRegistry
{
    /// <summary>
    /// 注册一个投影来源：每次快照时惰性调用工厂取当前视图列表。
    /// 同一 <paramref name="ownerId"/> 再次注册视为换代替换：旧来源立即失效，
    /// 但旧订阅随后的 <see cref="IDisposable.Dispose"/> 按 exact 来源撤销，
    /// 不会误删同 owner 的后继注册（与 Wasm 包注册的 exact-entry 撤销同构）。
    /// 工厂在快照调用点同步执行，必须无副作用、不获取适配器内部锁以外的锁；
    /// 抛出时以显式 <see cref="BoundaryLifecycleState.Unavailable"/> 行呈现，
    /// 不静默删除。
    /// </summary>
    /// <param name="ownerId">注册属主标识（同 id 再注册替换旧来源）。</param>
    /// <param name="views">当前视图工厂。</param>
    /// <returns>撤销本来源的订阅；幂等，且只撤销本次注册的 exact 来源。</returns>
    IDisposable Register(string ownerId, Func<IReadOnlyList<BoundaryStateView>> views);

    /// <summary>
    /// 当前全部已注册来源的投影快照（按注册顺序拼接）。单个来源抛出时，
    /// 该来源以一条 <c>Unavailable</c> + <c>projection-failed</c> 错误码的
    /// 显式行呈现，其余来源照常；不整体失败也不静默变绿。
    /// </summary>
    IReadOnlyList<BoundaryStateView> Snapshot();
}

/// <summary>进程内默认实现：exact-entry 撤销 + owner 换代替换 + 快照惰性求值。</summary>
public sealed class BoundaryStateRegistry : IBoundaryStateRegistry
{
    private sealed class Source(string ownerId, Func<IReadOnlyList<BoundaryStateView>> views)
    {
        public string OwnerId { get; } = ownerId;

        public Func<IReadOnlyList<BoundaryStateView>> Views { get; } = views;
    }

    private readonly object _gate = new();
    private readonly List<Source> _sources = [];

    /// <inheritdoc />
    public IDisposable Register(string ownerId, Func<IReadOnlyList<BoundaryStateView>> views)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentNullException.ThrowIfNull(views);
        var source = new Source(ownerId, views);
        lock (_gate)
        {
            // 同 owner 再注册 = 换代替换：旧来源立即失效；旧订阅持有 exact
            // 来源引用，其晚到 Dispose 不会命中新来源。
            _sources.RemoveAll(existing => string.Equals(existing.OwnerId, ownerId, StringComparison.Ordinal));
            _sources.Add(source);
        }

        return new Subscription(this, source);
    }

    /// <inheritdoc />
    public IReadOnlyList<BoundaryStateView> Snapshot()
    {
        Source[] sources;
        lock (_gate)
        {
            sources = [.. _sources];
        }

        var result = new List<BoundaryStateView>();
        foreach (var source in sources)
        {
            IReadOnlyList<BoundaryStateView> views;
            try
            {
                views = source.Views();
            }
            catch (Exception failure)
            {
                // 投影失败不得静默：以显式 Unavailable 行可见，绝不删行变全绿。
                result.Add(new BoundaryStateView(
                    new BoundaryIdentityView("boundary-registry", source.OwnerId),
                    BoundaryLifecycleState.Unavailable,
                    DateTimeOffset.UtcNow,
                    $"{source.OwnerId}.views",
                    $"projection-failed:{failure.GetType().Name}"));
                continue;
            }

            result.AddRange(views);
        }

        return result;
    }

    /// <summary>exact 来源撤销：只移除该订阅注册的那一个来源实例。</summary>
    private void Revoke(Source source)
    {
        lock (_gate)
        {
            // List.Remove 用引用相等（Source 未覆写 Equals），即 exact-entry 判定。
            _ = _sources.Remove(source);
        }
    }

    private sealed class Subscription(BoundaryStateRegistry owner, Source source) : IDisposable
    {
        private int _active = 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _active, 0) == 1)
            {
                owner.Revoke(source);
            }
        }
    }
}
