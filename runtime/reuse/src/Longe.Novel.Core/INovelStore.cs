namespace Longe.Novel.Core;

/// <summary>
/// 小说作品唯一权威存储 seam。实现负责：调用作用域隔离（owner/authority 四字段）、
/// 进程内单写者、跨进程内核租约、持久化与进程内通知；失败一律以
/// <see cref="NovelException"/> 抛出。
/// </summary>
/// <remarks>
/// <para>
/// <b>身份与授权边界：</b><see cref="NovelScope"/> 与 <see cref="NovelActor"/> 由可信
/// 宿主侧从宿主事实构造（人类 owner 解析或工具基座经已验证主体解析），绝不接受请求体
/// 自报；Agent/ContactId 不是 owner。每次调用（含读）都按 scope 校验作品归属与 actor
/// 身份，不泄漏其他 owner 的存在性；每次写入还会逐条复核书/分支归属、块 ownership 与
/// 锁定。
/// </para>
/// <para>
/// <b>两类授权分开：</b>业务授权 = <see cref="NovelWriteScope"/> + <see cref="NovelReadSet"/>
/// 与每次提交的 CAS/ownership 校验；宿主执行授权 = 沙箱、工具权限、预算与审批，由宿主在
/// 调用本 seam 之前独立检查。本 seam 不签发任何宿主执行权限，也不因提交成功扩大权限。
/// </para>
/// <para>
/// <b>提交事务：</b>文档新修订、分支 head、requestId 去重回执、附属记录与 outbox/dirty
/// 事件在同一事务发布；正文保存不等待 LLM。同 requestId 同载荷重放返回原回执，不同载荷
/// 返回 <see cref="NovelErrorCodes.RequestConflict"/>。
/// </para>
/// </remarks>
public interface INovelStore
{
    /// <summary>
    /// 创建作品（附初始文档与结构）。同 requestId 同载荷幂等返回同一作品；
    /// 作品直接绑定到调用作用域。
    /// </summary>
    /// <param name="request">创建请求。</param>
    /// <param name="scope">调用方作用域（可信宿主事实构造）。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelBookView> CreateBookAsync(
        NovelCreateBookRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取作品视图；不存在或不属于调用作用域返回 null（不泄漏存在性）。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelBookView?> GetBookAsync(
        string bookId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>列出该作用域内可见的作品摘要。</summary>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<NovelBookSummary>> ListBooksAsync(
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 读取分支快照（精确固定 DocumentRevisions/CanonRevision/IntentRevision）；
    /// 分支缺省取默认分支。
    /// </summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id（null = 默认分支）。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelSnapshot?> GetSnapshotAsync(
        string bookId,
        string? branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取文档：<see cref="NovelDocumentQuery.Revision"/> 为 null 时读 head，否则读不可变历史修订。</summary>
    /// <param name="query">查询。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelDocumentRevision?> GetDocumentAsync(
        NovelDocumentQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取文档修订历史摘要（按修订号倒序；不含块内容）。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="documentId">文档 id。</param>
    /// <param name="limit">最多返回条数。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<NovelRevisionSummary>> GetHistoryAsync(
        string bookId,
        string branchId,
        string documentId,
        NovelScope scope,
        NovelActor actor,
        int limit = 50,
        CancellationToken cancellation = default);

    /// <summary>
    /// 提交事务（文档 + 附属记录 + outbox）。判定顺序固定：作用域 → 请求形状 →
    /// 写范围覆盖 → 读集/期望修订 CAS → ownership/锁定 → 应用。冲突返回
    /// <see cref="NovelCommitResult.Conflict"/>，不写入任何候选内容。
    /// </summary>
    /// <param name="request">提交请求。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelCommitResult> CommitAsync(
        NovelCommitRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>只写附属记录的事务（ChangeSet/ImpactItem/Batch 等；同一 CAS/幂等语义）。</summary>
    /// <param name="request">记录追加请求。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelCommitResult> AppendRecordsAsync(
        NovelRecordAppendRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取附属记录（按 RecordId 字典序分页）。</summary>
    /// <param name="query">查询。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<NovelRecordView>> QueryRecordsAsync(
        NovelRecordQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取单个附属记录。</summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="recordKind">记录类别。</param>
    /// <param name="recordId">记录 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelRecordView?> GetRecordAsync(
        string bookId,
        string branchId,
        string recordKind,
        string recordId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 以快照为基底创建分支（隔离后续稿件/计划）；基底修订必须仍存在。
    /// 跨分支应用必须显式合并且重新验证 scope/read set，本 API 不做隐式搬运。
    /// </summary>
    /// <param name="request">创建请求。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelBranchView> CreateBranchAsync(
        NovelCreateBranchRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 恢复检查点：把历史修订内容作为新修订写回（可追踪，不抹历史）。
    /// </summary>
    /// <param name="request">恢复请求。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<NovelCommitResult> RestoreAsync(
        NovelRestoreRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>读取 outbox（N04/N08 精准失效与账本重放）。</summary>
    /// <param name="query">查询。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="cancellation">取消。</param>
    ValueTask<IReadOnlyList<NovelOutboxEvent>> ReadOutboxAsync(
        NovelOutboxQuery query,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default);

    /// <summary>
    /// 订阅本进程内的提交通知（不带载荷；跨进程提交不推送）。每次投递按当时状态
    /// 复核授权，不通过即自动退订。返回的 <see cref="IDisposable"/> 由订阅方挂到
    /// 自己的 EffectScope 上。
    /// </summary>
    /// <param name="bookId">作品 id。</param>
    /// <param name="branchId">分支 id。</param>
    /// <param name="scope">调用方作用域。</param>
    /// <param name="actor">操作者。</param>
    /// <param name="listener">通知回调；异常被隔离记录，不影响提交。</param>
    IDisposable Subscribe(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        Func<NovelStoreEvent, CancellationToken, ValueTask> listener);
}
