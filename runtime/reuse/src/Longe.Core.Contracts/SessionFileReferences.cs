namespace Longe.Core;

/// <summary>仅从显式 user/message 与 agent/inbox/spliced 读取文件引用。</summary>
/// <remarks>
/// 文件块在 durable 形态下只出现在 <c>user/message.data.files</c> 与
/// <c>agent/inbox/spliced.inserted[].files</c>（排队 occurrence 的同源记录）；
/// 上游对 tool-result 的递归是防御性的——没有任何工具会产出 file 块，本实现
/// 因此不在工具结果里找文件。其余事件（含 system/message、team 事件、未知
/// ignorable 事件）不读。
/// </remarks>
public static class SessionFileReferences
{
    /// <summary>按内容顺序返回持久引用，不从任意工具 JSON 推断附件权限。</summary>
    public static IReadOnlyList<MessageFileAttachment> Read(SessionEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Type == SessionEventTypes.UserMessage.Name)
        {
            return (item.ReadData(SessionEventTypes.UserMessage).Files
                    ?? (IReadOnlyList<MessageFileAttachment>)Array.Empty<MessageFileAttachment>())
                .OrderBy(file => file.Order).ToArray();
        }

        if (item.Type == SessionEventTypes.InboxSpliced.Name)
        {
            var spliced = item.ReadData(SessionEventTypes.InboxSpliced);
            return spliced.Inserted
                .SelectMany(record => record.Files ?? (IReadOnlyList<MessageFileAttachment>)Array.Empty<MessageFileAttachment>())
                .ToArray();
        }

        return [];
    }
}
