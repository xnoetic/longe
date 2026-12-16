using Longe.Core;

namespace Longe.Llm;

/// <summary>图片请求与压力估算共享的说明文本；路径只属于本次投影。</summary>
public static class ImageRequestText
{
    /// <summary>标明图片身份、本次实际 preview 尺寸与可选的只读主图路径。</summary>
    public static string Retained(MessageAttachment occurrence, int width, int height, string? executionPath = null)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return FormattableString.Invariant($"Image {Identity(occurrence)}; request preview {width}x{height}px.")
            + (executionPath is null
                ? " It may be resized or re-encoded; source dimensions, format, and byte size may differ."
                : Access(occurrence, executionPath));
    }

    /// <summary>保留被淘汰图片的身份与恢复访问方式。</summary>
    public static string Offloaded(MessageAttachment occurrence, string? executionPath = null)
        => $"[image omitted to fit request image limits; {Identity(occurrence)}."
            + (executionPath is null
                ? " No local normalized image path is available; ask the user to attach it again if needed.]"
                : Access(occurrence, executionPath) + "]");

    private static string Identity(MessageAttachment occurrence)
        => occurrence.Name is null ? occurrence.AttachmentId
            : $"{Utf16JsonString.Quote(occurrence.Name)} ({occurrence.AttachmentId})";

    private static string Access(MessageAttachment occurrence, string path)
    {
        var extension = occurrence.MediaType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => throw new InvalidDataException("unsupported normalized image media type")
        };
        return FormattableString.Invariant($" Normalized copy (read-only; may be resized or re-encoded): {Utf16JsonString.Quote(path)} ({occurrence.Width}x{occurrence.Height}px, {occurrence.MediaType}).")
            + " Source dimensions, format, and byte size may differ."
            + $" Copy to a writable path ending in {extension} before editing.";
    }
}
