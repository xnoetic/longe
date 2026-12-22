using System.Collections.Concurrent;
using System.Security.Cryptography;
using Longe.Agent.Core.Ports;
using Longe.Worker.ControlPlane;
using Longe.Worker.Storage;

namespace Longe.Worker.Secrets;

// F-3, D-88, R-8 §1, R-9, S-9, A-10, A-13a.
// Envelope-encrypted blind secret vault (AES-256-GCM DEK wrapped by AES-256-GCM KEK) with
// (TenantId, AccountId, Slot) AAD isolation, write-only blind execution (zero plaintext echo),
// production guard forbidding environment-variable KEK fallback, and instant cancellation on rotation.

public sealed class WorkerKeyEncryptionOptions
{
    public bool IsProduction { get; set; }
    public string? MountedKeyFilePath { get; set; }
    public string? EnvFallbackVariableName { get; set; }
    public byte[]? TestMasterKey { get; set; }
}

public interface IKekProvider
{
    string KeyId { get; }
    byte[] GetMasterKey();
}

/// <summary>
/// R-8 §1: Reads a 32-byte AES-256 KEK from a restricted mounted key file (raw 32 bytes, 64-char hex, or Base64).
/// </summary>
public sealed class MountedKeyFileKekProvider : IKekProvider
{
    private readonly string keyFilePath;

    public MountedKeyFileKekProvider(string keyFilePath, string? keyId = null)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath))
            throw new AgentCoreException("KEK_FILE_REQUIRED", "挂载主密钥文件路径不能为空（R-8）。");

        this.keyFilePath = keyFilePath;
        KeyId = string.IsNullOrWhiteSpace(keyId) ? $"mounted-file:{Path.GetFileName(keyFilePath)}" : keyId;
        // Validate eagerly at startup so misconfiguration fails fast.
        var key = ReadAndParseKey(keyFilePath);
        CryptographicOperations.ZeroMemory(key);
    }

    public string KeyId { get; }

    public byte[] GetMasterKey() => ReadAndParseKey(keyFilePath);

    internal static byte[] ReadAndParseKey(string filePath)
    {
        if (!File.Exists(filePath))
            throw new AgentCoreException("KEK_FILE_NOT_FOUND", $"主密钥挂载文件不存在：{Path.GetFileName(filePath)}。");

        var raw = File.ReadAllBytes(filePath);
        if (raw.Length == 32)
            return raw;

        var text = CoreDigest.Utf8.GetString(raw).Trim();
        CryptographicOperations.ZeroMemory(raw);
        return ParseEncodedKey(text, "KEK_INVALID_KEY_FILE");
    }

    internal static byte[] ParseEncodedKey(string encoded, string errorCode)
    {
        if (string.IsNullOrWhiteSpace(encoded))
            throw new AgentCoreException(errorCode, "主密钥内容为空（需 32 字节 AES-256 密钥）。");

        if (encoded.Length == 64 && IsHex(encoded))
            return Convert.FromHexString(encoded);

        try
        {
            var decoded = Convert.FromBase64String(encoded);
            if (decoded.Length == 32)
                return decoded;
            CryptographicOperations.ZeroMemory(decoded);
        }
        catch (FormatException)
        {
            // Fall through to invalid length error.
        }

        throw new AgentCoreException(errorCode, "主密钥格式非法（需 32 字节原始密钥、64 位十六进制或 Base64 编码的 32 字节密钥）。");
    }

    private static bool IsHex(string s)
    {
        foreach (var ch in s)
        {
            var ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
            if (!ok) return false;
        }
        return true;
    }
}

/// <summary>
/// R-8 §1: KMS/HSM abstraction for local zero-container verification and deterministic tests.
/// </summary>
public sealed class InMemoryKmsKekProvider : IKekProvider
{
    private readonly byte[] masterKey;

    public InMemoryKmsKekProvider(byte[]? masterKey = null, string keyId = "kms-inmemory-v1")
    {
        if (masterKey is null)
        {
            this.masterKey = RandomNumberGenerator.GetBytes(32);
        }
        else
        {
            if (masterKey.Length != 32)
                throw new AgentCoreException("KEK_INVALID_LENGTH", "AES-256 KEK 必须为 32 字节。");
            this.masterKey = [..masterKey];
        }

        KeyId = string.IsNullOrWhiteSpace(keyId) ? "kms-inmemory-v1" : keyId;
    }

    public string KeyId { get; }

    public byte[] GetMasterKey() => [..masterKey];
}

public static class WorkerKekProviderFactory
{
    public const string DefaultEnvVariableName = "LONGE_WORKER_KEK";

    /// <summary>
    /// R-8 §1: Resolves an <see cref="IKekProvider"/> from options.
    /// Production mode STRICTLY FORBIDS environment-variable KEK fallback or ad-hoc plaintext config!
    /// </summary>
    public static IKekProvider ResolveFromOptions(
        WorkerKeyEncryptionOptions options,
        Func<string, string?>? envReader = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        envReader ??= Environment.GetEnvironmentVariable;

        var envName = string.IsNullOrWhiteSpace(options.EnvFallbackVariableName)
            ? DefaultEnvVariableName
            : options.EnvFallbackVariableName;

        if (options.IsProduction)
        {
            // R-8 §1 / A-10: Production mode FORBIDS environment-variable KEK fallback.
            if (!string.IsNullOrWhiteSpace(options.EnvFallbackVariableName) ||
                !string.IsNullOrWhiteSpace(envReader(envName)))
            {
                throw new AgentCoreException(
                    "PRODUCTION_ENV_KEK_FORBIDDEN",
                    "生产模式禁止使用环境变量回退主密钥（KEK），请配置 KMS/HSM 或受限挂载密钥文件（R-8）。");
            }

            if (!string.IsNullOrWhiteSpace(options.MountedKeyFilePath))
                return new MountedKeyFileKekProvider(options.MountedKeyFilePath);

            throw new AgentCoreException(
                "PRODUCTION_ENV_KEK_FORBIDDEN",
                "生产模式必须配置受限挂载密钥文件或外部 KMS/HSM 提供者，禁止回退环境变量或内存密钥（R-8）。");
        }

        if (!string.IsNullOrWhiteSpace(options.MountedKeyFilePath))
            return new MountedKeyFileKekProvider(options.MountedKeyFilePath);

        if (options.TestMasterKey is not null)
            return new InMemoryKmsKekProvider(options.TestMasterKey, "kms-test-key");

        var envVal = envReader(envName);
        if (!string.IsNullOrWhiteSpace(envVal))
        {
            var parsed = MountedKeyFileKekProvider.ParseEncodedKey(envVal.Trim(), "KEK_INVALID_ENV");
            try
            {
                return new InMemoryKmsKekProvider(parsed, $"dev-env:{envName}");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(parsed);
            }
        }

        return new InMemoryKmsKekProvider(null, "kms-local-ephemeral");
    }
}

/// <summary>
/// Port 2 (<see cref="ISecretVaultPort"/>) implementation using AES-256-GCM envelope encryption
/// persisted in SQLite `secrets` table, with strict (TenantId, AccountId, Slot) AAD binding,
/// write-only blind usage, and immediate cancellation of active calls upon key rotation (R-8, R-9, A-10).
/// </summary>
public sealed class EnvelopeSecretVault(
    IWorkerStore store,
    IKekProvider kekProvider,
    WorkerActiveCallRegistry activeCalls,
    TimeProvider? timeProvider = null) : ISecretVaultPort
{
    public const string TenantSystemAccountId = "_tenant";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int DekSize = 32;

    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IKekProvider kekProvider = kekProvider ?? throw new ArgumentNullException(nameof(kekProvider));
    private readonly WorkerActiveCallRegistry activeCalls = activeCalls ?? throw new ArgumentNullException(nameof(activeCalls));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, CancellationTokenSource>> activeSlotLeases = new(StringComparer.Ordinal);

    public async Task SetSecretAsync(SecretScope scope, ReadOnlyMemory<byte> secretUtf8, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        if (secretUtf8.IsEmpty)
            throw new AgentCoreException("EMPTY_SECRET", "凭据内容不能为空。");

        var aad = scope.BuildAadBytes();
        var dek = RandomNumberGenerator.GetBytes(DekSize);
        var kek = kekProvider.GetMasterKey();
        var dekNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var dekTag = new byte[TagSize];
        var wrappedDek = new byte[DekSize];

        var payloadNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var payloadTag = new byte[TagSize];
        var ciphertext = new byte[secretUtf8.Length];

        try
        {
            using (var kekGcm = new AesGcm(kek, TagSize))
                kekGcm.Encrypt(dekNonce, dek, wrappedDek, dekTag, aad);

            using (var dekGcm = new AesGcm(dek, TagSize))
                dekGcm.Encrypt(payloadNonce, secretUtf8.Span, ciphertext, payloadTag, aad);

            var record = new EncryptedSecretRecord(
                TenantId: scope.TenantId,
                AccountId: scope.AccountId,
                Slot: scope.Slot,
                WrappedDek: wrappedDek,
                DekNonce: dekNonce,
                DekTag: dekTag,
                Ciphertext: ciphertext,
                PayloadNonce: payloadNonce,
                PayloadTag: payloadTag,
                UpdatedAtUtc: clock.GetUtcNow());

            await store.UpsertEncryptedSecretAsync(record, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>
    /// R-8 §1, R-4 §2, A-10: Rotates the secret in place and IMMEDIATELY cancels every active request
    /// bound to the rotated slot.
    /// </summary>
    public async Task<int> RotateSecretAsync(
        SecretScope scope,
        ReadOnlyMemory<byte> newSecretUtf8,
        CancellationToken ct = default)
    {
        await SetSecretAsync(scope, newSecretUtf8, ct).ConfigureAwait(false);
        var cancelledLeases = CancelActiveLeases(ScopeKey(scope));
        var cancelledCalls = activeCalls.CancelBySecretSlot(scope.TenantId, scope.AccountId, scope.Slot, "SECRET_ROTATED");
        return cancelledLeases + cancelledCalls;
    }

    public async Task DeleteSecretAsync(SecretScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        await store.DeleteEncryptedSecretAsync(scope.TenantId, scope.AccountId, scope.Slot, ct).ConfigureAwait(false);
        CancelActiveLeases(ScopeKey(scope));
        activeCalls.CancelBySecretSlot(scope.TenantId, scope.AccountId, scope.Slot, "SECRET_DELETED");
    }

    public async Task DeleteScopeAsync(string tenantId, string accountId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(accountId))
            return;

        await store.DeleteEncryptedSecretsForScopeAsync(tenantId, accountId, ct).ConfigureAwait(false);
        var prefix = $"{tenantId}\0{accountId}\0";
        foreach (var key in activeSlotLeases.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
                CancelActiveLeases(key);
        }
        activeCalls.CancelByAccount(tenantId, accountId, "ACCOUNT_SECRETS_DESTROYED");
    }

    public Task<bool> HasSecretAsync(SecretScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        return store.HasEncryptedSecretAsync(scope.TenantId, scope.AccountId, scope.Slot, ct);
    }

    /// <summary>
    /// R-8 §1: Blindly decrypts the secret for the duration of <paramref name="blindAction"/>,
    /// verifies (TenantId, AccountId, Slot) AAD, cancels immediately if rotated mid-flight,
    /// zeroes buffers in finally, and redacts secret plaintext from any thrown exception.
    /// </summary>
    public Task<T> UseSecretAsync<T>(
        SecretScope scope,
        Func<string, Task<T>> blindAction,
        CancellationToken ct = default) =>
        UseSecretWithCancellationAsync(scope, (secret, _) => blindAction(secret), ct);

    public async Task<T> UseSecretWithCancellationAsync<T>(
        SecretScope scope,
        Func<string, CancellationToken, Task<T>> blindAction,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(blindAction);
        scope.Validate();

        var record = await store.GetEncryptedSecretAsync(scope.TenantId, scope.AccountId, scope.Slot, ct).ConfigureAwait(false)
            ?? throw new AgentCoreException("SECRET_NOT_FOUND", $"凭据槽位 {scope.Slot} 未配置（R-8）。");

        var aad = scope.BuildAadBytes();
        var kek = kekProvider.GetMasterKey();
        var dek = new byte[record.WrappedDek.Length];
        var plaintextBytes = new byte[record.Ciphertext.Length];
        string? secretString = null;

        var scopeKey = ScopeKey(scope);
        var leaseId = Guid.NewGuid().ToString("N");
        var leaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bucket = activeSlotLeases.GetOrAdd(scopeKey, _ => new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal));
        bucket[leaseId] = leaseCts;

        try
        {
            try
            {
                using (var kekGcm = new AesGcm(kek, TagSize))
                    kekGcm.Decrypt(record.DekNonce, record.WrappedDek, record.DekTag, dek, aad);

                using (var dekGcm = new AesGcm(dek, TagSize))
                    dekGcm.Decrypt(record.PayloadNonce, record.Ciphertext, record.PayloadTag, plaintextBytes, aad);
            }
            catch (CryptographicException)
            {
                throw new AgentCoreException(
                    "SECRET_AAD_MISMATCH",
                    "凭据密文完整性或 (TenantId, AccountId, Slot) AAD 校验失败，已拒绝解密（R-8）。");
            }

            secretString = CoreDigest.Utf8.GetString(plaintextBytes);
            return await blindAction(secretString, leaseCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (secretString is not null && ex.Message.Contains(secretString, StringComparison.Ordinal))
        {
            // R-8 §1 / A-10: Never echo raw secret material in exception messages!
            var redacted = ex.Message.Replace(secretString, "[REDACTED_SECRET]", StringComparison.Ordinal);
            if (ex is AgentCoreException ace)
                throw new AgentCoreException(ace.Code, redacted);
            throw new InvalidOperationException(redacted);
        }
        finally
        {
            bucket.TryRemove(leaseId, out _);
            leaseCts.Dispose();
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    private int CancelActiveLeases(string scopeKey)
    {
        if (!activeSlotLeases.TryGetValue(scopeKey, out var bucket))
            return 0;

        var count = 0;
        foreach (var kv in bucket)
        {
            try
            {
                kv.Value.Cancel();
                count++;
            }
            catch (ObjectDisposedException)
            {
                // Completed concurrently.
            }
        }
        return count;
    }

    private static string ScopeKey(SecretScope scope) => $"{scope.TenantId}\0{scope.AccountId}\0{scope.Slot}";
}
