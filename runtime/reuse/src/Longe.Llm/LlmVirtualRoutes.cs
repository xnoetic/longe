using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>
/// multi-provider 宿主提供的虚拟 route 注册表。
/// </summary>
public interface ILlmVirtualRouteRegistry
{
    /// <summary>
    /// 向宿主注册一条虚拟 route。
    /// <para>
    /// <paramref name="route"/> 的 <see cref="ILlmVirtualRoute.Route"/> 标识必须非空、无空白且不含 <c>'/'</c>，
    /// 否则抛出 <see cref="LlmException"/>（<see cref="LlmErrorCodes.InvalidRequest"/>）。
    /// </para>
    /// <para>
    /// 若已有同名虚拟 route 处于注册状态，立即抛出 <see cref="LlmException"/>（<see cref="LlmErrorCodes.InvalidRequest"/>）。
    /// 与真实 route 同名允许注册，但真实 route 优先生效——被遮蔽的虚拟 route 不出现在目录、不可准备且不可派发。
    /// </para>
    /// <para>
    /// 返回的 <see cref="IDisposable"/> 句柄支持幂等释放，仅撤回本次注册（按注册对象引用认领，同 id 的后继注册不受影响）。
    /// 调用方必须将返回的句柄挂载到自己的 EffectScope（遵循 Cordis 注册即回收纪律）。
    /// </para>
    /// </summary>
    /// <param name="route">要注册的虚拟 route 实现。</param>
    /// <returns>用于注销本次注册的句柄。</returns>
    IDisposable Register(ILlmVirtualRoute route);
}

/// <summary>
/// 虚拟 LLM route 契约。由树外扩展包或外部插件实现，将多条真实 route 或逻辑策略包装为一条对会话可选的虚拟 route。
/// </summary>
public interface ILlmVirtualRoute
{
    /// <summary>
    /// 虚拟 route 的唯一标识（如组 id）。必须非空、无空白且不包含 <c>'/'</c>。
    /// </summary>
    string Route { get; }

    /// <summary>
    /// 描述该虚拟 route 对外公布的 provider 描述与模型目录。
    /// <para>
    /// 返回的 <see cref="LlmProviderInfo.Id"/> 必须严格等于 <see cref="Route"/>。
    /// 本方法不得访问凭据或执行网络 I/O；每次调用必须反映当前最新配置；支持被并发安全调用。
    /// </para>
    /// </summary>
    /// <returns>该虚拟 route 的 provider 描述。</returns>
    LlmProviderInfo Describe();

    /// <summary>
    /// 针对给定的调用配置，为本次请求冻结并返回该虚拟 route 的内部请求授权凭据。
    /// <para>
    /// 传入的 <paramref name="config"/> 的 <see cref="LlmCallConfig.Provider"/> 恒等于 <see cref="Route"/>；
    /// 返回的 <see cref="LlmPreparedRequest"/> 的 <see cref="LlmPreparedRequest.Config"/> 中的
    /// <see cref="LlmCallConfig.Provider"/> 也必须等于 <see cref="Route"/>。
    /// </para>
    /// </summary>
    /// <param name="config">经 Agent waterfall 之后的调用配置。</param>
    /// <param name="cancellation">取消令牌。</param>
    /// <returns>该虚拟 route 冻结的请求授权凭据。</returns>
    ValueTask<LlmPreparedRequest> PrepareAsync(
        LlmCallConfig config,
        CancellationToken cancellation = default);

    /// <summary>
    /// 执行流式派发。
    /// <para>
    /// <paramref name="prepared"/> 保证是本 route 此前由 <see cref="PrepareAsync"/> 返回的原始未包装实例，
    /// 且宿主确保其非空且来自同一注册；
    /// <paramref name="options"/> 携带宿主 route 键与宿主包装后的 prepared request，
    /// 本 route 实现若需向其他真实 route 转发，必须使用目标 route 独立准备的请求与选项，不得原样转发此 options。
    /// </para>
    /// </summary>
    /// <param name="messages">物化后的对话消息列表。</param>
    /// <param name="options">调用方选项（包含宿主 route 键及宿主包装后的 prepared request）。</param>
    /// <param name="prepared">由本 route 的 <see cref="PrepareAsync"/> 产生的原始 prepared request 实例。</param>
    /// <param name="cancellation">取消令牌。</param>
    /// <returns>流式响应更新序列。</returns>
    IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions options,
        LlmPreparedRequest prepared,
        CancellationToken cancellation = default);
}
