using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Worker.Policy;

namespace Longe.Worker.Tests;

// Shared arrange helpers for the control-plane, card and model-route regression tests: one tenant, one employee.
public sealed class WorkerScenario(WorkerTestHost host) : IAsyncDisposable
{
    public const string Tenant = "tenant-a";
    public const string Account = "emp-jia";

    public WorkerTestHost Host { get; } = host;
    public string AdminToken { get; } = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", Tenant);
    public string DataToken { get; } = host.IssueDataToken(Tenant, "client-a", Account, authGeneration: 1);

    public static async Task<WorkerScenario> StartAsync(Action<WorkerOptions>? configure = null, bool scriptedModel = true)
    {
        var host = await WorkerTestHost.StartAsync(configure: configure, scriptedModel: scriptedModel);
        await host.SeedAccountAsync(Tenant, Account);
        return new WorkerScenario(host);
    }

    public static string AdminPath(string suffix) => $"/admin/v1/tenants/{Tenant}/{suffix}";

    public async Task<JsonDocument> AdminAsync(HttpMethod method, string suffix, object? body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var resp = await Host.SendAsync(method, AdminPath(suffix), AdminToken, body);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(expected == resp.StatusCode, $"{method} {suffix} -> {(int)resp.StatusCode} {text}");
        return JsonDocument.Parse(text);
    }

    public async Task<JsonDocument> DataAsync(HttpMethod method, string path, object? body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var resp = await Host.SendAsync(method, path, DataToken, body);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(expected == resp.StatusCode, $"{method} {path} -> {(int)resp.StatusCode} {text}");
        return JsonDocument.Parse(text);
    }

    public async Task PublishAsync(object proposal, string profileId = "default") =>
        (await AdminAsync(HttpMethod.Post, $"profiles/{profileId}/publish", proposal)).Dispose();

    public async Task RegisterToolAsync(string name, string endpointUrl, bool isWrite) =>
        (await AdminAsync(HttpMethod.Post, "enterprise-mcp/tools", new
        {
            toolName = name,
            endpointUrl,
            description = "test tool",
            isWrite,
            defaultSensitivity = "internal",
            requiresExpectedVersion = isWrite,
            requiresIdempotencyKey = isWrite
        })).Dispose();

    public async Task<string> CreateSessionAsync(string? profileId = null)
    {
        using var doc = await DataAsync(HttpMethod.Post, "/v1/sessions", new { title = "t", profileId }, HttpStatusCode.Created);
        return doc.RootElement.GetProperty("sessionId").GetString()!;
    }

    public async Task<IReadOnlyList<SseEventFrame>> RunTurnAsync(string sessionId, string requestId = "r1", string? modelAlias = null)
    {
        using (await DataAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", new { requestId, userText = "go", modelAlias }, HttpStatusCode.Accepted)) { }
        return await Host.ReadSseUntilAsync(DataToken, sessionId, 0,
            f => f.EventType is "turn.completed" or "turn.failed" or "turn.stopped" or "turn.confirmationRequired" && f.DataJson.Contains(requestId, StringComparison.Ordinal)
                 || f.EventType == "turn.confirmationRequired");
    }

    /// <summary>Scripts the model to call one tool in step 1 and then finish; returns the tools offered at step 1.</summary>
    public List<string> ScriptSingleToolCall(string toolName, string argumentsJson = "{}")
    {
        var offered = new List<string>();
        var step = 0;
        Host.ModelClient.SetHandler((req, _, _) =>
        {
            if (Interlocked.Increment(ref step) > 1)
                return Task.FromResult(new CoreModelResponse("done", [], new CoreModelUsage(1, 1)));
            offered.AddRange(req.Tools.Select(t => t.Name));
            return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("c1", toolName, argumentsJson)], new CoreModelUsage(1, 1)));
        });
        return offered;
    }

    public async Task<(string DecisionId, string Sha)> RequestCardAsync(string sessionId, string toolName, string targetRef = "doc/1", string requestId = "r1")
    {
        ScriptSingleToolCall(toolName, JsonSerializer.Serialize(new { targetRef, expectedVersion = "v1" }));
        var frames = await RunTurnAsync(sessionId, requestId);
        using var doc = JsonDocument.Parse(frames.Last(f => f.EventType == "turn.confirmationRequired").DataJson);
        return (doc.RootElement.GetProperty("decisionId").GetString()!, doc.RootElement.GetProperty("payloadSha256").GetString()!);
    }

    public Task<HttpResponseMessage> ApproveAsync(string sessionId, (string DecisionId, string Sha) card, CancellationToken ct = default) =>
        Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/decisions/{card.DecisionId}", DataToken,
            new { approved = true, payloadSha256 = card.Sha }, ct);

    public async Task<string> DecisionStatusAsync(string decisionId) =>
        (await Host.Store.GetDecisionByIdAsync(decisionId))!.Status;

    public async Task<string> AuditTextAsync()
    {
        using var resp = await Host.SendAsync(HttpMethod.Get, AdminPath("audit"), AdminToken);
        return await resp.Content.ReadAsStringAsync();
    }

    public static async Task<string> ErrorCodeAsync(HttpResponseMessage resp)
    {
        using var doc = await WorkerTestHost.ParseJsonAsync(resp);
        return doc.RootElement.GetProperty("errorCode").GetString()!;
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}
