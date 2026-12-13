using Cordis.Hmr;

namespace Cordis.Hmr.Tests;

/// <summary>
/// `formal/lean/findings/hmr-*.md` 的复现回归测试：ConfigWatch 武装机制——
/// 祖先链 watcher、换表零间隙、构造竞态回退、Deleted 订阅。
/// </summary>
public sealed class HmrCoordinatorFindingsTests : IAsyncLifetime
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "longe-hmr-findings-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>
    /// F-HMR-001：中间段 `b` 的 mkdir 落在 `a` 换表的无监听间隙内 → 旧实现丢
    /// `b` 的 Created，武装永久卡在 `cfg/a|b`，叶子里的写入从此不可见。
    /// 修复后新链先建后撤无死窗，enable 后立即复算把间隙内出现的段收编下钻。
    /// </summary>
    [Fact]
    public async Task Arm_swap_gap_created_segment_still_reaches_leaf()
    {
        var cfg = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(cfg);
        var a = Path.Combine(cfg, "a");
        var leaf = Path.Combine(a, "b");
        var file = Path.Combine(leaf, "app.yml");

        await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
        var refreshes = 0;
        coordinator.ArmSwapHookForTesting = () =>
        {
            // 只在「a 已存在、b 尚未出现」的换表间隙里建 b 并放入文件。
            // 文件必须在间隙内就位：若之后由测试创建 app.yml，写入本身会触发
            // b 的目录-mtime Changed 事件（段事件自愈路径），缺陷不再成立。
            if (Directory.Exists(a) && !Directory.Exists(leaf))
            {
                Directory.CreateDirectory(leaf);
                File.WriteAllText(file, "v0\n");
            }
        };

        var dispose = await coordinator.WatchConfigAsync(file, _ =>
        {
            Interlocked.Increment(ref refreshes);
            return ValueTask.CompletedTask;
        });
        try
        {
            Directory.CreateDirectory(a);        // Created(a) → 换表；hook 在间隙内建 b+app.yml
            await WaitForAsync(() => File.Exists(file));   // hook 在 FSW 线程上异步执行
            await Task.Delay(300);               // 让 a 的 Created 触发的在途刷新先出清
            var baseline = Volatile.Read(ref refreshes);
            await File.WriteAllTextAsync(file, "v1\n");    // 间隙后才发生的写入：
            await File.WriteAllTextAsync(file, "v2\n");    // 旧实现武装在 a|b，这里的事件不可见
            await WaitForAsync(() => Volatile.Read(ref refreshes) > baseline);
        }
        finally
        {
            coordinator.ArmSwapHookForTesting = null;
            await dispose();
        }
    }

    /// <summary>
    /// F-HMR-002：armed watcher 的根目录被删。Linux 上 watched-dir 自身删除不
    /// 产生任何事件（实测：无 Deleted、无 Error），旧实现的单一武装 watcher
    /// 静默死亡、目录重建也无法复活。修复后每一级的消失都是其父级 watcher
    /// 的 Deleted 事件，逐级向上始终有事件源。
    /// </summary>
    [Fact]
    public async Task Armed_root_delete_and_recreate_keeps_refreshing()
    {
        var a = Path.Combine(_dir, "cfg", "a");
        Directory.CreateDirectory(a);
        var file = Path.Combine(a, "app.yml");
        await File.WriteAllTextAsync(file, "v0\n");

        await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
        var refreshes = 0;
        var dispose = await coordinator.WatchConfigAsync(file, _ =>
        {
            Interlocked.Increment(ref refreshes);
            return ValueTask.CompletedTask;
        });
        try
        {
            await Task.Delay(200);
            var beforeDelete = Volatile.Read(ref refreshes);

            Directory.Delete(a, recursive: true);          // 武装根死亡
            Directory.CreateDirectory(a);                  // 重建：旧实现下死表无事件源
            await File.WriteAllTextAsync(file, "v1\n");
            await WaitForAsync(() => Volatile.Read(ref refreshes) > beforeDelete);
        }
        finally
        {
            await dispose();
        }
    }

    /// <summary>
    /// F-HMR-003：叶子武装下配置文件被 `File.Delete` —— `Deleted` 未订阅时
    /// 无任何刷新，陈旧配置永久生效。修复后删除与写入/改名一样触发刷新。
    ///
    /// Windows 回归（#1032）：初始 Arm 后 0–57ms 内 BCL FSW 会为刚创建的祖先路径
    /// 投递 3–4 条段级 `Changed`（fileLevel=false），这是 Arm 之外的合法外部事件；
    /// 旧断言「删除前 refreshes==0」把「无删除」误当「无外部事件」。这里用过滤缝
    /// 只放行目标文件级 `Deleted`，迟到祖先 Changed 在调度前被丢弃，被断言的
    /// refresh 只能由真实 Deleted 驱动；初始 Arm 本身不调度由同步 Schedule hook 证伪。
    /// </summary>
    [Fact]
    public async Task Config_file_delete_schedules_a_refresh()
    {
        var cfg = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(cfg);
        var file = Path.Combine(cfg, "app.yml");
        await File.WriteAllTextAsync(file, "v0\n");

        await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
        var refreshes = 0;
        var scheduled = 0;
        var deletedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.ScheduleHookForTesting = () => Interlocked.Increment(ref scheduled);
        coordinator.ChainEventFilterForTesting = (change, fileLevel) =>
        {
            // 只放行目标文件级 Deleted；祖先段级 Changed 等一律在调度前丢弃。
            if (change == WatcherChangeTypes.Deleted && fileLevel)
            {
                deletedSeen.TrySetResult();
                return true;
            }

            return false;
        };

        var dispose = await coordinator.WatchConfigAsync(file, _ =>
        {
            Interlocked.Increment(ref refreshes);
            return ValueTask.CompletedTask;
        });
        try
        {
            // 所有 OS 事件都被过滤时，初始 Arm 本身不调度。
            Assert.Equal(0, Volatile.Read(ref scheduled));

            File.Delete(file);
            await deletedSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForAsync(() => Volatile.Read(ref refreshes) > 0);
        }
        finally
        {
            coordinator.ScheduleHookForTesting = null;
            coordinator.ChainEventFilterForTesting = null;
            await dispose();
        }
    }

    /// <summary>
    /// 分离验证：屏蔽全部真实 OS 事件，先证明初始 Arm 不调度，再显式注入受控
    /// `Deleted` 并观察同步 Schedule 与一次 refresh。该合同不依赖平台 FSW 时序，
    /// 与真实 `File.Delete` 证据分开。
    /// </summary>
    [Fact]
    public async Task Arm_alone_does_not_schedule_and_controlled_delete_does()
    {
        var cfg = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(cfg);
        var file = Path.Combine(cfg, "app.yml");
        await File.WriteAllTextAsync(file, "v0\n");

        await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
        var refreshes = 0;
        var scheduled = 0;
        coordinator.ScheduleHookForTesting = () => Interlocked.Increment(ref scheduled);
        coordinator.ChainEventFilterForTesting = static (_, _) => false;

        var dispose = await coordinator.WatchConfigAsync(file, _ =>
        {
            Interlocked.Increment(ref refreshes);
            return ValueTask.CompletedTask;
        });
        try
        {
            Assert.Equal(0, Volatile.Read(ref scheduled));

            // 只放行接下来显式注入的受控 Deleted。
            coordinator.ChainEventFilterForTesting =
                static (change, fileLevel) => change == WatcherChangeTypes.Deleted && fileLevel;
            Assert.True(coordinator.RaiseFileEventForTesting(WatcherChangeTypes.Deleted));
            Assert.Equal(1, Volatile.Read(ref scheduled));
            await WaitForAsync(() => Volatile.Read(ref refreshes) > 0);
        }
        finally
        {
            coordinator.ScheduleHookForTesting = null;
            coordinator.ChainEventFilterForTesting = null;
            await dispose();
        }
    }

    /// <summary>
    /// F-HMR-004：`Directory.Exists` 走查与 `new FileSystemWatcher` 之间的删除
    /// 竞态。初始 Arm 在调用线程上执行：旧实现的 ArgumentException 直接向
    /// `WatchConfigAsync` 调用者逃逸；修复后吞掉「目录已消失」类失败并回退
    /// 到现存祖先重新武装。
    /// </summary>
    [Fact]
    public async Task Arm_ctor_race_with_deleted_root_recovers_at_ancestor()
    {
        var cfg = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(cfg);
        var a = Path.Combine(cfg, "a");
        var file = Path.Combine(a, "app.yml");

        await using var coordinator = new HotReloadCoordinator(debounce: TimeSpan.FromMilliseconds(10));
        var refreshes = 0;
        var hookUsed = 0;
        coordinator.ArmSwapHookForTesting = () =>
        {
            if (Interlocked.Exchange(ref hookUsed, 1) == 0 && Directory.Exists(cfg))
            {
                Directory.Delete(cfg, recursive: true);    // 间隙内删掉链上目录
            }
        };

        // 旧实现此处抛 ArgumentException（FSW ctor 对不存在目录）。
        var dispose = await coordinator.WatchConfigAsync(file, _ =>
        {
            Interlocked.Increment(ref refreshes);
            return ValueTask.CompletedTask;
        });
        try
        {
            Assert.False(Directory.Exists(cfg));
            Directory.CreateDirectory(a);
            await File.WriteAllTextAsync(file, "v1\n");
            await WaitForAsync(() => Volatile.Read(ref refreshes) > 0);
        }
        finally
        {
            coordinator.ArmSwapHookForTesting = null;
            await dispose();
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; !condition() && i < 150; i++)
        {
            await Task.Delay(100);
        }

        Assert.True(condition(), "Condition was not met within the timeout.");
    }
}
