using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Longe.Extensions;

/// <summary>One named parameter in a Service method or Event listener.</summary>
internal sealed record CordisApiParameter
{
    /// <summary>Parameter name from the exact signature.</summary>
    public required string Name { get; init; }

    /// <summary>Source-owned parameter contract.</summary>
    public required string Description { get; init; }
}

/// <summary>One public service member and its source-owned contract.</summary>
internal sealed record CordisServiceApiMethod
{
    /// <summary>Public method signature with its body stripped.</summary>
    public required string Signature { get; init; }

    /// <summary>Method purpose and behavior.</summary>
    public required string Description { get; init; }

    /// <summary>Named parameters in signature order.</summary>
    public required CordisApiParameter[] Parameters { get; init; }

    /// <summary>Non-void result contract when documented.</summary>
    public string? Returns { get; init; }

    /// <summary>Documented failure conditions.</summary>
    public string[]? Throws { get; init; }
}

/// <summary>One harness service entry and its public methods.</summary>
internal sealed record CordisServiceApiEntry
{
    /// <summary>The upstream <c>ctx.&lt;key&gt;</c> name, e.g. <c>tools</c>.</summary>
    public required string Key { get; init; }

    /// <summary>First sentence of the service class doc.</summary>
    public required string Summary { get; init; }

    /// <summary>Complete service description.</summary>
    public required string Description { get; init; }

    /// <summary>Public methods, bodies stripped, in source order.</summary>
    public required CordisServiceApiMethod[] Methods { get; init; }
}

/// <summary>One harness event: its dispatch mode, exact signature, and listener contract.</summary>
internal sealed record CordisEventApiEntry
{
    /// <summary>The scoped event name, e.g. <c>agent/status</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The dispatch mode from the declaration's mode tag.</summary>
    public required string Mode { get; init; }

    /// <summary>The exact listener signature, whitespace-normalized.</summary>
    public required string Signature { get; init; }

    /// <summary>First sentence of the event doc.</summary>
    public required string Summary { get; init; }

    /// <summary>Complete event description.</summary>
    public required string Description { get; init; }

    /// <summary>Named listener parameters in signature order.</summary>
    public required CordisApiParameter[] Parameters { get; init; }
}

/// <summary>One named type declaration referenced by a Service or Event signature.</summary>
internal sealed record CordisTypeApiEntry
{
    /// <summary>The exported type/interface name, e.g. <c>ShellRunResult</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The full declaration text, comments stripped.</summary>
    public required string Declaration { get; init; }
}

/// <summary>One ambient symbol available to a dynamic Host half.</summary>
internal sealed record CordisHostBuiltinEntry
{
    /// <summary>The symbol name, e.g. <c>ctx</c>.</summary>
    public required string Name { get; init; }

    /// <summary>What the symbol is for.</summary>
    public required string Description { get; init; }

    /// <summary>Member signatures usable inside a Host half.</summary>
    public required string[] Signatures { get; init; }
}

/// <summary>
/// The generated Cordis API catalog served to the model by the <c>Service</c>/<c>Event</c>
/// Host inspect providers — verbatim port of upstream <c>tool-cordis/api-catalog.ts</c>
/// query mechanics over embedded JSON snapshots regenerated from the anchor.
/// </summary>
/// <remarks>
/// The catalog data describes the upstream JS surface verbatim (<c>ctx.get(key)</c>
/// access expressions, TypeScript signatures and type declarations): it is generated
/// reference data, the same conceptual services and event names exist in Longe, and
/// the Client half literally runs the vendored JS runtime where these expressions are
/// real. The C# Host-half authoring surface (IPlugin contract, <c>ctx.Get&lt;T&gt;()</c>
/// access, <c>ctx.CordisHandle</c>) is taught by the adapted Builtin provider catalog
/// and the creator preset's bundled skills instead（#353：tool:cordis prompt 段已裁）。
/// </remarks>
internal static class CordisApiCatalog
{
    private const string ResourcePrefix = "Longe.Extensions.Resources.";

    /// <summary>Every catalogued service, sorted by key.</summary>
    public static IReadOnlyList<CordisServiceApiEntry> ServiceApi { get; } =
        Load<CordisServiceApiEntry[]>("cordis-service-api.json");

    /// <summary>Every catalogued event in generated order.</summary>
    public static IReadOnlyList<CordisEventApiEntry> EventApi { get; } =
        Load<CordisEventApiEntry[]>("cordis-event-api.json");

    /// <summary>Host-visible events: the catalog minus the internal <c>cordis/*</c> family.</summary>
    public static IReadOnlyList<CordisEventApiEntry> HostEventApi { get; } =
        EventApi.Where(entry => !entry.Name.StartsWith("cordis/", StringComparison.Ordinal)).ToArray();

    /// <summary>Named type declarations referenced by catalogued signatures.</summary>
    public static IReadOnlyList<CordisTypeApiEntry> TypeApi { get; } =
        Load<CordisTypeApiEntry[]>("cordis-type-api.json");

    /// <summary>Ambient symbols a dynamic Host half can use.</summary>
    public static IReadOnlyList<CordisHostBuiltinEntry> HostBuiltins { get; } =
        Load<CordisHostBuiltinEntry[]>("cordis-host-builtins.json");

    /// <summary>
    /// Project the Service catalog as a compact directory or one exact coding contract.
    /// </summary>
    /// <param name="key">Exact Service key; omit it for the compact directory.</param>
    /// <param name="services">Visible Service entries; defaults to the full catalog.</param>
    /// <returns>Compact navigation data or one detailed Service with its referenced type closure.</returns>
    public static JsonObject QueryServiceApi(
        string? key,
        IReadOnlyList<CordisServiceApiEntry>? services = null)
    {
        services ??= ServiceApi;
        if (key is null)
        {
            var servicesNode = new JsonArray();
            foreach (var service in services)
            {
                var methods = new JsonArray();
                foreach (var method in service.Methods)
                {
                    methods.Add(new JsonObject { ["signature"] = method.Signature });
                }

                servicesNode.Add(new JsonObject
                {
                    ["key"] = service.Key,
                    ["description"] = service.Summary,
                    ["methods"] = methods,
                });
            }

            return new JsonObject { ["mode"] = "catalog", ["services"] = servicesNode };
        }

        var entry = services.FirstOrDefault(candidate => candidate.Key == key);
        if (entry is null)
        {
            throw InspectErrorCodes.Stamp(
                new ArgumentException($"no catalogued Service named \"{key}\""),
                InspectErrorCodes.TargetNotFound);
        }

        return new JsonObject
        {
            ["mode"] = "service",
            ["service"] = new JsonObject
            {
                ["key"] = entry.Key,
                ["description"] = entry.Description,
                ["access"] = new JsonObject
                {
                    ["optional"] = new JsonObject
                    {
                        ["expression"] = $"ctx.get({JsonSerializer.Serialize(entry.Key)})",
                        ["requiresUndefinedCheck"] = true,
                    },
                    ["hardDependency"] = new JsonObject
                    {
                        ["inject"] = new JsonArray(entry.Key),
                        ["expression"] = ContextProperty(entry.Key),
                    },
                },
                ["methods"] = JsonSerializer.SerializeToNode(
                    entry.Methods,
                    CordisCatalogJsonContext.Default.CordisServiceApiMethodArray),
            },
            ["referencedTypes"] = JsonSerializer.SerializeToNode(
                ReferencedTypeClosure(entry.Methods.Select(method => method.Signature).ToArray()),
                CordisCatalogJsonContext.Default.CordisTypeApiEntryArray),
        };
    }

    /// <summary>
    /// Project the Event catalog as a compact directory or one exact listener contract.
    /// </summary>
    /// <param name="name">Exact Event name; omit it for the compact directory.</param>
    /// <param name="events">Visible Event entries; defaults to the full catalog.</param>
    /// <returns>Compact navigation data or one detailed Event with its referenced type closure.</returns>
    public static JsonObject QueryEventApi(
        string? name,
        IReadOnlyList<CordisEventApiEntry>? events = null)
    {
        events ??= EventApi;
        if (name is null)
        {
            var eventsNode = new JsonArray();
            foreach (var entry in events)
            {
                eventsNode.Add(new JsonObject
                {
                    ["name"] = entry.Name,
                    ["description"] = entry.Summary,
                    ["mode"] = entry.Mode,
                    ["signature"] = entry.Signature,
                });
            }

            return new JsonObject { ["mode"] = "catalog", ["events"] = eventsNode };
        }

        var match = events.FirstOrDefault(candidate => candidate.Name == name);
        if (match is null)
        {
            throw InspectErrorCodes.Stamp(
                new ArgumentException($"no catalogued Event named \"{name}\""),
                InspectErrorCodes.TargetNotFound);
        }

        return new JsonObject
        {
            ["mode"] = "event",
            ["event"] = new JsonObject
            {
                ["name"] = match.Name,
                ["description"] = match.Description,
                ["mode"] = match.Mode,
                ["signature"] = match.Signature,
                ["parameters"] = JsonSerializer.SerializeToNode(
                    match.Parameters,
                    CordisCatalogJsonContext.Default.CordisApiParameterArray),
            },
            ["referencedTypes"] = JsonSerializer.SerializeToNode(
                ReferencedTypeClosure([match.Signature]),
                CordisCatalogJsonContext.Default.CordisTypeApiEntryArray),
        };
    }

    /// <summary>
    /// The transitive closure of catalogued type shapes referenced (word-bounded) by the
    /// seed texts, in <see cref="TypeApi"/> order — upstream
    /// <c>referencedTypeClosure</c>, deliberately NOT the sorted
    /// <c>inspect.ts typeClosure</c> variant.
    /// </summary>
    private static IReadOnlyList<CordisTypeApiEntry> ReferencedTypeClosure(IReadOnlyList<string> seeds)
    {
        var included = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new List<string>(seeds);
        while (frontier.Count > 0)
        {
            var next = new List<string>();
            foreach (var entry in TypeApi)
            {
                if (included.Contains(entry.Name)
                    || !frontier.Any(text => ContainsWord(text, entry.Name)))
                {
                    continue;
                }

                included.Add(entry.Name);
                next.Add(entry.Declaration);
            }

            frontier = next;
        }

        return TypeApi.Where(entry => included.Contains(entry.Name)).ToArray();
    }

    /// <summary>JS <c>\bname\b</b> semantics with the ASCII-only <c>\w</c> definition.</summary>
    private static bool ContainsWord(string text, string word)
    {
        var index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            var headIsBoundary = index == 0 || !IsWordChar(text[index - 1]);
            var tailIndex = index + word.Length;
            var tailIsBoundary = tailIndex >= text.Length || !IsWordChar(text[tailIndex]);
            if (headIsBoundary && tailIsBoundary)
            {
                return true;
            }

            index++;
        }

        return false;

        static bool IsWordChar(char value)
            => value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';
    }

    /// <summary>The <c>ctx.&lt;key&gt;</c> member expression for an identifier-safe key.</summary>
    private static string ContextProperty(string key)
        => IsIdentifierSafe(key)
            ? $"ctx.{key}"
            : $"ctx[{JsonSerializer.Serialize(key)}]";

    /// <summary>JS <c>^[A-Za-z_$][\w$]*$</c> with the ASCII-only <c>\w</c> definition.</summary>
    private static bool IsIdentifierSafe(string key)
    {
        if (key.Length == 0 || !(key[0] is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_' or '$'))
        {
            return false;
        }

        foreach (var value in key.AsSpan(1))
        {
            if (!(value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '$'))
            {
                return false;
            }
        }

        return true;
    }

    private static T Load<T>(string file)
    {
        using var stream = typeof(CordisApiCatalog).Assembly
            .GetManifestResourceStream(ResourcePrefix + file)
            ?? throw new InvalidOperationException(
                $"Embedded resource '{ResourcePrefix + file}' is missing from Longe.Extensions.");
        return JsonSerializer.Deserialize<T>(stream, (JsonTypeInfo<T>)CordisCatalogJsonContext.Default.GetTypeInfo(typeof(T))!)
            ?? throw new InvalidOperationException($"Embedded resource '{file}' deserialized to null.");
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CordisApiParameter))]
[JsonSerializable(typeof(CordisApiParameter[]))]
[JsonSerializable(typeof(CordisServiceApiMethod))]
[JsonSerializable(typeof(CordisServiceApiMethod[]))]
[JsonSerializable(typeof(CordisServiceApiEntry))]
[JsonSerializable(typeof(CordisServiceApiEntry[]))]
[JsonSerializable(typeof(CordisEventApiEntry))]
[JsonSerializable(typeof(CordisEventApiEntry[]))]
[JsonSerializable(typeof(CordisTypeApiEntry))]
[JsonSerializable(typeof(CordisTypeApiEntry[]))]
[JsonSerializable(typeof(CordisHostBuiltinEntry))]
[JsonSerializable(typeof(CordisHostBuiltinEntry[]))]
internal sealed partial class CordisCatalogJsonContext : JsonSerializerContext;
