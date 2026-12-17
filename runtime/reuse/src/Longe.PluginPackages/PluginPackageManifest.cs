using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.PluginPackages;

/// <summary>
/// <c>longe-plugin.json</c> 清单 v1（strict schema）的强类型模型：packageId 反向域名、SemVer 版本、
/// kind、包内相对 entry、两侧 ABI 范围、catalog（≥1）、可选 replaces 与冻结 digest 声明。
/// 由 <see cref="PackageAdmission.ParseManifest"/> 校验后构造，构造守卫保证所有不变量成立。
/// </summary>
public sealed record PluginPackageManifest
{
    /// <summary>构造并校验一个清单模型。</summary>
    /// <param name="packageId">反向域名包 id（≥2 段、全小写、段内 [a-z0-9] 与内部 '-'）。</param>
    /// <param name="version">SemVer 2.0 版本。</param>
    /// <param name="kind">包类型；本里程碑唯一合法值 <c>assembly</c>。</param>
    /// <param name="entry">包内相对 entry 路径（POSIX '/' 分隔，无 <c>..</c>、非绝对）。</param>
    /// <param name="abi">两侧 ABI 范围。</param>
    /// <param name="catalog">catalog 项（≥1，每项 name 以 <c>packageId + "."</c> 前缀）。</param>
    /// <param name="replaces">被替换的内置 catalog name 与替换插件（可空）。</param>
    /// <param name="digest">可选冻结 digest 声明。</param>
    /// <param name="bundle">可选 bundle 声明（纯组合包可不带 DLL/catalog）。</param>
    /// <param name="displayName">可选显示名（市场展示）。</param>
    /// <param name="description">可选描述（市场展示）。</param>
    /// <param name="category">可选分类（市场展示）。</param>
    /// <param name="icon">可选包内相对图标路径（SVG/PNG/JPEG/WebP ≤256 KiB）。</param>
    /// <param name="capabilities">可选能力声明（v0.24 #462：构建者按提案填写，<c>name</c>、
    /// <c>prefix:value</c> 或规范 http 源 <c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c>（#1100）形态；
    /// 语义核对由演化侧能力扫描器完成）。</param>
    /// <param name="themes">可选静态主题声明（#685：包贡献的 scope-bound 主题，
    /// catalog 在插件 apply 之前经声明的 file/digest 读取与核验，不执行插件代码）。</param>
    /// <param name="requires">包级必需依赖，缺席时为空。</param>
    /// <param name="enhances">包级可选增强依赖，缺席时为空。</param>
    /// <param name="blueprintTemplates">可选静态远征蓝图模板声明（#1272：纯数据模板，
    /// 经声明的 file/sha256 读取与封闭 schema 核验，不执行插件代码）。</param>
    /// <param name="sensorPresets">可选静态远征数据源预设声明（#1272：纯数据只读预设，
    /// 经声明的 file/sha256 读取与无凭据核验，不执行插件代码）。</param>
    public PluginPackageManifest(
        string packageId,
        SemVer version,
        string kind,
        string entry,
        PluginAbiRange abi,
        IReadOnlyList<PluginCatalogEntry> catalog,
        IReadOnlyList<PluginReplacement>? replaces = null,
        string? digest = null,
        PluginBundleDeclaration? bundle = null,
        string? displayName = null,
        string? description = null,
        string? category = null,
        string? icon = null,
        IReadOnlyList<string>? capabilities = null,
        IReadOnlyList<PluginThemeDeclaration>? themes = null,
        IReadOnlyList<PluginPackageDependency>? requires = null,
        IReadOnlyList<PluginPackageDependency>? enhances = null,
        IReadOnlyList<PluginBlueprintTemplateDeclaration>? blueprintTemplates = null,
        IReadOnlyList<PluginSensorPresetDeclaration>? sensorPresets = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(abi);
        ArgumentNullException.ThrowIfNull(catalog);

        Themes = themes is { Count: > 0 } ? [.. themes] : [];
        BlueprintTemplates = blueprintTemplates is { Count: > 0 } ? [.. blueprintTemplates] : [];
        SensorPresets = sensorPresets is { Count: > 0 } ? [.. sensorPresets] : [];

        // assembly 包：entry 必填 DLL、catalog ≥1；bundle 包：entry/catalog 可空
        //（patch 是唯一提供物，catalog 缺席即无插件注册项）。
        var isBundle = string.Equals(kind, "bundle", StringComparison.Ordinal);
        if (!isBundle)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entry);
            if (catalog.Count == 0)
            {
                throw new ArgumentException("manifest catalog must contain at least one entry", nameof(catalog));
            }
        }

        if (replaces is not null && replaces.Any(item => string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.With)))
        {
            throw new ArgumentException("manifest replaces entries cannot be blank", nameof(replaces));
        }

        PackageId = packageId;
        Version = version;
        Kind = kind;
        Entry = entry;
        Abi = abi;
        Catalog = catalog;
        Replaces = replaces ?? [];
        Digest = digest;
        Bundle = bundle;
        DisplayName = displayName;
        Description = description;
        Category = category;
        Icon = icon;
        Capabilities = capabilities ?? [];
        Requires = requires ?? [];
        Enhances = enhances ?? [];
    }

    /// <summary>反向域名包 id。</summary>
    public string PackageId { get; }

    /// <summary>SemVer 版本。</summary>
    public SemVer Version { get; }

    /// <summary>包类型（<c>assembly</c>）。</summary>
    public string Kind { get; }

    /// <summary>包内相对 entry 路径。</summary>
    public string Entry { get; }

    /// <summary>两侧 ABI 范围。</summary>
    public PluginAbiRange Abi { get; }

    /// <summary>catalog 项。</summary>
    public IReadOnlyList<PluginCatalogEntry> Catalog { get; }

    /// <summary>原位替换（被替换的内置 catalog name 与替换插件）。</summary>
    public IReadOnlyList<PluginReplacement> Replaces { get; }

    /// <summary>可选冻结 digest 声明。</summary>
    public string? Digest { get; }

    /// <summary>可选 bundle 声明（v0.20）：本包是否携带组合 bundle patch 资源。</summary>
    public PluginBundleDeclaration? Bundle { get; }

    /// <summary>可选显示名（市场展示）。</summary>
    public string? DisplayName { get; }

    /// <summary>可选描述（市场展示）。</summary>
    public string? Description { get; }

    /// <summary>可选分类（市场展示）。</summary>
    public string? Category { get; }

    /// <summary>可选包内相对图标路径（v0.22 #352：清单目录内 SVG/PNG/JPEG/WebP ≤256 KiB）。</summary>
    public string? Icon { get; }

    /// <summary>可选能力声明（v0.24 #462）。</summary>
    public IReadOnlyList<string> Capabilities { get; }

    /// <summary>可选静态主题声明（#685；空列表表示无主题贡献）。</summary>
    public IReadOnlyList<PluginThemeDeclaration> Themes { get; }

    /// <summary>可选静态远征蓝图模板声明（#1272；空列表表示无模板贡献）。</summary>
    public IReadOnlyList<PluginBlueprintTemplateDeclaration> BlueprintTemplates { get; }

    /// <summary>可选静态远征数据源预设声明（#1272；空列表表示无预设贡献）。</summary>
    public IReadOnlyList<PluginSensorPresetDeclaration> SensorPresets { get; }

    /// <summary>包级必需依赖。</summary>
    public IReadOnlyList<PluginPackageDependency> Requires { get; }

    /// <summary>包级可选增强依赖。</summary>
    public IReadOnlyList<PluginPackageDependency> Enhances { get; }
}

/// <summary>
/// bundle 声明（v0.20 #307）：把 <c>BundleName</c>（wire 名，npm-style，如
/// <c>@longe/experimental-agent-team-profile</c>）与 CLR/反向域名
/// <see cref="PluginPackageManifest.PackageId"/> 分开；<c>patches</c> 列出包内相对
/// 组合 patch 资源路径（纯组合包可不带 DLL/catalog）。
/// </summary>
/// <param name="Name">bundle wire 名（npm-style <c>@scope/name</c>）。</param>
/// <param name="Description">可选描述。</param>
/// <param name="Patches">包内相对组合 patch 资源路径（≥1，POSIX '/' 分隔）。</param>
/// <param name="Optional">是否为随附 optional bundle（默认模板不选中）。</param>
public sealed record PluginBundleDeclaration
{
    /// <summary>构造并校验 bundle 声明。</summary>
    /// <param name="name">bundle wire 名（npm-style <c>@scope/name</c>）。</param>
    /// <param name="description">可选描述。</param>
    /// <param name="patches">包内相对组合 patch 资源路径（≥1，POSIX '/' 分隔）。</param>
    /// <param name="optional">是否为随附 optional bundle（默认模板不选中）。</param>
    public PluginBundleDeclaration(
        string name,
        string? description,
        IReadOnlyList<string> patches,
        bool optional)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(patches);
        if (patches.Count == 0)
        {
            throw new ArgumentException("bundle declaration must list at least one patch", nameof(patches));
        }

        Name = name;
        Description = description;
        Patches = patches;
        Optional = optional;
    }

    /// <summary>bundle wire 名。</summary>
    public string Name { get; }

    /// <summary>可选描述。</summary>
    public string? Description { get; }

    /// <summary>包内相对组合 patch 资源路径。</summary>
    public IReadOnlyList<string> Patches { get; }

    /// <summary>是否为随附 optional bundle。</summary>
    public bool Optional { get; }
}

/// <summary>catalog 项：贡献给宿主 PluginCatalog 的一个具名插件行。</summary>
public sealed record PluginCatalogEntry
{
    /// <summary>构造 catalog 项。</summary>
    /// <param name="name">插件 name（必须以 <c>packageId + "."</c> 前缀，字符集受限）。</param>
    /// <param name="type">可选：entry 程序集中的 public IPlugin 实现类名（含命名空间）。</param>
    /// <param name="configType">可选：无参构造 config 类名。</param>
    /// <param name="configSchema">可选：文档用途的 JSON object schema。</param>
    /// <param name="description">可选描述。</param>
    /// <param name="icon">可选包内图标路径。</param>
    /// <param name="locale">可选包内 locale 目录。</param>
    /// <param name="autoMount">是否自动挂根组合；false 仅注册 catalog，由显式组合选择作用域。</param>
    public PluginCatalogEntry(
        string name,
        string? type,
        string? configType,
        JsonElement? configSchema,
        string? description,
        string? icon = null,
        string? locale = null,
        bool autoMount = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (type is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(type);
        }

        if (configType is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(configType);
        }

        if (icon is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(icon);
        }

        if (locale is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        }

        Name = name;
        Type = type;
        ConfigType = configType;
        ConfigSchema = configSchema;
        Description = description;
        Icon = icon;
        Locale = locale;
        AutoMount = autoMount;
    }

    /// <summary>插件 name。</summary>
    public string Name { get; }

    /// <summary>可选实现类名。</summary>
    public string? Type { get; }

    /// <summary>可选 config 类名。</summary>
    public string? ConfigType { get; }

    /// <summary>可选文档 schema。</summary>
    public JsonElement? ConfigSchema { get; }

    /// <summary>可选描述。</summary>
    public string? Description { get; }

    /// <summary>可选：per-catalog 图标相对路径。</summary>
    public string? Icon { get; }

    /// <summary>可选：per-catalog locale 目录相对路径。</summary>
    public string? Locale { get; }

    /// <summary>安装只贡献 catalog 时为 false；显式组合仍可挂载该插件。</summary>
    public bool AutoMount { get; }
}

/// <summary>清单 <c>abi</c>：Cordis 与 Longe 两侧的宿主契约版本范围（均必需）。</summary>
public sealed record PluginAbiRange
{
    /// <summary>构造 ABI 范围。</summary>
    /// <param name="cordis">Cordis 契约版本范围。</param>
    /// <param name="longe">Longe 契约版本范围。</param>
    public PluginAbiRange(SemVerRange cordis, SemVerRange longe)
    {
        ArgumentNullException.ThrowIfNull(cordis);
        ArgumentNullException.ThrowIfNull(longe);
        Cordis = cordis;
        Longe = longe;
    }

    /// <summary>Cordis 契约版本范围。</summary>
    public SemVerRange Cordis { get; }

    /// <summary>Longe 契约版本范围。</summary>
    public SemVerRange Longe { get; }
}

/// <summary>清单 <c>abi</c> 段的 strict 线格式（两键均必需）。</summary>
internal sealed record ManifestAbiWire
{
    /// <summary>Cordis 契约版本范围文本。</summary>
    public string? Cordis { get; init; }

    /// <summary>Longe 契约版本范围文本。</summary>
    public string? Longe { get; init; }
}

/// <summary>清单 catalog 项的 strict 线格式。</summary>
internal sealed record ManifestCatalogWire
{
    /// <summary>缺省保持自动挂载；显式 false 用于 preset-only 或 bundle-owned 插件。</summary>
    public JsonElement AutoMount { get; init; }

    /// <summary>插件 name。</summary>
    public string? Name { get; init; }

    /// <summary>可选实现类名。</summary>
    public string? Type { get; init; }

    /// <summary>可选 config 类名。</summary>
    public string? ConfigType { get; init; }

    /// <summary>可选文档 schema。</summary>
    public JsonElement? ConfigSchema { get; init; }

    /// <summary>可选描述。</summary>
    public string? Description { get; init; }

    /// <summary>可选：per-catalog 图标（包内相对路径，形状与包级 icon 同口径）。</summary>
    public string? Icon { get; init; }

    /// <summary>可选：per-catalog locale 目录（包内相对路径，形状与包级 locale/ 同口径）。</summary>
    public string? Locale { get; init; }
}

/// <summary>清单顶层 strict 线格式；未知字段拒绝，缺字段在准入校验时暴露。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PluginPackageManifestWire
{
    /// <summary>反向域名包 id。</summary>
    public string? PackageId { get; init; }

    /// <summary>SemVer 版本文本。</summary>
    public string? Version { get; init; }

    /// <summary>包类型。</summary>
    public string? Kind { get; init; }

    /// <summary>包内相对 entry 路径。</summary>
    public string? Entry { get; init; }

    /// <summary>两侧 ABI 范围。</summary>
    public ManifestAbiWire? Abi { get; init; }

    /// <summary>catalog 项。</summary>
    public IReadOnlyList<ManifestCatalogWire>? Catalog { get; init; }

    /// <summary>被替换的内建 catalog name 与替换插件声明（字符串或 { name, with } 对象）。</summary>
    public IReadOnlyList<System.Text.Json.JsonElement>? Replaces { get; init; }

    /// <summary>可选冻结 digest 声明。</summary>
    public string? Digest { get; init; }

    /// <summary>可选 bundle 声明。</summary>
    public ManifestBundleWire? Bundle { get; init; }

    /// <summary>可选显示名。</summary>
    public string? DisplayName { get; init; }

    /// <summary>可选描述。</summary>
    public string? Description { get; init; }

    /// <summary>可选分类。</summary>
    public string? Category { get; init; }

    /// <summary>可选包内相对图标路径。</summary>
    public string? Icon { get; init; }

    /// <summary>可选能力声明（v0.24 #462）。</summary>
    public IReadOnlyList<string>? Capabilities { get; init; }

    /// <summary>包级必需依赖。</summary>
    public IReadOnlyList<ManifestDependencyWire>? Requires { get; init; }

    /// <summary>包级可选增强依赖。</summary>
    public IReadOnlyList<ManifestDependencyWire>? Enhances { get; init; }

    /// <summary>可选静态主题声明（#685）。</summary>
    public IReadOnlyList<ManifestThemeWire>? Themes { get; init; }

    /// <summary>可选静态远征蓝图模板声明（#1272）。</summary>
    public IReadOnlyList<ManifestBlueprintTemplateWire>? BlueprintTemplates { get; init; }

    /// <summary>可选静态远征数据源预设声明（#1272）。</summary>
    public IReadOnlyList<ManifestSensorPresetWire>? SensorPresets { get; init; }
}

/// <summary>清单 themes 项的 strict 线格式。</summary>
internal sealed record ManifestThemeWire
{
    /// <summary>主题 id（与 theme.json 内 id 一致）。</summary>
    public string? Id { get; init; }

    /// <summary>包内相对 theme.json 路径。</summary>
    public string? File { get; init; }

    /// <summary>theme.json 的 sha256 digest（<c>sha256:&lt;hex&gt;</c>）。</summary>
    public string? Digest { get; init; }
}

/// <summary>清单 blueprintTemplates 项的 strict 线格式（#1272）。</summary>
internal sealed record ManifestBlueprintTemplateWire
{
    /// <summary>包内相对模板 JSON 路径。</summary>
    public string? File { get; init; }

    /// <summary>模板 JSON 的 sha256 摘要（<c>sha256:&lt;64-hex&gt;</c> 或裸 64 位小写 hex）。</summary>
    public string? Sha256 { get; init; }

    /// <summary>模板 id（须以 <c>packageId + "."</c> 前缀）。</summary>
    public string? Id { get; init; }

    /// <summary>蓝图类型（<c>building</c>、<c>pet</c> 或 <c>crop</c>）。</summary>
    public string? Kind { get; init; }
}

/// <summary>清单 sensorPresets 项的 strict 线格式（#1272）。</summary>
internal sealed record ManifestSensorPresetWire
{
    /// <summary>包内相对预设 JSON 路径。</summary>
    public string? File { get; init; }

    /// <summary>预设 JSON 的 sha256 摘要（<c>sha256:&lt;64-hex&gt;</c> 或裸 64 位小写 hex）。</summary>
    public string? Sha256 { get; init; }

    /// <summary>预设 id（须以 <c>packageId + "."</c> 前缀）。</summary>
    public string? Id { get; init; }
}

/// <summary>清单依赖项的 strict 线格式。</summary>
internal sealed record ManifestDependencyWire
{
    /// <summary>被依赖的包 id。</summary>
    public string? PackageId { get; init; }

    /// <summary>可选 SemVer 范围。</summary>
    public string? VersionRange { get; init; }

    /// <summary>可选增强说明。</summary>
    public string? Note { get; init; }
}

/// <summary>一项包级依赖。</summary>
/// <param name="PackageId">被依赖的反向域名包 id。</param>
/// <param name="VersionRange">SemVer 范围，缺席表示任意已装版本。</param>
/// <param name="Note">安装后增加的可选能力说明。</param>
public sealed record PluginPackageDependency(string PackageId, string? VersionRange = null, string? Note = null);

/// <summary>清单 bundle 声明的 strict 线格式。</summary>
internal sealed record ManifestBundleWire
{
    /// <summary>bundle wire 名。</summary>
    public string? Name { get; init; }

    /// <summary>可选描述。</summary>
    public string? Description { get; init; }

    /// <summary>包内相对组合 patch 资源路径。</summary>
    public IReadOnlyList<string>? Patches { get; init; }

    /// <summary>是否为随附 optional bundle。</summary>
    public bool Optional { get; init; }
}

/// <summary>一条静态主题声明：theme.json 的相对路径与其 sha256 冻结摘要（#685）。</summary>
/// <param name="Id">主题 id（<c>^[a-z][a-z0-9-]{0,63}$</c>，须与 theme.json 内 id 一致）。</param>
/// <param name="File">包内 POSIX 相对路径（无 <c>..</c>、非绝对、<c>.json</c> 结尾）。</param>
/// <param name="Digest">theme.json 的 <c>sha256:&lt;64-hex&gt;</c> 摘要。</param>
public sealed record PluginThemeDeclaration(string Id, string File, string Digest);

/// <summary>一条静态远征蓝图模板声明：模板 JSON 的相对路径、摘要、id 与类型（#1272）。</summary>
/// <param name="Id">模板反向域名 id（小写，须以 <c>packageId + "."</c> 前缀）。</param>
/// <param name="Kind">蓝图对象类别（<c>building</c>、<c>pet</c> 或 <c>crop</c>）。</param>
/// <param name="File">包内 POSIX 相对路径（无 <c>..</c>、非绝对）。</param>
/// <param name="Sha256">模板 JSON 的规范化小写 <c>sha256:&lt;64-hex&gt;</c> 摘要。</param>
public sealed record PluginBlueprintTemplateDeclaration(string Id, string Kind, string File, string Sha256);

/// <summary>一条静态远征数据源预设声明：预设 JSON 的相对路径、摘要与 id（#1272）。</summary>
/// <param name="Id">预设反向域名 id（小写，须以 <c>packageId + "."</c> 前缀）。</param>
/// <param name="File">包内 POSIX 相对路径（无 <c>..</c>、非绝对）。</param>
/// <param name="Sha256">预设 JSON 的规范化小写 <c>sha256:&lt;64-hex&gt;</c> 摘要。</param>
public sealed record PluginSensorPresetDeclaration(string Id, string File, string Sha256);

/// <summary>一项原位替换：把组合中名字为 <paramref name="Name"/> 的内置行换成本包的 <paramref name="With"/> 插件。</summary>
/// <param name="Name">被替换的内置 catalog name。</param>
/// <param name="With">本包 catalog 中的替换插件 name。</param>
public sealed record PluginReplacement(string Name, string With);

/// <summary>plugin-package-v1 清单反序列化的 System.Text.Json source-gen 上下文（strict、camelCase）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PluginPackageManifestWire))]
internal sealed partial class PluginPackagesJsonContext : JsonSerializerContext;
