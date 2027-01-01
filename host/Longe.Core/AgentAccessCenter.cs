using System.Globalization;
using System.Text.Json;

namespace Longe.Core;

// D-130, Host R-98, Workbench R-67.
// Host-owned Agent Access policy, per-container block list, and bounded non-incognito usage log
// persisted in `<profileHome>/agent-access-v1.json` (independent file; zero changes to legacy
// wiring/preferences files to preserve D-16 / D-103 compatibility).

public sealed record AgentAccessContainerView(
    string Id,
    string Name,
    int ItemCount,
    string UpdatedAt,
    string Sensitivity,
    bool Blocked,
    bool SupportsSensitivity,
    int UsedCount,
    string? LastUsedAt);

public sealed record AgentAccessEntryView(
    string Id,
    string PackageId,
    string AppKey,
    string AppIdentity,
    string AppName,
    string Publisher,
    bool IsBundled,
    string AppState,
    string InterfaceId,
    string CapabilityKind,
    string CapabilityLabel,
    string GrantSource,
    string AgentId,
    string AgentName,
    string WiringStatus,
    string Mode,
    bool EffectiveEnabled,
    int UsedCount,
    string? LastUsedAt,
    int ContainerCount,
    int AllowedContainerCount,
    int LocalOnlyContainerCount,
    int BlockedContainerCount,
    bool SupportsModeChoice,
    bool SupportsContainers,
    AgentAccessContainerView[] Containers);

public sealed record AgentAccessAgentView(
    string Id,
    string Name,
    string Summary,
    bool CanAccessApps);

public sealed record AgentAccessSnapshotView(
    int Days,
    int AllowedCount,
    int UsedCount,
    int UnusedCount,
    int TurnedOffCount,
    AgentAccessAgentView[] Agents,
    AgentAccessEntryView[] Entries);

public sealed record AgentAccessModeInput(
    string PackageId,
    string InterfaceId,
    string Mode,
    int? Days = null,
    string? AppKey = null);

public sealed record AgentContainerAccessInput(
    string PackageId,
    string ContainerId,
    string Access,
    int? Days = null,
    string? AppKey = null);

public sealed record AgentTurnOffUnusedInput(
    int? Days = null,
    string? PackageId = null,
    string? InterfaceId = null,
    string? AppKey = null);

internal sealed record AgentTouchRecord(string PackageId, string InterfaceId, string[] ContainerIds, DateTimeOffset At);

// R-98. Change only copies. Failed writes must not alter the live policy.
internal sealed record AgentAccessDocument(
    int Schema,
    Dictionary<string, string> ReadModes,
    HashSet<string> BlockedContainers,
    List<AgentTouchRecord> Touches);

internal sealed record WhiteboardSensitivityWire(string BoardId, string Sensitivity);
internal sealed record ShiyeBookSensitivityWire(string BookId, string Sensitivity, long Revision);
internal sealed record ShiyeManuscriptSensitivityWire(string ManuscriptId, string Sensitivity, long Revision);

public sealed partial class ApplicationCenter
{
    private const int MaxAgentAccessTouches = 2000;
    private const int MaxAgentAccessRetentionDays = 90;
    private const string AgentAccessFile = "agent-access-v1.json";
    private readonly object agentAccessGate = new();
    private AgentAccessDocument? agentAccessDoc;
    private bool agentAccessLoaded;

    private static readonly string[] AgentInterfaces =
    [
        Admission.ResourceReadInterface,
        Admission.ResourceWriteInterface,
        Admission.CalendarReminderInterface,
        LibraryInterface
    ];

    // Like the wiring ledger, only an absent policy is a fresh start. A malformed,
    // unreadable or newer file stays intact and denies reads until it can be recovered.
    private AgentAccessDocument? TryReadAgentAccessUnlocked()
    {
        if (agentAccessLoaded) return agentAccessDoc;
        agentAccessLoaded = true;
        try
        {
            if (!DevelopmentProfile.Stored(home, AgentAccessFile))
                return agentAccessDoc = new(1, new(StringComparer.Ordinal), new(StringComparer.Ordinal), []);
            var doc = DevelopmentProfile.Load<AgentAccessDocument>(home, AgentAccessFile, 4 * 1024 * 1024);
            if (doc is { Schema: 1, ReadModes: not null, BlockedContainers: not null, Touches: not null } &&
                doc.ReadModes.All(m => !string.IsNullOrWhiteSpace(m.Key) && m.Value is "off" or "default" or "manual") &&
                doc.BlockedContainers.All(k => k != null && k.IndexOf('/') > 0 && !k.EndsWith('/')) &&
                doc.Touches.All(t => t != null && t.ContainerIds != null && !string.IsNullOrWhiteSpace(t.PackageId) && !string.IsNullOrWhiteSpace(t.InterfaceId)))
                return agentAccessDoc = doc;
        }
        catch (Exception error) when (BadFile(error)) { }
        return null;
    }

    private AgentAccessDocument ReadAgentAccessUnlocked() => TryReadAgentAccessUnlocked() ?? throw new HostError("READ_ONLY");

    private void SaveAgentAccessUnlocked(AgentAccessDocument doc)
    {
        storage?.Require(StorageWork.Change);
        try
        {
            DevelopmentProfile.Store(home, AgentAccessFile, doc);
            agentAccessDoc = doc;
        }
        catch (Exception error) when (BadFile(error))
        {
            throw new HostError(storage?.Report(error, "settings") == true ? "STORAGE_PAUSED" : "READ_ONLY");
        }
    }

    private static string PackageOf(string identity)
    {
        var at = identity.IndexOf('@');
        return at > 0 ? identity[..at] : identity;
    }

    // R-45. Bundled data survives development-key rotations. An external installation
    // using the same package name belongs to its own publisher and never shares policy.
    private string AgentPolicyId(string identity) => Included(identity) != null ? PackageOf(identity) : identity;
    private static string ContainerBlockKey(string policyId, string containerId) => policyId + "/" + containerId;

    public bool IsBundledDefaultReadAllowed(string appIdentity) =>
        !string.IsNullOrWhiteSpace(appIdentity) && Included(appIdentity) != null &&
        ReadModeFor(PackageOf(appIdentity), true) == "default";

    private static string ConfiguredMode(Dictionary<string, string> modes, string policyId, bool bundled) =>
        modes.GetValueOrDefault(policyId) switch
        {
            "off" => "off",
            "manual" => "manual",
            _ => bundled ? "default" : "manual"
        };

    public string ReadModeFor(string packageId, bool isBundled)
    {
        lock (agentAccessGate)
            return TryReadAgentAccessUnlocked() is { } doc
                ? ConfiguredMode(doc.ReadModes, packageId, isBundled) : "off";
    }

    public bool IsContainerBlocked(string appIdentity, string containerId)
    {
        if (string.IsNullOrWhiteSpace(appIdentity) || string.IsNullOrWhiteSpace(containerId)) return true;
        var key = ContainerBlockKey(AgentPolicyId(appIdentity), containerId);
        lock (agentAccessGate)
            return TryReadAgentAccessUnlocked()?.BlockedContainers.Contains(key) ?? true;
    }

    public string[] BlockedAgentContainers(string appIdentity)
    {
        var prefix = AgentPolicyId(appIdentity) + "/";
        lock (agentAccessGate)
            return ReadAgentAccessUnlocked().BlockedContainers.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .Select(k => k[prefix.Length..]).ToArray();
    }

    /// <summary>R-98. Non-incognito calls only. No content or titles are retained.</summary>
    public void RecordAgentTouch(string appIdentity, string interfaceId, string? containerId = null) =>
        RecordAgentRead(appIdentity, interfaceId, string.IsNullOrWhiteSpace(containerId) ? [] : [containerId]);

    // One invocation can find entries in several calendar months. Count it once for the app
    // while retaining each touched month for the per-container “unused” check (R-98).
    public void RecordAgentRead(string appIdentity, string interfaceId, string[] containerIds)
    {
        if (unavailable || string.IsNullOrWhiteSpace(appIdentity) || string.IsNullOrWhiteSpace(interfaceId)) return;
        if (storage?.Admits(StorageWork.Change) == false) return;
        var policyId = AgentPolicyId(appIdentity);
        lock (agentAccessGate)
        {
            var doc = TryReadAgentAccessUnlocked();
            if (doc == null) return;
            var now = DateTimeOffset.UtcNow;
            var cutoff = now.AddDays(-MaxAgentAccessRetentionDays);
            var touches = doc.Touches.Where(t => t.At >= cutoff).TakeLast(MaxAgentAccessTouches - 1).ToList();
            touches.Add(new(policyId, interfaceId, containerIds.Distinct(StringComparer.Ordinal).ToArray(), now));
            try { SaveAgentAccessUnlocked(doc with { Touches = touches }); }
            catch (HostError) { } // Failed telemetry must never fail a tool call.
        }
    }

    private static int NormalizeDays(int? days) => days switch
    {
        7 => 7,
        90 => 90,
        _ => 30
    };

    private static (string Kind, string Label) DescribeCapability(string iface) => iface switch
    {
        Admission.ResourceReadInterface => ("read", "读取"),
        Admission.ResourceWriteInterface => ("write", "提议写入"),
        Admission.CalendarReminderInterface => ("remind", "提议提醒"),
        LibraryInterface => ("skills", "使用技能"),
        _ => ("other", iface)
    };

    private sealed record CandidateRow(
        string PackageId,
        string AppKey,
        string AppIdentity,
        string AppName,
        string Publisher,
        bool IsBundled,
        string AppState,
        string InterfaceId,
        string WiringStatus,
        bool WiringUsable,
        bool HasWorker,
        long AppGeneration,
        string? WorkbenchKey,
        long WorkbenchGeneration,
        bool HasLiveConsent);

    public async Task<AgentAccessSnapshotView> AgentAccessSnapshotAsync(int? requestedDays = 30, CancellationToken token = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var days = NormalizeDays(requestedDays);
        var since = DateTimeOffset.UtcNow.AddDays(-days);

        List<CandidateRow> candidates = [];
        AgentAccessDocument doc;
        lock (agentAccessGate) doc = ReadAgentAccessUnlocked();
        var touches = doc.Touches.Where(t => t.At >= since).ToLookup(t => (t.PackageId, t.InterfaceId));

        lock (crossApp)
        {
            var wbId = BundledWorkbenchIdentity();
            var wbKey = wbId == null ? null : Key(wbId);
            WiringNode? wbNode = null;
            if (wbKey != null && slots.TryGetValue(wbKey, out var wbSlot))
                wbNode = wbSlot.Service.WiringNode(serving: true);

            foreach (var pair in slots.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var slot = pair.Value;
                var desc = slot.Service.Describe(out var meta);
                if (desc.State is "fresh" or "removed") continue;
                var identity = slot.Label.Identity;
                var pkg = PackageOf(identity);
                if (pkg == "ai.longe.workbench") continue;
                var isBundled = Included(identity) != null;
                var providerNode = Side(identity, provider: true);
                var hasWorker = slot.Worker.Current(providerNode.Generation) != null;
                var appName = meta?.Name ?? slot.Label.Name;
                var publisher = desc.Publisher ?? "";

                foreach (var iface in AgentInterfaces)
                {
                    if (slot.Service.Provided(iface) == null) continue;
                    WiringConsent? consent = null;
                    var wStatus = "missing";
                    var usable = false;
                    if (wbNode != null && wiring != null)
                    {
                        consent = wiring.Consents.FirstOrDefault(c =>
                            c.User == wbNode.Id && c.Provider == identity && c.Interface == iface &&
                            Wiring.Live(wbNode, providerNode, c));
                        if (consent != null)
                        {
                            var st = Wiring.Status(wbNode, providerNode, consent);
                            usable = st == WiringStatus.Usable;
                            wStatus = st switch
                            {
                                WiringStatus.Usable => "usable",
                                WiringStatus.Reconfirm => "reconfirm",
                                WiringStatus.Stopped => "stopped",
                                _ => "missing"
                            };
                        }
                    }
                    candidates.Add(new CandidateRow(
                        pkg, pair.Key, identity, appName, publisher, isBundled, desc.State,
                        iface, wStatus, usable, hasWorker, providerNode.Generation,
                        wbKey, wbNode?.Generation ?? 0, consent != null));
                }
            }
        }

        // Deterministic ordering: bundled apps first (whiteboard, shiye, calendar, skills), then others; read before write/remind.
        static int AppRank(CandidateRow r) => (r.IsBundled, r.PackageId) switch
        {
            (true, "ai.longe.whiteboard") => 0,
            (true, "ai.longe.shiye") => 1,
            (true, "ai.longe.calendar") => 2,
            (true, "ai.longe.skills") => 3,
            (true, _) => 4,
            _ => 5
        };
        static int IfaceRank(string iface) => iface switch
        {
            Admission.ResourceReadInterface => 0,
            Admission.ResourceWriteInterface => 1,
            Admission.CalendarReminderInterface => 2,
            LibraryInterface => 3,
            _ => 4
        };
        candidates.Sort((a, b) =>
        {
            var c = AppRank(a).CompareTo(AppRank(b));
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.PackageId, b.PackageId);
            if (c != 0) return c;
            return IfaceRank(a.InterfaceId).CompareTo(IfaceRank(b.InterfaceId));
        });

        var entries = new List<AgentAccessEntryView>(candidates.Count);
        var allowedTotal = 0;
        var usedTotal = 0;
        var unusedTotal = 0;
        var turnedOffTotal = 0;

        foreach (var c in candidates)
        {
            var (capKind, capLabel) = DescribeCapability(c.InterfaceId);
            var isRead = c.InterfaceId == Admission.ResourceReadInterface;
            var policyId = c.IsBundled ? c.PackageId : c.AppIdentity;
            var mode = !c.HasLiveConsent ? "off" : isRead ? ConfiguredMode(doc.ReadModes, policyId, c.IsBundled) : "on";
            var effectiveEnabled = c.WiringUsable && mode != "off";
            var grantSource = !effectiveEnabled ? "off"
                : isRead && mode == "default" && c.IsBundled ? "bundled_default"
                : isRead && mode == "manual" ? "per_session"
                : c.IsBundled ? "bundled_default" : "manual_wiring";

            var rowTouches = touches[(policyId, c.InterfaceId)].ToArray();
            var rowUsed = rowTouches.Length;
            var rowLastUsed = rowTouches.Length > 0
                ? rowTouches.Max(t => t.At).ToString("O", CultureInfo.InvariantCulture)
                : null;

            var containers = Array.Empty<AgentAccessContainerView>();
            var supportsContainers = isRead && c.HasWorker && c.AppState == "active";
            if (supportsContainers && c.WiringUsable && c.WorkbenchKey != null)
            {
                containers = await FetchContainersBestEffortAsync(c, doc.BlockedContainers, rowTouches, token).ConfigureAwait(false);
            }

            var localOnlyCount = containers.Count(x => !x.Blocked && x.Sensitivity == "secret");
            var blockedCount = containers.Count(x => x.Blocked);
            var allowedContainers = containers.Count(x => !x.Blocked);

            usedTotal += rowUsed;
            if (effectiveEnabled)
            {
                allowedTotal++;
                if (rowUsed == 0) unusedTotal++;
            }
            else
            {
                turnedOffTotal++;
            }

            entries.Add(new AgentAccessEntryView(
                Id: $"{policyId}:{c.InterfaceId}",
                PackageId: c.PackageId,
                AppKey: c.AppKey,
                AppIdentity: c.AppIdentity,
                AppName: c.AppName,
                Publisher: c.Publisher,
                IsBundled: c.IsBundled,
                AppState: c.AppState,
                InterfaceId: c.InterfaceId,
                CapabilityKind: capKind,
                CapabilityLabel: capLabel,
                GrantSource: grantSource,
                AgentId: "longe",
                AgentName: "Longe Agent",
                WiringStatus: c.WiringStatus,
                Mode: mode,
                EffectiveEnabled: effectiveEnabled,
                UsedCount: rowUsed,
                LastUsedAt: rowLastUsed,
                ContainerCount: containers.Length,
                AllowedContainerCount: allowedContainers,
                LocalOnlyContainerCount: localOnlyCount,
                BlockedContainerCount: blockedCount,
                SupportsModeChoice: isRead && c.IsBundled,
                SupportsContainers: supportsContainers,
                Containers: containers));
        }

        AgentAccessAgentView[] agents =
        [
            new("longe", "Longe Agent", "主对话工作台执行者，按右侧策略访问随附与已授权应用", true),
            new("liupei", "六辔 Agent", "严格隔离执行者，不接收随附应用默认读写权限", false)
        ];

        return new AgentAccessSnapshotView(
            Days: days,
            AllowedCount: allowedTotal,
            UsedCount: usedTotal,
            UnusedCount: unusedTotal,
            TurnedOffCount: turnedOffTotal,
            Agents: agents,
            Entries: [.. entries]);
    }

    private async Task<AgentAccessContainerView[]> FetchContainersBestEffortAsync(
        CandidateRow c,
        HashSet<string> blockedSet,
        AgentTouchRecord[] rowTouches,
        CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var empty = JsonDocument.Parse("{}");
            var raw = await CallResourceWiringAsync(c.WorkbenchKey!, c.WorkbenchGeneration, c.AppKey,
                "listContainers", empty.RootElement, null, cts.Token).ConfigureAwait(false);
            if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("containers", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];

            var supportsSens = c.IsBundled && c.PackageId is ("ai.longe.whiteboard" or "ai.longe.shiye");
            var list = new List<AgentAccessContainerView>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                if (!AgentContainerIdValid(id)) continue;
                var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? id : id;
                var count = el.TryGetProperty("itemCount", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out var ic) ? Math.Max(0, ic) : 0;
                var updated = el.TryGetProperty("updatedAt", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? "" : "";
                var sens = el.TryGetProperty("sensitivity", out var sEl) && sEl.ValueKind == JsonValueKind.String &&
                    string.Equals(sEl.GetString(), "public", StringComparison.OrdinalIgnoreCase) ? "public" : "secret";
                var blocked = blockedSet.Contains(ContainerBlockKey(c.IsBundled ? c.PackageId : c.AppIdentity, id));
                var ct = rowTouches.Where(t => t.ContainerIds.Contains(id, StringComparer.Ordinal)).ToArray();
                var last = ct.Length > 0 ? ct.Max(t => t.At).ToString("O", CultureInfo.InvariantCulture) : null;
                list.Add(new AgentAccessContainerView(id, name, count, updated, sens, blocked, supportsSens, ct.Length, last));
            }
            return [.. list];
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HostError or OperationCanceledException or JsonException)
        {
            return [];
        }
    }

    // T-2. Old clients may omit the key only while the package name is unambiguous.
    // A stale key never falls back to a different publisher.
    private Slot AgentTarget(string packageId, string? appKey)
    {
        if (appKey != null && !IsKey(appKey)) throw new HostError("BAD_INPUT", 400);
        var matches = slots.Where(p => (appKey == null || p.Key == appKey) &&
            PackageOf(p.Value.Label.Identity) == packageId &&
            p.Value.Service.Describe(out _).State is not ("fresh" or "removed")).Take(2).ToArray();
        return matches.Length switch
        {
            0 => throw new HostError("NO_APP", 404),
            1 => matches[0].Value,
            _ => throw new HostError("BAD_INPUT", 400)
        };
    }

    public async Task<AgentAccessSnapshotView> SetAgentAccessModeAsync(AgentAccessModeInput input, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ApplyAgentAccessMode(input);
        return await AgentAccessSnapshotAsync(input.Days, token).ConfigureAwait(false);
    }

    private void ApplyAgentAccessMode(AgentAccessModeInput input, DateTimeOffset? unusedSince = null)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || string.IsNullOrWhiteSpace(input.PackageId) || string.IsNullOrWhiteSpace(input.InterfaceId) || string.IsNullOrWhiteSpace(input.Mode))
            throw new HostError("BAD_INPUT", 400);
        var pkg = input.PackageId.Trim();
        var iface = input.InterfaceId.Trim();
        var mode = input.Mode.Trim().ToLowerInvariant();
        var isRead = iface == Admission.ResourceReadInterface;
        if (!AgentInterfaces.Contains(iface, StringComparer.Ordinal) ||
            (isRead ? mode is not ("default" or "manual" or "off") : mode is not ("on" or "off")))
            throw new HostError("BAD_INPUT", 400);

        WiringChange change;
        bool hasConsent;
        lock (crossApp)
        {
            var wbId = BundledWorkbenchIdentity() ?? throw new HostError("NO_APP", 409);
            var wbKey = Key(wbId);
            if (!slots.TryGetValue(wbKey, out var wbSlot)) throw new HostError("NO_APP", 409);
            var wb = wbSlot.Service.WiringNode(serving: true);
            var slot = AgentTarget(pkg, input.AppKey);
            var provider = slot.Service.WiringNode();
            var bundled = Included(provider.Id) != null;
            if (mode == "default" && !bundled) throw new HostError("DENIED", 403);
            if (slot.Service.Provided(iface) == null || wb.Use(iface) == null)
                throw new HostError("INTERFACE_NOT_DECLARED", 400);
            change = new(wbKey, Key(provider.Id), iface, wb.Revision, provider.Revision);
            var ledger = wiring ?? throw new HostError("READ_ONLY");
            var consent = ledger.Consents.FirstOrDefault(c => c.User == wbId && c.Provider == provider.Id && c.Interface == iface);
            hasConsent = consent != null;
            if (mode != "off")
            {
                storage?.Require(StorageWork.Change);
                if (consent != null && (!Wiring.Live(wb, provider, consent) || Wiring.Widened(wb, provider, consent)))
                    throw new HostError("WIRING_RECONFIRM");
            }
            var policyId = bundled ? pkg : provider.Id;
            lock (agentAccessGate)
            {
                var doc = ReadAgentAccessUnlocked();
                if (unusedSince is { } since && doc.Touches.Any(t =>
                    t.PackageId == policyId && t.InterfaceId == iface && t.At >= since)) return;
                // R-27, R-30: when writes are paused, the wiring can still be revoked.
                // Store a new mode before reconnecting so manual never opens a default-read window.
                if (isRead && (mode != "off" || storage?.Admits(StorageWork.Change) != false))
                {
                    var modes = new Dictionary<string, string>(doc.ReadModes, StringComparer.Ordinal) { [policyId] = mode };
                    SaveAgentAccessUnlocked(doc with { ReadModes = modes });
                    if (ConfiguredMode(doc.ReadModes, policyId, bundled) != mode) InvalidateAgentReads(provider.Id);
                }
            }
        }
        if (mode == "off")
        {
            if (hasConsent) RevokeWiring(change);
        }
        else if (!hasConsent) ConfirmWiring(change);
    }

    private static bool AgentContainerIdValid(string id) => id.Length is > 0 and <= 80 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public async Task<AgentAccessSnapshotView> SetAgentContainerAccessAsync(AgentContainerAccessInput input, CancellationToken token = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || string.IsNullOrWhiteSpace(input.PackageId) || string.IsNullOrWhiteSpace(input.ContainerId) || string.IsNullOrWhiteSpace(input.Access))
            throw new HostError("BAD_INPUT", 400);
        var pkg = input.PackageId.Trim();
        var containerId = input.ContainerId.Trim();
        var access = input.Access.Trim().ToLowerInvariant();
        if (access is not ("public" or "secret" or "off") || !AgentContainerIdValid(containerId))
            throw new HostError("BAD_INPUT", 400);

        token.ThrowIfCancellationRequested();
        storage?.Require(StorageWork.Change);
        WiringNode provider;
        lock (crossApp)
        {
            var slot = AgentTarget(pkg, input.AppKey);
            provider = slot.Service.WiringNode();
            if (slot.Service.Provided(Admission.ResourceReadInterface) == null)
                throw new HostError("INTERFACE_NOT_DECLARED", 400);
        }
        var supportsSensitivity = Included(provider.Id) != null && pkg is ("ai.longe.whiteboard" or "ai.longe.shiye");
        if (access == "secret" && !supportsSensitivity) throw new HostError("BAD_INPUT", 400);
        var key = ContainerBlockKey(AgentPolicyId(provider.Id), containerId);
        long revision;
        lock (agentAccessGate)
        {
            ReadAgentAccessUnlocked();
            InvalidateAgentReads(provider.Id);
            revision = AgentReadRevision(provider.Id);
        }
        try
        {
            if (access != "off" && supportsSensitivity)
                await SetWorkerContainerSensitivityAsync(provider, pkg, containerId, access, token).ConfigureAwait(false);
            lock (agentAccessGate)
            {
                // A late reply to an earlier unlock cannot undo a newer block from another window.
                if (access != "off" && revision != AgentReadRevision(provider.Id)) throw new HostError("STALE", 409);
                var doc = ReadAgentAccessUnlocked();
                var blocks = new HashSet<string>(doc.BlockedContainers, StringComparer.Ordinal);
                if (access == "off" ? blocks.Add(key) : blocks.Remove(key))
                    SaveAgentAccessUnlocked(doc with { BlockedContainers = blocks });
            }
        }
        finally { InvalidateAgentReads(provider.Id); }
        return await AgentAccessSnapshotAsync(input.Days, token).ConfigureAwait(false);
    }

    private async Task SetWorkerContainerSensitivityAsync(WiringNode provider, string packageId, string containerId, string sensitivity, CancellationToken token)
    {
        var appKey = Key(provider.Id);
        var gen = provider.Generation;
        if (packageId == "ai.longe.whiteboard")
        {
            var payload = JsonSerializer.SerializeToElement(
                new WhiteboardSensitivityWire(containerId, sensitivity),
                CoreJsonContext.Strict.WhiteboardSensitivityWire);
            var reply = await CallInternalWorkerAsync(appKey, gen, "setSensitivity", payload, token).ConfigureAwait(false);
            if (reply.TryGetProperty("refused", out var rf) && rf.ValueKind == JsonValueKind.String)
                throw new HostError("PROVIDER_FAILED", 409);
            return;
        }

        if (packageId == "ai.longe.shiye")
        {
            if (containerId.StartsWith("ms_", StringComparison.Ordinal))
            {
                var payload = JsonSerializer.SerializeToElement(
                    new ShiyeManuscriptSensitivityWire(containerId, sensitivity, -1),
                    CoreJsonContext.Strict.ShiyeManuscriptSensitivityWire);
                var reply = await CallInternalWorkerAsync(appKey, gen, "setManuscriptSensitivity", payload, token).ConfigureAwait(false);
                if (reply.TryGetProperty("refused", out var rf) && rf.ValueKind == JsonValueKind.String)
                    throw new HostError("PROVIDER_FAILED", 409);
                return;
            }
            var bookPayload = JsonSerializer.SerializeToElement(
                new ShiyeBookSensitivityWire(containerId, sensitivity, -1),
                CoreJsonContext.Strict.ShiyeBookSensitivityWire);
            var bookReply = await CallInternalWorkerAsync(appKey, gen, "setBookSensitivity", bookPayload, token).ConfigureAwait(false);
            if (bookReply.TryGetProperty("refused", out var brf) && brf.ValueKind == JsonValueKind.String)
            {
                // Fallback to manuscript in case an ID does not use ms_ prefix.
                var msPayload = JsonSerializer.SerializeToElement(
                    new ShiyeManuscriptSensitivityWire(containerId, sensitivity, -1),
                    CoreJsonContext.Strict.ShiyeManuscriptSensitivityWire);
                var msReply = await CallInternalWorkerAsync(appKey, gen, "setManuscriptSensitivity", msPayload, token).ConfigureAwait(false);
                if (msReply.TryGetProperty("refused", out var mrf) && mrf.ValueKind == JsonValueKind.String)
                    throw new HostError("PROVIDER_FAILED", 409);
            }
        }
    }

    private async Task<JsonElement> CallInternalWorkerAsync(
        string appKey, long expectedGeneration, string operation, JsonElement input, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (crossApp)
        {
            if (Worker(appKey, expectedGeneration) is not { } target ||
                !Answers(target.Worker.Current(expectedGeneration), false))
                throw new HostError("PROVIDER_STOPPED", 409);
            var structure = target.Lease.Worker?.Operations.FirstOrDefault(o => o.Name == operation)
                ?? throw new HostError("INTERFACE_NOT_DECLARED", 400);
            if (!Shaped(input, structure.Input) || !Written(input))
                throw new HostError("BAD_INPUT", 400);
            if (structure.Effect == "write") storage?.Require(StorageWork.Change);
            target.Worker.Call(null, operation, input.Clone(), WiringLimit, (end, output) =>
            {
                if (end == WorkerEnd.Answered && output is { } value && Shaped(value, structure.Output))
                    tcs.TrySetResult(value.Clone());
                else if (end == WorkerEnd.Refused)
                    tcs.TrySetException(new HostError("PROVIDER_STOPPED", 409));
                else
                    tcs.TrySetException(new HostError("PROVIDER_FAILED", 502));
            });
        }
        return await tcs.Task.WaitAsync(WiringLimit, token).ConfigureAwait(false);
    }

    public async Task<AgentAccessSnapshotView> TurnOffUnusedAgentAccessAsync(AgentTurnOffUnusedInput input, CancellationToken token = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || (input.PackageId == null && (input.AppKey != null || input.InterfaceId != null)) ||
            (input.PackageId != null && (string.IsNullOrWhiteSpace(input.PackageId) ||
                input.InterfaceId is not (null or Admission.ResourceReadInterface))))
            throw new HostError("BAD_INPUT", 400);
        var days = NormalizeDays(input.Days);
        var since = DateTimeOffset.UtcNow.AddDays(-days);
        var snap = await AgentAccessSnapshotAsync(days, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (input.PackageId != null)
        {
            // This button promises to close individual unused containers only. A stopped
            // provider, empty list or refreshed usage count must never revoke the app.
            string identity;
            lock (crossApp) identity = AgentTarget(input.PackageId.Trim(), input.AppKey).Label.Identity;
            var entry = snap.Entries.FirstOrDefault(e => e.AppIdentity == identity && e.InterfaceId == Admission.ResourceReadInterface)
                ?? throw new HostError("INTERFACE_NOT_DECLARED", 400);
            if (!entry.EffectiveEnabled || entry.Containers.Length == 0) return snap;
            var policyId = AgentPolicyId(identity);
            lock (agentAccessGate)
            {
                var doc = ReadAgentAccessUnlocked();
                var used = doc.Touches.Where(t => t.PackageId == policyId && t.InterfaceId == entry.InterfaceId && t.At >= since)
                    .SelectMany(t => t.ContainerIds).ToHashSet(StringComparer.Ordinal);
                var blocks = new HashSet<string>(doc.BlockedContainers, StringComparer.Ordinal);
                foreach (var c in entry.Containers)
                    if (!c.Blocked && c.UsedCount == 0 && !used.Contains(c.Id)) blocks.Add(ContainerBlockKey(policyId, c.Id));
                if (blocks.Count != doc.BlockedContainers.Count)
                {
                    SaveAgentAccessUnlocked(doc with { BlockedContainers = blocks });
                    InvalidateAgentReads(identity);
                }
            }
        }
        else
        {
            foreach (var entry in snap.Entries.Where(e => e.EffectiveEnabled && e.UsedCount == 0))
            {
                token.ThrowIfCancellationRequested();
                ApplyAgentAccessMode(new(entry.PackageId, entry.InterfaceId, "off", days, entry.AppKey), since);
            }
        }
        return await AgentAccessSnapshotAsync(days, token).ConfigureAwait(false);
    }
}
