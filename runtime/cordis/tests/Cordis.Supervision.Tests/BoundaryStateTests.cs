using Cordis;
using Cordis.Supervision;

namespace Cordis.Supervision.Tests;

public class BoundaryStateTests
{
    private static BoundaryStateView View(
        string instance = "i",
        BoundaryLifecycleState state = BoundaryLifecycleState.Ready)
        => new(
            new BoundaryIdentityView("test", instance),
            state,
            DateTimeOffset.UtcNow,
            "test-source");

    [Fact]
    public void Late_dispose_of_a_replaced_subscription_does_not_remove_the_successor()
    {
        // G-W1 同构回归：同 ownerId 换代替换后，旧订阅的晚到 Dispose 必须按
        // exact 来源撤销，不得误删后继注册。
        var registry = new BoundaryStateRegistry();
        var stale = registry.Register("owner", () => [View("old")]);
        var successor = registry.Register("owner", () => [View("new")]);

        // 换代替换立即生效：快照只看到后继。
        Assert.Equal(["new"], registry.Snapshot().Select(view => view.Identity.InstanceId));

        // 旧订阅此时才 Dispose：不得删除后继来源。
        stale.Dispose();
        Assert.Equal(["new"], registry.Snapshot().Select(view => view.Identity.InstanceId));

        // 后继自己撤销才移除。
        successor.Dispose();
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void Subscription_dispose_is_idempotent()
    {
        var registry = new BoundaryStateRegistry();
        var registration = registry.Register("owner", () => [View()]);
        registration.Dispose();
        registration.Dispose();
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public void Snapshot_orders_by_registration_and_concatenates_sources()
    {
        var registry = new BoundaryStateRegistry();
        registry.Register("a", () => [View("a1"), View("a2")]);
        registry.Register("b", () => [View("b1")]);
        Assert.Equal(["a1", "a2", "b1"], registry.Snapshot().Select(view => view.Identity.InstanceId));
    }

    [Fact]
    public void Failing_projection_is_visible_as_unavailable_not_silently_dropped()
    {
        // 投影工厂抛出：以显式 Unavailable + projection-failed 错误码行呈现，
        // 不静默删除故障来源，也不拖垮其余来源。
        var registry = new BoundaryStateRegistry();
        registry.Register("healthy", () => [View("ok")]);
        registry.Register("broken", () => throw new InvalidOperationException("boom"));

        var snapshot = registry.Snapshot();
        Assert.Equal(2, snapshot.Count);

        var ok = Assert.Single(snapshot, view => view.Identity.InstanceId == "ok");
        Assert.Equal(BoundaryLifecycleState.Ready, ok.State);

        var failed = Assert.Single(snapshot, view => view.Identity.InstanceId != "ok");
        Assert.Equal(BoundaryLifecycleState.Unavailable, failed.State);
        Assert.NotNull(failed.LastErrorCode);
        Assert.StartsWith("projection-failed:", failed.LastErrorCode, StringComparison.Ordinal);
        Assert.Equal("broken.views", failed.Source);
    }

    [Fact]
    public async Task Registry_is_provided_by_the_supervisor_plugin_and_survives_late_consumers()
    {
        // 服务由 LifecycleSupervisorPlugin 提供：晚出现的消费者（ctx.Inject 子作用域）
        // 在服务发布后激活；这里直接验证 Provide 生效与快照可读。
        var context = new Context();
        await new LifecycleSupervisorPlugin().ApplyAsync(context);

        var registry = context.Require<IBoundaryStateRegistry>();
        using var registration = registry.Register("probe", () => [View("probe")]);
        Assert.Equal(["probe"], registry.Snapshot().Select(view => view.Identity.InstanceId));
        await context.DisposeAsync();
    }
}
