namespace Cordis.Loader;

/// <summary>Observable phases of one composition update transaction.</summary>
public enum CompositionUpdatePhase
{
    /// <summary>The request acquired the lifecycle gate and mutation is about to start.</summary>
    Started,

    /// <summary>Removed rows were disposed and retained handles kept their identity.</summary>
    Retained,

    /// <summary>New candidate rows were mounted and awaited stability.</summary>
    Mounted,

    /// <summary>The new composition was published as authoritative.</summary>
    Completed,

    /// <summary>The update failed; the previous composition is being restored.</summary>
    RollingBack,

    /// <summary>The previous composition was restored and is authoritative again.</summary>
    RolledBack,

    /// <summary>The rollback itself failed; only disposal remains available.</summary>
    RollbackFailed,

    /// <summary>The request used a stale base revision; no mutation ran.</summary>
    Conflict,

    /// <summary>The transaction was rejected before mutation (reentrant/unavailable/catalog/factory).</summary>
    Rejected,

    /// <summary>The request was cancelled while waiting to acquire mutation authority.</summary>
    Aborted,

    /// <summary>
    /// The last-good composition was restored but cleanup integrity could not
    /// be proven; only disposal remains available.
    /// </summary>
    CleanupIntegrityFailed,
}

/// <summary>The persistent health of one mounted composition.</summary>
public enum CompositionHealth
{
    /// <summary>The authoritative rows and their cleanup integrity are verified.</summary>
    Healthy,

    /// <summary>A recoverable incident occurred but the composition remains authoritative.</summary>
    Degraded,

    /// <summary>Authority or cleanup integrity cannot be proven.</summary>
    Faulted,
}

/// <summary>The structured terminal outcome of one composition transaction.</summary>
public enum CompositionUpdateOutcome
{
    /// <summary>The candidate committed and incremented the revision.</summary>
    Completed,

    /// <summary>The candidate failed and the previous composition was restored cleanly.</summary>
    RolledBack,

    /// <summary>The request used a stale base revision; no mutation ran.</summary>
    Conflict,

    /// <summary>The request was rejected before mutation.</summary>
    Rejected,

    /// <summary>The request was cancelled before mutation began.</summary>
    Aborted,

    /// <summary>The previous composition was restored but candidate/old cleanup integrity failed.</summary>
    CleanupIntegrityFailed,

    /// <summary>The previous composition could not be restored.</summary>
    RollbackFailed,
}

/// <summary>An immutable exception-free failure summary retained by runtime snapshots.</summary>
public sealed record CompositionFailureSnapshot
{
    /// <summary>The full type name captured when the failure settled.</summary>
    public required string ExceptionTypeName { get; init; }

    /// <summary>A detached human-readable summary of the primary failure.</summary>
    public required string Message { get; init; }
}

/// <summary>One detached terminal transaction outcome retained in the runtime snapshot.</summary>
public sealed record CompositionUpdateSnapshot
{
    /// <summary>Transaction identity.</summary>
    public required Guid UpdateId { get; init; }

    /// <summary>Structured terminal outcome.</summary>
    public required CompositionUpdateOutcome Outcome { get; init; }

    /// <summary>Revision observed when the transaction acquired execution authority.</summary>
    public required long BaseRevision { get; init; }

    /// <summary>Authoritative YAML CAS revision after the transaction settled.</summary>
    public required long Revision { get; init; }

    /// <summary>Authoritative runtime generation after the transaction settled.</summary>
    public required long Generation { get; init; }

    /// <summary>Detached failure detail; null on success.</summary>
    public CompositionFailureSnapshot? Failure { get; init; }

    /// <summary>Whether the mounted composition must be disposed/rebuilt.</summary>
    public required bool DisposalRequired { get; init; }
}

/// <summary>One terminal transaction result returned to the initiating caller.</summary>
public sealed record CompositionUpdateResult
{
    /// <summary>Transaction identity.</summary>
    public required Guid UpdateId { get; init; }

    /// <summary>Structured outcome; callers never need to parse exception text.</summary>
    public required CompositionUpdateOutcome Outcome { get; init; }

    /// <summary>Revision observed when the transaction acquired execution authority.</summary>
    public required long BaseRevision { get; init; }

    /// <summary>Authoritative YAML CAS revision after the transaction settled.</summary>
    public required long Revision { get; init; }

    /// <summary>Authoritative runtime generation after the transaction settled.</summary>
    public required long Generation { get; init; }

    /// <summary>Failure/conflict/cancellation detail; null on success.</summary>
    public Exception? Failure { get; init; }

    /// <summary>Whether the mounted composition must be disposed/rebuilt.</summary>
    public required bool DisposalRequired { get; init; }

    /// <summary>
    /// 行级非致命诊断（如 volatile 候选校验失败被保留 raw 的行）；不算失败，
    /// 由 reconcile/宿主以 warning 级别报告。
    /// </summary>
    public IReadOnlyList<string> Diagnostics { get; init; } = [];

    /// <summary>True only when the candidate committed.</summary>
    public bool Completed => Outcome == CompositionUpdateOutcome.Completed;
}

/// <summary>
/// An ordered, immutable fact about one composition update. Facts are
/// contained notifications: they describe transaction progress for observers
/// and never influence the transaction itself. Every published update id has
/// exactly one terminal phase. <see cref="CompositionUpdatePhase.Started"/>
/// means the request already acquired the lifecycle gate; queued cancellation
/// uses <see cref="CompositionUpdatePhase.Aborted"/> without a preceding Started.
/// </summary>
public sealed class CompositionUpdateFact
{
    /// <summary>Identity of the update transaction this fact belongs to.</summary>
    public required Guid UpdateId { get; init; }

    /// <summary>The phase entered.</summary>
    public required CompositionUpdatePhase Phase { get; init; }

    /// <summary>The rendered composition the update targets (or current source before factory evaluation).</summary>
    public required string Source { get; init; }

    /// <summary>YAML CAS revision observed by this transaction.</summary>
    public required long Revision { get; init; }

    /// <summary>Runtime generation observed by this transaction.</summary>
    public required long Generation { get; init; }

    /// <summary>Failure context for terminal/rollback phases; otherwise null.</summary>
    public Exception? Failure { get; init; }
}

/// <summary>Well-known names for composition update notifications.</summary>
public static class CompositionUpdateEvents
{
    /// <summary>Contained ordered <see cref="CompositionUpdateFact"/> notifications.</summary>
    public const string Update = "cordis/composition-update";

    /// <summary>
    /// Instance-local notification dispatched only to listeners owned by the
    /// updated fiber: volatile config values were committed into the running
    /// fiber's references without a remount (upstream <c>loader/volatile-update</c>).
    /// Args: the updated property paths (<see cref="IReadOnlyList{T}"/>&lt;string[]&gt;).
    /// </summary>
    public const string VolatileUpdate = "loader/volatile-update";
}
