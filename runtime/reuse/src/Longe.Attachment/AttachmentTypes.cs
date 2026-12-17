using System.Text.Json.Serialization;
using System.Collections.Immutable;
using Longe.Core;
using System.Text.Json.Nodes;

namespace Longe.Attachment;

/// <summary>Wire-safe base64 image submitted by a channel before durable admission.</summary>
public sealed class EncodedImageAttachment
{
    /// <summary>Creates an encoded image envelope.</summary>
    [JsonConstructor]
    public EncodedImageAttachment(string mediaType, string data, string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        ArgumentNullException.ThrowIfNull(data);
        MediaType = mediaType;
        Data = data;
        Name = name;
    }

    /// <summary>Gets the caller-declared image media type.</summary>
    [JsonPropertyName("mediaType")]
    public string MediaType { get; }

    /// <summary>Gets the base64-encoded image bytes.</summary>
    [JsonPropertyName("data")]
    public string Data { get; }

    /// <summary>Gets the optional display name supplied by the channel.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; }
}

/// <summary>Stable attachment failure codes.</summary>
public static class AttachmentErrorCodes
{
    /// <summary>The bytes are not one of PNG, JPEG, WebP, or GIF.</summary>
    public const string UnsupportedMedia = "ATTACHMENT_UNSUPPORTED_MEDIA";

    /// <summary>The stored bytes no longer match the reference digest.</summary>
    public const string DigestMismatch = "ATTACHMENT_DIGEST_MISMATCH";

    /// <summary>No object exists for the reference.</summary>
    public const string NotFound = "ATTACHMENT_NOT_FOUND";

    /// <summary>The payload exceeds the provider limit.</summary>
    public const string TooLarge = "ATTACHMENT_TOO_LARGE";

    /// <summary>An underlying storage I/O failure.</summary>
    public const string Io = "ATTACHMENT_IO";

    /// <summary>The image batch contains more images than allowed.</summary>
    public const string TooManyImages = "TOO_MANY_IMAGES";

    /// <summary>The image batch exceeds its aggregate encoded-byte limit.</summary>
    public const string TooManyImageBytes = "IMAGES_TOO_LARGE";

    /// <summary>One image exceeds its encoded-byte limit.</summary>
    public const string ImageTooLarge = "IMAGE_TOO_LARGE";

    /// <summary>One image exceeds its decoded-pixel limit.</summary>
    public const string ImageTooManyPixels = "IMAGE_TOO_MANY_PIXELS";

    /// <summary>One image exceeds the maximum width or height.</summary>
    public const string ImageDimensionTooLarge = "IMAGE_DIMENSION_TOO_LARGE";

    /// <summary>The encoded bytes are malformed or truncated.</summary>
    public const string InvalidImage = "INVALID_IMAGE";

    /// <summary>The declared image media type does not match the decoded bytes.</summary>
    public const string ImageTypeMismatch = "IMAGE_TYPE_MISMATCH";

    /// <summary>The declared media type is not enabled by the deployment.</summary>
    public const string UnsupportedImageType = "UNSUPPORTED_IMAGE_TYPE";

    /// <summary>已解码图片未能生成符合主图合同的编码。</summary>
    public const string NormalizationFailed = "ATTACHMENT_WRITE_FAILED";

    /// <summary>最小尺寸下的请求变体仍超过提供方的硬上限。</summary>
    public const string ImageRequestTooLarge = "IMAGE_REQUEST_TOO_LARGE";

    /// <summary>一次不可变对象/别名的持久化 I/O 失败（与 <see cref="NormalizationFailed"/> 同码）。</summary>
    public const string WriteFailed = "ATTACHMENT_WRITE_FAILED";

    /// <summary>The caller supplied an invalid encoded image envelope.</summary>
    public const string InvalidImageBase64 = "INVALID_IMAGE_BASE64";

    /// <summary>The caller supplied a non-canonical base64 file upload.</summary>
    public const string InvalidFileBase64 = "INVALID_FILE_BASE64";

    /// <summary>A file reference fails the <c>sha256:</c> digest or leaf-name contract.</summary>
    public const string InvalidAttachmentRef = "INVALID_ATTACHMENT_REF";

    /// <summary>A stored object failed digest or byte-count integrity verification.</summary>
    public const string Corrupt = "ATTACHMENT_CORRUPT";

    /// <summary>An underlying read of a stored file object failed.</summary>
    public const string ReadFailed = "ATTACHMENT_READ_FAILED";

    /// <summary>The mounted provider cannot derive model-request images.</summary>
    public const string ProjectionUnsupported = "ATTACHMENT_PROJECTION_UNSUPPORTED";

    /// <summary>The mounted provider has no verbatim file storage.</summary>
    public const string FilesUnsupported = "ATTACHMENT_FILES_UNSUPPORTED";

    /// <summary>判断错误码是否属于调用方可以修正的图片准入失败。</summary>
    public static bool IsImageAdmission(string code)
        => code is TooManyImages or TooManyImageBytes or ImageTooLarge or ImageTooManyPixels
            or ImageDimensionTooLarge or InvalidImage or ImageTypeMismatch or UnsupportedImageType
            or InvalidImageBase64;

    /// <summary>
    /// 判断错误码是否属于 attachment 能力的全部稳定码集合——上游
    /// <c>ATTACHMENT_ERROR_CODE_SET</c>：图片准入码 ∪ 文件/存储码。集合外的码
    /// （含本程序集历史沿用的 <see cref="UnsupportedMedia"/>、<see cref="DigestMismatch"/>、
    /// <see cref="TooLarge"/>、<see cref="Io"/>）不路由成 attachment 域失败。
    /// </summary>
    public static bool IsAttachment(string code)
        => IsImageAdmission(code)
            || code is InvalidFileBase64 or InvalidAttachmentRef or Corrupt or WriteFailed
                or NotFound or ReadFailed or ProjectionUnsupported or FilesUnsupported;

    /// <summary>
    /// 按稳定码识别 attachment 失败（上游 <c>isAttachmentError</c>）：结构化判别
    /// 落在 <see cref="AttachmentException"/> 形状加码集合成员资格上。
    /// </summary>
    public static bool IsAttachmentError(object? error)
        => error is AttachmentException exception && IsAttachment(exception.Code);
}

/// <summary>供所有图片准入消费者共享的不可变部署策略。</summary>
public sealed class ImageAttachmentLimits
{
    /// <summary>创建并校验不可变的图片策略。</summary>
    public ImageAttachmentLimits(
        long maxImageBytes = 20 * 1024 * 1024,
        int maxImagesPerMessage = 20,
        long maxMessageImageBytes = 200 * 1024 * 1024,
        long maxImagePixels = 64_000_000,
        int maxImageDimension = 8192,
        IEnumerable<string>? mediaTypes = null)
    {
        if (maxImageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxImageBytes));
        if (maxImagesPerMessage <= 0) throw new ArgumentOutOfRangeException(nameof(maxImagesPerMessage));
        if (maxMessageImageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxMessageImageBytes));
        if (maxImagePixels <= 0) throw new ArgumentOutOfRangeException(nameof(maxImagePixels));
        if (maxImageDimension <= 0) throw new ArgumentOutOfRangeException(nameof(maxImageDimension));

        var resolvedMediaTypes = (mediaTypes ?? [AttachmentMedia.Png, AttachmentMedia.Jpeg, AttachmentMedia.Webp, AttachmentMedia.Gif])
            .Distinct(StringComparer.Ordinal)
            .ToImmutableArray();
        if (resolvedMediaTypes.IsDefaultOrEmpty)
        {
            throw new ArgumentException("at least one image media type is required", nameof(mediaTypes));
        }

        MaxImageBytes = maxImageBytes;
        MaxImagesPerMessage = maxImagesPerMessage;
        MaxMessageImageBytes = maxMessageImageBytes;
        MaxImagePixels = maxImagePixels;
        MaxImageDimension = maxImageDimension;
        MediaTypes = resolvedMediaTypes;
    }

    /// <summary>获取单张图片允许的最大编码字节数。</summary>
    public long MaxImageBytes { get; }

    /// <summary>获取一条消息允许准入的最大图片数量。</summary>
    public int MaxImagesPerMessage { get; }

    /// <summary>获取一条消息允许的最大图片编码总字节数。</summary>
    public long MaxMessageImageBytes { get; }

    /// <summary>获取单张图片允许的最大解码像素数。</summary>
    public long MaxImagePixels { get; }

    /// <summary>获取单张图片允许的最大解码宽度和高度。</summary>
    public int MaxImageDimension { get; }

    /// <summary>获取不可变的媒体类型白名单。</summary>
    public ImmutableArray<string> MediaTypes { get; }
}

/// <summary>在准入边界复制的一项调用方图片输入。</summary>
public sealed class AttachmentInput
{
    private static readonly System.Text.RegularExpressions.Regex CanonicalBase64 = new(
        @"^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$",
        System.Text.RegularExpressions.RegexOptions.Compiled
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>使用编码字节、声明媒体类型和可选名称创建图片输入。</summary>
    public AttachmentInput(ReadOnlyMemory<byte> bytes, string mediaType, string? name = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(mediaType);
        Bytes = bytes.ToArray();
        MediaType = mediaType;
        Name = name;
    }

    /// <summary>Validates canonical RFC 4648 base64 and creates an inline raster image input.</summary>
    /// <param name="data">Canonical base64 without whitespace or URL-safe aliases.</param>
    /// <param name="mediaType">One of the shared PNG, JPEG, WebP, or GIF media types.</param>
    public static AttachmentInput DecodeCanonicalImage(string data, string mediaType)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrEmpty(mediaType);
        if (!RasterMedia.IsSupported(mediaType))
        {
            throw new ArgumentException("Unsupported raster media type.", nameof(mediaType));
        }

        if (!CanonicalBase64.IsMatch(data))
        {
            throw new ArgumentException("Image data is not canonical base64.", nameof(data));
        }

        var bytes = Convert.FromBase64String(data);
        if (!string.Equals(Convert.ToBase64String(bytes), data, StringComparison.Ordinal))
        {
            throw new ArgumentException("Image data is not canonical base64.", nameof(data));
        }

        return new AttachmentInput(bytes, mediaType);
    }

    /// <summary>获取已复制的编码字节。</summary>
    public ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>获取调用方声明的媒体类型。</summary>
    public string MediaType { get; }

    /// <summary>获取可选显示名称；本地路径由 provider 去除。</summary>
    public string? Name { get; }
}

/// <summary>Structured attachment failure.</summary>
public sealed class AttachmentException : HarnessException, IRemoteMarkedFailure
{
    /// <summary>Creates a structured failure.</summary>
    public AttachmentException(string code, string message, Exception? inner = null)
        : base(code, message, inner)
    {
    }

    /// <inheritdoc />
    public override string ErrorName => "AttachmentError";

    /// <summary>Remote wire 码（#137）：域前缀 + kebab 化的稳定码。</summary>
    string IRemoteMarkedFailure.RemoteCode => $"attachment/{RemoteFailures.Kebab(Code)}";

    /// <summary>按码收窄的 Remote details。</summary>
    JsonObject? IRemoteMarkedFailure.RemoteDetails => null;
}

/// <summary>
/// A serializable, content-addressed reference to durable image bytes. Session
/// events carry only this reference plus validated metadata — never paths,
/// object URLs, or base64 payloads.
/// </summary>
public sealed class AttachmentRef
{
    /// <summary>Creates a validated reference.</summary>
    public AttachmentRef(string id, string mediaType, long byteCount, string sha256)
        : this(id, mediaType, byteCount, sha256, 0, 0, null)
    {
    }

    /// <summary>Creates a validated reference with decoded image metadata.</summary>
    [JsonConstructor]
    public AttachmentRef(
        string id,
        string mediaType,
        long byteCount,
        string sha256,
        int width,
        int height,
        string? name = null,
        ImageDimensions? originalDimensions = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(mediaType);
        ArgumentException.ThrowIfNullOrEmpty(sha256);
        if (byteCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        }

        if (width < 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 0) throw new ArgumentOutOfRangeException(nameof(height));

        Id = id;
        MediaType = mediaType;
        ByteCount = byteCount;
        Sha256 = sha256;
        Width = width;
        Height = height;
        Name = name;
        OriginalDimensions = originalDimensions;
    }

    /// <summary>Gets the content-addressed object id.</summary>
    [JsonPropertyName("id")]
    public string Id { get; }

    /// <summary>Gets the validated media type (for example <c>image/png</c>).</summary>
    [JsonPropertyName("mediaType")]
    public string MediaType { get; }

    /// <summary>Gets the validated byte count.</summary>
    [JsonPropertyName("byteCount")]
    public long ByteCount { get; }

    /// <summary>Gets the lowercase hex SHA-256 of the committed bytes.</summary>
    [JsonPropertyName("sha256")]
    public string Sha256 { get; }

    /// <summary>Gets the decoded intrinsic width in pixels, when supplied by admission.</summary>
    [JsonPropertyName("width")]
    public int Width { get; }

    /// <summary>Gets the decoded intrinsic height in pixels, when supplied by admission.</summary>
    [JsonPropertyName("height")]
    public int Height { get; }

    /// <summary>Gets the sanitized optional display name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; }

    /// <summary>获取主图缩小前的可见尺寸；不从主图字节反推。</summary>
    [JsonPropertyName("originalDimensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImageDimensions? OriginalDimensions { get; }
}

/// <summary>Validated bytes behind one <see cref="AttachmentRef"/>.</summary>
public sealed class AttachmentContent
{
    /// <summary>Creates content with its authoritative reference.</summary>
    public AttachmentContent(AttachmentRef reference, byte[] bytes)
    {
        Reference = reference ?? throw new ArgumentNullException(nameof(reference));
        Bytes = bytes ?? throw new ArgumentNullException(nameof(bytes));
    }

    /// <summary>Gets the reference the bytes were verified against.</summary>
    public AttachmentRef Reference { get; }

    /// <summary>Gets a copy of the verified bytes.</summary>
    public byte[] Bytes { get; }
}

/// <summary>Sniffs supported image media types from leading bytes.</summary>
public static class AttachmentMedia
{
    /// <summary>The PNG media type.</summary>
    public const string Png = RasterMedia.Png;

    /// <summary>The JPEG media type.</summary>
    public const string Jpeg = RasterMedia.Jpeg;

    /// <summary>The WebP media type.</summary>
    public const string Webp = RasterMedia.Webp;

    /// <summary>The GIF media type.</summary>
    public const string Gif = RasterMedia.Gif;

    /// <summary>Returns whether the media type is part of the supported raster vocabulary.</summary>
    public static bool IsSupported(string? mediaType) => RasterMedia.IsSupported(mediaType);

    /// <summary>Returns the media type for known image signatures, or null.</summary>
    public static string? Sniff(ReadOnlySpan<byte> bytes)
    {
        if (bytes is [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..])
        {
            return Png;
        }

        if (bytes is [0xFF, 0xD8, 0xFF, ..])
        {
            return Jpeg;
        }

        if (bytes is [0x47, 0x49, 0x46, 0x38, ..])
        {
            return Gif;
        }

        if (bytes.Length >= 12
            && bytes[..4].SequenceEqual("RIFF"u8)
            && bytes[8..12].SequenceEqual("WEBP"u8))
        {
            return Webp;
        }

        return null;
    }
}

/// <summary>Event payload for one committed attachment reference.</summary>
public sealed class AttachmentEventData
{
    /// <summary>Creates the payload.</summary>
    public AttachmentEventData(AttachmentRef attachment)
    {
        Attachment = attachment ?? throw new ArgumentNullException(nameof(attachment));
    }

    /// <summary>Gets the durable reference. The log never carries the bytes.</summary>
    [JsonPropertyName("attachment")]
    public AttachmentRef Attachment { get; }
}

/// <summary>Source-generated JSON metadata for attachment payloads (AOT friendly).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AttachmentEventData))]
[JsonSerializable(typeof(AttachmentRef))]
[JsonSerializable(typeof(EncodedImageAttachment))]
[JsonSerializable(typeof(FileAttachmentRef))]
[JsonSerializable(typeof(EncodedFileAttachment))]
public sealed partial class AttachmentJsonContext : JsonSerializerContext
{
}

/// <summary>Attachment session event descriptors.</summary>
public static class AttachmentEvents
{
    /// <summary>A durable image reference became part of the session.</summary>
    public static SessionEventType<AttachmentEventData> Attached { get; } = new(
        "attachment/attached",
        Utf16Json.CreateCodec(AttachmentJsonContext.Default.AttachmentEventData));
}

/// <summary>AttachmentRef 与 core <see cref="MessageAttachment"/> 的互转。</summary>
public static class MessageAttachmentConversions
{
    /// <summary>把一个 admitted reference 转成 core refs-only 消息块。</summary>
    /// <param name="reference">The admitted reference.</param>
    /// <param name="order">在消息 text/image 交错序列中的位置。</param>
    public static Longe.Core.MessageAttachment ToMessageAttachment(
        this AttachmentRef reference, int order)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return new Longe.Core.MessageAttachment(
            reference.Id,
            reference.MediaType,
            reference.ByteCount,
            reference.Sha256,
            reference.Width,
            reference.Height,
            reference.Name,
            order,
            reference.OriginalDimensions);
    }

    /// <summary>把一个 core 消息块还原成 store reference。</summary>
    /// <param name="block">The durable reference block.</param>
    public static AttachmentRef ToAttachmentRef(this Longe.Core.MessageAttachment block)
    {
        ArgumentNullException.ThrowIfNull(block);
        return new AttachmentRef(
            block.AttachmentId,
            block.MediaType,
            block.ByteCount,
            block.Sha256,
            block.Width,
            block.Height,
            block.Name,
            block.OriginalDimensions);
    }

    /// <summary>把一个 admitted 文件引用转成 core refs-only 消息块。</summary>
    /// <param name="reference">The durable file reference.</param>
    /// <param name="order">在消息 text/image/file 交错序列中的位置。</param>
    public static Longe.Core.MessageFileAttachment ToMessageFileAttachment(
        this FileAttachmentRef reference, int order)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return new Longe.Core.MessageFileAttachment(
            reference.AttachmentId,
            reference.Name,
            reference.Bytes,
            order);
    }
}
