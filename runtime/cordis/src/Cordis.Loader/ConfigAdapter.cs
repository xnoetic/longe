using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cordis.Loader;

/// <summary>
/// Marks a plugin configuration type for compile-time binder, validator and schema
/// code generation (<c>Cordis.Loader.Generator</c>), removing runtime reflection and
/// <c>YamlDotNet.Serialization.DeserializerBuilder</c> under NativeAOT.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class CordisConfigAttribute : Attribute;

/// <summary>
/// Runtime feature switch for reflection-based config binding, validation and schema
/// introspection. Defaults to <see langword="true"/> on JIT runtimes (preserving
/// collectible ALC support) and is set to <see langword="false"/> for NativeAOT hosts.
/// </summary>
internal static class LoaderRuntimeSwitches
{
    [FeatureSwitchDefinition("Cordis.Loader.EnableReflectionConfig")]
    internal static bool EnableReflectionConfig =>
        !AppContext.TryGetSwitch("Cordis.Loader.EnableReflectionConfig", out var enabled) || enabled;
}

/// <summary>
/// Compile-time generated adapter for a plugin config type so NativeAOT hosts can
/// construct, bind (JSON and YAML), materialize volatile fields, validate and inspect
/// configurations without reflection.
/// </summary>
public interface IConfigAdapter
{
    /// <summary>Creates a default instance of the configuration type.</summary>
    object CreateDefault();

    /// <summary>Binds a JSON element using case-insensitive CLR or <c>YamlMember</c> names.</summary>
    object? BindJson(JsonElement config);

    /// <summary>Binds a YAML fragment using <c>YamlDotNet.RepresentationModel</c> only.</summary>
    object? BindYaml(string yaml);

    /// <summary>Declared fixed-path <see cref="VolatileRef{T}"/> paths.</summary>
    IReadOnlyList<string[]> VolatilePaths { get; }

    /// <summary>Declared <see cref="ConfigSecretAttribute"/> paths.</summary>
    IReadOnlyList<string[]> SecretPaths { get; }

    /// <summary>Creates missing volatile references on <paramref name="instance"/>.</summary>
    void MaterializeVolatile(object instance);

    /// <summary>Validates <paramref name="instance"/> without reflection on <c>ValidationContext</c>.</summary>
    bool Validate(object instance, List<ValidationResult> results);

    /// <summary>Exports the default instance as a JSON node without reflection.</summary>
    JsonNode? ExportDefaults();

    /// <summary>Exports a JSON Schema 2020-12 projection without reflection.</summary>
    JsonObject ExportSchema();
}

/// <summary>
/// Weak-referenced registry of compile-time generated <see cref="IConfigAdapter"/>
/// instances (never pins collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/> types).
/// </summary>
public static class ConfigAdapterRegistry
{
    private static readonly ConditionalWeakTable<Type, IConfigAdapter> Adapters = new();

    /// <summary>Registers a compile-time generated adapter for <typeparamref name="TConfig"/>.</summary>
    public static void Register<TConfig>(IConfigAdapter adapter) where TConfig : class
    {
        ArgumentNullException.ThrowIfNull(adapter);
        Adapters.AddOrUpdate(typeof(TConfig), adapter);
    }

    /// <summary>Looks up a compile-time generated adapter for <paramref name="configType"/>.</summary>
    public static bool TryGet(Type configType, [NotNullWhen(true)] out IConfigAdapter? adapter)
        => Adapters.TryGetValue(configType, out adapter);
}
