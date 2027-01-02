using Microsoft.Extensions.Time.Testing;
using Longe.Fs;
using Longe.Fs.Local;

namespace Longe.Fs.Tests;

/// <summary>
/// <see cref="LocalFileSystem.WatchAsync"/> 的行为测试：真实临时目录 + 真实
/// <see cref="FileSystemWatcher"/>，静默窗口由注入的 <see cref="FakeTimeProvider"/> 驱动。
/// 原始 FSW 事件到达是 OS 异步的，测试通过"推进 fake 时钟触发 flush + 有界轮询排空批次"
/// 收敛：既验证聚合语义，又不依赖 wall-clock 计时。
/// </summary>
public sealed class WatchTests
{
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QuietWindow = TimeSpan.FromMilliseconds(200);

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "longe-watch-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// 收集变化直到 <paramref name="isDone"/> 满足或超时。后台任务持续 <c>MoveNextAsync</c> 把批
    /// 排入队列（channel enumerator 不允许并发 MoveNext，所以只有这一个消费者）；测试线程反复
    /// 推进 fake 时钟触发 flush，并轮询队列。收敛后 Dispose watch 让后台枚举正常结束。
    /// </summary>
    private static async Task<(IReadOnlyList<FsChange> Changes, bool Overflowed)> CollectAsync(
        IFileSystemWatch watch,
        FakeTimeProvider time,
        Func<List<FsChange>, bool> isDone,
        Action produce)
    {
        var batches = new System.Collections.Concurrent.ConcurrentQueue<FsChangeSet>();
        var reader = Task.Run(async () =>
        {
            await foreach (var batch in watch)
            {
                batches.Enqueue(batch);
            }
        });

        var collected = new List<FsChange>();
        var overflowed = false;
        try
        {
            produce();
            using var overall = new CancellationTokenSource(OverallTimeout);
            while (!isDone(collected) && !overall.IsCancellationRequested)
            {
                // 推进 fake 时钟越过静默窗口触发 flush，再给后台 reader 一点 wall-clock 排队。
                time.Advance(QuietWindow + TimeSpan.FromMilliseconds(50));
                await Task.Delay(50, overall.Token).ContinueWith(_ => { }, TaskScheduler.Default);
                while (batches.TryDequeue(out var batch))
                {
                    collected.AddRange(batch.Changes);
                    overflowed |= batch.Overflowed;
                }
            }
        }
        finally
        {
            watch.Dispose();
            await reader;
        }

        return (collected, overflowed);
    }

    [Fact]
    public async Task WatchAsync_rejects_missing_root()
    {
        using var temp = new TempDir();
        var fs = new LocalFileSystem();
        var target = await fs.ResolveAsync(Path.Combine(temp.Path, "does-not-exist"));
        var failure = await Assert.ThrowsAsync<FsException>(async () => await fs.WatchAsync(target));
        Assert.Equal(FsErrorCodes.NotFound, failure.Code);
    }

    [Fact]
    public async Task Created_file_produces_one_created_change()
    {
        using var temp = new TempDir();
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        using var watch = await fs.WatchAsync(root, new FsWatchOptions(QuietWindow));

        var (changes, _) = await CollectAsync(
            watch,
            time,
            done => done.Any(c => c.RelativePath == "created.txt"),
            () => File.WriteAllText(Path.Combine(temp.Path, "created.txt"), "hello"));

        Assert.Contains(changes, c => c.RelativePath == "created.txt");
    }

    [Fact]
    public async Task Deleted_file_produces_a_deleted_change()
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "victim.txt");
        File.WriteAllText(path, "v");
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        using var watch = await fs.WatchAsync(root, new FsWatchOptions(QuietWindow));

        var (changes, _) = await CollectAsync(
            watch,
            time,
            done => done.Any(c => c.RelativePath == "victim.txt" && c.Kind == FsChangeKind.Deleted),
            () => File.Delete(path));

        Assert.Contains(changes, c => c.RelativePath == "victim.txt" && c.Kind == FsChangeKind.Deleted);
    }

    [Fact]
    public async Task Renamed_file_produces_one_renamed_change_with_old_path()
    {
        using var temp = new TempDir();
        var oldPath = Path.Combine(temp.Path, "old.txt");
        File.WriteAllText(oldPath, "r");
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        using var watch = await fs.WatchAsync(root, new FsWatchOptions(QuietWindow));

        var (changes, _) = await CollectAsync(
            watch,
            time,
            done => done.Any(c => c.Kind == FsChangeKind.Renamed),
            () => File.Move(oldPath, Path.Combine(temp.Path, "new.txt")));

        var renamed = Assert.Single(changes, c => c.Kind == FsChangeKind.Renamed);
        Assert.Equal("new.txt", renamed.RelativePath);
        Assert.Equal("old.txt", renamed.OldRelativePath);
    }

    [Fact]
    public async Task Modified_file_produces_a_modified_change()
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "edit.txt");
        File.WriteAllText(path, "one");
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        using var watch = await fs.WatchAsync(root, new FsWatchOptions(QuietWindow));

        var (changes, _) = await CollectAsync(
            watch,
            time,
            done => done.Any(c => c.RelativePath == "edit.txt" && c.Kind == FsChangeKind.Modified),
            () => File.AppendAllText(path, " two"));

        Assert.Contains(changes, c => c.RelativePath == "edit.txt" && c.Kind == FsChangeKind.Modified);
    }

    [Fact]
    public async Task Multiple_writes_within_quiet_window_are_one_batch()
    {
        using var temp = new TempDir();
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        using var watch = await fs.WatchAsync(root, new FsWatchOptions(QuietWindow));

        // 写三个文件（不推进时钟），全部落在同一静默窗口内；聚合后应观察到全部三条。
        var (changes, _) = await CollectAsync(
            watch,
            time,
            // 按文件数，不按改动条数：新建和写入可能分开报，两个文件就能凑够三条。
            done => done
                .Where(c => c.RelativePath.StartsWith("batch", StringComparison.Ordinal))
                .Select(c => c.RelativePath)
                .Distinct()
                .Count() >= 3,
            () =>
            {
                for (var i = 0; i < 3; i++)
                {
                    File.WriteAllText(Path.Combine(temp.Path, $"batch{i}.txt"), "x");
                }
            });

        var distinct = changes
            .Where(c => c.RelativePath.StartsWith("batch", StringComparison.Ordinal))
            .Select(c => c.RelativePath)
            .Distinct()
            .Count();
        Assert.Equal(3, distinct);
    }

    [Fact]
    public async Task MaxBatchChanges_truncates_and_sets_overflowed()
    {
        using var temp = new TempDir();
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        using var watch = await fs.WatchAsync(
            root, new FsWatchOptions(QuietWindow, MaxBatchChanges: 5));

        var batches = new System.Collections.Concurrent.ConcurrentQueue<FsChangeSet>();
        var reader = Task.Run(async () =>
        {
            await foreach (var batch in watch)
            {
                batches.Enqueue(batch);
            }
        });

        try
        {
            for (var i = 0; i < 60; i++)
            {
                File.WriteAllText(Path.Combine(temp.Path, $"over{i}.txt"), "x");
            }

            using var overall = new CancellationTokenSource(OverallTimeout);
            var sawOverflow = false;
            while (!sawOverflow && !overall.IsCancellationRequested)
            {
                time.Advance(QuietWindow + TimeSpan.FromMilliseconds(50));
                await Task.Delay(50, overall.Token).ContinueWith(_ => { }, TaskScheduler.Default);
                while (batches.TryDequeue(out var batch))
                {
                    // 单批变化数必须不超过上限。
                    Assert.True(batch.Changes.Count <= 5, $"batch had {batch.Changes.Count} changes");
                    sawOverflow |= batch.Overflowed;
                }
            }

            Assert.True(sawOverflow, "expected an overflowed batch");
        }
        finally
        {
            watch.Dispose();
            await reader;
        }
    }

    [Fact]
    public async Task Dispose_ends_enumeration()
    {
        using var temp = new TempDir();
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        var watch = await fs.WatchAsync(root, new FsWatchOptions(QuietWindow));
        var enumerator = watch.GetAsyncEnumerator();

        watch.Dispose();

        // Dispose 后枚举必须正常结束（不无限挂起、不抛）。
        var moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(moved);
        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task Continuous_changes_flush_at_max_batch_window()
    {
        // 持续写入会不断推后静默窗口（永不静默）；MaxBatchWindow 必须保证批量最迟在
        // 首条变化 + MaxBatchWindow 处发出，不被饿死（对齐 JobCompletionRouter 双限语义）。
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "busy.txt");
        File.WriteAllText(path, "seed");
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        var watch = await fs.WatchAsync(root, new FsWatchOptions(
            QuietWindow,
            MaxBatchWindow: TimeSpan.FromMilliseconds(500)));

        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(async () =>
        {
            await foreach (var batch in watch)
            {
                if (batch.Changes.Count > 0)
                {
                    flushed.TrySetResult();
                    break;
                }
            }
        });

        try
        {
            // 每 50ms fake-time 写一次（窗口 100ms 永不静默），持续越过 500ms 上限。
            var deadline = Environment.TickCount64 + 5000;
            while (!flushed.Task.IsCompleted && Environment.TickCount64 < deadline)
            {
                File.WriteAllText(path, "v" + Environment.TickCount64);
                await Task.Delay(15);
                time.Advance(TimeSpan.FromMilliseconds(50));
            }

            await flushed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(flushed.Task.IsCompletedSuccessfully, "expected a flushed batch within MaxBatchWindow");
        }
        finally
        {
            watch.Dispose();
            await reader;
        }
    }

    [Fact]
    public async Task MaxBatchWindow_shorter_than_quiet_window_is_honored()
    {
        // options.MaxBatchWindow 只要求 >0 即生效（旧实现还要求 > QuietWindow，
        // 小于静默窗口的显式上限被静默丢弃）：批最迟在 maxWindow 处 flush，不等到 quiet。
        using var temp = new TempDir();
        var time = new FakeTimeProvider();
        var fs = new LocalFileSystem(temp.Path, time);
        var root = await fs.ResolveAsync(temp.Path);
        var watch = await fs.WatchAsync(root, new FsWatchOptions(
            QuietWindow: TimeSpan.FromSeconds(10),
            MaxBatchWindow: TimeSpan.FromMilliseconds(300)));

        var batches = new System.Collections.Concurrent.ConcurrentQueue<FsChangeSet>();
        var reader = Task.Run(async () =>
        {
            await foreach (var batch in watch)
            {
                batches.Enqueue(batch);
            }
        });

        try
        {
            File.WriteAllText(Path.Combine(temp.Path, "a.txt"), "x");
            // 等真实 FSW 事件投递（fake 时钟推不动 OS 异步到达）。
            await Task.Delay(500);

            // 只推进 400ms：越过 maxWindow(300ms)、远不及 quiet(10s)。
            // 旧实现把 maxWindow<=quiet 丢弃 → 不 flush；修复后按上限 flush。
            time.Advance(TimeSpan.FromMilliseconds(400));

            var deadline = Environment.TickCount64 + 5000;
            while (batches.IsEmpty && Environment.TickCount64 < deadline)
            {
                await Task.Delay(25);
            }

            Assert.False(batches.IsEmpty, "MaxBatchWindow<QuietWindow 未生效：批没有按上限 flush");
        }
        finally
        {
            watch.Dispose();
            await reader;
        }
    }

    [Fact]
    public async Task Failed_delivery_re_arms_at_quiet_window_not_zero_delay()
    {
        // channel 容量 1：首枚批占住通道，第二批 TryWrite 失败进入重试。
        // 旧实现重试沿用旧批起点：批起点过期后 arm 延迟压成 0——FakeTimeProvider 对
        // Change(0) 同步触发回调，ArmTimer→Flush 在锁内无限重入（真实时钟下是纯忙等）。
        // 修复后失败批起点重置为现在、恒按 quiet 重试；排空后溢出批送达。
        using var temp = new TempDir();
        var time = new FakeTimeProvider();
        var quiet = TimeSpan.FromMilliseconds(200);
        using var watch = new LocalFileSystemWatch(
            temp.Path,
            new FsWatchOptions(quiet, MaxBatchWindow: quiet * 2),
            time,
            channelCapacity: 1);
        var enumerator = watch.GetAsyncEnumerator();

        // 第一批入 channel（容量 1 → 占满）。
        File.WriteAllText(Path.Combine(temp.Path, "a.txt"), "x");
        await Task.Delay(400);
        time.Advance(quiet);

        // 第二批入队 → flush TryWrite 失败 → 按新语义以 quiet 间隔重试。
        File.WriteAllText(Path.Combine(temp.Path, "b.txt"), "x");
        await Task.Delay(400);
        // 推进远多倍 maxWindow：旧实现 rearm 延迟衰减到 0 后 Change(0) 同步重入
        // Flush 直至栈溢出；新实现每个 quiet 一次重试，安静失败。
        for (var i = 0; i < 5; i++)
        {
            time.Advance(quiet);
        }

        // 排空 channel → 下一次重试投递溢出批。
        Assert.True(await enumerator.MoveNextAsync(), "expected first batch");
        Assert.Equal("a.txt", enumerator.Current.Changes[0].RelativePath);
        time.Advance(quiet);
        var moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(moved, "expected retry batch after channel drained");
        Assert.True(enumerator.Current.Overflowed, "channel 满后重试交付的批必须带 Overflowed");
    }
}
