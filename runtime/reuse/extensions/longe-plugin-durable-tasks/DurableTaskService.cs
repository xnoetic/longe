using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.DurableTasks;
using Longe.Storage;

namespace LongePlugins.DurableTasks;

/// <summary>
/// <see cref="IDurableTasks"/> 门面（#652）：创建/取消/查询/等待/终态枚举。
/// requestId 去重走「authority+生产者确定键 + create-only CAS」；
/// 同 requestId 载荷冲突抛 <see cref="DurableTaskConflictException"/>。
/// </summary>
internal sealed class DurableTaskService : IDurableTasks
{
    private const int MaxCreateRetries = 2;
    private static readonly TimeSpan WaitPoll = TimeSpan.FromMilliseconds(120);

    private readonly DurableTaskStore _store;
    private readonly TimeProvider _clock;
    private readonly DurableTaskRegistryService _registry;
    private readonly DurableTaskScheduler _scheduler;
    private readonly DurableTaskAuthority _authority;

    /// <inheritdoc />
    public DurableTaskAuthority CurrentAuthority => _authority;

    /// <inheritdoc />
    public bool IsPrimary => _scheduler.IsPrimary;


    public DurableTaskService(
        DurableTaskStore store,
        DurableTaskRegistryService registry,
        DurableTaskScheduler scheduler,
        DurableTaskAuthority authority,
        TimeProvider? clock = null)
    {
        _store = store;
        _clock = clock ?? TimeProvider.System;
        _registry = registry;
        _scheduler = scheduler;
        _authority = authority;
    }

    /// <inheritdoc />
    public async ValueTask<DurableTaskRecord> CreateAsync(
        DurableTaskCreateOptions options,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Producer);
        var input = options.Input.Clone();

        // 定义必须已登记（取最新活跃版本）。
        var definition = _registry.ActiveVersionsOf(options.Kind).LastOrDefault()
            ?? throw new DurableTaskException(
                DurableTaskErrorCodes.MissingDefinition,
                $"no durable task definition registered for kind '{options.Kind}'");
        var checkpoint = definition.Initial(input.Clone());

        var id = options.TaskId
            ?? (options.RequestId is not null
                ? DurableTaskStore.DeriveRequestKey(_authority, options.Producer, options.RequestId)
                : $"t-{Guid.NewGuid():N}");
        ValidateTaskId(id);

        DurableTaskRecord? parent = null;
        if (options.ParentId is not null)
        {
            var parentTyped = await _store.ReadAsync(options.ParentId, cancellation)
                .ConfigureAwait(false);
            parent = parentTyped?.Value;
            if (parent is null)
            {
                throw new ArgumentException(
                    $"parent durable task '{options.ParentId}' does not exist",
                    nameof(options));
            }

            if (parent.State is DurableTaskStateKind.Completing or DurableTaskStateKind.Terminal)
            {
                throw new DurableTaskConflictException(
                    $"parent durable task '{options.ParentId}' is {parent.State}; new child registration is rejected");
            }
        }

        var now = _clock.GetUtcNow();
        var record = new DurableTaskRecord
        {
            Id = id,
            Kind = options.Kind,
            RecordVersion = 1,
            DefinitionVersion = definition.Version,
            Revision = 1,
            Etag = string.Empty,
            Owner = options.Owner ?? options.ParentId,
            ParentId = options.ParentId,
            Background = options.Background,
            Input = input,
            State = DurableTaskStateKind.Pending,
            Checkpoint = checkpoint,
            Authority = _authority,
            CreatedAt = now,
            UpdatedAt = now,
            RequestId = options.RequestId,
        };

        // requestId 幂等：压缩顺序是「先 tombstone 后删记录」——预检 + 写后复核覆盖整个竞态窗。
        if (options.RequestId is not null)
        {
            var prior = await _store.ReadTombstoneAsync(id, cancellation).ConfigureAwait(false);
            if (prior is not null)
            {
                return ResolveTombstoneView(id, prior, options, input);
            }
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var written = await _store.CreateOnlyAsync(record, cancellation).ConfigureAwait(false);

                // 父状态读与子创建没有 CAS 关联：create 已落盘后立刻复核父——
                // 间隙内父进入 completing/terminal（含被压缩清扫成 missing）即
                // 回收子记录并按冲突拒绝，不留「父已终态但子任务活跃」的孤儿。
                if (options.ParentId is not null)
                {
                    var parentAfter = await _store.ReadAsync(options.ParentId, cancellation)
                        .ConfigureAwait(false);
                    if (parentAfter is null
                        || parentAfter.Value.State is DurableTaskStateKind.Completing
                            or DurableTaskStateKind.Terminal)
                    {
                        try
                        {
                            await _store.DeleteAsync(id, cancellation).ConfigureAwait(false);
                        }
                        catch (StorageException)
                        {
                            // 回收失败留给 GC；登记拒绝语义不变。
                        }

                        throw new DurableTaskConflictException(
                            $"parent durable task '{options.ParentId}' settled during child registration; registration rolled back");
                    }
                }

                if (options.RequestId is not null)
                {
                    var raced = await _store.ReadTombstoneAsync(id, cancellation)
                        .ConfigureAwait(false);
                    if (raced is not null)
                    {
                        // tombstone 先于记录删除写入：读到它即本 requestId 早已结算——
                        // 幂等胜者，回收刚创建的记录并返回既有终态。
                        try
                        {
                            await _store.DeleteAsync(id, cancellation).ConfigureAwait(false);
                        }
                        catch (StorageException)
                        {
                            // 回收失败留给 GC；tombstone 仍是权威幂等视图。
                        }

                        return ResolveTombstoneView(id, raced, options, input);
                    }
                }

                return written.Value with { Etag = written.Etag };
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                var existing = await ResolveExistingAsync(
                    id,
                    options,
                    cancellation).ConfigureAwait(false);
                if (existing is not null)
                {
                    return existing;
                }

                if (attempt >= MaxCreateRetries - 1)
                {
                    throw new DurableTaskConflictException(
                        $"durable task '{id}' conflicts on create after {MaxCreateRetries} attempts");
                }
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask AbortAsync(
        string id,
        string? reason = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        for (var attempt = 0; ; attempt++)
        {
            var typed = await _store.ReadAsync(id, cancellation).ConfigureAwait(false);
            if (typed is null)
            {
                throw new KeyNotFoundException($"durable task '{id}' does not exist");
            }

            var record = typed.Value;
            if (record.State == DurableTaskStateKind.Terminal)
            {
                return; // 已持久化终态不可复活：迟到取消一律丢弃。
            }

            if (record.AbortRequested)
            {
                _scheduler.SignalAbort(id);
                return;
            }

            try
            {
                await _store.CompareAndSwapAsync(
                    DurableTaskTransitions.SetAbort(record, reason, _clock.GetUtcNow()),
                    typed.Etag,
                    cancellation).ConfigureAwait(false);
                _scheduler.SignalAbort(id);
                return;
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                if (attempt >= 3)
                {
                    throw new DurableTaskConflictException(
                        $"durable task '{id}' abort lost the CAS race repeatedly",
                        inner: ex);
                }
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<DurableTaskRecord?> GetAsync(
        string id,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var typed = await _store.ReadAsync(id, cancellation).ConfigureAwait(false);
        return typed is null ? null : Present(typed.Value, typed.Etag);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DurableTaskRecord>> ListAsync(
        DurableTaskFilter filter,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var records = await _store.ReadAllAsync(cancellation).ConfigureAwait(false);
        var list = new List<DurableTaskRecord>(records.Count);
        foreach (var typed in records)
        {
            cancellation.ThrowIfCancellationRequested();
            var record = typed.Value;
            if (!Matches(filter, record))
            {
                continue;
            }

            list.Add(Present(record, typed.Etag));
        }

        return list;
    }

    /// <inheritdoc />
    public async ValueTask<DurableTaskRecord> WaitAsync(
        string id,
        TimeSpan timeout,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            // 先登记变更唤醒再读介质，避免读后、等待前的写入丢失唤醒。
            var changed = _store.ObserveTaskChangeAsync(id);
            // 同 id 的并发等待者只共享在本次之后才开始的一次读取。
            var typed = await _store.ReadForWaitAsync(id, cancellation).ConfigureAwait(false);
            if (typed is null)
            {
                throw new KeyNotFoundException($"durable task '{id}' does not exist");
            }

            if (typed.Value.State == DurableTaskStateKind.Terminal || DateTimeOffset.UtcNow >= deadline)
            {
                return Present(typed.Value, typed.Etag);
            }

            // 跨进程写入没有本地通知：保持原 120ms 权威重读间隔，
            // 本进程写入经变更通知即时唤醒。
            var remaining = deadline - DateTimeOffset.UtcNow;
            var delay = remaining < WaitPoll ? remaining : WaitPoll;
            if (delay > TimeSpan.Zero)
            {
                await Task.WhenAny(changed, Task.Delay(delay, cancellation)).ConfigureAwait(false);
            }

        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DurableTaskOutcomeView>> OutcomesAsync(
        DurableTaskFilter filter,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var views = new List<DurableTaskOutcomeView>();
        foreach (var typed in await _store.ReadAllAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            if (typed.Value.State != DurableTaskStateKind.Terminal
                || typed.Value.Outcome is not { } outcome
                || !Matches(filter, typed.Value))
            {
                continue;
            }

            views.Add(new DurableTaskOutcomeView
            {
                Id = typed.Value.Id,
                Kind = typed.Value.Kind,
                Outcome = outcome,
                CompletedAt = typed.Value.UpdatedAt,
                Output = typed.Value.Output is null ? null : typed.Value.Output.Value.Clone(),
                Revision = typed.Value.Revision,
            });
        }

        foreach (var tombstone in await _store.ReadAllTombstonesAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            if (filter.Kind is not null && tombstone.Value.Kind != filter.Kind)
            {
                continue;
            }

            if (filter.RequestId is not null && tombstone.Value.RequestId != filter.RequestId)
            {
                continue;
            }

            if (filter.State is not null && filter.State != DurableTaskStateKind.Terminal)
            {
                continue;
            }

            views.Add(new DurableTaskOutcomeView
            {
                Id = tombstone.Value.Id,
                Kind = tombstone.Value.Kind,
                Outcome = tombstone.Value.Outcome,
                CompletedAt = tombstone.Value.CompletedAt,
                Revision = 0,
            });
        }

        return views;
    }

    private DurableTaskRecord Present(DurableTaskRecord record, string etag)
        => record with
        {
            Etag = etag,
            HoldReason = record.HoldReason
                ?? (_scheduler.AuthorityMatches(record) ? null : "task/authority-mismatch"),
        };

    private static bool Matches(DurableTaskFilter filter, DurableTaskRecord record)
        => (filter.Kind is null || record.Kind == filter.Kind)
            && (filter.Owner is null || record.Owner == filter.Owner)
            && (filter.ParentId is null || record.ParentId == filter.ParentId)
            && (filter.State is null || record.State == filter.State)
            && (filter.RequestId is null || record.RequestId == filter.RequestId);

    /// <summary>create 冲突后裁决幂等命中：活记录 → 同参返回，异参冲突；tombstone 同理。</summary>
    private async ValueTask<DurableTaskRecord?> ResolveExistingAsync(
        string id,
        DurableTaskCreateOptions options,
        CancellationToken cancellation)
    {
        var inputHash = DurableTaskStore.HashInput(options.Input);
        var typed = await _store.ReadAsync(id, cancellation).ConfigureAwait(false);
        if (typed is not null)
        {
            var existing = typed.Value;
            if (existing.Kind == options.Kind
                && existing.Owner == (options.Owner ?? options.ParentId)
                && DurableTaskStore.HashInput(existing.Input) == inputHash)
            {
                return existing with { Etag = typed.Etag };
            }

            throw new DurableTaskConflictException(
                $"durable task '{id}' already exists with a different kind/owner/input payload",
                new JsonObject { ["existingKind"] = existing.Kind });
        }

        var tombstone = await _store.ReadTombstoneAsync(id, cancellation).ConfigureAwait(false);
        if (tombstone is not null)
        {
            return ResolveTombstoneView(id, tombstone, options, options.Input);
        }

        return null;
    }

    private DurableTaskRecord ResolveTombstoneView(
        string id,
        TypedStorageRecord<DurableTaskTombstone> tombstone,
        DurableTaskCreateOptions options,
        JsonElement input)
    {
        var prior = tombstone.Value;
        var inputHash = DurableTaskStore.HashInput(input);
        if (prior.Kind != options.Kind
            || prior.Owner != (options.Owner ?? options.ParentId)
            || prior.InputHash != inputHash)
        {
            throw new DurableTaskConflictException(
                $"durable task '{id}' requestId tombstone conflicts on kind or input payload",
                new JsonObject { ["existingKind"] = prior.Kind });
        }

        // 留存窗口内返回幂等的终态视图（tombstone 是全记录的压缩态）。
        return new DurableTaskRecord
        {
            Id = prior.Id,
            Kind = prior.Kind,
            RecordVersion = 0,
            DefinitionVersion = 0,
            Revision = 0,
            Etag = $"tombstone:{tombstone.Etag}",
            Input = JsonDocument.Parse("{}").RootElement.Clone(),
            State = DurableTaskStateKind.Terminal,
            Outcome = prior.Outcome,
            Checkpoint = new DurableTaskCheckpoint("tombstone"),
            Authority = _authority,
            CreatedAt = prior.CompletedAt,
            UpdatedAt = prior.CompletedAt,
            RequestId = prior.RequestId,
            RetainedUntil = prior.RetainedUntil,
        };
    }

    private static void ValidateTaskId(string id)
    {
        if (id.Length == 0 || id.Length > 128
            || id.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '_' or '-')))
        {
            throw new ArgumentException(
                $"durable task id '{id}' is malformed (1-128 chars of [A-Za-z0-9._-])",
                nameof(id));
        }
    }
}
