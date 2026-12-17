using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;

namespace Longe.Novel.Review.Local;

/// <summary>
/// 正式改稿 → ChangeSet 的自动聚合器（#1050 步骤 1）：订阅 core 维护事件，按**一次 core 事务**聚合成
/// 一个 ChangeSet，并把消费水位持久化到 core 附属记录（重启可补未消费事件）。
/// </summary>
/// <remarks>
/// <para>
/// <b>单消费者 + dirty 标记：</b>维护回调只把 (book, branch) 标脏并唤醒消费者，自身不做任何 I/O，
/// 因此正文保存不被阻塞；消费者串行处理脏键，处理期间新到的事件会重新标脏，**下一轮**必然再跑一次
/// （不假设“读最新会覆盖丢失”）。串行化只用实例内信号量，不把权威状态放在 assembly 级 static；
/// 跨实例竞争由 core 的 createOnly/CAS 与 <c>AlreadyExists</c> 收敛保证。
/// </para>
/// <para>
/// <b>分页与事务边界：</b>outbox 按页读取且**循环到短页**；事务的事件在日志里连续，同一事务可能被页边界切开，
/// 因此只消费“后面还有别的线程事务”的**完整分组**，末尾可能不完整的分组留到下一轮（水位不越过它）。
/// </para>
/// <para>
/// <b>不隐式花钱：</b>自动路径只做确定性账（Exact=被改文档/被改块，其余文档记
/// <see cref="ImpactState.Unscanned"/>）；语义扫描必须由显式 <c>AnalyzeImpactAsync</c> 或受预算任务发起。
/// </para>
/// <para>
/// <b>开账范围：</b>修改既有文档（任何 actor，含 Agent/任务改设定与旧稿）都开账；新建文档只有作者提交才开账
/// （新文档没有历史依赖）；派生发布（<c>derivationVersion</c> 非空）不开账。
/// </para>
/// <para>
/// <b>卸载：</b>关闭走同一把准入锁：先拒绝新入队，再取消并等待消费者真正退出（不保留无作用的计数器）。
/// </para>
/// </remarks>
internal sealed class NovelContinuityAggregator : IAsyncDisposable
{
    private const int PageSize = 512;

    private readonly NovelContinuityService _continuity;
    private readonly INovelMaintenanceService _maintenance;
    private readonly INovelStore _store;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>准入锁：回调入队、消费者出队与 Dispose 都在这把锁下判定 closing。</summary>
    private readonly object _admission = new();

    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BranchKey> _branches = new(StringComparer.Ordinal);
    private Task? _consumer;
    private bool _closing;
    private IDisposable? _subscription;

    internal NovelContinuityAggregator(
        NovelContinuityService continuity,
        INovelMaintenanceService maintenance,
        INovelStore store,
        Action<string>? log = null)
    {
        _continuity = continuity;
        _maintenance = maintenance;
        _store = store;
        _log = log;
    }

    /// <summary>订阅维护事件并启动单消费者（启动时会先补课一次）。</summary>
    internal void Start()
    {
        lock (_admission)
        {
            if (_closing || _consumer is not null)
            {
                return;
            }

            _subscription = _maintenance.SubscribeAll((maintenance, token) =>
            {
                _ = token;
                OnMaintenance(maintenance);
                return ValueTask.CompletedTask;
            });
            _consumer = Task.Run(() => ConsumeAsync(_cts.Token), CancellationToken.None);
        }
    }

    /// <summary>维护事件入口：只标脏 + 唤醒，绝不阻塞保存路径。</summary>
    internal void OnMaintenance(NovelMaintenanceEvent maintenance)
    {
        var storeEvent = maintenance.Store;
        if (storeEvent.Event.Kind is not (NovelOutboxEventKind.DocumentCommitted
            or NovelOutboxEventKind.RecordAppended
            or NovelOutboxEventKind.Restored
            or NovelOutboxEventKind.StructureChanged
            or NovelOutboxEventKind.BaselineUpdated))
        {
            return;
        }

        MarkDirty(new BranchKey(
            maintenance.Scope, storeEvent.BookId, storeEvent.BranchId));
    }

    /// <summary>显式请求排空（测试/后台维护用）：标脏并等待当前一轮处理完。</summary>
    internal async Task AggregatePendingAsync(CancellationToken cancellation)
    {
        MarkDirty(null);
        await DrainOnceAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>对指定分支立即排空一次（测试用；与消费者共用同一实例闸门）。</summary>
    internal async Task AggregatePendingAsync(
        NovelScope scope, string bookId, string branchId, CancellationToken cancellation)
    {
        MarkDirty(new BranchKey(scope, bookId, branchId));
        await DrainOnceAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>关闭：拒绝新入队 → 取消 → 等待消费者退出。</summary>
    public async ValueTask DisposeAsync()
    {
        Task? consumer;
        lock (_admission)
        {
            if (_closing)
            {
                return;
            }

            _closing = true;
            _subscription?.Dispose();
            _subscription = null;
            consumer = _consumer;
            _consumer = null;
        }

        _cts.Cancel();
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // 已经有唤醒信号：取消会把它转成 OCE 并让消费者退出。
        }
        catch (ObjectDisposedException)
        {
        }

        if (consumer is not null)
        {
            await consumer.ConfigureAwait(false);
        }

        _wake.Dispose();
        _cts.Dispose();
    }

    private void MarkDirty(BranchKey? key)
    {
        lock (_admission)
        {
            if (_closing)
            {
                return;
            }

            if (key is { } branch)
            {
                _dirty.Add(branch.Id);
                _branches[branch.Id] = branch;
            }

            // 唤醒信号是最多 1 的“有待处理工作”标记，重复释放不排队。
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    private async Task ConsumeAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await DrainOnceAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"continuity aggregate failed: {ex}");
            }
        }
    }

    /// <summary>
    /// 处理当前所有脏键：取出并清空脏集后逐个排空；处理期间新到的事件会重新标脏，
    /// 由下一轮唤醒处理（不清空新增的键）。
    /// </summary>
    private async Task DrainOnceAsync(CancellationToken cancellation)
    {
        List<BranchKey> keys;
        lock (_admission)
        {
            if (_closing)
            {
                return;
            }

            keys = [.. _dirty.Select(id => _branches[id])];
            _dirty.Clear();
        }

        if (keys.Count == 0)
        {
            // 没有具体分支的“补课”请求：扫描本机所有作品。
            await CatchUpAsync(cancellation).ConfigureAwait(false);
            return;
        }

        foreach (var key in keys)
        {
            cancellation.ThrowIfCancellationRequested();
            await AggregateBranchAsync(key, cancellation).ConfigureAwait(false);
        }
    }

    private async Task CatchUpAsync(CancellationToken cancellation)
    {
        string? after = null;
        while (!cancellation.IsCancellationRequested)
        {
            var books = await _maintenance.ScanBooksAsync(200, after, cancellation).ConfigureAwait(false);
            if (books.Count == 0)
            {
                return;
            }

            foreach (var book in books)
            {
                var actor = TaskActor();
                var view = await _store.GetBookAsync(book.BookId, book.Scope, actor, cancellation)
                    .ConfigureAwait(false);
                if (view is null)
                {
                    continue;
                }

                foreach (var branch in view.Branches)
                {
                    await AggregateBranchAsync(
                        new BranchKey(book.Scope, book.BookId, branch.BranchId), cancellation)
                        .ConfigureAwait(false);
                }
            }

            after = books[^1].BookId;
            if (books.Count < 200)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 从持久水位循环读 outbox（直到短页），把**完整**事务分组聚合；末尾可能不完整的分组留到下一轮。
    /// </summary>
    internal async Task AggregateBranchAsync(BranchKey key, CancellationToken cancellation)
    {
        var caller = new NovelCaller(key.Scope, TaskActor());
        var watermarkId = NovelContinuityService.WatermarkRecordId(key.BookId, key.BranchId);
        var watermarkRecord = await _store.GetRecordAsync(
            key.BookId, key.BranchId, NovelReviewRecordKinds.Watermark, watermarkId,
            key.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var lastSequence = 0L;
        if (watermarkRecord is not null)
        {
            var body = ReadWatermark(watermarkRecord.BodyJson, watermarkId);
            lastSequence = body.Sequence;
        }

        var events = new List<NovelOutboxEvent>();
        var cursor = lastSequence;
        while (true)
        {
            var page = await _store.ReadOutboxAsync(
                new NovelOutboxQuery(key.BookId, key.BranchId, AfterSequence: cursor, Max: PageSize),
                key.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            events.AddRange(page);
            cursor = page[^1].Sequence;
            if (page.Count < PageSize)
            {
                break;
            }
        }

        if (events.Count == 0)
        {
            return;
        }

        // 事务在 journal 里是**一行**（事件列表属于同一条记录），所以先累积到短页再分组，
        // 页边界不可能把同一事务切成两半；分组按出现顺序逐个消费。
        foreach (var group in SplitTransactions(events))
        {
            await AggregateTransactionAsync(key, caller, group, cancellation).ConfigureAwait(false);
        }
    }

    private static List<List<NovelOutboxEvent>> SplitTransactions(IReadOnlyList<NovelOutboxEvent> events)
    {
        var groups = new List<List<NovelOutboxEvent>>();
        foreach (var evt in events)
        {
            if (groups.Count == 0
                || !string.Equals(groups[^1][0].TransactionId, evt.TransactionId, StringComparison.Ordinal))
            {
                groups.Add([]);
            }

            groups[^1].Add(evt);
        }

        return groups;
    }

    private async Task AggregateTransactionAsync(
        BranchKey key, NovelCaller caller, IReadOnlyList<NovelOutboxEvent> group, CancellationToken cancellation)
    {
        var changes = group
            .Where(evt => evt.Kind == NovelOutboxEventKind.DocumentCommitted
                && evt.Document is not null
                && ShouldTrack(evt.Document))
            .Select(evt => new NovelChangedDocument(
                evt.Document!.DocumentId,
                evt.Document.PreviousRevision,
                evt.Document.Revision,
                evt.Document.ContentHash,
                evt.Document.ChangedBlockIds))
            .ToList();
        var structureChanged = group.Any(evt =>
            evt.Kind is NovelOutboxEventKind.StructureChanged or NovelOutboxEventKind.BaselineUpdated);
        var sequence = group.Max(evt => evt.Sequence);
        if (changes.Count == 0 && !structureChanged)
        {
            // 纯附属记录事务（含本服务自己写的水位/账项）：不建账、也不写水位——
            // 写水位会产生新的 RecordAppended 事件，进而形成无意义的自我唤醒环。
            return;
        }

        var request = new ImpactAnalysisRequest(
            key.BookId,
            key.BranchId,
            group[0].TransactionId,
            changes,
            "auto:author-commit");
        // 提交者来自 core outbox（事件自带的已验证身份），不是聚合器自己的 Task 身份：
        // “作者再次修改同一来源文档就自动取代旧的未清意图”只能看真实提交者，看聚合器会把所有人都当成 Task。
        var committedBy = group
            .Where(evt => evt.Document?.CommittedBy is { Length: > 0 })
            .Select(evt => evt.Document!.CommittedBy!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // 同一事务里写过改动集记录 ⇒ 这是应用已批准修稿的提交（修稿 fence）：它在执行那份账，
        // 与那份账之间不取代、不冲突。模型工具不接受附属记录参数，这个事实只能来自修稿服务自己的提交。
        var repaired = group
            .Where(evt => evt.Kind == NovelOutboxEventKind.RecordAppended
                && evt.Record is { } record
                && string.Equals(record.RecordKind, NovelReviewRecordKinds.ChangeSet, StringComparison.Ordinal))
            .Select(evt => evt.Record!.RecordId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        await _continuity.AggregateDeterministicAsync(
            $"auto:{group[0].TransactionId}", caller, request, sequence, committedBy, repaired, cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 一个已提交的文档变化是否应该开新账。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>修改已有文档/设定/结构：无论谁改都开账</b>——Agent 或后台任务改动既有正文/设定也会让读它的
    /// 旧稿失效，过滤掉它们会让欠账失真（#1050 步骤 1：订阅正式变更并让失效可追踪）。
    /// </para>
    /// <para>
    /// <b>新建文档：只有作者提交才开账</b>——新文档没有历史依赖，AI 起草的第一版不构成“旧稿未同步”。
    /// </para>
    /// <para>
    /// <b>派生发布排除</b>：<c>derivationVersion</c> 非空的是 core 派生事务（小传/索引产物），不是
    /// 作者或代理对正式稿的改动，不重复开账（来源撤回由 SourcesRetracted/账项重验覆盖）。
    /// </para>
    /// </remarks>
    internal static bool ShouldTrack(NovelDocumentCommittedEvent document)
        => document.DerivationVersion is null
            && (document.PreviousRevision is not null
                || document.CommittedBy.StartsWith("human:", StringComparison.Ordinal));

    private static NovelActor TaskActor() => new(NovelActorKind.Task, "task:novel-review");

    private static NovelContinuityService.WatermarkBody ReadWatermark(string bodyJson, string watermarkId)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<NovelContinuityService.WatermarkBody>(
                bodyJson, BatchJson2.Options)
                ?? throw new NovelException(NovelErrorCodes.Corrupt, $"continuity watermark is empty: {watermarkId}");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new NovelException(NovelErrorCodes.Corrupt, $"continuity watermark is corrupt: {watermarkId}");
        }
    }

    /// <summary>一个待聚合的分支（scope + book + branch）。</summary>
    internal sealed record BranchKey(NovelScope Scope, string BookId, string BranchId)
    {
        public string Id => string.Join(
            '\u001f',
            Scope.OwnerId,
            Scope.AuthorityRef,
            Scope.TenantId ?? "-",
            Scope.WorkspaceId ?? "-",
            BookId,
            BranchId);
    }
}
