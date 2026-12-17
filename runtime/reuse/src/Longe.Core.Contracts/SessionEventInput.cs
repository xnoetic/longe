using System.Text.Json;

namespace Longe.Core;

/// <summary>
/// 批量追加的一个成员（dsh #7933 <c>SessionEventInput</c>）：事件描述符、构造时已分离的
/// 载荷快照与可选 surface 元数据。只能经 <see cref="Of{T}"/> 创建。
/// </summary>
public sealed class SessionEventInput
{
    private SessionEventInput(SessionEventType type, JsonElement data, SessionEventMetadata? metadata)
    {
        Type = type;
        Data = data;
        Metadata = metadata;
    }

    /// <summary>Gets the registered event descriptor.</summary>
    public SessionEventType Type { get; }

    /// <summary>Gets the detached payload snapshot taken when the input was created.</summary>
    public JsonElement Data { get; }

    /// <summary>Gets the optional ignorable and surface metadata.</summary>
    public SessionEventMetadata? Metadata { get; }

    /// <summary>快照一个类型化载荷，作为批量追加的成员；载荷之后的修改不影响追加内容。</summary>
    /// <typeparam name="T">The event payload type.</typeparam>
    /// <param name="type">The registered event descriptor.</param>
    /// <param name="data">The payload to snapshot now.</param>
    /// <param name="metadata">Optional ignorable and surface metadata.</param>
    public static SessionEventInput Of<T>(SessionEventType<T> type, T data, SessionEventMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        return new SessionEventInput(type, type.Snapshot(data), metadata);
    }
}
