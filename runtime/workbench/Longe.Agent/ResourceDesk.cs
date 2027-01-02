using System.Text.Json;
using Longe.Agent.Core.Ports;

namespace Longe.Agent;

// M6 #136, D-68, D-71 seventh point, D-105.
// App-agnostic single-resource read-only grant management on AgentDesk:
// - Trusted Host UI lists wired providers and containers (listContainers never exposed to Agent/iframe).
// - Confirming issues a #62 AuthorizationProvenance one-time receipt bound to
//   (sessionId, appIdentity, appGeneration, resourceId, "read", executor, interfaceId, providerDigest).
// - Executing transitions Approved -> Consumed at most once and re-verifies revocation & generation
//   on delivery so late provider answers are never delivered.
public sealed partial class AgentDesk
{
    private sealed class LiveResourceGrant(
        ResourceGrantMeta meta,
        AuthorizationProvenance provenance,
        GrantLedger ledger,
        IExternalResourceBridge bridge)
    {
        internal ResourceGrantMeta Meta { get; private set; } = meta;
        internal AuthorizationProvenance Provenance { get; private set; } = provenance;
        internal GrantLedger Ledger { get; } = ledger;
        internal volatile bool Revoked;
        internal bool Matches(ExternalResourceProvider? p) => p != null &&
            p.AppKey == Meta.AppKey && p.AppIdentity == Meta.AppIdentity &&
            p.AppGeneration == Meta.AppGeneration && p.InterfaceId == Meta.InterfaceId &&
            p.ProviderDigest == Meta.ProviderDigest && !bridge.IsContainerBlocked(Meta.AppIdentity, Meta.ResourceId);
        internal CancellationTokenSource? InFlight { get; set; }

        internal void MarkRevoked(long seq, DateTimeOffset _now)
        {
            Revoked = true;
            Ledger.TryApply(GrantAction.Revoke, seq, Provenance);
            Provenance = Ledger.Provenance ?? Provenance;
            Meta = Meta with { State = "revoked" };
            try { InFlight?.Cancel(); } catch (ObjectDisposedException) { }
        }

        internal void MarkConsumed(long seq)
        {
            if (!Ledger.TryApply(GrantAction.Consume, seq, Provenance)) throw new DeskError("REVOKED");
            Provenance = Ledger.Provenance ?? Provenance;
            Meta = Meta with { State = "consumed" };
        }
    }

    private readonly Dictionary<string, List<LiveResourceGrant>> resourceGrants = new(StringComparer.Ordinal);
    private readonly object resourceSync = new();

    // Host-only, in memory. Never accept a caller-provided label or an unlisted resource identifier.
    private sealed record ResourceChoice(string SessionId, string Stamp, DateTimeOffset Until,
        Dictionary<string, string> Labels);
    private readonly Dictionary<string, ResourceChoice> resourceChoices = new(StringComparer.Ordinal);

    private void ForgetChoices(string sessionId)
    {
        foreach (var key in resourceChoices.Where(x => x.Value.SessionId == sessionId).Select(x => x.Key).ToArray())
            resourceChoices.Remove(key);
    }

    private string ChoiceStamp(Conversation s, ExternalResourceProvider p) =>
        Wire.Digest(new ResourceChoiceDigest(s.Id, s.Seq, s.Executor, s.Model, Resolve(s)?.Profile, p));


    private IReadOnlyList<ExternalResourceProvider> WiredResourceProviders()
    {
        var raw = binding.ExternalResources?.ListProviders();
        if (raw is not { Count: > 0 }) return [];
        if (raw.Count == 1) return raw;
        var sorted = raw.ToArray();
        Array.Sort(sorted, ResourceGrantPolicy.CompareProviders);
        return sorted;
    }

    private ExternalResourceProvider? LiveProviderFor(string appIdentity, string? appKey = null) =>
        WiredResourceProviders().FirstOrDefault(p =>
            p.AppIdentity == appIdentity && (appKey == null || p.AppKey == appKey));

    private LiveResourceGrant? ActiveResourceGrant(Conversation session, string? executor = null)
    {
        if (session.Archived || session.ReadOnly) return null;
        lock (resourceSync)
        {
            if (!resourceGrants.TryGetValue(session.Id, out var list)) return null;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                var g = list[i];
                if (g.Revoked || g.Ledger.State != GrantState.Approved) continue;
                if (Now >= g.Meta.Until) continue;
                var provider = LiveProviderFor(g.Meta.AppIdentity, g.Meta.AppKey);
                if (!g.Matches(provider) || provider?.Usable != true) continue;
                if (executor != null && g.Meta.Executor != executor) continue;
                return g;
            }
            return null;
        }
    }

    private LiveResourceGrant? LatestResourceGrant(Conversation session)
    {
        lock (resourceSync)
        {
            if (!resourceGrants.TryGetValue(session.Id, out var list) || list.Count == 0) return null;
            return list[^1];
        }
    }

    public void ResourceGenerationChanged(string appIdentity, long newGeneration)
    {
        List<LiveResourceGrant> expired = [];
        lock (resourceSync)
        {
            foreach (var list in resourceGrants.Values)
                foreach (var g in list)
                    if (!g.Revoked && g.Meta.AppIdentity == appIdentity && g.Meta.AppGeneration != newGeneration)
                    {
                        g.MarkRevoked(0, Now);
                        expired.Add(g);
                    }
        }
        CancelJobsUsingResource(expired);
        ResourceWriteGenerationChanged(appIdentity, newGeneration);
    }

    private void StopResourcesForPackage(string packageId)
    {
        var prefix = packageId + "@";
        List<LiveResourceGrant> stopped = [];
        lock (resourceSync)
        {
            foreach (var list in resourceGrants.Values)
                foreach (var g in list)
                    if (!g.Revoked && g.Meta.AppIdentity.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        g.MarkRevoked(0, Now);
                        stopped.Add(g);
                    }
        }
        CancelJobsUsingResource(stopped);
        StopResourceWritesForPackage(packageId);
    }

    private void CancelJobsUsingResource(IReadOnlyCollection<LiveResourceGrant> invalidated)
    {
        if (invalidated.Count == 0) return;
        var ids = invalidated.Select(g => g.Meta.GrantId).ToHashSet(StringComparer.Ordinal);
        lock (sync)
        {
            foreach (var job in active.Values.Where(j =>
                j.BoundResource is { } original && ids.Contains(original.GrantId)).ToArray())
                Cancel(job, "REVOKED");
        }
    }

    // The read tool disappears once consumed. The right to use its output stays revocable.
    // Check against the original grant, never a replacement grant for the same book.
    // When a pure-page provider merely closed (StatusCode == "PROVIDER_STOPPED") without revoke/generation/wiring
    // drift, allow delivering the PROVIDER_STOPPED error guidance back to the model when allowStopped == true.
    private void CheckResourceDelivery(Job job, bool allowStopped = false)
    {
        // R-67. Another call in the same step may have waited after an earlier read finished.
        // Recheck all app data still in the turn right up to the model boundary, including retries.
        foreach (var (source, read) in job.AppReads)
        {
            var bridge = binding.ExternalResources ?? throw new DeskError("REVOKED");
            var live = LiveProviderFor(source.AppIdentity, source.AppKey);
            if (live == null || !DefaultReadAllowed(bridge, live) || live.ProviderDigest != source.ProviderDigest ||
                live.AppGeneration != source.AppGeneration || bridge.AgentReadRevision(source.AppIdentity) != read.Revision ||
                read.Containers.Any(id => bridge.IsContainerBlocked(source.AppIdentity, id)))
                throw new DeskError("REVOKED");
        }
        if (job.BoundResource is not { } original) return;
        var g = LatestResourceGrant(job.Session);
        if (g == null || g.Revoked || g.Meta.GrantId != original.GrantId ||
            Now >= g.Meta.Until || g.Meta.Executor != job.Executor || job.Session.Archived || job.Session.ReadOnly)
            throw new DeskError("REVOKED");
        var provider = LiveProviderFor(g.Meta.AppIdentity, g.Meta.AppKey);
        if (!g.Matches(provider) || (job.ResourceReadRevision is { } revision &&
            binding.ExternalResources?.AgentReadRevision(g.Meta.AppIdentity) != revision)) throw new DeskError("REVOKED");
        if (provider?.Usable != true && !(allowStopped && provider?.StatusCode == "PROVIDER_STOPPED"))
            throw new DeskError("REVOKED");
    }

    private ExternalToolCapability[] ResourceCapabilitiesFor(Conversation session, string executor)
    {
        List<ExternalToolCapability> caps = [];
        var g = ActiveResourceGrant(session, executor);
        if (g != null)
        {
            var provider = LiveProviderFor(g.Meta.AppIdentity, g.Meta.AppKey);
            if (g.Matches(provider) && provider?.Usable == true)
            {
                caps.Add(new ExternalToolCapability(
                    ResourceGrantPolicy.ToolName,
                    g.Meta.InterfaceId,
                    g.Meta.AppIdentity,
                    g.Meta.AppName,
                    g.Meta.AppGeneration,
                    g.Meta.ResourceId,
                    g.Meta.ResourceLabel,
                    g.Meta.Action,
                    g.Meta.Executor,
                    g.Meta.ProviderDigest,
                    g.Meta.GrantId,
                    CapabilityAvailability.Available,
                    VerificationStatus.Verified));
                if (ResourceGrantPolicy.ExposeTool(true, provider.Usable, g.Meta.Executor == executor, provider.SupportsSearch))
                {
                    caps.Add(new ExternalToolCapability(
                        ResourceGrantPolicy.SearchToolName,
                        g.Meta.InterfaceId,
                        g.Meta.AppIdentity,
                        g.Meta.AppName,
                        g.Meta.AppGeneration,
                        g.Meta.ResourceId,
                        g.Meta.ResourceLabel,
                        g.Meta.Action,
                        g.Meta.Executor,
                        g.Meta.ProviderDigest,
                        g.Meta.GrantId,
                        CapabilityAvailability.Available,
                        VerificationStatus.Verified));
                }
                if (ResourceGrantPolicy.ExposeTool(true, provider.Usable, g.Meta.Executor == executor, provider.SupportsRange))
                {
                    caps.Add(new ExternalToolCapability(
                        ResourceGrantPolicy.ReadItemToolName,
                        g.Meta.InterfaceId,
                        g.Meta.AppIdentity,
                        g.Meta.AppName,
                        g.Meta.AppGeneration,
                        g.Meta.ResourceId,
                        g.Meta.ResourceLabel,
                        g.Meta.Action,
                        g.Meta.Executor,
                        g.Meta.ProviderDigest,
                        g.Meta.GrantId,
                        CapabilityAvailability.Available,
                        VerificationStatus.Verified));
                }
            }
        }
        caps.AddRange(ResourceWriteCapabilitiesFor(session, executor));
        return [.. caps];
    }

    // Trusted Host UI: list wired providers for longe.resource.read@1.
    private object ResourceProviders(ResourceProvidersInput input)
    {
        var s = log.Read(input.Session);
        var providers = WiredResourceProviders();
        var model = Resolve(s);
        return new ResourceChoicesView(s.Id, s.Executor, model?.Profile.External ?? false,
            model?.Profile.Label ?? s.Model, providers.Select(p => new ProviderChoiceView(
                p.AppKey, p.AppIdentity, p.AppName, p.Publisher, p.AppGeneration,
                p.InterfaceId, p.StatusCode, p.Usable, p.ProviderUp, ChoiceStamp(s, p), p.HasWorker, p.IsBundled,
                p.SupportsSearch ? true : null, p.SupportsRange ? true : null)).ToArray());
    }

    // Trusted Host UI: fetch container list from one wired provider (NEVER exposed to sandbox or Agent).
    private async Task<ResourceContainersView> ResourceContainersAsync(ResourceContainersInput input, CancellationToken token)
    {
        ExternalResourceProvider provider;
        IExternalResourceBridge bridge;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s = log.Read(input.Session);
            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            provider = bridge.ListProviders().FirstOrDefault(p => p.AppKey == input.ProviderKey)
                ?? throw new DeskError("WIRING_MISSING");
            if (s.ReadOnly || s.Archived || input.Stamp != ChoiceStamp(s, provider)) throw new DeskError("STALE");
            if (!provider.Usable) throw new DeskError("PROVIDER_STOPPED");
        }
        bool Current() => !closed && !token.IsCancellationRequested &&
            LiveProviderFor(provider.AppIdentity, provider.AppKey) == provider;
        var containers = await bridge.ListContainersAsync(provider.AppKey, provider.AppGeneration, Current, token)
            .ConfigureAwait(false);
        lock (sync)
        {
            if (!Current()) throw new DeskError("STALE");
            var s = log.Read(input.Session);
            var stamp = ChoiceStamp(s, provider);
            if (s.ReadOnly || s.Archived || input.Stamp != stamp) throw new DeskError("STALE");
            // R-98. The owner's block also applies to one-time grants, including third-party apps.
            containers = containers.Where(c => !bridge.IsContainerBlocked(provider.AppIdentity, c.Id)).ToArray();
            Dictionary<string, string> names = new(StringComparer.Ordinal);
            foreach (var c in containers)
            {
                if (!ResourceGrantTools.ValidResourceId(c.Id) ||
                    !names.TryAdd(c.Id, Wire.Plain(string.IsNullOrWhiteSpace(c.Name) ? c.Id : c.Name.Trim(), 80)))
                    throw new DeskError("BAD_INPUT");
            }
            var choice = Wire.Id();
            foreach (var key in resourceChoices.Where(x => Now >= x.Value.Until).Select(x => x.Key).ToArray())
                resourceChoices.Remove(key);
            if (resourceChoices.Count >= 64) resourceChoices.Remove(resourceChoices.MinBy(x => x.Value.Until).Key);
            resourceChoices[choice] = new(s.Id, stamp, Now.AddMinutes(30), names);
            return new ResourceContainersView(new ProviderChoiceView(
                provider.AppKey, provider.AppIdentity, provider.AppName, provider.Publisher,
                provider.AppGeneration, provider.InterfaceId, provider.StatusCode, provider.Usable,
                provider.ProviderUp, null, provider.HasWorker, provider.IsBundled),
                containers.Select(c => c with { Name = names[c.Id] }).ToArray(), choice);
        }
    }

    // Trusted Host UI: issue single-resource session grant + #62 one-time AuthorizationProvenance receipt.
    private object GrantResource(ResourceGrantInput input)
    {
        var s = log.Read(input.Session);
        if (s.Archived || s.ReadOnly) throw new DeskError("READ_ONLY");
        if (!ResourceGrantTools.ValidResourceId(input.ResourceId)) throw new DeskError("BAD_INPUT");
        var executor = string.IsNullOrWhiteSpace(input.Executor) ? s.Executor : input.Executor.Trim();
        if (executor != "longe") throw new DeskError("DENIED");
        if (s.Executor != "longe") throw new DeskError("DENIED");
        var provider = WiredResourceProviders().FirstOrDefault(p => p.AppKey == input.ProviderKey)
            ?? throw new DeskError("WIRING_MISSING");
        if (!provider.Usable) throw new DeskError(provider.StatusCode is { Length: > 0 } c ? c : "PROVIDER_STOPPED");
        var bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
        if (bridge.IsContainerBlocked(provider.AppIdentity, input.ResourceId)) throw new DeskError("STALE");
        var model = Resolve(s) ?? throw new DeskError("MODEL");
        var editor = ReadEditor();
        var grantView = View(s).Grant;
        var until = Now.AddMinutes(30);
        var grantId = Wire.Id();
        var revision = Wire.Id();
        if (input.Choice == null || !resourceChoices.TryGetValue(input.Choice, out var preview) || preview.SessionId != s.Id ||
            Now >= preview.Until || preview.Stamp != ChoiceStamp(s, provider) ||
            !preview.Labels.TryGetValue(input.ResourceId, out var label) || input.ResourceLabel != label)
            throw new DeskError("STALE");
        ForgetChoices(s.Id);
        var schemaDigest = Contracts.ToolSchemaDigest(ResourceGrantPolicy.ToolName);
        // Freeze capability snapshot binding this exact provider + resource + #62 receipt ID.
        var provisionalCap = new ExternalToolCapability(
            ResourceGrantPolicy.ToolName, provider.InterfaceId, provider.AppIdentity, provider.AppName,
            provider.AppGeneration, input.ResourceId, label, ResourceGrantPolicy.ReadAction,
            executor, provider.ProviderDigest, grantId, CapabilityAvailability.Available, VerificationStatus.Verified);
        var baseSnap = ResolveSnapshot(model, grantView, false, editor, executor: executor);
        var snap = RuntimeCapabilitySnapshot.FreezeWithExternal(baseSnap, [provisionalCap]);
        var provenance = ApprovalVerifier.CreateResourceProvenance(
            binding, s, grantView, snap, grantId, provider.AppIdentity, provider.AppGeneration,
            input.ResourceId, ResourceGrantPolicy.ReadAction, executor, provider.InterfaceId,
            provider.ProviderDigest, ResourceGrantPolicy.ToolName, ResourceGrantPolicy.ToolVersion,
            schemaDigest, until);
        var ledger = new GrantLedger(grantId, provenance.GrantFingerprint, s.Task ?? "", "resourceRead",
            GrantState.Pending, null, s.Seq, null, provenance);
        var meta = new ResourceGrantMeta(grantId, provider.AppKey, provider.AppIdentity, provider.AppName,
            provider.Publisher, provider.AppGeneration, provider.ProviderDigest, provider.InterfaceId,
            input.ResourceId, label, ResourceGrantPolicy.ReadAction, executor, revision, snap.SnapshotId, until, "approved");

        log.Append(s, new Note("resourceGrant",
            $"已授权本会话只读一次：{provider.AppName} / {label}（{input.ResourceId}）",
            Step: revision, Generation: binding.Generation, Provenance: provenance, ResourceGrant: meta));
        if (!ledger.TryApply(GrantAction.Approve, s.Seq, provenance)) throw new DeskError("DENIED");
        var live = new LiveResourceGrant(meta, ledger.Provenance ?? provenance, ledger, bridge);
        List<LiveResourceGrant> replaced;
        lock (resourceSync)
        {
            replaced = resourceGrants.GetValueOrDefault(s.Id) ?? [];
            foreach (var old in replaced.Where(x => !x.Revoked)) old.MarkRevoked(s.Seq, Now);
            resourceGrants[s.Id] = [live];
        }
        CancelJobsUsingResource(replaced);
        return DescribeResourceState(s);
    }

    // Trusted Host UI: revoke resource grant immediately, even during STORAGE_PAUSED (Host R-27).
    private object RevokeResource(ResourceRevokeInput input)
    {
        var s = log.Read(input.Session);
        ForgetChoices(s.Id);
        List<LiveResourceGrant> revokedNow = [];
        lock (resourceSync)
        {
            if (resourceGrants.TryGetValue(s.Id, out var list))
            {
                foreach (var g in list)
                {
                    if (g.Revoked) continue;
                    if (input.GrantId != null && g.Meta.GrantId != input.GrantId) continue;
                    g.MarkRevoked(s.Seq + 1, Now);
                    revokedNow.Add(g);
                }
            }
        }
        // Cancel any active task using the revoked grant IMMEDIATELY before attempting disk append.
        CancelJobsUsingResource(revokedNow);
        if (binding.Space.AllowsChange && revokedNow.Count > 0)
        {
            foreach (var g in revokedNow)
            {
                log.Append(s, new Note("resourceRevoked",
                    $"已撤回外部只读资源授权：{g.Meta.AppName} / {g.Meta.ResourceLabel}（{g.Meta.ResourceId}）",
                    Step: g.Meta.Revision, Generation: binding.Generation, Provenance: g.Provenance, ResourceGrant: g.Meta));
            }
        }
        return new RevokeResourceReply(revokedNow.Count, DescribeResourceState(s));
    }

    // Read-only state projection safe for both trusted UI and sandboxed workbench page.
    // NEVER exposes unauthorized containers, note bodies, or other sessions' grants.
    private ResourceGrantStateView DescribeResourceState(Conversation s)
    {
        var latest = LatestResourceGrant(s);
        var hasProviders = WiredResourceProviders().Count > 0;
        if (latest == null)
        {
            // Check historical journal record after restart/reinstall without ever resurrecting it as active!
            var historical = s.OwnEvents.LastOrDefault(e => e.Item.ResourceGrant != null)?.Item.ResourceGrant;
            if (historical == null) return new ResourceGrantStateView(false, hasProviders);
            var liveProv = LiveProviderFor(historical.AppIdentity, historical.AppKey);
            var status = liveProv == null ? "void" :
                liveProv.AppGeneration != historical.AppGeneration ? "stale" :
                s.OwnEvents.Any(e => e.Item.Kind == "resourceRevoked" && e.Item.ResourceGrant?.GrantId == historical.GrantId) ? "revoked" :
                "expired";
            return new ResourceGrantStateView(true, hasProviders, false, status,
                historical.GrantId, historical.AppName, historical.AppIdentity, historical.AppGeneration,
                historical.ResourceId, historical.ResourceLabel, historical.Action, historical.Executor,
                historical.InterfaceId, liveProv?.StatusCode ?? "WIRING_MISSING");
        }
        var prov = LiveProviderFor(latest.Meta.AppIdentity, latest.Meta.AppKey);
        var sameGen = latest.Matches(prov);
        var state = latest.Revoked ? "revoked" :
            latest.Ledger.State == GrantState.Consumed ? "consumed" :
            Now >= latest.Meta.Until ? "expired" :
            prov == null ? "void" :
            !sameGen ? "stale" :
            !prov.Usable ? "stopped" : "approved";
        var usable = !s.Archived && !s.ReadOnly && state == "approved" && sameGen && prov!.Usable && latest.Meta.Executor == s.Executor;
        return new ResourceGrantStateView(true, hasProviders, usable, state,
            latest.Meta.GrantId, latest.Meta.AppName, latest.Meta.AppIdentity, latest.Meta.AppGeneration,
            latest.Meta.ResourceId, latest.Meta.ResourceLabel, latest.Meta.Action, latest.Meta.Executor,
            latest.Meta.InterfaceId, prov?.StatusCode ?? "WIRING_MISSING");
    }

    private object ResourceStateFor(ResourceStatusInput input) =>
        DescribeResourceState(log.Read(input.Session));

    // Trusted Host-only wrapper for resourceContainers so AgentDesk.Invoke stays synchronous while Host calls async.
    public async Task<object> ResourceContainersHostAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<ResourceContainersInput>();
        var response = await ResourceContainersAsync(req, token).ConfigureAwait(false);
        // This asynchronous path bypasses InvokePrepared. Keep the Agent contract out of Host's resolver.
        return JsonSerializer.SerializeToElement(response, AgentJsonContext.Strict.ResourceContainersView);
    }

    private static string FormatSensitivityTag(SensitivityLevel level) => level switch
    {
        SensitivityLevel.Public => "public",
        SensitivityLevel.Internal => "internal",
        SensitivityLevel.Confidential => "confidential",
        _ => "secret"
    };

    // M6 #136, R-3 / R-7, M15 #336. Executes one read_resource tool call against the bound single-resource grant.
    // Re-verifies every binding before consuming the #62 receipt AND again (including sensitivity egress) before delivering.
    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteResourceReadAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        ReadResourceArgs args;
        if (!ResourceGrantTools.TryParse(call, out var parsed, out var parseErr))
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", parseErr)), [], true, null);
        args = parsed!;

        LiveResourceGrant? candidate;
        ExternalResourceProvider? provider;
        IExternalResourceBridge bridge;
        CancellationTokenSource linked;
        lock (sync)
        {
            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            candidate = LatestResourceGrant(job.Session);
            if (candidate == null)
            {
                var verdict = ResourceGrantPolicy.AuthorizeRead(
                    GrantState.Revoked, false, args.EffectiveAction == ResourceGrantPolicy.ReadAction, false, true);
                return (Wire.Text(new ResourceReadFailure(false, ResourceGrantTools.DescribeDenied(verdict), ResourceGrantTools.DescribeChinese(verdict))), [], true, null);
            }
            provider = LiveProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            var isRead = args.EffectiveAction == ResourceGrantPolicy.ReadAction;
            var sameResource = args.EffectiveResourceId == candidate.Meta.ResourceId;
            var sameExec = job.Executor == candidate.Meta.Executor && job.Executor == "longe";
            var sameSession = candidate.Provenance.SessionId == job.Session.Id;
            var sameIdentity = provider != null && provider.AppIdentity == candidate.Meta.AppIdentity;
            var sameGen = candidate.Matches(provider);
            var wiringUsable = provider != null && provider.Usable;
            var snapValid = !candidate.Revoked && Now < candidate.Meta.Until &&
                (job.Snapshot.ExternalTools?.Any(t => t.GrantId == candidate.Meta.GrantId &&
                    t.ResourceId == candidate.Meta.ResourceId && t.AppGeneration == candidate.Meta.AppGeneration &&
                    t.AppIdentity == candidate.Meta.AppIdentity && t.ProviderDigest == candidate.Meta.ProviderDigest &&
                    t.InterfaceId == candidate.Meta.InterfaceId && t.Executor == candidate.Meta.Executor &&
                    t.Action == candidate.Meta.Action && t.ToolId == ResourceGrantPolicy.ToolName) == true);
            var bindingsOk = ResourceGrantPolicy.BindingsMatch(
                sameSession, sameIdentity, sameGen, sameResource, isRead, sameExec, wiringUsable, snapValid);
            var verdictCheck = ResourceGrantPolicy.AuthorizeRead(
                candidate.Revoked ? GrantState.Revoked :
                Now >= candidate.Meta.Until ? GrantState.Expired :
                candidate.Ledger.State, bindingsOk, isRead, sameResource, sameExec);
            if (verdictCheck != ResourceReadVerdict.AllowConsume)
            {
                var code = provider is { Usable: false } && isRead && sameResource && sameExec && sameIdentity && sameGen && !candidate.Revoked
                    ? provider.StatusCode
                    : ResourceGrantTools.DescribeDenied(verdictCheck);
                var message = code == "PROVIDER_STOPPED"
                    ? (provider?.HasWorker == true ? "提供该资料的应用后台程序暂不可用，已拒绝读取。" : "提供该资料的应用页面尚未打开，已拒绝读取。")
                    : ResourceGrantTools.DescribeChinese(verdictCheck);
                return (Wire.Text(new ResourceReadFailure(false, code, message)), [], true, null);
            }
            // #62. Transition Approved -> Consumed at most once before calling provider.
            linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (resourceSync)
            {
                if (candidate.Revoked || candidate.Ledger.State != GrantState.Approved)
                {
                    linked.Dispose();
                    return (Wire.Text(new ResourceReadFailure(false, "REVOKED:GRANT_UNAVAILABLE", ResourceGrantTools.DescribeChinese(ResourceReadVerdict.DenyState))), [], true, null);
                }
                candidate.InFlight = linked;
                candidate.MarkConsumed(job.Session.Seq);
                job.ResourceConsumed = true;
            }
        }

        var revision = bridge!.AgentReadRevision(candidate!.Meta.AppIdentity);
        bool StillAllowed()
        {
            if (closed || linked.IsCancellationRequested || candidate.Revoked || Now >= candidate.Meta.Until) return false;
            if (bridge.AgentReadRevision(candidate.Meta.AppIdentity) != revision) return false;
            var p = LiveProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            return ResourceGrantPolicy.DeliverResult(
                candidate.Revoked, candidate.Matches(p) && p?.Usable == true, candidate.Provenance.SessionId == job.Session.Id,
                p?.AppIdentity == candidate.Meta.AppIdentity, p?.AppGeneration == candidate.Meta.AppGeneration,
                args.EffectiveResourceId == candidate.Meta.ResourceId);
        }

        try
        {
            var data = await bridge.ReadContainerAsync(
                provider!.AppKey, provider.AppGeneration, candidate.Meta.ResourceId, StillAllowed, linked.Token)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (!StillAllowed())
                    throw new DeskError("WIRING_ENDED");
                Check(job, files: false);
                if (data.Container == null || data.Container.Id != candidate.Meta.ResourceId)
                    return (Wire.Text(new ResourceReadFailure(false, "DENIED:CROSS_RESOURCE", "未找到已授权的容器，已拒绝读取。")), [], true, null);
                var sens = ResourceGrantPolicy.ParseSensitivityFailClosed(data.Sensitivity);
                var modelMax = ReferenceLimit(job.Model);
                var egressAllowed = SensitivityPolicy.AllowsEgress(sens, modelMax);
                if (!ResourceGrantPolicy.DeliverEgress(
                    candidate.Revoked, true, candidate.Provenance.SessionId == job.Session.Id,
                    true, true, true, egressAllowed, hostPointerOnly: true))
                {
                    return (Wire.Text(new ResourceReadFailure(false, "WATERMARK_EXCEEDED",
                        "该资料密级超出当前模型允许的外发等级，已拒绝交付给模型。")), [], true, null);
                }
                var digest = string.IsNullOrEmpty(data.Digest) ? Wire.Digest(data) : data.Digest;
                var stamp = new SourceStamp(
                    Wire.Digest(new ResourceIdentityDigest(candidate.Meta.AppIdentity, candidate.Meta.ResourceId))[..32],
                    $"{candidate.Meta.AppName} · {data.Container.Name} ({data.Container.Id})",
                    digest, false, false);
                var payload = Wire.Text(new ResourceReadSuccess(true,
                    new ResourceReadSource(candidate.Meta.AppName, candidate.Meta.AppIdentity, candidate.Meta.AppGeneration,
                        candidate.Meta.InterfaceId, candidate.Meta.GrantId, data.Container.Id, data.Container.Name, digest),
                    data.Items.Select(i => new ResourceReadRow(
                        i.Id, i.Title, i.Body ?? "", i.Digest,
                        ResourceGrantTools.BuildCitationPointer(EffectiveReferenceRegistry, candidate.Meta.AppIdentity, candidate.Meta.ResourceId, i.Id),
                        i.Truncated ? true : null)).ToArray(),
                    FormatSensitivityTag(sens),
                    data.Container.ItemCount > data.Items.Length ? data.Container.ItemCount - data.Items.Length : null));
                job.ResourceReadRevision ??= revision;
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(candidate.Meta.AppIdentity, candidate.Meta.InterfaceId, candidate.Meta.ResourceId);
                return (payload, [stamp], false, sens);
            }
        }
        catch (DeskError err)
        {
            return (Wire.Text(new ResourceReadFailure(false, err.Code, err.Code is "WIRING_ENDED" or "REVOKED"
                ? "授权或应用版本在读取期间已变化，结果未交付。" : err.Code == "PROVIDER_STOPPED"
                ? (provider?.HasWorker == true ? "提供方后台程序暂不可用，已拒绝读取。" : "提供方页面未打开，已拒绝读取。") : "读取失败。")), [], true, null);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceReadFailure(false, "REVOKED", "授权已撤回，迟到结果未交付。")), [], true, null);
        }
        finally
        {
            lock (resourceSync)
            {
                if (ReferenceEquals(candidate.InFlight, linked)) candidate.InFlight = null;
            }
            linked.Dispose();
        }
    }

    // M15 #336. Shared pre-call check & same-turn receipt binding for search_resource and read_resource_item.
    // Unauthorized, cross-container, cross-executor, revoked, expired, or un-reconfirmed wiring always collapse
    // to indistinguishable "(MISSING)" without calling the provider or revealing provider state.
    private bool TryAcquireTurnResourceOp(
        Job job,
        string requestedResourceId,
        string toolId,
        ResourceReadOp op,
        CancellationToken token,
        out LiveResourceGrant? candidate,
        out ExternalResourceProvider? provider,
        out IExternalResourceBridge? bridge,
        out CancellationTokenSource? linked,
        out string? refusalJson)
    {
        candidate = null;
        provider = null;
        bridge = null;
        linked = null;
        refusalJson = null;

        lock (sync)
        {
            bridge = binding.ExternalResources;
            candidate = LatestResourceGrant(job.Session);
            if (bridge == null || candidate == null)
            {
                refusalJson = Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)"));
                return false;
            }

            var liveGrant = candidate;
            provider = LiveProviderFor(liveGrant.Meta.AppIdentity, liveGrant.Meta.AppKey);
            var sameContainer = requestedResourceId == liveGrant.Meta.ResourceId;
            var sameExecutor = job.Executor == liveGrant.Meta.Executor && job.Executor == "longe";
            var sameSession = liveGrant.Provenance.SessionId == job.Session.Id;
            var sameBinding = provider != null && liveGrant.Matches(provider);
            var wiringConfirmed = sameBinding && provider!.StatusCode != "WIRING_RECONFIRM" && provider.StatusCode != "WIRING_MISSING";
            var providerUp = provider != null && provider.Usable;
            var snapValid = job.Snapshot.ExternalTools?.Any(t =>
                t.GrantId == liveGrant.Meta.GrantId &&
                t.ResourceId == liveGrant.Meta.ResourceId &&
                t.AppGeneration == liveGrant.Meta.AppGeneration &&
                t.AppIdentity == liveGrant.Meta.AppIdentity &&
                t.ProviderDigest == liveGrant.Meta.ProviderDigest &&
                t.InterfaceId == liveGrant.Meta.InterfaceId &&
                t.Executor == liveGrant.Meta.Executor &&
                t.Action == liveGrant.Meta.Action &&
                t.ToolId == toolId) == true;
            var sameTurnActive = !liveGrant.Revoked && Now < liveGrant.Meta.Until && sameSession && snapValid &&
                (liveGrant.Ledger.State == GrantState.Approved ||
                 (liveGrant.Ledger.State == GrantState.Consumed && job.ActiveResourceTurnGrantId == liveGrant.Meta.GrantId));
            var capSupported = op == ResourceReadOp.Search
                ? provider?.SupportsSearch == true
                : provider?.SupportsRange == true;

            var outcome = ResourceGrantPolicy.AuthorizeOp(
                op, sameTurnActive, wiringConfirmed, sameContainer, sameExecutor, capSupported, providerUp, remoteVisible: true);
            if (outcome != ResourceProbeOutcome.Allow)
            {
                refusalJson = outcome switch
                {
                    ResourceProbeOutcome.ProviderStopped => Wire.Text(new ResourceReadFailure(
                        false, "PROVIDER_STOPPED",
                        provider?.HasWorker == true
                            ? "提供该资料的应用后台程序暂不可用，请到应用管理检查或重试。"
                            : "提供该资料的应用页面尚未打开，请点击「打开」后再试。")),
                    ResourceProbeOutcome.DenyCapability => Wire.Text(new ResourceReadFailure(
                        false, "INTERFACE_NOT_DECLARED",
                        "当前提供方版本不支持该操作。")),
                    ResourceProbeOutcome.DenyWrite => Wire.Text(new ResourceReadFailure(
                        false, "DENIED:WRITE_NOT_ALLOWED",
                        ResourceGrantTools.DescribeChinese(ResourceReadVerdict.DenyWrite))),
                    _ => Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)"))
                };
                return false;
            }

            linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (resourceSync)
            {
                if (candidate.Revoked || Now >= candidate.Meta.Until)
                {
                    linked.Dispose();
                    linked = null;
                    refusalJson = Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)"));
                    return false;
                }
                if (candidate.Ledger.State == GrantState.Approved)
                {
                    // #62: Consume the one-time receipt once, binding continuation strictly to this admitted Job.
                    candidate.MarkConsumed(job.Session.Seq);
                    job.ResourceConsumed = true;
                    job.ActiveResourceTurnGrantId = candidate.Meta.GrantId;
                }
                else if (candidate.Ledger.State != GrantState.Consumed || job.ActiveResourceTurnGrantId != candidate.Meta.GrantId)
                {
                    linked.Dispose();
                    linked = null;
                    refusalJson = Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)"));
                    return false;
                }
                candidate.InFlight = linked;
            }
            return true;
        }
    }

    // M15 #336 (M15-4). Executes search_resource against a single authorized container (max 20 hits + cursor).
    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteResourceSearchAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        if (!ResourceGrantTools.TryParseSearch(call, out var parsed, out var parseErr))
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", parseErr)), [], true, null);
        var args = parsed!;

        if (!TryAcquireTurnResourceOp(job, args.ResourceId, ResourceGrantPolicy.SearchToolName, ResourceReadOp.Search, token,
            out var candidate, out var provider, out var bridge, out var linked, out var refusal))
        {
            return (refusal!, [], true, null);
        }

        var revision = bridge!.AgentReadRevision(candidate!.Meta.AppIdentity);
        bool StillAllowed()
        {
            if (closed || linked!.IsCancellationRequested || candidate!.Revoked || Now >= candidate.Meta.Until) return false;
            if (bridge.AgentReadRevision(candidate.Meta.AppIdentity) != revision) return false;
            var p = LiveProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            return ResourceGrantPolicy.DeliverResult(
                candidate.Revoked, candidate.Matches(p) && p?.Usable == true, candidate.Provenance.SessionId == job.Session.Id,
                p?.AppIdentity == candidate.Meta.AppIdentity, p?.AppGeneration == candidate.Meta.AppGeneration,
                args.ResourceId == candidate.Meta.ResourceId);
        }

        try
        {
            var data = await bridge!.SearchAsync(
                provider!.AppKey, provider.AppGeneration, candidate!.Meta.ResourceId, args.Query, args.Cursor, StillAllowed, linked!.Token)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (!StillAllowed())
                    throw new DeskError("WIRING_ENDED");
                Check(job, files: false);
                if (data.Container == null || data.Container.Id != candidate.Meta.ResourceId)
                    return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)")), [], true, null);

                var sens = ResourceGrantPolicy.ParseSensitivityFailClosed(data.Sensitivity);
                var modelMax = ReferenceLimit(job.Model);
                var egressAllowed = SensitivityPolicy.AllowsEgress(sens, modelMax);
                if (!ResourceGrantPolicy.DeliverEgress(
                    candidate.Revoked, true, candidate.Provenance.SessionId == job.Session.Id,
                    true, true, true, egressAllowed, hostPointerOnly: true))
                {
                    return (Wire.Text(new ResourceReadFailure(false, "WATERMARK_EXCEEDED",
                        "搜索结果的密级超出当前模型允许的外发等级，已拒绝交付给模型。")), [], true, null);
                }

                var limit = ResourceGrantPolicy.ClampSearchLimit(data.Hits.Length);
                var rows = new List<ResourceSearchHitRow>(limit);
                for (var i = 0; i < limit; i++)
                {
                    var h = data.Hits[i];
                    if (!ResourceGrantTools.ValidResourceId(h.ItemId) || h.Start < 0 || h.End < h.Start) continue;
                    // #336: Citation pointer is ALWAYS assembled by Longe from the authorized container and range.
                    var pointer = ResourceGrantTools.BuildCitationPointer(EffectiveReferenceRegistry,
                        candidate.Meta.AppIdentity, candidate.Meta.ResourceId, h.ItemId, h.Start, h.End);
                    rows.Add(new ResourceSearchHitRow(h.ItemId, h.ItemTitle, h.Start, h.End, h.Snippet, h.Digest, pointer));
                }

                var searchDigest = Wire.Digest(data);
                var stamp = new SourceStamp(
                    Wire.Digest(new ResourceIdentityDigest(candidate.Meta.AppIdentity, candidate.Meta.ResourceId))[..32],
                    $"{candidate.Meta.AppName} · {data.Container.Name} ({data.Container.Id})",
                    searchDigest, false, false);
                var payload = Wire.Text(new ResourceSearchSuccess(
                    true,
                    new ResourceReadSource(candidate.Meta.AppName, candidate.Meta.AppIdentity, candidate.Meta.AppGeneration,
                        candidate.Meta.InterfaceId, candidate.Meta.GrantId, data.Container.Id, data.Container.Name, searchDigest),
                    args.Query,
                    [.. rows],
                    string.IsNullOrEmpty(data.NextCursor) ? null : data.NextCursor,
                    FormatSensitivityTag(sens)));
                job.ResourceReadRevision ??= revision;
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(candidate.Meta.AppIdentity, candidate.Meta.InterfaceId, candidate.Meta.ResourceId);
                return (payload, [stamp], false, sens);
            }
        }
        catch (DeskError err)
        {
            if (err.Code == "PROVIDER_STOPPED")
                return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_STOPPED",
                    provider?.HasWorker == true ? "提供方后台程序暂不可用，已拒绝搜索。" : "提供方页面未打开，请点击「打开」后再试。")), [], true, null);
            if (err.Code is "WIRING_ENDED" or "REVOKED")
                return (Wire.Text(new ResourceReadFailure(false, err.Code, "授权或应用版本在搜索期间已变化，迟到结果未交付。")), [], true, null);
            if (err.Code == "BAD_INPUT")
                return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", "搜索参数或续取游标无效。")), [], true, null);
            // Only an authorized container gets this far, so saying the provider failed reveals nothing about others.
            if (err.Code == "PROVIDER_FAILED")
                return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_FAILED",
                    "提供方没能完成这次搜索，可能是暂时出错或参数无效；这不代表内容不存在。")), [], true, null);
            return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)")), [], true, null);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceReadFailure(false, "REVOKED", "授权已撤回，迟到结果未交付。")), [], true, null);
        }
        finally
        {
            if (candidate != null && linked != null)
            {
                lock (resourceSync)
                {
                    if (ReferenceEquals(candidate.InFlight, linked)) candidate.InFlight = null;
                }
            }
            linked?.Dispose();
        }
    }

    // M15 #336. Executes read_resource_item with Unicode code point range [start, end),
    // whole-item digest drift protection (never concatenates different revisions), sensitivity check,
    // and Longe-assembled citation pointers.
    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteResourceReadItemAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        if (!ResourceGrantTools.TryParseReadItem(call, out var parsed, out var parseErr))
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", parseErr)), [], true, null);
        var args = parsed!;

        if (!TryAcquireTurnResourceOp(job, args.ResourceId, ResourceGrantPolicy.ReadItemToolName, ResourceReadOp.ReadItem, token,
            out var candidate, out var provider, out var bridge, out var linked, out var refusal))
        {
            return (refusal!, [], true, null);
        }

        var revision = bridge!.AgentReadRevision(candidate!.Meta.AppIdentity);
        bool StillAllowed()
        {
            if (closed || linked!.IsCancellationRequested || candidate!.Revoked || Now >= candidate.Meta.Until) return false;
            if (bridge.AgentReadRevision(candidate.Meta.AppIdentity) != revision) return false;
            var p = LiveProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            return ResourceGrantPolicy.DeliverResult(
                candidate.Revoked, candidate.Matches(p) && p?.Usable == true, candidate.Provenance.SessionId == job.Session.Id,
                p?.AppIdentity == candidate.Meta.AppIdentity, p?.AppGeneration == candidate.Meta.AppGeneration,
                args.ResourceId == candidate.Meta.ResourceId);
        }

        try
        {
            var data = await bridge!.ReadItemAsync(
                provider!.AppKey, provider.AppGeneration, candidate!.Meta.ResourceId, args.ItemId, args.Start, args.End, StillAllowed, linked!.Token)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (!StillAllowed())
                    throw new DeskError("WIRING_ENDED");
                Check(job, files: false);
                if (data.Container == null || data.Container.Id != candidate.Meta.ResourceId ||
                    data.Item == null || data.Item.Id != args.ItemId)
                {
                    return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)")), [], true, null);
                }

                var sens = ResourceGrantPolicy.ParseSensitivityFailClosed(data.Sensitivity);
                var modelMax = ReferenceLimit(job.Model);
                var egressAllowed = SensitivityPolicy.AllowsEgress(sens, modelMax);
                if (!ResourceGrantPolicy.DeliverEgress(
                    candidate.Revoked, true, candidate.Provenance.SessionId == job.Session.Id,
                    true, true, true, egressAllowed, hostPointerOnly: true))
                {
                    return (Wire.Text(new ResourceReadFailure(false, "WATERMARK_EXCEEDED",
                        "该条目密级超出当前模型允许的外发等级，已拒绝交付给模型。")), [], true, null);
                }

                var wholeDigest = !string.IsNullOrEmpty(data.Digest) ? data.Digest : data.Item.Digest;
                var actualRange = data.Range ?? new ExternalResourceRange(args.Start ?? 0, args.Start ?? 0);
                var totalLength = data.TotalLength ?? actualRange.End;
                var rangeVerdict = ResourceGrantPolicy.CheckRange(
                    startNonNeg: actualRange.Start >= 0,
                    endGeStart: actualRange.End >= actualRange.Start,
                    startWithinTotal: actualRange.Start <= totalLength,
                    boundarySafe: true);
                if (rangeVerdict != ResourceRangeVerdict.Valid)
                    return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_FAILED", "提供方返回的码点范围无效。")), [], true, null);

                // Digest drift protection: reject merging across two different revisions of the same item!
                var itemKey = (candidate.Meta.AppIdentity, candidate.Meta.ResourceId, data.Item.Id);
                var expectedMatches = string.IsNullOrEmpty(args.ExpectedDigest) ||
                    string.Equals(args.ExpectedDigest, wholeDigest, StringComparison.Ordinal);
                var priorMatches = actualRange.Start == 0 ||
                    !job.ItemReadDigests.TryGetValue(itemKey, out var priorDigest) ||
                    string.Equals(priorDigest, wholeDigest, StringComparison.Ordinal);
                var mergeVerdict = ResourceGrantPolicy.MergeChunk(
                    rangeOk: true, contiguous: true, sameWholeDigest: expectedMatches && priorMatches);
                if (mergeVerdict == ResourceChunkMergeVerdict.ResetOnDigestChange)
                {
                    job.ItemReadDigests.Remove(itemKey);
                    return (Wire.Text(new ResourceDigestChangedFailure(
                        false, "DIGEST_CHANGED",
                        "条目内容在分段读取期间已变化，严禁拼接不同版本，请丢弃已读片段并从 start=0 重新读取。",
                        wholeDigest, totalLength)), [], true, null);
                }

                if (actualRange.Start == 0 || !job.ItemReadDigests.ContainsKey(itemKey))
                    job.ItemReadDigests[itemKey] = wholeDigest;

                // #336: Citation pointer is ALWAYS assembled by Longe from the authorized container and range.
                var pointer = ResourceGrantTools.BuildCitationPointer(EffectiveReferenceRegistry,
                    candidate.Meta.AppIdentity, candidate.Meta.ResourceId, data.Item.Id, actualRange.Start, actualRange.End);
                var stamp = new SourceStamp(
                    Wire.Digest(new ResourceIdentityDigest(candidate.Meta.AppIdentity, candidate.Meta.ResourceId))[..32],
                    $"{candidate.Meta.AppName} · {data.Container.Name} / {data.Item.Title} ({actualRange.Start}..{actualRange.End})",
                    wholeDigest, false, false);
                var payload = Wire.Text(new ResourceReadItemSuccess(
                    true,
                    new ResourceReadSource(candidate.Meta.AppName, candidate.Meta.AppIdentity, candidate.Meta.AppGeneration,
                        candidate.Meta.InterfaceId, candidate.Meta.GrantId, data.Container.Id, data.Container.Name, wholeDigest),
                    data.Item.Id,
                    data.Item.Title,
                    data.Item.Body ?? "",
                    actualRange,
                    totalLength,
                    data.NextStart,
                    wholeDigest,
                    data.Item.ContentDigest ?? "",
                    pointer,
                    FormatSensitivityTag(sens)));
                job.ResourceReadRevision ??= revision;
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(candidate.Meta.AppIdentity, candidate.Meta.InterfaceId, candidate.Meta.ResourceId);
                return (payload, [stamp], false, sens);
            }
        }
        catch (DeskError err)
        {
            if (err.Code == "PROVIDER_STOPPED")
                return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_STOPPED",
                    provider?.HasWorker == true ? "提供方后台程序暂不可用，已拒绝读取。" : "提供方页面未打开，请点击「打开」后再试。")), [], true, null);
            if (err.Code is "WIRING_ENDED" or "REVOKED")
                return (Wire.Text(new ResourceReadFailure(false, err.Code, "授权或应用版本在读取期间已变化，迟到结果未交付。")), [], true, null);
            if (err.Code == "BAD_INPUT")
                return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", "分段读取范围参数无效或越界。")), [], true, null);
            // Only an authorized container gets this far, so saying the provider failed reveals nothing about others.
            if (err.Code == "PROVIDER_FAILED")
                return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_FAILED",
                    "提供方没能完成这次读取，可能是暂时出错或参数无效；这不代表内容不存在。")), [], true, null);
            return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "(MISSING)")), [], true, null);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceReadFailure(false, "REVOKED", "授权已撤回，迟到结果未交付。")), [], true, null);
        }
        finally
        {
            if (candidate != null && linked != null)
            {
                lock (resourceSync)
                {
                    if (ReferenceEquals(candidate.InFlight, linked)) candidate.InFlight = null;
                }
            }
            linked?.Dispose();
        }
    }

    // ---- D-130 / Workbench R-67 / Host R-98: Bundled Longe Apps Default Read-Only Tools ----

    private sealed class AppReadBinding(long revision)
    {
        internal readonly long Revision = revision;
        internal readonly HashSet<string> Containers = new(StringComparer.Ordinal);
    }

    private static void TrackBundledRead(Job job, ExternalResourceProvider provider, long revision,
        IEnumerable<string> containerIds)
    {
        if (!job.AppReads.TryGetValue(provider, out var read))
            job.AppReads[provider] = read = new(revision);
        // Never replace the original revision with a newer one while earlier results are still in context.
        read.Containers.UnionWith(containerIds);
    }

    private static bool DefaultReadAllowed(IExternalResourceBridge bridge, ExternalResourceProvider provider) =>
        provider.IsBundled && provider.Usable && provider.DefaultReadEnabled && bridge.IsBundledDefaultReadEnabled(provider.AppIdentity);

    private bool BundledReadCurrent(IExternalResourceBridge bridge, ExternalResourceProvider provider,
        Job job, CancellationToken token, long revision, string? containerId = null)
    {
        if (closed || token.IsCancellationRequested || job.Session.Incognito || job.Session.ReadOnly || job.Session.Archived)
            return false;
        var live = LiveProviderFor(provider.AppIdentity, provider.AppKey);
        return live != null && live.AppGeneration == provider.AppGeneration && live.ProviderDigest == provider.ProviderDigest &&
            DefaultReadAllowed(bridge, live) && bridge.AgentReadRevision(provider.AppIdentity) == revision &&
            (containerId == null || !bridge.IsContainerBlocked(provider.AppIdentity, containerId));
    }

    // R-67. Only narrow the admitted provider set. A new grant belongs to the next user turn.
    private bool NarrowBundledReadProviders(Job job)
    {
        var (reminder, journal) = CalendarToolsEnabledFor(job.Session, job.Model, job.Executor);
        var changed = job.CalendarReminderToolEnabled && !reminder || job.CalendarJournalToolEnabled && !journal;
        job.CalendarReminderToolEnabled &= reminder;
        job.CalendarJournalToolEnabled &= journal;
        if (job.BundledReadApps.Length == 0) return changed;
        var live = BundledReadProvidersFor(job.Session, job.Model, job.Executor);
        var current = job.BundledReadApps.Where(p => live.Any(x => x.AppKey == p.AppKey &&
            x.AppIdentity == p.AppIdentity && x.AppGeneration == p.AppGeneration && x.ProviderDigest == p.ProviderDigest)).ToArray();
        if (current.Length == job.BundledReadApps.Length) return changed;
        job.BundledReadApps = current;
        return true;
    }

    private ExternalResourceProvider[] BundledReadProvidersFor(Conversation s, IModel model, string executor)
    {
        var bridge = binding.ExternalResources;
        if (bridge == null || s.Archived || s.ReadOnly) return [];
        var isLonge = executor == "longe";
        var notIncognito = !s.Incognito && !s.Tutorial;
        var dialogueTools = model.Profile.Dialogue && model.Profile.SupportsTools &&
            model.Profile.Capabilities?.ToolCalling.Availability != CapabilityAvailability.Unavailable;
        return WiredResourceProviders()
            .Where(p => ResourceGrantPolicy.ExposeBundledRead(
                p.IsBundled, p.Usable,
                p.DefaultReadEnabled && bridge.IsBundledDefaultReadEnabled(p.AppIdentity),
                isLonge, notIncognito, dialogueTools))
            .ToArray();
    }

    private bool TryResolveBundledReadProvider(
        Job job,
        string appQuery,
        string? containerId,
        ResourceReadOp op,
        out ExternalResourceProvider? provider,
        out IExternalResourceBridge? bridge,
        out string? refusalJson)
    {
        provider = null;
        bridge = null;
        refusalJson = null;

        lock (sync)
        {
            bridge = binding.ExternalResources;
            if (bridge == null || job.BundledReadApps.Length == 0)
            {
                refusalJson = Wire.Text(new ResourceReadFailure(false, "(MISSING)", "当前没有开启默认只读权限的随附应用。"));
                return false;
            }
            var q = appQuery.Trim();
            var frozen = job.BundledReadApps.FirstOrDefault(p =>
                string.Equals(p.AppIdentity.Split('@')[0], q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.AppIdentity, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.AppName, q, StringComparison.OrdinalIgnoreCase));
            if (frozen == null)
            {
                refusalJson = Wire.Text(new ResourceReadFailure(false, "(MISSING)",
                    "未找到已开启默认只读权限的随附应用；第三方应用请由用户在界面通过「授权外部资料」单独授权。"));
                return false;
            }

            var live = LiveProviderFor(frozen.AppIdentity, frozen.AppKey);
            var sameBinding = live != null && live.AppIdentity == frozen.AppIdentity &&
                live.AppGeneration == frozen.AppGeneration && live.ProviderDigest == frozen.ProviderDigest;
            var wiringConfirmed = sameBinding && live!.StatusCode != "WIRING_RECONFIRM" && live.StatusCode != "WIRING_MISSING";
            var modeIsDefault = live != null && live.DefaultReadEnabled && bridge.IsBundledDefaultReadEnabled(live.AppIdentity);
            var containerBlocked = containerId != null && live != null && bridge.IsContainerBlocked(live.AppIdentity, containerId);
            var isLonge = job.Executor == "longe";
            var notIncognito = !job.Session.Incognito && !job.Session.Tutorial;
            var capSupported = op switch
            {
                ResourceReadOp.Search => live?.SupportsSearch == true,
                ResourceReadOp.ReadItem => live?.SupportsRange == true,
                _ => true
            };
            var providerUp = live != null && live.Usable;

            var outcome = ResourceGrantPolicy.AuthorizeBundledOp(
                op, live?.IsBundled == true, wiringConfirmed, modeIsDefault, containerBlocked,
                isLonge, notIncognito, capSupported, providerUp);
            if (outcome != ResourceProbeOutcome.Allow)
            {
                refusalJson = outcome switch
                {
                    ResourceProbeOutcome.ProviderStopped => Wire.Text(new ResourceReadFailure(
                        false, "PROVIDER_STOPPED",
                        live?.HasWorker == true
                            ? "提供该资料的应用后台程序暂不可用，请到应用管理检查或重试。"
                            : "提供该资料的应用页面尚未打开，请打开应用后再试。")),
                    ResourceProbeOutcome.DenyCapability => Wire.Text(new ResourceReadFailure(
                        false, "INTERFACE_NOT_DECLARED", "当前应用版本不支持该只读操作。")),
                    ResourceProbeOutcome.DenyWrite => Wire.Text(new ResourceReadFailure(
                        false, "DENIED:WRITE_NOT_ALLOWED", ResourceGrantTools.DescribeChinese(ResourceReadVerdict.DenyWrite))),
                    _ => Wire.Text(new ResourceReadFailure(false, "(MISSING)",
                        "找不到该容器或用户已关闭该应用/容器的默认只读权限。"))
                };
                return false;
            }
            provider = live;
            return true;
        }
    }

    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteBundledAppToolAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        return call.Name switch
        {
            BundledAppTools.ListContainersTool => await ExecuteBundledListAsync(job, call, token).ConfigureAwait(false),
            BundledAppTools.ReadContainerTool => await ExecuteBundledReadContainerAsync(job, call, token).ConfigureAwait(false),
            BundledAppTools.SearchContainerTool => await ExecuteBundledSearchAsync(job, call, token).ConfigureAwait(false),
            BundledAppTools.ReadItemTool => await ExecuteBundledReadItemAsync(job, call, token).ConfigureAwait(false),
            _ => (Wire.Text(new ResourceReadFailure(false, "DENIED", "不支持的随附应用工具。")), [], true, null)
        };
    }

    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteBundledListAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        if (!BundledAppTools.TryParseList(call, out var parsed, out var parseErr))
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", parseErr)), [], true, null);
        var args = parsed!;

        if (!TryResolveBundledReadProvider(job, args.App, null, ResourceReadOp.ReadContainer,
            out var provider, out var bridge, out var refusal))
            return (refusal!, [], true, null);

        var revision = bridge!.AgentReadRevision(provider!.AppIdentity);
        bool StillAllowed() => BundledReadCurrent(bridge, provider, job, token, revision);

        try
        {
            var raw = await bridge!.ListContainersAsync(provider!.AppKey, provider.AppGeneration, StillAllowed, token)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (!StillAllowed())
                    throw new DeskError("WIRING_ENDED");
                Check(job, files: false);
                var modelMax = ReferenceLimit(job.Model);
                var modelAllowsSecret = SensitivityPolicy.AllowsEgress(SensitivityLevel.Secret, modelMax);
                var visible = new List<BundledAppContainerRow>(raw.Length);
                var skippedLocalOnly = 0;
                var skippedBlocked = 0;
                SensitivityLevel? highest = null;
                foreach (var c in raw)
                {
                    if (!ResourceGrantTools.ValidResourceId(c.Id)) continue;
                    var blocked = bridge.IsContainerBlocked(provider.AppIdentity, c.Id);
                    var sens = ResourceGrantPolicy.ParseSensitivityFailClosed(c.Sensitivity);
                    var isSecret = sens >= SensitivityLevel.Secret;
                    var egressOk = ResourceGrantPolicy.VisibleBundledContainer(blocked, isSecret, modelAllowsSecret) &&
                        SensitivityPolicy.AllowsEgress(sens, modelMax);
                    if (blocked) { skippedBlocked++; continue; }
                    if (!egressOk) { skippedLocalOnly++; continue; }
                    visible.Add(new BundledAppContainerRow(c.Id, c.Name, c.ItemCount, c.UpdatedAt, FormatSensitivityTag(sens)));
                    highest = highest == null ? sens : SensitivityPolicy.Raise(highest.Value, sens);
                }
                TrackBundledRead(job, provider, revision, visible.Select(row => row.Id));
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(provider.AppIdentity, ResourceGrantPolicy.InterfaceId, null);
                var pkg = provider.AppIdentity.Split('@')[0];
                var digest = Wire.Digest(new ResourceIdentityDigest(provider.AppIdentity, "list:" + visible.Count));
                var stamp = new SourceStamp(digest[..32], $"{provider.AppName} · 容器清单 ({visible.Count})", digest, false, false);
                var payload = Wire.Text(new BundledAppListSuccess(true, provider.AppName, pkg, [.. visible], skippedLocalOnly, skippedBlocked));
                return (payload, [stamp], false, highest);
            }
        }
        catch (DeskError err)
        {
            return MapBundledDeskError(err, provider);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceReadFailure(false, "REVOKED", "读取已取消。")), [], true, null);
        }
    }

    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteBundledReadContainerAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        if (!BundledAppTools.TryParseRead(call, out var parsed, out var parseErr))
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", parseErr)), [], true, null);
        var args = parsed!;

        if (!TryResolveBundledReadProvider(job, args.App, args.ContainerId, ResourceReadOp.ReadContainer,
            out var provider, out var bridge, out var refusal))
            return (refusal!, [], true, null);

        var revision = bridge!.AgentReadRevision(provider!.AppIdentity);
        bool StillAllowed() => BundledReadCurrent(bridge, provider, job, token, revision, args.ContainerId);

        try
        {
            var data = await bridge!.ReadContainerAsync(provider!.AppKey, provider.AppGeneration, args.ContainerId, StillAllowed, token)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (!StillAllowed())
                    throw new DeskError("WIRING_ENDED");
                Check(job, files: false);
                if (data.Container == null || data.Container.Id != args.ContainerId)
                    return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "未找到该容器。")), [], true, null);
                var sens = ResourceGrantPolicy.ParseSensitivityFailClosed(data.Sensitivity);
                var modelMax = ReferenceLimit(job.Model);
                var egressAllowed = SensitivityPolicy.AllowsEgress(sens, modelMax);
                if (!ResourceGrantPolicy.DeliverBundledEgress(
                    wiringConfirmed: true, modeStillDefault: true, containerBlocked: false,
                    sameSession: true, sameAppIdentity: true, sameAppGeneration: true,
                    egressAllowed, hostPointerOnly: true))
                {
                    return (Wire.Text(new ResourceReadFailure(false, "WATERMARK_EXCEEDED",
                        "该容器已设为「仅本机」，密级超出当前云端模型允许的外发等级，已拒绝交付给模型。")), [], true, null);
                }
                TrackBundledRead(job, provider, revision, [args.ContainerId]);
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(provider.AppIdentity, ResourceGrantPolicy.InterfaceId, args.ContainerId);
                var pkg = provider.AppIdentity.Split('@')[0];
                var digest = string.IsNullOrEmpty(data.Digest) ? Wire.Digest(data) : data.Digest;
                var stamp = new SourceStamp(
                    Wire.Digest(new ResourceIdentityDigest(provider.AppIdentity, args.ContainerId))[..32],
                    $"{provider.AppName} · {data.Container.Name} ({data.Container.Id})",
                    digest, false, false);
                var payload = Wire.Text(new BundledAppReadSuccess(true,
                    new BundledAppReadSource(provider.AppName, provider.AppIdentity, pkg, provider.AppGeneration,
                        provider.InterfaceId, data.Container.Id, data.Container.Name, digest),
                    data.Items.Select(i => new ResourceReadRow(
                        i.Id, i.Title, i.Body ?? "", i.Digest,
                        ResourceGrantTools.BuildCitationPointer(EffectiveReferenceRegistry, provider.AppIdentity, args.ContainerId, i.Id),
                        i.Truncated ? true : null)).ToArray(),
                    FormatSensitivityTag(sens),
                    data.Container.ItemCount > data.Items.Length ? data.Container.ItemCount - data.Items.Length : null));
                return (payload, [stamp], false, sens);
            }
        }
        catch (DeskError err)
        {
            return MapBundledDeskError(err, provider);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceReadFailure(false, "REVOKED", "读取已取消。")), [], true, null);
        }
    }

    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteBundledSearchAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        if (!BundledAppTools.TryParseSearch(call, out var parsed, out var parseErr))
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", parseErr)), [], true, null);
        var args = parsed!;

        if (!TryResolveBundledReadProvider(job, args.App, args.ContainerId, ResourceReadOp.Search,
            out var provider, out var bridge, out var refusal))
            return (refusal!, [], true, null);

        var revision = bridge!.AgentReadRevision(provider!.AppIdentity);
        bool StillAllowed() => BundledReadCurrent(bridge, provider, job, token, revision, args.ContainerId);

        try
        {
            var data = await bridge!.SearchAsync(
                provider!.AppKey, provider.AppGeneration, args.ContainerId, args.Query, args.Cursor, StillAllowed, token)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (!StillAllowed())
                    throw new DeskError("WIRING_ENDED");
                Check(job, files: false);
                if (data.Container == null || data.Container.Id != args.ContainerId)
                    return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "未找到该容器。")), [], true, null);
                var sens = ResourceGrantPolicy.ParseSensitivityFailClosed(data.Sensitivity);
                var modelMax = ReferenceLimit(job.Model);
                var egressAllowed = SensitivityPolicy.AllowsEgress(sens, modelMax);
                if (!ResourceGrantPolicy.DeliverBundledEgress(
                    wiringConfirmed: true, modeStillDefault: true, containerBlocked: false,
                    sameSession: true, sameAppIdentity: true, sameAppGeneration: true,
                    egressAllowed, hostPointerOnly: true))
                {
                    return (Wire.Text(new ResourceReadFailure(false, "WATERMARK_EXCEEDED",
                        "该容器已设为「仅本机」，搜索结果密级超出当前云端模型允许的外发等级，已拒绝交付。")), [], true, null);
                }
                TrackBundledRead(job, provider, revision, [args.ContainerId]);
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(provider.AppIdentity, ResourceGrantPolicy.InterfaceId, args.ContainerId);
                var limit = ResourceGrantPolicy.ClampSearchLimit(data.Hits.Length);
                var rows = new List<ResourceSearchHitRow>(limit);
                for (var i = 0; i < limit; i++)
                {
                    var h = data.Hits[i];
                    if (!ResourceGrantTools.ValidResourceId(h.ItemId) || h.Start < 0 || h.End < h.Start) continue;
                    var pointer = ResourceGrantTools.BuildCitationPointer(EffectiveReferenceRegistry,
                        provider.AppIdentity, args.ContainerId, h.ItemId, h.Start, h.End);
                    rows.Add(new ResourceSearchHitRow(h.ItemId, h.ItemTitle, h.Start, h.End, h.Snippet, h.Digest, pointer));
                }
                var pkg = provider.AppIdentity.Split('@')[0];
                var searchDigest = Wire.Digest(data);
                var stamp = new SourceStamp(
                    Wire.Digest(new ResourceIdentityDigest(provider.AppIdentity, args.ContainerId))[..32],
                    $"{provider.AppName} · {data.Container.Name} ({data.Container.Id})",
                    searchDigest, false, false);
                var payload = Wire.Text(new BundledAppSearchSuccess(true,
                    new BundledAppReadSource(provider.AppName, provider.AppIdentity, pkg, provider.AppGeneration,
                        provider.InterfaceId, data.Container.Id, data.Container.Name, searchDigest),
                    args.Query, [.. rows],
                    string.IsNullOrEmpty(data.NextCursor) ? null : data.NextCursor,
                    FormatSensitivityTag(sens)));
                return (payload, [stamp], false, sens);
            }
        }
        catch (DeskError err)
        {
            return MapBundledDeskError(err, provider);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceReadFailure(false, "REVOKED", "搜索已取消。")), [], true, null);
        }
    }

    private async Task<(string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark)> ExecuteBundledReadItemAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        if (!BundledAppTools.TryParseReadItem(call, out var parsed, out var parseErr))
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", parseErr)), [], true, null);
        var args = parsed!;

        if (!TryResolveBundledReadProvider(job, args.App, args.ContainerId, ResourceReadOp.ReadItem,
            out var provider, out var bridge, out var refusal))
            return (refusal!, [], true, null);

        var revision = bridge!.AgentReadRevision(provider!.AppIdentity);
        bool StillAllowed() => BundledReadCurrent(bridge, provider, job, token, revision, args.ContainerId);

        try
        {
            var data = await bridge!.ReadItemAsync(
                provider!.AppKey, provider.AppGeneration, args.ContainerId, args.ItemId, args.Start, args.End, StillAllowed, token)
                .ConfigureAwait(false);
            lock (sync)
            {
                if (!StillAllowed())
                    throw new DeskError("WIRING_ENDED");
                Check(job, files: false);
                if (data.Container == null || data.Container.Id != args.ContainerId ||
                    data.Item == null || data.Item.Id != args.ItemId)
                    return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "未找到该条目。")), [], true, null);

                var sens = ResourceGrantPolicy.ParseSensitivityFailClosed(data.Sensitivity);
                var modelMax = ReferenceLimit(job.Model);
                var egressAllowed = SensitivityPolicy.AllowsEgress(sens, modelMax);
                if (!ResourceGrantPolicy.DeliverBundledEgress(
                    wiringConfirmed: true, modeStillDefault: true, containerBlocked: false,
                    sameSession: true, sameAppIdentity: true, sameAppGeneration: true,
                    egressAllowed, hostPointerOnly: true))
                {
                    return (Wire.Text(new ResourceReadFailure(false, "WATERMARK_EXCEEDED",
                        "该条目所属容器已设为「仅本机」，密级超出当前云端模型允许的外发等级，已拒绝交付。")), [], true, null);
                }

                var wholeDigest = !string.IsNullOrEmpty(data.Digest) ? data.Digest : data.Item.Digest;
                var actualRange = data.Range ?? new ExternalResourceRange(args.Start ?? 0, args.Start ?? 0);
                var totalLength = data.TotalLength ?? actualRange.End;
                var rangeVerdict = ResourceGrantPolicy.CheckRange(
                    startNonNeg: actualRange.Start >= 0,
                    endGeStart: actualRange.End >= actualRange.Start,
                    startWithinTotal: actualRange.Start <= totalLength,
                    boundarySafe: true);
                if (rangeVerdict != ResourceRangeVerdict.Valid)
                    return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_FAILED", "提供方返回的码点范围无效。")), [], true, null);

                var itemKey = (provider.AppIdentity, args.ContainerId, data.Item.Id);
                var expectedMatches = string.IsNullOrEmpty(args.ExpectedDigest) ||
                    string.Equals(args.ExpectedDigest, wholeDigest, StringComparison.Ordinal);
                var priorMatches = actualRange.Start == 0 ||
                    !job.ItemReadDigests.TryGetValue(itemKey, out var priorDigest) ||
                    string.Equals(priorDigest, wholeDigest, StringComparison.Ordinal);
                var mergeVerdict = ResourceGrantPolicy.MergeChunk(
                    rangeOk: true, contiguous: true, sameWholeDigest: expectedMatches && priorMatches);
                if (mergeVerdict == ResourceChunkMergeVerdict.ResetOnDigestChange)
                {
                    job.ItemReadDigests.Remove(itemKey);
                    return (Wire.Text(new ResourceDigestChangedFailure(
                        false, "DIGEST_CHANGED",
                        "条目内容在分段读取期间已变化，严禁拼接不同版本，请丢弃已读片段并从 start=0 重新读取。",
                        wholeDigest, totalLength)), [], true, null);
                }

                if (actualRange.Start == 0 || !job.ItemReadDigests.ContainsKey(itemKey))
                    job.ItemReadDigests[itemKey] = wholeDigest;
                TrackBundledRead(job, provider, revision, [args.ContainerId]);
                if (!job.Session.Incognito)
                    bridge.RecordAppTouch(provider.AppIdentity, ResourceGrantPolicy.InterfaceId, args.ContainerId);

                var pkg = provider.AppIdentity.Split('@')[0];
                var pointer = ResourceGrantTools.BuildCitationPointer(EffectiveReferenceRegistry,
                    provider.AppIdentity, args.ContainerId, data.Item.Id, actualRange.Start, actualRange.End);
                var stamp = new SourceStamp(
                    Wire.Digest(new ResourceIdentityDigest(provider.AppIdentity, args.ContainerId))[..32],
                    $"{provider.AppName} · {data.Container.Name} / {data.Item.Title} ({actualRange.Start}..{actualRange.End})",
                    wholeDigest, false, false);
                var payload = Wire.Text(new BundledAppReadItemSuccess(true,
                    new BundledAppReadSource(provider.AppName, provider.AppIdentity, pkg, provider.AppGeneration,
                        provider.InterfaceId, data.Container.Id, data.Container.Name, wholeDigest),
                    data.Item.Id, data.Item.Title, data.Item.Body ?? "",
                    actualRange, totalLength, data.NextStart,
                    wholeDigest, data.Item.ContentDigest ?? "", pointer, FormatSensitivityTag(sens)));
                return (payload, [stamp], false, sens);
            }
        }
        catch (DeskError err)
        {
            return MapBundledDeskError(err, provider);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new ResourceReadFailure(false, "REVOKED", "读取已取消。")), [], true, null);
        }
    }

    private static (string Output, SourceStamp[] Sources, bool Failed, SensitivityLevel? Watermark) MapBundledDeskError(
        DeskError err, ExternalResourceProvider? provider)
    {
        if (err.Code == "PROVIDER_STOPPED")
            return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_STOPPED",
                provider?.HasWorker == true ? "提供方后台程序暂不可用，已拒绝读取。" : "提供方页面未打开，已拒绝读取。")), [], true, null);
        if (err.Code is "WIRING_ENDED" or "REVOKED")
            return (Wire.Text(new ResourceReadFailure(false, err.Code, "权限或应用版本在读取期间已变化，结果未交付。")), [], true, null);
        if (err.Code == "BAD_INPUT")
            return (Wire.Text(new ResourceReadFailure(false, "BAD_INPUT", "请求参数无效或越界。")), [], true, null);
        if (err.Code == "PROVIDER_FAILED")
            return (Wire.Text(new ResourceReadFailure(false, "PROVIDER_FAILED", "提供方未能完成这次读取，请稍后重试。")), [], true, null);
        return (Wire.Text(new ResourceReadFailure(false, "(MISSING)", "找不到该容器或已关闭默认只读权限。")), [], true, null);
    }
}
