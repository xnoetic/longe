using System.Collections.ObjectModel;
using System.Text.Json;

namespace Longe.Core;

/// <summary>Specifies how a message event changes the model-visible surface.</summary>
public sealed record SurfaceOp
{
    private SurfaceOp(SurfaceOpKind kind, SessionSeq? start, SessionSeq? end)
    {
        Kind = kind;
        Start = start;
        End = end;
    }

    /// <summary>Gets the operation kind.</summary>
    public SurfaceOpKind Kind { get; }

    /// <summary>
    /// Gets the seq of the first shadowed node of a replace operation — the node's identity on the
    /// current surface, not the lower bound of a numeric sequence interval. Positions decide the
    /// order: <see cref="Start"/> must sit at or before <see cref="End"/> on the current surface,
    /// and either value may be numerically larger than the other (a replacement inserts a newer
    /// seq at an older position).
    /// </summary>
    public SessionSeq? Start { get; }

    /// <summary>Gets the seq of the last shadowed node of a replace operation (same identity semantics as <see cref="Start"/>).</summary>
    public SessionSeq? End { get; }

    /// <summary>Gets the operation that appends a message to the surface tail.</summary>
    public static SurfaceOp Append { get; } = new(SurfaceOpKind.Append, null, null);

    /// <summary>Creates a positional replacement operation over the current surface span from <paramref name="start"/> to <paramref name="end"/>.</summary>
    /// <param name="start">Seq of the first shadowed current surface node.</param>
    /// <param name="end">Seq of the last shadowed current surface node.</param>
    /// <returns>The replacement operation.</returns>
    /// <remarks>
    /// The shadowed set is the contiguous surface span between the two nodes' positions, so the
    /// written values carry node identity only; their numeric order is not a validity condition
    /// (<c>end &lt; start</c> is legal when the span crosses a previously inserted replacement).
    /// </remarks>
    public static SurfaceOp Replace(SessionSeq start, SessionSeq end) => new(SurfaceOpKind.Replace, start, end);
}

/// <summary>Identifies a session surface operation variant.</summary>
public enum SurfaceOpKind
{
    /// <summary>Append one message to the surface tail.</summary>
    Append,

    /// <summary>Replace an inclusive range of current surface nodes.</summary>
    Replace,
}

/// <summary>Optional metadata assigned while appending a session event.</summary>
public sealed class SessionEventMetadata
{
    /// <summary>
    /// Gets or initializes an explicit ignorable assertion. The written envelope flag is
    /// always derived from the descriptor's <see cref="SessionEventType.RequiredOnRead"/>;
    /// setting this to <see langword="true"/> on a required-on-read type fails the append.
    /// </summary>
    public bool Ignorable { get; init; }

    /// <summary>Gets or initializes the event's model-visible surface operation.</summary>
    public SurfaceOp? SurfaceOp { get; init; }

    /// <summary>Gets or initializes the unique earlier event sequences that produced this event.</summary>
    public IReadOnlyList<SessionSeq>? SourceEventSeqs { get; init; }
}

/// <summary>One immutable envelope in an append-only session log.</summary>
public sealed class SessionEvent
{
    private readonly JsonElement _data;
    private readonly ReadOnlyCollection<SessionSeq>? _sourceEventSeqs;

    /// <summary>Creates an immutable envelope from already validated values.</summary>
    /// <param name="type">Stable event name.</param>
    /// <param name="seq">Contiguous sequence number.</param>
    /// <param name="time">Unix epoch milliseconds.</param>
    /// <param name="data">Detached JSON payload.</param>
    /// <param name="ignorable">Whether an unknown reader may skip the event.</param>
    /// <param name="surfaceOp">Optional surface operation.</param>
    /// <param name="sourceEventSeqs">Optional earlier source sequences.</param>
    public SessionEvent(
        string type,
        SessionSeq seq,
        long time,
        JsonElement data,
        bool ignorable,
        SurfaceOp? surfaceOp,
        IEnumerable<SessionSeq>? sourceEventSeqs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        Type = type;
        Seq = seq;
        Time = time;
        _data = data.Clone();
        Ignorable = ignorable;
        SurfaceOp = surfaceOp;
        _sourceEventSeqs = sourceEventSeqs is null
            ? null
            : Array.AsReadOnly(sourceEventSeqs.ToArray());
    }

    /// <summary>Gets the stable event name.</summary>
    public string Type { get; }

    /// <summary>Gets the position of this event within the session log.</summary>
    public SessionSeq Seq { get; }

    /// <summary>Gets the Unix epoch timestamp in milliseconds.</summary>
    public long Time { get; }

    /// <summary>Gets the immutable authoritative JSON payload snapshot.</summary>
    public JsonElement Data => _data;

    /// <summary>Gets whether a reader may skip this event when its type is unknown.</summary>
    public bool Ignorable { get; }

    /// <summary>Gets the model-visible surface operation when present.</summary>
    public SurfaceOp? SurfaceOp { get; }

    /// <summary>Gets the cited earlier event sequences when present.</summary>
    public IReadOnlyList<SessionSeq>? SourceEventSeqs => _sourceEventSeqs;

    /// <summary>Reads a detached strongly typed payload.</summary>
    /// <typeparam name="T">The expected event payload type.</typeparam>
    /// <param name="type">The expected event descriptor.</param>
    /// <returns>A newly materialized payload.</returns>
    public T ReadData<T>(SessionEventType<T> type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!string.Equals(Type, type.Name, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Event \"{Type}\" cannot be read as \"{type.Name}\".");
        }

        return type.Read(_data);
    }
}
