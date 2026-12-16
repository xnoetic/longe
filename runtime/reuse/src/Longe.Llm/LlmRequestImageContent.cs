using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>请求专用图片与实际变体身份；不属于持久 Session 或模型 wire 合同。</summary>
public sealed class LlmRequestImageContent : DataContent
{
    /// <summary>复制实际编码 bytes，绑定 attachment provider 已确认的主图与变体。</summary>
    public LlmRequestImageContent(string attachmentId, string variantId, ReadOnlyMemory<byte> bytes,
        string mediaType, int width, int height) : base(bytes.ToArray(), mediaType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(variantId);
        if (!mediaType.StartsWith("image/", StringComparison.Ordinal) || mediaType.Length == 6)
            throw new ArgumentException("Request image content requires an image media type.", nameof(mediaType));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        AttachmentId = attachmentId;
        VariantId = variantId;
        Width = width;
        Height = height;
    }

    /// <summary>获取实际请求变体所属的持久主图身份。</summary>
    [JsonIgnore]
    public string AttachmentId { get; }

    /// <summary>获取包含预算与编码规则的实际变体身份。</summary>
    [JsonIgnore]
    public string VariantId { get; }

    /// <summary>获取实际请求编码宽度。</summary>
    [JsonIgnore]
    public int Width { get; }

    /// <summary>获取实际请求编码高度。</summary>
    [JsonIgnore]
    public int Height { get; }

    /// <summary>最终确认保留图片后发送的说明；淘汰时不再声称存在 preview。</summary>
    [JsonIgnore]
    public string? RequestText { get; init; }

    /// <summary>复制图片、名称及身份；通用 mutable metadata 由请求 codec 单独冻结。</summary>
    public LlmRequestImageContent Copy() => new(AttachmentId, VariantId, Data, MediaType, Width, Height) { Name = Name, RequestText = RequestText };
}
