using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Mcp;

// S-10, S-13, R-8, R-12: the one MCP client of the Worker, used by the enterprise and the personal gateway.
// Transport and lifecycle: https://modelcontextprotocol.io/specification/2025-11-25/basic/transports (Streamable HTTP).
// Revision 2026-07-28 replaced the handshake with stateless requests; servers that speak only that one are refused.

internal enum McpFailure
{
    /// <summary>No connection, or the connection ended before an answer.</summary>
    Unreachable,
    TimedOut,
    Redirect,
    HttpStatus,
    /// <summary>HTTP 404 for a request that carried a session id.</summary>
    SessionExpired,
    UnsupportedVersion,
    NoTools,
    InvalidResponse,
    TooLarge,
    RpcError
}

/// <summary>
/// A failed exchange. <see cref="ServerText"/> is written by the server: gateways decide who may see it.
/// </summary>
internal sealed class McpException(
    McpFailure failure,
    int? httpStatus = null,
    int? rpcCode = null,
    string? serverText = null,
    string? serverErrorCode = null) : Exception($"MCP exchange failed: {failure}.")
{
    public McpFailure Failure { get; } = failure;
    public int? HttpStatus { get; } = httpStatus;
    public int? RpcCode { get; } = rpcCode;
    public string? ServerText { get; } = serverText;
    public string? ServerErrorCode { get; } = serverErrorCode;
}

internal sealed record McpClientLimits(int MaxResponseBytes, TimeSpan RequestTimeout)
{
    public int MaxEvents { get; init; } = 1000;
    public int MaxServerRequests { get; init; } = 16;

    /// <summary>Lowest pause between resumptions of one stream, whatever `retry` the server asks for.</summary>
    public TimeSpan MinResumeInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}

internal sealed record McpTool(string Name, string Description, JsonElement InputSchema, bool ReadOnlyHint);

/// <summary>The parameters of one tools/call, already serialized: only the envelope is added when it is sent.</summary>
internal sealed class McpToolCallRequest
{
    // The canonical payload hash of a confirmation card covers the same depth (CoreDigest.CanonicalJsonSha256).
    private const int MaxArgumentsDepth = 24;

    /// <summary>Completes a message for the employee or the model.</summary>
    public static readonly string ArgumentsProblem = $"工具参数必须是有效的 JSON 对象，不能有重复的键，嵌套不能超过 {MaxArgumentsDepth} 层。";

    private McpToolCallRequest(JsonElement parameters, bool isWrite) => (Parameters, IsWrite) = (parameters, isWrite);

    public JsonElement Parameters { get; }
    public bool IsWrite { get; }

    /// <summary>
    /// True when the arguments are an object that can be sent on unchanged. Duplicate keys are refused because two readers
    /// may pick different values, and then the employee would confirm one and the server execute the other.
    /// </summary>
    public static bool TryParseArguments(string? json, out JsonElement arguments)
    {
        arguments = default;
        try
        {
            using var doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(json) ? "{}" : json,
                new JsonDocumentOptions { MaxDepth = MaxArgumentsDepth, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            // Fails for text that is not valid Unicode.
            arguments = JsonSerializer.SerializeToElement(doc.RootElement, McpClientSession.Wire);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    public static McpToolCallRequest Create(string name, JsonElement arguments, object? meta, bool isWrite) =>
        new(
            JsonSerializer.SerializeToElement(
                meta is null ? new { name, arguments } : (object)new Dictionary<string, object> { ["name"] = name, ["arguments"] = arguments, ["_meta"] = meta },
                McpClientSession.Wire),
            isWrite);
}

internal sealed record McpToolResult(string Text, bool IsError, JsonElement? Meta);

/// <summary>
/// One MCP session for one principal and one credential. Never pooled or shared: a gateway opens it, makes its call and
/// disposes it. It offers no client capability, so sampling, elicitation and roots are refused.
/// </summary>
internal sealed class McpClientSession : IAsyncDisposable
{
    private static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26"];
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(1);
    private const int MaxErrorBodyBytes = 64 * 1024;
    private const int MaxHeaderValueLength = 1024;

    private readonly HttpClient http;
    private readonly string endpoint;
    private readonly IReadOnlyDictionary<string, string> headers;
    private readonly McpClientLimits limits;
    private string? sessionId;
    private string? version;
    private long lastRequestId;
    private long? unanswered;
    private bool keepRunning;
    private bool abandoned;

    private McpClientSession(HttpClient http, string endpoint, IReadOnlyDictionary<string, string> headers, McpClientLimits limits) =>
        (this.http, this.endpoint, this.headers, this.limits) = (http, endpoint, headers, limits);

    /// <summary>
    /// Runs the handshake. <paramref name="http"/> must not follow redirects; timeouts come from <paramref name="limits"/>.
    /// </summary>
    public static async Task<McpClientSession> ConnectAsync(
        HttpClient http,
        string endpoint,
        IReadOnlyDictionary<string, string> headers,
        McpClientLimits limits,
        CancellationToken ct)
    {
        var session = new McpClientSession(http, endpoint, headers, limits);
        try
        {
            await session.InitializeAsync(ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (ct.IsCancellationRequested)
                session.Abandon();
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        string? assigned = null;
        var result = await RequestAsync(
            "initialize",
            new
            {
                protocolVersion = SupportedVersions[0],
                capabilities = new { },
                clientInfo = new { name = "longe-worker", version = typeof(McpClientSession).Assembly.GetName().Version?.ToString() ?? "0" }
            },
            ct,
            response => assigned = ReadSessionId(response)).ConfigureAwait(false);

        var negotiated = Parse(() => OptionalString(result, "protocolVersion")) ?? throw new McpException(McpFailure.InvalidResponse);
        if (!SupportedVersions.Contains(negotiated, StringComparer.Ordinal))
            throw new McpException(McpFailure.UnsupportedVersion);
        (sessionId, version) = (assigned, negotiated);

        if (!result.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Object ||
            !capabilities.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Object)
        {
            throw new McpException(McpFailure.NoTools);
        }

        await GuardAsync(async timeoutCt =>
        {
            using var response = await SendAsync(HttpMethod.Post, Message(new { jsonrpc = "2.0", method = "notifications/initialized" }), null, timeoutCt).ConfigureAwait(false);
            await ThrowForStatusAsync(response, timeoutCt).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    private static string? ReadSessionId(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Mcp-Session-Id", out var values))
            return null;
        var all = values.ToArray();
        return all.Length == 1 && all[0].Length is > 0 and <= MaxHeaderValueLength && all[0].All(c => c is >= '!' and <= '~')
            ? all[0]
            : throw new McpException(McpFailure.InvalidResponse);
    }

    /// <summary>Lists at most <paramref name="maxTools"/> usable tools. Malformed or oversized definitions are left out.</summary>
    public async Task<IReadOnlyList<McpTool>> ListToolsAsync(int maxTools, int maxPages, CancellationToken ct)
    {
        var tools = new List<McpTool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < maxPages && tools.Count < maxTools; page++)
        {
            var result = await RequestAsync("tools/list", cursor is null ? new { } : new { cursor }, ct).ConfigureAwait(false);
            var next = Parse(() =>
            {
                if (!result.TryGetProperty("tools", out var list) || list.ValueKind != JsonValueKind.Array)
                    throw new McpException(McpFailure.InvalidResponse);
                foreach (var item in list.EnumerateArray())
                {
                    if (tools.Count < maxTools && ReadTool(item) is { } tool && names.Add(tool.Name))
                        tools.Add(tool);
                }
                return OptionalString(result, "nextCursor");
            });
            if (next is null)
                break;
            if (next == cursor)
                throw new McpException(McpFailure.InvalidResponse);
            cursor = next;
        }
        return tools;
    }

    private static McpTool? ReadTool(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            OptionalString(item, "name") is not { } name || !McpToolSchema.IsIdentifier(name, 128) ||
            !item.TryGetProperty("inputSchema", out var schema) || !McpToolSchema.TryValidate(schema, out _))
        {
            return null;
        }
        var readOnly = item.TryGetProperty("annotations", out var a) && a.ValueKind == JsonValueKind.Object &&
                       a.TryGetProperty("readOnlyHint", out var hint) && hint.ValueKind == JsonValueKind.True;
        return new McpTool(name, OptionalString(item, "description") ?? string.Empty, schema.Clone(), readOnly);
    }

    /// <summary>
    /// Sends tools/call exactly once. A write that did not provably finish is left alone afterwards: cancelling it or ending
    /// its session could stop it half-way.
    /// </summary>
    public async Task<McpToolResult> CallToolAsync(McpToolCallRequest call, CancellationToken ct)
    {
        keepRunning = call.IsWrite;
        var result = await RequestAsync("tools/call", call.Parameters, ct).ConfigureAwait(false);
        keepRunning = false;
        return Parse(() => ReadToolResult(result));
    }

    private static McpToolResult ReadToolResult(JsonElement result)
    {
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw new McpException(McpFailure.InvalidResponse);
        var isError = false;
        if (result.TryGetProperty("isError", out var flag))
        {
            isError = flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new McpException(McpFailure.InvalidResponse)
            };
        }

        var text = string.Join('\n', content.EnumerateArray().Select(ReadContent).Where(t => t.Length > 0));
        if (result.TryGetProperty("structuredContent", out var structured) && structured.ValueKind == JsonValueKind.Object && !IsSameJson(text, structured))
            text = text.Length == 0 ? structured.GetRawText() : $"{text}\n{structured.GetRawText()}";
        return new McpToolResult(text, isError, result.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object ? meta : null);
    }

    private static string ReadContent(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new McpException(McpFailure.InvalidResponse);
        switch (OptionalString(item, "type"))
        {
            case "text":
                return OptionalString(item, "text") ?? throw new McpException(McpFailure.InvalidResponse);
            case "resource" when item.TryGetProperty("resource", out var r) && r.ValueKind == JsonValueKind.Object && OptionalString(r, "text") is { } text:
                return text;
            default:
                return "[此处为非文本内容，未显示]";
        }
    }

    // Servers repeat structuredContent as a text block for older clients; the model needs it once.
    private static bool IsSameJson(string text, JsonElement structured)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonElement.DeepEquals(doc.RootElement, structured);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // --- JSON-RPC over HTTP ---

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct, Action<HttpResponseMessage>? onAccepted = null)
    {
        var id = ++lastRequestId;
        unanswered = id;
        var result = await GuardAsync(async timeoutCt =>
        {
            using var response = await SendAsync(HttpMethod.Post, Message(new { jsonrpc = "2.0", id, method, @params = parameters }), null, timeoutCt).ConfigureAwait(false);
            try
            {
                await ThrowForStatusAsync(response, timeoutCt).ConfigureAwait(false);
                onAccepted?.Invoke(response);
                return await ReadAnswerAsync(id, response, timeoutCt).ConfigureAwait(false);
            }
            catch (McpException ex) when (ProvesTheEnd(ex) || (!keepRunning && ex.Failure is McpFailure.HttpStatus or McpFailure.Redirect))
            {
                unanswered = null;
                throw;
            }
        }, ct).ConfigureAwait(false);
        unanswered = null;
        return result;
    }

    // A 5xx, a 408 or a redirect can come from something in front of the server while the tool is still running.
    private static bool ProvesTheEnd(McpException ex) => ex.Failure switch
    {
        McpFailure.RpcError or McpFailure.SessionExpired => true,
        McpFailure.HttpStatus => ex.HttpStatus is >= 400 and < 500 and not (int)HttpStatusCode.RequestTimeout,
        _ => false
    };

    /// <summary>Applies the request timeout and turns transport and parsing errors into <see cref="McpException"/>.</summary>
    private async Task<T> GuardAsync<T>(Func<CancellationToken, Task<T>> exchange, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.RequestTimeout);
        try
        {
            return await exchange(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpException(McpFailure.TimedOut);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AgentCoreException refused)
        {
            // The gateway's own connect-time refusal (R-12).
            ExceptionDispatchInfo.Throw(refused);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new McpException(McpFailure.Unreachable);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw new McpException(McpFailure.InvalidResponse);
        }
    }

    private static T Parse<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a string that is not valid Unicode.
            throw new McpException(McpFailure.InvalidResponse);
        }
    }

    // Room for the envelope around arguments of the depth that McpToolCallRequest admits.
    internal static readonly JsonSerializerOptions Wire = new(CoreDigest.Json) { MaxDepth = 64 };

    private static StringContent Message(object message) =>
        new(JsonSerializer.Serialize(message, Wire), CoreDigest.Utf8, "application/json");

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, HttpContent? content, string? lastEventId, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, endpoint) { Content = content };
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        if (method == HttpMethod.Post)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (version is not null)
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", version);
        if (sessionId is not null)
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        if (lastEventId is not null)
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private async Task ThrowForStatusAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode)
            return;
        if (status is >= 300 and < 400)
            throw new McpException(McpFailure.Redirect, status);
        if (response.StatusCode == HttpStatusCode.NotFound && sessionId is not null)
        {
            sessionId = null;
            throw new McpException(McpFailure.SessionExpired, status);
        }

        string body;
        try
        {
            await using var stream = new LimitedStream(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), MaxErrorBodyBytes);
            using var reader = new StreamReader(stream, CoreDigest.Utf8);
            body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is McpException or HttpRequestException or IOException or DecoderFallbackException)
        {
            throw new McpException(McpFailure.HttpStatus, status);
        }

        if (response.Content.Headers.ContentType?.MediaType == "text/plain")
            throw new McpException(McpFailure.HttpStatus, status, serverText: body);
        throw Parse(() => ReadHttpError(status, body));
    }

    private McpException ReadHttpError(int status, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                return ReadRpcError(McpFailure.HttpStatus, status, error);
        }
        catch (JsonException)
        {
            // Not a JSON-RPC error body.
        }
        return new McpException(McpFailure.HttpStatus, status);
    }

    private McpException ReadRpcError(McpFailure failure, int? status, JsonElement error)
    {
        var hasData = error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object;
        // A server that speaks only versions this client does not know lists them when it refuses `initialize`.
        if (version is null && hasData && data.TryGetProperty("supported", out _))
            return new McpException(McpFailure.UnsupportedVersion, status);
        return new McpException(
            failure,
            status,
            error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var code) ? code : null,
            OptionalString(error, "message"),
            hasData ? OptionalString(data, "errorCode") : null);
    }

    private sealed class StreamState
    {
        public string? LastEventId { get; set; }
        public TimeSpan Retry { get; set; } = TimeSpan.FromSeconds(1);
        public int Events { get; set; }
        public int ServerRequests { get; set; }
        public long BytesRead { get; set; }
    }

    private async Task<JsonElement> ReadAnswerAsync(long id, HttpResponseMessage response, CancellationToken ct)
    {
        var state = new StreamState();
        switch (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant())
        {
            case "application/json":
                await using (var stream = new LimitedStream(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), limits.MaxResponseBytes))
                using (var reader = new StreamReader(stream, CoreDigest.Utf8))
                {
                    var body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                    return await AcceptAsync(id, body, state, ct).ConfigureAwait(false) ?? throw new McpException(McpFailure.InvalidResponse);
                }
            case "text/event-stream":
                break;
            default:
                throw new McpException(McpFailure.InvalidResponse);
        }

        if (await ReadStreamAsync(id, response, state, ct).ConfigureAwait(false) is { } answer)
            return answer;
        // The server may close the connection and deliver the answer to a GET that names the last event. This never repeats
        // the request. It goes on until the request's deadline (ct) or the event limit, where each resumption counts as one.
        while (state.LastEventId is not null)
        {
            if (++state.Events > limits.MaxEvents)
                throw new McpException(McpFailure.TooLarge);
            await Task.Delay(state.Retry > limits.MinResumeInterval ? state.Retry : limits.MinResumeInterval, ct).ConfigureAwait(false);
            using var resumed = await SendAsync(HttpMethod.Get, null, state.LastEventId, ct).ConfigureAwait(false);
            if (resumed.StatusCode != HttpStatusCode.OK || resumed.Content.Headers.ContentType?.MediaType != "text/event-stream")
                break;
            if (await ReadStreamAsync(id, resumed, state, ct).ConfigureAwait(false) is { } late)
                return late;
        }
        throw new McpException(McpFailure.Unreachable);
    }

    /// <summary>Reads one SSE connection up to the answer. Null when it ends first.</summary>
    private async Task<JsonElement?> ReadStreamAsync(long id, HttpResponseMessage response, StreamState state, CancellationToken ct)
    {
        await using var stream = new LimitedStream(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), limits.MaxResponseBytes - state.BytesRead);
        using var reader = new StreamReader(stream, CoreDigest.Utf8);
        var data = new StringBuilder();
        var (type, eventId) = (string.Empty, state.LastEventId);
        try
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                {
                    if (++state.Events > limits.MaxEvents)
                        throw new McpException(McpFailure.TooLarge);
                    state.LastEventId = eventId;
                    var message = data.ToString();
                    var isMessage = type is "" or "message";
                    data.Clear();
                    type = string.Empty;
                    if (isMessage && message.Trim().Length > 0 && await AcceptAsync(id, message, state, ct).ConfigureAwait(false) is { } answer)
                        return answer;
                    continue;
                }

                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon == 0)
                    continue;
                var field = colon < 0 ? line : line[..colon];
                var value = colon < 0 ? string.Empty : line[(colon + 1)..];
                if (value.StartsWith(' '))
                    value = value[1..];
                switch (field)
                {
                    case "data":
                        if (data.Length > 0)
                            data.Append('\n');
                        data.Append(value);
                        break;
                    case "event":
                        type = value;
                        break;
                    case "id" when value.Length <= MaxHeaderValueLength && value.All(c => c is >= ' ' and <= '~'):
                        eventId = value.Length == 0 ? null : value;
                        break;
                    case "retry" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms):
                        state.Retry = TimeSpan.FromMilliseconds(ms);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // A dropped connection: resume when the server gave an event id.
        }
        state.BytesRead += stream.BytesRead;
        return null;
    }

    /// <summary>Handles one received payload. Returns the result when it answers request <paramref name="id"/>.</summary>
    private async Task<JsonElement?> AcceptAsync(long id, string payload, StreamState state, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        // Only 2025-03-26 knows JSON-RPC batches.
        var messages = doc.RootElement.ValueKind == JsonValueKind.Array && version == "2025-03-26"
            ? doc.RootElement.EnumerateArray().ToArray()
            : [doc.RootElement];
        JsonElement? answer = null;
        foreach (var message in messages)
        {
            if (message.ValueKind != JsonValueKind.Object || OptionalString(message, "jsonrpc") != "2.0")
                throw new McpException(McpFailure.InvalidResponse);
            var hasId = message.TryGetProperty("id", out var messageId);
            if (message.TryGetProperty("method", out var method))
            {
                if (hasId)
                    await RefuseServerRequestAsync(messageId, method, state, ct).ConfigureAwait(false);
                continue;
            }

            if (!hasId || messageId.ValueKind != JsonValueKind.Number || !messageId.TryGetInt64(out var answered) || answered != id || answer is not null)
                throw new McpException(McpFailure.InvalidResponse);
            if (message.TryGetProperty("error", out var error))
            {
                if (error.ValueKind != JsonValueKind.Object || message.TryGetProperty("result", out _))
                    throw new McpException(McpFailure.InvalidResponse);
                throw ReadRpcError(McpFailure.RpcError, null, error);
            }
            if (!message.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                throw new McpException(McpFailure.InvalidResponse);
            answer = result.Clone();
        }
        return answer;
    }

    // Sampling, elicitation and roots would let a server act through the Worker. Only ping is answered.
    private async Task RefuseServerRequestAsync(JsonElement id, JsonElement method, StreamState state, CancellationToken ct)
    {
        if (++state.ServerRequests > limits.MaxServerRequests)
            throw new McpException(McpFailure.TooLarge);
        if (version is null)
            return;
        object reply = method.ValueKind == JsonValueKind.String && method.GetString() == "ping"
            ? new { jsonrpc = "2.0", id, result = new { } }
            : new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not supported by this client" } };
        try
        {
            using var response = await SendAsync(HttpMethod.Post, Message(reply), null, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // The answer to our own request may still arrive.
        }
    }

    private static string? OptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Makes disposal contact the server no more: its use was forbidden while the session was open (R-4 §2).</summary>
    public void Abandon() => abandoned = true;

    /// <summary>Best effort within one second: cancels an unanswered read and ends the server-side session.</summary>
    public async ValueTask DisposeAsync()
    {
        if (abandoned || version is null || (keepRunning && unanswered is not null))
            return;
        using var budget = new CancellationTokenSource(CleanupTimeout);
        try
        {
            if (unanswered is { } requestId)
            {
                using var cancelled = await SendAsync(
                    HttpMethod.Post,
                    Message(new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId } }),
                    null,
                    budget.Token).ConfigureAwait(false);
            }
            if (sessionId is not null)
            {
                using var deleted = await SendAsync(HttpMethod.Delete, null, null, budget.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // The server drops the session on its own.
        }
    }

    /// <summary>Read-only view that fails with <see cref="McpFailure.TooLarge"/> past a byte count.</summary>
    private sealed class LimitedStream(Stream inner, long maxBytes) : Stream
    {
        public long BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        private int Count(int read)
        {
            BytesRead += read;
            return BytesRead <= maxBytes ? read : throw new McpException(McpFailure.TooLarge);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
