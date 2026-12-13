using Cordis;
using Cordis.Hmr;

namespace Cordis.Hmr.Tests;

/// <summary>
/// `formal/lean/findings/hmr-*.md` 的复现回归测试：HotReloadWatcher 的
/// StartAsync 簿记与全局防抖饥饿。
/// </summary>
public sealed class HmrWatcherFindingsTests : IAsyncLifetime
{
    private readonly Context _ctx = new();
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "longe-hmr-findings-" + Guid.NewGuid().ToString("N"));

    private static string CounterSource(int value) => $$"""
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class CounterPlugin : Plugin
        {
            protected override void Apply(Context context)
                => context.Provide<IReloadableCounter>(new Counter({{value}}));

            private sealed class Counter(int value) : IReloadableCounter
            {
                public int Value => value;
            }
        }
        """;

    private const string FlagSource = """
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class FlagPlugin : Plugin
        {
            protected override void Apply(Context context)
                => context.Provide<IReloadableFlag>(new Flag());

            private sealed class Flag : IReloadableFlag
            {
                public bool On => true;
            }
        }
        """;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _ctx.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>
    /// F-HMR-005：枚举时刻存在、读取时刻已删的文件，`ReloadCoreAsync` 曾返回
    /// null（「已 unmount」与「成功换代」合流）→ `MountedFiles`/`FullyMounted`
    /// 虚报。修复后按 FailedFiles 记账。
    /// </summary>
    [Fact]
    public async Task Start_reports_vanished_file_as_failed_not_mounted()
    {
        var gone = Path.Combine(_dir, "gone.cs");
        var live = Path.Combine(_dir, "live.cs");
        File.WriteAllText(gone, CounterSource(1));
        File.WriteAllText(live, CounterSource(2));

        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        watcher.BeforeStartFileReadForTesting = path =>
        {
            if (Path.GetFileName(path) == "gone.cs")
            {
                File.Delete(path);   // 枚举之后、ReadAllText 之前消失
            }
            return ValueTask.CompletedTask;
        };

        var result = await watcher.StartAsync();

        var goneFull = Path.GetFullPath(gone);
        Assert.DoesNotContain(goneFull, result.MountedFiles);
        Assert.Contains(result.FailedFiles, failure => failure.File == goneFull);
        Assert.False(result.FullyMounted);
        Assert.DoesNotContain(goneFull, watcher.MountedFiles);
    }

    /// <summary>
    /// F-HMR-006：全局共享 `_dirty`+`_flush`——持续抖动的文件把计时器无限
    /// 推迟，饿死同批其他 dirty 文件。修复后 maxQuiet 封顶挂账窗口。
    /// </summary>
    [Fact]
    public async Task Flapping_file_cannot_starve_other_dirty_files()
    {
        var flapping = Path.Combine(_dir, "flapping.cs");
        var quiet = Path.Combine(_dir, "quiet.cs");
        File.WriteAllText(flapping, CounterSource(0));

        await using var watcher = new HotReloadWatcher(
            _ctx, _dir, debounce: TimeSpan.FromMilliseconds(150),
            maxQuiet: TimeSpan.FromMilliseconds(500));
        await watcher.StartAsync();

        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flap = Task.Run(async () =>
        {
            var i = 0;
            while (!stop.Task.IsCompleted)
            {
                File.WriteAllText(flapping, CounterSource(++i % 7 + 1));
                await Task.Delay(40);   // 每 40ms 一次，远小于 150ms debounce
            }
        });
        try
        {
            await File.WriteAllTextAsync(quiet, FlagSource);   // 一次写入后就等 flush
            await WaitForAsync(() => _ctx.Has<IReloadableFlag>());
        }
        finally
        {
            stop.TrySetResult();
            await flap;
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
