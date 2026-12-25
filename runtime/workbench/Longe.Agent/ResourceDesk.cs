using System.Text.Json;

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
        GrantLedger ledger)
    {
        internal ResourceGrantMeta Meta { get; private set; } = meta;
        internal AuthorizationProvenance Provenance { get; private set; } = provenance;
        internal GrantLedger Ledger { get; } = ledger;
        internal bool Revoked { get; private set; }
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
            Ledger.TryApply(GrantAction.Consume, seq, Provenance);
            Provenance = Ledger.Provenance ?? Provenance;
            Meta = Meta with { State = "consumed" };
        }
    }

    private readonly Dictionary<string, List<LiveResourceGrant>> resourceGrants = new(StringComparer.Ordinal);
    private readonly object resourceSync = new();

    private IReadOnlyList<ExternalResourceProvider> WiredResourceProviders() =>
        binding.ExternalResources?.ListProviders() ?? [];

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
                if (provider == null || provider.AppGeneration != g.Meta.AppGeneration) continue;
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
    }

    private void CancelJobsUsingResource(IReadOnlyCollection<LiveResourceGrant> invalidated)
    {
        if (invalidated.Count == 0) return;
        var ids = invalidated.Select(g => g.Meta.GrantId).ToHashSet(StringComparer.Ordinal);
        lock (sync)
        {
            foreach (var job in active.Values.Where(j =>
                j.Snapshot.ExternalTools?.Any(t => ids.Contains(t.GrantId)) == true).ToArray())
                Cancel(job, "REVOKED");
        }
    }

    private ExternalToolCapability[] ResourceCapabilitiesFor(Conversation session, string executor)
    {
        var g = ActiveResourceGrant(session, executor);
        if (g == null) return [];
        var provider = LiveProviderFor(g.Meta.AppIdentity, g.Meta.AppKey);
        if (provider == null) return [];
        var avail = provider.Usable ? CapabilityAvailability.Available : CapabilityAvailability.Unavailable;
        var verif = provider.Usable ? VerificationStatus.Verified : VerificationStatus.Unverified;
        return [new ExternalToolCapability(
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
            avail,
            verif)];
    }

    // Trusted Host UI: list wired providers for longe.resource.read@1.
    private object ResourceProviders(ResourceProvidersInput input)
    {
        var s = log.Read(input.Session);
        var providers = WiredResourceProviders();
        var model = Resolve(s);
        return new
        {
            session = s.Id,
            executor = s.Executor,
            externalModel = model?.Profile.External ?? false,
            modelLabel = model?.Profile.Label ?? s.Model,
            providers = providers.Select(p => new
            {
                p.AppKey, p.AppIdentity, p.AppName, p.Publisher, p.AppGeneration,
                p.InterfaceId, p.StatusCode, p.Usable, p.ProviderUp
            }).ToArray()
        };
    }

    // Trusted Host UI: fetch container list from one wired provider (NEVER exposed to sandbox or Agent).
    private async Task<object> ResourceContainersAsync(ResourceContainersInput input, CancellationToken token)
    {
        ExternalResourceProvider provider;
        IExternalResourceBridge bridge;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            _ = log.Read(input.Session);
            bridge = binding.ExternalResources ?? throw new DeskError("WIRING_MISSING");
            provider = bridge.ListProviders().FirstOrDefault(p => p.AppKey == input.ProviderKey)
                ?? throw new DeskError("WIRING_MISSING");
        }
        var containers = await bridge.ListContainersAsync(provider.AppKey, provider.AppGeneration, null, token)
            .ConfigureAwait(false);
        return new
        {
            provider = new
            {
                provider.AppKey, provider.AppIdentity, provider.AppName, provider.Publisher,
                provider.AppGeneration, provider.InterfaceId, provider.StatusCode, provider.Usable
            },
            containers
        };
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
        var model = Resolve(s) ?? throw new DeskError("MODEL");
        var editor = ReadEditor();
        var grantView = View(s).Grant;
        var until = Now.AddMinutes(30);
        var grantId = Wire.Id();
        var revision = Wire.Id();
        var label = string.IsNullOrWhiteSpace(input.ResourceLabel) ? input.ResourceId : Wire.Plain(input.ResourceLabel.Trim(), 80);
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
        ledger.TryApply(GrantAction.Approve, s.Seq, provenance);
        var live = new LiveResourceGrant(meta, ledger.Provenance ?? provenance, ledger);
        lock (resourceSync)
        {
            if (!resourceGrants.TryGetValue(s.Id, out var list))
                resourceGrants[s.Id] = list = [];
            foreach (var old in list.Where(x => !x.Revoked && x.Ledger.State == GrantState.Approved))
                old.MarkRevoked(s.Seq, Now);
            list.Add(live);
        }
        return DescribeResourceState(s);
    }

    // Trusted Host UI: revoke resource grant immediately, even during STORAGE_PAUSED (Host R-27).
    private object RevokeResource(ResourceRevokeInput input)
    {
        var s = log.Read(input.Session);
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
        return new { revoked = revokedNow.Count, state = DescribeResourceState(s) };
    }

    // Read-only state projection safe for both trusted UI and sandboxed workbench page.
    // NEVER exposes unauthorized containers, note bodies, or other sessions' grants.
    private object DescribeResourceState(Conversation s)
    {
        var latest = LatestResourceGrant(s);
        var hasProviders = WiredResourceProviders().Count > 0;
        if (latest == null)
        {
            // Check historical journal record after restart/reinstall without ever resurrecting it as active!
            var historical = s.OwnEvents.LastOrDefault(e => e.Item.ResourceGrant != null)?.Item.ResourceGrant;
            if (historical == null) return new { hasGrant = false, hasProviders };
            var liveProv = LiveProviderFor(historical.AppIdentity, historical.AppKey);
            var status = liveProv == null ? "void" :
                liveProv.AppGeneration != historical.AppGeneration ? "stale" :
                s.OwnEvents.Any(e => e.Item.Kind == "resourceRevoked" && e.Item.ResourceGrant?.GrantId == historical.GrantId) ? "revoked" :
                "expired";
            return new
            {
                hasGrant = true, hasProviders, usable = false, status,
                grantId = historical.GrantId,
                appName = historical.AppName,
                appIdentity = historical.AppIdentity,
                appGeneration = historical.AppGeneration,
                resourceId = historical.ResourceId,
                resourceLabel = historical.ResourceLabel,
                action = historical.Action,
                executor = historical.Executor,
                interfaceId = historical.InterfaceId,
                providerStatus = liveProv?.StatusCode ?? "WIRING_MISSING"
            };
        }
        var prov = LiveProviderFor(latest.Meta.AppIdentity, latest.Meta.AppKey);
        var sameGen = prov != null && prov.AppGeneration == latest.Meta.AppGeneration;
        var state = latest.Revoked ? "revoked" :
            latest.Ledger.State == GrantState.Consumed ? "consumed" :
            Now >= latest.Meta.Until ? "expired" :
            prov == null ? "void" :
            !sameGen ? "stale" :
            !prov.Usable ? "stopped" : "approved";
        var usable = state == "approved" && sameGen && prov!.Usable && latest.Meta.Executor == s.Executor;
        return new
        {
            hasGrant = true, hasProviders, usable, status = state,
            grantId = latest.Meta.GrantId,
            appName = latest.Meta.AppName,
            appIdentity = latest.Meta.AppIdentity,
            appGeneration = latest.Meta.AppGeneration,
            resourceId = latest.Meta.ResourceId,
            resourceLabel = latest.Meta.ResourceLabel,
            action = latest.Meta.Action,
            executor = latest.Meta.Executor,
            interfaceId = latest.Meta.InterfaceId,
            providerStatus = prov?.StatusCode ?? "WIRING_MISSING"
        };
    }

    private object ResourceStateFor(ResourceStatusInput input) =>
        DescribeResourceState(log.Read(input.Session));

    // Trusted Host-only wrapper for resourceContainers so AgentDesk.Invoke stays synchronous while Host calls async.
    public async Task<object> ResourceContainersHostAsync(JsonElement input, CancellationToken token)
    {
        var req = input.Input<ResourceContainersInput>();
        return await ResourceContainersAsync(req, token).ConfigureAwait(false);
    }

    // M6 #136, R-3 / R-7. Executes one read_resource tool call against the bound single-resource grant.
    // Re-verifies every binding before consuming the #62 receipt AND again before returning the result.
    private async Task<(string Output, SourceStamp[] Sources, bool Failed)> ExecuteResourceReadAsync(
        Job job, ToolCall call, CancellationToken token)
    {
        ReadResourceArgs args;
        if (!ResourceGrantTools.TryParse(call, out var parsed, out var parseErr))
            return (Wire.Text(new { ok = false, code = "BAD_INPUT", error = parseErr }), [], true);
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
                return (Wire.Text(new { ok = false, code = ResourceGrantTools.DescribeDenied(verdict), error = ResourceGrantTools.DescribeChinese(verdict) }), [], true);
            }
            provider = LiveProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            var isRead = args.EffectiveAction == ResourceGrantPolicy.ReadAction;
            var sameResource = args.EffectiveResourceId == candidate.Meta.ResourceId;
            var sameExec = job.Executor == candidate.Meta.Executor && job.Executor == "longe";
            var sameSession = candidate.Provenance.SessionId == job.Session.Id;
            var sameIdentity = provider != null && provider.AppIdentity == candidate.Meta.AppIdentity;
            var sameGen = provider != null && provider.AppGeneration == candidate.Meta.AppGeneration;
            var wiringUsable = provider != null && provider.Usable;
            var snapValid = !candidate.Revoked && Now < candidate.Meta.Until &&
                (job.Snapshot.ExternalTools?.Any(t => t.GrantId == candidate.Meta.GrantId &&
                    t.ResourceId == candidate.Meta.ResourceId && t.AppGeneration == candidate.Meta.AppGeneration) == true);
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
                    ? "提供该资料的应用页面尚未打开，已拒绝读取。"
                    : ResourceGrantTools.DescribeChinese(verdictCheck);
                return (Wire.Text(new { ok = false, code, error = message }), [], true);
            }
            // #62. Transition Approved -> Consumed at most once before calling provider.
            linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (resourceSync)
            {
                if (candidate.Revoked || candidate.Ledger.State != GrantState.Approved)
                {
                    linked.Dispose();
                    return (Wire.Text(new { ok = false, code = "REVOKED:GRANT_UNAVAILABLE", error = ResourceGrantTools.DescribeChinese(ResourceReadVerdict.DenyState) }), [], true);
                }
                candidate.InFlight = linked;
                candidate.MarkConsumed(job.Session.Seq);
            }
        }

        bool StillAllowed()
        {
            if (closed || linked.IsCancellationRequested || candidate.Revoked) return false;
            var p = LiveProviderFor(candidate.Meta.AppIdentity, candidate.Meta.AppKey);
            return ResourceGrantPolicy.DeliverResult(
                candidate.Revoked, p?.Usable == true, candidate.Provenance.SessionId == job.Session.Id,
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
                    return (Wire.Text(new { ok = false, code = "DENIED:CROSS_RESOURCE", error = "未找到已授权的容器，已拒绝读取。" }), [], true);
                var digest = string.IsNullOrEmpty(data.Digest) ? Wire.Digest(data) : data.Digest;
                var stamp = new SourceStamp(
                    Wire.Digest(new { candidate.Meta.AppIdentity, candidate.Meta.ResourceId })[..32],
                    $"{candidate.Meta.AppName} · {data.Container.Name} ({data.Container.Id})",
                    digest, false, false);
                var payload = Wire.Text(new
                {
                    ok = true,
                    source = new
                    {
                        provider = candidate.Meta.AppName,
                        appIdentity = candidate.Meta.AppIdentity,
                        appGeneration = candidate.Meta.AppGeneration,
                        interfaceId = candidate.Meta.InterfaceId,
                        grantId = candidate.Meta.GrantId,
                        bookId = data.Container.Id,
                        bookName = data.Container.Name,
                        digest
                    },
                    items = data.Items.Select(i => new { id = i.Id, title = i.Title, body = i.Body ?? "", digest = i.Digest }).ToArray()
                });
                return (payload, [stamp], false);
            }
        }
        catch (DeskError err)
        {
            return (Wire.Text(new { ok = false, code = err.Code, error = err.Code is "WIRING_ENDED" or "REVOKED"
                ? "授权或应用版本在读取期间已变化，结果未交付。" : err.Code == "PROVIDER_STOPPED"
                ? "提供方页面未打开，已拒绝读取。" : "读取失败。" }), [], true);
        }
        catch (OperationCanceledException)
        {
            return (Wire.Text(new { ok = false, code = "REVOKED", error = "授权已撤回，迟到结果未交付。" }), [], true);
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
}
