using Cordis;

namespace Cordis.Tests;

public class ActiveDispatchRemovalTests
{
    [Theory]
    [InlineData("emit")]
    [InlineData("contained")]
    [InlineData("serial")]
    [InlineData("bail")]
    [InlineData("parallel")]
    public async Task Removed_hooks_are_skipped_and_replacements_wait_for_next_dispatch(string mode)
    {
        await using var root = new Context();
        var child = root.Fork();
        var calls = new List<string>();
        Action ordinary = () => calls.Add("B");
        IDisposable? once = null;
        root.On("event", () =>
        {
            calls.Add("A");
            child.Off("event", ordinary);
            once!.Dispose();
            child.On("event", ordinary);
        });
        child.On("event", ordinary);
        once = child.Once("event", () => calls.Add("B-once"));
        root.On<string>("event", () =>
        {
            calls.Add("C");
            return ValueTask.FromResult("hit");
        });
        root.On("event", () => calls.Add("D"));

        switch (mode)
        {
            case "emit": await root.EmitAsync("event"); break;
            case "contained": root.Events.EmitContained("event"); break;
            case "serial": Assert.Equal("hit", await root.SerialAsync("event")); break;
            case "bail": Assert.Equal("hit", await root.BailAsync("event")); break;
            case "parallel": await root.ParallelAsync("event"); break;
        }

        Assert.Equal(mode is "serial" or "bail" ? new[] { "A", "C" } : ["A", "C", "D"], calls);
    }

    [Fact]
    public async Task Waterfall_skips_disposed_scope_and_enters_terminal_once()
    {
        await using var root = new Context();
        var child = root.Fork();
        var calls = new List<string>();
        root.OnWaterfall<int>("event", async next =>
        {
            calls.Add("A");
            await child.DisposeAsync();
            return await next();
        });
        child.OnWaterfall<int>("event", _ => throw new InvalidOperationException("B"));
        root.OnWaterfall<int>("event", next => { calls.Add("C"); return next(); });
        var result = await root.WaterfallAsync("event", () =>
        {
            calls.Add("terminal");
            return ValueTask.FromResult(41);
        });
        Assert.Equal(41, result);
        Assert.Equal(["A", "C", "terminal"], calls);
    }

    [Fact]
    public async Task Publication_failure_rolls_back_provided_service_and_scope_effects()
    {
        await using var root = new Context();
        var calls = new List<string>();
        root.On("publish", () => calls.Add("A"));
        root.On("publish", (Func<ValueTask>)(() =>
        {
            calls.Add("B");
            return ValueTask.FromException(new InvalidOperationException("rejected publication"));
        }));
        root.On("publish", () => calls.Add("C"));
        var plugin = root.Plugin(Plugin.From(async child =>
        {
            child.Effect(() => calls.Add("cleanup"));
            child.On("after", () => calls.Add("stale"));
            child.Provide(new Probe());
            await child.EmitAsync("publish");
        }));
        await Assert.ThrowsAsync<PluginApplyException>(() => plugin.Completion);
        await root.EmitAsync("after");
        Assert.Null(root.Get<Probe>());
        Assert.Equal(["A", "B", "cleanup"], calls);
    }

    private sealed class Probe;

    [Fact]
    public async Task Sequential_failure_aborts_while_parallel_preserves_registration_order()
    {
        await using var root = new Context();
        var calls = new List<string>();
        var first = new InvalidOperationException("first");
        var second = new InvalidOperationException("second");
        root.On("event", (Action)(() => { calls.Add("A"); throw first; }));
        root.On("event", (Func<ValueTask>)(() => { calls.Add("B"); return ValueTask.FromException(second); }));
        root.On("event", () => calls.Add("C"));
        Assert.Same(first, await Assert.ThrowsAsync<InvalidOperationException>(() => root.EmitAsync("event").AsTask()));
        Assert.Equal(["A"], calls);
        calls.Clear();
        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => root.ParallelAsync("event").AsTask());
        Assert.Equal([first, second], aggregate.InnerExceptions);
        Assert.Equal(["A", "B", "C"], calls);
    }
}
