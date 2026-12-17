using System.Text.Json;
using Longe.Core;

namespace Longe.Session.Projection;

/// <summary>
/// Drives registered projection units over committed session events and
/// serves consistent client snapshots, a change feed, borrowed host state,
/// and cold restore.
/// </summary>
public interface ISessionProjectionRegistry
{
    /// <summary>
    /// Registers one unit. Compatible duplicate keys share the unit; incompatible
    /// definitions fail loud. The returned disposer drops this registrant. When the
    /// last one does, the unit becomes a released predecessor (上游 #7734)：它退出 live
    /// drive、快照、change feed、摘要键集、restore 与 hydration，但
    /// <see cref="Checkpoint"/>/<see cref="CheckpointAsync"/> 仍写出每个 Session 已有的最后
    /// cell，直到同 key 再次注册——新注册替换 released 前任并从日志重新折叠（不与其做兼容判定）。
    /// Callers must attach the disposer to their exact <c>EffectScope</c>.
    /// </summary>
    IDisposable Register(ProjectionDefinition definition);

    /// <summary>
    /// Subscribes to one notification per <em>client-visible</em> unit whose
    /// raw view is first observed or changed under its explicit comparison semantics.
    /// Host-only units never appear in this feed. An atomic batch drives the
    /// final view once at the final event watermark.
    /// </summary>
    IDisposable OnChanged(Action<ISession, string, JsonElement, SessionSeqCursor> listener);

    /// <summary>
    /// Returns the same-process borrowed readonly state for <paramref name="key"/>.
    /// Does not clone or serialize. Missing keys return <see langword="null"/>.
    /// Callers must not mutate the instance.
    /// </summary>
    TState? StateOf<TState>(ISession session, string key) where TState : class;

    /// <summary>先异步补齐精确会话的状态，再返回与当前尾界一致的投影状态。</summary>
    ValueTask<TState?> StateOfAsync<TState>(
        ISession session,
        string key,
        CancellationToken cancellation = default) where TState : class
        => ValueTask.FromException<TState?>(
            new NotSupportedException("This projection registry does not provide asynchronous hydration."));

    /// <summary>读取当前水位和各键状态。要求完整可见视图时调用 ProjectionSnapshot.ThrowIfIncomplete。</summary>
    ProjectionSnapshot Snapshot(ISession session);

    /// <summary>
    /// 只读取 <paramref name="keys"/> 中已注册的 client-visible 单元（上游 <c>snapshot(session, keys)</c>）：
    /// 只有被选中的单元必须已追平当前水位，其余单元不参与；未注册或 host-only 的键被忽略。
    /// 缺省实现从完整快照中过滤。
    /// </summary>
    ProjectionSnapshot Snapshot(ISession session, IReadOnlyCollection<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return Snapshot(session).Select(keys);
    }

    /// <summary>
    /// 会话摘要携带的键集（上游 <c>summaryKeys()</c>）：每个仍有 live 注册、client-visible 且
    /// <see cref="ProjectionDefinition.IncludeInSummary"/> 为 <see langword="true"/> 的键。返回同一稳定
    /// 实例，直到注册或最后一次释放改变键表；调用方可跨行复用，并原样传给按键读取面
    /// （<see cref="Snapshot(ISession, IReadOnlyCollection{string})"/>、
    /// <see cref="ISessionProjectionCache.CachedListSnapshotAsync(SessionHeader, IReadOnlyCollection{string}, CancellationToken)"/>）。
    /// 调用方不得修改返回集合。
    /// </summary>
    IReadOnlySet<string> SummaryKeys()
        => throw new NotSupportedException("This projection registry does not expose a summary key set.");

    /// <summary>异步补齐当前精确会话的全部投影，再读取一致客户端快照。</summary>
    ValueTask<ProjectionSnapshot> SnapshotAsync(
        ISession session,
        CancellationToken cancellation = default)
        => ValueTask.FromException<ProjectionSnapshot>(
            new NotSupportedException("This projection registry does not provide asynchronous hydration."));

    /// <summary>异步读取所选客户端视图。内建实现不计算未选中键的视图。</summary>
    async ValueTask<ProjectionSnapshot> SnapshotKeysAsync(ISession session, IReadOnlyCollection<string> keys,
        CancellationToken cancellation = default)
        => (await SnapshotAsync(session, cancellation).ConfigureAwait(false)).Select(keys);

    /// <summary>
    /// 折叠一个未发布且不可变的 prepared Session 切片，包含 host-only 状态但不发布 change feed。
    /// 同一 exact prepared 对象复用当前 registration 的 cell；调用方必须保证切片不可变。
    /// </summary>
    ValueTask<ProjectionSnapshot> HydratePreparedAsync(
        ISession prepared,
        IReadOnlyDictionary<string, ProjectionCheckpointRow>? checkpoint = null,
        CancellationToken cancellation = default)
        => ValueTask.FromException<ProjectionSnapshot>(
            new NotSupportedException("This projection registry does not provide asynchronous prepared hydration."));

    [Obsolete("Use HydratePreparedAsync.")]
    ProjectionSnapshot HydratePrepared(
        ISession prepared,
        IReadOnlyDictionary<string, ProjectionCheckpointRow>? checkpoint = null);

    /// <summary>
    /// Returns detached checkpoint rows for every registered unit, including host-only,
    /// plus one row per released predecessor that already holds a cell for this Session
    /// (its last folded state at its own watermark; the registry no longer advances it).
    /// </summary>
    IReadOnlyDictionary<string, ProjectionCheckpointRow> Checkpoint(ISession session);

    /// <summary>异步补齐全部 live 投影，再构造精确尾界的 checkpoint；released 前任按其最后 cell 原样附带。</summary>
    ValueTask<IReadOnlyDictionary<string, ProjectionCheckpointRow>> CheckpointAsync(
        ISession session,
        CancellationToken cancellation = default)
        => ValueTask.FromException<IReadOnlyDictionary<string, ProjectionCheckpointRow>>(
            new NotSupportedException("This projection registry does not provide asynchronous hydration."));

    /// <summary>
    /// Boundary a tail read must start at, or <see langword="null"/> when no unit is
    /// registered.
    /// </summary>
    SessionLogOffset? RestoreFloor(IReadOnlyDictionary<string, ProjectionCheckpointRow> checkpoint);

    /// <summary>
    /// Views one complete, schema-valid checkpoint cut without a log read.
    /// Returns no views when any registered unit is missing, invalid, or at a
    /// different sequence so callers cannot serve a partial cut.
    /// </summary>
    IReadOnlyDictionary<string, JsonElement> ViewCheckpoint(
        IReadOnlyDictionary<string, ProjectionCheckpointRow> checkpoint);

    /// <summary>
    /// Views only the requested keys of a checkpoint cut, tolerating per-key gaps:
    /// each named unit serves independently when it is registered, client-visible,
    /// and its row exists at the registered state version and parses; missing,
    /// stale, host-only, or unparseable keys are skipped. Unlike the strict
    /// overload there is no common-sequence requirement — the caller consumes
    /// a subset and must not be poisoned by units it does not read.
    /// </summary>
    IReadOnlyDictionary<string, JsonElement> ViewCheckpoint(
        IReadOnlyDictionary<string, ProjectionCheckpointRow> checkpoint,
        IReadOnlyCollection<string> keys);

    /// <summary>Folds a stored suffix onto usable checkpoint rows for one exact session lifecycle.</summary>
    ProjectionRestore Restore(
        IReadOnlyDictionary<string, ProjectionCheckpointRow> checkpoint,
        IReadOnlyList<SessionEvent> events,
        SessionLogOffset baseOffset,
        SessionHeader header);
}

/// <summary>Discardable fold-shortcut store. Never authoritative.</summary>
public interface IProjectionCheckpointStore
{
    /// <summary>Replaces one session's cache record.</summary>
    ValueTask WriteAsync(
        SessionId id,
        ProjectionCacheIdentity identity,
        IReadOnlyDictionary<string, ProjectionCheckpointRow> rows,
        CancellationToken cancellation = default);

    /// <summary>Reads one session's cache record, or <see langword="null"/> when absent.</summary>
    ValueTask<ProjectionCacheRecord?> ReadAsync(SessionId id, CancellationToken cancellation = default);
}

/// <summary>Persisted projection cache: write-behind plus the cold-read ladder.</summary>
public interface ISessionProjectionCache
{
    /// <summary>用已验证的只读切片及其 durable 水位恢复投影；不重新读取或修复会话日志。</summary>
    ValueTask<ProjectionSnapshot> HydratePreparedAsync(ISession prepared, SessionSeqCursor durableEndSeq, CancellationToken cancellation = default);

    /// <summary>Writes one live session's checkpoint now.</summary>
    ValueTask WriteAsync(ISession session, CancellationToken cancellation = default);

    /// <summary>
    /// Reads a listing snapshot when the stored record's lifecycle matches
    /// <paramref name="header"/>. Zero durable I/O: checkpoint writes flush the log
    /// first, so a record can lag the log but never lead it. Every servable row
    /// counts; <c>AsOfSeq</c> is the lowest served row's sequence. Returns
    /// <see langword="null"/> when the record is absent, its lifecycle mismatches,
    /// or no row can be served.
    /// </summary>
    ValueTask<ProjectionSnapshot?> CachedSnapshotAsync(
        SessionHeader header,
        CancellationToken cancellation = default);

    /// <summary>
    /// Reads only the requested projection keys for a stored session under the same
    /// zero-I/O lifecycle match; each key serves independently when its row matches
    /// the registered state version and parses. <c>AsOfSeq</c> is the lowest served
    /// row's sequence. Returns <see langword="null"/> when the record is absent, its
    /// lifecycle mismatches, or no requested key can be served.
    /// </summary>
    ValueTask<ProjectionSnapshot?> CachedSnapshotAsync(
        SessionHeader header,
        IReadOnlyCollection<string> keys,
        CancellationToken cancellation = default);

    /// <summary>
    /// Reads only the title of a stored record written under an older format version
    /// for the same lifecycle (upstream <c>cachedPredecessorTitle</c>). Returns
    /// <see langword="null"/> when the record is absent, not a predecessor, or the
    /// title row cannot be served.
    /// </summary>
    ValueTask<ProjectionSnapshot?> CachedPredecessorTitleAsync(
        SessionHeader header,
        CancellationToken cancellation = default);

    /// <summary>
    /// Reads a listing snapshot when the stored record's lifecycle matches
    /// <paramref name="header"/>, or falls back to the predecessor title view in a single store read.
    /// </summary>
    async ValueTask<ProjectionSnapshot?> CachedListSnapshotAsync(
        SessionHeader header,
        CancellationToken cancellation = default)
        => await CachedSnapshotAsync(header, cancellation).ConfigureAwait(false)
            ?? await CachedPredecessorTitleAsync(header, cancellation).ConfigureAwait(false);

    /// <summary>
    /// 会话列表的冷读（上游 <c>cachedSnapshot(header, keys) ?? cachedPredecessorTitle(header)</c>）：
    /// lifecycle 匹配时只服务 <paramref name="keys"/>（通常是摘要键集），无可服务键时回退前代标题视图。
    /// 缺省实现分两次读取；运行时实现单次读取 store。
    /// </summary>
    async ValueTask<ProjectionSnapshot?> CachedListSnapshotAsync(
        SessionHeader header,
        IReadOnlyCollection<string> keys,
        CancellationToken cancellation = default)
        => await CachedSnapshotAsync(header, keys, cancellation).ConfigureAwait(false)
            ?? await CachedPredecessorTitleAsync(header, cancellation).ConfigureAwait(false);

    /// <summary>Cold-reads one persisted session via cache + persistence tail.</summary>
    ValueTask<ProjectionSnapshot> ColdSnapshotAsync(
        SessionId id,
        CancellationToken cancellation = default);
}
