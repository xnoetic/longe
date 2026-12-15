namespace Longe.Core;

/// <summary>
/// dsh util/output-retention <c>truncateWithoutSplittingSurrogatePair</c>（#4827）：
/// 按 UTF-16 code unit 截断且不在代理对中间切刀——保头时丢弃末尾孤立 high
/// surrogate，保尾时丢弃开头孤立 low surrogate（结果可能短 1 个 code unit）。
/// 输入中原有的孤立代理项不被修复。
/// </summary>
public static class SurrogateSafeClip
{
    /// <summary>保留头部至多 <paramref name="maxChars"/> 个 code unit。</summary>
    public static string KeepHead(string text, int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        if (text.Length <= maxChars)
        {
            return text;
        }

        var end = maxChars;
        while (end > 0 && char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }

        return text[..end];
    }

    /// <summary>保留尾部至多 <paramref name="maxChars"/> 个 code unit。</summary>
    public static string KeepTail(string text, int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        if (text.Length <= maxChars)
        {
            return text;
        }

        var start = text.Length - maxChars;
        while (start < text.Length && char.IsLowSurrogate(text[start]))
        {
            start++;
        }

        return text[start..];
    }
}
