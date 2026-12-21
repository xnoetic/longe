using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.OfficeToPdf;

/// <summary>
/// 上游 <c>ConversionQueue</c> 的逐行移植：有界源接纳、按内容共享转换、
/// caller-owned PDF 交付。一个 provider generation 拥有全部排队源、进行中的
/// 转换、reader 与保留的 PDF。
/// </summary>
/// <remarks>
/// 上游靠 JS 单线程把 read/drain/execute 之间的簿记做成原子段；这里所有共享
/// 状态在 <c>_gate</c> 内变更。两个动作刻意挪到锁外做：<c>ct.Register</c> 的
/// 注销（在锁内 Dispose 会与正等锁的 abort 回调互等死锁）与 job controller 的
/// <c>Cancel</c>（回调同步执行在调用线程上，不能带着锁跑外部代码）。
/// </remarks>
internal sealed class ConversionQueue
{
    /// <summary>单个已接纳转换要执行的工作（上游 <c>Convert</c> 委托）。</summary>
    internal delegate Task<ConvertedDocument> ConvertDelegate(byte[] bytes, string extension, CancellationToken cancellation);

    /// <summary>转换产物的最小面（上游 <c>Pick&lt;OfficeToPdfResult,'pdf'|'missingFonts'&gt;</c>）。</summary>
    internal sealed record ConvertedDocument(byte[] Pdf, IReadOnlyList<string> MissingFonts);

    private enum JobState { Queued, Running, Finished }

    private sealed class Reader
    {
        internal required Job Job;
        internal required string Source;
        internal required OfficeToPdfPriority Priority;
        internal required TaskCompletionSource<OfficeToPdfResult> Completion;
        internal CancellationTokenRegistration Registration;
    }

    private sealed class Job
    {
        internal required OfficeToPdfRequest Request;
        internal required CancellationTokenSource Controller;
        internal readonly HashSet<Reader> Readers = new();
        internal readonly HashSet<string> Sources = new(StringComparer.Ordinal);
        internal OfficeToPdfPriority Priority;
        internal JobState State = JobState.Queued;
    }

    /// <summary>JS Map 的最小等价：按插入序枚举、delete+set 移到末尾（LRU touch）。</summary>
    private sealed class OrderedMap<TKey, TValue> where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>> _index = new();
        private readonly LinkedList<KeyValuePair<TKey, TValue>> _order = new();

        internal int Count => _index.Count;

        internal bool TryGet(TKey key, out TValue value)
        {
            if (_index.TryGetValue(key, out var node))
            {
                value = node.Value.Value;
                return true;
            }

            value = default!;
            return false;
        }

        /// <summary>上游 delete+set 序列：存在则摘除旧位，始终落到末尾。</summary>
        internal void Set(TKey key, TValue value)
        {
            Delete(key);
            _index[key] = _order.AddLast(new KeyValuePair<TKey, TValue>(key, value));
        }

        internal bool Delete(TKey key)
        {
            if (!_index.Remove(key, out var node))
            {
                return false;
            }

            _order.Remove(node);
            return true;
        }

        internal TKey FirstKey => _order.First!.Value.Key;

        internal KeyValuePair<TKey, TValue> First => _order.First!.Value;

        internal void Clear()
        {
            _index.Clear();
            _order.Clear();
        }

        internal IEnumerable<KeyValuePair<TKey, TValue>> Entries => _order;
    }

    private readonly OfficeToPdfOptions _config;
    private readonly string _generation;
    private readonly ConvertDelegate _convert;
    private readonly object _gate = new();

    private readonly OrderedMap<string, OfficeToPdfResult> _ready = new();
    private readonly OrderedMap<string, string> _aliases = new();
    private readonly Dictionary<string, Job> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Job> _digests = new(StringComparer.Ordinal);
    private readonly List<Job> _queue = new();
    private readonly HashSet<Task> _tasks = new();
    private int _draining;
    private readonly HashSet<Job> _jobs = new();
    private long _cachedBytes;
    private long _sourceBytes;
    private int _running;
    private int _background;
    private int _readers;
    private bool _disposed;

    /// <summary>
    /// <paramref name="convert"/> 执行一次已接纳转换，在 scratch 清理完成后才
    /// settle；<paramref name="generation"/> 是 provider 生命周期，防止引擎或
    /// 字体替换后复用旧产物。
    /// </summary>
    internal ConversionQueue(OfficeToPdfOptions config, string generation, ConvertDelegate convert)
    {
        _config = config;
        _generation = generation;
        _convert = convert;
    }

    /// <summary>
    /// 上游 <c>read(request, signal)</c>：先只接纳元数据、把一次转换共享给所有
    /// 已授权 reader；busy 或被取消的 reader 拒绝，不提前释放引擎容量。
    /// </summary>
    internal ValueTask<OfficeToPdfResult> ReadAsync(OfficeToPdfRequest request, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var pendingUnregistrations = new List<CancellationTokenRegistration>();
        var pendingCancels = new List<CancellationTokenSource>();
        Task<OfficeToPdfResult> promise;
        lock (_gate)
        {
            if (_disposed)
            {
                throw Unavailable();
            }

            if (request.Source.Bytes is { } declared && declared > _config.MaxInputBytes)
            {
                throw new OfficeToPdfException(
                    OfficeToPdfErrorCodes.InputTooLarge, "The Office source exceeds maxInputBytes.");
            }

            var source = JsonSerializer.Serialize(new[] { request.Source.Key, request.Source.Version, request.Extension });
            if (_aliases.TryGet(source, out var alias) && _ready.TryGet(alias, out var cached))
            {
                _ready.Set(cached.CacheKey, cached);
                _aliases.Set(source, cached.CacheKey);
                return new ValueTask<OfficeToPdfResult>(Copy(cached));
            }

            var readerLimit = request.Priority == OfficeToPdfPriority.Background
                ? _config.MaxReaders - 1
                : _config.MaxReaders;
            if (_readers >= readerLimit)
            {
                throw Busy();
            }

            if (request.Priority == OfficeToPdfPriority.Background && _config.MaxBackgroundConversions == 0)
            {
                throw Busy();
            }

            if (!_sources.TryGetValue(source, out var job))
            {
                if (_queue.Count >= _config.MaxQueuedJobs)
                {
                    var obsolete = request.Priority == OfficeToPdfPriority.Foreground
                        ? _queue.FirstOrDefault(item => item.Priority == OfficeToPdfPriority.Background)
                        : null;
                    if (obsolete is null)
                    {
                        throw Busy();
                    }

                    FailLocked(obsolete, Busy(), pendingUnregistrations, pendingCancels);
                }

                job = new Job
                {
                    Request = request,
                    Priority = request.Priority,
                    Controller = new CancellationTokenSource(),
                };
                job.Sources.Add(source);
                _sources[source] = job;
                _jobs.Add(job);
                _queue.Add(job);
            }

            var shared = job;
            if (request.Priority == OfficeToPdfPriority.Foreground)
            {
                shared.Priority = OfficeToPdfPriority.Foreground;
            }

            _readers++;
            var completion = new TaskCompletionSource<OfficeToPdfResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = new Reader
            {
                Job = shared,
                Source = source,
                Priority = request.Priority,
                Completion = completion,
            };
            shared.Readers.Add(reader);
            if (cancellation.CanBeCanceled)
            {
                reader.Registration = cancellation.Register(() => OnReaderAbort(reader));
            }

            promise = completion.Task;
        }

        DisposeRegistrations(pendingUnregistrations);
        CancelAll(pendingCancels);
        Drain();
        return new ValueTask<OfficeToPdfResult>(promise);
    }

    /// <summary>取消所有 reader，并等实际读取、转换与 scratch 清理全部完成（上游 <c>dispose</c>）。</summary>
    internal async Task DisposeAsync()
    {
        var pendingUnregistrations = new List<CancellationTokenRegistration>();
        var pendingCancels = new List<CancellationTokenSource>();
        lock (_gate)
        {
            _disposed = true;
            foreach (var job in _jobs.ToList())
            {
                FailLocked(job, Unavailable(), pendingUnregistrations, pendingCancels);
            }

            _ready.Clear();
            _aliases.Clear();
            _cachedBytes = 0;
        }

        DisposeRegistrations(pendingUnregistrations);
        CancelAll(pendingCancels);

        // Drain() 在锁外启动已接纳的任务再逐条登记 _tasks：单次快照可能漏收补登的
        // 任务。_disposed 已置位不会有新接纳；循环收编直到 _draining 与 _tasks 同时静止。
        for (; ; )
        {
            Task[] tasks;
            lock (_gate)
            {
                if (_draining == 0 && _tasks.Count == 0)
                {
                    break;
                }
                tasks = _tasks.ToArray();
            }

            foreach (var task in tasks)
            {
                // 上游 allSettled：包装器自己已经把转换失败路由给 reader，这里只等收尾。
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch
                {
                    // 包装器吞不下的事先失败（如上游同步段抛错）不构成新语义。
                }
            }
        }
    }

    private static OfficeToPdfException Busy()
        => new(OfficeToPdfErrorCodes.Busy, "The document converter has reached its admission limit.");

    private static OfficeToPdfException Unavailable()
        => new(OfficeToPdfErrorCodes.Unavailable, "The document converter is unavailable.");

    private static OfficeToPdfResult Copy(OfficeToPdfResult result)
        => new((byte[])result.Pdf.Clone(), result.MissingFonts.ToArray(), result.CacheKey, result.Generation);

    /// <summary>reader 的 signal abort（上游 abort listener）：脱离 job，最后一名 reader 离开时取消共享工作。</summary>
    private void OnReaderAbort(Reader reader)
    {
        var pendingUnregistrations = new List<CancellationTokenRegistration>();
        var pendingCancels = new List<CancellationTokenSource>();
        lock (_gate)
        {
            ReleaseLocked(reader, pendingUnregistrations);
            // 上游 reject(signal.reason ?? Error('Office conversion cancelled'))；
            // reader 侧一律是取消了事——wire 语义由 face 的 linked-signal 检查兑现。
            reader.Completion.TrySetCanceled();
            if (reader.Job.Readers.Count == 0)
            {
                pendingCancels.Add(CancelLocked(reader.Job));
            }
        }

        DisposeRegistrations(pendingUnregistrations);
        CancelAll(pendingCancels);
        Drain();
    }

    /// <summary>上游 <c>release(reader)</c>：必须在 _gate 内调用；注销动作记入 pending。</summary>
    private void ReleaseLocked(Reader reader, List<CancellationTokenRegistration> pending)
    {
        // 重复释放直接返回：Remove 为 false 说明该 reader 已结算过——继续跑
        // priority/source 簿记会把仍在的同名 source 错注销（双重释放只应命中一次）。
        if (!reader.Job.Readers.Remove(reader))
        {
            return;
        }
        if (reader.Job.State == JobState.Queued)
        {
            reader.Job.Priority = reader.Job.Readers.Any(other => other.Priority == OfficeToPdfPriority.Foreground)
                ? OfficeToPdfPriority.Foreground
                : OfficeToPdfPriority.Background;
        }

        if (!reader.Job.Readers.Any(other => other.Source == reader.Source))
        {
            reader.Job.Sources.Remove(reader.Source);
            if (_sources.TryGetValue(reader.Source, out var owner) && ReferenceEquals(owner, reader.Job))
            {
                _sources.Remove(reader.Source);
            }
        }

        pending.Add(reader.Registration);
        _readers--;
    }

    /// <summary>上游 <c>cancel(job)</c> 的簿记部分；返回的 controller 由调用方在锁外 Cancel。</summary>
    private CancellationTokenSource CancelLocked(Job job)
    {
        if (job.State == JobState.Queued)
        {
            _queue.Remove(job);
            job.State = JobState.Finished;
            _jobs.Remove(job);
        }

        return job.Controller;
    }

    /// <summary>上游 <c>fail(job, error)</c>：release 全部 reader 并逐个拒绝，再取消 job。</summary>
    private void FailLocked(Job job, Exception error,
        List<CancellationTokenRegistration> pendingUnregistrations,
        List<CancellationTokenSource> pendingCancels)
    {
        foreach (var reader in job.Readers.ToList())
        {
            ReleaseLocked(reader, pendingUnregistrations);
            reader.Completion.TrySetException(error);
        }

        pendingCancels.Add(CancelLocked(job));
    }

    private long Reservation(Job job) => Math.Max(1, job.Request.Source.Bytes ?? _config.MaxInputBytes);

    private bool Eligible(Job job)
        => _sourceBytes + Reservation(job) <= _config.MaxSourceBytes
        && (job.Priority == OfficeToPdfPriority.Foreground
            || _background < Math.Min(_config.MaxBackgroundConversions, Math.Max(1, _config.MaxConcurrentConversions - 1)));

    /// <summary>上游 <c>drain()</c>：挑可接纳的 job 开跑；前台等待时不开后台。</summary>
    private void Drain()
    {
        List<(Job Job, bool Background, long Reserved)>? admitted = null;
        lock (_gate)
        {
            while (!_disposed && _running < _config.MaxConcurrentConversions)
            {
                var foregroundWaiting = _queue.Any(item => item.Priority == OfficeToPdfPriority.Foreground);
                var job = _queue.FirstOrDefault(item =>
                    (!foregroundWaiting || item.Priority == OfficeToPdfPriority.Foreground) && Eligible(item));
                if (job is null)
                {
                    break;
                }

                _queue.Remove(job);
                job.State = JobState.Running;
                var background = job.Priority == OfficeToPdfPriority.Background;
                var reserved = Reservation(job);
                _running++;
                if (background)
                {
                    _background++;
                }

                _sourceBytes += reserved;
                (admitted ??= new()).Add((job, background, reserved));
            }

            // 接纳与任务登记之间的在途窗口：DisposeAsync 只有在 _draining==0 时
            // 才认为 _tasks 快照是完整的。
            if (admitted is not null)
            {
                _draining += admitted.Count;
            }
        }

        if (admitted is null)
        {
            return;
        }

        foreach (var (job, background, reserved) in admitted)
        {
            // 与上游 execute(job).catch(fail).finally(bookkeeping+drain) 同构；
            // 同步完成的 job 也先登记 task，再由尾部 ContinueWith 摘除。
            var task = ExecuteWrappedAsync(job, background, reserved);
            lock (_gate)
            {
                _tasks.Add(task);
                _draining--;
            }

            _ = task.ContinueWith(
                completed =>
                {
                    lock (_gate)
                    {
                        _tasks.Remove(completed);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task ExecuteWrappedAsync(Job job, bool background, long reserved)
    {
        try
        {
            await ExecuteAsync(job, reserved).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailJob(job, error);
        }
        finally
        {
            lock (_gate)
            {
                _running--;
                if (background)
                {
                    _background--;
                }

                _sourceBytes -= reserved;
                job.State = JobState.Finished;
                _jobs.Remove(job);
            }

            Drain();
        }
    }

    /// <summary>execute 的 catch 通道（上游 task.catch → fail）：reader 拒绝 + 取消 + drain。</summary>
    private void FailJob(Job job, Exception error)
    {
        var pendingUnregistrations = new List<CancellationTokenRegistration>();
        var pendingCancels = new List<CancellationTokenSource>();
        lock (_gate)
        {
            FailLocked(job, error, pendingUnregistrations, pendingCancels);
        }

        DisposeRegistrations(pendingUnregistrations);
        CancelAll(pendingCancels);
    }

    private async Task ExecuteAsync(Job job, long reserved)
    {
        var signal = job.Controller.Token;
        signal.ThrowIfCancellationRequested();
        var input = await job.Request.Source.Read(signal, reserved).ConfigureAwait(false);
        signal.ThrowIfCancellationRequested();
        if (input.Version != job.Request.Source.Version)
        {
            throw new OfficeToPdfException(
                OfficeToPdfErrorCodes.SourceChanged, "The source changed while waiting for conversion.");
        }

        if (input.Bytes.Length > reserved)
        {
            throw new OfficeToPdfException(
                OfficeToPdfErrorCodes.InputTooLarge, "The source exceeds its reserved read capacity.");
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.UTF8.GetBytes(job.Request.Extension + "\0"));
        hasher.AppendData(input.Bytes);
        var digest = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        var key = $"{_generation}:{digest}";

        var pendingUnregistrations = new List<CancellationTokenRegistration>();
        lock (_gate)
        {
            if (_ready.TryGet(key, out var cached))
            {
                _ready.Set(key, cached);
                FinishLocked(job, cached, pendingUnregistrations);
            }
            // 存活判断必须包含 !Finished：成功完成的 job 的 Controller 从不 Cancel，
            // 完成结算与 _digests 摘除之间的窗口里死 job 仍会吸引合并，迁入的 reader
            // 将永久挂起且 _sources 永久指向死 job。
            else if (_digests.TryGetValue(key, out var existing)
                && existing.State != JobState.Finished
                && !existing.Controller.IsCancellationRequested)
            {
                // 同内容 job 已在飞：reader 整组迁移到既有 job（上游 execute 的 shared-job 支路）。
                if (job.Priority == OfficeToPdfPriority.Foreground)
                {
                    existing.Priority = OfficeToPdfPriority.Foreground;
                }

                foreach (var reader in job.Readers)
                {
                    reader.Job = existing;
                    existing.Readers.Add(reader);
                }

                job.Readers.Clear();
                foreach (var source in job.Sources)
                {
                    existing.Sources.Add(source);
                    _sources[source] = existing;
                }

                job.Sources.Clear();
            }
            else
            {
                _digests[key] = job;
            }
        }

        DisposeRegistrations(pendingUnregistrations);
        lock (_gate)
        {
            // 命中缓存或并入他 job 的支路到此为止——它们没有 digests 占用。
            if (!_digests.TryGetValue(key, out var owner) || !ReferenceEquals(owner, job))
            {
                return;
            }
        }

        try
        {
            var converted = await _convert(input.Bytes, job.Request.Extension, signal).ConfigureAwait(false);
            signal.ThrowIfCancellationRequested();
            var result = new OfficeToPdfResult(converted.Pdf, converted.MissingFonts, key, _generation);
            pendingUnregistrations = new List<CancellationTokenRegistration>();
            lock (_gate)
            {
                RetainLocked(result);
                FinishLocked(job, result, pendingUnregistrations);
            }

            DisposeRegistrations(pendingUnregistrations);
        }
        finally
        {
            lock (_gate)
            {
                if (_digests.TryGetValue(key, out var owner) && ReferenceEquals(owner, job))
                {
                    _digests.Remove(key);
                }
            }
        }
    }

    /// <summary>上游 <c>finish(job, result)</c>：解出 sources、给各 reader 独立副本。</summary>
    private void FinishLocked(Job job, OfficeToPdfResult result, List<CancellationTokenRegistration> pending)
    {
        foreach (var source in job.Sources)
        {
            _sources.Remove(source);
        }

        if (_ready.TryGet(result.CacheKey, out _))
        {
            foreach (var source in job.Sources)
            {
                _aliases.Set(source, result.CacheKey);
                while (_aliases.Count > _config.MaxSourceEntries)
                {
                    _aliases.Delete(_aliases.FirstKey);
                }
            }
        }

        foreach (var reader in job.Readers.ToList())
        {
            ReleaseLocked(reader, pending);
            reader.Completion.TrySetResult(Copy(result));
        }
    }

    /// <summary>上游 <c>retain(result)</c>：内容寻址缓存 + 逐出最旧条目与失效别名。</summary>
    private void RetainLocked(OfficeToPdfResult result)
    {
        if (result.Pdf.Length > _config.MaxCachedBytes)
        {
            return;
        }

        while (_ready.Count >= _config.MaxCachedEntries || _cachedBytes + result.Pdf.Length > _config.MaxCachedBytes)
        {
            var oldest = _ready.First;
            _ready.Delete(oldest.Key);
            _cachedBytes -= oldest.Value.Pdf.Length;
            foreach (var (source, digest) in _aliases.Entries.ToList())
            {
                if (digest == oldest.Key)
                {
                    _aliases.Delete(source);
                }
            }
        }

        _ready.Set(result.CacheKey, result);
        _cachedBytes += result.Pdf.Length;
    }

    /// <summary>
    /// 测试钩子：返回 sources 去重索引的当前条目数与 <paramref name="source"/>
    /// （<c>JsonSerializer.Serialize([key, version, extension])</c> 形状）归属 job
    /// 聚合的 source 数；上游 spec 直接读私有 map，这里暴露只读快照。
    /// </summary>
    internal (int IndexCount, int OwnerSources) InspectSources(string source)
    {
        lock (_gate)
        {
            return (_sources.Count,
                _sources.TryGetValue(source, out var job) ? job.Sources.Count : 0);
        }
    }

    private static void DisposeRegistrations(List<CancellationTokenRegistration> registrations)
    {
        foreach (var registration in registrations)
        {
            registration.Dispose();
        }
    }

    private static void CancelAll(List<CancellationTokenSource> controllers)
    {
        foreach (var controller in controllers)
        {
            try
            {
                controller.Cancel();
            }
            catch
            {
                // 上游 controller.abort() 的 listener 抛错不会让 cancel 失败；这里同样吞掉。
            }
        }
    }
}
