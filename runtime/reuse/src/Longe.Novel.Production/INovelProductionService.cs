namespace Longe.Novel.Production;

using Longe.Novel.Core;

/// <summary>
/// 章节批次生产服务（#1049；实现见 Longe.Novel.Production.Local）。
/// 每个操作显式携带可信 <see cref="NovelCaller"/>；批次执行态映射 durable task record
/// （input 固化已验证调用域与来源 actor，后台写入一律 AI 身份 + SourceTaskId，
/// 不继承 Human）；业务记录经 core 附属记录事务持久。
/// </summary>
public interface INovelProductionService
{
    /// <summary>模型可用性（按组合内实际服务在场判定，逐调用探测）。</summary>
    NovelModelStatus ModelStatus { get; }

    /// <summary>提案一个批次（Proposed；不产生费用）。</summary>
    ValueTask<ProductionBatch> ProposeBatchAsync(
        string requestId, NovelCaller caller, BatchProposal proposal,
        CancellationToken cancellation = default);

    /// <summary>
    /// 批准批次（仅限 Human）：校验计划/契约 revision 仍当前、职业与模型服务真正可用，
    /// 否则拒绝（不可用原因如实返回，不静默降级）。
    /// </summary>
    ValueTask<ProductionBatch> ApproveBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default);

    /// <summary>
    /// 启动批次（显式业务动作；创建 durable task 并返回任务 ID；caller 固化进任务 input）。
    /// 要求宿主持有主调度租约（passive 宿主拒绝）。
    /// </summary>
    ValueTask<string> StartBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default);

    /// <summary>读取批次当前状态。</summary>
    ValueTask<ProductionBatch> GetBatchAsync(
        NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default);

    /// <summary>请求暂停（requestId 幂等）。</summary>
    ValueTask<ProductionBatch> PauseBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default);

    /// <summary>
    /// 恢复批次：校验读集仍有效（作者已改依赖则拒绝并提示重取上下文），
    /// 重新启动执行任务；不重写已提交产物、不重复外部计费。
    /// </summary>
    ValueTask<string> ResumeBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default);

    /// <summary>取消批次（阻止新提交；保留已成稿与成本账）。</summary>
    ValueTask<ProductionBatch> CancelBatchAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default);

    /// <summary>
    /// 人工处置 outcome-unknown（仅限 Human）：操作员核对 provider 侧实际计费/结果后，
    /// 显式提供该 memoKey 的裁决。
    /// </summary>
    /// <param name="requestId">幂等键。</param>
    /// <param name="caller">可信调用者（仅 Human；非人类调用者拒绝）。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="batchId">批次 id。</param>
    /// <param name="memoKey">待处置的 in-flight 步骤 memo 键；必须等于批次当前
    /// <see cref="ProductionBatch.PendingUnknownCall"/> 的 <see cref="PendingUnknownCall.MemoKey"/>（不允许处理非当前记录）。</param>
    /// <param name="resolution">裁决。</param>
    /// <param name="adoption"><see cref="UnknownOutcomeResolution.AdoptResult"/> 必填的实际结果载荷；
    /// <see cref="UnknownOutcomeResolution.SkipStep"/> / <see cref="UnknownOutcomeResolution.RetryConfirmedUnbilled"/>
    /// 必须为 null（禁止用载荷伪造结果）；违反即拒绝。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<ProductionBatch> ResolveUnknownOutcomeAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        string memoKey, UnknownOutcomeResolution resolution, UnknownOutcomeAdoption? adoption = null,
        CancellationToken cancellation = default);

    /// <summary>读取批次简报。</summary>
    ValueTask<IReadOnlyList<ChapterBrief>> GetBriefsAsync(
        NovelCaller caller, string bookId, string branchId, string batchId,
        CancellationToken cancellation = default);

    /// <summary>
    /// 裁决方向关卡（仅限 Human；Agent/Task 调用在落任何记录前 403）。
    /// 放行把放行记录绑定到 <c>(batchId, chapter, planFingerprint, 作者身份)</c>，
    /// 随后以新一代执行任务恢复（<b>不重跑计划步、不新增模型调用</b>）；
    /// 否决把批次置为 Cancelled，保留已成稿与成本账。
    /// </summary>
    /// <param name="requestId">幂等键：同 key 同载荷重放返回当前批次，异载荷 409。</param>
    /// <param name="caller">可信调用者（仅 Human）。</param>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="batchId">批次 id。</param>
    /// <param name="chapter">触发关卡的章号；必须等于服务端登记的待裁决关卡章号。</param>
    /// <param name="planFingerprint">该章计划结果的指纹；与登记值不一致按 stale 拒绝（409）。</param>
    /// <param name="decision">放行或否决。</param>
    /// <param name="note">作者备注（审计用，可空）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<ProductionBatch> DecideDirectionGateAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string batchId,
        int chapter, string planFingerprint, DirectionGateDecision decision, string? note = null,
        CancellationToken cancellation = default);
}

/// <summary>outcome-unknown 的人工裁决。</summary>
public enum UnknownOutcomeResolution
{
    /// <summary>放弃该步（视为未产出，跳过修订/精修等可选步骤）。</summary>
    SkipStep,

    /// <summary>操作员确认未发生调用/未计费，允许重调一次。</summary>
    RetryConfirmedUnbilled,

    /// <summary>操作员带回实际结果（例如从 provider 控制台复制），直接采用；必须携带 <see cref="UnknownOutcomeAdoption"/>。</summary>
    AdoptResult,
}

/// <summary>
/// 操作员带回的实际结果载荷（仅 <see cref="UnknownOutcomeResolution.AdoptResult"/> 使用）。
/// </summary>
/// <param name="MemoKey">必须与待处置步骤的 memoKey 一致（防错配）。</param>
/// <param name="ResultJson">provider 实际返回的原始结果 JSON；服务按该步骤的
/// 结果信封校验（不可解析按 <see cref="NovelProductionErrorCodes.InvalidModelOutput"/> 拒绝），
/// 校验通过才作为 memo 写入并继续，不二次调用外部模型。</param>
public sealed record UnknownOutcomeAdoption(string MemoKey, string ResultJson);
