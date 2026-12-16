using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Llm;

/// <summary>
/// 单条供应商模板 JSON entry 的公开解析器：把 <c>templates[]</c> 的一项解析为
/// <see cref="ProviderTemplate"/>。树外插件（如 provider-presets）复用本解析器
/// 载入自己的模板文档，解析失败以 <see cref="LlmException"/>
/// （<see cref="LlmErrorCodes.InvalidRequest"/>）拒绝。
/// </summary>
public static partial class ProviderTemplateJson
{
    /// <summary>解析一条模板 entry；未知字段、非法取值或 id/kind 不一致都会拒绝。</summary>
    /// <param name="node">模板 entry 的 JSON object。</param>
    /// <returns>解析出的模板记录；<c>kind</c> 字段只作一致性校验，不进入记录。</returns>
    public static ProviderTemplate Parse(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("Each template entry must be a JSON object.");
        }

        var id = ReadRequiredString(node, "id", "<unknown>");
        if (!IdPattern().IsMatch(id))
        {
            throw Invalid($"Template id \"{id}\" does not match required format ^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$.");
        }

        var name = ReadRequiredString(node, "name", id);
        var nameEn = ReadOptionalString(node, "nameEn");
        var nameZhTw = ReadOptionalString(node, "nameZhTW");
        var docsUrl = ReadOptionalString(node, "docsUrl");
        var regionHint = ReadOptionalString(node, "regionHint");

        var authMethod = ReadRequiredString(node, "authMethod", id);
        if (authMethod is not ("apiKey" or "none"))
        {
            throw Invalid($"Template \"{id}\" has invalid authMethod \"{authMethod}\"; must be \"apiKey\" or \"none\".");
        }

        var requiresApiKey = authMethod != "none";

        var api = ReadRequiredString(node, "api", id);
        // kind 由 api 推导："anthropic-messages" → anthropic，其余 → openai-compatible；
        // JSON 的 kind 字段在场时只作一致性校验，不再存进 ProviderTemplate。
        var apiKind = api == "anthropic-messages" ? "anthropic" : "openai-compatible";
        var kindText = ReadOptionalString(node, "kind");
        if (kindText is not null && !string.Equals(kindText, apiKind, StringComparison.Ordinal))
        {
            throw Invalid($"Template \"{id}\" has kind \"{kindText}\" that disagrees with api \"{api}\".");
        }

        var rawBaseUrl = ReadRequiredString(node, "baseURL", id);
        var sanitizedUrl = PlaceholderPattern().Replace(rawBaseUrl, "placeholder");
        if (!Uri.TryCreate(sanitizedUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw Invalid($"Template \"{id}\" baseURL \"{rawBaseUrl}\" is not an absolute HTTP(S) URL.");
        }

        var baseUrlEditable = node.TryGetProperty("baseUrlEditable", out var editableProp)
            && editableProp.ValueKind == JsonValueKind.True;
        var modelsUrl = ReadOptionalString(node, "modelsUrl");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node.TryGetProperty("headers", out var headersProp))
        {
            if (headersProp.ValueKind != JsonValueKind.Object)
            {
                throw Invalid($"Template \"{id}\" headers must be an object.");
            }

            foreach (var prop in headersProp.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    throw Invalid($"Template \"{id}\" header \"{prop.Name}\" must be a string.");
                }

                headers[prop.Name] = prop.Value.GetString()!;
            }
        }

        if (!node.TryGetProperty("models", out var modelsProp) || modelsProp.ValueKind != JsonValueKind.Array)
        {
            throw Invalid($"Template \"{id}\" models must be an array.");
        }

        if (api == "anthropic-messages" && modelsProp.GetArrayLength() == 0)
        {
            throw Invalid($"Anthropic template \"{id}\" must have at least one model.");
        }

        var models = new List<ModelDescriptor>();
        var modelCompat = new Dictionary<string, LlmCompat>(StringComparer.Ordinal);
        var seenModelIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var modelNode in modelsProp.EnumerateArray())
        {
            if (modelNode.ValueKind != JsonValueKind.Object)
            {
                throw Invalid($"Template \"{id}\" model entry must be an object.");
            }

            var modelId = ReadRequiredString(modelNode, "id", $"{id}/<unknown>");
            if (!seenModelIds.Add(modelId))
            {
                throw Invalid($"Template \"{id}\" has duplicate model id \"{modelId}\".");
            }

            var modelName = ReadOptionalString(modelNode, "name");

            int? contextWindow = null;
            if (modelNode.TryGetProperty("contextWindow", out var cwProp))
            {
                if (cwProp.ValueKind != JsonValueKind.Number || !cwProp.TryGetInt32(out var cw) || cw <= 0)
                {
                    throw Invalid($"Template \"{id}\" model \"{modelId}\" contextWindow must be a positive integer.");
                }

                contextWindow = cw;
            }

            int? maxTokens = null;
            if (modelNode.TryGetProperty("maxTokens", out var mtProp))
            {
                if (mtProp.ValueKind != JsonValueKind.Number || !mtProp.TryGetInt32(out var mt) || mt <= 0)
                {
                    throw Invalid($"Template \"{id}\" model \"{modelId}\" maxTokens must be a positive integer.");
                }

                maxTokens = mt;
            }

            if (!modelNode.TryGetProperty("inputModalities", out var imProp) || imProp.ValueKind != JsonValueKind.Array)
            {
                throw Invalid($"Template \"{id}\" model \"{modelId}\" must specify inputModalities array.");
            }

            var inputModalities = new List<string>();
            foreach (var modalityItem in imProp.EnumerateArray())
            {
                if (modalityItem.ValueKind != JsonValueKind.String)
                {
                    throw Invalid($"Template \"{id}\" model \"{modelId}\" inputModalities items must be strings.");
                }

                var mod = modalityItem.GetString()!;
                if (mod is not ("text" or "image"))
                {
                    throw Invalid($"Template \"{id}\" model \"{modelId}\" inputModalities can only contain \"text\" or \"image\", got \"{mod}\".");
                }

                if (inputModalities.Contains(mod, StringComparer.Ordinal))
                {
                    throw Invalid($"Template \"{id}\" model \"{modelId}\" inputModalities has duplicate \"{mod}\".");
                }

                inputModalities.Add(mod);
            }

            if (inputModalities.Count == 0)
            {
                throw Invalid($"Template \"{id}\" model \"{modelId}\" inputModalities must not be empty.");
            }

            var reasoningEfforts = new List<string>();
            if (modelNode.TryGetProperty("reasoningEfforts", out var reProp))
            {
                if (reProp.ValueKind != JsonValueKind.Array)
                {
                    throw Invalid($"Template \"{id}\" model \"{modelId}\" reasoningEfforts must be an array.");
                }

                foreach (var effort in reProp.EnumerateArray())
                {
                    // 只收目录规范名：同步脚本已把上游档位收敛到通用 wire 能表达的集合。
                    var effortName = effort.ValueKind == JsonValueKind.String ? effort.GetString() : null;
                    if (effortName is null || ReasoningEffortNames.Canonicalize(effortName) != effortName
                        || reasoningEfforts.Contains(effortName, StringComparer.Ordinal))
                    {
                        throw Invalid($"Template \"{id}\" model \"{modelId}\" has an invalid or duplicate reasoning effort.");
                    }

                    reasoningEfforts.Add(effortName);
                }
            }

            var defaultReasoningEffort = ReadOptionalString(modelNode, "defaultReasoningEffort");
            if (defaultReasoningEffort is not null && !reasoningEfforts.Contains(defaultReasoningEffort, StringComparer.Ordinal))
            {
                throw Invalid($"Template \"{id}\" model \"{modelId}\" defaultReasoningEffort \"{defaultReasoningEffort}\" is not one of its reasoningEfforts.");
            }

            var descriptor = new ModelDescriptor(
                modelId,
                // 上游 pi-ai DEFAULT_CONTEXT_WINDOW / DEFAULT_MAX_TOKENS（#6568）。
                contextWindow ?? 1_000_000,
                maxTokens ?? 128_000,
                inputModalities,
                reasoningEfforts)
            {
                Name = modelName ?? modelId,
                DefaultReasoningEffort = defaultReasoningEffort,
            };
            models.Add(descriptor);

            if (modelNode.TryGetProperty("compat", out var compatNode))
            {
                var parsedCompat = LlmCompatParser.Parse(api, compatNode, id, modelId);
                modelCompat[modelId] = parsedCompat;
            }
        }

        return new ProviderTemplate
        {
            Id = id,
            Name = name,
            NameEn = nameEn,
            NameZhTw = nameZhTw,
            DocsUrl = docsUrl,
            RegionHint = regionHint,
            RequiresApiKey = requiresApiKey,
            Api = api,
            BaseUrl = rawBaseUrl,
            BaseUrlEditable = baseUrlEditable,
            ModelsUrl = modelsUrl,
            Headers = headers,
            Models = models,
            ModelCompat = modelCompat,
        };
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    /// <summary>baseURL 占位符形状（<c>{NAME}</c>）；配置面据此拒绝未填写的模板端点。</summary>
    [GeneratedRegex(@"\{[A-Za-z][A-Za-z0-9_]*\}", RegexOptions.CultureInvariant)]
    public static partial Regex PlaceholderPattern();

    private static string ReadRequiredString(JsonElement node, string propertyName, string context)
    {
        if (!node.TryGetProperty(propertyName, out var prop)
            || prop.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(prop.GetString()))
        {
            throw Invalid($"Template \"{context}\" missing or empty property \"{propertyName}\".");
        }

        return prop.GetString()!;
    }

    private static string? ReadOptionalString(JsonElement node, string propertyName)
    {
        if (node.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(prop.GetString()))
        {
            return prop.GetString();
        }

        return null;
    }

    private static LlmException Invalid(string message) => new(message, LlmErrorCodes.InvalidRequest);
}
