using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// developer/message 携带的工具变更块基类（dsh <c>content[].type === 'tool-addition' | 'tool-removal'</c>）。
/// 这些块不是 MEAI 多态序列化注册的 content 类型：durable 事件 codec 与请求快照在
/// <c>LlmStreamRequest</c> 中各自有受限往返，禁止把实例直接交给 MEAI message codec。
/// </summary>
public abstract class ToolUpdateContent : AIContent
{
    private protected ToolUpdateContent(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ToolName = toolName;
    }

    /// <summary>Gets the durable block discriminator（<c>tool-addition</c> 或 <c>tool-removal</c>）。</summary>
    public abstract string TypeName { get; }

    /// <summary>Gets the tool declaration name this block announces.</summary>
    public string ToolName { get; }
}

/// <summary>一次 request/header 相对 baseline 新增的工具声明（上游 <c>tool-addition</c> 块）。</summary>
public sealed class ToolAdditionContent : ToolUpdateContent
{
    /// <summary>Creates a tool-addition block.</summary>
    /// <param name="toolName">The added tool declaration name.</param>
    public ToolAdditionContent(string toolName) : base(toolName)
    {
    }

    /// <inheritdoc />
    public override string TypeName => SessionEventTypes.ToolAdditionBlock;
}

/// <summary>一次 request/header 相对 baseline 移除的工具声明（上游 <c>tool-removal</c> 块）。</summary>
public sealed class ToolRemovalContent : ToolUpdateContent
{
    /// <summary>Creates a tool-removal block.</summary>
    /// <param name="toolName">The removed tool declaration name.</param>
    public ToolRemovalContent(string toolName) : base(toolName)
    {
    }

    /// <inheritdoc />
    public override string TypeName => SessionEventTypes.ToolRemovalBlock;
}
