namespace Longe.Agent.Core.Ports;

// D-88, R-8, R-9. Port 2: Blind Secret Vault Port.
// Enforces write-only blind usage so raw credentials never cross back to UI, logs, prompts, or tool outputs.
// Server implementations bind ciphertext AAD to (TenantId, AccountId); desktop binds single-device slots.

public sealed record SecretScope(string TenantId, string AccountId, string Slot)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TenantId) || TenantId.Contains('\0'))
            throw new AgentCoreException("BAD_SECRET_SCOPE", "TenantId must be non-empty.");
        if (string.IsNullOrWhiteSpace(AccountId) || AccountId.Contains('\0'))
            throw new AgentCoreException("BAD_SECRET_SCOPE", "AccountId must be non-empty.");
        if (string.IsNullOrWhiteSpace(Slot) || Slot.Contains('\0'))
            throw new AgentCoreException("BAD_SECRET_SCOPE", "Slot must be non-empty.");
    }

    /// <summary>
    /// Deterministic AAD binding bytes scoped to (TenantId, AccountId, Slot) for server envelope encryption (R-8).
    /// </summary>
    public byte[] BuildAadBytes()
    {
        Validate();
        return CoreDigest.Utf8.GetBytes($"longe-secret-v1\0{TenantId}\0{AccountId}\0{Slot}");
    }

    public static SecretScope ForDesktopDevice(string slot, string deviceIdentity = "local-device") =>
        new("local-desktop", deviceIdentity, slot);
}

/// <summary>
/// Port 2: Write-only blind secret vault. Deliberately exposes no direct read/echo API (R-8).
/// </summary>
public interface ISecretVaultPort
{
    Task SetSecretAsync(SecretScope scope, ReadOnlyMemory<byte> secretUtf8, CancellationToken ct = default);

    Task DeleteSecretAsync(SecretScope scope, CancellationToken ct = default);

    /// <summary>
    /// Destroys every secret slot owned by (TenantId, AccountId) upon permanent offboarding (R-9).
    /// </summary>
    Task DeleteScopeAsync(string tenantId, string accountId, CancellationToken ct = default);

    Task<bool> HasSecretAsync(SecretScope scope, CancellationToken ct = default);

    /// <summary>
    /// Executes <paramref name="blindAction"/> with transient access to the decrypted secret without
    /// returning raw credentials to callers or logs (R-8).
    /// </summary>
    Task<T> UseSecretAsync<T>(SecretScope scope, Func<string, Task<T>> blindAction, CancellationToken ct = default);
}
