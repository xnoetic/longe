using System.Text.Json.Nodes;
using System.Threading.Channels;
using Cordis.Console;

namespace Cordis.Console.Tests;

/// <summary>
/// <see cref="ConsoleLedger"/> 的 #194 契约：单调 seq、有界保留、subscribe-before-snapshot
/// 零丢失、慢消费者终止与游标淘汰后的 resync 判定。
/// </summary>
public sealed class ConsoleLedgerTests
{
    private static ConsoleLedgerEntry Entry(long seq, string @event = "fiber") => new(seq, @event, new JsonObject { ["seq"] = seq });

    [Fact]
    public void Seq_is_monotonic_and_retention_is_bounded()
    {
        using var ledger = new ConsoleLedger(capacity: 4);
        for (var index = 1; index <= 9; index++) ledger.Append("fiber", new JsonObject { ["index"] = index });

        Assert.Equal(9, ledger.LastSeq);
        // 环形淘汰最旧：只保留最后 4 条，FirstSeq 前移，游标过旧只能 resync。
        Assert.Equal(6, ledger.FirstSeq);
        var snapshot = ledger.Snapshot();
        Assert.Equal([6L, 7L, 8L, 9L], snapshot.Entries.Select(entry => entry.Seq).ToArray());
        Assert.False(snapshot.CanResumeFrom(4));
        Assert.True(snapshot.CanResumeFrom(6));
    }

    [Fact]
    public void Snapshot_replays_only_entries_after_the_cursor()
    {
        using var ledger = new ConsoleLedger();
        for (var index = 1; index <= 5; index++) ledger.Append("fiber", new JsonObject { ["index"] = index });

        var snapshot = ledger.Snapshot(afterSeq: 3);

        Assert.Equal([4L, 5L], snapshot.Entries.Select(entry => entry.Seq).ToArray());
        Assert.Equal(5, snapshot.LastSeq);
    }

    [Fact]
    public void Subscribe_before_snapshot_misses_nothing_in_the_window()
    {
        using var ledger = new ConsoleLedger();
        ledger.Append("fiber", new JsonObject { ["index"] = 1 });
        var (waiter, snapshot, subscription) = ledger.Subscribe(afterSeq: 0);

        // 订阅登记之后、消费者开始读之前到达的事实只走 waiter；快照不含它，
        // 消费端按 seq > lastSent 去重后既不丢也不重。
        ledger.Append("update", new JsonObject { ["index"] = 2 });
        Assert.Equal([1L], snapshot.Entries.Select(entry => entry.Seq).ToArray());

        Assert.True(waiter.TryRead(out var live));
        Assert.Equal(2, live.Seq);
        Assert.Equal("update", live.Event);
        Assert.False(waiter.TryRead(out _));
        subscription.Dispose();

        // 摘除后不再投递。
        ledger.Append("log", new JsonObject { ["index"] = 3 });
        Assert.False(waiter.TryRead(out _));
    }

    [Fact]
    public async Task Slow_consumer_is_terminated_instead_of_buffering_forever()
    {
        using var ledger = new ConsoleLedger();
        var (waiter, _, subscription) = ledger.Subscribe(waiterCapacity: 2);
        ledger.Append("fiber", null);
        ledger.Append("fiber", null);
        // 容量 2 已满；第 3 条溢出，订阅被终止而不是积压。
        ledger.Append("fiber", null);

        Assert.True(waiter.TryRead(out _));
        Assert.True(waiter.TryRead(out _));
        var overflow = await Assert.ThrowsAsync<ChannelClosedException>(() => waiter.ReadAsync().AsTask());
        Assert.NotNull(waiter.Completion.Exception);
        subscription.Dispose();
        await Task.Yield();
    }

    [Fact]
    public void Epoch_changes_per_process_generation()
    {
        using var first = new ConsoleLedger();
        using var second = new ConsoleLedger();
        Assert.NotEqual(first.Epoch, second.Epoch);
        Assert.Equal(first.Epoch, first.Snapshot().Epoch);
    }

    [Fact]
    public void Dispose_completes_waiters_and_rejects_further_appends()
    {
        using var ledger = new ConsoleLedger();
        var (waiter, _, subscription) = ledger.Subscribe();
        ledger.Dispose();
        Assert.True(waiter.Completion.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => ledger.Append("fiber", null));
        subscription.Dispose();
    }

    [Fact]
    public async Task Concurrent_appends_deliver_every_seq_exactly_once_in_order()
    {
        // 复现 review 指出的锁外扇出乱序：6 线程 × 5000 条并发 Append，单个大容量
        // 订阅者必须按 1..30000 的严格递增序收全——任何乱序都会被 seq > lastSent
        // 去重静默吞掉，表现为缺号。
        using var ledger = new ConsoleLedger(capacity: 60_000);
        var (waiter, _, subscription) = ledger.Subscribe(waiterCapacity: 60_000);
        const int threads = 6;
        const int perThread = 5_000;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(0, threads).Select(_ => Task.Run(async () =>
        {
            await ready.Task;
            for (var index = 0; index < perThread; index++)
                ledger.Append("stress", new JsonObject { ["i"] = index });
        })).ToArray();
        ready.SetResult();
        await Task.WhenAll(workers);

        // ledger 活着时 waiter 永不完成：收满预期条数即停，不等待通道关闭。
        // WaitToReadAsync 必须带超时令牌——回归重新引入丢失时 seen 永远收不满，
        // 不带令牌会把失败表现成挂死而不是断言。
        var seen = new List<long>(threads * perThread);
        using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (seen.Count < threads * perThread)
        {
            try
            {
                if (!await waiter.WaitToReadAsync(stall.Token)) break;
            }
            catch (OperationCanceledException)
            {
                var firstMissing = Enumerable.Range(1, threads * perThread)
                    .Select(seq => (long)seq)
                    .FirstOrDefault(seq => !seen.Contains(seq));
                Assert.Fail($"ledger delivery stalled after {seen.Count}/{threads * perThread} facts; first missing seq: {firstMissing}");
            }
            while (seen.Count < threads * perThread && waiter.TryRead(out var entry))
                seen.Add(entry.Seq);
        }
        Assert.Equal(threads * perThread, seen.Count);
        // 投递序必须与分配序一致：严格递增且无缺号、无重复。
        for (var index = 0; index < seen.Count; index++)
            Assert.Equal(index + 1, seen[index]);
        subscription.Dispose();
    }

    [Fact]
    public void Append_returns_the_seq_it_allocated()
    {
        using var ledger = new ConsoleLedger();
        Assert.Equal(1, ledger.Append("fiber", null));
        Assert.Equal(2, ledger.Append("update", null));
        Assert.Equal(3, ledger.Append("incident", null, supersedesSeq: 2));
        // 被取代的 2 已从历史移除，LastSeq 仍是 3。
        Assert.Equal([1L, 3L], ledger.Snapshot().Entries.Select(entry => entry.Seq).ToArray());
    }

    [Fact]
    public void Entries_carry_only_pure_projected_data()
    {
        using var ledger = new ConsoleLedger();
        ledger.Append("internal-error", new JsonObject { ["message"] = "boom", ["source"] = "test" });
        var entry = Assert.Single(ledger.Snapshot().Entries);
        Assert.Equal("internal-error", entry.Event);
        Assert.Equal("boom", entry.Data!["message"]!.GetValue<string>());
    }
}
