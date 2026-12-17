namespace Longe.Novel.Production;

using Longe.Novel.Core;

/// <summary>开书规划与大纲分支服务（#1048；实现见 Longe.Novel.Production.Local）。
/// 每个操作显式携带可信 <see cref="NovelCaller"/>；写入一律经 core
/// <see cref="INovelStore"/>（scope/actor 全程传递）。</summary>
public interface INovelPlanningService
{
    /// <summary>模型可用性（按组合内实际服务在场判定，逐调用探测）。</summary>
    NovelModelStatus ModelStatus { get; }

    /// <summary>
    /// 从开书简报生成可比较候选。AI 实际起草（模型缺席抛
    /// <see cref="NovelProductionErrorCodes.LlmUnavailable"/>，不装固定字符串）；候选落为
    /// proposed 附属记录（非 canon）；requestId 幂等；崩溃重试发现 in-flight 无结果时
    /// 按 outcome-unknown 拒绝静默重调。
    /// </summary>
    ValueTask<ConceptGenerationResult> GenerateConceptsAsync(
        string requestId, NovelCaller caller, OpeningBrief brief,
        ConceptGenerationOptions? options = null, CancellationToken cancellation = default);

    /// <summary>
    /// 作者选向/混搭（仅限 Human 决策）；硬约束互斥返回
    /// <see cref="DirectionDecision.NeedsDecision"/>。采纳时沉淀创作契约 v1、
    /// 种子设定文档与一章试写计划（全部经 core 提交，actor = 调用者）。
    /// </summary>
    ValueTask<DirectionDecision> DecideDirectionAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        DirectionChoice choice, CancellationToken cancellation = default);

    /// <summary>在非正史分支上推演一个大纲变体（保留 BaseSnapshotRevision）。</summary>
    ValueTask<OutlineVariant> ProposeVariantAsync(
        string requestId, NovelCaller caller, VariantDraft draft,
        CancellationToken cancellation = default);

    /// <summary>列出书的大纲变体。</summary>
    ValueTask<IReadOnlyList<OutlineVariant>> ListVariantsAsync(
        NovelCaller caller, string bookId, CancellationToken cancellation = default);

    /// <summary>对比两个变体的后果/动机/旧稿改动/不确定假设（无伪客观总分）。</summary>
    ValueTask<VariantComparison> CompareVariantsAsync(
        NovelCaller caller, string bookId, string variantAId, string variantBId,
        CancellationToken cancellation = default);

    /// <summary>
    /// 选中一个变体为当前计划（仅限 Human）：验证基底快照仍匹配（否则
    /// <see cref="VariantSelectionOutcome.Conflict"/>）；未选分支不得进入默认 ContextPack。
    /// </summary>
    ValueTask<VariantSelectionOutcome> SelectVariantAsync(
        string requestId, NovelCaller caller, string bookId, string variantId,
        CancellationToken cancellation = default);

    /// <summary>按需扩写一份设定文档（短任务；同概念稳定 DocumentId，不产生重复实体）。</summary>
    ValueTask<ExpandSettingResult> ExpandSettingDocumentAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        string documentId, string instruction, CancellationToken cancellation = default);
}
