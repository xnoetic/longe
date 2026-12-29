using System.Text.Json;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Tests;

// Memory S-3, R-4, A-5 / D-107 (#283). Only synthetic text and loopback endpoints.
public sealed partial class DesktopMemoryTests
{
    private const string Canary = "SYNTHETIC_MEMORY_283";
    private const string Echo = "SYNTHETIC_REPLY_283";

    private static void SeedPin(DesktopHarness h, string session) =>
        Assert.True(h.Call("memorySave", new { action = "create", session, content = Canary,
            category = "context", scopeKind = "global", sensitivityLevel = "Secret", pinned = true })
            .GetProperty("ok").GetBoolean());

    private static async Task ReopenRoutes(DesktopHarness h)
    {
        await h.Desk.DisposeAsync();
        h.Desk = new AgentDesk(h.Binding, [new PracticeModel()], TimeProvider.System,
            directory: new ProviderHub(h.Binding, _ => new InMemorySecret()),
            journal: new Journal(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate),
            effects: new DocumentService(Path.Combine(h.Store, "effects"), h.Binding.Identity, TimeProvider.System));
    }

    private static void Register(DesktopHarness h, string route, LoopbackLlmEndpoint endpoint, bool high) =>
        h.Call("provider", new { action = "save", route, profile = new
        {
            kind = "openai-compatible", baseURL = endpoint.Base + "v1",
            egressTrustLevel = high ? "internal-only" : "external-byok",
            models = new[] { new { id = "m" } }
        } }, owner: true);

    private static void CarryAll(DesktopHarness h, string session, string model) =>
        h.Call("route", new { session, model, expected = h.Call("snapshot", new { session }).GetProperty("seq").GetInt64(),
            references = Array.Empty<long>(), all = true, external = true }, owner: true);

    private static string? Watermark(JsonElement snapshot) =>
        snapshot.GetProperty("memory").GetProperty("watermark").GetString();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D107_OnlyAcceptedSourceOwnsSnapshotAndWatermark_AfterRestart(bool trustedBackup)
    {
        await using var primary = new LoopbackLlmEndpoint("unused") { Status = 429 };
        await using var backup = new LoopbackLlmEndpoint(trustedBackup ? Echo : "public");
        await using var h = new DesktopHarness();
        await ReopenRoutes(h);
        Register(h, "first", primary, !trustedBackup);
        Register(h, "second", backup, trustedBackup);
        h.Call("provider", new { action = "group", group = new { id = "m11switch", name = "合成切源", strategy = "order",
            sources = new[] { new { provider = "first", model = "m" }, new { provider = "second", model = "m" } } } }, true);
        var session = h.CreateSession();
        h.RouteModel(session, "group:m11switch", true);
        SeedPin(h, session);
        var done = await h.SendAndWaitAsync(session, "SYNTHETIC_REQUEST_283");
        Assert.Equal("completed", done.GetProperty("phase").GetString());
        Assert.Equal(!trustedBackup, Assert.Single(primary.Seen).Contains(Canary, StringComparison.Ordinal));
        Assert.Equal(trustedBackup, Assert.Single(backup.Seen).Contains(Canary, StringComparison.Ordinal));
        var expected = trustedBackup ? "Secret" : "Public";
        Assert.Equal(expected, Watermark(done));
        await ReopenRoutes(h);
        Assert.Equal(expected, Watermark(h.Call("snapshot", new { session })));
        using (var journal = new Journal(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate))
        {
            var log = journal.Read(session);
            Assert.False(log.ReadOnly);
            if (trustedBackup)
            {
                var pinned = Assert.Single(log.MemorySnapshots);
                Assert.Equal(SensitivityLevel.Secret, Assert.Single(pinned.Entries).SensitivityLevel);
                Assert.Equal(log.Events.Single(e => e.Item.Kind == "accepted").Seq, pinned.SequenceNumber);
            }
            else Assert.Empty(log.MemorySnapshots);
            Assert.DoesNotContain(Canary, TestWire.Text(log.Events));
        }

        CarryAll(h, session, trustedBackup ? "first/m" : "second/m");
        if (trustedBackup)
        {
            foreach (var executor in new[] { "longe", "liupei" })
            {
                var error = await Assert.ThrowsAsync<DeskError>(() => h.SendAndWaitAsync(session, "继续", executor));
                Assert.Equal("WATERMARK_EXCEEDED", error.Code);
            }
            Assert.DoesNotContain(Echo, Assert.Single(primary.Seen));
        }
        else
        {
            var continued = await h.SendAndWaitAsync(session, "继续");
            Assert.Equal("completed", continued.GetProperty("phase").GetString());
            Assert.Equal("Public", Watermark(continued));
            Assert.Equal(2, backup.Seen.Count);
            Assert.All(backup.Seen, payload => Assert.DoesNotContain(Canary, payload));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D107_SwitchDuringValidationReprojectsBeforeAnySend(bool trustedBackup)
    {
        await using var first = new LoopbackLlmEndpoint("unused");
        await using var second = new LoopbackLlmEndpoint("ok");
        await using var h = new DesktopHarness();
        await h.Desk.DisposeAsync();
        var hub = new ProviderHub(h.Binding, _ => new InMemorySecret());
        // Directly simulate a change in provider health between admission and
        // GroupTask.Check, distinct from explicit owner revocation via the desk.
        var boundary = h.Binding with
        {
            AtBoundary = (run, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                hub.Update(JsonSerializer.SerializeToElement(new { action = "suspend", route = "first", enabled = false }, TestWire.Json));
                run();
                return Task.CompletedTask;
            }
        };
        h.Desk = new AgentDesk(boundary, [new PracticeModel()], TimeProvider.System, directory: hub);
        Register(h, "first", first, !trustedBackup);
        Register(h, "second", second, trustedBackup);
        h.Call("provider", new { action = "group", group = new { id = "precheck", name = "模拟健康切换", strategy = "order",
            sources = new[] { new { provider = "first", model = "m" }, new { provider = "second", model = "m" } } } }, true);
        var session = h.CreateSession();
        h.RouteModel(session, "group:precheck", true);
        SeedPin(h, session);
        var done = await h.SendAndWaitAsync(session, "SYNTHETIC_ROUTE_CHECK");
        Assert.Equal("completed", done.GetProperty("phase").GetString());
        Assert.Empty(first.Seen);
        var payload = Assert.Single(second.Seen);
        Assert.Equal(trustedBackup, payload.Contains(Canary, StringComparison.Ordinal));
        Assert.Equal(2, payload.Split("SYNTHETIC_ROUTE_CHECK", StringSplitOptions.None).Length);
        Assert.Equal(trustedBackup ? "Secret" : "Public", Watermark(done));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(502)]
    public async Task D107_AmbiguousFailureCannotDowngradeEvenBeforeAnAnswer(int status)
    {
        await using var first = new LoopbackLlmEndpoint("unused") { Status = status };
        await using var second = new LoopbackLlmEndpoint("unused");
        await using var h = new DesktopHarness();
        await ReopenRoutes(h);
        Register(h, "first", first, true);
        Register(h, "second", second, false);
        h.Call("provider", new { action = "group", group = new { id = "uncertain", name = "模拟中断", strategy = "order",
            sources = new[] { new { provider = "first", model = "m" }, new { provider = "second", model = "m" } } } }, true);
        var session = h.CreateSession();
        h.RouteModel(session, "group:uncertain", true);
        SeedPin(h, session);
        var done = await h.SendAndWaitAsync(session, "SYNTHETIC_AMBIGUOUS");
        Assert.Contains(Canary, Assert.Single(first.Seen));
        Assert.Equal("Secret", Watermark(done));
        Assert.Empty(second.Seen);
        await ReopenRoutes(h);
        Assert.Equal("Secret", Watermark(h.Call("snapshot", new { session })));
        using var journal = new Journal(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate);
        Assert.Empty(journal.Read(session).MemorySnapshots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D107_RecoverDistinguishesIntentFromUnresolvedDispatch(bool dispatched)
    {
        await using var h = new DesktopHarness();
        await h.Desk.DisposeAsync();
        var id = Wire.Id();
        var task = Wire.Id();
        const string step = "1/1/synthetic";
        Journal Open() => new(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate);
        using (var journal = Open())
        {
            var s = journal.Create(id);
            journal.Append(s, new Note("accepted", "test", task, JobState.Accepted, Wire.Id(), "hash", Generation: 1));
            journal.Append(s, new Note("running", "", task, JobState.Running, Generation: 1));
            journal.Append(s, new Note("modelIntent", Task: task, Step: step, Generation: 1));
            if (dispatched) journal.Append(s, new Note("dispatch", Task: task, Step: step, Generation: 1,
                PendingMemoryLevel: SensitivityLevel.Secret));
        }
        var expected = dispatched ? SensitivityLevel.Secret : SensitivityLevel.Public;
        using (var journal = Open())
        {
            var s = journal.Read(id);
            Assert.Equal(expected, s.WatermarkLevel);
            journal.Recover(s);
            Assert.False(s.Busy);
            Assert.Empty(s.MemorySnapshots);
            var interrupted = Assert.Single(s.Events, e => e.Item.Kind == "modelInterrupted");
            Assert.Equal(dispatched ? "MODEL_OUTCOME_UNKNOWN" : "MODEL_NOT_STARTED", interrupted.Item.Code);
        }
        using var after = Open();
        Assert.Equal(expected, after.Read(id).WatermarkLevel);
    }

    private sealed class UnavailableMockSecret : IDeviceSecret
    {
        public bool Available => true;
        public byte[] Resolve() => throw new DeskError("NO_CREDENTIAL");
        public void Save(byte[] value) { }
        public void Clear() { }
    }

    [Fact]
    public async Task D107_AsyncAdapterFailsBeforeTransport_NoDeliveryAndNoWatermark()
    {
        await using var endpoint = new LoopbackLlmEndpoint("unused");
        await using var h = new DesktopHarness();
        await h.Desk.DisposeAsync();
        h.Desk = new AgentDesk(h.Binding, [new PracticeModel()], TimeProvider.System,
            directory: new ProviderHub(h.Binding, _ => new UnavailableMockSecret()));
        Register(h, "offline", endpoint, true);
        h.Call("provider", new { action = "key", route = "offline", secret = "mock-value-never-stored" }, true);
        var session = h.CreateSession();
        h.RouteModel(session, "offline/m", true);
        SeedPin(h, session);
        var done = await h.SendAndWaitAsync(session, "SYNTHETIC_NO_SEND");
        Assert.Empty(endpoint.Seen);
        Assert.Equal("Public", Watermark(done));
        using var journal = new Journal(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate);
        var log = journal.Read(session);
        Assert.Empty(log.MemorySnapshots);
        Assert.Equal("MODEL_NOT_STARTED", Assert.Single(log.Events, e => e.Item.Kind == "modelInterrupted").Item.Code);
    }

    private sealed class AttemptProbe(string outcome) : IModel
    {
        public ModelProfile Profile { get; } = new("attempt", "合成模型", "local", false, 262144, 2048, Dialogue: true);
        public bool AllowRetry => false;
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Assert.Contains(Canary, ConcatTurnMessages(turn));
            if (outcome == "not-started") throw new DeskError("REVOKED");
            if (outcome == "partial") onText(Echo);
            return Task.FromException<Completion>(new ModelError("TRANSPORT", settled: true));
        }
    }

    [Theory]
    [InlineData("not-started", "Public", 0)]
    [InlineData("unknown", "Secret", 0)]
    [InlineData("partial", "Secret", 1)]
    public async Task D107_DistinguishesUnsentUncertainAndVisibleOutput(string outcome, string expected, int blocks)
    {
        var model = new AttemptProbe(outcome);
        await using var h = new DesktopHarness(model);
        var session = h.CreateSession();
        h.RouteModel(session, model.Profile.Id);
        SeedPin(h, session);
        Assert.Equal(expected, Watermark(await h.SendAndWaitAsync(session, "合成请求")));
        using var journal = new Journal(h.Store, h.Binding.Identity, TimeProvider.System, storage: h.Gate);
        var log = journal.Read(session);
        Assert.Equal(expected, log.WatermarkLevel.ToString());
        Assert.Equal(blocks, log.MemorySnapshots.Count);
        Assert.Single(log.Events, e => e.Item.Kind == "dispatch");
    }
}
