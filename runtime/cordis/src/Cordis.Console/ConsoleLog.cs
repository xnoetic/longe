namespace Cordis.Console;

/// <summary>面板日志的一行：单调序号 + 来源 + 文本 + 时间戳（ISO 8601）。</summary>
public sealed record ConsoleLogLine(long Seq, string Source, string Line, string At);

/// <summary>
/// 控制台日志服务缝：任何插件（含动态包）都可以 <c>context.Get&lt;IConsoleLog&gt;()</c>
/// 后写入一行，面板经 SSE 实时渲染。实现是有界环形缓冲，进程内、不落盘。
/// </summary>
public interface IConsoleLog
{
    /// <summary>追加一行。线程安全；超过容量时丢弃最旧的行。</summary>
    void Write(string source, string line);

    /// <summary>当前缓冲的快照（按序号升序）。</summary>
    IReadOnlyList<ConsoleLogLine> Snapshot();

    /// <summary>每次追加触发；回调必须快速返回，异常由实现方吞掉。</summary>
    event Action<ConsoleLogLine>? Appended;
}

/// <summary><see cref="IConsoleLog"/> 的进程内实现：固定容量环形缓冲。</summary>
public sealed class ConsoleLog : IConsoleLog
{
    private readonly object _gate = new();
    private readonly Queue<ConsoleLogLine> _lines = new();
    private readonly int _capacity;
    private long _next;

    /// <summary>创建缓冲。</summary>
    /// <param name="capacity">最大保留行数。</param>
    public ConsoleLog(int capacity = 500)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    /// <inheritdoc />
    public event Action<ConsoleLogLine>? Appended;

    /// <inheritdoc />
    public void Write(string source, string line)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(line);
        ConsoleLogLine entry;
        lock (_gate)
        {
            entry = new ConsoleLogLine(++_next, source, line, DateTimeOffset.Now.ToString("O"));
            _lines.Enqueue(entry);
            while (_lines.Count > _capacity)
            {
                _lines.Dequeue();
            }
        }

        foreach (var handler in Appended?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action<ConsoleLogLine>)handler)(entry);
            }
            catch
            {
                // 日志观察者不得反噬写入方。
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ConsoleLogLine> Snapshot()
    {
        lock (_gate)
        {
            return [.. _lines];
        }
    }
}
