using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

// D-86, Host R-26..R-28 (#160). Four-layer storage cleanup, live-reference & TOCTOU protection,
// #152 CLEANED linkage, STORAGE_PAUSED zero-new-block escape hatch, default-off auto-cleanup & audit.
public sealed class StorageCleanupTests : IAsyncDisposable
{
    private const long TB = 1_000_000_000_000;
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-clean-" + Guid.NewGuid().ToString("N"));

    public StorageCleanupTests() => Directory.CreateDirectory(home);

    private sealed class DiskFull() : IOException("/Users/private/disk: No space left on device", 28);

    private sealed class FakeVolume : IStorageVolume
    {
        internal (long Free, long Total)? Space = (TB / 2, TB);
        public (long Free, long Total)? Measure() => Space;
        public void TryWrite() { }
    }

    private sealed class FakeModel(params Func<Turn, Completion>[] steps) : IModel
    {
        private int at;
        public ModelProfile Profile { get; } = new("helper", "本地模型", "local", false, 262144, 2048, Dialogue: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
            => Task.FromResult(steps[Math.Min(at++, steps.Length - 1)](turn));
    }

    private sealed class HostGate(StorageHealth h) : IStorageGate
    {
        public bool AllowsRequest => h.Admits(StorageWork.Request);
        public bool AllowsAutomatic => h.Admits(StorageWork.Automatic);
        public bool AllowsChange => h.Admits(StorageWork.Change);
        public bool Report(Exception error, string domain) => h.Report(error, domain);
    }

    private static JsonElement Call(AgentDesk desk, string op, object val, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(val, new JsonSerializerOptions(JsonSerializerDefaults.Web)), owner);

    private static async Task<JsonElement> WaitIdle(AgentDesk desk, string sid)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var snap = Call(desk, "snapshot", new { session = sid });
            if (!snap.GetProperty("busy").GetBoolean()) return snap;
            await Task.Delay(10, cts.Token);
        }
    }

    [Fact]
    public async Task PausedEscapeCleansLayer1AndLayer2ZeroNewBlockLinks152CleanedAndNeverAutoResumes()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        var projectDir = Directory.CreateDirectory(Path.Combine(home, "user-project")).FullName;
        var volume = new FakeVolume();
        await using var health = new StorageHealth(home, volume);
        var settings = new ShellSettings(home);

        var model = new FakeModel(
            turn => new Completion("", [new ToolCall("c1", "run_command",
                JsonSerializer.Serialize(new { command = "python3 -c \"print('LINE_' + 'X'*80 + '\\n' * 1, end='')\" ; python3 -c \"for i in range(900): print(f'ROW_{i:04d}_' + 'A'*60)\"", timeoutSeconds = 20 }))], new(10, 5)),
            _ => new Completion("命令跑完了。", [], new(10, 5)));

        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        { Storage = new HostGate(health) };

        await using var desk = new AgentDesk(binding, [new PracticeModel(), model]);
        var sid = Guid.NewGuid().ToString("N");
        Call(desk, "create", new { session = sid });
        var s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "project", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), root = projectDir }, owner: true);
        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "route", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "access", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), mode = "full" }, owner: true);

        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "draft", new { session = sid, version = s0.GetProperty("draftVersion").GetInt64(), text = "跑大输出命令" });
        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "submit", new
        {
            session = sid, request = Guid.NewGuid().ToString("N"),
            expected = s0.GetProperty("seq").GetInt64(), draftVersion = s0.GetProperty("draftVersion").GetInt64(),
            revision = s0.GetProperty("revision").GetString(), model = "helper", text = "跑大输出命令", write = false
        });
        var done = await WaitIdle(desk, sid);
        var toolResult = done.GetProperty("history").EnumerateArray()
            .Select(e => e.GetProperty("item"))
            .Last(e => e.GetProperty("kind").GetString() == "toolResult");
        var stepKey = toolResult.GetProperty("step").GetString()!;
        var artifactId = toolResult.GetProperty("artifacts")[0].GetProperty("artifactId").GetString()!;

        // Seed a crash temp file (>24h old) and an idle practice folder.
        var crashTmp = Path.Combine(store, ".longe-crash.tmp");
        File.WriteAllText(crashTmp, new string('T', 4096));
        File.SetLastWriteTimeUtc(crashTmp, DateTime.UtcNow.AddDays(-2));
        var pracDir = Directory.CreateDirectory(Path.Combine(store, "practice", Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(pracDir, "notes.md"), new string('P', 2048));

        // Inject ENOSPC -> STORAGE_PAUSED!
        Assert.True(health.Report(new DiskFull(), "sessions"));
        Assert.True(health.Snapshot.AdmissionPaused);
        Assert.True(health.Admits(StorageWork.Cleanup));
        Assert.False(health.Admits(StorageWork.Request));
        Assert.False(health.Admits(StorageWork.Change));

        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => desk, () => ["signed@owner"], enableAutoTimer: false);

        var scan = cleaner.Scan(new StorageScanInput(ArtifactScope: "all_inactive"));
        Assert.True(scan.Paused);
        Assert.Equal(1, scan.SafeResiduals.Count);
        Assert.Equal(1, scan.Artifacts.Count);
        Assert.Equal(1, scan.Practice.Count);

        // Execute Layer 1 + Layer 2 cleanup while STORAGE_PAUSED (zero new disk blocks).
        var cleaned = cleaner.Execute(new StorageCleanInput(
            scan.ScanId, scan.Generation, IncludeSafeResiduals: true, IncludeArtifacts: true, IncludePractice: true));
        Assert.True(cleaned.FreedBytes > 50_000);
        Assert.Equal(3, cleaned.RemovedCount);
        Assert.Equal(0, cleaned.FailedCount);
        Assert.False(File.Exists(crashTmp));
        Assert.False(Directory.Exists(pracDir));
        // Zero-new-block marker: .meta renamed to .cleaned (0 bytes) and .blob deleted.
        var cleanedMarker = Path.Combine(store, "artifacts", artifactId + ".cleaned");
        Assert.True(File.Exists(cleanedMarker));
        Assert.Equal(0, new FileInfo(cleanedMarker).Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(store, "artifacts"), "*.blob"));
        // Pause latch MUST remain active until explicit R-28 RecheckAsync!
        Assert.True(health.Snapshot.AdmissionPaused);
        // Zero disk writes to shell-preferences during pause.
        Assert.False(File.Exists(Path.Combine(home, "shell-preferences-v1.json")));

        // #152 integration: session history stays intact and querying output/artifact returns CLEANED (not HISTORY_BROKEN).
        var afterSnap = Call(desk, "snapshot", new { session = sid });
        Assert.False(afterSnap.GetProperty("readOnly").GetBoolean());
        var outResp = Call(desk, "output", new { session = sid, step = stepKey });
        Assert.Equal("CLEANED", outResp.GetProperty("status").GetString());

        // Now user clicks Recheck (R-28) -> pause lifts cleanly!
        var resumed = await health.RecheckAsync();
        Assert.False(resumed.AdmissionPaused);
    }

    [Fact]
    public async Task LiveReferenceToctouAndSharedForkAttachmentProtection()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        await using var health = new StorageHealth(home, new FakeVolume());
        var settings = new ShellSettings(home);
        var model = new FakeModel(_ => new Completion("收到附件。", [], new(5, 5)));
        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        { Storage = new HostGate(health) };
        await using var desk = new AgentDesk(binding, [new PracticeModel(), model]);

        // Helper to attach a plain text file to a session draft.
        string AttachText(string sid, string name, string body)
        {
            var attId = Guid.NewGuid().ToString("N");
            var raw = System.Text.Encoding.UTF8.GetBytes(body);
            var s = Call(desk, "snapshot", new { session = sid });
            Call(desk, "attach", new
            {
                session = sid, id = attId, version = s.GetProperty("draftVersion").GetInt64(),
                name, type = "text/plain", size = raw.Length, offset = 0, data = Convert.ToBase64String(raw)
            });
            return attId;
        }

        // Session A: has an unsent draft attachment (must be protected!)
        var sidA = Guid.NewGuid().ToString("N");
        Call(desk, "create", new { session = sidA });
        var draftAttId = AttachText(sidA, "draft.txt", "DRAFT_PROTECTED_BYTES");

        // Session B: sends two attachments, then gets forked to unarchived Session C (sharing sharedAttId), then Session B is archived!
        var sidB = Guid.NewGuid().ToString("N");
        Call(desk, "create", new { session = sidB });
        var sB = Call(desk, "snapshot", new { session = sidB });
        Call(desk, "route", new { session = sidB, expected = sB.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        var sharedAttId = AttachText(sidB, "shared.txt", new string('S', 3000));
        sB = Call(desk, "snapshot", new { session = sidB });
        Call(desk, "draft", new { session = sidB, version = sB.GetProperty("draftVersion").GetInt64(), text = "第一条带共享附件" });
        sB = Call(desk, "snapshot", new { session = sidB });
        Call(desk, "submit", new
        {
            session = sidB, request = Guid.NewGuid().ToString("N"),
            expected = sB.GetProperty("seq").GetInt64(), draftVersion = sB.GetProperty("draftVersion").GetInt64(),
            revision = sB.GetProperty("revision").GetString(), model = "helper", text = "第一条带共享附件",
            write = false, attachments = new[] { sharedAttId }
        });
        var doneB1 = await WaitIdle(desk, sidB);
        var forkAt = doneB1.GetProperty("seq").GetInt64();

        // Fork unarchived Session C at forkAt -> shares sharedAttId!
        var sidC = Guid.NewGuid().ToString("N");
        Call(desk, "fork", new { session = sidB, expected = forkAt, child = sidC, through = forkAt });

        // Send a second attachment ONLY in Session B, then archive Session B.
        var archOnlyAttId = AttachText(sidB, "archived-only.txt", new string('A', 4000));
        sB = Call(desk, "snapshot", new { session = sidB });
        Call(desk, "draft", new { session = sidB, version = sB.GetProperty("draftVersion").GetInt64(), text = "第二条仅归档附件" });
        sB = Call(desk, "snapshot", new { session = sidB });
        Call(desk, "submit", new
        {
            session = sidB, request = Guid.NewGuid().ToString("N"),
            expected = sB.GetProperty("seq").GetInt64(), draftVersion = sB.GetProperty("draftVersion").GetInt64(),
            revision = sB.GetProperty("revision").GetString(), model = "helper", text = "第二条仅归档附件",
            write = false, attachments = new[] { archOnlyAttId }
        });
        var doneB2 = await WaitIdle(desk, sidB);
        Call(desk, "organize", new { session = sidB, expected = doneB2.GetProperty("seq").GetInt64(), action = "archive" });

        // Seed an old unreferenced orphan attachment (>72h) and test TOCTOU protection on another one.
        var attDir = Path.Combine(store, "attachments");
        var orphanAtt = Path.Combine(attDir, Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllText(orphanAtt, "ORPHAN_OLD");
        File.SetLastWriteTimeUtc(orphanAtt, DateTime.UtcNow.AddDays(-5));

        var toctouId = Guid.NewGuid().ToString("N");
        var toctouFile = Path.Combine(attDir, toctouId + ".bin");
        File.WriteAllText(toctouFile, "TOCTOU_RACE_FILE");
        File.SetLastWriteTimeUtc(toctouFile, DateTime.UtcNow.AddDays(-5));

        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => desk, () => ["signed@owner"], enableAutoTimer: false);

        var scan = cleaner.Scan();
        // Draft attachment & fork-shared attachment are NEVER in candidates!
        Assert.Equal(2, scan.SafeResiduals.Count); // orphanAtt + toctouFile
        Assert.Single(scan.ArchivedAttachments);
        Assert.Equal(archOnlyAttId, scan.ArchivedAttachments[0].Id);
        Assert.Equal(1, scan.ProtectedForkAttachmentCount);
        Assert.True(scan.ProtectedCount >= 2);

        // TOCTOU race: touch toctouFile right before Execute so it falls inside the 72h grace period!
        File.SetLastWriteTimeUtc(toctouFile, DateTime.UtcNow);

        // Layer 3 without confirmDestructive -> BAD_INPUT.
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() => cleaner.Execute(new StorageCleanInput(
            scan.ScanId, scan.Generation, IncludeSafeResiduals: true,
            ArchivedAttachmentIds: [archOnlyAttId], ConfirmDestructive: false))).Code);

        // Layer 3 with confirmDestructive=true -> erases archOnlyAttId, deletes orphanAtt, safely SKIPS toctouFile!
        var res = cleaner.Execute(new StorageCleanInput(
            scan.ScanId, scan.Generation, IncludeSafeResiduals: true,
            ArchivedAttachmentIds: [archOnlyAttId], ConfirmDestructive: true));
        Assert.Equal(2, res.RemovedCount); // orphanAtt + archOnlyAttId
        Assert.Equal(1, res.SkippedCount); // toctouFile skipped by re-check!
        Assert.False(File.Exists(orphanAtt));
        Assert.True(File.Exists(toctouFile));
        Assert.True(File.Exists(Path.Combine(attDir, draftAttId + ".bin")));
        Assert.True(new FileInfo(Path.Combine(attDir, sharedAttId + ".bin")).Length > 0);
        Assert.Equal(0, new FileInfo(Path.Combine(attDir, archOnlyAttId + ".bin")).Length);
        // Session B journal recorded the D-39 erasure note.
        var snapB = Call(desk, "snapshot", new { session = sidB });
        Assert.Contains("erased", snapB.GetProperty("history").GetRawText());
    }

    [Fact]
    public async Task AutoCleanupDefaultOffEnforces30dAndSoftCapAndAuditNeverDeletes()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        var artDir = Directory.CreateDirectory(Path.Combine(store, "artifacts")).FullName;
        var attDir = Directory.CreateDirectory(Path.Combine(store, "attachments")).FullName;
        var volume = new FakeVolume();
        await using var health = new StorageHealth(home, volume);
        var settings = new ShellSettings(home);

        // Seed two artifacts for an idle session: one 40d old (expired > 30d), one 2d old (8 KB) + one 1d old (8 KB) > 10 KB soft cap!
        var sessId = Guid.NewGuid().ToString("N");
        void SeedArtifact(string id, byte fill, int bytes, int ageDays)
        {
            var data = new byte[bytes];
            Array.Fill(data, fill);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
            var blob = Path.Combine(artDir, digest + ".blob");
            File.WriteAllBytes(blob, data);
            var meta = Path.Combine(artDir, id + ".meta");
            File.WriteAllText(meta, JsonSerializer.Serialize(new
            {
                schemaVersion = 1, owner = "signed@owner", artifactId = id, sessionId = sessId,
                digest, mediaType = "text/plain", bytes, lines = 10, sourceId = "cmd:1", sourceName = "echo",
                sourceDigest = digest, permissionRevision = "rev1", kind = "command_output", cleaned = false
            }));
            var stamp = DateTime.UtcNow.AddDays(-ageDays);
            File.SetLastWriteTimeUtc(blob, stamp);
            File.SetLastWriteTimeUtc(meta, stamp);
        }

        // Create a minimal valid journal file so sessId is recognized as an existing idle session.
        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1"], "doc-v1", (r, _) => { r(); return Task.CompletedTask; });
        await using (var desk = new AgentDesk(binding, [new PracticeModel()]))
            Call(desk, "create", new { session = sessId });

        var oldArt = Guid.NewGuid().ToString("N");
        var midArt = Guid.NewGuid().ToString("N");
        var newArt = Guid.NewGuid().ToString("N");
        SeedArtifact(oldArt, (byte)'O', 4000, 40);
        SeedArtifact(midArt, (byte)'M', 8000, 2);
        SeedArtifact(newArt, (byte)'N', 8000, 1);

        // Orphan blob + crash temp for Audit test.
        var orphanBlob = Path.Combine(artDir, new string('b', 64) + ".blob");
        File.WriteAllBytes(orphanBlob, new byte[512]);
        File.SetLastWriteTimeUtc(orphanBlob, DateTime.UtcNow.AddDays(-2));
        var orphanAtt = Path.Combine(attDir, Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(orphanAtt, new byte[256]);
        var tmpFile = Path.Combine(store, ".longe-old.tmp");
        File.WriteAllText(tmpFile, "TMP");
        File.SetLastWriteTimeUtc(tmpFile, DateTime.UtcNow.AddDays(-2));

        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => null, () => ["signed@owner"], softCapBytes: 10_000, enableAutoTimer: false);

        // 1. Overview detects softCap exceeded & AutoCleanup default OFF.
        var ov = cleaner.GetOverview();
        Assert.True(ov.ArtifactsOverSoftCap);
        Assert.False(ov.AutoCleanupEnabled);
        Assert.Null(cleaner.TryRunAutoCleanup());

        // 2. Audit reports exact counts and deletes ZERO files.
        var audit = cleaner.Audit();
        Assert.False(audit.Healthy);
        Assert.Equal(1, audit.OrphanArtifactBlobs);
        Assert.Equal(1, audit.OrphanAttachments);
        Assert.Equal(1, audit.TempResiduals);
        Assert.True(File.Exists(orphanBlob));
        Assert.True(File.Exists(orphanAtt));
        Assert.True(File.Exists(tmpFile));

        // 3. Auto-cleanup preview hits oldArt (>30d) + midArt (oldest over 10 KB cap) + orphanBlob + tmpFile, keeping newArt!
        var preview = cleaner.Scan(new StorageScanInput(AutoPreview: true));
        Assert.Equal(2, preview.Artifacts.Count); // oldArt + midArt
        Assert.Empty(preview.ArchivedAttachments);

        // Enable AutoCleanupArtifacts=true.
        settings.Apply(new ShellPreferencesPatch(0, AutoCleanupArtifacts: true));

        // Severe status pauses automatic work (R-27).
        volume.Space = (100_000_000, TB); // < 2 GB severe line, > 64 MB pause line
        health.Probe();
        Assert.Equal(StorageStatus.Severe, health.Snapshot.Status);
        Assert.Null(cleaner.TryRunAutoCleanup());

        // Restore normal space -> auto-cleanup runs and cleans oldArt, midArt, orphanBlob, tmpFile; keeps newArt & session events!
        volume.Space = (TB / 2, TB);
        health.Probe();
        var autoRes = cleaner.TryRunAutoCleanup();
        Assert.NotNull(autoRes);
        Assert.True(autoRes!.FreedBytes > 12_000);
        Assert.True(File.Exists(Path.Combine(artDir, oldArt + ".cleaned")));
        Assert.True(File.Exists(Path.Combine(artDir, midArt + ".cleaned")));
        Assert.True(File.Exists(Path.Combine(artDir, newArt + ".meta"))); // newest artifact kept under 10 KB cap!
        Assert.False(File.Exists(orphanBlob));
        Assert.False(File.Exists(tmpFile));
        Assert.True(File.Exists(orphanAtt)); // recent (<72h) attachment untouched!
        Assert.True(File.Exists(Path.Combine(store, sessId + ".events"))); // Layer 4 red line untouched!
    }

    [Fact]
    public async Task DamagedSessionAndLiveSessionPracticeAreNeverTreatedAsSpare()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        var attDir = Directory.CreateDirectory(Path.Combine(store, "attachments")).FullName;
        await using var health = new StorageHealth(home, new FakeVolume());
        var settings = new ShellSettings(home);
        var sessId = Guid.NewGuid().ToString("N");
        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1"], "doc-v1", (r, _) => { r(); return Task.CompletedTask; });
        await using (var desk = new AgentDesk(binding, [new PracticeModel()]))
            Call(desk, "create", new { session = sessId });

        // The practice folder of a session that still exists is its granted project, edits included.
        var livePractice = Directory.CreateDirectory(Path.Combine(store, "practice", sessId)).FullName;
        File.WriteAllText(Path.Combine(livePractice, "docs.md"), "用户改过的练习");
        var orphanPractice = Directory.CreateDirectory(Path.Combine(store, "practice", Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(orphanPractice, "docs.md"), "没人用的练习");
        var oldAtt = Path.Combine(attDir, Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(oldAtt, new byte[300]);
        File.SetLastWriteTimeUtc(oldAtt, DateTime.UtcNow.AddDays(-4));

        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => null, () => ["signed@owner"], enableAutoTimer: false);

        // A session whose journal cannot be read may refer to any attachment and any practice folder.
        var damaged = Path.Combine(store, Guid.NewGuid().ToString("N") + ".events");
        File.WriteAllText(damaged, "not a journal\n");
        var blocked = cleaner.Scan();
        Assert.Equal(0, blocked.SafeResiduals.Count);
        Assert.Equal(0, blocked.Practice.Count);
        File.Delete(damaged);

        var scan = cleaner.Scan();
        Assert.Equal(1, scan.SafeResiduals.Count);
        Assert.Equal(1, scan.Practice.Count);

        // The journal turns unreadable between the scan and the clean: the re-check still protects.
        File.WriteAllText(damaged, "not a journal\n");
        var raced = cleaner.Execute(new StorageCleanInput(scan.ScanId, scan.Generation,
            IncludeSafeResiduals: true, IncludePractice: true));
        Assert.Equal(0, raced.RemovedCount);
        Assert.Equal(2, raced.SkippedCount);
        Assert.True(File.Exists(oldAtt));
        Assert.True(Directory.Exists(orphanPractice));
        // A scan is spent by its first clean.
        Assert.Equal("STALE", Assert.Throws<HostError>(() => cleaner.Execute(new StorageCleanInput(
            scan.ScanId, scan.Generation, IncludeSafeResiduals: true))).Code);
        File.Delete(damaged);

        // The cleanup record does not move the preferences revision an open settings tab holds.
        var prefs = settings.Apply(new ShellPreferencesPatch(0, ShowSolarTermName: false));
        var again = cleaner.Scan();
        var done = cleaner.Execute(new StorageCleanInput(again.ScanId, again.Generation,
            IncludeSafeResiduals: true, IncludePractice: true));
        Assert.Equal(2, done.RemovedCount);
        Assert.False(File.Exists(oldAtt));
        Assert.False(Directory.Exists(orphanPractice));
        Assert.True(Directory.Exists(livePractice));
        var after = settings.Read();
        Assert.Equal(prefs.Revision, after.Revision);
        Assert.NotNull(after.LastCleanupAt);
        Assert.True(settings.Apply(new ShellPreferencesPatch(prefs.Revision, ShowSolarTermName: true)).ShowSolarTermName);
    }

    public ValueTask DisposeAsync()
    {
        try { if (Directory.Exists(home)) Directory.Delete(home, true); } catch { }
        return ValueTask.CompletedTask;
    }
}
