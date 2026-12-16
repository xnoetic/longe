using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>Describes the name and JSON payload type of a session event.</summary>
public abstract class SessionEventType
{
    private protected SessionEventType(
        string name,
        Type dataType,
        bool isSurfaceEligible,
        bool requiredOnRead,
        bool requiresMessageProjection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // 可选事件（requiredOnRead: false）以 ignorable envelope 写入，旧读者遇到
        // 未知类型时可跳过；会改写 model-visible surface 的事件绝不能可跳过，
        // 否则旧读者会静默折叠出不一致的 surface。
        if (!requiredOnRead && isSurfaceEligible)
        {
            throw new ArgumentException(
                $"Optional session event '{name}' cannot contribute to the model-visible surface.",
                nameof(name));
        }

        // 消息投影事件在 fold 时改写既有节点的派生消息而不是追加节点：它不能
        // 自身成为 surface 节点，也不能可跳过——否则旧读者会静默复活已被卸载的
        // 图片，或把同一节点同时当节点与投影折叠。
        if (requiresMessageProjection && isSurfaceEligible)
        {
            throw new ArgumentException(
                $"Session event '{name}' cannot be both a surface node and a message projection.",
                nameof(name));
        }

        if (requiresMessageProjection && !requiredOnRead)
        {
            throw new ArgumentException(
                $"Session event '{name}' requires a message projection and cannot be optional on read.",
                nameof(name));
        }

        Name = name;
        DataType = dataType;
        IsSurfaceEligible = isSurfaceEligible;
        RequiredOnRead = requiredOnRead;
        RequiresMessageProjection = requiresMessageProjection;
    }

    /// <summary>Gets the stable event name written to the log.</summary>
    public string Name { get; }

    /// <summary>Gets the CLR payload type.</summary>
    public Type DataType { get; }

    /// <summary>Gets whether this event contributes a model-visible message.</summary>
    public bool IsSurfaceEligible { get; }

    /// <summary>
    /// Gets whether a reader that does not know this type must reject the log.
    /// 新事件类型默认 required-on-read；只有显式声明 <c>requiredOnRead: false</c>
    /// 的类型才以 ignorable envelope 写入，允许旧读者跳过。append 时 envelope 的
    /// ignorable 一律由本声明派生：<see cref="SessionEventMetadata.Ignorable"/>
    /// 只能确认、不能反言。
    /// </summary>
    public bool RequiredOnRead { get; }

    /// <summary>
    /// Gets whether replaying this event requires a registered
    /// <see cref="SessionMessageProjection"/>（dsh <c>MESSAGE_PROJECTION_EVENT_TYPES</c>
    /// 等价）：事件不成为 surface 节点，而是改写一个或多个当前节点的有效消息。
    /// 未注册投影的 fold 一律失败关闭。
    /// </summary>
    public bool RequiresMessageProjection { get; }

    /// <summary>
    /// Determines whether this event descriptor is structurally equivalent to <paramref name="other"/>.
    /// Descriptors are equivalent when they share the same Name, DataType FullName,
    /// and invariant flags (RequiredOnRead, IsSurfaceEligible, RequiresMessageProjection).
    /// </summary>
    /// <param name="other">The other descriptor to compare.</param>
    /// <returns><c>true</c> if equivalent; otherwise, <c>false</c>.</returns>
    public bool IsEquivalent(SessionEventType? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(Name, other.Name, StringComparison.Ordinal)
            && string.Equals(DataType.FullName, other.DataType.FullName, StringComparison.Ordinal)
            && RequiredOnRead == other.RequiredOnRead
            && IsSurfaceEligible == other.IsSurfaceEligible
            && RequiresMessageProjection == other.RequiresMessageProjection;
    }

    internal abstract JsonElement SnapshotObject(object? data);

    internal abstract void ValidateElement(JsonElement data);

    internal abstract ChatMessage? ProjectMessage(JsonElement data);

    internal abstract bool AllowsReplacement(JsonElement original, JsonElement replacement);
}

/// <summary>Describes one strongly typed session event payload.</summary>
/// <typeparam name="T">The payload type.</typeparam>
public sealed class SessionEventType<T> : SessionEventType
{
    private readonly Action<T>? _validate;
    private readonly Action<JsonElement>? _validateElement;
    private readonly Func<T, ChatMessage?>? _projectMessage;
    private readonly Func<T, T, bool>? _allowsReplacement;
    private readonly Utf16JsonCodec<T>? _utf16;

    /// <summary>Creates an event descriptor.</summary>
    /// <param name="name">The stable event name.</param>
    /// <param name="jsonTypeInfo">JSON metadata used for snapshots and replay.</param>
    /// <param name="validate">Optional payload invariant validation.</param>
    /// <param name="projectMessage">Pure projection for model-visible surface events.</param>
    /// <param name="allowsReplacement">Optional restriction for positional rewrites produced by this type.</param>
    /// <param name="validateElement">Optional raw-element canonical check run before typed decoding.</param>
    /// <param name="requiredOnRead">Whether unknown readers must reject the log; optional events are written ignorable.</param>
    /// <param name="requiresMessageProjection">Whether replay requires a registered <see cref="SessionMessageProjection"/>.</param>
    public SessionEventType(
        string name,
        JsonTypeInfo<T> jsonTypeInfo,
        Action<T>? validate = null,
        Func<T, ChatMessage?>? projectMessage = null,
        Func<T, T, bool>? allowsReplacement = null,
        Action<JsonElement>? validateElement = null,
        bool requiredOnRead = true,
        bool requiresMessageProjection = false)
        : base(name, typeof(T), projectMessage is not null, requiredOnRead, requiresMessageProjection)
    {
        JsonTypeInfo = jsonTypeInfo ?? throw new ArgumentNullException(nameof(jsonTypeInfo));
        _validate = validate;
        _validateElement = validateElement;
        _projectMessage = projectMessage;
        _allowsReplacement = allowsReplacement;
    }

    /// <summary>使用显式无损 codec 创建内建事件；普通 metadata 构造仍保留调用方的 exact 配置。</summary>
    /// <param name="requiredOnRead">Whether unknown readers must reject the log; optional events are written ignorable.</param>
    /// <param name="requiresMessageProjection">Whether replay requires a registered <see cref="SessionMessageProjection"/>.</param>
    public SessionEventType(
        string name,
        Utf16JsonCodec<T> codec,
        Action<T>? validate = null,
        Func<T, ChatMessage?>? projectMessage = null,
        Func<T, T, bool>? allowsReplacement = null,
        Action<JsonElement>? validateElement = null,
        bool requiredOnRead = true,
        bool requiresMessageProjection = false)
        : this(name, codec?.SourceTypeInfo ?? throw new ArgumentNullException(nameof(codec)),
            validate, projectMessage, allowsReplacement, validateElement, requiredOnRead, requiresMessageProjection)
        => _utf16 = codec;

    /// <summary>Gets the JSON metadata used for snapshots and replay.</summary>
    public JsonTypeInfo<T> JsonTypeInfo { get; }

    /// <summary>Reads a detached payload from stored JSON.</summary>
    /// <param name="data">The stored payload JSON.</param>
    /// <returns>A newly materialized payload.</returns>
    /// <remarks>raw-element canonical checks（若有）先于 typed decode 执行。</remarks>
    public T Read(JsonElement data)
    {
        _validateElement?.Invoke(data);
        var value = _utf16 is null ? data.Deserialize(JsonTypeInfo) : _utf16.Deserialize(data);
        if (value is null)
        {
            throw new JsonException($"Session event \"{Name}\" has a null payload.");
        }

        _validate?.Invoke(value);
        return value;
    }

    /// <summary>Takes an immutable JSON snapshot of a typed payload.</summary>
    /// <param name="data">The payload to snapshot.</param>
    /// <returns>A detached JSON value.</returns>
    public JsonElement Snapshot(T data)
    {
        _validate?.Invoke(data);
        var snapshot = _utf16 is null ? JsonSerializer.SerializeToElement(data, JsonTypeInfo) : _utf16.Serialize(data);
        SessionJsonValue.Validate(snapshot);
        ValidateElement(snapshot);
        return snapshot.Clone();
    }

    internal override JsonElement SnapshotObject(object? data)
    {
        if (data is not T typed)
        {
            throw new ArgumentException($"Session event \"{Name}\" requires payload {typeof(T).FullName}.", nameof(data));
        }

        return Snapshot(typed);
    }

    internal override void ValidateElement(JsonElement data)
    {
        _ = Read(data);
    }

    internal override ChatMessage? ProjectMessage(JsonElement data)
        => _projectMessage?.Invoke(Read(data));

    internal override bool AllowsReplacement(JsonElement original, JsonElement replacement)
        => _allowsReplacement?.Invoke(Read(original), Read(replacement)) ?? true;
}

internal static class SessionJsonValue
{
    internal const long MaxSafeInteger = 9_007_199_254_740_991;

    internal static bool IsSafeInteger(long value)
        => value >= -MaxSafeInteger && value <= MaxSafeInteger;

    internal static bool DeepEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind) return false;
        if (left.ValueKind == JsonValueKind.String)
            return string.Equals(Utf16JsonString.Read(left), Utf16JsonString.Read(right), StringComparison.Ordinal);
        if (left.ValueKind == JsonValueKind.Array)
            return left.GetArrayLength() == right.GetArrayLength()
                && left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => DeepEquals(pair.First, pair.Second));
        if (left.ValueKind == JsonValueKind.Object)
        {
            var remaining = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in right.EnumerateObject())
                if (!remaining.TryAdd(Utf16JsonString.ReadName(property), property.Value)) return false;
            foreach (var property in left.EnumerateObject())
                if (!remaining.Remove(Utf16JsonString.ReadName(property), out var value) || !DeepEquals(property.Value, value)) return false;
            return remaining.Count == 0;
        }
        // 保留 STJ 的精确数值等价语义，避免经 double 舍入。
        return JsonElement.DeepEquals(left, right);
    }

    internal static void Validate(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    var name = Utf16JsonString.ReadName(property);
                    if (!names.Add(name))
                    {
                        throw new JsonException($"JSON object contains duplicate property '{name}'.");
                    }

                    Validate(property.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Validate(item);
                }

                break;
            case JsonValueKind.Number:
                if (!element.TryGetDouble(out var number)
                    || !double.IsFinite(number)
                    || number == 0 && BitConverter.DoubleToInt64Bits(number) < 0)
                {
                    throw new JsonException("Session event numbers must be finite and cannot be negative zero.");
                }

                break;
            case JsonValueKind.String:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                break;
            default:
                throw new JsonException($"Unsupported session event JSON kind '{element.ValueKind}'.");
        }
    }
}
