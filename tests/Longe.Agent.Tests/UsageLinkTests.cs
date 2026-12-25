using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-43 / R-8 / R-33 / S-64. Live ProviderHub auto-linking, explicit sub2api linking/unlinking,
// route/key mutation race rejection, and link override persistence.
public sealed class UsageLinkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("longe-usage-link-").FullName;
    private readonly TestClock _clock = new();
    private readonly MemorySecrets _secrets = new();

    public void Dispose() => Directory.Delete(_root, true);

    private DeskBinding Binding() => new(
        "ai.longe.workbench@test",
        _root,
        1,
        new string('b', 64),
        ["sessions@1", "agent@1", "models@1"],
        "",
        (action, _) => { action(); return Task.CompletedTask; });

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, TestWire.Json);

    [Fact]
    public async Task S64_ProviderHub_auto_links_five_supported_providers_and_skips_keyless_loopback()
    {
        await using var hub = new ProviderHub(Binding(), _secrets.Get, _clock);
        var routes = new (string Route, string Name, string BaseUrl, string Api, string? Key)[]
        {
            ("deepseek", "DeepSeek 主号", "https://api.deepseek.com/v1", "openai-completions", "sk-ds"),
            ("kimi-code", "Kimi Coding", "https://api.kimi.com/coding/v1", "anthropic-messages", "sk-kimi"),
            ("bigmodel-cn", "BigModel 国内", "https://open.bigmodel.cn/api/coding/paas/v4", "openai-completions", "sk-bm"),
            ("zai-global", "z.ai 国际", "https://api.z.ai/api/coding/paas/v4", "openai-completions", "sk-zai"),
            ("opencode-go", "OpenCode Go", "https://opencode.ai/zen/go/v1", "openai-completions", "sk-oc"),
            ("local-ollama", "本机无密", "http://127.0.0.1:11434/v1", "openai-completions", null),
            ("my-gateway", "自建网关", "https://gateway.example.test/v1", "openai-completions", "sk-gw"),
        };

        foreach (var r in routes)
        {
            hub.Update(Json(new
            {
                action = "save",
                route = r.Route,
                profile = new { displayName = r.Name, api = r.Api, baseUrl = r.BaseUrl }
            }));
            if (r.Key is not null)
                hub.Update(Json(new { action = "key", route = r.Route, secret = r.Key }));
        }

        using var http = UsageHttp.CreateClient();
        await using var usage = new UsageService(Binding(), hub, _secrets.Get, new UsageProviderCatalog(http), timeProvider: _clock);
        var snap = await usage.ReadAsync();

        var derivedIds = snap.Accounts.Select(a => (a.Account.Id, a.Account.Provider, a.Account.Name)).ToArray();
        Assert.Contains(("link:deepseek", "deepseek", "DeepSeek 主号"), derivedIds);
        Assert.Contains(("link:kimi-code", "kimi", "Kimi Coding"), derivedIds);
        Assert.Contains(("link:bigmodel-cn", "bigmodel", "BigModel 国内"), derivedIds);
        Assert.Contains(("link:zai-global", "zai", "z.ai 国际"), derivedIds);
        Assert.Contains(("link:opencode-go", "opencode-go", "OpenCode Go"), derivedIds);
        Assert.Equal(5, snap.Accounts.Count);

        // Keyless loopback route is omitted; remote keyed custom gateway appears in UnlinkedRoutes.
        var unlinked = Assert.Single(snap.UnlinkedRoutes);
        Assert.Equal("my-gateway", unlinked.Route);
        Assert.Equal("gateway.example.test", unlinked.Host);
    }

    [Fact]
    public async Task S64_Explicit_sub2api_link_fetch_key_mutation_and_unlink()
    {
        await using var hub = new ProviderHub(Binding(), _secrets.Get, _clock);
        hub.Update(Json(new
        {
            action = "save",
            route = "gw",
            profile = new { displayName = "团队网关", api = "openai-completions", baseUrl = "https://gw.example.test/v1" }
        }));
        hub.Update(Json(new { action = "key", route = "gw", secret = "sk-first" }));

        var provider = new StubProvider("sub2api", [], explicitLink: true, supportsEndpoint: true);
        await using var usage = new UsageService(Binding(), hub, _secrets.Get, new StubCatalog(provider), timeProvider: _clock);

        var linked = await usage.LinkAsync("gw", "sub2api");
        Assert.Equal("link:gw", linked.Id);
        Assert.Equal(1, linked.Revision);
        Assert.True(linked.Link!.Explicit);
        Assert.Equal("https://gw.example.test/v1", linked.Endpoint);

        await usage.RefreshAsync("link:gw");
        Assert.Equal([("link:gw", "sk-first")], provider.Calls);
        var afterFetch = Assert.Single((await usage.ReadAsync()).Accounts);
        Assert.Equal("ok", afterFetch.Status);
        Assert.Equal(42m, afterFetch.Reading!.Windows[0].RemainingPercent);
        Assert.DoesNotContain("sk-first", JsonSerializer.Serialize(afterFetch));

        // Rotating key in ProviderHub discards cached reading immediately
        hub.Update(Json(new { action = "key", route = "gw", secret = "sk-second" }));
        var afterRotate = Assert.Single((await usage.ReadAsync()).Accounts);
        Assert.Null(afterRotate.Reading);
        Assert.Equal("never", afterRotate.Status);

        // Editing link thresholds via CAS preserves revision progression and rejects credentials/endpoint
        var edited = await usage.SaveAsync(new("sub2api", "ignored", Enabled: true, Alerts: new(30, 10, 2)), "link:gw", linked.Revision);
        Assert.Equal(2, edited.Revision);
        Assert.Equal("团队网关", edited.Name);
        Assert.Equal("bad-input", (await Assert.ThrowsAsync<UsageException>(() =>
            usage.SaveAsync(new("sub2api", "x", Credentials: new Dictionary<string, string> { ["apiKey"] = "leak" }), "link:gw", 2).AsTask())).Code);
        Assert.Equal("bad-input", (await Assert.ThrowsAsync<UsageException>(() =>
            usage.SaveAsync(new("sub2api", "x", Endpoint: "https://evil.test"), "link:gw", 2).AsTask())).Code);

        // Unlink restores route to UnlinkedRoutes
        await usage.UnlinkAsync("link:gw", 2);
        var snap = await usage.ReadAsync();
        Assert.Empty(snap.Accounts);
        Assert.Single(snap.UnlinkedRoutes, r => r.Route == "gw");
    }

    // D-41. A key the bundled workbench took over stays where an earlier signature saved it.
    [Fact]
    public async Task S64_A_key_saved_under_an_earlier_signature_still_answers_usage()
    {
        DeskBinding Signed(string name) => Binding() with
        {
            Identity = "ai.longe.workbench@" + name,
            Store = Directory.CreateDirectory(Path.Combine(_root, name)).FullName,
        };
        var before = Signed("before");
        await using (var old = new ProviderHub(before,
            route => _secrets.Get(ProviderHub.Place(before.Identity, Path.Combine(Wire.Absolute(before.Store), "connection"), route)), _clock))
        {
            old.Update(Json(new { action = "save", route = "ds",
                profile = new { displayName = "DeepSeek", api = "openai-completions", baseUrl = "https://api.deepseek.com/v1" } }));
            old.Update(Json(new { action = "key", route = "ds", secret = "sk-kept" }));
        }

        var now = Signed("now") with { Providers = new(Path.Combine(_root, "shared"), [new(before.Identity, before.Store)]) };
        await using var hub = new ProviderHub(now, route => _secrets.Get("shared/" + route), _clock, _secrets.Get);
        var provider = new StubProvider("deepseek", [new("api.deepseek.com")]);
        await using var usage = new UsageService(now, hub, _secrets.Get, new StubCatalog(provider), timeProvider: _clock);
        await usage.RefreshAsync("link:ds");
        Assert.Equal([("link:ds", "sk-kept")], provider.Calls);
        Assert.Equal("ok", Assert.Single((await usage.ReadAsync()).Accounts).Status);
    }

    [Fact]
    public async Task S64_Route_change_during_inflight_fetch_discards_stale_result_and_missing_key_reports_auth()
    {
        await using var hub = new ProviderHub(Binding(), _secrets.Get, _clock);
        hub.Update(Json(new
        {
            action = "save",
            route = "ds",
            profile = new { displayName = "DeepSeek", api = "openai-completions", baseUrl = "https://api.deepseek.com/v1" }
        }));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new StubProvider("deepseek", [new("api.deepseek.com")]);
        await using var usage = new UsageService(Binding(), hub, _secrets.Get, new StubCatalog(provider), timeProvider: _clock);

        // Missing key reports auth with clear settings hint
        await usage.RefreshAsync("link:ds");
        var missing = Assert.Single((await usage.ReadAsync()).Accounts);
        Assert.Equal("auth", missing.Status);
        Assert.Contains("模型设置", missing.Error);

        // Save key, start slow fetch, rotate key mid-flight -> stale result must NOT publish
        _clock.Advance(TimeSpan.FromSeconds(20));
        hub.Update(Json(new { action = "key", route = "ds", secret = "sk-one" }));
        provider.Handler = async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return new UsageReading([new("old", "Old", 5)], []);
        };
        var task = usage.RefreshAsync("link:ds").AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        hub.Update(Json(new { action = "key", route = "ds", secret = "sk-two" }));
        release.SetResult();
        await task;

        var afterRace = Assert.Single((await usage.ReadAsync()).Accounts);
        Assert.Null(afterRace.Reading);
        Assert.Equal("never", afterRace.Status);
    }

    [Fact]
    public void S64_LinkMatcher_rejects_overlapping_rules_and_non_apiKey_required_fields()
    {
        var overlap = new IUsageProvider[]
        {
            new StubProvider("a", [new("api.shared.test", ["/v1"])]),
            new StubProvider("b", [new("api.shared.test", ["/v1/sub"])]),
        };
        Assert.Throws<InvalidOperationException>(() => UsageLinkMatcher.ValidateCatalog(overlap));

        var badField = new IUsageProvider[]
        {
            new StubProvider("c", [new("api.only.test")], requiredField: "accessToken"),
        };
        Assert.Throws<InvalidOperationException>(() => UsageLinkMatcher.ValidateCatalog(badField));
    }

    private sealed class MemorySecrets
    {
        private readonly ConcurrentDictionary<string, byte[]> _map = new(StringComparer.Ordinal);
        public IDeviceSecret Get(string id) => new Slot(_map, id);

        private sealed class Slot(ConcurrentDictionary<string, byte[]> map, string id) : IDeviceSecret
        {
            public bool Available => true;
            public void Save(byte[] value) => map[id] = [.. value];
            public byte[] Resolve() => map.TryGetValue(id, out var v) ? [.. v] : throw new DeskError("NO_CREDENTIAL");
            public void Clear() => map.TryRemove(id, out _);
        }
    }

    private sealed class StubCatalog(params IUsageProvider[] providers) : IUsageProviderCatalog
    {
        public IReadOnlyList<IUsageProvider> Providers { get; } = providers;
    }

    private sealed class StubProvider(
        string id,
        IReadOnlyList<UsageLinkRule> links,
        bool explicitLink = false,
        bool supportsEndpoint = false,
        string requiredField = "apiKey") : IUsageProvider
    {
        public List<(string AccountId, string Secret)> Calls { get; } = [];
        public Func<UsageAccount, IReadOnlyDictionary<string, string>, CancellationToken, ValueTask<UsageReading>>? Handler { get; set; }

        public UsageProviderDefinition Definition { get; } = new(
            id, id, "Stub",
            [new(requiredField, requiredField, "Help")],
            "https://example.test",
            SupportsEndpoint: supportsEndpoint,
            Links: links.Count > 0 ? links : null,
            ExplicitLink: explicitLink);

        public ValueTask<UsageReading> FetchAsync(UsageAccount account, IReadOnlyDictionary<string, string> credentials, CancellationToken cancellation = default)
        {
            Calls.Add((account.Id, credentials.GetValueOrDefault(requiredField, "")));
            if (Handler is not null) return Handler(account, credentials, cancellation);
            return ValueTask.FromResult(new UsageReading([new("w", "5小时", 42m)], []));
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
