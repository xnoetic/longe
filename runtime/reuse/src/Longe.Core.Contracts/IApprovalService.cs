namespace Longe.Core;

/// <summary>One-shot approval grant. There is no remember/always vocabulary.</summary>
public enum ApprovalOutcome
{
    /// <summary>Grant this exact requested action once.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("allowed-once")]
    AllowedOnce,

    /// <summary>Explicit rejection.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("rejected")]
    Rejected,

    /// <summary>The request was withdrawn by cancellation or disposal.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>No usable answerer; callers fail closed.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("unavailable")]
    Unavailable,
}

/// <summary>What happens to an ask before any interactive answerer sees it.</summary>
public enum ApprovalPolicy
{
    /// <summary>Delegate to composed answerers; none means <see cref="ApprovalOutcome.Unavailable"/>.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("ask")]
    Ask,

    /// <summary>Reject every ask without prompting.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("never")]
    Never,
}

/// <summary>Readonly same-process permission question.</summary>
public sealed class ApprovalRequest
{
    /// <summary>Creates one request.</summary>
    public ApprovalRequest(string toolName, ISession session)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolName);
        ToolName = toolName;
        Session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <summary>Gets the tool the question is about.</summary>
    public string ToolName { get; }

    /// <summary>Gets the session that receives the asked/decided audit pair.</summary>
    public ISession Session { get; }

    /// <summary>Gets the live agent, when the asker has one.</summary>
    public IAgent? Agent { get; init; }

    /// <summary>借用调用方已保留的 exact pipeline scope；缺席时从 Agent 获取快照。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AgentPipelineScope? Scope { get; init; }

    /// <summary>Gets the exact tool call id, when the asker has one.</summary>
    public string? CallId { get; init; }

    /// <summary>Gets the asker's human-readable explanation.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// 本地化展示文案（locale → text，至少建议带 en）。仅用于审批卡片展示，
    /// 永不写入 approval/asked 等审计事件；审计身份仍是 <see cref="Reason"/>。
    /// </summary>
    public IReadOnlyDictionary<string, string>? DisplayReason { get; init; }

    /// <summary>Gets cancellation that withdraws the question as <see cref="ApprovalOutcome.Cancelled"/>.</summary>
    public CancellationToken Cancellation { get; init; }
}

/// <summary>Decides one approval request. Returning <see langword="null"/> delegates to the next answerer.</summary>
/// <param name="request">The pending decision.</param>
/// <param name="cancellation">Caller cancellation.</param>
/// <returns>A closed outcome, or <see langword="null"/> to pass.</returns>
public delegate ValueTask<ApprovalOutcome?> ApprovalAnswerer(
    ApprovalRequest request,
    CancellationToken cancellation);

/// <summary>审批 waterfall listener；只有显式调用 next 才进入后继，可包装后继结果。</summary>
public delegate ValueTask<ApprovalOutcome> ApprovalListener(
    ApprovalRequest request,
    Func<ValueTask<ApprovalOutcome>> next);

/// <summary>Channel-neutral one-shot approval seam. Missing or failing answerers fail closed.</summary>
public interface IApprovalService
{
    /// <summary>Gets the configured default policy for sessions without an override.</summary>
    ApprovalPolicy DefaultPolicy { get; }

    /// <summary>Returns the session's last logged override, or the configured default.</summary>
    ApprovalPolicy EffectivePolicy(ISession session);

    /// <summary>Appends a whole-state <c>approval/policy</c> override.</summary>
    ValueTask SetPolicyAsync(ISession session, ApprovalPolicy policy);

    /// <summary>
    /// 注册 global answerer 适配器；返回 null 时委托后继。
    /// 卸载立即将其已认领请求关闭为 <see cref="ApprovalOutcome.Unavailable"/>。
    /// </summary>
    IDisposable RegisterAnswerer(ApprovalAnswerer answerer);

    /// <summary>注册 global 或 exact/parent 可见的审批 listener；卸载立即关闭已认领请求。</summary>
    IDisposable RegisterListener(AgentPipelineScope? scope, ApprovalListener listener, bool prepend = false);

    /// <summary>
    /// Asks composed answerers. Appends a paired <c>approval/asked</c> and
    /// <c>approval/decided</c>. Requires an open turn. Late answers after the
    /// pair is closed do not change the decided outcome.
    /// </summary>
    ValueTask<ApprovalOutcome> RequestAsync(ApprovalRequest request);

    /// <summary>
    /// 等待 <paramref name="request"/> 这一实例的 <see cref="RequestAsync"/> 结算（decided 已追加
    /// 或请求以异常结束）；该实例没有在飞请求时立即完成。关闭 answerer 的宿主在卸载其
    /// Agent 前用它让审计对先落进会话。默认实现不跟踪，立即完成。
    /// </summary>
    ValueTask WhenSettledAsync(ApprovalRequest request) => ValueTask.CompletedTask;
}
