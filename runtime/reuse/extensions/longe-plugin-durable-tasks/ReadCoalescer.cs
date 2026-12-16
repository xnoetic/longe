namespace LongePlugins.DurableTasks;

/// <summary>
/// 读合并：同一键（同一操作、同一参数，均在所属存储实例的授权上下文内）的调用方只加入在其到达**之后**才开始的
/// 读取轮次——无在途轮次时立即开新轮；有在途轮次时排入紧随其后的下一轮（一批重叠到达者共享这一轮），绝不加入
/// 已开始的轮次，因此每个调用方拿到的都是它到达之后才发起的读取结果。
/// </summary>
/// <remarks>
/// 轮次不绑定任何调用方的取消令牌：单个调用方取消只结束它自己的等待（抛 <see cref="OperationCanceledException"/>），
/// 不取消同轮其他调用方的读取。轮次失败原样传给该轮全部调用方。<see cref="DisposeAsync"/> 先停止接收（之后的调用抛
/// <see cref="ObjectDisposedException"/>），在途与已排队的轮次照常执行完毕（不丢弃任何已接收的请求），全部结束才返回——
/// 所有者据此保证在其底层存储释放之前不再有读取在途。结果在同轮调用方之间共享，
/// <typeparamref name="TResult"/> 必须不可变或由调用方复制。
/// </remarks>
internal sealed class ReadCoalescer<TResult> : IAsyncDisposable
{
    private readonly Func<string, CancellationToken, ValueTask<TResult>> _read;
    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _rounds;
    private int _activeRuns;
    private bool _disposed;

    /// <summary>创建读合并器。</summary>
    /// <param name="read">一次完整读取；以 <see cref="CancellationToken.None"/> 调用，不绑定任何调用方。</param>
    public ReadCoalescer(Func<string, CancellationToken, ValueTask<TResult>> read)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
    }

    /// <summary>已发起的读取轮次总数（诊断与测试）。</summary>
    public long Rounds => Interlocked.Read(ref _rounds);

    /// <summary>当前有在途或排队轮次的键数（诊断与测试）。</summary>
    internal int ActiveKeys
    {
        get
        {
            lock (_gate)
            {
                return _slots.Count;
            }
        }
    }

    /// <summary>读取 <paramref name="key"/>：加入在本次调用之后才开始的轮次。</summary>
    public Task<TResult> ReadAsync(string key, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellation.ThrowIfCancellationRequested();
        Task<TResult> shared;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_slots.TryGetValue(key, out var slot))
            {
                slot = new Slot();
                _slots[key] = slot;
            }

            if (slot.Running is null)
            {
                var round = NewRound();
                slot.Running = round;
                Launch(key, slot, round);
                shared = round.Task;
            }
            else
            {
                slot.Next ??= NewRound();
                shared = slot.Next.Task;
            }
        }

        return shared.WaitAsync(cancellation);
    }

    /// <summary>停止接收新调用；在途与已排队的轮次照常完成，全部结束后返回。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_activeRuns == 0)
            {
                _drained.TrySetResult();
            }
        }

        return new ValueTask(_drained.Task);
    }

    private static TaskCompletionSource<TResult> NewRound()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Launch(string key, Slot slot, TaskCompletionSource<TResult> round)
    {
        Interlocked.Increment(ref _rounds);
        _activeRuns++;
        _ = Task.Run(() => RunAsync(key, slot, round));
    }

    private async Task RunAsync(string key, Slot slot, TaskCompletionSource<TResult> round)
    {
        try
        {
            round.TrySetResult(await _read(key, CancellationToken.None).ConfigureAwait(false));
        }
        catch (Exception failure)
        {
            round.TrySetException(failure);
            // 同轮调用方可能已全部取消离开：标记已观察，避免 UnobservedTaskException 噪声。
            _ = round.Task.Exception;
        }

        lock (_gate)
        {
            if (slot.Next is { } next)
            {
                // 排队者全部在本轮开始之后、下一轮开始之前到达；下一轮在本轮结束后才开始。
                slot.Next = null;
                slot.Running = next;
                Launch(key, slot, next);
            }
            else
            {
                slot.Running = null;
                _slots.Remove(key);
            }

            if (--_activeRuns == 0 && _disposed)
            {
                _drained.TrySetResult();
            }
        }
    }

    private sealed class Slot
    {
        public TaskCompletionSource<TResult>? Running;
        public TaskCompletionSource<TResult>? Next;
    }
}
