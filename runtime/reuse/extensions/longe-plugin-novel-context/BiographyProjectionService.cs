using System.Collections.Concurrent;
using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Context;

namespace LongePlugins.NovelContext;

/// <summary>
/// 派生的生命周期：<see cref="INovelMaintenanceService.SubscribeAll"/> 收提交通知 → 合并 debounce →
/// 建 durable 任务；进度/失败/滞后一律从权威侧（水印 + durable 记录）读取，不另建第二份状态库。
/// </summary>
/// <remarks>
/// <para>
/// <b>不阻塞保存：</b>提交通知只做“安排”，正文保存不等模型；同一文档的连续提交在
/// <see cref="NovelContextOptions.DebounceMilliseconds"/> 内合并成一次派生。
/// </para>
/// <para>
/// <b>不可用就是不可用：</b>未配置提取器时 <see cref="RequestAsync"/> 明确返回
/// <see cref="NovelErrorCodes.Unavailable"/> 且不创建 durable 任务（不留“假装同步”的状态），
/// 编辑照常继续；重挂插件后同一输入指纹可以再次接受。
/// </para>
/// <para>
/// <b>卸载可 drain：</b>关闭后拒绝新请求，取消 debounce 计时并等待已排队的调度任务退出。
/// </para>
/// </remarks>
internal sealed class BiographyProjectionService : IBiographyProjectionService, IAsyncDisposable
{
    private readonly INovelStore _store;
    private readonly IStoryArchiveService _archive;
    private readonly IBiographyExtractor _extractor;
    private readonly IDurableTasks _tasks;
    private readonly Func<NovelContextOptions> _options;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounces = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _pending = [];
    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _active;
    private bool _closing;

    internal BiographyProjectionService(
        INovelStore store,
        IStoryArchiveService archive,
        IBiographyExtractor extractor,
        IDurableTasks tasks,
        Func<NovelContextOptions> options,
        Action<string>? log = null)
    {
        _store = store;
        _archive = archive;
        _extractor = extractor;
        _tasks = tasks;
        _options = options;
        _log = log;
    }

    /// <summary>关闭状态（测试与诊断用）。</summary>
    internal bool IsClosing => _closing;

    /// <inheritdoc />
    public async ValueTask<NovelProjectionStatus> GetStatusAsync(
        string bookId,
        string branchId,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ThrowIfClosed();
        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, scope, actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品或分支不存在");
        var watermarks = await _archive.GetWatermarksAsync(bookId, branchId, scope, actor, cancellation).ConfigureAwait(false);
        var records = await _tasks.ListAsync(
                new DurableTaskFilter { Kind = NovelProjectionDefinition.KindName, Owner = scope.OwnerId },
                cancellation)
            .ConfigureAwait(false);

        var jobs = new Dictionary<string, TaskView>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            NovelProjectionInput? input;
            try
            {
                input = record.Input.Deserialize<NovelProjectionInput>();
            }
            catch (JsonException)
            {
                continue;
            }

            if (input is null
                || !string.Equals(input.BookId, bookId, StringComparison.Ordinal)
                || !string.Equals(input.BranchId, branchId, StringComparison.Ordinal))
            {
                continue;
            }

            jobs[input.DocumentId] = new TaskView(record, input);
        }

        var available = _extractor.IsAvailable;
        var documents = new List<NovelProjectionDocumentState>();
        var aggregate = NovelProjectionState.Idle;
        foreach (var pair in snapshot.DocumentRevisions.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var document = await _store.GetDocumentAsync(
                    new NovelDocumentQuery(bookId, branchId, pair.Key, pair.Value), scope, actor, cancellation)
                .ConfigureAwait(false);
            if (document is null || document.Kind != NovelDocumentKind.Manuscript)
            {
                continue;
            }

            var watermark = watermarks
                .Where(w => string.Equals(w.DocumentId, pair.Key, StringComparison.Ordinal))
                .OrderByDescending(w => w.CompletedRevision ?? 0)
                .FirstOrDefault();
            jobs.TryGetValue(pair.Key, out var job);
            var (state, error, requestId) = Classify(pair.Value, watermark, job, available);
            documents.Add(new NovelProjectionDocumentState(
                pair.Key,
                watermark?.RequestedRevision ?? pair.Value,
                watermark?.CompletedRevision,
                state,
                error,
                requestId,
                job is null ? DateTimeOffset.MinValue : job.Record.UpdatedAt));
            aggregate = Worsen(aggregate, state);
        }

        return new NovelProjectionStatus(
            bookId,
            branchId,
            aggregate,
            documents,
            watermarks,
            available,
            available ? null : "未配置提取模型（provider/model），派生保持不可用");
    }

    /// <inheritdoc />
    public async ValueTask<NovelProjectionTriggerResult> RequestAsync(
        NovelProjectionRequest request,
        NovelScope scope,
        NovelActor actor,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfClosed();
        using var admission = EnterCall();
        if (!_extractor.IsAvailable)
        {
            // 不建 durable 任务、不写任何状态：编辑继续，UI 显示不可用。
            return new NovelProjectionTriggerResult(
                false,
                NovelProjectionState.Unavailable,
                null,
                new NovelFailure(NovelErrorCodes.Unavailable, "未配置提取模型（provider/model），派生保持不可用"));
        }

        var snapshot = await _store.GetSnapshotAsync(request.BookId, request.BranchId, scope, actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "作品或分支不存在");

        var targets = request.DocumentIds is { Count: > 0 }
            ? request.DocumentIds
            : snapshot.DocumentRevisions.Keys.OrderBy(id => id, StringComparer.Ordinal).ToList();

        var version = _extractor.ExtractorVersion;
        var accepted = 0;
        string? jobId = null;
        NovelFailure? failure = null;
        NovelProjectionState state = NovelProjectionState.Queued;
        foreach (var documentId in targets)
        {
            if (!snapshot.DocumentRevisions.TryGetValue(documentId, out var revision))
            {
                failure ??= new NovelFailure(NovelErrorCodes.NotFound, $"文档不在分支快照内：{documentId}");
                continue;
            }

            var document = await _store.GetDocumentAsync(
                    new NovelDocumentQuery(request.BookId, request.BranchId, documentId, revision),
                    scope,
                    actor,
                    cancellation)
                .ConfigureAwait(false);
            if (document is null || document.Kind != NovelDocumentKind.Manuscript)
            {
                if (request.DocumentIds is { Count: > 0 })
                {
                    // 调用方显式点名了非正文文档：明确报错。
                    failure ??= new NovelFailure(
                        NovelErrorCodes.InvalidRequest, $"只有正文（Manuscript）文档可以派生：{documentId}");
                }

                // 默认“全书派生”时静默跳过设定/大纲等非正文文档（它们不是派生输入）。
                continue;
            }

            var fingerprint = ContextHash.Sequence(
                version,
                request.BookId,
                request.BranchId,
                documentId,
                revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                document.ContentHash);
            var input = new NovelProjectionInput(
                scope,
                request.BookId,
                request.BranchId,
                documentId,
                revision,
                document.ContentHash,
                fingerprint,
                version,
                NovelProjectionDefinition.TargetDocumentIdFor(documentId));
            var record = await _tasks.CreateAsync(
                    new DurableTaskCreateOptions
                    {
                        Kind = NovelProjectionDefinition.KindName,
                        Input = JsonSerializer.SerializeToElement(input),
                        // 输入指纹即幂等键：同一输入不重复提取（Force 也不会绕过它）。
                        RequestId = "novel-projection:" + fingerprint,
                        Producer = "novel-context",
                        Owner = scope.OwnerId,
                        Background = true,
                    },
                    cancellation)
                .ConfigureAwait(false);
            accepted++;
            jobId ??= record.Id;
            state = record.State switch
            {
                DurableTaskStateKind.Running => NovelProjectionState.Running,
                DurableTaskStateKind.Terminal => NovelProjectionState.Idle,
                DurableTaskStateKind.Waiting => NovelProjectionState.Queued,
                _ => NovelProjectionState.Queued,
            };
        }

        return new NovelProjectionTriggerResult(accepted > 0, state, jobId, failure);
    }

    /// <summary>提交通知入口：只做合并调度，正文保存不等待模型。</summary>
    internal void OnDocumentCommitted(NovelMaintenanceEvent maintenance)
    {
        if (_closing)
        {
            return;
        }

        var storeEvent = maintenance.Store;
        if (storeEvent.Event.Kind != NovelOutboxEventKind.DocumentCommitted
            || storeEvent.Event.Document is not { } document)
        {
            return;
        }

        // 自己的派生产物（DerivationVersion 非空）与派生文档（bio-*）都不再触发提取，
        // 否则“派生写文档 → 又收到 DocumentCommitted → 再派生”会无限自激。
        if (document.DerivationVersion is not null)
        {
            return;
        }

        if (document.DocumentId.StartsWith("bio-", StringComparison.Ordinal))
        {
            return;
        }

        var key = string.Join(
            '\u001f',
            storeEvent.Scope.OwnerId,
            storeEvent.Scope.AuthorityRef,
            storeEvent.BookId,
            storeEvent.BranchId,
            document.DocumentId);
        var debounce = _options().DebounceMilliseconds;
        var cts = new CancellationTokenSource();
        if (_debounces.TryRemove(key, out var previous))
        {
            CancelQuietly(previous);
        }

        _debounces[key] = cts;
        Track(Task.Run(
            async () =>
            {
                try
                {
                    if (debounce > 0)
                    {
                        await Task.Delay(debounce, cts.Token).ConfigureAwait(false);
                    }

                    cts.Token.ThrowIfCancellationRequested();
                    await RequestAsync(
                            new NovelProjectionRequest(
                                storeEvent.BookId,
                                storeEvent.BranchId,
                                "auto:" + ContextHash.Sequence(key, document.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                                [document.DocumentId]),
                            storeEvent.Scope,
                            new NovelActor(NovelActorKind.Task, "task:novel-projection"),
                            cts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 合并窗口内的新提交或卸载：正常退出。
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"novel projection schedule failed: {ex}");
                }
                finally
                {
                    _debounces.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
                    cts.Dispose();
                }
            },
            CancellationToken.None));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        foreach (var pair in _debounces.ToArray())
        {
            if (_debounces.TryRemove(pair.Key, out var cts))
            {
                CancelQuietly(cts);
            }
        }

        if (Volatile.Read(ref _active) != 0)
        {
            await _drained.Task.ConfigureAwait(false);
        }

        Task[] pending;
        lock (_gate)
        {
            pending = [.. _pending];
        }

        if (pending.Length > 0)
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private (NovelProjectionState State, string? Error, string? RequestId) Classify(
        long currentRevision,
        NovelDerivationWatermark? watermark,
        TaskView? job,
        bool available)
    {
        if (!available)
        {
            return (NovelProjectionState.Unavailable, "未配置提取模型（provider/model）", job?.Record.Id);
        }

        if (job is { Record.State: DurableTaskStateKind.Terminal })
        {
            NovelProjectionOutcome? outcome;
            try
            {
                outcome = job.Record.Output?.Deserialize<NovelProjectionOutcome>();
            }
            catch (JsonException)
            {
                // 结算输出损坏：按失败呈现，不把损坏当成成功。
                outcome = null;
            }

            if (outcome is not null)
            {
                return outcome.Outcome switch
                {
                    "published" => job.Input.Revision == currentRevision
                        ? (NovelProjectionState.Idle, null, job.Record.Id)
                        : (NovelProjectionState.Stale, "结果基于旧修订", job.Record.Id),
                    "superseded" => (NovelProjectionState.Stale, outcome.Message ?? "输入已变化", job.Record.Id),
                    "empty" => (NovelProjectionState.Idle, null, job.Record.Id),
                    "outcome-unknown" => (
                        NovelProjectionState.OutcomeUnknown,
                        "调用结果未知（可能已计费），禁止自动重调"
                            + (outcome.Message is { Length: > 0 } detail ? $"：{detail}" : string.Empty),
                        job.Record.Id),
                    "unavailable" => (NovelProjectionState.Unavailable, outcome.Message ?? "提取器不可用", job.Record.Id),
                    _ => (NovelProjectionState.Failed, outcome.Message ?? outcome.Code, job.Record.Id),
                };
            }

            return job.Record.Outcome == DurableTaskOutcome.Completed
                ? (NovelProjectionState.Idle, null, job.Record.Id)
                : (NovelProjectionState.Failed, "派生任务失败", job.Record.Id);
        }

        if (job is { Record.State: DurableTaskStateKind.Running })
        {
            return (NovelProjectionState.Running, null, job.Record.Id);
        }

        if (job is not null)
        {
            return job.Input.Revision != currentRevision
                ? (NovelProjectionState.Stale, "排队中的作业基于旧修订", job.Record.Id)
                : (NovelProjectionState.Queued, null, job.Record.Id);
        }

        if (currentRevision <= 0)
        {
            return (NovelProjectionState.Idle, null, null);
        }

        if (watermark?.CompletedRevision is { } completed && completed >= currentRevision)
        {
            return (NovelProjectionState.Idle, null, null);
        }

        return watermark is null
            ? (NovelProjectionState.Idle, null, null)
            : (NovelProjectionState.Lagging, null, null);
    }

    private static NovelProjectionState Worsen(NovelProjectionState current, NovelProjectionState candidate)
        => Rank(candidate) > Rank(current) ? candidate : current;

    private static int Rank(NovelProjectionState state) => state switch
    {
        NovelProjectionState.Failed => 7,
        NovelProjectionState.OutcomeUnknown => 6,
        NovelProjectionState.Stale => 5,
        NovelProjectionState.Unavailable => 4,
        NovelProjectionState.Lagging => 3,
        NovelProjectionState.Running => 2,
        NovelProjectionState.Queued => 1,
        _ => 0,
    };

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private IDisposable EnterCall()
    {
        Interlocked.Increment(ref _active);
        if (_closing)
        {
            if (Interlocked.Decrement(ref _active) == 0)
            {
                _drained.TrySetResult();
            }

            throw new ObjectDisposedException(nameof(BiographyProjectionService));
        }

        return new CallHandle(this);
    }

    private void ExitCall()
    {
        if (Interlocked.Decrement(ref _active) == 0 && _closing)
        {
            _drained.TrySetResult();
        }
    }

    private void Track(Task task)
    {
        lock (_gate)
        {
            _pending.Add(task);
        }

        _ = task.ContinueWith(
            completed =>
            {
                lock (_gate)
                {
                    _pending.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ThrowIfClosed()
    {
        if (_closing)
        {
            throw new ObjectDisposedException(nameof(BiographyProjectionService));
        }
    }

    private sealed class CallHandle(BiographyProjectionService owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ExitCall();
            }
        }
    }

    private sealed record TaskView(DurableTaskRecord Record, NovelProjectionInput Input);
}
