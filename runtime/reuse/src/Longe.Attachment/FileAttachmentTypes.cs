using System.Text.Json.Serialization;

namespace Longe.Attachment;

/// <summary>
/// Durable, serializable reference to one verbatim stored file. Files are
/// stored byte-for-byte with no normalization; <see cref="AttachmentId"/> is the
/// <c>sha256:</c>-prefixed digest of exactly those bytes. The reference never
/// carries a filesystem path or bearer URL.
/// </summary>
/// <remarks>
/// 上游 <c>FileAttachmentRef</c> 的同名移植。<c>sha256:</c> 前缀与
/// <c>name === fileLeafName(name)</c> 不在构造期判定——引用形状校验集中在
/// store 的 use site（upstream <c>ensureFileReference</c>），那里失败必须路由成
/// <see cref="AttachmentErrorCodes.InvalidAttachmentRef"/> 的
/// <see cref="AttachmentException"/> 而不是参数异常。
/// </remarks>
public sealed class FileAttachmentRef
{
    /// <summary>Creates a file reference carrying caller-supplied shape.</summary>
    /// <param name="attachmentId">Opaque content-addressed storage identifier.</param>
    /// <param name="name">Sanitized display filename, also the stored object's leaf name.</param>
    /// <param name="bytes">Exact byte length.</param>
    [JsonConstructor]
    public FileAttachmentRef(string attachmentId, string name, long bytes)
    {
        ArgumentNullException.ThrowIfNull(attachmentId);
        ArgumentNullException.ThrowIfNull(name);
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        AttachmentId = attachmentId;
        Name = name;
        Bytes = bytes;
    }

    /// <summary>Gets the opaque content-addressed storage identifier.</summary>
    [JsonPropertyName("attachmentId")]
    public string AttachmentId { get; }

    /// <summary>Gets the sanitized display filename, also the stored object's leaf name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; }

    /// <summary>Gets the exact byte length.</summary>
    [JsonPropertyName("bytes")]
    public long Bytes { get; }
}

/// <summary>Base64-encoded file upload accompanying one wire request.</summary>
public sealed class EncodedFileAttachment
{
    /// <summary>Creates an encoded file envelope.</summary>
    /// <param name="data">Canonical base64 encoding of the file bytes.</param>
    /// <param name="name">Optional display name; it is never interpreted as a path.</param>
    [JsonConstructor]
    public EncodedFileAttachment(string data, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        Data = data;
        Name = name;
    }

    /// <summary>Gets the canonical base64 encoding of the file bytes.</summary>
    [JsonPropertyName("data")]
    public string Data { get; }

    /// <summary>Gets the optional display name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; }
}

/// <summary>Request to durably commit one file byte-for-byte.</summary>
public sealed class SaveFileAttachment
{
    /// <summary>Creates a verbatim save request.</summary>
    /// <param name="data">Exact file bytes.</param>
    /// <param name="name">Optional display name; it is never interpreted as a path.</param>
    public SaveFileAttachment(byte[] data, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        Data = data;
        Name = name;
    }

    /// <summary>Gets the exact file bytes.</summary>
    public byte[] Data { get; }

    /// <summary>Gets the optional display name.</summary>
    public string? Name { get; }
}

/// <summary>Request to durably commit one file from bounded byte chunks.</summary>
public sealed class SaveFileStreamAttachment
{
    /// <summary>Creates a streamed verbatim save request.</summary>
    /// <param name="data">
    /// Exact file bytes in order; providers must not retain the complete
    /// sequence in memory.
    /// </param>
    /// <param name="name">Optional display name; it is never interpreted as a path.</param>
    /// <param name="signal">Optional cancellation for source reads and storage writes.</param>
    public SaveFileStreamAttachment(
        IAsyncEnumerable<byte[]> data,
        string? name = null,
        CancellationToken signal = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        Data = data;
        Name = name;
        Signal = signal;
    }

    /// <summary>Gets the exact file bytes in order.</summary>
    public IAsyncEnumerable<byte[]> Data { get; }

    /// <summary>Gets the optional display name.</summary>
    public string? Name { get; }

    /// <summary>Gets the optional cancellation covering source reads and storage writes.</summary>
    public CancellationToken Signal { get; }
}
