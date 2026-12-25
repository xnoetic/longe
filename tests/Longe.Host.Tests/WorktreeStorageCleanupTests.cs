using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

// R-55, S-90 (#230). StorageCleaner integration for managed worktrees:
// default-off zero background scan, TerminalHub active cwd block, STORAGE_PAUSED (< 64 MB) escape hatch
// with zero Journal writes and R-28 pause latch preserved.
public sealed class WorktreeStorageCleanupTests : IAsyncDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-wt-host-" + Guid.NewGuid().ToString("N"));
    public WorktreeStorageCleanupTests() => Directory.CreateDirectory(home);

    private sealed class DiskFull() : IOException("No space left on device", 28);

    private sealed class OffsetClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + offset;
    }

    private sealed class FakeVolume : IStorageVolume
    {
        public (long Free, long Total)? Space = (32_000_000, 1_000_000_000);
        public (long Free, long Total)? Measure() => Space;
        public void TryWrite() { }
    }

    private sealed class HostGate(StorageHealth h) : IStorageGate
    {
        public bool AllowsRequest => h.Admits(StorageWork.Request);
        public bool AllowsAutomatic => h.Admits(StorageWork.Automatic);
        public bool AllowsChange => h.Admits(StorageWork.Change);
        public bool Report(Exception error, string domain) => h.Report(error, domain);
    }

    private sealed class CountingRunner(IGitWorktreeRunner inner) : IGitWorktreeRunner
    {
        public int ListCalls;
        public WorktreeGitResult ListWorktrees(string p) { Interlocked.Increment(ref ListCalls); return inner.ListWorktrees(p); }
        public WorktreeGitResult SymbolicRefHead(string w) => inner.SymbolicRefHead(w);
        public WorktreeGitResult BranchExists(string p, string b) => inner.BranchExists(p, b);
        public WorktreeGitResult RemoveNonForced(string p, string w) => inner.RemoveNonForced(p, w);
        public WorktreeGitResult AddExistingBranch(string p, string w, string b) => inner.AddExistingBranch(p, w, b);
    }

    private static (int Code, string StdOut) Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15_000);
        return (p.ExitCode, stdout);
    }

    private (string Parent, string Wt, string Branch) CreateWorktree(string branch)
    {
        var parent = Directory.CreateDirectory(Path.Combine(home, "repo")).FullName;
        var wt = Path.Combine(home, "wt-managed");
        Assert.Equal(0, Git(parent, "init", "-b", "main").Code);
        Assert.Equal(0, Git(parent, "config", "user.email", "t@longe.local").Code);
        Assert.Equal(0, Git(parent, "config", "user.name", "Test").Code);
        File.WriteAllText(Path.Combine(parent, "a.txt"), "base\n");
        Assert.Equal(0, Git(parent, "add", ".").Code);
        Assert.Equal(0, Git(parent, "commit", "-m", "init").Code);
        Assert.Equal(0, Git(parent, "worktree", "add", "-b", branch, wt).Code);
        File.WriteAllText(Path.Combine(wt, "b.txt"), "feat\n");
        Assert.Equal(0, Git(wt, "add", ".").Code);
        Assert.Equal(0, Git(wt, "commit", "-m", "feat").Code);
        return (WorktreeAutoCleanup.Normalize(parent), WorktreeAutoCleanup.Normalize(wt), branch);
    }

    private static JsonElement Call(AgentDesk desk, string op, object val, bool owner = false) =>
        (JsonElement)desk.Invoke(op, JsonSerializer.SerializeToElement(val, new JsonSerializerOptions(JsonSerializerDefaults.Web)), owner);

    [Fact]
    public async Task DefaultOffAutoCleanup_PerformsZeroBackgroundScan()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        await using var health = new StorageHealth(home, new FakeVolume { Space = (500_000_000_000, 1_000_000_000_000) });
        var settings = new ShellSettings(home);
        Assert.False(settings.Read().AutoCleanupWorktrees);
        Assert.Equal(60, settings.Read().WorktreeQuietMinutes);

        var runner = new CountingRunner(new GitWorktreeRunner());
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => null, () => ["signed@owner"], enableAutoTimer: false, worktreeRunner: runner);

        Assert.Null(cleaner.TryRunAutoCleanup());
        Assert.Equal(0, runner.ListCalls);
    }

    [Fact]
    public async Task StoragePausedEscape_CleansManagedWorktree_PreservesBranchJournalAndPauseLatch()
    {
        var store = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(store);
        var (parent, wt, branch) = CreateWorktree("feat/escape-wt");
        var parentWs = WorktreeAutoCleanup.ComputeWorkspaceId(parent);
        var wtWs = WorktreeAutoCleanup.ComputeWorkspaceId(wt);

        var volume = new FakeVolume { Space = (500_000_000_000, 1_000_000_000_000) };
        await using var health = new StorageHealth(home, volume);
        var settings = new ShellSettings(home);
        var binding = new DeskBinding("signed@owner", store, 1, "pkg",
            ["sessions@1", "agent@1"], "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; })
        { Storage = new HostGate(health) };

        await using var desk = new AgentDesk(binding, [new PracticeModel()]);
        var sid = Guid.NewGuid().ToString("N");
        Call(desk, "create", new { session = sid });
        var s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "project", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), root = wt }, owner: true);
        s0 = Call(desk, "snapshot", new { session = sid });
        Call(desk, "organize", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), action = "archive" });

        var eventsFile = Directory.GetFiles(store, "*.events", SearchOption.AllDirectories).Single();
        var hashBefore = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(eventsFile)));

        var old = DateTimeOffset.UtcNow.AddHours(-2);
        desk.RegisterManagedWorktree(new ManagedWorktreeEntry(wtWs, wt, parentWs, parent, branch, old, old));

        // Force STORAGE_PAUSED (< 64 MB).
        volume.Space = (32_000_000, 1_000_000_000);
        Assert.True(health.Report(new DiskFull(), "sessions"));
        Assert.True(health.Snapshot.AdmissionPaused);

        var futureClock = new OffsetClock(TimeSpan.FromMinutes(90));
        // TerminalHub cwd guard blocks cleanup while active.
        var activeTerminals = new[] { wt };
        await using var busyCleaner = new StorageCleaner(home, health, settings,
            () => store, () => desk, () => ["signed@owner"], time: futureClock, enableAutoTimer: false,
            getActiveTerminalFolders: () => activeTerminals);
        var blockedScan = busyCleaner.Scan();
        Assert.Single(blockedScan.Worktrees!);
        Assert.False(blockedScan.Worktrees![0].Eligible);
        Assert.Equal(nameof(WorktreeBlockReason.TerminalOrToolBusy), blockedScan.Worktrees[0].Reason);

        // Once terminal closes, STORAGE_PAUSED cleanup escape succeeds cleanly!
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => store, () => desk, () => ["signed@owner"], time: futureClock, enableAutoTimer: false,
            getActiveTerminalFolders: () => []);
        var scan = cleaner.Scan();
        Assert.True(scan.Worktrees![0].Eligible);
        var res = cleaner.Execute(new StorageCleanInput(
            scan.ScanId, scan.Generation, WorktreeWorkspaceIds: [wtWs]));
        Assert.Equal(1, res.RemovedCount);
        Assert.False(Directory.Exists(wt));
        Assert.Equal(0, Git(parent, "show-ref", "--verify", "--quiet", "refs/heads/" + branch).Code);
        Assert.Equal(hashBefore, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(eventsFile))));
        // R-28: cleanup NEVER auto-clears STORAGE_PAUSED latch.
        Assert.True(res.Paused);
        Assert.True(health.Snapshot.AdmissionPaused);
    }

    public ValueTask DisposeAsync()
    {
        try { Directory.Delete(home, recursive: true); } catch { }
        return ValueTask.CompletedTask;
    }
}
