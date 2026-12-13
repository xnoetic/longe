using Cordis;

namespace Cordis.Tests;

/// <summary>
/// #1076：EffectScope 链锁 → Registry._gate → PluginHandle._stateGate 的全局锁序回归。
/// </summary>
public class LockOrderTests
{
    public interface ISharedService
    {
        int Value { get; }
    }

    private sealed class SharedService(int value) : ISharedService
    {
        public int Value { get; } = value;
    }

    public interface IOtherService;

    private sealed class OtherService : IOtherService;

#if DEBUG
    [Fact]
    public void Debug_tracker_rejects_scope_acquisition_under_the_registry_gate()
    {
        var registry = new object();
        var scope = new object();
        using (LockOrder.Enter(LockRank.Registry, registry))
        {
            var violation = Assert.Throws<InvalidOperationException>(
                () => LockOrder.Enter(LockRank.Scope, scope));
            Assert.Contains("lock-order violation", violation.Message, StringComparison.Ordinal);
        }

        Assert.False(LockOrder.IsHolding(LockRank.Registry));
    }

    [Fact]
    public void Debug_tracker_rejects_scope_acquisition_under_a_state_gate()
    {
        using (LockOrder.Enter(LockRank.PluginState, new object()))
        {
            Assert.Throws<InvalidOperationException>(
                () => LockOrder.Enter(LockRank.Scope, new object()));
            Assert.Throws<InvalidOperationException>(
                () => LockOrder.Enter(LockRank.Registry, new object()));
        }
    }

    [Fact]
    public async Task Debug_tracker_rejects_sibling_scope_nesting()
    {
        await using var ctx = new Context();
        var parent = ctx.Fork();
        var sibling = ctx.Fork();

        var violation = Assert.Throws<InvalidOperationException>(() =>
            parent.Scope.TryRunWhileHierarchyActive(() =>
                sibling.Scope.TryRunWhileHierarchyActive(static () => { })));

        Assert.Contains("ancestor", violation.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Debug_tracker_accepts_the_documented_order_and_reentrancy()
    {
        var root = new object();
        var child = new object();
        var registry = new object();
        var state = new object();
        using (LockOrder.Enter(LockRank.Scope, root))
        using (LockOrder.Enter(LockRank.Scope, child))
        using (LockOrder.Enter(LockRank.Registry, registry))
        using (LockOrder.Enter(LockRank.PluginState, state))
        using (LockOrder.Enter(LockRank.Scope, root))
        {
            Assert.True(LockOrder.IsHolding(LockRank.PluginState));
        }

        Assert.False(LockOrder.IsHolding(LockRank.Scope));
    }
#endif

#if DEBUG
    [Fact]
    public async Task Debug_tracker_reads_lineage_after_a_concurrent_dispose_cleared_the_runtime_parent()
    {
        // #1223 复审 #35：线程 A 先快照祖先链、再逐层加锁；线程 B 在 child.DisposeCoreAsync 的
        // finally 里只持 child._gate 就把 _parent 清空。A 取得 child 锁时按运行时父指针判血缘
        // 会看到 null，把合法的 parent→child 加锁误判为同级乱序。这里确定性地按同样顺序执行。
        await using var ctx = new Context();
        var mid = ctx.Fork();
        var leaf = mid.Fork();

        await leaf.Scope.DisposeAsync();
        Assert.Null(leaf.Scope.RuntimeParent);

        // 持父 scope 锁（模拟 A 已按 root→…→parent 持有链锁）后取子 scope 锁。
        var ran = mid.Scope.TryRunWhileHierarchyActive(
            () => Assert.False(leaf.Scope.TryRunWhileHierarchyActive(static () => { })));
        Assert.True(ran);
    }

    [Fact]
    public async Task Debug_tracker_tolerates_concurrent_child_disposal_under_a_held_ancestor_chain()
    {
        // 同一交错的并发版本：反复在两个线程上交错「快照并取链锁」与「卸载子 scope」。
        for (var iteration = 0; iteration < 50; iteration++)
        {
            await using var ctx = new Context();
            var mid = ctx.Fork();
            var leaf = mid.Fork();
            var disposal = Task.Run(async () => await leaf.Scope.DisposeAsync());
            mid.Scope.TryRunWhileHierarchyActive(
                () => leaf.Scope.TryRunWhileHierarchyActive(static () => { }));
            await disposal;
        }
    }
#endif

#if DEBUG
    [Fact]
    public async Task Own_effect_publish_may_register_on_an_unrelated_sibling_scope()
    {
        // #1223 复审 #35（交叉核对）：`Context.OwnEffect` 的发布动作自古就在
        // `RegisterEffect` 的 publication cut 内执行；而真实调用方（PresetBoundServices、
        // ToolRegistry/SystemPrompt 的 context 扩展）在发布动作里去登记*服务方* context 的
        // effect，于是持调用方 scope 链锁再取兄弟 scope 链锁，DEBUG 直接报
        // "acquired Scope while holding Scope"，Release 下是真实互等风险。
        await using var ctx = new Context();
        var provider = ctx.Fork();
        var consumer = ctx.Fork();

        var owned = consumer.OwnEffect(() => provider.On("probe", static () => { }));

        Assert.NotNull(owned);
        owned.Dispose();
    }
#endif

    [Fact]
    public void Scope_state_read_takes_no_scope_lock()
    {
        var ctx = new Context();
        var fork = ctx.Fork();

        // State 是无锁 volatile 读：持有 Registry 等级时读取不得触发 scope 锁（DEBUG 下会抛）。
        using (LockOrder.Enter(LockRank.Registry, new object()))
        {
            Assert.Equal(EffectScopeState.Active, fork.Scope.State);
            Assert.False(fork.Scope.IsDisposed);
        }
    }

    [Fact]
    public async Task Service_update_with_nested_dependents_respects_the_lock_order()
    {
        // 旧实现：SetOwnedAsync 在 Registry._gate 内读 handle.ParentScope.IsDisposed → 取 scope 锁；
        // DEBUG 持锁检测把这条倒置边直接变成失败。
        await using var ctx = new Context();
        ctx.Provide<ISharedService>(new SharedService(1));
        var parent = ctx.Fork();
        var observed = new List<int>();
        var handle = parent.Plugin(Plugin.From(
            c => observed.Add(c.Require<ISharedService>().Value),
            typeof(ISharedService)));
        await handle.AwaitSettledAsync();

        await ctx.SetAsync<ISharedService>(new SharedService(2));
        await handle.AwaitSettledAsync();

        Assert.Equal([1, 2], observed);
    }

    [Fact]
    public async Task Pending_dependents_activate_under_the_lock_order()
    {
        await using var ctx = new Context();
        var parent = ctx.Fork();
        var applied = 0;
        var handle = parent.Plugin(Plugin.From(_ => applied++, typeof(IOtherService)));

        var registration = ctx.Provide<IOtherService>(new OtherService());
        await registration.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await handle.AwaitSettledAsync();

        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task Registry_update_cannot_deadlock_against_a_held_scope_chain()
    {
        // 死锁剧本（#1076）：线程 B 持有 dependent 父 scope 的祖先链锁并等待 Registry._gate；
        // 线程 A 在 Registry._gate 内评估 candidate。旧实现 A 会去取 B 持有的 scope 锁 → 互等。
        await using var ctx = new Context();
        ctx.Provide<ISharedService>(new SharedService(1));
        var parent = ctx.Fork();
        var handle = parent.Plugin(Plugin.From(
            c => _ = c.Require<ISharedService>().Value,
            typeof(ISharedService)));
        await handle.AwaitSettledAsync();

        using var chainHeld = new ManualResetEventSlim();
        using var releaseChain = new ManualResetEventSlim();
        var holder = Task.Factory.StartNew(
            () => parent.Scope.TryRunWhileHierarchyActive(() =>
            {
                chainHeld.Set();
                // 给 A 足够时间进入 Registry._gate，再在链锁内请求 Registry._gate（允许的方向）。
                releaseChain.Wait(TimeSpan.FromMilliseconds(200));
                _ = ctx.Registry.Has<ISharedService>();
            }),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Assert.True(chainHeld.Wait(TimeSpan.FromSeconds(5)));

        var updater = Task.Factory.StartNew(
            () => ctx.SetAsync<ISharedService>(new SharedService(2)).AsTask(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        var both = Task.WhenAll(holder, updater);
        var finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(10)));
        releaseChain.Set();
        Assert.Same(both, finished);
        await both;
        await handle.AwaitSettledAsync();
        Assert.Equal(2, ctx.Require<ISharedService>().Value);
    }

    private static void RegisterSiblingEffect(Context sibling)
    {
        var registration = Task.Run(() => sibling.OnDispose(static () => { }));
        if (!registration.Wait(TimeSpan.FromSeconds(1)))
        {
            throw new InvalidOperationException("plugin apply is holding the scope hierarchy lock");
        }
    }

    [Fact]
    public async Task Plugin_apply_runs_outside_the_scope_hierarchy_lock()
    {
        await using var ctx = new Context();
        var sibling = ctx.Fork();

        var handle = ctx.Plugin(Plugin.From(_ => RegisterSiblingEffect(sibling)));

        await handle.AwaitSettledAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(handle.IsActive);
    }

    [Fact]
    public async Task Service_update_reapply_runs_outside_the_scope_hierarchy_lock()
    {
        await using var ctx = new Context();
        ctx.Provide<ISharedService>(new SharedService(1));
        var parent = ctx.Fork();
        var sibling = ctx.Fork();
        var applied = 0;
        var handle = parent.Plugin(Plugin.From(_ =>
        {
            if (Interlocked.Increment(ref applied) == 2)
            {
                RegisterSiblingEffect(sibling);
            }
        }, typeof(ISharedService)));
        await handle.AwaitSettledAsync();

        await ctx.SetAsync<ISharedService>(new SharedService(2)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await handle.AwaitSettledAsync();
        Assert.Equal(2, applied);
    }

    [Fact]
    public async Task Service_publication_apply_runs_outside_the_scope_hierarchy_lock()
    {
        await using var ctx = new Context();
        var parent = ctx.Fork();
        var sibling = ctx.Fork();
        var handle = parent.Plugin(Plugin.From(
            _ => RegisterSiblingEffect(sibling),
            typeof(IOtherService)));

        var registration = ctx.Provide<IOtherService>(new OtherService());

        await registration.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        await handle.AwaitSettledAsync();
        Assert.True(handle.IsActive);
    }
}
