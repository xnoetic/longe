using System.Collections;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Cordis.Loader;

/// <summary>
/// Owns one mounted composition and replaces it serially. Unchanged rows keep
/// their handles; a failed replacement cleans candidate rows and recreates the
/// last successfully mounted rows from the rendered snapshot.
/// <para>
/// The composition owns the handles it exposes. Callers inspect them but dispose
/// the <see cref="MountedComposition"/> rather than disposing individual handles.
/// </para>
/// </summary>
public sealed class MountedComposition : IReadOnlyList<PluginHandle>, IAsyncDisposable
{
    private readonly Context _context;
    private readonly Guid _compositionId = Guid.NewGuid();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _disposalGate = new();
    private readonly object _terminalGate = new();
    private readonly List<PluginHandle> _failedCleanupHandles = [];
    private RuntimeState _state;
    private IReadOnlyDictionary<string, Exception> _mountFailures = ReadOnlyDictionary<string, Exception>.Empty;

    /// <summary>初次挂载未能创建 fiber 的行级失败，仅供启动审计使用。</summary>
    public IReadOnlyDictionary<string, Exception> MountFailures => Volatile.Read(ref _mountFailures);
    private IDisposable? _parentLifetime;
    private CancellationTokenRegistration _ancestorCancellation;
    private Task? _disposal;
    private CompositionFinalCleanupResult? _finalCleanup;
    private int _disposeRequested;
    private readonly CancellationTokenSource _stoppingCts = new();
    private readonly CancellationToken _stoppingToken;

    /// <summary>
    /// 当组合开始终结（销毁或父作用域撤销）时触发的取消令牌。
    /// 保证在任何已挂载行的插件句柄被回收（drain）之前触发。
    /// 组合生命周期内的单行热重载不会触发此令牌。
    /// 令牌在构造时缓存：组合释放、底层 source 已 dispose 之后读取仍安全，状态为已取消。
    /// </summary>
    public CancellationToken StoppingToken => _stoppingToken;

    private MountedComposition(Context context, RenderedComposition composition)
    {
        _context = context;
        _state = RuntimeState.Empty(composition);
        _stoppingToken = _stoppingCts.Token;
        _ancestorCancellation = context.Scope.Cancellation.Register(
            static state => ((MountedComposition)state!).SignalTerminal(),
            this);
    }

    /// <summary>The last composition that mounted or rolled back successfully.</summary>
    public RenderedComposition Composition => Volatile.Read(ref _state).Composition;

    /// <summary>The ordered effective rows, including disabled rows.</summary>
    public IReadOnlyList<PluginSpec> Rows => Composition;

    /// <summary>
    /// The mounted handles in effective row order, excluding disabled rows.
    /// Their lifetime is owned by this composition.
    /// </summary>
    public IReadOnlyList<PluginHandle> Handles => Volatile.Read(ref _state).OrderedHandles;

    /// <summary>
    /// The mounted handles keyed by stable row id, excluding disabled rows.
    /// Read-only observation for row ↔ fiber correlation; handle lifetime stays
    /// owned by this composition.
    /// </summary>
    public IReadOnlyDictionary<string, PluginHandle> HandlesById => Volatile.Read(ref _state).HandlesById;

    /// <summary>
    /// fiber id → 当前挂载行 id 的反查（upstream <c>ctx.fiber.entry?.options.id</c>）。
    /// fiber 不属于本组合时为 null。
    /// </summary>
    public string? RowIdForFiber(string fiberId)
        => Volatile.Read(ref _state).HandlesById
            .Where(pair => pair.Value.FiberId == fiberId)
            .Select(pair => pair.Key)
            .FirstOrDefault();

    /// <summary>从同一个挂载快照读取 row、handle 与其捕获的包来源。</summary>
    public IReadOnlyList<MountedPluginRow> SnapshotRows()
    {
        var state = Volatile.Read(ref _state);
        return state.Composition.Rows.Select(row => new MountedPluginRow(
            row.Spec,
            state.HandlesById.TryGetValue(row.Spec.Id, out var handle) ? handle : null,
            row.Package)).ToArray();
    }

    /// <summary>Monotonic authoritative YAML CAS revision. Initial mount is revision 1.</summary>
    public long Revision => Volatile.Read(ref _state).Revision;

    /// <summary>
    /// Monotonic runtime generation. Initial mount is generation 1; commit and
    /// rollback both increment it when they publish a new handle/fiber set.
    /// </summary>
    public long Generation => Volatile.Read(ref _state).Generation;

    /// <summary>Persistent health of this mounted composition.</summary>
    public CompositionHealth Health => Volatile.Read(ref _state).Health;

    /// <summary>Whether only disposal/rebuild is allowed.</summary>
    public bool DisposalRequired => Volatile.Read(ref _state).DisposalRequired;

    /// <summary>Most recent detached terminal update outcome, retained for reconnecting clients.</summary>
    public CompositionUpdateSnapshot? LastUpdate => Volatile.Read(ref _state).LastUpdate;

    /// <summary>Final cleanup result after disposal settles; null while still mounted.</summary>
    public CompositionFinalCleanupResult? FinalCleanup => Volatile.Read(ref _finalCleanup);

    /// <summary>
    /// Atomically reads the entire detached composition-owned snapshot: rows,
    /// fiber identities, revision and health belong to one publication generation.
    /// </summary>
    public MountedCompositionSnapshot Snapshot()
    {
        var state = Volatile.Read(ref _state);
        return new MountedCompositionSnapshot
        {
            Composition = new CompositionSourceSnapshot(state.Composition),
            ProtectedRowIds = ManagementProtectedRows(state),
            FiberIdsByRowId = new ReadOnlyDictionary<string, string>(
                state.HandlesById.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value.FiberId,
                    StringComparer.Ordinal)),
            Revision = state.Revision,
            Generation = state.Generation,
            Health = state.Health,
            DisposalRequired = state.DisposalRequired,
            LastUpdate = state.LastUpdate,
        };
    }

    /// <summary>
    /// Reads a management projection while holding the composition lifecycle
    /// gate. The callback may also snapshot the shared Registry; no composition
    /// update can be between row/handle publication and that registry read, so
    /// callers never assemble a mixed-generation panel.
    /// </summary>
    public async ValueTask<TResult> ReadSnapshotAsync<TResult>(
        Func<MountedCompositionSnapshot, TResult> reader,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (IsInsideLifecycle(this))
        {
            throw new InvalidOperationException(
                "A composition lifecycle callback cannot read a mounted snapshot from its own transaction.");
        }

        await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return reader(Snapshot());
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <inheritdoc />
    public int Count => Volatile.Read(ref _state).OrderedHandles.Count;

    /// <inheritdoc />
    public PluginHandle this[int index] => Volatile.Read(ref _state).OrderedHandles[index];

    internal static async ValueTask<MountedComposition> CreateAsync(
        Context parent,
        RenderedComposition composition,
        bool bestEffortStartup = false)
    {
        var context = parent.Fork();
        var mounted = new MountedComposition(context, composition);
        var handles = new Dictionary<string, PluginHandle>(StringComparer.Ordinal);
        var mountFailures = new Dictionary<string, Exception>(StringComparer.Ordinal);
        var mountedIds = new List<string>();
        await mounted._lifecycle.WaitAsync();
        try
        {
            mounted.AttachToParent(parent);
            using var lifecycle = EnterLifecycle(mounted);
            mounted.ThrowIfUnavailable();
            // 组合行清单先于激活公开：插件 apply 期需要知道本组合声明了哪些行
            // （例如 session-persistence 只在声明 preset-selection 时才等待 preset 装订）。
            context.Provide(composition);
            if (bestEffortStartup)
            {
                foreach (var row in composition.Rows.Where(row => !row.Spec.Disabled))
                {
                    mounted.ThrowIfUnavailable();
                    try
                    {
                        var (plugin, config) = row.CreateCandidate();
                        var handle = context.Plugin(plugin, config);
                        handles.Add(row.Spec.Id, handle);
                        mountedIds.Add(row.Spec.Id);
                    }
                    catch (Exception failure)
                    {
                        mountFailures.Add(row.Spec.Id, failure);
                    }
                }
                await StartupAudit.SettleBestEffortAsync(handles.Values.ToArray());
            }
            else
            {
                var candidates = CreateCandidates(
                    composition.Rows,
                    static row => !row.Spec.Disabled);
                MountCandidates(context, composition.Rows, candidates, handles, mountedIds);
                await AwaitStableAsync(handles.Values);
            }
            mounted._mountFailures = new ReadOnlyDictionary<string, Exception>(mountFailures);
            mounted.PublishActiveState(composition, handles);
            return mounted;
        }
        catch (Exception failure)
        {
            var cleanupFailures = await DisposeHandlesAsync(
                mountedIds.AsEnumerable().Reverse().Select(id => handles[id]),
                mounted._failedCleanupHandles);
            try
            {
                await context.DisposeAsync();
            }
            catch (Exception cleanup)
            {
                cleanupFailures.Add(cleanup);
            }

            if (mounted._failedCleanupHandles.Count == 0)
            {
                mounted._parentLifetime?.Dispose();
                mounted._ancestorCancellation.Dispose();
            }

            throw new CompositionException(
                $"Failed to mount composition '{composition.Source}'.",
                CombineFailures("Composition mount and cleanup failed.", failure, cleanupFailures));
        }
        finally
        {
            mounted._lifecycle.Release();
        }
    }

    /// <summary>
    /// Replaces the current candidate. Rows with the same id, plugin name,
    /// disabled state, and complete config retain their handle identity.
    /// Identical normalized config YAML is equal; differing YAML is equal only
    /// when the config type overrides <see cref="object.Equals(object?)"/> and
    /// the bound values compare equal. Other differing configs replace the row.
    /// </summary>
    /// <param name="candidate">A candidate rendered by a compatible loader catalog.</param>
    public async ValueTask ReplaceAsync(RenderedComposition candidate)
    {
        var result = await ReplaceAsync(candidate, expectedRevision: null, CancellationToken.None)
            .ConfigureAwait(false);
        if (result.Completed)
        {
            return;
        }

        if (result.Outcome == CompositionUpdateOutcome.Aborted)
        {
            throw new OperationCanceledException("The composition update was cancelled before mutation.");
        }

        if (result.Outcome == CompositionUpdateOutcome.Conflict)
        {
            throw new CompositionRevisionConflictException(result.BaseRevision, result.Revision);
        }

        if (result.Failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(result.Failure).Throw();
        }

        throw new CompositionException("The composition update was rejected.", new InvalidOperationException());
    }

    /// <summary>
    /// Runs an optimistic-CAS replacement transaction. Waiting for the lifecycle
    /// gate is cancellable; once <see cref="CompositionUpdatePhase.Started"/> is
    /// emitted, caller cancellation is ignored and the transaction must finish
    /// commit or rollback. A stale <paramref name="expectedRevision"/> returns a
    /// structured Conflict without mutating runtime state.
    /// </summary>
    /// <param name="candidate">Candidate rendered by the mounted catalog.</param>
    /// <param name="expectedRevision">Expected base revision; null accepts the current revision.</param>
    /// <param name="cancellation">Cancellation only before mutation begins.</param>
    public async ValueTask<CompositionUpdateResult> ReplaceAsync(
        RenderedComposition candidate,
        long? expectedRevision,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var updateId = Guid.NewGuid();
        if (IsInsideLifecycle(this))
        {
            var state = Volatile.Read(ref _state);
            var failure = new InvalidOperationException(
                "A composition cannot replace itself from one of its plugin lifecycle callbacks.");
            var rejected = Result(updateId, CompositionUpdateOutcome.Rejected,
                state.Revision, state.Revision, state.Generation, failure, state.DisposalRequired);
            EmitUpdate(updateId, CompositionUpdatePhase.Rejected,
                candidate.Source, state.Revision, state.Generation, failure);
            PublishTerminalOutcome(rejected);
            return rejected;
        }

        try
        {
            await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException failure)
        {
            var state = Volatile.Read(ref _state);
            var aborted = Result(
                updateId,
                CompositionUpdateOutcome.Aborted,
                state.Revision,
                state.Revision,
                state.Generation,
                failure,
                state.DisposalRequired);
            EmitUpdate(updateId, CompositionUpdatePhase.Aborted,
                candidate.Source, state.Revision, state.Generation, failure);
            PublishTerminalOutcome(aborted);
            return aborted;
        }

        try
        {
            using var lifecycle = EnterLifecycle(this);
            var previous = Volatile.Read(ref _state);
            if (expectedRevision is not null && expectedRevision.Value != previous.Revision)
            {
                var failure = new CompositionRevisionConflictException(
                    expectedRevision.Value,
                    previous.Revision);
                var conflict = Result(
                    updateId,
                    CompositionUpdateOutcome.Conflict,
                    expectedRevision.Value,
                    previous.Revision,
                    previous.Generation,
                    failure,
                    previous.DisposalRequired);
                EmitUpdate(updateId, CompositionUpdatePhase.Conflict,
                    candidate.Source, previous.Revision, previous.Generation, failure);
                PublishTerminalOutcome(conflict);
                return conflict;
            }

            var result = await ReplaceCoreAsync(candidate, updateId, previous, cancellation).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Builds a candidate from the current exact composition inside the same
    /// lifecycle transaction, closing the stale-read window used by management
    /// patch APIs. The factory is invoked only after the gate is acquired and
    /// the expected revision has matched.
    /// </summary>
    public async ValueTask<CompositionUpdateResult> ReplaceFromCurrentAsync(
        Func<RenderedComposition, RenderedComposition> candidateFactory,
        long expectedRevision,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(candidateFactory);
        var updateId = Guid.NewGuid();
        if (IsInsideLifecycle(this))
        {
            var state = Volatile.Read(ref _state);
            var failure = new InvalidOperationException(
                "A composition cannot replace itself from one of its plugin lifecycle callbacks.");
            var rejected = Result(updateId, CompositionUpdateOutcome.Rejected,
                state.Revision, state.Revision, state.Generation, failure, state.DisposalRequired);
            EmitUpdate(updateId, CompositionUpdatePhase.Rejected,
                state.Composition.Source, state.Revision, state.Generation, failure);
            PublishTerminalOutcome(rejected);
            return rejected;
        }

        try
        {
            await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException failure)
        {
            var state = Volatile.Read(ref _state);
            var aborted = Result(updateId, CompositionUpdateOutcome.Aborted,
                state.Revision, state.Revision, state.Generation, failure, state.DisposalRequired);
            EmitUpdate(updateId, CompositionUpdatePhase.Aborted,
                state.Composition.Source, state.Revision, state.Generation, failure);
            PublishTerminalOutcome(aborted);
            return aborted;
        }

        try
        {
            using var lifecycle = EnterLifecycle(this);
            var previous = Volatile.Read(ref _state);
            if (expectedRevision <= 0)
            {
                var failure = new ArgumentOutOfRangeException(nameof(expectedRevision),
                    "Management updates require an explicit positive base revision.");
                var rejected = Result(updateId, CompositionUpdateOutcome.Rejected,
                    previous.Revision, previous.Revision, previous.Generation, failure, previous.DisposalRequired);
                EmitUpdate(updateId, CompositionUpdatePhase.Rejected,
                    previous.Composition.Source, previous.Revision, previous.Generation, failure);
                PublishTerminalOutcome(rejected);
                return rejected;
            }

            if (expectedRevision != previous.Revision)
            {
                var failure = new CompositionRevisionConflictException(
                    expectedRevision,
                    previous.Revision);
                var conflict = Result(updateId, CompositionUpdateOutcome.Conflict,
                    expectedRevision, previous.Revision, previous.Generation,
                    failure, previous.DisposalRequired);
                EmitUpdate(updateId, CompositionUpdatePhase.Conflict,
                    previous.Composition.Source, previous.Revision, previous.Generation, failure);
                PublishTerminalOutcome(conflict);
                return conflict;
            }

            RenderedComposition candidate;
            try
            {
                ThrowIfUnavailable();
                candidate = candidateFactory(previous.Composition)
                    ?? throw new InvalidOperationException(
                        "The composition candidate factory returned null.");
                ValidateManagementEndpoints(previous, candidate);
            }
            catch (Exception failure)
            {
                var rejected = Result(updateId, CompositionUpdateOutcome.Rejected,
                    previous.Revision, previous.Revision, previous.Generation,
                    failure, previous.DisposalRequired);
                EmitUpdate(updateId, CompositionUpdatePhase.Rejected,
                    previous.Composition.Source, previous.Revision, previous.Generation, failure);
                PublishTerminalOutcome(rejected);
                return rejected;
            }

            return await ReplaceCoreAsync(candidate, updateId, previous, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private void ValidateManagementEndpoints(RuntimeState previous, RenderedComposition candidate)
    {
        var protectedRows = ManagementProtectedRows(previous);
        foreach (var row in previous.Composition.Rows)
        {
            if (!protectedRows.Contains(row.Spec.Id)) continue;
            var replacement = candidate.Rows.FirstOrDefault(next => next.Spec.Id == row.Spec.Id);
            if (replacement is null || !row.IsEquivalentTo(replacement))
            {
                throw new InvalidOperationException(
                    $"Management cannot rebuild or remove serving row '{row.Spec.Id}'.");
            }
        }
    }

    private HashSet<string> ManagementProtectedRows(RuntimeState previous)
    {
        var protectedFibers = new HashSet<string>(StringComparer.Ordinal);
        var runtime = _context.Registry.SnapshotRuntime();
        var fibers = runtime.Fibers.ToDictionary(fiber => fiber.FiberId, StringComparer.Ordinal);
        var owners = runtime.Services.Where(service => service.Published && service.OwnerFiberId is not null)
            .ToDictionary(service => service.Key, service => service.OwnerFiberId!);
        var pending = new Queue<string>();
        void Protect(string fiberId)
        {
            if (protectedFibers.Add(fiberId)) pending.Enqueue(fiberId);
        }
        void ProtectService(Type key)
        {
            if (owners.TryGetValue(key, out var owner)) Protect(owner);
        }
        foreach (var handle in previous.OrderedHandles)
        {
            if (!handle.IsActive || handle.Plugin is not ICompositionManagementEndpoint endpoint)
            {
                continue;
            }

            Protect(handle.FiberId);
            foreach (var key in endpoint.ManagementServices) ProtectService(key);
        }

        // 从 actual endpoint 沿 inject → 当前 exact provider 追溯整个激活依赖闭包；
        // 不依赖产品层类型或 stable row 名，也不会保护无关的消费者。
        while (pending.TryDequeue(out var fiberId))
        {
            if (!fibers.TryGetValue(fiberId, out var fiber)) continue;
            // provider 可由行内的子插件挂载；移除父行同样会回收此服务。
            if (fiber.ParentFiberId is { } parent) Protect(parent);
            foreach (var key in fiber.Inject) ProtectService(key);
        }

        return previous.HandlesById.Where(pair => protectedFibers.Contains(pair.Value.FiberId))
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
    }

    private async ValueTask<CompositionUpdateResult> ReplaceCoreAsync(
        RenderedComposition candidate,
        Guid updateId,
        RuntimeState previous,
        CancellationToken cancellation)
    {
        Dictionary<string, PluginHandle> retained;
        Dictionary<string, PluginCandidate> candidates;
        Dictionary<string, Exception> carriedMountFailures;
        var volatileDiagnostics = new List<string>();
        // volatile 提交计划只在提交点之后落地：Rejected/Aborted/RolledBack 不得改变任何
        // 存活 fiber 的 volatile 引用（见 formal/lean/findings/loader-volatile-commit-before-linearization.md）。
        var volatilePlans = new List<VolatileCommitPlan>();
        try
        {
            ThrowIfUnavailable();
            if (!ReferenceEquals(previous.Composition.Catalog, candidate.Catalog))
            {
                throw new ArgumentException(
                    "A replacement candidate must use the mounted composition's PluginCatalog.",
                    nameof(candidate));
            }

            var previousRows = previous.Composition.Rows.ToDictionary(
                row => row.Spec.Id,
                StringComparer.Ordinal);
            retained = new Dictionary<string, PluginHandle>(StringComparer.Ordinal);
            foreach (var row in candidate.Rows)
            {
                if (row.Spec.Disabled
                    || !previousRows.TryGetValue(row.Spec.Id, out var oldRow)
                    || !oldRow.IsEquivalentTo(row)
                    || !previous.HandlesById.TryGetValue(row.Spec.Id, out var handle)
                    || handle.IsDisposed)
                {
                    continue;
                }

                if (!PlanVolatileUpdate(oldRow, row, handle, volatileDiagnostics, volatilePlans))
                {
                    // 普通字段有效值变化时按既有规则 remount（上游 ordinary update）。
                    continue;
                }

                retained.Add(row.Spec.Id, handle);
            }

            // Rows that failed to mount previously and are unchanged keep their recorded
            // failure instead of re-mounting — an unchanged pre-existing inactive is a
            // reconcile diagnostic, not a fresh mount attempt (upstream previousFailures).
            var previousMountFailures = Volatile.Read(ref _mountFailures);
            bool IsCarriedMountFailure(PreparedPluginRow row)
                => !row.Spec.Disabled
                    && previousMountFailures.ContainsKey(row.Spec.Id)
                    && previousRows.TryGetValue(row.Spec.Id, out var failedOld)
                    && failedOld.IsEquivalentTo(row);
            // 未变且仍未挂载的既有 mount failure 随提交一起保留其原始失败：否则提交后
            // 该行退化为通用 "failed to mount" 诊断，reconcile 签名比对会把未变的既有
            // inactive 误判为新引入失败（formal/lean/findings/loader-carried-mount-failure.md）。
            carriedMountFailures = candidate.Rows
                .Where(IsCarriedMountFailure)
                .ToDictionary(row => row.Spec.Id, row => previousMountFailures[row.Spec.Id], StringComparer.Ordinal);
            try
            {
                candidates = CreateCandidates(
                    candidate.Rows,
                    row => !row.Spec.Disabled && !retained.ContainsKey(row.Spec.Id)
                        && !IsCarriedMountFailure(row));
            }
            catch (Exception failure)
            {
                throw new CompositionException(
                    $"Failed to prepare replacement composition '{candidate.Source}'.",
                    failure);
            }

            cancellation.ThrowIfCancellationRequested();
        }
        catch (Exception failure)
        {
            var current = Volatile.Read(ref _state);
            var outcome = failure is OperationCanceledException || cancellation.IsCancellationRequested
                ? CompositionUpdateOutcome.Aborted
                : CompositionUpdateOutcome.Rejected;
            var phase = outcome == CompositionUpdateOutcome.Aborted
                ? CompositionUpdatePhase.Aborted
                : CompositionUpdatePhase.Rejected;
            var terminal = Result(updateId, outcome, previous.Revision,
                current.Revision, current.Generation, failure, current.DisposalRequired);
            PublishTerminalOutcome(terminal);
            EmitUpdate(updateId, phase, candidate.Source,
                current.Revision, current.Generation, failure);
            return terminal;
        }

        // This is the cancellation linearization point. No old handle has been
        // disposed and no candidate has been mounted before this check. Once it
        // passes, Started is emitted and caller cancellation is deliberately ignored.
        EmitUpdate(updateId, CompositionUpdatePhase.Started,
            candidate.Source, previous.Revision, previous.Generation);

        try
        {
            var removed = new HashSet<string>(StringComparer.Ordinal);
            var replacementFailures = new List<Exception>();
            var cleanupIntegrityFailed = false;
            for (var index = previous.Composition.Rows.Count - 1; index >= 0; index--)
            {
                var row = previous.Composition.Rows[index];
                if (row.Spec.Disabled
                    || retained.ContainsKey(row.Spec.Id)
                    || !previous.HandlesById.TryGetValue(row.Spec.Id, out var handle))
                {
                    continue;
                }

                removed.Add(row.Spec.Id);
                try
                {
                    await handle.DisposeAsync();
                }
                catch (Exception failure)
                {
                    replacementFailures.Add(failure);
                    if (IsCleanupIntegrityFailure(failure))
                    {
                        _failedCleanupHandles.Add(handle);
                        cleanupIntegrityFailed = true;
                    }
                }
            }

            EmitUpdate(updateId, CompositionUpdatePhase.Retained,
                candidate.Source, previous.Revision, previous.Generation);
            var mountedCandidateIds = new List<string>();
            var candidateHandles = new Dictionary<string, PluginHandle>(retained, StringComparer.Ordinal);
            // Retained rows that were already failed/disposed before this update keep
            // their settled failure — an unchanged pre-existing inactive is a reconcile
            // diagnostic, not a mount failure (upstream previousFailures dedupe).
            var tolerateFailed = new HashSet<PluginHandle>(
                retained.Values.Where(handle =>
                    handle.Phase is PluginRowPhase.Failed or PluginRowPhase.Pending
                        || handle.IsDisposed));
            if (replacementFailures.Count == 0)
            {
                try
                {
                    ThrowIfUnavailable();
                    MountCandidates(
                        _context,
                        candidate.Rows,
                        candidates,
                        candidateHandles,
                        mountedCandidateIds);
                    await AwaitStableAsync(candidateHandles.Values, tolerateFailed);
                    EmitUpdate(updateId, CompositionUpdatePhase.Mounted,
                        candidate.Source, previous.Revision, previous.Generation);
                    PublishActiveState(candidate, candidateHandles, carriedMountFailures);
                    // 提交点之后才把 volatile 计划写入存活引用并发实例本地通知。
                    ApplyVolatilePlans(volatilePlans, volatileDiagnostics);
                    var committedState = Volatile.Read(ref _state);
                    var committed = Result(updateId, CompositionUpdateOutcome.Completed,
                        previous.Revision, committedState.Revision, committedState.Generation,
                        null, false, volatileDiagnostics);
                    PublishTerminalOutcome(committed);
                    EmitUpdate(updateId, CompositionUpdatePhase.Completed,
                        candidate.Source, committed.Revision, committed.Generation);
                    return committed;
                }
                catch (Exception failure)
                {
                    replacementFailures.Add(failure);
                    if (ContainsApplyCleanupFailure(failure))
                    {
                        cleanupIntegrityFailed = true;
                        foreach (var id in mountedCandidateIds)
                        {
                            var handle = candidateHandles[id];
                            if (!_failedCleanupHandles.Any(
                                existing => ReferenceEquals(existing, handle)))
                            {
                                _failedCleanupHandles.Add(handle);
                            }
                        }
                    }
                }
            }

            var cleanupFailures = await DisposeHandlesAsync(
                mountedCandidateIds
                    .AsEnumerable()
                    .Reverse()
                    .Select(id => candidateHandles[id]),
                _failedCleanupHandles);
            cleanupIntegrityFailed |= cleanupFailures.Any(IsCleanupIntegrityFailure);
            if (Volatile.Read(ref _disposeRequested) != 0)
            {
                var terminalFailure = new ObjectDisposedException(
                    GetType().FullName,
                    "The composition parent began disposal during replacement.");
                if (replacementFailures.Count == 1
                    && replacementFailures[0] is ObjectDisposedException
                    && cleanupFailures.Count == 0)
                {
                    throw terminalFailure;
                }

                var primaryFailure = replacementFailures.Count switch
                {
                    0 => terminalFailure,
                    1 => replacementFailures[0],
                    _ => new AggregateException(
                        "Composition replacement failed.",
                        replacementFailures),
                };
                throw new CompositionException(
                    $"Failed to replace composition '{candidate.Source}' before its parent was disposed.",
                    CombineFailures(
                        "Composition replacement, cleanup, and parent disposal overlapped.",
                        primaryFailure,
                        [.. cleanupFailures, terminalFailure]));
            }

            var primaryForFacts = replacementFailures.Count == 1
                ? replacementFailures[0]
                : new AggregateException("Composition replacement failed.", replacementFailures);
            EmitUpdate(updateId, CompositionUpdatePhase.RollingBack,
                candidate.Source, previous.Revision, previous.Generation, primaryForFacts);
            var rollbackFailures = await RestoreAsync(previous, retained, removed);
            var primary = replacementFailures.Count == 1
                ? replacementFailures[0]
                : new AggregateException("Composition replacement failed.", replacementFailures);
            var secondary = cleanupFailures.Concat(rollbackFailures).ToList();
            var transactionFailure = new CompositionException(
                rollbackFailures.Count > 0
                    ? $"Failed to replace composition '{candidate.Source}' and to restore the previous composition."
                    : cleanupIntegrityFailed
                        ? $"Failed to replace composition '{candidate.Source}'; the previous composition was " +
                            "restored, but cleanup failed and only disposal is available."
                        : $"Failed to replace composition '{candidate.Source}'; the previous composition was restored.",
                CombineFailures("Composition replacement and rollback failed.", primary, secondary));

            var outcome = rollbackFailures.Count > 0
                ? CompositionUpdateOutcome.RollbackFailed
                : cleanupIntegrityFailed
                    ? CompositionUpdateOutcome.CleanupIntegrityFailed
                    : CompositionUpdateOutcome.RolledBack;
            var terminalPhase = outcome switch
            {
                CompositionUpdateOutcome.RollbackFailed => CompositionUpdatePhase.RollbackFailed,
                CompositionUpdateOutcome.CleanupIntegrityFailed => CompositionUpdatePhase.CleanupIntegrityFailed,
                _ => CompositionUpdatePhase.RolledBack,
            };
            var current = Volatile.Read(ref _state);
            var terminal = Result(updateId, outcome, previous.Revision,
                current.Revision, current.Generation, transactionFailure,
                outcome is CompositionUpdateOutcome.RollbackFailed
                    or CompositionUpdateOutcome.CleanupIntegrityFailed);
            PublishTerminalOutcome(terminal);
            EmitUpdate(updateId, terminalPhase, candidate.Source,
                terminal.Revision, terminal.Generation, transactionFailure);
            return terminal;
        }
        catch (Exception failure)
        {
            var current = Volatile.Read(ref _state);
            var terminal = Result(updateId, CompositionUpdateOutcome.RollbackFailed,
                previous.Revision, current.Revision, current.Generation,
                failure, disposalRequired: true);
            PublishTerminalOutcome(terminal);
            EmitUpdate(updateId, CompositionUpdatePhase.RollbackFailed,
                candidate.Source, current.Revision, current.Generation, failure);
            return terminal;
        }
    }

    /// <summary>
    /// Plans a volatile-only raw config change for a retained row — the C# port of
    /// upstream <c>Entry._commitVolatile</c>, split into a pure planning step (before
    /// the transaction's linearization point) and <see cref="ApplyVolatilePlans"/>
    /// (after the candidate is published). The row is already provably equivalent
    /// (ordinary fields match), so this only parses/validates the candidate and
    /// records the changed volatile paths; no live reference is touched here.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the resolved candidate's ordinary values
    /// changed, so the caller applies the ordinary remount lifecycle.
    /// </returns>
    private static bool PlanVolatileUpdate(
        PreparedPluginRow oldRow,
        PreparedPluginRow row,
        PluginHandle handle,
        List<string> diagnostics,
        List<VolatileCommitPlan> plans)
    {
        // 仅当 raw 不同、声明了 volatile 路径且 fiber active 时才可能提交；
        // 其余等价行照常保留（上游 volatileOnly 的全部前置条件）。
        if (row.VolatilePaths.Count == 0
            || row.Spec.ConfigYaml == oldRow.Spec.ConfigYaml
            || !handle.IsActive)
        {
            return true;
        }

        var references = VolatileConfig.References(handle.Config, row.VolatilePaths);
        if (references.Count == 0)
        {
            return true;
        }

        object? resolved;
        try
        {
            resolved = handle.ResolveConfig?.Invoke(row.ConfigValue) ?? row.ConfigValue;
            VolatileConfig.Validate(resolved);
        }
        catch (Exception failure)
        {
            // 无效候选：raw 保留（行以新 spec 等价保留），运行引用不变。
            diagnostics.Add($"volatile config update failed for row '{row.Spec.Id}': {failure.Message}");
            return true;
        }

        if (!VolatileConfig.DeepEqual(handle.Config, resolved))
        {
            diagnostics.Add(
                $"ordinary config values of row '{row.Spec.Id}' changed with its volatile values; remounting");
            return false;
        }

        var commits = new List<(string[] Path, IVolatile Reference, object? Snapshot)>();
        foreach (var (path, reference) in references)
        {
            if (VolatileConfig.GetAt(resolved, path) is not IVolatile source)
            {
                continue;
            }

            if (VolatileConfig.DeepEqual(reference.Get(), source.Get()))
            {
                continue;
            }

            commits.Add((path, reference, source.Get()));
        }

        if (commits.Count > 0)
        {
            plans.Add(new VolatileCommitPlan(row.Spec.Id, handle, commits));
        }

        return true;
    }

    /// <summary>
    /// Commits planned volatile snapshots into retained rows' live references after
    /// the candidate became authoritative, then notifies each owning fiber. A
    /// failing commit is a row diagnostic: the transaction has already committed.
    /// </summary>
    private void ApplyVolatilePlans(
        IReadOnlyList<VolatileCommitPlan> plans,
        List<string> diagnostics)
    {
        foreach (var plan in plans)
        {
            var changedPaths = new List<string[]>();
            foreach (var (path, reference, snapshot) in plan.Commits)
            {
                try
                {
                    VolatileFactory.Commit(reference, snapshot);
                    changedPaths.Add(path);
                }
                catch (Exception failure)
                {
                    diagnostics.Add(
                        $"volatile config commit failed for row '{plan.RowId}': {failure.Message}");
                }
            }

            if (changedPaths.Count > 0)
            {
                EmitVolatileUpdate(plan.Handle, changedPaths);
            }
        }
    }

    /// <summary>
    /// Instance-local <c>loader/volatile-update</c> dispatch: the contained emit
    /// is owner-gated to the updated fiber's activation scope (cordis
    /// <c>fiber === fiber</c> filter), and listener failures are only logged.
    /// </summary>
    private void EmitVolatileUpdate(PluginHandle handle, IReadOnlyList<string[]> paths)
    {
        var activationScope = handle.ActivationScope;
        _context.Root.Events.EmitContained(
            target: null,
            CompositionUpdateEvents.VolatileUpdate,
            owner => owner is not null && IsWithinScope(owner.Scope, activationScope),
            paths);
    }

    private static bool IsWithinScope(EffectScope scope, EffectScope? fiberScope)
    {
        for (var current = scope; current is not null; current = current.RuntimeParent)
        {
            if (ReferenceEquals(current, fiberScope))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public IEnumerator<PluginHandle> GetEnumerator()
        => Volatile.Read(ref _state).OrderedHandles.GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// Unmounts all remaining rows in reverse effective order. Repeated calls
    /// observe the same completion and cleanup failures.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        var disposal = EnsureDisposalStarted();
        if (IsInsideLifecycle(this))
        {
            ObserveFailure(disposal);
            return ValueTask.CompletedTask;
        }

        return new ValueTask(disposal);
    }

    /// <summary>
    /// Starts disposal without waiting for it. Plugin lifecycle callbacks use
    /// this method when awaiting <see cref="DisposeAsync"/> would wait on their
    /// own composition transaction.
    /// </summary>
    public void RequestDispose() => ObserveFailure(EnsureDisposalStarted());

    private Task EnsureDisposalStarted()
    {
        lock (_disposalGate)
        {
            if (_disposal is not null)
            {
                return _disposal;
            }

            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = completion.Task;
            SignalTerminal();
            _ = DisposeCoreAsync(completion);
            return _disposal;
        }
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        var acquired = false;
        try
        {
            await _lifecycle.WaitAsync();
            acquired = true;
            using var lifecycle = EnterLifecycle(this);
            var disposalState = Volatile.Read(ref _state);
            var failedCleanup = _failedCleanupHandles
                .ToHashSet<PluginHandle>(ReferenceEqualityComparer.Instance);
            var failures = await DrainFinalHandlesAsync(
                disposalState.OrderedHandles
                    .Concat(_failedCleanupHandles)
                    .Distinct<PluginHandle>(ReferenceEqualityComparer.Instance)
                    .Reverse(),
                failedCleanup);
            try
            {
                await _context.DisposeAsync();
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }

            PublishState(
                disposalState.Composition,
                new Dictionary<string, PluginHandle>(StringComparer.Ordinal),
                disposalState.Revision,
                disposalState.Generation,
                disposalState.Health,
                disposalState.DisposalRequired,
                disposalState.LastUpdate);
            _parentLifetime?.Dispose();
            _ancestorCancellation.Dispose();

            Exception? finalFailure = failures.Count switch
            {
                0 => null,
                1 => failures[0],
                _ => new AggregateException("Composition disposal failed.", failures),
            };
            PublishFinalCleanup(disposalState.Composition.Source, finalFailure);
            if (finalFailure is not null)
            {
                _context.Root.Events.EmitContained(
                    LifecycleEvents.Error,
                    finalFailure,
                    FinalCleanupSource(disposalState.Composition.Source),
                    new LifecycleCorrelation(
                        $"composition-dispose:{_compositionId:N}@{disposalState.Generation}",
                        LifecycleIdentityKind.Composition,
                        _compositionId.ToString("N"),
                        disposalState.Generation,
                        LifecycleOperationKind.Dispose));
                ExceptionDispatchInfo.Capture(finalFailure).Throw();
            }

            completion.TrySetResult();
        }
        catch (Exception failure)
        {
            completion.TrySetException(failure);
        }
        finally
        {
            if (acquired)
            {
                _lifecycle.Release();
            }

            _stoppingCts.Dispose();
        }
    }

    private async ValueTask<List<Exception>> RestoreAsync(
        RuntimeState previous,
        IReadOnlyDictionary<string, PluginHandle> retained,
        IReadOnlySet<string> removed)
    {
        var failures = new List<Exception>();
        Dictionary<string, PluginCandidate> candidates;
        try
        {
            candidates = CreateCandidates(
                previous.Composition.Rows,
                row => removed.Contains(row.Spec.Id));
        }
        catch (Exception failure)
        {
            failures.Add(failure);
            try
            {
                PublishRestoredState(previous, retained);
            }
            catch (Exception publishFailure)
            {
                failures.Add(publishFailure);
            }

            return failures;
        }

        var handles = new Dictionary<string, PluginHandle>(retained, StringComparer.Ordinal);
        var mountedIds = new List<string>();
        try
        {
            MountCandidates(
                _context,
                previous.Composition.Rows,
                candidates,
                handles,
                mountedIds);
            await AwaitStableAsync(handles.Values);
        }
        catch (Exception failure)
        {
            failures.Add(failure);
            var cleanupFailures = await DisposeHandlesAsync(
                mountedIds
                    .AsEnumerable()
                    .Reverse()
                    .Select(id => handles[id]),
                _failedCleanupHandles);
            failures.AddRange(cleanupFailures);
            handles = new Dictionary<string, PluginHandle>(retained, StringComparer.Ordinal);
            try
            {
                await AwaitStableAsync(retained.Values);
            }
            catch (Exception retainedFailure)
            {
                failures.Add(retainedFailure);
            }
        }

        try
        {
            PublishRestoredState(previous, handles);
        }
        catch (Exception failure)
        {
            failures.Add(failure);
        }

        return failures;
    }

    private void AttachToParent(Context parent)
    {
        _parentLifetime = parent.Scope.OnDispose(DisposeAsync);
    }

    private void SignalTerminal()
    {
        lock (_terminalGate)
        {
            Volatile.Write(ref _disposeRequested, 1);
            if (!_stoppingCts.IsCancellationRequested)
            {
                try
                {
                    _stoppingCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeRequested) != 0, this);
        if (Volatile.Read(ref _state).DisposalRequired)
        {
            throw new InvalidOperationException(
                "The composition is faulted; only disposal is available.");
        }
    }

    private void PublishState(
        RenderedComposition composition,
        IReadOnlyDictionary<string, PluginHandle> handles,
        long revision,
        long generation,
        CompositionHealth health,
        bool disposalRequired,
        CompositionUpdateSnapshot? lastUpdate)
    {
        var ordered = composition.Rows
            .Where(row => handles.ContainsKey(row.Spec.Id))
            .Select(row => handles[row.Spec.Id])
            .ToArray();
        Volatile.Write(ref _state, new RuntimeState(
            composition,
            handles,
            ordered,
            revision,
            generation,
            health,
            disposalRequired,
            lastUpdate));
    }

    private void PublishActiveState(
        RenderedComposition composition,
        IReadOnlyDictionary<string, PluginHandle> handles,
        IReadOnlyDictionary<string, Exception>? carriedMountFailures = null)
    {
        lock (_terminalGate)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposeRequested) != 0,
                this);
            var current = Volatile.Read(ref _state);
            if (current.Revision > 0)
            {
                // 成功换代后只保留候选中仍未挂载、且行未变的既有启动异常；其余全部丢弃，
                // 避免挂住已移除/已替换行的旧插件程序集。
                Volatile.Write(
                    ref _mountFailures,
                    carriedMountFailures is { Count: > 0 }
                        ? new ReadOnlyDictionary<string, Exception>(
                            new Dictionary<string, Exception>(carriedMountFailures, StringComparer.Ordinal))
                        : ReadOnlyDictionary<string, Exception>.Empty);
            }
            PublishState(
                composition,
                handles,
                current.Revision + 1,
                current.Generation + 1,
                current.Health,
                current.DisposalRequired,
                current.LastUpdate);
        }
    }

    private void PublishRestoredState(
        RuntimeState previous,
        IReadOnlyDictionary<string, PluginHandle> handles)
    {
        lock (_terminalGate)
        {
            ObjectDisposedException.ThrowIf(
                Volatile.Read(ref _disposeRequested) != 0,
                this);
            PublishState(
                previous.Composition,
                handles,
                previous.Revision,
                previous.Generation + 1,
                previous.Health,
                previous.DisposalRequired,
                previous.LastUpdate);
        }
    }

    private void PublishTerminalOutcome(CompositionUpdateResult update)
    {
        lock (_terminalGate)
        {
            var current = Volatile.Read(ref _state);
            var health = update.Outcome switch
            {
                CompositionUpdateOutcome.RollbackFailed
                    or CompositionUpdateOutcome.CleanupIntegrityFailed => CompositionHealth.Faulted,
                CompositionUpdateOutcome.RolledBack when current.Health == CompositionHealth.Healthy
                    => CompositionHealth.Healthy,
                _ => current.Health,
            };
            PublishState(
                current.Composition,
                current.HandlesById,
                current.Revision,
                current.Generation,
                health,
                current.DisposalRequired || update.DisposalRequired,
                Snapshot(update));
        }
    }

    private static CompositionUpdateResult Result(
        Guid updateId,
        CompositionUpdateOutcome outcome,
        long baseRevision,
        long revision,
        long generation,
        Exception? failure,
        bool disposalRequired,
        IReadOnlyList<string>? diagnostics = null)
        => new()
        {
            UpdateId = updateId,
            Outcome = outcome,
            BaseRevision = baseRevision,
            Revision = revision,
            Generation = generation,
            Failure = failure,
            DisposalRequired = disposalRequired,
            Diagnostics = diagnostics ?? [],
        };

    private static CompositionUpdateSnapshot Snapshot(CompositionUpdateResult update)
        => new()
        {
            UpdateId = update.UpdateId,
            Outcome = update.Outcome,
            BaseRevision = update.BaseRevision,
            Revision = update.Revision,
            Generation = update.Generation,
            Failure = FailureSnapshot(update.Failure),
            DisposalRequired = update.DisposalRequired,
        };

    private static CompositionFailureSnapshot? FailureSnapshot(Exception? failure)
    {
        if (failure is null)
        {
            return null;
        }

        var primary = failure;
        while (true)
        {
            primary = primary switch
            {
                AggregateException { InnerExceptions.Count: > 0 } aggregate
                    => aggregate.Flatten().InnerExceptions[0],
                CompositionException { InnerException: { } inner } => inner,
                PluginApplyException { InnerException: { } inner } => inner,
                _ => primary,
            };
            if (primary is not CompositionException { InnerException: not null }
                and not PluginApplyException { InnerException: not null }
                and not AggregateException { InnerExceptions.Count: > 0 })
            {
                break;
            }
        }

        return new CompositionFailureSnapshot
        {
            ExceptionTypeName = primary.GetType().FullName ?? primary.GetType().Name,
            Message = primary.Message,
        };
    }

    private void EmitUpdate(
        Guid updateId,
        CompositionUpdatePhase phase,
        string source,
        long revision,
        long generation,
        Exception? failure = null)
        => _context.Root.Events.EmitContained(
            CompositionUpdateEvents.Update,
            new CompositionUpdateFact
            {
                UpdateId = updateId,
                Phase = phase,
                Source = source,
                Revision = revision,
                Generation = generation,
                Failure = failure,
            });

    private void PublishFinalCleanup(string source, Exception? failure)
        => Volatile.Write(ref _finalCleanup, new CompositionFinalCleanupResult
        {
            CompositionId = _compositionId,
            Source = source,
            Outcome = failure is null
                ? CompositionFinalCleanupOutcome.Completed
                : CompositionFinalCleanupOutcome.Failed,
            Failure = FailureSnapshot(failure),
        });

    private string FinalCleanupSource(string source)
        => $"cordis/composition-dispose:{_compositionId:N}:{source}";

    private static Dictionary<string, PluginCandidate> CreateCandidates(
        IReadOnlyList<PreparedPluginRow> rows,
        Func<PreparedPluginRow, bool> predicate)
    {
        var result = new Dictionary<string, PluginCandidate>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!predicate(row))
            {
                continue;
            }

            var (plugin, config) = row.CreateCandidate();
            result.Add(row.Spec.Id, new PluginCandidate(plugin, config));
        }

        return result;
    }

    private static void MountCandidates(
        Context context,
        IReadOnlyList<PreparedPluginRow> rows,
        IReadOnlyDictionary<string, PluginCandidate> candidates,
        IDictionary<string, PluginHandle> handles,
        ICollection<string> mountedIds)
    {
        foreach (var row in rows)
        {
            if (!candidates.TryGetValue(row.Spec.Id, out var candidate))
            {
                continue;
            }

            var handle = context.Plugin(candidate.Plugin, candidate.Config);
            handles.Add(row.Spec.Id, handle);
            mountedIds.Add(row.Spec.Id);
        }
    }

    private static async ValueTask AwaitStableAsync(IEnumerable<PluginHandle> handles,
        IReadOnlySet<PluginHandle>? tolerateFailed = null)
    {
        var snapshot = handles.ToArray();
        long[]? previousGenerations = null;
        while (true)
        {
            var generations = await AwaitRoundFailFastAsync(snapshot, tolerateFailed);
            if (previousGenerations is not null
                && previousGenerations.SequenceEqual(generations))
            {
                return;
            }

            previousGenerations = generations;
        }
    }

    private static async ValueTask<long[]> AwaitRoundFailFastAsync(PluginHandle[] handles,
        IReadOnlySet<PluginHandle>? tolerateFailed = null)
    {
        var settlements = handles
            .Select(handle => AwaitHandleStableAsync(handle,
                tolerateFailed?.Contains(handle) == true))
            .ToArray();
        var remaining = Enumerable.Range(0, settlements.Length).ToHashSet();
        var generations = new long[settlements.Length];
        while (remaining.Count > 0)
        {
            _ = await Task.WhenAny(remaining.Select(index => settlements[index]));
            var completed = remaining
                .Where(index => settlements[index].IsCompleted)
                .Order()
                .ToArray();
            var failures = new List<Exception>();
            foreach (var index in completed)
            {
                remaining.Remove(index);
                try
                {
                    generations[index] = await settlements[index];
                }
                catch (Exception failure)
                {
                    failures.Add(failure);
                }
            }

            if (failures.Count == 0)
            {
                continue;
            }

            foreach (var index in remaining)
            {
                ObserveFailure(settlements[index]);
            }

            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            throw new AggregateException("Composition rows failed to settle.", failures);
        }

        return generations;
    }

    private static async Task<long> AwaitHandleStableAsync(PluginHandle handle, bool tolerateFailed = false)
    {
        try
        {
            var generation = await handle.AwaitSettledAsync();
            // Retained rows that were already failed before the update keep their settled
            // failure — upstream reconcile treats an unchanged pre-existing inactive as a
            // diagnostic, not a mount failure. Only the generation is awaited; the faulted
            // Completion is what re-fails a still-failed row, so it is skipped here.
            if (!tolerateFailed)
            {
                await handle.Completion;
            }

            return generation;
        }
        catch (Exception) when (tolerateFailed)
        {
            // A pre-existing failed/pending handle settles to its own fault; it is not a
            // new mount failure. Return a stable per-handle marker so the convergence
            // loop sees an unchanged value across rounds without re-throwing.
            return -1L - RuntimeHelpers.GetHashCode(handle);
        }
    }

    private static void ObserveFailure(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static bool IsInsideLifecycle(MountedComposition composition)
        => LifecycleFlow.IsActive(LifecycleFlowKind.CompositionLifecycle, composition);

    private static IDisposable EnterLifecycle(MountedComposition composition)
        => LifecycleFlow.EnterActive(LifecycleFlowKind.CompositionLifecycle, composition);

    private static async ValueTask<List<Exception>> DrainFinalHandlesAsync(
        IEnumerable<PluginHandle> handles,
        IReadOnlySet<PluginHandle> failedCleanup)
    {
        var failures = new List<Exception>();
        foreach (var handle in handles)
        {
            try
            {
                if (failedCleanup.Contains(handle))
                {
                    await handle.RetryCleanupAsync().ConfigureAwait(false);
                }
                else
                {
                    await handle.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        return failures;
    }

    private static async ValueTask<List<Exception>> DisposeHandlesAsync(
        IEnumerable<PluginHandle> handles,
        ICollection<PluginHandle>? failedHandles = null)
    {
        var failures = new List<Exception>();
        foreach (var handle in handles)
        {
            try
            {
                await handle.DisposeAsync();
            }
            catch (Exception failure)
            {
                if (!failures.Any(existing => ReferenceEquals(existing, failure)))
                {
                    failures.Add(failure);
                }

                if (failedHandles is not null
                    && IsCleanupIntegrityFailure(failure)
                    && !failedHandles.Any(existing => ReferenceEquals(existing, handle)))
                {
                    failedHandles.Add(handle);
                }
            }
        }

        return failures;
    }

    private static bool IsCleanupIntegrityFailure(Exception failure)
        => failure switch
        {
            PluginApplyException apply => apply.CleanupFailed,
            AggregateException aggregate => aggregate.InnerExceptions.Count == 0
                || aggregate.InnerExceptions.Any(IsCleanupIntegrityFailure),
            _ => true,
        };

    private static bool ContainsApplyCleanupFailure(Exception failure)
        => failure switch
        {
            PluginApplyException apply => apply.CleanupFailed,
            AggregateException aggregate => aggregate.InnerExceptions.Any(ContainsApplyCleanupFailure),
            _ => false,
        };

    private static Exception CombineFailures(
        string message,
        Exception primary,
        IReadOnlyCollection<Exception> secondary)
        => secondary.Count == 0
            ? primary
            : new AggregateException(message, [primary, .. secondary]);

    private sealed record PluginCandidate(IPlugin Plugin, object? Config);

    /// <summary>One retained row's planned volatile commits, applied only after commit.</summary>
    private sealed record VolatileCommitPlan(
        string RowId,
        PluginHandle Handle,
        IReadOnlyList<(string[] Path, IVolatile Reference, object? Snapshot)> Commits);

    private sealed class RuntimeState
    {
        public RuntimeState(
            RenderedComposition composition,
            IReadOnlyDictionary<string, PluginHandle> handles,
            PluginHandle[] orderedHandles,
            long revision,
            long generation,
            CompositionHealth health,
            bool disposalRequired,
            CompositionUpdateSnapshot? lastUpdate)
        {
            Composition = composition;
            HandlesById = new ReadOnlyDictionary<string, PluginHandle>(
                new Dictionary<string, PluginHandle>(handles, StringComparer.Ordinal));
            OrderedHandles = Array.AsReadOnly(orderedHandles);
            Revision = revision;
            Generation = generation;
            Health = health;
            DisposalRequired = disposalRequired;
            LastUpdate = lastUpdate;
        }

        public RenderedComposition Composition { get; }

        public IReadOnlyDictionary<string, PluginHandle> HandlesById { get; }

        public ReadOnlyCollection<PluginHandle> OrderedHandles { get; }

        public long Revision { get; }

        public long Generation { get; }

        public CompositionHealth Health { get; }

        public bool DisposalRequired { get; }

        public CompositionUpdateSnapshot? LastUpdate { get; }

        public static RuntimeState Empty(RenderedComposition composition)
            => new(
                composition,
                new Dictionary<string, PluginHandle>(),
                [],
                revision: 0,
                generation: 0,
                CompositionHealth.Healthy,
                disposalRequired: false,
                lastUpdate: null);
    }
}

/// <summary>一个已发布挂载快照中的 row；handle 仍由 MountedComposition 独占回收。</summary>
/// <param name="Spec">捕获的有效组合行。</param>
/// <param name="Handle">该行的 exact 挂载，禁用时为 null。</param>
/// <param name="Package">创建该挂载的 catalog registration 声明的包来源。</param>
public sealed record MountedPluginRow(PluginSpec Spec, PluginHandle? Handle, PluginPackageIdentity? Package);
