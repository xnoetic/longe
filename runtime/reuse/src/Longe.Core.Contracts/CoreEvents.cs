using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>Inputs for one <see cref="CoreEvents.EphemeralRequestMessages"/> waterfall (#1293).</summary>
public sealed record EphemeralRequestContext(
    AgentPipelineScope Scope,
    CancellationToken Cancellation);

/// <summary>Well-known Longe.Core event names (emitted on the shared root bus).</summary>
public static class CoreEvents
{
    /// <summary>A session event committed. Args: <see cref="ISession"/>, <see cref="SessionEvent"/>.</summary>
    public const string SessionEventAppended = "session/event";

    /// <summary>
    /// A session's durable watermark advanced after a write-behind flush committed.
    /// Args: <see cref="ISession"/> (exact writer owner), SessionDurableWatermark
    /// (writer-generation epoch + inclusive durable cursor) from
    /// <c>Longe.Session.Persistence</c>.
    /// </summary>
    public const string SessionDurableFlushed = "session/durable-flushed";

    /// <summary>An agent turn starts. Args: user input (string).</summary>
    public const string TurnStarted = "agent/turn-started";

    /// <summary>A streaming text fragment arrived. Args: delta text (string).</summary>
    public const string TextDelta = "agent/text-delta";

    /// <summary>A tool invocation settled. Args: tool name (string), result JSON (string).</summary>
    public const string ToolInvoked = "agent/tool-invoked";

    /// <summary>Prompt assembly waterfall over a detached seed and its request context.</summary>
    public const string SystemPromptAssemble = "system-prompt/assemble";

    /// <summary>Prompt visibility changed for at least one scope.</summary>
    public const string SystemPromptChange = "system-prompt/change";

    /// <summary>Pre-dispatch tool decision waterfall.</summary>
    public const string ToolsPreExecute = "tools/pre-execute";

    /// <summary>Around-dispatch tool execution waterfall.</summary>
    public const string ToolsExecute = "tools/execute";

    /// <summary>Settled-outcome tool decision waterfall.</summary>
    public const string ToolsPostExecute = "tools/post-execute";

    /// <summary>Contained immutable final-outcome notification.</summary>
    public const string ToolsResult = "tools/result";

    /// <summary>Tool visibility changed for at least one scope.</summary>
    public const string ToolsChange = "tools/change";

    /// <summary>An agent turn completed. Args: final assistant text (string), turns used (int).</summary>
    public const string TurnCompleted = "agent/turn-completed";

    /// <summary>A session was published. Args: <see cref="ISession"/>.</summary>
    public const string SessionCreated = "session/created";

    /// <summary>A published session left the live world. Args: <see cref="ISession"/>.</summary>
    public const string SessionDisposed = "session/disposed";

    /// <summary>The command registry changed. No args.</summary>
    public const string CommandsChange = "commands/change";

    /// <summary>
    /// A fully configured Agent is being published. Serial awaited dispatch: each listener
    /// completes before the next starts, a listener failure fails creation and skips later
    /// listeners, and a bailed result ends the dispatch early. Args: <see cref="IAgent"/>,
    /// <see cref="SessionStartSource"/>, creation <see cref="CancellationToken"/>.
    /// </summary>
    public const string AgentCreated = "agent/created";

    /// <summary>An Agent left the registry. Args: <see cref="IAgent"/>.</summary>
    public const string AgentDisposed = "agent/disposed";

    /// <summary>Agent status changed. Args: <see cref="IAgent"/>, <see cref="AgentStatus"/>.</summary>
    public const string AgentStatusChanged = "agent/status";

    /// <summary>
    /// The Agent's pipeline is about to swap to a new generation — 在
    /// <see cref="IAgentPipelineBinding.CommitPipelineAsync"/> 的 durable commit
    /// <b>之前</b>、scope 落位之前，按目标 generation 的调用层装回 scoped
    /// capability（工具、提示段、权限）；挂在旧 exact scope 上的安装对新管线不可见。
    /// 顺序 <b>awaited</b> 派发（<c>EmitAsync</c>）：所有监听者在
    /// <c>CommitPipelineAsync</c> 返回前完成。任一监听者失败让整个绑定失败——
    /// durable commit 不执行（不追加 durable 事件），replacement 弃置、旧管线与
    /// 旧工具保持，不允许静默丢工具；监听者都成功而 commit 失败（如 NotBlank）
    /// 同样弃置 replacement——装在 replacement scope 上的注册随其 scope 回收，
    /// 不会在旧管线上可见。
    /// <para>监听者在持有该 agent 的 pipeline authority 期间运行：<b>不得</b>对同一
    /// agent 调 <c>AcquirePipelineAsync</c> / <c>RebindPipelineAsync</c> /
    /// <c>CommitPipelineAsync</c>（死锁）；目标 scope 一律从事件参数取。</para>
    /// Args: <see cref="IAgent"/>, <see cref="AgentPipelineScope"/> (the target scope
    /// being bound; <see cref="IAgentPipelineScopeAccessor.PipelineScope"/> still reads
    /// the outgoing scope during dispatch)。
    /// </summary>
    public const string AgentPipelineRebinding = "agent/pipeline-rebinding";

    /// <summary>One message entered the live inbox. Args: <see cref="IAgent"/>, <see cref="InboxMessage"/>.</summary>
    public const string InboxInserted = "agent/inbox/inserted";

    /// <summary>One message left the inbox inside its open turn. Args: <see cref="IAgent"/>, <see cref="InboxMessage"/>, turn (long).</summary>
    public const string InboxClaimed = "agent/inbox/claimed";

    /// <summary>One message was discarded from the live inbox. Args: <see cref="IAgent"/>, <see cref="InboxMessage"/>.</summary>
    public const string InboxDiscarded = "agent/inbox/discarded";

    /// <summary>Failed-model-request recovery waterfall.</summary>
    public const string AgentRequestError = "agent/request-error";

    /// <summary>Serial terminal checkpoint before an otherwise completed turn closes.</summary>
    public const string AgentTurnStopping = "agent/turn-stopping";

    /// <summary>
    /// Awaited checkpoint immediately before <c>turn/start</c> is appended. Args:
    /// <see cref="IAgent"/>, active driver <see cref="CancellationToken"/>.
    /// </summary>
    public const string AgentTurnStarting = "agent/turn-starting";

    /// <summary>A step or turn errored. Args: <see cref="IAgent"/>, turn (long), step (long), error.</summary>
    public const string AgentError = "agent/error";

    /// <summary>
    /// Transient in-memory message waterfall evaluated immediately before model transport dispatch
    /// without persisting to <see cref="ISession"/> or <c>SessionEventStore</c> (#1293).
    /// </summary>
    public const string EphemeralRequestMessages = "llm/ephemeral-messages";
}
