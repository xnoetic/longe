using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// M6 #229, D-92 §4, D-105, M15 #334 (R-56, R-87). Bridges #228's unified longe:// pointer kernel
// with #136's single-resource grants via the extension pointer kind registry (never hardcoding a single kind).
// Supports registered resource-grant kinds (e.g. note, dengxia), enforces publisher-fingerprint ownership binding
// before any bridge call, slices Unicode code-point spans when declared, never launches a closed pure-page provider,
// never persists card summaries in Journal, and collapses unauthorized/spoofed/revoked/stale/uninstalled refs to (MISSING).
internal sealed record NoteReferencesInput(string Session);

public sealed partial class AgentDesk
{
    // One immutable handoff per submission, never shared by session. No full text survives preload.
    private sealed record NoteProjection(string GrantId,
        IReadOnlyDictionary<string, (ReferenceAccessContext Context, ReferenceTargetObject Target)?> Cards, VerifiedSegment[]? Segments=null);

    // R-7. The read-only resource interface carries no trusted classification label.
    private const SensitivityLevel ResourcePointerSensitivity = SensitivityLevel.Secret;

    private ReferenceRegistry EffectiveReferenceRegistry =>
        binding.ReferenceRegistryProvider?.Invoke() ?? binding.ReferenceRegistry ?? ReferenceRegistry.Standard;

    private bool TryGetResourceGrantKind(string kind, out ReferenceKindSpec? spec)
    {
        if (EffectiveReferenceRegistry.TryGet(kind, out spec) && spec is { UsesResourceGrant: true })
            return true;
        spec = null;
        return false;
    }

    // Active single-resource grant usable for @note: listing & registered resource-grant pointer live resolution.
    private (LiveResourceGrant? Grant, ExternalResourceProvider? Provider) ActiveResourcePointerGrant(Conversation s)
    {
        if (s.Archived || s.ReadOnly || s.Incognito) return (null, null);
        var grant = LatestResourceGrant(s);
        if (grant == null || grant.Revoked || grant.Ledger.State != GrantState.Approved || Now >= grant.Meta.Until)
            return (null, null);
        if (grant.Meta.Executor != "longe" || s.Executor != "longe")
            return (null, null);
        var provider = LiveProviderFor(grant.Meta.AppIdentity, grant.Meta.AppKey);
        if (provider == null || !grant.Matches(provider) || (!provider.Usable && provider.StatusCode != "PROVIDER_STOPPED"))
            return (null, null);
        return (grant, provider);
    }

    private bool IsResourcePointerGrantStillAllowed(string sessionId, string grantId, string containerId, string appIdentity, long appGeneration)
    {
        LiveResourceGrant? g;
        lock (resourceSync)
        {
            if (closed || !resourceGrants.TryGetValue(sessionId, out var list)) return false;
            g = list.LastOrDefault(x => x.Meta.GrantId == grantId);
            if (g == null || g.Revoked || g.Ledger.State != GrantState.Approved || Now >= g.Meta.Until) return false;
            if (g.Meta.ResourceId != containerId || g.Meta.AppIdentity != appIdentity || g.Meta.AppGeneration != appGeneration)
                return false;
        }
        var p = LiveProviderFor(appIdentity, g.Meta.AppKey);
        return g.Matches(p) && p?.Usable == true;
    }

    private static string ClipCardSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var single = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var runes = single.EnumerateRunes().Take(ReferencePolicy.MaxCardChars - 80).ToArray();
        return string.Concat(runes.Select(r => r.ToString()));
    }

    private static string ProviderStoppedHint(ReferenceKindSpec spec, ExternalResourceProvider provider)
    {
        var label = spec.Kind == "note" ? "拾页" :
            string.IsNullOrWhiteSpace(provider.AppName) ? spec.Label : provider.AppName;
        return provider.HasWorker
            ? $"{label}后台程序暂不可用，请到应用管理检查或重试。请勿猜测内容。"
            : $"{label}未打开，请点击「打开」后再读取。请勿猜测内容。";
    }

    /// <summary>Untrusted workbench @note: picker (S-7, S-8, R-8).
    /// Lists ONLY items inside the single authorized book A; never enumerates containers or leaks book B.</summary>
    public async Task<object> NoteReferencesAsync(JsonElement input, CancellationToken token)
    {
        var response = await ListNoteReferencesAsync(input.Input<NoteReferencesInput>(), token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(response, AgentJsonContext.Strict.NoteList);
    }

    private async Task<NoteList> ListNoteReferencesAsync(NoteReferencesInput req, CancellationToken token)
    {
        LiveResourceGrant? grant;
        ExternalResourceProvider? provider;
        IExternalResourceBridge? bridge;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(req.Session);
            bridge = binding.ExternalResources;
            (grant, provider) = ActiveResourcePointerGrant(s);
        }
        if (bridge == null || grant == null || provider == null)
            return new NoteList("missing",null,null,null,null,[]);
        var bookId = grant.Meta.ResourceId;
        if (!provider.Usable)
            return provider.StatusCode == "PROVIDER_STOPPED"
                ? new NoteList("PROVIDER_STOPPED",provider.AppKey,provider.AppName,bookId,grant.Meta.ResourceLabel,[],provider.HasWorker)
                : new NoteList("missing",null,null,null,null,[]);

        var grantId = grant.Meta.GrantId;
        var appIdentity = grant.Meta.AppIdentity;
        var appGen = grant.Meta.AppGeneration;
        Func<bool> stillAllowed = () => IsResourcePointerGrantStillAllowed(req.Session, grantId, bookId, appIdentity, appGen);
        ExternalResourceListResult listed;
        try
        {
            listed = await bridge.ListItemsAsync(provider.AppKey, appGen, bookId, stillAllowed, token)
                .ConfigureAwait(false);
        }
        catch (DeskError err) when (err.Code == "PROVIDER_STOPPED")
        {
            lock (sync)
            {
                var (current, live) = ActiveResourcePointerGrant(log.Read(req.Session));
                if (current?.Meta.GrantId != grantId || live?.StatusCode != "PROVIDER_STOPPED")
                    return new NoteList("missing",null,null,null,null,[]);
            }
            return new NoteList("PROVIDER_STOPPED",provider.AppKey,provider.AppName,bookId,grant.Meta.ResourceLabel,[],provider.HasWorker);
        }
        catch (DeskError)
        {
            return new NoteList("missing",null,null,null,null,[]);
        }
        token.ThrowIfCancellationRequested();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!stillAllowed() || listed.Container?.Id != bookId || listed.Items == null ||
            listed.Items.Any(item => item == null || !ResourceGrantTools.ValidResourceId(item.Id) || !seen.Add(item.Id)))
            return new NoteList("missing",null,null,null,null,[]);

        // R-87. The kind follows the provider that answered: an owned kind when its publisher matches, otherwise a note.
        var kind = EffectiveReferenceRegistry.All.FirstOrDefault(spec =>
            spec.UsesResourceGrant && spec.Owner != null && spec.MatchesProvider(provider.AppIdentity))?.Kind ?? "note";
        return new NoteList("ok",provider.AppKey,provider.AppName,listed.Container.Id,listed.Container.Name,
            listed.Items.Select(item=>new NoteSummary(item.Id,item.Title,ResourceGrantTools.BuildPointer(kind,listed.Container.Id,item.Id))).ToArray());
    }

    private async Task<(ReferenceAccessContext Context, ReferenceTargetObject Target)?> ResolveOneResourcePointerAsync(
        Conversation s,
        ReferenceKindSpec spec,
        ParsedReference reference,
        SensitivityLevel modelMaxSens,
        CancellationToken token)
    {
        var missingCtx = new ReferenceAccessContext(
            s.Workspace, s.Id, s.Incognito, modelMaxSens, s.ReferenceWatermark,
            HasResourceGrant: false, Wiring: WiringAuthState.Revoked,
            ProviderRun: ProviderRunState.Running, IsPageOnlyProvider: true);
        var missingTarget = new ReferenceTargetObject(false, reference.Kind, s.Workspace, s.Id, false, SensitivityLevel.Public);

        if (!spec.UsesResourceGrant || !reference.IsItemAddress || string.IsNullOrEmpty(reference.ItemId) ||
            !SensitivityPolicy.AllowsEgress(ResourcePointerSensitivity, modelMaxSens))
            return (missingCtx, missingTarget);

        IExternalResourceBridge? bridge;
        LiveResourceGrant? grant;
        ExternalResourceProvider? provider;
        lock (sync)
        {
            bridge = binding.ExternalResources;
            (grant, provider) = ActiveResourcePointerGrant(s);
        }
        // R-59 / R-87. Strictly reject unauthorized containerId, revoked grant, stale gen, missing wiring,
        // or mismatched packageId+publisherFingerprint BEFORE existence or provider-stopped checks.
        if (bridge == null || grant == null || provider == null ||
            grant.Meta.ResourceId != reference.Id ||
            !spec.MatchesProvider(provider.AppIdentity))
            return (missingCtx, missingTarget);

        var activeCtx = new ReferenceAccessContext(
            s.Workspace, s.Id, s.Incognito, modelMaxSens, s.ReferenceWatermark,
            HasResourceGrant: true, Wiring: WiringAuthState.Active,
            ProviderRun: provider.Usable
                ? ProviderRunState.Running
                : (provider.HasWorker ? ProviderRunState.WorkerDown : ProviderRunState.PageClosed),
            IsPageOnlyProvider: !provider.HasWorker);

        if (!provider.Usable)
        {
            var stoppedTarget = new ReferenceTargetObject(
                Exists: true, Kind: reference.Kind, TargetProject: s.Workspace, TargetSession: s.Id,
                TargetIncognito: false, Sensitivity: ResourcePointerSensitivity,
                Title: grant.Meta.ResourceLabel, Summary: "");
            return (activeCtx, stoppedTarget);
        }

        var grantId = grant.Meta.GrantId;
        var containerId = grant.Meta.ResourceId;
        var appIdentity = grant.Meta.AppIdentity;
        var appGen = grant.Meta.AppGeneration;
        Func<bool> stillAllowed = () => IsResourcePointerGrantStillAllowed(s.Id, grantId, containerId, appIdentity, appGen);
        ExternalResourceItemResult fetched;
        try
        {
            // #336. A provider that reads by range is asked for just that range; any other is asked for the item and cut here.
            fetched = reference.Span is { } want && provider.SupportsRange
                ? await bridge.ReadItemAsync(provider.AppKey, appGen, containerId, reference.ItemId, want.Start, want.End, stillAllowed, token)
                    .ConfigureAwait(false)
                : await bridge.ReadItemAsync(provider.AppKey, appGen, containerId, reference.ItemId, stillAllowed, token)
                    .ConfigureAwait(false);
        }
        catch (DeskError err) when (err.Code == "PROVIDER_STOPPED")
        {
            lock (sync)
            {
                var (current, live) = ActiveResourcePointerGrant(log.Read(s.Id));
                if (current?.Meta.GrantId != grantId || live?.StatusCode != "PROVIDER_STOPPED" || !spec.MatchesProvider(live.AppIdentity))
                    return (missingCtx, missingTarget);
            }
            var stoppedCtx = activeCtx with { ProviderRun = provider.HasWorker ? ProviderRunState.WorkerDown : ProviderRunState.PageClosed };
            var stoppedTarget = new ReferenceTargetObject(
                Exists: true, Kind: reference.Kind, TargetProject: s.Workspace, TargetSession: s.Id,
                TargetIncognito: false, Sensitivity: ResourcePointerSensitivity,
                Title: grant.Meta.ResourceLabel, Summary: "");
            return (stoppedCtx, stoppedTarget);
        }
        catch (DeskError)
        {
            return (missingCtx, missingTarget);
        }
        // Re-check revocation/generation post-await so late results never leak.
        token.ThrowIfCancellationRequested();
        if (!stillAllowed() || fetched.Container?.Id != containerId || fetched.Item?.Id != reference.ItemId)
            return (missingCtx, missingTarget);

        var rawBody = fetched.Item.Body ?? "";
        var effectiveBody = reference.Span is { } span && !provider.SupportsRange
            ? ReferenceParser.SliceCodePoints(rawBody, span.Start, span.End)
            : rawBody;
        // Whole items may be cut by the provider's reply limit, a range by the same limit before its end.
        var stoppedAt = fetched.NextStart;
        var cut = reference.Span is { } asked
            ? provider.SupportsRange && stoppedAt is { } next && next < asked.End
            : stoppedAt is not null || fetched.Item.Truncated;
        var summary = ClipCardSummary(effectiveBody);
        var fullTitle = reference.Span is { } sp
            ? $"{fetched.Container.Name} / {fetched.Item.Title} ({sp.Start}-{sp.End})"
            : $"{fetched.Container.Name} / {fetched.Item.Title}";
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bookId"] = fetched.Container.Id,
            ["bookName"] = fetched.Container.Name,
            ["itemId"] = fetched.Item.Id,
            ["itemTitle"] = fetched.Item.Title,
            ["noteId"] = fetched.Item.Id,
            ["noteTitle"] = fetched.Item.Title,
            ["digest"] = fetched.Digest ?? "",
            ["content"] = cut
                ? effectiveBody + (fetched.TotalLength is { } total
                    ? $"\n\n[正文过长已截断，原文共 {total} 字；可使用 read_resource_item 分段继续读取]"
                    : "\n\n[正文过长已截断；请缩小范围再读取]")
                : effectiveBody
        };
        if (reference.Span is { } spanField)
        {
            fields["spanStart"] = spanField.Start.ToString();
            fields["spanEnd"] = spanField.End.ToString();
        }
        var target = new ReferenceTargetObject(
            Exists: true, Kind: reference.Kind, TargetProject: s.Workspace, TargetSession: s.Id,
            TargetIncognito: false, Sensitivity: ResourcePointerSensitivity,
            Title: fullTitle, Summary: summary,
            NextStepHint: "需要完整正文时请通过 Host 结构化只读 resolve 通道或分段读取按需获取。",
            Fields: fields);
        return (activeCtx, target);
    }

    /// <summary>Async structured read-only resolve endpoint dispatched via the pointer kind registry
    /// (built-in kinds plus registered resource-grant extension kinds such as <c>note</c> and <c>dengxia</c>).</summary>
    public async Task<ReferenceResolveResponse> ResolveReferenceAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<ResolveReferenceInput>();
        var registry = EffectiveReferenceRegistry;
        var parsed = ReferenceParser.ParseUri(req.Uri, registry);
        if (!parsed.Ok || parsed.Reference is not { } reference)
            return new("missing", ReferencePolicy.MissingPlaceholder);
        if (!registry.TryGet(reference.Kind, out var spec) || spec is not { UsesResourceGrant: true })
        {
            lock (sync)
            {
                if (closed) throw new DeskError("DENIED");
                return (ReferenceResolveResponse)ResolveReference(req);
            }
        }
        var missing = new ReferenceResolveResponse("missing", ReferencePolicy.MissingPlaceholder);
        // S-97. History reopens the recorded segment only. A stale stamp never falls
        // through to a broader book grant, and cannot authorize another model turn.
        if (req.AcceptedSeq != null)
        {
            if (reference.Span == null || !Wire.ValidId(req.Session) || req.Full) return missing;
            return await ReplaySegmentAsync(req, token).ConfigureAwait(false);
        }
        Conversation s;
        SensitivityLevel modelMax;
        string grantId;
        long seq;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            if (!Wire.ValidId(req.Session)) return missing;
            try { s = log.Read(req.Session); }
            catch (DeskError) { return missing; }
            var (active, provider) = ActiveResourcePointerGrant(s);
            if (active == null || provider == null || active.Meta.ResourceId != reference.Id ||
                !spec.MatchesProvider(provider.AppIdentity))
                return missing;
            grantId = active.Meta.GrantId;
            seq = s.Seq;
            modelMax = ReferenceLimit(Resolve(s));
        }
        var resolved = await ResolveOneResourcePointerAsync(s, spec, reference, modelMax, token).ConfigureAwait(false);
        if (resolved is null) return missing;
        var answer = missing;
        await binding.AtBoundary(() =>
        {
            lock (sync)
            {
                if (closed) return;
                var current = log.Read(s.Id);
                var (grant, provider) = ActiveResourcePointerGrant(current);
                if (grant == null || provider == null || grant.Meta.GrantId != grantId || current.Seq != seq ||
                    !spec.MatchesProvider(provider.AppIdentity) ||
                    ReferenceLimit(Resolve(current)) != modelMax) return;
                var response = ReferencePolicy.ToResponse(reference, resolved.Value.Context, resolved.Value.Target, req.Full, registry);
                if (response.Status == "providerStopped" && provider.StatusCode == "PROVIDER_STOPPED")
                    answer = response with { Hint = ProviderStoppedHint(spec, provider) };
                if (response.Status != "card" || !provider.Usable) return;
                if (req.Full)
                {
                    if (resolved.Value.Target.Fields?.TryGetValue("content", out var body) != true) return;
                    lock (resourceSync)
                    {
                        if (grant.Revoked || grant.Ledger.State != GrantState.Approved) return;
                        grant.MarkConsumed(current.Seq);
                    }
                    response = response with { Content = body };
                }
                answer = response;
            }
        }, token).ConfigureAwait(false);
        return answer;
    }

    /// <summary>Fetch just the cards selected by the common display budgets before the final CAS.</summary>
    public async Task<object> SubmitWithReferencesAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<Submission>();
        if (!DesktopOperationPolicy.TryMap("submit",false,out var actor,out var kind) ||
            !operationAuthorizer.IsAllowed(actor,kind)) throw new DeskError("DENIED");
        // Both providers may need to finish another call in this same application.
        // Do their I/O outside the slot, then re-enter this lease once for the final CAS.
        var wantsLibrary = req.Skill?.Library != null;
        var library = wantsLibrary ? await ReadLibraryAsync("submit",input).ConfigureAwait(false) : null;
        var notes = wantsLibrary && library == null ? null :
            await PrepareNotesAsync(req,token).ConfigureAwait(false);
        if (req.Cards is { Length: > 0 })
        {
            var segments = await PrepareSegmentsAsync(req, token).ConfigureAwait(false);
            if (segments.Length > 0)
                notes = (notes ?? new NoteProjection("", new Dictionary<string, (ReferenceAccessContext, ReferenceTargetObject)?>()))
                    with { Segments = segments };
        }
        object? accepted = null;
        await binding.AtBoundary(() =>
        {
            token.ThrowIfCancellationRequested();
            accepted = InvokePrepared("submit",input,false,library,notes);
        },token).ConfigureAwait(false);
        return accepted ?? throw new DeskError("DENIED");
    }

    private async Task<NoteProjection?> PrepareNotesAsync(Submission req, CancellationToken token)
    {
        Conversation s;
        (ParsedReference Reference, ReferenceKindSpec Spec)[] targets;
        SensitivityLevel modelMax;
        string grantId;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            s = log.Read(req.Session);
            var (grant, _) = ActiveResourcePointerGrant(s);
            if (grant == null || !Wire.ValidId(req.Request) || string.IsNullOrEmpty(req.Text) || s.Requests.ContainsKey(req.Request) || req.Expected != s.Seq)
                return null;
            grantId = grant.Meta.GrantId;
            modelMax = ReferenceLimit(Resolve(s));
            var registry = EffectiveReferenceRegistry;
            var current = ReferenceContext.ExtractUris(req.Text, registry)
                .Distinct(StringComparer.Ordinal).Take(ReferencePolicy.MaxCurrentTurnCards).ToArray();
            var prior = ReferenceContext.PriorTurnUris(s).Except(current, StringComparer.Ordinal)
                .Take(ReferencePolicy.MaxPriorTurnCards);
            var list = new List<(ParsedReference, ReferenceKindSpec)>();
            foreach (var uri in current.Concat(prior))
            {
                var parsed = ReferenceParser.ParseUri(uri, registry);
                if (!parsed.Ok || parsed.Reference is not { } reference) continue;
                if (!registry.TryGet(reference.Kind, out var spec) || spec is not { UsesResourceGrant: true }) continue;
                list.Add((reference, spec));
            }
            if (list.Count == 0) return null;
            targets = [.. list];
        }
        var map = new Dictionary<string, (ReferenceAccessContext Context, ReferenceTargetObject Target)?>(StringComparer.Ordinal);
        foreach (var (reference, spec) in targets)
        {
            token.ThrowIfCancellationRequested();
            var resolved = await ResolveOneResourcePointerAsync(s, spec, reference, modelMax, token).ConfigureAwait(false);
            if (resolved is { } pair) map[reference.Raw] = (pair.Context, pair.Target with { Fields = null });
        }
        return new NoteProjection(grantId,map);
    }

    private RenderedReferencesBlock BuildReferencesForTurn(Conversation s, string[] currentTurnUris,
        SensitivityLevel modelMaxSens, NoteProjection? notes)
    {
        var registry = EffectiveReferenceRegistry;
        (ReferenceAccessContext Context, ReferenceTargetObject Target)? Lookup(ParsedReference parsed)
        {
            if (!registry.TryGet(parsed.Kind, out var spec) || spec is not { UsesResourceGrant: true })
                return binding.ReferenceResolver?.Invoke(parsed);
            if (notes == null || !notes.Cards.TryGetValue(parsed.Raw, out var lookup) || lookup is not { } card)
                return null;
            var (grant, provider) = ActiveResourcePointerGrant(s);
            if (grant == null || provider == null || grant.Meta.GrantId != notes.GrantId ||
                grant.Meta.ResourceId != parsed.Id || !spec.MatchesProvider(provider.AppIdentity) ||
                !card.Context.HasResourceGrant) return null;
            if (provider.Usable != (card.Context.ProviderRun == ProviderRunState.Running)) return null;
            return card;
        }
        var block = ReferenceContext.BuildForTurn(s, currentTurnUris, modelMaxSens, Lookup, registry);
        foreach (var segment in notes?.Segments ?? [])
        {
            var allowed = segment.Stamp.Level <= modelMaxSens;
            if (!SegmentReceipt.Deliver(segment.Session == s.Id, SegmentLive(segment.Stamp),
                segment.Stamp.Digest == SegmentDigest(segment.Text), allowed))
                throw new DeskError(allowed ? "REVOKED" : "WATERMARK_EXCEEDED");
            block = ReferencePolicy.AppendSegment(block, segment.Stamp.Pointer, segment.Text, segment.Guide, segment.Stamp.Level);
        }
        return block;
    }
}
