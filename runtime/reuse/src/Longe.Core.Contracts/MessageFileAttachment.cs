using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// core user message 中 provider-neutral、refs-only 的文件附件块。只携带稳定引用与
/// metadata：路径、URL、base64 与 bytes 一律不得进入 SessionEvent 或 snapshot。
/// 与上游 <c>FileAttachmentRef</c> 同构——<see cref="AttachmentId"/> 是 verbatim
/// 字节的 <c>sha256:</c> 前缀摘要，<see cref="Name"/> 是已清理的叶名。
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MessageFileAttachment
{
    /// <summary>Creates a file reference block.</summary>
    /// <param name="attachmentId">Content-addressed object id（<c>sha256:&lt;64 lowercase hex&gt;</c>）。</param>
    /// <param name="name">经准入清理的叶名称；文件侧必填。</param>
    /// <param name="bytes">对象精确字节数；空文件为 0。</param>
    /// <param name="order">在消息 text/image/file 交错序列中的位置（0 起）。</param>
    [JsonConstructor]
    public MessageFileAttachment(
        string attachmentId,
        string name,
        long bytes,
        int order)
    {
        ArgumentException.ThrowIfNullOrEmpty(attachmentId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        ArgumentOutOfRangeException.ThrowIfNegative(order);
        ValidateAttachmentId(attachmentId);
        ValidateName(name);
        AttachmentId = attachmentId;
        Name = name;
        Bytes = bytes;
        Order = order;
    }

    private static void ValidateAttachmentId(string attachmentId)
    {
        const string prefix = "sha256:";
        if (!attachmentId.StartsWith(prefix, StringComparison.Ordinal)
            || attachmentId.Length != prefix.Length + 64
            || !attachmentId[prefix.Length..].All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            throw new ArgumentException(
                "A file attachment id must be \"sha256:<64 lowercase hex>\".",
                nameof(attachmentId));
        }
    }

    private static void ValidateName(string name)
    {
        if (name.Length is 0 or > 255
            || !string.Equals(name, name.Trim(), StringComparison.Ordinal)
            || name is "." or ".."
            || name.IndexOfAny(['/', '\\']) >= 0
            || name.Any(char.IsControl)
            || Uri.TryCreate(name, UriKind.Absolute, out _))
        {
            throw new ArgumentException(
                "A file attachment name must be a trimmed leaf display name of at most 255 characters.",
                nameof(name));
        }
    }

    /// <summary>Gets the content-addressed object id（<c>sha256:</c> 前缀摘要）。</summary>
    public string AttachmentId { get; }

    /// <summary>Gets the sanitized leaf display name。</summary>
    public string Name { get; }

    /// <summary>Gets the exact object byte count。</summary>
    public long Bytes { get; }

    /// <summary>Gets the block position in the interleaved text/image/file sequence。</summary>
    public int Order { get; }
}
