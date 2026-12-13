using Cordis;
using Xunit;

namespace Longe.Host.Tests;

// S-5, A-33. Drive the same Cordis library as the Host, without test doubles or overrides.
public sealed class InjectedServiceTests
{
    private sealed class Store { }
    private sealed class Other { }

    [Fact]
    public async Task Cleanup_and_plain_fork_see_the_old_instance_while_the_root_sees_the_new_one()
    {
        await using var root = new Context();
        var first = new Store();
        var second = new Store();
        await root.Provide(first).Completion;
        var activations = new List<Context>();
        Store? rootView = null, childView = null, directView = null;
        var client = root.Inject([typeof(Store)], c =>
        {
            activations.Add(c);
            if (activations.Count != 1) return;
            var child = c.Fork();
            child.Effect(() => { childView = child.Require<Store>(); });
            c.Effect(() =>
            {
                rootView = root.Get<Store>();
                directView = c.Get<Store>();
            });
        });
        await client.Completion;
        Assert.Same(first, Assert.Single(activations).Require<Store>());
        await root.SetAsync(second);
        Assert.Equal(2, activations.Count);
        Assert.Same(second, rootView);
        Assert.Same(first, childView);
        Assert.Same(first, directView);
        Assert.Same(second, activations[1].Require<Store>());
        Assert.Null(activations[0].Get<Store>());
        Assert.False(activations[0].Has<Store>());
        Assert.Throws<ServiceNotFoundException>(() => activations[0].Require<Store>());
    }

    [Fact]
    public async Task Removal_and_reregistration_during_cleanup_cannot_redirect_an_awaited_disposer()
    {
        await using var root = new Context();
        var first = new Store();
        var second = new Store();
        var provider = root.Provide(first);
        await provider.Completion;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Store? beforeWait = null, afterWait = null;
        var seen = new List<Store>();
        var client = root.Inject([typeof(Store)], c =>
        {
            seen.Add(c.Require<Store>());
            if (seen.Count != 1) return;
            c.Effect(async () =>
            {
                beforeWait = c.Get<Store>();
                entered.TrySetResult();
                await release.Task;
                afterWait = c.Get<Store>();
            });
        });
        await client.Completion;
        var disposing = provider.DisposeAsync().AsTask();
        ServiceRegistration replacement;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(root.Get<Store>());
            replacement = root.Provide(second);
            Assert.Same(second, root.Require<Store>());
            Assert.Single(seen);
        }
        finally { release.TrySetResult(); }
        await disposing;
        await replacement.Completion;
        Assert.Same(first, beforeWait);
        Assert.Same(first, afterWait);
        Assert.Collection(seen, s => Assert.Same(first, s), s => Assert.Same(second, s));
    }

    [Fact]
    public async Task Retry_keeps_only_the_failed_cleanup_on_its_original_dependency()
    {
        await using var root = new Context();
        var first = new Store();
        var second = new Store();
        await root.Provide(first).Completion;
        var reads = new List<Store?>();
        var completed = 0;
        Context? old = null;
        var client = root.Inject([typeof(Store)], c =>
        {
            old = c;
            c.Effect(() => { completed++; });
            c.Effect(async () =>
            {
                await Task.Yield();
                reads.Add(c.Get<Store>());
                if (reads.Count == 1) throw new InvalidOperationException("retry this callback");
            });
        });
        await client.Completion;
        await Assert.ThrowsAsync<AggregateException>(() => client.DisposeAsync().AsTask());
        await root.SetAsync(second);
        var outside = old!.Get<Store>();
        await client.RetryCleanupAsync();
        Assert.Collection(reads, s => Assert.Same(first, s), s => Assert.Same(first, s));
        Assert.Equal(1, completed);
        Assert.Null(outside);
        Assert.Null(old.Get<Store>());
        Assert.Same(second, root.Get<Store>());
    }

    [Fact]
    public async Task A_disposed_fork_cannot_follow_a_replacement_but_its_parent_still_works()
    {
        await using var root = new Context();
        var first = new Store();
        await root.Provide(first).Completion;
        Context? parent = null;
        var client = root.Inject([typeof(Store)], c => { parent = c; });
        await client.Completion;
        var fork = parent!.Fork();
        await fork.DisposeAsync();
        Assert.Same(first, parent.Require<Store>());
        Assert.Null(fork.Get<Store>());
        await root.SetAsync(new Store());
        Assert.False(fork.Has<Store>());
    }

    [Fact]
    public async Task Undeclared_observation_remains_live_without_restarting_the_consumer()
    {
        await using var root = new Context();
        await root.Provide(new Store()).Completion;
        await root.Provide(new Other()).Completion;
        var second = new Other();
        var clients = new List<Context>();
        var client = root.Inject([typeof(Store)], clients.Add);
        await client.Completion;
        await root.SetAsync(second);
        Assert.Same(second, Assert.Single(clients).Require<Other>());
    }
}
