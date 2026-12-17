using System.Globalization;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// A session-log gap, prefix length, or half-open range boundary. Unlike
/// <see cref="SessionSeq"/> an offset may equal the event count; it never denotes one
/// specific existing event. It is a logical position in the event array, not a byte or
/// file offset.
/// </summary>
[JsonConverter(typeof(SessionLogOffsetJsonConverter))]
public readonly record struct SessionLogOffset : IComparable<SessionLogOffset>
{
    /// <summary>Creates a validated log offset.</summary>
    /// <param name="value">A non-negative JSON safe integer.</param>
    public SessionLogOffset(long value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, SessionJsonValue.MaxSafeInteger);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        Value = value;
    }

    /// <summary>Gets the underlying non-negative JSON safe integer.</summary>
    public long Value { get; }

    /// <summary>
    /// Gets the inclusive watermark of the last event before this boundary, or
    /// <see cref="SessionSeqCursor.None"/> when the boundary is zero.
    /// </summary>
    public SessionSeqCursor LastEventCursor
        => Value == 0 ? SessionSeqCursor.None : SessionSeqCursor.FromSeq(new SessionSeq(Value - 1));

    /// <summary>Admits a numeric value as a gap or prefix length.</summary>
    public static explicit operator SessionLogOffset(long value) => new(value);

    /// <summary>Reads the underlying numeric offset.</summary>
    public static explicit operator long(SessionLogOffset offset) => offset.Value;

    /// <inheritdoc />
    public int CompareTo(SessionLogOffset other) => Value.CompareTo(other.Value);

    /// <summary>Compares two log offsets.</summary>
    public static bool operator <(SessionLogOffset left, SessionLogOffset right) => left.Value < right.Value;

    /// <summary>Compares two log offsets.</summary>
    public static bool operator <=(SessionLogOffset left, SessionLogOffset right) => left.Value <= right.Value;

    /// <summary>Compares two log offsets.</summary>
    public static bool operator >(SessionLogOffset left, SessionLogOffset right) => left.Value > right.Value;

    /// <summary>Compares two log offsets.</summary>
    public static bool operator >=(SessionLogOffset left, SessionLogOffset right) => left.Value >= right.Value;

    /// <summary>Formats the underlying number.</summary>
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}
