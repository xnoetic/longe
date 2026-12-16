using System.Text.Json;

namespace Longe.Storage;

/// <summary>
/// 一个 versioned domain form 视图：单一 CLR 类型、声明式 schema 版本与
/// 独占的写串行化。读取以介质为 authority，写入先 durable 再更新镜像并发出变更。
/// record-scoped kind 额外提供 per-record 键空间（<c>domain:{name}/{recordKey}</c>），
/// disposable domain 可声明 <see cref="InvalidRecordPolicy.QuarantineAndSkip"/>。
/// </summary>
public sealed class StorageDomain<T> : IAsyncDisposable
    where T : class
{
    private readonly StorageHub _hub;
    private readonly string _domainName;
    private readonly StorageDomainOptions<T> _options;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _mirrorGate = new();
    private T? _mirror;
    private string? _mirrorEtag;
    private bool _mirrorLoaded;
    private bool _disposed;

    /// <summary>构造 domain 视图（由 hub 内部创建）。</summary>
    public StorageDomain(StorageHub hub, string domainName, StorageDomainOptions<T> options)
    {
        _hub = hub;
        _domainName = domainName;
        _options = options;
    }

    private string Key => $"domain:{_domainName}";

    private string RecordKeyPrefix => $"domain:{_domainName}/";

    /// <summary>domain 名。</summary>
    public string Domain => _domainName;

    /// <summary>声明的 schema 版本。</summary>
    public int Version => _options.Version;

    /// <summary>domain 是否为 per-record 键空间（非 single-value）。</summary>
    public bool IsRecordScoped => _options.Kind != StorageDomainKind.SingleValue;

    /// <summary>domain 是否已终止（供宿主回收顺序的断言使用；不参与读取路径）。</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>读取 durable 值；missing 返回 <see langword="null"/>。缓存命中时复用已解码实例。</summary>
    /// <remarks>
    /// declared compatible 旧 version 用 current codec 读取；未声明的 old/new version
    /// 抛 <see cref="StorageErrorCodes.FormatMismatch"/>，介质原样保留、绝不 relabel。
    /// </remarks>
    public async ValueTask<T?> ReadAsync(CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireSingleValueScope();
        var backend = RequireBackend();
        var envelope = await backend.ReadAsync(Key, cancellation).ConfigureAwait(false);
        if (envelope is null)
        {
            lock (_mirrorGate)
            {
                _mirror = null;
                _mirrorEtag = null;
                _mirrorLoaded = true;
            }

            return null;
        }

        RequireAcceptedVersion(envelope.Version);
        lock (_mirrorGate)
        {
            if (_mirrorLoaded && string.Equals(_mirrorEtag, envelope.Etag, StringComparison.Ordinal) && _mirror is not null)
            {
                return _mirror;
            }
        }

        var value = Decode(envelope);
        lock (_mirrorGate)
        {
            _mirror = value;
            _mirrorEtag = envelope.Etag;
            _mirrorLoaded = true;
        }

        return value;
    }

    /// <summary>写入：先 durable，成功后更新内存镜像并顺序通知变更 listener（stamp current version）。</summary>
    public async ValueTask PutAsync(T value, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        ThrowIfDisposed();
        RequireSingleValueScope();
        var backend = RequireBackend();
        await _writeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var payload = _options.Serialize(value);
            var staged = new StorageEnvelope(_options.Version, payload, string.Empty);
            var stored = await backend.WriteAsync(Key, staged, expectation: null, cancellation).ConfigureAwait(false);
            lock (_mirrorGate)
            {
                _mirror = value;
                _mirrorEtag = stored.Etag;
                _mirrorLoaded = true;
            }
        }
        finally
        {
            _writeGate.Release();
        }

        // 变更通知在 gate 外派发，由 hub 的 publish gate 跨调用串行：通知顺序与
        // durable 提交顺序一致，listener 重入写也只是排队等下次 publish。
        await _hub.PublishChangeAsync(
            new StorageChange(_options.Backend, Key, _domainName, StorageChangeKind.Put, _options.Version))
            .ConfigureAwait(false);
    }

    /// <summary>删除 durable 记录与镜像；missing 是 no-op（仅当记录确实存在时发出 Delete 变更）。</summary>
    public async ValueTask DeleteAsync(CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireSingleValueScope();
        var backend = RequireBackend();
        var existed = false;
        await _writeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            existed = await backend.ReadAsync(Key, cancellation).ConfigureAwait(false) is not null;
            if (existed)
            {
                await backend.DeleteAsync(Key, cancellation).ConfigureAwait(false);
            }

            lock (_mirrorGate)
            {
                _mirror = null;
                _mirrorEtag = null;
                _mirrorLoaded = true;
            }
        }
        finally
        {
            _writeGate.Release();
        }

        if (existed)
        {
            await _hub.PublishChangeAsync(
                new StorageChange(_options.Backend, Key, _domainName, StorageChangeKind.Delete, _options.Version))
                .ConfigureAwait(false);
        }
    }

    /// <summary>列出 record-scoped domain 的全部 record key（ordinal 排序，去掉 domain 前缀）。</summary>
    public async ValueTask<IReadOnlyList<string>> ListRecordKeysAsync(CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireRecordScope();
        var backend = RequireBackend();
        var prefix = RecordKeyPrefix;
        var keys = await backend.ListAsync(cancellation).ConfigureAwait(false);
        return keys
            .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => key[prefix.Length..])
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// 列出 record key 以 <paramref name="recordKeyPrefix"/> 开头（ordinal）的 record（ordinal 排序，
    /// 去掉 domain 前缀）；结果与 <see cref="ListRecordKeysAsync"/> 再做前缀过滤完全一致。backend
    /// 实现 <see cref="IStoragePrefixListing"/> 时只扫描前缀区间，否则回退到全列表过滤。
    /// </summary>
    public async ValueTask<IReadOnlyList<string>> ListRecordKeysByPrefixAsync(
        string recordKeyPrefix,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireRecordScope();
        ValidateRecordKey(recordKeyPrefix);
        var backend = RequireBackend();
        var prefix = RecordKeyPrefix + recordKeyPrefix;
        var keys = backend is IStoragePrefixListing listing
            ? await listing.ListByPrefixAsync(prefix, cancellation).ConfigureAwait(false)
            : await backend.ListAsync(cancellation).ConfigureAwait(false);
        return keys
            .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => key[RecordKeyPrefix.Length..])
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// 读取一条 record；missing 返回 <see langword="null"/>。declared compatible 旧 version
    /// 用 current codec 读取；未声明 version 抛 <see cref="StorageErrorCodes.FormatMismatch"/>；
    /// payload 无法通过 current codec 时按 domain 的 invalid-record policy 处置：
    /// 默认 fail loud，<see cref="InvalidRecordPolicy.QuarantineAndSkip"/> 在 quarantine
    /// 成功后按 missing 返回。
    /// </summary>
    public async ValueTask<T?> ReadRecordAsync(string recordKey, CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireRecordScope();
        ValidateRecordKey(recordKey);
        var backend = RequireBackend();
        var result = await ReadRecordCoreAsync(backend, RecordKeyFor(recordKey), recordKey, cancellation)
            .ConfigureAwait(false);
        return result?.Value;
    }

    /// <summary>
    /// 读取一条 record 的 typed 视图（值 + 后端 Etag + 介质 schema version）；missing 返回
    /// <see langword="null"/>。返回的 Etag/Version 是构造下一次
    /// <see cref="PutRecordAsync(string, T, StorageExpectation?, CancellationToken)"/> expectation
    /// 的权威基础；decode 与 invalid-record policy 与 <see cref="ReadRecordAsync"/> 完全一致。
    /// </summary>
    public async ValueTask<TypedStorageRecord<T>?> ReadTypedRecordAsync(
        string recordKey,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireRecordScope();
        ValidateRecordKey(recordKey);
        var backend = RequireBackend();
        var result = await ReadRecordCoreAsync(backend, RecordKeyFor(recordKey), recordKey, cancellation)
            .ConfigureAwait(false);
        return result is null
            ? null
            : new TypedStorageRecord<T>(recordKey, result.Value.Value, result.Value.Etag, result.Value.Version);
    }

    /// <summary>
    /// 与 <see cref="ReadTypedRecordAsync"/> 相同的权威读取（backend 的 owner-only、路径、完整性与 schema
    /// version 校验每次照常执行），仅当本次读到的 etag、version 与 payload 原文都与
    /// <paramref name="previous"/> 逐字节相同时复用其已解码值、跳过 codec 与 decoded 校验；否则完整解码。
    /// codec 与 <see cref="StorageDomainOptions{T}.ValidateDecoded"/> 对同一 payload 是确定性的，复用结果与重新解码相同。
    /// </summary>
    public async ValueTask<DecodedStorageRecord<T>?> ReadDecodedRecordAsync(
        string recordKey,
        DecodedStorageRecord<T>? previous,
        CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireRecordScope();
        ValidateRecordKey(recordKey);
        var backend = RequireBackend();
        var key = RecordKeyFor(recordKey);
        var envelope = await backend.ReadAsync(key, cancellation).ConfigureAwait(false);
        if (envelope is null)
        {
            return null;
        }

        RequireAcceptedVersion(envelope.Version);
        var payload = envelope.Payload.GetRawText();
        if (previous is not null
            && string.Equals(previous.Record.RecordKey, recordKey, StringComparison.Ordinal)
            && previous.Record.Version == envelope.Version
            && string.Equals(previous.Record.Etag, envelope.Etag, StringComparison.Ordinal)
            && string.Equals(previous.Payload, payload, StringComparison.Ordinal))
        {
            return previous;
        }

        var result = await DecodeOrQuarantineAsync(backend, key, recordKey, envelope, cancellation)
            .ConfigureAwait(false);
        return result is null
            ? null
            : new DecodedStorageRecord<T>(
                new TypedStorageRecord<T>(recordKey, result.Value.Value, result.Value.Etag, result.Value.Version),
                payload);
    }

    /// <summary>写入一条 record（stamp current version）；durable 成功后发出变更通知。</summary>
    public async ValueTask PutRecordAsync(string recordKey, T value, CancellationToken cancellation = default)
        => _ = await PutRecordAsync(recordKey, value, expectation: null, cancellation).ConfigureAwait(false);

    /// <summary>
    /// 以显式 <see cref="StorageExpectation"/> 写入一条 record（stamp current version）：底层
    /// CAS 语义原样透传——<see cref="StorageExpectation.Etag"/> 为 <see langword="null"/> 的
    /// expectation 是 create-only，命中既有 Etag 的 expectation 是 compare-and-swap；
    /// 冲突严格抛 <see cref="StorageException"/>（<see cref="StorageErrorCodes.Conflict"/>）。
    /// durable 成功后发出变更通知并返回带新 Etag 的 typed 视图。
    /// </summary>
    /// <param name="recordKey">domain 内的 record key。</param>
    /// <param name="value">要写入的记录值。</param>
    /// <param name="expectation">乐观并发期望；<see langword="null"/> 表示无条件写入（与旧签名等价）。</param>
    /// <param name="cancellation">协作取消。</param>
    public async ValueTask<TypedStorageRecord<T>> PutRecordAsync(
        string recordKey,
        T value,
        StorageExpectation? expectation,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        ThrowIfDisposed();
        RequireRecordScope();
        ValidateRecordKey(recordKey);
        var backend = RequireBackend();
        var key = RecordKeyFor(recordKey);
        StorageEnvelope stored;
        await _writeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var payload = _options.Serialize(value);
            var staged = new StorageEnvelope(_options.Version, payload, string.Empty);
            stored = await backend.WriteAsync(key, staged, expectation, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        await _hub.PublishChangeAsync(
            new StorageChange(_options.Backend, key, _domainName, StorageChangeKind.Put, _options.Version))
            .ConfigureAwait(false);
        return new TypedStorageRecord<T>(recordKey, value, stored.Etag, _options.Version);
    }

    /// <summary>删除一条 record；missing 是 no-op（仅当记录确实存在时发出 Delete 变更）。</summary>
    public async ValueTask DeleteRecordAsync(string recordKey, CancellationToken cancellation = default)
    {
        ThrowIfDisposed();
        RequireRecordScope();
        ValidateRecordKey(recordKey);
        var backend = RequireBackend();
        var key = RecordKeyFor(recordKey);
        var existed = false;
        await _writeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            existed = await backend.ReadAsync(key, cancellation).ConfigureAwait(false) is not null;
            if (existed)
            {
                await backend.DeleteAsync(key, cancellation).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeGate.Release();
        }

        if (existed)
        {
            await _hub.PublishChangeAsync(
                new StorageChange(_options.Backend, key, _domainName, StorageChangeKind.Delete, _options.Version))
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hub.ForgetDomain(_domainName, this);
        await _writeGate.WaitAsync().ConfigureAwait(false);
        _writeGate.Release();
        _writeGate.Dispose();
    }

    private string RecordKeyFor(string recordKey) => RecordKeyPrefix + recordKey;

    private async ValueTask<(T Value, string Etag, int Version)?> ReadRecordCoreAsync(
        IStorageBackend backend,
        string key,
        string recordKey,
        CancellationToken cancellation)
    {
        var envelope = await backend.ReadAsync(key, cancellation).ConfigureAwait(false);
        if (envelope is null)
        {
            return null;
        }

        RequireAcceptedVersion(envelope.Version);
        return await DecodeOrQuarantineAsync(backend, key, recordKey, envelope, cancellation).ConfigureAwait(false);
    }

    private async ValueTask<(T Value, string Etag, int Version)?> DecodeOrQuarantineAsync(
        IStorageBackend backend,
        string key,
        string recordKey,
        StorageEnvelope envelope,
        CancellationToken cancellation)
    {
        try
        {
            return (Decode(envelope), envelope.Etag, envelope.Version);
        }
        catch (StorageException failure) when (failure.Code == StorageErrorCodes.DecodeFailure
            && _options.InvalidRecordPolicy == InvalidRecordPolicy.QuarantineAndSkip)
        {
            // 仅 schema 失败（payload 无法通过 current codec）可以 salvage；version、
            // 介质格式、I/O 与安全失败已经在前面原样抛出，绝不伪装成 invalid-record。
            var quarantine = (IStorageRecordQuarantine)backend;
            var locator = await quarantine.QuarantineRecordAsync(key, envelope.Etag, cancellation)
                .ConfigureAwait(false);
            _hub.PublishQuarantine(new StorageQuarantineDiagnostic(
                _options.Backend,
                backend.Medium,
                _domainName,
                key,
                recordKey,
                envelope.Version,
                locator,
                failure));
            return null;
        }
    }

    private void RequireAcceptedVersion(int storedVersion)
    {
        if (!_options.IsVersionAccepted(storedVersion))
        {
            throw new StorageException(
                StorageErrorCodes.FormatMismatch,
                $"domain '{_domainName}' accepts versions [{string.Join(", ", _options.AcceptedVersions)}] "
                + $"but the medium holds {storedVersion}; undeclared records are never migrated or relabeled");
        }
    }

    private IStorageBackend RequireBackend()
    {
        _hub.ThrowIfBackendMissing(_options.Backend);
        return _hub.FindBackend(_options.Backend)!;
    }

    private T Decode(StorageEnvelope envelope)
    {
        T value;
        try
        {
            value = _options.Deserialize(envelope.Payload)
                ?? throw new StorageException(
                    StorageErrorCodes.DecodeFailure,
                    $"domain '{_domainName}' payload decoded to null");
        }
        catch (Exception exception) when (exception is JsonException or FormatException
            or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            // codec 的非致命失败统一归类 DECODE_FAILURE——自定义 deserialize 抛出的
            // Format/Argument/NotSupported 同样走 invalid-record policy（QuarantineAndSkip
            // 才能接管），不因异常类型不同逃逸成整个 read 失败。
            throw new StorageException(
                StorageErrorCodes.DecodeFailure,
                $"domain '{_domainName}' payload cannot be decoded by its codec",
                exception);
        }

        // 语义校验在 decode 边界内 containment：codec 能解出但违反 record invariant 的
        // payload 同样归类为 DECODE_FAILURE（可参与 quarantine）；I/O 与安全失败从不
        // 走到这一步，保持 fail loud。
        if (_options.ValidateDecoded is { } validate)
        {
            try
            {
                validate(value);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException
                and not StackOverflowException)
            {
                throw new StorageException(
                    StorageErrorCodes.DecodeFailure,
                    $"domain '{_domainName}' payload failed its decoded-record invariants",
                    exception);
            }
        }

        return value;
    }

    private void RequireRecordScope()
    {
        if (!IsRecordScoped)
        {
            throw new InvalidOperationException(
                $"domain '{_domainName}' is declared as a single-value domain; record APIs require a record-scoped kind");
        }
    }

    private void RequireSingleValueScope()
    {
        if (IsRecordScoped)
        {
            throw new InvalidOperationException(
                $"domain '{_domainName}' is declared as a record-scoped domain; use the record APIs instead of the single-value form");
        }
    }

    private static void ValidateRecordKey(string recordKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordKey);
        foreach (var ch in recordKey)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or ':')
            {
                continue;
            }

            throw new ArgumentException($"domain record key contains an unsupported character: '{ch}'");
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(StorageDomain<T>));
        }
    }
}
