namespace Cordis.Loader;

/// <summary>
/// A resolved composition row. Rows keep their explicit <see cref="Id"/> when
/// patches insert, configure, or disable unrelated rows.
/// </summary>
public sealed class PluginSpec
{
    internal PluginSpec(
        string id,
        string name,
        bool disabled,
        string? configYaml,
        string source,
        PluginCatalogSource catalogSource,
        PluginPackageIdentity? package = null)
    {
        Id = id;
        Name = name;
        Disabled = disabled;
        ConfigYaml = configYaml;
        Source = source;
        CatalogSource = catalogSource;
        Package = package;
    }

    /// <summary>The stable identifier used by composition patches.</summary>
    public string Id { get; }

    /// <summary>The catalog name of the plugin mounted for this row.</summary>
    public string Name { get; }

    /// <summary>Whether the row remains configured without mounting a plugin.</summary>
    public bool Disabled { get; }

    /// <summary>Whether this row is eligible to mount.</summary>
    public bool Enabled => !Disabled;

    /// <summary>
    /// The complete normalized YAML config subtree, or <see langword="null"/>
    /// when the row has no explicit config.
    /// </summary>
    public string? ConfigYaml { get; }

    /// <summary>The document or caller layer that last changed this row.</summary>
    public string Source { get; }

    /// <summary>该行所挂插件的 catalog 来源（内建 / 外部包）。</summary>
    public PluginCatalogSource CatalogSource { get; }

    /// <summary>外部包 id；内建来源为 <see langword="null"/>。</summary>
    public string? PackageId => CatalogSource.PackageId;

    /// <summary>外部包版本；内建来源为 <see langword="null"/>。</summary>
    public string? PackageVersion => CatalogSource.Version;

    /// <summary>
    /// 内建注册显式声明的发行包身份（构建 metadata 里的
    /// <see cref="PluginPackageIdentity.PackageIdMetadataKey"/> 等）；loose 注册为
    /// <see langword="null"/>。与 <see cref="CatalogSource"/> 互补:后者承载外部包来源维度,
    /// 本属性承载内建行的发行包 provenance。
    /// </summary>
    public PluginPackageIdentity? Package { get; }
}
