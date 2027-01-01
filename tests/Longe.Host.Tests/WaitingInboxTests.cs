using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// Host R-98 · S-93..S-95 · A-164..A-168 · D-122 · #379.
// Read-only Waiting Inbox (「等你拍板」) aggregation, access boundary, deduplication, sorting,
// degraded-source isolation, zero persistence, zero approve actions, and already-handled checks.
//
// route: GET /api/inbox
// route: POST /api/inbox/ack-expired
// route: POST /api/inbox/check
// route: GET /inbox.js
// route: GET /inbox.css
public sealed class WaitingInboxTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-inbox-test-" + Guid.NewGuid().ToString("N")[..12]);

    public WaitingInboxTests()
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
    public void A164_Aggregator_DeduplicatesBoardAnomaly_CollapsesReview_AndSortsExpiringFirst()
    {
        var nowMs = 1_700_000_000_000L;
        var entries = new WaitingInboxAggregator.RawEntry[]
        {
            // Unanswered overdue ask -> must sort to the bottom regardless of age.
            new(new WaitingInboxItem("board:overdue:c1", "board_overdue_ask", "已过期限待处置", "任务看板 · 旧卡", "taskboard",
                nowMs - 500_000, null, "taskboard_card", "c1", IsUnansweredAsk: true), WaitingItemKind.BoardOverdueAsk),
            // Normal waiting item (oldest).
            new(new WaitingInboxItem("wiring:r1", "wiring_reconfirm", "接线待重确认", "工作台 → 拾页", "wiring",
                nowMs - 300_000, null, "wiring", "iface1"), WaitingItemKind.WiringReconfirm),
            // Expiring later.
            new(new WaitingInboxItem("session:s2:w2", "session_approval", "操作批准", "会话二", "workbench",
                nowMs - 10_000, nowMs + 600_000, "session", "s2"), WaitingItemKind.SessionApproval),
            // Expiring sooner -> MUST be first!
            new(new WaitingInboxItem("session:s1:w1", "session_question", "会话提问", "会话一", "workbench",
                nowMs - 5_000, nowMs + 120_000, "session", "s1"), WaitingItemKind.SessionQuestion),
            // Board anomaly overlapping with s1 active wait -> MUST be deduplicated out.
            new(new WaitingInboxItem("board:anomaly:c2", "board_anomaly", "看板异常待处理", "任务看板 · 卡二", "taskboard",
                nowMs - 60_000, null, "taskboard_card", "c2", SubId: "s1"), WaitingItemKind.BoardAnomaly, HasMatchingSessionWait: true),
            // Independent board anomaly -> MUST be kept.
            new(new WaitingInboxItem("board:anomaly:c3", "board_anomaly", "看板异常待处理", "任务看板 · 卡三", "taskboard",
                nowMs - 200_000, null, "taskboard_card", "c3"), WaitingItemKind.BoardAnomaly, HasMatchingSessionWait: false),
        };

        var snap = WaitingInboxAggregator.Build(entries, reviewCardCount: 4, reviewOverdueCount: 1, earliestReviewSinceMs: nowMs - 100_000, [], nowMs);

        Assert.False(snap.HasApproveAction);
        // 5 entries kept (c2 deduped) + 1 collapsed review summary row = 6 items total.
        Assert.Equal(6, snap.TotalCount);
        Assert.Equal("session:s1:w1", snap.Items[0].Id);
        Assert.Equal("session:s2:w2", snap.Items[1].Id);
        Assert.Equal("wiring:r1", snap.Items[2].Id);
        Assert.Equal("board:anomaly:c3", snap.Items[3].Id);
        Assert.Equal("board:review-summary", snap.Items[4].Id);
        Assert.Equal(4, snap.Items[4].Count);
        Assert.Equal(1, snap.Items[4].OverdueCount);
        Assert.Equal("board:overdue:c1", snap.Items[5].Id);
        Assert.DoesNotContain(snap.Items, i => i.Id == "board:anomaly:c2");
    }

    [Fact]
    public async Task A165_HttpBoundary_RejectsUntrustedCaller_PersistsNothing_AndDetectsAlreadyHandled()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        var filesBefore = Directory.GetFiles(home, "*", SearchOption.AllDirectories).OrderBy(x => x).ToArray();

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

        await using var app = LocalServer.Create(access, 0, health);
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview,
            remoteStore, remoteTunnel, teams, borrowDesk: services.BorrowWorkbenchDesk);

        await app.StartAsync();
        try
        {
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(addr) };

            // Exchange a valid UI session token.
            var ticket = access.Issue()!;
            using var exReq = new HttpRequestMessage(HttpMethod.Post, "/api/session")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { ticket }), Encoding.UTF8, "application/json")
            };
            exReq.Headers.Add("X-Longe-Client", "ui");
            exReq.Headers.Add("Origin", addr);
            var exResp = await http.SendAsync(exReq);
            Assert.Equal(HttpStatusCode.OK, exResp.StatusCode);
            using var exDoc = JsonDocument.Parse(await exResp.Content.ReadAsStringAsync());
            var uiToken = exDoc.RootElement.GetProperty("session").GetString()!;

            // 1a. UI session token without X-Longe-Client: ui is rejected at auth middleware (401).
            using var missingHeaderReq = new HttpRequestMessage(HttpMethod.Get, "/api/inbox");
            missingHeaderReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(missingHeaderReq)).StatusCode);

            // 1b. Owner lg key with X-Longe-Client: lg passes auth middleware and is rejected by route (403).
            var ownerKey = File.ReadAllText(Path.Combine(home, "owner.key")).Trim();
            using var nonUiReq = new HttpRequestMessage(HttpMethod.Get, "/api/inbox");
            nonUiReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
            nonUiReq.Headers.Add("X-Longe-Client", "lg");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(nonUiReq)).StatusCode);

            // 2. Trusted UI call returns clean read-only snapshot with hasApproveAction=false.
            using var uiReq = new HttpRequestMessage(HttpMethod.Get, "/api/inbox");
            uiReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            uiReq.Headers.Add("X-Longe-Client", "ui");
            var uiResp = await http.SendAsync(uiReq);
            Assert.Equal(HttpStatusCode.OK, uiResp.StatusCode);
            var snap = JsonSerializer.Deserialize<WaitingInboxSnapshot>(await uiResp.Content.ReadAsStringAsync(), HostJsonContext.Strict.WaitingInboxSnapshot)!;
            Assert.False(snap.HasApproveAction);
            Assert.Empty(snap.Items);

            // 3. Static assets /inbox.js and /inbox.css served cleanly.
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/inbox.js")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/inbox.css")).StatusCode);

            // 4. Checking an already-handled item returns alreadyHandled=true ("已经办过了").
            using var checkReq = new HttpRequestMessage(HttpMethod.Post, "/api/inbox/check")
            {
                Content = new StringContent(JsonSerializer.Serialize(new WaitingInboxCheckInput("session:gone:1"), HostJsonContext.Strict.WaitingInboxCheckInput),
                    Encoding.UTF8, "application/json")
            };
            checkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            checkReq.Headers.Add("X-Longe-Client", "ui");
            checkReq.Headers.Add("Origin", addr);
            var checkResp = await http.SendAsync(checkReq);
            Assert.Equal(HttpStatusCode.OK, checkResp.StatusCode);
            var check = JsonSerializer.Deserialize<WaitingInboxCheckResult>(await checkResp.Content.ReadAsStringAsync(), HostJsonContext.Strict.WaitingInboxCheckResult)!;
            Assert.False(check.StillPending);
            Assert.True(check.AlreadyHandled);
            Assert.Equal("已经办过了", check.Message);

            // 5. Ack-expired succeeds cleanly and never approves anything.
            using var ackReq = new HttpRequestMessage(HttpMethod.Post, "/api/inbox/ack-expired")
            {
                Content = new StringContent(JsonSerializer.Serialize(new WaitingInboxAckInput("0123456789abcdef0123456789abcdef"), HostJsonContext.Strict.WaitingInboxAckInput),
                    Encoding.UTF8, "application/json")
            };
            ackReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            ackReq.Headers.Add("X-Longe-Client", "ui");
            ackReq.Headers.Add("Origin", addr);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ackReq)).StatusCode);

            // 6. Zero inbox file ever persisted to disk!
            var inboxFiles = Directory.GetFiles(home, "*inbox*", SearchOption.AllDirectories);
            Assert.Empty(inboxFiles);
        }
        finally
        {
            await app.StopAsync();
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task A167_CorruptSource_DegradesIsolatedWithoutModifyingFileOrBlockingOtherSources()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        var corruptLedgerPath = Path.Combine(home, "external-publish-ledger.json");
        const string brokenContent = "{ broken json not valid";
        File.WriteAllText(corruptLedgerPath, brokenContent);

        var services = new BuiltinServices(home);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services);
        await center.StartAsync();
        try
        {
            var boardSnap = new WaitingBoardSnapshot(
                Readable: true,
                DegradedReason: null,
                Anomalies: [new WaitingBoardAnomalyItem("card-1", "修测试", null, clock.Current.ToUnixTimeMilliseconds() - 60_000, "FAILED")],
                ReviewCount: 2,
                ReviewOverdueCount: 0,
                EarliestReviewSinceMs: clock.Current.ToUnixTimeMilliseconds() - 30_000,
                OverdueAsks: []);

            var snap = WaitingInboxRoutes.BuildSnapshot(
                center,
                borrowDesk: null,
                events: null,
                hostBoardSource: () => boardSnap,
                clock: clock);

            // Publish source reported degraded; board items still present!
            Assert.Contains(snap.DegradedSources, d => d.SourceId == "publish");
            Assert.Equal(2, snap.TotalCount); // 1 anomaly + 1 collapsed review summary
            // Broken file MUST remain untouched byte-for-byte!
            Assert.Equal(brokenContent, File.ReadAllText(corruptLedgerPath));
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }
}
