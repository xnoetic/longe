using Cordis;

namespace Cordis.Tests;

/// <summary>
/// #1080：<see cref="LifecycleFlow"/> 共享生命周期流原语——双阶段重入分类、悬垂子任务立即失效、
/// 三类生命周期流隔离、<see cref="LifecycleFlow.RunOutsideCleanup"/> 剥离语义与公开
/// <see cref="EffectScope.RegisterEffect"/> / <see cref="Context.OwnEffect"/> 契约。
/// </summary>
public class LifecycleFlowTests
{
    [Fact]
    public async Task ScopeCleanup_TransitionsInlineToYieldedToExternal_AndExpiresOutlivingChild()
    {
        await using var root = new Context();
        var child = root.Fork();

        using var childSampledDuringInline = new ManualResetEventSlim(false);
        var releaseOutlivingChild = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        LifecycleCleanupJoin childJoinDuringInline = LifecycleCleanupJoin.External;
        Task<(LifecycleCleanupJoin AfterDispose, bool HasActiveAfterDispose)> outlivingChildTask;

        using (var lease = LifecycleFlow.EnterScopeCleanup(child.Scope))
        {
            Assert.True(LifecycleFlow.HasActiveScopeCleanup);
            Assert.Equal(LifecycleCleanupJoin.InlineSelf, LifecycleFlow.ClassifyScopeCleanup(root.Scope));
            Assert.Equal(LifecycleCleanupJoin.InlineSelf, LifecycleFlow.ClassifyScopeCleanup(child.Scope));

            // 同步前缀期间（调用线程尚未让出），另一线程上的子任务不继承 [ThreadStatic] 内联栈，只能观察到 YieldedSelf。
            outlivingChildTask = Task.Factory.StartNew(
                async () =>
                {
                    childJoinDuringInline = LifecycleFlow.ClassifyScopeCleanup(root.Scope);
                    childSampledDuringInline.Set();
                    await releaseOutlivingChild.Task;
                    return (
                        LifecycleFlow.ClassifyScopeCleanup(root.Scope),
                        LifecycleFlow.HasActiveScopeCleanup);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            childSampledDuringInline.Wait();
            Assert.Equal(LifecycleCleanupJoin.YieldedSelf, childJoinDuringInline);
            Assert.Equal(LifecycleCleanupJoin.InlineSelf, LifecycleFlow.ClassifyScopeCleanup(root.Scope));

            // 退出同步前缀后，当前线程也从 InlineSelf 转为 YieldedSelf。
            lease.ExitInline();
            Assert.True(LifecycleFlow.HasActiveScopeCleanup);
            Assert.Equal(LifecycleCleanupJoin.YieldedSelf, LifecycleFlow.ClassifyScopeCleanup(root.Scope));
        }

        // 租约 Dispose 后，父上下文与悬垂子任务均通过共享 ActiveFrame.Deactivate() 立即回到 External。
        Assert.False(LifecycleFlow.HasActiveScopeCleanup);
        Assert.Equal(LifecycleCleanupJoin.External, LifecycleFlow.ClassifyScopeCleanup(root.Scope));

        releaseOutlivingChild.SetResult();
        var (afterDispose, hasActiveAfterDispose) = await outlivingChildTask;
        Assert.Equal(LifecycleCleanupJoin.External, afterDispose);
        Assert.False(hasActiveAfterDispose);
    }

    [Fact]
    public async Task FlowKindIsolation_CompositionAndPackageDoNotTriggerScopeCleanup_AndExactTargetMatches()
    {
        await using var root = new Context();
        var compositionOwner = new object();
        var registryOwner = new object();
        var handleA = new object();
        var handleB = new object();

        using (LifecycleFlow.EnterActive(LifecycleFlowKind.CompositionLifecycle, compositionOwner))
        using (LifecycleFlow.EnterActive(LifecycleFlowKind.PackageCleanup, registryOwner, handleA))
        {
            Assert.False(LifecycleFlow.HasActiveScopeCleanup);
            Assert.Equal(LifecycleCleanupJoin.External, LifecycleFlow.ClassifyScopeCleanup(root.Scope));

            Assert.True(LifecycleFlow.IsActive(LifecycleFlowKind.CompositionLifecycle, compositionOwner));
            Assert.True(LifecycleFlow.IsActive(LifecycleFlowKind.PackageCleanup, registryOwner, handleA));
            Assert.False(LifecycleFlow.IsActive(LifecycleFlowKind.PackageCleanup, registryOwner, handleB));
        }

        Assert.False(LifecycleFlow.IsActive(LifecycleFlowKind.CompositionLifecycle, compositionOwner));
        Assert.False(LifecycleFlow.IsActive(LifecycleFlowKind.PackageCleanup, registryOwner, handleA));
    }

    [Fact]
    public async Task RunOutsideCleanup_StripsCleanupFrames_PreservesComposition_AndPropagatesDeactivation()
    {
        await using var root = new Context();
        var compositionOwner = new object();
        var registryOwner = new object();
        var handleTarget = new object();

        var inspectedBeforeDispose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var outerCompositionDisposed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        bool hasScopeCleanupInside = true;
        LifecycleCleanupJoin scopeJoinInside = LifecycleCleanupJoin.InlineSelf;
        bool hasPackageCleanupInside = true;
        bool compositionBeforeDispose = false;
        bool compositionAfterDispose = true;

        Task backgroundTask;
        var compositionLease = LifecycleFlow.EnterActive(LifecycleFlowKind.CompositionLifecycle, compositionOwner);
        try
        {
            using (LifecycleFlow.EnterActive(LifecycleFlowKind.PackageCleanup, registryOwner, handleTarget))
            using (var scopeLease = LifecycleFlow.EnterScopeCleanup(root.Scope))
            {
                backgroundTask = LifecycleFlow.RunOutsideCleanup(async () =>
                {
                    hasScopeCleanupInside = LifecycleFlow.HasActiveScopeCleanup;
                    scopeJoinInside = LifecycleFlow.ClassifyScopeCleanup(root.Scope);
                    hasPackageCleanupInside = LifecycleFlow.IsActive(
                        LifecycleFlowKind.PackageCleanup,
                        registryOwner,
                        handleTarget);
                    compositionBeforeDispose = LifecycleFlow.IsActive(
                        LifecycleFlowKind.CompositionLifecycle,
                        compositionOwner);
                    inspectedBeforeDispose.SetResult();

                    await outerCompositionDisposed.Task;
                    compositionAfterDispose = LifecycleFlow.IsActive(
                        LifecycleFlowKind.CompositionLifecycle,
                        compositionOwner);
                });

                // 与 InvokeCleanupCallbackAsync 一致：任何 await 让出前必须先退出 [ThreadStatic] 同步前缀。
                scopeLease.ExitInline();
                await inspectedBeforeDispose.Task;
            }
        }
        finally
        {
            compositionLease.Dispose();
            outerCompositionDisposed.SetResult();
        }

        await backgroundTask;

        Assert.False(hasScopeCleanupInside);
        Assert.Equal(LifecycleCleanupJoin.External, scopeJoinInside);
        Assert.False(hasPackageCleanupInside);
        Assert.True(compositionBeforeDispose);
        Assert.False(compositionAfterDispose);
    }

    private sealed class TrackedDisposable(List<string> log, string label) : IDisposable
    {
        public void Dispose() => log.Add(label);
    }

    [Fact]
    public async Task PublicRegisterEffect_And_OwnEffect_ExecuteInLifoOrder_AndRejectAfterDisposal()
    {
        var ctx = new Context();
        var order = new List<string>();
        var published = new List<string>();

        ctx.Scope.RegisterEffect(
            () =>
            {
                order.Add("scope-register");
                return ValueTask.CompletedTask;
            },
            () => published.Add("scope-publish"),
            null,
            "test:register");
        ctx.OwnEffect(
            () =>
            {
                published.Add("ctx-own-publish");
                return new TrackedDisposable(order, "ctx-own");
            });

        Assert.Equal(["scope-publish", "ctx-own-publish"], published);

        await ctx.DisposeAsync();

        Assert.Equal(["ctx-own", "scope-register"], order);
        Assert.Throws<ObjectDisposedException>(
            () => ctx.OwnEffect(() => new TrackedDisposable(order, "late")));
        Assert.Throws<ObjectDisposedException>(
            () => ctx.Scope.RegisterEffect(() => ValueTask.CompletedTask, () => { }));
    }
}
