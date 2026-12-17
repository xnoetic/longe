using System.Text.Json;

namespace Longe.Core;

/// <summary>记录带有 turn 和 step 位置的一个可持久化 assistant 流式分片。</summary>
public sealed class AssistantChunkEventData
{
    /// <summary>创建一个与调用方数据分离的分片事件载荷。</summary>
    /// <param name="turn">所属 turn 编号。</param>
    /// <param name="step">所属 step 编号。</param>
    /// <param name="chunk">与 provider 无关的流式分片 JSON。</param>
    public AssistantChunkEventData(long turn, long step, JsonElement chunk)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        Turn = turn;
        Step = step;
        Chunk = chunk.Clone();
    }

    /// <summary>获取所属 turn 编号。</summary>
    public long Turn { get; }

    /// <summary>获取所属 step 编号。</summary>
    public long Step { get; }

    /// <summary>获取已分离的 provider 无关流式分片。</summary>
    public JsonElement Chunk { get; }
}

/// <summary>Provider 无关 assistant 流式分片的判别类型。</summary>
public enum AssistantChunkKind
{
    /// <summary>一个内容 block 的开始。</summary>
    BlockStart,

    /// <summary>一个内容 block 的结束。</summary>
    BlockEnd,

    /// <summary>正文文本增量。</summary>
    TextDelta,

    /// <summary>推理文本增量。</summary>
    ReasoningDelta,

    /// <summary>工具调用增量；同一 block 的增量按序拼接得到完整参数 JSON。</summary>
    ToolCallDelta,

    /// <summary>usage 采样；最终 assistant/message 的 usage 才是统计 authority。</summary>
    Usage,

    /// <summary>流的结束原因。</summary>
    Finish,
}

/// <summary>
/// <see cref="AssistantChunkKind"/> vocabulary 的 typed 构造与校验入口。所有分片都是带
/// <c>type</c> 判别项的 JSON 对象，属性集合固定；provider 私有 wire 对象不得进入 SessionEvent。
/// </summary>
public static class AssistantChunks
{
    /// <summary>block-start/block-end 标注的 block 内容类型。</summary>
    public const string TextBlockKind = "text";

    /// <summary>block-start/block-end 标注的 block 内容类型。</summary>
    public const string ReasoningBlockKind = "reasoning";

    /// <summary>block-start/block-end 标注的 block 内容类型。</summary>
    public const string ToolCallBlockKind = "tool-call";

    /// <summary>构造一个 block 开始分片。</summary>
    /// <param name="index">block 在本 step 内的序号。</param>
    /// <param name="kind">block 内容类型。</param>
    public static JsonElement BlockStart(long index, string kind)
    {
        ValidateBlockKind(kind);
        ValidateBlockIndex(index);
        return JsonSerializer.SerializeToElement(new
        {
            type = "block-start",
            index,
            kind,
        });
    }

    /// <summary>构造一个 block 结束分片。</summary>
    /// <param name="index">block 在本 step 内的序号。</param>
    public static JsonElement BlockEnd(long index)
    {
        ValidateBlockIndex(index);
        return JsonSerializer.SerializeToElement(new
        {
            type = "block-end",
            index,
        });
    }

    /// <summary>构造一个正文文本增量分片。</summary>
    /// <param name="index">所属 block 序号。</param>
    /// <param name="text">增量文本，不能为空。</param>
    public static JsonElement TextDelta(long index, string text)
    {
        ValidateBlockIndex(index);
        ArgumentException.ThrowIfNullOrEmpty(text);
        return JsonSerializer.SerializeToElement(new
        {
            type = "text-delta",
            index,
            text,
        });
    }

    /// <summary>构造一个推理文本增量分片。</summary>
    /// <param name="index">所属 block 序号。</param>
    /// <param name="text">增量文本，不能为空。</param>
    public static JsonElement ReasoningDelta(long index, string text)
    {
        ValidateBlockIndex(index);
        ArgumentException.ThrowIfNullOrEmpty(text);
        return JsonSerializer.SerializeToElement(new
        {
            type = "reasoning-delta",
            index,
            text,
        });
    }

    /// <summary>构造一个工具调用增量分片。</summary>
    /// <param name="index">所属 block 序号。</param>
    /// <param name="callId">调用 id；同一 block 的首个增量必须携带。</param>
    /// <param name="name">工具名；未知时为 <c>null</c>。</param>
    /// <param name="argumentsDelta">参数 JSON 增量，不能为空。</param>
    public static JsonElement ToolCallDelta(long index, string callId, string? name, string argumentsDelta)
    {
        ValidateBlockIndex(index);
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrEmpty(argumentsDelta);
        return name is null
            ? JsonSerializer.SerializeToElement(new
            {
                type = "tool-call-delta",
                index,
                id = callId,
                argumentsDelta,
            })
            : JsonSerializer.SerializeToElement(new
            {
                type = "tool-call-delta",
                index,
                id = callId,
                name,
                argumentsDelta,
            });
    }

    /// <summary>构造一个 usage 采样分片。</summary>
    /// <param name="inputTokens">输入 token 数；未知为 <c>null</c>。</param>
    /// <param name="outputTokens">输出 token 数；未知为 <c>null</c>。</param>
    /// <param name="totalTokens">总 token 数；未知为 <c>null</c>。</param>
    /// <param name="cacheReadTokens">已报告的缓存读取 token；缺席不补零。</param>
    /// <param name="cacheWriteTokens">已报告的缓存写入 token；缺席不补零。</param>
    /// <param name="reasoningTokens">输出中的推理 token；缺席不补零。</param>
    /// <param name="uncachedInputTokens">Provider 按协议已归一的 disjoint input；未知时不得从缺席 cache 推断。</param>
    public static JsonElement Usage(long? inputTokens, long? outputTokens, long? totalTokens,
        long? cacheReadTokens = null, long? cacheWriteTokens = null, long? reasoningTokens = null,
        long? uncachedInputTokens = null)
    {
        var values = new Dictionary<string, object?>
        {
            ["type"] = "usage",
            ["inputTokens"] = inputTokens,
            ["outputTokens"] = outputTokens,
            ["totalTokens"] = totalTokens,
        };
        if (cacheReadTokens is { } read) values["cacheReadTokens"] = read;
        if (cacheWriteTokens is { } write) values["cacheWriteTokens"] = write;
        if (reasoningTokens is { } reasoning) values["reasoningTokens"] = reasoning;
        if (uncachedInputTokens is { } uncached) values["uncachedInputTokens"] = uncached;
        return JsonSerializer.SerializeToElement(values);
    }

    /// <summary>构造一个 finish 分片。</summary>
    /// <param name="reason">流的结束原因，不能为空。</param>
    public static JsonElement Finish(string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        return JsonSerializer.SerializeToElement(new
        {
            type = "finish",
            reason,
        });
    }

    /// <summary>校验一个分片 JSON 是否属于 typed vocabulary，并返回其判别类型。</summary>
    /// <param name="chunk">待校验的分片 JSON。</param>
    /// <returns>分片的判别类型。</returns>
    /// <exception cref="ArgumentException">分片不属于 typed vocabulary。</exception>
    public static AssistantChunkKind Validate(JsonElement chunk)
    {
        if (chunk.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException(
                $"An assistant chunk must be a JSON object, got {chunk.ValueKind}.",
                nameof(chunk));
        }

        if (!chunk.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || type.GetString() is not { } typeName)
        {
            throw new ArgumentException("An assistant chunk requires a string \"type\".", nameof(chunk));
        }

        switch (typeName)
        {
            case "block-start":
                RequireExactProperties(chunk, ["type", "index", "kind"]);
                ValidateBlockIndex(RequireSafeInteger(chunk, "index"));
                ValidateBlockKind(RequireString(chunk, "kind"));
                return AssistantChunkKind.BlockStart;
            case "block-end":
                RequireExactProperties(chunk, ["type", "index"]);
                ValidateBlockIndex(RequireSafeInteger(chunk, "index"));
                return AssistantChunkKind.BlockEnd;
            case "text-delta":
            case "reasoning-delta":
                RequireExactProperties(chunk, ["type", "index", "text"]);
                ValidateBlockIndex(RequireSafeInteger(chunk, "index"));
                if (RequireString(chunk, "text").Length == 0)
                {
                    throw new ArgumentException(
                        $"A {typeName} chunk requires non-empty text.",
                        nameof(chunk));
                }

                return typeName == "text-delta"
                    ? AssistantChunkKind.TextDelta
                    : AssistantChunkKind.ReasoningDelta;
            case "tool-call-delta":
                {
                    var withName = HasProperty(chunk, "name");
                    RequireExactProperties(
                        chunk,
                        withName
                            ? ["type", "index", "id", "name", "argumentsDelta"]
                            : ["type", "index", "id", "argumentsDelta"]);
                    ValidateBlockIndex(RequireSafeInteger(chunk, "index"));
                    if (withName)
                    {
                        // name 是可选字段但在时必须为字符串——只查存在会让
                        // 42/对象等非字符串 name 过审，直到回放才以 InvalidOperationException 爆。
                        _ = RequireString(chunk, "name");
                    }

                    if (RequireString(chunk, "id").Length == 0
                        || RequireString(chunk, "argumentsDelta").Length == 0)
                    {
                        throw new ArgumentException(
                            "A tool-call-delta chunk requires non-empty id and argumentsDelta.",
                            nameof(chunk));
                    }

                    return AssistantChunkKind.ToolCallDelta;
                }
            case "usage":
                var counters = new[] { "inputTokens", "outputTokens", "totalTokens" }
                    .Concat(new[] { "cacheReadTokens", "cacheWriteTokens", "reasoningTokens", "uncachedInputTokens" }
                        .Where(property => chunk.TryGetProperty(property, out _))).ToArray();
                RequireExactProperties(chunk, ["type", .. counters]);
                foreach (var property in counters)
                {
                    if (!chunk.TryGetProperty(property, out var value))
                    {
                        throw new ArgumentException(
                            $"A usage chunk requires \"{property}\".",
                            nameof(chunk));
                    }

                    if (value.ValueKind is not (JsonValueKind.Number or JsonValueKind.Null))
                    {
                        throw new ArgumentException(
                            $"A usage chunk \"{property}\" must be a number or null.",
                            nameof(chunk));
                    }

                    if (value.ValueKind == JsonValueKind.Number && !IsValidSafeInteger(value))
                    {
                        throw new ArgumentException(
                            $"A usage chunk \"{property}\" must be a safe integer.",
                            nameof(chunk));
                    }
                }

                return AssistantChunkKind.Usage;
            case "finish":
                RequireExactProperties(chunk, ["type", "reason"]);
                if (RequireString(chunk, "reason").Length == 0)
                {
                    throw new ArgumentException(
                        "A finish chunk requires a non-empty reason.",
                        nameof(chunk));
                }

                return AssistantChunkKind.Finish;
            default:
                throw new ArgumentException(
                    $"Unknown assistant chunk type \"{typeName}\".",
                    nameof(chunk));
        }
    }

    private static void ValidateBlockKind(string kind)
    {
        if (kind is not (TextBlockKind or ReasoningBlockKind or ToolCallBlockKind))
        {
            throw new ArgumentException(
                $"Unknown assistant chunk block kind \"{kind}\".",
                nameof(kind));
        }
    }

    private static void ValidateBlockIndex(long index)
    {
        if (index < 0 || index > 9_007_199_254_740_991L)
        {
            throw new ArgumentException(
                $"An assistant chunk block index must be a non-negative safe integer, got {index}.",
                nameof(index));
        }
    }

    private static void RequireExactProperties(JsonElement chunk, string[] expected)
    {
        var seen = 0;
        foreach (var property in chunk.EnumerateObject())
        {
            var found = false;
            foreach (var name in expected)
            {
                if (property.NameEquals(name))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                throw new ArgumentException(
                    $"Unknown assistant chunk property \"{property.Name}\".",
                    nameof(chunk));
            }

            seen++;
        }

        if (seen != expected.Length)
        {
            throw new ArgumentException(
                $"An assistant chunk requires exactly the properties [{string.Join(", ", expected)}].",
                nameof(chunk));
        }
    }

    private static bool HasProperty(JsonElement chunk, string name)
        => chunk.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    private static long RequireSafeInteger(JsonElement chunk, string name)
    {
        if (!chunk.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !IsValidSafeInteger(value))
        {
            throw new ArgumentException(
                $"An assistant chunk \"{name}\" must be a safe integer.",
                nameof(chunk));
        }

        return value.GetInt64();
    }

    private static string RequireString(JsonElement chunk, string name)
    {
        if (!chunk.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { } text)
        {
            throw new ArgumentException(
                $"An assistant chunk \"{name}\" must be a string.",
                nameof(chunk));
        }

        return text;
    }

    private static bool IsValidSafeInteger(JsonElement value)
        => value.TryGetInt64(out var parsed)
            && parsed is >= -9_007_199_254_740_991L and <= 9_007_199_254_740_991L;
}
