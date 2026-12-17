using Longe.Subprocess;

namespace Longe.Subprocess.Local;

/// <summary>One ownership transition emitted by the local subprocess provider.</summary>
public readonly record struct ProcessOwnershipObservation(
    long OwnershipId,
    int ProcessId,
    ProcessOwnershipObservationKind Kind);

/// <summary>Process-tree ownership transitions visible to the package companion.</summary>
public enum ProcessOwnershipObservationKind
{
    /// <summary>A newly spawned handle entered the provider-owned set.</summary>
    Spawned,

    /// <summary>A completed handle left the provider-owned set.</summary>
    Closed,

    /// <summary>The provider finished disposing all owned handles.</summary>
    ProviderDisposed,
}

/// <summary>Observation seam implemented by the real local subprocess runtime.</summary>
public interface IProcessOwnershipObservationSource
{
    /// <summary>Subscribes one synchronous ownership observer.</summary>
    IDisposable Observe(Action<ProcessOwnershipObservation> observer);

    /// <summary>Reports one provider ownership transition.</summary>
    void Report(ProcessOwnershipObservation observation);
}

