using System.Globalization;
using System.Security;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core.Memory;

// M11, D-102, D-107, Memory R-3 §2, T-4, S-4, A-7 (#210, #211).
// Deterministic explicit-timezone relative time anchor parser.
// Receives explicit (anchorBaseUtc, timeZoneId), resolves relative Chinese/English phrases against
// the user's LOCAL calendar date (avoiding UTC+8 midnight-to-08:00 off-by-one bugs), and records
// baseDate + timeZoneId + resolved absolute dates in structured metadata WITHOUT mutating content.

public static partial class MemoryTimeAnchorParser
{
    public const string DefaultTimeZoneId = "UTC";

    private sealed record PhraseMatch(int Index, string Phrase, string ResolvedDate);

    /// <summary>
    /// Resolves the explicit time zone ID (falling back deterministically to UTC if empty, invalid,
    /// or directory-like Unix path throwing SecurityException) and returns both resolved ID and Zone.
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
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or SecurityException or ArgumentException)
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
    /// Phrase-granular anchor merge for candidate promotion, memory edit, and consolidation (#211, #214):
    /// preserves original resolved dates for every relative phrase already present in <paramref name="previousAnchors"/>
    /// and ONLY resolves newly added or rewritten phrases against <paramref name="nowUtc"/>.
    /// </summary>
    public static OriginAnchorMetadata MergeAnchorsPreservingUnchanged(
        OriginAnchorMetadata? previous,
        IReadOnlyList<OriginAnchorEntry>? additionalPriorAnchors,
        string newContent,
        DateTimeOffset nowUtc,
        string? timeZoneId)
    {
        var fresh = Parse(newContent, nowUtc, timeZoneId);
        var priorByPhrase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (previous?.Anchors is not null)
        {
            foreach (var a in previous.Anchors)
                priorByPhrase.TryAdd(a.Phrase, a.ResolvedDate);
        }

        if (additionalPriorAnchors is not null)
        {
            foreach (var a in additionalPriorAnchors)
                priorByPhrase.TryAdd(a.Phrase, a.ResolvedDate);
        }

        var merged = new List<OriginAnchorEntry>(fresh.Anchors.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var anyPreserved = false;
        foreach (var entry in fresh.Anchors)
        {
            string resolved;
            if (priorByPhrase.TryGetValue(entry.Phrase, out var preservedDate))
            {
                resolved = preservedDate;
                anyPreserved = true;
            }
            else
            {
                resolved = entry.ResolvedDate;
            }
            var key = $"{entry.Phrase}\u0000{resolved}";
            if (seen.Add(key))
                merged.Add(new OriginAnchorEntry(entry.Phrase, resolved));
        }

        var baseDate = anyPreserved && !string.IsNullOrWhiteSpace(previous?.BaseDate) ? previous!.BaseDate : fresh.BaseDate;
        var tz = anyPreserved && !string.IsNullOrWhiteSpace(previous?.TimeZoneId) ? previous!.TimeZoneId : fresh.TimeZoneId;
        return new OriginAnchorMetadata(baseDate, tz, merged);
    }

    /// <summary>
    /// Returns true if the set of recognized relative time phrases changed between <paramref name="oldContent"/>
    /// and <paramref name="newContent"/> (R-3 §2 / #211).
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
        switch (phrase)
        {
            case "大前天": return FormatDate(baseDate.AddDays(-3));
            case "前天": return FormatDate(baseDate.AddDays(-2));
            case "昨天":
            case "昨日": return FormatDate(baseDate.AddDays(-1));
            case "今天":
            case "今日": return FormatDate(baseDate);
            case "明天":
            case "明日": return FormatDate(baseDate.AddDays(1));
            case "后天": return FormatDate(baseDate.AddDays(2));
            case "大后天": return FormatDate(baseDate.AddDays(3));
            case "上个月底":
            case "上月底":
            case "上月末": return FormatDate(EndOfMonth(baseDate.AddMonths(-1)));
            case "本月底":
            case "这个月底":
            case "月底":
            case "月末": return FormatDate(EndOfMonth(baseDate));
            case "下月底":
            case "下个月底":
            case "下月末": return FormatDate(EndOfMonth(baseDate.AddMonths(1)));
            case "明年年底" or "明年底" or "明年年末" or "明年末":
                return FormatDate(new DateOnly(baseDate.Year + 1, 12, 31));
            case "去年年底" or "去年底" or "去年年末" or "去年末":
                return FormatDate(new DateOnly(baseDate.Year - 1, 12, 31));
            case "今年年底" or "今年底" or "今年年末" or "今年末":
            case "本年年底" or "本年底" or "本年年末" or "本年末":
            case "年底" or "年末":
                return FormatDate(new DateOnly(baseDate.Year, 12, 31));
            case "下个月":
            case "下月": return FormatYearMonth(baseDate.AddMonths(1));
            case "上个月":
            case "上月": return FormatYearMonth(baseDate.AddMonths(-1));
            case "明年": return (baseDate.Year + 1).ToString(CultureInfo.InvariantCulture);
            case "今年": return baseDate.Year.ToString(CultureInfo.InvariantCulture);
            case "去年": return (baseDate.Year - 1).ToString(CultureInfo.InvariantCulture);
            case "下周":
            case "下星期":
            case "下礼拜": return FormatDate(ResolveIsoWeekDay(baseDate, 1, DayOfWeek.Monday));
            case "上周":
            case "上星期":
            case "上礼拜": return FormatDate(ResolveIsoWeekDay(baseDate, -1, DayOfWeek.Monday));
            case "本周":
            case "这周":
            case "本星期":
            case "这星期":
            case "本礼拜":
            case "这礼拜": return FormatDate(ResolveIsoWeekDay(baseDate, 0, DayOfWeek.Monday));
        }

        return TryResolveChineseDuration(phrase, baseDate)
            ?? TryResolveChineseWeekday(phrase, baseDate);
    }

    private static string? TryResolveChineseDuration(string phrase, DateOnly baseDate)
    {
        var m = ChineseDurationPartsRegex().Match(phrase);
        if (!m.Success) return null;

        var count = ParseChineseOrAsciiInt(m.Groups[1].Value);
        if (!count.HasValue || count.Value <= 0 || count.Value > 3650) return null;

        var unit = m.Groups[2].Value;
        var direction = m.Groups[3].Value;
        var sign = direction is "前" or "以前" or "之前" ? -1 : 1;

        return unit switch
        {
            "天" or "日" => FormatDate(baseDate.AddDays(sign * count.Value)),
            "周" or "星期" or "礼拜" => FormatDate(baseDate.AddDays(sign * count.Value * 7)),
            "个月" or "月" => FormatDate(baseDate.AddMonths(sign * count.Value)),
            _ => null
        };
    }

    private static string? TryResolveChineseWeekday(string phrase, DateOnly baseDate)
    {
        int? weekOffset = null;
        string rest = string.Empty;

        string[] prefixesPlus2 = ["下下周", "下下星期", "下下礼拜"];
        string[] prefixesMinus2 = ["上上周", "上上星期", "上上礼拜"];
        string[] prefixesPlus1 = ["下周", "下星期", "下礼拜"];
        string[] prefixesMinus1 = ["上周", "上星期", "上礼拜"];
        string[] prefixesZero = ["本周", "这周", "本星期", "这星期", "本礼拜", "这礼拜"];
        string[] barePrefixes = ["周", "星期", "礼拜"];

        foreach (var p in prefixesPlus2)
            if (phrase.StartsWith(p, StringComparison.Ordinal)) { weekOffset = 2; rest = phrase[p.Length..]; break; }
        if (!weekOffset.HasValue)
            foreach (var p in prefixesMinus2)
                if (phrase.StartsWith(p, StringComparison.Ordinal)) { weekOffset = -2; rest = phrase[p.Length..]; break; }
        if (!weekOffset.HasValue)
            foreach (var p in prefixesPlus1)
                if (phrase.StartsWith(p, StringComparison.Ordinal)) { weekOffset = 1; rest = phrase[p.Length..]; break; }
        if (!weekOffset.HasValue)
            foreach (var p in prefixesMinus1)
                if (phrase.StartsWith(p, StringComparison.Ordinal)) { weekOffset = -1; rest = phrase[p.Length..]; break; }
        if (!weekOffset.HasValue)
            foreach (var p in prefixesZero)
                if (phrase.StartsWith(p, StringComparison.Ordinal)) { weekOffset = 0; rest = phrase[p.Length..]; break; }

        var isBare = false;
        if (!weekOffset.HasValue)
        {
            foreach (var p in barePrefixes)
            {
                if (phrase.StartsWith(p, StringComparison.Ordinal))
                {
                    isBare = true;
                    rest = phrase[p.Length..];
                    break;
                }
            }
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

        if (!targetDow.HasValue) return null;

        if (isBare)
            return FormatDate(ResolveUpcomingWeekday(baseDate, targetDow.Value));

        return FormatDate(ResolveIsoWeekDay(baseDate, weekOffset!.Value, targetDow.Value));
    }

    private static string? ResolveEnglishPhrase(string phrase, DateOnly baseDate)
    {
        var lower = Regex.Replace(phrase.Trim().ToLowerInvariant(), @"\s+", " ");
        switch (lower)
        {
            case "day before yesterday": return FormatDate(baseDate.AddDays(-2));
            case "yesterday": return FormatDate(baseDate.AddDays(-1));
            case "today": return FormatDate(baseDate);
            case "tomorrow": return FormatDate(baseDate.AddDays(1));
            case "day after tomorrow": return FormatDate(baseDate.AddDays(2));
            case "end of this month":
            case "end of the month":
            case "end of month": return FormatDate(EndOfMonth(baseDate));
            case "end of next month": return FormatDate(EndOfMonth(baseDate.AddMonths(1)));
            case "end of last month": return FormatDate(EndOfMonth(baseDate.AddMonths(-1)));
            case "end of this year":
            case "end of the year":
            case "end of year": return FormatDate(new DateOnly(baseDate.Year, 12, 31));
            case "next week": return FormatDate(ResolveIsoWeekDay(baseDate, 1, DayOfWeek.Monday));
            case "last week": return FormatDate(ResolveIsoWeekDay(baseDate, -1, DayOfWeek.Monday));
            case "this week": return FormatDate(ResolveIsoWeekDay(baseDate, 0, DayOfWeek.Monday));
            case "next month": return FormatYearMonth(baseDate.AddMonths(1));
            case "last month": return FormatYearMonth(baseDate.AddMonths(-1));
            case "next year": return (baseDate.Year + 1).ToString(CultureInfo.InvariantCulture);
            case "this year": return baseDate.Year.ToString(CultureInfo.InvariantCulture);
            case "last year": return (baseDate.Year - 1).ToString(CultureInfo.InvariantCulture);
        }

        return TryResolveEnglishDuration(lower, baseDate)
            ?? TryResolveEnglishWeekday(lower, baseDate);
    }

    private static string? TryResolveEnglishDuration(string lower, DateOnly baseDate)
    {
        var m = EnglishDurationPartsRegex().Match(lower);
        if (!m.Success) return null;

        var count = ParseEnglishInt(m.Groups[1].Value);
        if (!count.HasValue || count.Value <= 0 || count.Value > 3650) return null;

        var unit = m.Groups[2].Value;
        return unit switch
        {
            "day" or "days" => FormatDate(baseDate.AddDays(count.Value)),
            "week" or "weeks" => FormatDate(baseDate.AddDays(count.Value * 7)),
            "month" or "months" => FormatDate(baseDate.AddMonths(count.Value)),
            _ => null
        };
    }

    private static string? TryResolveEnglishWeekday(string lower, DateOnly baseDate)
    {
        var parts = lower.Split(' ');
        if (parts.Length != 2) return null;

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
        if (!targetDow.HasValue) return null;

        if (parts[0] is "by" or "before" or "on")
            return FormatDate(ResolveUpcomingWeekday(baseDate, targetDow.Value));

        var weekOffset = parts[0] switch
        {
            "this" => 0,
            "next" => 1,
            "last" => -1,
            _ => (int?)null
        };
        return weekOffset.HasValue ? FormatDate(ResolveIsoWeekDay(baseDate, weekOffset.Value, targetDow.Value)) : null;
    }

    /// <summary>ISO Monday-based week calculation: Monday=0 .. Sunday=6.</summary>
    private static DateOnly ResolveIsoWeekDay(DateOnly baseDate, int weekOffset, DayOfWeek target)
    {
        static int IsoIndex(DayOfWeek dow) => dow == DayOfWeek.Sunday ? 6 : (int)dow - 1;
        var monday = baseDate.AddDays(-IsoIndex(baseDate.DayOfWeek));
        return monday.AddDays(weekOffset * 7 + IsoIndex(target));
    }

    /// <summary>Resolves bare weekday deadlines like "周五前" or "by Friday" to today or the next occurrence.</summary>
    private static DateOnly ResolveUpcomingWeekday(DateOnly baseDate, DayOfWeek target)
    {
        var delta = ((int)target - (int)baseDate.DayOfWeek + 7) % 7;
        return baseDate.AddDays(delta);
    }

    private static int? ParseChineseOrAsciiInt(string raw)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return n;

        return raw switch
        {
            "一" => 1,
            "二" or "两" => 2,
            "三" => 3,
            "四" => 4,
            "五" => 5,
            "六" => 6,
            "七" => 7,
            "八" => 8,
            "九" => 9,
            "十" => 10,
            _ => null
        };
    }

    private static int? ParseEnglishInt(string raw)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return n;

        return raw switch
        {
            "one" or "a" => 1,
            "two" => 2,
            "three" => 3,
            "four" => 4,
            "five" => 5,
            "six" => 6,
            "seven" => 7,
            "eight" => 8,
            "nine" => 9,
            "ten" => 10,
            _ => null
        };
    }

    private static DateOnly EndOfMonth(DateOnly date) =>
        new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));

    private static string FormatDate(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string FormatYearMonth(DateOnly date) =>
        date.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    // Carefully ordered longest-first with negative lookbehind/lookahead guards preventing false positives:
    // - "6月底" / "每月底" / "每个月底" do NOT match relative "月底"
    // - "以后天天" / "然后天津" / "说明天线" / "从前天真" do NOT match "后天"/"明天"/"前天"
    // - "下下周三" matches before "下周三"; "上个月底" matches before "上个月"
    [GeneratedRegex(
        @"(?:" +
        @"大前天|(?<![从以目日])前天(?![天真气])|昨天(?![天])|昨日|(?<![至迄如])今天(?![天])|今日|(?<![说证查表澄阐声])明天(?![天线])|(?<=说)明天(?![天线气])|明日|大后天|(?<![以然之其此随后])后天(?![天津线性])|" +
        @"(?:下下周|上上周|下下星期|上上星期|下下礼拜|上上礼拜|本周|这周|下周|上周|本星期|这星期|下星期|上星期|本礼拜|这礼拜|下礼拜|上礼拜)[一二三四五六日天]|" +
        @"(?<![每各个上本下这单双隔逢])(?:星期|礼拜)[一二三四五六日天]|" +
        @"(?<![每各个上本下这单双隔逢])周[一二三四五六日天](?=前|之前|以前|截止|上线|发布|发版|完成|交|复盘|开会|评审)|" +
        @"(?:[一二两三四五六七八九十]|\d+)\s*(?:天|日|周|星期|礼拜|个月)(?:后|以后|之后|内|以内)|" +
        @"上个月底|上月底|上月末|下个月底|下月底|下月末|本月底|这个月底|(?<![0-9一二三四五六七八九十两每各个上本下这月])(?:月底|月末)|" +
        @"(?<![0-9一二三四五六七八九十每各个])(?:[明去今本]年年?[底末]|(?<!年)年[底末])|" +
        @"(?:下周|上周|本周|这周|下星期|上星期|本星期|这星期|下礼拜|上礼拜|本礼拜|这礼拜)(?![一二三四五六日天])|" +
        @"下个月|下月|上个月|上月|明年|今年|去年" +
        @")",
        RegexOptions.CultureInvariant)]
    private static partial Regex ChineseRelativeRegex();

    [GeneratedRegex(
        @"^([一二两三四五六七八九十]|\d+)\s*(天|日|周|星期|礼拜|个月)(后|以后|之后|内|以内)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ChineseDurationPartsRegex();

    [GeneratedRegex(
        @"\b(?:day\s+before\s+yesterday|day\s+after\s+tomorrow|yesterday|today|tomorrow|" +
        @"in\s+(?:\d+|one|two|three|four|five|six|seven|eight|nine|ten)\s+(?:days?|weeks?|months?)|" +
        @"end\s+of\s+(?:(?:this|next|last|the)\s+)?(?:month|year)|" +
        @"(?:this|next|last)\s+(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday|week|month|year)|" +
        @"(?:by|before|on)\s+(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishRelativeRegex();

    [GeneratedRegex(
        @"^in\s+(\d+|one|two|three|four|five|six|seven|eight|nine|ten)\s+(days?|weeks?|months?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishDurationPartsRegex();
}
