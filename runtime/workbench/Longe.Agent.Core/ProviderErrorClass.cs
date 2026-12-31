// D-108, R-8, R-9, R-21, #275. Pure provider error classifier shared across desktop and worker runtimes.
// Classifies unreachable endpoints (UNREACHABLE) and quota exhaustion (QUOTA) on the first attempt without
// retrying, and extracts optional recovery timestamps while strictly never propagating raw upstream text (R-8).
//
// Quota vocabulary regex and reset-time extraction patterns ported from yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/retry-classify.ts

using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core;

public sealed record ProviderErrorClassification(
    string Code,
    bool Retryable,
    TimeSpan? RetryAfter = null,
    DateTimeOffset? ResetAt = null);

public static class ProviderErrorClass
{
    public const int MaxBodyPrefixBytes = 4096;
    private static readonly TimeSpan MaxReasonableResetWindow = TimeSpan.FromDays(31);

    // Closed vocabulary for quota/usage-limit exhaustion (ported from Alma retry-classify.ts + #275).
    // Uses NonBacktracking to guarantee linear-time matching on untrusted upstream error bodies.
    private static readonly Regex QuotaPattern = new(
        @"usage limit|usage_limit|hit your (?:(?:weekly|daily|\d+-hour|session)\s+)?(?:usage\s+)?limit|\d+-hour limit\b|weekly limit\b|insufficient_quota|exceeded your current quota|quota (?:has been )?exceeded|quota_exceeded|out of credits|credit balance is too low|insufficient (?:balance|credits?|quota)|billing hard limit|余额不足|额度已用[尽完]|额度不足|用量已达上限|配额已用[尽完]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RetryAfterTextPattern = new(
        @"\bretry[-_\s]?after\s*[:=]\s*(\d+(?:\.\d+)?)\s*(ms|s|sec|secs|seconds?|m|min|mins|minutes?|h|hr|hrs|hours?)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RelativeTextPattern = new(
        @"\b(?:try again|resets?)\s+in\s+(?:(\d+)\s*(?:hours?|hrs?|h)(?:\s*(?:,|and)\s*|\s+)?)?(?:(\d+)\s*(?:minutes?|mins?|m)(?:\s*(?:,|and)\s*|\s+)?)?(?:(\d+)\s*(?:seconds?|secs?|s))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex RelativeChinesePattern = new(
        @"(?:(\d+)\s*小时(?:\s*(\d+)\s*分钟?)?|(\d+)\s*分钟?)\s*后(?:恢复|重置|再试)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex IsoTextPattern = new(
        @"(?:before|after|until|at|resets?(?:\s+at)?)\s+(\d{4}-\d{2}-\d{2}[T ]\d{1,2}:\d{2}(?::\d{2})?)\s*(?:\(?\s*(?:UTC|GMT)\s*([+-]\d{1,2})?(?::?(\d{2}))?\s*\)?|Z)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex IanaClockPattern = new(
        @"(?:before|after|until|try again\s+at|resets?(?:\s+at)?)\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\s*\(([A-Za-z_]+(?:/[A-Za-z0-9_+-]+)+)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex OffsetClockPattern = new(
        @"(?:before|after|until|at|resets?(?:\s+at)?|将于|预计)?\s*(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\s*\(?\s*(?:UTC|GMT)\s*([+-]\d{1,2})?(?::?(\d{2}))?\s*\)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ChineseClockPattern = new(
        @"(?:将于|预计|到|在)?\s*(\d{1,2}):(\d{2})\s*(?:后)?(?:恢复|重置|可用)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex CompactDurationHeaderPattern = new(
        @"^(?:(\d+)d)?(?:(\d+)h)?(?:(\d+)m)?(?:(\d+(?:\.\d+)?)s)?(?:(\d+)ms)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly string[] ResetHeaderNames =
    [
        "anthropic-ratelimit-unified-reset",
        "x-quota-reset",
        "x-ratelimit-reset",
        "x-ratelimit-reset-requests",
        "x-ratelimit-reset-tokens"
    ];

    public static bool MatchesQuota(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        var slice = text.Length > MaxBodyPrefixBytes ? text.Substring(0, MaxBodyPrefixBytes) : text;
        return QuotaPattern.IsMatch(slice);
    }

    public static bool MatchesCapacity(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        var slice = text.Length > MaxBodyPrefixBytes ? text.Substring(0, MaxBodyPrefixBytes) : text;
        return slice.Contains("context_length", StringComparison.OrdinalIgnoreCase) ||
               slice.Contains("maximum context", StringComparison.OrdinalIgnoreCase) ||
               slice.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase) ||
               slice.Contains("too many tokens", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Classifies an <see cref="HttpRequestException"/> (before any stream output has arrived).
    /// DNS failures and refused connections map to UNREACHABLE (non-retryable); mid-flight resets stay TRANSPORT.
    /// </summary>
    public static ProviderErrorClassification ClassifyException(HttpRequestException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        SocketError? socketError = FindInnerSocketError(exception);
        return Classify(
            statusCode: exception.StatusCode is { } sc ? (int)sc : null,
            headers: null,
            bodyPrefix: null,
            httpRequestError: exception.HttpRequestError,
            socketError: socketError,
            now: null);
    }

    /// <summary>
    /// Pure classifier accepting HTTP status, response headers, bounded body prefix (at most 4 KiB),
    /// and transport error kind. Strictly returns closed codes and optional recovery timestamps (R-8).
    /// </summary>
    public static ProviderErrorClassification Classify(
        int? statusCode,
        IReadOnlyDictionary<string, string>? headers,
        string? bodyPrefix,
        HttpRequestError? httpRequestError = null,
        SocketError? socketError = null,
        DateTimeOffset? now = null)
    {
        var referenceNow = now ?? DateTimeOffset.UtcNow;

        if (httpRequestError is { } reqErr)
        {
            if (reqErr == HttpRequestError.NameResolutionError)
                return new("UNREACHABLE", Retryable: false);

            if (reqErr is HttpRequestError.ConnectionError or HttpRequestError.Unknown &&
                socketError is SocketError.ConnectionRefused or SocketError.HostNotFound)
                return new("UNREACHABLE", Retryable: false);

            if (statusCode == null)
                return new("TRANSPORT", Retryable: true);
        }
        else if (statusCode == null && socketError is SocketError.ConnectionRefused or SocketError.HostNotFound)
        {
            return new("UNREACHABLE", Retryable: false);
        }

        if (statusCode is not { } status)
            return new("TRANSPORT", Retryable: true);

        var boundedBody = bodyPrefix is { Length: > MaxBodyPrefixBytes }
            ? bodyPrefix.Substring(0, MaxBodyPrefixBytes)
            : bodyPrefix;

        var retryAfter = TryExtractRetryAfter(headers, referenceNow);

        if (status == 402)
        {
            var resetAt = TryExtractResetAt(headers, boundedBody, referenceNow);
            return new("QUOTA", Retryable: false, RetryAfter: null, ResetAt: resetAt);
        }

        if (status == 429)
        {
            if (MatchesQuota(boundedBody))
            {
                var resetAt = TryExtractResetAt(headers, boundedBody, referenceNow);
                return new("QUOTA", Retryable: false, RetryAfter: null, ResetAt: resetAt);
            }
            return new("RATE_LIMIT", Retryable: true, RetryAfter: retryAfter);
        }

        if (status == 403)
        {
            if (MatchesQuota(boundedBody))
            {
                var resetAt = TryExtractResetAt(headers, boundedBody, referenceNow);
                return new("QUOTA", Retryable: false, RetryAfter: null, ResetAt: resetAt);
            }
            return new("FORBIDDEN", Retryable: false, RetryAfter: retryAfter);
        }

        if (status == 400)
        {
            var code400 = MatchesCapacity(boundedBody) ? "CAPACITY" : "MODEL_ERROR";
            return new(code400, Retryable: false, RetryAfter: retryAfter);
        }

        var code = status switch
        {
            401 => "AUTH",
            404 => "MODEL",
            408 => "TIMEOUT",
            >= 300 and < 400 => "REDIRECT",
            >= 500 => "SERVER",
            _ => "MODEL_ERROR"
        };

        var retryable = code is "SERVER" or "TIMEOUT";
        return new(code, Retryable: retryable, RetryAfter: retryAfter);
    }

    public static TimeSpan? TryExtractRetryAfter(IReadOnlyDictionary<string, string>? headers, DateTimeOffset now)
    {
        if (headers == null || headers.Count == 0)
            return null;

        if (TryGetHeader(headers, "retry-after-ms", out var rawMs) &&
            double.TryParse(rawMs, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) &&
            double.IsFinite(ms) && ms >= 0)
        {
            return TimeSpan.FromMilliseconds(Math.Min(ms, MaxReasonableResetWindow.TotalMilliseconds));
        }

        if (TryGetHeader(headers, "retry-after", out var raw))
        {
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs) &&
                double.IsFinite(secs) && secs >= 0)
            {
                return TimeSpan.FromSeconds(Math.Min(secs, MaxReasonableResetWindow.TotalSeconds));
            }
            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
            {
                var delta = date - now;
                return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
            }
        }

        return null;
    }

    public static DateTimeOffset? TryExtractResetAt(
        IReadOnlyDictionary<string, string>? headers,
        string? bodyPrefix,
        DateTimeOffset now)
    {
        if (headers != null && headers.Count > 0)
        {
            if (TryExtractRetryAfter(headers, now) is { } after && after > TimeSpan.Zero && after <= MaxReasonableResetWindow)
                return now + after;

            foreach (var name in ResetHeaderNames)
            {
                if (!TryGetHeader(headers, name, out var val))
                    continue;
                if (TryParseResetHeaderValue(val, now) is { } headerReset)
                    return headerReset;
            }
        }

        if (string.IsNullOrWhiteSpace(bodyPrefix))
            return null;

        var text = bodyPrefix.Length > MaxBodyPrefixBytes ? bodyPrefix.Substring(0, MaxBodyPrefixBytes) : bodyPrefix;
        return TryParseResetFromText(text, now);
    }

    // Upstream controls every digit here. A number that no date can hold means "no recovery time",
    // never a failure of the classifier itself.
    public static DateTimeOffset? TryParseResetFromText(string text, DateTimeOffset now) =>
        OrNullWhenOutOfRange(ParseResetText, text, now);

    private static DateTimeOffset? OrNullWhenOutOfRange(
        Func<string, DateTimeOffset, DateTimeOffset?> parse, string text, DateTimeOffset now)
    {
        try { return parse(text, now); }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException) { return null; }
    }

    private static DateTimeOffset? ParseResetText(string text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var ra = RetryAfterTextPattern.Match(text);
        if (ra.Success && double.TryParse(ra.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
            double.IsFinite(n) && n > 0)
        {
            var u = ra.Groups[2].Value.ToLowerInvariant();
            var ms = u == "ms" ? n : u.StartsWith('h') ? n * 3_600_000 : u.StartsWith('m') ? n * 60_000 : n * 1000;
            return ClampReset(now.AddMilliseconds(ms), now);
        }

        var rel = RelativeTextPattern.Match(text);
        if (rel.Success && (rel.Groups[1].Success || rel.Groups[2].Success || rel.Groups[3].Success))
        {
            long h = rel.Groups[1].Success ? long.Parse(rel.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            long m = rel.Groups[2].Success ? long.Parse(rel.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            long s = rel.Groups[3].Success ? long.Parse(rel.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            var total = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m) + TimeSpan.FromSeconds(s);
            if (total > TimeSpan.Zero)
                return ClampReset(now + total, now);
        }

        var relZh = RelativeChinesePattern.Match(text);
        if (relZh.Success)
        {
            long h = relZh.Groups[1].Success ? long.Parse(relZh.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            long m = relZh.Groups[2].Success ? long.Parse(relZh.Groups[2].Value, CultureInfo.InvariantCulture) :
                     relZh.Groups[3].Success ? long.Parse(relZh.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            var total = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m);
            if (total > TimeSpan.Zero)
                return ClampReset(now + total, now);
        }

        var iso = IsoTextPattern.Match(text);
        if (iso.Success)
        {
            var rawStamp = iso.Groups[1].Value.Replace(' ', 'T');
            if (DateTime.TryParse(rawStamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                var offH = iso.Groups[2].Success ? int.Parse(iso.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                var offM = iso.Groups[3].Success ? int.Parse(iso.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
                var sign = offH < 0 ? -1 : 1;
                var offset = TimeSpan.FromMinutes(offH * 60 + sign * offM);
                if (offset >= TimeSpan.FromHours(-14) && offset <= TimeSpan.FromHours(14))
                {
                    var dto = new DateTimeOffset(dt, offset).ToUniversalTime();
                    return ClampReset(dto, now);
                }
            }
        }

        var iana = IanaClockPattern.Match(text);
        if (iana.Success && (iana.Groups[2].Success || iana.Groups[3].Success))
        {
            var h = int.Parse(iana.Groups[1].Value, CultureInfo.InvariantCulture);
            var m = iana.Groups[2].Success ? int.Parse(iana.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var ap = iana.Groups[3].Value.ToLowerInvariant();
            if (ap == "pm" && h < 12) h += 12;
            if (ap == "am" && h == 12) h = 0;
            if (h <= 23 && m <= 59 && TimeZoneInfo.TryFindSystemTimeZoneById(iana.Groups[4].Value.Trim(), out var tz))
            {
                var localNow = TimeZoneInfo.ConvertTime(now, tz);
                var candidateLocal = new DateTime(localNow.Year, localNow.Month, localNow.Day, h, m, 0, DateTimeKind.Unspecified);
                var candidate = ToZonedUtc(candidateLocal, tz);
                if (candidate <= now)
                    candidate = ToZonedUtc(candidateLocal.AddDays(1), tz);
                return ClampReset(candidate, now);
            }
        }

        var clockMatch = OffsetClockPattern.Match(text);
        if (clockMatch.Success && (clockMatch.Groups[2].Success || clockMatch.Groups[3].Success))
        {
            var h = int.Parse(clockMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var m = clockMatch.Groups[2].Success ? int.Parse(clockMatch.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var ap = clockMatch.Groups[3].Value.ToLowerInvariant();
            if (ap == "pm" && h < 12) h += 12;
            if (ap == "am" && h == 12) h = 0;
            if (h <= 23 && m <= 59)
            {
                var offH = clockMatch.Groups[4].Success ? int.Parse(clockMatch.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
                var offM = clockMatch.Groups[5].Success ? int.Parse(clockMatch.Groups[5].Value, CultureInfo.InvariantCulture) : 0;
                var sign = offH < 0 ? -1 : 1;
                var offset = TimeSpan.FromMinutes(offH * 60 + sign * offM);
                if (offset >= TimeSpan.FromHours(-14) && offset <= TimeSpan.FromHours(14))
                {
                    var inZone = now.ToOffset(offset);
                    var candidate = new DateTimeOffset(inZone.Year, inZone.Month, inZone.Day, h, m, 0, offset).ToUniversalTime();
                    while (candidate <= now) candidate = candidate.AddDays(1);
                    while (candidate - now > TimeSpan.FromHours(24)) candidate = candidate.AddDays(-1);
                    return ClampReset(candidate, now);
                }
            }
        }

        var zhClock = ChineseClockPattern.Match(text);
        if (zhClock.Success)
        {
            var h = int.Parse(zhClock.Groups[1].Value, CultureInfo.InvariantCulture);
            var m = int.Parse(zhClock.Groups[2].Value, CultureInfo.InvariantCulture);
            if (h <= 23 && m <= 59)
            {
                var offset = now.Offset;
                var candidate = new DateTimeOffset(now.Year, now.Month, now.Day, h, m, 0, offset);
                if (candidate <= now) candidate = candidate.AddDays(1);
                return ClampReset(candidate.ToUniversalTime(), now);
            }
        }

        return null;
    }

    private static DateTimeOffset? TryParseResetHeaderValue(string raw, DateTimeOffset now) =>
        OrNullWhenOutOfRange(ParseResetHeader, raw, now);

    private static DateTimeOffset? ParseResetHeader(string raw, DateTimeOffset now)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return null;

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
        {
            if (num >= 1_000_000_000_000L)
                return ClampReset(DateTimeOffset.FromUnixTimeMilliseconds(num), now);
            if (num >= 1_000_000_000L)
                return ClampReset(DateTimeOffset.FromUnixTimeSeconds(num), now);
            if (num > 0)
                return ClampReset(now.AddSeconds(num), now);
            return null;
        }

        var dur = CompactDurationHeaderPattern.Match(trimmed);
        if (dur.Success && trimmed.Any(char.IsLetter))
        {
            var total = TimeSpan.Zero;
            if (dur.Groups[1].Success) total += TimeSpan.FromDays(long.Parse(dur.Groups[1].Value, CultureInfo.InvariantCulture));
            if (dur.Groups[2].Success) total += TimeSpan.FromHours(long.Parse(dur.Groups[2].Value, CultureInfo.InvariantCulture));
            if (dur.Groups[3].Success) total += TimeSpan.FromMinutes(long.Parse(dur.Groups[3].Value, CultureInfo.InvariantCulture));
            if (dur.Groups[4].Success) total += TimeSpan.FromSeconds(double.Parse(dur.Groups[4].Value, CultureInfo.InvariantCulture));
            if (dur.Groups[5].Success) total += TimeSpan.FromMilliseconds(long.Parse(dur.Groups[5].Value, CultureInfo.InvariantCulture));
            if (total > TimeSpan.Zero)
                return ClampReset(now + total, now);
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return ClampReset(parsed, now);

        return null;
    }

    private static DateTimeOffset ToZonedUtc(DateTime localWallTime, TimeZoneInfo tz)
    {
        if (tz.IsInvalidTime(localWallTime))
            localWallTime = localWallTime.AddHours(1);
        var offset = tz.GetUtcOffset(localWallTime);
        return new DateTimeOffset(localWallTime, offset).ToUniversalTime();
    }

    private static DateTimeOffset? ClampReset(DateTimeOffset candidate, DateTimeOffset now)
    {
        var delta = candidate - now;
        return delta > TimeSpan.Zero && delta <= MaxReasonableResetWindow ? candidate.ToUniversalTime() : null;
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string lowerName, out string value)
    {
        foreach (var (k, v) in headers)
        {
            if (string.Equals(k, lowerName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
            {
                value = v.Trim();
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static SocketError? FindInnerSocketError(Exception ex)
    {
        Exception? cur = ex;
        for (var depth = 0; cur != null && depth < 8; depth++, cur = cur.InnerException)
        {
            if (cur is SocketException se)
                return se.SocketErrorCode;
        }
        return null;
    }
}
