using System.Text.Json;

namespace Cordis.Loader;

/// <summary>
/// 一条 catalog 条目的来源维度：内建（随宿主编译）或外部包（树外插件包贡献）。
/// 外部来源携带 <c>packageId@version</c>，用于冲突判定、行快照透出与诊断分组。
/// </summary>
public sealed record PluginCatalogSource
{
    private PluginCatalogSource(string? packageId, string? version)
    {
        PackageId = packageId;
        Version = version;
    }

    /// <summary>内建来源的唯一单例。</summary>
    public static PluginCatalogSource Builtin { get; } = new(null, null);

    /// <summary>
    /// 构造一个外部包来源。
    /// </summary>
    /// <param name="packageId">贡献该条目的包 id（反向域名，原样含点）。</param>
    /// <param name="version">该包版本（SemVer 字符串）。</param>
    /// <returns>携带 <c>packageId@version</c> 的外部来源。</returns>
    public static PluginCatalogSource External(string packageId, string version)
    {
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentException.ThrowIfNullOrEmpty(version);
        return new PluginCatalogSource(packageId, version);
    }

    /// <summary>该条目是否由外部包贡献。</summary>
    public bool IsExternal => PackageId is not null;

    /// <summary>外部包 id；内建来源为 <see langword="null"/>。</summary>
    public string? PackageId { get; }

    /// <summary>外部包版本；内建来源为 <see langword="null"/>。</summary>
    public string? Version { get; }

    /// <summary>诊断用的短标签：内建为 <c>(builtin)</c>，外部为 <c>packageId@version</c>。</summary>
    public override string ToString()
        => IsExternal ? $"{PackageId}@{Version}" : "(builtin)";
}

/// <summary>
/// The registry of name → plugin factories a composition document can mount.
/// Composition documents reference plugins by name; the catalog is where the
/// host assembles the available set; source-plugin loading is provided by
/// <c>Cordis.Scripting</c> and <c>Cordis.Hmr</c>.
/// <para>
/// 每条条目携带来源维度（内建 / 外部包）。外部注册遵守 fail-closed 冲突规则：
/// 遮蔽内建名、与不同包同名外部条目冲突均在注册时立即抛出并指名冲突方；同包
/// 重注册（版本升级）替换自身条目。所有读写操作在同一 <c>lock</c> 下完成，
/// 未来热管理器会在别的线程注册。
/// </para>
/// </summary>
public sealed class PluginCatalog
{
    private sealed record Entry(
        Type? ConfigType,
        Func<object?, IPlugin> Factory,
        PluginCatalogSource Source,
        PluginPackageIdentity? Package);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    // 展示元数据侧表（PluginCatalogIntrospection 消费）：与条目注册同锁族但独立锁，
    // 未登记元数据的条目按 name 显示、归「其他」组，不阻塞任何注册路径。
    internal readonly object _metadataGate = new();
    internal readonly Dictionary<string, PluginCatalogMetadata> _metadata = new(StringComparer.Ordinal);

    /// <summary>Names under which plugins are currently registered.</summary>
    public IReadOnlyCollection<string> Names
    {
        get
        {
            lock (_gate)
            {
                return _entries.Keys.ToArray();
            }
        }
    }

    /// <summary>当前每条条目的名字与来源的不可变快照。</summary>
    public IReadOnlyList<(string Name, PluginCatalogSource Source)> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries
                    .Select(entry => (entry.Key, entry.Value.Source))
                    .ToArray();
            }
        }
    }

    /// <summary>Whether <paramref name="name"/> is registered.</summary>
    public bool Contains(string name)
    {
        lock (_gate)
        {
            return _entries.ContainsKey(name);
        }
    }

    /// <summary>
    /// 注册一个接收配置对象的内建插件。YAML <c>config</c> 映射会反序列化为
    /// <typeparamref name="TConfig"/>，并在执行工厂前通过 DataAnnotations 校验。
    /// </summary>
    /// <typeparam name="TConfig">从注册行反序列化得到的配置类型。</typeparam>
    /// <param name="name">稳定的 catalog 行名。</param>
    /// <param name="factory">配置校验通过后创建插件的工厂。</param>
    /// <param name="package">可选的内建发行包身份。</param>
    /// <param name="metadata">随注册声明的可选、不可变工作台元数据。</param>
    public void Register<TConfig>(
        string name,
        Func<TConfig, IPlugin> factory,
        PluginPackageIdentity? package = null,
        PluginCatalogMetadata? metadata = null)
        where TConfig : class, new()
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
        {
            _entries[name] = new Entry(
                typeof(TConfig),
                config => factory((TConfig)config!),
                PluginCatalogSource.Builtin,
                package);
        }

        if (metadata is not null)
        {
            this.RegisterMetadata(name, metadata);
        }
    }

    /// <summary>注册一个不接收配置的内建插件；为其提供 <c>config</c> 节会被视为错误。</summary>
    /// <param name="name">稳定的 catalog 行名。</param>
    /// <param name="factory">创建插件的工厂。</param>
    /// <param name="package">可选的内建发行包身份。</param>
    /// <param name="metadata">随注册声明的可选、不可变工作台元数据。</param>
    public void Register(
        string name,
        Func<IPlugin> factory,
        PluginPackageIdentity? package = null,
        PluginCatalogMetadata? metadata = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
        {
            _entries[name] = new Entry(null, _ => factory(), PluginCatalogSource.Builtin, package);
        }

        if (metadata is not null)
        {
            this.RegisterMetadata(name, metadata);
        }
    }

    /// <summary>
    /// 注册一个由外部包贡献、接收 config 对象的插件。语义与
    /// <see cref="Register{TConfig}(string, Func{TConfig, IPlugin})"/> 相同，
    /// 但条目携带 <paramref name="packageId"/>@<paramref name="version"/> 来源，
    /// 并按 fail-closed 规则判定冲突。
    /// </summary>
    /// <param name="name">插件名（通常带 packageId 前缀）。</param>
    /// <param name="packageId">贡献该条目的包 id。</param>
    /// <param name="version">该包版本。</param>
    /// <param name="factory">config 实例 → 插件实例。</param>
    public void RegisterExternal<TConfig>(
        string name,
        string packageId,
        string version,
        Func<TConfig, IPlugin> factory)
        where TConfig : class, new()
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentNullException.ThrowIfNull(factory);
        RegisterExternalEntry(
            name,
            packageId,
            version,
            new Entry(
                typeof(TConfig),
                config => factory((TConfig)config!),
                PluginCatalogSource.External(packageId, version),
                Package: null));
    }

    /// <summary>
    /// 注册一个由外部包贡献、无 config 的插件；给它写 <c>config</c> 段是错误。
    /// </summary>
    /// <param name="name">插件名（通常带 packageId 前缀）。</param>
    /// <param name="packageId">贡献该条目的包 id。</param>
    /// <param name="version">该包版本。</param>
    /// <param name="factory">插件实例工厂。</param>
    public void RegisterExternal(
        string name,
        string packageId,
        string version,
        Func<IPlugin> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentNullException.ThrowIfNull(factory);
        RegisterExternalEntry(
            name,
            packageId,
            version,
            new Entry(null, _ => factory(), PluginCatalogSource.External(packageId, version), Package: null));
    }

    /// <summary>
    /// 注册一个由外部包贡献、config 类型在运行期才可知（<paramref name="configType"/> 是运行期
    /// <see cref="Type"/>）的插件。树外插件包的 config 类型从加载的程序集反射得到，无法用泛型
    /// <see cref="RegisterExternal{TConfig}(string, string, string, Func{TConfig, IPlugin})"/> 表达，
    /// 因此提供此非泛型重载，与既有泛型重载共用同一 fail-closed 冲突判定。
    /// </summary>
    /// <param name="name">插件名（通常带 packageId 前缀）。</param>
    /// <param name="packageId">贡献该条目的包 id。</param>
    /// <param name="version">该包版本。</param>
    /// <param name="configType">
    /// config 类型（运行期 <see cref="Type"/>）；<see langword="null"/> 表示无 config，
    /// 给它写 <c>config</c> 段是错误。给定时必须有无参构造，绑定语义与内建 config 一致。
    /// </param>
    /// <param name="factory">已物化的 config 实例（或 <see langword="null"/>）→ 插件实例。</param>
    public void RegisterExternal(
        string name,
        string packageId,
        string version,
        Type? configType,
        Func<object?, IPlugin> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentNullException.ThrowIfNull(factory);
        RegisterExternalEntry(
            name,
            packageId,
            version,
            new Entry(configType, factory, PluginCatalogSource.External(packageId, version), Package: null));
    }

    private void RegisterExternalEntry(string name, string packageId, string version, Entry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(name, out var existing))
            {
                var existingSource = existing.Source;
                if (!existingSource.IsExternal)
                {
                    // external 遮蔽内建名：fail closed，指名被遮蔽的内建 name。
                    throw new InvalidOperationException(
                        $"External plugin '{name}' from package '{packageId}@{version}' shadows " +
                        $"builtin plugin name '{name}'; external names must not collide with builtin names.");
                }

                if (!string.Equals(existingSource.PackageId, packageId, StringComparison.Ordinal))
                {
                    // 不同 packageId 声明同名外部条目：fail closed，同时指名两个 packageId@version。
                    throw new InvalidOperationException(
                        $"Plugin name '{name}' is claimed by two packages: " +
                        $"'{existingSource.PackageId}@{existingSource.Version}' and '{packageId}@{version}'; " +
                        "external plugin names must be unique across packages.");
                }

                // 同 packageId 重注册（版本升级）：允许，替换自身条目。
            }

            _entries[name] = entry;
        }
    }

    /// <summary>
    /// 注销一个外部包贡献的 catalog 条目（热卸载路径）。条目缺失时幂等 no-op；条目属于同
    /// <paramref name="packageId"/> 的其它版本（已被新版本注册取代）时同样 no-op——新注册
    /// 已经替换了旧引用；条目属于<b>不同</b> packageId 时 fail closed（不得误删他包条目）。
    /// </summary>
    /// <param name="name">要注销的插件 name。</param>
    /// <param name="packageId">贡献该条目的包 id。</param>
    /// <param name="version">被卸载的版本。</param>
    public void UnregisterExternal(string name, string packageId, string version)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentException.ThrowIfNullOrEmpty(version);
        lock (_gate)
        {
            if (!_entries.TryGetValue(name, out var existing))
            {
                return;
            }

            var source = existing.Source;
            if (!source.IsExternal)
            {
                throw new InvalidOperationException(
                    $"Cannot unregister builtin plugin '{name}'; external unload must not remove builtin entries.");
            }

            if (!string.Equals(source.PackageId, packageId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Cannot unregister plugin '{name}': it is registered by package " +
                    $"'{source.PackageId}@{source.Version}', not '{packageId}@{version}'.");
            }

            if (string.Equals(source.Version, version, StringComparison.Ordinal))
            {
                _entries.Remove(name);
            }

            // 同包其它版本：新注册已取代旧条目，保持现状（no-op）。
        }
    }

    internal (Type? ConfigType, Func<object?, IPlugin> Factory, PluginCatalogSource Source, object Registration, PluginPackageIdentity? Package)?
        TryResolve(string name)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(name, out var entry)
                ? (entry.ConfigType, entry.Factory, entry.Source, entry, entry.Package)
                : null;
        }
    }

    /// <summary>条目的 config 类型（无 config 为 null）；未注册为 null。表单投影与内省扩展消费。</summary>
    public Type? ConfigTypeOf(string name)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(name, out var entry) ? entry.ConfigType : null;
        }
    }

    /// <summary>条目来源；未注册为 null。内省扩展消费。</summary>
    internal PluginCatalogSource? SourceOf(string name)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(name, out var entry) ? entry.Source : null;
        }
    }

    /// <summary>来源 + 是否有 config + 提供程序集名的合并读取；未注册时为 null。</summary>
    internal (PluginCatalogSource? Source, bool HasConfig, string? Assembly) DescribeEntry(string name)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(name, out var entry)
                ? (entry.Source, entry.ConfigType is not null, entry.Package?.Name)
                : (null, false, null);
        }
    }

    /// <summary>
    /// Creates one plugin instance by name, materializing an optional JSON
    /// config into the entry's config type with DataAnnotations validation.
    /// A null <paramref name="config"/> on a typed entry default-constructs the
    /// config type (same semantics as a composition row without <c>config</c>).
    /// </summary>
    /// <param name="name">The registered plugin name.</param>
    /// <param name="config">Detached JSON config, or null for the config type's defaults.</param>
    /// <returns>The created plugin.</returns>
    public IPlugin Create(string name, System.Text.Json.JsonElement? config)
        => CreateWithProvenance(name, config).Plugin;

    /// <summary>从同一个 catalog registration 创建插件并捕获其 package identity。</summary>
    public CatalogPluginCandidate CreateWithProvenance(string name, JsonElement? config)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var resolved = TryResolve(name)
            ?? throw new ArgumentException(
                $"Unknown plugin '{name}'; known plugins: {DescribeKnownPlugins()}.",
                nameof(name));
        var (configType, factory, _, _, package) = resolved;
        object? materialized = null;
        if (configType is not null)
        {
            if (config is null)
            {
                // 与组合行 BindConfig 同语义：未给 config 时无参构造默认实例（Register<TConfig>
                // 的 new() 约束与 RegisterExternal 的 configType 契约都要求无参构造）。
                try
                {
                    materialized = ConfigBinder.CreateDefault(configType);
                }
                catch (MissingMethodException ex)
                {
                    throw new ArgumentException(
                        $"Plugin '{name}' declares {configType.Name} without a parameterless " +
                        "constructor and no config was given.", nameof(config), ex);
                }
            }
            else
            {
                materialized = ConfigBinder.Bind(config.Value, configType)
                    ?? throw new ArgumentException($"Plugin '{name}' config deserialized to null.", nameof(config));
            }

            // 与组合行 BindConfig 同语义：上游 .volatile() 的输出总是引用，缺省
            // 字段也得到 VolatileRef<undefined>；在校验前补齐声明但缺省的 volatile
            // 引用，并让 PathsFor 对非法 volatile 布局同样 fail-fast。
            VolatileConfig.Materialize(materialized, VolatileConfig.PathsFor(configType));

            var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
            if (!ConfigValidation.Validate(materialized, results))
            {
                throw new System.ComponentModel.DataAnnotations.ValidationException(
                    string.Join("; ", results.Select(result => result.ErrorMessage)));
            }
        }
        else if (config is not null)
        {
            throw new ArgumentException($"Plugin '{name}' takes no config.", nameof(config));
        }

        return new CatalogPluginCandidate(factory(materialized), package);
    }

    /// <summary>
    /// 未知 name 诊断的分组渲染：builtin 名归 <c>(builtin)</c> 一组，external 名按
    /// <c>packageId@version</c> 分组，组内与组间均 ordinal 排序，结果稳定可断言。
    /// </summary>
    internal string DescribeKnownPlugins()
    {
        List<(string Name, PluginCatalogSource Source)> snapshot;
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return "(none registered)";
            }

            snapshot = _entries
                .Select(entry => (entry.Key, entry.Value.Source))
                .ToList();
        }

        var groups = snapshot
            .GroupBy(entry => entry.Source.ToString(), StringComparer.Ordinal)
            .OrderBy(group => group.Key == "(builtin)" ? 0 : 1)
            .ThenBy(group => group.Key, StringComparer.Ordinal);

        return string.Join(
            "; ",
            groups.Select(group =>
                $"{group.Key}: " +
                string.Join(", ", group.Select(entry => entry.Name).Order(StringComparer.Ordinal))));
    }
}

/// <summary>一次 catalog 创建事务返回的插件与不可变包来源；未声明来源的 loose entry 为 null。</summary>
/// <param name="Plugin">本次创建的插件实例。</param>
/// <param name="Package">本次解析时捕获的 package identity。</param>
public sealed record CatalogPluginCandidate(IPlugin Plugin, PluginPackageIdentity? Package);
