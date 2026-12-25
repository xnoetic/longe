using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Cordis.Loader;

/// <summary>
/// Zero-reflection YAML and JSON value conversion helpers built solely on
/// <see cref="YamlDotNet.RepresentationModel"/> (AOT-clean, zero <c>DeserializerBuilder</c>)
/// for compile-time generated <see cref="IConfigAdapter"/> implementations.
/// </summary>
public static class YamlValueReader
{
    /// <summary>Parses a YAML fragment into its root <see cref="YamlNode"/>, or null for empty/null.</summary>
    public static YamlNode? ParseRoot(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var stream = new YamlStream();
        using var reader = new StringReader(yaml);
        stream.Load(reader);
        if (stream.Documents.Count == 0) return null;
        var root = stream.Documents[0].RootNode;
        return IsNullScalar(root) ? null : root;
    }

    /// <summary>Whether a YAML node represents null.</summary>
    public static bool IsNullScalar(YamlNode? node)
        => node is YamlScalarNode scalar
            && scalar.Style == ScalarStyle.Plain
            && scalar.Value is null or "" or "~" or "null" or "Null" or "NULL";

    /// <summary>Converts a <see cref="YamlNode"/> to a typed <see cref="JsonElement"/>.</summary>
    public static JsonElement ToJsonElement(YamlNode node)
        => JsonSerializer.SerializeToElement(ToJsonNode(node), LoaderJsonContext.Default.JsonNode);

    /// <summary>Converts a <see cref="YamlNode"/> to a <see cref="JsonNode"/> preserving plain scalar types.</summary>
    public static JsonNode? ToJsonNode(YamlNode node)
    {
        if (node is YamlScalarNode scalar)
        {
            var text = scalar.Value ?? string.Empty;
            if (scalar.Style == ScalarStyle.Plain)
            {
                if (text is "~" or "null" or "Null" or "NULL" or "") return null;
                if (text is "true" or "True" or "TRUE") return JsonValue.Create(true);
                if (text is "false" or "False" or "FALSE") return JsonValue.Create(false);
                if (text.Length > 0 && (char.IsAsciiDigit(text[0]) || text[0] == '-'))
                {
                    try
                    {
                        var parsed = JsonNode.Parse(text);
                        if (parsed is JsonValue && parsed.GetValueKind() == JsonValueKind.Number)
                            return parsed;
                    }
                    catch (JsonException) { }
                }
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                    return JsonValue.Create(whole);
                if (double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands,
                        CultureInfo.InvariantCulture, out var floating)
                    && !double.IsNaN(floating) && !double.IsInfinity(floating))
                    return JsonValue.Create(floating);
            }
            return JsonValue.Create(text);
        }
        if (node is YamlSequenceNode seq)
        {
            var arr = new JsonArray();
            foreach (var child in seq.Children) arr.Add(ToJsonNode(child));
            return arr;
        }
        if (node is YamlMappingNode map)
        {
            var obj = new JsonObject();
            foreach (var pair in map.Children)
            {
                var key = pair.Key is YamlScalarNode k ? k.Value ?? string.Empty : ToJsonNode(pair.Key)?.ToJsonString() ?? string.Empty;
                obj[key] = ToJsonNode(pair.Value);
            }
            return obj;
        }
        throw new YamlException("Unsupported YAML node in config binding.");
    }

    /// <summary>Reads a string from a <see cref="YamlNode"/>.</summary>
    public static string ReadString(YamlNode node, string propertyName)
        => node is YamlScalarNode scalar
            ? scalar.Value ?? string.Empty
            : throw new YamlException($"Property '{propertyName}' expects a scalar string.");

    /// <summary>Reads a boolean from a <see cref="YamlNode"/>.</summary>
    public static bool ReadBool(YamlNode node, string propertyName)
    {
        var text = ReadString(node, propertyName);
        return text switch
        {
            "true" or "True" or "TRUE" => true,
            "false" or "False" or "FALSE" => false,
            _ => throw new YamlException($"Property '{propertyName}' expects a boolean, got '{text}'."),
        };
    }

    /// <summary>Reads an Int32 from a <see cref="YamlNode"/>.</summary>
    public static int ReadInt32(YamlNode node, string propertyName)
    {
        var text = ReadString(node, propertyName);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new YamlException($"Property '{propertyName}' expects an integer, got '{text}'.");
    }

    /// <summary>Reads an Int64 from a <see cref="YamlNode"/>.</summary>
    public static long ReadInt64(YamlNode node, string propertyName)
    {
        var text = ReadString(node, propertyName);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new YamlException($"Property '{propertyName}' expects an Int64, got '{text}'.");
    }

    /// <summary>Reads a UInt64 from a <see cref="YamlNode"/>.</summary>
    public static ulong ReadUInt64(YamlNode node, string propertyName)
    {
        var text = ReadString(node, propertyName);
        return ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new YamlException($"Property '{propertyName}' expects a UInt64, got '{text}'.");
    }

    /// <summary>Reads a Double from a <see cref="YamlNode"/>.</summary>
    public static double ReadDouble(YamlNode node, string propertyName)
    {
        var text = ReadString(node, propertyName);
        return double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new YamlException($"Property '{propertyName}' expects a number, got '{text}'.");
    }

    /// <summary>Reads a Single from a <see cref="YamlNode"/>.</summary>
    public static float ReadSingle(YamlNode node, string propertyName)
    {
        var text = ReadString(node, propertyName);
        return float.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new YamlException($"Property '{propertyName}' expects a number, got '{text}'.");
    }

    /// <summary>Reads a Decimal from a <see cref="YamlNode"/>.</summary>
    public static decimal ReadDecimal(YamlNode node, string propertyName)
    {
        var text = ReadString(node, propertyName);
        return decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new YamlException($"Property '{propertyName}' expects a decimal, got '{text}'.");
    }

    /// <summary>Reads a string from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static string ReadJsonString(JsonElement el, string propertyName) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString()!,
        JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => throw new YamlException($"Property '{propertyName}' expects a scalar string."),
    };

    /// <summary>Reads a boolean from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static bool ReadJsonBool(JsonElement el, string propertyName) => el.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => el.GetString() switch
        {
            "true" or "True" or "TRUE" => true,
            "false" or "False" or "FALSE" => false,
            var text => throw new YamlException($"Property '{propertyName}' expects a boolean, got '{text}'."),
        },
        _ => throw new YamlException($"Property '{propertyName}' expects a boolean."),
    };

    /// <summary>Reads an Int32 from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static int ReadJsonInt32(JsonElement el, string propertyName)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)) return v;
        if (el.ValueKind == JsonValueKind.String
            && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        throw new YamlException($"Property '{propertyName}' expects an integer.");
    }

    /// <summary>Reads an Int64 from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static long ReadJsonInt64(JsonElement el, string propertyName)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v)) return v;
        if (el.ValueKind == JsonValueKind.String
            && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        throw new YamlException($"Property '{propertyName}' expects an Int64.");
    }

    /// <summary>Reads a UInt64 from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static ulong ReadJsonUInt64(JsonElement el, string propertyName)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out var v)) return v;
        if (el.ValueKind == JsonValueKind.String
            && ulong.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        throw new YamlException($"Property '{propertyName}' expects a UInt64.");
    }

    /// <summary>Reads a Double from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static double ReadJsonDouble(JsonElement el, string propertyName)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v)) return v;
        if (el.ValueKind == JsonValueKind.String
            && double.TryParse(el.GetString(), NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out var s)) return s;
        throw new YamlException($"Property '{propertyName}' expects a number.");
    }

    /// <summary>Reads a Single from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static float ReadJsonSingle(JsonElement el, string propertyName)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out var v)) return v;
        if (el.ValueKind == JsonValueKind.String
            && float.TryParse(el.GetString(), NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out var s)) return s;
        throw new YamlException($"Property '{propertyName}' expects a number.");
    }

    /// <summary>Reads a Decimal from a <see cref="JsonElement"/> matching YAML scalar coercion.</summary>
    public static decimal ReadJsonDecimal(JsonElement el, string propertyName)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var v)) return v;
        if (el.ValueKind == JsonValueKind.String
            && decimal.TryParse(el.GetString(), NumberStyles.Number | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out var s)) return s;
        throw new YamlException($"Property '{propertyName}' expects a decimal.");
    }

    /// <summary>Rejects unknown property names with <see cref="YamlException"/> matching YamlDotNet semantics.</summary>
    public static YamlException UnknownProperty(string typeName, string propertyName)
        => new($"Property '{propertyName}' not found on type '{typeName}'.");
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class LoaderJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
