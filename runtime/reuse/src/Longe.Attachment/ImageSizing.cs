namespace Longe.Attachment;

/// <summary>主图与请求变体共享的像素预算投影。</summary>
public static class ImageSizing
{
    /// <summary>按长边投影、短边四舍五入且每轴至少一像素；最终总像素不超过预算。</summary>
    public static (int Width, int Height) FitPixelBudget(int width, int height, long maxPixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixels);
        var scale = Math.Min(1d, Math.Sqrt((double)maxPixels / ((long)width * height)));
        if (scale == 1) return (width, height);
        var landscape = width >= height;
        var sourceLong = landscape ? width : height;
        var sourceShort = landscape ? height : width;
        var projectedLong = Math.Max(1, (int)Math.Floor(sourceLong * scale));
        int ShortSide() => Math.Max(1, (int)Math.Floor((double)projectedLong * sourceShort / sourceLong + 0.5));
        var projectedShort = ShortSide();
        while ((long)projectedLong * projectedShort > maxPixels && projectedLong > 1)
        {
            projectedLong--;
            projectedShort = ShortSide();
        }
        return landscape ? (projectedLong, projectedShort) : (projectedShort, projectedLong);
    }

    /// <summary>按精确长边投影、短边四舍五入到最近像素；长边达到或超过源长边时返回源尺寸。</summary>
    public static (int Width, int Height) LongEdgeDimensions(int width, int height, int longEdge)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(longEdge);
        if (longEdge >= Math.Max(width, height)) return (width, height);
        return width >= height
            ? (longEdge, Math.Max(1, (int)Math.Floor((double)longEdge * height / width + 0.5)))
            : (Math.Max(1, (int)Math.Floor((double)longEdge * width / height + 0.5)), longEdge);
    }
}
