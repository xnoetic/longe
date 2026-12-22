using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Mcp;

/// <summary>
/// S-10, S-13: Bounds for a tool's `inputSchema` before it is given to a model. The schema describes arguments only: it
/// grants nothing (R-6, R-12), and the MCP server still validates every call.
/// </summary>
internal static class McpToolSchema
{
    public const int MaxBytes = 16 * 1024;
    public const int MaxDepth = 20;

    /// <summary><paramref name="problem"/> completes a sentence shown to the administrator.</summary>
    public static bool TryValidate(JsonElement schema, out string problem)
    {
        problem = string.Empty;
        try
        {
            if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
                problem = "顶层必须是 type 为 object 的 JSON Schema 对象";
            else if (Encoding.UTF8.GetByteCount(schema.GetRawText()) > MaxBytes)
                problem = $"不能超过 {MaxBytes} 字节";
            else if (schema.TryGetProperty("properties", out var properties) &&
                     (properties.ValueKind != JsonValueKind.Object || properties.EnumerateObject().Any(p => !IsSchema(p.Value))))
                problem = "properties 必须是对象，且每一项都是 JSON Schema";
            else if (schema.TryGetProperty("required", out var required) &&
                     (required.ValueKind != JsonValueKind.Array || required.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String)))
                problem = "required 必须是字符串数组";
            else if (!IsSelfContained(schema, 1))
                problem = $"嵌套不能超过 {MaxDepth} 层，$ref 只能指向本文档内部（以 # 开头）";
        }
        catch (InvalidOperationException)
        {
            problem = "含有无效的字符串";
        }
        return problem.Length == 0;
    }

    private static bool IsSchema(JsonElement e) => e.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False;

    private static bool IsSelfContained(JsonElement e, int depth) =>
        depth <= MaxDepth && e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().All(p =>
                !(p.Name is "$ref" or "$dynamicRef" && p.Value.ValueKind == JsonValueKind.String && !p.Value.GetString()!.StartsWith('#')) &&
                IsSelfContained(p.Value, depth + 1)),
            JsonValueKind.Array => e.EnumerateArray().All(i => IsSelfContained(i, depth + 1)),
            // GetString rejects text that is not valid Unicode and could not be sent on.
            JsonValueKind.String => e.GetString() is not null,
            _ => true
        };

    /// <summary>R-2 §4: a versioned write is confirmed against `expectedVersion`, so its schema must declare that string.</summary>
    public static bool DeclaresExpectedVersion(JsonElement schema) =>
        schema.TryGetProperty("properties", out var properties) &&
        properties.TryGetProperty("expectedVersion", out var version) && version.ValueKind == JsonValueKind.Object &&
        version.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "string";

    /// <summary>The registered schema with `expectedVersion` made mandatory.</summary>
    public static string RequireExpectedVersion(string schemaJson)
    {
        var schema = JsonNode.Parse(schemaJson)!.AsObject();
        if (schema["required"] is not JsonArray required)
            schema["required"] = required = [];
        if (!required.Any(r => r!.GetValue<string>() == "expectedVersion"))
            required.Add((JsonNode)"expectedVersion");
        return schema.ToJsonString(CoreDigest.Json);
    }
}
