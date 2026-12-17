using Microsoft.Extensions.AI;

namespace Longe.Core;

/// <summary>Pure replay projections over immutable session event logs.</summary>
public static class SessionProjections
{
    /// <summary>Replays surface operations into the current ordered surface nodes.</summary>
    /// <param name="events">A complete contiguous log or prefix.</param>
    /// <param name="catalog">The build-wide event catalog.</param>
    /// <returns>The ordered surface nodes plus every projection-overridden message.</returns>
    public static SurfaceFoldResult FoldSurface(
        IReadOnlyList<SessionEvent> events,
        SessionEventCatalog? catalog = null)
    {
        var eventCatalog = catalog ?? new SessionEventCatalog();
        return eventCatalog.FoldSurface(events);
    }

    /// <summary>Replays the ordered model-visible surface into fresh messages.</summary>
    /// <param name="events">A complete contiguous log or prefix.</param>
    /// <param name="catalog">The build-wide event catalog.</param>
    /// <returns>Fresh messages in model request order.</returns>
    public static IReadOnlyList<ChatMessage> DeriveMessages(
        IReadOnlyList<SessionEvent> events,
        SessionEventCatalog? catalog = null)
    {
        var eventCatalog = catalog ?? new SessionEventCatalog();
        var fold = eventCatalog.FoldSurface(events);
        var messages = new List<ChatMessage>();
        foreach (var sessionEvent in fold.Nodes)
        {
            if (eventCatalog.ProjectMessage(sessionEvent, fold.ProjectedMessages) is { } message)
            {
                messages.Add(message);
            }
        }

        return messages;
    }

    /// <summary>
    /// Derives one node's effective message: an override produced by a projection
    /// event in the same fold wins over the node's durable payload（上游
    /// <c>session.deriveEventMessage</c> 等价）。
    /// </summary>
    /// <param name="node">The current surface node to interpret.</param>
    /// <param name="projectedMessages">Projection overrides from the same fold, when any.</param>
    /// <param name="catalog">The build-wide event catalog.</param>
    /// <returns>The effective message, or <see langword="null"/> for nodes without a message shape.</returns>
    public static ChatMessage? DeriveEventMessage(
        SessionEvent node,
        IReadOnlyDictionary<SessionSeq, ChatMessage>? projectedMessages,
        SessionEventCatalog? catalog = null)
    {
        var eventCatalog = catalog ?? new SessionEventCatalog();
        return eventCatalog.ProjectMessage(node, projectedMessages);
    }
}
