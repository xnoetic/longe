using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Longe.Agent.Core.AgUi;

// M17 (#403, #404) — Independent .NET AG-UI 1.0 HTTP + SSE client.
// Speaks ONLY standard AG-UI 1.0 protocol events (ZERO parsing of Longe private `turn.*` events).
// Shared by the dual-client interop verification (#403) and Workbench external AG-UI consumer (#404).

public sealed record AgUiClientInterrupt(
    string Id,
    string Reason,
    string Question,
    IReadOnlyList<string> Options,
    bool MultiSelect,
    bool AllowFreeText,
    string? ExpiresAtUtc);

public sealed record AgUiClientActivity(
    string MessageId,
    string ActivityType,
    string ContentJson,
    bool IsDelta);

public sealed record AgUiClientRunResult(
    int HttpStatusCode,
    string? HttpErrorCode,
    string? HttpErrorMessage,
    bool RunStarted,
    string ThreadId,
    string RunId,
    string? TaskId,
    string? FinishOutcome,
    string? ErrorCode,
    string? ErrorMessage,
    string TextContent,
    AgUiClientInterrupt? Interrupt,
    IReadOnlyList<AgUiClientActivity> Activities,
    IReadOnlyList<string> ObservedEventTypes,
    IReadOnlyList<AgUiSseFrame> RawFrames)
{
    public bool IsProtocolSuccess => HttpStatusCode == 200 && RunStarted && ErrorCode is null && string.Equals(FinishOutcome, "success", StringComparison.Ordinal);
    public bool IsInterrupt => HttpStatusCode == 200 && string.Equals(FinishOutcome, "interrupt", StringComparison.Ordinal);
    public bool IsCancelled => HttpStatusCode == 200 && string.Equals(FinishOutcome, "cancelled", StringComparison.Ordinal);
    public bool IsRunError => HttpStatusCode == 200 && ErrorCode is not null;
}

public sealed record AgUiClientRunRequest(
    string ThreadId,
    string RunId,
    IReadOnlyList<AgUiMessage> Messages,
    long? ExpectedSeq = null,
    string? ModelAlias = null,
    JsonElement? Resume = null,
    string? ProtocolVersion = AgUiProtocolConstants.SupportedProtocolVersion);

public sealed class AgUiHttpSseClient(HttpClient httpClient, string endpointPath = "/v1/ag-ui")
{
    private readonly HttpClient httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly string endpointPath = string.IsNullOrWhiteSpace(endpointPath) ? "/v1/ag-ui" : endpointPath;

    // The desktop does not depend on reflection or its private Journal schema to serialize a handoff.
    private static byte[] Encode(AgUiClientRunRequest request)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("threadId", request.ThreadId);
        writer.WriteString("runId", request.RunId);
        if (!string.IsNullOrWhiteSpace(request.ProtocolVersion)) writer.WriteString("protocolVersion", request.ProtocolVersion);
        writer.WriteStartArray("messages");
        foreach (var message in request.Messages)
        {
            writer.WriteStartObject();
            writer.WriteString("id", message.Id);
            writer.WriteString("role", message.Role);
            writer.WritePropertyName("content");
            message.Content.WriteTo(writer);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartObject("forwardedProps");
        if (!string.IsNullOrWhiteSpace(request.ProtocolVersion)) writer.WriteString("protocolVersion", request.ProtocolVersion);
        if (request.ExpectedSeq is { } expected) writer.WriteNumber("expectedSeq", expected);
        if (!string.IsNullOrWhiteSpace(request.ModelAlias)) writer.WriteString("modelAlias", request.ModelAlias);
        writer.WriteEndObject();
        if (request.Resume is { } resume)
        {
            writer.WritePropertyName("resume");
            // AG-UI 1.0 resume is an array of protocol data, never an arbitrary CLR object.
            if (resume.ValueKind != JsonValueKind.Array) throw new ArgumentException("resume must be an array.", nameof(request));
            resume.WriteTo(writer);
        }
        writer.WriteEndObject();
        writer.Flush();
        return stream.ToArray();
    }

    public async Task<AgUiClientRunResult> RunAsync(
        AgUiClientRunRequest request,
        string? bearerToken = null,
        Action<AgUiSseFrame>? onFrame = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpointPath);
        if (!string.IsNullOrWhiteSpace(bearerToken))
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (!string.IsNullOrWhiteSpace(request.ProtocolVersion))
            httpReq.Headers.TryAddWithoutValidation(AgUiProtocolConstants.ProtocolVersionHeader, request.ProtocolVersion);
        httpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        httpReq.Content = new ByteArrayContent(Encode(request));
        httpReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        using var resp = await httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var statusCode = (int)resp.StatusCode;
        var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

        if (statusCode != 200 || !string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            // The desktop surface only needs a bounded error descriptor.
            await resp.Content.LoadIntoBufferAsync(64 * 1024, ct).ConfigureAwait(false);
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? errCode = null;
            string? errMsg = null;
            try
            {
                using var errDoc = JsonDocument.Parse(errBody);
                if (errDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (errDoc.RootElement.TryGetProperty("errorCode", out var c) && c.ValueKind == JsonValueKind.String)
                        errCode = c.GetString();
                    if (errDoc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                        errMsg = m.GetString();
                }
            }
            catch (JsonException) { }

            return new AgUiClientRunResult(
                HttpStatusCode: statusCode,
                HttpErrorCode: errCode ?? $"HTTP_{statusCode}",
                HttpErrorMessage: errMsg ?? errBody,
                RunStarted: false,
                ThreadId: request.ThreadId,
                RunId: request.RunId,
                TaskId: null,
                FinishOutcome: null,
                ErrorCode: null,
                ErrorMessage: null,
                TextContent: string.Empty,
                Interrupt: null,
                Activities: [],
                ObservedEventTypes: [],
                RawFrames: []);
        }

        var parser = new AgUiSseParser();
        var rawFrames = new List<AgUiSseFrame>();
        var eventTypes = new List<string>();
        var activities = new List<AgUiClientActivity>();
        var text = new StringBuilder();
        var runStarted = false;
        string? taskId = null;
        string? finishOutcome = null;
        string? runErrorCode = null;
        string? runErrorMessage = null;
        AgUiClientInterrupt? interrupt = null;

        // R-69. HTTP success is not a terminal protocol receipt. Correlate both lifecycle
        // events and reject late, reordered, conflicting, or truncated responses.
        var terminal = false;
        var invalid = false;
        bool Matches(JsonElement e, string name, string expected) => e.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String && field.GetString() == expected;
        void ReduceFrame(AgUiSseFrame frame)
        {
            if (terminal || invalid) { invalid = true; return; }
            rawFrames.Add(frame);
            if (!string.IsNullOrEmpty(frame.EventType))
                eventTypes.Add(frame.EventType);
            onFrame?.Invoke(frame);

            try
            {
                using var doc = JsonDocument.Parse(frame.DataJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) { invalid = true; return; }
                var root = doc.RootElement;
                var evType = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
                var lifecycle = evType is "RUN_STARTED" or "RUN_FINISHED";
                if (string.IsNullOrWhiteSpace(evType) ||
                    (!runStarted && evType is not ("RUN_STARTED" or "RUN_ERROR")) ||
                    (runStarted && evType == "RUN_STARTED") ||
                    ((lifecycle || root.TryGetProperty("threadId", out _)) && !Matches(root, "threadId", request.ThreadId)) ||
                    ((lifecycle || root.TryGetProperty("runId", out _)) && !Matches(root, "runId", request.RunId)))
                {
                    invalid = true;
                    return;
                }
                terminal = evType is "RUN_FINISHED" or "RUN_ERROR";
                switch (evType)
                {
                    case "RUN_STARTED":
                        runStarted = true;
                        if (root.TryGetProperty("taskId", out var tidEl) && tidEl.ValueKind == JsonValueKind.String)
                            taskId = tidEl.GetString();
                        else if (root.TryGetProperty("metadata", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object &&
                                 metaEl.TryGetProperty("longe", out var longeMeta) && longeMeta.ValueKind == JsonValueKind.Object &&
                                 longeMeta.TryGetProperty("taskId", out var metaTid) && metaTid.ValueKind == JsonValueKind.String)
                            taskId = metaTid.GetString();
                        break;

                    case "TEXT_MESSAGE_CONTENT":
                        if (root.TryGetProperty("delta", out var dEl) && dEl.ValueKind == JsonValueKind.String)
                            text.Append(dEl.GetString());
                        break;

                    case "ACTIVITY_SNAPSHOT":
                    {
                        var mid = root.TryGetProperty("messageId", out var mEl) ? mEl.GetString() ?? string.Empty : string.Empty;
                        var atype = root.TryGetProperty("activityType", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
                        var contentJson = root.TryGetProperty("content", out var cEl) ? cEl.GetRawText() : "{}";
                        activities.Add(new AgUiClientActivity(mid, atype, contentJson, IsDelta: false));
                        break;
                    }

                    case "ACTIVITY_DELTA":
                    {
                        var mid = root.TryGetProperty("messageId", out var mEl) ? mEl.GetString() ?? string.Empty : string.Empty;
                        var atype = root.TryGetProperty("activityType", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
                        var patchJson = root.TryGetProperty("patch", out var pEl) ? pEl.GetRawText() : "[]";
                        activities.Add(new AgUiClientActivity(mid, atype, patchJson, IsDelta: true));
                        break;
                    }

                    case "RUN_FINISHED":
                        if (root.TryGetProperty("outcome", out var outEl))
                        {
                            if (outEl.ValueKind == JsonValueKind.Object)
                            {
                                finishOutcome = outEl.TryGetProperty("type", out var otEl) && otEl.ValueKind == JsonValueKind.String
                                    ? otEl.GetString()
                                    : null;
                                if (outEl.TryGetProperty("interrupts", out var outIvs) && outIvs.ValueKind == JsonValueKind.Array && outIvs.GetArrayLength() > 0)
                                    interrupt = ParseInterrupt(outIvs[0]);
                            }
                            else if (outEl.ValueKind == JsonValueKind.String)
                            {
                                finishOutcome = outEl.GetString();
                            }
                        }
                        else
                        {
                            finishOutcome = "success";
                        }

                        if (interrupt is null && root.TryGetProperty("interrupt", out var ivEl) && ivEl.ValueKind == JsonValueKind.Object)
                            interrupt = ParseInterrupt(ivEl);
                        else if (interrupt is null && root.TryGetProperty("interrupts", out var ivsEl) && ivsEl.ValueKind == JsonValueKind.Array && ivsEl.GetArrayLength() > 0)
                            interrupt = ParseInterrupt(ivsEl[0]);
                        break;

                    case "RUN_ERROR":
                        runErrorCode = root.TryGetProperty("code", out var errCodeEl) && errCodeEl.ValueKind == JsonValueKind.String
                            ? errCodeEl.GetString()
                            : "RUN_ERROR";
                        runErrorMessage = root.TryGetProperty("message", out var errMsgEl) && errMsgEl.ValueKind == JsonValueKind.String
                            ? errMsgEl.GetString()
                            : string.Empty;
                        break;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                invalid = true;
            }
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: false);
        var buf = new char[1024];
        var chars = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            chars += read;
            if (chars > 4 * 1024 * 1024 || rawFrames.Count > 32768) { invalid = true; break; }
            foreach (var f in parser.Push(buf.AsSpan(0, read)))
                ReduceFrame(f);
            if (invalid) break;
        }
        // SSE dispatch requires a complete event delimiter. A partial final line is not a receipt.
        if (invalid || !terminal || (runErrorCode is null && finishOutcome is not ("success" or "cancelled" or "interrupt")))
        {
            finishOutcome = null;
            runErrorCode = invalid ? "INVALID_AGUI_STREAM" : "INCOMPLETE_AGUI_STREAM";
            runErrorMessage = "未能核实本次运行的结束回执。";
            activities.Clear();
            if (invalid) text.Clear();
            interrupt = null;
        }

        return new AgUiClientRunResult(
            HttpStatusCode: statusCode,
            HttpErrorCode: null,
            HttpErrorMessage: null,
            RunStarted: runStarted,
            ThreadId: request.ThreadId,
            RunId: request.RunId,
            TaskId: taskId,
            FinishOutcome: finishOutcome,
            ErrorCode: runErrorCode,
            ErrorMessage: runErrorMessage,
            TextContent: text.ToString(),
            Interrupt: interrupt,
            Activities: activities,
            ObservedEventTypes: eventTypes,
            RawFrames: rawFrames);
    }

    public async Task<JsonDocument> QueryReceiptAsync(
        string threadId,
        string runId,
        string bearerToken,
        string runsBasePath = "/v1/ag-ui/runs",
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{runsBasePath.TrimEnd('/')}/{Uri.EscapeDataString(threadId)}/{Uri.EscapeDataString(runId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(body);
    }

    public async Task<JsonDocument> StopRunAsync(
        string threadId,
        string runId,
        string bearerToken,
        string runsBasePath = "/v1/ag-ui/runs",
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{runsBasePath.TrimEnd('/')}/{Uri.EscapeDataString(threadId)}/{Uri.EscapeDataString(runId)}/stop");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(body);
    }

    private static AgUiClientInterrupt ParseInterrupt(JsonElement ivEl)
    {
        var id = ivEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()! : string.Empty;
        var reason = ivEl.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString()! : string.Empty;
        var bag = ivEl.TryGetProperty("metadata", out var mBag) && mBag.ValueKind == JsonValueKind.Object
            ? mBag
            : (ivEl.TryGetProperty("payload", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? pEl : ivEl);
        var question = (ivEl.TryGetProperty("message", out var topMsg) && topMsg.ValueKind == JsonValueKind.String ? topMsg.GetString() : null)
            ?? (bag.TryGetProperty("question", out var qEl) && qEl.ValueKind == JsonValueKind.String ? qEl.GetString()! : string.Empty);
        var multiSelect = bag.TryGetProperty("multiSelect", out var mEl) && mEl.ValueKind == JsonValueKind.True;
        var allowFreeText = !bag.TryGetProperty("allowFreeText", out var aEl) || aEl.ValueKind != JsonValueKind.False;
        var expiresAt = (ivEl.TryGetProperty("expiresAt", out var topExp) && topExp.ValueKind == JsonValueKind.String ? topExp.GetString() : null)
            ?? (bag.TryGetProperty("expiresAtUtc", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() : null);
        var options = new List<string>();
        if (bag.TryGetProperty("options", out var optsEl) && optsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in optsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    options.Add(item.GetString()!);
            }
        }

        return new AgUiClientInterrupt(id, reason, question, options, multiSelect, allowFreeText, expiresAt);
    }
}
