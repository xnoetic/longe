using System.Text.Json.Serialization;

namespace Longe.Core;

// 说明：boundary 的可空字段按 WhenWritingNull 序列化（缺席 = 未知，不写出
// "field":null），与 durable same-version 语义一致。

/// <summary>
/// 一次外部调用的执行确定性（execution certainty）——只回答「远端是否已经执行」，
/// 不回答「交付是否成功」，也不把传输失败当成未执行（#1029）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvocationExecutionCertainty>))]
public enum InvocationExecutionCertainty
{
    /// <summary>宿主能证明调用尚未交给 transport 的本地拒绝：参数/策略/审批在 dispatch 之前拒绝，或请求帧在写入前即失败。</summary>
    DefinitelyNotDispatched,

    /// <summary>可能已发送/执行但缺少可信终态：发送期间崩溃、回复丢失、调用方超时、取消未确认。</summary>
    OutcomeUnknown,

    /// <summary>收到匹配 operation/attempt 的终态证据；业务成功与业务失败都算 Completed，不以 Completed 表示成功。</summary>
    Completed,
}

/// <summary>
/// 交付/发布状态轴——与执行确定性正交：业务已完成但输出发布失败时，执行仍为
/// <see cref="InvocationExecutionCertainty.Completed"/>，交付轴单独记失败（#1029）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvocationDeliveryStatus>))]
public enum InvocationDeliveryStatus
{
    /// <summary>未交付（本地拒绝或请求帧未写出）。</summary>
    NotDelivered,

    /// <summary>已交付：远端返回匹配的终态，或输出已发布。</summary>
    Delivered,

    /// <summary>发送/发布路径失败，交付结果不可证。</summary>
    DeliveryFailed,

    /// <summary>交付结果未知（超时、断链、取消未确认）。</summary>
    DeliveryUnknown,
}

/// <summary>业务终态轴：只描述远端返回的业务结果，transport 失败不落入此轴。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvocationBusinessOutcome>))]
public enum InvocationBusinessOutcome
{
    /// <summary>尚未得到业务终态证据（与执行确定性 OutcomeUnknown 配套）。</summary>
    Unknown,

    /// <summary>远端确认业务成功。</summary>
    Succeeded,

    /// <summary>远端确认业务失败（例如 MCP <c>isError:true</c>）；仍然是 Completed，不是成功。</summary>
    Failed,
}

/// <summary>
/// 重试处置：默认不自动重放副作用调用；只有 <see cref="SafeToRetryNotDispatched"/>
/// 来自宿主可证明「尚未派发」的证据（本地拒绝或请求帧在写前失败），任何
/// <c>OutcomeUnknown</c> 一律人工/调用者核对（#1029）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvocationRetryDisposition>))]
public enum InvocationRetryDisposition
{
    /// <summary>当前没有任何可自动重试结论（调用已派发但结果未知，或证据不足）。</summary>
    ManualVerificationRequired,

    /// <summary>宿主能证明尚未派发（本地拒绝或请求帧未写出），可安全重试。</summary>
    SafeToRetryNotDispatched,

    /// <summary>调用已到达终态（业务成功或业务失败），物化终态已返回给调用者，不得重放。</summary>
    CompletedNoRetry,

    /// <summary>调用方取消：可以重新发起一个新的调用意图，但不得假设旧调用未生效。</summary>
    CanceledNoAutomaticRetry,
}

/// <summary>
/// 记录 dispatch 阶段证据的位置（最靠近实际 dispatch 的边界）：从本地准备到远端终态。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvocationDispatchStage>))]
public enum InvocationDispatchStage
{
    /// <summary>尚未进入工具管线（声明/解析/策略阶段）。</summary>
    LocalPrecheck,

    /// <summary>已通过本地决策，正准备写出请求帧。</summary>
    Prepared,

    /// <summary>请求帧已写出，等待远端响应。</summary>
    RequestSent,

    /// <summary>已收到并解析匹配的终态证据。</summary>
    TerminalObserved,

    /// <summary>已派发但等待终态期间失败（崩溃/断链/超时）。</summary>
    DispatchedUnknown,
}

/// <summary>
/// 某条证据的观察来源：由最靠近实际 dispatch 的适配器在调用路径中实时记录；
/// 禁止事后根据异常类型补造「未派发」证明。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvocationEvidenceSource>))]
public enum InvocationEvidenceSource
{
    /// <summary>未声明来源的缺省证据（只允许用于测试脚手架，不得用作生产未派发证明）。</summary>
    Unspecified,

    /// <summary>调用前本地守卫/参数/策略阶段观察。</summary>
    LocalGuard,

    /// <summary>本地审批或策略决策阶段观察。</summary>
    PolicyDecision,

    /// <summary>本地 transport 拒绝：连接尚未建立或已确认断开，请求未交给 transport。</summary>
    TransportPrecheck,

    /// <summary>请求帧写出已开始但未确认完成：字节可能已部分交付，不能据此推出「未派发」。</summary>
    RequestFrameWrite,

    /// <summary>请求帧已写出，等待远端响应期间观察。</summary>
    RequestFrameWriteCompleted,

    /// <summary>远端返回了匹配的终态证据。</summary>
    RemoteTerminalObservation,

    /// <summary>调用方取消观察。</summary>
    CallerCancellation,

    /// <summary>适配器自有低层观察（如 worker 会话死亡与请求帧是否写出）。</summary>
    AdapterObservation,
}

/// <summary>
/// 一次外部调用的两轴证据：execution certainty（是否已执行）与
/// delivery/publication status（是否已交付/发布），外加业务终态、重试处置、
/// dispatch 阶段与观察来源。
/// 复用现有 operation/session 身份概念（<see cref="OperationId"/> 即工具 callId，
/// <see cref="Attempt"/> 为同一操作内的尝试序号），不新建业务事务账本（#1029）。
/// </summary>
public sealed class ToolInvocationEvidence
{
    /// <summary>
    /// 证据载体的结构版本；跨 ALC 形状回退据此判别（与 <c>RemoteFailures</c> 同一条
    /// 结构化规则）。字段增删即递增；旧读者遇到未知版本拒绝采信而不是猜测字段。
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary>构造一条证据。</summary>
    /// <param name="operationId">调用关联 id（工具 callId 或等价外部 operation 名）。</param>
    /// <param name="attempt">同一 operation 内的尝试序号，从 1 开始。</param>
    /// <param name="stage">记录该证据时的 dispatch 阶段。</param>
    /// <param name="source">该证据的实时观察点来源。</param>
    /// <param name="execution">执行确定性。</param>
    /// <param name="delivery">交付/发布状态。</param>
    /// <param name="business">业务终态。</param>
    /// <param name="retry">重试处置。</param>
    /// <param name="boundary">可选 boundary identity（connection/activation 代次等）；缺席表示无法提供，不得伪造。</param>
    /// <param name="sanitizedCause">已脱敏的短因由；永不携带凭据、原始业务数据或 provider 原文。</param>
    public ToolInvocationEvidence(
        string operationId,
        int attempt,
        InvocationDispatchStage stage,
        InvocationEvidenceSource source,
        InvocationExecutionCertainty execution,
        InvocationDeliveryStatus delivery,
        InvocationBusinessOutcome business,
        InvocationRetryDisposition retry,
        InvocationBoundaryIdentity? boundary = null,
        string? sanitizedCause = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(operationId);
        if (attempt < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(attempt), attempt, "Attempt numbers start at 1.");
        }

        OperationId = operationId;
        Attempt = attempt;
        Stage = stage;
        Source = source;
        Execution = execution;
        Delivery = delivery;
        Business = business;
        Retry = retry;
        Boundary = boundary;
        SanitizedCause = sanitizedCause;
    }

    /// <summary>该载体的结构版本；用于跨 ALC 结构化判别。</summary>
    public int Version => CurrentVersion;

    /// <summary>调用关联 id（operation identity）。</summary>
    public string OperationId { get; }

    /// <summary>同一 operation 内的尝试序号（1 = 首次 dispatch）。</summary>
    public int Attempt { get; }

    /// <summary>记录该证据的 dispatch 阶段。</summary>
    public InvocationDispatchStage Stage { get; }

    /// <summary>该证据的实时观察点来源；<see cref="InvocationEvidenceSource.Unspecified"/> 不得用作生产未派发证明。</summary>
    public InvocationEvidenceSource Source { get; }

    /// <summary>执行确定性轴。</summary>
    public InvocationExecutionCertainty Execution { get; }

    /// <summary>交付/发布状态轴。</summary>
    public InvocationDeliveryStatus Delivery { get; }

    /// <summary>业务终态轴。</summary>
    public InvocationBusinessOutcome Business { get; }

    /// <summary>重试处置。</summary>
    public InvocationRetryDisposition Retry { get; }

    /// <summary>boundary identity；缺席表示调用方未能提供，不是「无边界」。</summary>
    public InvocationBoundaryIdentity? Boundary { get; }

    /// <summary>已脱敏短因由；不得包含凭据或原始业务数据。</summary>
    public string? SanitizedCause { get; }

    /// <summary>返回一条只替换交付轴（保留已有执行确定性与业务终态）的副本。</summary>
    /// <param name="delivery">新的交付/发布状态。</param>
    /// <param name="cause">可选的附加因由。</param>
    /// <returns>交付轴已更新的新证据。</returns>
    public ToolInvocationEvidence WithDelivery(InvocationDeliveryStatus delivery, string? cause = null)
        => new(
            OperationId,
            Attempt,
            Stage,
            Source,
            Execution,
            delivery,
            Business,
            Retry,
            Boundary,
            cause ?? SanitizedCause);
}

/// <summary>
/// 可选 boundary identity（connection epoch / activation generation / 远端契约版本）。
/// R02 的生命周期 registry 负责提供实例；本类型只是证据中的可空槽位，不构成第二份
/// 生命周期账本。字段语义、名称与可空性与 R02 <c>BoundaryIdentityView</c> 同域对齐：
/// <c>(AdapterKind, InstanceId, MountId, ActivationGeneration, ConnectionEpoch, ContractVersion)</c>。
/// epoch 是适配器自有的展示字符串（session token / ordinal），本类型不解析、不假设数值；
/// 未知字段一律空，不得把逻辑名伪造成唯一实例 id。
/// </summary>
public sealed class InvocationBoundaryIdentity
{
    /// <summary>构造一个 boundary identity。</summary>
    /// <param name="adapterKind">适配器种类（如 <c>mcp</c>/<c>wasm</c>/<c>typert</c>）。</param>
    /// <param name="instanceId">适配器实例的可展示标识；不保证全局唯一，与代次字段一起解释。</param>
    /// <param name="mountId">挂载标识；无分层挂载时可为 null。</param>
    /// <param name="activationGeneration">Cordis activation/fiber generation（宿主插件激活代次）；未知为 null。</param>
    /// <param name="connectionEpoch">适配器自有的连接代次展示字符串（session token / ordinal）；未知为 null，不解析为数值。</param>
    /// <param name="contractVersion">远端声明的契约版本；未知为 null。</param>
    public InvocationBoundaryIdentity(
        string adapterKind,
        string instanceId,
        string? mountId = null,
        long? activationGeneration = null,
        string? connectionEpoch = null,
        string? contractVersion = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(adapterKind);
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        AdapterKind = adapterKind;
        InstanceId = instanceId;
        MountId = mountId;
        ActivationGeneration = activationGeneration;
        ConnectionEpoch = connectionEpoch;
        ContractVersion = contractVersion;
    }

    /// <summary>适配器种类。</summary>
    public string AdapterKind { get; }

    /// <summary>适配器实例的可展示标识；不保证唯一，必须与代次字段一起解释。</summary>
    public string InstanceId { get; }

    /// <summary>挂载标识；无分层挂载时为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MountId { get; }

    /// <summary>Cordis activation/fiber generation（宿主插件激活代次）；未知为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ActivationGeneration { get; }

    /// <summary>适配器自有的连接代次展示字符串；未知为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConnectionEpoch { get; }

    /// <summary>远端契约版本；未知为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContractVersion { get; }
}

/// <summary>
/// 由最靠近 dispatch 的适配器实现：异常携带两轴证据，让工具管线无需解析
/// 适配器私有异常类型即可保留保守分类（#1029）。结构化判别优先于类型判别。
/// </summary>
public interface IToolInvocationEvidenceException
{
    /// <summary>该失败携带的两轴证据；缺席表示适配器无法提供。</summary>
    ToolInvocationEvidence? InvocationEvidence { get; }
}
