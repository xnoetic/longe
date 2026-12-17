namespace Longe.Novel.Production;

using Longe.Novel.Core;

/// <summary>用户开书原始方向（#1048 OpeningBrief）：不默认修仙、允许空白与自然语言。</summary>
/// <param name="BriefId">简报 ID。</param>
/// <param name="BookId">目标书 ID。</param>
/// <param name="RawDirection">用户原话方向（可为空字符串，不可为 null）。</param>
/// <param name="PreferredGenres">偏好题材（可为空）。</param>
/// <param name="Excluded">明确排除项（如「不要系统流」）。</param>
/// <param name="TargetChapters">意向篇幅（章；null=尚未知）。</param>
/// <param name="LengthPreference">篇幅偏好描述（自由文本）。</param>
/// <param name="StyleNote">风格口味说明。</param>
public sealed record OpeningBrief(
    string BriefId,
    string BookId,
    string RawDirection,
    IReadOnlyList<string> PreferredGenres,
    IReadOnlyList<string> Excluded,
    int? TargetChapters = null,
    string? LengthPreference = null,
    string? StyleNote = null);

/// <summary>候选开书方案（#1048 BookConcept）。</summary>
public sealed record BookConcept(
    string ConceptId,
    string Title,
    string StoryPromise,
    string Protagonist,
    string DesireGap,
    string CoreConflict,
    string SustainMechanism,
    IReadOnlyList<string> MinimalWorldRules,
    IReadOnlyList<string> FirstThreeChapters,
    string OpeningSample,
    IReadOnlyList<string> LongTermRisks,
    string Rationale);

/// <summary>概念生成选项。</summary>
/// <param name="Count">候选数量（默认 3；1–8）。</param>
/// <param name="MaxOutputTokensPerCall">单次调用输出上限。</param>
public sealed record ConceptGenerationOptions(
    int Count = 3,
    int? MaxOutputTokensPerCall = null)
{
    /// <summary>校验并夹取到合法范围。</summary>
    public ConceptGenerationOptions Validated()
        => this with { Count = Math.Clamp(Count, 1, 8) };
}

/// <summary>
/// 一次概念生成的结果（含候选与用量）。
/// </summary>
/// <param name="BriefId">来源开书简报 ID（区分同一本书的多轮 brief）。</param>
/// <param name="Concepts">候选概念（id 全局唯一且跨生成稳定：同一 requestId 重放得到同一组 id）。</param>
/// <param name="Model">生成时实际使用的模型状态。</param>
/// <param name="ModelCalls">本次生成消耗的模型调用数。</param>
/// <param name="ConceptSetId">这一轮候选集合的稳定 id（选向按它固定所选候选来源）。</param>
/// <param name="SourceBrief">生成这一轮候选时持久保存的原始开书简报（选向时复用其排除项与原话）。</param>
public sealed record ConceptGenerationResult(
    string BriefId,
    IReadOnlyList<BookConcept> Concepts,
    NovelModelStatus Model,
    int ModelCalls,
    string ConceptSetId = "",
    OpeningBrief? SourceBrief = null);

/// <summary>创作契约条款种类（#1048 CreativeContract）。</summary>
public enum ContractClauseKind
{
    /// <summary>硬约束（违反即冲突）。</summary>
    HardConstraint,

    /// <summary>软偏好。</summary>
    SoftPreference,

    /// <summary>可自由补充范围。</summary>
    FreeFill,

    /// <summary>方向关卡（触发必须作者拍板的改动类别）。</summary>
    DirectionGate,

    /// <summary>接受的风格样例。</summary>
    AcceptStyleSample,

    /// <summary>拒绝的风格样例。</summary>
    RejectStyleSample,

    /// <summary>
    /// 待决项：系统已经发现但无法自行定夺、必须由作者确认或改写的事项
    /// （例如混搭选向后卷纲种子与人物设定的来源不一致，#1119）。
    /// </summary>
    PendingDecision,
}

/// <summary>一条契约条款；区分用户原话与 AI 推断。</summary>
public sealed record CreativeContractClause(
    string ClauseId,
    ContractClauseKind Kind,
    string Text,
    bool UserVerbatim,
    string? Origin = null);

/// <summary>版本化创作契约。</summary>
public sealed record CreativeContract(
    string ContractId,
    string BookId,
    long Revision,
    IReadOnlyList<CreativeContractClause> Clauses);

/// <summary>大纲分支状态（#1048 OutlineVariant.Status）。</summary>
public enum OutlineVariantStatus
{
    /// <summary>候选。</summary>
    Proposed,

    /// <summary>选中（只是当前计划，不等于情节已发生）。</summary>
    Selected,

    /// <summary>拒绝。</summary>
    Rejected,

    /// <summary>被后续方案取代。</summary>
    Superseded,
}

/// <summary>非正史大纲分支（#1048 OutlineVariant）。</summary>
public sealed record OutlineVariant(
    string VariantId,
    string BookId,
    string BranchId,
    long BaseSnapshotRevision,
    string DivergencePoint,
    IReadOnlyList<string> Assumptions,
    IReadOnlyList<string> PlannedEvents,
    IReadOnlyList<string> Consequences,
    IReadOnlyList<string> RequiredForeshadowing,
    IReadOnlyList<string> AffectedDocuments,
    OutlineVariantStatus Status);

/// <summary>分支推演草稿（生成输入）。</summary>
public sealed record VariantDraft(
    string BookId,
    string BaseBranchId,
    string DivergencePoint,
    IReadOnlyList<string> Assumptions,
    IReadOnlyList<string> DesiredEvents,
    string? Instruction = null);

/// <summary>两个分支的后果对比（无伪客观总分）。</summary>
public sealed record VariantComparison(
    string VariantAId,
    string VariantBId,
    IReadOnlyList<string> ImmediateConsequences,
    IReadOnlyList<string> LongTermConsequences,
    IReadOnlyList<string> CharacterMotivations,
    IReadOnlyList<string> ManuscriptChangesRequired,
    IReadOnlyList<string> UncertainAssumptions);

/// <summary>作者选向：三选一或自然语言混搭（如「第二个主角、第三个背景、不要系统流」）。</summary>
public sealed record DirectionChoice(
    string? BaseConceptId,
    IReadOnlyList<string> ProtagonistFrom,
    IReadOnlyList<string> BackgroundFrom,
    IReadOnlyList<string> Excluded,
    string? Freeform);

/// <summary>互斥硬约束的具体选择项。</summary>
public sealed record Contradiction(
    string Topic,
    string OptionA,
    string OptionB,
    string Source);

/// <summary>选向结果。</summary>
public abstract record DirectionDecision
{
    private DirectionDecision()
    {
    }

    /// <summary>方案采纳：契约 + 种子文档 + 试写计划就绪。</summary>
    public sealed record Adopted(
        string ContractId,
        long ContractRevision,
        IReadOnlyList<string> SeedDocumentIds,
        string TrialChapterPlanDocumentId) : DirectionDecision;

    /// <summary>硬约束互斥，需要作者在具体选项间拍板；不静默忽略任何一方。</summary>
    public sealed record NeedsDecision(IReadOnlyList<Contradiction> Contradictions) : DirectionDecision;
}

/// <summary>分支选择结果。</summary>
public abstract record VariantSelectionOutcome
{
    private VariantSelectionOutcome()
    {
    }

    /// <summary>选中成功（原分支历史保留，未选分支被隔离）。</summary>
    public sealed record Selected(string VariantId, NovelSnapshot PlanSnapshot) : VariantSelectionOutcome;

    /// <summary>基底快照已变化（源设定改过）：返回冲突，不覆盖新设定。</summary>
    public sealed record Conflict(long CurrentBranchRevision) : VariantSelectionOutcome;
}

/// <summary>设定文档扩写结果。</summary>
public sealed record ExpandSettingResult(
    string DocumentId,
    long NewRevision,
    NovelModelStatus Model);
