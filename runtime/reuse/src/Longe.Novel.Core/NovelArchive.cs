using System.Text.Json.Serialization;

namespace Longe.Novel.Core;

/// <summary>故事实体种类（可扩展；非必要字段空缺合法）。</summary>
public enum StoryEntityKind
{
    /// <summary>人物。</summary>
    Character,

    /// <summary>地点。</summary>
    Location,

    /// <summary>组织/势力。</summary>
    Organization,

    /// <summary>道具。</summary>
    Item,

    /// <summary>能力/功法。</summary>
    Ability,

    /// <summary>世界规则。</summary>
    WorldRule,

    /// <summary>概念/事件/其它。</summary>
    Concept,

    /// <summary>自定义。</summary>
    Custom,
}

/// <summary>
/// 故事实体：稳定 EntityId；改名不改 id，同名/化名/误称分别表达，不能仅靠文本合并。
/// </summary>
/// <param name="EntityId">稳定实体 id。</param>
/// <param name="Kind">种类。</param>
/// <param name="CanonicalName">规范名。</param>
/// <param name="Aliases">别名/化名（不含误称）。</param>
/// <param name="DocumentId">权威设定文档（作者文档优先）。</param>
/// <param name="RecordedAt">记录时间。</param>
/// <param name="Revision">记录修订号（0 = 尚未落盘的新记录）；upsert 必须携带期望修订以免晚到覆盖。</param>
/// <param name="SchemaVersion">档案记录 schema 版本（0 = 无版本的旧记录，读入时按 <see cref="NovelArchiveSchema.CurrentVersion"/> 迁移）。</param>
public sealed record StoryEntity(
    string EntityId,
    StoryEntityKind Kind,
    string CanonicalName,
    IReadOnlyList<string> Aliases,
    string? DocumentId = null,
    DateTimeOffset? RecordedAt = null,
    long Revision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SchemaVersion = 0);

/// <summary>原文区间（定位用，不是唯一身份）。</summary>
/// <param name="Start">块内起始偏移。</param>
/// <param name="Length">长度。</param>
public sealed record NovelSourceSpan(int Start, int Length);

/// <summary>
/// 不可变原文来源引用。读/发布时校验 QuoteHash：不匹配返回
/// <see cref="NovelErrorCodes.SourceUnresolved"/>，绝不悄悄改指新段落。
/// </summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="BlockId">块 id。</param>
/// <param name="Revision">修订号（不可变定位）。</param>
/// <param name="Span">区间（可空 = 整块）。</param>
/// <param name="QuoteHash">引用文本的规范哈希（SHA-256 小写十六进制；可空 = 只引用块级来源）。</param>
public sealed record NovelSourceRef(
    string DocumentId,
    string BlockId,
    long Revision,
    NovelSourceSpan? Span = null,
    string? QuoteHash = null);

/// <summary>故事时间表达：事件/区间 + 显式 before/after/unknown；章序不是世界时间。</summary>
public enum StoryTimeKind
{
    /// <summary>未知（不默认为全书任意时刻）。</summary>
    Unknown,

    /// <summary>发生在某事件。</summary>
    Event,

    /// <summary>区间内。</summary>
    Interval,
}

/// <summary>故事时间点/区间。</summary>
/// <param name="Kind">种类。</param>
/// <param name="EventId">Event 的锚点 id。</param>
/// <param name="Label">可读标签。</param>
/// <param name="BeforeEventIds">显式早于这些事件。</param>
/// <param name="AfterEventIds">显式晚于这些事件。</param>
/// <param name="StartEventId">区间起点。</param>
/// <param name="EndEventId">区间终点。</param>
public sealed record StoryTime(
    StoryTimeKind Kind = StoryTimeKind.Unknown,
    string? EventId = null,
    string? Label = null,
    IReadOnlyList<string>? BeforeEventIds = null,
    IReadOnlyList<string>? AfterEventIds = null,
    string? StartEventId = null,
    string? EndEventId = null);

/// <summary>读者获知粒度。</summary>
public enum NovelRevealGranularity
{
    /// <summary>线索级：出现暗示但未明说。</summary>
    Clue,

    /// <summary>明确获知。</summary>
    Explicit,
}

/// <summary>读者获知位置：以章节/场景阅读位置表达，不与应用层章节数组下标混用。</summary>
/// <param name="ChapterNodeId">章节结构节点 id。</param>
/// <param name="SceneNodeId">场景结构节点 id。</param>
/// <param name="Granularity">粒度。</param>
public sealed record NovelReaderReveal(
    string? ChapterNodeId = null,
    string? SceneNodeId = null,
    NovelRevealGranularity Granularity = NovelRevealGranularity.Explicit);

/// <summary>角色知情状态；未知不默认为全知。</summary>
public enum NovelKnowledgeState
{
    /// <summary>知道。</summary>
    Knows,

    /// <summary>怀疑。</summary>
    Suspects,

    /// <summary>误信（自身相信但不成为客观事实）。</summary>
    Misbelieves,

    /// <summary>已遗忘/不再有效。</summary>
    Forgotten,

    /// <summary>尚不知情（显式记录）。</summary>
    Unaware,
}

/// <summary>角色知情记录：knows/suspects/misbelieves/forgotten + 起止与证据。</summary>
/// <param name="ActorEntityId">知情角色。</param>
/// <param name="State">状态。</param>
/// <param name="StoryTime">适用故事时间。</param>
/// <param name="Sources">证据。</param>
public sealed record NovelActorKnowledge(
    string ActorEntityId,
    NovelKnowledgeState State,
    StoryTime? StoryTime = null,
    IReadOnlyList<NovelSourceRef>? Sources = null);

/// <summary>
/// 断言的语义类别：objective/assertion 是客观世界事实，belief/rumor/inference/plan
/// 是叙述者、角色或计划的表达；<c>Confirmed</c> 只确认“这种表达确实存在”，
/// 不把 belief 变成 objective。
/// </summary>
public enum StoryClaimKind
{
    /// <summary>客观事实（叙述者可靠断言）。</summary>
    Objective,

    /// <summary>观察/转述断言。</summary>
    Observation,

    /// <summary>角色信念。</summary>
    Belief,

    /// <summary>传闻。</summary>
    Rumor,

    /// <summary>AI/角色推断。</summary>
    Inference,

    /// <summary>计划/未来意图（不是已发生）。</summary>
    Plan,
}

/// <summary>断言状态。</summary>
public enum StoryClaimStatus
{
    /// <summary>暂定（普通正文事实默认；不自动升 canon）。</summary>
    Provisional,

    /// <summary>已确认（只由作者决策产生；只确认“这种表达确实存在”，不改变语义类别，也不由派生统计晋升）。</summary>
    Confirmed,

    /// <summary>有冲突证据（保留双方）。</summary>
    Contested,

    /// <summary>已撤回（保留历史）。</summary>
    Retracted,
}

/// <summary>带来源的故事断言。</summary>
/// <param name="ClaimId">稳定断言 id。</param>
/// <param name="SubjectEntityId">主体实体。</param>
/// <param name="Predicate">谓词。</param>
/// <param name="ObjectText">客体（文本；不强制实体化）。</param>
/// <param name="Kind">语义类别。</param>
/// <param name="Status">状态。</param>
/// <param name="StoryTime">故事时间。</param>
/// <param name="Reveal">读者获知位置。</param>
/// <param name="Knowledge">角色知情。</param>
/// <param name="Sources">来源。</param>
/// <param name="BranchId">所属分支（分支隔离）。</param>
/// <param name="DerivationVersion">派生版本（作者/手工断言为空）。</param>
/// <param name="RecordedAt">记录时间。</param>
/// <param name="Revision">记录修订号（0 = 新记录）；作者决策必须携带期望修订。</param>
/// <param name="SchemaVersion">档案记录 schema 版本（0 = 无版本的旧记录，读入时按 <see cref="NovelArchiveSchema.CurrentVersion"/> 迁移）。</param>
public sealed record StoryClaim(
    string ClaimId,
    string SubjectEntityId,
    string Predicate,
    string ObjectText,
    StoryClaimKind Kind = StoryClaimKind.Observation,
    StoryClaimStatus Status = StoryClaimStatus.Provisional,
    StoryTime? StoryTime = null,
    NovelReaderReveal? Reveal = null,
    IReadOnlyList<NovelActorKnowledge>? Knowledge = null,
    IReadOnlyList<NovelSourceRef>? Sources = null,
    string? BranchId = null,
    string? DerivationVersion = null,
    DateTimeOffset? RecordedAt = null,
    long Revision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SchemaVersion = 0);

/// <summary>有关系（有方向、有作用区间；甲信任乙不推出乙信任甲，允许循环）。</summary>
/// <param name="RelationshipId">稳定关系 id。</param>
/// <param name="FromEntityId">起点实体。</param>
/// <param name="ToEntityId">终点实体。</param>
/// <param name="Kind">关系种类（文本）。</param>
/// <param name="Interval">作用区间。</param>
/// <param name="Sources">来源。</param>
/// <param name="Status">状态。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="Revision">记录修订号（0 = 新记录）。</param>
public sealed record StoryRelationship(
    string RelationshipId,
    string FromEntityId,
    string ToEntityId,
    string Kind,
    StoryTime? Interval = null,
    IReadOnlyList<NovelSourceRef>? Sources = null,
    StoryClaimStatus Status = StoryClaimStatus.Provisional,
    string? BranchId = null,
    long Revision = 0);

/// <summary>断言查询（按固定快照 + 三轴过滤：故事时点 / 读者边界 / 角色知情）。</summary>
/// <param name="Snapshot">固定输入快照：分支、文档修订与冻结结构都由此钉住，不按当前 head 漂移。</param>
/// <param name="EntityId">按主体实体收窄。</param>
/// <param name="At">故事时点（可空 = 不限）。</param>
/// <param name="RevealBoundary">读者边界（只返回该边界内已揭示，或明确 unknown 的断言）。</param>
/// <param name="KnowledgeActorId">角色知情视角（只看该角色已知范围）。</param>
/// <param name="Kinds">语义类别过滤。</param>
/// <param name="Statuses">状态过滤。</param>
/// <param name="Limit">上限。</param>
public sealed record StoryClaimQuery(
    NovelSnapshot Snapshot,
    string? EntityId = null,
    StoryTime? At = null,
    NovelReaderReveal? RevealBoundary = null,
    string? KnowledgeActorId = null,
    IReadOnlyList<StoryClaimKind>? Kinds = null,
    IReadOnlyList<StoryClaimStatus>? Statuses = null,
    int Limit = 200);

/// <summary>断言查询结果；<see cref="UnresolvedClaimIds"/> 是来源失效、不得信任的断言。</summary>
/// <param name="Claims">命中断言。</param>
/// <param name="UnresolvedClaimIds">来源未解析/失效的断言 id（显式呈现，不混入可信结果）。</param>
/// <param name="Complete">扫描范围是否完整（false = 有未索引范围，禁止当作“全书无此事实”）。</param>
public sealed record StoryClaimQueryResult(
    IReadOnlyList<StoryClaim> Claims,
    IReadOnlyList<string> UnresolvedClaimIds,
    bool Complete = true);

/// <summary>作者对断言的决策（BookId/BranchId 随决策显式携带；Agent 不能替作者确认自己的派生断言）。</summary>
public enum StoryClaimDecisionKind
{
    /// <summary>确认存在（不改变语义类别）。</summary>
    Confirm,

    /// <summary>标记冲突（保留双方证据）。</summary>
    Contest,

    /// <summary>撤回。</summary>
    Retract,

    /// <summary>恢复此前撤回的断言。</summary>
    Restore,
}

/// <summary>断言决策（BookId/BranchId 随决策显式携带；不能全库扫描猜归属）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="ClaimId">断言 id。</param>
/// <param name="Kind">决策。</param>
/// <param name="Reason">理由。</param>
/// <param name="Evidence">补充证据。</param>
public sealed record StoryClaimDecision(
    string BookId,
    string BranchId,
    string ClaimId,
    StoryClaimDecisionKind Kind,
    string? Reason = null,
    IReadOnlyList<NovelSourceRef>? Evidence = null);

/// <summary>派生覆盖率：明确处理了哪些输入修订与块，未覆盖部分留给调用方呈现。</summary>
/// <param name="ExtractorVersion">提取器/派生版本。</param>
/// <param name="InputFingerprint">输入指纹（幂等键的一部分）。</param>
/// <param name="InputRevisions">固定来源的文档修订向量。</param>
/// <param name="IndexedBlockIds">已处理块 id。</param>
/// <param name="CompletedAt">完成时间。</param>
/// <param name="PendingBlockIds">未处理块 id（可空）。</param>
public sealed record NovelDerivationCoverage(
    string ExtractorVersion,
    string InputFingerprint,
    IReadOnlyDictionary<string, long> InputRevisions,
    IReadOnlyList<string> IndexedBlockIds,
    DateTimeOffset CompletedAt,
    IReadOnlyList<string>? PendingBlockIds = null);

/// <summary>派生的 AI 区文档写入（只允许 AiManaged 块）；目标修订必须 CAS，禁止盲写。</summary>
/// <param name="DocumentId">目标文档。</param>
/// <param name="ExpectedRevision">期望当前修订（必填；不匹配保留候选并重排，不覆盖）。</param>
/// <param name="Blocks">AI 区块（新增或替换）。</param>
/// <param name="Title">可选标题更新。</param>
public sealed record NovelDerivedDocumentEdit(
    string DocumentId,
    long ExpectedRevision,
    IReadOnlyList<NovelBlock> Blocks,
    string? Title = null);

/// <summary>来源撤回：源片段被改写/删除后，相关派生断言撤离（保留历史）。</summary>
/// <param name="DocumentId">来源文档。</param>
/// <param name="BlockId">来源块。</param>
/// <param name="FromRevision">被撤回的起点修订。</param>
/// <param name="ToRevision">撤回后的新修订（可空 = 完全删除）。</param>
/// <param name="Reason">理由。</param>
public sealed record NovelSourceRetraction(
    string DocumentId,
    string BlockId,
    long FromRevision,
    long? ToRevision = null,
    string? Reason = null);

/// <summary>派生水位：requested/completed 两段水位及覆盖范围，UI 据此显示排队/滞后。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="DocumentId">文档 id。</param>
/// <param name="RequestedRevision">请求处理到的修订。</param>
/// <param name="CompletedRevision">已完成处理到的修订。</param>
/// <param name="ExtractorVersion">提取器版本。</param>
/// <param name="InputFingerprint">输入指纹。</param>
/// <param name="At">水位时间。</param>
/// <param name="IndexedBlockIds">
/// 本次覆盖精确处理过的块 id（该修订上）。覆盖率按「修订 + extractor 版本 + 块集合」判定：
/// 少了块就是没覆盖完，不能用更高的水位替代。
/// </param>
/// <param name="PendingBlockIds">已识别但尚未处理的块 id（非空即该修订未覆盖完）。</param>
public sealed record NovelDerivationWatermark(
    string BookId,
    string BranchId,
    string DocumentId,
    long RequestedRevision,
    long? CompletedRevision,
    string ExtractorVersion,
    string? InputFingerprint,
    DateTimeOffset At,
    IReadOnlyList<string>? IndexedBlockIds = null,
    IReadOnlyList<string>? PendingBlockIds = null);

/// <summary>
/// 派生事务包：context 计算，core 唯一事务 API 发布。
/// 一次事务同时写 AI 区文档、实体/断言/关系与撤回，并记录水位。
/// </summary>
/// <param name="Snapshot">固定输入快照（明确作品/分支/输入修订向量；与 Coverage.InputRevisions 不一致即拒绝）。</param>
/// <param name="Coverage">覆盖率。</param>
/// <param name="Documents">AI 区文档写入。</param>
/// <param name="Entities">实体 upsert。</param>
/// <param name="Claims">断言 upsert（派生只能写 provisional；证据不足留 unresolved）。</param>
/// <param name="Relationships">关系 upsert。</param>
/// <param name="Retractions">来源撤回。</param>
/// <param name="SourceTaskId">产生本批派生的 durable task / 任务来源（provenance；可空 = 非任务路径）。</param>
public sealed record NovelDerivedPatch(
    NovelSnapshot Snapshot,
    NovelDerivationCoverage Coverage,
    IReadOnlyList<NovelDerivedDocumentEdit>? Documents = null,
    IReadOnlyList<StoryEntity>? Entities = null,
    IReadOnlyList<StoryClaim>? Claims = null,
    IReadOnlyList<StoryRelationship>? Relationships = null,
    IReadOnlyList<NovelSourceRetraction>? Retractions = null,
    string? SourceTaskId = null);
