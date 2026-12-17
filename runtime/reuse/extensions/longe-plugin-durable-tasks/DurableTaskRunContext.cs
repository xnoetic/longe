using System.Text.Json;
using Longe.DurableTasks;
using Longe.Storage;

namespace LongePlugins.DurableTasks;

/// <summary>
/// <see cref="IDurableTaskContext"/> 的运行时实现（#652）。
/// 每次提交都是「重读 → 终态/claim/abort 栅栏判定 → 转移 → CAS」：
/// 已持久化终态不再改变；claim 世代失配一律 <c>task/conflict</c>；
/// AbortRequested 已落盘时拒绝一切阶段写入（结算与取消的竞争以 CAS 顺序裁决）。
/// </summary>
internal sealed class DurableTaskRunContext : IDurableTaskContext
{
    private const int MaxCasRetries = 4;

    private readonly DurableTaskStore _store;
    private readonly TimeProvider _clock;
    private readonly DurableTaskPluginOptions _options;
    private readonly CancellationTokenSource _abortSignal;

    public DurableTaskRunContext(
        DurableTaskScheduler scheduler,
        DurableTaskStore store,
        DurableTaskPluginOptions options,
        string taskId,
        long generation,
        CancellationTokenSource abortSignal,
        TimeProvider? clock = null)
    {
        _store = store;
        _clock = clock ?? TimeProvider.System;
        _options = options;
        _abortSignal = abortSignal;
        TaskId = taskId;
        Generation = generation;
    }

    /// <inheritdoc />
    public string TaskId { get; }

    /// <inheritdoc />
    public long Generation { get; }

    /// <inheritdoc />
    public CancellationToken CancellationToken => _abortSignal.Token;

    /// <inheritdoc />
    public async ValueTask CommitAsync(DurableTaskStepResult next, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        for (var attempt = 0; ; attempt++)
        {
            var typed = await _store.ReadAsync(TaskId, cancellation).ConfigureAwait(false);
            if (typed is null)
            {
                throw new DurableTaskConflictException(
                    $"durable task '{TaskId}' no longer exists on the medium");
            }

            var record = typed.Value;
            if (record.State == DurableTaskStateKind.Terminal)
            {
                throw new DurableTaskConflictException(
                    $"durable task '{TaskId}' is already terminal; late writes are rejected");
            }

            if (record.Claim is null || record.Claim.Generation != Generation)
            {
                throw new DurableTaskConflictException(
                    $"durable task '{TaskId}' claim generation is no longer {Generation}; " +
                    "writes from a stale generation are fenced");
            }

            if (record.AbortRequested)
            {
                throw new DurableTaskConflictException(
                    $"durable task '{TaskId}' abort landed first; the cancel settlement won the CAS race");
            }

            var now = _clock.GetUtcNow();
            var successor = ApplyStep(record, next, now);
            try
            {
                await _store.CompareAndSwapAsync(successor, typed.Etag, cancellation)
                    .ConfigureAwait(false);
                return;
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                if (attempt == MaxCasRetries - 1)
                {
                    throw new DurableTaskConflictException(
                        $"durable task '{TaskId}' commit lost the CAS race {MaxCasRetries} times",
                        inner: ex);
                }
            }
        }
    }

    /// <inheritdoc />
    public ValueTask SleepUntilAsync(DateTimeOffset utcDateTime, CancellationToken cancellation = default)
        => CommitSleepAsync(utcDateTime, cancellation);

    /// <inheritdoc />
    public async ValueTask<JsonElement> MemoAsync(
        string key,
        JsonElement candidateValue,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        for (var attempt = 0; ; attempt++)
        {
            var typed = await _store.ReadAsync(TaskId, cancellation).ConfigureAwait(false);
            if (typed is null)
            {
                throw new DurableTaskConflictException(
                    $"durable task '{TaskId}' no longer exists on the medium");
            }

            var record = typed.Value;
            if (record.State == DurableTaskStateKind.Terminal
                || record.Claim is null
                || record.Claim.Generation != Generation
                || record.AbortRequested)
            {
                throw new DurableTaskConflictException(
                    $"durable task '{TaskId}' is not under this generation's claim; memo write fenced");
            }

            if (record.Memos is not null && record.Memos.TryGetValue(key, out var existing))
            {
                return existing.Clone();
            }

            var memos = record.Memos is null
                ? new Dictionary<string, JsonElement>()
                : new Dictionary<string, JsonElement>(record.Memos);
            var detached = candidateValue.Clone();
            memos[key] = detached;
            var successor = DurableTaskTransitions.WithMemos(record, memos, _clock.GetUtcNow());
            try
            {
                await _store.CompareAndSwapAsync(successor, typed.Etag, cancellation)
                    .ConfigureAwait(false);
                return detached.Clone();
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                if (attempt == MaxCasRetries - 1)
                {
                    throw new DurableTaskConflictException(
                        $"durable task '{TaskId}' memo write lost the CAS race {MaxCasRetries} times",
                        inner: ex);
                }
            }
        }
    }

    private async ValueTask CommitSleepAsync(DateTimeOffset utcDateTime, CancellationToken cancellation)
    {
        var typed = await _store.ReadAsync(TaskId, cancellation).ConfigureAwait(false);
        if (typed is null)
        {
            throw new DurableTaskConflictException(
                $"durable task '{TaskId}' no longer exists on the medium");
        }

        // 把 wakeAt 合并进当前检查点再进入 waiting{time}。
        var current = typed.Value.Checkpoint;
        JsonElement body;
        if (current.Body is { } existing && existing.ValueKind == JsonValueKind.Object)
        {
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in existing.EnumerateObject())
            {
                map[property.Name] = property.Value.Clone();
            }

            map["wakeAt"] = JsonSerializer.SerializeToElement(utcDateTime.ToString("O"));
            body = JsonSerializer.SerializeToElement(map);
        }
        else
        {
            body = JsonSerializer.SerializeToElement(
                new Dictionary<string, JsonElement>
                {
                    ["wakeAt"] = JsonSerializer.SerializeToElement(utcDateTime.ToString("O")),
                });
        }

        var checkpoint = new DurableTaskCheckpoint(current.Phase, body);
        await CommitAsync(
                new DurableTaskStepResult.Waiting(
                    checkpoint,
                    new DurableTaskWait(DurableTaskWaitOn.Time)),
                cancellation)
            .ConfigureAwait(false);
    }

    private DurableTaskRecord ApplyStep(
        DurableTaskRecord record,
        DurableTaskStepResult next,
        DateTimeOffset now)
        => next switch
        {
            DurableTaskStepResult.Advance advance => ApplyAdvance(record, advance, now),
            DurableTaskStepResult.Waiting waiting => ApplyWaiting(record, waiting, now),
            DurableTaskStepResult.Completing completing => DurableTaskTransitions.EnterCompleting(
                record,
                completing.Outcome,
                completing.Output?.Clone(),
                now,
                _options.OutcomeRetentionDays),
            DurableTaskStepResult.Done done => DurableTaskTransitions.Settle(
                record,
                done.Outcome,
                done.Output?.Clone(),
                now,
                _options.OutcomeRetentionDays),
            _ => throw new ArgumentOutOfRangeException(
                nameof(next),
                next.GetType().Name,
                "unknown step result"),
        };

    private DurableTaskRecord ApplyAdvance(
        DurableTaskRecord record,
        DurableTaskStepResult.Advance advance,
        DateTimeOffset now)
    {
        // 检查点必须构成语义进展（phase 或 canonical body 变化）；
        // 仅更新时间/Revision 不算进展。
        if (DurableTaskTransitions.CheckpointEquals(record.Checkpoint, advance.Checkpoint))
        {
            throw new DurableTaskException(
                DurableTaskErrorCodes.NoProgress,
                $"durable task '{TaskId}' stage returned without semantic checkpoint progress");
        }

        return DurableTaskTransitions.Advance(
            record,
            new DurableTaskCheckpoint(
                advance.Checkpoint.Phase,
                advance.Checkpoint.Body?.Clone()),
            now);
    }

    private DurableTaskRecord ApplyWaiting(
        DurableTaskRecord record,
        DurableTaskStepResult.Waiting waiting,
        DateTimeOffset now)
    {
        // 等待的检查点须携带唤醒依据：time→wakeAt、children→children 清单、signal→任意 body。
        if (waiting.Checkpoint.Body is not { } body || body.ValueKind == JsonValueKind.Undefined)
        {
            throw new DurableTaskException(
                DurableTaskErrorCodes.NoProgress,
                $"durable task '{TaskId}' waiting commit lacks a wake basis in its checkpoint body");
        }

        switch (waiting.Wait.On)
        {
            case DurableTaskWaitOn.Time:
                if (DurableTaskTransitions.DeclaredWakeAt(
                        record with { Checkpoint = waiting.Checkpoint }) is null)
                {
                    throw new DurableTaskException(
                        DurableTaskErrorCodes.NoProgress,
                        $"durable task '{TaskId}' waiting{{time}} checkpoint lacks a 'wakeAt' basis");
                }

                break;
            case DurableTaskWaitOn.Children:
                if (DurableTaskTransitions.DeclaredChildren(
                        record with { Checkpoint = waiting.Checkpoint }) is not { Count: > 0 })
                {
                    throw new DurableTaskException(
                        DurableTaskErrorCodes.NoProgress,
                        $"durable task '{TaskId}' waiting{{children}} checkpoint lacks a 'children' manifest");
                }

                break;
        }

        return DurableTaskTransitions.EnterWaiting(
            record,
            new DurableTaskCheckpoint(
                waiting.Checkpoint.Phase,
                waiting.Checkpoint.Body?.Clone()),
            waiting.Wait,
            now);
    }
}
