namespace Cordis;

/// <summary>The authoritative activation bucket of one registry-visible plugin fiber.</summary>
public enum FiberBucket
{
    /// <summary>Waiting for one or more injected services.</summary>
    Pending,

    /// <summary>The latest requested activation belongs to the runnable set.</summary>
    Active,

    /// <summary>The latest activation generation failed.</summary>
    Failed,

    /// <summary>The fiber left the activation graph but still owns visible services being reclaimed.</summary>
    Retiring,
}

/// <summary>An immutable exception-free summary of one fiber reconciliation failure.</summary>
public sealed class FiberFailureSnapshot
{
    internal FiberFailureSnapshot(string exceptionTypeName, string message)
    {
        ExceptionTypeName = exceptionTypeName;
        Message = message;
    }

    /// <summary>The full type name of the observed failure.</summary>
    public string ExceptionTypeName { get; }

    /// <summary>The failure message captured when the authoritative fiber state changed.</summary>
    public string Message { get; }
}

/// <summary>
/// A detached immutable view of one registered service. It identifies the
/// exact service publication and owner generation without exposing the service
/// instance, registration, scope, or mutation authority.
/// </summary>
public sealed class ServiceSnapshot
{
    internal ServiceSnapshot(
        Type key,
        string? ownerFiberId,
        long? ownerFiberGeneration,
        long serviceGeneration,
        bool published)
    {
        Key = key;
        OwnerFiberId = ownerFiberId;
        OwnerFiberGeneration = ownerFiberGeneration;
        ServiceGeneration = serviceGeneration;
        Published = published;
    }

    /// <summary>The service key (typically a service-definition interface type).</summary>
    public Type Key { get; }

    /// <summary>
    /// The fiber that provided this service, or <see langword="null"/> when the
    /// providing scope belongs to no plugin fiber (for example the root scope).
    /// </summary>
    public string? OwnerFiberId { get; }

    /// <summary>
    /// The exact owner activation generation, or <see langword="null"/> for a
    /// service provided outside a plugin fiber.
    /// </summary>
    public long? OwnerFiberGeneration { get; }

    /// <summary>
    /// Root-unique monotonic identity of the exact service value generation.
    /// Updating a registration to a different instance creates a new generation.
    /// </summary>
    public long ServiceGeneration { get; }

    /// <summary>Whether the service is visible to dependents rather than reserved by an in-flight apply.</summary>
    public bool Published { get; }
}

/// <summary>
/// A detached immutable view of one registry-visible plugin fiber, including
/// the authoritative reconciliation generation, phase, dependencies, and bucket.
/// </summary>
public sealed class FiberSnapshot
{
    internal FiberSnapshot(
        string fiberId,
        string pluginTypeName,
        IReadOnlyList<Type> inject,
        IReadOnlyList<Type> missing,
        FiberBucket bucket,
        long desiredGeneration,
        long currentGeneration,
        FiberPhase phase,
        FiberFailureSnapshot? failure,
        string? parentFiberId)
    {
        FiberId = fiberId;
        ParentFiberId = parentFiberId;
        PluginTypeName = pluginTypeName;
        Inject = Array.AsReadOnly(inject.ToArray());
        Missing = Array.AsReadOnly(missing.ToArray());
        Bucket = bucket;
        DesiredGeneration = desiredGeneration;
        CurrentGeneration = currentGeneration;
        Phase = phase;
        Failure = failure;
    }

    /// <summary>Root-unique identity of the mount, stable across restarts of the same handle.</summary>
    public string FiberId { get; }

    /// <summary>拥有此挂载的最近父 fiber；根挂载为空，仅含 detached identity。</summary>
    public string? ParentFiberId { get; }

    /// <summary>Type name of the mounted plugin, for diagnostics.</summary>
    public string PluginTypeName { get; }

    /// <summary>The declared <see cref="IPlugin.Inject"/> set.</summary>
    public IReadOnlyList<Type> Inject { get; }

    /// <summary>Declared dependencies not currently published; empty outside <see cref="FiberBucket.Pending"/>.</summary>
    public IReadOnlyList<Type> Missing { get; }

    /// <summary>The authoritative activation bucket visible at the snapshot generation.</summary>
    public FiberBucket Bucket { get; }

    /// <summary>The latest reconciliation generation requested by the registry.</summary>
    public long DesiredGeneration { get; }

    /// <summary>
    /// The latest generation whose authoritative phase has settled or reached
    /// its publication cut. It may trail <see cref="DesiredGeneration"/> while
    /// cleanup or activation is in flight.
    /// </summary>
    public long CurrentGeneration { get; }

    /// <summary>The authoritative lifecycle phase visible at the snapshot generation.</summary>
    public FiberPhase Phase { get; }

    /// <summary>An immutable failure summary for the current failed state, otherwise <see langword="null"/>.</summary>
    public FiberFailureSnapshot? Failure { get; }
}

/// <summary>
/// One immutable atomic view of all registry-visible fibers and services.
/// Every member is captured while the registry's single mutation gate is held.
/// </summary>
public sealed class RegistryRuntimeSnapshot
{
    internal RegistryRuntimeSnapshot(
        long generation,
        IReadOnlyList<FiberSnapshot> fibers,
        IReadOnlyList<ServiceSnapshot> services)
    {
        Generation = generation;
        Fibers = Array.AsReadOnly(fibers.ToArray());
        Services = Array.AsReadOnly(services.ToArray());
    }

    /// <summary>
    /// Monotonic registry mutation generation. Equal values denote snapshots
    /// with no intervening authoritative registry mutation.
    /// </summary>
    public long Generation { get; }

    /// <summary>Every fiber visible in this registry generation.</summary>
    public IReadOnlyList<FiberSnapshot> Fibers { get; }

    /// <summary>Every reserved or published service visible in this registry generation.</summary>
    public IReadOnlyList<ServiceSnapshot> Services { get; }
}
