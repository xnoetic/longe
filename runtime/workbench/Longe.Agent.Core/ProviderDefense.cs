using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent.Core;

// #227, R-8, R-9, R-13, D-70, D-78, D-88.
// Pure provider/turn defense micro-modules shared by desktop Longe.Agent (M2) and server Longe.Worker (M10).
// Worker R-8: rejection matching returns booleans only — never raw upstream error text or URLs.

public static class CacheControlFallback
{
    public const int MaxErrorBodyBytes = 4096;

    /// <summary>
    /// R-8 safe boolean detector for HTTP 400 / 422 cache_control rejection responses.
    /// Never returns or echoes the upstream error body or endpoint URL.
    /// </summary>
    public static bool IsCacheControlRejection(int statusCode, ReadOnlySpan<byte> utf8Body)
    {
        if (statusCode is not (400 or 422) || utf8Body.IsEmpty)
            return false;
        if (utf8Body.Length > MaxErrorBodyBytes) return false;
        return RejectsBreakpoint(Encoding.UTF8.GetString(utf8Body), false, false);
    }

    public static bool IsCacheControlRejection(int statusCode, string? responseBody) =>
        statusCode is 400 or 422 && RejectsBreakpoint(responseBody, false, false);

    public static bool IsCacheControlSseErrorEvent(string? eventType, string? dataJson) =>
        RejectsBreakpoint(dataJson, true, string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase));

    // Inspect the error envelope, never an echo of the request, tool schema,
    // generated choice or partial reasoning. Count UTF-8 bytes, not UTF-16 code units.
    private static bool RejectsBreakpoint(string? text, bool stream, bool eventIsError)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxErrorBodyBytes ||
            Encoding.UTF8.GetByteCount(text) > MaxErrorBodyBytes) return false;
        var trimmed = text.AsSpan().TrimStart();
        if (!stream && trimmed[0] is not ('{' or '['))
            return MatchesCacheControlRejectionText(text);
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Any(p => p.Name is "choices" or "delta" or "content" or "usage" or
                    "tool_calls" or "reasoning" or "reasoning_content" or "completion")) return false;
            if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                return Diagnostic(error);
            if (stream && !eventIsError && (!root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String || type.GetString() != "error")) return false;
            return Diagnostic(root);
        }
        catch (JsonException) { return false; }

        static bool Diagnostic(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String)
                return MatchesCacheControlRejectionText(value.GetString()!);
            if (value.ValueKind == JsonValueKind.Array)
                return value.EnumerateArray().Any(Diagnostic);
            if (value.ValueKind != JsonValueKind.Object) return false;
            if (value.TryGetProperty("detail", out var detail) && Diagnostic(detail)) return true;
            var fields = new StringBuilder();
            foreach (var p in value.EnumerateObject())
            {
                if (p.Name is "param" or "field" or "code" or "msg" or "message" && p.Value.ValueKind == JsonValueKind.String)
                    fields.Append(' ').Append(p.Value.GetString());
                if (p.Name == "loc" && p.Value.ValueKind == JsonValueKind.Array)
                    foreach (var key in p.Value.EnumerateArray())
                        if (key.ValueKind == JsonValueKind.String) fields.Append(' ').Append(key.GetString());
            }
            return MatchesCacheControlRejectionText(fields.ToString());
        }
    }

    /// <summary>Only remove wire breakpoints, never user-supplied tool arguments or a schema property.</summary>
    public static JsonNode? StripCacheControl(JsonNode? node)
    {
        static void StripBlocks(JsonNode? blocks)
        {
            if (blocks is JsonArray array)
                foreach (var block in array.OfType<JsonObject>()) block.Remove("cache_control");
        }
        if (node is JsonObject request)
        {
            request.Remove("cache_control");
            StripBlocks(request["system"]);
            if (request["messages"] is JsonArray messages)
                foreach (var message in messages.OfType<JsonObject>()) StripBlocks(message["content"]);
            StripBlocks(request["tools"]);
        }
        return node;
    }

    public static byte[] StripCacheControlUtf8(ReadOnlySpan<byte> jsonBytes)
    {
        var parsed = JsonNode.Parse(jsonBytes);
        StripCacheControl(parsed);
        return Encoding.UTF8.GetBytes(parsed!.ToJsonString());
    }

    private static bool MatchesCacheControlRejectionText(string text)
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
}

/// <summary>
/// Thread-safe in-process rejection memory keyed by `(scopeFingerprint, wireModel)`.
/// Desktop passes `(profile.Fingerprint, wireModel)` and invalidates on config change / `Forget(route)`.
/// Worker passes `(endpointOriginAndPath, modelName)`.
/// </summary>
public sealed class CacheControlRejectionCache
{
    private readonly Lock gate = new();
    private readonly HashSet<(string ScopeKey, string WireModel)> rejected = [];

    public bool IsRejected(string scopeKey, string wireModel)
    {
        lock (gate) return rejected.Contains((scopeKey, wireModel));
    }

    public void MarkRejected(string scopeKey, string wireModel)
    {
        if (string.IsNullOrEmpty(scopeKey) || string.IsNullOrEmpty(wireModel)) return;
        lock (gate) rejected.Add((scopeKey, wireModel));
    }

    public int InvalidateScope(string scopeKey)
    {
        lock (gate) return rejected.RemoveWhere(entry => string.Equals(entry.ScopeKey, scopeKey, StringComparison.Ordinal));
    }

    public void Clear()
    {
        lock (gate) rejected.Clear();
    }
}

/// <summary>
/// #227: Explicit turn tool catalog physical trimming gate.
/// Always returns a brand-new list copy; never mutates the shared catalog instance.
/// </summary>
public static class TurnToolGate
{
    public static IReadOnlyList<T> FilterCatalog<T>(
        IReadOnlyList<T> catalog,
        Func<T, string> nameSelector,
        IReadOnlySet<string>? allowedToolNames = null,
        IReadOnlySet<string>? deniedToolNames = null,
        IReadOnlySet<string>? discoveryToolNames = null,
        bool stripDiscoveryWhenRestricted = true)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(nameSelector);

        var isRestricted = allowedToolNames is not null || (deniedToolNames is { Count: > 0 });
        var result = new List<T>(catalog.Count);
        foreach (var item in catalog)
        {
            var name = nameSelector(item);
            if (string.IsNullOrWhiteSpace(name) || name != name.Trim()) continue;
            if (TurnSkillGate.IsForbiddenSkillLoaderTool(name)) continue;
            if (allowedToolNames is not null && !allowedToolNames.Contains(name, StringComparer.Ordinal)) continue;
            if (deniedToolNames is not null && deniedToolNames.Contains(name)) continue;
            if (stripDiscoveryWhenRestricted && isRestricted && discoveryToolNames is not null && discoveryToolNames.Contains(name))
                continue;
            result.Add(item);
        }
        return result.ToArray();
    }

    public static string[] FilterToolNames(
        IReadOnlyList<string> toolNames,
        IReadOnlySet<string>? allowedToolNames = null,
        IReadOnlySet<string>? deniedToolNames = null,
        IReadOnlySet<string>? discoveryToolNames = null) =>
        [.. FilterCatalog(toolNames, static n => n, allowedToolNames, deniedToolNames, discoveryToolNames)];

    public static bool IsAllowed(IReadOnlyList<string> offeredTools, string toolName)
    {
        ArgumentNullException.ThrowIfNull(offeredTools);
        if (string.IsNullOrWhiteSpace(toolName) || toolName != toolName.Trim() || TurnSkillGate.IsForbiddenSkillLoaderTool(toolName))
            return false;
        for (int i = 0; i < offeredTools.Count; i++)
        {
            if (string.Equals(offeredTools[i], toolName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

/// <summary>
/// #227, R-13, D-70, D-78, D-88: Enforces that unselected, disabled, or cleared skills never enter
/// turn prompts or catalog indexes, restricted modes never expose unauthorized skill file paths,
/// and NO model-callable `load_skill` / `Skill` tool ever exists in Longe.
/// </summary>
public static class TurnSkillGate
{
    public static readonly IReadOnlySet<string> ForbiddenSkillLoaderTools =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "load_skill",
            "loadSkill",
            "skill",
            "use_skill",
            "read_skill",
            "get_skill"
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsForbiddenSkillLoaderTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && ForbiddenSkillLoaderTools.Contains(toolName.Trim());

    public static bool ContainsForbiddenSkillLoader(IEnumerable<string> offeredTools) =>
        offeredTools.Any(IsForbiddenSkillLoaderTool);

    public static string[] StripForbiddenSkillLoaderTools(IReadOnlyList<string> offeredTools)
    {
        ArgumentNullException.ThrowIfNull(offeredTools);
        return offeredTools.Where(name => !IsForbiddenSkillLoaderTool(name)).ToArray();
    }

    public static void AssertNoSkillLoaderTools(IEnumerable<string> offeredTools)
    {
        ArgumentNullException.ThrowIfNull(offeredTools);
        foreach (var name in offeredTools)
        {
            if (IsForbiddenSkillLoaderTool(name))
                throw new InvalidOperationException($"Skill loader tool '{name}' is forbidden by R-13/D-70/D-78/D-88.");
        }
    }

    public static IReadOnlyList<T> FilterSkills<T>(
        IReadOnlyList<T> catalog,
        Func<T, string> idSelector,
        Func<T, bool> isEnabledSelector,
        IReadOnlySet<string>? selectedIds,
        IReadOnlySet<string>? alwaysOnIds = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(idSelector);
        ArgumentNullException.ThrowIfNull(isEnabledSelector);

        var result = new List<T>();
        foreach (var skill in catalog)
        {
            if (!isEnabledSelector(skill)) continue;
            var id = idSelector(skill);
            if (string.IsNullOrEmpty(id)) continue;
            var isAlwaysOn = alwaysOnIds is not null && alwaysOnIds.Contains(id, StringComparer.Ordinal);
            var isSelected = selectedIds is not null && selectedIds.Contains(id, StringComparer.Ordinal);
            if (isAlwaysOn || isSelected)
                result.Add(skill);
        }
        return result.ToArray();
    }

    public static bool ShouldExposeSkillFilePaths(bool restrictedMode) => !restrictedMode;
}
