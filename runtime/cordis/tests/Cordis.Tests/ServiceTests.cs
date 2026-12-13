using Cordis;

namespace Cordis.Tests;

public class ServiceTests
{
    private sealed class EchoService : CordisService<EchoService>
    {
        public EchoService(Context context) : base(context)
        {
        }

        public bool Started { get; private set; }
        public bool Stopped { get; private set; }

        public override ValueTask StartAsync()
        {
            Started = true;
            return default;
        }

        public override ValueTask StopAsync()
        {
            Stopped = true;
            return default;
        }
    }

    [Fact]
    public async Task Service_registers_itself_and_starts_on_ready()
    {
        var ctx = new Context();
        var service = new EchoService(ctx).Publish();

        Assert.Same(service, ctx.Get<EchoService>());
        Assert.False(service.Started);

        await ctx.StartAsync();

        Assert.True(service.Started);
    }

    [Fact]
    public async Task Service_created_after_ready_starts_immediately()
    {
        var ctx = new Context();
        await ctx.StartAsync();

        var service = new EchoService(ctx);

        Assert.True(service.Started);
    }

    [Fact]
    public async Task Service_stops_when_its_scope_is_disposed()
    {
        var ctx = new Context();
        var fork = ctx.Fork();
        var service = new EchoService(fork);
        await ctx.StartAsync();
        Assert.True(service.Started);

        await fork.Scope.DisposeAsync();

        Assert.True(service.Stopped);
    }

    private sealed class LateInitService : CordisService<LateInitService>
    {
        public LateInitService(Context context, string name) : base(context)
        {
            // 派生构造体在基类构造之后运行：旧实现此时服务早已可见。
            Name = name;
        }

        public string? Name { get; }
    }

    [Fact]
    public void Constructed_service_is_not_visible_before_publish()
    {
        var ctx = new Context();
        var service = new LateInitService(ctx, "ready");

        Assert.Null(ctx.Get<LateInitService>());
        Assert.Null(service.Registration);

        Assert.Same(service, service.Publish());
        Assert.Same(service, ctx.Get<LateInitService>());
        Assert.NotNull(service.Registration);
    }

    [Fact]
    public async Task Dependent_apply_never_observes_a_half_constructed_service()
    {
        // #1078 红绿：旧实现在基类构造里 Provide(this)，依赖插件的 apply 同步收敛，
        // 读到的 Name 仍是 null。两段式发布后依赖方只会看到完整构造的实例。
        await using var ctx = new Context();
        string? observed = null;
        var applied = 0;
        ctx.Plugin(Plugin.From(c =>
        {
            observed = c.Require<LateInitService>().Name;
            applied++;
        }, typeof(LateInitService)));

        var service = new LateInitService(ctx, "ready").Publish();
        await service.Registration!.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, applied);
        Assert.Equal("ready", observed);
    }

    [Fact]
    public void Publish_twice_is_rejected()
    {
        var ctx = new Context();
        var service = new LateInitService(ctx, "once").Publish();

        Assert.Throws<InvalidOperationException>(() => service.Publish());
        Assert.Same(service, ctx.Get<LateInitService>());
    }

    private sealed class SlowStopService : CordisService<SlowStopService>
    {
        public SlowStopService(Context context) : base(context)
        {
        }

        public bool Stopped { get; private set; }

        public override async ValueTask StopAsync()
        {
            await Task.Yield();
            Stopped = true;
        }
    }

    private sealed class FailingStartService(Context context, Exception failure)
        : CordisService<FailingStartService>(context)
    {
        public override async ValueTask StartAsync()
        {
            await Task.Yield();
            throw failure;
        }
    }

    [Fact]
    public async Task Service_created_after_ready_contains_start_failure()
    {
        await using var ctx = new Context();
        await ctx.StartAsync();
        var expected = new InvalidOperationException("service start failed");
        var captured = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.On<Exception, string>(LifecycleEvents.Error, (_, _) =>
            throw new InvalidOperationException("broken error observer"));
        ctx.On<Exception, string>(LifecycleEvents.Error, (error, source) =>
        {
            if (source == "service/start")
            {
                captured.TrySetResult(error);
            }
        });

        _ = new FailingStartService(ctx, expected);

        Assert.Same(expected, await captured.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Async_stop_is_awaited_during_scope_disposal()
    {
        var ctx = new Context();
        var fork = ctx.Fork();
        var service = new SlowStopService(fork);

        await fork.Scope.DisposeAsync();

        Assert.True(service.Stopped);
    }

    [Fact]
    public async Task Start_is_idempotent_on_the_root()
    {
        var ctx = new Context();
        var ready = 0;
        ctx.On(LifecycleEvents.Ready, () => ready++);

        await ctx.StartAsync();
        await ctx.StartAsync();

        Assert.Equal(1, ready);
    }

    [Fact]
    public async Task Start_on_a_fork_throws()
    {
        var ctx = new Context();
        var fork = ctx.Fork();

        await Assert.ThrowsAsync<InvalidOperationException>(() => fork.StartAsync().AsTask());
    }
}
