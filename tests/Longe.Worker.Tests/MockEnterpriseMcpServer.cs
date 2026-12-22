using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Longe.Worker.Tests;

// Real loopback HTTP Enterprise MCP server for Phase 1 exit acceptance tests (A-11, A-12, A-13a).
// Zero containers (D-20): binds http://127.0.0.1:0 via ASP.NET Core Kestrel.

public sealed record RecordedMcpHttpCall(
    string Path,
    string? AuthorizationHeader,
    string? TenantId,
    string? AccountId,
    string? AuthGeneration,
    string? ToolName,
    string? TargetRef,
    string? ExpectedVersion,
    string? IdempotencyKey,
    string? DecisionId,
    string? ArgumentsJson);

public sealed class MockEnterpriseMcpServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly ConcurrentQueue<RecordedMcpHttpCall> calls = new();
    private readonly ConcurrentDictionary<string, string> docVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> docWriteCounts = new(StringComparer.Ordinal);
    private int redirectTargetHits;

    private volatile TaskCompletionSource? holdNextWriteEntered;
    private volatile TaskCompletionSource? holdNextWriteRelease;

    private MockEnterpriseMcpServer(WebApplication app, Uri baseUri)
    {
        this.app = app;
        BaseUri = baseUri;
    }

    public Uri BaseUri { get; }
    public IReadOnlyList<RecordedMcpHttpCall> Calls => calls.ToArray();
    public int RedirectTargetHits => Volatile.Read(ref redirectTargetHits);

    public string Endpoint(string relativePath) => new Uri(BaseUri, relativePath).ToString();

    public void SetDocumentVersion(string targetRef, string version) => docVersions[targetRef] = version;

    public string GetDocumentVersion(string targetRef) =>
        docVersions.TryGetValue(targetRef, out var v) ? v : "v1";

    public int GetDocumentWriteCount(string targetRef) =>
        docWriteCounts.TryGetValue(targetRef, out var c) ? c : 0;

    public int TotalWriteCalls => Calls.Count(c => string.Equals(c.Path, "/mcp/write-doc", StringComparison.Ordinal));

    /// <summary>
    /// Holds the next `/mcp/write-doc` HTTP response on the wire until the returned release TCS is signaled,
    /// allowing deterministic testing of R-9 §3 / A-13a in-flight write reconciliation &amp; late callbacks.
    /// </summary>
    public (Task Entered, TaskCompletionSource Release) ArmWriteHold()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holdNextWriteEntered = entered;
        holdNextWriteRelease = release;
        return (entered.Task, release);
    }

    public static async Task<MockEnterpriseMcpServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        MockEnterpriseMcpServer? holder = null;

        app.MapPost("/mcp/read-normal", async (HttpContext ctx) =>
        {
            await holder!.RecordCallAsync(ctx, "/mcp/read-normal").ConfigureAwait(false);
            return Results.Json(new
            {
                output = "normal-enterprise-data",
                sensitivityTag = "internal",
                objectRefs = new[]
                {
                    new VerifiableObjectRef("xenda", "order", "ORD-100", "v1", "采购单 ORD-100")
                }
            }, CoreDigest.Json);
        });

        app.MapPost("/mcp/read-missing-tag", async (HttpContext ctx) =>
        {
            await holder!.RecordCallAsync(ctx, "/mcp/read-missing-tag").ConfigureAwait(false);
            // Intentionally omit sensitivityTag -> R-7 §2 MUST fail closed to Secret!
            return Results.Json(new
            {
                output = "untagged-payroll-record-999",
                objectRefs = new[]
                {
                    new VerifiableObjectRef("xenda", "payroll", "PAY-2026-12", "v1", "12月薪资单")
                }
            }, CoreDigest.Json);
        });

        app.MapPost("/mcp/read-invalid-tag", async (HttpContext ctx) =>
        {
            await holder!.RecordCallAsync(ctx, "/mcp/read-invalid-tag").ConfigureAwait(false);
            // Intentionally send unrecognized sensitivityTag -> R-7 §2 MUST fail closed to Secret!
            return Results.Json(new
            {
                output = "bogus-tag-enterprise-record",
                sensitivityTag = "unrecognized-custom-tier"
            }, CoreDigest.Json);
        });

        app.MapPost("/mcp/redirect", async (HttpContext ctx) =>
        {
            await holder!.RecordCallAsync(ctx, "/mcp/redirect").ConfigureAwait(false);
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers.Location = holder.Endpoint("/mcp/redirect-target");
            await ctx.Response.CompleteAsync().ConfigureAwait(false);
        });

        app.MapPost("/mcp/redirect-target", async (HttpContext ctx) =>
        {
            Interlocked.Increment(ref holder!.redirectTargetHits);
            await holder.RecordCallAsync(ctx, "/mcp/redirect-target").ConfigureAwait(false);
            return Results.Json(new { output = "SHOULD_NEVER_BE_REACHED", sensitivityTag = "public" }, CoreDigest.Json);
        });

        app.MapPost("/mcp/forbidden", async (HttpContext ctx) =>
        {
            await holder!.RecordCallAsync(ctx, "/mcp/forbidden").ConfigureAwait(false);
            return Results.Json(new
            {
                errorCode = "XENDA_403_FIN",
                message = "企业权限不足：工号 emp-jia 无权访问财务核心科目（XENDA-403-FIN）"
            }, CoreDigest.Json, statusCode: StatusCodes.Status403Forbidden);
        });

        app.MapPost("/mcp/write-doc", async (HttpContext ctx) =>
        {
            var call = await holder!.RecordCallAsync(ctx, "/mcp/write-doc").ConfigureAwait(false);
            var targetRef = string.IsNullOrWhiteSpace(call.TargetRef) ? "doc/default" : call.TargetRef;

            var entered = Interlocked.Exchange(ref holder.holdNextWriteEntered, null);
            var release = Interlocked.Exchange(ref holder.holdNextWriteRelease, null);
            if (entered is not null && release is not null)
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }

            var currentVersion = holder.docVersions.GetOrAdd(targetRef, "v1");
            if (!string.IsNullOrEmpty(call.ExpectedVersion) &&
                !string.Equals(call.ExpectedVersion, currentVersion, StringComparison.Ordinal))
            {
                return Results.Json(new
                {
                    errorCode = "VERSION_CONFLICT",
                    message = $"单据 {targetRef} 版本已变更为 {currentVersion}（提交的期望版本为 {call.ExpectedVersion}）。",
                    currentVersion,
                    targetRef
                }, CoreDigest.Json, statusCode: StatusCodes.Status409Conflict);
            }

            var nextCount = holder.docWriteCounts.AddOrUpdate(targetRef, 1, (_, c) => c + 1);
            var nextVersion = $"v{nextCount + 1}";
            holder.docVersions[targetRef] = nextVersion;

            return Results.Json(new
            {
                output = $"committed:{targetRef}@{nextVersion}",
                sensitivityTag = "internal",
                currentVersion = nextVersion,
                targetRef,
                objectRefs = new[]
                {
                    new VerifiableObjectRef("xenda", "document", targetRef, nextVersion, $"单据 {targetRef}")
                }
            }, CoreDigest.Json);
        });

        // VERSION_CONFLICT without any currentVersion -> the gateway must NOT re-issue a card (R-2 §4).
        app.MapPost("/mcp/write-doc-noversion", async (HttpContext ctx) =>
        {
            await holder!.RecordCallAsync(ctx, "/mcp/write-doc-noversion").ConfigureAwait(false);
            return Results.Json(new
            {
                errorCode = "VERSION_CONFLICT",
                message = "单据版本已变更（企业端未返回当前版本）。"
            }, CoreDigest.Json, statusCode: StatusCodes.Status409Conflict);
        });

        await app.StartAsync().ConfigureAwait(false);
        var baseUri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        holder = new MockEnterpriseMcpServer(app, baseUri);
        return holder;
    }

    private async Task<RecordedMcpHttpCall> RecordCallAsync(HttpContext ctx, string path)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        var rawBody = await reader.ReadToEndAsync().ConfigureAwait(false);
        string? toolName = null, targetRef = null, expectedVersion = null, idempotencyKey = null, decisionId = null, argsJson = null;

        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                var root = doc.RootElement;
                if (root.TryGetProperty("toolName", out var p) && p.ValueKind == JsonValueKind.String) toolName = p.GetString();
                if (root.TryGetProperty("targetRef", out p) && p.ValueKind == JsonValueKind.String) targetRef = p.GetString();
                if (root.TryGetProperty("expectedVersion", out p) && p.ValueKind == JsonValueKind.String) expectedVersion = p.GetString();
                if (root.TryGetProperty("idempotencyKey", out p) && p.ValueKind == JsonValueKind.String) idempotencyKey = p.GetString();
                if (root.TryGetProperty("decisionId", out p) && p.ValueKind == JsonValueKind.String) decisionId = p.GetString();
                if (root.TryGetProperty("argumentsJson", out p) && p.ValueKind == JsonValueKind.String) argsJson = p.GetString();
            }
            catch (JsonException)
            {
                // Ignore malformed bodies
            }
        }

        var record = new RecordedMcpHttpCall(
            Path: path,
            AuthorizationHeader: ctx.Request.Headers.Authorization.ToString(),
            TenantId: ctx.Request.Headers["X-Longe-Tenant-Id"].ToString(),
            AccountId: ctx.Request.Headers["X-Longe-Account-Id"].ToString(),
            AuthGeneration: ctx.Request.Headers["X-Longe-Auth-Gen"].ToString(),
            ToolName: toolName,
            TargetRef: targetRef,
            ExpectedVersion: expectedVersion,
            IdempotencyKey: idempotencyKey,
            DecisionId: decisionId,
            ArgumentsJson: argsJson);

        calls.Enqueue(record);
        return record;
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync().ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
    }
}
