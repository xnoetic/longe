using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>One of the two ordered pending-message lists owned by an Agent.</summary>
public enum InboxTarget
{
    /// <summary>Prompts that each start their own turn.</summary>
    [JsonStringEnumMemberName("next-turn")]
    NextTurn,

    /// <summary>Steering or injected context consumed at the next step boundary.</summary>
    [JsonStringEnumMemberName("next-step")]
    NextStep,
}

/// <summary>Whether a splice cancelled the removed messages.</summary>
public enum InboxSpliceOutcome
{
    /// <summary>Removed messages were discarded rather than claimed.</summary>
    [JsonStringEnumMemberName("canceled")]
    Canceled,
}

/// <summary>An Agent's externally visible lifecycle state.</summary>
public enum AgentStatus
{
    /// <summary>No driver is scheduled or active.</summary>
    [JsonStringEnumMemberName("idle")]
    Idle,

    /// <summary>A driver is draining, closing, or checkpointing turns.</summary>
    [JsonStringEnumMemberName("running")]
    Running,
}

/// <summary>Why a session lifecycle began.</summary>
public enum SessionStartSource
{
    /// <summary>A newly created Agent and session.</summary>
    [JsonStringEnumMemberName("startup")]
    Startup,

    /// <summary>A driver attached to an existing session log.</summary>
    [JsonStringEnumMemberName("resume")]
    Resume,

    /// <summary>The session content was cleared and the lifecycle restarted.</summary>
    [JsonStringEnumMemberName("clear")]
    Clear,

    /// <summary>The session log was compacted into a fresh lifecycle.</summary>
    [JsonStringEnumMemberName("compact")]
    Compact,
}

/// <summary>Stable cancellation kinds recorded on an aborted turn.</summary>
public enum AgentCancelKind
{
    /// <summary>An explicit caller cancel, including <see cref="IAgent.SendAsync"/> tokens.</summary>
    [JsonStringEnumMemberName("user")]
    User,

    /// <summary>An owning Agent cancelled a child.</summary>
    [JsonStringEnumMemberName("parent")]
    Parent,

    /// <summary>A hook requested cancellation.</summary>
    [JsonStringEnumMemberName("hook")]
    Hook,

    /// <summary>The Agent handle or owning plugin is disposing.</summary>
    [JsonStringEnumMemberName("disposed")]
    Disposed,
}

/// <summary>Caller intent carried by an Agent cancellation.</summary>
public sealed class AgentCancelCause
{
    /// <summary>Creates a cancellation cause.</summary>
    /// <param name="kind">The stable cause kind.</param>
    /// <param name="reason">Required when <paramref name="kind"/> is <see cref="AgentCancelKind.Hook"/>.</param>
    public AgentCancelCause(AgentCancelKind kind, string? reason = null)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (kind == AgentCancelKind.Hook)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        }
        else if (reason is not null)
        {
            throw new ArgumentException("Only hook cancellations carry a reason.", nameof(reason));
        }

        Kind = kind;
        Reason = reason;
    }

    /// <summary>A user-requested cancellation.</summary>
    public static AgentCancelCause User { get; } = new(AgentCancelKind.User);

    /// <summary>A parent-requested cancellation.</summary>
    public static AgentCancelCause Parent { get; } = new(AgentCancelKind.Parent);

    /// <summary>A disposal-requested cancellation.</summary>
    public static AgentCancelCause Disposed { get; } = new(AgentCancelKind.Disposed);

    /// <summary>Gets the stable cause kind.</summary>
    public AgentCancelKind Kind { get; }

    /// <summary>Gets the hook reason when this cause is a hook cancellation.</summary>
    public string? Reason { get; }

    /// <summary>Creates a hook cancellation with a durable reason.</summary>
    /// <param name="reason">Why the hook cancelled the Agent.</param>
    /// <returns>The hook cause.</returns>
    public static AgentCancelCause Hook(string reason) => new(AgentCancelKind.Hook, reason);
}

/// <summary>Options for <see cref="IAgent.CancelAsync"/>.</summary>
public sealed class CancelOptions
{
    /// <summary>
    /// Preserves queued and steering inbox items instead of discarding them.
    /// The active turn is still aborted.
    /// </summary>
    public bool KeepInbox { get; init; }
}

/// <summary>Per-Agent request routing supplied at creation.</summary>
public sealed class AgentOptions
{
    /// <summary>Gets the provider route, when the Agent pins one.</summary>
    public string? Provider { get; init; }

    /// <summary>Gets the model identifier, when the Agent pins one.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the optional per-request output-token cap.</summary>
    public int? MaxTokens { get; init; }

    /// <summary>
    /// Gets the route-owned reasoning effort, when the selection names one. Absent on a
    /// pinned route means the selected model resolves its own provider default; an
    /// inherited effort never survives a route change.
    /// </summary>
    public string? ReasoningEffort { get; init; }
}

/// <summary>Identified user-role input stored in an Agent inbox.</summary>
public sealed class InboxMessage
{
    private readonly JsonElement _message;

    /// <summary>Creates an identified user-role message after snapshotting its payload.</summary>
    /// <param name="id">Occurrence identity unique while the message is pending.</param>
    /// <param name="message">The user-role message to queue.</param>
    /// <param name="source">The durable producer attribution object.</param>
    /// <param name="attachments">按交错顺序引用的图片附件块；无图为空。</param>
    /// <param name="provenance">结构化 non-human 来源；User 与 producer context kinds 必须为空。</param>
    /// <param name="files">按交错顺序引用的文件附件块；无文件为空。</param>
    /// <param name="admission">durable 准入凭证；仅经 <see cref="IInbox.AdmitAsync"/> 投递的消息携带。</param>
    public InboxMessage(
        string id,
        ChatMessage message,
        InboxMessageSource source,
        IReadOnlyList<MessageAttachment>? attachments = null,
        InboxMessageProvenance? provenance = null,
        UserMessageIdentity? identity = null,
        IReadOnlyList<MessageFileAttachment>? files = null,
        InboxAdmission? admission = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(source);

        ValidateProvenance(source.Kind, provenance);
        Id = id;
        Source = source;
        Identity = identity;
        Provenance = provenance;
        Admission = admission;
        _message = SessionEventTypes.SnapshotUserMessage(message);
        (Attachments, Files) = SessionEventTypes.ValidateMessageAttachments(
            message,
            attachments,
            files,
            nameof(attachments));
    }

    /// <summary>Creates an identified message attributed to a bare producer kind.</summary>
    /// <inheritdoc cref="InboxMessage(string, ChatMessage, InboxMessageSource, IReadOnlyList{MessageAttachment}?, InboxMessageProvenance?, UserMessageIdentity?, IReadOnlyList{MessageFileAttachment}?, InboxAdmission?)"/>
    public InboxMessage(
        string id,
        ChatMessage message,
        string sourceKind,
        IReadOnlyList<MessageAttachment>? attachments = null,
        InboxMessageProvenance? provenance = null,
        UserMessageIdentity? identity = null,
        IReadOnlyList<MessageFileAttachment>? files = null,
        InboxAdmission? admission = null)
        : this(id, message, InboxMessageSource.OfKind(sourceKind), attachments, provenance, identity, files, admission)
    {
    }

    /// <summary>Creates an identified message from an already-snapshotted user-role payload.</summary>
    /// <param name="id">Occurrence identity unique while the message is pending.</param>
    /// <param name="message">Detached user-message JSON.</param>
    /// <param name="source">The durable producer attribution object.</param>
    /// <param name="attachments">按交错顺序引用的图片附件块。</param>
    /// <param name="provenance">结构化 non-human 来源；User 与 producer context kinds 必须为空。</param>
    /// <param name="files">按交错顺序引用的文件附件块。</param>
    /// <param name="admission">durable 准入凭证；仅经 <see cref="IInbox.AdmitAsync"/> 投递的消息携带。</param>
    public InboxMessage(
        string id,
        JsonElement message,
        InboxMessageSource source,
        IReadOnlyList<MessageAttachment>? attachments = null,
        InboxMessageProvenance? provenance = null,
        UserMessageIdentity? identity = null,
        IReadOnlyList<MessageFileAttachment>? files = null,
        InboxAdmission? admission = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(source);

        ValidateProvenance(source.Kind, provenance);
        var materialized = SessionEventTypes.ReadUserMessage(message);
        Id = id;
        Source = source;
        Identity = identity;
        Provenance = provenance;
        Admission = admission;
        _message = message.Clone();
        (Attachments, Files) = SessionEventTypes.ValidateMessageAttachments(
            materialized,
            attachments,
            files,
            nameof(attachments));
    }

    /// <summary>Creates an identified message from a detached payload attributed to a bare producer kind.</summary>
    /// <inheritdoc cref="InboxMessage(string, JsonElement, InboxMessageSource, IReadOnlyList{MessageAttachment}?, InboxMessageProvenance?, UserMessageIdentity?, IReadOnlyList{MessageFileAttachment}?, InboxAdmission?)"/>
    public InboxMessage(
        string id,
        JsonElement message,
        string sourceKind,
        IReadOnlyList<MessageAttachment>? attachments = null,
        InboxMessageProvenance? provenance = null,
        UserMessageIdentity? identity = null,
        IReadOnlyList<MessageFileAttachment>? files = null,
        InboxAdmission? admission = null)
        : this(id, message, InboxMessageSource.OfKind(sourceKind), attachments, provenance, identity, files, admission)
    {
    }

    /// <summary>Gets the occurrence identity unique while this message is pending.</summary>
    public string Id { get; }

    /// <summary>Gets the durable producer attribution for this inbox occurrence.</summary>
    public InboxMessageSource Source { get; }

    /// <summary>随队列持久化、传递到 user/message 的浏览器关联信息。</summary>
    public UserMessageIdentity? Identity { get; }
    /// <summary>Gets structured producer provenance for Agent/runtime messages.</summary>
    public InboxMessageProvenance? Provenance { get; }

    /// <summary>durable 准入凭证；普通投递为 <see langword="null"/>。</summary>
    public InboxAdmission? Admission { get; }

    /// <summary>Gets the detached JSON snapshot of the user message.</summary>
    public JsonElement MessageJson => _message.Clone();

    /// <summary>Gets 按交错顺序引用的图片附件块。</summary>
    public IReadOnlyList<MessageAttachment> Attachments { get; }

    /// <summary>Gets 按交错顺序引用的文件附件块；无文件为空列表。</summary>
    public IReadOnlyList<MessageFileAttachment> Files { get; }

    /// <summary>Creates a fresh user message from the durable snapshot.</summary>
    /// <returns>A newly materialized user-role message.</returns>
    public ChatMessage Materialize() => SessionEventTypes.ReadUserMessage(_message);

    /// <summary>Creates producer-attributed model-facing context from text.</summary>
    /// <param name="text">The context text.</param>
    /// <param name="source">The durable producer attribution.</param>
    /// <returns>A new source-attributed inbox message with a version 7 identity.</returns>
    public static InboxMessage FromText(string text, InboxMessageSource source)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        return new(
            Guid.CreateVersion7().ToString(),
            new ChatMessage(ChatRole.User, text),
            source);
    }

    /// <summary>Creates producer-attributed model-facing context from text.</summary>
    /// <param name="text">The context text.</param>
    /// <param name="sourceKind">The producer-declared source kind.</param>
    /// <returns>A new kind-attributed inbox message with a version 7 identity.</returns>
    public static InboxMessage FromText(string text, string sourceKind)
        => FromText(text, InboxMessageSource.OfKind(sourceKind));

    /// <summary>Creates user-authored input from text.</summary>
    /// <param name="text">The user prompt text.</param>
    /// <returns>A new user-attributed inbox message with a version 7 identity.</returns>
    public static InboxMessage FromUserText(string text)
        => FromUserText(text, attachments: null);

    /// <summary>创建带可选来源端标注的用户文本输入。</summary>
    /// <param name="text">用户 prompt 文本。</param>
    /// <param name="surface">可选来源端标注（#579）。</param>
    /// <returns>带 user 归因与 version 7 identity 的新收件箱消息。</returns>
    public static InboxMessage FromUserText(string text, string? surface = null)
        => FromUserText(text, attachments: null, surface);

    /// <summary>创建携带已准入图片附件引用的用户输入。</summary>
    /// <param name="text">用户 prompt 文本。</param>
    /// <param name="attachments">按交错顺序准入的引用块。</param>
    /// <param name="surface">可选来源端标注（#579）。</param>
    /// <returns>带 user 归因与 version 7 identity 的新收件箱消息。</returns>
    public static InboxMessage FromUserText(string text, IReadOnlyList<MessageAttachment>? attachments, string? surface = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        return new(
            Guid.CreateVersion7().ToString(),
            new ChatMessage(ChatRole.User, text),
            surface is null
                ? InboxMessageSource.OfKind(InboxMessageSource.User)
                : InboxMessageSource.ForSurface(surface),
            attachments);
    }

    /// <summary>创建多 text part 的用户输入（如 spawn_teammate 的 reminder + 任务两段）。</summary>
    /// <param name="parts">按顺序的 text part 内容，至少一段且非空。</param>
    /// <returns>带 user 归因与 version 7 identity 的新收件箱消息。</returns>
    public static InboxMessage FromUserTextParts(IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0 || parts.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException("parts must be non-empty text parts", nameof(parts));
        }

        return new(
            Guid.CreateVersion7().ToString(),
            new ChatMessage(
                ChatRole.User,
                parts.Select(part => (AIContent)new TextContent(part)).ToList()),
            InboxMessageSource.OfKind(InboxMessageSource.User),
            attachments: null);
    }

    /// <summary>Creates an automatic Goal round with runtime-owned exact provenance.</summary>
    /// <param name="goalId">Stable Goal identity.</param>
    /// <param name="revision">Exact Goal revision.</param>
    /// <param name="round">Exact automatic round number.</param>
    /// <param name="text">Complete model-visible Goal prompt.</param>
    /// <returns>A Goal-attributed inbox occurrence.</returns>
    public static InboxMessage FromGoalRound(
        string goalId,
        long revision,
        long round,
        string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goalId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(round);
        ArgumentException.ThrowIfNullOrEmpty(text);
        return new(
            Guid.CreateVersion7().ToString(),
            new ChatMessage(ChatRole.User, text),
            InboxMessageSource.OfKind(InboxMessageSource.Goal),
            attachments: null,
            InboxMessageProvenance.Goal(goalId, revision, round));
    }

    /// <summary>Creates an adjacent-Agent relay with runtime-owned durable provenance.</summary>
    /// <param name="senderSessionId">Exact sender Session id.</param>
    /// <param name="text">Complete model-visible relay text.</param>
    /// <param name="attachments">Admitted image references, when any.</param>
    /// <returns>A new Agent-attributed inbox occurrence.</returns>
    public static InboxMessage FromAgentMessage(
        string senderSessionId,
        string text,
        IReadOnlyList<MessageAttachment>? attachments = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(senderSessionId);
        ArgumentException.ThrowIfNullOrEmpty(text);
        return new(
            Guid.CreateVersion7().ToString(),
            new ChatMessage(ChatRole.User, text),
            InboxMessageSource.OfKind(InboxMessageSource.AgentMessage),
            attachments,
            new InboxMessageProvenance("relay", senderSessionId));
    }

    /// <summary>
    /// 上游 <c>createSettlementMessage</c>（#4141/#6064/#7504）：settlement summary 打头；
    /// <paramref name="omitClosingText"/> 时以字面量
    /// <c>It sent you a message just before finishing, so its closing message is omitted.</c>
    /// 取代收尾文本，否则为 child 的非空最终文本块——有剩余时以字面量
    /// <c>Its closing message:</c> 前缀，无剩余时字面量 <c>It left no closing message.</c>。
    /// source 为带 <paramref name="stopReason"/> 的 <c>subagent-settled</c> 归因。
    /// </summary>
    /// <param name="childSessionId">Settled child Session id.</param>
    /// <param name="summary">Runtime-authored settlement summary 行。</param>
    /// <param name="closingTexts">child 最后一条非空 assistant 消息的文本块；空/<see langword="null"/> 走 "no closing message" 字面量。</param>
    /// <param name="stopReason">捕获到的确切执行终态（<see cref="SubagentSettlementStopReasons"/>）。</param>
    /// <param name="omitClosingText">child 的最后一个动作是给 direct parent 的消息、其后未领取输入也未发起工具调用。</param>
    /// <returns>A new runtime-attributed inbox occurrence.</returns>
    public static InboxMessage FromSubagentSettlement(
        string childSessionId,
        string summary,
        IReadOnlyList<string>? closingTexts,
        string stopReason,
        bool omitClosingText = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(childSessionId);
        ArgumentException.ThrowIfNullOrEmpty(summary);
        var source = InboxMessageSource.ForSubagentSettlement(stopReason);
        var contents = new List<AIContent> { new TextContent(summary) };
        if (omitClosingText)
        {
            contents.Add(new TextContent(
                "It sent you a message just before finishing, so its closing message is omitted."));
        }
        else if (closingTexts is null || closingTexts.Count == 0)
        {
            contents.Add(new TextContent("It left no closing message."));
        }
        else
        {
            contents.Add(new TextContent("Its closing message:"));
            foreach (var text in closingTexts)
            {
                contents.Add(new TextContent(text));
            }
        }

        return new(
            Guid.CreateVersion7().ToString(),
            new ChatMessage(ChatRole.User, contents),
            source,
            attachments: null,
            new InboxMessageProvenance("notice", childSessionId));
    }

    /// <summary>Creates a webhook-admitted prompt with structured delivery provenance.</summary>
    /// <param name="provider">Delivery provider (e.g. <c>github</c>).</param>
    /// <param name="source">Webhook source id.</param>
    /// <param name="deliveryId">Provider delivery id.</param>
    /// <param name="ruleId">Admitting rule id.</param>
    /// <param name="text">Prompt text.</param>
    /// <returns>A webhook-attributed inbox occurrence.</returns>
    public static InboxMessage FromWebhook(
        string provider,
        string source,
        string deliveryId,
        string ruleId,
        string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentException.ThrowIfNullOrEmpty(text);
        return new(
            Guid.CreateVersion7().ToString(),
            new ChatMessage(ChatRole.User, text),
            InboxMessageSource.OfKind(InboxMessageSource.Webhook),
            provenance: InboxMessageProvenance.Webhook(provider, source, deliveryId, ruleId));
    }

    private static void ValidateProvenance(
        string sourceKind,
        InboxMessageProvenance? provenance)
    {
        var structured = sourceKind is InboxMessageSource.AgentMessage
            or InboxMessageSource.SubagentSettled
            or InboxMessageSource.TeamMessage
            or InboxMessageSource.Host
            or InboxMessageSource.Webhook
            or InboxMessageSource.Goal;
        if (structured != provenance is not null)
        {
            throw new ArgumentException(
                structured
                    ? "Structured inbox sources require durable provenance."
                    : "User and producer context inbox sources cannot carry structured provenance.",
                nameof(provenance));
        }

        if (provenance is not null
            && (sourceKind == InboxMessageSource.Goal)
                != string.Equals(provenance.Form, "goal", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Goal provenance is valid only for the Goal inbox source.",
                nameof(provenance));
        }
    }
}
