using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Extensions;

/// <summary>Runtime plane that owns an inspect provider.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CordisInspectPlatform>))]
public enum CordisInspectPlatform
{
    /// <summary>Host-side provider executed inside this process.</summary>
    [JsonStringEnumMemberName("host")]
    Host,

    /// <summary>Client-side provider executed inside the connected page.</summary>
    [JsonStringEnumMemberName("client")]
    Client,
}

/// <summary>One model-callable read-only query exposed by an inspect provider.</summary>
/// <param name="Name">Method name, unique within its provider.</param>
/// <param name="Description">What the query returns and when to use it.</param>
/// <param name="InputSchema">JSON Schema accepted by the query.</param>
/// <param name="OutputSchema">JSON Schema produced by the query.</param>
public sealed record CordisInspectMethodManifest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("inputSchema")] JsonNode? InputSchema,
    [property: JsonPropertyName("outputSchema")] JsonNode? OutputSchema);

/// <summary>Serializable directory entry for one inspect provider.</summary>
/// <param name="Id">Provider identity, unique within one platform.</param>
/// <param name="Description">Capability described by this provider.</param>
/// <param name="Methods">Explicit read-only queries.</param>
public sealed record CordisInspectProviderManifest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("methods")] IReadOnlyList<CordisInspectMethodManifest> Methods);

/// <summary>Provider directory row returned by <c>cordis_inspect</c>.</summary>
/// <param name="Platform">Runtime plane that executes these methods.</param>
/// <param name="Id">Provider identity.</param>
/// <param name="Description">Capability described by this provider.</param>
/// <param name="Methods">Explicit read-only queries.</param>
public sealed record CordisInspectProviderView(
    [property: JsonPropertyName("platform")] CordisInspectPlatform Platform,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("methods")] IReadOnlyList<CordisInspectMethodManifest> Methods);

/// <summary>Result sent from a Client provider to the waiting Host query.</summary>
/// <param name="Ok">Whether the provider produced data.</param>
/// <param name="Data">Provider JSON payload when <paramref name="Ok"/>.</param>
/// <param name="Reason">Stable failure reason when not <paramref name="Ok"/>.</param>
/// <param name="Message">Human-readable failure detail when not <paramref name="Ok"/>.</param>
public sealed record CordisInspectQueryResolution(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("data")] JsonNode? Data,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("message")] string? Message)
{
    /// <summary>Successful provider payload.</summary>
    public static CordisInspectQueryResolution Succeeded(JsonNode? data)
        => new(true, data, null, null);

    /// <summary>Provider-side failure carrying the upstream reason vocabulary.</summary>
    public static CordisInspectQueryResolution Failed(string reason, string message)
        => new(false, null, reason, message);

    /// <summary>Decodes the Client resolution payload arriving over the remote face.</summary>
    public static CordisInspectQueryResolution Parse(JsonNode? payload)
    {
        if (payload is not JsonObject record || !record.TryGetPropertyValue("ok", out var okNode))
        {
            return Failed("provider-error", "inspect resolution is not an object");
        }

        if (KindOf(okNode) == JsonValueKind.True)
        {
            record.TryGetPropertyValue("data", out var data);
            return Succeeded(data);
        }

        var reason = record.TryGetPropertyValue("reason", out var reasonNode)
            && KindOf(reasonNode) == JsonValueKind.String
            && reasonNode is JsonValue reasonValue
            && reasonValue.TryGetValue<string>(out var reasonText)
            ? reasonText
            : "provider-error";
        var message = record.TryGetPropertyValue("message", out var messageNode)
            && KindOf(messageNode) == JsonValueKind.String
            && messageNode is JsonValue messageValue
            && messageValue.TryGetValue<string>(out var messageText)
            ? messageText
            : "inspect resolution has no message";
        return Failed(reason, message);
    }

    private static JsonValueKind KindOf(JsonNode? node)
    {
        try
        {
            return node?.GetValueKind() ?? JsonValueKind.Null;
        }
        catch (InvalidOperationException)
        {
            return JsonValueKind.Undefined;
        }
    }
}

/// <summary>Whether a Client answer claimed the still-pending query.</summary>
/// <param name="Accepted">False for unknown, cancelled, stale, or late answers.</param>
public sealed record CordisInspectResolveAck(
    [property: JsonPropertyName("accepted")] bool Accepted);

/// <summary>Context supplied to a Host inspect query.</summary>
/// <param name="Signal">Tool-call cancellation.</param>
/// <param name="Agent">Agent whose scoped runtime is being inspected.</param>
public sealed record HostCordisInspectQueryContext(CancellationToken Signal, IAgent Agent);

/// <summary>Local registration paired with its serializable manifest.</summary>
/// <param name="Manifest">Provider and explicit method directory.</param>
/// <param name="Query">Execute one declared method.</param>
public sealed record HostCordisInspectProviderRegistration(
    CordisInspectProviderManifest Manifest,
    Func<string, JsonNode?, HostCordisInspectQueryContext, ValueTask<JsonNode?>> Query);
