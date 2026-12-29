using Cordis;
using Cordis.Loader;
using Cordis.Supervision;

namespace Longe.Core;

// S-5. Host owns the installation journal. Cordis owns live providers, listeners and teardown.
public sealed record RuntimeView(bool Ready, long Revision, int Active, int Pending, int Failed,
    string[] Services, IReadOnlyList<RunningApp> Applications);
public sealed record RunningApp(string Key, long Generation, string Fiber);
// Cooperative cancellation for trusted in-process consumers only. Never serialize this lease.
internal sealed record AppLease(RunningApp Info, string Token, string[] Capabilities, CancellationToken Stopping)
{
    // R-36. The interfaces of the verified package this generation runs, with their structure.
    public IReadOnlyList<ProvidedInterface> Provides { get; init; } = [];
    public IReadOnlyList<ConsumedInterface> Consumes { get; init; } = [];
    // R-39. With a worker, everything it opens is answered by the worker and never by a page.
    public WorkerDeclaration? Worker { get; init; }
    // R-77, R-79. Verified declared network destinations and signer for this generation.
    public IReadOnlyList<NetworkDestination> Network { get; init; } = [];
    // R-82, R-85. Verified normalized account slots and publisher key fingerprint for this generation.
    public IReadOnlyList<NormalizedAccountSlot> Accounts { get; init; } = [];
    public string KeyFingerprint { get; init; } = "";
    public Signer Signer { get; init; } = Signer.Bundled;
}

public sealed class HostRuntime : IAsyncDisposable, IStartupProbe
{
    private const string InspectEvent = "longe/application/inspect";
    private readonly Context root;
    public HostRuntime() : this(new Context()) { }

    // Only a trusted composition root can supply the process services. Ownership transfers to
    // the runtime, so every extension drains with the same root, including on startup failure.
    internal HostRuntime(Context services)
    {
        if (!services.IsRoot || services.Scope.IsDisposed) throw new ArgumentException("Expected a live root.",nameof(services));
        root = services;
    }

    private enum Lifecycle { Created, Starting, Running, Disposing, Disposed }

    private readonly Lock lifecycleLock = new();
    private Lifecycle lifecycle = Lifecycle.Created;
    private Task? startTask;
    private Task? disposeTask;
    private MountedComposition? mounted;

    private sealed class Inspection(string key)
    {
        public string Key { get; } = key;
        public int Count { get; set; }
    }

    // One provider, one Cordis-owned registration per installed application. Each run has
    // a fresh random capability. Its lifetime is shorter than both the profile and the install.
    private sealed class DirectoryService
    {
        private readonly object gate = new();
        private readonly Dictionary<string,AppLease> entries = new(StringComparer.Ordinal);

        internal void Add(AppLease lease)
        {
            lock (gate) entries.Add(lease.Info.Key,lease);
        }

        internal void Remove(AppLease lease)
        {
            lock (gate)
            {
                if (entries.GetValueOrDefault(lease.Info.Key) == lease) entries.Remove(lease.Info.Key);
            }
        }

        internal AppLease? Get(string key)
        {
            lock (gate) return entries.GetValueOrDefault(key);
        }

        internal RunningApp[] Snapshot()
        {
            lock (gate) return entries.Values.Select(a => a.Info).OrderBy(a => a.Key,StringComparer.Ordinal).ToArray();
        }
    }

    internal const string CoreComposition = """
        plugins:
          - { id: supervision, name: supervision }
          - { id: applications, name: application-directory }
        """;

    public async Task StartAsync()
    {
        // Keep the trusted composition handle inside the process.
        _ = await StartTrustedAsync(new PluginCatalog());
    }

    // One composition per process root. Only a trusted in-process author may add providers
    // to its catalog. Normal startup loads no user files, script runner, console or watcher.
    internal async Task<MountedComposition> StartTrustedAsync(PluginCatalog catalog)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (lifecycleLock)
        {
            if (lifecycle != Lifecycle.Created) throw new InvalidOperationException();
            lifecycle = Lifecycle.Starting;
            startTask = done.Task;
        }
        MountedComposition? loaded = null;
        try
        {
            catalog.Register("supervision",() => new LifecycleSupervisorPlugin());
            catalog.Register("application-directory",() => Plugin.From(ctx =>
            {
                ctx.Provide(new DirectoryService());
            },typeof(ILifecycleSupervisor)));
            var loader = new CompositionLoader(catalog);
            loaded = await loader.LoadAsync(root,CoreComposition).ConfigureAwait(false);
            await root.StartAsync().ConfigureAwait(false);
            _ = root.Require<DirectoryService>();
            var aborted = false;
            lock (lifecycleLock)
            {
                if (lifecycle == Lifecycle.Starting)
                {
                    mounted = loaded;
                    lifecycle = Lifecycle.Running;
                }
                else
                {
                    aborted = true;
                }
            }
            if (aborted) throw new InvalidOperationException();
            return loaded;
        }
        catch
        {
            lock (lifecycleLock)
            {
                mounted = null;
                if (lifecycle == Lifecycle.Starting) lifecycle = Lifecycle.Created;
            }
            if (loaded != null) await loaded.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (lifecycleLock)
            {
                if (startTask == done.Task) startTask = null;
            }
            done.TrySetResult();
        }
    }

    // R-2. The admission trial uses an isolated, non-publishing fiber. It cannot announce a
    // running entry, grant access, or evaluate application JavaScript in the host.
    public async Task<bool> StartAsync(VerifiedPackage candidate, Draft copy)
    {
        if (candidate.Application == null || !copy.ReadableBy(candidate.Owner)) return false;
        var ready = false;
        await using var trial = root.Plugin(Plugin.From(ctx =>
        {
            _ = ctx.Require<ILifecycleSupervisor>();
            ready = candidate.Html.Length > 0 && !candidate.Html.Contains('\0') &&
                candidate.Html.Contains("<!doctype html>",StringComparison.OrdinalIgnoreCase);
        },typeof(ILifecycleSupervisor)));
        await trial.AwaitSettledAsync();
        return trial.IsActive && ready;
    }

    internal async Task<PluginHandle> MountAsync(string key, long generation, VerifiedPackage package)
    {
        var application = package.Application ?? throw new HostError("BAD_PACKAGE");
        var handle = root.Plugin(Plugin.From(ctx =>
        {
            var directory = ctx.Require<DirectoryService>();
            var entry = new AppLease(new RunningApp(key,generation,ctx.FiberId!),
                DevelopmentProfile.Secret(),application.Capabilities,ctx.Scope.Cancellation)
                {
                    Provides=application.Provides ?? [],
                    Consumes=application.Consumes ?? [],
                    Worker=application.Worker,
                    Network=application.Network ?? [],
                    Accounts=AppAccountPolicy.NormalizeAll(application.Network, application.Accounts),
                    KeyFingerprint=package.KeyFingerprint,
                    Signer=package.Signer
                };
            ctx.On<Inspection>(InspectEvent,query =>
            {
                if (query.Key == key) query.Count++;
            });
            ctx.OwnEffect(() =>
            {
                directory.Add(entry);
                return new Release(() => directory.Remove(entry));
            });
        },typeof(DirectoryService)));
        try
        {
            await handle.AwaitSettledAsync();
            if (!handle.IsActive || Lookup(key)?.Info.Generation != generation) throw new HostError("NOT_READY");
            return handle;
        }
        catch
        {
            await handle.DisposeAsync();
            throw;
        }
    }

    private sealed class Release(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    internal AppLease? Lookup(string key) => root.Get<DirectoryService>()?.Get(key);

    internal async Task<int> ListenersAsync(string key)
    {
        var query = new Inspection(key);
        await root.EmitAsync(InspectEvent,query);
        return query.Count;
    }

    // Snapshot once so the relationship between fibers and providers belongs to one revision.
    public RuntimeView View()
    {
        var snapshot = root.Registry.SnapshotRuntime();
        var apps = root.Get<DirectoryService>()?.Snapshot() ?? [];
        return new RuntimeView(root.IsReady,snapshot.Generation,
            snapshot.Fibers.Count(f => f.Bucket == FiberBucket.Active),
            snapshot.Fibers.Count(f => f.Bucket == FiberBucket.Pending),
            snapshot.Fibers.Count(f => f.Bucket == FiberBucket.Failed),
            snapshot.Services.Where(s => s.Published).Select(s => s.Key.Name).Order(StringComparer.Ordinal).ToArray(),
            apps.Where(a => snapshot.Fibers.Any(f => f.FiberId == a.Fiber && f.Bucket == FiberBucket.Active)).ToArray());
    }

    public ValueTask DisposeAsync()
    {
        Task? existing = null;
        TaskCompletionSource? gateTcs = null;
        lock (lifecycleLock)
        {
            if (lifecycle == Lifecycle.Disposed) return ValueTask.CompletedTask;
            if (lifecycle == Lifecycle.Disposing) existing = disposeTask!;
            else
            {
                lifecycle = Lifecycle.Disposing;
                gateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                disposeTask = gateTcs.Task;
            }
        }
        if (existing != null) return new ValueTask(existing);
        return new ValueTask(RunDisposeAsync(gateTcs!));
    }

    private async Task RunDisposeAsync(TaskCompletionSource gateTcs)
    {
        try { await DisposeCoreAsync().ConfigureAwait(false); }
        catch (Exception ex) { gateTcs.TrySetException(ex); throw; }
        gateTcs.TrySetResult();
    }

    private async Task DisposeCoreAsync()
    {
        Task? pendingStart;
        lock (lifecycleLock) pendingStart = startTask;
        if (pendingStart != null) await pendingStart.ConfigureAwait(false);

        MountedComposition? toDispose;
        lock (lifecycleLock)
        {
            toDispose = mounted;
            mounted = null;
        }
        try { if (toDispose != null) await toDispose.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            await root.DisposeAsync().ConfigureAwait(false);
            lock (lifecycleLock) lifecycle = Lifecycle.Disposed;
        }
    }
}
