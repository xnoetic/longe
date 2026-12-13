using Cordis.Loader;

namespace Cordis.Console.Tests;

/// <summary>
/// Longe S-5, A-33. Library layer of the trusted management path: disabling a provider parks its
/// consumer, and enabling it again recomputes the consumer with a new instance. The Longe Host
/// does not expose its composition, so this path is not reachable from the real entry.
/// </summary>
public class ConsoleDisabledRecomputeTests
{
    public interface IMarker
    {
    }

    private sealed class Marker : IMarker;

    private static int s_provided;
    private static readonly List<IMarker> s_seen = [];

    private sealed class Provider : Plugin
    {
        protected override void Apply(Context context)
        {
            Interlocked.Increment(ref s_provided);
            context.Provide<IMarker>(new Marker());
        }
    }

    [Inject(typeof(IMarker))]
    private sealed class Consumer : Plugin
    {
        protected override void Apply(Context context)
        {
            lock (s_seen) s_seen.Add(context.Require<IMarker>());
        }
    }

    [Fact]
    public async Task Enabling_a_disabled_provider_again_reactivates_its_consumer_once()
    {
        s_provided = 0;
        lock (s_seen) s_seen.Clear();
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        catalog.Register("provider", () => new Provider());
        catalog.Register("consumer", () => new Consumer());
        var context = new Context();
        var loader = new CompositionLoader(catalog, _ => null);
        var management = new ConsoleManagement(context, loader, [.. catalog.Names]);
        context.Provide(management);
        var mounted = await loader.LoadAsync(context, """
            plugins:
              - { id: provider, name: provider }
              - { id: consumer, name: consumer }
            """);
        management.Attach(mounted);
        await context.StartAsync();
        try
        {
            Assert.Equal(1, s_provided);
            var disabled = await management.ApplyPatchAsync(
                "patches:\n  - { id: provider, disabled: true }", mounted.Revision);
            Assert.True(disabled.Completed, disabled.Failure);
            var parked = (await management.GetStateAsync()).Fibers.Single(f => f.RowId == "consumer");
            Assert.Equal("pending", parked.Bucket);
            Assert.Null(context.Get<IMarker>());

            var enabled = await management.ApplyPatchAsync(
                "patches:\n  - { id: provider, disabled: false }", mounted.Revision);
            Assert.True(enabled.Completed, enabled.Failure);
            var state = await management.GetStateAsync();
            Assert.Equal("active", state.Fibers.Single(f => f.RowId == "consumer").Bucket);
            Assert.Equal(2, s_provided);
            IMarker[] seen;
            lock (s_seen) seen = [.. s_seen];
            Assert.Equal(2, seen.Length);
            Assert.NotSame(seen[0], seen[1]);
            Assert.Same(seen[1], context.Get<IMarker>());
        }
        finally
        {
            await mounted.DisposeAsync();
            await context.DisposeAsync();
        }
    }
}
