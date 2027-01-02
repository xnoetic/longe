using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

// M3 #51, Host S-11, Workbench S-32, D-72 point 2, D-77.
// Covers all 5 D-72 layout rules, monitor-shrink clamping, focus fallback, corrupt-file degradation,
// terminal reconnect authorization rules, and ephemeral WindowPresence separation from ViewRegistry.
public sealed class LayoutAndLeaveTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-layout-" + Guid.NewGuid().ToString("N"));

    public LayoutAndLeaveTests() => DevelopmentProfile.InitializeHost(home);

    public void Dispose()
    {
        if (Directory.Exists(home)) Directory.Delete(home, true);
    }

    private static string Hex32(char c) => new(c, 32);
    private static string Hex64(char c) => new(c, 64);

    [Fact]
    public void D72_Rule1_ForbiddenVolatileAndSecretFieldsRejectedOnSaveAndSkippedOnRead()
    {
        var settings = new WorkspaceLayoutSettings(home);
        var ws = Hex32('a');
        var session = Hex32('b');

        // Saving valid entry works.
        var valid = new LayoutEntry(
            WorkspaceLayoutSettings.BundledIdentity,
            LayoutRecovery.WindowMain,
            "session",
            session,
            ws,
            new WindowBounds(100, 80, 1024, 720),
            LayoutRecovery.FocusComposer,
            new LayoutPanelState("open", 360, LayoutRecovery.PanelFiles, [LayoutRecovery.PanelFiles, LayoutRecovery.PanelInfo]));
        var saved = settings.SaveBundled(new LayoutSaveRequest(0, [valid]));
        Assert.Equal(1, saved.Revision);
        Assert.Single(saved.Entries);

        // Inject one valid entry plus multiple entries carrying forbidden volatile/secret fields
        // (viewId, generation, token, lease, ticket, draft, credential, approval).
        var rawPath = Path.Combine(home, WorkspaceLayoutSettings.BundledFile);
        var injected = """
        {
          "version": 1,
          "revision": 2,
          "entries": [
            {
              "appIdentity": "ai.longe.workbench",
              "slotId": "longe.window.main",
              "objectKind": "session",
              "objectId": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
              "workspace": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "focusTarget": "longe.focus.composer"
            },
            {
              "appIdentity": "ai.longe.workbench",
              "slotId": "longe.window.detached.session",
              "objectKind": "session",
              "objectId": "cccccccccccccccccccccccccccccccc",
              "viewId": "dddddddddddddddddddddddddddddddd"
            },
            {
              "appIdentity": "ai.longe.workbench",
              "slotId": "longe.window.detached.review",
              "objectKind": "review",
              "objectId": "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",
              "generation": 7,
              "token": "secret-token",
              "ticket": "one-time-ticket"
            },
            {
              "appIdentity": "ai.longe.workbench",
              "slotId": "longe.window.detached.tools",
              "objectKind": "tools",
              "objectId": "ffffffffffffffffffffffffffffffff",
              "draft": "绝不能进布局的正文",
              "credential": "sk-secret",
              "approval": true
            }
          ]
        }
        """;
        File.WriteAllText(rawPath, injected);

        var loaded = settings.ReadBundled();
        Assert.False(loaded.Corrupted);
        Assert.Equal(2, loaded.Revision);
        Assert.Equal(3, loaded.SkippedCount);
        var kept = Assert.Single(loaded.Entries);
        Assert.Equal(LayoutRecovery.WindowMain, kept.SlotId);
        Assert.Equal(session, kept.ObjectId);
    }

    [Fact]
    public void D72_Rule2_PrefixedPanelSlotsAndSandboxTerminalExclusion()
    {
        Assert.True(LayoutRecovery.IsValidPanelSlotId(LayoutRecovery.PanelTerminal));
        Assert.True(LayoutRecovery.IsValidPanelSlotId(LayoutRecovery.PanelFiles));
        Assert.True(LayoutRecovery.IsValidPanelSlotId(LayoutRecovery.PanelTrace));
        Assert.Equal(LayoutRecovery.PanelTrace, LayoutRecovery.NormalizePanelSlot("trace"));
        Assert.Equal(LayoutRecovery.PanelTrace, LayoutRecovery.NormalizePanelSlot(LayoutRecovery.PanelTrace));
        Assert.True(LayoutRecovery.IsValidPanelSlotId(LayoutRecovery.PanelLiupei));
        Assert.Equal(LayoutRecovery.PanelLiupei, LayoutRecovery.NormalizePanelSlot("liupei"));
        Assert.Equal(LayoutRecovery.PanelLiupei, LayoutRecovery.NormalizePanelSlot(LayoutRecovery.PanelLiupei));
        Assert.True(LayoutRecovery.IsValidPanelSlotId("app.example.notes.preview"));
        var package = "example." + new string('a', 120);
        Assert.Equal(package, LayoutRecovery.PanelPackage($"app.{package}.preview"));
        Assert.Null(LayoutRecovery.PanelPackage($"app.{package}x.preview"));
        Assert.Null(LayoutRecovery.PanelPackage("app.example..notes.preview"));
        Assert.Null(LayoutRecovery.PanelPackage("app.example.-notes.preview"));
        Assert.False(LayoutRecovery.IsValidPanelSlotId("files"));
        Assert.False(LayoutRecovery.IsValidPanelSlotId("trace"));
        Assert.False(LayoutRecovery.IsValidPanelSlotId("liupei"));
        Assert.False(LayoutRecovery.IsValidPanelSlotId("terminal"));
        Assert.False(LayoutRecovery.IsValidPanelSlotId("unknown.slot"));

        // R-23: sandboxed pages can never open the terminal slot.
        Assert.False(LayoutRecovery.IsAllowedSandboxPanelSlot("terminal"));
        Assert.False(LayoutRecovery.IsAllowedSandboxPanelSlot(LayoutRecovery.PanelTerminal));
        Assert.True(LayoutRecovery.IsAllowedSandboxPanelSlot("files"));
        Assert.True(LayoutRecovery.IsAllowedSandboxPanelSlot("trace"));
        Assert.True(LayoutRecovery.IsAllowedSandboxPanelSlot(LayoutRecovery.PanelTrace));
        Assert.True(LayoutRecovery.IsAllowedSandboxPanelSlot("liupei"));
        Assert.True(LayoutRecovery.IsAllowedSandboxPanelSlot(LayoutRecovery.PanelLiupei));
        Assert.True(LayoutRecovery.IsAllowedSandboxPanelSlot(LayoutRecovery.PanelInfo));
        Assert.True(LayoutRecovery.IsAllowedSandboxPanelSlot("app.example.notes.preview"));

        var settings = new WorkspaceLayoutSettings(home);
        var bad = new LayoutEntry(
            WorkspaceLayoutSettings.BundledIdentity,
            "bareSlot",
            "application",
            Hex64('1'));
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() =>
            settings.SaveBundled(new LayoutSaveRequest(0, [bad]))).Code);

        var appSlot = new LayoutEntry(
            WorkspaceLayoutSettings.BundledIdentity,
            LayoutRecovery.WindowMain,
            "session",
            Hex32('1'),
            Panel: new LayoutPanelState("open", 340, "app.example.notes.preview", ["app.example.notes.preview"]));
        Assert.Equal(1, settings.SaveBundled(new LayoutSaveRequest(0, [appSlot])).Revision);
    }

    [Theory]
    [InlineData("longe.window.future", "session", "")]
    [InlineData("longe.window.main", "future_kind", "")]
    [InlineData("unprefixed", "session", "")]
    [InlineData("longe.window.main", "session", """, "bounds":{"x":"bad","y":0,"width":600,"height":480}""")]
    [InlineData("longe.window.main", "session", """, "panel":{"mode":"open","width":false}""")]
    [InlineData("longe.window.main", "session", """, "panel":{"mode":"\ud800"}""")]
    public void D72_Rule3_OneBadEntryDoesNotDiscardItsNeighbors(string slot, string kind, string extra)
    {
        var path = Path.Combine(home, WorkspaceLayoutSettings.BundledFile);
        File.WriteAllText(path, $$"""
        {
          "version": 1,
          "revision": 4,
          "entries": [
            {
              "appIdentity": "ai.longe.workbench",
              "slotId": "longe.window.main",
              "objectKind": "session",
              "objectId": "11111111111111111111111111111111",
              "workspace": "22222222222222222222222222222222"
            },
            {
              "appIdentity": "ai.longe.workbench",
              "slotId": "{{slot}}",
              "objectKind": "{{kind}}",
              "objectId": "33333333333333333333333333333333"{{extra}}
            },
            {
              "appIdentity": "host:tutorial",
              "slotId": "longe.window.detached.tutorial",
              "objectKind": "tutorial",
              "objectId": "lesson"
            }
          ]
        }
        """);

        var doc = new WorkspaceLayoutSettings(home).ReadBundled();
        Assert.False(doc.Corrupted);
        Assert.Equal(1, doc.SkippedCount);
        Assert.Equal(2, doc.Entries.Length);
        Assert.Equal(LayoutRecovery.WindowMain, doc.Entries[0].SlotId);
        Assert.Equal(LayoutRecovery.WindowDetachedTutorial, doc.Entries[1].SlotId);
    }

    [Fact]
    public void S11_AutosaveCannotOverwriteDamageThatOccurredAfterOpening()
    {
        var settings = new WorkspaceLayoutSettings(home);
        var opened = settings.SaveBundled(new(0, [
            new LayoutEntry(WorkspaceLayoutSettings.BundledIdentity, LayoutRecovery.WindowMain, "session", Hex32('a'))
        ]));
        var path = Path.Combine(home, WorkspaceLayoutSettings.BundledFile);
        var damaged = "{truncated"u8.ToArray();
        File.WriteAllBytes(path, damaged);

        Assert.Equal("READ_ONLY", Assert.Throws<HostError>(() => settings.SaveBundled(new(opened.Revision, []))).Code);
        Assert.Equal(damaged, File.ReadAllBytes(path));
    }

    [Fact]
    public void D72_PanelSlotMatchesTheWholePackageIdWhenOnePackagePrefixesAnother()
    {
        const string live = "app.example.notes.preview";
        const string disabled = "app.example.notes.pro.preview";
        var app = new AppSummary(Hex64('a'), "example.notes", "笔记", [],
            new HostState("active", "applications", "1.0.0", 3, 1, "Longe", Hex64('f'), Hex64('d'), new DataSummary(true, true), [], null, 0, null, null),
            Running: true, Problem: null, AvailableCapabilities: []);
        var other = app with { Id = "example.notes.pro", Key = Hex64('b'), Running = false,
            Installation = app.Installation with { State = "disabled" } };
        var state = new CenterView("management", [app, other],
            new RuntimeView(true, 1, 1, 0, 0, [], [new RunningApp(app.Key, 3, "notes")]), false, null,
            new LaunchPlan(null, "management"), [], []);
        var settings = new WorkspaceLayoutSettings(home);
        var identity = $"{app.Id}@{app.Installation.Fingerprint}";
        var doc = settings.SaveApp(identity, new(0, [
            new LayoutEntry(identity, disabled, "application", app.Key),
            new LayoutEntry(identity, LayoutRecovery.WindowDetachedApplication, "application", app.Key,
                Panel: new LayoutPanelState("open", 340, disabled, [disabled, live, LayoutRecovery.PanelInfo]))
        ]));
        var restored = settings.ResolveRestore(doc, state, null, new());
        Assert.Equal(1, restored.SkippedCount);
        var panel = Assert.Single(restored.Entries).Panel!;
        Assert.Equal([live, LayoutRecovery.PanelInfo], panel.OpenSlots!);
        Assert.Equal(live, panel.ActiveSlot);
    }

    [Fact]
    public void D72_Rule4_And_Rule5_RailUntouched_BundledFixedPath_NonBundledByIdentity()
    {
        var rail = new RailSettings(home);
        var railGroups = new RailGroupSettings(home);
        var railPath = Path.Combine(home, "shell-rail-v1.json");
        var railGroupsPath = Path.Combine(home, "shell-rail-groups-v1.json");
        rail.Save(new RailView("project", "updated", "hide", [Hex32('a')], [Hex64('b')], 0));
        railGroups.Save(new RailGroupView([Hex32('c')], 0));
        var railBefore = File.ReadAllBytes(railPath);
        var railGroupsBefore = File.ReadAllBytes(railGroupsPath);

        var settings = new WorkspaceLayoutSettings(home);
        settings.SaveBundled(new LayoutSaveRequest(0, [
            new LayoutEntry(WorkspaceLayoutSettings.BundledIdentity, LayoutRecovery.WindowMain, "session", Hex32('a'))
        ]));
        Assert.True(File.Exists(Path.Combine(home, WorkspaceLayoutSettings.BundledFile)));

        // Different publisher fingerprints for non-bundled apps produce strictly separate files.
        var appA = $"example.notes@{Hex64('1')}";
        var appB = $"example.notes@{Hex64('2')}";
        settings.SaveApp(appA, new LayoutSaveRequest(0, [
            new LayoutEntry(appA, LayoutRecovery.WindowDetachedApplication, "application", Hex64('a'))
        ]));
        settings.SaveApp(appB, new LayoutSaveRequest(0, [
            new LayoutEntry(appB, LayoutRecovery.WindowDetachedApplication, "application", Hex64('b'))
        ]));

        var fileA = Path.Combine(home, WorkspaceLayoutSettings.AppLayoutsDir, WorkspaceLayoutSettings.FileNameForIdentity(appA));
        var fileB = Path.Combine(home, WorkspaceLayoutSettings.AppLayoutsDir, WorkspaceLayoutSettings.FileNameForIdentity(appB));
        Assert.NotEqual(fileA, fileB);
        Assert.True(File.Exists(fileA) && File.Exists(fileB));
        Assert.Equal(Hex64('a'), settings.ReadApp(appA).Entries.Single().ObjectId);
        Assert.Equal(Hex64('b'), settings.ReadApp(appB).Entries.Single().ObjectId);

        // shell-rail-v1.json and shell-rail-groups-v1.json stay byte-for-byte unchanged (D-16 / D-103).
        Assert.Equal(railBefore, File.ReadAllBytes(railPath));
        Assert.Equal(railGroupsBefore, File.ReadAllBytes(railGroupsPath));
    }

    [Fact]
    public void S11_MonitorRemovalClampsWindowIntoVisiblePrimaryAndHandlesCorruptFileWithoutOverwriting()
    {
        var primary = new DisplayRect(0, 0, 1440, 900);
        // External right monitor removed (window was at x=1920, y=120).
        var clampedRight = LayoutRecovery.ClampToDisplays(new WindowBounds(1920, 120, 1100, 760), [primary]);
        Assert.InRange(clampedRight.X, 0, primary.Width - clampedRight.Width);
        Assert.InRange(clampedRight.Y, 0, primary.Height - clampedRight.Height);
        Assert.True(clampedRight.X + clampedRight.Width <= primary.Width);
        Assert.True(clampedRight.Y + clampedRight.Height <= primary.Height);

        // External left monitor with negative X origin removed (window was at x=-1200, y=50).
        var clampedLeft = LayoutRecovery.ClampToDisplays(new WindowBounds(-1200, 50, 980, 700), [primary]);
        Assert.Equal(0, clampedLeft.X);
        Assert.True(clampedLeft.X + clampedLeft.Width <= primary.Width);

        // Display shrunk smaller than saved window dimensions.
        var tiny = new DisplayRect(0, 0, 640, 480);
        var clampedTiny = LayoutRecovery.ClampToDisplays(new WindowBounds(200, 200, 1200, 900), [tiny]);
        Assert.Equal(640, clampedTiny.Width);
        Assert.Equal(480, clampedTiny.Height);
        Assert.Equal(0, clampedTiny.X);
        Assert.Equal(0, clampedTiny.Y);

        // Corrupt top-level layout JSON fails safely without deleting/overwriting the file.
        var path = Path.Combine(home, WorkspaceLayoutSettings.BundledFile);
        const string broken = "{broken json!!!";
        File.WriteAllText(path, broken);
        var doc = new WorkspaceLayoutSettings(home).ReadBundled();
        Assert.True(doc.Corrupted);
        Assert.Empty(doc.Entries);
        Assert.Equal(broken, File.ReadAllText(path));
    }

    [Fact]
    public void S11_DisabledAppDropsToManagement_WorkspaceFaultFallsBackFocus_TerminalBoundsHold()
    {
        var settings = new WorkspaceLayoutSettings(home);
        var wsValid = Hex32('1');
        var wsRevoked = Hex32('2');
        var doc = new LayoutDocument(1, 1, [
            new LayoutEntry(WorkspaceLayoutSettings.BundledIdentity, LayoutRecovery.WindowMain, "session", Hex32('a'), wsRevoked,
                new WindowBounds(2400, 100, 1000, 700), "longe.focus.gone",
                new LayoutPanelState("open", 340, "app.future.ghost", [LayoutRecovery.PanelFiles, "app.future.ghost"])),
            new LayoutEntry($"example.gone@{Hex64('9')}", LayoutRecovery.WindowDetachedApplication, "application", Hex64('8'))
        ]);

        var wbKey = Hex64('a');
        var wbState = new AppSummary(wbKey, WorkspaceLayoutSettings.BundledIdentity, "Agent 工作台", [],
            new HostState("active", "applications", "1.0.0", 3, 1, "Longe", Hex64('f'), Hex64('d'), new DataSummary(true, true), [], null, 0, null, null),
            Running: true, Problem: null, AvailableCapabilities: [], HasSessions: true);
        var disabledState = new AppSummary(Hex64('b'), "example.gone", "已停用应用", [],
            new HostState("disabled", "applications", "1.0.0", 1, 2, "Other", Hex64('9'), Hex64('e'), new DataSummary(true, true), [], null, 0, null, null),
            Running: false, Problem: null, AvailableCapabilities: [], HasSessions: false);
        var center = new CenterView("management", [wbState, disabledState],
            new RuntimeView(true, 1, 1, 0, 0, [], [new RunningApp(wbKey, 3, "fiber-wb")]), false, null,
            new LaunchPlan(wbKey, "open"), [], []);

        var res = settings.ResolveRestore(doc, center, wbKey, new LayoutRestoreRequest(
            Displays: [new DisplayRect(0, 0, 1280, 800)],
            AvailableFocusTargets: [LayoutRecovery.FocusManagement],
            RevokedWorkspaces: [wsRevoked]));

        Assert.True(res.FallbackToManagement);
        Assert.Equal("fallbackFocus", res.Entries[0].Outcome);
        Assert.Equal(3, res.Entries[0].Generation); // Re-registered with live generation 3
        Assert.Equal(LayoutRecovery.FocusManagement, res.Entries[0].FocusTarget);
        Assert.Equal("workspace_revoked", res.Entries[0].Reason);
        Assert.Equal([LayoutRecovery.PanelFiles], res.Entries[0].Panel!.OpenSlots!);
        Assert.Equal(LayoutRecovery.PanelFiles, res.Entries[0].Panel!.ActiveSlot);
        Assert.True(res.Entries[0].Bounds!.X + res.Entries[0].Bounds!.Width <= 1280);

        Assert.Equal("dropToManagement", res.Entries[1].Outcome);
        Assert.Null(res.Entries[1].AppKey);
        Assert.Null(res.Entries[1].Generation);
        Assert.Equal("app_disabled", res.Entries[1].Reason);

        // Terminal bounds (S-11 / R-23).
        Assert.Equal(TerminalRestore.Hidden, LayoutRecovery.RestoreTerminal(false, TerminalState.Running));
        Assert.Equal(TerminalRestore.Hidden, LayoutRecovery.RestoreTerminal(false, TerminalState.Exited));
        Assert.Equal(TerminalRestore.Reconnect, LayoutRecovery.RestoreTerminal(true, TerminalState.Running));
        Assert.Equal(TerminalRestore.ShowExited, LayoutRecovery.RestoreTerminal(true, TerminalState.Exited));

        // WindowPresence is strictly separate from ViewRegistry counters.
        var presence = new WindowPresence();
        var w1 = presence.Register("main");
        var w2 = presence.Register("detached");
        Assert.Equal((2, false, true), presence.Snapshot(w2));
        Assert.Equal(1, presence.Close(w1));
        Assert.Equal((1, true, false), presence.Snapshot(w2));
        Assert.Equal(0, presence.Close(w2));
        Assert.Equal(0, new ViewRegistry().Snapshot().Active);
    }
}
