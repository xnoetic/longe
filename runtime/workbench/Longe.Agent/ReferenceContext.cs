using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// #228, Host R-56..R-60. Bridges immutable Journal conversations with the zero-IO Longe.Agent.Core.References kernel.
// Persists ONLY ordered URI pointer lists and monotonic sensitivity watermark enum tags — never 600-char summaries.
internal sealed record ResolveReferenceInput(string Session, string Uri, bool Full = false, long? AcceptedSeq = null);

internal static class ReferenceContext
{
    internal static string[] ExtractUris(string text, ReferenceRegistry? registry = null) =>
        ReferenceParser.ExtractReferencedUris(text, registry);

    internal static string[] PriorTurnUris(Conversation session)
    {
        var start = Math.Max(session.Origin?.Through ?? 0,
            session.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var uris = new List<string>();
        foreach (var e in session.Events)
        {
            if (e.Seq <= start || e.Item.Kind != "accepted" || e.Item.ReferencedUris is not { Length: > 0 } refs)
                continue;
            foreach (var uri in refs)
            {
                if (!uri.StartsWith("longe://rearview/", StringComparison.Ordinal) && seen.Add(uri)) uris.Add(uri);
            }
        }
        return [.. uris];
    }

    /// <summary>R-60. Single-writer logical slot lookup strictly scoped to <paramref name="session"/>.Id.
    /// Never jumps across a Fork to another sessionId, and never mutates Entry.Seq.</summary>
    internal static JournalSlotEvent? ResolveSlot(Conversation session, string targetSessionId, long targetSlotId)
    {
        if (!string.Equals(session.Id, targetSessionId, StringComparison.Ordinal) || targetSlotId <= 0)
            return null;
        var compacted = false;
        var events = new List<(long Seq, string Kind, bool IsCompacted)>(session.Events.Count);
        foreach (var e in session.Events)
        {
            if (e.Item.Kind == "summary") compacted = true;
            events.Add((e.Seq, e.Item.Kind, compacted));
        }
        var projected = ReferenceSlotResolver.ProjectSession(session.Id, events);
        var slot = ReferenceSlotResolver.Resolve(targetSessionId, targetSlotId, projected);
        var cutoff = Math.Max(session.Origin?.Through ?? 0, session.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);
        return slot != null && slot.Seq > cutoff ? slot : null;
    }

    /// <summary>R-58. Live card rendering + watermark gate evaluated for every turn and history replay.</summary>
    internal static RenderedReferencesBlock BuildForTurn(
        Conversation session,
        string[] currentTurnUris,
        SensitivityLevel modelMaxSensitivity,
        Func<ParsedReference, (ReferenceAccessContext Context, ReferenceTargetObject Target)?>? resolver,
        ReferenceRegistry? registry = null)
    {
        var priorUris = PriorTurnUris(session);
        var baseCtx = new ReferenceAccessContext(
            CallerProject: session.Workspace,
            CallerSession: session.Id,
            CallerIncognito: session.Incognito,
            ModelMaxSensitivity: modelMaxSensitivity,
            SessionWatermark: session.ReferenceWatermark,
            HasResourceGrant: false,
            Wiring: WiringAuthState.Unconfirmed,
            ProviderRun: ProviderRunState.Running,
            IsPageOnlyProvider: true);

        return ReferencePolicy.BuildReferencedObjectsBlock(
            baseCtx,
            currentTurnUris,
            priorUris,
            parsed => resolver?.Invoke(parsed),
            registry);
    }
}
