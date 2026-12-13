using System.Collections;

namespace Cordis.Loader;

/// <summary>
/// An immutable composition candidate. Enabled rows are catalog-resolved and
/// config-validated; a row that fails either step is kept with its recorded
/// render failure (upstream module-import failure) so mount stays best-effort
/// and the startup audit decides. Its YAML rendering and runtime mounts are
/// derived from the same ordered rows.
/// </summary>
public sealed class RenderedComposition : IReadOnlyList<PluginSpec>
{
    private readonly PreparedPluginRow[] _rows;

    internal RenderedComposition(
        string source,
        PluginCatalog catalog,
        PreparedPluginRow[] rows,
        string yaml)
    {
        Source = source;
        Catalog = catalog;
        _rows = rows;
        Yaml = yaml;
    }

    /// <summary>The root document used to produce this composition.</summary>
    public string Source { get; }

    /// <summary>The deterministic YAML representation of the resolved rows.</summary>
    public string Yaml { get; }

    /// <inheritdoc />
    public int Count => _rows.Length;

    /// <inheritdoc />
    public PluginSpec this[int index] => _rows[index].Spec;

    internal IReadOnlyList<PreparedPluginRow> Rows => _rows;

    /// <summary>本次渲染的插件 catalog（config 类型/schema 投影由设置服务与内省扩展读）。</summary>
    public PluginCatalog Catalog { get; }

    /// <inheritdoc />
    public IEnumerator<PluginSpec> GetEnumerator()
        => _rows.Select(row => row.Spec).GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Returns the same deterministic YAML as <see cref="Yaml"/>.</summary>
    /// <returns>The resolved composition document.</returns>
    public override string ToString() => Yaml;
}

internal sealed class PreparedPluginRow(
    PluginSpec spec,
    Func<(IPlugin Plugin, object? Config)> createCandidate,
    object? registration,
    Type? configType,
    object? configValue,
    PluginPackageIdentity? package = null)
{
    public PluginSpec Spec { get; } = spec;

    public object? Registration { get; } = registration;

    public PluginPackageIdentity? Package { get; } = package;

    /// <summary>The catalog-declared config type; null when the plugin takes no config.</summary>
    public Type? ConfigType { get; } = configType;

    /// <summary>The bound, validated candidate config instance.</summary>
    public object? ConfigValue { get; } = configValue;

    /// <summary>Volatile property paths declared by <see cref="ConfigType"/>.</summary>
    public IReadOnlyList<string[]> VolatilePaths { get; } = VolatileConfig.PathsFor(configType);

    public (IPlugin Plugin, object? Config) CreateCandidate() => createCandidate();

    public bool IsEquivalentTo(PreparedPluginRow other)
        => Spec.Id == other.Spec.Id
            && Spec.Name == other.Spec.Name
            && Spec.Disabled == other.Spec.Disabled
            && ReferenceEquals(Registration, other.Registration)
            && HasEquivalentConfig(other);

    private bool HasEquivalentConfig(PreparedPluginRow other)
        => Spec.ConfigYaml == other.Spec.ConfigYaml
            || VolatileConfig.DeepEqual(ConfigValue, other.ConfigValue);
}
