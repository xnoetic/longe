using Cordis;
using Cordis.Hmr;

namespace Cordis.Hmr.Tests;

/// <summary>Shared service contract visible to both the test assembly and compiled scripts.</summary>
public interface IReloadableCounter
{
    int Value { get; }
}

/// <summary>候选脚本清理重试的宿主侧计数器（HMR 隔离恢复用例）。</summary>
public static class HmrCandidateCleanupProbe
{
    public static int Attempts;

    public static void Reset() => Volatile.Write(ref Attempts, 0);

    public static void FailFirstAttempt()
    {
        if (Interlocked.Increment(ref Attempts) == 1)
        {
            throw new InvalidOperationException("candidate cleanup first attempt failed");
        }
    }
}

public class HotReloadWatcherTests : IAsyncLifetime
{
    private readonly Context _ctx = new();
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "longe-hmr-tests-" + Guid.NewGuid().ToString("N"));

    private static string Source(int value) => $$"""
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

    private const string FailingSource = """
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class FailingPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.Provide<IReloadableCounter>(new Counter());
                throw new System.InvalidOperationException("apply failed");
            }

            private sealed class Counter : IReloadableCounter
            {
                public int Value => 99;
            }
        }
        """;

    private const string FailingCleanupSource = """
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class FailingCleanupPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.OnDispose(HmrCandidateCleanupProbe.FailFirstAttempt);
                throw new System.InvalidOperationException("candidate apply failed");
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
        Directory.Delete(_dir, recursive: true);
    }

    private string WritePlugin(string name, int value)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, Source(value));
        return path;
    }

    [Fact]
    public async Task Start_rejects_duplicate_service_providers()
    {
        WritePlugin("a.cs", 1);
        WritePlugin("b.cs", 2);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        Exception? reported = null;
        watcher.OnError(_ctx, (_, ex) => reported = ex);

        await watcher.StartAsync();

        Assert.Single(watcher.MountedFiles);
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
        Assert.IsType<PluginApplyException>(reported);
    }

    [Fact]
    public async Task Failed_start_does_not_leave_the_watcher_running()
    {
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        Directory.Delete(_dir);

        await Assert.ThrowsAnyAsync<Exception>(() => watcher.StartAsync().AsTask());

        Assert.False(watcher.IsRunning);
        Directory.CreateDirectory(_dir);
    }

    [Fact]
    public async Task Reload_swaps_the_mounted_plugin()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);

        File.WriteAllText(file, Source(2));
        await watcher.ReloadAsync(file);

        Assert.Equal(2, _ctx.Require<IReloadableCounter>().Value);
        Assert.Single(watcher.MountedFiles);
    }

    [Fact]
    public async Task Broken_source_keeps_the_previous_version_and_reports()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();

        Exception? reported = null;
        var contained = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.OnError(_ctx, (_, ex) => reported = ex);
        _ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) =>
            throw new InvalidOperationException("broken error observer"));
        _ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            if (source == $"hmr:{file}")
            {
                contained.TrySetResult(error);
            }
        });
        File.WriteAllText(file, "public sealed class Broken { {");
        await watcher.ReloadAsync(file);

        Assert.NotNull(reported);
        Assert.IsType<Cordis.Scripting.ScriptCompilationException>(reported);
        Assert.Same(reported, await contained.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value); // previous version still mounted
    }

    [Fact]
    public async Task Failing_apply_keeps_the_previous_version_and_reports()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();

        Exception? reported = null;
        watcher.OnError(_ctx, (_, ex) => reported = ex);
        File.WriteAllText(file, FailingSource);
        await watcher.ReloadAsync(file);

        Assert.IsType<PluginApplyException>(reported);
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
        Assert.Single(watcher.MountedFiles);
    }

    [Fact]
    public async Task Failed_candidate_with_clean_cleanup_reports_restored_last_good()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        var mountedGeneration = Assert.Single(watcher.Snapshot().Files).Generation;
        var facts = new List<HotReloadFact>();
        _ctx.On<HotReloadFact>(HotReloadEvents.Reload, facts.Add);

        File.WriteAllText(file, FailingSource);
        await watcher.ReloadAsync(file);

        // 旧版已恢复：操作行收到 RestoredLastGood 并绑定旧脚本代号，而不是隔离故障。
        var fact = Assert.Single(facts);
        Assert.Equal(HotReloadOutcome.RestoredLastGood, fact.Outcome);
        Assert.Equal(Path.GetFullPath(file), fact.File);
        Assert.Equal(mountedGeneration, fact.Generation);
        Assert.Contains("apply failed", fact.Failure, StringComparison.Ordinal);
        Assert.False(watcher.IsFaulted);
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Isolated_candidate_cleanup_failure_is_flagged_and_recovers_after_targeted_cleanup()
    {
        HmrCandidateCleanupProbe.Reset();
        var file = WritePlugin("counter.cs", 1);
        var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        var facts = new List<HotReloadFact>();
        _ctx.On<HotReloadFact>(HotReloadEvents.Reload, facts.Add);

        File.WriteAllText(file, FailingCleanupSource);
        await watcher.ReloadAsync(file);

        // 候选清理失败：脚本被隔离，事实没有可用代号，故障记录同时保留 apply 与清理两个阶段。
        var fact = Assert.Single(facts);
        Assert.Equal(HotReloadOutcome.ApplyFailed, fact.Outcome);
        Assert.Null(fact.Generation);
        Assert.Equal(Path.GetFullPath(file), fact.File);
        Assert.Contains("candidate apply failed", fact.Failure, StringComparison.Ordinal);
        Assert.True(watcher.IsFaulted);
        Assert.Contains("candidate apply failed", watcher.Fault!.ToString(), StringComparison.Ordinal);
        Assert.Contains(
            "candidate cleanup first attempt failed", watcher.Fault.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetFullPath(file), watcher.MountedFiles);
        Assert.False(_ctx.Has<IReloadableCounter>());
        // 隔离期间不接受该脚本的新一代。
        await Assert.ThrowsAsync<InvalidOperationException>(() => watcher.ReloadAsync(file).AsTask());

        // 维护宿主的残留清理入口：dispose 重试候选 handle 的清理并结算隔离状态。
        await watcher.DisposeAsync();
        Assert.Equal(2, Volatile.Read(ref HmrCandidateCleanupProbe.Attempts));

        // 只有上一代的残留清理完成后，才能在同一 context 上重新公布该脚本。
        File.WriteAllText(file, Source(2));
        await using var rebuilt = new HotReloadWatcher(_ctx, _dir);
        var start = await rebuilt.StartAsync();
        Assert.True(start.FullyMounted,
            "rebuilt watcher failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));
        Assert.False(rebuilt.IsFaulted);
        Assert.Equal(2, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Unmount_removes_the_plugin_and_its_service()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();

        await watcher.UnmountAsync(file);

        Assert.False(_ctx.Has<IReloadableCounter>());
        Assert.Empty(watcher.MountedFiles);
    }

    [Fact]
    public async Task File_changes_are_picked_up_by_the_watcher()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(_ctx, _dir, debounce: TimeSpan.FromMilliseconds(100));
        await watcher.StartAsync();
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);

        File.WriteAllText(file, Source(3));

        await WaitForAsync(() => _ctx.Get<IReloadableCounter>()?.Value == 3);
        Assert.Equal(3, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Delete_after_change_does_not_reload_the_missing_file()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(
            _ctx, _dir, debounce: TimeSpan.FromMilliseconds(300));
        await watcher.StartAsync();
        var errors = new List<Exception>();
        watcher.OnError(_ctx, (_, ex) => errors.Add(ex));

        File.WriteAllText(file, Source(2));
        File.Delete(file);

        await WaitForAsync(() => watcher.MountedFiles.Count == 0);
        await Task.Delay(500);
        Assert.Empty(errors);
        Assert.False(_ctx.Has<IReloadableCounter>());
    }

    [Fact]
    public async Task Rename_away_from_cs_unmounts_without_reloading_the_new_path()
    {
        var file = WritePlugin("counter.cs", 1);
        await using var watcher = new HotReloadWatcher(
            _ctx, _dir, debounce: TimeSpan.FromMilliseconds(100));
        await watcher.StartAsync();
        var errors = new List<Exception>();
        watcher.OnError(_ctx, (_, ex) => errors.Add(ex));

        File.Move(file, Path.Combine(_dir, "counter.txt"));

        await WaitForAsync(() => watcher.MountedFiles.Count == 0);
        await Task.Delay(300);
        Assert.Empty(errors);
        Assert.False(_ctx.Has<IReloadableCounter>());
    }

    [Fact]
    public async Task Snapshot_projects_mounted_files_backlog_and_convergence()
    {
        var file = WritePlugin("counter.cs", 1);
        // 一分钟 debounce：文件事件进 dirty 队列后断言窗口内不会被 flush 掉。
        await using var watcher = new HotReloadWatcher(_ctx, _dir, debounce: TimeSpan.FromMinutes(1));

        var idle = watcher.Snapshot();
        Assert.False(idle.Running);
        Assert.False(idle.Faulted);
        Assert.Null(idle.Fault);
        Assert.True(idle.Converged);
        Assert.Empty(idle.Files);
        Assert.Equal(TimeSpan.FromMinutes(1), idle.RetentionGracePeriod);

        await watcher.StartAsync();
        var mounted = watcher.Snapshot();
        Assert.True(mounted.Running);
        Assert.False(mounted.Faulted);
        Assert.True(mounted.Converged);
        Assert.Equal(0, mounted.PendingFiles);
        Assert.Equal(0, mounted.PendingCleanups);
        var entry = Assert.Single(mounted.Files);
        Assert.Equal(Path.GetFullPath(file), entry.File);
        Assert.True(entry.Active);
        Assert.True(entry.Generation >= 1);

        // 真实文件事件进入 dirty backlog：PendingFiles 反映排队数且 Converged 变 false。
        File.WriteAllText(file, Source(2));
        await WaitForAsync(() => watcher.Snapshot().PendingFiles == 1);
        var dirty = watcher.Snapshot();
        Assert.Equal(1, dirty.PendingFiles);
        Assert.False(dirty.Converged);
        Assert.Single(dirty.Files);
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
