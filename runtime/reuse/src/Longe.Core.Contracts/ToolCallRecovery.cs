using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// 闭合开放尾轮的动因：<see cref="Interrupted"/> 是持久化日志的崩溃修复或
/// live step 失败补齐，<see cref="Forked"/> 是 fork seed 在源会话开放轮次内
/// 切开（dsh <c>OpenTurnCloseCause</c>）。动因选择合成 <c>turn/end</c> 的
/// reason、合成 error tool/result 的模型可见措辞与确定性 message-id 前缀；
/// 错误码（<see cref="ToolFailureCodes.ToolNotStarted"/> /
/// <see cref="ToolFailureCodes.ToolOutcomeUnknown"/>）共享——两种动因陈述的
/// 是调用记录生命周期的同一事实。
/// </summary>
public enum OpenTurnCloseCause
{
    /// <summary>持久化日志的崩溃修复 / live step 失败补齐。</summary>
    Interrupted,

    /// <summary>fork seed 的截断闭合。</summary>
    Forked,
}

/// <summary>
/// One unanswered assistant tool request recovered for an open step tail.
/// <see cref="Message"/> 是已带 <c>isError</c>、durable error 与确定性
/// message-id 的完整 tool/result 载荷；<see cref="Seq"/>/<see cref="Time"/>
/// 是按最后已提交事件预测的离线 seq 与时间（live 追加的 message-id 前缀复用
/// 同一预测 seq）；<see cref="CallSeq"/> 非空表示 <c>tool/call</c> 已落盘，
/// 追加时应作为 <see cref="SessionEventMetadata.SourceEventSeqs"/> 回引。
/// </summary>
/// <param name="Message">The synthetic model-visible tool result payload.</param>
/// <param name="Seq">Predicted sequence of the appended result event.</param>
/// <param name="Time">Timestamp reused from the latest observed event.</param>
/// <param name="CallSeq">The recorded <c>tool/call</c> sequence when it exists.</param>
public sealed record RecoveredToolResult(
    ChatMessage Message,
    SessionSeq Seq,
    long Time,
    SessionSeq? CallSeq)
{
    /// <summary>Gets the pending call id this result answers.</summary>
    public string CallId
        => Message.Contents.OfType<FunctionResultContent>().First().CallId;

    /// <summary>
    /// Rebases the embedded message-id onto <paramref name="committed"/>：live 补写在
    /// <c>_appendGate</c> 外枚举 <c>Results()</c>，枚举与逐条追加之间旁路事件可能
    /// 插队——CAS 追加每次尝试都把 message-id 的 seq 段重写到当前
    /// <see cref="ISession.NextOffset"/>，保证落盘 seq 与 id 内嵌 seq 一致。
    /// </summary>
    /// <param name="committed">The sequence the event is expected to commit at.</param>
    /// <returns>This result with the rebased message-id and sequence.</returns>
    public RecoveredToolResult WithCommittedSeq(SessionSeq committed)
    {
        var message = Message.Clone();
        if (message.MessageId is { Length: > 0 } id)
        {
            message.MessageId = $"{id[..id.LastIndexOf('-')]}-{committed.Value}";
        }

        return this with { Message = message, Seq = committed };
    }
}

/// <summary>
/// Track unanswered assistant tool requests from one Session's committed events
/// （dsh <c>session/repair.ts</c> 的 <c>ToolCallRecovery</c>）。从一个 step 的
/// 边界或重放前缀开始 <see cref="Observe"/>，在该 step 关闭之前用
/// <see cref="Results"/> 产出兜底 error 结果。本状态只保留 pending 身份，
/// 不复制事件历史：live（<c>Agent.RunStepWithinBoundaryAsync</c>）、崩溃修复
/// （<c>InterruptedTurnRepair.Closers</c>）与 fork seed
/// （<c>SessionForkBoundary</c>）三条路径共用同一 tracker 与结果构造。
/// </summary>
/// <remarks>
/// 上游在 <c>tool/result</c> 消解时还要求 turn/step 与登记一致；Longe 的
/// tool/result 载荷是 <see cref="ChatMessage"/> 快照不携带 turn/step，而
/// turn/step 边界清空已覆盖该语义，故只保留 <c>surfaceOp == append</c>
/// 检查（登记为等价）。
/// </remarks>
public sealed class ToolCallRecovery
{
    // live 路径的 tracker 由 session/event 订阅驱动：旁路写者与补写方各自在
    // _appendGate 内调用 Observe/IsPending，可能落在不同线程——内部锁把
    // pending 的读改写序列化（leaf lock：锁内不追加、不等待）。
    private readonly object _sync = new();
    private readonly Dictionary<string, PendingCall> _pending = new(StringComparer.Ordinal);
    private SessionSeq? _lastSeq;
    private long _lastTime;

    /// <summary>
    /// Consume the next committed event; closed steps and turn boundaries
    /// discard pending requests.
    /// </summary>
    /// <param name="item">The next event from the same Session, in sequence order.</param>
    public void Observe(SessionEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_sync)
        {
            ObserveCore(item);
        }
    }

    private void ObserveCore(SessionEvent item)
    {
        _lastSeq = item.Seq;
        _lastTime = item.Time;
        switch (item.Type)
        {
            case "turn/start":
            case "turn/end":
            case "step/end":
                _pending.Clear();
                break;
            case "assistant/message":
                foreach (var call in SessionEventTypes.AssistantMessage
                    .Read(item.Data).Message.Contents.OfType<FunctionCallContent>())
                {
                    // 重复宣告合并而非覆盖：已回填的 CallSeq 必须保留（重发/重试
                    // 路径再次声明同一 callId 不应把 started 标记打回未开始）。
                    _pending[call.CallId] = _pending.TryGetValue(call.CallId, out var existing)
                        ? existing
                        : new PendingCall(CallSeq: null, DeclaredName: call.Name);
                }

                break;
            case "tool/call":
                // 对齐上游 repair.ts：tool/call 只回填已宣告 callId 的 callSeq；
                // 未经 assistant/message 登记的孤儿 call 一律忽略，绝不为其
                // 合成模型可见的 error result。
                var started = SessionEventTypes.ToolCall.Read(item.Data);
                if (_pending.TryGetValue(started.CallId, out var entry))
                {
                    _pending[started.CallId] = entry with { CallSeq = item.Seq, ToolCall = started };
                }

                break;
            case "tool/result":
                if (item.SurfaceOp?.Kind == SurfaceOpKind.Append
                    && SessionEventTypes.ToolResult.Read(item.Data).Contents
                        is [FunctionResultContent content])
                {
                    _pending.Remove(content.CallId);
                }

                break;
        }
    }

    /// <summary>
    /// Returns whether <paramref name="callId"/> still awaits a result. live 补写的
    /// CAS 条件在 <c>_appendGate</c> 内评估它：旁路真实 tool/result 一旦落盘并
    /// 观察，合成结果即放弃追加，同一 callId 不会被真实+合成双重应答。
    /// </summary>
    /// <param name="callId">The model-supplied correlation id to test.</param>
    /// <returns><see langword="true"/> while the call has no committed result.</returns>
    public bool IsPending(string callId)
    {
        ArgumentNullException.ThrowIfNull(callId);
        lock (_sync)
        {
            return _pending.ContainsKey(callId);
        }
    }

    /// <summary>
    /// Build conservative error results in assistant order without changing
    /// tracked state. Sequences follow the latest observed event and timestamps
    /// reuse its time. Callers commit the results and observe those commits
    /// before recovering again.
    /// </summary>
    /// <param name="cause">
    /// Why the pending calls are being closed; selects the model-visible wording
    /// and the deterministic message-id prefix. Live failed steps and crash
    /// repair use <see cref="OpenTurnCloseCause.Interrupted"/>; fork seeds use
    /// <see cref="OpenTurnCloseCause.Forked"/>.
    /// </param>
    /// <param name="exclude">
    /// F3 恢复计划的逐 call 排除谓词（#650）：返回 <see langword="true"/> 的
    /// callId 不产生合成结果也不消费预测 seq（DeferForReplay 的 call 由 F4 在
    /// 原 step 内结算）。
    /// </param>
    /// <returns>
    /// Pending tool results ready to append, empty when no request remains
    /// unanswered.
    /// </returns>
    public IReadOnlyList<RecoveredToolResult> Results(
        OpenTurnCloseCause cause = OpenTurnCloseCause.Interrupted,
        Func<string, bool>? exclude = null)
    {
        if (!Enum.IsDefined(cause))
        {
            throw new ArgumentOutOfRangeException(nameof(cause));
        }

        // 枚举期间 pending 可能被旁路写者并发修改：先在锁内取一致快照再构造。
        List<KeyValuePair<string, PendingCall>> pending;
        SessionSeq lastSeq;
        long time;
        lock (_sync)
        {
            if (_lastSeq is null)
            {
                return [];
            }

            pending = _pending.ToList();
            lastSeq = _lastSeq.Value;
            time = _lastTime;
        }

        var seq = lastSeq.Value + 1;
        var causeName = cause == OpenTurnCloseCause.Forked ? "forked" : "interrupted";
        var results = new List<RecoveredToolResult>();
        foreach (var (callId, call) in pending)
        {
            if (exclude is not null && exclude(callId))
            {
                continue;
            }

            var started = call.CallSeq is not null;
            var text = CloserText(cause, started);
            var code = started ? ToolFailureCodes.ToolOutcomeUnknown : ToolFailureCodes.ToolNotStarted;
            // 合成闭合同样要留下两轴事实（#1029）：callSeq 已回填 = 可能已交给远端 =
            // OutcomeUnknown；没有 tool/call = 宿主能证明尚未 dispatch。callId 即真实
            // operation id，人工核对与后续重试判断都靠它关联。
            var info = ToolInvocationFailureEvidence.Attach(
                new ToolFailureInfo(
                    started ? "ToolOutcomeUnknownError" : "ToolNotStartedError",
                    code),
                ToolInvocationFailureEvidence.FromPipeline(
                    callId, code, wasDispatched: started, canceled: false))!;
            var content = new FunctionResultContent(callId, text)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [ToolExecutionOutcome.FailureProperty] = JsonSerializer.SerializeToElement(
                        new { code, message = text }),
                },
            };
            var message = new ChatMessage(ChatRole.Tool, [content])
            {
                MessageId = $"{causeName}-tool-result-{callId}-{seq}",
            };
            message.WithToolResultError(info);
            results.Add(new RecoveredToolResult(message, new SessionSeq(seq), time, call.CallSeq));
            seq++;
        }

        return results;
    }

    private static string CloserText(OpenTurnCloseCause cause, bool started)
        => (cause, started) switch
        {
            (OpenTurnCloseCause.Forked, true) =>
                "The history inherited by this branch records this tool call starting but does not include its result. The parent session may have completed it after the fork point. Decide whether to retry from the tool semantics: retry only if the operation is read-only or idempotent; if it may have side effects, first verify external state or ask the user. Do not retry blindly.",
            (OpenTurnCloseCause.Forked, false) =>
                "The history inherited by this branch has no record of this tool call starting. The parent session may have executed it after the fork point. Decide whether to retry from the tool semantics: retry only if the operation is read-only or idempotent; if it may have side effects, first verify external state or ask the user. Do not retry blindly.",
            (_, true) =>
                "The tool call was interrupted after it was recorded, but no result was durably recorded. Its outcome is unknown. Decide whether to retry from the tool semantics: retry only if the operation is read-only or idempotent; if it may have side effects, first verify external state or ask the user. Do not retry blindly.",
            _ =>
                "The tool call was interrupted before the Harness recorded it as started. Retry it if it is still needed.",
        };

    /// <summary>
    /// Returns the pending call records observed so far, in declaration order
    /// (F3 <c>IInterruptedCallPolicy</c> 的 pending 事实源）。快照只含 durable
    /// 已宣告/已开始的身份，不含参数语义。
    /// </summary>
    /// <returns>一个 <c>(callId, callSeq, declaredName, toolCall)</c> 快照；callSeq 非空表示已开始。</returns>
    public IReadOnlyList<(string CallId, SessionSeq? CallSeq, string? DeclaredName, ToolCallEventData? ToolCall)> PendingSnapshot()
    {
        lock (_sync)
        {
            return _pending
                .Select(pair => (pair.Key, pair.Value.CallSeq, pair.Value.DeclaredName, pair.Value.ToolCall))
                .ToArray();
        }
    }

    // 上游 pendingCalls 记录的 step 仅供合成 result 的 data.step 使用；本实现的
    // tool/result payload 经 ChatMessage 快照不携带 step 字段，故不保留该状态。
    private readonly record struct PendingCall(
        SessionSeq? CallSeq,
        string? DeclaredName = null,
        ToolCallEventData? ToolCall = null);
}
