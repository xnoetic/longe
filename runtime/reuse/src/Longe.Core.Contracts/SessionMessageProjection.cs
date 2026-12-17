using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// Result of folding one session log prefix: the ordered model-visible surface nodes
/// plus every message overridden by a message-projection event（dsh surface fold 的
/// <c>projectedMessages</c> 输出），以及该前缀的边界与 surface 代数（dsh
/// <c>SessionSurface.replaceGeneration</c>/<c>contentGeneration</c>）。
/// </summary>
public sealed class SurfaceFoldResult
{
    /// <summary>Creates one fold result without prefix boundary or generation facts.</summary>
    /// <param name="nodes">The immutable events currently visible on the model surface.</param>
    /// <param name="projectedMessages">Message overrides keyed by the surface node seq they reinterpret.</param>
    public SurfaceFoldResult(
        IReadOnlyList<SessionEvent> nodes,
        IReadOnlyDictionary<SessionSeq, ChatMessage> projectedMessages)
        : this(nodes, projectedMessages, default, 0, 0, 0)
    {
    }

    /// <summary>Creates one fold result for the prefix ending at <paramref name="nextOffset"/>.</summary>
    /// <param name="nodes">The immutable events currently visible on the model surface.</param>
    /// <param name="projectedMessages">Message overrides keyed by the surface node seq they reinterpret.</param>
    /// <param name="nextOffset">The exclusive boundary of the folded prefix.</param>
    /// <param name="revision">Count of committed surface transitions of any kind in the prefix.</param>
    /// <param name="replaceGeneration">Count of committed positional replacements in the prefix.</param>
    /// <param name="contentGeneration">Count of committed replacements and message projections in the prefix.</param>
    public SurfaceFoldResult(
        IReadOnlyList<SessionEvent> nodes,
        IReadOnlyDictionary<SessionSeq, ChatMessage> projectedMessages,
        SessionLogOffset nextOffset,
        long revision,
        long replaceGeneration,
        long contentGeneration)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(projectedMessages);
        ArgumentOutOfRangeException.ThrowIfNegative(revision);
        ArgumentOutOfRangeException.ThrowIfNegative(replaceGeneration);
        ArgumentOutOfRangeException.ThrowIfNegative(contentGeneration);
        Nodes = nodes;
        ProjectedMessages = projectedMessages;
        NextOffset = nextOffset;
        Revision = revision;
        ReplaceGeneration = replaceGeneration;
        ContentGeneration = contentGeneration;
    }

    /// <summary>Gets the immutable events currently visible on the model surface.</summary>
    public IReadOnlyList<SessionEvent> Nodes { get; }

    /// <summary>
    /// Gets the exclusive boundary of the folded prefix: the cut covers events
    /// <c>[0, NextOffset)</c>，节点与投影覆盖都只来自这一前缀。
    /// </summary>
    public SessionLogOffset NextOffset { get; }

    /// <summary>
    /// Gets the count of committed surface transitions of any kind（append、replace 与消息投影）。
    /// 两次读取之间计数不变即说明其间没有新的 surface 事件提交；catalog 注册变化后的重折叠
    /// 可以在计数不变时重新解释既有内容（例如替换了消息投影定义）。
    /// </summary>
    public long Revision { get; }

    /// <summary>Gets the count of committed positional replacements（dsh <c>replaceGeneration</c>）。</summary>
    public long ReplaceGeneration { get; }

    /// <summary>
    /// Gets the count of committed replacements and message projections（dsh
    /// <c>contentGeneration</c>）：它变化意味着既有 model-visible 内容被改写，而不只是尾部增长。
    /// </summary>
    public long ContentGeneration { get; }

    /// <summary>
    /// Gets message overrides contributed by projection events, keyed by the surface
    /// node seq they reinterpret. An entry wins over the node's descriptor-derived
    /// message; nodes replaced after their projection leave unreachable entries.
    /// 覆盖实例可能被增量维护的 surface 跨快照共享：只读使用，派生可修改的消息请经
    /// <see cref="SessionProjections.DeriveEventMessage"/> 取分离副本。
    /// </summary>
    public IReadOnlyDictionary<SessionSeq, ChatMessage> ProjectedMessages { get; }
}

/// <summary>
/// The boundary and generations of one maintained surface cut, read without detaching its nodes
/// or projection overrides（与同一时刻 <see cref="ISession.SnapshotSurface"/> 结果的同名字段相同）。
/// </summary>
/// <param name="NextOffset">The exclusive boundary of the folded prefix.</param>
/// <param name="Revision">Count of committed surface transitions of any kind in the prefix.</param>
/// <param name="ReplaceGeneration">Count of committed positional replacements in the prefix.</param>
/// <param name="ContentGeneration">Count of committed replacements and message projections in the prefix.</param>
public readonly record struct SurfaceGenerations(
    SessionLogOffset NextOffset,
    long Revision,
    long ReplaceGeneration,
    long ContentGeneration)
{
    /// <summary>Reads the generations carried by an already detached fold.</summary>
    /// <param name="surface">The detached fold.</param>
    /// <returns>The fold's boundary and generations.</returns>
    public static SurfaceGenerations Of(SurfaceFoldResult surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        return new(surface.NextOffset, surface.Revision, surface.ReplaceGeneration, surface.ContentGeneration);
    }
}

/// <summary>
/// Fold-time context handed to a <see cref="SessionMessageProjection"/>：当前
/// surface 节点、有界连续事件窗口与本次 fold 已累积的投影覆盖。
/// </summary>
public sealed class SessionMessageProjectionContext
{
    internal SessionMessageProjectionContext(
        IReadOnlyList<SessionSeq> nodes,
        IReadOnlyList<SessionEvent> events,
        IReadOnlyDictionary<SessionSeq, ChatMessage> messages,
        SessionLogOffset baseSeq = default,
        Func<SessionSeq, SessionEvent?>? currentNodeEvent = null)
    {
        Nodes = nodes;
        Events = events;
        Messages = messages;
        BaseSeq = baseSeq;
        _currentNodeEvent = currentNodeEvent;
    }

    private readonly Func<SessionSeq, SessionEvent?>? _currentNodeEvent;

    /// <summary>Gets the current ordered surface node seqs, before the event being projected.</summary>
    public IReadOnlyList<SessionSeq> Nodes { get; }

    /// <summary>
    /// 获取从 <see cref="BaseSeq"/> 开始的连续日志窗口，满足
    /// <c>Events[i].Seq == BaseSeq + i</c>，窗口内节点按 <c>seq - BaseSeq</c> 索引。
    /// 位于被投影事件及其之后的条目不是已提交输入（dsh <c>SessionMessageProjectionContext.events</c>）：
    /// 增量追加只传入已提交前缀，完整折叠传入整段日志，投影不得依赖二者的差别。
    /// </summary>
    public IReadOnlyList<SessionEvent> Events { get; }

    /// <summary>窗口首条事件的绝对位置；窗口可以从非零 seq 开始。</summary>
    public SessionLogOffset BaseSeq { get; }

    /// <summary>读取仍为当前 surface 节点但位于连续历史窗口之外的事件。</summary>
    /// <param name="seq">目标节点的绝对事件序号。</param>
    /// <returns>当前节点事件；不是当前节点时返回 <see langword="null"/>。</returns>
    public SessionEvent? CurrentNodeEvent(SessionSeq seq) => _currentNodeEvent?.Invoke(seq);

    /// <summary>
    /// Gets projection overrides already produced by earlier events in this same fold.
    /// 读取目标节点当前有效消息必须先查本映射，再回落到节点 durable payload 的
    /// 描述符派生（上游 <c>context.messages.get(seq) ?? base</c> 同语义），因此同一
    /// 节点上的第二次投影看到的是第一次投影的输出。
    /// </summary>
    public IReadOnlyDictionary<SessionSeq, ChatMessage> Messages { get; }
}

/// <summary>
/// Plugin-owned interpreter for an event type declared with
/// <see cref="SessionEventType.RequiresMessageProjection"/>：事件不进入 surface
/// 节点列表，而是在 fold 时改写一个或多个当前节点的有效消息。durable 日志不变，
/// 卸载注册后再次 fold 到该类型即失败关闭。
/// </summary>
public abstract class SessionMessageProjection
{
    /// <summary>绑定到指定事件描述符创建消息投影。</summary>
    /// <param name="descriptor">该投影所解释的事件描述符。</param>
    protected SessionMessageProjection(SessionEventType descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        Descriptor = descriptor;
    }

    /// <summary>获取该投影所绑定的会话事件描述符。</summary>
    public SessionEventType Descriptor { get; }

    /// <summary>获取该投影所解释的事件类型名称。</summary>
    public string Type => Descriptor.Name;

    /// <summary>
    /// Computes the message overrides contributed by one event of <see cref="Type"/>.
    /// </summary>
    /// <param name="sessionEvent">The projection event being folded.</param>
    /// <param name="context">The fold state at the moment this event is reached.</param>
    /// <returns>
    /// Override messages keyed by target surface node seq; empty when the event
    /// changes nothing. Every key must name a seq in
    /// <see cref="SessionMessageProjectionContext.Nodes"/>；指向非当前节点的覆盖
    /// 会让 fold 失败关闭。
    /// </returns>
    public abstract IReadOnlyDictionary<SessionSeq, ChatMessage> Project(
        SessionEvent sessionEvent,
        SessionMessageProjectionContext context);
}
