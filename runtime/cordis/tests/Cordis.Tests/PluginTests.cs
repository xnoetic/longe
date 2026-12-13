using Cordis;

namespace Cordis.Tests;

public class PluginTests
{
    private interface IFoo
    {
    }

    private sealed class Foo : IFoo
    {
    }

    private interface IBar
    {
    }

    private sealed class Bar : IBar
    {
    }

    private sealed class ThrowingConfigPlugin : IPlugin, IConfigurablePlugin
    {
        public void AcceptConfig(object? config) => throw new InvalidOperationException("config failed");

        public ValueTask ApplyAsync(Context context) => default;
    }

    [Fact]
    public void Plugin_without_inject_applies_immediately()
    {
        var ctx = new Context();
        var applied = 0;

        var handle = ctx.Plugin(Plugin.From(_ => applied++));

        Assert.True(handle.IsActive);
        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task Plugin_waits_for_injected_services_then_applies()
    {
        var ctx = new Context();
        var applied = 0;

        var handle = ctx.Plugin(Plugin.From(_ => applied++, typeof(IFoo)));

        Assert.False(handle.IsActive);
        Assert.Equal(0, applied);

        var registration = ctx.Provide<IFoo>(new Foo());
        await registration.Completion;

        Assert.True(handle.IsActive);
        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task Plugin_deactivates_when_a_dependency_disappears_and_reactivates_on_return()
    {
        var ctx = new Context();
        var applied = 0;
        var disposed = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            applied++;
            c.Effect(() => disposed++);
        }, typeof(IFoo)));

        var registration = ctx.Provide<IFoo>(new Foo());
        await registration.Completion;
        Assert.Equal(1, applied);
        Assert.Equal(0, disposed);

        await registration.DisposeAsync();
        Assert.False(handle.IsActive);
        Assert.Equal(1, disposed);

        registration = ctx.Provide<IFoo>(new Foo());
        await registration.Completion;
        Assert.True(handle.IsActive);
        Assert.Equal(2, applied);
        Assert.Equal(1, disposed);
    }

    [Fact]
    public async Task Dependency_removal_emits_pending_phase()
    {
        var ctx = new Context();
        try
        {
            var handle = ctx.Plugin(Plugin.From(_ => { }, typeof(IFoo)));
            var registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Active, handle.Phase);

            await registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Pending, handle.Phase);
            Assert.False(handle.IsActive);
            Assert.Null(ctx.Get<IFoo>());

            // dep 再到达：新 desired generation 重激活到 Active，恢复成功。
            registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Active, handle.Phase);
            Assert.True(handle.IsActive);
        }
        finally
        {
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task Settled_failed_plugin_returns_to_pending_on_dep_removal()
    {
        var ctx = new Context();
        try
        {
            var facts = new List<FiberStatusFact>();
            ctx.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact => facts.Add(fact));
            var applied = 0;
            var failApply = true;
            var handle = ctx.Plugin(Plugin.From(_ =>
            {
                applied++;
                if (failApply)
                {
                    throw new InvalidOperationException("apply failed");
                }
            }, typeof(IFoo)));
            await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(FiberPhase.Pending, Assert.Single(facts).Phase);
            var registration = ctx.Provide<IFoo>(new Foo());
            var failed = await Assert.ThrowsAsync<PluginApplyException>(
                () => handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(PluginRowPhase.Failed, handle.Phase);
            var snapshot = ctx.Registry.SnapshotFibers();
            Assert.Equal(FiberPhase.Failed, snapshot.Single(f => f.FiberId == handle.FiberId).Phase);
            var failedGeneration = facts[^1].Generation;
            facts.Clear();

            await registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var pending = Assert.Single(facts);
            Assert.Equal(FiberPhase.Pending, pending.Phase);
            Assert.True(pending.Generation > failedGeneration);
            Assert.Equal(PluginRowPhase.Pending, handle.Phase);
            Assert.False(handle.IsActive);
            Assert.Null(ctx.Get<IFoo>());
            snapshot = ctx.Registry.SnapshotFibers();
            Assert.Equal(FiberPhase.Pending, snapshot.Single(f => f.FiberId == handle.FiberId).Phase);

            // dep 再到达且 apply 成功：完整恢复 Active——不是仅再次 throw。
            failApply = false;
            registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Active, handle.Phase);
            Assert.Equal(2, applied);
            snapshot = ctx.Registry.SnapshotFibers();
            Assert.Equal(FiberPhase.Active, snapshot.Single(f => f.FiberId == handle.FiberId).Phase);
        }
        finally
        {
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task Deactivation_fact_sequence_is_unloading_then_pending()
    {
        var ctx = new Context();
        try
        {
            var facts = new List<FiberStatusFact>();
            ctx.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact => facts.Add(fact));
            var handle = ctx.Plugin(Plugin.From(_ => { }, typeof(IFoo)));
            var registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            facts.Clear();

            await registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(
                [FiberPhase.Unloading, FiberPhase.Pending],
                facts.Select(f => f.Phase).ToArray());
            Assert.Equal(PluginRowPhase.Pending, handle.Phase);

            // dep 再到达 → Loading + Active 事实序列完整。
            facts.Clear();
            registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(
                [FiberPhase.Loading, FiberPhase.Active],
                facts.Select(f => f.Phase).ToArray());
        }
        finally
        {
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task Cleanup_blocking_does_not_emit_premature_pending()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = 0;
        Task removal = Task.CompletedTask;
        try
        {
            var handle = ctx.Plugin(Plugin.From(c =>
            {
                c.Effect(async () =>
                {
                    disposed++;
                    cleanupStarted.TrySetResult();
                    await releaseCleanup.Task;
                });
            }, typeof(IFoo)));
            var registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Active, handle.Phase);

            // dep 移除：deactivation 启动但 cleanup 阻塞 → Pending 不提前。
            removal = registration.DisposeAsync().AsTask();
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Unloading, handle.Phase);
            Assert.False(removal.IsCompleted);

            releaseCleanup.TrySetResult();
            await removal.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Pending, handle.Phase);
            Assert.Equal(1, disposed);
        }
        finally
        {
            // 任何前置断言失败都必须放行 cleanup 并收口 Context，否则
            // Dispose 永久等 releaseCleanup。
            releaseCleanup.TrySetResult();
            try { await removal.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 收口 */ }
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task Cleanup_failure_does_not_emit_pending()
    {
        var ctx = new Context();
        try
        {
            var handle = ctx.Plugin(Plugin.From(c =>
            {
                c.Effect(() => throw new InvalidOperationException("cleanup failed"));
            }, typeof(IFoo)));
            var registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Active, handle.Phase);

            // cleanup 失败 → deactivation settlement 失败 → Pending 不发出。
            // Assert.ThrowsAsync 验证的是已注入 cleanup 失败的 AggregateException，
            // 不是宽泛吞异常。
            var failure = await Assert.ThrowsAsync<AggregateException>(
                () => registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("cleanup failed", failure.Message);
            Assert.Equal(PluginRowPhase.Unloading, handle.Phase);
            Assert.Null(ctx.Get<IFoo>());
        }
        finally
        {
            // Context teardown 触发 residue retry，同样失败——显式 try/finally
            // 确保 Context 始终被 dispose，避免 residue 泄漏到后续测试。
            try
            {
                await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (AggregateException failure)
            {
                Assert.All(failure.Flatten().InnerExceptions,
                    error => Assert.Equal("cleanup failed", error.Message));
            }
        }
    }

    [Fact]
    public async Task Dep_rearrival_during_deactivation_superseded_pending_emit()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task removal = Task.CompletedTask;
        try
        {
            var facts = new List<FiberStatusFact>();
            ctx.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact => facts.Add(fact));
            var applied = 0;
            var handle = ctx.Plugin(Plugin.From(c =>
            {
                applied++;
                c.Effect(async () =>
                {
                    cleanupStarted.TrySetResult();
                    await releaseCleanup.Task;
                });
            }, typeof(IFoo)));
            var registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Active, handle.Phase);
            var genAfterActivation = facts[^1].Generation;

            // dep 移除 → deactivation 启动但 cleanup 阻塞。
            removal = registration.DisposeAsync().AsTask();
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Unloading, handle.Phase);
            facts.Clear();

            // dep 在 cleanup 期间重新出现 → 新 desired generation 替代旧 deactivation。
            // 新 provide 的 converge 等待旧 deactivation 完成（_lifecycle 串行），
            // 所以先放行 cleanup，再 await provide 的 Completion。
            registration = ctx.Provide<IFoo>(new Foo());
            releaseCleanup.TrySetResult();
            await removal.WaitAsync(TimeSpan.FromSeconds(10));
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

            // 重激活到 Active：旧 deactivation 的 Pending emit 被 IsCurrent 拒绝，
            // 不会出现在新 generation 的事实序列中。Loading/Active 事实的
            // Generation 严格大于 dep-removal 前的 generation。
            Assert.Equal(PluginRowPhase.Active, handle.Phase);
            Assert.Equal(2, applied);
            var reactivationGen = facts[^1].Generation;
            Assert.True(reactivationGen > genAfterActivation,
                $"generation 应前进：{genAfterActivation} → {reactivationGen}");
            Assert.DoesNotContain(facts, f => f.Phase == FiberPhase.Pending);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            try { await removal.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 收口 */ }
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Fact]
    public async Task Terminal_dispose_during_deactivation_does_not_emit_pending()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var facts = new List<FiberStatusFact>();
        ctx.On<FiberStatusFact>(FiberLifecycleEvents.Status, fact => facts.Add(fact));
        Task removal = Task.CompletedTask;
        PluginHandle handle;
        try
        {
            handle = ctx.Plugin(Plugin.From(c =>
            {
                c.Effect(async () =>
                {
                    cleanupStarted.TrySetResult();
                    await releaseCleanup.Task;
                });
            }, typeof(IFoo)));
            var registration = ctx.Provide<IFoo>(new Foo());
            await registration.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Active, handle.Phase);

            removal = registration.DisposeAsync().AsTask();
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(PluginRowPhase.Unloading, handle.Phase);
            facts.Clear();

            // terminal dispose 在 cleanup 仍阻塞时启动（不是先放行再 dispose）。
            var disposal = ctx.DisposeAsync().AsTask();
            releaseCleanup.TrySetResult();
            await removal.WaitAsync(TimeSpan.FromSeconds(10));
            await disposal.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            releaseCleanup.TrySetResult();
            try { await removal.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 收口 */ }
            try { await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)); } catch { /* 已 dispose 或 residue */ }
        }

        // terminal dispose 后：Phase 为 Disposed、Registry terminal。dispose 前
        // 到达的 Pending（dep-removal 时未 Disposed，合法 emit）允许存在；真正约束
        // 是序列在 Disposed 收尾、Disposed 之后无新 Pending。
        Assert.Equal(PluginRowPhase.Disposed, handle.Phase);
        Assert.Equal(FiberPhase.Disposed, facts[^1].Phase);
        var disposedIndex = facts.FindIndex(f => f.Phase == FiberPhase.Disposed);
        Assert.DoesNotContain(facts.Skip(disposedIndex + 1), f => f.Phase == FiberPhase.Pending);
        // terminal dispose 后 fiber 被 CompleteUntrack 移出 Registry。
        Assert.DoesNotContain(ctx.Registry.SnapshotFibers(), f => f.FiberId == handle.FiberId);
    }

    [Fact]
    public async Task Inject_shorthand_mounts_a_delegate_with_dependencies()
    {
        var ctx = new Context();
        var applied = 0;

        ctx.Inject(new[] { typeof(IFoo) }, _ => applied++);
        Assert.Equal(0, applied);

        var registration = ctx.Provide<IFoo>(new Foo());
        await registration.Completion;
        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task Handle_dispose_unmounts_and_reclaims_effects()
    {
        var ctx = new Context();
        var disposed = 0;
        var handle = ctx.Plugin(Plugin.From(c => c.Effect(() => disposed++)));

        await handle.DisposeAsync();

        Assert.False(handle.IsActive);
        Assert.Equal(1, disposed);
    }

    [Fact]
    public async Task Parent_scope_disposal_untracks_the_handle_and_prevents_restart()
    {
        var ctx = new Context();
        var applied = 0;
        var disposed = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            applied++;
            c.Effect(() => disposed++);
        }));

        await ctx.DisposeAsync();
        await handle.RestartAsync();

        Assert.False(handle.IsActive);
        Assert.Equal(1, applied);
        Assert.Equal(1, disposed);
    }

    [Fact]
    public async Task Superseded_context_keeps_its_old_activation_generation_after_restart()
    {
        // R02 #1028 身份合同：激活代次的 exact authority 是 context 自身的 activation
        //（DesiredState >> 1）。restart 后旧 context 仍报旧 generation、新 context 报
        // 新 generation；FiberId 跨 restart 稳定（挂载轴），代次与连接 epoch 不互替。
        var ctx = new Context();
        Context? first = null;
        Context? second = null;
        var applied = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            if (applied++ == 0)
            {
                first = c;
            }
            else
            {
                second = c;
            }
        }));
        await handle.AwaitSettledAsync();

        Assert.NotNull(first);
        var firstGeneration = first.ActivationGeneration;
        var firstFiber = first.FiberId;
        Assert.NotNull(firstGeneration);

        await handle.RestartAsync();
        await handle.AwaitSettledAsync();

        Assert.NotNull(second);
        var secondGeneration = second.ActivationGeneration;
        Assert.NotNull(secondGeneration);
        Assert.NotEqual(firstGeneration, secondGeneration);
        // 旧 context 冻结在旧代；新 context 报新代；fiber 身份不变。
        Assert.Equal(firstGeneration, first.ActivationGeneration);
        Assert.Equal(secondGeneration, second.ActivationGeneration);
        Assert.Equal(firstFiber, second.FiberId);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Restart_reapplies_an_active_plugin()
    {
        var ctx = new Context();
        var applied = 0;
        var disposed = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            applied++;
            c.Effect(() => disposed++);
        }));

        await handle.RestartAsync();

        Assert.True(handle.IsActive);
        Assert.Equal(2, applied);
        Assert.Equal(1, disposed);
    }

    [Fact]
    public async Task Restart_of_a_plugin_whose_dependency_left_goes_back_to_pending()
    {
        var ctx = new Context();
        var registration = ctx.Provide<IFoo>(new Foo());
        await registration.Completion;
        var applied = 0;
        var handle = ctx.Plugin(Plugin.From(_ => applied++, typeof(IFoo)));
        Assert.Equal(1, applied);

        // Simulate: dependency removed and handle deactivated by the registry,
        // then a manual restart request while pending — must stay inactive.
        await registration.DisposeAsync();
        await handle.RestartAsync();

        Assert.False(handle.IsActive);
        Assert.Equal(1, applied);
    }

    [Fact]
    public void Config_is_delivered_before_apply()
    {
        var ctx = new Context();
        string? seen = null;

        ctx.Plugin(Plugin.From<string>((_, config) => seen = config), "hello");

        Assert.Equal("hello", seen);
    }

    [Fact]
    public async Task Inject_attribute_on_class_plugins_is_honored()
    {
        var ctx = new Context();
        NeedsFoo.Applied = 0;

        var handle = ctx.Plugin<NeedsFoo>();
        Assert.False(handle.IsActive);
        Assert.Equal(0, NeedsFoo.Applied);

        var registration = ctx.Provide<IFoo>(new Foo());
        await registration.Completion;
        Assert.True(handle.IsActive);
        Assert.Equal(1, NeedsFoo.Applied);
    }

    [Fact]
    public async Task Failing_apply_faults_completion_and_reclaims_the_scope()
    {
        var ctx = new Context();
        var disposed = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            c.Effect(() => disposed++);
            throw new InvalidOperationException("apply failed");
        }));

        await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);

        Assert.False(handle.IsActive);
        Assert.Equal(1, disposed);
    }

    /// <summary>
    /// Cordis 4.0.0-rc.12（dsh #7917，v0.48 Q8 #1166）：没有处于活动状态（例如失败）的 fiber 被回收后也落到 Disposed。
    /// </summary>
    [Fact]
    public async Task Disposing_a_failed_plugin_settles_to_disposed()
    {
        await using var ctx = new Context();
        var handle = ctx.Plugin(Plugin.From(_ => throw new InvalidOperationException("apply failed")));
        await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        Assert.Equal(PluginRowPhase.Failed, handle.Phase);

        await handle.DisposeAsync();

        Assert.Equal(PluginRowPhase.Disposed, handle.Phase);
    }

    [Fact]
    public async Task Failing_config_faults_the_published_completion()
    {
        var ctx = new Context();
        var handle = ctx.Plugin(new ThrowingConfigPlugin());

        var failure = await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);

        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.False(handle.IsActive);
        await handle.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Failing_apply_can_dispose_its_handle_during_rollback()
    {
        var ctx = new Context();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PluginHandle? handle = null;
        handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            c.Effect(async () => await handle!.DisposeAsync());
            applyStarted.SetResult();
            await failApply.Task;
            throw new InvalidOperationException("apply failed");
        })));
        await applyStarted.Task;

        failApply.SetResult();

        await Assert.ThrowsAsync<PluginApplyException>(
            () => handle.Completion.WaitAsync(TimeSpan.FromSeconds(2)));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Plugin_context_can_resolve_injected_service()
    {
        var ctx = new Context();
        var registration = ctx.Provide<IFoo>(new Foo());
        await registration.Completion;
        IFoo? resolved = null;

        ctx.Plugin(Plugin.From(c => resolved = c.Require<IFoo>(), typeof(IFoo)));

        Assert.NotNull(resolved);
    }

    [Fact]
    public async Task Mounting_on_a_disposed_context_throws()
    {
        var ctx = new Context();
        var fork = ctx.Fork();
        await fork.Scope.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => fork.Plugin(Plugin.From(_ => { })));
    }

    [Fact]
    public async Task Provider_unload_returns_dependent_plugins_to_pending()
    {
        var ctx = new Context();
        var applied = 0;
        ctx.Plugin(Plugin.From(_ => applied++, typeof(IFoo)));

        var provider = ctx.Plugin(Plugin.From(c => c.Provide<IFoo>(new Foo())));
        await provider.Completion;
        Assert.True(provider.IsActive);
        Assert.Equal(1, applied);

        await provider.DisposeAsync();

        Assert.False(ctx.Has<IFoo>());
        Assert.Equal(1, applied);

        var replacement = ctx.Provide<IFoo>(new Foo());
        await replacement.Completion;
        Assert.Equal(2, applied);
    }

    [Fact]
    public async Task Failing_provider_never_publishes_reserved_services()
    {
        var ctx = new Context();
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceRegistration? registration = null;
        var applied = 0;
        var serviceEvents = 0;
        var dependent = ctx.Plugin(Plugin.From(
            _ => Interlocked.Increment(ref applied),
            typeof(IFoo)));
        ctx.On<Type>(LifecycleEvents.Service, _ => serviceEvents++);
        var provider = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            registration = c.Provide<IFoo>(new Foo());
            reserved.SetResult();
            await failApply.Task;
            throw new InvalidOperationException("apply failed");
        })));
        await reserved.Task;

        Assert.False(provider.IsActive);
        Assert.False(ctx.Has<IFoo>());
        Assert.Null(ctx.Get<IFoo>());
        Assert.DoesNotContain(typeof(IFoo), ctx.Registry.Keys);
        Assert.False(dependent.IsActive);
        Assert.Equal(0, applied);
        Assert.Equal(0, serviceEvents);

        failApply.SetResult();
        await Assert.ThrowsAsync<PluginApplyException>(() => provider.Completion);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registration!.Completion);

        Assert.False(ctx.Has<IFoo>());
        Assert.Equal(0, applied);
        Assert.Equal(0, serviceEvents);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Reserved_service_key_rejects_a_duplicate_provider()
    {
        var ctx = new Context();
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new Foo();
        var provider = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            c.Provide<IFoo>(original);
            reserved.SetResult();
            await finishApply.Task;
        })));
        await reserved.Task;

        var failure = Assert.Throws<InvalidOperationException>(
            () => ctx.Provide<IFoo>(new Foo()));

        Assert.Contains(typeof(IFoo).FullName!, failure.Message);
        Assert.False(ctx.Has<IFoo>());
        finishApply.SetResult();
        await provider.Completion;
        Assert.Same(original, ctx.Require<IFoo>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Provider_disposed_during_apply_never_publishes_reserved_services()
    {
        var ctx = new Context();
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var serviceEvents = 0;
        ctx.Plugin(Plugin.From(_ => Interlocked.Increment(ref applied), typeof(IFoo)));
        ctx.On<Type>(LifecycleEvents.Service, _ => serviceEvents++);
        var provider = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            c.Provide<IFoo>(new Foo());
            reserved.SetResult();
            await finishApply.Task;
        })));
        await reserved.Task;

        var disposal = provider.DisposeAsync().AsTask();
        Assert.False(ctx.Has<IFoo>());
        finishApply.SetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(provider.IsActive);
        Assert.False(ctx.Has<IFoo>());
        Assert.Equal(0, applied);
        Assert.Equal(0, serviceEvents);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Provider_publishes_forked_services_as_one_updated_batch()
    {
        var ctx = new Context();
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Context? providerContext = null;
        ServiceRegistration? fooRegistration = null;
        ServiceRegistration? barRegistration = null;
        var original = new Foo();
        var replacement = new Foo();
        var applied = 0;
        var sawBar = false;
        var serviceEvents = 0;
        var dependent = ctx.Plugin(Plugin.From(c =>
        {
            Interlocked.Increment(ref applied);
            sawBar = c.Has<IBar>();
            Assert.Same(replacement, c.Require<IFoo>());
            c.Require<IBar>();
        }, typeof(IFoo)));
        ctx.On<Type>(LifecycleEvents.Service, _ => serviceEvents++);
        var provider = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            providerContext = c;
            fooRegistration = c.Provide<IFoo>(original);
            barRegistration = c.Fork().Provide<IBar>(new Bar());
            reserved.SetResult();
            await finishApply.Task;
        })));
        await reserved.Task;
        var earlyFooCompletion = fooRegistration!.Completion;
        var earlyBarCompletion = barRegistration!.Completion;

        await providerContext!.SetAsync<IFoo>(replacement);
        Assert.False(provider.IsActive);
        Assert.False(ctx.Has<IFoo>());
        Assert.False(ctx.Has<IBar>());
        Assert.False(earlyFooCompletion.IsCompleted);
        Assert.False(earlyBarCompletion.IsCompleted);
        Assert.Equal(0, applied);
        Assert.Equal(0, serviceEvents);

        finishApply.SetResult();
        await provider.Completion;
        await Task.WhenAll(earlyFooCompletion, earlyBarCompletion);
        await dependent.AwaitSettledAsync();

        Assert.True(provider.IsActive);
        Assert.True(ctx.Has<IFoo>());
        Assert.True(ctx.Has<IBar>());
        Assert.Same(replacement, ctx.Require<IFoo>());
        Assert.True(sawBar);
        Assert.Equal(1, applied);
        Assert.Equal(2, serviceEvents);
        Assert.Same(earlyFooCompletion, fooRegistration.Completion);
        Assert.Same(earlyBarCompletion, barRegistration.Completion);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Removing_a_reserved_service_settles_without_publication()
    {
        var ctx = new Context();
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceRegistration? registration = null;
        var applied = 0;
        var serviceEvents = 0;
        ctx.Plugin(Plugin.From(_ => Interlocked.Increment(ref applied), typeof(IFoo)));
        ctx.On<Type>(LifecycleEvents.Service, _ => serviceEvents++);
        var provider = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            registration = c.Provide<IFoo>(new Foo());
            reserved.SetResult();
            await finishApply.Task;
        })));
        await reserved.Task;

        await registration!.DisposeAsync();
        await registration.Completion;

        Assert.False(ctx.Has<IFoo>());
        Assert.Equal(0, applied);
        Assert.Equal(0, serviceEvents);
        finishApply.SetResult();
        await provider.Completion;
        Assert.True(provider.IsActive);
        Assert.False(ctx.Has<IFoo>());
        Assert.Equal(0, applied);
        Assert.Equal(0, serviceEvents);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Unloading_fork_invalidates_its_reserved_service_before_batch_commit()
    {
        var ctx = new Context();
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Context? child = null;
        ServiceRegistration? registration = null;
        var applied = 0;
        var serviceEvents = 0;
        ctx.Plugin(Plugin.From(_ => Interlocked.Increment(ref applied), typeof(IFoo)));
        ctx.On<Type>(LifecycleEvents.Service, _ => serviceEvents++);
        var provider = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            child = c.Fork();
            registration = child.Provide<IFoo>(new Foo());
            child.Effect(async () =>
            {
                cleanupStarted.SetResult();
                await releaseCleanup.Task;
            });
            reserved.SetResult();
            await finishApply.Task;
        })));
        await reserved.Task;

        var childDisposal = child!.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        finishApply.SetResult();
        await provider.Completion;
        await registration!.Completion;

        Assert.False(ctx.Has<IFoo>());
        Assert.Equal(0, applied);
        Assert.Equal(0, serviceEvents);
        Assert.False(childDisposal.IsCompleted);
        releaseCleanup.SetResult();
        await childDisposal;
        await ctx.DisposeAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Required_child_failure_even_without_await_fails_exact_parent(bool asynchronous, bool forked)
    {
        await using var ctx = new Context();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new InvalidOperationException("required child failed");
        var cleanup = new List<string>();
        PluginHandle? child = null;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Effect(() => cleanup.Add("parent"));
            c.Provide<IFoo>(new Foo());
            child = (forked ? c.Fork().Fork() : c).Plugin(Plugin.From(async n =>
            {
                n.Effect(() => cleanup.Add("child"));
                if (asynchronous)
                {
                    await release.Task;
                }

                throw primary;
            }));
        }));

        release.SetResult();
        var failure = await Assert.ThrowsAsync<PluginApplyException>(
            () => parent.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(primary, Assert.IsType<PluginApplyException>(failure.InnerException).InnerException);
        Assert.False(parent.IsActive);
        Assert.False(ctx.Has<IFoo>());
        Assert.True(child!.IsDisposed);
        Assert.Equal(["child", "parent"], cleanup);
    }

    [Fact]
    public async Task Required_blocked_child_holds_parent_completion_and_publication()
    {
        await using var ctx = new Context();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceRegistration? registration = null;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            registration = c.Provide<IFoo>(new Foo());
            c.Plugin(Plugin.From(async _ => await release.Task));
        }));

        try
        {
            Assert.False(parent.Completion.IsCompleted);
            Assert.False(parent.IsActive);
            Assert.False(registration!.Completion.IsCompleted);
            Assert.False(ctx.Has<IFoo>());
        }
        finally
        {
            release.SetResult();
        }

        await parent.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await registration!.Completion;
        Assert.True(parent.IsActive);
        Assert.True(ctx.Has<IFoo>());
    }

    [Fact]
    public async Task Required_child_depending_on_unpublished_parent_service_is_rejected_without_deadlock()
    {
        await using var ctx = new Context();
        var applied = 0;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Provide<IFoo>(new Foo());
            c.Plugin(Plugin.From(_ => applied++, typeof(IFoo)));
        }));

        var failure = await Assert.ThrowsAsync<PluginApplyException>(
            () => parent.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("required", failure.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(typeof(IFoo).FullName!, failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, applied);
        Assert.False(ctx.Has<IFoo>());
    }

    [Fact]
    public async Task Reactive_inject_can_wait_for_parent_publication()
    {
        await using var ctx = new Context();
        PluginHandle? child = null;
        var applied = 0;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Provide<IFoo>(new Foo());
            child = c.Inject([typeof(IFoo)], _ => applied++);
            Assert.False(child.IsActive);
        }));

        await parent.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await child!.AwaitSettledAsync();
        Assert.True(parent.IsActive);
        Assert.True(child.IsActive);
        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task Required_blocked_child_owner_cancellation_reclaims_all_effects()
    {
        await using var ctx = new Context();
        var cleanup = new List<string>();
        PluginHandle? child = null;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Effect(() => cleanup.Add("parent"));
            c.Provide<IFoo>(new Foo());
            child = c.Plugin(Plugin.From(async n =>
            {
                n.Effect(() => cleanup.Add("child"));
                n.On("required-child-probe", () => throw new InvalidOperationException("leaked listener"));
                await Task.Delay(Timeout.InfiniteTimeSpan, n.Scope.Cancellation);
            }));
        }));

        await parent.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await parent.Completion;
        Assert.True(child!.IsDisposed);
        Assert.False(ctx.Has<IFoo>());
        Assert.Empty(ctx.Registry.SnapshotServices());
        Assert.Equal(["child", "parent"], cleanup);
        await ctx.EmitAsync("required-child-probe");
    }

    [Fact]
    public async Task Required_child_primary_precedes_parent_cleanup_failure_without_replaying_successes()
    {
        await using var ctx = new Context();
        var primary = new InvalidOperationException("child primary");
        var cleanup = new InvalidOperationException("parent cleanup");
        var failedRuns = 0;
        var successfulRuns = 0;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Effect(() => successfulRuns++);
            c.Effect(() =>
            {
                if (++failedRuns == 1)
                {
                    throw cleanup;
                }
            });
            c.Plugin(Plugin.From(_ => throw primary));
        }));

        var failure = await Assert.ThrowsAsync<PluginApplyException>(() => parent.Completion);
        Assert.True(failure.CleanupFailed);
        var aggregate = Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Same(primary, Assert.IsType<PluginApplyException>(aggregate.InnerExceptions[0]).InnerException);
        Assert.Same(cleanup, Assert.Single(Assert.IsType<AggregateException>(aggregate.InnerExceptions[1]).Flatten().InnerExceptions));
        Assert.Equal(1, failedRuns);
        Assert.Equal(1, successfulRuns);
        await parent.DisposeAsync();
        Assert.Equal(2, failedRuns);
        Assert.Equal(1, successfulRuns);
    }

    [Fact]
    public async Task Explicit_optional_async_failure_does_not_block_parent_and_remains_owned_and_supervised()
    {
        await using var ctx = new Context();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alarm = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new InvalidOperationException("optional failed");
        ctx.On<Exception, string>(LifecycleEvents.Error, (failure, _) => alarm.TrySetResult(failure));
        PluginHandle? child = null;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            child = c.Plugin(Plugin.From(async _ =>
            {
                await release.Task;
                throw primary;
            }), PluginMountPolicy.Optional);
        }));

        Assert.True(parent.IsActive);
        Assert.True(parent.Completion.IsCompletedSuccessfully);
        release.SetResult();
        var failure = await Assert.ThrowsAsync<PluginApplyException>(() => child!.Completion);
        Assert.Same(primary, failure.InnerException);
        Assert.Same(failure, await alarm.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await parent.DisposeAsync();
        Assert.True(child!.IsDisposed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Required_failure_cancels_sibling_awaited_inside_parent_apply_and_joins_producer(bool lateFork, bool failCleanup)
    {
        await using var ctx = new Context();
        var primary = new InvalidOperationException("required sibling primary");
        var cleanupFailure = new InvalidOperationException("parent cleanup failure");
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentResumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseParent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentCleanup = 0;
        var childCleanup = 0;
        Context? fork = null;
        PluginHandle? failed = null;
        var parent = ctx.Plugin(Plugin.From(async c =>
        {
            c.Effect(() =>
            {
                if (++parentCleanup == 1 && failCleanup)
                {
                    throw cleanupFailure;
                }
            });
            c.Provide<IFoo>(new Foo());
            fork = c.Fork();
            var blocked = c.Plugin(Plugin.From(async n =>
            {
                n.Effect(() => childCleanup++);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, n.Scope.Cancellation);
                }
                finally
                {
                    cancelled.TrySetResult();
                }
            }));
            if (!lateFork)
            {
                failed = c.Plugin(Plugin.From(_ => throw primary));
            }

            await blocked.Completion;
            parentResumed.SetResult();
            await releaseParent.Task;
            c.Scope.Cancellation.ThrowIfCancellationRequested();
        }));
        if (lateFork)
        {
            failed = fork!.Plugin(Plugin.From(_ => throw primary));
        }

        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await parentResumed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(parent.Completion.IsCompleted);
            Assert.Equal(0, parentCleanup);
            Assert.False(ctx.Has<IFoo>());
            releaseParent.SetResult();
            var failure = await Assert.ThrowsAsync<PluginApplyException>(
                () => parent.Completion.WaitAsync(TimeSpan.FromSeconds(2)));
            var childFailure = await Assert.ThrowsAsync<PluginApplyException>(() => failed!.Completion);
            Assert.Same(primary, childFailure.InnerException);
            Assert.Equal(failCleanup, failure.CleanupFailed);
            if (failCleanup)
            {
                var aggregate = Assert.IsType<AggregateException>(failure.InnerException);
                Assert.Same(childFailure, aggregate.InnerExceptions[0]);
                Assert.Same(cleanupFailure, Assert.Single(Assert.IsType<AggregateException>(aggregate.InnerExceptions[1]).Flatten().InnerExceptions));
            }
            else
            {
                Assert.Same(childFailure, failure.InnerException);
            }

            Assert.Equal(1, parentCleanup);
            Assert.Equal(1, childCleanup);
        }
        finally
        {
            releaseParent.TrySetResult();
            await parent.DisposeAsync();
        }
    }

    [Fact]
    public async Task Generic_optional_child_waits_for_parent_service_instead_of_treating_policy_as_config()
    {
        await using var ctx = new Context();
        PluginHandle? child = null;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Provide<IFoo>(new Foo());
            child = c.Plugin<GenericConfigChild>(PluginMountPolicy.Optional);
            Assert.False(child.IsActive);
        }));

        await parent.Completion;
        await child!.AwaitSettledAsync();
        Assert.True(parent.IsActive);
        Assert.True(child.IsActive);
        Assert.Null(child.Config);
        Assert.Null(Assert.IsType<GenericConfigChild>(child.Plugin).ReceivedConfig);
    }

    [Fact]
    public async Task Generic_optional_child_forwards_config_separately_from_policy()
    {
        await using var ctx = new Context();
        var config = new { Value = "child configuration" };
        PluginHandle? child = null;
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Provide<IFoo>(new Foo());
            child = c.Plugin<GenericConfigChild>(PluginMountPolicy.Optional, config);
            Assert.False(child.IsActive);
        }));

        await parent.Completion;
        await child!.AwaitSettledAsync();
        Assert.True(child.IsActive);
        Assert.Same(config, child.Config);
        Assert.Same(config, Assert.IsType<GenericConfigChild>(child.Plugin).ReceivedConfig);
    }

    private sealed class GenericConfigChild : Plugin, IConfigurablePlugin
    {
        public override IReadOnlyList<Type> Inject => [typeof(IFoo)];
        public object? ReceivedConfig { get; private set; }
        public void AcceptConfig(object? config) => ReceivedConfig = config;
        protected override void Apply(Context context) => context.Require<IFoo>();
    }

    [Fact]
    public async Task Required_failing_sibling_cancels_earlier_blocked_child_without_waiting_forever()
    {
        await using var ctx = new Context();
        var cleaned = 0;
        var primary = new InvalidOperationException("later sibling failed");
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            c.Plugin(Plugin.From(async n =>
            {
                n.Effect(() => cleaned++);
                await Task.Delay(Timeout.InfiniteTimeSpan, n.Scope.Cancellation);
            }));
            c.Plugin(Plugin.From(_ => throw primary));
        }));

        try
        {
            var failure = await Assert.ThrowsAsync<PluginApplyException>(
                () => parent.Completion.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Same(primary, Assert.IsType<PluginApplyException>(failure.InnerException).InnerException);
            Assert.Equal(1, cleaned);
        }
        finally
        {
            await parent.DisposeAsync();
        }
    }

    [Fact]
    public async Task Required_children_registered_through_forks_while_joining_are_not_missed()
    {
        await using var ctx = new Context();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Context? fork = null;
        var primary = new InvalidOperationException("registered while joining");
        var parent = ctx.Plugin(Plugin.From(c =>
        {
            fork = c.Fork();
            c.Plugin(Plugin.From(async _ => await release.Task));
        }));

        fork!.Plugin(Plugin.From(_ => throw primary));
        release.SetResult();
        var failure = await Assert.ThrowsAsync<PluginApplyException>(
            () => parent.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(primary, Assert.IsType<PluginApplyException>(failure.InnerException).InnerException);
        Assert.False(parent.IsActive);
    }

    [Fact]
    public async Task Active_owner_runtime_mounts_remain_pending_and_stale_forks_cannot_join_new_activation()
    {
        await using var ctx = new Context();
        Context? fork = null;
        var parent = ctx.Plugin(Plugin.From(c => fork = c.Fork()));
        await parent.Completion;
        var stale = fork!;
        var runtime = stale.Plugin(Plugin.From(_ => { }, typeof(IFoo)));
        Assert.False(runtime.IsActive);
        await parent.RestartAsync();

        Assert.True(parent.IsActive);
        Assert.True(runtime.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => stale.Plugin(Plugin.From(_ => throw new Exception("stale"))));
        Assert.True(parent.IsActive);
        Assert.NotSame(stale, fork);
    }

    [Fact]
    public async Task Nested_plugin_publication_settles_inside_outer_apply()
    {
        var ctx = new Context();
        ServiceRegistration? registration = null;
        PluginHandle? nested = null;
        var outer = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            nested = c.Plugin(Plugin.From(n => registration = n.Provide<IBar>(new Bar())));
            await registration!.Completion;
            await nested.AwaitSettledAsync();
        })));

        await outer.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(outer.IsActive);
        Assert.True(nested!.IsActive);
        Assert.True(ctx.Has<IBar>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Nested_plugin_cleanup_inherits_the_outer_service_cause()
    {
        var ctx = new Context();
        var owner = ctx.Fork();
        ServiceRegistration? registration = null;
        PluginHandle? nested = null;
        var outer = ctx.Plugin(Plugin.From(c =>
        {
            nested = c.Plugin(Plugin.From(n =>
                n.Effect(async () => await registration!.DisposeAsync())));
        }, typeof(IFoo)));
        registration = owner.Provide<IFoo>(new Foo());
        await registration.Completion;
        await nested!.AwaitSettledAsync();

        await registration.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(ctx.Has<IFoo>());
        Assert.False(outer.IsActive);
        Assert.False(nested.IsActive);
        await nested.DisposeAsync();
        await owner.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Concurrent_dispose_callers_wait_for_plugin_cleanup()
    {
        var ctx = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From(c => c.Effect(async () =>
        {
            entered.SetResult();
            await release.Task;
        })));

        var first = handle.DisposeAsync().AsTask();
        await entered.Task;
        var second = handle.DisposeAsync().AsTask();

        Assert.False(second.IsCompleted);
        release.SetResult();
        await Task.WhenAll(first, second);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Parent_disposal_joins_explicit_handle_cleanup_and_observes_its_failure()
    {
        var ctx = new Context();
        var parent = ctx.Fork();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var handle = parent.Plugin(Plugin.From(c => c.Effect(async () =>
        {
            cleanupStarted.SetResult();
            await releaseCleanup.Task;
            throw cleanupFailure;
        })));
        await handle.Completion;

        var handleDisposal = handle.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        var parentDisposal = parent.DisposeAsync().AsTask();

        Assert.False(handleDisposal.IsCompleted);
        Assert.False(parentDisposal.IsCompleted);
        releaseCleanup.SetResult();

        var handleAggregate = await Assert.ThrowsAsync<AggregateException>(() => handleDisposal);
        var parentAggregate = await Assert.ThrowsAsync<AggregateException>(() => parentDisposal);
        Assert.Contains(cleanupFailure, handleAggregate.InnerExceptions);
        Assert.Contains(parentAggregate.InnerExceptions, failure => ReferenceEquals(failure, handleAggregate));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Plugin_handle_cleanup_retry_reruns_residue_without_reapplying()
    {
        await using var ctx = new Context();
        var applies = 0;
        var cleanupRuns = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            applies++;
            c.Effect(() =>
            {
                if (Interlocked.Increment(ref cleanupRuns) == 1)
                {
                    throw new InvalidOperationException("retry plugin cleanup");
                }
            });
        }));
        await handle.Completion;

        await Assert.ThrowsAsync<AggregateException>(() => handle.DisposeAsync().AsTask());
        await handle.RetryCleanupAsync();

        Assert.Equal(1, applies);
        Assert.Equal(2, cleanupRuns);
        Assert.True(handle.IsDisposed);
        Assert.False(handle.IsActive);
    }

    [Fact]
    public async Task Apply_cleanup_failure_can_retry_residue_after_terminal_disposal()
    {
        var ctx = new Context();
        var applies = 0;
        var successfulCleanupRuns = 0;
        var retryableCleanupRuns = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            applies++;
            c.Effect(() => successfulCleanupRuns++);
            c.Effect(() =>
            {
                if (Interlocked.Increment(ref retryableCleanupRuns) == 1)
                {
                    throw new InvalidOperationException("retry apply cleanup");
                }
            });
            throw new InvalidOperationException("apply failed");
        }));

        var applyFailure = await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        Assert.True(applyFailure.CleanupFailed);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(1, retryableCleanupRuns);

        _ = await Record.ExceptionAsync(() => handle.DisposeAsync().AsTask());
        Assert.True(handle.IsDisposed);
        await handle.RetryCleanupAsync();
        await handle.RetryCleanupAsync();
        await ctx.DisposeAsync();

        Assert.Equal(1, applies);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(2, retryableCleanupRuns);
    }

    [Fact]
    public async Task Apply_cleanup_residue_is_retried_before_restart_and_terminal_disposal_retires_fiber()
    {
        await using var ctx = new Context();
        var applies = 0;
        var successfulCleanupRuns = 0;
        var retryableCleanupRuns = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            if (Interlocked.Increment(ref applies) != 1)
            {
                return;
            }

            c.Effect(() => successfulCleanupRuns++);
            c.Effect(() =>
            {
                if (Interlocked.Increment(ref retryableCleanupRuns) == 1)
                {
                    throw new InvalidOperationException("retry apply cleanup");
                }
            });
            throw new InvalidOperationException("apply failed");
        }));
        var fiberId = handle.FiberId;

        var applyFailure = await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        Assert.True(applyFailure.CleanupFailed);

        await handle.RestartAsync();

        Assert.Equal(2, applies);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(2, retryableCleanupRuns);
        await handle.DisposeAsync();

        Assert.DoesNotContain(ctx.Registry.SnapshotRuntime().Fibers, fiber => fiber.FiberId == fiberId);
    }

    [Fact]
    public async Task Permanent_apply_cleanup_residue_remains_retiring_and_never_replays_successes()
    {
        await using var ctx = new Context();
        var applies = 0;
        var successfulCleanupRuns = 0;
        var failedCleanupRuns = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            applies++;
            c.Effect(() => successfulCleanupRuns++);
            c.Effect(() =>
            {
                failedCleanupRuns++;
                throw new InvalidOperationException("permanent apply cleanup");
            });
            throw new InvalidOperationException("apply failed");
        }));
        var fiberId = handle.FiberId;

        var applyFailure = await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        Assert.True(applyFailure.CleanupFailed);
        var restartFailure = await Assert.ThrowsAsync<AggregateException>(
            () => handle.RestartAsync().AsTask());
        Assert.Contains("permanent apply cleanup", restartFailure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, applies);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(2, failedCleanupRuns);

        var disposalFailure = await Assert.ThrowsAsync<AggregateException>(
            () => handle.DisposeAsync().AsTask());
        Assert.Contains("permanent apply cleanup", disposalFailure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, applies);
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(3, failedCleanupRuns);
        var retained = Assert.Single(
            ctx.Registry.SnapshotRuntime().Fibers,
            fiber => fiber.FiberId == fiberId);
        Assert.Equal(FiberPhase.Disposed, retained.Phase);
        Assert.Equal(FiberBucket.Retiring, retained.Bucket);

        await Assert.ThrowsAsync<AggregateException>(() => handle.RetryCleanupAsync().AsTask());
        Assert.Equal(1, successfulCleanupRuns);
        Assert.Equal(4, failedCleanupRuns);
    }

    [Fact]
    public async Task Plugin_effect_can_request_its_own_handle_disposal()
    {
        var ctx = new Context();
        PluginHandle? handle = null;
        handle = ctx.Plugin(Plugin.From(c => c.Effect(() => handle!.RequestDispose())));

        await handle.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Plugin_effect_can_await_its_own_handle_disposal()
    {
        var ctx = new Context();
        PluginHandle? handle = null;
        handle = ctx.Plugin(Plugin.From(c =>
            c.Effect(async () => await handle!.DisposeAsync())));

        await handle.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Activation_cleanup_that_starts_handle_disposal_remains_joined_by_the_handle()
    {
        var ctx = new Context();
        var handleRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Context? activationContext = null;
        PluginHandle? handle = null;
        handle = ctx.Plugin(Plugin.From(c =>
        {
            activationContext = c;
            c.Effect(async () =>
            {
                await handle!.DisposeAsync();
                handleRequested.SetResult();
                await releaseCleanup.Task;
            });
        }));
        await handle.Completion;

        var scopeDisposal = activationContext!.DisposeAsync().AsTask();
        await handleRequested.Task;
        var handleDisposal = handle.DisposeAsync().AsTask();

        Assert.False(handleDisposal.IsCompleted);
        releaseCleanup.SetResult();
        await Task.WhenAll(scopeDisposal, handleDisposal).WaitAsync(TimeSpan.FromSeconds(2));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Plugin_effect_can_request_its_own_handle_restart()
    {
        var ctx = new Context();
        PluginHandle? handle = null;
        var reapplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        handle = ctx.Plugin(Plugin.From(c =>
        {
            if (Interlocked.Increment(ref applied) == 2)
            {
                reapplied.SetResult();
            }

            c.Effect(() => handle!.RequestRestart());
        }));

        await handle.RestartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await reapplied.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await handle.AwaitSettledAsync();

        Assert.True(handle.IsActive);
        Assert.Equal(2, applied);
        await handle.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Plugin_effect_can_await_its_own_handle_restart()
    {
        var ctx = new Context();
        PluginHandle? handle = null;
        var applied = 0;
        handle = ctx.Plugin(Plugin.From(c =>
        {
            applied++;
            c.Effect(async () => await handle!.RestartAsync());
        }));

        await handle.RestartAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(handle.IsActive);
        Assert.Equal(2, applied);
        await handle.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Yielded_and_detached_cleanup_callers_still_join_handle_disposal(bool detached)
    {
        var ctx = new Context();
        var requested = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        PluginHandle? handle = null;
        Task? observer = null;
        handle = ctx.Plugin(Plugin.From(c =>
        {
            c.Effect(() => throw cleanupFailure);
            c.Effect(async () =>
            {
                await Task.Yield();
                Task Request()
                {
                    var disposal = handle!.DisposeAsync().AsTask();
                    requested.TrySetResult(disposal);
                    return disposal;
                }
                observer = detached ? Task.Run(Request) : Request();
                // 不从 callback 反向 await 自己；只让外部验证 core 的 join contract 未被新 async 信息改写。
                await releaseCleanup.Task;
            });
        }));
        var owner = handle.DisposeAsync().AsTask();
        try
        {
            var joined = await requested.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(joined.IsCompleted);
            releaseCleanup.TrySetResult();
            var ownerFailure = await Assert.ThrowsAsync<AggregateException>(() => owner.WaitAsync(TimeSpan.FromSeconds(2)));
            var observerFailure = await Assert.ThrowsAsync<AggregateException>(() => observer!.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Same(ownerFailure, observerFailure);
            Assert.Contains(cleanupFailure, ownerFailure.InnerExceptions);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await ctx.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task Detached_apply_context_waits_for_real_handle_disposal()
    {
        var ctx = new Context();
        var startDetachedDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detachedCalledDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        PluginHandle? handle = null;
        Task? detachedDisposal = null;
        handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            c.Effect(() => throw cleanupFailure);
            c.Effect(async () =>
            {
                cleanupStarted.SetResult();
                await releaseCleanup.Task;
            });

            await startDetachedDisposal.Task;
            detachedDisposal = Task.Run(async () =>
            {
                var disposal = handle!.DisposeAsync().AsTask();
                detachedCalledDispose.SetResult();
                await disposal;
            });
            await detachedCalledDispose.Task;
        })));

        startDetachedDisposal.SetResult();
        await detachedCalledDispose.Task;
        await cleanupStarted.Task;

        Assert.NotNull(detachedDisposal);
        Assert.False(detachedDisposal!.IsCompleted);
        var joinedDisposal = handle.DisposeAsync().AsTask();
        Assert.False(joinedDisposal.IsCompleted);
        releaseCleanup.SetResult();

        var detachedFailure = await Assert.ThrowsAsync<AggregateException>(() =>
            detachedDisposal!.WaitAsync(TimeSpan.FromSeconds(2)));
        var joinedFailure = await Assert.ThrowsAsync<AggregateException>(() => joinedDisposal);
        Assert.Same(detachedFailure, joinedFailure);
        Assert.Contains(cleanupFailure, detachedFailure.InnerExceptions);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_during_restart_does_not_reactivate_the_handle()
    {
        var ctx = new Context();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            applied++;
            c.Effect(async () =>
            {
                entered.TrySetResult();
                await release.Task;
            });
        }));

        var restart = handle.RestartAsync().AsTask();
        await entered.Task;
        var dispose = handle.DisposeAsync().AsTask();
        release.SetResult();
        await Task.WhenAll(restart, dispose);

        Assert.False(handle.IsActive);
        Assert.Equal(1, applied);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Restart_waits_for_the_previous_apply_to_quiesce()
    {
        var ctx = new Context();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var handle = ctx.Plugin(Plugin.From(async c =>
        {
            if (Interlocked.Increment(ref applied) != 1)
            {
                return;
            }

            firstStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
            }

            await releaseFirst.Task;
        }));
        await firstStarted.Task;

        var restart = handle.RestartAsync().AsTask();
        await Task.Yield();

        Assert.False(restart.IsCompleted);
        Assert.Equal(1, applied);
        releaseFirst.SetResult();
        await restart;

        Assert.True(handle.IsActive);
        Assert.Equal(2, applied);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Effect_registered_after_apply_cancellation_is_rejected_during_handle_disposal()
    {
        var ctx = new Context();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrationAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? registrationFailure = null;
        var effectRan = false;
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
            }

            registrationFailure = Record.Exception(() => c.Effect(() => effectRan = true));
            registrationAttempted.SetResult();
        })));
        await applyStarted.Task;

        var disposal = handle.DisposeAsync().AsTask();
        await registrationAttempted.Task;

        Assert.IsType<ObjectDisposedException>(registrationFailure);
        Assert.False(effectRan);
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Effect_registered_after_apply_cancellation_is_rejected_during_root_disposal()
    {
        var ctx = new Context();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrationAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? registrationFailure = null;
        var effectRan = false;
        ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
            }

            registrationFailure = Record.Exception(() => c.Effect(() => effectRan = true));
            registrationAttempted.SetResult();
        })));
        await applyStarted.Task;

        var disposal = ctx.DisposeAsync().AsTask();
        await registrationAttempted.Task;

        Assert.IsType<ObjectDisposedException>(registrationFailure);
        Assert.False(effectRan);
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Apply_quiesces_before_registered_resources_are_disposed()
    {
        var ctx = new Context();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupOrder = new List<string>();
        Exception? lateRegistrationFailure = null;
        var lateEffectRan = false;
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            c.Effect(() => cleanupOrder.Add("early"));
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
            }

            lateRegistrationFailure = Record.Exception(() => c.Effect(() => lateEffectRan = true));
            cancellationObserved.SetResult();
            await releaseApply.Task;
        })));
        await applyStarted.Task;

        var disposal = handle.DisposeAsync().AsTask();
        await cancellationObserved.Task;

        Assert.Empty(cleanupOrder);
        Assert.IsType<ObjectDisposedException>(lateRegistrationFailure);
        Assert.False(lateEffectRan);
        Assert.False(disposal.IsCompleted);
        releaseApply.SetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["early"], cleanupOrder);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Disposal_releases_an_apply_blocked_on_its_own_scope_cancellation()
    {
        var ctx = new Context();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
                applyCancelled.SetResult();
            }
        })));
        await applyStarted.Task;

        await handle.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await applyCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Deactivation_owns_cleanup_when_apply_rethrows_scope_cancellation()
    {
        var ctx = new Context();
        var applyStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
                cancellationObserved.SetResult();
                await releaseApply.Task;
                throw;
            }
        })));
        await applyStarted.Task;

        var disposal = handle.DisposeAsync().AsTask();
        await cancellationObserved.Task;
        Assert.False(disposal.IsCompleted);

        releaseApply.SetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(2));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Deactivation_reports_a_real_cleanup_failure_once_after_expected_cancellation()
    {
        var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var applyStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            c.Effect(() => throw cleanupFailure);
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
                cancellationObserved.SetResult();
                await releaseApply.Task;
                throw;
            }
        })));
        await applyStarted.Task;

        var disposal = handle.DisposeAsync().AsTask();
        await cancellationObserved.Task;
        var parentDisposalStarted = new TaskCompletionSource<Task>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _ = disposal.ContinueWith(
            _ => parentDisposalStarted.SetResult(ctx.DisposeAsync().AsTask()),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            new InlineQueueTaskScheduler());
        releaseApply.SetResult();

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => disposal.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(
            failure.Flatten().InnerExceptions,
            error => ReferenceEquals(error, cleanupFailure));
        await (await parentDisposalStarted.Task);
    }

    [Fact]
    public async Task Deactivation_does_not_duplicate_cleanup_failure_when_apply_fails_after_cancellation()
    {
        var ctx = new Context();
        var applyFailure = new InvalidOperationException("apply failed");
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var applyStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            c.Effect(() => throw cleanupFailure);
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, c.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (c.Scope.Cancellation.IsCancellationRequested)
            {
                cancellationObserved.SetResult();
                await releaseApply.Task;
                throw applyFailure;
            }
        })));
        await applyStarted.Task;

        var disposal = handle.DisposeAsync().AsTask();
        await cancellationObserved.Task;
        Assert.False(disposal.IsCompleted);
        releaseApply.SetResult();

        var failure = await Assert.ThrowsAsync<AggregateException>(
            () => disposal.WaitAsync(TimeSpan.FromSeconds(2)));
        var exceptionGraph = new List<Exception>();
        Visit(failure);

        Assert.Single(exceptionGraph, error => ReferenceEquals(error, applyFailure));
        Assert.Single(exceptionGraph, error => ReferenceEquals(error, cleanupFailure));
        await ctx.DisposeAsync();

        void Visit(Exception error)
        {
            exceptionGraph.Add(error);
            if (error is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    Visit(inner);
                }
            }
            else if (error.InnerException is { } inner)
            {
                Visit(inner);
            }
        }
    }

    [Fact]
    public async Task Apply_owns_cleanup_failure_when_deactivation_joins_later()
    {
        var ctx = new Context();
        var applyFailure = new InvalidOperationException("apply failed");
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var applyStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(c =>
        {
            c.Effect(async () =>
            {
                cleanupStarted.SetResult();
                await releaseCleanup.Task;
                throw cleanupFailure;
            });
            applyStarted.SetResult();
            return ValueTask.FromException(applyFailure);
        })));
        await applyStarted.Task;
        await cleanupStarted.Task;

        var disposal = handle.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        releaseCleanup.SetResult();

        var failure = await Assert.ThrowsAsync<PluginApplyException>(
            () => disposal.WaitAsync(TimeSpan.FromSeconds(2)));
        var aggregate = Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Single(aggregate.InnerExceptions, error => ReferenceEquals(error, applyFailure));
        Assert.Single(aggregate.Flatten().InnerExceptions, error => ReferenceEquals(error, cleanupFailure));
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Parent_cancellation_reaches_child_scopes_before_apply_quiescence()
    {
        var ctx = new Context();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = ctx.Plugin(Plugin.From((Func<Context, ValueTask>)(async c =>
        {
            var child = c.Fork();
            applyStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, child.Scope.Cancellation);
            }
            catch (OperationCanceledException) when (child.Scope.Cancellation.IsCancellationRequested)
            {
            }
        })));
        await applyStarted.Task;

        await handle.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Rapid_dependency_transitions_do_not_apply_after_final_removal()
    {
        var ctx = new Context();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            Interlocked.Increment(ref applied);
            c.Require<IFoo>();
            c.Effect((Func<ValueTask>)(async () =>
            {
                cleanupStarted.TrySetResult();
                await releaseCleanup.Task;
            }));
        }, typeof(IFoo)));
        var first = ctx.Provide<IFoo>(new Foo());
        await first.Completion;

        var firstRemoval = first.DisposeAsync().AsTask();
        await cleanupStarted.Task;
        var second = ctx.Provide<IFoo>(new Foo());
        var secondRemoval = second.DisposeAsync().AsTask();
        var convergence = handle.AwaitSettledAsync().AsTask();
        releaseCleanup.SetResult();
        await Task.WhenAll(firstRemoval, secondRemoval, convergence)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(ctx.Has<IFoo>());
        Assert.False(handle.IsActive);
        Assert.Equal(1, applied);
        await handle.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Restart_cleanup_failure_is_classified_and_fences_later_restart()
    {
        var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        var applied = 0;
        var handle = ctx.Plugin(Plugin.From(c =>
        {
            if (Interlocked.Increment(ref applied) == 1)
            {
                c.Effect(() => throw cleanupFailure);
            }
        }));
        await handle.Completion;

        var first = await Assert.ThrowsAsync<AggregateException>(
            () => handle.RestartAsync().AsTask());
        var second = await Assert.ThrowsAsync<AggregateException>(
            () => handle.RestartAsync().AsTask());

        Assert.Contains(cleanupFailure, first.Flatten().InnerExceptions);
        Assert.Contains(cleanupFailure, second.Flatten().InnerExceptions);
        Assert.False(handle.IsActive);
        Assert.Equal(1, applied);
        await Assert.ThrowsAsync<AggregateException>(() => handle.DisposeAsync().AsTask());
        _ = await Record.ExceptionAsync(() => ctx.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task Pending_plugin_tracks_dependencies_that_disappear_again()
    {
        var ctx = new Context();
        var applied = 0;
        ctx.Plugin(Plugin.From(_ => applied++, typeof(IFoo), typeof(IBar)));

        var firstFoo = ctx.Provide<IFoo>(new Foo());
        await firstFoo.Completion;
        await firstFoo.DisposeAsync();
        var bar = ctx.Provide<IBar>(new Bar());
        await bar.Completion;

        Assert.Equal(0, applied);
        var secondFoo = ctx.Provide<IFoo>(new Foo());
        await secondFoo.Completion;
        Assert.Equal(1, applied);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Provider_disposal_waits_for_dependent_cleanup_before_reactivation()
    {
        var ctx = new Context();
        var dependentCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = 0;
        ctx.Plugin(Plugin.From(c =>
        {
            applied++;
            c.Effect(async () =>
            {
                dependentCleanup.TrySetResult();
                await releaseCleanup.Task;
            });
        }, typeof(IFoo)));
        var provider = ctx.Plugin(Plugin.From(c => c.Provide<IFoo>(new Foo())));
        await provider.Completion;
        Assert.Equal(1, applied);

        var disposal = provider.DisposeAsync().AsTask();
        await dependentCleanup.Task;
        Assert.False(disposal.IsCompleted);

        var replacement = ctx.Provide<IFoo>(new Foo());
        Assert.Equal(1, applied);
        releaseCleanup.SetResult();
        await disposal;
        await replacement.Completion;

        Assert.Equal(2, applied);
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Dependent_disposer_can_dispose_provider_handle_without_deadlocking()
    {
        var ctx = new Context();
        PluginHandle? provider = null;
        ctx.Plugin(Plugin.From(c =>
            c.Effect(() => provider!.RequestDispose()), typeof(IFoo)));
        provider = ctx.Plugin(Plugin.From(c => c.Provide<IFoo>(new Foo())));

        await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(ctx.Has<IFoo>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Dependent_disposer_can_await_provider_handle_without_deadlocking()
    {
        var ctx = new Context();
        PluginHandle? provider = null;
        var dependent = ctx.Plugin(Plugin.From(c =>
            c.Effect(async () => await provider!.DisposeAsync()), typeof(IFoo)));
        provider = ctx.Plugin(Plugin.From(c => c.Provide<IFoo>(new Foo())));
        await provider.Completion;
        await dependent.AwaitSettledAsync();

        await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(ctx.Has<IFoo>());
        await ctx.DisposeAsync();
    }

    [Fact]
    public async Task Root_disposal_reports_a_plugin_cleanup_failure_once()
    {
        var ctx = new Context();
        var cleanupFailure = new InvalidOperationException("cleanup failed");
        ctx.Plugin(Plugin.From(c => c.Effect(() => throw cleanupFailure)));

        var failure = await Assert.ThrowsAsync<AggregateException>(() => ctx.DisposeAsync().AsTask());

        Assert.Single(failure.Flatten().InnerExceptions, error => ReferenceEquals(error, cleanupFailure));
    }

    [Fact]
    public void Volatile_null_equality_operators_follow_standard_null_semantics()
    {
        // #419：VolatileRef<T> 的 ==/!= 正确处理 null 比较：覆盖 null==null、x==null、x!=null、null!=x。
        VolatileRef<string>? nullRef1 = null;
        VolatileRef<string>? nullRef2 = null;
        VolatileRef<string>? x = VolatileRef<string>.Create("value");

        // null == null 应为 true
        Assert.True(nullRef1 == nullRef2);
        Assert.False(nullRef1 != nullRef2);

        // x == null 应为 false，x != null 应为 true
        Assert.False(x == null);
        Assert.True(x != null);

        // null == x 应为 false，null != x 应为 true
        Assert.False(null == x);
        Assert.True(null != x);

        // 两个非 null 实例比较应为相等（upstream deepEqual 语义）
        var y = VolatileRef<string>.Create("other");
        Assert.True(x == y);
        Assert.False(x != y);
        Assert.True(x.Equals(y));
        Assert.False(x.Equals(null));
    }

    [Inject(typeof(IFoo))]
    private sealed class NeedsFoo : Plugin
    {
        public static int Applied;

        protected override void Apply(Context context) => Applied++;
    }
}
