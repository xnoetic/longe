using System.Reflection;
using Cordis;
using Cordis.Hmr;
using Cordis.PluginLoading;
using Cordis.Scripting;
using Cordis.Supervision;

namespace Cordis.Hmr.Tests;

/// <summary>
/// 宿主侧泄漏钉子：collectible 插件把自身程序集的实例遗留在这里
/// （等价于遗留的 event delegate / timer 回调 / 静态缓存）。
/// </summary>
public static class LeakBucket
{
    public static volatile object? Pinned;
}

/// <summary>阻塞真实动态插件 apply，复现回收观察与在途更新交错。</summary>
public static class HmrApplyGate
{
    public static Func<ValueTask>? BeforeApply;
}

/// <summary>动态插件清理重试的宿主侧计数器。</summary>
public static class CleanupRetryProbe
{
    public static int SuccessfulRuns;

    public static int RetryableRuns;

    public static int PermanentRuns;

    public static Exception CreatePermanentFailure(string message)
    {
        Interlocked.Increment(ref PermanentRuns);
        return new InvalidOperationException(message);
    }

    public static void Reset()
    {
        Volatile.Write(ref SuccessfulRuns, 0);
        Volatile.Write(ref RetryableRuns, 0);
        Volatile.Write(ref PermanentRuns, 0);
    }
}

/// <summary>reconciliation 临时 apply 失败的宿主侧计数器。</summary>
public static class TransientApplyProbe
{
    public static int Attempts;
}

/// <summary>共享的第二契约：同一 context 下可与 counter 并存。</summary>
public interface IReloadableFlag
{
    bool On { get; }
}

/// <summary>
/// #171：HMR 最终收敛——observer containment、degraded start 结构化结果、
/// retired ALC 回收观察与滞留告警、cleanup integrity 的 faulted fence。
/// </summary>
public class HotReloadReliabilityTests : IAsyncLifetime
{
    private readonly Context _ctx = new();
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "longe-hmr-rel-" + Guid.NewGuid().ToString("N"));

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

    private const string BrokenSource = "public sealed class Broken { {";

    private const string FailingApplySource = """
        using Cordis;

        public sealed class FailingApplyPlugin : Plugin
        {
            protected override void Apply(Context context)
                => throw new System.InvalidOperationException("candidate apply failed");
        }
        """;

    private const string FailingCandidateCleanupSource = """
        using Cordis;

        public sealed class FailingCandidateCleanupPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.OnDispose(() =>
                    throw new System.InvalidOperationException("candidate cleanup lost"));
                throw new System.InvalidOperationException("candidate apply failed");
            }
        }
        """;

    private const string SuccessfulPreviousCleanupSource = """
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class SuccessfulPreviousCleanupPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.Provide<IReloadableCounter>(new Counter());
                context.OnDispose(() =>
                    System.Threading.Interlocked.Increment(ref CleanupRetryProbe.SuccessfulRuns));
            }

            private sealed class Counter : IReloadableCounter
            {
                public int Value => 1;
            }
        }
        """;

    private static string FailingMountedCleanupSource(string failureExpression) => $$"""
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class FailingMountedCleanupPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.Provide<IReloadableCounter>(new Counter());
                context.OnDispose(() => throw {{failureExpression}});
            }

            private sealed class Counter : IReloadableCounter
            {
                public int Value => 1;
            }
        }
        """;

    private const string RetryableCandidateCleanupSource = """
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class RetryableCandidateCleanupPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.OnDispose(() =>
                    System.Threading.Interlocked.Increment(ref CleanupRetryProbe.SuccessfulRuns));
                context.OnDispose(() =>
                {
                    if (System.Threading.Interlocked.Increment(ref CleanupRetryProbe.RetryableRuns) == 1)
                    {
                        throw new System.InvalidOperationException("candidate cleanup first attempt failed");
                    }
                });
                throw new System.InvalidOperationException("candidate apply failed");
            }
        }
        """;

    private const string RetryableMountedCleanupSource = """
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class RetryableMountedCleanupPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.Provide<IReloadableCounter>(new Counter());
                context.OnDispose(() =>
                    System.Threading.Interlocked.Increment(ref CleanupRetryProbe.SuccessfulRuns));
                context.OnDispose(() =>
                {
                    if (System.Threading.Interlocked.Increment(ref CleanupRetryProbe.RetryableRuns) == 1)
                    {
                        throw new System.InvalidOperationException("unmount cleanup first attempt failed");
                    }
                });
            }

            private sealed class Counter : IReloadableCounter
            {
                public int Value => 1;
            }
        }
        """;

    private const string PermanentMountedCleanupSource = """
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class PermanentMountedCleanupPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.Provide<IReloadableCounter>(new Counter());
                context.OnDispose(() =>
                    System.Threading.Interlocked.Increment(ref CleanupRetryProbe.SuccessfulRuns));
                context.OnDispose(() => throw CleanupRetryProbe.CreatePermanentFailure(
                    "unmount cleanup lost"));
            }

            private sealed class Counter : IReloadableCounter
            {
                public int Value => 1;
            }
        }
        """;

    // 挂起后把自身程序集的实例钉在宿主侧的版本：retired ALC 无法回收。
    private static string LeakySource(int value) => $$"""
        using Cordis;
        using Cordis.Hmr.Tests;

        public sealed class LeakyCounterPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                context.Provide<IReloadableCounter>(new Counter({{value}}));
                // 泄漏：本插件程序集的实例越过 scope 生命周期遗留在了宿主上。
                LeakBucket.Pinned = new System.Action(new Keeper().Keep);
            }

            public sealed class Keeper
            {
                public readonly System.Type Anchor = typeof(Counter);

                public readonly Counter Held = new({{value}});

                public void Keep() => System.GC.KeepAlive(Held);
            }

            public sealed class Counter(int value) : IReloadableCounter
            {
                public int Value => value;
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
        LeakBucket.Pinned = null;
        CleanupRetryProbe.Reset();
        await _ctx.DisposeAsync();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string FlagSource() => """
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

    private string WritePlugin(string name, string source)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, source);
        return path;
    }

    private async Task<ILifecycleSupervisor> MountSupervisorAsync()
    {
        await _ctx.Plugin(new LifecycleSupervisorPlugin()).Completion;
        return _ctx.Require<ILifecycleSupervisor>();
    }

    [Fact]
    public async Task Standalone_previous_script_unload_failure_is_faulted_not_recoverable()
    {
        var supervisor = await MountSupervisorAsync();
        var file = WritePlugin("unload.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.ReloadAsync(file);
        var previous = GetMountedScript(watcher, file);
        watcher.DisposeScriptForTesting = script => ReferenceEquals(script, previous)
            ? ValueTask.FromException(new InvalidOperationException("standalone unload failed"))
            : script.DisposeAsync();
        File.WriteAllText(file, Source(2));
        await watcher.ReloadAsync(file);
        watcher.DisposeScriptForTesting = null;

        Assert.True(watcher.IsFaulted);
        var incident = Assert.Single(supervisor.Snapshot().Incidents);
        Assert.Equal(LifecycleSeverity.Faulted, incident.Severity);
        Assert.Equal(file, incident.ArtifactId);
        Assert.Equal(previous.Generation, incident.ArtifactGeneration);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
        Assert.Equal(2, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Candidate_and_restore_apply_failure_fences_without_cleanup_failure()
    {
        var supervisor = await MountSupervisorAsync();
        TransientApplyProbe.Attempts = 0;
        var file = WritePlugin("double.cs", """
            public sealed class OncePlugin : Cordis.Plugin
            {
                protected override void Apply(Cordis.Context context)
                {
                    if (System.Threading.Interlocked.Increment(ref Cordis.Hmr.Tests.TransientApplyProbe.Attempts) > 1)
                        throw new System.InvalidOperationException("restore apply failed");
                }
            }
            """);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.ReloadAsync(file);
        File.WriteAllText(file, FailingApplySource);
        await watcher.ReloadAsync(file);

        Assert.True(watcher.IsFaulted);
        Assert.Empty(watcher.MountedFiles);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
        Assert.Contains(supervisor.Snapshot().Incidents, incident => incident.Severity == LifecycleSeverity.Faulted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => watcher.ReloadAsync(file).AsTask());
        Assert.Equal(2, TransientApplyProbe.Attempts);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Recoverable_requires_verified_active_last_good(bool lastGood, bool applyFailure)
    {
        var supervisor = await MountSupervisorAsync();
        var file = WritePlugin("outcome.cs", lastGood ? Source(1) : BrokenSource);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        if (lastGood) await watcher.ReloadAsync(file);
        File.WriteAllText(file, applyFailure ? FailingApplySource : BrokenSource);
        await watcher.ReloadAsync(file);
        var incident = Assert.Single(supervisor.Snapshot().Incidents,
            item => item.Source == $"hmr:{file}");
        Assert.Equal(lastGood ? LifecycleSeverity.Recoverable : LifecycleSeverity.Degraded, incident.Severity);
        if (lastGood) Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Throwing_first_error_observer_does_not_hide_the_failure()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();

        var second = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contained = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.OnError(_ctx, (_, _) => throw new InvalidOperationException("first observer broken"));
        watcher.OnError(_ctx, (_, ex) => second.TrySetResult(ex));
        _ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            if (source == $"hmr:{file}")
            {
                contained.TrySetResult(error);
            }
        });

        File.WriteAllText(file, BrokenSource);
        await watcher.ReloadAsync(file);

        // 第二个 observer 与 internal/error 都收到原始失败；last-good 仍在运行。
        Assert.NotNull(await second.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(await contained.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Throwing_observer_becomes_its_own_contained_incident()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();

        var observerFailure = new TaskCompletionSource<(Exception Failure, string Source)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.OnError(_ctx, (_, _) => throw new InvalidOperationException("observer exploded"));
        _ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            if (source.StartsWith("hmr-observer:", StringComparison.Ordinal))
            {
                observerFailure.TrySetResult((error, source));
            }
        });

        File.WriteAllText(file, BrokenSource);
        await watcher.ReloadAsync(file);

        var (failure, source) = await observerFailure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith($"hmr-observer:{file}", source);
        Assert.Contains("observer exploded", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Degraded_start_reports_initial_file_failures()
    {
        var good = WritePlugin("good.cs", Source(1));
        var broken = WritePlugin("broken.cs", BrokenSource);
        var second = WritePlugin("second-broken.cs", "public class Invalid {");
        await using var watcher = new HotReloadWatcher(_ctx, _dir);

        var result = await watcher.StartAsync();

        Assert.False(result.FullyMounted);
        Assert.Contains(Path.GetFullPath(good), result.MountedFiles);
        Assert.Equal(new[] { Path.GetFullPath(broken), Path.GetFullPath(second) }.Order(),
            result.FailedFiles.Select(failure => failure.File).Order());
        Assert.All(result.FailedFiles, failure => Assert.IsType<ScriptCompilationException>(failure.Error));
        // 已挂载的好文件照常工作。
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Start_stops_after_first_file_fences_the_operation()
    {
        WritePlugin("a-fence.cs", FailingCandidateCleanupSource);
        var later = WritePlugin("b-later.cs", FlagSource());
        var watcher = new HotReloadWatcher(_ctx, _dir);

        var result = await watcher.StartAsync();

        Assert.True(watcher.IsFaulted);
        Assert.Single(result.FailedFiles);
        Assert.DoesNotContain(Path.GetFullPath(later), result.MountedFiles);
        Assert.DoesNotContain(Path.GetFullPath(later), watcher.MountedFiles);
        Assert.False(_ctx.Has<IReloadableFlag>());
        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());
        Assert.Contains("candidate cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_and_deleted_unmount_retire_the_released_artifact(bool delete)
    {
        var file = WritePlugin("retire.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.ReloadAsync(file);

        if (delete)
        {
            File.Delete(file);
            await watcher.ReloadAsync(file);
        }
        else
        {
            await watcher.UnmountAsync(file);
        }

        Assert.Empty(watcher.MountedFiles);
        var retired = Assert.Single(watcher.RetiredAssemblies);
        Assert.Equal(Path.GetFullPath(file), retired.File);
        await AssertCollectibleAsync(retired.Context!);
    }

    [Fact]
    public async Task Background_rescan_unmount_failure_is_one_correlated_incident()
    {
        var supervisor = await MountSupervisorAsync();
        var file = WritePlugin("background-unload.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.ReloadAsync(file);
        watcher.DisposeScriptForTesting = _ => ValueTask.FromException(new InvalidOperationException("background unload"));
        File.Delete(file);
        await watcher.HandleWatcherErrorForTestingAsync(new OverflowException("rescan trigger"));
        watcher.DisposeScriptForTesting = null;
        Assert.Single(supervisor.Snapshot().Incidents, incident => incident.Severity == LifecycleSeverity.Faulted);
        Assert.Single(supervisor.Snapshot().Incidents, incident => incident.Summary == "background unload");
    }

    [Theory]
    [InlineData("UnmountFromWatcherAsync")]
    [InlineData("FlushAsync")]
    [InlineData("RenameFromWatcherAsync")]
    public async Task Background_unmount_paths_do_not_report_a_second_operation(string method)
    {
        var supervisor = await MountSupervisorAsync();
        var file = WritePlugin("background-path.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.ReloadAsync(file);
        var exact = GetMountedScript(watcher, file);
        watcher.DisposeScriptForTesting = _ => ValueTask.FromException(new InvalidOperationException("exact unload"));
        File.Delete(file);
        object?[] arguments = method switch
        {
            "UnmountFromWatcherAsync" => [file],
            "RenameFromWatcherAsync" => [file, Path.Combine(_dir, "renamed.cs")],
            _ => [],
        };
        if (method == "FlushAsync")
        {
            var dirty = (HashSet<string>)typeof(HotReloadWatcher)
                .GetField("_dirty", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(watcher)!;
            dirty.Add(file);
        }
        try
        {
            await (Task)typeof(HotReloadWatcher)
                .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(watcher, arguments)!;
            var incident = Assert.Single(supervisor.Snapshot().Incidents);
            Assert.Equal(LifecycleSeverity.Faulted, incident.Severity);
            Assert.Equal(exact.Generation, incident.ArtifactGeneration);
            Assert.Equal(file, incident.ArtifactId);
        }
        finally { watcher.DisposeScriptForTesting = null; }
    }

    [Fact]
    public async Task Mixed_rename_delete_change_rescan_leaves_only_current_owned_effects()
    {
        var first = WritePlugin("first.cs", Source(1));
        var flag = WritePlugin("flag.cs", FlagSource());
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.ReloadAsync(first);
        await watcher.ReloadAsync(flag);
        var renamed = Path.Combine(_dir, "renamed.cs");
        File.Move(first, renamed);
        File.Delete(flag);
        File.WriteAllText(renamed, Source(2));
        await watcher.HandleWatcherErrorForTestingAsync(new OverflowException("mixed rescan"));
        Assert.Equal([renamed], watcher.MountedFiles);
        Assert.Equal(2, _ctx.Require<IReloadableCounter>().Value);
        Assert.False(_ctx.Has<IReloadableFlag>());
        Assert.Equal(2, watcher.RetiredAssemblies.Count);
        File.Delete(renamed);
        await watcher.HandleWatcherErrorForTestingAsync(new OverflowException("final delete"));
        Assert.Empty(watcher.MountedFiles);
        Assert.False(_ctx.Has<IReloadableCounter>());
        Assert.Equal(3, watcher.RetiredAssemblies.Count);
    }

    [Fact]
    public async Task Failed_candidate_retires_without_retiring_restored_authority()
    {
        var file = WritePlugin("failed-retire.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.ReloadAsync(file);
        File.WriteAllText(file, FailingApplySource);
        await watcher.ReloadAsync(file);

        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
        var retired = Assert.Single(watcher.RetiredAssemblies);
        Assert.Equal(Path.GetFullPath(file), retired.File);
        await AssertCollectibleAsync(retired.Context!);
    }

    [Fact]
    public async Task Repeated_replacements_retire_and_reclaim_alcs()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir, alcGracePeriod: TimeSpan.FromSeconds(10));
        await watcher.ReloadAsync(file);

        for (var value = 2; value <= 21; value++)
        {
            File.WriteAllText(file, Source(value));
            await watcher.ReloadAsync(file);
            Assert.Equal(value, _ctx.Require<IReloadableCounter>().Value);
        }

        var retired = watcher.RetiredAssemblies;
        Assert.Equal(20, retired.Count);
        Assert.Equal(20, retired.Select(entry => entry.Generation).Distinct().Count());

        // 有界 GC 循环验证回收（生产路径靠自然 GC 观察）。
        for (var attempt = 0; attempt < 10; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (retired.All(entry => !entry.IsRetained))
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.All(retired, entry => Assert.False(entry.IsRetained));
        Assert.Equal(21, _ctx.Require<IReloadableCounter>().Value);
        await watcher.DisposeAsync();
        Assert.Equal(21, watcher.RetiredAssemblies.Count);
        await AssertCollectibleAsync(watcher.RetiredAssemblies[^1].Context);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retention_fence_prevents_inflight_candidate_or_restore_publication(bool restoring)
    {
        static string GatedSource(int value) => $$"""
            public sealed class GatedPlugin : Cordis.IPlugin
            {
                public async System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context ctx)
                {
                    if (Cordis.Hmr.Tests.HmrApplyGate.BeforeApply is { } before) await before();
                    ctx.Provide<Cordis.Hmr.Tests.IReloadableCounter>(new Counter());
                }
                private sealed class Counter : Cordis.Hmr.Tests.IReloadableCounter
                {
                    public int Value => {{value}};
                }
            }
            """;
        var file = WritePlugin("inflight.cs", restoring ? GatedSource(1) : Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir, alcGracePeriod: TimeSpan.Zero);
        ((Timer)typeof(HotReloadWatcher).GetField("_alcCheck", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!).Change(Timeout.Infinite, Timeout.Infinite);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? reload = null;
        try
        {
            await watcher.ReloadAsync(file);
            Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
            HmrApplyGate.BeforeApply = async () => { entered.TrySetResult(); await release.Task; };
            File.WriteAllText(file, restoring ? FailingApplySource : GatedSource(2));
            reload = watcher.ReloadAsync(file).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var tracker = (RetiredArtifactTracker)typeof(HotReloadWatcher)
                .GetField("_retired", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(watcher)!;
            var retired = new ScriptCompiler().Compile(Source(9), retiredArtifacts: tracker, sourceLabel: "retained-probe");
            await retired.DisposeAsync();
            watcher.CheckRetainedContexts();
            Assert.True(watcher.IsFaulted);
            release.TrySetResult();
            await reload.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(_ctx.Get<IReloadableCounter>());
            Assert.Empty(watcher.MountedFiles);
            await watcher.DisposeAsync();
            Assert.Empty(GetPendingCleanup(watcher));
            GC.KeepAlive(retired);
        }
        finally
        {
            release.TrySetResult();
            if (reload is not null) await reload;
            HmrApplyGate.BeforeApply = null;
        }
    }

    [Fact]
    public async Task Retained_alc_past_grace_emits_warning_with_generation()
    {
        var supervisor = await MountSupervisorAsync();
        var file = WritePlugin("leaky.cs", LeakySource(1));
        await using var watcher = new HotReloadWatcher(
            _ctx, _dir, alcGracePeriod: TimeSpan.FromMilliseconds(200));
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);

        var warning = new TaskCompletionSource<(string Source, string Summary)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            if (source.StartsWith("hmr-alc:", StringComparison.Ordinal))
            {
                warning.TrySetResult((source, error.Message));
            }
        });

        // 换到普通版本：leaky v1 的 ALC 因静态根滞留。
        File.WriteAllText(file, Source(2));
        await watcher.ReloadAsync(file);
        Assert.Equal(2, _ctx.Require<IReloadableCounter>().Value);

        for (var attempt = 0; attempt < 10; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            watcher.CheckRetainedContexts();
            if (warning.Task.IsCompleted)
            {
                break;
            }

            await Task.Delay(100);
        }

        var (source, summary) = await warning.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith($"hmr-alc:{file}@", source);
        Assert.Contains("still retained", summary, StringComparison.Ordinal);
        Assert.Equal(LifecycleHealthState.Faulted, supervisor.Snapshot().Health);
        var incident = Assert.Single(supervisor.Snapshot().Incidents,
            incident => incident.Source.StartsWith("hmr-alc:", StringComparison.Ordinal));
        Assert.Equal(LifecycleSeverity.Faulted, incident.Severity);
        Assert.Equal(file, incident.ArtifactId);
        Assert.Equal(1, incident.ArtifactGeneration);
        Assert.True(watcher.IsFaulted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => watcher.ReloadAsync(file).AsTask());
        // 自动文件通知可能刚退休其他 generation；只验证本次告警指向的 exact artifact。
        var retained = Assert.Single(watcher.RetiredAssemblies,
            entry => entry.File == incident.ArtifactId && entry.Generation == incident.ArtifactGeneration);
        Assert.True(retained.IsRetained);
        LeakBucket.Pinned = null;
        await AssertCollectibleAsync(retained.Context);
        Assert.Equal(RetiredArtifactState.Reclaimed, retained.State);
    }

    [Fact]
    public async Task Cleanup_integrity_failure_fences_automatic_reloads()
    {
        // v1 的 scope cleanup 永远失败：旧 handle 卸载完整性无法证明。
        var failingCleanup = """
            using Cordis;
            using Cordis.Hmr.Tests;

            public sealed class FailingCleanupPlugin : Plugin
            {
                protected override void Apply(Context context)
                {
                    context.Provide<IReloadableCounter>(new Counter(1));
                    context.OnDispose(() => throw new System.InvalidOperationException("cleanup integrity lost"));
                }

                private sealed class Counter(int value) : IReloadableCounter
                {
                    public int Value => value;
                }
            }
            """;
        var file = WritePlugin("fenced.cs", failingCleanup);
        var watcher = new HotReloadWatcher(
            _ctx, _dir, debounce: TimeSpan.FromMilliseconds(100));
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));

        File.WriteAllText(file, Source(2));
        await watcher.ReloadAsync(file);

        Assert.True(watcher.IsFaulted);
        Assert.NotNull(watcher.Fault);

        // 后续自动 reload 被拒绝：新文件不挂载，不叠加 generation。
        var other = WritePlugin("other.cs", Source(9));
        for (var i = 0; i < 20 && !watcher.MountedFiles.Contains(Path.GetFullPath(other)); i++)
        {
            await Task.Delay(100);
        }

        Assert.DoesNotContain(Path.GetFullPath(other), watcher.MountedFiles);

        // faulted watcher 的最终 Dispose 仍如实聚合清理失败，不静默吞掉。
        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());
        Assert.Contains("cleanup integrity lost", disposalFailure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_candidate_apply_cleanup_fences_and_final_dispose_retries_exact_owner()
    {
        var file = WritePlugin("candidate.cs", FailingCandidateCleanupSource);
        var watcher = new HotReloadWatcher(_ctx, _dir);

        var start = await watcher.StartAsync();

        var failure = Assert.Single(start.FailedFiles).Error;
        Assert.True(watcher.IsFaulted);
        Assert.Same(failure, watcher.Fault);
        Assert.Contains("candidate apply failed", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("candidate cleanup lost", failure.ToString(), StringComparison.Ordinal);

        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());
        Assert.Contains("candidate cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
        var pendingCleanup = (System.Collections.ICollection)typeof(HotReloadWatcher)
            .GetField("_pendingCleanup", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        Assert.Single(pendingCleanup.Cast<object>());
    }

    [Fact]
    public async Task Final_dispose_retries_only_failed_candidate_cleanup_residue()
    {
        CleanupRetryProbe.Reset();
        WritePlugin("candidate-retry.cs", RetryableCandidateCleanupSource);
        var watcher = new HotReloadWatcher(_ctx, _dir);

        var start = await watcher.StartAsync();

        Assert.False(start.FullyMounted);
        Assert.True(watcher.IsFaulted);
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.RetryableRuns));

        await watcher.DisposeAsync();

        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(2, Volatile.Read(ref CleanupRetryProbe.RetryableRuns));
    }

    [Fact]
    public async Task Candidate_cleanup_failure_retires_previous_script_and_keeps_candidate_fenced()
    {
        var file = WritePlugin("restore.cs", Source(1));
        var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));

        File.WriteAllText(file, FailingCandidateCleanupSource);
        await watcher.ReloadAsync(file);

        Assert.True(watcher.IsFaulted);
        Assert.DoesNotContain(Path.GetFullPath(file), watcher.MountedFiles);
        Assert.False(_ctx.Has<IReloadableCounter>());
        Assert.Contains("candidate apply failed", watcher.Fault!.ToString(), StringComparison.Ordinal);
        Assert.Contains("candidate cleanup lost", watcher.Fault.ToString(), StringComparison.Ordinal);

        var other = WritePlugin("after-fence.cs", FlagSource());
        await Task.Delay(300);
        Assert.DoesNotContain(Path.GetFullPath(other), watcher.MountedFiles);

        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());
        Assert.Contains("candidate cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
        var previousContext = Assert.Single(
            watcher.RetiredAssemblies,
            retired => retired.File == Path.GetFullPath(file)).Context!;
        await AssertCollectibleAsync(previousContext);
    }

    [Fact]
    public async Task Previous_script_dispose_retry_succeeds_without_replaying_clean_handle_cleanup()
    {
        CleanupRetryProbe.Reset();
        var file = WritePlugin("previous-script-retry.cs", SuccessfulPreviousCleanupSource);
        var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));
        var previousScript = GetMountedScript(watcher, file);
        var disposeAttempts = 0;
        watcher.DisposeScriptForTesting = script =>
        {
            if (ReferenceEquals(script, previousScript))
            {
                var attempt = Interlocked.Increment(ref disposeAttempts);
                if (attempt == 1)
                {
                    return ValueTask.FromException(
                        new InvalidOperationException("previous script cleanup first attempt failed"));
                }
            }

            return script.DisposeAsync();
        };

        File.WriteAllText(file, FailingCandidateCleanupSource);
        await watcher.ReloadAsync(file);

        Assert.True(watcher.IsFaulted);
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(1, disposeAttempts);
        Assert.Equal(2, GetPendingCleanup(watcher).Length);
        Assert.Contains(GetPendingCleanup(watcher), pending => PendingOwnsScript(pending, previousScript));
        Assert.DoesNotContain(
            watcher.RetiredAssemblies,
            retired => retired.File == Path.GetFullPath(file));

        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());

        Assert.Contains("candidate cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(2, disposeAttempts);
        Assert.Single(
            watcher.RetiredAssemblies,
            retired => retired.File == Path.GetFullPath(file));
        Assert.DoesNotContain(GetPendingCleanup(watcher), pending => PendingOwnsScript(pending, previousScript));
    }

    [Fact]
    public async Task Permanent_previous_script_dispose_failure_remains_owned_without_replaying_handle_cleanup()
    {
        CleanupRetryProbe.Reset();
        var file = WritePlugin("previous-script-permanent.cs", SuccessfulPreviousCleanupSource);
        var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));
        var previousScript = GetMountedScript(watcher, file);
        var disposeAttempts = 0;
        watcher.DisposeScriptForTesting = script =>
        {
            if (ReferenceEquals(script, previousScript))
            {
                Interlocked.Increment(ref disposeAttempts);
                return ValueTask.FromException(
                    new InvalidOperationException("previous script cleanup lost"));
            }

            return script.DisposeAsync();
        };

        File.WriteAllText(file, FailingCandidateCleanupSource);
        await watcher.ReloadAsync(file);

        Assert.True(watcher.IsFaulted);
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(1, disposeAttempts);
        Assert.Contains(GetPendingCleanup(watcher), pending => PendingOwnsScript(pending, previousScript));

        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());

        Assert.Contains("previous script cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(2, disposeAttempts);
        Assert.DoesNotContain(
            watcher.RetiredAssemblies,
            retired => retired.File == Path.GetFullPath(file));
        Assert.Contains(GetPendingCleanup(watcher), pending => PendingOwnsScript(pending, previousScript));
    }

    [Fact]
    public async Task Failed_unmount_final_dispose_retries_exact_cleanup_residue_once()
    {
        CleanupRetryProbe.Reset();
        var file = WritePlugin("unmount-retry.cs", RetryableMountedCleanupSource);
        var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));

        var failure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.UnmountAsync(file).AsTask());

        Assert.Contains("unmount cleanup first attempt failed", failure.ToString(), StringComparison.Ordinal);
        Assert.True(watcher.IsFaulted);
        Assert.Contains(Path.GetFullPath(file), watcher.MountedFiles);
        Assert.False(_ctx.Has<IReloadableCounter>());
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.RetryableRuns));

        await watcher.DisposeAsync();

        Assert.False(_ctx.Has<IReloadableCounter>());
        Assert.Empty(watcher.MountedFiles);
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(2, Volatile.Read(ref CleanupRetryProbe.RetryableRuns));
    }

    [Fact]
    public async Task Permanent_failed_unmount_final_dispose_fails_closed_without_replaying_successes()
    {
        CleanupRetryProbe.Reset();
        var file = WritePlugin("unmount-permanent.cs", PermanentMountedCleanupSource);
        var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));

        var failure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.UnmountAsync(file).AsTask());

        Assert.Contains("unmount cleanup lost", failure.ToString(), StringComparison.Ordinal);
        Assert.True(watcher.IsFaulted);
        Assert.Contains(Path.GetFullPath(file), watcher.MountedFiles);
        Assert.False(_ctx.Has<IReloadableCounter>());
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.PermanentRuns));

        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());

        Assert.Contains("unmount cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(file), watcher.MountedFiles);
        Assert.Equal(1, Volatile.Read(ref CleanupRetryProbe.SuccessfulRuns));
        Assert.Equal(2, Volatile.Read(ref CleanupRetryProbe.PermanentRuns));
        Assert.DoesNotContain(
            watcher.RetiredAssemblies,
            retired => retired.File == Path.GetFullPath(file));
        var pendingCleanup = (System.Collections.ICollection)typeof(HotReloadWatcher)
            .GetField("_pendingCleanup", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        Assert.Single(pendingCleanup.Cast<object>());
    }

    [Fact]
    public async Task Active_handle_operation_cancellation_is_a_cleanup_integrity_failure()
    {
        var source = FailingMountedCleanupSource(
            "new System.OperationCanceledException(\"cleanup cancellation is not proof\")");
        var file = WritePlugin("canceled-cleanup.cs", source);
        var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.True(start.FullyMounted,
            "initial mount failed: " + string.Join("; ", start.FailedFiles.Select(f => f.Error.Message)));

        File.WriteAllText(file, Source(2));
        await watcher.ReloadAsync(file);

        Assert.True(watcher.IsFaulted);
        Assert.Contains("cleanup cancellation is not proof", watcher.Fault!.ToString(), StringComparison.Ordinal);
        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());
        Assert.Contains("cleanup cancellation is not proof", disposalFailure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Overflow_reloads_an_already_mounted_file_after_lost_change_event()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);

        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;
        File.WriteAllText(file, Source(2));
        typeof(HotReloadWatcher)
            .GetMethod("OnWatcherError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(watcher, [null!, new ErrorEventArgs(new OverflowException("buffer overflow"))]);

        await WaitForAsync(() => _ctx.Get<IReloadableCounter>()?.Value == 2);
        Assert.Equal(2, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Overflow_repeats_until_content_snapshot_is_stable_without_dirty_events()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);

        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;
        var rewrites = 0;
        watcher.AfterReconciliationReloadForTesting = path =>
        {
            if (path == file && Interlocked.Exchange(ref rewrites, 1) == 0)
            {
                File.WriteAllText(file, Source(3));
            }

            return ValueTask.CompletedTask;
        };

        File.WriteAllText(file, Source(2));
        await watcher.HandleWatcherErrorForTestingAsync(new OverflowException("buffer overflow"));

        Assert.Equal(1, rewrites);
        Assert.Equal(Source(3), File.ReadAllText(file));
        Assert.Equal(3, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Reconciliation_compiles_the_content_captured_by_its_snapshot()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;

        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.AfterReconciliationSnapshotForTesting = async path =>
        {
            if (path == file)
            {
                captured.TrySetResult();
                await release.Task;
            }
        };

        var originalTimestamp = File.GetLastWriteTimeUtc(file);
        var reconciliation = watcher.HandleWatcherErrorForTestingAsync(
            new OverflowException("buffer overflow")).AsTask();
        await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
        File.WriteAllText(file, Source(2));
        File.WriteAllText(file, Source(1));
        File.SetLastWriteTimeUtc(file, originalTimestamp);
        release.TrySetResult();
        await reconciliation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Reconciliation_retries_a_transient_reload_failure_without_watcher_events()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;

        var attempts = 0;
        watcher.BeforeReconciliationReloadForTesting = path =>
        {
            if (path == file && Interlocked.Increment(ref attempts) == 1)
            {
                File.WriteAllText(file, BrokenSource);
            }
            else if (path == file)
            {
                File.WriteAllText(file, Source(2));
            }

            return ValueTask.CompletedTask;
        };

        File.WriteAllText(file, Source(2));
        await watcher.HandleWatcherErrorForTestingAsync(new OverflowException("buffer overflow"));

        Assert.Equal(2, attempts);
        Assert.Equal(2, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Reconciliation_stops_before_later_files_after_faulted_reload()
    {
        var first = WritePlugin("a-first.cs", FlagSource());
        var later = WritePlugin("b-later.cs", Source(2));
        var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;
        var visited = new List<string>();
        watcher.BeforeReconciliationReloadForTesting = path =>
        {
            visited.Add(path);
            if (path == first)
            {
                File.WriteAllText(path, FailingCandidateCleanupSource);
            }

            return ValueTask.CompletedTask;
        };

        await watcher.HandleWatcherErrorForTestingAsync(new OverflowException("buffer overflow"));

        Assert.True(watcher.IsFaulted);
        Assert.Equal([Path.GetFullPath(first)], visited);
        Assert.Contains(Path.GetFullPath(later), watcher.MountedFiles);
        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());
        Assert.Contains("candidate cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Faulted_watcher_rejects_manual_reload_and_restart()
    {
        var file = WritePlugin("faulted.cs", FailingCandidateCleanupSource);
        var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.False(start.FullyMounted);
        Assert.True(watcher.IsFaulted);

        File.WriteAllText(file, Source(9));
        var reloadFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => watcher.ReloadAsync(file).AsTask());
        var restartFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => watcher.StartAsync().AsTask());

        Assert.Contains("dispose", reloadFailure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rebuild", reloadFailure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dispose", restartFailure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(_ctx.Has<IReloadableCounter>());
        Assert.Empty(watcher.MountedFiles);
        var disposalFailure = await Assert.ThrowsAnyAsync<AggregateException>(
            () => watcher.DisposeAsync().AsTask());
        Assert.Contains("candidate cleanup lost", disposalFailure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispose_drains_an_operation_accepted_before_the_gate_closed()
    {
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        watcher.BeforeBackgroundOperationStartForTesting = () =>
        {
            accepted.TrySetResult();
            return new ValueTask(release.Task);
        };

        var operation = watcher.AcceptBackgroundOperationForTesting(() =>
        {
            settled.TrySetResult();
            return Task.CompletedTask;
        });
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposal = watcher.DisposeAsync().AsTask();
        await Task.Delay(100);
        Assert.False(disposal.IsCompleted);

        release.TrySetResult();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(settled.Task.IsCompletedSuccessfully);
        Assert.False(await watcher.AcceptBackgroundOperationForTesting(() => Task.CompletedTask));
    }

    [Fact]
    public async Task Reconciliation_completion_waits_for_service_after_mounted_bookkeeping_window()
    {
        const string gatedFlagSource = """
            public sealed class GatedFlagPlugin : Cordis.IPlugin
            {
                public async System.Threading.Tasks.ValueTask ApplyAsync(Cordis.Context ctx)
                {
                    if (Cordis.Hmr.Tests.HmrApplyGate.BeforeApply is { } before) await before();
                    ctx.Provide<Cordis.Hmr.Tests.IReloadableFlag>(new Flag());
                }
                private sealed class Flag : Cordis.Hmr.Tests.IReloadableFlag
                {
                    public bool On => true;
                }
            }
            """;
        var file = WritePlugin("flag.cs", gatedFlagSource);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        await watcher.StartAsync();
        Assert.True(_ctx.Require<IReloadableFlag>().On);
        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? reconciliation = null;
        try
        {
            HmrApplyGate.BeforeApply = async () => { entered.TrySetResult(); await release.Task; };
            reconciliation = watcher.HandleWatcherErrorForTestingAsync(
                new OverflowException("buffer overflow")).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 旧簿记键在 replacement apply 期间仍可见，不能充当服务就绪屏障。
            Assert.Contains(Path.GetFullPath(file), watcher.MountedFiles);
            Assert.Null(_ctx.Get<IReloadableFlag>());
            Assert.False(reconciliation.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            try
            {
                if (reconciliation is not null) await reconciliation;
            }
            finally
            {
                HmrApplyGate.BeforeApply = null;
            }
        }

        Assert.True(_ctx.Require<IReloadableFlag>().On);
        Assert.Equal([Path.GetFullPath(file)], watcher.MountedFiles);
    }

    [Fact]
    public async Task Overflow_error_triggers_reconciliation_converging_to_disk()
    {
        var file = WritePlugin("counter.cs", Source(1));
        await using var watcher = new HotReloadWatcher(
            _ctx, _dir, debounce: TimeSpan.FromMilliseconds(100));
        await watcher.StartAsync();
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);

        // 关闭 FSW 只模拟 overflow 丢事件；真实 OnWatcherError 入口由
        // Overflow_reloads_an_already_mounted_file_after_lost_change_event 覆盖。
        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = 0;
        string? added = null;
        Task? reconciliation = null;
        try
        {
            watcher.AfterReconciliationSnapshotForTesting = async path =>
            {
                if (path == Path.GetFullPath(file) && Interlocked.Increment(ref snapshots) == 1)
                {
                    captured.TrySetResult();
                    await release.Task;
                }
            };
            reconciliation = watcher.HandleWatcherErrorForTestingAsync(
                new OverflowException("buffer overflow")).AsTask();
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // 在首轮扫描已经捕获 counter 后造出漂移，必须由后续扫描发现。
            added = WritePlugin("added.cs", FlagSource());
            release.TrySetResult();
            await reconciliation.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
            try
            {
                if (reconciliation is not null) await reconciliation;
            }
            finally
            {
                watcher.AfterReconciliationSnapshotForTesting = null;
            }
        }

        Assert.NotNull(added);
        Assert.Equal(new[] { Path.GetFullPath(file), Path.GetFullPath(added) }.OrderBy(x => x),
            watcher.MountedFiles.OrderBy(x => x));
        Assert.True(_ctx.Require<IReloadableFlag>().On);
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
    }

    [Fact]
    public async Task Reconciliation_stops_retrying_a_permanently_failing_source()
    {
        var good = WritePlugin("counter.cs", Source(1));
        WritePlugin("broken.cs", BrokenSource);
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        var start = await watcher.StartAsync();
        Assert.False(start.FullyMounted);
        Assert.False(watcher.IsFaulted);

        var fileWatcher = (FileSystemWatcher)typeof(HotReloadWatcher)
            .GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        fileWatcher.EnableRaisingEvents = false;

        var rounds = 0;
        watcher.AfterReconciliationReloadForTesting = path =>
        {
            if (path == Path.GetFullPath(good))
            {
                Interlocked.Increment(ref rounds);
            }

            return ValueTask.CompletedTask;
        };

        // 稳定内容上的永久失败必须终止重扫，不能让 reconciliation 无界自旋。
        await watcher.HandleWatcherErrorForTestingAsync(new OverflowException("buffer overflow"))
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30));

        // 稳定轮的预算是 3；漂移轮会重置预算，所以上界留出停机前残留 watcher
        // 事件的余量。修复前这里不是「轮数偏大」而是永不返回（10 秒 23 轮且仍在涨），
        // 上面的 WaitAsync 才是主判据。
        Assert.InRange(Volatile.Read(ref rounds), 1, 10);
        // 单文件编译失败仍是 degraded：健康的一半继续服务，watcher 不被 fenced。
        Assert.False(watcher.IsFaulted);
        Assert.Contains(Path.GetFullPath(good), watcher.MountedFiles);
        Assert.Equal(1, _ctx.Require<IReloadableCounter>().Value);
    }

    private static CompiledScript GetMountedScript(HotReloadWatcher watcher, string file)
    {
        var mounted = (System.Collections.IDictionary)typeof(HotReloadWatcher)
            .GetField("_mounted", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher)!;
        var entry = mounted[Path.GetFullPath(file)]!;
        return (CompiledScript)entry.GetType().GetProperty("Script")!.GetValue(entry)!;
    }

    private static object[] GetPendingCleanup(HotReloadWatcher watcher)
        => ((System.Collections.ICollection)typeof(HotReloadWatcher)
                .GetField("_pendingCleanup", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(watcher)!)
            .Cast<object>()
            .ToArray();

    private static bool PendingOwnsScript(object pending, CompiledScript script)
        => ReferenceEquals(
            pending.GetType().GetProperty("Script")!.GetValue(pending),
            script);

    private static async Task AssertCollectibleAsync(WeakReference context)
    {
        for (var attempt = 0; context.IsAlive && attempt < 100; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Yield();
        }

        Assert.False(context.IsAlive);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; !condition() && i < 100; i++)
        {
            await Task.Delay(100);
        }

        Assert.True(condition(), "Condition was not met within the timeout.");
    }
}
