using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Core;

// Host S-11 & Workbench S-32 (D-72, D-77). Pure decision helpers and slot/bounds rules for layout
// recovery, terminal reconnect bounds, and last-window leave semantics.
// Mirrors the S-11/S-32 extensions in Formal.Views (formal/Formal/Views.lean).
public enum LayoutEntryKind
{
    Known,
    Unknown,
    ForbiddenField
}

public enum AppStatus
{
    Active,
    Absent,
    Disabled,
    Removed,
    Repair
}

public enum WorkspaceStatus
{
    Valid,
    Missing,
    Revoked
}

public enum RestoreOutcome
{
    Restore,
    SkipUnknown,
    DropForbidden,
    DropToManagement,
    FallbackFocus
}

public enum TerminalState
{
    None,
    Running,
    Exited
}

public enum TerminalRestore
{
    Hidden,
    AllowNew,
    Reconnect,
    ShowExited
}

public enum LeaveTrigger
{
    CloseView,
    CloseLastWindow,
    PressEsc,
    Reopen
}

public enum LeaveEffect
{
    UnsubscribeOnly,
    ListAndAllowDirectLeave,
    NoSideEffect
}

public sealed record WindowBounds(int X, int Y, int Width, int Height);
public sealed record DisplayRect(int X, int Y, int Width, int Height);

public static partial class LayoutRecovery
{
    // D-72 point 2: prefixed slot naming (Longe-owned vs per-app).
    public const string PanelTerminal = "longe.panel.terminal";
    public const string PanelFiles = "longe.panel.files";
    public const string PanelTrace = "longe.panel.trace";
    public const string PanelLiupei = "longe.panel.liupei";
    public const string PanelInfo = "longe.panel.info";
    public const string PanelResults = "longe.panel.results";

    public const string WindowMain = "longe.window.main";
    public const string WindowDetachedSession = "longe.window.detached.session";
    public const string WindowDetachedTools = "longe.window.detached.tools";
    public const string WindowDetachedReview = "longe.window.detached.review";
    public const string WindowDetachedTutorial = "longe.window.detached.tutorial";
    public const string WindowDetachedApplication = "longe.window.detached.application";

    public const string FocusManagement = "longe.focus.management";
    public const string FocusComposer = "longe.focus.composer";

    public const int MinWindowWidth = 320;
    public const int MinWindowHeight = 240;

    // D-72 point 2: layout records MUST never persist ephemeral IDs, generations, leases, tickets,
    // drafts, message bodies, credentials, or approval capabilities.
    public static readonly IReadOnlySet<string> ForbiddenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "viewId", "generation", "token", "lease", "ticket", "draft", "body", "text",
        "content", "credential", "apiKey", "secret", "password", "approval", "decision", "receipt",
        "authorization", "commandHistory", "messages"
    };

    [GeneratedRegex(@"^longe\.[a-z0-9][a-z0-9_-]{0,47}(\.[a-z0-9][a-z0-9_-]{0,47})*$", RegexOptions.CultureInvariant)]
    private static partial Regex LongeSlotPattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,47}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AppSlotName();

    // D-72. The slot follows a complete package ID (up to 128 characters), not a prefix of it.
    public static string? PanelPackage(string? slotId)
    {
        if (slotId is not { Length: <= 181 } || !slotId.StartsWith("app.", StringComparison.Ordinal)) return null;
        var split = slotId.LastIndexOf('.');
        if (split <= 4 || !AppSlotName().IsMatch(slotId[(split+1)..])) return null;
        var packageId = slotId[4..split];
        return VerifiedPackage.PackageId(packageId) ? packageId : null;
    }

    public static bool IsValidSlotId(string? slotId) =>
        (slotId is { Length: > 0 and <= 128 } && LongeSlotPattern().IsMatch(slotId)) || PanelPackage(slotId) != null;

    public static bool IsValidPanelSlotId(string? slotId) =>
        slotId is PanelTerminal or PanelFiles or PanelTrace or PanelLiupei or PanelInfo or PanelResults || PanelPackage(slotId) != null;

    // R-23: sandboxed pages may never ask the Host to open a terminal panel.
    public static bool IsAllowedSandboxPanelSlot(string? slotId) =>
        NormalizePanelSlot(slotId) is { } normalized && normalized != PanelTerminal;

    public static string? NormalizePanelSlot(string? raw) => raw switch
    {
        "terminal" or PanelTerminal => PanelTerminal,
        "files" or PanelFiles => PanelFiles,
        "trace" or PanelTrace => PanelTrace,
        "liupei" or PanelLiupei => PanelLiupei,
        "info" or PanelInfo => PanelInfo,
        "results" or PanelResults => PanelResults,
        _ when PanelPackage(raw) != null => raw,
        _ => null
    };

    public static bool HasForbiddenKey(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (ForbiddenKeys.Contains(prop.Name)) return true;
                    if (HasForbiddenKey(prop.Value)) return true;
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (HasForbiddenKey(item)) return true;
                return false;
            default:
                return false;
        }
    }

    // Matches Formal.Views.restoreLayout exactly.
    public static RestoreOutcome RestoreLayout(LayoutEntryKind entry, AppStatus app,
        WorkspaceStatus workspace, bool focusLive) => (entry, app, workspace, focusLive) switch
    {
        (LayoutEntryKind.ForbiddenField, _, _, _) => RestoreOutcome.DropForbidden,
        (LayoutEntryKind.Unknown, _, _, _) => RestoreOutcome.SkipUnknown,
        (LayoutEntryKind.Known, AppStatus.Active, WorkspaceStatus.Valid, true) => RestoreOutcome.Restore,
        (LayoutEntryKind.Known, AppStatus.Active, _, _) => RestoreOutcome.FallbackFocus,
        (LayoutEntryKind.Known, _, _, _) => RestoreOutcome.DropToManagement,
        _ => throw new ArgumentOutOfRangeException(nameof(entry), entry, null)
    };

    // Matches Formal.Views.restoreTerminal exactly.
    public static TerminalRestore RestoreTerminal(bool authorized, TerminalState state) => (authorized, state) switch
    {
        (false, _) => TerminalRestore.Hidden,
        (true, TerminalState.None) => TerminalRestore.AllowNew,
        (true, TerminalState.Running) => TerminalRestore.Reconnect,
        (true, TerminalState.Exited) => TerminalRestore.ShowExited,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };

    // Matches Formal.Views.leaveEffect exactly.
    public static LeaveEffect GetLeaveEffect(LeaveTrigger trigger) => trigger switch
    {
        LeaveTrigger.CloseView => LeaveEffect.UnsubscribeOnly,
        LeaveTrigger.CloseLastWindow => LeaveEffect.ListAndAllowDirectLeave,
        LeaveTrigger.PressEsc => LeaveEffect.NoSideEffect,
        LeaveTrigger.Reopen => LeaveEffect.NoSideEffect,
        _ => throw new ArgumentOutOfRangeException(nameof(trigger), trigger, null)
    };

    // Matches Formal.Views.clampSpan on a single axis (supports signed display origins such as secondary screens left of primary).
    public static (int Pos, int Size) ClampSpan(int pos, int size, int displayStart, int displaySize)
    {
        if (displaySize <= 0) return (displayStart, 0);
        var clampedSize = Math.Min(Math.Max(1, size), displaySize);
        var maxPos = displayStart + (displaySize - clampedSize);
        var clampedPos = Math.Min(Math.Max(pos, displayStart), maxPos);
        return (clampedPos, clampedSize);
    }

    // S-11: pull a window back into a visible display work area after monitor removal or resolution change.
    public static WindowBounds ClampToDisplays(WindowBounds bounds, IReadOnlyList<DisplayRect>? displays)
    {
        if (displays == null || displays.Count == 0)
            return bounds;
        var valid = displays.Where(d => d.Width > 0 && d.Height > 0).ToArray();
        if (valid.Length == 0) return bounds;

        // Prefer the display with the largest intersection area; fall back to the first (primary) display.
        var target = valid[0];
        long bestArea = 0;
        var reqW = Math.Max(MinWindowWidth, bounds.Width);
        var reqH = Math.Max(MinWindowHeight, bounds.Height);
        foreach (var d in valid)
        {
            var overlapW = Math.Max(0, Math.Min(bounds.X + reqW, d.X + d.Width) - Math.Max(bounds.X, d.X));
            var overlapH = Math.Max(0, Math.Min(bounds.Y + reqH, d.Y + d.Height) - Math.Max(bounds.Y, d.Y));
            var area = (long)overlapW * overlapH;
            if (area > bestArea)
            {
                bestArea = area;
                target = d;
            }
        }

        var (x, w) = ClampSpan(bounds.X, reqW, target.X, target.Width);
        var (y, h) = ClampSpan(bounds.Y, reqH, target.Y, target.Height);
        return new WindowBounds(x, y, w, h);
    }

    public static string ResolveFocusTarget(string? requested, IReadOnlyCollection<string>? available,
        string fallback = FocusManagement)
    {
        if (available == null || available.Count == 0) return fallback;
        if (!string.IsNullOrEmpty(requested) && available.Contains(requested)) return requested;
        foreach (var candidate in available)
            if (IsValidSlotId(candidate)) return candidate;
        return fallback;
    }

    public static string Name(RestoreOutcome value) => value switch
    {
        RestoreOutcome.Restore => "restore",
        RestoreOutcome.SkipUnknown => "skipUnknown",
        RestoreOutcome.DropForbidden => "dropForbidden",
        RestoreOutcome.DropToManagement => "dropToManagement",
        RestoreOutcome.FallbackFocus => "fallbackFocus",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string Name(TerminalRestore value) => value switch
    {
        TerminalRestore.Hidden => "hidden",
        TerminalRestore.AllowNew => "allowNew",
        TerminalRestore.Reconnect => "reconnect",
        TerminalRestore.ShowExited => "showExited",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string Name(LeaveEffect value) => value switch
    {
        LeaveEffect.UnsubscribeOnly => "unsubscribeOnly",
        LeaveEffect.ListAndAllowDirectLeave => "listAndAllowDirectLeave",
        LeaveEffect.NoSideEffect => "noSideEffect",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static LayoutEntryKind ParseEntryKind(string value) => value switch
    {
        "known" => LayoutEntryKind.Known,
        "unknown" => LayoutEntryKind.Unknown,
        "forbiddenField" => LayoutEntryKind.ForbiddenField,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    public static AppStatus ParseAppStatus(string value) => value switch
    {
        "active" => AppStatus.Active,
        "absent" => AppStatus.Absent,
        "disabled" => AppStatus.Disabled,
        "removed" => AppStatus.Removed,
        "repair" => AppStatus.Repair,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    public static WorkspaceStatus ParseWorkspaceStatus(string value) => value switch
    {
        "valid" => WorkspaceStatus.Valid,
        "missing" => WorkspaceStatus.Missing,
        "revoked" => WorkspaceStatus.Revoked,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    public static TerminalState ParseTerminalState(string value) => value switch
    {
        "none" => TerminalState.None,
        "running" => TerminalState.Running,
        "exited" => TerminalState.Exited,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    public static LeaveTrigger ParseLeaveTrigger(string value) => value switch
    {
        "closeView" => LeaveTrigger.CloseView,
        "closeLastWindow" => LeaveTrigger.CloseLastWindow,
        "pressEsc" => LeaveTrigger.PressEsc,
        "reopen" => LeaveTrigger.Reopen,
        _ => throw new HostError("BAD_INPUT", 400)
    };
}
