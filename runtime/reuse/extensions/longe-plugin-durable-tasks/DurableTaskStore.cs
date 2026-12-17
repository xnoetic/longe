using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.DurableTasks;
using Longe.Storage;

namespace LongePlugins.DurableTasks;

/// <summary>
/// durable-task 记录存储：typed per-record CAS（#652）。
/// 任务记录与 requestId tombstone 分别驻留两个 record-scoped domain；
/// requestId 去重采用「authority+生产者确定键 + create-only CAS」，不写二级索引。
/// </summary>
/// <remarks>
/// 全量枚举（调度扫描、列表/终态查询）与 WaitAsync 每次都经原权威读取路径（owner-only、路径链、完整性、
/// schema version 校验不变）读取每条记录；进程内缓存只保存上次的解码结果，读到的 payload 原文、etag、version
/// 与之逐字节相同才复用（<see cref="StorageDomain{T}.ReadDecodedRecordAsync"/>），省掉 codec 解码。
/// 并发调用仅共享到达后开始的读取轮次。
/// </remarks>
internal sealed class DurableTaskStore : IAsyncDisposable
{
    /// <summary>规范化输入哈希的编码形式（base64url 无填充）。</summary>
    private const string InputHashEncoding = "b64url-sha256";

    private readonly StorageDomain<DurableTaskRecord> _tasks;
    private readonly TimeProvider _clock;
    private readonly StorageDomain<DurableTaskTombstone> _tombstones;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, DecodedStorageRecord<DurableTaskRecord>> _taskCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DecodedStorageRecord<DurableTaskTombstone>> _tombstoneCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _changeWaiters = new(StringComparer.Ordinal);
    private readonly IDisposable? _subscription;
    private readonly bool _recordCache;
    private readonly ReadCoalescer<IReadOnlyList<TypedStorageRecord<DurableTaskRecord>>> _taskScans;
    private readonly ReadCoalescer<IReadOnlyList<TypedStorageRecord<DurableTaskTombstone>>> _tombstoneScans;
    private readonly ReadCoalescer<TypedStorageRecord<DurableTaskRecord>?> _waitReads;
    private bool _disposed;

    /// <param name="tasks">任务记录 domain。</param>
    /// <param name="tombstones">requestId tombstone domain。</param>
    /// <param name="clock">逻辑任务时钟（tombstone 留存起算）。</param>
    /// <param name="changes">hub 变更订阅面：同进程同 domain 写入即时剔除缓存条目并唤醒等待者。</param>
    /// <param name="recordCache">是否复用原文未变记录的解码结果；关闭时每次都解码。</param>
    public DurableTaskStore(
        StorageDomain<DurableTaskRecord> tasks,
        StorageDomain<DurableTaskTombstone> tombstones,
        TimeProvider? clock = null,
        IStorageChangeSource? changes = null,
        bool recordCache = true)
    {
        _clock = clock ?? TimeProvider.System;
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _tombstones = tombstones ?? throw new ArgumentNullException(nameof(tombstones));
        _recordCache = recordCache;
        _subscription = changes?.Subscribe(OnStorageChange);
        _taskScans = new((_, cancellation) => ScanAllAsync(cancellation));
        _tombstoneScans = new((_, cancellation) => ScanAllTombstonesAsync(cancellation));
        _waitReads = new(ReadTaskCachedAsync);
    }

    /// <summary>全量任务枚举已发起的轮次数（诊断与测试）。</summary>
    internal long TaskScanRounds => _taskScans.Rounds;

    /// <summary>requestId 的确定性任务键：同一 authority+生产者+requestId 收敛到同一 record key。</summary>
    public static string DeriveRequestKey(DurableTaskAuthority authority, string producer, string requestId)
    {
        // \x1f 朴素拼接不转义：任一字段含分隔符即可跨边界伪造同一 canonical 串
        // （producer="p\x1fa" + requestId="b" 与 producer="p" + requestId="a\x1fb" 同键），
        // 两个不同 (producer, requestId) 互相错误去重或误报 409——逐字段断言拒绝。
        foreach (var field in new[]
        {
            authority.Home, authority.Profile, authority.Composition,
            authority.Cwd ?? "", authority.IdentityRef ?? "", producer, requestId,
        })
        {
            if (field.Contains('\x1f'))
            {
                throw new ArgumentException(
                    "authority/producer/requestId fields must not contain U+001F",
                    nameof(requestId));
            }
        }

        var canonical = string.Join(
            "\x1f",
            authority.Home,
            authority.Profile,
            authority.Composition,
            authority.Cwd ?? "",
            authority.IdentityRef ?? "",
            producer,
            requestId);
        return $"req-{Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
    }

    /// <summary>规范化 JSON 哈希：对象属性按名排序后递归重写，消除键序歧义。</summary>
    public static string HashInput(JsonElement input)
    {
        var canonical = DurableTaskJson.Canonicalize(input);
        return $"{InputHashEncoding}:{Base64Url(SHA256.HashData(canonical))}";
    }

    /// <summary>读取任务记录；missing 返回 null。返回值的 Etag 是后端当前并发令牌。</summary>
    public async ValueTask<TypedStorageRecord<DurableTaskRecord>?> ReadAsync(
        string id,
        CancellationToken cancellation = default)
        => await _tasks.ReadTypedRecordAsync(id, cancellation).ConfigureAwait(false);

    /// <summary>读取 tombstone；missing 返回 null。</summary>
    public async ValueTask<TypedStorageRecord<DurableTaskTombstone>?> ReadTombstoneAsync(
        string id,
        CancellationToken cancellation = default)
        => await _tombstones.ReadTypedRecordAsync(id, cancellation).ConfigureAwait(false);

    /// <summary>
    /// 全量枚举任务记录（调度扫描、列表/终态查询共用）：并发调用经 <see cref="ReadCoalescer{TResult}"/> 合并，
    /// 调用方只加入在其到达之后才开始的一轮 <see cref="ScanAllAsync"/>；每个调用方得到独立的列表与记录副本
    /// （<see cref="Isolate"/>），一个调用方无法经共享引用影响同轮其他调用方或缓存条目。
    /// </summary>
    public async ValueTask<IReadOnlyList<TypedStorageRecord<DurableTaskRecord>>> ReadAllAsync(
        CancellationToken cancellation = default)
        => [.. (await _taskScans.ReadAsync(string.Empty, cancellation).ConfigureAwait(false)).Select(Isolate)];

    /// <summary>全量枚举 tombstone：并发调用按 <see cref="ReadAllAsync"/> 同一规则合并。</summary>
    public async ValueTask<IReadOnlyList<TypedStorageRecord<DurableTaskTombstone>>> ReadAllTombstonesAsync(
        CancellationToken cancellation = default)
        => [.. await _tombstoneScans.ReadAsync(string.Empty, cancellation).ConfigureAwait(false)];

    /// <summary>
    /// <see cref="IDurableTasks.WaitAsync"/> 的轮询读：同一 id 的并发等待者只加入在其到达之后才开始的一次
    /// <see cref="ReadAsync"/>；每个调用方得到独立的记录副本（<see cref="Isolate"/>）。
    /// </summary>
    public async ValueTask<TypedStorageRecord<DurableTaskRecord>?> ReadForWaitAsync(
        string id,
        CancellationToken cancellation = default)
        => await _waitReads.ReadAsync(id, cancellation).ConfigureAwait(false) is { } typed ? Isolate(typed) : null;

    /// <summary>
    /// 调用方副本：记录其余字段为不可变值（字符串、标量、detached <see cref="JsonElement"/>、不可变 record），
    /// 唯一的集合 <see cref="DurableTaskRecord.Memos"/> 经 codec 解码为可变 <see cref="Dictionary{TKey, TValue}"/>，
    /// 此处冻结为每调用方独立的 <see cref="FrozenDictionary{TKey, TValue}"/>。tombstone 全为不可变值，无需复制。
    /// </summary>
    internal static TypedStorageRecord<DurableTaskRecord> Isolate(TypedStorageRecord<DurableTaskRecord> typed)
        => typed.Value.Memos is not { } memos
            ? typed
            : new TypedStorageRecord<DurableTaskRecord>(
                typed.RecordKey,
                typed.Value with { Memos = memos.ToFrozenDictionary(StringComparer.Ordinal) },
                typed.Etag,
                typed.Version);

    /// <summary>
    /// 一轮全量任务枚举：每次重新列键（介质已消失的键剔除出缓存），逐键权威读取，
    /// 原文未变时复用解码结果。返回顺序与键列表一致（ordinal）。
    /// </summary>
    private async ValueTask<IReadOnlyList<TypedStorageRecord<DurableTaskRecord>>> ScanAllAsync(
        CancellationToken cancellation)
    {
        var keys = await ListTaskKeysAsync(cancellation).ConfigureAwait(false);
        Prune(_taskCache, keys);
        var records = new List<TypedStorageRecord<DurableTaskRecord>>(keys.Count);
        foreach (var key in keys)
        {
            cancellation.ThrowIfCancellationRequested();
            var typed = await ReadTaskCachedAsync(key, cancellation).ConfigureAwait(false);
            if (typed is not null)
            {
                records.Add(typed);
            }
        }

        return records;
    }

    /// <summary>一轮 tombstone 枚举：逐键权威读取，原文未变时复用解码结果，键列表剔除已删除条目。</summary>
    private async ValueTask<IReadOnlyList<TypedStorageRecord<DurableTaskTombstone>>> ScanAllTombstonesAsync(
        CancellationToken cancellation)
    {
        var keys = await ListTombstoneKeysAsync(cancellation).ConfigureAwait(false);
        Prune(_tombstoneCache, keys);
        var tombstones = new List<TypedStorageRecord<DurableTaskTombstone>>(keys.Count);
        foreach (var key in keys)
        {
            cancellation.ThrowIfCancellationRequested();
            var typed = await ReadCachedAsync(_tombstoneCache, _tombstones, key, cancellation).ConfigureAwait(false);
            if (typed is not null)
            {
                tombstones.Add(typed);
            }
        }

        return tombstones;
    }

    /// <summary>
    /// 读取一条任务记录：每次权威读取，原文未变时复用上次解码结果。结果与 <see cref="ReadAsync"/> 相同。
    /// </summary>
    public ValueTask<TypedStorageRecord<DurableTaskRecord>?> ReadTaskCachedAsync(
        string id,
        CancellationToken cancellation = default)
        => ReadCachedAsync(_taskCache, _tasks, id, cancellation);

    /// <summary>
    /// 返回在 <paramref name="id"/> 下一次被写入/删除（本实例或同进程同 domain 句柄）时完成的任务。
    /// 调用方须先取任务、再读介质，避免丢失唤醒。存储释放时一并完成。
    /// </summary>
    public Task ObserveTaskChangeAsync(string id)
    {
        lock (_cacheGate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            if (!_changeWaiters.TryGetValue(id, out var waiter))
            {
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _changeWaiters[id] = waiter;
            }

            return waiter.Task;
        }
    }

    /// <summary>create-only 写入；冲突抛 StorageException（task 层映射为 task/conflict）。</summary>
    public async ValueTask<TypedStorageRecord<DurableTaskRecord>> CreateOnlyAsync(
        DurableTaskRecord record,
        CancellationToken cancellation = default)
    {
        try
        {
            return await _tasks.PutRecordAsync(
                record.Id,
                record,
                new StorageExpectation(null),
                cancellation).ConfigureAwait(false);
        }
        finally
        {
            InvalidateTask(record.Id);
        }
    }

    /// <summary>匹配既有 etag 的 CAS 写入。</summary>
    public async ValueTask<TypedStorageRecord<DurableTaskRecord>> CompareAndSwapAsync(
        DurableTaskRecord record,
        string expectedEtag,
        CancellationToken cancellation = default)
    {
        try
        {
            return await _tasks.PutRecordAsync(
                record.Id,
                record,
                new StorageExpectation(expectedEtag),
                cancellation).ConfigureAwait(false);
        }
        finally
        {
            InvalidateTask(record.Id);
        }
    }

    /// <summary>
    /// 先写 tombstone（create-only，幂等留存），后删任务记录——不产生去重空窗。
    /// tombstone 留存窗口独立按压缩时刻起算，不继承任务记录的 outcome 窗口。
    /// </summary>
    public async ValueTask CompactToTombstoneAsync(
        DurableTaskRecord record,
        string expectedEtag,
        string inputHash,
        int tombstoneDays,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(record.RequestId);
        ArgumentNullException.ThrowIfNull(record.Outcome);
        var tombstone = new DurableTaskTombstone
        {
            Id = record.Id,
            Kind = record.Kind,
            RequestId = record.RequestId,
            InputHash = inputHash,
            Owner = record.Owner,
            Outcome = record.Outcome.Value,
            CompletedAt = record.UpdatedAt,
            RetainedUntil = _clock.GetUtcNow().AddDays(tombstoneDays),
        };
        try
        {
            await _tombstones.PutRecordAsync(
                record.Id,
                tombstone,
                new StorageExpectation(null),
                cancellation).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
        {
            // tombstone 已存在即等价已压缩；继续删除任务记录即可。
        }
        finally
        {
            InvalidateTombstone(record.Id);
        }

        try
        {
            await _tasks.DeleteRecordAsync(record.Id, cancellation).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            // 删除失败的次轮清理由 scheduler 的 GC 通道重试；不阻断本轮。
        }
        finally
        {
            InvalidateTask(record.Id);
        }
    }

    /// <summary>删除 tombstone（留存窗口过期）。</summary>
    public async ValueTask DeleteTombstoneAsync(string id, CancellationToken cancellation = default)
    {
        try
        {
            await _tombstones.DeleteRecordAsync(id, cancellation).ConfigureAwait(false);
        }
        finally
        {
            InvalidateTombstone(id);
        }
    }

    /// <summary>删除任务记录（留存窗口过期且无人等待）。</summary>
    public async ValueTask DeleteAsync(string id, CancellationToken cancellation = default)
    {
        try
        {
            await _tasks.DeleteRecordAsync(id, cancellation).ConfigureAwait(false);
        }
        finally
        {
            InvalidateTask(id);
        }
    }

    /// <summary>列出全部任务 record key。</summary>
    public ValueTask<IReadOnlyList<string>> ListTaskKeysAsync(CancellationToken cancellation = default)
        => _tasks.ListRecordKeysAsync(cancellation);

    /// <summary>列出全部 tombstone record key。</summary>
    public ValueTask<IReadOnlyList<string>> ListTombstoneKeysAsync(CancellationToken cancellation = default)
        => _tombstones.ListRecordKeysAsync(cancellation);

    /// <inheritdoc />
    /// <summary>
    /// 释放：先停止接收合并读（之后抛 <see cref="ObjectDisposedException"/>）并等待在途/排队的合并轮次全部结束
    /// （它们仍在所属 domain 上读取，所有者须在本方法返回后才释放 domain），再释放缓存、订阅并唤醒等待者。
    /// 每个活跃键至多等待当前轮次与已接收的下一轮（串行，二者的调用方都可能已全部取消）；轮次不被取消，
    /// 等待时长取决于底层读取，无硬上界。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(
            _taskScans.DisposeAsync().AsTask(),
            _tombstoneScans.DisposeAsync().AsTask(),
            _waitReads.DisposeAsync().AsTask()).ConfigureAwait(false);
        TaskCompletionSource[] waiters;
        lock (_cacheGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _taskCache.Clear();
            _tombstoneCache.Clear();
            waiters = [.. _changeWaiters.Values];
            _changeWaiters.Clear();
        }

        _subscription?.Dispose();
        foreach (var waiter in waiters)
        {
            waiter.TrySetResult();
        }
    }

    private async ValueTask<TypedStorageRecord<T>?> ReadCachedAsync<T>(
        Dictionary<string, DecodedStorageRecord<T>> cache,
        StorageDomain<T> domain,
        string key,
        CancellationToken cancellation)
        where T : class
    {
        if (!_recordCache)
        {
            return await domain.ReadTypedRecordAsync(key, cancellation).ConfigureAwait(false);
        }

        DecodedStorageRecord<T>? previous;
        lock (_cacheGate)
        {
            cache.TryGetValue(key, out previous);
        }

        // 条目恒为其自身原文的解码结果；并发交错最多留下较旧原文的条目，下次比对原文不同即重新解码。
        var decoded = await domain.ReadDecodedRecordAsync(key, previous, cancellation).ConfigureAwait(false);
        lock (_cacheGate)
        {
            if (decoded is null || _disposed)
            {
                cache.Remove(key);
            }
            else
            {
                cache[key] = decoded;
            }
        }

        return decoded?.Record;
    }

    private void Prune<T>(Dictionary<string, DecodedStorageRecord<T>> cache, IReadOnlyList<string> keys)
        where T : class
    {
        lock (_cacheGate)
        {
            if (cache.Count == 0)
            {
                return;
            }

            var listed = new HashSet<string>(keys, StringComparer.Ordinal);
            foreach (var stale in cache.Keys.Where(key => !listed.Contains(key)).ToArray())
            {
                cache.Remove(stale);
            }
        }
    }

    private void InvalidateTask(string id)
    {
        TaskCompletionSource? waiter;
        lock (_cacheGate)
        {
            _taskCache.Remove(id);
            _changeWaiters.Remove(id, out waiter);
        }

        waiter?.TrySetResult();
    }

    private void InvalidateTombstone(string id)
    {
        lock (_cacheGate)
        {
            _tombstoneCache.Remove(id);
        }
    }

    private ValueTask OnStorageChange(StorageChange change)
    {
        // hub listener 与写入方同步串行且异常回传给写入方：这里只做 O(1) 失效，绝不抛出。
        if (TryRecordKey(change, _tasks.Domain, out var taskKey))
        {
            InvalidateTask(taskKey);
        }
        else if (TryRecordKey(change, _tombstones.Domain, out var tombstoneKey))
        {
            InvalidateTombstone(tombstoneKey);
        }

        return ValueTask.CompletedTask;
    }

    private static bool TryRecordKey(StorageChange change, string domain, out string recordKey)
    {
        var prefix = $"domain:{domain}/";
        if (string.Equals(change.Domain, domain, StringComparison.Ordinal)
            && change.Key.StartsWith(prefix, StringComparison.Ordinal))
        {
            recordKey = change.Key[prefix.Length..];
            return recordKey.Length > 0;
        }

        recordKey = string.Empty;
        return false;
    }

    private static string Base64Url(byte[] hash)
        => Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
