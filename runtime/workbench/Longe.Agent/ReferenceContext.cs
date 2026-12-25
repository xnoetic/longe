using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// #228, Host R-51..R-55. Bridges immutable Journal conversations with the zero-IO Longe.Agent.Core.References kernel.
// Persists ONLY ordered URI pointer lists and monotonic sensitivity watermark enum tags — never 600-char summaries.
internal sealed record ResolveReferenceInput(string Session, string Uri, bool Full = false);

internal static class ReferenceContext
{
    internal static string[] ExtractUris(string text, ReferenceRegistry? registry = null) =>
        ReferenceParser.ExtractReferencedUris(text, registry);

    internal static string[] PriorTurnUris(Conversation session)
    {
        var start = Math.Max(session.Origin?.RedactedThrough ?? 0,
            session.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var uris = new List<string>();
        foreach (var e in session.Events)
        {
            if (e.Seq <= start || e.Item.Kind != "accepted" || e.Item.ReferencedUris is not { Length: > 0 } refs)
                continue;
            foreach (var uri in refs)
            {
                if (seen.Add(uri)) uris.Add(uri);
            }
        }
        return [.. uris];
    }

    /// <summary>R-55. Single-writer logical slot lookup strictly scoped to <paramref name="session"/>.Id.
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
        return ReferenceSlotResolver.Resolve(targetSessionId, targetSlotId, projected);
    }

    /// <summary>R-53. Live card rendering + watermark gate evaluated for every turn and history replay.</summary>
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
            CallerIncognito: false,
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
            parsed =>
            {
                if (resolver is null) return null;
                var raw = resolver(parsed);
                if (raw is null) return null;
                // Always enforce the current model's EffectiveMaxSensitivity cap and live session watermark.
                var effectiveMax = raw.Value.Context.ModelMaxSensitivity < modelMaxSensitivity
                    ? raw.Value.Context.ModelMaxSensitivity
                    : modelMaxSensitivity;
                var ctx = raw.Value.Context with { ModelMaxSensitivity = effectiveMax };
                return (ctx, raw.Value.Target);
            },
            registry);
    }
}
