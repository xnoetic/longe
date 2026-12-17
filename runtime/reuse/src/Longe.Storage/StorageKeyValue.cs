using System.Text.Json;

namespace Longe.Storage;

/// <summary>一个 backend 上的 KV facet：key → JSON value，带可选 CAS etag。</summary>
public interface IStorageKeyValue
{
    /// <summary>读取一个值；missing 返回 <see langword="null"/>。</summary>
    ValueTask<JsonElement?> GetAsync(string key, CancellationToken cancellation = default);

    /// <summary>写入一个值；<paramref name="expectedEtag"/> 非 null 时做 CAS，空串表示「必须不存在」。</summary>
    /// <returns>写入后的新 etag。</returns>
    ValueTask<string> PutAsync(string key, JsonElement value, string? expectedEtag = null, CancellationToken cancellation = default);

    /// <summary>删除一个值；返回是否确实删除。</summary>
    ValueTask<bool> DeleteAsync(string key, CancellationToken cancellation = default);

    /// <summary>列出全部 key（去掉 kv: 前缀）。</summary>
    ValueTask<IReadOnlyList<string>> ListKeysAsync(CancellationToken cancellation = default);
}

internal sealed class StorageKeyValue(StorageHub hub, string backendName, IStorageBackend backend) : IStorageKeyValue
{
    private const int KeyValueVersion = 1;

    private static string Prefixed(string key) => $"kv:{key}";

    public async ValueTask<JsonElement?> GetAsync(string key, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var envelope = await backend.ReadAsync(Prefixed(key), cancellation).ConfigureAwait(false);
        if (envelope is null)
        {
            return null;
        }

        if (envelope.Version != KeyValueVersion)
        {
            throw new StorageException(
                StorageErrorCodes.FormatMismatch,
                $"kv record '{key}' holds version {envelope.Version} but the facet requires {KeyValueVersion}");
        }

        return envelope.Payload;
    }

    public async ValueTask<string> PutAsync(
        string key,
        JsonElement value,
        string? expectedEtag = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var staged = new StorageEnvelope(KeyValueVersion, value, string.Empty);
        var expectation = expectedEtag is null ? null : new StorageExpectation(expectedEtag.Length == 0 ? null : expectedEtag);
        var stored = await backend.WriteAsync(Prefixed(key), staged, expectation, cancellation).ConfigureAwait(false);
        await hub.PublishChangeAsync(
            new StorageChange(backendName, Prefixed(key), null, StorageChangeKind.Put, KeyValueVersion))
            .ConfigureAwait(false);
        return stored.Etag;
    }

    public async ValueTask<bool> DeleteAsync(string key, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (await backend.ReadAsync(Prefixed(key), cancellation).ConfigureAwait(false) is null)
        {
            return false;
        }

        await backend.DeleteAsync(Prefixed(key), cancellation).ConfigureAwait(false);
        await hub.PublishChangeAsync(
            new StorageChange(backendName, Prefixed(key), null, StorageChangeKind.Delete, KeyValueVersion))
            .ConfigureAwait(false);
        return true;
    }

    public async ValueTask<IReadOnlyList<string>> ListKeysAsync(CancellationToken cancellation = default)
    {
        var keys = await backend.ListAsync(cancellation).ConfigureAwait(false);
        return keys
            .Where(key => key.StartsWith("kv:", StringComparison.Ordinal))
            .Select(key => key["kv:".Length..])
            .ToArray();
    }
}
