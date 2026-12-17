using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>为 typed JSON 边界保留原始 UTF-16 字符串、字典键和嵌入的原始 JSON。</summary>
public static class Utf16Json
{
    /// <summary>按 UTF-16 code unit 与结构语义深度比较两棵 JSON 值树（忽略对象键顺序与空白格式）。</summary>
    public static bool DeepEquals(JsonElement left, JsonElement right)
        => SessionJsonValue.DeepEquals(left, right);

    /// <summary>将已验证 JSON 转为可编辑节点，按 code unit 物化字符串和对象键；重复对象键不可表示。</summary>
    public static JsonNode? ToNode(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null: return null;
            case JsonValueKind.String: return JsonValue.Create(Utf16JsonString.Read(value));
            case JsonValueKind.Array:
                return new JsonArray([.. value.EnumerateArray().Select(ToNode)]);
            case JsonValueKind.Object:
                var result = new JsonObject();
                foreach (var property in value.EnumerateObject())
                    result.Add(Utf16JsonString.ReadName(property), ToNode(property.Value));
                return result;
            default: return JsonValue.Create(value.Clone());
        }
    }

    /// <summary>从 source-generated metadata 的 resolver 建立无损 codec；不启用反射 fallback。</summary>
    public static Utf16JsonCodec<T> CreateCodec<T>(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return new(typeInfo,
            (JsonTypeInfo<T>)CreateOptions(typeInfo.Options, writing: false).GetTypeInfo(typeof(T)),
            (JsonTypeInfo<T>)CreateOptions(typeInfo.Options, writing: true).GetTypeInfo(typeof(T)));
    }

    /// <summary>使用显式 options 建立无损 codec；仅在运行时允许时补齐默认 reflection resolver。</summary>
    public static Utf16JsonCodec<T> CreateCodec<T>(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var source = new JsonSerializerOptions(options);
        source.MakeReadOnly(populateMissingResolver: true);
        return CreateCodec((JsonTypeInfo<T>)source.GetTypeInfo(typeof(T)));
    }

    private static JsonSerializerOptions CreateOptions(JsonSerializerOptions options, bool writing)
    {
        var result = new JsonSerializerOptions(options) { Encoder = CodeUnitEncoder.Instance };
        if (writing)
        {
            // STJ 对 custom converter 的 scalar 也做容器深度门；留一层内部余量，返回前按原始深度验证。
            var depth = options.MaxDepth == 0 ? 64 : options.MaxDepth;
            result.MaxDepth = depth == int.MaxValue ? depth : depth + 1;
        }
        else
        {
            result.Converters.Insert(0, new StringConverter());
            result.Converters.Insert(0, new DictionaryConverterFactory());
        }
        result.Converters.Insert(0, new ElementConverter());
        result.Converters.Insert(0, new DocumentConverter());
        return result;
    }

    private sealed class StringConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => Utf16JsonString.Read(ref reader);

        public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => Utf16JsonString.Read(ref reader);

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WritePropertyName(value);
    }

    private sealed class ElementConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.Clone();
        }

        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options)
            => WriteElement(writer, value, options);
    }

    private sealed class DocumentConverter : JsonConverter<JsonDocument>
    {
        public override JsonDocument Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => JsonDocument.ParseValue(ref reader);

        public override void Write(Utf8JsonWriter writer, JsonDocument value, JsonSerializerOptions options)
            => WriteElement(writer, value.RootElement, options);
    }

    private static void WriteElement(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options)
    {
        ValidateDepth(value, (options.MaxDepth == 0 ? 64 : options.MaxDepth) - writer.CurrentDepth);
        writer.WriteRawValue(value.GetRawText(), skipInputValidation: true);
    }

    internal static void ValidateDepth(JsonElement value, int remaining)
    {
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return;
        if (remaining <= 0) throw new JsonException("JSON exceeds the configured maximum depth.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject()) ValidateDepth(property.Value, remaining - 1);
        }
        else
        {
            foreach (var item in value.EnumerateArray()) ValidateDepth(item, remaining - 1);
        }
    }

    // STJ 的内置字典 reader 在调用 ReadAsPropertyName 之前便 GetString()；必须在此直接读取 key token。
    // 覆盖 typed event/projection 的标准 string-key dictionary 与 AI 的附加属性字典。
    private sealed class DictionaryConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type type)
            => type == typeof(AdditionalPropertiesDictionary)
                || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(AdditionalPropertiesDictionary<>)
                || type.IsGenericType && type.GetGenericArguments()[0] == typeof(string)
                && (type.GetGenericTypeDefinition() == typeof(Dictionary<,>)
                    || type.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                    || type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));

        public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options)
        {
            var valueType = type == typeof(AdditionalPropertiesDictionary) ? typeof(object)
                : type.GetGenericTypeDefinition() == typeof(AdditionalPropertiesDictionary<>) ? type.GetGenericArguments()[0]
                : type.GetGenericArguments()[1];
            return (JsonConverter)Activator.CreateInstance(typeof(DictionaryConverter<,>).MakeGenericType(type, valueType))!;
        }
    }

    private sealed class DictionaryConverter<TDictionary, TValue> : JsonConverter<TDictionary>
        where TDictionary : IEnumerable<KeyValuePair<string, TValue>>
    {
        public override TDictionary Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected a JSON object.");
            var aiProperties = type == typeof(AdditionalPropertiesDictionary)
                || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(AdditionalPropertiesDictionary<>);
            var result = new Dictionary<string, TValue>(aiProperties ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var valueType = (JsonTypeInfo<TValue>)options.GetTypeInfo(typeof(TValue));
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (type == typeof(AdditionalPropertiesDictionary))
                        return (TDictionary)(object)new AdditionalPropertiesDictionary((IDictionary<string, object?>)(object)result);
                    if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(AdditionalPropertiesDictionary<>))
                        return (TDictionary)(object)new AdditionalPropertiesDictionary<TValue>(result);
                    return (TDictionary)(object)result;
                }
                var key = Utf16JsonString.Read(ref reader);
                if (!reader.Read()) throw new JsonException("Dictionary value is missing.");
                // 与内置 dictionary 一致采用最后值；event snapshot 的重复键由 SessionJsonValue 拒绝。
                result[key] = JsonSerializer.Deserialize(ref reader, valueType)!;
            }
            throw new JsonException("Dictionary object is incomplete.");
        }

        public override void Write(Utf8JsonWriter writer, TDictionary value, JsonSerializerOptions options)
            => throw new NotSupportedException("The dictionary reader is not a serialization codec.");
    }

    // Utf8JsonWriter 在转为 UTF-8 前调用此 span API；默认 encoder 会先把孤立 surrogate 替换为 U+FFFD。
    private sealed unsafe class CodeUnitEncoder : JavaScriptEncoder
    {
        internal static readonly CodeUnitEncoder Instance = new();
        public override int MaxOutputCharactersPerInputCharacter => 6;
        public override bool WillEncode(int value)
            => value is < ' ' or >= 0x7f or '"' or '\\' or '<' or '>' or '&' or '\'' or '+' or '`';

        public override int FindFirstCharacterToEncode(char* text, int length)
        {
            for (var index = 0; index < length; index++)
                if (WillEncode(text[index])) return index;
            return -1;
        }

        public override bool TryEncodeUnicodeScalar(int value, char* buffer, int length, out int written)
        {
            var text = value > char.MaxValue ? char.ConvertFromUtf32(value) : ((char)value).ToString();
            return Encode(text, new Span<char>(buffer, length), out _, out written) == OperationStatus.Done;
        }

        public override OperationStatus Encode(ReadOnlySpan<char> source, Span<char> destination,
            out int charsConsumed, out int charsWritten, bool isFinalBlock = true)
        {
            charsConsumed = charsWritten = 0;
            foreach (var character in source)
            {
                var length = WillEncode(character) ? 6 : 1;
                if (destination.Length - charsWritten < length) return OperationStatus.DestinationTooSmall;
                if (length == 1) destination[charsWritten++] = character;
                else
                {
                    destination[charsWritten++] = '\\';
                    destination[charsWritten++] = 'u';
                    ((ushort)character).TryFormat(destination.Slice(charsWritten, 4), out _, "X4", CultureInfo.InvariantCulture);
                    charsWritten += 4;
                }
                charsConsumed++;
            }
            return OperationStatus.Done;
        }
    }
}
