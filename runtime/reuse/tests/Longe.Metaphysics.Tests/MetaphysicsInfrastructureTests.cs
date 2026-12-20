using System.Globalization;
using System.Text.Json;
using Cordis;
using Longe.Core;
using Longe.Core.Session;
using Longe.Metaphysics.Contracts;
using LongePlugins.BaziAnalysis;
using LongePlugins.BaziChart;
using LongePlugins.MetaphysicsCalendar;
using LongePlugins.MetaphysicsProfiles;
using LongePlugins.ZiweiChart;

namespace Longe.Metaphysics.Tests;

public sealed class MetaphysicsInfrastructureTests
{
    private static readonly BirthProfile Birth = new(
        1987, 6, 21, "America/Los_Angeles",
        Hour: 12, Minute: 34, Precision: BirthPrecision.Minute, Longitude: -123.75m);

    [Fact]
    public async Task Private_profiles_bind_exact_session_workspace_and_identity_and_expire()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        await using var store = new MetaphysicsProfileStore(clock);
        var identity = new object();
        var scope = new MetaphysicsProfileScope("session-a", "/workspace", identity);
        var reference = store.Put(scope, Birth);

        Assert.Matches("^[0-9a-f]{32}$", reference);
        Assert.Equal(Birth, store.Get(scope, reference).Birth);
        Assert.Equal("MetaphysicsPrivateProfile { redacted }", store.Get(scope, reference).ToString());

        var wrongScopes = new[]
        {
            scope with { SessionId = "session-b" },
            scope with { WorkspaceId = "/other" },
            scope with { Identity = new object() },
        };
        foreach (var wrong in wrongScopes)
        {
            var denied = Assert.Throws<MetaphysicsException>(() => store.Get(wrong, reference));
            Assert.Equal("profile-not-found", denied.Code);
            Assert.Equal("出生资料不存在、已过期或不可访问。", denied.Message);
            store.Remove(wrong, reference);
        }

        Assert.Equal(Birth, store.Get(scope, reference).Birth);
        store.Remove(scope, reference);
        var removed = Assert.Throws<MetaphysicsException>(() => store.Get(scope, reference));
        Assert.Equal("profile-not-found", removed.Code);
        var expiring = store.Put(scope, Birth);
        clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal("profile-not-found", Assert.Throws<MetaphysicsException>(() => store.Get(scope, expiring)).Code);
    }

    [Fact]
    public async Task Profile_store_enforces_live_entry_capacity_without_eviction()
    {
        await using var store = new MetaphysicsProfileStore();
        var identity = new object();
        var scope = new MetaphysicsProfileScope("one", "/workspace", identity);
        var references = Enumerable.Range(0, 32).Select(_ => store.Put(scope, Birth)).ToArray();

        var capacity = Assert.Throws<MetaphysicsException>(() => store.Put(scope, Birth));
        Assert.Equal("profile-capacity", capacity.Code);
        Assert.Equal(Birth, store.Get(scope, references[0]).Birth);

        for (var session = 0; session < 7; session++)
        {
            var next = new MetaphysicsProfileScope($"session-{session}", "/workspace", new object());
            for (var item = 0; item < 32; item++)
                store.Put(next, Birth);
        }

        Assert.Equal("profile-capacity", Assert.Throws<MetaphysicsException>(
            () => store.Put(new MetaphysicsProfileScope("last", "/workspace", new object()), Birth)).Code);
        Assert.Equal(Birth, store.Get(scope, references[0]).Birth);
    }

    [Fact]
    public async Task Session_disposal_clears_exact_identity_and_plugin_unload_drains_timer_and_entries()
    {
        await using var context = new Context();
        var plugin = context.Plugin(new MetaphysicsProfilesPlugin());
        await plugin.AwaitSettledAsync();
        var store = Assert.IsType<MetaphysicsProfileStore>(context.Require<IMetaphysicsProfiles>());
        var session = NewSession(context, "/workspace");
        var scope = ScopeOf(session);
        var reference = store.Put(scope, Birth);

        await context.Events.ParallelAsync(CoreEvents.SessionDisposed, session);
        Assert.Equal("profile-not-found", Assert.Throws<MetaphysicsException>(() => store.Get(scope, reference)).Code);

        var second = store.Put(scope, Birth);
        await plugin.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => store.Get(scope, second));
        Assert.Null(context.Get<IMetaphysicsProfiles>());
    }

    private static async Task Add(Context context, Plugin plugin)
    {
        var handle = context.Plugin(plugin);
        await handle.AwaitSettledAsync();
    }

    private static InMemorySession NewSession(Context context, string cwd)
    {
        var id = SessionId.Create();
        return new InMemorySession(context, id, header: new SessionHeader(id, 1, cwd: cwd));
    }

    private static MetaphysicsProfileScope ScopeOf(ISession session)
        => new(session.Id.Value, session.Header.Cwd!, session);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan by) => Now += by;
    }
}
