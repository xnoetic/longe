namespace Longe.Novel.Context;

using Longe.Novel.Core;

/// <summary>
/// 一份作者基线文档切分出来的分段材料（#1121）。
/// </summary>
/// <param name="ConstraintBlocks">
/// 仍然作为作者硬约束的块文本，**保持原顺序、原文字**（含 <c>style-calibration</c> 这类普通作者块）。
/// </param>
/// <param name="StyleSamples">作者范文正文（按原顺序）。</param>
/// <param name="StyleCounters">作者给的反例正文（按原顺序）。</param>
public sealed record NovelBaselineSections(
    IReadOnlyList<string> ConstraintBlocks,
    IReadOnlyList<string> StyleSamples,
    IReadOnlyList<string> StyleCounters);

/// <summary>
/// 作者基线块到上下文分段的纯映射（#1121）。对应形式化模型
/// <c>formal/lean/LongeFormal/Novel/StyleSamples.lean</c>。
/// </summary>
/// <remarks>
/// <para>
/// 规则只有两条：
/// 1. 只有**作者管理**且 <see cref="NovelBlock.BlockKind"/> 是范文/反例的块才是写作样例
///    （判定与 <see cref="NovelStyleSamples.IsAuthorMaterial"/> 同源，AI 块带同标签不算）；
/// 2. 写作样例只在起草/修订目的出现——章纲（<see cref="NovelContextPurpose.AuthorPlanning"/>）
///    与审校（<see cref="NovelContextPurpose.Review"/>）都拿不到它们，避免把范文抄成“文风戒律”
///    或把样例当证据。
/// </para>
/// <para>
/// 没有写作样例时，<see cref="ConstraintBlocks"/> 与修复前逐字节相同（同一顺序、同一文字），
/// 因此编译出的 <c>AuthorConstraint</c> 分段不变。
/// </para>
/// </remarks>
public static class NovelBaselineSectionMap
{
    /// <summary>该目的下是否把范文/反例作为独立分段提供。</summary>
    /// <param name="purpose">上下文编译目的。</param>
    /// <returns>真 = 起草/修订（<see cref="NovelContextPurpose.DraftScene"/>）。</returns>
    public static bool IncludesStyleMaterials(NovelContextPurpose purpose)
        => purpose == NovelContextPurpose.DraftScene;

    /// <summary>
    /// 把一份作者基线文档的块切成「硬约束块 / 范文 / 反例」。
    /// </summary>
    /// <param name="purpose">本次编译目的（决定是否提供范文/反例）。</param>
    /// <param name="blocks">该基线修订的全部块（原顺序）。</param>
    /// <returns>三段材料；顺序与文字都按原块保留。</returns>
    public static NovelBaselineSections Split(NovelContextPurpose purpose, IReadOnlyList<NovelBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        var constraints = new List<string>(blocks.Count);
        var samples = new List<string>();
        var counters = new List<string>();
        var includeStyle = IncludesStyleMaterials(purpose);
        foreach (var block in blocks)
        {
            if (!NovelStyleSamples.IsAuthorMaterial(block))
            {
                constraints.Add(block.Text);
                continue;
            }

            if (!includeStyle)
            {
                // 章纲/审校都不需要写作样例：既不进硬约束，也不作为分段塞进包里。
                continue;
            }

            if (string.Equals(block.BlockKind, NovelStyleSamples.SampleKind, StringComparison.Ordinal))
            {
                samples.Add(block.Text);
            }
            else
            {
                counters.Add(block.Text);
            }
        }

        return new NovelBaselineSections(constraints, samples, counters);
    }
}
