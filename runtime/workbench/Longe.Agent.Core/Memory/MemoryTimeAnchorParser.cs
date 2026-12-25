using System.Globalization;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core.Memory;

// M11, D-102, Memory R-3 §2, T-4, S-4, A-7 (#210, #211).
// Deterministic explicit-timezone relative time anchor parser.
// Receives explicit (anchorBaseUtc, timeZoneId), resolves relative Chinese/English phrases against
// the user's LOCAL calendar date (avoiding UTC+8 midnight-to-08:00 off-by-one bugs), and records
// baseDate + timeZoneId + resolved absolute dates in structured metadata WITHOUT mutating content.

public static partial class MemoryTimeAnchorParser
{
    public const string DefaultTimeZoneId = "UTC";

    private sealed record PhraseMatch(int Index, string Phrase, string ResolvedDate);

    /// <summary>
    /// Resolves the explicit time zone ID (falling back deterministically to UTC if empty or unrecognized)
    /// and returns both the resolved ID and the <see cref="TimeZoneInfo"/>.
    /// </summary>
    public static (string TimeZoneId, TimeZoneInfo Zone) ResolveTimeZone(string? timeZoneId)
    {
        var candidate = (timeZoneId ?? string.Empty).Trim();
        if (candidate.Length == 0 || string.Equals(candidate, "UTC", StringComparison.OrdinalIgnoreCase))
            return (DefaultTimeZoneId, TimeZoneInfo.Utc);

        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(candidate);
            return (candidate, tz);
        }
        catch (TimeZoneNotFoundException)
        {
            return (DefaultTimeZoneId, TimeZoneInfo.Utc);
        }
        catch (InvalidTimeZoneException)
        {
            return (DefaultTimeZoneId, TimeZoneInfo.Utc);
        }
    }

    /// <summary>
    /// Computes the user's local calendar date from <paramref name="anchorBaseUtc"/> and <paramref name="timeZoneId"/>.
    /// </summary>
    public static (DateOnly LocalDate, string ResolvedTimeZoneId) ToLocalDate(
        DateTimeOffset anchorBaseUtc,
        string? timeZoneId)
    {
        var (resolvedId, zone) = ResolveTimeZone(timeZoneId);
        var local = TimeZoneInfo.ConvertTime(anchorBaseUtc, zone);
        return (DateOnly.FromDateTime(local.DateTime), resolvedId);
    }

    /// <summary>
    /// Extracts deterministic absolute-date anchors from <paramref name="content"/> without modifying
    /// <paramref name="content"/>.
    /// </summary>
    public static OriginAnchorMetadata Parse(
        string? content,
        DateTimeOffset anchorBaseUtc,
        string? timeZoneId)
    {
        var (baseDate, resolvedTz) = ToLocalDate(anchorBaseUtc, timeZoneId);
        var baseDateText = baseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (string.IsNullOrWhiteSpace(content))
            return new OriginAnchorMetadata(baseDateText, resolvedTz, []);

        var matches = new List<PhraseMatch>();

        foreach (Match m in ChineseRelativeRegex().Matches(content))
        {
            var phrase = m.Value;
            var resolved = ResolveChinesePhrase(phrase, baseDate);
            if (resolved is not null)
                matches.Add(new PhraseMatch(m.Index, phrase, resolved));
        }

        foreach (Match m in EnglishRelativeRegex().Matches(content))
        {
            var phrase = m.Value;
            var resolved = ResolveEnglishPhrase(phrase, baseDate);
            if (resolved is not null)
                matches.Add(new PhraseMatch(m.Index, phrase, resolved));
        }

        // Deterministic document-order deduplication by (phrase, resolvedDate).
        var ordered = new List<OriginAnchorEntry>(matches.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in matches.OrderBy(m => m.Index))
        {
            var key = $"{item.Phrase}\u0000{item.ResolvedDate}";
            if (seen.Add(key))
                ordered.Add(new OriginAnchorEntry(item.Phrase, item.ResolvedDate));
        }

        return new OriginAnchorMetadata(baseDateText, resolvedTz, ordered);
    }

    /// <summary>
    /// Returns true if the set of recognized relative time phrases changed between <paramref name="oldContent"/>
    /// and <paramref name="newContent"/> (R-3 §2 / #211: determines whether candidate anchor metadata must be recomputed).
    /// </summary>
    public static bool RelativePhrasesChanged(string? oldContent, string? newContent)
    {
        var oldPhrases = ExtractPhrases(oldContent);
        var newPhrases = ExtractPhrases(newContent);
        if (oldPhrases.Count != newPhrases.Count) return true;
        for (var i = 0; i < oldPhrases.Count; i++)
        {
            if (!string.Equals(oldPhrases[i], newPhrases[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static List<string> ExtractPhrases(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        var list = new List<(int Index, string Phrase)>();
        foreach (Match m in ChineseRelativeRegex().Matches(content))
            list.Add((m.Index, m.Value));
        foreach (Match m in EnglishRelativeRegex().Matches(content))
            list.Add((m.Index, m.Value));
        return list.OrderBy(x => x.Index).Select(x => x.Phrase).ToList();
    }

    private static string? ResolveChinesePhrase(string phrase, DateOnly baseDate)
    {
        return phrase switch
        {
            "大前天" => FormatDate(baseDate.AddDays(-3)),
            "前天" => FormatDate(baseDate.AddDays(-2)),
            "昨天" or "昨日" => FormatDate(baseDate.AddDays(-1)),
            "今天" or "今日" => FormatDate(baseDate),
            "明天" or "明日" => FormatDate(baseDate.AddDays(1)),
            "后天" => FormatDate(baseDate.AddDays(2)),
            "大后天" => FormatDate(baseDate.AddDays(3)),
            "本月底" or "月底" => FormatDate(EndOfMonth(baseDate)),
            "下月底" or "下个月底" or "下月底前" => FormatDate(EndOfMonth(baseDate.AddMonths(1))),
            "下个月" or "下月" => FormatYearMonth(baseDate.AddMonths(1)),
            "上个月" or "上月" => FormatYearMonth(baseDate.AddMonths(-1)),
            "明年" => (baseDate.Year + 1).ToString(CultureInfo.InvariantCulture),
            "今年" => baseDate.Year.ToString(CultureInfo.InvariantCulture),
            "去年" => (baseDate.Year - 1).ToString(CultureInfo.InvariantCulture),
            _ => TryResolveChineseWeekday(phrase, baseDate)
        };
    }

    private static string? TryResolveChineseWeekday(string phrase, DateOnly baseDate)
    {
        int weekOffset;
        string rest;
        if (phrase.StartsWith("本周", StringComparison.Ordinal) || phrase.StartsWith("这周", StringComparison.Ordinal))
        {
            weekOffset = 0;
            rest = phrase[2..];
        }
        else if (phrase.StartsWith("下周", StringComparison.Ordinal))
        {
            weekOffset = 1;
            rest = phrase[2..];
        }
        else if (phrase.StartsWith("上周", StringComparison.Ordinal))
        {
            weekOffset = -1;
            rest = phrase[2..];
        }
        else
        {
            return null;
        }

        var targetDow = rest switch
        {
            "一" => DayOfWeek.Monday,
            "二" => DayOfWeek.Tuesday,
            "三" => DayOfWeek.Wednesday,
            "四" => DayOfWeek.Thursday,
            "五" => DayOfWeek.Friday,
            "六" => DayOfWeek.Saturday,
            "日" or "天" => DayOfWeek.Sunday,
            _ => (DayOfWeek?)null
        };

        return targetDow.HasValue ? FormatDate(ResolveIsoWeekDay(baseDate, weekOffset, targetDow.Value)) : null;
    }

    private static string? ResolveEnglishPhrase(string phrase, DateOnly baseDate)
    {
        var lower = Regex.Replace(phrase.Trim().ToLowerInvariant(), @"\s+", " ");
        return lower switch
        {
            "day before yesterday" => FormatDate(baseDate.AddDays(-2)),
            "yesterday" => FormatDate(baseDate.AddDays(-1)),
            "today" => FormatDate(baseDate),
            "tomorrow" => FormatDate(baseDate.AddDays(1)),
            "day after tomorrow" => FormatDate(baseDate.AddDays(2)),
            "end of this month" or "end of month" => FormatDate(EndOfMonth(baseDate)),
            "end of next month" => FormatDate(EndOfMonth(baseDate.AddMonths(1))),
            "next month" => FormatYearMonth(baseDate.AddMonths(1)),
            "last month" => FormatYearMonth(baseDate.AddMonths(-1)),
            "next year" => (baseDate.Year + 1).ToString(CultureInfo.InvariantCulture),
            "this year" => baseDate.Year.ToString(CultureInfo.InvariantCulture),
            "last year" => (baseDate.Year - 1).ToString(CultureInfo.InvariantCulture),
            _ => TryResolveEnglishWeekday(lower, baseDate)
        };
    }

    private static string? TryResolveEnglishWeekday(string lower, DateOnly baseDate)
    {
        var parts = lower.Split(' ');
        if (parts.Length != 2) return null;

        var weekOffset = parts[0] switch
        {
            "this" => 0,
            "next" => 1,
            "last" => -1,
            _ => (int?)null
        };
        if (!weekOffset.HasValue) return null;

        var targetDow = parts[1] switch
        {
            "monday" => DayOfWeek.Monday,
            "tuesday" => DayOfWeek.Tuesday,
            "wednesday" => DayOfWeek.Wednesday,
            "thursday" => DayOfWeek.Thursday,
            "friday" => DayOfWeek.Friday,
            "saturday" => DayOfWeek.Saturday,
            "sunday" => DayOfWeek.Sunday,
            _ => (DayOfWeek?)null
        };

        return targetDow.HasValue ? FormatDate(ResolveIsoWeekDay(baseDate, weekOffset.Value, targetDow.Value)) : null;
    }

    /// <summary>ISO Monday-based week calculation: Monday=0 .. Sunday=6.</summary>
    private static DateOnly ResolveIsoWeekDay(DateOnly baseDate, int weekOffset, DayOfWeek target)
    {
        static int IsoIndex(DayOfWeek dow) => dow == DayOfWeek.Sunday ? 6 : (int)dow - 1;
        var monday = baseDate.AddDays(-IsoIndex(baseDate.DayOfWeek));
        return monday.AddDays(weekOffset * 7 + IsoIndex(target));
    }

    private static DateOnly EndOfMonth(DateOnly date) =>
        new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));

    private static string FormatDate(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string FormatYearMonth(DateOnly date) =>
        date.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    [GeneratedRegex(
        @"(?:大前天|前天|昨天|昨日|今天|今日|明天|明日|大后天|后天|(?:本周|这周|下周|上周)[一二三四五六日天]|下个月底|下月底|本月底|月底|下个月|下月|上个月|上月|明年|今年|去年)",
        RegexOptions.CultureInvariant)]
    private static partial Regex ChineseRelativeRegex();

    [GeneratedRegex(
        @"\b(?:day\s+before\s+yesterday|day\s+after\s+tomorrow|yesterday|today|tomorrow|end\s+of\s+(?:this\s+|next\s+)?month|(?:this|next|last)\s+(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday|month|year))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishRelativeRegex();
}
