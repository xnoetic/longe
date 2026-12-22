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
    public TimeSpan ClockSkew { get; set; } = TimeSpan.Zero;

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
