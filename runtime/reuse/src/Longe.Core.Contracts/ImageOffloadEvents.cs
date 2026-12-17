using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>
/// <c>image/offload</c> 事件的 durable payload（dsh <c>compaction-image-offload</c>
/// 同形）：一次把一个或多个当前 surface 节点上的图片 occurrence 标记为已卸载。
/// 事件自身不进入 surface；其解释完全交给注册的
/// <see cref="SessionMessageProjection"/>。
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ImageOffloadData
{
    /// <summary>Creates one offload payload.</summary>
    /// <param name="targets">At least one node-scoped offload target.</param>
    [JsonConstructor]
    public ImageOffloadData(IReadOnlyList<ImageOffloadTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            throw new ArgumentException("image/offload requires at least one target.", nameof(targets));
        }

        var seen = new HashSet<SessionSeq>();
        foreach (var target in targets)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (!seen.Add(target.Seq))
            {
                throw new ArgumentException(
                    $"image/offload targets seq {target.Seq.Value} twice.",
                    nameof(targets));
            }
        }

        Targets = targets.ToArray();
    }

    /// <summary>Gets the node-scoped offload targets in declared order.</summary>
    public IReadOnlyList<ImageOffloadTarget> Targets { get; }
}

/// <summary>One <c>image/offload</c> target: the image occurrence indexes unloaded on one node.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ImageOffloadTarget
{
    /// <summary>Creates one target.</summary>
    /// <param name="seq">The surface node being repaired.</param>
    /// <param name="imageIndexes">
    /// Occurrence indexes into the node's flat <see cref="SessionImageReferences"/>
    /// order（含已卸载 occurrence 的全量编号）；必须非空、非负且严格递增。
    /// </param>
    [JsonConstructor]
    public ImageOffloadTarget(SessionSeq seq, IReadOnlyList<int> imageIndexes)
    {
        ArgumentNullException.ThrowIfNull(imageIndexes);
        if (imageIndexes.Count == 0)
        {
            throw new ArgumentException(
                "image/offload requires at least one image index per target.",
                nameof(imageIndexes));
        }

        var previous = -1;
        foreach (var index in imageIndexes)
        {
            if (index < 0 || index <= previous)
            {
                throw new ArgumentException(
                    "image/offload imageIndexes must be non-negative and strictly increasing.",
                    nameof(imageIndexes));
            }

            previous = index;
        }

        Seq = seq;
        ImageIndexes = imageIndexes.ToArray();
    }

    /// <summary>Gets the surface node this target repairs.</summary>
    public SessionSeq Seq { get; }

    /// <summary>Gets the offloaded occurrence indexes in the node's flat image order.</summary>
    public IReadOnlyList<int> ImageIndexes { get; }
}

/// <summary>
/// <c>image/offload</c> 投影的标记通道：投影把已卸载的 occurrence 序号挂到派生
/// <see cref="ChatMessage"/> 的 <see cref="ChatMessage.AdditionalProperties"/> 上。
/// 该键是纯投影状态，durable 校验器一律拒绝它进入日志；wire serializer 不回显
/// AdditionalProperties，标记天然不外泄。
/// </summary>
public static class SessionImageOffloadMarks
{
    /// <summary>The AdditionalProperties key carrying offloaded image occurrence indexes.</summary>
    public const string MarkerKey = "longe.image-offload/v1";

    /// <summary>
    /// Reads the sorted offloaded occurrence indexes carried by a projected message.
    /// </summary>
    /// <param name="message">The derived message to inspect.</param>
    /// <returns>The offloaded occurrence indexes, or an empty list when unmarked.</returns>
    public static IReadOnlyList<int> Read(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.AdditionalProperties?.TryGetValue(MarkerKey, out var value) != true)
        {
            return [];
        }

        return value is int[] marks
            ? marks
            : throw new InvalidDataException(
                $"The '{MarkerKey}' message marker must carry an integer array.");
    }

    /// <summary>
    /// Returns a detached copy of <paramref name="message"/> marked with the union of
    /// its existing marks and <paramref name="offloadedIndexes"/>.
    /// </summary>
    /// <param name="message">The base or previously overridden message.</param>
    /// <param name="offloadedIndexes">Occurrence indexes this projection newly unloads; must not intersect existing marks.</param>
    /// <returns>A fresh marked copy; the input message is never mutated.</returns>
    public static ChatMessage Mark(ChatMessage message, IReadOnlyList<int> offloadedIndexes)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(offloadedIndexes);
        var existing = Read(message);
        var merged = new SortedSet<int>(existing);
        foreach (var index in offloadedIndexes)
        {
            if (!merged.Add(index))
            {
                throw new InvalidDataException(
                    $"Image occurrence {index} is already marked offloaded on this message.");
            }
        }

        var clone = message.Clone();
        var properties = new AdditionalPropertiesDictionary();
        if (clone.AdditionalProperties is not null)
        {
            foreach (var pair in clone.AdditionalProperties)
            {
                properties[pair.Key] = pair.Value;
            }
        }

        properties[MarkerKey] = merged.ToArray();
        clone.AdditionalProperties = properties;
        return clone;
    }

    /// <summary>
    /// Returns a detached copy of <paramref name="message"/> without the offload
    /// marker; unmarked messages are returned as plain clones.
    /// </summary>
    /// <param name="message">The projected or durable message to clean.</param>
    public static ChatMessage Strip(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var clone = message.Clone();
        if (clone.AdditionalProperties?.ContainsKey(MarkerKey) != true)
        {
            return clone;
        }

        var properties = new AdditionalPropertiesDictionary();
        foreach (var pair in clone.AdditionalProperties)
        {
            if (pair.Key != MarkerKey)
            {
                properties[pair.Key] = pair.Value;
            }
        }

        clone.AdditionalProperties = properties.Count == 0 ? null : properties;
        return clone;
    }
}
