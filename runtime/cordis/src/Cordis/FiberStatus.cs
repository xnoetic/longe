namespace Cordis;

/// <summary>Observable lifecycle phases of one mounted plugin fiber.</summary>
public enum FiberPhase
{
    /// <summary>Mounted but waiting for injected dependencies.</summary>
    Pending,

    /// <summary>An activation generation is being applied.</summary>
    Loading,

    /// <summary>The activation generation is applied and published.</summary>
    Active,

    /// <summary>The activation generation failed; the reason is carried on the fact.</summary>
    Failed,

    /// <summary>The applied scope is being reclaimed.</summary>
    Unloading,

    /// <summary>The mount reached its terminal state.</summary>
    Disposed,
}

/// <summary>An ordered, immutable lifecycle status fact for one plugin fiber.</summary>
/// <remarks>
/// Facts never carry the plugin instance or its scope: consumers observe
/// transitions by identity (<see cref="FiberId"/>) and generation only. Status
/// listeners cannot influence fiber lifecycle — facts are contained
/// notifications whose failures route to <see cref="LifecycleEvents.Error"/>.
/// </remarks>
public sealed class FiberStatusFact
{
    /// <summary>Root-unique identity of this mount, stable across restarts of the same handle.</summary>
    public required string FiberId { get; init; }

    /// <summary>Type name of the mounted plugin, for diagnostics.</summary>
    public required string PluginTypeName { get; init; }

    /// <summary>The generation the transition belongs to.</summary>
    public required long Generation { get; init; }

    /// <summary>The phase entered.</summary>
    public required FiberPhase Phase { get; init; }

    /// <summary>
    /// Failure reason for <see cref="FiberPhase.Failed"/> or a failed terminal
    /// <see cref="FiberPhase.Disposed"/> transition; otherwise <c>null</c>.
    /// </summary>
    public Exception? Failure { get; init; }

    /// <summary>
    /// Detached operation correlation when this fact is one observation of a
    /// lifecycle operation also reported through <see cref="LifecycleEvents.Error"/>.
    /// </summary>
    public LifecycleCorrelation? Correlation { get; init; }
}

/// <summary>Well-known names for fiber lifecycle notifications.</summary>
public static class FiberLifecycleEvents
{
    /// <summary>Contained ordered <see cref="FiberStatusFact"/> notifications.</summary>
    public const string Status = "cordis/fiber-status";
}
