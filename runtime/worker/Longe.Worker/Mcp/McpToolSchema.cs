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
            if (HasDuplicateKeys(schema))
                problem = "同一对象里不能有重复的键";
            else if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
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

    private static bool HasDuplicateKeys(JsonElement e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.GetRawText(), new JsonDocumentOptions { MaxDepth = 256, AllowDuplicateProperties = false });
            return false;
        }
        catch (JsonException)
        {
            // The text was parsed before, so a duplicate is all that can be wrong with it.
            return true;
        }
    }

    // --- Schemas of personal MCP servers (R-12) ---

    private const int MaxNameLength = 64;
    private const int MaxLiteralLength = 64;
    private const int MaxLiteralTotal = 1024;
    private const int MaxNumberLength = 32;

    private static readonly HashSet<string> Types = ["object", "array", "string", "number", "integer", "boolean", "null"];
    private static readonly HashSet<string> Formats =
    [
        "date-time", "date", "time", "duration", "email", "idn-email", "hostname", "idn-hostname", "ipv4", "ipv6",
        "uri", "uri-reference", "iri", "iri-reference", "uuid", "json-pointer", "relative-json-pointer", "regex"
    ];

    /// <summary>An identifier rather than prose: letters, digits and `_ - . $ @ :`.</summary>
    public static bool IsIdentifier(string name, int maxLength = MaxNameLength) =>
        name.Length > 0 && name.Length <= maxLength && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '$' or '@' or ':');

    /// <summary>
    /// Rebuilds a schema that passed <see cref="TryValidate"/> from the structural keywords below; descriptions, defaults,
    /// examples and unknown keywords are gone. The result accepts at least what the original did (hence no `not` or `if`,
    /// which turn a wider part into a narrower whole), and the server still checks the call. Null when a property or definition has no identifier for a name: it can neither be shown nor left out.
    /// </summary>
    public static string? WithoutFreeText(JsonElement schema)
    {
        var definitions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var keyword in new[] { "$defs", "definitions" })
        {
            if (schema.TryGetProperty(keyword, out var map) && map.ValueKind == JsonValueKind.Object)
                definitions.UnionWith(map.EnumerateObject().Select(d => $"#/{keyword}/{d.Name}"));
        }
        var literalsLeft = MaxLiteralTotal;
        try
        {
            return Clean(schema, isRoot: true)!.ToJsonString(CoreDigest.Json);
        }
        catch (FormatException)
        {
            return null;
        }

        JsonNode? Clean(JsonElement e, bool isRoot = false)
        {
            if (e.ValueKind != JsonValueKind.Object)
                return IsSchema(e) ? JsonValue.Create(e.GetBoolean()) : new JsonObject();
            var clean = new JsonObject();
            // `keyword` is a schema keyword here; names chosen by the server are only met inside CleanMap.
            foreach (var (keyword, value) in e.EnumerateObject().Select(p => (p.Name, p.Value)))
            {
                var kept = keyword switch
                {
                    "properties" => CleanMap(value),
                    "$defs" or "definitions" when isRoot => CleanMap(value),
                    "items" when IsSchema(value) => Clean(value),
                    // Without patternProperties, which is dropped, `false` would forbid names that the server accepts.
                    "additionalProperties" when IsSchema(value) && !e.TryGetProperty("patternProperties", out _) => Clean(value),
                    "allOf" or "anyOf" or "oneOf" or "prefixItems" when value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 =>
                        new JsonArray([.. value.EnumerateArray().Select(i => Clean(i))]),
                    "type" => CleanType(value),
                    "enum" when value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 => Literals([.. value.EnumerateArray()]),
                    "const" => Literals([value])?[0]?.DeepClone(),
                    "pattern" when value.ValueKind == JsonValueKind.String && !value.GetString()!.Any(char.IsWhiteSpace) => Literals([value])?[0]?.DeepClone(),
                    "format" when value.ValueKind == JsonValueKind.String && Formats.Contains(value.GetString()!) => Copy(value),
                    "$ref" when value.ValueKind == JsonValueKind.String && (value.GetString() == "#" || definitions.Contains(value.GetString()!)) => Copy(value),
                    "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "multipleOf" or "minLength" or "maxLength" or
                        "minItems" or "maxItems" or "minProperties" or "maxProperties"
                        when IsShortNumber(value) => Copy(value),
                    "uniqueItems" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => Copy(value),
                    _ => null
                };
                // Branches that lost a constraint may overlap, so `oneOf` is offered as `anyOf`.
                if (kept is not null)
                    clean.TryAdd(keyword == "oneOf" ? "anyOf" : keyword, kept);
            }

            // Only names that are declared beside it, so `required` carries no text of its own.
            if (clean["properties"] is JsonObject declared && e.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                var names = required.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)
                    .Where(declared.ContainsKey).Distinct(StringComparer.Ordinal);
                clean["required"] = new JsonArray([.. names.Select(n => (JsonNode)n)]);
            }
            return clean;
        }

        JsonObject? CleanMap(JsonElement map)
        {
            if (map.ValueKind != JsonValueKind.Object)
                return null;
            var clean = new JsonObject();
            foreach (var entry in map.EnumerateObject())
                clean[entry.Name] = IsIdentifier(entry.Name) ? Clean(entry.Value) : throw new FormatException();
            return clean;
        }

        JsonNode? CleanType(JsonElement type) =>
            type.ValueKind switch
            {
                JsonValueKind.String when Types.Contains(type.GetString()!) => Copy(type),
                JsonValueKind.Array when type.GetArrayLength() > 0 && type.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String && Types.Contains(t.GetString()!)) => Copy(type),
                _ => null
            };

        // enum, const and pattern must keep their text to mean anything, so it is short and has one budget per schema.
        // All values or none: a shortened enum would forbid valid calls.
        JsonArray? Literals(JsonElement[] values)
        {
            var text = 0;
            foreach (var value in values)
            {
                if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= MaxLiteralLength } s && !s.Any(char.IsControl))
                    text += s.Length;
                else if (IsShortNumber(value))
                    text += value.GetRawText().Length;
                else if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                    return null;
            }
            if (text > literalsLeft)
                return null;
            literalsLeft -= text;
            return new JsonArray([.. values.Select(Copy)]);
        }

        static JsonNode? Copy(JsonElement e) => JsonNode.Parse(e.GetRawText());
    }

    private static bool IsShortNumber(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.GetRawText().Length <= MaxNumberLength;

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
