using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>图片可见坐标系中的正整数像素尺寸。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ImageDimensions
{
    /// <summary>创建经过校验的像素尺寸。</summary>
    [JsonConstructor]
    public ImageDimensions(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
    }

    /// <summary>获取可见宽度。</summary>
    [JsonPropertyName("width")]
    public int Width { get; }

    /// <summary>获取可见高度。</summary>
    [JsonPropertyName("height")]
    public int Height { get; }
}
