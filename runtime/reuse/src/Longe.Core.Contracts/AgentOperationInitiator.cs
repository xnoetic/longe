namespace Longe.Core;

/// <summary>由 Agent runtime 捕获的 exact activity completion fence。</summary>
internal sealed class AgentActivityFence(Task completion)
{
    /// <summary>等待捕获时运行的 exact activity settle，不跟随后续 activity。</summary>
    internal ValueTask WaitAsync() => new(completion);
}

/// <summary>仅供受控 runtime consumer 取消并捕获 exact live Agent activity。</summary>
internal interface IAgentActivityController
{
    /// <summary>
    /// 保留 inbox，取消调用时的 exact live activity，并返回只绑定该 activity 的 completion fence；
    /// idle 时返回 <see langword="null"/>。
    /// </summary>
    ValueTask<AgentActivityFence?> CancelCurrentActivityAsync(AgentCancelCause cause);
}

/// <summary>
/// 当前 async operation 的 exact Agent 发起者。只读视图不可由模型参数或外部 service
/// 伪造；AgentLoop 是唯一绑定 authority，后台 driver 可显式 suppress 继承值。
/// </summary>
public static class AgentOperationInitiator
{
    private sealed class Frame(IAgent? agent, Frame? parent, AgentDispatchSnapshot? dispatch = null)
    {
        public IAgent? Agent { get; } = agent;
        public Frame? Parent { get; } = parent;
        public AgentDispatchSnapshot? Dispatch { get; } = dispatch;
    }

    private sealed class Restore(Frame frame, Frame? parent) : IDisposable
    {
        private Frame? _frame = frame;

        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref _frame, null);
            if (owned is null)
            {
                return;
            }
            if (!ReferenceEquals(CurrentFrame.Value, owned))
            {
                throw new InvalidOperationException("Agent operation initiators must be disposed in LIFO order.");
            }
            CurrentFrame.Value = parent;
        }
    }

    private static readonly AsyncLocal<Frame?> CurrentFrame = new();

    /// <summary>当前 exact Agent；host/background operation 返回 null。</summary>
    public static IAgent? Current => CurrentFrame.Value?.Agent;

    /// <summary>当前实际入 step 的 exact Agent/Scope 与来源快照；宿主调用或未进入 step 时为 null，不读取事件历史。</summary>
    public static AgentDispatchSnapshot? CurrentDispatch => CurrentFrame.Value?.Dispatch;

    internal static IDisposable BindDispatch(IAgent agent, AgentPipelineScope scope, IReadOnlyList<UserMessageEventData> messages)
    {
        if (!ReferenceEquals(Current, agent)) throw new InvalidOperationException("Dispatch must belong to the current exact Agent.");
        var parent = CurrentFrame.Value;
        var frame = new Frame(agent, parent, new AgentDispatchSnapshot(agent, scope, messages));
        CurrentFrame.Value = frame;
        return new Restore(frame, parent);
    }

    /// <summary>
    /// 仅供 Agent runtime 与受控后台 driver 清空当前 async flow 继承的 initiator；
    /// model-facing consumer 不获得该 authority。
    /// </summary>
    /// <returns>恢复前值的 LIFO token。</returns>
    internal static IDisposable Suppress()
        => Push(agent: null);

    internal static IDisposable Bind(IAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return Push(agent);
    }

    private static IDisposable Push(IAgent? agent)
    {
        var parent = CurrentFrame.Value;
        var frame = new Frame(agent, parent);
        CurrentFrame.Value = frame;
        return new Restore(frame, parent);
    }
}

/// <summary>一个实际执行 step 的不可变来源视图；仅 AgentLoop 可以绑定，不接受模型自报的身份。</summary>
public sealed class AgentDispatchSnapshot
{
    private readonly IReadOnlyList<UserMessageEventData> _messages;
    internal AgentDispatchSnapshot(IAgent agent, AgentPipelineScope scope, IReadOnlyList<UserMessageEventData> messages)
    {
        if (!ReferenceEquals(scope.Session, agent.Session) || !ReferenceEquals(scope.Owner, agent.Owner))
            throw new InvalidOperationException("Dispatch scope must carry the exact Agent Session and Owner.");
        Agent = agent; Scope = scope; _messages = Copy(messages);
    }
    /// <summary>当前实际运行的 exact Agent publication。</summary>
    public IAgent Agent { get; }
    /// <summary>该 step 保留的真实 pipeline scope；不随后续 rebind 改变。</summary>
    public AgentPipelineScope Scope { get; }
    /// <summary>该 Agent 的 exact Session。</summary>
    public ISession Session => Agent.Session;
    /// <summary>该 Agent 的 exact runtime Owner token。</summary>
    public AgentOwnerToken Owner => Agent.Owner;
    /// <summary>已入本 turn 的 detached 来源记录；每次读取得到独立消息快照。</summary>
    public IReadOnlyList<UserMessageEventData> Messages => Copy(_messages);
    private static IReadOnlyList<UserMessageEventData> Copy(IEnumerable<UserMessageEventData> messages)
        => Array.AsReadOnly(messages.Select(message => new UserMessageEventData(message.MaterializeMessage(), message.Source,
            message.Attachments, message.Provenance, message.MessageId, message.Identity, message.Files)).ToArray());
}
