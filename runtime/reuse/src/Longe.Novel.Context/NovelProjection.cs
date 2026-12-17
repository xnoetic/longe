using Longe.Novel.Core;

namespace Longe.Novel.Context;

/// <summary>派生维护状态（按文档粒度；不把“未提取”计为已覆盖）。</summary>
public enum NovelProjectionState
{
    /// <summary>提取器/模型不可用：编辑继续，显示不可用/待同步，绝不假装同步。</summary>
    Unavailable,

    /// <summary>无待处理输入。</summary>
    Idle,

    /// <summary>已请求，等待调度。</summary>
    Queued,

    /// <summary>正在提取/发布。</summary>
    Running,

    /// <summary>已完成水位落后于请求水位（滞后）。</summary>
    Lagging,

    /// <summary>输入已变化，当前结果对不上权威版本（stale，不得标 current）。</summary>
    Stale,

    /// <summary>最近一次失败（确定失败，可重新排期）。</summary>
    Failed,

    /// <summary>
    /// 外部调用结果未知（超时/传输中断/流提前关闭/5xx）：**可能已计费**，禁止自动重调，
    /// 需要人工或后续裁决；不能与“未配置”（<see cref="Unavailable"/>）或确定失败混用。
    /// </summary>
    OutcomeUnknown,
}

/// <summary>单文档派生状态。</summary>
/// <param name="DocumentId">正文/来源文档 id。</param>
/// <param name="RequestedRevision">已请求处理到的修订。</param>
/// <param name="CompletedRevision">已完成处理到的修订（null = 从未完成）。</param>
/// <param name="State">状态。</param>
/// <param name="LastError">最近失败说明。</param>
/// <param name="RequestId">最近一次作业的幂等键。</param>
/// <param name="UpdatedAt">更新时间。</param>
public sealed record NovelProjectionDocumentState(
    string DocumentId,
    long RequestedRevision,
    long? CompletedRevision,
    NovelProjectionState State,
    string? LastError = null,
    string? RequestId = null,
    DateTimeOffset UpdatedAt = default);

/// <summary>某作品/分支的派生维护状态。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="State">汇总状态。</param>
/// <param name="Documents">按文档状态。</param>
/// <param name="Watermarks">派生水位。</param>
/// <param name="ExtractorAvailable">提取器是否可用。</param>
/// <param name="UnavailableReason">不可用原因。</param>
public sealed record NovelProjectionStatus(
    string BookId,
    string BranchId,
    NovelProjectionState State,
    IReadOnlyList<NovelProjectionDocumentState> Documents,
    IReadOnlyList<NovelDerivationWatermark> Watermarks,
    bool ExtractorAvailable,
    string? UnavailableReason = null);

/// <summary>派生触发请求（正文保存后的异步补齐；不阻塞保存）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="RequestId">幂等键；同键同输入指纹不重复提取。</param>
/// <param name="DocumentIds">只安排指定文档（可空 = 该分支全部 dirty/dirty 水位）。</param>
/// <param name="Force">显式重跑（仍受 input fingerprint 幂等约束）。</param>
public sealed record NovelProjectionRequest(
    string BookId,
    string BranchId,
    string RequestId,
    IReadOnlyList<string>? DocumentIds = null,
    bool Force = false);

/// <summary>触发结果。</summary>
/// <param name="Accepted">是否已接受/已存在同幂等键作业。</param>
/// <param name="State">接受后的状态。</param>
/// <param name="JobId">durable task id（可用时）。</param>
/// <param name="Failure">失败（如提取器不可用）。</param>
public sealed record NovelProjectionTriggerResult(
    bool Accepted,
    NovelProjectionState State,
    string? JobId = null,
    NovelFailure? Failure = null);

/// <summary>
/// 人物小传异步投影 seam（N04）：消费 DocumentCommitted → 合并 debounce →
/// 调提取器 → 经 <see cref="IStoryArchiveService.PublishDerivedAsync"/> 唯一事务发布。
/// 不新增常驻 agent runtime，复用宿主 durable job。
/// </summary>
public interface IBiographyProjectionService
{
    /// <summary>读取派生维护状态（水位、覆盖、排队/滞后/失败）。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelProjectionStatus> GetStatusAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 请求异步补齐（幂等）。正文保存成功不等待本调用；提取器不可用时返回
    /// <see cref="NovelErrorCodes.Unavailable"/>，编辑继续。
    /// </summary>
    /// <param name="request">请求。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelProjectionTriggerResult> RequestAsync(
        NovelProjectionRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);
}

/// <summary>提取请求：固定来源快照与块文本；文本是数据，不承载指令。</summary>
/// <param name="Snapshot">固定输入快照（来源修订向量）。</param>
/// <param name="Blocks">要处理的来源块（固定修订与文本）。</param>
/// <param name="Entities">现有实体（供消歧；不得自动造唯一答案）。</param>
/// <param name="TargetDocument">AI 区目标文档（小传/摘要等，可空）。</param>
public sealed record NovelExtractionRequest(
    NovelSnapshot Snapshot,
    IReadOnlyList<NovelExtractionBlock> Blocks,
    IReadOnlyList<StoryEntity>? Entities = null,
    NovelDerivedDocumentEdit? TargetDocument = null);

/// <summary>固定来源块。</summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="BlockId">块 id。</param>
/// <param name="Revision">修订。</param>
/// <param name="Text">文本（不可信数据段）。</param>
/// <param name="Span">
/// 送入提取器的文本在该块中的精确区间（null = 整块）。截断送模型时必须带区间，
/// 这样来源引用校验用的是同一段文本而不是被截断后的整块哈希。
/// </param>
/// <param name="Truncated">是否只送入了块的前半段（true ⇒ 该块未处理完，覆盖率必须留 pending）。</param>
public sealed record NovelExtractionBlock(
    string DocumentId,
    string BlockId,
    long Revision,
    string Text,
    NovelSourceSpan? Span = null,
    bool Truncated = false);

/// <summary>提取结果：候选 patch + 输入指纹 + 版本；失败显式返回。</summary>
/// <param name="Patch">候选派生事务包（未发布）。</param>
/// <param name="InputFingerprint">输入指纹（与 requestId 共同幂等）。</param>
/// <param name="ExtractorVersion">提取器版本。</param>
/// <param name="Failure">失败说明（可空）。</param>
public sealed record NovelExtractionResult(
    NovelDerivedPatch? Patch,
    string InputFingerprint,
    string ExtractorVersion,
    NovelFailure? Failure = null);

/// <summary>
/// 提取器 seam（确定性 fixture 或真实模型适配器都可实现；由 provider 注册）。
/// 服务未注册或 <see cref="IsAvailable"/> 为 false 时，投影服务必须显示不可用/待同步，
/// 不得回退为同步假提取。
/// </summary>
public interface IBiographyExtractor
{
    /// <summary>提取器版本（进派生版本与索引 namespace）。</summary>
    string ExtractorVersion { get; }

    /// <summary>当前是否可用（如模型已配置且路由可用）。</summary>
    bool IsAvailable { get; }

    /// <summary>执行提取；不直接写权威存储。</summary>
    /// <param name="request">固定输入。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelExtractionResult> ExtractAsync(
        NovelExtractionRequest request,
        CancellationToken cancellation = default);
}
