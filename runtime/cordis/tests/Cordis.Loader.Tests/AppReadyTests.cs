using Cordis;

namespace Cordis.Loader.Tests;

/// <summary>
/// K68（#774）：一次性启动就绪信号——提交前挂起的监听在 Commit 时同步触发一次、
/// 迟到监听同步内联触发、退订/EffectScope 回收后不再被唤起。
/// </summary>
public sealed class AppReadyTests
{
    [Fact]
    public void Commit_fires_pending_listener_once_and_late_listener_inline()
    {
        var ready = new AppReady();
        var fired = 0;
        var late = 0;

        ready.OnReady(() => fired++);
        Assert.False(ready.IsReady);
        Assert.Equal(0, fired);

        ready.Commit();
        Assert.True(ready.IsReady);
        Assert.Equal(1, fired);

        // 幂等：重复提交不再触发。
        ready.Commit();
        Assert.Equal(1, fired);

        // 已就绪后的订阅同步执行——永远不丢既成就绪事实。
        ready.OnReady(() => late++);
        Assert.Equal(1, late);
    }

    [Fact]
    public void Unsubscribed_listener_is_never_fired()
    {
        var ready = new AppReady();
        var fired = 0;
        ready.OnReady(() => fired++).Dispose();

        ready.Commit();
        Assert.Equal(0, fired);
    }

    [Fact]
    public async Task Listener_attached_to_effect_scope_dies_with_the_scope()
    {
        var ready = new AppReady();
        var fired = 0;
        var context = new Context();
        var child = context.Fork();
        child.Effect(ready.OnReady(() => fired++).Dispose);

        // 子 scope 回收等于插件卸载：订阅一并摘除，Commit 不再唤起已死的监听。
        await child.DisposeAsync();
        ready.Commit();
        Assert.Equal(0, fired);
        await context.DisposeAsync();
    }

    [Fact]
    public void Listener_unsubscribed_by_an_earlier_listener_during_commit_is_not_fired()
    {
        // 回归（formal/lean/findings/loader-app-ready-unsubscribe-race.md）：修复前 Commit 先把
        // 回调列表整体取出再遍历，遍历中途退订的回调仍会被唤起。
        var ready = new AppReady();
        var fired = new List<string>();
        IDisposable? second = null;
        ready.OnReady(() =>
        {
            fired.Add("first");
            second!.Dispose();
        });
        second = ready.OnReady(() => fired.Add("second"));

        ready.Commit();

        Assert.Equal(["first"], fired);
    }

    [Fact]
    public void Throwing_listener_does_not_suppress_later_listeners()
    {
        var ready = new AppReady();
        var fired = 0;
        ready.OnReady(() => throw new InvalidOperationException("boom"));
        ready.OnReady(() => fired++);

        var failure = Assert.Throws<InvalidOperationException>(ready.Commit);

        Assert.Equal("boom", failure.Message);
        Assert.True(ready.IsReady);
        Assert.Equal(1, fired);
        ready.Commit();
        Assert.Equal(1, fired);
    }
}
