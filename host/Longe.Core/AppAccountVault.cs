using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

/// <summary>R-84. Single 4,096-byte secret storage slot abstraction backed by <c>DeviceKeychain</c>
/// on macOS and <c>LinuxSecretService</c> on Linux. The 4,096-byte per-entry cap is NEVER relaxed.</summary>
public interface IAccountSecretEntry
{
    bool Available { get; }
    int MaxBytes => ChunkedAccountSecretStore.PlatformEntryMaxBytes;
    void Save(byte[] value);
    byte[]? TryResolve();
    void Clear();
}

/// <summary>In-memory <see cref="IAccountSecretEntry"/> for unit tests and opt-in dev test harnesses.
/// Strictly enforces the exact same 4,096-byte ceiling and printable ASCII (33..126) rules as <c>DeviceKeychain</c>.</summary>
public sealed class InMemoryAccountSecretVault
{
    private readonly ConcurrentDictionary<string, byte[]> entries = new(StringComparer.Ordinal);
    public bool Available { get; set; } = true;

    public int EntryCount => entries.Count;
    public IReadOnlyCollection<string> Keys => entries.Keys.ToArray();
    public int MaxStoredEntryLength => entries.Values.Select(v => v.Length).DefaultIfEmpty(0).Max();

    public IAccountSecretEntry Open(string partition)
    {
        if (partition.Length != 64 || !partition.All(char.IsAsciiHexDigitLower))
            throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
        return new Slot(this, partition);
    }

    private sealed class Slot(InMemoryAccountSecretVault owner, string partition) : IAccountSecretEntry
    {
        public bool Available => owner.Available;
        public int MaxBytes => ChunkedAccountSecretStore.PlatformEntryMaxBytes;

        public void Save(byte[] value)
        {
            try
            {
                if (!Available) throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
                if (value.Length < 1 || value.Length > MaxBytes || value.Any(b => b is < 33 or > 126))
                    throw new HostError("BAD_INPUT", 400);
                owner.entries[partition] = value.ToArray();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(value);
            }
        }

        public byte[]? TryResolve()
        {
            if (!Available) throw new HostError("ACCOUNT_VAULT_UNAVAILABLE", 503);
            return owner.entries.TryGetValue(partition, out var data) ? data.ToArray() : null;
        }

        public void Clear()
        {
            if (!Available) return;
            if (owner.entries.TryRemove(partition, out var old))
                CryptographicOperations.ZeroMemory(old);
        }
    }
}

/// <summary>R-84, D-119. Stores master refresh tokens keyed strictly by <c>(profile, issuer, clientId)</c>
/// across platform <see cref="IAccountSecretEntry"/> slots without ever relaxing the 4,096-byte entry limit.
/// Short tokens occupy strictly 1 entry; oversized tokens split deterministically across chunked entries.</summary>
public sealed class ChunkedAccountSecretStore(Func<string, IAccountSecretEntry> entryFactory)
{
    public const int PlatformEntryMaxBytes = 4096;
    public const int MaxTotalTokenBytes = 64 * 1024;
    private const int ChunkCharLimit = 3800; // safely below 4,096 bytes; strictly ASCII 33..126
    private const int MaxChunks = 32;

    private readonly Lock gate = new();

    public bool IsAvailable()
    {
        try { return entryFactory(PartitionKey(new AccountTriple("probe", "https://probe.invalid", "probe"))).Available; }
        catch { return false; }
    }

    /// <summary>D-119. Deterministic 64-hex key for a credential in <c>(profile, issuer, clientId)</c>
    /// (satisfies <c>LinuxSecretService</c>'s 64 lowercase hex partition requirement).</summary>
    public static string PartitionKey(AccountTriple triple) =>
        VerifiedPackage.Hash(Encoding.UTF8.GetBytes($"{triple.Profile}\0{triple.Issuer}\0{triple.ClientId}" +
            (triple.CredentialId is { } id ? "\0" + id : "")));

    private static string ChunkPartitionKey(string basePartition, int index) =>
        VerifiedPackage.Hash(Encoding.UTF8.GetBytes($"{basePartition}:chunk:{index}"));

    private static string ToBase64Url(byte[] raw) =>
        Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod == 2) padded += "==";
        else if (mod == 3) padded += "=";
        else if (mod == 1) throw new FormatException("Invalid base64url length.");
        return Convert.FromBase64String(padded);
    }

    public void Save(AccountTriple triple, string refreshToken)
    {
        if (string.IsNullOrEmpty(refreshToken)) throw new HostError("BAD_INPUT", 400);
        var rawBytes = Encoding.UTF8.GetBytes(refreshToken);
        if (rawBytes.Length > MaxTotalTokenBytes)
        {
            CryptographicOperations.ZeroMemory(rawBytes);
            throw new HostError("BAD_INPUT", 400);
        }

        lock (gate)
        {
            var basePart = PartitionKey(triple);
            var previousChunks = ReadChunkCountLocked(basePart);
            var encoded = ToBase64Url(rawBytes);
            var digest = VerifiedPackage.Hash(rawBytes);
            CryptographicOperations.ZeroMemory(rawBytes);

            var singlePayload = "v1:1:" + encoded;
            if (singlePayload.Length <= PlatformEntryMaxBytes)
            {
                entryFactory(basePart).Save(Encoding.ASCII.GetBytes(singlePayload));
                // Clean up any stale chunks from a previously oversized token.
                for (var i = 0; i < previousChunks; i++)
                    entryFactory(ChunkPartitionKey(basePart, i)).Clear();
                return;
            }

            var chunkCount = (encoded.Length + ChunkCharLimit - 1) / ChunkCharLimit;
            if (chunkCount > MaxChunks) throw new HostError("BAD_INPUT", 400);

            for (var i = 0; i < chunkCount; i++)
            {
                var start = i * ChunkCharLimit;
                var len = Math.Min(ChunkCharLimit, encoded.Length - start);
                var slice = encoded.Substring(start, len);
                entryFactory(ChunkPartitionKey(basePart, i)).Save(Encoding.ASCII.GetBytes(slice));
            }
            var header = $"v1:c:{chunkCount}:{digest}";
            entryFactory(basePart).Save(Encoding.ASCII.GetBytes(header));

            for (var i = chunkCount; i < previousChunks; i++)
                entryFactory(ChunkPartitionKey(basePart, i)).Clear();
        }
    }

    public bool TryResolve(AccountTriple triple, out string refreshToken)
    {
        refreshToken = "";
        lock (gate)
        {
            var basePart = PartitionKey(triple);
            byte[]? headerBytes;
            try { headerBytes = entryFactory(basePart).TryResolve(); }
            catch (HostError) { throw; }
            catch { return false; }

            if (headerBytes is null || headerBytes.Length == 0) return false;
            string header;
            try { header = Encoding.ASCII.GetString(headerBytes); }
            finally { CryptographicOperations.ZeroMemory(headerBytes); }

            if (header.StartsWith("v1:1:", StringComparison.Ordinal))
            {
                try
                {
                    var raw = FromBase64Url(header[5..]);
                    try { refreshToken = Encoding.UTF8.GetString(raw); return !string.IsNullOrEmpty(refreshToken); }
                    finally { CryptographicOperations.ZeroMemory(raw); }
                }
                catch { return false; }
            }

            if (header.StartsWith("v1:c:", StringComparison.Ordinal))
            {
                var parts = header.Split(':');
                if (parts.Length != 4 ||
                    !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                    count is < 1 or > MaxChunks || parts[3].Length != 64)
                    return false;

                var sb = new StringBuilder(count * ChunkCharLimit);
                for (var i = 0; i < count; i++)
                {
                    var chunkBytes = entryFactory(ChunkPartitionKey(basePart, i)).TryResolve();
                    if (chunkBytes is null || chunkBytes.Length == 0) return false;
                    try { sb.Append(Encoding.ASCII.GetString(chunkBytes)); }
                    finally { CryptographicOperations.ZeroMemory(chunkBytes); }
                }
                try
                {
                    var raw = FromBase64Url(sb.ToString());
                    try
                    {
                        if (!string.Equals(VerifiedPackage.Hash(raw), parts[3], StringComparison.Ordinal))
                            return false;
                        refreshToken = Encoding.UTF8.GetString(raw);
                        return !string.IsNullOrEmpty(refreshToken);
                    }
                    finally { CryptographicOperations.ZeroMemory(raw); }
                }
                catch { return false; }
            }

            return false;
        }
    }

    public void Clear(AccountTriple triple)
    {
        lock (gate)
        {
            var basePart = PartitionKey(triple);
            var previousChunks = ReadChunkCountLocked(basePart);
            for (var i = 0; i < previousChunks; i++)
            {
                try { entryFactory(ChunkPartitionKey(basePart, i)).Clear(); }
                catch { }
            }
            try { entryFactory(basePart).Clear(); }
            catch { }
        }
    }

    private int ReadChunkCountLocked(string basePart)
    {
        try
        {
            var existing = entryFactory(basePart).TryResolve();
            if (existing is null || existing.Length == 0) return 0;
            try
            {
                var text = Encoding.ASCII.GetString(existing);
                if (!text.StartsWith("v1:c:", StringComparison.Ordinal)) return 0;
                var parts = text.Split(':');
                return parts.Length == 4 &&
                    int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
                    n is >= 1 and <= MaxChunks
                    ? n : 0;
            }
            finally { CryptographicOperations.ZeroMemory(existing); }
        }
        catch { return 0; }
    }
}

/// <summary>Non-secret persisted metadata for one signed-in <c>(issuer, clientId)</c> master connection.
/// NEVER stores any refresh token or access token.</summary>
public sealed record PersistedAccountMaster(
    string Issuer,
    string ClientId,
    string? Subject,
    string? DisplayName,
    string[] ApprovedAudiences,
    string[] ApprovedScopes,
    string SignedInAt,
    string? CredentialId = null,
    bool Dormant = false)
{
    internal string LocalId => CredentialId ?? "legacy";
    internal bool InGroup(string issuer, string clientId) => Issuer == issuer && ClientId == clientId;
}

/// <summary>Non-secret persisted user consent binding one app slot to one <c>(issuer, clientId)</c> triple.
/// NEVER stores any refresh token or access token.</summary>
public sealed record PersistedAccountConsent(
    string AppKey,
    string AppIdentity,
    string AppKeyFingerprint,
    string SlotId,
    string Issuer,
    string ClientId,
    string DestinationId,
    string Audience,
    string[] Scopes,
    string[] Paths,
    string[] Methods,
    string GrantedAt,
    string? CredentialId = null);

/// <summary>On-disk non-secret account ledger stored in <c>app-accounts.json</c>. Strictly contains
/// metadata and consents only; refresh tokens live exclusively in <see cref="ChunkedAccountSecretStore"/>,
/// and short-lived access tokens live exclusively in Host process memory.</summary>
public sealed record AccountLedgerRecord(
    int Schema,
    long Revision,
    PersistedAccountMaster[] Masters,
    PersistedAccountConsent[] Consents)
{
    public const string File = "app-accounts.json";
    public static readonly AccountLedgerRecord Empty = new(1, 0, [], []);

    internal bool Valid() =>
        Schema == 1 && Revision >= 0 && Masters != null && Consents != null &&
        Masters.All(m => m != null && AppNetworkPolicy.IsValidOrigin(m.Issuer) &&
            AppAccountPolicy.IsValidClientId(m.ClientId) && m.ApprovedAudiences != null && m.ApprovedScopes != null &&
            (m.CredentialId == null || Guid.TryParseExact(m.CredentialId, "N", out _))) &&
        Masters.GroupBy(m => (m.Issuer, m.ClientId)).All(g => g.Count(m => !m.Dormant) <= 1 &&
            g.DistinctBy(m => m.LocalId).Count() == g.Count()) &&
        Consents.All(c => c != null && c.AppKey is { Length: 64 } && !string.IsNullOrEmpty(c.AppIdentity) &&
            c.AppKeyFingerprint is { Length: 64 } && AppNetworkPolicy.IsValidDestId(c.SlotId) &&
            AppNetworkPolicy.IsValidOrigin(c.Issuer) && AppAccountPolicy.IsValidClientId(c.ClientId) &&
            AppNetworkPolicy.IsValidDestId(c.DestinationId) && AppNetworkPolicy.IsValidOrigin(c.Audience) &&
            c.Scopes is { Length: > 0 } && c.Paths is { Length: > 0 } && c.Methods is { Length: > 0 });
}

internal static class AccountLedgerStore
{
    private const int MaxLedgerBytes = 2 * 1024 * 1024;

    internal static (bool Readable, AccountLedgerRecord Ledger) Read(string home)
    {
        try
        {
            if (!DevelopmentProfile.Stored(home, AccountLedgerRecord.File))
                return (true, AccountLedgerRecord.Empty);
            var loaded = DevelopmentProfile.Load<AccountLedgerRecord>(home, AccountLedgerRecord.File, MaxLedgerBytes);
            return loaded.Valid() ? (true, loaded) : (false, AccountLedgerRecord.Empty);
        }
        catch (Exception error) when (error is IOException or JsonException or
            UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return (false, AccountLedgerRecord.Empty);
        }
    }

    internal static void Write(string home, AccountLedgerRecord ledger, StorageHealth? storage = null)
    {
        if (!ledger.Valid()) throw new HostError("BAD_INPUT", 400);
        try { DevelopmentProfile.Store(home, AccountLedgerRecord.File, ledger); }
        catch (Exception error) when (storage?.Report(error, "applications") == true) { throw; }
    }
}
