using Longe.Core;

namespace Longe.TestSupport;

/// <summary>仅由测试按需覆写行为；未实现的 Agent 操作明确拒绝。</summary>
internal abstract class FakeAgentBase(string? unsupportedAttachmentsMessage = null) : IAgent
{
    public virtual SessionId Id => throw new NotSupportedException();

    public virtual AgentOwnerToken Owner => throw new NotSupportedException();

    public virtual AgentOptions Options => throw new NotSupportedException();

    public virtual ISession Session => throw new NotSupportedException();

    public virtual IInbox Inbox => throw new NotSupportedException();

    public virtual AgentStatus Status => throw new NotSupportedException();

    public virtual ValueTask<IAgentPipelineSnapshot> AcquirePipelineAsync(CancellationToken cancellation = default)
        => throw new NotSupportedException("pipeline snapshots are not supported by this agent");

    public virtual ValueTask<string> SendAsync(string input, CancellationToken cancellation = default)
        => throw new NotSupportedException();

    public virtual ValueTask<string> SendAsync(
        string input,
        IReadOnlyList<MessageAttachment>? attachments,
        CancellationToken cancellation = default)
        => throw (unsupportedAttachmentsMessage is null
            ? new NotSupportedException()
            : new NotSupportedException(unsupportedAttachmentsMessage));

    public virtual ValueTask<string> SendAsync(InboxMessage message, CancellationToken cancellation = default)
        => throw new NotSupportedException();

    public virtual ValueTask FollowupAsync(InboxMessage message) => throw new NotSupportedException();

    public virtual ValueTask<bool> TryFollowupWhenIdleAsync(Func<InboxMessage?> prepare, Func<ValueTask> accepted)
        => throw new NotSupportedException("maintenance admission is not supported by this agent");

    public virtual ValueTask SteerAsync(InboxMessage message) => throw new NotSupportedException();

    public virtual ValueTask InjectAsync(InboxMessage message) => throw new NotSupportedException();

    public virtual ValueTask<AgentDeliveryOutcome> DeliverAsync(
        InboxMessage message,
        AgentWakeBudget? idleWakeBudget = null)
        => throw new NotSupportedException();

    public virtual ValueTask CancelAsync(AgentCancelCause cause, CancelOptions? options = null)
        => throw new NotSupportedException();

    public virtual ValueTask WhenIdleAsync() => throw new NotSupportedException();

    public virtual ValueTask SelectModelAsync(ModelSelection selection)
        => throw new NotSupportedException("model selection is not supported by this agent");

    public virtual ValueTask<InboxAdmissionRecord> AdmitDurableAsync(
        InboxMessage message,
        Func<CancellationToken, ValueTask> confirmDurable,
        CancellationToken cancellation = default)
        => throw new NotSupportedException("durable session admission is not supported by this agent");
}
