using Longe.Novel.Core;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// 真实 core 的 store 装饰器：在第一次“带改动集 fence 记录”的提交**之前**插入一个真实的并发动作
/// （作者收窄授权），用来构造 Apply 的“读授权 → 收窄先提交 → Apply 提交”竞态。
/// 其余成员全部直通真实 store。
/// </summary>
internal sealed class BarrierStore(INovelStore inner) : INovelStore
{
    private int _fired;

    /// <summary>在 fence 提交前要执行的动作（只执行一次）。</summary>
    internal Func<Task>? BeforeFenceCommit { get; set; }

    /// <summary>让下一次写入“申请回执”的 AppendRecordsAsync 在落盘前失败（只触发一次）。</summary>
    internal bool FailNextApplyOutcomeWrite { get; set; }

    /// <summary>让下一次写入“影响账 + claim Done”的原子批次在落盘前失败（只触发一次）。</summary>
    internal bool FailNextAnalysisBatch { get; set; }

    /// <summary>
    /// 在真实 outbox 事件之前注入这么多条合成填充事件（序号整体后移）。
    /// 用来制造“同一事务的文档事件跨页”，验证影响分析读满整条事务。
    /// </summary>
    internal long OutboxVirtualPadding { get; set; }

    /// <summary>影响分析原子批次是否被注入过故障。</summary>
    internal bool AnalysisBatchFailureInjected { get; private set; }

    /// <summary>故障是否已注入过。</summary>
    internal bool OutcomeFailureInjected { get; private set; }

    /// <summary>是否已触发过 barrier。</summary>
    internal bool Fired => Volatile.Read(ref _fired) != 0;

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

    public async ValueTask<NovelCommitResult> CommitAsync(
        NovelCommitRequest request, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
    {
        var isFenceCommit = request.Records?.Any(record =>
            string.Equals(record.RecordKind, NovelReviewRecordKinds.ChangeSet, StringComparison.Ordinal)) == true;
        if (isFenceCommit && BeforeFenceCommit is { } action && Interlocked.Exchange(ref _fired, 1) == 0)
        {
            // 真实 core 上的另一个事务：作者收窄授权先提交（会推进改动集记录修订）。
            await action().ConfigureAwait(false);
        }

        return await inner.CommitAsync(request, scope, actor, cancellation).ConfigureAwait(false);
    }

    public ValueTask<NovelCommitResult> AppendRecordsAsync(
        NovelRecordAppendRequest request, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
    {
        var isAnalysisBatch = request.Records?.Any(record =>
            string.Equals(record.RecordKind, NovelReviewRecordKinds.ChangeSet, StringComparison.Ordinal)) == true
            && request.Records.Any(record =>
                string.Equals(record.RecordKind, NovelReviewRecordKinds.AnalysisClaim, StringComparison.Ordinal));
        if (isAnalysisBatch && FailNextAnalysisBatch)
        {
            FailNextAnalysisBatch = false;
            AnalysisBatchFailureInjected = true;
            throw new IOException("injected analysis batch failure");
        }

        var isApplyOutcome = request.Records?.Any(record =>
            string.Equals(record.RecordKind, NovelReviewRecordKinds.ProposalApply, StringComparison.Ordinal)) == true;
        if (isApplyOutcome && FailNextApplyOutcomeWrite)
        {
            FailNextApplyOutcomeWrite = false;
            OutcomeFailureInjected = true;
            // 真实故障注入：在写盘之前失败（等价于“core 提交成功、回执未落盘”的崩溃窗口）。
            throw new IOException("injected apply-outcome write failure");
        }

        return inner.AppendRecordsAsync(request, scope, actor, cancellation);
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

    public async ValueTask<IReadOnlyList<NovelOutboxEvent>> ReadOutboxAsync(
        NovelOutboxQuery query, NovelScope scope, NovelActor actor, CancellationToken cancellation = default)
    {
        var padding = OutboxVirtualPadding;
        if (padding <= 0)
        {
            return await inner.ReadOutboxAsync(query, scope, actor, cancellation).ConfigureAwait(false);
        }

        // 合成填充事件占住前 padding 个序号，把真实事件推到后面的页；用于验证“事务跨页”
        // 读取必须读完整而不是命中即停（不需要造 500 个真实文档）。
        var max = Math.Max(1, query.Max);
        var page = new List<NovelOutboxEvent>(max);
        for (var sequence = Math.Max(1, query.AfterSequence + 1); sequence <= padding && page.Count < max; sequence++)
        {
            page.Add(new NovelOutboxEvent(
                sequence, query.BookId, query.BranchId, NovelOutboxEventKind.RecordAppended,
                $"synthetic-padding-{sequence}", DateTimeOffset.UnixEpoch));
        }

        if (page.Count < max)
        {
            var after = Math.Max(0, query.AfterSequence - padding);
            var real = await inner.ReadOutboxAsync(
                new NovelOutboxQuery(query.BookId, query.BranchId, after, max - page.Count),
                scope, actor, cancellation).ConfigureAwait(false);
            page.AddRange(real.Select(evt => evt with { Sequence = evt.Sequence + padding }));
        }

        return page;
    }

    public IDisposable Subscribe(
        string bookId, string branchId, NovelScope scope, NovelActor actor,
        Func<NovelStoreEvent, CancellationToken, ValueTask> listener)
        => inner.Subscribe(bookId, branchId, scope, actor, listener);
}
