using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Cordis.Console;

/// <summary>ledger 中一条已投影的纯数据事实；<see cref="Seq"/> 进程内单调递增。</summary>
public sealed record ConsoleLedgerEntry(long Seq, string Event, JsonNode? Data);

/// <summary>
/// 一次 ledger 快照。客户端用 <see cref="Epoch"/> 判定对端是否换代，用
/// <see cref="FirstSeq"/> 判定自己的游标是否已被环形淘汰。
/// </summary>
public sealed record ConsoleLedgerSnapshot(
    string Epoch,
    long FirstSeq,
    long LastSeq,
    IReadOnlyList<ConsoleLedgerEntry> Entries)
{
    /// <summary>游标之后的历史是否仍完整可续读。</summary>
    public bool CanResumeFrom(long afterSeq) => afterSeq + 1 >= FirstSeq;
}

/// <summary>
/// <c>/api/cordis/events</c> 的进程级诊断 ledger（#194）：有界、单调 seq，
/// 聚合 fiber 状态、组合事务、<c>internal/error</c>、supervisor 事故、日志与动态包
/// 发布事实。只保存已投影的纯 JSON 数据——不保留 Plugin、Exception 或 Context 强引用，
/// 因此刷新页面后的回放不会钉住任何可回收对象。
/// </summary>
/// <remarks>
/// 订阅协议是 subscribe-before-snapshot：先登记 waiter 再读快照，两步之间到达的事实
/// 只走 waiter，消费端按 <c>seq &gt; lastSent</c> 去重，订阅窗口零丢失。慢消费者按
/// waiter 的有界容量终止（错误帧 + 客户端带 state 重拉），不在 ledger 侧无限积压。
/// </remarks>
public sealed class ConsoleLedger : IDisposable
{
    private readonly object _gate = new();
    private readonly LinkedList<ConsoleLedgerEntry> _entries = new();
    private readonly List<Channel<ConsoleLedgerEntry>> _waiters = [];
    private readonly int _capacity;
    private long _seq;
    private bool _disposed;

    /// <summary>创建 ledger；<paramref name="capacity"/> 是保留的历史事实条数。</summary>
    public ConsoleLedger(int capacity = 2048)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        Epoch = Guid.NewGuid().ToString("N");
    }

    /// <summary>进程代 id：重启或重组后改变，客户端据此 resync。</summary>
    public string Epoch { get; }

    /// <summary>当前最旧一条的 seq；ledger 为空时为 1。</summary>
    public long FirstSeq
    {
        get { lock (_gate) return _entries.First?.Value.Seq ?? 1; }
    }

    /// <summary>最新一条的 seq；还没有事实时为 0。</summary>
    public long LastSeq
    {
        get { lock (_gate) return _seq; }
    }

    /// <summary>
    /// 追加一条已投影事实并唤醒全部 waiter，返回本条分配到的 seq。<paramref name="supersedesSeq"/>
    /// 指向被本条取代的事实（同 key 的新版本，如同 seq 事故的 severity/action 升级）：
    /// 历史中移除旧版本再追加，回放永远从最新版本开始，不出现回归帧；已投递旧版本的
    /// 连接会照常收到新版本。返回值让调用方原子地记住"这条 key 现在住在哪个 seq"，
    /// 供下一次升级作为 supersedesSeq 使用。
    /// </summary>
    public long Append(string @event, JsonNode? data, long? supersedesSeq = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(@event);
        ArgumentOutOfRangeException.ThrowIfNegative(supersedesSeq ?? 0);
        var entry = new ConsoleLedgerEntry(0, @event, data);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            entry = entry with { Seq = ++_seq };
            if (supersedesSeq is { } target && target < entry.Seq)
            {
                for (var node = _entries.First; node is not null; node = node.Next)
                {
                    if (node.Value.Seq != target) continue;
                    _entries.Remove(node);
                    break;
                }
            }
            _entries.AddLast(entry);
            while (_entries.Count > _capacity) _entries.RemoveFirst();
            // seq 分配与 waiter 投递必须在同一临界区：TryWrite（FullMode.Wait 下永不
            // 阻塞）在锁外交错会让低 seq 晚于高 seq 进 channel，消费端的
            // seq > lastSent 去重会把低 seq 当重复静默丢弃——零丢失契约被打破。
            foreach (var waiter in _waiters)
            {
                // 满了就终止这条订阅：慢消费者必须重载，而不是把无限积压压进 ledger。
                if (!waiter.Writer.TryWrite(entry))
                    waiter.Writer.TryComplete(new InvalidOperationException("Console ledger consumer fell behind; reload state."));
            }
            return entry.Seq;
        }
    }

    /// <summary>读取 <paramref name="afterSeq"/> 之后的快照（不订阅）。</summary>
    public ConsoleLedgerSnapshot Snapshot(long afterSeq = 0)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var entries = new List<ConsoleLedgerEntry>();
            for (var node = _entries.First; node is not null; node = node.Next)
                if (node.Value.Seq > afterSeq) entries.Add(node.Value);
            return new ConsoleLedgerSnapshot(Epoch, _entries.First?.Value.Seq ?? 1, _seq, entries);
        }
    }

    /// <summary>
    /// 登记一个 waiter 并立即取快照。登记先于快照执行：两步之间追加的事实会同时出现在
    /// 快照与 waiter 里，消费端按 seq 去重即可零丢失续读。释放返回的订阅时摘除 waiter。
    /// </summary>
    /// <param name="afterSeq">客户端已看到的最后一条 seq；0 表示从头回放。</param>
    /// <param name="waiterCapacity">单订阅积压上限，溢出即终止该订阅。</param>
    public (ChannelReader<ConsoleLedgerEntry> Waiter, ConsoleLedgerSnapshot Snapshot, IDisposable Subscription)
        Subscribe(long afterSeq = 0, int waiterCapacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(waiterCapacity);
        Channel<ConsoleLedgerEntry> waiter;
        ConsoleLedgerSnapshot snapshot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // FullMode 必须是 Wait：DropWrite 会在满时静默丢项并返回 true，TryWrite 永远
            // 不报告满，慢消费者的订阅就永远不会被终止，ReadAsync 会永远等下去。
            waiter = Channel.CreateBounded<ConsoleLedgerEntry>(new BoundedChannelOptions(waiterCapacity)
            { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            _waiters.Add(waiter);
            snapshot = Snapshot(afterSeq);
        }
        return (waiter.Reader, snapshot, new Release(this, waiter));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var waiter in _waiters) waiter.Writer.TryComplete();
            _waiters.Clear();
            _entries.Clear();
        }
    }

    private void Remove(Channel<ConsoleLedgerEntry> waiter)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _waiters.Remove(waiter);
        }
        waiter.Writer.TryComplete();
    }

    private sealed class Release(ConsoleLedger owner, Channel<ConsoleLedgerEntry> waiter) : IDisposable
    {
        public void Dispose() => owner.Remove(waiter);
    }
}
