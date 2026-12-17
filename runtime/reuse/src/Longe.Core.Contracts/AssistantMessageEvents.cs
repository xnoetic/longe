using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// 一个完整 durable <c>assistant/message</c> payload。<see cref="Interrupted"/> 为 true 时，
/// 消息是取消流式请求后对已交付 text/reasoning 前缀的收尾快照，只引用当次尝试的
/// <c>assistant/chunk</c> 事件；未派发的 tool call 不保留。
/// </summary>
public sealed class AssistantMessageEventData
{
    private readonly JsonElement _message;

    /// <summary>从 model-facing assistant message 创建 detached event payload。</summary>
    /// <param name="message">要持久化的完整 assistant-role message。</param>
    /// <param name="interrupted">是否为取消收尾产生的前缀快照。</param>
    public AssistantMessageEventData(ChatMessage message, bool interrupted = false)
    {
        _message = SessionEventTypes.SnapshotAssistantMessage(message);
        Interrupted = interrupted;
    }

    /// <summary>从 detached durable JSON 恢复 event payload。</summary>
    /// <param name="messageJson">完整 assistant-role message JSON。</param>
    /// <param name="interrupted">是否为取消收尾产生的前缀快照。</param>
    [JsonConstructor]
    public AssistantMessageEventData(JsonElement messageJson, bool interrupted = false)
    {
        _message = messageJson.Clone();
        _ = SessionEventTypes.ReadAssistantMessage(_message);
        Interrupted = interrupted;
    }

    /// <summary>获取 detached durable message JSON。</summary>
    [JsonPropertyName("message")]
    public JsonElement MessageJson => _message.Clone();

    /// <summary>获取新 materialize 的完整 assistant-role message。</summary>
    [JsonIgnore]
    public ChatMessage Message => MaterializeMessage();

    /// <summary>获取该消息是否为取消流式请求后的 durable 前缀收尾。</summary>
    public bool Interrupted { get; }

    /// <summary>创建一个与 durable snapshot 分离的 model-facing message。</summary>
    /// <returns>新 materialize 的 assistant-role message。</returns>
    public ChatMessage MaterializeMessage() => SessionEventTypes.ReadAssistantMessage(_message);
}
