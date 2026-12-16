namespace Longe.Agent;

// D-41 / R-33. Ported from longe-legacy 7d9f6a6 (src/Longe.Usage).
// Secret-free domain contracts for read-only multi-provider quota & balance tracking.

/// <summary>服务商要求用户填写的字段；Secret 决定表单遮蔽，所有值只写不回显。</summary>
internal sealed record UsageCredentialField(
    string Id,
    string Label,
    string Help,
    bool Required = true,
    bool Secret = true,
    string? Placeholder = null);

/// <summary>自动关联规则：路由 baseUrl 的 host 等于 Host（不区分大小写），且路径按段命中任一前缀；PathPrefixes 为空表示任意路径。</summary>
internal sealed record UsageLinkRule(string Host, IReadOnlyList<string>? PathPrefixes = null);

/// <summary>公开的服务商说明；只有 SupportsEndpoint 允许逐账号配置部署地址；Links 与 ExplicitLink 决定能否从模型路由派生账号。</summary>
internal sealed record UsageProviderDefinition(
    string Id,
    string Name,
    string Description,
    IReadOnlyList<UsageCredentialField> Fields,
    string DashboardUrl,
    bool SupportsEndpoint = false,
    IReadOnlyList<UsageLinkRule>? Links = null,
    bool ExplicitLink = false);

/// <summary>逐账号提醒阈值；余额阈值使用该余额原币种单位，不跨币种相加。</summary>
internal sealed record UsageAlertSettings(
    decimal WarningPercent = 20m,
    decimal CriticalPercent = 5m,
    decimal BalanceWarning = 5m);

/// <summary>派生账号与其模型路由的无秘密关系；Explicit 表示由用户显式标记而非规则识别。</summary>
internal sealed record UsageAccountLink(
    string Route,
    string RouteDisplayName,
    string Kind,
    string Host,
    bool Explicit);

/// <summary>无秘密账号元数据；Revision 是编辑和刷新发布的并发校验版本；Link 非空表示账号派生自模型路由。</summary>
internal sealed record UsageAccount(
    string Id,
    long Revision,
    string Provider,
    string Name,
    bool Enabled,
    string? Endpoint,
    UsageAlertSettings Alerts,
    DateTimeOffset CreatedAt,
    UsageAccountLink? Link = null);

/// <summary>创建或编辑账号；编辑时缺省或留空凭据保留同一服务商的原值。</summary>
internal sealed record UsageAccountInput(
    string Provider,
    string Name,
    bool Enabled = true,
    string? Endpoint = null,
    UsageAlertSettings? Alerts = null,
    IReadOnlyDictionary<string, string>? Credentials = null);

/// <summary>真实计费窗口；未知剩余比例为 null，Used/Limit 保留超额实际值。</summary>
internal sealed record UsageWindow(
    string Id,
    string Label,
    decimal? RemainingPercent,
    decimal? Used = null,
    decimal? Limit = null,
    string? Unit = null,
    DateTimeOffset? ResetsAt = null,
    int? WindowMinutes = null);

/// <summary>独立钱包余额；没有已知总额时不推导百分比。</summary>
internal sealed record UsageBalance(string Currency, decimal Remaining, string? Label = null);

/// <summary>服务商查询的归一化事实；文本不得包含凭据或原始响应。</summary>
internal sealed record UsageReading(
    IReadOnlyList<UsageWindow> Windows,
    IReadOnlyList<UsageBalance> Balances,
    string? Plan = null,
    string? AccountLabel = null,
    string? Note = null);

/// <summary>账号最新查询状态与最后成功读数；Stale 独立标记失败或超过十五分钟的旧数据。</summary>
internal sealed record UsageAccountState(
    UsageAccount Account,
    UsageReading? Reading,
    string Status,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? LastAttemptAt,
    string? ErrorCode,
    string? Error,
    bool Stale = false);

/// <summary>指向账号或窗口的无秘密提醒；严重度为 critical、warning 或 info。</summary>
internal sealed record UsageAlert(
    string AccountId,
    string Severity,
    string Kind,
    string Message,
    string? WindowId = null);

/// <summary>已声明凭据来源但未被规则识别的路由，供显式关联；不承诺密钥已存在。</summary>
internal sealed record UsageUnlinkedRoute(string Route, string DisplayName, string Kind, string Host);

/// <summary>读取时刻的公开快照；不触发厂商网络查询，也不包含任何凭据字段值。</summary>
internal sealed record UsageSnapshot(
    IReadOnlyList<UsageProviderDefinition> Providers,
    IReadOnlyList<UsageAccountState> Accounts,
    IReadOnlyList<UsageAlert> Alerts,
    DateTimeOffset Now,
    IReadOnlyList<UsageUnlinkedRoute> UnlinkedRoutes,
    bool VaultAvailable = true);

/// <summary>用量领域失败；运行时在公开状态中将适配器消息替换为固定安全文本。</summary>
public sealed class UsageException : Exception
{
    public string Code { get; }
    public TimeSpan? RetryAfter { get; }

    public UsageException(string code, string message, TimeSpan? retryAfter = null) : base(message)
    {
        Code = code;
        RetryAfter = retryAfter;
    }
}

/// <summary>只读查询适配器；使用显式凭据，不扫描本机登录库或轮换共享 refresh token。</summary>
internal interface IUsageProvider
{
    UsageProviderDefinition Definition { get; }
    ValueTask<UsageReading> FetchAsync(UsageAccount account, IReadOnlyDictionary<string, string> credentials, CancellationToken cancellation = default);
}

/// <summary>当前组合提供的服务商读取适配器。</summary>
internal interface IUsageProviderCatalog
{
    IReadOnlyList<IUsageProvider> Providers { get; }
}

/// <summary>无秘密的模型路由来源（默认适配 ProviderHub，测试可注入假目录）。</summary>
internal interface IUsageRouteSource
{
    event Action<string?>? Changed;
    UsageRouteEntry[] ListRoutes();
    string ResolveApiKey(string route, string expectedFingerprint, long expectedKeyRevision);
}
