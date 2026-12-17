using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>Core model-history event descriptors understood by every session.</summary>
public static class SessionEventTypes
{
    private static readonly JsonTypeInfo<ChatMessage> ChatMessageJsonTypeInfo =
        (JsonTypeInfo<ChatMessage>)(AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ChatMessage))
            ?? throw new InvalidOperationException("Microsoft.Extensions.AI has no ChatMessage JSON metadata."));
    private static readonly Utf16JsonCodec<ChatMessage> ChatMessageCodec = Utf16Json.CreateCodec(ChatMessageJsonTypeInfo);
    private static readonly JsonSerializerOptions ToolResultJsonOptions = new(AIJsonUtilities.DefaultOptions)
    {
        Converters = { new ToolResultMessageConverter() },
    };
    private static readonly Utf16JsonCodec<ChatMessage> ToolResultCodec = Utf16Json.CreateCodec<ChatMessage>(ToolResultJsonOptions);
    private static readonly Utf16JsonCodec<ToolFailureInfo> ToolFailureInfoCodec =
        Utf16Json.CreateCodec(CoreJsonContext.Default.ToolFailureInfo);

    /// <summary>标记本次恢复历史的结束；不进入模型 surface。</summary>
    public static SessionEventType<EndSeedEventData> EndSeed { get; } = new(
        "session/end-seed", Utf16Json.CreateCodec(CoreJsonContext.Default.EndSeedEventData));

    /// <summary>
    /// Records the durable system prompt at one surface position（dsh V3 surface node 0 语义）。
    /// 首个节点是 protected head：只能被恰好覆盖它的 <c>system/message</c> replace 改写；
    /// 空 content 的节点不产生 wire message 但保留 surface 位置。
    /// </summary>
    public static SessionEventType<SystemMessageEventData> SystemMessage { get; } = new(
        "system/message",
        Utf16Json.CreateCodec(CoreJsonContext.Default.SystemMessageEventData),
        ValidateSystemMessage,
        data => data.ProjectMessage());

    /// <summary>Records the complete non-surface inputs required to reconstruct one model request.</summary>
    public static SessionEventType<RequestHeaderEventData> RequestHeader { get; } = new(
        "request/header",
        Utf16Json.CreateCodec(CoreJsonContext.Default.RequestHeaderEventData),
        ValidateRequestHeader,
        validateElement: ValidateRequestHeaderElement);

    /// <summary>记录每次实际尝试的冻结 header 与输入边界。</summary>
    public static SessionEventType<RequestStartEventData> RequestStart { get; } = new(
        "request/start",
        Utf16Json.CreateCodec(CoreJsonContext.Default.RequestStartEventData),
        static data => ArgumentNullException.ThrowIfNull(data),
        requiredOnRead: false);

    /// <summary>
    /// 结算 <c>request/start</c> 开启、却没有提交 <c>assistant/message</c> 就失败的一次模型尝试
    /// （上游 <c>assistant/attempt</c>，web wire 映射成该事件）。可选事件：它既不进 surface 也不
    /// 改变模型历史，旧读者跳过它只是看不到失败尝试的结算。
    /// </summary>
    public static SessionEventType<RequestFailedEventData> RequestFailed { get; } = new(
        "request/failed",
        Utf16Json.CreateCodec(CoreJsonContext.Default.RequestFailedEventData),
        static data => ArgumentNullException.ThrowIfNull(data),
        requiredOnRead: false);

    /// <summary>Records a complete attributed user-role message.</summary>
    public static SessionEventType<UserMessageEventData> UserMessage { get; } = new(
        "user/message",
        Utf16Json.CreateCodec(CoreJsonContext.Default.UserMessageEventData),
        ValidateUserMessage,
        data => data.MaterializeMessage());

    /// <summary>
    /// Records one incremental agent session change admitted at the named turn and step
    /// （dsh <c>developer/message</c>）：request/header 相对 baseline 的工具名集合差集，
    /// additions 在前 removals 在后，<c>headerSeq</c> 仅在存在 addition 时指向定义它的 header。
    /// required-on-read surface 事件——它改写 model-visible surface，旧读者必须拒绝。
    /// </summary>
    public static SessionEventType<DeveloperMessageEventData> DeveloperMessage { get; } = new(
        "developer/message",
        Utf16Json.CreateCodec(CoreJsonContext.Default.DeveloperMessageEventData),
        static data => _ = data.Message,
        static data => data.Message);

    /// <summary>Records a complete assistant-role message; <c>interrupted</c> marks a cancel-prefix finalize.</summary>
    /// <remarks>
    /// 只带 <see cref="UsageContent"/> 的消息（如 max-tokens 丢弃了全部 tool call）仍是
    /// durable 的 usage 与完成锚点，但不进入模型 surface：上游 usage 在 content 之外，
    /// surface 对空 content 返回 null。
    /// </remarks>
    public static SessionEventType<AssistantMessageEventData> AssistantMessage { get; } = new(
        "assistant/message",
        Utf16Json.CreateCodec(CoreJsonContext.Default.AssistantMessageEventData),
        ValidateAssistantMessage,
        data => data.MaterializeMessage() is { } message
            && message.Contents.Any(static content => content is not UsageContent)
                ? message
                : null);

    /// <summary>Records a complete tool-role result message.</summary>
    /// <remarks>
    /// durable data 在消息对象上多一个可选的顶层 <c>error{name,code,reason?}</c>
    /// （上游同名字段；本实现把 message 本身作为 data，error 提升为顶层属性）。
    /// <c>reason</c> 只是 UI 可见细节：读取回放时整个 <c>error</c> 被丢弃，
    /// 永不进入模型上下文。same-version：无 error 的旧数据与带 error 的新数据
    /// 互相可读；带 error 而无 isError 失败标记的数据写入与读取都被拒绝。
    /// </remarks>
    public static SessionEventType<ChatMessage> ToolResult { get; } = new(
        "tool/result",
        ToolResultCodec,
        ValidateToolResult,
        message => message,
        AllowsToolResultRewrite);

    /// <summary><c>tool/result</c> durable data 上可选的顶层 error 属性名。</summary>
    public const string ToolResultErrorProperty = "error";

    /// <summary><c>tool/result</c> durable data 上可选的顶层 meta 属性名（上游 FsReadMeta 类持久展示 metadata）。</summary>
    public const string ToolResultMetaProperty = "meta";

    /// <summary>
    /// 把持久展示 metadata 挂到一条出站 tool/result 消息：序列化时提升为
    /// 事件数据的顶层 <c>meta</c> 字段；回放读取时丢弃，模型永不可见。
    /// </summary>
    /// <param name="message">出站 tool 消息。</param>
    /// <param name="meta">JSON 可序列化的展示 metadata（上游 opaque <c>meta</c>）。</param>
    /// <returns>同一条消息。</returns>
    public static ChatMessage WithToolResultMeta(this ChatMessage message, JsonElement meta)
    {
        ArgumentNullException.ThrowIfNull(message);
        (message.AdditionalProperties ??= new AdditionalPropertiesDictionary())[ToolResultMetaProperty] =
            JsonDocument.Parse(meta.GetRawText()).RootElement.Clone();
        return message;
    }

    /// <summary>
    /// 把 durable error 身份挂到一条出站 tool/result 消息：序列化时提升为
    /// 事件数据的顶层 <c>error</c> 字段；回放读取时丢弃，模型永不可见。
    /// </summary>
    /// <param name="message">出站 tool 消息。</param>
    /// <param name="info">上游 ToolErrorInfo 对应的 error 身份。</param>
    /// <returns>同一条消息。</returns>
    public static ChatMessage WithToolResultError(this ChatMessage message, ToolFailureInfo info)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(info);
        // 经 code-unit codec 序列化，孤立 surrogate 在 durable error.reason 中也不丢。
        (message.AdditionalProperties ??= new AdditionalPropertiesDictionary())[ToolResultErrorProperty] =
            ToolFailureInfoCodec.Serialize(info);
        return message;
    }

    /// <summary>Records bounded replayable card facts immediately after their raw tool result.</summary>
    public static SessionEventType<ToolPresentationMetadata> ToolPresentation { get; } = new(
        "tool/presentation",
        CoreJsonContext.Default.ToolPresentationMetadata);

    /// <summary>Records one normalized inbox mutation. Live dispatch precedes projection mutation.</summary>
    public static SessionEventType<InboxSplicedEventData> InboxSpliced { get; } = new(
        "agent/inbox/spliced",
        Utf16Json.CreateCodec(CoreJsonContext.Default.InboxSplicedEventData),
        ValidateInboxSpliced);

    /// <summary>记录在 queued/steering 两个列表之间一次性提交的 occurrence 移动。</summary>
    public static SessionEventType<InboxMovedEventData> InboxMoved { get; } = new(
        "agent/inbox/moved", Utf16Json.CreateCodec(CoreJsonContext.Default.InboxMovedEventData),
        requiredOnRead: false);

    /// <summary>Opens a turn before the driver claims queued input.</summary>
    public static SessionEventType<TurnStartEventData> TurnStart { get; } = new(
        "turn/start",
        Utf16Json.CreateCodec(CoreJsonContext.Default.TurnStartEventData));

    /// <summary>Closes a turn with the reason that ended it.</summary>
    public static SessionEventType<TurnEndEventData> TurnEnd { get; } = new(
        "turn/end",
        Utf16Json.CreateCodec(CoreJsonContext.Default.TurnEndEventData));

    /// <summary>Opens one model call plus the tool executions it requested.</summary>
    public static SessionEventType<StepBoundaryEventData> StepStart { get; } = new(
        "step/start",
        Utf16Json.CreateCodec(CoreJsonContext.Default.StepBoundaryEventData));

    /// <summary>Closes one step.</summary>
    public static SessionEventType<StepBoundaryEventData> StepEnd { get; } = new(
        "step/end",
        Utf16Json.CreateCodec(CoreJsonContext.Default.StepBoundaryEventData));

    /// <summary>Records one model-declared tool invocation before its body starts.</summary>
    public static SessionEventType<ToolCallEventData> ToolCall { get; } = new(
        "tool/call",
        Utf16Json.CreateCodec(CoreJsonContext.Default.ToolCallEventData));

    /// <summary>记录一个 provider 无关的 assistant 流式分片。</summary>
    public static SessionEventType<AssistantChunkEventData> AssistantChunk { get; } = new(
        "assistant/chunk",
        Utf16Json.CreateCodec(CoreJsonContext.Default.AssistantChunkEventData),
        ValidateAssistantChunk);

    /// <summary>Records one durable model-selection intent for the session's next request.</summary>
    public static SessionEventType<ModelSelectionEventData> ModelSelection { get; } = new(
        "model/selection",
        Utf16Json.CreateCodec(CoreJsonContext.Default.ModelSelectionEventData),
        static data => ArgumentNullException.ThrowIfNull(data));

    /// <summary>Records the model context-window capacity observed at request assembly.</summary>
    public static SessionEventType<RequestContextEventData> RequestContext { get; } = new(
        "request/context",
        Utf16Json.CreateCodec(CoreJsonContext.Default.RequestContextEventData),
        static data => ArgumentNullException.ThrowIfNull(data));

    /// <summary>
    /// 一次把若干当前 surface 节点上的图片 occurrence 标记为已卸载（dsh
    /// <c>compaction-image-offload</c> 的 durable 修复事件）。事件自身不进入
    /// surface，语义由注册的 <see cref="SessionMessageProjection"/> 解释；
    /// 没有投影时 fold 失败关闭，旧读者也必须拒绝（required-on-read），
    /// 否则已卸载的图片会在回放中静默复活。
    /// </summary>
    public static SessionEventType<ImageOffloadData> ImageOffload { get; } = new(
        "image/offload",
        Utf16Json.CreateCodec(CoreJsonContext.Default.ImageOffloadData),
        static data => ArgumentNullException.ThrowIfNull(data),
        requiresMessageProjection: true);

    /// <summary>Gets the fixed model-history event descriptors.</summary>
    public static IReadOnlyList<SessionEventType> All { get; } =
        Array.AsReadOnly(
        new SessionEventType[]
        {
            EndSeed,
            SystemMessage,
            UserMessage,
            DeveloperMessage,
            AssistantMessage,
            ToolResult,
            ToolPresentation,
            RequestHeader,
            RequestStart,
            RequestFailed,
            InboxSpliced,
            InboxMoved,
            TurnStart,
            TurnEnd,
            StepStart,
            StepEnd,
            ToolCall,
            AssistantChunk,
            ModelSelection,
            RequestContext,
            ImageOffload,
        });

    /// <summary>durable developer message 的 block 判别名（上游 <c>type: 'tool-addition'</c>）。</summary>
    public const string ToolAdditionBlock = "tool-addition";

    /// <summary>durable developer message 的 block 判别名（上游 <c>type: 'tool-removal'</c>）。</summary>
    public const string ToolRemovalBlock = "tool-removal";

    /// <summary>developer message 的 source kind（上游 <c>{kind:'tool-registry'}</c>）。</summary>
    public const string ToolRegistrySourceKind = "tool-registry";

    /// <summary>developer-role ChatRole（上游 <c>role: 'developer'</c>）。</summary>
    public static readonly ChatRole DeveloperRole = new("developer");

    /// <summary>构造一条规范 developer message：additions 在前 removals 在后，source 为 tool-registry。</summary>
    public static ChatMessage CreateDeveloperMessage(
        string messageId,
        IEnumerable<string> additions,
        IEnumerable<string> removals)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var contents = additions.Select(name => (AIContent)new ToolAdditionContent(name))
            .Concat(removals.Select(name => (AIContent)new ToolRemovalContent(name)))
            .ToArray();
        if (contents.Length == 0)
        {
            throw new ArgumentException("A developer message must carry at least one tool-update block.");
        }

        return new ChatMessage(DeveloperRole, contents) { MessageId = messageId };
    }

    internal static JsonElement SnapshotDeveloperMessage(ChatMessage message)
    {
        ValidateDeveloperMessageContent(message, nameof(message));
        var contents = new JsonArray(message.Contents.Cast<ToolUpdateContent>().Select(block =>
            (JsonNode)new JsonObject
            {
                ["type"] = block.TypeName,
                ["toolName"] = block.ToolName,
            }).ToArray());
        var node = new JsonObject
        {
            ["id"] = message.MessageId,
            ["role"] = "developer",
            ["source"] = new JsonObject { ["kind"] = ToolRegistrySourceKind },
            ["content"] = contents,
        };
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    internal static ChatMessage ReadDeveloperMessage(JsonElement messageJson)
    {
        if (messageJson.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("A durable developer message must be a JSON object.");
        }

        var id = messageJson.GetProperty("id");
        if (id.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(Utf16JsonString.Read(id)))
        {
            throw new JsonException("A durable developer message requires a nonempty string id.");
        }

        if (messageJson.GetProperty("role").ValueKind != JsonValueKind.String
            || messageJson.GetProperty("role").GetString() != "developer")
        {
            throw new JsonException("A durable developer message role must be \"developer\".");
        }

        var source = messageJson.GetProperty("source");
        if (source.ValueKind != JsonValueKind.Object
            || !source.TryGetProperty("kind", out var sourceKind)
            || sourceKind.ValueKind != JsonValueKind.String
            || sourceKind.GetString() != ToolRegistrySourceKind)
        {
            throw new JsonException("A durable developer message source must be {kind:\"tool-registry\"}.");
        }

        var content = messageJson.GetProperty("content");
        if (content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0)
        {
            throw new JsonException("A durable developer message content must be a nonempty array.");
        }

        var contents = content.EnumerateArray().Select<JsonElement, AIContent>(block =>
        {
            if (block.ValueKind != JsonValueKind.Object
                || !block.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || !block.TryGetProperty("toolName", out var toolName)
                || toolName.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(toolName.GetString()))
            {
                throw new JsonException("A developer message block requires string type and toolName.");
            }

            return type.GetString() switch
            {
                ToolAdditionBlock => new ToolAdditionContent(toolName.GetString()!),
                ToolRemovalBlock => new ToolRemovalContent(toolName.GetString()!),
                var unknown => throw new JsonException(
                    $"A developer message block type '{unknown}' is not supported."),
            };
        }).ToArray();

        var message = new ChatMessage(DeveloperRole, contents)
        {
            MessageId = Utf16JsonString.Read(id),
        };
        ValidateDeveloperMessageContent(message, nameof(messageJson));
        // 与 assistant/user/system 同一道 canonical 防线：unknown 或非 canonical 字段一律拒读。
        var normalized = SnapshotDeveloperMessage(message);
        if (!SessionJsonValue.DeepEquals(messageJson, normalized))
        {
            throw new JsonException(
                "A durable developer message contains unknown or non-canonical JSON fields.");
        }

        return message;
    }

    private static void ValidateDeveloperMessageContent(ChatMessage message, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(message, parameterName);
        if (message.Role != DeveloperRole)
        {
            throw new ArgumentException("A developer message must use the developer role.", parameterName);
        }

        if (message.AuthorName is not null
            || message.CreatedAt is not null
            || message.MessageId is not { Length: > 0 })
        {
            throw new ArgumentException(
                "A durable developer message requires a nonempty id and no other message metadata.",
                parameterName);
        }

        if (message.AdditionalProperties is not null)
        {
            throw new ArgumentException(
                "A durable developer message cannot contain additionalProperties.",
                parameterName);
        }

        if (message.Contents.Count == 0)
        {
            throw new ArgumentException("A developer message must carry at least one tool-update block.", parameterName);
        }

        var removals = false;
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case ToolAdditionContent:
                    if (removals)
                    {
                        throw new ArgumentException(
                            "Developer message tool-addition blocks must precede tool-removal blocks.",
                            parameterName);
                    }

                    break;
                case ToolRemovalContent:
                    removals = true;
                    break;
                default:
                    throw new ArgumentException(
                        "A durable developer message can only contain tool-update blocks.",
                        parameterName);
            }
        }
    }

    private static void ValidateAssistantMessage(AssistantMessageEventData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var message = data.Message;
        ValidateMessage(message, ChatRole.Assistant);
        if (data.Interrupted)
        {
            // 取消收尾只保留已交付的 text/reasoning 前缀；没有真实结果的 tool call 不得进入 durable surface。
            if (message.Contents.Any(content => content is FunctionCallContent))
            {
                throw new ArgumentException(
                    "An interrupted assistant message must not carry unfulfilled tool calls.",
                    nameof(data));
            }
        }
    }

    internal static JsonElement SnapshotAssistantMessage(ChatMessage message)
    {
        ValidateMessage(message, ChatRole.Assistant);
        return ChatMessageCodec.Serialize(message);
    }

    internal static ChatMessage ReadAssistantMessage(JsonElement messageJson)
    {
        var message = ChatMessageCodec.Deserialize(messageJson)
            ?? throw new JsonException("A durable assistant message cannot be null.");
        ValidateMessage(message, ChatRole.Assistant);
        // 与 ReadUserMessage/ReadSystemMessage 同一道 canonical 防线：未知或非
        // canonical 字段一律拒读，不让旧读者静默丢字段继续回放 required surface 事件。
        var normalized = ChatMessageCodec.Serialize(message);
        if (!SessionJsonValue.DeepEquals(messageJson, normalized))
        {
            throw new JsonException(
                "A durable assistant message contains unknown or non-canonical JSON fields.");
        }

        return message;
    }

    internal static void ValidateMessage(ChatMessage message, ChatRole role)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Role != role)
        {
            throw new ArgumentException($"The event requires a {role} message.", nameof(message));
        }

        if (message.RawRepresentation is not null)
        {
            throw new ArgumentException(
                "ChatMessage.RawRepresentation is not durable JSON.",
                nameof(message));
        }

        // image/offload 标记是纯投影状态：durable 负载中出现它说明有人把投影输出
        // 当 durable 消息写入，会绕过 image/offload 事件日志造成回放不一致。
        if (message.AdditionalProperties?.ContainsKey(SessionImageOffloadMarks.MarkerKey) == true)
        {
            throw new ArgumentException(
                "The image-offload marker is projection state and cannot be persisted.",
                nameof(message));
        }

        foreach (var content in message.Contents)
        {
            if (content.RawRepresentation is not null)
            {
                throw new ArgumentException(
                    $"{content.GetType().Name}.RawRepresentation is not durable JSON.",
                    nameof(message));
            }

            if (content.AdditionalProperties?.ContainsKey(SessionImageOffloadMarks.MarkerKey) == true)
            {
                throw new ArgumentException(
                    "The image-offload marker is projection state and cannot be persisted.",
                    nameof(message));
            }

            if (content.Annotations is not null)
            {
                foreach (var annotation in content.Annotations)
                {
                    if (annotation.RawRepresentation is not null)
                    {
                        throw new ArgumentException(
                            $"{annotation.GetType().Name}.RawRepresentation is not durable JSON.",
                            nameof(message));
                    }
                }
            }

            if (content is FunctionCallContent { Exception: not null })
            {
                throw new ArgumentException(
                    "FunctionCallContent.Exception is not serialized by Microsoft.Extensions.AI.",
                    nameof(message));
            }

            if (content is FunctionResultContent { Exception: not null })
            {
                throw new ArgumentException(
                    "FunctionResultContent.Exception is not serialized by Microsoft.Extensions.AI.",
                    nameof(message));
            }
        }
    }

    internal static JsonElement SnapshotUserMessage(ChatMessage message)
    {
        ValidateDurableUserMessage(message, nameof(message));
        return ChatMessageCodec.Serialize(message);
    }

    internal static ChatMessage ReadUserMessage(JsonElement messageJson)
    {
        var message = ChatMessageCodec.Deserialize(messageJson)
            ?? throw new JsonException("A durable user message cannot be null.");
        ValidateDurableUserMessage(message, nameof(messageJson));
        var normalized = ChatMessageCodec.Serialize(message);
        if (!SessionJsonValue.DeepEquals(messageJson, normalized))
        {
            throw new JsonException(
                "A durable user message contains unknown or non-canonical JSON fields.");
        }

        return message;
    }

    internal static IReadOnlyList<MessageAttachment> ValidateMessageAttachments(
        ChatMessage message,
        IReadOnlyList<MessageAttachment>? attachments,
        string parameterName)
        => ValidateMessageAttachments(message, attachments, null, parameterName).Images;

    /// <summary>
    /// 校验并排序同一交错序列中的图片与文件块：上游的 content 数组下标在 durable
    /// 形态下拆成 <paramref name="attachments"/> 与 <paramref name="files"/> 两个
    /// 有序侧数组，Order 在 contents+images+files 的合并空间里唯一且越界即拒。
    /// </summary>
    internal static (IReadOnlyList<MessageAttachment> Images, IReadOnlyList<MessageFileAttachment> Files)
        ValidateMessageAttachments(
            ChatMessage message,
            IReadOnlyList<MessageAttachment>? attachments,
            IReadOnlyList<MessageFileAttachment>? files,
            string parameterName)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateDurableUserMessage(message, parameterName);
        var imageCount = attachments?.Count ?? 0;
        var fileCount = files?.Count ?? 0;
        if (imageCount == 0 && fileCount == 0)
        {
            return (Array.Empty<MessageAttachment>(), Array.Empty<MessageFileAttachment>());
        }

        var combinedLength = checked(message.Contents.Count + imageCount + fileCount);
        var orders = new HashSet<int>();
        if (attachments is not null)
        {
            foreach (var attachment in attachments)
            {
                ArgumentNullException.ThrowIfNull(attachment);
                if (attachment.Order >= combinedLength)
                {
                    throw new ArgumentException(
                        $"attachment order {attachment.Order} is outside the {combinedLength}-block user message",
                        parameterName);
                }

                if (!orders.Add(attachment.Order))
                {
                    throw new ArgumentException(
                        $"attachment order {attachment.Order} appears twice in one user message",
                        parameterName);
                }
            }
        }

        if (files is not null)
        {
            foreach (var file in files)
            {
                ArgumentNullException.ThrowIfNull(file);
                if (file.Order >= combinedLength)
                {
                    throw new ArgumentException(
                        $"attachment order {file.Order} is outside the {combinedLength}-block user message",
                        parameterName);
                }

                if (!orders.Add(file.Order))
                {
                    throw new ArgumentException(
                        $"attachment order {file.Order} appears twice in one user message",
                        parameterName);
                }
            }
        }

        return (
            Array.AsReadOnly((attachments ?? (IReadOnlyList<MessageAttachment>)Array.Empty<MessageAttachment>())
                .OrderBy(static item => item.Order).ToArray()),
            Array.AsReadOnly((files ?? (IReadOnlyList<MessageFileAttachment>)Array.Empty<MessageFileAttachment>())
                .OrderBy(static item => item.Order).ToArray()));
    }

    private static void ValidateDurableUserMessage(ChatMessage message, string parameterName)
    {
        ValidateMessage(message, ChatRole.User);
        if (message.AuthorName is not null
            || message.CreatedAt is not null
            || message.MessageId is not null
            || message.AdditionalProperties is not null)
        {
            throw new ArgumentException(
                "A durable user message cannot contain message metadata.",
                parameterName);
        }

        if (message.Contents.Any(static content =>
            content is not TextContent
            || content.Annotations is not null
            || content.AdditionalProperties is not null))
        {
            throw new ArgumentException(
                "A durable user message can contain only metadata-free durable text blocks.",
                parameterName);
        }
    }

    private static void ValidateUserMessage(UserMessageEventData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var message = data.MaterializeMessage();
        _ = ValidateMessageAttachments(message, data.Attachments, data.Files, nameof(data));
    }

    private static void ValidateSystemMessage(SystemMessageEventData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        _ = data.MaterializeMessage();
    }

    internal static JsonElement SnapshotSystemMessage(ChatMessage message)
    {
        ValidateDurableSystemMessage(message, nameof(message));
        return ChatMessageCodec.Serialize(message);
    }

    internal static ChatMessage ReadSystemMessage(JsonElement messageJson)
    {
        var message = ChatMessageCodec.Deserialize(messageJson)
            ?? throw new JsonException("A durable system message cannot be null.");
        ValidateDurableSystemMessage(message, nameof(messageJson));
        var normalized = ChatMessageCodec.Serialize(message);
        if (!SessionJsonValue.DeepEquals(messageJson, normalized))
        {
            throw new JsonException(
                "A durable system message contains unknown or non-canonical JSON fields.");
        }

        return message;
    }

    private static void ValidateDurableSystemMessage(ChatMessage message, string parameterName)
    {
        ValidateMessage(message, ChatRole.System);
        if (message.AuthorName is not null
            || message.CreatedAt is not null
            || message.MessageId is not null
            || message.AdditionalProperties is not null)
        {
            throw new ArgumentException(
                "A durable system message cannot contain message metadata.",
                parameterName);
        }

        if (message.Contents.Any(static content =>
            content is not TextContent
            || content.Annotations is not null
            || content.AdditionalProperties is not null))
        {
            throw new ArgumentException(
                "A durable system message can contain only metadata-free durable text blocks.",
                parameterName);
        }
    }

    private static void ValidateRequestHeader(RequestHeaderEventData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(data.Header);
        if (!Enum.IsDefined(data.Reason))
        {
            throw new ArgumentOutOfRangeException(nameof(data), "Unknown request-header reason.");
        }
    }

    /// <summary>
    /// V3 canonical envelope 检查（dsh <c>validateSessionEventData</c> 等价）：
    /// <c>header.system</c> 任何形式都必须缺席（system prompt 在 <c>system/message</c> surface
    /// 节点上），<c>tools: []</c> 与 <c>adapterDefaults: {}</c> 是非 canonical 写法。
    /// </summary>
    private static void ValidateRequestHeaderElement(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("request/header data must be an object.");
        }

        if (!data.TryGetProperty("header", out var header)
            || header.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("request/header header must be an object.");
        }

        if (header.TryGetProperty("system", out _))
        {
            throw new InvalidDataException(
                "request/header must omit header.system; the system prompt lives on system/message surface nodes.");
        }

        if (header.TryGetProperty("tools", out var tools)
            && tools.ValueKind == JsonValueKind.Array
            && tools.GetArrayLength() == 0)
        {
            throw new InvalidDataException("request/header must omit empty tools.");
        }

        if (header.TryGetProperty("adapterDefaults", out var adapterDefaults)
            && adapterDefaults.ValueKind == JsonValueKind.Object
            && !adapterDefaults.EnumerateObject().MoveNext())
        {
            throw new InvalidDataException("request/header must omit empty adapterDefaults.");
        }

        // canonical marker：startsSeries 只能以字面 true 出现（dsh seed 校验同规则）。
        if (data.TryGetProperty("startsSeries", out var startsSeries)
            && startsSeries.ValueKind != JsonValueKind.True)
        {
            throw new InvalidDataException("request/header startsSeries must be literal true when present.");
        }
    }

    private static void ValidateInboxSpliced(InboxSplicedEventData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inserted in data.Inserted)
        {
            ReadUserMessage(inserted.Message);
            if (!ids.Add(inserted.Id))
            {
                throw new ArgumentException(
                    $"message \"{inserted.Id}\" is already pending",
                    nameof(data));
            }
        }
    }

    private static void ValidateAssistantChunk(AssistantChunkEventData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        _ = AssistantChunks.Validate(data.Chunk);
    }

    private static void ValidateToolResult(ChatMessage message)
    {
        ValidateMessage(message, ChatRole.Tool);
        if (message.Contents is not [FunctionResultContent])
        {
            throw new ArgumentException(
                "A tool/result event must contain exactly one function result.",
                nameof(message));
        }
        _ = ToolContentResult.Read(((FunctionResultContent)message.Contents[0]).Result);
    }

    private static bool AllowsToolResultRewrite(ChatMessage original, ChatMessage replacement)
    {
        // 只排除 result 值；CallId 与所有其他字段按原始 code unit 比较，不改变传入消息。
        var originalJson = StripResult(ToolResultCodec.Serialize(original));
        var replacementJson = StripResult(ToolResultCodec.Serialize(replacement));
        return SessionJsonValue.DeepEquals(originalJson, replacementJson);
    }

    private static JsonElement StripResult(JsonElement message)
    {
        var properties = new List<string>();
        foreach (var property in message.EnumerateObject())
        {
            if (!property.NameEquals("contents"))
            {
                properties.Add(property.ToString());
                continue;
            }
            var contents = property.Value.EnumerateArray().Select(content =>
                "{" + string.Join(",", content.EnumerateObject()
                    .Where(field => !field.NameEquals("result"))
                    .Select(field => field.ToString())) + "}");
            properties.Add("\"contents\":[" + string.Join(",", contents) + "]");
        }
        using var document = JsonDocument.Parse("{" + string.Join(",", properties) + "}");
        return document.RootElement.Clone();
    }

    /// <summary>
    /// tool/result 的 durable 形状转换器：写入时把出站消息 additionalProperties 里挂的
    /// <c>error</c> 提升为事件数据的顶层字段（上游把 error 放在 message 之外的 data 层，
    /// 本实现 message 即 data），其余字段保持 message 的规范序列化顺序；读取时整个
    /// <c>error</c> 被丢弃，<c>reason</c> 永不进入模型可见内容。error 只允许挂在带
    /// <c>longe.tool.failure</c> isError 标记的结果上，否则写入与读取都失败。
    /// </summary>
    private sealed class ToolResultMessageConverter : JsonConverter<ChatMessage>
    {
        public override ChatMessage? Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(ToolResultErrorProperty, out _))
            {
                RequireFailureMarker(root);
            }

            return ChatMessageCodec.Deserialize(root);
        }

        public override void Write(Utf8JsonWriter writer, ChatMessage value, JsonSerializerOptions options)
        {
            var node = Utf16Json.ToNode(ChatMessageCodec.Serialize(value)) as JsonObject
                ?? throw new JsonException("A tool/result message must serialize to a JSON object.");
            if (node["additionalProperties"] is JsonObject additional
                && additional.Remove(ToolResultErrorProperty, out var error))
            {
                RequireFailureMarker(value);
                if (additional.Count == 0)
                {
                    node.Remove("additionalProperties");
                }

                node[ToolResultErrorProperty] = error;
            }

            if (node["additionalProperties"] is JsonObject metaHolder
                && metaHolder.Remove(ToolResultMetaProperty, out var meta))
            {
                if (metaHolder.Count == 0)
                {
                    node.Remove("additionalProperties");
                }

                node[ToolResultMetaProperty] = meta;
            }

            node.WriteTo(writer, options);
        }

        private static void RequireFailureMarker(ChatMessage message)
        {
            if (message.Contents is [FunctionResultContent content]
                && content.AdditionalProperties?.ContainsKey(ToolExecutionOutcome.FailureProperty) == true)
            {
                return;
            }

            throw new JsonException(
                "A durable tool/result error requires the isError failure marker.");
        }

        private static void RequireFailureMarker(JsonElement message)
        {
            if (message.TryGetProperty("contents", out var contents)
                && contents.ValueKind == JsonValueKind.Array
                && contents.GetArrayLength() == 1
                && contents[0].ValueKind == JsonValueKind.Object
                && contents[0].TryGetProperty("additionalProperties", out var additional)
                && additional.ValueKind == JsonValueKind.Object
                && additional.TryGetProperty(ToolExecutionOutcome.FailureProperty, out _))
            {
                return;
            }

            throw new JsonException(
                "A durable tool/result error requires the isError failure marker.");
        }
    }
}
