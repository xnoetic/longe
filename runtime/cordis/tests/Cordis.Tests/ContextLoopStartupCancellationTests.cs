using Cordis;

namespace Cordis.Tests;

/// <summary>真实 reactive activation 的异步启动在服务卸载时取消；普通已回收 context 与其他 owner 错误仍须可见。</summary>
public sealed class ContextLoopStartupCancellationTests
{
    private interface IStartupDependency { }
    private sealed class StartupDependency : IStartupDependency { }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Unloading_activation_registration_is_cancelled_before_linked_token_propagates(bool provide, bool otherOwnerFailure)
    {
        var context = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCancellation = new ManualResetEventSlim();
        var ownerFailure = new ObjectDisposedException(typeof(EffectScope).FullName, "independent owner failure");
        var calls = 0;
        Context? child = null;
        Exception? primary = null;
        CancellationTokenRegistration blocker = default;
        try
        {
            var plugin = context.Plugin(Plugin.From(async target =>
            {
                child = target;
                entered.TrySetResult();
                await releaseApply.Task;
                var failure = Record.Exception(() =>
                {
                    Assert.Equal(EffectScopeState.Unloading, target.Scope.State);
                    Assert.False(target.Scope.Cancellation.IsCancellationRequested);
                    if (otherOwnerFailure) throw ownerFailure;
                    if (provide) target.Provide<IStartupDependency>(new StartupDependency());
                    else target.Loop("unloading-before-linked-cancel", _ =>
                    {
                        Interlocked.Increment(ref calls);
                        return ValueTask.CompletedTask;
                    });
                });
                attempted.TrySetResult(failure);
                if (failure is not null) throw failure;
            }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // 父 token 的后注册回调先执行，确定性阻挡 linked token 的取消传播；整棵 scope 树已经关闭注册。
            blocker = context.Scope.Cancellation.Register(() =>
            {
                cancellationEntered.TrySetResult();
                releaseCancellation.Wait();
            });
            var disposing = context.DisposeAsync().AsTask();
            await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseApply.TrySetResult();
            var registrationFailure = await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (otherOwnerFailure) Assert.Same(ownerFailure, registrationFailure);
            else
            {
                var cancelled = Assert.IsType<OperationCanceledException>(registrationFailure);
                Assert.Equal(child!.Scope.Cancellation, cancelled.CancellationToken);
            }
            var applyFailure = await Record.ExceptionAsync(() => plugin.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            releaseCancellation.Set();
            var disposalFailure = await Record.ExceptionAsync(() => disposing.WaitAsync(TimeSpan.FromSeconds(5)));
            if (otherOwnerFailure)
            {
                if (disposalFailure is not null) Assert.True(ContainsExact(disposalFailure, ownerFailure));
                Assert.True(ContainsExact(applyFailure, ownerFailure));
            }
            else
            {
                Assert.Null(disposalFailure);
                Assert.Null(applyFailure);
            }
            Assert.Equal(0, Volatile.Read(ref calls));
            Assert.Null(context.Get<IStartupDependency>());
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            releaseApply.TrySetResult();
            releaseCancellation.Set();
            blocker.Dispose();
            var cleanup = await Record.ExceptionAsync(() => context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            if (cleanup is not null && !(otherOwnerFailure && ContainsExact(cleanup, ownerFailure)))
            {
                if (primary is not null) primary.Data["UnloadingStartupTestCleanupFailure"] = cleanup;
                else throw cleanup;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_async_activation_loop_registration_is_own_cancellation_without_hiding_owner_error(bool otherOwnerFailure)
    {
        var context = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var ownerFailure = new ObjectDisposedException(typeof(EffectScope).FullName, "independent owner failure");
        Task? removing = null;
        Exception? primary = null;
        try
        {
            var dependency = context.Provide<IStartupDependency>(new StartupDependency());
            await dependency.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            context.Inject([typeof(IStartupDependency)], async child =>
            {
                using var registration = child.Scope.Cancellation.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                // 模拟已成功的异步恢复返回窗口；它本身不以外部 token 提前结束。
                await release.Task;
                Assert.True(child.Scope.Cancellation.IsCancellationRequested);
                if (otherOwnerFailure) throw ownerFailure;
                child.Loop("late-reactive-start", _ =>
                {
                    Interlocked.Increment(ref calls);
                    return ValueTask.CompletedTask;
                });
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            removing = dependency.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(removing.IsCompleted, "service removal must await still-entered apply");
            release.TrySetResult();
            var failure = await Record.ExceptionAsync(() => removing.WaitAsync(TimeSpan.FromSeconds(5)));
            if (otherOwnerFailure) Assert.True(ContainsExact(failure, ownerFailure), "an unrelated even-same-name owner ODE must remain visible");
            else Assert.Null(failure);
            Assert.Equal(0, Volatile.Read(ref calls));
            Assert.Null(context.Get<IStartupDependency>());
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            release.TrySetResult();
            try
            {
                if (removing is { IsCompleted: false }) await removing.WaitAsync(TimeSpan.FromSeconds(5));
                var cleanup = await Record.ExceptionAsync(() => context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                if (cleanup is not null)
                {
                    if (otherOwnerFailure && ContainsExact(cleanup, ownerFailure)) { }
                    else if (primary is not null) primary.Data["LoopStartupTestCleanupFailure"] = cleanup;
                    else throw cleanup;
                }
            }
            catch (Exception cleanup)
            {
                if (primary is null) throw;
                primary.Data["LoopStartupTestCleanupFailure"] = cleanup;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fully_disposed_context_loop_and_direct_effect_keep_registration_rejection(bool fork)
    {
        var context = new Context();
        var target = fork ? context.Fork() : context;
        await target.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var calls = 0;
        var loopFailure = Assert.Throws<ObjectDisposedException>(() => target.Loop("disposed-ordinary", _ =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.CompletedTask;
        }));
        Assert.Equal(typeof(EffectScope).FullName, loopFailure.ObjectName);
        Assert.Throws<ObjectDisposedException>(() => target.Effect(static () => { }));
        Assert.Equal(0, calls);
        await context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Completed_activation_keeps_disposed_loop_and_provide_rejection()
    {
        var context = new Context();
        try
        {
            Context? child = null;
            var plugin = context.Plugin(Plugin.From(target => { child = target; }));
            await plugin.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            await plugin.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(child);
            Assert.Throws<ObjectDisposedException>(() => child.Loop("completed-activation", _ => ValueTask.CompletedTask));
            Assert.Throws<ObjectDisposedException>(() => child.Provide<IStartupDependency>(new StartupDependency()));
        }
        finally { await context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    private static bool ContainsExact(Exception? failure, Exception expected)
        => ReferenceEquals(failure, expected)
            || failure is AggregateException aggregate && aggregate.InnerExceptions.Any(inner => ContainsExact(inner, expected))
            || failure?.InnerException is { } inner && ContainsExact(inner, expected);
}
