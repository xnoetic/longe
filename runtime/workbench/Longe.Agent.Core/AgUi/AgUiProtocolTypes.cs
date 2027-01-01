using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.AgUi;

// M17 (#400, #401, #402, #403, #404, #405, #406) — AG-UI 1.0 wire contracts, SSE codec,
// canonical request fingerprinting, and authoritative session history prefix verification.

public static class AgUiProtocolConstants
{
    public const string SupportedProtocolVersion = "1.0";
    public const string ProtocolVersionHeader = "X-AG-UI-Protocol-Version";
    public const string TurnRequestIdPrefix = "agui:";
    // R-15: one session-wide run id namespace, including cancellation and resume.
    public const string ResumeRequestIdPrefix = TurnRequestIdPrefix;
    public const string ToolSummaryActivityType = "longe.tool.summary.v1";
    public const string BaiciCardActivityType = "longe.baici.v1";
    public const string SubagentProgressActivityType = "longe.subagent.progress.v1";
}

public sealed record AgUiMessage(
    string? Id,
    string Role,
    JsonElement Content,
    string? ActivityType = null)
{
    public string ExtractPlainText()
    {
        if (Content.ValueKind == JsonValueKind.String)
            return Content.GetString() ?? string.Empty;

        if (Content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in Content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var t) &&
                    string.Equals(t.GetString(), "text", StringComparison.OrdinalIgnoreCase) &&
                    part.TryGetProperty("text", out var txt) &&
                    txt.ValueKind == JsonValueKind.String)
                {
                    sb.Append(txt.GetString());
                }
            }
            return sb.ToString();
        }

        return string.Empty;
    }

    public bool HasNonTextContentParts()
    {
        if (Content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)
            return false;
        if (Content.ValueKind != JsonValueKind.Array)
            return true;

        foreach (var part in Content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object ||
                !part.TryGetProperty("type", out var t) ||
                !string.Equals(t.GetString(), "text", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

public sealed record AgUiResumePayload(
    string? InterruptId = null,
    string? Status = null,
    IReadOnlyList<string>? SelectedOptions = null,
    string? FreeText = null,
    JsonElement? Payload = null);

public sealed record AgUiRunAgentInput(
    string ThreadId,
    string RunId,
    IReadOnlyList<AgUiMessage>? Messages = null,
    JsonElement? State = null,
    JsonElement? Tools = null,
    JsonElement? Context = null,
    JsonElement? ForwardedProps = null,
    JsonElement? Resume = null,
    string? ParentRunId = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record AgUiVisibleHistoryTurn(string Role, string Text);

public sealed record AgUiSseFrame(
    string? EventName,
    string? EventId,
    string DataJson,
    string? EventType);

/// <summary>
/// R-15 §3: Deterministic canonical request fingerprint and requestId mapping for AG-UI runs.
/// </summary>
public static class AgUiCanonicalFingerprint
{
    public static string ToTurnRequestId(string runId) =>
        AgUiProtocolConstants.TurnRequestIdPrefix + runId.Trim();

    public static string ToResumeRequestId(string runId) =>
        AgUiProtocolConstants.ResumeRequestIdPrefix + runId.Trim();

    public static string ComputeTurnFingerprint(
        string tenantId,
        string clientAppId,
        string accountId,
        string threadId,
        string runId,
        string userText,
        string modelAlias,
        IReadOnlyList<string>? selectedSkillIds,
        long? expectedSeq = null) =>
        CoreDigest.ObjectSha256(new
        {
            kind = "agui_turn_v1",
            tenantId,
            clientAppId,
            accountId,
            threadId,
            runId = runId.Trim(),
            userText,
            modelAlias,
            selectedSkillIds = selectedSkillIds ?? [],
            expectedSeq
        });

    public static string ComputeResumeFingerprint(
        string tenantId,
        string clientAppId,
        string accountId,
        string threadId,
        string runId,
        string interruptId,
        string status,
        IReadOnlyList<string> selectedOptions,
        string freeText,
        string modelAlias,
        long? expectedSeq = null) =>
        CoreDigest.ObjectSha256(new
        {
            kind = "agui_resume_v1",
            tenantId,
            clientAppId,
            accountId,
            threadId,
            runId = runId.Trim(),
            interruptId = interruptId.Trim(),
            status = status.Trim().ToLowerInvariant(),
            selectedOptions,
            freeText,
            modelAlias,
            expectedSeq
        });
}

/// <summary>
/// R-15 §2, R-18: Verifies that the client-supplied visible `messages` prefix matches authoritative
/// server history verbatim. Activity messages (e.g. rendered Baici cards) are stripped/ignored as non-authoritative
/// display artifacts; any tampered, forged, missing, or reordered user/assistant history is rejected.
/// </summary>
public static class AgUiHistoryPrefixVerifier
{
    public static bool TryExtractNewTurnAndVerifyPrefix(
        IReadOnlyList<AgUiMessage>? clientMessages,
        IReadOnlyList<AgUiVisibleHistoryTurn> authoritativeHistory,
        out string newUserText,
        out string? failureCode,
        out string? failureMessage)
    {
        newUserText = string.Empty;
        failureCode = null;
        failureMessage = null;

        if (clientMessages is null || clientMessages.Count == 0)
        {
            failureCode = "EMPTY_USER_TEXT";
            failureMessage = "AG-UI 请求必须包含非空用户消息。";
            return false;
        }

        // Reject unsupported message roles (system/developer/tool cannot be injected by AG-UI client)
        // and strip activity display messages (R-18 §2).
        var visible = new List<AgUiVisibleHistoryTurn>(clientMessages.Count);
        foreach (var msg in clientMessages)
        {
            var role = (msg.Role ?? string.Empty).Trim().ToLowerInvariant();
            if (role == "activity")
                continue;

            if (role is not ("user" or "assistant"))
            {
                failureCode = "AGUI_UNSUPPORTED_MESSAGE_ROLE";
                failureMessage = $"AG-UI 入口不接受由客户端注入的 `{msg.Role}` 角色消息（R-15）。";
                return false;
            }

            if (msg.HasNonTextContentParts())
            {
                failureCode = "AGUI_UNSUPPORTED_CONTENT_PART";
                failureMessage = "第一批 AG-UI 入口仅支持纯文本消息内容（R-15）。";
                return false;
            }

            visible.Add(new AgUiVisibleHistoryTurn(role, msg.ExtractPlainText()));
        }

        if (visible.Count == 0 || !string.Equals(visible[^1].Role, "user", StringComparison.Ordinal))
        {
            failureCode = "AGUI_LAST_MESSAGE_NOT_USER";
            failureMessage = "AG-UI 新回合请求的最后一条可见消息必须为用户消息（R-15）。";
            return false;
        }

        var candidateText = visible[^1].Text;
        if (string.IsNullOrWhiteSpace(candidateText))
        {
            failureCode = "EMPTY_USER_TEXT";
            failureMessage = "消息内容不能为空。";
            return false;
        }

        var prefixCount = visible.Count - 1;
        // Client may send EITHER:
        // (a) only the single new user turn (delta-style thin client, prefixCount == 0 when authoritativeHistory is non-empty?
        //     Wait: per R-15 §2, if client sends history prefix, it MUST match authoritativeHistory; even if client sends
        //     only the new turn OR full history, let's distinguish:
        //     - If prefixCount == 0 and authoritativeHistory.Count > 0: only allowed when client explicitly omits prior turns?
        //     NO! R-15 §2 specifically says: "若 `messages` 携带历史前缀，与服务端该会话已落盘的可见历史不一致（例如伪造、篡改或跨会话拼接）时，必须拒绝受理，不信任客户端改写的历史".
        //     So prefixCount == 0 is allowed (thin client sending only the new user message), OR prefixCount == authoritativeHistory.Count with exact role+text match;
        //     any non-empty prefix that differs in length, role, or content is rejected as AGUI_HISTORY_MISMATCH!
        if (prefixCount > 0)
        {
            if (prefixCount != authoritativeHistory.Count)
            {
                failureCode = "AGUI_HISTORY_MISMATCH";
                failureMessage = $"客户端提交的历史前缀长度（{prefixCount}）与服务端权威历史（{authoritativeHistory.Count}）不一致（R-15）。";
                return false;
            }

            for (var i = 0; i < prefixCount; i++)
            {
                if (!string.Equals(visible[i].Role, authoritativeHistory[i].Role, StringComparison.Ordinal) ||
                    !string.Equals(visible[i].Text, authoritativeHistory[i].Text, StringComparison.Ordinal))
                {
                    failureCode = "AGUI_HISTORY_MISMATCH";
                    failureMessage = $"客户端提交的第 {i + 1} 条历史消息与服务端权威记录不一致（R-15）。";
                    return false;
                }
            }
        }

        newUserText = candidateText;
        return true;
    }

    public static bool VerifyResumeMessages(
        IReadOnlyList<AgUiMessage>? clientMessages,
        IReadOnlyList<AgUiVisibleHistoryTurn> authoritativeHistory,
        out bool hasNewUserMessage,
        out string? failureCode,
        out string? failureMessage)
    {
        hasNewUserMessage = false;
        failureCode = null;
        failureMessage = null;

        if (clientMessages is null || clientMessages.Count == 0)
            return true;

        var visible = new List<AgUiVisibleHistoryTurn>(clientMessages.Count);
        foreach (var msg in clientMessages)
        {
            var role = (msg.Role ?? string.Empty).Trim().ToLowerInvariant();
            if (role == "activity")
                continue;

            if (role is not ("user" or "assistant"))
            {
                failureCode = "AGUI_UNSUPPORTED_MESSAGE_ROLE";
                failureMessage = $"AG-UI 续答请求不接受由客户端注入的 `{msg.Role}` 角色消息（R-15）。";
                return false;
            }

            if (msg.HasNonTextContentParts())
            {
                failureCode = "AGUI_UNSUPPORTED_CONTENT_PART";
                failureMessage = "第一批 AG-UI 入口仅支持纯文本消息内容（R-15）。";
                return false;
            }

            visible.Add(new AgUiVisibleHistoryTurn(role, msg.ExtractPlainText()));
        }

        if (visible.Count > authoritativeHistory.Count)
        {
            // Extra trailing message(s) on a resume request: check if it's a mixed new user message (R-17 §2).
            if (string.Equals(visible[^1].Role, "user", StringComparison.Ordinal))
            {
                hasNewUserMessage = true;
                failureCode = "AGUI_RESUME_MIXED_USER_MESSAGE";
                failureMessage = "访谈续答请求不得同时混入新的用户指令（R-17）。";
                return false;
            }

            failureCode = "AGUI_HISTORY_MISMATCH";
            failureMessage = "续答请求的历史前缀与服务端权威历史不一致（R-15）。";
            return false;
        }

        if (visible.Count > 0 && visible.Count != authoritativeHistory.Count)
        {
            failureCode = "AGUI_HISTORY_MISMATCH";
            failureMessage = "续答请求的历史前缀与服务端权威历史不一致（R-15）。";
            return false;
        }

        for (var i = 0; i < visible.Count; i++)
        {
            if (!string.Equals(visible[i].Role, authoritativeHistory[i].Role, StringComparison.Ordinal) ||
                !string.Equals(visible[i].Text, authoritativeHistory[i].Text, StringComparison.Ordinal))
            {
                failureCode = "AGUI_HISTORY_MISMATCH";
                failureMessage = $"续答请求的第 {i + 1} 条历史消息与服务端权威记录不一致（R-15）。";
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Incremental, chunk-boundary-safe AG-UI 1.0 SSE frame encoder and decoder.
/// Handles arbitrary byte/character chunk splits, LF/CRLF/CR line endings, comments, and multi-line `data:` blocks.
/// </summary>
public sealed class AgUiSseParser
{
    private readonly StringBuilder lineBuffer = new();
    private readonly List<string> dataLines = [];
    private string? currentEventName;
    private string? currentEventId;
    private bool pendingCr;

    public static string FormatEvent(string dataJson, string? eventId = null, string? eventName = null)
    {
        var sb = new StringBuilder(dataJson.Length + 32);
        if (!string.IsNullOrEmpty(eventId))
            sb.Append("id: ").Append(SanitizeHeaderValue(eventId)).Append('\n');
        if (!string.IsNullOrEmpty(eventName))
            sb.Append("event: ").Append(SanitizeHeaderValue(eventName)).Append('\n');
        foreach (var line in dataJson.Split('\n'))
        {
            var trimmed = line.EndsWith('\r') ? line[..^1] : line;
            sb.Append("data: ").Append(trimmed).Append('\n');
        }
        sb.Append('\n');
        return sb.ToString();
    }

    public IReadOnlyList<AgUiSseFrame> Push(ReadOnlySpan<char> chunk)
    {
        var frames = new List<AgUiSseFrame>();
        for (var i = 0; i < chunk.Length; i++)
        {
            var ch = chunk[i];
            if (pendingCr)
            {
                pendingCr = false;
                if (ch == '\n')
                    continue;
            }

            if (ch == '\r')
            {
                pendingCr = true;
                ProcessLine(lineBuffer.ToString(), frames);
                lineBuffer.Clear();
            }
            else if (ch == '\n')
            {
                ProcessLine(lineBuffer.ToString(), frames);
                lineBuffer.Clear();
            }
            else
            {
                lineBuffer.Append(ch);
            }
        }
        return frames;
    }

    public IReadOnlyList<AgUiSseFrame> Flush()
    {
        var frames = new List<AgUiSseFrame>();
        pendingCr = false;
        if (lineBuffer.Length > 0)
        {
            ProcessLine(lineBuffer.ToString(), frames);
            lineBuffer.Clear();
        }
        DispatchCurrentFrame(frames);
        return frames;
    }

    private void ProcessLine(string line, List<AgUiSseFrame> frames)
    {
        if (line.Length == 0)
        {
            DispatchCurrentFrame(frames);
            return;
        }

        if (line[0] == ':')
            return; // SSE comment / keep-alive ping

        var colon = line.IndexOf(':');
        string field;
        string value;
        if (colon < 0)
        {
            field = line;
            value = string.Empty;
        }
        else
        {
            field = line[..colon];
            value = colon + 1 < line.Length && line[colon + 1] == ' '
                ? line[(colon + 2)..]
                : line[(colon + 1)..];
        }

        switch (field)
        {
            case "data":
                dataLines.Add(value);
                break;
            case "event":
                currentEventName = value;
                break;
            case "id":
                if (!value.Contains('\0'))
                    currentEventId = value;
                break;
        }
    }

    private void DispatchCurrentFrame(List<AgUiSseFrame> frames)
    {
        if (dataLines.Count == 0)
        {
            currentEventName = null;
            return;
        }

        var dataJson = string.Join('\n', dataLines);
        dataLines.Clear();
        var evName = currentEventName;
        var evId = currentEventId;
        currentEventName = null;

        string? evType = null;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("type", out var typeProp) &&
                typeProp.ValueKind == JsonValueKind.String)
            {
                evType = typeProp.GetString();
            }
        }
        catch (JsonException)
        {
            // Preserve raw frame with EventType = null so callers can classify malformed JSON deterministically.
        }

        frames.Add(new AgUiSseFrame(evName, evId, dataJson, evType));
    }

    private static string SanitizeHeaderValue(string value) =>
        value.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
}
