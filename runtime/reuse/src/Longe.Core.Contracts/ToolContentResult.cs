using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>工具结果中的显式文本/图片内容；图片只携带持久引用。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolContentResult
{
    /// <summary>与普通工具 JSON 区分的保留类型标记。</summary>
    public const string Schema = "longe.tool-content/v1";
    private static readonly Utf16JsonCodec<ToolContentResult> Codec =
        Utf16Json.CreateCodec(CoreJsonContext.Default.ToolContentResult);

    /// <summary>恢复独立、有序的工具内容，拒绝未知版本与矛盾位置。</summary>
    [JsonConstructor]
    public ToolContentResult(string kind, IReadOnlyList<ToolContentBlock> content, ToolContentPresentation? presentationMeta = null)
    {
        if (kind != Schema) throw new ArgumentException("Unknown tool content version.", nameof(kind));
        ArgumentNullException.ThrowIfNull(content);
        var copy = content.ToArray();
        for (var index = 0; index < copy.Length; index++)
        {
            ArgumentNullException.ThrowIfNull(copy[index]);
            if (copy[index].Attachment is { } attachment && attachment.Order != index)
                throw new ArgumentException("Tool image order must match its content position.", nameof(content));
        }
        Content = Array.AsReadOnly(copy);
        PresentationMeta = presentationMeta;
    }

    /// <summary>获取保留类型标记。</summary>
    public string Kind => Schema;

    /// <summary>获取按原始次序保存的文本与引用。</summary>
    public IReadOnlyList<ToolContentBlock> Content { get; }

    /// <summary>工具明确发布的显示路径，不构成图片引用或文件访问权限。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolContentPresentation? PresentationMeta { get; }

    /// <summary>附加解析后的显示路径；模型与 PTC 继续只消费内容块。</summary>
    public ToolContentResult WithPresentationPath(string path) => new(Schema, Content, new ToolContentPresentation(path));

    /// <summary>从已验证的块创建结果。</summary>
    public static ToolContentResult Create(params ToolContentBlock[] content) => new(Schema, content);

    /// <summary>生成保留每个 UTF-16 code unit 的 detached JSON。</summary>
    public JsonElement ToJson() => Codec.Serialize(this);

    /// <summary>读取显式保留标记；普通 JSON 或包含 JSON 的字符串不被推断为图片结果。</summary>
    public static ToolContentResult? Read(object? value)
    {
        if (value is ToolContentResult typed) return typed;
        if (value is JsonDocument document) value = document.RootElement;
        if (value is not JsonElement { ValueKind: JsonValueKind.Object } element) return null;
        // 普通工具 JSON 的属性名也可能包含孤立 surrogate，不经 STJ scalar 解码探测标记。
        var kind = element.EnumerateObject()
            .Where(property => Utf16JsonString.ReadName(property) == "kind")
            .Select(property => property.Value).LastOrDefault();
        if (kind.ValueKind != JsonValueKind.String
            || !Utf16JsonString.Read(kind).StartsWith("longe.tool-content/", StringComparison.Ordinal))
            return null;
        return Codec.Deserialize(element) ?? throw new ArgumentException("Tool content cannot be null.", nameof(value));
    }

    /// <summary>获取图片出现次序；不从结果 metadata 推断引用。</summary>
    public IReadOnlyList<MessageAttachment> Images()
        => Content.Where(block => block.Attachment is not null).Select(block => block.Attachment!).ToArray();

    /// <summary>将最终内容投递为独立 producer-attributed user context（上游 PTC 的 <c>kind:'ptc-mode'</c>），供下一 step 使用。</summary>
    public InboxMessage ToContext()
        => new(Guid.CreateVersion7().ToString(),
            new ChatMessage(ChatRole.User, Content.Where(block => block.Type == "text")
                .Select(block => (AIContent)new TextContent(block.Text!)).ToList()),
            InboxMessageSource.OfKind("ptc-mode"), Images());
}

/// <summary>工具内容的闭合文本/图片分支，不接受路径或内联 bytes 字段。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolContentBlock
{
    /// <summary>恢复一个且仅一个文本或图片分支。</summary>
    [JsonConstructor]
    public ToolContentBlock(string type, string? text = null, MessageAttachment? attachment = null)
    {
        if (type == "text")
        {
            ArgumentNullException.ThrowIfNull(text);
            if (attachment is not null) throw new ArgumentException("Text cannot carry an attachment.", nameof(attachment));
        }
        else if (type == "image")
        {
            ArgumentNullException.ThrowIfNull(attachment);
            if (text is not null) throw new ArgumentException("Image cannot carry a text field.", nameof(text));
            if (attachment.AttachmentId.Length != 64 || !attachment.AttachmentId.All(char.IsAsciiHexDigit)
                || attachment.Sha256 != attachment.AttachmentId || attachment.ByteCount <= 0
                || attachment.Width <= 0 || attachment.Height <= 0
                || !attachment.MediaType.StartsWith("image/", StringComparison.Ordinal)
                || attachment.MediaType.Length <= 6
                || !attachment.MediaType[6..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '+' or '.'))
                throw new ArgumentException("Tool images require a content-addressed image reference with dimensions.", nameof(attachment));
        }
        else throw new ArgumentException("Unknown tool content block.", nameof(type));
        Type = type;
        Text = text;
        Attachment = attachment;
    }

    /// <summary>获取 text 或 image 分支。</summary>
    public string Type { get; }

    /// <summary>获取文本分支内容。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; }

    /// <summary>获取图片分支的持久引用。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MessageAttachment? Attachment { get; }

    /// <summary>创建文本块。</summary>
    public static ToolContentBlock FromText(string text) => new("text", text);

    /// <summary>创建图片引用块。</summary>
    public static ToolContentBlock FromImage(MessageAttachment attachment) => new("image", attachment: attachment);
}

/// <summary>只携带工具解析后的显示路径；不携带图片引用副本或读取权限。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolContentPresentation
{
    /// <summary>恢复显式非空显示路径，不授予读取权限。</summary>
    [JsonConstructor]
    public ToolContentPresentation(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
    }

    /// <summary>获取工具解析后的显示路径。</summary>
    public string Path { get; }
}
