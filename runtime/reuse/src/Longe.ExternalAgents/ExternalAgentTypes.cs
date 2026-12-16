using System.Text.Json.Nodes;

namespace Longe.ExternalAgents;

/// <summary>外部 agent provider 的可用状态。</summary>
public enum ExternalAgentStatus
{
    /// <summary>尚未探测或探测结果未知。</summary>
    Unknown,

    /// <summary>可执行文件已找到且版本探测成功，可以开会话。</summary>
    Available,

    /// <summary>探测失败（可执行文件缺席或版本探测超时）。</summary>
    Unavailable,

    /// <summary>运行期故障；详情在 <see cref="ExternalAgentDescriptor.StatusDetail"/>。</summary>
    Error,
}

/// <summary>
/// 一个已注册外部 agent 的静态描述：provider 自报身份与最近一次探测结论。
/// 由 <see cref="IExternalAgents"/> 返回给消费者与 client module 展示。
/// </summary>
public sealed record ExternalAgentDescriptor
{
    /// <summary>provider 实例 id（与 <see cref="IExternalAgentRuntime.Id"/> 一致）。</summary>
    public required string Id { get; init; }

    /// <summary>人类可读显示名。</summary>
    public required string DisplayName { get; init; }

    /// <summary>协议/驱动种类（<c>acp</c>、<c>codex-app-server</c>、<c>claude-stream-json</c>、<c>cli-oneshot</c> 等）。</summary>
    public required string Protocol { get; init; }

    /// <summary>探测到的版本字符串；未探测到为 <see langword="null"/>。</summary>
    public string? Version { get; init; }

    /// <summary>最近一次探测状态。</summary>
    public ExternalAgentStatus Status { get; init; } = ExternalAgentStatus.Unknown;

    /// <summary>状态的人类可读细节（探测失败原因等）。</summary>
    public string? StatusDetail { get; init; }

    /// <summary>是否支持多轮常驻会话（false 为一次性 CLI 兜底）。</summary>
    public bool SupportsSessions { get; init; } = true;

    /// <summary>
    /// 显式 capability：本 provider 是否可以被 subagent/委派路径选为
    /// 直接回合执行器（一次性 <c>codex exec</c> 类兜底为 true；
    /// 常驻会话 provider 一般不走这条路径）。未声明（false）时
    /// <c>RunOneShotAsync</c> 路由不得把委派落到该 provider。
    /// </summary>
    public bool SupportsDirectTurn { get; init; }

    /// <summary>是否支持会话恢复。</summary>
    public bool SupportsResume { get; init; }

    /// <summary>是否支持外部进程发起的权限请求转发。</summary>
    public bool SupportsPermissionForwarding { get; init; }
}

/// <summary>
/// 传给外部 agent 的限定作用域 MCP 服务端声明（#587 loopback 端点经此下发）。
/// </summary>
public sealed record ExternalMcpServerRef
{
    /// <summary>MCP server 名（协议内 namespace）。</summary>
    public required string Name { get; init; }

    /// <summary>Streamable HTTP 端点 URL（loopback）。</summary>
    public required Uri Url { get; init; }

    /// <summary>需要附带在请求上的静态头（含 token）。</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
}

/// <summary>
/// 会话启动规格：工作目录、可选宿主侧审批身份与透传的 MCP 服务端集合。
/// </summary>
public sealed record ExternalAgentSessionSpec
{
    /// <summary>外部进程的工作目录；必须绝对路径。</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>
    /// 审批归属性命所系的 longe 会话：provider 进程的权限请求以它的名义走
    /// <see cref="Longe.Core.IApprovalService"/>，审批/提问照常出现在该会话的各端。
    /// 为 <see langword="null"/> 时权限请求一律以 Unavailable 拒绝（fail closed）。
    /// </summary>
    public Longe.Core.ISession? OwnerSession { get; init; }

    /// <summary>可选精确 pipeline scope；审批 listener 的 scope 归属依据。</summary>
    public Longe.Core.AgentPipelineScope? OwnerScope { get; init; }

    /// <summary>要透传给外部 agent 的限定作用域 MCP 服务端集合。</summary>
    public IReadOnlyList<ExternalMcpServerRef>? McpServers { get; init; }
}

/// <summary>
/// 一条已打开（或已恢复）外部 agent 会话的可观察身份。
/// <see cref="IExternalAgentSessionHandle"/> 是它的活跃句柄。
/// </summary>
public sealed record ExternalAgentSessionInfo
{
    /// <summary>注册表面分配的会话句柄 id（进程内唯一，非 provider 原生 id）。</summary>
    public required string Id { get; init; }

    /// <summary>拥有它的 provider id。</summary>
    public required string AgentId { get; init; }

    /// <summary>provider 原生会话标识（ACP sessionId、codex threadId、claude session id）；恢复依据。</summary>
    public string? ProviderSessionId { get; init; }

    /// <summary>会话工作目录。</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>是否仍是活跃句柄（进程死亡/关闭后为 false）。</summary>
    public bool IsAlive { get; init; }
}

/// <summary>流式更新的类别。</summary>
public enum ExternalAgentUpdateKind
{
    /// <summary>assistant 正文增量。</summary>
    TextDelta,

    /// <summary>思考/推理增量。</summary>
    ThinkingDelta,

    /// <summary>工具调用开始/更新（payload 为 provider 原文形状）。</summary>
    ToolCall,

    /// <summary>工具结果。</summary>
    ToolResult,

    /// <summary>provider 侧进度/状态提示。</summary>
    Status,
}

/// <summary>一次回合流式投递的一条更新。</summary>
public sealed record ExternalAgentUpdate
{
    /// <summary>更新类别。</summary>
    public required ExternalAgentUpdateKind Kind { get; init; }

    /// <summary>文本类更新的增量文本。</summary>
    public string? Text { get; init; }

    /// <summary>结构化负载（tool-call/tool-result/status 的 provider 原文）。</summary>
    public JsonObject? Payload { get; init; }
}

/// <summary>回合终止原因。</summary>
public enum ExternalAgentStopReason
{
    /// <summary>正常完成。</summary>
    Completed,

    /// <summary>经 <c>CancelAsync</c> 取消。</summary>
    Cancelled,

    /// <summary>provider 进程死亡或协议断裂。</summary>
    Failed,
}

/// <summary>一次 prompt 回合的最终结果；流式更新已全部排空后才返回。</summary>
public sealed record ExternalPromptResult
{
    /// <summary>终止原因。</summary>
    public required ExternalAgentStopReason StopReason { get; init; }

    /// <summary>汇总文本（各 text-delta 拼接；失败时为错误摘要）。</summary>
    public string? Text { get; init; }

    /// <summary>失败时的稳定错误码（<see cref="ExternalAgentErrorCodes"/>）。</summary>
    public string? ErrorCode { get; init; }

    /// <summary>失败细节。</summary>
    public string? ErrorDetail { get; init; }
}

/// <summary>外部 agent 领域稳定错误码。</summary>
public static class ExternalAgentErrorCodes
{
    /// <summary>provider id 未注册。</summary>
    public const string UnknownAgent = "EXTERNAL_AGENT_UNKNOWN";

    /// <summary>重复注册同一 provider id。</summary>
    public const string DuplicateAgent = "EXTERNAL_AGENT_DUPLICATE";

    /// <summary>provider 探测不可用，不能开会话。</summary>
    public const string Unavailable = "EXTERNAL_AGENT_UNAVAILABLE";

    /// <summary>会话句柄不存在或已关闭。</summary>
    public const string UnknownSession = "EXTERNAL_AGENT_UNKNOWN_SESSION";

    /// <summary>该连接同一时间已有一个回合在跑（一连接一回合）。</summary>
    public const string TurnInFlight = "EXTERNAL_AGENT_TURN_IN_FLIGHT";

    /// <summary>provider 进程死亡或协议断裂；不重放未确认工作。</summary>
    public const string Dead = "EXTERNAL_AGENT_DEAD";

    /// <summary>协议帧畸形或协商失败。</summary>
    public const string ProtocolError = "EXTERNAL_AGENT_PROTOCOL";

    /// <summary>权限请求没有可用的审批归属（无 OwnerSession / 无审批服务）。</summary>
    public const string ApprovalUnavailable = "EXTERNAL_AGENT_APPROVAL_UNAVAILABLE";

    /// <summary>连接池已满。</summary>
    public const string PoolExhausted = "EXTERNAL_AGENT_POOL_EXHAUSTED";
}

/// <summary>外部 agent 领域异常。</summary>
public sealed class ExternalAgentsException : Exception
{
    /// <summary>创建带稳定码的领域失败。</summary>
    public ExternalAgentsException(string code, string message, Exception? inner = null)
        : base($"[{code}] {message}", inner)
    {
        Code = code;
    }

    /// <summary>稳定错误码。</summary>
    public string Code { get; }
}
