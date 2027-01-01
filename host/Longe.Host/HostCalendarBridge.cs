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
            if (rem != null) center.RecordAgentTouch("ai.longe.calendar", Longe.Core.Admission.CalendarReminderInterface);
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
            if (!center.IsCalendarJournalReadWired(userKey))
                return new(false, [], 0, "WIRING_MISSING", "未接通日历日志读取权限。");
            var payload = new CalendarSearchJournalWire(
                query,
                string.IsNullOrWhiteSpace(fromDate) ? null : fromDate,
                string.IsNullOrWhiteSpace(toDate) ? null : toDate,
                limit,
                maxSensitivity);
            var json = JsonSerializer.SerializeToElement(payload, HostJsonContext.Compact.CalendarSearchJournalWire);
            var reply = await center.CallCalendarWiringAsync(
                userKey, userGeneration, "searchJournal", json, callerTrustedProxy: true, incognito: false, token)
                .ConfigureAwait(false);
            var hits = new List<CalendarJournalHit>();
            if (reply.TryGetProperty("hits", out var hitsEl) && hitsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hitsEl.EnumerateArray())
                {
                    if (h.ValueKind != JsonValueKind.Object) continue;
                    var tags = h.TryGetProperty("tags", out var tEl) && tEl.ValueKind == JsonValueKind.Array
                        ? tEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                        : [];
                    hits.Add(new CalendarJournalHit(
                        Str(h, "date"),
                        Str(h, "title"),
                        Str(h, "mood"),
                        tags,
                        Str(h, "sensitivity", "public"),
                        Str(h, "snippet"),
                        Str(h, "digest")));
                }
            }
            var skipped = reply.TryGetProperty("skippedSecret", out var skEl) && skEl.TryGetInt32(out var sk) ? sk : 0;
            center.RecordAgentTouch("ai.longe.calendar", Longe.Core.Admission.ResourceReadInterface);
            return new(true, [.. hits], skipped);
        }
        catch (HostError err)
        {
            return new(false, [], 0, err.Code, err.Code);
        }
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
