namespace Longe.Novel.Core;

/// <summary>
/// 故事档案唯一权威 seam（N03）：实体、带来源断言、关系与派生发布的唯一正式存储。
/// </summary>
/// <remarks>
/// <para>
/// 作者正式设定文档是权威；AI 起草/扩充与正文派生走 <see cref="PublishDerivedAsync"/>
/// 的唯一事务 API。context 只计算 patch，不直接写正式文档，也不维护第二份权威库。
/// 所有写操作都必须显式携带 BookId/BranchId（或由 <see cref="NovelSnapshot"/> 钉住），
/// 不接受全库扫描猜归属；实体/断言的写与决策都必须携带期望修订，晚到的旧写返回冲突
/// 而不是覆盖新状态。
/// </para>
/// <para>
/// 派生只能产生 evidence/provisional，不按模型置信数确认 canon；<c>Confirmed</c> 只由
/// 作者决策产生且不改变断言语义类别（belief 不会因此变成 objective）。梦境、传闻、
/// 推测与未来计划保持各自类别。来源失效的断言显式返回 unresolved 或撤回，绝不悄悄
/// 改指新段落。
/// </para>
/// </remarks>
public interface IStoryArchiveService
{
    /// <summary>读取实体列表（该作品/分支；分支隔离）。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<StoryEntity>> ListEntitiesAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取单个实体；不存在或不属于作用域返回 null。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="entityId">实体 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<StoryEntity?> GetEntityAsync(
        string bookId,
        string branchId,
        string entityId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 作者/规划侧 upsert 实体（改名不改 id；不自动合并同名）。
    /// <paramref name="expectedRevision"/> 是 CAS：null 仅当实体不存在时创建，已存在即冲突；
    /// 更新必须传实体当前 <see cref="StoryEntity.Revision"/>。
    /// 普通正文派生实体走 <see cref="PublishDerivedAsync"/>。
    /// </summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="entity">实体（EntityId 稳定）。</param>
    /// <param name="expectedRevision">期望当前修订；null = 仅创建。</param>
    /// <param name="requestId">幂等键。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<StoryEntity> UpsertEntityAsync(
        string bookId,
        string branchId,
        StoryEntity entity,
        long? expectedRevision,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>按固定快照 + 三轴过滤查询断言（故事时点 / 读者边界 / 角色知情），保留双方证据与适用条件。</summary>
    /// <param name="query">查询（含固定快照）。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<StoryClaimQueryResult> QueryClaimsAsync(
        StoryClaimQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 作者决策断言（confirm/contest/retract/restore）；Agent 不能替作者确认派生断言。
    /// <paramref name="expectedRevision"/> 必须等于断言当前修订，晚到旧决策返回冲突。
    /// </summary>
    /// <param name="decision">决策。</param>
    /// <param name="expectedRevision">期望断言修订。</param>
    /// <param name="requestId">幂等键。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<StoryClaim> DecideClaimAsync(
        StoryClaimDecision decision,
        long expectedRevision,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取关系列表。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="entityId">可选：只返回与该实体相关的关系。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<StoryRelationship>> ListRelationshipsAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        string? entityId = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// upsert 关系（有方向；甲信任乙不推出乙信任甲）。CAS 语义同实体：
    /// null = 仅创建，更新必须传当前 <see cref="StoryRelationship.Revision"/>。
    /// </summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="relationship">关系。</param>
    /// <param name="expectedRevision">期望当前修订；null = 仅创建。</param>
    /// <param name="requestId">幂等键。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<StoryRelationship> UpsertRelationshipAsync(
        string bookId,
        string branchId,
        StoryRelationship relationship,
        long? expectedRevision,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 派生发布（N04 唯一事务 API）：AI 区文档写入 + 实体/断言/关系 + 来源撤回
    /// 与水位在同一事务校验并发布；快照/输入修订/块版本/ownership 全部匹配才写，
    /// 否则保留候选并重排。派生文档写入强制 CAS（<see cref="NovelDerivedDocumentEdit.ExpectedRevision"/>），
    /// 派生断言只能 provisional；作者块与锁块拒绝。
    /// </summary>
    /// <param name="patch">派生事务包（含固定快照）。</param>
    /// <param name="requestId">幂等键（同 requestId 同输入指纹返回原结果）。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者（Agent 派生路径）。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelCommitResult> PublishDerivedAsync(
        NovelDerivedPatch patch,
        string requestId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取派生水位（requested/completed，按文档）。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<NovelDerivationWatermark>> GetWatermarksAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);
}
