using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>一张工具卡的受限、未绑定 presentation facts。</summary>
public sealed class ToolPresentationContent
{
    /// <summary>创建受限卡片事实。</summary>
    /// <param name="kind">版本一支持的卡片种类。</param>
    /// <param name="label">不含 Host-private authority 的显示标签。</param>
    /// <param name="image">图片卡的 canonical attachment facts。</param>
    public ToolPresentationContent(string kind, string label, ToolImagePresentation? image = null)
    {
        if (!string.Equals(kind, ToolPresentationKinds.Image, StringComparison.Ordinal))
        {
            throw new ArgumentException("Version-one tool presentation supports only image cards.", nameof(kind));
        }

        ValidateLabel(label);
        Kind = kind;
        Label = label;
        Image = image ?? throw new ArgumentNullException(nameof(image));
    }

    /// <summary>获取卡片种类。</summary>
    public string Kind { get; }

    /// <summary>获取受限显示标签。</summary>
    public string Label { get; }

    /// <summary>获取图片卡的 canonical attachment facts。</summary>
    public ToolImagePresentation Image { get; }

    internal static void ValidateLabel(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (label.Length > 255
            || label.Any(char.IsControl)
            || Path.IsPathRooted(label)
            || Uri.TryCreate(label, UriKind.Absolute, out _)
            || label.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(static segment => segment is "." or ".."))
        {
            throw new ArgumentException(
                "A tool presentation label must be a bounded relative display label.",
                nameof(label));
        }
    }
}

/// <summary>稳定的工具卡种类。</summary>
public static class ToolPresentationKinds
{
    /// <summary>Canonical image card。</summary>
    public const string Image = "image";
}

/// <summary>一张 canonical image 的 durable presentation facts。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolImagePresentation
{
    /// <summary>从 canonical dimensions 创建并校验图片引用事实。</summary>
    public ToolImagePresentation(
        string attachmentId,
        string mediaType,
        long byteCount,
        string sha256,
        int width,
        int height,
        int originalWidth = 0,
        int originalHeight = 0)
        : this(
            attachmentId,
            mediaType,
            byteCount,
            sha256,
            width,
            height,
            originalWidth,
            originalHeight,
            originalWidth > 0 && width > 0 ? (double)originalWidth / width : 1d,
            originalHeight > 0 && height > 0 ? (double)originalHeight / height : 1d)
    {
    }

    /// <summary>从持久化的 canonical dimensions 与 coordinate scale 创建并校验图片引用事实。</summary>
    [JsonConstructor]
    public ToolImagePresentation(
        string attachmentId,
        string mediaType,
        long byteCount,
        string sha256,
        int width,
        int height,
        int originalWidth,
        int originalHeight,
        double coordinateScaleX,
        double coordinateScaleY)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        if (attachmentId.Length != 64
            || attachmentId.Any(static value => value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            throw new ArgumentException("Image presentation attachment id must be lowercase SHA-256 hex.", nameof(attachmentId));
        }

        if (!RasterMedia.IsSupported(mediaType))
        {
            throw new ArgumentException("Unsupported image presentation media type.", nameof(mediaType));
        }

        if (byteCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        if (sha256.Length != 64 || sha256.Any(static value => value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            throw new ArgumentException("Image presentation digest must be lowercase SHA-256 hex.", nameof(sha256));
        }
        if (!string.Equals(attachmentId, sha256, StringComparison.Ordinal))
        {
            throw new ArgumentException("Image presentation attachment identity must match its canonical digest.", nameof(attachmentId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(originalWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(originalHeight);
        if ((originalWidth == 0) != (originalHeight == 0)
            || originalWidth > 0 && (originalWidth < width || originalHeight < height))
        {
            throw new ArgumentException("Original image dimensions must be absent or contain the rendered image.", nameof(originalWidth));
        }

        var resolvedScaleX = originalWidth > 0 ? (double)originalWidth / width : 1d;
        var resolvedScaleY = originalHeight > 0 ? (double)originalHeight / height : 1d;
        if (coordinateScaleX != resolvedScaleX
            || coordinateScaleY != resolvedScaleY)
        {
            throw new ArgumentException("Image presentation coordinate scale must match its canonical dimensions.", nameof(coordinateScaleX));
        }

        AttachmentId = attachmentId;
        MediaType = mediaType;
        ByteCount = byteCount;
        Sha256 = sha256;
        Width = width;
        Height = height;
        OriginalWidth = originalWidth;
        OriginalHeight = originalHeight;
    }

    /// <summary>获取 opaque durable attachment id。</summary>
    public string AttachmentId { get; }

    /// <summary>获取由 canonical bytes 验证的媒体类型。</summary>
    public string MediaType { get; }

    /// <summary>获取 canonical encoded bytes 数量。</summary>
    public long ByteCount { get; }

    /// <summary>获取 canonical bytes 的 SHA-256。</summary>
    public string Sha256 { get; }

    /// <summary>获取实际呈现宽度。</summary>
    public int Width { get; }

    /// <summary>获取实际呈现高度。</summary>
    public int Height { get; }

    /// <summary>获取 canonical normalization 前的源宽度，未缩放时为零。</summary>
    public int OriginalWidth { get; }

    /// <summary>获取 canonical normalization 前的源高度，未缩放时为零。</summary>
    public int OriginalHeight { get; }

    /// <summary>获取呈现 x 坐标映射回源图片的倍率。</summary>
    [JsonPropertyName("coordinateScaleX")]
    public double CoordinateScaleX => OriginalWidth > 0 ? (double)OriginalWidth / Width : 1d;

    /// <summary>获取呈现 y 坐标映射回源图片的倍率。</summary>
    [JsonPropertyName("coordinateScaleY")]
    public double CoordinateScaleY => OriginalHeight > 0 ? (double)OriginalHeight / Height : 1d;
}

/// <summary>绑定到 exact tool call 的一张 durable presentation card。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolPresentationCard
{
    /// <summary>创建一张已绑定调用身份的卡片。</summary>
    [JsonConstructor]
    public ToolPresentationCard(
        string callId,
        string toolName,
        string kind,
        string label,
        ToolImagePresentation image,
        string? parentCallId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        // parent 身份缺席应为 null：空串/空白会被序列化为 "parentCallId":""
        // 的伪父身份，与 callId/toolName 用同一非空白校验。
        if (parentCallId is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(parentCallId);
        }

        if (callId.Length > 256 || toolName.Length > 128 || parentCallId?.Length > 256)
        {
            throw new ArgumentOutOfRangeException(nameof(callId));
        }

        ToolPresentationContent.ValidateLabel(label);
        if (!string.Equals(kind, ToolPresentationKinds.Image, StringComparison.Ordinal))
        {
            throw new ArgumentException("Unknown tool presentation kind.", nameof(kind));
        }

        CallId = callId;
        ToolName = toolName;
        ParentCallId = parentCallId;
        Kind = kind;
        Label = label;
        Image = image ?? throw new ArgumentNullException(nameof(image));
    }

    /// <summary>获取 exact tool call id。</summary>
    public string CallId { get; }

    /// <summary>获取 exact registered tool name。</summary>
    public string ToolName { get; }

    /// <summary>获取明确 nested context 的父调用 id。</summary>
    public string? ParentCallId { get; }

    /// <summary>获取卡片种类。</summary>
    public string Kind { get; }

    /// <summary>获取受限显示标签。</summary>
    public string Label { get; }

    /// <summary>获取 canonical image facts。</summary>
    public ToolImagePresentation Image { get; }
}

/// <summary>版本化、可重放的 tool-card presentation metadata。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolPresentationMetadata
{
    /// <summary>单个工具结果允许携带的最大卡片数。</summary>
    public const int MaxCards = 32;

    /// <summary>创建版本一 metadata。</summary>
    [JsonConstructor]
    public ToolPresentationMetadata(int version, IReadOnlyList<ToolPresentationCard> cards)
    {
        if (version != 1)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }

        ArgumentNullException.ThrowIfNull(cards);
        if (cards.Count is < 1 or > MaxCards || cards.Any(static card => card is null))
        {
            throw new ArgumentOutOfRangeException(nameof(cards));
        }

        Version = version;
        Cards = Array.AsReadOnly(cards.ToArray());
    }

    /// <summary>获取 schema version。</summary>
    public int Version { get; }

    /// <summary>获取按结果顺序冻结的卡片。</summary>
    public IReadOnlyList<ToolPresentationCard> Cards { get; }

    /// <summary>把未绑定 facts 绑定到 registry 拥有的 exact execution identity。</summary>
    internal static ToolPresentationMetadata Bind(
        ToolExecution execution,
        IReadOnlyList<ToolPresentationContent> presentation)
        => new(
            1,
            presentation.Select(content => new ToolPresentationCard(
                execution.CallId,
                execution.Name,
                content.Kind,
                content.Label,
                content.Image,
                execution.ParentCallId)).ToArray());

    /// <summary>按 nested execution 顺序合并若干已绑定 metadata。</summary>
    /// <param name="presentations">按执行顺序排列的 metadata；空项会被忽略。</param>
    /// <returns>无卡片时为 <see langword="null"/>，否则为同版本的有界合并结果。</returns>
    public static ToolPresentationMetadata? Merge(
        IEnumerable<ToolPresentationMetadata?> presentations)
    {
        ArgumentNullException.ThrowIfNull(presentations);
        var cards = presentations
            .Where(static presentation => presentation is not null)
            .SelectMany(static presentation => presentation!.Cards)
            .ToArray();
        return cards.Length == 0 ? null : new ToolPresentationMetadata(1, cards);
    }
}
