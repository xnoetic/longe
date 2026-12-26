// Refused-field fallback classifier, bounded 4 KiB body parser, JSON stripper, compat patch builder,
// and in-process route/model memory (Issue #282, unified with #227, Workbench R-8/R-9, Worker R-8).
//
// Gateway error phrasing patterns and test vectors ported from yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/refusedParamsFallback.ts
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/turns/refusedparams.go
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/569-a-gateway-refused-what-alma-added.md
//
// Upstream license: MIT License, Copyright (c) 2025-2026 yetone.
// Adapted for Longe's closed optional-field vocabulary, explicit compat lock semantics,
// envelope-aware anti-spoofing JSON inspection, bounded 4 KiB error-body reading, and R-8 redaction
// (no upstream text or URL ever leaves this module).

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core;

/// <summary>
/// Closed vocabulary of Longe-added optional request fields whose removal leaves model answers
/// equivalent. Adding any new field requires explicit review proving answer equivalence (#282).
/// </summary>
public enum RefusedFieldKind
{
    /// <summary><c>stream_options</c> (<c>{ "include_usage": true }</c>); omitting leaves streaming usage unreported.</summary>
    StreamOptions,
    /// <summary><c>tool_choice</c> strictly when its value is <c>"auto"</c>; other values are never dropped.</summary>
    ToolChoice,
    /// <summary><c>reasoning_effort</c> sent on Chat Completions.</summary>
    ReasoningEffort,
    /// <summary><c>thinking</c> sent by deepseek/zai/string-thinking formats or Anthropic Messages.</summary>
    Thinking,
    /// <summary><c>reasoning</c> sent by openrouter/together/ant-ling formats.</summary>
    Reasoning,
    /// <summary><c>enable_thinking</c> sent by qwen format.</summary>
    EnableThinking,
    /// <summary><c>chat_template_kwargs</c> sent by qwen-chat-template format.</summary>
    ChatTemplateKwargs,
    /// <summary><c>output_config</c> sent by DeepSeek Anthropic Messages wire.</summary>
    OutputConfig,
    /// <summary><c>cache_control</c> prompt-cache breakpoint markers (#227).</summary>
    CacheControl,
}

/// <summary>
/// Explicit user or template compat declarations that must never be overridden by automatic fallback.
/// Only explicit <c>compat</c>/<c>modelCompat</c> entries lock fields; implicit provider-kind defaults do not.
/// </summary>
public sealed record RefusedFieldExplicitLocks(
    bool StreamOptionsLocked = false,
    bool ToolChoiceAutoLocked = false,
    bool ReasoningEffortLocked = false,
    bool ThinkingFormatLocked = false,
    bool CacheControlLocked = false)
{
    public static readonly RefusedFieldExplicitLocks None = new();

    public bool IsLocked(RefusedFieldKind field) => field switch
    {
        RefusedFieldKind.StreamOptions => StreamOptionsLocked,
        RefusedFieldKind.ToolChoice => ToolChoiceAutoLocked,
        RefusedFieldKind.ReasoningEffort => ReasoningEffortLocked,
        RefusedFieldKind.Thinking
            or RefusedFieldKind.Reasoning
            or RefusedFieldKind.EnableThinking
            or RefusedFieldKind.ChatTemplateKwargs
            or RefusedFieldKind.OutputConfig => ThinkingFormatLocked,
        RefusedFieldKind.CacheControl => CacheControlLocked,
        _ => true,
    };
}

/// <summary>
/// Per-request facts needed to decide whether a refused field can be safely dropped without
/// touching fields Longe did not send or overriding explicit user/template compat choices.
/// </summary>
public sealed record RefusedFieldContext(
    IReadOnlySet<RefusedFieldKind> SentFields,
    RefusedFieldExplicitLocks? Locks = null)
{
    public RefusedFieldExplicitLocks EffectiveLocks => Locks ?? RefusedFieldExplicitLocks.None;
}

/// <summary>
/// R-8 safe decision output: contains only closed-vocabulary field kinds and a boolean verdict,
/// never raw upstream error prose, credentials, or URLs.
/// </summary>
public sealed record RefusedFieldDecision(IReadOnlyList<RefusedFieldKind> Fields)
{
    public static readonly RefusedFieldDecision None = new([]);
    public bool ShouldFallback => Fields.Count > 0;
}

/// <summary>
/// Equivalent explicit <c>modelCompat</c> patch derived from auto-dropped fields for one-click solidification.
/// </summary>
public sealed record RefusedFieldCompatPatch(
    bool? SupportsUsageInStreaming = null,
    bool? SupportsToolChoiceAuto = null,
    bool? SupportsReasoningEffort = null,
    string? ThinkingFormat = null,
    bool? SupportsCacheControl = null,
    bool UsageUnreported = false)
{
    public bool IsEmpty =>
        SupportsUsageInStreaming is null &&
        SupportsToolChoiceAuto is null &&
        SupportsReasoningEffort is null &&
        ThinkingFormat is null &&
        SupportsCacheControl is null;
}

/// <summary>
/// Pure, host-independent classifier and stripper for strict-gateway refused optional fields.
/// </summary>
public static partial class RefusedFieldFallback
{
    /// <summary>Maximum number of error body bytes inspected (4 KiB, R-8 bounded read).</summary>
    public const int MaxErrorBodyBytes = 4096;

    /// <summary>Maximum fallback retry rounds within a single delivery when an upstream refuses fields one by one.</summary>
    public const int MaxRetries = 4;

    // LiteLLM: does not support parameters: ['a', 'b'] or {'tool_choice': 'auto'}.
    [GeneratedRegex(@"not support(?:ed)? param(?:eter)?s?:?\s*[\[{]([^\]}]*)[\]}]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ListPattern();

    [GeneratedRegex(@"[a-z_]+(?:\.[a-z_]+)*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex WordPattern();

    // OpenAI / Anthropic / Gemini / Go / Rust / Python prefix parameter-refusal phrasing.
    [GeneratedRegex(@"(?:unsupported|unknown|unrecognized|unexpected)(?: request| keyword| body| json)? (?:parameter|param|argument|field|name|property)(?:s|\(s\))?(?: supplied)?\s*:?\s*[\\""'`]*([a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PrefixNamePattern();

    // Groq / generic suffix phrasing: property 'a' is unsupported, "a" is not supported / not allowed / not permitted.
    [GeneratedRegex(@"[""'`]([a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*)[\\""'`]+\s+(?:is|are)\s+(?:not supported|unsupported|not permitted|not allowed|unknown|unrecognized)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SuffixNamePattern();

    // Pydantic / FastAPI / JSON Schema / Zod extra-input markers.
    [GeneratedRegex(@"extra_forbidden|extra (?:inputs|fields) (?:are )?not permitted|additional properties are not allowed|unrecognized key(?:s|\(s\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExtraMarkerPattern();

    // Pydantic JSON loc array starting with "body" (for plain-text/partially-escaped bodies).
    [GeneratedRegex(@"\\*""body\\*""((?:\s*,\s*(?:\d+|\\*""[a-z0-9_\-\.]+\\*""))+?)\s*\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PydanticLocPattern();

    // Pydantic textual path: stream_options: Extra inputs are not permitted / messages[0].system.cache_control — Extra inputs are not permitted.
    [GeneratedRegex(@"([a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*)\s*(?::|—|–|-)\s*extra (?:inputs|fields)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExtraTextPathPattern();

    // Reversed extra phrasing: Extra inputs are not permitted: cache_control / extra fields not permitted: cache_control.
    [GeneratedRegex(@"extra (?:inputs|fields) (?:are )?not permitted\s*[:：—–-]\s*[\\""'`]*([a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExtraSuffixFieldPattern();

    // JSON Schema: Additional properties are not allowed ('stream_options' was unexpected).
    [GeneratedRegex(@"additional properties are not allowed\s*\(\s*[\\""'`]*([a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*)[\\""'`]*\s+was unexpected\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AdditionalPropertyPattern();

    // Zod: Unrecognized key(s) in object: 'stream_options', 'tool_choice'.
    [GeneratedRegex(@"unrecognized key(?:s|\(s\))?(?:\s+in object)?\s*:?\s*([\\""'`]+[a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*[\\""'`]+(?:\s*,\s*[\\""'`]+[a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*[\\""'`]+)*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UnrecognizedKeysPattern();

    // Chinese gateway phrasing: 不支持参数 stream_options / 未知字段 "cache_control" / 'tool_choice' 不被支持.
    [GeneratedRegex(@"(?:不支持|未知|无法识别|不允许)(?:的)?(?:请求)?(?:参数|字段|属性)\s*[:：]?\s*[\\""'`]*([a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ZhPrefixPattern();

    [GeneratedRegex(@"[""'`]([a-z0-9_\[\]]+(?:\.[a-z0-9_\[\]]+)*)[\\""'`]+\s*(?:参数|字段)?\s*(?:不支持|不被支持|不允许|未知)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ZhSuffixPattern();

    // Refused-value guard: value rejections must remain visible errors, never trigger field dropping.
    [GeneratedRegex(@"\b(?:unsupported value|invalid value|invalid_value|value_error)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ValueErrorMarkerPattern();

    [GeneratedRegex(@"(?:unsupported|unknown|unrecognized|unexpected)(?: request| keyword| body| json)? (?:parameter|param|argument|field|name|property)|not support(?:ed)? param(?:eter)?s?:?|extra_forbidden|extra (?:inputs|fields) (?:are )?not permitted|additional properties are not allowed|unrecognized key(?:s|\(s\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExplicitFieldRefusalMarkerPattern();

    [GeneratedRegex(@"\bvalue\b[^.!?\r\n]{0,32}\bfor\s+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SuffixValueForPrefixPattern();

    [GeneratedRegex(@"\\*""([a-z0-9_\-\.]+)\\*""|(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex LocSegmentPattern();

    /// <summary>Canonical wire field name for a closed-vocabulary entry.</summary>
    public static string WireName(RefusedFieldKind field) => field switch
    {
        RefusedFieldKind.StreamOptions => "stream_options",
        RefusedFieldKind.ToolChoice => "tool_choice",
        RefusedFieldKind.ReasoningEffort => "reasoning_effort",
        RefusedFieldKind.Thinking => "thinking",
        RefusedFieldKind.Reasoning => "reasoning",
        RefusedFieldKind.EnableThinking => "enable_thinking",
        RefusedFieldKind.ChatTemplateKwargs => "chat_template_kwargs",
        RefusedFieldKind.OutputConfig => "output_config",
        RefusedFieldKind.CacheControl => "cache_control",
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Unknown refused field kind."),
    };

    /// <summary>Truncates raw UTF-8 response bytes to at most <see cref="MaxErrorBodyBytes"/> (4 KiB).</summary>
    public static string BoundErrorBody(ReadOnlySpan<byte> bodyBytes)
    {
        if (bodyBytes.IsEmpty) return string.Empty;
        var slice = bodyBytes.Length > MaxErrorBodyBytes ? bodyBytes[..MaxErrorBodyBytes] : bodyBytes;
        return Encoding.UTF8.GetString(slice);
    }

    /// <summary>Truncates an error body string so its UTF-8 byte size never exceeds <see cref="MaxErrorBodyBytes"/> (4 KiB).</summary>
    public static string BoundErrorBody(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        if (Encoding.UTF8.GetByteCount(text) <= MaxErrorBodyBytes) return text;
        var bytes = Encoding.UTF8.GetBytes(text);
        return Encoding.UTF8.GetString(bytes, 0, MaxErrorBodyBytes);
    }

    /// <summary>
    /// Detects unsupported closed-vocabulary fields from an HTTP status code and bounded error body.
    /// Triggers strictly on HTTP 400 or 422; never exposes upstream text in the return value.
    /// </summary>
    public static IReadOnlyList<RefusedFieldKind> DetectUnsupportedFields(int statusCode, string? errorBody)
    {
        if (statusCode is not (400 or 422)) return [];
        return DetectFromPayload(BoundErrorBody(errorBody), isSse: false, sseEventIsError: false);
    }

    /// <summary>
    /// Detects unsupported closed-vocabulary fields from bounded UTF-8 HTTP error bytes.
    /// Triggers strictly on HTTP 400 or 422.
    /// </summary>
    public static IReadOnlyList<RefusedFieldKind> DetectUnsupportedFields(int statusCode, ReadOnlySpan<byte> errorBodyBytes)
    {
        if (statusCode is not (400 or 422)) return [];
        return DetectFromPayload(BoundErrorBody(errorBodyBytes), isSse: false, sseEventIsError: false);
    }

    /// <summary>
    /// Detects unsupported closed-vocabulary fields from a parsed SSE error event payload.
    /// Enforces envelope anti-spoofing: ignores non-error events and frames carrying generated content.
    /// </summary>
    public static IReadOnlyList<RefusedFieldKind> DetectSseErrorFields(string? eventType, string? dataJson)
    {
        var bounded = BoundErrorBody(dataJson);
        if (bounded.Length == 0) return [];
        return DetectFromPayload(
            bounded,
            isSse: true,
            sseEventIsError: string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Full HTTP refusal decision: checks HTTP 400/422, bounded 4 KiB text, closed vocabulary,
    /// request-sent membership, and explicit user/template compat locks.
    /// </summary>
    public static RefusedFieldDecision DetectHttpRefusal(int statusCode, string? errorBody, RefusedFieldContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (statusCode is not (400 or 422)) return RefusedFieldDecision.None;
        return FilterByContext(DetectUnsupportedFields(statusCode, errorBody), context);
    }

    /// <summary>
    /// Full HTTP refusal decision from bounded UTF-8 bytes.
    /// </summary>
    public static RefusedFieldDecision DetectHttpRefusal(int statusCode, ReadOnlySpan<byte> errorBodyBytes, RefusedFieldContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (statusCode is not (400 or 422)) return RefusedFieldDecision.None;
        return FilterByContext(DetectUnsupportedFields(statusCode, errorBodyBytes), context);
    }

    /// <summary>
    /// Detects refused optional fields in a parsed SSE error event payload (for <c>!emitted</c>
    /// first-event refusal fallback, #227 / R-9). Non-error payloads always return <see cref="RefusedFieldDecision.None"/>.
    /// </summary>
    public static RefusedFieldDecision DetectSseErrorRefusal(string? errorEventJson, RefusedFieldContext context) =>
        DetectSseErrorRefusal(eventType: null, errorEventJson, context);

    /// <summary>
    /// Detects refused optional fields in a parsed SSE error event payload with optional SSE <c>event:</c> name.
    /// </summary>
    public static RefusedFieldDecision DetectSseErrorRefusal(string? eventType, string? errorEventJson, RefusedFieldContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return FilterByContext(DetectSseErrorFields(eventType, errorEventJson), context);
    }

    /// <summary>
    /// Builds the equivalent explicit <c>modelCompat</c> patch for one-click persistence in settings.
    /// </summary>
    public static RefusedFieldCompatPatch BuildCompatPatch(IReadOnlyCollection<RefusedFieldKind> droppedFields)
    {
        ArgumentNullException.ThrowIfNull(droppedFields);
        if (droppedFields.Count == 0) return new RefusedFieldCompatPatch();

        bool? usageInStreaming = null;
        bool? toolChoiceAuto = null;
        bool? reasoningEffort = null;
        string? thinkingFormat = null;
        bool? cacheControl = null;

        foreach (var field in droppedFields)
        {
            switch (field)
            {
                case RefusedFieldKind.StreamOptions:
                    usageInStreaming = false;
                    break;
                case RefusedFieldKind.ToolChoice:
                    toolChoiceAuto = false;
                    break;
                case RefusedFieldKind.ReasoningEffort:
                    reasoningEffort = false;
                    break;
                case RefusedFieldKind.Thinking:
                case RefusedFieldKind.Reasoning:
                case RefusedFieldKind.EnableThinking:
                case RefusedFieldKind.ChatTemplateKwargs:
                case RefusedFieldKind.OutputConfig:
                    thinkingFormat = "none";
                    break;
                case RefusedFieldKind.CacheControl:
                    cacheControl = false;
                    break;
            }
        }

        return new RefusedFieldCompatPatch(
            SupportsUsageInStreaming: usageInStreaming,
            SupportsToolChoiceAuto: toolChoiceAuto,
            SupportsReasoningEffort: reasoningEffort,
            ThinkingFormat: thinkingFormat,
            SupportsCacheControl: cacheControl,
            UsageUnreported: usageInStreaming == false);
    }

    /// <summary>
    /// Strips the specified closed-vocabulary fields from a JSON request body in place, returning
    /// which fields were actually present and removed. <c>tool_choice</c> is removed strictly when
    /// its JSON value is <c>"auto"</c>.
    /// </summary>
    public static IReadOnlyList<RefusedFieldKind> StripDroppedFields(JsonObject body, IReadOnlyCollection<RefusedFieldKind> fields)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0) return [];

        var removed = new List<RefusedFieldKind>();
        foreach (var field in fields)
        {
            switch (field)
            {
                case RefusedFieldKind.StreamOptions:
                    if (body.Remove("stream_options")) removed.Add(field);
                    break;
                case RefusedFieldKind.ToolChoice:
                    if (body.TryGetPropertyValue("tool_choice", out var tc) &&
                        tc is JsonValue tcVal &&
                        tcVal.TryGetValue<string>(out var tcStr) &&
                        string.Equals(tcStr, "auto", StringComparison.Ordinal))
                    {
                        body.Remove("tool_choice");
                        removed.Add(field);
                    }
                    break;
                case RefusedFieldKind.ReasoningEffort:
                    if (body.Remove("reasoning_effort")) removed.Add(field);
                    break;
                case RefusedFieldKind.Thinking:
                    if (body.Remove("thinking")) removed.Add(field);
                    break;
                case RefusedFieldKind.Reasoning:
                    if (body.Remove("reasoning")) removed.Add(field);
                    break;
                case RefusedFieldKind.EnableThinking:
                    if (body.Remove("enable_thinking")) removed.Add(field);
                    break;
                case RefusedFieldKind.ChatTemplateKwargs:
                    if (body.Remove("chat_template_kwargs")) removed.Add(field);
                    break;
                case RefusedFieldKind.OutputConfig:
                    if (body.Remove("output_config")) removed.Add(field);
                    break;
                case RefusedFieldKind.CacheControl:
                    if (StripCacheControl(body)) removed.Add(field);
                    break;
            }
        }
        return removed;
    }

    /// <summary>
    /// Removes wire <c>cache_control</c> breakpoints from top-level, system, messages, message content parts,
    /// and tool entries, never touching tool schemas (<c>input_schema</c>/<c>parameters</c>) or user arguments.
    /// </summary>
    public static bool StripCacheControl(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var found = body.Remove("cache_control");
        found |= StripCacheControlFromContainer(body["system"]);
        found |= StripCacheControlFromContainer(body["messages"]);
        found |= StripCacheControlFromContainer(body["tools"]);
        return found;
    }

    /// <summary>Returns whether a request body contains any wire <c>cache_control</c> breakpoint.</summary>
    public static bool ContainsCacheControl(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return body.ContainsKey("cache_control") ||
               ContainsCacheControlInContainer(body["system"]) ||
               ContainsCacheControlInContainer(body["messages"]) ||
               ContainsCacheControlInContainer(body["tools"]);
    }

    private static bool StripCacheControlFromContainer(JsonNode? node)
    {
        var found = false;
        if (node is JsonObject obj)
        {
            if (obj.Remove("cache_control")) found = true;
            if (obj.TryGetPropertyValue("content", out var content))
                found |= StripCacheControlFromContainer(content);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                found |= StripCacheControlFromContainer(item);
        }
        return found;
    }

    private static bool ContainsCacheControlInContainer(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (obj.ContainsKey("cache_control")) return true;
            if (obj.TryGetPropertyValue("content", out var content) && ContainsCacheControlInContainer(content))
                return true;
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                if (ContainsCacheControlInContainer(item)) return true;
        }
        return false;
    }

    private static RefusedFieldDecision FilterByContext(IReadOnlyList<RefusedFieldKind> detected, RefusedFieldContext context)
    {
        if (detected.Count == 0 || context.SentFields.Count == 0) return RefusedFieldDecision.None;
        var locks = context.EffectiveLocks;
        var outList = new List<RefusedFieldKind>(detected.Count);
        var seen = new HashSet<RefusedFieldKind>();

        foreach (var raw in detected)
        {
            var resolved = raw;
            if (!context.SentFields.Contains(resolved))
            {
                // Upstream gateways translating OpenAI reasoning_effort <-> reasoning.effort may name either form.
                if (raw == RefusedFieldKind.ReasoningEffort && context.SentFields.Contains(RefusedFieldKind.Reasoning))
                    resolved = RefusedFieldKind.Reasoning;
                else
                    continue;
            }
            if (locks.IsLocked(resolved)) continue;
            if (seen.Add(resolved)) outList.Add(resolved);
        }

        return outList.Count == 0 ? RefusedFieldDecision.None : new RefusedFieldDecision(outList);
    }

    private static IReadOnlyList<RefusedFieldKind> DetectFromPayload(string text, bool isSse, bool sseEventIsError)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var trimmed = text.AsSpan().TrimStart();
        if (!isSse && trimmed[0] is not ('{' or '['))
            return DetectFromDiagnosticText(text);

        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return isSse ? [] : DetectFromDiagnosticText(text);

            // Anti-spoofing (#227): never classify payloads that also carry generated choices/deltas/reasoning.
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is "choices" or "delta" or "content" or "usage" or
                    "tool_calls" or "reasoning" or "reasoning_content" or "completion")
                    return [];
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                return DetectFromJsonDiagnostic(error);

            if (isSse && !sseEventIsError &&
                (!root.TryGetProperty("type", out var typeProp) ||
                 typeProp.ValueKind != JsonValueKind.String ||
                 !string.Equals(typeProp.GetString(), "error", StringComparison.OrdinalIgnoreCase)))
            {
                return [];
            }

            return DetectFromJsonDiagnostic(root);
        }
        catch (JsonException)
        {
            // Non-JSON or truncated JSON (>4 KiB body cut mid-object): never match SSE; for HTTP 400/422 fall back
            // to plain-text regex matching only when no echoed "input" field spoofing is present.
            return isSse ? [] : DetectFromDiagnosticText(text);
        }
    }

    private static IReadOnlyList<RefusedFieldKind> DetectFromJsonDiagnostic(JsonElement value)
    {
        var result = new List<RefusedFieldKind>();
        var seen = new HashSet<RefusedFieldKind>();
        void Collect(RefusedFieldKind kind)
        {
            if (seen.Add(kind)) result.Add(kind);
        }

        void Walk(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                foreach (var f in DetectFromDiagnosticText(el.GetString()!)) Collect(f);
                return;
            }
            if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray()) Walk(item);
                return;
            }
            if (el.ValueKind != JsonValueKind.Object) return;

            if (el.TryGetProperty("detail", out var detail))
                Walk(detail);

            // Structured Pydantic validation item: check loc ONLY when type/msg signals extra_forbidden / extra inputs,
            // and NEVER inspect echoed "input" values.
            var textFields = new StringBuilder();
            string? itemType = null;
            string? itemMsg = null;
            List<string>? locSegments = null;

            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Name is "message" or "msg" or "code" or "type" && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var s = prop.Value.GetString()!;
                    if (prop.Name == "type") itemType = s;
                    if (prop.Name == "msg") itemMsg = s;
                    if (textFields.Length > 0) textFields.Append(' ');
                    textFields.Append(s);
                }
                else if (prop.Name == "loc" && prop.Value.ValueKind == JsonValueKind.Array)
                {
                    locSegments = [];
                    foreach (var seg in prop.Value.EnumerateArray())
                    {
                        if (seg.ValueKind == JsonValueKind.String)
                            locSegments.Add(seg.GetString()!.ToLowerInvariant());
                        else if (seg.ValueKind == JsonValueKind.Number)
                            locSegments.Add(seg.GetRawText());
                    }
                }
            }

            if (locSegments is { Count: >= 2 } && locSegments[0] == "body")
            {
                var isExtra = string.Equals(itemType, "extra_forbidden", StringComparison.OrdinalIgnoreCase) ||
                              (itemMsg != null && ExtraMarkerPattern().IsMatch(itemMsg));
                if (isExtra)
                {
                    AddPydanticLocSegments(locSegments.Skip(1).ToList(), raw =>
                    {
                        if (TryMapToken(raw, out var kind)) Collect(kind);
                    });
                }
            }

            if (textFields.Length > 0)
            {
                foreach (var f in DetectFromDiagnosticText(textFields.ToString())) Collect(f);
            }
        }

        Walk(value);
        return result;
    }

    private static IReadOnlyList<RefusedFieldKind> DetectFromDiagnosticText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        // Guard against value rejections (e.g. "Unsupported value: 'reasoning_effort' ...").
        if (ValueErrorMarkerPattern().IsMatch(text) && !ExplicitFieldRefusalMarkerPattern().IsMatch(text))
            return [];

        var result = new List<RefusedFieldKind>();
        var seen = new HashSet<RefusedFieldKind>();

        void AddToken(string? rawToken)
        {
            if (TryMapToken(rawToken, out var kind) && seen.Add(kind))
                result.Add(kind);
        }

        // 1. LiteLLM list / dict style: does not support parameters: ['a', 'b']
        foreach (Match m in ListPattern().Matches(text))
        {
            foreach (Match w in WordPattern().Matches(m.Groups[1].Value))
                AddToken(w.Value);
        }

        // 2. Prefix named-parameter style: Unsupported parameter: 'a', Unknown field "a", ...
        foreach (Match m in PrefixNamePattern().Matches(text))
            AddToken(m.Groups[1].Value);

        // 3. Suffix named-parameter style: "a" is not supported / property 'a' is unsupported
        foreach (Match m in SuffixNamePattern().Matches(text))
        {
            var prefixStart = Math.Max(0, m.Index - 48);
            var prefix = text[prefixStart..m.Index];
            if (SuffixValueForPrefixPattern().IsMatch(prefix))
                continue;
            AddToken(m.Groups[1].Value);
        }

        // 4. Chinese gateway phrasing
        foreach (Match m in ZhPrefixPattern().Matches(text))
            AddToken(m.Groups[1].Value);
        foreach (Match m in ZhSuffixPattern().Matches(text))
            AddToken(m.Groups[1].Value);

        // 5. Pydantic extra_forbidden / JSON Schema additional properties / Zod unrecognized keys
        var extraTextPathMatched = false;
        if (ExtraMarkerPattern().IsMatch(text))
        {
            foreach (Match m in PydanticLocPattern().Matches(text))
                AddPydanticLocRaw(m.Groups[1].Value, AddToken);

            foreach (Match m in ExtraTextPathPattern().Matches(text))
            {
                extraTextPathMatched = true;
                AddToken(m.Groups[1].Value);
            }

            foreach (Match m in ExtraSuffixFieldPattern().Matches(text))
                AddToken(m.Groups[1].Value);

            foreach (Match m in AdditionalPropertyPattern().Matches(text))
                AddToken(m.Groups[1].Value);

            foreach (Match m in UnrecognizedKeysPattern().Matches(text))
            {
                foreach (Match w in WordPattern().Matches(m.Groups[1].Value))
                    AddToken(w.Value);
            }
        }

        // 6. Unquoted / camelCase / spaced cache_control refusal directives (#227 compatibility):
        // e.g. "cache_control is not supported", "cacheControl is unsupported on this model", "invalid cache control directive".
        if (!seen.Contains(RefusedFieldKind.CacheControl) && !extraTextPathMatched && MatchesCacheControlRefusalText(text))
            AddToken("cache_control");

        return result;
    }

    private static bool MatchesCacheControlRefusalText(string text)
    {
        var mentionsCacheControl =
            text.Contains("cache_control", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cacheControl", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("cache control", StringComparison.OrdinalIgnoreCase);
        if (!mentionsCacheControl) return false;

        return text.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("extra", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("not permitted", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unexpected", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("unrecognized", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("forbidden", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("disallowed", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("not allowed", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddPydanticLocRaw(string rawSegments, Action<string?> addToken)
    {
        var segments = new List<string>();
        foreach (Match seg in LocSegmentPattern().Matches(rawSegments))
        {
            var val = seg.Groups[1].Success ? seg.Groups[1].Value : seg.Groups[2].Value;
            if (!string.IsNullOrEmpty(val)) segments.Add(val.ToLowerInvariant());
        }
        AddPydanticLocSegments(segments, addToken);
    }

    private static void AddPydanticLocSegments(IReadOnlyList<string> segments, Action<string?> addToken)
    {
        if (segments.Count == 0) return;

        // Direct top-level body property: ["body", "stream_options"]
        if (segments.Count == 1)
        {
            addToken(segments[0]);
            return;
        }

        // Two-level known nested parameter: ["body", "reasoning", "effort"], ["body", "stream_options", "include_usage"], ...
        if (segments.Count == 2)
        {
            addToken(segments[0] + "." + segments[1]);
            if (segments[1] == "cache_control") addToken("cache_control");
            return;
        }

        // Deeper path inside messages/system/tools: ONLY cache_control is a nested droppable marker.
        if (segments[^1] == "cache_control")
            addToken("cache_control");
    }

    private static bool TryMapToken(string? raw, out RefusedFieldKind kind)
    {
        kind = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var token = raw.Trim().ToLowerInvariant();

        // Direct closed-vocabulary top-level or dotted parameter matches.
        switch (token)
        {
            case "stream_options":
            case "stream_options.include_usage":
                kind = RefusedFieldKind.StreamOptions;
                return true;
            case "tool_choice":
                kind = RefusedFieldKind.ToolChoice;
                return true;
            case "reasoning_effort":
                kind = RefusedFieldKind.ReasoningEffort;
                return true;
            case "thinking":
            case "thinking.type":
            case "thinking.budget_tokens":
            case "thinking.clear_thinking":
                kind = RefusedFieldKind.Thinking;
                return true;
            case "reasoning":
            case "reasoning.effort":
            case "reasoning.summary":
            case "reasoning.enabled":
                kind = RefusedFieldKind.Reasoning;
                return true;
            case "enable_thinking":
                kind = RefusedFieldKind.EnableThinking;
                return true;
            case "chat_template_kwargs":
            case "chat_template_kwargs.enable_thinking":
            case "chat_template_kwargs.preserve_thinking":
                kind = RefusedFieldKind.ChatTemplateKwargs;
                return true;
            case "output_config":
            case "output_config.effort":
                kind = RefusedFieldKind.OutputConfig;
                return true;
            case "cache_control":
            case "cache_control.type":
                kind = RefusedFieldKind.CacheControl;
                return true;
        }

        // Nested cache_control path (e.g. "messages[0].system.cache_control", "messages.0.content.0.cache_control",
        // "system[0].cache_control", "tools[0].cache_control").
        if (token.EndsWith(".cache_control", StringComparison.Ordinal) ||
            token.EndsWith(".cache_control.type", StringComparison.Ordinal))
        {
            kind = RefusedFieldKind.CacheControl;
            return true;
        }

        return false;
    }
}

/// <summary>Snapshot of auto-dropped fields learned in-process for one (route, fingerprint, model).</summary>
public sealed record RefusedFieldRecord(
    string Route,
    string Fingerprint,
    string ModelId,
    string WireModel,
    IReadOnlyList<RefusedFieldKind> Fields);

/// <summary>
/// Thread-safe in-process memory of auto-dropped closed-vocabulary fields keyed by
/// <c>(profile.Fingerprint, wireModel)</c> (#282, #227). Invalidates automatically when the
/// route's fingerprint changes, when <see cref="ForgetRoute"/> is called, or when solidified.
/// </summary>
public sealed class RefusedFieldMemory
{
    private readonly record struct Key(string Fingerprint, string WireModel);

    private sealed class Entry(string route, string fingerprint, string modelId, string wireModel)
    {
        internal string Route { get; } = route;
        internal string Fingerprint { get; set; } = fingerprint;
        internal string ModelId { get; set; } = modelId;
        internal string WireModel { get; } = wireModel;
        internal List<RefusedFieldKind> OrderedFields { get; } = [];
        internal HashSet<RefusedFieldKind> FieldSet { get; } = [];
    }

    private readonly object gate = new();
    private readonly Dictionary<Key, Entry> entries = new();

    public IReadOnlySet<RefusedFieldKind> GetDropped(string fingerprint, string wireModel)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(new Key(fingerprint, wireModel), out var entry) || entry.FieldSet.Count == 0)
                return EmptySet;
            return new HashSet<RefusedFieldKind>(entry.FieldSet);
        }
    }

    public void Record(
        string route,
        string fingerprint,
        string modelId,
        string wireModel,
        IEnumerable<RefusedFieldKind> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        lock (gate)
        {
            var key = new Key(fingerprint, wireModel);
            if (!entries.TryGetValue(key, out var entry))
                entries[key] = entry = new Entry(route, fingerprint, modelId, wireModel);
            else if (!string.IsNullOrEmpty(modelId))
                entry.ModelId = modelId;

            foreach (var field in fields)
            {
                if (entry.FieldSet.Add(field))
                    entry.OrderedFields.Add(field);
            }
        }
    }

    public void ForgetRoute(string route)
    {
        lock (gate)
        {
            foreach (var key in entries.Where(kv => string.Equals(kv.Value.Route, route, StringComparison.Ordinal)).Select(kv => kv.Key).ToArray())
                entries.Remove(key);
        }
    }

    public int ForgetFingerprint(string fingerprint)
    {
        lock (gate)
        {
            var victims = entries.Keys.Where(k => string.Equals(k.Fingerprint, fingerprint, StringComparison.Ordinal)).ToArray();
            foreach (var key in victims) entries.Remove(key);
            return victims.Length;
        }
    }

    public bool ForgetEntry(string fingerprint, string wireModel)
    {
        lock (gate)
            return entries.Remove(new Key(fingerprint, wireModel));
    }

    public void Clear()
    {
        lock (gate) entries.Clear();
    }

    /// <summary>
    /// Removes the solidified <paramref name="solidifiedWireModel"/> entry and re-keys any other
    /// sibling model entries on the same route from <paramref name="oldFingerprint"/> to <paramref name="newFingerprint"/>.
    /// </summary>
    public void RebindRouteAfterSolidify(string route, string oldFingerprint, string newFingerprint, string solidifiedWireModel)
    {
        lock (gate)
        {
            entries.Remove(new Key(oldFingerprint, solidifiedWireModel));
            if (string.Equals(oldFingerprint, newFingerprint, StringComparison.Ordinal)) return;

            var siblings = entries
                .Where(kv => string.Equals(kv.Value.Route, route, StringComparison.Ordinal) &&
                             string.Equals(kv.Key.Fingerprint, oldFingerprint, StringComparison.Ordinal))
                .ToArray();

            foreach (var (oldKey, entry) in siblings)
            {
                entries.Remove(oldKey);
                entry.Fingerprint = newFingerprint;
                entries[new Key(newFingerprint, entry.WireModel)] = entry;
            }
        }
    }

    public IReadOnlyList<RefusedFieldRecord> SnapshotForRoute(string route, string fingerprint)
    {
        lock (gate)
        {
            return entries.Values
                .Where(e => string.Equals(e.Route, route, StringComparison.Ordinal) &&
                            string.Equals(e.Fingerprint, fingerprint, StringComparison.Ordinal) &&
                            e.OrderedFields.Count > 0)
                .OrderBy(e => e.ModelId, StringComparer.Ordinal)
                .ThenBy(e => e.WireModel, StringComparer.Ordinal)
                .Select(e => new RefusedFieldRecord(e.Route, e.Fingerprint, e.ModelId, e.WireModel, e.OrderedFields.ToArray()))
                .ToArray();
        }
    }

    private static readonly IReadOnlySet<RefusedFieldKind> EmptySet = new HashSet<RefusedFieldKind>();
}
