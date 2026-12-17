using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Session.Projection;

/// <summary>
/// Validates and round-trips one projection payload. Deserialization alone is
/// not validation: <see cref="Parse"/> must reject malformed values.
/// </summary>
/// <typeparam name="T">The payload CLR type.</typeparam>
public interface IProjectionSchema<T>
{
    /// <summary>Parses and validates <paramref name="json"/>. Throws when the payload is illegal.</summary>
    T Parse(JsonElement json);

    /// <summary>Writes a validated payload.</summary>
    JsonElement Serialize(T value);
}

/// <summary>
/// Strict System.Text.Json schema: required constructor/property shape, camelCase
/// names, and <see cref="JsonUnmappedMemberHandling.Disallow"/>.
/// </summary>
/// <typeparam name="T">The payload CLR type.</typeparam>
public sealed class JsonProjectionSchema<T> : IProjectionSchema<T>
{
    private static readonly JsonSerializerOptions DefaultOptions = CreateOptions();

    private readonly Utf16JsonCodec<T> _codec;
    private readonly Action<T>? _validate;

    /// <summary>Creates a schema using the default strict options.</summary>
    public JsonProjectionSchema(Action<T>? validate = null)
        : this(DefaultOptions, validate)
    {
    }

    /// <summary>Creates a schema with caller-supplied options.</summary>
    public JsonProjectionSchema(JsonSerializerOptions options, Action<T>? validate = null)
    {
        _codec = Utf16Json.CreateCodec<T>(options);
        _validate = validate;
    }

    /// <inheritdoc />
    public T Parse(JsonElement json)
    {
        T? value;
        try
        {
            value = _codec.Deserialize(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"projection payload failed schema validation for {typeof(T).Name}: {ex.Message}",
                ex);
        }

        if (!typeof(T).IsValueType && value is null)
        {
            throw new InvalidOperationException(
                $"projection payload failed schema validation for {typeof(T).Name}: value was null");
        }

        _validate?.Invoke(value!);
        return value!;
    }

    /// <inheritdoc />
    public JsonElement Serialize(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _validate?.Invoke(value);
        return _codec.Serialize(value);
    }

    private static JsonSerializerOptions CreateOptions()
        => new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
        };
}
