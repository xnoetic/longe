using Longe.Agent.Core.Ports;
using Longe.Worker.Embed;
using Longe.Worker.Policy;

namespace Longe.Worker;

// R-1, R-7, R-8, S-13, S-14. Reads the deployment settings under `LongeWorker:`.
// Only the Development environment may start with stand-ins (temporary database, one-off keys). Every other environment
// counts as production: a missing or malformed setting stops startup instead of being replaced or ignored.
// Error messages name the setting, never its value.

public static class WorkerDeploymentConfiguration
{
    public const string InvalidSettingCode = "INVALID_SETTING";
    public const string MissingSettingCode = "MISSING_SETTING";

    private const string Root = "LongeWorker:";

    public static void ApplyDeploymentSettings(this WorkerOptions options, IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);

        ApplyStorageAndKeys(options, configuration, isDevelopment);
        ApplyAuth(options, configuration, isDevelopment);
        ApplyTokenExchange(options, configuration, isDevelopment);
        ApplyModels(options, configuration);
        ApplyAgUi(options, configuration);
    }

    private static void ApplyStorageAndKeys(WorkerOptions options, IConfiguration configuration, bool isDevelopment)
    {
        if (Text(configuration, "SqliteDbPath") is { } dbPath)
            options.Storage.SqliteDbPath = dbPath;
        else if (!isDevelopment)
            throw Missing("SqliteDbPath", "数据不可写入临时目录");

        options.KeyEncryption.MountedKeyFilePath = Text(configuration, "MountedKeyFilePath");
        if (options.KeyEncryption.MountedKeyFilePath is null && !isDevelopment)
            throw Missing("MountedKeyFilePath", "不使用临时主密钥（R-8）");

        // Outside Development the environment-variable master key stays refused as well (WorkerKekProviderFactory).
        var stated = Boolean(configuration, "IsProduction");
        if (stated == false && !isDevelopment)
            throw Invalid("IsProduction", "只有 Development 环境可以为 false");
        options.KeyEncryption.IsProduction = stated ?? !isDevelopment;
    }

    private static void ApplyAuth(WorkerOptions options, IConfiguration configuration, bool isDevelopment)
    {
        // R-1: AddLongeWorker fails when this is set and no signing key was given.
        options.Auth.RequireConfiguredSigningKey = !isDevelopment;
        if (Text(configuration, "SigningKeyBase64") is { } signingKey)
            options.Auth.SigningKeyBytes = Convert.FromBase64String(signingKey);

        // S-14, A-18: The only basis of the same-origin embed exemption; the Host header is never trusted.
        if (Text(configuration, "PublicOrigin") is { } publicOrigin)
        {
            if (!WorkerEmbedAuthService.TryNormalizeOrigin(publicOrigin, out var normalized))
                throw Invalid("PublicOrigin", "须为 http(s)://host[:port]");
            options.Auth.WorkerPublicOrigin = normalized;
        }

        // S-14, R-1: registered embed host clients — each with its own ticket secret and owned tenants:
        //   LongeWorker:EmbedClients:<clientAppId>:SecretBase64 = <base64, >= 32 bytes>
        //   LongeWorker:EmbedClients:<clientAppId>:Tenants      = "tenant-a,tenant-b" (or Tenants:0, Tenants:1, ...)
        foreach (var client in configuration.GetSection(Root + "EmbedClients").GetChildren())
        {
            var secret = client["SecretBase64"];
            if (string.IsNullOrWhiteSpace(secret))
                throw Missing($"EmbedClients:{client.Key}:SecretBase64", "宿主票据须有独立密钥");
            var tenantsSection = client.GetSection("Tenants");
            var tenants = tenantsSection.GetChildren().Any()
                ? tenantsSection.GetChildren().Select(c => c.Value ?? string.Empty)
                : (tenantsSection.Value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            options.Auth.RegisterEmbedClient(client.Key, Convert.FromBase64String(secret.Trim()), tenants);
        }

        if (Text(configuration, "EmbedSessionLifetimeSeconds") is { } lifetime)
        {
            if (!int.TryParse(lifetime, out var seconds) || seconds <= 0)
                throw Invalid("EmbedSessionLifetimeSeconds", "须为正整数");
            options.Auth.EmbedSessionLifetime = TimeSpan.FromSeconds(seconds);
        }
    }

    private static void ApplyTokenExchange(WorkerOptions options, IConfiguration configuration, bool isDevelopment)
    {
        options.TokenExchange.ExchangeEndpoint = Endpoint("TokenExchangeEndpointUrl", Text(configuration, "TokenExchangeEndpointUrl"));
        options.TokenExchange.ServiceAssertionToken = Text(configuration, "TokenExchangeServiceAssertionToken");

        // R-8 §2: Without it the enterprise cannot tell this service from anyone else asking for an employee's token.
        if (options.TokenExchange.ExchangeEndpoint is not null && options.TokenExchange.ServiceAssertionToken is null && !isDevelopment)
            throw Missing("TokenExchangeServiceAssertionToken", "已配置换票端点时必须提供服务身份凭据（R-8）");
    }

    private static void ApplyModels(WorkerOptions options, IConfiguration configuration)
    {
        options.Models.GlobalEndpoint = Endpoint("ModelEndpointUrl", Text(configuration, "ModelEndpointUrl"));

        if (Text(configuration, "ModelEndpointTrustLevel") is { } trust)
        {
            options.Models.GlobalTrustLevel = trust.ToLowerInvariant() switch
            {
                "internalonly" => EgressTrustLevel.InternalOnly,
                "standardcloud" => EgressTrustLevel.StandardCloud,
                "externalbyok" => EgressTrustLevel.ExternalByok,
                _ => throw Invalid("ModelEndpointTrustLevel", "须为 internalOnly、standardCloud 或 externalByok")
            };
        }

        foreach (var template in configuration.GetSection(Root + "ByokTemplates").GetChildren())
        {
            var name = $"ByokTemplates:{template.Key}";
            options.Models.ByokTemplates[template.Key] = Endpoint(name, template.Value?.Trim()) ?? throw Invalid(name, "端点不能为空");
        }
    }

    private static void ApplyAgUi(WorkerOptions options, IConfiguration configuration)
    {
        // M17 (#400, R-15): AG-UI entry is strictly opt-in (default false).
        if (Boolean(configuration, "AgUi:Enabled") is { } enabled)
            options.AgUi.Enabled = enabled;
        if (Boolean(configuration, "AgUi:AllowBaiciActivity") is { } allowBaici)
            options.AgUi.AllowBaiciActivity = allowBaici;
    }

    private static string? Text(IConfiguration configuration, string name)
    {
        var value = configuration[Root + name]?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static bool? Boolean(IConfiguration configuration, string name)
    {
        if (Text(configuration, name) is not { } value)
            return null;
        return bool.TryParse(value, out var parsed) ? parsed : throw Invalid(name, "须为 true 或 false");
    }

    private static Uri? Endpoint(string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        return WorkerEndpointPolicy.Validate(value, out var reason) ?? throw Invalid(name, reason);
    }

    private static InvalidOperationException Missing(string name, string reason) =>
        new($"{MissingSettingCode}: 必须配置 {Root}{name}：{reason}。");

    private static InvalidOperationException Invalid(string name, string reason) =>
        new($"{InvalidSettingCode}: {Root}{name} 无效：{reason.TrimEnd('。')}。");
}
