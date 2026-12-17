using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// 一次 <c>tool/call</c> 与它（可能缺席）的 <c>tool/result</c> 配对结果，以及录制带需要的派生事实。
/// </summary>
/// <param name="Call">durable 调用事实（turn/step/callId/name/arguments/replay/identity）。</param>
/// <param name="CallSeq">调用事件的 seq。</param>
/// <param name="CallTime">调用事件的时刻。</param>
/// <param name="Result">结果消息；未应答时为 <see langword="null"/>。</param>
/// <param name="ResultSeq">结果事件的 seq。</param>
/// <param name="ResultTime">结果事件的时刻。</param>
/// <param name="Synthetic">结果是否由 <see cref="ToolCallRecovery"/> 合成（不是真实工具执行）。</param>
public sealed record ToolCallPairingResult(
    ToolCallEventData Call,
    SessionSeq CallSeq,
    long CallTime,
    ChatMessage? Result,
    SessionSeq? ResultSeq,
    long? ResultTime,
    bool Synthetic)
{
    /// <summary>该调用是否拿到了结果（真实或合成）。</summary>
    public bool Answered => Result is not null;

    /// <summary>结果耗时（毫秒）；未应答或时刻不可比时为 <see langword="null"/>。</summary>
    public long? DurationMs
        => Result is not null && ResultTime is { } time && time >= CallTime ? time - CallTime : null;
}

/// <summary>
/// 会话日志里 <c>tool/call</c> ↔ <c>tool/result</c> 的配对与派生事实：录制带导出（#1237 D09）与
/// Evolution 回放抽取（#464）共用同一份实现，避免两套配对逻辑漂移。
/// </summary>
/// <remarks>
/// 位置在 Service Definition 程序集而不是 <c>Longe.Debug</c>：消费方之一是
/// <c>Longe.Evolution.Local</c>，而 <c>Longe.Debug</c> 依赖 <c>Longe.Diagnostics</c>、
/// 后者又依赖 <c>Longe.Evolution.Local</c>——放进调试面会成项目循环。这里与
/// <see cref="ToolCallRecovery"/>、<see cref="SessionImageReferences"/> 同处一层：
/// 都是「契约事件流上的纯语义工具」，只依赖 <see cref="SessionEvent"/> 与
/// Microsoft.Extensions.AI 的消息类型，无 I/O、无状态。
/// </remarks>
/// <remarks>
/// <para>
/// 配对键是 <c>callId</c>：<c>tool/result</c> 的载荷是完整的 tool-role <see cref="ChatMessage"/>，
/// callId 只在它的 <see cref="FunctionResultContent"/> 里。同一个 callId 出现多条结果时取**第一条**
/// （durable 日志对同一 call 只追加一次结果；重写场景下先到的就是模型看到的那条）。
/// </para>
/// <para>
/// 合成结果（<see cref="ToolCallRecovery"/> 为未应答调用补写的 <c>tool/result</c>）也计入配对——
/// 那正是「当时模型看到的东西」；它靠 message-id 的 <c>interrupted-tool-result-</c>/
/// <c>forked-tool-result-</c> 前缀，或 durable 失败码 <see cref="ToolFailureCodes.ToolNotStarted"/>/
/// <see cref="ToolFailureCodes.ToolOutcomeUnknown"/> 识别。
/// </para>
/// <para>
/// 副作用过滤（<see cref="IsSideEffectFree"/>）只在 Evolution 抽取里使用：保守地把含 URL
/// （出网）或绝对路径（写工作区外）的参数判为不可回放。
/// </para>
/// </remarks>
public static class ToolCallPairing
{
    /// <summary>合成 <c>tool/result</c> 的 message-id 前缀（<see cref="OpenTurnCloseCause.Interrupted"/>）。</summary>
    public const string InterruptedResultMessageIdPrefix = "interrupted-tool-result-";

    /// <summary>合成 <c>tool/result</c> 的 message-id 前缀（<see cref="OpenTurnCloseCause.Forked"/>）。</summary>
    public const string ForkedResultMessageIdPrefix = "forked-tool-result-";

    /// <summary>
    /// 按 <c>callId</c> 配对整段日志里的调用与结果，保持调用在日志中的先后顺序。
    /// </summary>
    /// <param name="events">按 seq 升序的事件。</param>
    /// <returns>每个 <c>tool/call</c> 一条配对结果（含未应答的调用）。</returns>
    public static IReadOnlyList<ToolCallPairingResult> Pair(IReadOnlyList<SessionEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var calls = new List<(ToolCallEventData Call, SessionSeq Seq, long Time)>();
        var results = new Dictionary<string, (ChatMessage Message, SessionSeq Seq, long Time)>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            if (item.Type == SessionEventTypes.ToolCall.Name)
            {
                calls.Add((item.ReadData(SessionEventTypes.ToolCall), item.Seq, item.Time));
                continue;
            }

            if (item.Type != SessionEventTypes.ToolResult.Name)
            {
                continue;
            }

            var message = item.ReadData(SessionEventTypes.ToolResult);
            foreach (var content in message.Contents.OfType<FunctionResultContent>())
            {
                if (content.CallId is { Length: > 0 } callId)
                {
                    // 先到的那条就是模型看到的；后续同 callId 的结果不再覆盖。
                    results.TryAdd(callId, (message, item.Seq, item.Time));
                }
            }
        }

        var paired = new List<ToolCallPairingResult>(calls.Count);
        foreach (var (call, seq, time) in calls)
        {
            if (results.TryGetValue(call.CallId, out var result))
            {
                paired.Add(new ToolCallPairingResult(
                    call, seq, time, result.Message, result.Seq, result.Time, IsSyntheticResult(result.Message)));
            }
            else
            {
                paired.Add(new ToolCallPairingResult(call, seq, time, null, null, null, false));
            }
        }

        return paired;
    }

    /// <summary>
    /// 该配对是否值得作为回放样本：参数没有外部副作用，且有已落盘结果。
    /// </summary>
    /// <param name="pairing">配对结果。</param>
    /// <returns>可作稳定样本时为 <see langword="true"/>。</returns>
    public static bool IsStableSample(ToolCallPairingResult pairing)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        return pairing.Answered && IsSideEffectFree(pairing.Call.Arguments);
    }

    /// <summary>
    /// 副作用判定（保守）：参数文本含 URL（出网副作用）或绝对路径（写工作区外）即视为不可回放。
    /// </summary>
    /// <param name="arguments">模型产出的原始参数 JSON 文本。</param>
    /// <returns>没有已知外部副作用时为 <see langword="true"/>。</returns>
    public static bool IsSideEffectFree(string arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return !arguments.Contains("://", StringComparison.Ordinal)
            && !arguments.Contains("\"/") // POSIX 绝对路径（JSON 字符串开头为 "/）
            && !arguments.Contains(":\\", StringComparison.Ordinal); // Windows 盘符路径
    }

    /// <summary>
    /// 参数的确定性哈希：先做规范化（对象键递归排序、数组保序、空白剔除），再算 SHA-256。
    /// 同一份语义参数无论键序、空白如何书写都得到同一个 <c>sha256:&lt;hex&gt;</c>。
    /// </summary>
    /// <param name="arguments">模型产出的原始参数 JSON 文本。</param>
    /// <returns><c>sha256:&lt;hex&gt;</c>。</returns>
    public static string ArgumentsHash(string arguments) => Hash(arguments);

    /// <summary>
    /// 任意 JSON 文本的确定性哈希（<see cref="Canonical"/> 之后取 SHA-256）。
    /// </summary>
    /// <param name="json">任意 JSON 文本；不是合法 JSON 时按原文参与哈希。</param>
    /// <returns><c>sha256:&lt;hex&gt;</c>。</returns>
    public static string Hash(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(json)));
        return "sha256:" + Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// 参数 JSON 的规范形：对象键按 ordinal 升序重排、数组按原序、数字保留原始文本、
    /// 非法 JSON 原样返回（仍然确定性）。
    /// </summary>
    /// <param name="json">任意 JSON 文本。</param>
    /// <returns>稳定字符串。</returns>
    public static string Canonical(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            return Canonical(document.RootElement);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>把一个 JSON 元素写成规范形（见 <see cref="Canonical(string)"/>）。</summary>
    /// <param name="element">JSON 元素。</param>
    /// <returns>稳定字符串。</returns>
    public static string Canonical(JsonElement element)
    {
        var builder = new StringBuilder();
        Write(builder, element);
        return builder.ToString();

        static void Write(StringBuilder builder, JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    builder.Append('{');
                    var first = true;
                    foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (!first)
                        {
                            builder.Append(',');
                        }

                        first = false;
                        builder.Append(JsonSerializer.Serialize(property.Name)).Append(':');
                        Write(builder, property.Value);
                    }

                    builder.Append('}');
                    break;
                case JsonValueKind.Array:
                    builder.Append('[');
                    var index = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        if (index++ > 0)
                        {
                            builder.Append(',');
                        }

                        Write(builder, item);
                    }

                    builder.Append(']');
                    break;
                case JsonValueKind.String:
                    builder.Append(JsonSerializer.Serialize(element.GetString()));
                    break;
                case JsonValueKind.Number:
                    builder.Append(element.GetRawText());
                    break;
                case JsonValueKind.True:
                    builder.Append("true");
                    break;
                case JsonValueKind.False:
                    builder.Append("false");
                    break;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    builder.Append("null");
                    break;
                default:
                    builder.Append(element.GetRawText());
                    break;
            }
        }
    }

    /// <summary>
    /// 结果消息是否是 <see cref="ToolCallRecovery"/> 合成的（不是真实工具执行）。
    /// </summary>
    /// <param name="message">tool/result 载荷。</param>
    /// <returns>合成结果为 <see langword="true"/>。</returns>
    public static bool IsSyntheticResult(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.MessageId is { Length: > 0 } id
            && (id.StartsWith(InterruptedResultMessageIdPrefix, StringComparison.Ordinal)
                || id.StartsWith(ForkedResultMessageIdPrefix, StringComparison.Ordinal)))
        {
            return true;
        }

        return FailureCode(message) is ToolFailureCodes.ToolNotStarted or ToolFailureCodes.ToolOutcomeUnknown;
    }

    /// <summary>结果是否带工具失败标记（<c>longe.tool.failure</c> 或 durable <c>error</c>）。</summary>
    /// <param name="message">tool/result 载荷。</param>
    /// <returns>失败时为 <see langword="true"/>。</returns>
    public static bool IsErrorResult(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return FailureCode(message) is not null
            || message.AdditionalProperties?.ContainsKey(SessionEventTypes.ToolResultErrorProperty) == true;
    }

    /// <summary>结果上记录的工具失败码；没有失败标记时为 <see langword="null"/>。</summary>
    /// <param name="message">tool/result 载荷。</param>
    /// <returns>失败码（如 <c>TOOL_ERROR</c>）。</returns>
    public static string? FailureCode(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        foreach (var content in message.Contents.OfType<FunctionResultContent>())
        {
            if (content.AdditionalProperties?.TryGetValue(ToolExecutionOutcome.FailureProperty, out var raw) == true
                && raw is JsonElement element
                && element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String)
            {
                return code.GetString();
            }
        }

        return null;
    }

    /// <summary>
    /// 结果基线的紧凑描述：<c>{"ok":bool,"content":&lt;结果正文&gt;}</c>。结果正文为
    /// <see cref="FunctionResultContent.Result"/> 的原始序列化（单内容取自身，多内容取数组）。
    /// </summary>
    /// <param name="message">tool/result 载荷。</param>
    /// <returns>紧凑基线 JSON。</returns>
    public static JsonElement DescribeResult(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var contents = message.Contents.OfType<FunctionResultContent>().ToArray();
        var payload = contents.Length == 1
            ? JsonSerializer.SerializeToElement(contents[0].Result)
            : JsonSerializer.SerializeToElement(contents.Select(c => c.Result).ToArray());
        return JsonSerializer.SerializeToElement(new { ok = !IsErrorResult(message), content = payload });
    }

    /// <summary>
    /// function-call content 上持久「wire 原始 arguments 文本」的属性名。值必须与
    /// <c>Longe.Llm.LlmContentProperties.RawToolArguments</c> 逐字一致；调试面不引用 LLM 运行时，
    /// 因此在这里重新声明这个 durable wire 名（由 <c>DebugTapeTests</c> 断言两处一致）。
    /// </summary>
    public const string RawToolArgumentsProperty = "longe.llm.raw-tool-arguments";

    /// <summary>取出 <see cref="FunctionCallContent"/> 的原始 arguments 文本（wire 原样优先）。</summary>
    /// <param name="call">function call 内容。</param>
    /// <returns>原始参数文本；无法还原时为 <see langword="null"/>。</returns>
    public static string? RawArguments(FunctionCallContent call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.AdditionalProperties?.TryGetValue(RawToolArgumentsProperty, out var raw) == true)
        {
            // AdditionalProperties 经 durable JSON 往返后是 JsonElement（字符串种类）；
            // 进程内直接构造时可能是 string。两种都按原文本读。
            switch (raw)
            {
                case string text:
                    return text;
                case JsonElement { ValueKind: JsonValueKind.String } element:
                    return element.GetString();
            }
        }

        return call.Arguments is null ? null : JsonSerializer.Serialize(call.Arguments);
    }
}
