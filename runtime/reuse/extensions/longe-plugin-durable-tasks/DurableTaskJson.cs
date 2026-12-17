using System.Text.Json;

namespace LongePlugins.DurableTasks;

/// <summary>规范化 JSON 序列化：对象属性按名排序递归重写，消除键序歧义（输入哈希与进展判定共用）。</summary>
internal static class DurableTaskJson
{
    /// <summary>规范化序列化为 UTF-8 字节。</summary>
    public static byte[] Canonicalize(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonical(writer, element);
        }

        return stream.ToArray();
    }

    /// <summary>规范化序列化为字符串。</summary>
    public static string CanonicalizeToString(JsonElement element)
        => System.Text.Encoding.UTF8.GetString(Canonicalize(element));

    /// <summary>边界拷贝：读侧/写侧一律给独立副本。</summary>
    public static JsonElement Detach(JsonElement element) => element.Clone();

    /// <summary>detached <see cref="JsonElement"/> 语义相等判定。</summary>
    public static bool ElementEquals(JsonElement? left, JsonElement? right)
    {
        if (left is null || right is null)
        {
            return left is null == right is null;
        }

        return CanonicalizeToString(left.Value) == CanonicalizeToString(right.Value);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject()
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
