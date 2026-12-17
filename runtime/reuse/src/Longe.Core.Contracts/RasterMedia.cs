namespace Longe.Core;

/// <summary>附件类契约共享的栅格媒体类型词汇。</summary>
public static class RasterMedia
{
    /// <summary>PNG 媒体类型。</summary>
    public const string Png = "image/png";

    /// <summary>JPEG 媒体类型。</summary>
    public const string Jpeg = "image/jpeg";

    /// <summary>WebP 媒体类型。</summary>
    public const string Webp = "image/webp";

    /// <summary>GIF 媒体类型。</summary>
    public const string Gif = "image/gif";

    /// <summary>判断媒体类型是否属于共享栅格词汇。</summary>
    public static bool IsSupported(string? mediaType)
        => mediaType is Png or Jpeg or Webp or Gif;
}
