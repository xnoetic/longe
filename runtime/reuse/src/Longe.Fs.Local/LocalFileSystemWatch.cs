using System.Threading.Channels;
using Longe.Fs;

namespace Longe.Fs.Local;

/// <summary>
/// <see cref="FileSystemWatcher"/> 支撑的本地目录监视：递归监视，按静默窗口把原始
/// 文件系统事件聚合成 <see cref="FsChangeSet"/> 批。缓冲有界；watcher error 或
/// InternalBuffer 溢出映射为单一 <c>Overflowed</c> 批并重置聚合状态。静默窗口用注入的
/// <see cref="TimeProvider"/> 计时，便于确定性测试。
/// </summary>
internal sealed class LocalFileSystemWatch : IFileSystemWatch
{
    private static readonly TimeSpan DefaultQuietWindow = TimeSpan.FromMilliseconds(200);
    private const int DefaultMaxBatchChanges = 1024;
    private const int MaxBatchWindowMultiplier = 5;

    // 待发出的批数上限：防止消费者落后时无界堆积。溢出丢弃最旧批并置 Overflowed。
    private const int MaxPendingBatches = 256;

    private readonly string _root;
    private readonly TimeSpan _quietWindow;
    private readonly TimeSpan _maxBatchWindow;
    private readonly int _maxBatchChanges;
    private readonly TimeProvider _timeProvider;
    private readonly FileSystemWatcher _watcher;
    private readonly ITimer _flushTimer;
    private readonly Channel<FsChangeSet> _channel;
    private readonly object _gate = new();

    // 当前正在聚合的批（静默窗口内累积）。_batchStartedAt 是本批首条变化时刻，
    // 持续变化不断推后静默窗口时，_maxBatchWindow 保证最迟在该上限处 flush。
    private readonly List<FsChange> _pending = [];
    private DateTimeOffset _batchStartedAt;
    private bool _pendingOverflowed;
    private bool _hasPending;
    private bool _disposed;
    // 锁外 TryWrite 段互斥：任意时刻至多一个批在交付途中，保证批按取出顺序到达
    // 且 channel 的 SingleWriter 约定不靠自觉。
    private bool _flushInFlight;

    internal LocalFileSystemWatch(
        string root,
        FsWatchOptions? options,
        TimeProvider timeProvider,
        int channelCapacity = MaxPendingBatches)
    {
        _root = root;
        _timeProvider = timeProvider;
        _quietWindow = options?.QuietWindow is { } window && window > TimeSpan.Zero
            ? window
            : DefaultQuietWindow;
        _maxBatchChanges = options?.MaxBatchChanges is { } max && max > 0
            ? max
            : DefaultMaxBatchChanges;
        _maxBatchWindow = options?.MaxBatchWindow is { } batchWindow && batchWindow > TimeSpan.Zero
            ? batchWindow
            : _quietWindow * MaxBatchWindowMultiplier;

        _channel = Channel.CreateBounded<FsChangeSet>(new BoundedChannelOptions(channelCapacity)
        {
            // FullMode.Wait + TryWrite：队列满时 TryWrite 返回 false，Flush 转为溢出批按
            // quiet 退避重试——消费者始终会收到「丢过批、需全量核对」的信号；DropWrite
            // 模式下 TryWrite 丢弃写却返回 true，失败路径不可达、溢出信号也无从产生。
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });

        _flushTimer = _timeProvider.CreateTimer(
            _ => Flush(),
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);

        _watcher = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.LastWrite
                | NotifyFilters.Size
                | NotifyFilters.CreationTime,
        };
        _watcher.Created += OnCreated;
        _watcher.Changed += OnChanged;
        _watcher.Deleted += OnDeleted;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnError;
        _watcher.EnableRaisingEvents = true;
    }

    /// <inheritdoc />
    public IAsyncEnumerator<FsChangeSet> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => _channel.Reader.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

    private void OnCreated(object sender, FileSystemEventArgs e)
        => Enqueue(new FsChange(Relativize(e.FullPath), FsChangeKind.Created));

    private void OnChanged(object sender, FileSystemEventArgs e)
        => Enqueue(new FsChange(Relativize(e.FullPath), FsChangeKind.Modified));

    private void OnDeleted(object sender, FileSystemEventArgs e)
        => Enqueue(new FsChange(Relativize(e.FullPath), FsChangeKind.Deleted));

    private void OnRenamed(object sender, RenamedEventArgs e)
        => Enqueue(new FsChange(
            Relativize(e.FullPath),
            FsChangeKind.Renamed,
            Relativize(e.OldFullPath)));

    private void OnError(object sender, ErrorEventArgs e)
    {
        // watcher error（含 InternalBuffer 溢出）→ 丢弃当前聚合并置 Overflowed，
        // 立即安排一次 flush 让消费者收到「需重新全量核对」信号。
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _pending.Clear();
            _pendingOverflowed = true;
            _hasPending = true;
            // 溢出信号批的起点就是现在：沿用旧批起点会把 arm 延迟压成 0，
            // 让第二次 flush 与在途 flush 并发并在 channel 满时忙等。
            _batchStartedAt = _timeProvider.GetUtcNow();
            ArmTimer();
        }
    }

    private void Enqueue(FsChange change)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_hasPending)
            {
                // 新批的第一条变化：记录批起点，MaxBatchWindow 自此起算。
                _batchStartedAt = _timeProvider.GetUtcNow();
            }

            if (_pending.Count >= _maxBatchChanges)
            {
                // 单批上限溢出：超出部分丢弃并置 Overflowed。
                _pendingOverflowed = true;
            }
            else
            {
                _pending.Add(change);
            }

            _hasPending = true;
            ArmTimer();
        }
    }

    // _gate 内调用：计时器推迟到 min(最后一次变化 + QuietWindow, 批首条变化 + MaxBatchWindow)。
    // 持续变化会不断推后静默侧，但 MaxBatchWindow 侧不再顺延——批最迟在上限处 flush，不被饿死。
    private void ArmTimer()
    {
        var now = _timeProvider.GetUtcNow();
        var remaining = _batchStartedAt + _maxBatchWindow - now;
        var delay = _quietWindow < remaining ? _quietWindow : remaining;
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        _flushTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Flush()
    {
        FsChangeSet batch;
        lock (_gate)
        {
            if (_disposed || !_hasPending || _flushInFlight)
            {
                return;
            }

            _flushInFlight = true;
            batch = new FsChangeSet(_pending.ToArray(), _pendingOverflowed);
            _pending.Clear();
            _pendingOverflowed = false;
            _hasPending = false;
        }

        // 锁外段只此一处到达（_flushInFlight 门）：不会有两个并发 writer，批按取出顺序交付。
        // 消费者落后（队列满）时本批转溢出批退避重试——信号不丢，内容丢。
        var delivered = _channel.Writer.TryWrite(batch);
        lock (_gate)
        {
            _flushInFlight = false;
            if (_disposed)
            {
                return;
            }

            if (!delivered)
            {
                // 队列满：标记溢出并安排重试。重试批的起点重置为现在——沿用旧批起点
                // 会让重试延迟恒为 0，形成纯忙等环直到消费者排空。
                _batchStartedAt = _timeProvider.GetUtcNow();
                _pendingOverflowed = true;
                _hasPending = true;
            }

            if (_hasPending)
            {
                // in-flight 期间到达的 pending（或交付失败的重试批）需要一次 arm 兑底；
                // 若其触发撞上 _flushInFlight 门被丢，这里兑上，防 pending 滞留到下一次 Enqueue。
                ArmTimer();
            }
        }
    }

    private string Relativize(string fullPath)
    {
        var relative = Path.GetRelativePath(_root, fullPath);
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnCreated;
            _watcher.Changed -= OnChanged;
            _watcher.Deleted -= OnDeleted;
            _watcher.Renamed -= OnRenamed;
            _watcher.Error -= OnError;
            _watcher.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 已释放，忽略。
        }

        _flushTimer.Dispose();
        _channel.Writer.TryComplete();
    }
}
