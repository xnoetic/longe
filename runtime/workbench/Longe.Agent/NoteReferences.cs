using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent;

// M6 #229, D-92 §4, D-105. Bridges #228's unified longe:// pointer kernel with #136's single-book
// resource grants for longe://note/<bookId>/<noteId>.
// Never builds a second parser, never launches a closed pure-page provider, never persists card summaries
// in Journal, and always collapses unauthorized/revoked/stale/uninstalled refs to indistinguishable (MISSING).
internal sealed record NoteReferencesInput(string Session);

public sealed partial class AgentDesk
{
    private readonly ConcurrentDictionary<string, Dictionary<string, (ReferenceAccessContext Context, ReferenceTargetObject Target)?>> transientNoteRefs =
        new(StringComparer.Ordinal);

    private ReferenceRegistry EffectiveReferenceRegistry =>
        binding.ReferenceRegistry ?? ReferenceRegistry.WithNoteExtension;

    // Active single-book grant usable for @note: listing & longe://note/<bookId>/<noteId> live resolution.
    private (LiveResourceGrant? Grant, ExternalResourceProvider? Provider) ActiveNoteGrant(Conversation s)
    {
        var grant = LatestResourceGrant(s);
        if (grant == null || grant.Revoked || grant.Ledger.State != GrantState.Approved || Now >= grant.Meta.Until)
            return (null, null);
        if (grant.Meta.Executor != "longe" || s.Executor != "longe")
            return (null, null);
        var provider = LiveProviderFor(grant.Meta.AppIdentity, grant.Meta.AppKey);
        if (provider == null || provider.AppGeneration != grant.Meta.AppGeneration)
            return (null, null);
        return (grant, provider);
    }

    private bool IsNoteGrantStillAllowed(string sessionId, string grantId, string bookId, string appIdentity, long appGeneration)
    {
        lock (resourceSync)
        {
            if (!resourceGrants.TryGetValue(sessionId, out var list)) return false;
            var g = list.LastOrDefault(x => x.Meta.GrantId == grantId);
            if (g == null || g.Revoked || g.Ledger.State != GrantState.Approved || Now >= g.Meta.Until) return false;
            if (g.Meta.ResourceId != bookId || g.Meta.AppIdentity != appIdentity || g.Meta.AppGeneration != appGeneration)
                return false;
        }
        var p = LiveProviderFor(appIdentity, null);
        return p != null && p.AppGeneration == appGeneration && p.Usable;
    }

    private static string ClipCardSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var single = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var runes = single.EnumerateRunes().Take(ReferencePolicy.MaxCardChars - 80).ToArray();
        return string.Concat(runes.Select(r => r.ToString()));
    }

    /// <summary>Untrusted workbench @note: picker (S-7, S-8, R-8).
    /// Lists ONLY items inside the single authorized book A; never enumerates containers or leaks book B.</summary>
    public async Task<object> NoteReferencesAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<NoteReferencesInput>();
        LiveResourceGrant? grant;
        ExternalResourceProvider? provider;
        IExternalResourceBridge? bridge;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(req.Session);
            bridge = binding.ExternalResources;
            (grant, provider) = ActiveNoteGrant(s);
        }
        if (bridge == null || grant == null || provider == null)
            return new { status = "missing", items = Array.Empty<object>() };
        if (!provider.Usable)
            return new
            {
                status = provider.StatusCode is "PROVIDER_STOPPED" ? "PROVIDER_STOPPED" : "missing",
                providerKey = provider.StatusCode is "PROVIDER_STOPPED" ? provider.AppKey : null,
                appName = provider.StatusCode is "PROVIDER_STOPPED" ? provider.AppName : null,
                bookId = provider.StatusCode is "PROVIDER_STOPPED" ? grant.Meta.ResourceId : null,
                bookName = provider.StatusCode is "PROVIDER_STOPPED" ? grant.Meta.ResourceLabel : null,
                items = Array.Empty<object>()
            };

        var grantId = grant.Meta.GrantId;
        var bookId = grant.Meta.ResourceId;
        var appIdentity = grant.Meta.AppIdentity;
        var appGen = grant.Meta.AppGeneration;
        Func<bool> stillAllowed = () => IsNoteGrantStillAllowed(req.Session, grantId, bookId, appIdentity, appGen);
        ExternalResourceListResult listed;
        try
        {
            listed = await bridge.ListItemsAsync(provider.AppKey, appGen, bookId, stillAllowed, token)
                .ConfigureAwait(false);
        }
        catch (DeskError err) when (err.Code == "PROVIDER_STOPPED")
        {
            return new
            {
                status = "PROVIDER_STOPPED",
                providerKey = provider.AppKey,
                appName = provider.AppName,
                bookId,
                bookName = grant.Meta.ResourceLabel,
                items = Array.Empty<object>()
            };
        }
        catch (DeskError)
        {
            return new { status = "missing", items = Array.Empty<object>() };
        }
        if (!stillAllowed() || listed.Container == null)
            return new { status = "missing", items = Array.Empty<object>() };

        return new
        {
            status = "ok",
            providerKey = provider.AppKey,
            appName = provider.AppName,
            bookId = listed.Container.Id,
            bookName = listed.Container.Name,
            items = listed.Items.Select(item => new
            {
                id = item.Id,
                title = item.Title,
                uri = $"longe://note/{listed.Container.Id}/{item.Id}"
            }).ToArray()
        };
    }

    private async Task<(ReferenceAccessContext Context, ReferenceTargetObject Target)?> ResolveOneNoteAsync(
        Conversation s,
        ParsedReference reference,
        SensitivityLevel modelMaxSens,
        CancellationToken token)
    {
        var missingCtx = new ReferenceAccessContext(
            s.Workspace, s.Id, false, modelMaxSens, s.ReferenceWatermark,
            HasResourceGrant: false, Wiring: WiringAuthState.Revoked,
            ProviderRun: ProviderRunState.Running, IsPageOnlyProvider: true);
        var missingTarget = new ReferenceTargetObject(false, "note", s.Workspace, s.Id, false, SensitivityLevel.Public);

        if (reference.Kind != "note" || !reference.IsItemAddress || string.IsNullOrEmpty(reference.ItemId))
            return (missingCtx, missingTarget);

        IExternalResourceBridge? bridge;
        LiveResourceGrant? grant;
        ExternalResourceProvider? provider;
        lock (sync)
        {
            bridge = binding.ExternalResources;
            (grant, provider) = ActiveNoteGrant(s);
        }
        // Strictly reject unauthorized bookId, revoked grant, stale gen, or missing wiring with indistinguishable (MISSING)
        // regardless of whether Shiye pure page is open or closed.
        if (bridge == null || grant == null || provider == null || grant.Meta.ResourceId != reference.Id)
            return (missingCtx, missingTarget);

        var activeCtx = new ReferenceAccessContext(
            s.Workspace, s.Id, false, modelMaxSens, s.ReferenceWatermark,
            HasResourceGrant: true, Wiring: WiringAuthState.Active,
            ProviderRun: provider.Usable ? ProviderRunState.Running : ProviderRunState.PageClosed,
            IsPageOnlyProvider: true);

        if (!provider.Usable)
        {
            var stoppedTarget = new ReferenceTargetObject(
                Exists: true, Kind: "note", TargetProject: s.Workspace, TargetSession: s.Id,
                TargetIncognito: false, Sensitivity: SensitivityLevel.Public,
                Title: grant.Meta.ResourceLabel, Summary: "");
            return (activeCtx, stoppedTarget);
        }

        var grantId = grant.Meta.GrantId;
        var bookId = grant.Meta.ResourceId;
        var appIdentity = grant.Meta.AppIdentity;
        var appGen = grant.Meta.AppGeneration;
        Func<bool> stillAllowed = () => IsNoteGrantStillAllowed(s.Id, grantId, bookId, appIdentity, appGen);
        ExternalResourceItemResult fetched;
        try
        {
            fetched = await bridge.ReadItemAsync(provider.AppKey, appGen, bookId, reference.ItemId, stillAllowed, token)
                .ConfigureAwait(false);
        }
        catch (DeskError err) when (err.Code == "PROVIDER_STOPPED")
        {
            var stoppedCtx = activeCtx with { ProviderRun = ProviderRunState.PageClosed };
            var stoppedTarget = new ReferenceTargetObject(
                Exists: true, Kind: "note", TargetProject: s.Workspace, TargetSession: s.Id,
                TargetIncognito: false, Sensitivity: SensitivityLevel.Public,
                Title: grant.Meta.ResourceLabel, Summary: "");
            return (stoppedCtx, stoppedTarget);
        }
        catch (DeskError)
        {
            return (missingCtx, missingTarget);
        }
        // Re-check revocation/generation post-await so late results never leak.
        if (!stillAllowed() || fetched.Container == null || fetched.Item == null)
            return (missingCtx, missingTarget);

        var summary = ClipCardSummary(fetched.Item.Body);
        var fullTitle = $"{fetched.Container.Name} / {fetched.Item.Title}";
        var target = new ReferenceTargetObject(
            Exists: true, Kind: "note", TargetProject: s.Workspace, TargetSession: s.Id,
            TargetIncognito: false, Sensitivity: SensitivityLevel.Public,
            Title: fullTitle, Summary: summary,
            NextStepHint: "需要完整正文时请通过 Host 结构化只读 resolve 通道按需获取。",
            Fields: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["bookId"] = fetched.Container.Id,
                ["bookName"] = fetched.Container.Name,
                ["noteId"] = fetched.Item.Id,
                ["noteTitle"] = fetched.Item.Title,
                ["digest"] = fetched.Digest ?? "",
                ["content"] = fetched.Item.Body ?? ""
            });
        return (activeCtx, target);
    }

    /// <summary>Async structured read-only resolve endpoint for longe://note/&lt;bookId&gt;/&lt;noteId&gt; and built-in kinds.</summary>
    public async Task<ReferenceResolveResponse> ResolveReferenceAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<ResolveReferenceInput>();
        var parsed = ReferenceParser.ParseUri(req.Uri, EffectiveReferenceRegistry);
        if (!parsed.Ok || parsed.Reference is not { } reference)
            return new("missing", ReferencePolicy.MissingPlaceholder);
        if (reference.Kind != "note")
        {
            lock (sync)
            {
                if (closed) throw new DeskError("DENIED");
                return (ReferenceResolveResponse)ResolveReference(req);
            }
        }
        Conversation s;
        SensitivityLevel modelMax;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            s = log.Read(req.Session);
            var model = Resolve(s);
            modelMax = binding.ModelMaxSensitivity?.Invoke(model?.Profile.Id ?? s.Model, model?.Profile.External ?? true)
                ?? (model?.Profile.External ?? true ? SensitivityLevel.Public : SensitivityLevel.Secret);
        }
        var resolved = await ResolveOneNoteAsync(s, reference, modelMax, token).ConfigureAwait(false);
        if (resolved is null)
            return new("missing", ReferencePolicy.MissingPlaceholder);
        var baseResp = ReferencePolicy.ToResponse(reference, resolved.Value.Context, resolved.Value.Target, req.Full);
        if (baseResp.Status == "card" && req.Full && resolved.Value.Target.Fields?.TryGetValue("content", out var fullBody) == true)
            return baseResp with { Content = fullBody };
        if (baseResp.Status == "providerStopped")
            return baseResp with { Hint = "拾页未打开，请点击「打开」后再读取；严禁猜测或脑补内容。" };
        return baseResp;
    }

    /// <summary>Preloads live note reference cards outside lock(sync) right before Submit, then clears immediately.</summary>
    public async Task<object> SubmitWithReferencesAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<Submission>();
        Conversation s;
        string[] uris;
        SensitivityLevel modelMax;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            s = log.Read(req.Session);
            var current = ReferenceContext.ExtractUris(req.Text, EffectiveReferenceRegistry);
            var prior = ReferenceContext.PriorTurnUris(s);
            uris = current.Concat(prior).Distinct(StringComparer.Ordinal).Where(u => u.StartsWith("longe://note/", StringComparison.Ordinal)).ToArray();
            var model = Resolve(s);
            modelMax = binding.ModelMaxSensitivity?.Invoke(model?.Profile.Id ?? s.Model, model?.Profile.External ?? true)
                ?? (model?.Profile.External ?? true ? SensitivityLevel.Public : SensitivityLevel.Secret);
        }
        var map = new Dictionary<string, (ReferenceAccessContext Context, ReferenceTargetObject Target)?>(StringComparer.Ordinal);
        foreach (var uri in uris)
        {
            var parsed = ReferenceParser.ParseUri(uri, EffectiveReferenceRegistry);
            if (!parsed.Ok || parsed.Reference is not { } reference) continue;
            map[uri] = await ResolveOneNoteAsync(s, reference, modelMax, token).ConfigureAwait(false);
        }
        if (map.Count > 0) transientNoteRefs[s.Id] = map;
        try
        {
            return Invoke("submit", input, false);
        }
        finally
        {
            transientNoteRefs.TryRemove(s.Id, out _);
        }
    }

    private RenderedReferencesBlock BuildReferencesForTurn(Conversation s, string[] currentTurnUris, SensitivityLevel modelMaxSens)
    {
        var reg = EffectiveReferenceRegistry;
        transientNoteRefs.TryGetValue(s.Id, out var noteMap);
        Func<ParsedReference, (ReferenceAccessContext Context, ReferenceTargetObject Target)?> resolver = parsed =>
        {
            if (parsed.Kind == "note" && noteMap != null && noteMap.TryGetValue(parsed.Raw, out var preloaded))
                return preloaded;
            if (parsed.Kind == "note" && binding.ReferenceResolver is null)
            {
                // Synchronous fallback when Submit() is called directly without SubmitWithReferencesAsync:
                // NEVER return cached note body; fail closed to (MISSING) or PROVIDER_STOPPED!
                var (grant, provider) = ActiveNoteGrant(s);
                if (grant == null || provider == null || !parsed.IsItemAddress || grant.Meta.ResourceId != parsed.Id)
                    return (new ReferenceAccessContext(s.Workspace, s.Id, false, modelMaxSens, s.ReferenceWatermark,
                        false, WiringAuthState.Revoked, ProviderRunState.Running, true),
                        new ReferenceTargetObject(false, "note", s.Workspace, s.Id, false, SensitivityLevel.Public));
                if (!provider.Usable)
                    return (new ReferenceAccessContext(s.Workspace, s.Id, false, modelMaxSens, s.ReferenceWatermark,
                        true, WiringAuthState.Active, ProviderRunState.PageClosed, true),
                        new ReferenceTargetObject(true, "note", s.Workspace, s.Id, false, SensitivityLevel.Public, grant.Meta.ResourceLabel));
            }
            return binding.ReferenceResolver?.Invoke(parsed);
        };
        return ReferenceContext.BuildForTurn(s, currentTurnUris, modelMaxSens, resolver, reg);
    }
}
