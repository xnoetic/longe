using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Agent;

public sealed class DeskError(string code) : Exception(code)
{
    public string Code { get; } = code;
}

// The strict JSON contract of the 六辔 tables and results, the same on the desktop and in Longe Worker.
internal static class KernelWire
{
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive=false, AllowDuplicateProperties=false, MaxDepth=24,
        RespectRequiredConstructorParameters=true, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        NumberHandling=JsonNumberHandling.Strict, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull,
        Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    internal static readonly UTF8Encoding Utf8=new(false,true);
    internal static string Text(object item)=>JsonSerializer.Serialize(item,Json);
    internal static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static T Table<T>(this JsonElement value) where T:class
    {
        try { return value.Deserialize<T>(Json) ?? throw new DeskError("BAD_INPUT"); }
        catch (JsonException) { throw new DeskError("BAD_INPUT"); }
    }
}
