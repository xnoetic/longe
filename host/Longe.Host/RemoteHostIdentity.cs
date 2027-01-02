using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

/// <summary>
/// R-105, R-107 (D-138, #425). Manages the host's long-term ECDSA P-256 identity:
/// public metadata (hostId, SPKI, hfp) stored in <c>host-identity-v1.json</c> (0600),
/// private key stored strictly in <see cref="IDeviceSecret"/> under service <c>ai.longe.host.daemon</c>.
/// Also issues self-signed P-256 TLS certificates bound to the same hostIdentityKey (SAN + serverAuth, &lt;= 825 days).
/// </summary>
internal sealed class RemoteHostIdentityManager
{
    internal const string SecretServiceName = "ai.longe.host.daemon";
    internal const string SecretItemLabel = "Longe · Remote Daemon Identity";
    private const int MaxKeyBytes = 4096;

    private readonly string home;
    private readonly TimeProvider clock;
    private readonly Func<string, IDeviceSecret> secretFactory;
    private readonly Lock sync = new();
    private RemoteHostIdentityRecord? cachedRecord;
    private byte[]? cachedPkcs8;

    internal RemoteHostIdentityManager(
        string home,
        TimeProvider? clock = null,
        Func<string, IDeviceSecret>? secretFactory = null)
    {
        this.home = home;
        this.clock = clock ?? TimeProvider.System;
        this.secretFactory = secretFactory ?? CreateDefaultSecretFactory(home);
    }

    private string PartitionName =>
        "host-identity-" + RemoteDaemonPolicy.Sha256Hex(Path.GetFullPath(home))[..16];

    internal static Func<string, IDeviceSecret> CreateDefaultSecretFactory(string home)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("LONGE_DEV_MEMORY_VAULT"), "1", StringComparison.Ordinal))
        {
            var mem = new InMemoryDeviceSecretStore();
            return partition => mem.Open(partition);
        }
        return static partition =>
        {
            if (OperatingSystem.IsMacOS())
                return new DeviceKeychain(partition, SecretServiceName, MaxKeyBytes);
            if (OperatingSystem.IsLinux())
                return new LinuxSecretService(partition, SecretServiceName, SecretItemLabel, MaxKeyBytes);
            return new UnavailableDeviceSecret();
        };
    }

    /// <summary>Pure read of public identity metadata without touching OS keychain (R-8).</summary>
    public RemoteHostIdentityRecord? TryReadPublic()
    {
        lock (sync)
        {
            if (cachedRecord is not null) return cachedRecord;
            var path = Path.Combine(home, RemoteDaemonStore.HostIdentityFileName);
            if (!File.Exists(path)) return null;
            try
            {
                var rec = DevelopmentProfile.Load<RemoteHostIdentityRecord>(home, RemoteDaemonStore.HostIdentityFileName, 64 * 1024);
                if (string.IsNullOrWhiteSpace(rec.HostId) || string.IsNullOrWhiteSpace(rec.PublicKeySpkiBase64) ||
                    rec.Fingerprint is not { Length: 64 })
                    return null;
                cachedRecord = rec;
                return rec;
            }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public RemoteHostIdentityRecord EnsureIdentity(string hostName)
    {
        lock (sync)
        {
            var sanitizedName = RemoteDaemonConfigRecord.SanitizeHostName(hostName);
            if (cachedRecord is not null && cachedPkcs8 is not null)
            {
                if (!string.Equals(cachedRecord.HostName, sanitizedName, StringComparison.Ordinal))
                {
                    cachedRecord = cachedRecord with { HostName = sanitizedName };
                    DevelopmentProfile.Store(home, RemoteDaemonStore.HostIdentityFileName, cachedRecord);
                }
                return cachedRecord;
            }

            var existing = TryReadPublicLocked();
            var secret = secretFactory(PartitionName);
            if (existing is not null && secret.Available)
            {
                try
                {
                    var encoded = secret.Resolve();
                    try
                    {
                        var pkcs8 = Convert.FromBase64String(Encoding.ASCII.GetString(encoded));
                        using var key = ECDsa.Create();
                        key.ImportPkcs8PrivateKey(pkcs8, out _);
                        var spki = key.ExportSubjectPublicKeyInfo();
                        var hfp = RemoteDaemonPolicy.Sha256Hex(spki);
                        if (string.Equals(hfp, existing.Fingerprint, StringComparison.Ordinal))
                        {
                            cachedPkcs8 = pkcs8;
                            if (!string.Equals(existing.HostName, sanitizedName, StringComparison.Ordinal))
                            {
                                existing = existing with { HostName = sanitizedName };
                                DevelopmentProfile.Store(home, RemoteDaemonStore.HostIdentityFileName, existing);
                            }
                            cachedRecord = existing;
                            return existing;
                        }
                        CryptographicOperations.ZeroMemory(pkcs8);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(encoded);
                    }
                }
                catch (Exception ex) when (ex is DeskError or CryptographicException or FormatException)
                {
                    // Fall through to regenerate if key was lost or corrupted.
                }
            }

            return GenerateAndPersistLocked(sanitizedName, secret);
        }
    }

    /// <summary>Spec 5.2 compromised reset: replaces hostId and long-term P-256 identity keypair.</summary>
    public RemoteHostIdentityRecord RotateIdentity(string hostName)
    {
        lock (sync)
        {
            ClearCachedKeyLocked();
            var secret = secretFactory(PartitionName);
            return GenerateAndPersistLocked(RemoteDaemonConfigRecord.SanitizeHostName(hostName), secret);
        }
    }

    private RemoteHostIdentityRecord? TryReadPublicLocked()
    {
        var path = Path.Combine(home, RemoteDaemonStore.HostIdentityFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return DevelopmentProfile.Load<RemoteHostIdentityRecord>(home, RemoteDaemonStore.HostIdentityFileName, 64 * 1024);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private RemoteHostIdentityRecord GenerateAndPersistLocked(string hostName, IDeviceSecret secret)
    {
        if (!secret.Available)
            throw new HostError("SECRET_VAULT_UNAVAILABLE", 503, "主机安全密钥存储不可用。");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pkcs8 = key.ExportPkcs8PrivateKey();
        var spki = key.ExportSubjectPublicKeyInfo();
        var spkiB64 = Convert.ToBase64String(spki);
        var hfp = RemoteDaemonPolicy.Sha256Hex(spki);
        var hostId = "host-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        var encodedBytes = Encoding.ASCII.GetBytes(Convert.ToBase64String(pkcs8));
        try
        {
            secret.Save(encodedBytes);
        }
        catch (DeskError)
        {
            CryptographicOperations.ZeroMemory(pkcs8);
            throw new HostError("SECRET_VAULT_UNAVAILABLE", 503, "无法保存主机长期身份私钥。");
        }

        var record = new RemoteHostIdentityRecord(hostId, hostName, spkiB64, hfp, clock.GetUtcNow());
        DevelopmentProfile.Store(home, RemoteDaemonStore.HostIdentityFileName, record);
        ClearCachedKeyLocked();
        cachedPkcs8 = pkcs8;
        cachedRecord = record;
        return record;
    }

    public byte[] Sign(ReadOnlySpan<byte> transcript)
    {
        lock (sync)
        {
            if (cachedPkcs8 is null)
                EnsureIdentity(cachedRecord?.HostName ?? RemoteDaemonConfigRecord.Default.HostName);
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(cachedPkcs8!, out _);
            return key.SignData(transcript, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
    }

    public string SignBase64(ReadOnlySpan<byte> transcript) => Convert.ToBase64String(Sign(transcript));

    /// <summary>Verify IEEE P1363 ECDSA P-256 SHA-256 signature against SPKI base64 public key.</summary>
    public static bool VerifySignature(string spkiBase64, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (string.IsNullOrWhiteSpace(spkiBase64) || signature.Length != 64) return false;
        try
        {
            var spki = Convert.FromBase64String(spkiBase64);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out var bytesRead);
            if (bytesRead != spki.Length || key.KeySize != 256) return false;
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// R-105 / Spec 2.2: Self-signed ECDSA P-256 certificate bound to hostIdentityKey,
    /// containing SAN entries for all advertised/loopback hosts, serverAuth EKU, and &lt;= 825-day validity (365 days).
    /// </summary>
    public X509Certificate2 CreateSelfSignedCertificate(IEnumerable<string> sanHosts)
    {
        lock (sync)
        {
            var rec = EnsureIdentity(cachedRecord?.HostName ?? RemoteDaemonConfigRecord.Default.HostName);
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(cachedPkcs8!, out _);

            var req = new CertificateRequest(
                $"CN=Longe Remote Daemon ({rec.HostId})",
                key,
                HashAlgorithmName.SHA256);

            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1", "Server Authentication")], true));

            var san = new SubjectAlternativeNameBuilder();
            var addedIps = new HashSet<IPAddress>();
            var addedDns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddHost(string raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                var h = raw.Trim();
                if (h.StartsWith('[') && h.EndsWith(']')) h = h[1..^1];
                if (IPAddress.TryParse(h, out var ip))
                {
                    if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return;
                    if (addedIps.Add(ip)) san.AddIpAddress(ip);
                }
                else if (h is not ("0.0.0.0" or "::" or "*") && Uri.CheckHostName(h) == UriHostNameType.Dns)
                {
                    if (addedDns.Add(h)) san.AddDnsName(h);
                }
            }

            AddHost("127.0.0.1");
            AddHost("::1");
            AddHost("localhost");
            foreach (var h in sanHosts) AddHost(h);
            req.CertificateExtensions.Add(san.Build());

            var now = clock.GetUtcNow();
            // Strictly <= 825 days (macOS/iOS Apple TLS requirement); use 365 days.
            using var ephemeralCert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(365));
            var pfx = ephemeralCert.Export(X509ContentType.Pfx);
            try
            {
                return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }
    }

    private void ClearCachedKeyLocked()
    {
        if (cachedPkcs8 is not null)
        {
            CryptographicOperations.ZeroMemory(cachedPkcs8);
            cachedPkcs8 = null;
        }
    }

    public void Dispose()
    {
        lock (sync) ClearCachedKeyLocked();
    }

    private sealed class UnavailableDeviceSecret : IDeviceSecret
    {
        public bool Available => false;
        public void Save(byte[] value) { CryptographicOperations.ZeroMemory(value); throw new DeskError("NO_KEYCHAIN"); }
        public byte[] Resolve() => throw new DeskError("NO_KEYCHAIN");
        public void Clear() { }
    }

    internal sealed class InMemoryDeviceSecretStore
    {
        private readonly Lock sync = new();
        private readonly Dictionary<string, byte[]> items = new(StringComparer.Ordinal);

        public IDeviceSecret Open(string partition) => new Entry(this, partition);

        private sealed class Entry(InMemoryDeviceSecretStore owner, string partition) : IDeviceSecret
        {
            public bool Available => true;
            public bool IsPresent()
            {
                lock (owner.sync) return owner.items.ContainsKey(partition);
            }
            public void Save(byte[] value)
            {
                try
                {
                    DeviceKeychain.Check(value, MaxKeyBytes);
                    lock (owner.sync)
                    {
                        if (owner.items.TryGetValue(partition, out var prev))
                            CryptographicOperations.ZeroMemory(prev);
                        owner.items[partition] = [.. value];
                    }
                }
                finally { CryptographicOperations.ZeroMemory(value); }
            }
            public byte[] Resolve()
            {
                lock (owner.sync)
                {
                    if (!owner.items.TryGetValue(partition, out var bytes))
                        throw new DeskError("NO_CREDENTIAL");
                    return [.. bytes];
                }
            }
            public void Clear()
            {
                lock (owner.sync)
                {
                    if (owner.items.Remove(partition, out var prev))
                        CryptographicOperations.ZeroMemory(prev);
                }
            }
        }
    }
}
