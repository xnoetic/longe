namespace Longe.Llm;

/// <summary>route 凭据的地址类别；只描述来源，不含值。</summary>
public enum LlmRouteCredentialKind
{
    /// <summary>keyless route。</summary>
    None,

    /// <summary>credential reference（apiKeyEnv / credentialId）；Address 为 ref id，如 <c>DEEPSEEK_API_KEY</c>。</summary>
    Reference,

    /// <summary>Managed api-key record（credentialRecordKey）；Address 为 <c>owner/owner-id</c>。</summary>
    Record,

    /// <summary>External authorizationMode：由 owning adapter 解释，通用消费者不得使用。</summary>
    External,
}

/// <summary>一条 route 的凭据地址描述；EnvironmentName 为 reference 实际读取的环境变量名，永不携带值。</summary>
public sealed record LlmRouteCredentialInfo(LlmRouteCredentialKind Kind, string? Address, string? EnvironmentName = null);

/// <summary>一条 active route 的无秘密事实。</summary>
/// <param name="Route">route id。</param>
/// <param name="DisplayName">配置面显示名；缺席时等于 route。</param>
/// <param name="Kind">稳定的 provider kind 名（deepseek、openai、anthropic、openai-compatible）。</param>
/// <param name="BaseUrl">已校验的绝对 HTTP(S) base URL。</param>
/// <param name="Credential">凭据地址描述。</param>
/// <param name="Protocol">route 的有效协议名（<c>api</c> 字段；缺席时按 kind 推导）。</param>
/// <param name="ProtocolAvailable">协议是否已由已注册 wire 提供。</param>
/// <param name="ProtocolUnavailableReason">协议不可用原因；可用时为 null。</param>
public sealed record LlmRouteInfo(
    string Route,
    string DisplayName,
    string Kind,
    string BaseUrl,
    LlmRouteCredentialInfo Credential,
    string Protocol = "",
    bool ProtocolAvailable = true,
    string? ProtocolUnavailableReason = null);

/// <summary>
/// provider 拥有的 route 事实与现场凭据解析。<see cref="ResolveApiKeyAsync"/> 返回真实秘密：
/// 消费者只能把值用于向该 route 同源或适配器固定主机发请求，不得记录、持久化或投影到 wire。
/// 虚拟 route 不包含底层 endpoint 与凭据事实，不出现在此目录中。
/// </summary>
public interface ILlmRouteDirectory
{
    /// <summary>按注册顺序返回当前路由表的无秘密投影。虚拟 route 不出现在这里。</summary>
    IReadOnlyList<LlmRouteInfo> ListRoutes();

    /// <summary>
    /// 按调用方持有的路由事实解析，凭据读取前后均校验地址、类型和凭据来源未变；
    /// 路由消失或身份改变以 <see cref="LlmErrorCodes.InvalidRequest"/> 失败，禁止将新路由密钥用于旧请求。
    /// 凭据解析与聊天 freeze 共用实现；
    /// keyless、缺失、不可用、grant record 与 External 以 <see cref="LlmErrorCodes.Auth"/> 失败；消息永不含值。
    /// 虚拟 route 不在此解析。
    /// </summary>
    ValueTask<string> ResolveApiKeyAsync(LlmRouteInfo expectedRoute, CancellationToken cancellation = default);
}
