using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis;
using Cordis.Loader;
using Longe.Core;
using Longe.TestSupport;

namespace Longe.Extensions.Tests;

/// <summary>
/// K56（#774）：Client inspect 有界——无活页面预检失败、clientInspectTimeoutMs
/// 超时 settle 为 provider-error（带回首个失败诊断）、先失败后成功仍成功、
/// registry dispose 把 pending 以 cancelled 结束、配置绑定默认 10000 且拒越界值。
/// </summary>
public sealed class CordisInspectBoundsTests
{
    private static readonly JsonNode ObjectInput = JsonNode.Parse("""{"type":"object"}""")!;
    private static readonly JsonNode AnyOutput = JsonNode.Parse(
        """{"description":"JSON data owned by this inspect provider."}""")!;

    private static readonly CordisInspectProviderManifest ClientProvider = new(
        "watcher",
        "Watches page state.",
        [new CordisInspectMethodManifest("peek", "Peek at one item.", ObjectInput, AnyOutput)]);

    private sealed class Presence(bool live) : IRemoteClientPresence
    {
        public bool HasLiveClient => live;
    }

    private sealed class Agent(SessionId id) : FakeAgentBase
    {
        public override SessionId Id => id;
    }

    private static CordisInspectRegistry Registry(Context context, int timeoutMs = 50)
    {
        var registry = new CordisInspectRegistry(
            context, () => TimeSpan.FromMilliseconds(timeoutMs));
        registry.SyncClientManifest([ClientProvider]);
        return registry;
    }

    [Fact]
    public async Task Client_query_fails_before_dispatch_without_a_live_page()
    {
        var context = new Context();
        context.Provide<IRemoteClientPresence>(new Presence(live: false));
        var registry = Registry(context);
        var agent = new Agent(SessionId.Create());

        // 无活页面：在派发 inspect-query 事件之前直接失败，消息指回重连 Harness 页面。
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await registry.QueryAsync(
                CordisInspectPlatform.Client, "watcher", "peek", null, agent, CancellationToken.None));
        Assert.Contains("has no connected Harness page", failure.Message, StringComparison.Ordinal);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Client_query_times_out_as_provider_error_with_first_failure()
    {
        var context = new Context();
        context.Provide<IRemoteClientPresence>(new Presence(live: true));
        var registry = Registry(context, timeoutMs: 50);
        var agent = new Agent(SessionId.Create());

        string? requestId = null;
        context.On<JsonObject>("cordis/inspect-query", request => { requestId = request["requestId"]!.GetValue<string>(); });
        var query = registry.QueryAsync(
            CordisInspectPlatform.Client, "watcher", "peek", null, agent, CancellationToken.None);

        // 页面只回失败应答：不认领、不结束，但保留首个失败诊断给超时消息。
        Assert.False(registry.ResolveClientQuery(agent, requestId!,
            CordisInspectQueryResolution.Failed("provider-error", "page blew up")).Accepted);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await query);
        Assert.Contains("provider-error", failure.Message, StringComparison.Ordinal);
        Assert.Contains("page blew up", failure.Message, StringComparison.Ordinal);
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Client_query_succeeds_when_a_later_page_response_is_valid()
    {
        var context = new Context();
        context.Provide<IRemoteClientPresence>(new Presence(live: true));
        var registry = Registry(context, timeoutMs: 5_000);
        var agent = new Agent(SessionId.Create());

        string? requestId = null;
        context.On<JsonObject>("cordis/inspect-query", request => { requestId = request["requestId"]!.GetValue<string>(); });
        var query = registry.QueryAsync(
            CordisInspectPlatform.Client, "watcher", "peek", null, agent, CancellationToken.None);

        Assert.False(registry.ResolveClientQuery(agent, requestId!,
            CordisInspectQueryResolution.Failed("provider-error", "page blew up")).Accepted);
        Assert.False(registry.ResolveClientQuery(new Agent(agent.Id), requestId!,
            CordisInspectQueryResolution.Succeeded(JsonValue.Create(99))).Accepted);
        Assert.True(registry.ResolveClientQuery(agent, requestId!,
            CordisInspectQueryResolution.Succeeded(JsonValue.Create(42))).Accepted);

        Assert.Equal(42, (await query)!.GetValue<int>());
        await context.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_settles_pending_client_queries_as_cancelled()
    {
        var context = new Context();
        context.Provide<IRemoteClientPresence>(new Presence(live: true));
        var registry = Registry(context, timeoutMs: 60_000);
        var agent = new Agent(SessionId.Create());

        string? requestId = null;
        context.On<JsonObject>("cordis/inspect-query", request => { requestId = request["requestId"]!.GetValue<string>(); });
        var query = registry.QueryAsync(
            CordisInspectPlatform.Client, "watcher", "peek", null, agent, CancellationToken.None);

        var stale = requestId;
        Assert.NotNull(stale);
        registry.Dispose();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await query);
        Assert.Contains("was cancelled", failure.Message, StringComparison.Ordinal);

        using var replacement = Registry(context, timeoutMs: 60_000);
        var next = replacement.QueryAsync(
            CordisInspectPlatform.Client, "watcher", "peek", null, agent, CancellationToken.None);
        Assert.NotEqual(stale, requestId);
        var result = CordisInspectQueryResolution.Succeeded(JsonValue.Create(42));
        Assert.False(replacement.ResolveClientQuery(agent, stale, result).Accepted);
        Assert.True(replacement.ResolveClientQuery(agent, requestId!, result).Accepted);
        Assert.Equal(42, (await next)!.GetValue<int>());
        await context.DisposeAsync();
    }

    [Fact]
    public void Client_inspect_timeout_ms_defaults_to_10000_and_rejects_out_of_range()
    {
        Assert.Equal(10_000, new CordisExtensionsConfig().ClientInspectTimeoutMs.Get());

        var catalog = new PluginCatalog();
        catalog.Register<CordisExtensionsConfig>(
            "cordis-extensions", config => new CordisExtensionsPlugin(config));
        Assert.Throws<ValidationException>(() => catalog.Create(
            "cordis-extensions", JsonSerializer.SerializeToElement(new { clientInspectTimeoutMs = 0 })));
        Assert.ThrowsAny<Exception>(() => catalog.Create(
            "cordis-extensions", JsonSerializer.SerializeToElement(
                new { clientInspectTimeoutMs = 2_147_483_648L })));

        var plugin = catalog.Create("cordis-extensions",
            JsonSerializer.SerializeToElement(new { clientInspectTimeoutMs = 1 }));
        Assert.IsType<CordisExtensionsPlugin>(plugin);
    }
}
