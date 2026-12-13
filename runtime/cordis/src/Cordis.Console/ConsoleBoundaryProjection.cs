using Cordis.Supervision;

namespace Cordis.Console;

/// <summary>
/// 控制台边界投影的共享常量与只读 wire 词汇。投影是各适配器权威生命周期的
/// 诊断投影，不是第二套状态机：身份、状态、错误类别全部来自
/// <see cref="IBoundaryStateRegistry"/> 或调用方提供的证据来源。
/// </summary>
public static class ConsoleBoundaryProjection
{
    /// <summary>
    /// 边界/证据投影的 wire 版本。兼容新增字段不递增；不兼容的语义变化才递增，
    /// 届时旧客户端必须拒绝渲染并提示升级，而不是猜测字段语义。
    /// </summary>
    public const int Version = 1;

    /// <summary>注册表服务缺席时的 <c>reason</c>：不可用，不是「没有边界」。</summary>
    public const string RegistryAbsentReason = "boundary-registry-absent";

    /// <summary>证据来源服务缺席时的 <c>reason</c>：不可观察，不是「没有调用」，也不是「历史未保留」。</summary>
    public const string EvidenceSourceAbsentReason = "evidence-source-absent";

    /// <summary>证据来源声明了本控制台不支持的投影版本。</summary>
    public const string UnsupportedEvidenceVersionReason = "unsupported-evidence-projection-version";
}

/// <summary>
/// 一条外部调用证据的只读投影。两轴显式分开：execution certainty 描述远端
/// 是否可能已执行，delivery/publication 描述交付/发布结局；业务终态单独记录。
/// 本记录只承载结构化类别与脱敏 cause，不承载原始 payload 或凭据。
/// </summary>
/// <param name="OperationId">调用关联标识（工具 callId 或等价外部 operation 名）。</param>
/// <param name="Attempt">同一 operation 内的尝试序号（从 1 开始）。</param>
/// <param name="RowKey">由证据来源盖章的稳定行身份（例如 session id + event seq）；仅用于展示排序/去重与 UI key，不构成 operation 的全局唯一性。</param>
/// <param name="Boundary">该调用归属的边界身份；未知为 null，不伪造。</param>
/// <param name="DispatchStage">本地派发阶段（最靠近 dispatch 的观察位置）。</param>
/// <param name="ObservationSource">该阶段的实时观察来源类别（适配器自述的结构化名）。</param>
/// <param name="ExecutionCertainty">definitely-not-dispatched / outcome-unknown / completed。</param>
/// <param name="DeliveryStatus">not-delivered / delivered / delivery-failed / delivery-unknown。</param>
/// <param name="BusinessOutcome">业务终态类别；不可得为 null。</param>
/// <param name="RetryDisposition">重试裁决类别（人工/调用方核对等）；不构成自动重试动作。</param>
/// <param name="QueryEntry">可信的业务结果查询入口描述（仅当 provider 实际支持时由薄桥填充）；不可用为 null，控制台不得伪造。</param>
/// <param name="Cause">脱敏后的原因摘要；无则为 null。</param>
/// <param name="ObservedAt">该证据被投影观察的时间（UTC），不是远端业务时间。</param>
public sealed record ConsoleInvocationEvidenceEntryProjection(
    string OperationId,
    int Attempt,
    string? RowKey,
    BoundaryIdentityView? Boundary,
    string? DispatchStage,
    string? ObservationSource,
    string ExecutionCertainty,
    string DeliveryStatus,
    string? BusinessOutcome,
    string RetryDisposition,
    string? QueryEntry,
    string? Cause,
    DateTimeOffset ObservedAt);

/// <summary>
/// 调用证据快照。<see cref="Available"/> 为 false 表示该来源当前无法回答
/// （例如依赖的 session-query 服务未挂载），<see cref="UnavailableReason"/> 给出结构化
/// 原因；此时不得渲染为「无调用」或「历史未保留」。<see cref="Authority"/> 描述事实
/// 来源（例如既有 session-event-store），不含凭据；<see cref="HistoryRetained"/> 只在
/// 可用时有意义。
/// </summary>
/// <param name="Available">来源当前是否能给出可投影证据。</param>
/// <param name="UnavailableReason">不可用时的结构化原因；可用时为 null。</param>
/// <param name="Authority">事实来源描述；用于诊断回链，不含凭据。</param>
/// <param name="HistoryRetained">权威是否保留可投影的调用历史。</param>
/// <param name="Entries">当前可投影的证据条目。</param>
public sealed record ConsoleInvocationEvidenceSnapshot(
    bool Available,
    string? UnavailableReason,
    string Authority,
    bool HistoryRetained,
    IReadOnlyList<ConsoleInvocationEvidenceEntryProjection> Entries);

/// <summary>
/// 调用证据的可选来源缝：产品薄桥把既有 receipt / event authority 转换为本
/// 通用投影后经 Context 提供。缺席表示历史是否保留不可观察（不是「没有调用」，
/// 也不是权威确实不保留历史），控制台不得显示为成功或空集成功。实现不得阻塞、
/// 不得输出凭据或原始 payload。
/// </summary>
public interface IConsoleInvocationEvidenceSource
{
    /// <summary>本来源实现的投影版本，必须与 <see cref="ConsoleBoundaryProjection.Version"/> 一致。</summary>
    int ProjectionVersion { get; }

    /// <summary>读取当前可投影的调用证据。</summary>
    ValueTask<ConsoleInvocationEvidenceSnapshot> SnapshotAsync(CancellationToken cancellation = default);
}
