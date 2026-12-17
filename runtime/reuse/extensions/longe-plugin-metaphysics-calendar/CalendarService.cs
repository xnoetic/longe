using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NodaTime;
using NodaTime.TimeZones;
using Longe.Metaphysics.Contracts;
using LunarDateEngine = Lunar.Lunar;

namespace LongePlugins.MetaphysicsCalendar;

/// <summary>无网络、无宿主时区依赖的本地历法。私密结果不缓存；CacheKey 仍显式包含规则和数据版本。</summary>
public sealed class CalendarService : IMetaphysicsCalendar, IDisposable
{
    private const string Stems = "甲乙丙丁戊己庚辛壬癸";
    private const string Branches = "子丑寅卯辰巳午未申酉戌亥";
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>使用冻结的首版算法与随包发布的 IANA 数据。</summary>
    public CalendarService() : this("calendar.v1", "1.0.0") { }

    internal CalendarService(string rulesetId, string revision)
    {
        Rules = new RuleDescriptor(rulesetId,
            $"{revision}+lunar.1.6.8.nodatime.3.2.2.tzdb.{TzdbDateTimeZoneSource.Default.TzdbVersion}",
            ["https://github.com/6tail/lunar-csharp/tree/v1.6.8", "https://nodatime.org/3.2.x/userguide/tzdb"],
            ["1901–2099 输入；农历日期按中国历法", "节气按绝对瞬间比较，历书钟面为固定 UTC+08",
             "立春分年，十二节分月", "平太阳时=UTC+经度×4分钟；不使用均时差", "当地有效钟面23:00子初换日",
             "DST空缺拒绝；重叠必须指定有效offset", "未知时辰按整日区间计算候选，不补时；跨界字段为空"]);
    }

    /// <inheritdoc />
    public RuleDescriptor Rules { get; }

    /// <inheritdoc />
    public CalendarFacts Calculate(BirthProfile profile, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_gate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_disposed)
                throw new MetaphysicsException("service-unavailable", "历法服务已卸载，请重新启用能力包。");

            var validation = Validate(profile);
            if (validation is not null) return Invalid(validation);
            try
            {
                return CalculateValid(profile, cancellation);
            }
            catch (SkippedTimeException)
            {
                return Invalid(Error("nonexistent-local-time", "hour", "该当地时间不存在。", "选择夏令时跳跃之外的时间。"));
            }
            catch (ArgumentException)
            {
                // 第三方异常可能包含原始农历日期，不透传或保留 inner exception。
                return Invalid(Error("invalid-date", "day", "日期不属于所选历法的有效日期。", "核对年月日及闰月标记。"));
            }
        }
    }

    private CalendarFacts CalculateValid(BirthProfile input, CancellationToken cancellation)
    {
        var civil = input.Calendar == BirthCalendar.Lunar
            ? ToDate(LunarDateEngine.FromYmdHms(input.Year, input.IsLeapMonth ? -input.Month : input.Month, input.Day).Solar)
            : new DateTime(input.Year, input.Month, input.Day);
        var date = DateOnly.FromDateTime(civil);
        var zone = DateTimeZoneProviders.Tzdb[input.TimeZone];
        var canonicalZone = TzdbDateTimeZoneSource.Default.CanonicalIdMap[input.TimeZone];
        var diagnostics = ImmutableArray.CreateBuilder<MetaphysicsDiagnostic>();
        DateTimeOffset start;
        DateTimeOffset end;
        NormalizedBirthProfile normalized;

        if (input.Hour is { } hour)
        {
            var local = new LocalDateTime(civil.Year, civil.Month, civil.Day, hour, input.Minute, input.Second);
            var mapping = zone.MapLocal(local);
            if (mapping.Count == 0)
                return Invalid(Error("nonexistent-local-time", "hour", "该当地时间因时区跳跃而不存在。", "核对当地时间。"));
            if (mapping.Count == 2 && input.UtcOffsetMinutes is null)
                return Invalid(Error("ambiguous-local-time", "utcOffsetMinutes", "该当地时间对应两个瞬间。", "明确指定出生记录的UTC偏移分钟数。"));
            var choices = mapping.Count == 1 ? new[] { mapping.First() } : [mapping.First(), mapping.Last()];
            var matches = input.UtcOffsetMinutes is { } requested
                ? choices.Where(choice => choice.Offset.Seconds == requested * 60).ToArray()
                : choices;
            if (matches.Length != 1)
                return Invalid(Error("invalid-offset", "utcOffsetMinutes", "偏移与所选IANA时区不一致。", "选择该时间实际存在的UTC偏移。"));
            var selected = matches[0];
            start = selected.ToDateTimeOffset().ToUniversalTime();
            end = input.Precision == BirthPrecision.Minute ? start.AddMinutes(1).AddTicks(-1) : start;
            normalized = new NormalizedBirthProfile(input, date, canonicalZone,
                local.ToDateTimeUnspecified(), start, Effective(start, input, zone), selected.Offset.Seconds / 60);
        }
        else
        {
            var localDate = LocalDate.FromDateTime(civil);
            start = zone.AtStartOfDay(localDate).ToDateTimeOffset().ToUniversalTime();
            var nextMidnight = zone.MapLocal(localDate.PlusDays(1).AtMidnight());
            end = (nextMidnight.Count == 0 ? nextMidnight.LateInterval.Start : nextMidnight.First().ToInstant())
                .ToDateTimeOffset().AddTicks(-1);
            normalized = new NormalizedBirthProfile(input, date, canonicalZone, null, null, null, null);
            diagnostics.Add(Warning("unknown-hour", "hour", "未知时辰：不生成时柱；日柱及节气跨界保留候选。", "提供时间可消除不确定性。"));
        }

        cancellation.ThrowIfCancellationRequested();
        var beginning = FromClock(start.UtcDateTime.AddHours(8));
        var ending = FromClock(end.UtcDateTime.AddHours(8));
        var year = EqualPillar(beginning.YearGanIndexExact, beginning.YearZhiIndexExact,
            ending.YearGanIndexExact, ending.YearZhiIndexExact);
        var month = EqualPillar(beginning.MonthGanIndexExact, beginning.MonthZhiIndexExact,
            ending.MonthGanIndexExact, ending.MonthZhiIndexExact);
        var effectiveStart = Effective(start, input, zone);
        var effectiveEnd = Effective(end, input, zone);
        var days = ImmutableArray.CreateBuilder<StemBranch>();
        var firstDay = DateOnly.FromDateTime(effectiveStart.AddHours(1));
        var lastDay = DateOnly.FromDateTime(effectiveEnd.AddHours(1));
        for (var number = firstDay.DayNumber; number <= lastDay.DayNumber; number++)
        {
            var dayLunar = FromClock(DateOnly.FromDayNumber(number).ToDateTime(new TimeOnly(12, 0)));
            days.Add(Pillar(dayLunar.DayGanIndex, dayLunar.DayZhiIndex));
        }
        var day = days.Count == 1 ? days[0] : null;
        StemBranch? hourPillar = null;
        LunarDate? chartLunar = null;
        if (input.Hour is not null)
        {
            var first = FromClock(effectiveStart);
            var last = FromClock(effectiveEnd);
            hourPillar = EqualPillar(first.TimeGanIndex, first.TimeZhiIndex, last.TimeGanIndex, last.TimeZhiIndex);
            if (firstDay == lastDay) chartLunar = AsLunar(FromClock(firstDay.ToDateTime(TimeOnly.MinValue)));
        }

        var terms = beginning.JieQiTable.Select(pair => new SolarTerm(
                TermName(pair.Key), new DateTimeOffset(ToDate(pair.Value), TimeSpan.FromHours(8)).ToUniversalTime(),
                IsMonthTerm(pair.Key)))
            .DistinctBy(term => (term.Name, term.Instant))
            .OrderBy(term => term.Instant).ToImmutableArray();
        if (year is null || month is null || day is null || (input.Hour is not null && hourPillar is null))
            diagnostics.Add(Warning("boundary-uncertainty", "precision", "输入精度跨越规则边界，相关字段不可唯一确定。", "提高时间精度后复算。"));
        if (terms.Any(term => Math.Abs((term.Instant - start).TotalSeconds) <= 60))
            diagnostics.Add(Warning("solar-term-boundary", "precision", "时间接近冻结历书的节气交接。", "核对记录精度与当前历书版本。"));

        var hash = Hash(normalized);
        var status = input.Hour is null || year is null || month is null || day is null || hourPillar is null
            ? CalculationStatus.Incomplete : CalculationStatus.Complete;
        var evidence = ImmutableArray.Create(
            new RuleEvidence("calendar.seasons", "calendar.absolute-solar-terms", ["yearPillar", "monthPillar", "solarTerms"], "年、月按绝对节气时刻划分，不用太阳钟面与历书钟面直接比较。"),
            new RuleEvidence("calendar.clock", input.Clock == BirthClock.MeanSolar ? "calendar.mean-solar" : "calendar.civil", ["dayPillar", "hourPillar"], "按明确选择的时钟与23:00换日规则计算；未知时辰不补时。"));
        var metadata = new ResultMetadata(status, Rules, hash, $"{Rules.RulesetId}:{Rules.EngineVersion}:{hash}", diagnostics.ToImmutable(), evidence);
        return new CalendarFacts(metadata, normalized, AsLunar(FromClock(civil)), chartLunar,
            year, month, day, hourPillar, days.ToImmutable(), terms);
    }

    private static MetaphysicsDiagnostic? Validate(BirthProfile input)
    {
        if (!Enum.IsDefined(input.Calendar))
            return Error("unsupported-calendar", "calendar", "不支持该历法。", "选择公历或中国农历。中英文历法名称不能作为任意字符串输入。");
        if (!Enum.IsDefined(input.Clock) || !Enum.IsDefined(input.Precision))
            return Error("unsupported-rule", "clock", "不支持所选时钟或精度。", "使用已登记的首版规则。真太阳时不等同于平太阳时。");
        if (string.IsNullOrWhiteSpace(input.TimeZone) || !DateTimeZoneProviders.Tzdb.Ids.Contains(input.TimeZone, StringComparer.Ordinal))
            return Error("invalid-time-zone", "timeZone", "需要有效的IANA时区。", "选择例如Asia/Shanghai的IANA标识，不使用宿主时区。");
        if (input.Clock == BirthClock.MeanSolar && input.Longitude is null)
            return Error("longitude-required", "longitude", "平太阳时需要经度。", "填写经度或显式选择民用时。");
        if (input.Longitude is < -180 or > 180)
            return Error("invalid-longitude", "longitude", "经度不在允许范围。", "使用-180到180之间的十进制度数。");
        if (input.Year is < 1901 or > 2099 || input.Month is < 1 or > 12 || input.Day is < 1 or > 31
            || (input.Calendar == BirthCalendar.Gregorian && input.IsLeapMonth))
            return Error("invalid-date", "day", "日期超出1901–2099支持范围或历法字段不一致。", "核对年月日与闰月标记。");
        if (input.Hour is < 0 or > 23 || input.Minute is < 0 or > 59 || input.Second is < 0 or > 59
            || (input.Hour is null && (input.Precision != BirthPrecision.Day || input.Minute != 0 || input.Second != 0 || input.UtcOffsetMinutes is not null))
            || (input.Hour is not null && input.Precision == BirthPrecision.Day)
            || (input.Precision == BirthPrecision.Minute && input.Second != 0)
            || input.UtcOffsetMinutes is < -1440 or > 1440)
            return Error("invalid-time-precision", "precision", "时间字段与声明精度不一致。", "未知时辰不填写时间；分钟精度不填写秒。");
        return null;
    }

    private static string Hash(NormalizedBirthProfile birth)
    {
        var input = birth.Original;
        var canonical = string.Join('\n', "birth.v1",
            birth.GregorianDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), birth.CanonicalTimeZone,
            birth.Instant?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "unknown",
            input.Precision.ToString(), input.Clock.ToString(),
            input.Longitude?.ToString("G29", CultureInfo.InvariantCulture) ?? "absent");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private CalendarFacts Invalid(MetaphysicsDiagnostic diagnostic) => new(
        new ResultMetadata(CalculationStatus.Invalid, Rules, null, null, [diagnostic], []),
        null, null, null, null, null, null, null, [], []);

    private static DateTime Effective(DateTimeOffset instant, BirthProfile input, DateTimeZone zone)
        => input.Clock == BirthClock.MeanSolar
            ? DateTime.SpecifyKind(instant.UtcDateTime.AddTicks(decimal.ToInt64(decimal.Round(input.Longitude!.Value * 4 * TimeSpan.TicksPerMinute, 0, MidpointRounding.ToEven))), DateTimeKind.Unspecified)
            : Instant.FromDateTimeOffset(instant).InZone(zone).LocalDateTime.ToDateTimeUnspecified();

    private static LunarDateEngine FromClock(DateTime clock)
        => new Lunar.Solar(clock.Year, clock.Month, clock.Day, clock.Hour, clock.Minute, clock.Second).Lunar;

    private static DateTime ToDate(Lunar.Solar solar)
        => new(solar.Year, solar.Month, solar.Day, solar.Hour, solar.Minute, solar.Second, DateTimeKind.Unspecified);

    private static LunarDate AsLunar(LunarDateEngine lunar)
        => new(lunar.Year, Math.Abs(lunar.Month), lunar.Day, lunar.Month < 0);

    private static StemBranch Pillar(int stem, int branch)
        => new(stem, branch, Stems[stem].ToString(), Branches[branch].ToString());

    private static StemBranch? EqualPillar(int aStem, int aBranch, int bStem, int bBranch)
        => aStem == bStem && aBranch == bBranch ? Pillar(aStem, aBranch) : null;

    private static string TermName(string name) => name switch
    {
        "DA_XUE" => "大雪",
        "DONG_ZHI" => "冬至",
        "XIAO_HAN" => "小寒",
        "DA_HAN" => "大寒",
        "LI_CHUN" => "立春",
        "YU_SHUI" => "雨水",
        "JING_ZHE" => "惊蛰",
        _ => name,
    };

    private static bool IsMonthTerm(string name) => TermName(name) is
        "立春" or "惊蛰" or "清明" or "立夏" or "芒种" or "小暑" or "立秋" or "白露" or "寒露" or "立冬" or "大雪" or "小寒";

    private static MetaphysicsDiagnostic Error(string code, string field, string message, string recovery)
        => new(code, field, DiagnosticSeverity.Error, message, recovery);

    private static MetaphysicsDiagnostic Warning(string code, string field, string message, string recovery)
        => new(code, field, DiagnosticSeverity.Warning, message, recovery);

    /// <summary>等待同步计算退出后关闭 exact generation；已取得旧引用的调用也会 fail closed。</summary>
    public void Dispose()
    {
        lock (_gate) _disposed = true;
    }
}
