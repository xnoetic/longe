namespace Longe.ExternalAgents;

/// <summary>
/// 外部 agent provider 的驱动接口：每个协议实现（ACP client、codex app-server、
/// claude stream-json、一次性 CLI）由自己的插件实现并注册进
/// <see cref="IExternalAgents"/>。所有方法必须是可协作取消的；
/// provider 进程死亡后，任何后续调用必须立即以
/// <see cref="ExternalAgentErrorCodes.Dead"/> 失败，不得重放未确认工作。
/// </summary>
public interface IExternalAgentRuntime
{
    /// <summary>provider 实例 id（注册名，唯一）。</summary>
    string Id { get; }

    /// <summary>静态描述（版本/状态字段由探测结果刷新，getter 返回最近快照）。</summary>
    ExternalAgentDescriptor Describe();

    /// <summary>
    /// 探测本机可执行性与版本：登录 shell PATH、常见安装位置、
    /// 带超时的 <c>--version</c> 探测。只报告结果，不执行升级。
    /// </summary>
    ValueTask<ExternalAgentDescriptor> DetectAsync(CancellationToken cancellation = default);

    /// <summary>
    /// 开一个新会话并（按协议需要）拉起常驻进程。返回的句柄是后续
    /// prompt/cancel/close 的唯一凭证。
    /// </summary>
    ValueTask<IExternalAgentSessionHandle> StartSessionAsync(
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default);

    /// <summary>
    /// 按 provider 原生会话标识恢复一个会话（ACP <c>session/load</c>、
    /// codex threadId、claude <c>--resume</c>）。不支持的 provider 抛
    /// <see cref="ExternalAgentErrorCodes.Unavailable"/>。
    /// </summary>
    ValueTask<IExternalAgentSessionHandle> ResumeSessionAsync(
        string providerSessionId,
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default);

    /// <summary>
    /// 提交一次 prompt 回合，流式产出更新。枚举完结即回合结束；
    /// 枚举器内抛出的 <see cref="ExternalAgentsException"/> 即终态失败。
    /// 同一句柄同一时间只允许一个在途回合，第二个调用以
    /// <see cref="ExternalAgentErrorCodes.TurnInFlight"/> 拒绝。
    /// </summary>
    IAsyncEnumerable<ExternalAgentUpdate> PromptAsync(
        IExternalAgentSessionHandle session,
        string prompt,
        CancellationToken cancellation = default);

    /// <summary>请求取消句柄当前在途回合；没有在途回合是幂等空操作。</summary>
    ValueTask CancelAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default);

    /// <summary>关闭会话并回收进程；幂等，卸载路径必须可重复调用。</summary>
    ValueTask CloseSessionAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default);
}

/// <summary>
/// 一个活跃外部会话的句柄。provider 实现内部可持有进程与协议连接；
/// 注册表面只关心它暴露的观察性事实。
/// </summary>
public interface IExternalAgentSessionHandle
{
    /// <summary>注册表面分配的句柄 id。</summary>
    string Id { get; }

    /// <summary>provider 原生会话标识；一次性 provider 可为 <see langword="null"/>。</summary>
    string? ProviderSessionId { get; }

    /// <summary>句柄是否仍可用于新回合（进程存活且未被关闭）。</summary>
    bool IsAlive { get; }
}
