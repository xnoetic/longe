using System.Text.Json;
using Longe.Core;
using Longe.Evolution;
using Longe.LocalStorage;

namespace Longe.PluginPackages;

/// <summary>
/// plugin-package-v1 的清单解析与准入校验（strict schema、frozen digest、durable identity、exact generation）。
/// 一切失败经 <see cref="PackageAdmissionException"/> fail closed。
/// </summary>
public static partial class PackageAdmission
{
    private const int PackageIdMaxLength = 214;
    private const int PluginNameMaxLength = 128;
    internal const string ManifestFileName = "longe-plugin.json";

    /// <summary>
    /// 严格解析并校验 <c>longe-plugin.json</c> UTF-8 字节，返回强类型模型。
    /// 未知字段、缺字段与非法 JSON 统一包装为 <see cref="PackageAdmissionCodes.ManifestInvalid"/>，
    /// 并在 Detail 中保留 <see cref="JsonException.Path"/>。
    /// </summary>
    /// <param name="utf8Json">清单的 UTF-8 JSON 字节。</param>
    /// <returns>校验通过的清单模型。</returns>
    /// <exception cref="PackageAdmissionException">任一校验失败。</exception>
    public static PluginPackageManifest ParseManifest(ReadOnlySpan<byte> utf8Json)
    {
        PluginPackageManifestWire? wire;
        try
        {
            wire = JsonSerializer.Deserialize(utf8Json, PluginPackagesJsonContext.Default.PluginPackageManifestWire);
        }
        catch (JsonException ex)
        {
            var path = string.IsNullOrEmpty(ex.Path) ? "(root)" : ex.Path;
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"manifest JSON is invalid at {path}: {ex.Message}",
                innerException: ex);
        }

        if (wire is null)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                "manifest JSON deserialized to null");
        }

        return Validate(wire);
    }

    /// <summary>
    /// 对已发布到 <paramref name="packageRoot"/> 的包做完整准入：读清单 → 结构校验 → 冻结整树并计算 digest →
    /// 清单声明 digest（若有）必须与计算值一致 → entry 必须存在于内容中 → ABI 契约版本必须落在声明范围内 →
    /// catalog name 前缀/字符集 → 内建名遮蔽检测 → replaces 目标必须是已存在的内建 catalog name。
    /// </summary>
    /// <param name="packageRoot">已解压包的根目录（含 <c>longe-plugin.json</c>）。</param>
    /// <param name="builtinNameExists">判定某 name 是否为内建 catalog name：catalog 项命中即 <c>NAME_SHADOWS_BUILTIN</c>；replaces 目标未命中即 <c>REPLACES_INVALID</c>；<c>null</c> 视为不存在。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>准入通过的包（清单、权威 digest、冻结内容快照）。</returns>
    /// <exception cref="PackageAdmissionException">任一校验失败，fail closed。</exception>
    public static async ValueTask<AdmittedPackage> AdmitAsync(
        string packageRoot,
        Func<string, bool>? builtinNameExists = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageRoot);

        // 读清单（清单本身缺失也是准入失败）。
        var manifestPath = Path.Combine(packageRoot, ManifestFileName);
        byte[] manifestBytes;
        try
        {
            manifestBytes = await File.ReadAllBytesAsync(manifestPath, cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"unable to read manifest at '{manifestPath}': {ex.Message}",
                innerException: ex);
        }

        var manifest = ParseManifest(manifestBytes);

        // 冻结整树并计算权威 digest；LocalContentSnapshot 的树限制/链接/穿越拒绝映射为 CONTENT_INVALID。
        LocalContentSnapshot snapshot;
        try
        {
            snapshot = await LocalContentSnapshot.CaptureArtifactDirectoryAsync(packageRoot, cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or LocalPathSecurityException)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"package content tree is invalid: {ex.Message}",
                manifest.PackageId,
                ex);
        }

        // 权威 digest 覆盖 payload（排除 longe-plugin.json 自身），保证 frozen 声明不自引用（对齐 Wasm v1）。
        var payload = ExcludeManifest(snapshot);
        var digest = PackageContent.ComputeDigest(payload);

        // 清单另由原始字节 digest 钉住（写进 lock、加载期逐字节复核）。解析用的字节必须就是冻结
        // 快照里将被发布的字节，读清单与冻结之间被改写即 fail closed。
        if (!snapshot.Paths.Contains(ManifestFileName, StringComparer.Ordinal)
            || !snapshot.ReadBytes(ManifestFileName).AsSpan().SequenceEqual(manifestBytes))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"manifest '{ManifestFileName}' changed while the package content was being frozen",
                manifest.PackageId);
        }

        var manifestDigest = PackageContent.ComputeManifestDigest(manifestBytes);

        // 冻结 digest 复核：清单若声明 digest，必须与计算值逐字符相等。
        if (manifest.Digest is { } declared && !string.Equals(declared, digest, StringComparison.Ordinal))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.DigestMismatch,
                $"manifest declares digest '{declared}' but frozen content digest is '{digest}'",
                manifest.PackageId);
        }

        var isBundle = string.Equals(manifest.Kind, "bundle", StringComparison.Ordinal);
        if (!isBundle)
        {
            // entry 必须存在于冻结内容中（快照相对路径用 POSIX '/'）。
            if (!snapshot.Paths.Contains(manifest.Entry, StringComparer.Ordinal))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.EntryMissing,
                    $"entry '{manifest.Entry}' is not present in the frozen package content",
                    manifest.PackageId);
            }
        }

        // assembly 与纯组合包都可声明 bundle；每个 patch 必须在同一冻结快照中存在。
        if (manifest.Bundle is { } bundle)
        {
            foreach (var patch in bundle.Patches)
            {
                if (!snapshot.Paths.Contains(patch, StringComparer.Ordinal))
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.EntryMissing,
                        $"bundle patch '{patch}' is not present in the frozen package content",
                        manifest.PackageId);
                }
            }
        }

        // ABI：宿主契约版本必须落在清单声明范围内。
        RequireAbi(manifest, SemVer.Parse(HostContractVersions.Cordis), SemVer.Parse(HostContractVersions.Longe));

        // replaces：Name 必须是存在且不受保护的内建 catalog name；With 必须是本包 catalog 项；
        // 同一 Name 或 With 只能出现一次（原位替换是一对一的）。
        var catalogNames = manifest.Catalog.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenWith = new HashSet<string>(StringComparer.Ordinal);
        foreach (var replacement in manifest.Replaces)
        {
            string? problem = null;
            if (builtinNameExists?.Invoke(replacement.Name) != true)
                problem = $"replaces target '{replacement.Name}' is not an existing builtin catalog name";
            else if (PluginProtection.IsProtected(replacement.Name))
                problem = $"replaces target '{replacement.Name}' is protected and cannot be replaced";
            else if (!catalogNames.Contains(replacement.With))
                problem = $"replacement plugin '{replacement.With}' is not a catalog name of this package";
            else if (!manifest.Catalog.Single(entry => entry.Name == replacement.With).AutoMount)
                problem = $"replacement plugin '{replacement.With}' cannot declare autoMount: false";
            else if (!seenNames.Add(replacement.Name) || !seenWith.Add(replacement.With))
                problem = $"replaces entry '{replacement.Name}' -> '{replacement.With}' is duplicated";

            if (problem is not null)
            {
                throw new PackageAdmissionException(PackageAdmissionCodes.ReplacesInvalid, problem, manifest.PackageId);
            }
        }

        // icon 声明随包发布：与 meta 读者同一组约束（相对路径、扩展名白名单、
        // realpath 留在包目录、≤256 KiB）在准入期 fail closed，避免装完后才在
        // 面板发现坏图标。
        if (manifest.Icon is { } icon)
        {
            _ = PluginMeta.ReadIcon(icon, manifestPath);
        }

        // K58：per-catalog icon/locale 与包级同一准入口径——icon 走同一份 ReadIcon
        // （形状 + realpath 留包内 + ≤256 KiB）；locale 必须是包内已存在的目录。
        var ownedPackageRoot = Path.GetFullPath(Path.GetDirectoryName(manifestPath)!)
            + Path.DirectorySeparatorChar;
        foreach (var catalogEntry in manifest.Catalog)
        {
            if (catalogEntry.Icon is { } catalogIcon)
            {
                _ = PluginMeta.ReadIcon(catalogIcon, manifestPath);
            }

            if (catalogEntry.Locale is { } catalogLocale)
            {
                var localeDir = Path.GetFullPath(Path.Combine(ownedPackageRoot, catalogLocale));
                if (!localeDir.StartsWith(ownedPackageRoot, StringComparison.Ordinal)
                    || !Directory.Exists(localeDir))
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ContentInvalid,
                        $"catalog name '{catalogEntry.Name}' locale '{catalogLocale}' does not resolve to a directory inside the package",
                        manifest.PackageId);
                }
            }
        }

        // catalog name 前缀/字符集（已在 ParseManifest 校验，此处再确认遮蔽）。
        foreach (var entry in manifest.Catalog)
        {
            if (builtinNameExists?.Invoke(entry.Name) == true)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.NameShadowsBuiltin,
                    $"catalog name '{entry.Name}' shadows an existing builtin plugin row",
                    manifest.PackageId);
            }
        }

        // #1272：静态远征蓝图模板与只读数据源预设在准入期从冻结快照一并核验（路径留包内、≤256 KiB、
        // sha256 严格匹配、封闭 schema 与禁止可执行/凭据字段），阻止不合格静态贡献安装入库，同时避免 TOCTOU 重读。
        if (manifest.BlueprintTemplates.Count > 0 || manifest.SensorPresets.Count > 0)
        {
            _ = PluginExpeditionCatalog.LoadPackage(snapshot, manifest);
        }

        return new AdmittedPackage(manifest, digest, manifestDigest, snapshot);
    }

    private static bool ParseAutoMount(JsonElement value, string packageId, string name)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"catalog name '{name}' autoMount must be a boolean",
                packageId),
        };
    }

    private static PluginPackageManifest Validate(PluginPackageManifestWire wire)
    {
        var packageId = RequireField(wire.PackageId, "packageId", null);
        if (!IsValidPackageId(packageId))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.InvalidPackageId,
                $"packageId '{packageId}' must be reverse-DNS: >=2 lowercase segments, each [a-z0-9] with internal '-'",
                packageId);
        }

        var versionText = RequireField(wire.Version, "version", packageId);
        if (!SemVer.TryParse(versionText, out var version))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.InvalidVersion,
                $"version '{versionText}' is not valid SemVer 2.0",
                packageId);
        }

        var kind = RequireField(wire.Kind, "kind", packageId);
        var isAssembly = string.Equals(kind, "assembly", StringComparison.Ordinal);
        var isBundle = string.Equals(kind, "bundle", StringComparison.Ordinal);
        if (!isAssembly && !isBundle)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.KindUnsupported,
                $"kind '{kind}' is unsupported; expected 'assembly' or 'bundle'",
                packageId);
        }

        // assembly：entry 为包内 DLL；bundle（纯组合包）：entry 可缺席（patch 是唯一提供物）。
        string entry;
        if (isAssembly)
        {
            entry = RequireField(wire.Entry, "entry", packageId);
            if (!IsValidEntryPath(entry))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"entry '{entry}' must be a relative POSIX path with '/' separators, no '..' and not absolute",
                    packageId);
            }
        }
        else
        {
            entry = wire.Entry is { } bundleEntry && IsValidEntryPath(bundleEntry)
                ? bundleEntry
                : wire.Entry is null ? string.Empty
                    : throw new PackageAdmissionException(
                        PackageAdmissionCodes.ManifestInvalid,
                        $"entry '{wire.Entry}' must be a relative POSIX path with '/' separators, no '..' and not absolute",
                        packageId);
        }

        if (wire.Abi is null)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                "manifest is missing required field 'abi'",
                packageId);
        }

        var cordisText = RequireField(wire.Abi.Cordis, "abi.cordis", packageId);
        var longeText = RequireField(wire.Abi.Longe, "abi.longe", packageId);
        if (!SemVerRange.TryParse(cordisText, out var cordisRange) || cordisRange is null)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"abi.cordis '{cordisText}' is not a valid version range",
                packageId);
        }

        if (!SemVerRange.TryParse(longeText, out var longeRange) || longeRange is null)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"abi.longe '{longeText}' is not a valid version range",
                packageId);
        }

        // assembly：catalog ≥1；bundle：catalog 可空（patch 提供组合行，无插件注册项）。
        if (isAssembly && (wire.Catalog is null || wire.Catalog.Count == 0))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                "manifest catalog must contain at least one entry",
                packageId);
        }

        // catalog name = packageId + "." + 后缀，而 plugin name 必须字母开头：贡献 catalog 的包
        // （assembly 恒是）其 packageId 必须字母开头，否则在这里指名 packageId，而不是让每个
        // catalog name 以误导性的 INVALID_PLUGIN_NAME 失败。
        if (wire.Catalog is { Count: > 0 } && packageId[0] is < 'a' or > 'z')
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.InvalidPackageId,
                $"packageId '{packageId}' must start with a letter [a-z] because its catalog names are prefixed with it",
                packageId);
        }

        var catalog = new List<PluginCatalogEntry>(wire.Catalog?.Count ?? 0);
        foreach (var catalogWire in wire.Catalog ?? (IReadOnlyList<ManifestCatalogWire>)[])
        {
            var name = RequireField(catalogWire.Name, "catalog[].name", packageId);
            if (!name.StartsWith(packageId + ".", StringComparison.Ordinal))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.InvalidPluginName,
                    $"catalog name '{name}' must be prefixed with '{packageId}.'",
                    packageId);
            }

            if (!IsValidPluginName(name))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.InvalidPluginName,
                    $"catalog name '{name}' violates the plugin name charset ^[a-z][a-z0-9_.-]{{0,127}}$",
                    packageId);
            }

            // K58：per-catalog icon 与包级 icon 同一形状（相对路径 + 扩展名白名单，
            // realpath/大小在准入期按包级同口径复核）；locale 是包内相对目录。
            if (catalogWire.Icon is { } catalogIcon)
            {
                PluginMeta.CheckIconForm(catalogIcon, ManifestFileName);
            }

            if (catalogWire.Locale is { } catalogLocale && !IsValidEntryPath(catalogLocale))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"catalog name '{name}' locale '{catalogLocale}' must be a relative POSIX path with '/' separators, no '..' and not absolute",
                    packageId);
            }

            catalog.Add(new PluginCatalogEntry(
                name,
                catalogWire.Type,
                catalogWire.ConfigType,
                catalogWire.ConfigSchema,
                catalogWire.Description,
                catalogWire.Icon,
                catalogWire.Locale,
                ParseAutoMount(catalogWire.AutoMount, packageId, name)));
        }

        var replacements = new List<PluginReplacement>();
        if (wire.Replaces is not null)
        {
            foreach (var item in wire.Replaces)
            {
                replacements.Add(ParseReplacement(item, packageId));
            }
        }

        if (wire.Digest is { } digest && !IsValidDigest(digest))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.DigestMismatch,
                $"digest '{digest}' must be 'sha256:' followed by 64 lowercase hex characters",
                packageId);
        }

        // bundle 声明解析；kind:bundle 的必需性检查推迟到静态资源（themes/blueprintTemplates/sensorPresets）
        // 解析完成后统一判定：纯数据静态资源 bundle 可不带 bundle patches。
        PluginBundleDeclaration? bundle = null;
        if (wire.Bundle is { } bundleWire)
        {
            var bundleName = RequireField(bundleWire.Name, "bundle.name", packageId);
            var patches = bundleWire.Patches ?? [];
            if (patches.Count == 0)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    "bundle declaration must list at least one patch path",
                    packageId);
            }

            foreach (var patch in patches)
            {
                if (!IsValidEntryPath(patch))
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ManifestInvalid,
                        $"bundle patch '{patch}' must be a relative POSIX path with '/' separators, no '..' and not absolute",
                        packageId);
                }
            }

            bundle = new PluginBundleDeclaration(
                bundleName,
                bundleWire.Description,
                patches,
                bundleWire.Optional);
        }

        if (wire.Icon is not null && wire.Icon.Trim().Length == 0)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                "icon must be a non-empty string",
                packageId);
        }

        // 形状（相对路径、扩展名白名单）在解析期 fail closed；文件级校验在 AdmitAsync。
        if (wire.Icon is { } iconValue) PluginMeta.CheckIconForm(iconValue, ManifestFileName);

        // 能力声明（v0.24 #462）：形状校验在这里做（裸词、prefix:value 或规范 http 源 token，
        // 非空、无空白），语义核对（检测 ⊆ 声明）由演化侧能力扫描器完成。
        var capabilities = wire.Capabilities;
        if (capabilities is not null)
        {
            foreach (var capability in capabilities)
            {
                if (!IsAdmissibleCapabilityShape(capability))
                {
                    var suggestion = capability is null
                        ? null
                        : CapabilityVocabulary.SuggestHttpCapability(capability);
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ManifestInvalid,
                        suggestion is null
                            ? $"capability '{capability}' is malformed (expect bare word, prefix:value or http:<scheme>://<host>:<port>)"
                            : $"capability '{capability}' is malformed (expect bare word, prefix:value or http:<scheme>://<host>:<port>); use '{suggestion}'",
                        packageId);
                }
            }
        }

        // 静态主题声明（#685）：形状校验在准入期（id 字符集/相对路径/.json 后缀/
        // sha256 digest 格式/包内 id 唯一）；文件存在性、内容与 digest 核验在
        // PluginThemeCatalog 的静态读取阶段完成，不执行插件代码。
        var themes = new List<PluginThemeDeclaration>(wire.Themes?.Count ?? 0);
        if (wire.Themes is { } themeWires)
        {
            var seenThemeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var themeWire in themeWires)
            {
                var themeId = RequireField(themeWire.Id, "themes[].id", packageId);
                if (!System.Text.RegularExpressions.Regex.IsMatch(themeId, @"^[a-z][a-z0-9-]{0,63}$"))
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ManifestInvalid,
                        $"theme id '{themeId}' violates the theme id charset ^[a-z][a-z0-9-]{{0,63}}$",
                        packageId);
                }

                var themeFile = RequireField(themeWire.File, "themes[].file", packageId);
                if (!IsValidEntryPath(themeFile) || !themeFile.EndsWith(".json", StringComparison.Ordinal))
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ManifestInvalid,
                        $"theme file '{themeFile}' must be a relative POSIX path with '/' separators, no '..' and end in .json",
                        packageId);
                }

                var themeDigest = RequireField(themeWire.Digest, "themes[].digest", packageId);
                if (!themeDigest.StartsWith("sha256:", StringComparison.Ordinal)
                    || themeDigest.Length != 71
                    || !themeDigest[7..].All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ManifestInvalid,
                        $"theme digest '{themeDigest}' must be sha256:<64-hex-lowercase>",
                        packageId);
                }

                if (!seenThemeIds.Add(themeId))
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ManifestInvalid,
                        $"theme id '{themeId}' is declared twice in manifest",
                        packageId);
                }

                themes.Add(new PluginThemeDeclaration(themeId, themeFile, themeDigest));
            }
        }

        // #1272：静态远征蓝图模板声明（形状/前缀/sha256 在解析期校验，内容与 digest 核验在 LoadPackageAsync）。
        var blueprintTemplates = ParseBlueprintTemplates(wire.BlueprintTemplates, packageId);

        // #1272：静态远征数据源预设声明（形状/前缀/sha256 在解析期校验，内容与无凭据核验在 LoadPackageAsync）。
        var sensorPresets = ParseSensorPresets(wire.SensorPresets, packageId);

        var hasStaticResources = themes.Count > 0 || blueprintTemplates.Count > 0 || sensorPresets.Count > 0;
        if (isBundle && bundle is null && !hasStaticResources)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                "kind 'bundle' requires a 'bundle' declaration or at least one static resource contribution ('themes', 'blueprintTemplates', or 'sensorPresets')",
                packageId);
        }

        return new PluginPackageManifest(
            packageId,
            version,
            kind,
            entry,
            new PluginAbiRange(cordisRange, longeRange),
            catalog,
            replacements,
            wire.Digest,
            bundle,
            wire.DisplayName,
            wire.Description,
            wire.Category,
            wire.Icon,
            capabilities,
            themes,
            ParseDependencies(wire.Requires, "requires", packageId),
            ParseDependencies(wire.Enhances, "enhances", packageId),
            blueprintTemplates,
            sensorPresets);
    }

    private static IReadOnlyList<PluginBlueprintTemplateDeclaration> ParseBlueprintTemplates(
        IReadOnlyList<ManifestBlueprintTemplateWire>? items,
        string packageId)
    {
        if (items is null || items.Count == 0)
        {
            return [];
        }

        var result = new List<PluginBlueprintTemplateDeclaration>(items.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    "blueprintTemplates contains a null entry",
                    packageId);
            }

            var (id, file, sha256) = ParseStaticContributionHeader(
                item.Id, item.File, item.Sha256, "blueprintTemplates", "blueprint template", seenIds, packageId);
            var kind = RequireField(item.Kind, "blueprintTemplates[].kind", packageId);
            if (kind is not ("building" or "pet" or "crop"))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"blueprintTemplates[].kind '{kind}' must be 'building', 'pet', or 'crop'",
                    packageId);
            }

            result.Add(new PluginBlueprintTemplateDeclaration(id, kind, file, sha256));
        }

        return result;
    }

    private static IReadOnlyList<PluginSensorPresetDeclaration> ParseSensorPresets(
        IReadOnlyList<ManifestSensorPresetWire>? items,
        string packageId)
    {
        if (items is null || items.Count == 0)
        {
            return [];
        }

        var result = new List<PluginSensorPresetDeclaration>(items.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    "sensorPresets contains a null entry",
                    packageId);
            }

            var (id, file, sha256) = ParseStaticContributionHeader(
                item.Id, item.File, item.Sha256, "sensorPresets", "sensor preset", seenIds, packageId);
            result.Add(new PluginSensorPresetDeclaration(id, file, sha256));
        }

        return result;
    }

    private static (string Id, string File, string Sha256) ParseStaticContributionHeader(
        string? rawId,
        string? rawFile,
        string? rawSha256,
        string arrayField,
        string label,
        HashSet<string> seenIds,
        string packageId)
    {
        var id = RequireField(rawId, $"{arrayField}[].id", packageId);
        if (!IsValidPackageId(id) || !id.StartsWith(packageId + ".", StringComparison.Ordinal))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{arrayField}[].id '{id}' must be a valid lowercase reverse-DNS id prefixed with '{packageId}.'",
                packageId);
        }

        if (!seenIds.Add(id))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{label} id '{id}' is declared twice in manifest",
                packageId);
        }

        var file = RequireField(rawFile, $"{arrayField}[].file", packageId);
        if (!IsValidEntryPath(file))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{label} file '{file}' must be a relative POSIX path with '/' separators, no '..' and not absolute",
                packageId);
        }

        var rawSha = RequireField(rawSha256, $"{arrayField}[].sha256", packageId);
        if (!TryNormalizeSha256(rawSha, out var sha256))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{label} sha256 '{rawSha}' must be sha256:<64-hex-lowercase> or <64-hex-lowercase>",
                packageId);
        }

        return (id, file, sha256);
    }

    /// <summary>解析 requires/enhances 数组：反向域名 id 合法 + 自依赖/重复拒绝 +
    /// SemVer range 可解析，全部 fail-closed 为 <see cref="PackageAdmissionException"/>。</summary>
    private static IReadOnlyList<PluginPackageDependency> ParseDependencies(
        IReadOnlyList<ManifestDependencyWire>? items, string field, string packageId)
    {
        if (items is null)
        {
            return [];
        }

        var result = new List<PluginPackageDependency>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"{field} contains a null dependency entry",
                    packageId);
            }
            var dependencyId = RequireField(item.PackageId, $"{field}[].packageId", packageId);
            if (!IsValidPackageId(dependencyId))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"{field} entry '{dependencyId}' is not a valid reverse-DNS package id",
                    packageId);
            }
            if (string.Equals(dependencyId, packageId, StringComparison.Ordinal))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"{field} entry '{dependencyId}' cannot depend on the package itself",
                    packageId);
            }
            if (!seen.Add(dependencyId))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"{field} entry '{dependencyId}' is duplicated",
                    packageId);
            }
            if (item.VersionRange is { } range
                && (!SemVerRange.TryParse(range, out var parsed) || parsed is null))
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ManifestInvalid,
                    $"{field} entry '{dependencyId}' has invalid versionRange '{range}'",
                    packageId);
            }
            result.Add(new PluginPackageDependency(dependencyId, item.VersionRange, item.Note));
        }
        return result;
    }

    private static PluginReplacement ParseReplacement(System.Text.Json.JsonElement item, string packageId)
    {
        switch (item.ValueKind)
        {
            case System.Text.Json.JsonValueKind.String:
                {
                    var name = item.GetString();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        throw new PackageAdmissionException(PackageAdmissionCodes.ReplacesInvalid, "replaces entries cannot be blank", packageId);
                    }

                    return new PluginReplacement(name, packageId + "." + name);
                }

            case System.Text.Json.JsonValueKind.Object:
                {
                    string? name = null;
                    string? with = null;
                    foreach (var property in item.EnumerateObject())
                    {
                        switch (property.Name)
                        {
                            case "name" when property.Value.ValueKind == System.Text.Json.JsonValueKind.String:
                                name = property.Value.GetString();
                                break;
                            case "with" when property.Value.ValueKind == System.Text.Json.JsonValueKind.String:
                                with = property.Value.GetString();
                                break;
                            default:
                                throw new PackageAdmissionException(
                                    PackageAdmissionCodes.ReplacesInvalid,
                                    $"replaces object has unexpected or non-string field '{property.Name}'",
                                    packageId);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(with))
                    {
                        throw new PackageAdmissionException(
                            PackageAdmissionCodes.ReplacesInvalid,
                            "replaces object requires non-blank 'name' and 'with'",
                            packageId);
                    }

                    return new PluginReplacement(name, with);
                }

            default:
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ReplacesInvalid,
                    "replaces entries must be a builtin name string or a { name, with } object",
                    packageId);
        }
    }

    private static LocalContentSnapshot ExcludeManifest(LocalContentSnapshot snapshot)
    {
        // 派生一个不含 longe-plugin.json 的 payload 快照，用于计算不自引用的权威 digest。
        var payload = new List<KeyValuePair<string, byte[]>>(snapshot.Paths.Count);
        foreach (var path in snapshot.Paths)
        {
            if (string.Equals(path, ManifestFileName, StringComparison.Ordinal))
            {
                continue;
            }

            payload.Add(new KeyValuePair<string, byte[]>(path, snapshot.ReadBytes(path)));
        }

        return LocalContentSnapshot.FromFiles(payload);
    }

    private static string RequireField(string? value, string field, string? packageId)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"manifest is missing required field '{field}'",
                packageId);
        }

        return value;
    }

    private static bool IsValidPackageId(string packageId)
    {
        if (packageId.Length is 0 or > PackageIdMaxLength)
        {
            return false;
        }

        var segments = packageId.Split('.');
        if (segments.Length < 2)
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment[0] == '-' || segment[^1] == '-')
            {
                return false;
            }

            foreach (var ch in segment)
            {
                var ok = ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-';
                if (!ok)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsValidPluginName(string name)
    {
        // ^[a-z][a-z0-9_.-]{0,127}$
        if (name.Length is 0 or > PluginNameMaxLength)
        {
            return false;
        }

        if (name[0] is < 'a' or > 'z')
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            var ch = name[i];
            var ok = ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 清单能力声明的形状准入：非空、无空白，且是规范 http 源 token
    /// （<see cref="CapabilityVocabulary.TryParseHttpOrigin"/>：#1100 的
    /// <c>http:&lt;scheme&gt;://&lt;host&gt;:&lt;port&gt;</c> 含 <c>://</c> 与 IPv6 方括号，超出通用字符集，
    /// 只按规范拼写放行），或全部由 ASCII 字母数字与 <c>. - _ :</c> 组成（裸词或 prefix:value）。
    /// 旧 <c>http:&lt;host&gt;</c> 仍落在通用字符集内，由能力扫描器告警并忽略，运行时不生效。
    /// </summary>
    private static bool IsAdmissibleCapabilityShape(string? capability)
    {
        if (string.IsNullOrWhiteSpace(capability) || capability.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (CapabilityVocabulary.TryParseHttpOrigin(capability, out _, out _, out _))
        {
            return true;
        }

        return capability.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':');
    }

    internal static bool IsValidEntryPath(string entry)
    {
        if (entry.Length == 0 || entry.StartsWith('/') || entry.Contains('\\'))
        {
            return false;
        }

        // 拒绝 Windows 盘符绝对路径。
        if (entry.Length >= 2 && char.IsAsciiLetter(entry[0]) && entry[1] == ':')
        {
            return false;
        }

        foreach (var segment in entry.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryNormalizeSha256(
        string? value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        const string prefix = "sha256:";
        var hasPrefix = value.StartsWith(prefix, StringComparison.Ordinal);
        var hex = hasPrefix ? value.AsSpan(prefix.Length) : value.AsSpan();
        if (hex.Length != 64)
        {
            return false;
        }

        foreach (var ch in hex)
        {
            var ok = ch is (>= '0' and <= '9') or (>= 'a' and <= 'f');
            if (!ok)
            {
                return false;
            }
        }

        normalized = hasPrefix ? value : string.Concat(prefix, value);
        return true;
    }

    private static bool IsValidDigest(string digest)
    {
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var hex = digest.AsSpan(prefix.Length);
        if (hex.Length != 64)
        {
            return false;
        }

        foreach (var ch in hex)
        {
            var ok = ch is (>= '0' and <= '9') or (>= 'a' and <= 'f');
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>准入通过的包：校验后的清单、权威内容 digest（<c>sha256:…</c>）与冻结内容快照。</summary>
/// <param name="Manifest">校验后的清单模型。</param>
/// <param name="Digest">权威内容 digest（<c>sha256:</c> + payload 整树摘要，排除 <c>longe-plugin.json</c> 自身，不自引用）。</param>
/// <param name="ManifestDigest">清单原始字节 digest（<c>sha256:</c> + 64 位小写 hex），与权威 digest 一起写进 lock，
/// 使 entry / catalog / replaces / abi / bundle / capabilities 等清单字段同样受加载期复核。</param>
/// <param name="Content">冻结的完整内容快照（含清单）。</param>
public sealed record AdmittedPackage(
    PluginPackageManifest Manifest,
    string Digest,
    string ManifestDigest,
    LocalContentSnapshot Content);
