using Cordis;

namespace Cordis.Tests;

/// <summary>
/// #172：root ready 生命周期的原子启动状态机——并发幂等、单一权威结果、
/// service 注册无丢事件窗口、fail-sticky 失败与 fail loud 登记。
/// </summary>
public class ContextStartupTests
{
    [Fact]
    public async Task Concurrent_start_calls_emit_ready_once_and_share_outcome()
    {
        await using var ctx = new Context();
        var readyCount = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On(LifecycleEvents.Ready, async () =>
        {
            Interlocked.Increment(ref readyCount);
            await release.Task;
        });

        var calls = Enumerable.Range(0, 100)
            .Select(_ => ctx.StartAsync().AsTask())
            .ToArray();
        Assert.All(calls, call => Assert.False(call.IsCompleted));
        Assert.Equal(ContextStartupPhase.Starting, ctx.StartupPhase);
        release.SetResult();
        await Task.WhenAll(calls);

        Assert.Equal(1, readyCount);
        Assert.Equal(ContextStartupPhase.Ready, ctx.StartupPhase);
        Assert.True(ctx.IsReady);
    }

    [Fact]
    public async Task Ready_callback_blocking_makes_later_start_join_instead_of_returning_early()
    {
        await using var ctx = new Context();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = ctx.RunWhenReady(async () =>
        {
            await gate.Task;
            callbackFinished.TrySetResult();
        });

        var first = ctx.StartAsync().AsTask();
        Assert.NotEqual(TaskStatus.RanToCompletion, first.Status);

        var second = ctx.StartAsync().AsTask();
        Assert.False(second.IsCompleted);
        gate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await callbackFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(ctx.IsReady);
    }

    [Fact]
    public async Task Ready_callback_failure_fails_startup_stickily()
    {
        await using var ctx = new Context();
        var failure = new InvalidOperationException("boot failed");
        _ = ctx.RunWhenReady(() => ValueTask.FromException(failure));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.StartAsync().AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.StartAsync().AsTask());

        Assert.Equal(ContextStartupPhase.Failed, ctx.StartupPhase);
        Assert.False(ctx.IsReady);
    }

    [Fact]
    public async Task Startup_failure_reaches_internal_error_and_alarm_observer_cannot_change_outcome()
    {
        await using var ctx = new Context();
        var failure = new InvalidOperationException("boot failed");
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) => throw new InvalidOperationException("broken alarm observer"));
        ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            if (source == "cordis/startup")
            {
                observed.TrySetResult(error);
            }
        });

        _ = ctx.RunWhenReady(() => ValueTask.FromException(failure));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.StartAsync().AsTask());

        Assert.Same(failure, await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ContextStartupPhase.Failed, ctx.StartupPhase);
    }

    [Fact]
    public async Task Service_construction_racing_start_starts_exactly_once()
    {
        // 屏障确定性复现：service 构造读取 ready 状态与 StartAsync 发布
        // ready 并发交错。旧实现里 service 可能永远不启动。
        for (var round = 0; round < 20; round++)
        {
            await using var ctx = new Context();
            var fork = ctx.Fork();
            var barrier = new Barrier(2);
            CountingService? service = null;
            var constructor = Task.Run(() =>
            {
                barrier.SignalAndWait();
                service = new CountingService(fork);
            });
            var starter = Task.Run(async () =>
            {
                barrier.SignalAndWait();
                await ctx.StartAsync();
            });

            await Task.WhenAll(constructor, starter);

            Assert.NotNull(service);
            await service!.Started.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, service.StartCount);
        }
    }

    [Fact]
    public async Task Service_created_during_starting_window_joins_the_same_drain()
    {
        await using var ctx = new Context();
        var firstCallbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 先登记一个阻塞回调，制造 Starting 窗口。
        _ = ctx.RunWhenReady(async () =>
        {
            firstCallbackEntered.TrySetResult();
            await release.Task;
        });

        var start = ctx.StartAsync().AsTask();
        await firstCallbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Starting 窗口内新建的 service 必须纳入同一个 drain（或立即路径），
        // 无论哪种交错都恰好启动一次。
        var fork = ctx.Fork();
        var service = new CountingService(fork);
        release.TrySetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, service.StartCount);
        Assert.True(ctx.IsReady);
    }

    [Fact]
    public async Task Service_owner_disposed_before_ready_never_starts()
    {
        await using var ctx = new Context();
        var fork = ctx.Fork();
        var service = new CountingService(fork);
        await fork.Scope.DisposeAsync();

        await ctx.StartAsync();

        Assert.Equal(0, service.StartCount);
        Assert.True(service.Stopped);
    }

    [Fact]
    public async Task Sequential_start_keeps_idempotent_semantics()
    {
        await using var ctx = new Context();
        var ready = 0;
        ctx.On(LifecycleEvents.Ready, () => ready++);

        await ctx.StartAsync();
        await ctx.StartAsync();

        Assert.Equal(1, ready);
    }

    [Fact]
    public async Task Registration_after_failed_startup_fails_loud()
    {
        await using var ctx = new Context();
        var failure = new InvalidOperationException("boot failed");
        _ = ctx.RunWhenReady(() => ValueTask.FromException(failure));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.StartAsync().AsTask());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ctx.RunWhenReady(() => ValueTask.CompletedTask).AsTask());
    }

    [Fact]
    public async Task Root_disposal_fails_inflight_startup_and_waits_for_the_running_drain()
    {
        var ctx = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On<Context>(LifecycleEvents.Ready, async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        });

        var startup = ctx.StartAsync().AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = ctx.DisposeAsync().AsTask();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => startup.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ContextStartupPhase.Disposing, ctx.StartupPhase);
        Assert.False(ctx.IsReady);
        Assert.False(disposal.IsCompleted);

        release.TrySetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ContextStartupPhase.Disposed, ctx.StartupPhase);
    }

    [Fact]
    public async Task Starting_callback_claimed_before_owner_disposal_settles_before_stop()
    {
        await using var ctx = new Context();
        var owner = ctx.Fork();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = false;
        var stopped = false;
        var startupWork = owner.RunWhenReady(async () =>
        {
            entered.TrySetResult();
            await release.Task;
            callbackFinished = true;
        }).AsTask();
        owner.OnDispose(() => stopped = true);

        var startup = ctx.StartAsync().AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = owner.DisposeAsync().AsTask();

        Assert.False(stopped);
        Assert.False(disposal.IsCompleted);
        release.TrySetResult();

        await Task.WhenAll(startupWork, startup, disposal).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(callbackFinished);
        Assert.True(stopped);
    }

    [Fact]
    public async Task Ready_callback_claimed_before_owner_disposal_settles_before_stop()
    {
        await using var ctx = new Context();
        await ctx.StartAsync();
        var owner = ctx.Fork();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = false;
        var stopped = false;
        var startupWork = owner.RunWhenReady(async () =>
        {
            entered.TrySetResult();
            await release.Task;
            callbackFinished = true;
        }).AsTask();
        owner.OnDispose(() => stopped = true);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = owner.DisposeAsync().AsTask();

        Assert.False(stopped);
        Assert.False(disposal.IsCompleted);
        release.TrySetResult();

        await Task.WhenAll(startupWork, disposal).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(callbackFinished);
        Assert.True(stopped);
    }

    [Fact]
    public async Task Ready_service_installs_stop_owner_before_start_can_trigger_disposal()
    {
        await using var ctx = new Context();
        await ctx.StartAsync();
        var owner = ctx.Fork();

        var service = new SelfDisposingService(owner);
        await owner.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, service.StartCount);
        Assert.Equal(1, service.StopCount);
    }

    [Fact]
    public async Task Service_created_by_startup_work_joins_the_same_drain()
    {
        await using var ctx = new Context();
        CountingService? child = null;
        _ = ctx.RunWhenReady(() =>
        {
            child = new CountingService(ctx);
            return ValueTask.CompletedTask;
        });

        await ctx.StartAsync();

        Assert.NotNull(child);
        Assert.Equal(1, child.StartCount);
        Assert.Equal(ContextStartupPhase.Ready, ctx.StartupPhase);
    }

    [Fact]
    public async Task Ready_listener_can_await_registered_work_without_waiting_on_itself()
    {
        await using var ctx = new Context();
        using var release = new CancellationTokenSource();
        var ran = false;
        ctx.On(LifecycleEvents.Ready, async () =>
        {
            await ctx.RunWhenReady(() =>
            {
                ran = true;
                return ValueTask.CompletedTask;
            }).AsTask().WaitAsync(release.Token);
        });
        var startup = ctx.StartAsync().AsTask();
        try
        {
            await startup.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(ran);
            Assert.Equal(ContextStartupPhase.Ready, ctx.StartupPhase);
        }
        finally
        {
            // 红阶段也释放 ready listener，避免 teardown 跟着死锁。
            release.Cancel();
            await Record.ExceptionAsync(() => startup);
        }
    }

    [Fact]
    public async Task Unawaited_work_registered_by_ready_listener_still_fails_root_startup()
    {
        await using var ctx = new Context();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("nested ready failure");
        ctx.On(LifecycleEvents.Ready, () =>
        {
            _ = ctx.RunWhenReady(async () =>
            {
                entered.TrySetResult();
                await release.Task;
                throw failure;
            });
        });
        var startup = ctx.StartAsync().AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(startup.IsCompleted);
        release.TrySetResult();
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => startup));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.StartAsync().AsTask()));
    }

    [Fact]
    public async Task Ready_listener_failure_joins_started_work_and_preserves_both_failures()
    {
        await using var ctx = new Context();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new InvalidOperationException("ready listener failure");
        var secondary = new InvalidOperationException("started callback failure");
        ctx.On(LifecycleEvents.Ready, () =>
        {
            _ = ctx.RunWhenReady(async () =>
            {
                await release.Task;
                throw secondary;
            });
        });
        ctx.On(LifecycleEvents.Ready, () => throw primary);
        var startup = ctx.StartAsync().AsTask();
        try
        {
            Assert.False(startup.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        var failure = await Assert.ThrowsAsync<AggregateException>(() => startup);
        Assert.Equal(new[] { primary, secondary }, failure.InnerExceptions);
        Assert.Same(failure, await Assert.ThrowsAsync<AggregateException>(() => ctx.StartAsync().AsTask()));
    }

    [Fact]
    public async Task Ready_listener_can_register_work_into_the_current_startup_drain()
    {
        await using var ctx = new Context();
        Task? registeredWork = null;
        var nestedRan = false;
        ctx.On(LifecycleEvents.Ready, () =>
        {
            registeredWork = ctx.RunWhenReady(() =>
            {
                nestedRan = true;
                return ValueTask.CompletedTask;
            }).AsTask();
        });

        await ctx.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(registeredWork);
        await registeredWork!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(nestedRan);
        Assert.Equal(ContextStartupPhase.Ready, ctx.StartupPhase);
    }

    [Fact]
    public async Task RunWhenReady_awaited_from_the_startup_drain_fails_loud_without_deadlock()
    {
        await using var ctx = new Context();
        Exception? reentrantFailure = null;
        var nestedRan = false;
        _ = ctx.RunWhenReady(async () =>
        {
            reentrantFailure = await Record.ExceptionAsync(
                () => ctx.RunWhenReady(() =>
                {
                    nestedRan = true;
                    return ValueTask.CompletedTask;
                }).AsTask());
        });

        await ctx.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsType<InvalidOperationException>(reentrantFailure);
        Assert.False(nestedRan);
    }

    [Fact]
    public async Task StartAsync_called_from_the_startup_drain_fails_loud()
    {
        await using var ctx = new Context();
        Exception? reentrantFailure = null;
        _ = ctx.RunWhenReady(async () =>
        {
            reentrantFailure = await Record.ExceptionAsync(() => ctx.StartAsync().AsTask());
        });

        await ctx.StartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsType<InvalidOperationException>(reentrantFailure);
    }

    [Fact]
    public async Task Child_task_cannot_reuse_a_stale_startup_frame_after_failure()
    {
        await using var ctx = new Context();
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("sticky startup failure");
        Task? childStart = null;
        _ = ctx.RunWhenReady(() =>
        {
            childStart = Task.Run(async () =>
            {
                await releaseChild.Task;
                await ctx.StartAsync();
            });
            return ValueTask.FromException(failure);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.StartAsync().AsTask());
        releaseChild.TrySetResult();

        Assert.NotNull(childStart);
        var childFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => childStart!.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(failure, childFailure);
    }

    private sealed class CountingService(Context context) : CordisService(context)
    {
        private int _startCount;
        private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int StartCount => Volatile.Read(ref _startCount);

        public Task Started => _started.Task;

        public bool Stopped { get; private set; }

        public override ValueTask StartAsync()
        {
            Interlocked.Increment(ref _startCount);
            _started.TrySetResult();
            return default;
        }

        public override ValueTask StopAsync()
        {
            Stopped = true;
            return default;
        }
    }

    private sealed class SelfDisposingService(Context owner) : CordisService(owner)
    {
        private int _startCount;
        private int _stopCount;

        public int StartCount => Volatile.Read(ref _startCount);

        public int StopCount => Volatile.Read(ref _stopCount);

        public override ValueTask StartAsync()
        {
            Interlocked.Increment(ref _startCount);
            _ = Context.DisposeAsync();
            return ValueTask.CompletedTask;
        }

        public override ValueTask StopAsync()
        {
            Interlocked.Increment(ref _stopCount);
            return ValueTask.CompletedTask;
        }
    }
}
