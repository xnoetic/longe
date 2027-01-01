using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;

namespace Longe.Host;

// D-72 point 2, S-11. Additive layout persistence kept strictly separate from shell-rail-v1.json
// and shell-rail-groups-v1.json (D-16 / D-103).
// - Rule 1: each entry carries appIdentity, never random viewId, generation, lease or ticket.
// - Rule 2: panel slot IDs use prefixed names (longe.panel.* / app.<packageId>.*).
// - Rule 3: reading skips unrecognized/forbidden entries and restores all remaining valid entries.
// - Rule 4: never reuses shell-rail-v1.json's app-less session/project IDs.
// - Rule 5: bundled workbench layout lives at fixed <home>/workbench-layout-v1.json (D-59);
//           all other apps live at <home>/layouts/<sha256(appIdentity)>.json.
internal sealed record LayoutPanelState(
    string Mode,
    int? Width = null,
    string? ActiveSlot = null,
    string[]? OpenSlots = null);

internal sealed record LayoutEntry(
    string AppIdentity,
    string SlotId,
    string ObjectKind,
    string ObjectId = "",
    string Workspace = "",
    WindowBounds? Bounds = null,
    string? FocusTarget = null,
    LayoutPanelState? Panel = null);

internal sealed record LayoutDocument(
    int Version,
    long Revision,
    LayoutEntry[] Entries,
    int SkippedCount = 0,
    bool Corrupted = false);

internal sealed record LayoutSaveRequest(long Revision, LayoutEntry[] Entries);

internal sealed record LayoutRestoreRequest(
    string? Scope = null,
    DisplayRect[]? Displays = null,
    string[]? LiveTerminals = null,
    string[]? AvailableFocusTargets = null,
    string[]? MissingWorkspaces = null,
    string[]? RevokedWorkspaces = null);

internal sealed record RestoredLayoutEntry(
    string Outcome,
    string AppIdentity,
    string? AppKey,
    long? Generation,
    string SlotId,
    string ObjectKind,
    string ObjectId,
    string Workspace,
    WindowBounds? Bounds,
    string FocusTarget,
    LayoutPanelState? Panel,
    string? Reason = null);

internal sealed record LayoutRestoreResult(
    long Revision,
    RestoredLayoutEntry[] Entries,
    int SkippedCount,
    bool Corrupted,
    bool FallbackToManagement,
    string[] AvailableFocusTargets);

internal sealed class WorkspaceLayoutSettings(string home)
{
    internal const string BundledIdentity = "ai.longe.workbench";
    internal const string BundledFile = "workbench-layout-v1.json";
    internal const string AppLayoutsDir = "layouts";
    private const int MaxBytes = 512 * 1024;
    private const int MaxEntries = 64;
    private const int MaxOpenSlots = 16;
    private const int MaxDimension = 16384;
    private const int MinCoord = -32768;
    private const int MaxCoord = 32768;

    private static readonly HashSet<string> AllowedEntryKeys = new(StringComparer.Ordinal)
    {
        "appIdentity", "slotId", "objectKind", "objectId", "workspace", "bounds", "focusTarget", "panel"
    };

    private static readonly HashSet<string> AllowedBoundsKeys = new(StringComparer.Ordinal)
    {
        "x", "y", "width", "height"
    };

    private static readonly HashSet<string> AllowedPanelKeys = new(StringComparer.Ordinal)
    {
        "mode", "width", "activeSlot", "openSlots"
    };

    private readonly Lock gate = new();

    internal LayoutDocument ReadBundled()
    {
        lock (gate) return ReadFile(home, BundledFile, BundledIdentity, isBundled: true);
    }

    internal LayoutDocument SaveBundled(LayoutSaveRequest input)
    {
        lock (gate) return SaveFile(home, BundledFile, BundledIdentity, isBundled: true, input);
    }

    internal LayoutDocument ReadApp(string appIdentity)
    {
        if (!ValidFullIdentity(appIdentity)) throw new HostError("BAD_INPUT", 400);
        lock (gate)
        {
            var dir = Path.Combine(home, AppLayoutsDir);
            var file = FileNameForIdentity(appIdentity);
            return ReadFile(dir, file, appIdentity, isBundled: false);
        }
    }

    internal LayoutDocument SaveApp(string appIdentity, LayoutSaveRequest input)
    {
        if (!ValidFullIdentity(appIdentity)) throw new HostError("BAD_INPUT", 400);
        lock (gate)
        {
            var dir = Path.Combine(home, AppLayoutsDir);
            EnsurePrivateDirectory(dir);
            var file = FileNameForIdentity(appIdentity);
            return SaveFile(dir, file, appIdentity, isBundled: false, input);
        }
    }

    internal LayoutRestoreResult ResolveRestore(
        LayoutDocument doc,
        CenterView state,
        string? bundledAppKey,
        LayoutRestoreRequest req)
    {
        var availableFocus = new HashSet<string>(StringComparer.Ordinal) { LayoutRecovery.FocusManagement };
        if (req.AvailableFocusTargets != null)
            foreach (var f in req.AvailableFocusTargets)
                if (LayoutRecovery.IsValidSlotId(f)) availableFocus.Add(f);

        var activeAppIds = state.Applications
            .Where(a => a.Running && a.Installation.State == "active")
            .Select(a => a.Id)
            .ToHashSet(StringComparer.Ordinal);
        var missingWs = new HashSet<string>(req.MissingWorkspaces ?? [], StringComparer.Ordinal);
        var revokedWs = new HashSet<string>(req.RevokedWorkspaces ?? [], StringComparer.Ordinal);
        var restored = new List<RestoredLayoutEntry>(doc.Entries.Length);
        var fallbackToManagement = doc.Corrupted;
        var skipped = doc.SkippedCount;

        // D-72: the final component is the slot. A shorter package ID is not its owner.
        bool IsKnownPanelSlot(string slotId) =>
            slotId.StartsWith("longe.panel.", StringComparison.Ordinal) ||
            (LayoutRecovery.PanelPackage(slotId) is { } owner && activeAppIds.Contains(owner));

        foreach (var entry in doc.Entries)
        {
            var appInfo = ResolveLiveApp(state, entry.AppIdentity, bundledAppKey);
            var wsStatus = string.IsNullOrEmpty(entry.Workspace) ? WorkspaceStatus.Valid
                : revokedWs.Contains(entry.Workspace) ? WorkspaceStatus.Revoked
                : missingWs.Contains(entry.Workspace) ? WorkspaceStatus.Missing
                : WorkspaceStatus.Valid;
            var focusTarget = entry.FocusTarget;
            var focusLive = string.IsNullOrEmpty(focusTarget) || availableFocus.Contains(focusTarget);

            var outcome = LayoutRecovery.RestoreLayout(LayoutEntryKind.Known, appInfo.Status, wsStatus, focusLive);
            var resolvedBounds = entry.Bounds == null ? null : LayoutRecovery.ClampToDisplays(entry.Bounds, req.Displays);

            if (outcome == RestoreOutcome.DropToManagement)
            {
                fallbackToManagement = true;
                restored.Add(new RestoredLayoutEntry(
                    LayoutRecovery.Name(outcome),
                    entry.AppIdentity,
                    null,
                    null,
                    entry.SlotId,
                    entry.ObjectKind,
                    entry.ObjectId,
                    entry.Workspace,
                    resolvedBounds,
                    LayoutRecovery.FocusManagement,
                    null,
                    appInfo.Reason));
                continue;
            }

            // D-72: filter an app's own panel entry the same way as a panel nested in a window.
            if (entry.SlotId.StartsWith("app.", StringComparison.Ordinal) && !IsKnownPanelSlot(entry.SlotId))
            {
                skipped++;
                continue;
            }

            // Re-register panel slots: skip unknown slot IDs, keep valid prefixed slots (D-72 rules 2 & 3).
            LayoutPanelState? panel = null;
            if (entry.Panel != null)
            {
                var openSlots = (entry.Panel.OpenSlots ?? [])
                    .Select(LayoutRecovery.NormalizePanelSlot)
                    .Where(s => s != null && IsKnownPanelSlot(s))
                    .Cast<string>()
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var activeSlot = LayoutRecovery.NormalizePanelSlot(entry.Panel.ActiveSlot);
                if (activeSlot == null || !openSlots.Contains(activeSlot, StringComparer.Ordinal))
                    activeSlot = openSlots.FirstOrDefault();
                panel = new LayoutPanelState(entry.Panel.Mode, entry.Panel.Width, activeSlot, openSlots);
            }

            var resolvedFocus = LayoutRecovery.ResolveFocusTarget(
                wsStatus == WorkspaceStatus.Valid ? focusTarget : LayoutRecovery.FocusManagement,
                availableFocus,
                LayoutRecovery.FocusManagement);
            var reason = wsStatus == WorkspaceStatus.Revoked ? "workspace_revoked"
                : wsStatus == WorkspaceStatus.Missing ? "workspace_missing"
                : !focusLive ? "focus_missing"
                : null;

            restored.Add(new RestoredLayoutEntry(
                LayoutRecovery.Name(outcome),
                entry.AppIdentity,
                appInfo.AppKey,
                appInfo.Generation,
                entry.SlotId,
                entry.ObjectKind,
                entry.ObjectId,
                entry.Workspace,
                resolvedBounds,
                resolvedFocus,
                panel,
                reason));
        }

        return new LayoutRestoreResult(
            doc.Revision,
            restored.ToArray(),
            skipped,
            doc.Corrupted,
            fallbackToManagement,
            availableFocus.Order(StringComparer.Ordinal).ToArray());
    }

    internal static string FileNameForIdentity(string appIdentity) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(appIdentity))) + ".json";

    internal static bool ValidFullIdentity(string? identity)
    {
        if (identity is not { Length: > 65 and <= 193 }) return false;
        var at = identity.IndexOf('@');
        if (at <= 0 || at != identity.LastIndexOf('@')) return false;
        var pkg = identity[..at];
        var fp = identity[(at + 1)..];
        return fp.Length == 64 && fp.All(char.IsAsciiHexDigitLower) && pkg.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    private static (AppStatus Status, string? AppKey, long? Generation, string? Reason) ResolveLiveApp(
        CenterView state, string entryIdentity, string? bundledAppKey)
    {
        if (entryIdentity == ViewRegistry.TutorialAppKey)
            return (AppStatus.Active, ViewRegistry.TutorialAppKey, 0, null);

        AppSummary? match = null;
        if (entryIdentity == BundledIdentity)
        {
            var key = bundledAppKey ?? state.Home?.Key;
            if (key != null) match = state.Applications.FirstOrDefault(a => a.Key == key);
        }
        else
        {
            var at = entryIdentity.IndexOf('@');
            if (at > 0)
            {
                var pkg = entryIdentity[..at];
                var fp = entryIdentity[(at + 1)..];
                match = state.Applications.FirstOrDefault(a =>
                    string.Equals(a.Id, pkg, StringComparison.Ordinal) &&
                    string.Equals(a.Installation.Fingerprint, fp, StringComparison.Ordinal));
            }
        }

        if (match == null) return (AppStatus.Absent, null, null, "app_absent");
        return match.Installation.State switch
        {
            "active" when match.Running && match.Installation.Generation is > 0 =>
                (AppStatus.Active, match.Key, match.Installation.Generation, null),
            "active" => (AppStatus.Disabled, null, null, "app_not_running"),
            "disabled" => (AppStatus.Disabled, null, null, "app_disabled"),
            "removed" => (AppStatus.Removed, null, null, "app_removed"),
            "repair" => (AppStatus.Repair, null, null, "app_repair"),
            _ => (AppStatus.Absent, null, null, "app_absent")
        };
    }

    private static LayoutDocument ReadFile(string dir, string name, string expectedIdentity, bool isBundled)
    {
        var full = Path.Combine(dir, name);
        var info = new FileInfo(full);
        if (!info.Exists && info.LinkTarget == null && !Directory.Exists(info.FullName))
            return new LayoutDocument(1, 0, []);
        try
        {
            var raw = DevelopmentProfile.Read(dir, name, MaxBytes);
            using var parsed = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowTrailingCommas = false, MaxDepth = 16 });
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new LayoutDocument(1, 0, [], Corrupted: true);
            if (!root.TryGetProperty("version", out var verEl) || verEl.ValueKind != JsonValueKind.Number || verEl.GetInt32() != 1)
                return new LayoutDocument(1, 0, [], Corrupted: true);
            if (!root.TryGetProperty("revision", out var revEl) || revEl.ValueKind != JsonValueKind.Number ||
                !revEl.TryGetInt64(out var rev) || rev is < 1 or >= 9007199254740991L)
                return new LayoutDocument(1, 0, [], Corrupted: true);
            if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
                return new LayoutDocument(1, 0, [], Corrupted: true);

            var valid = new List<LayoutEntry>();
            var skipped = 0;
            foreach (var item in entriesEl.EnumerateArray())
            {
                try
                {
                    if (TryParseEntry(item, expectedIdentity, isBundled, out var entry))
                    {
                        valid.Add(entry!);
                        continue;
                    }
                }
                // JsonDocument decodes strings lazily. Invalid Unicode affects this entry only.
                catch (InvalidOperationException) { }
                skipped++;
            }
            return new LayoutDocument(1, rev, valid.ToArray(), skipped, Corrupted: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException)
        {
            // S-11: corrupt layout file degrades safely to defaults without modifying the file or blocking 应用管理.
            return new LayoutDocument(1, 0, [], Corrupted: true);
        }
    }

    private static LayoutDocument SaveFile(string dir, string name, string expectedIdentity, bool isBundled, LayoutSaveRequest input)
    {
        if (input.Entries == null || input.Entries.Length > MaxEntries)
            throw new HostError("BAD_INPUT", 400);

        var current = ReadFile(dir, name, expectedIdentity, isBundled);
        // S-11: a window opened before the damage may still try to autosave as it closes.
        if (current.Corrupted) throw new HostError("READ_ONLY");
        if (input.Revision != current.Revision)
            throw new HostError("STALE", 409);

        var sanitized = new List<LayoutEntry>(input.Entries.Length);
        foreach (var entry in input.Entries)
        {
            ValidateEntryForSave(entry, expectedIdentity, isBundled);
            sanitized.Add(entry);
        }

        // Reject duplicates on (appIdentity, slotId, objectKind, objectId, workspace).
        var dedup = sanitized.Select(e => (e.AppIdentity, e.SlotId, e.ObjectKind, e.ObjectId, e.Workspace)).ToHashSet();
        if (dedup.Count != sanitized.Count) throw new HostError("BAD_INPUT", 400);

        var nextRevision = current.Revision + 1;
        var payload = new LayoutDocumentWire(1, nextRevision, sanitized.ToArray());
        var serialized = JsonSerializer.SerializeToUtf8Bytes(payload, HostJsonContext.Strict.LayoutDocumentWire);
        if (serialized.Length > MaxBytes) throw new HostError("LIMIT", 413);
        DevelopmentProfile.Store(dir, name, payload, HostJsonContext.Strict.LayoutDocumentWire);
        return new LayoutDocument(1, nextRevision, sanitized.ToArray(), 0, Corrupted: false);
    }

    internal sealed record LayoutDocumentWire(int Version, long Revision, LayoutEntry[] Entries);

    private static void EnsurePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var info = new DirectoryInfo(path);
        if (info.LinkTarget != null) throw new IOException("Unsafe layout directory.");
        if (!info.Exists) Directory.CreateDirectory(path, mode);
        else if ((info.UnixFileMode & ~mode) != 0) File.SetUnixFileMode(path, mode);
    }

    // S-11: well-formed future names are still unknown to this version of the Host.
    private static bool KnownSlot(string? slotId) => slotId is LayoutRecovery.WindowMain
        or LayoutRecovery.WindowDetachedSession or LayoutRecovery.WindowDetachedTools
        or LayoutRecovery.WindowDetachedReview or LayoutRecovery.WindowDetachedTutorial
        or LayoutRecovery.WindowDetachedApplication || LayoutRecovery.IsValidPanelSlotId(slotId);

    private static bool TryReadInt(JsonElement obj, string key, out int value)
    {
        value = 0;
        return obj.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out value);
    }

    private static bool TryParseEntry(JsonElement item, string expectedIdentity, bool isBundled, out LayoutEntry? entry)
    {
        entry = null;
        if (item.ValueKind != JsonValueKind.Object) return false;
        // D-72 rules 1 & 3: skip any entry carrying forbidden volatile/secret fields or unknown keys.
        if (LayoutRecovery.HasForbiddenKey(item)) return false;
        foreach (var prop in item.EnumerateObject())
            if (!AllowedEntryKeys.Contains(prop.Name)) return false;

        if (!TryGetString(item, "appIdentity", out var appId) ||
            !TryGetString(item, "slotId", out var slotId) ||
            !TryGetString(item, "objectKind", out var objectKind))
            return false;

        if (!AllowedIdentity(appId, expectedIdentity, isBundled)) return false;
        if (!KnownSlot(slotId)) return false;
        if (objectKind is not ("application" or "session" or "tools" or "review" or "tutorial")) return false;

        var objectId = "";
        if (item.TryGetProperty("objectId", out var oidEl))
        {
            if (oidEl.ValueKind != JsonValueKind.String) return false;
            objectId = oidEl.GetString() ?? "";
        }
        if (objectId.Length > 0 && !ViewRegistry.ValidObjectId(objectKind, objectId)) return false;

        var workspace = "";
        if (item.TryGetProperty("workspace", out var wsEl))
        {
            if (wsEl.ValueKind != JsonValueKind.String) return false;
            workspace = wsEl.GetString() ?? "";
        }
        if (!ViewRegistry.ValidWorkspace(workspace)) return false;

        WindowBounds? bounds = null;
        if (item.TryGetProperty("bounds", out var boundsEl) && boundsEl.ValueKind != JsonValueKind.Null)
        {
            if (boundsEl.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in boundsEl.EnumerateObject())
                if (!AllowedBoundsKeys.Contains(p.Name)) return false;
            if (!TryReadInt(boundsEl, "x", out var x) || !TryReadInt(boundsEl, "y", out var y) ||
                !TryReadInt(boundsEl, "width", out var w) || !TryReadInt(boundsEl, "height", out var h))
                return false;
            if (x is < MinCoord or > MaxCoord || y is < MinCoord or > MaxCoord ||
                w is < 1 or > MaxDimension || h is < 1 or > MaxDimension)
                return false;
            bounds = new WindowBounds(x, y, w, h);
        }

        string? focusTarget = null;
        if (item.TryGetProperty("focusTarget", out var focusEl) && focusEl.ValueKind != JsonValueKind.Null)
        {
            if (focusEl.ValueKind != JsonValueKind.String) return false;
            focusTarget = focusEl.GetString();
            if (!LayoutRecovery.IsValidSlotId(focusTarget)) return false;
        }

        LayoutPanelState? panel = null;
        if (item.TryGetProperty("panel", out var panelEl) && panelEl.ValueKind != JsonValueKind.Null)
        {
            if (panelEl.ValueKind != JsonValueKind.Object) return false;
            foreach (var p in panelEl.EnumerateObject())
                if (!AllowedPanelKeys.Contains(p.Name)) return false;
            if (!TryGetString(panelEl, "mode", out var mode) || mode is not ("closed" or "open" or "maximized"))
                return false;
            int? width = null;
            if (panelEl.TryGetProperty("width", out var pwEl) && pwEl.ValueKind != JsonValueKind.Null)
            {
                if (pwEl.ValueKind != JsonValueKind.Number || !pwEl.TryGetInt32(out var pw) || pw is < 0 or > 4096) return false;
                width = pw;
            }
            string? activeSlot = null;
            if (panelEl.TryGetProperty("activeSlot", out var asEl) && asEl.ValueKind != JsonValueKind.Null)
            {
                if (asEl.ValueKind != JsonValueKind.String) return false;
                var candidate = asEl.GetString();
                // Unknown panel slot names are skipped gracefully (D-72 rule 3).
                activeSlot = LayoutRecovery.NormalizePanelSlot(candidate);
            }
            var openSlots = new List<string>();
            if (panelEl.TryGetProperty("openSlots", out var osEl) && osEl.ValueKind != JsonValueKind.Null)
            {
                if (osEl.ValueKind != JsonValueKind.Array) return false;
                foreach (var sEl in osEl.EnumerateArray())
                {
                    if (sEl.ValueKind != JsonValueKind.String) continue;
                    var normalized = LayoutRecovery.NormalizePanelSlot(sEl.GetString());
                    if (normalized != null && !openSlots.Contains(normalized, StringComparer.Ordinal) && openSlots.Count < MaxOpenSlots)
                        openSlots.Add(normalized);
                }
            }
            panel = new LayoutPanelState(mode, width, activeSlot, openSlots.ToArray());
        }

        entry = new LayoutEntry(appId, slotId, objectKind, objectId, workspace, bounds, focusTarget, panel);
        return true;
    }

    private static void ValidateEntryForSave(LayoutEntry? entry, string expectedIdentity, bool isBundled)
    {
        if (entry == null) throw new HostError("BAD_INPUT", 400);
        if (!AllowedIdentity(entry.AppIdentity, expectedIdentity, isBundled)) throw new HostError("BAD_INPUT", 400);
        if (!KnownSlot(entry.SlotId)) throw new HostError("BAD_INPUT", 400);
        if (entry.ObjectKind is not ("application" or "session" or "tools" or "review" or "tutorial"))
            throw new HostError("BAD_INPUT", 400);
        if (!string.IsNullOrEmpty(entry.ObjectId) && !ViewRegistry.ValidObjectId(entry.ObjectKind, entry.ObjectId))
            throw new HostError("BAD_INPUT", 400);
        if (!ViewRegistry.ValidWorkspace(entry.Workspace))
            throw new HostError("BAD_INPUT", 400);
        if (entry.Bounds is { } b &&
            (b.X is < MinCoord or > MaxCoord || b.Y is < MinCoord or > MaxCoord ||
             b.Width is < 1 or > MaxDimension || b.Height is < 1 or > MaxDimension))
            throw new HostError("BAD_INPUT", 400);
        if (entry.FocusTarget != null && !LayoutRecovery.IsValidSlotId(entry.FocusTarget))
            throw new HostError("BAD_INPUT", 400);
        if (entry.Panel is { } p)
        {
            if (p.Mode is not ("closed" or "open" or "maximized")) throw new HostError("BAD_INPUT", 400);
            if (p.Width is < 0 or > 4096) throw new HostError("BAD_INPUT", 400);
            if (p.ActiveSlot != null && !LayoutRecovery.IsValidPanelSlotId(p.ActiveSlot))
                throw new HostError("BAD_INPUT", 400);
            if (p.OpenSlots != null &&
                (p.OpenSlots.Length > MaxOpenSlots || p.OpenSlots.Any(s => !LayoutRecovery.IsValidPanelSlotId(s))))
                throw new HostError("BAD_INPUT", 400);
        }
    }

    private static bool AllowedIdentity(string appId, string expectedIdentity, bool isBundled) =>
        isBundled ? (appId == BundledIdentity || appId == ViewRegistry.TutorialAppKey) : appId == expectedIdentity;

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        value = "";
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString() ?? "";
        return value.Length > 0;
    }
}
