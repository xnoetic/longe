namespace Longe.Core;

/// <summary>Stable keys for trusted context attached to one tool invocation.</summary>
public static class ToolInvocationContextKeys
{
    /// <summary>The exact <see cref="Longe.Core.AgentPipelineScope"/> dispatching the tool.</summary>
    public static object AgentPipelineScope { get; } = new();

    /// <summary>
    /// The authoritative <see cref="Longe.Core.SessionId"/> owning the dispatching pipeline scope,
    /// stamped by the registry only when a real session is bound to the call (#1286).
    /// </summary>
    public static object SessionId { get; } = new();

    /// <summary>The exact process-local owner captured by the tool execution.</summary>
    public static object AgentOwner { get; } = new();

    /// <summary>
    /// The exact request-scoped <see cref="ToolInvocationContext"/> bound to this call,
    /// when the request assembler supplied one (per-request admission authority).
    /// </summary>
    public static object InvocationContext { get; } = new();

    /// <summary>
    /// The wire <c>callId</c> of the executing tool call. Always present: the registry stamps it
    /// for every dispatch so a tool body can correlate its result with durable events it appends.
    /// </summary>
    public static object ToolCallId { get; } = new();

    /// <summary>
    /// The direct parent call id of a nested dispatch (dsh <c>exec.parent</c>). Present only
    /// when the call was issued inside another tool call (for example a PTC subcall); a
    /// top-level call carries no entry.
    /// </summary>
    public static object ParentCallId { get; } = new();

    /// <summary>
    /// 适配器在成功路径上留下的两轴证据载体（#1029）：body 真实返回后 Core 的
    /// 整形/发布失败用它保留适配器已知的 boundary 与终态（仅当证据携带本次
    /// callId 时才被采信）。这是单次调用的轻量载体，不是调用证据账本；成功结算
    /// 不消费它，失败结算读取后即随调用回收。
    /// </summary>
    public static object InvocationEvidence { get; } = new();
}
