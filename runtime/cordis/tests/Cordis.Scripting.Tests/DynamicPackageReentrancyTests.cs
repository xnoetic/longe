using Cordis;

namespace Cordis.Scripting.Tests;

/// <summary>cleanup 中的同一 lifecycle 请求不能反向等待自己；外部调用仍须 join 完整 drain。</summary>
public class DynamicPackageReentrancyTests
{
    private const string Source = "public sealed class Probe : Cordis.Plugin { protected override void Apply(Cordis.Context context) {} }";

    [Fact]
    public async Task Successful_cleanup_after_apply_failure_does_not_leave_package_permanently_starting()
    {
        var context = new Context();
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new DynamicPackageRegistry((_, _) => ValueTask.FromResult(context.Plugin(Plugin.From((Context child) =>
        {
            child.Effect(async () =>
            {
                cleanupEntered.TrySetResult();
                await releaseCleanup.Task;
            });
            throw new InvalidOperationException("apply failed with successful cleanup");
        }))));
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        Task? stop = null;
        try
        {
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop = registry.StopAsync("probe").AsTask();
            Assert.False(stop.IsCompleted);
            releaseCleanup.TrySetResult();
            var failure = await Assert.ThrowsAsync<PluginApplyException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(failure.CleanupFailed);
            Assert.Same(failure, await Assert.ThrowsAsync<PluginApplyException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5))));
            Assert.True(await registry.UndefineAsync("probe", "owner"));
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await BoundedAsync(() => run);
            if (stop is not null) await BoundedAsync(() => stop);
            await BoundedAsync(() => registry.DisposeAsync().AsTask());
            await BoundedAsync(() => context.DisposeAsync().AsTask());
        }
    }

    [Fact]
    public async Task Stop_join_preserves_apply_failure_after_candidate_already_finished_cleanup()
    {
        await using var context = new Context();
        var candidateReady = new TaskCompletionSource<PluginHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registry = new DynamicPackageRegistry(async (_, _) =>
        {
            var candidate = context.Plugin(Plugin.From((Context _) =>
                throw new InvalidOperationException("failed before handoff")));
            candidateReady.TrySetResult(candidate);
            await releaseHandoff.Task;
            return candidate;
        });
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        Task? stop = null;
        try
        {
            var candidate = await candidateReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var failure = await Assert.ThrowsAsync<PluginApplyException>(() => candidate.Completion);
            stop = registry.StopAsync("probe").AsTask();
            Assert.False(stop.IsCompleted);
            releaseHandoff.TrySetResult();
            Assert.Same(failure, await Assert.ThrowsAsync<PluginApplyException>(() => run.WaitAsync(TimeSpan.FromSeconds(5))));
            Assert.Same(failure, await Assert.ThrowsAsync<PluginApplyException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5))));
        }
        finally
        {
            releaseHandoff.TrySetResult();
            await BoundedAsync(() => run);
            if (stop is not null) await BoundedAsync(() => stop);
        }
    }

    [Theory]
    [InlineData("stop", "stop")]
    [InlineData("stop", "undefine")]
    [InlineData("stop", "shutdown")]
    [InlineData("undefine", "stop")]
    [InlineData("undefine", "undefine")]
    [InlineData("undefine", "shutdown")]
    [InlineData("shutdown", "stop")]
    [InlineData("shutdown", "undefine")]
    [InlineData("shutdown", "shutdown")]
    public async Task Awaited_self_cleanup_does_not_cycle_and_external_callers_join(string outerOperation, string selfOperation)
    {
        await using var context = new Context();
        DynamicPackageRegistry registry = null!;
        var selfReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? selfFailure = null;
        var drained = false;
        PluginHandle? handle = null;
        registry = new DynamicPackageRegistry((_, _) => ValueTask.FromResult(handle = context.Plugin(Plugin.From(ctx =>
        {
            ctx.Effect(async () =>
            {
                // 验证实际异步 cleanup flow，不只测试回调的同步前缀。
                await Task.Yield();
                try { await Request(registry, selfOperation, "probe").WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception error) { selfFailure = error; }
                selfReturned.TrySetResult();
                await releaseTail.Task;
                drained = true;
            });
        }))));
        registry.Define("probe", Source, "owner");
        await registry.RunAsync("probe");
        var outer = Request(registry, outerOperation, "probe");
        try
        {
            await selfReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var outsideJoin = Request(registry, outerOperation, "probe");
            Assert.False(outer.IsCompleted, "outer operation returned before the rest of cleanup drained");
            Assert.False(outsideJoin.IsCompleted, "an unrelated caller bypassed the full drain");
            Assert.False(drained);
            releaseTail.TrySetResult();
            await Task.WhenAll(outer, outsideJoin).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(selfFailure);
            Assert.True(drained);
            Assert.True(handle!.IsDisposed);
            Assert.False(handle.IsActive);
        }
        finally
        {
            releaseTail.TrySetResult();
            await registry.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>Apply 失败时 disposal 由 Cordis 发起，registry 记账里没有这次 cleanup；self stop 不得反向等待 Run。</summary>
    [Theory]
    [InlineData("stop", false, false, false)]
    [InlineData("undefine", false, false, false)]
    [InlineData("shutdown", false, false, false)]
    [InlineData("stop", true, false, false)]
    [InlineData("undefine", true, false, false)]
    [InlineData("shutdown", true, false, false)]
    [InlineData("stop", false, true, true)]
    [InlineData("undefine", false, true, true)]
    [InlineData("shutdown", false, true, true)]
    [InlineData("stop", true, true, true)]
    [InlineData("undefine", true, true, true)]
    [InlineData("shutdown", true, true, true)]
    [InlineData("stop", false, true, false)]
    [InlineData("undefine", false, true, false)]
    [InlineData("shutdown", false, true, false)]
    [InlineData("stop", true, true, false)]
    [InlineData("undefine", true, true, false)]
    [InlineData("shutdown", true, true, false)]
    public async Task Failed_apply_self_cleanup_settles_the_run_and_external_callers_join(
        string selfOperation, bool yieldBeforeRequest, bool immediateFailure, bool delayHandoff)
    {
        // 死锁时 context 的 scope cleanup 也会永久卡住；收尾统一用有界等待，
        // 让主断言而不是整个测试进程挂起成为失败信号。
        var context = new Context();
        DynamicPackageRegistry registry = null!;
        var applyParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selfRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selfReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? selfFailure = null;
        var drained = false;
        Func<Context, ValueTask> apply = async ctx =>
        {
            ctx.Effect(async () =>
            {
                // 同步前缀与真实跨 await 的 continuation 必须得到相同的 exact package self-flow 判定。
                if (yieldBeforeRequest) await Task.Yield();
                try
                {
                    var request = Request(registry, selfOperation, "probe");
                    selfRequested.TrySetResult();
                    await request;
                }
                catch (Exception error) { selfFailure = error; }
                selfReturned.TrySetResult();
                await releaseTail.Task;
                drained = true;
            });
            applyParked.TrySetResult();
            // 保留已有的 candidate 交付后失败矩阵，并另测注册 disposer 后立即抛错。
            if (!immediateFailure) await releaseApply.Task;
            throw new InvalidOperationException("apply failed after registering cleanup");
        };
        registry = new DynamicPackageRegistry(async (_, _) =>
        {
            var handle = context.Plugin(Plugin.From(apply));
            // 只 park 原始 handle 的交付，不 park Apply：确定性覆盖 cleanup 先于 Candidate 赋值的窗口。
            if (delayHandoff) await releaseMount.Task;
            return handle;
        });
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        try
        {
            await applyParked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseApply.TrySetResult();
            await selfRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseMount.TrySetResult();
            await selfReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(run.IsCompleted, "the run settled before its candidate finished cleanup");
            var external = new[] { "stop", "undefine", "shutdown" }
                .Select(operation => Request(registry, operation, "probe")).ToArray();
            Assert.All(external, request => Assert.False(request.IsCompleted, "an external caller bypassed the candidate drain"));
            Assert.False(drained);
            releaseTail.TrySetResult();
            var failure = await Assert.ThrowsAsync<PluginApplyException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("apply failed after registering cleanup", failure.ToString());
            Assert.Null(selfFailure);
            Assert.True(drained);
            // 三种外部请求都要 join 同一候选终态，并原样观察同一个 apply 故障，不能把失败变成成功。
            foreach (var request in external)
            {
                var externalFailure = await Assert.ThrowsAsync<PluginApplyException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Same(failure, externalFailure);
            }
        }
        finally
        {
            releaseApply.TrySetResult();
            releaseMount.TrySetResult();
            releaseTail.TrySetResult();
            await BoundedAsync(() => registry.DisposeAsync().AsTask());
            await BoundedAsync(() => context.DisposeAsync().AsTask());
        }
    }

    /// <summary>宿主先发起 exact scope teardown 时，self stop 也不能让外部调用跳过尚未完成的 drain。</summary>
    [Theory]
    [InlineData("stop", false)]
    [InlineData("undefine", false)]
    [InlineData("shutdown", false)]
    [InlineData("stop", true)]
    [InlineData("undefine", true)]
    [InlineData("shutdown", true)]
    public async Task Host_initiated_scope_cleanup_self_stop_does_not_release_external_callers_early(string selfOperation, bool yieldBeforeRequest)
    {
        var context = new Context();
        var host = context.Fork();
        DynamicPackageRegistry registry = null!;
        var selfReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? selfFailure = null;
        var drained = false;
        PluginHandle? handle = null;
        registry = new DynamicPackageRegistry((_, _) => ValueTask.FromResult(handle = host.Plugin(Plugin.From(ctx =>
        {
            ctx.Effect(async () =>
            {
                if (yieldBeforeRequest) await Task.Yield();
                try { await Request(registry, selfOperation, "probe"); }
                catch (Exception error) { selfFailure = error; }
                selfReturned.TrySetResult();
                await releaseTail.Task;
                drained = true;
            });
        }))));
        registry.Define("probe", Source, "owner");
        await registry.RunAsync("probe");
        // 宿主拆自己的 scope：registry 既没有发起这次 disposal，也没有机会打自己的标记。
        var teardown = host.DisposeAsync().AsTask();
        try
        {
            await selfReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var outsideJoin = new[] { "stop", "undefine", "shutdown" }
                .Select(operation => Request(registry, operation, "probe")).ToArray();
            Assert.All(outsideJoin, request => Assert.False(request.IsCompleted, "an external caller bypassed the in-flight drain"));
            Assert.False(teardown.IsCompleted);
            Assert.False(drained);
            releaseTail.TrySetResult();
            await Task.WhenAll(outsideJoin.Append(teardown)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(selfFailure);
            Assert.True(drained);
            Assert.True(handle!.IsDisposed);
            Assert.False(handle.IsActive);
        }
        finally
        {
            releaseTail.TrySetResult();
            await BoundedAsync(() => registry.DisposeAsync().AsTask());
            await BoundedAsync(() => context.DisposeAsync().AsTask());
        }
    }

    // 未修复时收尾会卡住，Apply 失败用例的收尾还会重放注入的同一个 apply 故障；
    // 收尾只负责不挂死，每条实际语义都在用例主体里断言过。
    private static async Task BoundedAsync(Func<Task> work)
    {
        var task = work();
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != task) return;
        try { await task; }
        catch (Exception) { }
    }

    [Fact]
    public async Task Cleanup_of_another_package_is_not_a_self_join_bypass()
    {
        await using var context = new Context();
        DynamicPackageRegistry registry = null!;
        var enteredB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bReturned = false;
        registry = new DynamicPackageRegistry((id, _) => ValueTask.FromResult(context.Plugin(Plugin.From(ctx =>
        {
            ctx.Effect(async () =>
            {
                await Task.Yield();
                if (id == "a")
                {
                    await registry.StopAsync("b");
                    bReturned = true;
                }
                else
                {
                    enteredB.TrySetResult();
                    await releaseB.Task;
                }
            });
        }))));
        registry.Define("a", Source, "owner");
        registry.Define("b", Source, "owner");
        await registry.RunAsync("a");
        await registry.RunAsync("b");
        var stopA = registry.StopAsync("a").AsTask();
        try
        {
            await enteredB.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(bReturned);
            Assert.False(stopA.IsCompleted);
            releaseB.TrySetResult();
            await stopA.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(bReturned);
        }
        finally
        {
            releaseB.TrySetResult();
            await registry.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("stop", false)]
    [InlineData("undefine", false)]
    [InlineData("shutdown", false)]
    [InlineData("stop", true)]
    [InlineData("undefine", true)]
    [InlineData("shutdown", true)]
    public async Task Unrelated_scope_cleanup_joins_the_target_even_before_its_handoff(string operation, bool delayHandoff)
    {
        var context = new Context();
        var unrelated = context.Fork();
        var mountCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("exact target cleanup failed");
        var registry = new DynamicPackageRegistry(async (_, _) =>
        {
            var handle = context.Plugin(Plugin.From(ctx => ctx.Effect(async () =>
            {
                cleanupEntered.TrySetResult();
                await releaseTail.Task;
                throw cleanupFailure;
            })));
            mountCreated.TrySetResult();
            if (delayHandoff) await releaseMount.Task;
            return handle;
        });
        unrelated.Effect(async () =>
        {
            await Task.Yield();
            var request = Request(registry, operation, "probe");
            requested.TrySetResult(request);
            await request;
        });
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        try
        {
            await mountCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!delayHandoff) await run.WaitAsync(TimeSpan.FromSeconds(5));
            var disposal = unrelated.DisposeAsync().AsTask();
            var request = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(request.IsCompleted);
            releaseMount.TrySetResult();
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(request.IsCompleted, "a different scope was mistaken for the target's self cleanup");
            Assert.False(disposal.IsCompleted);
            releaseTail.TrySetResult();
            var requestFailure = await Assert.ThrowsAsync<AggregateException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains(cleanupFailure, requestFailure.Flatten().InnerExceptions);
            var scopeFailure = await Assert.ThrowsAsync<AggregateException>(() => disposal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains(cleanupFailure, scopeFailure.Flatten().InnerExceptions);
            if (delayHandoff) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseMount.TrySetResult();
            releaseTail.TrySetResult();
            await BoundedAsync(() => registry.DisposeAsync().AsTask());
            await BoundedAsync(() => context.DisposeAsync().AsTask());
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("undefine")]
    [InlineData("shutdown")]
    public async Task Missing_candidate_handoff_settles_when_mount_fails(string operation)
    {
        var context = new Context();
        var unrelated = context.Fork();
        var mountEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mountFailure = new InvalidOperationException("mount failed before returning a handle");
        var registry = new DynamicPackageRegistry(async (_, _) =>
        {
            mountEntered.TrySetResult();
            await releaseMount.Task;
            throw mountFailure;
        });
        unrelated.Effect(async () =>
        {
            await Task.Yield();
            var request = Request(registry, operation, "probe");
            requested.TrySetResult(request);
            await request;
        });
        registry.Define("probe", Source, "owner");
        var run = registry.RunAsync("probe").AsTask();
        try
        {
            await mountEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposal = unrelated.DisposeAsync().AsTask();
            var request = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(request.IsCompleted);
            releaseMount.TrySetResult();
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(mountFailure, failure);
            // 没有候选可回收，停止正常结算；不能永远等一个不会再到来的 identity handoff。
            await Task.WhenAll(request, disposal).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseMount.TrySetResult();
            await BoundedAsync(() => registry.DisposeAsync().AsTask());
            await BoundedAsync(() => context.DisposeAsync().AsTask());
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("undefine")]
    [InlineData("shutdown")]
    public async Task Active_inherited_cleanup_requests_self_but_suppressed_flow_joins(string operation)
    {
        var context = new Context();
        var host = context.Fork();
        var externalRequested = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selfReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DynamicPackageRegistry registry = null!;
        Task? independent = null;
        registry = new DynamicPackageRegistry((_, _) => ValueTask.FromResult(host.Plugin(Plugin.From(ctx => ctx.Effect(async () =>
        {
            await Task.Yield();
            // 显式脱离 execution context 的调用是真正外部 join，不能靠同一 callback 的时序拿到特例。
            using (ExecutionContext.SuppressFlow())
            {
                independent = Task.Run(() =>
                {
                    var request = Request(registry, operation, "probe");
                    externalRequested.TrySetResult(request);
                    return request;
                });
            }
            await externalRequested.Task;
            // 继承 active cleanup 的子任务与普通 await continuation 一样只重复请求，不声称 drain 完成。
            await Task.Run(async () =>
            {
                await Task.Yield();
                await Request(registry, operation, "probe");
            });
            selfReturned.TrySetResult();
            await releaseTail.Task;
        })))));
        registry.Define("probe", Source, "owner");
        await registry.RunAsync("probe");
        var teardown = host.DisposeAsync().AsTask();
        try
        {
            await selfReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var external = await externalRequested.Task;
            Assert.False(external.IsCompleted);
            Assert.False(teardown.IsCompleted);
            releaseTail.TrySetResult();
            await Task.WhenAll(teardown, external, independent!).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseTail.TrySetResult();
            await BoundedAsync(() => registry.DisposeAsync().AsTask());
            await BoundedAsync(() => context.DisposeAsync().AsTask());
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("undefine")]
    [InlineData("shutdown")]
    public async Task Inherited_frame_expires_when_its_callback_ends_even_while_the_scope_is_unloading(string operation)
    {
        var context = new Context();
        var host = context.Fork();
        var nextCallbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInherited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DynamicPackageRegistry registry = null!;
        Task? inherited = null;
        registry = new DynamicPackageRegistry((_, _) => ValueTask.FromResult(host.Plugin(Plugin.From(ctx =>
        {
            ctx.Effect(async () =>
            {
                nextCallbackEntered.TrySetResult();
                await releaseTail.Task;
            });
            ctx.Effect(async () =>
            {
                await Task.Yield();
                inherited = Task.Run(async () =>
                {
                    await releaseInherited.Task;
                    var request = Request(registry, operation, "probe");
                    requested.TrySetResult(request);
                    await request;
                });
            });
        }))));
        registry.Define("probe", Source, "owner");
        await registry.RunAsync("probe");
        var teardown = host.DisposeAsync().AsTask();
        try
        {
            // LIFO 下一 callback 已进入，说明创建 inherited task 的那一帧确实已经结束。
            await nextCallbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseInherited.TrySetResult();
            var request = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(request.IsCompleted, "an expired callback frame granted a stale self-join bypass");
            Assert.False(teardown.IsCompleted);
            releaseTail.TrySetResult();
            await Task.WhenAll(teardown, request, inherited!).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseInherited.TrySetResult();
            releaseTail.TrySetResult();
            await BoundedAsync(() => registry.DisposeAsync().AsTask());
            await BoundedAsync(() => context.DisposeAsync().AsTask());
        }
    }

    private static Task Request(DynamicPackageRegistry registry, string operation, string id) => operation switch
    {
        "stop" => registry.StopAsync(id).AsTask(),
        "undefine" => registry.UndefineAsync(id, "owner").AsTask(),
        "shutdown" => registry.DisposeAsync().AsTask(),
        _ => throw new ArgumentException("Unknown test operation."),
    };
}
