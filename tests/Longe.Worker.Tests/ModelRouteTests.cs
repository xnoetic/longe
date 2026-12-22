using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Microsoft.AspNetCore.Http;

namespace Longe.Worker.Tests;

// R-4, R-7, R-8, S-9, S-13. The production model client against real loopback providers: every source receives its own
// address, model name and key, and nothing else stands in for it.
public sealed class ModelRouteTests
{
    private const string UpstreamSecretText = "UPSTREAM_BODY http://10.0.0.9/internal";

    [Fact]
    public async Task R7_EachSource_ReceivesItsOwnModelNameAndKey_And503FailsOver()
    {
        await using var a = await Provider.StartAsync("from-a");
        await using var b = await Provider.StartAsync("from-b");
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, "sk-key-a", priority: 1);
        await AddSourceAsync(s, "b", b, "sk-key-b", priority: 2);
        await AddAliasAsync(s, "only-a", "src-a");
        await AddAliasAsync(s, "only-b", "src-b");
        await AddAliasAsync(s, "both", "src-a", "src-b");
        await s.PublishAsync(new { allowedModelAliases = new[] { "only-a", "only-b", "both" } });

        var session = await s.CreateSessionAsync();
        Assert.Contains("from-a", (await s.RunTurnAsync(session, "r1", "only-a"))[^1].DataJson);
        Assert.Contains("from-b", (await s.RunTurnAsync(await s.CreateSessionAsync(), "r2", "only-b"))[^1].DataJson);

        var toA = Assert.Single(a.Calls);
        var toB = Assert.Single(b.Calls);
        Assert.Equal(("Bearer sk-key-a", "model-a"), (toA.Authorization, toA.ModelName));
        Assert.Equal(("Bearer sk-key-b", "model-b"), (toB.Authorization, toB.ModelName));
        Assert.DoesNotContain("sk-key", toA.Body + toB.Body);

        a.Respond = Status(503);
        Assert.Contains("from-b", (await s.RunTurnAsync(await s.CreateSessionAsync(), "r3", "both"))[^1].DataJson);
        Assert.Equal(2, a.Calls.Count);
        Assert.Equal("Bearer sk-key-b", b.Calls.Last().Authorization);

        // R-8: The key is in no record, audit entry or database page in clear text.
        Assert.DoesNotContain("sk-key", await s.AuditTextAsync());
        Assert.DoesNotContain("sk-key", string.Concat((await s.Host.Store.GetEntriesAsync(session)).Select(e => e.Content + e.PayloadJson + e.MetadataJson)));
    }

    [Fact]
    public async Task R7_Failover_RechecksWatermarkAgainstTheLiveSource()
    {
        await using var a = await Provider.StartAsync();
        await using var b = await Provider.StartAsync();
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, "sk-a", priority: 1);
        await AddSourceAsync(s, "b", b, "sk-b", priority: 2);
        await AddAliasAsync(s, "both", "src-a", "src-b");
        await s.PublishAsync(new { allowedModelAliases = new[] { "both" } });
        a.Respond = async ctx =>
        {
            await PutSourceAsync(s, "b", priority: 2, trust: "externalByok");
            ctx.Response.StatusCode = 503;
        };

        var session = await s.Host.CreateSessionAsync(s.DataToken, initialWatermark: SensitivityLevel.Internal);
        var last = (await s.RunTurnAsync(session, modelAlias: "both"))[^1];
        Assert.Equal("turn.failed", last.EventType);
        Assert.Contains("EGRESS_WATERMARK_BLOCKED", last.DataJson);
        Assert.Single(a.Calls);
        Assert.Empty(b.Calls);
    }

    [Fact]
    public async Task R4_SourceEnabledMidTurn_DoesNotReceiveTheRunningTurn()
    {
        await using var a = await Provider.StartAsync();
        await using var b = await Provider.StartAsync("from-b");
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, "sk-a", priority: 1);
        await AddSourceAsync(s, "b", b, "sk-b", priority: 2);
        await PutSourceAsync(s, "b", priority: 2, enabled: false);
        await AddAliasAsync(s, "internal-default", "src-a", "src-b");
        a.Respond = async ctx =>
        {
            await PutSourceAsync(s, "b", priority: 2);
            ctx.Response.StatusCode = 503;
        };

        Assert.Equal("turn.failed", (await s.RunTurnAsync(await s.CreateSessionAsync()))[^1].EventType);
        Assert.Empty(b.Calls);

        a.Respond = Status(503);
        Assert.Contains("from-b", (await s.RunTurnAsync(await s.CreateSessionAsync(), "r2"))[^1].DataJson);
    }

    [Fact]
    public async Task R7_AfterFirstDelta_NoOtherSourceTakesOver()
    {
        await using var a = await Provider.StartAsync();
        await using var b = await Provider.StartAsync();
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, "sk-a", priority: 1);
        await AddSourceAsync(s, "b", b, "sk-b", priority: 2);
        await AddAliasAsync(s, "both", "src-a", "src-b");
        await s.PublishAsync(new { allowedModelAliases = new[] { "both" } });
        a.Respond = async ctx =>
        {
            ctx.Response.ContentType = "application/x-ndjson";
            await ctx.Response.WriteAsync("{\"delta\":\"half an ans\"}\n");
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(200);
            ctx.Abort();
        };

        var frames = await s.RunTurnAsync(await s.CreateSessionAsync(), modelAlias: "both");
        Assert.Contains("MODEL_STREAM_INTERRUPTED", frames[^1].DataJson);
        Assert.Empty(b.Calls);
    }

    [Fact]
    public async Task R8_RedirectAndUpstreamErrors_AreRefusedWithoutUpstreamText()
    {
        await using var target = await Provider.StartAsync();
        await using var a = await Provider.StartAsync();
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, "sk-a", priority: 1);
        await AddAliasAsync(s, "main", "src-a");
        await s.PublishAsync(new { allowedModelAliases = new[] { "main" } });

        var cases = new (string Code, RequestDelegate Respond)[]
        {
            ("REDIRECT_FORBIDDEN", ctx => { ctx.Response.Redirect(target.Url); return Task.CompletedTask; }),
            ("MODEL_HTTP_500", ctx => { ctx.Response.StatusCode = 500; return ctx.Response.WriteAsync(UpstreamSecretText); }),
            ("MODEL_HTTP_401", ctx => { ctx.Response.StatusCode = 401; return ctx.Response.WriteAsync(UpstreamSecretText); }),
            ("MODEL_RESPONSE_INVALID", ctx => { ctx.Response.ContentType = "application/json"; return ctx.Response.WriteAsync(UpstreamSecretText); }),
            ("MODEL_RESPONSE_INVALID", ctx => { ctx.Response.ContentType = "application/json"; return ctx.Response.WriteAsync("[]"); })
        };
        for (var i = 0; i < cases.Length; i++)
        {
            a.Respond = cases[i].Respond;
            var last = (await s.RunTurnAsync(await s.CreateSessionAsync(), $"r{i}", "main"))[^1];
            Assert.Contains(cases[i].Code, last.DataJson);
            Assert.DoesNotContain("UPSTREAM_BODY", last.DataJson);
            Assert.DoesNotContain("127.0.0.1", last.DataJson);
        }
        Assert.Empty(target.Calls);
    }

    [Fact]
    public async Task S9_Request_CarriesToolSchemasAndAssistantToolCalls()
    {
        await using var a = await Provider.StartAsync("ok");
        using var client = new HttpRoutedModelClient();
        await client.CompleteRoutedAsync(
            new CoreModelRequest("s", "t", "alias", SensitivityLevel.Public, "sys",
                [
                    new CoreModelMessage("user", "go"),
                    new CoreModelMessage("assistant", "", [new CoreToolCall("c1", "lookup", "{\"id\":7}")]),
                    new CoreModelMessage("tool", "seven", ToolCallId: "c1")
                ],
                [new ToolDescriptor("lookup", "find it", false, SensitivityLevel.Public, null, false, """{"type":"object","required":["id"]}""")]),
            new ModelCallRoute(new Uri(a.Url), "m"),
            static (_, _) => Task.CompletedTask);

        var call = Assert.Single(a.Calls);
        Assert.Equal(string.Empty, call.Authorization);
        using var body = JsonDocument.Parse(call.Body);
        var tool = body.RootElement.GetProperty("tools")[0];
        Assert.Equal("id", tool.GetProperty("parametersSchema").GetProperty("required")[0].GetString());
        var toolCall = body.RootElement.GetProperty("messages")[1].GetProperty("toolCalls")[0];
        Assert.Equal(("c1", "lookup", "{\"id\":7}"),
            (toolCall.GetProperty("callId").GetString(), toolCall.GetProperty("toolName").GetString(), toolCall.GetProperty("argumentsJson").GetString()));
        Assert.Equal("c1", body.RootElement.GetProperty("messages")[2].GetProperty("toolCallId").GetString());
    }

    [Fact]
    public async Task R8_CredentialThatCannotBeAHeader_IsRefusedWithoutQuotingIt()
    {
        await using var a = await Provider.StartAsync();
        using var client = new HttpRoutedModelClient();
        var ex = await Assert.ThrowsAsync<AgentCoreException>(() => client.CompleteRoutedAsync(
            new CoreModelRequest("s", "t", "alias", SensitivityLevel.Public, "sys", [new CoreModelMessage("user", "go")], []),
            new ModelCallRoute(new Uri(a.Url), "m", "sk-bad\r\nX-Evil: 1"),
            static (_, _) => Task.CompletedTask));
        Assert.Equal("MODEL_CREDENTIAL_INVALID", ex.Code);
        Assert.DoesNotContain("sk-bad", ex.ToString());
        Assert.Empty(a.Calls);
    }

    [Fact]
    public async Task R7_GlobalEndpoint_IsExternalUnlessStated_AndNeverServesATenantWithSources()
    {
        await using var global = await Provider.StartAsync("from-global");
        await using var s = await WorkerScenario.StartAsync(o =>
        {
            o.Models.GlobalEndpoint = new Uri(global.Url);
            o.Models.GlobalTrustLevel = new WorkerModelOptions().GlobalTrustLevel;
        }, scriptedModel: false);

        // Unstated trust: Public content may go, Internal content may not, whatever the alias is called.
        Assert.Contains("from-global", (await s.RunTurnAsync(await s.CreateSessionAsync()))[^1].DataJson);
        var internalSession = await s.Host.CreateSessionAsync(s.DataToken, initialWatermark: SensitivityLevel.Internal);
        using (var refused = await s.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{internalSession}/turns", s.DataToken, new { requestId = "r2", userText = "go" }))
            Assert.False(refused.IsSuccessStatusCode);
        Assert.Single(global.Calls);

        // One configured source, even a disabled one, ends the use of the global endpoint for this tenant.
        await using var a = await Provider.StartAsync();
        await AddSourceAsync(s, "a", a, "sk-a", priority: 1);
        await PutSourceAsync(s, "a", priority: 1, enabled: false);
        using (var gone = await s.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{await s.CreateSessionAsync()}/turns", s.DataToken, new { requestId = "r3", userText = "go" }))
            Assert.False(gone.IsSuccessStatusCode);
        Assert.Single(global.Calls);
    }

    [Fact]
    public async Task R8_MissingSourceKey_FailsInsteadOfCallingWithoutIt()
    {
        await using var a = await Provider.StartAsync();
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, key: null, priority: 1);
        await AddAliasAsync(s, "main", "src-a");
        await s.PublishAsync(new { allowedModelAliases = new[] { "main" } });
        Assert.Contains("MODEL_CREDENTIAL_MISSING", (await s.RunTurnAsync(await s.CreateSessionAsync(), modelAlias: "main"))[^1].DataJson);
        Assert.Empty(a.Calls);
    }

    [Theory]
    [InlineData("overwrite-key", "SECRET_ROTATED")]
    [InlineData("move-endpoint", "PROVIDER_CHANGED")]
    [InlineData("change-slot", "PROVIDER_CHANGED")]
    public async Task R4_ChangingKeyOrDestination_StopsTheCallInFlight(string change, string expectedCode)
    {
        await using var a = await Provider.StartAsync();
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, "sk-old", priority: 1);
        await AddAliasAsync(s, "main", "src-a");
        await s.PublishAsync(new { allowedModelAliases = new[] { "main" } });
        a.Respond = async ctx =>
        {
            await (change switch
            {
                "overwrite-key" => PutSecretAsync(s, "slot-a", "sk-new"),
                "move-endpoint" => PutProviderAsync(s, "a", a.Url + "moved", "slot-a"),
                _ => PutProviderAsync(s, "a", a.Url, "slot-other")
            });
            await Task.Delay(TimeSpan.FromSeconds(8), ctx.RequestAborted).ContinueWith(_ => { });
        };

        Assert.Contains(expectedCode, (await s.RunTurnAsync(await s.CreateSessionAsync(), modelAlias: "main"))[^1].DataJson);
    }

    [Fact]
    public async Task S13_Byok_SendsTheEmployeesOwnKeyToTheMappedTemplate_AndNowhereElse()
    {
        await using var enterprise = await Provider.StartAsync("from-enterprise");
        await using var personal = await Provider.StartAsync("from-personal");
        await using var s = await WorkerScenario.StartAsync(o =>
        {
            o.Models.GlobalEndpoint = new Uri(enterprise.Url);
            o.Models.ByokTemplates["mine"] = new Uri(personal.Url);
        }, scriptedModel: false);
        (await s.AdminAsync(HttpMethod.Put, "policies/byok", new { enabled = true, maxRequestsPerMinutePerAccount = 20 })).Dispose();

        using (var unmapped = await s.DataAsync(HttpMethod.Post, "/v1/byok", new { providerTemplate = "elsewhere", modelName = "m", apiKey = "sk-emp" }, HttpStatusCode.BadRequest))
            Assert.Equal("BYOK_TEMPLATE_NOT_CONFIGURED", unmapped.RootElement.GetProperty("errorCode").GetString());

        string alias;
        using (var reg = await s.DataAsync(HttpMethod.Post, "/v1/byok", new { providerTemplate = "mine", modelName = "gpt-mine", apiKey = "sk-emp" }, HttpStatusCode.Created))
            alias = reg.RootElement.GetProperty("aliasId").GetString()!;

        Assert.Contains("from-personal", (await s.RunTurnAsync(await s.CreateSessionAsync(), "r1", alias))[^1].DataJson);
        var call = Assert.Single(personal.Calls);
        Assert.Equal(("Bearer sk-emp", "gpt-mine"), (call.Authorization, call.ModelName));
        Assert.DoesNotContain("sk-emp", call.Body);

        // A failing personal provider is an error for the employee, not a reason to use the enterprise's channel.
        personal.Respond = Status(503);
        Assert.Contains("BYOK_CALL_FAILED", (await s.RunTurnAsync(await s.CreateSessionAsync(), "r2", alias))[^1].DataJson);

        // The deployment withdraws the template: keys registered earlier stop working too.
        ((WorkerModelOptions)s.Host.Services.GetService(typeof(WorkerModelOptions))!).ByokTemplates.Remove("mine");
        Assert.Contains("BYOK_TEMPLATE_NOT_CONFIGURED", (await s.RunTurnAsync(await s.CreateSessionAsync(), "r3", alias))[^1].DataJson);
        Assert.Equal(2, personal.Calls.Count);
        Assert.Empty(enterprise.Calls);
    }

    [Theory]
    [InlineData("suspend", "ACCOUNT_INACTIVE")]
    [InlineData("disable-provider", "PROVIDER_DISABLED")]
    public async Task R9_ColdReview_UsesTheSourceRoute_AndStopsWithAccountOrProvider(string change, string expectedCode)
    {
        await using var a = await Provider.StartAsync("answer");
        await using var s = await StartAsync();
        await AddSourceAsync(s, "a", a, "sk-a", priority: 1);
        await AddAliasAsync(s, "internal-default", "src-a");
        var session = await s.CreateSessionAsync();
        await s.RunTurnAsync(session);

        using (await s.DataAsync(HttpMethod.Post, $"/v1/sessions/{session}/cold-review", new { })) { }
        Assert.Equal(("Bearer sk-a", "model-a"), (a.Calls.Last().Authorization, a.Calls.Last().ModelName));

        a.Respond = async ctx =>
        {
            (await s.AdminAsync(HttpMethod.Post, change == "suspend" ? $"accounts/{WorkerScenario.Account}/suspend" : "model-pool/providers/prov-a/disable", new { })).Dispose();
            await Task.Delay(TimeSpan.FromSeconds(8), ctx.RequestAborted).ContinueWith(_ => { });
        };
        using var stopped = await s.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session}/cold-review", s.DataToken, new { });
        Assert.False(stopped.IsSuccessStatusCode);
        Assert.Equal(expectedCode, await WorkerScenario.ErrorCodeAsync(stopped));
        Assert.Single(await s.Host.Store.GetEntriesAsync(session), e => e.Kind == "cold_review_completed");
    }

    private static Task<WorkerScenario> StartAsync() => WorkerScenario.StartAsync(scriptedModel: false);

    private static RequestDelegate Status(int status) => ctx =>
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsync(UpstreamSecretText);
    };

    private static async Task AddSourceAsync(WorkerScenario s, string id, Provider provider, string? key, int priority, string trust = "internalOnly")
    {
        if (key is not null)
            await PutSecretAsync(s, $"slot-{id}", key);
        await PutProviderAsync(s, id, provider.Url, $"slot-{id}");
        await PutSourceAsync(s, id, priority, trust);
    }

    private static async Task PutSecretAsync(WorkerScenario s, string slot, string value) =>
        (await s.AdminAsync(HttpMethod.Put, $"secrets/{slot}", new { value })).Dispose();

    private static async Task PutProviderAsync(WorkerScenario s, string id, string endpointUrl, string secretSlot) =>
        (await s.AdminAsync(HttpMethod.Put, $"model-pool/providers/prov-{id}", new { templateId = "t", displayName = id, endpointUrl, secretSlot, enabled = true })).Dispose();

    private static async Task PutSourceAsync(WorkerScenario s, string id, int priority, string trust = "internalOnly", bool enabled = true) =>
        (await s.AdminAsync(HttpMethod.Put, $"model-pool/sources/src-{id}", new
        {
            providerId = $"prov-{id}",
            modelName = $"model-{id}",
            egressTrustLevel = trust,
            effectiveMaxInputBytes = 65536,
            priority,
            enabled
        })).Dispose();

    private static async Task AddAliasAsync(WorkerScenario s, string aliasId, params string[] sourceIds) =>
        (await s.AdminAsync(HttpMethod.Put, $"model-pool/aliases/{aliasId}", new { displayName = aliasId, sourceIds, enabled = true })).Dispose();

    private sealed record ProviderCall(string Authorization, string ModelName, string Body);

    /// <summary>A model provider on loopback that records what it was sent.</summary>
    private sealed class Provider : IAsyncDisposable
    {
        private readonly ConcurrentQueue<ProviderCall> calls = new();
        private LoopbackServer server = null!;

        public IReadOnlyCollection<ProviderCall> Calls => calls.ToArray();
        public string Url => server.Url("/v1/");
        public required RequestDelegate Respond { get; set; }

        public static async Task<Provider> StartAsync(string text = "ok")
        {
            var provider = new Provider { Respond = ctx => ctx.Response.WriteAsJsonAsync(new { text }) };
            provider.server = await LoopbackServer.StartAsync(async ctx =>
            {
                using var reader = new StreamReader(ctx.Request.Body);
                var body = await reader.ReadToEndAsync();
                using var json = JsonDocument.Parse(body);
                provider.calls.Enqueue(new ProviderCall(
                    ctx.Request.Headers.Authorization.ToString(), json.RootElement.GetProperty("modelName").GetString()!, body));
                await provider.Respond(ctx);
            });
            return provider;
        }

        public ValueTask DisposeAsync() => server.DisposeAsync();
    }
}
