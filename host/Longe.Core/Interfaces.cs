using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>R-29. One operation of an interface: whether it only reads or also changes something, and the
/// names of its input and output fields.</summary>
public sealed record InterfaceOperation(string Name, string Effect, string[] Input, string[] Output);

/// <summary>R-29. An interface the application opens to others, with its structure.</summary>
public sealed record ProvidedInterface(string Interface, InterfaceOperation[] Operations);

/// <summary>R-29. An interface the application wants to use: the operations it needs, and whether it takes
/// one provider or several. It never names the provider; naming one is a dependency.</summary>
public sealed record ConsumedInterface(string Interface, string[] Scope, string Providers)
{
    [JsonIgnore] public bool Many => Providers == "many";
}

/// <summary>R-29. How interfaces are written. Mapping: interfaceName and reserved in Formal.Admission.</summary>
public static class Interfaces
{
    private const int MaxItems = 32;

    /// <summary>R-29 (interfaceName). <c>&lt;prefix&gt;.&lt;name&gt;@&lt;major&gt;</c>: the prefix is the naming
    /// application's package ID, or <c>longe</c>. The major version is positive, without a leading zero.</summary>
    public static bool Named(string? text)
    {
        if (text is not { Length: <= 160 } || text.Split('@') is not [var path,var major]) return false;
        var labels = path.Split('.');
        return labels.All(Label) && (labels.Length >= 3 || labels is ["longe",_]) &&
            major.Length is > 0 and <= 9 && major.All(char.IsAsciiDigit) && major[0] != '0';
    }

    /// <summary>R-29 (reserved). Names starting with <c>longe.</c> belong to Longe itself.</summary>
    public static bool Reserved(string name) => name.StartsWith("longe.",StringComparison.Ordinal);

    private static bool Label(string text) =>
        text.Length > 0 && text[0] != '-' && text[^1] != '-' && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    // Operations and fields: a plain identifier, so a page can use it as a property name.
    private static bool Identifier(string? text) =>
        text is { Length: > 0 and <= 40 } && char.IsAsciiLetterLower(text[0]) && text.All(char.IsAsciiLetterOrDigit);

    /// <summary>R-29, D-92 sixth point. The digest covers the whole set of operations. The order they are
    /// written in does not matter. Longe computes it; a manifest cannot state one.</summary>
    public static string Digest(ProvidedInterface item) =>
        VerifiedPackage.Hash(JsonSerializer.SerializeToUtf8Bytes(item.Operations
            .OrderBy(o => o.Name,StringComparer.Ordinal).Select(o => new CanonicalOperation(
                o.Name,o.Effect,o.Input.Order(StringComparer.Ordinal).ToArray(),o.Output.Order(StringComparer.Ordinal).ToArray()))
            .ToArray(),CoreJsonContext.Strict.CanonicalOperationArray));

    private static bool Shape(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = value.EnumerateObject().Select(p => p.Name).ToArray();
        return names.Length == fields.Length && fields.All(f => names.Contains(f,StringComparer.Ordinal));
    }

    private static string? Text(JsonElement value, string field) =>
        value.GetProperty(field) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static T[]? Items<T>(JsonElement value, Func<JsonElement,T?> parse, int least = 0) where T : class
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is var count && (count < least || count > MaxItems)) return null;
        var items = value.EnumerateArray().Select(parse).ToArray();
        return Array.TrueForAll(items,x => x != null) ? items.OfType<T>().ToArray() : null;
    }

    private static string[]? Identifiers(JsonElement value, int least = 0)
    {
        var items = Items(value,v => v.ValueKind == JsonValueKind.String && Identifier(v.GetString()) ? v.GetString() : null,least);
        return items != null && items.Distinct(StringComparer.Ordinal).Count() == items.Length ? items : null;
    }

    private static InterfaceOperation? Operation(JsonElement value)
    {
        if (!Shape(value,"name","effect","input","output") || Text(value,"name") is not { } name || !Identifier(name) ||
            Text(value,"effect") is not ("read" or "write") || Identifiers(value.GetProperty("input")) is not { } input ||
            Identifiers(value.GetProperty("output")) is not { } output) return null;
        return new InterfaceOperation(name,Text(value,"effect")!,input,output);
    }

    // The interface name itself is judged by Admission.Formed, shared with the model.
    internal static ProvidedInterface[]? Provides(JsonElement value) => Items(value,item =>
        Shape(item,"interface","operations") && Text(item,"interface") is { } name &&
        Items(item.GetProperty("operations"),Operation,1) is { } operations &&
        operations.Select(o => o.Name).Distinct(StringComparer.Ordinal).Count() == operations.Length ?
            new ProvidedInterface(name,operations) : null);

    internal static ConsumedInterface[]? Consumes(JsonElement value) => Items(value,item =>
        Shape(item,"interface","scope","providers") && Text(item,"interface") is { } name &&
        Text(item,"providers") is "one" or "many" && Identifiers(item.GetProperty("scope"),1) is { } scope ?
            new ConsumedInterface(name,scope,Text(item,"providers")!) : null);

    /// <summary>R-37. The operations are written like an interface's. There may be none: other applications
    /// reach the worker only through the interfaces this one opens.</summary>
    internal static WorkerDeclaration? Worker(JsonElement value) =>
        Shape(value,"entry","digest","operations") && WorkerArchive.Named(Text(value,"entry")) &&
        Wiring.Hex(Text(value,"digest")) && Items(value.GetProperty("operations"),Operation) is { } operations &&
        operations.Select(o => o.Name).Distinct(StringComparer.Ordinal).Count() == operations.Length ?
            new WorkerDeclaration(Text(value,"entry")!,Text(value,"digest")!,operations) : null;

    internal static string[]? Supersedes(JsonElement value) =>
        Items(value,item => item.ValueKind == JsonValueKind.String ? item.GetString() : null);
}
