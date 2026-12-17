using System.Collections.Immutable;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.BaziChart;

/// <summary>四柱来自 exact calendar generation；本服务只补充显式可复核的干支关系。</summary>
public sealed class BaziChartService(IMetaphysicsCalendar calendar) : IBaziChartService, IDisposable
{
    private const string Stems = "甲乙丙丁戊己庚辛壬癸";
    private static readonly string[] Elements = ["木", "火", "土", "金", "水"];
    private static readonly int[] BranchElements = [4, 2, 0, 0, 2, 1, 1, 2, 3, 3, 2, 4];
    private static readonly int[][] Hidden = [[9], [5, 9, 7], [0, 2, 4], [1], [4, 1, 9], [2, 4, 6], [3, 5], [5, 3, 1], [6, 8, 4], [7], [4, 7, 3], [8, 0]];
    private static readonly string[] Gods = ["比肩", "劫财", "食神", "伤官", "偏财", "正财", "七杀", "正官", "偏印", "正印"];
    private bool _disposed;

    /// <inheritdoc />
    public RuleDescriptor Rules { get; } = new("bazi.v1", "1.0.0+" + calendar.Rules.EngineVersion,
        calendar.Rules.Sources, ["历法采用calendar.v1", "藏干采用本中余气固定表；不赋权", "五行仅计显性四干四支，每项等权",
        "十神计非日主天干与全部藏干，每项等权；同异阴阳和生克五行判定", "未知柱不补，日主不确定时十神为空"]);

    /// <inheritdoc />
    public Longe.Metaphysics.Contracts.BaziChart Calculate(BirthProfile profile, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        if (calendar.Rules.RulesetId != "calendar.v1")
            throw new MetaphysicsException("unsupported-calendar-rules", "当前历法规则尚未被八字引擎支持。");
        var facts = calendar.Calculate(profile, cancellation);
        var master = facts.DayPillar?.StemIndex;
        var pillars = ImmutableArray.CreateBuilder<BaziPillar>();
        foreach (var (position, pillar) in new[] { ("year", facts.YearPillar), ("month", facts.MonthPillar), ("day", facts.DayPillar), ("hour", facts.HourPillar) })
        {
            if (pillar is null) continue;
            pillars.Add(new BaziPillar(position, pillar, Elements[pillar.StemIndex / 2], Elements[BranchElements[pillar.BranchIndex]],
                master is { } day && position != "day" ? TenGod(day, pillar.StemIndex) : null,
                Hidden[pillar.BranchIndex].Select(stem => new HiddenStem(Stems[stem].ToString(), Elements[stem / 2],
                    master is { } index ? TenGod(index, stem) : null)).ToImmutableArray()));
        }
        var elementCounts = Elements.Select(element => new FactCount(element,
            pillars.Count(p => p.StemElement == element) + pillars.Count(p => p.BranchElement == element))).ToImmutableArray();
        var godCounts = Gods.Select(god => new FactCount(god,
            pillars.Count(p => p.TenGod == god) + pillars.Sum(p => p.HiddenStems.Count(stem => stem.TenGod == god)))).ToImmutableArray();
        var evidence = facts.Metadata.RuleEvidence.AddRange(new RuleEvidence[]
        {
            new RuleEvidence("bazi.hidden", "bazi.hidden-stem-table.v1", ["pillars.hiddenStems"], "地支藏干使用固定本中余气表，不作主观权重。"),
            new RuleEvidence("bazi.elements", "bazi.visible-elements.v1", ["fiveElements"], "仅统计已知天干和地支的显性五行，各一票，不重复累计藏干。"),
            new RuleEvidence("bazi.ten-gods", "bazi.relationships.v1", ["tenGods", "pillars.tenGod", "pillars.hiddenStems.tenGod"], "以日主五行生克及阴阳确定十神；日主未知时不计算关系。")
        });
        return new(facts.Metadata with { Rules = Rules, CacheKey = facts.Metadata.CacheKey is { } key ? $"{Rules.RulesetId}:{Rules.EngineVersion}:{key}" : null, RuleEvidence = evidence },
            pillars.ToImmutable(), master is { } value ? Stems[value].ToString() : null, facts.DayAlternatives, elementCounts, godCounts);
    }

    private static string TenGod(int day, int target)
        => Gods[((target / 2 - day / 2 + 5) % 5) * 2 + (day % 2 == target % 2 ? 0 : 1)];

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}
