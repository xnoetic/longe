using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

// D-121, Calendar R-1, R-4, R-5, Host R-35, R-38, R-39.
// Host-trusted wiring orchestration for bundled Calendar (`ai.longe.rili`):
// - Inspects bundled Calendar install & `longe.calendar.reminder@1` wiring status without spawning the worker (R-38).
// - Reads zero-spawn summary directly from the Calendar private directory for top-bar badges (R-38 / R-46).
// - Dispatches Host-trusted `longe.calendar.reminder@1` operations over real wiring consent with verified callerIdentity.

public sealed record CalendarWiringStatus(
    string State,
    string? CalendarKey,
    string? CalendarIdentity,
    string CalendarName,
    string CalendarPublisher,
    long CalendarRevision,
    long CalendarGeneration,
    string? WorkbenchKey,
    long WorkbenchGeneration);

public sealed record CalendarSummaryReminderView(
    string Id,
    string Title,
    string Date,
    string Time,
    string Status,
    string Source,
    string SourceLabel,
    string Recurrence,
    string? SessionPointer);

public sealed record CalendarSummaryView(
    bool Available,
    bool Running,
    string? CalendarKey,
    string Date,
    int DueTodayCount,
    int PendingCount,
    bool HasTodayJournal,
    CalendarSummaryReminderView[] DueToday,
    CalendarSummaryReminderView[] Pending);

public sealed record LedgerCalendarStatusView(
    string State,
    bool Ready,
    string? CalendarKey,
    string CalendarName,
    string? Detail);

public sealed record LedgerCalendarSyncResult(
    bool Ok,
    string Status,
    int Synced,
    int Removed,
    long Revision,
    string? Code,
    string? Detail);

public sealed partial class ApplicationCenter
{
    public const string CalendarPackageId = "ai.longe.rili";
    public const string LedgerPackageId = "ai.longe.zhangben";

    public string? BundledCalendarIdentity()
    {
        if (extensions == null) return null;
        foreach (var item in extensions.Included)
        {
            var pkg = Admitted(item);
            if (pkg?.Application?.PackageId == CalendarPackageId)
                return pkg.Owner;
        }
        return null;
    }

    public string? BundledLedgerIdentity()
    {
        if (extensions == null) return null;
        foreach (var item in extensions.Included)
        {
            var pkg = Admitted(item);
            if (pkg?.Application?.PackageId == LedgerPackageId)
                return pkg.Owner;
        }
        return null;
    }

    /// <summary>D-150 / Ledger R-10. Zero-spawn inspection of Ledger -> Calendar reminder wiring state.</summary>
    public LedgerCalendarStatusView LedgerCalendarStatus()
    {
        if (unavailable)
            return new("unavailable", false, null, "日历", "宿主应用管理暂不可用。");
        lock (crossApp)
        {
            var ledgerId = BundledLedgerIdentity();
            var calId = BundledCalendarIdentity();
            if (ledgerId == null || calId == null)
                return new("unavailable", false, null, "日历", "未找到随附账本或日历应用。");
            var ledgerKey = Key(ledgerId);
            if (!slots.TryGetValue(ledgerKey, out var ledgerSlot))
                return new("unavailable", false, Key(calId), "日历", "账本未安装。");
            var ledgerNode = ledgerSlot.Service.WiringNode(serving: true);
            if (ledgerNode.State != "active" || ledgerNode.Pending)
                return new("unavailable", false, Key(calId), "日历", "账本未运行。");

            var calKey = Key(calId);
            if (!slots.TryGetValue(calKey, out var calSlot))
                return new("not_installed", false, calKey, "日历", "日历尚未安装。");

            var calState = calSlot.Service.Describe(out var meta);
            var calName = meta?.Name ?? calSlot.Label.Name;
            if (calState.State is "fresh" or "removed")
                return new("not_installed", false, calKey, calName, "日历已卸载或尚未安装。");
            if (calState.State == "disabled")
                return new("disabled", false, calKey, calName, "日历已停用，启用后自动恢复同步。");
            if (calState.State != "active" || calState.Pending != null)
                return new("provider_stopped", false, calKey, calName, "日历暂未运行。");

            var ledgerWiring = wiring;
            if (ledgerWiring == null)
                return new("unavailable", false, calKey, calName, "接线状态暂不可用。");

            var provider = Side(calId, provider: true);
            var consent = ledgerWiring.Consents.FirstOrDefault(c =>
                c.User == ledgerNode.Id && c.Provider == calId &&
                c.Interface == Admission.CalendarReminderInterface && Wiring.Live(ledgerNode, provider, c));
            if (consent == null)
                return new("wiring_missing", false, calKey, calName, "账本与日历的提醒接线未开启或已撤回。");
            if (Wiring.Widened(ledgerNode, provider, consent))
                return new("wiring_reconfirm", false, calKey, calName, "日历或账本升级后需重新确认提醒接线。");
            if (!provider.Up)
                return new("provider_stopped", false, calKey, calName, "日历后台服务暂未就绪。");

            return new("ready", true, calKey, calName, null);
        }
    }

    /// <summary>D-150 / Ledger R-10 / Calendar R-9. Host-trusted dispatch of <c>syncManagedReminders</c> from bundled Ledger to bundled Calendar.</summary>
    public async Task<LedgerCalendarSyncResult> SyncLedgerCalendarRemindersAsync(JsonElement input, CancellationToken token = default)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw new HostError("BAD_INPUT", 400);
        // D-150, Ledger R-10. 200 reminders with their notes do not fit in the 64 KiB of an ordinary call.
        if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxWriteWireBody)
            throw new HostError("BAD_INPUT", 400);

        var trail = rearview?.Begin(RearviewWaypoint.AppWire);
        if (trail != null) rearview?.TouchCollapsed(trail, RearviewFamily.App);
        var receipt = RearviewSlotEvent.ObserveUnknown;
        try
        {
            Flight flight;
            lock (crossApp)
            {
                if (IsUnavailable) throw new HostError("UNAVAILABLE", 503);
                var ledgerId = BundledLedgerIdentity();
                var calId = BundledCalendarIdentity();
                if (ledgerId == null || calId == null)
                    throw new HostError("UNAVAILABLE", 409);
                var ledgerKey = Key(ledgerId);
                if (!slots.TryGetValue(ledgerKey, out var ledgerSlot))
                    throw new HostError("DENIED", 403);
                var userNode = ledgerSlot.Service.WiringNode(serving: true);
                if (userNode.State != "active" || userNode.Pending)
                    throw new HostError("DENIED", 403);

                var calKey = Key(calId);
                var wiringDoc = wiring ?? throw new HostError("UNAVAILABLE", 503);
                var providerSlot = slots.TryGetValue(calKey, out var ps) ? ps : throw new HostError("WIRING_MISSING", 404);
                var provider = Side(providerSlot.Label.Identity, provider: true);
                var consent = wiringDoc.Consents.FirstOrDefault(c =>
                    c.User == userNode.Id && Key(c.Provider) == calKey &&
                    c.Interface == Admission.CalendarReminderInterface && Wiring.Live(userNode, provider, c))
                    ?? throw new HostError("WIRING_MISSING", 404);
                if (Wiring.Widened(userNode, provider, consent)) throw new HostError("WIRING_RECONFIRM", 409);
                if (flights.Values.Count(f => f.Caller == null && f.User == userNode.Id) >= MaxFlights)
                    throw new HostError("UNAVAILABLE", 429);
                if (!provider.Up) throw new HostError("PROVIDER_STOPPED", 409);

                var dispatched = Wiring.Dispatch(userNode, provider, wiringDoc, consent, userNode.Id)
                    ?? throw new HostError(Refusal(Wiring.Status(userNode, provider, consent), provider), 409);

                var worker = Worker(calKey, provider.Generation);
                WiringPage? callee = null;
                AppLease providerLease;
                if (worker is { } w) providerLease = w.Lease;
                else
                {
                    callee = ReadyPage(calKey, provider.Generation) ?? throw new HostError("PROVIDER_STOPPED", 409);
                    providerLease = callee.Lease;
                }
                var structure = providerLease.Provides.FirstOrDefault(p => p.Interface == Admission.CalendarReminderInterface)?
                    .Operations.FirstOrDefault(o => o.Name == "syncManagedReminders")
                    ?? throw new HostError("INTERFACE_NOT_DECLARED", 400);
                // R-7 / R-27 / D-150: Respect STORAGE_PAUSED consistently on both sides.
                storage?.Require(StorageWork.Change);
                if (!Shaped(input, structure.Input, MaxWriteWireBody) || (worker != null && !Written(input)))
                    throw new HostError("BAD_INPUT", 400);

                var call = new WiringCall(consent, userNode.Generation, provider.Generation);
                flight = new Flight(++flightSequence, userNode.Id, null, callee, worker?.Worker, call, Admission.CalendarReminderInterface, structure);
                flights.Add(flight.Id, flight);
                if (worker is { } target)
                    target.Worker.Call(Admission.CalendarReminderInterface, "syncManagedReminders", input.Clone(), WiringLimit,
                        (end, output) => AnswerWorker(flight, end, output),
                        callerIdentity: dispatched.CallerIdentity,
                        callerTrustedProxy: true);
                else
                    callee!.Deliver(new WiringRequest(flight.Id, Admission.CalendarReminderInterface, "syncManagedReminders", input.Clone(), dispatched.CallerIdentity));
            }

            JsonElement reply;
            try { reply = await flight.Done.Task.WaitAsync(WiringLimit, token).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                lock (crossApp) flights.Remove(flight.Id);
                throw error is TimeoutException ? new HostError("PROVIDER_FAILED", 504) : new HostError("REVOKED", 403);
            }
            receipt = RearviewSlotEvent.ObserveOk;
            var status = reply.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
            var ok = status == "ok";
            var synced = reply.TryGetProperty("synced", out var syEl) && syEl.TryGetInt32(out var sy) ? sy : 0;
            var removed = reply.TryGetProperty("removed", out var rmEl) && rmEl.TryGetInt32(out var rm) ? rm : 0;
            var rev = reply.TryGetProperty("revision", out var rvEl) && rvEl.TryGetInt64(out var rv) ? rv : 0L;
            var code = !ok && reply.TryGetProperty("refused", out var rfEl) && rfEl.ValueKind == JsonValueKind.String ? rfEl.GetString() : null;
            var detail = !ok && reply.TryGetProperty("detail", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
            return new LedgerCalendarSyncResult(ok, status, synced, removed, rev, code, detail);
        }
        catch (HostError err)
        {
            if (err.Code != "WIRING_ENDED" && err.HttpStatus != 504) receipt = RearviewSlotEvent.ObserveFail;
            throw;
        }
        finally
        {
            if (trail != null)
            {
                rearview?.Mark(trail, RearviewWaypoint.AppWire, receipt);
                rearview?.MarkCollapsed(trail, RearviewFamily.App, receipt);
                rearview?.Finish(trail);
            }
        }
    }

    public CalendarWiringStatus CalendarStatus()
    {
        if (unavailable)
            return new("unavailable", null, null, "日历", "", 0, 0, null, 0);
        lock (crossApp)
        {
            var wbId = BundledWorkbenchIdentity();
            var calId = BundledCalendarIdentity();
            if (wbId == null || calId == null)
                return new("unavailable", null, null, "日历", "", 0, 0, null, 0);
            var wbKey = Key(wbId);
            if (!slots.TryGetValue(wbKey, out var wbSlot))
                return new("unavailable", Key(calId), calId, "日历", "", 0, 0, wbKey, 0);
            var wbNode = wbSlot.Service.WiringNode(serving: true);
            if (wbNode.State != "active" || wbNode.Pending)
                return new("unavailable", Key(calId), calId, "日历", "", 0, 0, wbKey, wbNode.Generation);

            var calKey = Key(calId);
            if (!slots.TryGetValue(calKey, out var calSlot))
                return new("not_installed", calKey, calId, "日历", "", 0, 0, wbKey, wbNode.Generation);

            var calState = calSlot.Service.Describe(out var meta);
            var calName = meta?.Name ?? calSlot.Label.Name;
            var calPub = calState.Publisher ?? "";
            var calRev = calState.Revision ?? 0;
            var calGen = calState.Generation ?? 0;

            if (calState.State is "fresh" or "removed")
                return new("not_installed", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);
            if (calState.State == "disabled")
                return new("disabled", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);
            if (calState.State != "active" || calState.Pending != null)
                return new("provider_stopped", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);

            var ledger = wiring;
            if (ledger == null)
                return new("unavailable", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);

            var provider = Side(calId, provider: true);
            var consent = ledger.Consents.FirstOrDefault(c =>
                c.User == wbId && c.Provider == calId &&
                c.Interface == Admission.CalendarReminderInterface && Wiring.Live(wbNode, provider, c));
            if (consent == null)
                return new("wiring_missing", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);
            if (Wiring.Widened(wbNode, provider, consent))
                return new("wiring_reconfirm", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);
            if (!provider.Up)
                return new("provider_stopped", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);

            return new("ready", calKey, calId, calName, calPub, calRev, calGen, wbKey, wbNode.Generation);
        }
    }

    // R-67. Reminder wiring transports the search, but is not a grant to read the journal.
    public ResourceProviderInfo? CalendarJournalReader(string userKey)
    {
        var calId = BundledCalendarIdentity();
        if (calId == null || !IsKey(userKey)) return null;
        return ResourceProviders(userKey).FirstOrDefault(p => p.AppIdentity == calId && p.Usable && p.DefaultReadEnabled);
    }

    public bool IsCalendarJournalReadWired(string userKey) => CalendarJournalReader(userKey) != null;

    public async Task<JsonElement> CallCalendarWiringAsync(
        string userKey,
        long userGeneration,
        string operation,
        JsonElement input,
        bool callerTrustedProxy = false,
        bool incognito = false,
        CancellationToken token = default)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw new HostError("BAD_INPUT", 400);
        if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxBody)
            throw new HostError("BAD_INPUT", 400);

        var trail = incognito ? null : rearview?.Begin(RearviewWaypoint.AppWire);
        if (trail != null) rearview?.TouchCollapsed(trail, RearviewFamily.App);
        var receipt = RearviewSlotEvent.ObserveUnknown;
        try
        {
            Flight flight;
            lock (crossApp)
            {
                if (IsUnavailable || !IsKey(userKey)) throw new HostError("DENIED", 403);
                var wbId = BundledWorkbenchIdentity();
                var calId = BundledCalendarIdentity();
                if (wbId == null || calId == null || !slots.TryGetValue(userKey, out var userSlot) || userSlot.Label.Identity != wbId)
                    throw new HostError("DENIED", 403);
                var userNode = userSlot.Service.WiringNode(serving: true);
                if (userNode.State != "active" || userNode.Pending || userNode.Generation != userGeneration)
                    throw new HostError("DENIED", 403);

                var calKey = Key(calId);
                var ledger = wiring ?? throw new HostError("UNAVAILABLE", 503);
                var providerSlot = slots.TryGetValue(calKey, out var ps) ? ps : throw new HostError("WIRING_MISSING", 404);
                var provider = Side(providerSlot.Label.Identity, provider: true);
                var consent = ledger.Consents.FirstOrDefault(c =>
                    c.User == userNode.Id && Key(c.Provider) == calKey &&
                    c.Interface == Admission.CalendarReminderInterface && Wiring.Live(userNode, provider, c))
                    ?? throw new HostError("WIRING_MISSING", 404);
                if (Wiring.Widened(userNode, provider, consent)) throw new HostError("WIRING_RECONFIRM", 409);
                if (flights.Values.Count(f => f.Caller == null && f.User == userNode.Id) >= MaxFlights)
                    throw new HostError("UNAVAILABLE", 429);
                if (!provider.Up) throw new HostError("PROVIDER_STOPPED", 409);

                var dispatched = Wiring.Dispatch(userNode, provider, ledger, consent, userNode.Id)
                    ?? throw new HostError(Refusal(Wiring.Status(userNode, provider, consent), provider), 409);

                var worker = Worker(calKey, provider.Generation);
                WiringPage? callee = null;
                AppLease providerLease;
                if (worker is { } w)
                {
                    providerLease = w.Lease;
                }
                else
                {
                    callee = ReadyPage(calKey, provider.Generation) ?? throw new HostError("PROVIDER_STOPPED", 409);
                    providerLease = callee.Lease;
                }
                var structure = providerLease.Provides.FirstOrDefault(p => p.Interface == Admission.CalendarReminderInterface)?
                    .Operations.FirstOrDefault(o => o.Name == operation)
                    ?? throw new HostError("INTERFACE_NOT_DECLARED", 400);
                // R-7 / R-27: Writes check storage pause, except dismissing an inbox reminder (physical delete).
                var isDismiss = operation == "resolveReminder" &&
                    input.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String && actEl.GetString() == "dismiss";
                if (structure.Effect == "write" && !isDismiss)
                    storage?.Require(StorageWork.Change);
                if (!Shaped(input, structure.Input) || (worker != null && !Written(input)))
                    throw new HostError("BAD_INPUT", 400);

                var call = new WiringCall(consent, userNode.Generation, provider.Generation);
                flight = new Flight(++flightSequence, userNode.Id, null, callee, worker?.Worker, call, Admission.CalendarReminderInterface, structure);
                flights.Add(flight.Id, flight);
                if (worker is { } target)
                    target.Worker.Call(Admission.CalendarReminderInterface, operation, input.Clone(), WiringLimit,
                        (end, output) => AnswerWorker(flight, end, output),
                        callerIdentity: dispatched.CallerIdentity,
                        callerTrustedProxy: callerTrustedProxy);
                else
                    callee!.Deliver(new WiringRequest(flight.Id, Admission.CalendarReminderInterface, operation, input.Clone(), dispatched.CallerIdentity));
            }
            JsonElement result;
            try { result = await flight.Done.Task.WaitAsync(WiringLimit, token).ConfigureAwait(false); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                // Its answer is no longer wanted. Left in place it would count against the limit for good.
                lock (crossApp) flights.Remove(flight.Id);
                throw error is TimeoutException ? new HostError("PROVIDER_FAILED", 504) : new HostError("REVOKED", 403);
            }
            receipt = RearviewSlotEvent.ObserveOk;
            return result;
        }
        catch (HostError err)
        {
            if (err.Code != "WIRING_ENDED" && err.HttpStatus != 504) receipt = RearviewSlotEvent.ObserveFail;
            throw;
        }
        finally
        {
            if (trail != null)
            {
                rearview?.Mark(trail, RearviewWaypoint.AppWire, receipt);
                rearview?.MarkCollapsed(trail, RearviewFamily.App, receipt);
                rearview?.Finish(trail);
            }
        }
    }

    private string CalendarPrivateFolder => Path.Combine(home, "bundled-" + CalendarPackageId + "-v1", "private");

    /// <summary>
    /// Calendar R-4 §4. Whether the user marked this day as local-only, read from the month file itself. The answer is
    /// yes whenever the file is there but cannot be understood.
    /// </summary>
    public bool IsCalendarDayLocalOnly(string date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return true;
        try
        {
            var file = Path.Combine(CalendarPrivateFolder, "days", date[..7] + ".json");
            if (!File.Exists(file)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            if (!doc.RootElement.TryGetProperty("days", out var days) || days.ValueKind != JsonValueKind.Object) return true;
            if (!days.TryGetProperty(date, out var day)) return false;
            return day.ValueKind != JsonValueKind.Object ||
                day.TryGetProperty("sensitivity", out var mark) &&
                !(mark.ValueKind == JsonValueKind.String && mark.ValueEquals("public"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// R-38, R-46, D-121. Zero-spawn read-only summary of today's due reminders, pending inbox count,
    /// and journal presence read directly from the bundled Calendar's private folder without starting its worker.
    /// </summary>
    public CalendarSummaryView ReadCalendarSummaryNoSpawn(string? localDate = null)
    {
        var today = !string.IsNullOrWhiteSpace(localDate) && DateOnly.TryParseExact(localDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var status = CalendarStatus();
        if (status.CalendarKey == null || status.State is "unavailable" or "not_installed" or "disabled")
            return new(false, false, status.CalendarKey, today, 0, 0, false, [], []);

        var running = status.State is "ready" or "wiring_missing" or "wiring_reconfirm";
        var privDir = CalendarPrivateFolder;
        var hasTodayJournal = false;
        var dueToday = new List<CalendarSummaryReminderView>();
        var pending = new List<CalendarSummaryReminderView>();

        try
        {
            var indexFile = Path.Combine(privDir, "index.json");
            if (File.Exists(indexFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(indexFile));
                if (doc.RootElement.TryGetProperty("days", out var daysEl) && daysEl.ValueKind == JsonValueKind.Object &&
                    daysEl.TryGetProperty(today, out var dayEl) && dayEl.ValueKind == JsonValueKind.Object)
                {
                    var hasBody = dayEl.TryGetProperty("hasBody", out var hb) && hb.ValueKind == JsonValueKind.True;
                    var mom = dayEl.TryGetProperty("momentCount", out var mc) && mc.ValueKind == JsonValueKind.Number && mc.TryGetInt32(out var n) && n > 0;
                    hasTodayJournal = hasBody || mom;
                }
            }

            var remFile = Path.Combine(privDir, "reminders.json");
            if (File.Exists(remFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(remFile));
                if (doc.RootElement.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                {
                    var targetDate = DateOnly.ParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    foreach (var el in itemsEl.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        var st = Str(el, "status");
                        var id = Str(el, "id");
                        var title = Str(el, "title");
                        var date = Str(el, "date");
                        var time = Str(el, "time");
                        var source = Str(el, "source", "manual");
                        var sourceLabel = Str(el, "sourceLabel", "我建的");
                        var recurrence = Str(el, "recurrence", "none");
                        var sessPtr = OptStr(el, "sessionPointer");
                        var row = new CalendarSummaryReminderView(id, title, date, time, st, source, sourceLabel, recurrence, sessPtr);
                        if (st == "pending")
                        {
                            pending.Add(row);
                        }
                        else if (st == "active" && !DoneOnNoSpawn(el, recurrence, today) && MatchesDateNoSpawn(el, date, recurrence, targetDate))
                        {
                            dueToday.Add(row);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Summary stays best-effort and never blocks Host UI.
        }

        dueToday.Sort((a, b) => string.CompareOrdinal(a.Time, b.Time));
        return new(true, running, status.CalendarKey, today, dueToday.Count, pending.Count, hasTodayJournal,
            [.. dueToday.Take(12)], [.. pending.Take(20)]);

        static string Str(JsonElement o, string name, string fallback = "") =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
        static string? OptStr(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static bool DoneOnNoSpawn(JsonElement el, string recurrence, string date) =>
            recurrence != "none" && el.TryGetProperty("doneDates", out var done) && done.ValueKind == JsonValueKind.Array &&
            done.EnumerateArray().Any(d => d.ValueKind == JsonValueKind.String && d.ValueEquals(date));
        static bool MatchesDateNoSpawn(JsonElement el, string dateStr, string recurrence, DateOnly target)
        {
            if (!DateOnly.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var origin))
                return false;
            var adv = el.TryGetProperty("advanceDays", out var advEl) && advEl.ValueKind == JsonValueKind.Number && advEl.TryGetInt32(out var a) && a is > 0 and <= 30 ? a : 0;
            var effectiveTarget = adv > 0 ? target.AddDays(adv) : target;
            if (origin == effectiveTarget) return true;
            if (effectiveTarget < origin) return false;
            return recurrence switch
            {
                "daily" => true,
                "weekly" => origin.DayOfWeek == effectiveTarget.DayOfWeek,
                "monthly" => effectiveTarget.Day == Math.Min(origin.Day, DateTime.DaysInMonth(effectiveTarget.Year, effectiveTarget.Month)),
                "quarterly" => ((effectiveTarget.Year - origin.Year) * 12 + (effectiveTarget.Month - origin.Month)) is >= 0 and var mdiff && mdiff % 3 == 0 &&
                    effectiveTarget.Day == Math.Min(origin.Day, DateTime.DaysInMonth(effectiveTarget.Year, effectiveTarget.Month)),
                "yearly" => effectiveTarget.Month == origin.Month && effectiveTarget.Day == Math.Min(origin.Day, DateTime.DaysInMonth(effectiveTarget.Year, effectiveTarget.Month)),
                "lunar_yearly" => MatchesLunarNoSpawn(el, effectiveTarget),
                _ => false
            };
        }
        static bool MatchesLunarNoSpawn(JsonElement el, DateOnly target)
        {
            if (!el.TryGetProperty("lunarMonth", out var lmEl) || !lmEl.TryGetInt32(out var lm) ||
                !el.TryGetProperty("lunarDay", out var ldEl) || !ldEl.TryGetInt32(out var ld))
                return false;
            var wantLeap = el.TryGetProperty("lunarLeap", out var llEl) && llEl.ValueKind == JsonValueKind.True;
            try
            {
                var cal = new ChineseLunisolarCalendar();
                var dt = target.ToDateTime(TimeOnly.MinValue);
                if (dt < cal.MinSupportedDateTime || dt > cal.MaxSupportedDateTime) return false;
                var ly = cal.GetYear(dt);
                var rawM = cal.GetMonth(dt);
                var leapM = cal.GetLeapMonth(ly);
                var isLeap = false;
                var m = rawM;
                if (leapM > 0)
                {
                    if (rawM == leapM) { isLeap = true; m = rawM - 1; }
                    else if (rawM > leapM) m = rawM - 1;
                }
                if (m != lm || isLeap != wantLeap) return false;
                return cal.GetDayOfMonth(dt) == Math.Min(ld, cal.GetDaysInMonth(ly, rawM));
            }
            catch { return false; }
        }
    }
}
