namespace Longe.Llm;

/// <summary>一条 active provider route 的 client-safe 描述。</summary>
/// <param name="Id">模型选择使用的 route id。</param>
/// <param name="Name">人读 provider 名称。</param>
/// <param name="Kind">稳定的 provider kind 名。</param>
/// <param name="Models">provider 已知的模型目录。</param>
/// <param name="CatalogFree">是否允许目录外模型。</param>
/// <param name="Protocol">route 的有效协议名（<c>api</c> 字段；缺席时按 kind 推导）。</param>
/// <param name="ProtocolAvailable">协议是否已由已注册 wire 提供。</param>
/// <param name="ProtocolUnavailableReason">协议不可用原因；可用时为 null。</param>
public sealed record LlmProviderInfo(
    string Id,
    string Name,
    string Kind = "",
    IReadOnlyList<LlmProviderModelInfo>? Models = null,
    bool CatalogFree = false,
    string Protocol = "",
    bool ProtocolAvailable = true,
    string? ProtocolUnavailableReason = null);

/// <summary>一条 provider-neutral 模型目录记录。</summary>
/// <param name="Id">模型 id。</param>
/// <param name="ContextTokens">上下文容量。</param>
/// <param name="MaxOutputTokens">最大输出容量。</param>
/// <param name="InputModalities">输入 modality。</param>
/// <param name="ReasoningEfforts">可选 reasoning effort。</param>
public sealed record LlmProviderModelInfo(
    string Id,
    int ContextTokens,
    int MaxOutputTokens,
    IReadOnlyList<string> InputModalities,
    IReadOnlyList<string> ReasoningEfforts)
{
    /// <summary>provider 声明的显示名称；未声明时使用模型 id。</summary>
    public string Name { get; init; } = Id;

    /// <summary>provider 声明的模型描述；未知时缺席。</summary>
    public string? Description { get; init; }

    /// <summary>
    /// 模型级 <c>systemPromptUpdate</c> 目录声明（目前唯一取值 <c>"in-history"</c>）；
    /// 缺席表示端点只读取 leading system 消息。
    /// </summary>
    public string? SystemPromptUpdate { get; init; }

    /// <summary>
    /// 模型级 <c>toolUpdate</c> 目录声明（<c>"in-history"</c> 或 <c>"addition-only"</c>）；
    /// 缺席表示该 route 不支持 in-history 工具变更。
    /// </summary>
    public string? ToolUpdate { get; init; }

    /// <summary>运行时未显式选择推理等级时使用的默认值；未知时缺席。</summary>
    public string? DefaultReasoningEffort { get; init; }

    /// <summary>模型是否明确接收图片。</summary>
    public bool AdmitsImages => InputModalities.Contains("image", StringComparer.Ordinal);
}

/// <summary>一条可由设置激活的 provider route。</summary>
/// <param name="Provider">route id。</param>
/// <param name="DisplayName">设置页显示名称。</param>
/// <param name="SettingsNamespace">拥有这项配置的 Remote settings namespace。</param>
/// <param name="SettingsPath">从 namespace 根到 profile 的路径。</param>
/// <param name="Declared">是否只因用户配置声明而存在；未知时缺席。</param>
public sealed record LlmConfigurableProviderInfo(
    string Provider,
    string DisplayName,
    string SettingsNamespace,
    IReadOnlyList<string> SettingsPath,
    bool? Declared = null);

/// <summary>一次 provider model discovery 的 draft 输入。</summary>
/// <param name="Provider">已有 route id；缺席时只探测 draft endpoint。</param>
/// <param name="BaseUrl">draft endpoint base URL。</param>
/// <param name="Api">wire protocol。</param>
/// <param name="ApiKey">只用于本次探测、永不持久化或回传的 key。</param>
public sealed record LlmModelDiscoveryRequest(
    string? Provider,
    string? BaseUrl,
    string? Api,
    string? ApiKey);

/// <summary>provider endpoint 广告的一条模型记录。</summary>
/// <param name="Id">模型 id。</param>
/// <param name="Name">可选显示名称。</param>
/// <param name="ContextWindow">可选上下文容量。</param>
/// <param name="MaxTokens">可选最大输出容量。</param>
/// <param name="InputModalities">
/// endpoint 声明的输入 modality（与前端 <c>LlmDiscoveredModel.inputModalities</c> 对齐）；
/// 缺席表示 endpoint 未披露。
/// </param>
/// <param name="ReasoningEfforts">
/// endpoint 声明的推理档位（longe 扩展），已规范化为目录词表
/// （off/low/medium/high/max）；缺席表示 endpoint 未披露或模型不可推理。
/// </param>
public sealed record LlmDiscoveredModelInfo(
    string Id,
    string? Name = null,
    long? ContextWindow = null,
    long? MaxTokens = null,
    IReadOnlyList<string>? InputModalities = null,
    IReadOnlyList<string>? ReasoningEfforts = null);

/// <summary>
/// active LLM route 的 provider-neutral 目录。provider 插件拥有本服务；consumer 经
/// Cordis 绑定，所以 exact-generation 替换会重启 consumer。
/// </summary>
public interface ILlmProviderDirectory
{
    /// <summary>当前默认 route；未配置时为 <see langword="null"/>。</summary>
    string? DefaultProvider { get; }

    /// <summary>按 adapter 注册顺序返回当前可选择的 provider 目录；结果可能受凭据可见性限制。</summary>
    ValueTask<IReadOnlyList<LlmProviderInfo>> ListProvidersAsync(CancellationToken cancellation = default);

    /// <summary>同步返回静态声明的 provider 能力；不解析凭据，也不代表当前可选择。</summary>
    LlmProviderInfo? DescribeProviderCapabilities(string provider);

    /// <summary>异步返回当前可选择的 provider 目录项；未知或不可见时为 <see langword="null"/>。</summary>
    ValueTask<LlmProviderInfo?> DescribeProviderAsync(
        string provider,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return ValueTask.FromResult(DescribeProviderCapabilities(provider));
    }

    /// <summary>按 adapter 呈现顺序列出可配置 route。虚拟 route 不出现在这里。</summary>
    IReadOnlyList<LlmConfigurableProviderInfo> ListConfigurableProviders();
}

/// <summary>由 owning provider 实现的 credential-bearing model discovery seam。虚拟 route 不出现在这里。</summary>
public interface ILlmModelDiscovery
{
    /// <summary>探测一个 draft endpoint 或返回 provider-owned 目录。</summary>
    ValueTask<IReadOnlyList<LlmDiscoveredModelInfo>> DiscoverModelsAsync(
        string settingsNamespace,
        LlmModelDiscoveryRequest request,
        CancellationToken cancellation = default);
}
