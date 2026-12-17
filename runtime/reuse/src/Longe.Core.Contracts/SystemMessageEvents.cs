using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// 一个 durable <c>system/message</c> surface payload（dsh V3：system prompt 从
/// request/header 迁为 surface node）。空 <c>content</c> 的节点记录“当前无 system
/// prompt”但保留其 surface 位置与 head 保护。
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SystemMessageEventData
{
    private readonly JsonElement _message;

    /// <summary>从 model-facing system message 创建 detached event payload。</summary>
    /// <param name="turn">持有该变更的 open turn。</param>
    /// <param name="step">持有该变更的 open step。</param>
    /// <param name="message">完整 system-role message（只含文本块，可为空）。</param>
    /// <param name="sections">来源准入记录。旧日志可缺席。</param>
    public SystemMessageEventData(long turn, long step, ChatMessage message,
        IReadOnlyList<SystemSectionAdmission>? sections = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        _message = SessionEventTypes.SnapshotSystemMessage(message);
        Sections = SnapshotSections(sections);
        Turn = turn;
        Step = step;
    }

    /// <summary>从 detached durable JSON 恢复 event payload。</summary>
    /// <param name="turn">持有该变更的 open turn。</param>
    /// <param name="step">持有该变更的 open step。</param>
    /// <param name="messageJson">完整 system-role message JSON。</param>
    /// <param name="sections">来源准入记录。旧日志可缺席。</param>
    [JsonConstructor]
    public SystemMessageEventData(long turn, long step, JsonElement messageJson,
        IReadOnlyList<SystemSectionAdmission>? sections = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        _ = SessionEventTypes.ReadSystemMessage(messageJson);
        _message = messageJson.Clone();
        Sections = SnapshotSections(sections);
        Turn = turn;
        Step = step;
    }

    /// <summary>
    /// 从当前 surface 按来源折叠已接受的指令。旧式完整文本设为一个独立来源，
    /// 仅供恢复原请求；下一次真实组装会以当前来源重建。
    /// </summary>
    public static IReadOnlyList<PromptSectionSnapshot> EffectiveSections(IReadOnlyList<SessionEvent> surface)
    {
        var effective = new Dictionary<string, PromptSectionSnapshot>(StringComparer.Ordinal);
        foreach (var node in surface)
        {
            if (node.Type != SessionEventTypes.SystemMessage.Name) continue;
            var data = node.ReadData(SessionEventTypes.SystemMessage);
            var message = data.Message;
            if (data.Sections is not { } sections)
            {
                if (message.Contents.Count > 0)
                {
                    effective.Clear();
                    effective.Add("legacy", new PromptSectionSnapshot("legacy", message.Text));
                }

                continue;
            }

            foreach (var section in sections)
            {
                if (section.ContentIndex is not { } index)
                {
                    effective.Remove(section.Name);
                    continue;
                }

                effective[section.Name] = new PromptSectionSnapshot(section.Name, ((TextContent)message.Contents[index]).Text)
                {
                    Order = section.Order!.Value,
                    Retirement = section.Retirement,
                };
            }
        }

        return effective.Values.OrderBy(s => s.Order).ThenBy(s => s.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>可选来源增量。无本字段的旧式 system 文本继续原样读取。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SystemSectionAdmission>? Sections { get; }

    private IReadOnlyList<SystemSectionAdmission>? SnapshotSections(IReadOnlyList<SystemSectionAdmission>? sections)
    {
        if (sections is null) return null;
        var blocks = MaterializeMessage().Contents;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var used = new HashSet<int>();
        foreach (var section in sections)
        {
            if (section is null || string.IsNullOrWhiteSpace(section.Name) || !seen.Add(section.Name)
                || section.Order.HasValue != section.ContentIndex.HasValue
                || (section.ContentIndex is null && section.NoticeIndex is null)
                || (section.Retirement is not null && string.IsNullOrWhiteSpace(section.Retirement)))
            {
                throw new JsonException("Invalid system section admission.");
            }

            if (section.ContentIndex is { } content) Check(content, false);
            if (section.NoticeIndex is { } notice) Check(notice, true);
        }

        if (used.Count != blocks.Count)
        {
            throw new JsonException("A system section block has no attribution.");
        }

        return Array.AsReadOnly(sections.ToArray());

        void Check(int index, bool notice)
        {
            if (index < 0 || index >= blocks.Count || !used.Add(index)
                || (notice && string.IsNullOrWhiteSpace(((TextContent)blocks[index]).Text)))
            {
                throw new JsonException("Invalid system section block reference.");
            }
        }
    }

    /// <summary>在模型边界统一选择段落分隔符。日志继续保留独立内容块与通知索引。</summary>
    internal ChatMessage? ProjectMessage()
    {
        var raw = MaterializeMessage();
        if (Sections is null) return raw.Contents.Count == 0 ? null : raw;
        var text = string.Join("\n\n", raw.Contents.Cast<TextContent>().Select(block => block.Text).Where(t => t.Length > 0));
        return text.Length == 0 ? null : new ChatMessage(ChatRole.System, text);
    }

    /// <summary>获取持有该变更的 open turn。</summary>
    public long Turn { get; }

    /// <summary>获取持有该变更的 open step。</summary>
    public long Step { get; }

    /// <summary>获取 detached durable message JSON。</summary>
    [JsonPropertyName("message")]
    public JsonElement MessageJson => _message.Clone();

    /// <summary>获取新 materialize 的完整 system-role message。</summary>
    [JsonIgnore]
    public ChatMessage Message => MaterializeMessage();

    /// <summary>创建一个与 durable snapshot 分离的 model-facing message。</summary>
    /// <returns>新 materialize 的 system-role message。</returns>
    public ChatMessage MaterializeMessage() => SessionEventTypes.ReadSystemMessage(_message);
}

/// <summary>一个来源的准入记录。退役仅含名称与通知索引，通知绝不参与有效文本折叠。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SystemSectionAdmission(
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Order = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ContentIndex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? NoticeIndex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Retirement = null);
