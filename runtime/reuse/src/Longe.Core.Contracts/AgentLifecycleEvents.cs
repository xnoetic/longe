using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>Why a turn closed.</summary>
public enum TurnEndKind
{
    /// <summary>The model owed no further response.</summary>
    [JsonStringEnumMemberName("completed")]
    Completed,

    /// <summary>Cancellation interrupted the live turn.</summary>
    [JsonStringEnumMemberName("aborted")]
    Aborted,

    /// <summary>Pre-step rejected the claimed batch.</summary>
    [JsonStringEnumMemberName("blocked")]
    Blocked,

    /// <summary>The turn failed.</summary>
    [JsonStringEnumMemberName("error")]
    Error,

    /// <summary>At least one step hit its output-token ceiling.</summary>
    [JsonStringEnumMemberName("max-tokens")]
    MaxTokens,

    /// <summary>A later persistence repair closed an orphaned turn.</summary>
    [JsonStringEnumMemberName("interrupted")]
    Interrupted,

    /// <summary>A successful tool outcome concluded the turn after its batch committed.</summary>
    [JsonStringEnumMemberName("concluded")]
    Concluded,

    /// <summary>
    /// A fork cut closed the turn in the inherited seed prefix; live turns never produce
    /// this value — only fork-seed construction may write it.
    /// </summary>
    [JsonStringEnumMemberName("forked")]
    Forked,
}

/// <summary>Structured facts for a failed model request or turn.</summary>
public sealed class LlmFailureSnapshot
{
    /// <summary>Creates one structured failure.</summary>
    /// <param name="message">Diagnostic text.</param>
    /// <param name="code">Stable provider-neutral failure code.</param>
    /// <param name="offloadImages">
    /// Positive count of image occurrences that must be durably offloaded before
    /// retry; only meaningful when <paramref name="code"/> is IMAGE_OFFLOAD_REQUIRED.
    /// </param>
    public LlmFailureSnapshot(string message, string code, int? offloadImages = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (offloadImages is not null && offloadImages <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offloadImages),
                "An offload-required failure must name at least one image occurrence.");
        }

        Message = message;
        Code = code;
        OffloadImages = offloadImages;
    }

    /// <summary>Gets the diagnostic text.</summary>
    public string Message { get; }

    /// <summary>Gets the stable provider-neutral failure code.</summary>
    public string Code { get; }

    /// <summary>Gets the required durable image-offload count, when the failure carries one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OffloadImages { get; }
}

/// <summary>Durable reason recorded on <c>turn/end</c>.</summary>
public sealed class TurnEndReason
{
    /// <summary>Creates a turn-end reason.</summary>
    /// <param name="kind">The reason kind.</param>
    /// <param name="abortReason">Required when <paramref name="kind"/> is <see cref="TurnEndKind.Aborted"/>.</param>
    /// <param name="error">Required when <paramref name="kind"/> is <see cref="TurnEndKind.Error"/>.</param>
    public TurnEndReason(
        TurnEndKind kind,
        AgentCancelCause? abortReason = null,
        LlmFailureSnapshot? error = null)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        Kind = kind;
        AbortReason = kind == TurnEndKind.Aborted
            ? abortReason ?? throw new ArgumentNullException(nameof(abortReason))
            : abortReason is null ? null : throw new ArgumentException(
                "Only aborted turns carry a cancel cause.",
                nameof(abortReason));
        Error = kind == TurnEndKind.Error
            ? error ?? throw new ArgumentNullException(nameof(error))
            : error is null ? null : throw new ArgumentException(
                "Only error turns carry a failure snapshot.",
                nameof(error));
    }

    /// <summary>A naturally completed turn.</summary>
    public static TurnEndReason Completed { get; } = new(TurnEndKind.Completed);

    /// <summary>A pre-step rejection with no entered step.</summary>
    public static TurnEndReason Blocked { get; } = new(TurnEndKind.Blocked);

    /// <summary>A turn that hit an output-token ceiling.</summary>
    public static TurnEndReason MaxTokens { get; } = new(TurnEndKind.MaxTokens);

    /// <summary>A successful tool outcome concluded the turn.</summary>
    public static TurnEndReason Concluded { get; } = new(TurnEndKind.Concluded);

    /// <summary>A turn closed by a fork cut; only seed construction may write it.</summary>
    public static TurnEndReason Forked { get; } = new(TurnEndKind.Forked);

    /// <summary>Gets the reason kind.</summary>
    public TurnEndKind Kind { get; }

    /// <summary>Gets the abort cause when this reason is aborted.</summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentCancelCause? AbortReason { get; }

    /// <summary>Gets the structured failure when this reason is an error.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LlmFailureSnapshot? Error { get; }

    /// <summary>Creates an aborted-turn reason.</summary>
    /// <param name="cause">The first cancellation cause that won.</param>
    /// <returns>The aborted reason.</returns>
    public static TurnEndReason Aborted(AgentCancelCause cause) => new(TurnEndKind.Aborted, cause);

    /// <summary>Creates a failed-turn reason.</summary>
    /// <param name="error">Structured failure facts.</param>
    /// <returns>The error reason.</returns>
    public static TurnEndReason Failed(LlmFailureSnapshot error) => new(TurnEndKind.Error, error: error);
}

/// <summary>Payload of <c>turn/start</c>.</summary>
public sealed class TurnStartEventData
{
    /// <summary>Creates a turn-start payload.</summary>
    /// <param name="turn">The newly opened turn number.</param>
    public TurnStartEventData(long turn)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        Turn = turn;
    }

    /// <summary>Gets the newly opened turn number.</summary>
    public long Turn { get; }
}

/// <summary>Payload of <c>turn/end</c>.</summary>
public sealed class TurnEndEventData
{
    /// <summary>Creates a turn-end payload.</summary>
    /// <param name="turn">The closed turn number.</param>
    /// <param name="reason">Why the turn closed.</param>
    public TurnEndEventData(long turn, TurnEndReason reason)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        Turn = turn;
        Reason = reason ?? throw new ArgumentNullException(nameof(reason));
    }

    /// <summary>Gets the closed turn number.</summary>
    public long Turn { get; }

    /// <summary>Gets why the turn closed.</summary>
    public TurnEndReason Reason { get; }
}

/// <summary>Payload of <c>step/start</c> and <c>step/end</c>.</summary>
public sealed class StepBoundaryEventData
{
    /// <summary>Creates a step boundary payload.</summary>
    /// <param name="turn">The owning turn number.</param>
    /// <param name="step">The step number within that turn.</param>
    public StepBoundaryEventData(long turn, long step)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        Turn = turn;
        Step = step;
    }

    /// <summary>Gets the owning turn number.</summary>
    public long Turn { get; }

    /// <summary>Gets the step number within the turn.</summary>
    public long Step { get; }
}

/// <summary>Payload of <c>tool/call</c>.</summary>
public sealed class ToolCallEventData
{
    /// <summary>Creates a tool-call payload.</summary>
    /// <param name="turn">The owning turn number.</param>
    /// <param name="step">The owning step number.</param>
    /// <param name="callId">Model-supplied correlation id.</param>
    /// <param name="name">Requested tool name.</param>
    /// <param name="arguments">Exact argument JSON produced by the model.</param>
    /// <param name="implementation">可选 detached 实现身份。</param>
    /// <param name="replay">
    /// 可选 durable 重放声明；唯一合法值是 <see cref="ToolReplayStates.Safe"/>，
    /// 缺席即不可重放。
    /// </param>
    /// <param name="replayIdentity">
    /// managed/MCP 工具的可选跨进程稳定身份；缺此字段的 durable 记录永不自动重放。
    /// </param>
    [System.Text.Json.Serialization.JsonConstructor]
    public ToolCallEventData(
        long turn,
        long step,
        string callId,
        string name,
        string arguments,
        ToolImplementationIdentity? implementation = null,
        string? replay = null,
        ToolReplayIdentity? replayIdentity = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(arguments);
        if (replay is not null && replay != ToolReplayStates.Safe)
        {
            throw new ArgumentException(
                $"tool/call replay must be \"{ToolReplayStates.Safe}\" or omitted.",
                nameof(replay));
        }

        Turn = turn;
        Step = step;
        CallId = callId;
        Name = name;
        Arguments = arguments;
        Implementation = implementation;
        Replay = replay;
        ReplayIdentity = replayIdentity;
    }

    /// <summary>Gets the owning turn number.</summary>
    public long Turn { get; }

    /// <summary>Gets the owning step number.</summary>
    public long Step { get; }

    /// <summary>获取模型提供的关联 id。</summary>
    public string CallId { get; }

    /// <summary>获取请求的工具名。</summary>
    public string Name { get; }

    /// <summary>获取模型产出的原始参数 JSON。</summary>
    public string Arguments { get; }

    /// <summary>获取可选的 detached 实现身份。</summary>
    public ToolImplementationIdentity? Implementation { get; }

    /// <summary>
    /// 获取 durable 重放声明：注册谓词在 declare 期对已验证参数证明可重放时为
    /// <see cref="ToolReplayStates.Safe"/>，否则 <see langword="null"/>。版本内可选
    /// 字段——该词表引入前写的日志一律按不可重放读。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Replay { get; }

    /// <summary>
    /// 获取 durable 跨进程重放身份；旧日志与 WASM-only 身份（后者用
    /// <see cref="Implementation"/>）为 <see langword="null"/>。版本内可选字段——
    /// 缺此记录的调用永不自动重放。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ToolReplayIdentity? ReplayIdentity { get; }
}

/// <summary><c>tool/call</c> 可选 <c>replay</c> 字段的封闭词表。</summary>
public static class ToolReplayStates
{
    /// <summary>
    /// 持久化的调用声明自身可重放：其注册谓词对已验证参数返回
    /// <see langword="true"/>。重跑仍需当前时双重校验（谓词 + 实现身份）与完整
    /// 权限/审批流水线。
    /// </summary>
    public const string Safe = "safe";
}
