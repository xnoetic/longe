using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// Numeric JSON codec for <see cref="SessionSeq"/>: the wire encoding stays a plain
/// integer, and non-integral, negative, or unsafe values fail closed.
/// </summary>
public sealed class SessionSeqJsonConverter : JsonConverter<SessionSeq>
{
    /// <inheritdoc />
    public override SessionSeq Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        try
        {
            return new SessionSeq(JsonPositionCodec.ReadInt64(ref reader, nameof(SessionSeq)));
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new JsonException("SessionSeq must be a non-negative JSON safe integer.", exception);
        }
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        SessionSeq value,
        JsonSerializerOptions options)
        => writer.WriteNumberValue(value.Value);
}

/// <summary>
/// Numeric JSON codec for <see cref="SessionLogOffset"/>: the wire encoding stays a
/// plain integer, and non-integral, negative, or unsafe values fail closed.
/// </summary>
public sealed class SessionLogOffsetJsonConverter : JsonConverter<SessionLogOffset>
{
    /// <inheritdoc />
    public override SessionLogOffset Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        try
        {
            return new SessionLogOffset(JsonPositionCodec.ReadInt64(ref reader, nameof(SessionLogOffset)));
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new JsonException("SessionLogOffset must be a non-negative JSON safe integer.", exception);
        }
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        SessionLogOffset value,
        JsonSerializerOptions options)
        => writer.WriteNumberValue(value.Value);
}

/// <summary>
/// Numeric JSON codec for <see cref="SessionSeqCursor"/>: the wire encoding stays a
/// plain integer (<c>-1</c> or a non-negative safe integer), and anything else fails
/// closed.
/// </summary>
public sealed class SessionSeqCursorJsonConverter : JsonConverter<SessionSeqCursor>
{
    /// <inheritdoc />
    public override SessionSeqCursor Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        try
        {
            return new SessionSeqCursor(JsonPositionCodec.ReadInt64(ref reader, nameof(SessionSeqCursor)));
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new JsonException("SessionSeqCursor must be -1 or a non-negative JSON safe integer.", exception);
        }
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        SessionSeqCursor value,
        JsonSerializerOptions options)
        => writer.WriteNumberValue(value.Value);
}

internal static class JsonPositionCodec
{
    internal static long ReadInt64(ref Utf8JsonReader reader, string typeName)
    {
        if (reader.TokenType != JsonTokenType.Number
            || !reader.TryGetInt64(out var value))
        {
            throw new JsonException(
                $"A session position of type {typeName} must be an integer within the JSON safe-integer range.");
        }

        return value;
    }
}
