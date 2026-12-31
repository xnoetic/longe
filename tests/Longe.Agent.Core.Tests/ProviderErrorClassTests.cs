// D-108, R-8, R-9, R-21, #275. Vector tests and synthetic fault probes for ProviderErrorClass.
//
// Quota classification and reset-time vectors ported from yetone/alma (MIT License):
//   - https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/retry-classify.ts

using System.Net.Http;
using System.Net.Sockets;
using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

public sealed class ProviderErrorClassTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 26, 8, 0, 0, TimeSpan.Zero); // 16:00 UTC+8

    [Fact]
    public void TransportClassification_UnreachableVsRetryableTransport()
    {
        var dns = ProviderErrorClass.Classify(null, null, null, HttpRequestError.NameResolutionError);
        Assert.Equal("UNREACHABLE", dns.Code);
        Assert.False(dns.Retryable);

        var refused = ProviderErrorClass.Classify(null, null, null, HttpRequestError.ConnectionError, SocketError.ConnectionRefused);
        Assert.Equal("UNREACHABLE", refused.Code);
        Assert.False(refused.Retryable);

        var hostNotFound = ProviderErrorClass.Classify(null, null, null, HttpRequestError.ConnectionError, SocketError.HostNotFound);
        Assert.Equal("UNREACHABLE", hostNotFound.Code);
        Assert.False(hostNotFound.Retryable);

        // Nested SocketException wrapped inside HttpRequestException.
        var wrapped = new HttpRequestException(HttpRequestError.ConnectionError, "connect failed",
            new SocketException((int)SocketError.ConnectionRefused));
        var fromEx = ProviderErrorClass.ClassifyException(wrapped);
        Assert.Equal("UNREACHABLE", fromEx.Code);
        Assert.False(fromEx.Retryable);

        // Mid-connection reset stays TRANSPORT (retryable).
        var reset = ProviderErrorClass.Classify(null, null, null, HttpRequestError.ConnectionError, SocketError.ConnectionReset);
        Assert.Equal("TRANSPORT", reset.Code);
        Assert.True(reset.Retryable);

        var resetEx = new HttpRequestException(HttpRequestError.ConnectionError, "reset",
            new SocketException((int)SocketError.ConnectionReset));
        var fromResetEx = ProviderErrorClass.ClassifyException(resetEx);
        Assert.Equal("TRANSPORT", fromResetEx.Code);
        Assert.True(fromResetEx.Retryable);
    }

    [Theory]
    [InlineData(429, "{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"You exceeded your current quota\"}}")]
    [InlineData(429, "You have hit your weekly usage limit. Try again before 18:00 UTC+8.")]
    [InlineData(429, "You have hit your 5-hour limit. Please wait.")]
    [InlineData(429, "Your account is out of credits.")]
    [InlineData(429, "Your credit balance is too low to access the API.")]
    [InlineData(429, "Billing hard limit has been reached.")]
    [InlineData(429, "当前账户余额不足，请充值后再试")]
    [InlineData(429, "本周用量已达上限，18:00 后恢复")]
    [InlineData(429, "额度已用尽")]
    [InlineData(402, "{\"error\":\"Payment Required\"}")]
    [InlineData(402, "")]
    [InlineData(403, "{\"error\":{\"message\":\"insufficient_quota for organization\"}}")]
    [InlineData(403, "账户余额不足，暂停调用")]
    public void HttpClassification_QuotaExhaustedMapsToQuotaWithNoRetry(int status, string body)
    {
        var result = ProviderErrorClass.Classify(status, null, body, now: FixedNow);
        Assert.Equal("QUOTA", result.Code);
        Assert.False(result.Retryable);
        Assert.Null(result.RetryAfter);
    }

    [Fact]
    public void HttpClassification_Ordinary429And403KeepRateLimitAndForbidden()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Retry-After"] = "4" };
        var rateLimit = ProviderErrorClass.Classify(429, headers,
            "{\"error\":{\"type\":\"rate_limit_error\",\"message\":\"Rate limit reached for requests per minute.\"}}",
            now: FixedNow);
        Assert.Equal("RATE_LIMIT", rateLimit.Code);
        Assert.True(rateLimit.Retryable);
        Assert.Equal(TimeSpan.FromSeconds(4), rateLimit.RetryAfter);

        var forbidden = ProviderErrorClass.Classify(403, null,
            "{\"error\":{\"message\":\"API key lacks permission for this model\"}}", now: FixedNow);
        Assert.Equal("FORBIDDEN", forbidden.Code);
        Assert.False(forbidden.Retryable);

        var capacity = ProviderErrorClass.Classify(400, null,
            "{\"error\":{\"message\":\"This model's maximum context length is 128000 tokens\"}}", now: FixedNow);
        Assert.Equal("CAPACITY", capacity.Code);
        Assert.False(capacity.Retryable);

        Assert.Equal("AUTH", ProviderErrorClass.Classify(401, null, null, now: FixedNow).Code);
        Assert.Equal("MODEL", ProviderErrorClass.Classify(404, null, null, now: FixedNow).Code);
        Assert.Equal("SERVER", ProviderErrorClass.Classify(503, null, null, now: FixedNow).Code);
        Assert.True(ProviderErrorClass.Classify(503, null, null, now: FixedNow).Retryable);
    }

    [Fact]
    public void ResetTimeExtraction_ParsesHeadersAndTextFormats()
    {
        // 1. Retry-After seconds header
        var h1 = new Dictionary<string, string> { ["Retry-After"] = "1800" };
        Assert.Equal(FixedNow.AddMinutes(30), ProviderErrorClass.TryExtractResetAt(h1, null, FixedNow));

        // 2. retry-after-ms header
        var h2 = new Dictionary<string, string> { ["retry-after-ms"] = "90000" };
        Assert.Equal(FixedNow.AddSeconds(90), ProviderErrorClass.TryExtractResetAt(h2, null, FixedNow));

        // 3. Unix epoch reset header
        var targetEpoch = FixedNow.AddHours(3).ToUnixTimeSeconds();
        var h3 = new Dictionary<string, string> { ["anthropic-ratelimit-unified-reset"] = targetEpoch.ToString() };
        Assert.Equal(FixedNow.AddHours(3), ProviderErrorClass.TryExtractResetAt(h3, null, FixedNow));

        // 4. Compact duration header (2h15m)
        var h4 = new Dictionary<string, string> { ["x-ratelimit-reset-requests"] = "2h15m" };
        Assert.Equal(FixedNow.AddHours(2).AddMinutes(15), ProviderErrorClass.TryExtractResetAt(h4, null, FixedNow));

        // 5. Body relative English
        Assert.Equal(FixedNow.AddHours(2).AddMinutes(15),
            ProviderErrorClass.TryParseResetFromText("Usage limit reached, resets in 2h 15m.", FixedNow));

        // 6. Body relative Chinese
        Assert.Equal(FixedNow.AddHours(2).AddMinutes(30),
            ProviderErrorClass.TryParseResetFromText("额度已用尽，2小时30分钟后恢复", FixedNow));

        // 7. Body UTC+8 clock ("18:00 UTC+8" when FixedNow is 08:00Z = 16:00 UTC+8 -> 10:00Z)
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero),
            ProviderErrorClass.TryParseResetFromText("You hit your usage limit, try again before 18:00 UTC+8.", FixedNow));

        // 8. Body ISO timestamp
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 18, 0, 0, TimeSpan.Zero),
            ProviderErrorClass.TryParseResetFromText("Quota exceeded until 2026-12-26 18:00 UTC.", FixedNow));

        // 9. Body IANA timezone ("11:30am (America/Los_Angeles)" on 2026-12-26 is PST = UTC-8 -> 19:30Z)
        var ianaReset = ProviderErrorClass.TryParseResetFromText("Resets at 11:30am (America/Los_Angeles)", FixedNow);
        Assert.NotNull(ianaReset);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 19, 30, 0, TimeSpan.Zero), ianaReset);

        // 10. Body retry-after: 3600
        Assert.Equal(FixedNow.AddHours(1),
            ProviderErrorClass.TryParseResetFromText("quota exceeded; retry-after: 3600", FixedNow));
    }

    [Fact]
    public void Classification_NeverPropagatesUpstreamBodyText_R8()
    {
        const string canary = "SECRET_UPSTREAM_TENANT_CANARY_XYZ";
        var result = ProviderErrorClass.Classify(429, null,
            $"insufficient_quota: {canary} resets in 2h", now: FixedNow);

        Assert.Equal("QUOTA", result.Code);
        Assert.Equal(FixedNow.AddHours(2), result.ResetAt);
        Assert.DoesNotContain(canary, result.ToString(), StringComparison.Ordinal);
    }

    // #275 Synthetic Fault Probes: short-circuiting UNREACHABLE or QUOTA classification MUST turn probes red.
    [Fact]
    public void SyntheticFaultProbes_ShortCircuitingClassifierFailsProbe()
    {
        static ProviderErrorClassification ClassifyWithToggle(bool guardActive, int? status, string? body,
            HttpRequestError? reqErr = null, SocketError? sockErr = null)
        {
            if (!guardActive)
            {
                if (status == null) return new("TRANSPORT", Retryable: true);
                if (status == 429) return new("RATE_LIMIT", Retryable: true);
                return new("MODEL_ERROR", Retryable: false);
            }
            return ProviderErrorClass.Classify(status, null, body, reqErr, sockErr, FixedNow);
        }

        // Probe 1: ConnectionRefused must be UNREACHABLE + non-retryable.
        var unreachGuarded = ClassifyWithToggle(true, null, null, HttpRequestError.ConnectionError, SocketError.ConnectionRefused);
        var unreachBypassed = ClassifyWithToggle(false, null, null, HttpRequestError.ConnectionError, SocketError.ConnectionRefused);
        Assert.Equal(("UNREACHABLE", false), (unreachGuarded.Code, unreachGuarded.Retryable));
        Assert.NotEqual("UNREACHABLE", unreachBypassed.Code);

        // Probe 2: 429 insufficient_quota must be QUOTA + non-retryable.
        var quotaGuarded = ClassifyWithToggle(true, 429, "insufficient_quota: resets in 1h");
        var quotaBypassed = ClassifyWithToggle(false, 429, "insufficient_quota: resets in 1h");
        Assert.Equal(("QUOTA", false), (quotaGuarded.Code, quotaGuarded.Retryable));
        Assert.NotEqual("QUOTA", quotaBypassed.Code);
    }

    // R-8, D-108 (#275). The numbers come from upstream; one too large for a date only loses the recovery time.
    [Theory]
    [InlineData("usage limit reached, resets in 99999999999999999999 hours", null)]
    [InlineData("usage limit reached, resets in 9999999999999 hours", null)]
    [InlineData("usage limit reached, retry after: 99999999999999999999999 hours", null)]
    [InlineData("用量已达上限，99999999999999999999 小时后恢复", null)]
    [InlineData("usage limit reached until 0001-01-01 00:00 UTC+8", null)]
    [InlineData("usage limit reached", "9223372036854775807")]
    [InlineData("usage limit reached", "99999999999999999999h")]
    public void ResetTime_OutOfRangeNumbersKeepQuotaWithoutARecoveryTime(string body, string? header)
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var headers = header == null ? null : new Dictionary<string, string> { ["x-quota-reset"] = header };
        var result = ProviderErrorClass.Classify(429, headers, body, now: now);
        Assert.Equal("QUOTA", result.Code);
        Assert.Null(result.ResetAt);
    }
}
