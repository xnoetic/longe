namespace Cordis.Hmr;

/// <summary>
/// Owns the one serialized queue used by configuration refresh and module reload.
/// It is deliberately independent from any Longe profile or package service.
/// </summary>
public sealed class HotReloadCoordinator : IHotReload, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly AsyncLocal<bool> _executing = new();
    private readonly TimeSpan _debounce;
    private readonly HashSet<ConfigWatch> _watches = [];
    private Task _tail = Task.CompletedTask;
    private int _disposed;

    /// <summary>Creates a coordinator with a bounded configuration debounce window.</summary>
    public HotReloadCoordinator(TimeSpan? debounce = null)
    {
        _debounce = debounce ?? TimeSpan.FromMilliseconds(100);
        if (_debounce < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(debounce));
    }

    /// <summary>Test seam: invoked inside each <see cref="ConfigWatch"/> arm attempt,
    /// after the target chain was recomputed and before the replacement watchers are
    /// built — the window where physical directory changes race the swap. The delegate
    /// runs synchronously on the arming thread.</summary>
    internal Action? ArmSwapHookForTesting { get; set; }

    /// <summary>测试窗口：真实刷新成功入队之后、单 watch 发布待排空任务之前同步调用；仅由当前 coordinator 持有。</summary>
    internal Action? RefreshQueuedHookForTesting { get; set; }

    /// <summary>测试观察点：每次 <c>Schedule</c> 被请求时同步回调（用于在屏蔽 OS 事件的
    /// 窗口内证明初始 Arm 本身不调度）。</summary>
    internal Action? ScheduleHookForTesting { get; set; }

    /// <summary>测试过滤缝：返回 false 的通知在调度/Arm 之前被丢弃（仅测试隔离迟到祖先事件）。</summary>
    internal Func<WatcherChangeTypes, bool, bool>? ChainEventFilterForTesting { get; set; }

    /// <summary>
    /// Runs a caller mutation behind the same queue as automatic refreshes.
    /// Nested calls are rejected so a refresh cannot recursively acquire its own lock.
    /// </summary>
    public Task RunExclusiveAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return EnqueueAsync(operation, cancellation);
    }

    /// <summary>Runs and returns a queued operation's result.</summary>
    public Task<T> RunExclusiveAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return EnqueueAsync(operation, cancellation);
    }

    /// <summary>
    /// Watches an absolute path, including paths that do not exist yet, and routes
    /// debounced changes through the exclusive queue. 观察本身**不改变磁盘状态**：
    /// 目标目录缺失时以最深已存在祖先为挂载点，目标子树出现后逐级重新武装。
    /// </summary>
    /// <returns>An async disposer that stops the watcher and drains its last refresh.</returns>
    public ValueTask<Func<ValueTask>> WatchConfigAsync(
        string filename,
        Func<CancellationToken, ValueTask> refresh,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(filename);
        ArgumentNullException.ThrowIfNull(refresh);
        cancellation.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var full = Path.GetFullPath(filename);
        var parent = Path.GetDirectoryName(full)
            ?? throw new ArgumentException("configuration path has no parent", nameof(filename));
        var watch = new ConfigWatch(this, full, refresh, _debounce);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _watches.Add(watch);
        }

        watch.Start(parent);
        return ValueTask.FromResult<Func<ValueTask>>(watch.DisposeAsync);
    }

    /// <summary>测试缝：向当前唯一的已武装文件级 handler 注入受控事件，不触碰磁盘。
    /// 复用 <see cref="_watches"/> 的现成持有关系，不增加第二份强引用。</summary>
    internal bool RaiseFileEventForTesting(WatcherChangeTypes changeType)
    {
        ConfigWatch? watch = null;
        lock (_gate)
        {
            foreach (var candidate in _watches)
            {
                watch = candidate;
                break;
            }
        }

        return watch is not null && watch.RaiseFileEventForTesting(changeType);
    }

    private Task EnqueueAsync(Func<CancellationToken, Task> operation, CancellationToken cancellation)
        => EnqueueAsync<object?>(async token =>
        {
            await operation(token).ConfigureAwait(false);
            return null;
        }, cancellation);

    private Task<T> EnqueueAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellation)
    {
        if (_executing.Value)
        {
            return Task.FromException<T>(new InvalidOperationException(
                "HMR transactions cannot be nested"));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var prior = _tail;
            var current = prior.ContinueWith(
                _ => ExecuteAsync(operation, cancellation),
                CancellationToken.None,
                TaskContinuationOptions.DenyChildAttach,
                TaskScheduler.Default).Unwrap();
            _tail = current.ContinueWith(
                _ => { },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return current;
        }
    }

    private async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var prior = _executing.Value;
        _executing.Value = true;
        try
        {
            return await operation(cancellation).ConfigureAwait(false);
        }
        finally
        {
            _executing.Value = prior;
        }
    }

    private void Remove(ConfigWatch watch)
    {
        lock (_gate) _watches.Remove(watch);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ConfigWatch[] watches;
        lock (_gate) watches = [.. _watches];
        foreach (var watch in watches) await watch.DisposeAsync().ConfigureAwait(false);
        await _tail.ConfigureAwait(false);
    }

    private sealed class ConfigWatch : IAsyncDisposable
    {
        private readonly HotReloadCoordinator _owner;
        private readonly string _filename;
        private readonly Func<CancellationToken, ValueTask> _refresh;
        private readonly TimeSpan _debounce;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private List<FileSystemWatcher>? _chain;
        private List<(string Dir, string Name)>? _armedSpec;
        private Timer? _timer;
        private string? _parent;
        private Task _last = Task.CompletedTask;
        private int _disposed;

        internal ConfigWatch(
            HotReloadCoordinator owner,
            string filename,
            Func<CancellationToken, ValueTask> refresh,
            TimeSpan debounce)
        {
            _owner = owner;
            _filename = filename;
            _refresh = refresh;
            _debounce = debounce;
        }

        internal void Start(string parent)
        {
            _parent = parent;
            Arm();
        }

        /// <summary>
        /// 武装一条「祖先链」watcher：路径上每个已存在目录各有一个 watcher，监视链上
        /// 的下一段（最深现存级监视文件名或第一个缺失段）。这样任何一级的删除都是其
        /// 父级 watcher 的 Deleted 事件——单 watcher 方案里 watched root 自身消失是静默
        /// 的（Linux 上不产生任何事件，连 Error 都没有），武装会永久死亡。
        /// 换表采用「先建后撤」：新链全部 enable 之后才释放旧链，不存在无监听间隙；
        /// enable 后立即复算链，间隙内出现/消失的段收敛进下一轮武装。
        /// 全程不创建任何目录：观察一个还不存在的路径不应改变磁盘状态。
        /// </summary>
        private void Arm()
        {
            if (_parent is not { } parent) return;
            var fileName = Path.GetFileName(_filename);
            var swapHook = _owner.ArmSwapHookForTesting;

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                _timer ??= new Timer(_ => QueueRefresh(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

                // 每次迭代从零复算链：轮间新出现的段被收编、消失的段使 watcher 构造
                // 失败并被 catch 后向上退到现存祖先。8 次仍不收敛说明目录持续抖动，
                // 但武装结果始终是覆盖全部现存祖先的合法链，下一次事件会再次 Arm。
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var spec = ComputeChain(parent, fileName);
                    if (spec is null || SpecEquals(spec, _armedSpec)) return;

                    swapHook?.Invoke();

                    List<FileSystemWatcher> built;
                    try
                    {
                        built = BuildChain(spec);
                    }
                    catch (Exception ex) when (ex is ArgumentException or IOException)
                    {
                        // Exists 走查与 ctor/enable 之间的删除竞态：吞掉并复算。
                        continue;
                    }

                    var replaced = _chain;
                    _chain = built;
                    _armedSpec = spec;
                    if (replaced is not null)
                    {
                        foreach (var watcher in replaced) watcher.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// 计算现状应武装的链：所有现存祖先目录自上而下，每个监视链上下一段的名字；
        /// 最深现存级在父目录存在时监视目标文件名，否则监视第一个缺失段。
        /// </summary>
        private List<(string Dir, string Name)>? ComputeChain(string parent, string fileName)
        {
            var deepest = parent;
            while (!Directory.Exists(deepest))
            {
                var up = Path.GetDirectoryName(deepest);
                if (up is null || string.Equals(up, deepest, StringComparison.Ordinal)) return null;
                deepest = up;
            }

            var dirs = new List<string>();
            for (var d = deepest; d is not null; d = Path.GetDirectoryName(d))
            {
                dirs.Add(d);
            }
            dirs.Reverse();

            var spec = new List<(string Dir, string Name)>(dirs.Count);
            for (var i = 0; i < dirs.Count; i++)
            {
                var name = i + 1 < dirs.Count
                    ? Path.GetFileName(dirs[i + 1])
                    : string.Equals(dirs[i], parent, StringComparison.Ordinal)
                        ? fileName
                        : MissingSegment(dirs[i], parent);
                spec.Add((dirs[i], name));
            }
            return spec;
        }

        private static bool SpecEquals(
            List<(string Dir, string Name)> a,
            List<(string Dir, string Name)>? b)
        {
            if (b is null || a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Dir, b[i].Dir, StringComparison.Ordinal)
                    || !string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// 按 spec 建整条 watcher 链。watcher 不设 Filter（重命名事件按新名过滤会漏掉
        /// 「改名离开」），改为在事件处理里手工匹配新旧名。任一级构造或 enable 失败
        /// 时回收已建部分并让调用方重算。
        /// </summary>
        private List<FileSystemWatcher> BuildChain(List<(string Dir, string Name)> spec)
        {
            var fileName = Path.GetFileName(_filename);
            var built = new List<FileSystemWatcher>(spec.Count);
            try
            {
                for (var i = 0; i < spec.Count; i++)
                {
                    var watchedName = spec[i].Name;
                    var fileLevel = i == spec.Count - 1
                        && string.Equals(watchedName, fileName, StringComparison.Ordinal);
                    var watcher = new FileSystemWatcher(spec[i].Dir)
                    {
                        // DirectoryName：中间段的出现/删除是**目录**事件，缺它逐级武装停摆。
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                            | NotifyFilters.LastWrite | NotifyFilters.Size,
                    };
                    watcher.Created += (_, e) => OnChainEvent(watchedName, fileLevel, e);
                    watcher.Changed += (_, e) => OnChainEvent(watchedName, fileLevel, e);
                    watcher.Deleted += (_, e) => OnChainEvent(watchedName, fileLevel, e);
                    watcher.Renamed += (_, e) => OnChainEvent(watchedName, fileLevel, e);
                    watcher.EnableRaisingEvents = true;
                    built.Add(watcher);
                }
                return built;
            }
            catch
            {
                foreach (var watcher in built) watcher.Dispose();
                throw;
            }
        }

        private void OnChainEvent(string watchedName, bool fileLevel, FileSystemEventArgs args)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var hit = string.Equals(Path.GetFileName(args.FullPath), watchedName, StringComparison.Ordinal);
            var oldHit = args is RenamedEventArgs renamed
                && string.Equals(Path.GetFileName(renamed.OldFullPath), watchedName, StringComparison.Ordinal);
            if (!hit && !oldHit) return;

            if (_owner.ChainEventFilterForTesting is { } filter && !filter(args.ChangeType, fileLevel))
            {
                return;
            }

            // 文件级事件只改变内容，链结构未变——按防抖调度刷新即可；段级事件意味着
            // 链可能漂移（段出现 → 下钻，段消失 → 回退），先 Arm 收敛再补一次刷新，
            // 覆盖「配置随目录一同写入」窗口。
            if (fileLevel)
            {
                Schedule();
                return;
            }
            Arm();
            Schedule();
        }

        /// <summary>测试缝：向已武装的文件级 handler 注入受控事件（不触碰磁盘）。</summary>
        internal bool RaiseFileEventForTesting(WatcherChangeTypes changeType)
        {
            if (_parent is not { } parent || Volatile.Read(ref _disposed) != 0) return false;
            var name = Path.GetFileName(_filename);
            OnChainEvent(name, fileLevel: true, new FileSystemEventArgs(changeType, parent, name));
            return true;
        }

        /// <summary>目标父目录相对挂载根的第一个路径段（watcher 的过滤名）。</summary>
        private static string MissingSegment(string root, string parent)
        {
            var relative = Path.GetRelativePath(root, parent);
            var separator = relative.IndexOf(Path.DirectorySeparatorChar);
            return separator < 0 ? relative : relative[..separator];
        }

        private void Schedule()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                _timer?.Change(_debounce, Timeout.InfiniteTimeSpan);
                _owner.ScheduleHookForTesting?.Invoke();
            }
        }

        private void QueueRefresh()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Task task;
            try
            {
                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    // 准入与待排空任务的 publication 共用单 watch 的回收锁，不能遗漏已入队的刷新。
                    task = _owner.RunExclusiveAsync(async token => await _refresh(token).ConfigureAwait(false),
                        _cancellation.Token);
                    _owner.RefreshQueuedHookForTesting?.Invoke();
                    _last = task;
                }
            }
            catch (ObjectDisposedException)
            {
                // #406: 当 HotReloadCoordinator 正在或已经回收时，_owner 已 disposed，
                // 定时器或文件监控事件若并发触发进入此路径，应安全退出，避免未处理异常导致进程崩溃。
                return;
            }
            _ = task.ContinueWith(
                static _ => { },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (_gate)
            {
                _timer?.Dispose();
                _timer = null;
                if (_chain is not null)
                {
                    foreach (var watcher in _chain) watcher.Dispose();
                    _chain = null;
                }
                _armedSpec = null;
            }

            _cancellation.Cancel();
            Task last;
            lock (_gate) last = _last;
            try
            {
                await last.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // #416: 刷新失败属于那一次刷新本身，由 refresh 委托负责上报；
                // 回收时不能重抛陈旧失败，否则会中断整批回收并导致后续 watch 泄漏。
            }
            finally
            {
                _cancellation.Dispose();
                _owner.Remove(this);
            }
        }
    }
}
