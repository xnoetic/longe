using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>An append-only event log for one agent conversation.</summary>
public interface ISession
{
    /// <summary>Gets the durable identity of this session.</summary>
    SessionId Id { get; }

    /// <summary>Gets the exact immutable header authoritative for this session lifecycle.</summary>
    SessionHeader Header { get; }

    /// <summary>Gets the working-directory service available in this session's composition.</summary>
    IWorkingDirectoryService? WorkingDirectory => null;

    /// <summary>
    /// Gets the exclusive tail boundary of the event log: the log length, which is also
    /// the position the next append will occupy. It never names one existing event.
    /// </summary>
    SessionLogOffset NextOffset { get; }

    /// <summary>
    /// 异步读取固定尾界内的连续历史页；首次调用可省略 <paramref name="upperBound"/>，
    /// 返回页会给出稳定的 <see cref="SessionEventHistoryPage.UpperBound"/>。
    /// 持久会话从权威 store 与未持久化尾部读取，非持久会话从内存读取。
    /// </summary>
    /// <param name="from">页的包含起点。</param>
    /// <param name="count">最多返回的事件数。</param>
    /// <param name="upperBound">之前页面返回的固定排他尾界；初次读取时省略。</param>
    /// <param name="cancellation">读取取消信号。</param>
    /// <returns>连续事件页与下一页边界。</returns>
    ValueTask<SessionEventHistoryPage> ReadEventsAsync(
        SessionLogOffset from,
        int count,
        SessionLogOffset? upperBound = null,
        CancellationToken cancellation = default)
        => ValueTask.FromException<SessionEventHistoryPage>(
            new NotSupportedException("This session does not provide asynchronous history reads."));

    /// <summary>
    /// Gets an immutable full-log snapshot in sequence order. The exact instance is
    /// reused until the next append; previously returned snapshots stay stable.
    /// </summary>
    /// <remarks>
    /// #244（dsh 2026-09-09 决策）已废弃对 Session 事件历史的同步任意位置读取：热路径读
    /// projection state 或 <see cref="DeriveMessages"/>；显式历史读取走
    /// <c>SessionObservationReader</c> 租约或 <c>ISessionEventStore</c> 分页读。
    /// 禁止新增调用点；存量调用点持逐行 waiver 直到迁移完成。
    /// </remarks>
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    IReadOnlyList<SessionEvent> Events { get; }

    /// <summary>Reads the immutable event stored at one exact existing position.</summary>
    /// <param name="seq">The event position to look up.</param>
    /// <returns>The exact event, or <see langword="null"/> when the log has no such position.</returns>
    /// <remarks>
    /// This is an O(1) read over the hot in-memory log owned by this Session.
    /// 废弃策略与 <see cref="Events"/> 相同（#244）：单个旧事件同样可能不在内存中。
    /// </remarks>
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    SessionEvent? EventAt(SessionSeq seq);

    /// <summary>
    /// Materializes an immutable snapshot of the half-open event range
    /// <c>[from, toExclusive)</c>. A full-current-log call reuses one exact immutable
    /// instance until the next append; partial ranges return fresh immutable snapshots. Both bounds
    /// clamp to the current log length like an array slice: an inverted or
    /// past-the-end range yields an empty snapshot instead of failing.
    /// </summary>
    /// <param name="from">The inclusive first boundary of the range.</param>
    /// <param name="toExclusive">The exclusive end boundary, or the current log length when omitted.</param>
    /// <returns>Events of the requested range in sequence order.</returns>
    /// <remarks>废弃策略与 <see cref="Events"/> 相同（#244）：区间读取不消除存储依赖。</remarks>
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    IReadOnlyList<SessionEvent> SnapshotEvents(SessionLogOffset from, SessionLogOffset? toExclusive = null);

    /// <summary>
    /// Gets this Session's events after its fork-inherited prefix, in log order.
    /// </summary>
    /// <remarks>
    /// The cut is the header's <see cref="SessionHeader.InheritedEventCount"/>.
    /// 废弃策略与 <see cref="Events"/> 相同（#244）：边界判定请用未废弃的
    /// <see cref="IsOwnSeq"/>；确实需要继承前缀之后完整序列的读取（如 fork）属于
    /// 显式存储读取。
    /// </remarks>
    [Obsolete(SessionReadDeprecations.SynchronousEventReads)]
    IReadOnlyList<SessionEvent> OwnEvents();

    /// <summary>Tests whether one existing event position is outside the fork-inherited prefix.</summary>
    /// <param name="seq">The event position to test.</param>
    /// <returns><see langword="true"/> only when the position belongs to this Session.</returns>
    bool IsOwnSeq(SessionSeq seq);

    /// <summary>
    /// Appends one typed event after snapshotting its payload. Completion means the event is committed
    /// and every observer has been invoked; asynchronous observer work may still be running.
    /// Observer failures are contained by the event bus and do not roll back the committed event.
    /// </summary>
    /// <typeparam name="T">The event payload type.</typeparam>
    /// <param name="type">The registered event descriptor.</param>
    /// <param name="data">The event payload to snapshot.</param>
    /// <param name="metadata">Optional ignorable and surface metadata.</param>
    /// <returns>The committed event after observer invocation starts in registration order.</returns>
    /// <remarks>
    /// Once committed, observer failures are reported through the host error path and do not make
    /// this operation appear uncommitted. An observer cannot append to this same session reentrantly.
    /// 实现 <see cref="ISessionPublicationGate"/> 的 Session 进入发布后，在 <c>session/created</c>
    /// 派发完成之前与退出发布之后以 <see cref="SessionWriteRejectedException"/> 拒绝追加，日志不变。
    /// </remarks>
    ValueTask<SessionEvent> AppendAsync<T>(
        SessionEventType<T> type,
        T data,
        SessionEventMetadata? metadata = null);

    /// <summary>
    /// 原子、有序地追加一组连续事件（dsh #7933）：先按提交顺序校验全部成员（含 surface 接纳），
    /// 任一成员失败则日志与 surface 都不变；全部提交后才按顺序逐条发布给观察者，观察者看到的
    /// 日志与 surface 已包含整批。空批不写任何事件，但不可写的 Session 仍拒绝。日志格式不变：
    /// 每个成员仍是一条普通事件。
    /// </summary>
    /// <param name="inputs">按提交顺序排列的成员。</param>
    /// <returns>同序的已提交事件。</returns>
    ValueTask<IReadOnlyList<SessionEvent>> AppendAsync(IReadOnlyList<SessionEventInput> inputs)
        => throw new NotSupportedException("This session does not support atomic batch append.");

    /// <summary>
    /// Appends one typed event only when <paramref name="condition"/> accepts the latest event log
    /// while holding this Session's append serialization gate.
    /// </summary>
    /// <typeparam name="T">The event payload type.</typeparam>
    /// <param name="type">The registered event descriptor.</param>
    /// <param name="data">The event payload to snapshot.</param>
    /// <param name="condition">
    /// A synchronous condition evaluated under the append gate, before sequence allocation and
    /// commit, against an immutable current-log snapshot.
    /// </param>
    /// <param name="metadata">Optional ignorable and surface metadata.</param>
    /// <param name="cancellation">Cancellation checked inside the append gate before the condition.</param>
    /// <returns>The committed event, or <see langword="null"/> when the condition rejects it.</returns>
    /// <remarks>
    /// The condition must not append to this Session. Once it returns <see langword="true"/>, that
    /// decision is the append linearization point: no other append can commit before this event.
    /// </remarks>
    [Obsolete("使用 TryAppendAsync 的水位与投影状态条件，不再向条件暴露完整历史。")]
    ValueTask<SessionEvent?> AppendIfAsync<T>(
        SessionEventType<T> type,
        T data,
        Func<IReadOnlyList<SessionEvent>, bool> condition,
        SessionEventMetadata? metadata = null,
        CancellationToken cancellation = default);

    /// <summary>
    /// 在追加串行门内核对预期尾部与已维护的投影状态，再原子提交事件。
    /// 条件不得追加事件或执行 I/O；返回空值表示水位或条件已失效。
    /// </summary>
    /// <typeparam name="T">事件载荷类型。</typeparam>
    /// <param name="type">已注册事件描述符。</param>
    /// <param name="data">待快照的载荷。</param>
    /// <param name="expectedNextOffset">可选的乐观并发尾部水位。</param>
    /// <param name="condition">可选的同步投影状态守卫，在追加门内执行。</param>
    /// <param name="metadata">可选 surface 元数据。</param>
    /// <param name="cancellation">进入追加门时检查的取消信号。</param>
    ValueTask<SessionEvent?> TryAppendAsync<T>(
        SessionEventType<T> type,
        T data,
        SessionLogOffset? expectedNextOffset = null,
        Func<bool>? condition = null,
        SessionEventMetadata? metadata = null,
        CancellationToken cancellation = default);

    /// <summary>Projects a detached model-message history from the current event log.</summary>
    /// <returns>Messages in their current model-visible order.</returns>
    /// <remarks>
    /// 读取维护中的 surface（见 <see cref="SnapshotSurface"/>），代价与当前节点数成正比，
    /// 与日志长度无关。每次调用返回新的列表与消息对象：普通节点从 durable 载荷新鲜反序列化；
    /// 消息投影覆盖的节点复制 <c>Contents</c> 列表与 <c>AdditionalProperties</c>，内容项与
    /// session 维护的 fold 共享（dsh 返回共享的深冻结消息），只读使用。
    /// </remarks>
    IReadOnlyList<ChatMessage> DeriveMessages();

    /// <summary>
    /// Captures the maintained model-visible surface as one immutable cut（dsh
    /// <c>session.surface</c>）：当前节点、同一 fold 的消息投影覆盖、被折叠前缀的边界，
    /// 以及 surface 代数。
    /// </summary>
    /// <returns>
    /// A detached fold whose <see cref="SurfaceFoldResult.NextOffset"/> equals the log length
    /// at the moment of capture. Node events are the committed immutable envelopes.
    /// </returns>
    /// <remarks>
    /// 这是 #244 迁移后的热路径读取：session 在每次追加时增量推进同一 fold 并用它校验候选，
    /// 读取只复制当前节点表，不重放历史。消息投影注册变化后首次读取会按当前注册重折叠一次
    /// 已提交日志；缺失投影时与完整折叠同样失败关闭。
    /// <see cref="SurfaceFoldResult.ProjectedMessages"/> 的值是 session 维护中的覆盖实例，跨快照共享、
    /// 不得改写；需要可修改的消息时经 <see cref="SessionProjections.DeriveEventMessage"/> 取分离副本。
    /// </remarks>
    SurfaceFoldResult SnapshotSurface();

    /// <summary>
    /// Reads the boundary and generations of the maintained surface without detaching nodes or
    /// projection overrides：结果与同一时刻 <see cref="SnapshotSurface"/> 的
    /// <see cref="SurfaceFoldResult.NextOffset"/>、<see cref="SurfaceFoldResult.Revision"/>、
    /// <see cref="SurfaceFoldResult.ReplaceGeneration"/> 与 <see cref="SurfaceFoldResult.ContentGeneration"/>
    /// 相同，注册变化后的重折叠与失败关闭也相同。只需要代数的热路径用它代替整份快照。
    /// </summary>
    /// <returns>The current surface boundary and generations.</returns>
    SurfaceGenerations ReadSurfaceGenerations() => SurfaceGenerations.Of(SnapshotSurface());

    /// <summary>
    /// Gets whether the maintained surface currently has a node of event type
    /// <paramref name="type"/>，与 <c>SnapshotSurface().Nodes.Any(node =&gt; node.Type == type.Name)</c>
    /// 等价，但不复制节点表与投影覆盖。
    /// </summary>
    /// <param name="type">The event descriptor whose name selects matching nodes.</param>
    /// <returns><see langword="true"/> when at least one current surface node has that type.</returns>
    bool ContainsSurfaceNode(SessionEventType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        foreach (var node in SnapshotSurface().Nodes)
        {
            if (string.Equals(node.Type, type.Name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the latest committed event of <paramref name="type"/>, or <see langword="null"/>
    /// before the first one（dsh <c>session.requestHeader()</c>/<c>requestContext()</c> 的维护型
    /// 等价物，按事件名索引）。
    /// </summary>
    /// <param name="type">The event descriptor whose name selects the index entry.</param>
    /// <returns>The exact committed envelope most recently appended under that name.</returns>
    /// <remarks>索引随追加 O(1) 推进，读取不扫描历史。</remarks>
    SessionEvent? LatestEvent(SessionEventType type);

    /// <summary>读取指定事件类型在会话生命周期中的累计数量，不受原始事件释放影响。</summary>
    /// <param name="type">事件描述符。</param>
    /// <returns>该事件类型已提交的事实数量。</returns>
    long CountEvents(SessionEventType type)
        => throw new NotSupportedException("This session does not maintain event-type counts.");

    /// <summary>按对象引用确认事件是否由此会话作为确切事实提交。</summary>
    /// <param name="item">待验证的原始事件对象。</param>
    /// <returns>该对象确由此会话提交时为 <see langword="true"/>。</returns>
    bool ContainsExactEvent(SessionEvent item) => false;

    /// <summary>
    /// Returns the declaration-series tool history for the next model request
    /// （dsh <c>session.toolHistory()</c>）：baseline 声明加上本 series 内
    /// developer/message 记录的增量。
    /// </summary>
    /// <returns>An immutable snapshot; 历史不完整时回落为 <c>{tools: active, updates: []}</c>。</returns>
    /// <remarks>增量 fold 随追加 O(1) 推进，读取不扫描历史。</remarks>
    ToolHistory ToolHistory();
}

/// <summary>
/// #244（dsh 2026-09-09 deprecate-synchronous-session-event-reads）共享的废弃文案。
/// 同步任意位置读取要求完整事件序列常驻内存，与存储方向冲突；该决策只约束 API 使用，
/// 当前实现仍保留完整内存序列。
/// </summary>
public static class SessionReadDeprecations
{
    /// <summary>
    /// 同步 Session 事件读取的统一废弃说明：热路径用 projection state 或未废弃成员，
    /// 显式历史读取走观察租约或分页存储读取；新增调用点（含等价包装）一律禁止。
    /// </summary>
    public const string SynchronousEventReads =
        "Synchronous Session event reads are deprecated (#244): read projection state or " +
        "DeriveMessages()/IsOwnSeq on hot paths; use SessionObservationReader leases or paged " +
        "ISessionEventStore reads for explicit history. New call sites are prohibited.";
}

/// <summary>
/// One-time unpublished-session seam used to install an authoritative header before publication.
/// Implementations must never replace an already-authoritative mismatched header.
/// </summary>
public interface ISessionHeaderFinalizer
{
    /// <summary>
    /// Gets the immutable inherited-prefix boundary captured at construction before the complete
    /// header is finalized, or <see langword="null"/> when no seed boundary was supplied.
    /// </summary>
    SessionLogOffset? PendingInheritedEventCount { get; }

    /// <summary>
    /// Gets the per-session working directory requested at creation (dsh session.create 的
    /// cwd 语义），或 <see langword="null"/> 时由 composition 默认 cwd 兜底。header mint
    /// 权威在 finalize 时消费它；mint 之后以 durable header 为准。
    /// </summary>
    string? RequestedCwd => null;

    /// <summary>创建事务要求 mint 的 immutable 子代理来源。</summary>
    SessionSubagentOrigin? RequestedSubagentOrigin => null;

    /// <summary>
    /// Gets whether consumers must wait for an external lifecycle authority to finalize the header
    /// instead of lazily minting a non-durable one.
    /// </summary>
    bool IsHeaderFinalizationDeferred { get; }

    /// <summary>Gets whether this exact session already owns its final immutable header.</summary>
    bool IsHeaderFinalized { get; }

    /// <summary>
    /// Installs <paramref name="header"/> once, or returns the existing exact header when it
    /// already carries the same immutable identity.
    /// </summary>
    /// <param name="header">The authoritative header for this exact session lifecycle.</param>
    /// <returns>The exact header instance retained by the session.</returns>
    /// <exception cref="InvalidOperationException">
    /// The session already owns a different immutable header.
    /// </exception>
    SessionHeader FinalizeHeader(SessionHeader header);
}
