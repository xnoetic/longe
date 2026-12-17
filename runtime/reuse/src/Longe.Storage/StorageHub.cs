using System.Text.Json;

namespace Longe.Storage;

/// <summary>storage 变更种类。</summary>
public enum StorageChangeKind
{
    /// <summary>记录被写入（新建或覆盖）。</summary>
    Put,

    /// <summary>记录被删除。</summary>
    Delete,
}

/// <summary>一次已 durable 的 storage 变更。</summary>
public sealed record StorageChange(string Backend, string Key, string? Domain, StorageChangeKind Kind, int Version);

/// <summary>storage 变更订阅面：listener 顺序执行，异常向写入方传播。</summary>
public interface IStorageChangeSource
{
    /// <summary>订阅后续变更；返回提前摘除的手段。</summary>
    IDisposable Subscribe(Func<StorageChange, ValueTask> listener);
}

/// <summary>
/// 非会话数据枢纽：named backend registry、KV facet 与 versioned domain form。
/// 写入顺序固定为「后端 durable → 内存镜像 → change 通知」。
/// </summary>
public interface IStorageHub : IAsyncDisposable
{
    /// <summary>注册 named backend；重复名抛 <see cref="StorageException"/>（DUPLICATE_BACKEND）。</summary>
    /// <returns>移除注册并 awaited 回收 backend 的句柄。</returns>
    IAsyncDisposable RegisterBackend(string name, IStorageBackend backend);

    /// <summary>按名查找 backend；不存在返回 <see langword="null"/>。</summary>
    IStorageBackend? FindBackend(string name);

    /// <summary>已注册 backend 名单（注册序）。</summary>
    IReadOnlyList<string> BackendNames { get; }

    /// <summary>
    /// 声明（或幂等取回）一个 versioned domain form。同名 domain 以不同
    /// CLR 类型 / 后端 / 版本 / compatible 集 / invalid policy / kind 重复声明抛
    /// <see cref="StorageException"/>（DUPLICATE_DOMAIN）。QuarantineAndSkip 只允许
    /// disposable per-record domain，且 backend 必须实现 exact-record quarantine capability，
    /// 否则抛 <see cref="StorageException"/>（UNSUPPORTED_POLICY）。
    /// </summary>
    StorageDomain<T> Domain<T>(string domain, StorageDomainOptions<T> options) where T : class;

    /// <summary>取一个 backend 上的 KV facet；unknown backend 抛 <see cref="StorageException"/>（UNKNOWN_ROUTE）。</summary>
    IStorageKeyValue KeyValue(string backendName);

    /// <summary>变更订阅面。</summary>
    IStorageChangeSource Changes { get; }

    /// <summary>invalid-record quarantine 诊断订阅面。</summary>
    IStorageQuarantineDiagnostics Diagnostics { get; }
}

/// <summary>默认 <see cref="IStorageHub"/> 实现。</summary>
public sealed class StorageHub : IStorageHub, IStorageChangeSource, IStorageQuarantineDiagnostics
{
    private sealed record DomainRegistration(
        string DomainName,
        Type ClrType,
        string Backend,
        int[] AcceptedVersions,
        InvalidRecordPolicy Policy,
        StorageDomainKind Kind,
        object Handle);

    private readonly object _gate = new();
    private readonly List<(string Name, IStorageBackend Backend)> _backends = [];
    private readonly Dictionary<string, DomainRegistration> _domains = new(StringComparer.Ordinal);
    private readonly List<Func<StorageChange, ValueTask>> _listeners = [];
    private readonly List<Action<StorageQuarantineDiagnostic>> _diagnosticListeners = [];
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private bool _disposed;

    /// <inheritdoc />
    public IReadOnlyList<string> BackendNames
    {
        get
        {
            lock (_gate)
            {
                return _backends.Select(entry => entry.Name).ToArray();
            }
        }
    }

    /// <inheritdoc />
    public IStorageChangeSource Changes => this;

    /// <inheritdoc />
    public IStorageQuarantineDiagnostics Diagnostics => this;

    /// <inheritdoc />
    public IAsyncDisposable RegisterBackend(string name, IStorageBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_backends.Any(entry => string.Equals(entry.Name, name, StringComparison.Ordinal)))
            {
                throw new StorageException(
                    StorageErrorCodes.DuplicateBackend,
                    $"backend '{name}' is already registered");
            }

            _backends.Add((name, backend));
        }

        return new BackendRegistration(this, name, backend);
    }

    /// <summary>
    /// 摘取挂在某个 backend 上的全部 domain handle（并从 memo 表移除），供回收顺序使用。
    /// </summary>
    private List<DomainRegistration> TakeDomainsForBackend(string backendName)
    {
        lock (_gate)
        {
            var taken = new List<DomainRegistration>();
            foreach (var (name, registration) in _domains)
            {
                if (string.Equals(registration.Backend, backendName, StringComparison.Ordinal))
                {
                    taken.Add(registration);
                }
            }

            foreach (var registration in taken)
            {
                _domains.Remove(registration.DomainName);
            }

            return taken;
        }
    }

    /// <summary>
    /// 逆序 dispose 一组 hub-owned domain handle（drain 各自 write gate），每个 handle 恰好
    /// 由 hub 回收一次；幂等性由 <see cref="StorageDomain{T}.DisposeAsync"/> 保证。
    /// </summary>
    private static async ValueTask DisposeDomainsAsync(List<DomainRegistration> domains)
    {
        for (var index = domains.Count - 1; index >= 0; index--)
        {
            await ((IAsyncDisposable)domains[index].Handle).DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public IStorageBackend? FindBackend(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_gate)
        {
            return _backends
                .Where(entry => string.Equals(entry.Name, name, StringComparison.Ordinal))
                .Select(entry => entry.Backend)
                .FirstOrDefault();
        }
    }

    /// <inheritdoc />
    public StorageDomain<T> Domain<T>(string domain, StorageDomainOptions<T> options) where T : class
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        var accepted = options.AcceptedVersions.ToArray();
        lock (_gate)
        {
            ThrowIfDisposed();
            // 后端查找、policy 校验、_domains 注册在同一临界区：与 BackendRegistration
            // 注销竞争时不再造出 backend 已摘却仍注册成功的 memoized 死 domain。
            var backend = _backends
                .Where(entry => string.Equals(entry.Name, options.Backend, StringComparison.Ordinal))
                .Select(entry => entry.Backend)
                .FirstOrDefault();
            if (backend is null)
            {
                throw new StorageException(
                    StorageErrorCodes.UnknownRoute,
                    $"domain '{domain}' targets unknown backend '{options.Backend}'");
            }

            ValidatePolicy(domain, options, backend);
            if (_domains.TryGetValue(domain, out var existing))
            {
                if (existing.ClrType != typeof(T)
                    || !string.Equals(existing.Backend, options.Backend, StringComparison.Ordinal)
                    || !existing.AcceptedVersions.SequenceEqual(accepted)
                    || existing.Policy != options.InvalidRecordPolicy
                    || existing.Kind != options.Kind)
                {
                    throw new StorageException(
                        StorageErrorCodes.DuplicateDomain,
                        $"domain '{domain}' is already declared with a different type, backend, version, "
                        + $"compatible set, invalid-record policy or kind");
                }

                return (StorageDomain<T>)existing.Handle;
            }

            var handle = new StorageDomain<T>(this, domain, options);
            _domains[domain] = new DomainRegistration(
                domain,
                typeof(T),
                options.Backend,
                accepted,
                options.InvalidRecordPolicy,
                options.Kind,
                handle);
            return handle;
        }
    }

    /// <summary>
    /// QuarantineAndSkip 的 registration 门槛：只允许显式声明 disposable per-record 的
    /// domain，且 backend 必须提供安全的 exact-record quarantine capability；authoritative、
    /// global 或 single-value domain 一律拒绝，无能力的 backend 不得伪装（例如 SQLite 的
    /// row DELETE 不保留字节，不是等价隔离）。
    /// </summary>
    private static void ValidatePolicy<T>(string domain, StorageDomainOptions<T> options, IStorageBackend backend)
        where T : class
    {
        if (options.InvalidRecordPolicy != InvalidRecordPolicy.QuarantineAndSkip)
        {
            return;
        }

        if (options.Kind != StorageDomainKind.DisposableRecords)
        {
            throw new StorageException(
                StorageErrorCodes.UnsupportedPolicy,
                $"domain '{domain}' declares QuarantineAndSkip but kind '{options.Kind}' holds "
                + $"authoritative or single-value data; only DisposableRecords may skip invalid records");
        }

        if (backend is not IStorageRecordQuarantine)
        {
            throw new StorageException(
                StorageErrorCodes.UnsupportedPolicy,
                $"domain '{domain}' declares QuarantineAndSkip but backend '{options.Backend}' "
                + $"(medium '{backend.Medium}') has no exact-record quarantine capability");
        }
    }

    /// <inheritdoc />
    public IStorageKeyValue KeyValue(string backendName)
    {
        var backend = FindBackend(backendName)
            ?? throw new StorageException(
                StorageErrorCodes.UnknownRoute,
                $"unknown backend '{backendName}'");
        return new StorageKeyValue(this, backendName, backend);
    }

    /// <inheritdoc />
    public IDisposable Subscribe(Func<StorageChange, ValueTask> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            ThrowIfDisposed();
            _listeners.Add(listener);
        }

        return new Registration(() =>
        {
            lock (_gate)
            {
                _listeners.Remove(listener);
            }
        });
    }

    /// <inheritdoc />
    public IDisposable Subscribe(Action<StorageQuarantineDiagnostic> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            ThrowIfDisposed();
            _diagnosticListeners.Add(listener);
        }

        return new Registration(() =>
        {
            lock (_gate)
            {
                _diagnosticListeners.Remove(listener);
            }
        });
    }

    /// <summary>
    /// 派发一次已 durable 的变更通知。publish gate 使跨调用串行：通知顺序等于各
    /// caller 完成 durable 提交后到达 publish 的顺序，同一 listener 绝不被并发
    /// 重入（对应上游 domain write chain 上 durable+emit 同链的语义）。
    /// </summary>
    internal async ValueTask PublishChangeAsync(StorageChange change)
    {
        Func<StorageChange, ValueTask>[] listeners;
        lock (_gate)
        {
            listeners = _listeners.ToArray();
        }

        if (listeners.Length == 0)
        {
            return;
        }

        await _publishGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var listener in listeners)
            {
                await listener(change).ConfigureAwait(false);
            }
        }
        finally
        {
            _publishGate.Release();
        }
    }

    /// <summary>
    /// 发布一次已成功的 invalid-record quarantine 诊断。诊断 listener 是 best-effort
    /// 遥测（等价于 logger.error）：失败不得反过来破坏已经成立的 salvage 契约。
    /// </summary>
    internal void PublishQuarantine(StorageQuarantineDiagnostic diagnostic)
    {
        Action<StorageQuarantineDiagnostic>[] listeners;
        lock (_gate)
        {
            listeners = _diagnosticListeners.ToArray();
        }

        foreach (var listener in listeners)
        {
            try
            {
                listener(diagnostic);
            }
            catch
            {
                // 诊断 observer 失败只影响该 observer；quarantine 已经原子完成。
            }
        }
    }

    internal void ThrowIfBackendMissing(string backendName)
    {
        if (FindBackend(backendName) is null)
        {
            throw new StorageException(
                StorageErrorCodes.UnknownRoute,
                $"unknown backend '{backendName}'");
        }
    }

    /// <summary>
    /// 某 domain handle 终止时（即使被消费者直接 dispose）把它从 memo 表摘除：后续同 domain
    /// 名的声明拿到全新 handle，而不是已 dispose 的旧实例。
    /// </summary>
    internal void ForgetDomain(string domainName, object handle)
    {
        lock (_gate)
        {
            if (_domains.TryGetValue(domainName, out var registration)
                && ReferenceEquals(registration.Handle, handle))
            {
                _domains.Remove(domainName);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        List<(string Name, IStorageBackend Backend)> backends;
        List<DomainRegistration> domains;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            backends = [.. _backends];
            _backends.Clear();
            domains = [.. _domains.Values];
            _domains.Clear();
        }

        // domain handle 是 hub-owned：先 drain 各 domain 的 write gate，再回收 backend
        // owner（LIFO：后注册的先回收，与 EffectScope 语义一致），没有双重所有权。
        await DisposeDomainsAsync(domains).ConfigureAwait(false);
        for (var index = backends.Count - 1; index >= 0; index--)
        {
            await backends[index].Backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(StorageHub));
        }
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class BackendRegistration(StorageHub hub, string name, IStorageBackend backend) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            IStorageBackend? removed = null;
            List<DomainRegistration> domains = [];
            lock (hub._gate)
            {
                var index = hub._backends.FindIndex(entry =>
                    string.Equals(entry.Name, name, StringComparison.Ordinal) && ReferenceEquals(entry.Backend, backend));
                if (index >= 0)
                {
                    removed = hub._backends[index].Backend;
                    hub._backends.RemoveAt(index);
                    // backend owner 回收前先摘走它的 domain handle，remount 时同 domain 名
                    // 会声明全新 handle，不会拿到已 dispose 的 memoized 旧值。
                    domains = hub.TakeDomainsForBackend(name);
                }
            }

            if (removed is not null)
            {
                await DisposeDomainsAsync(domains).ConfigureAwait(false);
                await removed.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
