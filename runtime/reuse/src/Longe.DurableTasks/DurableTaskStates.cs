using System.Text.Json.Serialization;

namespace Longe.DurableTasks;

/// <summary>
/// 任务终态结果（#648）：不是独立顶级 State。
/// <see cref="DurableTaskStateKind.Terminal"/> 状态下记录必有 <see cref="DurableTaskRecord.Outcome"/>
/// 值；<see cref="DurableTaskStateKind.Completing"/> 暂留态同样携带 outcome 参数。
/// 已持久化的终态不得被迟到取消/结果复活。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DurableTaskOutcome>))]
public enum DurableTaskOutcome
{
    /// <summary>任务按定义完成。</summary>
    [JsonStringEnumMemberName("completed")]
    Completed,

    /// <summary>未捕获异常或裁决失败结算为失败。</summary>
    [JsonStringEnumMemberName("faulted")]
    Faulted,

    /// <summary>收到取消请求并完成了取消收尾。</summary>
    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    /// <summary>缺少定义代码且收到取消指令，无法走收尾而记为孤儿终态。</summary>
    [JsonStringEnumMemberName("orphaned")]
    Orphaned,

    /// <summary>经显式死信裁决收敛（如投递类任务重试耗尽）。</summary>
    [JsonStringEnumMemberName("dead-letter")]
    DeadLetter,
}

/// <summary>
/// 任务顶级状态名（#648）。复合状态以记录面参数表达：
/// <see cref="DurableTaskStateKind.Waiting"/> 配 <see cref="DurableTaskWait.On"/>/
/// <see cref="DurableTaskWait.Policy"/>，<see cref="DurableTaskStateKind.Completing"/>/
/// <see cref="DurableTaskStateKind.Terminal"/> 配 <see cref="DurableTaskRecord.Outcome"/>。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DurableTaskStateKind>))]
public enum DurableTaskStateKind
{
    /// <summary>已创建、等待本宿主调度认领；重启对账后的 running 亦归位到此。</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>当前执行世代已认领并正在推进阶段。</summary>
    [JsonStringEnumMemberName("running")]
    Running,

    /// <summary>
    /// 暂停推进，等待唤醒条件：<c>waiting{on, policy}</c>。
    /// 仍可被取消唤醒。
    /// </summary>
    [JsonStringEnumMemberName("waiting")]
    Waiting,

    /// <summary>
    /// <c>completing{outcome}</c>：父任务已产出结果但仍有活跃子任务；
    /// 拒绝新子任务登记，等子树全部终态后结算。
    /// </summary>
    [JsonStringEnumMemberName("completing")]
    Completing,

    /// <summary><c>terminal{outcome}</c>：已结算，不再改变。</summary>
    [JsonStringEnumMemberName("terminal")]
    Terminal,
}

/// <summary>任务等待的唤醒通道（<c>waiting.on</c>）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DurableTaskWaitOn>))]
public enum DurableTaskWaitOn
{
    /// <summary>睡到检查点内声明的 UTC 唤醒时刻（<see cref="IDurableTaskContext.SleepUntil"/>）。</summary>
    [JsonStringEnumMemberName("time")]
    Time,

    /// <summary>等待子任务进入终态（allSettled / failFast 由 <see cref="DurableTaskWaitPolicy"/> 区分）。</summary>
    [JsonStringEnumMemberName("children")]
    Children,

    /// <summary>等待外部信号或显式唤醒。</summary>
    [JsonStringEnumMemberName("signal")]
    Signal,
}

/// <summary>子任务汇聚策略（<c>waiting.policy</c>）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DurableTaskWaitPolicy>))]
public enum DurableTaskWaitPolicy
{
    /// <summary>等全部子任务进入终态，子任务失败不提前打断。</summary>
    [JsonStringEnumMemberName("all-settled")]
    AllSettled,

    /// <summary>任一子任务失败即触发父级收敛并级联取消其余活跃子任务。</summary>
    [JsonStringEnumMemberName("fail-fast")]
    FailFast,
}

/// <summary>
/// <c>waiting{on, policy}</c> 的参数面：<see cref="On"/> 必填；
/// <see cref="Policy"/> 仅在 <see cref="On"/> 为 <see cref="DurableTaskWaitOn.Children"/> 时有意义。
/// </summary>
public sealed record DurableTaskWait(DurableTaskWaitOn On, DurableTaskWaitPolicy? Policy = null);
