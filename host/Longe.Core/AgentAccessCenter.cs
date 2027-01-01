using System.Globalization;
using System.Text;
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
    int? Days = null);

public sealed record AgentContainerAccessInput(
    string PackageId,
    string ContainerId,
    string Access,
    int? Days = null);

public sealed record AgentTurnOffUnusedInput(
    int? Days = null,
    string? PackageId = null,
    string? InterfaceId = null);

internal sealed class AgentTouchRecord
{
    public string PackageId { get; set; } = "";
    public string InterfaceId { get; set; } = "";
    public string? ContainerId { get; set; }
    public string At { get; set; } = "";
}

internal sealed class AgentAccessDocument
{
    public int Schema { get; set; } = 1;
    public Dictionary<string, string> ReadModes { get; set; } = new(StringComparer.Ordinal);
    public List<string> BlockedContainers { get; set; } = [];
    public List<AgentTouchRecord> Touches { get; set; } = [];
}

internal sealed record WhiteboardSensitivityWire(string BoardId, string Sensitivity);
internal sealed record ShiyeBookSensitivityWire(string BookId, string Sensitivity, long Revision);
internal sealed record ShiyeManuscriptSensitivityWire(string ManuscriptId, string Sensitivity, long Revision);

public sealed partial class ApplicationCenter
{
    private const int MaxAgentAccessTouches = 2000;
    private const int MaxAgentAccessRetentionDays = 90;
    private const UnixFileMode AgentAccessFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly object agentAccessGate = new();
    private AgentAccessDocument? agentAccessDoc;
    private string AgentAccessPath => Path.Combine(home, "agent-access-v1.json");

    private static readonly string[] AgentInterfaces =
    [
        Admission.ResourceReadInterface,
        Admission.ResourceWriteInterface,
        Admission.CalendarReminderInterface,
        LibraryInterface
    ];

    private AgentAccessDocument ReadAgentAccessUnlocked()
    {
        if (agentAccessDoc != null) return agentAccessDoc;
        try
        {
            if (!File.Exists(AgentAccessPath))
                return agentAccessDoc = new AgentAccessDocument();
            var raw = File.ReadAllBytes(AgentAccessPath);
            var parsed = JsonSerializer.Deserialize(raw, CoreJsonContext.Strict.AgentAccessDocument);
            if (parsed is { Schema: 1 })
            {
                parsed.ReadModes ??= new(StringComparer.Ordinal);
                parsed.BlockedContainers ??= [];
                parsed.Touches ??= [];
                return agentAccessDoc = parsed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable optional policy file degrades safely to empty defaults.
        }
        return agentAccessDoc = new AgentAccessDocument();
    }

    private void SaveAgentAccessUnlocked(AgentAccessDocument doc)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, CoreJsonContext.Strict.AgentAccessDocument);
        var path = AgentAccessPath;
        var part = path + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = AgentAccessFileMode;
            using (var stream = new FileStream(part, opts))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(part, AgentAccessFileMode);
            File.Move(part, path, overwrite: true);
            agentAccessDoc = doc;
        }
        catch
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            throw;
        }
    }

    private static string PackageOf(string identity)
    {
        var at = identity.IndexOf('@');
        return at > 0 ? identity[..at] : identity;
    }

    private static string ContainerBlockKey(string packageId, string containerId) =>
        packageId + "/" + containerId;

    /// <summary>D-130 / Host R-98 / Workbench R-67. Returns whether this bundled application currently
    /// allows automatic default read tools for Longe Agent. Third-party apps ALWAYS return false.</summary>
    public bool IsBundledDefaultReadAllowed(string appIdentity)
    {
        if (string.IsNullOrWhiteSpace(appIdentity) || Included(appIdentity) == null) return false;
        var pkg = PackageOf(appIdentity);
        lock (agentAccessGate)
        {
            var doc = ReadAgentAccessUnlocked();
            return !doc.ReadModes.TryGetValue(pkg, out var mode) || mode == "default";
        }
    }

    /// <summary>D-130 / Host R-98. Returns the owner's configured read mode for one package, enforcing
    /// that third-party packages can never hold `"default"`.</summary>
    public string ReadModeFor(string packageId, bool isBundled)
    {
        lock (agentAccessGate)
        {
            var doc = ReadAgentAccessUnlocked();
            if (doc.ReadModes.TryGetValue(packageId, out var mode))
            {
                if (mode == "off") return "off";
                if (mode == "manual") return "manual";
                if (mode == "default" && isBundled) return "default";
            }
            return isBundled ? "default" : "manual";
        }
    }

    /// <summary>D-130 / Host R-98 / Workbench R-67. True when the owner explicitly blocked a single container
    /// from Agent default access.</summary>
    public bool IsContainerBlocked(string appIdentity, string containerId)
    {
        if (string.IsNullOrWhiteSpace(appIdentity) || string.IsNullOrWhiteSpace(containerId)) return false;
        var key = ContainerBlockKey(PackageOf(appIdentity), containerId);
        lock (agentAccessGate)
        {
            return ReadAgentAccessUnlocked().BlockedContainers.Contains(key, StringComparer.Ordinal);
        }
    }

    /// <summary>D-130 / Host R-98. Records a lightweight non-incognito usage timestamp (no prose/titles)
    /// for real 7/30/90-day usage counts in the Agent Access control panel.</summary>
    public void RecordAgentTouch(string appIdentity, string interfaceId, string? containerId = null)
    {
        if (unavailable || string.IsNullOrWhiteSpace(appIdentity) || string.IsNullOrWhiteSpace(interfaceId)) return;
        if (storage?.Admits(StorageWork.Change) == false) return;
        var pkg = PackageOf(appIdentity);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-MaxAgentAccessRetentionDays);
        var stamp = now.ToString("O", CultureInfo.InvariantCulture);
        lock (agentAccessGate)
        {
            try
            {
                var doc = ReadAgentAccessUnlocked();
                doc.Touches.Add(new AgentTouchRecord
                {
                    PackageId = pkg,
                    InterfaceId = interfaceId,
                    ContainerId = string.IsNullOrWhiteSpace(containerId) ? null : containerId.Trim(),
                    At = stamp
                });
                doc.Touches.RemoveAll(t =>
                    !DateTimeOffset.TryParse(t.At, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ||
                    at < cutoff);
                if (doc.Touches.Count > MaxAgentAccessTouches)
                    doc.Touches.RemoveRange(0, doc.Touches.Count - MaxAgentAccessTouches);
                SaveAgentAccessUnlocked(doc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort usage telemetry; never fails an Agent tool call.
            }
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
        Dictionary<string, string> readModes;
        HashSet<string> blockedSet;
        List<(string Pkg, string Iface, string? ContainerId, DateTimeOffset At)> touches = [];

        lock (agentAccessGate)
        {
            var doc = ReadAgentAccessUnlocked();
            readModes = new(doc.ReadModes, StringComparer.Ordinal);
            blockedSet = new(doc.BlockedContainers, StringComparer.Ordinal);
            foreach (var t in doc.Touches)
            {
                if (DateTimeOffset.TryParse(t.At, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) && at >= since)
                    touches.Add((t.PackageId, t.InterfaceId, t.ContainerId, at));
            }
        }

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
            string mode;
            if (isRead)
            {
                if (!c.HasLiveConsent) mode = "off";
                else if (readModes.TryGetValue(c.PackageId, out var saved))
                {
                    mode = saved == "off" ? "off" : saved == "default" && c.IsBundled ? "default" : "manual";
                }
                else mode = c.IsBundled ? "default" : "manual";
            }
            else
            {
                mode = c.HasLiveConsent ? "on" : "off";
            }

            var effectiveEnabled = c.AppState == "active" && c.HasLiveConsent && mode != "off";
            var grantSource = !effectiveEnabled ? "off"
                : isRead && mode == "default" && c.IsBundled ? "bundled_default"
                : isRead && mode == "manual" ? "per_session"
                : c.IsBundled ? "bundled_default" : "manual_wiring";

            var rowTouches = touches.Where(t => t.Pkg == c.PackageId && t.Iface == c.InterfaceId).ToArray();
            var rowUsed = rowTouches.Length;
            var rowLastUsed = rowTouches.Length > 0
                ? rowTouches.Max(t => t.At).ToString("O", CultureInfo.InvariantCulture)
                : null;

            var containers = Array.Empty<AgentAccessContainerView>();
            var supportsContainers = isRead && c.HasWorker && c.AppState == "active";
            if (supportsContainers && c.WiringUsable && c.WorkbenchKey != null)
            {
                containers = await FetchContainersBestEffortAsync(c, blockedSet, rowTouches, token).ConfigureAwait(false);
            }

            var localOnlyCount = containers.Count(x => !x.Blocked && x.Sensitivity == "secret");
            var blockedCount = containers.Count(x => x.Blocked);
            var allowedContainers = containers.Count(x => !x.Blocked);

            if (effectiveEnabled)
            {
                allowedTotal++;
                if (rowUsed > 0) usedTotal += rowUsed;
                else unusedTotal++;
            }
            else
            {
                turnedOffTotal++;
            }

            entries.Add(new AgentAccessEntryView(
                Id: $"{c.PackageId}:{c.InterfaceId}",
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
        (string Pkg, string Iface, string? ContainerId, DateTimeOffset At)[] rowTouches,
        CancellationToken token)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var emptyObj = JsonDocument.Parse("{}").RootElement.Clone();
            var raw = await CallResourceWiringAsync(c.WorkbenchKey!, c.WorkbenchGeneration, c.AppKey,
                "listContainers", emptyObj, null, cts.Token).ConfigureAwait(false);
            if (raw.ValueKind != JsonValueKind.Object || !raw.TryGetProperty("containers", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];

            var supportsSens = c.PackageId is "ai.longe.whiteboard" or "ai.longe.shiye";
            var list = new List<AgentAccessContainerView>();
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(id)) continue;
                var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? id : id;
                var count = el.TryGetProperty("itemCount", out var cEl) && cEl.TryGetInt32(out var ic) ? Math.Max(0, ic) : 0;
                var updated = el.TryGetProperty("updatedAt", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? "" : "";
                var sens = el.TryGetProperty("sensitivity", out var sEl) && sEl.ValueKind == JsonValueKind.String
                    ? (string.Equals(sEl.GetString(), "secret", StringComparison.OrdinalIgnoreCase) ? "secret" : "public")
                    : "public";
                var blocked = blockedSet.Contains(ContainerBlockKey(c.PackageId, id));
                var ct = rowTouches.Where(t => t.ContainerId == id).ToArray();
                var last = ct.Length > 0 ? ct.Max(t => t.At).ToString("O", CultureInfo.InvariantCulture) : null;
                list.Add(new AgentAccessContainerView(id, name, count, updated, sens, blocked, supportsSens, ct.Length, last));
            }
            return [.. list];
        }
        catch (Exception ex) when (ex is HostError or OperationCanceledException or JsonException)
        {
            return [];
        }
    }

    public async Task<AgentAccessSnapshotView> SetAgentAccessModeAsync(AgentAccessModeInput input, CancellationToken token = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || string.IsNullOrWhiteSpace(input.PackageId) || string.IsNullOrWhiteSpace(input.InterfaceId) || string.IsNullOrWhiteSpace(input.Mode))
            throw new HostError("BAD_INPUT", 400);
        var pkg = input.PackageId.Trim();
        var iface = input.InterfaceId.Trim();
        var mode = input.Mode.Trim().ToLowerInvariant();
        if (!AgentInterfaces.Contains(iface, StringComparer.Ordinal))
            throw new HostError("BAD_INPUT", 400);

        string wbKey;
        string appKey;
        long wbRev;
        long appRev;
        bool isBundled;
        bool hasConsent;

        lock (crossApp)
        {
            var wbId = BundledWorkbenchIdentity() ?? throw new HostError("NO_APP", 409);
            wbKey = Key(wbId);
            if (!slots.TryGetValue(wbKey, out var wbSlot)) throw new HostError("NO_APP", 409);
            var wbNode = wbSlot.Service.WiringNode(serving: true);
            wbRev = wbNode.Revision;

            var match = slots.FirstOrDefault(p =>
            {
                var d = p.Value.Service.Describe(out _);
                return d.State is not ("fresh" or "removed") && PackageOf(p.Value.Label.Identity) == pkg;
            });
            if (match.Value == null) throw new HostError("NO_APP", 404);
            appKey = match.Key;
            var appIdentity = match.Value.Label.Identity;
            isBundled = Included(appIdentity) != null;
            var appNode = match.Value.Service.WiringNode();
            appRev = appNode.Revision;
            if (match.Value.Service.Provided(iface) == null) throw new HostError("INTERFACE_NOT_DECLARED", 400);
            hasConsent = wiring?.Consents.Any(c => c.User == wbId && c.Provider == appIdentity && c.Interface == iface) == true;
        }

        if (iface == Admission.ResourceReadInterface)
        {
            if (mode is not ("default" or "manual" or "off")) throw new HostError("BAD_INPUT", 400);
            if (mode == "default" && !isBundled) throw new HostError("DENIED", 403);
            if (mode == "off")
            {
                if (hasConsent) RevokeWiring(new WiringChange(wbKey, appKey, iface, wbRev, appRev));
                if (storage?.Admits(StorageWork.Change) != false)
                {
                    lock (agentAccessGate)
                    {
                        var doc = ReadAgentAccessUnlocked();
                        doc.ReadModes[pkg] = "off";
                        SaveAgentAccessUnlocked(doc);
                    }
                }
            }
            else
            {
                storage?.Require(StorageWork.Change);
                if (!hasConsent) ConfirmWiring(new WiringChange(wbKey, appKey, iface, wbRev, appRev));
                lock (agentAccessGate)
                {
                    var doc = ReadAgentAccessUnlocked();
                    doc.ReadModes[pkg] = mode;
                    SaveAgentAccessUnlocked(doc);
                }
            }
        }
        else
        {
            if (mode is not ("on" or "off" or "default" or "manual")) throw new HostError("BAD_INPUT", 400);
            if (mode == "off")
            {
                if (hasConsent) RevokeWiring(new WiringChange(wbKey, appKey, iface, wbRev, appRev));
            }
            else
            {
                storage?.Require(StorageWork.Change);
                if (!hasConsent) ConfirmWiring(new WiringChange(wbKey, appKey, iface, wbRev, appRev));
            }
        }

        return await AgentAccessSnapshotAsync(input.Days, token).ConfigureAwait(false);
    }

    public async Task<AgentAccessSnapshotView> SetAgentContainerAccessAsync(AgentContainerAccessInput input, CancellationToken token = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (input == null || string.IsNullOrWhiteSpace(input.PackageId) || string.IsNullOrWhiteSpace(input.ContainerId) || string.IsNullOrWhiteSpace(input.Access))
            throw new HostError("BAD_INPUT", 400);
        var pkg = input.PackageId.Trim();
        var containerId = input.ContainerId.Trim();
        var access = input.Access.Trim().ToLowerInvariant();
        if (access is not ("public" or "secret" or "off"))
            throw new HostError("BAD_INPUT", 400);
        if (containerId.Length > 80 || !containerId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new HostError("BAD_INPUT", 400);

        storage?.Require(StorageWork.Change);
        var key = ContainerBlockKey(pkg, containerId);

        if (access == "off")
        {
            lock (agentAccessGate)
            {
                var doc = ReadAgentAccessUnlocked();
                if (!doc.BlockedContainers.Contains(key, StringComparer.Ordinal))
                {
                    doc.BlockedContainers.Add(key);
                    SaveAgentAccessUnlocked(doc);
                }
            }
        }
        else
        {
            if (pkg is "ai.longe.whiteboard" or "ai.longe.shiye")
                await SetWorkerContainerSensitivityAsync(pkg, containerId, access, token).ConfigureAwait(false);
            lock (agentAccessGate)
            {
                var doc = ReadAgentAccessUnlocked();
                if (doc.BlockedContainers.RemoveAll(k => string.Equals(k, key, StringComparison.Ordinal)) > 0)
                    SaveAgentAccessUnlocked(doc);
            }
        }

        return await AgentAccessSnapshotAsync(input.Days, token).ConfigureAwait(false);
    }

    private async Task SetWorkerContainerSensitivityAsync(string packageId, string containerId, string sensitivity, CancellationToken token)
    {
        string appKey;
        long gen;
        lock (crossApp)
        {
            var match = slots.FirstOrDefault(p =>
            {
                var d = p.Value.Service.Describe(out _);
                return d.State == "active" && PackageOf(p.Value.Label.Identity) == packageId;
            });
            if (match.Value == null) throw new HostError("PROVIDER_STOPPED", 409);
            appKey = match.Key;
            gen = match.Value.Service.WiringNode().Generation;
        }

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
        var days = NormalizeDays(input?.Days);
        var snap = await AgentAccessSnapshotAsync(days, token).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(input?.PackageId))
        {
            var pkg = input.PackageId.Trim();
            var iface = string.IsNullOrWhiteSpace(input.InterfaceId) ? Admission.ResourceReadInterface : input.InterfaceId.Trim();
            var entry = snap.Entries.FirstOrDefault(e => e.PackageId == pkg && e.InterfaceId == iface);
            if (entry != null)
            {
                var unusedContainers = entry.Containers.Where(c => !c.Blocked && c.UsedCount == 0).ToArray();
                if (unusedContainers.Length > 0)
                {
                    storage?.Require(StorageWork.Change);
                    lock (agentAccessGate)
                    {
                        var doc = ReadAgentAccessUnlocked();
                        var changed = false;
                        foreach (var c in unusedContainers)
                        {
                            var k = ContainerBlockKey(pkg, c.Id);
                            if (!doc.BlockedContainers.Contains(k, StringComparer.Ordinal))
                            {
                                doc.BlockedContainers.Add(k);
                                changed = true;
                            }
                        }
                        if (changed) SaveAgentAccessUnlocked(doc);
                    }
                }
                else if (entry.EffectiveEnabled && entry.UsedCount == 0)
                {
                    await SetAgentAccessModeAsync(new AgentAccessModeInput(pkg, iface, "off", days), token).ConfigureAwait(false);
                }
            }
            return await AgentAccessSnapshotAsync(days, token).ConfigureAwait(false);
        }

        foreach (var entry in snap.Entries.Where(e => e.EffectiveEnabled && e.UsedCount == 0))
        {
            await SetAgentAccessModeAsync(new AgentAccessModeInput(entry.PackageId, entry.InterfaceId, "off", days), token).ConfigureAwait(false);
        }
        return await AgentAccessSnapshotAsync(days, token).ConfigureAwait(false);
    }
}
