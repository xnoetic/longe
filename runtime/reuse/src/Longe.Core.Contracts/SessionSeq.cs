using System.Globalization;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// One existing event position in a session log. A <see cref="SessionSeq"/> can never
/// denote a past-the-end position, a gap, or "no event yet"; those belong to
/// <see cref="SessionLogOffset"/> and <see cref="SessionSeqCursor"/>. The three
/// vocabulary types never convert implicitly to one another.
/// </summary>
[JsonConverter(typeof(SessionSeqJsonConverter))]
public readonly record struct SessionSeq : IComparable<SessionSeq>
{
    /// <summary>Creates a validated existing-event position.</summary>
    /// <param name="value">A non-negative JSON safe integer.</param>
    public SessionSeq(long value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, SessionJsonValue.MaxSafeInteger);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        Value = value;
    }

    /// <summary>Gets the underlying non-negative JSON safe integer.</summary>
    public long Value { get; }

    /// <summary>Admits a numeric value as an existing event position.</summary>
    public static explicit operator SessionSeq(long value) => new(value);

    /// <summary>Reads the underlying numeric position.</summary>
    public static explicit operator long(SessionSeq seq) => seq.Value;

    /// <summary>
    /// Rebrands one existing event position as a boundary; every valid seq value is a
    /// valid offset value. The reverse direction is deliberately absent because a
    /// boundary may equal the event count.
    /// </summary>
    public static explicit operator SessionLogOffset(SessionSeq seq) => new(seq.Value);

    /// <inheritdoc />
    public int CompareTo(SessionSeq other) => Value.CompareTo(other.Value);

    /// <summary>Compares two existing-event positions.</summary>
    public static bool operator <(SessionSeq left, SessionSeq right) => left.Value < right.Value;

    /// <summary>Compares two existing-event positions.</summary>
    public static bool operator <=(SessionSeq left, SessionSeq right) => left.Value <= right.Value;

    /// <summary>Compares two existing-event positions.</summary>
    public static bool operator >(SessionSeq left, SessionSeq right) => left.Value > right.Value;

    /// <summary>Compares two existing-event positions.</summary>
    public static bool operator >=(SessionSeq left, SessionSeq right) => left.Value >= right.Value;

    /// <summary>Formats the underlying number.</summary>
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}
