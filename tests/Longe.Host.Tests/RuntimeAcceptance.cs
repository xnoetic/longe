using System.Text.Json;
using Cordis;
using Cordis.Hmr;
using Cordis.Loader;
using Cordis.Supervision;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// S-5 / A-33. Only the trusted test composition owns the root, catalog and watcher.
// Neither an application manifest nor its JavaScript can acquire these services.
public sealed partial class CenterScenarios
{
    [Fact]
    public async Task A33_HandoffCancelsTheOldConsumerOnly()
    {
        var root = new Context();
        await using var runtime = new HostRuntime(root);
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        var a = Choose(center,Make("counter"));
        var b = Choose(center,Make("peer"));
        await center.ApplyAsync(a);
        await center.ApplyAsync(b);
        var lease = Assert.IsType<AppLease>(runtime.Lookup(a.Key));
        var peer = Assert.IsType<AppLease>(runtime.Lookup(b.Key));
        var page = await center.OpenAsync(a.Key);
        var stale = new AppCall(a.Key,page.Generation,page.Token,"data.write",
            new DraftEdit("late",0,page.Generation));
        const string topic = "handoff/observe";
        var events = new List<string>();
        Context? child = null;
        ILifecycleSupervisor? cleanup = null;
        var service = root.Require<ILifecycleSupervisor>();
        var consumer = root.Inject([typeof(ILifecycleSupervisor)],ctx =>
        {
            var nested = ctx.Fork().Fork();
            child = nested;
            nested.On<string>(topic,text => events.Add(text));
            nested.Effect(() => { cleanup = nested.Get<ILifecycleSupervisor>(); });
        });
        await consumer.Completion;
        var nested = Assert.IsType<Context>(child);
        Assert.Same(service,nested.Require<ILifecycleSupervisor>());
        Assert.True(lease.Stopping.CanBeCanceled);
        Assert.False(lease.Stopping.IsCancellationRequested);

        async Task ConsumeAsync()
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan,lease.Stopping); }
            catch (OperationCanceledException) when (lease.Stopping.IsCancellationRequested)
            {
                await consumer.DisposeAsync();
            }
        }

        var work = ConsumeAsync();
        await root.EmitAsync(topic,"first");
        Assert.False(work.IsCompleted);
        Assert.Equal("applied",(await center.ApplyAsync(Request(center,a.Key,"disable"))).Phase);
        await work.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(lease.Stopping.IsCancellationRequested);
        Assert.Same(service,cleanup);
        Assert.True(nested.Scope.IsDisposed);
        Assert.Null(nested.Get<ILifecycleSupervisor>());
        Assert.Equal(0,await runtime.ListenersAsync(a.Key));
        await root.EmitAsync(topic,"after stop");
        await center.ApplyAsync(Request(center,a.Key,"enable"));
        await root.EmitAsync(topic,"after restart");
        Assert.Equal("first",Assert.Single(events));
        Assert.Equal("DENIED",(await Assert.ThrowsAsync<HostError>(() => center.CallAsync(stale))).Code);
        var fresh = await center.OpenAsync(a.Key);
        Assert.NotEqual(page.Generation,fresh.Generation);
        var replacement = Assert.IsType<AppLease>(runtime.Lookup(a.Key));
        Assert.False(replacement.Stopping.IsCancellationRequested);
        Assert.Equal("fresh",(await center.CallAsync(new AppCall(a.Key,fresh.Generation,fresh.Token,
            "data.write",new DraftEdit("fresh",0,fresh.Generation)))).Text);
        Assert.Same(peer,runtime.Lookup(b.Key));
        Assert.False(peer.Stopping.IsCancellationRequested);
        Assert.Equal(1,await runtime.ListenersAsync(b.Key));
        await center.ApplyAsync(Request(center,a.Key,"uninstall"));
        Assert.True(replacement.Stopping.IsCancellationRequested);
        Assert.Null(runtime.Lookup(a.Key));
    }

    [Fact]
    public async Task A33_HandoffSharesEventInputsWithDsh()
    {
        var root = new Context();
        await using var runtime = new HostRuntime(root);
        await runtime.StartAsync();
        using var input = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory,"fixtures","runtime-events.json")));
        var probe = input.RootElement;
        var handlers = probe.GetProperty("handlers").Deserialize<string[]>()!;
        var failures = probe.GetProperty("failures").Deserialize<string[]>()!;
        var trace = new List<string>();
        const string topic = "handoff/notify";
        foreach (var label in handlers)
        {
            root.On(topic,() =>
            {
                trace.Add(label);
                if (label != "ok") throw new InvalidOperationException(label);
            });
        }

        // Unlike DSH synchronous emit, .NET awaited emit stops after the first failure.
        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => root.EmitAsync(topic).AsTask());
        Assert.Equal(failures[0],first.Message);
        Assert.Equal(handlers[0],Assert.Single(trace));
        trace.Clear();
        var errors = await Assert.ThrowsAsync<AggregateException>(() => root.ParallelAsync(topic).AsTask());
        Assert.Equal(handlers,trace);
        Assert.Equal(failures,errors.InnerExceptions.Select(error => error.Message));

        // Contained notifications deliver the remaining listeners and report to supervision.
        trace.Clear();
        var reported = new List<string>();
        root.On(LifecycleEvents.Error,args =>
        {
            if (args is [Exception error, string source, ..] && source == topic) reported.Add(error.Message);
            return ValueTask.FromResult<object?>(null);
        });
        root.Events.EmitContained(root,topic);
        Assert.Equal(handlers,trace);
        Assert.Equal(failures,reported);
        Assert.Contains(root.Require<ILifecycleSupervisor>().Snapshot().Incidents,i => i.Source == topic);

        // The awaited .NET entry point must not translate cancellation into a
        // successful notification, or dispatch the second listener while waiting.
        const string pending = "handoff/pending";
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var later = false;
        root.On(pending,(Func<ValueTask>)(async () =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan,cancellation.Token);
        }));
        root.On(pending,() => { later = true; });
        var delivery = root.EmitAsync(pending).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(delivery.IsCompleted);
        Assert.False(later);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(later);

        const string stop = "handoff/value";
        int calls = 0;
        foreach (var choice in probe.GetProperty("shortCircuit").EnumerateArray())
        {
            object? value = choice.ValueKind switch
            {
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => choice.GetInt32()
            };
            root.On(stop,_ => { calls++; return ValueTask.FromResult(value); });
        }
        var expected = probe.GetProperty("result").GetInt32();
        var count = probe.GetProperty("expectedCalls").GetInt32();
        Assert.Equal(expected,Assert.IsType<int>(await root.BailAsync(stop)));
        Assert.Equal(count,calls);
        calls = 0;
        Assert.Equal(expected,Assert.IsType<int>(await root.SerialAsync(stop)));
        Assert.Equal(count,calls);
    }

    private sealed record WatchOptions
    {
        public string Value { get; init; } = "";
    }

    private sealed class WatchService(string value)
    {
        public string Value { get; } = value;
    }

    [Fact]
    public async Task A33_HandoffReloadsTheTrustedFileAndRestoresAfterFailure()
    {
        var root = new Context();
        await using var runtime = new HostRuntime(root);
        var catalog = new PluginCatalog();
        catalog.Register<WatchOptions>("value",options => Plugin.From(ctx =>
        {
            ctx.Provide(new WatchService(options.Value));
        }));
        catalog.Register("failing",() => Plugin.From(_ => throw new InvalidOperationException("apply failed")));
        var mounted = await runtime.StartTrustedAsync(catalog);
        var loader = new CompositionLoader(catalog);
        var core = mounted.HandlesById["applications"];
        var supervisor = root.Require<ILifecycleSupervisor>();
        await using var center = new ApplicationCenter(home,runtime);
        await center.StartAsync();
        var peer = Choose(center,Make("peer"));
        await center.ApplyAsync(peer);
        var alive = Assert.IsType<AppLease>(runtime.Lookup(peer.Key));
        var file = Path.Combine(home,"trusted.yaml");
        const string prefix = HostRuntime.CoreComposition + "\n  - ";
        const string original = prefix + "{id: example, name: value, config: {value: original}}";
        const string changed = prefix + "{id: example, name: value, config: {value: changed}}";
        await File.WriteAllTextAsync(file,original);
        await mounted.ReplaceAsync(await loader.RenderFileAsync(file));
        var first = root.Require<WatchService>();
        Assert.Equal("original",first.Value);
        var actions = new List<WatchService>();
        var releases = new List<(WatchService Bound, WatchService? Seen)>();
        var children = new List<Context>();
        const string topic = "handoff/config";
        await using var consumer = root.Inject([typeof(WatchService)],scope =>
        {
            var nested = scope.Fork().Fork();
            var bound = nested.Require<WatchService>();
            children.Add(nested);
            nested.On(topic,() => actions.Add(nested.Require<WatchService>()));
            nested.Effect(() => { releases.Add((bound,nested.Get<WatchService>())); });
        });
        await consumer.Completion;
        await root.EmitAsync(topic);
        Assert.Same(first,Assert.Single(actions));
        actions.Clear();
        var updates = new List<CompositionUpdateFact>();
        root.On<CompositionUpdateFact>(CompositionUpdateEvents.Update,fact => updates.Add(fact));
        await using var queue = new HotReloadCoordinator();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = await queue.WatchConfigAsync(file,async _ =>
        {
            try
            {
                await mounted.ReplaceAsync(await loader.RenderFileAsync(file));
                if (root.Get<WatchService>()?.Value == "changed") received.TrySetResult();
            }
            catch (Exception e) { received.TrySetException(e); }
        });
        try
        {
            await File.WriteAllTextAsync(file + ".next",changed);
            File.Move(file + ".next",file,true);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { await stop(); }
        var second = root.Require<WatchService>();
        Assert.NotSame(first,second);
        Assert.Equal("changed",second.Value);
        Assert.Null(children[0].Get<WatchService>());
        Assert.Contains(releases,r => ReferenceEquals(r.Bound,first));
        Assert.Contains(updates,f => f.Phase == CompositionUpdatePhase.Completed);
        await root.EmitAsync(topic);
        Assert.Same(second,Assert.Single(actions));
        actions.Clear();

        // Duplicate delivery cannot install another listener or restart either provider.
        await mounted.ReplaceAsync(await loader.RenderFileAsync(file));
        Assert.Same(second,root.Require<WatchService>());
        Assert.Same(core,mounted.HandlesById["applications"]);
        await root.EmitAsync(topic);
        Assert.Same(second,Assert.Single(actions));
        actions.Clear();

        // Bad YAML and unknown plugins must not start a replacement. A valid candidate
        // that fails during apply must restore the previous composition and report its id.
        updates.Clear();
        await File.WriteAllTextAsync(file,"plugins: [");
        await Assert.ThrowsAsync<CompositionException>(() => loader.RenderFileAsync(file).AsTask());
        Assert.Same(second,root.Require<WatchService>());
        await File.WriteAllTextAsync(file,prefix + "{id: invalid, name: unknown}");
        await Assert.ThrowsAsync<CompositionException>(() => loader.RenderFileAsync(file).AsTask());
        Assert.Same(second,root.Require<WatchService>());
        Assert.Empty(updates);
        await File.WriteAllTextAsync(file,prefix +
            "{id: example, name: value, config: {value: candidate}}\n  - {id: broken, name: failing}");
        var candidate = await loader.RenderFileAsync(file);
        await Assert.ThrowsAsync<CompositionException>(() => queue.RunExclusiveAsync(
            _ => mounted.ReplaceAsync(candidate).AsTask()));
        var rolledBack = Assert.Single(updates,f => f.Phase == CompositionUpdatePhase.RolledBack);
        Assert.Contains(root.Require<ILifecycleSupervisor>().Snapshot().Incidents,
            i => i.UpdateId == rolledBack.UpdateId && i.Severity == LifecycleSeverity.Recoverable);
        var restored = root.Require<WatchService>();
        Assert.Equal("changed",restored.Value);
        await root.EmitAsync(topic);
        Assert.Same(restored,Assert.Single(actions));
        actions.Clear();
        await File.WriteAllTextAsync(file,prefix +
            "{id: example, name: value, disabled: true, config: {value: changed}}");
        await mounted.ReplaceAsync(await loader.RenderFileAsync(file));
        Assert.Null(root.Get<WatchService>());
        await root.EmitAsync(topic);
        Assert.Empty(actions);
        Assert.All(releases,r => Assert.Same(r.Bound,r.Seen));
        Assert.All(children,c => Assert.Null(c.Get<WatchService>()));
        Assert.Equal(children.Count,releases.Count);
        Assert.DoesNotContain("example",mounted.HandlesById.Keys);
        await File.WriteAllTextAsync(file,original);
        await mounted.ReplaceAsync(await loader.RenderFileAsync(file));
        var rebound = root.Require<WatchService>();
        Assert.NotSame(first,rebound);
        Assert.Equal("original",rebound.Value);
        await root.EmitAsync(topic);
        Assert.Same(rebound,Assert.Single(actions));
        Assert.Same(core,mounted.HandlesById["applications"]);
        Assert.Same(supervisor,root.Require<ILifecycleSupervisor>());
        Assert.Same(alive,runtime.Lookup(peer.Key));
        Assert.False(alive.Stopping.IsCancellationRequested);
        Assert.Equal(1,await runtime.ListenersAsync(peer.Key));
    }
}
