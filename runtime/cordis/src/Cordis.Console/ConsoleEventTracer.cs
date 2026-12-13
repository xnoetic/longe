namespace Cordis.Console;

/// <summary>
/// #196 事件追踪面板的记录器：<see cref="IEventTracer"/> 实现，把每次监听器调用
/// 投影追加到有界环形缓冲（默认 256 条，最老淘汰）。只保存
/// <see cref="EventDispatchTrace"/> 的纯数据——不携带 Exception、Context 或参数
/// 引用，常驻缓冲不会钉住可回收 ALC。
/// </summary>
public sealed class ConsoleEventTracer : IEventTracer
{
    /// <summary>环形缓冲容量。</summary>
    public const int Capacity = 256;

    private readonly object _gate = new();
    private readonly EventDispatchTrace[] _ring = new EventDispatchTrace[Capacity];
    private long _nextSeq;
    private int _count;

    /// <inheritdoc />
    public void OnDispatch(in EventDispatchTrace trace)
    {
        lock (_gate)
        {
            _ring[(int)(_nextSeq % Capacity)] = trace;
            _nextSeq++;
            if (_count < Capacity)
            {
                _count++;
            }
        }
    }

    /// <summary>当前缓冲规模（≤ <see cref="Capacity"/>）。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>已记录的累计条数（单调，含已淘汰的）。</summary>
    public long TotalRecorded => Interlocked.Read(ref _nextSeq);

    /// <summary>按到达顺序导出当前缓冲内容（最老在前）。</summary>
    public EventDispatchTrace[] Snapshot()
    {
        lock (_gate)
        {
            var result = new EventDispatchTrace[_count];
            // 最老一条的槽位 = 下一条写入位置 − 现有条数；对未满与 clear 后都成立。
            var start = (int)((_nextSeq - _count) % Capacity);
            for (var index = 0; index < _count; index++)
            {
                result[index] = _ring[(start + index) % Capacity];
            }

            return result;
        }
    }

    /// <summary>清空缓冲（保留已分配容量）；<see cref="TotalRecorded"/> 不回退，保持单调。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_ring);
            _count = 0;
        }
    }
}
