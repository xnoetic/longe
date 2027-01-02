using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>semantics/ledger R-1 to R-10 (D-143, D-150): signed bundled Ledger (账本) in a real Host with its isolated Longe.Ledger.Worker.</summary>
// route: GET /api/ledger/calendar/status
// route: POST /api/ledger/calendar/sync
public sealed class LedgerTests : IDisposable
{
    private const int PartBytes = 45_000;
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string home;

    public LedgerTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-ledger-host-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(home)) Directory.Delete(home, true); } catch { }
    }

    private string PrivateDir => Path.Combine(home, "bundled-ai.longe.zhangben-v1", "private");

    // R-1, R-2, R-5, A-6.
    [Fact]
    public async Task LargeChunkedLedgerRoundTripsByteForByteAcrossHostRestart()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenLedgerPageAsync(host.Center);
            var initial = await AskAsync(host.Center, page, "readLedger", new { offset = 0 });
            AssertNotRefused(initial);
            Assert.False(initial.GetProperty("hasData").GetBoolean());
            Assert.Equal(0, initial.GetProperty("revision").GetInt32());

            // Build > 120 KiB UTF-8 JSON ledger with 1,200 Chinese transactions so multiple 45 KiB chunks are exercised.
            var entries = Enumerable.Range(1, 1200).Select(i => new
            {
                id = i,
                name = $"山野有机市集采购第{i:D4}笔明细记录",
                cat = i % 2 == 0 ? "餐饮买菜" : "日用采买",
                kind = "exp",
                amount = -3550 - i,
                date = $"2027-01-{(i % 28) + 1:D2}",
                acct = 1
            }).ToArray();
            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                accounts = new[]
                {
                    new { id = 1, glaze = 0, name = "日常账户", type = "活期", balance = 1486240, alertFloor = 300000, inNet = true, inBudget = true, lastReconciled = "2027-01-01 已对账" }
                },
                entries,
                budgetCap = 1000000,
                catBudgets = new Dictionary<string, long> { ["餐饮买菜"] = 180000, ["日用采买"] = 200000 },
                goal = new { name = "五月京都之行", saved = 780000, target = 1200000 }
            }, Relaxed);
            Assert.True(payload.Length > PartBytes * 2, $"Expected multi-chunk payload, got {payload.Length} bytes");

            var saved = await SaveLedgerAsync(host.Center, page, 0, payload);
            Assert.Equal(1, saved.GetProperty("revision").GetInt32());
            host.Center.LeaveWiring(page);

            // Restart Host & Worker completely, read back chunk by chunk and verify exact byte equality.
            host = await RestartHostAsync(host);
            page = await OpenLedgerPageAsync(host.Center);
            var (rev, readBytes) = await ReadLedgerAsync(host.Center, page);
            Assert.Equal(1, rev);
            Assert.Equal(payload.Length, readBytes.Length);
            Assert.True(payload.AsSpan().SequenceEqual(readBytes));
            host.Center.LeaveWiring(page);
        }
        finally { await host.DisposeAsync(); }
    }

    // R-4, A-6.
    [Fact]
    public async Task StaleRevisionReturnsConflictWithoutOverwritingAndIdenticalReplayIsIdempotent()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenLedgerPageAsync(host.Center);
            var v1 = SamplePayload(balance: 500000, entryName: "第一笔午餐", amount: -4800);
            var v2 = SamplePayload(balance: 400000, entryName: "第二笔高铁", amount: -55300);

            var r1 = await SaveLedgerAsync(host.Center, page, 0, v1);
            Assert.Equal(1, r1.GetProperty("revision").GetInt32());

            // Replaying byte-identical v1 with base=0 is idempotent (e.g. lost receipt retry).
            var replay = await SaveLedgerAsync(host.Center, page, 0, v1);
            AssertNotRefused(replay);
            Assert.Equal(1, replay.GetProperty("revision").GetInt32());

            // Different content with stale base=0 MUST be refused with "conflict" and leave v1 intact on disk.
            var conflict = await SaveLedgerAsync(host.Center, page, 0, v2);
            Assert.Equal("conflict", RefusedBy(conflict));
            var (rev, bytes) = await ReadLedgerAsync(host.Center, page);
            Assert.Equal(1, rev);
            Assert.True(v1.AsSpan().SequenceEqual(bytes));

            // Saving v2 with current base=1 succeeds and bumps revision to 2.
            var r2 = await SaveLedgerAsync(host.Center, page, 1, v2);
            Assert.Equal(2, r2.GetProperty("revision").GetInt32());
            host.Center.LeaveWiring(page);
        }
        finally { await host.DisposeAsync(); }
    }

    // R-3, R-5, A-6.
    [Fact]
    public async Task CorruptedFileAndFutureSchemaFailExplicitlyAndDailyCopyRestoresBrokenLedger()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenLedgerPageAsync(host.Center);
            var day1Payload = SamplePayload(balance: 880000, entryName: "昨日晚餐", amount: -12000);
            AssertNotRefused(await SaveLedgerAsync(host.Center, page, 0, day1Payload));
            host.Center.LeaveWiring(page);

            // Backdate updatedAt on ledger.json to yesterday so next save creates a daily backup copy.
            var ledgerFile = Path.Combine(PrivateDir, "ledger.json");
            var yesterday = DateTimeOffset.Now.AddDays(-1);
            var yesterdayDay = yesterday.ToLocalTime().ToString("yyyy-MM-dd");
            var rawDoc = File.ReadAllText(ledgerFile, Encoding.UTF8);
            var backdated = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(rawDoc)!;
            backdated["updatedAt"] = JsonSerializer.SerializeToElement(yesterday.ToString("O"));
            File.WriteAllText(ledgerFile, JsonSerializer.Serialize(backdated, Relaxed));

            host = await RestartHostAsync(host);
            page = await OpenLedgerPageAsync(host.Center);
            var day2Payload = SamplePayload(balance: 770000, entryName: "今日买菜", amount: -6000);
            var r2 = await SaveLedgerAsync(host.Center, page, 1, day2Payload);
            AssertNotRefused(r2);
            Assert.Equal(2, r2.GetProperty("revision").GetInt32());

            var meta = await AskAsync(host.Center, page, "meta", new { });
            AssertNotRefused(meta);
            var copies = meta.GetProperty("copies").EnumerateArray().ToList();
            Assert.Contains(copies, c => c.GetProperty("day").GetString() == yesterdayDay);
            host.Center.LeaveWiring(page);

            // Corrupt ledger.json with truncated JSON -> worker MUST refuse with "unreadable" (never empty!) and still list daily copies for recovery.
            File.WriteAllText(ledgerFile, "{\"schema\":1,\"revision\":");
            host = await RestartHostAsync(host);
            page = await OpenLedgerPageAsync(host.Center);
            Assert.Equal("unreadable", RefusedBy(await AskAsync(host.Center, page, "readLedger", new { offset = 0 })));
            var brokenMeta = await AskAsync(host.Center, page, "meta", new { });
            Assert.Equal("unreadable", RefusedBy(brokenMeta));
            Assert.Contains(brokenMeta.GetProperty("copies").EnumerateArray(), c => c.GetProperty("day").GetString() == yesterdayDay);

            // Restore from yesterday's daily backup copy -> recovers day1Payload intact and moves broken file aside.
            var restored = await AskAsync(host.Center, page, "restoreCopy", new { day = yesterdayDay });
            AssertNotRefused(restored);
            var (restoredRev, restoredBytes) = await ReadLedgerAsync(host.Center, page);
            Assert.True(restoredRev >= 2);
            Assert.True(day1Payload.AsSpan().SequenceEqual(restoredBytes));
            Assert.Contains(Directory.EnumerateFiles(PrivateDir, "ledger.unreadable-*.json"), _ => true);

            // Future schema version -> worker MUST refuse with "newer" on both read and restore.
            host.Center.LeaveWiring(page);
            File.WriteAllText(ledgerFile, "{\"schema\":99,\"revision\":5,\"updatedAt\":\"2028-01-01T00:00:00Z\",\"ledger\":{\"accounts\":[],\"entries\":[]}}");
            host = await RestartHostAsync(host);
            page = await OpenLedgerPageAsync(host.Center);
            Assert.Equal("newer", RefusedBy(await AskAsync(host.Center, page, "readLedger", new { offset = 0 })));
            Assert.Equal("newer", RefusedBy(await AskAsync(host.Center, page, "restoreCopy", new { day = yesterdayDay })));
            host.Center.LeaveWiring(page);
        }
        finally { await host.DisposeAsync(); }
    }

    // R-6, R-7, A-4.
    [Fact]
    public async Task ValidationRefusesInvalidInputsAndSaveWritesSafeHumanExports()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenLedgerPageAsync(host.Center);

            // Control char in entry name -> bad_name
            var badName = SamplePayload(balance: 10000, entryName: "坏名字\u0007", amount: -500);
            Assert.Equal("bad_name", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, badName)));

            // Text where an amount belongs is a refusal, not a crash of the worker.
            var wrongType = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(SamplePayload(10000, "午餐", -500)).Replace("\"amount\":-500", "\"amount\":\"-500\""));
            Assert.Equal("bad_ledger", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, wrongType)));

            // Empty accounts array -> bad_ledger
            var noAccts = JsonSerializer.SerializeToUtf8Bytes(new { accounts = Array.Empty<object>(), entries = Array.Empty<object>(), budgetCap = 1000000 });
            Assert.Equal("bad_ledger", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, noAccts)));

            // Valid ledger with formula-like merchant name -> saves & writes CSV with formula guard + summary MD
            var valid = SamplePayload(balance: 1486240, entryName: "=SUM(A1:A2), 咖啡", amount: -3250);
            var ok = await SaveLedgerAsync(host.Center, page, 0, valid);
            Assert.Equal(1, ok.GetProperty("revision").GetInt32());

            var csvPath = Path.Combine(PrivateDir, "export", "transactions.csv");
            var mdPath = Path.Combine(PrivateDir, "export", "ledger-summary.md");
            Assert.True(File.Exists(csvPath));
            Assert.True(File.Exists(mdPath));
            var csv = File.ReadAllText(csvPath, Encoding.UTF8);
            Assert.Contains("\"'=SUM(A1:A2), 咖啡\"", csv);
            Assert.Contains(",-32.50,", csv); // A number, not text behind a formula guard.
            var md = File.ReadAllText(mdPath, Encoding.UTF8);
            Assert.Contains("14862.40", md);
            Assert.Contains("日常账户", md);

            // R-6 limits one entry. An account may add up to more.
            AssertNotRefused(await SaveLedgerAsync(host.Center, page, 1, SamplePayload(balance: 2_000_000_000, entryName: "工资", amount: 999_999_999)));
            Assert.Equal("bad_ledger", RefusedBy(await SaveLedgerAsync(host.Center, page, 2, SamplePayload(balance: 0, entryName: "太大", amount: 1_000_000_000))));
            host.Center.LeaveWiring(page);
        }
        finally { await host.DisposeAsync(); }
    }

    // R-8, A-7.
    [Fact]
    public async Task ResourceReadExposesSecretSummaryAndMonthlySlicesAndFailsOnCorruption()
    {
        var host = await StartHostAsync(withWorkbench: true);
        try
        {
            var wbKey = AppKey(host.Center, "ai.longe.workbench");
            var wbOpen = await host.Center.OpenAsync(wbKey);
            var ledgerKey = AppKey(host.Center, "ai.longe.zhangben");

            var page = await OpenLedgerPageAsync(host.Center);
            var payload = SamplePayload(balance: 1486240, entryName: "云溪书店购书", amount: -4800, date: "2027-01-12");
            await SaveLedgerAsync(host.Center, page, 0, payload);
            host.Center.LeaveWiring(page);

            Task<JsonElement> Read(string op, object input) =>
                ResourceAsync(host.Center, wbKey, wbOpen.Generation, ledgerKey, op, input);

            var containers = (await Read("listContainers", new { })).GetProperty("containers").EnumerateArray().ToList();
            var single = Assert.Single(containers);
            Assert.Equal("ledger-main", single.GetProperty("id").GetString());
            Assert.Equal("账本", single.GetProperty("name").GetString());

            var listed = await Read("listItems", new { containerId = "ledger-main" });
            Assert.Equal("secret", listed.GetProperty("sensitivity").GetString());
            var itemIds = listed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToList();
            Assert.Equal(["overview", "budgets", "month-2027-01"], itemIds);

            // Code-point slicing round-trip on month-2027-01
            var fullItem = await Read("readItem", new { containerId = "ledger-main", itemId = "month-2027-01" });
            Assert.Equal("secret", fullItem.GetProperty("sensitivity").GetString());
            var fullBody = fullItem.GetProperty("item").GetProperty("body").GetString()!;
            Assert.Contains("云溪书店购书", fullBody);
            Assert.Contains("48.00", fullBody);

            var part1 = await Read("readItem", new { containerId = "ledger-main", itemId = "month-2027-01", start = 0, end = 12 });
            var part2 = await Read("readItem", new { containerId = "ledger-main", itemId = "month-2027-01", start = 12 });
            Assert.Equal(fullBody, part1.GetProperty("item").GetProperty("body").GetString() + part2.GetProperty("item").GetProperty("body").GetString());

            // Search
            var found = await Read("search", new { containerId = "ledger-main", query = "云溪书店" });
            Assert.Equal("secret", found.GetProperty("sensitivity").GetString());
            var hit = Assert.Single(found.GetProperty("hits").EnumerateArray());
            Assert.Equal("month-2027-01", hit.GetProperty("itemId").GetString());

            // Corrupt disk file -> Agent read MUST fail, never pretend ledger is empty.
            File.WriteAllText(Path.Combine(PrivateDir, "ledger.json"), "{broken", Encoding.UTF8);
            await Assert.ThrowsAsync<HostError>(() => Read("readContainer", new { containerId = "ledger-main" }));
        }
        finally { await host.DisposeAsync(); }
    }

    // D-150 / Ledger R-9, R-10, A-9, A-10.
    // Subscriptions validation, exports, resource overview exposure, default Ledger -> Calendar wiring,
    // end-to-end sync/cancellation, and explicit refusal when wiring is revoked or Calendar is disabled.
    [Fact]
    public async Task D150_SubscriptionsValidationExportAndDefaultLedgerCalendarWiringSync()
    {
        var host = await StartHostAsync(withWorkbench: true, withCalendar: true);
        try
        {
            var page = await OpenLedgerPageAsync(host.Center);

            // 1. Worker validation refuses invalid subscription fields (bad currency, bad cycle, bad offset, control char).
            byte[] WithSubs(object[] subs) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                accounts = new[]
                {
                    new { id = 1, glaze = 0, name = "日常账户", type = "活期", balance = 500000, alertFloor = 100000, inNet = true, inBudget = true, lastReconciled = "2027-01-01 已对账" }
                },
                entries = Array.Empty<object>(),
                budgetCap = 1000000,
                catBudgets = new Dictionary<string, long> { ["订阅医疗"] = 200000 },
                goal = new { name = "基金", saved = 0, target = 1000000 },
                subscriptions = subs
            }, Relaxed);

            Assert.Equal("bad_ledger", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, WithSubs([
                new { id = "s1", name = "Claude", currency = "EUR", priceCents = 2000, rateBp = 72500, cycle = "monthly", anchorDate = "2027-01-18", accountId = 1, isTrial = false, syncToCalendar = true, remindOffsets = new[] { 3, 0 }, remindTime = "09:30", status = "active" }
            ]))));
            Assert.Equal("bad_ledger", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, WithSubs([
                new { id = "s1", name = "Claude", currency = "USD", priceCents = 2000, rateBp = 72500, cycle = "hourly", anchorDate = "2027-01-18", accountId = 1, isTrial = false, syncToCalendar = true, remindOffsets = new[] { 3, 0 }, remindTime = "09:30", status = "active" }
            ]))));
            Assert.Equal("bad_ledger", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, WithSubs([
                new { id = "s1", name = "Claude", currency = "USD", priceCents = 2000, rateBp = 72500, cycle = "monthly", anchorDate = "2027-02-31", accountId = 1, isTrial = false, syncToCalendar = true, remindOffsets = new[] { 3, 0 }, remindTime = "09:30", status = "active" }
            ]))));
            Assert.Equal("bad_ledger", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, WithSubs([
                new { id = "s1", name = "Claude", currency = "USD", priceCents = 2000, rateBp = 72500, cycle = "monthly", anchorDate = "2027-01-18", accountId = 1, isTrial = false, syncToCalendar = true, remindOffsets = new[] { 45 }, remindTime = "09:30", status = "active" }
            ]))));
            Assert.Equal("bad_name", RefusedBy(await SaveLedgerAsync(host.Center, page, 0, WithSubs([
                new { id = "s1", name = "Bad\u0007Sub", currency = "USD", priceCents = 2000, rateBp = 72500, cycle = "monthly", anchorDate = "2027-01-18", accountId = 1, isTrial = false, syncToCalendar = true, remindOffsets = new[] { 3 }, remindTime = "09:30", status = "active" }
            ]))));

            // 2. Valid subscription saves cleanly, appears in export/ledger-summary.md & longe.resource.read@1 overview.
            var validBytes = WithSubs([
                new { id = "sub_claude", name = "Claude Max 5x", plan = "主力编程", currency = "USD", priceCents = 10000, rateBp = 72500, cycle = "monthly", anchorDate = "2027-01-18", accountId = 1, isTrial = false, syncToCalendar = true, remindOffsets = new[] { 3, 0 }, remindTime = "09:30", status = "active" }
            ]);
            var saved = await SaveLedgerAsync(host.Center, page, 0, validBytes);
            AssertNotRefused(saved);
            Assert.Equal(1, saved.GetProperty("revision").GetInt32());

            var md = File.ReadAllText(Path.Combine(PrivateDir, "export", "ledger-summary.md"), Encoding.UTF8);
            Assert.Contains("周期订阅", md);
            Assert.Contains("Claude Max 5x", md);

            var wbKey = AppKey(host.Center, "ai.longe.workbench");
            var wbOpen = await host.Center.OpenAsync(wbKey);
            var ledgerKey = AppKey(host.Center, "ai.longe.zhangben");
            var overview = await ResourceAsync(host.Center, wbKey, wbOpen.Generation, ledgerKey, "readItem",
                new { containerId = "ledger-main", itemId = "overview" });
            Assert.Equal("secret", overview.GetProperty("sensitivity").GetString());
            Assert.Contains("Claude Max 5x", overview.GetProperty("item").GetProperty("body").GetString()!);

            // 3. Default bundled Ledger -> Calendar wiring (Host R-35) is ready immediately with zero-spawn status.
            var status = host.Center.LedgerCalendarStatus();
            Assert.True(status.Ready);
            Assert.Equal("ready", status.State);

            // Sync two renewal reminders for Claude Max 5x (3 days before + billing day) via Host trusted bridge.
            var syncInput = JsonSerializer.SerializeToElement(new
            {
                items = new[]
                {
                    new
                    {
                        externalId = "sub_claude:d3",
                        title = "[续费预警] Claude Max 5x 3天后将自动续费",
                        date = "2027-01-18",
                        time = "09:30",
                        notes = "账本订阅 · 每月续费 · 预计扣款 $100（约 ¥725.00）",
                        recurrence = "monthly",
                        advanceDays = 3,
                        source = "ledger",
                        sourceLabel = "来自账本",
                        managedTarget = "sub_claude"
                    },
                    new
                    {
                        externalId = "sub_claude:d0",
                        title = "[今日续费] Claude Max 5x · $100/月",
                        date = "2027-01-18",
                        time = "09:30",
                        notes = "账本订阅 · 每月续费 · 账单金额 $100（约 ¥725.00）",
                        recurrence = "monthly",
                        advanceDays = 0,
                        source = "ledger",
                        sourceLabel = "来自账本",
                        managedTarget = "sub_claude"
                    }
                }
            }, Relaxed);
            var syncResult = await host.Center.SyncLedgerCalendarRemindersAsync(syncInput);
            Assert.True(syncResult.Ok);
            Assert.Equal(2, syncResult.Synced);
            Assert.Equal(0, syncResult.Removed);

            // Verify Calendar sees both active managed reminders on Jan 15 (3 days early) and Jan 18 (due day), and zero pending inbox items.
            Assert.Equal(1, host.Center.ReadCalendarSummaryNoSpawn("2027-01-15").DueTodayCount);
            Assert.Equal(1, host.Center.ReadCalendarSummaryNoSpawn("2027-01-18").DueTodayCount);
            Assert.Equal(0, host.Center.ReadCalendarSummaryNoSpawn("2027-01-15").PendingCount);

            // 4. Cancel subscription -> sync empty list clears all future Calendar reminders.
            var cancelSync = await host.Center.SyncLedgerCalendarRemindersAsync(
                JsonSerializer.SerializeToElement(new { items = Array.Empty<object>() }, Relaxed));
            Assert.True(cancelSync.Ok);
            Assert.Equal(0, cancelSync.Synced);
            Assert.Equal(2, cancelSync.Removed);
            Assert.Equal(0, host.Center.ReadCalendarSummaryNoSpawn("2027-01-15").DueTodayCount);
            Assert.Equal(0, host.Center.ReadCalendarSummaryNoSpawn("2027-01-18").DueTodayCount);

            // R-10. 200 reminders with long Chinese notes are far more than 64 KiB, and one more is refused whole.
            JsonElement Many(int count) => JsonSerializer.SerializeToElement(new
            {
                items = Enumerable.Range(0, count).Select(i => new
                {
                    externalId = $"sub_{i}:d3", title = $"[续费预警] {new string('订', 60)}", date = "2027-01-31", time = "09:30",
                    notes = new string('账', 200), recurrence = "monthly", advanceDays = 3,
                    source = "ledger", sourceLabel = "来自账本", managedTarget = $"sub_{i}"
                })
            }, Relaxed);
            Assert.True(Encoding.UTF8.GetByteCount(Many(200).GetRawText()) > 128 * 1024);
            Assert.Equal(200, (await host.Center.SyncLedgerCalendarRemindersAsync(Many(200))).Synced);
            Assert.False(await Accepted(Many(201)));
            Assert.Equal(200, host.Center.ReadCalendarSummaryNoSpawn("2027-01-28").DueTodayCount);
            Assert.Equal(200, (await host.Center.SyncLedgerCalendarRemindersAsync(Many(0))).Removed);

            async Task<bool> Accepted(JsonElement items)
            {
                try { return (await host.Center.SyncLedgerCalendarRemindersAsync(items)).Ok; }
                catch (HostError) { return false; }
            }

            // 5. Revoking the Ledger -> Calendar wiring makes status explicitly non-ready and refuses sync with WIRING_MISSING.
            var wiringRow = host.Center.WiringState().Rows.Single(r =>
                r.User.PackageId == "ai.longe.zhangben" &&
                r.Interface == Admission.CalendarReminderInterface &&
                r.Provider?.PackageId == "ai.longe.rili");
            host.Center.RevokeWiring(new WiringChange(
                wiringRow.User.Key!, wiringRow.Provider!.Key!, Admission.CalendarReminderInterface,
                wiringRow.User.Revision, wiringRow.Provider.Revision));

            var revokedStatus = host.Center.LedgerCalendarStatus();
            Assert.False(revokedStatus.Ready);
            Assert.Equal("wiring_missing", revokedStatus.State);
            var missingErr = await Assert.ThrowsAsync<HostError>(() => host.Center.SyncLedgerCalendarRemindersAsync(syncInput));
            Assert.Equal("WIRING_MISSING", missingErr.Code);

            // Re-confirming wiring restores sync immediately.
            host.Center.ConfirmWiring(new WiringChange(
                wiringRow.User.Key!, wiringRow.Provider!.Key!, Admission.CalendarReminderInterface,
                wiringRow.User.Revision, wiringRow.Provider.Revision));
            Assert.Equal("ready", host.Center.LedgerCalendarStatus().State);
            var reSynced = await host.Center.SyncLedgerCalendarRemindersAsync(syncInput);
            Assert.True(reSynced.Ok);
            Assert.Equal(2, reSynced.Synced);

            host.Center.LeaveWiring(page);
        }
        finally { await host.DisposeAsync(); }
    }

    // ---- Helpers ----

    private sealed class Host(HostRuntime runtime, BuiltinServices services, ApplicationCenter center) : IAsyncDisposable
    {
        private bool disposed;
        internal HostRuntime Runtime { get; } = runtime;
        internal BuiltinServices Services { get; } = services;
        internal ApplicationCenter Center { get; } = center;

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            await Center.DisposeAsync();
            await Runtime.DisposeAsync();
        }
    }

    private async Task<Host> StartHostAsync(bool withWorkbench = false, bool withCalendar = false)
    {
        var services = new BuiltinServices(home);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        services.CalendarBridge = (userKey, userGen) => new HostCalendarBridge(center, userKey, userGen);
        await center.StartAsync();
        var byId = services.Included.ToDictionary(
            b => VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId,
            b => b.Bundle, StringComparer.Ordinal);
        var wanted = new List<string>();
        if (withWorkbench) wanted.Add("ai.longe.workbench");
        if (withCalendar) wanted.Add("ai.longe.rili");
        wanted.Add("ai.longe.zhangben");
        foreach (var id in wanted)
        {
            if (center.State().Applications.All(a => a.Id != id))
            {
                var preview = center.Inspect(byId[id]);
                var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
                var decision = new Decision(preview.Key, change, byId[id], preview.Seal);
                var trial = center.PrepareTrial(decision);
                var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
                Assert.Equal("applied", receipt.Phase);
            }
        }
        return new Host(runtime, services, center);
    }

    private async Task<Host> RestartHostAsync(Host old, bool withWorkbench = false)
    {
        await old.DisposeAsync();
        return await StartHostAsync(withWorkbench);
    }

    private static string AppKey(ApplicationCenter center, string id) =>
        center.State().Applications.Single(a => a.Id == id).Key;

    private static async Task<WiringPage> OpenLedgerPageAsync(ApplicationCenter center)
    {
        var key = AppKey(center, "ai.longe.zhangben");
        var opened = await center.OpenAsync(key);
        return center.AttendWiring(key, opened.Generation, opened.Token, _ => { });
    }

    private static Task<JsonElement> AskAsync(ApplicationCenter center, WiringPage page, string op, object input) =>
        center.CallWorkerAsync(page, op, JsonSerializer.SerializeToElement(input, Relaxed));

    private static Task<JsonElement> ResourceAsync(ApplicationCenter center, string wbKey, long gen, string providerKey, string op, object input) =>
        center.CallResourceWiringAsync(wbKey, gen, providerKey, op, JsonSerializer.SerializeToElement(input, Relaxed));

    private static void AssertNotRefused(JsonElement reply)
    {
        if (reply.TryGetProperty("refused", out var refused)) Assert.Fail($"refused: {refused}");
    }

    private static string RefusedBy(JsonElement reply)
    {
        if (!reply.TryGetProperty("refused", out var code)) Assert.Fail($"expected refusal, got: {reply}");
        return code.GetString()!;
    }

    private static byte[] SamplePayload(long balance, string entryName, long amount, string date = "2027-01-02") =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            accounts = new[]
            {
                new { id = 1, glaze = 0, name = "日常账户", type = "活期", balance, alertFloor = 300000, inNet = true, inBudget = true, lastReconciled = "2027-01-01 已对账" }
            },
            entries = new[]
            {
                new { id = 1, name = entryName, cat = "餐饮买菜", kind = amount >= 0 ? "inc" : "exp", amount, date, acct = 1 }
            },
            budgetCap = 1000000,
            catBudgets = new Dictionary<string, long> { ["餐饮买菜"] = 180000 },
            goal = new { name = "年度旅行基金", saved = 0, target = 1200000 }
        }, Relaxed);

    private static async Task<JsonElement> SaveLedgerAsync(ApplicationCenter center, WiringPage page, int baseRev, byte[] bytes)
    {
        string? upload = null;
        for (var offset = 0; ;)
        {
            var len = Math.Min(PartBytes, bytes.Length - offset);
            var chunk = Convert.ToBase64String(bytes, offset, len);
            var input = upload == null
                ? (object)new { @base = baseRev, offset, total = bytes.Length, chunk }
                : new { @base = baseRev, upload, offset, total = bytes.Length, chunk };
            var ans = await AskAsync(center, page, "saveLedger", input);
            if (!ans.TryGetProperty("next", out var nextEl) || nextEl.ValueKind == JsonValueKind.Null) return ans;
            upload = ans.GetProperty("upload").GetString();
            offset = nextEl.GetInt32();
        }
    }

    private static async Task<(int Revision, byte[] Bytes)> ReadLedgerAsync(ApplicationCenter center, WiringPage page)
    {
        var first = await AskAsync(center, page, "readLedger", new { offset = 0 });
        AssertNotRefused(first);
        Assert.True(first.GetProperty("hasData").GetBoolean());
        var rev = first.GetProperty("revision").GetInt32();
        var total = first.GetProperty("total").GetInt32();
        using var ms = new MemoryStream(total);
        var cur = first;
        while (true)
        {
            var part = Convert.FromBase64String(cur.GetProperty("chunk").GetString()!);
            ms.Write(part, 0, part.Length);
            if (!cur.TryGetProperty("next", out var nextEl) || nextEl.ValueKind == JsonValueKind.Null) break;
            cur = await AskAsync(center, page, "readLedger", new { revision = rev, offset = nextEl.GetInt32() });
            AssertNotRefused(cur);
        }
        return (rev, ms.ToArray());
    }
}
