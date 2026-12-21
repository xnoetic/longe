using System.Security.Cryptography;

namespace Longe.Worker.Auth;

// D-88, R-1, R-8, R-10. Dual-plane authentication configuration (data plane vs admin plane).
// Signing key defaults to an ephemeral cryptographically random 32-byte key in dev/test;
// production deployments mount or inject signing material from KMS/HSM.

public sealed class WorkerAuthOptions
{
    public string Issuer { get; set; } = "longe-worker";
    public string DataPlaneAudience { get; set; } = "longe-worker-data";
    public string AdminPlaneAudience { get; set; } = "longe-worker-admin";
    public TimeSpan ClockSkew { get; set; } = TimeSpan.Zero;

    private byte[]? signingKeyBytes;

    public byte[] SigningKeyBytes
    {
        get => signingKeyBytes ??= RandomNumberGenerator.GetBytes(32);
        set
        {
            if (value is null || value.Length < 32)
                throw new ArgumentException("SigningKeyBytes must be at least 32 bytes (256 bits).", nameof(value));
            signingKeyBytes = [..value];
        }
    }
}
