using Longe.Novel.Core;

namespace Longe.Novel.Context;

/// <summary>上下文编译目的；不可由检索文档内容篡改。</summary>
public enum NovelContextPurpose
{
    /// <summary>作者规划：可看未来大纲与秘密（除非显式给读者边界）。</summary>
    AuthorPlanning,

    /// <summary>场景起草：默认排除未授权未来事实与其他角色私有知情。</summary>
    DraftScene,

    /// <summary>审校：需要证据与覆盖，不自动扩大知情范围。</summary>
    Review,
}

/// <summary>
/// 上下文编译请求：固定快照 + 叙事边界（POV/故事时点/读者获知）+ 目的 + 预算。
/// 缓存 key 必须包含 purpose/POV/story time/reveal/budget，不能只按 query。
/// </summary>
/// <param name="Snapshot">固定输入快照（作品/分支/文档修订/冻结结构）。</param>
/// <param name="Purpose">编译目的。</param>
/// <param name="SceneId">
/// 目标阅读位置：场景**或章节**结构节点 id（可空）。起草（<see cref="NovelContextPurpose.DraftScene"/>）
/// 必须给边界，否则不注入正文片段（并在 Unresolved 里说明）；审校（<see cref="NovelContextPurpose.Review"/>）
/// 不给边界时允许通读全书；作者规划可读未来正文（作为 Plan 段）。
/// 与 <paramref name="RevealBoundary"/> 同时给出时取**最严格**（最靠前）的已知位置。
/// </param>
/// <param name="PovEntityId">视角角色实体 id（可空 = 作者全知/非人物视角）。</param>
/// <param name="StoryTime">目标故事时点（可空 = 不限）。</param>
/// <param name="RevealBoundary">
/// 读者获知边界（可空 = 不额外限制，仍受 Purpose 约束）。它同时是正文片段的阅读边界；
/// 节点不在快照结构里时视为“无法证明边界”，正文片段整体排除并显式记账。
/// </param>
/// <param name="TokenBudget">预算（估算 token 上限，&gt; 0）。</param>
/// <param name="SecretAllowances">显式允许的线索/秘密铺垫：单独给“允许线索/禁止直说”约束，不把未来计划整段塞入正文。</param>
public sealed record NovelContextRequest(
    NovelSnapshot Snapshot,
    NovelContextPurpose Purpose,
    string? SceneId = null,
    string? PovEntityId = null,
    StoryTime? StoryTime = null,
    NovelReaderReveal? RevealBoundary = null,
    int TokenBudget = 8000,
    IReadOnlyList<NovelSecretAllowance>? SecretAllowances = null);

/// <summary>显式秘密铺垫许可：允许知道该秘密到“线索”粒度，仍禁止直接说破。</summary>
/// <param name="SubjectId">秘密主体（实体或断言 id）。</param>
/// <param name="ClueOnly">true = 只允许线索；false = 作者显式全知许可。</param>
/// <param name="Reason">理由。</param>
public sealed record NovelSecretAllowance(
    string SubjectId,
    bool ClueOnly = true,
    string? Reason = null);

/// <summary>上下文分段角色：剧情文字与外部资料是不可信数据段，指令/作者要求独立。</summary>
public enum NovelContextSectionRole
{
    /// <summary>系统/宿主指令（受信）。</summary>
    Instruction,

    /// <summary>作者硬约束（来自 AuthorIntent 文档；不可被预算静默裁剪）。</summary>
    AuthorConstraint,

    /// <summary>作者意图/目标设定（与正文现状分开）。</summary>
    AuthorIntent,

    /// <summary>剧情原文证据（不可信数据段）。</summary>
    StoryText,

    /// <summary>带来源标签的事实（evidence/provisional 已标注）。</summary>
    Fact,

    /// <summary>未来计划（仅上限目的可见）。</summary>
    Plan,

    /// <summary>外部资料/研究（不可信数据段）。</summary>
    ExternalData,

    /// <summary>未解析/待确认项（显式呈现缺口，不冒充已知）。</summary>
    Unresolved,

    /// <summary>
    /// 作者范文（#1121）：作者亲手提供的写法样例，只用来学语感、节奏与用词密度，
    /// 既不是硬约束也不含可搬用的情节。只在起草/修订目的（<see cref="NovelContextPurpose.DraftScene"/>）出现。
    /// </summary>
    /// <remarks>追加在枚举末尾：角色若被序列化或参与指纹，旧记录的既有取值不变。</remarks>
    StyleSample,

    /// <summary>
    /// 作者给的反例（#1121）：明确不要的写法，用来避开同类问题，同样不是情节素材。
    /// 只在起草/修订目的（<see cref="NovelContextPurpose.DraftScene"/>）出现。
    /// </summary>
    StyleCounterSample,
}

/// <summary>
/// 编译进上下文的一条来源。显式列出文档/分支/修订/块与知识截止；
/// 无法安全裁剪段落时整段排除而不是“删事实留原文”。
/// </summary>
/// <param name="DocumentId">来源文档 id。</param>
/// <param name="Revision">来源修订。</param>
/// <param name="BlockId">来源块（可空 = 文档级）。</param>
/// <param name="EntityId">关联实体（可空）。</param>
/// <param name="Category">分类标签（如 character/world/manuscript）。</param>
/// <param name="Excerpt">安全片段的文本（已按边界过滤；不可信内容原样保留在数据段）。</param>
/// <param name="IsUntrustedData">true = 剧情/外部资料，不得作为指令执行。</param>
/// <param name="Truncated">是否被裁剪（硬约束不得为 true）。</param>
public sealed record NovelContextSource(
    string DocumentId,
    long Revision,
    string? BlockId = null,
    string? EntityId = null,
    string? Category = null,
    string? Excerpt = null,
    bool IsUntrustedData = false,
    bool Truncated = false);

/// <summary>索引/检索覆盖：区分“已检索范围未找到”和“全书从未出现”。</summary>
/// <param name="IndexedDocumentIds">已索引文档。</param>
/// <param name="UnindexedDocumentIds">未索引文档（缺口显式呈现）。</param>
/// <param name="MissingSources">请求需要但缺失的来源描述。</param>
/// <param name="Complete">检索范围是否完整。</param>
public sealed record NovelContextCoverage(
    IReadOnlyList<string> IndexedDocumentIds,
    IReadOnlyList<string> UnindexedDocumentIds,
    IReadOnlyList<string> MissingSources,
    bool Complete);

/// <summary>失效输入：上下文基于的版本已变化（旧结果不得标 current）。</summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="BasedRevision">编译时修订。</param>
/// <param name="CurrentRevision">当前修订。</param>
/// <param name="Reason">原因。</param>
public sealed record NovelStaleDependency(
    string DocumentId,
    long BasedRevision,
    long CurrentRevision,
    string? Reason = null);

/// <summary>上下文时效性。</summary>
/// <param name="StaleInputs">已失效依赖。</param>
/// <param name="IndexLag">索引滞后描述（可空）。</param>
/// <param name="IsCurrent">是否与权威版本一致。</param>
public sealed record NovelContextStaleness(
    IReadOnlyList<NovelStaleDependency> StaleInputs,
    bool IsCurrent,
    string? IndexLag = null);

/// <summary>上下文内容分段。</summary>
/// <param name="Role">分段角色。</param>
/// <param name="Text">文本。</param>
/// <param name="DocumentId">来源文档（可空）。</param>
/// <param name="Revision">来源修订（可空）。</param>
/// <param name="EstimatedTokens">估算 token 数。</param>
public sealed record NovelContextSection(
    NovelContextSectionRole Role,
    string Text,
    string? DocumentId = null,
    long? Revision = null,
    int EstimatedTokens = 0);

/// <summary>上下文正文。</summary>
/// <param name="Sections">有序分段。</param>
/// <param name="EstimatedTokens">总估算 token。</param>
public sealed record NovelContextContent(
    IReadOnlyList<NovelContextSection> Sections,
    int EstimatedTokens);

/// <summary>编译状态。</summary>
public enum NovelContextStatus
{
    /// <summary>完整：覆盖与预算都满足。</summary>
    Complete,

    /// <summary>降级：模型派生未就绪，用原文 + 作者设定 fallback，缺口显式呈现。</summary>
    Degraded,

    /// <summary>预算不足：硬约束放不下，返回可解释失败而不是静默裁掉禁令。</summary>
    InsufficientBudget,
}

/// <summary>
/// 编译产物：固定 read set，显式来源/排除类别/覆盖/时效/内容。
/// 全书摘要不能替代原文证据。
/// </summary>
/// <param name="PackId">稳定包 id（可缓存的 key 派生）。</param>
/// <param name="Request">原始请求。</param>
/// <param name="ReadSet">
/// 编译时固定的**当前 head 级**读集（生成结束由 authority 再验证）。作者基线文档按基线修订读取，
/// 不混进这里——它们表达为 <see cref="Baselines"/>，否则「基线钉 r1、文档 head r2」的包提交时会被
/// head 比对误判为 stale。
/// </param>
/// <param name="IncludedSources">纳入来源。</param>
/// <param name="ExcludedCategories">显式排除类别（如“其他角色私有知情”“未授权未来事实”）。</param>
/// <param name="Coverage">覆盖。</param>
/// <param name="Staleness">时效。</param>
/// <param name="Content">内容。</param>
/// <param name="Status">状态。</param>
/// <param name="Failure">失败说明（预算不足/模型不可用等）。</param>
/// <param name="Baselines">
/// 本包依赖的作者基线指针（Canon/Intent，含完整文档 + 修订）。与 <see cref="ReadSet"/> 一起构成
/// 完整的读依赖合同；只把基线修订塞进 head 级读集会与 core 的 head 校验冲突。
/// </param>
public sealed record NovelContextPack(
    string PackId,
    NovelContextRequest Request,
    IReadOnlyList<NovelDocumentRef> ReadSet,
    IReadOnlyList<NovelContextSource> IncludedSources,
    IReadOnlyList<string> ExcludedCategories,
    NovelContextCoverage Coverage,
    NovelContextStaleness Staleness,
    NovelContextContent Content,
    NovelContextStatus Status,
    NovelFailure? Failure = null,
    NovelBaselineDependency? Baselines = null)
{
    /// <summary>
    /// 可直接交给 <c>INovelStore.CommitAsync</c> 的完整读依赖（head 级依赖 + 基线指针依赖）。
    /// 消费者不需要自己再拼一遍，工具调用也拿到同一份合同。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public NovelReadSet ReadDependencies => new(ReadSet, Complete: true, Baselines);
}

/// <summary>上下文/索引状态（web 面板与任务前置检查用）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="IndexedRevision">索引覆盖到的修订（按文档聚合的多版本向量）。</param>
/// <param name="PendingDerivations">待派生文档。</param>
/// <param name="ModelAvailable">派生模型/提取器是否可用。</param>
/// <param name="UnavailableReason">不可用原因（不得假装同步）。</param>
public sealed record NovelContextIndexStatus(
    string BookId,
    string BranchId,
    IReadOnlyDictionary<string, long> IndexedRevision,
    IReadOnlyList<string> PendingDerivations,
    bool ModelAvailable,
    string? UnavailableReason = null);

/// <summary>
/// 版本化上下文编译 seam（N05）。为 N06/N07/N09 提供同一上下文服务；
/// 索引 namespace = BookId + BranchId + document revision + extractor/schema version。
/// </summary>
public interface INovelContextService
{
    /// <summary>
    /// 按请求编译上下文包。缺失索引/未完成派生显式呈现（<see cref="NovelContextStatus.Degraded"/>），
    /// 不允许用空索引假装全部已知；硬约束不因预算被静默裁掉。
    /// </summary>
    /// <param name="request">编译请求。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelContextPack> CompileAsync(
        NovelContextRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取索引/派生状态。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelContextIndexStatus> GetIndexStatusAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);
}
