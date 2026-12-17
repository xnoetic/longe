using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>One inserted inbox message as stored in a durable splice.</summary>
public sealed class InboxMessageRecord
{
    /// <summary>Creates one splice insertion record.</summary>
    /// <param name="id">Occurrence identity unique while pending.</param>
    /// <param name="message">Detached user-message JSON.</param>
    /// <param name="source">The producer attribution preserved with the pending occurrence.</param>
    /// <param name="attachments">按交错顺序引用的图片附件块。</param>
    /// <param name="provenance">结构化 non-human 来源。</param>
    /// <param name="files">按交错顺序引用的文件附件块。</param>
    /// <param name="admission">durable 准入凭证；与消息写入同一条 splice 原子事件。</param>
    public InboxMessageRecord(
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

        var validated = new InboxMessage(id, message, source, attachments, provenance, identity, files, admission);
        var materialized = validated.Materialize();
        Id = id;
        Source = source;
        Identity = identity;
        Provenance = provenance;
        Admission = admission;
        (Attachments, var validatedFiles) = SessionEventTypes.ValidateMessageAttachments(
            materialized,
            attachments,
            files,
            nameof(attachments));
        // files 为空时序列化必须缺席而非 []：Disallow 读者会拒绝未知键，optional
        // 同版本语义要求无文件的记录与旧格式逐字节同形。
        Files = validatedFiles.Count == 0 ? null : validatedFiles;
        Message = message.Clone();
    }

    /// <summary>Gets the occurrence identity unique while the message is pending.</summary>
    public string Id { get; }

    /// <summary>Gets the detached user-message JSON.</summary>
    public JsonElement Message { get; }

    /// <summary>Gets the durable producer attribution preserved while the message is pending.</summary>
    public InboxMessageSource Source { get; }

    /// <summary>用户消息 occurrence 与原始 Remote 提交的 durable 关联。</summary>
    public UserMessageIdentity? Identity { get; }
    /// <summary>Gets structured provenance preserved while the message is pending.</summary>
    public InboxMessageProvenance? Provenance { get; }

    /// <summary>Gets 按交错顺序引用的图片附件块。</summary>
    public IReadOnlyList<MessageAttachment> Attachments { get; }

    /// <summary>Gets 按交错顺序引用的文件附件块；无文件时缺席（不写 <c>files:[]</c>）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MessageFileAttachment>? Files { get; }

    /// <summary>durable 准入凭证；普通消息缺席（不写 <c>admission</c>）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InboxAdmission? Admission { get; }
}

/// <summary>单次 durable transition：将 queued occurrence 移入 steering list，失败不丢消息。</summary>
public sealed record InboxMovedEventData
{
    /// <summary>记录移动的 exact occurrence 与两个 list 的已验证位置。</summary>
    public InboxMovedEventData(string messageId, int fromIndex, int toIndex)
    {
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        ArgumentOutOfRangeException.ThrowIfNegative(fromIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(toIndex);
        MessageId = messageId;
        FromIndex = fromIndex;
        ToIndex = toIndex;
    }
    /// <summary>移动前后保持不变的 occurrence identity。</summary>
    public string MessageId { get; }
    /// <summary>next-turn 中的 exact removal 位置。</summary>
    public int FromIndex { get; }
    /// <summary>next-step 中的 exact insertion 位置。</summary>
    public int ToIndex { get; }
}

/// <summary>One normalized mutation of an Agent's durable pending-message lists.</summary>
public sealed class InboxSplicedEventData
{
    private readonly ReadOnlyCollection<InboxMessageRecord> _inserted;

    /// <summary>Creates one normalized inbox splice.</summary>
    /// <param name="target">The pending list that changed.</param>
    /// <param name="start">The resolved splice position.</param>
    /// <param name="inserted">Messages inserted at that position.</param>
    /// <param name="removedCount">Number of messages removed, omitted when zero.</param>
    /// <param name="outcome">Set when the removal cancelled pending work.</param>
    public InboxSplicedEventData(
        InboxTarget target,
        int start,
        IReadOnlyList<InboxMessageRecord> inserted,
        int? removedCount = null,
        InboxSpliceOutcome? outcome = null)
    {
        if (!Enum.IsDefined(target))
        {
            throw new ArgumentOutOfRangeException(nameof(target));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentNullException.ThrowIfNull(inserted);
        if (removedCount is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(removedCount));
        }

        if (outcome is { } value && !Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        Target = target;
        Start = start;
        RemovedCount = removedCount is 0 ? null : removedCount;
        Outcome = outcome;
        _inserted = Array.AsReadOnly(inserted.Select(item =>
        {
            ArgumentNullException.ThrowIfNull(item);
            return new InboxMessageRecord(
                item.Id,
                item.Message,
                item.Source,
                item.Attachments,
                item.Provenance, item.Identity,
                item.Files,
                item.Admission);
        }).ToArray());
    }

    /// <summary>Gets the pending list that changed.</summary>
    public InboxTarget Target { get; }

    /// <summary>Gets the resolved splice position.</summary>
    public int Start { get; }

    /// <summary>Gets the number of messages removed, when any were removed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RemovedCount { get; }

    /// <summary>Gets messages inserted at the resolved position.</summary>
    public IReadOnlyList<InboxMessageRecord> Inserted => _inserted;

    /// <summary>Gets whether the removal cancelled pending work.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InboxSpliceOutcome? Outcome { get; }
}
