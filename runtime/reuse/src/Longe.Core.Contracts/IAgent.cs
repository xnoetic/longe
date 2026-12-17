namespace Longe.Core;

/// <summary>Public live-Agent handle: inbox, driver control, and one owned send.</summary>
public interface IAgent
{
    /// <summary>Gets the single identity shared with <see cref="Session"/>.</summary>
    SessionId Id { get; }

    /// <summary>Gets the opaque resource authority for this exact live publication.</summary>
    AgentOwnerToken Owner { get; }

    /// <summary>Gets the provider route and model this Agent's requests use.</summary>
    AgentOptions Options { get; }

    /// <summary>Gets the live session this Agent drives.</summary>
    ISession Session { get; }

    /// <summary>Gets the Agent-owned projection of durable pending work.</summary>
    IInbox Inbox { get; }

    /// <summary>Gets the current lifecycle state, mirrored on every <c>agent/status</c> transition.</summary>
    AgentStatus Status { get; }

    /// <summary>
    /// 保留当前 pipeline 调用快照，覆盖使用其作用域的整个操作。已取得的快照不随
    /// rebind 改变；只保留 pipeline generation，不代替 registry 的 live publication 校验。
    /// </summary>
    /// <param name="cancellation">取消获取快照的等待。</param>
    /// <returns>由调用方异步释放的 exact 快照。</returns>
    ValueTask<IAgentPipelineSnapshot> AcquirePipelineAsync(CancellationToken cancellation = default)
        => throw new NotSupportedException("pipeline snapshots are not supported by this agent");

    /// <summary>Runs one owned follow-up turn and returns the final assistant text.</summary>
    /// <param name="input">The user input queued as the sole ordinary message of its turn.</param>
    /// <param name="cancellation">Cancellation for this owned send.</param>
    /// <returns>The final assistant text, or empty when the claimed batch is rejected or empty.</returns>
    ValueTask<string> SendAsync(string input, CancellationToken cancellation = default);

    /// <summary>
    /// 带来源端标注的 <see cref="SendAsync(string, CancellationToken)"/>（#579）：
    /// 默认实现把 <paramref name="surface"/> 编进 user source 再委托消息级发送，
    /// 现有实现者无需改造。
    /// </summary>
    /// <param name="input">作为该 turn 唯一普通消息入队的用户输入。</param>
    /// <param name="surface">来源端标识（<c>web</c>/<c>desktop</c>/<c>cli</c>/<c>sdk</c>/<c>acp</c>/渠道名）。</param>
    /// <param name="cancellation">本次 owned send 的取消。</param>
    /// <returns>最终 assistant 文本；claimed 批被拒或为空时为空串。</returns>
    async ValueTask<string> SendAsync(string input, string surface, CancellationToken cancellation = default)
        => await SendAsync(InboxMessage.FromUserText(input, surface: surface), cancellation).ConfigureAwait(false);

    /// <summary>
    /// Sends user input carrying admitted image attachment references. The host admits the
    /// whole batch through the composed attachment store first (see
    /// <c>AgentImageAdmission</c>); exactly one refs-only user message is published, so
    /// admission failure or cancellation never produces a partial message.
    /// </summary>
    ValueTask<string> SendAsync(
        string input,
        IReadOnlyList<MessageAttachment>? attachments,
        CancellationToken cancellation = default);

    /// <summary>
    /// 带来源端标注的附件版发送（#579）：默认实现把 surface 编进消息再委托。
    /// </summary>
    /// <param name="input">用户输入文本。</param>
    /// <param name="attachments">已准入的引用块。</param>
    /// <param name="surface">来源端标识。</param>
    /// <param name="cancellation">本次 owned send 的取消。</param>
    /// <returns>最终 assistant 文本。</returns>
    async ValueTask<string> SendAsync(
        string input,
        IReadOnlyList<MessageAttachment>? attachments,
        string surface,
        CancellationToken cancellation = default)
        => await SendAsync(InboxMessage.FromUserText(input, attachments, surface), cancellation).ConfigureAwait(false);

    /// <summary>
    /// Runs one owned follow-up turn from a complete user message, preserving its durable
    /// text blocks and admitted attachment references.
    /// </summary>
    /// <param name="message">The identified user message queued as the sole ordinary message of its turn.</param>
    /// <param name="cancellation">Cancellation for this owned send.</param>
    /// <returns>The final assistant text, or empty when the claimed batch is rejected or empty.</returns>
    ValueTask<string> SendAsync(
        InboxMessage message,
        CancellationToken cancellation = default);

    /// <summary>Queues an ordinary follow-up turn and wakes the driver.</summary>
    /// <param name="message">Identified prompt content.</param>
    ValueTask FollowupAsync(InboxMessage message);

    /// <summary>
    /// 在 phase authority 下尝试准入一次 idle maintenance followup。已有活动或正在提交的
    /// 输入优先：返回 false 且不调用回调，不排队等待当前活动结束。准入后重新计算消息，
    /// 追加 ordinary NextTurn inbox，再 awaited 记录接受事实，最后才唤醒 driver。
    /// </summary>
    /// <param name="prepare">准入内同步重读权威；返回 null 表示无需投递。</param>
    /// <param name="accepted">inbox 追加成功后的有界记账；不得重入 Agent 输入/phase API。</param>
    /// <returns>是否取得 maintenance admission（prepare 返回 null 也算已准入）。</returns>
    /// <remarks>
    /// 回调不得等待 turn/idle 或调用本 Agent 的输入 API。accepted 失败不回滚已经接受的
    /// inbox，仍唤醒普通 driver 并向调用者传播失败。不支持的 Agent 必须明确拒绝，不能
    /// 用 Status 检查模拟原子准入。释放 Agent 必须等待已准入工作静止。
    /// </remarks>
    ValueTask<bool> TryFollowupWhenIdleAsync(Func<InboxMessage?> prepare, Func<ValueTask> accepted)
        => throw new NotSupportedException("maintenance admission is not supported by this agent");

    /// <summary>
    /// Submits steering for the nearest step. An idle driver starts a turn;
    /// a running driver consumes it at its next step boundary.
    /// </summary>
    /// <param name="message">Identified steering content.</param>
    ValueTask SteerAsync(InboxMessage message);

    /// <summary>
    /// Queues model-facing context for the next pre-step without waking the driver.
    /// </summary>
    /// <param name="message">Identified injected context.</param>
    /// <remarks>
    /// Agent 已进入 disposal 时按退役窗口语义处理：等 disposal 的 inbox 清空完成
    /// （成功或失败均算完成）后按 inject 语义向 durable next-step 写入，不唤醒、
    /// 不开 turn；disposal 排空点之后的调用一律抛 <see cref="ObjectDisposedException"/>。
    /// 与 disposal 开始竞争的调用不会因此被拒：disposal 尚未开始时写入落在清空之前
    /// （随后与其他未处理输入一起被清空），已开始时转入上述退役窗口语义。
    /// 若 disposal 的清空阶段迟迟不结束（超过实现定义的等待上限），等待清空的
    /// inject 以 <see cref="TimeoutException"/> 失败，避免一个卡住的 agent 无限期
    /// 阻塞调用方。其他可唤醒的入口
    /// （<see cref="FollowupAsync"/>、<see cref="SteerAsync"/>、
    /// <see cref="SendAsync(InboxMessage, CancellationToken)"/>、
    /// <see cref="DeliverAsync"/>、<see cref="TryFollowupWhenIdleAsync"/>）disposal
    /// 期间行为不变，仍抛 ObjectDisposedException。
    /// </remarks>
    ValueTask InjectAsync(InboxMessage message);

    /// <summary>
    /// Atomically routes model-facing context against the authoritative Agent phase.
    /// A running Agent receives next-step input. An idle Agent wakes into a follow-up
    /// turn only when a permit can be committed; otherwise it receives quiet next-step input.
    /// </summary>
    /// <param name="message">Identified model-facing context.</param>
    /// <param name="idleWakeBudget">Optional budget authorizing an idle wake; null means quiet delivery.</param>
    /// <returns>The destination and wake outcome committed by the phase authority.</returns>
    ValueTask<AgentDeliveryOutcome> DeliverAsync(
        InboxMessage message,
        AgentWakeBudget? idleWakeBudget = null);

    /// <summary>
    /// Cancels the active driver and, unless <see cref="CancelOptions.KeepInbox"/>,
    /// durably cancels all pending inbox work. Idle cancellation is a no-op.
    /// </summary>
    /// <param name="cause">The stable caller intent carried by the active operation.</param>
    /// <param name="options">Cancellation options.</param>
    ValueTask CancelAsync(AgentCancelCause cause, CancelOptions? options = null);

    /// <summary>等待当前 whole-Agent 活动静止，包含已准入但尚未发布 Running 的输入与 maintenance。</summary>
    /// <remarks>不得在持有本 Agent phase authority 的回调内等待（包括 maintenance 回调）。</remarks>
    ValueTask WhenIdleAsync();

    /// <summary>
    /// 热切模型：durable 追加 <c>model/selection</c> 事实，下一次 step 准备起生效（含当前 turn
    /// 的工具续跑 step）；已准备的 step 与其 retry 保持捕获的选择。记录的选择优先于
    /// <c>AgentOptions</c>；与已记录的 pending ?? lastUsed 完全相同时不追加任何事件。
    /// 默认实现拒绝：只有真正的 AgentLoop 支持；测试替身与只读代理不静默成功。
    /// </summary>
    /// <param name="selection">完整 provider/model/effort 选择。</param>
    ValueTask SelectModelAsync(ModelSelection selection)
        => throw new NotSupportedException("model selection is not supported by this agent");

    /// <summary>
    /// 读取下一步将使用的已知选择（dsh <c>agent.model.current()</c>）：durable 记录的
    /// pending ?? lastUsed 优先，其次是完整的 <c>AgentOptions</c> 路由；都没有时为
    /// <see langword="null"/>（随后由共享默认模型或 adapter 默认解析）。不解析 adapter 默认 effort。
    /// 默认实现返回 <see langword="null"/>：只有真正的 AgentLoop 拥有选择投影。
    /// </summary>
    /// <param name="cancellation">投影补齐的协作取消。</param>
    ValueTask<ModelSelection?> CurrentModelSelectionAsync(CancellationToken cancellation = default)
        => ValueTask.FromResult<ModelSelection?>(null);

    /// <summary>
    /// 会话耐久准入缝（#652）：在 phase authority 内完成去重检查、next-turn 入队与
    /// <paramref name="confirmDurable"/> 持久化确认，确认成功后才触发唤醒。
    /// 未确认的准入在串行区释放前不可能被既有活跃回合提前认领。
    /// </summary>
    /// <remarks>
    /// 同一 admissionKey + 同一 payloadHash 幂等返回既有记录（含已消费/已取消结算）；
    /// 已取消的 key 不重新入队。<paramref name="confirmDurable"/> 失败时该未确认准入被
    /// 隔离并向上抛出。默认实现拒绝：只有真正的 AgentLoop 支持。
    /// </remarks>
    /// <param name="message">携带 <see cref="InboxMessage.Admission"/> 的待投递消息。</param>
    /// <param name="confirmDurable">持久化确认回调（如 Coordinator flush ACK）。</param>
    /// <param name="cancellation">协作取消。</param>
    /// <returns>新写入或去重命中的准入记录。</returns>
    ValueTask<InboxAdmissionRecord> AdmitDurableAsync(
        InboxMessage message,
        Func<CancellationToken, ValueTask> confirmDurable,
        CancellationToken cancellation = default)
        => throw new NotSupportedException("durable session admission is not supported by this agent");

    /// <summary>
    /// F4 回合级续跑（#651）：接管发布时保留的受保护 open tail——重放 defer 的
    /// 调用、结算未完成的请求并续跑至回合终结。仅在 resume 路径上经
    /// <c>ITurnResumePolicy</c> 留下 pending 接管（prompt 模式）或 auto 接管失败
    /// 待重试时有实际动作；没有 pending open tail 时是幂等 no-op。
    /// 默认实现拒绝：只有真正的 AgentLoop 支持。
    /// </summary>
    /// <param name="cancellation">续跑协作取消；中断后 open tail 留给下一次 Prepare。</param>
    ValueTask ResumeInterruptedTurnAsync(CancellationToken cancellation = default)
        => throw new NotSupportedException("turn resumption is not supported by this agent");
}
