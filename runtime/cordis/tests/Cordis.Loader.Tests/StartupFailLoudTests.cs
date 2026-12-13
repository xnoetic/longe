using System.Collections.Concurrent;

namespace Cordis.Loader.Tests;

public sealed class StartupFailLoudTests
{
    [Fact]
    public async Task Guard_publishes_fatal_state_before_release_and_joins_exit_after_disposal()
    {
        var process = new FakeProcess();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StartupFailLoudRegistration? guard = null;
        guard = StartupFailLoud.Install("test-host", process.Surface, async () =>
        {
            entered.SetResult(guard!.IsExiting);
            await finish.Task;
        });
        using (guard)
        {
            Assert.False(guard.IsExiting);
            Assert.False(guard.Completion.IsCompleted);
            process.Raise(new IOException("fatal"));
            Assert.True(guard.IsExiting);
            Assert.True(await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(guard.Completion.IsCompleted);
            guard.Dispose();
            Assert.Null(process.Handler);
            Assert.True(guard.IsExiting);
            Assert.False(guard.Completion.IsCompleted);
            finish.SetResult();
            await guard.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, process.ExitCount);
            Assert.True(process.Exited.Task.IsCompletedSuccessfully);
        }
        Assert.Equal(1, process.UnsubscribeCount);
    }

    [Fact]
    public void Guard_without_cleanup_completes_after_synchronous_exit()
    {
        var process = new FakeProcess();
        using var guard = StartupFailLoud.Install("test-host", process.Surface);
        process.Raise(new IOException("fatal"));
        Assert.True(guard.IsExiting);
        Assert.True(guard.Completion.IsCompletedSuccessfully);
        Assert.Equal(1, process.ExitCount);
    }

    [Fact]
    public async Task Fatal_failure_reports_before_cleanup_and_exits_once_after_cleanup()
    {
        var process = new FakeProcess();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var installed = StartupFailLoud.Install("test-host", process.Surface, async () =>
        {
            process.Events.Enqueue("release");
            entered.SetResult();
            await finish.Task;
            process.Events.Enqueue("released");
        });

        Assert.True(process.Raise(new IOException("first fatal")).Observed);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(process.Raise(new IOException("second fatal")).Observed);
        Assert.False(process.Exited.Task.IsCompleted);
        finish.SetResult();
        Assert.Equal(1, await process.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "stderr", "release", "released", "exit" }, process.Events.ToArray());
        Assert.Contains("test-host: fatal load failure:", Assert.Single(process.Output));
        Assert.Contains("first fatal", Assert.Single(process.Output));
        Assert.DoesNotContain("second fatal", Assert.Single(process.Output));
        Assert.Equal(1, process.ExitCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Throwing_cleanup_still_exits_with_original_failure(bool asynchronous)
    {
        var process = new FakeProcess();
        using var installed = StartupFailLoud.Install("test-host", process.Surface, () =>
        {
            if (asynchronous) return new ValueTask(Task.FromException(new IOException("cleanup failure")));
            throw new IOException("cleanup failure");
        });
        process.Raise(new IOException("original fatal"));
        Assert.Equal(1, await process.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("original fatal", Assert.Single(process.Output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Blocked_cleanup_cannot_prevent_bounded_exit(bool synchronous)
    {
        var process = new FakeProcess();
        using var gate = new ManualResetEventSlim();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var installed = StartupFailLoud.Install("test-host", process.Surface, async () =>
        {
            entered.SetResult();
            try
            {
                if (synchronous) gate.Wait();
                else await finish.Task;
            }
            finally { released.SetResult(); }
        });
        try
        {
            process.Raise(new IOException("fatal while cleanup blocked"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, await process.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(released.Task.IsCompleted);
            Assert.Single(process.Output);
        }
        finally
        {
            gate.Set();
            if (synchronous) finish.TrySetResult();
            else finish.TrySetException(new IOException("late cleanup fault"));
            await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Observed_task_does_not_exempt_a_separate_unobserved_task_with_same_exception()
    {
        var error = new IOException("same exception instance");
        await Assert.ThrowsAsync<IOException>(() => Task.FromException(error));
        var process = new FakeProcess();
        var installed = StartupFailLoud.Install("test-host", process.Surface);
        Assert.True(process.Raise(error).Observed);
        Assert.Equal(1, await process.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        installed.Dispose();
        installed.Dispose();
        Assert.Equal(1, process.UnsubscribeCount);
        Assert.Null(process.Handler);
    }

    [Fact]
    public async Task Broken_stderr_cannot_prevent_fatal_exit()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<UnobservedTaskExceptionEventArgs>? handler = null;
        using var installed = StartupFailLoud.Install("test-host", new FailLoudProcess
        {
            SubscribeUnobserved = value => handler = value,
            UnsubscribeUnobserved = _ => handler = null,
            SubscribeUnhandled = _ => { },
            UnsubscribeUnhandled = _ => { },
            WriteStderr = _ => throw new IOException("closed stderr"),
            Exit = code => exited.SetResult(code),
        });
        handler!(null, new UnobservedTaskExceptionEventArgs(new AggregateException(new Exception("fatal"))));
        Assert.Equal(1, await exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cleanup_faults_are_observed_including_after_the_exit_timeout(bool afterTimeout)
    {
        var failure = new IOException("cleanup observation probe");
        var unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> observer = (_, args) =>
        {
            if (args.Exception.Flatten().InnerExceptions.Contains(failure))
            {
                Interlocked.Increment(ref unobserved);
                args.SetObserved();
            }
        };
        TaskScheduler.UnobservedTaskException += observer;
        try
        {
            var weak = await FaultCleanupAsync(failure, afterTimeout);
            for (var attempt = 0; attempt < 50 && weak.IsAlive; attempt++)
            {
                await Task.Delay(20);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.False(weak.IsAlive);
            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally { TaskScheduler.UnobservedTaskException -= observer; }
    }

    private static async Task<WeakReference> FaultCleanupAsync(Exception failure, bool afterTimeout)
    {
        var process = new FakeProcess();
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var weak = new WeakReference(cleanup.Task);
        using var installed = StartupFailLoud.Install("test-host", process.Surface, () => new ValueTask(cleanup.Task));
        if (!afterTimeout) cleanup.SetException(failure);
        process.Raise(new IOException("original fatal"));
        await process.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (afterTimeout) cleanup.SetException(failure);
        return weak;
    }

    [Fact]
    public void Uncaught_exception_writes_fatal_uncaught_exception_label_and_exits_1()
    {
        var process = new FakeProcess();
        using var guard = StartupFailLoud.Install("test-host", process.Surface);
        process.RaiseUnhandled(new InvalidOperationException("sync boom"));
        Assert.True(guard.IsExiting);
        Assert.True(guard.Completion.IsCompletedSuccessfully);
        Assert.Equal(1, process.ExitCount);
        var line = Assert.Single(process.Output);
        Assert.Contains("test-host: fatal uncaught exception:", line);
        Assert.Contains("sync boom", line);
    }

    [Fact]
    public async Task Uncaught_and_unobserved_share_one_exit_latch()
    {
        var process = new FakeProcess();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = StartupFailLoud.Install("test-host", process.Surface, async () =>
        {
            entered.SetResult();
            await finish.Task;
        });

        Assert.True(process.Raise(new IOException("rejection fatal")).Observed);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // latch 被未观察路径持有：同步异常 handler 不再写第二条诊断也不重复退出。
        process.RaiseUnhandled(new InvalidOperationException("late uncaught"));
        var line = Assert.Single(process.Output);
        Assert.Contains("fatal load failure", line);
        Assert.DoesNotContain("late uncaught", line);
        finish.SetResult();
        Assert.Equal(1, await process.Exited.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, process.ExitCount);
    }

    [Fact]
    public void Uncaught_release_is_bounded_by_ReleaseTimeout()
    {
        var process = new FakeProcess();
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverFinishes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = StartupFailLoud.Install("test-host", process.Surface, async () =>
        {
            releaseStarted.SetResult();
            await neverFinishes.Task;
        });

        // handler 内有界同步等待：RaiseUnhandled 返回时 exit(1) 已完成。
        process.RaiseUnhandled(new InvalidOperationException("sync fatal"));
        Assert.Equal(1, process.ExitCount);
        Assert.True(releaseStarted.Task.IsCompleted);
        Assert.Contains("fatal uncaught exception", Assert.Single(process.Output));
        Assert.True(guard.Completion.IsCompletedSuccessfully);
        neverFinishes.TrySetResult();
    }

    [Fact]
    public void Registration_dispose_removes_both_handlers()
    {
        var process = new FakeProcess();
        var guard = StartupFailLoud.Install("test-host", process.Surface);
        Assert.NotNull(process.Handler);
        Assert.NotNull(process.UnhandledHandler);
        guard.Dispose();
        Assert.Null(process.Handler);
        Assert.Null(process.UnhandledHandler);
        Assert.Equal(1, process.UnsubscribeCount);
        Assert.Equal(1, process.UnhandledUnsubscribeCount);
        guard.Dispose();
        Assert.Equal(1, process.UnsubscribeCount);
        Assert.Equal(1, process.UnhandledUnsubscribeCount);
    }

    private sealed class FakeProcess
    {
        public EventHandler<UnobservedTaskExceptionEventArgs>? Handler;
        public UnhandledExceptionEventHandler? UnhandledHandler;
        public readonly ConcurrentQueue<string> Output = new();
        public readonly ConcurrentQueue<string> Events = new();
        public readonly TaskCompletionSource<int> Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int UnsubscribeCount;
        public int UnhandledUnsubscribeCount;
        public int ExitCount;

        public FailLoudProcess Surface => new()
        {
            SubscribeUnobserved = handler => Handler = handler,
            UnsubscribeUnobserved = handler => { Handler -= handler; UnsubscribeCount++; },
            SubscribeUnhandled = handler => UnhandledHandler = handler,
            UnsubscribeUnhandled = handler => { UnhandledHandler -= handler; UnhandledUnsubscribeCount++; },
            WriteStderr = text => { Output.Enqueue(text); Events.Enqueue("stderr"); },
            Exit = code => { Interlocked.Increment(ref ExitCount); Events.Enqueue("exit"); Exited.TrySetResult(code); },
        };

        public UnobservedTaskExceptionEventArgs Raise(Exception error)
        {
            var args = new UnobservedTaskExceptionEventArgs(new AggregateException(error));
            Handler!(null, args);
            return args;
        }

        public void RaiseUnhandled(Exception error)
            => UnhandledHandler!(this, new UnhandledExceptionEventArgs(error, isTerminating: true));
    }
}
