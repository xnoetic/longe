namespace Longe.Attachment;

/// <summary>
/// 由一次实际模型路线选定的不可变请求目标尺寸与字节预算。
/// 变体只缩不放：目标宽/高达到或超过源尺寸时该轴保留源尺寸。
/// </summary>
public sealed record ImageRequestTarget
{
    /// <summary>创建宽高目标与编码字节预算；三者都必须为正。</summary>
    public ImageRequestTarget(int width, int height, long maxBytes)
        : this(width, height, maxBytes, maxBytes) { }

    /// <summary>质量阶梯尽量满足软目标，全部超出硬上限时继续缩小尺寸。</summary>
    public ImageRequestTarget(int width, int height, long maxBytes, long hardLimitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(hardLimitBytes, maxBytes);
        HardLimitBytes = hardLimitBytes;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        Width = width;
        Height = height;
        MaxBytes = maxBytes;
    }

    /// <summary>获取目标宽度（像素）；达到或超过源宽度时保留源宽度。</summary>
    public int Width { get; }

    /// <summary>获取目标高度（像素）；达到或超过源高度时保留源高度。</summary>
    public int Height { get; }

    /// <summary>获取编码字节软目标，兼容现有路由的配置名称。</summary>
    public long MaxBytes { get; }

    /// <summary>实际编码字节硬上限，直接复用与缓存命中同样受限。</summary>
    public long HardLimitBytes { get; }
}

/// <summary>一次模型请求使用的图片变体；持久消息仍只引用原 attachment。</summary>
public sealed class RequestImageContent
{
    /// <summary>创建由 provider 验证的实际请求图片。</summary>
    public RequestImageContent(string variantId, AttachmentRef attachment, byte[] bytes, string mediaType, int width, int height, bool hasAlpha)
    {
        ArgumentException.ThrowIfNullOrEmpty(variantId);
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentException.ThrowIfNullOrEmpty(mediaType);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        VariantId = variantId;
        Attachment = attachment;
        Bytes = bytes;
        MediaType = mediaType;
        Width = width;
        Height = height;
        HasAlpha = hasAlpha;
    }

    /// <summary>获取包含主图、目标及编码版本的变体身份。</summary>
    public string VariantId { get; }

    /// <summary>获取保持不变的持久主图引用。</summary>
    public AttachmentRef Attachment { get; }

    /// <summary>获取已验证的请求编码字节。</summary>
    public byte[] Bytes { get; }

    /// <summary>获取实际编码媒体类型。</summary>
    public string MediaType { get; }

    /// <summary>获取实际编码宽度。</summary>
    public int Width { get; }

    /// <summary>获取实际编码是否含 alpha 通道。</summary>
    public bool HasAlpha { get; }

    /// <summary>获取实际编码高度。</summary>
    public int Height { get; }
}
