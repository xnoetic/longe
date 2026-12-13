namespace Cordis.Tests;

/// <summary>#67：可观察 fiber phase/status 事实流。</summary>
public class FiberStatusTests
{
    private sealed class Recorder : IDisposable
    {
        public readonly List<FiberStatusFact> Facts = [];
        private readonly IDisposable _subscription;

        public Recorder(Context context)
        {
            _subscription = context.On<FiberStatusFact>(
                FiberLifecycleEvents.Status,
                fact => Facts.Add(fact));
        }

        public List<FiberPhase> PhasesOf(string fiberId)
            => Facts.Where(fact => fact.FiberId == fiberId).Select(fact => fact.Phase).ToList();

        public void Dispose() => _subscription.Dispose();
    }

    private sealed class Greeter : Plugin
    {
        public int Applies;

        protected override void Apply(Context context) => Applies++;
    }

    private sealed class NeedsService(Type[] inject) : Plugin
    {
        public override IReadOnlyList<Type> Inject => inject;

        protected override void Apply(Context context)
        {
        }
    }

    private sealed class ThrowingPlugin : Plugin
    {
        protected override void Apply(Context context) => throw new InvalidOperationException("apply boom");
    }

    private sealed class Counter;

    [Fact]
    public async Task Successful_mount_reports_loading_then_active_in_order()
    {
        var context = new Context();
        var recorder = new Recorder(context);
        var handle = context.Plugin(new Greeter());
        await handle.AwaitSettledAsync();

        Assert.Equal([FiberPhase.Loading, FiberPhase.Active], recorder.PhasesOf(handle.FiberId));
        var active = recorder.Facts.Single(fact => fact.FiberId == handle.FiberId && fact.Phase == FiberPhase.Active);
        Assert.Null(active.Failure);
        Assert.Equal(1, active.Generation);
        recorder.Dispose();
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Pending_plugin_reports_pending_before_activation()
    {
        var context = new Context();
        var recorder = new Recorder(context);
        var handle = context.Plugin(new NeedsService([typeof(Counter)]));
        await handle.AwaitSettledAsync();

        Assert.Equal([FiberPhase.Pending], recorder.PhasesOf(handle.FiberId));

        context.Provide(new Counter());
        await handle.AwaitSettledAsync();
        Assert.Equal(
            [FiberPhase.Pending, FiberPhase.Loading, FiberPhase.Active],
            recorder.PhasesOf(handle.FiberId));
        recorder.Dispose();
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Failed_apply_reports_failed_with_reason()
    {
        var context = new Context();
        var recorder = new Recorder(context);
        var handle = context.Plugin(new ThrowingPlugin());
        await Assert.ThrowsAsync<PluginApplyException>(() => handle.AwaitSettledAsync().AsTask());

        Assert.Equal([FiberPhase.Loading, FiberPhase.Failed], recorder.PhasesOf(handle.FiberId));
        var failed = recorder.Facts.Single(fact => fact.FiberId == handle.FiberId && fact.Phase == FiberPhase.Failed);
        Assert.IsType<PluginApplyException>(failed.Failure);
        recorder.Dispose();
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Restart_reports_unloading_then_reactivation_with_new_generation()
    {
        var context = new Context();
        var recorder = new Recorder(context);
        var greeter = new Greeter();
        var handle = context.Plugin(greeter);
        await handle.AwaitSettledAsync();
        await handle.RestartAsync();
        await handle.AwaitSettledAsync();

        Assert.Equal(
        [
            FiberPhase.Loading,
            FiberPhase.Active,
            FiberPhase.Unloading,
            FiberPhase.Loading,
            FiberPhase.Active,
        ], recorder.PhasesOf(handle.FiberId));
        var generations = recorder.Facts
            .Where(fact => fact.FiberId == handle.FiberId && fact.Phase == FiberPhase.Active)
            .Select(fact => fact.Generation)
            .ToArray();
        Assert.Equal([1L, 2L], generations);
        Assert.Equal(2, greeter.Applies);
        recorder.Dispose();
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Disposal_reports_unloading_then_disposed()
    {
        var context = new Context();
        var recorder = new Recorder(context);
        var handle = context.Plugin(new Greeter());
        await handle.AwaitSettledAsync();

        await handle.DisposeAsync();
        Assert.Equal(
            [FiberPhase.Loading, FiberPhase.Active, FiberPhase.Unloading, FiberPhase.Disposed],
            recorder.PhasesOf(handle.FiberId));
        recorder.Dispose();
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Stale_pending_after_disposal_is_rejected_by_the_handle()
    {
        // #1223 复审 #35：`Registry.Track` 的启动委托先判定 `handle.Pending is not null`，再调用
        // `EmitStatus(Pending)`；两步之间 handle 可能已完成 unmount（Disposed 事实已投递）。
        // 这里确定性地复现「判定通过 → unmount 完成 → 迟到投递 Pending」的交错。
        var context = new Context();
        var recorder = new Recorder(context);
        var parent = context.Fork();
        var handle = new PluginHandle(parent, new NeedsService([typeof(Counter)]), null);
        _ = context.Registry.Track(handle);
        Assert.NotNull(handle.Pending);

        await handle.DisposeAsync();
        Assert.Equal(PluginRowPhase.Disposed, handle.Phase);
        var before = recorder.PhasesOf(handle.FiberId);
        Assert.Equal(FiberPhase.Disposed, before[^1]);

        handle.EmitStatus(FiberPhase.Pending);

        Assert.Equal(PluginRowPhase.Disposed, handle.Phase);
        Assert.Equal(before, recorder.PhasesOf(handle.FiberId));
        recorder.Dispose();
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Reentrant_status_emission_from_a_listener_is_delivered_after_the_current_fact()
    {
        // #1223 复审 #35：状态事实的投递顺序必须是决定顺序。修复前监听器里重入触发的发射
        // 会立刻投递给其它监听器，插到正在派发的事实之前——`RequestRestart` 的同步前缀
        // （`ReconcileAsync` → `DeactivateCoreAsync` → `EmitStatus(Unloading)`）正是这条路径。
        var context = new Context();
        var phases = new List<FiberPhase>();
        PluginHandle? handle = null;
        // 触发监听器先注册：它在 recorder 之前运行，能在 Unloading 事实还没被记录时重入。
        using var trigger = context.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact =>
        {
            if (fact.Phase == FiberPhase.Unloading)
            {
                handle!.EmitStatus(FiberPhase.Pending);
            }
        });
        using var recorder = context.On<FiberStatusFact>(
            FiberLifecycleEvents.Status,
            fact => phases.Add(fact.Phase));

        handle = context.Plugin(new Greeter());
        await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        handle.EmitStatus(FiberPhase.Unloading);

        Assert.Equal([FiberPhase.Loading, FiberPhase.Active, FiberPhase.Unloading, FiberPhase.Pending], phases);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Status_listener_failures_do_not_break_activation()
    {
        var context = new Context();
        var errors = new List<Exception>();
        context.On<Exception, string>(LifecycleEvents.Error, (error, _) => errors.Add(error));
        context.On<FiberStatusFact>(
            FiberLifecycleEvents.Status,
            _ => throw new InvalidOperationException("projection boom"));

        var handle = context.Plugin(new Greeter());
        await handle.AwaitSettledAsync();

        Assert.True(handle.IsActive);
        Assert.Contains(errors, error => error.Message == "projection boom");
        await context.DisposeAsync();
    }
}
