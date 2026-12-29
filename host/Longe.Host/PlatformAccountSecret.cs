using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

/// <summary>R-84, D-118, D-119. Adapts platform <see cref="IDeviceSecret"/> (<see cref="DeviceKeychain"/> on macOS,
/// <see cref="LinuxSecretService"/> on Linux) to <see cref="IAccountSecretEntry"/> for storing remote account
/// master refresh tokens without relaxing the 4,096-byte per-entry ceiling.</summary>
internal sealed class PlatformAccountSecret : IAccountSecretEntry
{
    internal const string AccountServiceName = "ai.longe.host.accounts";
    internal const string AccountItemLabel = "Longe · Remote Account";

    private readonly IDeviceSecret? inner;

    private PlatformAccountSecret(string partition)
    {
        if (OperatingSystem.IsMacOS())
        {
            inner = new DeviceKeychain(partition, AccountServiceName, ChunkedAccountSecretStore.PlatformEntryMaxBytes);
        }
        else if (OperatingSystem.IsLinux())
        {
            inner = new LinuxSecretService(partition, AccountServiceName, AccountItemLabel, ChunkedAccountSecretStore.PlatformEntryMaxBytes);
        }
    }

    public bool Available => inner?.Available == true;
    public int MaxBytes => ChunkedAccountSecretStore.PlatformEntryMaxBytes;

    public void Save(byte[] value)
    {
        if (inner == null || !inner.Available)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(value);
            throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
        }
        try
        {
            inner.Save(value);
        }
        catch (DeskError err) when (err.Code == "BAD_CREDENTIAL")
        {
            throw new HostError("BAD_INPUT", 400);
        }
        catch (DeskError)
        {
            throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
        }
    }

    public byte[]? TryResolve()
    {
        if (inner == null || !inner.Available)
            throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
        try
        {
            return inner.Resolve();
        }
        catch (DeskError err) when (err.Code == "NO_CREDENTIAL")
        {
            return null;
        }
        catch (DeskError)
        {
            throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
        }
    }

    public void Clear()
    {
        if (inner == null || !inner.Available) return;
        try
        {
            inner.Clear();
        }
        catch (DeskError err) when (err.Code is "NO_CREDENTIAL" or "NO_KEYCHAIN")
        {
            // Already absent.
        }
        catch (DeskError)
        {
            // Best-effort clear during sign-out cleanup.
        }
    }

    /// <summary>Creates the platform secret entry factory. In production mode this ALWAYS uses the real OS
    /// keychain / Secret Service with zero bypasses. In local developer/test mode only, setting
    /// <c>LONGE_DEV_MEMORY_VAULT=1</c> opts into an in-memory vault that enforces the exact same 4,096-byte
    /// ceiling and ASCII constraints so automated test suites do not pollute the login keychain.</summary>
    internal static Func<string, IAccountSecretEntry> CreateFactory(bool productionMode)
    {
        if (!productionMode && string.Equals(Environment.GetEnvironmentVariable("LONGE_DEV_MEMORY_VAULT"), "1", StringComparison.Ordinal))
        {
            var mem = new InMemoryAccountSecretVault();
            return mem.Open;
        }
        return static partition => new PlatformAccountSecret(partition);
    }
}
