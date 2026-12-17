using System.Text.Json;

namespace Longe.Core;

/// <summary>一次 <c>developer/message</c> 记录的工具增量（上游 <c>{messageId, additions}</c>）。</summary>
/// <param name="MessageId">该更新的 developer message id。</param>
/// <param name="Additions">从引用的 request/header 解析出的完整工具定义（按块顺序）。</param>
public sealed record ToolHistoryUpdate(
    string MessageId,
    IReadOnlyList<ToolSchemaSnapshot> Additions);

/// <summary>
/// 当前声明序列的 request 投影输入（上游 <c>ToolHistory</c>）：baseline 声明加上按序
/// developer/message 记录的增量。缺省/不完整历史由 <see cref="ToolHistoryProjection.Snapshot"/>
/// 回落为 <c>{tools: active, updates: []}</c>。
/// </summary>
/// <param name="Tools">当前 series baseline 的工具声明。</param>
/// <param name="Updates">本 series 内按序记录的 developer/message 增量。</param>
public sealed record ToolHistory(
    IReadOnlyList<ToolSchemaSnapshot> Tools,
    IReadOnlyList<ToolHistoryUpdate> Updates)
{
    /// <summary><see cref="ChatOptions"/> 之外的进程内传递键（对齐 <c>longe:prepared-request</c> 惯例）。</summary>
    public const string ChatOptionsKey = "longe:tool-history";
}

/// <summary>独立折叠 request/header 与 developer/message 的增量声明历史（dsh <c>ToolHistoryProjection</c>）。</summary>
public sealed class ToolHistoryProjection
{
    private readonly Dictionary<SessionSeq, IReadOnlyList<ToolSchemaSnapshot>> _headers = [];
    private Dictionary<string, ToolSchemaSnapshot> _declared = new(StringComparer.Ordinal);
    private IReadOnlyList<ToolSchemaSnapshot> _active = [];
    private HashSet<string> _available = new(StringComparer.Ordinal);
    private SessionSeq? _baselineSeq;
    private ToolHistory _history = new([], []);

    /// <summary>按日志序消费下一条已提交事件（含重放期继承事件）。</summary>
    public void Apply(SessionEvent item)
    {
        if (item.Type == SessionEventTypes.RequestHeader.Name)
        {
            var data = item.ReadData(SessionEventTypes.RequestHeader);
            var tools = data.Header.Tools ?? (IReadOnlyList<ToolSchemaSnapshot>)[];
            _headers[item.Seq] = tools;
            // 保留下来的名字若换了个定义，前缀复用即失效；未变的恢复名由记录的 addition 重新提供。
            var redeclared = tools.Any(tool =>
                _declared.TryGetValue(tool.Name, out var before)
                && !SchemaEquals(before, tool));
            if (_baselineSeq is null || data.Reason == RequestHeaderReason.Series || data.StartsSeries || redeclared)
            {
                _baselineSeq = item.Seq;
                _declared = tools.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
                _history = new ToolHistory(tools, []);
                _available = new HashSet<string>(tools.Select(tool => tool.Name), StringComparer.Ordinal);
            }

            _active = tools;
        }
        else if (item.Type == SessionEventTypes.DeveloperMessage.Name)
        {
            var data = item.ReadData(SessionEventTypes.DeveloperMessage);
            var definitions = data.HeaderSeq is { } seq
                ? _headers.GetValueOrDefault(seq)
                : null;
            var additions = new List<ToolSchemaSnapshot>();
            foreach (var content in data.Message.Contents)
            {
                if (content is not ToolAdditionContent addition)
                {
                    continue;
                }

                var tool = definitions?.FirstOrDefault(candidate => candidate.Name == addition.ToolName);
                if (tool is null)
                {
                    throw new InvalidDataException($"tool history: missing definition for {addition.ToolName}");
                }

                additions.Add(tool);
            }

            foreach (var tool in additions)
            {
                _declared[tool.Name] = tool;
            }

            foreach (var content in data.Message.Contents)
            {
                switch (content)
                {
                    case ToolAdditionContent addition:
                        _available.Add(addition.ToolName);
                        break;
                    case ToolRemovalContent removal:
                        _available.Remove(removal.ToolName);
                        break;
                }
            }

            _history = _history with
            {
                Updates = [.. _history.Updates, new ToolHistoryUpdate(
                    data.Message.MessageId ?? "", additions)],
            };
        }
    }

    /// <summary>读取不可变快照；后续事件不改写已返回的值。</summary>
    /// <returns>当前 series 的 baseline 声明与已解析增量。</returns>
    /// <remarks>早于工具增量发射写出的 session 存在没有对应 update 的 header：active 与
    /// available 不一致时回落为 <c>{tools: active, updates: []}</c>（上游 <c>snapshot()</c>）。</remarks>
    public ToolHistory Snapshot()
    {
        if (_active.Count != _available.Count || _active.Any(tool => !_available.Contains(tool.Name)))
        {
            return new ToolHistory(_active, []);
        }

        return _history;
    }

    private static bool SchemaEquals(ToolSchemaSnapshot left, ToolSchemaSnapshot right)
        => JsonElement.DeepEquals(SchemaCodec.Serialize(left), SchemaCodec.Serialize(right));

    private static readonly Utf16JsonCodec<ToolSchemaSnapshot> SchemaCodec =
        Utf16Json.CreateCodec(CoreJsonContext.Default.ToolSchemaSnapshot);
}
