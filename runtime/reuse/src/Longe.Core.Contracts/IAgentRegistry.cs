namespace Longe.Core;

/// <summary>
/// An owned Agent plus its disposer. Among consumers, only the handle holder
/// can tear this Agent down.
/// </summary>
public sealed class AgentHandle
{
    /// <summary>
    /// publication rollback 保留 primary failure 时，用于在 <see cref="Exception.Data"/>
    /// 中附属 secondary cleanup <see cref="Exception"/> 的稳定键。
    /// </summary>
    public const string CleanupFailureDataKey = "Longe.Core.AgentLoop.CleanupFailure";

    /// <summary>Creates an owned handle.</summary>
    /// <param name="agent">The published live Agent.</param>
    /// <param name="dispose">Memoized teardown for this exact Agent.</param>
    public AgentHandle(IAgent agent, Func<ValueTask> dispose)
    {
        Agent = agent ?? throw new ArgumentNullException(nameof(agent));
        _dispose = dispose ?? throw new ArgumentNullException(nameof(dispose));
    }

    private readonly Func<ValueTask> _dispose;

    /// <summary>Gets the published live Agent.</summary>
    public IAgent Agent { get; }

    /// <summary>
    /// Stops the loop, awaits its exit, unregisters the Agent, and unwinds its
    /// scoped world. Memoized: racing owners share one quiescence boundary.
    /// </summary>
    public ValueTask DisposeAsync() => _dispose();
}

/// <summary>
/// Awaited public registration for one already-constructed Agent. Racing or
/// repeated disposal observes one exact teardown completion and result.
/// </summary>
public sealed class AgentRegistration : IAsyncDisposable
{
    private readonly Lazy<Task> _disposal;

    internal AgentRegistration(IAgent agent, Func<ValueTask> dispose)
    {
        Agent = agent ?? throw new ArgumentNullException(nameof(agent));
        ArgumentNullException.ThrowIfNull(dispose);
        _disposal = new Lazy<Task>(
            () => DisposeCoreAsync(dispose),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets the exact Agent publication owned by this registration.</summary>
    public IAgent Agent { get; }

    /// <summary>Retires and fully tears down the exact Agent publication.</summary>
    public ValueTask DisposeAsync() => new(_disposal.Value);

    private static async Task DisposeCoreAsync(Func<ValueTask> dispose)
        => await dispose().ConfigureAwait(false);
}

/// <summary>
/// Scope-owned contribution to one Agent's phased teardown. Disposal removes
/// a not-yet-running contribution or awaits the same in-flight callback result.
/// </summary>
public sealed class AgentTeardownRegistration : IAsyncDisposable
{
    private readonly Func<ValueTask> _dispose;

    internal AgentTeardownRegistration(Func<ValueTask> dispose)
    {
        _dispose = dispose ?? throw new ArgumentNullException(nameof(dispose));
    }

    /// <summary>Unregisters this contribution or awaits its in-flight teardown.</summary>
    public ValueTask DisposeAsync() => _dispose();
}

/// <summary>
/// 创建者插件的生命周期，独立于父 Agent 和持久谱系。注册函数在 scope 已退出时必须拒绝，
/// 否则由 scope 在卸载时等待回调完成，返回的注册句柄可提前摘除回调。
/// </summary>
/// <param name="cancellation">创建者作用域开始卸载时触发的取消令牌。</param>
/// <param name="onDispose">向创建者注册可等待的清理回调。</param>
public sealed class AgentCreatorScope(CancellationToken cancellation, Func<Func<ValueTask>, IDisposable> onDispose)
{
    internal CancellationToken Cancellation { get; } = cancellation;

    internal Func<Func<ValueTask>, IDisposable> OnDispose { get; } =
        onDispose ?? throw new ArgumentNullException(nameof(onDispose));
}

/// <summary>Options for programmatically creating an Agent through the registry factory.</summary>
public sealed class CreateAgentOptions
{
    /// <summary>Creates creation options for one shared Agent/session identity.</summary>
    /// <param name="sessionId">The live Agent/session identity.</param>
    public CreateAgentOptions(SessionId sessionId)
    {
        SessionId = sessionId;
    }

    /// <summary>Gets the live Agent/session identity.</summary>
    public SessionId SessionId { get; }

    /// <summary>Gets or initializes per-Agent routing options.</summary>
    public AgentOptions? AgentOptions { get; init; }

    /// <summary>
    /// Gets or initializes the per-session working directory（dsh session.create 的 cwd）。
    /// null = composition 默认 cwd。header mint 权威在 finalize 时写入 durable header。
    /// </summary>
    public string? Cwd { get; init; }

    /// <summary>由 subagent owner 在创建前提供的 durable parent/mode/depth，mint 后不可更改。</summary>
    public SessionSubagentOrigin? SubagentOrigin { get; init; }

    /// <summary>
    /// 在 publication fence 内、pipeline 选择和 durable header mint 之前准备 unpublished Session。
    /// 用于显式 Preset 选择；失败不得发布 Session 或 Agent。
    /// </summary>
    public Func<ISession, CancellationToken, ValueTask>? PrepareSession { get; init; }

    /// <summary>
    /// 在 Session 已宣告（<c>session/created</c> 完成、可写）而 Agent 尚未登记时准备其 composition；
    /// 写入的事件经 live 订阅可见，抛出异常时回滚 Agent publication，已写入的 Session 历史保留。
    /// </summary>
    public Func<IAgent, CancellationToken, ValueTask>? Setup { get; init; }

    /// <summary>
    /// 在 Session 已宣告、Agent 登记之前安装资源，并把返回的资源所有权交给此 exact publication。
    /// 资源在 producer 与 disposal 通知全部静止后释放；失败时同样等待完整 rollback。
    /// callback 自身抛出异常时，必须先回收尚未返回的部分资源。
    /// </summary>
    public Func<IAgent, CancellationToken, ValueTask<IAsyncDisposable?>>? SetupTeardown { get; init; }

    /// <summary>Gets or initializes initial replay/fork history.</summary>
    public IReadOnlyList<SessionEvent>? Seed { get; init; }

    /// <summary>
    /// Gets or initializes the explicit fork-inherited prefix length of <see cref="Seed"/>
    ///（0 &lt;= InheritedEventCount &lt;= Seed.Count）。必需与 Seed 一起显式声明；
    /// seed 内该边界之后的事件是 child-owned seeded suffix，由
    /// <see cref="ISession.OwnEvents"/>/<see cref="ISession.IsOwnSeq"/> 与 durable header 区分。
    /// </summary>
    public SessionLogOffset? InheritedEventCount { get; init; }

    /// <summary>Gets or initializes the runtime owner, independent of session lineage.</summary>
    public IAgent? Owner { get; init; }

    /// <summary>插件持有的实例随创建作用域回收。由服务接管句柄并集中回收的调用方可省略。</summary>
    public AgentCreatorScope? CreatorScope { get; init; }

    /// <summary>仅约束创建或恢复过程的取消令牌。</summary>
    public CancellationToken Cancellation { get => _cancellation; init => _cancellation = value; }

    private CancellationToken _cancellation;

    internal CreateAgentOptions WithCancellation(CancellationToken cancellation)
    {
        var copy = (CreateAgentOptions)MemberwiseClone();
        copy._cancellation = cancellation;
        return copy;
    }
}

/// <summary>Options for resuming an Agent on a persisted session.</summary>
public sealed class ResumeAgentOptions
{
    /// <summary>Creates resume options for one persisted identity.</summary>
    /// <param name="resumeSessionId">The persisted session id to load.</param>
    public ResumeAgentOptions(SessionId resumeSessionId)
    {
        ResumeSessionId = resumeSessionId;
    }

    /// <summary>Gets the persisted session id to load.</summary>
    public SessionId ResumeSessionId { get; }

    /// <summary>Gets or initializes per-Agent routing options.</summary>
    public AgentOptions? AgentOptions { get; init; }

    /// <summary>
    /// Gets or initializes the per-session working directory（dsh session.create 的 cwd）。
    /// null = composition 默认 cwd。header mint 权威在 finalize 时写入 durable header。
    /// </summary>
    public string? Cwd { get; init; }

    /// <summary>Gets or initializes the runtime owner, independent of session lineage.</summary>
    public IAgent? Owner { get; init; }

    /// <summary>插件持有的实例随创建作用域回收。由服务接管句柄并集中回收的调用方可省略。</summary>
    public AgentCreatorScope? CreatorScope { get; init; }

    /// <summary>仅约束创建或恢复过程的取消令牌。</summary>
    public CancellationToken Cancellation { get => _cancellation; init => _cancellation = value; }

    private CancellationToken _cancellation;

    internal ResumeAgentOptions WithCancellation(CancellationToken cancellation)
    {
        var copy = (ResumeAgentOptions)MemberwiseClone();
        copy._cancellation = cancellation;
        return copy;
    }

    /// <summary>
    /// 在持久化 Session 已加载、preset pipeline 初始化之前准备未发布的 Session。
    /// </summary>
    public Func<ISession, CancellationToken, ValueTask>? PrepareSession { get; init; }

    /// <summary>
    /// 在 Session 已宣告（<c>session/created</c> 完成、可写）而 Agent 尚未登记时准备其 composition；
    /// 写入的事件经 live 订阅可见，抛出异常时回滚 Agent publication，已写入的 Session 历史保留。
    /// </summary>
    public Func<IAgent, CancellationToken, ValueTask>? Setup { get; init; }

    /// <summary>
    /// 在 Session 已宣告、Agent 登记之前安装资源，并把返回的资源所有权交给此 exact publication。
    /// 资源在 producer 与 disposal 通知全部静止后释放；失败时同样等待完整 rollback。
    /// callback 自身抛出异常时，必须先回收尚未返回的部分资源。
    /// </summary>
    public Func<IAgent, CancellationToken, ValueTask<IAsyncDisposable?>>? SetupTeardown { get; init; }
}

/// <summary>
/// Loop-owned factory registered on <see cref="IAgentRegistry"/>. Consumers
/// program against the registry without depending on the concrete loop package.
/// </summary>
public interface IAgentFactory
{
    /// <summary>Creates a new Agent on a caller-supplied session id.</summary>
    /// <param name="options">Identity, configuration, and optional seed.</param>
    /// <returns>The owned handle after publication and loop start complete.</returns>
    ValueTask<AgentHandle> CreateAgentAsync(CreateAgentOptions options);

    /// <summary>Prepares a persisted session and resumes an Agent on it.</summary>
    /// <param name="options">Persisted identity and configuration.</param>
    /// <returns>The owned handle after publication and loop start complete.</returns>
    ValueTask<AgentHandle> ResumeAsync(ResumeAgentOptions options);

    /// <summary>
    /// 退役一个由本 factory 发布、仍由它持有 <see cref="AgentHandle"/> 的 exact Agent：
    /// 等价于处置该 handle（停止 loop、完成 teardown 与 persistence final drain 并注销）。
    /// </summary>
    /// <param name="agent">要退役的 exact Agent publication。</param>
    /// <returns>本 factory 持有并已退役该 Agent 时为 true；不归本 factory 持有或已退役时为 false。</returns>
    ValueTask<bool> RetireAsync(IAgent agent) => ValueTask.FromResult(false);
}

/// <summary>
/// 一个 exact live Agent registry generation 的进程内 authority。捕获的 Agent、owner token
/// 与 root 状态不会再通过共享 SessionId 重新解析。
/// </summary>
public sealed class AgentGenerationLease : IDisposable
{
    private IDisposable? _operation;

    internal AgentGenerationLease(
        IAgent agent,
        AgentOwnerToken generation,
        bool isRoot,
        CancellationToken cancellation,
        IDisposable operation)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(operation);
        if (!ReferenceEquals(agent.Owner, generation))
        {
            throw new InvalidOperationException(
                "an Agent generation lease must capture the Agent's exact owner token");
        }

        Agent = agent;
        Generation = generation;
        IsRoot = isRoot;
        Cancellation = cancellation;
        _operation = operation;
    }

    /// <summary>取得本 lease 准入的 exact Agent publication。</summary>
    public IAgent Agent { get; }

    /// <summary>取得 <see cref="Agent"/> 的 exact 进程内 owner generation。</summary>
    public AgentOwnerToken Generation { get; }

    /// <summary>取得捕获的 registry entry 是否为顶层 root。</summary>
    public bool IsRoot { get; }

    /// <summary>取得该 exact Agent generation retirement 时触发的取消信号。</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>释放该 exact generation 保留的 owner operation。</summary>
    public void Dispose() => Interlocked.Exchange(ref _operation, null)?.Dispose();
}

/// <summary>
/// 一个 registry-owned cold resolution flight。多个 Gateway 共享其 completion；只有
/// <see cref="AgentResolutionTransition.StartsCold"/> 为 true 的 caller 启动 factory。
/// </summary>
public sealed class AgentColdStart
{
    private readonly TaskCompletionSource<IAgent> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<AgentColdStart>? _finish;
    private int _completed;

    internal AgentColdStart(
        SessionId id,
        Action<AgentColdStart> finish)
    {
        Id = id;
        _finish = finish ?? throw new ArgumentNullException(nameof(finish));
        _ = _completion.Task.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously
                | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    /// <summary>取得该 exact cold flight 的 SessionId。</summary>
    public SessionId Id { get; }

    /// <summary>取得 exact cold flight 的共享 completion。</summary>
    public Task<IAgent> Completion => _completion.Task;

    /// <summary>以 factory 返回的 exact Agent 完成该 cold flight。</summary>
    /// <param name="agent">factory 返回的 exact Agent reference。</param>
    public void Complete(IAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.Id != Id)
        {
            throw new InvalidOperationException(
                $"cold-start Agent id \"{agent.Id}\" does not match flight id \"{Id}\"");
        }

        Finish(() => _completion.TrySetResult(agent));
    }

    /// <summary>以 factory failure 完成该 cold flight。</summary>
    /// <param name="failure">需要原样 surface 给所有 waiters 的 failure。</param>
    public void Fail(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        Finish(() => _completion.TrySetException(failure));
    }

    private void Finish(Action complete)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        try
        {
            Interlocked.Exchange(ref _finish, null)?.Invoke(this);
        }
        finally
        {
            complete();
        }
    }
}

/// <summary>
/// 在一个 SessionId publication/start gate 内取得的同步 resolution cut。结果恰为 live
/// generation、pending publication 或 shared cold flight 三者之一。
/// </summary>
public sealed class AgentResolutionTransition
{
    internal AgentResolutionTransition(
        AgentGenerationLease? generation,
        Task<bool>? publication,
        AgentColdStart? coldStart,
        bool startsCold)
    {
        Generation = generation;
        Publication = publication;
        ColdStart = coldStart;
        StartsCold = startsCold;
    }

    /// <summary>取得 cut 时已经 live 的 exact generation。</summary>
    public AgentGenerationLease? Generation { get; }

    /// <summary>
    /// 取得 staged/announcing publication completion；true 表示 A 成功发布，false 表示 A
    /// rollback/detach，caller 应重新进入 resolution cut。
    /// </summary>
    public Task<bool>? Publication { get; }

    /// <summary>取得 registry-owned shared cold flight。</summary>
    public AgentColdStart? ColdStart { get; }

    /// <summary>取得当前 caller 是否赢得该 exact cold flight 的 factory-start authority。</summary>
    public bool StartsCold { get; }
}

/// <summary>Tracks live Agents and delegates creation to the registered factory.</summary>
public interface IAgentRegistry
{
    /// <summary>Registers the Agent-creation factory. Throws if a factory is already registered.</summary>
    /// <param name="factory">The loop-owned factory.</param>
    /// <returns>The disposer that clears the factory slot.</returns>
    IDisposable SetFactory(IAgentFactory factory);

    /// <summary>Creates and publishes a new Agent through the registered factory.</summary>
    /// <param name="options">Shared identity, session seed, and Agent options.</param>
    /// <returns>The handle after publication and loop start complete.</returns>
    /// <exception cref="AgentFactoryUnavailableException">未绑定 <see cref="IAgentFactory"/> 时抛出。</exception>
    ValueTask<AgentHandle> CreateAsync(CreateAgentOptions options);

    /// <summary>Loads a persisted session and resumes an Agent through the registered factory.</summary>
    /// <param name="options">Persisted identity and configuration.</param>
    /// <returns>The handle after publication and loop start complete.</returns>
    /// <exception cref="AgentFactoryUnavailableException">未绑定 <see cref="IAgentFactory"/> 时抛出。</exception>
    ValueTask<AgentHandle> ResumeAsync(ResumeAgentOptions options);

    /// <summary>插入已构造的 Agent，并等待它的创建通知完成后再返回。</summary>
    /// <param name="agent">待发布的 Agent。</param>
    /// <returns>可等待、exactly-once 的 exact Agent registration。</returns>
    ValueTask<AgentRegistration> RegisterAsync(IAgent agent);

    /// <summary>
    /// Registers one exact publication's ordered teardown contribution.
    /// Detach callbacks settle before any drain callback; every drain settles
    /// before any settle callback. All stages are attempted when one fails.
    /// </summary>
    /// <param name="agent">The exact live Agent publication.</param>
    /// <param name="detach">Optional listener/admission detach stage.</param>
    /// <param name="drain">Optional process/resource drain stage.</param>
    /// <param name="settle">Optional worker/timer/error-publication settle stage.</param>
    /// <returns>A scope-owned asynchronous registration.</returns>
    AgentTeardownRegistration RegisterTeardown(
        IAgent agent,
        Func<ValueTask>? detach = null,
        Func<ValueTask>? drain = null,
        Func<ValueTask>? settle = null);

    /// <summary>
    /// Claims one keyed finalizer for the exact Agent publication and service generation.
    /// Finalizers run after every detach/drain/settle contribution and the awaited
    /// <c>agent/disposed</c> notification. A new owner atomically supersedes the prior
    /// generation without running its stale callback.
    /// </summary>
    /// <param name="agent">The exact live Agent publication.</param>
    /// <param name="key">Stable service key identifying the single finalization owner.</param>
    /// <param name="owner">Exact service generation that owns the callback.</param>
    /// <param name="finalize">Final action after every event producer has settled.</param>
    /// <returns>
    /// The asynchronous registration when this call claimed the key; otherwise
    /// <see langword="null"/> when the same service generation already owns it.
    /// </returns>
    AgentTeardownRegistration? TryRegisterFinalizer(
        IAgent agent,
        Type key,
        object owner,
        Func<ValueTask> finalize);

    /// <summary>Inserts an already-constructed Agent without announcing it.</summary>
    /// <param name="agent">The prepared, unpublished Agent.</param>
    /// <param name="owner">Runtime creator Agent, or <see langword="null"/> for a top-level root.</param>
    /// <returns>
    /// A staged-publication rollback closure. Once announcement starts, callers
    /// must use <see cref="ExitAsync"/> instead of this synchronous closure.
    /// </returns>
    IDisposable Enter(IAgent agent, IAgent? owner);

    /// <summary>移除仍由该 exact Agent 占用的条目，并等待已发布的销毁通知全部完成。</summary>
    /// <param name="agent">需要退出 registry 的 exact Agent 实例。</param>
    ValueTask ExitAsync(IAgent agent);

    /// <summary>
    /// 等待此前通过 <see cref="Enter"/> 插入的 Agent 完成 serial 创建派发（<c>agent/created</c>）。
    /// listener 依序执行并被 await；任一失败使发布失败并跳过后续 listener，bailed 结果提前结束派发。
    /// </summary>
    /// <param name="agent">已经插入且仍 live 的 Agent。</param>
    /// <param name="source">创建来源（startup / resume / clear / compact）。</param>
    /// <param name="signal">传给 listener 的创建取消信号；无工厂信号时传 <see cref="CancellationToken.None"/>。</param>
    ValueTask AnnounceAsync(IAgent agent, SessionStartSource source, CancellationToken signal = default);

    /// <summary>
    /// 退役一个 exact live Agent publication：委托给已注册的 factory（等价于处置它发布时
    /// 交出的 <see cref="AgentHandle"/>）。宿主在永久删除会话之前用它停止并注销该会话的
    /// live Agent；registry 自身不持有 handle，因此不经 factory 发布的 Agent 无法退役。
    /// </summary>
    /// <param name="agent">要退役的 exact Agent publication。</param>
    /// <returns>factory 持有并已退役该 Agent 时为 true；否则为 false（未注册 factory、不归其持有或已退役）。</returns>
    ValueTask<bool> RetireAsync(IAgent agent) => ValueTask.FromResult(false);

    /// <summary>Looks up a live Agent.</summary>
    /// <param name="id">The shared Agent/session id.</param>
    /// <returns>The Agent, or <see langword="null"/> when no live Agent has that id.</returns>
    IAgent? Get(SessionId id);

    /// <summary>
    /// 查一个已进入退役管线的 exact Agent：已离开 live 表（<see cref="Get"/> 不再命中）
    /// 且 <see cref="ExitAsync"/> 的收尾尚未完成。返回值是在调用瞬间满足「已开始
    /// ExitAsync 且其收尾尚未完成、并且该代的 <c>agent/created</c> 派发已尝试」的
    /// exact 引用；不存在或不唯一时返回 <see langword="null"/>。
    /// </summary>
    /// <remarks>
    /// 命中只说明该 exact 代仍在退役收尾中；此时能否再写入 durable inbox 由
    /// <see cref="IAgent.InjectAsync"/> 自己的 disposal 期准入（disposal window
    /// admission）决定——调用方不应据本方法的返回值推断 agent 仍可唤醒或可接新任务。
    /// 默认实现返回 <see langword="null"/>；需要模拟退役窗口的测试替身可覆写。
    /// </remarks>
    /// <param name="id">共享的 Agent/Session identity。</param>
    /// <returns>退役窗口内唯一未完的 exact Agent publication，无命中返回 <see langword="null"/>。</returns>
    IAgent? GetRetiring(SessionId id) => null;

    /// <summary>
    /// 尝试准入共享 SessionId 当前的 exact live generation。返回的 lease 在 registry lock
    /// 内同时捕获 Agent、owner token 与 root identity。
    /// </summary>
    /// <param name="id">共享的 Agent/Session identity。</param>
    /// <returns>exact generation lease；没有 live generation 时返回 <see langword="null"/>。</returns>
    AgentGenerationLease? TryAcquireGeneration(SessionId id);

    /// <summary>尝试准入一个 exact Agent publication，不通过共享 SessionId 重新解析。</summary>
    /// <param name="agent">要求仍 current 且 live 的 exact Agent reference。</param>
    /// <returns>exact generation lease；该 publication retirement 后返回 <see langword="null"/>。</returns>
    AgentGenerationLease? TryAcquireExactGeneration(IAgent agent);

    /// <summary>
    /// 在共享的 per-SessionId publication/start gate 内，原子观察 live/publishing state，
    /// 或取得/加入 exact cold flight。该同步 cut 不执行 notification 或 factory work。
    /// </summary>
    /// <param name="id">需要解析的共享 Agent/Session identity。</param>
    /// <returns>live、publication wait 或 cold-flight transition。</returns>
    AgentResolutionTransition ObserveOrBeginColdStart(SessionId id);

    /// <summary>
    /// Tests whether a live Agent was created through one exact parent Agent.
    /// Runtime ownership is independent of durable session lineage.
    /// </summary>
    /// <param name="id">The candidate child Agent's shared id.</param>
    /// <param name="owner">The expected runtime creator Agent.</param>
    /// <returns><see langword="true"/> only while the exact child entry is live under that owner.</returns>
    bool IsOwnedBy(SessionId id, IAgent owner);

    /// <summary>All live Agents, in registration order.</summary>
    IReadOnlyList<IAgent> List();

    /// <summary>
    /// All live Agents whose <c>agent/created</c> dispatch has already begun or completed,
    /// in registration order. Staged publications entered through <see cref="Enter"/> that
    /// have not started announcing are excluded: they still surface through their future
    /// creation notification instead of a snapshot. Snapshot consumers that claim resources
    /// on listed Agents (e.g. persistence attach) must use this list so a publication that
    /// may still be rolled back is never claimed before its dispatch ordering is fixed.
    /// </summary>
    IReadOnlyList<IAgent> ListPublished() => List();

    /// <summary>All live top-level Agents in registration order.</summary>
    IReadOnlyList<IAgent> Roots();
}

/// <summary>
/// registry 未绑定 <see cref="IAgentFactory"/> 时由 <see cref="IAgentRegistry.CreateAsync"/> /
/// <see cref="IAgentRegistry.ResumeAsync"/> 抛出的异常。与 <see cref="InboxAdmissionConflictException"/>
/// 同为对 <see cref="InvalidOperationException"/> 的专用子类型区分，用来和其他
/// <see cref="InvalidOperationException"/> 用法（如 factory 自身的 resume 失败）分开。
/// </summary>
public sealed class AgentFactoryUnavailableException : InvalidOperationException
{
    /// <summary>创建异常。</summary>
    /// <param name="message">失败描述。</param>
    public AgentFactoryUnavailableException(string message)
        : base(message)
    {
    }
}
