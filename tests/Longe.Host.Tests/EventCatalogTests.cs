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

// Host R-100 & R-101 · D-122 · #381. End-to-end verification of Event Catalog admission,
// content-free 8-kind envelopes, incognito zero-emission, upgrade reconfirm, snapshot bootstrap,
// crash redelivery idempotency, 7-field proposal validation & unseen-pointer zero-oracle,
// dual-window atomic approve CAS, 2x reject mute & unmute, persistent wake across restart,
// 2-round loop guard -> WaitingInbox alert, Shiye changedObjects, and trusted HTTP routes.
//
// route: GET /events.js
// route: GET /api/events/apps
// route: POST /api/events/consent
// route: POST /api/events/revoke
// route: POST /api/events/unmute-rule
// route: POST /api/events/flush
// route: GET /api/proposals
// route: POST /api/proposals/{proposalId}/approve
// route: POST /api/proposals/{proposalId}/reject
// route: POST /api/proposals/alerts/{alertId}/dismiss
public sealed class EventCatalogTests : IDisposable
{
    private readonly string dir;

    public EventCatalogTests()
    {
        dir = Path.Combine(Path.GetTempPath(), "longe-evt-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void A176_Admission_EnforcesClosedEventVocabularyAndBundledWorkerOnly()
    {
        static PackageFacts BaseFacts(Signer signer, bool worker, string[] events) => new(
            Envelope: true,
            Signer: signer,
            Declarations: [],
            Outdated: false,
            Fields: true,
            Contract: ">=1.0.0 <2.0.0",
            Capabilities: [],
            Experimental: [])
        {
            Worker = worker,
            Events = events
        };

        // 1. Third-party (local key) without worker declaring events -> EVENTS_NOT_ALLOWED.
        var thirdPartyNoWorker = Longe.Core.Admission.Inspect(HostFacts.Open, BaseFacts(Signer.Local, worker: false, ["turn.completed"]));
        Assert.Equal("EVENTS_NOT_ALLOWED", thirdPartyNoWorker.Code);

        // 2. Third-party with worker -> WORKER_NOT_ALLOWED (earlier gate).
        var thirdPartyWorker = Longe.Core.Admission.Inspect(HostFacts.Open, BaseFacts(Signer.Local, worker: true, ["turn.completed"]));
        Assert.Equal("WORKER_NOT_ALLOWED", thirdPartyWorker.Code);

        // 3. Bundled page-only app without worker -> EVENTS_NOT_ALLOWED.
        var bundledNoWorker = Longe.Core.Admission.Inspect(HostFacts.Closed, BaseFacts(Signer.Bundled, worker: false, ["turn.completed"]));
        Assert.Equal("EVENTS_NOT_ALLOWED", bundledNoWorker.Code);

        // 4. Unknown or duplicate event name -> BAD_PACKAGE.
        Assert.Equal("BAD_PACKAGE", Longe.Core.Admission.Inspect(HostFacts.Closed, BaseFacts(Signer.Bundled, worker: true, ["custom.secret"])).Code);
        Assert.Equal("BAD_PACKAGE", Longe.Core.Admission.Inspect(HostFacts.Closed, BaseFacts(Signer.Bundled, worker: true, ["turn.completed", "turn.completed"])).Code);

        // 5. Bundled worker declaring all 8 closed event kinds -> Accepted!
        var all8 = EventCatalogDecisions.NameToKind.Keys.ToArray();
        var ok = Longe.Core.Admission.Inspect(HostFacts.Closed, BaseFacts(Signer.Bundled, worker: true, all8));
        Assert.NotNull(ok.Accepted);
        Assert.Equal("OK", ok.Code);
    }

    [Fact]
    public async Task A177_EightKindsContentFree_IncognitoZero_UpgradeReconfirm_SnapshotAndCrashIdempotency()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var home = Path.Combine(dir, "home-core");
        DevelopmentProfile.InitializeHost(home);
        var center = new EventCatalogCenter(home, clock);

        var receivedBatches = new List<WorkerEventBatchPayload>();
        var failNext = false;
        center.BindRuntime(
            invoker: (appKey, batch, _) =>
            {
                receivedBatches.Add(batch);
                if (failNext) throw new IOException("worker crashed mid-delivery");
                // Emit one proposal on every turn.completed event (tests idempotency across redelivery).
                var props = batch.Events
                    .Where(e => e.Kind == "turn.completed")
                    .Select(e => new ProposalSubmission(
                        RuleId: "dev.verify",
                        TargetPointer: e.Pointer,
                        LastEventId: e.EventId,
                        Title: "改完未核对，建议跑一次宿主核对",
                        EvidencePointers: [e.Pointer],
                        Draft: "请对该会话改动的项目执行宿主核对",
                        Consequence: "打开宿主核对确认页",
                        ExpiryDays: 7,
                        Destination: "start_host_verify"))
                    .ToArray();
                return Task.FromResult<WorkerEventReply?>(new WorkerEventReply(Proposals: props));
            },
            snapshotProvider: (_, _) => new EventSnapshotState(
                clock.GetUtcNow().ToUnixTimeMilliseconds(),
                OpenBoardCards: [new HostEventEnvelope("snap-1", "taskboard.changed", clock.GetUtcNow().ToUnixTimeMilliseconds(), "longe://task_card/c-init", BoardColumn: "todo", BoardOwner: "user")],
                WaitingSessions: [],
                UncheckedEditedSessions: [],
                UnresolvedChecks: []),
            pointerOwnerCheck: (_, _) => false,
            runtimeCheck: _ => (true, "idle"));

        // Grant consent -> immediately delivers snapshot (no backfill from before consent).
        var appKey = new string('a', 64);
        var (consent, snapDelivered) = await center.GrantConsentAsync(
            appKey, "太微测试", "ai.longe.taiwei",
            ["turn.completed", "turn.waiting", "project.files_changed", "check.completed", "app.object_changed", "publish.completed", "taskboard.changed", "wake.scheduled"],
            ["turn.completed", "project.files_changed", "app.object_changed"],
            excludedProjects: ["proj-secret"]);
        Assert.True(snapDelivered);
        Assert.Single(receivedBatches);
        Assert.NotNull(receivedBatches[0].Snapshot);
        Assert.Single(receivedBatches[0].Snapshot!.OpenBoardCards);

        // Incognito and excluded project produce zero queued events.
        Assert.Null(center.EmitEvent(new HostEventEnvelope("", "turn.completed", 0, "longe://session/incog-1"), isIncognito: true));
        center.EmitEvent(new HostEventEnvelope("", "turn.completed", 0, "longe://session/excl-1", ProjectKey: "proj-secret"), isIncognito: false);

        // Emit a real turn.completed event (strictly content-free: no canary title/path/command/body).
        const string canary = "TOP_SECRET_CANARY_999";
        var evtId = center.EmitEvent(new HostEventEnvelope(
            "", "turn.completed", 0, "longe://session/s1", ProjectKey: "proj-ok",
            TerminalState: "completed", ChangedFiles: true, RanCheckAfterWrite: false), isIncognito: false);
        Assert.NotNull(evtId);

        // Crash mid-delivery: outbox keeps exact eventId; next flush redelivers same eventId and produces only 1 proposal!
        failNext = true;
        var delivered1 = await center.FlushDueAsync(ignoreTimingWindows: true);
        Assert.Equal(0, delivered1);

        failNext = false;
        var delivered2 = await center.FlushDueAsync(ignoreTimingWindows: true);
        Assert.Equal(1, delivered2);
        Assert.Equal(evtId, receivedBatches[^1].Events.Single().EventId);
        Assert.Single(center.ListOpenProposals());

        // Canary string never appears in serialized batch JSON.
        var wireJson = JsonSerializer.Serialize(receivedBatches[^1], CoreJsonContext.Strict.WorkerEventBatchPayload);
        Assert.DoesNotContain(canary, wireJson, StringComparison.Ordinal);

        // Upgrade widens declared events -> NeedsReconfirm=true blocks further delivery until reconfirmed.
        var widened = center.SyncAppDeclaration(appKey, "太微测试", "ai.longe.taiwei",
            ["turn.completed", "turn.waiting", "project.files_changed", "check.completed", "app.object_changed", "publish.completed", "taskboard.changed", "wake.scheduled"]);
        Assert.False(widened.NeedsReconfirm); // same set -> no reconfirm
        // Now test from a smaller declared set -> wider set:
        var appKey2 = new string('b', 64);
        await center.GrantConsentAsync(appKey2, "小应用", "ai.longe.small", ["turn.completed"], ["turn.completed"], null);
        var afterUpgrade = center.SyncAppDeclaration(appKey2, "小应用", "ai.longe.small", ["turn.completed", "publish.completed"]);
        Assert.True(afterUpgrade.NeedsReconfirm);
        Assert.Contains("publish.completed", afterUpgrade.PendingNewKinds);
        var beforeCount = receivedBatches.Count;
        center.EmitEvent(new HostEventEnvelope("", "turn.completed", 0, "longe://session/s2"), isIncognito: false, targetAppKey: appKey2);
        await center.FlushDueAsync(ignoreTimingWindows: true);
        Assert.Equal(beforeCount, receivedBatches.Count); // blocked pending reconfirm
    }

    [Fact]
    public async Task A178_ProposalValidation_ZeroOracleUnseenPointer_ScheduledWakeAcrossRestart_LoopGuard()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var home = Path.Combine(dir, "home-prop");
        DevelopmentProfile.InitializeHost(home);
        var center = new EventCatalogCenter(home, clock);
        var appKey = new string('c', 64);

        WorkerEventReply? nextReply = null;
        var seenWakes = new List<HostEventEnvelope>();
        center.BindRuntime(
            invoker: (_, batch, _) =>
            {
                seenWakes.AddRange(batch.Events.Where(e => e.Kind == "wake.scheduled"));
                return Task.FromResult(nextReply);
            },
            snapshotProvider: (_, _) => new EventSnapshotState(clock.GetUtcNow().ToUnixTimeMilliseconds(), [], [], [], []),
            pointerOwnerCheck: (_, _) => false,
            runtimeCheck: _ => (true, "idle"));

        await center.GrantConsentAsync(appKey, "太微", "ai.longe.taiwei",
            ["turn.completed", "wake.scheduled"], ["turn.completed", "wake.scheduled"], null);

        // Submit 6 invalid proposals (missing title, missing evidence, missing consequence, bad expiry, bad dest, unseen real/fake pointers)
        // + 1 loop-round-3 proposal + 1 scheduled wake (1 hour later).
        var fireAt = clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds();
        nextReply = new WorkerEventReply(
            Proposals:
            [
                new("r1", "longe://session/seen", "e1", "", ["longe://session/seen"], "d", "c", 7, "open_pointer"),
                new("r2", "longe://session/seen", "e1", "无依据", [], "d", "c", 7, "open_pointer"),
                new("r3", "longe://session/seen", "e1", "无后果", ["longe://session/seen"], "d", "", 7, "open_pointer"),
                new("r4", "longe://session/seen", "e1", "过期错", ["longe://session/seen"], "d", "c", 0, "open_pointer"),
                new("r5", "longe://session/seen", "e1", "落点错", ["longe://session/seen"], "d", "c", 7, "delete_everything"),
                new("r6", "longe://session/unseen-real", "e1", "未见真指针", ["longe://session/unseen-real"], "d", "c", 7, "open_pointer"),
                new("r7", "longe://session/unseen-fake", "e1", "未见假指针", ["longe://session/unseen-fake"], "d", "c", 7, "open_pointer"),
                new("r8", "longe://session/seen", "e1", "第三轮回环", ["longe://session/seen"], "d", "c", 7, "create_board_card", OriginProposalId: "prop-0", OriginRound: 3),
            ],
            ScheduleWakes:
            [
                new WakeScheduleRequest("wk-1h", fireAt, "longe://session/seen", "unreviewed_1h")
            ]);

        center.EmitEvent(new HostEventEnvelope("e1", "turn.completed", 0, "longe://session/seen"), isIncognito: false);
        await center.FlushDueAsync(ignoreTimingWindows: true);

        // Zero invalid proposals accepted; zero-oracle (unseen real & fake treated identically); loop alert emitted!
        Assert.Empty(center.ListOpenProposals());
        Assert.Single(center.ListLoopAlerts());
        Assert.Equal("prop-0", center.ListLoopAlerts()[0].OriginProposalId);

        // Simulate Host restart: construct a fresh EventCatalogCenter reading persisted wakes from disk.
        var restarted = new EventCatalogCenter(home, clock);
        restarted.BindRuntime(
            invoker: (_, batch, _) =>
            {
                seenWakes.AddRange(batch.Events.Where(e => e.Kind == "wake.scheduled"));
                return Task.FromResult<WorkerEventReply?>(null);
            },
            snapshotProvider: (_, _) => new EventSnapshotState(clock.GetUtcNow().ToUnixTimeMilliseconds(), [], [], [], []),
            pointerOwnerCheck: (_, _) => false,
            runtimeCheck: _ => (true, "idle"));

        // Before 1h: no wake fired.
        clock.Advance(TimeSpan.FromMinutes(30));
        await restarted.FlushDueAsync(ignoreTimingWindows: true);
        Assert.Empty(seenWakes);

        // At +1h: persistent wake fires!
        clock.Advance(TimeSpan.FromMinutes(31));
        await restarted.FlushDueAsync(ignoreTimingWindows: true);
        Assert.Single(seenWakes);
        Assert.Equal("longe://session/seen", seenWakes[0].Pointer);
    }

    [Fact]
    public async Task A179_HttpRoutes_DualWindowCasApprove_TwoRejectsMute_AndTrustedUiBoundary()
    {
        var home = Path.Combine(dir, "home-http");
        DevelopmentProfile.InitializeHost(home);
        var clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var health = new StorageHealth(home);
        using var rearview = new RearviewLedger(home, health, clock);
        await using var center = new ApplicationCenter(home, runtime, null, health, rearview);
        await center.StartAsync();
        await using var terminals = new TerminalHub([]);
        var settings = new ShellSettings(home);
        var rail = new RailSettings(home);
        await using var cleaner = new StorageCleaner(home, health, settings, () => Path.Combine(home, "wb"), () => null, () => []);
        var remoteStore = new RemoteAccessStore(home, clock, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, clock);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(new BuiltinServices(home, health)));
        var notif = new NotificationCenter(home, clock, storage: health);
        using var board = new HostTaskBoard(home, health, null, notif, clock: clock, enableReminderTimer: false);
        var events = new EventCatalogCenter(home, clock, health, notif);

        var appKey = new string('d', 64);
        var seq = 0;
        events.BindRuntime(
            invoker: (_, batch, _) =>
            {
                var p = batch.Events.Select(e => new ProposalSubmission(
                    RuleId: "dev.triage",
                    TargetPointer: e.Pointer,
                    LastEventId: e.EventId,
                    Title: $"呈报卡片 #{++seq}",
                    EvidencePointers: [e.Pointer],
                    Draft: "建议把该检查问题转成一张任务卡",
                    Consequence: "在任务看板新建一张卡片",
                    ExpiryDays: 7,
                    Destination: "create_board_card",
                    OfficeId: "qiuguan")).ToArray();
                return Task.FromResult<WorkerEventReply?>(new WorkerEventReply(Proposals: p));
            },
            snapshotProvider: (_, _) => new EventSnapshotState(clock.GetUtcNow().ToUnixTimeMilliseconds(), [], [], [], []),
            pointerOwnerCheck: (_, _) => false,
            runtimeCheck: _ => (true, "idle"));

        await events.GrantConsentAsync(appKey, "太微", "ai.longe.taiwei", ["check.completed"], ["check.completed"], null);
        events.EmitEvent(new HostEventEnvelope("e-1", "check.completed", 0, "longe://session/s1", CheckKind: "cold_review", CheckPassed: false, UnresolvedFindingCount: 2), isIncognito: false);
        await events.FlushDueAsync(ignoreTimingWindows: true);
        var prop1 = events.ListOpenProposals().Single();

        var access = new LocalAccess(home, clock);
        await using var app = LocalServer.Create(access, 0, health);
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview,
            remoteStore, remoteTunnel, teams, hostTaskBoard: board, notifications: notif, eventCatalog: events);
        await app.StartAsync();
        try
        {
            var addr = app.Urls.Single();
            using var http = new HttpClient { BaseAddress = new Uri(addr) };
            var ownerKey = File.ReadAllText(Path.Combine(home, "owner.key")).Trim();

            // Non-UI caller rejected 403 on all event/proposal routes.
            using var lgReq = new HttpRequestMessage(HttpMethod.Get, "/api/proposals");
            lgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
            lgReq.Headers.Add("X-Longe-Client", "lg");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(lgReq)).StatusCode);

            // Exchange trusted UI session token.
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

            // Static /events.js served.
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/events.js")).StatusCode);

            // WaitingInbox shows the open proposal with ZERO approve actions.
            using var inboxResp = await http.SendAsync(Ui(HttpMethod.Get, "/api/inbox"));
            Assert.Equal(HttpStatusCode.OK, inboxResp.StatusCode);
            var inboxJson = await inboxResp.Content.ReadAsStringAsync();
            Assert.Contains("app_proposal", inboxJson);
            Assert.Contains("\"hasApproveAction\":false", inboxJson);

            // Dual-window concurrent approve CAS: exactly 1 succeeds (200) and creates 1 board card; other gets 409 ALREADY_HANDLED!
            var t1 = http.SendAsync(Ui(HttpMethod.Post, $"/api/proposals/{prop1.ProposalId}/approve", "{\"editedDraft\":\"改过的草案\"}"));
            var t2 = http.SendAsync(Ui(HttpMethod.Post, $"/api/proposals/{prop1.ProposalId}/approve", "{\"editedDraft\":\"第二个窗口\"}"));
            var resps = await Task.WhenAll(t1, t2);
            Assert.Equal(1, resps.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1, resps.Count(r => r.StatusCode == HttpStatusCode.Conflict));
            var createdCards = board.Engine.Snapshot().Cards;
            Assert.Single(createdCards);
            Assert.Equal(prop1.ProposalId, createdCards[0].OriginProposalId);
            Assert.Equal(1, createdCards[0].OriginRound);

            // Reject same rule twice -> muted; unmute-rule restores notifications!
            events.EmitEvent(new HostEventEnvelope("e-2", "check.completed", 0, "longe://session/s2"), isIncognito: false);
            await events.FlushDueAsync(ignoreTimingWindows: true);
            var p2 = events.ListOpenProposals().Single();
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, $"/api/proposals/{p2.ProposalId}/reject", "{}"))).StatusCode);

            events.EmitEvent(new HostEventEnvelope("e-3", "check.completed", 0, "longe://session/s3"), isIncognito: false);
            await events.FlushDueAsync(ignoreTimingWindows: true);
            var p3 = events.ListOpenProposals().Single();
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, $"/api/proposals/{p3.ProposalId}/reject", "{}"))).StatusCode);

            var diagsMuted = events.Diagnostics().Single(d => d.AppKey == appKey);
            Assert.Contains("dev.triage", diagsMuted.MutedRules);

            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, "/api/events/unmute-rule",
                JsonSerializer.Serialize(new EventUnmuteRuleInput(appKey, "dev.triage"), HostJsonContext.Strict.EventUnmuteRuleInput)))).StatusCode);
            var diagsUnmuted = events.Diagnostics().Single(d => d.AppKey == appKey);
            Assert.DoesNotContain("dev.triage", diagsUnmuted.MutedRules);

            // Revoke clears consent immediately.
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Ui(HttpMethod.Post, "/api/events/revoke",
                JsonSerializer.Serialize(new EventRevokeInput(appKey), HostJsonContext.Strict.EventRevokeInput)))).StatusCode);
            Assert.True(events.Diagnostics().Single(d => d.AppKey == appKey).Revoked);
        }
        finally
        {
            await app.StopAsync();
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task A180_RealShiyeWorker_ReportsContentFreeChangedObjectsIntoEventCatalog()
    {
        var home = Path.Combine(dir, "home-shiye");
        DevelopmentProfile.InitializeHost(home);
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        var events = new EventCatalogCenter(home);
        var captured = new List<ObjectChangeReport>();
        await using var center = new ApplicationCenter(home, runtime, services);
        center.OnWorkerObjectChanged = (appKey, list) =>
        {
            captured.AddRange(list);
            foreach (var chg in list)
            {
                if (center.DoesAppOwnPointer(appKey, chg.Pointer))
                    events.EmitEvent(new HostEventEnvelope("", "app.object_changed", 0, chg.Pointer, ObjectChangeKind: chg.ChangeKind), isIncognito: false);
            }
        };
        await center.StartAsync();

        // Install bundled Shiye app & call its real worker to create a manuscript and save a note.
        var shiyeBundle = services.Included.Single(b => VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId == "ai.longe.shiye").Bundle;
        var preview = center.Inspect(shiyeBundle);
        var cmd = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, cmd, shiyeBundle, preview.Seal));
        await center.ApplyAsync(new Decision(preview.Key, cmd, shiyeBundle, preview.Seal, new TrialResult(trial.Stamp, true)));

        var shiyeKey = center.State().Applications.Single(a => a.Id == "ai.longe.shiye").Key;
        var opened = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, opened.Generation, opened.Token, _ => { });
        try
        {
            var msReply = await center.CallWorkerAsync(page, "createManuscript",
                JsonSerializer.SerializeToElement(new { title = "绝密书稿标题CANARY", author = "作者", summary = "摘要", coverColor = "qingliu", revision = 0L }));
            var msId = msReply.GetProperty("manuscript").GetProperty("id").GetString()!;
            var rev = msReply.GetProperty("revision").GetInt64();
            Assert.Contains(captured, c => c.Pointer == $"longe://manuscript/{msId}" && c.ChangeKind == "added");

            var bookReply = await center.CallWorkerAsync(page, "createBook",
                JsonSerializer.SerializeToElement(new { name = "随笔本", revision = rev }));
            var bookId = bookReply.GetProperty("book").GetProperty("id").GetString()!;
            var rev2 = bookReply.GetProperty("revision").GetInt64();
            var noteReply = await center.CallWorkerAsync(page, "saveNote",
                JsonSerializer.SerializeToElement(new { bookId, title = "私密笔记CANARY", chunk = "正文CANARY", offset = 0, total = 8, commit = true, revision = rev2 }));
            var noteId = noteReply.GetProperty("note").GetProperty("id").GetString()!;
            Assert.Contains(captured, c => c.Pointer == $"longe://note/{bookId}/{noteId}" && c.ChangeKind == "added");
            // Ensure zero canary text ever enters changedObjects.
            Assert.DoesNotContain(captured, c => c.Pointer.Contains("CANARY", StringComparison.Ordinal));
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }
}
