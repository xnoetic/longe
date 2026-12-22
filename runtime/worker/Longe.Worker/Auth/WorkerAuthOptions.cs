using System.Security.Cryptography;

namespace Longe.Worker.Auth;

// D-88, R-1, R-8, R-10. Dual-plane authentication configuration (data plane vs admin plane).
// In dev/test the signing key falls back to an ephemeral cryptographically random 32-byte key.
// Outside development (RequireConfiguredSigningKey = true) startup fails unless signing material is
// explicitly configured (mounted or injected from KMS/HSM); a silently generated key is never used there.
// Follow-up (not done here): separate data-plane and admin-plane signing keys.

public sealed class WorkerAuthOptions
{
    public const string MissingSigningKeyCode = "SIGNING_KEY_NOT_CONFIGURED";

    public string Issuer { get; set; } = "longe-worker";
    public string DataPlaneAudience { get; set; } = "longe-worker-data";
    public string AdminPlaneAudience { get; set; } = "longe-worker-admin";
    public string EmbedTicketAudience { get; set; } = "longe-worker-embed-ticket";
    public TimeSpan ClockSkew { get; set; } = TimeSpan.Zero;
    public TimeSpan MaxEmbedTicketLifetime { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan EmbedSessionLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// S-14, A-18, R-1: Registered embed host clients. Each clientAppId has its OWN HMAC secret for host-signed
    /// one-time embed tickets and the set of tenants it may mint tickets for. A ticket whose `cid` is not registered
    /// is rejected — there is NO fallback to <see cref="SigningKeyBytes"/>, so the data-plane master key never signs
    /// or verifies embed tickets.
    /// </summary>
    public Dictionary<string, EmbedClientRegistration> EmbedClients { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// S-14, A-18: The Worker's own public origin (scheme://host[:port]) as configured by the deployment. It is the
    /// only basis for the same-origin embed exemption; the request Host header is never trusted for it. When unset,
    /// no same-origin exemption exists and every ticket origin must be in the tenant embed whitelist.
    /// </summary>
    public string? WorkerPublicOrigin { get; set; }

    public void RegisterEmbedClient(string clientAppId, byte[] secret, IEnumerable<string> allowedTenantIds)
    {
        if (string.IsNullOrWhiteSpace(clientAppId))
            throw new ArgumentException("clientAppId required.", nameof(clientAppId));
        if (secret is null || secret.Length < 32)
            throw new ArgumentException("Embed client secret must be at least 32 bytes (256 bits).", nameof(secret));
        var tenants = new HashSet<string>(
            (allowedTenantIds ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()),
            StringComparer.Ordinal);
        if (tenants.Count == 0)
            throw new ArgumentException("Embed client must be bound to at least one tenant.", nameof(allowedTenantIds));
        EmbedClients[clientAppId.Trim()] = new EmbedClientRegistration([..secret], tenants);
    }

    internal bool TryGetEmbedClient(string? clientAppId, out EmbedClientRegistration registration)
    {
        registration = null!;
        if (string.IsNullOrWhiteSpace(clientAppId))
            return false;
        if (!EmbedClients.TryGetValue(clientAppId, out var found) || found.Secret is not { Length: >= 32 })
            return false;
        registration = found;
        return true;
    }

    /// <summary>
    /// R-1 / R-10: upper bound on admin-plane token lifetime, enforced both when issuing and when validating
    /// (exp - iat). Admin tokens carry tenant-wide configuration power and must stay short-lived.
    /// </summary>
    public TimeSpan MaxAdminTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// When true (production / any non-development host), <see cref="ValidateForStartup"/> throws unless
    /// <see cref="SigningKeyBytes"/> was explicitly configured.
    /// </summary>
    public bool RequireConfiguredSigningKey { get; set; }

    private byte[]? signingKeyBytes;
    private bool signingKeyConfigured;

    public bool HasConfiguredSigningKey => signingKeyConfigured;

    public byte[] SigningKeyBytes
    {
        get
        {
            if (signingKeyBytes is null && RequireConfiguredSigningKey)
                throw new InvalidOperationException($"{MissingSigningKeyCode}: 生产环境必须显式配置令牌签名密钥（R-1）。");
            return signingKeyBytes ??= RandomNumberGenerator.GetBytes(32);
        }
        set
        {
            if (value is null || value.Length < 32)
                throw new ArgumentException("SigningKeyBytes must be at least 32 bytes (256 bits).", nameof(value));
            signingKeyBytes = [..value];
            signingKeyConfigured = true;
        }
    }

    /// <summary>Fails fast at startup when a production host has no explicitly configured signing key (R-1).</summary>
    public void ValidateForStartup()
    {
        if (RequireConfiguredSigningKey && !signingKeyConfigured)
            throw new InvalidOperationException($"{MissingSigningKeyCode}: 生产环境必须显式配置令牌签名密钥（LongeWorker:SigningKeyBase64），拒绝使用临时随机密钥启动（R-1）。");
        if (MaxAdminTokenLifetime <= TimeSpan.Zero)
            throw new InvalidOperationException("MaxAdminTokenLifetime must be positive.");
    }
}

/// <summary>S-14, A-18, R-1: one registered embed host client — its own ticket secret and owned tenants.</summary>
public sealed record EmbedClientRegistration(byte[] Secret, IReadOnlySet<string> AllowedTenantIds);
