using System.Runtime.ExceptionServices;

namespace Cordis;

/// <summary>Phases of the root context startup lifecycle.</summary>
public enum ContextStartupPhase
{
    /// <summary>The root has been created but <see cref="Context.StartAsync"/> has not been called.</summary>
    Created,

    /// <summary>A startup task is running: the ready event has been or is being drained.</summary>
    Starting,

    /// <summary>Startup completed; every registered callback ran.</summary>
    Ready,

    /// <summary>Startup failed; the outcome is sticky and shared by all callers.</summary>
    Failed,

    /// <summary>The root has begun disposal; no further startup work is accepted.</summary>
    Disposing,

    /// <summary>The root has finished disposal.</summary>
    Disposed,
}

/// <summary>
/// Root-owned atomic startup state machine. The first <see cref="Context.StartAsync"/>
/// publishes one shared outcome, callbacks registered through
/// <see cref="Context.RunWhenReady"/> atomically join the drain, and disposal
/// fences new work before teardown starts.
/// </summary>
internal sealed class StartupCoordinator
{
    private sealed class StartupLifetime(StartupCoordinator owner)
    {
        private int _active = 1;

        public StartupCoordinator Owner { get; } = owner;

        public bool IsActive => Volatile.Read(ref _active) != 0;

        public void Revoke() => Volatile.Write(ref _active, 0);
    }

    private sealed class StartupFrame(
        StartupLifetime lifetime,
        bool isRegistrationCallback)
    {
        public StartupLifetime Lifetime { get; } = lifetime;

        public bool IsRegistrationCallback { get; } = isRegistrationCallback;
    }

    private sealed class Registration(Context owner, Func<ValueTask> callback, LifecycleCorrelation? correlation)
    {
        private const int Pending = 0;
        private const int Claimed = 1;
        private const int Finished = 2;
        private const int Cancelled = 3;

        private int _state;

        public Context Owner { get; } = owner;

        public Func<ValueTask> Callback { get; } = callback;

        public LifecycleCorrelation? Correlation { get; } = correlation;

        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Settled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryClaim()
        {
            var claimed = false;
            var ownerActive = Owner.Scope.TryRunWhileHierarchyActive(
                () => claimed = Interlocked.CompareExchange(ref _state, Claimed, Pending) == Pending);
            if (!ownerActive)
            {
                CancelPending();
            }

            return claimed;
        }

        public void Complete()
        {
            Volatile.Write(ref _state, Finished);
            Completion.TrySetResult();
            Settled.TrySetResult();
        }

        public void Fail(Exception failure)
        {
            Volatile.Write(ref _state, Finished);
            Completion.TrySetException(failure);
            Settled.TrySetResult();
        }

        public void CancelPending()
        {
            if (Interlocked.CompareExchange(ref _state, Cancelled, Pending) != Pending)
            {
                return;
            }

            Completion.TrySetCanceled();
            Settled.TrySetResult();
        }
    }

    private static readonly AsyncLocal<StartupFrame?> s_runningStartup = new();

    private readonly object _gate = new();
    private readonly List<Registration> _registrations = [];
    private int _drainIndex;
    private ContextStartupPhase _phase = ContextStartupPhase.Created;
    private bool _wasReady;
    private TaskCompletionSource? _startup;
    private Exception? _failure;

    public ContextStartupPhase Phase
    {
        get
        {
            lock (_gate)
            {
                return _phase;
            }
        }
    }

    public bool IsReady
    {
        get
        {
            lock (_gate)
            {
                return _wasReady;
            }
        }
    }

    /// <summary>Starts the root or joins the single startup outcome already in flight.</summary>
    public ValueTask StartAsync(Context root)
    {
        if (IsWithinActiveStartup())
        {
            return ValueTask.FromException(new InvalidOperationException(
                "StartAsync cannot be awaited from the active startup drain."));
        }

        Task? startup = null;
        TaskCompletionSource? starter = null;
        TaskCompletionSource? drain = null;
        Exception? rejection = null;
        var accepted = root.Scope.TryRunWhileHierarchyActive(() =>
        {
            lock (_gate)
            {
                switch (_phase)
                {
                    case ContextStartupPhase.Created:
                        _phase = ContextStartupPhase.Starting;
                        starter = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        drain = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        _startup = starter;
                        startup = starter.Task;
                        root.Scope.AddQuiescence(drain.Task);
                        break;

                    case ContextStartupPhase.Starting or ContextStartupPhase.Ready:
                        startup = _startup!.Task;
                        break;

                    case ContextStartupPhase.Failed:
                        startup = _startup!.Task;
                        break;

                    case ContextStartupPhase.Disposing or ContextStartupPhase.Disposed:
                    default:
                        rejection = DisposedBeforeStartup();
                        break;
                }
            }
        });

        if (!accepted || rejection is not null)
        {
            return ValueTask.FromException(rejection ?? DisposedBeforeStartup());
        }

        if (starter is not null)
        {
            _ = RunStartupAsync(root, starter, drain!);
        }

        return new ValueTask(startup!);
    }

    /// <summary>
    /// Atomically registers owner-scoped startup work. A callback claimed before
    /// owner disposal is quiescence work and must settle before owner disposers;
    /// an unclaimed callback is cancelled before it can start.
    /// </summary>
    public ValueTask RunWhenReady(Context owner, Func<ValueTask> callback, LifecycleCorrelation? correlation = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (correlation is null && IsWithinActiveRegistrationCallback())
        {
            return ValueTask.FromException(new InvalidOperationException(
                "RunWhenReady cannot be awaited from within its own startup callback."));
        }

        var registration = new Registration(owner, callback, correlation);
        var runNow = false;
        owner.Scope.RegisterEffect(
            () =>
            {
                registration.CancelPending();
                return ValueTask.CompletedTask;
            },
            () =>
            {
                lock (_gate)
                {
                    switch (_phase)
                    {
                        case ContextStartupPhase.Created or ContextStartupPhase.Starting:
                            _registrations.Add(registration);
                            // ready listener 可以等待它刚登记的工作；先执行该工作，
                            // 仍由 root drain join 其终态，不能让 listener 等待自己。
                            // service 的内部登记只入队，避免在其构造尚未返回时启动。
                            runNow = correlation is null && IsWithinActiveStartup();
                            break;

                        case ContextStartupPhase.Ready:
                            runNow = true;
                            break;

                        case ContextStartupPhase.Failed:
                            ExceptionDispatchInfo.Capture(_failure!).Throw();
                            break;

                        case ContextStartupPhase.Disposing or ContextStartupPhase.Disposed:
                        default:
                            throw new ObjectDisposedException(
                                nameof(Context),
                                "The root context is disposing; startup work can no longer be registered.");
                    }
                }

                owner.Scope.AddQuiescence(registration.Settled.Task);
            },
            registration.CancelPending,
            label: "startup:when-ready");

        if (runNow)
        {
            _ = RunReadyRegistrationAsync(registration);
        }

        return new ValueTask(registration.Completion.Task);
    }

    /// <summary>Atomically prevents startup success and cancels every unclaimed callback.</summary>
    public void MarkDisposing()
    {
        List<Registration> registrations;
        lock (_gate)
        {
            if (_phase is ContextStartupPhase.Disposing or ContextStartupPhase.Disposed)
            {
                return;
            }

            _phase = ContextStartupPhase.Disposing;
            _startup?.TrySetException(DisposedBeforeStartup());
            registrations = [.. _registrations];
        }

        foreach (var registration in registrations)
        {
            registration.CancelPending();
        }
    }

    /// <summary>Marks the root fully disposed.</summary>
    public void MarkDisposed()
    {
        MarkDisposing();
        lock (_gate)
        {
            _phase = ContextStartupPhase.Disposed;
        }
    }

    private async Task RunStartupAsync(
        Context root,
        TaskCompletionSource startup,
        TaskCompletionSource drain)
    {
        var previous = s_runningStartup.Value;
        var lifetime = new StartupLifetime(this);
        s_runningStartup.Value = new StartupFrame(lifetime, isRegistrationCallback: false);
        Exception? failure = null;
        LifecycleCorrelation? failureCorrelation = null;
        try
        {
            await root.Events.EmitAsync(LifecycleEvents.Ready, root).ConfigureAwait(false);
            while (true)
            {
                Registration? next;
                lock (_gate)
                {
                    if (_phase != ContextStartupPhase.Starting)
                    {
                        break;
                    }

                    if (_drainIndex >= _registrations.Count)
                    {
                        _phase = ContextStartupPhase.Ready;
                        _wasReady = true;
                        _registrations.Clear();
                        _drainIndex = 0;
                        startup.TrySetResult();
                        break;
                    }

                    next = _registrations[_drainIndex++];
                }

                if (!next.TryClaim())
                {
                    // ready listener 内已执行的登记仍属于同一个 startup outcome。
                    // owner 卸载导致的未启动取消不算启动失败。
                    await next.Settled.Task.ConfigureAwait(false);
                    if (!next.Completion.Task.IsCanceled)
                    {
                        failureCorrelation = next.Correlation;
                        await next.Completion.Task.ConfigureAwait(false);
                    }
                    continue;
                }

                var readyListenerFrame = s_runningStartup.Value;
                s_runningStartup.Value = new StartupFrame(
                    lifetime,
                    isRegistrationCallback: true);
                try
                {
                    await next.Callback().ConfigureAwait(false);
                    next.Complete();
                }
                catch (Exception ex)
                {
                    failureCorrelation = next.Correlation;
                    next.Fail(ex);
                    throw;
                }
                finally
                {
                    s_runningStartup.Value = readyListenerFrame;
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            lock (_gate)
            {
                if (_phase == ContextStartupPhase.Starting)
                {
                    _phase = ContextStartupPhase.Failed;
                    _failure = ex;
                }
                else
                {
                    _failure = ex;
                }
            }
        }
        finally
        {
            List<Registration> orphaned;
            lock (_gate)
            {
                orphaned = [.. _registrations];
                _registrations.Clear();
                _drainIndex = 0;
            }

            foreach (var registration in orphaned)
            {
                registration.CancelPending();
            }

            if (failure is not null)
            {
                // ready listener 失败时，其先前启动的 callback 也必须结束；
                // 不提前发布失败终态，不丢失这些 callback 的后续异常。
                var failures = new List<Exception> { failure };
                foreach (var registration in orphaned)
                {
                    await registration.Settled.Task.ConfigureAwait(false);
                    if (registration.Completion.Task.IsCanceled) continue;
                    try
                    {
                        await registration.Completion.Task.ConfigureAwait(false);
                    }
                    catch (Exception additional)
                    {
                        if (!failures.Any(existing => ReferenceEquals(existing, additional)))
                            failures.Add(additional);
                    }
                }
                if (failures.Count > 1) failure = new AggregateException(failures);
                lock (_gate) _failure = failure;
                startup.TrySetException(failure);
            }
            lifetime.Revoke();
            s_runningStartup.Value = previous;
            drain.TrySetResult();
            if (failure is not null)
            {
                root.Events.EmitContained(
                    LifecycleEvents.Error,
                    failure,
                    "cordis/startup",
                    failureCorrelation?.WithOperation(LifecycleOperationKind.Startup) ?? new LifecycleCorrelation(
                        $"startup:{Guid.NewGuid():N}",
                        LifecycleIdentityKind.Startup,
                        "root",
                        1,
                        LifecycleOperationKind.Startup));
            }
        }
    }

    private async Task RunReadyRegistrationAsync(Registration registration)
    {
        if (!registration.TryClaim())
        {
            return;
        }

        var previous = s_runningStartup.Value;
        if (IsWithinActiveStartup())
        {
            s_runningStartup.Value = new StartupFrame(previous!.Lifetime, isRegistrationCallback: true);
        }
        try
        {
            await registration.Callback().ConfigureAwait(false);
            registration.Complete();
        }
        catch (Exception ex)
        {
            registration.Fail(ex);
        }
        finally
        {
            s_runningStartup.Value = previous;
        }
    }

    private bool IsWithinActiveStartup()
    {
        var frame = s_runningStartup.Value;
        return frame is not null
            && frame.Lifetime.IsActive
            && ReferenceEquals(frame.Lifetime.Owner, this);
    }

    private bool IsWithinActiveRegistrationCallback()
        => IsWithinActiveStartup() && s_runningStartup.Value!.IsRegistrationCallback;

    private static ObjectDisposedException DisposedBeforeStartup()
        => new(nameof(Context), "The root context was disposed before startup completed.");
}
