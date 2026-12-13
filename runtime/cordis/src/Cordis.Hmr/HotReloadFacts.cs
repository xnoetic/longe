namespace Cordis.Hmr;

/// <summary>Settled outcome of one per-file hot-reload attempt.</summary>
public enum HotReloadOutcome
{
    /// <summary>The candidate compiled, applied, and is now the mounted generation.</summary>
    Mounted,

    /// <summary>The file's mounted plugin was disposed and the entry removed.</summary>
    Unmounted,

    /// <summary>The source file could not be read; the previous plugin stays mounted.</summary>
    ReadFailed,

    /// <summary>Compilation failed; the previous plugin stays mounted.</summary>
    CompileFailed,

    /// <summary>The candidate compiled but apply failed and no previous mount was restored.</summary>
    ApplyFailed,

    /// <summary>The candidate's apply failed and the previous generation was restored.</summary>
    RestoredLastGood,
}

/// <summary>
/// One detached, immutable fact per settled per-file reload attempt. Facts carry
/// identity (<see cref="File"/>), the artifact generation the outcome settled on,
/// and a projected failure message — never the plugin, script, or exception, so
/// ledger consumers cannot pin a collectible ALC.
/// </summary>
/// <param name="File">Full path of the watched source file.</param>
/// <param name="Outcome">How the attempt settled.</param>
/// <param name="Generation">
/// The mounted artifact generation after the outcome (<see cref="HotReloadOutcome.Mounted"/>,
/// <see cref="HotReloadOutcome.RestoredLastGood"/>, and a <see cref="HotReloadOutcome.CompileFailed"/>/
/// <see cref="HotReloadOutcome.ReadFailed"/> that kept the previous mount), or <see langword="null"/>
/// when nothing is mounted for the file.
/// </param>
/// <param name="Failure">Projected failure message for failed outcomes; otherwise <see langword="null"/>.
/// Nested stage/cause messages are appended in causal order (outer stage first).</param>
public sealed record HotReloadFact(
    string File,
    HotReloadOutcome Outcome,
    long? Generation,
    string? Failure);

/// <summary>Well-known names for hot-reload notifications.</summary>
public static class HotReloadEvents
{
    /// <summary>
    /// Contained <see cref="HotReloadFact"/> notification emitted once per settled
    /// per-file reload or unmount. Listener failures route to
    /// <see cref="Cordis.LifecycleEvents.Error"/> and never affect the watcher.
    /// </summary>
    public const string Reload = "cordis/hmr-reload";
}

/// <summary>
/// One watched file's mounted state inside a <see cref="HotReloadSnapshot"/>.
/// </summary>
/// <param name="File">Full path of the watched source file.</param>
/// <param name="Generation">The mounted artifact generation.</param>
/// <param name="Active">Whether the mounted plugin handle is currently active.</param>
public sealed record HotReloadMountedFile(string File, long Generation, bool Active);

/// <summary>
/// A detached point-in-time projection of the watcher's bookkeeping for console
/// and diagnostic consumers. Values are copied under the watcher's gate; no live
/// handle, script, or exception crosses the boundary, so nothing here can pin a
/// collectible ALC.
/// </summary>
/// <param name="Running">Whether the watcher loop is currently running.</param>
/// <param name="Faulted">Whether the watcher has entered its terminal fault state.</param>
/// <param name="Fault">Projected terminal fault message; otherwise <see langword="null"/>.</param>
/// <param name="Converged">
/// No dirty files, pending cleanups, or in-flight operation — the mounted set is
/// the settled result of the latest observed file-system state.
/// </param>
/// <param name="PendingFiles">Dirty files queued for the next reconciliation pass.</param>
/// <param name="PendingCleanups">Deferred unload bookkeeping entries awaiting retry.</param>
/// <param name="RetentionGracePeriod">The grace period used for retired-ALC retention checks.</param>
/// <param name="Files">Mounted files with their generations and active flags.</param>
public sealed record HotReloadSnapshot(
    bool Running,
    bool Faulted,
    string? Fault,
    bool Converged,
    int PendingFiles,
    int PendingCleanups,
    TimeSpan RetentionGracePeriod,
    IReadOnlyList<HotReloadMountedFile> Files);
