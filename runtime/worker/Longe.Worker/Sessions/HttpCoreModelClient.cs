using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;

namespace Longe.Worker.Sessions;

// F-3, F-5, S-9, S-13, S-14, R-7, R-8, A-10, A-18.
// HTTP model client speaking Longe's own JSON / NDJSON model interface. The provider's address, model name and key come
// from the route of each call. Upstream error bodies and addresses are never put into exceptions, because those reach
// employees; only the HTTP status does.

/// <summary>Deployment-wide endpoint, used only for tenants without any model source of their own.</summary>
public sealed class HttpCoreModelClient(Uri endpoint, IRoutedModelClient routed) : ICoreModelClient
{
    public Task<CoreModelResponse> CompleteAsync(
        CoreModelRequest request,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default) =>
        CompleteCheckedAsync(request, onTextDelta, null, ct);

    internal Task<CoreModelResponse> CompleteCheckedAsync(CoreModelRequest request,
        Func<string, CancellationToken, Task> onTextDelta, Func<CancellationToken, Task<bool>>? allowRetry,
        CancellationToken ct) =>
        routed.CompleteRoutedAsync(request, new ModelCallRoute(endpoint, request.ModelAlias) { AllowRetry = allowRetry }, onTextDelta, ct);
}

/// <summary>
/// R-8-safe refusal probe output for Worker: carries strictly a boolean verdict and closed-vocabulary
/// field kinds, never upstream error prose or endpoint URLs (#282, #227, Worker R-8).
/// </summary>
public readonly record struct RefusedFieldProbeResult(bool Matched, IReadOnlyList<RefusedFieldKind> Fields)
{
    public static readonly RefusedFieldProbeResult None = new(false, []);
}

public sealed class HttpRoutedModelClient : IRoutedModelClient, IDisposable
{
    private readonly HttpClient httpClient = new(WorkerEndpointPolicy.CreateHandler()) { Timeout = TimeSpan.FromSeconds(60) };
    // #235 / #227: Endpoint+model cache_control rejection memory keyed by (endpoint, modelName).
    private readonly CacheControlRejectionCache cacheControlRejections = new();

    public async Task<CoreModelResponse> CompleteRoutedAsync(
        CoreModelRequest request,
        ModelCallRoute route,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(onTextDelta);

        var streamed = false;
        try
        {
            return await SendAsync(
                request,
                route,
                (piece, token) =>
                {
                    streamed |= piece.Length > 0;
                    return onTextDelta(piece, token);
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // R-7 §4: Another source may take over only while the employee has seen nothing of this answer.
            if (streamed)
                throw new AgentCoreException("MODEL_STREAM_INTERRUPTED", "模型回复中途断开，请重试。");
            throw new ModelSourceTransientException("MODEL_UNREACHABLE", "模型服务连接失败或超时。", StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw new AgentCoreException("MODEL_RESPONSE_INVALID", "模型服务返回了无法识别的内容。");
        }
    }

    private async Task<CoreModelResponse> SendAsync(
        CoreModelRequest request,
        ModelCallRoute route,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct)
    {
        var scopeKey = route.Endpoint.AbsoluteUri;
        var includeCacheControl = !cacheControlRejections.IsRejected(scopeKey, route.ModelName);

        for (var pass = 0; pass < 2; pass++)
        {
            ct.ThrowIfCancellationRequested();
            if (pass > 0 && route.AllowRetry is not null && !await route.AllowRetry(ct).ConfigureAwait(false))
                throw new AgentCoreException("MODEL_POLICY_CHANGED", "当前权限或模型配置已变化，未再次发送。");
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, route.Endpoint)
            {
                Content = new StringContent(BuildBody(request, route, includeCacheControl), Encoding.UTF8, "application/json")
            };
            if (route.Credential is { } credential)
            {
                // R-8: Checked here because the framework's own format error would quote the value.
                if (credential.Any(c => c is <= ' ' or > '~'))
                    throw new AgentCoreException("MODEL_CREDENTIAL_INVALID", "模型来源的凭据格式无效，请联系配置者更新。");
                httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            }

            using var resp = await httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status is >= 300 and < 400)
                throw new AgentCoreException("REDIRECT_FORBIDDEN", "上游模型端点返回禁止的 3xx 重定向（R-8）。");
            if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                throw new ModelSourceTransientException($"MODEL_HTTP_{status}", $"模型服务暂不可用（HTTP {status}）。", status);
            if (status is 400 or 422 && includeCacheControl && pass == 0)
            {
                var refusal = await InspectRefusalAsync(resp, ct).ConfigureAwait(false);
                if (refusal.Fields.Contains(RefusedFieldKind.CacheControl))
                {
                    cacheControlRejections.MarkRejected(scopeKey, route.ModelName);
                    includeCacheControl = false;
                    continue;
                }
            }
            if (!resp.IsSuccessStatusCode)
                throw new AgentCoreException($"MODEL_HTTP_{status}", $"模型服务拒绝了请求（HTTP {status}）。");

            var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

            // Support NDJSON streaming chunks (`application/x-ndjson`) OR standard JSON completion.
            if (contentType.Contains("ndjson", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var fullText = new StringBuilder();
                string? finalSurface = null;
                var toolCalls = new List<CoreToolCall>();
                var inputTokens = 0;
                var outputTokens = 0;

                while (true)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                        break;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    finalSurface = ReadSurface(root);
                    if (root.TryGetProperty("delta", out var deltaEl) && deltaEl.ValueKind == JsonValueKind.String)
                    {
                        var piece = deltaEl.GetString() ?? string.Empty;
                        fullText.Append(piece);
                        await onTextDelta(piece, ct).ConfigureAwait(false);
                    }
                    if (root.TryGetProperty("toolCalls", out var tcEl) && tcEl.ValueKind == JsonValueKind.Array)
                        ParseToolCalls(tcEl, toolCalls);
                    if (root.TryGetProperty("usage", out var uEl) && uEl.ValueKind == JsonValueKind.Object)
                    {
                        if (uEl.TryGetProperty("inputTokens", out var it) && it.TryGetInt32(out var iv)) inputTokens = iv;
                        if (uEl.TryGetProperty("outputTokens", out var ot) && ot.TryGetInt32(out var ov)) outputTokens = ov;
                    }
                }

                return new CoreModelResponse(fullText.ToString(), toolCalls, new CoreModelUsage(inputTokens, outputTokens)) { Baici = finalSurface };
            }

            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var jsonDoc = JsonDocument.Parse(raw);
            var r = jsonDoc.RootElement;

            var calls = new List<CoreToolCall>();
            if (r.TryGetProperty("toolCalls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
                ParseToolCalls(tcArray, calls);

            var sb = new StringBuilder();
            if (r.TryGetProperty("chunks", out var chunksEl) && chunksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in chunksEl.EnumerateArray())
                {
                    var piece = c.GetString() ?? string.Empty;
                    sb.Append(piece);
                    if (!string.IsNullOrEmpty(piece))
                        await onTextDelta(piece, ct).ConfigureAwait(false);
                }
            }
            else if (r.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
            {
                var text = textEl.GetString() ?? string.Empty;
                sb.Append(text);
                if (!string.IsNullOrEmpty(text))
                    await onTextDelta(text, ct).ConfigureAwait(false);
            }

            var inTok = 10;
            var outTok = 5;
            if (r.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                if (usageEl.TryGetProperty("inputTokens", out var iEl) && iEl.TryGetInt32(out var iv)) inTok = iv;
                if (usageEl.TryGetProperty("outputTokens", out var oEl) && oEl.TryGetInt32(out var ov)) outTok = ov;
            }

            return new CoreModelResponse(sb.ToString(), calls, new CoreModelUsage(inTok, outTok)) { Baici = ReadSurface(r) };
        }

        throw new AgentCoreException("MODEL_HTTP_400", "模型服务拒绝了请求（HTTP 400）。");
    }

    /// <summary>
    /// Reads at most <see cref="RefusedFieldFallback.MaxErrorBodyBytes"/> (4 KiB) from an HTTP 400/422
    /// response and classifies any refused optional fields via <see cref="RefusedFieldFallback"/>.
    /// Returns strictly a boolean verdict and closed-vocabulary field kinds; raw upstream text and
    /// gateway URLs never leave this method (Worker R-8, #282, #227).
    /// </summary>
    internal static async Task<RefusedFieldProbeResult> InspectRefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is not (400 or 422))
            return RefusedFieldProbeResult.None;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            // Reject truncated errors. The extra byte is only an overflow sentinel (#227).
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var buf = new byte[RefusedFieldFallback.MaxErrorBodyBytes + 1];
            var read = await stream.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, deadline.Token).ConfigureAwait(false);
            if (read <= 0 || read == buf.Length)
                return RefusedFieldProbeResult.None;
            var fields = RefusedFieldFallback.DetectUnsupportedFields(status, buf.AsSpan(0, read));
            return fields.Count > 0 ? new RefusedFieldProbeResult(true, fields) : RefusedFieldProbeResult.None;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException)
        {
            return RefusedFieldProbeResult.None;
        }
    }

    // R-18: Only a separate JSON object on the final response can propose a card.
    // A text delta, a tool result or any earlier partial frame has no such meaning.
    private static string? ReadSurface(JsonElement response) =>
        response.TryGetProperty("baici", out var surface) && surface.ValueKind == JsonValueKind.Object
            ? surface.GetRawText() : null;

    private static void ParseToolCalls(JsonElement arr, List<CoreToolCall> target)
    {
        foreach (var item in arr.EnumerateArray())
        {
            var callId = item.TryGetProperty("callId", out var cid) && cid.ValueKind == JsonValueKind.String
                ? cid.GetString()!
                : $"call_{Guid.NewGuid():N}"[..16];
            var toolName = item.TryGetProperty("toolName", out var tn) && tn.ValueKind == JsonValueKind.String
                ? tn.GetString()!
                : string.Empty;
            var args = item.TryGetProperty("argumentsJson", out var aj) && aj.ValueKind == JsonValueKind.String
                ? aj.GetString()!
                : item.TryGetProperty("arguments", out var aObj) ? aObj.GetRawText() : "{}";
            if (!string.IsNullOrWhiteSpace(toolName))
                target.Add(new CoreToolCall(callId, toolName, args));
        }
    }

    private static string BuildBody(CoreModelRequest request, ModelCallRoute route, bool includeCacheControl) =>
        JsonSerializer.Serialize(new
        {
            sessionId = request.SessionId,
            taskId = request.TaskId,
            modelAlias = request.ModelAlias,
            modelName = route.ModelName,
            modelMaxSensitivity = request.ModelMaxSensitivity.ToString(),
            cacheControl = includeCacheControl ? new { type = "ephemeral" } : null,
            systemPrompt = request.SystemPrompt,
            messages = request.Messages.Select(m => new
            {
                role = m.Role,
                content = m.Content,
                toolCallId = m.ToolCallId,
                toolCalls = m.ToolCalls is { Count: > 0 }
                    ? m.ToolCalls.Select(c => new { callId = c.CallId, toolName = c.ToolName, argumentsJson = c.ArgumentsJson }).ToArray()
                    : null
            }).ToArray(),
            tools = request.Tools.Select(t => new
            {
                name = t.Name,
                description = t.Description,
                parametersSchema = ParseSchema(t.ParametersSchemaJson)
            }).ToArray()
        }, CoreDigest.Json);

    private static JsonElement ParseSchema(string? schemaJson)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(schemaJson))
            {
                using var doc = JsonDocument.Parse(schemaJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    return doc.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
            // Fall through: an unusable schema is offered as "any object".
        }
        return AnyObjectSchema;
    }

    private static readonly JsonElement AnyObjectSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

    public void Dispose() => httpClient.Dispose();
}
