using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// <c>developer/message</c> 事件载荷（dsh <c>{turn, step, message, headerSeq?}</c>）：
/// 一次写入新 request/header 时相对 baseline 的工具名集合差集，additions 在前 removals 在后；
/// <see cref="HeaderSeq"/> 仅在存在 additions 时指向定义这些 addition 的 header。
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DeveloperMessageEventData
{
    private readonly JsonElement _message;
    private readonly ChatMessage? _materialized;

    /// <summary>从 model-facing developer message 创建 detached event payload。</summary>
    /// <param name="turn">持有该变更的 open turn。</param>
    /// <param name="step">持有该变更的 open step。</param>
    /// <param name="message">完整 developer-role message（只含 tool-update 块）。</param>
    /// <param name="headerSeq">定义全部 tool-addition 的 request/header；仅 additions 非空时提供。</param>
    public DeveloperMessageEventData(
        long turn,
        long step,
        ChatMessage message,
        SessionSeq? headerSeq = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        _message = SessionEventTypes.SnapshotDeveloperMessage(message);
        Turn = turn;
        Step = step;
        HeaderSeq = headerSeq;
        ValidateHeaderSeq(headerSeq, message, nameof(headerSeq));
    }

    /// <summary>从 detached durable JSON 恢复 event payload。</summary>
    /// <param name="turn">持有该变更的 open turn。</param>
    /// <param name="step">持有该变更的 open step。</param>
    /// <param name="messageJson">完整 developer-role message JSON。</param>
    /// <param name="headerSeq">定义全部 tool-addition 的 request/header；仅 additions 非空时提供。</param>
    [JsonConstructor]
    public DeveloperMessageEventData(
        long turn,
        long step,
        JsonElement messageJson,
        SessionSeq? headerSeq = null)
    {
        _message = messageJson.Clone();
        _materialized = SessionEventTypes.ReadDeveloperMessage(_message);
        Turn = turn;
        Step = step;
        HeaderSeq = headerSeq;
        ValidateHeaderSeq(headerSeq, _materialized, nameof(headerSeq));
    }

    /// <summary>Gets the turn that owns this incremental change.</summary>
    public long Turn { get; }

    /// <summary>Gets the step that owns this incremental change.</summary>
    public long Step { get; }

    /// <summary>获取 detached durable message JSON。</summary>
    [JsonPropertyName("message")]
    public JsonElement MessageJson => _message.Clone();

    /// <summary>获取定义全部 tool-addition 的 request/header seq；removal-only 更新缺席。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SessionSeq? HeaderSeq { get; }

    /// <summary>获取新 materialize 的完整 developer-role message。</summary>
    [JsonIgnore]
    public ChatMessage Message => _materialized ?? Materialize();

    private ChatMessage Materialize() => SessionEventTypes.ReadDeveloperMessage(_message);

    private static void ValidateHeaderSeq(SessionSeq? headerSeq, ChatMessage message, string parameterName)
    {
        var hasAdditions = message.Contents.Any(content => content is ToolAdditionContent);
        if (hasAdditions != (headerSeq is not null))
        {
            throw new ArgumentException(
                hasAdditions
                    ? "A developer/message with tool-addition blocks requires headerSeq."
                    : "A developer/message without tool-addition blocks cannot carry headerSeq.",
                parameterName);
        }
    }
}
