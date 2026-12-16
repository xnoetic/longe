using Microsoft.Extensions.AI;
using Longe.Core;

namespace Longe.Llm;

/// <summary>请求阶段的工具文本与图片 bytes；不属于持久化结果合同。</summary>
public sealed class LlmToolResultContent
{
    private readonly AIContent[] _content;

    /// <summary>冻结仅包含文本和图片的请求内容。</summary>
    public LlmToolResultContent(IEnumerable<AIContent> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        _content = content.Select(Copy).ToArray();
    }

    /// <summary>创建独立的请求块，调用方修改不会改变快照。</summary>
    public IReadOnlyList<AIContent> Materialize() => _content.Select(Copy).ToArray();

    /// <summary>读取请求内容或仅文本的持久工具内容；未物化的图片引用不得直接发给 provider。</summary>
    public static IReadOnlyList<AIContent>? Read(FunctionResultContent result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Result is LlmToolResultContent transient) return Normalize(transient.Materialize());
        if (ToolContentResult.Read(result.Result) is not { } durable) return null;
        if (durable.Images().Count > 0)
            throw new LlmException("Tool image references must be materialized before provider dispatch.", LlmErrorCodes.Unsupported);
        return Normalize(durable.Content.Select(block => (AIContent)new TextContent(block.Text!)));
    }

    private static IReadOnlyList<AIContent> Normalize(IEnumerable<AIContent> content)
    {
        var blocks = content.Where(block => block is not TextContent { Text.Length: 0 }).ToArray();
        if (blocks.Any(block => block is DataContent)) return blocks;
        var text = string.Concat(blocks.Cast<TextContent>().Select(block => block.Text));
        return [new TextContent(text.Length == 0 ? "(no output)" : text)];
    }

    private static AIContent Copy(AIContent content) => content switch
    {
        TextContent text => new TextContent(text.Text),
        LlmRequestImageContent image => image.Copy(),
        DataContent data when data.MediaType.StartsWith("image/", StringComparison.Ordinal)
            => new DataContent(data.Data.ToArray(), data.MediaType),
        _ => throw new ArgumentException("Tool request content accepts only text and inline images.", nameof(content)),
    };
}
