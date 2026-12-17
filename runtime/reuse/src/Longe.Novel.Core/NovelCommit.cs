namespace Longe.Novel.Core;

/// <summary>
/// 读依赖集合：调用方声明本次提交实际读过/依赖的文档修订。
/// </summary>
/// <remarks>
/// <see cref="Complete"/> 表示依赖是否已经完全声明：<c>false</c>（无法确定读取依赖）时
/// 存储采取保守冲突——基线快照之后任何不在写范围内的文档变化都判
/// <see cref="NovelErrorCodes.ReadSetChanged"/>，绝不“只验证目标章”而放过已变设定。
/// <see cref="Baselines"/> 是**可选**的指针级依赖：只有确实基于作者 Canon/Intent 基线做生成
/// 的调用方（如派生、续写）才声明它；普通保存不声明，因此不会因为基线指针变化而全书串行冲突。
/// </remarks>
/// <param name="Dependencies">依赖文档及各自修订号。</param>
/// <param name="Complete">依赖集是否完整已知。</param>
/// <param name="Baselines">显式基线指针依赖（可空 = 本提交不依赖基线指针）。</param>
public sealed record NovelReadSet(
    IReadOnlyList<NovelDocumentRef> Dependencies,
    bool Complete = true,
    NovelBaselineDependency? Baselines = null);

/// <summary>
/// 基线指针依赖：生成时使用的 <see cref="NovelSnapshot.CanonRevision"/> /
/// <see cref="NovelSnapshot.IntentRevision"/>。指针改指别的文档或修订后，基于旧基线的生成必须被拒绝，
/// 即使旧基线文档本身没有被修改。
/// </summary>
/// <param name="Canon">生成时使用的正史基线指针（null = 当时不存在）。</param>
/// <param name="Intent">生成时使用的作者意图指针（null = 当时不存在）。</param>
public sealed record NovelBaselineDependency(
    NovelDocumentRef? Canon = null,
    NovelDocumentRef? Intent = null);

/// <summary>写操作种类：宿主据此与工具/审批面做业务授权展示；存储据此验证改动集合。</summary>
public enum NovelWriteOperation
{
    /// <summary>创建文档。</summary>
    CreateDocument,

    /// <summary>编辑块（内容/ownership/锁定）。</summary>
    EditBlocks,

    /// <summary>编辑文档元数据（标题/种类）。</summary>
    EditMetadata,

    /// <summary>调整卷/章/场景结构。</summary>
    ChangeStructure,

    /// <summary>发布派生结果（仅 novel-context 派生路径）。</summary>
    PublishDerived,

    /// <summary>更新作者意图/契约基线引用（作者决策；见 <see cref="NovelBaselineRefUpdate"/>）。</summary>
    UpdateAuthorIntent,

    /// <summary>更新正史基线引用（作者决策）。</summary>
    UpdateCanonBaseline,
}

/// <summary>
/// 业务写范围：一次提交声明自己会动的作品/分支/文档与操作种类。
/// </summary>
/// <remarks>
/// 这是<b>业务授权声明</b>，由调用方（经典入口、工具、派生 worker）在批准范围内给出，
/// 存储逐项验证改动不越界；它<b>不是</b>宿主执行授权：沙箱、工具权限、预算、
/// AllowedOnce 由宿主在调用本 API 之前独立检查，本合同不签发任何权限。
/// </remarks>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="DocumentIds">允许写/创建的文档 id（空表示只写结构或附属记录）。</param>
/// <param name="Operations">声明的操作种类。</param>
/// <param name="BlockIds">块级白名单：documentId → 允许改的块 id；含某文档条目后，该文档未列出的块一律拒绝（新建块也必须列出）。null = 文档级放行。</param>
public sealed record NovelWriteScope(
    string BookId,
    string BranchId,
    IReadOnlyList<string> DocumentIds,
    IReadOnlyList<NovelWriteOperation> Operations,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? BlockIds = null);

/// <summary>
/// 一次性编辑授权：作者明确允许 AI 本次修改作者块/锁块，不永久改变 ownership。
/// 后台归纳（派生路径）永远携带 null 且无权修改作者块。
/// </summary>
/// <param name="AuthorBlockEdit">允许本次改作者管理块。</param>
/// <param name="LockedBlockEdit">允许本次改锁定块（需额外明确确认）。</param>
public sealed record NovelEditGrant(
    bool AuthorBlockEdit = false,
    bool LockedBlockEdit = false);

/// <summary>块补丁操作。</summary>
public enum NovelBlockPatchKind
{
    /// <summary>新增或替换块内容；新块默认取补丁声明的 ownership。</summary>
    Upsert,

    /// <summary>删除块。</summary>
    Delete,

    /// <summary>改变 ownership（作者可将 AI 区转手写，或显式交回 AI）。</summary>
    SetOwnership,

    /// <summary>锁定/解锁。</summary>
    SetLocked,

    /// <summary>调整块顺序（同文档内位置）。</summary>
    Move,
}

/// <summary>单个块补丁。</summary>
/// <param name="BlockId">目标块 id。</param>
/// <param name="Kind">操作。</param>
/// <param name="Text">Upsert 的新内容。</param>
/// <param name="Ownership">Upsert/SetOwnership 的目标归属。</param>
/// <param name="Locked">SetLocked 的目标值。</param>
/// <param name="BlockKind">Upsert 的块标签。</param>
/// <param name="Position">Move 的目标位置（同文档块序）。</param>
/// <param name="ExpectedVersion">块级 CAS：必须等于块当前版本（0 = 要求块不存在/新建）；null 时该块由 <see cref="NovelChange.ExpectedRevision"/> 文档级 CAS 保护。</param>
public sealed record NovelBlockPatch(
    string BlockId,
    NovelBlockPatchKind Kind,
    string? Text = null,
    NovelBlockOwnership? Ownership = null,
    bool? Locked = null,
    string? BlockKind = null,
    int? Position = null,
    long? ExpectedVersion = null);

/// <summary>结构节点编辑操作。</summary>
public enum NovelStructureEditKind
{
    /// <summary>新增或更新节点。</summary>
    Upsert,

    /// <summary>删除节点（子节点/文档归属需先处理）。</summary>
    Delete,

    /// <summary>移动节点（改父/顺序）。</summary>
    Move,
}

/// <summary>结构节点编辑。</summary>
/// <param name="NodeId">节点 id。</param>
/// <param name="Kind">操作。</param>
/// <param name="NodeKind">Upsert 的节点种类。</param>
/// <param name="ParentId">父节点。</param>
/// <param name="OrderKey">排序键。</param>
/// <param name="Title">标题。</param>
/// <param name="DocumentId">绑定文档。</param>
public sealed record NovelStructureEdit(
    string NodeId,
    NovelStructureEditKind Kind,
    NovelStructureNodeKind? NodeKind = null,
    string? ParentId = null,
    string? OrderKey = null,
    string? Title = null,
    string? DocumentId = null);

/// <summary>提交中的单个改动。</summary>
public enum NovelChangeKind
{
    /// <summary>创建文档（含初始块）。</summary>
    CreateDocument,

    /// <summary>块级补丁。</summary>
    PatchBlocks,

    /// <summary>文档元数据。</summary>
    SetDocumentMetadata,

    /// <summary>结构编辑。</summary>
    EditStructure,
}

/// <summary>提交改动（单一可 JSON 序列化形状，避免多态反序列化歧义）。</summary>
/// <param name="Kind">改动种类。</param>
/// <param name="DocumentId">目标文档（结构编辑可为空）。</param>
/// <param name="DocumentKind">创建时的文档种类。</param>
/// <param name="Title">创建/元数据标题。</param>
/// <param name="ExpectedRevision">目标文档的期望当前修订（文档级 CAS，null 不检查；块级 CAS 由 <see cref="NovelBlockPatch.ExpectedVersion"/> 提供，两者至少要有一个，否则拒绝盲写）。</param>
/// <param name="InitialBlocks">创建文档的初始块。</param>
/// <param name="BlockPatches">块补丁。</param>
/// <param name="Structure">结构编辑。</param>
public sealed record NovelChange(
    NovelChangeKind Kind,
    string? DocumentId = null,
    NovelDocumentKind? DocumentKind = null,
    string? Title = null,
    long? ExpectedRevision = null,
    IReadOnlyList<NovelBlock>? InitialBlocks = null,
    IReadOnlyList<NovelBlockPatch>? BlockPatches = null,
    NovelStructureEdit? Structure = null);

/// <summary>
/// 版本化附属记录变更：封闭 ChangeSet / ImpactItem / VariantState / Batch / ChapterBrief /
/// CompletionSnapshot / ExportReceipt 等领域词汇共享同一 authority、CAS 与幂等事务。
/// </summary>
/// <remarks>
/// BodyJson 由所属能力合同声明 schema；core 只负责版本号、CAS、幂等与事务同发布，
/// 不解释业务含义。记录随文档 patch 同事务提交，因此“改稿 + 失效标记”不会半发布。
/// </remarks>
/// <param name="RecordKind">记录类别（如 <c>continuity.changeset</c>）。</param>
/// <param name="RecordId">稳定记录 id。</param>
/// <param name="BodyJson">规范 JSON 载荷。</param>
/// <param name="ExpectedRevision">期望当前记录修订（CAS）；null 且 <see cref="CreateOnly"/> = 仅创建。</param>
/// <param name="CreateOnly">true = 不存在才写，已存在返回 Conflict。</param>
public sealed record NovelRecordChange(
    string RecordKind,
    string RecordId,
    string BodyJson,
    long? ExpectedRevision = null,
    bool CreateOnly = false);

/// <summary>版本化附属记录视图。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="RecordKind">记录类别。</param>
/// <param name="RecordId">记录 id。</param>
/// <param name="Revision">记录修订号（每次写单调递增）。</param>
/// <param name="BodyJson">规范 JSON 载荷。</param>
/// <param name="UpdatedAt">更新时间。</param>
/// <param name="UpdatedBy">修改者。</param>
/// <param name="TransactionId">产生该修订的事务。</param>
public sealed record NovelRecordView(
    string BookId,
    string BranchId,
    string RecordKind,
    string RecordId,
    long Revision,
    string BodyJson,
    DateTimeOffset UpdatedAt,
    string? UpdatedBy = null,
    string? TransactionId = null);

/// <summary>附属记录查询。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="RecordKind">记录类别。</param>
/// <param name="Limit">最多返回条数。</param>
/// <param name="AfterRecordId">仅返回字典序在该 id 之后的记录（分页）。</param>
public sealed record NovelRecordQuery(
    string BookId,
    string BranchId,
    string RecordKind,
    int Limit = 100,
    string? AfterRecordId = null);

/// <summary>
/// 受控基线引用更新：作者意图/契约与正史基线的原子变更。
/// </summary>
/// <remarks>
/// 必须与文档改动同事务提交，且 <see cref="NovelWriteScope.Operations"/> 显式包含对应操作；
/// 只有 Human（owner 本人）可下发；显式引用必须指向同书同分支真实存在的文档修订；
/// <c>FollowsWrite</c> 形式引用同一事务中该文档产生的新修订（不能拿分支 head 冒充文档修订）；
/// Expected 字段是当前基线的 CAS，晚到旧写返回冲突。
/// </remarks>
/// <param name="Canon">新的正史基线引用（可空 = 不改）。</param>
/// <param name="Intent">新的作者意图/契约引用（可空 = 不改）。</param>
/// <param name="ExpectedCanon">当前正史基线 exact CAS；null 表示预期当前不存在（不是跳过校验）。被修改的基线必须精确匹配。</param>
/// <param name="ExpectedIntent">当前意图基线 exact CAS；null 表示预期当前不存在（不是跳过校验）。被修改的基线必须精确匹配。</param>
/// <param name="CanonFollowsWrite">true = 正史基线取同一事务中该文档的新修订（此时 Canon 的 DocumentId 必须有改动）。</param>
/// <param name="IntentFollowsWrite">true = 意图基线取同一事务中该文档的新修订。</param>
public sealed record NovelBaselineRefUpdate(
    NovelDocumentRef? Canon = null,
    NovelDocumentRef? Intent = null,
    NovelDocumentRef? ExpectedCanon = null,
    NovelDocumentRef? ExpectedIntent = null,
    bool CanonFollowsWrite = false,
    bool IntentFollowsWrite = false);

/// <summary>基线引用更新事件载荷（N08 消费）。</summary>
/// <param name="PreviousCanon">变更前正史基线。</param>
/// <param name="Canon">变更后正史基线。</param>
/// <param name="PreviousIntent">变更前作者意图。</param>
/// <param name="Intent">变更后作者意图。</param>
public sealed record NovelBaselineUpdatedEvent(
    NovelDocumentRef? PreviousCanon = null,
    NovelDocumentRef? Canon = null,
    NovelDocumentRef? PreviousIntent = null,
    NovelDocumentRef? Intent = null);

/// <summary>
/// 提交请求。存储校验顺序固定为：调用作用域 → 请求形状 → 写范围覆盖 →
/// 读集/期望修订 CAS → ownership/锁定 → 单事务应用（文档修订 + 附属记录 + outbox）。
/// </summary>
/// <param name="RequestId">幂等键（1–128 可打印 ASCII）；同键同载荷返回原回执，不同载荷拒绝。</param>
/// <param name="BaseSnapshot">可选基线快照：无关文档变化不阻塞；<see cref="NovelReadSet.Complete"/> 为 false 时保守冲突。</param>
/// <param name="ReadSet">读依赖。</param>
/// <param name="WriteScope">业务写范围。</param>
/// <param name="Changes">文档/结构改动。</param>
/// <param name="Records">附属记录改动（与文档改动同事务）。</param>
/// <param name="Message">提交说明。</param>
/// <param name="SourceTaskId">来源任务（Agent 提交时带）。</param>
/// <param name="EditGrant">一次性编辑授权（后台派生路径必须为 null）。</param>
/// <param name="BaselineUpdate">受控基线引用更新（作者决策；见 <see cref="NovelBaselineRefUpdate"/>）。</param>
public sealed record NovelCommitRequest(
    string RequestId,
    NovelReadSet ReadSet,
    NovelWriteScope WriteScope,
    IReadOnlyList<NovelChange> Changes,
    NovelSnapshot? BaseSnapshot = null,
    IReadOnlyList<NovelRecordChange>? Records = null,
    string? Message = null,
    string? SourceTaskId = null,
    NovelEditGrant? EditGrant = null,
    NovelBaselineRefUpdate? BaselineUpdate = null);

/// <summary>附属记录追加请求（只写记录、不碰文档的轻量事务）。</summary>
/// <param name="RequestId">幂等键。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="Records">记录改动。</param>
/// <param name="Message">说明。</param>
/// <param name="SourceTaskId">来源任务。</param>
public sealed record NovelRecordAppendRequest(
    string RequestId,
    string BookId,
    string BranchId,
    IReadOnlyList<NovelRecordChange> Records,
    string? Message = null,
    string? SourceTaskId = null);

/// <summary>提交结果状态。</summary>
public enum NovelCommitStatus
{
    /// <summary>已提交（或幂等重放返回原回执）。</summary>
    Committed,

    /// <summary>CAS/读集/保守依赖冲突；候选载荷未被写入，调用方应重取上下文后重试。</summary>
    Conflict,

    /// <summary>业务写范围拒绝（scope 未被授权覆盖本次改动）。</summary>
    ScopeDenied,
}

/// <summary>提交结果。</summary>
/// <param name="Status">状态。</param>
/// <param name="Receipt">Committed 时的回执。</param>
/// <param name="Conflict">Conflict 时的冲突详情（保留当前版本，便于重基底）。</param>
/// <param name="Denied">ScopeDenied 时的失败。</param>
public sealed record NovelCommitResult(
    NovelCommitStatus Status,
    NovelCommitReceipt? Receipt = null,
    NovelConflict? Conflict = null,
    NovelFailure? Denied = null);

/// <summary>单个文档在本次提交中的变化。</summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="PreviousRevision">旧修订（新文档为 null）。</param>
/// <param name="Revision">新修订。</param>
/// <param name="ContentHash">新内容哈希。</param>
/// <param name="ChangedBlockIds">变化块 id。</param>
public sealed record NovelChangedDocument(
    string DocumentId,
    long? PreviousRevision,
    long Revision,
    string ContentHash,
    IReadOnlyList<string> ChangedBlockIds);

/// <summary>提交回执（同 requestId 重放返回同一回执，<see cref="Replayed"/> 标记重放）。</summary>
/// <param name="TransactionId">事务 id（崩溃恢复对账用）。</param>
/// <param name="RequestId">幂等键。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="Revision">提交后分支 head 修订。</param>
/// <param name="DocumentRevisions">提交后涉及文档的修订向量。</param>
/// <param name="ChangedDocuments">文档变化。</param>
/// <param name="RecordRevisions">附属记录变化后的修订。</param>
/// <param name="OutboxSequence">本次事务最后一个 outbox 序号。</param>
/// <param name="CommittedAt">提交时间。</param>
/// <param name="Replayed">是否幂等重放（未产生新写入）。</param>
public sealed record NovelCommitReceipt(
    string TransactionId,
    string RequestId,
    string BookId,
    string BranchId,
    long Revision,
    IReadOnlyDictionary<string, long> DocumentRevisions,
    IReadOnlyList<NovelChangedDocument> ChangedDocuments,
    IReadOnlyDictionary<string, long> RecordRevisions,
    long OutboxSequence,
    DateTimeOffset CommittedAt,
    bool Replayed = false);

/// <summary>冲突详情；<see cref="CurrentRevisions"/> 是当前真实版本，供调用方重基底。</summary>
/// <param name="Code">失败码（stale-revision/read-set-changed/request-conflict 等）。</param>
/// <param name="Message">说明。</param>
/// <param name="CurrentRevisions">当前版本。</param>
/// <param name="CandidateRef">可选的候选引用（保留未提交候选，不写入权威）。</param>
/// <param name="MismatchedDocumentIds">不匹配的文档 id。</param>
public sealed record NovelConflict(
    string Code,
    string Message,
    IReadOnlyDictionary<string, long> CurrentRevisions,
    string? CandidateRef = null,
    IReadOnlyList<string>? MismatchedDocumentIds = null);

/// <summary>outbox 事件种类。</summary>
public enum NovelOutboxEventKind
{
    /// <summary>新作品创建。</summary>
    BookCreated,

    /// <summary>文档提交（changed blocks/old-new revision/provenance/transactionId）。</summary>
    DocumentCommitted,

    /// <summary>分支创建。</summary>
    BranchCreated,

    /// <summary>恢复/回滚产生新修订。</summary>
    Restored,

    /// <summary>派生结果发布（N04）。</summary>
    DerivedPublished,

    /// <summary>来源撤回导致派生事实撤回（N04）。</summary>
    SourcesRetracted,

    /// <summary>附属记录写入（ChangeSet/ImpactItem/Batch 等）。</summary>
    RecordAppended,

    /// <summary>结构编辑。</summary>
    StructureChanged,

    /// <summary>作者/正史基线引用更新。</summary>
    BaselineUpdated,
}

/// <summary>文档提交事件载荷（N04/N08 消费）。</summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="PreviousRevision">旧修订。</param>
/// <param name="Revision">新修订。</param>
/// <param name="ContentHash">新内容哈希。</param>
/// <param name="ChangedBlockIds">变化块 id。</param>
/// <param name="CommittedBy">修改者（human:/session:）。</param>
/// <param name="SourceTaskId">来源任务。</param>
/// <param name="DerivationVersion">派生版本（派生发布时非空）。</param>
/// <param name="TransactionId">事务 id。</param>
public sealed record NovelDocumentCommittedEvent(
    string DocumentId,
    long? PreviousRevision,
    long Revision,
    string ContentHash,
    IReadOnlyList<string> ChangedBlockIds,
    string CommittedBy,
    string? SourceTaskId = null,
    string? DerivationVersion = null,
    string? TransactionId = null);

/// <summary>附属记录写入事件载荷。</summary>
/// <param name="RecordKind">记录类别。</param>
/// <param name="RecordId">记录 id。</param>
/// <param name="Revision">新修订。</param>
/// <param name="TransactionId">事务 id。</param>
public sealed record NovelRecordAppendedEvent(
    string RecordKind,
    string RecordId,
    long Revision,
    string? TransactionId = null);

/// <summary>outbox 事件（同一事务内与文档修订一起发布）。</summary>
/// <param name="Sequence">分支内单调序号（从 1 开始）。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="Kind">事件种类。</param>
/// <param name="TransactionId">事务 id。</param>
/// <param name="At">事件时间。</param>
/// <param name="RequestId">幂等键。</param>
/// <param name="ActorId">操作者。</param>
/// <param name="Document">文档提交载荷。</param>
/// <param name="Record">附属记录载荷。</param>
/// <param name="Branch">分支创建载荷。</param>
/// <param name="Baseline">基线引用更新载荷。</param>
public sealed record NovelOutboxEvent(
    long Sequence,
    string BookId,
    string BranchId,
    NovelOutboxEventKind Kind,
    string TransactionId,
    DateTimeOffset At,
    string? RequestId = null,
    string? ActorId = null,
    NovelDocumentCommittedEvent? Document = null,
    NovelRecordAppendedEvent? Record = null,
    NovelBranchView? Branch = null,
    NovelBaselineUpdatedEvent? Baseline = null);

/// <summary>outbox 读取查询。</summary>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="AfterSequence">仅返回序号大于该值的记录。</param>
/// <param name="Max">最多返回条数。</param>
public sealed record NovelOutboxQuery(
    string BookId,
    string BranchId,
    long AfterSequence = 0,
    int Max = 256);

/// <summary>订阅通知（进程内；跨进程提交不推送）。Scope 是存储内核校验过的调用作用域，消费方不得自行推断。</summary>
/// <param name="Scope">经内核验证的作品作用域。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="Event">事件。</param>
public sealed record NovelStoreEvent(
    NovelScope Scope,
    string BookId,
    string BranchId,
    NovelOutboxEvent Event);

/// <summary>创建作品时的初始文档。</summary>
/// <param name="DocumentId">稳定文档 id。</param>
/// <param name="Kind">文档种类。</param>
/// <param name="Title">标题。</param>
/// <param name="Blocks">初始块（为空则创建空文档）。</param>
public sealed record NovelInitialDocument(
    string DocumentId,
    NovelDocumentKind Kind,
    string Title,
    IReadOnlyList<NovelBlock>? Blocks = null);

/// <summary>创建作品请求。BookId 缺省时由 RequestId 稳定派生（重启后不变）。</summary>
/// <param name="RequestId">幂等键（同键同载荷返回同一作品）。</param>
/// <param name="Title">书名。</param>
/// <param name="BookId">可选显式作品 id。</param>
/// <param name="DefaultBranchId">默认分支 id（缺省 <c>main</c>）。</param>
/// <param name="InitialDocuments">初始设定/正文文档（N06 开书用）。</param>
/// <param name="Structure">初始结构节点。</param>
/// <param name="CanonRevision">初始正史基线。</param>
/// <param name="IntentRevision">初始作者意图引用。</param>
public sealed record NovelCreateBookRequest(
    string RequestId,
    string Title,
    string? BookId = null,
    string DefaultBranchId = "main",
    IReadOnlyList<NovelInitialDocument>? InitialDocuments = null,
    IReadOnlyList<NovelStructureNode>? Structure = null,
    NovelDocumentRef? CanonRevision = null,
    NovelDocumentRef? IntentRevision = null);

/// <summary>创建分支请求：以某快照为基底隔离后续稿件/计划。</summary>
/// <param name="RequestId">幂等键。</param>
/// <param name="Base">基底快照（必须属于同一作品且修订仍存在）。</param>
/// <param name="NewBranchId">显式新分支 id（缺省由 RequestId 稳定派生）。</param>
/// <param name="Label">可读标签。</param>
public sealed record NovelCreateBranchRequest(
    string RequestId,
    NovelSnapshot Base,
    string? NewBranchId = null,
    string? Label = null);

/// <summary>恢复目标：把文档某个历史修订的块内容作为一次<b>新</b>修订写回（不抹历史）。</summary>
/// <param name="DocumentId">文档 id。</param>
/// <param name="Revision">要恢复的历史修订。</param>
/// <param name="ExpectedRevision">当前修订 CAS（必填；晚到恢复不得覆盖新稿）。</param>
/// <param name="ExpectedContentHash">可选，校验历史修订哈希。</param>
public sealed record NovelRestoreTarget(
    string DocumentId,
    long Revision,
    long ExpectedRevision,
    string? ExpectedContentHash = null);

/// <summary>恢复/回滚请求（与提交同口径：readset + 写范围 + CAS，不能绕验证直接回写旧修订）。</summary>
/// <param name="RequestId">幂等键。</param>
/// <param name="BookId">作品 id。</param>
/// <param name="BranchId">分支 id。</param>
/// <param name="ReadSet">读依赖（与提交相同语义：Complete=false + BaseSnapshot 时保守冲突）。</param>
/// <param name="WriteScope">业务写范围（必须覆盖全部目标文档与 EditBlocks 操作）。</param>
/// <param name="Targets">要恢复的文档修订（每个目标带当前修订 CAS）。</param>
/// <param name="EditGrant">一次性编辑授权：Agent/Task 恢复会改动 Author/Locked 块时必须显式授权，与提交同一规则。</param>
/// <param name="BaseSnapshot">可选基线快照；提供时存储会核实它是服务端真实快照，不信任调用方篡改。</param>
/// <param name="Message">说明。</param>
public sealed record NovelRestoreRequest(
    string RequestId,
    string BookId,
    string BranchId,
    NovelReadSet ReadSet,
    NovelWriteScope WriteScope,
    IReadOnlyList<NovelRestoreTarget> Targets,
    NovelEditGrant? EditGrant = null,
    NovelSnapshot? BaseSnapshot = null,
    string? Message = null);
