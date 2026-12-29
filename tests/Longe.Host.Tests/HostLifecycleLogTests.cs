// route: GET /api/lifecycle
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// Issue #280. Local-only synchronous host lifecycle log: closed vocabularies, SIGKILL
// previous-exit-missing detection, opaque in-flight task capture with zero recovery coupling,
// 1 MiB half-retention compaction, STORAGE_PAUSED / I/O fault silence, and StorageCleaner coexistence.
public sealed class HostLifecycleLogTests : IDisposable
{
    private const long TB = 1_000_000_000_000;
    private readonly string root = Path.Combine(Path.GetTempPath(), "longe-lifecycle-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> chmodRestore = [];

    public HostLifecycleLogTests()
    {
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        foreach (var path in chmodRestore)
        {
            try
            {
                if (!OperatingSystem.IsWindows() && Directory.Exists(path))
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { }
        }
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch { }
    }

    private string NewProfileDir(string name)
    {
        var dir = Path.Combine(root, name);
        DevelopmentProfile.InitializeHost(dir);
        return dir;
    }

    private sealed class DiskFull() : IOException("/Users/private/secret-disk: No space left on device", 28);

    private sealed class FakeVolume : IStorageVolume
    {
        internal (long Free, long Total)? Space = (TB / 2, TB);
        public (long Free, long Total)? Measure() => Space;
        public void TryWrite() { }
    }

    private sealed class PausedGate : IStorageGate
    {
        public bool AllowsRequest => false;
        public bool AllowsAutomatic => false;
        public bool AllowsChange => false;
        public bool Report(Exception error, string domain) => false;
    }

    private sealed class BlockingModel : IModel
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        public ModelProfile Profile { get; } = new("helper", "本地模型", "local", false, 262144, 2048, Dialogue: true);
        internal Task Entered => entered.Task;
        internal void Release() => release.TrySetResult();

        public async Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return new Completion("已完成。", [], new(10, 5));
        }
    }

    private static JsonElement Call(AgentDesk desk, string op, object val, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(val, new JsonSerializerOptions(JsonSerializerDefaults.Web)), owner);

    [Fact]
    public void ClosedVocabularies_AllReasonsAndNonVocabularyClampingAndPermissions()
    {
        var dir = NewProfileDir("vocab");

        // Launch reasons + unknown clamping
        Assert.Equal("user-open", HostLifecycleLog.ResolveLaunchReason(["--launch-reason=user-open"]));
        Assert.Equal("update-restart", HostLifecycleLog.ResolveLaunchReason(["--launch-reason", "update-restart"]));
        Assert.Equal("crash-restart", HostLifecycleLog.ResolveLaunchReason([], envReason: "crash-restart"));
        Assert.Equal("local-debug", HostLifecycleLog.ResolveLaunchReason([], envReason: null, isDevelopment: true));
        Assert.Equal("unknown", HostLifecycleLog.ResolveLaunchReason([], envReason: null, isDevelopment: false));
        Assert.Equal("unknown", HostLifecycleLog.ResolveLaunchReason(["--launch-reason=/Users/alice/secret"]));
        Assert.Equal("unknown", HostLifecycleLog.ResolveLaunchReason([], envReason: "freeform;injected\nline"));

        Assert.Equal("menu", HostLifecycleLog.ShellQuitReason("quit"));
        Assert.Equal("menu", HostLifecycleLog.ShellQuitReason("force_quit"));
        Assert.Equal("os-shutdown", HostLifecycleLog.ShellQuitReason("system_power_off"));
        Assert.Equal("unknown", HostLifecycleLog.ShellQuitReason("unrecognized"));

        var quitInputs = new (string? Raw, string Expected)[]
        {
            ("menu", "menu"),
            ("last-window-closed", "last-window-closed"),
            ("update", "update"),
            ("signal:TERM", "signal:TERM"),
            ("signal:INT", "signal:INT"),
            ("os-shutdown", "os-shutdown"),
            ("api", "api"),
            ("unknown", "unknown"),
            ("/Users/secret/path", "unknown"),
            ("arbitrary reason\nforged", "unknown"),
            ("", "unknown"),
            (null, "unknown")
        };

        var pid = 1000;
        foreach (var (raw, expected) in quitInputs)
        {
            var log = new HostLifecycleLog(dir, pid: ++pid, version: "0.1.0");
            Assert.True(log.RecordLaunch(raw == "/Users/secret/path" ? raw : "user-open"));
            // First quit reason wins; second call is ignored.
            Assert.True(log.RecordQuitRequested(raw));
            Assert.False(log.RecordQuitRequested("menu"));
            Assert.True(log.RecordExit(0));
            Assert.False(log.RecordExit(1));
        }

        var path = Path.Combine(dir, HostLifecycleLog.FileName);
        Assert.True(File.Exists(path));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        var text = File.ReadAllText(path, Encoding.UTF8);
        Assert.DoesNotContain("/Users/secret/path", text);
        Assert.DoesNotContain("arbitrary reason", text);
        Assert.DoesNotContain("forged", text);

        var snap = HostLifecycleLog.ReadRecentFromPath(path, limit: 200);
        Assert.True(snap.Exists);
        Assert.Equal(quitInputs.Length * 3, snap.Total);
        for (var i = 0; i < quitInputs.Length; i++)
        {
            var launch = snap.Entries[i * 3];
            var quit = snap.Entries[i * 3 + 1];
            var exit = snap.Entries[i * 3 + 2];
            Assert.Equal("launch", launch.Event);
            Assert.Contains(launch.Reason, HostLifecycleLog.LaunchReasons);
            Assert.Equal("quit-requested", quit.Event);
            Assert.Equal(quitInputs[i].Expected, quit.Reason);
            Assert.Equal(0, quit.InFlightCount);
            Assert.Null(quit.InFlightTasks);
            Assert.Equal("exit", exit.Event);
            Assert.Equal(quitInputs[i].Expected, exit.Reason);
            Assert.Equal(0, exit.ExitCode);
            Assert.Equal(0, exit.InFlightCount);
        }
    }

    [Theory]
    [InlineData("partial_torn")]
    [InlineData("version=0.1.0 event=exit reason=signal:TERM")]
    [InlineData("version=0.1.0 event=exit reason=signal:TERM exit_code=0 in_flight_count=0")]
    public void PreviousExitMissing_AfterLaunchOrQuitWithoutExit_AndHandlesTornTail(string fragment)
    {
        var dir = NewProfileDir("missing-exit");
        var path = Path.Combine(dir, HostLifecycleLog.FileName);

        // Session 1: launched and crashed (no exit)
        var first = new HostLifecycleLog(dir, pid: 41001, version: "0.1.0");
        Assert.True(first.RecordLaunch("user-open"));

        // Session 2: sees previous-exit-missing (previous_pid=41001), launches, gets quit-requested, crashes before exit
        var second = new HostLifecycleLog(dir, pid: 41002, version: "0.1.0");
        Assert.True(second.RecordLaunch("crash-restart"));
        Assert.True(second.RecordQuitRequested("signal:TERM"));

        // Simulate a power-cut torn partial line without trailing newline
        File.AppendAllText(path, "timestamp=2026-12-26T10:00:00.000Z pid=41002 " + fragment);
        Assert.Equal("quit-requested", second.ReadRecent().Entries.Last().Event);

        // Session 3: discards the partial line, records previous-exit-missing (previous_pid=41002), then exits cleanly
        var third = new HostLifecycleLog(dir, pid: 41003, version: "0.1.0");
        Assert.True(third.RecordLaunch("crash-restart"));
        Assert.True(third.RecordQuitRequested("menu"));
        Assert.True(third.RecordExit(0));

        // Session 4: previous ended with exit -> NO previous-exit-missing
        var fourth = new HostLifecycleLog(dir, pid: 41004, version: "0.1.0");
        Assert.True(fourth.RecordLaunch("user-open"));

        var snap = HostLifecycleLog.ReadRecentFromPath(path, limit: 50);
        Assert.Equal(
            [
                ("launch", 41001, (int?)null),
                ("previous-exit-missing", 41002, (int?)41001),
                ("launch", 41002, (int?)null),
                ("quit-requested", 41002, (int?)null),
                ("previous-exit-missing", 41003, (int?)41002),
                ("launch", 41003, (int?)null),
                ("quit-requested", 41003, (int?)null),
                ("exit", 41003, (int?)null),
                ("launch", 41004, (int?)null)
            ],
            snap.Entries.Select(e => (e.Event, e.Pid, e.PreviousPid)).ToArray());
    }

    [Fact]
    public async Task InFlightTaskIds_RecordedWithoutPromptContent_AndDeletingLifecycleLogNeverChangesRecovery()
    {
        var dir = NewProfileDir("inflight-recovery");
        var store = Path.Combine(dir, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        const string secretPrompt = "TOP_SECRET_USER_PROMPT_NEVER_LOG_847291";
        var model = new BlockingModel();
        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });

        var lifecycle = new HostLifecycleLog(dir, pid: 52001, version: "0.1.0");
        var sid = Guid.NewGuid().ToString("N");
        string taskId;

        var desk = new AgentDesk(binding, [new PracticeModel(), model]);
        lifecycle.BindInFlightTasks(desk.SnapshotInFlightTaskIds);
        lifecycle.RecordLaunch("local-debug");

        Call(desk, "create", new { session = sid });
        var snap0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "route", new { session = sid, expected = snap0.GetProperty("seq").GetInt64(), model = "helper", references = Array.Empty<long>(), external = false }, owner: true);
        snap0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "draft", new { session = sid, version = snap0.GetProperty("draftVersion").GetInt64(), text = secretPrompt });
        snap0 = Call(desk, "snapshot", new { session = sid });
        var submitted = Call(desk, "submit", new
        {
            session = sid,
            request = Guid.NewGuid().ToString("N"),
            expected = snap0.GetProperty("seq").GetInt64(),
            draftVersion = snap0.GetProperty("draftVersion").GetInt64(),
            revision = snap0.GetProperty("revision").GetString(),
            model = "helper",
            text = secretPrompt,
            write = false
        });
        taskId = submitted.GetProperty("task").GetString()!;
        await model.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        // Capture quit-requested while the task is actively in-flight.
        Assert.True(lifecycle.RecordQuitRequested("menu"));

        // Verify opaque task ID is present, and no user prompt or path leaked.
        var rawLog = File.ReadAllText(lifecycle.FilePath, Encoding.UTF8);
        Assert.Contains($"in_flight_count=1", rawLog);
        Assert.Contains($"in_flight_tasks={taskId}", rawLog);
        Assert.DoesNotContain(secretPrompt, rawLog);
        Assert.DoesNotContain(dir, rawLog);

        // Also verify non-opaque task IDs injected directly are filtered out and never logged.
        var filterLog = new HostLifecycleLog(NewProfileDir("filter"), pid: 52002, version: "0.1.0");
        filterLog.RecordQuitRequested("api", explicitTaskIds: [taskId, "/Users/alice/secret.md", "prompt with spaces", "bad\nid"]);
        var filterRaw = File.ReadAllText(filterLog.FilePath, Encoding.UTF8);
        Assert.Contains($"in_flight_count=1 in_flight_tasks={taskId}", filterRaw);
        Assert.DoesNotContain("/Users/alice", filterRaw);
        Assert.DoesNotContain("prompt", filterRaw);

        // Clone the live interrupted store into two separate profiles before graceful cancel,
        // simulating an unclean process stop with an accepted/dispatched in-flight task on disk.
        var withLogProfile = NewProfileDir("recover-with-log");
        var withoutLogProfile = NewProfileDir("recover-without-log");
        var storeWithLog = Path.Combine(withLogProfile, "workbench-sessions-v1");
        var storeWithoutLog = Path.Combine(withoutLogProfile, "workbench-sessions-v1");
        CopySessionFiles(store, storeWithLog);
        CopySessionFiles(store, storeWithoutLog);
        File.Copy(lifecycle.FilePath, Path.Combine(withLogProfile, HostLifecycleLog.FileName));
        Assert.True(File.Exists(Path.Combine(withLogProfile, HostLifecycleLog.FileName)));
        Assert.False(File.Exists(Path.Combine(withoutLogProfile, HostLifecycleLog.FileName)));

        // Release and dispose original desk cleanly, then record exit with 0 remaining tasks.
        await desk.DisposeAsync();
        Assert.True(lifecycle.RecordExit(0));
        var finalEntries = lifecycle.ReadRecent(10).Entries;
        Assert.Equal(0, finalEntries[^1].InFlightCount);

        // Recover BOTH profiles independently and prove identical Journal/AgentDesk recovery and zero auto-rerun!
        var modelWith = new BlockingModel();
        var modelWithout = new BlockingModel();
        await using var deskWith = new AgentDesk(binding with { Store = storeWithLog }, [new PracticeModel(), modelWith]);
        await using var deskWithout = new AgentDesk(binding with { Store = storeWithoutLog }, [new PracticeModel(), modelWithout]);

        var beforeWith = Call(deskWith, "snapshot", new { session = sid });
        var beforeWithout = Call(deskWithout, "snapshot", new { session = sid });
        Assert.True(beforeWith.GetProperty("orphan").GetBoolean());
        Assert.True(beforeWithout.GetProperty("orphan").GetBoolean());
        Assert.False(beforeWith.GetProperty("busy").GetBoolean());
        Assert.False(beforeWithout.GetProperty("busy").GetBoolean());
        Assert.Equal(beforeWith.GetProperty("seq").GetInt64(), beforeWithout.GetProperty("seq").GetInt64());

        Call(deskWith, "reconcile", new { session = sid, expected = beforeWith.GetProperty("seq").GetInt64() });
        Call(deskWithout, "reconcile", new { session = sid, expected = beforeWithout.GetProperty("seq").GetInt64() });

        var afterWith = Call(deskWith, "snapshot", new { session = sid });
        var afterWithout = Call(deskWithout, "snapshot", new { session = sid });

        Assert.False(afterWith.GetProperty("orphan").GetBoolean());
        Assert.False(afterWithout.GetProperty("orphan").GetBoolean());
        Assert.Equal(afterWith.GetProperty("phase").GetString(), afterWithout.GetProperty("phase").GetString());
        Assert.Equal("interrupted", afterWith.GetProperty("phase").GetString());
        Assert.Equal(afterWith.GetProperty("seq").GetInt64(), afterWithout.GetProperty("seq").GetInt64());
        Assert.Equal(afterWith.GetProperty("busy").GetBoolean(), afterWithout.GetProperty("busy").GetBoolean());
        Assert.False(afterWith.GetProperty("busy").GetBoolean());

        var kindsWith = afterWith.GetProperty("history").EnumerateArray().Select(e => e.GetProperty("item").GetProperty("kind").GetString()).ToArray();
        var kindsWithout = afterWithout.GetProperty("history").EnumerateArray().Select(e => e.GetProperty("item").GetProperty("kind").GetString()).ToArray();
        Assert.Equal(kindsWith, kindsWithout);
        Assert.Contains("interrupt", kindsWith);

        // Zero automatic re-execution on recovery in either case.
        Assert.Equal(0, modelWith.Calls);
        Assert.Equal(0, modelWithout.Calls);

        // Verify BuiltinServices.SnapshotInFlightTaskIds returns empty cleanly when idle or after dispose.
        await using var health = new StorageHealth(dir, new FakeVolume());
        var services = BuiltinServices.ForProduction(dir, health);
        Assert.Empty(services.SnapshotInFlightTaskIds());
    }

    [Fact]
    public void TornTail_PreservesCompleteHistoryBelowCap()
    {
        var dir = NewProfileDir("torn-history");
        var path = Path.Combine(dir, HostLifecycleLog.FileName);
        const string line = "timestamp=2026-12-26T00:00:00.000Z pid=42 version=0.1.0 event=exit reason=normal exit_code=0 in_flight_count=0\n";
        var history = string.Concat(Enumerable.Repeat(line, 7000));
        File.WriteAllText(path, history + "torn");

        var log = new HostLifecycleLog(dir, pid: 43, version: "0.1.0");
        Assert.True(log.RecordLaunch("user-open"));
        Assert.StartsWith(history + "timestamp=", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void VolumeCap_Exceeding1MiB_CompactsToLatestHalfOnLineBoundaries()
    {
        var dir = NewProfileDir("cap-1mib");
        var path = Path.Combine(dir, HostLifecycleLog.FileName);

        // Pre-populate slightly below 1 MiB with valid synthetic entries so the very next append triggers compaction.
        var sb = new StringBuilder(HostLifecycleLog.DefaultMaxBytes);
        var seedIndex = 0;
        while (sb.Length < HostLifecycleLog.DefaultMaxBytes - 40)
        {
            seedIndex++;
            sb.Append("timestamp=2026-12-26T00:00:00.000Z pid=")
              .Append(seedIndex)
              .Append(" version=0.1.0 event=exit reason=normal exit_code=0 in_flight_count=0\n");
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        var sizeBefore = new FileInfo(path).Length;
        Assert.True(sizeBefore > HostLifecycleLog.DefaultMaxBytes - 200);

        var log = new HostLifecycleLog(dir, pid: 999_999, version: "0.1.0");
        Assert.True(log.RecordLaunch("update-restart"));
        Assert.True(log.RecordQuitRequested("update"));
        Assert.True(log.RecordExit(0));

        var info = new FileInfo(path);
        Assert.True(info.Length <= HostLifecycleLog.DefaultMaxBytes);
        Assert.True(info.Length <= (HostLifecycleLog.DefaultMaxBytes / 2) + 512, $"Expected ~512 KiB, got {info.Length}");
        Assert.True(info.Length >= (HostLifecycleLog.DefaultMaxBytes / 2) - 4096, $"Expected ~512 KiB, got {info.Length}");

        // Every single line must be complete and parse cleanly (no mid-line truncation).
        var rawLines = File.ReadAllText(path, Encoding.UTF8).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(rawLines.Length > 100);
        var parsed = new List<HostLifecycleEntry>(rawLines.Length);
        foreach (var raw in rawLines)
        {
            Assert.True(HostLifecycleLog.TryParseLine(raw, out var entry), $"Truncated or malformed line: {raw}");
            parsed.Add(entry);
        }

        // Oldest entries were dropped; newest entries (including our 3 new events) are retained in order.
        Assert.True(parsed[0].Pid > 1);
        Assert.Equal("launch", parsed[^3].Event);
        Assert.Equal(999_999, parsed[^3].Pid);
        Assert.Equal("update-restart", parsed[^3].Reason);
        Assert.Equal("quit-requested", parsed[^2].Event);
        Assert.Equal("update", parsed[^2].Reason);
        Assert.Equal("exit", parsed[^1].Event);
        Assert.Equal(0, parsed[^1].ExitCode);

        // No compaction temp residuals left behind.
        Assert.Empty(Directory.GetFiles(dir, HostLifecycleLog.TempPrefix + "*"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task StoragePaused_ReadOnlyDirectory_AndSymlinkTrap_FailSilentlyWithoutBlocking()
    {
        // Probe 1: STORAGE_PAUSED via StorageHealth synthetic ENOSPC
        var pausedDir = NewProfileDir("storage-paused");
        await using (var health = new StorageHealth(pausedDir, new FakeVolume()))
        {
            Assert.True(health.Report(new DiskFull(), "sessions"));
            Assert.True(health.Snapshot.AdmissionPaused);

            var log = new HostLifecycleLog(pausedDir, storage: health, pid: 61001, version: "0.1.0");
            Assert.False(log.RecordLaunch("local-debug"));
            Assert.False(log.RecordQuitRequested("signal:TERM"));
            Assert.False(log.RecordExit(0));
            Assert.False(File.Exists(log.FilePath));
        }

        // Probe 2: STORAGE_PAUSED via IStorageGate
        var gateDir = NewProfileDir("gate-paused");
        var gateLog = new HostLifecycleLog(gateDir, storageGate: new PausedGate(), pid: 61002, version: "0.1.0");
        Assert.False(gateLog.RecordLaunch("user-open"));
        Assert.False(gateLog.RecordQuitRequested("menu"));
        Assert.False(gateLog.RecordExit(0));
        Assert.False(File.Exists(gateLog.FilePath));

        // Probe 3: Read-only directory on POSIX (synthetic write permission failure)
        if (!OperatingSystem.IsWindows())
        {
            var roDir = NewProfileDir("readonly-dir");
            chmodRestore.Add(roDir);
            File.SetUnixFileMode(roDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var roLog = new HostLifecycleLog(roDir, pid: 61003, version: "0.1.0");
            Assert.False(roLog.RecordLaunch("local-debug"));
            Assert.False(roLog.RecordQuitRequested("os-shutdown"));
            Assert.False(roLog.RecordExit(0));
            Assert.False(File.Exists(roLog.FilePath));
        }

        // Probe 4: Symlink trap at host.lifecycle (never follow symlink or write to target)
        if (!OperatingSystem.IsWindows())
        {
            var symDir = NewProfileDir("symlink-trap");
            var decoy = Path.Combine(root, "decoy.txt");
            File.WriteAllText(decoy, "DO_NOT_TOUCH");
            File.CreateSymbolicLink(Path.Combine(symDir, HostLifecycleLog.FileName), decoy);

            var symLog = new HostLifecycleLog(symDir, pid: 61004, version: "0.1.0");
            Assert.False(symLog.RecordLaunch("local-debug"));
            Assert.False(symLog.RecordQuitRequested("menu"));
            Assert.False(symLog.RecordExit(0));
            Assert.Equal("DO_NOT_TOUCH", File.ReadAllText(decoy));
            Assert.False(symLog.ReadRecent(10).Exists);
        }
    }

    [Fact]
    public async Task StorageCleaner_PreservesHostLifecycle_AndCleansOnlyStaleCompactionTemp()
    {
        var dir = NewProfileDir("cleaner");
        var store = Path.Combine(dir, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        await using var health = new StorageHealth(dir, new FakeVolume());
        var settings = new ShellSettings(dir);

        var lifecycle = new HostLifecycleLog(dir, storage: health, pid: 71001, version: "0.1.0");
        Assert.True(lifecycle.RecordLaunch("local-debug"));
        Assert.True(lifecycle.RecordQuitRequested("api"));
        Assert.True(lifecycle.RecordExit(0));
        var beforeContent = File.ReadAllText(lifecycle.FilePath, Encoding.UTF8);

        // Stale compaction temp (> 24h) SHOULD be treated as a safe residual; host.lifecycle must NEVER be touched.
        var staleTemp = Path.Combine(dir, HostLifecycleLog.TempPrefix + "stale0001");
        File.WriteAllText(staleTemp, "partial");
        File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow.AddDays(-2));

        await using var cleaner = new StorageCleaner(dir, health, settings,
            () => store, () => null, () => ["signed@owner"], enableAutoTimer: false);

        var scan = cleaner.Scan(new StorageScanInput(ArtifactScope: "expired"));
        Assert.Equal(1, scan.SafeResiduals.Count);

        var cleaned = cleaner.Execute(new StorageCleanInput(scan.ScanId, scan.Generation, IncludeSafeResiduals: true));
        Assert.Equal(1, cleaned.RemovedCount);
        Assert.False(File.Exists(staleTemp));
        Assert.True(File.Exists(lifecycle.FilePath));
        Assert.Equal(beforeContent, File.ReadAllText(lifecycle.FilePath, Encoding.UTF8));

        var audit = cleaner.Audit();
        Assert.True(audit.Healthy);
        Assert.Equal(0, audit.IssuesCount);
    }

    [Theory]
    [InlineData(null, "api")]
    [InlineData("menu", "menu")]
    [InlineData("last-window-closed", "last-window-closed")]
    [InlineData("update", "update")]
    [InlineData("os-shutdown", "os-shutdown")]
    [InlineData("unrecognized-shell-reason", "unknown")]
    public async Task LocalServer_ShutdownReasonAndReadOnlyApiLifecycle(string? requestedReason, string expectedReason)
    {
        var dir = NewProfileDir("server-" + Guid.NewGuid().ToString("N")[..8]);
        var access = new LocalAccess(dir, TimeProvider.System);
        await using var health = new StorageHealth(dir, new FakeVolume());
        var lifecycle = new HostLifecycleLog(dir, storage: health, pid: 81001, version: "0.1.0");
        lifecycle.RecordLaunch("user-open");

        await using var app = LocalServer.Create(access, 0, health, lifecycle);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var owner = Encoding.ASCII.GetString(DevelopmentProfile.Read(dir, DevelopmentProfile.OwnerKey, 64));
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            using (var getReq = new HttpRequestMessage(HttpMethod.Get, "/api/lifecycle?limit=5"))
            {
                getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
                getReq.Headers.Add("X-Longe-Client", "lg");
                using var resp = await client.SendAsync(getReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = await resp.Content.ReadAsStringAsync();
                Assert.DoesNotContain(dir, body);
                using var doc = JsonDocument.Parse(body);
                Assert.True(doc.RootElement.GetProperty("exists").GetBoolean());
                Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());
                Assert.Equal("launch", doc.RootElement.GetProperty("entries")[0].GetProperty("event").GetString());
            }

            using (var ui = new HttpRequestMessage(HttpMethod.Get, "/api/lifecycle"))
            {
                ui.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Exchange(access.Issue()));
                ui.Headers.Add("X-Longe-Client", "ui");
                using var resp = await client.SendAsync(ui);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }
            var line = lifecycle.ReadRecent().Entries.Single().Raw;
            Assert.False(HostLifecycleLog.TryParseLine(line + " path=/private/example", out _));
            Assert.False(HostLifecycleLog.TryParseLine(line.Replace("user-open", "menu"), out _));

            using (var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/lifecycle?limit=0"))
            {
                badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
                badReq.Headers.Add("X-Longe-Client", "lg");
                using var resp = await client.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            using (var shutReq = new HttpRequestMessage(HttpMethod.Post, "/api/shutdown"))
            {
                shutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
                shutReq.Headers.Add("X-Longe-Client", "lg");
                var jsonBody = requestedReason is null ? "{}" : JsonSerializer.Serialize(new { reason = requestedReason });
                shutReq.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var resp = await client.SendAsync(shutReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
        }
        lifecycle.RecordExit(0);

        var entries = lifecycle.ReadRecent(10).Entries;
        Assert.Equal(3, entries.Length);
        Assert.Equal(("launch", "user-open"), (entries[0].Event, entries[0].Reason));
        Assert.Equal(("quit-requested", expectedReason), (entries[1].Event, entries[1].Reason));
        Assert.Equal(("exit", expectedReason), (entries[2].Event, entries[2].Reason));
    }

    [Fact]
    public async Task RealHostSubprocess_SigKillThenSigTermAndSigIntAndApiShutdown()
    {
        if (OperatingSystem.IsWindows()) return;

        var dir = NewProfileDir("real-host");
        var hostDll = typeof(LocalServer).Assembly.Location;
        var owner = Encoding.ASCII.GetString(DevelopmentProfile.Read(dir, DevelopmentProfile.OwnerKey, 64));

        // 1) Start real Longe.Host -> SIGKILL (no exit line written)
        var proc1 = StartRealHost(hostDll, dir, envReason: "user-open");
        int pid1;
        try
        {
            await WaitForReadyAsync(dir, proc1);
            pid1 = proc1.Id;
            proc1.Kill();
            await proc1.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (!proc1.HasExited) proc1.Kill();
            proc1.Dispose();
        }
        // Clean stale endpoint.json left by SIGKILL only AFTER checking host.lifecycle (Host overwrites on restart anyway).
        var afterKill = HostLifecycleLog.ReadRecentFromPath(Path.Combine(dir, HostLifecycleLog.FileName), limit: 20);
        Assert.Single(afterKill.Entries);
        Assert.Equal(("launch", "user-open", pid1), (afterKill.Entries[0].Event, afterKill.Entries[0].Reason, afterKill.Entries[0].Pid));

        // Remove stale endpoint.json before launching proc2 so WaitForReadyAsync waits for proc2's fresh endpoint.
        var endpointPath = Path.Combine(dir, DevelopmentProfile.Endpoint);
        if (File.Exists(endpointPath)) File.Delete(endpointPath);

        // 2) Restart real Longe.Host with --launch-reason=crash-restart -> must record previous-exit-missing, then SIGTERM graceful exit
        var proc2 = StartRealHost(hostDll, dir, extraArgs: ["--launch-reason=crash-restart"]);
        int pid2;
        try
        {
            await WaitForReadyAsync(dir, proc2);
            pid2 = proc2.Id;
            SendPosixSignal(pid2, "TERM");
            await proc2.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, proc2.ExitCode);
        }
        finally
        {
            if (!proc2.HasExited) proc2.Kill();
            proc2.Dispose();
        }

        // 3) Start real Longe.Host with LONGE_LAUNCH_REASON=update-restart -> graceful POST /api/shutdown {"reason":"update"}
        var proc3 = StartRealHost(hostDll, dir, envReason: "update-restart");
        int pid3;
        try
        {
            var port3 = await WaitForReadyAsync(dir, proc3);
            pid3 = proc3.Id;
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port3}") };
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/shutdown");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
            req.Headers.Add("X-Longe-Client", "lg");
            req.Content = new StringContent("{\"reason\":\"update\"}", Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            await proc3.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, proc3.ExitCode);
        }
        finally
        {
            if (!proc3.HasExited) proc3.Kill();
            proc3.Dispose();
        }

        // 4) Start real Longe.Host (default local-debug) -> graceful SIGINT
        var proc4 = StartRealHost(hostDll, dir);
        int pid4;
        try
        {
            await WaitForReadyAsync(dir, proc4);
            pid4 = proc4.Id;
            SendPosixSignal(pid4, "INT");
            await proc4.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, proc4.ExitCode);
        }
        finally
        {
            if (!proc4.HasExited) proc4.Kill();
            proc4.Dispose();
        }

        var final = HostLifecycleLog.ReadRecentFromPath(Path.Combine(dir, HostLifecycleLog.FileName), limit: 50);
        Assert.Equal(
            [
                (pid1, "launch", "user-open", (int?)null, (int?)null),
                (pid2, "previous-exit-missing", "missing-exit", (int?)pid1, (int?)null),
                (pid2, "launch", "crash-restart", (int?)null, (int?)null),
                (pid2, "quit-requested", "signal:TERM", (int?)null, (int?)null),
                (pid2, "exit", "signal:TERM", (int?)null, (int?)0),
                (pid3, "launch", "update-restart", (int?)null, (int?)null),
                (pid3, "quit-requested", "update", (int?)null, (int?)null),
                (pid3, "exit", "update", (int?)null, (int?)0),
                (pid4, "launch", "local-debug", (int?)null, (int?)null),
                (pid4, "quit-requested", "signal:INT", (int?)null, (int?)null),
                (pid4, "exit", "signal:INT", (int?)null, (int?)0)
            ],
            final.Entries.Select(e => (e.Pid, e.Event, e.Reason, e.PreviousPid, e.ExitCode)).ToArray());
    }

    private static Process StartRealHost(string hostDll, string profileDir, string? envReason = null, string[]? extraArgs = null)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(hostDll);
        if (extraArgs != null)
            foreach (var a in extraArgs) psi.ArgumentList.Add(a);
        psi.Environment["LONGE_DEV_HOME"] = profileDir;
        psi.Environment["LONGE_DEV_PORT"] = "0";
        psi.Environment["DOTNET_ENVIRONMENT"] = "Development";
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["ASPNETCORE_URLS"] = "";
        psi.Environment["DOTNET_URLS"] = "";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        if (envReason != null) psi.Environment["LONGE_LAUNCH_REASON"] = envReason;
        else psi.Environment.Remove("LONGE_LAUNCH_REASON");
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Longe.Host.");
    }

    private static async Task<int> WaitForReadyAsync(string profileDir, Process proc)
    {
        var endpointPath = Path.Combine(profileDir, DevelopmentProfile.Endpoint);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (proc.HasExited)
            {
                var stderr = await proc.StandardError.ReadToEndAsync();
                throw new InvalidOperationException($"Longe.Host exited early ({proc.ExitCode}): {stderr}");
            }
            if (File.Exists(endpointPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(endpointPath));
                    var port = doc.RootElement.GetProperty("port").GetInt32();
                    using var resp = await http.GetAsync($"http://127.0.0.1:{port}/health/ready");
                    if (resp.IsSuccessStatusCode) return port;
                }
                catch { }
            }
            await Task.Delay(80);
        }
        throw new TimeoutException("Longe.Host did not become ready in time.");
    }

    private static void SendPosixSignal(int pid, string signal)
    {
        using var killer = Process.Start(new ProcessStartInfo("/bin/kill", $"-{signal} {pid}")
        {
            UseShellExecute = false,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Failed to invoke /bin/kill.");
        killer.WaitForExit(5000);
        Assert.Equal(0, killer.ExitCode);
    }

    private static void CopySessionFiles(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(destDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var name = Path.GetFileName(file);
            if (name == "writer.lock") continue;
            var target = Path.Combine(destDir, name);
            File.Copy(file, target, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
