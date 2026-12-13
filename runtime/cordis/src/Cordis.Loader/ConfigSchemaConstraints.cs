using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;

namespace Cordis.Loader;

/// <summary>
/// DataAnnotations 校验特性 → JSON Schema 约束的唯一映射（Range / StringLength /
/// MinLength / MaxLength（数组为 minItems / maxItems）/ RegularExpression /
/// AllowedValues → enum）。组合加载投影与工作台 schema 导出共用，保证两处宣告的约束
/// 与写入时 <see cref="ConfigValidation"/> 实际执行的一致。
/// </summary>
internal static class ConfigSchemaConstraints
{
    /// <summary>把 <paramref name="property"/> 上的校验特性写进 <paramref name="schema"/>。</summary>
    /// <param name="property">config 属性。</param>
    /// <param name="schema">该属性的（非包装）schema 节点。</param>
    /// <param name="omitted">约束无法投影时收到原因；为 null 则静默省略。</param>
    public static void Apply(PropertyInfo property, JsonObject schema, Action<string>? omitted = null)
    {
        var isArray = SchemaType(schema) == "array";
        foreach (var attribute in property.GetCustomAttributes<ValidationAttribute>())
        {
            switch (attribute)
            {
                case RangeAttribute range:
                    WriteNumber(schema, "minimum", range.Minimum, omitted);
                    WriteNumber(schema, "maximum", range.Maximum, omitted);
                    break;
                case StringLengthAttribute length:
                    schema["maxLength"] = length.MaximumLength;
                    if (length.MinimumLength > 0)
                    {
                        schema["minLength"] = length.MinimumLength;
                    }

                    break;
                case MinLengthAttribute minLength:
                    schema[isArray ? "minItems" : "minLength"] = minLength.Length;
                    break;
                case MaxLengthAttribute maxLength:
                    schema[isArray ? "maxItems" : "maxLength"] = maxLength.Length;
                    break;
                case RegularExpressionAttribute { Pattern: { Length: > 0 } pattern }:
                    schema["pattern"] = pattern;
                    break;
                case AllowedValuesAttribute allowed:
                    schema["enum"] = new JsonArray(allowed.Values.Select(ToJsonValue).ToArray());
                    break;
            }
        }
    }

    /// <summary>schema 的非 null 类型名；兼容 <c>"type": ["array", "null"]</c> 形态。</summary>
    public static string? SchemaType(JsonObject schema)
        => schema["type"] switch
        {
            JsonArray types => types
                .Select(item => item is JsonValue value && value.TryGetValue<string>(out var name) ? name : null)
                .FirstOrDefault(name => name is not null and not "null"),
            JsonValue value when value.TryGetValue<string>(out var name) => name,
            _ => null,
        };

    private static void WriteNumber(JsonObject schema, string key, object? value, Action<string>? omitted)
    {
        var converted = value switch
        {
            int or long or double or float or decimal or short or byte
                or sbyte or ushort or uint or ulong => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            string text when double.TryParse(
                text,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) => parsed,
            _ => (double?)null,
        };
        if (converted is { } number)
        {
            schema[key] = number;
        }
        else
        {
            omitted?.Invoke("range bound is not numeric; constraint omitted");
        }
    }

    private static JsonNode? ToJsonValue(object? value)
    {
        return value switch
        {
            null => null,
            bool b => JsonValue.Create(b),
            byte b => JsonValue.Create(b),
            sbyte sb => JsonValue.Create(sb),
            short s => JsonValue.Create(s),
            ushort us => JsonValue.Create(us),
            int i => JsonValue.Create(i),
            uint ui => JsonValue.Create(ui),
            long l => JsonValue.Create(l),
            ulong ul => JsonValue.Create(ul),
            float f => JsonValue.Create(f),
            double d => JsonValue.Create(d),
            decimal dec => JsonValue.Create(dec),
            string str => JsonValue.Create(str),
            char c => JsonValue.Create(c.ToString()),
            _ => JsonValue.Create(value.ToString()),
        };
    }
}
