namespace Longe.Core;

/// <summary>
/// Linearizes one Agent publication with shutdown of an exact runtime authority generation.
/// </summary>
public interface IAgentPublicationFence
{
    /// <summary>
    /// Acquires a lease that keeps authority teardown behind one Agent publication until it
    /// commits or fully rolls back.
    /// </summary>
    /// <remarks>
    /// Acquisition fails once this authority generation starts closing. Implementations must
    /// linearize acquisition with shutdown and await all acquired leases before final drain.
    /// </remarks>
    ValueTask<AgentPublicationLease> AcquirePublicationAsync(
        CancellationToken cancellation = default);
}

/// <summary>Owns one in-flight Agent publication against an exact authority generation.</summary>
/// <remarks>
/// Repeated or concurrent disposal invokes the release callback exactly once and observes the
/// same asynchronous result.
/// </remarks>
public sealed class AgentPublicationLease : IAsyncDisposable
{
    private readonly Lazy<Task> _release;

    /// <summary>Creates a lease backed by an exactly-once asynchronous release callback.</summary>
    public AgentPublicationLease(Func<ValueTask> release)
    {
        ArgumentNullException.ThrowIfNull(release);
        _release = new Lazy<Task>(
            () => ReleaseAsync(release),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Releases this publication and observes the shared release outcome.</summary>
    public ValueTask DisposeAsync() => new(_release.Value);

    private static async Task ReleaseAsync(Func<ValueTask> release)
        => await release().ConfigureAwait(false);
}
