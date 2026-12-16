using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>
/// 为单个 tool-call index 累积流式工具调用 fragment；direct 与 generic
/// chat-completions adapter 共享该对象，避免组装语义漂移。
/// <para>
/// <c>id</c> 与 function <c>name</c> 是 identity 字段：每个 fragment 都经
/// <see cref="AcceptIdentity"/> 合并，只有 non-empty string 能建立 identity；
/// missing、<see langword="null"/> 与 empty（<c>""</c>）都表示无更新，不能
/// 清空既有值。相同 non-empty identity 重发幂等；不同 non-empty id/name 以
/// <see cref="LlmErrorCodes.MalformedResponse"/> fail loud，两个 adapter 都不
/// 静默改名，也不把两个 call 混入一个 accumulator。
/// </para>
/// <para>
/// Arguments 是 append 字段：missing 或 <see langword="null"/> fragment 不
/// 追加内容。构造终止态 content 时必须已有完整 identity；始终缺 id/name 映射为
/// <see cref="LlmErrorCodes.MalformedResponse"/>，参数不是 JSON 对象则为
/// <see cref="LlmErrorCodes.InvalidToolArguments"/>。
/// </para>
/// </summary>
public sealed class StreamedToolCall
{
    private readonly StringBuilder _arguments = new();

    /// <summary>为一个 wire index 创建空 accumulator。</summary>
    /// <param name="index">作为 accumulator 键的 wire <c>tool_calls[].index</c>。</param>
    public StreamedToolCall(int index) => Index = index;

    /// <summary>获取该 accumulator 对应的 wire index。</summary>
    public int Index { get; }

    /// <summary>
    /// 获取已接受的 <c>ToolCallId</c>；尚未收到 non-empty fragment 时为
    /// <see langword="null"/>。
    /// </summary>
    public string? ToolCallId { get; private set; }

    /// <summary>
    /// 获取已接受的 function name；尚未收到 non-empty fragment 时为
    /// <see langword="null"/>。
    /// </summary>
    public string? Name { get; private set; }

    /// <summary>获取累计后的原始 arguments 文本；永不为 null。</summary>
    public string RawArguments => _arguments.ToString();

    /// <summary>
    /// 对一个 identity 字段应用共享 acceptance policy：只有 non-empty string
    /// 能建立 identity；missing、<see langword="null"/> 与 empty 都保留
    /// <paramref name="current"/>。重发相同值幂等，不同 non-empty 值以
    /// <see cref="LlmErrorCodes.MalformedResponse"/> fail loud。
    /// </summary>
    /// <param name="index">用于定位错误的 tool-call index。</param>
    /// <param name="field">用于定位错误的 identity 字段名（<c>id</c> 或 <c>name</c>）。</param>
    /// <param name="current">此前 fragment 已建立的 identity。</param>
    /// <param name="incoming">当前 fragment 携带的字段；非 non-empty string 均表示无更新。</param>
    /// <returns>当前 fragment 后生效的 identity。</returns>
    public static string? AcceptIdentity(int index, string field, string? current, string? incoming)
    {
        if (string.IsNullOrEmpty(incoming))
        {
            return current;
        }

        if (current is not null && !string.Equals(current, incoming, StringComparison.Ordinal))
        {
            // 冲突策略固定为 fail loud：诊断只标识 index 与字段，不回显任何 fragment 内容。
            throw new LlmException(
                $"streamed tool call at index {index} re-sent a conflicting non-empty {field}",
                LlmErrorCodes.MalformedResponse);
        }

        return incoming;
    }

    /// <summary>
    /// 接受一个 fragment：identity 字段经 <see cref="AcceptIdentity"/> 合并，
    /// arguments 原样追加（<see langword="null"/> 不追加内容）。
    /// </summary>
    /// <param name="id">fragment 携带的 <c>id</c>。</param>
    /// <param name="name">fragment 携带的 function <c>name</c>。</param>
    /// <param name="argumentsFragment">fragment 携带的原始 arguments 文本。</param>
    public void Accept(string? id, string? name, string? argumentsFragment)
    {
        ToolCallId = AcceptIdentity(Index, "id", ToolCallId, id);
        Name = AcceptIdentity(Index, "name", Name, name);
        _arguments.Append(argumentsFragment ?? "");
    }

    /// <summary>
    /// 构造终止态 <see cref="FunctionCallContent"/>：此时 ToolCallId 与 name
    /// 必须完整，累计 arguments 必须是 JSON 对象（empty 表示无参数），并在
    /// <see cref="LlmContentProperties.RawToolArguments"/> 中保留原始文本。
    /// </summary>
    /// <returns>组装后的 function call。</returns>
    public FunctionCallContent ToContent()
    {
        if (string.IsNullOrEmpty(ToolCallId))
        {
            throw MissingIdentity("id");
        }

        if (string.IsNullOrEmpty(Name))
        {
            throw MissingIdentity("name");
        }

        var raw = RawArguments;
        return new FunctionCallContent(ToolCallId, Name, ParseArguments(Index, raw))
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [LlmContentProperties.RawToolArguments] = raw,
            },
        };
    }

    /// <summary>
    /// 解析累计 arguments：empty/whitespace 表示无参数（<c>{}</c>），非对象或非法 JSON
    /// 以 <see cref="LlmErrorCodes.InvalidToolArguments"/> 失败；诊断只标识 index，
    /// 不回显 arguments body。
    /// </summary>
    /// <param name="index">用于定位错误的 tool-call index。</param>
    /// <param name="raw">累计后的原始 arguments 文本。</param>
    /// <returns>解析后的 arguments dictionary。</returns>
    public static IDictionary<string, object?> ParseArguments(int index, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            // No-argument calls may stream an empty payload; treat it as {}.
            return new Dictionary<string, object?>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(raw) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            // 错误文本不得回显 arguments body：结构化诊断只标识 index 与字段。
            throw new LlmException(
                $"streamed tool call at index {index} accumulated malformed arguments",
                LlmErrorCodes.InvalidToolArguments);
        }
    }

    private LlmException MissingIdentity(string field)
        => new(
            $"streamed tool call at index {Index} ended without a non-empty {field}",
            LlmErrorCodes.MalformedResponse);
}
