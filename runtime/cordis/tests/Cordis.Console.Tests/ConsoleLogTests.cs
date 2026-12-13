namespace Cordis.Console.Tests;

/// <summary>ConsoleLog 环形缓冲与追加事件的语义。</summary>
public class ConsoleLogTests
{
    [Fact]
    public void Write_appends_and_overflow_drops_oldest()
    {
        var log = new ConsoleLog(capacity: 3);
        for (var index = 1; index <= 5; index++)
        {
            log.Write("test", $"line {index}");
        }

        var snapshot = log.Snapshot();
        Assert.Equal(3, snapshot.Count);
        Assert.Equal(["line 3", "line 4", "line 5"], snapshot.Select(line => line.Line).ToArray());
        // 序号单调递增,不因丢弃重置。
        Assert.Equal([3, 4, 5], snapshot.Select(line => line.Seq).ToArray());
    }

    [Fact]
    public void Appended_notifies_and_observer_failures_do_not_propagate()
    {
        var log = new ConsoleLog();
        var seen = new List<string>();
        log.Appended += line => seen.Add(line.Line);
        log.Appended += _ => throw new InvalidOperationException("observer failure");

        log.Write("test", "hello");

        Assert.Equal(["hello"], seen);
    }
}
