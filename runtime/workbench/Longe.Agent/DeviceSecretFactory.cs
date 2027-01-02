using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

public sealed record SecretBackendStateRecord(
    int Version,
    string ActiveBackend, // "keychain" | "secret-service" | "headless-envelope" | "unavailable"
    string? PreviousBackend = null,
    string[]? NeedsReentryServices = null);

/// <summary>
/// M18 (#428, D-141, R-8). Unified device-secret backend factory shared across all 6 workbench/host credential
/// call sites plus RemoteHostIdentityManager:
/// - Explicit headless envelope vault (vault-v1/headless-config.json) when configured and sandbox read-deny is verified;
/// - macOS Keychain (DeviceKeychain) on macOS desktop;
/// - Linux Secret Service (LinuxSecretService) on Linux desktop when available;
/// - Fail-closed Unavailable backend otherwise (never silently degrades).
/// Switching backends never silently migrates prior secrets; instead records which services require re-entry.
/// </summary>
public static class DeviceSecretFactory
{
    public const string BackendKeychain = "keychain";
    public const string BackendSecretService = "secret-service";
    public const string BackendHeadlessEnvelope = "headless-envelope";
    public const string BackendUnavailable = "unavailable";

    private static readonly string[] KnownCredentialServices =
    [
        "ai.longe.workbench.opencode.go",
        "ai.longe.host.daemon",
        "ai.longe.host.accounts",
        "ai.longe.team.member",
        "ai.longe.workbench.usage",
        "ai.longe.workbench.web"
    ];

    private sealed class UnavailableDeviceSecret : IDeviceSecret
    {
        public static readonly UnavailableDeviceSecret Instance = new();
        public bool Available => false;
        public bool IsPresent() => false;
        public void Save(byte[] value)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(value);
            throw new DeskError("NO_KEYCHAIN", "当前环境缺少可用密钥后端；无头 Linux 请先运行 longe daemon init 初始化加密密库。");
        }
        public byte[] Resolve() => throw new DeskError("NO_KEYCHAIN");
        public void Clear() => throw new DeskError("NO_KEYCHAIN");
    }

    private static volatile string? defaultProfileHome;

    public static void ConfigureProfileHome(string? profileHome)
    {
        defaultProfileHome = string.IsNullOrWhiteSpace(profileHome) ? null : Path.GetFullPath(profileHome);
    }

    public static string? DefaultProfileHome => defaultProfileHome;

    internal static string? InferProfileHome(string? storeOrHome)
    {
        if (!string.IsNullOrWhiteSpace(storeOrHome))
        {
            var full = Path.GetFullPath(storeOrHome);
            if (HeadlessEnvelopeSecretStore.TryReadConfig(full) is not null) return full;
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && HeadlessEnvelopeSecretStore.TryReadConfig(parent) is not null)
                return parent;
        }
        return defaultProfileHome;
    }

    public static string ActiveBackendName(string? profileHome = null, Func<bool>? readDenyCheck = null)
    {
        var home = InferProfileHome(profileHome);
        if (home is not null && HeadlessEnvelopeSecretStore.TryReadConfig(home) is not null)
        {
            var probe = new HeadlessEnvelopeSecretStore(home, new string('0', 64), readDenyCheck: readDenyCheck);
            return probe.Available ? BackendHeadlessEnvelope : BackendUnavailable;
        }
        if (OperatingSystem.IsMacOS()) return BackendKeychain;
        if (OperatingSystem.IsLinux())
        {
            var probe = new LinuxSecretService(new string('0', 64));
            return probe.Available ? BackendSecretService : BackendUnavailable;
        }
        return BackendUnavailable;
    }

    /// <summary>
    /// Records the active backend under vault-v1/backend.json. When switching backends, NEVER auto-migrates old secrets;
    /// records NeedsReentryServices so CLI/UI tells the owner which credentials must be re-entered.
    /// </summary>
    public static SecretBackendStateRecord InspectOrRecordBackendState(
        string profileHome,
        Func<bool>? readDenyCheck = null)
    {
        var fullHome = Path.GetFullPath(profileHome);
        var current = ActiveBackendName(fullHome, readDenyCheck);
        var path = Path.Combine(HeadlessEnvelopeSecretStore.VaultDirectory(fullHome), "backend.json");
        SecretBackendStateRecord? prior = null;
        if (LocalPathProbe.InspectKind(path) == LocalPathEntryKind.RegularFile)
        {
            try { prior = JsonSerializer.Deserialize(Wire.Read(path, 8192), AgentJsonContext.Strict.SecretBackendStateRecord); }
            catch { }
        }
        if (prior is not null && string.Equals(prior.ActiveBackend, current, StringComparison.Ordinal))
            return prior;

        var switched = prior is not null &&
            !string.Equals(prior.ActiveBackend, BackendUnavailable, StringComparison.Ordinal) &&
            !string.Equals(prior.ActiveBackend, current, StringComparison.Ordinal);

        var next = new SecretBackendStateRecord(
            Version: 1,
            ActiveBackend: current,
            PreviousBackend: switched ? prior!.ActiveBackend : prior?.PreviousBackend,
            NeedsReentryServices: switched ? KnownCredentialServices : prior?.NeedsReentryServices);

        try
        {
            var dir = Path.GetDirectoryName(path)!;
            OwnerOnlyPath.EnsureDirectory(dir);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next, AgentJsonContext.Strict.SecretBackendStateRecord);
            Wire.Write(path, bytes);
        }
        catch { }
        return next;
    }

    internal static IDeviceSecret Create(
        string partition,
        string serviceName = "ai.longe.workbench.opencode.go",
        string itemLabel = "Longe · OpenCode Go",
        int maxBytes = 4096,
        string? profileHome = null,
        Func<bool>? readDenyCheck = null,
        Func<string, string?>? envReader = null)
    {
        var home = InferProfileHome(profileHome);
        if (home is not null && HeadlessEnvelopeSecretStore.TryReadConfig(home) is not null)
        {
            return new HeadlessEnvelopeSecretStore(
                home, partition, serviceName, maxBytes, readDenyCheck, envReader);
        }
        if (OperatingSystem.IsMacOS())
            return new DeviceKeychain(partition, serviceName, maxBytes);
        if (OperatingSystem.IsLinux())
        {
            var linux = new LinuxSecretService(partition, serviceName, itemLabel, maxBytes);
            return linux.Available ? linux : UnavailableDeviceSecret.Instance;
        }
        return UnavailableDeviceSecret.Instance;
    }
}
