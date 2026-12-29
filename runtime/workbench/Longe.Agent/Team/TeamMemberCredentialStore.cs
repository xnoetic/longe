using System.Security.Cryptography;
using System.Text;

namespace Longe.Agent.Team;

// M13 Team R-8, A-4. Stores the 32-byte long-lived member token strictly in IDeviceSecret
// (macOS Keychain / Linux Secret Service). Zero plaintext ever written to config files or browser storage.
internal sealed class TeamMemberCredentialStore
{
    internal const string ServiceName = "ai.longe.team.member";
    internal const string LinuxLabel = "Longe · Team Member Token";
    internal const int ExpectedRawTokenBytes = 32;
    private const int MaxStoredBytes = 128;

    private readonly Func<string, IDeviceSecret> factory;

    internal TeamMemberCredentialStore(Func<string, IDeviceSecret>? factory = null)
    {
        this.factory = factory ?? CreatePlatformSecret;
    }

    internal static string PartitionFor(string origin, string teamHostId, string memberId)
    {
        // A remote host controls its own identifiers. They must never select an existing
        // connection's token on another origin or collide across delimiter boundaries.
        var input = System.Text.Json.JsonSerializer.Serialize(new[]{origin,teamHostId,memberId}, Longe.Agent.TeamIdentityJson.Default.StringArray);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    internal static IDeviceSecret CreatePlatformSecret(string partition)
    {
        if (OperatingSystem.IsLinux())
            return new LinuxSecretService(partition, ServiceName, LinuxLabel, MaxStoredBytes);
        return new DeviceKeychain(partition, ServiceName, MaxStoredBytes);
    }

    internal bool Available(string origin, string teamHostId, string memberId) =>
        factory(PartitionFor(origin, teamHostId, memberId)).Available;

    internal void SaveToken(string origin, string teamHostId, string memberId, string base64UrlToken)
    {
        if (string.IsNullOrWhiteSpace(base64UrlToken))
            throw new DeskError("BAD_CREDENTIAL");
        var decoded = DecodeBase64Url(base64UrlToken);
        if (decoded.Length != ExpectedRawTokenBytes)
        {
            CryptographicOperations.ZeroMemory(decoded);
            throw new DeskError("BAD_CREDENTIAL");
        }
        CryptographicOperations.ZeroMemory(decoded);

        var rawBytes = Encoding.ASCII.GetBytes(base64UrlToken);
        try
        {
            factory(PartitionFor(origin, teamHostId, memberId)).Save(rawBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawBytes);
        }
    }

    internal string ResolveToken(string origin, string teamHostId, string memberId)
    {
        var bytes = factory(PartitionFor(origin, teamHostId, memberId)).Resolve();
        try
        {
            var token = Encoding.ASCII.GetString(bytes);
            var decoded = DecodeBase64Url(token);
            var valid = decoded.Length == ExpectedRawTokenBytes;
            CryptographicOperations.ZeroMemory(decoded);
            if (!valid) throw new DeskError("BAD_CREDENTIAL");
            return token;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal void ClearToken(string origin, string teamHostId, string memberId) =>
        factory(PartitionFor(origin, teamHostId, memberId)).Clear();

    internal static byte[] DecodeBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 0: break;
            default: return [];
        }
        try
        {
            return Convert.FromBase64String(s);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    internal static string EncodeBase64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
