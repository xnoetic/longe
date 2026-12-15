using Cordis;
using Xunit;

namespace Longe.Host.Tests;

// S-5, A-33 item 1. Library layer only: the real Host cannot replace its own providers from any
// entry. The shape mirrors the Host (supervisor -> application directory -> application): a root
// service, a middle plugin that provides a service built from it, and a leaf that injects the
// middle service. Each cleanup must see the instance its own activation declared.
public sealed class NestedDependencyTests
{
    private sealed class Root { }
    private sealed class Middle(Root root)
    {
        public Root Root { get; } = root;
    }

    private sealed record Trace(string[] Log, Middle[] Middles, Middle? OldLeafView, Middle? NewLeafView,
        Root? MiddleCleanup, Middle? LeafCleanup, bool LeafSawAlive);

    // Same input as the scratch DSH comparison recorded in docs/cordis-conformance.md: the middle
    // provides its service and then registers its own cleanup, which marks that service dead.
    private static async Task<Trace> RunAsync(string trigger)
    {
        await using var root = new Context();
        var first = new Root();
        await root.Provide(first).Completion;
        var log = new List<string>();
        var middles = new List<Middle>();
        var leaves = new List<Context>();
        var alive = new HashSet<Middle>();
        Root? middleCleanup = null;
        Middle? leafCleanup = null;
        var leafSawAlive = false;
        var middle = root.Inject([typeof(Root)], c =>
        {
            var built = new Middle(c.Require<Root>());
            int n;
            lock (log) { middles.Add(built); alive.Add(built); n = middles.Count; log.Add("middle:" + n); }
            c.Provide(built);
            c.Effect(() =>
            {
                lock (log)
                {
                    alive.Remove(built);
                    log.Add("middle-cleanup:" + n);
                    if (n == 1) middleCleanup = c.Get<Root>();
                }
            });
        });
        var leaf = root.Inject([typeof(Middle)], c =>
        {
            int n;
            lock (log) { leaves.Add(c); n = leaves.Count; log.Add("leaf:" + n); }
            var used = c.Require<Middle>();
            c.Effect(() =>
            {
                lock (log)
                {
                    log.Add("leaf-cleanup:" + n + (alive.Contains(used) ? ":alive" : ":dead"));
                    if (n == 1) { leafCleanup = c.Get<Middle>(); leafSawAlive = alive.Contains(used); }
                }
            });
        });
        await middle.Completion;
        await leaf.Completion;
        switch (trigger)
        {
            case "replace-root": await root.SetAsync(new Root()); break;
            case "restart-middle": await middle.RestartAsync(); break;
            case "dispose-middle": await middle.DisposeAsync(); break;
        }
        await leaf.AwaitSettledAsync();
        lock (log)
            return new Trace([.. log], [.. middles], leaves[0].Get<Middle>(),
                leaves.Count > 1 ? leaves[1].Get<Middle>() : null, middleCleanup, leafCleanup, leafSawAlive);
    }

    [Theory]
    [InlineData("replace-root")]
    [InlineData("restart-middle")]
    [InlineData("dispose-middle")]
    public async Task Each_cleanup_sees_its_own_activation_and_never_a_successor(string trigger)
    {
        var trace = await RunAsync(trigger);
        Assert.Same(trace.Middles[0].Root, trace.MiddleCleanup);
        Assert.Same(trace.Middles[0], trace.LeafCleanup);
        Assert.Null(trace.OldLeafView);
        if (trigger == "dispose-middle")
        {
            Assert.Single(trace.Middles);
            Assert.Null(trace.NewLeafView);
        }
        else
        {
            Assert.Equal(2, trace.Middles.Length);
            Assert.Same(trace.Middles[1], trace.NewLeafView);
        }
    }

    // Behavior difference, not parity. Pinned DSH (and the Longe TS port) runs the dependent's
    // cleanup first, while the provider's own cleanup has not run: ["leaf-cleanup:1:alive",
    // "middle-cleanup:1"] for restart and dispose. The legacy .NET scope disposes the provider's
    // later-registered effect first. Open question: semantics/host/open-questions.md.
    [Theory]
    [InlineData("replace-root")]
    [InlineData("restart-middle")]
    [InlineData("dispose-middle")]
    public async Task Legacy_dotnet_runs_the_provider_cleanup_before_its_dependent(string trigger)
    {
        var trace = await RunAsync(trigger);
        var log = trace.Log;
        var middleIndex = Array.IndexOf(log, "middle-cleanup:1");
        var leafIndex = Array.IndexOf(log, "leaf-cleanup:1:dead");
        Assert.True(middleIndex >= 0 && leafIndex > middleIndex, string.Join(",", log));
        Assert.False(trace.LeafSawAlive);
    }

    [Fact]
    public async Task Removing_the_middle_provider_parks_the_leaf_without_falling_back()
    {
        await using var root = new Context();
        await root.Provide(new Root()).Completion;
        Middle? seen = null, cleanup = null;
        var middle = root.Inject([typeof(Root)], c => c.Provide(new Middle(c.Require<Root>())));
        var leaf = root.Inject([typeof(Middle)], c =>
        {
            seen = c.Require<Middle>();
            c.Effect(() => { cleanup = c.Get<Middle>(); });
        });
        await middle.Completion;
        await leaf.Completion;
        Assert.True(leaf.IsActive);

        await middle.DisposeAsync();
        await leaf.AwaitSettledAsync();

        Assert.Same(seen, cleanup);
        Assert.False(leaf.IsActive);
        Assert.Null(root.Get<Middle>());
    }
}
