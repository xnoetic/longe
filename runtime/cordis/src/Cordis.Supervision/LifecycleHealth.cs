namespace Cordis.Supervision;

/// <summary>Incident severity, mirroring the supervision severity vocabulary.</summary>
public enum LifecycleSeverity
{
    /// <summary>
    /// A candidate generation failed but the last-good generation was verified
    /// restored; no operator action required.
    /// </summary>
    Recoverable,

    /// <summary>
    /// A component is down or degraded (failed fiber, pending plugin, single
    /// observer failure) while the runtime keeps serving; monitor for recovery.
    /// </summary>
    Degraded,

    /// <summary>
    /// Cleanup integrity, rollback, or state authority can no longer be
    /// proven. Automatic blind restart is forbidden: fence the current
    /// generation and rebuild the owning composition or process.
    /// </summary>
    Faulted,
}

/// <summary>Aggregate health derived from unresolved attributable conditions.</summary>
public enum LifecycleHealthState
{
    /// <summary>No unresolved degraded or faulted conditions.</summary>
    Healthy,

    /// <summary>
    /// At least one attributable degraded condition (fiber, service scope) is unresolved.
    /// Conditions remain sticky while their owner lives and are cleared upon owner scope disposal or
    /// same-key recovery. Observer operation failures and unowned transient errors are visible only in the incident
    /// stream and do not degrade aggregate health.
    /// </summary>
    Degraded,

    /// <summary>At least one faulted (integrity) condition — sticky until rebuild.</summary>
    Faulted,
}

/// <summary>
/// One recorded lifecycle incident. Facts never carry plugin instances,
/// scopes, registrations, or secret-bearing exception payloads — only detached
/// source, fiber/service identity and generation, update id, and summary values.
/// </summary>
public sealed record LifecycleIncident
{
    /// <summary>Monotonic per-supervisor sequence number.</summary>
    public required long Seq { get; init; }

    /// <summary>When the incident was recorded.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>Classified severity.</summary>
    public required LifecycleSeverity Severity { get; init; }

    /// <summary>
    /// Stable source label including identity, e.g.
    /// <c>cordis/plugin-activation:Cordis.Foo#3@2</c>.
    /// </summary>
    public required string Source { get; init; }

    /// <summary>One-line failure summary (exception message).</summary>
    public required string Summary { get; init; }

    /// <summary>Fiber identity when the incident is attributable to one exact fiber.</summary>
    public string? FiberId { get; init; }

    /// <summary>Exact fiber generation captured by the lifecycle correlation.</summary>
    public long? FiberGeneration { get; init; }

    /// <summary>Service identity when the incident is attributable to one exact service authority.</summary>
    public string? ServiceId { get; init; }

    /// <summary>Exact service generation captured by the lifecycle correlation.</summary>
    public long? ServiceGeneration { get; init; }

    /// <summary>Composition update identifier when the incident belongs to one update.</summary>
    public Guid? UpdateId { get; init; }

    /// <summary>动态包 stable id。</summary>
    public string? PackageId { get; init; }

    /// <summary>exact 包操作 generation。</summary>
    public long? PackageGeneration { get; init; }

    /// <summary>编译产物 detached 来源。</summary>
    public string? ArtifactId { get; init; }

    /// <summary>exact 编译产物 generation。</summary>
    public long? ArtifactGeneration { get; init; }

    /// <summary>Stable incident correlation shared by duplicate reporting paths.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Recoverability description.</summary>
    public required string Recoverability { get; init; }

    /// <summary>The operator action this severity demands.</summary>
    public required string RequiredAction { get; init; }
}

/// <summary>Read-only health snapshot: aggregate state plus bounded incident history.</summary>
public sealed record LifecycleHealthSnapshot
{
    /// <summary>
    /// Current aggregate health reflecting unresolved conditions with attributable owners (fiber, service scope).
    /// Conditions clear upon owner scope disposal or same-key recovery. Observer operation failures and unowned
    /// transient failures remain visible in <see cref="Incidents"/> without degrading aggregate health.
    /// </summary>
    public required LifecycleHealthState Health { get; init; }

    /// <summary>Bounded, seq-ordered incident history (most recent last).</summary>
    public required IReadOnlyList<LifecycleIncident> Incidents { get; init; }
}

/// <summary>
/// Structured host log sink for supervision incidents. Delivery uses an
/// independent bounded mailbox; overload drops the oldest pending log item and
/// a timed-out callback is detached. Implementations should not throw, but a
/// throwing sink is contained and the incident still lands in the snapshot and
/// the final fallback.
/// </summary>
public interface ILifecycleLogSink
{
    /// <summary>Writes one incident to the host structured log.</summary>
    ValueTask LogAsync(LifecycleIncident incident);
}

/// <summary>Adapts an asynchronous delegate to the lifecycle log sink contract.</summary>
public sealed class DelegateLifecycleLogSink : ILifecycleLogSink
{
    private readonly Func<LifecycleIncident, ValueTask> _log;

    /// <summary>Creates a sink backed by <paramref name="log"/>.</summary>
    /// <param name="log">The host callback invoked for each incident.</param>
    public DelegateLifecycleLogSink(Func<LifecycleIncident, ValueTask> log)
        => _log = log ?? throw new ArgumentNullException(nameof(log));

    /// <inheritdoc />
    public ValueTask LogAsync(LifecycleIncident incident) => _log(incident);
}

/// <summary>
/// Stderr fallback sink: the final supervision destination when no host logger
/// is wired. Kept allocation-light; severity and source stay machine-parseable.
/// </summary>
public sealed class StderrLifecycleLogSink : ILifecycleLogSink
{
    /// <inheritdoc />
    public ValueTask LogAsync(LifecycleIncident incident)
    {
        Console.Error.WriteLine(
            $"[cordis:{incident.Severity.ToString().ToLowerInvariant()}] " +
            $"{incident.Timestamp:O} {incident.Source}: {incident.Summary}");
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Read-only supervisor surface for reconnecting clients. Consumers read the
/// snapshot first, then add a scope-bound subscription for ordered increments;
/// real-time delivery is not the only authority.
/// </summary>
public interface ILifecycleSupervisor
{
    /// <summary>
    /// Current aggregate health and bounded incident history. Aggregate health reflects
    /// unresolved attributable conditions (fiber, service scope); conditions clear upon owner scope
    /// disposal or same-key recovery, while observer operation failures and unowned transient failures
    /// are visible in the incident stream only.
    /// </summary>
    LifecycleHealthSnapshot Snapshot();

    /// <summary>
    /// Subscribes to ordered, best-effort incident increments for the lifetime of
    /// <paramref name="owner"/>'s exact effect scope. Each listener has an independent
    /// bounded mailbox: overload drops its oldest pending increment, and a timed-out
    /// callback is detached. The authoritative bounded history remains available from
    /// <see cref="Snapshot"/>. Listener failures are contained independently, and the
    /// returned handle supports early removal.
    /// </summary>
    /// <param name="owner">The context whose scope owns the subscription.</param>
    /// <param name="handler">The asynchronous incident listener.</param>
    /// <returns>An idempotent early-unsubscribe handle.</returns>
    IDisposable Subscribe(Context owner, Func<LifecycleIncident, ValueTask> handler);
}
