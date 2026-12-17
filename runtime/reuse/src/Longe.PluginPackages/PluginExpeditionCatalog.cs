using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.PluginPackages;

/// <summary>
/// 一次成功的静态远征蓝图模板读取：包贡献的单个 <c>longe.expedition.blueprint/v1</c> 模板（#1272）。
/// 只含纯数据与已核验通过的摘要——不持 ALC、不持 scope，进程级目录快照可安全共享。
/// </summary>
/// <param name="PackageId">贡献包 id。</param>
/// <param name="PackageVersion">包版本。</param>
/// <param name="TemplateId">模板反向域名 id（与清单及模板 JSON 内 <c>id</c> 一致）。</param>
/// <param name="Kind">蓝图对象类别（<c>building</c>、<c>pet</c> 或 <c>crop</c>）。</param>
/// <param name="Sha256">已核验通过的小写 <c>sha256:&lt;64-hex&gt;</c> 摘要。</param>
/// <param name="File">包内相对 POSIX 路径。</param>
/// <param name="RawJson">已通过封闭 schema 与安全校验的模板 JSON 原文。</param>
public sealed record PluginBlueprintTemplateContribution(
    string PackageId,
    string PackageVersion,
    string TemplateId,
    string Kind,
    string Sha256,
    string File,
    string RawJson);

/// <summary>
/// 一次成功的静态远征数据源预设读取：包贡献的单个只读无凭据哨兵预设（#1272）。
/// 只含纯数据与已核验通过的摘要——不持 ALC、不持 scope，进程级目录快照可安全共享。
/// </summary>
/// <param name="PackageId">贡献包 id。</param>
/// <param name="PackageVersion">包版本。</param>
/// <param name="PresetId">预设反向域名 id（与清单及可选预设 JSON 内 <c>id</c> 一致）。</param>
/// <param name="Sha256">已核验通过的小写 <c>sha256:&lt;64-hex&gt;</c> 摘要。</param>
/// <param name="File">包内相对 POSIX 路径。</param>
/// <param name="RawJson">已通过只读与无凭据校验的预设 JSON 原文。</param>
public sealed record PluginSensorPresetContribution(
    string PackageId,
    string PackageVersion,
    string PresetId,
    string Sha256,
    string File,
    string RawJson);

/// <summary>静态远征扩展目录的不可变快照（按模板 id 与预设 id 索引）。</summary>
public sealed record PluginExpeditionCatalogSnapshot
{
    /// <summary>空快照。</summary>
    public static readonly PluginExpeditionCatalogSnapshot Empty = new([], []);

    private readonly Dictionary<string, PluginBlueprintTemplateContribution> _templatesById;
    private readonly Dictionary<string, PluginSensorPresetContribution> _presetsById;

    /// <summary>构造包含蓝图模板与数据源预设的不可变目录快照。</summary>
    /// <param name="blueprintTemplates">全部蓝图模板贡献。</param>
    /// <param name="sensorPresets">全部数据源预设贡献。</param>
    public PluginExpeditionCatalogSnapshot(
        IReadOnlyList<PluginBlueprintTemplateContribution> blueprintTemplates,
        IReadOnlyList<PluginSensorPresetContribution> sensorPresets)
    {
        ArgumentNullException.ThrowIfNull(blueprintTemplates);
        ArgumentNullException.ThrowIfNull(sensorPresets);
        BlueprintTemplates = [.. blueprintTemplates];
        SensorPresets = [.. sensorPresets];
        _templatesById = BlueprintTemplates.ToDictionary(static t => t.TemplateId, StringComparer.Ordinal);
        _presetsById = SensorPresets.ToDictionary(static p => p.PresetId, StringComparer.Ordinal);
    }

    /// <summary>全部蓝图模板贡献（按包与声明顺序）。</summary>
    public IReadOnlyList<PluginBlueprintTemplateContribution> BlueprintTemplates { get; }

    /// <summary>全部数据源预设贡献（按包与声明顺序）。</summary>
    public IReadOnlyList<PluginSensorPresetContribution> SensorPresets { get; }

    /// <summary>模板 id 是否已由某个已启用包贡献。</summary>
    /// <param name="templateId">模板 id。</param>
    public bool ContainsTemplate(string templateId) => _templatesById.ContainsKey(templateId);

    /// <summary>尝试按模板 id 获取蓝图模板贡献。</summary>
    /// <param name="templateId">模板 id。</param>
    /// <param name="contribution">命中时输出模板贡献。</param>
    public bool TryGetTemplate(
        string templateId,
        [NotNullWhen(true)] out PluginBlueprintTemplateContribution? contribution)
        => _templatesById.TryGetValue(templateId, out contribution);

    /// <summary>预设 id 是否已由某个已启用包贡献。</summary>
    /// <param name="presetId">预设 id。</param>
    public bool ContainsPreset(string presetId) => _presetsById.ContainsKey(presetId);

    /// <summary>尝试按预设 id 获取数据源预设贡献。</summary>
    /// <param name="presetId">预设 id。</param>
    /// <param name="contribution">命中时输出预设贡献。</param>
    public bool TryGetPreset(
        string presetId,
        [NotNullWhen(true)] out PluginSensorPresetContribution? contribution)
        => _presetsById.TryGetValue(presetId, out contribution);
}

/// <summary>
/// 静态远征蓝图模板与只读数据源预设目录（#1272）：准入与 bootstrap 在插件 apply 之前逐包读取
/// manifest 的 <c>blueprintTemplates</c> / <c>sensorPresets</c> 声明，经路径边界、≤256 KiB 有界读、
/// sha256 冻结核验与封闭/无凭据校验后并入进程级不可变快照。目录不含任何代码执行；
/// 读取失败/篡改/非法字段/跨包 id 冲突一律 <see cref="PackageAdmissionException"/> fail closed。
/// </summary>
public static class PluginExpeditionCatalog
{
    /// <summary>单个静态模板或数据源预设文件的读取上限（256 KiB）。</summary>
    internal const int MaxContributionBytes = 256 * 1024;

    private const int MaxBlueprintBytes = 65536;
    private const int MaxParts = 32;
    private const int MaxBlueprintFields = 4;
    private const int MaxSensorFields = 16;
    private const int MaxRules = 16;
    private const int MaxPixelDimension = 48;
    private const int MaxArgs = 64;
    private const int MaxHeaders = 32;
    private const string BlueprintSchemaV1 = "longe.expedition.blueprint/v1";

    private static readonly Regex HeaderNamePattern =
        new("^[!#$%&'*+\\-.^_`|~0-9A-Za-z]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions StrictJsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64,
    };

    private static readonly HashSet<string> AllowedBlueprintKinds = new(StringComparer.Ordinal)
    {
        "building", "pet", "crop",
    };

    private static readonly HashSet<string> ApprovedAnchors = new(StringComparer.Ordinal)
    {
        "yard-side", "camp-edge", "plaza", "north-wall", "south-gate",
    };

    private static readonly HashSet<string> ApprovedParts = new(StringComparer.Ordinal)
    {
        "wall/plaster", "wall/timber", "wall/plank", "wall/stone", "wall/notice", "wall/shelf",
        "floor/wood", "floor/stone", "floor/grass", "floor/dirt", "floor/deck", "floor/water", "floor/stone-path", "floor/rug",
        "roof/shingle-red", "roof/shingle-blue", "roof/shingle-green", "roof/plank",
        "prop/bench", "prop/flag", "prop/sign", "prop/statue", "prop/fountain", "prop/fence", "prop/pumpkin", "prop/scarecrow",
        "prop/bed", "prop/desk", "prop/chair", "prop/stool", "prop/table", "prop/bookshelf", "prop/cabinet", "prop/cauldron", "prop/barrel", "prop/crate",
        "plant/pine", "plant/fruittree", "plant/bush", "plant/flowerbed", "plant/potted",
        "light/lamp", "light/lantern", "light/candle",
    };

    private static readonly HashSet<char> OutlinePaletteChars =
    [
        'K', 'T', 'D', 'W', 'S', 'M', 'R', 'B', 'G', 'P', 'L', 'F', 'U', 'O', 'C', 'I', 'N', 'Y',
    ];

    private static readonly HashSet<char> BodyPaletteChars =
    [
        'k', 't', 'd', 'w', 's', 'm', 'r', 'b', 'g', 'p', 'l', 'f', 'u', 'o', 'c', 'i', 'n', 'y',
    ];

    private static readonly HashSet<char> HighlightPaletteChars =
    [
        '1', '2', '3', '4',
    ];

    private static readonly HashSet<string> AllowedToolFamilies = new(StringComparer.Ordinal)
    {
        "read", "search", "write", "edit", "commands", "code", "webSearch", "webFetch",
        "subagents", "plan", "questions", "pact", "tools",
    };

    private static readonly HashSet<string> ForbiddenTransportHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer",
        "Upgrade", "Proxy-Authenticate", "Proxy-Authorization", "Proxy-Connection", "Content-Length",
    };

    private static readonly HashSet<string> ForbiddenQueryParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "access_token", "refresh_token", "api_key", "apikey", "api-key",
        "secret", "client_secret", "password", "passwd", "authorization", "auth_token", "auth",
    };

    private static readonly HashSet<string> AllowedBlueprintTopKeys = new(StringComparer.Ordinal)
    {
        "schema", "id", "kind", "name", "parts", "pixel", "placement", "external", "source", "fields", "rules",
    };

    private static readonly HashSet<string> AllowedPartKeys = new(StringComparer.Ordinal)
    {
        "part", "x", "y", "w", "h",
    };

    private static readonly HashSet<string> AllowedPixelKeys = new(StringComparer.Ordinal)
    {
        "w", "h", "rows",
    };

    private static readonly HashSet<string> AllowedPlacementKeys = new(StringComparer.Ordinal)
    {
        "anchor", "w", "h",
    };

    private static readonly HashSet<string> AllowedExternalKeys = new(StringComparer.Ordinal)
    {
        "label", "href",
    };

    private static readonly HashSet<string> AllowedFieldKeys = new(StringComparer.Ordinal)
    {
        "key", "jsonPath", "component", "label", "unit", "order",
    };

    private static readonly HashSet<string> AllowedFieldComponents = new(StringComparer.Ordinal)
    {
        "number", "list", "bars", "sparkline", "link",
    };

    private static readonly HashSet<string> AllowedRuleKeys = new(StringComparer.Ordinal)
    {
        "kind", "value",
    };

    private static readonly HashSet<string> AllowedRuleKinds = new(StringComparer.Ordinal)
    {
        "tool-family", "tool-name", "workspace",
    };

    private static readonly HashSet<string> ForbiddenTemplateKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "html", "url", "eval", "code", "iframe", "src", "javascript",
    };

    private static readonly HashSet<string> AllowedPresetTopKeys = new(StringComparer.Ordinal)
    {
        "id", "title", "recipe", "fields", "staleAfterMinutes", "intervalMinutes",
    };

    private static readonly HashSet<string> AllowedCommandRecipeKeys = new(StringComparer.Ordinal)
    {
        "kind", "executable", "args", "workingDirectory", "timeoutSeconds",
    };

    private static readonly HashSet<string> AllowedMcpToolRecipeKeys = new(StringComparer.Ordinal)
    {
        "kind", "server", "tool", "arguments",
    };

    private static readonly HashSet<string> AllowedHttpJsonRecipeKeys = new(StringComparer.Ordinal)
    {
        "kind", "url", "method", "headers", "grantId", "writeConfirmed",
    };

    private static readonly object Gate = new();
    private static volatile PluginExpeditionCatalogSnapshot _current = PluginExpeditionCatalogSnapshot.Empty;

    /// <summary>当前已启用包贡献的远征扩展目录（不可变快照整体替换；无贡献时为空）。</summary>
    public static PluginExpeditionCatalogSnapshot Current => _current;

    /// <summary>校验并构造远征扩展目录不可变快照（不改写全局 <see cref="Current"/>）。</summary>
    /// <param name="blueprintTemplates">本轮成功装载包的蓝图模板贡献全集。</param>
    /// <param name="sensorPresets">本轮成功装载包的数据源预设贡献全集。</param>
    /// <exception cref="PackageAdmissionException">跨包模板 id 或预设 id 冲突，fail closed。</exception>
    public static PluginExpeditionCatalogSnapshot BuildSnapshot(
        IReadOnlyList<PluginBlueprintTemplateContribution> blueprintTemplates,
        IReadOnlyList<PluginSensorPresetContribution> sensorPresets)
    {
        ArgumentNullException.ThrowIfNull(blueprintTemplates);
        ArgumentNullException.ThrowIfNull(sensorPresets);

        var claimedTemplates = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var template in blueprintTemplates)
        {
            ArgumentNullException.ThrowIfNull(template);
            if (claimedTemplates.TryGetValue(template.TemplateId, out var owner))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"blueprint template id '{template.TemplateId}' is contributed by both '{owner}' and '{template.PackageId}'",
                    template.PackageId);
            }

            claimedTemplates[template.TemplateId] = template.PackageId;
        }

        var claimedPresets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var preset in sensorPresets)
        {
            ArgumentNullException.ThrowIfNull(preset);
            if (claimedPresets.TryGetValue(preset.PresetId, out var owner))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"sensor preset id '{preset.PresetId}' is contributed by both '{owner}' and '{preset.PackageId}'",
                    preset.PackageId);
            }

            claimedPresets[preset.PresetId] = preset.PackageId;
        }

        return new PluginExpeditionCatalogSnapshot(blueprintTemplates, sensorPresets);
    }

    internal static void CommitSnapshot(PluginExpeditionCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (Gate)
        {
            _current = snapshot;
        }
    }

    /// <summary>整体替换目录快照（bootstrap/热重载提交点调用）。</summary>
    /// <param name="blueprintTemplates">本轮成功装载包的蓝图模板贡献全集。</param>
    /// <param name="sensorPresets">本轮成功装载包的数据源预设贡献全集。</param>
    /// <exception cref="PackageAdmissionException">跨包模板 id 或预设 id 冲突，fail closed（不改写既有快照）。</exception>
    public static void Set(
        IReadOnlyList<PluginBlueprintTemplateContribution> blueprintTemplates,
        IReadOnlyList<PluginSensorPresetContribution> sensorPresets)
    {
        var next = BuildSnapshot(blueprintTemplates, sensorPresets);
        CommitSnapshot(next);
    }

    /// <summary>清空目录（卸载/回滚/进程回收点）。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            _current = PluginExpeditionCatalogSnapshot.Empty;
        }
    }

    /// <summary>从已冻结的包内容快照读取并静态校验单个包的远征蓝图模板与数据源预设；无声明返回空快照。</summary>
    /// <param name="snapshot">准入期冻结的包内容快照。</param>
    /// <param name="manifest">已解析的包清单。</param>
    /// <returns>本包贡献的模板与预设快照。</returns>
    public static PluginExpeditionCatalogSnapshot LoadPackage(
        LocalContentSnapshot snapshot,
        PluginPackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(manifest);

        if (manifest.BlueprintTemplates.Count == 0 && manifest.SensorPresets.Count == 0)
        {
            return PluginExpeditionCatalogSnapshot.Empty;
        }

        var version = manifest.Version.ToString();
        var templates = BuildTemplateContributions(
            manifest,
            version,
            declaration => ReadVerifiedJsonFromSnapshot(
                snapshot,
                manifest.PackageId,
                declaration.File,
                declaration.Sha256,
                "blueprint template"));
        var presets = BuildPresetContributions(
            manifest,
            version,
            declaration => ReadVerifiedJsonFromSnapshot(
                snapshot,
                manifest.PackageId,
                declaration.File,
                declaration.Sha256,
                "sensor preset"));
        return new PluginExpeditionCatalogSnapshot(templates, presets);
    }

    /// <summary>读取并静态校验单个包的远征蓝图模板与数据源预设；无声明返回空快照。</summary>
    /// <param name="installDir">包根或安装目录（manifest 所在）。</param>
    /// <param name="manifest">已解析的包清单。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>本包贡献的模板与预设快照。</returns>
    /// <exception cref="PackageAdmissionException">
    /// 路径逃逸/缺失/超限、sha256 不符、JSON 损坏、id/kind 不匹配或包含可执行/凭据字段——全部 fail closed。
    /// </exception>
    public static async ValueTask<PluginExpeditionCatalogSnapshot> LoadPackageAsync(
        string installDir,
        PluginPackageManifest manifest,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDir);
        ArgumentNullException.ThrowIfNull(manifest);
        cancellation.ThrowIfCancellationRequested();

        if (manifest.BlueprintTemplates.Count == 0 && manifest.SensorPresets.Count == 0)
        {
            return PluginExpeditionCatalogSnapshot.Empty;
        }

        string ownedRoot;
        try
        {
            ownedRoot = LocalRealPath.CanonicalizeExisting(Path.GetFullPath(installDir));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"package directory '{installDir}' of '{manifest.PackageId}' cannot be resolved: {ex.Message}",
                manifest.PackageId,
                ex);
        }

        var ownedPrefix = Path.TrimEndingDirectorySeparator(ownedRoot) + Path.DirectorySeparatorChar;
        var version = manifest.Version.ToString();

        var seenTemplateIds = new HashSet<string>(StringComparer.Ordinal);
        var templates = new List<PluginBlueprintTemplateContribution>(manifest.BlueprintTemplates.Count);
        foreach (var declaration in manifest.BlueprintTemplates)
        {
            ValidateBlueprintDeclaration(declaration, seenTemplateIds, manifest.PackageId);
            var (rawJson, doc, normalizedSha256) = await ReadVerifiedJsonAsync(
                    ownedRoot,
                    ownedPrefix,
                    manifest.PackageId,
                    declaration!.File,
                    declaration.Sha256,
                    "blueprint template",
                    cancellation)
                .ConfigureAwait(false);
            using (doc)
            {
                ValidateBlueprintTemplateJson(doc.RootElement, declaration, manifest.PackageId);
            }

            templates.Add(new PluginBlueprintTemplateContribution(
                manifest.PackageId,
                version,
                declaration.Id,
                declaration.Kind,
                normalizedSha256,
                declaration.File,
                rawJson));
        }

        var seenPresetIds = new HashSet<string>(StringComparer.Ordinal);
        var presets = new List<PluginSensorPresetContribution>(manifest.SensorPresets.Count);
        foreach (var declaration in manifest.SensorPresets)
        {
            ValidatePresetDeclaration(declaration, seenPresetIds, manifest.PackageId);
            var (rawJson, doc, normalizedSha256) = await ReadVerifiedJsonAsync(
                    ownedRoot,
                    ownedPrefix,
                    manifest.PackageId,
                    declaration!.File,
                    declaration.Sha256,
                    "sensor preset",
                    cancellation)
                .ConfigureAwait(false);
            using (doc)
            {
                ValidateSensorPresetJson(doc.RootElement, declaration, manifest.PackageId);
            }

            presets.Add(new PluginSensorPresetContribution(
                manifest.PackageId,
                version,
                declaration.Id,
                normalizedSha256,
                declaration.File,
                rawJson));
        }

        return new PluginExpeditionCatalogSnapshot(templates, presets);
    }

    private static List<PluginBlueprintTemplateContribution> BuildTemplateContributions(
        PluginPackageManifest manifest,
        string version,
        Func<PluginBlueprintTemplateDeclaration, (string RawJson, JsonDocument Document, string NormalizedSha256)> reader)
    {
        var seenTemplateIds = new HashSet<string>(StringComparer.Ordinal);
        var templates = new List<PluginBlueprintTemplateContribution>(manifest.BlueprintTemplates.Count);
        foreach (var declaration in manifest.BlueprintTemplates)
        {
            ValidateBlueprintDeclaration(declaration, seenTemplateIds, manifest.PackageId);
            var (rawJson, doc, normalizedSha256) = reader(declaration!);
            using (doc)
            {
                ValidateBlueprintTemplateJson(doc.RootElement, declaration!, manifest.PackageId);
            }

            templates.Add(new PluginBlueprintTemplateContribution(
                manifest.PackageId,
                version,
                declaration!.Id,
                declaration.Kind,
                normalizedSha256,
                declaration.File,
                rawJson));
        }

        return templates;
    }

    private static List<PluginSensorPresetContribution> BuildPresetContributions(
        PluginPackageManifest manifest,
        string version,
        Func<PluginSensorPresetDeclaration, (string RawJson, JsonDocument Document, string NormalizedSha256)> reader)
    {
        var seenPresetIds = new HashSet<string>(StringComparer.Ordinal);
        var presets = new List<PluginSensorPresetContribution>(manifest.SensorPresets.Count);
        foreach (var declaration in manifest.SensorPresets)
        {
            ValidatePresetDeclaration(declaration, seenPresetIds, manifest.PackageId);
            var (rawJson, doc, normalizedSha256) = reader(declaration!);
            using (doc)
            {
                ValidateSensorPresetJson(doc.RootElement, declaration!, manifest.PackageId);
            }

            presets.Add(new PluginSensorPresetContribution(
                manifest.PackageId,
                version,
                declaration!.Id,
                normalizedSha256,
                declaration.File,
                rawJson));
        }

        return presets;
    }

    private static void ValidateBlueprintDeclaration(
        PluginBlueprintTemplateDeclaration? declaration,
        HashSet<string> seenIds,
        string packageId)
    {
        if (declaration is null)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                "blueprintTemplates contains a null declaration",
                packageId);
        }

        if (!seenIds.Add(declaration.Id))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"blueprint template id '{declaration.Id}' is declared twice in manifest",
                packageId);
        }
    }

    private static void ValidatePresetDeclaration(
        PluginSensorPresetDeclaration? declaration,
        HashSet<string> seenIds,
        string packageId)
    {
        if (declaration is null)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                "sensorPresets contains a null declaration",
                packageId);
        }

        if (!seenIds.Add(declaration.Id))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"sensor preset id '{declaration.Id}' is declared twice in manifest",
                packageId);
        }
    }

    private static (string RawJson, JsonDocument Document, string NormalizedSha256) ReadVerifiedJsonFromSnapshot(
        LocalContentSnapshot snapshot,
        string packageId,
        string relativeFile,
        string declaredSha256,
        string label)
    {
        if (!PackageAdmission.IsValidEntryPath(relativeFile))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{label} path '{relativeFile}' must be a relative POSIX path with '/' separators, no '..' and not absolute",
                packageId);
        }

        if (!PackageAdmission.TryNormalizeSha256(declaredSha256, out var expectedSha256))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{label} '{relativeFile}' sha256 '{declaredSha256}' must be sha256:<64-hex-lowercase> or <64-hex-lowercase>",
                packageId);
        }

        byte[] bytes;
        try
        {
            bytes = snapshot.ReadBytes(relativeFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{label} '{relativeFile}' of package '{packageId}' cannot be read: {ex.Message}",
                packageId,
                ex);
        }

        return VerifyAndParseJsonBytes(bytes, expectedSha256, packageId, relativeFile, label);
    }

    private static async ValueTask<(string RawJson, JsonDocument Document, string NormalizedSha256)> ReadVerifiedJsonAsync(
        string ownedRoot,
        string ownedPrefix,
        string packageId,
        string relativeFile,
        string declaredSha256,
        string label,
        CancellationToken cancellation)
    {
        if (!PackageAdmission.IsValidEntryPath(relativeFile))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{label} path '{relativeFile}' must be a relative POSIX path with '/' separators, no '..' and not absolute",
                packageId);
        }

        if (!PackageAdmission.TryNormalizeSha256(declaredSha256, out var expectedSha256))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{label} '{relativeFile}' sha256 '{declaredSha256}' must be sha256:<64-hex-lowercase> or <64-hex-lowercase>",
                packageId);
        }

        var combined = Path.Combine(ownedRoot, relativeFile.Replace('/', Path.DirectorySeparatorChar));
        string resolvedTarget;
        try
        {
            resolvedTarget = LocalRealPath.CanonicalizeExisting(combined);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{label} '{relativeFile}' of package '{packageId}' cannot be resolved: {ex.Message}",
                packageId,
                ex);
        }

        if (!resolvedTarget.StartsWith(ownedPrefix, StringComparison.Ordinal))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{label} '{relativeFile}' of package '{packageId}' escapes the package directory",
                packageId);
        }

        byte[] bytes;
        try
        {
            bytes = await BoundedPathRead.ReadFileAsync(
                    ownedRoot, relativeFile, MaxContributionBytes, cancellation)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{label} '{relativeFile}' of package '{packageId}' cannot be read: {ex.Message}",
                packageId,
                ex);
        }

        var actualSha256 = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.DigestMismatch,
                $"{label} '{relativeFile}' of package '{packageId}' sha256 mismatch (declared {expectedSha256}, actual {actualSha256})",
                packageId);
        }

        return VerifyAndParseJsonBytes(bytes, expectedSha256, packageId, relativeFile, label);
    }

    private static (string RawJson, JsonDocument Document, string NormalizedSha256) VerifyAndParseJsonBytes(
        byte[] bytes,
        string expectedSha256,
        string packageId,
        string relativeFile,
        string label)
    {
        if (bytes.Length > MaxContributionBytes)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{label} '{relativeFile}' of package '{packageId}' exceeds {MaxContributionBytes} bytes",
                packageId);
        }

        var actualSha256 = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.DigestMismatch,
                $"{label} '{relativeFile}' of package '{packageId}' sha256 mismatch (declared {expectedSha256}, actual {actualSha256})",
                packageId);
        }

        if (string.Equals(label, "blueprint template", StringComparison.Ordinal)
            && bytes.Length > MaxBlueprintBytes)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"blueprint template '{relativeFile}' of package '{packageId}' exceeds {MaxBlueprintBytes} bytes",
                packageId);
        }

        string rawJson;
        JsonDocument document;
        try
        {
            rawJson = StrictUtf8.GetString(bytes);
            document = JsonDocument.Parse(rawJson, StrictJsonOptions);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or JsonException or ArgumentException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{label} '{relativeFile}' of package '{packageId}' is not valid JSON: {ex.Message}",
                packageId,
                ex);
        }

        return (rawJson, document, expectedSha256);
    }

    private static void ValidateBlueprintTemplateJson(
        JsonElement root,
        PluginBlueprintTemplateDeclaration declaration,
        string packageId)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw ContentInvalid(packageId, $"blueprint template '{declaration.File}' must be a JSON object");
        }

        RejectForbiddenTemplateFields(root, packageId, declaration.File);
        var props = ReadClosedObject(root, AllowedBlueprintTopKeys, $"blueprint template '{declaration.File}'", packageId);

        var schema = RequireNonBlankString(props, "schema", $"blueprint template '{declaration.File}'", packageId);
        if (!string.Equals(schema, BlueprintSchemaV1, StringComparison.Ordinal))
        {
            throw ContentInvalid(
                packageId,
                $"blueprint template '{declaration.File}' schema '{schema}' must be '{BlueprintSchemaV1}'");
        }

        var id = RequireNonBlankString(props, "id", $"blueprint template '{declaration.File}'", packageId);
        if (!string.Equals(id, declaration.Id, StringComparison.Ordinal))
        {
            throw ContentInvalid(
                packageId,
                $"blueprint template '{declaration.File}' declares id '{id}' but manifest declares '{declaration.Id}'");
        }

        var kind = RequireNonBlankString(props, "kind", $"blueprint template '{declaration.File}'", packageId);
        if (!AllowedBlueprintKinds.Contains(kind) || !string.Equals(kind, declaration.Kind, StringComparison.Ordinal))
        {
            throw ContentInvalid(
                packageId,
                $"blueprint template '{declaration.File}' declares kind '{kind}' but manifest declares '{declaration.Kind}'");
        }

        var name = RequireNonBlankString(props, "name", $"blueprint template '{declaration.File}'", packageId);
        if (name.Length > 80 || ContainsControlChar(name))
        {
            throw ContentInvalid(
                packageId,
                $"blueprint template '{declaration.File}' name exceeds 80 characters or contains control characters");
        }

        if (!props.TryGetValue("placement", out var placementElement) || placementElement.ValueKind != JsonValueKind.Object)
        {
            throw ContentInvalid(
                packageId,
                $"blueprint template '{declaration.File}' requires an object 'placement' field");
        }

        var placementProps = ReadClosedObject(placementElement, AllowedPlacementKeys, $"blueprint template '{declaration.File}' placement", packageId);
        var anchor = RequireNonBlankString(placementProps, "anchor", $"blueprint template '{declaration.File}' placement", packageId);
        if (!ApprovedAnchors.Contains(anchor))
        {
            throw ContentInvalid(
                packageId,
                $"blueprint template '{declaration.File}' placement.anchor '{anchor}' is not an approved camp anchor");
        }

        _ = RequireIntInRange(placementProps, "w", 1, 32, $"blueprint template '{declaration.File}' placement", packageId);
        _ = RequireIntInRange(placementProps, "h", 1, 32, $"blueprint template '{declaration.File}' placement", packageId);

        if (props.TryGetValue("parts", out var partsElement) && partsElement.ValueKind != JsonValueKind.Null)
        {
            ValidateParts(partsElement, declaration.File, packageId);
        }

        if (props.TryGetValue("pixel", out var pixelElement) && pixelElement.ValueKind != JsonValueKind.Null)
        {
            ValidatePixel(pixelElement, declaration.File, packageId);
        }

        if (props.TryGetValue("external", out var externalElement) && externalElement.ValueKind != JsonValueKind.Null)
        {
            ValidateExternal(externalElement, declaration.File, packageId);
        }

        if (props.TryGetValue("source", out var sourceElement) && sourceElement.ValueKind != JsonValueKind.Null)
        {
            if (sourceElement.ValueKind != JsonValueKind.String)
            {
                throw ContentInvalid(packageId, $"blueprint template '{declaration.File}' source must be a string");
            }

            var source = sourceElement.GetString();
            if (string.IsNullOrEmpty(source)
                || source.Length > 128
                || ContainsWhitespaceOrControlChar(source))
            {
                throw ContentInvalid(packageId, $"blueprint template '{declaration.File}' source must be a 1..128 identifier without whitespace or control characters");
            }
        }

        if (props.TryGetValue("fields", out var fieldsElement) && fieldsElement.ValueKind != JsonValueKind.Null)
        {
            ValidateFieldMappings(fieldsElement, MaxBlueprintFields, allowBracketQuotes: false, $"blueprint template '{declaration.File}' fields", packageId);
        }

        if (props.TryGetValue("rules", out var rulesElement) && rulesElement.ValueKind != JsonValueKind.Null)
        {
            ValidateRules(rulesElement, declaration.File, packageId);
        }
    }

    private static void ValidateParts(JsonElement partsElement, string file, string packageId)
    {
        if (partsElement.ValueKind != JsonValueKind.Array)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' parts must be an array");
        }

        if (partsElement.GetArrayLength() > MaxParts)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' parts cannot exceed {MaxParts} entries");
        }

        foreach (var item in partsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw ContentInvalid(packageId, $"blueprint template '{file}' parts[] entries must be objects");
            }

            var partProps = ReadClosedObject(item, AllowedPartKeys, $"blueprint template '{file}' parts[]", packageId);
            var part = RequireNonBlankString(partProps, "part", $"blueprint template '{file}' parts[]", packageId);
            if (!ApprovedParts.Contains(part))
            {
                throw ContentInvalid(packageId, $"blueprint template '{file}' part '{part}' is not an approved catalog part");
            }

            _ = RequireIntInRange(partProps, "x", 0, 64, $"blueprint template '{file}' parts[]", packageId);
            _ = RequireIntInRange(partProps, "y", 0, 64, $"blueprint template '{file}' parts[]", packageId);
            _ = RequireIntInRange(partProps, "w", 1, 64, $"blueprint template '{file}' parts[]", packageId);
            _ = RequireIntInRange(partProps, "h", 1, 64, $"blueprint template '{file}' parts[]", packageId);
        }
    }

    private static void ValidatePixel(JsonElement pixelElement, string file, string packageId)
    {
        if (pixelElement.ValueKind != JsonValueKind.Object)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' pixel must be an object");
        }

        var pixelProps = ReadClosedObject(pixelElement, AllowedPixelKeys, $"blueprint template '{file}' pixel", packageId);
        var w = RequireIntInRange(pixelProps, "w", 1, MaxPixelDimension, $"blueprint template '{file}' pixel", packageId);
        var h = RequireIntInRange(pixelProps, "h", 1, MaxPixelDimension, $"blueprint template '{file}' pixel", packageId);

        if (!pixelProps.TryGetValue("rows", out var rowsElement) || rowsElement.ValueKind != JsonValueKind.Array)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' pixel.rows must be an array");
        }

        if (rowsElement.GetArrayLength() != h)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' pixel.rows length must match pixel.h ({h})");
        }

        var rows = new string[h];
        var rowIndex = 0;
        foreach (var rowElement in rowsElement.EnumerateArray())
        {
            if (rowElement.ValueKind != JsonValueKind.String)
            {
                throw ContentInvalid(packageId, $"blueprint template '{file}' pixel.rows entries must be strings");
            }

            var row = rowElement.GetString()!;
            if (row.Length != w)
            {
                throw ContentInvalid(
                    packageId,
                    $"blueprint template '{file}' pixel row must have exact length {w}");
            }

            rows[rowIndex++] = row;
        }

        var hasOpaquePixel = false;
        for (var y = 0; y < h; y++)
        {
            var row = rows[y];
            for (var x = 0; x < w; x++)
            {
                var ch = row[x];
                if (ch == '.')
                {
                    continue;
                }

                hasOpaquePixel = true;
                if (!OutlinePaletteChars.Contains(ch)
                    && !BodyPaletteChars.Contains(ch)
                    && !HighlightPaletteChars.Contains(ch))
                {
                    throw ContentInvalid(
                        packageId,
                        $"blueprint template '{file}' pixel row {y} contains unsupported palette character '{ch}'");
                }
            }
        }

        if (!hasOpaquePixel)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' pixel must contain an opaque outlined sprite");
        }

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var ch = rows[y][x];
                if (ch == '.')
                {
                    continue;
                }

                var touchesVoid = x == 0
                    || x == w - 1
                    || y == 0
                    || y == h - 1
                    || rows[y][x - 1] == '.'
                    || rows[y][x + 1] == '.'
                    || rows[y - 1][x] == '.'
                    || rows[y + 1][x] == '.';

                if (touchesVoid && !OutlinePaletteChars.Contains(ch))
                {
                    throw ContentInvalid(packageId, $"blueprint template '{file}' pixel is missing dark outline along transparent boundary");
                }
            }
        }
    }

    private static void ValidateExternal(JsonElement externalElement, string file, string packageId)
    {
        if (externalElement.ValueKind != JsonValueKind.Object)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' external must be an object");
        }

        var extProps = ReadClosedObject(externalElement, AllowedExternalKeys, $"blueprint template '{file}' external", packageId);
        var label = RequireNonBlankString(extProps, "label", $"blueprint template '{file}' external", packageId);
        if (label.Length > 80 || ContainsControlChar(label))
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' external.label exceeds 80 characters or contains control characters");
        }

        var href = RequireNonBlankString(extProps, "href", $"blueprint template '{file}' external", packageId);
        if (href.Length > 2048
            || ContainsControlChar(href)
            || !string.Equals(href, href.Trim(), StringComparison.Ordinal)
            || !Uri.TryCreate(href, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' external.href must be a clean absolute http/https URI without embedded credentials");
        }
    }

    private static void ValidateRules(JsonElement rulesElement, string file, string packageId)
    {
        if (rulesElement.ValueKind != JsonValueKind.Array)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' rules must be an array");
        }

        if (rulesElement.GetArrayLength() > MaxRules)
        {
            throw ContentInvalid(packageId, $"blueprint template '{file}' rules cannot exceed {MaxRules} entries");
        }

        foreach (var item in rulesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw ContentInvalid(packageId, $"blueprint template '{file}' rules[] entries must be objects");
            }

            var ruleProps = ReadClosedObject(item, AllowedRuleKeys, $"blueprint template '{file}' rules[]", packageId);
            var kind = RequireNonBlankString(ruleProps, "kind", $"blueprint template '{file}' rules[]", packageId);
            if (!AllowedRuleKinds.Contains(kind))
            {
                throw ContentInvalid(
                    packageId,
                    $"blueprint template '{file}' rule kind '{kind}' must be 'tool-family', 'tool-name', or 'workspace'");
            }

            var value = RequireNonBlankString(ruleProps, "value", $"blueprint template '{file}' rules[]", packageId);
            if (value.Length > 256 || ContainsControlChar(value))
            {
                throw ContentInvalid(packageId, $"blueprint template '{file}' rule value exceeds 256 characters or contains control characters");
            }

            if (string.Equals(kind, "tool-family", StringComparison.Ordinal) && !AllowedToolFamilies.Contains(value))
            {
                throw ContentInvalid(
                    packageId,
                    $"blueprint template '{file}' tool-family rule value '{value}' is not a canonical FamilyId");
            }
        }
    }

    private static void ValidateSensorPresetJson(
        JsonElement root,
        PluginSensorPresetDeclaration declaration,
        string packageId)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw ContentInvalid(packageId, $"sensor preset '{declaration.File}' must be a JSON object");
        }

        RejectSecretFields(root, packageId, declaration.File);
        var props = ReadClosedObject(root, AllowedPresetTopKeys, $"sensor preset '{declaration.File}'", packageId);

        if (props.TryGetValue("id", out var idElement) && idElement.ValueKind != JsonValueKind.Null)
        {
            if (idElement.ValueKind != JsonValueKind.String)
            {
                throw ContentInvalid(packageId, $"sensor preset '{declaration.File}' id must be a string");
            }

            var id = idElement.GetString();
            if (!string.Equals(id, declaration.Id, StringComparison.Ordinal))
            {
                throw ContentInvalid(
                    packageId,
                    $"sensor preset '{declaration.File}' declares id '{id}' but manifest declares '{declaration.Id}'");
            }

            ValidateSensorRecordKey(id, declaration.File, packageId);
        }

        var title = RequireNonBlankString(props, "title", $"sensor preset '{declaration.File}'", packageId);
        if (ContainsControlChar(title))
        {
            throw ContentInvalid(packageId, $"sensor preset '{declaration.File}' title contains control characters");
        }

        if (!props.TryGetValue("recipe", out var recipeElement) || recipeElement.ValueKind != JsonValueKind.Object)
        {
            throw ContentInvalid(packageId, $"sensor preset '{declaration.File}' requires an object 'recipe' field");
        }

        ValidateSensorRecipe(recipeElement, declaration.File, packageId);

        if (props.TryGetValue("fields", out var fieldsElement) && fieldsElement.ValueKind != JsonValueKind.Null)
        {
            ValidateFieldMappings(fieldsElement, MaxSensorFields, allowBracketQuotes: true, $"sensor preset '{declaration.File}' fields", packageId);
        }

        if (props.TryGetValue("staleAfterMinutes", out var staleElement) && staleElement.ValueKind != JsonValueKind.Null)
        {
            if (!staleElement.TryGetInt32(out var staleMinutes) || staleMinutes <= 0)
            {
                throw ContentInvalid(packageId, $"sensor preset '{declaration.File}' staleAfterMinutes must be a positive integer");
            }
        }

        if (props.TryGetValue("intervalMinutes", out var intervalElement) && intervalElement.ValueKind != JsonValueKind.Null)
        {
            if (!intervalElement.TryGetInt32(out var intervalMinutes) || intervalMinutes is < 1 or > 1440)
            {
                throw ContentInvalid(packageId, $"sensor preset '{declaration.File}' intervalMinutes must be an integer in 1..1440");
            }
        }
    }

    private static void ValidateSensorRecipe(JsonElement recipeElement, string file, string packageId)
    {
        if (!recipeElement.TryGetProperty("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String)
        {
            throw ContentInvalid(packageId, $"sensor preset '{file}' recipe requires a string 'kind' field");
        }

        var kind = kindElement.GetString();
        switch (kind)
        {
            case "command":
                {
                    var props = ReadClosedObject(recipeElement, AllowedCommandRecipeKeys, $"sensor preset '{file}' recipe", packageId);
                    var executable = RequireNonBlankString(props, "executable", $"sensor preset '{file}' recipe", packageId);
                    if (executable.Contains('\0'))
                    {
                        throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.executable contains NUL characters");
                    }

                    if (props.TryGetValue("args", out var argsElement) && argsElement.ValueKind != JsonValueKind.Null)
                    {
                        if (argsElement.ValueKind != JsonValueKind.Array)
                        {
                            throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.args must be an array of strings");
                        }

                        if (argsElement.GetArrayLength() > MaxArgs)
                        {
                            throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.args cannot exceed {MaxArgs} entries");
                        }

                        foreach (var arg in argsElement.EnumerateArray())
                        {
                            if (arg.ValueKind != JsonValueKind.String)
                            {
                                throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.args entries must be strings");
                            }

                            var argStr = arg.GetString()!;
                            if (argStr.Contains('\0'))
                            {
                                throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.args contains NUL characters");
                            }

                            ValidateCommandArgNoSecrets(argStr, file, packageId);
                        }
                    }

                    if (props.TryGetValue("workingDirectory", out var cwdElement) && cwdElement.ValueKind != JsonValueKind.Null)
                    {
                        throw ContentInvalid(packageId, $"sensor preset '{file}' must not specify host recipe.workingDirectory");
                    }

                    if (props.TryGetValue("timeoutSeconds", out var timeoutElement) && timeoutElement.ValueKind != JsonValueKind.Null)
                    {
                        if (!timeoutElement.TryGetInt32(out var timeout) || timeout is < 1 or > 60)
                        {
                            throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.timeoutSeconds must be an integer in 1..60");
                        }
                    }

                    break;
                }
            case "mcpTool":
                {
                    var props = ReadClosedObject(recipeElement, AllowedMcpToolRecipeKeys, $"sensor preset '{file}' recipe", packageId);
                    var server = RequireNonBlankString(props, "server", $"sensor preset '{file}' recipe", packageId);
                    var tool = RequireNonBlankString(props, "tool", $"sensor preset '{file}' recipe", packageId);
                    if (server.Contains('\0') || tool.Contains('\0'))
                    {
                        throw ContentInvalid(packageId, $"sensor preset '{file}' mcpTool server/tool contains NUL characters");
                    }

                    if (props.TryGetValue("arguments", out var argsElement)
                        && argsElement.ValueKind != JsonValueKind.Null
                        && argsElement.ValueKind != JsonValueKind.Object)
                    {
                        throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.arguments must be a JSON object");
                    }

                    break;
                }
            case "httpJson":
                {
                    var props = ReadClosedObject(recipeElement, AllowedHttpJsonRecipeKeys, $"sensor preset '{file}' recipe", packageId);
                    var url = RequireNonBlankString(props, "url", $"sensor preset '{file}' recipe", packageId);
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                        || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                        || !string.IsNullOrEmpty(uri.UserInfo))
                    {
                        throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.url must be an absolute http/https URI without embedded credentials");
                    }

                    ValidateHttpQueryString(uri.Query, file, packageId);

                    if (props.TryGetValue("method", out var methodElement) && methodElement.ValueKind != JsonValueKind.Null)
                    {
                        if (methodElement.ValueKind != JsonValueKind.String)
                        {
                            throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.method must be a string");
                        }

                        var method = methodElement.GetString();
                        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                        {
                            throw ContentInvalid(
                                packageId,
                                $"sensor preset '{file}' recipe.method '{method}' must be read-only GET or HEAD");
                        }
                    }

                    if (props.TryGetValue("headers", out var headersElement) && headersElement.ValueKind != JsonValueKind.Null)
                    {
                        if (headersElement.ValueKind != JsonValueKind.Object)
                        {
                            throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.headers must be a string map");
                        }

                        var headerCount = 0;
                        foreach (var header in headersElement.EnumerateObject())
                        {
                            headerCount++;
                            if (headerCount > MaxHeaders)
                            {
                                throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.headers cannot exceed {MaxHeaders} entries");
                            }

                            if (!HeaderNamePattern.IsMatch(header.Name)
                                || ForbiddenTransportHeaderNames.Contains(header.Name)
                                || IsForbiddenSecretFieldName(header.Name))
                            {
                                throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.headers['{header.Name}'] header name is invalid or forbidden");
                            }

                            if (header.Value.ValueKind != JsonValueKind.String)
                            {
                                throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.headers['{header.Name}'] must be a string");
                            }

                            var headerValue = header.Value.GetString()!;
                            if (ContainsHeaderControlChars(headerValue) || StartsWithForbiddenAuthScheme(headerValue))
                            {
                                throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.headers['{header.Name}'] contains illegal characters or embedded credentials");
                            }
                        }
                    }

                    if (props.TryGetValue("grantId", out var grantElement) && grantElement.ValueKind != JsonValueKind.Null)
                    {
                        throw ContentInvalid(packageId, $"sensor preset '{file}' must not bind runtime credential recipe.grantId");
                    }

                    if (props.TryGetValue("writeConfirmed", out var writeConfirmedElement)
                        && writeConfirmedElement.ValueKind != JsonValueKind.Null)
                    {
                        throw ContentInvalid(packageId, $"sensor preset '{file}' must not specify recipe.writeConfirmed in a static preset");
                    }

                    break;
                }
            default:
                throw ContentInvalid(
                    packageId,
                    $"sensor preset '{file}' recipe.kind '{kind}' must be 'command', 'mcpTool', or 'httpJson'");
        }
    }

    private static void ValidateFieldMappings(
        JsonElement fieldsElement,
        int maxItems,
        bool allowBracketQuotes,
        string scope,
        string packageId)
    {
        if (fieldsElement.ValueKind != JsonValueKind.Array)
        {
            throw ContentInvalid(packageId, $"{scope} must be an array");
        }

        if (fieldsElement.GetArrayLength() > maxItems)
        {
            throw ContentInvalid(packageId, $"{scope} cannot exceed {maxItems} entries");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in fieldsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw ContentInvalid(packageId, $"{scope}[] entries must be objects");
            }

            var fieldProps = ReadClosedObject(item, AllowedFieldKeys, $"{scope}[]", packageId);
            var key = RequireNonBlankString(fieldProps, "key", $"{scope}[]", packageId);
            if (key.Length > 64 || ContainsWhitespaceOrControlChar(key) || !seenKeys.Add(key))
            {
                throw ContentInvalid(packageId, $"{scope}[] key '{key}' is duplicated, exceeds 64 chars, or contains whitespace/control characters");
            }

            var jsonPath = RequireNonBlankString(fieldProps, "jsonPath", $"{scope}[]", packageId);
            if (jsonPath.Length > 256
                || ContainsControlChar(jsonPath)
                || !IsValidJsonPath(jsonPath, allowBracketQuotes))
            {
                throw ContentInvalid(packageId, $"{scope}[] jsonPath '{jsonPath}' is invalid or exceeds 256 characters");
            }

            var component = RequireNonBlankString(fieldProps, "component", $"{scope}[]", packageId);
            if (!AllowedFieldComponents.Contains(component))
            {
                throw ContentInvalid(
                    packageId,
                    $"{scope}[] component must be one of: number, list, bars, sparkline, link");
            }

            if (fieldProps.TryGetValue("label", out var labelElement) && labelElement.ValueKind != JsonValueKind.Null)
            {
                if (labelElement.ValueKind != JsonValueKind.String
                    || labelElement.GetString() is not { } labelStr
                    || string.IsNullOrWhiteSpace(labelStr)
                    || labelStr.Length > 80
                    || ContainsControlChar(labelStr))
                {
                    throw ContentInvalid(packageId, $"{scope}[] label must be a non-empty string <= 80 chars without control characters");
                }
            }

            if (fieldProps.TryGetValue("unit", out var unitElement) && unitElement.ValueKind != JsonValueKind.Null)
            {
                if (unitElement.ValueKind != JsonValueKind.String
                    || unitElement.GetString() is not { } unitStr
                    || unitStr.Length > 32
                    || ContainsControlChar(unitStr))
                {
                    throw ContentInvalid(packageId, $"{scope}[] unit must be a string <= 32 chars without control characters");
                }
            }

            if (fieldProps.TryGetValue("order", out var orderElement)
                && (orderElement.ValueKind != JsonValueKind.Number || !orderElement.TryGetInt32(out _)))
            {
                throw ContentInvalid(packageId, $"{scope}[] order must be an integer");
            }
        }
    }

    private static void RejectForbiddenTemplateFields(JsonElement element, string packageId, string file)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (ForbiddenTemplateKeys.Contains(prop.Name)
                        || prop.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                    {
                        throw ContentInvalid(
                            packageId,
                            $"blueprint template '{file}' contains forbidden executable field '{prop.Name}'");
                    }

                    RejectForbiddenTemplateFields(prop.Value, packageId, file);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    RejectForbiddenTemplateFields(item, packageId, file);
                }
                break;
        }
    }

    private static void RejectSecretFields(JsonElement element, string packageId, string file)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (IsForbiddenSecretFieldName(prop.Name))
                    {
                        throw ContentInvalid(
                            packageId,
                            $"sensor preset '{file}' contains forbidden secret field '{prop.Name}'");
                    }

                    RejectSecretFields(prop.Value, packageId, file);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    RejectSecretFields(item, packageId, file);
                }
                break;
        }
    }

    private static bool IsForbiddenSecretFieldName(string name)
    {
        var normalized = string.Concat(name.Where(static c => c is not ('-' or '_'))).ToLowerInvariant();
        return normalized.Contains("token", StringComparison.Ordinal)
            || normalized.Contains("secret", StringComparison.Ordinal)
            || normalized.Contains("authorization", StringComparison.Ordinal)
            || normalized.Contains("password", StringComparison.Ordinal)
            || normalized.Contains("passwd", StringComparison.Ordinal)
            || normalized.Contains("apikey", StringComparison.Ordinal)
            || normalized.Contains("bearer", StringComparison.Ordinal)
            || normalized.Contains("cookie", StringComparison.Ordinal)
            || normalized.Contains("credential", StringComparison.Ordinal)
            || normalized.Contains("privatekey", StringComparison.Ordinal);
    }

    private static void ValidateSensorRecordKey(string? recordId, string file, string packageId)
    {
        if (string.IsNullOrWhiteSpace(recordId)
            || recordId.Length > 128
            || recordId is "." or "..")
        {
            throw ContentInvalid(packageId, $"sensor preset '{file}' id must be 1..128 identifier characters");
        }

        foreach (var ch in recordId)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or ':')
            {
                continue;
            }

            throw ContentInvalid(packageId, $"sensor preset '{file}' id contains unsupported character '{ch}'");
        }
    }

    private static void ValidateCommandArgNoSecrets(string arg, string file, string packageId)
    {
        if (StartsWithForbiddenAuthScheme(arg)
            || arg.Contains("Bearer ", StringComparison.OrdinalIgnoreCase)
            || arg.Contains("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.args must not embed Bearer/Basic credentials");
        }

        if (Uri.TryCreate(arg, UriKind.Absolute, out var argUri)
            && (string.Equals(argUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(argUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            if (!string.IsNullOrEmpty(argUri.UserInfo))
            {
                throw ContentInvalid(packageId, $"sensor preset '{file}' recipe.args URL must not embed credentials");
            }

            ValidateHttpQueryString(argUri.Query, file, packageId);
        }
    }

    private static void ValidateHttpQueryString(string query, string file, string packageId)
    {
        if (string.IsNullOrEmpty(query) || query == "?")
        {
            return;
        }

        var span = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in span.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var rawName = eq >= 0 ? pair[..eq] : pair;
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(rawName.Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                decoded = rawName;
            }

            if (ForbiddenQueryParamNames.Contains(decoded) || IsForbiddenSecretFieldName(decoded))
            {
                throw ContentInvalid(packageId, $"sensor preset '{file}' URL query parameter '{decoded}' is forbidden");
            }
        }
    }

    private static bool StartsWithForbiddenAuthScheme(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var trimmed = value.AsSpan().TrimStart();
        return trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("Bearer\t", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)
               || trimmed.StartsWith("Basic\t", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsHeaderControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\0')
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsControlChar(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsWhitespaceOrControlChar(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidJsonPath(string path, bool allowBracketQuotes)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '$')
        {
            return false;
        }

        if (path.Length == 1)
        {
            return true;
        }

        var i = 1;
        while (i < path.Length)
        {
            var ch = path[i];
            if (ch == '.')
            {
                i++;
                if (i >= path.Length || path[i] == '.')
                {
                    return false;
                }

                if (allowBracketQuotes && path[i] == '*')
                {
                    i++;
                    continue;
                }

                var start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[')
                {
                    var p = path[i];
                    if (char.IsWhiteSpace(p) || p is ']' or '*' or '\'' or '"')
                    {
                        return false;
                    }

                    i++;
                }

                if (i == start)
                {
                    return false;
                }
            }
            else if (ch == '[')
            {
                i++;
                if (i >= path.Length)
                {
                    return false;
                }

                if (allowBracketQuotes && path[i] is '\'' or '"')
                {
                    var quote = path[i++];
                    var closed = false;
                    while (i < path.Length)
                    {
                        var c = path[i++];
                        if (c == '\\')
                        {
                            if (i >= path.Length)
                            {
                                return false;
                            }

                            i++;
                        }
                        else if (c == quote)
                        {
                            closed = true;
                            break;
                        }
                    }

                    if (!closed || i >= path.Length || path[i] != ']')
                    {
                        return false;
                    }

                    i++;
                    continue;
                }

                var close = path.IndexOf(']', i);
                if (close <= i)
                {
                    return false;
                }

                var inside = path.AsSpan(i, close - i);
                if (!inside.SequenceEqual("*"))
                {
                    if (inside.Length != inside.Trim().Length
                        || !int.TryParse(inside, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    {
                        return false;
                    }
                }

                i = close + 1;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, JsonElement> ReadClosedObject(
        JsonElement obj,
        HashSet<string> allowedKeys,
        string scope,
        string packageId)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!allowedKeys.Contains(prop.Name))
            {
                throw ContentInvalid(packageId, $"{scope} contains unsupported field '{prop.Name}'");
            }

            if (!map.TryAdd(prop.Name, prop.Value))
            {
                throw ContentInvalid(packageId, $"{scope} contains duplicate field '{prop.Name}'");
            }
        }

        return map;
    }

    private static string RequireNonBlankString(
        Dictionary<string, JsonElement> props,
        string key,
        string scope,
        string packageId)
    {
        if (!props.TryGetValue(key, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw ContentInvalid(packageId, $"{scope} requires a non-blank string '{key}' field");
        }

        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw ContentInvalid(packageId, $"{scope} field '{key}' cannot be blank");
        }

        return value;
    }

    private static int RequireIntInRange(
        Dictionary<string, JsonElement> props,
        string key,
        int minInclusive,
        int maxInclusive,
        string scope,
        string packageId)
    {
        if (!props.TryGetValue(key, out var element)
            || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out var value)
            || value < minInclusive
            || value > maxInclusive)
        {
            throw ContentInvalid(
                packageId,
                $"{scope} field '{key}' must be an integer in {minInclusive}..{maxInclusive}");
        }

        return value;
    }

    private static PackageAdmissionException ContentInvalid(string packageId, string detail)
        => new(PackageAdmissionCodes.ContentInvalid, detail, packageId);
}
