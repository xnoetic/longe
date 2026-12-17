using Longe.Novel.Core;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// INovelStore 透传装饰器（测试用）：在指定读取点插入栅栏，让两个独立服务实例
/// 都先观察到“尚无 in-flight claim”，再真正并发 append——用于验证持久 CAS 而非实例内锁。
/// </summary>
public sealed class InterceptingNovelStore(INovelStore inner) : INovelStore
{
    private readonly INovelStore _inner = inner;

    /// <summary>在读取附属记录前调用（kind, recordId）；用于并发栅栏。</summary>
    public Func<string, string, Task>? BeforeGetRecord { get; init; }

    /// <summary>在追加附属记录前调用（kind, recordId）；返回值 false 表示模拟该次写入失败。</summary>
    public Func<string, string, bool>? BeforeAppendRecord { get; init; }

    /// <summary>
    /// 在提交前调用（request）；返回值 false 表示本次提交在**提交点之前**失败（不写入任何东西）。
    /// </summary>
    public Func<NovelCommitRequest, Task<bool>>? BeforeCommitAsync { get; init; }

    /// <summary>
    /// 在提交**成功返回后**调用（request, result）；在此抛出即模拟“已提交、回包丢失”的崩溃窗口：
    /// 存储侧已落盘，调用方拿不到回执。
    /// </summary>
    public Func<NovelCommitRequest, NovelCommitResult, Task>? AfterCommitAsync { get; init; }

    /// <summary>
    /// 在追加附属记录前异步调用（kind, recordId）；返回值 false 表示模拟该次写入失败。
    /// 需要在这个窗口里跑**真实的异步服务调用**（并发暂停/取消/恢复）时用它，避免 sync-over-async。
    /// </summary>
    public Func<string, string, Task<bool>>? BeforeAppendRecordAsync { get; init; }

    /// <inheritdoc />
    public ValueTask<NovelBookView> CreateBookAsync(
        NovelCreateBookRequest request, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
        => _inner.CreateBookAsync(request, scope, actor, cancellation);

    /// <inheritdoc />
    public ValueTask<NovelBookView?> GetBookAsync(
        string bookId, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => _inner.GetBookAsync(bookId, scope, actor, cancellation);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<NovelBookSummary>> ListBooksAsync(
        NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
        => _inner.ListBooksAsync(scope, actor, cancellation);

    /// <inheritdoc />
    public ValueTask<NovelSnapshot?> GetSnapshotAsync(
        string bookId, string? branchId, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
        => _inner.GetSnapshotAsync(bookId, branchId, scope, actor, cancellation);

    /// <inheritdoc />
    public ValueTask<NovelDocumentRevision?> GetDocumentAsync(
        NovelDocumentQuery query, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
        => _inner.GetDocumentAsync(query, scope, actor, cancellation);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<NovelRevisionSummary>> GetHistoryAsync(
        string bookId, string branchId, string documentId, NovelScope scope, NovelActor actor,
        int limit = 50, CancellationToken cancellation = default)
        => _inner.GetHistoryAsync(bookId, branchId, documentId, scope, actor, limit, cancellation);

    /// <inheritdoc />
    public async ValueTask<NovelCommitResult> CommitAsync(
        NovelCommitRequest request, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
    {
        if (BeforeCommitAsync is { } before && !await before(request).ConfigureAwait(false))
        {
            throw new IOException($"injected commit failure before commit point: {request.RequestId}");
        }

        var result = await _inner.CommitAsync(request, scope, actor, cancellation).ConfigureAwait(false);
        if (AfterCommitAsync is { } after)
        {
            await after(request, result).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// 在追加附属记录前调用（kind, recordId）；返回值非 null 时直接用该结果回应（不写入、也不抛），
    /// 用于验证“回执写被拒绝但没异常”这种真实 store 可能返回的分支。
    /// </summary>
    public Func<string, string, NovelCommitResult?>? DenyAppendRecord { get; init; }

    /// <inheritdoc />
    public async ValueTask<NovelCommitResult> AppendRecordsAsync(
        NovelRecordAppendRequest request, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
    {
        foreach (var record in request.Records)
        {
            if (DenyAppendRecord is { } deny && deny(record.RecordKind, record.RecordId) is { } denied)
            {
                return denied;
            }

            if (BeforeAppendRecord is { } hook && !hook(record.RecordKind, record.RecordId))
            {
                throw new IOException($"injected record write failure: {record.RecordKind}/{record.RecordId}");
            }

            if (BeforeAppendRecordAsync is { } asyncHook
                && !await asyncHook(record.RecordKind, record.RecordId).ConfigureAwait(false))
            {
                throw new IOException($"injected record write failure: {record.RecordKind}/{record.RecordId}");
            }
        }

        return await _inner.AppendRecordsAsync(request, scope, actor, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<NovelRecordView>> QueryRecordsAsync(
        NovelRecordQuery query, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
        => _inner.QueryRecordsAsync(query, scope, actor, cancellation);

    /// <inheritdoc />
    public async ValueTask<NovelRecordView?> GetRecordAsync(
        string bookId, string branchId, string recordKind, string recordId,
        NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
    {
        if (BeforeGetRecord is { } hook)
        {
            await hook(recordKind, recordId).ConfigureAwait(false);
        }

        return await _inner.GetRecordAsync(bookId, branchId, recordKind, recordId, scope, actor, cancellation)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<NovelBranchView> CreateBranchAsync(
        NovelCreateBranchRequest request, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
        => _inner.CreateBranchAsync(request, scope, actor, cancellation);

    /// <inheritdoc />
    public ValueTask<NovelCommitResult> RestoreAsync(
        NovelRestoreRequest request, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
        => _inner.RestoreAsync(request, scope, actor, cancellation);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<NovelOutboxEvent>> ReadOutboxAsync(
        NovelOutboxQuery query, NovelScope scope, NovelActor actor,
        CancellationToken cancellation = default)
        => _inner.ReadOutboxAsync(query, scope, actor, cancellation);

    /// <inheritdoc />
    public IDisposable Subscribe(
        string bookId, string branchId, NovelScope scope, NovelActor actor,
        Func<NovelStoreEvent, CancellationToken, ValueTask> listener)
        => _inner.Subscribe(bookId, branchId, scope, actor, listener);
}
