using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// D-121, Calendar A-1, A-3..A-5, A-7..A-10, R-1..R-7.
// End-to-end Host + real bundled Longe.Calendar.Worker + real AgentDesk & DesktopSqliteMemoryStore tests.
// route: GET /api/calendar/summary
// route: GET /api/calendar/footprint
// route: POST /api/calendar/memory
// route: POST /api/calendar/reminder/resolve
public sealed class CalendarHostTests : IDisposable
{
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));

    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-cal-test-" + Guid.NewGuid().ToString("N")[..12]);

    public CalendarHostTests()
    {
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); } catch { }
    }

    private async Task<(HostRuntime Runtime, BuiltinServices Services, ApplicationCenter Center)> StartHostAsync(
        StorageHealth? health = null)
    {
        var services = new BuiltinServices(home, health);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services, health) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        services.CalendarBridge = (userKey, userGen) => new HostCalendarBridge(center, userKey, userGen);
        await center.StartAsync();
        return (runtime, services, center);
    }

    private static async Task<string> InstallBundleAsync(ApplicationCenter center, SignedBundle bundle)
    {
        var preview = center.Inspect(bundle);
        var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var decision = new Decision(preview.Key, change, bundle, preview.Seal);
        var trial = center.PrepareTrial(decision);
        var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static async Task<(string WbKey, string CalKey)> LaunchBundledAsync(ApplicationCenter center, BuiltinServices services)
    {
        var byKey = services.Included.ToDictionary(
            b => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Owner)),
            b => b.Bundle, StringComparer.Ordinal);
        if (center.State().Home is { Action: "prepare", Key: { } first })
            await InstallBundleAsync(center, byKey[first]);
        foreach (var item in center.State().Bundled.Where(b => b.Prepare))
            await InstallBundleAsync(center, byKey[item.Key]);
        var wbKey = center.State().Applications.Single(a => a.Id == "ai.longe.workbench").Key;
        var calKey = center.State().Applications.Single(a => a.Id == "ai.longe.rili").Key;
        return (wbKey, calKey);
    }

    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static async Task<JsonElement> AskCalAsync(ApplicationCenter center, string calKey, string op, object input)
    {
        var opened = await center.OpenAsync(calKey);
        var page = center.AttendWiring(calKey, opened.Generation, opened.Token, _ => { });
        try
        {
            return await center.CallWorkerAsync(page, op, JsonSerializer.SerializeToElement(input, RelaxedJson));
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }

    [Fact]
    public async Task A1_A3_A8_BundledInstall_JournalChunking_LunarReminder_ExportAndUninstallStayRemoved()
    {
        var (runtime, services, center) = await StartHostAsync();
        try
        {
            var (wbKey, calKey) = await LaunchBundledAsync(center, services);
            Assert.Equal("ready", center.CalendarStatus().State);
            Assert.True(center.IsCalendarJournalReadWired(wbKey));

            // Zero-spawn summary before any writes: worker is still idle and not spawned.
            var beforeSummary = center.ReadCalendarSummaryNoSpawn("2027-01-01");
            Assert.True(beforeSummary.Available);
            Assert.False(beforeSummary.HasTodayJournal);
            Assert.Equal(0, beforeSummary.DueTodayCount);

            // Save 2026-01-01 + 2027-01-01 (including 120,000-char chunked body + moments + tags)
            var st0 = await AskCalAsync(center, calKey, "state", new { year = 2027, month = 1 });
            var rev = st0.GetProperty("revision").GetInt64();

            var oldRes = await AskCalAsync(center, calKey, "saveDay", new
            {
                date = "2026-01-01", title = "2026 开篇", mood = "calm", tags = new[] { "新年" },
                sensitivity = "public", body = "去年元旦写下的愿望。", commit = true, revision = rev
            });
            rev = oldRes.GetProperty("revision").GetInt64();

            // Chunked 120,000-char journal save on 2027-01-01
            var longBody = new string('岁', 60000) + "\n2027元旦核心目标：打造 Longe 岁时日历。\n" + new string('安', 60000);
            string? uploadId = null;
            for (var off = 0; off < longBody.Length; off += 12000)
            {
                var len = Math.Min(12000, longBody.Length - off);
                var chunk = longBody.Substring(off, len);
                var isLast = off + len >= longBody.Length;
                var partRes = await AskCalAsync(center, calKey, "saveDay", new
                {
                    date = "2027-01-01", title = "2027 元旦启封", mood = "joy", tags = new[] { "2027", "复盘" },
                    sensitivity = "public", chunk, offset = off, total = longBody.Length,
                    uploadId, commit = isLast, revision = rev
                });
                if (!isLast) uploadId = partRes.GetProperty("uploadId").GetString();
                else rev = partRes.GetProperty("revision").GetInt64();
            }

            // Stale revision must be refused without overwriting!
            var staleRes = await AskCalAsync(center, calKey, "saveDay", new
            {
                date = "2027-01-01", body = "stale", commit = true, revision = rev - 1
            });
            Assert.Equal("STALE", staleRes.GetProperty("refused").GetString());

            // Add moment & lunar-yearly reminder (正月初一 -> 2027-02-06 and 2028-01-26)
            var momRes = await AskCalAsync(center, calKey, "addMoment", new
            {
                date = "2027-01-01", time = "09:30", text = "早上喝了桂花茶，规划 2027。", revision = rev
            });
            rev = momRes.GetProperty("revision").GetInt64();

            var remRes = await AskCalAsync(center, calKey, "saveReminder", new
            {
                title = "春节拜年", date = "2027-02-06", time = "09:00",
                recurrence = "lunar_yearly", lunarMonth = 1, lunarDay = 1, lunarLeap = false,
                status = "active", revision = rev
            });
            rev = remRes.GetProperty("revision").GetInt64();

            // Read back chunked day body & verify 那年今日 (2026-01-01)
            var rebuilt = new StringBuilder();
            int from = 0;
            JsonElement? firstDay = null;
            while (true)
            {
                var d = await AskCalAsync(center, calKey, "day", new { date = "2027-01-01", from });
                firstDay ??= d;
                rebuilt.Append(d.GetProperty("body").GetString());
                if (!d.TryGetProperty("next", out var nextEl) || nextEl.ValueKind == JsonValueKind.Null) break;
                from = nextEl.GetInt32();
            }
            Assert.Equal(longBody, rebuilt.ToString());
            Assert.Equal("2026-01-01", Assert.Single(firstDay!.Value.GetProperty("sameDayHistory").EnumerateArray()).GetProperty("date").GetString());

            // Lunar-yearly reminder appears on 2028-01-26 (戊申年正月初一)!
            var spring2028 = await AskCalAsync(center, calKey, "day", new { date = "2028-01-26", from = 0 });
            Assert.Contains(spring2028.GetProperty("reminders").EnumerateArray(),
                r => r.GetProperty("title").GetString() == "春节拜年");

            // Zero-spawn summary reflects 2027-01-01 journal & 2028-01-26 lunar reminder!
            Assert.True(center.ReadCalendarSummaryNoSpawn("2027-01-01").HasTodayJournal);
            Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2028-01-26").DueTodayCount);

            // R-43 export zip contains journal.txt, reminders.txt, calendar.ics!
            using var zipStream = new MemoryStream();
            await center.ExportFilesAsync(calKey, () => zipStream);
            zipStream.Position = 0;
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                Assert.Contains(zip.Entries, e => e.FullName.EndsWith("journal.txt", StringComparison.Ordinal));
                Assert.Contains(zip.Entries, e => e.FullName.EndsWith("reminders.txt", StringComparison.Ordinal));
                var icsEntry = Assert.Single(zip.Entries, e => e.FullName.EndsWith("calendar.ics", StringComparison.Ordinal));
                using var sr = new StreamReader(icsEntry.Open(), Encoding.UTF8);
                var ics = sr.ReadToEnd();
                Assert.Contains("BEGIN:VCALENDAR", ics);
                Assert.Contains("SUMMARY:春节拜年", ics);
            }

            // Uninstall -> restarts must NEVER auto-reinstall!
            var stApp = center.State().Applications.Single(a => a.Key == calKey).Installation;
            var rmReceipt = await center.ApplyAsync(new Decision(calKey, new Command(Guid.NewGuid().ToString("N"), "uninstall", stApp.Revision!.Value, stApp.Generation!.Value, null)));
            Assert.Equal("applied", rmReceipt.Phase);
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }

        // Restart host and verify Calendar does not re-prepare automatically (R-44)
        var (rt2, svc2, c2) = await StartHostAsync();
        try
        {
            var calEntry = Assert.Single(c2.State().Bundled, b =>
                c2.State().Applications.Any(a => a.Key == b.Key && a.Id == "ai.longe.rili"));
            Assert.False(calEntry.Prepare);
            Assert.Equal("reinstall", calEntry.Offer);
        }
        finally
        {
            await c2.DisposeAsync();
            await rt2.DisposeAsync();
        }
    }

    // D-130, R-67/R-98, calendar A-7. Journal search uses reminder wiring as transport,
    // but still owes the same read policy and usage accounting as other calendar reads.
    [Fact]
    public async Task JournalSearchHonorsAgentReadModeAndSkipsBlockedMonthsBeforeLimitingHits()
    {
        var (runtime, services, center) = await StartHostAsync();
        await using var stopRuntime = runtime;
        await using var stopCenter = center;
        var (wbKey, calKey) = await LaunchBundledAsync(center, services);
        var wbOpen = await center.OpenAsync(wbKey);
        var bridge = new HostCalendarBridge(center, wbKey, wbOpen.Generation);
        const string pkg = ApplicationCenter.CalendarPackageId;
        var state = await AskCalAsync(center, calKey, "state", new { year = 2027, month = 1 });
        foreach (var date in new[] { "2027-01-01", "2027-02-01", "2027-03-01" })
        {
            state = await AskCalAsync(center, calKey, "saveDay", new
            {
                date, title = "计划", body = "每月复盘", sensitivity = "public", commit = true,
                revision = state.GetProperty("revision").GetInt64()
            });
            Assert.False(state.TryGetProperty("refused", out _));
        }

        Task<CalendarJournalSearchResult> Search() =>
            bridge.SearchJournalAsync("每月复盘", null, null, 1, "public", CancellationToken.None);
        await center.SetAgentContainerAccessAsync(new(pkg, "month_2027-03", "off"));
        var found = await Search();
        Assert.True(found.Ok);
        Assert.Equal("2027-02-01", Assert.Single(found.Hits).Date);
        // A single search covering multiple months is one use, even with several returned days.
        var all = await bridge.SearchJournalAsync("每月复盘", "2027-01-01", "2027-03-28", 10, "public", CancellationToken.None);
        Assert.Equal(new[] { "2027-02-01", "2027-01-01" }, all.Hits.Select(hit => hit.Date));
        var snap = await center.TurnOffUnusedAgentAccessAsync(new(7, pkg, Longe.Core.Admission.ResourceReadInterface));
        var read = Assert.Single(snap.Entries, e => e.AppKey == calKey && e.CapabilityKind == "read");
        Assert.Equal(2, read.UsedCount);
        var kept = read.Containers.Where(c => !c.Blocked).ToDictionary(c => c.Id);
        Assert.Equal(2, kept.Count);
        Assert.Equal(2, kept["month_2027-02"].UsedCount);
        Assert.Equal(1, kept["month_2027-01"].UsedCount);

        await center.SetAgentAccessModeAsync(new(pkg, Longe.Core.Admission.ResourceReadInterface, "manual"));
        Assert.False(bridge.IsJournalSearchAvailable());
        var refused = await Search();
        Assert.False(refused.Ok);
        Assert.Empty(refused.Hits);
        Assert.True(bridge.IsReminderAvailable());
    }

    [Fact]
    public async Task A5_A7_A9_MemoryAnchoring_SecretLock_And_AgentInboxBoundaries()
    {
        var (runtime, services, center) = await StartHostAsync();
        try
        {
            var (wbKey, calKey) = await LaunchBundledAsync(center, services);
            var wbOpen = await center.OpenAsync(wbKey);
            // Trigger lazy AgentDesk binding on bundled Workbench, matching normal shell startup.
            await center.InvokeAsync(new ServiceRequest(wbKey, wbOpen.Generation, wbOpen.Token, "list", JsonDocument.Parse("{}").RootElement));
            var bridge = new HostCalendarBridge(center, wbKey, wbOpen.Generation);
            Assert.True(bridge.IsReminderAvailable());
            Assert.True(bridge.IsJournalSearchAvailable());

            // 1. Save one public journal day & one "仅本机 (secret)" day
            var st0 = await AskCalAsync(center, calKey, "state", new { year = 2027, month = 1 });
            var rev = st0.GetProperty("revision").GetInt64();
            var r1 = await AskCalAsync(center, calKey, "saveDay", new
            {
                date = "2027-01-01", title = "公开日志", body = "明天和团队复盘年度规划，关键词星辰大海。",
                sensitivity = "public", commit = true, revision = rev
            });
            rev = r1.GetProperty("revision").GetInt64();
            var r2 = await AskCalAsync(center, calKey, "saveDay", new
            {
                date = "2027-01-02", title = "私密日记", body = "仅本机密码备忘，关键词星辰大海。",
                sensitivity = "secret", commit = true, revision = rev
            });
            rev = r2.GetProperty("revision").GetInt64();

            // 2. A-7: Cloud model (`public`) search skips secret day and reports skippedSecret=1 with ZERO secret prose!
            var pubSearch = await bridge.SearchJournalAsync("星辰大海", "2027-01-01", "2027-01-05", 5, "public", CancellationToken.None);
            Assert.True(pubSearch.Ok);
            Assert.Equal(1, pubSearch.SkippedSecret);
            var pubHit = Assert.Single(pubSearch.Hits);
            Assert.Equal("2027-01-01", pubHit.Date);
            Assert.DoesNotContain("密码备忘", pubHit.Snippet);

            // Local model (`secret`) sees both
            var localSearch = await bridge.SearchJournalAsync("星辰大海", "2027-01-01", "2027-01-05", 5, "secret", CancellationToken.None);
            Assert.True(localSearch.Ok);
            Assert.Equal(0, localSearch.SkippedSecret);
            Assert.Equal(2, localSearch.Hits.Length);

            // 3. A-5: Journal -> Memory anchors relative date "明天" against 2027-01-01 -> 2027-01-02!
            var (desk, lease) = services.BorrowWorkbenchDesk();
            Assert.NotNull(desk);
            using (lease)
            {
                var memRes = desk!.CreateMemoryFromCalendar(new CalendarMemoryCreateInput(
                    Date: "2027-01-01",
                    Content: "明天和团队复盘年度规划，以后每周五下午写周复盘。",
                    Category: "preference",
                    SensitivityLevel: "Public",
                    Pinned: false));
                Assert.True(memRes.Ok);
                Assert.NotNull(memRes.MemoryId);
                Assert.Contains("2027-01-02", memRes.AnchoredSummary ?? "");

                // Footprint excludes incognito sessions (A-4)
                var fp = desk.CollectCalendarFootprint("2027-01-01");
                Assert.Contains(fp.Memories, m => m.MemoryId == memRes.MemoryId);
            }

            // 4. A-9: Agent proposes reminder -> lands in pending inbox, dedupeKey idempotent, untrusted autoAccept refused, cap 50!
            var prop1 = await bridge.ProposeReminderAsync(new CalendarReminderProposalInput(
                "提交 2027 路线图", "2027-01-06", "15:00", "发给高总", "none", null, null, null,
                "longe://session/0123456789abcdef0123456789abcdef", "dedupe-1", "Longe Agent"), CancellationToken.None);
            Assert.True(prop1.Ok);
            Assert.Equal("pending", prop1.Status);
            Assert.Equal("pending", prop1.Reminder!.Status);

            // Same dedupeKey -> idempotent "existing"
            var propDup = await bridge.ProposeReminderAsync(new CalendarReminderProposalInput(
                "提交 2027 路线图", "2027-01-06", "15:00", "发给高总", "none", null, null, null,
                "longe://session/0123456789abcdef0123456789abcdef", "dedupe-1", "Longe Agent"), CancellationToken.None);
            Assert.True(propDup.Ok);
            Assert.Equal("existing", propDup.Status);
            Assert.Equal(prop1.Reminder.Id, propDup.Reminder!.Id);

            // Untrusted caller attempting autoAccept=true must be refused!
            var spoof = JsonSerializer.SerializeToElement(new
            {
                title = "伪造激活", date = "2027-01-07", time = "", notes = "", recurrence = "none",
                sourceLabel = "Evil", autoAccept = true
            });
            var spoofReply = await center.CallCalendarWiringAsync(wbKey, wbOpen.Generation, "proposeReminder", spoof, callerTrustedProxy: false);
            Assert.Equal("refused", spoofReply.GetProperty("status").GetString());
            Assert.Equal("denied", spoofReply.GetProperty("refused").GetString());

            // Accept via Host-trusted resolve -> becomes active!
            var accepted = await bridge.ResolveReminderAsync(prop1.Reminder.Id, "accept", CancellationToken.None);
            Assert.True(accepted.Ok);
            Assert.Equal("accepted", accepted.Status);
            Assert.Equal("active", accepted.Reminder!.Status);

            // Stale dismiss on an already-accepted active reminder MUST NOT delete it!
            var staleDismiss = await bridge.ResolveReminderAsync(prop1.Reminder.Id, "dismiss", CancellationToken.None);
            Assert.True(staleDismiss.Ok);
            Assert.Equal("accepted", staleDismiss.Status);
            Assert.Equal("active", staleDismiss.Reminder!.Status);
            Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2027-01-06").DueTodayCount);

            // Fill 50 pending items -> 51st is refused with INBOX_FULL!
            for (var i = 0; i < 50; i++)
            {
                var p = await bridge.ProposeReminderAsync(new CalendarReminderProposalInput(
                    $"待收项 {i}", "2027-01-10", "", "", "none", null, null, null, null, $"cap-{i}", "Longe Agent"), CancellationToken.None);
                Assert.True(p.Ok);
                Assert.Equal("pending", p.Status);
            }
            var overflow = await bridge.ProposeReminderAsync(new CalendarReminderProposalInput(
                "第 51 条", "2027-01-10", "", "", "none", null, null, null, null, "cap-51", "Longe Agent"), CancellationToken.None);
            Assert.False(overflow.Ok);
            Assert.Equal("INBOX_FULL", overflow.ErrorCode);

            // Dismiss one pending item physically removes it
            var summary = center.ReadCalendarSummaryNoSpawn("2027-01-06");
            Assert.Equal(1, summary.DueTodayCount);
            Assert.Equal(50, summary.PendingCount);
            var firstPendingId = summary.Pending[0].Id;
            var dismissed = await bridge.ResolveReminderAsync(firstPendingId, "dismiss", CancellationToken.None);
            Assert.True(dismissed.Ok);
            Assert.Equal("dismissed", dismissed.Status);
            Assert.Equal(49, center.ReadCalendarSummaryNoSpawn("2027-01-06").PendingCount);
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task A4_A10_StoragePausedRefusesWrites_And_IncognitoExcludedFromFootprint()
    {
        await using var health = new StorageHealth(home);
        var (runtime, services, center) = await StartHostAsync(health);
        try
        {
            var (wbKey, calKey) = await LaunchBundledAsync(center, services);
            var wbOpen = await center.OpenAsync(wbKey);
            await center.InvokeAsync(new ServiceRequest(wbKey, wbOpen.Generation, wbOpen.Token, "list", JsonDocument.Parse("{}").RootElement));
            var bridge = new HostCalendarBridge(center, wbKey, wbOpen.Generation);

            var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

            // Seed one day & one pending inbox reminder before storage pause
            var st0 = await AskCalAsync(center, calKey, "state", new { year = 2027, month = 1 });
            var rev = st0.GetProperty("revision").GetInt64();
            var saved = await AskCalAsync(center, calKey, "saveDay", new
            {
                date = "2027-01-01", title = "磁盘满前保存", body = "依然可浏览。",
                sensitivity = "public", commit = true, revision = rev
            });
            rev = saved.GetProperty("revision").GetInt64();

            var pending = await bridge.ProposeReminderAsync(new CalendarReminderProposalInput(
                "待清除的提醒", "2027-01-02", "10:00", "", "none", null, null, null, null, "pause-clean-1", "Longe Agent"), CancellationToken.None);
            Assert.True(pending.Ok);

            // Create a blank normal session and an incognito session on Workbench today: neither should appear in footprint
            var normalId = Guid.NewGuid().ToString("N");
            var incogId = Guid.NewGuid().ToString("N");
            await center.InvokeAsync(new ServiceRequest(wbKey, wbOpen.Generation, wbOpen.Token, "create",
                JsonSerializer.SerializeToElement(new { session = normalId })));
            await center.InvokeAsync(new ServiceRequest(wbKey, wbOpen.Generation, wbOpen.Token, "create",
                JsonSerializer.SerializeToElement(new { session = incogId, incognito = true })));

            var (desk, lease) = services.BorrowWorkbenchDesk();
            Assert.NotNull(desk);
            using (lease)
            {
                var fp = desk!.CollectCalendarFootprint(today);
                Assert.DoesNotContain(fp.Sessions, s => s.SessionId == normalId);
                Assert.DoesNotContain(fp.Sessions, s => s.SessionId == incogId);
            }

            // A-10: Trigger STORAGE_PAUSED
            Assert.True(health.Report(new IOException("No space left on device", 28), "applications"));

            // Reads STILL work!
            var readState = await AskCalAsync(center, calKey, "state", new { year = 2027, month = 1 });
            Assert.True(readState.GetProperty("revision").GetInt64() >= rev);
            var readDay = await AskCalAsync(center, calKey, "day", new { date = "2027-01-01", from = 0 });
            Assert.Equal("依然可浏览。", readDay.GetProperty("body").GetString());

            // Writes fail closed with STORAGE_PAUSED!
            var writeErr = await Assert.ThrowsAsync<HostError>(() => AskCalAsync(center, calKey, "saveDay", new
            {
                date = "2027-01-01", body = "不应写入", commit = true, revision = rev
            }));
            Assert.Equal("STORAGE_PAUSED", writeErr.Code);

            var proposeErr = await bridge.ProposeReminderAsync(new CalendarReminderProposalInput(
                "磁盘满时新增", "2027-01-03", "", "", "none", null, null, null, null, "pause-deny-1", "Longe Agent"), CancellationToken.None);
            Assert.False(proposeErr.Ok);
            Assert.Equal("STORAGE_PAUSED", proposeErr.ErrorCode);

            // Physical dismissal of an existing pending inbox item STILL succeeds under STORAGE_PAUSED!
            var dismissOk = await bridge.ResolveReminderAsync(pending.Reminder!.Id, "dismiss", CancellationToken.None);
            Assert.True(dismissOk.Ok);
            Assert.Equal("dismissed", dismissOk.Status);
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    private static string Digest(string title, string body) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(title + "\0" + body)));

    private async Task WithCalendarAsync(Func<ApplicationCenter, string, string, Task> body, StorageHealth? health = null)
    {
        var (runtime, services, center) = await StartHostAsync(health);
        try
        {
            var (wbKey, calKey) = await LaunchBundledAsync(center, services);
            await body(center, wbKey, calKey);
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    // R-3. A day larger than one reply is read in parts, and each part fits the wire.
    [Fact]
    public Task R3_DayPagesBodyAndMomentsWithinTheWireLimit() => WithCalendarAsync(async (center, _, calKey) =>
    {
        const string date = "2027-03-01";
        var rev = 0L;
        for (var i = 0; i < 12; i++)
            rev = (await AskCalAsync(center, calKey, "addMoment", new { date, time = "08:00", text = $"{i:00}" + new string('记', 3900), revision = rev })).GetProperty("revision").GetInt64();
        var body = string.Concat(Enumerable.Repeat("换行\n\"引号\"😀", 900));
        await AskCalAsync(center, calKey, "saveDay", new { date, title = "长日", body, commit = true, revision = rev });

        var text = new StringBuilder();
        var moments = new List<string>();
        int from = 0, momentsFrom = 0;
        for (var guard = 0; ; guard++)
        {
            Assert.True(guard < 30);
            var page = await AskCalAsync(center, calKey, "day", new { date, from, momentsFrom });
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(page, RelaxedJson).Length <= 64 * 1024);
            text.Append(page.GetProperty("body").GetString());
            moments.AddRange(page.GetProperty("day").GetProperty("moments").EnumerateArray().Select(m => m.GetProperty("text").GetString()![..2]));
            int? next = page.TryGetProperty("next", out var nextAt) ? nextAt.GetInt32() : null;
            int? nextMoment = page.TryGetProperty("nextMoment", out var nextMomentAt) ? nextMomentAt.GetInt32() : null;
            if (next == null && nextMoment == null) break;
            from = next ?? page.GetProperty("totalLength").GetInt32();
            momentsFrom = nextMoment ?? moments.Count;
        }
        Assert.Equal(body, text.ToString());
        Assert.Equal(Enumerable.Range(0, 12).Select(i => $"{i:00}"), moments);
    });

    // R-4. The lock is saved by itself: the words stay, and everything that reads the day sees it at once.
    [Fact]
    public Task R4_LockAloneKeepsTheProseAndHidesTheDay() => WithCalendarAsync(async (center, _, calKey) =>
    {
        const string date = "2027-03-02";
        var rev = (await AskCalAsync(center, calKey, "saveDay", new { date, title = "原题", body = "原文不能丢。", commit = true, revision = 0 })).GetProperty("revision").GetInt64();
        Assert.False(center.IsCalendarDayLocalOnly(date));
        await AskCalAsync(center, calKey, "saveDay", new { date, sensitivity = "secret", revision = rev });

        var day = await AskCalAsync(center, calKey, "day", new { date });
        Assert.Equal("原文不能丢。", day.GetProperty("body").GetString());
        Assert.Equal("原题", day.GetProperty("day").GetProperty("title").GetString());
        Assert.True(center.IsCalendarDayLocalOnly(date));
        var range = await AskCalAsync(center, calKey, "rangeDays", new { fromDate = date, toDate = date, includeSecret = false });
        Assert.Empty(range.GetProperty("days").EnumerateArray());
        Assert.Equal(1, range.GetProperty("skippedSecret").GetInt32());

        // An unreadable month is treated as locked, never as open.
        File.WriteAllText(Directory.GetFiles(home, "2027-03.json", SearchOption.AllDirectories).Single(), "{");
        Assert.True(center.IsCalendarDayLocalOnly(date));
    });

    // R-3. Finishing one day of a repeating reminder leaves the other days alone.
    [Fact]
    public Task R3_CompletingOneOccurrenceKeepsTheSeries() => WithCalendarAsync(async (center, _, calKey) =>
    {
        var made = await AskCalAsync(center, calKey, "saveReminder", new { title = "每天喝水", date = "2027-03-01", recurrence = "daily", status = "active", revision = 0 });
        var id = made.GetProperty("reminder").GetProperty("id").GetString();
        var done = await AskCalAsync(center, calKey, "completeOccurrence", new { id, date = "2027-03-03", done = true, revision = made.GetProperty("revision").GetInt64() });

        Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2027-03-02").DueTodayCount);
        Assert.Equal(0, center.ReadCalendarSummaryNoSpawn("2027-03-03").DueTodayCount);
        Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2027-03-04").DueTodayCount);
        var row = Assert.Single((await AskCalAsync(center, calKey, "day", new { date = "2027-03-03" })).GetProperty("reminders").EnumerateArray());
        Assert.True(row.GetProperty("occurrenceDone").GetBoolean());
        Assert.Equal("active", row.GetProperty("status").GetString());

        await AskCalAsync(center, calKey, "completeOccurrence", new { id, date = "2027-03-03", done = false, revision = done.GetProperty("revision").GetInt64() });
        Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2027-03-03").DueTodayCount);
    });

    // R-4. What a confirmed write puts down is what the next read gives, and moments are never folded into it.
    [Fact]
    public Task R4_ConfirmedWriteRoundTripsAndKeepsMoments() => WithCalendarAsync(async (center, wbKey, calKey) =>
    {
        const string date = "2027-03-05", month = "month_2027-03";
        var rev = (await AskCalAsync(center, calKey, "addMoment", new { date, time = "09:30", text = "随手一记", revision = 0 })).GetProperty("revision").GetInt64();
        await AskCalAsync(center, calKey, "saveDay", new { date, title = "标题", mood = "calm", tags = new[] { "甲" }, sensitivity = "public", body = "第一稿", commit = true, revision = rev });

        var opened = await center.OpenAsync(wbKey);
        var bridge = new HostResourceBridge(center, wbKey, opened.Generation);
        var generation = (await center.OpenAsync(calKey)).Generation;
        var token = CancellationToken.None;
        var before = (await bridge.ReadItemAsync(calKey, generation, month, date, null, token)).Item!;
        Assert.Equal(("标题", "第一稿"), (before.Title, before.Body));
        Assert.Equal(Digest("标题", "第一稿"), before.Digest);
        Assert.Contains("随手一记", (await bridge.ReadItemAsync(calKey, generation, month, date + "-moments", null, token)).Item!.Body);

        var next = Digest("标题", "第二稿");
        var stale = await bridge.ProposeWriteAsync(calKey, generation, month, date, "update", Digest("标题", "别的"), "标题", next, 9, null, token);
        Assert.Equal("DIGEST_MISMATCH", stale.Code);
        var delete = await bridge.ProposeWriteAsync(calKey, generation, month, date, "delete", before.Digest, "标题", next, 9, null, token);
        Assert.False(delete.Ok);
        var proposed = await bridge.ProposeWriteAsync(calKey, generation, month, date, "update", before.Digest, "标题", next, 9, null, token);
        Assert.True(proposed.Ok, proposed.Code);
        var applied = await bridge.ApplyWriteAsync(calKey, generation, month, date, "update", before.Digest, next, new string('a', 32), "标题", "第二稿", null, token);
        Assert.True(applied.Ok, applied.Code + applied.Detail);

        var after = (await bridge.ReadItemAsync(calKey, generation, month, date, null, token)).Item!;
        Assert.Equal((next, "第二稿"), (after.Digest, after.Body));
        var day = (await AskCalAsync(center, calKey, "day", new { date })).GetProperty("day");
        Assert.Equal("calm", day.GetProperty("mood").GetString());
        Assert.Equal("甲", Assert.Single(day.GetProperty("tags").EnumerateArray()).GetString());
        Assert.Equal("随手一记", Assert.Single(day.GetProperty("moments").EnumerateArray()).GetProperty("text").GetString());
    });

    // R-7. With the disk full, the calendar's own page can still turn a waiting reminder away, and nothing else.
    [Fact]
    public async Task R7_OwnPageCanOnlyDismissWhileStorageIsPaused()
    {
        await using var health = new StorageHealth(home);
        await WithCalendarAsync(async (center, wbKey, calKey) =>
        {
            var opened = await center.OpenAsync(wbKey);
            var bridge = new HostCalendarBridge(center, wbKey, opened.Generation);
            var ids = new List<string>();
            foreach (var n in new[] { "一", "二" })
                ids.Add((await bridge.ProposeReminderAsync(new CalendarReminderProposalInput("待收" + n, "2027-03-06", "", "", "none",
                    null, null, null, null, n, "Longe Agent"), CancellationToken.None)).Reminder!.Id);
            Assert.True(health.Report(new IOException("No space left on device", 28), "applications"));

            var rev = (await AskCalAsync(center, calKey, "state", new { year = 2027, month = 3 })).GetProperty("revision").GetInt64();
            await AskCalAsync(center, calKey, "resolveInboxReminder", new { id = ids[0], action = "dismiss", revision = rev });
            Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2027-03-06").PendingCount);
            foreach (var (op, input) in new (string, object)[]
            {
                ("resolveInboxReminder", new { id = ids[1], action = "accept", revision = rev + 1 }),
                ("deleteReminder", new { id = ids[1], revision = rev + 1 })
            })
                Assert.Equal("STORAGE_PAUSED", (await Assert.ThrowsAsync<HostError>(() => AskCalAsync(center, calKey, op, input))).Code);
            Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2027-03-06").PendingCount);
        }, health);
    }

    // A-8. Exported lines are folded by bytes, and a month-end reminder keeps to the last day of short months.
    [Fact]
    public Task A8_IcsFoldsByBytesAndClampsMonthEnd() => WithCalendarAsync(async (center, _, calKey) =>
    {
        var title = string.Concat(Enumerable.Repeat("月底对账", 20));
        await AskCalAsync(center, calKey, "saveReminder", new { title, date = "2027-01-31", recurrence = "monthly", status = "active", revision = 0 });
        var ics = (await AskCalAsync(center, calKey, "exportIcs", new { from = 0 })).GetProperty("text").GetString()!;
        Assert.All(ics.Split("\r\n"), line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 75));
        var unfolded = ics.Replace("\r\n ", "", StringComparison.Ordinal);
        Assert.Contains(title, unfolded);
        Assert.Contains("BYSETPOS=-1", unfolded);
    });

    // D-150 / Calendar R-9, A-14. Managed reminder sync from trusted callers: quarterly + advanceDays,
    // idempotent preservation of doneDates, caller isolation, managed guard on edit/delete, and STORAGE_PAUSED.
    [Fact]
    public async Task A14_R9_SyncManagedReminders_QuarterlyAdvance_Isolation_ManagedGuard_AndStoragePaused()
    {
        await using var health = new StorageHealth(home);
        await WithCalendarAsync(async (center, wbKey, calKey) =>
        {
            var wbOpen = await center.OpenAsync(wbKey);

            // 1. Untrusted caller attempting syncManagedReminders MUST be refused with "denied".
            var syncPayload = JsonSerializer.SerializeToElement(new
            {
                items = new[]
                {
                    new
                    {
                        externalId = "sub_claude:d3",
                        title = "[续费预警] Claude Max 3天后将自动续费",
                        date = "2027-01-31",
                        time = "09:30",
                        notes = "账本订阅 · 每月续费 · 预计扣款 $100",
                        recurrence = "monthly",
                        advanceDays = 3,
                        source = "ledger",
                        sourceLabel = "来自账本",
                        managedTarget = "sub_claude"
                    },
                    new
                    {
                        externalId = "sub_q:d0",
                        title = "[今日续费] 企业季度算力包",
                        date = "2027-01-31",
                        time = "09:00",
                        notes = "账本订阅 · 每季续费",
                        recurrence = "quarterly",
                        advanceDays = 0,
                        source = "ledger",
                        sourceLabel = "来自账本",
                        managedTarget = "sub_q"
                    }
                }
            }, RelaxedJson);
            var denied = await center.CallCalendarWiringAsync(wbKey, wbOpen.Generation, "syncManagedReminders", syncPayload, callerTrustedProxy: false);
            Assert.Equal("refused", denied.GetProperty("status").GetString());
            Assert.Equal("denied", denied.GetProperty("refused").GetString());

            // Seed one manual reminder and one Agent pending reminder to verify sync NEVER touches them.
            var manual = await AskCalAsync(center, calKey, "saveReminder", new
            {
                title = "手工水电费", date = "2027-02-25", time = "10:00", recurrence = "none", status = "active", revision = 0
            });
            var manualId = manual.GetProperty("reminder").GetProperty("id").GetString()!;
            var bridge = new HostCalendarBridge(center, wbKey, wbOpen.Generation);
            var pendingProp = await bridge.ProposeReminderAsync(new CalendarReminderProposalInput(
                "Agent 建议提醒", "2027-02-25", "11:00", "", "none", null, null, null, null, "agent-iso-1", "Longe Agent"), CancellationToken.None);
            Assert.True(pendingProp.Ok);

            // 2. Trusted sync creates 2 active managed reminders directly (not in pending inbox).
            var synced1 = await center.CallCalendarWiringAsync(wbKey, wbOpen.Generation, "syncManagedReminders", syncPayload, callerTrustedProxy: true);
            Assert.Equal("ok", synced1.GetProperty("status").GetString());
            Assert.Equal(2, synced1.GetProperty("synced").GetInt32());
            Assert.Equal(0, synced1.GetProperty("removed").GetInt32());
            var revAfterSync1 = synced1.GetProperty("revision").GetInt64();

            // Month-end 31st + advanceDays=3 hits 2027-02-25 (3 days before Feb 28) & leap year 2028-02-26 (3 days before Feb 29)!
            var feb25 = await AskCalAsync(center, calKey, "day", new { date = "2027-02-25" });
            var feb25Rems = feb25.GetProperty("reminders").EnumerateArray().ToList();
            var managedFeb25 = Assert.Single(feb25Rems, r => r.TryGetProperty("managed", out var mg) && mg.GetBoolean());
            Assert.Equal("来自账本", managedFeb25.GetProperty("sourceLabel").GetString());
            Assert.Equal("sub_claude", managedFeb25.GetProperty("managedTarget").GetString());
            Assert.Equal(3, managedFeb25.GetProperty("advanceDays").GetInt32());
            Assert.Equal("active", managedFeb25.GetProperty("status").GetString());

            // No-spawn summary also matches advanceDays on 2027-02-25 (1 manual + 1 managed = 2) and leap 2028-02-26 (1 managed),
            // and quarterly 2027-04-30 (1 monthly? no, 04-27 has adv=3; 04-30 has quarterly adv=0 = 1).
            Assert.Equal(2, center.ReadCalendarSummaryNoSpawn("2027-02-25").DueTodayCount);
            Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2028-02-26").DueTodayCount);
            Assert.Equal(1, center.ReadCalendarSummaryNoSpawn("2027-04-30").DueTodayCount);
            Assert.Equal(0, center.ReadCalendarSummaryNoSpawn("2027-03-31").DueTodayCount); // quarterly does not fire in March, monthly adv=3 fires on Mar 28

            // ICS export includes X-LONGE-MANAGED:TRUE, quarterly INTERVAL=3, and expanded advance dates (A14_R9_IcsAdvanceSeriesKeepsFutureDates).
            var ics = (await AskCalAsync(center, calKey, "exportIcs", new { from = 0 })).GetProperty("text").GetString()!;
            var unfoldedIcs = ics.Replace("\r\n ", "", StringComparison.Ordinal);
            Assert.Contains("X-LONGE-MANAGED:TRUE", unfoldedIcs);
            Assert.Contains("FREQ=MONTHLY;INTERVAL=3", unfoldedIcs);

            // 3. Managed guard: Calendar direct edit & delete refuse with "managed", while per-day completeOccurrence succeeds!
            var managedId = managedFeb25.GetProperty("id").GetString()!;
            var editRefused = await AskCalAsync(center, calKey, "saveReminder", new
            {
                id = managedId, title = "试图篡改", date = "2027-01-31", recurrence = "monthly", status = "done", revision = revAfterSync1
            });
            Assert.Equal("managed", editRefused.GetProperty("refused").GetString());
            var delRefused = await AskCalAsync(center, calKey, "deleteReminder", new { id = managedId, revision = revAfterSync1 });
            Assert.Equal("managed", delRefused.GetProperty("refused").GetString());

            var doneOcc = await AskCalAsync(center, calKey, "completeOccurrence", new { id = managedId, date = "2027-02-25", done = true, revision = revAfterSync1 });
            Assert.False(doneOcc.TryGetProperty("refused", out _));
            var revAfterDone = doneOcc.GetProperty("revision").GetInt64();

            // 4. Idempotent re-sync with identical items does NOT bump revision and preserves doneDates!
            var syncedSame = await center.CallCalendarWiringAsync(wbKey, wbOpen.Generation, "syncManagedReminders", syncPayload, callerTrustedProxy: true);
            Assert.Equal("ok", syncedSame.GetProperty("status").GetString());
            Assert.Equal(revAfterDone, syncedSame.GetProperty("revision").GetInt64());
            var feb25After = await AskCalAsync(center, calKey, "day", new { date = "2027-02-25" });
            var stillDone = Assert.Single(feb25After.GetProperty("reminders").EnumerateArray(), r => r.GetProperty("id").GetString() == managedId);
            Assert.True(stillDone.GetProperty("occurrenceDone").GetBoolean());

            // 5. Pruning (e.g. subscription cancelled -> empty items) removes caller's managed reminders only, leaving manual & pending intact!
            var emptySync = await center.CallCalendarWiringAsync(wbKey, wbOpen.Generation, "syncManagedReminders",
                JsonSerializer.SerializeToElement(new { items = Array.Empty<object>() }), callerTrustedProxy: true);
            Assert.Equal("ok", emptySync.GetProperty("status").GetString());
            Assert.Equal(0, emptySync.GetProperty("synced").GetInt32());
            Assert.Equal(2, emptySync.GetProperty("removed").GetInt32());

            var stAfterClear = await AskCalAsync(center, calKey, "state", new { year = 2027, month = 2 });
            Assert.Contains(stAfterClear.GetProperty("reminders").EnumerateArray(), r => r.GetProperty("id").GetString() == manualId);
            Assert.DoesNotContain(stAfterClear.GetProperty("reminders").EnumerateArray(), r => r.TryGetProperty("managed", out var mg) && mg.GetBoolean());
            Assert.Equal(1, stAfterClear.GetProperty("pendingReminders").GetArrayLength());

            // 6. STORAGE_PAUSED refuses managed sync cleanly.
            Assert.True(health.Report(new IOException("No space left on device", 28), "applications"));
            var pausedErr = await Assert.ThrowsAsync<HostError>(() =>
                center.CallCalendarWiringAsync(wbKey, wbOpen.Generation, "syncManagedReminders", syncPayload, callerTrustedProxy: true));
            Assert.Equal("STORAGE_PAUSED", pausedErr.Code);
        }, health);
    }

    // Calendar R-9. An old series still exports the dates ahead, and a full list of 200 is taken and read back.
    [Fact]
    public Task A14_R9_IcsAdvanceSeriesKeepsFutureDates() => WithCalendarAsync(async (center, wbKey, calKey) =>
    {
        var open = await center.OpenAsync(wbKey);
        var now = DateTime.Now;
        var old = now.Year - 4;
        object Item(string id, string recurrence) => new
        {
            externalId = id, title = id, date = $"{old}-01-31", time = "09:00", notes = "", recurrence,
            advanceDays = 3, source = "ledger", sourceLabel = "来自账本", managedTarget = id
        };
        var sync = await center.CallCalendarWiringAsync(wbKey, open.Generation, "syncManagedReminders",
            JsonSerializer.SerializeToElement(new { items = new[] { Item("month", "monthly"), Item("year", "yearly"), Item("week", "weekly") } }, RelaxedJson),
            callerTrustedProxy: true);
        Assert.Equal(3, sync.GetProperty("synced").GetInt32());
        var ics = (await AskCalAsync(center, calKey, "exportIcs", new { from = 0 })).GetProperty("text").GetString()!;
        var next = new DateOnly(now.Year, now.Month, 1).AddMonths(2).AddDays(-1).AddDays(-3);
        Assert.Contains($"DTSTART:{next:yyyyMMdd}T090000", ics);
        Assert.Contains($"DTSTART:{now.Year + 1}0128T090000", ics);
        Assert.Contains($"DTSTART:{old}0128T090000\r\nSUMMARY:week", ics);
        Assert.Contains("RRULE:FREQ=WEEKLY", ics);
    });
}
