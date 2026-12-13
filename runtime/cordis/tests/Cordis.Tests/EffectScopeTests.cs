using System.Reflection;
using Cordis;

namespace Cordis.Tests;

public class EffectScopeTests
{
    [Fact]
    public async Task Dispose_runs_children_then_own_disposers_in_lifo_order()
    {
        var ctx = new Context();
        var order = new List<string>();
        ctx.Effect(() => order.Add("first"));
        ctx.Effect(() => order.Add("second"));
        var fork = ctx.Fork();
        fork.Effect(() => order.Add("child"));

        await ctx.DisposeAsync();

        Assert.Equal(new[] { "child", "second", "first" }, order);
        Assert.True(ctx.Scope.IsDisposed);
        Assert.True(fork.Scope.IsDisposed);
    }

    [Fact]
    public async Task Disposing_a_fork_detaches_it_from_the_parent()
    {
        var ctx = new Context();
        var order = new List<string>();
        var fork = ctx.Fork();
        fork.Effect(() => order.Add("child"));
        ctx.Effect(() => order.Add("parent"));

        await fork.Scope.DisposeAsync();
        await ctx.DisposeAsync();

        Assert.Equal(new[] { "child", "parent" }, order);
    }

    [Fact]
    public async Task Scoped_listeners_are_removed_when_the_scope_is_disposed()
    {
        var ctx = new Context();
        var fork = ctx.Fork();
        var count = 0;
        fork.On("e", () => count++);

        await ctx.EmitAsync("e");
        await fork.Scope.DisposeAsync();
        await ctx.EmitAsync("e");

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Effect_registered_after_disposal_is_rejected_without_running()
    {
        var ctx = new Context();
        await ctx.DisposeAsync();

        var ran = false;
        Assert.Throws<ObjectDisposedException>(() => ctx.Effect(() => ran = true));

        Assert.False(ran);
        Assert.Equal(EffectScopeState.Disposed, ctx.Scope.State);
    }

    [Fact]
    public async Task Unloading_scope_rejects_effects_and_forks()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listenerRan = false;
        var pluginApplied = false;
        ctx.Effect(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
        });

        var disposal = ctx.DisposeAsync().AsTask();
        await cleanupStarted.Task;

        Assert.Equal(EffectScopeState.Unloading, ctx.Scope.State);
        Assert.Throws<ObjectDisposedException>(() => ctx.Effect(() => { }));
        Assert.Throws<ObjectDisposedException>(ctx.Fork);
        Assert.Throws<ObjectDisposedException>(() => ctx.On("late", () => listenerRan = true));
        Assert.Throws<ObjectDisposedException>(() => ctx.Plugin(Plugin.From(_ => pluginApplied = true)));
        await ctx.EmitAsync("late");
        Assert.False(listenerRan);
        Assert.False(pluginApplied);
        releaseCleanup.SetResult();
        await disposal;
        Assert.Equal(EffectScopeState.Disposed, ctx.Scope.State);
    }

    [Fact]
    public async Task Rejected_effect_registration_does_not_pollute_an_existing_disposal_outcome()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        ctx.Effect(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
            throw cleanupFailure;
        });

        var disposal = ctx.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        var registrationFailure = Record.Exception(
            () => ctx.Effect(() => throw new InvalidOperationException("rejected effect")));

        Assert.IsType<ObjectDisposedException>(registrationFailure);
        releaseCleanup.SetResult();

        var failure = await Assert.ThrowsAsync<AggregateException>(() => disposal);
        Assert.Single(
            failure.Flatten().InnerExceptions,
            error => ReferenceEquals(error, cleanupFailure));
        Assert.DoesNotContain(
            failure.Flatten().InnerExceptions,
            error => error.Message == "rejected effect");
    }

    [Fact]
    public async Task Forking_a_disposed_context_throws()
    {
        var ctx = new Context();
        await ctx.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(ctx.Fork);
    }

    [Fact]
    public async Task Scope_cancellation_token_is_cancelled_on_dispose()
    {
        var ctx = new Context();
        var fork = ctx.Fork();

        Assert.False(fork.Scope.Cancellation.IsCancellationRequested);
        await fork.Scope.DisposeAsync();

        Assert.True(fork.Scope.Cancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task Disposer_failures_are_aggregated_and_do_not_block_others()
    {
        var ctx = new Context();
        var ran = false;
        ctx.Effect(() => ran = true);
        ctx.Effect(() => throw new InvalidOperationException("bad disposer"));

        await Assert.ThrowsAsync<AggregateException>(() => ctx.DisposeAsync().AsTask());

        Assert.True(ran);
    }

    [Fact]
    public async Task Dispose_event_and_cancellation_failures_do_not_block_disposers()
    {
        var ctx = new Context();
        var ran = false;
        ctx.On(LifecycleEvents.Dispose, () =>
            throw new InvalidOperationException("dispose listener failed"));
        ctx.Scope.Cancellation.Register(() =>
            throw new InvalidOperationException("cancellation callback failed"));
        ctx.Effect(() => ran = true);

        var failure = await Assert.ThrowsAsync<AggregateException>(() => ctx.DisposeAsync().AsTask());

        Assert.True(ran);
        Assert.Equal(2, failure.InnerExceptions.Count);
    }

    [Fact]
    public async Task Concurrent_dispose_callers_wait_for_the_same_cleanup()
    {
        var ctx = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Effect(async () =>
        {
            entered.SetResult();
            await release.Task;
        });

        var first = ctx.DisposeAsync().AsTask();
        await entered.Task;
        var second = ctx.DisposeAsync().AsTask();

        Assert.False(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task Disposer_can_await_its_own_scope_disposal_without_deadlocking()
    {
        var ctx = new Context();
        ctx.Effect(async () => await ctx.DisposeAsync());

        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Child_disposer_can_await_ancestor_disposal_without_deadlocking()
    {
        var ctx = new Context();
        var child = ctx.Fork();
        child.Effect(async () => await ctx.DisposeAsync());

        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Child_cleanup_that_starts_ancestor_disposal_remains_joined_by_the_ancestor()
    {
        var ctx = new Context();
        var child = ctx.Fork();
        var ancestorRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Effect(async () =>
        {
            await ctx.DisposeAsync();
            ancestorRequested.SetResult();
            await releaseChild.Task;
        });

        var childDisposal = child.DisposeAsync().AsTask();
        await ancestorRequested.Task;
        var ancestorDisposal = ctx.DisposeAsync().AsTask();

        Assert.False(ancestorDisposal.IsCompleted);
        releaseChild.SetResult();
        await Task.WhenAll(childDisposal, ancestorDisposal).WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Each_dispose_listener_can_await_its_scope_after_an_earlier_listener_yields()
    {
        var ctx = new Context();
        ctx.On<Context>(LifecycleEvents.Dispose, async _ => await Task.Yield());
        ctx.On<Context>(LifecycleEvents.Dispose, async _ => await ctx.DisposeAsync());

        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Disposer_can_request_its_own_scope_disposal_without_deadlocking()
    {
        var ctx = new Context();
        ctx.Effect(ctx.Scope.RequestDispose);

        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Child_disposer_can_request_ancestor_disposal_without_deadlocking()
    {
        var ctx = new Context();
        var child = ctx.Fork();
        child.Effect(ctx.Scope.RequestDispose);

        await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Detached_disposal_started_during_cleanup_joins_and_observes_failure()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedCalledDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        Task? observer = null;
        ctx.Effect(() => throw cleanupFailure);
        ctx.Effect(async () =>
        {
            observer = Task.Run(async () =>
            {
                var disposal = ctx.DisposeAsync().AsTask();
                detachedCalledDispose.SetResult();
                await disposal;
            });
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
        });

        var ownerDisposal = ctx.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        await detachedCalledDispose.Task;

        Assert.NotNull(observer);
        Assert.False(observer!.IsCompleted);
        releaseCleanup.SetResult();

        var ownerFailure = await Assert.ThrowsAsync<AggregateException>(() => ownerDisposal);
        var observerFailure = await Assert.ThrowsAsync<AggregateException>(() => observer!);
        Assert.Same(ownerFailure, observerFailure);
        Assert.Contains(cleanupFailure, ownerFailure.InnerExceptions);
    }

    [Fact]
    public async Task Parent_disposal_joins_an_already_unloading_child_and_observes_its_failure()
    {
        var ctx = new Context();
        var child = ctx.Fork();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("child cleanup failed");
        child.Effect(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
            throw cleanupFailure;
        });

        var childDisposal = child.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        var parentDisposal = ctx.DisposeAsync().AsTask();

        Assert.False(parentDisposal.IsCompleted);
        releaseCleanup.SetResult();

        var childAggregate = await Assert.ThrowsAsync<AggregateException>(() => childDisposal);
        var parentAggregate = await Assert.ThrowsAsync<AggregateException>(() => parentDisposal);
        Assert.Contains(cleanupFailure, childAggregate.InnerExceptions);
        Assert.Contains(parentAggregate.InnerExceptions, failure => ReferenceEquals(failure, childAggregate));
    }

    [Fact]
    public async Task Effect_invalidation_runs_after_scope_hierarchy_locks_are_released()
    {
        var ctx = new Context();
        var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = ctx.Scope.RegisterEffect(
            disposer: () => ValueTask.CompletedTask,
            publish: () => { },
            invalidate: () =>
            {
                var lockProbe = Task.Run(() => ctx.Scope.State);
                if (!lockProbe.Wait(TimeSpan.FromSeconds(1)))
                {
                    throw new InvalidOperationException("effect invalidation ran while the scope lock was held");
                }

                invalidated.SetResult();
            },
            label: "lock-probe");

        await ctx.DisposeAsync();

        Assert.True(invalidated.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Ancestor_disposal_closes_descendant_registration_before_cancellation_callbacks()
    {
        var ctx = new Context();
        var child = ctx.Fork();
        var grandchild = child.Fork();
        var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? effectFailure = null;
        Exception? forkFailure = null;
        var effectRan = false;
        using var registration = grandchild.Scope.Cancellation.Register(() =>
        {
            effectFailure = Record.Exception(() => grandchild.Effect(() => effectRan = true));
            forkFailure = Record.Exception(() => grandchild.Fork());
            callbackFinished.SetResult();
        });

        var disposal = ctx.DisposeAsync().AsTask();
        await callbackFinished.Task;

        Assert.IsType<ObjectDisposedException>(effectFailure);
        Assert.IsType<ObjectDisposedException>(forkFailure);
        Assert.False(effectRan);
        Assert.NotEqual(EffectScopeState.Active, grandchild.Scope.State);
        await disposal;
    }

    [Fact]
    public async Task Cleanup_retry_reruns_only_failed_exact_contributions()
    {
        await using var ctx = new Context();
        var child = ctx.Fork();
        var successfulRuns = 0;
        var retryableRuns = 0;
        child.Effect(() => successfulRuns++);
        child.Effect(() =>
        {
            if (Interlocked.Increment(ref retryableRuns) == 1)
            {
                throw new InvalidOperationException("retry me");
            }
        });

        await Assert.ThrowsAsync<AggregateException>(() => child.DisposeAsync().AsTask());
        Assert.Equal(1, successfulRuns);
        Assert.Equal(1, retryableRuns);

        await child.Scope.RetryCleanupAsync();
        Assert.Equal(1, successfulRuns);
        Assert.Equal(2, retryableRuns);

        await child.Scope.RetryCleanupAsync();
        Assert.Equal(1, successfulRuns);
        Assert.Equal(2, retryableRuns);
    }

    [Fact]
    public async Task Failed_cleanup_retry_retains_the_exact_residue_for_another_attempt()
    {
        await using var ctx = new Context();
        var child = ctx.Fork();
        var runs = 0;
        child.Effect(() =>
        {
            if (Interlocked.Increment(ref runs) < 3)
            {
                throw new InvalidOperationException($"attempt {runs}");
            }
        });

        await Assert.ThrowsAsync<AggregateException>(() => child.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<AggregateException>(() => child.Scope.RetryCleanupAsync().AsTask());
        Assert.Equal(2, runs);

        await child.Scope.RetryCleanupAsync();
        Assert.Equal(3, runs);
    }

    [Fact]
    public async Task Parent_cleanup_retry_recurses_into_exact_failed_child_scope()
    {
        await using var ctx = new Context();
        var parent = ctx.Fork();
        var child = parent.Fork();
        var successfulRuns = 0;
        var retryableRuns = 0;
        child.Effect(() => successfulRuns++);
        child.Effect(() =>
        {
            if (Interlocked.Increment(ref retryableRuns) < 3)
            {
                throw new InvalidOperationException("retry child cleanup");
            }
        });

        await Assert.ThrowsAsync<AggregateException>(() => parent.DisposeAsync().AsTask());
        Assert.Equal(1, successfulRuns);
        Assert.Equal(1, retryableRuns);

        await Assert.ThrowsAsync<AggregateException>(
            () => parent.Scope.RetryCleanupAsync().AsTask());
        Assert.Equal(1, successfulRuns);
        Assert.Equal(2, retryableRuns);

        await parent.Scope.RetryCleanupAsync();
        Assert.Equal(1, successfulRuns);
        Assert.Equal(3, retryableRuns);
        await parent.Scope.RetryCleanupAsync();
        Assert.Equal(3, retryableRuns);
    }

    [Fact]
    public async Task Cleanup_retry_preserves_the_initial_failed_disposer_execution_order()
    {
        await using var ctx = new Context();
        var child = ctx.Fork();
        var order = new List<string>();
        var retrying = false;
        child.Effect(() =>
        {
            order.Add(retrying ? "first-retry" : "first-initial");
            if (!retrying)
            {
                throw new InvalidOperationException("first failed");
            }
        });
        child.Effect(() =>
        {
            order.Add(retrying ? "second-retry" : "second-initial");
            if (!retrying)
            {
                throw new InvalidOperationException("second failed");
            }
        });

        await Assert.ThrowsAsync<AggregateException>(() => child.DisposeAsync().AsTask());
        retrying = true;
        await child.Scope.RetryCleanupAsync();

        Assert.Equal(
            ["second-initial", "first-initial", "second-retry", "first-retry"],
            order);
    }
}

public class ScopeDiagnosticsTests
{
    [Fact]
    public async Task Snapshot_mirrors_tree_with_labels_in_real_dispose_order()
    {
        await using var ctx = new Context();
        ctx.Effect(() => { }, "first-registered");
        ctx.Effect(() => { }, "second-registered");
        ctx.On("demo/x", () => { });
        var outer = ctx.Fork();
        var inner = outer.Fork();
        inner.Effect(() => { }, "inner-only");

        var snapshot = ctx.Scope.SnapshotDiagnostics();

        Assert.Equal(EffectScopeState.Active, snapshot.State);
        Assert.Null(snapshot.FiberId);
        // 自身 disposers 按注册逆序（真实 LIFO）：on:demo/x、second、first、startup:*。
        var disposers = snapshot.Disposers;
        Assert.Equal("on:demo/x", disposers[0]);
        Assert.Equal("second-registered", disposers[1]);
        Assert.Equal("first-registered", disposers[2]);
        // children 按注册逆序：outer 是 ctx 唯一 child。
        var outerSnapshot = Assert.Single(snapshot.Children);
        var innerSnapshot = Assert.Single(outerSnapshot.Children);
        Assert.Equal(["inner-only"], innerSnapshot.Disposers);
    }

    [Fact]
    public async Task Snapshot_after_disposal_reports_disposed_and_empty_registration_state()
    {
        var ctx = new Context();
        ctx.Effect(() => { }, "labeled");
        await ctx.DisposeAsync();

        var snapshot = ctx.Scope.SnapshotDiagnostics();
        Assert.Equal(EffectScopeState.Disposed, snapshot.State);
        Assert.True(snapshot.CancellationRequested);
        Assert.Empty(snapshot.Children);
    }

    [Fact]
    public async Task Snapshot_detaches_disposer_callbacks_and_survives_owner_disposal()
    {
        var ctx = new Context();
        var heavy = new object();
        ctx.Effect(() => GC.KeepAlive(heavy), "keeps-heavy");
        var snapshot = ctx.Scope.SnapshotDiagnostics();
        // 快照是纯数据：把 scope 回收后快照仍可枚举（不回调、不抛错）。
        await ctx.DisposeAsync();
        Assert.Contains("keeps-heavy", snapshot.Disposers);
        Assert.Equal(EffectScopeState.Disposed, ctx.Scope.SnapshotDiagnostics().State);
    }
}
