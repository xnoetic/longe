using System.Net;
using System.Text;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// D-41 / R-33 / S-63. Wire contract tests for all 13 read-only usage providers,
// ported from longe-legacy 7d9f6a6 (tests/Longe.Usage.Providers.Tests/ProviderContractTests.cs).
public sealed class UsageProviderTests
{
    private static UsageAccount Account(string provider, string? endpoint = null) =>
        new("account", 1, provider, "测试", true, endpoint, new(), DateTimeOffset.UtcNow);

    private static Dictionary<string, string> Credentials => new()
    {
        ["apiKey"] = "secret-key",
        ["accessToken"] = "secret-token",
        ["cookie"] = "session_token=secret-cookie",
        ["organizationId"] = "org-fixture",
        ["projectId"] = "project-fixture",
    };

    private static IUsageProvider Provider(HttpClient http, string id) =>
        Assert.Single(new UsageProviderCatalog(http).Providers, p => p.Definition.Id == id);

    private static string Fixture(string id) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "UsageFixtures", id + ".json"));

    [Theory]
    [InlineData("codex", "https://chatgpt.com/backend-api/wham/usage", "GET", "Bearer secret-token", 75)]
    [InlineData("claude", "https://api.anthropic.com/api/oauth/usage", "GET", "Bearer secret-token", 87.5)]
    [InlineData("opencode-go", "https://opencode.ai/zen/go/v1/usage", "GET", "Bearer secret-key", 99.5)]
    [InlineData("commandcode", "https://api.commandcode.ai/internal/billing/credits", "GET", null, 75)]
    [InlineData("kimi", "https://api.kimi.com/coding/v1/usages", "GET", "Bearer secret-key", 99.44)]
    [InlineData("bigmodel", "https://open.bigmodel.cn/api/monitor/usage/quota/limit", "GET", "Bearer secret-key", 75)]
    [InlineData("zai", "https://api.z.ai/api/monitor/usage/quota/limit", "GET", "Bearer secret-key", 75)]
    [InlineData("devin", "https://app.devin.ai/api/org-fixture/billing/quota/usage", "GET", "Bearer secret-token", 88)]
    [InlineData("kiro", "https://q.us-east-1.amazonaws.com/getUsageLimits?origin=AI_EDITOR&resourceType=AGENTIC_REQUEST", "GET", "Bearer secret-token", 74.95)]
    [InlineData("grok", "https://cli-chat-proxy.grok.com/v1/billing?format=credits", "GET", "Bearer secret-token", 62.5)]
    [InlineData("antigravity", "https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota", "POST", "Bearer secret-token", 75)]
    [InlineData("sub2api", "https://example.test/gateway/v1/usage?days=30&timezone=UTC", "GET", "Bearer secret-key", 75)]
    public async Task Real_wire_contract_and_remaining_direction(string id, string url, string method, string? authorization, double percent)
    {
        using var handler = new Handler(async request =>
        {
            if (id == "kimi" && request.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal))
                return Response("""{"user_level_name":"Allegro","goods_version":2}""");
            Assert.Equal(url, request.RequestUri!.AbsoluteUri);
            Assert.Equal(method, request.Method.Method);
            Assert.Equal(authorization, request.Headers.Authorization?.ToString());
            if (id == "commandcode") Assert.Equal("session_token=secret-cookie", Assert.Single(request.Headers.GetValues("Cookie")));
            if (id == "claude")
            {
                Assert.Equal("oauth-2025-04-20", Assert.Single(request.Headers.GetValues("anthropic-beta")));
                Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
                Assert.Equal("", await request.Content!.ReadAsStringAsync());
            }
            if (id == "devin") Assert.Equal("org-fixture", Assert.Single(request.Headers.GetValues("x-cog-org-id")));
            if (id == "grok") Assert.Equal("xai-grok-cli", Assert.Single(request.Headers.GetValues("x-xai-token-auth")));
            if (id == "antigravity")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("project-fixture", body.RootElement.GetProperty("project").GetString());
            }
            return Response(Fixture(id));
        });
        using var http = new HttpClient(handler);
        var credentials = Credentials;
        if (id == "bigmodel") { credentials.Remove("organizationId"); credentials.Remove("projectId"); }
        var result = await Provider(http, id).FetchAsync(Account(id, "https://example.test/gateway"), credentials);
        Assert.Equal((decimal)percent, result.Windows[0].RemainingPercent);
        if (id == "codex") { Assert.Equal(10080, result.Windows[0].WindowMinutes); Assert.Equal(42.5m, Assert.Single(result.Balances).Remaining); }
        if (id == "claude") { Assert.Equal(12.34m, result.Windows[1].Used); Assert.Equal(100m, result.Windows[1].Limit); }
        if (id == "commandcode") { Assert.Equal(8.5m, result.Balances[0].Remaining); Assert.Single(result.Windows); }
        if (id == "kimi") Assert.Single(result.Windows);
        if (id == "bigmodel") Assert.Equal(1000m, result.Windows[0].Limit);
        if (id == "grok") Assert.Equal(10080, result.Windows[0].WindowMinutes);
    }

    [Fact]
    public async Task Deepseek_official_balance_has_no_fabricated_quota()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal("https://api.deepseek.com/user/balance", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer secret-key", request.Headers.Authorization!.ToString());
            return Task.FromResult(Response(Fixture("deepseek")));
        }));
        var reading = await Provider(http, "deepseek").FetchAsync(Account("deepseek"), Credentials);
        Assert.Empty(reading.Windows);
        Assert.Equal(12.34m, Assert.Single(reading.Balances).Remaining);
        Assert.Equal("CNY", reading.Balances[0].Currency);
    }

    [Theory]
    [InlineData(401, "auth")]
    [InlineData(403, "auth")]
    [InlineData(429, "rate-limited")]
    [InlineData(500, "network")]
    [InlineData(302, "protocol")]
    public async Task Errors_are_safe_and_do_not_retry_or_follow_redirect(int status, string code)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            var response = Response("secret-key secret-cookie");
            response.StatusCode = (HttpStatusCode)status;
            response.Headers.Location = new("https://evil.test/");
            response.Headers.TryAddWithoutValidation("Retry-After", "9999999");
            return Task.FromResult(response);
        }));
        foreach (var provider in new UsageProviderCatalog(http).Providers)
        {
            var error = await Assert.ThrowsAsync<UsageException>(() => provider.FetchAsync(Account(provider.Definition.Id, "https://example.test"), Credentials).AsTask());
            Assert.Equal(code, error.Code);
            Assert.DoesNotContain("secret", error.ToString());
            if (status == 429) Assert.InRange(error.RetryAfter!.Value.TotalSeconds, 1, 3600);
        }
        Assert.Equal(13, calls);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not-json")]
    public async Task Empty_or_malformed_responses_never_become_full_quota(string body)
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(body))));
        foreach (var provider in new UsageProviderCatalog(http).Providers)
            Assert.Equal("protocol", (await Assert.ThrowsAsync<UsageException>(() => provider.FetchAsync(Account(provider.Definition.Id, "https://example.test"), Credentials).AsTask())).Code);
    }

    [Theory]
    [InlineData("http://example.test")]
    [InlineData("https://u:p@example.test")]
    [InlineData("https://example.test?key=secret")]
    [InlineData("https://example.test#secret")]
    [InlineData("file:///tmp/key")]
    public async Task Sub2api_rejects_unsafe_base_before_credentials_leave(string endpoint)
    {
        using var http = new HttpClient(new Handler(_ => throw new Xunit.Sdk.XunitException("Network must not be reached")));
        Assert.Equal("bad-input", (await Assert.ThrowsAsync<UsageException>(() => Provider(http, "sub2api").FetchAsync(Account("sub2api", endpoint), Credentials).AsTask())).Code);
    }

    [Theory]
    [InlineData("https://example.test/a/", "https://example.test/a/v1/usage?days=30&timezone=UTC")]
    [InlineData("https://example.test/a/v1", "https://example.test/a/v1/usage?days=30&timezone=UTC")]
    [InlineData("https://example.test/a/v1/usage/", "https://example.test/a/v1/usage?days=30&timezone=UTC")]
    [InlineData("http://127.0.0.1:8888", "http://127.0.0.1:8888/v1/usage?days=30&timezone=UTC")]
    public async Task Sub2api_normalizes_supported_endpoint_forms(string endpoint, string expected)
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(expected, request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Response(Fixture("sub2api")));
        }));
        await Provider(http, "sub2api").FetchAsync(Account("sub2api", endpoint), Credentials);
    }

    [Fact]
    public async Task Response_size_is_bounded_even_without_content_length()
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', 2 * 1024 * 1024 + 1))))
        })));
        Assert.Equal("protocol", (await Assert.ThrowsAsync<UsageException>(() => Provider(http, "deepseek").FetchAsync(Account("deepseek"), Credentials).AsTask())).Code);
    }

    [Theory]
    [InlineData("opencode-go", "{\"usage\":{\"rolling\":{\"percent\":null}}}")]
    [InlineData("claude", "{\"five_hour\":{\"utilization\":null}}")]
    [InlineData("kimi", "{\"usages\":{\"limit_5h\":{\"used_ratio\":null}}}")]
    [InlineData("sub2api", "{\"subscription\":{\"daily_limit_usd\":10}}")]
    [InlineData("grok", "{\"config\":{\"currentPeriod\":{\"end\":\"2026-10-01T00:00:00Z\"}}}")]
    public async Task Missing_usage_stays_unknown(string id, string body)
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(body))));
        var reading = await Provider(http, id).FetchAsync(Account(id, "https://example.test"), Credentials);
        Assert.Null(Assert.Single(reading.Windows).RemainingPercent);
    }

    [Theory]
    [InlineData("opencode-go", "{\"usage\":{\"rolling\":{\"percent\":\"bad\"}}}")]
    [InlineData("claude", "{\"five_hour\":[]}")]
    [InlineData("kimi", "{\"usages\":{\"limit_5h\":12}}")]
    [InlineData("sub2api", "{\"quota\":[]}")]
    [InlineData("deepseek", "{\"balance_infos\":[{\"currency\":\"USD\",\"total_balance\":null}]}")]
    [InlineData("antigravity", "{\"buckets\":[{\"modelId\":\"model\",\"remainingFraction\":1.1}]}")]
    [InlineData("grok", "{\"config\":{\"creditUsagePercent\":-1}}")]
    [InlineData("codex", "{\"rate_limit\":{\"primary_window\":{\"used_percent\":1,\"reset_at\":999999999999999999999}}}")]
    [InlineData("commandcode", "{\"credits\":{\"monthlyCredits\":true}}")]
    [InlineData("devin", "{\"daily_percentage\":1,\"daily_reset_at\":\"not-a-date\"}")]
    [InlineData("kiro", "{\"usageBreakdownList\":[{\"currentUsageWithPrecision\":-1,\"usageLimitWithPrecision\":10}]}")]
    [InlineData("bigmodel", "{\"success\":false,\"code\":401,\"data\":{\"limits\":[]}}")]
    [InlineData("zai", "{\"success\":true,\"code\":200,\"data\":{\"limits\":\"bad\"}}")]
    public async Task Invalid_values_and_shapes_are_protocol_errors(string id, string body)
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(body))));
        Assert.Equal("protocol", (await Assert.ThrowsAsync<UsageException>(() => Provider(http, id).FetchAsync(Account(id, "https://example.test"), Credentials).AsTask())).Code);
    }

    [Fact]
    public async Task Antigravity_availability_without_real_buckets_never_means_full_quota()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.EndsWith(":retrieveUserQuota", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Response("{\"models\":{\"model\":{\"quotaInfo\":{\"remainingFraction\":1}}}}"));
        }));
        Assert.Equal("protocol", (await Assert.ThrowsAsync<UsageException>(() => Provider(http, "antigravity").FetchAsync(Account("antigravity"), Credentials).AsTask())).Code);
    }

    [Fact]
    public async Task Kiro_preserves_plan_overage_and_trial_as_separate_lanes()
    {
        const string body = """{"nextDateReset":1790812800,"overageConfiguration":{"overageStatus":"ENABLED"},"usageBreakdownList":[{"resourceType":"CREDIT","currentUsageWithPrecision":1012.5,"usageLimitWithPrecision":1000,"currentOveragesWithPrecision":12.5,"overageCapWithPrecision":500,"freeTrialInfo":{"freeTrialStatus":"ACTIVE","currentUsageWithPrecision":20,"usageLimitWithPrecision":100,"freeTrialExpiry":1790812800}}]}""";
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(body))));
        var reading = await Provider(http, "kiro").FetchAsync(Account("kiro"), Credentials);
        Assert.Equal(3, reading.Windows.Count);
        Assert.Equal(1000m, reading.Windows[0].Used);
        Assert.Equal(0m, reading.Windows[0].RemainingPercent);
        Assert.Equal(12.5m, reading.Windows[1].Used);
        Assert.Equal(97.5m, reading.Windows[1].RemainingPercent);
        Assert.Equal(80m, reading.Windows[2].RemainingPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1790812800), reading.Windows[0].ResetsAt);
    }

    [Fact]
    public async Task Kimi_upgraded_membership_and_me_fallback()
    {
        const string body = """{"usages":{"limit_5h":{"used_ratio":0.2995,"reset_time":"2026-09-20T03:57:00Z"},"limit_7d":{"used_ratio":0.2602,"reset_time":"2026-09-26T17:57:00Z"},"limit_month_code":{"used_ratio":0.052,"reset_time":"2026-10-19T00:00:00Z"},"limit_month_total":{"used_ratio":0.6729,"reset_time":"2026-10-16T00:00:00Z"}},"user":{"membership":{"level":"LEVEL_ADVANCED"}}}""";
        using var http = new HttpClient(KimiHandler(body));
        var reading = await Provider(http, "kimi").FetchAsync(Account("kimi"), Credentials);
        Assert.Equal(3, reading.Windows.Count);
        Assert.Equal("limit_month_total", reading.Windows[2].Id);
        Assert.Equal(32.71m, reading.Windows[2].RemainingPercent);
        Assert.Equal("Allegro", reading.Plan);

        using var fallbackHttp = new HttpClient(KimiHandler("""{"usages":{"limit_5h":{"used_ratio":0.1,"reset_time":"2026-09-20T15:57:30Z"}},"user":{"membership":{"level":"LEVEL_BASIC"}}}""", """{"error":"unavailable"}"""));
        var fallback = await Provider(fallbackHttp, "kimi").FetchAsync(Account("kimi"), Credentials);
        Assert.Equal("Moderato", fallback.Plan);
    }

    [Fact]
    public async Task Devin_hidden_daily_and_overquota_clamping()
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Response("""{"hide_daily_quota":true,"daily_percentage":0.2,"weekly_percentage":1,"overage_balance_cents":1234}"""))));
        var reading = await Provider(http, "devin").FetchAsync(Account("devin"), Credentials);
        Assert.Equal(99m, Assert.Single(reading.Windows).RemainingPercent);
        Assert.Equal(12.34m, Assert.Single(reading.Balances).Remaining);

        using var subHttp = new HttpClient(new Handler(_ => Task.FromResult(Response("""{"quota":{"used":120,"limit":100,"remaining":-20}}"""))));
        var window = Assert.Single((await Provider(subHttp, "sub2api").FetchAsync(Account("sub2api", "https://example.test"), Credentials)).Windows);
        Assert.Equal(120m, window.Used);
        Assert.Equal(100m, window.Limit);
        Assert.Equal(0m, window.RemainingPercent);
    }

    [Fact]
    public async Task Team_query_codex_headers_and_secret_non_leakage()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.Host == "open.bigmodel.cn")
            {
                Assert.EndsWith("?type=2", request.RequestUri.AbsoluteUri);
                Assert.Equal("org-fixture", Assert.Single(request.Headers.GetValues("Bigmodel-Organization")));
                return Task.FromResult(Response(Fixture("bigmodel")));
            }
            var id = Assert.Single(request.Headers.GetValues("ChatGPT-Account-Id"));
            Assert.Equal("Bearer token-" + id, request.Headers.Authorization!.ToString());
            return Task.FromResult(Response(Fixture("codex")));
        }));
        await Provider(http, "bigmodel").FetchAsync(Account("bigmodel"), Credentials);
        var provider = Provider(http, "codex");
        await Task.WhenAll(new[] { "one", "two", "three" }.Select(id =>
            provider.FetchAsync(Account("codex"), new Dictionary<string, string> { ["accessToken"] = "token-" + id, ["accountId"] = id }).AsTask()));

        using var netErrHttp = new HttpClient(new Handler(_ => throw new HttpRequestException("secret-key cookie")));
        var error = await Assert.ThrowsAsync<UsageException>(() => Provider(netErrHttp, "deepseek").FetchAsync(Account("deepseek"), Credentials).AsTask());
        Assert.Equal("network", error.Code);
        Assert.DoesNotContain("secret", error.ToString());

        using var crlfHttp = new HttpClient(new Handler(_ => throw new Xunit.Sdk.XunitException("Must not send")));
        var crlf = await Assert.ThrowsAsync<UsageException>(() => Provider(crlfHttp, "deepseek").FetchAsync(Account("deepseek"), new Dictionary<string, string> { ["apiKey"] = "secret\r\nCookie: x" }).AsTask());
        Assert.Equal("bad-input", crlf.Code);
        Assert.DoesNotContain("secret", crlf.ToString());
    }

    [Theory]
    [InlineData("1800000000")]
    [InlineData("1800000000000")]
    [InlineData("\"1800000000\"")]
    [InlineData("\"1800000000000\"")]
    [InlineData("\"2027-01-15T08:00:00Z\"")]
    public async Task Commandcode_reset_accepts_seconds_milliseconds_and_iso(string resetJson)
    {
        var body = "{\"windowLimits\":{\"fiveHour\":{\"used\":1,\"cap\":10,\"resetAt\":" + resetJson + "}}}";
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(body))));
        var window = Assert.Single((await Provider(http, "commandcode").FetchAsync(Account("commandcode"), Credentials)).Windows);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1800000000), window.ResetsAt);
    }

    [Fact]
    public async Task Grok_period_and_kiro_overage_status_rules()
    {
        using var grokHttp = new HttpClient(new Handler(_ => Task.FromResult(Response("""{"config":{"creditUsagePercent":0,"currentPeriod":{"end":"2026-09-25T00:00:00Z"},"billingPeriodStart":"2026-09-18T00:00:00Z","billingPeriodEnd":"2026-10-01T00:00:00Z"}}"""))));
        var gw = Assert.Single((await Provider(grokHttp, "grok").FetchAsync(Account("grok"), Credentials)).Windows);
        Assert.Equal(100m, gw.RemainingPercent);
        Assert.Null(gw.WindowMinutes);

        var disabledPayload = JsonSerializer.Serialize(new
        {
            overageConfiguration = new { overageStatus = "DISABLED" },
            usageBreakdownList = new[] { new { resourceType = "CREDIT", currentUsageWithPrecision = 25m, usageLimitWithPrecision = 100m, currentOveragesWithPrecision = 12.5m, overageCapWithPrecision = 500m } }
        });
        using var kiroHttp = new HttpClient(new Handler(_ => Task.FromResult(Response(disabledPayload))));
        var reading = await Provider(kiroHttp, "kiro").FetchAsync(Account("kiro"), Credentials);
        var overage = Assert.Single(reading.Windows, w => w.Id.EndsWith("-overage", StringComparison.Ordinal));
        Assert.Equal(12.5m, overage.Used);
        Assert.Null(overage.Limit);
        Assert.Null(overage.RemainingPercent);
    }

    private static Handler KimiHandler(string usagesBody, string? meBody = null) => new(request =>
        Task.FromResult(Response(request.RequestUri!.AbsolutePath.EndsWith("/me", StringComparison.Ordinal)
            ? meBody ?? """{"user_level_name":"Allegro","goods_version":2}"""
            : usagesBody)));

    private static HttpResponseMessage Response(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
