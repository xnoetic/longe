using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Sessions;

// F-5, S-14, R-8, A-18.
// Standard HTTP ICoreModelClient adapter (AllowAutoRedirect = false) for deployments and
// zero-container browser E2E testing when LongeWorker:ModelEndpointUrl is configured.

public sealed class HttpCoreModelClient : ICoreModelClient, IDisposable
{
    private readonly Uri endpoint;
    private readonly HttpClient httpClient;
    private readonly bool ownsClient;

    public HttpCoreModelClient(Uri endpoint, HttpClient? httpClient = null)
    {
        this.endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        if (httpClient is not null)
        {
            this.httpClient = httpClient;
            ownsClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false
            };
            this.httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(60)
            };
            ownsClient = true;
        }
    }

    public async Task<CoreModelResponse> CompleteAsync(
        CoreModelRequest request,
        Func<string, CancellationToken, Task> onTextDelta,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onTextDelta);

        var body = JsonSerializer.Serialize(new
        {
            sessionId = request.SessionId,
            taskId = request.TaskId,
            modelAlias = request.ModelAlias,
            modelMaxSensitivity = request.ModelMaxSensitivity.ToString(),
            systemPrompt = request.SystemPrompt,
            messages = request.Messages.Select(m => new
            {
                role = m.Role,
                content = m.Content,
                toolCallId = m.ToolCallId
            }).ToArray(),
            tools = request.Tools.Select(t => t.Name).ToArray()
        }, CoreDigest.Json);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        using var resp = await httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if ((int)resp.StatusCode is >= 300 and < 400)
            throw new AgentCoreException("REDIRECT_FORBIDDEN", "上游模型端点返回禁止的 3xx 重定向（R-8）。");

        var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new AgentCoreException($"MODEL_HTTP_{(int)resp.StatusCode}", string.IsNullOrWhiteSpace(err) ? $"模型服务返回 HTTP {(int)resp.StatusCode}" : err);
        }

        // Support NDJSON streaming chunks (`application/x-ndjson`) OR standard JSON completion.
        if (contentType.Contains("ndjson", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var fullText = new StringBuilder();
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

            return new CoreModelResponse(fullText.ToString(), toolCalls, new CoreModelUsage(inputTokens, outputTokens));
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

        return new CoreModelResponse(sb.ToString(), calls, new CoreModelUsage(inTok, outTok));
    }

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

    public void Dispose()
    {
        if (ownsClient)
            httpClient.Dispose();
    }
}
