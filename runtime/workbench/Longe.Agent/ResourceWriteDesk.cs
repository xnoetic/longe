using System.Text;
using System.Text.Json;

namespace Longe.Agent;

// M15 #338, M15-11, D-116, D-117, Shiye R-14 / R-15, Workbench R-60.
// App-agnostic write-side resource authorization, per-edit diff card staging,
// trusted Host acceptance/rejection, one-time apply receipt, and unknown-outcome reconciliation.
// Strictly separate from read-only grants (ResourceDesk.cs) — never weakens ResourceGrant.write_always_denied.
public sealed partial class AgentDesk
{
    private sealed class LiveResourceWriteGrant(
        ResourceGrantMeta meta,
        AuthorizationProvenance provenance,
        GrantLedger ledger)
    {
        internal ResourceGrantMeta Meta { get; private set; } = meta;
        internal AuthorizationProvenance Provenance { get; private set; } = provenance;
        internal GrantLedger Ledger { get; } = ledger;
        internal volatile bool Revoked;
        internal readonly List<CancellationTokenSource> InFlightProposes = [];

        internal bool Matches(ExternalResourceProvider? p) => p != null &&
            p.AppKey == Meta.AppKey && p.AppIdentity == Meta.AppIdentity &&
            p.AppGeneration == Meta.AppGeneration && p.InterfaceId == Meta.InterfaceId &&
            p.ProviderDigest == Meta.ProviderDigest;

        internal void MarkRevoked(long seq)
        {
            Revoked = true;
            Ledger.TryApply(GrantAction.Revoke, seq, Provenance);
            Provenance = Ledger.Provenance ?? Provenance;
            Meta = Meta with { State = "revoked" };
            foreach (var cts in InFlightProposes)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            InFlightProposes.Clear();
        }
    }

    private sealed class LiveResourceWriteCard
    {
        internal required string CardId { get; init; }
        internal required string SessionId { get; init; }
        internal required string TaskId { get; init; }
        internal required string Step { get; init; }
        internal required string GrantId { get; init; }
        internal required string Proposer { get; init; }
        internal required string AppKey { get; init; }
        internal required string AppIdentity { get; init; }
        internal required string AppName { get; init; }
        internal required string AppPublisher { get; init; }
        internal required long AppGeneration { get; init; }
        internal required string ProviderDigest { get; init; }
        internal required string ContainerId { get; init; }
        internal required string ContainerName { get; init; }
        internal required string ItemId { get; init; }
        internal required string Mode { get; init; }
        internal required string BeforeTitle { get; init; }
        internal required string AfterTitle { get; set; }
        internal required string BeforeBody { get; init; }
        internal required string AfterBody { get; set; }
        internal required int BeforeChars { get; init; }
        internal required int AfterChars { get; set; }
        internal required int CharDelta { get; set; }
        internal required double ChangeRatio { get; set; }
        internal required bool MajorChange { get; set; }
        internal required LineDiff.Change? Change { get; set; }
        internal required string BeforeDigest { get; init; }
        internal required string ProposedDigest { get; set; }
        internal required string Executor { get; init; }

        internal ResourceWriteCardStatus Status { get; set; } = ResourceWriteCardStatus.Pending;
        internal string Decision { get; set; } = "pending";
        internal string? NewDigest { get; set; }
        internal string? ReceiptId { get; set; }
        internal bool ReceiptSpent { get; set; }
        internal string? ReconciledState { get; set; }
        internal string? Code { get; set; }
        internal string? Message { get; set; }
        internal int MergedEdits { get; set; } = 1;
        internal bool Busy { get; set; }

        internal ResourceWriteCardMeta ToMeta() => new(
            CardId, TaskId, Step, Proposer, AppKey, AppIdentity, AppName, AppPublisher, AppGeneration,
            ContainerId, ContainerName, ItemId, Mode, BeforeTitle, AfterTitle,
            BeforeChars, AfterChars, CharDelta, MajorChange, BeforeDigest, ProposedDigest,
            ResourceWriteTools.StatusName(Status), Decision, NewDigest, ReceiptId, ReconciledState, Code, Message, MergedEdits);

        internal ResourceWriteCardSummaryView ToSummary() => new(
            CardId, TaskId, Proposer, AppName, AppIdentity, AppPublisher, AppGeneration,
            ContainerId, ContainerName, ItemId, Mode, BeforeTitle, AfterTitle,
            BeforeChars, AfterChars, CharDelta, MajorChange, BeforeDigest, ProposedDigest,
            NewDigest, ReceiptId, ResourceWriteTools.StatusName(Status), Decision,
            ResourceWritePolicy.IsAppliedReceipt(Status, false), ReconciledState, Code, Message, MergedEdits);

        internal ResourceWriteCardDetailView ToDetail() => new(
            CardId, TaskId, Proposer, AppKey, AppName, AppIdentity, AppPublisher, AppGeneration,
            ContainerId, ContainerName, ItemId, Mode, BeforeTitle, AfterTitle, BeforeBody, AfterBody,
            BeforeChars, AfterChars, CharDelta, ChangeRatio, MajorChange, Change, BeforeDigest, ProposedDigest,
            NewDigest, ReceiptId, ResourceWriteTools.StatusName(Status), Decision,
            ResourceWritePolicy.IsAppliedReceipt(Status, false), ReconciledState, Code, Message, MergedEdits);
    }

    private readonly Dictionary<string, List<LiveResourceWriteGrant>> resourceWriteGrants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LiveResourceWriteCard>> resourceWriteCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ResourceChoice> resourceWriteChoices = new(StringComparer.Ordinal);
    private readonly object resourceWriteSync = new();

    private void ForgetWriteChoices(string sessionId)
    {
        foreach (var key in resourceWriteChoices.Where(x => x.Value.SessionId == sessionId).Select(x => x.Key).ToArray())
            resourceWriteChoices.Remove(key);
    }

    private IReadOnlyList<ExternalResourceProvider> WiredResourceWriteProviders()
    {
        var raw = binding.ExternalResources?.ListWriteProviders();
        if (raw is not { Count: > 0 }) return [];
        if (raw.Count == 1) return raw;
        var sorted = raw.ToArray();
        Array.Sort(sorted, ResourceGrantPolicy.CompareProviders);
        return sorted;
    }

    private ExternalResourceProvider? LiveWriteProviderFor(string appIdentity, string? appKey = null) =>
        WiredResourceWriteProviders().FirstOrDefault(p =>
            p.AppIdentity == appIdentity && (appKey == null || p.AppKey == appKey));

    private LiveResourceWriteGrant? ActiveResourceWriteGrant(Conversation session, string? executor = null)
    {
        if (session.Archived || session.ReadOnly) return null;
        lock (resourceWriteSync)
        {
            if (!resourceWriteGrants.TryGetValue(session.Id, out var list)) return null;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                var g = list[i];
                if (g.Revoked || g.Ledger.State != GrantState.Approved) continue;
                if (Now >= g.Meta.Until) continue;
                var provider = LiveWriteProviderFor(g.Meta.AppIdentity, g.Meta.AppKey);
                if (!g.Matches(provider) || provider?.Usable != true) continue;
                if (executor != null && g.Meta.Executor != executor) continue;
                return g;
            }
            return null;
        }
    }

    private LiveResourceWriteGrant? LatestResourceWriteGrant(Conversation session)
    {
        lock (resourceWriteSync)
        {
            if (!resourceWriteGrants.TryGetValue(session.Id, out var list) || list.Count == 0) return null;
            return list[^1];
        }
    }

    private void VoidPendingWriteCards(string? sessionId, string? appIdentity, bool revoked, bool generationChanged, bool wiringBroken, string code, string message)
    {
        List<LiveResourceWriteCard> voided = [];
        lock (resourceWriteSync)
        {
            foreach (var (sid, list) in resourceWriteCards)
            {
                if (sessionId != null && sid != sessionId) continue;
                foreach (var card in list)
                {
                    if (appIdentity != null && card.AppIdentity != appIdentity) continue;
                    var next = ResourceWritePolicy.InvalidateInFlight(card.Status, revoked, generationChanged, wiringBroken);
                    if (next != card.Status)
                    {
                        card.Status = next;
                        card.Decision = "voided";
                        card.Code = code;
                        card.Message = message;
                        voided.Add(card);
                    }
                }
            }
        }
        if (voided.Count == 0 || !binding.Space.AllowsChange) return;
        foreach (var group in voided.GroupBy(c => c.SessionId, StringComparer.Ordinal))
        {
            try
            {
                var s = log.Read(group.Key);
                if (s.ReadOnly) continue;
                foreach (var card in group)
                {
                    log.Append(s, new Note("resourceWriteVoided", message, card.TaskId,
                        Step: card.Step, Code: code, Generation: binding.Generation,
                        ResourceWriteCard: card.ToMeta()));
                }
                NotifyPendingWriteWaiters(group.Key);
            }
            catch (DeskError) { }
        }
        if (sessionId != null) NotifyPendingWriteWaiters(sessionId);
    }

    internal void ResourceWriteGenerationChanged(string appIdentity, long newGeneration)
    {
        var any = false;
        lock (resourceWriteSync)
        {
            foreach (var list in resourceWriteGrants.Values)
                foreach (var g in list)
                    if (!g.Revoked && g.Meta.AppIdentity == appIdentity && g.Meta.AppGeneration != newGeneration)
                    {
                        g.MarkRevoked(0);
                        any = true;
                    }
        }
        if (any || HasPendingCardsForIdentity(appIdentity))
            VoidPendingWriteCards(null, appIdentity, revoked: false, generationChanged: true, wiringBroken: false,
                "STALE", "应用代次已变化，在途写入提议已作废，请重新申请写入授权。");
    }

    internal void StopResourceWritesForPackage(string packageId)
    {
        var prefix = packageId + "@";
        HashSet<string> affected = new(StringComparer.Ordinal);
        lock (resourceWriteSync)
        {
            foreach (var list in resourceWriteGrants.Values)
                foreach (var g in list)
                    if (!g.Revoked && g.Meta.AppIdentity.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        g.MarkRevoked(0);
                        affected.Add(g.Meta.AppIdentity);
                    }
            foreach (var list in resourceWriteCards.Values)
                foreach (var c in list)
                    if (c.Status == ResourceWriteCardStatus.Pending && c.AppIdentity.StartsWith(prefix, StringComparison.Ordinal))
                        affected.Add(c.AppIdentity);
        }
        foreach (var identity in affected)
            VoidPendingWriteCards(null, identity, revoked: false, generationChanged: true, wiringBroken: true,
                "PROVIDER_STOPPED", "提供方应用已停用或卸载，在途写入提议已作废，恢复后须重新申请写入授权。");
    }

    internal void InvalidateResourceWritesForSession(Conversation s)
    {
        ForgetWriteChoices(s.Id);
        lock (resourceWriteSync)
        {
            if (resourceWriteGrants.TryGetValue(s.Id, out var list))
                foreach (var g in list.Where(x => !x.Revoked)) g.MarkRevoked(s.Seq);
        }
        VoidPendingWriteCards(s.Id, null, revoked: true, generationChanged: false, wiringBroken: false,
            "REVOKED", "会话状态变化，写入授权及待决差异卡已作废。");
    }

    private bool HasPendingCardsForIdentity(string appIdentity)
    {
        lock (resourceWriteSync)
        {
            return resourceWriteCards.Values.Any(list =>
                list.Any(c => c.Status == ResourceWriteCardStatus.Pending && c.AppIdentity == appIdentity));
        }
    }

    private ExternalToolCapability[] ResourceWriteCapabilitiesFor(Conversation session, string executor)
    {
        var g = ActiveResourceWriteGrant(session, executor);
        if (g == null) return [];
        var provider = LiveWriteProviderFor(g.Meta.AppIdentity, g.Meta.AppKey);
        if (!g.Matches(provider) || provider?.Usable != true) return [];
        var writeCap = new ExternalToolCapability(
            ResourceWritePolicy.ToolName,
            g.Meta.InterfaceId,
            g.Meta.AppIdentity,
            g.Meta.AppName,
            g.Meta.AppGeneration,
            g.Meta.ResourceId,
            g.Meta.ResourceLabel,
            ResourceWritePolicy.WriteAction,
            g.Meta.Executor,
            g.Meta.ProviderDigest,
            g.Meta.GrantId,
            CapabilityAvailability.Available,
            VerificationStatus.Verified);
        if (!ManuscriptTypesetTool.IsManuscriptId(g.Meta.ResourceId))
            return [writeCap];
        var typesetCap = new ExternalToolCapability(
            ManuscriptTypesetTool.ToolName,
            g.Meta.InterfaceId,
            g.Meta.AppIdentity,
            g.Meta.AppName,
            g.Meta.AppGeneration,
            g.Meta.ResourceId,
            g.Meta.ResourceLabel,
            ResourceWritePolicy.WriteAction,
            g.Meta.Executor,
            g.Meta.ProviderDigest,
            g.Meta.GrantId,
            CapabilityAvailability.Available,
            VerificationStatus.Verified);
        return [writeCap, typesetCap];
    }

    // Trusted Host UI: list wired providers for longe.resource.write@1.
    private object ResourceWriteProviders(ResourceProvidersInput input)
    {
        var s = log.Read(input.Session);
        var providers = WiredResourceWriteProviders();
        var model = Resolve(s);
        return new ResourceChoicesView(s.Id, s.Executor, model?.Profile.External ?? false,
            model?.Profile.Label ?? s.Model, providers.Select(p => new ProviderChoiceView(
                p.AppKey, p.AppIdentity, p.AppName, p.Publisher, p.AppGeneration,
                p.InterfaceId, p.StatusCode, p.Usable, p.ProviderUp, ChoiceStamp(s, p), p.HasWorker, p.IsBundled)).ToArray());
    }

    // Trusted Host UI: fetch container list for a write provider (runs outside slot.Gate).
    private async Task<ResourceContainersView> ResourceWriteContainersAsync(ResourceWriteContainersInput input, CancellationToken token)
    {
        ExternalResourceProvider provider;
        IExternalResourceBridge bridge;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(input.Session);
            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            provider = bridge.ListWriteProviders().FirstOrDefault(p => p.AppKey == input.ProviderKey)
                ?? throw new DeskError("WIRING_MISSING");
            if (s.ReadOnly || s.Archived || input.Stamp != ChoiceStamp(s, provider)) throw new DeskError("STALE");
            if (!provider.Usable) throw new DeskError("PROVIDER_STOPPED");
        }
        bool Current() => !closed && !token.IsCancellationRequested &&
            LiveWriteProviderFor(provider.AppIdentity, provider.AppKey) == provider;
        var containers = await bridge.ListContainersAsync(provider.AppKey, provider.AppGeneration, Current, token)
            .ConfigureAwait(false);
        lock (sync)
        {
            if (!Current()) throw new DeskError("STALE");
            var s = log.Read(input.Session);
            var stamp = ChoiceStamp(s, provider);
            if (s.ReadOnly || s.Archived || input.Stamp != stamp) throw new DeskError("STALE");
            Dictionary<string, string> names = new(StringComparer.Ordinal);
            foreach (var c in containers)
            {
                if (!ResourceGrantTools.ValidResourceId(c.Id) ||
                    !names.TryAdd(c.Id, Wire.Plain(string.IsNullOrWhiteSpace(c.Name) ? c.Id : c.Name.Trim(), 80)))
                    throw new DeskError("BAD_INPUT");
            }
            var choice = Wire.Id();
            foreach (var key in resourceWriteChoices.Where(x => Now >= x.Value.Until).Select(x => x.Key).ToArray())
                resourceWriteChoices.Remove(key);
            if (resourceWriteChoices.Count >= 64) resourceWriteChoices.Remove(resourceWriteChoices.MinBy(x => x.Value.Until).Key);
            resourceWriteChoices[choice] = new(s.Id, stamp, Now.AddMinutes(30), names);
            return new ResourceContainersView(new ProviderChoiceView(
                provider.AppKey, provider.AppIdentity, provider.AppName, provider.Publisher,
                provider.AppGeneration, provider.InterfaceId, provider.StatusCode, provider.Usable,
                provider.ProviderUp, null, provider.HasWorker, provider.IsBundled),
                containers.Select(c => c with { Name = names[c.Id] }).ToArray(), choice);
        }
    }

    public async Task<object> ResourceWriteContainersHostAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<ResourceWriteContainersInput>();
        var response = await ResourceWriteContainersAsync(req, token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(response, AgentJsonContext.Strict.ResourceContainersView);
    }

    // Trusted Host UI: issue independent single-container write grant bound to
    // (sessionId, appIdentity, appGeneration, containerId, executor, action="write").
    private object GrantResourceWrite(ResourceWriteGrantInput input)
    {
        binding.Space.RequireChange();
        var s = log.Read(input.Session);
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        if (!ResourceGrantTools.ValidResourceId(input.ResourceId)) throw new DeskError("BAD_INPUT");
        var executor = string.IsNullOrWhiteSpace(input.Executor) ? s.Executor : input.Executor.Trim();
        if (executor != "longe" || s.Executor != "longe") throw new DeskError("DENIED");
        var provider = WiredResourceWriteProviders().FirstOrDefault(p => p.AppKey == input.ProviderKey)
            ?? throw new DeskError("WIRING_MISSING");
        if (!provider.Usable) throw new DeskError(provider.StatusCode is { Length: > 0 } c ? c : "PROVIDER_STOPPED");
        var model = Resolve(s) ?? throw new DeskError("MODEL");
        var editor = ReadEditor();
        var grantView = View(s).Grant;
        var until = Now.AddMinutes(30);
        var grantId = Wire.Id();
        var revision = Wire.Id();
        if (input.Choice == null || !resourceWriteChoices.TryGetValue(input.Choice, out var preview) || preview.SessionId != s.Id ||
            Now >= preview.Until || preview.Stamp != ChoiceStamp(s, provider) ||
            !preview.Labels.TryGetValue(input.ResourceId, out var label) || input.ResourceLabel != label)
            throw new DeskError("STALE");
        ForgetWriteChoices(s.Id);
        var schemaDigest = Contracts.ToolSchemaDigest(ResourceWritePolicy.ToolName);
        var provisionalCap = new ExternalToolCapability(
            ResourceWritePolicy.ToolName, provider.InterfaceId, provider.AppIdentity, provider.AppName,
            provider.AppGeneration, input.ResourceId, label, ResourceWritePolicy.WriteAction,
            executor, provider.ProviderDigest, grantId, CapabilityAvailability.Available, VerificationStatus.Verified);
        var baseSnap = ResolveSnapshot(model, grantView, false, editor, executor: executor);
        var snap = RuntimeCapabilitySnapshot.FreezeWithExternal(baseSnap, [provisionalCap]);
        var provenance = ApprovalVerifier.CreateResourceProvenance(
            binding, s, grantView, snap, grantId, provider.AppIdentity, provider.AppGeneration,
            input.ResourceId, ResourceWritePolicy.WriteAction, executor, provider.InterfaceId,
            provider.ProviderDigest, ResourceWritePolicy.ToolName, ResourceWritePolicy.ToolVersion,
            schemaDigest, until);
        var ledger = new GrantLedger(grantId, provenance.GrantFingerprint, s.Task ?? "", "resourceWrite",
            GrantState.Pending, null, s.Seq, null, provenance);
        var meta = new ResourceGrantMeta(grantId, provider.AppKey, provider.AppIdentity, provider.AppName,
            provider.Publisher, provider.AppGeneration, provider.ProviderDigest, provider.InterfaceId,
            input.ResourceId, label, ResourceWritePolicy.WriteAction, executor, revision, snap.SnapshotId, until, "approved");

        log.Append(s, new Note("resourceWriteGrant",
            $"已授权本会话写入提议（须逐次确认差异卡）：{provider.AppName} / {label}（{input.ResourceId}）",
            Step: revision, Generation: binding.Generation, Provenance: provenance, ResourceGrant: meta));
        if (!ledger.TryApply(GrantAction.Approve, s.Seq, provenance)) throw new DeskError("DENIED");
        var live = new LiveResourceWriteGrant(meta, ledger.Provenance ?? provenance, ledger);
        lock (resourceWriteSync)
        {
            var oldList = resourceWriteGrants.GetValueOrDefault(s.Id) ?? [];
            foreach (var old in oldList.Where(x => !x.Revoked)) old.MarkRevoked(s.Seq);
            resourceWriteGrants[s.Id] = [live];
        }
        // Any pending diff cards tied to an earlier grant are immediately voided.
        VoidPendingWriteCards(s.Id, null, revoked: true, generationChanged: false, wiringBroken: false,
            "REVOKED", "写入授权已更换，原有待决差异卡已作废。");
        return DescribeResourceWriteState(s);
    }

    // Trusted Host UI: revoke write grant immediately, even during STORAGE_PAUSED (Host R-27).
    private object RevokeResourceWrite(ResourceWriteRevokeInput input)
    {
        var s = log.Read(input.Session);
        ForgetWriteChoices(s.Id);
        List<LiveResourceWriteGrant> revokedNow = [];
        lock (resourceWriteSync)
        {
            if (resourceWriteGrants.TryGetValue(s.Id, out var list))
            {
                foreach (var g in list)
                {
                    if (g.Revoked) continue;
                    if (input.GrantId != null && g.Meta.GrantId != input.GrantId) continue;
                    g.MarkRevoked(s.Seq + 1);
                    revokedNow.Add(g);
                }
            }
        }
        var beforeVoid = CountPendingCards(s.Id);
        VoidPendingWriteCards(s.Id, null, revoked: true, generationChanged: false, wiringBroken: false,
            "REVOKED", "写入授权已撤回，在途与待决差异卡已全部作废。");
        var voidedCount = Math.Max(0, beforeVoid - CountPendingCards(s.Id));
        if (binding.Space.AllowsChange && revokedNow.Count > 0)
        {
            foreach (var g in revokedNow)
            {
                log.Append(s, new Note("resourceWriteRevoked",
                    $"已撤回外部资源写入授权：{g.Meta.AppName} / {g.Meta.ResourceLabel}（{g.Meta.ResourceId}）",
                    Step: g.Meta.Revision, Generation: binding.Generation, Provenance: g.Provenance, ResourceGrant: g.Meta));
            }
        }
        return new RevokeResourceWriteReply(revokedNow.Count, voidedCount, DescribeResourceWriteState(s));
    }

    private int CountPendingCards(string sessionId, string? taskId = null)
    {
        lock (resourceWriteSync)
        {
            if (!resourceWriteCards.TryGetValue(sessionId, out var list)) return 0;
            return list.Count(c => c.Status == ResourceWriteCardStatus.Pending && (taskId == null || c.TaskId == taskId));
        }
    }

    private LiveResourceWriteCard? FindPendingUpdateCardForItem(
        string sessionId, string taskId, string containerId, string itemId, string? beforeDigest = null)
    {
        // Only a card that can really take the merge is exempt from the per-turn cap (R-18).
        lock (resourceWriteSync)
        {
            if (!resourceWriteCards.TryGetValue(sessionId, out var list)) return null;
            return list.FirstOrDefault(c =>
                c.TaskId == taskId &&
                c.Status == ResourceWriteCardStatus.Pending &&
                !c.Busy &&
                c.Mode == "update" &&
                c.ContainerId == containerId &&
                c.ItemId == itemId &&
                (beforeDigest == null || c.BeforeDigest == beforeDigest));
        }
    }

    // What a recorded card means once its process is gone, card by card: a new card in the same session does not bring
    // the old ones back. One still waiting is void. One accepted without a recorded outcome may or may not have been
    // written, so it is unknown and can be reconciled; it is never called done.
    private static ResourceWriteCardMeta WithoutLiveCard(ResourceWriteCardMeta m) => m.Status switch
    {
        "pending" => m with { Status = "voided", Decision = "voided", Code = "STALE",
            Message = "工作台已重启，原有待决差异卡已作废，请重新提议。" },
        "accepted" => m with { Status = "outcome_unknown", Decision = "unknown", ReconciledState = "unknown", Code = "OUTCOME_UNKNOWN",
            Message = "已接受，但工作台在得到结果前中断，不知道有没有落盘。请核对最新内容（不会自动重试）。" },
        _ => m
    };

    private ResourceWriteCardSummaryView[] ProjectWriteCards(Conversation s)
    {
        Dictionary<string, ResourceWriteCardSummaryView> byId = new(StringComparer.Ordinal);
        List<string> order = [];
        foreach (var e in s.OwnEvents)
        {
            if (e.Item.ResourceWriteCard is not { } recorded) continue;
            var m = WithoutLiveCard(recorded);
            if (!byId.ContainsKey(m.CardId)) order.Add(m.CardId);
            byId[m.CardId] = new ResourceWriteCardSummaryView(
                m.CardId, m.TaskId, m.Proposer, m.AppName, m.AppIdentity, m.AppPublisher, m.AppGeneration,
                m.ContainerId, m.ContainerName, m.ItemId, m.Mode, m.BeforeTitle, m.AfterTitle,
                m.BeforeChars, m.AfterChars, m.CharDelta, m.MajorChange, m.BeforeDigest, m.ProposedDigest,
                m.NewDigest, m.ReceiptId, m.Status, m.Decision, m.Status == "applied", m.ReconciledState, m.Code, m.Message,
                Math.Max(1, m.MergedEdits));
        }
        lock (resourceWriteSync)
        {
            if (resourceWriteCards.TryGetValue(s.Id, out var liveList))
            {
                foreach (var c in liveList)
                {
                    if (!byId.ContainsKey(c.CardId)) order.Add(c.CardId);
                    byId[c.CardId] = c.ToSummary();
                }
            }
        }
        return order.Select(id => byId[id]).ToArray();
    }

    // Safe read-only projection for both trusted UI and sandboxed workbench page.
    private ResourceWriteStateView DescribeResourceWriteState(Conversation s)
    {
        var cards = ProjectWriteCards(s);
        var pendingCount = cards.Count(c => c.Status == "pending");
        var latest = LatestResourceWriteGrant(s);
        var hasProviders = WiredResourceWriteProviders().Count > 0;
        if (latest == null)
        {
            var historical = s.OwnEvents.LastOrDefault(e =>
                e.Item.Kind is "resourceWriteGrant" or "resourceWriteRevoked" && e.Item.ResourceGrant != null)?.Item.ResourceGrant;
            if (historical == null) return new ResourceWriteStateView(false, hasProviders, PendingCount: pendingCount, Cards: cards);
            var liveProv = LiveWriteProviderFor(historical.AppIdentity, historical.AppKey);
            var status = liveProv == null ? "void" :
                liveProv.AppGeneration != historical.AppGeneration ? "stale" :
                s.OwnEvents.Any(e => e.Item.Kind == "resourceWriteRevoked" && e.Item.ResourceGrant?.GrantId == historical.GrantId) ? "revoked" :
                "expired";
            return new ResourceWriteStateView(true, hasProviders, false, status,
                historical.GrantId, historical.AppName, historical.AppIdentity, historical.AppGeneration,
                historical.ResourceId, historical.ResourceLabel, historical.Action, historical.Executor,
                historical.InterfaceId, liveProv?.StatusCode ?? "WIRING_MISSING", pendingCount, cards);
        }
        var prov = LiveWriteProviderFor(latest.Meta.AppIdentity, latest.Meta.AppKey);
        var sameGen = latest.Matches(prov);
        var state = latest.Revoked ? "revoked" :
            Now >= latest.Meta.Until ? "expired" :
            prov == null ? "void" :
            !sameGen ? "stale" :
            !prov.Usable ? "stopped" : "approved";
        var usable = !s.Archived && !s.ReadOnly && state == "approved" && sameGen && prov!.Usable && latest.Meta.Executor == s.Executor;
        return new ResourceWriteStateView(true, hasProviders, usable, state,
            latest.Meta.GrantId, latest.Meta.AppName, latest.Meta.AppIdentity, latest.Meta.AppGeneration,
            latest.Meta.ResourceId, latest.Meta.ResourceLabel, latest.Meta.Action, latest.Meta.Executor,
            latest.Meta.InterfaceId, prov?.StatusCode ?? "WIRING_MISSING", pendingCount, cards);
    }

    private object ResourceWriteStateFor(ResourceStatusInput input) =>
        DescribeResourceWriteState(log.Read(input.Session));

    // Trusted Host UI only: fetch full diff card (including verbatim before/after bodies) for review modal.
    private object ResourceWriteCardFor(ResourceWriteCardInput input)
    {
        var s = log.Read(input.Session);
        if (string.IsNullOrWhiteSpace(input.CardId)) throw new DeskError("BAD_INPUT");
        lock (resourceWriteSync)
        {
            if (resourceWriteCards.TryGetValue(s.Id, out var list) &&
                list.FirstOrDefault(c => c.CardId == input.CardId) is { } live)
                return live.ToDetail();
        }
        var meta = s.OwnEvents.LastOrDefault(e => e.Item.ResourceWriteCard?.CardId == input.CardId)?.Item.ResourceWriteCard
            ?? throw new DeskError("NOT_FOUND");
        meta = WithoutLiveCard(meta);
        return new ResourceWriteCardDetailView(
            meta.CardId, meta.TaskId, meta.Proposer, meta.AppKey, meta.AppName, meta.AppIdentity, meta.AppPublisher,
            meta.AppGeneration, meta.ContainerId, meta.ContainerName, meta.ItemId, meta.Mode,
            meta.BeforeTitle, meta.AfterTitle, "", "", meta.BeforeChars, meta.AfterChars, meta.CharDelta,
            meta.MajorChange ? 1.0 : 0.0, meta.MajorChange, null, meta.BeforeDigest, meta.ProposedDigest,
            meta.NewDigest, meta.ReceiptId, meta.Status, meta.Decision, meta.Status == "applied",
            meta.ReconciledState, meta.Code, meta.Message, Math.Max(1, meta.MergedEdits));
    }

    // M15 #338, R-14 / R-15. Executes one Agent propose_resource_write tool call.
    // NEVER writes to disk. Stages a pending diff card using verbatim before-content fetched by Host from provider.
    private async Task<(string Output, SourceStamp[] Sources, bool Failed)> ExecuteResourceWriteProposeAsync(
        Job job, ToolCall call, string stepKey, CancellationToken token)
    {
        if (!ResourceWriteTools.TryParse(call, out var args, out var parseErr))
            return (Wire.Text(new ResourceWriteToolFailure(false, false, "BAD_INPUT", parseErr ?? "参数无效。")), [], true);

        var op = ResourceWriteTools.ParseOp(args!.Mode);
        var proposedBytes = Encoding.UTF8.GetByteCount(args.Body);
        var withinSize = proposedBytes <= ResourceWritePolicy.MaxWriteBytes;

        LiveResourceWriteGrant? candidate;
        ExternalResourceProvider? provider;
        IExternalResourceBridge bridge;
        CancellationTokenSource linked;
        string itemId;
        string proposedDigest;
        string proposerLabel;

        lock (sync)
        {
            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            candidate = LatestResourceWriteGrant(job.Session);
            var hasReadOnlyGrant = ActiveResourceGrant(job.Session, job.Executor) != null ||
                (LatestResourceGrant(job.Session) is { Revoked: false } rg && Now < rg.Meta.Until);
            var grantKind = candidate != null ? ResourceGrantKind.WriteGrant :
                hasReadOnlyGrant ? ResourceGrantKind.ReadOnly : ResourceGrantKind.None;
            var grantActive = candidate != null && !candidate.Revoked &&
                candidate.Ledger.State == GrantState.Approved && Now < candidate.Meta.Until;
            provider = candidate == null ? null : LiveWriteProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            var sameSession = candidate != null && candidate.Provenance.SessionId == job.Session.Id;
            var sameIdentity = candidate != null && provider != null && provider.AppIdentity == candidate.Meta.AppIdentity;
            var sameGen = candidate != null && candidate.Matches(provider);
            var sameContainer = candidate != null && args.ContainerId == candidate.Meta.ResourceId;
            var sameExecutor = candidate != null && job.Executor == candidate.Meta.Executor && job.Executor == "longe";
            var wiringUsable = provider != null && provider.Usable;
            var bindingsOk = ResourceWritePolicy.WriteBindingsMatch(
                sameSession, sameIdentity, sameGen, sameContainer, sameExecutor, wiringUsable);
            var canMergeSameItem = op == ResourceWriteOp.Update && !string.IsNullOrEmpty(args.ItemId) &&
                FindPendingUpdateCardForItem(job.Session.Id, job.Id, args.ContainerId, args.ItemId!) != null;
            var underPending = canMergeSameItem || CountPendingCards(job.Session.Id, job.Id) < ResourceWritePolicy.MaxPendingCardsPerTurn;

            var preVerdict = ResourceWritePolicy.EvaluatePropose(
                grantKind, grantActive, op, sameContainer, sameExecutor, bindingsOk, withinSize, underPending, baseDigestOk: true);
            if (preVerdict != ResourceWriteProposeVerdict.ShowCard)
            {
                var code = provider is { Usable: false } && op != ResourceWriteOp.Delete && grantKind == ResourceGrantKind.WriteGrant &&
                    grantActive && sameContainer && sameExecutor && sameIdentity && sameGen
                    ? provider.StatusCode
                    : ResourceWriteTools.DescribeProposeDenied(preVerdict);
                var message = code == "PROVIDER_STOPPED"
                    ? (provider?.HasWorker == true ? "提供该资料的应用后台程序暂不可用，无法提议写入。" : "提供该资料的应用页面尚未打开，无法提议写入。")
                    : ResourceWriteTools.DescribeProposeChinese(preVerdict);
                return (Wire.Text(new ResourceWriteToolFailure(false, false, code, message)), [], true);
            }

            itemId = op == ResourceWriteOp.Create
                ? (string.IsNullOrWhiteSpace(args.ItemId) ? "nt_" + Wire.Id()[..16] : args.ItemId!)
                : args.ItemId!;
            proposedDigest = ResourceWriteTools.ContentDigest(args.Title, args.Body);
            proposerLabel = $"{job.Executor} · {job.Snapshot.Label}";
            linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (resourceWriteSync)
            {
                if (candidate!.Revoked || Now >= candidate.Meta.Until)
                {
                    linked.Dispose();
                    return (Wire.Text(new ResourceWriteToolFailure(false, false, "REVOKED", "写入授权已撤回，提议已取消。")), [], true);
                }
                candidate.InFlightProposes.Add(linked);
            }
        }

        bool StillAllowed()
        {
            if (closed || linked.IsCancellationRequested || candidate!.Revoked || Now >= candidate.Meta.Until) return false;
            var p = LiveWriteProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            return candidate.Matches(p) && p?.Usable == true &&
                candidate.Provenance.SessionId == job.Session.Id && job.Executor == candidate.Meta.Executor;
        }

        try
        {
            // Step 1: Provider validates target & expectedDigest via longe.resource.write@1 propose (NEVER writes).
            var propRes = await bridge.ProposeWriteAsync(
                provider!.AppKey, provider.AppGeneration, args.ContainerId, itemId, args.Mode,
                args.ExpectedDigest ?? "", args.Title, proposedDigest, proposedBytes, StillAllowed, linked.Token)
                .ConfigureAwait(false);
            if (!StillAllowed())
                return (Wire.Text(new ResourceWriteToolFailure(false, false, "REVOKED", "写入授权在提议期间已撤回或代次已变化，未生成差异卡。")), [], true);

            if (!propRes.Ok)
            {
                var verdict = propRes.Code switch
                {
                    "DELETE_FORBIDDEN" => ResourceWriteProposeVerdict.DenyDelete,
                    "PAYLOAD_TOO_LARGE" => ResourceWriteProposeVerdict.DenySizeLimit,
                    "DIGEST_MISMATCH" => ResourceWriteProposeVerdict.DenyStaleDigest,
                    _ => ResourceWriteProposeVerdict.ShowCard
                };
                var code = verdict != ResourceWriteProposeVerdict.ShowCard
                    ? ResourceWriteTools.DescribeProposeDenied(verdict)
                    : propRes.Code;
                var msg = !string.IsNullOrWhiteSpace(propRes.Detail)
                    ? propRes.Detail!
                    : (verdict != ResourceWriteProposeVerdict.ShowCard ? ResourceWriteTools.DescribeProposeChinese(verdict) : "提供方拒绝了本次修改提议。");
                return (Wire.Text(new ResourceWriteToolFailure(false, false, code, msg)), [], true);
            }

            // Step 2: Host fetches authoritative verbatim before-content directly from provider (NEVER trusts Agent!).
            string beforeTitle = "", beforeBody = "", beforeDigest = "";
            string containerName = propRes.Container?.Name ?? candidate!.Meta.ResourceLabel;
            if (op == ResourceWriteOp.Update)
            {
                var current = await bridge.ReadItemAsync(
                    provider.AppKey, provider.AppGeneration, args.ContainerId, itemId, StillAllowed, linked.Token)
                    .ConfigureAwait(false);
                if (!StillAllowed())
                    return (Wire.Text(new ResourceWriteToolFailure(false, false, "REVOKED", "写入授权在核对原文期间已撤回或代次已变化，未生成差异卡。")), [], true);
                if (current.Item == null || current.Item.Id != itemId)
                    return (Wire.Text(new ResourceWriteToolFailure(false, false, "NOT_FOUND", "宿主向提供方核对改前原文时未找到该条目。")), [], true);
                if (current.Item.Truncated)
                    return (Wire.Text(new ResourceWriteToolFailure(false, false, "LIMIT:PAYLOAD_TOO_LARGE", "原条目正文过长，当前只读读取已截断，暂不能生成完整差异卡。")), [], true);
                if (!string.Equals(current.Digest, args.ExpectedDigest, StringComparison.Ordinal) ||
                    !string.Equals(current.Digest, propRes.CurrentDigest, StringComparison.Ordinal))
                    return (Wire.Text(new ResourceWriteToolFailure(false, false,
                        ResourceWriteTools.DescribeProposeDenied(ResourceWriteProposeVerdict.DenyStaleDigest),
                        ResourceWriteTools.DescribeProposeChinese(ResourceWriteProposeVerdict.DenyStaleDigest))), [], true);
                beforeTitle = current.Item.Title;
                beforeBody = current.Item.Body ?? "";
                beforeDigest = current.Digest;
                if (current.Container?.Name is { Length: > 0 } cn) containerName = cn;
                if (beforeTitle == args.Title && beforeBody == args.Body)
                    return (Wire.Text(new ResourceWriteToolFailure(false, false, "NO_CHANGE", "改后内容与原文完全一致，无需生成差异卡。")), [], true);
            }

            // Step 3: Re-verify grant, generation, same-volume merging (R-18), and 10-card limit atomically under sync lock BEFORE staging card!
            lock (sync)
            {
                if (!StillAllowed())
                    return (Wire.Text(new ResourceWriteToolFailure(false, false, "REVOKED", "写入授权已撤回或代次已变化，迟到提议未生成差异卡。")), [], true);
                Check(job, files: false);
                var existingPending = op == ResourceWriteOp.Update
                    ? FindPendingUpdateCardForItem(job.Session.Id, job.Id, args.ContainerId, itemId, beforeDigest)
                    : null;
                var underPendingNow = existingPending != null || CountPendingCards(job.Session.Id, job.Id) < ResourceWritePolicy.MaxPendingCardsPerTurn;
                var finalVerdict = ResourceWritePolicy.EvaluatePropose(
                    ResourceGrantKind.WriteGrant, !candidate!.Revoked && Now < candidate.Meta.Until, op,
                    args.ContainerId == candidate.Meta.ResourceId,
                    job.Executor == candidate.Meta.Executor && job.Executor == "longe",
                    bindingsOk: true, withinSize, underPendingNow, baseDigestOk: true);
                if (finalVerdict != ResourceWriteProposeVerdict.ShowCard)
                {
                    return (Wire.Text(new ResourceWriteToolFailure(false, false,
                        ResourceWriteTools.DescribeProposeDenied(finalVerdict),
                        ResourceWriteTools.DescribeProposeChinese(finalVerdict))), [], true);
                }

                // M15 #339 Part 1, Shiye R-18: merge multiple same-turn edits to the same container/volume into ONE diff card.
                if (existingPending != null)
                {
                    var mergedBody = ResourceWriteTools.MergeSameItemBody(existingPending.BeforeBody, existingPending.AfterBody, args.Body);
                    var mergedTitle = !string.Equals(args.Title, beforeTitle, StringComparison.Ordinal) ? args.Title : existingPending.AfterTitle;
                    var mergedBytes = Encoding.UTF8.GetByteCount(mergedBody);
                    var mergeVerdict = ResourceWritePolicy.MergeVolumeDiffCard(
                        sameTurn: existingPending.TaskId == job.Id,
                        sameContainer: existingPending.ContainerId == args.ContainerId,
                        sameItem: existingPending.ItemId == itemId,
                        existingPending: existingPending.Status == ResourceWriteCardStatus.Pending,
                        baseDigestMatches: string.Equals(existingPending.BeforeDigest, beforeDigest, StringComparison.Ordinal),
                        mergedWithinSize: mergedBytes <= ResourceWritePolicy.MaxWriteBytes);
                    if (mergeVerdict == ResourceWriteMergeCardVerdict.DenySizeLimit)
                    {
                        return (Wire.Text(new ResourceWriteToolFailure(false, false,
                            ResourceWriteTools.DescribeProposeDenied(ResourceWriteProposeVerdict.DenySizeLimit),
                            ResourceWriteTools.DescribeProposeChinese(ResourceWriteProposeVerdict.DenySizeLimit))), [], true);
                    }
                    if (mergeVerdict == ResourceWriteMergeCardVerdict.MergeIntoExistingCard)
                    {
                        if (beforeTitle == mergedTitle && beforeBody == mergedBody)
                            return (Wire.Text(new ResourceWriteToolFailure(false, false, "NO_CHANGE", "合并后的内容与原文完全一致，无需更新差异卡。")), [], true);
                        var mergedDigest = ResourceWriteTools.ContentDigest(mergedTitle, mergedBody);
                        var mergedDiff = LineDiff.Compare(beforeBody, mergedBody);
                        var (_, mAfterChars, mCharDelta, mChangeRatio, mMajorChange) =
                            ResourceWriteTools.ComputeChangeMetrics(args.Mode, beforeBody, mergedBody, mergedDiff);
                        lock (resourceWriteSync)
                        {
                            existingPending.AfterTitle = mergedTitle;
                            existingPending.AfterBody = mergedBody;
                            existingPending.AfterChars = mAfterChars;
                            existingPending.CharDelta = mCharDelta;
                            existingPending.ChangeRatio = mChangeRatio;
                            existingPending.MajorChange = mMajorChange;
                            existingPending.Change = mergedDiff;
                            existingPending.ProposedDigest = mergedDigest;
                            existingPending.MergedEdits++;
                            existingPending.Message = $"已将本卷 {existingPending.MergedEdits} 次提议合并为一张差异卡，等待用户在受信差异卡中确认。";
                        }
                        log.Append(job.Session, new Note("resourceWriteProposed",
                            $"已合并本卷第 {existingPending.MergedEdits} 次提议：{candidate.Meta.AppName} / {containerName} / {mergedTitle}（{itemId}），待用户确认",
                            job.Id, Step: stepKey, Code: ResourceWritePolicy.ToolName,
                            Generation: binding.Generation, ResourceWriteCard: existingPending.ToMeta()));
                        var mergedStamp = new SourceStamp(
                            Wire.Digest(new ResourceIdentityDigest(candidate.Meta.AppIdentity, $"{args.ContainerId}/{itemId}"))[..32],
                            $"{candidate.Meta.AppName} · {containerName} / {mergedTitle} ({itemId})",
                            mergedDigest, false, false);
                        var mergedPayload = Wire.Text(new ResourceWriteToolSuccess(
                            true, "pending_user_acceptance", false, existingPending.CardId, args.ContainerId, itemId,
                            args.Mode, beforeDigest, mergedDigest,
                            $"已将本卷修改合并进同一张待决差异卡（共合并 {existingPending.MergedEdits} 次提议），等待用户在宿主受信界面点击「接受并写入」。尚未落盘，不得声称已修改。"));
                        if (!job.Session.Incognito)
                            bridge.RecordAppTouch(candidate.Meta.AppIdentity, candidate.Meta.InterfaceId, args.ContainerId);
                        return (mergedPayload, [mergedStamp], false);
                    }
                }

                var diff = op == ResourceWriteOp.Update ? LineDiff.Compare(beforeBody, args.Body) : null;
                var (beforeChars, afterChars, charDelta, changeRatio, majorChange) =
                    ResourceWriteTools.ComputeChangeMetrics(args.Mode, beforeBody, args.Body, diff);
                var cardId = "rw_" + Wire.Id()[..16];
                var card = new LiveResourceWriteCard
                {
                    CardId = cardId,
                    SessionId = job.Session.Id,
                    TaskId = job.Id,
                    Step = stepKey,
                    GrantId = candidate.Meta.GrantId,
                    Proposer = proposerLabel,
                    AppKey = candidate.Meta.AppKey,
                    AppIdentity = candidate.Meta.AppIdentity,
                    AppName = candidate.Meta.AppName,
                    AppPublisher = candidate.Meta.AppPublisher,
                    AppGeneration = candidate.Meta.AppGeneration,
                    ProviderDigest = candidate.Meta.ProviderDigest,
                    ContainerId = args.ContainerId,
                    ContainerName = containerName,
                    ItemId = itemId,
                    Mode = args.Mode,
                    BeforeTitle = beforeTitle,
                    AfterTitle = args.Title,
                    BeforeBody = beforeBody,
                    AfterBody = args.Body,
                    BeforeChars = beforeChars,
                    AfterChars = afterChars,
                    CharDelta = charDelta,
                    ChangeRatio = changeRatio,
                    MajorChange = majorChange,
                    Change = diff,
                    BeforeDigest = beforeDigest,
                    ProposedDigest = proposedDigest,
                    Executor = job.Executor,
                    Status = ResourceWriteCardStatus.Pending,
                    Decision = "pending",
                    Message = "等待用户在受信差异卡中确认。"
                };
                lock (resourceWriteSync)
                {
                    if (!resourceWriteCards.TryGetValue(job.Session.Id, out var list))
                        resourceWriteCards[job.Session.Id] = list = [];
                    list.Add(card);
                }

                var verb = op == ResourceWriteOp.Create ? "提议新增条目" : "提议修改条目";
                log.Append(job.Session, new Note("resourceWriteProposed",
                    $"{verb}：{candidate.Meta.AppName} / {containerName} / {args.Title}（{itemId}），待用户确认",
                    job.Id, Step: stepKey, Code: ResourceWritePolicy.ToolName,
                    Generation: binding.Generation, ResourceWriteCard: card.ToMeta()));

                var stamp = new SourceStamp(
                    Wire.Digest(new ResourceIdentityDigest(candidate.Meta.AppIdentity, $"{args.ContainerId}/{itemId}"))[..32],
                    $"{candidate.Meta.AppName} · {containerName} / {args.Title} ({itemId})",
                    proposedDigest, false, false);
                var payload = Wire.Text(new ResourceWriteToolSuccess(
                    true, "pending_user_acceptance", false, cardId, args.ContainerId, itemId,
                    args.Mode, beforeDigest, proposedDigest,
                    "已生成待决差异卡，等待用户在宿主受信界面逐次点击「接受并写入」。尚未落盘，不得声称已修改。"));
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(candidate.Meta.AppIdentity, candidate.Meta.InterfaceId, args.ContainerId);
                return (payload, [stamp], false);
            }
        }
        catch (DeskError err)
        {
            var msg = err.Code is "WIRING_ENDED" or "REVOKED"
                ? "写入授权或应用代次在提议期间已变化，未生成差异卡。"
                : err.Code == "PROVIDER_STOPPED"
                    ? (provider?.HasWorker == true ? "提供方后台程序暂不可用，无法提议写入。" : "提供方页面未打开，无法提议写入。")
                    : $"提议失败（{err.Code}）。";
            return (Wire.Text(new ResourceWriteToolFailure(false, false, err.Code, msg)), [], true);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceWriteToolFailure(false, false, "REVOKED", "写入授权已撤回，迟到提议未生成差异卡。")), [], true);
        }
        finally
        {
            lock (resourceWriteSync) candidate!.InFlightProposes.Remove(linked);
            linked.Dispose();
        }
    }

    // M15 #338, R-14 / R-15. Trusted Host UI owner decision on a pending diff card (runs outside slot.Gate).
    private async Task<ResourceWriteDecideReply> ResourceWriteDecideAsync(ResourceWriteDecideInput input, CancellationToken token)
    {
        LiveResourceWriteCard card;
        LiveResourceWriteGrant? grant;
        ExternalResourceProvider? provider;
        IExternalResourceBridge bridge;
        AccessMode sessionMode;

        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(input.Session);
            if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
            sessionMode = s.Mode;
            lock (resourceWriteSync)
            {
                if (!resourceWriteCards.TryGetValue(s.Id, out var list) ||
                    list.FirstOrDefault(c => c.CardId == input.CardId) is not { } found)
                    throw new DeskError("NOT_FOUND");
                card = found;
                if (card.Busy) throw new DeskError("BUSY");
                if (card.Status != ResourceWriteCardStatus.Pending)
                    throw new DeskError("STALE");
                // R-18: a later proposal in the same turn may have changed this card while it was open. Consent covers
                // only the text that was on screen, so accepting must name it; the card itself stays pending.
                if (input.Accept && !string.Equals(input.ProposedDigest, card.ProposedDigest, StringComparison.Ordinal))
                    return new ResourceWriteDecideReply(false, "pending", "CHANGED",
                        "你查看期间，这张差异卡又合并了新的修改，尚未写入。请核对下面的最新内容后再决定。", card.ToSummary());
                if (!input.Accept)
                {
                    card.Status = ResourceWriteCardStatus.Rejected;
                    card.Decision = "rejected";
                    card.Code = "REJECTED";
                    card.Message = "已拒绝，原文逐字不变。";
                }
                else
                {
                    binding.Space.RequireChange();
                    card.Busy = true;
                }
            }
            if (!input.Accept)
            {
                if (binding.Space.AllowsChange)
                {
                    log.Append(s, new Note("resourceWriteRejected",
                        $"已拒绝写入提议（原文未变）：{card.AppName} / {card.ContainerName} / {card.AfterTitle}（{card.ItemId}）",
                        card.TaskId, Step: card.Step, Code: "REJECTED",
                        Generation: binding.Generation, ResourceWriteCard: card.ToMeta()));
                }
                return new ResourceWriteDecideReply(true, "rejected", "REJECTED", "已拒绝，原文逐字不变。", card.ToSummary());
            }

            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            grant = LatestResourceWriteGrant(s);
            provider = grant == null ? null : LiveWriteProviderFor(grant.Meta.AppIdentity, grant.Meta.AppKey);
        }

        try
        {
            // Step 1: Verify grant still valid & same generation before probing provider.
            bool GrantAndGenValid(Conversation s, LiveResourceWriteGrant? g, ExternalResourceProvider? p) =>
                !s.Archived && !s.ReadOnly && g != null && !g.Revoked && g.Meta.GrantId == card.GrantId &&
                g.Ledger.State == GrantState.Approved && Now < g.Meta.Until &&
                g.Matches(p) && p?.Usable == true && p.AppGeneration == card.AppGeneration &&
                p.ProviderDigest == card.ProviderDigest && g.Meta.Executor == card.Executor &&
                s.Executor == card.Executor;

            bool initialValid;
            lock (sync)
            {
                var s = log.Read(input.Session);
                initialValid = GrantAndGenValid(s, grant, provider);
            }
            if (!initialValid)
            {
                return FinishVoided(input.Session, card, "STALE", "写入授权已撤回、已过期或应用代次已变化，本次提议已作废，请重新申请授权。");
            }

            bool StillAllowed()
            {
                if (closed || token.IsCancellationRequested || grant!.Revoked || Now >= grant.Meta.Until) return false;
                var p = LiveWriteProviderFor(card.AppIdentity, card.AppKey);
                return grant.Matches(p) && p?.Usable == true && p.AppGeneration == card.AppGeneration;
            }

            // Step 2: Re-verify fresh digest from provider BEFORE issuing one-time apply receipt!
            var fresh = await bridge.ReadItemAsync(
                card.AppKey, card.AppGeneration, card.ContainerId, card.ItemId, StillAllowed, token)
                .ConfigureAwait(false);
            var op = ResourceWriteTools.ParseOp(card.Mode);
            var digestStillMatches = op == ResourceWriteOp.Update
                ? fresh.Item != null && string.Equals(fresh.Digest, card.BeforeDigest, StringComparison.Ordinal)
                : fresh.Item == null;

            string receiptId;
            lock (sync)
            {
                var s = log.Read(input.Session);
                var currentGrant = LatestResourceWriteGrant(s);
                var currentProvider = currentGrant == null ? null : LiveWriteProviderFor(currentGrant.Meta.AppIdentity, currentGrant.Meta.AppKey);
                var grantStillValid = GrantAndGenValid(s, currentGrant, currentProvider);
                var sameGen = currentProvider != null && currentProvider.AppGeneration == card.AppGeneration;

                var acceptVerdict = ResourceWritePolicy.EvaluateAccept(
                    ResourceWriteActor.User, sessionMode, card.Status, grantStillValid, sameGen, digestStillMatches);
                if (acceptVerdict != ResourceWriteAcceptVerdict.IssueReceipt)
                {
                    var (code, msg) = acceptVerdict switch
                    {
                        ResourceWriteAcceptVerdict.DenyDigestDrift => (
                            "DIGEST_MISMATCH",
                            op == ResourceWriteOp.Update
                                ? "该条目在提出修改后已被修改（摘要已变化），本次提议已作废，请让 Agent 重新读取后再提议。"
                                : "目标条目编号已存在，本次新增提议已作废，请让 Agent 重新提议。"),
                        ResourceWriteAcceptVerdict.DenyGrantInvalid => (
                            "STALE",
                            "写入授权已失效或应用代次已变化，本次提议已作废，请重新申请写入授权。"),
                        _ => ("STALE", "该差异卡状态已变化，无法接受。")
                    };
                    return FinishVoidedLocked(s, card, code, msg);
                }

                // Step 3: Issue strictly single-use apply receipt & mark accepted/spent BEFORE calling provider apply!
                var receiptFresh = !card.ReceiptSpent && card.ReceiptId == null;
                card.Status = ResourceWriteCardStatus.Accepted;
                card.Decision = "accepted";
                var applyCheck = ResourceWritePolicy.EvaluateApply(
                    card.Status, op, receiptFresh, grantStillValid, sameGen,
                    oldDigestMatches: true, appliedContentMatches: true);
                if (applyCheck != ResourceWriteApplyVerdict.CommitWrite)
                {
                    card.Status = ResourceWriteCardStatus.Voided;
                    card.Decision = "voided";
                    throw new DeskError("STALE");
                }
                receiptId = "rcpt_" + Wire.Id()[..16];
                card.ReceiptId = receiptId;
                card.ReceiptSpent = true;
                card.Code = "ISSUING";
                card.Message = "用户已接受，正在原子落盘…";
                log.Append(s, new Note("resourceWriteAccepted",
                    $"用户已接受写入差异，签发一次性回执 {receiptId}：{card.AppName} / {card.ContainerName} / {card.AfterTitle}（{card.ItemId}）",
                    card.TaskId, Step: card.Step, Code: receiptId,
                    Generation: binding.Generation, ResourceWriteCard: card.ToMeta()));
            }

            // Step 4: Call provider apply with one-time receipt & proposedDigest (outside sync lock).
            ExternalResourceWriteApplyResult applyRes;
            try
            {
                applyRes = await bridge.ApplyWriteAsync(
                    card.AppKey, card.AppGeneration, card.ContainerId, card.ItemId, card.Mode,
                    card.BeforeDigest, card.ProposedDigest, receiptId, card.AfterTitle, card.AfterBody,
                    StillAllowed, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DeskError or IOException or TimeoutException or OperationCanceledException)
            {
                // Unknown outcome (timeout, worker killed mid-write, transport interrupted):
                // NEVER auto-retry, NEVER show as accepted/applied!
                return FinishUnknown(input.Session, card,
                    "写入结果不明（提供方中断或超时），未自动重试，亦未标为已接受。请待应用恢复后点击「核对最新摘要」确认当前磁盘内容。");
            }

            if (!applyRes.Ok)
            {
                var isDrift = applyRes.Code is "DIGEST_MISMATCH" or "CONFLICT";
                var msg = !string.IsNullOrWhiteSpace(applyRes.Detail)
                    ? applyRes.Detail!
                    : (isDrift ? "写入时提供方检测到条目摘要已变化，已拒绝覆盖，请让 Agent 重新读取。" : $"提供方拒绝落盘（{applyRes.Code}）。");
                return FinishVoided(input.Session, card, applyRes.Code, msg);
            }

            // Step 5: Verify returned content digest AND independently verify persisted content via readItem!
            var returnedDigestMatches = string.Equals(applyRes.ContentDigest, card.ProposedDigest, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(applyRes.NewDigest) &&
                (applyRes.Item == null || applyRes.Item.Id == card.ItemId);

            var diskVerified = returnedDigestMatches;
            if (diskVerified)
            {
                try
                {
                    var verifyRead = await bridge.ReadItemAsync(
                        card.AppKey, card.AppGeneration, card.ContainerId, card.ItemId, StillAllowed, token)
                        .ConfigureAwait(false);
                    if (verifyRead.Item == null || verifyRead.Item.Id != card.ItemId)
                    {
                        diskVerified = false;
                    }
                    else
                    {
                        var actualContentDigest = !verifyRead.Item.Truncated
                            ? ResourceWriteTools.ContentDigest(verifyRead.Item.Title, verifyRead.Item.Body ?? "")
                            : (verifyRead.Item.ContentDigest ?? "");
                        diskVerified = string.Equals(actualContentDigest, card.ProposedDigest, StringComparison.Ordinal) &&
                            string.Equals(verifyRead.Digest, applyRes.NewDigest, StringComparison.Ordinal);
                    }
                }
                catch (Exception ex) when (ex is DeskError or IOException or TimeoutException or OperationCanceledException)
                {
                    return FinishUnknown(input.Session, card,
                        "落盘后复核摘要时提供方中断，结果不明。未自动重试，请点击「核对最新摘要」确认。");
                }
            }

            var finalApplyVerdict = ResourceWritePolicy.EvaluateApply(
                ResourceWriteCardStatus.Accepted, op, receiptFresh: true, grantStillValid: true,
                sameGeneration: true, oldDigestMatches: true, appliedContentMatches: diskVerified);
            if (finalApplyVerdict != ResourceWriteApplyVerdict.CommitWrite)
            {
                return FinishVoided(input.Session, card, "CONTENT_MISMATCH",
                    "落盘校验失败：提供方写入的内容摘要与用户接受的内容不一致。");
            }

            lock (sync)
            {
                var s = log.Read(input.Session);
                card.Status = ResourceWriteCardStatus.Applied;
                card.Decision = "accepted";
                card.NewDigest = applyRes.NewDigest;
                card.ReconciledState = "applied";
                card.Code = "OK";
                card.Message = $"已接受并原子落盘，新摘要 {ShortDigest(applyRes.NewDigest)}。";
                log.Append(s, new Note("resourceWriteApplied",
                    $"已写入 {card.AppName} / {card.ContainerName} / {card.AfterTitle}（{card.ItemId}，新摘要 {ShortDigest(applyRes.NewDigest)}）",
                    card.TaskId, Step: card.Step, Code: "OK",
                    Generation: binding.Generation, ResourceWriteCard: card.ToMeta()));
                return new ResourceWriteDecideReply(true, "applied", "OK", card.Message, card.ToSummary());
            }
        }
        finally
        {
            lock (resourceWriteSync) card.Busy = false;
            NotifyPendingWriteWaiters(input.Session, card.ContainerId);
        }
    }

    public async Task<object> ResourceWriteDecideHostAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<ResourceWriteDecideInput>();
        var response = await ResourceWriteDecideAsync(req, token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(response, AgentJsonContext.Strict.ResourceWriteDecideReply);
    }

    // M15 #338, R-15. Reconcile an outcome_unknown write card by reading the latest authoritative digest
    // from the provider (NEVER retries apply!).
    private async Task<ResourceWriteReconcileReply> ResourceWriteReconcileAsync(ResourceWriteReconcileInput input, CancellationToken token)
    {
        LiveResourceWriteCard? liveCard = null;
        ResourceWriteCardMeta? persistedMeta = null;
        IExternalResourceBridge bridge;
        ExternalResourceProvider? provider;

        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(input.Session);
            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            lock (resourceWriteSync)
            {
                if (resourceWriteCards.TryGetValue(s.Id, out var list))
                    liveCard = list.FirstOrDefault(c => c.CardId == input.CardId);
                if (liveCard != null)
                {
                    if (liveCard.Busy) throw new DeskError("BUSY");
                    if (liveCard.Status != ResourceWriteCardStatus.OutcomeUnknown)
                        throw new DeskError("STALE");
                    liveCard.Busy = true;
                }
            }
            if (liveCard == null)
            {
                persistedMeta = s.OwnEvents.LastOrDefault(e => e.Item.ResourceWriteCard?.CardId == input.CardId)?.Item.ResourceWriteCard
                    ?? throw new DeskError("NOT_FOUND");
                persistedMeta = WithoutLiveCard(persistedMeta);
                if (persistedMeta.Status != "outcome_unknown") throw new DeskError("STALE");
            }
            var appIdentity = liveCard?.AppIdentity ?? persistedMeta!.AppIdentity;
            var appKey = liveCard?.AppKey ?? persistedMeta!.AppKey;
            provider = LiveProviderFor(appIdentity, appKey);
        }

        try
        {
            var containerId = liveCard?.ContainerId ?? persistedMeta!.ContainerId;
            var itemId = liveCard?.ItemId ?? persistedMeta!.ItemId;
            var mode = liveCard?.Mode ?? persistedMeta!.Mode;
            var beforeDigest = liveCard?.BeforeDigest ?? persistedMeta!.BeforeDigest;
            var proposedDigest = liveCard?.ProposedDigest ?? persistedMeta!.ProposedDigest;

            bool probeSucceeded = false, matchesProposed = false, matchesBefore = false;
            string? observedDigest = null;
            if (provider is { Usable: true })
            {
                try
                {
                    var latest = await bridge.ReadItemAsync(
                        provider.AppKey, provider.AppGeneration, containerId, itemId, null, token)
                        .ConfigureAwait(false);
                    probeSucceeded = true;
                    if (latest.Item == null)
                    {
                        matchesProposed = false;
                        matchesBefore = mode == "create";
                    }
                    else
                    {
                        observedDigest = latest.Digest;
                        var actualContentDigest = !latest.Item.Truncated
                            ? ResourceWriteTools.ContentDigest(latest.Item.Title, latest.Item.Body ?? "")
                            : (latest.Item.ContentDigest ?? "");
                        matchesProposed = string.Equals(actualContentDigest, proposedDigest, StringComparison.Ordinal) &&
                            (mode == "create" || !string.Equals(latest.Digest, beforeDigest, StringComparison.Ordinal));
                        matchesBefore = mode == "update" && string.Equals(latest.Digest, beforeDigest, StringComparison.Ordinal);
                    }
                }
                catch (Exception ex) when (ex is DeskError or IOException or TimeoutException or OperationCanceledException)
                {
                    probeSucceeded = false;
                }
            }

            var outcome = ResourceWritePolicy.ReconcileUnknown(probeSucceeded, matchesProposed, matchesBefore);
            lock (sync)
            {
                var s = log.Read(input.Session);
                var (nextStatus, reconciledState, code, msg, outcomeName) = outcome switch
                {
                    ResourceWriteReconcileOutcome.ConfirmedApplied => (
                        ResourceWriteCardStatus.Applied, "applied", "RECONCILED_APPLIED",
                        $"已核对最新摘要：改动已落盘（新文，摘要 {ShortDigest(observedDigest ?? "")}）。", "confirmed_applied"),
                    ResourceWriteReconcileOutcome.ConfirmedUnchanged => (
                        ResourceWriteCardStatus.Voided, "unchanged", "RECONCILED_UNCHANGED",
                        "已核对最新摘要：改动未落盘，磁盘内容仍为旧文（未自动重试）。", "confirmed_unchanged"),
                    ResourceWriteReconcileOutcome.DriftedOther => (
                        ResourceWriteCardStatus.Voided, "drifted", "RECONCILED_DRIFTED",
                        $"已核对最新摘要：条目当前既非旧文也非本次提议的新文（当前摘要 {ShortDigest(observedDigest ?? "")}），可能已被其他修改覆盖。", "drifted_other"),
                    _ => (
                        ResourceWriteCardStatus.OutcomeUnknown, "unknown", "OUTCOME_UNKNOWN",
                        "仍无法向提供方核对最新摘要，请待应用恢复后再试（未自动重试）。", "still_unknown")
                };

                ResourceWriteCardMeta nextMeta;
                ResourceWriteCardSummaryView summary;
                if (liveCard != null)
                {
                    liveCard.Status = nextStatus;
                    liveCard.Decision = nextStatus == ResourceWriteCardStatus.Applied ? "accepted" :
                        nextStatus == ResourceWriteCardStatus.OutcomeUnknown ? "unknown" : "voided";
                    if (nextStatus == ResourceWriteCardStatus.Applied && !string.IsNullOrEmpty(observedDigest))
                        liveCard.NewDigest = observedDigest;
                    liveCard.ReconciledState = reconciledState;
                    liveCard.Code = code;
                    liveCard.Message = msg;
                    nextMeta = liveCard.ToMeta();
                    summary = liveCard.ToSummary();
                }
                else
                {
                    var stName = ResourceWriteTools.StatusName(nextStatus);
                    var dec = nextStatus == ResourceWriteCardStatus.Applied ? "accepted" :
                        nextStatus == ResourceWriteCardStatus.OutcomeUnknown ? "unknown" : "voided";
                    nextMeta = persistedMeta! with
                    {
                        Status = stName,
                        Decision = dec,
                        NewDigest = nextStatus == ResourceWriteCardStatus.Applied ? observedDigest : persistedMeta.NewDigest,
                        ReconciledState = reconciledState,
                        Code = code,
                        Message = msg
                    };
                    summary = new ResourceWriteCardSummaryView(
                        nextMeta.CardId, nextMeta.TaskId, nextMeta.Proposer, nextMeta.AppName, nextMeta.AppIdentity,
                        nextMeta.AppPublisher, nextMeta.AppGeneration, nextMeta.ContainerId, nextMeta.ContainerName,
                        nextMeta.ItemId, nextMeta.Mode, nextMeta.BeforeTitle, nextMeta.AfterTitle,
                        nextMeta.BeforeChars, nextMeta.AfterChars, nextMeta.CharDelta, nextMeta.MajorChange,
                        nextMeta.BeforeDigest, nextMeta.ProposedDigest, nextMeta.NewDigest, nextMeta.ReceiptId,
                        stName, dec, nextStatus == ResourceWriteCardStatus.Applied, reconciledState, code, msg,
                        Math.Max(1, nextMeta.MergedEdits));
                }

                if (binding.Space.AllowsChange && !s.ReadOnly)
                {
                    log.Append(s, new Note("resourceWriteReconciled", msg, nextMeta.TaskId,
                        Step: nextMeta.Step, Code: code, Generation: binding.Generation,
                        ResourceWriteCard: nextMeta));
                }
                return new ResourceWriteReconcileReply(outcome != ResourceWriteReconcileOutcome.StillUnknown,
                    outcomeName, ResourceWriteTools.StatusName(nextStatus), code, msg, summary);
            }
        }
        finally
        {
            if (liveCard != null)
                lock (resourceWriteSync) liveCard.Busy = false;
        }
    }

    public async Task<object> ResourceWriteReconcileHostAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<ResourceWriteReconcileInput>();
        var response = await ResourceWriteReconcileAsync(req, token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(response, AgentJsonContext.Strict.ResourceWriteReconcileReply);
    }

    private ResourceWriteDecideReply FinishVoided(string sessionId, LiveResourceWriteCard card, string code, string message)
    {
        lock (sync) return FinishVoidedLocked(log.Read(sessionId), card, code, message);
    }

    private ResourceWriteDecideReply FinishVoidedLocked(Conversation s, LiveResourceWriteCard card, string code, string message)
    {
        card.Status = ResourceWriteCardStatus.Voided;
        card.Decision = "voided";
        card.Code = code;
        card.Message = message;
        if (binding.Space.AllowsChange && !s.ReadOnly)
        {
            log.Append(s, new Note("resourceWriteVoided", message, card.TaskId,
                Step: card.Step, Code: code, Generation: binding.Generation,
                ResourceWriteCard: card.ToMeta()));
        }
        return new ResourceWriteDecideReply(false, "voided", code, message, card.ToSummary());
    }

    private ResourceWriteDecideReply FinishUnknown(string sessionId, LiveResourceWriteCard card, string message)
    {
        lock (sync)
        {
            var s = log.Read(sessionId);
            card.Status = ResourceWriteCardStatus.OutcomeUnknown;
            card.Decision = "unknown";
            card.ReconciledState = "unknown";
            card.Code = "OUTCOME_UNKNOWN";
            card.Message = message;
            if (binding.Space.AllowsChange && !s.ReadOnly)
            {
                log.Append(s, new Note("resourceWriteUnknown", message, card.TaskId,
                    Step: card.Step, Code: "OUTCOME_UNKNOWN", Generation: binding.Generation,
                    ResourceWriteCard: card.ToMeta()));
            }
            return new ResourceWriteDecideReply(false, "outcome_unknown", "OUTCOME_UNKNOWN", message, card.ToSummary());
        }
    }

    private static string ShortDigest(string digest) =>
        digest.Length > 12 ? digest[..12] : digest;
}
