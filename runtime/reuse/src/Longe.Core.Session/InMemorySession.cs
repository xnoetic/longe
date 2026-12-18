using Cordis;
using System.Runtime.CompilerServices;
using Longe.Core;

namespace Longe.Core.Session;

/// <summary>
/// In-memory <see cref="ISession"/> implementation for non-durable compositions.
/// </summary>
public sealed class InMemorySession : ISession, ISessionHeaderFinalizer, ISessionEventHistoryOwner, ISessionPublicationGate
{
    private const long MaxSafeInteger = 9_007_199_254_740_991;
    private const int SurfaceEventWindowSize = 256;

    private sealed class PublicationFrame
    {
        private int _active = 1;

        public bool IsActive => Volatile.Read(ref _active) != 0;

        public void Deactivate() => Volatile.Write(ref _active, 0);
    }

    private readonly Context _context;
    private readonly SessionEventCatalog _catalog;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _appendGate = new(1, 1);
    private readonly AsyncLocal<PublicationFrame?> _currentPublication = new();
    private readonly object _gate = new();
    private readonly SessionEventLog _events = new();
    private SessionSurfaceTracker _surface;
    private readonly ToolHistoryProjection _toolHistory = new();
    private readonly Dictionary<string, SessionEvent> _latestByType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _eventCounts = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<SessionEvent, object> _committedReceipts = new();
    private readonly bool _deferHeaderFinalization;
    private readonly SessionLogOffset? _pendingInheritedEventCount;
    private IReadOnlyList<SessionEvent>? _eventsSnapshot;
    private SessionHeader? _header;
    private ISessionEventHistoryReader? _historyReader;
    private long _durableReleasedOffset;
    // 只在 _gate 内写；入口预检与 PublicationState 做无锁 volatile 读，不得在提交锁上阻塞
    // （条件追加的谓词在提交锁内运行，入口若取锁会让后来者的取消失效）。
    private volatile SessionPublicationState _publication = SessionPublicationState.Independent;
    private readonly Dictionary<(long Turn, long Step), (long Start, long Count)> _assistantStreams = [];
    private readonly List<(long Start, long End)> _assistantChunkBarriers = [];

    /// <summary>Creates a session that emits committed events through <paramref name="context"/>.</summary>
    /// <param name="context">The owning Cordis context.</param>
    /// <param name="id">Optional restored session identity.</param>
    /// <param name="seed">Optional complete event-log seed.</param>
    /// <param name="inheritedEventCount">
    /// Optional explicit fork-inherited prefix length of <paramref name="seed"/>; required whenever a
    /// non-empty seed is supplied without <paramref name="header"/> so no caller can silently treat the whole
    /// seed as inherited. Must satisfy <c>0 &lt;= inherited &lt;= seed.Count</c>.
    /// </param>
    /// <param name="catalog">Catalog containing all event types known to this build.</param>
    /// <param name="timeProvider">Clock used to timestamp new events and lazily mint a non-durable header.</param>
    /// <param name="header">Optional exact authoritative header supplied by a prepared or resumed lifecycle.</param>
    /// <param name="deferHeaderFinalization">Whether a publication transaction will install the header before visibility.</param>
    /// <param name="requestedCwd">Optional per-session working directory requested at creation（dsh session.create 的 cwd）。</param>
    /// <param name="requestedSubagentOrigin">创建时提供的 immutable child 来源；恢复时以 header 的完整值为准。</param>
    public InMemorySession(
        Context context,
        SessionId? id = null,
        IEnumerable<SessionEvent>? seed = null,
        SessionLogOffset? inheritedEventCount = null,
        SessionEventCatalog? catalog = null,
        TimeProvider? timeProvider = null,
        SessionHeader? header = null,
        bool deferHeaderFinalization = false,
        string? requestedCwd = null,
        SessionSubagentOrigin? requestedSubagentOrigin = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        if (id is { } restoredId && restoredId == default)
        {
            throw new ArgumentException("A restored session id must be non-empty.", nameof(id));
        }

        Id = id ?? SessionId.Create();
        _catalog = catalog ?? new SessionEventCatalog();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _deferHeaderFinalization = header is null && deferHeaderFinalization;
        RequestedCwd = string.IsNullOrWhiteSpace(requestedCwd) ? null : requestedCwd;
        RequestedSubagentOrigin = requestedSubagentOrigin ?? header?.SubagentOrigin;
        if (header is not null && header.SubagentOrigin != RequestedSubagentOrigin)
            throw new ArgumentException("restored subagent origin disagrees with construction", nameof(requestedSubagentOrigin));
        var events = seed?.ToList() ?? [];
        if (header is not null)
        {
            if (header.Id != Id)
            {
                throw new ArgumentException(
                    $"Session header id {header.Id} does not match session id {Id}.",
                    nameof(header));
            }

            if (header.InheritedEventCount is { } inherited && inherited.Value > events.Count)
            {
                throw new ArgumentException(
                    $"Session header inherited event count {inherited} exceeds the supplied seed length.",
                    nameof(header));
            }

            if (inheritedEventCount is not null)
            {
                throw new ArgumentException(
                    "An explicit inherited event count cannot accompany an authoritative header; " +
                    "the header owns the fork boundary.",
                    nameof(inheritedEventCount));
            }

            _header = header;
        }
        else if (inheritedEventCount is { } explicitCut)
        {
            if (explicitCut.Value > events.Count)
            {
                throw new ArgumentException(
                    $"Inherited event count {explicitCut} exceeds the supplied seed length {events.Count}.",
                    nameof(inheritedEventCount));
            }
        }
        else if (events.Count != 0)
        {
            throw new ArgumentException(
                "A seeded session requires an explicit inherited event count; " +
                "the seed-count fallback was removed so missing fork declarations fail loudly.",
                nameof(inheritedEventCount));
        }

        _pendingInheritedEventCount = header?.InheritedEventCount ?? inheritedEventCount;
        if (seed is not null)
        {
            ApplyInheritedMarkerRules(header, seed, events, _pendingInheritedEventCount);
        }

        // 构造期完整折叠一次 seed：既是 seed 校验，也是之后每次追加增量推进的起点。
        _surface = new SessionSurfaceTracker(_catalog, events);
        foreach (var item in events)
        {
            _events.Add(item);
            _committedReceipts.Add(item, new object());
            _latestByType[item.Type] = item;
            _eventCounts[item.Type] = _eventCounts.GetValueOrDefault(item.Type) + 1;
            TrackChunkRetention(item);
            _toolHistory.Apply(item);
        }

        if (events.Count > 0 && _context.Get<ISessionEventInspector>() is { } inspector)
        {
            foreach (var item in events)
            {
                inspector.Inspect(this, item);
            }
        }
    }

    /// <summary>
    /// dsh Session ctor 的 inherited-cut marker 规则：位于
    /// <paramref name="inheritedEventCount"/> 的 <c>session/end-seed{inherited:true}</c>
    /// 标记若存在，必须是日志中最后一个带标签的 end-seed；seeded 快照创建（无
    /// authoritative header）在标记缺失且 cut 不是日志尾端时拒绝，在 cut 恰为
    /// 日志尾端时补一条带标签 marker（上游 <c>append('session/end-seed',
    /// {inherited:true})</c>）。
    /// </summary>
    private void ApplyInheritedMarkerRules(
        SessionHeader? header,
        IEnumerable<SessionEvent> seed,
        List<SessionEvent> events,
        SessionLogOffset? inheritedEventCount)
    {
        var isSeeded = inheritedEventCount is not null;
        var markerIndex = (int)(inheritedEventCount ?? default).Value;
        var markedSeed = markerIndex < events.Count && IsInheritedEndSeed(events[markerIndex]);
        if (header is null && isSeeded && markerIndex != events.Count && !markedSeed)
        {
            throw new ArgumentException(
                "A seeded session's seed must equal its inherited prefix or mark its inherited cut.",
                nameof(seed));
        }

        if (markedSeed && events.Skip(markerIndex + 1).Any(IsInheritedEndSeed))
        {
            throw new ArgumentException(
                "A session's inherited event count must identify the final inherited marker.",
                nameof(seed));
        }

        if (header is null && isSeeded && !markedSeed)
        {
            events.Add(new SessionEvent(
                SessionEventTypes.EndSeed.Name,
                new SessionSeq(events.Count),
                _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                SessionEventTypes.EndSeed.Snapshot(new EndSeedEventData(inherited: true)),
                ignorable: false,
                null,
                null));
        }
    }

    private static bool IsInheritedEndSeed(SessionEvent item)
        => item.Type == SessionEventTypes.EndSeed.Name
            && SessionEventTypes.EndSeed.Read(item.Data).Inherited == true;

    /// <inheritdoc />
    public SessionId Id { get; }

    /// <inheritdoc />
    public IWorkingDirectoryService? WorkingDirectory => _context.Get<IWorkingDirectoryService>();

    /// <inheritdoc />
    public string? RequestedCwd { get; }

    /// <inheritdoc />
    public SessionSubagentOrigin? RequestedSubagentOrigin { get; }

    /// <inheritdoc />
    public SessionHeader Header
    {
        get
        {
            lock (_gate)
            {
                if (_header is null)
                {
                    if (_deferHeaderFinalization)
                    {
                        throw new InvalidOperationException(
                            $"Session {Id} header is reserved for its publication transaction.");
                    }

                    var createdAt = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                    if (createdAt is < 0 or > MaxSafeInteger)
                    {
                        throw new InvalidOperationException(
                            "The session clock returned a header timestamp outside JSON's non-negative safe-integer range.");
                    }

                    _header = new SessionHeader(Id, createdAt, cwd: RequestedCwd, inheritedEventCount: _pendingInheritedEventCount, subagentOrigin: RequestedSubagentOrigin);
                }

                return _header;
            }
        }
    }

    /// <inheritdoc />
    public SessionLogOffset? PendingInheritedEventCount => _pendingInheritedEventCount;

    /// <inheritdoc />
    public bool IsHeaderFinalizationDeferred => _deferHeaderFinalization;

    /// <inheritdoc />
    public bool IsHeaderFinalized
    {
        get
        {
            lock (_gate)
            {
                return _header is not null;
            }
        }
    }

    /// <inheritdoc />
    public SessionHeader FinalizeHeader(SessionHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (header.Id != Id)
        {
            throw new ArgumentException(
                $"Session header id {header.Id} does not match session id {Id}.",
                nameof(header));
        }

        if (RequestedSubagentOrigin != header.SubagentOrigin)
            throw new InvalidOperationException($"Session {Id} header subagent origin does not match its construction identity.");

        if (_pendingInheritedEventCount != header.InheritedEventCount)
        {
            throw new InvalidOperationException(
                $"Session {Id} header seed boundary does not match its construction seed.");
        }

        lock (_gate)
        {
            if (_pendingInheritedEventCount != header.InheritedEventCount)
            {
                throw new InvalidOperationException(
                    $"Session {Id} header seed boundary does not match its construction seed.");
            }

            if (header.InheritedEventCount is { } inherited && inherited.Value > _events.Count)
            {
                throw new InvalidOperationException(
                    $"Session {Id} header inherited event count {inherited} exceeds the current log length {_events.Count}.");
            }

            if (_header is null)
            {
                _header = header;
                return header;
            }

            if (!_header.HasSameIdentity(header))
            {
                throw new InvalidOperationException(
                    $"Session {Id} already owns a different authoritative header.");
            }

            return _header;
        }
    }

    /// <inheritdoc />
    public SessionLogOffset NextOffset
    {
        get
        {
            lock (_gate)
            {
                return new SessionLogOffset(_events.Count);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<SessionEventHistoryPage> ReadEventsAsync(
        SessionLogOffset from,
        int count,
        SessionLogOffset? upperBound = null,
        CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        cancellation.ThrowIfCancellationRequested();
        ISessionEventHistoryReader? reader;
        lock (_gate)
        {
            var end = upperBound ?? new SessionLogOffset(_events.Count);
            if (end.Value > _events.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(upperBound));
            }

            if (from.Value >= end.Value)
            {
                return ValueTask.FromResult(new SessionEventHistoryPage(
                    Array.Empty<SessionEvent>(),
                    end,
                    end));
            }

            if (from.Value >= _events.BaseOffset)
            {
                var length = checked((int)Math.Min(count, end.Value - from.Value));
                var page = _events.Snapshot(from.Value, length);
                return ValueTask.FromResult(new SessionEventHistoryPage(
                    page,
                    new SessionLogOffset(from.Value + length),
                    end));
            }

            reader = _historyReader;
            if (reader is null)
            {
                throw new InvalidOperationException(
                    $"Session {Id} no longer retains history before offset {_events.BaseOffset} and has no authoritative reader.");
            }
        }

        return reader.ReadAsync(this, from, count, upperBound, cancellation);
    }

    /// <inheritdoc />
    public void BindHistoryReader(ISessionEventHistoryReader? reader)
    {
        lock (_gate)
        {
            _historyReader = reader;
        }
    }

    /// <inheritdoc />
    public bool UnbindHistoryReader(ISessionEventHistoryReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (_gate)
        {
            if (!ReferenceEquals(_historyReader, reader))
            {
                return false;
            }

            _historyReader = null;
            return true;
        }
    }

    /// <inheritdoc />
    public SessionLogOffset RetainedBaseOffset
    {
        get
        {
            lock (_gate)
            {
                return new SessionLogOffset(_events.BaseOffset);
            }
        }
    }

    /// <inheritdoc />
    public void ReleaseDurablePrefix(SessionLogOffset nextOffset)
    {
        lock (_gate)
        {
            if (nextOffset.Value < _durableReleasedOffset || nextOffset.Value > _events.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(nextOffset));
            }

            var safeCut = nextOffset.Value;
            foreach (var barrier in _assistantChunkBarriers)
            {
                if (nextOffset.Value <= barrier.End)
                {
                    safeCut = Math.Min(safeCut, barrier.Start);
                }
            }

            foreach (var pending in _assistantStreams.Values)
            {
                safeCut = Math.Min(safeCut, pending.Start);
            }

            _events.ReleaseBefore(safeCut);
            _eventsSnapshot = null;
            _durableReleasedOffset = safeCut;
            _assistantChunkBarriers.RemoveAll(barrier => nextOffset.Value > barrier.End);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SessionEvent> CaptureRetainedRange(
        SessionLogOffset from,
        SessionLogOffset toExclusive)
    {
        lock (_gate)
        {
            if (from.Value < _events.BaseOffset || toExclusive.Value > _events.Count
                || toExclusive.Value < from.Value)
            {
                throw new InvalidOperationException(
                    $"Requested retained range [{from}, {toExclusive}) is unavailable.");
            }

            return _events.Snapshot(
                from.Value,
                checked((int)(toExclusive.Value - from.Value)));
        }
    }

    /// <inheritdoc />
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    public IReadOnlyList<SessionEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return FullSnapshotLocked();
            }
        }
    }

    /// <inheritdoc />
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    public SessionEvent? EventAt(SessionSeq seq)
    {
        lock (_gate)
        {
            if (seq.Value < _events.BaseOffset)
            {
                throw new InvalidOperationException(
                    $"Session history before offset {_events.BaseOffset} has been released.");
            }

            return seq.Value >= _events.BaseOffset && seq.Value < _events.Count ? _events[seq.Value] : null;
        }
    }

    /// <inheritdoc />
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    public IReadOnlyList<SessionEvent> SnapshotEvents(SessionLogOffset from, SessionLogOffset? toExclusive = null)
    {
        lock (_gate)
        {
            var length = _events.Count;
            var fromValue = from.Value;
            var toValue = toExclusive is { } boundary ? boundary.Value : length;
            if (fromValue == 0 && toValue >= length)
            {
                // 覆盖当前全量的请求复用 exact immutable instance，与 Events 一致。
                return FullSnapshotLocked();
            }

            if (fromValue >= length || toValue <= fromValue)
            {
                return [];
            }

            var end = Math.Min(toValue, length);
            return _events.Snapshot(fromValue, checked((int)(end - fromValue)));
        }
    }

    /// <inheritdoc />
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    public IReadOnlyList<SessionEvent> OwnEvents()
    {
        lock (_gate)
        {
            return SnapshotAfterCutLocked(InheritedCutLocked());
        }
    }

    /// <inheritdoc />
    public bool IsOwnSeq(SessionSeq seq)
    {
        lock (_gate)
        {
            var inherited = InheritedCutLocked().Value;
            return seq.Value >= inherited && seq.Value < _events.Count;
        }
    }

    /// <summary>
    /// 当前全量快照：追加只会发布新槽位，已捕获前缀的内容永不改变，因此快照是 O(1)
    /// 的前缀视图；同一实例复用到下一次追加，与既有 exact-instance 语义一致。
    /// </summary>
    private IReadOnlyList<SessionEvent> FullSnapshotLocked()
    {
        if (_events.BaseOffset != 0)
        {
            throw new InvalidOperationException(
                $"Synchronous session history is unavailable before offset {_events.BaseOffset}; use ReadEventsAsync.");
        }

        return _eventsSnapshot ??= _events.Snapshot(0, checked((int)_events.Count));
    }

    private SessionLogOffset InheritedCutLocked()
        => _header?.InheritedEventCount ?? _pendingInheritedEventCount ?? default;

    private IReadOnlyList<SessionEvent> SnapshotAfterCutLocked(SessionLogOffset cut)
    {
        var length = _events.Count;
        if (cut.Value == 0)
        {
            return FullSnapshotLocked();
        }

        if (cut.Value >= length)
        {
            return [];
        }

        return _events.Snapshot(cut.Value, checked((int)(length - cut.Value)));
    }

    /// <inheritdoc />
    public SessionPublicationState PublicationState => _publication;

    /// <inheritdoc />
    public void EnterPublication()
    {
        lock (_gate)
        {
            if (_publication is not (SessionPublicationState.Independent or SessionPublicationState.Retired))
            {
                throw new InvalidOperationException($"session \"{Id}\" is already entered into a publication");
            }

            _publication = SessionPublicationState.Entered;
        }
    }

    /// <inheritdoc />
    public void BeginAnnouncement()
    {
        lock (_gate)
        {
            if (_publication != SessionPublicationState.Entered)
            {
                throw new InvalidOperationException(_publication is SessionPublicationState.Independent or SessionPublicationState.Retired
                    ? $"session \"{Id}\" is not entered into a publication"
                    : $"session \"{Id}\" was already announced");
            }

            _publication = SessionPublicationState.Announcing;
        }
    }

    /// <inheritdoc />
    public void CompleteAnnouncement(bool succeeded)
    {
        lock (_gate)
        {
            // 派发期间已退出发布时保持 Retired：退出是终止边，宣告结果不能复活写入。
            if (_publication == SessionPublicationState.Announcing)
            {
                _publication = succeeded
                    ? SessionPublicationState.Writable
                    : SessionPublicationState.AnnouncementFailed;
            }
        }
    }

    /// <inheritdoc />
    public void RetirePublication()
    {
        lock (_gate)
        {
            if (_publication != SessionPublicationState.Independent)
            {
                _publication = SessionPublicationState.Retired;
            }
        }
    }

    /// <summary>发布门准入：只有独立 Session 与宣告完成的已发布 Session 可写。</summary>
    private void EnsureWritableLocked()
    {
        if (_publication is not (SessionPublicationState.Independent or SessionPublicationState.Writable))
        {
            throw new SessionWriteRejectedException(Id, _publication);
        }
    }

    /// <summary>
    /// 入口快速预检（无锁）：提前拒绝已知不可写的追加；提交锁内的
    /// <see cref="EnsureWritableLocked"/> 才是权威复核。
    /// </summary>
    private void EnsureWritable()
    {
        var state = _publication;
        if (state is not (SessionPublicationState.Independent or SessionPublicationState.Writable))
        {
            throw new SessionWriteRejectedException(Id, state);
        }
    }

    /// <inheritdoc />
    public ValueTask<SessionEvent> AppendAsync<T>(
        SessionEventType<T> type,
        T data,
        SessionEventMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (_currentPublication.Value is { IsActive: true })
        {
            throw new InvalidOperationException(
                "A session/event listener cannot append to the same session while publication is active.");
        }

        EnsureWritable();
        _catalog.ValidateDescriptor(type);
        var snapshot = type.Snapshot(data);
        return AppendSnapshotAsync(type, snapshot, SnapshotMetadata(metadata));
    }

    /// <inheritdoc />
    [Obsolete("使用 TryAppendAsync 的水位与投影状态条件，不再向条件暴露完整历史。")]
    public ValueTask<SessionEvent?> AppendIfAsync<T>(
        SessionEventType<T> type,
        T data,
        Func<IReadOnlyList<SessionEvent>, bool> condition,
        SessionEventMetadata? metadata = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(condition);
        if (_currentPublication.Value is { IsActive: true })
        {
            throw new InvalidOperationException(
                "A session/event listener cannot append to the same session while publication is active.");
        }

        EnsureWritable();
        _catalog.ValidateDescriptor(type);
        var snapshot = type.Snapshot(data);
        return AppendSnapshotIfAsync(
            type,
            snapshot,
            () =>
            {
                lock (_gate)
                {
                    return condition(FullSnapshotLocked());
                }
            },
            SnapshotMetadata(metadata),
            cancellation);
    }

    /// <inheritdoc />
    public ValueTask<SessionEvent?> TryAppendAsync<T>(
        SessionEventType<T> type,
        T data,
        SessionLogOffset? expectedNextOffset = null,
        Func<bool>? condition = null,
        SessionEventMetadata? metadata = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (_currentPublication.Value is { IsActive: true })
        {
            throw new InvalidOperationException(
                "A session/event listener cannot append to the same session while publication is active.");
        }

        EnsureWritable();
        _catalog.ValidateDescriptor(type);
        return AppendSnapshotIfAsync(type, type.Snapshot(data),
            () => (expectedNextOffset is null || NextOffset == expectedNextOffset)
                && (condition?.Invoke() ?? true),
            SnapshotMetadata(metadata), cancellation);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SessionEvent>> AppendAsync(IReadOnlyList<SessionEventInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (_currentPublication.Value is { IsActive: true })
        {
            throw new InvalidOperationException(
                "A session/event listener cannot append to the same session while publication is active.");
        }

        EnsureWritable();
        var members = inputs.ToArray();
        for (var index = 0; index < members.Length; index++)
        {
            var member = members[index]
                ?? throw new ArgumentException($"Session batch has an empty member at index {index}.", nameof(inputs));
            _catalog.ValidateDescriptor(member.Type);
        }

        var metadata = members.Select(member => SnapshotMetadata(member.Metadata)).ToArray();
        return AppendBatchAsync(members, metadata, nameof(inputs));
    }

    private async ValueTask<IReadOnlyList<SessionEvent>> AppendBatchAsync(
        SessionEventInput[] members,
        SessionEventMetadata?[] metadata,
        string parameterName)
    {
        await _appendGate.WaitAsync().ConfigureAwait(false);
        SessionEvent[] committed;
        try
        {
            lock (_gate)
            {
                EnsureWritableLocked();
                if (members.Length == 0)
                {
                    return [];
                }

                // dsh #7933：成员在试算 tracker 上按序接纳；任一失败时日志与维护中的 surface 都不变。
                var scratch = _surface.Clone();
                var startSeq = _events.Count;
                var pending = new List<SessionEvent>(members.Length);
                for (var index = 0; index < members.Length; index++)
                {
                    var member = members[index];
                    var candidate = CreateCandidateLocked(
                        member.Type, member.Data, metadata[index], new SessionSeq(startSeq + index));
                    var transition = PlanCandidateLocked(scratch, candidate, pending, parameterName);
                    _context.Get<ISessionEventInspector>()?.Inspect(this, candidate);
                    while (!scratch.TryCommit(transition))
                    {
                        transition = PlanCandidateLocked(scratch, candidate, pending, parameterName);
                    }

                    pending.Add(candidate);
                }

                // 副本自身在计划时按 catalog 代数重折叠（Refresh），检视器重入读取只影响旧 tracker；
                // 整批接纳成功后以副本替换维护中的 tracker。
                _surface = scratch;
                committed = [.. pending];
                foreach (var item in committed)
                {
                    RecordCommittedLocked(item);
                }
            }

            // 全部提交后才逐条发布：观察者看到的日志与 surface 已包含整批。
            foreach (var item in committed)
            {
                Publish(item);
            }
        }
        finally
        {
            _appendGate.Release();
        }

        if (_context.Get<ISessionCommitBarrier>() is { } commitBarrier)
        {
            foreach (var item in committed)
            {
                await commitBarrier.OnCommittedAsync(this, item, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return committed;
    }

    /// <inheritdoc />
    public IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> DeriveMessages()
    {
        // 节点消息的反序列化在锁外进行：快照已分离，追加不必等待投影。
        var surface = SnapshotSurface();
        var messages = new List<Microsoft.Extensions.AI.ChatMessage>(surface.Nodes.Count);
        foreach (var node in surface.Nodes)
        {
            if (SessionProjections.DeriveEventMessage(node, surface.ProjectedMessages, _catalog) is { } message)
            {
                messages.Add(message);
            }
        }

        return messages;
    }

    /// <inheritdoc />
    public SurfaceFoldResult SnapshotSurface()
    {
        lock (_gate)
        {
            return _surface.Snapshot(_events.Count);
        }
    }

    /// <inheritdoc />
    public SurfaceGenerations ReadSurfaceGenerations()
    {
        lock (_gate)
        {
            return _surface.Generations(_events.Count);
        }
    }

    /// <inheritdoc />
    public bool ContainsSurfaceNode(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        lock (_gate)
        {
            return _surface.ContainsNodeType(_events.Count, type.Name);
        }
    }

    /// <inheritdoc />
    public ToolHistory ToolHistory()
    {
        lock (_gate)
        {
            return _toolHistory.Snapshot();
        }
    }

    public SessionEvent? LatestEvent(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        lock (_gate)
        {
            return _latestByType.GetValueOrDefault(type.Name);
        }
    }

    /// <inheritdoc />
    public long CountEvents(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        lock (_gate)
        {
            return _eventCounts.GetValueOrDefault(type.Name);
        }
    }

    /// <inheritdoc />
    public bool ContainsExactEvent(SessionEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
        {
            return _committedReceipts.TryGetValue(item, out _);
        }
    }

    private async ValueTask<SessionEvent> AppendSnapshotAsync(
        SessionEventType type,
        System.Text.Json.JsonElement snapshot,
        SessionEventMetadata? metadata)
        => await AppendSnapshotIfAsync(
            type,
            snapshot,
            condition: null,
            metadata,
            CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("An unconditional Session append was rejected.");

    private async ValueTask<SessionEvent?> AppendSnapshotIfAsync(
        SessionEventType type,
        System.Text.Json.JsonElement snapshot,
        Func<bool>? condition,
        SessionEventMetadata? metadata,
        CancellationToken cancellation)
    {
        await _appendGate.WaitAsync(cancellation).ConfigureAwait(false);
        SessionEvent? committed;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (condition is not null)
            {
                if (!condition())
                {
                    return null;
                }
            }

            SessionEvent sessionEvent;
            lock (_gate)
            {
                // 准入与提交在同一把锁内线性化：退出发布与追加提交不会交错出“退出后写入”。
                EnsureWritableLocked();
                sessionEvent = CreateCandidateLocked(type, snapshot, metadata, new SessionSeq(_events.Count));
                // 增量接纳（dsh SurfaceManager.validateNext）：候选只按维护中的 fold 校验，
                // 代价与日志长度无关；catalog 注册变化后才重折叠一次已提交前缀。
                var transition = PlanCandidateLocked(sessionEvent, nameof(metadata));
                _context.Get<ISessionEventInspector>()?.Inspect(this, sessionEvent);
                // 检视器可在锁内重入读取 surface；其间若 catalog 变化触发了重折叠，候选按
                // 重建后的状态重新接纳。先推进 fold 再发布到日志，失败时两者都保持不变。
                while (!_surface.TryCommit(transition))
                {
                    transition = PlanCandidateLocked(sessionEvent, nameof(metadata));
                }

                RecordCommittedLocked(sessionEvent);
            }

            Publish(sessionEvent);
            committed = sessionEvent;
        }
        finally
        {
            _appendGate.Release();
        }

        // 可选 durable commit 屏障（缺席时零行为变化）：提供者可在释放 append gate 之后
        // await 真实 durable 边界，让 producer 的推进绑定到断点；抛出即让本次 append 失败。
        if (_context.Get<ISessionCommitBarrier>() is { } commitBarrier)
        {
            await commitBarrier.OnCommittedAsync(this, committed, cancellation).ConfigureAwait(false);
        }

        return committed;
    }

    /// <summary>按提交位置构造并校验一条候选事件（时间戳、来源、ignorable 与 surface 元数据）。</summary>
    private SessionEvent CreateCandidateLocked(
        SessionEventType type,
        System.Text.Json.JsonElement snapshot,
        SessionEventMetadata? metadata,
        SessionSeq seq)
    {
        var time = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        if (time is < -MaxSafeInteger or > MaxSafeInteger)
        {
            throw new InvalidOperationException(
                "The session clock returned a timestamp outside JSON's safe-integer range.");
        }

        var sources = SnapshotSources(metadata?.SourceEventSeqs, seq, type.Name);
        if (type.RequiredOnRead && metadata?.Ignorable == true)
        {
            throw new ArgumentException(
                $"Required-on-read event '{type.Name}' cannot be written ignorable.",
                nameof(metadata));
        }

        if (type.IsSurfaceEligible)
        {
            if (metadata?.SurfaceOp is null)
            {
                throw new ArgumentException(
                    $"Surface event '{type.Name}' requires surfaceOp.",
                    nameof(metadata));
            }

            if (sources is { Count: 0 } && type.Name != SessionEventTypes.AssistantMessage.Name)
            {
                throw new ArgumentException(
                    "Only assistant/message may carry an empty sourceEventSeqs array.",
                    nameof(metadata));
            }
        }
        else if (metadata?.SurfaceOp is not null || sources is not null)
        {
            throw new ArgumentException(
                $"Non-surface event '{type.Name}' cannot carry surface metadata.",
                nameof(metadata));
        }

        return new SessionEvent(
            type.Name,
            seq,
            time,
            snapshot,
            !type.RequiredOnRead,
            metadata?.SurfaceOp,
            sources);
    }

    /// <summary>把一条已通过 surface 接纳的事件记入日志与各增量索引。</summary>
    private void RecordCommittedLocked(SessionEvent sessionEvent)
    {
        _events.Add(sessionEvent);
        _committedReceipts.Add(sessionEvent, new object());
        _eventCounts[sessionEvent.Type] = _eventCounts.GetValueOrDefault(sessionEvent.Type) + 1;
        TrackChunkRetention(sessionEvent);
        _latestByType[sessionEvent.Type] = sessionEvent;
        _toolHistory.Apply(sessionEvent);
        _eventsSnapshot = null;
    }

    /// <summary>在发布帧内把一条已提交事件交给观察者；帧内同 session 追加被拒绝。</summary>
    private void Publish(SessionEvent sessionEvent)
    {
        var previous = _currentPublication.Value;
        var frame = new PublicationFrame();
        _currentPublication.Value = frame;
        try
        {
            _context.Events.EmitContained(CoreEvents.SessionEventAppended, this, sessionEvent);
        }
        finally
        {
            frame.Deactivate();
            _currentPublication.Value = previous;
        }
    }

    private void TrackChunkRetention(SessionEvent item)
    {
        if (item.Type == SessionEventTypes.AssistantChunk.Name)
        {
            var data = item.ReadData(SessionEventTypes.AssistantChunk);
            var key = (data.Turn, data.Step);
            _assistantStreams[key] = _assistantStreams.TryGetValue(key, out var current)
                ? (current.Start, current.Count + 1)
                : (item.Seq.Value, 1);
            return;
        }

        // 被放弃的尝试不会再有 assistant/message 引用其 chunk（Agent 的 chunkSeqs 从不跨尝试
        // 累积）：新尝试的 request/start、失败结算 request/failed、step/end 与 turn/end 都终结
        // 该 (turn, step) 尚未提交的流。否则 pending 计数永远对不上，ReleaseDurablePrefix 被
        // 永久钉在放弃流的起点，长会话的已 durable 历史再也无法释放
        // （旧仓 longe-legacy 7d9f6a6 的 formal/lean/findings/session-abandoned-chunk-stream-pin.md）。
        if (item.Type == SessionEventTypes.RequestStart.Name)
        {
            var data = item.ReadData(SessionEventTypes.RequestStart);
            _assistantStreams.Remove((data.Turn, data.Step));
            return;
        }

        if (item.Type == SessionEventTypes.RequestFailed.Name)
        {
            var data = item.ReadData(SessionEventTypes.RequestFailed);
            _assistantStreams.Remove((data.Turn, data.Step));
            return;
        }

        if (item.Type == SessionEventTypes.StepEnd.Name)
        {
            var data = item.ReadData(SessionEventTypes.StepEnd);
            _assistantStreams.Remove((data.Turn, data.Step));
            return;
        }

        if (item.Type == SessionEventTypes.TurnEnd.Name)
        {
            var turn = item.ReadData(SessionEventTypes.TurnEnd).Turn;
            foreach (var key in _assistantStreams.Keys.Where(key => key.Turn == turn).ToArray())
            {
                _assistantStreams.Remove(key);
            }

            return;
        }

        if (item.Type != SessionEventTypes.AssistantMessage.Name || item.SourceEventSeqs is not { Count: > 0 } sources)
        {
            return;
        }

        var committed = new Dictionary<(long Turn, long Step), long>();
        foreach (var source in sources)
        {
            if (source.Value < _events.BaseOffset)
            {
                continue;
            }

            var raw = _events[source.Value];
            if (raw.Type == SessionEventTypes.AssistantChunk.Name)
            {
                var data = raw.ReadData(SessionEventTypes.AssistantChunk);
                var key = (data.Turn, data.Step);
                committed[key] = committed.GetValueOrDefault(key) + 1;
            }
        }

        foreach (var (key, count) in committed)
        {
            if (_assistantStreams.TryGetValue(key, out var pending) && pending.Count == count)
            {
                _assistantChunkBarriers.Add((pending.Start, item.Seq.Value));
                _assistantStreams.Remove(key);
            }
        }
    }

    private SurfaceTransition PlanCandidateLocked(SessionEvent sessionEvent, string parameterName)
        => PlanCandidateLocked(_surface, sessionEvent, [], parameterName);

    /// <summary>
    /// 在 <paramref name="tracker"/> 上计划候选；<paramref name="pending"/> 是同一批次里排在候选之前、
    /// 已在该 tracker 上接纳但尚未进入日志的成员。
    /// </summary>
    private SurfaceTransition PlanCandidateLocked(
        SessionSurfaceTracker tracker,
        SessionEvent sessionEvent,
        IReadOnlyList<SessionEvent> pending,
        string parameterName)
    {
        try
        {
            var start = Math.Max(_events.BaseOffset, _events.Count - SurfaceEventWindowSize);
            IReadOnlyList<SessionEvent> window = _events.Snapshot(start, checked((int)(_events.Count - start)));
            if (pending.Count > 0)
            {
                window = [.. window, .. pending];
            }

            return tracker.Plan(sessionEvent, window, new SessionLogOffset(start));
        }
        catch (InvalidDataException ex)
        {
            throw new ArgumentException(ex.Message, parameterName, ex);
        }
    }

    private static IReadOnlyList<SessionSeq>? SnapshotSources(
        IReadOnlyList<SessionSeq>? sources,
        SessionSeq seq,
        string type)
    {
        if (sources is null)
        {
            return null;
        }

        var snapshot = sources.ToArray();
        var seen = new HashSet<SessionSeq>();
        foreach (var source in snapshot)
        {
            if (source >= seq)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(sources),
                    $"Source event {source} on '{type}' must be a safe integer earlier than seq {seq}.");
            }

            if (!seen.Add(source))
            {
                throw new ArgumentException("Source event sequences cannot contain duplicates.", nameof(sources));
            }
        }

        return snapshot;
    }

    private static SessionEventMetadata? SnapshotMetadata(SessionEventMetadata? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        return new SessionEventMetadata
        {
            Ignorable = metadata.Ignorable,
            SurfaceOp = metadata.SurfaceOp,
            SourceEventSeqs = metadata.SourceEventSeqs?.ToArray(),
        };
    }
}
