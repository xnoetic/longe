using Longe.Core;

namespace Longe.Sandbox;

/// <summary>Stable error codes for per-call sandbox permission escalation (<c>SandboxEscalationError</c>).</summary>
public static class SandboxEscalationErrorCodes
{
    /// <summary>Escalation arguments are unpaired, blank, or not strictly wider than the current mode.</summary>
    public const string InvalidArgument = "SANDBOX_ESCALATION_INVALID_ARGUMENT";

    /// <summary>Approval service, policy state, or live initiating agent is unavailable.</summary>
    public const string Unavailable = "SANDBOX_ESCALATION_UNAVAILABLE";

    /// <summary>The user rejected the escalation request.</summary>
    public const string Rejected = "SANDBOX_ESCALATION_REJECTED";

    /// <summary>The escalation approval request was cancelled without caller abort.</summary>
    public const string Cancelled = "SANDBOX_ESCALATION_CANCELLED";
}

/// <summary>
/// <c>sandbox_permissions</c> 升级请求被判为非法或未获批时抛出（dsh <c>SandboxEscalationError</c>：
/// 落入 tool error 通道并带稳定 <c>SANDBOX_ESCALATION_*</c> 码）。
/// </summary>
public sealed class SandboxEscalationException(
    string message,
    string code = SandboxEscalationErrorCodes.InvalidArgument,
    Exception? inner = null)
    : HarnessException(code, message, inner)
{
    /// <inheritdoc />
    public override string ErrorName => "SandboxEscalationError";
}

/// <summary>
/// dsh <c>escalation.ts</c> 的移植：严格更宽阶梯、<c>sandbox_permissions</c>/<c>justification</c>
/// 配对校验、模型可见 denial/hint 文案与 <see cref="ApproveEscalationAsync"/> 的
/// fail-closed 顺序（相同或更窄直通 → 未知目标拒绝 → 无 approver → 无 agent → outcome 映射）。
/// 所有用户/模型可见文案与上游逐字节一致。
/// </summary>
public static class SandboxEscalation
{
    /// <summary>
    /// 严格更宽表：某次调用的有效模式可以升级到的目标。执行期判定，不烘进 schema——
    /// schema 的 enum 是封闭目标词表，而有效模式是 per-call 真相。请求值按原始字符串
    /// 判定（上游在 string 层比对），词表外值一律不更宽。
    /// </summary>
    public static bool IsStrictlyWider(SandboxPolicy effectiveMode, string? requestedMode)
        => effectiveMode switch
        {
            SandboxPolicy.ReadOnly => requestedMode is "workspace-write" or "danger-full-access",
            SandboxPolicy.WorkspaceWrite => requestedMode is "danger-full-access",
            _ => false,
        };

    /// <summary>
    /// 封闭的升级目标词表——一次调用可能升级到的全部模式（<c>read-only</c> 是地板，
    /// 没有任何调用向它升级）。凡 mounted 能力施加了 confinement 就广告完整词表。
    /// </summary>
    public static IReadOnlyList<SandboxPolicy> EscalationTargets { get; } =
        [SandboxPolicy.WorkspaceWrite, SandboxPolicy.DangerFullAccess];

    /// <summary>升级授权文本（dsh <c>escalationGuidance</c>），附在 denial 与 run_code 描述之后。</summary>
    public const string Guidance =
        " A sandbox escalation approves this complete program for one execution only. " +
        "Nested tools retain their own policies and approvals. " +
        "Request wider access only after evidence of a denial. " +
        "Earlier effects may already have completed: inspect them before explicitly retrying. " +
        "Programs are never replayed automatically.";

    /// <summary>模式的 kebab-case 字面量（dsh <c>SandboxMode</c> 词表）。</summary>
    /// <param name="mode">要命名的模式。</param>
    /// <returns><c>read-only</c> / <c>workspace-write</c> / <c>danger-full-access</c>。</returns>
    public static string ModeName(SandboxPolicy mode) => mode switch
    {
        SandboxPolicy.ReadOnly => "read-only",
        SandboxPolicy.WorkspaceWrite => "workspace-write",
        SandboxPolicy.DangerFullAccess => "danger-full-access",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown sandbox mode."),
    };

    /// <summary>解析 kebab 模式字面量；词表外值返回 false。</summary>
    /// <param name="value">原始字面量。</param>
    /// <param name="mode">解析出的模式；失败时为默认值。</param>
    /// <returns>是否为合法模式字面量。</returns>
    public static bool TryParseMode(string? value, out SandboxPolicy mode)
    {
        switch (value)
        {
            case "read-only":
                mode = SandboxPolicy.ReadOnly;
                return true;
            case "workspace-write":
                mode = SandboxPolicy.WorkspaceWrite;
                return true;
            case "danger-full-access":
                mode = SandboxPolicy.DangerFullAccess;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    /// <summary>
    /// 模型可见 denial 标记（dsh <c>sandboxDenialMarker</c>）：两个 enforcing family
    /// 共用同一句，模型不论拒绝来自 kernel 还是 provider fence 都能同样识别。
    /// </summary>
    /// <param name="mode">被拒绝调用生效的模式。</param>
    /// <returns>模型所见的标记行。</returns>
    public static string DenialMarker(SandboxPolicy mode)
        => $"[sandbox: file access denied under {ModeName(mode)} mode]";

    /// <summary>
    /// denial 附带的同回合升级提示（dsh <c>escalationHintMarker</c>）：
    /// nudge 落在判定点上，获准重试不依赖模型记住工具描述。
    /// </summary>
    /// <param name="subject">该 family 对被拒动作的名词（bash 用 <c>command</c>，fs 用 <c>operation</c>）。</param>
    /// <returns>模型所见的提示行。</returns>
    public static string EscalationHintMarker(string subject)
        => "[sandbox: escalation available — retry this exact " + subject +
           " once with sandbox_permissions (the narrowest wider mode that suffices)" +
           " + justification; the approval prompt asks the user]";

    /// <summary>
    /// 校验 schema 无法表达的配对：<c>sandbox_permissions</c> 与 <c>justification</c>
    /// 必须同来同往，且 justification 必须是非空句子。
    /// 重复当前有效模式的 <c>sandbox_permissions</c> 直接跳过校验（空 justification
    /// 不拒绝）；未给 <c>sandbox_permissions</c> 时空白 justification 视为未给——
    /// 非空白 justification 仍要求成对；仅变宽请求才要求非空理由。
    /// </summary>
    /// <param name="sandboxPermissions">原始 <c>sandbox_permissions</c> 参数（可空）。</param>
    /// <param name="justification">原始 <c>justification</c> 参数（可空）。</param>
    /// <param name="effectiveMode">本调用的当前有效模式；无 confining executor 时为 null。</param>
    /// <summary>
    /// 模型可见的 <c>sandbox_permissions</c> 参数说明（dsh
    /// <c>sandboxPermissionsDescription</c>）：escalation 规则住在这里而非工具描述。
    /// </summary>
    /// <param name="subject">被否认动作的名词（bash 为 <c>command</c>、fs 变更为 <c>operation</c>）。</param>
    public static string PermissionsDescription(string subject)
        => $"The narrowest wider sandbox mode for a one-shot retry of the exact {subject} the sandbox just denied; the retry asks the user for approval.";

    public static void ValidateEscalationArgs(
        string? sandboxPermissions, string? justification, SandboxPolicy? effectiveMode = null)
    {
        if (sandboxPermissions is not null && effectiveMode is { } mode
            && string.Equals(sandboxPermissions, ModeName(mode), StringComparison.Ordinal))
        {
            return;
        }

        // 空白 justification 在未给 sandbox_permissions 时等同缺席。
        var justificationGiven = sandboxPermissions is not null
            ? justification is not null
            : justification is not null && justification.Trim().Length > 0;
        var permissionsGiven = sandboxPermissions is not null
            || justification is not null && justification.Trim().Length > 0;
        if (!permissionsGiven && !justificationGiven)
        {
            return;
        }

        if (sandboxPermissions is not null && justification is null)
        {
            throw new SandboxEscalationException(
                "invalid escalation: sandbox_permissions requires a justification");
        }

        if (justificationGiven && sandboxPermissions is null)
        {
            throw new SandboxEscalationException(
                "invalid escalation: justification is only valid together with sandbox_permissions");
        }

        if (justification is not null && justification.Trim().Length == 0)
        {
            throw new SandboxEscalationException(
                "invalid justification: expected a non-empty sentence");
        }
    }

    /// <summary>
    /// 在执行任何东西之前结算一次沙箱权限请求。相同或更窄的请求沿用当前有效模式，不弹审批；
    /// 严格更宽的目标需要审批且只覆盖这一次调用；不受支持的目标、缺失审批
    /// 服务/agent、非授予结局全部在执行前抛出。
    /// </summary>
    /// <param name="requestedMode">请求的目标模式字面量（schema 钉在封闭词表内；词表外值按不更宽拒绝）。</param>
    /// <param name="justification">模型给出的一句话理由，逐字进入审计 reason。</param>
    /// <param name="effectiveMode">本调用的有效模式（session 覆盖 ?? 组合默认）。</param>
    /// <param name="subject">该 family 对被升级动作的名词（run_code 用 <c>program</c>）。</param>
    /// <param name="approver">审批通道；组合里没有时为 null。</param>
    /// <param name="agent">调用方 agent；无 agent 的执行（fail closed）为 null。</param>
    /// <param name="scope">审批请求挂到的 pipeline scope。</param>
    /// <param name="callId">审批提示附着的 tool-call id。</param>
    /// <param name="toolName">审批请求上记录的工具名。</param>
    /// <param name="cancellation">工具执行的 abort signal。</param>
    /// <returns>授予的模式，只被提出请求的这一次调用消费。</returns>
    public static async ValueTask<SandboxPolicy> ApproveEscalationAsync(
        string requestedMode,
        string justification,
        SandboxPolicy effectiveMode,
        string subject,
        IApprovalService? approver,
        IAgent? agent,
        AgentPipelineScope? scope,
        string callId,
        string toolName,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(requestedMode);
        var effectiveName = ModeName(effectiveMode);
        if (TryParseMode(requestedMode, out var requested)
            && (requested == effectiveMode || IsStrictlyWider(requested, effectiveName)))
        {
            return effectiveMode;
        }

        // 严格加宽是执行期检查：schema 钉住封闭目标词表，有效模式是 per-call 真相。
        if (!IsStrictlyWider(effectiveMode, requestedMode))
        {
            throw new SandboxEscalationException(
                $"sandbox escalation to \"{requestedMode}\" is not strictly wider than this call's current \"{effectiveName}\" mode");
        }

        if (approver is null)
        {
            throw new SandboxEscalationException(
                $"sandbox escalation to \"{requestedMode}\" requires approval, but no approval service is composed",
                SandboxEscalationErrorCodes.Unavailable);
        }

        if (agent is null || scope is null)
        {
            throw new SandboxEscalationException(
                $"sandbox escalation to \"{requestedMode}\" requires approval, but the call has no agent to route it through",
                SandboxEscalationErrorCodes.Unavailable);
        }

        // reason 自含审计：approval/asked 存的就是它，目标模式是授权身份的一部分。
        var outcome = await approver.RequestAsync(new ApprovalRequest(toolName, agent.Session)
        {
            Agent = agent,
            Scope = scope,
            CallId = callId,
            Reason = $"escalate sandbox to {requestedMode}: {justification}",
            DisplayReason = new Dictionary<string, string>
            {
                ["en"] = $"Allow this operation with {requestedMode} permissions: {justification}",
                ["zh"] = $"允许本次操作使用 {requestedMode} 权限：{justification}",
            },
            Cancellation = cancellation,
        }).ConfigureAwait(false);

        if (outcome == ApprovalOutcome.Cancelled && cancellation.IsCancellationRequested)
        {
            cancellation.ThrowIfCancellationRequested();
        }

        return outcome switch
        {
            // 词表成员资格已由严格加宽检查证明。
            ApprovalOutcome.AllowedOnce => ParseCheckedMode(requestedMode),
            ApprovalOutcome.Rejected => throw new SandboxEscalationException(
                $"the user rejected escalating this {subject} to \"{requestedMode}\"; it stays denied, so stop and explain instead of working around it",
                SandboxEscalationErrorCodes.Rejected),
            ApprovalOutcome.Cancelled => throw new SandboxEscalationException(
                $"approval for escalating to \"{requestedMode}\" was cancelled",
                SandboxEscalationErrorCodes.Cancelled),
            ApprovalOutcome.Unavailable => throw new SandboxEscalationException(
                $"sandbox escalation to \"{requestedMode}\" requires approval, but no approval channel is available",
                SandboxEscalationErrorCodes.Unavailable),
            _ => throw new SandboxEscalationException(
                $"sandbox escalation to \"{requestedMode}\" returned an unknown approval outcome",
                SandboxEscalationErrorCodes.Unavailable),
        };
    }

    private static SandboxPolicy ParseCheckedMode(string mode)
        => TryParseMode(mode, out var parsed)
            ? parsed
            : throw new SandboxEscalationException(
                $"sandbox escalation target \"{mode}\" is outside the closed vocabulary");
}
