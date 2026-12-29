using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Agent.Core.Ports;

// D-88, D-90, R-2, R-7. Portable primitives shared by all 6 ports and CoreAgentEngine.
// Zero dependency on Longe.LocalStorage, OS keychain, or local filesystem project directories.

/// <summary>
/// Monotonic sensitivity watermark classification (R-7). Higher numeric value means stricter handling.
/// Missing or unrecognized tags from tools MUST fail closed to <see cref="Secret"/>.
/// </summary>
[JsonConverter(typeof(SensitivityLevelJson))]
public enum SensitivityLevel
{
    Public = 0,
    Internal = 1,
    Confidential = 2,
    Secret = 3
}

/// <summary>
/// Egress trust tier attached to each concrete model source or external tool (R-7).
/// Logical model aliases inherit the minimum trust level across all backing sources.
/// </summary>
[JsonConverter(typeof(EgressTrustLevelJson))]
public enum EgressTrustLevel
{
    ExternalByok = 0,
    StandardCloud = 1,
    InternalOnly = 2
}

/// <summary>
/// Verifiable reference to a business object returned by tools and carried into cold review packages (D-90 Q3, R-2).
/// </summary>
public sealed record VerifiableObjectRef(
    string System,
    string ObjectType,
    string ObjectId,
    string? Version = null,
    string? DisplayLabel = null);

internal sealed class SensitivityLevelJson() : JsonStringEnumConverter<SensitivityLevel>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);
internal sealed class EgressTrustLevelJson() : JsonStringEnumConverter<EgressTrustLevel>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

/// <summary>
/// Structured domain error raised by portable core components.
/// </summary>
public sealed class AgentCoreException(string code, string? message = null) : Exception(message ?? code)
{
    public string Code { get; } = code;
}

/// <summary>
/// Deterministic UTF-8, SHA-256, and canonical JSON helpers shared by ports and the core engine.
/// </summary>
public static class CoreDigest
{
    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Strict web JSON options retained for non-AOT callers (such as Longe.Worker).
    /// NativeAOT callers inside Longe.Agent.Core, Longe.Agent, and Longe.Host use AgentCoreJsonContext.Strict.
    /// </summary>
    public static readonly JsonSerializerOptions Json = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        // The managed Worker still accepts enum types owned by the Worker assembly.
        // Native Host payloads use generated metadata and enum-specific converters only.
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            return AgentCoreJsonContext.Strict.Options;
        return new(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = false,
            AllowDuplicateProperties = false,
            MaxDepth = 24,
            NumberHandling = JsonNumberHandling.Strict,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };
    }

    public static int Utf8ByteCount(string text) => Utf8.GetByteCount(text);

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Sha256Hex(string text) => Sha256Hex(Utf8.GetBytes(text));

    public static string ObjectSha256<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        => Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Use the JsonTypeInfo<T> overload under NativeAOT.")]
    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Use the JsonTypeInfo<T> overload under NativeAOT.")]
    public static string ObjectSha256(object value) => Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(value, Json));

    /// <summary>
    /// Computes a deterministic SHA-256 digest over JSON payload text by canonicalizing property order.
    /// Falls back to exact UTF-8 bytes only when input is not valid JSON.
    /// </summary>
    public static string CanonicalJsonSha256(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 24,
                AllowDuplicateProperties = false
            });
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                Indented = false
            }))
            {
                WriteCanonical(writer, doc.RootElement);
            }
            return Sha256Hex(buffer.ToArray());
        }
        catch (JsonException)
        {
            return Sha256Hex(json);
        }
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonical(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}

/// <summary>
/// R-7 sensitivity and egress trust helpers.
/// </summary>
public static class SensitivityPolicy
{
    public static SensitivityLevel MaxAllowedSensitivityFor(EgressTrustLevel trust) => trust switch
    {
        EgressTrustLevel.InternalOnly => SensitivityLevel.Secret,
        EgressTrustLevel.StandardCloud => SensitivityLevel.Internal,
        _ => SensitivityLevel.Public
    };

    public static bool AllowsEgress(SensitivityLevel watermark, SensitivityLevel targetMaxSensitivity) =>
        watermark <= targetMaxSensitivity;

    public static bool AllowsEgress(SensitivityLevel watermark, EgressTrustLevel trust) =>
        watermark <= MaxAllowedSensitivityFor(trust);

    public static SensitivityLevel Raise(SensitivityLevel current, SensitivityLevel observed) =>
        observed > current ? observed : current;

    /// <summary>
    /// R-7 §2: The only parser of raw sensitivity tags. Null means missing or unrecognized; callers treat that as
    /// <see cref="SensitivityLevel.Secret"/>.
    /// </summary>
    public static SensitivityLevel? TryParseTag(string? rawTag) => rawTag?.Trim().ToLowerInvariant() switch
    {
        "public" => SensitivityLevel.Public,
        "internal" => SensitivityLevel.Internal,
        "confidential" => SensitivityLevel.Confidential,
        "secret" or "restricted" => SensitivityLevel.Secret,
        _ => null
    };

    /// <summary>R-7 §2: The higher of the tool's default and its runtime tag; Secret when either is unusable.</summary>
    public static SensitivityLevel ParseFailClosed(string? rawTag, SensitivityLevel toolDefault) =>
        Enum.IsDefined(toolDefault) && TryParseTag(rawTag) is { } parsed ? Raise(toolDefault, parsed) : SensitivityLevel.Secret;
}
