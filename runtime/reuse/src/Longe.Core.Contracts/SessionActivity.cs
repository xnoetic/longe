namespace Longe.Core;

/// <summary>
/// Workspace archive admission 的两条 Context event：<c>workspace/session-activity</c>
/// 是 waterfall——每个 provider 把自己家族的非空 activity 前插到 <c>next()</c> 的结果上；
/// <c>workspace/session-stop</c> 是 parallel——provider 各自发起自家资源的停止请求，
/// 不等待运行中的工作 settle（dsh archive admission 的移植）。
/// </summary>
public static class WorkspaceArchiveEvents
{
    /// <summary><c>"workspace/session-activity"</c> waterfall event 名。</summary>
    public const string SessionActivity = "workspace/session-activity";

    /// <summary><c>"workspace/session-stop"</c> parallel event 名。</summary>
    public const string SessionStop = "workspace/session-stop";

    /// <summary>
    /// <c>"workspace/session-archived"</c> parallel event 名（dsh #7403）：归档 durable 写落定、停止请求派发之后，
    /// 接纳可选的后续工作。监听器只登记工作并返回；工作本身由提供方负责取消、失败报告与释放；
    /// 准入失败记为 contained error，不撤销归档。
    /// </summary>
    public const string SessionArchived = "workspace/session-archived";

    /// <summary>
    /// <c>"workspace/session-unarchiving"</c> parallel event 名（dsh #7403）：移除归档标记之前派发，
    /// 让提供方取消或结束进行中的后续工作；监听器失败使取消归档失败。
    /// </summary>
    public const string SessionUnarchiving = "workspace/session-unarchiving";
}

/// <summary>provider 各自声明的 <see cref="SessionActivity.Kind"/> 字面量。</summary>
public static class SessionActivityKinds
{
    /// <summary>Session 自己的 Agent 处于 running（含等待 approval/answer 的 turn）。</summary>
    public const string Turn = "turn";

    /// <summary>Session 拥有的未 settle 的后台 job。</summary>
    public const string Job = "job";

    /// <summary>Session 仍在 turn 内的 subagent 后代。</summary>
    public const string Subagent = "subagent";

    /// <summary>Session 的 schedule runtime 持有的活动提醒。</summary>
    public const string Schedule = "schedule";
}

/// <summary><see cref="WorkspaceArchiveEvents"/> 两条事件共用的请求载荷。</summary>
/// <param name="SessionId">被询问的 Session 身份。</param>
public sealed record SessionActivityRequest(string SessionId);

/// <summary>一项仍算 active 的资源（job/subagent/schedule 家族列出；turn 无 items）。</summary>
/// <param name="Id">provider 自己的资源身份。</param>
/// <param name="Label">可选单行标签；缺席时不序列化（上游 <c>label?</c>）。</param>
public sealed record SessionActivityItem(string Id, string? Label = null);

/// <summary>一个家族的 active 报告；有 item 语义的家族给出列表，否则只报 kind。</summary>
/// <param name="Kind">家族字面量（见 <see cref="SessionActivityKinds"/>）。</param>
/// <param name="Items">家族内未 settle 的资源；无 items 语义的家族为 <see langword="null"/>。</param>
public sealed record SessionActivity(string Kind, IReadOnlyList<SessionActivityItem>? Items = null);
