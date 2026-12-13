namespace Cordis.Tests;

/// <summary>#67：共享 EventService 的 provider-neutral dispatch target/filter。</summary>
public class DispatchFilterTests
{
    private sealed class Probe
    {
        public int Hits;
    }

    [Fact]
    public async Task Self_and_descendants_filter_hides_foreign_targets()
    {
        var context = new Context();
        var rootProbe = new Probe();
        var forkProbe = new Probe();
        var fork = context.Fork();

        context.On("app/event", () => rootProbe.Hits++, filter: DispatchFilter.SelfAndDescendants());
        fork.On("app/event", () => forkProbe.Hits++, filter: DispatchFilter.SelfAndDescendants());

        await context.EmitAsync("app/event");
        await fork.EmitAsync("app/event");
        await context.Root.Events.EmitAsync("app/event");

        // root listener sees everything（root 是所有 fork 的祖先，untargeted 派发也可见）；
        // fork listener 只看见自身子树与 untargeted 派发。
        Assert.Equal(3, rootProbe.Hits);
        Assert.Equal(2, forkProbe.Hits);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Multiple_filters_all_must_accept()
    {
        var context = new Context();
        var probe = new Probe();
        var fork = context.Fork();

        context.On(
            "app/event",
            () => probe.Hits++,
            filter: DispatchFilter.From((target, owner) => ReferenceEquals(target, fork)));
        context.On(
            "app/event",
            () => probe.Hits++,
            filter: DispatchFilter.From((_, _) => true));

        await fork.EmitAsync("app/event");
        Assert.Equal(2, probe.Hits);
        await context.EmitAsync("app/event");
        Assert.Equal(3, probe.Hits);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Filter_false_is_visibility_not_failure()
    {
        var context = new Context();
        var probe = new Probe();
        var fork = context.Fork();

        context.On("app/event", () => probe.Hits++, filter: DispatchFilter.From((target, _) => ReferenceEquals(target, fork)));

        await context.EmitAsync("app/event");
        Assert.Equal(0, probe.Hits);
        await fork.EmitAsync("app/event");
        Assert.Equal(1, probe.Hits);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Filter_throw_fails_the_dispatch()
    {
        var context = new Context();
        var probe = new Probe();
        context.On(
            "app/event",
            () => probe.Hits++,
            filter: DispatchFilter.From((_, _) => throw new InvalidOperationException("filter boom")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.EmitAsync("app/event").AsTask());
        Assert.Equal(0, probe.Hits);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Contained_dispatch_routes_filter_failures_to_internal_error()
    {
        var context = new Context();
        var sources = new List<string>();
        context.On<Exception, string>(
            LifecycleEvents.Error,
            (error, source) => sources.Add(source));
        context.On(
            "app/notice",
            () => Assert.Fail("listener must not run"),
            filter: DispatchFilter.From((_, _) => throw new InvalidOperationException("filter boom")));

        context.Events.EmitContained("app/notice");
        Assert.Contains("app/notice", sources);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Scoped_filtered_listener_is_removed_on_dispose()
    {
        var context = new Context();
        var probe = new Probe();
        var fork = context.Fork();

        fork.On("app/event", () => probe.Hits++, filter: DispatchFilter.SelfAndDescendants());
        await fork.EmitAsync("app/event");
        Assert.Equal(1, probe.Hits);

        await fork.DisposeAsync();
        await context.EmitAsync("app/event");
        await fork.EmitAsync("app/event");
        Assert.Equal(1, probe.Hits);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Filters_apply_to_serial_and_bail_modes()
    {
        var context = new Context();
        var fork = context.Fork();
        var hits = new List<string>();
        var onlyFork = DispatchFilter.From((target, _) => ReferenceEquals(target, fork));

        context.On<string, string>("serial/x", arg => { hits.Add(arg); return arg; }, filter: onlyFork);
        context.On<string>("bail/x", () => ValueTask.FromResult("hit"), filter: onlyFork);

        await context.SerialAsync("serial/x", "a");
        await fork.SerialAsync("serial/x", "b");
        Assert.Equal(["b"], hits);

        Assert.Null(await context.BailAsync<string>("bail/x"));
        Assert.Equal("hit", await fork.BailAsync<string>("bail/x"));
        await context.DisposeAsync();
    }
}
