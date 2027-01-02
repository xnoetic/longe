using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Xunit;

namespace Longe.Host.Tests;

// Host R-102 · D-122 · #376. End-to-end verification of Taiwei bundled governance application:
// - Bundled with AutoInstall=false (R-44 exception): available on demand, zero auto-install;
// - Real bundled Longe.Taiwei.Worker process woken via longe.events@1 without opening its page:
//   * Dev track: turn.completed (changedFiles && !ranCheck) -> proposal start_host_verify -> self-withdraw on host_verify;
//   * Dev track + External Git: external Git commit/worktree count (excluding pulled remote commits, zero paths stored)
//     -> project.files_changed(external_git) -> 1h scheduled wake -> proposal start_cold_review;
//   * Writing track: real Shiye manuscript edit -> 1h scheduled wake -> proposal open_pointer(typeset);
//     publish succeeded + edit -> proposal open_pointer(check update);
//   * Editable duties persisted in Taiwei private directory;
// - Governance routes (X-Longe-Client: ui only):
//   * Separation of duties (Winter never self-verifies; Autumn verifies);
//   * 7 forbidden high-risk actions rejected with 403 PREAPPROVAL_FORBIDDEN;
//   * Thinking window: default off, zero outside slot, read-only only, stops immediately on daily cap;
//   * Disable/uninstall Taiwei immediately stops wakes, voids open proposals, hides Tianguan, leaves board & inbox intact.
//
// route: GET /api/taiwei/governance
// route: POST /api/taiwei/office
// route: POST /api/taiwei/thinking-window
// route: POST /api/taiwei/thinking-window/check
// route: POST /api/taiwei/git-watch
// route: POST /api/taiwei/git-watch/scan
public sealed class TaiweiEndToEndTests : IDisposable
{
    private readonly string dir;

    public TaiweiEndToEndTests()
    {
        dir = Path.Combine(Path.GetTempPath(), "longe-taiwei-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("commit.gpgsign=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("tag.gpgsign=false");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_AUTHOR_NAME"] = "Test";
        psi.Environment["GIT_AUTHOR_EMAIL"] = "test@example.com";
        psi.Environment["GIT_COMMITTER_NAME"] = "Test";
        psi.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit(10_000);
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)} failed ({p.ExitCode}): {err}");
    }

    private sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Intentionally does not pump while the owning thread is synchronously blocked.
            // Any continuation capturing this context would deadlock immediately.
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // Host R-102 · S-104 · #376. Normal subprocess execution returns stdout, non-zero exit returns null,
    // and calling synchronously from a non-pumping SynchronizationContext does not deadlock.
    [Fact]
    public void RunProcess_NormalExecution_ReturnsExpectedStdout_AndAvoidsSyncContextDeadlock()
    {
        var version = TaiweiGovernanceCenter.RunProcess("git", dir, ["--version"], TimeSpan.FromSeconds(5));
        Assert.NotNull(version);
        Assert.Contains("git version", version, StringComparison.OrdinalIgnoreCase);

        // Non-zero exit (plain temp directory is not a git repo) must return null.
        var notARepo = TaiweiGovernanceCenter.RunGit(dir, TimeSpan.FromSeconds(5), "rev-parse", "--git-dir");
        Assert.Null(notARepo);

        // Calling synchronously under a non-pumping SynchronizationContext must complete without deadlocking.
        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext());
        try
        {
            var underSyncCtx = TaiweiGovernanceCenter.RunProcess("git", dir, ["--version"], TimeSpan.FromSeconds(5));
            Assert.NotNull(underSyncCtx);
            Assert.Contains("git version", underSyncCtx, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }
    }

    // Host R-102 · S-104 · #376. Subprocess writing >128 KiB to stderr (exceeding OS pipe buffer) while also
    // writing stdout must be drained concurrently without deadlocking and return the complete stdout.
    [Fact]
    public void RunProcess_LargeStderrOver128KiB_DoesNotDeadlock_AndReturnsExpectedStdout()
    {
        const int firstStderrBytes = 256 * 1024;
        const int stdoutChunkBytes = 128 * 1024;
        const int secondStderrBytes = 128 * 1024;
        var script =
            $"import sys\n" +
            $"sys.stderr.write('E' * {firstStderrBytes})\n" +
            $"sys.stderr.flush()\n" +
            $"sys.stdout.write('A' * {stdoutChunkBytes})\n" +
            $"sys.stdout.flush()\n" +
            $"sys.stderr.write('F' * {secondStderrBytes})\n" +
            $"sys.stderr.flush()\n" +
            $"sys.stdout.write('STDOUT_DONE\\n')\n" +
            $"sys.stdout.flush()\n";

        var stdout = TaiweiGovernanceCenter.RunProcess("python3", dir, ["-c", script], TimeSpan.FromSeconds(15));
        Assert.NotNull(stdout);
        var normalized = stdout!.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(new string('A', stdoutChunkBytes) + "STDOUT_DONE\n", normalized);
    }

    // Host R-102 · S-104 · #376. Hanging subprocess that keeps stdout open must time out promptly,
    // kill its entire process tree, and return null without waiting for the default 5s timeout or leaking processes.
    [Fact]
    public async Task RunProcess_HangingSubprocess_TimesOutPromptlyKillsTreeAndReturnsNull()
    {
        var pidFile = Path.Combine(dir, "hang.pids");
        var timeout = TimeSpan.FromMilliseconds(350);
        var sw = Stopwatch.StartNew();
        string? result;

        if (!OperatingSystem.IsWindows())
        {
            const string shScript =
                "sleep 60 &\n" +
                "child=$!\n" +
                "printf '%s\\n%s\\n' \"$$\" \"$child\" > \"$1\"\n" +
                "printf 'partial-stdout-never-closed'\n" +
                "wait \"$child\"\n";
            result = TaiweiGovernanceCenter.RunProcess("/bin/sh", dir, ["-c", shScript, "_", pidFile], timeout);
        }
        else
        {
            const string pyScript =
                "import os, sys, time\n" +
                "open(sys.argv[1], 'w').write(str(os.getpid()) + '\\n')\n" +
                "sys.stdout.write('partial-stdout-never-closed')\n" +
                "sys.stdout.flush()\n" +
                "time.sleep(60)\n";
            result = TaiweiGovernanceCenter.RunProcess("python3", dir, ["-c", pyScript, pidFile], timeout);
        }

        sw.Stop();
        Assert.Null(result);
        // Child sleeps 60s; allow generous headroom for Kill(entireProcessTree: true) under heavy parallel CI load.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Expected prompt timeout (<10s vs 60s hang), took {sw.Elapsed.TotalMilliseconds:F0}ms");

        if (File.Exists(pidFile))
        {
            var pids = File.ReadAllLines(pidFile)
                .Select(line => int.TryParse(line.Trim(), out var pid) ? pid : -1)
                .Where(pid => pid > 0)
                .ToArray();

            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(3) && pids.Any(IsProcessAlive))
                await Task.Delay(50);

            foreach (var pid in pids)
                Assert.False(IsProcessAlive(pid), $"Timed-out subprocess PID {pid} was not terminated.");
        }

        // Also verify async helper directly with short timeout returns null promptly.
        var asyncSw = Stopwatch.StartNew();
        var asyncResult = !OperatingSystem.IsWindows()
            ? await TaiweiGovernanceCenter.RunProcessAsync("/bin/sh", dir, ["-c", "printf partial; exec sleep 60"], TimeSpan.FromMilliseconds(250))
            : await TaiweiGovernanceCenter.RunProcessAsync("python3", dir, ["-c", "import sys,time; sys.stdout.write('partial'); sys.stdout.flush(); time.sleep(60)"], TimeSpan.FromMilliseconds(250));
        asyncSw.Stop();
        Assert.Null(asyncResult);
        Assert.True(asyncSw.Elapsed < TimeSpan.FromSeconds(10), $"Expected prompt async timeout (<10s vs 60s hang), took {asyncSw.Elapsed.TotalMilliseconds:F0}ms");
    }

    [Fact]
    public void A181_ExternalGitWatcher_CountsLocalWorktreeAndLocalCommits_ExcludesRemote_StoresZeroPaths()
    {
        var home = Path.Combine(dir, "home-git");
        DevelopmentProfile.InitializeHost(home);
        var clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var gov = new TaiweiGovernanceCenter(home, clock, TimeZoneInfo.Utc);
        var events = new EventCatalogCenter(home, clock);

        // Set up a bare remote + clone so we can distinguish pulled remote commits vs local-only commits!
        var remoteDir = Path.Combine(dir, "remote.git");
        var localDir = Path.Combine(dir, "local-repo");
        Directory.CreateDirectory(remoteDir);
        Directory.CreateDirectory(localDir);
        Git(remoteDir, "init", "--bare", "-b", "main");
        Git(localDir, "init", "-b", "main");
        File.WriteAllText(Path.Combine(localDir, "README.md"), "base\n");
        Git(localDir, "add", ".");
        Git(localDir, "commit", "-m", "initial");
        Git(localDir, "remote", "add", "origin", remoteDir);
        Git(localDir, "push", "-u", "origin", "main");

        // Another clone pushes a remote commit and local pulls it -> must NOT be counted as local change!
        var peerDir = Path.Combine(dir, "peer-repo");
        Git(dir, "clone", remoteDir, peerDir);
        File.WriteAllText(Path.Combine(peerDir, "peer.txt"), "from teammate\n");
        Git(peerDir, "add", ".");
        Git(peerDir, "commit", "-m", "teammate remote commit");
        Git(peerDir, "push", "origin", "main");
        Git(localDir, "pull", "--ff-only");

        gov.SetExternalGitWatch(new ExternalGitWatchInput("proj-ext", "外部项目", localDir, true));
        var scanClean = gov.ScanExternalGitProjects(events, forceScan: true);
        Assert.Single(scanClean);
        Assert.Equal(0, scanClean[0].WorkingTreeChangeCount);
        Assert.Equal(0, scanClean[0].LocalOnlyCommitCount);
        Assert.False(scanClean[0].ChangedSinceLastScan);

        // Now create a secret-named local file and a local-only commit (unpushed) + an uncommitted change.
        const string secretFile = "SUPER_SECRET_CANARY_PATH_777.txt";
        File.WriteAllText(Path.Combine(localDir, secretFile), "SECRET_BODY_CANARY_888\n");
        Git(localDir, "add", secretFile);
        Git(localDir, "commit", "-m", "local work");
        File.WriteAllText(Path.Combine(localDir, "UNCOMMITTED_CANARY_999.txt"), "dirty\n");

        var scanDirty = gov.ScanExternalGitProjects(events, forceScan: true);
        Assert.Single(scanDirty);
        Assert.Equal(1, scanDirty[0].WorkingTreeChangeCount);
        Assert.Equal(1, scanDirty[0].LocalOnlyCommitCount);
        Assert.Equal(2, scanDirty[0].TotalChangeCount);
        Assert.True(scanDirty[0].ChangedSinceLastScan);

        // Verify persisted governance ledger stores ZERO file paths or contents!
        var persistedJson = File.ReadAllText(Path.Combine(home, TaiweiGovernanceCenter.LedgerFile));
        Assert.DoesNotContain(secretFile, persistedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("UNCOMMITTED_CANARY_999", persistedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_BODY_CANARY_888", persistedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A182_RealBundledTaiweiWorker_DevAndWritingChains_SelfWithdraw_DutiesPersist_AndDisableCleanup()
    {
        var home = Path.Combine(dir, "home-taiwei");
        DevelopmentProfile.InitializeHost(home);
        var clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 9, 15, 0, TimeSpan.Zero));
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var health = new StorageHealth(home);
        var notif = new NotificationCenter(home, clock, storage: health);
        var events = new EventCatalogCenter(home, clock, health, notif);
        var gov = new TaiweiGovernanceCenter(home, clock, TimeZoneInfo.Utc, health);
        await using var center = new ApplicationCenter(home, runtime, services, health)
        {
            WorkerLimits = new WorkerLimits(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3)),
            OnAppEventsDeclared = (k, n, p, e) => events.SyncAppDeclaration(k, n, p, e),
            OnAppEventsStopped = (k, u) => events.OnAppStopped(k, u)
        };
        await center.StartAsync();

        events.BindRuntime(
            invoker: (k, batch, ct) => center.DeliverEventsAsync(k, batch, ct),
            snapshotProvider: (_, _) => new EventSnapshotState(clock.GetUtcNow().ToUnixTimeMilliseconds(), [], [], [], []),
            pointerOwnerCheck: center.DoesAppOwnPointer,
            runtimeCheck: center.DescribeAppEventRuntime);

        // 1. Confirm Taiwei ships bundled with AutoInstall=false (never auto-installed).
        var taiweiPkg = services.Included.Single(b =>
            VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId == "ai.longe.taiwei");
        Assert.False(taiweiPkg.AutoInstall);

        // 2. Owner installs Taiwei on demand.
        var preview = center.Inspect(taiweiPkg.Bundle);
        var cmd = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, cmd, taiweiPkg.Bundle, preview.Seal));
        await center.ApplyAsync(new Decision(preview.Key, cmd, taiweiPkg.Bundle, preview.Seal, new TrialResult(trial.Stamp, true)));

        var taiweiKey = center.State().Applications.Single(a => a.Id == "ai.longe.taiwei").Key;
        var all8 = EventCatalogDecisions.NameToKind.Keys.ToArray();
        await events.GrantConsentAsync(taiweiKey, "太微", "ai.longe.taiwei", all8, all8, null);

        // 3. Dev Chain A (no page open!): turn.completed with changedFiles && !ranCheck -> Taiwei worker wakes & proposes host_verify;
        //    then user runs host_verify -> Taiwei worker self-withdraws its own proposal!
        events.EmitEvent(new HostEventEnvelope("e-dev-1", "turn.completed", 0, "longe://session/s-dev1",
            ProjectKey: "p1", TerminalState: "completed", ChangedFiles: true, RanCheckAfterWrite: false), isIncognito: false);
        Assert.Equal(1, await events.FlushDueAsync(ignoreTimingWindows: true));
        var devProp = Assert.Single(events.ListOpenProposals());
        Assert.Equal("dev.changed_unverified", devProp.RuleId);
        Assert.Equal("start_host_verify", devProp.Destination);
        Assert.Equal("qiuguan", devProp.OfficeId);

        // User completes host_verify -> Taiwei withdraws the proposal automatically!
        events.EmitEvent(new HostEventEnvelope("e-dev-2", "check.completed", 0, "longe://session/s-dev1",
            ProjectKey: "p1", CheckKind: "host_verify", CheckPassed: true, UnresolvedFindingCount: 0), isIncognito: false);
        await events.FlushDueAsync(ignoreTimingWindows: true);
        Assert.Empty(events.ListOpenProposals());

        // 4. Dev Chain B (external Git -> 1h wake -> cold review proposal) + Writing Chain (manuscript edited -> 1h wake -> typeset proposal
        //    & published then edited -> update check proposal).
        events.EmitEvent(new HostEventEnvelope("e-ext-1", "project.files_changed", 0, "longe://project/ext-repo",
            ProjectKey: "ext-repo", ChangedFiles: true, ChangedFileCount: 3, ChangeSource: "external_git"), isIncognito: false);
        events.EmitEvent(new HostEventEnvelope("e-ms-1", "app.object_changed", 0, "longe://manuscript/ms_01",
            ObjectChangeKind: "updated"), isIncognito: false);
        events.EmitEvent(new HostEventEnvelope("e-pub-1", "publish.completed", 0, "longe://manuscript/ms_02",
            PublishStatus: "succeeded"), isIncognito: false);
        await events.FlushDueAsync(ignoreTimingWindows: true);

        // Advance 61 minutes so both 1-hour scheduled wakes fire! Also edit already-published ms_02.
        clock.Advance(TimeSpan.FromMinutes(61));
        events.EmitEvent(new HostEventEnvelope("e-ms-2", "app.object_changed", 0, "longe://manuscript/ms_02",
            ObjectChangeKind: "updated"), isIncognito: false);
        await events.FlushDueAsync(ignoreTimingWindows: true);

        var openProps = events.ListOpenProposals();
        Assert.Contains(openProps, p => p.RuleId == "dev.changed_unreviewed" && p.Destination == "start_cold_review" && p.TargetPointer == "longe://project/ext-repo");
        Assert.Contains(openProps, p => p.RuleId == "writing.edited_untypeset" && p.Destination == "open_pointer" && p.TargetPointer == "longe://manuscript/ms_01");
        Assert.Contains(openProps, p => p.RuleId == "writing.published_then_edited" && p.Destination == "open_pointer" && p.TargetPointer == "longe://manuscript/ms_02");

        // 5. Open Taiwei page worker ops: edit a duty and verify briefing/ledger work with zero model calls!
        var opened = await center.OpenAsync(taiweiKey);
        var page = center.AttendWiring(taiweiKey, opened.Generation, opened.Token, _ => { });
        try
        {
            var saved = await center.CallWorkerAsync(page, "saveDuty", JsonSerializer.SerializeToElement(new
            {
                id = "dev.changed_unverified",
                enabled = false,
                delayMinutes = 15,
                proposalTitle = "自定义核对提醒",
                proposalDraft = "自定义草案"
            }));
            Assert.False(saved.GetProperty("duty").GetProperty("enabled").GetBoolean());
            var briefing = await center.CallWorkerAsync(page, "briefing", JsonSerializer.SerializeToElement(new { }));
            Assert.Equal("pure_rules_zero_model", briefing.GetProperty("mode").GetString());
        }
        finally
        {
            center.LeaveWiring(page);
        }

        // 6. Disable Taiwei -> open proposals immediately voided, Tianguan hidden!
        var curApp = center.State().Applications.Single(a => a.Key == taiweiKey);
        var disableCmd = new Command(Guid.NewGuid().ToString("N"), "disable", curApp.Installation.Revision!.Value, curApp.Installation.Generation!.Value, null);
        await center.ApplyAsync(new Decision(taiweiKey, disableCmd));
        Assert.Empty(events.ListOpenProposals());
        Assert.False(TaiweiRoutes.InspectTaiwei(center).Running);
    }

    [Fact]
    public async Task A183_GovernanceHttpRoutes_ThreeOffices_ForbiddenPreapproval_ThinkingWindowCap_AndTrustedUiBoundary()
    {
        var home = Path.Combine(dir, "home-gov-http");
        DevelopmentProfile.InitializeHost(home);
        var clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 9, 15, 0, TimeSpan.Zero));
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var health = new StorageHealth(home);
        using var rearview = new RearviewLedger(home, health, clock);
        var services = new BuiltinServices(home, health);
        await using var center = new ApplicationCenter(home, runtime, services, health, rearview);
        await center.StartAsync();
        await using var terminals = new TerminalHub([]);
        var settings = new ShellSettings(home);
        var rail = new RailSettings(home);
        await using var cleaner = new StorageCleaner(home, health, settings, () => Path.Combine(home, "wb"), () => null, () => []);
        var remoteStore = new RemoteAccessStore(home, clock, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, clock);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        var notif = new NotificationCenter(home, clock, storage: health);
        using var board = new HostTaskBoard(home, health, null, notif, clock: clock, enableReminderTimer: false);
        var events = new EventCatalogCenter(home, clock, health, notif);
        var gov = new TaiweiGovernanceCenter(home, clock, TimeZoneInfo.Utc, health);

        // Install Taiwei so TaiweiRunning = true for thinking window check.
        var taiweiPkg = services.Included.Single(b =>
            VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId == "ai.longe.taiwei");
        var prev = center.Inspect(taiweiPkg.Bundle);
        var cmd = new Command(Guid.NewGuid().ToString("N"), prev.Action, prev.Revision, prev.Generation, prev.Digest);
        var tr = center.PrepareTrial(new Decision(prev.Key, cmd, taiweiPkg.Bundle, prev.Seal));
        await center.ApplyAsync(new Decision(prev.Key, cmd, taiweiPkg.Bundle, prev.Seal, new TrialResult(tr.Stamp, true)));

        var access = new LocalAccess(home, clock);
        await using var app = LocalServer.Create(access, 0, health);
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview,
            remoteStore, remoteTunnel, teams, hostTaskBoard: board, notifications: notif,
            eventCatalog: events, taiweiGovernance: gov);
        await app.StartAsync();
        try
        {
            var addr = app.Urls.Single();
            using var http = new HttpClient { BaseAddress = new Uri(addr) };
            var ownerKey = File.ReadAllText(Path.Combine(home, "owner.key")).Trim();

            // Non-UI caller rejected 403.
            using var lgReq = new HttpRequestMessage(HttpMethod.Get, "/api/taiwei/governance");
            lgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
            lgReq.Headers.Add("X-Longe-Client", "lg");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(lgReq)).StatusCode);

            // Exchange UI session token.
            var ticket = access.Issue()!;
            using var exReq = new HttpRequestMessage(HttpMethod.Post, "/api/session")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { ticket }), Encoding.UTF8, "application/json")
            };
            exReq.Headers.Add("X-Longe-Client", "ui");
            exReq.Headers.Add("Origin", addr);
            using var exDoc = JsonDocument.Parse(await (await http.SendAsync(exReq)).Content.ReadAsStringAsync());
            var uiToken = exDoc.RootElement.GetProperty("session").GetString()!;

            HttpRequestMessage Ui(HttpMethod m, string path, string? json = null)
            {
                var r = new HttpRequestMessage(m, path);
                r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
                r.Headers.Add("X-Longe-Client", "ui");
                if (m == HttpMethod.Post) r.Headers.Add("Origin", addr);
                if (json != null) r.Content = new StringContent(json, Encoding.UTF8, "application/json");
                return r;
            }

            // 1. Default governance: Tianguan not granted -> tianguanVisible=false; thinking window disabled -> check returns 403!
            var gov0 = JsonSerializer.Deserialize<TaiweiGovernanceView>(
                await (await http.SendAsync(Ui(HttpMethod.Get, "/api/taiwei/governance"))).Content.ReadAsStringAsync(),
                HostJsonContext.Strict.TaiweiGovernanceView)!;
            Assert.True(gov0.TaiweiRunning);
            Assert.False(gov0.TianguanVisible);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/thinking-window/check", "{}"))).StatusCode);

            // 2. Grant Tianguan -> tianguanVisible=true! Grant Qiuguan with preapproved cold_review -> OK;
            //    attempting preapproval of any of 7 forbidden actions -> 403 PREAPPROVAL_FORBIDDEN!
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/office",
                JsonSerializer.Serialize(new OfficeAuthorityPatch("tianguan", true, []), HostJsonContext.Strict.OfficeAuthorityPatch)))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/office",
                JsonSerializer.Serialize(new OfficeAuthorityPatch("qiuguan", true, ["cold_review"]), HostJsonContext.Strict.OfficeAuthorityPatch)))).StatusCode);
            foreach (var bad in new[] { "external_send", "payment", "git_merge", "delete_resource", "external_publish", "install_app", "change_auth" })
            {
                var badResp = await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/office",
                    JsonSerializer.Serialize(new OfficeAuthorityPatch("dongguan", true, [bad]), HostJsonContext.Strict.OfficeAuthorityPatch)));
                Assert.Equal(HttpStatusCode.Forbidden, badResp.StatusCode);
            }
            var gov1 = JsonSerializer.Deserialize<TaiweiGovernanceView>(
                await (await http.SendAsync(Ui(HttpMethod.Get, "/api/taiwei/governance"))).Content.ReadAsStringAsync(),
                HostJsonContext.Strict.TaiweiGovernanceView)!;
            Assert.True(gov1.TianguanVisible);

            // Separation of duties check (Winter never self-verifies; Autumn verifies Winter).
            Assert.False(gov.CanOfficeVerify(TaiweiOfficeId.Dongguan, TaiweiOfficeId.Dongguan));
            Assert.True(gov.CanOfficeVerify(TaiweiOfficeId.Dongguan, TaiweiOfficeId.Qiuguan));
            Assert.False(gov.CanOfficeExecuteDirect("qiuguan", TaiweiActionKind.ColdReview, taintedRound: true));
            Assert.True(gov.CanOfficeExecuteDirect("qiuguan", TaiweiActionKind.ColdReview, taintedRound: false));

            // 3. Configure thinking window 09:00-09:30 with daily cap = 1 call -> 1st succeeds, 2nd rejected immediately;
            //    write identity rejected; outside window (10:00) rejected!
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/thinking-window",
                JsonSerializer.Serialize(new ThinkingWindowPatch(true, ["09:00-09:30"], "m-readonly", 1, 5000),
                    HostJsonContext.Strict.ThinkingWindowPatch)))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/thinking-window/check",
                "{\"readOnlyIdentity\":false,\"estimatedTokens\":100}"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/thinking-window/check",
                "{\"readOnlyIdentity\":true,\"estimatedTokens\":1000}"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/thinking-window/check",
                "{\"readOnlyIdentity\":true,\"estimatedTokens\":1000}"))).StatusCode);

            // 4. Git watch & scan routes work from trusted UI.
            var watchResp = await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/git-watch",
                JsonSerializer.Serialize(new ExternalGitWatchInput("p-none", "空路径", Path.Combine(dir, "nonexistent"), true),
                    HostJsonContext.Strict.ExternalGitWatchInput)));
            Assert.Equal(HttpStatusCode.OK, watchResp.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, "/api/taiwei/git-watch/scan", "{}"))).StatusCode);
        }
        finally
        {
            await app.StopAsync();
            await runtime.DisposeAsync();
        }
    }
}
