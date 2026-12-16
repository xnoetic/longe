namespace Longe.Attachment;

/// <summary>持久主图的独立规范化预算；编码字节数是质量阶梯目标，不是源图准入上限。</summary>
public sealed class ImageNormalizationPolicy
{
    /// <summary>创建不可变的主图预算。</summary>
    public ImageNormalizationPolicy(long maxPixels = 2048 * 2048, int maxDimension = 8192, long maxBytes = 4 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDimension);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        MaxPixels = maxPixels;
        MaxDimension = maxDimension;
        MaxBytes = maxBytes;
    }

    /// <summary>获取缩放后的总像素预算。</summary>
    public long MaxPixels { get; }

    /// <summary>获取总像素缩放之后应用的最长边上限。</summary>
    public int MaxDimension { get; }

    /// <summary>获取编码目标；三档均超限时保留最小候选。</summary>
    public long MaxBytes { get; }
}
