using System.Collections.Immutable;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.BaziAnalysis;

/// <summary>首版保守统计规则，不把等权计数当作命运预测或完整旺衰判断。</summary>
public sealed class BaziAnalysisService(IBaziChartService charts) : IBaziAnalysisService, IDisposable
{
    private static readonly string[] Elements = ["木", "火", "土", "金", "水"];
    private const string Stems = "甲乙丙丁戊己庚辛壬癸";
    private bool _disposed;

    /// <inheritdoc />
    public RuleDescriptor Rules { get; } = new("bazi-analysis.v1", "1.0.0+" + charts.Rules.EngineVersion, charts.Rules.Sources,
        ["五行偏态=显性五行最大与最小计数差", "日主指标=同类与生我显性项数/已知显性总项数；不等同于完整身强身弱",
        "月令候选仅标示月支本气十神，不自动定格", "缺日主或柱不完整时强弱和格局候选为unknown", "不计算用神、流年或医疗/财富/婚姻结论"]);

    /// <inheritdoc />
    public Longe.Metaphysics.Contracts.BaziAnalysis Analyze(Longe.Metaphysics.Contracts.BaziChart chart, bool isDemo = false, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        if (chart.Metadata.Rules.RulesetId != charts.Rules.RulesetId || chart.Metadata.Rules.EngineVersion != charts.Rules.EngineVersion)
            throw new MetaphysicsException("chart-version-conflict", "排盘版本已变化，请使用当前能力重新排盘。");
        if (chart.Metadata.Status == CalculationStatus.Invalid)
            return new(chart.Metadata with { Rules = Rules, CanonicalInputHash = null, CacheKey = null }, [], new(ExplanationStatus.NotRequested, [], null), isDemo);
        var facts = ImmutableArray.CreateBuilder<AnalysisFact>();
        foreach (var count in chart.FiveElements)
            facts.Add(new("element." + count.Name, "显性五行·" + count.Name, count.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), ["bazi.elements"]));
        foreach (var count in chart.TenGods)
            facts.Add(new("god." + count.Name, "十神计数·" + count.Name, chart.DayMaster is null ? "unknown" : count.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), ["bazi.ten-gods"]));
        facts.Add(new("element-spread", "显性五行极差", (chart.FiveElements.Max(c => c.Count) - chart.FiveElements.Min(c => c.Count)).ToString(System.Globalization.CultureInfo.InvariantCulture), ["analysis.spread"]));
        var support = "unknown";
        var pattern = "unknown";
        if (chart.Metadata.Status == CalculationStatus.Complete && chart.DayMaster is { Length: 1 } master && Stems.IndexOf(master[0]) is >= 0 and var stem)
        {
            var element = stem / 2;
            var total = chart.FiveElements.Sum(c => c.Count);
            var supporting = chart.FiveElements.Where(c => c.Name == Elements[element] || c.Name == Elements[(element + 4) % 5]).Sum(c => c.Count);
            support = $"{supporting}/{total}";
            pattern = chart.Pillars.Single(p => p.Position == "month").HiddenStems[0].TenGod + "月令候选（非格局定论）";
        }
        facts.Add(new("day-master-support", "日主同类/生我显性支持项（非完整旺衰）", support, ["analysis.support"]));
        facts.Add(new("month-pattern", "月令本气规则候选", pattern, ["analysis.pattern"]));
        var evidence = chart.Metadata.RuleEvidence.AddRange(new RuleEvidence[]
        {
            new RuleEvidence("analysis.spread", "analysis.visible-spread.v1", ["facts.element-spread"], "五行计数最大值减最小值；不作好坏判断。"),
            new RuleEvidence("analysis.support", "analysis.visible-support.v1", ["facts.day-master-support"], "同类与生我显性五行等权计数除以总计数，仅为可复核指标；完整旺衰尚未支持。"),
            new RuleEvidence("analysis.pattern", "analysis.month-main-qi.v1", ["facts.month-pattern"], "读取月支第一藏干的十神作为候选，不考虑透干、合化和强弱，不作格局定论。")
        });
        // #126：公开分析离开私密边界，不携带出生资料的无盐摘要及派生缓存键。
        return new(chart.Metadata with { Rules = Rules, CanonicalInputHash = null, CacheKey = null, RuleEvidence = evidence },
            facts.ToImmutable(), new(ExplanationStatus.NotRequested, [], null), isDemo);
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}
