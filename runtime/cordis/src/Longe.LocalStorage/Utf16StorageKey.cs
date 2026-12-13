using System.Security.Cryptography;

namespace Longe.LocalStorage;

/// <summary>将原始 UTF-16 标识转换为无损 SQL 键或有界文件定位，避免编码替换与大小写合并。</summary>
public static class Utf16StorageKey
{
    private const string Hex = "0123456789ABCDEF";

    /// <summary>每个 code unit 编为四个大写十六进制字符；SQL BINARY 顺序与原串 ordinal 顺序相同。</summary>
    public static string Encode(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        return string.Create(checked(value.Length * 4), value, static (output, raw) =>
        {
            for (var i = 0; i < raw.Length; i++)
                for (var digit = 0; digit < 4; digit++)
                    output[i * 4 + digit] = Hex[(raw[i] >> (12 - digit * 4)) & 15];
        });
    }

    /// <summary>解码规范 SQL 键；非法或非规范介质内容以格式错误向上传播。</summary>
    public static string Decode(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length % 4 != 0)
            throw new FormatException("Invalid UTF-16 storage key length.");
        return string.Create(key.Length / 4, key, static (output, encoded) =>
        {
            for (var i = 0; i < output.Length; i++)
            {
                var unit = 0;
                for (var digit = 0; digit < 4; digit++)
                {
                    var value = Hex.IndexOf(encoded[i * 4 + digit]);
                    if (value < 0) throw new FormatException("Invalid UTF-16 storage key digit.");
                    unit = (unit << 4) | value;
                }
                output[i] = (char)unit;
            }
        });
    }

    /// <summary>对原始 code unit 的大端字节取 SHA-256，生成固定长度 ASCII 文件定位；读取方仍须核对完整身份。</summary>
    public static string Locator(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> block = stackalloc byte[1024];
        for (var offset = 0; offset < value.Length;)
        {
            var count = Math.Min(block.Length / 2, value.Length - offset);
            for (var i = 0; i < count; i++)
            {
                var unit = value[offset + i];
                block[i * 2] = (byte)(unit >> 8);
                block[i * 2 + 1] = (byte)unit;
            }
            hash.AppendData(block[..(count * 2)]);
            offset += count;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
