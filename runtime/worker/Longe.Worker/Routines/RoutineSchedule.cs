using System.Globalization;
using System.Text.RegularExpressions;

namespace Longe.Worker.Routines;

// F-5, S-12, R-2 §3, R-11, A-15.
// Structured routine schedule: either a fixed interval, or a wall-clock time on chosen weekdays in one time zone.
// A run's slot is the scheduled instant plus the routine's fixed jitter (peak spreading).

/// <param name="Kind"><c>interval</c>, <c>daily</c> or <c>weekly</c>.</param>
/// <param name="Timezone">Zone in which <paramref name="TimeOfDay"/> and <paramref name="DaysOfWeek"/> are read.</param>
/// <param name="TimeOfDay">24-hour <c>HH:mm</c>, for daily and weekly.</param>
/// <param name="DaysOfWeek">Lowercase three-letter English names, Monday first, for weekly.</param>
public sealed record RoutineSchedule(
    string Kind,
    string Timezone,
    int? IntervalSeconds = null,
    string? TimeOfDay = null,
    IReadOnlyList<string>? DaysOfWeek = null)
{
    public const string Interval = "interval";
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    private const int MaxIntervalSeconds = 366 * 86400;

    private static readonly string[] DayNames = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    /// <summary>Returns the canonical form, or null when any part is missing, contradictory or unknown.</summary>
    public RoutineSchedule? Normalize()
    {
        if (!TryFindTimeZone(Timezone, out var zone))
            return null;

        switch (Kind)
        {
            case Interval when TimeOfDay is null && DaysOfWeek is null && IntervalSeconds is > 0 and <= MaxIntervalSeconds:
                return new RoutineSchedule(Interval, zone.Id, IntervalSeconds);
            case Daily or Weekly when IntervalSeconds is null && TryParseTime(TimeOfDay, out var time):
                var text = time.ToString("HH:mm", CultureInfo.InvariantCulture);
                if (Kind == Daily)
                    return DaysOfWeek is null ? new RoutineSchedule(Daily, zone.Id, TimeOfDay: text) : null;
                if (DaysOfWeek is not { Count: > 0 } || DaysOfWeek.Any(d => !DayNames.Contains(d)))
                    return null;
                return new RoutineSchedule(Weekly, zone.Id, TimeOfDay: text, DaysOfWeek: DayNames.Where(DaysOfWeek.Contains).ToArray());
            default:
                return null;
        }
    }

    /// <summary>Shortest nominal gap between two runs, compared with the tenant's minimum interval (R-11).</summary>
    public int MinimumGapSeconds()
    {
        if (Kind == Interval)
            return IntervalSeconds!.Value;
        if (Kind == Daily)
            return 86400;
        var days = DaysOfWeek!.Select(d => Array.IndexOf(DayNames, d)).Order().ToArray();
        var gap = 7 - days[^1] + days[0];
        for (var i = 1; i < days.Length; i++)
            gap = Math.Min(gap, days[i] - days[i - 1]);
        return gap * 86400;
    }

    /// <summary>First slot strictly after <paramref name="afterUtc"/>. Interval schedules keep the phase of <paramref name="anchorUtc"/>.</summary>
    public DateTimeOffset NextSlotAfter(DateTimeOffset afterUtc, DateTimeOffset anchorUtc, int jitterSeconds)
    {
        if (Kind == Interval)
        {
            if (anchorUtc > afterUtc)
                return anchorUtc;
            var step = TimeSpan.FromSeconds(IntervalSeconds!.Value).Ticks;
            return anchorUtc.AddTicks(((afterUtc - anchorUtc).Ticks / step + 1) * step);
        }
        return CalendarSlots(afterUtc, jitterSeconds).First(slot => slot > afterUtc);
    }

    /// <summary>
    /// A-15: several slots missed while the Worker was down collapse to the most recent one at or before now.
    /// </summary>
    public DateTimeOffset LatestSlotAtOrBefore(DateTimeOffset nowUtc, DateTimeOffset pendingSlotUtc, int jitterSeconds)
    {
        if (pendingSlotUtc >= nowUtc)
            return pendingSlotUtc;
        if (Kind == Interval)
        {
            var step = TimeSpan.FromSeconds(IntervalSeconds!.Value).Ticks;
            return pendingSlotUtc.AddTicks((nowUtc - pendingSlotUtc).Ticks / step * step);
        }
        var latest = CalendarSlots(nowUtc, jitterSeconds).TakeWhile(slot => slot <= nowUtc).LastOrDefault(pendingSlotUtc);
        return latest > pendingSlotUtc ? latest : pendingSlotUtc;
    }

    /// <summary>Normalized wording for the confirmation card; the user's raw text is never echoed as the schedule.</summary>
    public string Summary()
    {
        if (Kind == Interval)
        {
            var s = IntervalSeconds!.Value;
            return s % 3600 == 0 ? $"每 {s / 3600} 小时" : s % 60 == 0 ? $"每 {s / 60} 分钟" : $"每 {s} 秒";
        }
        if (Kind == Daily)
            return $"每天 {TimeOfDay}（{Timezone}）";
        var days = string.Join("、", DaysOfWeek!.Select(d => "一二三四五六日"[Array.IndexOf(DayNames, d)]));
        return $"每周{days} {TimeOfDay}（{Timezone}）";
    }

    // Ten days around the reference always contain at least one earlier and one later weekly slot.
    private IEnumerable<DateTimeOffset> CalendarSlots(DateTimeOffset aroundUtc, int jitterSeconds)
    {
        _ = TryFindTimeZone(Timezone, out var zone);
        _ = TryParseTime(TimeOfDay, out var time);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(aroundUtc.AddSeconds(-jitterSeconds), zone).DateTime);
        for (var offset = -9; offset <= 9; offset++)
        {
            var date = today.AddDays(offset);
            if (Kind == Weekly && !DaysOfWeek!.Contains(DayNames[((int)date.DayOfWeek + 6) % 7]))
                continue;
            yield return ToInstant(date.ToDateTime(time), zone).AddSeconds(jitterSeconds);
        }
    }

    /// <summary>
    /// Clock changes: a local time that does not exist moves to the next valid instant;
    /// a local time that occurs twice runs once, at its first occurrence.
    /// </summary>
    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    public static string FormatLocal(DateTimeOffset utc, string timezone) =>
        (TryFindTimeZone(timezone, out var zone) ? TimeZoneInfo.ConvertTime(utc, zone) : utc)
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public static bool TryFindTimeZone(string? id, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        return !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out zone!);
    }

    private static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}

/// <summary>
/// Reads the schedule at the start of a sentence such as "工作日早 8:30 汇总我的待办". Text after it is accepted only
/// when nothing in it could still change the schedule; anything not fully understood is refused, never guessed (R-11).
/// </summary>
public static partial class RoutineScheduleParser
{
    private const string EnglishDay = "(?:mon|tues?|wed(?:nes)?|thu(?:rs)?|fri|sat(?:ur)?|sun)(?:day)?s?";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static RoutineSchedule? TryParse(string? text, string timezone)
    {
        var rest = (text ?? string.Empty).Trim().Replace('：', ':');

        var interval = IntervalPattern().Match(rest);
        if (interval.Success)
        {
            var amount = 1;
            if (interval.Groups["n"].Success && !int.TryParse(interval.Groups["n"].Value, out amount))
                return null;
            var seconds = (long)amount * (interval.Groups["hour"].Success ? 3600 : 60);
            return seconds <= int.MaxValue && IsHarmless(rest[interval.Length..])
                ? new RoutineSchedule(RoutineSchedule.Interval, timezone, (int)seconds).Normalize()
                : null;
        }

        IReadOnlyList<string>? days;
        var recurrence = DailyPattern().Match(rest);
        if (recurrence.Success)
        {
            days = null;
        }
        else if ((recurrence = WorkdayPattern().Match(rest)).Success)
        {
            // "工作日" means Monday to Friday; public holidays are not considered.
            days = ["mon", "tue", "wed", "thu", "fri"];
        }
        else if ((recurrence = ChineseDaysPattern().Match(rest)).Success)
        {
            days = ExpandChineseDays(recurrence.Groups["days"].Value);
            if (days is null)
                return null;
        }
        else if ((recurrence = EnglishDaysPattern().Match(rest)).Success)
        {
            days = EnglishDayPattern().Matches(recurrence.Groups["days"].Value).Select(m => m.Value[..3].ToLowerInvariant()).ToArray();
        }
        else
        {
            return null;
        }

        rest = rest[recurrence.Length..];
        var clock = TimePattern().Match(rest);
        if (!clock.Success || ReadTime(clock) is not { } time || !IsHarmless(rest[clock.Length..]))
            return null;
        return new RoutineSchedule(days is null ? RoutineSchedule.Daily : RoutineSchedule.Weekly, timezone, TimeOfDay: time, DaysOfWeek: days).Normalize();
    }

    private static string? ReadTime(Match m)
    {
        var hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minuteText = m.Groups["m"].Success ? m.Groups["m"].Value : m.Groups["m2"].Value;
        var minute = m.Groups["half"].Success ? 30 : minuteText.Length == 0 ? 0 : int.Parse(minuteText, CultureInfo.InvariantCulture);
        var part = m.Groups["part"].Value;
        var meridiem = m.Groups["ap"].Value.Replace(".", "", StringComparison.Ordinal).ToLowerInvariant();
        if (hour > 23 || minute > 59 || (part.Length > 0 && meridiem.Length > 0))
            return null;

        int? resolved = (meridiem, part) switch
        {
            ("am", _) => hour is >= 1 and <= 12 ? hour % 12 : null,
            ("pm", _) => hour is >= 1 and <= 12 ? hour % 12 + 12 : null,
            (_, "") => hour,
            (_, "凌晨") => hour <= 5 ? hour : null,
            (_, "中午") => hour is 11 or 12 ? hour : hour is 1 or 2 ? hour + 12 : hour is 13 or 14 ? hour : null,
            (_, "下午") => hour is >= 1 and <= 11 ? hour + 12 : hour is >= 12 and <= 18 ? hour : null,
            (_, "傍晚" or "晚上" or "晚间" or "晚") => hour is >= 5 and <= 11 ? hour + 12 : hour >= 17 ? hour : null,
            _ => hour is >= 4 and <= 11 ? hour : null
        };
        return resolved is { } h ? $"{h:00}:{minute:00}" : null;
    }

    private static IReadOnlyList<string>? ExpandChineseDays(string text)
    {
        string[] names = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
        if (text.EndsWith('末'))
            return ["sat", "sun"];
        var result = new HashSet<string>();
        var previous = -1;
        var range = false;
        foreach (var c in text)
        {
            if (c is '到' or '至' or '-' or '~')
            {
                if (range || previous < 0)
                    return null;
                range = true;
                continue;
            }
            var day = c is '天' ? 6 : "一二三四五六日".IndexOf(c);
            if (day < 0)
                continue;
            if (range && day <= previous)
                return null;
            for (var d = range ? previous : day; d <= day; d++)
                result.Add(names[d]);
            previous = day;
            range = false;
        }
        return range ? null : result.ToArray();
    }

    private static bool IsHarmless(string rest) => !ScheduleLikePattern().IsMatch(rest);

    [GeneratedRegex(@"^(?:(?:每隔?|every)\s*(?:(?<n>\d{1,9})\s*)?(?:(?<hour>个?小时|hours?\b)|(?:分钟|minutes?\b|mins?\b))|(?<hour>hourly\b))", Options)]
    private static partial Regex IntervalPattern();

    [GeneratedRegex(@"^(?:每天|每日|every\s*day\b|each\s+day\b|daily\b)", Options)]
    private static partial Regex DailyPattern();

    [GeneratedRegex(@"^(?:每个?工作日|工作日|(?:every\s+|on\s+)?weekdays?\b)", Options)]
    private static partial Regex WorkdayPattern();

    [GeneratedRegex(@"^每个?(?:周|星期|礼拜)(?<days>末|[一二三四五六日天](?:\s*(?:[、,，和及到至~-]\s*)?(?:周|星期|礼拜)?[一二三四五六日天])*)", Options)]
    private static partial Regex ChineseDaysPattern();

    [GeneratedRegex($@"^(?:every|weekly\s+on)\s+(?<days>{EnglishDay}(?:\s*(?:,\s*and|,|and)\s*{EnglishDay})*)\b", Options)]
    private static partial Regex EnglishDaysPattern();

    [GeneratedRegex(EnglishDay, Options)]
    private static partial Regex EnglishDayPattern();

    [GeneratedRegex(@"^\s*(?:的|[,，]|at\b)?\s*(?<part>凌晨|清晨|早晨|早上|早|上午|中午|下午|傍晚|晚上|晚间|晚)?\s*(?<h>\d{1,2})\s*(?:(?::(?<m>\d{2})|点(?:钟|整|(?<half>半)|(?<m2>\d{2})分?|(?<m2>\d)分)?)\s*(?<ap>[ap]\.?m\b\.?)?|(?<ap>[ap]\.?m\b\.?))", Options)]
    private static partial Regex TimePattern();

    // Whatever could still narrow, shift or repeat the schedule: digits, recurrence words, weekdays, exclusions, zones.
    [GeneratedRegex(@"\d|^\s*[零〇一二两三四五六七八九十]|^\s*(?:前|后|之前|之后|以前|以后|起|开始)|每|隔|除|但|直到|截止|刻|点|周[一二三四五六日天末]|星期|礼拜|工作日|假|时间|时区|夏令时|[~-]\s*$|\b(?:every|each|except|excluding|but|until|unless|not|before|after|from|starting|between|twice|noon|midnight|time|timezone|utc|gmt|weekdays?|weekends?|holidays?|(?:mon|tues|wednes|thurs|fri|satur|sun)days?)\b", Options)]
    private static partial Regex ScheduleLikePattern();
}
