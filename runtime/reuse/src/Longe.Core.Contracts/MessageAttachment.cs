using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// core user message 中 provider-neutral、refs-only 的图片附件块。只携带稳定引用与
/// metadata：路径、URL、base64 与 bytes 一律不得进入 SessionEvent 或 snapshot。
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MessageAttachment
{
    /// <summary>Creates a reference block.</summary>
    /// <param name="attachmentId">Content-addressed object id（即对象摘要）。</param>
    /// <param name="mediaType">声明的媒体类型。</param>
    /// <param name="byteCount">对象字节数。</param>
    /// <param name="sha256">对象 SHA-256 十六进制摘要。</param>
    /// <param name="width">像素宽。</param>
    /// <param name="height">像素高。</param>
    /// <param name="name">经准入清理的可选叶名称。</param>
    /// <param name="order">在消息 text/image 交错序列中的位置（0 起）。</param>
    /// <param name="originalDimensions">主图缩小前的可见尺寸；未缩小时缺席。</param>
    [JsonConstructor]
    public MessageAttachment(
        string attachmentId,
        string mediaType,
        long byteCount,
        string sha256,
        int width,
        int height,
        string? name,
        int order,
        ImageDimensions? originalDimensions = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(attachmentId);
        ArgumentException.ThrowIfNullOrEmpty(mediaType);
        ArgumentException.ThrowIfNullOrEmpty(sha256);
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        ArgumentOutOfRangeException.ThrowIfNegative(order);
        ValidateName(name);
        AttachmentId = attachmentId;
        MediaType = mediaType;
        ByteCount = byteCount;
        Sha256 = sha256;
        Width = width;
        Height = height;
        Name = name;
        Order = order;
        OriginalDimensions = originalDimensions;
    }

    private static void ValidateName(string? name)
    {
        if (name is null)
        {
            return;
        }

        if (name.Length is 0 or > 255
            || !string.Equals(name, name.Trim(), StringComparison.Ordinal)
            || name is "." or ".."
            || name.IndexOfAny(['/', '\\']) >= 0
            || name.Any(char.IsControl)
            || Uri.TryCreate(name, UriKind.Absolute, out _))
        {
            throw new ArgumentException(
                "An attachment name must be a trimmed leaf display name of at most 255 characters.",
                nameof(name));
        }
    }

    /// <summary>Gets the content-addressed object id。</summary>
    public string AttachmentId { get; }

    /// <summary>Gets the declared media type。</summary>
    public string MediaType { get; }

    /// <summary>Gets the object byte count。</summary>
    public long ByteCount { get; }

    /// <summary>Gets the object SHA-256 hex digest。</summary>
    public string Sha256 { get; }

    /// <summary>Gets the pixel width。</summary>
    public int Width { get; }

    /// <summary>Gets the pixel height。</summary>
    public int Height { get; }

    /// <summary>Gets the sanitized leaf display name, when known。</summary>
    public string? Name { get; }

    /// <summary>Gets the block position in the interleaved text/image sequence。</summary>
    public int Order { get; }

    /// <summary>获取主图缩小前的可见尺寸。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageDimensions? OriginalDimensions { get; }
}
