using System.Text.Json;

namespace Longe.Agent;

// M6 #136, D-64 third point, D-68, D-71 seventh point, D-105.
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
    bool ProviderUp);

public sealed record ExternalResourceContainer(
    string Id,
    string Name,
    int ItemCount,
    string UpdatedAt);

public sealed record ExternalResourceItem(
    string Id,
    string Title,
    string UpdatedAt,
    string Digest,
    string? Body = null,
    string? Excerpt = null);

public sealed record ExternalResourceListResult(
    ExternalResourceContainer? Container,
    ExternalResourceItem[] Items);

public sealed record ExternalResourceReadResult(
    ExternalResourceContainer? Container,
    ExternalResourceItem[] Items,
    string Digest);

public sealed record ExternalResourceItemResult(
    ExternalResourceContainer? Container,
    ExternalResourceItem? Item,
    string Digest);

public interface IExternalResourceBridge
{
    IReadOnlyList<ExternalResourceProvider> ListProviders();
    Task<ExternalResourceContainer[]> ListContainersAsync(
        string providerKey, long expectedGeneration, Func<bool>? stillAllowed, CancellationToken token);
    Task<ExternalResourceListResult> ListItemsAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token);
    Task<ExternalResourceReadResult> ReadContainerAsync(
        string providerKey, long expectedGeneration, string containerId, Func<bool>? stillAllowed, CancellationToken token);
    Task<ExternalResourceItemResult> ReadItemAsync(
        string providerKey, long expectedGeneration, string containerId, string itemId, Func<bool>? stillAllowed, CancellationToken token);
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

/// <summary>R-3, R-7 / #62 / #136. Pure decision rules replayed against formal/Formal/ResourceGrant.lean.</summary>
internal static class ResourceGrantPolicy
{
    internal const string InterfaceId = "longe.resource.read@1";
    internal const string ToolName = "read_resource";
    internal const string ReadAction = "read";
    internal const string ToolVersion = "1.0.0";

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
    string? SnapshotId,
    DateTimeOffset Until,
    string State);

internal sealed record ResourceProvidersInput(string Session);
internal sealed record ResourceContainersInput(string Session, string ProviderKey);
internal sealed record ResourceGrantInput(string Session, string ProviderKey, string ResourceId, string ResourceLabel = "", string? Executor = null);
internal sealed record ResourceRevokeInput(string Session, string? GrantId = null);
internal sealed record ResourceStatusInput(string Session);

internal sealed record ReadResourceArgs(string ResourceId, string? Action = null, string? BookId = null, string? ContainerId = null)
{
    internal string EffectiveResourceId => !string.IsNullOrEmpty(ResourceId) ? ResourceId :
        !string.IsNullOrEmpty(BookId) ? BookId : ContainerId ?? "";
    internal string EffectiveAction => string.IsNullOrWhiteSpace(Action) ? ResourceGrantPolicy.ReadAction : Action.Trim();
}

internal static class ResourceGrantTools
{
    // Safe opaque resource identifier check (accepts bk_... / nt_... / hex / simple alnum-_ up to 80 chars).
    internal static bool ValidResourceId(string? id) =>
        id is { Length: > 0 and <= 80 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static object Schema() => new
    {
        type = "function",
        function = new
        {
            name = ResourceGrantPolicy.ToolName,
            description = "只读读取当前会话已授权的那一个外部资源容器（例如单本笔记本）。不能跨容器读取，不能写入，也不能转交给其他执行者。",
            parameters = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "resourceId" },
                properties = new
                {
                    resourceId = new { type = "string", description = "已授权容器的不透明稳定编号" },
                    action = new { type = "string", @enum = new[] { "read" }, description = "仅允许 read（只读）" }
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
