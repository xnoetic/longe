namespace Longe.Novel.Core;

/// <summary>
/// 作者风格范文/反例的块标签、块 id 约定与上限（#1121 建议方向 2）。
/// </summary>
/// <remarks>
/// <para>
/// 范文与反例是**作者原话**，和风格校准一样存在创作契约文档里，走同一套块提交与作者意图基线，
/// 因此不新增存储类型、也不需要新的写操作。
/// </para>
/// <para>
/// 只有 <see cref="NovelBlockOwnership.Author"/> 的块才算范文/反例：AI 管理的块即使携带同样的
/// <see cref="NovelBlock.BlockKind"/> 也只是普通基线文本，防止模型自己往契约里塞“范文”。
/// </para>
/// <para>
/// 上限在这里定义并由存储层在提交时校验（服务端权威）；客户端有同一组常量做即时提示，
/// 但提示不是准入——超限提交必须以领域错误被拒。
/// </para>
/// </remarks>
public static class NovelStyleSamples
{
    /// <summary>范文（作者想要的写法）的块标签。</summary>
    public const string SampleKind = "style-sample";

    /// <summary>反例（作者不要的写法）的块标签。</summary>
    public const string CounterKind = "style-counter-sample";

    /// <summary>范文块的 id 前缀（后接 1 起的槽位号）。</summary>
    public const string SampleBlockIdPrefix = "style-sample-";

    /// <summary>反例块的 id 前缀（后接 1 起的槽位号）。</summary>
    public const string CounterBlockIdPrefix = "style-counter-";

    /// <summary>范文最多段数。</summary>
    public const int MaxSamples = 3;

    /// <summary>反例最多段数。</summary>
    public const int MaxCounters = 2;

    /// <summary>单段范文/反例的字数上限。</summary>
    public const int MaxCharacters = 1500;

    /// <summary>
    /// 是否是作者亲手登记的范文/反例。AI 管理块带同一标签时返回 <c>false</c>
    /// （它仍按普通作者基线文本参与硬约束，不是写作样例）。
    /// </summary>
    /// <param name="block">待判定的块。</param>
    /// <returns>真 = 这段文本只用于学写法，不是硬约束也不是情节素材。</returns>
    public static bool IsAuthorMaterial(NovelBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        return block.Ownership == NovelBlockOwnership.Author
            && (string.Equals(block.BlockKind, SampleKind, StringComparison.Ordinal)
                || string.Equals(block.BlockKind, CounterKind, StringComparison.Ordinal));
    }

    /// <summary>
    /// 校验一文档的块集合是否满足范文/反例上限与 id 约定；不满足时返回可读的领域错误文字。
    /// </summary>
    /// <param name="blocks">提交之后该文档的完整块集合（顺序无关）。</param>
    /// <returns>拒绝理由；<c>null</c> = 合法。</returns>
    public static string? Validate(IEnumerable<NovelBlock> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        var samples = 0;
        var counters = 0;
        foreach (var block in blocks)
        {
            if (!IsAuthorMaterial(block))
            {
                continue;
            }

            var isSample = string.Equals(block.BlockKind, SampleKind, StringComparison.Ordinal);
            var prefix = isSample ? SampleBlockIdPrefix : CounterBlockIdPrefix;
            var label = isSample ? "范文" : "反例";
            if (!block.BlockId.StartsWith(prefix, StringComparison.Ordinal))
            {
                return $"{label}块的 id 必须形如 {prefix}<n>（实际 {block.BlockId}）";
            }

            if (block.Text.Length > MaxCharacters)
            {
                return $"{label}「{block.BlockId}」超过 {MaxCharacters} 字（实际 {block.Text.Length} 字）";
            }

            if (isSample)
            {
                samples++;
            }
            else
            {
                counters++;
            }
        }

        if (samples > MaxSamples)
        {
            return $"范文最多 {MaxSamples} 段（实际 {samples} 段）";
        }

        if (counters > MaxCounters)
        {
            return $"反例最多 {MaxCounters} 段（实际 {counters} 段）";
        }

        return null;
    }
}
