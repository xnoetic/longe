using Cordis.Loader;
using System.Runtime.CompilerServices;

namespace Cordis.Supervision;

/// <summary>
/// Scope-bound lifecycle supervisor. It projects contained lifecycle failures,
/// fiber facts, and composition facts into a bounded ordered incident history
/// plus current health. Faulted integrity conditions are sticky.
/// </summary>
public sealed class LifecycleSupervisorPlugin(ILifecycleLogSink? sink = null) : IPlugin
{
    private sealed class LegacyFailureIdentity
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
    }

    private static readonly ConditionalWeakTable<Exception, LegacyFailureIdentity> s_legacyFailures = new();

    private sealed class DeliveryTarget : IDisposable
    {
        private const int Capacity = 64;
        private static readonly TimeSpan s_callbackTimeout = TimeSpan.FromSeconds(1);

        // 全进程限制仍在同步调用栈中的 host callbacks；超时不能释放名额，否则反复挂载会堆积 blocked workers。
        private static readonly SemaphoreSlim s_invocationSlots = new(16, 16);

        private sealed class Invocation
        {
            private Func<LifecycleIncident, ValueTask>? _handler;
            private LifecycleIncident? _incident;
            private readonly TaskCompletionSource<Task> _result =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Invocation(Func<LifecycleIncident, ValueTask> handler, LifecycleIncident incident)
            {
                _handler = handler;
                _incident = incident;
            }

            public Task Completion => _result.Task.Unwrap();

            public void Run()
            {
                Task task;
                try
                {
                    // 排队载体先清空 live delegate；返回外部未完成 Task 后，不保留 callback owner。
                    task = Invoke(
                        Interlocked.Exchange(ref _handler, null)!,
                        Interlocked.Exchange(ref _incident, null)!);
                }
                finally { s_invocationSlots.Release(); }
                _result.TrySetResult(task);
            }
        }

        private readonly object _gate = new();
        private readonly Queue<LifecycleIncident> _pending = new(Capacity);
        private readonly CancellationTokenSource _stop = new();
        private Func<LifecycleIncident, ValueTask>? _callback;
        private bool _accepting = true;
        private bool _workerActive;
        private bool _overflowReported;

        public DeliveryTarget(
            string component,
            Func<LifecycleIncident, ValueTask> callback)
        {
            Component = component;
            _callback = callback;
        }

        public string Component { get; }

        public bool Offer(LifecycleIncident incident, out bool reportOverflow)
        {
            lock (_gate)
            {
                reportOverflow = false;
                if (!_accepting)
                {
                    return false;
                }

                if (_pending.Count == Capacity)
                {
                    _pending.Dequeue();
                    reportOverflow = !_overflowReported;
                    _overflowReported = true;
                }

                _pending.Enqueue(incident);
                if (_workerActive)
                {
                    return false;
                }

                _workerActive = true;
                return true;
            }
        }

        public void Start()
        {
            ThreadPool.UnsafeQueueUserWorkItem(static target => { _ = target.RunAsync(); }, this, preferLocal: false);
        }

        public void Dispose()
        {
            CancellationTokenSource? stop = null;
            lock (_gate)
            {
                if (_callback is null)
                {
                    return;
                }

                _accepting = false;
                _callback = null;
                _pending.Clear();
                _overflowReported = false;
                stop = _stop;
            }

            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Another teardown path already completed cancellation.
            }
        }

        private async Task RunAsync()
        {
            while (true)
            {
                var invocation = BeginNext(out var stopped, out var deliveryLabel);
                if (stopped)
                {
                    return;
                }

                try
                {
                    await invocation!.WaitAsync(s_callbackTimeout, _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    ObserveLateFault(invocation!, deliveryLabel);
                    return;
                }
                catch (TimeoutException)
                {
                    StopAfterTimeout();
                    ObserveLateFault(invocation!, deliveryLabel);
                    Supervisor.Fallback(
                        deliveryLabel,
                        $"callback exceeded {s_callbackTimeout.TotalSeconds:0.###} seconds; " +
                        "the bounded delivery target was detached");
                    return;
                }
                catch (Exception failure)
                {
                    Supervisor.Fallback(deliveryLabel, failure);
                }
            }
        }

        private Task? BeginNext(out bool stopped, out string deliveryLabel)
        {
            deliveryLabel = Component;
            LifecycleIncident incident;
            Func<LifecycleIncident, ValueTask> handler;
            lock (_gate)
            {
                if (!_accepting || _callback is null || _pending.Count == 0)
                {
                    _workerActive = false;
                    stopped = true;
                    return null;
                }

                incident = _pending.Dequeue();
                if (_pending.Count < Capacity)
                {
                    _overflowReported = false;
                }

                handler = _callback;
            }

            stopped = false;
            var summary = incident.Summary.Length <= 2048 ? incident.Summary : incident.Summary[..2048];
            deliveryLabel = $"{Component} [{incident.Severity}] #{incident.Seq} {incident.Source}: {summary}";
            if (!s_invocationSlots.Wait(0))
            {
                StopAfterTimeout();
                Supervisor.Fallback(deliveryLabel, "synchronous callback capacity exhausted; delivery target detached");
                stopped = true;
                return null;
            }

            var invocation = new Invocation(handler, incident);
            ThreadPool.UnsafeQueueUserWorkItem(static work => work.Run(), invocation, preferLocal: false);
            return invocation.Completion;
        }

        private static Task Invoke(
            Func<LifecycleIncident, ValueTask> handler,
            LifecycleIncident incident)
        {
            try
            {
                return handler(incident).AsTask();
            }
            catch (Exception failure)
            {
                return Task.FromException(failure);
            }
        }

        private void StopAfterTimeout()
        {
            lock (_gate)
            {
                _accepting = false;
                _callback = null;
                _pending.Clear();
                _overflowReported = false;
                _workerActive = false;
            }
        }

        private static void ObserveLateFault(Task invocation, string component)
        {
            _ = invocation.ContinueWith(
                static (faulted, state) =>
                    Supervisor.Fallback((string)state!, faulted.Exception!),
                component,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private sealed class Subscription : IDisposable
    {
        private Supervisor? _owner;
        private IDisposable? _scopeRegistration;

        public Subscription(
            Supervisor owner,
            Func<LifecycleIncident, ValueTask> handler)
        {
            _owner = owner;
            Target = new DeliveryTarget("lifecycle incident listener", handler);
        }

        public DeliveryTarget Target { get; }

        public void Attach(IDisposable registration)
        {
            _scopeRegistration = registration;
            if (Volatile.Read(ref _owner) is null)
            {
                Interlocked.Exchange(ref _scopeRegistration, null)?.Dispose();
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _scopeRegistration, null)?.Dispose();
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.RemoveSubscription(this);
            Target.Dispose();
        }

        public void DetachFromScope()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.RemoveSubscription(this);
            Interlocked.Exchange(ref _scopeRegistration, null)?.Dispose();
            Target.Dispose();
        }

        public void DetachFromSupervisor()
        {
            Interlocked.Exchange(ref _owner, null);
            Interlocked.Exchange(ref _scopeRegistration, null)?.Dispose();
            Target.Dispose();
        }
    }

    private readonly record struct IncidentIdentity(
        string? FiberId = null,
        long? FiberGeneration = null,
        string? ServiceId = null,
        long? ServiceGeneration = null,
        Guid? UpdateId = null,
        string? PackageId = null,
        long? PackageGeneration = null,
        string? ArtifactId = null,
        long? ArtifactGeneration = null);

    private sealed class Supervisor : ILifecycleSupervisor, IDisposable
    {
        private const int HistoryCapacity = 100;
        private const int CorrelationCapacity = 256;
        private const int ConditionCapacity = 256;

        private sealed record CorrelatedIncident(LifecycleIncident Incident);

        private readonly object _gate = new();
        private readonly List<LifecycleIncident> _history = [];
        private readonly Dictionary<string, CorrelatedIncident> _correlations =
            new(StringComparer.Ordinal);
        private readonly Queue<string> _correlationOrder = new();
        private readonly HashSet<string> _degradedFibers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _degradedConditions = new(StringComparer.Ordinal);
        private Queue<(string ConditionId, long? ScopeId)> _conditionOrder = new();
        private readonly Dictionary<long, HashSet<string>> _serviceConditionsByScope = [];
        private readonly List<Subscription> _subscriptions = [];
        private readonly DeliveryTarget _logTarget;
        private long _seq;
        private bool _faulted;
        private bool _disposed;

        public Supervisor(ILifecycleLogSink log)
            => _logTarget = new DeliveryTarget("lifecycle log sink", log.LogAsync);

        public LifecycleHealthSnapshot Snapshot()
        {
            lock (_gate)
            {
                var health = _faulted
                    ? LifecycleHealthState.Faulted
                    : _degradedFibers.Count > 0 || _degradedConditions.Count > 0
                        ? LifecycleHealthState.Degraded
                        : LifecycleHealthState.Healthy;
                return new LifecycleHealthSnapshot
                {
                    Health = health,
                    Incidents = [.. _history],
                };
            }
        }

        public IDisposable Subscribe(
            Context owner,
            Func<LifecycleIncident, ValueTask> handler)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(handler);
            var subscription = new Subscription(this, handler);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _subscriptions.Add(subscription);
            }

            try
            {
                var scopeRegistration = owner.Scope.OnDispose(() =>
                {
                    subscription.DetachFromScope();
                    return ValueTask.CompletedTask;
                });
                subscription.Attach(scopeRegistration);
                return subscription;
            }
            catch
            {
                RemoveSubscription(subscription);
                throw;
            }
        }

        public void MarkPending(string fiberId)
        {
            lock (_gate)
            {
                _degradedFibers.Add(fiberId);
            }
        }

        public void RecoverFiber(string fiberId)
        {
            lock (_gate)
            {
                _degradedFibers.Remove(fiberId);
            }
        }

        public void RecoverScope(long scopeId)
        {
            lock (_gate)
            {
                if (!_serviceConditionsByScope.Remove(scopeId, out var conditions))
                {
                    return;
                }

                foreach (var conditionId in conditions)
                {
                    _degradedConditions.Remove(conditionId);
                }

                // 该 scope 的淘汰队列条目随回收一并摘除：死条目出队时不看新旧，
                // 会把同 conditionId 的重报活登记误删（幽灵淘汰）。
                _conditionOrder = new Queue<(string ConditionId, long? ScopeId)>(
                    _conditionOrder.Where(entry => entry.ScopeId != scopeId));
            }
        }

        /// <summary>同 key 服务再次发布（新实例接管）：旧实例留下的 degraded 服务条件
        /// 视为已恢复；observer 与无 owner 恢复缝的上报不挂粘滞条件，只记 incident。</summary>
        public void RecoverService(string serviceKeyFullName)
        {
            lock (_gate)
            {
                ResolveConditionsLocked($"Service:{serviceKeyFullName}#");
                ResolveConditionsLocked($"ServiceRegistration:{serviceKeyFullName}#");
            }
        }

        private void ResolveConditionsLocked(string prefix)
        {
            if (_degradedConditions.Count == 0)
            {
                return;
            }

            var resolved = _degradedConditions
                .Where(condition => condition.StartsWith(prefix, StringComparison.Ordinal))
                .ToArray();
            if (resolved.Length == 0)
            {
                return;
            }

            foreach (var condition in resolved)
            {
                _degradedConditions.Remove(condition);
            }

            // 同 RecoverScope：已回收条件的淘汰队列条目一并摘除，避免幽灵淘汰。
            _conditionOrder = new Queue<(string ConditionId, long? ScopeId)>(
                _conditionOrder.Where(entry => !resolved.Contains(entry.ConditionId, StringComparer.Ordinal)));
        }

        public void Record(
            LifecycleSeverity severity,
            string source,
            string summary,
            IncidentIdentity identity,
            string correlationId,
            string? conditionId)
        {
            LifecycleIncident incident;
            List<DeliveryTarget>? starts = null;
            List<string>? overflows = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (_correlations.TryGetValue(correlationId, out var existing))
                {
                    if (severity <= existing.Incident.Severity)
                    {
                        ApplyCurrentHealthLocked(severity, identity.FiberId, conditionId, identity);
                        return;
                    }

                    incident = existing.Incident with
                    {
                        Severity = severity,
                        Source = source,
                        Summary = summary,
                        FiberId = identity.FiberId ?? existing.Incident.FiberId,
                        FiberGeneration = identity.FiberGeneration
                            ?? existing.Incident.FiberGeneration,
                        ServiceId = identity.ServiceId ?? existing.Incident.ServiceId,
                        ServiceGeneration = identity.ServiceGeneration
                            ?? existing.Incident.ServiceGeneration,
                        UpdateId = identity.UpdateId ?? existing.Incident.UpdateId,
                        PackageId = identity.PackageId ?? existing.Incident.PackageId,
                        PackageGeneration = identity.PackageGeneration ?? existing.Incident.PackageGeneration,
                        ArtifactId = identity.ArtifactId ?? existing.Incident.ArtifactId,
                        ArtifactGeneration = identity.ArtifactGeneration ?? existing.Incident.ArtifactGeneration,
                        Recoverability = RecoverabilityOf(severity),
                        RequiredAction = ActionOf(severity),
                    };
                    var index = _history.FindIndex(item => item.Seq == existing.Incident.Seq);
                    if (index >= 0)
                    {
                        _history[index] = incident;
                    }
                    else
                    {
                        // 原条目已被 history 容量淘汰：升级按同一 correlation 的
                        // 新事故重登记——取新 seq 追加（保持 history seq 有序、
                        // delivered 单调，且快照里找得到致因条目）。
                        incident = incident with
                        {
                            Seq = ++_seq,
                            Timestamp = DateTimeOffset.UtcNow,
                        };
                        _history.Add(incident);
                        if (_history.Count > HistoryCapacity)
                        {
                            _history.RemoveRange(0, _history.Count - HistoryCapacity);
                        }
                    }

                    _correlations[correlationId] = new CorrelatedIncident(incident);
                }
                else
                {
                    incident = new LifecycleIncident
                    {
                        Seq = ++_seq,
                        Timestamp = DateTimeOffset.UtcNow,
                        Severity = severity,
                        Source = source,
                        Summary = summary,
                        FiberId = identity.FiberId,
                        FiberGeneration = identity.FiberGeneration,
                        ServiceId = identity.ServiceId,
                        ServiceGeneration = identity.ServiceGeneration,
                        UpdateId = identity.UpdateId,
                        PackageId = identity.PackageId,
                        PackageGeneration = identity.PackageGeneration,
                        ArtifactId = identity.ArtifactId,
                        ArtifactGeneration = identity.ArtifactGeneration,
                        CorrelationId = correlationId,
                        Recoverability = RecoverabilityOf(severity),
                        RequiredAction = ActionOf(severity),
                    };
                    _history.Add(incident);
                    if (_history.Count > HistoryCapacity)
                    {
                        _history.RemoveRange(0, _history.Count - HistoryCapacity);
                    }

                    _correlations[correlationId] = new CorrelatedIncident(incident);
                    _correlationOrder.Enqueue(correlationId);
                    while (_correlationOrder.Count > CorrelationCapacity)
                    {
                        _correlations.Remove(_correlationOrder.Dequeue());
                    }
                }

                ApplyCurrentHealthLocked(severity, identity.FiberId, conditionId, identity);
                OfferLocked(_logTarget);
                foreach (var subscription in _subscriptions)
                {
                    OfferLocked(subscription.Target);
                }
            }

            if (overflows is not null)
            {
                foreach (var component in overflows)
                {
                    Fallback(
                        component,
                        "bounded delivery mailbox overflowed; oldest pending incident was dropped");
                }
            }

            if (starts is not null)
            {
                foreach (var target in starts)
                {
                    target.Start();
                }
            }

            void OfferLocked(DeliveryTarget target)
            {
                if (target.Offer(incident, out var overflow))
                {
                    (starts ??= []).Add(target);
                }

                if (overflow)
                {
                    (overflows ??= []).Add(target.Component);
                }
            }
        }

        private void ApplyCurrentHealthLocked(
            LifecycleSeverity severity,
            string? fiberId,
            string? conditionId,
            IncidentIdentity identity)
        {
            if (severity == LifecycleSeverity.Faulted)
            {
                _faulted = true;
                return;
            }

            if (severity != LifecycleSeverity.Degraded)
            {
                return;
            }

            if (fiberId is not null)
            {
                _degradedFibers.Add(fiberId);
                return;
            }

            if (conditionId is null)
            {
                return;
            }

            if (_degradedConditions.Add(conditionId))
            {
                var scopeId = identity.ServiceGeneration;
                if (scopeId is { } s)
                {
                    if (!_serviceConditionsByScope.TryGetValue(s, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        _serviceConditionsByScope[s] = set;
                    }

                    set.Add(conditionId);
                }

                _conditionOrder.Enqueue((conditionId, scopeId));
                while (_conditionOrder.Count > ConditionCapacity)
                {
                    var (evictedId, evictedScope) = _conditionOrder.Dequeue();
                    if (_degradedConditions.Remove(evictedId)
                        && evictedScope is { } es
                        && _serviceConditionsByScope.TryGetValue(es, out var set)
                        && set.Remove(evictedId)
                        && set.Count == 0)
                    {
                        _serviceConditionsByScope.Remove(es);
                    }
                }
            }
        }

        public void RemoveSubscription(Subscription subscription)
        {
            lock (_gate)
            {
                _subscriptions.Remove(subscription);
            }
        }

        public void Dispose()
        {
            Subscription[] subscriptions;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                subscriptions = [.. _subscriptions];
                _subscriptions.Clear();
            }

            _logTarget.Dispose();
            foreach (var subscription in subscriptions)
            {
                subscription.DetachFromSupervisor();
            }
        }

        internal static void Fallback(string component, Exception failure)
            => LifecycleFallback.Write(component, failure);

        internal static void Fallback(string component, string failure)
            => LifecycleFallback.Write(component, failure);
    }

    private ILifecycleLogSink? Sink { get; } = sink;

    /// <inheritdoc />
    public IReadOnlyList<Type> Inject => [];

    /// <inheritdoc />
    public ValueTask ApplyAsync(Context context)
    {
        var supervisor = new Supervisor(Sink ?? new StderrLifecycleLogSink());
        context.Provide<ILifecycleSupervisor>(supervisor);
        context.OnDispose(supervisor.Dispose);

        // R02 #1028：外部边界只读诊断缝。适配器（MCP/Wasm/Typert）经
        // context.Get<IBoundaryStateRegistry>() 可选解析并注册投影；本服务缺席时
        // 适配器跳过注册，行为不依赖诊断面。Scope 绑定：本插件卸载即服务移除。
        context.Provide<IBoundaryStateRegistry>(new BoundaryStateRegistry());

        context.On(
            LifecycleEvents.Error,
            args =>
            {
                if (args.Length == 0 || args[0] is not Exception failure)
                {
                    return new ValueTask<object?>((object?)null);
                }

                var source = args.Length > 1 && args[1] is string label
                    ? label
                    : "internal/error";
                LifecycleCorrelation correlation;
                bool isLegacy;
                if (args.Length > 2 && args[2] is LifecycleCorrelation explicitCorrelation)
                {
                    correlation = explicitCorrelation;
                    isLegacy = false;
                }
                else
                {
                    correlation = LegacyCorrelation(failure, source);
                    isLegacy = true;
                }

                RecordError(supervisor, failure, source, correlation, isLegacy);
                return new ValueTask<object?>((object?)null);
            });

        context.On(
            LifecycleEvents.Dispose,
            args =>
            {
                if (args.Length > 0 && args[0] is Context disposedContext)
                {
                    supervisor.RecoverScope(disposedContext.Scope.ScopeId);
                }

                return new ValueTask<object?>((object?)null);
            });

        context.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact =>
        {
            switch (fact.Phase)
            {
                case FiberPhase.Pending:
                    supervisor.MarkPending(fact.FiberId);
                    break;
                case FiberPhase.Failed:
                    RecordFiberFailure(supervisor, fact, disposed: false);
                    break;
                case FiberPhase.Active when fact.Generation > 0:
                    supervisor.RecoverFiber(fact.FiberId);
                    break;
                case FiberPhase.Disposed when fact.Failure is null:
                    supervisor.RecoverFiber(fact.FiberId);
                    break;
                case FiberPhase.Disposed:
                    RecordFiberFailure(supervisor, fact, disposed: true);
                    break;
            }
        });

        context.On<Type>(LifecycleEvents.Service, service =>
        {
            // 服务（重新）发布 = 新实例接管：之前失败实例记下的 degraded 服务条件恢复。
            if (service.FullName is { } serviceKeyFullName)
            {
                supervisor.RecoverService(serviceKeyFullName);
            }
        });

        context.On<string>(LifecycleEvents.ServiceStarted, serviceKeyFullName =>
        {
            // service/start 的 degraded condition 以具体实现类型记 identity：成功的启动
            // （同类型新实例接管）即恢复该条件。
            supervisor.RecoverService(serviceKeyFullName);
        });

        context.On<CompositionUpdateFact>(CompositionUpdateEvents.Update, fact =>
        {
            if (fact.Phase is CompositionUpdatePhase.RollbackFailed
                or CompositionUpdatePhase.CleanupIntegrityFailed)
            {
                supervisor.Record(
                    LifecycleSeverity.Faulted,
                    $"cordis/composition-update:{fact.Source}",
                    $"Composition rollback/cleanup integrity failed: {(fact.Failure is { } failure ? SummaryOf(failure) : "unknown failure")}",
                    new IncidentIdentity(UpdateId: fact.UpdateId),
                    fact.UpdateId.ToString("N"),
                    $"composition:{fact.UpdateId:N}");
            }
            else if (fact.Phase is CompositionUpdatePhase.RolledBack)
            {
                supervisor.Record(
                    LifecycleSeverity.Recoverable,
                    $"cordis/composition-update:{fact.Source}",
                    "Candidate composition failed; the previous composition was restored.",
                    new IncidentIdentity(UpdateId: fact.UpdateId),
                    fact.UpdateId.ToString("N"),
                    $"composition:{fact.UpdateId:N}");
            }
        });

        return ValueTask.CompletedTask;
    }

    private static void RecordError(
        Supervisor supervisor,
        Exception failure,
        string source,
        LifecycleCorrelation correlation,
        bool isLegacy)
    {
        var severity = Classify(failure, correlation.Operation);
        var identity = correlation.IdentityKind switch
        {
            LifecycleIdentityKind.Fiber => new IncidentIdentity(
                FiberId: correlation.Identity,
                FiberGeneration: correlation.Generation),
            LifecycleIdentityKind.Service or LifecycleIdentityKind.ServiceRegistration
                => new IncidentIdentity(
                    ServiceId: correlation.Identity,
                    ServiceGeneration: correlation.Generation),
            LifecycleIdentityKind.Composition
                when Guid.TryParseExact(correlation.Identity, "N", out var updateId)
                => new IncidentIdentity(UpdateId: updateId),
            _ => new IncidentIdentity(),
        };
        identity = identity with
        {
            PackageId = correlation.PackageId,
            PackageGeneration = correlation.PackageGeneration,
            ArtifactId = correlation.ArtifactId,
            ArtifactGeneration = correlation.ArtifactGeneration,
        };
        // 只有带 owner 恢复缝的 kind 才挂粘滞条件：Service/ServiceRegistration
        // 由 RecoverScope / RecoverService 解除；其余 kind（Package、Artifact、
        // Scope、Runtime、Startup、Composition）没有任何恢复入口，一旦上报
        // degraded 会永久拖累聚合健康（单向棘轮）。与 Observer/无 owner 瞬时
        // 错误的既有语义一致：只记 incident，不进 _degradedConditions。
        var conditionId = isLegacy
            || correlation.Operation == LifecycleOperationKind.Observer
            || correlation.IdentityKind is not (
                LifecycleIdentityKind.Service or LifecycleIdentityKind.ServiceRegistration)
                ? null
                : $"{correlation.IdentityKind}:{correlation.Identity}@{correlation.Generation}";
        supervisor.Record(
            severity,
            source,
            SummaryOf(failure),
            identity,
            correlation.IncidentId,
            conditionId);
    }

    private static void RecordFiberFailure(
        Supervisor supervisor,
        FiberStatusFact fact,
        bool disposed)
    {
        var severity = disposed || fact.Failure is PluginApplyException { CleanupFailed: true }
            ? LifecycleSeverity.Faulted
            : LifecycleSeverity.Degraded;
        supervisor.Record(
            severity,
            $"cordis/fiber:{fact.FiberId}@{fact.Generation}",
            fact.Failure is { } failure
                ? SummaryOf(failure)
                : $"Fiber {fact.FiberId} entered phase {fact.Phase}.",
            new IncidentIdentity(
                FiberId: fact.FiberId,
                FiberGeneration: fact.Generation),
            fact.Correlation?.IncidentId ?? $"fiber:{fact.FiberId}@{fact.Generation}",
            $"fiber:{fact.FiberId}");
    }

    private static string RecoverabilityOf(LifecycleSeverity severity)
        => severity switch
        {
            LifecycleSeverity.Recoverable => "Last-good generation verified restored.",
            LifecycleSeverity.Degraded => "Component degraded; the runtime keeps serving.",
            _ => "Cleanup integrity cannot be proven; automatic restart is fenced.",
        };

    private static string ActionOf(LifecycleSeverity severity)
        => severity switch
        {
            LifecycleSeverity.Recoverable => "No operator action required.",
            LifecycleSeverity.Degraded => "Monitor for recovery; restart the owning component if it persists.",
            _ => "Dispose and rebuild the owning composition or process.",
        };

    private static LifecycleSeverity Classify(
        Exception failure,
        LifecycleOperationKind operation)
        => operation switch
        {
            LifecycleOperationKind.Startup => LifecycleSeverity.Faulted,
            LifecycleOperationKind.Dispose => LifecycleSeverity.Faulted,
            LifecycleOperationKind.Cleanup => LifecycleSeverity.Faulted,
            LifecycleOperationKind.Rollback => LifecycleSeverity.Faulted,
            LifecycleOperationKind.ArtifactRetention => LifecycleSeverity.Faulted,
            LifecycleOperationKind.Activation or LifecycleOperationKind.Restart
                when ContainsCleanupIntegrityFailure(failure)
                => LifecycleSeverity.Faulted,
            LifecycleOperationKind.HotReload => LifecycleSeverity.Recoverable,
            _ => LifecycleSeverity.Degraded,
        };

    private static LifecycleCorrelation LegacyCorrelation(Exception failure, string source)
    {
        var operation = source.StartsWith("cordis/startup", StringComparison.Ordinal)
            ? LifecycleOperationKind.Startup
            : source.StartsWith("cordis/plugin-activation", StringComparison.Ordinal)
                ? LifecycleOperationKind.Activation
                : source.StartsWith("cordis/plugin-restart", StringComparison.Ordinal)
                    ? LifecycleOperationKind.Restart
                    : source.Contains("dispose", StringComparison.OrdinalIgnoreCase)
                        ? LifecycleOperationKind.Dispose
                        : source.StartsWith("service/start", StringComparison.Ordinal)
                            ? LifecycleOperationKind.ServiceStart
                            : LifecycleOperationKind.Observer;
        var identity = s_legacyFailures.GetValue(failure, static _ => new LegacyFailureIdentity()).Id;
        return new LifecycleCorrelation(
            $"legacy:{identity}",
            LifecycleIdentityKind.Observer,
            source,
            0,
            operation);
    }

    private static string SummaryOf(Exception failure)
        => failure switch
        {
            AggregateException aggregate when aggregate.InnerExceptions.Count > 0
                => SummaryOf(aggregate.InnerExceptions[0]),
            PluginApplyException apply when apply.InnerException is not null
                => SummaryOf(apply.InnerException),
            _ => LifecycleFallback.Describe(failure),
        };

    private static bool ContainsCleanupIntegrityFailure(Exception failure)
        => failure is PluginApplyException { CleanupFailed: true }
            || failure is AggregateException aggregate
                && aggregate.Flatten().InnerExceptions.Any(ContainsCleanupIntegrityFailure)
            || failure.InnerException is { } inner
                && ContainsCleanupIntegrityFailure(inner);

}
