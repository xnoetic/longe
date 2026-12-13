using System.Runtime.CompilerServices;
using Cordis;
using Cordis.Hmr;
using Cordis.Scripting;

namespace Cordis.Hmr.Tests;

/// <summary>
/// #1078：<see cref="HotReloadWatcher.OnError"/> 的订阅挂在 owner scope 上，scope 回收即退订，
/// 宿主寿命的 watcher 不会钉住订阅方（尤其是 collectible ALC 里的插件）。
/// </summary>
public class HotReloadErrorObserverTests : IAsyncLifetime
{
    private readonly Context _ctx = new();
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "longe-hmr-observer-" + Guid.NewGuid().ToString("N"));

    private const string ObserverPluginSource = """
        using Cordis;
        using Cordis.Hmr;

        public sealed class ObserverPlugin : Plugin
        {
            protected override void Apply(Context context)
            {
                var sink = new Sink();
                context.Require<HotReloadWatcher>().OnError(context, sink.Record);
            }

            private sealed class Sink
            {
                public int Count;

                public void Record(string file, System.Exception error) => Count++;
            }
        }
        """;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _ctx.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Observer_is_removed_when_its_owner_scope_is_disposed()
    {
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        var owner = _ctx.Fork();
        var weakSink = Subscribe(watcher, owner);
        Assert.Equal(1, watcher.ErrorObserverCountForTesting);

        await owner.Scope.DisposeAsync();

        Assert.Equal(0, watcher.ErrorObserverCountForTesting);
        await CollectAsync(weakSink);
        Assert.False(weakSink.IsAlive);
        GC.KeepAlive(watcher);
    }

    [Fact]
    public async Task Early_unsubscribe_is_idempotent_and_survives_scope_disposal()
    {
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        var owner = _ctx.Fork();
        var subscription = watcher.OnError(owner, (_, _) => { });

        subscription.Dispose();
        subscription.Dispose();
        Assert.Equal(0, watcher.ErrorObserverCountForTesting);

        await owner.Scope.DisposeAsync();
        Assert.Equal(0, watcher.ErrorObserverCountForTesting);
    }

    [Fact]
    public async Task Subscribing_on_a_disposed_owner_is_rejected_without_residue()
    {
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        var owner = _ctx.Fork();
        await owner.Scope.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => watcher.OnError(owner, (_, _) => { }));
        Assert.Equal(0, watcher.ErrorObserverCountForTesting);
    }

    [Fact]
    public async Task Collectible_plugin_observer_does_not_pin_its_load_context()
    {
        // 旧实现是裸 event：插件 `watcher.Error += sink.Record` 后不退订，宿主寿命的 watcher
        // 就经 delegate → sink → 插件类型 钉住 collectible ALC。现在订阅随插件 scope 回收。
        await using var watcher = new HotReloadWatcher(_ctx, _dir);
        _ctx.Provide(watcher);

        var weakContext = await MountObserverAndReleaseAsync(_ctx);
        Assert.Equal(0, watcher.ErrorObserverCountForTesting);

        await CollectAsync(weakContext);
        Assert.False(weakContext.IsAlive);
        GC.KeepAlive(watcher);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Subscribe(HotReloadWatcher watcher, Context owner)
    {
        var sink = new List<Exception>();
        watcher.OnError(owner, (_, error) => sink.Add(error));
        return new WeakReference(sink);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> MountObserverAndReleaseAsync(Context ctx)
    {
        var script = new ScriptCompiler().Compile(ObserverPluginSource);
        var weak = new WeakReference(script.LoadContext);
        var handle = ctx.Plugin(script.CreatePlugin());
        await handle.AwaitSettledAsync();
        Assert.True(handle.IsActive);
        Assert.Equal(1, ctx.Require<HotReloadWatcher>().ErrorObserverCountForTesting);

        await handle.DisposeAsync();
        await script.DisposeAsync();
        return weak;
    }

    private static async Task CollectAsync(WeakReference weak)
    {
        for (var attempt = 0; weak.IsAlive && attempt < 100; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(10);
        }
    }
}
