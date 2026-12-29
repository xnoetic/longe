using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Longe.Agent;

public sealed class DeskError(string code, string? detail = null) : Exception(code)
{
    public string Code { get; } = code;
    public string? Detail { get; } = detail;
}

// The strict JSON contract of the 六辔 tables and results, the same on the desktop and in Longe Worker.
internal static class KernelWire
{
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive=false, AllowDuplicateProperties=false, MaxDepth=24,
        RespectRequiredConstructorParameters=true, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        NumberHandling=JsonNumberHandling.Strict, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull,
        Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver=Longe.Agent.Core.AgentCoreJsonContext.Default
    };
    internal static readonly UTF8Encoding Utf8=new(false,true);
    internal static string Text<T>(T item, JsonTypeInfo<T> typeInfo) => JsonSerializer.Serialize(item, typeInfo);
    internal static string Text(object item) =>
        Longe.Agent.Core.AgentCoreJsonContext.Strict.GetTypeInfo(item.GetType()) is { } info
            ? JsonSerializer.Serialize(item, info)
            : throw new NotSupportedException($"Type '{item.GetType().FullName}' is not registered in AgentCoreJsonContext.");
    internal static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static T Table<T>(this JsonElement value) where T:class
    {
        var info = Longe.Agent.Core.AgentCoreJsonContext.Strict.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
            ?? throw new NotSupportedException($"Type '{typeof(T).FullName}' is not registered in AgentCoreJsonContext.");
        try { return value.Deserialize(info) ?? throw new DeskError("BAD_INPUT"); }
        catch (JsonException) { throw new DeskError("BAD_INPUT"); }
    }
}
