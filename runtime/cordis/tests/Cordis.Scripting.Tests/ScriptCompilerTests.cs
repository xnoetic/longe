using Cordis;
using Cordis.PluginLoading;
using Cordis.Scripting;

namespace Cordis.Scripting.Tests;

/// <summary>Shared service contract visible to both the test assembly and compiled scripts.</summary>
public interface IScriptCounter
{
    int Value { get; }
}

public class ScriptCompilerTests
{
    private static string Source(int value) => $$"""
        using Cordis;
        using Cordis.Scripting.Tests;

        public sealed class CounterPlugin : Plugin
        {
            protected override void Apply(Context context)
                => context.Provide<IScriptCounter>(new Counter({{value}}));

            private sealed class Counter(int value) : IScriptCounter
            {
                public int Value => value;
            }
        }
        """;

    [Fact]
    public async Task Compiled_plugin_mounts_and_registers_a_service()
    {
        var ctx = new Context();
        var compiler = new ScriptCompiler();

        var script = compiler.Compile(Source(1));
        var handle = ctx.Plugin(script.CreatePlugin());

        Assert.True(handle.IsActive);
        Assert.Equal(1, ctx.Require<IScriptCounter>().Value);

        await handle.DisposeAsync();
        await script.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public void Compile_errors_report_diagnostics()
    {
        var compiler = new ScriptCompiler();

        var ex = Assert.Throws<ScriptCompilationException>(
            () => compiler.Compile("public sealed class Broken { {"));

        Assert.Contains("Compilation of", ex.Message);
    }

    [Fact]
    public async Task Exactly_one_plugin_type_is_required()
    {
        var compiler = new ScriptCompiler();

        var none = await Assert.ThrowsAsync<ScriptCompilationException>(async () =>
        {
            await using var script = compiler.Compile("public class Foo { }");
            script.CreatePlugin();
        });
        Assert.Contains("no public non-abstract", none.Message);

        var many = await Assert.ThrowsAsync<ScriptCompilationException>(async () =>
        {
            await using var script = compiler.Compile(
                "using Cordis; public class A : Plugin { protected override void Apply(Context c) { } } public class B : A { }");
            script.CreatePlugin();
        });
        Assert.Contains("multiple IPlugin", many.Message);
    }

    [Fact]
    public async Task Collectible_context_is_reclaimed_after_release()
    {
        var weak = await MountAndReleaseAsync();

        for (var i = 0; weak.IsAlive && i < 100; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(10);
        }

        Assert.False(weak.IsAlive);
    }

    [Fact]
    public async Task Explicit_unmount_releases_the_context_while_the_parent_stays_alive()
    {
        var (ctx, weak) = await MountAndReleaseWithoutParentDisposalAsync();

        for (var i = 0; weak.IsAlive && i < 100; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(10);
        }

        GC.KeepAlive(ctx);
        Assert.False(weak.IsAlive);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Retirement_is_bounded_idempotent_and_does_not_pin_retained_snapshots()
    {
        var tracker = new RetiredArtifactTracker(capacity: 2);
        var snapshots = await RetireThreeAsync(tracker);
        Assert.Equal(2, tracker.Snapshot().Count);
        Assert.Equal(new long[] { 2, 3 }, tracker.Snapshot().Select(entry => entry.Generation));
        for (var attempt = 0; attempt < 12 && snapshots.Any(entry => entry.IsRetained); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(25);
        }

        Assert.All(snapshots, entry => Assert.Equal(RetiredArtifactState.Reclaimed, entry.State));
        Assert.Empty(tracker.CheckRetainedContexts(TimeSpan.Zero));
        GC.KeepAlive(tracker);
        GC.KeepAlive(snapshots);
    }

    [Fact]
    public async Task Retained_capacity_overflow_is_reported_before_grace_can_hide_evicted_leaks()
    {
        var tracker = new RetiredArtifactTracker(capacity: 2);
        var compiler = new ScriptCompiler();
        var scripts = new List<CompiledScript>();
        try
        {
            for (var index = 1; index <= 6; index++)
            {
                var script = compiler.Compile(Source(index), retiredArtifacts: tracker, sourceLabel: $"limit-{index}");
                scripts.Add(script);
                await script.DisposeAsync();
                var warnings = tracker.CheckRetainedContexts(TimeSpan.FromHours(1));
                if (index <= 2) Assert.Empty(warnings);
                else Assert.Equal($"limit-{index}", Assert.Single(warnings).Source);
                Assert.True(tracker.Snapshot().Count <= 2);
                Assert.Empty(tracker.CheckRetainedContexts(TimeSpan.FromHours(1)));
            }
            GC.KeepAlive(scripts);
        }
        finally
        {
            foreach (var script in scripts) await script.DisposeAsync();
        }
    }

    [Fact]
    public async Task Capacity_incident_survives_reclamation_and_eviction_of_its_carrier()
    {
        var tracker = new RetiredArtifactTracker(capacity: 2);
        var compiler = new ScriptCompiler();
        var pinned = compiler.Compile(Source(1), retiredArtifacts: tracker, sourceLabel: "pinned");
        var second = compiler.Compile(Source(2), retiredArtifacts: tracker, sourceLabel: "second");
        await pinned.DisposeAsync();
        await second.DisposeAsync();
        var carrier = await RetireCarrierAsync(tracker);
        for (var attempt = 0; attempt < 20 && carrier.IsAlive; attempt++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            await Task.Delay(25);
        }
        Assert.False(carrier.IsAlive);
        var replacement = compiler.Compile(Source(4), retiredArtifacts: tracker, sourceLabel: "replacement");
        await replacement.DisposeAsync();
        Assert.DoesNotContain(tracker.Snapshot(), item => item.Source == "carrier");
        var warning = Assert.Single(tracker.CheckRetainedContexts(TimeSpan.FromHours(1)));
        Assert.Equal("carrier", warning.Source);
        Assert.Empty(tracker.CheckRetainedContexts(TimeSpan.FromHours(1)));
        GC.KeepAlive(pinned);
        GC.KeepAlive(second);
        GC.KeepAlive(replacement);
    }

    private static async Task<WeakReference> RetireCarrierAsync(RetiredArtifactTracker tracker)
    {
        var script = new ScriptCompiler().Compile(Source(3), retiredArtifacts: tracker, sourceLabel: "carrier");
        await script.DisposeAsync();
        return tracker.Snapshot()[^1].Context;
    }

    private static async Task<RetiredArtifact[]> RetireThreeAsync(RetiredArtifactTracker tracker)
    {
        var compiler = new ScriptCompiler();
        var scripts = Enumerable.Range(1, 3).Select(value => compiler.Compile(
            Source(value), retiredArtifacts: tracker, sourceLabel: $"source-{value}", packageId: "probe")).ToArray();
        Assert.Empty(tracker.Snapshot());
        var snapshots = new List<RetiredArtifact>();
        foreach (var script in scripts)
        {
            await script.DisposeAsync();
            await script.DisposeAsync();
            snapshots.Add(tracker.Snapshot()[^1]);
        }

        Assert.All(snapshots, entry => Assert.True(entry.UnloadRequested && entry.IsRetained));
        Assert.Empty(tracker.CheckRetainedContexts(Timeout.InfiniteTimeSpan));
        var limit = Assert.Single(tracker.CheckRetainedContexts(TimeSpan.FromHours(1)));
        Assert.True(limit.RetentionLimitExceeded);
        Assert.Equal("source-3", limit.Source);
        var warnings = tracker.CheckRetainedContexts(TimeSpan.Zero);
        Assert.Single(warnings);
        Assert.All(warnings, entry => Assert.Equal("probe", entry.PackageId));
        Assert.Empty(tracker.CheckRetainedContexts(TimeSpan.Zero));
        GC.KeepAlive(scripts);
        return snapshots.ToArray();
    }

    // Kept in its own method so no test-frame local keeps the plugin, handle,
    // or script alive once this returns — the unload assertion depends on it.
    private static async Task<WeakReference> MountAndReleaseAsync()
    {
        var ctx = new Context();
        var script = new ScriptCompiler().Compile(Source(7));
        var handle = ctx.Plugin(script.CreatePlugin());
        Assert.True(handle.IsActive);
        var weak = new WeakReference(script.LoadContext);

        await handle.DisposeAsync();
        await script.DisposeAsync();
        await ctx.DisposeAsync();
        return weak;
    }

    private static async Task<(Context Context, WeakReference LoadContext)> MountAndReleaseWithoutParentDisposalAsync()
    {
        var ctx = new Context();
        var script = new ScriptCompiler().Compile(Source(8));
        var handle = ctx.Plugin(script.CreatePlugin());
        var weak = new WeakReference(script.LoadContext);

        await handle.DisposeAsync();
        await script.DisposeAsync();
        return (ctx, weak);
    }
}
