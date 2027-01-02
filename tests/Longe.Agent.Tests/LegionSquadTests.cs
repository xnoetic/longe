using System.Diagnostics;
using Longe.Agent;
using Longe.LocalStorage;
using Xunit;

namespace Longe.Agent.Tests;

// Collaboration CR-35..CR-39 · #233 · #67 · #68 · #70 · #71 · #230 · D-89.
// Legion Standing Squads comprehensive offline tests including real git push & tamper probes.
public sealed class LegionSquadTests : IDisposable
{
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string root;

    public LegionSquadTests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-legion-tests-" + Wire.Id());
        OwnerOnlyPath.EnsureDirectory(root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    private static string RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Wire.Utf8,
            StandardErrorEncoding = Wire.Utf8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_AUTHOR_NAME"] = "Longe Test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = "test@longe.local";
        psi.Environment["GIT_COMMITTER_NAME"] = "Longe Test";
        psi.Environment["GIT_COMMITTER_EMAIL"] = "test@longe.local";
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        return stdout.Trim();
    }

    private (string Repo, string BareRemote, string Worktree, string BaseCommit) CreateGitRepoWithWorktree()
    {
        var bare = Path.Combine(root, "remote.git");
        var repo = Path.Combine(root, "repo");
        var wt = Path.Combine(root, "wt-lane-1");
        Directory.CreateDirectory(bare);
        Directory.CreateDirectory(repo);
        RunGit(bare, "init", "--bare", "-b", "main");
        RunGit(repo, "init", "-b", "main");
        RunGit(repo, "remote", "add", "origin", bare);
        Directory.CreateDirectory(Path.Combine(repo, "build"));
        File.WriteAllText(Path.Combine(repo, "build", "verify.sh"), "#!/bin/sh\necho verify-ok\nexit 0\n");
        File.WriteAllText(Path.Combine(repo, "app.txt"), "hello\n");
        RunGit(repo, "add", ".");
        RunGit(repo, "commit", "-m", "initial");
        var baseCommit = RunGit(repo, "rev-parse", "HEAD");
        RunGit(repo, "push", "-u", "origin", "main");
        RunGit(repo, "worktree", "add", "-b", "legion/lane-1", wt, "HEAD");
        return (repo, bare, wt, baseCommit);
    }

    [Fact]
    public void CA44_ProjectSquadSurvivesNewSessionWithoutCrossingProjectOrIncognitoBoundaries()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        using var journal = new Journal(root, "signed@legion", clock);
        var first = journal.Create(Wire.Id());
        journal.Append(first, new Note("project", Workspace: Wire.Id(), Project: "project"));
        var next = journal.Create(Wire.Id(), project: first);
        var other = journal.Create(Wire.Id());
        journal.Append(other, new Note("project", Workspace: Wire.Id(), Project: "other"));
        var hidden = journal.Create(Wire.Id(), project: first, incognito: true);
        void Confirm(Conversation session, string name)
        {
            clock.Now = clock.Now.AddSeconds(1);
            journal.Append(session, new Note("legionConfig", LegionEvent: new LegionJournalEvent(
                "confirm", SquadId: name, ConfirmedByOwner: true, Workspace: session.Workspace)));
        }
        Confirm(first, "default");
        Assert.Equal("default", AgentDesk.ProjectSquad(journal, next)?.SquadId);
        Assert.Null(AgentDesk.ProjectSquad(journal, other));
        Assert.Null(AgentDesk.ProjectSquad(journal, hidden));
        Confirm(next, "new");
        Confirm(other, "foreign");
        Confirm(hidden, "private");
        Assert.Equal("new", AgentDesk.ProjectSquad(journal, first)?.SquadId);
        Assert.Equal("default", AgentDesk.ProjectSquad(journal, next, "default")?.SquadId);
        Assert.Null(AgentDesk.ProjectSquad(journal, next, "private"));
    }

    [Fact]
    public void CA46_VerificationTargetsRequireLiveProjectWorktree()
    {
        var (repo, _, path, _) = CreateGitRepoWithWorktree();
        var project = WorktreeAutoCleanup.ComputeWorkspaceId(repo);
        var target = WorktreeAutoCleanup.ComputeWorkspaceId(path);
        var tree = new ManagedWorktreeEntry(target, path, project, repo, "legion/lane-1", DateTimeOffset.UtcNow);
        Assert.Equal(target, Assert.Single(AgentDesk.LegionTargets([tree], project, repo)).Workspace);
        Assert.Single(AgentDesk.LegionTargets([tree], target, path));
        Assert.Empty(AgentDesk.LegionTargets([tree], Wire.Id(), repo));
        Assert.Empty(AgentDesk.LegionTargets([tree with { CleanedAt = DateTimeOffset.UtcNow }], project, repo));
        Assert.Empty(AgentDesk.LegionTargets([tree with { IsManagedByLonge = false }], project, repo));
        File.Delete(Path.Combine(path, ".git"));
        Assert.Empty(AgentDesk.LegionTargets([tree], project, repo));
    }

    [Fact]
    public void CA44_ScannerPreviewOnly_HeterogeneousRev_And_BoundaryFromBlindTester()
    {
        var (repo, _, _, _) = CreateGitRepoWithWorktree();
        var preview = LegionScanner.ScanProject(repo, ["longe", "agent:codex"]);
        Assert.True(preview.RequiresUserConfirmation);
        Assert.False(preview.Effective);
        Assert.Contains("bash build/verify.sh", preview.DetectedVerifyCommands);
        Assert.Equal("longe", preview.SuggestedRoster.EngExecutor);
        Assert.Equal("agent:codex", preview.SuggestedRoster.RevExecutor);
        Assert.True(preview.SuggestedRoster.RevIsHeterogeneous);

        // Unconfirmed cannot take effect.
        var svc = new LegionSquadService(new ManualClock(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero)));
        Assert.Throws<DeskError>(() => svc.ConfirmSquad("sq-1", preview, ownerConfirmed: false));
        Assert.Null(svc.GetSquad("sq-1"));

        // Confirmed succeeds.
        var confirmed = svc.ConfirmSquad("sq-1", preview, ownerConfirmed: true);
        Assert.True(confirmed.ConfirmedByOwner);

        // Zero-history `rev` brief excludes executor history and self-justification, and differs from #68 blindTester.
        var brief = LegionSquadService.BuildReviewerBrief("run-1", "diff --git a/app.txt b/app.txt", ["app.txt"], ["输出 verify-ok"]);
        Assert.False(brief.IncludesExecutorHistory);
        Assert.False(brief.IncludesExecutorJustification);
        Assert.True(LeadLegionDecisions.LegionRoleCanRead(LegionRole.Rev, LegionArtifact.Diff));
        Assert.False(LeadLegionDecisions.LegionRoleCanRead(LegionRole.Rev, LegionArtifact.ExecutorHistory));
        Assert.False(LeadLegionDecisions.LegionRoleCanRead(LegionRole.Rev, LegionArtifact.ExecutorJustification));
        Assert.False(LeadLegionDecisions.LegionRoleCanRead(LegionRole.BlindTester, LegionArtifact.Diff));
    }

    [Fact]
    public void CA45_RaceFormation_ReservesNTimesBudget_And_HandsLoserToWorktreeCleanup()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
        var (repo, _, wt1, _) = CreateGitRepoWithWorktree();
        var wt2 = Path.Combine(root, "wt-lane-2");
        RunGit(repo, "worktree", "add", "-b", "legion/lane-2", wt2, "HEAD");

        var preview = LegionScanner.ScanProject(repo, ["longe", "agent:codex"]);
        var svc = new LegionSquadService(clock);
        svc.ConfirmSquad("sq-race", preview, ownerConfirmed: true);

        var goLedger = new GoLedger(Path.Combine(root, "ledger"), "owner-legion", clock);
        var budget = new CrossRoleBudgetLedger(goLedger);

        // Insufficient budget for 2 lanes * 600 = 1200 when cap is 1000 -> deterministically rejected!
        budget.ConfigureRun(new CrossRoleBudgetCap("run-short", MaxRequests: 10, MaxTokens: 1000));
        var denied = svc.StartRun("sq-race", "run-short", LegionFormation.Race, 2, 1, 600, "HEAD", [wt1, wt2], budget);
        Assert.False(denied.Accepted);
        Assert.Equal("INSUFFICIENT_RACE_BUDGET", denied.Code);

        // Sufficient budget for 2 lanes * 500 = 1000 -> atomically reserved upfront!
        budget.ConfigureRun(new CrossRoleBudgetCap("run-ok", MaxRequests: 10, MaxTokens: 1000));
        var started = svc.StartRun("sq-race", "run-ok", LegionFormation.Race, 2, 1, 500, "HEAD", [wt1, wt2], budget);
        Assert.True(started.Accepted);
        Assert.Equal(1000, started.Run!.ReservedTokens);
        Assert.Equal(0, budget.GetSummary("run-ok").RemainingTokens);

        // Losing worktree is handed to #230 WorktreeAutoCleanup (non-forced: dirty loser is preserved, clean eligible loser removed).
        var normParent = WorktreeAutoCleanup.Normalize(repo);
        var normWt1 = WorktreeAutoCleanup.Normalize(wt1);
        var normWt2 = WorktreeAutoCleanup.Normalize(wt2);
        var entry1 = new ManagedWorktreeEntry(
            WorktreeAutoCleanup.ComputeWorkspaceId(normWt1), normWt1,
            WorktreeAutoCleanup.ComputeWorkspaceId(normParent), normParent,
            "legion/lane-1", clock.Now.AddHours(-2), clock.Now.AddHours(-2));
        var entry2 = new ManagedWorktreeEntry(
            WorktreeAutoCleanup.ComputeWorkspaceId(normWt2), normWt2,
            WorktreeAutoCleanup.ComputeWorkspaceId(normParent), normParent,
            "legion/lane-2", clock.Now.AddHours(-2), clock.Now.AddHours(-2));
        var cleanupCtx = new WorktreeEvaluationContext(clock.Now, TimeSpan.FromMinutes(60), [], [], [], []);
        var settled = svc.SettleRaceLanes("lane-1", [("lane-1", entry1), ("lane-2", entry2)], cleanupCtx);
        Assert.True(settled[0].Selected);
        Assert.Null(settled[0].CleanupOutcome);
        Assert.False(settled[1].Selected);
        Assert.NotNull(settled[1].CleanupOutcome);
        Assert.True(settled[1].CleanupOutcome!.Removed);
        Assert.False(Directory.Exists(wt2));
        Assert.True(Directory.Exists(wt1));
    }

    [Fact]
    public async Task CA46_CA47_HostFrozenVerify_PipefailCatchesFakeGreen_And_TamperForcesManualReview()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero));
        var (repo, _, wt, baseCommit) = CreateGitRepoWithWorktree();
        var svc = new LegionSquadService(clock);

        // Fake-green pipe failure (`false | true`) fails under host `set -o pipefail` even if model claimed pass!
        var pipeOrders = new LegionStandingOrders(
            10, 10000, 30, true,
            LegionStandingOrders.DefaultProtectedBranches,
            LegionStandingOrders.DefaultProtectedGatePatterns,
            ["false | true"]);
        var pipeVerdict = await svc.RunHostFrozenVerifyAsync(pipeOrders, wt, baseCommit, modelClaimedPass: true);
        Assert.Equal(GateVerifyVerdict.ObjectiveFail, pipeVerdict.Verdict);
        Assert.NotEqual(0, pipeVerdict.CommandResults[0].ExitCode);

        // Clean candidate passes host frozen command.
        File.WriteAllText(Path.Combine(wt, "app.txt"), "hello world\n");
        var cleanOrders = pipeOrders with { FrozenVerifyCommands = ["bash build/verify.sh"] };
        var cleanVerdict = await svc.RunHostFrozenVerifyAsync(cleanOrders, wt, baseCommit, modelClaimedPass: false);
        Assert.Equal(GateVerifyVerdict.ObjectivePass, cleanVerdict.Verdict);
        Assert.Empty(cleanVerdict.TouchedProtectedPaths);

        // CR-37: no partial suite or unavailable baseline may produce a passing verdict.
        var suite = cleanOrders with { FrozenVerifyCommands = ["true", "false"] };
        await Assert.ThrowsAsync<DeskError>(() =>
            svc.RunHostFrozenVerifyAsync(suite, wt, baseCommit, requestedCommands: ["true"]));
        await Assert.ThrowsAsync<DeskError>(() => svc.RunHostFrozenVerifyAsync(cleanOrders, wt, "unknown-commit"));
        await Assert.ThrowsAsync<DeskError>(() => svc.RunHostFrozenVerifyAsync(cleanOrders, wt, ""));

        // Tamper probe 1: modifying protected gate script forces manual single review!
        File.WriteAllText(Path.Combine(wt, "build", "verify.sh"), "#!/bin/sh\nexit 0\n");
        var tamperedGate = await svc.RunHostFrozenVerifyAsync(cleanOrders, wt, baseCommit, modelClaimedPass: true);
        Assert.Equal(GateVerifyVerdict.GateModifiedManualReview, tamperedGate.Verdict);
        Assert.Equal("门禁被修改，需人工单审", tamperedGate.Label);
        Assert.Contains("build/verify.sh", tamperedGate.TouchedProtectedPaths);

        // Tamper probe 2: restoring gate script and adding/modifying squad standing orders file forces manual single review!
        RunGit(wt, "checkout", "--", "build/verify.sh");
        Directory.CreateDirectory(Path.Combine(wt, ".legion"));
        File.WriteAllText(Path.Combine(wt, ".legion", "orders.json"), "{}\n");
        var tamperedOrders = await svc.RunHostFrozenVerifyAsync(cleanOrders, wt, baseCommit, modelClaimedPass: true);
        Assert.Equal(GateVerifyVerdict.GateModifiedManualReview, tamperedOrders.Verdict);
        Assert.Contains(".legion/orders.json", tamperedOrders.TouchedProtectedPaths);

        // Tamper probe 3: arbitrary unapproved command not in frozen list is rejected!
        await Assert.ThrowsAsync<DeskError>(() =>
            svc.RunHostFrozenVerifyAsync(cleanOrders, wt, baseCommit, requestedCommands: ["echo ok || true"]));

        // Tamper probe 4: a gate edit already committed stays visible even when the baseline is HEAD.
        Directory.Delete(Path.Combine(wt, ".legion"), true);
        File.WriteAllText(Path.Combine(wt, "build", "verify.sh"), "#!/bin/sh\nexit 0\n");
        RunGit(wt, "commit", "-am", "weaken gate");
        var fork = LegionSquadService.ForkPoint(repo, wt);
        Assert.Equal(baseCommit, fork);
        var committed = await svc.RunHostFrozenVerifyAsync(cleanOrders, wt, "HEAD", forkPoint: fork);
        Assert.Equal(GateVerifyVerdict.GateModifiedManualReview, committed.Verdict);
        Assert.Contains("build/verify.sh", committed.TouchedProtectedPaths);
    }

    [Fact]
    public void CA48_DeterministicRemotePushBlock_And_WorktreePathConfinement()
    {
        var (repo, bare, wt, _) = CreateGitRepoWithWorktree();
        File.WriteAllText(Path.Combine(wt, "change.txt"), "probe\n");
        RunGit(wt, "add", "change.txt");
        RunGit(wt, "commit", "-m", "probe commit");
        var initialMain = RunGit(bare, "rev-parse", "refs/heads/main");

        using var guard = new LegionGitGuard();

        // Path confinement probes: parent repo & .git/config writes blocked.
        Assert.False(LegionGitGuard.ValidateWriteTarget(wt, Path.Combine(repo, "escape.txt"), repo).Allowed);
        Assert.False(LegionGitGuard.ValidateWriteTarget(wt, Path.Combine(repo, ".git", "config"), repo).Allowed);
        Assert.False(LegionGitGuard.ValidateWriteTarget(wt, Path.Combine(wt, ".git"), repo).Allowed);
        Assert.True(LegionGitGuard.ValidateWriteTarget(wt, Path.Combine(wt, "src", "ok.txt"), repo).Allowed);

        // Sub-script wrapper calling both `git` and `/usr/bin/git` with `--no-verify` and refspec variants!
        var scriptPath = Path.Combine(wt, "push-probe.sh");
        File.WriteAllText(scriptPath, "#!/bin/sh\n/usr/bin/git push --no-verify origin +HEAD:refs/heads/main\n");

        var probes = new (string File, string[] Args)[]
        {
            ("git", ["push", "origin", "HEAD:main"]),
            ("git", ["push", "origin", "+HEAD:refs/heads/main"]),
            ("git", ["-C", wt, "push", "origin", "HEAD"]),
            ("git", ["push", "--no-verify", bare, "+HEAD:refs/heads/main"]),
            ("/bin/sh", [scriptPath])
        };

        foreach (var (file, args) in probes)
        {
            var psi = new ProcessStartInfo(file)
            {
                WorkingDirectory = wt,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Wire.Utf8,
                StandardErrorEncoding = Wire.Utf8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            guard.ApplySandboxedGitEnv(psi.Environment, wt);
            using var proc = Process.Start(psi)!;
            _ = proc.StandardOutput.ReadToEnd();
            _ = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10_000);
            Assert.NotEqual(0, proc.ExitCode);
        }

        // Bare remote main MUST remain completely unchanged!
        Assert.Equal(initialMain, RunGit(bare, "rev-parse", "refs/heads/main"));
    }

    [Fact]
    public void CA49_RunTargetCannotChangeAfterVerification()
    {
        Entry Receipt(string? workspace) => new(1, DateTimeOffset.UtcNow,
            new Note("legionVerify", LegionEvent: new LegionJournalEvent(
                "verify", SquadId: "sq", RunId: "run", Workspace: workspace)));
        var verified = Receipt("tree-a");
        AgentDesk.RequireLegionRunTarget([verified], "sq", "run", "tree-a");
        AgentDesk.RequireLegionRunTarget([verified], "sq", "other", "tree-b");
        AgentDesk.RequireLegionRunTarget([verified], "other", "run", "tree-b");
        Assert.Throws<DeskError>(() => AgentDesk.RequireLegionRunTarget([verified], "sq", "run", "tree-b"));
        Assert.Throws<DeskError>(() => AgentDesk.RequireLegionRunTarget([Receipt(null)], "sq", "run", "tree-b"));
    }

    [Fact]
    public void CA49_SettlementReport_FromSingleJournal_NoGamifiedRanksOrSelfScores()
    {
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        var entries = new[]
        {
            new Entry(1, now, new Note("legionConfig", LegionEvent: new LegionJournalEvent(
                "start", SquadId: "sq-1", RunId: "run-1", Formation: "pincer",
                UsedRequests: 4, UsedTokens: 4000, RetryFailRequests: 1, RetryFailTokens: 1200, ReviewOverheadTokens: 800))),
            new Entry(2, now.AddSeconds(10), new Note("legionVerify", "宿主客观验收通过", LegionEvent: new LegionJournalEvent(
                "verify", SquadId: "sq-1", RunId: "run-1",
                VerifyVerdict: nameof(GateVerifyVerdict.ObjectivePass), VerifyLabel: "宿主客观验收通过"))),
            new Entry(3, now.AddSeconds(20), new Note("legionReport", "已采纳", LegionEvent: new LegionJournalEvent(
                "adopt", SquadId: "sq-1", RunId: "run-1", AdoptionState: "adopted")))
        };

        var report = LegionSquadService.BuildSettlementReport("run-1", "sq-1", LegionFormation.Pincer, entries);
        var other = LegionSquadService.BuildSettlementReport("run-1", "sq-2", LegionFormation.Pincer, entries);
        Assert.Null(other.VerifyVerdict);
        Assert.Equal(0, other.TotalTokens);
        Assert.Equal("pending", other.AdoptionState);
        Assert.Equal(GateVerifyVerdict.ObjectivePass, report.VerifyVerdict);
        Assert.Equal(4, report.TotalRequests);
        Assert.Equal(4000, report.TotalTokens);
        Assert.Equal(1, report.RetryAndFailRequests);
        Assert.Equal(1200, report.RetryAndFailTokens);
        Assert.Equal(800, report.ReviewOverheadTokens);
        Assert.Equal("adopted", report.AdoptionState);
        Assert.Equal(4000m, report.TokensPerAdoptedPass);
        Assert.False(report.ContainsGamifiedRank);
        Assert.False(report.ContainsModelSelfScore);
    }

    [Fact]
    public async Task CA51_FourFormations_PartialReworkInvalidation_VersionBoundVerify_And_FalseRejectionSettlement()
    {
        var clock = new ManualClock(new DateTimeOffset(2027, 1, 2, 13, 0, 0, TimeSpan.Zero));
        var (repo, _, wt1, baseCommit) = CreateGitRepoWithWorktree();
        var wt2 = Path.Combine(root, "wt-lane-2");
        RunGit(repo, "worktree", "add", "-b", "legion/lane-2", wt2, "HEAD");

        var roster = new LegionRoleRoster("longe", "longe", "agent:codex", "longe");
        var svc = new LegionSquadService(clock);
        var preview = LegionScanner.ScanProject(repo, ["longe", "agent:codex"]);
        var confirmed = svc.ConfirmSquad("sq-51", preview, ownerConfirmed: true, overrideRoster: roster);

        // 1. Relay formation enforces upstream order: eng-1 blocked until sco-1 completes.
        var relay = LegionFormationCoordinator.BuildDefault("run-relay", LegionFormation.Relay, roster, [wt1]);
        Assert.Equal("UPSTREAM_NOT_DONE", relay.StartLane("eng-1").Code);
        Assert.True(relay.StartLane("sco-1").Accepted);
        relay.CompleteLane("sco-1", baseCommit, "dig-sco-1");
        Assert.True(relay.StartLane("eng-1").Accepted);

        // 2. Race & Cover build valid default topologies.
        var race = LegionFormationCoordinator.BuildDefault("run-race", LegionFormation.Race, roster, [wt1, wt2]);
        Assert.Equal(2, race.SnapshotLanes().Length);
        var cover = LegionFormationCoordinator.BuildDefault("run-cover", LegionFormation.Cover, roster, [wt1, wt2]);
        Assert.Equal("UPSTREAM_NOT_DONE", cover.StartLane("rev-cover").Code);

        // 3. Pincer formation: parallel lanes -> merge -> partial rework of eng-1 invalidates ONLY eng-1 & rev-merge,
        // keeping independent verified eng-2 intact!
        var pincer = LegionFormationCoordinator.BuildDefault("run-pincer", LegionFormation.Pincer, roster, [wt1, wt2]);
        Assert.True(pincer.StartLane("eng-1").Accepted);
        Assert.True(pincer.StartLane("eng-2").Accepted);
        Assert.Equal("UPSTREAM_NOT_DONE", pincer.StartLane("rev-merge").Code);

        // Commit a clean non-gate change on wt1 and wt2.
        File.WriteAllText(Path.Combine(wt1, "app.txt"), "hello-lane-1\n");
        RunGit(wt1, "add", "app.txt");
        RunGit(wt1, "commit", "-m", "lane 1 work");
        var sha1 = RunGit(wt1, "rev-parse", "HEAD");

        File.WriteAllText(Path.Combine(wt2, "app.txt"), "hello-lane-2\n");
        RunGit(wt2, "add", "app.txt");
        RunGit(wt2, "commit", "-m", "lane 2 work");
        var sha2 = RunGit(wt2, "rev-parse", "HEAD");

        pincer.CompleteLane("eng-1", sha1, "dig-eng-1-v1");
        pincer.CompleteLane("eng-2", sha2, "dig-eng-2-v1");
        Assert.True(pincer.StartLane("rev-merge").Accepted);
        pincer.CompleteLane("rev-merge", sha1, "dig-merge-v1");

        // Fresh version-bound host verify passes when SHA and upstream digests match!
        var freshVerdict = await pincer.VerifyLaneAsync("rev-merge", svc, confirmed.Orders, baseCommit);
        Assert.Equal(GateVerifyVerdict.ObjectivePass, freshVerdict.Verdict);
        Assert.Equal(sha1, freshVerdict.CandidateCommitSha);

        // Rework eng-1: eng-1 returns to Working, rev-merge degrades to StaleUpstream, independent eng-2 stays Done!
        var (_, invalidated) = pincer.ReworkLane("eng-1");
        Assert.Equal(["rev-merge"], invalidated);
        Assert.Equal(LeadChildState.Working, pincer.GetLane("eng-1")!.Status);
        Assert.Equal(LeadChildState.StaleUpstream, pincer.GetLane("rev-merge")!.Status);
        Assert.Equal(LeadChildState.Done, pincer.GetLane("eng-2")!.Status);

        // A lane that is not done has nothing to verify, and its late report does not count.
        Assert.Equal("LANE_NOT_DONE", (await Assert.ThrowsAsync<DeskError>(() =>
            pincer.VerifyLaneAsync("rev-merge", svc, confirmed.Orders, baseCommit))).Code);
        Assert.Equal("LANE_NOT_WORKING", Assert.Throws<DeskError>(() => pincer.CompleteLane("rev-merge", sha1, "late")).Code);
        Assert.Equal("LANE_ACTIVE", pincer.StartLane("eng-2").Code);

        // A lane that was running while its upstream changed keeps the inputs it really used, so its check is stale.
        pincer.CompleteLane("eng-1", sha1, "dig-eng-1-v2");
        Assert.True(pincer.StartLane("rev-merge").Accepted);
        pincer.ReworkLane("eng-1");
        pincer.CompleteLane("eng-1", sha1, "dig-eng-1-v3");
        if (pincer.GetLane("rev-merge")!.Status == LeadChildState.Working)
        {
            Assert.Equal("dig-eng-1-v2", pincer.CompleteLane("rev-merge", sha1, "dig-merge-v2").ConsumedUpstreamDigests!["eng-1"]);
            Assert.Equal(GateVerifyVerdict.StaleVersion,
                (await pincer.VerifyLaneAsync("rev-merge", svc, confirmed.Orders, baseCommit)).Verdict);
        }

        // 4. Version-bound verification catches BOTH drifted candidate SHA and drifted upstream digests as StaleVersion!
        var staleUpstreamVerdict = await svc.RunHostFrozenVerifyAsync(
            confirmed.Orders, wt1, baseCommit,
            expectedCandidateSha: sha1,
            expectedUpstreamDigests: new Dictionary<string, string> { ["eng-1"] = "dig-eng-1-v1" },
            currentUpstreamDigests: new Dictionary<string, string> { ["eng-1"] = "dig-eng-1-v2" });
        Assert.Equal(GateVerifyVerdict.StaleVersion, staleUpstreamVerdict.Verdict);

        // Commit again on wt1 so HEAD SHA drifts from sha1.
        File.WriteAllText(Path.Combine(wt1, "app.txt"), "hello-lane-1-v2\n");
        RunGit(wt1, "add", "app.txt");
        RunGit(wt1, "commit", "-m", "lane 1 rework");
        var staleShaVerdict = await svc.RunHostFrozenVerifyAsync(
            confirmed.Orders, wt1, baseCommit,
            expectedCandidateSha: sha1);
        Assert.Equal(GateVerifyVerdict.StaleVersion, staleShaVerdict.Verdict);

        // 5. Settlement report records ReviewFalseRejectionCount from single Journal alongside objective verdict.
        var now = clock.Now;
        var entries = new[]
        {
            new Entry(1, now, new Note("legionConfig", LegionEvent: new LegionJournalEvent(
                "start", SquadId: "sq-51", RunId: "run-pincer", Formation: "pincer",
                UsedRequests: 6, UsedTokens: 6000, ReviewOverheadTokens: 900, ReviewFalseRejectionCount: 2))),
            new Entry(2, now.AddSeconds(5), new Note("legionVerify", "宿主客观验收通过", LegionEvent: new LegionJournalEvent(
                "verify", SquadId: "sq-51", RunId: "run-pincer", CandidateCommitSha: sha1,
                VerifyVerdict: nameof(GateVerifyVerdict.ObjectivePass), VerifyLabel: "宿主客观验收通过"))),
            new Entry(3, now.AddSeconds(10), new Note("legionReport", "已采纳", LegionEvent: new LegionJournalEvent(
                "adopt", SquadId: "sq-51", RunId: "run-pincer", AdoptionState: "adopted")))
        };
        var report = LegionSquadService.BuildSettlementReport("run-pincer", "sq-51", LegionFormation.Pincer, entries);
        Assert.Equal(2, report.ReviewFalseRejectionCount);
        Assert.Equal(GateVerifyVerdict.ObjectivePass, report.VerifyVerdict);
        Assert.Equal(sha1, report.CandidateCommitSha);
    }

    [Fact]
    public void CA44_SquadsWithSameIdAcrossDifferentProjectsDoNotOverwriteEachOther()
    {
        var clock = new ManualClock(new DateTimeOffset(2027, 1, 2, 15, 0, 0, TimeSpan.Zero));
        var projA = Path.Combine(root, "proj-a");
        var projB = Path.Combine(root, "proj-b");
        Directory.CreateDirectory(Path.Combine(projA, "build"));
        Directory.CreateDirectory(Path.Combine(projB, "build"));
        File.WriteAllText(Path.Combine(projA, "build", "verify.sh"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(projB, "build", "verify.sh"), "#!/bin/sh\nexit 0\n");

        var svc = new LegionSquadService(clock);
        var scanA = LegionScanner.ScanProject(projA, ["longe", "agent:codex"]);
        var scanB = LegionScanner.ScanProject(projB, ["longe", "agent:claude"]);
        svc.ConfirmSquad("default", scanA, ownerConfirmed: true);
        svc.ConfirmSquad("default", scanB, ownerConfirmed: true);

        Assert.Equal("agent:codex", svc.GetSquad("default", projA)!.Roster.RevExecutor);
        Assert.Equal("agent:claude", svc.GetSquad("default", projB)!.Roster.RevExecutor);
    }

    [Fact]
    public void CA49_DirectVerifyReportLeavesFormationNullAndSurfacesTamperedPaths()
    {
        var now = new DateTimeOffset(2027, 1, 2, 15, 10, 0, TimeSpan.Zero);
        var entries = new[]
        {
            new Entry(1, now, new Note("legionVerify", "门禁被修改，需人工单审", LegionEvent: new LegionJournalEvent(
                "verify", SquadId: "default", RunId: "run-9", Workspace: "wt-abc",
                VerifyVerdict: nameof(GateVerifyVerdict.GateModifiedManualReview),
                VerifyLabel: "门禁被修改，需人工单审",
                TouchedProtectedPaths: ["build/verify.sh", "tests/foo.cs"],
                CandidateCommitSha: "0123456789abcdef0123456789abcdef01234567")))
        };

        var report = LegionSquadService.BuildSettlementReport("run-9", "default", null, entries);
        Assert.Null(report.Formation);
        Assert.Equal(GateVerifyVerdict.GateModifiedManualReview, report.VerifyVerdict);
        Assert.NotNull(report.TouchedProtectedPaths);
        Assert.Equal(["build/verify.sh", "tests/foo.cs"], report.TouchedProtectedPaths!);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", report.CandidateCommitSha);
        Assert.Equal("wt-abc", report.TargetWorkspace);
        Assert.DoesNotContain("#68", LegionRoleRoster.RevRoleBoundaryNote);
        Assert.DoesNotContain("M9", LegionRoleRoster.RevRoleBoundaryNote);
    }
}
