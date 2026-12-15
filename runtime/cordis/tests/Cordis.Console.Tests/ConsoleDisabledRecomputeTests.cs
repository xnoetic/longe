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

    private sealed class ProbeState
    {
        private int _provided;
        private readonly List<IMarker> _seen = [];

        public int Provided => Volatile.Read(ref _provided);

        public void RecordProvide() => Interlocked.Increment(ref _provided);

        public void RecordSeen(IMarker marker)
        {
            lock (_seen) _seen.Add(marker);
        }

        public IMarker[] SnapshotSeen()
        {
            lock (_seen) return [.. _seen];
        }
    }

    private sealed class Provider(ProbeState state) : Plugin
    {
        protected override void Apply(Context context)
        {
            state.RecordProvide();
            context.Provide<IMarker>(new Marker());
        }
    }

    [Inject(typeof(IMarker))]
    private sealed class Consumer(ProbeState state) : Plugin
    {
        protected override void Apply(Context context)
        {
            state.RecordSeen(context.Require<IMarker>());
        }
    }

    [Fact]
    public async Task Enabling_a_disabled_provider_again_reactivates_its_consumer_once()
    {
        var probe = new ProbeState();
        var catalog = new PluginCatalog();
        catalog.Register("console", (ConsolePluginConfig config) => new ConsolePlugin(config));
        catalog.Register("provider", () => new Provider(probe));
        catalog.Register("consumer", () => new Consumer(probe));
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
            Assert.Equal(1, probe.Provided);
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
            Assert.Equal(2, probe.Provided);
            var seen = probe.SnapshotSeen();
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
