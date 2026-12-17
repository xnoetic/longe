namespace Longe.ExternalAgents;

/// <summary>
/// 外部 agent 注册表与统一入口。provider 插件经 <see cref="Register"/> 挂上自己的
/// <see cref="IExternalAgentRuntime"/>；消费方经本面列 agent、开会话、发 prompt、
/// 取消与恢复。注册返回的句柄由 provider 所在 scope 持有，卸载即下线。
/// </summary>
public interface IExternalAgents
{
    /// <summary>列出当前全部已注册 agent（含探测状态快照）。</summary>
    IReadOnlyList<ExternalAgentDescriptor> List();

    /// <summary>读取单个 agent 的最近描述；未注册返回 <see langword="null"/>。</summary>
    ExternalAgentDescriptor? Find(string agentId);

    /// <summary>注册表变更通知；provider 注册/注销时各触发一次（事件名与 agent id）。</summary>
    event Action<string>? Changed;

    /// <summary>
    /// 注册一个 provider。重复 id 以
    /// <see cref="ExternalAgentErrorCodes.DuplicateAgent"/> fail loud。
    /// </summary>
    /// <returns>解除注册的句柄；随 provider scope 回收。</returns>
    IDisposable Register(IExternalAgentRuntime runtime);

    /// <summary>对一个已注册 agent 重新跑探测并刷新其描述。</summary>
    ValueTask<ExternalAgentDescriptor> DetectAsync(
        string agentId,
        CancellationToken cancellation = default);

    /// <summary>在指定 agent 上开新会话。</summary>
    ValueTask<IExternalAgentSessionHandle> StartSessionAsync(
        string agentId,
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default);

    /// <summary>恢复指定 agent 的一个既有 provider 会话。</summary>
    ValueTask<IExternalAgentSessionHandle> ResumeSessionAsync(
        string agentId,
        string providerSessionId,
        ExternalAgentSessionSpec spec,
        CancellationToken cancellation = default);

    /// <summary>
    /// 提交一次 prompt 回合并流式产出更新；终态结果由
    /// <paramref name="result"/> 完成（含取消与失败），枚举本身不抛协议终结异常
    /// 以外的异常。同一句柄在途回合唯一。
    /// </summary>
    IAsyncEnumerable<ExternalAgentUpdate> SendAsync(
        IExternalAgentSessionHandle session,
        string prompt,
        TaskCompletionSource<ExternalPromptResult>? result = null,
        CancellationToken cancellation = default);

    /// <summary>取消句柄在途回合；幂等。</summary>
    ValueTask CancelAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default);

    /// <summary>关闭句柄并归还连接池；幂等。</summary>
    ValueTask CloseAsync(
        IExternalAgentSessionHandle session,
        CancellationToken cancellation = default);
}

/// <summary>
/// provider → longe 审批面的统一转发入口。provider 进程发出的权限请求
/// 经本桥转成 longe 语义的决定；无审批归属（spec 未带 OwnerSession 或宿主
/// 无审批服务）时一律 fail closed 返回拒绝。
/// </summary>
public interface IExternalAgentApprovalBridge
{
    /// <summary>
    /// 为一次 provider 权限请求求决定。
    /// </summary>
    /// <param name="spec">该会话的启动规格（审批归属来源）。</param>
    /// <param name="providerId">发起请求的 provider id。</param>
    /// <param name="kind">请求类别（tool/permission 名，用于审批卡展示）。</param>
    /// <param name="detail">人类可读细节。</param>
    /// <param name="optionCount">provider 端给出的可选项个数（决定映射到 allow/reject 两态时的提示）。</param>
    /// <param name="cancellation">撤回信号。</param>
    /// <returns>true = 允许一次；false = 拒绝或不可用（fail closed）。</returns>
    ValueTask<bool> RequestPermissionAsync(
        ExternalAgentSessionSpec spec,
        string providerId,
        string kind,
        string? detail,
        int optionCount,
        CancellationToken cancellation = default);
}
