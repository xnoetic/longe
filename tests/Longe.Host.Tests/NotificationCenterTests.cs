using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.Terminal;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// Host R-62, R-99 · A-173 · D-122 · #380.
// Global system notification budget (3/day), quiet hours (22:00-09:00), no-title default,
// user-send immediate with 10m dedup, OS denial recording, HTTP routes, and ShellPipe notify.send.
//
// route: GET /api/notifications/settings
// route: POST /api/notifications/settings
// route: GET /api/notifications/poll
// route: GET /notifications.js
// pipe-verb: host->shell notify.send
public sealed class NotificationCenterTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-notif-test-" + Guid.NewGuid().ToString("N")[..12]);

    public NotificationCenterTests()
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
    public async Task A173_GlobalBudget_QuietHours_NoTitleDefault_AndUserSendDedup()
    {
        var utc = TimeZoneInfo.Utc;
        // 10:00 UTC (non-quiet)
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
        var center = new NotificationCenter(home, clock, utc);

        // 1. Default off -> emits nothing.
        Assert.False(center.ReadSettings().Enabled);
        Assert.False(center.ReadSettings().ShowTitles);
        Assert.Null(await center.NotifyBatchAsync([(NotificationKind.Remind, "机密任务标题")]));

        // Enable notifications (showTitles stays false).
        center.UpdateSettings(new NotificationSettingsPatch(Enabled: true));
        var sentPipe = new List<DispatchedNotification>();
        center.BindShellSender((n, _) => { sentPipe.Add(n); return Task.FromResult<string?>("granted"); });

        // 2. First notification merges 2 items at same instant, omits title, hasApproveButton=false.
        var n1 = await center.NotifyBatchAsync([
            (NotificationKind.Remind, "绝密任务一"),
            (NotificationKind.Ask, "绝密任务二")
        ]);
        Assert.NotNull(n1);
        Assert.False(n1!.HasApproveButton);
        Assert.DoesNotContain("绝密", n1.Body);
        Assert.Equal("有 2 件事等你拍板", n1.Body);
        Assert.Equal("granted", center.ReadSettings().SystemPermissionState);

        // 3. Two more budgeted notifications consume budget 2/3 and 3/3; 4th is dropped to inbox-only!
        Assert.NotNull(await center.NotifyBatchAsync([(NotificationKind.Proposal, "呈报1")]));
        Assert.NotNull(await center.NotifyBatchAsync([(NotificationKind.Proposal, "呈报2")]));
        Assert.Null(await center.NotifyBatchAsync([(NotificationKind.Remind, "第4条超额")]));
        Assert.Equal(3, center.ReadSettings().DailyBudgetUsed);

        // 4. User-send approval bypasses 3/day cap immediately, then deduplicates within 10 minutes!
        var u1 = await center.NotifyBatchAsync([(NotificationKind.UserSendApproval, "用户发出的审批")]);
        Assert.NotNull(u1);
        clock.Current = clock.Current.AddMinutes(5);
        Assert.Null(await center.NotifyBatchAsync([(NotificationKind.UserSendApproval, "5分钟内不重复")]));
        clock.Current = clock.Current.AddMinutes(6); // >10m
        Assert.NotNull(await center.NotifyBatchAsync([(NotificationKind.UserSendApproval, "超过10分钟再次通知")]));

        // 5. Quiet hours (23:00 UTC) defers budgeted notifications until 09:00 next morning, merged into 1!
        clock.Current = new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero);
        Assert.Null(await center.NotifyBatchAsync([(NotificationKind.Remind, "夜间提醒一")]));
        Assert.Null(await center.NotifyBatchAsync([(NotificationKind.Proposal, "夜间呈报二")]));

        clock.Current = new DateTimeOffset(2027, 1, 1, 9, 1, 0, TimeSpan.Zero);
        center.UpdateSettings(new NotificationSettingsPatch(ShowTitles: true));
        var morning = await center.FlushDeferredMorningAsync();
        Assert.NotNull(morning);
        Assert.Equal(2, morning!.Count);
        Assert.Contains("夜间提醒一", morning.Body); // showTitles=true includes title!
    }

    [Fact]
    public async Task A173_NotificationHttpRoutes_AndMultiTabPollConsume()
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

            // Enable via POST /api/notifications/settings
            using var patchReq = new HttpRequestMessage(HttpMethod.Post, "/api/notifications/settings")
            {
                Content = new StringContent(JsonSerializer.Serialize(new NotificationSettingsPatch(Enabled: true),
                    HostJsonContext.Strict.NotificationSettingsPatch), Encoding.UTF8, "application/json")
            };
            patchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            patchReq.Headers.Add("X-Longe-Client", "ui");
            patchReq.Headers.Add("Origin", addr);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(patchReq)).StatusCode);

            await notifs.NotifyBatchAsync([(NotificationKind.Remind, "测试提醒")]);

            // Leader tab consumes via GET /api/notifications/poll?consume=1; second tab sees empty pendingDelivery!
            using var poll1Req = new HttpRequestMessage(HttpMethod.Get, "/api/notifications/poll?consume=1");
            poll1Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            poll1Req.Headers.Add("X-Longe-Client", "ui");
            var poll1 = JsonSerializer.Deserialize<NotificationPollView>(
                await (await http.SendAsync(poll1Req)).Content.ReadAsStringAsync(), HostJsonContext.Strict.NotificationPollView)!;
            Assert.Single(poll1.PendingDelivery);

            using var poll2Req = new HttpRequestMessage(HttpMethod.Get, "/api/notifications/poll?consume=1");
            poll2Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            poll2Req.Headers.Add("X-Longe-Client", "ui");
            var poll2 = JsonSerializer.Deserialize<NotificationPollView>(
                await (await http.SendAsync(poll2Req)).Content.ReadAsStringAsync(), HostJsonContext.Strict.NotificationPollView)!;
            Assert.Empty(poll2.PendingDelivery);

            // GET /api/notifications/settings & /notifications.js
            using var getSetReq = new HttpRequestMessage(HttpMethod.Get, "/api/notifications/settings");
            getSetReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            getSetReq.Headers.Add("X-Longe-Client", "ui");
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(getSetReq)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/notifications.js")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
            await runtime.DisposeAsync();
        }
    }
}
