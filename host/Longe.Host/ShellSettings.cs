using Longe.Agent.Core;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Host;

internal sealed record ShellPreferences(
    bool ShowTutorial,
    long Revision,
    string? ThemeMode=null,
    bool ShowLandscape=true,
    string ChatWidth="standard",
    string SendShortcut="enter",
    int TerminalFontSize=13,
    bool ShowSolarTermName=true,
    string? UserInstructionsDir=null,
    bool AutoCleanupArtifacts=false,
    DateTimeOffset? LastCleanupAt=null,
    long? LastCleanupBytes=null,
    // R-55 (#230). Default-off automatic cleanup for archived Longe-managed Git worktrees.
    bool AutoCleanupWorktrees=false,
    int WorktreeQuietMinutes=60,
    // R-46, R-50, workbench R-53: how the desk looks, whether it is open, the reminder, and who keeps it.
    string DeskStyle="shore",
    bool DeskOpen=true,
    bool DeskHints=true,
    string Steward="longe",
    // R-50. What the owner does not want to be reminded of again. Marks computed in the window, never a title.
    string[]? DeskPassed=null,
    // R-63. Window layout geometry and right panel width migrated out of browser localStorage.
    string LayoutNav="left",
    string LayoutSide="right",
    int? LayoutNavWidth=null,
    int? LayoutSideWidth=null,
    int LayoutSideHeight=330,
    bool LayoutRail=true,
    bool LayoutTabs=true,
    int RightPanelWidth=0,
    // D-103 §9 #10 / R-72: Default-ON desktop update switches synced to the native shell.
    bool AutoCheckUpdates=true,
    bool AutoDownloadUpdates=true,
    // D-108 (#273, #274). Advanced settings: degeneration guards (raise-only, non-disableable) and stream watchdog.
    int RepeatedCallThreshold=AgentGuardSettings.DefaultRepeatedCallThreshold,
    int ReasoningLoopMinSpan=AgentGuardSettings.DefaultReasoningLoopMinSpan,
    int RunawayArgsWindow=AgentGuardSettings.DefaultRunawayArgsWindow,
    int StreamIdleTimeoutSeconds=AgentGuardSettings.DefaultStreamIdleTimeoutSeconds,
    int StreamAbsoluteTimeoutMinutes=AgentGuardSettings.DefaultStreamAbsoluteTimeoutMinutes)
{
    internal AgentGuardSettings ToGuardSettings()=>new AgentGuardSettings(
        RepeatedCallThreshold,
        ReasoningLoopMinSpan,
        RunawayArgsWindow,
        StreamIdleTimeoutSeconds,
        StreamAbsoluteTimeoutMinutes).Normalize();
}

internal sealed record ShellPreferencesPatch(
    long Revision,
    bool? ShowTutorial=null,
    string? ThemeMode=null,
    bool? ShowLandscape=null,
    string? ChatWidth=null,
    string? SendShortcut=null,
    int? TerminalFontSize=null,
    bool? ShowSolarTermName=null,
    string? UserInstructionsDir=null,
    bool ClearUserInstructionsDir=false,
    bool? AutoCleanupArtifacts=null,
    bool? AutoCleanupWorktrees=null,
    int? WorktreeQuietMinutes=null,
    string? DeskStyle=null,
    bool? DeskOpen=null,
    bool? DeskHints=null,
    string? Steward=null,
    bool StewardConfirmed=false,
    string? DeskPass=null,
    string? LayoutNav=null,
    string? LayoutSide=null,
    int? LayoutNavWidth=null,
    bool ClearLayoutNavWidth=false,
    int? LayoutSideWidth=null,
    bool ClearLayoutSideWidth=false,
    int? LayoutSideHeight=null,
    bool? LayoutRail=null,
    bool? LayoutTabs=null,
    int? RightPanelWidth=null,
    bool? AutoCheckUpdates=null,
    bool? AutoDownloadUpdates=null,
    int? RepeatedCallThreshold=null,
    int? ReasoningLoopMinSpan=null,
    int? RunawayArgsWindow=null,
    int? StreamIdleTimeoutSeconds=null,
    int? StreamAbsoluteTimeoutMinutes=null);

// D-27, D-67. The loopback port changes at restart. Store shell preferences in the owner's
// profile, outside every app's scope, and reject an old tab overwriting a newer choice.
// A missing ThemeMode means the user has not chosen one here yet: the window keeps its own
// earlier choice instead of being reset to light.
internal sealed class ShellSettings(string home)
{
    private const string Name="shell-preferences-v1.json";
    private const int MaxPassed=60;
    private readonly Lock gate=new();

    internal ShellPreferences Read()
    {
        lock (gate)
        {
            var info=new FileInfo(Path.Combine(home,Name));
            if (!info.Exists && info.LinkTarget==null && !Directory.Exists(info.FullName)) return new(false,0);
            var value=DevelopmentProfile.Load(home,Name,8192,HostJsonContext.Strict.ShellPreferences);
            // D-123. The five earlier desk styles are gone. A profile that kept one opens with the default.
            if (value.DeskStyle is "lacquer" or "water" or "scroll" or "stone" or "bamboo") value=value with {DeskStyle="shore"};
            if (value.Revision is <1 or >=9007199254740991L || !Valid(value)) throw new HostError("READ_ONLY");
            return value;
        }
    }

    internal ShellPreferences Save(ShellPreferences input)
    {
        lock (gate)
        {
            var current=Read();
            if (input.Revision!=current.Revision) throw new HostError("STALE");
            // The cleanup record and steward choice belong to confirmed paths, never a bulk Save.
            input=input with {LastCleanupAt=current.LastCleanupAt,LastCleanupBytes=current.LastCleanupBytes,Steward=current.Steward};
            if (!Valid(input)) throw new HostError("BAD_INPUT");
            if (Same(input,current)) return current;
            var next=input with {Revision=current.Revision+1};
            DevelopmentProfile.Store(home,Name,next,HostJsonContext.Strict.ShellPreferences);
            return next;
        }
    }

    internal ShellPreferences Apply(ShellPreferencesPatch patch)
    {
        lock (gate)
        {
            var current=Read();
            if (patch.Revision!=current.Revision) throw new HostError("STALE");
            var nextUserDir=patch.ClearUserInstructionsDir
                ? null
                : patch.UserInstructionsDir!=null
                    ? ValidateTrustedUserDir(patch.UserInstructionsDir)
                    : current.UserInstructionsDir;
            var nextSteward=current.Steward;
            if (patch.Steward!=null)
            {
                var (chosen,refused)=Longe.Agent.LocalAgentRules.Choose(current.Steward,owner:true,
                    patch.Steward==current.Steward || patch.StewardConfirmed,patch.Steward);
                if (refused!=null) throw new HostError(refused,refused=="DENIED" ? 403 : 400);
                nextSteward=chosen ?? "longe";
            }
            var merged=new ShellPreferences(
                patch.ShowTutorial ?? current.ShowTutorial,
                patch.Revision,
                patch.ThemeMode ?? current.ThemeMode,
                patch.ShowLandscape ?? current.ShowLandscape,
                patch.ChatWidth ?? current.ChatWidth,
                patch.SendShortcut ?? current.SendShortcut,
                patch.TerminalFontSize ?? current.TerminalFontSize,
                patch.ShowSolarTermName ?? current.ShowSolarTermName,
                nextUserDir,
                patch.AutoCleanupArtifacts ?? current.AutoCleanupArtifacts,
                current.LastCleanupAt,
                current.LastCleanupBytes,
                patch.AutoCleanupWorktrees ?? current.AutoCleanupWorktrees,
                patch.WorktreeQuietMinutes ?? current.WorktreeQuietMinutes,
                patch.DeskStyle ?? current.DeskStyle,
                patch.DeskOpen ?? current.DeskOpen,
                patch.DeskHints ?? current.DeskHints,
                nextSteward,
                patch.DeskPass is not { } pass || current.DeskPassed?.Contains(pass)==true ? current.DeskPassed :
                    [..(current.DeskPassed ?? []).TakeLast(MaxPassed-1),pass],
                patch.LayoutNav ?? current.LayoutNav,
                patch.LayoutSide ?? current.LayoutSide,
                patch.ClearLayoutNavWidth ? null : patch.LayoutNavWidth ?? current.LayoutNavWidth,
                patch.ClearLayoutSideWidth ? null : patch.LayoutSideWidth ?? current.LayoutSideWidth,
                patch.LayoutSideHeight ?? current.LayoutSideHeight,
                patch.LayoutRail ?? current.LayoutRail,
                patch.LayoutTabs ?? current.LayoutTabs,
                patch.RightPanelWidth ?? current.RightPanelWidth,
                patch.AutoCheckUpdates ?? current.AutoCheckUpdates,
                patch.AutoDownloadUpdates ?? current.AutoDownloadUpdates,
                patch.RepeatedCallThreshold ?? current.RepeatedCallThreshold,
                patch.ReasoningLoopMinSpan ?? current.ReasoningLoopMinSpan,
                patch.RunawayArgsWindow ?? current.RunawayArgsWindow,
                patch.StreamIdleTimeoutSeconds ?? current.StreamIdleTimeoutSeconds,
                patch.StreamAbsoluteTimeoutMinutes ?? current.StreamAbsoluteTimeoutMinutes);
            if (!Valid(merged)) throw new HostError("BAD_INPUT");
            if (Same(merged,current)) return current;
            var next=merged with {Revision=current.Revision+1};
            DevelopmentProfile.Store(home,Name,next,HostJsonContext.Strict.ShellPreferences);
            return next;
        }
    }

    // Not a user choice, so the revision stays: an open settings tab must not lose its next save
    // because the automatic cleanup ran in the background. A patch never carries these fields.
    internal void RecordCleanup(DateTimeOffset at,long freedBytes)
    {
        lock (gate)
        {
            var current=Read();
            var next=current with {Revision=Math.Max(1,current.Revision),LastCleanupAt=at,LastCleanupBytes=freedBytes};
            DevelopmentProfile.Store(home,Name,next,HostJsonContext.Strict.ShellPreferences);
        }
    }

    private static string? ValidateTrustedUserDir(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Length>1024 || raw.Contains('\0') || !Path.IsPathRooted(raw)) throw new HostError("BAD_INPUT");
        var full=Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || Path.GetDirectoryName(full)==null ||
            full.Split('/').Any(p=>p is ".git" or ".ssh" or ".gnupg" or ".aws" or ".config" or ".kube"))
            throw new HostError("BAD_INPUT");
        try
        {
            LocalPathProbe.RequireOwnerControlledDirectoryChain(full);
            if (!LocalPathProbe.Inspect(full).IsTrustedOwnerDirectory) throw new HostError("BAD_INPUT");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HostError("BAD_INPUT");
        }
        return full;
    }

    private static bool Same(ShellPreferences a,ShellPreferences b) =>
        a.ShowTutorial==b.ShowTutorial && a.ThemeMode==b.ThemeMode && a.ShowLandscape==b.ShowLandscape &&
        a.ChatWidth==b.ChatWidth && a.SendShortcut==b.SendShortcut && a.TerminalFontSize==b.TerminalFontSize &&
        a.ShowSolarTermName==b.ShowSolarTermName && a.UserInstructionsDir==b.UserInstructionsDir &&
        a.AutoCleanupArtifacts==b.AutoCleanupArtifacts &&
        a.AutoCleanupWorktrees==b.AutoCleanupWorktrees &&
        a.WorktreeQuietMinutes==b.WorktreeQuietMinutes &&
        a.DeskStyle==b.DeskStyle && a.DeskOpen==b.DeskOpen && a.DeskHints==b.DeskHints && a.Steward==b.Steward &&
        (a.DeskPassed ?? []).SequenceEqual(b.DeskPassed ?? []) &&
        a.LayoutNav==b.LayoutNav && a.LayoutSide==b.LayoutSide && a.LayoutNavWidth==b.LayoutNavWidth &&
        a.LayoutSideWidth==b.LayoutSideWidth && a.LayoutSideHeight==b.LayoutSideHeight &&
        a.LayoutRail==b.LayoutRail && a.LayoutTabs==b.LayoutTabs && a.RightPanelWidth==b.RightPanelWidth &&
        a.AutoCheckUpdates==b.AutoCheckUpdates && a.AutoDownloadUpdates==b.AutoDownloadUpdates &&
        a.LastCleanupAt==b.LastCleanupAt && a.LastCleanupBytes==b.LastCleanupBytes &&
        a.RepeatedCallThreshold==b.RepeatedCallThreshold && a.ReasoningLoopMinSpan==b.ReasoningLoopMinSpan &&
        a.RunawayArgsWindow==b.RunawayArgsWindow && a.StreamIdleTimeoutSeconds==b.StreamIdleTimeoutSeconds &&
        a.StreamAbsoluteTimeoutMinutes==b.StreamAbsoluteTimeoutMinutes;

    private static bool Valid(ShellPreferences value) =>
        value.ThemeMode is null or "light" or "dark" or "system" &&
        value.ChatWidth is "standard" or "wide" &&
        value.SendShortcut is "enter" or "mod-enter" &&
        value.TerminalFontSize is >=12 and <=16 &&
        value.WorktreeQuietMinutes is >=Longe.Agent.WorktreeAutoCleanup.MinQuietMinutes and <=Longe.Agent.WorktreeAutoCleanup.MaxQuietMinutes &&
        value.DeskStyle is "shore" or "glaze" &&
        value.Steward is "longe" or "codex" or "claude" or "pi" &&
        value.LayoutNav is "left" or "right" &&
        value.LayoutSide is "left" or "right" &&
        value.LayoutNavWidth is null or (>=144 and <=1024) &&
        value.LayoutSideWidth is null or (>=144 and <=2400) &&
        value.LayoutSideHeight is >=144 and <=1024 &&
        value.RightPanelWidth is 0 or (>=240 and <=820) &&
        AgentGuardSettings.IsValid(value.RepeatedCallThreshold,value.ReasoningLoopMinSpan,
            value.RunawayArgsWindow,value.StreamIdleTimeoutSeconds,value.StreamAbsoluteTimeoutMinutes) &&
        (value.DeskPassed==null || value.DeskPassed.Length<=MaxPassed &&
            value.DeskPassed.All(p=>p is {Length:14} && p.All(char.IsAsciiHexDigitLower))) &&
        (value.UserInstructionsDir==null || (value.UserInstructionsDir.Length<=1024 &&
            !value.UserInstructionsDir.Contains('\0') && Path.IsPathRooted(value.UserInstructionsDir) &&
            !value.UserInstructionsDir.Split('/').Any(p=>p is ".git" or ".ssh" or ".gnupg" or ".aws" or ".config" or ".kube")));
}

internal sealed record RailView(string Grouping,string Sorting,string Archive,
    IReadOnlyList<string> Sessions,IReadOnlyList<string> Projects,long Revision);

// D-33 / R-12. An order arranged by hand must outlive the loopback port. The profile keeps
// opaque identities only, never a title, a path or a draft.
internal sealed class RailSettings(string home)
{
    private const string Name="shell-rail-v1.json";
    private const int MaxSessions=4000,MaxProjects=1000;
    private readonly Lock gate=new();

    internal RailView Read()
    {
        lock (gate)
        {
            var info=new FileInfo(Path.Combine(home,Name));
            if (!info.Exists && info.LinkTarget==null && !Directory.Exists(info.FullName))
                return new("project","updated","hide",[],[],0);
            var value=DevelopmentProfile.Load(home,Name,1024*1024,HostJsonContext.Strict.RailView);
            if (value.Revision is <1 or >=9007199254740991L || !Valid(value)) throw new HostError("READ_ONLY");
            return value;
        }
    }

    internal RailView Save(RailView input)
    {
        lock (gate)
        {
            var current=Read();
            if (input.Revision!=current.Revision) throw new HostError("STALE");
            if (!Valid(input)) throw new HostError("BAD_INPUT");
            if (Same(input,current)) return current;
            var next=input with {Revision=current.Revision+1};
            DevelopmentProfile.Store(home,Name,next,HostJsonContext.Strict.RailView);
            return next;
        }
    }

    private static bool Same(RailView a,RailView b) =>
        a.Grouping==b.Grouping && a.Sorting==b.Sorting && a.Archive==b.Archive &&
        a.Sessions.SequenceEqual(b.Sessions) && a.Projects.SequenceEqual(b.Projects);

    private static bool Valid(RailView view) =>
        view.Grouping is "project" or "tree" or "single" &&
        view.Sorting is "manual" or "updated" or "created" &&
        view.Archive is "hide" or "all" or "only" &&
        Opaque(view.Sessions,MaxSessions) && Opaque(view.Projects,MaxProjects);

    private static bool Opaque(IReadOnlyList<string>? ids,int limit) =>
        ids!=null && ids.Count<=limit && ids.Distinct().Count()==ids.Count &&
        ids.All(id=>id is {Length:>=16 and <=128} && id.All(char.IsAsciiHexDigitLower));
}

internal sealed record AppUiStyleView(IReadOnlyDictionary<string,string> Styles,long Revision);

internal sealed record AppUiStylePatch(string AppId,string Style);

// D-151. Per-app UI style overrides ("qingliu" default, optional "baici") live in an additive
// profile file so shell-preferences-v1.json stays strictly rollback-compatible under Strict JSON.
internal sealed class AppUiStyleSettings(string home)
{
    private const string Name="app-ui-styles-v1.json";
    private const int MaxEntries=256;
    private readonly Lock gate=new();

    internal AppUiStyleView Read()
    {
        lock (gate)
        {
            var info=new FileInfo(Path.Combine(home,Name));
            if (!info.Exists && info.LinkTarget==null && !Directory.Exists(info.FullName))
                return new(new Dictionary<string,string>(StringComparer.Ordinal),0);
            AppUiStyleView value;
            try { value=DevelopmentProfile.Load(home,Name,64*1024,HostJsonContext.Strict.AppUiStyleView); }
            catch (System.Text.Json.JsonException) { throw new HostError("READ_ONLY"); }
            if (value.Revision is <1 or >=9007199254740991L || !Valid(value)) throw new HostError("READ_ONLY");
            return value;
        }
    }

    internal AppUiStyleView Set(AppUiStylePatch input)
    {
        lock (gate)
        {
            if (input==null || !ValidAppId(input.AppId) || input.Style is not ("qingliu" or "baici"))
                throw new HostError("BAD_INPUT", 400);
            var current=Read();
            var nextMap=new Dictionary<string,string>(current.Styles,StringComparer.Ordinal);
            var existing=nextMap.TryGetValue(input.AppId,out var prev) ? prev : "qingliu";
            if (existing==input.Style) return current;
            if (input.Style=="qingliu") nextMap.Remove(input.AppId);
            else
            {
                if (!nextMap.ContainsKey(input.AppId) && nextMap.Count>=MaxEntries) throw new HostError("BAD_INPUT", 400);
                nextMap[input.AppId]="baici";
            }
            var next=new AppUiStyleView(nextMap,Math.Max(1,current.Revision+1));
            DevelopmentProfile.Store(home,Name,next,HostJsonContext.Strict.AppUiStyleView);
            return next;
        }
    }

    private static bool Valid(AppUiStyleView view) =>
        view.Styles!=null && view.Styles.Count<=MaxEntries &&
        view.Styles.All(kv=>ValidAppId(kv.Key) && kv.Value is "qingliu" or "baici");

    private static bool ValidAppId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length is >=1 and <=128 &&
        id.All(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}

internal sealed record RailGroupView(IReadOnlyList<string> CollapsedGroups,long Revision);

// D-106 / R-12 / D-16 / D-103. Group collapse state lives in an additive profile file so
// shell-rail-v1.json remains strictly compatible across upgrades and rollbacks under
// DevelopmentProfile.Json. Only opaque group identities are stored, never names or paths.
internal sealed class RailGroupSettings(string home)
{
    private const string Name="shell-rail-groups-v1.json";
    private const int MaxGroups=1000;
    private readonly Lock gate=new();

    internal RailGroupView Read()
    {
        lock (gate)
        {
            var info=new FileInfo(Path.Combine(home,Name));
            if (!info.Exists && info.LinkTarget==null && !Directory.Exists(info.FullName))
                return new([],0);
            RailGroupView value;
            try { value=DevelopmentProfile.Load(home,Name,256*1024,HostJsonContext.Strict.RailGroupView); }
            catch (System.Text.Json.JsonException) { throw new HostError("READ_ONLY"); }
            if (value.Revision is <1 or >=9007199254740991L || !Valid(value)) throw new HostError("READ_ONLY");
            return value;
        }
    }

    internal RailGroupView Save(RailGroupView input)
    {
        lock (gate)
        {
            var current=Read();
            if (input.Revision!=current.Revision) throw new HostError("STALE");
            if (!Valid(input)) throw new HostError("BAD_INPUT");
            if (input.CollapsedGroups.SequenceEqual(current.CollapsedGroups)) return current;
            var next=input with {Revision=current.Revision+1};
            DevelopmentProfile.Store(home,Name,next,HostJsonContext.Strict.RailGroupView);
            return next;
        }
    }

    private static bool Valid(RailGroupView view) =>
        view.CollapsedGroups!=null && view.CollapsedGroups.Count<=MaxGroups &&
        view.CollapsedGroups.Distinct().Count()==view.CollapsedGroups.Count &&
        view.CollapsedGroups.All(id=>id is {Length:>=16 and <=128} && id.All(char.IsAsciiHexDigitLower));
}
