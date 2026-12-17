using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>Provider-neutral additional-property keys used on Microsoft.Extensions.AI content.</summary>
public static class LlmContentProperties
{
    /// <summary>
    /// Preserves the exact JSON text emitted by a provider for one tool call's arguments.
    /// </summary>
    public const string RawToolArguments = "longe.llm.raw-tool-arguments";

    /// <summary>
    /// Provider-owned replay envelope attached to a durable assistant message or a
    /// streaming update; adapters re-emit protocol-required per-block metadata
    /// (signatures, thinking payloads) from it on the next request.
    /// </summary>
    public const string ReplayState = "longe:replay";

    /// <summary>
    /// Marks the first update belonging to one upstream content block; the string
    /// value is the wire block kind (<c>text</c>/<c>reasoning</c>/<c>tool-call</c>).
    /// Stream consumers that realign per-block replay state record the kind order
    /// from this marker instead of inferring block boundaries from contents.
    /// </summary>
    public const string StreamBlock = "longe:llm-stream-block";

    /// <summary>
    /// 序列化回传的 tool-call arguments：优先回放 provider 的原始 JSON 文本
    /// （<see cref="RawToolArguments"/>，会话快照读回后为 <see cref="JsonElement"/>），
    /// 缺失时回退到重新序列化 <see cref="FunctionCallContent.Arguments"/>。
    /// </summary>
    /// <param name="call">模型发出的工具调用内容。</param>
    /// <returns>用于 wire 回传的 arguments JSON 文本。</returns>
    public static string SerializeArguments(FunctionCallContent call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.AdditionalProperties?.TryGetValue(RawToolArguments, out var raw) == true)
        {
            if (raw is string text)
            {
                return text;
            }

            if (raw is JsonElement { ValueKind: JsonValueKind.String } element)
            {
                return element.GetString() ?? "";
            }
        }

        return call.Arguments is null ? "{}" : JsonSerializer.Serialize(call.Arguments);
    }
}
