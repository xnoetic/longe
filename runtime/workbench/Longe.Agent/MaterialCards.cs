using System.Text;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// S-97 / R-5. Previews live in the workbench document. Only the stamp survives acceptance.
internal sealed record MaterialQuery(string Session, string Caller, string Pointer);
internal sealed record MaterialStatus(string Name, string Publisher, string Key, string Binding, bool Stopped);
internal sealed record OfferedSegment(string Caller, string Pointer, string Binding, string Text, string? Guide=null, string? Sensitivity=null);
internal sealed record SegmentStamp(string Caller, string Pointer, string Binding, string Digest, SensitivityLevel Level);
internal sealed record VerifiedSegment(string Session, SegmentStamp Stamp, TurnMaterialSource Source, string Text, string? Guide);

internal sealed class SegmentReceipt(string session, SegmentStamp stamp)
{
    private int consumed;
    internal bool Consume(string target, SegmentStamp request) =>
        session == target && stamp == request && Interlocked.Exchange(ref consumed, 1) == 0;

    internal static bool Deliver(bool clicked, bool live, bool verified, bool egress) =>
        clicked && live && verified && egress;
}

public sealed partial class AgentDesk
{
    private static string SegmentDigest(string text) => Wire.Hash(Encoding.UTF8.GetBytes(text));

    private static SensitivityLevel SegmentLevel(string? label) => label switch
    {
        "public" => SensitivityLevel.Public,
        "confidential" => SensitivityLevel.Confidential,
        _ => SensitivityLevel.Secret
    };

    private (ExternalResourceProvider Provider, ParsedReference Reference, string Binding) SegmentProvider(string caller, string pointer)
    {
        var registry = EffectiveReferenceRegistry;
        var reference = ReferenceParser.ParseUri(pointer, registry).Reference;
        if (reference is not { Kind:"dengxia", ItemId:not null, Span:{ } span } ||
            span.End <= span.Start || span.End - span.Start > 1500 ||
            !registry.TryGet(reference.Kind, out var spec) || spec?.MatchesProvider(caller) != true)
            throw new DeskError("BAD_INPUT");
        var p = LiveProviderFor(caller);
        if (p is not { SupportsRange:true } || (!p.Usable && p.StatusCode != "PROVIDER_STOPPED") ||
            binding.ExternalResources?.AskConsent(caller) is not { } serial)
            throw new DeskError("REVOKED");
        return (p, reference, $"{p.AppGeneration}:{p.ProviderDigest}:{serial}");
    }

    private MaterialStatus InspectCard(MaterialQuery query)
    {
        var (p, _, stamp) = SegmentProvider(query.Caller, query.Pointer);
        return new(p.AppName, p.Publisher, p.AppKey, stamp, !p.Usable);
    }

    private bool SegmentLive(SegmentStamp stamp)
    {
        try
        {
            var (p, _, current) = SegmentProvider(stamp.Caller, stamp.Pointer);
            return p.Usable && current == stamp.Binding;
        }
        catch (DeskError) { return false; }
    }

    private async Task<VerifiedSegment> FetchSegmentAsync(string session, SegmentStamp stamp, SegmentReceipt receipt, CancellationToken token)
    {
        var (p, reference, current) = SegmentProvider(stamp.Caller, stamp.Pointer);
        var span = reference.Span!;
        if (stamp.Binding != current || !p.Usable) throw new DeskError("REVOKED");
        if (!receipt.Consume(session, stamp)) throw new DeskError("REVOKED");
        var result = await binding.ExternalResources!.ReadItemAsync(p.AppKey, p.AppGeneration, reference.Id,
            reference.ItemId!, span.Start, span.End, () => SegmentLive(stamp), token).ConfigureAwait(false);
        if (!SegmentLive(stamp) || result.Container?.Id != reference.Id || result.Item?.Id != reference.ItemId ||
            result.Range != new ExternalResourceRange(span.Start, span.End) ||
            result.Item?.Body is not { } body || body.EnumerateRunes().Count() != span.End - span.Start)
            throw new DeskError("REVOKED");
        var source = new TurnMaterialSource(p.AppIdentity, reference.Id, result.Container.Name, stamp.Pointer, p.AppName);
        return new(session, stamp with { Level = SensitivityPolicy.Raise(stamp.Level, SegmentLevel(result.Sensitivity)) },
            source, body, null);
    }

    private async Task<ReferenceResolveResponse> ReplaySegmentAsync(ResolveReferenceInput req, CancellationToken token)
    {
        var missing = new ReferenceResolveResponse("missing", ReferencePolicy.MissingPlaceholder);
        try
        {
            SegmentStamp? stamp;
            long seq;
            lock (sync)
            {
                if (closed) return missing;
                var s = log.Read(req.Session);
                seq = s.Seq;
                var cutoff = Math.Max(s.Origin?.Through ?? 0, s.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);
                stamp = s.Events.Where(e => e.Seq == req.AcceptedSeq && e.Seq > cutoff && e.Item.Kind == "accepted")
                    .SelectMany(e => e.Item.Segments ?? []).LastOrDefault(x => x.Pointer == req.Uri);
                if (stamp == null || s.Archived || s.ReadOnly) return missing;
                if (stamp.Level > ReferenceLimit(Resolve(s))) return missing;
            }
            var receipt = new SegmentReceipt(req.Session, stamp);
            var live = await FetchSegmentAsync(req.Session, stamp, receipt, token).ConfigureAwait(false);
            lock (sync)
            {
                if (closed || log.Read(req.Session).Seq != seq || !SegmentLive(stamp) ||
                    live.Stamp.Level > stamp.Level || SegmentDigest(live.Text) != stamp.Digest) return missing;
                return new("card", "OK", "dengxia", live.Source.BookTitle);
            }
        }
        catch (DeskError) { return missing; }
    }

    private async Task<VerifiedSegment[]> PrepareSegmentsAsync(Submission req, CancellationToken token)
    {
        var cards = req.Cards!;
        if (cards.Length > 5) throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            var s = log.Read(req.Session);
            if (s.Requests.ContainsKey(req.Request)) return [];
            if (closed || s.ReadOnly || s.Archived || s.Seq != req.Expected || s.DraftVersion != req.DraftVersion ||
                s.Draft != req.Text || !Wire.ValidId(req.Request)) throw new DeskError("STALE");
        }
        var verified = new List<VerifiedSegment>();
        foreach (var card in cards)
        {
            if (card == null || string.IsNullOrWhiteSpace(card.Text) || card.Text.EnumerateRunes().Count() > 1500 ||
                card.Guide?.EnumerateRunes().Count() > 500) throw new DeskError("BAD_INPUT");
            var stamp = new SegmentStamp(card.Caller, card.Pointer, card.Binding, SegmentDigest(card.Text), SegmentLevel(card.Sensitivity));
            var receipt = new SegmentReceipt(req.Session, stamp);
            var live = await FetchSegmentAsync(req.Session, stamp, receipt, token).ConfigureAwait(false);
            if (live.Text != card.Text) throw new DeskError("MATERIAL_CHANGED", $"{verified.Count}:{live.Text}");
            verified.Add(live with { Guide = card.Guide });
        }
        return [..verified];
    }
}
