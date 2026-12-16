using System.Text.Json;
using Microsoft.Extensions.AI;
using Longe.Core;

namespace Longe.Llm;

/// <summary>
/// 一次请求按 route 声明的 toolUpdate 模式投影后的结果（上游 <c>ProjectedToolUpdates</c>）。
/// </summary>
/// <param name="Messages">只保留该 route 支持的 developer 更新的消息序列。</param>
/// <param name="Tools">provider 声明表——含延迟定义；为 <see langword="null"/> 时与输入一致。</param>
public sealed record LlmToolUpdateProjectionResult(
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<AITool>? Tools);

/// <summary>
/// 携带上游 <c>ToolSchema.deferLoading</c> 语义的函数声明：定义先进入 provider 声明表，
/// 直到对应 tool-addition 块在记录位置激活它。
/// </summary>
public sealed class LlmDeferLoadingToolDeclaration : AIFunctionDeclaration
{
    /// <summary>Creates a deferred-loading declaration wrapping <paramref name="inner"/>.</summary>
    /// <param name="inner">The underlying function declaration.</param>
    public LlmDeferLoadingToolDeclaration(AIFunctionDeclaration inner)
    {
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <summary>Gets the undeferred declaration this wrapper delegates to.</summary>
    public AIFunctionDeclaration Inner { get; }

    /// <inheritdoc />
    public override string Name => Inner.Name;

    /// <inheritdoc />
    public override string Description => Inner.Description;

    /// <inheritdoc />
    public override JsonElement JsonSchema => Inner.JsonSchema;

    /// <inheritdoc />
    public override JsonElement? ReturnJsonSchema => Inner.ReturnJsonSchema;

    /// <inheritdoc />
    public override IReadOnlyDictionary<string, object?> AdditionalProperties => Inner.AdditionalProperties;
}

/// <summary>
/// 上游 <c>projectToolUpdates</c>（dsh <c>llm/src/content.ts</c>）的移植：从 session 折叠的
/// <see cref="ToolHistory"/> 构造 provider 声明表并按 route 能力过滤 developer/message。
/// 不支持的 route 与不完整的历史一律回落为「当前声明 + 无 developer 更新」；
/// 支持 route 上后续 addition 激活的定义以 <see cref="LlmDeferLoadingToolDeclaration"/> 延迟加载。
/// </summary>
public static class LlmToolUpdateProjection
{
    /// <summary>
    /// 构造 provider 声明表而不改变已记录的活动工具集。
    /// </summary>
    /// <param name="messages">完整请求输入，或辅助调用选中的前缀。</param>
    /// <param name="tools">当前活动工具声明。</param>
    /// <param name="toolUpdate">已解析 route 的更新模式；缺席表示不支持。</param>
    /// <param name="history">从已提交 header 与 developer/message 折叠出的不可变状态。</param>
    /// <returns>provider 声明表与对应过滤后的历史。</returns>
    public static LlmToolUpdateProjectionResult Project(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<AITool>? tools,
        ToolUpdateKind? toolUpdate,
        ToolHistory? history)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (toolUpdate is null)
        {
            // Unsupported routes need immediately available tools and no update messages.
            var immediate = tools;
            if (tools?.Any(static tool => tool is LlmDeferLoadingToolDeclaration) == true)
            {
                immediate = tools.Select(StripDeferLoading).ToArray();
            }

            return new(WithoutDeveloperMessages(messages), immediate);
        }

        if (history is null)
        {
            // Current schemas alone cannot resolve definitions referenced by past updates.
            return new(WithoutDeveloperMessages(messages), tools);
        }

        var updateContents = new Dictionary<string, IList<AIContent>>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == SessionEventTypes.DeveloperRole && message.MessageId is { } id)
            {
                updateContents.TryAdd(id, message.Contents);
            }
        }

        if (history.Updates.Any(update => !updateContents.ContainsKey(update.MessageId)))
        {
            // An auxiliary prefix may omit updates needed to activate historical declarations.
            return new(WithoutDeveloperMessages(messages), tools);
        }

        // addition-only route 无法通过历史移除工具：任何 removal 或向空集合首次添加工具时
        // 改写请求前缀，以该更新后的可用声明重建 baseline（dsh #6958）。
        var projectedHistory = toolUpdate == ToolUpdateKind.AdditionOnly
            ? RebaseAdditionOnlyHistory(history, updateContents)
            : history;

        // toolDeclarations()：baseline 声明先就位，后续 addition 的定义在记录位置激活。
        // InHistory：removal blocks disable tools without discarding their historical definitions.
        var declarations = new Dictionary<string, AITool>(StringComparer.Ordinal);
        foreach (var tool in projectedHistory.Tools)
        {
            declarations[tool.Name] = Declaration(tool, deferLoading: false);
        }

        foreach (var update in projectedHistory.Updates)
        {
            foreach (var tool in update.Additions)
            {
                if (!declarations.ContainsKey(tool.Name))
                {
                    declarations[tool.Name] = Declaration(tool, deferLoading: true);
                }
            }
        }

        var updateIds = new HashSet<string>(
            history.Updates.Select(update => update.MessageId), StringComparer.Ordinal);
        var retainedUpdateIds = new HashSet<string>(
            projectedHistory.Updates.Select(update => update.MessageId), StringComparer.Ordinal);
        // Deferred baseline tools still need their first addition to become available.
        // Longe 的 ToolSchemaSnapshot 没有 baseline deferLoading 面，offered 初始为全部 baseline 名。
        var offered = new HashSet<string>(
            projectedHistory.Tools.Select(tool => tool.Name), StringComparer.Ordinal);
        var projected = new List<ChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (message.Role != SessionEventTypes.DeveloperRole)
            {
                projected.Add(message);
                continue;
            }

            // Earlier declaration series do not govern the current tool set.
            if (message.MessageId is null || !updateIds.Contains(message.MessageId))
            {
                continue;
            }

            var content = new List<AIContent>(message.Contents.Count);
            foreach (var block in message.Contents)
            {
                switch (block)
                {
                    case ToolAdditionContent addition:
                        // 被重建 baseline 取代的更新只省略工具块，其余内容保留。
                        if (!retainedUpdateIds.Contains(message.MessageId))
                        {
                            continue;
                        }

                        // Only declared tools that are not already available need activation.
                        if (!declarations.ContainsKey(addition.ToolName)
                            || !offered.Add(addition.ToolName))
                        {
                            continue;
                        }

                        content.Add(addition);
                        break;
                    case ToolRemovalContent removal:
                        // Addition-only routes cannot deactivate a tool through history.
                        if (toolUpdate == ToolUpdateKind.InHistory && offered.Remove(removal.ToolName))
                        {
                            content.Add(removal);
                        }

                        break;
                    default:
                        // Other core and plugin-defined blocks retain their content and order.
                        content.Add(block);
                        break;
                }
            }

            if (content.Count == 0)
            {
                continue;
            }

            if (content.Count == message.Contents.Count)
            {
                projected.Add(message);
            }
            else
            {
                var clone = message.Clone();
                clone.Contents = content;
                projected.Add(clone);
            }
        }

        var unchanged = projected.Count == messages.Count
            && messages.Zip(projected).All(pair => ReferenceEquals(pair.First, pair.Second));
        return new(
            unchanged ? messages : projected,
            declarations.Values.ToArray());
    }

    /// <summary>
    /// 上游 <c>rebaseAdditionOnlyHistory</c>：按序重放更新块维护可用集合（baseline + 已激活的
    /// addition，激活即去掉延迟标记）；某个更新含 removal、或在可用集合为空时添加工具即为
    /// 重建点，baseline 取该更新后的可用集合，只保留其后的更新。没有重建点时返回原历史。
    /// </summary>
    internal static ToolHistory RebaseAdditionOnlyHistory(
        ToolHistory history,
        IReadOnlyDictionary<string, IList<AIContent>> updateContents)
    {
        // 保持插入顺序：删除后再加入的工具排到末尾，与 JS Map 一致。
        var available = new List<ToolSchemaSnapshot>(history.Tools);
        IReadOnlyList<ToolSchemaSnapshot> baseline = history.Tools;
        var retainedFrom = 0;
        for (var index = 0; index < history.Updates.Count; index++)
        {
            var update = history.Updates[index];
            var reset = available.Count == 0 && update.Additions.Count > 0;
            // 调用方已确认每个更新都在消息里；Session 为每个 addition 解析了定义。
            foreach (var block in updateContents[update.MessageId])
            {
                switch (block)
                {
                    case ToolAdditionContent addition:
                        if (update.Additions.FirstOrDefault(tool => tool.Name == addition.ToolName) is { } added)
                        {
                            var existing = available.FindIndex(tool => tool.Name == added.Name);
                            if (existing >= 0)
                            {
                                available[existing] = added;
                            }
                            else
                            {
                                available.Add(added);
                            }
                        }

                        break;
                    case ToolRemovalContent removal:
                        reset = true;
                        available.RemoveAll(tool => tool.Name == removal.ToolName);
                        break;
                }
            }

            if (reset)
            {
                baseline = available.ToArray();
                retainedFrom = index + 1;
            }
        }

        return retainedFrom == 0
            ? history
            : new ToolHistory(baseline, history.Updates.Skip(retainedFrom).ToArray());
    }

    /// <summary>剥除一条声明的延迟加载标记（不支持 route 的 <c>{deferLoading:_,...tool}</c> 等价）。</summary>
    public static AITool StripDeferLoading(AITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return tool is LlmDeferLoadingToolDeclaration deferred ? deferred.Inner : tool;
    }

    private static IReadOnlyList<ChatMessage> WithoutDeveloperMessages(IReadOnlyList<ChatMessage> messages)
    {
        var retained = messages.Where(message => message.Role != SessionEventTypes.DeveloperRole).ToArray();
        return retained.Length == messages.Count ? messages : retained;
    }

    private static AIFunctionDeclaration Declaration(ToolSchemaSnapshot tool, bool deferLoading)
    {
        var declaration = AIFunctionFactory.CreateDeclaration(
            tool.Name,
            tool.Description,
            tool.Parameters,
            tool.Output);
        return deferLoading ? new LlmDeferLoadingToolDeclaration(declaration) : declaration;
    }
}
