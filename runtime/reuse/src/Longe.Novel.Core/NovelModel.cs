namespace Longe.Novel.Core;

/// <summary>文档种类。功法/能力是可选类型，题材未知时不强制任何类型字段。</summary>
public enum NovelDocumentKind
{
    /// <summary>正文（卷/章/场景正文）。</summary>
    Manuscript,

    /// <summary>大纲。</summary>
    Outline,

    /// <summary>人物小传/人物设定。</summary>
    Character,

    /// <summary>世界设定。</summary>
    World,

    /// <summary>道具设定。</summary>
    Item,

    /// <summary>能力/功法设定（可选类型）。</summary>
    Ability,

    /// <summary>作者自定义设定文档。</summary>
    Custom,
}

/// <summary>内容块归属。</summary>
public enum NovelBlockOwnership
{
    /// <summary>作者管理：显式作者编辑后进入该归属，后台归纳不得静默覆盖。</summary>
    Author,

    /// <summary>AI 管理：可在授权范围内被派生结果更新。</summary>
    AiManaged,
}

/// <summary>
/// 不可变修订里的一个内容块。BlockId 跨修订稳定；Locked 块需明确解锁或一次性授权才能改。
/// </summary>
/// <param name="BlockId">稳定块 id；同一文档内唯一。</param>
/// <param name="Text">块内容（UTF-8 文本；富文本/结构化正文由上层决定如何编码）。</param>
/// <param name="Ownership">归属。</param>
/// <param name="Locked">锁定：后台归纳没有许可，作者需明确解锁/一次性授权。</param>
/// <param name="BlockKind">可选块标签（如 heading/quote），不参与身份。</param>
public sealed record NovelBlock(
    string BlockId,
    string Text,
    NovelBlockOwnership Ownership = NovelBlockOwnership.Author,
    bool Locked = false,
    string? BlockKind = null);

/// <summary>文档版本引用，用于快照里的 canon/意图固定（格式语义：documentId + revision）。</summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="Revision">修订号。</param>
public sealed record NovelDocumentRef(string DocumentId, long Revision);

/// <summary>
/// 精确固定输入的不可变作品快照。所有依赖都表达为文档修订引用；
/// <see cref="Structure"/> 是该分支在该修订的冻结结构（卷/章/场景顺序），
/// 导出与分支读取一律用它，不读“当前”可变结构。
/// <see cref="CanonRevision"/> 是当前正史基线，<see cref="IntentRevision"/> 是作者设定/契约引用，
/// 与正文已经实现的状态分开。
/// </summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="Revision">分支 head 修订号（分支内单调）。</param>
/// <param name="DocumentRevisions">该分支全部文档的修订号。</param>
/// <param name="Structure">该分支在该修订的冻结结构节点列表。</param>
/// <param name="CanonRevision">正史基线文档引用（可空 = 未显式钉住）。</param>
/// <param name="IntentRevision">作者意图/契约文档引用（可空）。</param>
/// <param name="CapturedAt">快照生成时间（UTC）。</param>
public sealed record NovelSnapshot(
    string BookId,
    string BranchId,
    long Revision,
    IReadOnlyDictionary<string, long> DocumentRevisions,
    IReadOnlyList<NovelStructureNode> Structure,
    NovelDocumentRef? CanonRevision = null,
    NovelDocumentRef? IntentRevision = null,
    DateTimeOffset CapturedAt = default);

/// <summary>卷/章/场景结构节点种类。</summary>
public enum NovelStructureNodeKind
{
    /// <summary>卷。</summary>
    Volume,

    /// <summary>章。</summary>
    Chapter,

    /// <summary>场景。</summary>
    Scene,
}

/// <summary>
/// 结构节点：卷/章/场景以稳定 NodeId 表达，标题与顺序可变，不得以数组下标代替身份。
/// </summary>
/// <param name="NodeId">稳定节点 id。</param>
/// <param name="Kind">节点种类。</param>
/// <param name="ParentId">父节点（卷可空 = 顶层）。</param>
/// <param name="OrderKey">稳定排序键（同父下 ordinal 排序，不要求连续）。</param>
/// <param name="Title">可变标题。</param>
/// <param name="DocumentId">承载正文的文档 id（卷通常可空）。</param>
public sealed record NovelStructureNode(
    string NodeId,
    NovelStructureNodeKind Kind,
    string? ParentId = null,
    string OrderKey = "000000",
    string Title = "",
    string? DocumentId = null);

/// <summary>不可变文档修订视图（按修订号读取）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="DocumentId">文档 id。</param>
/// <param name="Kind">文档种类。</param>
/// <param name="Title">标题。</param>
/// <param name="Revision">修订号。</param>
/// <param name="ParentRevision">父修订号（首版为 null）。</param>
/// <param name="ContentHash">块内容的规范哈希（小写十六进制 sha256；不含元数据）。</param>
/// <param name="Blocks">完整不可变块列表。</param>
/// <param name="BlockVersions">块版本向量：blockId → 该块最近一次变化的文档修订号（块级 CAS 用）。</param>
/// <param name="CommittedBy">修改者（human:/session:）。</param>
/// <param name="SourceTaskId">来源任务（可空）。</param>
/// <param name="CommittedAt">提交时间（UTC）。</param>
/// <param name="TransactionId">产生该修订的事务 id。</param>
/// <param name="RestoredFromRevision">由恢复/回滚产生时，指向被恢复的旧修订（产生新修订，不抹历史）。</param>
/// <param name="Message">提交说明（可空）。</param>
public sealed record NovelDocumentRevision(
    string BookId,
    string BranchId,
    string DocumentId,
    NovelDocumentKind Kind,
    string Title,
    long Revision,
    long? ParentRevision,
    string ContentHash,
    IReadOnlyList<NovelBlock> Blocks,
    IReadOnlyDictionary<string, long> BlockVersions,
    string CommittedBy,
    string? SourceTaskId,
    DateTimeOffset CommittedAt,
    string? TransactionId = null,
    long? RestoredFromRevision = null,
    string? Message = null);

/// <summary>文档读取查询；<see cref="Revision"/> 为 null 时读分支 head 的当前修订。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="DocumentId">文档 id。</param>
/// <param name="Revision">指定不可变修订；null = head。</param>
public sealed record NovelDocumentQuery(
    string BookId,
    string BranchId,
    string DocumentId,
    long? Revision = null);

/// <summary>修订历史摘要（不含块内容）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="DocumentId">文档 id。</param>
/// <param name="Revision">修订号。</param>
/// <param name="ParentRevision">父修订号。</param>
/// <param name="ContentHash">内容哈希。</param>
/// <param name="ChangedBlockIds">相对父修订变化的块 id。</param>
/// <param name="CommittedBy">修改者。</param>
/// <param name="SourceTaskId">来源任务。</param>
/// <param name="CommittedAt">提交时间。</param>
/// <param name="TransactionId">事务 id。</param>
/// <param name="RestoredFromRevision">恢复来源旧修订。</param>
/// <param name="Message">说明。</param>
public sealed record NovelRevisionSummary(
    string BookId,
    string BranchId,
    string DocumentId,
    long Revision,
    long? ParentRevision,
    string ContentHash,
    IReadOnlyList<string> ChangedBlockIds,
    string CommittedBy,
    string? SourceTaskId,
    DateTimeOffset CommittedAt,
    string? TransactionId = null,
    long? RestoredFromRevision = null,
    string? Message = null);

/// <summary>分支视图。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="BaseBranchId">派生来源分支（主线为 null）。</param>
/// <param name="BaseRevision">派生点修订号（主线为 null）。</param>
/// <param name="Label">可读标签。</param>
/// <param name="Revision">当前 head 修订号。</param>
/// <param name="IsDefault">是否默认分支。</param>
/// <param name="CreatedAt">创建时间（UTC）。</param>
/// <param name="UpdatedAt">最后提交时间（UTC）。</param>
public sealed record NovelBranchView(
    string BookId,
    string BranchId,
    string? BaseBranchId,
    long? BaseRevision,
    string? Label,
    long Revision,
    bool IsDefault,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>作品视图。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="Title">书名。</param>
/// <param name="DefaultBranchId">默认分支 id。</param>
/// <param name="Branches">分支列表。</param>
/// <param name="Structure">默认分支的当前可变结构；分支冻结结构读 <see cref="NovelSnapshot.Structure"/>。</param>
/// <param name="Revision">作品级修订号（所有分支提交都会推进）。</param>
/// <param name="CreatedAt">创建时间。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
public sealed record NovelBookView(
    string BookId,
    string Title,
    string DefaultBranchId,
    IReadOnlyList<NovelBranchView> Branches,
    IReadOnlyList<NovelStructureNode> Structure,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>作品摘要（列举用，不展开分支与结构）。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="Title">书名。</param>
/// <param name="DefaultBranchId">默认分支。</param>
/// <param name="Revision">作品级修订号。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
public sealed record NovelBookSummary(
    string BookId,
    string Title,
    string DefaultBranchId,
    long Revision,
    DateTimeOffset UpdatedAt);
