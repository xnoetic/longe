using Cordis;

namespace Cordis.Tests;

/// <summary>真实服务发布切点验证 settlement 的稳定 phase 与取消后的旧 activation 状态栅栏。</summary>
public sealed class PluginSettlementPhaseTests
{
    private interface IPublished;
    private sealed class Published : IPublished;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Successful_settlement_publishes_active_before_service_callbacks_and_never_after_cancel(bool disposeAtPublication)
    {
        var context = new Context();
        using var releasePublication = new EventWaitHandle(false, EventResetMode.ManualReset);
        var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serviceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleActive = 0;
        Context? child = null;
        Task? disposal = null;
        Exception? primary = null;
        try
        {
            context.On<Type>(LifecycleEvents.Service, key =>
            {
                if (key != typeof(IPublished)) return;
                serviceEntered.TrySetResult();
                // 挂住真实 service dispatch 的同步前段，不伪造 phase 或 settlement。
                if (!releasePublication.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException("publication cutpoint was not released");
            });
            context.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact =>
            {
                if (fact.Phase == FiberPhase.Active && child?.Scope.Cancellation.IsCancellationRequested == true)
                    Interlocked.Increment(ref staleActive);
            });
            var handle = context.Plugin(Plugin.From(async target =>
            {
                child = target;
                var cancellationRegistration = target.Scope.Cancellation.Register(() => cancelled.TrySetResult());
                target.Effect(cancellationRegistration.Dispose);
                target.Provide<IPublished>(new Published());
                applyEntered.TrySetResult();
                await releaseApply.Task;
            }));
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseApply.TrySetResult();
            await serviceEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var generation = await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(handle.Completion.IsCompletedSuccessfully);
            Assert.True(generation > 0);
            if (disposeAtPublication)
            {
                disposal = handle.DisposeAsync().AsTask();
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(disposal.IsCompleted, "apply producer must drain its held service publication before disposal returns");
                releasePublication.Set();
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(0, Volatile.Read(ref staleActive));
                Assert.Equal(PluginRowPhase.Disposed, handle.Phase);
            }
            else
            {
                Assert.True(handle.IsActive);
                Assert.Equal(PluginRowPhase.Active, handle.Phase);
                releasePublication.Set();
            }
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            releaseApply.TrySetResult();
            releasePublication.Set();
            try
            {
                if (disposal is not null) await disposal.WaitAsync(TimeSpan.FromSeconds(5));
                await context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception cleanup)
            {
                if (primary is null) throw;
                primary.Data["SettlementPhaseCleanupFailure"] = cleanup;
            }
        }
    }
}
