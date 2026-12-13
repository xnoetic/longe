using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cordis;
using Cordis.Loader;
using Cordis.Supervision;

namespace Cordis.Supervision.Tests;

/// <summary>
/// #169：scope-bound lifecycle supervisor——internal/error、fiber 终态、
/// composition 终态三类信号进入有界事故历史与聚合健康；无客户端时仍写
/// host sink；Faulted sticky；同异常双路径去重；sink 抛异常不破坏监督。
/// </summary>
public class LifecycleSupervisorTests
{
    private sealed class CapturingSink : ILifecycleLogSink
    {
        public List<LifecycleIncident> Logged { get; } = [];

        public ValueTask LogAsync(LifecycleIncident incident)
        {
            Logged.Add(incident);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingSink : ILifecycleLogSink
    {
        public ValueTask LogAsync(LifecycleIncident incident)
            => ValueTask.FromException(new InvalidOperationException("sink broken"));
    }

    private sealed class DeliveryOwner(
        Task callback,
        TaskCompletionSource started)
    {
        public ValueTask Handle(LifecycleIncident incident)
        {
            started.TrySetResult();
            return new ValueTask(callback);
        }
    }

    private sealed class CapturingTraceListener : TraceListener
    {
        private readonly object _gate = new();
        private readonly List<string> _messages = [];

        public override void Write(string? message) => Add(message);

        public override void WriteLine(string? message) => Add(message);

        public bool Contains(string value)
        {
            lock (_gate)
            {
                return _messages.Any(message => message.Contains(value, StringComparison.Ordinal));
            }
        }

        private void Add(string? message)
        {
            if (message is null)
            {
                return;
            }

            lock (_gate)
            {
                _messages.Add(message);
            }
        }
    }

    private static async Task<ILifecycleSupervisor> MountAsync(
        Context ctx,
        ILifecycleLogSink? sink = null)
    {
        var handle = ctx.Plugin(new LifecycleSupervisorPlugin(sink));
        await handle.Completion;
        return ctx.Require<ILifecycleSupervisor>();
    }

    private sealed class FailingService(Context context, Exception failure, Task release)
        : CordisService(context)
    {
        public override async ValueTask StartAsync()
        {
            await Task.Yield();
            await release;
            throw failure;
        }
    }

    [Fact]
    public async Task Real_service_start_failure_upgrades_one_exact_incident_for_all_root_waiters()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx, new CapturingSink());
        var failure = new InvalidOperationException("real service failure");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = new FailingService(ctx, failure, release.Task);
        var observations = new List<LifecycleCorrelation>();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On(LifecycleEvents.Error, args =>
        {
            if (args is [Exception error, string source, LifecycleCorrelation correlation, ..]
                && source is "service/start" or "cordis/startup")
            {
                Assert.Same(failure, error);
                lock (observations)
                {
                    observations.Add(correlation);
                    if (observations.Count == 2) reported.TrySetResult();
                }
            }
            return new ValueTask<object?>((object?)null);
        });
        var waiters = Enumerable.Range(0, 100).Select(_ => ctx.StartAsync().AsTask()).ToArray();
        Assert.All(waiters, task => Assert.False(task.IsCompleted));
        release.SetResult();
        foreach (var waiter in waiters)
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => waiter));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.StartAsync().AsTask()));
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(LifecycleSeverity.Faulted, incident.Severity);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
        Assert.All(observations, correlation =>
        {
            Assert.Equal(LifecycleIdentityKind.Service, correlation.IdentityKind);
            Assert.Equal(incident.CorrelationId, correlation.IncidentId);
            Assert.Equal(incident.ServiceId, correlation.Identity);
            Assert.Equal(incident.ServiceGeneration, correlation.Generation);
        });
        Assert.Contains(typeof(FailingService).FullName!, incident.ServiceId!);
    }

    [Fact]
    public async Task Same_exception_from_distinct_service_instances_keeps_exact_incidents()
    {
        await using var ctx = new Context();
        await ctx.StartAsync();
        var supervisor = await MountAsync(ctx, new CapturingSink());
        var failure = new InvalidOperationException("reused service failure");
        _ = new FailingService(ctx, failure, Task.CompletedTask);
        _ = new FailingService(ctx, failure, Task.CompletedTask);
        await UntilAsync(() => supervisor.Snapshot().Incidents.Count == 2);
        var incidents = supervisor.Snapshot().Incidents;
        Assert.Equal(2, incidents.Select(item => item.ServiceId).Distinct().Count());
        Assert.Equal(2, incidents.Select(item => item.CorrelationId).Distinct().Count());
    }

    [Fact]
    public async Task Throwing_sink_writes_actual_stderr_without_recursive_incidents()
    {
        var original = Console.Error;
        using var output = new StringWriter();
        Console.SetError(TextWriter.Synchronized(output));
        try
        {
            await using var ctx = new Context();
            var supervisor = await MountAsync(ctx, new ThrowingSink());
            RecordObserver(ctx, 1);
            await UntilAsync(() => output.ToString().Contains("sink broken", StringComparison.Ordinal));
            Assert.Contains("delivery-1", output.ToString());
            Assert.Single(supervisor.Snapshot().Incidents);
        }
        finally { Console.SetError(original); }
    }

    [Fact]
    public async Task Synchronously_blocked_sink_does_not_block_lifecycle_or_other_targets()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx, new DelegateLifecycleLogSink(_ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            release.Wait();
            return ValueTask.CompletedTask;
        }));
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = supervisor.Subscribe(ctx, incident =>
        {
            if (incident.Seq == 2) received.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var producer = Task.Run(() => RecordObserver(ctx, 1));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await producer.WaitAsync(TimeSpan.FromSeconds(1));
            RecordObserver(ctx, 2);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var index = 3; index <= 1_000; index++) RecordObserver(ctx, index);
            Assert.Equal(1_000, supervisor.Snapshot().Incidents[^1].Seq);
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            release.Set();
            await producer.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Repeated_mounts_cannot_accumulate_synchronously_blocked_sink_workers()
    {
        var original = Console.Error;
        using var output = new StringWriter();
        var synchronized = TextWriter.Synchronized(output);
        Console.SetError(synchronized);
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var finished = 0;
        var ambient = new AsyncLocal<object?> { Value = new object() };
        var leakedAmbient = 0;
        try
        {
            for (var index = 1; index <= 24; index++)
            {
                await using var ctx = new Context();
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = await MountAsync(ctx, new DelegateLifecycleLogSink(_ =>
                {
                    if (ambient.Value is not null) Interlocked.Increment(ref leakedAmbient);
                    Interlocked.Increment(ref calls);
                    entered.TrySetResult();
                    release.Wait();
                    Interlocked.Increment(ref finished);
                    return ValueTask.CompletedTask;
                }));
                RecordObserver(ctx, index);
                if (index <= 16)
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                else
                    await UntilAsync(() =>
                    {
                        lock (synchronized)
                            return output.ToString().Contains($"delivery-{index}: synchronous callback capacity exhausted", StringComparison.Ordinal);
                    });
                await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            }
            Assert.Equal(16, Volatile.Read(ref calls));
            Assert.Equal(0, Volatile.Read(ref leakedAmbient));
        }
        finally
        {
            ambient.Value = null;
            release.Set();
            await UntilAsync(() => Volatile.Read(ref finished) == Volatile.Read(ref calls));
            Console.SetError(original);
        }
        // 已返回的同步 callback 释放预算；后续正常挂载仍可投递。
        await using var recovered = new Context();
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = await MountAsync(recovered, new DelegateLifecycleLogSink(_ =>
        {
            logged.TrySetResult();
            return ValueTask.CompletedTask;
        }));
        RecordObserver(recovered, 99);
        await logged.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Default_stderr_sink_does_not_block_lifecycle()
    {
        var original = Console.Error;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writer = new BlockingStderrWriter(release, entered);
        Console.SetError(writer);
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var producer = Task.Run(() => RecordObserver(ctx, 1));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await producer.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Single(supervisor.Snapshot().Incidents);
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            release.Set();
            await producer.WaitAsync(TimeSpan.FromSeconds(5));
            Console.SetError(original);
        }
    }

    private sealed class BlockingStderrWriter(
        ManualResetEventSlim release,
        TaskCompletionSource entered) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            entered.TrySetResult();
            release.Wait();
        }
    }

    private sealed class HostileSummaryException() : Exception("safe original incident")
    {
        public int Calls;
        public override string Message
        {
            get
            {
                Interlocked.Increment(ref Calls);
                throw new InvalidOperationException("virtual Message invoked");
            }
        }
        public override string ToString()
        {
            Interlocked.Increment(ref Calls);
            LifecycleFallback.Write("recursive formatting", this);
            return "virtual ToString invoked";
        }
    }

    [Fact]
    public async Task Hostile_virtual_summary_is_not_called_and_original_incident_reaches_stderr()
    {
        var original = Console.Error;
        using var output = new StringWriter();
        var synchronized = TextWriter.Synchronized(output);
        Console.SetError(synchronized);
        try
        {
            await using var ctx = new Context();
            var supervisor = await MountAsync(ctx, new ThrowingSink());
            var failure = new HostileSummaryException();
            ctx.Events.EmitContained(LifecycleEvents.Error, failure, "hostile/original");
            Assert.Equal(0, failure.Calls);
            Assert.Equal("safe original incident", Assert.Single(supervisor.Snapshot().Incidents).Summary);
            await UntilAsync(() =>
            {
                lock (synchronized) return output.ToString().Contains("safe original incident", StringComparison.Ordinal);
            });
        }
        finally { Console.SetError(original); }
    }

    [Fact]
    public async Task Request_path_failures_land_in_history_and_host_sink()
    {
        await using var ctx = new Context();
        var sink = new CapturingSink();
        var supervisor = await MountAsync(ctx, sink);

        var fork = ctx.Fork();
        var cleanupFailure = new InvalidOperationException("disposer failed");
        fork.Scope.OnDispose(() => ValueTask.FromException(cleanupFailure));
        fork.Scope.RequestDispose();

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        await UntilAsync(() => sink.Logged.Count >= 1);

        var incident = Assert.Single(sink.Logged);
        Assert.Equal(LifecycleSeverity.Faulted, incident.Severity);
        Assert.StartsWith("cordis/scope-dispose:", incident.Source);
        Assert.Contains("rebuild", incident.RequiredAction, StringComparison.Ordinal);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
    }

    [Fact]
    public async Task Plugin_request_dispose_failure_is_delivered_once_across_terminal_fact_and_alarm()
    {
        await using var ctx = new Context();
        var sink = new CapturingSink();
        var supervisor = await MountAsync(ctx, sink);
        var deliveries = 0;
        using var subscription = supervisor.Subscribe(ctx, _ =>
        {
            Interlocked.Increment(ref deliveries);
            return ValueTask.CompletedTask;
        });
        var terminalSeen = new TaskCompletionSource<FiberStatusFact>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var statusSubscription = ctx.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact =>
        {
            if (fact.Phase == FiberPhase.Disposed && fact.Failure is not null)
            {
                terminalSeen.TrySetResult(fact);
            }
        });
        var alarmSeen = new TaskCompletionSource<(Exception Failure, LifecycleCorrelation Correlation)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var alarmSubscription = ctx.On(LifecycleEvents.Error, args =>
        {
            if (args is [Exception failure, string source, LifecycleCorrelation correlation, ..]
                && source.StartsWith("cordis/plugin-dispose:", StringComparison.Ordinal))
            {
                alarmSeen.TrySetResult((failure, correlation));
            }

            return new ValueTask<object?>((object?)null);
        });
        var cleanupFailure = new InvalidOperationException("plugin cleanup failed once");
        var handle = ctx.Plugin(Plugin.From(pluginContext =>
            pluginContext.OnDispose(() => ValueTask.FromException(cleanupFailure))));
        await handle.Completion;

        handle.RequestDispose();

        var awaited = await Assert.ThrowsAsync<AggregateException>(
            () => handle.DisposeAsync().AsTask());
        var terminal = await terminalSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var alarm = await alarmSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(cleanupFailure, awaited.InnerExceptions.Single());
        await UntilAsync(() => sink.Logged.Count >= 1 && Volatile.Read(ref deliveries) >= 1);

        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Single(sink.Logged);
        Assert.Equal(1, Volatile.Read(ref deliveries));
        Assert.Equal(alarm.Correlation.IncidentId, incident.CorrelationId);
        Assert.Equal(alarm.Correlation.IncidentId, terminal.Correlation?.IncidentId);
        Assert.Equal(handle.FiberId, terminal.FiberId);
        Assert.Equal(handle.FiberId, terminal.Correlation?.Identity);
        Assert.Equal(handle.FiberId, alarm.Correlation.Identity);
        Assert.Equal(terminal.Generation, terminal.Correlation?.Generation);
        Assert.Equal(terminal.Generation, alarm.Correlation.Generation);
    }

    [Fact]
    public async Task Distinct_plugin_disposal_operations_are_not_deduplicated()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var cleanupFailure = new InvalidOperationException("shared cleanup failure");
        var first = ctx.Plugin(Plugin.From(pluginContext =>
            pluginContext.OnDispose(() => ValueTask.FromException(cleanupFailure))));
        var second = ctx.Plugin(Plugin.From(pluginContext =>
            pluginContext.OnDispose(() => ValueTask.FromException(cleanupFailure))));
        await Task.WhenAll(first.Completion, second.Completion);

        first.RequestDispose();
        _ = await Assert.ThrowsAsync<AggregateException>(() => first.DisposeAsync().AsTask());
        second.RequestDispose();
        _ = await Assert.ThrowsAsync<AggregateException>(() => second.DisposeAsync().AsTask());

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 2);
        var incidents = supervisor.Snapshot().Incidents;
        Assert.Equal(2, incidents.Count);
        Assert.Equal(2, incidents.Select(incident => incident.CorrelationId).Distinct().Count());
        Assert.Equal(
            [first.FiberId, second.FiberId],
            incidents.Select(incident => Assert.IsType<string>(incident.FiberId)).Order().ToArray());
    }

    [Fact]
    public async Task Same_failure_via_two_contained_paths_is_one_incident()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        var failure = new InvalidOperationException("double reported");
        // 同一 exception 实例从两个 contained 路径进入。
        ctx.Events.EmitContained(LifecycleEvents.Error, failure, "cordis/plugin-activation:A#1@1");
        ctx.Events.EmitContained(LifecycleEvents.Error, failure, "cordis/plugin-activation:A#1@1");

        var snapshot = supervisor.Snapshot();
        var incident = Assert.Single(snapshot.Incidents);
        Assert.Equal("double reported", incident.Summary);
    }

    [Fact]
    public async Task Fiber_failed_degrades_then_active_recovers_to_healthy()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        var attempts = 0;
        var handle = ctx.Plugin(Plugin.From(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("apply boom");
            }
        }));
        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        Assert.Equal(LifecycleHealthState.Degraded, supervisor.Snapshot().Health);

        // 该 fiber 随后重新激活成功（手动 restart 恢复）。
        await handle.RestartAsync();
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Healthy);
    }

    [Fact]
    public async Task Late_client_reads_faulted_state_from_snapshot()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        var fork = ctx.Fork();
        var cleanupFailure = new InvalidOperationException("integrity lost");
        fork.Scope.OnDispose(() => ValueTask.FromException(cleanupFailure));
        fork.Scope.RequestDispose();
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Faulted);

        // “稍晚连接的客户端”只读快照。
        var snapshot = supervisor.Snapshot();
        Assert.Equal(LifecycleHealthState.Faulted, snapshot.Health);
        Assert.Contains("integrity lost", snapshot.Incidents[^1].Summary, StringComparison.Ordinal);
        Assert.NotNull(snapshot.Incidents[^1].RequiredAction);
    }

    [Fact]
    public async Task Throwing_sink_does_not_break_supervision()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx, new ThrowingSink());

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("still recorded"),
            "cordis/plugin-activation:B#1@1");

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        Assert.Equal("still recorded", supervisor.Snapshot().Incidents[^1].Summary);
    }

    [Fact]
    public async Task Composition_rollback_failed_is_faulted_and_sticky()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        ctx.Events.EmitContained(
            CompositionUpdateEvents.Update,
            new CompositionUpdateFact
            {
                UpdateId = Guid.NewGuid(),
                Phase = CompositionUpdatePhase.RollbackFailed,
                Source = "web.yaml",
                Revision = 1,
                Generation = 1,
                Failure = new InvalidOperationException("restore failed"),
            });

        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Faulted);

        // 后续可恢复事故不会把 Faulted 洗回 Healthy。
        ctx.Events.EmitContained(
            CompositionUpdateEvents.Update,
            new CompositionUpdateFact
            {
                UpdateId = Guid.NewGuid(),
                Phase = CompositionUpdatePhase.RolledBack,
                Source = "web.yaml",
                Revision = 1,
                Generation = 1,
                Failure = new InvalidOperationException("candidate failed"),
            });

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 2);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
    }

    [Fact]
    public async Task Unmounting_the_supervisor_reclaims_its_subscriptions()
    {
        await using var ctx = new Context();
        var handle = ctx.Plugin(new LifecycleSupervisorPlugin());
        await handle.Completion;
        var supervisor = ctx.Require<ILifecycleSupervisor>();
        var incidents = 0;
        using var subscription = supervisor.Subscribe(ctx, _ =>
        {
            incidents++;
            return ValueTask.CompletedTask;
        });

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("before unmount"),
            "cordis/plugin-activation:C#1@1");
        await UntilAsync(() => incidents == 1);

        await handle.DisposeAsync();

        // 卸载后不再有活的监听：不会向已回收的 supervisor 投递。
        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("after unmount"),
            "cordis/plugin-activation:C#2@1");
        await Task.Delay(100);
        Assert.Equal(1, incidents);
        Assert.False(ctx.Has<ILifecycleSupervisor>());
    }

    [Fact]
    public async Task Optional_nested_plugin_failure_is_supervised()
    {
        // #155：显式 optional mount 允许父成功，但失败仍在 supervisor 快照中可见。
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        var parent = ctx.Plugin(Plugin.From(nested =>
        {
            nested.Plugin(Plugin.From(_ => throw new InvalidOperationException("nested boom")),
                PluginMountPolicy.Optional);
        }));
        await parent.Completion;

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        var snapshot = supervisor.Snapshot();
        // 同一失败经 internal/error 与 fiber-status 双路径到达：恰好一个事故，
        // 来源是二者之一（取决于到达顺序）。
        var incident = snapshot.Incidents.Single(i =>
            i.Source.StartsWith("cordis/plugin-activation:", StringComparison.Ordinal)
            || i.Source.StartsWith("cordis/fiber:", StringComparison.Ordinal));
        Assert.Contains("nested boom", incident.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pending_degrades_and_clean_disposed_clears_the_fiber_condition()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var fiberId = "pending#1";

        ctx.Events.EmitContained(FiberLifecycleEvents.Status, Fact(fiberId, 1, FiberPhase.Pending));
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Degraded);

        ctx.Events.EmitContained(FiberLifecycleEvents.Status, Fact(fiberId, 1, FiberPhase.Disposed));
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Healthy);
    }

    [Fact]
    public async Task Disposed_with_failure_records_faulted_and_remains_sticky()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var fiberId = "disposed#1";

        ctx.Events.EmitContained(
            FiberLifecycleEvents.Status,
            Fact(fiberId, 2, FiberPhase.Disposed, new InvalidOperationException("dispose failed")));
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Faulted);

        ctx.Events.EmitContained(FiberLifecycleEvents.Status, Fact(fiberId, 2, FiberPhase.Disposed));
        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
    }

    [Fact]
    public async Task Reused_exception_across_generations_records_distinct_correlations()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var failure = new InvalidOperationException("reused");

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            failure,
            "cordis/plugin-activation:fiber#1@1",
            new LifecycleCorrelation(
                "incident-1", LifecycleIdentityKind.Fiber, "fiber#1", 1,
                LifecycleOperationKind.Activation));
        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            failure,
            "cordis/plugin-activation:fiber#1@2",
            new LifecycleCorrelation(
                "incident-2", LifecycleIdentityKind.Fiber, "fiber#1", 2,
                LifecycleOperationKind.Activation));

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 2);
        var incidents = supervisor.Snapshot().Incidents;
        Assert.Equal(["incident-1", "incident-2"], incidents.Select(x => x.CorrelationId));
    }

    [Fact]
    public async Task Correlated_service_start_escalates_to_startup_fault_without_duplicate_history()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var failure = new InvalidOperationException("startup service failed");
        var correlation = new LifecycleCorrelation(
            "startup-1", LifecycleIdentityKind.Startup, "root", 1);

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            failure,
            "service/start",
            correlation with { Operation = LifecycleOperationKind.ServiceStart });
        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            failure,
            "cordis/startup",
            correlation with { Operation = LifecycleOperationKind.Startup });

        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Faulted);
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(LifecycleSeverity.Faulted, incident.Severity);
        Assert.Equal("startup-1", incident.CorrelationId);
    }

    [Fact]
    public async Task Non_fiber_degraded_condition_affects_current_health()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("service unavailable"),
            "service/start",
            new LifecycleCorrelation(
                "service-1", LifecycleIdentityKind.Service, "service#7", 7,
                LifecycleOperationKind.ServiceStart));

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        Assert.Equal(LifecycleSeverity.Degraded, supervisor.Snapshot().Incidents[^1].Severity);
        Assert.Equal(LifecycleHealthState.Degraded, supervisor.Snapshot().Health);
    }

    private sealed class FailingStartupService(Context context) : CordisService(context)
    {
        public override ValueTask StartAsync()
            => throw new InvalidOperationException("service startup failed");
    }

    private sealed class RetryableService(Context context, TaskCompletionSource startedTcs) : CordisService(context)
    {
        private static int s_attempts;
        public static void Reset() => s_attempts = 0;

        public override ValueTask StartAsync()
        {
            if (Interlocked.Increment(ref s_attempts) == 1)
            {
                throw new InvalidOperationException("initial startup failed");
            }

            startedTcs.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Service_start_failure_in_child_scope_recovers_when_scope_disposed()
    {
        // #418：子 scope 里构造 StartAsync 抛异常的 CordisService → Degraded；回收子 scope → Healthy
        await using var ctx = new Context();
        await ctx.StartAsync();
        var supervisor = await MountAsync(ctx);

        var child = ctx.Fork();
        _ = new FailingStartupService(child);

        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Degraded);

        // 回收包含失败 service 的子 scope，service 实例不复存在，健康度恢复为 Healthy
        await child.DisposeAsync();

        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Healthy);
    }

    [Fact]
    public async Task Disposing_unrelated_scope_does_not_clear_service_condition_in_other_scope()
    {
        // #418：回收一个无关的 scope，不会清掉别的 scope 里的 service condition
        await using var ctx = new Context();
        await ctx.StartAsync();
        var supervisor = await MountAsync(ctx);

        var failingScope = ctx.Fork();
        _ = new FailingStartupService(failingScope);

        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Degraded);

        // 回收一个无关的独立子 scope
        var unrelatedScope = ctx.Fork();
        await unrelatedScope.DisposeAsync();

        // 验证健康状态仍然保持 Degraded
        Assert.Equal(LifecycleHealthState.Degraded, supervisor.Snapshot().Health);

        // 只有回收包含该 service 的 scope 时才恢复
        await failingScope.DisposeAsync();
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Healthy);
    }

    [Fact]
    public async Task Unowned_transient_error_records_degraded_incident_without_degraded_health()
    {
        // #418：不带 correlation 的 EmitContained(LifecycleEvents.Error, ex, "some/label")
        // 会记录一条严重度为 Degraded 的 incident，但 Health 保持 Healthy。
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        var transientError = new InvalidOperationException("unowned transient glitch");
        ctx.Events.EmitContained(LifecycleEvents.Error, transientError, "transient/worker");

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(LifecycleSeverity.Degraded, incident.Severity);
        Assert.Equal("transient/worker", incident.Source);

        // 聚合健康状态保持 Healthy，因为无主瞬时失败不进入粘滞 degraded condition
        Assert.Equal(LifecycleHealthState.Healthy, supervisor.Snapshot().Health);
    }

    [Fact]
    public async Task Service_republished_or_restarted_clears_degraded_condition()
    {
        // #418：同 key 服务重新发布/启动成功后条件解除（Devin 的 RecoverService 路径）
        RetryableService.Reset();
        await using var ctx = new Context();
        await ctx.StartAsync();
        var supervisor = await MountAsync(ctx);

        var child1 = ctx.Fork();
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = new RetryableService(child1, startedTcs);

        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Degraded);

        // 新实例以相同服务实现类型在另一个子 scope 重新发布并启动成功
        var child2 = ctx.Fork();
        _ = new RetryableService(child2, startedTcs);
        await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Healthy);
    }

    [Fact]
    public async Task Service_incident_snapshot_preserves_detached_identity_and_generation()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        const string identity = "example.contract#scope41";

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("service cleanup failed"),
            "cordis/service-dispose:opaque-source",
            new LifecycleCorrelation(
                "service-dispose-41",
                LifecycleIdentityKind.ServiceRegistration,
                identity,
                41,
                LifecycleOperationKind.Dispose));

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(identity, incident.ServiceId);
        Assert.Equal(41, incident.ServiceGeneration);
        Assert.Null(incident.FiberId);
        Assert.Null(incident.FiberGeneration);
        Assert.Null(incident.UpdateId);
        Assert.All(
            typeof(LifecycleIncident).GetProperties(BindingFlags.Instance | BindingFlags.Public),
            property => Assert.True(
                IsDetachedFactType(property.PropertyType),
                $"{property.Name} exposes live authority/type field {property.PropertyType}."));
    }

    [Fact]
    public async Task Fiber_and_composition_incidents_keep_their_detached_metadata_unambiguous()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        const string fiberId = "fiber#detached";
        var updateId = Guid.ParseExact("0123456789abcdef0123456789abcdef", "N");

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("fiber failed"),
            "unparseable-fiber-source",
            new LifecycleCorrelation(
                "fiber-detached",
                LifecycleIdentityKind.Fiber,
                fiberId,
                9,
                LifecycleOperationKind.Activation));
        ctx.Events.EmitContained(
            CompositionUpdateEvents.Update,
            new CompositionUpdateFact
            {
                UpdateId = updateId,
                Phase = CompositionUpdatePhase.RolledBack,
                Source = "web.yaml",
                Revision = 1,
                Generation = 13,
                Failure = new InvalidOperationException("candidate failed"),
            });

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 2);
        var incidents = supervisor.Snapshot().Incidents;
        var fiber = Assert.Single(incidents, incident => incident.CorrelationId == "fiber-detached");
        Assert.Equal(fiberId, fiber.FiberId);
        Assert.Equal(9, fiber.FiberGeneration);
        Assert.Null(fiber.ServiceId);
        Assert.Null(fiber.ServiceGeneration);
        Assert.Null(fiber.UpdateId);

        var composition = Assert.Single(
            incidents,
            incident => incident.CorrelationId == updateId.ToString("N"));
        Assert.Equal(updateId, composition.UpdateId);
        Assert.Null(composition.FiberId);
        Assert.Null(composition.FiberGeneration);
        Assert.Null(composition.ServiceId);
        Assert.Null(composition.ServiceGeneration);
    }

    [Fact]
    public async Task Composition_correlation_preserves_update_id_without_parsing_source()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var updateId = Guid.ParseExact("0123456789abcdef0123456789abcdef", "N");

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("composition cleanup failed"),
            "opaque composition source",
            new LifecycleCorrelation(
                "composition-cleanup",
                LifecycleIdentityKind.Composition,
                updateId.ToString("N"),
                12,
                LifecycleOperationKind.Dispose));

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(updateId, incident.UpdateId);
        Assert.Null(incident.FiberId);
        Assert.Null(incident.FiberGeneration);
        Assert.Null(incident.ServiceId);
        Assert.Null(incident.ServiceGeneration);
    }

    [Fact]
    public async Task Unknown_observer_failure_is_degraded_not_faulted()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("observer failed"),
            "projection/update",
            new LifecycleCorrelation(
                "observer-1", LifecycleIdentityKind.Observer, "projection", 3));

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        Assert.Equal(LifecycleSeverity.Degraded, supervisor.Snapshot().Incidents[^1].Severity);
        // #418 语义变更：观察者操作事故无生命周期 owner 可供回收解除，只记 incident 流，不进粘滞 degraded condition，聚合健康保持 Healthy
        Assert.Equal(LifecycleHealthState.Healthy, supervisor.Snapshot().Health);
    }

    [Fact]
    public async Task Incident_listeners_are_contained_and_receive_monotonic_order_under_concurrency()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var received = new List<long>();
        var listenerGate = new object();
        using var throwing = supervisor.Subscribe(ctx, _ =>
            ValueTask.FromException(new InvalidOperationException("listener broken")));
        using var recording = supervisor.Subscribe(ctx, incident =>
        {
            lock (listenerGate)
            {
                received.Add(incident.Seq);
            }

            return ValueTask.CompletedTask;
        });

        await Task.WhenAll(Enumerable.Range(0, 64).Select(index => Task.Run(() =>
            ctx.Events.EmitContained(
                LifecycleEvents.Error,
                new InvalidOperationException($"failure-{index}"),
                "observer/concurrent",
                new LifecycleCorrelation(
                    $"concurrent-{index}",
                    LifecycleIdentityKind.Observer,
                    $"observer-{index}",
                    index)))));
        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 64);
        await UntilAsync(() =>
        {
            lock (listenerGate)
            {
                return received.Count >= 64;
            }
        });

        var history = supervisor.Snapshot().Incidents.Select(x => x.Seq).ToArray();
        long[] increments;
        lock (listenerGate)
        {
            increments = [.. received];
        }

        Assert.Equal(history.Order(), history);
        Assert.Equal(history, increments);
    }

    [Fact]
    public async Task Blocked_subscriber_does_not_block_other_targets_or_bounded_teardown()
    {
        var ctx = new Context();
        var sinkReceived = new TaskCompletionSource<long>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = await MountAsync(
            ctx,
            new DelegateLifecycleLogSink(incident =>
            {
                if (incident.Seq == 2)
                {
                    sinkReceived.TrySetResult(incident.Seq);
                }

                return ValueTask.CompletedTask;
            }));
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var healthyReceived = new TaskCompletionSource<long>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocked = supervisor.Subscribe(ctx, incident =>
        {
            blockedStarted.TrySetResult();
            return new ValueTask(blocker.Task);
        });
        using var healthy = supervisor.Subscribe(ctx, incident =>
        {
            if (incident.Seq == 2)
            {
                healthyReceived.TrySetResult(incident.Seq);
            }

            return ValueTask.CompletedTask;
        });

        RecordObserver(ctx, 1);
        await blockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        RecordObserver(ctx, 2);

        Assert.Equal(2, await healthyReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, await sinkReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Bounded_overflow_keeps_authoritative_history_advancing()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<long>();
        using var subscription = supervisor.Subscribe(ctx, incident =>
        {
            lock (delivered)
            {
                delivered.Add(incident.Seq);
            }

            started.TrySetResult();
            return new ValueTask(blocker.Task);
        });

        RecordObserver(ctx, 1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var index = 2; index <= 1_000; index++)
        {
            RecordObserver(ctx, index);
        }

        var snapshot = supervisor.Snapshot();
        Assert.Equal(100, snapshot.Incidents.Count);
        Assert.Equal(901, snapshot.Incidents[0].Seq);
        Assert.Equal(1_000, snapshot.Incidents[^1].Seq);

        blocker.TrySetResult();
        await UntilAsync(() =>
        {
            lock (delivered)
            {
                return delivered.LastOrDefault() == 1_000;
            }
        });
        lock (delivered)
        {
            Assert.InRange(delivered.Count, 2, 66);
            Assert.Equal(delivered.Order(), delivered);
        }
    }

    [Fact]
    public async Task Incomplete_external_task_does_not_retain_detached_handler_owner()
    {
        var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerReference = SubscribeCollectibleOwner(supervisor, ctx, callback.Task, started);

        RecordObserver(ctx, 1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await CollectAsync(ownerReference);

        Assert.False(callback.Task.IsCompleted);
        Assert.False(ownerReference.IsAlive);
    }

    [Fact]
    public async Task Fault_after_disposal_is_reported_to_final_fallback()
    {
        var listener = new CapturingTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            var ctx = new Context();
            var supervisor = await MountAsync(ctx);
            var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = supervisor.Subscribe(ctx, _ =>
            {
                started.TrySetResult();
                return new ValueTask(callback.Task);
            });

            RecordObserver(ctx, 1);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            callback.TrySetException(new InvalidOperationException("late callback failure"));

            await UntilAsync(() => listener.Contains("late callback failure"));
        }
        finally
        {
            Trace.Listeners.Remove(listener);
            listener.Dispose();
        }
    }

    [Fact]
    public async Task Scope_teardown_clears_queued_listener_delegate_references()
    {
        var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerReference = SubscribeCollectibleOwner(supervisor, ctx, blocker.Task, started);

        RecordObserver(ctx, 1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        RecordObserver(ctx, 2);

        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        blocker.TrySetResult();
        await CollectAsync(ownerReference);

        Assert.False(ownerReference.IsAlive);
    }

    [Fact]
    public async Task Blocked_sink_does_not_block_subscribers()
    {
        await using var ctx = new Context();
        var sinkBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sinkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = await MountAsync(
            ctx,
            new DelegateLifecycleLogSink(incident =>
            {
                sinkStarted.TrySetResult();
                return new ValueTask(sinkBlocker.Task);
            }));
        var received = new TaskCompletionSource<long>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = supervisor.Subscribe(ctx, incident =>
        {
            if (incident.Seq == 2)
            {
                received.TrySetResult(incident.Seq);
            }

            return ValueTask.CompletedTask;
        });

        RecordObserver(ctx, 1);
        await sinkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        RecordObserver(ctx, 2);

        Assert.Equal(2, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Scope_bound_subscription_is_removed_with_its_owner()
    {
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var owner = ctx.Fork();
        var incidents = 0;
        _ = supervisor.Subscribe(owner, _ =>
        {
            incidents++;
            return ValueTask.CompletedTask;
        });

        await owner.DisposeAsync();
        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("after owner dispose"),
            "observer/after-owner",
            new LifecycleCorrelation("after-owner", LifecycleIdentityKind.Observer, "owner", 1));
        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);

        Assert.Equal(0, incidents);
    }

    [Fact]
    public async Task Delegate_sink_awaits_the_supplied_callback()
    {
        await using var ctx = new Context();
        var logged = new TaskCompletionSource<LifecycleIncident>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new DelegateLifecycleLogSink(incident =>
        {
            logged.TrySetResult(incident);
            return ValueTask.CompletedTask;
        });
        _ = await MountAsync(ctx, sink);

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("delegated"),
            "observer/sink",
            new LifecycleCorrelation("sink-1", LifecycleIdentityKind.Observer, "sink", 1));

        Assert.Equal("delegated", (await logged.Task.WaitAsync(TimeSpan.FromSeconds(5))).Summary);
    }

    [Fact]
    public async Task Package_and_artifact_failures_record_incident_without_sticky_condition()
    {
        // S001：Package/Artifact 等无 owner 恢复缝的 kind 只记 incident，
        // 不挂粘滞 degraded 条件——否则任何 Recover* 都清不掉（单向棘轮）。
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("package define failed"),
            "dynamic-package:pkg1",
            new LifecycleCorrelation(
                "pkg-inc-1", LifecycleIdentityKind.Package, "runner:pkg1", 3,
                LifecycleOperationKind.Activation));
        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("artifact reload failed"),
            "hmr:foo.csx",
            new LifecycleCorrelation(
                "art-inc-1", LifecycleIdentityKind.Artifact, "watcher:foo.csx", 0,
                LifecycleOperationKind.Activation));

        var snapshot = supervisor.Snapshot();
        Assert.Equal(2, snapshot.Incidents.Count);
        Assert.All(snapshot.Incidents, i => Assert.Equal(LifecycleSeverity.Degraded, i.Severity));
        Assert.Equal(LifecycleHealthState.Healthy, snapshot.Health);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Upgrade_after_history_eviction_re_registers_as_new_incident()
    {
        // S002：事故被 history 容量淘汰后再升级，按同一 correlationId 的
        // 新事故重登记（新 seq 追加）——快照里找得到致因条目，投递的 seq
        // 保持单调（不重投已被淘汰的旧 seq）。
        await using var ctx = new Context();
        var sink = new CapturingSink();
        var supervisor = await MountAsync(ctx, sink);

        ObserverError(ctx, "c0", LifecycleOperationKind.Observer);
        for (var index = 0; index < 110; index++)
        {
            ObserverError(ctx, $"n{index}", LifecycleOperationKind.Observer);
        }

        Assert.DoesNotContain(supervisor.Snapshot().Incidents, i => i.CorrelationId == "c0");

        ObserverError(ctx, "c0", LifecycleOperationKind.Dispose);

        var snapshot = supervisor.Snapshot();
        Assert.Equal(LifecycleHealthState.Faulted, snapshot.Health);
        var upgraded = Assert.Single(snapshot.Incidents, i => i.CorrelationId == "c0");
        Assert.Equal(LifecycleSeverity.Faulted, upgraded.Severity);
        Assert.Equal(snapshot.Incidents[^1].Seq, upgraded.Seq);

        await UntilAsync(() =>
            sink.Logged.Any(i => i.CorrelationId == "c0" && i.Severity == LifecycleSeverity.Faulted));
        var delivered = sink.Logged.Select(i => i.Seq).ToArray();
        Assert.Equal(delivered.Order(), delivered);
    }

    [Fact]
    public async Task Restart_failure_reports_single_incident_for_the_fiber()
    {
        // S003：RequestRestart 失败经 alarm 与 fiber-status 两路上报，
        // 共享 `fiber:{id}@{gen}` incidentId → history 恰好一条事故。
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var applyFailure = new InvalidOperationException("restart apply failed");
        var attempts = 0;
        var handle = ctx.Plugin(Plugin.From(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 2)
            {
                throw applyFailure;
            }
        }));
        await handle.Completion;

        var alarmSeen = new TaskCompletionSource<LifecycleCorrelation>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var errorSub = ctx.On(LifecycleEvents.Error, args =>
        {
            if (args is [_, string source, LifecycleCorrelation correlation, ..]
                && source.StartsWith("cordis/plugin-restart:", StringComparison.Ordinal))
            {
                alarmSeen.TrySetResult(correlation);
            }

            return new ValueTask<object?>((object?)null);
        });
        var factSeen = new TaskCompletionSource<FiberStatusFact>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var statusSub = ctx.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact =>
        {
            if (fact.FiberId == handle.FiberId && fact.Phase == FiberPhase.Failed)
            {
                factSeen.TrySetResult(fact);
            }
        });

        handle.RequestRestart();

        var alarmCorrelation = await alarmSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var fact = await factSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal($"fiber:{handle.FiberId}@{fact.Generation}", alarmCorrelation.IncidentId);

        await UntilAsync(() =>
            supervisor.Snapshot().Incidents.Count(i => i.FiberId == handle.FiberId) >= 1);
        // 两路报告都落地后仍只有一条（等一拍让迟到的第二路也可能落账）。
        await Task.Delay(100);
        Assert.Single(supervisor.Snapshot().Incidents, i => i.FiberId == handle.FiberId);
    }

    [Fact]
    public async Task Readded_condition_survives_capacity_eviction_after_recovery()
    {
        // S004：RecoverService 回收条件时同步摘除淘汰队列死条目；同
        // conditionId 重报后，队列凑满淘汰不再误删新的活登记（幽灵淘汰）。
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var svcIdentity = $"{typeof(FakeService).FullName}#scope1";
        var fillName = typeof(FillService).FullName!;

        ServiceError(ctx, "s004-t1", svcIdentity, 1);
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Degraded);

        // 同 key 服务重新发布 → 条件回收；旧实现把死条目留在淘汰队列。
        await ctx.Events.EmitAsync(LifecycleEvents.Service, typeof(FakeService));
        await UntilAsync(() => supervisor.Snapshot().Health == LifecycleHealthState.Healthy);

        // 同 conditionId 重报 → 活登记。
        ServiceError(ctx, "s004-t2", svcIdentity, 1);
        // 255 条其它条件把淘汰队列凑满——旧实现此刻弹出死条目并误删活登记。
        for (var index = 0; index < 255; index++)
        {
            ServiceError(ctx, $"s004-f{index}", $"{fillName}#scope2:{index}", 2);
        }

        // 回收全部 filler 条件后，重报的 svc 条件必须仍粘滞。
        await ctx.Events.EmitAsync(LifecycleEvents.Service, typeof(FillService));
        Assert.Equal(LifecycleHealthState.Degraded, supervisor.Snapshot().Health);
    }

    [Fact]
    public async Task Legacy_dispose_source_match_is_case_insensitive()
    {
        // notes #2：legacy 分类器的 "dispose" 子串判定不区分大小写——
        // 大写 Dispose 的回收失败同样判 Faulted。
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException("dispose failed"),
            "cordis/Dispose:opaque");

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        Assert.Equal(LifecycleSeverity.Faulted, supervisor.Snapshot().Incidents[^1].Severity);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
    }

    [Fact]
    public async Task Cleanup_integrity_failure_detected_through_single_wrappers()
    {
        // notes #3：cleanup-integrity 判定递归普通 InnerException 链——
        // 非 Aggregate 单层包装同样判 Faulted。
        await using var ctx = new Context();
        var supervisor = await MountAsync(ctx);
        var apply = new PluginApplyException(
            Plugin.From(_ => { }),
            new InvalidOperationException("apply failed"),
            cleanupFailed: true);

        ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new TargetInvocationException(apply),
            "cordis/plugin-activation:f#1@1",
            new LifecycleCorrelation(
                "wrapped-1", LifecycleIdentityKind.Fiber, "f#1", 1,
                LifecycleOperationKind.Activation));

        await UntilAsync(() => supervisor.Snapshot().Incidents.Count >= 1);
        Assert.Equal(LifecycleSeverity.Faulted, supervisor.Snapshot().Incidents[^1].Severity);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
    }

    private sealed class FakeService;

    private sealed class FillService;

    private static void ServiceError(Context ctx, string incidentId, string identity, long generation)
        => ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException($"{incidentId} failed"),
            "service/start",
            new LifecycleCorrelation(
                incidentId, LifecycleIdentityKind.Service, identity, generation,
                LifecycleOperationKind.ServiceStart));

    private static void ObserverError(Context ctx, string incidentId, LifecycleOperationKind operation)
        => ctx.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException($"{incidentId} failed"),
            $"observer/{incidentId}",
            new LifecycleCorrelation(
                incidentId, LifecycleIdentityKind.Observer, $"obs-{incidentId}", 0, operation));

    private static FiberStatusFact Fact(
        string fiberId,
        long generation,
        FiberPhase phase,
        Exception? failure = null)
        => new()
        {
            FiberId = fiberId,
            PluginTypeName = "test-plugin",
            Generation = generation,
            Phase = phase,
            Failure = failure,
        };

    private static void RecordObserver(Context context, int index)
        => context.Events.EmitContained(
            LifecycleEvents.Error,
            new InvalidOperationException($"delivery-{index}"),
            "observer/delivery",
            new LifecycleCorrelation(
                $"delivery-{index}",
                LifecycleIdentityKind.Observer,
                $"delivery-{index}",
                index));

    private static bool IsDetachedFactType(Type type)
    {
        var valueType = Nullable.GetUnderlyingType(type) ?? type;
        return valueType == typeof(string)
            || valueType == typeof(long)
            || valueType == typeof(DateTimeOffset)
            || valueType == typeof(Guid)
            || valueType.IsEnum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SubscribeCollectibleOwner(
        ILifecycleSupervisor supervisor,
        Context context,
        Task callback,
        TaskCompletionSource started)
    {
        var owner = new DeliveryOwner(callback, started);
        var reference = new WeakReference(owner);
        _ = supervisor.Subscribe(context, owner.Handle);
        return reference;
    }

    [Fact]
    public async Task Loop_failure_enters_real_supervision_incident()
    {
        // #579：常驻循环失败不只发 internal/error，还要进入 Cordis.Supervision 的事故历史。
        // RED：Loop.cs 里 ReportFailure 若不发 LifecycleEvents.Error（或丢 correlation），
        // supervisor.Snapshot().Incidents 不会有对应条目。
        await using var ctx = new Context();
        var sink = new CapturingSink();
        var supervisor = await MountAsync(ctx, sink);

        var failure = new InvalidOperationException("resident loop failed");
        var handle = ctx.Loop(
            "supervised-loop",
            _ => ValueTask.FromException(failure),
            new LoopOptions { RestartOnFailure = false });

        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await UntilAsync(() => supervisor.Snapshot().Incidents.Any(i => i.Source.Contains("cordis/loop:supervised-loop", StringComparison.Ordinal)));

        var incident = Assert.Single(
            supervisor.Snapshot().Incidents,
            i => i.Source.Contains("cordis/loop:supervised-loop", StringComparison.Ordinal));
        Assert.Contains("resident loop failed", incident.Summary, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(incident.CorrelationId));
    }

    private static async Task CollectAsync(WeakReference reference)
    {
        for (var attempt = 0; attempt < 100 && reference.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "condition was not met within the bounded wait");
    }
}
