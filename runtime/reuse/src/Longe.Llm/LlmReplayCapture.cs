using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>
/// 单个流式尝试的 replay envelope 采集器（上游 <c>BlockAssembler._replayState</c>
/// 与 <c>assembled()</c> 的对齐纪律，dsh 39163dd30f）。
/// <para>
/// 两种 envelope 形状并存：<c>{version, adapter, route, model, items}</c>
/// items-envelope 的 items 非位置化（恢复时整体注入），逐 update 追加合并；
/// <c>{response, blocks}</c> verbatim envelope 的 blocks 按流式块序一一对位，
/// last-wins，提交前重排到 durable content 顺序。
/// </para>
/// <para>
/// AgentLoop 保持流块顺序，多个同类块各自保留对应的 replay 条目。
/// 兼容 MEAI 聚合路径时，若同类内容已合并为单块则归并 replay，
/// reasoning 取最后一个非空 signature。无法对位时丢弃 envelope。
/// </para>
/// </summary>
public sealed class LlmReplayCapture
{
    private readonly List<JsonElement> _items = [];
    private JsonElement? _itemsTemplate;
    private JsonElement? _verbatim;

    /// <summary>采集一条 update 上 provider 放置的 replay envelope。</summary>
    /// <param name="update">刚到达的流式 update。</param>
    public void Accept(ChatResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.AdditionalProperties?.TryGetValue(LlmContentProperties.ReplayState, out var raw) != true
            || raw is not JsonElement element
            || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (element.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array
            && element.TryGetProperty("adapter", out var adapter)
            && adapter.ValueKind == JsonValueKind.String)
        {
            // items-envelope：非位置化，跨 update 追加；模板取首份 envelope。
            _itemsTemplate ??= element.Clone();
            foreach (var item in items.EnumerateArray())
            {
                _items.Add(item.Clone());
            }

            return;
        }

        // verbatim envelope（如 DeepSeek Messages 的 {response, blocks}）：last-wins。
        _verbatim = element.Clone();
    }

    /// <summary>
    /// 生成可挂到 durable assistant 消息的 envelope；对位失败返回
    /// <see langword="null"/>（静默丢弃，不阻断提交）。
    /// </summary>
    /// <param name="streamBlockKinds">本尝试按到达顺序记录的流块 kind（text/reasoning/tool-call）。</param>
    /// <param name="committedContents">最终提交进 assistant 消息的 contents（含 UsageContent 等尾部项）。</param>
    /// <param name="toolCallsDropped">
    /// 提交按上游 max-tokens 规则剔除了全部流式 tool call（<c>assembled()</c> 的 keep/drop
    /// 决策）：verbatim envelope 中对应的 tool-call 条目随之剪除，其余条目照常对位；
    /// 没有 per-block 条目的 envelope 原样保留。
    /// </param>
    /// <returns>对齐后的 envelope；无 envelope 或对位失败时为 <see langword="null"/>。</returns>
    public JsonElement? Complete(
        IReadOnlyList<string> streamBlockKinds,
        IReadOnlyList<AIContent> committedContents,
        bool toolCallsDropped = false)
    {
        ArgumentNullException.ThrowIfNull(streamBlockKinds);
        ArgumentNullException.ThrowIfNull(committedContents);
        if (_itemsTemplate is { } template)
        {
            return RebuildItemsEnvelope(template);
        }

        if (_verbatim is not { } envelope)
        {
            return null;
        }

        if (!envelope.TryGetProperty("blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
        {
            return envelope;
        }

        return Realign(envelope, blocks, streamBlockKinds, committedContents, toolCallsDropped);
    }

    private JsonElement RebuildItemsEnvelope(JsonElement template)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in template.EnumerateObject())
            {
                if (property.NameEquals("items"))
                {
                    writer.WriteStartArray("items");
                    foreach (var item in _items)
                    {
                        item.WriteTo(writer);
                    }

                    writer.WriteEndArray();
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize<JsonElement>(stream.ToArray());
    }

    // 把流式 blocks 序重排到 durable contents 序；任何不可对位一律丢弃。
    private static JsonElement? Realign(
        JsonElement envelope,
        JsonElement blocks,
        IReadOnlyList<string> streamBlockKinds,
        IReadOnlyList<AIContent> committedContents,
        bool toolCallsDropped)
    {
        var stream = blocks.EnumerateArray().ToArray();
        if (stream.Length != streamBlockKinds.Count)
        {
            return null;
        }

        for (var i = 0; i < stream.Length; i++)
        {
            if (stream[i].ValueKind != JsonValueKind.Object
                || !stream[i].TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || type.GetString() != streamBlockKinds[i])
            {
                return null;
            }
        }

        var reasoning = new List<JsonElement>();
        var texts = new List<JsonElement>();
        var calls = new List<JsonElement>();
        for (var i = 0; i < stream.Length; i++)
        {
            switch (streamBlockKinds[i])
            {
                case "reasoning": reasoning.Add(stream[i]); break;
                case "text": texts.Add(stream[i]); break;
                case "tool-call": calls.Add(stream[i]); break;
                default: return null;
            }
        }

        // 上游先对全部流块校验对位，再按 kept 掩码剪除被丢弃的 tool call 条目。
        if (toolCallsDropped)
        {
            calls.Clear();
        }

        var expected = new List<string>();
        foreach (var content in committedContents)
        {
            switch (content)
            {
                case TextReasoningContent: expected.Add("reasoning"); break;
                case TextContent: expected.Add("text"); break;
                case FunctionCallContent: expected.Add("tool-call"); break;
            }
        }

        if (calls.Count != expected.Count(kind => kind == "tool-call")
            || expected.Any(kind => kind == "reasoning") != reasoning.Count > 0
            || expected.Any(kind => kind == "text") != texts.Count > 0)
        {
            return null;
        }

        // 逐块输出按同类块的出现次序一一对应，禁止把最后一份签名复制到每个块。
        // MEAI 聚合只允许同类全部合为一块。部分合并会使签名归属不确定。
        var reasoningCount = expected.Count(kind => kind == "reasoning");
        var textCount = expected.Count(kind => kind == "text");
        if ((reasoningCount > 1 && reasoningCount != reasoning.Count)
            || (textCount > 1 && textCount != texts.Count)) return null;

        var realigned = new List<JsonElement>();
        var callCursor = 0;
        var reasoningCursor = 0;
        var textCursor = 0;
        foreach (var kind in expected)
        {
            switch (kind)
            {
                case "reasoning":
                    realigned.Add(reasoningCount == 1 && reasoning.Count > 1
                        ? MergeReasoning(reasoning) : reasoning[reasoningCursor++]);
                    break;
                case "text":
                    realigned.Add(texts[textCursor++]);
                    break;
                default:
                    realigned.Add(calls[callCursor++]);
                    break;
            }
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in envelope.EnumerateObject())
            {
                if (property.NameEquals("blocks"))
                {
                    writer.WriteStartArray("blocks");
                    foreach (var block in realigned)
                    {
                        block.WriteTo(writer);
                    }

                    writer.WriteEndArray();
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
    }

    // 多条流式 thinking 块合并为一个 durable reasoning content 后，replay 只保
    // 留一条记录；signature 取最后一个非空者（末块签名对应完整 thinking 终态）。
    private static JsonElement MergeReasoning(IReadOnlyList<JsonElement> reasoning)
    {
        JsonElement? signature = null;
        foreach (var block in reasoning)
        {
            if (block.TryGetProperty("signature", out var value) && value.ValueKind == JsonValueKind.String)
            {
                signature = value;
            }
        }

        if (signature is null)
        {
            return reasoning[0];
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "reasoning");
            writer.WritePropertyName("signature");
            signature.Value.WriteTo(writer);
            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
    }
}
