namespace Longe.Novel.Production.Local;

/// <summary>
/// 从候选概念的 <c>protagonist</c> 文本里提取主角姓名，并在卷纲种子里做**确定性**姓名替换（#1119）。
/// </summary>
/// <remarks>
/// <para>
/// 背景：开书选向允许混搭（<see cref="DirectionChoice.BaseConceptId"/> 取主方案，
/// <see cref="DirectionChoice.ProtagonistFrom"/> 单独取人物）。种子卷纲仍来自 base 候选的
/// <see cref="BookConcept.FirstThreeChapters"/>，于是种子里写着 base 候选的主角姓名，
/// 而 <c>protagonist-sheet</c> 写着被采用候选的主角姓名——真实试写里第一、二章章纲因此
/// 都自报 <c>directionImpact=major</c>，四章的 coverageGaps 都挂着同一条“主角姓名冲突”。
/// </para>
/// <para>
/// 这里只做**零模型调用**的文本处理：候选文本通常以姓名开头（“陈默，43岁，……”），
/// 取第一个分隔符（逗号/顿号/括号/冒号/句号/空白等）之前的片段当姓名；
/// 为空、过长（超过 <see cref="MaxLength"/> 字）或含数字时视为**提取失败**——
/// 失败时绝不猜姓名，调用方保持种子原样并把它写成作者待决项。
/// </para>
/// <para>
/// 替换是逐字符串的 ordinal 替换，只改姓名本身，不改写章节事件；姓名之外的同名子串
/// （例如另一个角色的名字里恰好包含该姓名）也会被一起替换，这是刻意接受的近似：
/// 宁可让作者在待决项里核对，也不引入模型判断。
/// </para>
/// </remarks>
public static class NovelProtagonistName
{
    /// <summary>姓名可能的最长字数（复姓 + 双名上限；超出视为“这段不是姓名”）。</summary>
    public const int MaxLength = 8;

    /// <summary>姓名与后续描述之间的分隔符（中英文标点、括号与各类空白）。</summary>
    private static readonly char[] Separators =
    [
        '，', ',', '、', '；', ';', '：', ':', '（', '(', '）', ')', '【', '】', '[', ']',
        '。', '.', '！', '!', '？', '?', '—', '–', '/', '～', '~', '·', '　', ' ', '\t', '\n', '\r',
    ];

    /// <summary>
    /// 尝试从候选的主角描述里提取姓名。
    /// </summary>
    /// <param name="protagonist">候选的 <see cref="BookConcept.Protagonist"/> 原文。</param>
    /// <param name="name">提取成功时的姓名；失败时为空串。</param>
    /// <returns>提取成功为 <c>true</c>；为空、过长或含数字时为 <c>false</c>（不猜）。</returns>
    public static bool TryExtract(string? protagonist, out string name)
    {
        name = string.Empty;
        if (string.IsNullOrWhiteSpace(protagonist))
        {
            return false;
        }

        var trimmed = protagonist.Trim();
        var stop = trimmed.IndexOfAny(Separators);
        var candidate = (stop < 0 ? trimmed : trimmed[..stop]).Trim();
        if (candidate.Length is 0 or > MaxLength)
        {
            return false;
        }

        if (candidate.Any(char.IsDigit))
        {
            return false;
        }

        name = candidate;
        return true;
    }

    /// <summary>
    /// 把章纲种子里的 <paramref name="from"/> 逐字替换为 <paramref name="to"/>。
    /// </summary>
    /// <param name="chapters">种子章纲（原文不改）。</param>
    /// <param name="from">要替换的姓名（base 候选的主角）。</param>
    /// <param name="to">替换成的姓名（被采用的主角）。</param>
    /// <returns>
    /// 任一侧为空或两者相同时**原样返回入参**（非混搭/同名时输出与替换前逐字节一致）。
    /// </returns>
    public static IReadOnlyList<string> ReplaceInChapters(
        IReadOnlyList<string> chapters, string from, string to)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) ||
            string.Equals(from, to, StringComparison.Ordinal))
        {
            return chapters;
        }

        return [.. chapters.Select(chapter => chapter.Replace(from, to, StringComparison.Ordinal))];
    }
}
