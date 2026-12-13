namespace Cordis;

internal sealed class ServicePublicationBatch
{
    internal enum BatchState
    {
        Open,
        Ready,
        Committed,
        Aborted,
    }

    public HashSet<ServiceRegistration> Registrations { get; } =
        new(ReferenceEqualityComparer.Instance);

    public EffectScope? Scope { get; set; }

    public BatchState State { get; set; }
}

/// <summary>
/// Owns one service registration. Its initial <see cref="Completion"/> waits
/// for dependency activation, and disposal removes the service only while this
/// registration is still authoritative.
/// </summary>
public sealed class ServiceRegistration : IAsyncDisposable
{
    private const int Reserved = 0;
    private const int Committed = 1;
    private const int Invalidated = 2;

    private readonly object _gate = new();
    private readonly Registry _registry;
    private readonly TaskCompletionSource _initialCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDisposable? _scopeRegistration;
    private bool _cleanupFinished;
    private Task? _disposal;
    private int _publicationState;

    internal ServiceRegistration(Registry registry, Type key, EffectScope owner)
    {
        _registry = registry;
        Key = key;
        Owner = owner;
    }

    /// <summary>
    /// Completes when plugins affected by the initial registration have
    /// reached the desired generation and the service event has completed.
    /// A registration created during plugin apply settles only after that apply
    /// returns successfully; the same apply must not await this task.
    /// </summary>
    public Task Completion => _initialCompletion.Task;

    internal Type Key { get; }

    internal EffectScope Owner { get; }

    private string AlarmSource => $"cordis/service-dispose:{Key.FullName}";

    private LifecycleCorrelation AlarmCorrelation
        => new(
            $"service-dispose:{Owner.ScopeId}:{Key.FullName}:{Guid.NewGuid():N}",
            LifecycleIdentityKind.ServiceRegistration,
            $"{Key.FullName}#scope{Owner.ScopeId}",
            Owner.ScopeId,
            LifecycleOperationKind.Dispose);

    internal bool TryCommitPublication()
        => Interlocked.CompareExchange(ref _publicationState, Committed, Reserved) == Reserved;

    internal bool InvalidateReservation()
        => Interlocked.CompareExchange(ref _publicationState, Invalidated, Reserved) == Reserved;

    internal void CompleteInitialPublication()
        => _initialCompletion.TrySetResult();

    internal void FailInitialPublication(Exception failure)
        => _initialCompletion.TrySetException(failure);

    internal void AttachToScope(IDisposable registration)
    {
        var detach = false;
        lock (_gate)
        {
            if (!_cleanupFinished)
            {
                _scopeRegistration = registration;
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

    /// <summary>
    /// Removes this exact registration and waits for every affected dependent
    /// plugin to finish cleanup. Repeated calls return the same outcome; an
    /// immediate call from cleanup caused by this registration is reentrant.
    /// 跨 await 的活动 cleanup 请求只报告自等待风险，不改变 join 语义；应改用 <see cref="RequestDispose"/>。
    /// </summary>
    public ValueTask DisposeAsync()
        => DisposeAsync(diagnoseJoin: true);

    private ValueTask DisposeAsync(bool diagnoseJoin)
    {
        TaskCompletionSource? completion = null;
        var cleanupJoin = LifecycleFlow.ClassifyServiceCleanup(Owner, this);
        var inlineCleanup = cleanupJoin == LifecycleCleanupJoin.InlineSelf;
        if (diagnoseJoin && cleanupJoin == LifecycleCleanupJoin.YieldedSelf)
        {
            LifecycleAlarm.ReportCleanupJoin(_registry.Root.Events, AlarmCorrelation);
        }
        lock (_gate)
        {
            if (_disposal is not null)
            {
                if (inlineCleanup)
                {
                    LifecycleAlarm.Observe(_registry.Root.Events, _disposal, AlarmSource, AlarmCorrelation);
                }

                return inlineCleanup ? ValueTask.CompletedTask : new ValueTask(_disposal);
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = completion.Task;
        }

        if (inlineCleanup)
        {
            _ = Task.Run(() => DisposeCoreAsync(completion));
            LifecycleAlarm.Observe(_registry.Root.Events, completion.Task, AlarmSource, AlarmCorrelation);
            return ValueTask.CompletedTask;
        }

        _ = DisposeCoreAsync(completion);
        return new ValueTask(completion.Task);
    }

    /// <summary>
    /// Requests removal without waiting for it. Cleanup callbacks use this
    /// method after yielding when awaiting <see cref="DisposeAsync"/> would
    /// create a lifecycle cycle.
    /// </summary>
    public void RequestDispose()
        => LifecycleAlarm.Observe(
            _registry.Root.Events,
            DisposeAsync(diagnoseJoin: false).AsTask(),
            AlarmSource,
            AlarmCorrelation);

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            await _registry.RemoveRegistrationAsync(this);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            IDisposable? scopeRegistration;
            lock (_gate)
            {
                _cleanupFinished = true;
                scopeRegistration = _scopeRegistration;
                _scopeRegistration = null;
            }

            scopeRegistration?.Dispose();
        }

        if (failure is null)
        {
            completion.SetResult();
        }
        else
        {
            completion.SetException(failure);
        }
    }

}

/// <summary>
/// The root-level service store and the plugin activation graph.
/// <para>
/// Services are keyed by <see cref="Type"/> (typically an interface type from a
/// shared service-definition assembly). Plugins declare dependencies through
/// <see cref="IPlugin.Inject"/> and are reconciled whenever an authoritative
/// registration appears, changes, or is removed. Services reserved while a
/// plugin applies become visible together only after the apply succeeds.
/// </para>
/// </summary>
public sealed class Registry
{
    private sealed record ServiceEntry(
        object Value,
        ServiceRegistration Registration,
        ServicePublicationBatch? Batch,
        bool Published,
        long Generation,
        string? OwnerFiberId,
        long? OwnerFiberGeneration);

    private sealed class FiberEntry(
        PluginHandle handle,
        string pluginTypeName,
        IReadOnlyList<Type> inject)
    {
        public PluginHandle Handle { get; } = handle;

        public string PluginTypeName { get; } = pluginTypeName;

        public IReadOnlyList<Type> Inject { get; } = inject;

        public HashSet<Type> Missing { get; } = [];

        public FiberBucket Bucket { get; set; }

        public long DesiredGeneration { get; set; }

        public long CurrentGeneration { get; set; }

        public FiberPhase Phase { get; set; }

        public FiberFailureSnapshot? Failure { get; set; }
    }

    // 全局锁序（#1076）：EffectScope 链锁 → 本 _gate → PluginHandle._stateGate → 叶子锁。
    // 链锁内 publish 进入本锁是唯一允许的跨族方向；本锁内只读 scope 的无锁状态。
    private readonly object _gate = new();
    private readonly Dictionary<Type, ServiceEntry> _services = new();
    private readonly Dictionary<PluginHandle, FiberEntry> _fibers =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, FiberEntry> _fibersById = new(StringComparer.Ordinal);
    private readonly List<PluginHandle> _pending = new();
    private readonly List<PluginHandle> _active = new();
    private readonly List<PluginHandle> _failed = new();
    private readonly Context _root;
    private long _fiberOrdinal;
    private long _generation;
    private long _serviceGeneration;

    internal Registry(Context root) => _root = root;

    /// <summary>本 registry 所属的 root context（监督告警的事件总线）。</summary>
    internal Context Root => _root;

    /// <summary>Allocates a root-unique fiber identity for one plugin mount.</summary>
    internal string AllocateFiberId(IPlugin plugin)
        => $"{plugin.GetType().FullName}#{Interlocked.Increment(ref _fiberOrdinal)}";

    /// <summary>Whether a service is registered under <typeparamref name="T"/>.</summary>
    public bool Has<T>() => Has(typeof(T));

    /// <summary>Whether a service is registered under <paramref name="key"/>.</summary>
    public bool Has(Type key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            using var lockRank0 = LockOrder.Enter(LockRank.Registry, _gate);
            return _services.TryGetValue(key, out var entry) && entry.Published;
        }
    }

    /// <summary>Returns the service registered under <typeparamref name="T"/>, or <c>null</c>.</summary>
    public T? Get<T>() where T : class => (T?)Get(typeof(T));

    /// <summary>Returns the service registered under <paramref name="key"/>, or <c>null</c>.</summary>
    public object? Get(Type key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            using var lockRank1 = LockOrder.Enter(LockRank.Registry, _gate);
            var entry = _services.GetValueOrDefault(key);
            return entry?.Published == true ? entry.Value : null;
        }
    }

    /// <summary>Returns the service registered under <typeparamref name="T"/>, or throws <see cref="ServiceNotFoundException"/>.</summary>
    public T Require<T>() where T : class
        => Get<T>() ?? throw new ServiceNotFoundException(typeof(T));

    /// <summary>Snapshot of the currently registered service keys.</summary>
    public IReadOnlyCollection<Type> Keys
    {
        get
        {
            lock (_gate)
            {
                using var lockRank2 = LockOrder.Enter(LockRank.Registry, _gate);
                return _services
                    .Where(entry => entry.Value.Published)
                    .Select(entry => entry.Key)
                    .ToArray();
            }
        }
    }

    /// <summary>
    /// Captures every visible fiber and service plus the registry mutation
    /// generation atomically under the registry's single authority gate.
    /// </summary>
    public RegistryRuntimeSnapshot SnapshotRuntime()
    {
        lock (_gate)
        {
            using var lockRank3 = LockOrder.Enter(LockRank.Registry, _gate);
            return SnapshotRuntimeLocked();
        }
    }

    /// <summary>
    /// Detached snapshot of every registered service with its exact providing
    /// fiber and service generation. Equivalent to the service projection of
    /// <see cref="SnapshotRuntime"/>.
    /// </summary>
    public IReadOnlyList<ServiceSnapshot> SnapshotServices()
        => SnapshotRuntime().Services;

    /// <summary>
    /// Detached snapshot of every registry-visible plugin fiber. Equivalent to
    /// the fiber projection of <see cref="SnapshotRuntime"/>.
    /// </summary>
    public IReadOnlyList<FiberSnapshot> SnapshotFibers()
        => SnapshotRuntime().Fibers;

    private RegistryRuntimeSnapshot SnapshotRuntimeLocked()
    {
        var fibers = _fibers.Values
            .Select(entry => new FiberSnapshot(
                entry.Handle.FiberId,
                entry.PluginTypeName,
                entry.Inject,
                entry.Bucket == FiberBucket.Pending
                    ? entry.Missing.ToArray()
                    : entry.Bucket == FiberBucket.Failed
                        ? MissingDependencies(entry.Handle).ToArray()
                        : [],
                entry.Bucket,
                entry.DesiredGeneration,
                entry.CurrentGeneration,
                entry.Phase,
                entry.Failure,
                OwnerOfLocked(entry.Handle.ParentScope).FiberId))
            .ToArray();
        var services = _services.Values
            .Select(entry => new ServiceSnapshot(
                entry.Registration.Key,
                entry.OwnerFiberId,
                entry.OwnerFiberGeneration,
                entry.Generation,
                entry.Published))
            .ToArray();
        return new RegistryRuntimeSnapshot(_generation, fibers, services);
    }

    private (string? FiberId, long? Generation) OwnerOfLocked(EffectScope owner)
    {
        for (var scope = owner; scope is not null; scope = scope.RuntimeParent)
        {
            if (scope.FiberId is not { } fiberId)
            {
                continue;
            }

            long? generation = _fibersById.TryGetValue(fiberId, out var entry)
                ? entry.DesiredGeneration : null;
            return (fiberId, generation);
        }

        return (null, null);
    }

    private void PrepareFiberLocked(
        FiberEntry entry,
        PluginHandle.ReconcileRequest request,
        FiberBucket bucket,
        IReadOnlySet<Type>? missing = null)
    {
        entry.Bucket = bucket;
        entry.DesiredGeneration = request.DesiredState >> 1;
        entry.Failure = null;
        entry.Missing.Clear();
        if (missing is not null)
        {
            entry.Missing.UnionWith(missing);
        }

        if (request.Active)
        {
            // A-33. Bind the service identities under the same registry lock as eligibility.
            // No plugin code or scope locks here. A later mutation creates a different request.
            if (entry.Inject.Count != 0)
            {
                var values = new Dictionary<Type, object>(entry.Inject.Count);
                foreach (var key in entry.Inject)
                {
                    if (_services.TryGetValue(key, out var service) && service.Published)
                    {
                        values.Add(key, service.Value);
                    }
                }

                request.Injections = new PluginHandle.InjectionView(entry.Handle.Inject, values);
            }

            entry.Phase = FiberPhase.Loading;
        }
        else if (bucket == FiberBucket.Pending)
        {
            entry.CurrentGeneration = entry.DesiredGeneration;
            entry.Phase = FiberPhase.Pending;
        }
        else
        {
            entry.Phase = FiberPhase.Unloading;
        }
    }

    private void MarkOwnerPublishedLocked(string? fiberId, long? generation)
    {
        if (fiberId is null || generation is null)
        {
            return;
        }

        if (!_fibersById.TryGetValue(fiberId, out var entry)
            || entry.DesiredGeneration != generation.Value)
        {
            return;
        }

        entry.CurrentGeneration = generation.Value;
        entry.Bucket = FiberBucket.Active;
        entry.Phase = FiberPhase.Active;
        entry.Failure = null;
    }

    private static FiberFailureSnapshot FailureSnapshot(Exception failure)
        => new(failure.GetType().FullName ?? failure.GetType().Name, failure.Message);

    private void MutatedLocked() => _generation++;


    internal static ServicePublicationBatch CreatePublicationBatch() => new();

    internal ServiceRegistration Provide(
        Type key,
        object instance,
        EffectScope owner,
        ServicePublicationBatch? batch,
        out Action startConvergence)
    {
        ValidateService(key, instance);
        ArgumentNullException.ThrowIfNull(owner);
        startConvergence = static () => { };

        ServiceRegistration registration;
        List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> toActivate = [];
        var published = false;
        lock (_gate)
        {
            using var lockRank4 = LockOrder.Enter(LockRank.Registry, _gate);
            if (_services.ContainsKey(key))
            {
                throw new InvalidOperationException(
                    $"Service '{key.FullName}' is already registered by another provider.");
            }

            if (batch?.State == ServicePublicationBatch.BatchState.Aborted)
            {
                throw new ObjectDisposedException(
                    nameof(ServicePublicationBatch),
                    "The providing plugin activation can no longer publish services.");
            }

            registration = new ServiceRegistration(this, key, owner);
            published = batch is null
                || batch.State == ServicePublicationBatch.BatchState.Committed;
            if (published && !registration.TryCommitPublication())
            {
                throw new InvalidOperationException(
                    $"Service '{key.FullName}' could not be committed by its active provider.");
            }

            var (ownerFiberId, ownerFiberGeneration) = OwnerOfLocked(owner);
            _services.Add(key, new ServiceEntry(
                instance,
                registration,
                batch,
                published,
                ++_serviceGeneration,
                ownerFiberId,
                ownerFiberGeneration));
            MutatedLocked();
            if (published)
            {
                MarkOwnerPublishedLocked(ownerFiberId, ownerFiberGeneration);
                toActivate = PrepareSatisfiedPluginsLocked();
            }
            else
            {
                batch!.Registrations.Add(registration);
            }
        }

        if (published)
        {
            startConvergence = () => StartPublicationConvergence([registration], toActivate);
        }

        return registration;
    }

    internal Action? PreparePublicationBatchCommit(
        ServicePublicationBatch batch,
        Func<bool> tryActivate)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(tryActivate);
        var scope = batch.Scope
            ?? throw new InvalidOperationException("A publication batch must be attached to its activation scope.");
        Action? startConvergence = null;
        var hierarchyActive = scope.TryRunWhileHierarchyActive(() =>
        {
            List<ServiceRegistration> published;
            List<ServiceRegistration> invalidated;
            List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> toActivate;
            lock (_gate)
            {
                using var lockRank5 = LockOrder.Enter(LockRank.Registry, _gate);
                if (batch.State is ServicePublicationBatch.BatchState.Aborted
                    or ServicePublicationBatch.BatchState.Committed)
                {
                    if (batch.State == ServicePublicationBatch.BatchState.Committed)
                    {
                        startConvergence = static () => { };
                    }

                    return;
                }

                if (!tryActivate())
                {
                    return;
                }

                batch.State = ServicePublicationBatch.BatchState.Ready;
                published = [];
                invalidated = [];
                CommitPublicationBatchLocked(batch, published, invalidated);
                toActivate = PrepareSatisfiedPluginsLocked();
            }

            startConvergence = () =>
            {
                foreach (var registration in invalidated)
                {
                    registration.CompleteInitialPublication();
                }

                StartPublicationConvergence(published, toActivate);
            };
        });

        if (!hierarchyActive)
        {
            AbortPublicationBatch(
                batch,
                new ObjectDisposedException(
                    typeof(EffectScope).FullName,
                    "The plugin activation began unloading before its services could be published."));
        }

        return hierarchyActive ? startConvergence : null;
    }

    internal void AbortPublicationBatch(ServicePublicationBatch batch, Exception failure)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(failure);
        List<ServiceRegistration> aborted;
        lock (_gate)
        {
            using var lockRank6 = LockOrder.Enter(LockRank.Registry, _gate);
            aborted = [];
            AbortPublicationBatchLocked(batch, aborted);
        }

        foreach (var registration in aborted)
        {
            registration.FailInitialPublication(new InvalidOperationException(
                $"Service '{registration.Key.FullName}' was not published because its plugin activation failed.",
                failure));
        }
    }

    private void CommitPublicationBatchLocked(
        ServicePublicationBatch batch,
        List<ServiceRegistration> published,
        List<ServiceRegistration> invalidated)
    {
        if (batch.State != ServicePublicationBatch.BatchState.Ready)
        {
            return;
        }

        batch.State = ServicePublicationBatch.BatchState.Committed;
        var changed = false;
        foreach (var registration in batch.Registrations.ToList())
        {
            if (!_services.TryGetValue(registration.Key, out var entry)
                || !ReferenceEquals(entry.Registration, registration)
                || entry.Published)
            {
                batch.Registrations.Remove(registration);
                continue;
            }

            batch.Registrations.Remove(registration);
            if (registration.TryCommitPublication())
            {
                _services[registration.Key] = entry with { Published = true };
                MarkOwnerPublishedLocked(entry.OwnerFiberId, entry.OwnerFiberGeneration);
                published.Add(registration);
            }
            else
            {
                _services.Remove(registration.Key);
                invalidated.Add(registration);
            }

            changed = true;
        }

        if (changed)
        {
            MutatedLocked();
        }
    }

    private void AbortPublicationBatchLocked(
        ServicePublicationBatch batch,
        List<ServiceRegistration> aborted)
    {
        if (batch.State is ServicePublicationBatch.BatchState.Aborted
            or ServicePublicationBatch.BatchState.Committed)
        {
            return;
        }

        batch.State = ServicePublicationBatch.BatchState.Aborted;
        var changed = false;
        foreach (var registration in batch.Registrations.ToList())
        {
            if (_services.TryGetValue(registration.Key, out var entry)
                && ReferenceEquals(entry.Registration, registration)
                && !entry.Published)
            {
                registration.InvalidateReservation();
                _services.Remove(registration.Key);
                aborted.Add(registration);
                changed = true;
            }

            batch.Registrations.Remove(registration);
        }

        if (changed)
        {
            MutatedLocked();
        }
    }

    private void StartPublicationConvergence(
        List<ServiceRegistration> published,
        List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> requests)
    {
        if (published.Count == 0)
        {
            return;
        }

        _ = CompletePublicationConvergenceAsync(published, requests);
    }

    internal Func<ValueTask> SetOwnedAsync(Type key, object instance, EffectScope owner)
    {
        ValidateService(key, instance);
        ArgumentNullException.ThrowIfNull(owner);

        List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> toRestart;
        lock (_gate)
        {
            using var lockRank7 = LockOrder.Enter(LockRank.Registry, _gate);
            if (!_services.TryGetValue(key, out var existing))
            {
                throw new InvalidOperationException(
                    $"Service '{key.FullName}' must be provided before it can be updated.");
            }

            AssertOwner(key, existing.Registration, owner, "updated");
            var replaced = !ReferenceEquals(existing.Value, instance);
            if (!replaced)
            {
                return static () => ValueTask.CompletedTask;
            }

            _services[key] = existing with
            {
                Value = instance,
                Generation = ++_serviceGeneration,
            };
            MutatedLocked();

            if (!existing.Published)
            {
                return static () => ValueTask.CompletedTask;
            }

            toRestart = [];
            // 锁序（#1076，见 LockOrder）：ParentScope.IsDisposed 是无锁 volatile 快照，
            // 本 _gate 内不得取 scope 锁；已卸载的父 scope 由后续 reconcile 复核。
            var candidates = _active.Concat(_failed)
                .Where(handle => !handle.IsDisposed && !handle.ParentScope.IsDisposed && handle.Inject.Contains(key))
                .ToList();
            var restartingScopes = candidates
                .Select(static handle => handle.ActivationScope)
                .OfType<EffectScope>()
                .ToHashSet<EffectScope>(ReferenceEqualityComparer.Instance);
            foreach (var handle in candidates)
            {
                if (HasAncestorScope(handle.ParentScope, restartingScopes))
                {
                    continue;
                }

                var request = handle.PrepareReconcile(
                    active: true,
                    restart: true,
                    existing.Registration);
                PrepareFiberLocked(_fibers[handle], request, FiberBucket.Active);
                toRestart.Add((handle, request));
                MutatedLocked();
            }
        }

        return () => new ValueTask(ConvergeAsync(key, "update", toRestart));
    }

    internal ValueTask<bool> RemoveOwnedAsync(Type key, EffectScope owner)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(owner);

        ServiceRegistration registration;
        lock (_gate)
        {
            using var lockRank8 = LockOrder.Enter(LockRank.Registry, _gate);
            if (!_services.TryGetValue(key, out var existing))
            {
                return ValueTask.FromResult(false);
            }

            AssertOwner(key, existing.Registration, owner, "removed");
            registration = existing.Registration;
        }

        return AwaitRemovalAsync(registration);
    }

    internal async ValueTask RemoveRegistrationAsync(ServiceRegistration registration)
    {
        List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> toDeactivate;
        var unpublished = false;
        lock (_gate)
        {
            using var lockRank9 = LockOrder.Enter(LockRank.Registry, _gate);
            if (!_services.TryGetValue(registration.Key, out var existing)
                || !ReferenceEquals(existing.Registration, registration))
            {
                return;
            }

            _services.Remove(registration.Key);
            MutatedLocked();
            if (!existing.Published)
            {
                existing.Batch?.Registrations.Remove(registration);
                registration.InvalidateReservation();
                unpublished = true;
                toDeactivate = [];
            }
            else
            {
                foreach (var handle in _pending)
                {
                    if (!handle.Inject.Contains(registration.Key))
                    {
                        continue;
                    }

                    handle.Pending!.Add(registration.Key);
                    _fibers[handle].Missing.Add(registration.Key);
                    MutatedLocked();
                }

                toDeactivate = [];
                foreach (var handle in _active.Concat(_failed).ToList())
                {
                    if (!handle.Inject.Contains(registration.Key))
                    {
                        continue;
                    }

                    _active.Remove(handle);
                    _failed.Remove(handle);
                    handle.Pending = MissingDependencies(handle);
                    _pending.Add(handle);
                    var request = handle.PrepareReconcile(
                        active: false,
                        restart: false,
                        registration);
                    PrepareFiberLocked(
                        _fibers[handle],
                        request,
                        FiberBucket.Pending,
                        handle.Pending);
                    toDeactivate.Add((handle, request));
                    MutatedLocked();
                }
            }
        }

        if (unpublished)
        {
            registration.CompleteInitialPublication();
            return;
        }

        await ConvergeAsync(registration.Key, "remove", toDeactivate);
    }

    /// <summary>登记插件并返回在 scope 锁外启动 reconcile 的委托。</summary>
    internal Func<Task<Exception?>> Track(PluginHandle handle, bool required = false)
    {
        PluginHandle.ReconcileRequest request;
        lock (_gate)
        {
            using var lockRank10 = LockOrder.Enter(LockRank.Registry, _gate);
            if (handle.IsDisposed)
            {
                return static () => Task.FromResult<Exception?>(null);
            }

            var missing = MissingDependencies(handle);
            if (required && missing.Count != 0)
            {
                throw new InvalidOperationException(
                    $"Required child '{handle.FiberId}' has unsatisfied dependencies: {string.Join(", ", missing.Select(type => type.FullName))}. "
                    + "Parent activation services are not published yet; use PluginMountPolicy.Optional for reactive mounts.");
            }

            var pluginType = handle.Plugin.GetType();
            var entry = new FiberEntry(
                handle,
                pluginType.FullName ?? pluginType.Name,
                handle.Inject.ToArray());
            _fibers.Add(handle, entry);
            _fibersById.Add(handle.FiberId, entry);
            if (missing.Count == 0)
            {
                _active.Add(handle);
                request = handle.PrepareReconcile(active: true, restart: false);
                PrepareFiberLocked(entry, request, FiberBucket.Active);
            }
            else
            {
                handle.Pending = missing;
                _pending.Add(handle);
                request = handle.PrepareReconcile(active: false, restart: false);
                PrepareFiberLocked(entry, request, FiberBucket.Pending, missing);
            }

            MutatedLocked();
        }

        return () =>
        {
            // 启动委托可能被 unmount 抛在后面（RegisterEffect 返回后才调用）：已开始卸载的
            // mount 不得再投递 Pending，否则会回退可观察 phase（#1223 复审 #35）。
            if (request is { Active: false, Restart: false } && handle.Pending is not null && !handle.IsDisposed)
            {
                handle.EmitStatus(FiberPhase.Pending);
            }

            _ = CaptureAndAlarmReconcileAsync(handle, request);
            return request.Settlement.Task;
        };
    }

    /// <summary>
    /// Track 发起的激活无人 await（嵌套 mount、注入图自发激活都是这条路径）：
    /// 失败除了 fiber-status 事实外，还必须以稳定 source label 与 fiber
    /// identity 进入 contained internal/error，不能只沉在被丢弃的 task 里。
    /// </summary>
    private async Task CaptureAndAlarmReconcileAsync(
        PluginHandle handle,
        PluginHandle.ReconcileRequest request)
    {
        var failure = await CaptureReconcileFailureAsync(handle, request).ConfigureAwait(false);
        if (failure is not null && failure is not OperationCanceledException)
        {
            var generation = request.DesiredState >> 1;
            _root.Events.EmitContained(
                LifecycleEvents.Error,
                failure,
                $"cordis/plugin-activation:{handle.FiberId}@{generation}",
                new LifecycleCorrelation(
                    $"fiber:{handle.FiberId}@{generation}",
                    LifecycleIdentityKind.Fiber,
                    handle.FiberId,
                    generation,
                    LifecycleOperationKind.Activation));
        }
    }

    /// <summary>Re-evaluates a plugin and returns the desired state generation for a manual restart.</summary>
    internal PluginHandle.ReconcileRequest PrepareRestart(PluginHandle handle)
    {
        lock (_gate)
        {
            using var lockRank11 = LockOrder.Enter(LockRank.Registry, _gate);
            if (handle.IsDisposed)
            {
                return handle.PrepareReconcile(active: false, restart: false);
            }

            _active.Remove(handle);
            _pending.Remove(handle);
            _failed.Remove(handle);
            var entry = _fibers[handle];
            var missing = MissingDependencies(handle);
            PluginHandle.ReconcileRequest request;
            if (missing.Count == 0)
            {
                _active.Add(handle);
                handle.Pending = null;
                request = handle.PrepareReconcile(active: true, restart: true);
                PrepareFiberLocked(entry, request, FiberBucket.Active);
            }
            else
            {
                handle.Pending = missing;
                _pending.Add(handle);
                request = handle.PrepareReconcile(active: false, restart: false);
                PrepareFiberLocked(entry, request, FiberBucket.Pending, missing);
            }

            MutatedLocked();
            return request;
        }
    }

    /// <summary>Runs and classifies one requested plugin generation.</summary>
    internal async ValueTask ReconcileAsync(
        PluginHandle handle,
        PluginHandle.ReconcileRequest request)
    {
        var failure = await CaptureReconcileFailureAsync(handle, request);
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <summary>Detaches a plugin from the activation graph entirely.</summary>
    internal void Untrack(PluginHandle handle)
    {
        lock (_gate)
        {
            using var lockRank12 = LockOrder.Enter(LockRank.Registry, _gate);
            _pending.Remove(handle);
            _active.Remove(handle);
            _failed.Remove(handle);
            handle.Pending = null;
            if (_fibers.TryGetValue(handle, out var entry))
            {
                entry.Bucket = FiberBucket.Retiring;
                entry.Phase = FiberPhase.Unloading;
                entry.Failure = null;
            }

            var request = handle.PrepareReconcile(active: false, restart: false);
            if (entry is not null)
            {
                entry.DesiredGeneration = request.DesiredState >> 1;
            }

            MutatedLocked();
            _ = SettleWithoutReconcileAsync(request);
        }
    }

    internal void CompleteUntrack(PluginHandle handle, Exception? failure)
    {
        lock (_gate)
        {
            using var lockRank13 = LockOrder.Enter(LockRank.Registry, _gate);
            if (!_fibers.TryGetValue(handle, out var entry))
            {
                return;
            }

            if (failure is null)
            {
                _fibers.Remove(handle);
                _fibersById.Remove(handle.FiberId);
            }
            else
            {
                entry.Bucket = FiberBucket.Retiring;
                entry.CurrentGeneration = entry.DesiredGeneration;
                entry.Phase = FiberPhase.Disposed;
                entry.Failure = FailureSnapshot(failure);
            }

            MutatedLocked();
        }
    }

    internal void CompleteRetainedCleanup(PluginHandle handle)
    {
        lock (_gate)
        {
            using var lockRank14 = LockOrder.Enter(LockRank.Registry, _gate);
            if (!_fibers.TryGetValue(handle, out var entry)
                || entry.Bucket != FiberBucket.Retiring
                || entry.Phase != FiberPhase.Disposed
                || !handle.IsDisposed)
            {
                return;
            }

            _fibers.Remove(handle);
            _fibersById.Remove(handle.FiberId);
            MutatedLocked();
        }
    }

    private static async ValueTask<bool> AwaitRemovalAsync(ServiceRegistration registration)
    {
        await registration.DisposeAsync();
        return true;
    }

    private static async Task SettleWithoutReconcileAsync(PluginHandle.ReconcileRequest request)
    {
        _ = await request.Predecessor;
        request.Settlement.TrySetResult(null);
    }

    private static void ValidateService(Type key, object instance)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(instance);
        if (!key.IsInstanceOfType(instance))
        {
            throw new ArgumentException(
                $"Service instance of type '{instance.GetType().FullName}' is not assignable to '{key.FullName}'.",
                nameof(instance));
        }
    }

    private static void AssertOwner(Type key, ServiceRegistration registration, EffectScope owner, string operation)
    {
        if (!ReferenceEquals(registration.Owner, owner))
        {
            throw new InvalidOperationException(
                $"Service '{key.FullName}' can only be {operation} by its providing effect scope.");
        }
    }

    private HashSet<Type> MissingDependencies(PluginHandle handle)
        => handle.Inject.Where(type => !IsPublishedLocked(type)).ToHashSet();

    private bool IsPublishedLocked(Type key)
        => _services.TryGetValue(key, out var entry) && entry.Published;

    private static bool HasAncestorScope(EffectScope? scope, HashSet<EffectScope> scopes)
    {
        for (var current = scope; current is not null; current = current.RuntimeParent)
        {
            if (scopes.Contains(current))
            {
                return true;
            }
        }

        return false;
    }

    private List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)>
        PrepareSatisfiedPluginsLocked()
    {
        List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> requests = [];
        foreach (var handle in _pending.ToList())
        {
            // 无锁 scope 状态快照（#1076）：调用方持有 _gate，不能取 scope 锁。
            if (handle.IsDisposed || handle.ParentScope.IsDisposed)
            {
                continue;
            }
            var missing = MissingDependencies(handle);
            if (missing.Count > 0)
            {
                handle.Pending = missing;
                // 快照的 Missing 契约是「当前未发布」：部分依赖已发布时同步收窄。
                var entry = _fibers[handle];
                if (!entry.Missing.SetEquals(missing))
                {
                    entry.Missing.Clear();
                    entry.Missing.UnionWith(missing);
                    MutatedLocked();
                }

                continue;
            }

            handle.Pending = null;
            _pending.Remove(handle);
            _active.Add(handle);
            var request = handle.PrepareReconcile(active: true, restart: true);
            PrepareFiberLocked(_fibers[handle], request, FiberBucket.Active);
            requests.Add((handle, request));
            MutatedLocked();
        }

        return requests;
    }

    private Task ConvergeAsync(
        Type key,
        string operation,
        List<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> requests)
    {
        var operations = new Task<Exception?>[requests.Count + 1];
        for (var index = 0; index < requests.Count; index++)
        {
            var (handle, request) = requests[index];
            operations[index] = CaptureReconcileFailureAsync(handle, request);
        }

        operations[^1] = CaptureFailureAsync(_root.Events.EmitAsync(LifecycleEvents.Service, key));
        return CompleteConvergenceAsync(key, operation, operations);
    }

    private static async Task<Exception?> CaptureFailureAsync(ValueTask operation)
    {
        try
        {
            await operation;
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private async Task<Exception?> CaptureReconcileFailureAsync(
        PluginHandle handle,
        PluginHandle.ReconcileRequest request,
        bool settle = true)
    {
        Exception? failure = null;
        try
        {
            await handle.ReconcileAsync(request);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        _ = await request.Predecessor;

        if (request.Active)
        {
            lock (_gate)
            {
                using var lockRank15 = LockOrder.Enter(LockRank.Registry, _gate);
                if (handle.IsCurrent(request) && _fibers.TryGetValue(handle, out var entry))
                {
                    entry.CurrentGeneration = request.DesiredState >> 1;
                    if (failure is null && handle.IsActive)
                    {
                        _failed.Remove(handle);
                        if (!_active.Contains(handle))
                        {
                            _active.Add(handle);
                        }

                        entry.Bucket = FiberBucket.Active;
                        entry.Phase = FiberPhase.Active;
                        entry.Failure = null;
                    }
                    else if (failure is not null && !handle.IsActive)
                    {
                        _active.Remove(handle);
                        if (!_failed.Contains(handle))
                        {
                            _failed.Add(handle);
                        }

                        entry.Bucket = FiberBucket.Failed;
                        entry.Phase = FiberPhase.Failed;
                        entry.Failure = FailureSnapshot(failure);
                    }

                    MutatedLocked();
                }
            }
        }

        if (settle)
        {
            CompleteRequestSettlement(request, failure);
        }

        return failure;
    }

    private static void CompleteRequestSettlement(
        PluginHandle.ReconcileRequest request,
        Exception? failure)
    {
        try
        {
            request.Settlement.TrySetResult(failure);
        }
        finally
        {
            request.CleanupCauseLease?.Dispose();
        }
    }

    private static async Task CompleteConvergenceAsync(
        Type key,
        string operation,
        Task<Exception?>[] operations)
    {
        var results = await Task.WhenAll(operations);
        var failures = results.OfType<Exception>().ToList();
        if (failures.Count > 0)
        {
            throw new AggregateException(
                $"Service '{key.FullName}' failed to converge after {operation}.",
                failures);
        }
    }

    private async Task CompletePublicationConvergenceAsync(
        IReadOnlyList<ServiceRegistration> registrations,
        IReadOnlyList<(PluginHandle Handle, PluginHandle.ReconcileRequest Request)> requests)
    {
        var requestFailures = new Exception?[requests.Count];
        Exception? publicationFailure = null;
        try
        {
            var operations = new Task<Exception?>[requests.Count + registrations.Count];
            for (var index = 0; index < requests.Count; index++)
            {
                var (handle, request) = requests[index];
                operations[index] = CaptureReconcileFailureAsync(handle, request, settle: false);
            }

            for (var index = 0; index < registrations.Count; index++)
            {
                operations[requests.Count + index] = CaptureFailureAsync(
                    _root.Events.EmitAsync(LifecycleEvents.Service, registrations[index].Key));
            }

            var results = await Task.WhenAll(operations);
            Array.Copy(results, requestFailures, requests.Count);
            var failures = results.OfType<Exception>().ToList();
            if (failures.Count > 0)
            {
                var keys = string.Join(", ", registrations.Select(
                    registration => $"'{registration.Key.FullName}'"));
                publicationFailure = new AggregateException(
                    $"Services {keys} failed to converge after publication.",
                    failures);
            }
        }
        catch (Exception ex)
        {
            publicationFailure = ex;
        }
        finally
        {
            foreach (var registration in registrations)
            {
                if (publicationFailure is null)
                {
                    registration.CompleteInitialPublication();
                }
                else
                {
                    registration.FailInitialPublication(publicationFailure);
                }
            }

            for (var index = 0; index < requests.Count; index++)
            {
                CompleteRequestSettlement(requests[index].Request, requestFailures[index]);
            }
        }
    }
}
