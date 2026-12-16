using Longe.Novel.Core;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// 真实 core 的 store 装饰器：在**第一次**命中谓词的 <c>AppendRecordsAsync</c> 落盘之前，
/// 插入一个真实的并发动作（只触发一次，先清除再执行，动作内部请改用未包装的 store），
/// 用来确定性构造“调用方读到账项 → 别人先提交 → 调用方写入”的竞态（#1050）。
/// 其余成员全部直通。
/// </summary>
internal sealed class ItemRaceStore(INovelStore inner) : INovelStore
{
    private Func<NovelRecordAppendRequest, bool>? _predicate;
    private Func<Task>? _action;

    /// <summary>已触发过注入动作。</summary>
    internal bool Fired { get; private set; }

    /// <summary>
    /// 装入一次性注入：下一次满足 <paramref name="when"/> 的记录追加请求落盘前先执行
    /// <paramref name="action"/>。
    /// </summary>
    internal void InjectBefore(Func<NovelRecordAppendRequest, bool> when, Func<Task> action)
    {
        _predicate = when;
        _action = action;
        Fired = false;
    }

    public ValueTask<NovelBookView> CreateBookAsync(
        NovelCreateBookRequest request, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.CreateBookAsync(request, scope, actor, cancellation);

    public ValueTask<NovelBookView?> GetBookAsync(
        string bookId, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.GetBookAsync(bookId, scope, actor, cancellation);

    public ValueTask<IReadOnlyList<NovelBookSummary>> ListBooksAsync(
        NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.ListBooksAsync(scope, actor, cancellation);

    public ValueTask<NovelSnapshot?> GetSnapshotAsync(
        string bookId, string? branchId, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.GetSnapshotAsync(bookId, branchId, scope, actor, cancellation);

    public ValueTask<NovelDocumentRevision?> GetDocumentAsync(
        NovelDocumentQuery query, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.GetDocumentAsync(query, scope, actor, cancellation);

    public ValueTask<IReadOnlyList<NovelRevisionSummary>> GetHistoryAsync(
        string bookId, string branchId, string documentId, NovelScope scope, NovelActor actor,
        int limit = 50, CancellationToken cancellation = default)
        => inner.GetHistoryAsync(bookId, branchId, documentId, scope, actor, limit, cancellation);

    public ValueTask<NovelCommitResult> CommitAsync(
        NovelCommitRequest request, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.CommitAsync(request, scope, actor, cancellation);

    public async ValueTask<NovelCommitResult> AppendRecordsAsync(
        NovelRecordAppendRequest request, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
    {
        if (_predicate is { } when && _action is { } action && when(request))
        {
            _predicate = null;
            _action = null;
            Fired = true;
            await action().ConfigureAwait(false);
        }

        return await inner.AppendRecordsAsync(request, scope, actor, cancellation).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<NovelRecordView>> QueryRecordsAsync(
        NovelRecordQuery query, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.QueryRecordsAsync(query, scope, actor, cancellation);

    public ValueTask<NovelRecordView?> GetRecordAsync(
        string bookId, string branchId, string recordKind, string recordId,
        NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.GetRecordAsync(bookId, branchId, recordKind, recordId, scope, actor, cancellation);

    public ValueTask<NovelBranchView> CreateBranchAsync(
        NovelCreateBranchRequest request, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.CreateBranchAsync(request, scope, actor, cancellation);

    public ValueTask<NovelCommitResult> RestoreAsync(
        NovelRestoreRequest request, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.RestoreAsync(request, scope, actor, cancellation);

    public ValueTask<IReadOnlyList<NovelOutboxEvent>> ReadOutboxAsync(
        NovelOutboxQuery query, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => inner.ReadOutboxAsync(query, scope, actor, cancellation);

    public IDisposable Subscribe(
        string bookId, string branchId, NovelScope scope, NovelActor actor,
        Func<NovelStoreEvent, CancellationToken, ValueTask> listener)
        => inner.Subscribe(bookId, branchId, scope, actor, listener);
}
