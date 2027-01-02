using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Crypto;
using Longe.LocalStorage;

namespace Longe.Agent;

/// <summary>M18 (#428, D-141, R-8). Persisted explicit headless vault configuration (never enabled implicitly).</summary>
public sealed record HeadlessVaultConfigRecord(
    int Version,
    bool Enabled,
    string ProfileFingerprint,
    string? MasterKeyPath = null,
    bool UseSystemdCredential = false);

internal sealed record HeadlessVaultBlobRecord(
    int Version,
    string ServiceName,
    string PartitionHash,
    string WrappedDek,
    string DekNonce,
    string DekTag,
    string Ciphertext,
    string PayloadNonce,
    string PayloadTag);

/// <summary>
/// M18 (#428, D-141, R-8, Host R-105).
/// Headless AES-256-GCM envelope secret store implementing <see cref="IDeviceSecret"/>:
/// - Explicit opt-in only via <c>vault-v1/headless-config.json</c> (never silent fallback from desktop keychain);
/// - Requires verified sandbox read-deny capability (<see cref="CommandSandbox.ReadDenyAvailable"/>);
/// - Strictly validates KEK file via <see cref="LocalPathProbe"/> / <see cref="PathSecurity"/> (regular file, non-symlink,
///   owner==current user, 0400/0600, outside temp directories and git repositories) or systemd <c>$CREDENTIALS_DIRECTORY/longe-master.key</c>;
/// - Never reads API keys from environment variables, .env files, or command-line arguments;
/// - Per-entry independent 32-byte DEK, AAD = (profileFingerprint || serviceName || partition), 0700 dir / 0600 files.
/// </summary>
internal sealed class HeadlessEnvelopeSecretStore : IDeviceSecret
{
    public const string VaultFolderName = "vault-v1";
    public const string ConfigFileName = "headless-config.json";
    public const string SystemdCredentialName = "longe-master.key";

    private readonly string profileHome;
    private readonly string vaultDir;
    private readonly string serviceName;
    private readonly string partition;
    private readonly int limit;
    private readonly Func<bool> readDenyCheck;
    private readonly Func<string, string?> envReader;

    public HeadlessEnvelopeSecretStore(
        string profileHome,
        string partition,
        string serviceName = "ai.longe.workbench.opencode.go",
        int maxBytes = 4096,
        Func<bool>? readDenyCheck = null,
        Func<string, string?>? envReader = null)
    {
        this.profileHome = Path.GetFullPath(profileHome);
        vaultDir = Path.Combine(this.profileHome, VaultFolderName);
        this.partition = partition;
        this.serviceName = serviceName;
        limit = maxBytes;
        this.readDenyCheck = readDenyCheck ?? (() => CommandSandbox.ReadDenyAvailable);
        this.envReader = envReader ?? Environment.GetEnvironmentVariable;
    }

    public static string VaultDirectory(string profileHome) =>
        Path.Combine(Path.GetFullPath(profileHome), VaultFolderName);

    public static string ConfigFilePath(string profileHome) =>
        Path.Combine(VaultDirectory(profileHome), ConfigFileName);

    public static string ComputeProfileFingerprint(string profileHome)
    {
        var full = Path.GetFullPath(profileHome);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("longe-profile/v1\0" + full)));
    }

    /// <summary>Explicitly initializes headless envelope vault configuration and (if requested) generates a 0600 KEK file.</summary>
    public static HeadlessVaultConfigRecord Initialize(
        string profileHome,
        string? masterKeyPath,
        bool useSystemdCredential = false,
        bool generateKeyIfMissing = false,
        Func<bool>? readDenyCheck = null,
        Func<string, string?>? envReader = null)
    {
        var sandboxOk = (readDenyCheck ?? (() => CommandSandbox.ReadDenyAvailable))();
        if (!sandboxOk)
            throw new DeskError("KEYCHAIN", "当前环境无法验证命令沙箱拒读能力，已拒绝开启无头加密密库。");

        if (!useSystemdCredential && string.IsNullOrWhiteSpace(masterKeyPath))
            throw new DeskError("BAD_INPUT", "无头模式须指定 --master-key 路径或 --systemd-credential。");

        var fullHome = Path.GetFullPath(profileHome);
        var vDir = VaultDirectory(fullHome);
        OwnerOnlyPath.EnsureDirectory(vDir);

        string? normalizedKeyPath = null;
        if (!useSystemdCredential)
        {
            normalizedKeyPath = Path.GetFullPath(masterKeyPath!);
            ValidateMasterKeyLocation(normalizedKeyPath, envReader ?? Environment.GetEnvironmentVariable);
            if (!File.Exists(normalizedKeyPath))
            {
                if (!generateKeyIfMissing)
                    throw new DeskError("KEYCHAIN", "主密钥文件不存在。");
                var keyDir = Path.GetDirectoryName(normalizedKeyPath);
                if (!string.IsNullOrEmpty(keyDir))
                    OwnerOnlyPath.EnsureDirectory(keyDir);
                var raw = RandomNumberGenerator.GetBytes(AesGcmEnvelopeCipher.KeySize);
                try
                {
                    var hex = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(raw) + "\n");
                    try { WritePrivateFile(normalizedKeyPath, hex, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                    finally { CryptographicOperations.ZeroMemory(hex); }
                }
                finally { CryptographicOperations.ZeroMemory(raw); }
            }
            var testKey = LoadAndValidateKeyFile(normalizedKeyPath, isSystemdCred: false, envReader ?? Environment.GetEnvironmentVariable);
            CryptographicOperations.ZeroMemory(testKey);
        }
        else
        {
            var testKey = LoadSystemdCredentialKey(envReader ?? Environment.GetEnvironmentVariable);
            CryptographicOperations.ZeroMemory(testKey);
        }

        var cfg = new HeadlessVaultConfigRecord(
            Version: 1,
            Enabled: true,
            ProfileFingerprint: ComputeProfileFingerprint(fullHome),
            MasterKeyPath: normalizedKeyPath,
            UseSystemdCredential: useSystemdCredential);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(cfg, AgentJsonContext.Strict.HeadlessVaultConfigRecord);
        WritePrivateFile(ConfigFilePath(fullHome), bytes, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return cfg;
    }

    public static HeadlessVaultConfigRecord? TryReadConfig(string profileHome)
    {
        var path = ConfigFilePath(profileHome);
        if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile) return null;
        try
        {
            var raw = Wire.Read(path, 16 * 1024);
            var cfg = JsonSerializer.Deserialize(raw, AgentJsonContext.Strict.HeadlessVaultConfigRecord);
            return cfg is { Version: 1, Enabled: true } ? cfg : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or DeskError)
        {
            return null;
        }
    }

    public bool Available
    {
        get
        {
            if (!readDenyCheck()) return false;
            var cfg = TryReadConfig(profileHome);
            if (cfg is null) return false;
            try
            {
                var kek = ResolveKek(cfg);
                CryptographicOperations.ZeroMemory(kek);
                return true;
            }
            catch (DeskError)
            {
                return false;
            }
        }
    }

    private string EntryFilePath()
    {
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serviceName + "\0" + partition)));
        return Path.Combine(vaultDir, id + ".vault");
    }

    private byte[] BuildAad(HeadlessVaultConfigRecord cfg) =>
        Encoding.UTF8.GetBytes($"longe-headless-vault/v1\0{cfg.ProfileFingerprint}\0{serviceName}\0{partition}");

    public bool IsPresent()
    {
        if (!Available) return false;
        return LocalPathProbe.InspectKind(EntryFilePath()) == LocalPathEntryKind.RegularFile;
    }

    public void Save(byte[] value)
    {
        try
        {
            if (!readDenyCheck()) throw new DeskError("NO_KEYCHAIN");
            var cfg = TryReadConfig(profileHome) ?? throw new DeskError("NO_KEYCHAIN");
            DeviceKeychain.Check(value, limit);
            OwnerOnlyPath.EnsureDirectory(vaultDir);

            var kek = ResolveKek(cfg);
            try
            {
                var aad = BuildAad(cfg);
                var blob = AesGcmEnvelopeCipher.Encrypt(kek, value, aad);
                var rec = new HeadlessVaultBlobRecord(
                    Version: 1,
                    ServiceName: serviceName,
                    PartitionHash: Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(partition))),
                    WrappedDek: Convert.ToBase64String(blob.WrappedDek),
                    DekNonce: Convert.ToBase64String(blob.DekNonce),
                    DekTag: Convert.ToBase64String(blob.DekTag),
                    Ciphertext: Convert.ToBase64String(blob.Ciphertext),
                    PayloadNonce: Convert.ToBase64String(blob.PayloadNonce),
                    PayloadTag: Convert.ToBase64String(blob.PayloadTag));
                var bytes = JsonSerializer.SerializeToUtf8Bytes(rec, AgentJsonContext.Strict.HeadlessVaultBlobRecord);
                WritePrivateFile(EntryFilePath(), bytes, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }

    public byte[] Resolve()
    {
        if (!readDenyCheck()) throw new DeskError("NO_KEYCHAIN");
        var cfg = TryReadConfig(profileHome) ?? throw new DeskError("NO_KEYCHAIN");
        var path = EntryFilePath();
        if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile)
            throw new DeskError("NO_CREDENTIAL");

        var kek = ResolveKek(cfg);
        byte[]? plain = null;
        try
        {
            var raw = Wire.Read(path, 64 * 1024);
            var rec = JsonSerializer.Deserialize(raw, AgentJsonContext.Strict.HeadlessVaultBlobRecord)
                ?? throw new DeskError("KEYCHAIN");
            if (rec.Version != 1) throw new DeskError("KEYCHAIN");
            var blob = new AesGcmEnvelopeBlob(
                Convert.FromBase64String(rec.WrappedDek),
                Convert.FromBase64String(rec.DekNonce),
                Convert.FromBase64String(rec.DekTag),
                Convert.FromBase64String(rec.Ciphertext),
                Convert.FromBase64String(rec.PayloadNonce),
                Convert.FromBase64String(rec.PayloadTag));
            plain = AesGcmEnvelopeCipher.Decrypt(kek, blob, BuildAad(cfg));
            DeviceKeychain.Check(plain, limit);
            var result = plain;
            plain = null;
            return result;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            throw new DeskError("KEYCHAIN");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void Clear()
    {
        var path = EntryFilePath();
        try
        {
            if (LocalPathProbe.InspectKind(path) == LocalPathEntryKind.RegularFile)
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeskError("KEYCHAIN");
        }
    }

    private byte[] ResolveKek(HeadlessVaultConfigRecord cfg)
    {
        if (cfg.UseSystemdCredential)
            return LoadSystemdCredentialKey(envReader);
        if (string.IsNullOrWhiteSpace(cfg.MasterKeyPath))
            throw new DeskError("NO_KEYCHAIN");
        return LoadAndValidateKeyFile(cfg.MasterKeyPath, isSystemdCred: false, envReader);
    }

    private static byte[] LoadSystemdCredentialKey(Func<string, string?> env)
    {
        var dir = env("CREDENTIALS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir))
            throw new DeskError("NO_KEYCHAIN", "systemd 凭据目录 CREDENTIALS_DIRECTORY 不可用，拒绝静默降级。");
        var probe = LocalPathProbe.Inspect(dir);
        if (probe.Kind != LocalPathEntryKind.Directory)
            throw new DeskError("NO_KEYCHAIN", "CREDENTIALS_DIRECTORY 不是合法目录。");
        var keyPath = Path.Combine(dir, SystemdCredentialName);
        return LoadAndValidateKeyFile(keyPath, isSystemdCred: true, env);
    }

    internal static void ValidateMasterKeyLocation(string fullPath, Func<string, string?> env)
    {
        if (!Path.IsPathFullyQualified(fullPath))
            throw new DeskError("KEYCHAIN", "主密钥路径必须为绝对路径。");
        var norm = Path.TrimEndingDirectorySeparator(fullPath);

        // Forbid temporary directories.
        var forbiddenRoots = new List<string> { "/tmp", "/private/tmp", "/var/tmp", "/private/var/tmp" };
        var tmpEnv = env("TMPDIR");
        if (!string.IsNullOrWhiteSpace(tmpEnv) && Path.IsPathFullyQualified(tmpEnv))
            forbiddenRoots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(tmpEnv)));
        foreach (var tmp in forbiddenRoots)
        {
            if (norm.Equals(tmp, StringComparison.Ordinal) ||
                norm.StartsWith(tmp + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new DeskError("KEYCHAIN", "主密钥文件严禁存放在临时目录中。");
        }

        // Forbid placing the master key inside any git repository working tree.
        var dir = Path.GetDirectoryName(norm);
        while (!string.IsNullOrEmpty(dir))
        {
            var gitPath = Path.Combine(dir, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
                throw new DeskError("KEYCHAIN", "主密钥文件严禁存放在代码仓库目录中。");
            var parent = Path.GetDirectoryName(dir);
            if (parent == dir) break;
            dir = parent;
        }
    }

    internal static byte[] LoadAndValidateKeyFile(string keyPath, bool isSystemdCred, Func<string, string?> env)
    {
        if (!isSystemdCred)
            ValidateMasterKeyLocation(keyPath, env);

        if (LocalPathProbe.InspectKind(keyPath) != LocalPathEntryKind.RegularFile)
            throw new DeskError("KEYCHAIN", "主密钥必须是常规文件且不能是符号链接。");

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (!isSystemdCred && !OwnedByCurrentUser(keyPath))
                throw new DeskError("KEYCHAIN", "主密钥文件属主必须为当前进程用户。");
            var mode = File.GetUnixFileMode(keyPath);
            var forbiddenBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute |
                                UnixFileMode.UserExecute;
            if ((mode & forbiddenBits) != 0)
                throw new DeskError("KEYCHAIN", "主密钥文件权限过宽，仅允许 0400 或 0600。");
        }

        var raw = File.ReadAllBytes(keyPath);
        try
        {
            if (raw.Length > 1024 || !AesGcmEnvelopeCipher.TryParseKeyMaterial(raw, out var key))
                throw new DeskError("KEYCHAIN", "主密钥内容无效（需 32 字节原始密钥、64 位十六进制或 Base64）。");
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private static bool OwnedByCurrentUser(string path)
    {
        try { return OwnerOnlyPath.InspectPrivateFacts(path).OwnerMatchesCurrentUser; }
        catch (LocalPathSecurityException) { return false; }
    }

    private static void WritePrivateFile(string path, byte[] bytes, UnixFileMode mode)
    {
        var dir = Path.GetDirectoryName(path)!;
        OwnerOnlyPath.EnsureDirectory(dir);
        var tmp = Path.Combine(dir, ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Private from the first byte: a chmod afterwards leaves a moment when others can open it.
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var fs = new FileStream(tmp, options))
                fs.Write(bytes);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(tmp, mode);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
