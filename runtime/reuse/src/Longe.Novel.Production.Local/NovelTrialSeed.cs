using System.Text.RegularExpressions;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 把候选的 <see cref="BookConcept.FirstThreeChapters"/> 渲染成卷纲种子 <c>trial-ch1</c> 的正文（#1125）。
/// </summary>
/// <remarks>
/// <para>
/// 背景：修复前种子是 <c>"# 第一阶段大纲（试写一章）\n\n" + string.Join("\n- ", trialChapters)</c>，
/// 第一条连项目符号都没有，章号全靠模型自己在 <c>firstThreeChapters</c> 里写「第一章：」。
/// 真实试写里那轮模型没写章号，三条事件既没有章号、标题又说「试写一章」，
/// 于是试写章规划把三条都当成第 1 章的内容，一次写完了三章事件。
/// </para>
/// <para>
/// 修复后逐条渲染成带**位置章号**的项目：章号由条目在种子里的次序决定（第一条第 1 章），
/// 不再依赖模型是否写章号；标题写明这是前三章、试写只写第 1 章。
/// 模型已经自带「第一章：」「第1章：」「第 1 章:」这类前缀时先剥掉再统一加章号，不产生双章号。
/// </para>
/// <para>
/// 渲染是纯文本处理（零模型调用）：只动章号前缀，章节事件本身逐字保留。
/// </para>
/// </remarks>
public static class NovelTrialSeed
{
    /// <summary>
    /// 种子块的标题：写明这是**前三章**、试写只写第 1 章（修复前写的是「试写一章」，
    /// 会让模型以为三条事件都是那一章的素材）。
    /// </summary>
    public const string Title = "# 第一阶段大纲（前三章；试写只写第 1 章）";

    /// <summary>
    /// 没有可用章节种子时的单条兜底：base 候选缺失，或 <c>firstThreeChapters</c> 是空数组
    /// （解析器对缺字段也给 <c>[]</c>）。渲染成一条带章号的项目，与正常种子格式一致。
    /// </summary>
    public const string FallbackChapter = "试写章节计划待生成";

    /// <summary>
    /// 条目自带章号前缀的形态：可选的列表符号 + 「第 &lt;中文或阿拉伯数字&gt; 章」+ 分隔符。
    /// </summary>
    /// <remarks>
    /// 分隔符（冒号/顿号/逗号/句点/句号/右括号，全角或半角）或空白是**必需**的：`第一章风起` 这种
    /// 「章」字后面直接接正文的写法不剥，避免把章节标题本身吃掉。
    /// </remarks>
    private static readonly Regex ChapterNumberPrefix = new(
        @"\A[\s\u3000]*(?:[-*•·][\s\u3000]*)?"
        + @"第[\s\u3000]*[0-9０-９一二三四五六七八九十两零〇百]+[\s\u3000]*章"
        + @"(?:[\s\u3000]*[:：、，,．.。)）】\]］][\s\u3000]*|[\s\u3000]+)",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 剥掉条目自带的章号前缀（`第一章：`、`第1章：`、`第 1 章:`、`- 第二章：` 等）。
    /// </summary>
    /// <param name="chapter">一条章纲原文。</param>
    /// <returns>去掉前缀后的正文；没有可识别前缀时原样返回。</returns>
    public static string StripChapterNumber(string chapter)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        return ChapterNumberPrefix.Replace(chapter, string.Empty, 1);
    }

    /// <summary>
    /// 把章节种子渲染成 <c>trial-ch1</c> 块的正文：标题 + 逐条带位置章号的项目。
    /// </summary>
    /// <param name="chapters">
    /// 章节种子（通常是 <see cref="BookConcept.FirstThreeChapters"/>；没有可用条目时调用方传单条
    /// <see cref="FallbackChapter"/>）。顺序即章号顺序。
    /// </param>
    /// <returns>渲染后的 Markdown 正文；条目数与入参一致，每条以唯一的「第 i 章：」开头。</returns>
    public static string Render(IReadOnlyList<string> chapters)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        var items = chapters.Select((chapter, index) =>
            $"- 第 {index + 1} 章：{StripChapterNumber(chapter)}");
        return Title + "\n\n" + string.Join('\n', items);
    }
}
