namespace Longe.Novel.Core;

/// <summary>
/// 模型输出载荷提取：去掉首尾空白，并在整段文本恰好被**一层**外围代码围栏包住时取围栏内文本。
/// </summary>
/// <remarks>
/// <para>
/// 真实模型（DeepSeek 一类）经常把 JSON 包在 ```` ```json ```` 围栏里。围栏不是内容的一部分，
/// 但直接按原文反序列化会把“合格的 JSON”判成“不可解析”，于是关卡、正文信封、传记提取各自
/// 得出错误结论。这里只认“整段被一层围栏包住”这一种形状：
/// </para>
/// <list type="bullet">
/// <item>首行整体是围栏开场（```` ``` ```` 或 ```` ```lang ````，语言标记里不含反引号与空白）；</item>
/// <item>末行整体是闭合围栏 ```` ``` ````。</item>
/// </list>
/// <para>
/// 其余形状（围栏夹在说明文字中间、多层围栏、缺闭合围栏、围栏后有尾随文字）一律原样返回，
/// 让上层按“不是可解析的 JSON”处理，而不是去猜哪一段才该被解析。
/// </para>
/// </remarks>
public static class NovelPayload
{
    /// <summary>提取可解析载荷；没有整段外围围栏时返回去空白的原文。</summary>
    /// <param name="text">模型原始输出（可为 null）。</param>
    public static string Extract(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0 || !IsFenceOpening(trimmed[..firstNewline].TrimEnd('\r')))
        {
            return trimmed;
        }

        var body = trimmed[(firstNewline + 1)..].TrimEnd();
        var lastNewline = body.LastIndexOf('\n');
        var closing = lastNewline < 0 ? body : body[(lastNewline + 1)..];
        if (!string.Equals(closing.TrimEnd('\r').Trim(), "```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        return (lastNewline < 0 ? string.Empty : body[..lastNewline]).Trim();
    }

    private static bool IsFenceOpening(string line)
    {
        if (!line.StartsWith("```", StringComparison.Ordinal))
        {
            return false;
        }

        var info = line[3..].Trim();
        return info.IndexOf('`') < 0 && !info.Any(char.IsWhiteSpace);
    }
}
