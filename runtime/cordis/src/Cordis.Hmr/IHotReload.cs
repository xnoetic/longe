namespace Cordis.Hmr;

/// <summary>Host-neutral hot-reload service seam shared by manual mutations and watchers.</summary>
public interface IHotReload
{
    /// <summary>Runs a mutation in the serialized reload queue.</summary>
    Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellation = default);

    /// <summary>Registers an exact configuration path and returns its async disposer.</summary>
    ValueTask<Func<ValueTask>> WatchConfigAsync(
        string filename,
        Func<CancellationToken, ValueTask> refresh,
        CancellationToken cancellation = default);
}
