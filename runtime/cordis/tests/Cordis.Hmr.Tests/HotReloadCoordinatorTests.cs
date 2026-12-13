using Cordis.Hmr;

namespace Cordis.Hmr.Tests;

public sealed class HotReloadCoordinatorTests
{
    [Fact]
    public async Task Exclusive_operations_are_serial_and_nested_operations_are_rejected()
    {
        await using var coordinator = new HotReloadCoordinator();
        var order = new List<string>();

        await coordinator.RunExclusiveAsync(async _ =>
        {
            order.Add("outer-start");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                coordinator.RunExclusiveAsync(_ => Task.CompletedTask));
            await Task.Delay(1);
            order.Add("outer-end");
        });
        await coordinator.RunExclusiveAsync(_ =>
        {
            order.Add("second");
            return Task.CompletedTask;
        });

        Assert.Equal(["outer-start", "outer-end", "second"], order);
    }

    /// <summary>
    /// 观察一个还不存在的路径不得创建目录（#328：CLI 用显式 --composition 启动时曾因此
    /// 留下空的 profiles/&lt;profile&gt;）；目录出现后仍要按预期触达刷新。
    /// </summary>
    [Fact]
    public async Task Config_watch_does_not_create_missing_directories_and_arms_when_they_appear()
    {
        var root = Directory.CreateTempSubdirectory("hmr-missing-");
        try
        {
            await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
            var directory = Path.Combine(root.FullName, "profiles", "team");
            var path = Path.Combine(directory, "cordis.patch.yml");
            var refreshes = 0;
            var dispose = await coordinator.WatchConfigAsync(path, _ =>
            {
                Interlocked.Increment(ref refreshes);
                return ValueTask.CompletedTask;
            });

            Assert.False(Directory.Exists(Path.Combine(root.FullName, "profiles")));
            await Task.Delay(50);
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "profiles")));

            // 目录随文件一起出现：中间段武装逐级推进到目标文件。
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, "patches: []\n");
            await EventuallyAsync(
                () => Volatile.Read(ref refreshes) > 0,
                "a refresh after the watched directory appeared",
                TimeSpan.FromSeconds(5));
            await dispose();
        }
        finally
        {
            try { Directory.Delete(root.FullName, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Config_watch_accepts_a_missing_file_and_disposer_stops_future_refreshes()
    {
        var root = Directory.CreateTempSubdirectory("hmr-config-");
        try
        {
            await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
            var path = Path.Combine(root.FullName, "cordis.patch.yml");
            var refreshes = 0;
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dispose = await coordinator.WatchConfigAsync(path, _ =>
            {
                Interlocked.Increment(ref refreshes);
                refreshed.TrySetResult();
                return ValueTask.CompletedTask;
            });

            await File.WriteAllTextAsync(path, "patches: []\n");
            await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Volatile.Read(ref refreshes) > 0);
            await dispose();
            var afterDispose = Volatile.Read(ref refreshes);
            await File.WriteAllTextAsync(path, "patches: [{id: later}]\n");
            await Task.Delay(100);
            Assert.Equal(afterDispose, Volatile.Read(ref refreshes));
        }
        finally
        {
            try { Directory.Delete(root.FullName, recursive: true); } catch { }
        }
    }

    /// <summary>真实文件事件与 Timer 入队窗口内，单 watch 必须等已进入的刷新和取消后清理，不能借 coordinator 整体排空兜底。</summary>
    [Fact]
    public async Task Single_watch_disposer_drains_refresh_accepted_before_last_publication()
    {
        var root = Directory.CreateTempSubdirectory("hmr-single-drain-");
        var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
        using var publicationRelease = new ManualResetEvent(false);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationTimedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? closing = null;
        Exception? primary = null;
        coordinator.RefreshQueuedHookForTesting = () =>
        {
            accepted.TrySetResult();
            // 只阻塞真实 Timer 的测试窗口；不以同步方式等待异步 Task。
            if (!publicationRelease.WaitOne(TimeSpan.FromSeconds(5))) publicationTimedOut.TrySetResult();
        };
        try
        {
            var path = Path.Combine(root.FullName, "cordis.patch.yml");
            var dispose = await coordinator.WatchConfigAsync(path, async token =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                try { await cleanupRelease.Task; }
                finally { exited.TrySetResult(); }
            });
            await File.WriteAllTextAsync(path, "patches: []\n");
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = Task.Run(async () =>
            {
                disposalStarted.TrySetResult();
                await dispose();
            });
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // 一秒负观察小于五秒窗口上限：旧实现单 watch 会完成，即使刷新仍卡在清理中。
            await Assert.ThrowsAsync<TimeoutException>(() => closing.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.False(closing.IsCompleted);
            Assert.False(exited.Task.IsCompleted);
            Assert.False(publicationTimedOut.Task.IsCompleted, "publication test window must stay held");
            publicationRelease.Set();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(closing.IsCompleted, "cancellation notification cannot replace awaited cleanup");
            cleanupRelease.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(exited.Task.IsCompleted);
            await coordinator.RunExclusiveAsync(_ => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            publicationRelease.Set();
            cleanupRelease.TrySetResult();
            try
            {
                if (closing is not null) await closing.WaitAsync(TimeSpan.FromSeconds(5));
                await coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception cleanup)
            {
                if (primary is null) throw;
                primary.Data["HmrTestCleanupFailure"] = cleanup;
            }
            try { Directory.Delete(root.FullName, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Faulted_refresh_does_not_abort_coordinator_dispose_or_leak_watches()
    {
        var root = Directory.CreateTempSubdirectory("hmr-faulted-");
        try
        {
            var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(5));
            var path1 = Path.Combine(root.FullName, "one.yml");
            var path2 = Path.Combine(root.FullName, "two.yml");
            await File.WriteAllTextAsync(path1, "a: 1\n");
            await File.WriteAllTextAsync(path2, "b: 2\n");

            var faultedRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watch2Refreshes = 0;

            await coordinator.WatchConfigAsync(path1, _ =>
            {
                faultedRan.TrySetResult();
                throw new InvalidOperationException("boom");
            });
            await coordinator.WatchConfigAsync(path2, _ =>
            {
                Interlocked.Increment(ref watch2Refreshes);
                return ValueTask.CompletedTask;
            });

            // Trigger the faulted refresh on watch 1 and wait until it really executes
            await File.WriteAllTextAsync(path1, "a: 2\n");
            await SignalAsync(faultedRan.Task, "faulted refresh on watch 1 runs", TimeSpan.FromSeconds(5));

            // 排他队列串行：其后入队的空操作完成即证明 watch 1 的刷新已落定为 faulted——
            // 以队列栅栏代替「等 50ms 指望它转 faulted」（#1081）。
            await SignalAsync(
                coordinator.RunExclusiveAsync(_ => Task.CompletedTask),
                "exclusive queue drains past the faulted refresh",
                TimeSpan.FromSeconds(5));

            // Dispose coordinator should complete gracefully without throwing the faulted refresh exception
            await coordinator.DisposeAsync();

            // 确定性的泄漏判定：处置后不再有任何已武装 watch（测试缝在无存活 watch 时返回 false），
            // 排他队列也拒绝新刷新——迟到的文件事件不可能再驱动 watch 2，无需 150ms 负向窗口。
            Assert.False(
                coordinator.RaiseFileEventForTesting(WatcherChangeTypes.Changed),
                "coordinator dispose must retire every config watch");
            await Assert.ThrowsAsync<ObjectDisposedException>(
                () => coordinator.RunExclusiveAsync(_ => Task.CompletedTask));
            var countBefore = Volatile.Read(ref watch2Refreshes);
            await File.WriteAllTextAsync(path2, "b: 3\n");
            Assert.Equal(countBefore, Volatile.Read(ref watch2Refreshes));
        }
        finally
        {
            try { Directory.Delete(root.FullName, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Queue_refresh_during_coordinator_dispose_does_not_throw_unhandled_ode()
    {
        // 修复前：在 coordinator._disposed == 1 之后但 watch 尚未 DisposeAsync 的窗口期，
        // 定时器触发 QueueRefresh 会在线程池定时器线程上抛出 unhandled ObjectDisposedException
        // 从而直接使测试进程崩溃终止。
        var root = Directory.CreateTempSubdirectory("hmr-race-");
        try
        {
            var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(5));
            var path1 = Path.Combine(root.FullName, "first.yml");
            var path2 = Path.Combine(root.FullName, "second.yml");
            await File.WriteAllTextAsync(path1, "key: 1\n");
            await File.WriteAllTextAsync(path2, "key: 1\n");

            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unblockFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await coordinator.WatchConfigAsync(path1, async _ =>
            {
                firstStarted.TrySetResult();
                await unblockFirst.Task;
            });
            await coordinator.WatchConfigAsync(path2, _ => ValueTask.CompletedTask);

            // Trigger watch 1 refresh and wait until it is in flight
            await File.WriteAllTextAsync(path1, "key: 2\n");
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Start disposing coordinator: it sets _disposed = 1 and blocks awaiting watch 1's _last
            var disposeTask = coordinator.DisposeAsync().AsTask();

            // While coordinator._disposed == 1 and watch 2 is not yet disposed, trigger watch 2's debounce timer
            await File.WriteAllTextAsync(path2, "key: 2\n");
            await Task.Delay(1000);

            unblockFirst.TrySetResult();
            await disposeTask;
        }
        finally
        {
            try { Directory.Delete(root.FullName, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Arm_during_watch_dispose_does_not_throw_unhandled_ode()
    {
        var root = Directory.CreateTempSubdirectory("hmr-arm-race-");
        try
        {
            await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(5));
            for (var i = 0; i < 10; i++)
            {
                var nested = Path.Combine(root.FullName, $"dir-{i}", "sub");
                var file = Path.Combine(nested, "cordis.patch.yml");
                var dispose = await coordinator.WatchConfigAsync(file, _ => ValueTask.CompletedTask);
                var createTask = Task.Run(() => Directory.CreateDirectory(nested));
                var disposeTask = Task.Run(async () => await dispose());
                await Task.WhenAll(createTask, disposeTask);
            }
        }
        finally
        {
            try { Directory.Delete(root.FullName, recursive: true); } catch { }
        }
    }
}
