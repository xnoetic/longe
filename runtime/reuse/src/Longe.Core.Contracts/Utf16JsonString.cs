using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

/// <summary>按 UTF-16 code unit 往返 JSON 字符串，包括 JavaScript 允许的孤立 surrogate。</summary>
public static class Utf16JsonString
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>读取已通过 JSON 语法校验的字符串，不把孤立 surrogate 替换为 U+FFFD。</summary>
    /// <param name="value">字符串节点。</param>
    /// <returns>原始 UTF-16 字符串。</returns>
    public static string Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("JSON value must be a string.");

        // GetString() 将 surrogate 配对视为前提；JSON 的 \uXXXX 则表示单个 code unit。
        var raw = value.GetRawText();
        return Unescape(raw.AsSpan(1, raw.Length - 2));
    }

    /// <summary>读取 reader 当前的字符串或对象键；保留转义中的每个 UTF-16 code unit。</summary>
    public static string Read(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName))
            throw new JsonException("JSON token must be a string or property name.");

        try
        {
            var raw = reader.HasValueSequence
                ? StrictUtf8.GetString(reader.ValueSequence.ToArray())
                : StrictUtf8.GetString(reader.ValueSpan);
            return reader.ValueIsEscaped ? Unescape(raw) : raw;
        }
        catch (DecoderFallbackException exception)
        {
            throw new JsonException("JSON string contains invalid UTF-8.", exception);
        }
    }

    /// <summary>读取对象键；JsonProperty.Name 的 Unicode scalar 解码不能表示孤立 surrogate。</summary>
    public static string ReadName(JsonProperty property)
    {
        try { return property.Name; }
        catch (InvalidOperationException) { }
        // 常规名称不复制整个 property 的值；仅 STJ 无法解码时读取原始片段。
        var raw = property.ToString().AsSpan();
        var end = 1;
        while (raw[end] != '"')
        {
            if (raw[end] == '\\') end++;
            end++;
        }
        return Unescape(raw[1..end]);
    }

    private static string Unescape(ReadOnlySpan<char> raw)
    {
        var result = new StringBuilder(raw.Length);
        for (var index = 0; index < raw.Length; index++)
        {
            var character = raw[index];
            if (character != '\\')
            {
                result.Append(character);
                continue;
            }

            character = raw[++index];
            if (character == 'u')
            {
                result.Append((char)ushort.Parse(raw.Slice(index + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                index += 4;
            }
            else
            {
                result.Append(character switch
                {
                    '"' => '"',
                    '\\' => '\\',
                    '/' => '/',
                    'b' => '\b',
                    'f' => '\f',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => throw new JsonException("Invalid JSON string escape."),
                });
            }
        }

        return result.ToString();
    }

    /// <summary>生成带引号的 JSON 字符串；转义每个非 ASCII code unit，避免 UTF-8 编码替换。</summary>
    /// <param name="value">要保真的原始字符串。</param>
    /// <returns>合法的 ASCII JSON 字符串字面量。</returns>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var result = new StringBuilder(value.Length + 2).Append('"');
        foreach (var character in value)
        {
            if (character is '"' or '\\')
                result.Append('\\').Append(character);
            else if (character is < ' ' or >= '\x7f')
                result.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            else
                result.Append(character);
        }
        return result.Append('"').ToString();
    }
}
