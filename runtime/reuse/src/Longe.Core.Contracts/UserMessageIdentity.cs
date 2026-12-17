namespace Longe.Core;

/// <summary>用户消息的 durable occurrence 与浏览器提交关联；不进入 model-facing ChatMessage。</summary>
public sealed record UserMessageIdentity
{
    /// <summary>记录消息 identity，以及可选的 Remote request id 和已验证时区。</summary>
    public UserMessageIdentity(string messageId, string? rpcId = null, string? clientTimeZone = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        MessageId = messageId;
        RpcId = rpcId;
        ClientTimeZone = clientTimeZone;
    }

    /// <summary>队列到 user/message 保持不变的 occurrence identity。</summary>
    public string MessageId { get; }
    /// <summary>浏览器 optimistic echo 的精确提交 identity。</summary>
    public string? RpcId { get; }
    /// <summary>Host 验证后的用户时区。</summary>
    public string? ClientTimeZone { get; }
}
