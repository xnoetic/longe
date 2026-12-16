namespace Longe.Core;

/// <summary>Agent-owned projection of durable <c>agent/inbox/spliced</c> events.</summary>
public interface IInbox
{
    /// <summary>Gets an immutable snapshot of prompts awaiting individual turns.</summary>
    /// <remarks>Each access returns a detached list; later mutations do not change an earlier snapshot.</remarks>
    IReadOnlyList<InboxMessage> NextTurn { get; }

    /// <summary>Gets an immutable snapshot of input awaiting the next step boundary.</summary>
    /// <remarks>Each access returns a detached list; later mutations do not change an earlier snapshot.</remarks>
    IReadOnlyList<InboxMessage> NextStep { get; }

    /// <summary>Gets whether either pending-message list contains work.</summary>
    bool HasPending { get; }

    /// <summary>Appends one message and durably records the insertion.</summary>
    /// <param name="target">Pending list to extend.</param>
    /// <param name="message">Message to append.</param>
    ValueTask AppendAsync(InboxTarget target, InboxMessage message);

    /// <summary>Prepends one message and durably records the insertion.</summary>
    /// <param name="target">Pending list to extend.</param>
    /// <param name="message">Message to prepend.</param>
    ValueTask PrependAsync(InboxTarget target, InboxMessage message);

    /// <summary>Replaces one pending message in place, possibly changing its identity.</summary>
    /// <param name="messageId">Identity of the pending message to replace.</param>
    /// <param name="newMessage">Replacement message.</param>
    /// <returns>Whether the message was still pending.</returns>
    ValueTask<bool> ReplaceAsync(string messageId, InboxMessage newMessage);

    /// <summary>Removes one pending message and durably records its cancellation.</summary>
    /// <param name="messageId">Identity of the pending message to remove.</param>
    /// <returns>Whether the message was still pending.</returns>
    ValueTask<bool> RemoveAsync(string messageId);

    /// <summary>在同一个 inbox mutation gate 中将尚未 claim 的 queued item 移到 next-step。</summary>
    /// <param name="messageId">仍 pending 的消息 identity。</param>
    /// <returns>只有消息仍在 next-turn 时返回 true；不发出 discarded 通知。</returns>
    ValueTask<bool> MoveToNextStepAsync(string messageId)
        => throw new NotSupportedException("atomic queue steering is not supported by this inbox");

    /// <summary>Durably cancels all pending input, clearing next-step before next-turn.</summary>
    ValueTask ClearAsync();

    /// <summary>
    /// Applies standard splice semantics and durably records the normalized result.
    /// The durable event commits before the live projection mutates.
    /// </summary>
    /// <param name="target">Pending list to mutate.</param>
    /// <param name="start">Splice position.</param>
    /// <param name="deleteCount">Maximum number of messages to remove.</param>
    /// <param name="inserted">Messages to insert at the resolved position.</param>
    /// <returns>Messages removed by the splice.</returns>
    ValueTask<IReadOnlyList<InboxMessage>> SpliceAsync(
        InboxTarget target,
        int start,
        int deleteCount,
        IReadOnlyList<InboxMessage> inserted);

    /// <summary>
    /// Removes and returns the complete batch proposed for one step.
    /// The durable splices are pure deletions; claimed notifications follow.
    /// </summary>
    /// <param name="target">Whether this boundary also consumes one queued turn.</param>
    /// <param name="turn">Turn that will own the claimed batch.</param>
    /// <returns>Next-step input followed by the queued turn, when requested.</returns>
    ValueTask<IReadOnlyList<InboxMessage>> ClaimAsync(InboxTarget target, long turn);

    /// <summary>
    /// durable 准入（#652）：在同一个 inbox 准入串行区（mutation gate）内完成
    /// 去重检查、入队与 payload 关联——admissionKey、payloadHash 与消息落入同一条
    /// <c>agent/inbox/spliced</c> 原子事件，随后仍在串行区内等待
    /// <paramref name="confirmDurable"/> 的持久化确认（如 Coordinator flush ACK）。
    /// gate 未释放前未确认的准入不可能被既有活跃回合 claim。
    /// </summary>
    /// <remarks>
    /// 同 key + 同 payloadHash 幂等返回既有记录（含已消费/已取消结算）；同 key 不同
    /// payloadHash 原样返回既有记录由调用方裁决冲突。<paramref name="confirmDurable"/>
    /// 失败时拒绝 ACK 并将该未确认准入隔离（durable 取消 splice + 进程内 Isolated
    /// 标记），之后同 key 命中 Isolated 记录。
    /// </remarks>
    /// <param name="message">携带 <see cref="InboxMessage.Admission"/> 的待投递消息。</param>
    /// <param name="confirmDurable">持久化确认回调；在准入串行区内执行。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>新写入或去重命中的准入记录。</returns>
    ValueTask<InboxAdmissionResult> AdmitAsync(
        InboxMessage message,
        Func<CancellationToken, ValueTask> confirmDurable,
        CancellationToken cancellation = default)
        => throw new NotSupportedException("durable admission is not supported by this inbox");

    /// <summary>
    /// 按准入凭证键读取 inbox 投影中的结算记录（#664）。只读投影，不落盘、不投递：
    /// ACK 丢失后的收据查询/物化走这里，重复投递仍走 <see cref="AdmitAsync"/> 去重路径。
    /// </summary>
    /// <param name="key">准入凭证键。</param>
    /// <returns>投影中的结算记录；本会话日志没有该 key 的准入事实时为 <see langword="null"/>。</returns>
    InboxAdmissionRecord? TryGetAdmission(string key)
        => throw new NotSupportedException("durable admission lookup is not supported by this inbox");
}
