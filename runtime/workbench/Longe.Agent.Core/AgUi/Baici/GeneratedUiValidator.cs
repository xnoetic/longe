using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace Longe.Agent.Core.AgUi;

// R-68, S-100..S-102. This is a local, closed catalog, not a JSON Schema or URL loader.
// Validation is independent of the UI and also applies when reopening a stored answer.
internal static partial class GeneratedUiValidator
{
    private const int MaxBytes = 32 * 1024;
    private static readonly JsonElement Catalog = ReadCatalog();
    private static readonly string CatalogId = Catalog.GetProperty("catalogId").GetString()!;
    private static JsonElement ReadCatalog()
    {
        using var stream = typeof(GeneratedUiValidator).Assembly.GetManifestResourceStream("ui/catalog.json")!;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.Clone();
    }

    // Only fixed diagnostics can travel back to the model. Never quote component ids, data or parser errors.
    private sealed class Invalid(string reason) : Exception(reason);
    private static void Require(bool valid, string message)
    {
        if (!valid) throw new Invalid(message);
    }

    internal static bool TryValidate(JsonElement ui, out string json, out string error)
    {
        json = error = string.Empty;
        try
        {
            Require(ui.ValueKind == JsonValueKind.Object, "请提供单条 createSurface 消息。");
            Require(Encoding.UTF8.GetByteCount(ui.GetRawText()) <= MaxBytes, "界面超过 32 KiB，请减少组件或数据。");
            var obj = Object(Read(ui, 0));
            Keys(obj, ["version", "createSurface"], ["catalogCommit"]);
            Require(obj["version"] is "1.0", "请使用 A2UI 1.0。");
            var surface = Object(obj["createSurface"]);
            Keys(surface, ["surfaceId", "catalogId", "components"], ["dataModel"]);
            Require(Filled(surface["surfaceId"]), "请填写 surfaceId。");
            Require(surface["catalogId"] as string == CatalogId || surface["catalogId"] as string == AgUiBaiciContract.CanonicalCatalogId, "请使用工作台自带的白瓷组件目录。");
            new Check(surface.TryGetValue("dataModel", out var data) ? Object(data) : new Row()).Validate(List(surface["components"]));
            var output = new ArrayBufferWriter<byte>();
            // This string is the payload of a JSON field, never interpolated into markup.
            using (var writer = new Utf8JsonWriter(output, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                ui.WriteTo(writer);
            Require(output.WrittenCount <= MaxBytes, "界面超过 32 KiB，请减少组件或数据。");
            json = Encoding.UTF8.GetString(output.WrittenSpan);
            return true;
        }
        catch (Invalid ex) { error = ex.Message; }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or ArgumentException or FormatException or OverflowException or KeyNotFoundException)
        {
            error = "界面含无效的 JSON、数值或文字。";
        }
        return false;
    }

    private static object? Read(JsonElement element, int depth)
    {
        Require(depth <= 32, "界面数据嵌套太深。");
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var row = new Row(StringComparer.Ordinal);
                foreach (var member in element.EnumerateObject())
                {
                    Require(member.Name != "__proto__", "请去掉非法属性名。");
                    Require(row.TryAdd(member.Name, Read(member.Value, depth + 1)), "请去掉重复的 JSON 字段。");
                }
                return row;
            case JsonValueKind.Array:
                Require(element.GetArrayLength() <= 512, "列表过长，请减少行数。");
                return element.EnumerateArray().Select(x => Read(x, depth + 1)).ToArray();
            case JsonValueKind.String: return element.GetString();
            case JsonValueKind.Number:
                Require(element.TryGetDouble(out var n) && double.IsFinite(n), "请使用有限数值。");
                return n;
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Null: return null;
            default: throw new Invalid("缺少数据。");
        }
    }

    private static Row Object(object? v) => v as Row ?? throw new Invalid("该字段需要 JSON 对象。");
    private static object?[] List(object? v) => v as object?[] ?? throw new Invalid("该字段需要列表。");
    private static string StringValue(object? v) => v as string ?? throw new Invalid("该字段需要文字。");
    private static bool Filled(object? value) => value is string s && !string.IsNullOrWhiteSpace(s);
    private static bool Scalar(object? x) => x is string or double or bool or null;
    private static void Keys(Row item, string[] required, string[]? optional = null)
    {
        Require(required.All(item.ContainsKey), "请按目录补齐必填字段。");
        Require(item.Keys.All(k => required.Contains(k) || optional?.Contains(k) == true), "请去掉目录外的属性或扩展。");
    }

    private static void Id(object? value)
    {
        var name = StringValue(value);
        Require(name.Length > 0 && name.EnumerateRunes().Select((c, i) => c.Value == '_' || Rune.IsLetter(c) ||
            i > 0 && (Rune.IsDigit(c) || Rune.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or
                UnicodeCategory.SpacingCombiningMark or UnicodeCategory.ConnectorPunctuation)).All(valid => valid),
            "组件编号须以字母、汉字或下划线开头，后续可用数字。");
    }

    // Check the small vocabulary used by the embedded catalog, including nested table columns,
    // choices, tabs and function arguments. External references are never resolved.
    private static void Shape(JsonElement schema, object? value)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            var key = reference.GetString()!;
            if (key.StartsWith("#/$defs/", StringComparison.Ordinal))
                Shape(Catalog.GetProperty("$defs").GetProperty(key[8..]), value);
            else Common(key[(key.LastIndexOf('/') + 1)..], value);
            return;
        }
        if (schema.TryGetProperty("oneOf", out var choices))
        {
            // Steps, Select and Choice permit either literal rows or a binding descriptor.
            var option = choices.EnumerateArray().Single(x =>
                (x.TryGetProperty("type", out var t) && t.ValueEquals("array")) == (value is object?[]));
            Shape(option, value);
        }
        if (schema.TryGetProperty("allOf", out var all))
            foreach (var part in all.EnumerateArray()) Shape(part, value);
        if (schema.TryGetProperty("const", out var constant))
            Require(value as string == constant.GetString(), "组件名称或目录不匹配。");
        if (schema.TryGetProperty("enum", out var options))
            Require(options.EnumerateArray().Any(e => e.GetString() == value as string), "请从目录列出的选项中选择。");
        if (!schema.TryGetProperty("type", out var type)) return;
        switch (type.GetString())
        {
            case "object":
                var map = Object(value);
                if (schema.TryGetProperty("required", out var required))
                    foreach (var name in required.EnumerateArray())
                        Require(map.ContainsKey(name.GetString()!), "请按目录补齐组件或函数的必填字段。");
                foreach (var (k, v) in map)
                {
                    if (schema.TryGetProperty("properties", out var props) && props.TryGetProperty(k, out var child))
                        Shape(child, v);
                    else if (schema.TryGetProperty("additionalProperties", out var extra))
                    {
                        Require(extra.ValueKind != JsonValueKind.False, "组件或函数含有目录外的属性。");
                        if (extra.ValueKind == JsonValueKind.Object) Shape(extra, v);
                    }
                }
                break;
            case "array":
                var items = List(value);
                Require(!schema.TryGetProperty("minItems", out var min) || items.Length >= min.GetInt32(), "请补齐列表项。");
                foreach (var item in items) Shape(schema.GetProperty("items"), item);
                break;
            case "string":
                Require(value is string s && (!schema.TryGetProperty("minLength", out var len) || s.Length >= len.GetInt32()), "请按目录填写文字。");
                break;
            case "boolean": Require(value is bool, "这里应填 true 或 false。"); break;
            case "integer":
            case "number":
                Require(value is double d && (type.GetString() != "integer" || double.IsInteger(d)) &&
                    (!schema.TryGetProperty("minimum", out var minValue) || d >= minValue.GetDouble()), "请核对数字的范围或整数要求。");
                break;
            default: throw new Invalid("不支持此属性类型。");
        }
    }

    private static void Common(string name, object? value)
    {
        switch (name)
        {
            case "ComponentId": Id(value); return;
            case "ChildList":
                if (value is object?[] children)
                {
                    Require(children.Length > 0, "容器至少需要一个子组件。");
                    foreach (var child in children) Id(child);
                }
                else
                {
                    var template = Object(value);
                    Keys(template, ["componentId", "path"]);
                    Id(template["componentId"]);
                    StringValue(template["path"]);
                }
                return;
            case "Action":
                var action = Object(value);
                Keys(action, ["event"]);
                var e = Object(action["event"]);
                Keys(e, ["name", "userMessage"], ["context"]);
                if (e.TryGetValue("context", out var data))
                    foreach (var d in Object(data).Values) Common("DynamicValue", d);
                return;
            case "CheckRule":
                var rule = Object(value);
                Keys(rule, ["condition"], ["message"]);
                if (rule.TryGetValue("message", out var message)) StringValue(message);
                Common("DynamicString", Object(rule["condition"]));
                return;
            case "DynamicString" when value is string: return;
            case "DynamicValue" when value is (string or double or bool or object?[] or null): return;
            case "DynamicValue":
            case "DynamicString":
            case "DataBinding":
                var binding = Object(value);
                if (binding.ContainsKey("@path") || name == "DataBinding")
                {
                    Keys(binding, ["@path"]);
                    StringValue(binding["@path"]);
                }
                else if (binding.TryGetValue("@call", out var call))
                {
                    Keys(binding, ["@call", "args"], ["catalogId"]);
                    Require(!binding.TryGetValue("catalogId", out var source) || source as string == CatalogId, "函数只能来自本地目录。");
                    Require(Catalog.GetProperty("functions").TryGetProperty(StringValue(call), out var function), "目录中没有这个函数。");
                    Shape(function, binding);
                }
                else Require(name == "DynamicValue" && binding.Keys.All(k => !k.StartsWith('@') || k.StartsWith("@@",StringComparison.Ordinal)),
                    "请填写数据路径或目录中的函数。");
                return;
            default: throw new Invalid("不支持此字段。");
        }
    }
}
