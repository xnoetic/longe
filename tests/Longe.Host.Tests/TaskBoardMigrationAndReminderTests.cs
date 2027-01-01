using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.References;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// Host R-87, R-99 · Collaboration CR-25..CR-29 · A-169..A-173 · D-122 · #380.
// Host-owned TaskBoard migration, three-state ownership, project mismatch, completion evidence,
// remind-once/ask-once pure rules, four overdue dispositions, void/restore, and task_card pointer resolution.
//
// route: GET /api/taskboard
// route: POST /api/taskboard/op
// route: POST /api/taskboard/auth
// route: GET /taskboard.js
// route: GET /taskboard.css
public sealed class TaskBoardMigrationAndReminderTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-tb380-" + Guid.NewGuid().ToString("N")[..12]);

    public TaskBoardMigrationAndReminderTests()
    {
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); } catch { }
    }

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    [Fact]
    public async Task A169_LegacyMigration_PreservesOldFile_ResetsPreauth_AndDetectsDowngradeNewCards()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        var legacyDir = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(legacyDir);
        var legacyPath = Path.Combine(legacyDir, TaskBoardEngine.FileName);

        var legacyBoard = new TaskBoardEngine.PersistedBoard(
            Version: 1,
            BoardRevision: 5,
            Auth: new TaskBoardAuthConfig(ModelId: "old-model", ExternalConfirmed: true, AccessMode: AccessMode.AcceptEdits, ConfiguredByOwner: true),
            Cards:
            [
                new TaskBoardCardRecord("0123456789abcdef0123456789abcdef", "旧版卡片一", "内容", TaskBoardColumn.Todo, 1, 0,
                    false, false, false, false, false, clock.Current, clock.Current)
            ]);
        var legacyBytes = JsonSerializer.SerializeToUtf8Bytes(legacyBoard, AgentJsonContext.Strict.PersistedBoard);
        File.WriteAllBytes(legacyPath, legacyBytes);

        var notifs = new NotificationCenter(home, clock, TimeZoneInfo.Utc);
        using var board = new HostTaskBoard(home, null, borrowDesk: null, notifs, clock, TimeZoneInfo.Utc, enableReminderTimer: false);

        var snap = board.SnapshotView();
        // 1. Migrated card becomes owner=agent; preauth NOT migrated and notice shown; legacy file untouched!
        var migrated = Assert.Single(snap.Cards);
        Assert.Equal("0123456789abcdef0123456789abcdef", migrated.Id);
        Assert.Equal("agent", migrated.Owner);
        Assert.False(snap.Auth.ConfiguredByOwner);
        Assert.Contains("重新确认预授权", snap.LegacyPreauthResetNotice);
        Assert.Equal(legacyBytes, File.ReadAllBytes(legacyPath));
        Assert.True(File.Exists(Path.Combine(home, TaskBoardEngine.FileName)));

        // 2. Simulate downgrade adding another card to the legacy file -> upgrade detects new card offer!
        var legacyUpdated = legacyBoard with
        {
            Cards =
            [
                .. legacyBoard.Cards,
                new TaskBoardCardRecord("fedcba9876543210fedcba9876543210", "降级新增卡", "", TaskBoardColumn.Todo, 1, 1,
                    false, false, false, false, false, clock.Current, clock.Current)
            ]
        };
        File.WriteAllBytes(legacyPath, JsonSerializer.SerializeToUtf8Bytes(legacyUpdated, AgentJsonContext.Strict.PersistedBoard));

        var afterDowngrade = board.SnapshotView();
        Assert.NotNull(afterDowngrade.LegacyMergeOffer);
        Assert.Equal(1, afterDowngrade.LegacyMergeOffer!.NewCardCount);

        // Merge is idempotent and appends only the new card ID.
        var merged = await board.ExecuteOpAsync(new TaskBoardInput("mergeLegacy", ExpectedBoardRevision: afterDowngrade.BoardRevision));
        Assert.Equal(2, merged.Cards.Length);
        Assert.Null(merged.LegacyMergeOffer);
    }

    [Fact]
    public void A169_CorruptLegacyFile_NeverOverwritten_StartsEmptyWithPathNotice()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        var legacyDir = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(legacyDir);
        var legacyPath = Path.Combine(legacyDir, TaskBoardEngine.FileName);
        const string broken = "{ broken legacy json";
        File.WriteAllText(legacyPath, broken);

        var notifs = new NotificationCenter(home, clock, TimeZoneInfo.Utc);
        using var board = new HostTaskBoard(home, null, borrowDesk: null, notifs, clock, TimeZoneInfo.Utc, enableReminderTimer: false);

        var snap = board.SnapshotView();
        Assert.Empty(snap.Cards);
        Assert.Equal(legacyPath, snap.LegacyCorruptPath);
        Assert.Equal(broken, File.ReadAllText(legacyPath));
    }

    [Fact]
    public async Task A170_A171_WorkbenchUnavailable_UserCardFlows_Evidence_VoidRestore_AndRemindOnceAskOnce()
    {
        var utc = TimeZoneInfo.Utc;
        // 2026-12-31 10:00 UTC
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        var notifs = new NotificationCenter(home, clock, utc);
        notifs.UpdateSettings(new NotificationSettingsPatch(Enabled: true));
        using var board = new HostTaskBoard(home, null, borrowDesk: null, notifs, clock, utc, enableReminderTimer: false);

        // Workbench is unavailable (null borrowDesk) -> StartCard refuses, while create/edit/move-user/remind/done/void all work!
        var snap = board.SnapshotView();
        Assert.False(snap.WorkbenchAvailable);

        // 1. Default owner is "user"; set DateOnly deadline 2027-01-03 (remind 2027-01-02 09:00, ask 2027-01-04 09:00).
        snap = await board.ExecuteOpAsync(new TaskBoardInput(
            Action: "createCard",
            ExpectedBoardRevision: snap.BoardRevision,
            Title: "写发布说明",
            DueDate: "2027-01-03",
            DoneCriteria: "附 release PR 链接"));
        var card = Assert.Single(snap.Cards);
        Assert.Equal("user", card.Owner);
        Assert.Equal("2027-01-03", card.DueDate);
        Assert.Equal("附 release PR 链接", card.DoneCriteria);

        // Pointer parsing & Host lookup for longe://task_card/<cardId> (R-87).
        var parsed = ReferenceParser.ParseUri($"longe://task_card/{card.Id}", ReferenceRegistry.Standard);
        Assert.True(parsed.Ok);
        Assert.Equal("task_card", parsed.Reference!.Kind);
        Assert.NotNull(board.FindCard(card.Id));

        // 2. Non-agent card moved todo -> doing succeeds cleanly with ZERO session and ZERO quota!
        snap = await board.ExecuteOpAsync(new TaskBoardInput(
            Action: "moveCard", ExpectedBoardRevision: snap.BoardRevision,
            CardId: card.Id, ExpectedCardRevision: card.Revision, TargetColumn: "doing"));
        card = Assert.Single(snap.Cards);
        Assert.Equal("doing", card.Column);
        Assert.False(card.HasActiveSession);
        Assert.Equal(0, snap.DoingCount); // Agent quota remains 0!

        // Switching user -> agent without confirmExternalSwitch is refused.
        await Assert.ThrowsAsync<DeskError>(() => board.ExecuteOpAsync(new TaskBoardInput(
            Action: "updateCard", ExpectedBoardRevision: snap.BoardRevision,
            CardId: card.Id, ExpectedCardRevision: card.Revision,
            Title: card.Title, Body: card.Body, Owner: "agent", ConfirmExternalSwitch: false)));

        // 3. Remind once (2027-01-02 09:05 UTC), second tick does not re-remind.
        clock.Current = new DateTimeOffset(2027, 1, 2, 9, 5, 0, TimeSpan.Zero);
        var r1 = await board.EvaluateRemindersAsync();
        Assert.Single(r1);
        Assert.True(r1[0].IsRemind);
        var r1Again = await board.EvaluateRemindersAsync();
        Assert.Empty(r1Again);

        // 4. Ask once (2027-01-04 09:05 UTC) -> enters WaitingInbox, next day does NOT re-ask (dailyAsk=false).
        clock.Current = new DateTimeOffset(2027, 1, 4, 9, 5, 0, TimeSpan.Zero);
        var a1 = await board.EvaluateRemindersAsync();
        Assert.Single(a1);
        Assert.True(a1[0].IsAsk);
        var inboxBoard = board.CollectForWaitingInbox();
        Assert.Single(inboxBoard.OverdueAsks);
        Assert.True(inboxBoard.OverdueAsks[0].IsUnansweredAsk);

        clock.Current = new DateTimeOffset(2027, 1, 5, 9, 5, 0, TimeSpan.Zero);
        Assert.Empty(await board.EvaluateRemindersAsync());

        // 5. Reschedule resets reminder/ask keys -> new deadline 2027-01-08 triggers again!
        snap = board.SnapshotView();
        card = Assert.Single(snap.Cards);
        snap = await board.ExecuteOpAsync(new TaskBoardInput(
            Action: "disposeOverdue", ExpectedBoardRevision: snap.BoardRevision,
            CardId: card.Id, ExpectedCardRevision: card.Revision,
            Disposition: "reschedule", DueDate: "2027-01-08"));
        clock.Current = new DateTimeOffset(2027, 1, 7, 9, 5, 0, TimeSpan.Zero);
        var r2 = await board.EvaluateRemindersAsync();
        Assert.Single(r2);
        Assert.True(r2[0].IsRemind);

        // 6. Void -> hidden from active, restorable to todo; Done records completion evidence.
        snap = board.SnapshotView();
        card = Assert.Single(snap.Cards);
        snap = await board.ExecuteOpAsync(new TaskBoardInput(
            Action: "voidCard", ExpectedBoardRevision: snap.BoardRevision,
            CardId: card.Id, ExpectedCardRevision: card.Revision));
        Assert.True(Assert.Single(snap.Cards).Voided);

        snap = await board.ExecuteOpAsync(new TaskBoardInput(
            Action: "restoreCard", ExpectedBoardRevision: snap.BoardRevision,
            CardId: card.Id, ExpectedCardRevision: snap.Cards[0].Revision));
        card = Assert.Single(snap.Cards);
        Assert.False(card.Voided);
        Assert.Equal("todo", card.Column);

        snap = await board.ExecuteOpAsync(new TaskBoardInput(
            Action: "moveCard", ExpectedBoardRevision: snap.BoardRevision,
            CardId: card.Id, ExpectedCardRevision: card.Revision,
            TargetColumn: "done", EvidencePointers: [$"longe://task_card/{card.Id}"], EvidenceNoEvidence: false));
        var doneCard = Assert.Single(snap.Cards);
        Assert.Equal("done", doneCard.Column);
        Assert.NotNull(doneCard.CompletionEvidence);
        Assert.False(doneCard.CompletionEvidence!.NoEvidence);
        Assert.Contains($"longe://task_card/{card.Id}", doneCard.CompletionEvidence.Pointers);
    }

    [Fact]
    public async Task A172_HttpRoutes_EnforceTrustedUiAndServeStaticAssets()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        var services = new BuiltinServices(home);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services);
        await center.StartAsync();
        await using var health = new StorageHealth(home);
        var settings = new ShellSettings(home);
        var rail = new RailSettings(home);
        await using var terminals = new TerminalHub([]);
        await using var cleaner = new StorageCleaner(home, health, settings, () => services.WorkbenchStore, () => null, () => [], enableAutoTimer: false);
        var rearview = new RearviewLedger(home, health, clock);
        var remoteStore = new RemoteAccessStore(home, clock, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, clock);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        var access = new LocalAccess(home, clock);
        var notifs = new NotificationCenter(home, clock, TimeZoneInfo.Utc, health);
        using var hostBoard = new HostTaskBoard(home, health, services.BorrowWorkbenchDesk, notifs, clock, TimeZoneInfo.Utc, enableReminderTimer: false);

        await using var app = LocalServer.Create(access, 0, health);
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview,
            remoteStore, remoteTunnel, teams, borrowDesk: services.BorrowWorkbenchDesk,
            hostTaskBoard: hostBoard, notifications: notifs);

        await app.StartAsync();
        try
        {
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(addr) };

            var ticket = access.Issue()!;
            using var exReq = new HttpRequestMessage(HttpMethod.Post, "/api/session")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { ticket }), Encoding.UTF8, "application/json")
            };
            exReq.Headers.Add("X-Longe-Client", "ui");
            exReq.Headers.Add("Origin", addr);
            using var exDoc = JsonDocument.Parse(await (await http.SendAsync(exReq)).Content.ReadAsStringAsync());
            var uiToken = exDoc.RootElement.GetProperty("session").GetString()!;

            // Non-UI caller rejected 403 on /api/taskboard.
            var ownerKey = File.ReadAllText(Path.Combine(home, "owner.key")).Trim();
            using var lgReq = new HttpRequestMessage(HttpMethod.Get, "/api/taskboard");
            lgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
            lgReq.Headers.Add("X-Longe-Client", "lg");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(lgReq)).StatusCode);

            // Trusted UI GET /api/taskboard & POST /api/taskboard/op work; /api/taskboard/auth rejects when workbench unavailable.
            using var getReq = new HttpRequestMessage(HttpMethod.Get, "/api/taskboard");
            getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            getReq.Headers.Add("X-Longe-Client", "ui");
            var getResp = await http.SendAsync(getReq);
            Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
            using var getDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
            var boardRev = getDoc.RootElement.GetProperty("boardRevision").GetInt64();

            using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/taskboard/op")
            {
                Content = new StringContent(JsonSerializer.Serialize(new TaskBoardInput("createCard", ExpectedBoardRevision: boardRev, Title: "宿主卡片"),
                    HostJsonContext.Strict.TaskBoardInput), Encoding.UTF8, "application/json")
            };
            createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            createReq.Headers.Add("X-Longe-Client", "ui");
            createReq.Headers.Add("Origin", addr);
            var createResp = await http.SendAsync(createReq);
            Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);

            using var authReq = new HttpRequestMessage(HttpMethod.Post, "/api/taskboard/auth")
            {
                Content = new StringContent(JsonSerializer.Serialize(new TaskBoardAuthInput(boardRev + 1, "m1"),
                    HostJsonContext.Strict.TaskBoardAuthInput), Encoding.UTF8, "application/json")
            };
            authReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            authReq.Headers.Add("X-Longe-Client", "ui");
            authReq.Headers.Add("Origin", addr);
            Assert.Equal(HttpStatusCode.Conflict, (await http.SendAsync(authReq)).StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/taskboard.js")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/taskboard.css")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
            await runtime.DisposeAsync();
        }
    }
}
