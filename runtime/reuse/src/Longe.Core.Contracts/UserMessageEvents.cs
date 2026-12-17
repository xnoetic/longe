using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>一个完整、带 producer attribution 的 durable <c>user/message</c> payload。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UserMessageEventData
{
    private readonly JsonElement _message;

    /// <summary>从 model-facing user message 创建 detached event payload。</summary>
    /// <param name="message">要持久化的完整 user-role message（只含文本块）。</param>
    /// <param name="source">产生该消息的 durable producer attribution。</param>
    /// <param name="attachments">按交错顺序引用的图片附件块；无图为空。</param>
    /// <param name="provenance">结构化 non-human 来源。</param>
    /// <param name="messageId">可选 inbox occurrence id。</param>
    /// <param name="files">按交错顺序引用的文件附件块；无文件为空。</param>
    public UserMessageEventData(
        ChatMessage message,
        InboxMessageSource source,
        IReadOnlyList<MessageAttachment>? attachments = null,
        InboxMessageProvenance? provenance = null,
        string? messageId = null,
        UserMessageIdentity? identity = null,
        IReadOnlyList<MessageFileAttachment>? files = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = new InboxMessage("validate", message, source, attachments, provenance, files: files);
        _message = SessionEventTypes.SnapshotUserMessage(message);
        Source = source;
        Identity = identity;
        Provenance = provenance;
        (Attachments, var validatedFiles) = SessionEventTypes.ValidateMessageAttachments(
            message,
            attachments,
            files,
            nameof(attachments));
        // files 为空时序列化必须缺席而非 []：Disallow 读者会拒绝未知键，optional
        // same-version 语义要求无文件的事件与旧格式逐字节同形。
        Files = validatedFiles.Count == 0 ? null : validatedFiles;
        MessageId = NormalizeMessageId(messageId);
    }

    /// <summary>从 detached durable JSON 恢复 event payload。</summary>
    /// <param name="messageJson">完整 user-role message JSON。</param>
    /// <param name="source">产生该消息的 durable producer attribution。</param>
    /// <param name="attachments">按交错顺序引用的图片附件块。</param>
    /// <param name="provenance">结构化 non-human 来源。</param>
    /// <param name="messageId">可选 inbox occurrence id。</param>
    /// <param name="files">按交错顺序引用的文件附件块。</param>
    [JsonConstructor]
    public UserMessageEventData(
        JsonElement messageJson,
        InboxMessageSource source,
        IReadOnlyList<MessageAttachment>? attachments = null,
        InboxMessageProvenance? provenance = null,
        string? messageId = null,
        UserMessageIdentity? identity = null,
        IReadOnlyList<MessageFileAttachment>? files = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var message = SessionEventTypes.ReadUserMessage(messageJson);
        _ = new InboxMessage("validate", message, source, attachments, provenance, files: files);
        _message = messageJson.Clone();
        Source = source;
        Identity = identity;
        Provenance = provenance;
        (Attachments, var validatedFiles) = SessionEventTypes.ValidateMessageAttachments(
            message,
            attachments,
            files,
            nameof(attachments));
        Files = validatedFiles.Count == 0 ? null : validatedFiles;
        MessageId = NormalizeMessageId(messageId);
    }

    /// <summary>获取 detached durable message JSON。</summary>
    [JsonPropertyName("message")]
    public JsonElement MessageJson => _message.Clone();

    /// <summary>获取新 materialize 的完整 user-role message。</summary>
    [JsonIgnore]
    public ChatMessage Message => MaterializeMessage();

    /// <summary>获取 durable producer attribution（未知 kind 与额外字段原样保留）。</summary>
    public InboxMessageSource Source { get; }

    /// <summary>用户消息 occurrence 与原始 Remote 提交的 durable 关联。</summary>
    public UserMessageIdentity? Identity { get; }
    /// <summary>获取结构化 non-human 来源。</summary>
    public InboxMessageProvenance? Provenance { get; }

    /// <summary>获取按交错顺序引用的图片附件块；无图为空列表。</summary>
    public IReadOnlyList<MessageAttachment> Attachments { get; }

    /// <summary>获取按交错顺序引用的文件附件块；无文件时缺席（不写 <c>files:[]</c>）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MessageFileAttachment>? Files { get; }

    /// <summary>获取 inbox occurrence id；旧事件和非 inbox caller 可为空。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MessageId { get; }

    /// <summary>创建一个与 durable snapshot 分离的 model-facing message。</summary>
    /// <returns>新 materialize 的 user-role message。</returns>
    public ChatMessage MaterializeMessage() => SessionEventTypes.ReadUserMessage(_message);

    private static string? NormalizeMessageId(string? messageId)
    {
        if (messageId is null)
        {
            return null;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        return messageId;
    }
}
