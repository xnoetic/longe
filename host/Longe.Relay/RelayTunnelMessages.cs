using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Relay;

/// <summary>
/// Opaque JSON envelope sent over the untrusted relay. Contains only the 128-bit routing token hex
/// and base64-encoded encrypted/handshake wire bytes — never any business field.
/// </summary>
public sealed record RelayEnvelope(
    [property: JsonPropertyName("routingToken")] string RoutingToken,
    [property: JsonPropertyName("frame")] string FrameBase64);

/// <summary>Application-layer messages carried strictly inside encrypted relayE2E frames.</summary>
public sealed record TunnelMessage
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("id")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; init; }
    [JsonPropertyName("deviceId")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DeviceId { get; init; }
    [JsonPropertyName("deviceName")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DeviceName { get; init; }
    [JsonPropertyName("sessionGen")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? SessionGen { get; init; }
    [JsonPropertyName("scope")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Scope { get; init; }
    [JsonPropertyName("token")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Token { get; init; }
    [JsonPropertyName("method")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Method { get; init; }
    [JsonPropertyName("path")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Path { get; init; }
    [JsonPropertyName("status")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Status { get; init; }
    [JsonPropertyName("headers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? Headers { get; init; }
    [JsonPropertyName("bodyBase64")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? BodyBase64 { get; init; }
    [JsonPropertyName("chunk")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Chunk { get; init; }
    [JsonPropertyName("code")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Code { get; init; }
}

[JsonSerializable(typeof(TunnelMessage))]
[JsonSerializable(typeof(RelayEnvelope))]
internal sealed partial class RelayJsonContext : JsonSerializerContext;

public static class RelayTunnelCodec
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static readonly RelayJsonContext Wire = new(new JsonSerializerOptions(Json));

    public static byte[] Serialize(TunnelMessage message) => JsonSerializer.SerializeToUtf8Bytes(message, Wire.TunnelMessage);

    public static TunnelMessage Deserialize(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize(utf8, Wire.TunnelMessage)
        ?? throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Empty tunnel message.");

    /// <summary>R-6. Auth/control messages always travel with ControlAuth=true and compression disabled.</summary>
    public static byte[] EncryptAuth(RelayE2ESession session, TunnelMessage message) =>
        session.Encrypt(Serialize(message), new RelayFrameOptions(ControlAuth: true, AllowCompression: false));

    /// <summary>
    /// R-6. Encrypt HTTP/SSE tunnel payloads. Automatically disables compression whenever headers carry
    /// Authorization / Cookie / X-Longe-Client or when caller opts out, eliminating CRIME/BREACH leaks.
    /// </summary>
    public static byte[] EncryptBusiness(RelayE2ESession session, TunnelMessage message, bool allowCompression = true)
    {
        var control = message.Token is not null || message.Type is "auth" or "auth_ok" or "auth_error" ||
            message.Headers != null && message.Headers.Keys.Any(k =>
            k.Equals("X-Longe-Client", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("X-Longe-Confirmation", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("X-Longe-Token", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase));
        return session.Encrypt(
            Serialize(message),
            new RelayFrameOptions(
                ControlAuth: control,
                AllowCompression: allowCompression && !control));
    }
}
