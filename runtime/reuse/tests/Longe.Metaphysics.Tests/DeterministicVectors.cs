using System.Text.Json;
using Longe.Metaphysics.Contracts;
using LongePlugins.BaziAnalysis;
using LongePlugins.BaziChart;
using LongePlugins.MetaphysicsCalendar;
using LongePlugins.ZiweiChart;

namespace Longe.Metaphysics.Tests;

public sealed class DeterministicVectors
{
    internal static BirthProfile Demo => new(2024, 2, 10, "Asia/Shanghai", Hour: 12, Precision: BirthPrecision.Minute, Longitude: 120m);

    [Fact]
    public void Bazi_fixed_hand_calculated_vector_includes_hidden_stems_gods_and_visible_counts()
    {
        using var calendar = new CalendarService();
        using var charts = new BaziChartService(calendar);
        var chart = charts.Calculate(Demo);
        Assert.Equal(CalculationStatus.Complete, chart.Metadata.Status);
        Assert.Null(chart.Metadata.CanonicalInputHash);
        Assert.Null(chart.Metadata.CacheKey);
        Assert.Equal(["甲辰", "丙寅", "甲辰", "庚午"], chart.Pillars.Select(p => p.GanZhi.Stem + p.GanZhi.Branch));
        Assert.Equal("甲", chart.DayMaster);
        Assert.Equal([3, 2, 2, 1, 0], chart.FiveElements.Select(count => count.Count));
        Assert.Equal([2, 2, 2, 1, 3, 1, 1, 0, 0, 2], chart.TenGods.Select(count => count.Count));
        Assert.Equal(["戊", "乙", "癸"], chart.Pillars[0].HiddenStems.Select(stem => stem.Stem));
        Assert.Equal(["偏财", "劫财", "正印"], chart.Pillars[0].HiddenStems.Select(stem => stem.TenGod));
        Assert.Equal(["甲", "丙", "戊"], chart.Pillars[1].HiddenStems.Select(stem => stem.Stem));
        Assert.Equal("七杀", chart.Pillars[3].TenGod);
        Assert.All(chart.Metadata.RuleEvidence, evidence => Assert.NotEmpty(evidence.RuleId));
        var unknown = charts.Calculate(Demo with { Hour = null, Precision = BirthPrecision.Day });
        Assert.Equal(CalculationStatus.Incomplete, unknown.Metadata.Status);
        Assert.Null(unknown.DayMaster);
        Assert.DoesNotContain(unknown.Pillars, p => p.Position == "hour");
        Assert.All(unknown.TenGods, count => Assert.Equal(0, count.Count));
    }

    [Fact]
    public void Analysis_fixed_vector_keeps_quantities_separate_from_model_text()
    {
        using var calendar = new CalendarService();
        using var charts = new BaziChartService(calendar);
        using var analyzer = new BaziAnalysisService(charts);
        var chart = charts.Calculate(Demo);
        var analysis = analyzer.Analyze(chart, isDemo: true);
        Assert.True(analysis.IsDemo);
        Assert.Equal("3", analysis.Facts.Single(f => f.Id == "element-spread").Value);
        Assert.Equal("3/8", analysis.Facts.Single(f => f.Id == "day-master-support").Value);
        Assert.Equal("比肩月令候选（非格局定论）", analysis.Facts.Single(f => f.Id == "month-pattern").Value);
        Assert.Equal(ExplanationStatus.NotRequested, analysis.Explanation.Status);
        Assert.Null(chart.Metadata.CanonicalInputHash);
        Assert.Null(chart.Metadata.CacheKey);
        Assert.Null(analysis.Metadata.CanonicalInputHash);
        Assert.Null(analysis.Metadata.CacheKey);
        Assert.Equal(chart.Metadata.CanonicalInputHash, analysis.Metadata.CanonicalInputHash);
        Assert.All(analysis.Facts, fact => Assert.All(fact.EvidenceIds, id => Assert.Contains(analysis.Metadata.RuleEvidence, e => e.Id == id)));
        Assert.Equal(JsonSerializer.Serialize(analysis, MetaphysicsJsonContext.Default.BaziAnalysis),
            JsonSerializer.Serialize(analyzer.Analyze(chart, true), MetaphysicsJsonContext.Default.BaziAnalysis));
        Assert.Equal("chart-version-conflict", Assert.Throws<MetaphysicsException>(() => analyzer.Analyze(chart with
        { Metadata = chart.Metadata with { Rules = chart.Metadata.Rules with { EngineVersion = "changed" } } })).Code);
    }

    [Fact]
    public void Ziwei_fixed_vector_matches_manual_na_yin_and_fourteen_star_offsets()
    {
        // 农历甲辰正月初一午时：命身申、命宫壬申纳音金四局；补3奇退安紫微亥，天府巳。
        using var calendar = new CalendarService();
        using var service = new ZiweiChartService(calendar);
        var result = service.Calculate(Demo);
        var chart = result.Chart;
        Assert.Null(chart.Metadata.CanonicalInputHash);
        Assert.Null(chart.Metadata.CacheKey);
        Assert.Equal(new LunarDate(2024, 1, 1, false), result.LunarInput);
        Assert.Equal(8, chart.LifePalace);
        Assert.Equal(8, chart.BodyPalace);
        Assert.Equal(4, chart.FiveElementBureau);
        Assert.Equal(12, chart.Palaces.Length);
        Assert.Equal("壬", chart.Palaces[8].Stem);
        Assert.Equal("命宫", chart.Palaces[8].Name);
        Assert.Equal("兄弟", chart.Palaces[7].Name);
        Assert.Equal("父母", chart.Palaces[9].Name);
        var positions = chart.Palaces.SelectMany(p => p.Stars.Select(s => (s.Name, p.BranchIndex, s.Transformation))).ToDictionary(s => s.Name);
        var names = new[] { "紫微", "天机", "太阳", "武曲", "天同", "廉贞", "天府", "太阴", "贪狼", "巨门", "天相", "天梁", "七杀", "破军", "文昌", "文曲", "左辅", "右弼" };
        Assert.Equal([11, 10, 8, 7, 6, 3, 5, 6, 7, 8, 9, 10, 11, 3, 4, 10, 4, 10], names.Select(name => positions[name].BranchIndex));
        Assert.Equal("化禄", positions["廉贞"].Transformation);
        Assert.Equal("化权", positions["破军"].Transformation);
        Assert.Equal("化科", positions["武曲"].Transformation);
        Assert.Equal("化忌", positions["太阳"].Transformation);
        Assert.Equal(4, positions.Values.Count(star => star.Transformation is not null));
        var leap = service.Calculate(Demo with { Year = 2023, Month = 3, Day = 22 });
        Assert.Contains(leap.Chart.Metadata.Diagnostics, d => d.Code == "leap-month-same-month");
        var unknown = service.Calculate(Demo with { Hour = null, Precision = BirthPrecision.Day });
        Assert.Null(unknown.Chart.LifePalace);
        Assert.Empty(unknown.Chart.Palaces);
        Assert.Equal(CalculationStatus.Incomplete, unknown.Chart.Metadata.Status);
        Assert.Equal(JsonSerializer.Serialize(chart, MetaphysicsJsonContext.Default.ZiweiChart),
            JsonSerializer.Serialize(service.Calculate(Demo).Chart, MetaphysicsJsonContext.Default.ZiweiChart));
    }

    [Theory]
    [InlineData("{\"refused\":true}", ExplanationStatus.Refused)]
    [InlineData("not json", ExplanationStatus.Malformed)]
    [InlineData("{\"paragraphs\":[{\"text\":\"test\",\"evidenceIds\":[]}]}", ExplanationStatus.Unverified)]
    [InlineData("{\"paragraphs\":[{\"text\":\"test\",\"evidenceIds\":[\"made-up\"]}]}", ExplanationStatus.Unverified)]
    [InlineData("{\"paragraphs\":[{\"text\":\"显性五行只是计数。\",\"evidenceIds\":[\"bazi.elements\"]}]}", ExplanationStatus.Available)]
    public async Task Explanation_failures_are_explicit_without_overwriting_facts(string response, ExplanationStatus expected)
    {
        using var calendar = new CalendarService();
        using var charts = new BaziChartService(calendar);
        using var analyzer = new BaziAnalysisService(charts);
        var privateHash = calendar.Calculate(Demo).Metadata.CanonicalInputHash!;
        Assert.NotNull(privateHash);
        var baziChart = charts.Calculate(Demo);
        var analysis = analyzer.Analyze(baziChart);
        var provider = new FakeProvider(_ => ValueTask.FromResult(response));
        using var service = new ExplanationService(() => provider);
        Assert.Equal(expected, (await service.ExplainAsync(analysis, "zh")).Status);
        Assert.Equal(ExplanationStatus.NotRequested, analysis.Explanation.Status);
        var sentJson = JsonSerializer.Serialize(provider.Received, MetaphysicsJsonContext.Default.ExplanationRequest);
        Assert.DoesNotContain("2024", sentJson);
        Assert.DoesNotContain(privateHash, sentJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateHash, JsonSerializer.Serialize(baziChart, MetaphysicsJsonContext.Default.BaziChart), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(privateHash, JsonSerializer.Serialize(analysis, MetaphysicsJsonContext.Default.BaziAnalysis), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Explanation_absence_timeout_and_generation_change_fail_closed()
    {
        using var calendar = new CalendarService();
        using var charts = new BaziChartService(calendar);
        using var analyzer = new BaziAnalysisService(charts);
        var analysis = analyzer.Analyze(charts.Calculate(Demo));
        using var missing = new ExplanationService(() => null);
        Assert.Equal(ExplanationStatus.Unavailable, (await missing.ExplainAsync(analysis, "zh")).Status);
        var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FakeProvider(_ => new(source.Task));
        using var timeout = new ExplanationService(() => provider, TimeSpan.FromMilliseconds(10));
        Assert.Equal(ExplanationStatus.TimedOut, (await timeout.ExplainAsync(analysis, "zh")).Status);
        using var changing = new ExplanationService(() => provider);
        var pending = changing.ExplainAsync(analysis, "zh");
        provider.Generation = "new";
        source.SetResult("{\"refused\":true}");
        Assert.Equal(ExplanationStatus.ProviderChanged, (await pending).Status);
    }

    private sealed class FakeProvider(Func<ExplanationRequest, ValueTask<string>> response) : IMetaphysicsExplanationProvider
    {
        public string Generation { get; set; } = "initial";
        public ExplanationRequest? Received { get; private set; }
        public ValueTask<string> ExplainAsync(ExplanationRequest request, CancellationToken cancellation = default)
        {
            Received = request;
            return response(request);
        }
    }
}
