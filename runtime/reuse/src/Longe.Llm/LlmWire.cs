using Microsoft.Extensions.AI;
using Longe.Credentials;

namespace Longe.Llm;

/// <summary>
/// 一次真实派发的 wire 请求视图：route、端点、凭据、compat、消息与超时都在
/// freeze 时定死。树外 wire 实现只看到这个投影，拿不到 host 内部类型。
/// </summary>
public sealed record LlmWireRequest
{
    /// <summary>route id。</summary>
    public required string Route { get; init; }

    /// <summary>解析后的绝对 HTTP(S) base URL（授权适配器的 override 已生效）。</summary>
    public required string BaseUrl { get; init; }

    /// <summary>route 声明的非密钥请求头。</summary>
    public required IReadOnlyDictionary<string, string> Headers { get; init; }

    /// <summary>本次调用解析出的授权结果。</summary>
    public required LlmResolvedAuth Auth { get; init; }

    /// <summary>route/model 合并后的 compat 开关。</summary>
    public required LlmCompat Compat { get; init; }

    /// <summary>物化后的对话消息。</summary>
    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    /// <summary>调用方选项（reasoning effort、temperature 等已在 freeze 时套用默认）。</summary>
    public required ChatOptions Options { get; init; }

    /// <summary>冻结后的模型描述。</summary>
    public required ModelDescriptor Model { get; init; }

    /// <summary>当前会话 id（AmbientSession 解析；供 prompt_cache_key 等）。</summary>
    public string? SessionId { get; init; }

    /// <summary>本次调用借用的 HttpClient（宿主持有，wire 不得处置）。</summary>
    public required HttpClient Http { get; init; }

    /// <summary>等待首个响应头的上限（秒）。</summary>
    public required int ResponseHeadersTimeoutSeconds { get; init; }

    /// <summary>等待下一个 SSE 帧的上限（毫秒）。</summary>
    public required int StreamIdleTimeoutMilliseconds { get; init; }

    /// <summary>供专用 wire 使用的、随请求冻结的非密钥 provider policy 与回调。</summary>
    public LlmFrozenRequestPolicy? Policy { get; init; }
}

/// <summary>冻结的无传输 wire 策略上下文。</summary>
public sealed record LlmWirePolicyContext
{
    /// <summary>路由标识。</summary>
    public required string Route { get; init; }

    /// <summary>已解析的协议端点。</summary>
    public required string BaseUrl { get; init; }

    /// <summary>冻结后的 compat 设置。</summary>
    public required LlmCompat Compat { get; init; }

    /// <summary>本次调用选项快照。</summary>
    public required ChatOptions Options { get; init; }

    /// <summary>冻结后的模型描述。</summary>
    public required ModelDescriptor Model { get; init; }

    /// <summary>冻结的非密钥 provider policy 和回调。</summary>
    public LlmFrozenRequestPolicy? Policy { get; init; }
}

/// <summary>一次调用解析出的授权结果：token、追加请求头与端点覆盖。</summary>
public sealed record LlmResolvedAuth
{
    /// <summary> bearer / api-key token；null 表示无凭据调用。</summary>
    public string? Token { get; init; }

    /// <summary>授权适配器追加的请求头（同名头覆盖 route 声明的头）。</summary>
    public IReadOnlyDictionary<string, string>? ExtraHeaders { get; init; }

    /// <summary>授权适配器给出的端点覆盖（如账号固定网关）。</summary>
    public string? BaseUrlOverride { get; init; }
}

/// <summary>一次模型列表探测的 wire 上下文。</summary>
/// <param name="BaseUrl">解析后的绝对 HTTP(S) base URL。</param>
/// <param name="Headers">非密钥请求头。</param>
/// <param name="ApiKey">本次探测使用的 key（可能为 null）。</param>
/// <param name="Http">借用的 HttpClient。</param>
public sealed record LlmWireListModelsContext(
    string BaseUrl,
    IReadOnlyDictionary<string, string> Headers,
    string? ApiKey,
    HttpClient Http);

/// <summary>
/// 一个 LLM wire 协议实现。协议名小写 kebab-case，注册表内唯一；
/// 树外插件实现本接口即可接入 multi-provider 派发。
/// </summary>
public interface ILlmWire
{
    /// <summary>协议名（api 字段值）。小写 kebab-case，注册表内唯一。</summary>
    string Protocol { get; }

    /// <summary>本协议接受的 compat 字段门；null = 不接受任何 compat 字段。</summary>
    IReadOnlyDictionary<string, LlmCompatDisposition>? CompatGates => null;

    /// <summary>执行流式派发；返回的枚举在首次枚举时才触碰网络。</summary>
    IAsyncEnumerable<ChatResponseUpdate> StreamAsync(LlmWireRequest request, CancellationToken cancellation);

    /// <summary>可选的 wire 专属预备输入能力。</summary>
    LlmInputCapabilities? ResolveInputCapabilities(LlmWirePolicyContext context) => null;

    /// <summary>可选的 wire 专属图片请求定价策略。</summary>
    ILlmImageRequestPricing? ResolveImagePricing(LlmWirePolicyContext context) => null;

    /// <summary>可选的 provider-owned 冻结策略验证。</summary>
    void ValidatePolicy(LlmWirePolicyContext context) { }

    /// <summary>可选模型列表；默认返回 null 走 llm-multi 的 /models 探测。</summary>
    ValueTask<IReadOnlyList<LlmDiscoveredModelInfo>?> ListModelsAsync(
        LlmWireListModelsContext context, CancellationToken cancellation)
        => ValueTask.FromResult<IReadOnlyList<LlmDiscoveredModelInfo>?>(null);
}

/// <summary>wire 协议注册表；协议名按 ordinal 唯一。</summary>
public interface ILlmWireRegistry
{
    /// <summary>
    /// 注册一个 wire。协议名冲突（含内置协议）立即抛 <see cref="LlmException"/>
    /// （<see cref="LlmErrorCodes.InvalidRequest"/>）。返回的句柄幂等释放并按注册
    /// 对象引用摘除；调用方必须把句柄挂到自己的 EffectScope。
    /// </summary>
    IDisposable Register(ILlmWire wire);

    /// <summary>按协议名查找；未注册返回 null。</summary>
    ILlmWire? Find(string protocol);

    /// <summary>当前已注册的协议名（含内置），按注册顺序。</summary>
    IReadOnlyList<string> Protocols { get; }
}
