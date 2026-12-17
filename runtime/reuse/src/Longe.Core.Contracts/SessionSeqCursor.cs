using System.Globalization;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// Inclusive session-event watermark: one existing event position, or <c>-1</c> before
/// any event exists. Used only for "no event yet / last event" semantics; it is never a
/// range boundary (use <see cref="SessionLogOffset"/>) and never an event identity on
/// its own (use <see cref="SessionSeq"/>).
/// </summary>
[JsonConverter(typeof(SessionSeqCursorJsonConverter))]
public readonly record struct SessionSeqCursor : IComparable<SessionSeqCursor>
{
    /// <summary>The reserved value for "no event exists yet".</summary>
    public const long NoneValue = -1;

    /// <summary>Creates a validated cursor.</summary>
    /// <param name="value">Either <see cref="NoneValue"/> or a non-negative JSON safe integer.</param>
    public SessionSeqCursor(long value)
    {
        if (value != NoneValue)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, SessionJsonValue.MaxSafeInteger);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
        }

        Value = value;
    }

    /// <summary>Gets the cursor for "before any event".</summary>
    public static SessionSeqCursor None { get; } = new(NoneValue);

    /// <summary>Gets the underlying <c>-1</c> or non-negative JSON safe integer.</summary>
    public long Value { get; }

    /// <summary>Gets whether this cursor precedes every event.</summary>
    public bool IsNone => Value == NoneValue;

    /// <summary>Brands one existing event position as a cursor.</summary>
    public static SessionSeqCursor FromSeq(SessionSeq seq) => new(seq.Value);

    /// <summary>Admits a numeric cursor value.</summary>
    public static explicit operator SessionSeqCursor(long value) => new(value);

    /// <summary>Reads the underlying numeric cursor value.</summary>
    public static explicit operator long(SessionSeqCursor cursor) => cursor.Value;

    /// <inheritdoc />
    public int CompareTo(SessionSeqCursor other) => Value.CompareTo(other.Value);

    /// <summary>Compares two cursors in watermark order (<c>-1</c> precedes every event).</summary>
    public static bool operator <(SessionSeqCursor left, SessionSeqCursor right) => left.Value < right.Value;

    /// <summary>Compares two cursors in watermark order (<c>-1</c> precedes every event).</summary>
    public static bool operator <=(SessionSeqCursor left, SessionSeqCursor right) => left.Value <= right.Value;

    /// <summary>Compares two cursors in watermark order (<c>-1</c> precedes every event).</summary>
    public static bool operator >(SessionSeqCursor left, SessionSeqCursor right) => left.Value > right.Value;

    /// <summary>Compares two cursors in watermark order (<c>-1</c> precedes every event).</summary>
    public static bool operator >=(SessionSeqCursor left, SessionSeqCursor right) => left.Value >= right.Value;

    /// <summary>Formats the underlying number.</summary>
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}
