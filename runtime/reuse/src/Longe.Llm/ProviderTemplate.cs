namespace Longe.Llm;

/// <summary>供应商模板定义记录，描述一个预置供应商的元数据、端点、默认请求头与模型目录。</summary>
public sealed record ProviderTemplate
{
    /// <summary>供应商模板唯一标识符（匹配 ^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$）。</summary>
    public required string Id { get; init; }

    /// <summary>供应商展示名称。</summary>
    public required string Name { get; init; }

    /// <summary>供应商英文展示名称。</summary>
    public string? NameEn { get; init; }

    /// <summary>供应商繁体中文展示名称。</summary>
    public string? NameZhTw { get; init; }

    /// <summary>供应商官方文档 URL。</summary>
    public string? DocsUrl { get; init; }

    /// <summary>供应商服务地域提示（如 "cn" 或 "global"）。</summary>
    public string? RegionHint { get; init; }

    /// <summary>是否需要 API Key 凭据（由 authMethod != "none" 派生）。</summary>
    public bool RequiresApiKey { get; init; }

    /// <summary>协议名字符串（如 "openai-completions" 或 "anthropic-messages"）。</summary>
    public required string Api { get; init; }

    /// <summary>API 基础端点 URL（可能包含占位符）。</summary>
    public required string BaseUrl { get; init; }

    /// <summary>配置界面中是否允许编辑基础端点 URL。</summary>
    public bool BaseUrlEditable { get; init; }

    /// <summary>上游声明的列模型端点，仅作参考；model discovery 仍按 base URL 推导列模型地址。</summary>
    public string? ModelsUrl { get; init; }

    /// <summary>非密钥默认请求头（大小写不敏感键比较）。</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>模板预置的模型列表；为空列表时表示 catalog-free。</summary>
    public IReadOnlyList<ModelDescriptor> Models { get; init; } = [];

    /// <summary>按模型 id 索引的模型级 wire 兼容参数。</summary>
    public IReadOnlyDictionary<string, LlmCompat> ModelCompat { get; init; } =
        new Dictionary<string, LlmCompat>(StringComparer.Ordinal);
}
