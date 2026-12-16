using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Longe.Core;

namespace Longe.Llm;

/// <summary>
/// Immutable model messages and transport options passed through the <c>llm/stream</c>
/// waterfall. Materialization always returns fresh mutable MEAI objects.
/// </summary>
public sealed class LlmStreamRequest
{
    private sealed record DeclarationSnapshot(
        string Name,
        string Description,
        JsonElement JsonSchema,
        JsonElement? ReturnJsonSchema);

    private static readonly JsonTypeInfo<ChatMessage[]> MessagesJsonTypeInfo =
        (JsonTypeInfo<ChatMessage[]>)(AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ChatMessage[]))
            ?? throw new InvalidOperationException("Microsoft.Extensions.AI has no ChatMessage[] JSON metadata."));
    private static readonly Utf16JsonCodec<ChatMessage[]> MessagesCodec = Utf16Json.CreateCodec(MessagesJsonTypeInfo);
    private readonly Dictionary<(int Message, int Content), LlmToolResultContent> _toolContents = [];
    private readonly Dictionary<(int Message, int Content), LlmRequestImageContent> _requestImages = [];
    private readonly Dictionary<(int Message, int Content), ToolUpdateContent> _toolUpdates = [];
    private readonly JsonElement _messages;
    private readonly DeclarationSnapshot[] _tools;

    /// <summary>Snapshots one provider dispatch.</summary>
    /// <param name="messages">Messages in wire request order.</param>
    /// <param name="config">Effective provider, model, and sampling configuration.</param>
    /// <param name="tools">Detached model-visible function declarations.</param>
    /// <param name="toolHistory">该请求挂载的声明序列历史（dsh <c>GenerateOptions.toolHistory</c>）；缺席表示无增量上下文。</param>
    /// <param name="cancellation">Caller cancellation for this dispatch.</param>
    public LlmStreamRequest(
        IEnumerable<ChatMessage> messages,
        LlmCallConfig config,
        IEnumerable<AIFunctionDeclaration> tools,
        ToolHistory? toolHistory = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);
        Config = config ?? throw new ArgumentNullException(nameof(config));
        ToolHistory = toolHistory;
        var snapshot = messages.ToArray();
        for (var messageIndex = 0; messageIndex < snapshot.Length; messageIndex++)
        {
            var original = snapshot[messageIndex];
            for (var contentIndex = 0; contentIndex < original.Contents.Count; contentIndex++)
            {
                AIContent replacement;
                switch (original.Contents[contentIndex])
                {
                    case LlmRequestImageContent image:
                        _requestImages.Add((messageIndex, contentIndex), image.Copy());
                        // JSON 只冻结通用 metadata；bytes 与身份一同保存在私有快照，避免重复编码。
                        replacement = new DataContent(ReadOnlyMemory<byte>.Empty, image.MediaType)
                        {
                            Name = image.Name,
                            Annotations = image.Annotations,
                            AdditionalProperties = image.AdditionalProperties,
                            RawRepresentation = image.RawRepresentation,
                        };
                        break;
                    case FunctionResultContent { Result: LlmToolResultContent content } result:
                        _toolContents.Add((messageIndex, contentIndex), content);
                        replacement = CopyResult(result, null);
                        break;
                    case ToolUpdateContent update:
                        _toolUpdates.Add((messageIndex, contentIndex), update);
                        // 与请求图片同一条路：JSON 只留 MEAI 可序列化的占位块，真实块留在私有快照。
                        replacement = new TextContent(string.Empty);
                        break;
                    default:
                        continue;
                }
                if (ReferenceEquals(snapshot[messageIndex], original))
                {
                    snapshot[messageIndex] = original.Clone();
                    snapshot[messageIndex].Contents = original.Contents.ToList();
                }
                snapshot[messageIndex].Contents[contentIndex] = replacement;
            }
        }
        _messages = MessagesCodec.Serialize(snapshot);
        _tools = tools.Select(tool => new DeclarationSnapshot(
            tool.Name,
            tool.Description,
            tool.JsonSchema.Clone(),
            tool.ReturnJsonSchema?.Clone())).ToArray();
        Cancellation = cancellation;
    }

    /// <summary>Gets the immutable effective call configuration.</summary>
    public LlmCallConfig Config { get; }

    /// <summary>Gets the declaration-series history attached to this request, if any.</summary>
    public ToolHistory? ToolHistory { get; }

    /// <summary>Gets caller cancellation for this dispatch.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>Creates fresh messages in their original request order.</summary>
    /// <returns>Detached mutable MEAI messages.</returns>
    public IReadOnlyList<ChatMessage> MaterializeMessages()
    {
        var messages = MessagesCodec.Deserialize(_messages)
            ?? throw new JsonException("The immutable LLM message snapshot is null.");
        foreach (var (position, content) in _toolContents)
        {
            var result = (FunctionResultContent)messages[position.Message].Contents[position.Content];
            messages[position.Message].Contents[position.Content] = CopyResult(result, content);
        }
        foreach (var (position, snapshot) in _requestImages)
        {
            var metadata = (DataContent)messages[position.Message].Contents[position.Content];
            var image = snapshot.Copy();
            image.Name = metadata.Name;
            image.Annotations = metadata.Annotations;
            image.AdditionalProperties = metadata.AdditionalProperties;
            image.RawRepresentation = metadata.RawRepresentation;
            messages[position.Message].Contents[position.Content] = image;
        }
        foreach (var (position, update) in _toolUpdates)
        {
            messages[position.Message].Contents[position.Content] = update;
        }
        return messages;
    }

    private static FunctionResultContent CopyResult(FunctionResultContent result, object? value)
        => new(result.CallId, value)
        {
            Annotations = result.Annotations,
            AdditionalProperties = result.AdditionalProperties,
            RawRepresentation = result.RawRepresentation,
        };

    /// <summary>Creates fresh options matching the snapshotted transport request.</summary>
    /// <returns>A detached mutable MEAI options object; <see cref="ToolHistory"/> 随 options 传递。</returns>
    public ChatOptions MaterializeOptions()
    {
        var options = Config.CreateChatOptions(_tools.Select(tool => AIFunctionFactory.CreateDeclaration(
            tool.Name,
            tool.Description,
            tool.JsonSchema.Clone(),
            tool.ReturnJsonSchema?.Clone())));
        if (ToolHistory is { } toolHistory)
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[Longe.Core.ToolHistory.ChatOptionsKey] = toolHistory;
        }

        return options;
    }
}
