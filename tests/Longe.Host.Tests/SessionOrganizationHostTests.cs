using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

// D-106, R-12, D-16, D-103, R-58 (#261).
// Verifies additive RailGroupSettings (`shell-rail-groups-v1.json`), strict backward & forward
// compatibility of `shell-rail-v1.json` under DevelopmentProfile.Json, and Layer 4 hard protection
// of `organization-v1.json` in StorageCleaner.
public sealed class SessionOrganizationHostTests : IAsyncDisposable
{
    private const long TB = 1_000_000_000_000;
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-org-host-" + Guid.NewGuid().ToString("N"));

    public SessionOrganizationHostTests() => Directory.CreateDirectory(home);

    private sealed class FakeVolume : IStorageVolume
    {
        public (long Free, long Total)? Measure() => (TB / 2, TB);
        public void TryWrite() { }
    }

    [Fact]
    public void RailGroupSettings_CrudCasStaleBadInputAndOpaqueIdEnforcement()
    {
        var groups = new RailGroupSettings(home);
        var initial = groups.Read();
        Assert.Empty(initial.CollapsedGroups);
        Assert.Equal(0, initial.Revision);

        var g1 = "0123456789abcdef0123456789abcdef";
        var g2 = "fedcba9876543210fedcba9876543210";

        var saved = groups.Save(new RailGroupView([g1, g2], 0));
        Assert.Equal(1, saved.Revision);
        Assert.Equal([g1, g2], saved.CollapsedGroups);

        // Idempotent save does not bump revision
        var same = groups.Save(new RailGroupView([g1, g2], 1));
        Assert.Equal(1, same.Revision);

        // Stale revision rejected
        Assert.Equal("STALE", Assert.Throws<HostError>(() => groups.Save(new RailGroupView([g1], 0))).Code);

        // Reject duplicates, uppercase, non-hex / plaintext names, short ids, and >1000 items
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => groups.Save(new RailGroupView([g1, g1], 1))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => groups.Save(new RailGroupView(["ABCDEF0123456789"], 1))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => groups.Save(new RailGroupView(["设计组名称不能进宿主轮廓"], 1))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => groups.Save(new RailGroupView(["0123456789abcde"], 1))).Code);
        var tooMany = Enumerable.Range(0, 1001).Select(i => i.ToString("x32")).ToArray();
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => groups.Save(new RailGroupView(tooMany, 1))).Code);

        // Corrupt file fails closed as READ_ONLY without overwriting
        var path = Path.Combine(home, "shell-rail-groups-v1.json");
        File.WriteAllText(path, "{ invalid json");
        Assert.Equal("READ_ONLY", Assert.Throws<HostError>(() => groups.Read()).Code);
    }

    // Freeze the shape the previous receiver accepted, independent of this build's RailView.
    private sealed record LegacyRailV1(string Grouping, string Sorting, string Archive,
        IReadOnlyList<string> Sessions, IReadOnlyList<string> Projects, long Revision);

    [Fact]
    public void ShellRailV1_StrictUpgradeAndRollbackCompatibilityUnderDevelopmentProfileJson()
    {
        var s1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var p1 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var g1 = "cccccccccccccccccccccccccccccccc";

        // Simulate a legacy profile containing only shell-rail-v1.json
        var legacyRailJson = JsonSerializer.Serialize(
            new LegacyRailV1("project", "manual", "hide", [s1], [p1], 3), TestPackages.FixtureJson);
        var railPath = Path.Combine(home, "shell-rail-v1.json");
        File.WriteAllText(railPath, legacyRailJson);

        var rail = new RailSettings(home);
        var railGroups = new RailGroupSettings(home);

        // Upgrade: reads existing shell-rail-v1.json cleanly and stores collapse state in additive file
        var loadedRail = rail.Read();
        Assert.Equal(3, loadedRail.Revision);
        Assert.Equal([s1], loadedRail.Sessions);
        var savedGroups = railGroups.Save(new RailGroupView([g1], 0));
        Assert.Equal(1, savedGroups.Revision);

        // Saving rail afterwards must NOT inject any extra fields into shell-rail-v1.json
        var updatedRail = rail.Save(loadedRail with { Grouping = "tree" });
        Assert.Equal(4, updatedRail.Revision);

        using (var doc = JsonDocument.Parse(File.ReadAllText(railPath)))
        {
            var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(["archive", "grouping", "projects", "revision", "sessions", "sorting"], keys);
        }

        // Rollback simulation: strict old schema deserialization (Disallow unmapped + required ctor params) succeeds
        var rollbackLoaded = JsonSerializer.Deserialize<LegacyRailV1>(File.ReadAllBytes(railPath),
            TestPackages.FixtureJson)!;
        Assert.Equal(rollbackLoaded.Revision, rail.Read().Revision);
        Assert.Equal([s1], rollbackLoaded.Sessions);
        Assert.Equal([p1], rollbackLoaded.Projects);
        Assert.Equal("tree", rollbackLoaded.Grouping);
        Assert.Equal(4, rollbackLoaded.Revision);
    }

    [Fact]
    public async Task StorageCleanup_Layer4ProtectsOrganizationV1AcrossScanExecuteAutoCleanupAndAudit()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);

        var orgPath = Path.Combine(store, StorageCleaner.ProtectedOrganizationCatalogFile);
        var orgContent = """{"version":1,"revision":2,"tags":[],"groups":[],"memberships":{},"sessionTags":{},"pendingIntents":{}}""";
        File.WriteAllText(orgPath, orgContent);
        // Backdate well past all grace periods to ensure age never marks organization-v1.json cleanable
        File.SetLastWriteTimeUtc(orgPath, DateTime.UtcNow.AddDays(-60));

        var tmpPath = Path.Combine(store, ".longe-leftover.tmp");
        File.WriteAllText(tmpPath, "stale temp bytes");
        File.SetLastWriteTimeUtc(tmpPath, DateTime.UtcNow.AddDays(-10));

        await using var health = new StorageHealth(home, new FakeVolume());
        var settings = new ShellSettings(home);
        settings.Apply(new ShellPreferencesPatch(0, AutoCleanupArtifacts: true));

        await using var cleaner = new StorageCleaner(
            home,
            health,
            settings,
            () => store,
            () => null,
            () => ["signed@owner"],
            enableAutoTimer: false);

        // Overview counts organization-v1.json under Layer 4 SessionsAndReceiptsBytes
        var overview = cleaner.GetOverview();
        Assert.True(overview.SessionsAndReceiptsBytes >= new FileInfo(orgPath).Length);

        // Scan only picks up .longe-leftover.tmp, never organization-v1.json
        var scan = cleaner.Scan(new StorageScanInput("all_inactive", 1, false));
        Assert.Equal(1, scan.SafeResiduals.Count);
        Assert.Equal(new FileInfo(tmpPath).Length, scan.SafeResiduals.Bytes);

        // Execute full cleanup removes tmp residual and preserves organization-v1.json byte-for-byte
        var clean = cleaner.Execute(new StorageCleanInput(
            scan.ScanId,
            scan.Generation,
            IncludeSafeResiduals: true,
            IncludeArtifacts: true,
            IncludePractice: true));
        Assert.Equal(1, clean.RemovedCount);
        Assert.False(File.Exists(tmpPath));
        Assert.True(File.Exists(orgPath));
        Assert.Equal(orgContent, File.ReadAllText(orgPath));

        // Auto cleanup and audit both preserve organization-v1.json and report healthy
        cleaner.TryRunAutoCleanup();
        Assert.True(File.Exists(orgPath));
        Assert.Equal(orgContent, File.ReadAllText(orgPath));

        var audit = cleaner.Audit();
        Assert.True(audit.Healthy);
        Assert.Equal(0, audit.TempResiduals);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(home))
        {
            try { Directory.Delete(home, true); } catch { }
        }
        return ValueTask.CompletedTask;
    }
}
