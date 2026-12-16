using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>仅从显式 user/message、typed tool/result 与声明式 carrier 读取图片引用。</summary>
public static class SessionImageReferences
{
    /// <summary>按内容顺序返回持久引用，不从任意工具 JSON 推断附件权限。</summary>
    /// <remarks>
    /// 声明式 carrier 与上游 export 同口径：<c>agent/inbox/spliced</c> 的
    /// <c>inserted[].attachments</c>；<c>tool/ptc-dispatch</c> 的 settle
    /// <c>content</c> 只在携带 typed 结果标记时读（事件描述符属
    /// Longe.PtcRuntime.Tools，这里按上游逐事件名匹配 + detached JSON 读取）。
    /// 其余事件（含 system/message、team 事件、未知 ignorable 事件）不读。
    /// </remarks>
    public static IReadOnlyList<MessageAttachment> Read(SessionEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Type == SessionEventTypes.UserMessage.Name)
            return item.ReadData(SessionEventTypes.UserMessage).Attachments.OrderBy(image => image.Order).ToArray();
        if (item.Type == SessionEventTypes.ToolResult.Name)
        {
            var message = item.ReadData(SessionEventTypes.ToolResult);
            return ToolContentResult.Read(((FunctionResultContent)message.Contents[0]).Result)?.Images() ?? [];
        }
        if (item.Type == SessionEventTypes.InboxSpliced.Name)
        {
            var spliced = item.ReadData(SessionEventTypes.InboxSpliced);
            return spliced.Inserted.SelectMany(record => record.Attachments).ToArray();
        }
        if (item.Type == "tool/ptc-dispatch"
            && item.Data.ValueKind == JsonValueKind.Object
            && item.Data.TryGetProperty("content", out var settle))
        {
            return ToolContentResult.Read(settle)?.Images() ?? [];
        }
        return [];
    }
}
