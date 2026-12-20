using System.Collections.Immutable;
using Longe.Metaphysics.Contracts;

namespace LongePlugins.ZiweiChart;

/// <summary>固定 ziwei.v1：命身宫、纳音五行局、十四主星、四辅曜与生年四化；不作吉凶解释。</summary>
public sealed class ZiweiChartService(IMetaphysicsCalendar calendar) : IZiweiChartService, IDisposable
{
    private const string Stems = "甲乙丙丁戊己庚辛壬癸";
    private const string Branches = "子丑寅卯辰巳午未申酉戌亥";
    private static readonly string[] Palaces = ["命宫", "兄弟", "夫妻", "子女", "财帛", "疾厄", "迁移", "交友", "官禄", "田宅", "福德", "父母"];
    private static readonly int[] NaYinBureaus = [4, 6, 3, 5, 4, 6, 2, 5, 4, 3, 2, 5, 6, 3, 2, 4, 6, 3, 5, 4, 6, 2, 5, 4, 3, 2, 5, 6, 3, 2];
    private static readonly string[][] Mutagens = [
        ["廉贞", "破军", "武曲", "太阳"], ["天机", "天梁", "紫微", "太阴"], ["天同", "天机", "文昌", "廉贞"],
        ["太阴", "天同", "天机", "巨门"], ["贪狼", "太阴", "右弼", "天机"], ["武曲", "贪狼", "天梁", "文曲"],
        ["太阳", "武曲", "太阴", "天同"], ["巨门", "太阳", "文曲", "文昌"], ["天梁", "紫微", "左辅", "武曲"], ["破军", "巨门", "太阴", "贪狼"]];
    private bool _disposed;

    /// <inheritdoc />
    // #126：Sources 列出传统排盘口诀与公开规则文档参考（不含从 iztro 移植的代码）。
    public RuleDescriptor Rules { get; } = new("ziwei.v1", "1.0.0+" + calendar.Rules.EngineVersion,
        ["https://ziwei.x-haose.com/en/docs/guide/concepts/how-it-works", "https://github.com/SylarLong/iztro/tree/v2.5.8"],
        ["农历年干起宫干与生年四化；不借用八字立春年干", "寅起正月顺月逆时安命、顺时安身", "命宫干支纳音定局",
        "生日补足局数整除：商从寅起，补数偶进奇退安紫微；天府镜像", "闰月全月按本月，不借下月；子初采用calendar.v1日界",
        "十四主星与文昌文曲左右辅弼；不支持其他辅煞、流年或大限", "四化表固定甲廉破武阳、乙机梁紫阴、丙同机昌廉、丁阴同机巨、戊贪阴弼机、己武贪梁曲、庚阳武阴同、辛巨阳曲昌、壬梁紫辅武、癸破巨阴贪"]);

    /// <inheritdoc />
    public ZiweiCalculation Calculate(BirthProfile profile, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellation.ThrowIfCancellationRequested();
        if (calendar.Rules.RulesetId != "calendar.v1")
            throw new MetaphysicsException("unsupported-calendar-rules", "当前历法规则尚未被紫微引擎支持。");
        var calendarFacts = calendar.Calculate(profile, cancellation);
        // #126：公开紫微盘离开私密边界，不携带出生资料的无盐摘要及派生缓存键。
        var metadata = calendarFacts.Metadata with { Rules = Rules, CanonicalInputHash = null, CacheKey = null };
        if (calendarFacts.ChartLunarDate is not { } lunar || calendarFacts.HourPillar is not { } hour)
            return new(new(metadata, null, null, null, []), calendarFacts.LunarDate);
        if (lunar.IsLeapMonth)
            metadata = metadata with { Diagnostics = metadata.Diagnostics.Add(new("leap-month-same-month", "isLeapMonth", DiagnosticSeverity.Warning, "ziwei.v1 闰月全月按本月安宫，不借下月。", "如需另一流派，请等待独立版本，不混用规则。")) };
        var yearStem = Mod(lunar.Year - 4, 10);
        var life = Mod(lunar.Month + 1 - hour.BranchIndex, 12);
        var body = Mod(lunar.Month + 1 + hour.BranchIndex, 12);
        int PalaceStem(int branch) => (yearStem % 5 * 2 + 2 + Mod(branch - 2, 12)) % 10;
        var cycle = Enumerable.Range(0, 60).Single(value => value % 10 == PalaceStem(life) && value % 12 == life);
        var bureau = NaYinBureaus[cycle / 2];
        var padding = Mod(-lunar.Day, bureau);
        var ziwei = Mod((lunar.Day + padding) / bureau - 1 + (padding % 2 == 0 ? padding : -padding) + 2, 12);
        var tianfu = Mod(4 - ziwei, 12);
        var stars = Enumerable.Range(0, 12).Select(_ => new List<ZiweiStar>()).ToArray();
        void Add(string name, int branch)
        {
            var transformation = Array.IndexOf(Mutagens[yearStem], name);
            stars[Mod(branch, 12)].Add(new(name, name, transformation < 0 ? null : new[] { "化禄", "化权", "化科", "化忌" }[transformation]));
        }
        foreach (var (name, offset) in new[] { ("紫微", 0), ("天机", -1), ("太阳", -3), ("武曲", -4), ("天同", -5), ("廉贞", -8) }) Add(name, ziwei + offset);
        foreach (var (name, offset) in new[] { ("天府", 0), ("太阴", 1), ("贪狼", 2), ("巨门", 3), ("天相", 4), ("天梁", 5), ("七杀", 6), ("破军", 10) }) Add(name, tianfu + offset);
        Add("文昌", 10 - hour.BranchIndex);
        Add("文曲", 4 + hour.BranchIndex);
        Add("左辅", 4 + lunar.Month - 1);
        Add("右弼", 10 - lunar.Month + 1);
        var palaces = Enumerable.Range(0, 12).Select(branch => new ZiweiPalace(branch, Branches[branch].ToString(), Stems[PalaceStem(branch)].ToString(),
            Palaces[Mod(life - branch, 12)], branch == life, branch == body, stars[branch].ToImmutableArray())).ToImmutableArray();
        metadata = metadata with
        {
            RuleEvidence = metadata.RuleEvidence.AddRange(new RuleEvidence[]
        {
            new RuleEvidence("ziwei.palaces", "ziwei.life-body-na-yin.v1", ["lifePalace", "bodyPalace", "fiveElementBureau", "palaces"], "农历月时定命身；五虎遁宫干配纳音局；十二宫逆布。"),
            new RuleEvidence("ziwei.stars", "ziwei.fourteen-stars.v1", ["palaces.stars"], "补数奇退偶进起紫微，天府对称，按固定偏移安十四主星；文昌文曲按时、左右辅弼按月。"),
            new RuleEvidence("ziwei.mutagens", "ziwei.year-stem-mutagens.v1", ["palaces.stars.transformation"], "按农历生年干查固定禄权科忌表，不预测吉凶。")
        })
        };
        return new(new(metadata, life, body, bureau, palaces), lunar);
    }

    private static int Mod(int value, int divisor) => (value % divisor + divisor) % divisor;

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}
