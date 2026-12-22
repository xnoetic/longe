using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Microsoft.AspNetCore.Http;

namespace Longe.Worker.Tests;

public sealed record McpToolCall(string Name, JsonElement Arguments, JsonElement? Meta, HttpContext Http)
{
    /// <summary>The Longe write contract carried by an approved enterprise write (docs/longe-worker.md 6.2).</summary>
    public string? Write(string field) =>
        Meta is { } meta && meta.TryGetProperty("io.github.xnoetic.longe/write", out var write) && write.TryGetProperty(field, out var value)
            ? value.GetString()
            : null;
}

public sealed record McpWireRequest(string HttpMethod, string? RpcMethod, string? SessionId, string? Authorization, JsonElement? Body);

/// <summary>
/// One MCP endpoint that enforces the 2025-11-25 Streamable HTTP and lifecycle rules on its client and records every breach
/// in <see cref="Violations"/>. A session belongs to the credential that opened it.
/// </summary>
public sealed class McpEndpoint(Func<McpToolCall, Task<object>> onCall)
{
    private sealed class Session(string version, string? authorization)
    {
        public string Version { get; } = version;
        public string? Authorization { get; } = authorization;
        public bool Initialized { get; set; }
    }

    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<McpWireRequest> requests = new();
    private readonly ConcurrentQueue<string> violations = new();
    private readonly ConcurrentDictionary<string, string> resumable = new(StringComparer.Ordinal);

    public IReadOnlyList<McpWireRequest> Requests => requests.ToArray();
    public IReadOnlyList<string> Violations => violations.ToArray();
    public int OpenSessions => sessions.Count;

    public string[] SupportedVersions { get; set; } = ["2025-11-25"];
    public bool UseSessions { get; set; } = true;
    public bool UseSse { get; set; }

    /// <summary>SSE only: messages the server sends before its answer (`data` payloads).</summary>
    public List<string> BeforeAnswer { get; } = [];

    /// <summary>SSE only: close the connection before the answer and deliver it to a GET with Last-Event-ID.</summary>
    public bool AnswerOnResume { get; set; }

    public List<object> Tools { get; } = [];
    public int PageSize { get; set; } = 50;

    /// <summary>Answers a request itself (return true) to script a misbehaving or failing server.</summary>
    public Func<HttpContext, string?, JsonElement, Task<bool>>? Intercept { get; set; }

    /// <summary>A conforming server whose tools/call is answered by <paramref name="answer"/> alone.</summary>
    public static McpEndpoint AnsweringCallsWith(Func<HttpContext, Task> answer) =>
        new(_ => throw new InvalidOperationException("not reached"))
        {
            Intercept = async (ctx, method, _) =>
            {
                if (method != "tools/call")
                    return false;
                await answer(ctx);
                return true;
            }
        };

    public int Count(string rpcMethod) => Requests.Count(r => r.RpcMethod == rpcMethod);

    public void ExpireSessions() => sessions.Clear();

    public static object Text(string text, bool isError = false, object? meta = null, object? structured = null)
    {
        var result = new Dictionary<string, object?> { ["content"] = new[] { new { type = "text", text } }, ["isError"] = isError };
        if (structured is not null)
            result["structuredContent"] = structured;
        if (meta is not null)
            result["_meta"] = new Dictionary<string, object> { ["io.github.xnoetic.longe/result"] = meta };
        return result;
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        var sessionId = Header(ctx, "Mcp-Session-Id");
        var authorization = Header(ctx, "Authorization");
        if (HttpMethods.IsPost(ctx.Request.Method))
        {
            await PostAsync(ctx, sessionId, authorization);
            return;
        }

        requests.Enqueue(new McpWireRequest(ctx.Request.Method, null, sessionId, authorization, null));
        if (HttpMethods.IsDelete(ctx.Request.Method))
        {
            if (sessionId is not null)
                sessions.TryRemove(sessionId, out _);
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        else if (HttpMethods.IsGet(ctx.Request.Method) && Header(ctx, "Last-Event-ID") is { } last && resumable.TryRemove(last, out var answer))
        {
            if (!Header(ctx, "Accept")!.Contains("text/event-stream", StringComparison.Ordinal))
                violations.Enqueue("GET without Accept: text/event-stream");
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync($"id: {last}-2\ndata: {answer}\n\n");
        }
        else
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        }
    }

    private async Task PostAsync(HttpContext ctx, string? sessionId, string? authorization)
    {
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        JsonElement body;
        try
        {
            using var doc = JsonDocument.Parse(text);
            body = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            await RefuseAsync(ctx, 400, "body is not JSON");
            return;
        }

        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("jsonrpc", out var v) || v.GetString() != "2.0")
        {
            requests.Enqueue(new McpWireRequest("POST", null, sessionId, authorization, body));
            await RefuseAsync(ctx, 400, "not a single JSON-RPC 2.0 message");
            return;
        }

        var method = body.TryGetProperty("method", out var m) ? m.GetString() : null;
        requests.Enqueue(new McpWireRequest("POST", method, sessionId, authorization, body));

        var accept = Header(ctx, "Accept") ?? string.Empty;
        if (!accept.Contains("application/json", StringComparison.Ordinal) || !accept.Contains("text/event-stream", StringComparison.Ordinal))
        {
            await RefuseAsync(ctx, 406, "Accept must list application/json and text/event-stream");
            return;
        }
        if (ctx.Request.ContentType?.StartsWith("application/json", StringComparison.Ordinal) != true)
        {
            await RefuseAsync(ctx, 415, "Content-Type must be application/json");
            return;
        }

        if (Intercept is { } intercept && await intercept(ctx, method, body))
            return;

        if (method == "initialize")
        {
            await InitializeAsync(ctx, body, sessionId, authorization);
            return;
        }

        var version = Header(ctx, "MCP-Protocol-Version");
        if (version is null || !SupportedVersions.Contains(version))
        {
            await RefuseAsync(ctx, 400, $"MCP-Protocol-Version is '{version}'");
            return;
        }

        Session? session = null;
        if (UseSessions)
        {
            if (sessionId is null)
            {
                await RefuseAsync(ctx, 400, $"{method} without Mcp-Session-Id");
                return;
            }
            if (!sessions.TryGetValue(sessionId, out session))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (session.Version != version)
                violations.Enqueue($"{method} uses version {version}, negotiated {session.Version}");
            if (session.Authorization != authorization)
            {
                await RefuseAsync(ctx, 403, $"{method} reuses a session opened by another credential");
                return;
            }
        }

        if (!body.TryGetProperty("id", out var id) || method is null)
        {
            if (method == "notifications/initialized" && session is not null)
                session.Initialized = true;
            ctx.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        if (session is { Initialized: false })
        {
            await RefuseAsync(ctx, 400, $"{method} before notifications/initialized");
            return;
        }

        object result;
        if (method == "tools/list")
        {
            var offset = body.TryGetProperty("params", out var p) && p.TryGetProperty("cursor", out var cursor)
                ? int.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(cursor.GetString()!)), System.Globalization.CultureInfo.InvariantCulture)
                : 0;
            var page = new Dictionary<string, object> { ["tools"] = Tools.Skip(offset).Take(PageSize).ToArray() };
            if (offset + PageSize < Tools.Count)
                page["nextCursor"] = Convert.ToBase64String(Encoding.UTF8.GetBytes((offset + PageSize).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            result = page;
        }
        else if (method == "tools/call")
        {
            var p = body.GetProperty("params");
            if (!p.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object)
            {
                violations.Enqueue("tools/call arguments is not an object");
                await AnswerAsync(ctx, JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32602, message = "arguments must be an object" } }));
                return;
            }
            result = await onCall(new McpToolCall(p.GetProperty("name").GetString()!, arguments, p.TryGetProperty("_meta", out var meta) ? meta : null, ctx));
        }
        else
        {
            await AnswerAsync(ctx, JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } }));
            return;
        }

        await AnswerAsync(ctx, JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, CoreDigest.Json));
    }

    private async Task InitializeAsync(HttpContext ctx, JsonElement body, string? sessionId, string? authorization)
    {
        var p = body.GetProperty("params");
        if (sessionId is not null)
            violations.Enqueue("initialize carries a session id");
        if (!p.TryGetProperty("clientInfo", out var info) || !info.TryGetProperty("name", out _) || !info.TryGetProperty("version", out _))
            violations.Enqueue("initialize without clientInfo");
        if (p.GetProperty("capabilities").EnumerateObject().Any())
            violations.Enqueue("client offers capabilities");

        var requested = p.GetProperty("protocolVersion").GetString()!;
        var version = SupportedVersions.Contains(requested) ? requested : SupportedVersions[0];
        if (UseSessions)
        {
            var id = Guid.NewGuid().ToString("N");
            sessions[id] = new Session(version, authorization);
            ctx.Response.Headers["Mcp-Session-Id"] = id;
        }
        await AnswerAsync(ctx, JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = body.GetProperty("id"),
            result = new
            {
                protocolVersion = version,
                capabilities = new { tools = new { } },
                serverInfo = new { name = "strict-test-server", version = "1" }
            }
        }));
    }

    private async Task AnswerAsync(HttpContext ctx, string json)
    {
        if (!UseSse)
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(json);
            return;
        }

        ctx.Response.ContentType = "text/event-stream";
        var eventId = Guid.NewGuid().ToString("N");
        // Comment, priming event (empty data), and a multi-line, CRLF-terminated answer are all legal SSE.
        await ctx.Response.WriteAsync($": keep-alive\r\n\r\nid: {eventId}\r\nretry: 20\r\ndata: \r\n\r\n");
        foreach (var message in BeforeAnswer)
            await ctx.Response.WriteAsync($"event: message\r\ndata: {message}\r\n\r\n");
        await ctx.Response.Body.FlushAsync();
        if (AnswerOnResume)
        {
            resumable[eventId] = json;
            return;
        }
        var split = json.IndexOf(',', StringComparison.Ordinal) + 1;
        await ctx.Response.WriteAsync($"data: {json[..split]}\r\ndata: {json[split..]}\r\n\r\n");
    }

    private async Task RefuseAsync(HttpContext ctx, int status, string violation)
    {
        violations.Enqueue(violation);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", error = new { code = -32600, message = violation } }));
    }

    private static string? Header(HttpContext ctx, string name) =>
        ctx.Request.Headers.TryGetValue(name, out var values) ? values.ToString() : null;
}
