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
        var slice = utf8Body.Length > MaxErrorBodyBytes ? utf8Body[..MaxErrorBodyBytes] : utf8Body;
        var text = Encoding.UTF8.GetString(slice);
        return MatchesCacheControlRejectionText(text);
    }

    public static bool IsCacheControlRejection(int statusCode, string? responseBody)
    {
        if (statusCode is not (400 or 422) || string.IsNullOrEmpty(responseBody))
            return false;
        var capped = responseBody.Length > MaxErrorBodyBytes ? responseBody[..MaxErrorBodyBytes] : responseBody;
        return MatchesCacheControlRejectionText(capped);
    }

    /// <summary>
    /// R-9 safe boolean detector for an SSE first-event error packet rejecting cache_control.
    /// Callers MUST check `!emitted` before retrying.
    /// </summary>
    public static bool IsCacheControlSseErrorEvent(string? eventType, string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson)) return false;
        var capped = dataJson.Length > MaxErrorBodyBytes ? dataJson[..MaxErrorBodyBytes] : dataJson;
        if (!string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase))
        {
            // OpenAI-compatible SSE streams may emit error JSON without `event: error`.
            if (!capped.Contains("\"error\"", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(capped, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var isError = string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase) ||
                          (root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String &&
                           string.Equals(t.GetString(), "error", StringComparison.OrdinalIgnoreCase)) ||
                          (root.TryGetProperty("error", out var e) && e.ValueKind != JsonValueKind.Null && e.ValueKind != JsonValueKind.Undefined);
            if (!isError) return false;
            return MatchesCacheControlRejectionText(capped);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Recursively strips every `cache_control` property from a JSON request body in place.</summary>
    public static JsonNode? StripCacheControl(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("cache_control");
            foreach (var prop in obj)
                StripCacheControl(prop.Value);
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                StripCacheControl(item);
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
            if (string.IsNullOrEmpty(name)) continue;
            if (TurnSkillGate.IsForbiddenSkillLoaderTool(name)) continue;
            if (allowedToolNames is not null && !allowedToolNames.Contains(name)) continue;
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
        if (string.IsNullOrEmpty(toolName) || TurnSkillGate.IsForbiddenSkillLoaderTool(toolName))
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
        };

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
            var isAlwaysOn = alwaysOnIds is not null && alwaysOnIds.Contains(id);
            var isSelected = selectedIds is not null && selectedIds.Contains(id);
            if (isAlwaysOn || isSelected)
                result.Add(skill);
        }
        return result.ToArray();
    }

    public static bool ShouldExposeSkillFilePaths(bool restrictedMode) => !restrictedMode;
}
