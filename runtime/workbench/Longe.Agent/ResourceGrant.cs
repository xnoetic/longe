using System.Text.Json.Nodes;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// M6 #136, D-64 third point, D-68, D-71 seventh point, D-105;
// M15 #336 (M15-4 optional search + Unicode code point ranged readItem on longe.resource.read@1).
// App-agnostic external read-only resource tool contracts, formal policy decisions
// mirrored 1-to-1 by Formal.ResourceGrant, and session single-resource grant state.

public sealed record ExternalResourceProvider(
    string AppKey,
    string AppIdentity,
    string AppName,
    string Publisher,
    long AppGeneration,
    string ProviderDigest,
    string InterfaceId,
    string StatusCode,
    bool Usable,
    bool ProviderUp,
    bool HasWorker = false,
    bool IsBundled = false,
    bool SupportsSearch = false,
    bool SupportsRange = false,
    bool DefaultReadEnabled = false);

public sealed record ExternalResourceContainer(
    string Id,
    string Name,
    int ItemCount,
    string UpdatedAt,
    string? Sensitivity = null);

public sealed record ExternalResourceRange(
    int Start,
    int End);

public sealed record ExternalResourceItem(
    string Id,
    string Title,
    string UpdatedAt,
    string Digest,
    string? Body = null,
    string? Excerpt = null,
    bool Truncated = false,
    string? ContentDigest = null);

public sealed record ExternalResourceListResult(
    ExternalResourceContainer? Container,
    ExternalResourceItem[] Items,
    string? Sensitivity = null);

public sealed record ExternalResourceReadResult(
    ExternalResourceContainer? Container,
    ExternalResourceItem[] Items,
    string Digest,
    string? Sensitivity = null);

public sealed record ExternalResourceItemResult(
    ExternalResourceContainer? Container,
    ExternalResourceItem? Item,
    string Digest,
    ExternalResourceRange? Range = null,
    int? TotalLength = null,
    int? NextStart = null,
    string? Sensitivity = null);

public sealed record ExternalResourceSearchHit(
    string ItemId,
    string ItemTitle,
    int Start,
    int End,
    string Snippet,
    string Digest);

public sealed record ExternalResourceSearchResult(
    ExternalResourceContainer? Container,
    ExternalResourceSearchHit[] Hits,
    string? NextCursor = null,
    string? Sensitivity = null);

public interface IExternalResourceBridge
{
    long? AskConsent(string readerIdentity) => null;
    IReadOnlyList<ExternalResourceProvider> ListProviders();
    Task<ExternalResourceContainer[]> ListContainersAsync(
        string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token);
    Task<ExternalResourceListResult> ListItemsAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token);
    Task<ExternalResourceReadResult> ReadContainerAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token);
    Task<ExternalResourceItemResult> ReadItemAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token);
    Task<ExternalResourceItemResult> ReadItemAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, int? start, int? end,
        Func<bool>? stillAllowed, CancellationToken token) =>
        start is null && end is null
            ? ReadItemAsync(providerKey, expectedGeneration, containerId, itemId, stillAllowed, token)
            : throw new DeskError("INTERFACE_NOT_DECLARED");
    Task<ExternalResourceSearchResult> SearchAsync(
        string providerKey, long expectedGeneration, string containerId, string query, string? cursor,
        Func<bool>? stillAllowed, CancellationToken token) =>
        throw new DeskError("INTERFACE_NOT_DECLARED");
    IReadOnlyList<ExternalResourceProvider> ListWriteProviders() => [];
    Task<ExternalResourceWriteProposeResult> ProposeWriteAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
        string expectedDigest, string title, string proposedDigest, int proposedBytes,
        Func<bool>? stillAllowed, CancellationToken token) =>
        throw new DeskError("WIRING_MISSING");
    Task<ExternalResourceWriteApplyResult> ApplyWriteAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, string mode,
        string expectedDigest, string proposedDigest, string receiptId, string title, string body,
        Func<bool>? stillAllowed, CancellationToken token) =>
        throw new DeskError("WIRING_MISSING");
    Task<ExternalManuscriptTypesetResult> TypesetManuscriptAsync(
        string manuscriptId, bool agentHasWriteGrant, int agentTurnCount, Func<bool>? stillAllowed, CancellationToken token) =>
        throw new DeskError("WIRING_MISSING");
    bool IsBundledDefaultReadEnabled(string appIdentity) => true;
    bool IsContainerBlocked(string appIdentity, string containerId) => false;
    // R-67. Independent of content edits: advancing this invalidates in-flight policy decisions.
    long AgentReadRevision(string appIdentity) => 0;
    void RecordAppTouch(string appIdentity, string interfaceId, string? containerId = null) { }
}

internal enum ResourceReadVerdict
{
    AllowConsume,
    DenyWrite,
    DenyCrossResource,
    DenyCrossExecutor,
    DenyBinding,
    DenyState
}

internal enum ResourceReadOp
{
    ReadContainer,
    ReadItem,
    Search,
    WriteAttempt
}

internal enum ResourceRangeVerdict
{
    Valid,
    InvalidNegative,
    InvalidOrder,
    InvalidPastEnd,
    InvalidSurrogateSplit
}

internal enum ResourceChunkMergeVerdict
{
    AllowConcat,
    ResetOnDigestChange,
    DenyInvalidRange
}

internal enum ResourceProbeOutcome
{
    Allow,
    Missing,
    ProviderStopped,
    DenyWrite,
    DenyCapability
}

/// <summary>R-3..R-8 / #62 / #136 / #336. Pure decision rules replayed against formal/Formal/ResourceGrant.lean.</summary>
internal static class ResourceGrantPolicy
{
    internal const string InterfaceId = "longe.resource.read@1";
    internal const string ToolName = "read_resource";
    internal const string SearchToolName = "search_resource";
    internal const string ReadItemToolName = "read_resource_item";
    internal const string ReadAction = "read";
    internal const string ToolVersion = "1.0.0";
    internal const int MaxSearchHits = 20;

    internal static bool IsReadTool(string? toolName) =>
        toolName is ToolName or SearchToolName or ReadItemToolName;

    internal static bool BindingsMatch(
        bool sameSession, bool sameAppIdentity, bool sameAppGeneration, bool sameResourceId,
        bool isReadAction, bool sameExecutor, bool wiringUsable, bool snapshotValid) =>
        sameSession && sameAppIdentity && sameAppGeneration && sameResourceId &&
        isReadAction && sameExecutor && wiringUsable && snapshotValid;

    internal static ResourceReadVerdict AuthorizeRead(
        GrantState state, bool bindingsOk, bool isReadAction, bool sameResourceId, bool sameExecutor)
    {
        if (!isReadAction) return ResourceReadVerdict.DenyWrite;
        if (!sameResourceId) return ResourceReadVerdict.DenyCrossResource;
        if (!sameExecutor) return ResourceReadVerdict.DenyCrossExecutor;
        if (!bindingsOk) return ResourceReadVerdict.DenyBinding;
        return state == GrantState.Approved ? ResourceReadVerdict.AllowConsume : ResourceReadVerdict.DenyState;
    }

    internal static bool DeliverResult(
        bool revoked, bool wiringUsable, bool sameSession, bool sameAppIdentity,
        bool sameAppGeneration, bool sameResourceId) =>
        !revoked && wiringUsable && sameSession && sameAppIdentity && sameAppGeneration && sameResourceId;

    internal static bool ExposeContainer(
        bool granted, bool sameResourceId, bool revoked, bool sameAppGeneration) =>
        granted && sameResourceId && !revoked && sameAppGeneration;

    // ---- M15 #336 (Formal.ResourceGrant 1:1 mappings) ----

    internal static ResourceRangeVerdict CheckRange(
        bool startNonNeg, bool endGeStart, bool startWithinTotal, bool boundarySafe)
    {
        if (!startNonNeg) return ResourceRangeVerdict.InvalidNegative;
        if (!endGeStart) return ResourceRangeVerdict.InvalidOrder;
        if (!startWithinTotal) return ResourceRangeVerdict.InvalidPastEnd;
        if (!boundarySafe) return ResourceRangeVerdict.InvalidSurrogateSplit;
        return ResourceRangeVerdict.Valid;
    }

    internal static ResourceChunkMergeVerdict MergeChunk(
        bool rangeOk, bool contiguous, bool sameWholeDigest)
    {
        if (!rangeOk) return ResourceChunkMergeVerdict.DenyInvalidRange;
        if (!sameWholeDigest) return ResourceChunkMergeVerdict.ResetOnDigestChange;
        if (!contiguous) return ResourceChunkMergeVerdict.DenyInvalidRange;
        return ResourceChunkMergeVerdict.AllowConcat;
    }

    internal static ResourceProbeOutcome AuthorizeOp(
        ResourceReadOp op, bool grantActive, bool wiringConfirmed, bool sameContainer, bool sameExecutor,
        bool capSupported, bool providerUp, bool remoteVisible)
    {
        if (op == ResourceReadOp.WriteAttempt) return ResourceProbeOutcome.DenyWrite;
        if (!(grantActive && wiringConfirmed && sameContainer && sameExecutor)) return ResourceProbeOutcome.Missing;
        if (!capSupported) return ResourceProbeOutcome.DenyCapability;
        if (!providerUp) return ResourceProbeOutcome.ProviderStopped;
        if (!remoteVisible) return ResourceProbeOutcome.Missing;
        return ResourceProbeOutcome.Allow;
    }

    internal static bool ExposeTool(
        bool grantActive, bool wiringConfirmed, bool sameExecutor, bool capDeclared) =>
        grantActive && wiringConfirmed && sameExecutor && capDeclared;

    internal static bool DeliverEgress(
        bool revoked, bool wiringConfirmed, bool sameSession, bool sameAppIdentity, bool sameAppGeneration,
        bool sameResourceId, bool egressAllowed, bool hostPointerOnly) =>
        !revoked && wiringConfirmed && sameSession && sameAppIdentity &&
        sameAppGeneration && sameResourceId && egressAllowed && hostPointerOnly;

    internal static int ClampSearchLimit(int requested) =>
        Math.Clamp(requested, 0, MaxSearchHits);

    // ---- D-130 / Workbench R-67 / Host R-98 (Formal.ResourceGrant 1:1 mappings) ----

    internal static bool ExposeBundledRead(
        bool isBundled, bool wiringConfirmed, bool modeIsDefault,
        bool isLongeExecutor, bool notIncognito, bool dialogueSupportsTools) =>
        isBundled && wiringConfirmed && modeIsDefault && isLongeExecutor && notIncognito && dialogueSupportsTools;

    internal static bool VisibleBundledContainer(
        bool containerBlocked, bool isSecret, bool modelAllowsSecret) =>
        !containerBlocked && (!isSecret || modelAllowsSecret);

    internal static ResourceProbeOutcome AuthorizeBundledOp(
        ResourceReadOp op, bool isBundled, bool wiringConfirmed, bool modeIsDefault, bool containerBlocked,
        bool isLongeExecutor, bool notIncognito, bool capSupported, bool providerUp)
    {
        if (op == ResourceReadOp.WriteAttempt) return ResourceProbeOutcome.DenyWrite;
        if (!(isBundled && wiringConfirmed && modeIsDefault && !containerBlocked && isLongeExecutor && notIncognito))
            return ResourceProbeOutcome.Missing;
        if (!capSupported) return ResourceProbeOutcome.DenyCapability;
        if (!providerUp) return ResourceProbeOutcome.ProviderStopped;
        return ResourceProbeOutcome.Allow;
    }

    internal static bool DeliverBundledEgress(
        bool wiringConfirmed, bool modeStillDefault, bool containerBlocked, bool sameSession,
        bool sameAppIdentity, bool sameAppGeneration, bool egressAllowed, bool hostPointerOnly) =>
        wiringConfirmed && modeStillDefault && !containerBlocked && sameSession &&
        sameAppIdentity && sameAppGeneration && egressAllowed && hostPointerOnly;

    /// <summary>M15-7 / #336. Public -> Public, Confidential (受限) -> Confidential,
    /// missing or unrecognized -> Secret (fail-closed).</summary>
    internal static SensitivityLevel ParseSensitivityFailClosed(string? rawTag) =>
        SensitivityPolicy.TryParseTag(rawTag) ?? SensitivityLevel.Secret;

    /// <summary>M15 #332, Shiye T-11 / R-8. Deterministic priority when multiple <c>longe.resource.read@1</c>
    /// providers coexist (e.g. bundled new Shiye and legacy external Shiye). Never depends on startup or wiring order:
    /// bundled <c>ai.longe.biji</c> first, then other bundled providers, then external <c>ai.longe.biji</c> / legacy <c>ai.longe.shiye</c>,
    /// then other external providers, tie-broken by ordinal <c>AppIdentity</c>.</summary>
    internal static int CompareProviders(ExternalResourceProvider a, ExternalResourceProvider b)
    {
        static int Rank(ExternalResourceProvider p)
        {
            var pkg = p.AppIdentity.Split('@')[0];
            if (p.IsBundled && pkg == "ai.longe.biji") return 0;
            if (p.IsBundled) return 1;
            if (pkg is "ai.longe.biji" or "ai.longe.shiye") return 2;
            return 3;
        }
        var cmp = Rank(a).CompareTo(Rank(b));
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.AppIdentity, b.AppIdentity);
    }

    internal static ExternalResourceProvider? SelectPreferredNoteProvider(IReadOnlyList<ExternalResourceProvider> providers)
    {
        if (providers.Count == 0) return null;
        ExternalResourceProvider? best = null;
        foreach (var p in providers)
            if (best == null || CompareProviders(p, best) < 0) best = p;
        return best;
    }
}

/// <summary>#63 / D-71 seventh point. Frozen read-only external tool capability bound to one turn snapshot.</summary>
internal sealed record ExternalToolCapability(
    string ToolId,
    string InterfaceId,
    string AppIdentity,
    string AppName,
    long AppGeneration,
    string ResourceId,
    string ResourceLabel,
    string Action,
    string Executor,
    string ProviderDigest,
    string GrantId,
    CapabilityAvailability Availability,
    VerificationStatus Verification);

/// <summary>#62 / #136. Journal-recorded metadata for a single-resource grant (never contains note bodies).</summary>
internal sealed record ResourceGrantMeta(
    string GrantId,
    string AppKey,
    string AppIdentity,
    string AppName,
    string AppPublisher,
    long AppGeneration,
    string ProviderDigest,
    string InterfaceId,
    string ResourceId,
    string ResourceLabel,
    string Action,
    string Executor,
    string Revision,
    string SnapshotId,
    DateTimeOffset Until,
    string State);

internal sealed record ResourceProvidersInput(string Session);
internal sealed record ResourceContainersInput(string Session, string ProviderKey, string? Stamp = null);
internal sealed record ResourceGrantInput(string Session, string ProviderKey, string ResourceId, string ResourceLabel = "", string? Executor = null, string? Choice = null);
internal sealed record ResourceRevokeInput(string Session, string? GrantId = null);
internal sealed record ResourceStatusInput(string Session);

internal sealed record ReadResourceArgs(string ResourceId, string? Action = null, string? BookId = null, string? ContainerId = null)
{
    internal string EffectiveResourceId => !string.IsNullOrEmpty(ResourceId) ? ResourceId :
        !string.IsNullOrEmpty(BookId) ? BookId : ContainerId ?? "";
    internal string EffectiveAction => string.IsNullOrWhiteSpace(Action) ? ResourceGrantPolicy.ReadAction : Action.Trim();
}

internal sealed record SearchResourceArgs(string ResourceId, string Query, string? Cursor = null);
internal sealed record ReadResourceItemArgs(string ResourceId, string ItemId, int? Start = null, int? End = null, string? ExpectedDigest = null);

public static class ResourceGrantTools
{
    public const int MaxQueryCodePoints = 256;
    public const int MaxCursorLength = 128;

    // Safe opaque resource identifier check (accepts bk_... / nt_... / hex / simple alnum-_ up to 80 chars).
    public static bool ValidResourceId(string? id) =>
        id is { Length: > 0 and <= 80 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>M15 #336, Host R-87. Assemble an authoritative citation pointer strictly from the Longe-verified
    /// provider identity, authorized container ID, validated item ID, and optional Unicode code point range
    /// [start, end). Never trusts any provider-supplied pointer string. A provider without a registered
    /// pointer kind gets none: a pointer nobody can parse or open is worse than no pointer.</summary>
    public static string? BuildCitationPointer(ReferenceRegistry registry,
        string appIdentity, string authorizedContainerId, string itemId, int? start = null, int? end = null)
    {
        var kind = registry.All.FirstOrDefault(spec =>
            spec.UsesResourceGrant && spec.Owner != null && spec.MatchesProvider(appIdentity));
        if (kind == null && (appIdentity ?? "").Split('@')[0] is "ai.longe.biji" or "ai.longe.shiye")
            registry.TryGet("note", out kind);
        return kind == null ? null : BuildPointer(kind.Kind, authorizedContainerId, itemId, start, end);
    }

    internal static string BuildPointer(string kind, string containerId, string itemId, int? start = null, int? end = null) =>
        start is >= 0 && end > start
            ? $"longe://{kind}/{containerId}/{itemId}:{start.Value}-{end.Value}"
            : $"longe://{kind}/{containerId}/{itemId}";

    private static bool HasControlChars(string text)
    {
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
    }

    private static int CountCodePoints(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            count++;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i++;
        }
        return count;
    }

    internal static JsonObject Schema() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = ResourceGrantPolicy.ToolName,
            ["description"] = "只读读取当前会话已授权的那一个外部资源容器（例如单本笔记本、单块白板或单个资料容器）。不能跨容器读取，不能写入，也不能转交给其他执行者。",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("resourceId"),
                ["properties"] = new JsonObject
                {
                    ["resourceId"] = new JsonObject { ["type"] = "string", ["description"] = "已授权容器的不透明稳定编号" },
                    ["action"] = new JsonObject
                    {
                        ["type"] = "string", ["enum"] = new JsonArray("read"), ["description"] = "仅允许 read（只读）"
                    }
                }
            }
        }
    };

    internal static JsonObject SearchSchema() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = ResourceGrantPolicy.SearchToolName,
            ["description"] = "在当前会话已授权的单一外部资源容器内按词搜索（每次最多返回 20 条命中及由 Longe 生成的出处指针，可用 cursor 续取）。不跨到未授权容器。",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("resourceId", "query"),
                ["properties"] = new JsonObject
                {
                    ["resourceId"] = new JsonObject { ["type"] = "string", ["description"] = "已授权容器的不透明稳定编号" },
                    ["query"] = new JsonObject { ["type"] = "string", ["description"] = "要搜索的关键词（1 至 256 个字符）" },
                    ["cursor"] = new JsonObject { ["type"] = "string", ["description"] = "可选，上一次搜索返回的 nextCursor，用于续取后续命中" }
                }
            }
        }
    };

    internal static JsonObject ReadItemSchema() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = ResourceGrantPolicy.ReadItemToolName,
            ["description"] = "按 Unicode 码点左闭右开范围 [start, end) 分段只读读取已授权容器内的单条内容（如一卷书或一篇长笔记）。答复带实际范围、总码点数、下一段起点 nextStart、整条内容摘要 digest 与由 Longe 生成的出处指针；若续读期间整条摘要变化须从 start=0 重读，不得拼接两版。",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("resourceId", "itemId"),
                ["properties"] = new JsonObject
                {
                    ["resourceId"] = new JsonObject { ["type"] = "string", ["description"] = "已授权容器的不透明稳定编号" },
                    ["itemId"] = new JsonObject { ["type"] = "string", ["description"] = "条目的不透明稳定编号（如笔记编号或卷号）" },
                    ["start"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "可选，起始 Unicode 码点位置（含），默认 0" },
                    ["end"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "可选，结束 Unicode 码点位置（不含），须满足 end >= start" },
                    ["expectedDigest"] = new JsonObject { ["type"] = "string", ["description"] = "可选，上一段返回的整条内容摘要；若内容已变则拒绝拼接并提示从头重读" }
                }
            }
        }
    };

    internal static bool TryParse(ToolCall call, out ReadResourceArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "参数须为 JSON 对象。";
                return false;
            }
            string? resourceId = null;
            string? action = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name is "resourceId" or "bookId" or "containerId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = $"{prop.Name} 须为字符串。"; return false; }
                    if (resourceId != null) { error = "资源编号字段重复。"; return false; }
                    resourceId = prop.Value.GetString();
                }
                else if (prop.Name == "action")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "action 须为字符串。"; return false; }
                    action = prop.Value.GetString();
                }
                else
                {
                    error = $"不支持的参数字段：{prop.Name}。";
                    return false;
                }
            }
            if (!ValidResourceId(resourceId))
            {
                error = "缺少或无效的 resourceId。";
                return false;
            }
            args = new ReadResourceArgs(resourceId!, action);
            return true;
        }
        catch (JsonException e)
        {
            error = e.Message;
            return false;
        }
    }

    internal static bool TryParseSearch(ToolCall call, out SearchResourceArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "参数须为 JSON 对象。";
                return false;
            }
            string? resourceId = null;
            string? query = null;
            string? cursor = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name is "resourceId" or "bookId" or "containerId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = $"{prop.Name} 须为字符串。"; return false; }
                    if (resourceId != null) { error = "资源编号字段重复。"; return false; }
                    resourceId = prop.Value.GetString();
                }
                else if (prop.Name == "query")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "query 须为字符串。"; return false; }
                    query = prop.Value.GetString();
                }
                else if (prop.Name == "cursor")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "cursor 须为字符串。"; return false; }
                    cursor = prop.Value.GetString();
                }
                else
                {
                    error = $"不支持的参数字段：{prop.Name}。";
                    return false;
                }
            }
            if (!ValidResourceId(resourceId)) { error = "缺少或无效的 resourceId。"; return false; }
            var trimmedQuery = query?.Trim() ?? "";
            if (trimmedQuery.Length == 0 || CountCodePoints(trimmedQuery) > MaxQueryCodePoints || HasControlChars(trimmedQuery))
            {
                error = "query 须为 1 至 256 字符且不含控制字符。";
                return false;
            }
            if (cursor != null)
            {
                cursor = cursor.Trim();
                if (cursor.Length == 0) cursor = null;
                else if (cursor.Length > MaxCursorLength || HasControlChars(cursor))
                {
                    error = "cursor 格式无效。";
                    return false;
                }
            }
            args = new SearchResourceArgs(resourceId!, trimmedQuery, cursor);
            return true;
        }
        catch (JsonException e)
        {
            error = e.Message;
            return false;
        }
    }

    internal static bool TryParseReadItem(ToolCall call, out ReadResourceItemArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "参数须为 JSON 对象。";
                return false;
            }
            string? resourceId = null;
            string? itemId = null;
            int? start = null;
            int? end = null;
            string? expectedDigest = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name is "resourceId" or "bookId" or "containerId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = $"{prop.Name} 须为字符串。"; return false; }
                    if (resourceId != null) { error = "资源编号字段重复。"; return false; }
                    resourceId = prop.Value.GetString();
                }
                else if (prop.Name == "itemId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "itemId 须为字符串。"; return false; }
                    itemId = prop.Value.GetString();
                }
                else if (prop.Name == "start")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var s))
                    {
                        error = "start 须为非负整数。";
                        return false;
                    }
                    start = s;
                }
                else if (prop.Name == "end")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var e))
                    {
                        error = "end 须为非负整数。";
                        return false;
                    }
                    end = e;
                }
                else if (prop.Name == "expectedDigest")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "expectedDigest 须为字符串。"; return false; }
                    expectedDigest = prop.Value.GetString()?.Trim();
                    if (string.IsNullOrEmpty(expectedDigest)) expectedDigest = null;
                }
                else
                {
                    error = $"不支持的参数字段：{prop.Name}。";
                    return false;
                }
            }
            if (!ValidResourceId(resourceId)) { error = "缺少或无效的 resourceId。"; return false; }
            if (!ValidResourceId(itemId)) { error = "缺少或无效的 itemId。"; return false; }
            var startVal = start ?? 0;
            var rv = ResourceGrantPolicy.CheckRange(
                startNonNeg: startVal >= 0 && (end == null || end.Value >= 0),
                endGeStart: end == null || end.Value >= startVal,
                startWithinTotal: true,
                boundarySafe: true);
            if (rv != ResourceRangeVerdict.Valid)
            {
                error = rv == ResourceRangeVerdict.InvalidNegative
                    ? "start 与 end 必须为非负整数。"
                    : "end 必须大于或等于 start。";
                return false;
            }
            args = new ReadResourceItemArgs(resourceId!, itemId!, start, end, expectedDigest);
            return true;
        }
        catch (JsonException e)
        {
            error = e.Message;
            return false;
        }
    }

    internal static string DescribeDenied(ResourceReadVerdict verdict) => verdict switch
    {
        ResourceReadVerdict.DenyWrite => "DENIED:WRITE_NOT_ALLOWED",
        ResourceReadVerdict.DenyCrossResource => "DENIED:CROSS_RESOURCE",
        ResourceReadVerdict.DenyCrossExecutor => "DENIED:EXECUTOR_MISMATCH",
        ResourceReadVerdict.DenyBinding => "STALE:BINDING_MISMATCH",
        ResourceReadVerdict.DenyState => "REVOKED:GRANT_UNAVAILABLE",
        _ => "DENIED"
    };

    internal static string DescribeChinese(ResourceReadVerdict verdict) => verdict switch
    {
        ResourceReadVerdict.DenyWrite => "已拒绝：外部只读资源工具不允许写入或修改原内容。",
        ResourceReadVerdict.DenyCrossResource => "已拒绝：没有该编号的读取授权，不能跨本读取。",
        ResourceReadVerdict.DenyCrossExecutor => "已拒绝：单本授权绑定原执行者，不能转交给其他执行者。",
        ResourceReadVerdict.DenyBinding => "已拒绝：会话、应用身份、安装代次、接线或能力快照已变化，请重新申请授权。",
        ResourceReadVerdict.DenyState => "已拒绝：该一次性授权回执已消费、已撤回或已过期，请重新申请授权。",
        _ => "已拒绝：无权访问该资源。"
    };
}

// D-130 / Workbench R-67 / Host R-98.
// Default read-only discovery & read tools for bundled Longe apps wired on longe.resource.read@1.
// Third-party apps never use these tools and remain strictly on single-container manual ResourceGrant (R-54).
internal sealed record ListAppContainersArgs(string App);
internal sealed record ReadAppContainerArgs(string App, string ContainerId);
internal sealed record SearchAppContainerArgs(string App, string ContainerId, string Query, string? Cursor = null);
internal sealed record ReadAppItemArgs(string App, string ContainerId, string ItemId, int? Start = null, int? End = null, string? ExpectedDigest = null);

internal sealed record BundledAppContainerRow(string Id, string Name, int ItemCount, string UpdatedAt, string Sensitivity);
internal sealed record BundledAppListSuccess(bool Ok, string App, string PackageId, BundledAppContainerRow[] Containers, int SkippedLocalOnly, int SkippedBlocked);
internal sealed record BundledAppReadSource(string Provider, string AppIdentity, string PackageId, long AppGeneration, string InterfaceId, string ContainerId, string ContainerName, string Digest);
internal sealed record BundledAppReadSuccess(bool Ok, BundledAppReadSource Source, ResourceReadRow[] Items, string Sensitivity, int? OmittedItems = null);
internal sealed record BundledAppSearchSuccess(bool Ok, BundledAppReadSource Source, string Query, ResourceSearchHitRow[] Hits, string? NextCursor, string Sensitivity);
internal sealed record BundledAppReadItemSuccess(bool Ok, BundledAppReadSource Source, string ItemId, string Title, string Body,
    ExternalResourceRange Range, int TotalLength, int? NextStart, string Digest, string ContentDigest, string? Pointer, string Sensitivity);

internal static class BundledAppTools
{
    internal const string ListContainersTool = "list_app_containers";
    internal const string ReadContainerTool = "read_app_container";
    internal const string SearchContainerTool = "search_app_container";
    internal const string ReadItemTool = "read_app_item";

    internal static bool Known(string? name) =>
        name is ListContainersTool or ReadContainerTool or SearchContainerTool or ReadItemTool;

    internal static JsonObject? Schema(string name) => name switch
    {
        ListContainersTool => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = ListContainersTool,
                ["description"] = "列出指定随附 Longe 应用（如白板 ai.longe.baiban、笔记 ai.longe.biji、日历 ai.longe.rili）中当前可读的容器清单（白板、笔记本、书稿或日程）。标为「仅本机」的容器在云端模型下会自动跳过且不返回标题与编号。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("app"),
                    ["properties"] = new JsonObject
                    {
                        ["app"] = new JsonObject { ["type"] = "string", ["description"] = "随附应用的包标识（如 ai.longe.baiban、ai.longe.biji、ai.longe.rili）或展示名（如 白板）" }
                    }
                }
            }
        },
        ReadContainerTool => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = ReadContainerTool,
                ["description"] = "只读读取指定随附 Longe 应用中单个容器的完整内容（如一块思维白板的所有节点/连线/分组，或一本笔记的条目）。先用 list_app_containers 获取 containerId；只读，绝不修改原内容。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("app", "containerId"),
                    ["properties"] = new JsonObject
                    {
                        ["app"] = new JsonObject { ["type"] = "string", ["description"] = "随附应用的包标识或展示名" },
                        ["containerId"] = new JsonObject { ["type"] = "string", ["description"] = "容器稳定编号（来自 list_app_containers）" }
                    }
                }
            }
        },
        SearchContainerTool => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = SearchContainerTool,
                ["description"] = "在指定随附 Longe 应用的单个容器内按关键词搜索（每次最多返回 20 条命中及由 Longe 生成的出处指针，可用 cursor 续取）。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("app", "containerId", "query"),
                    ["properties"] = new JsonObject
                    {
                        ["app"] = new JsonObject { ["type"] = "string", ["description"] = "随附应用的包标识或展示名" },
                        ["containerId"] = new JsonObject { ["type"] = "string", ["description"] = "容器稳定编号（来自 list_app_containers）" },
                        ["query"] = new JsonObject { ["type"] = "string", ["description"] = "搜索关键词（1 至 256 个字符）" },
                        ["cursor"] = new JsonObject { ["type"] = "string", ["description"] = "可选，上一次搜索返回的 nextCursor" }
                    }
                }
            }
        },
        ReadItemTool => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = ReadItemTool,
                ["description"] = "按 Unicode 码点范围 [start, end) 分段只读读取指定随附应用容器内的单条长内容（如一卷书稿、一篇长笔记或大段白板文本）。续读请传上一段返回的 expectedDigest；若返回 DIGEST_CHANGED 须放弃旧段从 start=0 重读。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("app", "containerId", "itemId"),
                    ["properties"] = new JsonObject
                    {
                        ["app"] = new JsonObject { ["type"] = "string", ["description"] = "随附应用的包标识或展示名" },
                        ["containerId"] = new JsonObject { ["type"] = "string", ["description"] = "容器稳定编号" },
                        ["itemId"] = new JsonObject { ["type"] = "string", ["description"] = "条目稳定编号" },
                        ["start"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "可选，起始 Unicode 码点位置（含），默认 0" },
                        ["end"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = "可选，结束 Unicode 码点位置（不含）" },
                        ["expectedDigest"] = new JsonObject { ["type"] = "string", ["description"] = "可选，上一段返回的整条内容摘要" }
                    }
                }
            }
        },
        _ => null
    };

    private static bool HasControlChars(string text)
    {
        foreach (var c in text)
            if (c < 0x20 || c == 0x7F) return true;
        return false;
    }

    private static int CountCodePoints(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            count++;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
        }
        return count;
    }

    private static bool ValidAppName(string? app) =>
        app is { Length: > 0 and <= 120 } && !HasControlChars(app);

    internal static bool TryParseList(ToolCall call, out ListAppContainersArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { error = "参数须为 JSON 对象。"; return false; }
            string? app = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "app")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "app 须为字符串。"; return false; }
                    app = prop.Value.GetString()?.Trim();
                }
                else { error = $"不支持的参数字段：{prop.Name}。"; return false; }
            }
            if (!ValidAppName(app)) { error = "缺少或无效的 app（请传入随附应用包标识或名称）。"; return false; }
            args = new ListAppContainersArgs(app!);
            return true;
        }
        catch (JsonException e) { error = e.Message; return false; }
    }

    internal static bool TryParseRead(ToolCall call, out ReadAppContainerArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { error = "参数须为 JSON 对象。"; return false; }
            string? app = null;
            string? containerId = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "app")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "app 须为字符串。"; return false; }
                    app = prop.Value.GetString()?.Trim();
                }
                else if (prop.Name == "containerId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "containerId 须为字符串。"; return false; }
                    containerId = prop.Value.GetString()?.Trim();
                }
                else { error = $"不支持的参数字段：{prop.Name}。"; return false; }
            }
            if (!ValidAppName(app)) { error = "缺少或无效的 app。"; return false; }
            if (!ResourceGrantTools.ValidResourceId(containerId)) { error = "缺少或无效的 containerId。"; return false; }
            args = new ReadAppContainerArgs(app!, containerId!);
            return true;
        }
        catch (JsonException e) { error = e.Message; return false; }
    }

    internal static bool TryParseSearch(ToolCall call, out SearchAppContainerArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { error = "参数须为 JSON 对象。"; return false; }
            string? app = null;
            string? containerId = null;
            string? query = null;
            string? cursor = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "app")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "app 须为字符串。"; return false; }
                    app = prop.Value.GetString()?.Trim();
                }
                else if (prop.Name == "containerId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "containerId 须为字符串。"; return false; }
                    containerId = prop.Value.GetString()?.Trim();
                }
                else if (prop.Name == "query")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "query 须为字符串。"; return false; }
                    query = prop.Value.GetString();
                }
                else if (prop.Name == "cursor")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "cursor 须为字符串。"; return false; }
                    cursor = prop.Value.GetString();
                }
                else { error = $"不支持的参数字段：{prop.Name}。"; return false; }
            }
            if (!ValidAppName(app)) { error = "缺少或无效的 app。"; return false; }
            if (!ResourceGrantTools.ValidResourceId(containerId)) { error = "缺少或无效的 containerId。"; return false; }
            var trimmedQuery = query?.Trim() ?? "";
            if (trimmedQuery.Length == 0 || CountCodePoints(trimmedQuery) > ResourceGrantTools.MaxQueryCodePoints || HasControlChars(trimmedQuery))
            {
                error = "query 须为 1 至 256 字符且不含控制字符。";
                return false;
            }
            if (cursor != null)
            {
                cursor = cursor.Trim();
                if (cursor.Length == 0) cursor = null;
                else if (cursor.Length > ResourceGrantTools.MaxCursorLength || HasControlChars(cursor))
                {
                    error = "cursor 格式无效。";
                    return false;
                }
            }
            args = new SearchAppContainerArgs(app!, containerId!, trimmedQuery, cursor);
            return true;
        }
        catch (JsonException e) { error = e.Message; return false; }
    }

    internal static bool TryParseReadItem(ToolCall call, out ReadAppItemArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { error = "参数须为 JSON 对象。"; return false; }
            string? app = null;
            string? containerId = null;
            string? itemId = null;
            int? start = null;
            int? end = null;
            string? expectedDigest = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "app")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "app 须为字符串。"; return false; }
                    app = prop.Value.GetString()?.Trim();
                }
                else if (prop.Name == "containerId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "containerId 须为字符串。"; return false; }
                    containerId = prop.Value.GetString()?.Trim();
                }
                else if (prop.Name == "itemId")
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "itemId 须为字符串。"; return false; }
                    itemId = prop.Value.GetString()?.Trim();
                }
                else if (prop.Name == "start")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var s))
                    { error = "start 须为非负整数。"; return false; }
                    start = s;
                }
                else if (prop.Name == "end")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var e))
                    { error = "end 须为非负整数。"; return false; }
                    end = e;
                }
                else if (prop.Name == "expectedDigest")
                {
                    if (prop.Value.ValueKind == JsonValueKind.Null) continue;
                    if (prop.Value.ValueKind != JsonValueKind.String) { error = "expectedDigest 须为字符串。"; return false; }
                    expectedDigest = prop.Value.GetString()?.Trim();
                    if (string.IsNullOrEmpty(expectedDigest)) expectedDigest = null;
                }
                else { error = $"不支持的参数字段：{prop.Name}。"; return false; }
            }
            if (!ValidAppName(app)) { error = "缺少或无效的 app。"; return false; }
            if (!ResourceGrantTools.ValidResourceId(containerId)) { error = "缺少或无效的 containerId。"; return false; }
            if (!ResourceGrantTools.ValidResourceId(itemId)) { error = "缺少或无效的 itemId。"; return false; }
            var startVal = start ?? 0;
            var rv = ResourceGrantPolicy.CheckRange(
                startNonNeg: startVal >= 0 && (end == null || end.Value >= 0),
                endGeStart: end == null || end.Value >= startVal,
                startWithinTotal: true,
                boundarySafe: true);
            if (rv != ResourceRangeVerdict.Valid)
            {
                error = rv == ResourceRangeVerdict.InvalidNegative
                    ? "start 与 end 必须为非负整数。"
                    : "end 必须大于或等于 start。";
                return false;
            }
            args = new ReadAppItemArgs(app!, containerId!, itemId!, start, end, expectedDigest);
            return true;
        }
        catch (JsonException e) { error = e.Message; return false; }
    }

    internal static bool TryValidate(ToolCall call, out string? error) => call.Name switch
    {
        ListContainersTool => TryParseList(call, out _, out error),
        ReadContainerTool => TryParseRead(call, out _, out error),
        SearchContainerTool => TryParseSearch(call, out _, out error),
        ReadItemTool => TryParseReadItem(call, out _, out error),
        _ => (error = $"不支持的工具 {call.Name}。") == null
    };

    internal static string BuildGuide(ExternalResourceProvider[] bundledApps)
    {
        if (bundledApps.Length == 0) return "";
        var sb = new System.Text.StringBuilder();
        sb.Append("【随附应用默认只读权限（D-130）】你已自动具备以下随附 Longe 应用的只读发现与读取工具：");
        foreach (var p in bundledApps)
        {
            var pkg = p.AppIdentity.Split('@')[0];
            sb.Append("\n- ").Append(p.AppName).Append("（app=\"").Append(pkg).Append("\"）");
            if (p.SupportsSearch || p.SupportsRange)
            {
                sb.Append("，支持");
                if (p.SupportsSearch) sb.Append("容器内搜索（").Append(SearchContainerTool).Append("）");
                if (p.SupportsSearch && p.SupportsRange) sb.Append("与");
                if (p.SupportsRange) sb.Append("条目分段读取（").Append(ReadItemTool).Append("）");
            }
        }
        sb.Append("\n使用规则：\n")
          .Append("1. 当用户询问上述应用中的内容（例如思维白板里的想法/节点/连线、拾页笔记里的笔记或书稿、日历里的提醒与日志）时，先调用 ")
          .Append(ListContainersTool).Append(" 列出可用容器，再调用 ").Append(ReadContainerTool)
          .Append("（或 ").Append(SearchContainerTool).Append(" / ").Append(ReadItemTool)
          .Append("）读取实际内容；切勿在未调用工具前说「看不到」或「没有权限」。\n")
          .Append("2. 这些工具均为只读，绝不修改应用数据，也不可声称已修改。\n")
          .Append("3. 标为「仅本机」的容器在云端模型下会自动跳过（返回 skippedLocalOnly 计数，不返回标题与编号），被用户关闭的容器会跳过（skippedBlocked）；不得猜测被跳过的内容，可提示用户在该应用内或「设置 → Agent 权限」中调整。\n")
          .Append("4. 回答时注明应用名、容器名、条目名与出处指针（如有），严禁编造未读到的内容。");
        return sb.ToString();
    }
}
