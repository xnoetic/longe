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
    // R-46, R-50, workbench R-53: how the desk looks, whether it is open, the reminder, and who keeps it.
    string DeskStyle="lacquer",
    bool DeskOpen=true,
    bool DeskHints=true,
    string Steward="longe",
    // R-50. What the owner does not want to be reminded of again. Marks computed in the window, never a title.
    string[]? DeskPassed=null,
    // R-53. Window layout geometry and right panel width migrated out of browser localStorage.
    string LayoutNav="left",
    string LayoutSide="right",
    int? LayoutNavWidth=null,
    int LayoutSideWidth=360,
    int LayoutSideHeight=330,
    bool LayoutRail=true,
    bool LayoutTabs=true,
    int RightPanelWidth=0,
    // D-103 §9 #10 / R-62: Default-ON desktop update switches synced to the native shell.
    bool AutoCheckUpdates=true,
    bool AutoDownloadUpdates=true);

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
    int? LayoutSideHeight=null,
    bool? LayoutRail=null,
    bool? LayoutTabs=null,
    int? RightPanelWidth=null,
    bool? AutoCheckUpdates=null,
    bool? AutoDownloadUpdates=null);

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
            var value=DevelopmentProfile.Load<ShellPreferences>(home,Name,8192);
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
            DevelopmentProfile.Store(home,Name,next);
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
                patch.DeskStyle ?? current.DeskStyle,
                patch.DeskOpen ?? current.DeskOpen,
                patch.DeskHints ?? current.DeskHints,
                nextSteward,
                patch.DeskPass is not { } pass || current.DeskPassed?.Contains(pass)==true ? current.DeskPassed :
                    [..(current.DeskPassed ?? []).TakeLast(MaxPassed-1),pass],
                patch.LayoutNav ?? current.LayoutNav,
                patch.LayoutSide ?? current.LayoutSide,
                patch.ClearLayoutNavWidth ? null : patch.LayoutNavWidth ?? current.LayoutNavWidth,
                patch.LayoutSideWidth ?? current.LayoutSideWidth,
                patch.LayoutSideHeight ?? current.LayoutSideHeight,
                patch.LayoutRail ?? current.LayoutRail,
                patch.LayoutTabs ?? current.LayoutTabs,
                patch.RightPanelWidth ?? current.RightPanelWidth,
                patch.AutoCheckUpdates ?? current.AutoCheckUpdates,
                patch.AutoDownloadUpdates ?? current.AutoDownloadUpdates);
            if (!Valid(merged)) throw new HostError("BAD_INPUT");
            if (Same(merged,current)) return current;
            var next=merged with {Revision=current.Revision+1};
            DevelopmentProfile.Store(home,Name,next);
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
            DevelopmentProfile.Store(home,Name,next);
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
        a.DeskStyle==b.DeskStyle && a.DeskOpen==b.DeskOpen && a.DeskHints==b.DeskHints && a.Steward==b.Steward &&
        (a.DeskPassed ?? []).SequenceEqual(b.DeskPassed ?? []) &&
        a.LayoutNav==b.LayoutNav && a.LayoutSide==b.LayoutSide && a.LayoutNavWidth==b.LayoutNavWidth &&
        a.LayoutSideWidth==b.LayoutSideWidth && a.LayoutSideHeight==b.LayoutSideHeight &&
        a.LayoutRail==b.LayoutRail && a.LayoutTabs==b.LayoutTabs && a.RightPanelWidth==b.RightPanelWidth &&
        a.AutoCheckUpdates==b.AutoCheckUpdates && a.AutoDownloadUpdates==b.AutoDownloadUpdates &&
        a.LastCleanupAt==b.LastCleanupAt && a.LastCleanupBytes==b.LastCleanupBytes;

    private static bool Valid(ShellPreferences value) =>
        value.ThemeMode is null or "light" or "dark" or "system" &&
        value.ChatWidth is "standard" or "wide" &&
        value.SendShortcut is "enter" or "mod-enter" &&
        value.TerminalFontSize is >=12 and <=16 &&
        value.DeskStyle is "lacquer" or "water" or "scroll" or "stone" or "bamboo" &&
        value.Steward is "longe" or "codex" or "claude" or "pi" &&
        value.LayoutNav is "left" or "right" &&
        value.LayoutSide is "left" or "right" &&
        value.LayoutNavWidth is null or (>=144 and <=1024) &&
        value.LayoutSideWidth is >=144 and <=1024 &&
        value.LayoutSideHeight is >=144 and <=1024 &&
        value.RightPanelWidth is 0 or (>=240 and <=820) &&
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
            var value=DevelopmentProfile.Load<RailView>(home,Name,1024*1024);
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
            DevelopmentProfile.Store(home,Name,next);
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
