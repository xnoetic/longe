using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Expedition.Definitions;

namespace Longe.Expedition.Logbook;

/// <summary>
/// 封闭蓝图 schema 校验器（<c>longe.expedition.blueprint/v1</c>）：
/// 与前端 <c>decor.ts</c> 保持 1:1 同构，只放行已知静态结构、44 个官方部件、5 个锚点与带描边的 48×48 像素块，拒绝一切未知或可执行字段。
/// </summary>
public static class BlueprintValidator
{
    /// <summary>蓝图最大允许 UTF-8 序列化字节数（64 KiB）。</summary>
    public const int MaxBlueprintBytes = 65536;

    /// <summary>蓝图可引用的部件上限。</summary>
    public const int MaxParts = 32;

    /// <summary>蓝图看板映射字段上限。</summary>
    public const int MaxFields = 4;

    /// <summary>蓝图展示规则条数上限。</summary>
    public const int MaxRules = 16;

    /// <summary>自绘像素块最大边长。</summary>
    public const int MaxPixelDimension = 48;

    private static readonly FrozenSet<string> TopLevelAllowedProperties = FrozenSet.ToFrozenSet(
    [
        "schema",
        "id",
        "kind",
        "name",
        "parts",
        "pixel",
        "placement",
        "external",
        "source",
        "fields",
        "rules",
    ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> PartAllowedProperties = FrozenSet.ToFrozenSet(
        ["part", "x", "y", "w", "h"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> PixelAllowedProperties = FrozenSet.ToFrozenSet(
        ["w", "h", "rows"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> PlacementAllowedProperties = FrozenSet.ToFrozenSet(
        ["anchor", "w", "h"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> ExternalAllowedProperties = FrozenSet.ToFrozenSet(
        ["label", "href"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> FieldAllowedProperties = FrozenSet.ToFrozenSet(
        ["key", "jsonPath", "component", "label", "unit", "order"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> RuleAllowedProperties = FrozenSet.ToFrozenSet(
        ["kind", "value"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedKinds = FrozenSet.ToFrozenSet(
        ["building", "pet", "crop"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedFieldComponents = FrozenSet.ToFrozenSet(
        ["number", "list", "bars", "sparkline", "link"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedRuleKinds = FrozenSet.ToFrozenSet(
        ["tool-family", "tool-name", "workspace"],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string> AllowedToolFamilies = FrozenSet.ToFrozenSet(
        [
            "read",
            "search",
            "write",
            "edit",
            "commands",
            "code",
            "webSearch",
            "webFetch",
            "subagents",
            "plan",
            "questions",
            "pact",
            "tools",
        ],
        StringComparer.Ordinal);

    /// <summary>营地网格 5 个封闭定位锚点。</summary>
    public static readonly FrozenSet<string> ApprovedAnchors = FrozenSet.ToFrozenSet(
        ["yard-side", "camp-edge", "plaza", "north-wall", "south-gate"],
        StringComparer.Ordinal);

    /// <summary>官方封闭部件库全部 44 个允许部件 ID（与前端 <c>PART_CATALOG</c> 一致）。</summary>
    public static readonly FrozenSet<string> ApprovedParts = FrozenSet.ToFrozenSet(
    [
        // wall (6)
        "wall/plaster",
        "wall/timber",
        "wall/plank",
        "wall/stone",
        "wall/notice",
        "wall/shelf",
        // floor (8)
        "floor/wood",
        "floor/stone",
        "floor/grass",
        "floor/dirt",
        "floor/deck",
        "floor/water",
        "floor/stone-path",
        "floor/rug",
        // roof (4)
        "roof/shingle-red",
        "roof/shingle-blue",
        "roof/shingle-green",
        "roof/plank",
        // prop (18)
        "prop/bench",
        "prop/flag",
        "prop/sign",
        "prop/statue",
        "prop/fountain",
        "prop/fence",
        "prop/pumpkin",
        "prop/scarecrow",
        "prop/bed",
        "prop/desk",
        "prop/chair",
        "prop/stool",
        "prop/table",
        "prop/bookshelf",
        "prop/cabinet",
        "prop/cauldron",
        "prop/barrel",
        "prop/crate",
        // plant (5)
        "plant/pine",
        "plant/fruittree",
        "plant/bush",
        "plant/flowerbed",
        "plant/potted",
        // light (3)
        "light/lamp",
        "light/lantern",
        "light/candle",
    ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<char> OutlinePaletteChars = FrozenSet.ToFrozenSet(
        ['K', 'T', 'D', 'W', 'S', 'M', 'R', 'B', 'G', 'P', 'L', 'F', 'U', 'O', 'C', 'I', 'N', 'Y']);

    private static readonly FrozenSet<char> BodyPaletteChars = FrozenSet.ToFrozenSet(
        ['k', 't', 'd', 'w', 's', 'm', 'r', 'b', 'g', 'p', 'l', 'f', 'u', 'o', 'c', 'i', 'n', 'y']);

    private static readonly FrozenSet<char> HighlightPaletteChars = FrozenSet.ToFrozenSet(
        ['1', '2', '3', '4']);

    /// <summary>以封闭 JSON schema、部件、锚点与像素描边规则校验原始蓝图 JSON。</summary>
    public static ExpeditionBlueprintValidationResult Validate(JsonElement rawBlueprint)
    {
        List<ExpeditionBlueprintValidationError> errors = [];

        if (rawBlueprint.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new("$", "not-an-object"));
            return new(false, errors);
        }

        byte[] serializedBytes = JsonSerializer.SerializeToUtf8Bytes(rawBlueprint, ExpeditionJsonContext.Default.JsonElement);
        if (serializedBytes.Length > MaxBlueprintBytes)
        {
            errors.Add(new("$", "blueprint-too-large"));
            return new(false, errors);
        }

        CheckAllowedProperties(rawBlueprint, "$", TopLevelAllowedProperties, errors);

        if (!TryGetRequiredString(rawBlueprint, "schema", out string? schema)
            || !string.Equals(schema, ExpeditionBlueprintDocument.CurrentSchema, StringComparison.Ordinal))
        {
            errors.Add(new("$.schema", "invalid-schema"));
        }

        if (!TryGetRequiredString(rawBlueprint, "id", out string? id) || !IsValidReverseDnsId(id))
        {
            errors.Add(new("$.id", "invalid-id"));
        }

        if (!TryGetRequiredString(rawBlueprint, "kind", out string? kind) || !AllowedKinds.Contains(kind))
        {
            errors.Add(new("$.kind", "invalid-kind"));
        }

        if (!TryGetRequiredString(rawBlueprint, "name", out string? name) || !IsValidDisplayName(name))
        {
            errors.Add(new("$.name", "invalid-name"));
        }

        ValidateParts(rawBlueprint, errors);
        ValidatePixel(rawBlueprint, errors);
        ValidatePlacement(rawBlueprint, errors);
        ValidateExternal(rawBlueprint, errors);
        ValidateSource(rawBlueprint, errors);
        ValidateFields(rawBlueprint, errors);
        ValidateRules(rawBlueprint, errors);

        return errors.Count == 0
            ? new(true, Array.Empty<ExpeditionBlueprintValidationError>())
            : new(false, errors);
    }

    /// <summary>校验强类型蓝图文档（将其序列化回规范 JSON 后走同一套封闭校验器）。</summary>
    public static ExpeditionBlueprintValidationResult ValidateDocument(ExpeditionBlueprintDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        JsonElement element = JsonSerializer.SerializeToElement(
            document,
            ExpeditionJsonContext.Default.ExpeditionBlueprintDocument);
        return Validate(element);
    }

    /// <summary>规范化合法蓝图并返回强类型文档及其 SHA-256 哈希，用于去重与防篡改比较。</summary>
    internal static (ExpeditionBlueprintDocument Document, string Hash) NormalizeAndHash(JsonElement rawBlueprint)
    {
        ExpeditionBlueprintDocument? doc = rawBlueprint.Deserialize(
            ExpeditionJsonContext.Default.ExpeditionBlueprintDocument);
        if (doc is null)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.BlueprintInvalid,
                "Blueprint payload could not be materialized.");
        }

        IReadOnlyList<ExpeditionBlueprintPart> parts = (doc.Parts ?? [])
            .Select(p => new ExpeditionBlueprintPart(p.Part.Trim(), p.X, p.Y, p.W, p.H))
            .ToArray();

        IReadOnlyList<SensorFieldMapping> fields = (doc.Fields ?? [])
            .Select(f => new SensorFieldMapping
            {
                Key = f.Key.Trim(),
                JsonPath = f.JsonPath.Trim(),
                Component = f.Component,
                Label = f.Label?.Trim(),
                Unit = f.Unit?.Trim(),
                Order = f.Order,
            })
            .ToArray();

        IReadOnlyList<ExpeditionBlueprintRule> rules = (doc.Rules ?? [])
            .Select(r => new ExpeditionBlueprintRule(r.Kind, r.Value.Trim()))
            .ToArray();

        ExpeditionBlueprintDocument normalized = doc with
        {
            Schema = doc.Schema.Trim(),
            Id = doc.Id.Trim(),
            Name = doc.Name.Trim(),
            Parts = parts,
            Placement = doc.Placement with { Anchor = doc.Placement.Anchor.Trim() },
            External = doc.External is { } ext
                ? new ExpeditionBlueprintExternal(ext.Label.Trim(), ext.Href.Trim())
                : null,
            Source = doc.Source?.Trim(),
            Fields = fields,
            Rules = rules,
        };

        string canonicalJson = JsonSerializer.Serialize(
            normalized,
            ExpeditionJsonContext.Default.ExpeditionBlueprintDocument);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson));
        return (normalized, Convert.ToHexStringLower(hash));
    }

    internal static bool IsValidReverseDnsId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128)
        {
            return false;
        }

        string[] segments = id.Split('.');
        if (segments.Length < 2)
        {
            return false;
        }

        foreach (string segment in segments)
        {
            if (segment.Length == 0)
            {
                return false;
            }

            if (!(char.IsAsciiLetterLower(segment[0]) || char.IsAsciiDigit(segment[0])))
            {
                return false;
            }

            for (int i = 1; i < segment.Length; i++)
            {
                char ch = segment[i];
                if (!(char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsValidDisplayName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || ContainsControlChar(name))
        {
            return false;
        }

        return name.Trim().Length is > 0 and <= 80;
    }

    private static bool ContainsControlChar(string value)
    {
        foreach (char ch in value)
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
        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidRestrictedJsonPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 256 || path[0] != '$' || ContainsControlChar(path))
        {
            return false;
        }

        if (path.Length == 1)
        {
            return true;
        }

        int i = 1;
        while (i < path.Length)
        {
            char ch = path[i];
            if (ch == '.')
            {
                i++;
                if (i >= path.Length || path[i] == '.')
                {
                    return false;
                }

                int start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[')
                {
                    char p = path[i];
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

                int close = path.IndexOf(']', i);
                if (close <= i)
                {
                    return false;
                }

                ReadOnlySpan<char> inside = path.AsSpan(i, close - i);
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

    private static void ValidateParts(JsonElement root, List<ExpeditionBlueprintValidationError> errors)
    {
        if (!root.TryGetProperty("parts", out JsonElement partsElement)
            || partsElement.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (partsElement.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new("$.parts", "invalid-parts"));
            return;
        }

        int count = partsElement.GetArrayLength();
        if (count > MaxParts)
        {
            errors.Add(new("$.parts", "too-many-parts"));
            return;
        }

        int index = 0;
        foreach (JsonElement item in partsElement.EnumerateArray())
        {
            string itemPath = $"$.parts[{index}]";
            if (item.ValueKind != JsonValueKind.Object)
            {
                errors.Add(new(itemPath, "invalid-part"));
                index++;
                continue;
            }

            CheckAllowedProperties(item, itemPath, PartAllowedProperties, errors);

            if (!TryGetRequiredString(item, "part", out string? partId) || !ApprovedParts.Contains(partId))
            {
                errors.Add(new($"{itemPath}.part", "unknown-part"));
            }

            if (!TryGetInt32(item, "x", out int x) || x < 0 || x > 64)
            {
                errors.Add(new($"{itemPath}.x", "invalid-part-coord"));
            }

            if (!TryGetInt32(item, "y", out int y) || y < 0 || y > 64)
            {
                errors.Add(new($"{itemPath}.y", "invalid-part-coord"));
            }

            if (!TryGetInt32(item, "w", out int w) || w <= 0 || w > 64)
            {
                errors.Add(new($"{itemPath}.w", "invalid-part-size"));
            }

            if (!TryGetInt32(item, "h", out int h) || h <= 0 || h > 64)
            {
                errors.Add(new($"{itemPath}.h", "invalid-part-size"));
            }

            index++;
        }
    }

    private static void ValidatePixel(JsonElement root, List<ExpeditionBlueprintValidationError> errors)
    {
        if (!root.TryGetProperty("pixel", out JsonElement pixelElement)
            || pixelElement.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (pixelElement.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new("$.pixel", "invalid-pixel"));
            return;
        }

        CheckAllowedProperties(pixelElement, "$.pixel", PixelAllowedProperties, errors);

        bool hasW = TryGetInt32(pixelElement, "w", out int w);
        bool hasH = TryGetInt32(pixelElement, "h", out int h);
        if (!hasW || !hasH)
        {
            errors.Add(new("$.pixel", "invalid-pixel"));
            return;
        }

        if (w <= 0 || h <= 0 || w > MaxPixelDimension || h > MaxPixelDimension)
        {
            errors.Add(new("$.pixel", "pixel-too-large"));
            return;
        }

        if (!pixelElement.TryGetProperty("rows", out JsonElement rowsElement)
            || rowsElement.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new("$.pixel.rows", "row-width-mismatch"));
            return;
        }

        if (rowsElement.GetArrayLength() != h)
        {
            errors.Add(new("$.pixel.rows", "row-width-mismatch"));
            return;
        }

        string[] rows = new string[h];
        int rowIndex = 0;
        bool widthOrTypeMismatch = false;
        foreach (JsonElement rowEl in rowsElement.EnumerateArray())
        {
            if (rowEl.ValueKind != JsonValueKind.String)
            {
                errors.Add(new($"$.pixel.rows[{rowIndex}]", "row-width-mismatch"));
                widthOrTypeMismatch = true;
                rows[rowIndex] = string.Empty;
            }
            else
            {
                string rowText = rowEl.GetString() ?? string.Empty;
                rows[rowIndex] = rowText;
                if (rowText.Length != w)
                {
                    errors.Add(new($"$.pixel.rows[{rowIndex}]", "row-width-mismatch"));
                    widthOrTypeMismatch = true;
                }
            }

            rowIndex++;
        }

        if (widthOrTypeMismatch)
        {
            return;
        }

        bool paletteFailed = false;
        bool hasOpaquePixel = false;
        for (int y = 0; y < h; y++)
        {
            string row = rows[y];
            for (int x = 0; x < w; x++)
            {
                char ch = row[x];
                if (ch == '.')
                {
                    continue;
                }

                hasOpaquePixel = true;
                if (!OutlinePaletteChars.Contains(ch)
                    && !BodyPaletteChars.Contains(ch)
                    && !HighlightPaletteChars.Contains(ch))
                {
                    errors.Add(new($"$.pixel.rows[{y}]", "palette-violation"));
                    paletteFailed = true;
                    break;
                }
            }
        }

        if (paletteFailed)
        {
            return;
        }

        if (!hasOpaquePixel)
        {
            errors.Add(new("$.pixel.rows", "missing-outline"));
            return;
        }

        // 所有处于边界或与透明格 '.' 4-邻接的非透明像素都必须是暗色轮廓大写字母。
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                char ch = rows[y][x];
                if (ch == '.')
                {
                    continue;
                }

                bool touchesVoid = x == 0
                    || x == w - 1
                    || y == 0
                    || y == h - 1
                    || rows[y][x - 1] == '.'
                    || rows[y][x + 1] == '.'
                    || rows[y - 1][x] == '.'
                    || rows[y + 1][x] == '.';

                if (touchesVoid && !OutlinePaletteChars.Contains(ch))
                {
                    errors.Add(new("$.pixel.rows", "missing-outline"));
                    return;
                }
            }
        }
    }

    private static void ValidatePlacement(JsonElement root, List<ExpeditionBlueprintValidationError> errors)
    {
        if (!root.TryGetProperty("placement", out JsonElement placement)
            || placement.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new("$.placement", "invalid-placement"));
            return;
        }

        CheckAllowedProperties(placement, "$.placement", PlacementAllowedProperties, errors);

        if (!TryGetRequiredString(placement, "anchor", out string? anchor)
            || !ApprovedAnchors.Contains(anchor))
        {
            errors.Add(new("$.placement.anchor", "unknown-anchor"));
        }

        if (!TryGetInt32(placement, "w", out int w) || w <= 0 || w > 32)
        {
            errors.Add(new("$.placement.w", "invalid-placement"));
        }

        if (!TryGetInt32(placement, "h", out int h) || h <= 0 || h > 32)
        {
            errors.Add(new("$.placement.h", "invalid-placement"));
        }
    }

    private static void ValidateExternal(JsonElement root, List<ExpeditionBlueprintValidationError> errors)
    {
        if (!root.TryGetProperty("external", out JsonElement external)
            || external.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (external.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new("$.external", "invalid-external"));
            return;
        }

        CheckAllowedProperties(external, "$.external", ExternalAllowedProperties, errors);

        if (!TryGetRequiredString(external, "label", out string? label)
            || string.IsNullOrWhiteSpace(label)
            || label.Length > 80
            || ContainsControlChar(label))
        {
            errors.Add(new("$.external.label", "invalid-external-label"));
        }

        if (!TryGetRequiredString(external, "href", out string? href)
            || href.Length > 2048
            || ContainsControlChar(href)
            || !string.Equals(href, href.Trim(), StringComparison.Ordinal)
            || !Uri.TryCreate(href, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            errors.Add(new("$.external.href", "invalid-external-url"));
        }
    }

    private static void ValidateSource(JsonElement root, List<ExpeditionBlueprintValidationError> errors)
    {
        if (!root.TryGetProperty("source", out JsonElement source)
            || source.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (source.ValueKind != JsonValueKind.String
            || source.GetString() is not { } src
            || string.IsNullOrEmpty(src)
            || src.Length > 128
            || ContainsWhitespaceOrControlChar(src))
        {
            errors.Add(new("$.source", "invalid-source"));
        }
    }

    private static void ValidateFields(JsonElement root, List<ExpeditionBlueprintValidationError> errors)
    {
        if (!root.TryGetProperty("fields", out JsonElement fields)
            || fields.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (fields.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new("$.fields", "invalid-fields"));
            return;
        }

        if (fields.GetArrayLength() > MaxFields)
        {
            errors.Add(new("$.fields", "too-many-fields"));
            return;
        }

        HashSet<string> seenKeys = new(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement field in fields.EnumerateArray())
        {
            string fieldPath = $"$.fields[{index}]";
            if (field.ValueKind != JsonValueKind.Object)
            {
                errors.Add(new(fieldPath, "invalid-field"));
                index++;
                continue;
            }

            CheckAllowedProperties(field, fieldPath, FieldAllowedProperties, errors);

            if (!TryGetRequiredString(field, "key", out string? key)
                || string.IsNullOrEmpty(key)
                || key.Length > 64
                || ContainsWhitespaceOrControlChar(key)
                || !seenKeys.Add(key))
            {
                errors.Add(new($"{fieldPath}.key", "invalid-field-key"));
            }

            if (!TryGetRequiredString(field, "jsonPath", out string? jsonPath)
                || !IsValidRestrictedJsonPath(jsonPath))
            {
                errors.Add(new($"{fieldPath}.jsonPath", "invalid-field-path"));
            }

            if (!TryGetRequiredString(field, "component", out string? compStr)
                || !AllowedFieldComponents.Contains(compStr))
            {
                errors.Add(new($"{fieldPath}.component", "invalid-field-component"));
            }

            if (field.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind != JsonValueKind.Null)
            {
                if (labelEl.ValueKind != JsonValueKind.String
                    || labelEl.GetString() is not { } labelStr
                    || string.IsNullOrWhiteSpace(labelStr)
                    || labelStr.Length > 80
                    || ContainsControlChar(labelStr))
                {
                    errors.Add(new($"{fieldPath}.label", "invalid-field-label"));
                }
            }

            if (field.TryGetProperty("unit", out JsonElement unitEl) && unitEl.ValueKind != JsonValueKind.Null)
            {
                if (unitEl.ValueKind != JsonValueKind.String
                    || unitEl.GetString() is not { } unitStr
                    || unitStr.Length > 32
                    || ContainsControlChar(unitStr))
                {
                    errors.Add(new($"{fieldPath}.unit", "invalid-field-unit"));
                }
            }

            if (field.TryGetProperty("order", out JsonElement orderEl)
                && (orderEl.ValueKind != JsonValueKind.Number || !orderEl.TryGetInt32(out _)))
            {
                errors.Add(new($"{fieldPath}.order", "invalid-field-order"));
            }

            index++;
        }
    }

    private static void ValidateRules(JsonElement root, List<ExpeditionBlueprintValidationError> errors)
    {
        if (!root.TryGetProperty("rules", out JsonElement rules)
            || rules.ValueKind == JsonValueKind.Null)
        {
            return;
        }

        if (rules.ValueKind != JsonValueKind.Array)
        {
            errors.Add(new("$.rules", "invalid-rules"));
            return;
        }

        if (rules.GetArrayLength() > MaxRules)
        {
            errors.Add(new("$.rules", "too-many-rules"));
            return;
        }

        int index = 0;
        foreach (JsonElement rule in rules.EnumerateArray())
        {
            string rulePath = $"$.rules[{index}]";
            if (rule.ValueKind != JsonValueKind.Object)
            {
                errors.Add(new(rulePath, "invalid-rule"));
                index++;
                continue;
            }

            CheckAllowedProperties(rule, rulePath, RuleAllowedProperties, errors);

            bool hasValidKind = TryGetRequiredString(rule, "kind", out string? kind) && AllowedRuleKinds.Contains(kind);
            if (!hasValidKind)
            {
                errors.Add(new($"{rulePath}.kind", "invalid-rule-kind"));
            }

            if (!TryGetRequiredString(rule, "value", out string? val)
                || string.IsNullOrWhiteSpace(val)
                || val.Length > 256
                || ContainsControlChar(val)
                || (hasValidKind
                    && string.Equals(kind, "tool-family", StringComparison.Ordinal)
                    && !AllowedToolFamilies.Contains(val)))
            {
                errors.Add(new($"{rulePath}.value", "invalid-rule-value"));
            }

            index++;
        }
    }

    private static void CheckAllowedProperties(
        JsonElement obj,
        string path,
        FrozenSet<string> allowed,
        List<ExpeditionBlueprintValidationError> errors)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
            {
                errors.Add(new($"{path}.{prop.Name}", "unknown-field"));
            }
        }
    }

    private static bool TryGetRequiredString(JsonElement obj, string property, out string value)
    {
        if (obj.TryGetProperty(property, out JsonElement el)
            && el.ValueKind == JsonValueKind.String
            && el.GetString() is { } str)
        {
            value = str;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetInt32(JsonElement obj, string property, out int value)
    {
        if (obj.TryGetProperty(property, out JsonElement el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }
}
