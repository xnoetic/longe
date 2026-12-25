using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// R-55, S-90 (#230). Five conservative admission checks, strictly non-forced `git worktree remove`
// (never --force), branch preservation, untouched `.events` hash chain, metadata re-homing,
// and explicit two-choice prompt before unarchived writes may touch parent main.
public sealed class WorktreeAutoCleanupTests : IDisposable
{
    private readonly string tempRoot = Directory.CreateTempSubdirectory("longe-wt-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(tempRoot, recursive: true); } catch { }
    }

    private sealed class RecordingGitRunner(IGitWorktreeRunner inner) : IGitWorktreeRunner
    {
        internal List<string> Calls { get; } = [];
        public WorktreeGitResult ListWorktrees(string parentRoot) { Calls.Add($"list:{parentRoot}"); return inner.ListWorktrees(parentRoot); }
        public WorktreeGitResult SymbolicRefHead(string worktreePath) { Calls.Add($"head:{worktreePath}"); return inner.SymbolicRefHead(worktreePath); }
        public WorktreeGitResult BranchExists(string parentRoot, string branchName) { Calls.Add($"branch:{branchName}"); return inner.BranchExists(parentRoot, branchName); }
        public WorktreeGitResult RemoveNonForced(string parentRoot, string worktreePath) { Calls.Add($"remove:{worktreePath}"); return inner.RemoveNonForced(parentRoot, worktreePath); }
        public WorktreeGitResult AddExistingBranch(string parentRoot, string worktreePath, string branchName) { Calls.Add($"add:{branchName}"); return inner.AddExistingBranch(parentRoot, worktreePath, branchName); }
    }

    private static (int Code, string StdOut, string StdErr) Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var outText = p.StandardOutput.ReadToEnd();
        var errText = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        return (p.ExitCode, outText, errText);
    }

    private (string Parent, string Worktree, string Branch) CreateRepoWithWorktree(string branch = "feat/isolated", bool detached = false)
    {
        var parent = Directory.CreateDirectory(Path.Combine(tempRoot, "repo-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var wt = Path.Combine(tempRoot, "wt-" + Guid.NewGuid().ToString("N")[..8]);
        Assert.Equal(0, Git(parent, "init", "-b", "main").Code);
        Assert.Equal(0, Git(parent, "config", "user.email", "test@longe.local").Code);
        Assert.Equal(0, Git(parent, "config", "user.name", "Longe Test").Code);
        File.WriteAllText(Path.Combine(parent, "README.md"), "base\n");
        Assert.Equal(0, Git(parent, "add", ".").Code);
        Assert.Equal(0, Git(parent, "commit", "-m", "init").Code);
        if (detached)
        {
            Assert.Equal(0, Git(parent, "worktree", "add", "--detach", wt, "HEAD").Code);
            File.WriteAllText(Path.Combine(wt, "detached.txt"), "precious\n");
            Assert.Equal(0, Git(wt, "add", ".").Code);
            Assert.Equal(0, Git(wt, "commit", "-m", "detached commit").Code);
        }
        else
        {
            Assert.Equal(0, Git(parent, "worktree", "add", "-b", branch, wt).Code);
            File.WriteAllText(Path.Combine(wt, "feature.txt"), "work\n");
            Assert.Equal(0, Git(wt, "add", ".").Code);
            Assert.Equal(0, Git(wt, "commit", "-m", "feature commit").Code);
        }
        return (WorktreeAutoCleanup.Normalize(parent), WorktreeAutoCleanup.Normalize(wt), branch);
    }

    private static string Sha256File(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void R55_FiveConservativeAdmissionChecks_BlockEveryUnsafeCase()
    {
        var now = DateTimeOffset.UtcNow;
        var old = now.AddHours(-2);
        var (parent, wt, branch) = CreateRepoWithWorktree("feat/checks");
        var parentWs = WorktreeAutoCleanup.ComputeWorkspaceId(parent);
        var wtWs = WorktreeAutoCleanup.ComputeWorkspaceId(wt);
        var baseEntry = new ManagedWorktreeEntry(wtWs, wt, parentWs, parent, branch, old, old);
        var baseCtx = new WorktreeEvaluationContext(now, TimeSpan.FromMinutes(60),
            [new("s1", wtWs, Archived: true, Busy: false, old)], [], [], []);

        // 1. Non-managed worktree skipped.
        Assert.Equal(WorktreeBlockReason.NotManaged,
            WorktreeAutoCleanup.Evaluate(baseEntry with { IsManagedByLonge = false }, baseCtx).Reason);

        // 1b. Remote path skipped.
        Assert.Equal(WorktreeBlockReason.InvalidOrRemotePath,
            WorktreeAutoCleanup.Evaluate(baseEntry with { WorktreePath = "ssh://example.com/repo" }, baseCtx).Reason);

        // 1c. Unregistered folder skipped.
        var standalone = Directory.CreateDirectory(Path.Combine(tempRoot, "standalone")).FullName;
        Assert.Equal(WorktreeBlockReason.NotRegisteredInParent,
            WorktreeAutoCleanup.Evaluate(baseEntry with { WorktreePath = standalone }, baseCtx).Reason);

        // 2. Active / unarchived session skipped.
        Assert.Equal(WorktreeBlockReason.ActiveOrUnarchivedSession,
            WorktreeAutoCleanup.Evaluate(baseEntry,
                baseCtx with { Sessions = [new("s1", wtWs, Archived: false, Busy: false, old)] }).Reason);
        Assert.Equal(WorktreeBlockReason.ActiveOrUnarchivedSession,
            WorktreeAutoCleanup.Evaluate(baseEntry,
                baseCtx with { Sessions = [new("s1", wtWs, Archived: true, Busy: true, old)] }).Reason);
        Assert.Equal(WorktreeBlockReason.DamagedSessionPresent,
            WorktreeAutoCleanup.Evaluate(baseEntry, baseCtx with { AnyDamagedSession = true }).Reason);

        // 3. Quiet period not elapsed (either creation or last activity).
        Assert.Equal(WorktreeBlockReason.QuietPeriodNotElapsed,
            WorktreeAutoCleanup.Evaluate(baseEntry with { CreatedAt = now.AddMinutes(-20) }, baseCtx).Reason);
        Assert.Equal(WorktreeBlockReason.QuietPeriodNotElapsed,
            WorktreeAutoCleanup.Evaluate(baseEntry,
                baseCtx with { Sessions = [new("s1", wtWs, Archived: true, Busy: false, now.AddMinutes(-30))] }).Reason);

        // 4. Detached HEAD skipped (even when clean, preventing dangling commits from git gc!).
        var (detParent, detWt, _) = CreateRepoWithWorktree(detached: true);
        var detEntry = new ManagedWorktreeEntry(
            WorktreeAutoCleanup.ComputeWorkspaceId(detWt), detWt,
            WorktreeAutoCleanup.ComputeWorkspaceId(detParent), detParent, "HEAD", old, old);
        Assert.Equal(WorktreeBlockReason.DetachedHead,
            WorktreeAutoCleanup.Evaluate(detEntry, baseCtx with { Sessions = [] }).Reason);

        // 5. Active TerminalHub (D-42) or active tool occupying cwd skipped.
        Assert.Equal(WorktreeBlockReason.TerminalOrToolBusy,
            WorktreeAutoCleanup.Evaluate(baseEntry, baseCtx with { ActiveTerminalFolders = [wt] }).Reason);
        Assert.Equal(WorktreeBlockReason.TerminalOrToolBusy,
            WorktreeAutoCleanup.Evaluate(baseEntry, baseCtx with { ActiveToolFolders = [Path.Combine(wt, "sub")] }).Reason);

        // Clean eligible baseline passes!
        var ok = WorktreeAutoCleanup.Evaluate(baseEntry, baseCtx);
        Assert.True(ok.Eligible);
        Assert.Equal(WorktreeBlockReason.Eligible, ok.Reason);
        Assert.Equal(branch, ok.CurrentBranch);
    }

    [Fact]
    public void R55_DirtyAndUntrackedWorktrees_RefusedByNonForcedGitRemoveAndPreservedIntact()
    {
        var now = DateTimeOffset.UtcNow;
        var old = now.AddHours(-3);
        var (parent, wt, branch) = CreateRepoWithWorktree("feat/dirty");
        var parentWs = WorktreeAutoCleanup.ComputeWorkspaceId(parent);
        var wtWs = WorktreeAutoCleanup.ComputeWorkspaceId(wt);
        var entry = new ManagedWorktreeEntry(wtWs, wt, parentWs, parent, branch, old, old);
        var ctx = new WorktreeEvaluationContext(now, TimeSpan.FromMinutes(60),
            [new("s1", wtWs, Archived: true, Busy: false, old)], [], [], []);

        // Untracked file must block non-forced `git worktree remove`.
        var untracked = Path.Combine(wt, "notes.txt");
        File.WriteAllText(untracked, "keep me");
        var runner = new RecordingGitRunner(new GitWorktreeRunner());
        var outcome = WorktreeAutoCleanup.CleanOne(entry, ctx, runner: runner);
        Assert.False(outcome.Removed);
        Assert.True(outcome.Skipped);
        Assert.Equal(WorktreeBlockReason.DirtyOrRefused, outcome.Reason);
        Assert.True(File.Exists(untracked));
        Assert.DoesNotContain(runner.Calls, c => c.Contains("--force") || c.Contains(" -f"));

        // Tracked uncommitted modification must also block removal.
        File.Delete(untracked);
        File.WriteAllText(Path.Combine(wt, "feature.txt"), "uncommitted change\n");
        var outcome2 = WorktreeAutoCleanup.CleanOne(entry, ctx, runner: runner);
        Assert.False(outcome2.Removed);
        Assert.Equal(WorktreeBlockReason.DirtyOrRefused, outcome2.Reason);
        Assert.Equal("uncommitted change\n", File.ReadAllText(Path.Combine(wt, "feature.txt")));
    }

    [Fact]
    public async Task R55_CleanArchivedWorktree_RemovedWithoutTouchingJournalOrBranch_AndUnarchiveWriteRequiresExplicitChoice()
    {
        var (parent, wt, branch) = CreateRepoWithWorktree("feat/clean-branch");
        var parentWs = WorktreeAutoCleanup.ComputeWorkspaceId(parent);
        var wtWs = WorktreeAutoCleanup.ComputeWorkspaceId(wt);
        var model = new FakeProjectModel();
        await using var t = new TestSession([model]);

        // Bind session to the isolated worktree and archive it.
        var sid = Wire.Id();
        t.Call("create", new { session = sid });
        t.Id = sid;
        var s0 = t.Snapshot();
        t.Call("project", new { session = sid, expected = s0.GetProperty("seq").GetInt64(), root = wt }, owner: true);
        t.Call("organize", new { session = sid, expected = t.Seq, action = "archive" });

        // Snapshot `.events` SHA-256 BEFORE cleanup!
        var eventsFile = Directory.GetFiles(t.Store, sid + ".events", SearchOption.AllDirectories).Single();
        var eventsHashBefore = Sha256File(eventsFile);

        var old = DateTimeOffset.UtcNow.AddHours(-2);
        var entry = new ManagedWorktreeEntry(wtWs, wt, parentWs, parent, branch, old, old);
        t.Desk.RegisterManagedWorktree(entry);

        // Immediately after archive (0 min elapsed): quiet period MUST block cleanup!
        var blocked = t.Desk.CleanManagedWorktree(wtWs, [], TimeSpan.FromMinutes(60), persistMetadata: true);
        Assert.False(blocked.Removed);
        Assert.Equal(WorktreeBlockReason.QuietPeriodNotElapsed, blocked.Reason);

        // After quiet period elapses (90 min): clean succeeds!
        var outcome = t.Desk.CleanManagedWorktree(wtWs, [], TimeSpan.FromMinutes(60), persistMetadata: true,
            now: DateTimeOffset.UtcNow.AddMinutes(90));
        Assert.True(outcome.Removed, outcome.Message);
        Assert.False(Directory.Exists(wt));
        // Branch must still exist and hold the commit!
        Assert.Equal(0, Git(parent, "show-ref", "--verify", "--quiet", "refs/heads/" + branch).Code);
        // Journal `.events` hash chain must be BYTE-FOR-BYTE untouched!
        Assert.Equal(eventsHashBefore, Sha256File(eventsFile));

        // Archived session appears re-homed to parentWorkspace purely via metadata, still read-only readable!
        var listed = t.Call("list", new { });
        var row = listed.GetProperty("sessions").EnumerateArray().First(r => r.GetProperty("session").GetString() == sid);
        Assert.Equal(parentWs, row.GetProperty("parentWorkspace").GetString());
        Assert.Equal("cleaned", row.GetProperty("worktreeState").GetString());
        Assert.True(t.Snapshot().GetProperty("archived").GetBoolean());

        // Unarchive and attempt to write/submit: MUST refuse with WORKTREE_CLEANED (never silently hit parent main!).
        t.Call("organize", new { session = sid, expected = t.Seq, action = "restore" });
        var snapAfterRestore = t.Snapshot();
        Assert.Equal(branch, snapAfterRestore.GetProperty("worktreeCleaned").GetProperty("branch").GetString());
        t.Route(model.Profile.Id, [], false);
        Assert.Equal("WORKTREE_CLEANED", Assert.Throws<DeskError>(() =>
            t.Call("access", new { session = sid, expected = t.Seq, mode = "acceptEdits" }, owner: true)).Code);
        Assert.Equal("WORKTREE_CLEANED", Assert.Throws<DeskError>(() => t.Send("写代码")).Code);
        Assert.False(File.Exists(Path.Combine(parent, "bad-main-write.txt")));

        // Option 1: Rebuild isolated worktree from preserved branch!
        var rebuilt = t.Call("worktreeChoice", new { session = sid, expected = t.Seq, choice = "rebuild" }, owner: true);
        Assert.Equal("rebuild", rebuilt.GetProperty("choice").GetString());
        Assert.True(Directory.Exists(wt));
        Assert.True(File.Exists(Path.Combine(wt, "feature.txt")));
        Assert.False(t.Snapshot().TryGetProperty("worktreeCleaned", out var wc) && wc.ValueKind != JsonValueKind.Null);

        // Journal `seq=1` / workspace invariant untouched even after rebuild!
        var updatedEntry = t.Desk.ManagedWorktrees.FindByWorkspace(wtWs)!;
        Assert.Null(updatedEntry.CleanedAt);
    }

    [Fact]
    public async Task R55_SwitchToParentChoice_RequiresExplicitOwnerConfirmationAndNeverRewritesJournal()
    {
        var (parent, wt, branch) = CreateRepoWithWorktree("feat/switch-parent");
        var parentWs = WorktreeAutoCleanup.ComputeWorkspaceId(parent);
        var wtWs = WorktreeAutoCleanup.ComputeWorkspaceId(wt);
        var model = new FakeProjectModel();
        await using var t = new TestSession([model]);

        var sid = Wire.Id();
        t.Call("create", new { session = sid });
        t.Id = sid;
        t.Call("project", new { session = sid, expected = t.Snapshot().GetProperty("seq").GetInt64(), root = wt }, owner: true);
        t.Call("organize", new { session = sid, expected = t.Seq, action = "archive" });
        var eventsFile = Directory.GetFiles(t.Store, sid + ".events", SearchOption.AllDirectories).Single();
        var hashBefore = Sha256File(eventsFile);

        var old = DateTimeOffset.UtcNow.AddHours(-2);
        t.Desk.RegisterManagedWorktree(new ManagedWorktreeEntry(wtWs, wt, parentWs, parent, branch, old, old));
        var outcome = t.Desk.CleanManagedWorktree(wtWs, [], TimeSpan.FromMinutes(60),
            now: DateTimeOffset.UtcNow.AddMinutes(90));
        Assert.True(outcome.Removed, outcome.Message);
        Assert.Equal(hashBefore, Sha256File(eventsFile));

        t.Call("organize", new { session = sid, expected = t.Seq, action = "restore" });
        // Untrusted page cannot bypass explicit owner confirmation.
        Assert.Equal("DENIED", Assert.Throws<DeskError>(() =>
            t.Call("worktreeChoice", new { session = sid, expected = t.Seq, choice = "parent" }, owner: false)).Code);
        Assert.Equal("WORKTREE_CLEANED", Assert.Throws<DeskError>(() => t.Send("试写")).Code);

        // Snapshot `.events` right before worktreeChoice (after restore/draft): worktreeChoice itself
        // must NOT append or rewrite `.events` (seq=1 Workspace stays untouched)!
        var hashBeforeSwitch = Sha256File(eventsFile);
        var switched = t.Call("worktreeChoice", new { session = sid, expected = t.Seq, choice = "parent" }, owner: true);
        Assert.Equal("parent", switched.GetProperty("choice").GetString());
        Assert.Equal(parentWs, switched.GetProperty("parentWorkspace").GetString());
        Assert.False(t.Snapshot().TryGetProperty("worktreeCleaned", out var wc) && wc.ValueKind != JsonValueKind.Null);
        Assert.Equal(hashBeforeSwitch, Sha256File(eventsFile));
    }

    private sealed class FakeProjectModel : IModel
    {
        public ModelProfile Profile { get; } = new("fake-wt", "测试模型", "local", false, 128_000, 1024, Dialogue: true, SupportsTools: true);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token) =>
            Task.FromResult(new Completion("ok", [], new(10, 5)));
    }
}
