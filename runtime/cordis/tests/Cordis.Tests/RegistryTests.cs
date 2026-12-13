using Cordis;

namespace Cordis.Tests;

public class RegistryTests
{
    private interface IGreeter
    {
        string Hello();
    }

    private sealed class Greeter(string greeting = "hi") : IGreeter
    {
        public string Hello() => greeting;
    }

    [Fact]
    public async Task Provide_get_has_roundtrip()
    {
        var ctx = new Context();
        Assert.False(ctx.Has<IGreeter>());
        Assert.Null(ctx.Get<IGreeter>());

        var greeter = new Greeter();
        var registration = ctx.Provide<IGreeter>(greeter);
        await registration.Completion;

        Assert.True(ctx.Has<IGreeter>());
        Assert.Same(greeter, ctx.Get<IGreeter>());
        Assert.Contains(typeof(IGreeter), ctx.Registry.Keys);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Require_throws_when_missing()
    {
        var ctx = new Context();
        var ex = Assert.Throws<ServiceNotFoundException>(() => ctx.Require<IGreeter>());
        Assert.Equal(typeof(IGreeter), ex.ServiceType);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Remove_returns_whether_service_was_present()
    {
        var ctx = new Context();
        Assert.False(await ctx.RemoveAsync<IGreeter>());
        ctx.Provide<IGreeter>(new Greeter());
        Assert.True(await ctx.RemoveAsync<IGreeter>());
        Assert.False(ctx.Has<IGreeter>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Registration_and_scope_disposal_both_retract_the_service()
    {
        var ctx = new Context();
        var first = ctx.Fork();
        var registration = first.Provide<IGreeter>(new Greeter());

        await registration.DisposeAsync();
        Assert.False(ctx.Has<IGreeter>());
        await first.DisposeAsync();

        var second = ctx.Fork();
        second.Provide<IGreeter>(new Greeter());
        Assert.True(ctx.Has<IGreeter>());
        await second.DisposeAsync();

        Assert.False(ctx.Has<IGreeter>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Unloading_scope_cannot_publish_a_service()
    {
        var ctx = new Context();
        var fork = ctx.Fork();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fork.OnDispose(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
        });
        var disposal = fork.DisposeAsync().AsTask();
        await cleanupStarted.Task;

        Assert.Throws<ObjectDisposedException>(() => fork.Provide<IGreeter>(new Greeter()));
        Assert.False(ctx.Has<IGreeter>());

        releaseCleanup.SetResult();
        await disposal;
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Unloading_ancestor_prevents_descendant_service_publication()
    {
        var ctx = new Context();
        var parent = ctx.Fork();
        var child = parent.Fork();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.OnDispose(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
        });
        var disposal = parent.DisposeAsync().AsTask();
        await cleanupStarted.Task;

        Assert.Throws<ObjectDisposedException>(() => child.Provide<IGreeter>(new Greeter()));
        Assert.False(ctx.Has<IGreeter>());

        releaseCleanup.SetResult();
        await disposal;
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Unloading_owner_cannot_update_its_still_visible_service()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        var original = new Greeter("original");
        owner.Provide<IGreeter>(original);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.OnDispose(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
        });
        var disposal = owner.DisposeAsync().AsTask();
        await cleanupStarted.Task;

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => owner.SetAsync<IGreeter>(new Greeter("replacement")).AsTask());
        Assert.Same(original, ctx.Get<IGreeter>());

        releaseCleanup.SetResult();
        await disposal;
        Assert.False(ctx.Has<IGreeter>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Reentrant_scope_disposal_during_provide_still_retracts_the_service()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        ctx.Plugin(Plugin.From(
            _ => owner.Scope.RequestDispose(),
            typeof(IGreeter)));

        var registration = owner.Provide<IGreeter>(new Greeter());
        await owner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(ctx.Has<IGreeter>());
        await registration.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Duplicate_provider_is_rejected_without_changing_the_authoritative_value()
    {
        var ctx = new Context();
        var first = ctx.Fork();
        var second = ctx.Fork();
        var original = new Greeter("original");
        first.Provide<IGreeter>(original);

        var failure = Assert.Throws<InvalidOperationException>(
            () => second.Provide<IGreeter>(new Greeter("replacement")));

        Assert.Same(original, ctx.Get<IGreeter>());
        Assert.Contains(typeof(IGreeter).FullName!, failure.Message);
        await first.DisposeAsync();
        await second.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Set_requires_an_existing_registration()
    {
        var ctx = new Context();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.SetAsync<IGreeter>(new Greeter()).AsTask());

        Assert.False(ctx.Has<IGreeter>());
        Assert.Contains("provided", failure.Message);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Only_the_providing_scope_can_update_or_remove_a_service()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        var stranger = ctx.Fork();
        var original = new Greeter("original");
        owner.Provide<IGreeter>(original);

        var updateFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => stranger.SetAsync<IGreeter>(new Greeter("replacement")).AsTask());
        var removeFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => stranger.RemoveAsync<IGreeter>().AsTask());

        Assert.Same(original, ctx.Get<IGreeter>());
        Assert.Contains("providing effect scope", updateFailure.Message);
        Assert.Contains("providing effect scope", removeFailure.Message);
        await owner.DisposeAsync();
        await stranger.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Registration_completion_waits_for_dependent_activation()
    {
        var ctx = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Plugin(Plugin.From(async _ =>
        {
            entered.SetResult();
            await release.Task;
        }, typeof(IGreeter)));

        var registration = ctx.Provide<IGreeter>(new Greeter());
        await entered.Task;
        Assert.False(registration.Completion.IsCompleted);

        release.SetResult();
        await registration.Completion;
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Set_waits_for_cleanup_and_reactivation()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IGreeter? seen = null;
        var applied = 0;
        ctx.Plugin(Plugin.From(c =>
        {
            seen = c.Require<IGreeter>();
            if (Interlocked.Increment(ref applied) == 1)
            {
                c.Effect(async () =>
                {
                    cleanupStarted.SetResult();
                    await releaseCleanup.Task;
                });
            }
        }, typeof(IGreeter)));

        var first = new Greeter("first");
        var registration = ctx.Provide<IGreeter>(first);
        await registration.Completion;
        Assert.Same(first, seen);

        var second = new Greeter("second");
        var update = ctx.SetAsync<IGreeter>(second).AsTask();
        await cleanupStarted.Task;
        Assert.False(update.IsCompleted);
        Assert.Same(second, ctx.Get<IGreeter>());
        Assert.Same(first, seen);

        releaseCleanup.SetResult();
        await update;
        Assert.Equal(2, applied);
        Assert.Same(second, seen);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Registration_disposal_waits_for_dependent_cleanup()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Plugin(Plugin.From(c => c.Effect(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
        }), typeof(IGreeter)));
        var registration = ctx.Provide<IGreeter>(new Greeter());
        await registration.Completion;

        var disposal = registration.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        Assert.False(disposal.IsCompleted);
        Assert.False(ctx.Has<IGreeter>());

        releaseCleanup.SetResult();
        await disposal;
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Owner_disposal_joins_explicit_registration_cleanup_and_observes_its_failure()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        ctx.Plugin(Plugin.From(c => c.Effect(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
            throw cleanupFailure;
        }), typeof(IGreeter)));
        var registration = owner.Provide<IGreeter>(new Greeter());
        await registration.Completion;

        var registrationDisposal = registration.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        var ownerDisposal = owner.DisposeAsync().AsTask();

        Assert.False(registrationDisposal.IsCompleted);
        Assert.False(ownerDisposal.IsCompleted);

        releaseCleanup.SetResult();
        var registrationFailure = await Assert.ThrowsAsync<AggregateException>(() => registrationDisposal);
        var ownerFailure = await Assert.ThrowsAsync<AggregateException>(() => ownerDisposal);

        Assert.Contains(cleanupFailure, registrationFailure.Flatten().InnerExceptions);
        Assert.Contains(registrationFailure, ownerFailure.InnerExceptions);
        Assert.False(ctx.Has<IGreeter>());
        _ = await Record.ExceptionAsync(() => ctx.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Registration_disposal_detaches_from_owner_before_publishing_its_failure()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        var cleanupStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        ctx.Plugin(Plugin.From(c => c.Effect(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
            throw cleanupFailure;
        }), typeof(IGreeter)));
        var registration = owner.Provide<IGreeter>(new Greeter());
        await registration.Completion;

        var registrationDisposal = registration.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        var ownerDisposalStarted = new TaskCompletionSource<Task>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _ = registrationDisposal.ContinueWith(
            _ => ownerDisposalStarted.SetResult(owner.DisposeAsync().AsTask()),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            new InlineQueueTaskScheduler());
        releaseCleanup.SetResult();

        var failure = await Assert.ThrowsAsync<AggregateException>(() => registrationDisposal);
        Assert.Single(
            failure.Flatten().InnerExceptions,
            error => ReferenceEquals(error, cleanupFailure));
        await (await ownerDisposalStarted.Task);
        _ = await Record.ExceptionAsync(() => ctx.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Dependent_disposer_can_await_service_owner_disposal_without_deadlocking()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        ctx.Plugin(Plugin.From(c =>
            c.Effect(async () => await owner.DisposeAsync()), typeof(IGreeter)));
        var registration = owner.Provide<IGreeter>(new Greeter());
        await registration.Completion;

        await registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await owner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(ctx.Has<IGreeter>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Dependent_disposer_can_await_the_registration_removing_its_service()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        ServiceRegistration? registration = null;
        ctx.Plugin(Plugin.From(c =>
            c.Effect(async () => await registration!.DisposeAsync()), typeof(IGreeter)));
        registration = owner.Provide<IGreeter>(new Greeter());
        await registration.Completion;

        await registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(ctx.Has<IGreeter>());
        await owner.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Yielded_dependent_disposer_can_request_registration_removal()
    {
        var ctx = new Context();
        ServiceRegistration? registration = null;
        var requested = false;
        var dependent = ctx.Plugin(Plugin.From(c => c.Effect(async () =>
        {
            await Task.Yield();
            registration!.RequestDispose();
            requested = true;
        }), typeof(IGreeter)));
        registration = ctx.Provide<IGreeter>(new Greeter());
        await registration.Completion;

        await registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(requested);
        Assert.False(ctx.Has<IGreeter>());
        Assert.False(dependent.IsActive);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Final_removal_waits_through_superseded_dependency_generations()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var cleanupFinished = false;
        var dependent = ctx.Plugin(Plugin.From(c =>
        {
            Interlocked.Increment(ref applied);
            c.Effect(async () =>
            {
                cleanupStarted.TrySetResult();
                await releaseCleanup.Task;
                cleanupFinished = true;
            });
        }, typeof(IGreeter)));
        var first = ctx.Provide<IGreeter>(new Greeter("first"));
        await first.Completion;

        var firstRemoval = first.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        var second = ctx.Provide<IGreeter>(new Greeter("second"));
        var finalRemoval = second.DisposeAsync().AsTask();
        Assert.False(finalRemoval.IsCompleted);
        releaseCleanup.SetResult();

        await finalRemoval.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(cleanupFinished);
        await firstRemoval.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(firstRemoval.IsCompletedSuccessfully);
        Assert.False(ctx.Has<IGreeter>());
        Assert.False(dependent.IsActive);
        Assert.Equal(1, applied);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Failed_update_keeps_the_new_value_authoritative_and_removable()
    {
        var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var applied = 0;
        var dependent = ctx.Plugin(Plugin.From(
            c =>
            {
                if (Interlocked.Increment(ref applied) == 1)
                {
                    c.Effect(() => throw cleanupFailure);
                }
            },
            typeof(IGreeter)));
        var registration = ctx.Provide<IGreeter>(new Greeter("first"));
        await registration.Completion;
        var replacement = new Greeter("replacement");

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => ctx.SetAsync<IGreeter>(replacement).AsTask());

        Assert.Contains(cleanupFailure, failure.Flatten().InnerExceptions);
        Assert.Same(replacement, ctx.Get<IGreeter>());
        Assert.False(dependent.IsActive);
        var recovered = new Greeter("recovered");
        var retryFailure = await Assert.ThrowsAsync<AggregateException>(
            () => ctx.SetAsync<IGreeter>(recovered).AsTask());
        Assert.Contains(cleanupFailure, retryFailure.Flatten().InnerExceptions);
        Assert.Same(recovered, ctx.Get<IGreeter>());
        Assert.False(dependent.IsActive);
        Assert.Equal(1, applied);
        Assert.True(await ctx.RemoveAsync<IGreeter>());
        Assert.False(ctx.Has<IGreeter>());
        _ = await Record.ExceptionAsync(() => ctx.DisposeAsync().AsTask());
    }

    private interface IExtraService
    {
        string Tag { get; }
    }

    private sealed record ExtraService(string Tag) : IExtraService;

    [Fact]
    public async Task Failed_removal_aggregates_every_cleanup_but_still_removes_the_service()
    {
        var ctx = new Context();
        var firstFailure = new InvalidOperationException("first cleanup failed");
        var secondFailure = new InvalidOperationException("second cleanup failed");
        ctx.Plugin(Plugin.From(c => c.Effect(() => throw firstFailure), typeof(IGreeter)));
        ctx.Plugin(Plugin.From(c => c.Effect(() => throw secondFailure), typeof(IGreeter)));
        var registration = ctx.Provide<IGreeter>(new Greeter());
        await registration.Completion;

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => registration.DisposeAsync().AsTask());

        var cleanupFailures = failure.Flatten().InnerExceptions;
        Assert.Contains(firstFailure, cleanupFailures);
        Assert.Contains(secondFailure, cleanupFailures);
        Assert.False(ctx.Has<IGreeter>());
        await Assert.ThrowsAsync<AggregateException>(() => registration.DisposeAsync().AsTask());
        _ = await Record.ExceptionAsync(() => ctx.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task SetAsync_converges_when_parent_and_nested_inject_children_share_updated_service()
    {
        var ctx = new Context();
        var parentObserved = new List<string>();
        var childObserved = new List<string>();
        var forkedChildObserved = new List<string>();
        var childDisposals = 0;
        PluginHandle? latestDirectChild = null;
        PluginHandle? latestForkedChild = null;

        var greeterReg = ctx.Provide<IGreeter>(new Greeter("v1"));
        var extraReg = ctx.Provide<IExtraService>(new ExtraService("extra"));
        await greeterReg.Completion;
        await extraReg.Completion;

        var parent = ctx.Plugin(Plugin.From(
            c =>
            {
                parentObserved.Add(c.Require<IGreeter>().Hello());
                latestDirectChild = c.Inject(
                    [typeof(IGreeter), typeof(IExtraService)],
                    inner =>
                    {
                        childObserved.Add($"{inner.Require<IGreeter>().Hello()}:{inner.Require<IExtraService>().Tag}");
                        inner.Effect(() => Interlocked.Increment(ref childDisposals));
                    });
                latestForkedChild = c.Fork().Inject(
                    [typeof(IGreeter)],
                    inner =>
                    {
                        forkedChildObserved.Add(inner.Require<IGreeter>().Hello());
                    });
            },
            typeof(IGreeter)));

        await parent.AwaitSettledAsync();
        await latestDirectChild!.AwaitSettledAsync();
        await latestForkedChild!.AwaitSettledAsync();

        Assert.Equal(["v1"], parentObserved);
        Assert.Equal(["v1:extra"], childObserved);
        Assert.Equal(["v1"], forkedChildObserved);

        var firstDirectChild = latestDirectChild;
        await ctx.SetAsync<IGreeter>(new Greeter("v2"));
        await parent.AwaitSettledAsync();
        await latestDirectChild!.AwaitSettledAsync();
        await latestForkedChild!.AwaitSettledAsync();

        Assert.True(firstDirectChild.IsDisposed);
        Assert.Equal(1, Volatile.Read(ref childDisposals));
        Assert.Equal(["v1", "v2"], parentObserved);
        Assert.Equal(["v1:extra", "v2:extra"], childObserved);
        Assert.Equal(["v1", "v2"], forkedChildObserved);

        await ctx.DisposeAsync();
    }
}
