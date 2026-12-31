using System.Text.Json;

namespace Longe.Core;

/// <summary>Host R-99 · D-122 · #380. Deadline writing styles for 「催一次、问一次」.</summary>
public enum DeadlineKind
{
    DateOnly,
    DateTime,
    ShortWindow,
    AlreadyExpired,
}

public enum ReminderColumnLite
{
    Todo,
    Doing,
    Review,
    Done,
    Voided,
}

public sealed record ReminderEvalState(
    ReminderColumnLite Column,
    long DeadlineKey,
    long? RemindAtMin,
    long AskAtMin,
    long? RemindedKey,
    long? AskedKey,
    bool DailyAsk,
    long? LastDailyAskDay);

public sealed record ReminderEvalOut(
    ReminderEvalState State,
    bool EmittedRemind,
    bool EmittedAsk,
    bool SuppressNotification,
    bool CallsModel,
    bool AutoDispatches,
    bool AutoVoids);

/// <summary>Pure decision core mirroring <c>Formal.ReminderPolicy</c> (reminder part) 1:1.</summary>
public static class ReminderPolicyDecisions
{
    /// <summary>R-99 (scheduleTimes). Deterministic remind/ask minute marks for all four deadline kinds.</summary>
    public static (long? RemindAtMin, long AskAtMin) ScheduleTimes(
        DeadlineKind kind, long createdAtMin, long dueAtMin, long dayBefore9amMin, long dayAfter9amMin) => kind switch
    {
        DeadlineKind.AlreadyExpired => (null, createdAtMin),
        DeadlineKind.DateOnly => (dayBefore9amMin, dayAfter9amMin),
        DeadlineKind.DateTime => (dueAtMin > 1440 ? dueAtMin - 1440 : createdAtMin, dueAtMin),
        DeadlineKind.ShortWindow => (createdAtMin + (dueAtMin > createdAtMin ? (dueAtMin - createdAtMin) / 2 : 0), dueAtMin),
        _ => (null, dueAtMin),
    };

    /// <summary>R-99 (stepReminder). Advances deadline reminder/ask state with zero model calls and zero auto-dispatch/void.</summary>
    public static ReminderEvalOut StepReminder(ReminderEvalState s, long nowMin, long todayDay, bool createdAlreadyExpired)
    {
        if (s.Column is ReminderColumnLite.Done or ReminderColumnLite.Voided or ReminderColumnLite.Review)
            return new(s, false, false, false, false, false, false);

        var alreadyAsked = s.AskedKey == s.DeadlineKey;
        var alreadyReminded = s.RemindedKey == s.DeadlineKey;
        if (nowMin >= s.AskAtMin)
        {
            if (!alreadyAsked)
            {
                var next = s with
                {
                    AskedKey = s.DeadlineKey,
                    LastDailyAskDay = s.DailyAsk ? todayDay : s.LastDailyAskDay,
                };
                return new(next, false, true, createdAlreadyExpired, false, false, false);
            }
            if (s.DailyAsk && s.LastDailyAskDay != todayDay)
            {
                var next = s with { LastDailyAskDay = todayDay };
                return new(next, false, true, false, false, false, false);
            }
            return new(s, false, false, false, false, false, false);
        }

        if (s.RemindAtMin is { } rAt && nowMin >= rAt && !alreadyReminded && !alreadyAsked)
        {
            var next = s with { RemindedKey = s.DeadlineKey };
            return new(next, true, false, false, false, false, false);
        }
        return new(s, false, false, false, false, false, false);
    }

    /// <summary>Parses a local-timezone deadline string (<c>YYYY-MM-DD</c> or <c>YYYY-MM-DDTHH:mm</c>) and computes its remind/ask timestamps.</summary>
    public static (DeadlineKind Kind, long? RemindAtMs, long AskAtMs, long DueAtMs)? ComputeLocalSchedule(
        string? dueSpec, long createdAtMs, TimeZoneInfo tz)
    {
        if (string.IsNullOrWhiteSpace(dueSpec)) return null;
        var trimmed = dueSpec.Trim();
        var createdLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(createdAtMs), tz);
        var createdMin = createdAtMs / 60_000;

        if (trimmed.Length == 10 && DateOnly.TryParseExact(trimmed, "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dateOnly))
        {
            var endOfDayLocal = new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 23, 59, 0, DateTimeKind.Unspecified);
            var endOfDayUtc = LocalToUtc(endOfDayLocal, tz);
            var dayBefore9 = LocalToUtc(new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 9, 0, 0, DateTimeKind.Unspecified).AddDays(-1), tz);
            var dayAfter9 = LocalToUtc(new DateTime(dateOnly.Year, dateOnly.Month, dateOnly.Day, 9, 0, 0, DateTimeKind.Unspecified).AddDays(1), tz);

            var dueAtMs = endOfDayUtc.ToUnixTimeMilliseconds();
            var dueMin = dueAtMs / 60_000;
            var after9Min = dayAfter9.ToUnixTimeMilliseconds() / 60_000;
            var before9Min = dayBefore9.ToUnixTimeMilliseconds() / 60_000;

            if (createdAtMs >= dayAfter9.ToUnixTimeMilliseconds())
                return (DeadlineKind.AlreadyExpired, null, createdAtMs, dueAtMs);
            if (dueMin - createdMin < 2880) // < 2 days
            {
                var (r, _) = ScheduleTimes(DeadlineKind.ShortWindow, createdMin, after9Min, before9Min, after9Min);
                return (DeadlineKind.ShortWindow, r * 60_000, dayAfter9.ToUnixTimeMilliseconds(), dueAtMs);
            }
            var (rDate, aDate) = ScheduleTimes(DeadlineKind.DateOnly, createdMin, dueMin, before9Min, after9Min);
            return (DeadlineKind.DateOnly, rDate * 60_000, aDate * 60_000, dueAtMs);
        }

        if (DateTime.TryParseExact(trimmed, ["yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss"],
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var localDt))
        {
            var dueUtc = LocalToUtc(DateTime.SpecifyKind(localDt, DateTimeKind.Unspecified), tz);
            var dueAtMs = dueUtc.ToUnixTimeMilliseconds();
            var dueMin = dueAtMs / 60_000;
            if (createdAtMs >= dueAtMs)
                return (DeadlineKind.AlreadyExpired, null, createdAtMs, dueAtMs);
            if (dueMin - createdMin < 2880)
            {
                var (r, a) = ScheduleTimes(DeadlineKind.ShortWindow, createdMin, dueMin, 0, 0);
                return (DeadlineKind.ShortWindow, r * 60_000, a * 60_000, dueAtMs);
            }
            var (rDt, aDt) = ScheduleTimes(DeadlineKind.DateTime, createdMin, dueMin, 0, 0);
            return (DeadlineKind.DateTime, rDt * 60_000, aDt * 60_000, dueAtMs);
        }
        return null;
    }

    private static DateTimeOffset LocalToUtc(DateTime unspecifiedLocal, TimeZoneInfo tz)
    {
        if (tz.IsInvalidTime(unspecifiedLocal))
            unspecifiedLocal = unspecifiedLocal.AddHours(1);
        var offset = tz.GetUtcOffset(unspecifiedLocal);
        return new DateTimeOffset(unspecifiedLocal, offset).ToUniversalTime();
    }
}

/// <summary>Host R-99 · D-122 · #380. System notification kind for global disturbance budget.</summary>
public enum NotificationKind
{
    UserSendApproval,
    AutoDispatchApproval,
    Remind,
    Ask,
    Proposal,
}

public sealed record NotificationEvalEnv(
    bool Enabled,
    bool ShowTitles,
    bool QuietHours,
    int DailyBudgetUsed,
    long SinceLastUserSendMin,
    bool HasHigherPriorityQueued);

public enum NotificationOutcomeKind
{
    EmitImmediate,
    DeferToMorning,
    InboxOnly,
}

public sealed record NotificationDecision(NotificationOutcomeKind Kind, bool ConsumesBudget, bool IncludeTitle);

/// <summary>Pure decision core mirroring <c>Formal.ReminderPolicy</c> (notification budget part) 1:1.</summary>
public static class NotificationPolicyDecisions
{
    public const int DailyNotificationCap = 3;

    /// <summary>R-99 (evalNotification). Enforces opt-in default, 3/day global budget, quiet hours 22:00–09:00,
    /// urgent priority over proposals, and 10-minute dedup for user-initiated send approvals.</summary>
    public static NotificationDecision Evaluate(NotificationKind kind, NotificationEvalEnv env)
    {
        if (!env.Enabled) return new(NotificationOutcomeKind.InboxOnly, false, false);
        switch (kind)
        {
            case NotificationKind.UserSendApproval:
                return env.SinceLastUserSendMin < 10
                    ? new(NotificationOutcomeKind.InboxOnly, false, false)
                    : new(NotificationOutcomeKind.EmitImmediate, false, env.ShowTitles);
            case NotificationKind.Remind:
            case NotificationKind.Ask:
            case NotificationKind.AutoDispatchApproval:
                if (env.QuietHours) return new(NotificationOutcomeKind.DeferToMorning, false, false);
                return env.DailyBudgetUsed < DailyNotificationCap
                    ? new(NotificationOutcomeKind.EmitImmediate, true, env.ShowTitles)
                    : new(NotificationOutcomeKind.InboxOnly, false, false);
            case NotificationKind.Proposal:
                if (env.QuietHours) return new(NotificationOutcomeKind.DeferToMorning, false, false);
                if (env.HasHigherPriorityQueued && env.DailyBudgetUsed + 1 >= DailyNotificationCap)
                    return new(NotificationOutcomeKind.InboxOnly, false, false);
                return env.DailyBudgetUsed < DailyNotificationCap
                    ? new(NotificationOutcomeKind.EmitImmediate, true, env.ShowTitles)
                    : new(NotificationOutcomeKind.InboxOnly, false, false);
            default:
                return new(NotificationOutcomeKind.InboxOnly, false, false);
        }
    }

    public static bool IsQuietHour(DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, tz);
        return local.Hour >= 22 || local.Hour < 9;
    }
}

public sealed record NotificationSettingsRecord(
    int Schema,
    bool Enabled,
    bool ShowTitles,
    bool AskedOnFirstDeadline,
    string SystemPermissionState, // "unknown" | "granted" | "denied"
    string? LastBudgetDate,
    int DailyBudgetUsed,
    long LastUserSendNotifyMs);

public sealed record NotificationSettingsPatch(
    bool? Enabled = null,
    bool? ShowTitles = null,
    bool? AskedOnFirstDeadline = null,
    string? SystemPermissionState = null);

public sealed record DispatchedNotification(
    string Id,
    long CreatedAtMs,
    string Kind,
    string Title,
    string Body,
    int Count,
    bool HasApproveButton = false,
    string ClickTarget = "inbox");

public sealed record NotificationPollView(
    NotificationSettingsRecord Settings,
    int PendingInboxCount,
    DispatchedNotification[] PendingDelivery);

/// <summary>Host R-99 · D-122 · #380. Manages global notification preferences, 3/day cap, quiet-hour batching,
/// desktop shell pipe dispatch, and daemon browser poll delivery with zero title leak by default.</summary>
public sealed class NotificationCenter
{
    private const string SettingsFile = "notification-settings-v1.json";
    private readonly Lock gate = new();
    private readonly string home;
    private readonly TimeProvider clock;
    private readonly TimeZoneInfo timeZone;
    private readonly StorageHealth? storage;
    private NotificationSettingsRecord settings;
    private readonly List<(NotificationKind Kind, string? OptionalTitle)> deferredMorning = [];
    private readonly List<DispatchedNotification> webPending = [];
    private long nextNotificationSeq = 1;
    private Func<DispatchedNotification, CancellationToken, Task<string?>>? shellSender;

    public NotificationCenter(string home, TimeProvider? clock = null, TimeZoneInfo? timeZone = null, StorageHealth? storage = null)
    {
        this.home = home;
        this.clock = clock ?? TimeProvider.System;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
        this.storage = storage;
        settings = LoadSettings();
    }

    public void BindShellSender(Func<DispatchedNotification, CancellationToken, Task<string?>> sender)
    {
        lock (gate) shellSender = sender;
    }

    public NotificationSettingsRecord ReadSettings()
    {
        lock (gate)
        {
            RollDayLocked(clock.GetUtcNow());
            return settings;
        }
    }

    public NotificationSettingsRecord UpdateSettings(NotificationSettingsPatch patch)
    {
        lock (gate)
        {
            RollDayLocked(clock.GetUtcNow());
            var perm = patch.SystemPermissionState is "unknown" or "granted" or "denied"
                ? patch.SystemPermissionState
                : settings.SystemPermissionState;
            settings = settings with
            {
                Enabled = patch.Enabled ?? settings.Enabled,
                ShowTitles = patch.ShowTitles ?? settings.ShowTitles,
                AskedOnFirstDeadline = patch.AskedOnFirstDeadline ?? settings.AskedOnFirstDeadline,
                SystemPermissionState = perm,
            };
            SaveSettingsLocked();
            return settings;
        }
    }

    /// <summary>Submits a batch of triggers occurring at the same instant, merging them into at most one notification
    /// respecting daily budget (3/day), quiet hours (22:00–09:00), priority (remind/ask over proposal), and no-title default.</summary>
    public async Task<DispatchedNotification?> NotifyBatchAsync(
        IReadOnlyList<(NotificationKind Kind, string? OptionalTitle)> triggers,
        CancellationToken token = default)
    {
        if (triggers.Count == 0) return null;
        DispatchedNotification? toSend = null;
        Func<DispatchedNotification, CancellationToken, Task<string?>>? sender;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            RollDayLocked(now);
            sender = shellSender;
            if (!settings.Enabled) return null;

            var quiet = NotificationPolicyDecisions.IsQuietHour(now, timeZone);
            var nowMs = now.ToUnixTimeMilliseconds();
            var sinceLastUserMin = settings.LastUserSendNotifyMs > 0 && nowMs >= settings.LastUserSendNotifyMs
                ? (nowMs - settings.LastUserSendNotifyMs) / 60_000
                : 9999;

            // User-initiated send approvals bypass budget and quiet hours (10m dedup).
            var userSend = triggers.Where(t => t.Kind == NotificationKind.UserSendApproval).ToArray();
            if (userSend.Length > 0)
            {
                var env = new NotificationEvalEnv(settings.Enabled, settings.ShowTitles, quiet,
                    settings.DailyBudgetUsed, sinceLastUserMin, false);
                var dec = NotificationPolicyDecisions.Evaluate(NotificationKind.UserSendApproval, env);
                if (dec.Kind == NotificationOutcomeKind.EmitImmediate)
                {
                    settings = settings with { LastUserSendNotifyMs = nowMs };
                    SaveSettingsLocked();
                    toSend = BuildMergedNotification(userSend, dec.IncludeTitle, nowMs);
                    webPending.Add(toSend);
                    if (webPending.Count > 32) webPending.RemoveAt(0);
                }
            }

            // Budgeted items (remind / ask / autoDispatchApproval / proposal) merge into at most one notification per moment.
            var budgeted = triggers.Where(t => t.Kind != NotificationKind.UserSendApproval).ToArray();
            if (budgeted.Length > 0 && toSend == null)
            {
                var hasUrgent = budgeted.Any(t => t.Kind is NotificationKind.Remind or NotificationKind.Ask or NotificationKind.AutoDispatchApproval);
                var repKind = hasUrgent
                    ? budgeted.First(t => t.Kind is NotificationKind.Remind or NotificationKind.Ask or NotificationKind.AutoDispatchApproval).Kind
                    : NotificationKind.Proposal;
                var env = new NotificationEvalEnv(settings.Enabled, settings.ShowTitles, quiet,
                    settings.DailyBudgetUsed, sinceLastUserMin, hasUrgent);
                var dec = NotificationPolicyDecisions.Evaluate(repKind, env);
                if (dec.Kind == NotificationOutcomeKind.DeferToMorning)
                {
                    deferredMorning.AddRange(budgeted);
                    return null;
                }
                if (dec.Kind == NotificationOutcomeKind.EmitImmediate)
                {
                    settings = settings with { DailyBudgetUsed = settings.DailyBudgetUsed + (dec.ConsumesBudget ? 1 : 0) };
                    SaveSettingsLocked();
                    toSend = BuildMergedNotification(budgeted, dec.IncludeTitle, nowMs);
                    webPending.Add(toSend);
                    if (webPending.Count > 32) webPending.RemoveAt(0);
                }
            }
        }

        if (toSend != null && sender != null)
        {
            try
            {
                var perm = await sender(toSend, token).ConfigureAwait(false);
                if (perm is "granted" or "denied")
                {
                    lock (gate)
                    {
                        if (settings.SystemPermissionState != perm)
                        {
                            settings = settings with { SystemPermissionState = perm };
                            SaveSettingsLocked();
                        }
                    }
                }
            }
            catch
            {
                // Best-effort shell dispatch; inbox still has every item.
            }
        }
        return toSend;
    }

    /// <summary>Flushes items deferred during quiet hours once morning (>= 09:00) arrives, merged into one notification.</summary>
    public Task<DispatchedNotification?> FlushDeferredMorningAsync(CancellationToken token = default)
    {
        List<(NotificationKind Kind, string? OptionalTitle)> items;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (NotificationPolicyDecisions.IsQuietHour(now, timeZone) || deferredMorning.Count == 0)
                return Task.FromResult<DispatchedNotification?>(null);
            items = [.. deferredMorning];
            deferredMorning.Clear();
        }
        return NotifyBatchAsync(items, token);
    }

    /// <summary>Drains pending browser notifications for daemon web clients (multi-tab leader calls this).</summary>
    public NotificationPollView PollForWeb(int pendingInboxCount, bool consume)
    {
        lock (gate)
        {
            RollDayLocked(clock.GetUtcNow());
            var list = webPending.ToArray();
            if (consume) webPending.Clear();
            return new NotificationPollView(settings, pendingInboxCount, list);
        }
    }

    private DispatchedNotification BuildMergedNotification(
        IReadOnlyList<(NotificationKind Kind, string? OptionalTitle)> items,
        bool includeTitle,
        long nowMs)
    {
        var count = items.Count;
        var hasRemind = items.Any(x => x.Kind == NotificationKind.Remind);
        var hasAsk = items.Any(x => x.Kind == NotificationKind.Ask);
        var hasApproval = items.Any(x => x.Kind is NotificationKind.UserSendApproval or NotificationKind.AutoDispatchApproval);
        string body;
        if (hasRemind && !hasAsk && !hasApproval && items.All(x => x.Kind == NotificationKind.Remind))
            body = count == 1 ? "有一件事明天到期" : $"有 {count} 件事快到期";
        else
            body = $"有 {count} 件事等你拍板";

        if (includeTitle)
        {
            var firstTitle = items.Select(x => x.OptionalTitle).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            if (!string.IsNullOrWhiteSpace(firstTitle))
                body += "：" + (firstTitle.Length > 40 ? firstTitle[..40] + "…" : firstTitle);
        }

        return new DispatchedNotification(
            Id: $"notif-{nowMs}-{nextNotificationSeq++}",
            CreatedAtMs: nowMs,
            Kind: items[0].Kind.ToString().ToLowerInvariant(),
            Title: "Longe",
            Body: body,
            Count: count,
            HasApproveButton: false,
            ClickTarget: "inbox");
    }

    private void RollDayLocked(DateTimeOffset nowUtc)
    {
        var today = TimeZoneInfo.ConvertTime(nowUtc, timeZone).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (settings.LastBudgetDate != today)
        {
            settings = settings with { LastBudgetDate = today, DailyBudgetUsed = 0 };
        }
    }

    private NotificationSettingsRecord LoadSettings()
    {
        var path = Path.Combine(home, SettingsFile);
        if (!File.Exists(path))
            return new NotificationSettingsRecord(1, false, false, false, "unknown", null, 0, 0);
        try
        {
            var loaded = DevelopmentProfile.Load<NotificationSettingsRecord>(home, SettingsFile, 64 * 1024);
            return loaded.Schema == 1 ? loaded : new NotificationSettingsRecord(1, false, false, false, "unknown", null, 0, 0);
        }
        catch
        {
            return new NotificationSettingsRecord(1, false, false, false, "unknown", null, 0, 0);
        }
    }

    private void SaveSettingsLocked()
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, CoreJsonContext.Strict.NotificationSettingsRecord);
            if (storage != null) storage.Save(() => { DevelopmentProfile.Write(home, SettingsFile, bytes); return true; });
            else DevelopmentProfile.Write(home, SettingsFile, bytes);
        }
        catch
        {
            // Never throw on storage pause for notification preferences.
        }
    }
}
