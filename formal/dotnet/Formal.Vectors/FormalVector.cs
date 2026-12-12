using System.Globalization;
using System.Text.Json;

namespace Formal.Vectors;

/// <summary>
/// One vector of a committed vector file. Field accessors fail with a
/// <see cref="FormalVectorContractException"/> naming file, op, vector and field.
/// </summary>
public readonly struct FormalVector(string file, string op, string name, JsonElement element)
{
    public string File { get; } = file;

    public string Op { get; } = op;

    public string Name { get; } = name;

    /// <summary>The raw (cloned) JSON object.</summary>
    public JsonElement Element { get; } = element;

    /// <summary>The <c>expected</c> field a vector built with the Lean <c>vec</c> helper carries.</summary>
    public JsonElement Expected => Get("expected");

    public bool Has(string field) => Element.TryGetProperty(field, out _);

    public JsonElement Get(string field)
    {
        if (Element.TryGetProperty(field, out var value))
        {
            return value;
        }

        var present = string.Join(", ", Element.EnumerateObject().Select(p => p.Name));
        throw new FormalVectorContractException(
            $"{Describe()}: missing field '{field}' (present: {present}). " +
            "The Lean exporter and this replay test disagree on the vector shape.");
    }

    public JsonElement? GetOptional(string field) =>
        Element.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    public string GetString(string field) => Read(field, JsonValueKind.String, v => v.GetString()!);

    public string? GetNullableString(string field) =>
        Get(field).ValueKind == JsonValueKind.Null ? null : GetString(field);

    public bool GetBoolean(string field)
    {
        var value = Get(field);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw WrongKind(field, "boolean", value),
        };
    }

    public int GetInt32(string field) => Read(field, JsonValueKind.Number, v => v.GetInt32());

    public long GetInt64(string field) => Read(field, JsonValueKind.Number, v => v.GetInt64());

    public decimal GetDecimal(string field) => Read(field, JsonValueKind.Number, v => v.GetDecimal());

    public override string ToString() => Describe();

    private string Describe() => string.Create(CultureInfo.InvariantCulture, $"formal vector {File}#{Op}/{Name}");

    private T Read<T>(string field, JsonValueKind kind, Func<JsonElement, T> read)
    {
        var value = Get(field);
        if (value.ValueKind != kind)
        {
            throw WrongKind(field, kind.ToString(), value);
        }

        try
        {
            return read(value);
        }
        catch (FormatException error)
        {
            throw new FormalVectorContractException($"{Describe()}: field '{field}' = {value.GetRawText()} is not readable as {typeof(T).Name}: {error.Message}");
        }
    }

    private FormalVectorContractException WrongKind(string field, string expected, JsonElement value) =>
        new($"{Describe()}: field '{field}' expected {expected} but was {value.ValueKind} ({value.GetRawText()}).");
}
