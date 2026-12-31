using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent.Core;

// #227, #282, R-8, R-9, R-13, D-70, D-78, D-88.
// Pure provider/turn defense micro-modules shared by desktop Longe.Agent (M2) and server Longe.Worker (M10).
// Worker R-8: rejection matching returns booleans only — never raw upstream error text or URLs.
// #282: CacheControlFallback and CacheControlRejectionCache delegate to the unified closed-vocabulary
// RefusedFieldFallback / RefusedFieldMemory engine so cache_control is a first-class vocabulary item.

public static class CacheControlFallback
{
    public const int MaxErrorBodyBytes = RefusedFieldFallback.MaxErrorBodyBytes;

    /// <summary>
    /// R-8 safe boolean detector for HTTP 400 / 422 cache_control rejection responses.
    /// Never returns or echoes the upstream error body or endpoint URL.
    /// </summary>
    public static bool IsCacheControlRejection(int statusCode, ReadOnlySpan<byte> utf8Body)
    {
        if (statusCode is not (400 or 422) || utf8Body.IsEmpty || utf8Body.Length > MaxErrorBodyBytes)
            return false;
        return RefusedFieldFallback.DetectUnsupportedFields(statusCode, utf8Body)
            .Contains(RefusedFieldKind.CacheControl);
    }

    public static bool IsCacheControlRejection(int statusCode, string? responseBody)
    {
        if (statusCode is not (400 or 422) || string.IsNullOrWhiteSpace(responseBody) ||
            responseBody.Length > MaxErrorBodyBytes || Encoding.UTF8.GetByteCount(responseBody) > MaxErrorBodyBytes)
            return false;
        return RefusedFieldFallback.DetectUnsupportedFields(statusCode, responseBody)
            .Contains(RefusedFieldKind.CacheControl);
    }

    public static bool IsCacheControlSseErrorEvent(string? eventType, string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson) ||
            dataJson.Length > MaxErrorBodyBytes || Encoding.UTF8.GetByteCount(dataJson) > MaxErrorBodyBytes)
            return false;
        return RefusedFieldFallback.DetectSseErrorFields(eventType, dataJson)
            .Contains(RefusedFieldKind.CacheControl);
    }

    /// <summary>Only remove wire breakpoints, never user-supplied tool arguments or a schema property.</summary>
    public static JsonNode? StripCacheControl(JsonNode? node)
    {
        if (node is JsonObject request)
            RefusedFieldFallback.StripCacheControl(request);
        return node;
    }

    public static byte[] StripCacheControlUtf8(ReadOnlySpan<byte> jsonBytes)
    {
        var parsed = JsonNode.Parse(jsonBytes);
        StripCacheControl(parsed);
        return Encoding.UTF8.GetBytes(parsed!.ToJsonString());
    }
}

/// <summary>
/// Thread-safe in-process rejection memory keyed by `(scopeFingerprint, wireModel)`,
/// backed by the unified <see cref="RefusedFieldMemory"/> (#282, #227).
/// Desktop passes `(profile.Fingerprint, wireModel)` and invalidates on config change / `Forget(route)`.
/// Worker passes `(endpointOriginAndPath, modelName)`.
/// </summary>
public sealed class CacheControlRejectionCache
{
    private readonly RefusedFieldMemory memory = new();

    public bool IsRejected(string scopeKey, string wireModel) =>
        memory.GetDropped(scopeKey, scopeKey, wireModel).Contains(RefusedFieldKind.CacheControl);

    public void MarkRejected(string scopeKey, string wireModel)
    {
        if (string.IsNullOrEmpty(scopeKey) || string.IsNullOrEmpty(wireModel)) return;
        memory.Record(scopeKey, scopeKey, wireModel, wireModel, [RefusedFieldKind.CacheControl]);
    }

    public int InvalidateScope(string scopeKey) => memory.ForgetFingerprint(scopeKey);

    public void Clear() => memory.Clear();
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
