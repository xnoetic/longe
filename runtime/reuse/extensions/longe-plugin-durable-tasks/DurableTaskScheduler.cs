using System.Text.Json;
using Cordis;
using Longe.DurableTasks;
using Longe.LocalStorage;
using Longe.Storage;

namespace LongePlugins.DurableTasks;

/// <summary>
/// durable task 单主调度器（#652）：一个 home 只有一个 scheduler——
/// <c>{home}/tasks/scheduler.lock</c> 的 owner-only 内核租约裁决主控；未持锁宿主处于
/// 被动模式（仍可经门面读写任务），定期重试持锁并在持有者掉线后接管。
/// 认领世代在接管时以介质上的最大活跃世代 +1 重新播种，使旧世代写入一律被 claim fence 拒绝。
/// </summary>
public sealed class DurableTaskScheduler : IAsyncDisposable
{
    private readonly DurableTaskPluginOptions _options;
    private readonly TimeProvider _clock;
    private readonly DurableTaskAuthority _authority;
    private readonly DurableTaskStore _store;
    private readonly DurableTaskRegistryService _registry;
    private readonly EventService _events;
    private readonly string _leasePath;
    private readonly string _claimant;
    private readonly SemaphoreSlim _flightGate;
    private readonly CancellationTokenSource _stop = new();

    private readonly object _stateGate = new();
    private readonly Dictionary<string, (long Generation, Task Flight)> _flights = new();
    private readonly Dictionary<string, CancellationTokenSource> _abortSignals = new();

    private FileStream? _lease;
    private long _nextGeneration;
    private bool _reconciled;
    private Task? _loop;
    private int _passiveRounds;
    private int _disposed;
    private TaskCompletionSource _drained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal DurableTaskScheduler(
        DurableTaskPluginOptions options,
        DurableTaskAuthority authority,
        DurableTaskStore store,
        DurableTaskRegistryService registry,
        EventService events,
        string leaseDirectory,
        TimeProvider? clock = null)
    {
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _authority = authority;
        _store = store;
        _registry = registry;
        _events = events;
        _leasePath = Path.Combine(leaseDirectory, "scheduler.lock");
        _claimant = options.Claimant ?? $"pid-{Environment.ProcessId}-{Guid.NewGuid():N}";
        _flightGate = new SemaphoreSlim(16);
    }

    /// <summary>主控租约是否被本实例持有。</summary>
    public bool IsPrimary => Volatile.Read(ref _lease) is not null;

    /// <summary>启动后台调度循环（被动→主控自适应）。</summary>
    public void Start() => _loop = Task.Run(RunLoopAsync);

    /// <summary>AbortAsync 戳动 in-flight 阶段的协作取消。</summary>
    internal void SignalAbort(string taskId)
    {
        lock (_stateGate)
        {
            if (_abortSignals.TryGetValue(taskId, out var signal))
            {
                try
                {
                    signal.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private async Task RunLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var delay = _options.PollIntervalMs;
            try
            {
                if (Volatile.Read(ref _lease) is null)
                {
                    TryAcquireLease();
                    delay = Volatile.Read(ref _lease) is null
                        ? _options.LeaseRetryMs
                        : 0;
                }

                if (Volatile.Read(ref _lease) is not null)
                {
                    if (!_reconciled)
                    {
                        // 开机对账不得与本实例的新认领并发，否则会重置仍在执行的 running。
                        await ReconcileAsync(_stop.Token).ConfigureAwait(false);
                        _reconciled = true;
                    }
                    await ScanCycleAsync(_stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception failure)
            {
                EmitDiagnostic("durable-tasks/scan", failure);
            }

            try
            {
                if (delay > 0)
                {
                    await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void TryAcquireLease()
    {
        try
        {
            var lease = OwnerOnlyPath.OpenExclusiveLease(_leasePath);
            Volatile.Write(ref _lease, lease);
            _passiveRounds = 0;
            EmitEvent("durable-tasks/lease-acquired");
        }
        catch (LocalPathSecurityException)
        {
            // 路径不可信不是「别人持锁」——fail closed。
            throw;
        }
        catch (LocalPathLeaseException)
        {
            ReportPassive();
        }
        catch (IOException)
        {
            // 另一 owner 持锁（Windows 独占句柄或 flock 竞争）→ 被动。
            ReportPassive();
        }
    }

    private void ReportPassive()
    {
        if (++_passiveRounds % Math.Max(1, _options.PassiveReportEveryRounds) == 0)
        {
            EmitDiagnostic(
                "durable-tasks/passive",
                new InvalidOperationException(
                    $"scheduler lease '{_leasePath}' held by another owner; staying passive"));
        }
    }

    /// <summary>开机对账：只重置本 authority 的 running→pending；过期时间等待立即就绪。</summary>
    private async Task ReconcileAsync(CancellationToken cancellation)
    {
        long maxGeneration = 0;
        var now = _clock.GetUtcNow();
        foreach (var typed in await _store.ReadAllAsync(cancellation).ConfigureAwait(false))
        {
            if (!AuthorityMatches(typed.Value))
            {
                continue;
            }

            var record = typed.Value;
            if (record.Claim is { } claim && claim.Generation > maxGeneration)
            {
                maxGeneration = claim.Generation;
            }
        }

        Interlocked.Exchange(ref _nextGeneration, maxGeneration);

        foreach (var typed in await _store.ReadAllAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!AuthorityMatches(typed.Value))
            {
                continue;
            }

            var key = typed.RecordKey;
            var record = typed.Value;
            try
            {
                if (record.State == DurableTaskStateKind.Running)
                {
                    // 本宿主接管世代：上一个 lock-holder 的 running 认领已经死亡。
                    await CasAsync(
                        key,
                        DurableTaskTransitions.ReleaseToPending(record, now),
                        typed.Etag,
                        cancellation).ConfigureAwait(false);
                }
                else if (record.State == DurableTaskStateKind.Waiting
                    && record.Wait?.On == DurableTaskWaitOn.Time
                    && DurableTaskTransitions.DeclaredWakeAt(record) is { } wakeAt
                    && wakeAt <= now)
                {
                    await CasAsync(
                        key,
                        DurableTaskTransitions.WakeToPending(record, now),
                        typed.Etag,
                        cancellation).ConfigureAwait(false);
                }
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                // 与并发写者的竞争：下一轮 poll 重新裁决。
            }
        }
    }

    private async Task ScanCycleAsync(CancellationToken cancellation)
    {
        var now = _clock.GetUtcNow();
        // 每条记录仍经权威读取（安全打开 + 完整性校验）；原文未变时复用解码结果，
        // 空闲期省掉 30 天留存窗口内全部任务的 codec 解码。
        var records = await _store.ReadAllAsync(cancellation).ConfigureAwait(false);

        // pinned 集：任何 waiting{children} 声明清单里出现过的 child id 不得被 GC。
        var pinned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var typed in records)
        {
            if (typed.Value.State == DurableTaskStateKind.Waiting
                && typed.Value.Wait?.On == DurableTaskWaitOn.Children
                && DurableTaskTransitions.ReadAbortJoinOutcome(typed.Value) is null
                && DurableTaskTransitions.DeclaredChildren(typed.Value) is { } declared)
            {
                foreach (var id in declared)
                {
                    pinned.Add(id);
                }
            }
        }

        foreach (var typed in records)
        {
            cancellation.ThrowIfCancellationRequested();
            var record = typed.Value;
            try
            {
                await AdjudicateAsync(typed, pinned, now, cancellation)
                    .ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
                // 并发修改：下个周期重新裁决。
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                EmitDiagnostic($"durable-tasks/adjudicate:{record.Id}", failure);
            }
        }

        await SweepTombstonesAsync(now, cancellation).ConfigureAwait(false);
    }

    private async Task AdjudicateAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        HashSet<string> pinned,
        DateTimeOffset now,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        if (record.State == DurableTaskStateKind.Terminal)
        {
            await GarbageCollectAsync(typed, pinned, now, cancellation).ConfigureAwait(false);
            return;
        }

        if (!AuthorityMatches(record))
        {
            return;
        }

        switch (record.State)
        {
            case DurableTaskStateKind.Pending:
                if (record.AbortRequested)
                {
                    await AdjudicateAbortAsync(typed, now, cancellation).ConfigureAwait(false);
                }
                else
                {
                    await TryClaimAsync(typed, cancellation).ConfigureAwait(false);
                }

                break;
            case DurableTaskStateKind.Running:
                await AdjudicateRunningAsync(typed, cancellation).ConfigureAwait(false);
                break;
            case DurableTaskStateKind.Waiting:
                await AdjudicateWaitingAsync(typed, now, cancellation).ConfigureAwait(false);
                break;
            case DurableTaskStateKind.Completing:
                await AdjudicateCompletingAsync(typed, cancellation).ConfigureAwait(false);
                break;
        }
    }

    private async Task TryClaimAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        // 认领前必须先解析出可执行定义——缺代码不判死，持 HoldReason 保持 pending。
        var resolution = ResolveDefinition(record);
        if (resolution.Definition is null && resolution.Migration is null)
        {
            if (record.HoldReason != resolution.HoldReason)
            {
                await CasAsync(
                    record.Id,
                    DurableTaskTransitions.SetHold(record, resolution.HoldReason!, _clock.GetUtcNow()),
                    typed.Etag,
                    cancellation).ConfigureAwait(false);
            }

            return;
        }

        var generation = Interlocked.Increment(ref _nextGeneration);
        var successor = DurableTaskTransitions.Claim(
            record,
            generation,
            _claimant,
            _clock.GetUtcNow());
        await CasAsync(record.Id, successor, typed.Etag, cancellation)
            .ConfigureAwait(false);
        // 认领成功才派生执行 flight；flight 结束自行从 _flights 摘除。
        var flight = RunFlightAsync(record.Id, generation);
        lock (_stateGate)
        {
            _flights[record.Id] = (generation, flight);
            _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private async Task AdjudicateRunningAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        (long Generation, Task Flight) flight;
        lock (_stateGate)
        {
            _flights.TryGetValue(record.Id, out flight);
        }

        if (record.Claim is null || flight.Flight is { IsCompleted: false })
        {
            // 认领缺失（竞态中已被释放）或本实例仍有活跃 flight → 不重置。
            return;
        }

        // running 但本实例没有对应 flight：claim 是孤立残留（本进程仍持锁、不可能有
        // 其他合法 claim）→ 对账重置回 pending，checkpoint/abort 全部保留。
        await CasAsync(
            record.Id,
            DurableTaskTransitions.ReleaseToPending(record, _clock.GetUtcNow()),
            typed.Etag,
            cancellation).ConfigureAwait(false);
    }

    private async Task AdjudicateWaitingAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        DateTimeOffset now,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        if (record.AbortRequested)
        {
            await AdjudicateAbortAsync(typed, now, cancellation).ConfigureAwait(false);
            return;
        }

        // abort-join：等子树终态后按 memo 结算。
        if (DurableTaskTransitions.ReadAbortJoinOutcome(record) is { } joinOutcome)
        {
            var active = await ReadNonBackgroundChildrenAsync(record.Id, cancellation).ConfigureAwait(false);
            await CascadeAbortAsync(active, record.AbortReason, cancellation).ConfigureAwait(false);
            if (!active.Any(child => !IsTerminal(child.Value)))
            {
                await CasAsync(
                    record.Id,
                    DurableTaskTransitions.Settle(
                        record,
                        joinOutcome,
                        null,
                        now,
                        _options.OutcomeRetentionDays),
                    typed.Etag,
                    cancellation).ConfigureAwait(false);
            }

            return;
        }

        switch (record.Wait?.On)
        {
            case DurableTaskWaitOn.Time:
                if (DurableTaskTransitions.DeclaredWakeAt(record) is { } wakeAt && wakeAt <= now)
                {
                    await CasAsync(
                        record.Id,
                        DurableTaskTransitions.WakeToPending(record, now),
                        typed.Etag,
                        cancellation).ConfigureAwait(false);
                }

                break;
            case DurableTaskWaitOn.Children:
                await EvaluateChildrenWaitAsync(typed, now, cancellation).ConfigureAwait(false);
                break;
            case DurableTaskWaitOn.Signal:
            case null:
                break;
        }
    }

    private async Task EvaluateChildrenWaitAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        DateTimeOffset now,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        var declared = DurableTaskTransitions.DeclaredChildren(record);
        if (declared is null)
        {
            // 等待清单缺失/畸形：判异常，不得当做成功。
            await SettleFaultAsync(
                typed,
                "task/children-manifest",
                "waiting{on: children} checkpoint lacks a well-formed 'children' list",
                now,
                cancellation).ConfigureAwait(false);
            return;
        }

        var childrenById = new Dictionary<string, TypedStorageRecord<DurableTaskRecord>>(StringComparer.Ordinal);
        var allSettled = true;
        var failed = false;
        foreach (var childId in declared)
        {
            // 扫描键列表不是事务快照；waiting 发布前已物化的 child 可能不在旧列表中。
            // 权威读取，原文未变时复用解码结果；「物理缺失」仍由介质判定。
            var child = await _store.ReadTaskCachedAsync(childId, cancellation).ConfigureAwait(false);
            if (child is null)
            {
                // 等待中发现子任务记录物理缺失 → 判异常。
                await SettleFaultAsync(
                    typed,
                    "task/child-missing",
                    $"declared child task '{childId}' is physically missing",
                    now,
                    cancellation).ConfigureAwait(false);
                return;
            }

            childrenById[childId] = child;
            if (!IsTerminal(child.Value))
            {
                allSettled = false;
            }
            else if (child.Value.Outcome is { } outcome && outcome != DurableTaskOutcome.Completed)
            {
                failed = true;
            }
        }

        if (record.Wait?.Policy == DurableTaskWaitPolicy.FailFast && failed)
        {
            // failFast：父级收敛（唤醒续跑）+ 级联取消其余活跃非后台子任务。
            var remaining = declared
                .Where(id => childrenById.TryGetValue(id, out var child)
                    && !child.Value.Background
                    && !IsTerminal(child.Value))
                .Select(id => childrenById[id])
                .ToArray();
            await CascadeAbortAsync(remaining, "fail-fast sibling failure", cancellation)
                .ConfigureAwait(false);
            await CasAsync(
                record.Id,
                DurableTaskTransitions.WakeToPending(record, now),
                typed.Etag,
                cancellation).ConfigureAwait(false);
            return;
        }

        if (allSettled)
        {
            await CasAsync(
                record.Id,
                DurableTaskTransitions.WakeToPending(record, now),
                typed.Etag,
                cancellation).ConfigureAwait(false);
        }
    }

    private async Task AdjudicateCompletingAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        if (record.AbortRequested)
        {
            // completing 窗口内的 abort 与 pending/waiting 同判：级联子树后
            // 按需 abort-join，收尾结算 Cancelled——不得静默按原 outcome 落账。
            await AdjudicateAbortAsync(typed, _clock.GetUtcNow(), cancellation).ConfigureAwait(false);
            return;
        }

        var active = await ReadNonBackgroundChildrenAsync(record.Id, cancellation).ConfigureAwait(false);
        if (active.All(child => IsTerminal(child.Value)))
        {
            await CasAsync(
                record.Id,
                DurableTaskTransitions.Settle(
                    record,
                    record.Outcome!.Value,
                    null,
                    _clock.GetUtcNow(),
                    _options.OutcomeRetentionDays),
                typed.Etag,
                cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>pending/waiting 上的 abort 裁决：先级联，再按需 join，最后收尾结算。</summary>
    private async Task AdjudicateAbortAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        DateTimeOffset now,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        var children = await ReadNonBackgroundChildrenAsync(record.Id, cancellation).ConfigureAwait(false);
        var active = children.Where(child => !IsTerminal(child.Value))
            .ToArray();
        await CascadeAbortAsync(active, record.AbortReason, cancellation).ConfigureAwait(false);
        if (active.Length != 0)
        {
            await CasAsync(
                record.Id,
                DurableTaskTransitions.EnterAbortJoin(record, DurableTaskOutcome.Cancelled, now),
                typed.Etag,
                cancellation).ConfigureAwait(false);
            return;
        }

        var lease = _registry.TryBeginStage(record.Kind, record.DefinitionVersion);
        if (lease is null)
        {
            // 缺代码且收到取消指令：无法走收尾 → 孤儿终态。
            await CasAsync(
                record.Id,
                DurableTaskTransitions.Settle(
                    record,
                    DurableTaskOutcome.Orphaned,
                    null,
                    now,
                    _options.OutcomeRetentionDays),
                typed.Etag,
                cancellation).ConfigureAwait(false);
            return;
        }

        var settlement = DurableTaskAbortSettlement.Settled;
        try
        {
            settlement = await RunAbortDefinitionAsync(
                lease.Definition, record, cancellation).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            EmitDiagnostic($"durable-tasks/abort:{record.Id}", failure);
        }
        finally
        {
            lease.Dispose();
        }

        if (settlement.Disposition == DurableTaskAbortDisposition.AwaitingPeer)
        {
            // 定义报告外部对端未确认停止（#1210）：不得结算终态，保留记录可观察，
            // 由后续扫描重试取消收尾——提前终态化会让配额与会话占用永久泄漏。
            if (settlement.Checkpoint is null && IsParkedAbortRetry(record))
            {
                // 已经停在停车态、定义这次也没有任何状态变化：不写 CAS。
                // 否则每个卡住的取消都会每轮扫描 Revision+1 + UpdatedAt 变更（返工 B）。
                return;
            }

            await CasAsync(
                record.Id,
                DurableTaskTransitions.ParkAbortRetry(record, now, settlement.Checkpoint),
                typed.Etag,
                cancellation).ConfigureAwait(false);
            return;
        }

        await CasAsync(
            record.Id,
            DurableTaskTransitions.Settle(
                record,
                DurableTaskOutcome.Cancelled,
                null,
                now,
                _options.OutcomeRetentionDays),
            typed.Etag,
            cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// 调定义侧取消收尾并返回裁决：实现了 <see cref="IDurableTaskAbortSettlement"/> 的定义
    /// 自报裁决（优先）；它抛异常 = 结局未知（审计写失败、配额控制库瞬态……），
    /// 按 <see cref="DurableTaskAbortDisposition.AwaitingPeer"/> 停车重试而**不得**终态化——
    /// 否则「动作失败」就变成「任务终态、配额永久持有」。普通
    /// <see cref="IDurableTaskAbortDefinition"/> 仍按「返回即已收尾」处理（既有语义）。
    /// </summary>
    private async ValueTask<DurableTaskAbortSettlement> RunAbortDefinitionAsync(
        IDurableTaskDefinition definition,
        DurableTaskRecord record,
        CancellationToken cancellation)
    {
        if (definition is IDurableTaskAbortSettlement settlement)
        {
            try
            {
                return await settlement.AbortAsync(
                    record.Checkpoint, record.AbortReason, cancellation).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                // 结局未知——审计写失败、配额控制库瞬态、wire 中断，乃至收尾期间被取消：
                // 一律按 AwaitingPeer 停车重试，**绝不**终态化。提前结算会让
                // 「动作失败」变成「任务终态、配额永久持有」（返工 A/3）。
                // 停机取消不记诊断（那是正常关停），其余失败照实记。
                if (!(failure is OperationCanceledException && cancellation.IsCancellationRequested))
                {
                    EmitDiagnostic($"durable-tasks/abort-settlement:{record.Id}", failure);
                }

                return DurableTaskAbortSettlement.AwaitingPeer();
            }
        }

        if (definition is IDurableTaskAbortDefinition abortDefinition)
        {
            await abortDefinition.AbortAsync(
                record.Checkpoint, record.AbortReason, cancellation).ConfigureAwait(false);
        }

        return DurableTaskAbortSettlement.Settled;
    }

    /// <summary>
    /// 记录是否已经停在「等外部对端确认」的停车态（<see cref="DurableTaskTransitions.ParkAbortRetry"/>
    /// 的形状：waiting{signal} + abort 标记）。停车态上定义若没给出新检查点，就没有任何
    /// 状态变化需要落盘。
    /// </summary>
    private static bool IsParkedAbortRetry(DurableTaskRecord record)
        => record.State == DurableTaskStateKind.Waiting
            && record.AbortRequested
            && record.Wait is { On: DurableTaskWaitOn.Signal };

    private async Task CascadeAbortAsync(
        IReadOnlyList<TypedStorageRecord<DurableTaskRecord>> children,
        string? reason,
        CancellationToken cancellation)
    {
        var now = _clock.GetUtcNow();
        foreach (var child in children)
        {
            if (child.Value.AbortRequested || IsTerminal(child.Value))
            {
                continue;
            }

            try
            {
                await CasAsync(
                    child.Value.Id,
                    DurableTaskTransitions.SetAbort(child.Value, reason, now),
                    child.Etag,
                    cancellation).ConfigureAwait(false);
                // 本实例认领中的子任务也要戳动协作取消，否则等不到它的收尾。
                SignalAbort(child.Value.Id);
            }
            catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
            {
            }
        }
    }

    private async Task GarbageCollectAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        HashSet<string> pinned,
        DateTimeOffset now,
        CancellationToken cancellation)
    {
        if (typed.Value.RetainedUntil is not { } retainedUntil || retainedUntil > now || pinned.Contains(typed.Value.Id))
        {
            return;
        }

        // 删除是无条件的：先从介质复核同一 exact 版本（etag），扫描后被改写或
        // 同键重建时放弃本轮，由下一轮按新记录裁决。
        var fresh = await _store.ReadAsync(typed.Value.Id, cancellation).ConfigureAwait(false);
        if (fresh is null || !string.Equals(fresh.Etag, typed.Etag, StringComparison.Ordinal))
        {
            return;
        }

        var record = fresh.Value;
        if (record.RequestId is not null)
        {
            await _store.CompactToTombstoneAsync(
                record,
                typed.Etag,
                DurableTaskStore.HashInput(record.Input),
                _options.TombstoneDays,
                cancellation).ConfigureAwait(false);
        }
        else
        {
            await _store.DeleteAsync(record.Id, cancellation).ConfigureAwait(false);
        }
    }

    private async Task SweepTombstonesAsync(DateTimeOffset now, CancellationToken cancellation)
    {
        foreach (var tombstone in await _store.ReadAllTombstonesAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            if (tombstone.Value.RetainedUntil > now)
            {
                continue;
            }

            // 删除前从介质复核同一 exact tombstone。
            var fresh = await _store.ReadTombstoneAsync(tombstone.RecordKey, cancellation).ConfigureAwait(false);
            if (fresh is not null
                && string.Equals(fresh.Etag, tombstone.Etag, StringComparison.Ordinal)
                && fresh.Value.RetainedUntil <= now)
            {
                await _store.DeleteTombstoneAsync(tombstone.RecordKey, cancellation).ConfigureAwait(false);
            }
        }
    }

    // ---------- 执行 flight ----------

    private async Task RunFlightAsync(string taskId, long generation)
    {
        await _flightGate.WaitAsync().ConfigureAwait(false);
        var abortSignal = new CancellationTokenSource();
        lock (_stateGate)
        {
            _abortSignals[taskId] = abortSignal;
        }

        try
        {
            var identityRaceRetries = 0;
            while (true)
            {
                var typed = await _store.ReadAsync(taskId).ConfigureAwait(false);
                if (typed is null)
                {
                    return;
                }

                var record = typed.Value;
                if (IsTerminal(record))
                {
                    return;
                }

                if (record.Claim?.Generation != generation)
                {
                    // claim fence：本 flight 不再是记录的认领世代。
                    return;
                }

                if (record.AbortRequested)
                {
                    // 收尾用**停机** token 而不是 abortSignal：abortSignal 只用来打断
                    // 正在跑的阶段（SignalAbort 会先把它取消），若拿它去收尾，任何遵守
                    // token 的结算定义一开始就被打断——对端未确认的记录会被外层当成
                    // 「已收尾」而终态化（返工 A）。
                    await RunAbortSettlementAsync(typed, _stop.Token).ConfigureAwait(false);
                    return;
                }

                var resolution = ResolveDefinition(record);
                DurableTaskRegistryService.StageLease? stageLease = null;
                IDurableTaskDefinition? definition = null;
                if (resolution.Migration is { } migration)
                {
                    // 迁移先以单记录 CAS 固化，然后按新版本继续 dispatch。
                    try
                    {
                        var migrated = await migration.Definition.MigrateAsync(
                                record.Input,
                                record.Checkpoint,
                                record.DefinitionVersion,
                                abortSignal.Token)
                            .ConfigureAwait(false);
                        await CasAsync(
                            record.Id,
                            DurableTaskTransitions.Migrate(
                                record,
                                migrated,
                                migration.Definition.Version,
                                _clock.GetUtcNow()),
                            typed.Etag,
                            CancellationToken.None).ConfigureAwait(false);
                        continue;
                    }
                    catch (Exception failure)
                    {
                        // 迁移失败 → HoldReason=migration-failed，原字节保留。
                        await TryWriteHoldAsync(
                            taskId,
                            record,
                            DurableTaskErrorCodes.MigrationFailed,
                            failure,
                            generation).ConfigureAwait(false);
                        return;
                    }
                }
                else if (resolution.Definition is not null)
                {
                    stageLease = _registry.TryBeginStage(record.Kind, record.DefinitionVersion);
                    if (stageLease is null)
                    {
                        // 定义在解析后被封闭 → 释放回 pending（hold）。
                        await TryWriteHoldAsync(
                            taskId,
                            record,
                            DurableTaskErrorCodes.MissingDefinition,
                            null,
                            generation).ConfigureAwait(false);
                        return;
                    }

                    definition = stageLease.Definition;
                }
                else
                {
                    await TryWriteHoldAsync(
                        taskId,
                        record,
                        resolution.HoldReason ?? DurableTaskErrorCodes.MissingDefinition,
                        null,
                        generation).ConfigureAwait(false);
                    return;
                }

                var context = new DurableTaskRunContext(
                    this,
                    _store,
                    _options,
                    taskId,
                    generation,
                    abortSignal, _clock);
                try
                {
                    var step = await definition!.RunAsync(record, context).ConfigureAwait(false);
                    await context.CommitAsync(step).ConfigureAwait(false);
                }
                catch (DurableTaskConflictException)
                {
                    continue;
                }
                catch (LocalPathSecurityException identityRace)
                    when (identityRace.Failure == LocalPathSecurityFailure.IdentityChanged)
                {
                    // 并发原子发布的 identity 变化：本轮写未线性化，安全重读重决。
                    // 仅限 IdentityChanged——owner/link/权限类安全拒绝仍 fail closed 不吞。
                    if (++identityRaceRetries > 8)
                    {
                        await SettleFaultAsync(
                            taskId,
                            "task/stage-fault",
                            $"storage identity race persisted: {identityRace.Message}",
                            generation).ConfigureAwait(false);
                        return;
                    }

                    await Task.Delay(25).ConfigureAwait(false);
                    continue;
                }
                catch (OperationCanceledException) when (abortSignal.IsCancellationRequested)
                {
                    // 协作取消生效 → 下一轮裁决进入 abort 收尾。
                    continue;
                }
                catch (Exception failure)
                {
                    await SettleFaultAsync(
                        taskId,
                        failure is DurableTaskException durable ? durable.Code : "task/stage-fault",
                        failure.Message,
                        generation).ConfigureAwait(false);
                    return;
                }
                finally
                {
                    stageLease?.Dispose();
                }

                // 阶段已落盘：终态/等待/暂留由下一轮循环重新读取裁决。
            }
        }
        finally
        {
            lock (_stateGate)
            {
                _abortSignals.Remove(taskId);
                if (_flights.TryGetValue(taskId, out var entry) && entry.Generation == generation)
                {
                    _flights.Remove(taskId);
                }

                abortSignal.Dispose();
                if (_flights.Count == 0)
                {
                    _drained.TrySetResult();
                }
            }

            // _flightGate 是并发上限而非许可配额：每个 flight 结束必须归还，
            // 否则累计 16 次认领后新 flight 永久阻塞在 WaitAsync——
            // 记录停在 running 且 _flights 里挂着一个永不完成的 Task，
            // AdjudicateRunningAsync 也永远不会把它重置回 pending。
            _flightGate.Release();
        }
    }

    /// <summary>running+abort 的收尾（runner 侧）：子任务 join 或定义收尾+结算。</summary>
    private async Task RunAbortSettlementAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        CancellationToken cancellation)
    {
        var record = typed.Value;
        var now = _clock.GetUtcNow();
        var children = await ReadNonBackgroundChildrenAsync(record.Id, cancellation).ConfigureAwait(false);

        var active = children.Where(child => !IsTerminal(child.Value)).ToArray();
        await CascadeAbortAsync(active, record.AbortReason, cancellation).ConfigureAwait(false);
        if (active.Length != 0)
        {
            await CasAsync(
                record.Id,
                DurableTaskTransitions.EnterAbortJoin(record, DurableTaskOutcome.Cancelled, now),
                typed.Etag,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var stageLease = _registry.TryBeginStage(record.Kind, record.DefinitionVersion);
        if (stageLease is null)
        {
            await CasAsync(
                record.Id,
                DurableTaskTransitions.Settle(
                    record,
                    DurableTaskOutcome.Orphaned,
                    null,
                    now,
                    _options.OutcomeRetentionDays),
                typed.Etag,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var settlement = DurableTaskAbortSettlement.Settled;
        try
        {
            settlement = await RunAbortDefinitionAsync(
                stageLease.Definition, record, cancellation).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            EmitDiagnostic($"durable-tasks/abort:{record.Id}", failure);
        }
        finally
        {
            stageLease.Dispose();
        }

        if (settlement.Disposition == DurableTaskAbortDisposition.AwaitingPeer)
        {
            // 外部对端未确认停止（#1210）：保留可观察态并等待下轮重试，
            // 配额/会话占用由定义侧保持（不得提前结算终态）。
            await CasAsync(
                record.Id,
                DurableTaskTransitions.ParkAbortRetry(record, now, settlement.Checkpoint),
                typed.Etag,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await CasAsync(
            record.Id,
            DurableTaskTransitions.Settle(
                record,
                DurableTaskOutcome.Cancelled,
                null,
                now,
                _options.OutcomeRetentionDays),
            typed.Etag,
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task SettleFaultAsync(
        TypedStorageRecord<DurableTaskRecord> typed,
        string code,
        string message,
        DateTimeOffset now,
        CancellationToken cancellation)
    {
        var output = JsonSerializer.SerializeToElement(
            new { error = code, message = Truncate(message, 512) });
        await CasAsync(
            typed.Value.Id,
            DurableTaskTransitions.Settle(
                typed.Value,
                DurableTaskOutcome.Faulted,
                output,
                now,
                _options.OutcomeRetentionDays),
            typed.Etag,
            cancellation).ConfigureAwait(false);
    }

    /// <summary>flight 内的失败结算（可能要与 abort 竞争——重读后再裁决）。</summary>
    private async Task SettleFaultAsync(
        string taskId,
        string code,
        string message,
        long generation)
    {
        var typed = await _store.ReadAsync(taskId).ConfigureAwait(false);
        if (typed is null || typed.Value.Claim?.Generation != generation || IsTerminal(typed.Value))
        {
            return;
        }

        if (typed.Value.AbortRequested)
        {
            await RunAbortSettlementAsync(typed, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        try
        {
            await SettleFaultAsync(
                typed,
                code,
                message,
                _clock.GetUtcNow(),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
        {
        }
    }

    private async Task TryWriteHoldAsync(
        string taskId,
        DurableTaskRecord stale,
        string reason,
        Exception? failure,
        long generation)
    {
        var typed = await _store.ReadAsync(taskId).ConfigureAwait(false);
        if (typed is null || typed.Value.Claim?.Generation != generation || IsTerminal(typed.Value))
        {
            return;
        }

        if (failure is not null)
        {
            EmitDiagnostic($"durable-tasks/hold:{taskId}:{reason}", failure);
        }

        try
        {
            await CasAsync(
                taskId,
                DurableTaskTransitions.ReleaseToPending(typed.Value, _clock.GetUtcNow(), reason),
                typed.Etag,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Code == StorageErrorCodes.Conflict)
        {
        }
    }

    // ---------- 版本选择与迁移 ----------

    private (IDurableTaskDefinition? Definition, MigrationCandidate? Migration, string? HoldReason)
        ResolveDefinition(DurableTaskRecord record)
    {
        var versions = _registry.ActiveVersionsOf(record.Kind);
        if (versions.Count == 0)
        {
            return (null, null, DurableTaskErrorCodes.MissingDefinition);
        }

        var exact = versions.FirstOrDefault(definition => definition.Version == record.DefinitionVersion);
        if (exact is not null)
        {
            return (exact, null, null);
        }

        if (record.DefinitionVersion > versions[^1].Version)
        {
            return (null, null, DurableTaskErrorCodes.TooNew);
        }

        var migration = versions
            .Where(definition => definition.Version > record.DefinitionVersion
                && definition is IDurableTaskMigrationDefinition)
            .OrderBy(definition => definition.Version)
            .Select(definition => new MigrationCandidate((IDurableTaskMigrationDefinition)definition))
            .FirstOrDefault();
        return migration is null
            ? (null, null, DurableTaskErrorCodes.MissingDefinition)
            : (null, migration, null);
    }

    private sealed record MigrationCandidate(IDurableTaskMigrationDefinition Definition);

    // ---------- 共享工具 ----------

    internal bool AuthorityMatches(DurableTaskRecord record)
        => string.Equals(record.Authority.Home, _authority.Home, StringComparison.Ordinal)
            && string.Equals(record.Authority.Profile, _authority.Profile, StringComparison.Ordinal)
            && string.Equals(record.Authority.Composition, _authority.Composition, StringComparison.Ordinal)
            && string.Equals(record.Authority.Cwd, _authority.Cwd, StringComparison.Ordinal)
            && string.Equals(record.Authority.IdentityRef, _authority.IdentityRef, StringComparison.Ordinal);

    internal static bool IsTerminal(DurableTaskRecord record)
        => record.State == DurableTaskStateKind.Terminal;

    internal async ValueTask<TypedStorageRecord<DurableTaskRecord>> CasAsync(
        string id,
        DurableTaskRecord successor,
        string expectedEtag,
        CancellationToken cancellation)
        => await _store.CompareAndSwapAsync(successor, expectedEtag, cancellation)
            .ConfigureAwait(false);

    private async Task<IReadOnlyList<TypedStorageRecord<DurableTaskRecord>>> ReadNonBackgroundChildrenAsync(
        string parentId,
        CancellationToken cancellation)
    {
        // 在父记录之后重新枚举，不能用本轮读父记录之前取得的键列表裁决 join。
        // ReadAllAsync 每次重新列键，逐键权威读取。
        var children = new List<TypedStorageRecord<DurableTaskRecord>>();
        foreach (var child in await _store.ReadAllAsync(cancellation).ConfigureAwait(false))
        {
            if (child.Value.ParentId == parentId && !child.Value.Background)
            {
                children.Add(child);
            }
        }
        return children;
    }

    private static string Truncate(string value, int limit)
        => value.Length <= limit ? value : value[..limit];

    private void EmitEvent(string eventName)
    {
        try
        {
            _events.EmitContained(eventName);
        }
        catch
        {
        }
    }

    private void EmitDiagnostic(string label, Exception failure)
    {
        try
        {
            _events.EmitContained(
                "internal/error",
                failure,
                label);
        }
        catch
        {
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        Task flights;
        lock (_stateGate)
        {
            if (_flights.Count == 0)
            {
                _drained.TrySetResult();
            }

            flights = _drained.Task;
        }

        var completed = await Task.WhenAny(
            flights,
            Task.Delay(_options.DrainTimeoutMs)).ConfigureAwait(false);
        if (completed != flights)
        {
            // 排空超时：内核锁句柄保持持有直到进程退出（不 dispose _lease），并上报诊断。
            EmitDiagnostic(
                "durable-tasks/drain-timeout",
                new TimeoutException(
                    $"durable task executions did not drain within {_options.DrainTimeoutMs}ms; " +
                    "the scheduler kernel lease stays held until process exit"));
            return;
        }

        Volatile.Read(ref _lease)?.Dispose();
        _stop.Dispose();
    }
}
