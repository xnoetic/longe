using Cordis;

namespace Cordis.Scripting.Tests;

/// <summary>异步 Apply 必须先归 registry 所有，再等待完成；Stop/Undefine 到真正静止才返回。</summary>
public class DynamicPackageOwnershipTests
{
    private const string Source = "public sealed class Probe : Cordis.Plugin { protected override void Apply(Cordis.Context context) {} }";
    private sealed class PublishedProbe;
    private sealed class GatedPlugin(bool fail = false) : IPlugin
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public IReadOnlyList<Type> Inject => [];
        public async ValueTask ApplyAsync(Context context)
        {
            context.Provide(new PublishedProbe());
            context.Effect(() => Disposed = true);
            Entered.TrySetResult();
            await Release.Task;
            if (fail) throw new InvalidOperationException("gated apply failed");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Stop_or_undefine_joins_the_exact_inflight_mount(bool undefine, bool delayedCallback)
    {
        await using var context = new Context();
        var plugin = new GatedPlugin();
        PluginHandle? handle = null;
        await using var registry = new DynamicPackageRegistry(async (_, _) =>
        {
            handle = context.Plugin(plugin);
            if (delayedCallback) await handle.Completion;
            return handle;
        });
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var runReturnedBeforeApply = run.IsCompleted;
        var stop = undefine ? registry.UndefineAsync("probe", "owner").AsTask() : registry.StopAsync("probe").AsTask();
        var stopReturnedBeforeApply = stop.IsCompleted;
        plugin.Release.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        var runFailure = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(runReturnedBeforeApply, "Run claimed success before Apply settled");
        Assert.False(stopReturnedBeforeApply, "Stop/Undefine returned while the candidate was still owned and live");
        Assert.IsAssignableFrom<OperationCanceledException>(runFailure);
        Assert.NotNull(handle);
        Assert.True(handle.IsDisposed);
        Assert.False(handle.IsActive);
        Assert.True(plugin.Disposed);
        Assert.Null(context.Get<PublishedProbe>());
        if (undefine) Assert.Empty(registry.List());
        else Assert.False(Assert.Single(registry.List()).Running);
    }

    [Fact]
    public async Task Failed_apply_reclaims_the_candidate_and_preserves_failure()
    {
        await using var context = new Context();
        var plugin = new GatedPlugin(fail: true);
        PluginHandle? handle = null;
        await using var registry = new DynamicPackageRegistry((_, _) => ValueTask.FromResult(handle = context.Plugin(plugin)));
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        plugin.Release.TrySetResult();
        var error = await Assert.ThrowsAsync<PluginApplyException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("gated apply failed", error.ToString());
        Assert.True(handle!.IsDisposed);
        Assert.True(plugin.Disposed);
        Assert.Null(context.Get<PublishedProbe>());
        Assert.False(Assert.Single(registry.List()).Running);
    }

    [Fact]
    public async Task Registry_disposal_joins_inflight_candidates()
    {
        await using var context = new Context();
        var plugin = new GatedPlugin();
        var registry = new DynamicPackageRegistry((_, _) => ValueTask.FromResult(context.Plugin(plugin)));
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = registry.DisposeAsync().AsTask();
        var completedEarly = disposal.IsCompleted;
        plugin.Release.TrySetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(completedEarly);
        Assert.True(plugin.Disposed);
        Assert.Null(context.Get<PublishedProbe>());
    }
}
