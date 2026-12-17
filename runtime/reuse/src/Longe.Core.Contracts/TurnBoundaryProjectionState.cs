using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>Identifies which durable step boundary was observed most recently.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StepBoundaryKind>))]
public enum StepBoundaryKind
{
    /// <summary>The latest boundary opened a step.</summary>
    [JsonStringEnumMemberName("start")]
    Start,

    /// <summary>The latest boundary closed a step.</summary>
    [JsonStringEnumMemberName("end")]
    End,
}

/// <summary>One typed step boundary and the session sequence that recorded it.</summary>
public sealed record StepBoundaryValue
{
    /// <summary>Creates a validated boundary value.</summary>
    /// <param name="kind">Whether the event opened or closed a step.</param>
    /// <param name="seq">The position of the boundary event.</param>
    public StepBoundaryValue(StepBoundaryKind kind, SessionSeq seq)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        Kind = kind;
        Seq = seq;
    }

    /// <summary>Gets whether this boundary opened or closed a step.</summary>
    public StepBoundaryKind Kind { get; }

    /// <summary>Gets the position of the boundary event.</summary>
    public SessionSeq Seq { get; }
}

/// <summary>
/// Host-only turn/step boundary facts folded from one Agent session log.
/// <c>Longe.Core.AgentLoop</c> owns the <c>turnBoundary</c> registration; the
/// projection registry checkpoints this state but never publishes a client view.
/// Readers with a safe zero/empty interpretation must treat a missing key as
/// capability absence (no AgentLoop, therefore no turn boundary capability),
/// while readers that cannot act safely without the capability may fail loud.
/// A missing projection-registry service is a missing hard dependency, not a
/// missing-key zero value.
/// </summary>
public sealed record TurnBoundaryProjectionState
{
    /// <summary>Creates one validated immutable fold state.</summary>
    /// <param name="openTurnStartSeq">Position of the open turn start, or null between turns.</param>
    /// <param name="lastStepStartSeq">Position of the latest step start, or null before any step.</param>
    /// <param name="lastStepBoundary">The latest typed step boundary, or null before any boundary.</param>
    /// <param name="lastTurn">Latest started turn number, or zero before the first turn.</param>
    public TurnBoundaryProjectionState(
        SessionSeq? openTurnStartSeq,
        SessionSeq? lastStepStartSeq,
        StepBoundaryValue? lastStepBoundary,
        long lastTurn)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lastTurn);
        OpenTurnStartSeq = openTurnStartSeq;
        LastStepStartSeq = lastStepStartSeq;
        LastStepBoundary = lastStepBoundary;
        LastTurn = lastTurn;
    }

    /// <summary>The stable projection key owned by AgentLoop.</summary>
    public const string Key = "turnBoundary";

    /// <summary>Gets the open turn's <c>turn/start</c> position, or null between turns.</summary>
    public SessionSeq? OpenTurnStartSeq { get; }

    /// <summary>Gets the latest <c>step/start</c> position, or null before the first step.</summary>
    public SessionSeq? LastStepStartSeq { get; }

    /// <summary>Gets the latest step start/end boundary, or null before the first boundary.</summary>
    public StepBoundaryValue? LastStepBoundary { get; }

    /// <summary>Gets the latest started turn number, or zero before the first turn.</summary>
    public long LastTurn { get; }
}
