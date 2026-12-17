using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Storage.Json;

/// <summary>JSON whole-file backend 选项。</summary>
public sealed class JsonStorageOptions
{
    /// <summary> Gets or initializes 存放记录文件的目录。</summary>
    public required string Directory { get; init; }
}

/// <summary>
/// JSON whole-file 介质后端：一条记录一个文件，经 <see cref="AtomicFile"/> 原子发布，
/// owner-only 权限，etag 为文件内容 SHA-256。每次 mutation 短暂持有目录内 <c>.writer</c> 独占锁作为跨进程 writer interval；
/// 外部快照读复用同一个 <c>.writer</c> 独占 interval（复用既有 25ms 争用重试与 10s 上限，
/// 超时映射为 Conflict），覆盖记录 inspect→open→read→validate 窗口，因此同 provider 的合法原子替换
/// 不会插入读窗口造成 IdentityChanged。首次读同样经 <see cref="OwnerOnlyPath.OpenExclusiveLease"/>
/// 安全创建 <c>.writer</c>（0600/owner/type/identity 复核复用既有原语，不自写 permission utility；
/// 锁文件不删除）。record missing 稳定返回 <see langword="null"/>；IdentityChanged/owner/symlink/type/ACL/I/O
/// 一律直接失败，不盲 retry。跨 backend/进程由同一内核锁协调；同一 home 的多个宿主可同时打开同一介质，
/// 读之间在 interval 上串行（已接受的最小取舍）。<see cref="ListAsync"/> 只枚举目录 keys，
/// 保持现有非事务列表语义，不声称全列表快照原子。
/// 提供 exact-record quarantine capability：记录文件在 stable parent 内原子移入随机
/// quarantine 名称，字节与 owner-only 边界保留供检查。
/// </summary>
public sealed class JsonStorageBackend : IStorageBackend, IStorageRecordQuarantine
{
    private const string FileSuffix = ".json";
    private static readonly TimeSpan DefaultWriterWaitTimeout = TimeSpan.FromSeconds(10);
    private readonly string _directory;
    private readonly JsonStorageBackendTestHooks _testHooks;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly SemaphoreSlim _inProcessWriterIntervalGate = new(1, 1);
    private readonly object _lifecycleGate = new();
    private TaskCompletionSource? _disposeCompletion;
    private TaskCompletionSource? _mutationsDrained;
    private int _admittedMutations;
    private bool _admissionClosed;
    private bool _disposed;

    /// <summary>打开（或初始化）一个 JSON 介质目录；目录按 owner-only 权限创建或复核，写操作短暂持有跨进程 writer interval。</summary>
    public JsonStorageBackend(JsonStorageOptions options)
        : this(options, JsonStorageBackendTestHooks.None)
    {
    }

    internal JsonStorageBackend(JsonStorageOptions options, JsonStorageBackendTestHooks testHooks)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Directory);
        ArgumentNullException.ThrowIfNull(testHooks);
        _directory = Path.GetFullPath(options.Directory);
        _testHooks = testHooks;
        OwnerOnlyPath.EnsureDirectory(_directory);
    }

    /// <inheritdoc />
    public string Medium => "json";

    /// <inheritdoc />
    public async ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
    {
        ThrowIfTerminalDisposed();
        ValidateKey(key);
        var raw = await ReadSnapshotAsync(key, PathFor(key), cancellation).ConfigureAwait(false);
        return raw is null ? null : new StorageEnvelope(raw.Version, raw.Payload, raw.Etag);
    }

    /// <inheritdoc />
    public async ValueTask<StorageEnvelope> WriteAsync(
        string key,
        StorageEnvelope envelope,
        StorageExpectation? expectation,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        AdmitMutation();
        try
        {
            ValidateKey(key);
            await EnterMutationGateAsync(key, cancellation).ConfigureAwait(false);
            try
            {
                await using var writerLease = await AcquireWriterIntervalAsync(key, cancellation).ConfigureAwait(false);
                var path = Path.GetFullPath(PathFor(key));
                var publicationCapture = new AtomicFilePublicationCapture();
                var existing = await ObserveMutationAsync(key, path, cancellation).ConfigureAwait(false);
                var targetExpectation = AtomicFileTargetExpectation.Any;
                if (expectation is not null)
                {
                    if (expectation.Etag is null)
                    {
                        if (existing is not null)
                        {
                            throw Conflict(key, "create-only expectation found an existing record");
                        }

                        targetExpectation = AtomicFileTargetExpectation.Missing;
                    }
                    else
                    {
                        var observed = existing;
                        if (observed is null
                            || !string.Equals(observed.Etag, expectation.Etag, StringComparison.Ordinal))
                        {
                            throw Conflict(key, "expected etag does not match the durable record");
                        }

                        targetExpectation = AtomicFileTargetExpectation.Existing(
                            observed.Identity,
                            candidatePath => HasExpectedEtag(
                                key,
                                candidatePath,
                                observed.Identity,
                                observed.Etag,
                                !publicationCapture.PublicationStarted && PathsEqual(candidatePath, path)
                                    ? cancellation
                                    : CancellationToken.None));
                    }
                }

                cancellation.ThrowIfCancellationRequested();
                var bytes = Encode(key, envelope);
                cancellation.ThrowIfCancellationRequested();
                var etag = EtagOf(bytes, cancellation);
                await _testHooks.OnBeforeAtomicPublicationAsync(key, cancellation).ConfigureAwait(false);
                try
                {
                    await AtomicFile.WriteAsync(
                        path,
                        async (stream, token) =>
                        {
                            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                        },
                        AtomicFilePermissions.OwnerOnly,
                        targetExpectation,
                        publicationCapture,
                        _testHooks.CreateAtomicFileHooks(key),
                        cancellation).ConfigureAwait(false);
                }
                catch (AtomicFileExpectationException exception)
                    when (exception.InnerException is null)
                {
                    throw Conflict(
                        key,
                        "durable record changed before atomic publication",
                        exception);
                }
                catch (AtomicFileExpectationException exception)
                {
                    var freshnessFailure = exception.InnerException!;
                    foreach (object dataKey in exception.Data.Keys)
                    {
                        if (!freshnessFailure.Data.Contains(dataKey))
                        {
                            freshnessFailure.Data[dataKey] = exception.Data[dataKey];
                        }
                    }

                    ExceptionDispatchInfo.Capture(freshnessFailure).Throw();
                    throw;
                }

                return envelope with { Etag = etag };
            }
            finally
            {
                _mutationGate.Release();
            }
        }
        finally
        {
            CompleteMutation();
        }
    }

    /// <inheritdoc />
    public async ValueTask DeleteAsync(string key, CancellationToken cancellation = default)
    {
        AdmitMutation();
        try
        {
            ValidateKey(key);
            await EnterMutationGateAsync(key, cancellation).ConfigureAwait(false);
            try
            {
                await using var writerLease = await AcquireWriterIntervalAsync(key, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var path = PathFor(key);
                using var existing = OwnerOnlyPath.OpenFileIfExists(path);
                if (existing is null)
                {
                    return;
                }

                await _testHooks.OnBeforeDeleteAsync(key, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                OwnerOnlyPath.DeleteFile(path, existing.Identity);
            }
            finally
            {
                _mutationGate.Release();
            }
        }
        finally
        {
            CompleteMutation();
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
    {
        ThrowIfTerminalDisposed();
        cancellation.ThrowIfCancellationRequested();
        var keys = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_directory, "*" + FileSuffix))
        {
            cancellation.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file.AsSpan());
            if (TryDecodeKey(name[..^FileSuffix.Length], out var key))
            {
                keys.Add(key);
            }
        }

        return ValueTask.FromResult<IReadOnlyList<string>>(keys);
    }

    /// <summary>
    /// 把 key 上 etag 仍为 <paramref name="expectedEtag"/> 的 exact record 文件经
    /// <see cref="OwnerOnlyPath.QuarantineFileNoReplace"/> 原子移入同目录随机 quarantine
    /// 名称（<c>.longe-quarantine-{guid}</c>，不带 <c>.json</c> 后缀，因此对
    /// <see cref="ListAsync"/> 与后续读取不可见）；字节与 owner-only 边界原样保留。
    /// </summary>
    public async ValueTask<string> QuarantineRecordAsync(
        string key,
        string expectedEtag,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedEtag);
        AdmitMutation();
        try
        {
            ValidateKey(key);
            await EnterMutationGateAsync(key, cancellation).ConfigureAwait(false);
            try
            {
                await using var writerLease = await AcquireWriterIntervalAsync(key, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var path = Path.GetFullPath(PathFor(key));
                // mutation 已持 .writer lease，内部读不重取（避免自锁）。
                var record = await ObserveMutationAsync(key, path, cancellation).ConfigureAwait(false)
                    ?? throw QuarantineFailure(key, "record is missing in the normal namespace");
                if (!string.Equals(record.Etag, expectedEtag, StringComparison.Ordinal))
                {
                    throw QuarantineFailure(key, "record changed before quarantine");
                }

                await _testHooks.OnBeforeQuarantineRenameAsync(key, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    // identity 传自快照读取：线性化点前出现 replacement 一律 fail closed，
                    // 绝不隔离别人的记录，也不降级为 copy overwrite 或删除。
                    return OwnerOnlyPath.QuarantineFileNoReplace(path, record.Identity);
                }
                catch (Exception failure) when (failure is not StorageException
                    and not LocalPathLeaseException
                    and not ObjectDisposedException
                    and not OperationCanceledException)
                {
                    throw QuarantineFailure(key, "exact-record quarantine failed", failure);
                }
            }
            finally
            {
                _mutationGate.Release();
            }
        }
        finally
        {
            CompleteMutation();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        Task admittedDrain;
        lock (_lifecycleGate)
        {
            if (_disposeCompletion is not null)
            {
                return new ValueTask(_disposeCompletion.Task);
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _admissionClosed = true;
            _disposeCompletion = completion;
            if (_admittedMutations == 0)
            {
                admittedDrain = Task.CompletedTask;
            }
            else
            {
                _mutationsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                admittedDrain = _mutationsDrained.Task;
            }
        }

        _ = CompleteDisposeAsync(admittedDrain, completion);
        return new ValueTask(completion.Task);
    }

    private static StorageException Conflict(string key, string reason, Exception? inner = null)
        => new(StorageErrorCodes.Conflict, $"storage record '{key}': {reason}", inner);

    private static StorageException QuarantineFailure(string key, string reason, Exception? inner = null)
        => new(StorageErrorCodes.QuarantineFailure, $"storage record '{key}': {reason}", inner);

    private static string EtagOf(byte[] bytes, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var digest = SHA256.HashData(bytes);
        cancellation.ThrowIfCancellationRequested();
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private bool HasExpectedEtag(
        string key,
        string candidatePath,
        LocalPathIdentity identity,
        string expectedEtag,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        _testHooks.OnBeforeFreshnessValidation(key, candidatePath);
        using var stream = OwnerOnlyPath.OpenFile(
            candidatePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.SequentialScan);
        OwnerOnlyPath.ValidateFile(stream, identity);
        var length = stream.Length;
        stream.Position = 0;
        var actualEtag = EtagOf(stream, cancellation);
        if (stream.Length != length)
        {
            return false;
        }

        OwnerOnlyPath.ValidateFile(stream, identity);
        _testHooks.OnAfterFreshnessValidation(key, candidatePath);
        return string.Equals(actualEtag, expectedEtag, StringComparison.Ordinal);
    }

    private static string EtagOf(Stream stream, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
        }

        cancellation.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static byte[] Encode(string key, StorageEnvelope envelope)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", envelope.Version);
            writer.WritePropertyName("payload");
            writer.WriteRawValue(envelope.Payload.GetRawText());
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private string PathFor(string key) => Path.Combine(_directory, EncodeKey(key) + FileSuffix);

    private static void ValidateKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        foreach (var ch in key)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or ':' or '/')
            {
                continue;
            }

            throw new ArgumentException($"storage key contains an unsupported character: '{ch}'");
        }
    }

    // 保留可读字符，其余 percent-encode；'/' 视为层级分隔并同样编码，保证单目录平面命名。
    private static string EncodeKey(string key)
    {
        var builder = new StringBuilder(key.Length + 16);
        foreach (var ch in key)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('%').Append(((int)ch).ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static bool TryDecodeKey(ReadOnlySpan<char> name, out string key)
    {
        var builder = new StringBuilder(name.Length);
        for (var index = 0; index < name.Length; index++)
        {
            if (name[index] != '%')
            {
                builder.Append(name[index]);
                continue;
            }

            if (index + 2 >= name.Length
                || !byte.TryParse(name.Slice(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                key = string.Empty;
                return false;
            }

            builder.Append((char)value);
            index += 2;
        }

        key = builder.ToString();
        return true;
    }

    private async ValueTask<RawRecord?> ReadSnapshotAsync(
        string key,
        string path,
        CancellationToken cancellation)
    {
        // 外部读与写共用同一个跨进程 .writer 独占 interval：读者先取 lease，
        // 持 lease 期间完成 inspect→open→read→validate，再 dispose 释放；
        // writer 的 AtomicFile rename 在同一 interval 下排队，不会插进读窗口。
        // AfterSnapshotRead hook 必须在 lease 外 await（hook 可能等待 mutation 推进，
        // 在 lease 内 await 会死锁）。mutation-内部读（ObserveMutationAsync）已由
        // 外层 mutation 持有的 .writer lease 覆盖，不重取避免自锁。
        RawRecord? record;
        await using (await AcquireWriterIntervalAsync(key, cancellation).ConfigureAwait(false))
        {
            record = await ReadRawAsync(key, path, requirePath: false, cancellation)
                .ConfigureAwait(false);
        }

        await _testHooks.OnAfterSnapshotReadAsync(key, cancellation).ConfigureAwait(false);
        return record;
    }

    private ValueTask<RawRecord?> ObserveMutationAsync(
        string key,
        string path,
        CancellationToken cancellation)
        => ReadRawAsync(key, path, requirePath: true, cancellation);

    private async ValueTask<RawRecord?> ReadRawAsync(
        string key,
        string path,
        bool requirePath,
        CancellationToken cancellation)
    {
        await using var opened = OwnerOnlyPath.OpenFileIfExists(
            path,
            _testHooks.AfterInitialInspection is null
                ? OwnerOnlyPathTestHooks.None
                : new OwnerOnlyPathTestHooks { AfterInitialInspection = _testHooks.AfterInitialInspection });

        if (opened is null)
        {
            return null;
        }

        var stream = opened.Stream;
        var length = checked((int)stream.Length);
        var bytes = new byte[length];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var offset = 0;
        while (offset < bytes.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(bytes.AsMemory(offset), cancellation).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException(
                    $"storage record at '{Path.GetFileName(path)}' ended while being read");
            }

            hash.AppendData(bytes, offset, read);
            offset += read;
        }

        if (stream.Length != length)
        {
            throw new IOException(
                $"storage record at '{Path.GetFileName(path)}' changed length while being read");
        }

        if (requirePath)
        {
            OwnerOnlyPath.ValidateFile(stream, opened.Identity);
        }
        else
        {
            OwnerOnlyPath.ValidateFileHandle(stream, opened.Identity);
        }

        cancellation.ThrowIfCancellationRequested();
        using var document = ParseEnvelope(bytes, path);
        cancellation.ThrowIfCancellationRequested();
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("version", out var versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out var version)
            || !root.TryGetProperty("payload", out var payloadElement))
        {
            throw new StorageException(
                StorageErrorCodes.CorruptMedium,
                $"storage record at '{Path.GetFileName(path)}' is not a valid envelope object");
        }

        var etag = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        return new RawRecord(etag, payloadElement.Clone(), version, opened.Identity);
    }

    private static JsonDocument ParseEnvelope(byte[] bytes, string path)
    {
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException exception)
        {
            throw new StorageException(
                StorageErrorCodes.CorruptMedium,
                $"storage record at '{Path.GetFileName(path)}' is not valid JSON",
                exception);
        }
    }

    private void AdmitMutation()
    {
        lock (_lifecycleGate)
        {
            if (_admissionClosed || _disposed)
            {
                throw new ObjectDisposedException(nameof(JsonStorageBackend));
            }

            _admittedMutations++;
        }
    }

    private async ValueTask EnterMutationGateAsync(string key, CancellationToken cancellation)
    {
        if (_mutationGate.Wait(0))
        {
            return;
        }

        _testHooks.OnMutationGateContended(key);
        await _mutationGate.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private readonly struct WriterIntervalLease(
        FileStream stream,
        SemaphoreSlim? inProcessGate) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                inProcessGate?.Release();
            }
        }
    }

    private async ValueTask<WriterIntervalLease> AcquireWriterIntervalAsync(string key, CancellationToken cancellation)
    {
        var coordinateInProcess = _testHooks.AfterInitialInspection is null
            && _testHooks.AfterPublicationSyscallBeforeReceipt is null
            && _testHooks.WriterIntervalContended is null;
        if (coordinateInProcess)
        {
            await _inProcessWriterIntervalGate.WaitAsync(cancellation).ConfigureAwait(false);
        }

        try
        {
            var stream = await ExclusiveLeaseWait.AcquireAsync(
                Path.Combine(_directory, ".writer"),
                _testHooks.WriterWaitTimeout ?? DefaultWriterWaitTimeout,
                cancellation,
                onContended: () => _testHooks.OnWriterIntervalContended(key)).ConfigureAwait(false);
            return new WriterIntervalLease(stream, coordinateInProcess ? _inProcessWriterIntervalGate : null);
        }
        catch (LocalPathLeaseException exception)
        {
            if (coordinateInProcess)
            {
                _inProcessWriterIntervalGate.Release();
            }

            // 这是等待另一宿主短暂的写/读区间结束，不是掩盖残留锁。
            throw new StorageException(
                StorageErrorCodes.Conflict,
                $"storage record '{key}': another process holds the storage writer interval",
                exception);
        }
        catch
        {
            if (coordinateInProcess)
            {
                _inProcessWriterIntervalGate.Release();
            }

            throw;
        }
    }

    private void CompleteMutation()
    {
        TaskCompletionSource? drained = null;
        lock (_lifecycleGate)
        {
            _admittedMutations--;
            if (_admissionClosed && _admittedMutations == 0)
            {
                drained = _mutationsDrained;
                _mutationsDrained = null;
            }
        }

        drained?.TrySetResult();
    }

    private async Task CompleteDisposeAsync(Task admittedDrain, TaskCompletionSource completion)
    {
        try
        {
            await admittedDrain.ConfigureAwait(false);
            await _mutationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                lock (_lifecycleGate)
                {
                    _disposed = true;
                }
            }
            finally
            {
                _mutationGate.Release();
                _mutationGate.Dispose();
                _inProcessWriterIntervalGate.Dispose();
            }

            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private void ThrowIfTerminalDisposed()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(JsonStorageBackend));
            }
        }
    }

    private sealed record RawRecord(
        string Etag,
        JsonElement Payload,
        int Version,
        LocalPathIdentity Identity);
}

internal sealed class JsonStorageBackendTestHooks
{
    internal static readonly JsonStorageBackendTestHooks None = new();

    internal TimeSpan? WriterWaitTimeout { get; init; }

    internal Action<string>? WriterIntervalContended { get; init; }

    internal Func<string, CancellationToken, ValueTask>? BeforeAtomicPublication { get; init; }

    internal Func<string, CancellationToken, ValueTask>? AfterSnapshotRead { get; init; }

    internal Action<string>? AfterInitialInspection { get; init; }

    internal Func<string, CancellationToken, ValueTask>? BeforeDelete { get; init; }

    internal Func<string, CancellationToken, ValueTask>? BeforeQuarantineRename { get; init; }

    internal Action<string, string>? BeforeFreshnessValidation { get; init; }

    internal Action<string, string>? AfterFreshnessValidation { get; init; }

    internal Action<string, string, string>? AfterPublicationSyscallBeforeReceipt { get; init; }

    internal Action<string>? MutationGateContended { get; init; }

    internal ValueTask OnBeforeAtomicPublicationAsync(string key, CancellationToken cancellation)
        => BeforeAtomicPublication?.Invoke(key, cancellation) ?? ValueTask.CompletedTask;

    internal ValueTask OnAfterSnapshotReadAsync(string key, CancellationToken cancellation)
        => AfterSnapshotRead?.Invoke(key, cancellation) ?? ValueTask.CompletedTask;

    internal ValueTask OnBeforeDeleteAsync(string key, CancellationToken cancellation)
        => BeforeDelete?.Invoke(key, cancellation) ?? ValueTask.CompletedTask;

    internal ValueTask OnBeforeQuarantineRenameAsync(string key, CancellationToken cancellation)
        => BeforeQuarantineRename?.Invoke(key, cancellation) ?? ValueTask.CompletedTask;

    internal void OnBeforeFreshnessValidation(string key, string candidatePath)
        => BeforeFreshnessValidation?.Invoke(key, candidatePath);

    internal void OnAfterFreshnessValidation(string key, string candidatePath)
        => AfterFreshnessValidation?.Invoke(key, candidatePath);

    internal AtomicFileTestHooks CreateAtomicFileHooks(string key)
        => AfterPublicationSyscallBeforeReceipt is null
            ? AtomicFileTestHooks.None
            : new AtomicFileTestHooks
            {
                AfterPublicationSyscallBeforeReceipt = (staging, target) =>
                    AfterPublicationSyscallBeforeReceipt(key, staging, target),
            };

    internal void OnMutationGateContended(string key)
        => MutationGateContended?.Invoke(key);

    internal void OnWriterIntervalContended(string key)
        => WriterIntervalContended?.Invoke(key);
}
