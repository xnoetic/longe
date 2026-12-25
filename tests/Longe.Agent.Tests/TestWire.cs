using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent;

namespace Longe.Agent.Tests;

// Test-only serializer supporting test-local anonymous objects without adding reflection fallbacks
// to Longe.Agent's NativeAOT-clean Wire.Json / AgentJsonContext.
internal static class TestWire
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new AccessModeJson(), new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    internal static string Text(object item) => JsonSerializer.Serialize(item, Json);
    internal static string Digest(object item) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(item, Json)));
    internal static JsonElement Element(object item) => JsonSerializer.SerializeToElement(item, Json);
}
