namespace Cordis.Tests;

/// <summary>#161：Registry 只读快照——服务归属（provide/inject 图）与 fiber 激活桶。</summary>
public class RegistrySnapshotTests
{
    private interface IGreeter
    {
        string Hello();
    }

    private sealed class Greeter(string greeting = "hi") : IGreeter
    {
        public string Hello() => greeting;
    }

    private sealed class Counter;

    private sealed class GreeterPlugin : Plugin
    {
        protected override void Apply(Context context) => context.Provide<IGreeter>(new Greeter());
    }

    private sealed class SubForkProviderPlugin : Plugin
    {
        protected override void Apply(Context context)
        {
            // 插件在 apply 内再 fork 一层提供服务：归属仍应解析到本插件的 fiber。
            context.Fork().Provide<IGreeter>(new Greeter());
        }
    }

    private sealed class NeedsService(Type[] inject) : Plugin
    {
        public override IReadOnlyList<Type> Inject { get; } = inject;

        protected override void Apply(Context context)
        {
        }
    }

    private sealed class ThrowingPlugin : Plugin
    {
        protected override void Apply(Context context) => throw new InvalidOperationException("apply boom");
    }

    private sealed class ThrowingNeedsService(Type[] inject) : Plugin
    {
        public override IReadOnlyList<Type> Inject { get; } = inject;

        protected override void Apply(Context context) => throw new InvalidOperationException("apply boom");
    }

    [Fact]
    public async Task Service_snapshot_is_empty_on_a_fresh_context()
    {
        var ctx = new Context();
        Assert.Empty(ctx.Registry.SnapshotServices());
        Assert.Empty(ctx.Registry.SnapshotFibers());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Root_provided_service_reports_no_owner_fiber()
    {
        var ctx = new Context();
        ctx.Provide<IGreeter>(new Greeter());

        var entry = Assert.Single(ctx.Registry.SnapshotServices());
        Assert.Equal(typeof(IGreeter), entry.Key);
        Assert.True(entry.Published);
        Assert.Null(entry.OwnerFiberId);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Plugin_provided_service_reports_the_exact_fiber_generation()
    {
        var ctx = new Context();
        var handle = ctx.Plugin(new GreeterPlugin());
        await handle.AwaitSettledAsync();

        var snapshot = ctx.Registry.SnapshotRuntime();
        var fiber = Assert.Single(snapshot.Fibers);
        var entry = Assert.Single(snapshot.Services);
        Assert.Equal(typeof(IGreeter), entry.Key);
        Assert.Equal(handle.FiberId, entry.OwnerFiberId);
        Assert.Equal(fiber.DesiredGeneration, entry.OwnerFiberGeneration);
        Assert.Equal(fiber.CurrentGeneration, entry.OwnerFiberGeneration);
        Assert.True(entry.ServiceGeneration > 0);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Service_provided_from_a_sub_fork_still_attributes_to_the_plugin_fiber()
    {
        var ctx = new Context();
        var handle = ctx.Plugin(new SubForkProviderPlugin());
        await handle.AwaitSettledAsync();

        var entry = Assert.Single(ctx.Registry.SnapshotServices());
        Assert.Equal(handle.FiberId, entry.OwnerFiberId);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Removed_services_leave_the_snapshot()
    {
        var ctx = new Context();
        var registration = ctx.Provide<IGreeter>(new Greeter());
        Assert.Single(ctx.Registry.SnapshotServices());

        await registration.DisposeAsync();
        Assert.Empty(ctx.Registry.SnapshotServices());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Runtime_snapshot_is_detached_from_later_registry_changes()
    {
        var ctx = new Context();
        var before = ctx.Registry.SnapshotRuntime();
        ctx.Provide<IGreeter>(new Greeter());

        Assert.Empty(before.Fibers);
        Assert.Empty(before.Services);
        Assert.Single(ctx.Registry.SnapshotRuntime().Services);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Generation_advances_only_for_authoritative_registry_mutations()
    {
        var ctx = new Context();
        var initial = ctx.Registry.SnapshotRuntime();

        Assert.Same(initial, initial);
        Assert.Equal(initial.Generation, ctx.Registry.SnapshotRuntime().Generation);
        Assert.False(await ctx.RemoveAsync<IGreeter>());
        Assert.Equal(initial.Generation, ctx.Registry.SnapshotRuntime().Generation);

        var greeter = new Greeter();
        var registration = ctx.Provide<IGreeter>(greeter);
        await registration.Completion;
        var provided = ctx.Registry.SnapshotRuntime();
        Assert.True(provided.Generation > initial.Generation);

        await ctx.SetAsync<IGreeter>(greeter);
        Assert.Equal(provided.Generation, ctx.Registry.SnapshotRuntime().Generation);

        await ctx.SetAsync<IGreeter>(new Greeter("updated"));
        var updated = ctx.Registry.SnapshotRuntime();
        Assert.True(updated.Generation > provided.Generation);

        await registration.DisposeAsync();
        var removed = ctx.Registry.SnapshotRuntime();
        Assert.True(removed.Generation > updated.Generation);
        Assert.Empty(removed.Services);

        await registration.DisposeAsync();
        Assert.Equal(removed.Generation, ctx.Registry.SnapshotRuntime().Generation);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Fiber_snapshot_tracks_pending_active_and_missing_dependencies()
    {
        var ctx = new Context();
        var handle = ctx.Plugin(new NeedsService([typeof(Counter)]));
        await handle.AwaitSettledAsync();

        var pending = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(handle.FiberId, pending.FiberId);
        Assert.Equal(typeof(NeedsService).FullName, pending.PluginTypeName);
        Assert.Equal(FiberBucket.Pending, pending.Bucket);
        Assert.Equal(FiberPhase.Pending, pending.Phase);
        Assert.Equal(1, pending.DesiredGeneration);
        Assert.Equal(1, pending.CurrentGeneration);
        Assert.Equal([typeof(Counter)], pending.Inject);
        Assert.Equal([typeof(Counter)], pending.Missing);

        ctx.Provide(new Counter());
        await handle.AwaitSettledAsync();

        var active = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(FiberBucket.Active, active.Bucket);
        Assert.Equal(FiberPhase.Active, active.Phase);
        Assert.Equal(2, active.DesiredGeneration);
        Assert.Equal(2, active.CurrentGeneration);
        Assert.Empty(active.Missing);
        Assert.Equal([typeof(Counter)], active.Inject);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Pending_fiber_missing_drops_a_dependency_once_it_is_published()
    {
        var ctx = new Context();
        var handle = ctx.Plugin(new NeedsService([typeof(Counter), typeof(IGreeter)]));
        await handle.AwaitSettledAsync();
        Assert.Equal(2, Assert.Single(ctx.Registry.SnapshotFibers()).Missing.Count);

        ctx.Provide(new Counter());
        await handle.AwaitSettledAsync();

        var pending = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(FiberBucket.Pending, pending.Bucket);
        Assert.Equal([typeof(IGreeter)], pending.Missing);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Fiber_snapshot_reports_failed_after_apply_throws()
    {
        var ctx = new Context();
        var handle = ctx.Plugin(new ThrowingPlugin());
        await Assert.ThrowsAsync<PluginApplyException>(async () => await handle.AwaitSettledAsync());

        var failed = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(handle.FiberId, failed.FiberId);
        Assert.Equal(FiberBucket.Failed, failed.Bucket);
        Assert.Equal(FiberPhase.Failed, failed.Phase);
        Assert.Equal(failed.DesiredGeneration, failed.CurrentGeneration);
        Assert.NotNull(failed.Failure);
        Assert.Equal(typeof(PluginApplyException).FullName, failed.Failure.ExceptionTypeName);
        Assert.Contains("failed to apply", failed.Failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(failed.Missing);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Failed_fiber_re_pends_and_reports_missing_when_a_dependency_disappears()
    {
        var ctx = new Context();
        ctx.Provide(new Counter());
        var handle = ctx.Plugin(new ThrowingNeedsService([typeof(Counter)]));
        await Assert.ThrowsAsync<PluginApplyException>(async () => await handle.AwaitSettledAsync());

        var failed = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(FiberBucket.Failed, failed.Bucket);
        Assert.Empty(failed.Missing);

        // 依赖消失后失败 fiber 回到 pending 重评估；Missing 在任何非 active 桶都不为空转（#194）。
        Assert.True(await ctx.RemoveAsync<Counter>());

        var repended = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(FiberBucket.Pending, repended.Bucket);
        Assert.Equal([typeof(Counter)], repended.Missing);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Runtime_snapshot_never_mixes_a_published_service_with_non_active_owner_state()
    {
        var ctx = new Context();
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async context =>
        {
            context.Provide<IGreeter>(new Greeter());
            provided.TrySetResult();
            await releaseApply.Task;
        })));
        await provided.Task;

        var samples = new List<RegistryRuntimeSnapshot>();
        var sampling = Task.Run(async () =>
        {
            while (!handle.Completion.IsCompleted)
            {
                samples.Add(ctx.Registry.SnapshotRuntime());
                await Task.Yield();
            }

            samples.Add(ctx.Registry.SnapshotRuntime());
        });

        releaseApply.SetResult();
        await handle.AwaitSettledAsync();
        await sampling;

        Assert.NotEmpty(samples);
        Assert.All(samples, snapshot =>
        {
            var fiber = Assert.Single(snapshot.Fibers);
            var service = Assert.Single(snapshot.Services);
            Assert.Equal(handle.FiberId, fiber.FiberId);
            Assert.Equal(handle.FiberId, service.OwnerFiberId);
            if (service.Published)
            {
                Assert.Equal(FiberBucket.Active, fiber.Bucket);
                Assert.Equal(FiberPhase.Active, fiber.Phase);
                Assert.Equal(fiber.CurrentGeneration, service.OwnerFiberGeneration);
            }
            else
            {
                Assert.Equal(FiberPhase.Loading, fiber.Phase);
            }
        });
        Assert.Contains(samples, snapshot => Assert.Single(snapshot.Services).Published);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Disposed_fibers_leave_the_snapshot()
    {
        var ctx = new Context();
        var handle = ctx.Plugin(new GreeterPlugin());
        await handle.AwaitSettledAsync();
        Assert.Single(ctx.Registry.SnapshotFibers());

        await handle.DisposeAsync();
        Assert.Empty(ctx.Registry.SnapshotFibers());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Successful_terminal_cleanup_retry_removes_the_exact_retained_fiber_without_revival()
    {
        await using var ctx = new Context();
        var applies = 0;
        var cleanupRuns = 0;
        var handle = ctx.Plugin(Plugin.From(context =>
        {
            applies++;
            context.Effect(() =>
            {
                if (Interlocked.Increment(ref cleanupRuns) < 3)
                {
                    throw new InvalidOperationException("retry terminal cleanup");
                }
            });
        }));
        await handle.AwaitSettledAsync();

        await Assert.ThrowsAsync<AggregateException>(() => handle.DisposeAsync().AsTask());
        var retained = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(handle.FiberId, retained.FiberId);
        Assert.Equal(FiberBucket.Retiring, retained.Bucket);
        Assert.Equal(FiberPhase.Disposed, retained.Phase);

        await Assert.ThrowsAsync<AggregateException>(() => handle.RetryCleanupAsync().AsTask());
        Assert.Equal(handle.FiberId, Assert.Single(ctx.Registry.SnapshotFibers()).FiberId);

        var replacement = ctx.Plugin(Plugin.From(_ => applies++));
        await replacement.AwaitSettledAsync();
        Assert.Equal(2, ctx.Registry.SnapshotFibers().Count);

        await handle.RetryCleanupAsync();

        var surviving = Assert.Single(ctx.Registry.SnapshotFibers());
        Assert.Equal(replacement.FiberId, surviving.FiberId);
        Assert.Equal(FiberBucket.Active, surviving.Bucket);
        await handle.RestartAsync();
        Assert.Equal(2, applies);
        Assert.Equal(3, cleanupRuns);
        Assert.True(handle.IsDisposed);
        Assert.False(handle.IsActive);
    }
}
