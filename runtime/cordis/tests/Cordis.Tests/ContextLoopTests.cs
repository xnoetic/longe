using Cordis;

namespace Cordis.Tests;

/// <summary>
/// #579：常驻循环标准件——scope-bound、异常进 contained internal/error（监督 incident）、
/// 可配置退避重启；scope 卸载时取消并排空。
/// </summary>
public class ContextLoopTests
{
    private static Task<(Exception Failure, string Source, LifecycleCorrelation? Correlation)>
        CaptureAlarm(Context ctx, string sourcePrefix)
    {
        var captured = new TaskCompletionSource<(
            Exception Failure,
            string Source,
            LifecycleCorrelation? Correlation)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On(
            LifecycleEvents.Error,
            args =>
            {
                if (args.Length >= 2
                    && args[0] is Exception failure
                    && args[1] is string source
                    && source.StartsWith(sourcePrefix, StringComparison.Ordinal))
                {
                    var correlation = args.Length > 2 && args[2] is LifecycleCorrelation c ? c : null;
                    captured.TrySetResult((failure, source, correlation));
                }
                return new ValueTask<object?>((object?)null);
            });
        return captured.Task;
    }

    [Fact]
    public async Task Loop_body_runs_and_scope_dispose_cancels_and_drains()
    {
        await using var ctx = new Context();
        var fork = ctx.Fork();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var handle = fork.Loop("test-loop", async cancellation =>
        {
            started.TrySetResult();
            try
            {
                await released.Task.WaitAsync(cancellation);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult(true);
                throw;
            }
        });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(handle.Completion.IsCompleted);

        await fork.DisposeAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Loop_body_failure_is_contained_to_internal_error_and_restarts()
    {
        await using var ctx = new Context();
        var failure = new InvalidOperationException("loop body failed");
        var alarm = CaptureAlarm(ctx, "cordis/loop:");
        var calls = 0;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handle = ctx.Loop(
            "restart-loop",
            async cancellation =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw failure;
                }
                restarted.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            },
            new LoopOptions { RestartOnFailure = true, InitialDelay = TimeSpan.FromMilliseconds(10), MaxDelay = TimeSpan.FromMilliseconds(20), MaxRetries = 3 });

        var observed = await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(failure, observed.Failure);
        await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(calls >= 2);
    }

    /// <summary>Completion 完成即证明循环彻底结束；其后 <c>Assert.Equal(1, calls)</c>
    /// 是确定性的——若 <c>RestartOnFailure=false</c> 失效，Completion 永不完成，WaitAsync 会超时。</summary>
    [Fact]
    public async Task Loop_failure_does_not_restart_when_restart_disabled()
    {
        await using var ctx = new Context();
        var failure = new InvalidOperationException("no restart");
        var alarm = CaptureAlarm(ctx, "cordis/loop:");
        var calls = 0;

        var handle = ctx.Loop(
            "no-restart",
            _ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromException(failure);
            },
            new LoopOptions { RestartOnFailure = false });

        await alarm.WaitAsync(TimeSpan.FromSeconds(5));
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls);
    }

    /// <summary>同上：<c>Completion</c> 是循环终结的确定性证据，终结后 calls 不再增长。</summary>
    [Fact]
    public async Task Loop_normal_return_completes_without_restart()
    {
        await using var ctx = new Context();
        var calls = 0;
        var handle = ctx.Loop("oneshot", _ =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.CompletedTask;
        });
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Loop_retries_exhausted_reports_incident_and_stops()
    {
        await using var ctx = new Context();
        var failure = new InvalidOperationException("always fails");
        var alarms = 0;
        var firstAlarm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On(LifecycleEvents.Error, args =>
        {
            if (args.Length >= 2 && args[0] is Exception && args[1] is string s && s.StartsWith("cordis/loop:", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref alarms);
                firstAlarm.TrySetResult();
            }
            return new ValueTask<object?>((object?)null);
        });

        var calls = 0;
        var handle = ctx.Loop(
            "exhaust",
            _ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromException(failure);
            },
            new LoopOptions { RestartOnFailure = true, InitialDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(10), MaxRetries = 2 });

        await firstAlarm.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, calls);
    }

    /// <summary>InitialDelay=5ms、MaxDelay=10ms、重试 12 次：若无封顶，退避按
    /// 5→10→20→… 指数增长，跑满 12 次重试需 ~20s；封顶后每次 ≤10ms，几 ms 内耗尽，
    /// calls 到 13（初次 + 12 次重试）即证明 cap 生效。</summary>
    [Fact]
    public async Task Loop_backoff_is_capped_by_max_delay()
    {
        await using var ctx = new Context();
        var exhausted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handle = ctx.Loop(
            "capped-backoff",
            _ =>
            {
                if (Interlocked.Increment(ref calls) >= 13)
                {
                    exhausted.TrySetResult();
                }
                return ValueTask.FromException(new InvalidOperationException("always fails"));
            },
            new LoopOptions { RestartOnFailure = true, InitialDelay = TimeSpan.FromMilliseconds(5), MaxDelay = TimeSpan.FromMilliseconds(10), MaxRetries = 12 });

        await exhausted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(13, calls);
    }

    /// <summary>配置错误是 caller-visible 的 <see cref="ArgumentOutOfRangeException"/>，
    /// 不进 <c>Completion</c>/body 失败通道。</summary>
    [Fact]
    public async Task Loop_rejects_invalid_options_before_starting()
    {
        await using var ctx = new Context();
        Assert.Throws<ArgumentOutOfRangeException>(() => ctx.Loop("neg-initial", _ => ValueTask.CompletedTask,
            new LoopOptions { InitialDelay = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ctx.Loop("neg-max", _ => ValueTask.CompletedTask,
            new LoopOptions { MaxDelay = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ctx.Loop("neg-retries", _ => ValueTask.CompletedTask,
            new LoopOptions { MaxRetries = -1 }));
    }

    /// <summary>InitialDelay=100s、MaxDelay=5ms：若不封顶，首次重试要等 100s，
    /// restarted 在 5s 内不可能置位——封顶后毫秒级到第二次进 body。</summary>
    [Fact]
    public async Task Loop_first_retry_respects_max_delay_cap()
    {
        await using var ctx = new Context();
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var handle = ctx.Loop(
            "first-cap",
            async cancellation =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new InvalidOperationException("fail once");
                }
                restarted.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            },
            new LoopOptions { RestartOnFailure = true, InitialDelay = TimeSpan.FromSeconds(100), MaxDelay = TimeSpan.FromMilliseconds(5) });

        await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(calls >= 2);
    }

    /// <summary>已 settle 的 loop 不得继续持有 body 捕获的 owner 引用：body 完成后
    /// <c>ScopeLoop</c> 释放 <c>_body</c>/<c>_context</c>，宿主 Context 存活的前提下
    /// agent 可被 GC 回收。RED：body/context 若为 readonly，GC 无法回收。</summary>
    [Fact]
    public async Task Settled_loop_does_not_retain_body_captures()
    {
        var owner = new object();
        await using var ctx = new Context();
        var handle = StartCapturing(ctx, owner);
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        var weak = new WeakReference(owner);
        owner = null!;
        for (var attempt = 0; attempt < 100 && weak.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Assert.False(weak.IsAlive, "settled loop still retains the body-captured owner");
    }

    /// <summary>在独立不内联方法里启动 loop 并把 owner 捕获进 body 闭包；返回 handle
    /// 后本方法不再引用 owner。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ILoopHandle StartCapturing(Context ctx, object owner)
        => ctx.Loop("capture", token =>
        {
            GC.KeepAlive(owner);
            return ValueTask.CompletedTask;
        });

    /// <summary>取消回调 fault 属 cleanup failure：<c>StopAsync</c> 必须等 body
    /// 的 finally 全数归位（drain 不被 fault 跳过），并把真实 fault 传播给调用方
    /// （同时另发 <c>internal/error</c> 诊断）。并发/重复 <c>StopAsync</c> 共享同一
    /// 终态。RED：旧实现遇 fault 直接抛、跳过 drain——<c>stopTask</c> 在屏障放行前
    /// 就 fault 完成。</summary>
    [Fact]
    public async Task StopAsync_drains_even_when_cancel_callback_faults()
    {
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Context? ctx = null;
        try
        {
            ctx = new Context();
            var faults = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.On<Exception, string>(LifecycleEvents.Error, (ex, source) =>
            {
                if (source.StartsWith("cordis/loop:", StringComparison.Ordinal)
                    && ex is not OperationCanceledException)
                {
                    faults.TrySetResult(ex);
                }
            });

            var bodyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handle = ctx.Loop("faulty-cancel", async cancellation =>
            {
                bodyStarted.TrySetResult();
                using (cancellation.Register(static () => throw new InvalidOperationException("cancel callback fault")))
                {
                    try
                    {
                        await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellation);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    finally
                    {
                        await releaseCleanup.Task;
                        cleanupDone.TrySetResult();
                    }
                }
            });

            await bodyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopTask = handle.StopAsync().AsTask();
            var stopAgain = handle.StopAsync().AsTask();

            var settledEarly = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromMilliseconds(500))) == stopTask;
            Assert.False(settledEarly, "StopAsync completed before held cleanup was released");

            releaseCleanup.TrySetResult();
            await cleanupDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var first = await Assert.ThrowsAnyAsync<Exception>(() => stopTask);
            var second = await Assert.ThrowsAnyAsync<Exception>(() => stopAgain);
            Assert.Same(first, second);

            var emitted = await faults.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(first, emitted);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            cleanupDone.TrySetResult();
            if (ctx is not null)
            {
                try
                {
                    await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
                }
                catch (Exception)
                {
                }
            }
        }
    }

    /// <summary>并发/重复 <c>StopAsync</c> 共享同一终态：首次取消回调本身被屏障持住时，
    /// 第二个 <c>StopAsync</c> 不得因「body Completion 已就绪」提前返回——全部调用方等
    /// 同一轮取消回调与 body/finally 全数归位。RED：旧实现第二次 <c>StopAsync</c> 的
    /// <c>CancelAsync</c> 在 token 已取消后立即完成，drain 看 body 未在跑即返回。</summary>
    [Fact]
    public async Task Concurrent_StopAsync_calls_share_the_same_terminal_state()
    {
        using var releaseCallback = new ManualResetEventSlim();
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bodyParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = default;
        Context? ctx = null;
        try
        {
            ctx = new Context();
            var handle = ctx.Loop("shared-stop", async cancellation =>
            {
                registration = cancellation.Register(() =>
                {
                    callbackEntered.TrySetResult();
                    if (!releaseCallback.Wait(TimeSpan.FromSeconds(20)))
                    {
                        throw new TimeoutException("Cancellation callback release was not signalled.");
                    }
                });
                bodyParked.TrySetResult();
                await releaseBody.Task;
            });

            await bodyParked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var firstStop = handle.StopAsync().AsTask();
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseBody.TrySetResult();
            await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var secondStop = handle.StopAsync().AsTask();

            var settledEarly = await Task.WhenAny(secondStop, Task.Delay(TimeSpan.FromMilliseconds(500))) == secondStop;
            Assert.False(settledEarly, "second StopAsync returned while the held cancel callback was still running");

            releaseCallback.Set();
            await firstStop.WaitAsync(TimeSpan.FromSeconds(10));
            await secondStop.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseCallback.Set();
            releaseBody.TrySetResult();
            callbackEntered.TrySetResult();
            bodyParked.TrySetResult();
            if (ctx is not null)
            {
                try
                {
                    await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
                }
                catch (Exception)
                {
                }
            }
            registration.Dispose();
        }
    }

    [Fact]
    public async Task Loop_StopAsync_cancels_and_waits()
    {
        await using var ctx = new Context();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Loop("manual-stop", async cancellation =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellation); }
            catch (OperationCanceledException) { cancelled.TrySetResult(true); throw; }
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await handle.StopAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(handle.Completion.IsCompleted);
    }

    /// <summary>零退避（InitialDelay=MaxDelay=0）+ 不限重试 + 同步失败的 body：
    /// <c>Task.Delay(TimeSpan.Zero)</c> 同步完成，修复前 <c>RunAsync</c> 在 <c>Loop()</c>
    /// 调用线程上无限同步自旋，<c>Loop()</c> 永不返回（形式化反例见
    /// <c>formal/lean/findings/cordis-loop-zero-backoff-sync-spin.md</c>）。
    /// 修复后每次重试至少让出一次，<c>Loop()</c> 立即返回且仍可被 <c>StopAsync</c> 收敛。</summary>
    [Fact]
    public async Task Loop_zero_backoff_sync_failure_does_not_block_caller()
    {
        await using var ctx = new Context();
        var calls = 0;
        var looped = Task.Run(() => ctx.Loop(
            "zero-backoff",
            _ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromException(new InvalidOperationException("always fails"));
            },
            new LoopOptions { RestartOnFailure = true, InitialDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero }));

        var returned = await Task.WhenAny(looped, Task.Delay(TimeSpan.FromSeconds(5))) == looped;
        try
        {
            Assert.True(returned, "Loop() did not return: zero-backoff retries spun synchronously on the caller");
            var handle = await looped;
            await handle.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Volatile.Read(ref calls) >= 1);
        }
        finally
        {
            if (!returned)
            {
                // 解开自旋：scope 卸载会取消 token，让被困的 Loop() 线程退出。
                await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            }
        }
    }

    /// <summary>body 已正常返回（loop 已 settle、释放 context）后 <c>StopAsync</c> 的取消
    /// 回调 fault：契约要求排空后抛给调用方，并另发一条 <c>internal/error</c> 诊断。
    /// 修复前 settle 清空 <c>_context</c>，诊断被静默丢弃。</summary>
    [Fact]
    public async Task StopAsync_after_settle_still_emits_cancel_fault_diagnostic()
    {
        var ctx = new Context();
        CancellationTokenRegistration registration = default;
        try
        {
            var faults = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.On<Exception, string>(LifecycleEvents.Error, (ex, source) =>
            {
                if (source == "cordis/loop:settled-fault:stop")
                {
                    faults.TrySetResult(ex);
                }
            });

            var handle = ctx.Loop("settled-fault", cancellation =>
            {
                registration = cancellation.Register(static () => throw new InvalidOperationException("late cancel fault"));
                return ValueTask.CompletedTask;
            });
            await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => handle.StopAsync().AsTask());
            var emitted = await faults.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(thrown, emitted);
        }
        finally
        {
            registration.Dispose();
            try
            {
                // scope teardown 观察同一 faulted 终态，属预期的 cleanup failure。
                await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception)
            {
            }
        }
    }
}
