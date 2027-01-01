using System.Globalization;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

// D-121, Calendar R-4, R-5. Adapts ApplicationCenter's trusted `longe.calendar.reminder@1` wiring to Longe.Agent.
internal sealed class HostCalendarBridge(ApplicationCenter center, string userKey, long userGeneration) : ICalendarBridge
{
    public bool IsReminderAvailable() => center.CalendarStatus().State == "ready";

    public bool IsJournalSearchAvailable() =>
        center.CalendarStatus().State == "ready" && center.IsCalendarJournalReadWired(userKey);

    public async Task<CalendarProposalResult> ProposeReminderAsync(CalendarReminderProposalInput input, CancellationToken token)
    {
        try
        {
            var payload = new CalendarProposeReminderWire(
                input.Title, input.Date, input.Time, input.Notes, input.Recurrence,
                input.LunarMonth, input.LunarDay, input.LunarLeap,
                input.SessionPointer, input.DedupeKey, input.SourceLabel, AutoAccept: false);
            var json = JsonSerializer.SerializeToElement(payload, HostJsonContext.Compact.CalendarProposeReminderWire);
            var reply = await center.CallCalendarWiringAsync(
                userKey, userGeneration, "proposeReminder", json, callerTrustedProxy: false, incognito: false, token)
                .ConfigureAwait(false);
            var status = Str(reply, "status");
            if (status == "refused")
                return new(false, "refused", null, Str(reply, "refused", "REFUSED"), Str(reply, "detail", "日历未接受该提议。"));
            var rem = reply.TryGetProperty("reminder", out var remEl) ? ParseReminder(remEl) : null;
            if (rem != null && center.BundledCalendarIdentity() is { } identity)
                center.RecordAgentTouch(identity, Longe.Core.Admission.CalendarReminderInterface);
            return new(rem != null, status, rem, rem == null ? "PROVIDER_FAILED" : null, rem == null ? "日历返回数据不完整。" : null);
        }
        catch (HostError err)
        {
            return new(false, "refused", null, err.Code, err.Code);
        }
    }

    public async Task<CalendarResolveResult> ResolveReminderAsync(string id, string action, CancellationToken token)
    {
        try
        {
            var payload = new CalendarResolveReminderWire(id, action);
            var json = JsonSerializer.SerializeToElement(payload, HostJsonContext.Compact.CalendarResolveReminderWire);
            var reply = await center.CallCalendarWiringAsync(
                userKey, userGeneration, "resolveReminder", json, callerTrustedProxy: true, incognito: false, token)
                .ConfigureAwait(false);
            var status = Str(reply, "status");
            if (status is "refused" or "not_found")
                return new(false, status, null, Str(reply, "refused", status), Str(reply, "detail", "未能处理该条提醒。"));
            var rem = reply.TryGetProperty("reminder", out var remEl) ? ParseReminder(remEl) : null;
            return new(true, status, rem);
        }
        catch (HostError err)
        {
            return new(false, "refused", null, err.Code, err.Code);
        }
    }

    public async Task<CalendarJournalSearchResult> SearchJournalAsync(
        string query, string? fromDate, string? toDate, int limit, string maxSensitivity, CancellationToken token)
    {
        try
        {
            var reader = center.CalendarJournalReader(userKey);
            if (reader == null)
                return new(false, [], 0, "WIRING_MISSING", "未接通日历日志读取权限。");
            var revision = center.AgentReadRevision(reader.AppIdentity);
            var blocked = center.BlockedAgentContainers(reader.AppIdentity);
            bool StillAllowed() => center.CalendarJournalReader(userKey) == reader &&
                center.AgentReadRevision(reader.AppIdentity) == revision;
            var hits = new List<CalendarJournalHit>();
            var skipped = 0;
            limit = Math.Clamp(limit, 1, 10);
            foreach (var (from, to) in AllowedRanges(fromDate, toDate, blocked))
            {
                if (!StillAllowed()) throw new HostError("REVOKED", 403);
                var payload = new CalendarSearchJournalWire(query, from, to, limit - hits.Count, maxSensitivity);
                var json = JsonSerializer.SerializeToElement(payload, HostJsonContext.Compact.CalendarSearchJournalWire);
                var reply = await center.CallCalendarWiringAsync(
                    userKey, userGeneration, "searchJournal", json, callerTrustedProxy: true, incognito: false, token)
                    .ConfigureAwait(false);
                if (reply.TryGetProperty("skippedSecret", out var sk) && sk.TryGetInt32(out var count)) skipped += count;
                if (!reply.TryGetProperty("hits", out var rows) || rows.ValueKind != JsonValueKind.Array) continue;
                foreach (var h in rows.EnumerateArray())
                {
                    var date = Str(h, "date");
                    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
                    var sensitivity = Str(h, "sensitivity") == "public" ? "public" : "secret";
                    if (sensitivity != "public" && maxSensitivity != "secret") { skipped++; continue; }
                    var tags = h.TryGetProperty("tags", out var tEl) && tEl.ValueKind == JsonValueKind.Array
                        ? tEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                        : [];
                    hits.Add(new(date, Str(h, "title"), Str(h, "mood"), tags, sensitivity, Str(h, "snippet"), Str(h, "digest")));
                    if (hits.Count == limit) break;
                }
                if (hits.Count == limit) break;
            }
            var months = hits.Select(h => "month_" + h.Date[..7]).Distinct(StringComparer.Ordinal).ToArray();
            if (!StillAllowed() || months.Any(id => center.IsContainerBlocked(reader.AppIdentity, id)))
                throw new HostError("REVOKED", 403);
            center.RecordAgentRead(reader.AppIdentity, Longe.Core.Admission.ResourceReadInterface, months);
            return new(true, [.. hits], skipped);
        }
        catch (HostError err)
        {
            return new(false, [], 0, err.Code, err.Code);
        }
    }

    // Calendar A-7, R-67. Search allowed intervals newest first so hidden months never consume
    // the result limit or contribute to the count of skipped local-only days. Keep the worker contract.
    private static IEnumerable<(string From, string To)> AllowedRanges(string? fromDate, string? toDate, string[] blocked)
    {
        var culture = CultureInfo.InvariantCulture;
        var first = new DateOnly(2000, 1, 1);
        var last = new DateOnly(2099, 12, 31);
        if (!string.IsNullOrWhiteSpace(fromDate) && !DateOnly.TryParseExact(fromDate, "yyyy-MM-dd", culture, DateTimeStyles.None, out first)) yield break;
        if (!string.IsNullOrWhiteSpace(toDate) && !DateOnly.TryParseExact(toDate, "yyyy-MM-dd", culture, DateTimeStyles.None, out last)) yield break;
        static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var id in blocked.OrderDescending(StringComparer.Ordinal))
        {
            if (!DateOnly.TryParseExact(id + "-01", "'month_'yyyy-MM-dd", culture, DateTimeStyles.None, out var start) || start > last) continue;
            var end = start.AddDays(DateTime.DaysInMonth(start.Year, start.Month) - 1);
            if (end < first) break;
            if (end < last) yield return (Iso(end.AddDays(1)), Iso(last));
            if (start <= first) yield break;
            last = start.AddDays(-1);
        }
        if (first <= last) yield return (Iso(first), Iso(last));
    }

    private static string Str(JsonElement obj, string prop, string fallback = "") =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? fallback : fallback;

    private static string? OptStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    internal static CalendarReminderItemView? ParseReminder(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        var id = Str(obj, "id");
        if (string.IsNullOrEmpty(id)) return null;
        return new CalendarReminderItemView(
            id,
            Str(obj, "title"),
            Str(obj, "date"),
            Str(obj, "time"),
            Str(obj, "notes"),
            Str(obj, "recurrence", "none"),
            Str(obj, "status", "pending"),
            Str(obj, "source", "agent"),
            Str(obj, "sourceLabel", "Longe Agent"),
            OptStr(obj, "sessionPointer"));
    }
}
