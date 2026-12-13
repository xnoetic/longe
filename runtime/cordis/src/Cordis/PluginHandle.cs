namespace Cordis;

/// <summary>
/// A mounted plugin instance. Tracks activation state and exposes restart and
/// disposal. Created by <see cref="Context.Plugin(IPlugin, object?)"/>; the
/// activation lifecycle itself is driven by the root <see cref="Registry"/>.
/// </summary>
public sealed class PluginHandle : IAsyncDisposable
{
    // S-5, A-33. Identity is per activation. A closed view still masks the same keys,
    // so a retained context can never fall through to a newer provider in the root.
    internal sealed class InjectionView(IReadOnlySet<Type> keys, Dictionary<Type, object> values)
    {
        private Dictionary<Type, object>? _values = values;
        public bool Declares(Type key) => keys.Contains(key);
        public object? Read(Type key) => Volatile.Read(ref _values)?.GetValueOrDefault(key);
        public void Release() => Interlocked.Exchange(ref _values, null);
    }

    internal sealed class Activation(
        long desiredState,
        CleanupCauseSet? inheritedCleanupCauses,
        ServicePublicationBatch publications,
        InjectionView? injections)
    {
        public long DesiredState { get; } = desiredState;

        public EffectScope? Scope { get; set; }

        public CleanupCauseSet CleanupCauses { get; } = new(inheritedCleanupCauses);

        public ServicePublicationBatch Publications { get; } = publications;

        public InjectionView? Injections { get; } = injections;

        private readonly object _childrenGate = new();
        private readonly List<(PluginHandle Handle, TaskCompletionSource<Exception?> Outcome)> _children = [];
        private bool _childrenClosed;
        private bool _published;
        private readonly TaskCompletionSource<Exception?> _childFailure =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Exception?> ChildFailure => _childFailure.Task;

        public void ReportChildFailure(Exception failure) => _childFailure.TrySetResult(failure);

        // tracker 只属于本次 activation；普通 fork 继承它，下一代重新创建。
        public TaskCompletionSource<Exception?>? RegisterChild(PluginHandle handle)
        {
            lock (_childrenGate)
            {
                if (_published)
                {
                    return null;
                }

                if (_childrenClosed)
                {
                    throw new InvalidOperationException("The owning activation has closed required child registration.");
                }

                var outcome = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _children.Add((handle, outcome));
                return outcome;
            }
        }

        public async ValueTask JoinChildrenAsync(CancellationToken cancellation)
        {
            var index = 0;
            while (true)
            {
                (PluginHandle Handle, TaskCompletionSource<Exception?> Outcome) child;
                lock (_childrenGate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (index == _children.Count)
                    {
                        _childrenClosed = true;
                        return;
                    }

                    child = _children[index++];
                }

                // 任一 sibling 失败都释放 join，随后 scope cancellation/drain 回收仍阻塞的 child。
                var completed = await Task.WhenAny(child.Outcome.Task, _childFailure.Task).WaitAsync(cancellation);
                var failure = await completed;
                if (failure is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }

                cancellation.ThrowIfCancellationRequested();
                if (!child.Handle.IsActive)
                {
                    throw new InvalidOperationException(
                        $"Required child '{child.Handle.FiberId}' did not reach active state; use PluginMountPolicy.Optional for reactive mounts.");
                }
            }
        }

        public void CloseChildren(bool published = false)
        {
            lock (_childrenGate)
            {
                _childrenClosed = true;
                _published = published;
                _children.Clear();
            }
        }

        public TaskCompletionSource ApplyFinished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class ReconcileRequest(
        long desiredState,
        bool active,
        bool restart,
        Activation? deactivationTarget,
        Task<Exception?> predecessor,
        IDisposable? cleanupCauseLease)
    {
        public long DesiredState { get; } = desiredState;
        public bool Active { get; } = active;
        public bool Restart { get; } = restart;
        public InjectionView? Injections { get; set; }
        public Activation? DeactivationTarget { get; } = deactivationTarget;
        public Task<Exception?> Predecessor { get; } = predecessor;
        public IDisposable? CleanupCauseLease { get; } = cleanupCauseLease;
        public TaskCompletionSource<Exception?> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Context _parent;
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private Activation? _activation;
    private IDisposable? _parentRegistration;
    private bool _cleanupFinished;
    private int _disposed;
    private Task? _disposal;
    private LifecycleCorrelation? _disposalCorrelation;
    private EffectScope? _cleanupResidueScope;
    private Task<Exception?> _settlement = Task.FromResult<Exception?>(null);
    private long _desiredState;
    private int _isActive;
    private LifecycleCorrelation? _failureCorrelation;
    private int _phase = (int)PluginRowPhase.Pending;
    // 状态事实的投递队列（#1223 复审 #35）：入队与 phase 写入同在 _stateGate 内，
    // 因此入队顺序 = 决定顺序；_statusGate 是纯叶子锁，只保护队列，绝不在锁内派发事实。
    private readonly object _statusGate = new();
    private readonly Queue<FiberStatusFact> _statusQueue = new();
    private bool _drainingStatus;
    // Disposed 事实是否已入队（受 _stateGate 保护）：为 true 后不再接受任何非终态事实。
    private bool _statusClosed;

    internal PluginHandle(Context parent, IPlugin plugin, object? config)
    {
        _parent = parent;
        Plugin = plugin;
        Config = config;
        Inject = plugin.Inject.ToHashSet();
        FiberId = parent.RuntimeRoot.Registry.AllocateFiberId(plugin);
    }

    /// <summary>The mounted plugin.</summary>
    public IPlugin Plugin { get; }

    /// <summary>The config object passed at mount time, if any.</summary>
    public object? Config { get; }

    /// <summary>
    /// <c>internal/config</c> 等价的校验钩子：Loader 提交 volatile 更新前把已绑定的
    /// 候选 config 交给该委托，返回值作为候选参与普通字段比较；抛异常即候选无效
    /// （raw 保留、运行引用不变）。handle 级委托而非全局事件，由持有本 handle 的
    /// 更新方按 fiber 设置。
    /// </summary>
    public Func<object?, object?>? ResolveConfig { get; set; }

    /// <summary>The current activation's effect scope; null while inactive.</summary>
    internal EffectScope? ActivationScope => CurrentActivation()?.Scope;

    /// <summary>
    /// Root-unique identity of this mount, stable across restarts of the same
    /// handle. Used to correlate ordered <see cref="FiberStatusFact"/>s.
    /// </summary>
    public string FiberId { get; }

    internal IReadOnlySet<Type> Inject { get; }

    internal EffectScope ParentScope => _parent.Scope;

    /// <summary>Whether the plugin is currently applied.</summary>
    public bool IsActive => Volatile.Read(ref _isActive) != 0;

    /// <summary>Gets the latest lifecycle phase owned by this exact handle.</summary>
    public PluginRowPhase Phase => (PluginRowPhase)Volatile.Read(ref _phase);

    /// <summary>
    /// Completes when the current apply finishes; faults when apply throws a
    /// non-cancellation error. Cancellation requested by deactivation is a
    /// normal lifecycle outcome and completes successfully.
    /// Replaced on every (re)activation.
    /// </summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>Missing dependencies while pending; <c>null</c> once satisfied.</summary>
    internal HashSet<Type>? Pending { get; set; }

    /// <summary>Whether this handle has begun its terminal unmount.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Detached correlation of this handle's most recent failed desired
    /// generation, captured when the <see cref="FiberPhase.Failed"/> status
    /// fact is emitted and shared with every other reporting path of that
    /// failure. Cleared whenever a new desired generation is requested, so a
    /// reused exception instance can never conflate distinct handles or
    /// generations. Read-only diagnostic identity: it never carries live
    /// graph references.
    /// </summary>
    public LifecycleCorrelation? FailureCorrelation
    {
        get
        {
            lock (_stateGate)
            {
                using var lockRank0 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                return _failureCorrelation;
            }
        }
    }

    /// <summary>
    /// 调用方是否继承了当前 exact activation 子树中尚未结束的异步 cleanup callback。
    /// 只供外部 lifecycle authority 识别 self-flow，不改变 core 的 inline Dispose/Restart 规则。
    /// </summary>
    /// <remarks>
    /// 跨 await 及继承 execution context 的子任务共享此信息；callback 结束后立即失效。
    /// 此信息不是终态 receipt，也不包含其它 scope 的 service cleanup cause。
    /// </remarks>
    internal bool IsActiveCleanup
        => CurrentActivation()?.Scope is { } scope
            && LifecycleFlow.IsActiveScopeCleanupWithin(scope);

    internal void AttachToParent(IDisposable registration)
    {
        var detach = false;
        lock (_stateGate)
        {
            using var lockRank1 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            if (!_cleanupFinished)
            {
                _parentRegistration = registration;
            }
            else
            {
                detach = true;
            }
        }

        if (detach)
        {
            registration.Dispose();
        }
    }

    internal ReconcileRequest PrepareReconcile(
        bool active,
        bool restart,
        ServiceRegistration? cleanupCause = null)
    {
        lock (_stateGate)
        {
            using var lockRank2 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            // The low bit stores the desired activity; the remaining bits form
            // a monotonically increasing generation that invalidates queued work.
            var current = _desiredState;
            var generation = (current >> 1) + 1;
            var next = (generation << 1) | (active ? 1L : 0L);
            Volatile.Write(ref _desiredState, next);
            // A new desired generation invalidates any previous failure's
            // correlation: the same exception instance must never link two
            // generations of this handle.
            _failureCorrelation = null;
            var deactivationTarget = active ? null : _activation;
            var cleanupTarget = restart ? _activation : deactivationTarget;
            var cleanupCauseLease = cleanupCause is null || cleanupTarget is null
                ? null
                : cleanupTarget.CleanupCauses.Add(cleanupCause);
            var request = new ReconcileRequest(
                next,
                active,
                restart,
                deactivationTarget,
                _settlement,
                cleanupCauseLease);
            _settlement = request.Settlement.Task;
            return request;
        }
    }

    private bool IsCurrent(long desiredState)
        => Volatile.Read(ref _desiredState) == desiredState;

    internal bool IsCurrent(ReconcileRequest request)
        => IsCurrent(request.DesiredState);

    private Task Activate(ReconcileRequest request)
    {
        var desiredState = request.DesiredState;
        Activation activation;
        lock (_stateGate)
        {
            using var lockRank3 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            // _parent.Scope.IsDisposed 为无锁 volatile 读：_stateGate 内不得取 scope 锁（#1076）。
            if (IsDisposed || _parent.Scope.IsDisposed || !IsCurrent(desiredState) || (desiredState & 1) == 0)
            {
                return Task.CompletedTask;
            }

            if (_activation is not null)
            {
                return Completion;
            }

            activation = new Activation(
                desiredState,
                _parent.Scope.CleanupCauses,
                Registry.CreatePublicationBatch(),
                request.Injections);
            _activation = activation;
            Completion = activation.Completion.Task;
        }

        _ = ApplySafely(activation);
        return activation.Completion.Task;
    }

    internal void EmitStatus(
        FiberPhase phase,
        Exception? failure = null,
        LifecycleCorrelation? correlation = null,
        Activation? activation = null)
    {
        var rowPhase = (int)(phase switch
        {
            FiberPhase.Pending => PluginRowPhase.Pending,
            FiberPhase.Loading => PluginRowPhase.Loading,
            FiberPhase.Active => PluginRowPhase.Active,
            FiberPhase.Failed => PluginRowPhase.Failed,
            FiberPhase.Unloading => PluginRowPhase.Unloading,
            FiberPhase.Disposed => PluginRowPhase.Disposed,
            _ => throw new ArgumentOutOfRangeException(nameof(phase)),
        });
        long generation;
        bool drain;
        if (activation is not null)
        {
            lock (_stateGate)
            {
                using var lockRank4 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                // 成功状态与 exact generation 的认领同锁；旧 activation 不得覆盖新生命周期状态。
                if (!ReferenceEquals(_activation, activation)
                    || IsDisposed || !IsCurrent(activation.DesiredState)
                    || !IsActive || activation.Scope?.Cancellation.IsCancellationRequested == true)
                    return;
                Volatile.Write(ref _phase, rowPhase);
                generation = activation.DesiredState >> 1;
                drain = EnqueueStatusLocked(phase, failure, correlation, generation);
            }
        }
        else
        {
            lock (_stateGate)
            {
                using var lockRank23 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                // 终态事实一旦入队，之后决定的非终态事实一律拒绝（#1223 复审 #35）：
                // 并发 unmount 后迟到的 Pending 不能覆盖 Disposed，也不能回退可观察 phase。
                if (_statusClosed && phase != FiberPhase.Disposed)
                {
                    return;
                }

                // 卸载已开始（_disposed=1，Disposed 事实尚未入队）时迟到的 Pending 同样过期：
                // 它只可能来自 Track 返回的启动委托这种被 unmount 抛在后面的工作。
                if (phase == FiberPhase.Pending && IsDisposed)
                {
                    return;
                }

                _statusClosed |= phase == FiberPhase.Disposed;
                Volatile.Write(ref _phase, rowPhase);
                generation = correlation?.Generation ?? Volatile.Read(ref _desiredState) >> 1;
                drain = EnqueueStatusLocked(phase, failure, correlation, generation);
            }
        }

        // 投递留在所有 Cordis 族锁之外：监听器（投影、UI）可以在其中取任意锁。
        if (drain)
        {
            DrainStatusQueue();
        }
    }

    /// <summary>
    /// 按决定顺序把一条状态事实排入投递队列（调用方必须持有 <c>_stateGate</c>）。
    /// </summary>
    /// <param name="phase">本次转换的目标阶段。</param>
    /// <param name="failure">失败原因，仅 <see cref="FiberPhase.Failed"/> 或失败终态携带。</param>
    /// <param name="correlation">与告警通道共享的操作关联。</param>
    /// <param name="generation">事实所属的 desired-state 代次。</param>
    /// <returns>本次调用是否成为投递者，需要在调用方释放族锁后按 FIFO 投递。</returns>
    private bool EnqueueStatusLocked(
        FiberPhase phase,
        Exception? failure,
        LifecycleCorrelation? correlation,
        long generation)
    {
        lock (_statusGate)
        {
            _statusQueue.Enqueue(new FiberStatusFact
            {
                FiberId = FiberId,
                PluginTypeName = Plugin.GetType().FullName ?? Plugin.GetType().Name,
                Generation = generation,
                Phase = phase,
                Failure = failure,
                Correlation = correlation,
            });
            if (_drainingStatus)
            {
                // 已有投递者（可能是本线程内层重入）：FIFO 保证本次事实不会被更晚的事实越过。
                return false;
            }

            _drainingStatus = true;
            return true;
        }
    }

    /// <summary>按入队顺序投递状态事实；投递期间不持有任何 Cordis 族锁。</summary>
    /// <remarks>
    /// 只有 <see cref="EnqueueStatusLocked"/> 的投递者会进入这里（重入的内层调用只入队），
    /// 因此同一 handle 的事实顺序永远是决定顺序，不会出现 <see cref="FiberPhase.Disposed"/>
    /// 之后又投递 <see cref="FiberPhase.Pending"/> 的倒序。
    /// <para>
    /// 投递者身份只在两处释放：正常退出时在「队列空 → 置 false」这一把锁内完成，
    /// 异常退出时在 catch 里复位。不得改成无条件的 finally：循环内的正常退出先释放
    /// <c>_statusGate</c> 再执行 finally，这个窗口里别的线程入队时会成为新的投递者，
    /// 而 finally 又会把标志清成 false，第三个线程于是也能同时投递（两个投递者各自
    /// 取队首再派发，事实顺序不再等于决定顺序）。
    /// </para>
    /// </remarks>
    private void DrainStatusQueue()
    {
        try
        {
            while (true)
            {
                FiberStatusFact fact;
                lock (_statusGate)
                {
                    if (_statusQueue.Count == 0)
                    {
                        // 正常退出的唯一复位点：与「队列空」判定同一个临界区，
                        // 任何想成为投递者的线程要么看到这里的 false，要么看到仍在循环里的 true。
                        _drainingStatus = false;
                        return;
                    }

                    fact = _statusQueue.Dequeue();
                }

                _parent.RuntimeRoot.Events.EmitContained(FiberLifecycleEvents.Status, fact);
            }
        }
        catch
        {
            // 只有异常退出需要额外复位：此时没有「队列空」那一把锁可依赖，
            // 不复位会让后续事实再也无人投递（标志永为 true）。
            lock (_statusGate)
            {
                _drainingStatus = false;
            }

            throw;
        }
    }

    private async Task ApplySafely(Activation activation)
    {
        LockOrder.AssertPluginCodeAllowed();
        Exception? failure = null;
        var cleanupFailed = false;
        var expectedCancellation = false;
        var forkEntered = false;
        EffectScopeDisposalRequest? childFailureDisposal = null;
        EmitStatus(FiberPhase.Loading);
        try
        {
            if (Plugin is IConfigurablePlugin configurable)
            {
                configurable.AcceptConfig(Config);
            }

            forkEntered = true;
            var context = _parent.Fork(
                activation.ApplyFinished.Task,
                activation.CleanupCauses,
                activation.Publications,
                activation);
            activation.Scope = context.Scope;
            activation.Scope.FiberId = FiberId;
            activation.Publications.Scope = context.Scope;
            var apply = Plugin.ApplyAsync(context).AsTask();
            await Task.WhenAny(apply, activation.ChildFailure);
            if (activation.ChildFailure.IsCompletedSuccessfully)
            {
                failure = await activation.ChildFailure;
                activation.CloseChildren();
                // 先取消整棵 exact activation，但保留本次 cleanup outcome 的所有权。
                // disposal 的 quiescence 仍由下方真正 awaited 的 producer 控制，不能丢弃 apply。
                childFailureDisposal = context.Scope.RequestDisposal(EffectScopeDisposalOwner.Apply);
                try
                {
                    await apply;
                }
                catch (OperationCanceledException) when (context.Scope.Cancellation.IsCancellationRequested)
                {
                    // required child 是主失败；由它引起的 producer cancellation 不能覆盖它。
                }
                catch (Exception producerFailure) when (!ReferenceEquals(producerFailure, failure))
                {
                    failure = new AggregateException(
                        "Required child and parent apply both failed.", failure!, producerFailure);
                }
            }
            else
            {
                await apply;
                await activation.JoinChildrenAsync(context.Scope.Cancellation);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (failure is null)
        {
            try
            {
                var startConvergence = _parent.RuntimeRoot.Registry.PreparePublicationBatchCommit(
                    activation.Publications,
                    () => TryActivateForPublication(activation));

                if (startConvergence is null)
                {
                    lock (_stateGate)
                    {
                        using var lockRank5 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                        if (ReferenceEquals(_activation, activation))
                        {
                            Volatile.Write(ref _isActive, 0);
                        }
                    }

                    _parent.RuntimeRoot.Registry.AbortPublicationBatch(
                        activation.Publications,
                        new OperationCanceledException(
                            "The plugin activation was superseded before publication."));
                }

                activation.CloseChildren(published: startConvergence is not null);
                if (startConvergence is not null)
                {
                    // settlement 可以由 Completion continuation 完成，稳定 phase 必须先可见。
                    EmitStatus(FiberPhase.Active, activation: activation);
                }
                activation.Completion.TrySetResult();
                startConvergence?.Invoke();
                activation.ApplyFinished.TrySetResult();

                return;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        activation.CloseChildren();
        _parent.RuntimeRoot.Registry.AbortPublicationBatch(activation.Publications, failure);
        activation.ApplyFinished.TrySetResult();

        if (activation.Scope is { } scope)
        {
            // 注册在 unloading 标记处关闭，取消传播可能尚未到达子 scope；此窗口只认 exact scope token。
            expectedCancellation = failure is OperationCanceledException cancelled
                && (scope.Cancellation.IsCancellationRequested
                    || scope.IsDisposed && cancelled.CancellationToken == scope.Cancellation);
            var disposal = childFailureDisposal ?? scope.RequestDisposal(EffectScopeDisposalOwner.Apply);
            try
            {
                await disposal.WaitAsync();
            }
            catch (Exception cleanup)
            {
                if (disposal.OwnsOutcome)
                {
                    cleanupFailed = true;
                    lock (_stateGate)
                    {
                        using var lockRank6 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                        _cleanupResidueScope = scope;
                    }

                    failure = new AggregateException(
                        "Plugin apply and scope cleanup both failed.",
                        failure,
                        cleanup);
                }
            }
        }
        else if (forkEntered
            && failure is ObjectDisposedException disposed
            && disposed.ObjectName == typeof(Context).FullName
            && (IsDisposed || _parent.Scope.IsDisposed))
        {
            // 父 scope 在 Activate 进入后、_parent.Fork 创建子 scope 前开始卸载：
            // 属于父级停用/卸载赢得竞争的正常取消，不记为插件自身 Apply 失败。
            expectedCancellation = true;
        }

        lock (_stateGate)
        {
            using var lockRank7 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            if (ReferenceEquals(_activation, activation))
            {
                _activation = null;
                Volatile.Write(ref _isActive, 0);
            }
        }

        if (expectedCancellation && !cleanupFailed)
        {
            activation.Completion.TrySetResult();
        }
        else
        {
            var applyFailure = new PluginApplyException(Plugin, failure!, cleanupFailed);
            // Capture the failure correlation under the state gate so package
            // producers can share the exact failed generation's incident; it
            // is cleared when a new desired generation is requested. The
            // incident id matches the registry's unawaited reconcile alarm so
            // every reporting path of this failure deduplicates to one
            // incident.
            LifecycleCorrelation failureCorrelation;
            lock (_stateGate)
            {
                using var lockRank8 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                var generation = activation.DesiredState >> 1;
                failureCorrelation = new LifecycleCorrelation(
                    $"fiber:{FiberId}@{generation}",
                    LifecycleIdentityKind.Fiber,
                    FiberId,
                    generation,
                    LifecycleOperationKind.Activation);
                if (IsCurrent(activation.DesiredState))
                {
                    _failureCorrelation = failureCorrelation;
                }
            }

            // Emit the failed status before completing the activation task:
            // shared-correlation consumers must observe the fact before any
            // continuation of Completion can retire or mutate the owner.
            EmitStatus(FiberPhase.Failed, applyFailure, failureCorrelation);
            activation.Completion.TrySetException(applyFailure);
        }
    }

    internal async ValueTask ReconcileAsync(ReconcileRequest request)
    {
        Task completion = Task.CompletedTask;
        await _lifecycle.WaitAsync();
        try
        {
            if (!request.Active)
            {
                await DeactivateCoreAsync(request.DeactivationTarget);
                // cleanup 落定后才能回到 Pending；已被新 desired generation
                // 替代的请求与初次挂载时已经发布的 Pending 不重复通知。
                if (!IsDisposed
                    && IsCurrent(request.DesiredState)
                    && Phase is not PluginRowPhase.Pending)
                {
                    EmitStatus(FiberPhase.Pending);
                }

                return;
            }

            if (IsDisposed || !IsCurrent(request.DesiredState))
            {
                return;
            }

            if (request.Restart || !IsActive)
            {
                await RetryCleanupResidueCoreAsync().ConfigureAwait(false);
                await DeactivateCoreAsync(CurrentActivation());
                if (!IsDisposed && !_parent.Scope.IsDisposed && IsCurrent(request.DesiredState))
                {
                    completion = Activate(request);
                }
            }
        }
        finally
        {
            _lifecycle.Release();
        }

        await completion;
    }

    /// <summary>
    /// Waits until the latest requested activation generation settles. A
    /// superseded generation is ignored; a failure from the final generation
    /// is rethrown to the caller.
    /// </summary>
    /// <returns>The generation that was stable when the wait completed.</returns>
    public async ValueTask<long> AwaitSettledAsync()
    {
        while (true)
        {
            Task? disposal;
            Task<Exception?> settlement;
            lock (_stateGate)
            {
                using var lockRank9 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                disposal = _disposal;
                settlement = _settlement;
            }

            if (disposal is not null)
            {
                await disposal;
                lock (_stateGate)
                {
                    using var lockRank10 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                    return _desiredState >> 1;
                }
            }

            var failure = await settlement;
            long generation;
            lock (_stateGate)
            {
                using var lockRank11 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                if (!ReferenceEquals(settlement, _settlement))
                {
                    continue;
                }

                if (failure is null && _disposal is not null)
                {
                    continue;
                }

                generation = _desiredState >> 1;
            }

            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }

            return generation;
        }
    }

    private LifecycleCorrelation CreateDisposalCorrelationLocked()
    {
        var generation = _desiredState >> 1;
        return new LifecycleCorrelation(
            $"plugin-dispose:{FiberId}@{generation}:{Guid.NewGuid():N}",
            LifecycleIdentityKind.Fiber,
            FiberId,
            generation,
            LifecycleOperationKind.Dispose);
    }

    private Activation? CurrentActivation()
    {
        lock (_stateGate)
        {
            using var lockRank12 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            return _activation;
        }
    }

    private async ValueTask DeactivateCoreAsync(Activation? activation)
    {
        if (activation is null)
        {
            return;
        }

        EmitStatus(FiberPhase.Unloading);
        lock (_stateGate)
        {
            using var lockRank13 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            if (ReferenceEquals(_activation, activation))
            {
                Volatile.Write(ref _isActive, 0);
            }
        }

        Exception? scopeFailure = null;
        if (activation.Scope is { } scope)
        {
            var disposal = scope.RequestDisposal(EffectScopeDisposalOwner.Deactivation);
            try
            {
                await disposal.WaitAsync();
            }
            catch (Exception ex)
            {
                if (disposal.OwnsOutcome)
                {
                    scopeFailure = ex;
                    lock (_stateGate)
                    {
                        using var lockRank14 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                        _cleanupResidueScope = scope;
                    }
                }
            }
        }

        // A cancelled apply may still be waiting on its publication batch,
        // which converges on this very deactivation — abort it so the apply
        // fails fast instead of deadlocking against the waiter below. This
        // must happen after the scope disposal above: the disposal is what
        // cancels the apply, and the abort then releases the commit that is
        // waiting for this deactivation to settle.
        _parent.RuntimeRoot.Registry.AbortPublicationBatch(
            activation.Publications,
            new OperationCanceledException("The plugin was deactivated before its apply settled."));

        Exception? applyFailure = null;
        try
        {
            await activation.Completion.Task;
        }
        catch (Exception ex)
        {
            applyFailure = ex;
        }

        lock (_stateGate)
        {
            using var lockRank15 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            if (ReferenceEquals(_activation, activation))
            {
                _activation = null;
                Volatile.Write(ref _isActive, 0);
            }
        }

        if (scopeFailure is not null && applyFailure is not null)
        {
            throw new AggregateException(
                "Plugin scope disposal and apply completion both failed.",
                scopeFailure,
                applyFailure);
        }

        if (scopeFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(scopeFailure).Throw();
        }

        if (applyFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(applyFailure).Throw();
        }
    }

    /// <summary>
    /// Disposes the current apply (if any) and re-evaluates the plugin against
    /// the registry: re-applies immediately when dependencies are still
    /// satisfied, otherwise returns to the pending set. Also revives a plugin
    /// whose previous apply failed. An immediate call from this handle's own
    /// cleanup is idempotent; cleanup code that has yielded must use
    /// <see cref="RequestRestart"/>.
    /// 跨 await 的活动 cleanup 请求会经 internal/error 报告自等待风险，仍保留真实 join 语义。
    /// </summary>
    public async ValueTask RestartAsync()
    {
        var cleanupJoin = LifecycleFlow.ClassifyScopeCleanup(CurrentActivation()?.Scope);
        if (IsDisposed || cleanupJoin == LifecycleCleanupJoin.InlineSelf)
        {
            return;
        }

        var request = _parent.RuntimeRoot.Registry.PrepareRestart(this);
        if (cleanupJoin == LifecycleCleanupJoin.YieldedSelf)
        {
            var generation = request.DesiredState >> 1;
            LifecycleAlarm.ReportCleanupJoin(
                _parent.RuntimeRoot.Events,
                new LifecycleCorrelation(
                    $"cleanup-join:{FiberId}@{generation}:{Guid.NewGuid():N}",
                    LifecycleIdentityKind.Fiber,
                    FiberId,
                    generation,
                    LifecycleOperationKind.Restart));
        }
        await _parent.RuntimeRoot.Registry.ReconcileAsync(this, request);
    }

    /// <summary>
    /// Requests a restart without waiting for it. Cleanup callbacks use this
    /// method when awaiting <see cref="RestartAsync"/> would create a lifecycle cycle.
    /// </summary>
    public void RequestRestart()
    {
        if (IsDisposed)
        {
            return;
        }

        var request = _parent.RuntimeRoot.Registry.PrepareRestart(this);
        var generation = request.DesiredState >> 1;
        LifecycleAlarm.Observe(
            _parent.RuntimeRoot.Events,
            _parent.RuntimeRoot.Registry.ReconcileAsync(this, request).AsTask(),
            $"cordis/plugin-restart:{FiberId}@{generation}",
            // 与失败激活共用 `fiber:{FiberId}@{generation}` incidentId：
            // 同一次重启失败经告警与 fiber-status 两路到达时按 correlationId
            // 去重成一条事故（同 dispose 路径共享 _disposalCorrelation 的语义）。
            new LifecycleCorrelation(
                $"fiber:{FiberId}@{generation}",
                LifecycleIdentityKind.Fiber,
                FiberId,
                generation,
                LifecycleOperationKind.Restart));
    }

    /// <summary>
    /// 卸载插件并等待其作用域回收；同步 cleanup 重入只发起请求。
    /// 跨 await 的活动 cleanup 仍等待真实终态，并报告自等待风险；此时应使用 <see cref="RequestDispose"/>。
    /// </summary>
    public ValueTask DisposeAsync()
        => DisposeAsync(diagnoseJoin: true);

    private ValueTask DisposeAsync(bool diagnoseJoin)
    {
        TaskCompletionSource? completion = null;
        LifecycleCorrelation correlation;
        var cleanupJoin = LifecycleFlow.ClassifyScopeCleanup(CurrentActivation()?.Scope);
        var inlineCleanup = cleanupJoin == LifecycleCleanupJoin.InlineSelf;
        if (diagnoseJoin && cleanupJoin == LifecycleCleanupJoin.YieldedSelf)
        {
            LifecycleCorrelation diagnostic;
            lock (_stateGate)
            {
                using var lockRank = LockOrder.Enter(LockRank.PluginState, _stateGate);
                diagnostic = CreateDisposalCorrelationLocked();
            }
            LifecycleAlarm.ReportCleanupJoin(_parent.RuntimeRoot.Events, diagnostic);
        }
        lock (_stateGate)
        {
            using var lockRank16 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            correlation = _disposalCorrelation ??= CreateDisposalCorrelationLocked();
            if (_disposal is not null)
            {
                if (inlineCleanup)
                {
                    LifecycleAlarm.Observe(
                        _parent.RuntimeRoot.Events,
                        _disposal,
                        $"cordis/plugin-dispose:{FiberId}",
                        correlation);
                }

                return inlineCleanup ? ValueTask.CompletedTask : new ValueTask(_disposal);
            }

            Volatile.Write(ref _disposed, 1);
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = completion.Task;
        }

        if (inlineCleanup)
        {
            _ = Task.Run(() => DisposeCoreAsync(completion, correlation));
        }
        else
        {
            _ = DisposeCoreAsync(completion, correlation);
        }

        if (inlineCleanup)
        {
            LifecycleAlarm.Observe(
                _parent.RuntimeRoot.Events,
                completion.Task,
                $"cordis/plugin-dispose:{FiberId}",
                correlation);
        }

        return inlineCleanup ? ValueTask.CompletedTask : new ValueTask(completion.Task);
    }

    /// <summary>
    /// Requests disposal without waiting for it. Cleanup callbacks use this
    /// method when awaiting <see cref="DisposeAsync"/> would create a lifecycle cycle.
    /// </summary>
    public void RequestDispose()
    {
        var disposal = DisposeAsync(diagnoseJoin: false).AsTask();
        LifecycleCorrelation correlation;
        lock (_stateGate)
        {
            using var lockRank17 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            correlation = _disposalCorrelation!;
        }

        LifecycleAlarm.Observe(
            _parent.RuntimeRoot.Events,
            disposal,
            $"cordis/plugin-dispose:{FiberId}",
            correlation);
    }

    /// <summary>
    /// Retries only cleanup residue retained by the terminal disposal. The
    /// plugin remains untracked and disposed; this method never activates or
    /// reapplies producer code.
    /// </summary>
    public async ValueTask RetryCleanupAsync()
    {
        Task? disposal;
        lock (_stateGate)
        {
            using var lockRank18 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            disposal = _disposal;
        }

        if (disposal is null)
        {
            throw new InvalidOperationException("Plugin cleanup can be retried only after disposal starts.");
        }

        try
        {
            await disposal.ConfigureAwait(false);
        }
        catch
        {
            // The cached terminal failure is precisely why residue retry exists.
        }

        if (await RetryCleanupResidueCoreAsync().ConfigureAwait(false))
        {
            _parent.RuntimeRoot.Registry.CompleteRetainedCleanup(this);
        }
    }

    private async Task DisposeCoreAsync(
        TaskCompletionSource completion,
        LifecycleCorrelation correlation)
    {
        Exception? failure = null;
        try
        {
            await _lifecycle.WaitAsync();
            try
            {
                _parent.RuntimeRoot.Registry.Untrack(this);
                await DeactivateCoreAsync(CurrentActivation());
                await RetryCleanupResidueCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycle.Release();
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            IDisposable? parentRegistration;
            lock (_stateGate)
            {
                using var lockRank19 = LockOrder.Enter(LockRank.PluginState, _stateGate);
                _cleanupFinished = true;
                parentRegistration = _parentRegistration;
                _parentRegistration = null;
            }

            parentRegistration?.Dispose();
        }

        _parent.RuntimeRoot.Registry.CompleteUntrack(this, failure);
        EmitStatus(FiberPhase.Disposed, failure, correlation);
        if (failure is null)
        {
            completion.SetResult();
        }
        else
        {
            completion.SetException(failure);
        }
    }

    private async ValueTask<bool> RetryCleanupResidueCoreAsync()
    {
        EffectScope? residue;
        lock (_stateGate)
        {
            using var lockRank20 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            residue = _cleanupResidueScope;
        }

        if (residue is null)
        {
            return false;
        }

        await residue.RetryCleanupAsync().ConfigureAwait(false);
        lock (_stateGate)
        {
            using var lockRank21 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            if (!ReferenceEquals(_cleanupResidueScope, residue))
            {
                return false;
            }

            _cleanupResidueScope = null;
            return true;
        }
    }

    private bool TryActivateForPublication(Activation activation)
    {
        lock (_stateGate)
        {
            using var lockRank22 = LockOrder.Enter(LockRank.PluginState, _stateGate);
            if (!ReferenceEquals(_activation, activation)
                || IsDisposed
                || !IsCurrent(activation.DesiredState))
            {
                return false;
            }

            Volatile.Write(ref _isActive, 1);
            return true;
        }
    }
}
