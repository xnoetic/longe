namespace Cordis;

internal sealed class CleanupCauseSet(CleanupCauseSet? parent = null)
{
    private sealed class Lease(CleanupCauseSet owner, ServiceRegistration registration) : IDisposable
    {
        private CleanupCauseSet? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Remove(registration);
    }

    private readonly object _gate = new();
    private readonly Dictionary<ServiceRegistration, int> _registrations =
        new(ReferenceEqualityComparer.Instance);

    public IDisposable Add(ServiceRegistration registration)
    {
        lock (_gate)
        {
            _registrations.TryGetValue(registration, out var count);
            _registrations[registration] = count + 1;
        }

        return new Lease(this, registration);
    }

    public bool Contains(ServiceRegistration registration)
    {
        lock (_gate)
        {
            if (_registrations.ContainsKey(registration))
            {
                return true;
            }
        }

        return parent?.Contains(registration) == true;
    }

    public EffectScope[] SnapshotOwners()
    {
        EffectScope[] owners;
        lock (_gate)
        {
            owners = _registrations.Keys.Select(registration => registration.Owner).ToArray();
        }

        if (parent is null)
        {
            return owners;
        }

        return owners
            .Concat(parent.SnapshotOwners())
            .Distinct<EffectScope>(ReferenceEqualityComparer.Instance)
            .ToArray();
    }

    private void Remove(ServiceRegistration registration)
    {
        lock (_gate)
        {
            var count = _registrations[registration] - 1;
            if (count == 0)
            {
                _registrations.Remove(registration);
            }
            else
            {
                _registrations[registration] = count;
            }
        }
    }
}

/// <summary>The registration and cleanup state of an <see cref="EffectScope"/>.</summary>
public enum EffectScopeState
{
    /// <summary>The scope accepts effects and child scopes.</summary>
    Active,

    /// <summary>The scope and all descendants reject new registrations while cleanup runs.</summary>
    Unloading,

    /// <summary>Cleanup has finished and its outcome is available from <see cref="EffectScope.DisposeAsync"/>.</summary>
    Disposed,
}

internal enum EffectScopeDisposalOwner
{
    External,
    Apply,
    Deactivation,
}

internal readonly record struct EffectScopeDisposalRequest(
    Task Completion,
    bool OwnsOutcome,
    bool InlineCleanup,
    EffectScopeDisposalOwner Owner)
{
    public ValueTask WaitAsync()
        => InlineCleanup ? ValueTask.CompletedTask : new ValueTask(Completion);
}

/// <summary>
/// An effect scope (cordis "fiber"): owns every effect registered through its
/// context — event subscriptions, disposers, and child scopes — and reclaims
/// them in reverse registration order (LIFO) when disposed.
/// <para>
/// The discipline that makes hot reload and plugin deactivation possible:
/// everything a plugin registers must be reclaimable through its scope.
/// </para>
/// </summary>
public sealed class EffectScope : IAsyncDisposable
{
    private sealed class EffectRegistration(
        EffectScope owner,
        Func<ValueTask> callback,
        Action invalidate,
        string? label) : IDisposable
    {
        private EffectScope? _owner = owner;

        public Func<ValueTask> Callback { get; } = callback;

        public Action Invalidate { get; } = invalidate;

        /// <summary>诊断标签（#196）：注册来源的静态描述，供 scope 检查器预览 dispose 顺序。</summary>
        public string Label { get; } = label ?? "disposer";

        public bool RetainOnFailure { get; } = true;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.RemoveDisposer(this);

        public void Detach() => Interlocked.Exchange(ref _owner, null);
    }

    private static long s_scopeOrdinal;

    private readonly object _gate = new();
    private readonly List<EffectRegistration> _disposers = new();
    private readonly List<EffectScope> _children = new();
    private readonly CancellationTokenSource _cts;
    private readonly CancellationToken _cancellation;
    private EffectScope? _parent;
    private readonly LexicalLineage _lexicalLineage;
    private Task? _disposal;
    private EffectScopeDisposalOwner _disposalOwner;
    private Task _invalidation = Task.CompletedTask;
    private Task? _quiescence;
    private List<EffectRegistration> _cleanupResidue = [];
    private List<EffectScope> _childCleanupResidue = [];
    private Task? _cleanupRetry;
    // volatile：写入仍只发生在 _gate 内；读取方（State/IsDisposed）无锁，见 LockOrder 规约。
    private volatile EffectScopeState _state;

    /// <summary>
    /// 创建期不可变的血缘节点（#1223 复审 #35）：只记录 scope 身份，不持有任何 scope 引用。
    /// </summary>
    private sealed class LexicalLineage(long id, LexicalLineage? parent)
    {
        /// <summary>该节点对应的 scope 的 <see cref="ScopeId"/>（进程内唯一）。</summary>
        public long Id { get; } = id;

        /// <summary>创建期父 scope 的血缘节点；root 为 <c>null</c>。</summary>
        public LexicalLineage? Parent { get; } = parent;
    }

    internal EffectScope(
        Context context,
        EffectScope? parent,
        CleanupCauseSet? cleanupCauses = null)
    {
        Context = context;
        _parent = parent;
        CleanupCauses = cleanupCauses;
        _cts = parent is null
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(parent.Cancellation);
        _cancellation = _cts.Token;
        ScopeId = Interlocked.Increment(ref s_scopeOrdinal);
        _lexicalLineage = new LexicalLineage(ScopeId, parent?._lexicalLineage);
    }

    /// <summary>进程内单调的 scope 身份，用于监督告警的稳定 label。</summary>
    internal long ScopeId { get; }

    /// <summary>The context this scope belongs to.</summary>
    public Context Context { get; private set; }

    /// <summary>
    /// Gets the parent scope within the same registration authority. A bounded
    /// subtree cannot traverse this property into its process-global owner.
    /// </summary>
    public EffectScope? Parent
    {
        get
        {
            var parent = _parent;
            if (parent is not null
                && Context.RegistrationBoundary is not null
                && !ReferenceEquals(
                    Context.RegistrationBoundary,
                    parent.Context.RegistrationBoundary))
            {
                throw new InvalidOperationException(
                    "a bounded effect scope cannot expose a broader parent authority");
            }

            return parent;
        }
    }

    internal EffectScope? RuntimeParent => _parent;

    /// <summary>
    /// 判断本 scope 是否是 <paramref name="descendant"/> 的自身或创建期祖先。
    /// </summary>
    /// <remarks>
    /// DEBUG 锁序判定专用（#1223 复审 #35）。运行时父指针 <see cref="RuntimeParent"/> 会在
    /// <c>DisposeCoreAsync</c> 的 finally 中清空，且清空只持子 scope 的 <c>_gate</c>，因此
    /// 「先快照祖先链、再逐层加锁」的线程可能在取得子 scope 锁时看到已清空的父指针；
    /// 用可被清空的运行时父指针判定「祖先→后代」会把合法加锁误判为同级乱序。
    /// 血缘在创建期固定，并且只保存 scope 身份（<see cref="ScopeId"/>）而不保存 scope 引用，
    /// 所以既不受并发清空影响，也不会延长任何已回收 scope 的引用链。
    /// </remarks>
    internal bool IsLexicalSelfOrAncestorOf(EffectScope descendant)
    {
        for (var node = descendant._lexicalLineage; node is not null; node = node.Parent)
        {
            if (node.Id == ScopeId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The fiber this scope belongs to, marked on a plugin activation scope by
    /// <see cref="PluginHandle"/>. Service ownership snapshots walk the parent
    /// chain to the nearest marked scope so effects registered from sub-forks
    /// still attribute to the plugin fiber.
    /// </summary>
    internal string? FiberId { get; set; }

    internal CleanupCauseSet? CleanupCauses { get; }

    /// <summary>The current registration and cleanup state.</summary>
    /// <remarks>
    /// 无锁 volatile 读（#1076）：<c>Registry._gate</c> 与 <c>PluginHandle._stateGate</c>
    /// 内会读取 scope 状态，若此处取 scope 锁就与「scope 链锁内 publish 进入 Registry」
    /// 构成锁序倒置。状态只在 <c>_gate</c> 内单调推进（Active → Unloading → Disposed），
    /// 读到的是某一时刻的快照；需要与 unloading 原子互斥的注册一律走
    /// <see cref="TryRunWhileHierarchyActive(Action)"/> 的锁链复核。
    /// </remarks>
    public EffectScopeState State => _state;

    /// <summary>Whether this scope has started unloading or has finished disposal.</summary>
    public bool IsDisposed => State != EffectScopeState.Active;

    /// <summary>Cancelled when this scope or any ancestor scope begins disposal.</summary>
    public CancellationToken Cancellation => _cancellation;

    /// <summary>
    /// Detached read-only diagnostics projection（#196）：按真实 dispose 语义排序——
    /// children 逆序先于自身 disposers 逆序回收。逐节点锁内拷贝、锁外递归：
    /// 不持有跨层锁，树在并发 dispose 下可能呈现轻微撕裂，但每个节点自身一致，
    /// 且快照不携带任何可回收引用。
    /// </summary>
    public EffectScopeSnapshot SnapshotDiagnostics()
    {
        List<EffectScope> children;
        List<EffectRegistration> disposers;
        EffectScopeState state;
        int residue;
        int childResidue;
        lock (_gate)
        {
            using var lockRank1 = LockOrder.Enter(LockRank.Scope, this);
            state = _state;
            children = _children.ToList();
            disposers = _disposers.ToList();
            residue = _cleanupResidue.Count;
            childResidue = _childCleanupResidue.Count;
        }

        return new EffectScopeSnapshot(
            ScopeId,
            FiberId,
            state,
            _cancellation.IsCancellationRequested,
            // 真实回收顺序：children 逆序先回收，再逆序跑自身 disposers。
            Children: children
                .AsEnumerable().Reverse()
                .Select(child => child.SnapshotDiagnostics())
                .ToArray(),
            Disposers: disposers
                .AsEnumerable().Reverse()
                .Select(disposer => disposer.Label)
                .ToArray(),
            CleanupResidue: residue,
            ChildCleanupResidue: childResidue);
    }

    private string AlarmSource
        => $"cordis/scope-dispose:{FiberId ?? $"scope#{ScopeId}"}";

    private LifecycleCorrelation DisposalCorrelation()
        => new(
            $"scope-dispose:{ScopeId}:{Guid.NewGuid():N}",
            LifecycleIdentityKind.Scope,
            FiberId ?? $"scope#{ScopeId}",
            ScopeId,
            LifecycleOperationKind.Dispose);

    internal void Attach(Context context) => Context = context;

    internal bool TryAddChild(EffectScope child)
    {
        ArgumentNullException.ThrowIfNull(child);
        var added = TryRunWhileHierarchyActive(() => _children.Add(child));
        if (!added)
        {
            child.RejectUnattachedScope();
        }

        return added;
    }

    private void RejectUnattachedScope()
    {
        lock (_gate)
        {
            using var lockRank2 = LockOrder.Enter(LockRank.Scope, this);
            _state = EffectScopeState.Disposed;
        }

        _cts.Dispose();
    }

    internal void RemoveChild(EffectScope child)
    {
        lock (_gate)
        {
            using var lockRank3 = LockOrder.Enter(LockRank.Scope, this);
            _children.Remove(child);
        }
    }

    /// <summary>Registers a synchronous disposer, run when this scope is disposed.</summary>
    /// <returns>A registration that removes the disposer without invoking it.</returns>
    public IDisposable OnDispose(Action disposer, string? label = null)
        => OnDispose(() =>
        {
            disposer();
            return default;
        }, label);

    /// <summary>
    /// Registers a disposer to run when this scope is disposed.
    /// </summary>
    /// <param name="label">诊断标签；缺省记为 <c>disposer</c>，供 scope 检查器展示。</param>
    /// <returns>A registration that removes the disposer without invoking it.</returns>
    /// <exception cref="ObjectDisposedException">The scope has started unloading.</exception>
    public IDisposable OnDispose(Func<ValueTask> disposer, string? label = null)
        => RegisterEffect(disposer, static () => { }, label: label);

    /// <summary>
    /// Publishes an owned resource while this scope and every ancestor are
    /// active, with cleanup already visible to a reentrant disposal.
    /// </summary>
    /// <param name="disposer">Scope teardown callback awaited in LIFO order once <paramref name="publish"/> commits.</param>
    /// <param name="publish">Synchronous publication action executed inside the hierarchy-active cut.</param>
    /// <param name="invalidate">Optional synchronous retirement hook invoked before async cleanup begins.</param>
    /// <param name="label">Optional diagnostic label shown in scope inspectors.</param>
    /// <returns>An idempotent handle that detaches the scope disposer without invoking it.</returns>
    /// <exception cref="ObjectDisposedException">The scope or an ancestor has started unloading.</exception>
    public IDisposable RegisterEffect(
        Func<ValueTask> disposer,
        Action publish,
        Action? invalidate = null,
        string? label = null)
    {
        ArgumentNullException.ThrowIfNull(disposer);
        ArgumentNullException.ThrowIfNull(publish);

        var setup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = 0;

        async ValueTask DisposeAfterSetup()
        {
            await setup.Task;
            if (Volatile.Read(ref committed) != 0)
            {
                await disposer();
            }
        }

        var registration = new EffectRegistration(
            this,
            DisposeAfterSetup,
            invalidate ?? (static () => { }),
            label);
        // 分配移到锁外；发布仍与祖先 unloading 共用锁链，不能提前释放祖先锁。
        var registered = TryRunWhileHierarchyActive(() =>
        {
            _disposers.Add(registration);
            try
            {
                publish();
                Volatile.Write(ref committed, 1);
            }
            finally
            {
                setup.TrySetResult();
                if (Volatile.Read(ref committed) == 0)
                {
                    registration!.Dispose();
                }
            }
        });

        if (!registered)
        {
            setup.TrySetResult();
            throw new ObjectDisposedException(
                GetType().FullName,
                "Cannot register an effect on an unloading or disposed scope.");
        }

        return registration!;
    }

    internal bool TryRunWhileHierarchyActive(Action action)
    {
        var hierarchy = new List<EffectScope>();
        for (var scope = this; scope is not null; scope = scope._parent)
        {
            hierarchy.Add(scope);
        }

        hierarchy.Reverse();
        return TryRunWhileHierarchyActive(hierarchy, 0, action);
    }

    private static bool TryRunWhileHierarchyActive(
        IReadOnlyList<EffectScope> hierarchy,
        int index,
        Action action)
    {
        var scope = hierarchy[index];
        lock (scope._gate)
        {
            using var lockRank = LockOrder.Enter(LockRank.Scope, scope);
            if (scope._state != EffectScopeState.Active)
            {
                return false;
            }

            if (index + 1 < hierarchy.Count)
            {
                return TryRunWhileHierarchyActive(hierarchy, index + 1, action);
            }

            action();
            return true;
        }
    }

    /// <summary>
    /// Registers work that must stop producing effects before disposal can
    /// finish. The caller must set this before starting disposal.
    /// </summary>
    internal void SetQuiescence(Task quiescence)
    {
        ArgumentNullException.ThrowIfNull(quiescence);
        lock (_gate)
        {
            using var lockRank4 = LockOrder.Enter(LockRank.Scope, this);
            if (_quiescence is not null && !ReferenceEquals(_quiescence, quiescence))
            {
                throw new InvalidOperationException("An effect scope can have only one quiescence task.");
            }

            _quiescence = quiescence;
        }
    }

    /// <summary>
    /// Adds owner-scoped work that must settle after registration closes and
    /// before cleanup callbacks begin. Multiple contributions are joined.
    /// </summary>
    internal void AddQuiescence(Task quiescence)
    {
        ArgumentNullException.ThrowIfNull(quiescence);
        lock (_gate)
        {
            using var lockRank5 = LockOrder.Enter(LockRank.Scope, this);
            if (_state != EffectScopeState.Active)
            {
                throw new ObjectDisposedException(
                    GetType().FullName,
                    "Cannot add quiescence work to an unloading or disposed scope.");
            }

            _quiescence = _quiescence is null
                ? quiescence
                : Task.WhenAll(_quiescence, quiescence);
        }
    }

    private void RemoveDisposer(EffectRegistration registration)
    {
        lock (_gate)
        {
            using var lockRank6 = LockOrder.Enter(LockRank.Scope, this);
            _disposers.Remove(registration);
        }
    }

    /// <summary>
    /// Disposes the scope: cancels <see cref="Cancellation"/>, disposes child
    /// scopes first, emits <see cref="LifecycleEvents.Dispose"/>, then runs own
    /// disposers — all in reverse registration order. An immediate self- or
    /// ancestor-disposal call from a cleanup callback is treated as a reentrant
    /// request; cleanup code that has yielded must use <see cref="RequestDispose"/>.
    /// 跨 await 的活动 cleanup 请求会发出自等待风险诊断，但仍返回真实终态，
    /// 不把继承 execution context 的 detached 调用方改判为 inline。
    /// </summary>
    public ValueTask DisposeAsync()
    {
        var request = RequestDisposal(EffectScopeDisposalOwner.External, diagnoseJoin: true);
        return request.InlineCleanup
            ? ValueTask.CompletedTask
            : new ValueTask(request.Completion);
    }

    internal EffectScopeDisposalRequest RequestDisposal(EffectScopeDisposalOwner owner, bool diagnoseJoin = false)
    {
        var cleanupJoin = LifecycleFlow.ClassifyScopeCleanup(this);
        var inlineCleanup = cleanupJoin == LifecycleCleanupJoin.InlineSelf;
        if (diagnoseJoin && cleanupJoin == LifecycleCleanupJoin.YieldedSelf)
        {
            LifecycleAlarm.ReportCleanupJoin(Context.Events, DisposalCorrelation());
        }
        List<EffectScope> children;
        List<EffectRegistration> disposers;
        List<Action> invalidations = [];
        Task invalidation;
        TaskCompletionSource? invalidationOwner = null;
        TaskCompletionSource completion;
        var ownsOutcome = true;
        var disposalOwner = owner;
        lock (_gate)
        {
            using var lockRank7 = LockOrder.Enter(LockRank.Scope, this);
            if (_disposal is not null)
            {
                if (inlineCleanup)
                {
                    LifecycleAlarm.Observe(
                        Context.Events,
                        _disposal,
                        AlarmSource,
                        DisposalCorrelation());
                }

                return new EffectScopeDisposalRequest(
                    _disposal,
                    false,
                    inlineCleanup,
                    _disposalOwner);
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = completion.Task;
            // 祖先会先把整棵树标记为 unloading，再逐层遍历子 scope。若 apply
            // continuation 抢先启动子 cleanup，失败归属仍必须留给祖先 disposal，
            // child 关系也要保留到祖先加入同一个 completion。
            ownsOutcome = _state == EffectScopeState.Active;
            disposalOwner = ownsOutcome ? owner : EffectScopeDisposalOwner.External;
            _disposalOwner = disposalOwner;
            if (_state == EffectScopeState.Active)
            {
                invalidationOwner = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                MarkTreeUnloadingLocked(invalidations, invalidationOwner.Task);
            }

            invalidation = _invalidation;
            children = _children.ToList();
            _children.Clear();
            disposers = _disposers.ToList();
            _disposers.Clear();
            foreach (var disposer in disposers)
            {
                disposer.Detach();
            }
        }

        List<Exception>? invalidationFailures = null;
        if (invalidationOwner is not null)
        {
            try
            {
                foreach (var invalidate in invalidations)
                {
                    try
                    {
                        invalidate();
                    }
                    catch (Exception exception)
                    {
                        invalidationFailures ??= [];
                        invalidationFailures.Add(exception);
                    }
                }
            }
            finally
            {
                invalidationOwner.TrySetResult();
            }
        }

        if (inlineCleanup)
        {
            _ = Task.Run(() => DisposeCoreAsync(
                children,
                disposers,
                invalidation,
                invalidationFailures,
                completion,
                detachFromParent: ownsOutcome));
        }
        else
        {
            _ = DisposeCoreAsync(
                children,
                disposers,
                invalidation,
                invalidationFailures,
                completion,
                detachFromParent: ownsOutcome);
        }

        if (inlineCleanup)
        {
            LifecycleAlarm.Observe(
                Context.Events,
                completion.Task,
                AlarmSource,
                DisposalCorrelation());
        }

        return new EffectScopeDisposalRequest(
            completion.Task,
            ownsOutcome,
            inlineCleanup,
            disposalOwner);
    }

    /// <summary>
    /// Starts disposal without waiting for it. Use <see cref="DisposeAsync"/>
    /// from a non-cyclic caller to observe completion and cleanup failures.
    /// </summary>
    public void RequestDispose()
        => LifecycleAlarm.Observe(
            Context.Events,
            RequestDisposal(EffectScopeDisposalOwner.External).WaitAsync().AsTask(),
            AlarmSource,
            DisposalCorrelation());

    /// <summary>
    /// Retries only the exact cleanup contributions that failed during the
    /// completed disposal. Successful contributions are never replayed; failed
    /// retry contributions remain as residue for a later attempt.
    /// </summary>
    public ValueTask RetryCleanupAsync()
    {
        Task retry;
        lock (_gate)
        {
            using var lockRank8 = LockOrder.Enter(LockRank.Scope, this);
            if (_state != EffectScopeState.Disposed)
            {
                throw new InvalidOperationException(
                    "Cleanup residue can be retried only after scope disposal completes.");
            }

            if (_cleanupRetry is null || _cleanupRetry.IsCompleted)
            {
                _cleanupRetry = RetryCleanupCoreAsync();
            }

            retry = _cleanupRetry;
        }

        return new ValueTask(retry);
    }

    private void MarkTreeUnloadingLocked(List<Action> invalidations, Task invalidation)
    {
        if (_state != EffectScopeState.Active)
        {
            return;
        }

        _state = EffectScopeState.Unloading;
        _invalidation = invalidation;
        foreach (var disposer in _disposers)
        {
            invalidations.Add(disposer.Invalidate);
        }

        foreach (var child in _children)
        {
            child.MarkTreeUnloading(invalidations, invalidation);
        }
    }

    private void MarkTreeUnloading(List<Action> invalidations, Task invalidation)
    {
        lock (_gate)
        {
            using var lockRank9 = LockOrder.Enter(LockRank.Scope, this);
            MarkTreeUnloadingLocked(invalidations, invalidation);
        }
    }

    private async Task DisposeCoreAsync(
        List<EffectScope> children,
        List<EffectRegistration> disposers,
        Task invalidation,
        IReadOnlyList<Exception>? invalidationFailures,
        TaskCompletionSource completion,
        bool detachFromParent)
    {
        Exception? terminalFailure = null;
        try
        {
            List<Exception>? failures = invalidationFailures?.ToList();
            void AddFailure(Exception failure)
            {
                failures ??= [];
                if (!failures.Any(existing => ReferenceEquals(existing, failure)))
                {
                    failures.Add(failure);
                }
            }

            try
            {
                await invalidation;
            }
            catch (Exception ex)
            {
                AddFailure(ex);
            }

            try
            {
                await _cts.CancelAsync();
            }
            catch (Exception ex)
            {
                AddFailure(ex);
            }

            Task? quiescence;
            lock (_gate)
            {
                using var lockRank10 = LockOrder.Enter(LockRank.Scope, this);
                quiescence = _quiescence;
            }

            if (quiescence is not null)
            {
                try
                {
                    await quiescence;
                }
                catch (Exception ex)
                {
                    AddFailure(ex);
                }
            }

            List<EffectScope>? childCleanupResidue = null;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                try
                {
                    await children[i].DisposeAsync();
                }
                catch (Exception ex)
                {
                    childCleanupResidue ??= [];
                    childCleanupResidue.Add(children[i]);
                    AddFailure(ex);
                }
            }

            if (childCleanupResidue is not null)
            {
                lock (_gate)
                {
                    using var lockRank11 = LockOrder.Enter(LockRank.Scope, this);
                    _childCleanupResidue.AddRange(childCleanupResidue);
                }
            }

            try
            {
                await Context.Events.EmitWithInvocationScopeAsync(
                    LifecycleEvents.Dispose,
                    callback => InvokeCleanupCallbackAsync(this, callback),
                    Context);
            }
            catch (Exception ex)
            {
                AddFailure(ex);
            }

            List<EffectRegistration>? cleanupResidue = null;
            for (var i = disposers.Count - 1; i >= 0; i--)
            {
                try
                {
                    await InvokeCleanupCallbackAsync(this, disposers[i].Callback);
                }
                catch (Exception ex)
                {
                    cleanupResidue ??= [];
                    cleanupResidue.Add(disposers[i]);
                    AddFailure(ex);
                }
            }

            if (cleanupResidue is not null)
            {
                lock (_gate)
                {
                    using var lockRank12 = LockOrder.Enter(LockRank.Scope, this);
                    _cleanupResidue.AddRange(cleanupResidue);
                }
            }

            if (cleanupResidue is null && childCleanupResidue is null)
            {
                ReleaseOwnedInjections();
            }

            _cts.Dispose();
            lock (_gate)
            {
                using var lockRank13 = LockOrder.Enter(LockRank.Scope, this);
                _state = EffectScopeState.Disposed;
            }

            if (failures is { Count: > 0 })
            {
                terminalFailure = new AggregateException("One or more scope disposers failed.", failures);
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                using var lockRank14 = LockOrder.Enter(LockRank.Scope, this);
                _state = EffectScopeState.Disposed;
            }

            terminalFailure = ex;
        }
        finally
        {
            var parent = _parent;
            _parent = null;
            if (detachFromParent)
            {
                parent?.RemoveChild(this);
            }
        }

        if (terminalFailure is null)
        {
            completion.TrySetResult();
        }
        else
        {
            completion.TrySetException(terminalFailure);
        }
    }

    private async Task RetryCleanupCoreAsync()
    {
        await Task.Yield();

        List<EffectScope> childResidue;
        List<EffectRegistration> residue;
        lock (_gate)
        {
            using var lockRank15 = LockOrder.Enter(LockRank.Scope, this);
            childResidue = [.. _childCleanupResidue];
            _childCleanupResidue.Clear();
            residue = [.. _cleanupResidue];
            _cleanupResidue.Clear();
        }

        List<EffectScope>? failedChildren = null;
        List<EffectRegistration>? failed = null;
        List<Exception>? failures = null;
        foreach (var child in childResidue)
        {
            try
            {
                await child.RetryCleanupAsync();
            }
            catch (Exception ex)
            {
                failedChildren ??= [];
                failures ??= [];
                failedChildren.Add(child);
                failures.Add(ex);
            }
        }

        foreach (var registration in residue)
        {
            try
            {
                await InvokeCleanupCallbackAsync(this, registration.Callback);
            }
            catch (Exception ex)
            {
                failed ??= [];
                failures ??= [];
                failed.Add(registration);
                failures.Add(ex);
            }
        }

        if (failures is not null)
        {
            lock (_gate)
            {
                using var lockRank16 = LockOrder.Enter(LockRank.Scope, this);
                if (failedChildren is not null)
                {
                    _childCleanupResidue.AddRange(failedChildren);
                }

                if (failed is not null)
                {
                    _cleanupResidue.AddRange(failed);
                }
            }

            throw new AggregateException("One or more cleanup residue callbacks failed.", failures);
        }

        ReleaseOwnedInjections();
    }

    // A-33. Child forks share the view. Only the owning activation can release it,
    // after the last failed cleanup (including child cleanup) has been retried.
    private void ReleaseOwnedInjections()
    {
        var owner = Context.Activation;
        if (owner is not null && ReferenceEquals(owner.Scope, this)) owner.Injections?.Release();
    }

    internal static bool IsInlineCleanupWithin(EffectScope owner)
        => LifecycleFlow.IsInlineScopeCleanupWithin(owner);

    internal static Task RunOutsideCleanup(Func<Task> work)
        => LifecycleFlow.RunOutsideCleanup(work);

    private static async ValueTask InvokeCleanupCallbackAsync(
        EffectScope scope,
        Func<ValueTask> callback)
    {
        using var lease = LifecycleFlow.EnterScopeCleanup(scope);
        ValueTask cleanup;
        try
        {
            cleanup = callback();
        }
        finally
        {
            // core 的 inline 判据仍只覆盖同步前缀；detached caller 必须 join 真实终态。
            lease.ExitInline();
        }

        await cleanup.ConfigureAwait(false);
    }

    internal static bool IsWithin(EffectScope scope, EffectScope owner)
    {
        for (var current = scope; current is not null; current = current._parent)
        {
            if (ReferenceEquals(current, owner))
            {
                return true;
            }
        }

        return false;
    }
}
