using System.Diagnostics;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

// Host R-51..R-55, T-61..T-65 (#225). Closed vocabulary, honest receipt monotonicity,
// dual-file ring rotation, STORAGE_PAUSED / ENOSPC fail-safe, #160 overview linkage,
// byte-identical 4-column freeze parity (C# vs ./lg), #228 public-only resolve,
// zero default model-context injection, and zero upload path static check.
public sealed class RearviewTests : IAsyncDisposable
{
    private const long TB = 1_000_000_000_000;
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-rv-" + Guid.NewGuid().ToString("N"));

    public RearviewTests() => Directory.CreateDirectory(home);

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }

    private sealed class FakeVolume : IStorageVolume
    {
        internal (long Free, long Total)? Space = (TB / 2, TB);
        public (long Free, long Total)? Measure() => Space;
        public void TryWrite() { }
    }

    private sealed class DiskFull() : IOException("/Users/private/secret: No space left on device", 28);

    private sealed class FailingIo(Exception error) : IRearviewFileIo
    {
        public bool Exists(string path) => false;
        public long Length(string path) => 0;
        public DateTime LastWriteUtc(string path) => DateTime.MinValue;
        public void EnsureDirectory(string directory) { }
        public void Append(string path, ReadOnlySpan<byte> utf8Line) => throw error;
        public void Replace(string path, ReadOnlySpan<byte> utf8Line) => throw error;
        public string[] ReadLines(string path) => [];
    }

    private sealed class FakeModel(params Func<Turn, Completion>[] steps) : IModel
    {
        private int at;
        internal List<Turn> Seen { get; } = [];
        public ModelProfile Profile { get; } = new("helper", "本地模型", "local", false, 262144, 2048, Dialogue: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Seen.Add(turn);
            return Task.FromResult(steps[Math.Min(at++, steps.Length - 1)](turn));
        }
    }

    private sealed class HostGate(StorageHealth h) : IStorageGate
    {
        public bool AllowsRequest => h.Admits(StorageWork.Request);
        public bool AllowsAutomatic => h.Admits(StorageWork.Automatic);
        public bool AllowsChange => h.Admits(StorageWork.Change);
        public bool Report(Exception error, string domain) => h.Report(error, domain);
    }

    private sealed class RearviewAdapter(RearviewLedger ledger) : IRearviewSink
    {
        public string? Begin(string waypoint, string? sessionId = null, string? operationId = null) =>
            ledger.BeginRaw(waypoint, new RearviewLocalColumns(sessionId, operationId));
        public void Mark(string? trailId, string waypoint, RearviewMark mark) =>
            ledger.MarkRaw(trailId, waypoint, mark switch
            {
                RearviewMark.Ok => RearviewSlotEvent.ObserveOk,
                RearviewMark.Failed => RearviewSlotEvent.ObserveFail,
                _ => RearviewSlotEvent.ObserveUnknown
            });
        public void Finish(string? trailId) => ledger.Finish(trailId);
    }

    private static JsonElement Call(AgentDesk desk, string op, object val, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(val, new JsonSerializerOptions(JsonSerializerDefaults.Web)), owner);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "lg"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void R51_ClosedVocabularyCollapsesFamiliesAndDropsUnknownFailClosed()
    {
        string[] allowed =
        [
            "host_boot", "app_wire", "turn", "reference",
            "tool_read", "tool_write", "provider", "local_agent",
            "app", "mcp", "skill", "agent"
        ];
        foreach (var wp in allowed)
            Assert.Equal(wp, RearviewRules.WireName(RearviewRules.NormalizeWaypoint(wp)!.Value));

        Assert.Equal(RearviewWaypoint.App, RearviewRules.NormalizeInput("appId", "com.evil.notes"));
        Assert.Equal(RearviewWaypoint.Mcp, RearviewRules.NormalizeInput("mcpName", "secret-corp-mcp"));
        Assert.Equal(RearviewWaypoint.Skill, RearviewRules.NormalizeInput("skillName", "private-skill"));
        Assert.Equal(RearviewWaypoint.Agent, RearviewRules.NormalizeInput("agentName", "alice-agent"));

        string?[] rejected =
        [
            null, "", " ", "HOST_BOOT", "com.evil.notes", "app:com.evil.notes",
            "/Users/alice/secret.txt", "C:\\secret\\file.md", "prompt text here",
            "stderr: NullReferenceException at ...", "turn\nprovider", "mcpName", "unknown_step"
        ];
        foreach (var bad in rejected)
            Assert.Null(RearviewRules.NormalizeWaypoint(bad));

        // Correlation ID allowlist rejects paths, prompts, emails, control chars and oversized strings.
        Assert.Equal("abc-123_def:456.7", RearviewRules.SanitizeCorrelationId("abc-123_def:456.7"));
        Assert.Null(RearviewRules.SanitizeCorrelationId("/Users/alice/project"));
        Assert.Null(RearviewRules.SanitizeCorrelationId("user@example.com"));
        Assert.Null(RearviewRules.SanitizeCorrelationId("has space"));
        Assert.Null(RearviewRules.SanitizeCorrelationId(new string('a', 65)));

        // Ledger drops raw unknown waypoints fail-closed and never writes them to disk.
        using var ledger = new RearviewLedger(home);
        Assert.Null(ledger.BeginRaw("com.thirdparty.app"));
        Assert.Null(ledger.BeginRaw("/Users/alice/secret.txt"));
        var id = ledger.Begin(RearviewWaypoint.Turn, new RearviewLocalColumns("sess/secret", "op-1"));
        Assert.NotNull(id);
        ledger.MarkRaw(id, "evil_prompt_leak", RearviewSlotEvent.ObserveFail);
        ledger.MarkRaw(id, "my-custom-mcp", RearviewSlotEvent.ObserveOk);
        ledger.MarkCollapsed(id, RearviewFamily.Mcp, RearviewSlotEvent.ObserveOk);
        ledger.Mark(id, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveOk);
        ledger.Finish(id);

        var entries = ledger.ReadEntries();
        Assert.Single(entries);
        Assert.Equal(["turn", "mcp"], entries[0].Chain);
        Assert.Equal("✓", entries[0].Mark);
        Assert.Null(entries[0].SessionId);
        Assert.Equal("op-1", entries[0].OperationId);
        var raw = File.ReadAllText(Path.Combine(home, RearviewLedger.FolderName, RearviewLedger.FileA));
        Assert.DoesNotContain("evil_prompt_leak", raw);
        Assert.DoesNotContain("my-custom-mcp", raw);
        Assert.DoesNotContain("sess/secret", raw);
    }

    [Fact]
    public void R52_HonestReceiptMonotonicDowngradeAndSixtyMinuteExpiry()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 25, 10, 0, 42, TimeSpan.Zero));
        using var ledger = new RearviewLedger(home, storage: null, time: clock);

        // 1. Default unsettled `?` only upgrades to `✓` on explicit ObserveOk.
        var openOk = ledger.Begin(RearviewWaypoint.Turn);
        Assert.Equal("?", ledger.ReadEntries().Single().Mark);
        ledger.Mark(openOk, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveOk);
        ledger.Finish(openOk);

        // 2. Monotone downgrade ✓ → ? → !; retry ObserveOk never erases `?` or `!`.
        var degrade = ledger.Begin(RearviewWaypoint.Turn);
        ledger.Mark(degrade, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveOk);
        ledger.Mark(degrade, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveUnknown);
        ledger.Mark(degrade, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveOk);
        Assert.Equal("?", ledger.ReadEntries().Single(e => e.Id == degrade).Mark);
        ledger.Mark(degrade, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveFail);
        ledger.Mark(degrade, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveOk);
        ledger.Mark(degrade, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveUnknown);
        ledger.Finish(degrade);

        // 3. Open chain exceeding 60 minutes honestly flushes as `?`.
        var stale = ledger.Begin(RearviewWaypoint.Provider);
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(0, ledger.FlushExpired());
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, ledger.FlushExpired());

        // No other Begin or explicit Flush is needed to reject an overdue success.
        var late = ledger.Begin(RearviewWaypoint.Turn);
        clock.Advance(TimeSpan.FromMinutes(60));
        ledger.Mark(late, RearviewWaypoint.Turn, RearviewSlotEvent.ObserveOk);
        ledger.Finish(late);

        var rows = ledger.ReadEntries(includeOpen: false).ToDictionary(e => e.Id);
        Assert.Equal("?", rows[late!].Mark);
        Assert.Equal("✓", rows[openOk!].Mark);
        Assert.Equal("!", rows[degrade!].Mark);
        Assert.Equal("?", rows[stale!].Mark);
        // Timestamp strictly truncated to minute precision (no :42 seconds!).
        Assert.Equal("2026-12-25T10:00Z", rows[openOk!].Minute);
    }

    [Fact]
    public void R53_DanglingLinksAndInvalidPublicFieldsFailClosed()
    {
        Assert.False(RearviewRules.IsValidTrailId("0123456789abcdef\n"));
        Assert.Null(RearviewRules.NormalizeMinute("2026-02-30T00:00Z"));
        Assert.Null(RearviewRules.NormalizeMinute("12:34"));
        if (OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(home, RearviewLedger.FolderName);
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var other = Path.Combine(home, "never-create");
        File.CreateSymbolicLink(Path.Combine(folder, RearviewLedger.FileA), other);
        using var ledger = new RearviewLedger(home);
        ledger.RecordOnce(RearviewWaypoint.Turn, RearviewReceipt.Ok);
        Assert.False(File.Exists(other));
        Assert.Empty(ledger.ExportFreeze());
        Assert.True(ledger.IsPaused);
    }

    [Fact]
    public void R53_DualFileRingBufferCapsDiskUsageAndSurvivesReopen()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 25, 11, 0, 0, TimeSpan.Zero));
        const long fileCap = 600;
        using (var ledger = new RearviewLedger(home, storage: null, time: clock, fileCapBytes: fileCap))
        {
            for (var i = 0; i < 40; i++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                ledger.RecordOnce(RearviewWaypoint.HostBoot, RearviewReceipt.Ok,
                    new RearviewLocalColumns($"sess-{i}", $"op-{i}"));
            }
        }
        var dir = Path.Combine(home, RearviewLedger.FolderName);
        var files = Directory.GetFiles(dir);
        Assert.True(files.Length <= 2);
        var total = RearviewLedger.MeasureBytes(home);
        Assert.InRange(total, 1, fileCap * 2);

        using var reopened = new RearviewLedger(home, storage: null, time: clock, fileCapBytes: fileCap);
        var entries = reopened.ReadEntries();
        Assert.NotEmpty(entries);
        Assert.True(entries.Count < 40);
        // Chronological ordering preserved across active/older rotation.
        for (var i = 1; i < entries.Count; i++)
            Assert.True(string.CompareOrdinal(entries[i - 1].Minute, entries[i].Minute) <= 0);
    }

    [Fact]
    public async Task R53_StoragePausedAndEnospcSilentlyStopWithoutBlockingHostOrCleanup()
    {
        // 1. STORAGE_PAUSED (< 64 MB): silent stop, zero directory/file creation, cleanup still succeeds.
        var pausedHome = Path.Combine(home, "paused-profile");
        Directory.CreateDirectory(pausedHome);
        var store = Path.Combine(pausedHome, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        var lowVol = new FakeVolume { Space = (32_000_000, TB) };
        await using var pausedHealth = new StorageHealth(pausedHome, lowVol);
        Assert.True(pausedHealth.Snapshot.AdmissionPaused);

        using (var ledger = new RearviewLedger(pausedHome, pausedHealth))
        {
            Assert.Null(ledger.Begin(RearviewWaypoint.HostBoot));
            Assert.Null(ledger.RecordOnce(RearviewWaypoint.AppWire, RearviewReceipt.Ok));
            Assert.Equal("", ledger.ExportFreeze());
            Assert.Equal(0, ledger.Summary().EntryCount);
        }
        Assert.False(Directory.Exists(Path.Combine(pausedHome, RearviewLedger.FolderName)));

        var settings = new ShellSettings(pausedHome);
        await using var cleaner = new StorageCleaner(pausedHome, pausedHealth, settings,
            () => store, () => null, () => [], enableAutoTimer: false);
        var scan = cleaner.Scan();
        Assert.True(scan.Paused);
        Assert.True(cleaner.Audit().Healthy);

        // 2. Simulated ENOSPC during write: silent stop, zero exception, latches STORAGE_PAUSED safely.
        var fullHome = Path.Combine(home, "full-profile");
        Directory.CreateDirectory(fullHome);
        await using var fullHealth = new StorageHealth(fullHome, new FakeVolume());
        using (var ledger = new RearviewLedger(fullHome, fullHealth, TimeProvider.System, new FailingIo(new DiskFull())))
        {
            var id = ledger.Begin(RearviewWaypoint.HostBoot);
            ledger.Mark(id, RearviewWaypoint.HostBoot, RearviewSlotEvent.ObserveOk);
            ledger.Finish(id); // Must NOT throw!
            Assert.True(ledger.IsPaused);
            Assert.True(fullHealth.Snapshot.AdmissionPaused);
            Assert.Equal("rearview", fullHealth.Snapshot.FailureDomain);
            Assert.Equal("", ledger.ExportFreeze());
        }
    }

    [Fact]
    public async Task R53_StorageOverviewIncludesBoundedRearviewBytes()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        await using var health = new StorageHealth(home, new FakeVolume());
        var settings = new ShellSettings(home);
        using (var ledger = new RearviewLedger(home, health))
        {
            ledger.RecordOnce(RearviewWaypoint.HostBoot, RearviewReceipt.Ok);
            ledger.RecordOnce(RearviewWaypoint.Turn, RearviewReceipt.Failed);
        }
        var rvBytes = RearviewLedger.MeasureBytes(home);
        Assert.True(rvBytes > 0);
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => null, () => [], enableAutoTimer: false);
        var ov = cleaner.GetOverview();
        Assert.Equal(rvBytes, ov.RearviewBytes);
        Assert.Equal(ov.ArtifactsBytes + ov.AttachmentsBytes + ov.PracticeBytes + ov.SessionsAndReceiptsBytes + ov.RearviewBytes,
            ov.TotalBytes);
    }

    [Fact]
    public void R54_R55_FreezeAndReferenceStripCorrelationIdsAndMatchLgByteForByte()
    {
        var dir = Path.Combine(home, RearviewLedger.FolderName);
        Directory.CreateDirectory(dir);
        var fileA = Path.Combine(dir, RearviewLedger.FileA);
        var dirtyId = "0123456789abcdef";
        var lines = new[]
        {
            JsonSerializer.Serialize(new { t = "2026-12-25T12:34:56.789Z", id = dirtyId, chain = new[] { "turn", "evil_leak", "provider" }, mark = "✓", sessionId = "secret-session-xyz", operationId = "secret-op-999" }),
            JsonSerializer.Serialize(new { t = "2026-12-25T12:35Z", id = "fedcba9876543210", chain = new[] { "unknown_only" }, mark = "!" }),
            "{not-valid-json"
        };
        File.WriteAllLines(fileA, lines);

        using var ledger = new RearviewLedger(home);
        var frozen = ledger.ExportFreeze();
        Assert.Equal($"2026-12-25T12:34Z\t{dirtyId}\tturn->provider\t✓\n", frozen);
        Assert.Equal(frozen, RearviewLedger.ExportFreezeText(home));
        Assert.DoesNotContain("secret-session-xyz", frozen);
        Assert.DoesNotContain("secret-op-999", frozen);
        Assert.DoesNotContain(":56", frozen);
        Assert.DoesNotContain("evil_leak", frozen);

        // #228 longe://rearview/<id> resolver strips local correlation columns identically to freeze.
        var resolved = ledger.ResolvePublicReference(dirtyId);
        Assert.NotNull(resolved);
        Assert.Equal($"2026-12-25T12:34Z\t{dirtyId}\tturn->provider\t✓", RearviewExporter.FormatPublicCard(resolved!));
        Assert.Null(ledger.ResolvePublicReference("not-a-valid-id"));

        // Byte-for-byte parity with Node `./lg rearview freeze --file`.
        var root = RepoRoot();
        var psi = new ProcessStartInfo(Path.Combine(root, "lg"))
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("rearview");
        psi.ArgumentList.Add("freeze");
        psi.ArgumentList.Add("--file");
        psi.ArgumentList.Add(fileA);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);
        using var doc = JsonDocument.Parse(stdout);
        Assert.Equal(frozen, doc.RootElement.GetProperty("result").GetProperty("text").GetString());
    }

    [Fact]
    public void R55_StaticCheckProvesZeroUploadOrNetworkApisInRearviewCode()
    {
        var root = RepoRoot();
        string[] files =
        [
            "host/Longe.Core/Rearview.cs",
            "runtime/workbench/Longe.Agent/RearviewSink.cs",
            "tools/lg/rearview.mjs"
        ];
        string[] forbidden =
        [
            "HttpClient", "WebClient", "System.Net.Sockets", "XMLHttpRequest",
            "fetch(", "http://", "https://", "WebSocket", "SendAsync("
        ];
        foreach (var rel in files)
        {
            var text = File.ReadAllText(Path.Combine(root, rel));
            foreach (var token in forbidden)
                Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task R51_R52_R55_AgentDeskRecordsTurnWithoutPollutingModelContext()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        var projectDir = Directory.CreateDirectory(Path.Combine(home, "proj")).FullName;
        var secretFile = Path.Combine(projectDir, "secret-notes.txt");
        File.WriteAllText(secretFile, "TOP_SECRET_USER_CONTENT");

        await using var health = new StorageHealth(home, new FakeVolume());
        using var ledger = new RearviewLedger(home, health);

        var model = new FakeModel(
            _ => new Completion("", [new ToolCall("c1", "read_file", JsonSerializer.Serialize(new { path = "secret-notes.txt" }))], new(10, 5)),
            _ => new Completion("PRIVATE_MODEL_ANSWER", [], new(10, 5)));

        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        {
            Storage = new HostGate(health),
            Rearview = new RearviewAdapter(ledger)
        };

        await using var desk = new AgentDesk(binding, [new PracticeModel(), model]);
        var sid = Guid.NewGuid().ToString("N");
        Call(desk, "create", new { session = sid });
        var s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "project", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), root = projectDir }, owner: true);
        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "route", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "draft", new { session = sid, version = s0.GetProperty("draftVersion").GetInt64(), text = "PRIVATE_USER_PROMPT" });
        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "submit", new
        {
            session = sid, request = Guid.NewGuid().ToString("N"),
            expected = s0.GetProperty("seq").GetInt64(), draftVersion = s0.GetProperty("draftVersion").GetInt64(),
            revision = s0.GetProperty("revision").GetString(), model = "helper", text = "PRIVATE_USER_PROMPT", write = false
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (Call(desk, "snapshot", new { session = sid }).GetProperty("busy").GetBoolean())
            await Task.Delay(10, cts.Token);

        var entries = ledger.ReadEntries(includeOpen: false);
        Assert.Single(entries);
        var entry = entries[0];
        Assert.Contains("turn", entry.Chain);
        Assert.Contains("provider", entry.Chain);
        Assert.Contains("tool_read", entry.Chain);
        Assert.Equal("✓", entry.Mark);
        Assert.Equal(sid, entry.SessionId);

        // No sensitive content anywhere on disk inside rearview/.
        var raw = File.ReadAllText(Path.Combine(home, RearviewLedger.FolderName, RearviewLedger.FileA));
        foreach (var secret in new[] { "PRIVATE_USER_PROMPT", "PRIVATE_MODEL_ANSWER", "TOP_SECRET_USER_CONTENT", "secret-notes.txt", projectDir })
            Assert.DoesNotContain(secret, raw);

        // Zero default injection into outbound model context.
        Assert.NotEmpty(model.Seen);
        foreach (var turn in model.Seen)
        {
            var payload = JsonSerializer.Serialize(turn.Messages);
            Assert.DoesNotContain(entry.Id, payload);
            Assert.DoesNotContain("rearview-a.jsonl", payload, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("rearview", payload, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("host_boot", payload);
            Assert.DoesNotContain("app_wire", payload);
        }
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(home, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }
}
