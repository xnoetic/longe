using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Cordis.Loader;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.PluginPackages;

/// <summary>
/// 上游 <c>PluginLocalizedMeta</c>：<c>locale/&lt;lang&gt;.json</c> 与 <c>longe-plugin.json</c>
/// 顶层 <c>icon</c> 读出的显示元数据与诊断。<see cref="Title"/>/<see cref="Description"/>
/// 是上游 <c>LocalizedText</c> 的 wire 形状——字符串字面量或
/// <c>{en:&lt;回退&gt;, &lt;lang&gt;:&lt;译文&gt;}</c> 映射。
/// </summary>
public sealed record PluginLocalizedMeta
{
    /// <summary>显示标题；缺席保留消费方的技术名回退。</summary>
    public JsonNode? Title { get; init; }

    /// <summary>显示简介；缺席即无描述（不回退清单字段）。</summary>
    public JsonNode? Description { get; init; }

    /// <summary>清单 icon 文件读成的 base64 data URL。</summary>
    public string? Icon { get; init; }

    /// <summary>本地元数据诊断原样文本；包仍可管理。</summary>
    public string? Error { get; init; }

    /// <summary>投成 wire <c>meta</c> 值；四字段全空时为 <see langword="null"/>（meta 整字段缺席）。</summary>
    public JsonObject? ToJsonObject()
    {
        var result = new JsonObject();
        if (Title is not null) result["title"] = Title.DeepClone();
        if (Description is not null) result["description"] = Description.DeepClone();
        if (Icon is not null) result["icon"] = Icon;
        if (Error is not null) result["error"] = Error;
        return result.Count == 0 ? null : result;
    }
}

/// <summary>
/// 上游 <c>readPluginMeta</c>（app-boot/src/package-meta.ts）的 Longe 版：不装载、不激活
/// 插件地直读包目录的显示元数据。差异点：上游走 Node ESM resolver 定位资源，Longe 的包
/// 目录由安装锁钉死为 <c>plugins/&lt;packageId&gt;/&lt;version&gt;</c>，直接按目录读；
/// <c>locale/</c> 缺失或缺 <c>en.json</c> 锚即无语言字典。
/// </summary>
public static class PluginMeta
{
    /// <summary>icon 文件准入的字节上限（256 KiB）。</summary>
    internal const int MaxIconBytes = 256 * 1024;

    private static readonly Regex LanguageId = new(
        @"^[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*$", RegexOptions.CultureInvariant);

    private static readonly Regex UriScheme = new(
        @"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant);

    // 上游按 extname(icon).toLowerCase() 查表：扩展名大小写不敏感（icon.PNG 即 image/png）。
    private static readonly IReadOnlyDictionary<string, string> IconMediaTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".svg"] = "image/svg+xml",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".webp"] = "image/webp",
        };

    private sealed record DisplayFields(string? Title, string? Description);

    /// <summary>
    /// 读一个已发布包目录的显示元数据。<paramref name="specifier"/> 是请求方的完整模块名
    /// （catalog name 或 bundle wire 名，充当 title 的最终回退）；<paramref name="packageId"/>
    /// 是「包名」回退（当模块没有自己的 catalog <c>description</c> 时）。
    /// </summary>
    /// <returns>字段与诊断；全部为 <see langword="null"/> 时返回 <see langword="null"/>。</returns>
    public static PluginLocalizedMeta? ReadPackageMeta(string specifier, string packageDir, string packageId)
    {
        ArgumentException.ThrowIfNullOrEmpty(specifier);
        ArgumentException.ThrowIfNullOrEmpty(packageDir);
        ArgumentException.ThrowIfNullOrEmpty(packageId);

        try
        {
            var manifestPath = Path.Combine(packageDir, PackageAdmission.ManifestFileName);
            var manifest = File.Exists(manifestPath) ? ReadObject(manifestPath) : null;
            // K58：包根 specifier（packageId、bundle 名、单 catalog 包唯一行、或不在
            // catalog 里的行）读包级 icon/locale；多 catalog 包的其他行只读
            // per-catalog icon/locale 与自身 catalog description——不继承包图标。
            var root = IsPackageRootSpecifier(manifest, specifier, packageId);
            var catalogRow = root ? null : CatalogRow(manifest, specifier);
            var dictionaries = root
                ? DictionariesOf(packageDir, specifier)
                : catalogRow?["locale"]?.GetValue<string>() is { } localeSubdir
                    ? DictionariesOf(packageDir, specifier, OwnedSubdir(packageDir, localeSubdir, specifier))
                    : [];
            // 回退链：catalog 条目的 description（模块自身声明的展示语）→ 包名。
            var fallback = FallbackText(CatalogDescription(manifest, specifier)) ?? packageId;
            var title = LocalizedText(fields => fields.Title, dictionaries, fallback, specifier);
            var description = LocalizedText(fields => fields.Description, dictionaries, null, string.Empty);
            string? icon;
            try
            {
                var iconField = root
                    ? manifest?["icon"]
                    : catalogRow?["icon"];
                icon = iconField is null ? null : ReadIcon(TextOf(iconField, $"{manifestPath}: icon"), manifestPath);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // 上游：icon 失败保留 display text，只报 error。
                return new PluginLocalizedMeta
                {
                    Title = title,
                    Description = description,
                    Error = $"Plugin metadata for {specifier}: {error.Message}",
                };
            }
            if (title is null && description is null && icon is null) return null;
            return new PluginLocalizedMeta { Title = title, Description = description, Icon = icon };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new PluginLocalizedMeta { Error = $"Plugin metadata for {specifier}: {error.Message}" };
        }
    }

    /// <summary>
    /// 内建行的 meta 投影：<c>WorkbenchCatalogMetadata</c> 静态表登记的条目投成
    /// <c>{title, description}</c>（title 回退链 DisplayName → Description → 完整模块名）；
    /// 未登记的条目返回 <see langword="null"/>。
    /// </summary>
    public static PluginLocalizedMeta? BuiltinMeta(string moduleName, PluginCatalogMetadata? metadata)
    {
        ArgumentException.ThrowIfNullOrEmpty(moduleName);
        if (metadata is null) return null;
        var title = !string.IsNullOrEmpty(metadata.DisplayName) ? metadata.DisplayName
            : !string.IsNullOrEmpty(metadata.Description) ? metadata.Description : moduleName;
        return new PluginLocalizedMeta
        {
            Title = JsonValue.Create(title),
            Description = string.IsNullOrEmpty(metadata.Description) ? null : JsonValue.Create(metadata.Description),
        };
    }

    /// <summary>icon 字段的形状校验（相对路径、大小写不敏感的扩展名白名单）——解析清单与准入共用。</summary>
    internal static void CheckIconForm(string icon, string manifestPath)
    {
        if (Path.IsPathRooted(icon) || Path.IsPathFullyQualified(icon) || UriScheme.IsMatch(icon))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{manifestPath}: icon must be a relative file path");
        }

        if (!IconMediaTypes.ContainsKey(Path.GetExtension(icon)))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ManifestInvalid,
                $"{manifestPath}: icon must be SVG, PNG, JPEG, or WebP");
        }
    }

    /// <summary>
    /// 清单 <c>icon</c> 校验并读成 data URL：<see cref="CheckIconForm"/> 的形状约束加上
    /// realpath 后仍在清单目录内、常规文件且 ≤256 KiB——准入与 meta 读者共用同一组
    /// 约束，违规一律 <see cref="PackageAdmissionException"/>。realpath 本身失败（文件缺失、
    /// 父段不是目录、链接环、无搜索权限、路径含 NUL）同样是 <see cref="PackageAdmissionCodes.ContentInvalid"/>：
    /// 底层诊断（含路径）留在文本里，原异常作 inner。
    /// </summary>
    public static string? ReadIcon(string? icon, string manifestPath)
    {
        if (icon is null) return null;
        CheckIconForm(icon, manifestPath);
        var mediaType = IconMediaTypes[Path.GetExtension(icon)];
        string directory;
        string file;
        try
        {
            directory = RealPathOf(Path.GetDirectoryName(manifestPath)!);
            file = RealPathOf(Path.Combine(directory, icon.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 上游 realpathSync 的失败只进 meta.error；准入期也走这里，必须按准入契约
            // fail closed——调用方只 catch PackageAdmissionException。
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{manifestPath}: icon cannot be resolved: {error.Message}",
                innerException: error);
        }

        var local = Path.GetRelativePath(directory, file);
        if (local == ".."
            || local.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || local.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(local))
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{manifestPath}: icon must remain inside its manifest directory");
        }

        var info = new FileInfo(file);
        if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{manifestPath}: icon must be a regular file");
        }

        if (info.Length > MaxIconBytes)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{manifestPath}: icon exceeds 256 KiB");
        }

        var bytes = File.ReadAllBytes(file);
        if (bytes.Length > MaxIconBytes)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{manifestPath}: icon exceeds 256 KiB");
        }

        if (string.Equals(Path.GetExtension(file), ".svg", StringComparison.OrdinalIgnoreCase))
        {
            ValidateSvgContent(bytes, $"{manifestPath}: icon");
        }

        return $"data:{mediaType};base64,{Convert.ToBase64String(bytes)}";
    }

    private static readonly HashSet<string> AllowedSvgElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "svg", "g", "path", "circle", "ellipse", "line", "polyline", "polygon", "rect",
        "title", "desc", "defs", "symbol", "use", "clipPath", "mask",
        "linearGradient", "radialGradient", "stop"
    };

    private static readonly Regex SvgUrlOpenRegex = new(@"url\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SvgUrlRegex = new(@"url\s*\(\s*([^)]*)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DisallowedCssFunctionsRegex = new(
        @"(?<![a-zA-Z0-9_\-])(?:image-set|-webkit-image-set|cross-fade|-webkit-cross-fade|image|src|element|-moz-element)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsValidLocalFragmentId(string val)
    {
        return val.StartsWith('#')
            && val.Length > 1
            && !val.Contains('/')
            && !val.Contains('\\')
            && !val.Contains(':')
            && !val.Contains(' ')
            && !val.Contains('(')
            && !val.Contains(')')
            && !val.Contains(';')
            && !val.Contains('@');
    }

    /// <summary>
    /// SVG 图标内容安全校验：必须是合法良好形式的 XML，根元素为 &lt;svg&gt;，
    /// 严格遵循元素白名单，严禁包含外链资源、脚本、位图、样式引入、内联事件处理器或危险 URI。
    /// </summary>
    internal static void ValidateSvgContent(byte[] bytes, string contextDescription)
    {
        if (bytes == null || bytes.Length == 0)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{contextDescription}: SVG content is empty");
        }

        using var stream = new MemoryStream(bytes);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            Async = false,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = 500_000,
        };

        try
        {
            using var reader = XmlReader.Create(stream, settings);
            bool rootFound = false;

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction)
                {
                    throw new PackageAdmissionException(
                        PackageAdmissionCodes.ContentInvalid,
                        $"{contextDescription}: processing instructions (<?{reader.Name} ...?>) are forbidden");
                }

                if (reader.NodeType == XmlNodeType.Element)
                {
                    var localName = reader.LocalName;

                    if (!rootFound)
                    {
                        if (!string.Equals(localName, "svg", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new PackageAdmissionException(
                                PackageAdmissionCodes.ContentInvalid,
                                $"{contextDescription}: root element must be <svg>, found <{localName}>");
                        }
                        rootFound = true;
                    }

                    // 元素白名单校验
                    if (!AllowedSvgElements.Contains(localName))
                    {
                        throw new PackageAdmissionException(
                            PackageAdmissionCodes.ContentInvalid,
                            $"{contextDescription}: disallowed SVG element <{localName}>");
                    }

                    // 检查所有属性
                    if (reader.HasAttributes)
                    {
                        while (reader.MoveToNextAttribute())
                        {
                            var attrName = reader.LocalName;
                            var attrValue = reader.Value;

                            // 拒绝任何属性值里出现反斜杠 '\'（防止 CSS 转义绕过）
                            if (attrValue.Contains('\\'))
                            {
                                throw new PackageAdmissionException(
                                    PackageAdmissionCodes.ContentInvalid,
                                    $"{contextDescription}: backslash '\\' is forbidden in attribute '{attrName}' on <{localName}>");
                            }

                            // 拒绝所有内联事件处理器 (例如 onload, onclick, onerror 等)
                            if (attrName.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                            {
                                throw new PackageAdmissionException(
                                    PackageAdmissionCodes.ContentInvalid,
                                    $"{contextDescription}: disallowed event attribute '{attrName}' on <{localName}>");
                            }

                            // 拒绝不经 url() 的 CSS/资源函数调用
                            if (DisallowedCssFunctionsRegex.IsMatch(attrValue))
                            {
                                throw new PackageAdmissionException(
                                    PackageAdmissionCodes.ContentInvalid,
                                    $"{contextDescription}: attribute '{attrName}' on <{localName}> contains disallowed CSS/resource function call: '{attrValue}'");
                            }

                            // href / xlink:href 只允许同文档片段 #id
                            if (string.Equals(attrName, "href", StringComparison.OrdinalIgnoreCase))
                            {
                                var trimmed = attrValue.Trim();
                                if (!IsValidLocalFragmentId(trimmed))
                                {
                                    throw new PackageAdmissionException(
                                        PackageAdmissionCodes.ContentInvalid,
                                        $"{contextDescription}: attribute '{attrName}' on <{localName}> must only reference a local fragment (#id), found '{attrValue}'");
                                }
                            }
                            else if (string.Equals(attrName, "src", StringComparison.OrdinalIgnoreCase))
                            {
                                var trimmed = attrValue.Trim();
                                if (!IsValidLocalFragmentId(trimmed))
                                {
                                    throw new PackageAdmissionException(
                                        PackageAdmissionCodes.ContentInvalid,
                                        $"{contextDescription}: attribute '{attrName}' on <{localName}> is disallowed: '{attrValue}'");
                                }
                            }

                            // 检查任何属性值里的 url(...)：只允许 url(#id)，且数量必须与 url( 完全匹配
                            var urlOpenCount = SvgUrlOpenRegex.Matches(attrValue).Count;
                            if (urlOpenCount > 0)
                            {
                                var matches = SvgUrlRegex.Matches(attrValue);
                                if (matches.Count != urlOpenCount)
                                {
                                    throw new PackageAdmissionException(
                                        PackageAdmissionCodes.ContentInvalid,
                                        $"{contextDescription}: attribute '{attrName}' on <{localName}> contains unclosed or malformed url() reference: '{attrValue}'");
                                }

                                foreach (Match match in matches)
                                {
                                    var target = match.Groups[1].Value.Trim().Trim('\'', '"').Trim();
                                    if (!IsValidLocalFragmentId(target))
                                    {
                                        throw new PackageAdmissionException(
                                            PackageAdmissionCodes.ContentInvalid,
                                            $"{contextDescription}: attribute '{attrName}' on <{localName}> contains invalid url() reference, only url(#id) is permitted: '{attrValue}'");
                                    }
                                }
                            }

                            // style 属性：额外检查 @import 与 expression(
                            if (string.Equals(attrName, "style", StringComparison.OrdinalIgnoreCase))
                            {
                                if (attrValue.IndexOf("@import", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    throw new PackageAdmissionException(
                                        PackageAdmissionCodes.ContentInvalid,
                                        $"{contextDescription}: @import is forbidden in style attribute on <{localName}>");
                                }

                                if (attrValue.IndexOf("expression(", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    throw new PackageAdmissionException(
                                        PackageAdmissionCodes.ContentInvalid,
                                        $"{contextDescription}: expression() is forbidden in style attribute on <{localName}>");
                                }
                            }
                        }
                        reader.MoveToElement();
                    }
                }
            }

            if (!rootFound)
            {
                throw new PackageAdmissionException(
                    PackageAdmissionCodes.ContentInvalid,
                    $"{contextDescription}: no <svg> root element found");
            }
        }
        catch (XmlException ex)
        {
            throw new PackageAdmissionException(
                PackageAdmissionCodes.ContentInvalid,
                $"{contextDescription}: malformed XML: {ex.Message}",
                innerException: ex);
        }
    }

    /// <summary>
    /// <c>locale/</c> 语言字典：<c>en.json</c> 为锚（缺席即无字典）；同目录每个
    /// <c>&lt;lang&gt;.json</c> 文件名必须是语言 id（大小写不敏感去重），文件是 JSON
    /// object，<c>meta.title</c>/<c>meta.description</c> 出现时必须非空。
    /// </summary>
    private static Dictionary<string, DisplayFields> DictionariesOf(
        string packageDir,
        string specifier,
        string localeSubdir = "locale")
    {
        var localeDir = Path.Combine(packageDir, localeSubdir);
        var dictionaries = new Dictionary<string, DisplayFields>(StringComparer.Ordinal);
        if (!File.Exists(Path.Combine(localeDir, "en.json"))) return dictionaries;
        foreach (var file in Directory.EnumerateFiles(localeDir, "*.json"))
        {
            var language = Path.GetFileNameWithoutExtension(file);
            var resource = $"{specifier}/locale/{language}.json";
            if (!LanguageId.IsMatch(language))
            {
                throw new InvalidDataException($"{resource} must use a language id as its filename");
            }

            var id = language.ToLowerInvariant();
            if (dictionaries.ContainsKey(id))
            {
                throw new InvalidDataException($"{resource} duplicates locale {id}");
            }

            var parsed = ReadObject(file);
            var meta = parsed["meta"] is null ? null : ObjectOf(parsed["meta"], $"{file}: meta");
            dictionaries[id] = new DisplayFields(
                TextOf(meta?["title"], $"{file}: meta.title"),
                TextOf(meta?["description"], $"{file}: meta.description"));
        }

        return dictionaries;
    }

    /// <summary>
    /// 上游 <c>localizedText</c>：某字段在所有语言里都缺席 → 回退字符串原样；
    /// 否则投成 <c>{en: 回退 ?? 最终回退, ...译文}</c>（en 文件条目覆盖 en 键）。
    /// </summary>
    private static JsonNode? LocalizedText(
        Func<DisplayFields, string?> field,
        IReadOnlyDictionary<string, DisplayFields> dictionaries,
        string? fallback,
        string finalFallback)
    {
        var entries = new List<KeyValuePair<string, string>>();
        foreach (var (language, fields) in dictionaries)
        {
            if (field(fields) is { } value) entries.Add(new KeyValuePair<string, string>(language, value));
        }

        if (entries.Count == 0)
        {
            return fallback is null ? null : JsonValue.Create(fallback);
        }

        var map = new JsonObject { ["en"] = fallback ?? finalFallback };
        foreach (var (language, value) in entries) map[language] = value;
        return map;
    }

    /// <summary>
    /// K58 包根判定：specifier 是包名 / bundle wire 名 / 单 catalog 包唯一行 / 不在
    /// catalog 里的名字 → 走包级资源；多 catalog 包内的其他 catalog 行走 per-catalog。
    /// </summary>
    private static bool IsPackageRootSpecifier(JsonObject? manifest, string specifier, string packageId)
    {
        if (string.Equals(specifier, packageId, StringComparison.Ordinal)) return true;
        if (manifest?["bundle"] is JsonObject bundle
            && string.Equals(bundle["name"]?.GetValue<string>(), specifier, StringComparison.Ordinal))
        {
            return true;
        }

        if (manifest?["catalog"] is not JsonArray catalog) return true;
        var hits = catalog.OfType<JsonObject>()
            .Where(row => string.Equals(row["name"]?.GetValue<string>(), specifier, StringComparison.Ordinal))
            .ToArray();
        return hits.Length == 0 || catalog.Count == 1;
    }

    /// <summary>manifest catalog 项里 name == specifier 的那一行。</summary>
    private static JsonObject? CatalogRow(JsonObject? manifest, string specifier)
    {
        if (manifest?["catalog"] is not JsonArray catalog) return null;
        return catalog.OfType<JsonObject>()
            .FirstOrDefault(row => string.Equals(row["name"]?.GetValue<string>(), specifier, StringComparison.Ordinal));
    }

    /// <summary>per-catalog locale 子目录：必须 realpath 落在包目录内，逃逸即 fail closed。</summary>
    private static string OwnedSubdir(string packageDir, string relative, string specifier)
    {
        var root = RealPathOf(packageDir) + Path.DirectorySeparatorChar;
        var dir = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!dir.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{specifier}/locale must resolve inside the package");
        }

        return dir;
    }

    /// <summary>manifest catalog 项中 name 与 specifier 相同的条目的 description。</summary>
    private static JsonNode? CatalogDescription(JsonObject? manifest, string specifier)
    {
        if (manifest?["catalog"] is not JsonArray catalog) return null;
        foreach (var entry in catalog)
        {
            if (entry is JsonObject row
                && string.Equals(row["name"]?.GetValue<string>(), specifier, StringComparison.Ordinal))
            {
                return row["description"];
            }
        }

        return null;
    }

    /// <summary>上游 <c>readObject</c>：JSON 解析失败带文件路径重抛；必须是 object。</summary>
    private static JsonObject ReadObject(string file)
    {
        JsonNode? contents;
        try
        {
            contents = JsonNode.Parse(File.ReadAllText(file));
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            throw new InvalidDataException($"{file}: {error.Message}", error);
        }

        return ObjectOf(contents, file);
    }

    private static JsonObject ObjectOf(JsonNode? value, string path)
        => value is JsonObject result
            ? result
            : throw new InvalidDataException($"{path} must be an object");

    private static string? TextOf(JsonNode? value, string path)
    {
        if (value is null) return null;
        if (value is not JsonValue text || !text.TryGetValue<string>(out var raw) || raw.Trim().Length == 0)
        {
            throw new InvalidDataException($"{path} must be a non-empty string");
        }

        return raw;
    }

    /// <summary>清单字段的宽松回退读取：非空字符串才作数。</summary>
    private static string? FallbackText(JsonNode? value)
        => value is JsonValue text && text.TryGetValue<string>(out var raw) && raw.Trim().Length > 0
            ? raw
            : null;

    /// <summary>
    /// 上游 <c>realpathSync(resolve(...))</c>：先按 <see cref="Path.GetFullPath(string)"/> 词法折叠
    /// <c>..</c>（Node 的 JS realpath 同样先 <c>path.resolve</c>），再取整条路径的 realpath
    /// （<see cref="LocalRealPath.CanonicalizeExisting"/>）。严格：任一段缺席即抛出，诊断带出原路径。
    /// </summary>
    private static string RealPathOf(string path)
        => LocalRealPath.CanonicalizeExisting(Path.GetFullPath(path));
}
