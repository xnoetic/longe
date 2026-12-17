using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>
/// 流内工具调用参数增量片（上游 <c>{type:'tool-call-delta'}</c> chunk 的 host 入口）：
/// 三条路由在参数生成期间逐 delta 下发，浏览器按 callId 归并出 preparing 行。
/// durable 校验拒绝空 <c>argumentsDelta</c>，故首个非空片才携带 <see cref="Name"/>，
/// 后续片 Name 为 <c>null</c>；最终 <see cref="FunctionCallContent"/> 仍在流尾物化。
/// </summary>
public sealed class ToolCallDeltaContent : AIContent
{
    /// <summary>构造一条工具调用参数增量。</summary>
    /// <param name="callId">调用 id；同一调用的所有片共享。</param>
    /// <param name="name">工具名；仅首个非空片携带，否则为 <c>null</c>。</param>
    /// <param name="argumentsDelta">参数 JSON 增量，不能为空。</param>
    public ToolCallDeltaContent(string callId, string? name, string argumentsDelta)
    {
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(argumentsDelta);
        CallId = callId;
        Name = name;
        ArgumentsDelta = argumentsDelta;
    }

    /// <summary>调用 id。</summary>
    public string CallId { get; }

    /// <summary>工具名；仅首个非空片携带。</summary>
    public string? Name { get; }

    /// <summary>参数 JSON 增量。</summary>
    public string ArgumentsDelta { get; }
}
