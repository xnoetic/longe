using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.PluginPackages;

/// <summary>一套主题模式的配色（与 web registry.json 的 light/dark 投影同形）。</summary>
/// <param name="Seeds">种子角色 → <c>#RRGGBB</c> 不透明色值（必填非空）。</param>
/// <param name="Code">语法高亮配色（必填非空；web token 映射逐角色取值）。</param>
/// <param name="Terminal">终端配色（必填非空；web token 映射逐角色取值）。</param>
/// <param name="Logo">可选 logo 配色键值。</param>
/// <param name="Seal">可选 seal 配色键值。</param>
public sealed record PluginThemeMode(
    IReadOnlyDictionary<string, string> Seeds,
    IReadOnlyDictionary<string, string> Code,
    IReadOnlyDictionary<string, string> Terminal,
    IReadOnlyDictionary<string, string>? Logo = null,
    IReadOnlyDictionary<string, string>? Seal = null);

/// <summary>主题 favicon 资产引用（包内相对路径）。</summary>
/// <param name="Light">浅色外观的 favicon。</param>
/// <param name="Dark">深色外观的 favicon。</param>
public sealed record PluginThemeFavicon(string Light, string Dark);

/// <summary>
/// 一次成功的静态主题读取：包贡献的单个主题（#685）。只含值数据与安装目录
/// 文本路径——不持 ALC 对象、不持 scope，进程级目录快照可安全共享。
/// </summary>
public sealed record PluginThemeContribution
{
    /// <summary>贡献包 id。</summary>
    public required string PackageId { get; init; }

    /// <summary>包版本。</summary>
    public required string PackageVersion { get; init; }

    /// <summary>主题 id（与 theme.json 内 id 一致）。</summary>
    public required string ThemeId { get; init; }

    /// <summary>包安装目录（资产路由的解析根）。</summary>
    public required string InstallDir { get; init; }

    /// <summary>显示名（双语可选）。</summary>
    public IReadOnlyDictionary<string, string>? Name { get; init; }

    /// <summary>一行简介（双语可选）。</summary>
    public IReadOnlyDictionary<string, string>? Tagline { get; init; }

    /// <summary>浅色模式配色。</summary>
    public required PluginThemeMode Light { get; init; }

    /// <summary>深色模式配色。</summary>
    public required PluginThemeMode Dark { get; init; }

    /// <summary>可选 favicon 资产（相对 InstallDir 的 POSIX 路径）。</summary>
    public PluginThemeFavicon? Favicon { get; init; }

    /// <summary>可选 styled 覆盖样式（相对 InstallDir 的 POSIX 路径）。</summary>
    public string? Stylesheet { get; init; }
}

/// <summary>
/// scope-bound 第三方主题的静态目录（#685）：bootstrap 在插件 apply 之前逐包读取
/// manifest 的 <c>themes</c> 声明与 theme.json，digest 冻结核验后并入进程级快照。
/// 目录不含任何插件执行——只有 JSON 与 sha256；读取失败/损坏/冲突一律
/// <see cref="PackageAdmissionException"/>，调用方按既有装载隔离语义处置。
/// </summary>
public static class PluginThemeCatalog
{
    /// <summary>theme.json 读取上限（64 KiB 足以容纳全量种子配色）。</summary>
    private const int ThemeFileMaxBytes = 64 * 1024;

    private static readonly object Gate = new();

    /// <summary>当前已启用包贡献的主题目录（不可变快照整体替换；无贡献时为空）。</summary>
    public static PluginThemeCatalogSnapshot Current { get; private set; }
        = PluginThemeCatalogSnapshot.Empty;

    /// <summary>整体替换目录快照（bootstrap/事务提交点调用）。</summary>
    /// <param name="contributions">本轮成功装载包的主题贡献全集。</param>
    /// <exception cref="PackageAdmissionException">跨包主题 id 冲突，fail closed。</exception>
    public static void Set(IReadOnlyList<PluginThemeContribution> contributions)
    {
        ArgumentNullException.ThrowIfNull(contributions);
        // 包间冲突在快照替换点 fail closed：同一主题 id 不得被两个包同时贡献。
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var contribution in contributions)
        {
            if (seen.TryGetValue(contribution.ThemeId, out var claimed))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"theme id '{contribution.ThemeId}' is contributed by both '{claimed}' and '{contribution.PackageId}'",
                    contribution.PackageId);
            }

            seen[contribution.ThemeId] = contribution.PackageId;
        }

        lock (Gate)
        {
            Current = new PluginThemeCatalogSnapshot([.. contributions]);
        }
    }

    /// <summary>清空目录（卸载/回滚/进程回收点）。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Current = PluginThemeCatalogSnapshot.Empty;
        }
    }

    /// <summary>读取单个已装包的主题贡献；无声明返回空。</summary>
    /// <param name="installDir">包安装目录（manifest 所在）。</param>
    /// <param name="manifest">已解析的包清单。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>本包贡献的主题列表（顺序同 manifest 声明）。</returns>
    /// <exception cref="PackageAdmissionException">
    /// 文件缺失/超限、digest 不符、JSON 损坏、id 不一致、配色/路径非法——全部 fail closed。
    /// </exception>
    public static async ValueTask<IReadOnlyList<PluginThemeContribution>> LoadPackageAsync(
        string installDir,
        PluginPackageManifest manifest,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDir);
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Themes.Count == 0)
        {
            return [];
        }

        var contributions = new List<PluginThemeContribution>(manifest.Themes.Count);
        foreach (var declaration in manifest.Themes)
        {
            byte[] bytes;
            try
            {
                bytes = await BoundedPathRead.ReadFileAsync(
                        installDir, declaration.File, ThemeFileMaxBytes, cancellation)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ContentInvalid,
                    $"theme file '{declaration.File}' of package '{manifest.PackageId}' cannot be read: {ex.Message}",
                    manifest.PackageId,
                    ex);
            }

            var actual = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";
            if (!string.Equals(actual, declaration.Digest, StringComparison.Ordinal))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ContentInvalid,
                    $"theme file '{declaration.File}' of package '{manifest.PackageId}' digest mismatch (declared {declaration.Digest}, actual {actual})",
                    manifest.PackageId);
            }

            PluginThemeFileWire file;
            try
            {
                file = JsonSerializer.Deserialize(
                           bytes, PluginThemeCatalogJsonContext.Default.PluginThemeFileWire)
                       ?? throw new InvalidDataException("theme file is empty");
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidDataException)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ContentInvalid,
                    $"theme file '{declaration.File}' of package '{manifest.PackageId}' is not a valid theme document: {ex.Message}",
                    manifest.PackageId,
                    ex);
            }

            contributions.Add(Materialize(manifest, installDir, declaration, file));
        }

        return contributions;
    }

    private static PluginThemeContribution Materialize(
        PluginPackageManifest manifest,
        string installDir,
        PluginThemeDeclaration declaration,
        PluginThemeFileWire file)
    {
        var id = file.Id ?? declaration.Id;
        if (!string.Equals(id, declaration.Id, StringComparison.Ordinal))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"theme file '{declaration.File}' declares id '{id}' but manifest declares '{declaration.Id}'",
                manifest.PackageId);
        }

        var light = MaterializeMode(file.Light, "light", manifest.PackageId);
        var dark = MaterializeMode(file.Dark, "dark", manifest.PackageId);

        PluginThemeFavicon? favicon = null;
        if (file.Favicon is { } faviconWire)
        {
            var lightPath = RequireAssetPath(faviconWire.Light, "favicon.light", manifest.PackageId);
            var darkPath = RequireAssetPath(faviconWire.Dark, "favicon.dark", manifest.PackageId);
            RequireAssetExists(installDir, lightPath, "favicon.light", manifest.PackageId);
            RequireAssetExists(installDir, darkPath, "favicon.dark", manifest.PackageId);
            favicon = new PluginThemeFavicon(lightPath, darkPath);
        }

        string? stylesheet = null;
        if (file.Stylesheet is { } stylesheetPath)
        {
            stylesheet = RequireAssetPath(stylesheetPath, "stylesheet", manifest.PackageId);
            RequireAssetExists(installDir, stylesheet, "stylesheet", manifest.PackageId);
        }

        return new PluginThemeContribution
        {
            PackageId = manifest.PackageId,
            PackageVersion = manifest.Version.ToString(),
            ThemeId = id,
            InstallDir = Path.GetFullPath(installDir),
            Name = file.Name?.Count > 0 ? new Dictionary<string, string>(file.Name, StringComparer.Ordinal) : null,
            Tagline = file.Tagline?.Count > 0 ? new Dictionary<string, string>(file.Tagline, StringComparer.Ordinal) : null,
            Light = light,
            Dark = dark,
            Favicon = favicon,
            Stylesheet = stylesheet,
        };
    }

    private static PluginThemeMode MaterializeMode(
        PluginThemeModeWire? wire, string mode, string packageId)
    {
        var seeds = RequireColorMap(wire?.Seeds, $"{mode}.seeds", packageId);
        var code = RequireColorMap(wire?.Code, $"{mode}.code", packageId);
        var terminal = RequireColorMap(wire?.Terminal, $"{mode}.terminal", packageId);
        if (wire?.Logo is { } logo)
        {
            foreach (var (key, value) in logo) RequireColor(key, value, $"{mode}.logo", packageId);
        }

        if (wire?.Seal is { } seal)
        {
            foreach (var (key, value) in seal) RequireColor(key, value, $"{mode}.seal", packageId);
        }

        return new PluginThemeMode(
            seeds, code, terminal,
            wire?.Logo is { } l ? new Dictionary<string, string>(l, StringComparer.Ordinal) : null,
            wire?.Seal is { } s ? new Dictionary<string, string>(s, StringComparer.Ordinal) : null);
    }

    private static Dictionary<string, string> RequireColorMap(
        Dictionary<string, string>? map, string scope, string packageId)
    {
        if (map is not { Count: > 0 })
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"theme mode '{scope}' requires a non-empty color map",
                packageId);
        }

        foreach (var (key, value) in map)
        {
            RequireColor(key, value, scope, packageId);
        }

        return new Dictionary<string, string>(map, StringComparer.Ordinal);
    }

    /// <summary>种子/标记配色一律 #RRGGBB 不透明（与内嵌 registry 同一规则）。</summary>
    private static void RequireColor(string key, string value, string scope, string packageId)
    {
        if (string.IsNullOrWhiteSpace(key)
            || value is not { Length: 7 } || value[0] != '#'
            || !value[1..].All(static c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F' or >= 'a' and <= 'f'))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"theme color '{scope}.{key}' = '{value}' must be an opaque #RRGGBB value",
                packageId);
        }
    }

    private static string RequireAssetPath(string? path, string field, string packageId)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.StartsWith('/')
            || path.Contains('\\')
            || path.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"theme asset '{field}' path '{path}' must be a relative POSIX path with '/' separators and no '.'/'..'",
                packageId);
        }

        return path;
    }

    private static void RequireAssetExists(string installDir, string path, string field, string packageId)
    {
        try
        {
            OwnerOnlyPath.ValidateFileIfExists(Path.Combine(installDir, path.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"theme asset '{field}' at '{path}' of package '{packageId}' is not a readable regular file: {ex.Message}",
                packageId,
                ex);
        }

        if (!File.Exists(Path.Combine(installDir, path.Replace('/', Path.DirectorySeparatorChar))))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"theme asset '{field}' at '{path}' of package '{packageId}' does not exist",
                packageId);
        }
    }
}

/// <summary>目录的不可变快照（按主题 id 索引）。</summary>
public sealed record PluginThemeCatalogSnapshot
{
    /// <summary>空快照。</summary>
    public static readonly PluginThemeCatalogSnapshot Empty = new([]);

    /// <summary>全部贡献（按包内声明顺序）。</summary>
    public IReadOnlyList<PluginThemeContribution> Contributions { get; }

    private readonly Dictionary<string, PluginThemeContribution> _byTheme;

    internal PluginThemeCatalogSnapshot(IReadOnlyList<PluginThemeContribution> contributions)
    {
        Contributions = contributions;
        _byTheme = contributions.ToDictionary(c => c.ThemeId, StringComparer.Ordinal);
    }

    /// <summary>主题 id 是否由某个已启用包贡献。</summary>
    public bool Contains(string themeId) => _byTheme.ContainsKey(themeId);

    /// <summary>取贡献；未命中抛 <see cref="KeyNotFoundException"/>。</summary>
    public PluginThemeContribution Get(string themeId) => _byTheme[themeId];

    /// <summary>尝试取贡献。</summary>
    public bool TryGet(string themeId, out PluginThemeContribution contribution)
        => _byTheme.TryGetValue(themeId, out contribution!);
}

// ── theme.json strict 线格式 ──────────────────────────────────────────────

internal sealed record PluginThemeFileWire
{
    public string? Id { get; init; }
    public Dictionary<string, string>? Name { get; init; }
    public Dictionary<string, string>? Tagline { get; init; }
    public PluginThemeModeWire? Light { get; init; }
    public PluginThemeModeWire? Dark { get; init; }
    public PluginThemeFaviconWire? Favicon { get; init; }
    public string? Stylesheet { get; init; }
}

internal sealed record PluginThemeModeWire
{
    public Dictionary<string, string>? Seeds { get; init; }
    public Dictionary<string, string>? Code { get; init; }
    public Dictionary<string, string>? Terminal { get; init; }
    public Dictionary<string, string>? Logo { get; init; }
    public Dictionary<string, string>? Seal { get; init; }
}

internal sealed record PluginThemeFaviconWire
{
    public string? Light { get; init; }
    public string? Dark { get; init; }
}

/// <summary>theme.json 反序列化上下文（strict、camelCase、未知字段拒绝）。</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PluginThemeFileWire))]
internal sealed partial class PluginThemeCatalogJsonContext : JsonSerializerContext;
