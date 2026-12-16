using System.Text.Json;
using Cordis;
using Longe.Metaphysics.Contracts;
using LongePlugins.MetaphysicsCalendar;

namespace Longe.Metaphysics.Calendar.Tests;

public sealed class CalendarVectors
{
    private static BirthProfile Input(int year, int month, int day, int hour, int minute = 0)
        => new(year, month, day, "Asia/Shanghai", Hour: hour, Minute: minute,
            Precision: BirthPrecision.Minute, Longitude: 120m);

    [Theory]
    [InlineData(16, 26, "癸卯", "乙丑")]
    [InlineData(16, 28, "甲辰", "丙寅")]
    public void Li_chun_changes_year_and_month_by_absolute_instant(int hour, int minute, string year, string month)
    {
        using var calendar = new CalendarService();
        var facts = calendar.Calculate(Input(2024, 2, 4, hour, minute) with { Precision = BirthPrecision.Second });
        Assert.Equal(year, Name(facts.YearPillar));
        Assert.Equal(month, Name(facts.MonthPillar));
        Assert.Equal("戊戌", Name(facts.DayPillar));
        Assert.Equal("庚申", Name(facts.HourPillar));
        var term = Assert.Single(facts.SolarTerms, term => term.Name == "立春" && term.Instant.Year == 2024);
        Assert.InRange(term.Instant, new DateTimeOffset(2024, 2, 4, 8, 26, 0, TimeSpan.Zero), new DateTimeOffset(2024, 2, 4, 8, 28, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Jie_month_boundary_and_precision_uncertainty_are_explicit()
    {
        using var calendar = new CalendarService();
        Assert.Equal("丙寅", Name(calendar.Calculate(Input(2024, 3, 5, 10, 21)).MonthPillar));
        Assert.Equal("丁卯", Name(calendar.Calculate(Input(2024, 3, 5, 10, 24)).MonthPillar));
        var reference = calendar.Calculate(Input(2024, 2, 4, 12));
        var local = Assert.Single(reference.SolarTerms, term => term.Name == "立春" && term.Instant.Year == 2024)
            .Instant.ToOffset(TimeSpan.FromHours(8));
        var uncertain = calendar.Calculate(Input(2024, 2, 4, local.Hour, local.Minute));
        Assert.Equal(CalculationStatus.Incomplete, uncertain.Metadata.Status);
        Assert.Null(uncertain.YearPillar);
        Assert.Null(uncertain.MonthPillar);
    }

    [Fact]
    public async Task Plugin_unload_removes_service_and_reinstall_has_a_new_generation()
    {
        await using var context = new Context();
        var first = context.Plugin(new MetaphysicsCalendarPlugin());
        await first.AwaitSettledAsync();
        var previous = context.Require<IMetaphysicsCalendar>();
        await first.DisposeAsync();
        Assert.Null(context.Get<IMetaphysicsCalendar>());
        Assert.Throws<MetaphysicsException>(() => previous.Calculate(Input(2024, 2, 10, 12)));
        var replacement = context.Plugin(new MetaphysicsCalendarPlugin());
        await replacement.AwaitSettledAsync();
        Assert.NotSame(previous, context.Require<IMetaphysicsCalendar>());
    }

    [Fact]
    public void Spring_festival_and_leap_month_match_frozen_independent_calendar_vectors()
    {
        using var calendar = new CalendarService();
        var festival = calendar.Calculate(Input(2024, 2, 10, 12));
        Assert.Equal(new LunarDate(2024, 1, 1, false), festival.LunarDate);
        Assert.Equal("甲辰", Name(festival.DayPillar));
        var leap = calendar.Calculate(Input(2023, 3, 22, 12));
        Assert.Equal(new LunarDate(2023, 2, 1, true), leap.LunarDate);
        var lunarInput = Input(2023, 2, 1, 12) with { Calendar = BirthCalendar.Lunar, IsLeapMonth = true };
        var converted = calendar.Calculate(lunarInput);
        Assert.Equal(new DateOnly(2023, 3, 22), converted.Birth!.GregorianDate);
        Assert.Equal(leap.Metadata.CanonicalInputHash, converted.Metadata.CanonicalInputHash);
    }

    [Theory]
    [InlineData(22, 59, "甲辰", "乙亥", 1)]
    [InlineData(23, 0, "乙巳", "丙子", 2)]
    public void Zi_chu_changes_day_hour_stem_and_chart_lunar_day(int hour, int minute, string day, string time, int lunarDay)
    {
        using var calendar = new CalendarService();
        var facts = calendar.Calculate(Input(2024, 2, 10, hour, minute));
        Assert.Equal(day, Name(facts.DayPillar));
        Assert.Equal(time, Name(facts.HourPillar));
        Assert.Equal(lunarDay, facts.ChartLunarDate!.Day);
        Assert.Equal(1, facts.LunarDate!.Day);
    }

    [Fact]
    public void Solar_terms_use_UTC_while_day_and_hour_use_mean_solar_clock()
    {
        using var calendar = new CalendarService();
        var east = calendar.Calculate(Input(2024, 2, 4, 16, 28));
        var west = calendar.Calculate(Input(2024, 2, 4, 16, 28) with { Longitude = -75m });
        Assert.Equal(east.YearPillar, west.YearPillar);
        Assert.Equal(east.MonthPillar, west.MonthPillar);
        Assert.Equal(new DateTime(2024, 2, 4, 3, 28, 0), west.Birth!.EffectiveDateTime);
        var previousDay = calendar.Calculate(Input(2024, 2, 10, 0, 30) with { Longitude = 90m });
        Assert.Equal(new DateTime(2024, 2, 9, 22, 30, 0), previousDay.Birth!.EffectiveDateTime);
        Assert.Equal("癸卯", Name(previousDay.DayPillar));
    }

    [Fact]
    public void DST_gap_and_fold_fail_closed_until_a_real_offset_is_supplied()
    {
        using var calendar = new CalendarService();
        var gap = Input(2024, 3, 10, 2, 30) with { TimeZone = "America/New_York", Longitude = -75m };
        AssertCode(calendar.Calculate(gap), "nonexistent-local-time");
        var fold = gap with { Month = 11, Day = 3, Hour = 1 };
        AssertCode(calendar.Calculate(fold), "ambiguous-local-time");
        var early = calendar.Calculate(fold with { UtcOffsetMinutes = -240 });
        var late = calendar.Calculate(fold with { UtcOffsetMinutes = -300 });
        Assert.Equal(TimeSpan.FromHours(1), late.Birth!.Instant - early.Birth!.Instant);
        Assert.NotEqual(early.Metadata.CanonicalInputHash, late.Metadata.CanonicalInputHash);
        AssertCode(calendar.Calculate(fold with { UtcOffsetMinutes = 480 }), "invalid-offset");
        var summer = calendar.Calculate(Input(2024, 7, 1, 12) with { TimeZone = "America/New_York", Longitude = -75m });
        Assert.Equal(new DateTime(2024, 7, 1, 11, 0, 0), summer.Birth!.EffectiveDateTime);
    }

    [Fact]
    public void Unknown_hour_preserves_candidates_instead_of_inventing_noon()
    {
        using var calendar = new CalendarService();
        var result = calendar.Calculate(new BirthProfile(2024, 2, 10, "Asia/Shanghai", Longitude: 120m));
        Assert.Equal(CalculationStatus.Incomplete, result.Metadata.Status);
        Assert.Null(result.Birth!.Instant);
        Assert.Null(result.Birth.EffectiveDateTime);
        Assert.Null(result.HourPillar);
        Assert.Null(result.DayPillar);
        Assert.Equal(["甲辰", "乙巳"], result.DayAlternatives.Select(Name));
        Assert.Contains(result.Metadata.Diagnostics, diagnostic => diagnostic.Code == "unknown-hour");
    }

    [Fact]
    public void Equivalent_sources_aliases_offsets_and_JSON_order_preserve_identity_and_version_changes_do_not()
    {
        using var calendar = new CalendarService();
        var input = Input(2024, 2, 10, 12);
        var one = calendar.Calculate(input);
        var alias = calendar.Calculate(input with { TimeZone = "PRC", Longitude = 120.000m, UtcOffsetMinutes = 480 });
        Assert.Equal(one.Metadata.CanonicalInputHash, alias.Metadata.CanonicalInputHash);
        var reordered = JsonSerializer.Deserialize("""
            {"timeZone":"Asia/Shanghai","day":10,"month":2,"year":2024,"hour":12,"precision":"Minute","longitude":120}
            """, MetaphysicsJsonContext.Default.BirthProfile)!;
        Assert.Equal(one.Metadata.CanonicalInputHash, calendar.Calculate(reordered).Metadata.CanonicalInputHash);
        Assert.Equal(JsonSerializer.Serialize(one, MetaphysicsJsonContext.Default.CalendarFacts),
            JsonSerializer.Serialize(calendar.Calculate(input), MetaphysicsJsonContext.Default.CalendarFacts));
        using var next = new CalendarService("calendar.v2", "2.0.0");
        var upgraded = next.Calculate(input);
        Assert.Equal(one.Metadata.CanonicalInputHash, upgraded.Metadata.CanonicalInputHash);
        Assert.NotEqual(one.Metadata.CacheKey, upgraded.Metadata.CacheKey);
    }

    [Fact]
    public void Invalid_inputs_have_safe_structured_diagnostics()
    {
        using var calendar = new CalendarService();
        AssertCode(calendar.Calculate(Input(2024, 2, 10, 12) with { TimeZone = "private-invalid-zone" }), "invalid-time-zone");
        AssertCode(calendar.Calculate(Input(2024, 2, 10, 12) with { Longitude = null }), "longitude-required");
        AssertCode(calendar.Calculate(Input(2024, 2, 10, 12) with { Calendar = (BirthCalendar)99 }), "unsupported-calendar");
        var invalid = calendar.Calculate(Input(2024, 2, 30, 12));
        AssertCode(invalid, "invalid-date");
        Assert.Null(invalid.Metadata.CanonicalInputHash);
        Assert.DoesNotContain("2024", JsonSerializer.Serialize(invalid, MetaphysicsJsonContext.Default.CalendarFacts));
    }

    [Fact]
    public async Task Concurrent_reads_are_stable_and_unload_rejects_old_generation()
    {
        using var calendar = new CalendarService();
        var input = Input(2024, 2, 10, 12);
        var outputs = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() =>
            JsonSerializer.Serialize(calendar.Calculate(input), MetaphysicsJsonContext.Default.CalendarFacts))));
        Assert.Single(outputs.Distinct(StringComparer.Ordinal));
        calendar.Dispose();
        Assert.Equal("service-unavailable", Assert.Throws<MetaphysicsException>(() => calendar.Calculate(input)).Code);
    }

    private static string Name(StemBranch? pillar) => pillar is null ? "unknown" : pillar.Stem + pillar.Branch;

    private static void AssertCode(CalendarFacts facts, string code)
    {
        Assert.Equal(CalculationStatus.Invalid, facts.Metadata.Status);
        Assert.Contains(facts.Metadata.Diagnostics, diagnostic => diagnostic.Code == code);
    }
}
