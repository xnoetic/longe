using System.Globalization;
using System.Text.Json;

namespace Longe.Agent;

// D-43 / R-33. All 13 read-only provider adapters ported from longe-legacy 7d9f6a6 (src/Longe.Usage.Providers).

internal abstract class HttpUsageProvider(HttpClient http) : IUsageProvider
{
    public abstract UsageProviderDefinition Definition { get; }
    protected abstract HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials);
    protected abstract UsageReading Parse(JsonElement root);

    public virtual async ValueTask<UsageReading> FetchAsync(UsageAccount account, IReadOnlyDictionary<string, string> credentials, CancellationToken cancellation = default)
    {
        using var request = CreateRequest(account, credentials);
        using var response = await UsageHttp.ReadAsync(http, request, cancellation).ConfigureAwait(false);
        try { return Parse(response.RootElement); }
        catch (OverflowException) { throw UsageJson.Protocol(); }
        catch (InvalidOperationException) { throw UsageJson.Protocol(); }
    }

    protected static UsageCredentialField Key(string help) => new("apiKey", "API Key", help);
    protected static UsageCredentialField Token(string help) => new("accessToken", "Access token", help);
}

/// <summary>每个实例独立持有 13 个固定平台的只读查询适配器。</summary>
internal sealed class UsageProviderCatalog(HttpClient http) : IUsageProviderCatalog
{
    public IReadOnlyList<IUsageProvider> Providers { get; } = Array.AsReadOnly<IUsageProvider>([
        new CodexUsageProvider(http),
        new ClaudeUsageProvider(http),
        new OpenCodeGoUsageProvider(http),
        new CommandCodeUsageProvider(http),
        new KimiUsageProvider(http),
        new BigModelUsageProvider(http),
        new BigModelUsageProvider(http, international: true),
        new DevinUsageProvider(http),
        new KiroUsageProvider(http),
        new GrokUsageProvider(http),
        new DeepSeekUsageProvider(http),
        new AntigravityUsageProvider(http),
        new Sub2ApiUsageProvider(http),
    ]);
}

internal sealed class CodexUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "codex", "ChatGPT / Codex", "ChatGPT 订阅包含的 Codex 配额；不代表所有聊天模型的消息上限。",
        [
            Token("粘贴 Codex 登录的 OAuth access token；不是 OpenAI API Key。失效后从官方登录更新，不填写 refresh token。"),
            new("accountId", "ChatGPT 账号 / 工作区 ID", "多工作区时填写该 token 对应的 ChatGPT-Account-Id。", false, false),
        ],
        "https://chatgpt.com/codex/settings/usage");

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var request = UsageHttp.Request("https://chatgpt.com/backend-api/wham/usage", UsageJson.Secret(credentials, "accessToken"));
        if (UsageJson.Optional(credentials, "accountId") is { } id) request.Headers.Add("ChatGPT-Account-Id", id);
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        List<UsageBalance> balances = [];
        AddRate(root.At("rate_limit"), "codex", "Codex");
        AddRate(root.At("code_review_rate_limit"), "review", "代码审查");
        int index = 0;
        foreach (var extra in root.At("additional_rate_limits").Items())
        {
            // 附加模型不影响有效的主窗口。
            try { AddRate(extra.At("rate_limit"), $"extra-{index++}", extra.At("limit_name").Text() ?? extra.At("metered_feature").Text() ?? "模型额度"); }
            catch (UsageException) { }
        }
        var credits = root.At("credits");
        if (!credits.At("unlimited").IsTrue() && credits.At("balance").Number() is { } balance)
            balances.Add(new("credits", balance, "Codex credits"));
        return UsageJson.Reading(windows, balances, root.At("plan_type").Text(), root.At("account_id").Text());

        void AddRate(JsonElement rate, string id, string label)
        {
            foreach (var key in new[] { "primary_window", "secondary_window" })
            {
                var item = rate.At(key);
                if (!item.Has()) continue;
                var percent = item.At("used_percent").Nonnegative();
                var minutes = UsageJson.Minutes(item.At("limit_window_seconds").Nonnegative() / 60);
                var duration = minutes switch { 300 => "5小时", 10080 => "7天", _ => minutes is { } m ? $"{m}分钟" : "额度" };
                windows.Add(UsageJson.Window($"{id}-{key}", $"{label} · {duration}", null, null, reset: item.At("reset_at").Date(), minutes: minutes, percent: percent));
            }
        }
    }
}

internal sealed class ClaudeUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "claude", "Claude", "Claude 订阅窗口与附加月消费上限。",
        [Token("粘贴带 user:profile scope 的 Claude OAuth access token；普通 API Key 或 setup-token 推理凭据不能查询订阅用量。")],
        "https://claude.ai/settings/usage");

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var request = UsageHttp.Request("https://api.anthropic.com/api/oauth/usage", UsageJson.Secret(credentials, "accessToken"));
        request.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        request.Content = new ByteArrayContent([]);
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.ParseAdd("claude-code/2.1.0");
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name != "five_hour" && !property.Name.StartsWith("seven_day", StringComparison.Ordinal)) continue;
            if (!property.Value.Has()) continue;
            windows.Add(UsageJson.Window(
                property.Name,
                property.Name == "five_hour" ? "5小时" : property.Name == "seven_day" ? "7天" : property.Name,
                null, null,
                reset: property.Value.At("resets_at").Date(),
                minutes: property.Name == "five_hour" ? 300 : 10080,
                percent: property.Value.At("utilization").Nonnegative()));
        }
        int index = 0;
        foreach (var scoped in root.At("limits").Items())
            if (scoped.At("kind").Text() == "weekly_scoped")
                windows.Add(UsageJson.Window(
                    $"scoped-{index++}",
                    scoped.At("scope").At("model").At("display_name").Text() ?? "模型7天",
                    null, null,
                    reset: scoped.At("resets_at").Date(),
                    minutes: 10080,
                    percent: scoped.At("percent").Nonnegative()));
        var extra = root.At("extra_usage");
        if (extra.At("is_enabled").IsTrue())
            windows.Add(UsageJson.Window(
                "extra", "附加月消费",
                extra.At("used_credits").Nonnegative() / 100,
                extra.At("monthly_limit").Nonnegative() / 100,
                extra.At("currency").Text() ?? "USD"));
        return UsageJson.Reading(windows);
    }
}

internal sealed class OpenCodeGoUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "opencode-go", "OpenCode Go", "Go 订阅的滚动、周和月额度。",
        [Key("在 OpenCode 控制台创建 Go API Key；不是 Zen 按量钱包余额。")],
        "https://opencode.ai/workspace",
        Links: [new("opencode.ai", ["/zen/go"])]);

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
        => UsageHttp.Request("https://opencode.ai/zen/go/v1/usage", UsageJson.Secret(credentials, "apiKey"));

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, label, minutes) in new[] { ("rolling", "5小时", 300), ("weekly", "7天", 10080), ("monthly", "月额度", 43200) })
        {
            var item = root.At("usage").At(id);
            if (!item.Has()) continue;
            var reset = item.At("resetsAt").Date();
            if (reset is null && item.At("resetInSec").Nonnegative() is { } seconds)
            {
                if (seconds > 31536000) throw UsageJson.Protocol();
                reset = now.AddSeconds((double)seconds);
            }
            windows.Add(UsageJson.Window(id, label, null, null, reset: reset, minutes: minutes, percent: item.At("percent").Nonnegative()));
        }
        return UsageJson.Reading(windows);
    }
}

internal sealed class CommandCodeUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "commandcode", "CommandCode", "独立显示各类 credits 余额与真实限额窗口。",
        [new("cookie", "登录 Cookie", "从本人 CommandCode 已登录浏览器请求复制完整 Cookie header（含 cookie 名称）；失效后重新登录并更新。")],
        "https://commandcode.ai");

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var request = UsageHttp.Request("https://api.commandcode.ai/internal/billing/credits", UsageJson.Secret(credentials, "cookie"), cookie: true);
        request.Headers.Add("Origin", "https://commandcode.ai");
        request.Headers.Referrer = new("https://commandcode.ai/");
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        List<UsageBalance> balances = [];
        var credits = root.At("credits");
        foreach (var (key, label) in new[]
        {
            ("monthlyCredits", "月度余额"),
            ("purchasedCredits", "购买余额"),
            ("premiumMonthlyCredits", "高级月度余额"),
            ("opensourceMonthlyCredits", "开源月度余额"),
        })
            if (credits.At(key).Number() is { } amount) balances.Add(new("USD", amount, label));

        var limits = root.At("windowLimits");
        if (!limits.Has()) limits = credits.At("windowLimits");
        foreach (var (key, label, minutes) in new[] { ("fiveHour", "5小时", 300), ("weekly", "7天", 10080) })
        {
            var item = limits.At(key);
            if (item.Has())
                windows.Add(UsageJson.Window(key, label, item.At("used").Nonnegative(), item.At("cap").Nonnegative(), "USD", ResetDate(item.At("resetAt")), minutes));
        }
        return UsageJson.Reading(windows, balances);
    }

    private static DateTimeOffset? ResetDate(JsonElement value)
    {
        // 此字段的 wire contract 同时接受秒、毫秒与 ISO；不可套用其他平台的固定单位。
        var timestamp = value.ValueKind == JsonValueKind.Number
            ? value.Number()
            : value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number
                : (decimal?)null;
        return value.Date(milliseconds: timestamp > 10_000_000_000m);
    }
}

internal sealed class KimiUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    private readonly HttpClient _http = http;

    public override UsageProviderDefinition Definition { get; } = new(
        "kimi", "Kimi Code", "Kimi Code 5小时、7天与月总量池；会员等级与新老套餐经 /me 的 user_level_name 与 goods_version 判定。",
        [Key("从 Kimi Code 控制台创建 API Key；与 Kimi 开放平台按量 API Key 分开。")],
        "https://www.kimi.com/code/console",
        Links: [new("api.kimi.com", ["/coding"])]);

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
        => UsageHttp.Request("https://api.kimi.com/coding/v1/usages", UsageJson.Secret(credentials, "apiKey"));

    // 会员等级与新/老套餐以 /me 为准；该查询 best-effort，失败不污染主读数。
    public override async ValueTask<UsageReading> FetchAsync(UsageAccount account, IReadOnlyDictionary<string, string> credentials, CancellationToken cancellation = default)
    {
        var reading = await base.FetchAsync(account, credentials, cancellation).ConfigureAwait(false);
        try
        {
            using var me = UsageHttp.Request("https://api.kimi.com/coding/v1/me", UsageJson.Secret(credentials, "apiKey"));
            using var response = await UsageHttp.ReadAsync(_http, me, cancellation).ConfigureAwait(false);
            var root = response.RootElement;
            var name = root.At("user_level_name").Text();
            var goods = root.At("goods_version").Number();
            var plan = !string.IsNullOrWhiteSpace(name) ? name : goods is 1 ? "老套餐" : reading.Plan;
            return plan == reading.Plan ? reading : reading with { Plan = plan };
        }
        catch (Exception error) when (error is not OperationCanceledException) { return reading; }
    }

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        foreach (var (key, label, minutes) in new[] { ("limit_5h", "5小时用量", 300), ("limit_7d", "7天用量", 10080), ("limit_month_total", "总使用量", 43200) })
        {
            var item = root.At("usages").At(key);
            if (!item.Has()) continue;
            windows.Add(UsageJson.Window(key, label, null, null, reset: item.At("reset_time").Date(), minutes: minutes, percent: item.At("used_ratio").Nonnegative() * 100));
        }
        var hasMonthlyPool = windows.Any(w => w.Id == "limit_month_total");
        var usageTotal = root.At("usage");
        if (usageTotal.Has()) MergeLegacy(usageTotal, "limit_7d", "7天用量", 10080);
        int index = 0;
        foreach (var item in root.At("limits").Items())
        {
            var duration = item.At("window").At("duration").Nonnegative();
            var multiplier = item.At("window").At("timeUnit").Text() switch { "TIME_UNIT_MINUTE" => 1, "TIME_UNIT_HOUR" => 60, "TIME_UNIT_DAY" => 1440, _ => 0 };
            var minutes = UsageJson.Minutes(duration * multiplier);
            var ratioWindow = minutes switch { 300 => "limit_5h", 10080 => "limit_7d", _ => null };
            if (ratioWindow is not null) MergeLegacy(item.At("detail"), ratioWindow, minutes == 300 ? "5小时" : "7天", minutes!.Value);
            else AddLegacy(item.At("detail"), $"legacy-{index++}", minutes is { } m ? $"{m}分钟" : "频控额度", minutes);
        }
        return UsageJson.Reading(windows, plan: Plan(root));

        void MergeLegacy(JsonElement item, string id, string label, int minutes)
        {
            var limit = item.At("limit").Nonnegative();
            var used = item.At("used").Nonnegative();
            if (used is null && limit is { } total && item.At("remaining").Number() is { } remaining) used = total - remaining;
            var reset = new[] { "resetTime", "resetAt", "reset_time", "reset_at" }.Select(key => item.At(key)).FirstOrDefault(v => v.Has()).Date();
            var existing = windows.FindIndex(w => w.Id == id);
            if (existing < 0) { windows.Add(UsageJson.Window(id, label, used, limit, "requests", reset, minutes)); return; }
            if (hasMonthlyPool || windows[existing].RemainingPercent != 100m || used is not > 0 || reset is null
                || windows[existing].ResetsAt is not { } ratioReset
                || Math.Abs((reset.Value - ratioReset).TotalSeconds) > 2) return;
            if (limit is > 0)
                windows[existing] = UsageJson.Window(id, label, used, limit, "requests", reset, minutes);
        }

        void AddLegacy(JsonElement item, string id, string label, int? minutes)
        {
            var limit = item.At("limit").Nonnegative();
            var used = item.At("used").Nonnegative();
            if (used is null && limit is { } total && item.At("remaining").Number() is { } remaining) used = total - remaining;
            var reset = new[] { "resetTime", "resetAt", "reset_time", "reset_at" }.Select(key => item.At(key)).FirstOrDefault(v => v.Has()).Date();
            windows.Add(UsageJson.Window(id, label, used, limit, "requests", reset, minutes));
        }

        static string? Plan(JsonElement root)
        {
            var level = root.At("user").At("membership").At("level").Text();
            if (string.IsNullOrWhiteSpace(level) || level == "LEVEL_UNSPECIFIED") return null;
            return level switch
            {
                "LEVEL_FREE" => "Adagio",
                "LEVEL_TRIAL" => "Andante",
                "LEVEL_BASIC" => "Moderato",
                "LEVEL_INTERMEDIATE" => "Allegretto",
                "LEVEL_ADVANCED" => "Allegro",
                _ => level,
            };
        }
    }
}

internal sealed class BigModelUsageProvider(HttpClient http, bool international = false) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = international
        ? new(
            "zai", "z.ai", "国际 Coding Plan 额度；凭据与中国 BigModel 独立。",
            [Key("填写 z.ai 国际站 API Key；不要填写中国 BigModel Key。")],
            "https://z.ai/manage-apikey/apikey-list",
            Links: [new("api.z.ai", ["/api/coding", "/api/anthropic"])])
        : new(
            "bigmodel", "BigModel", "中国 Coding Plan 额度；不与国际站合并。",
            [
                Key("填写中国 BigModel Coding Plan API Key。"),
                new("organizationId", "团队组织 ID", "团队 Key 须同时填写组织和项目 ID；个人 Key 留空。", false, false),
                new("projectId", "团队项目 ID", "来自 BigModel 团队控制台，与组织 ID 配对。", false, false),
            ],
            "https://open.bigmodel.cn/usercenter/proj-mgmt/usage",
            Links: [new("open.bigmodel.cn", ["/api/coding", "/api/anthropic"])]);

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var organization = international ? null : UsageJson.Optional(credentials, "organizationId");
        var project = international ? null : UsageJson.Optional(credentials, "projectId");
        if ((organization is null) != (project is null)) throw new UsageException("bad-input", "团队查询需同时填写组织和项目 ID。");
        var host = international ? "api.z.ai" : "open.bigmodel.cn";
        var request = UsageHttp.Request($"https://{host}/api/monitor/usage/quota/limit" + (organization is null ? "" : "?type=2"), UsageJson.Secret(credentials, "apiKey"));
        if (organization is not null)
        {
            request.Headers.Add("Bigmodel-Organization", organization);
            request.Headers.Add("Bigmodel-Project", project);
        }
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        if (!root.At("success").IsTrue() || root.At("code").Number() != 200) throw UsageJson.Protocol();
        List<UsageWindow> windows = [];
        var data = root.At("data");
        int index = 0;
        foreach (var item in data.At("limits").Items())
        {
            string? type = item.At("type").Text();
            if (type is not ("TOKENS_LIMIT" or "CREDIT_LIMIT" or "TIME_LIMIT")) continue;
            var unit = item.At("unit").Number();
            var number = item.At("number").Nonnegative();
            var multiplier = unit switch { 1 => 1440, 3 => 60, 5 => 1, 6 => 10080, _ => 0 };
            var minutes = type == "TIME_LIMIT" && unit == 5 && number == 1 ? 43200 : UsageJson.Minutes(number * multiplier);
            var limit = item.At("usage").Nonnegative();
            var used = item.At("currentValue").Nonnegative();
            if (limit is { } total && item.At("remaining").Number() is { } remaining) used = Math.Max(used ?? 0, total - remaining);
            var percent = limit is > 0 && used is not null ? null : item.At("percentage").Nonnegative();
            var reset = item.At("nextResetTime").Date(milliseconds: true);
            if (minutes == 300 && reset > DateTimeOffset.UtcNow.AddMinutes(301)) reset = null;
            windows.Add(UsageJson.Window(
                $"{type}-{index++}",
                type == "TIME_LIMIT" ? "MCP 额度" : minutes == 300 ? "5小时" : minutes == 10080 ? "7天" : "Coding Plan",
                used, limit,
                type == "CREDIT_LIMIT" ? "credits" : type == "TIME_LIMIT" ? "requests" : "tokens",
                reset, minutes, percent));
        }
        var plan = new[] { "planName", "plan", "plan_type", "packageName", "level" }
            .Select(key => data.At(key)).Select(v => v.Text()).FirstOrDefault(v => v is not null);
        return UsageJson.Reading(windows, plan: plan);
    }
}

internal sealed class DevinUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "devin", "Devin", "组织日/周配额与附加余额。",
        [
            Token("从本人 Devin 浏览器成功用量请求复制 Bearer access token；公开 Devin API Key 不适用。"),
            new("organizationId", "内部组织 ID", "复制同一请求的 x-cog-org-id；每个组织单独添加账号。", true, false),
        ],
        "https://app.devin.ai/settings/billing");

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var organization = UsageJson.Secret(credentials, "organizationId");
        if (organization.Length > 200 || organization.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new UsageException("bad-input", "请填写有效的内部组织 ID。");
        var request = UsageHttp.Request($"https://app.devin.ai/api/{Uri.EscapeDataString(organization)}/billing/quota/usage", UsageJson.Secret(credentials, "accessToken"));
        request.Headers.Add("x-cog-org-id", organization);
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        List<UsageBalance> balances = [];
        foreach (var (key, label, minutes) in new[] { ("daily", "每日", 1440), ("weekly", "每周", 10080) })
        {
            if (key == "daily" && root.At("hide_daily_quota").IsTrue()) continue;
            var value = root.At(key + "_percentage");
            if (!value.Has()) continue;
            var percent = value.Nonnegative();
            if (percent < 1) percent *= 100;
            var resetValue = root.At(key + "_reset_at");
            var reset = resetValue.Date(milliseconds: resetValue.ValueKind == JsonValueKind.Number && resetValue.Number() > 10000000000m);
            windows.Add(UsageJson.Window(key, label, null, null, reset: reset, minutes: minutes, percent: percent));
        }
        var balance = root.At("overage_balance").Number() ?? root.At("overage_balance_cents").Number() / 100;
        if (balance is { } amount) balances.Add(new("USD", amount, "附加余额"));
        return UsageJson.Reading(windows, balances, root.At("plan_name").Text());
    }
}

internal sealed class KiroUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "kiro", "Kiro", "Kiro IDE 额度与独立试用额度。",
        [
            Token("手工粘贴 Kiro IDE 登录的 access token；失效后由官方应用重新登录并更新。"),
            new("region", "AWS 区域", "仅支持 us-east-1 或 eu-central-1，默认 us-east-1；必须与凭据所在区域一致。", false, false, "us-east-1"),
            new("profileArn", "Profile ARN", "按该账号登录记录填写；可选，不能填写其他账号的 profile。", false, false),
        ],
        "https://app.kiro.dev/account/usage");

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var region = UsageJson.Optional(credentials, "region") ?? "us-east-1";
        if (region is not ("us-east-1" or "eu-central-1")) throw new UsageException("bad-input", "暂不支持该 Kiro 区域。");
        var profile = UsageJson.Optional(credentials, "profileArn");
        var url = $"https://q.{region}.amazonaws.com/getUsageLimits?origin=AI_EDITOR&resourceType=AGENTIC_REQUEST" + (profile is null ? "" : "&profileArn=" + Uri.EscapeDataString(profile));
        var request = UsageHttp.Request(url, UsageJson.Secret(credentials, "accessToken"));
        request.Headers.Add("x-amz-user-agent", "aws-sdk-js/1.0.0 KiroIDE-0.10.32-LongeUsage");
        request.Headers.Add("amz-sdk-invocation-id", Guid.NewGuid().ToString());
        request.Headers.Add("amz-sdk-request", "attempt=1; max=1");
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        int index = 0;
        var overageEnabled = string.Equals(root.At("overageConfiguration").At("overageStatus").Text(), "ENABLED", StringComparison.OrdinalIgnoreCase);
        foreach (var item in root.At("usageBreakdownList").Items())
        {
            var used = item.At("currentUsageWithPrecision").Nonnegative() ?? item.At("currentUsage").Nonnegative();
            var limit = item.At("usageLimitWithPrecision").Nonnegative() ?? item.At("usageLimit").Nonnegative();
            var reset = (item.At("nextDateReset").Has() ? item.At("nextDateReset") : root.At("nextDateReset")).Date();
            var unit = item.At("resourceType").Text() ?? "usage";
            var id = $"lane-{index++}";
            var overage = item.At("currentOveragesWithPrecision").Nonnegative();
            var cap = overageEnabled ? item.At("overageCapWithPrecision").Nonnegative() : null;
            if (overage is not null)
            {
                if (used is null || overage > used) throw UsageJson.Protocol();
                used -= overage;
            }
            var hasBonuses = item.At("bonuses").Items().Any();
            if (!hasBonuses && used is not null && limit is not null && used > limit) throw UsageJson.Protocol();
            windows.Add(UsageJson.Window(id, (item.At("displayName").Text() ?? unit) + (hasBonuses ? "（含赠额）" : ""), used, limit, unit, reset));
            if (overage is not null || overageEnabled)
                windows.Add(UsageJson.Window(id + "-overage", "超额使用", overage, cap, unit, reset));
            var trial = item.At("freeTrialInfo");
            if (trial.At("freeTrialStatus").Text() == "ACTIVE")
                windows.Add(UsageJson.Window(
                    id + "-trial", "试用额度",
                    trial.At("currentUsageWithPrecision").Nonnegative() ?? trial.At("currentUsage").Nonnegative(),
                    trial.At("usageLimitWithPrecision").Nonnegative() ?? trial.At("usageLimit").Nonnegative(),
                    unit, trial.At("freeTrialExpiry").Date()));
        }
        return UsageJson.Reading(windows, plan: root.At("subscriptionInfo").At("subscriptionTitle").Text(), label: root.At("userInfo").At("email").Text());
    }
}

internal sealed class GrokUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "grok", "Grok", "SuperGrok 订阅 credits 百分比与服务端账期。",
        [Token("粘贴 grok login 得到的 SuperGrok OAuth bearer；xai- API Key 或 management key 不适用。")],
        "https://grok.com/settings/billing");

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var request = UsageHttp.Request("https://cli-chat-proxy.grok.com/v1/billing?format=credits", UsageJson.Secret(credentials, "accessToken"));
        request.Headers.Add("x-xai-token-auth", "xai-grok-cli");
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        var config = root.At("config");
        if (!config.Has()) throw UsageJson.Protocol();
        var period = config.At("currentPeriod");
        var start = (period.At("end").Has() ? period.At("start") : config.At("billingPeriodStart")).Date();
        var end = (period.At("end").Has() ? period.At("end") : config.At("billingPeriodEnd")).Date();
        var minutes = end > start && start <= DateTimeOffset.UtcNow ? UsageJson.Minutes((decimal)(end!.Value - start!.Value).TotalMinutes) : null;
        List<UsageWindow> windows = [];
        if (config.At("creditUsagePercent").Has() || end is not null)
            windows.Add(UsageJson.Window("credits", "订阅 credits", null, null, reset: end, minutes: minutes, percent: config.At("creditUsagePercent").Nonnegative()));
        if (config.At("onDemandUsed").At("val").Has() || config.At("onDemandCap").At("val").Has())
            windows.Add(UsageJson.Window("on-demand", "按需额度", config.At("onDemandUsed").At("val").Nonnegative(), config.At("onDemandCap").At("val").Nonnegative(), "credits", end));
        return UsageJson.Reading(windows, plan: config.At("subscriptionTier").Text() ?? root.At("subscriptionTier").Text());
    }
}

internal sealed class DeepSeekUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "deepseek", "DeepSeek", "官方 API 账户余额，按币种独立显示。",
        [Key("在 DeepSeek 开放平台创建 API Key；本功能只读余额，不发推理请求。")],
        "https://platform.deepseek.com/usage",
        Links: [new("api.deepseek.com")]);

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
        => UsageHttp.Request("https://api.deepseek.com/user/balance", UsageJson.Secret(credentials, "apiKey"));

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageBalance> balances = [];
        foreach (var item in root.At("balance_infos").Items())
        {
            var currency = item.At("currency").Text();
            var amount = item.At("total_balance").Number();
            if (string.IsNullOrWhiteSpace(currency) || amount is null) throw UsageJson.Protocol();
            balances.Add(new(currency, amount.Value));
        }
        return UsageJson.Reading([], balances);
    }
}

internal sealed class AntigravityUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "antigravity", "Antigravity", "只展示当前凭据真实 quota buckets；不使用模型可用性伪造余量。",
        [
            Token("粘贴本人 Antigravity 的 Google OAuth access token（cloud-platform scope）；不会扫描或使用本机另一个登录账号。"),
            new("projectId", "Cloud 项目 ID", "填写该账号已有的 cloudaicompanionProject；可选，不会自动创建或开通项目。", false, false),
        ],
        "https://antigravity.google/");

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        var project = UsageJson.Optional(credentials, "projectId");
        var body = project is null ? "{}" : new System.Text.Json.Nodes.JsonObject { ["project"] = project }.ToJsonString();
        var request = UsageHttp.Request("https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota", UsageJson.Secret(credentials, "accessToken"), body);
        request.Headers.UserAgent.Clear();
        request.Headers.UserAgent.ParseAdd("antigravity");
        return request;
    }

    protected override UsageReading Parse(JsonElement root)
    {
        List<UsageWindow> windows = [];
        int index = 0;
        foreach (var bucket in root.At("buckets").Items())
        {
            var fraction = bucket.At("remainingFraction").Nonnegative();
            var model = bucket.At("modelId").Text();
            if (fraction is null) continue;
            if (fraction > 1 || string.IsNullOrWhiteSpace(model)) throw UsageJson.Protocol();
            windows.Add(new($"{model}-{index++}", model, fraction * 100, ResetsAt: bucket.At("resetTime").Date()));
        }
        return UsageJson.Reading(windows);
    }
}

internal sealed class Sub2ApiUsageProvider(HttpClient http) : HttpUsageProvider(http)
{
    public override UsageProviderDefinition Definition { get; } = new(
        "sub2api", "sub2api", "用户自建部署的余额、订阅与频率限制。",
        [Key("从该部署的用户控制台创建 API Key；只发送到你填写的部署地址。")],
        "https://github.com/Wei-Shaw/sub2api",
        SupportsEndpoint: true,
        ExplicitLink: true);

    protected override HttpRequestMessage CreateRequest(UsageAccount account, IReadOnlyDictionary<string, string> credentials)
    {
        if (!Uri.TryCreate(account.Endpoint, UriKind.Absolute, out var endpoint)
            || endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0
            || (endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback)))
            throw new UsageException("bad-input", "部署 URL 只允许 HTTPS 或本机 HTTP，不能含凭据、查询或片段。");
        string path = endpoint.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/v1/usage", StringComparison.Ordinal))
        {
            if (!path.EndsWith("/v1", StringComparison.Ordinal)) path += "/v1";
            path += "/usage";
        }
        var target = endpoint.GetLeftPart(UriPartial.Authority) + path + "?days=30&timezone=UTC";
        return UsageHttp.Request(target, UsageJson.Secret(credentials, "apiKey"));
    }

    protected override UsageReading Parse(JsonElement root)
    {
        if (root.At("isValid").ValueKind == JsonValueKind.False)
            throw new UsageException("auth", "凭据无效或未分配可用分组，请更新凭据。");
        List<UsageWindow> windows = [];
        List<UsageBalance> balances = [];
        var quota = root.At("quota");
        string unit = root.At("unit").Text() ?? quota.At("unit").Text() ?? "USD";
        if (root.At("balance").Number() is { } balance) balances.Add(new(unit, balance));
        if (quota.Has())
        {
            if (quota.At("remaining").Number() is null) throw UsageJson.Protocol();
            windows.Add(UsageJson.Window(
                "quota", "总额度",
                quota.At("used").Nonnegative() ?? throw UsageJson.Protocol(),
                quota.At("limit").Nonnegative() ?? throw UsageJson.Protocol(),
                quota.At("unit").Text() ?? unit));
        }
        var subscription = root.At("subscription");
        foreach (var (key, label, minutes) in new[] { ("daily", "每日订阅", 1440), ("weekly", "每周订阅", 10080), ("monthly", "每月订阅", 43200) })
        {
            var limit = subscription.At(key + "_limit_usd").Nonnegative();
            var used = subscription.At(key + "_usage_usd").Nonnegative();
            if (limit is not null || used is not null)
                windows.Add(UsageJson.Window(key, label, used, limit, "USD", minutes: minutes));
        }
        int index = 0;
        foreach (var rate in root.At("rate_limits").Items())
        {
            var key = rate.At("window").Text();
            if (string.IsNullOrWhiteSpace(key) || rate.At("remaining").Number() is null) throw UsageJson.Protocol();
            var minutes = key.ToLowerInvariant() switch { "5h" => 300, "1d" => 1440, "7d" => 10080, _ => (int?)null };
            windows.Add(UsageJson.Window(
                $"rate-{key}-{index++}", key + " 频控",
                rate.At("used").Nonnegative() ?? throw UsageJson.Protocol(),
                rate.At("limit").Nonnegative() ?? throw UsageJson.Protocol(),
                "USD", rate.At("reset_at").Date(), minutes));
        }
        return UsageJson.Reading(windows, balances, root.At("planName").Text());
    }
}
