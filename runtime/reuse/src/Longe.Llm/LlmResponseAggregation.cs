using System.Text;
using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>
/// 非流式 <see cref="ChatResponse"/> 聚合：以 MEAI
/// <see cref="ChatResponseExtensions.ToChatResponseAsync(IAsyncEnumerable{ChatResponseUpdate}, CancellationToken)"/>
/// 为唯一聚合引擎（消息边界、role/ResponseId/ModelId/FinishReason last-wins、
/// 连续同型内容合并），再叠加 Longe 私有合并规则。
/// </summary>
/// <remarks>
/// <para>对标准聚合的损失矩阵与对应规则（#468 范围 1）：</para>
/// <list type="bullet">
/// <item><b>UsageContent</b>：标准聚合把每个 <see cref="UsageContent"/> 经
/// <see cref="UsageDetails.Add"/> 累加进 <c>response.Usage</c>，并把 usage 从
/// message contents 中移除。Longe 各 wire 的 usage update 是<b>累计快照</b>
/// （最后一帧是全量），累加会双重计数；durable 提交形状还要求
/// <see cref="UsageContent"/> 留在 assistant 消息内。规则：喂给标准聚合前剥掉
/// <see cref="UsageContent"/> 并记录 last-wins，聚合后恢复
/// <c>response.Usage</c> 且在消息尾部补回单个 <see cref="UsageContent"/>。</item>
/// <item><b>流式专用 marker</b>：<c>longe:llm-stream-block</c> 与
/// <c>longe:replay</c> 是 per-update 流式状态，不属于聚合结果；wire 从不设置
/// <c>MessageId</c>，标准聚合会把它们倒进 <c>response.AdditionalProperties</c>。
/// 规则：喂给标准聚合前从 update 的 AdditionalProperties 中剥除这两个键。</item>
/// <item><b>内容顺序</b>：标准聚合按到达序保留内容并合并相邻同型块；Longe 的
/// durable 提交形状按 kind 归并（单条 reasoning、单条 text、call 按序、其余尾随）。
/// 规则：聚合后按 durable 提交形状归并——reasoning/text 各自整体合并（空则省）、
/// <see cref="FunctionCallContent"/> 按序原样（含
/// <c>longe.llm.raw-tool-arguments</c> 等 per-content AdditionalProperties）、
/// 其余内容按序尾随、usage 收尾。reasoning 合并时 <c>ProtectedData</c> 取最后一个
/// 非空值，与 MEAI 连续块合并规则一致。</item>
/// <item><b>ResponseId/ModelId/FinishReason</b>：标准聚合 last-wins 填入
/// response 级属性，保留（旧手写聚合丢弃 ResponseId/ModelId）。</item>
/// <item><b>空流</b>：标准聚合对零 update 流返回零消息；Longe 旧聚合固定产出
/// 一条空 assistant 消息，保持不变。</item>
/// </list>
/// </remarks>
public static class LlmResponseAggregation
{
    /// <summary>不属于聚合结果的 per-update marker 键（流式块序与 replay envelope）。</summary>
    private static readonly string[] StreamingOnlyKeys =
    [
        LlmContentProperties.StreamBlock,
        LlmContentProperties.ReplayState,
    ];

    /// <summary>
    /// 把一条流式 update 序列聚合为单个 <see cref="ChatResponse"/>。
    /// </summary>
    /// <param name="updates">流式更新序列。</param>
    /// <param name="onUpdate">
    /// 可选的逐 update 观察器，在剥除流式私有状态<b>之前</b>对每个原始 update
    /// 调用（供调用方收集 replay envelope、流块序等聚合外状态）。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task<ChatResponse> AggregateAsync(
        IAsyncEnumerable<ChatResponseUpdate> updates,
        Action<ChatResponseUpdate>? onUpdate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        UsageDetails? lastUsage = null;
        var response = await Sanitize(updates)
            .ToChatResponseAsync(cancellationToken)
            .ConfigureAwait(false);

        if (response.Messages.Count == 0)
        {
            // 旧聚合形状：空流也产出一条空 assistant 消息。
            response.Messages.Add(new ChatMessage(ChatRole.Assistant, []));
        }

        foreach (var message in response.Messages)
        {
            if (message.Role == ChatRole.Assistant)
            {
                NormalizeContents(message);
            }
        }

        if (lastUsage is not null)
        {
            response.Usage = lastUsage;
            response.Messages[^1].Contents.Add(new UsageContent(lastUsage));
        }

        return response;

        // 剥除 UsageContent（last-wins 由上面恢复）与流式专用 marker 键；
        // 无需改动的 update 原样透传，避免不必要的浅拷贝。
        async IAsyncEnumerable<ChatResponseUpdate> Sanitize(IAsyncEnumerable<ChatResponseUpdate> source)
        {
            await foreach (var update in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                onUpdate?.Invoke(update);

                var sawUsage = false;
                var sawDelta = false;
                List<AIContent>? contents = null;
                foreach (var content in update.Contents)
                {
                    if (content is UsageContent usageContent)
                    {
                        sawUsage = true;
                        lastUsage = usageContent.Details;
                        continue;
                    }

                    // tool-call-delta 是流式专用的 preparing 通道：参数原文已由
                    // stop 时物化的 FunctionCallContent（RawToolArguments）承载，
                    // 聚合进历史会撞上序列化器的未知内容拒绝。
                    if (content is ToolCallDeltaContent)
                    {
                        sawDelta = true;
                        continue;
                    }

                    (contents ??= new List<AIContent>(update.Contents.Count)).Add(content);
                }

                var stripProps = update.AdditionalProperties is { } props && HasStreamingKeys(props);
                if (!sawUsage && !sawDelta && !stripProps)
                {
                    yield return update;
                    continue;
                }

                var cloned = update.Clone();
                cloned.Contents = sawUsage || sawDelta ? (contents ?? []) : update.Contents;
                if (stripProps)
                {
                    var stripped = new AdditionalPropertiesDictionary();
                    foreach (var (key, value) in update.AdditionalProperties!)
                    {
                        if (Array.IndexOf(StreamingOnlyKeys, key) < 0)
                        {
                            stripped[key] = value;
                        }
                    }

                    cloned.AdditionalProperties = stripped.Count > 0 ? stripped : null;
                }

                yield return cloned;
            }
        }
    }

    private static bool HasStreamingKeys(AdditionalPropertiesDictionary properties)
        => properties.ContainsKey(LlmContentProperties.StreamBlock)
            || properties.ContainsKey(LlmContentProperties.ReplayState);

    /// <summary>
    /// 把聚合出的 assistant 消息内容归并到 durable 提交形状：单条 reasoning、
    /// 单条 text、tool call 按序、其余尾随（usage 由调用方 last-wins 补到尾部）。
    /// </summary>
    private static void NormalizeContents(ChatMessage message)
    {
        var contents = message.Contents;
        var merged = new List<AIContent>(contents.Count);
        var reasoning = new StringBuilder();
        var text = new StringBuilder();
        AdditionalPropertiesDictionary? reasoningProps = null;
        AdditionalPropertiesDictionary? textProps = null;
        TextReasoningContent? reasoningTail = null;
        var reasoningSeen = false;
        var textSeen = false;
        var calls = new List<AIContent>();
        var others = new List<AIContent>();

        foreach (var content in contents)
        {
            switch (content)
            {
                case TextReasoningContent reasoningContent:
                    reasoningSeen = true;
                    reasoning.Append(reasoningContent.Text);
                    reasoningProps ??= reasoningContent.AdditionalProperties?.Clone();
                    reasoningTail = reasoningContent;
                    break;
                case TextContent textContent:
                    textSeen = true;
                    text.Append(textContent.Text);
                    textProps ??= textContent.AdditionalProperties?.Clone();
                    break;
                case FunctionCallContent:
                    calls.Add(content);
                    break;
                default:
                    others.Add(content);
                    break;
            }
        }

        if (reasoningSeen && reasoning.Length > 0)
        {
            merged.Add(new TextReasoningContent(reasoning.ToString())
            {
                AdditionalProperties = reasoningProps,
                ProtectedData = reasoningTail?.ProtectedData,
            });
        }

        if (textSeen && text.Length > 0)
        {
            merged.Add(new TextContent(text.ToString())
            {
                AdditionalProperties = textProps,
            });
        }

        // 与旧手写聚合同序：reasoning → text → calls → other。
        merged.AddRange(calls);
        merged.AddRange(others);
        contents.Clear();
        foreach (var content in merged)
        {
            contents.Add(content);
        }
    }
}
