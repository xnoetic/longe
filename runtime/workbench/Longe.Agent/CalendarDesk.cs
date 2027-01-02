using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Memory;

namespace Longe.Agent;

// D-121, Calendar R-4, R-5, R-6.
// Host-trusted calendar bridge and Agent tools (`propose_calendar_reminder`, `search_calendar_journal`):
// - `propose_calendar_reminder`: available in normal non-incognito dialogue whenever bundled Calendar is active & wired;
//   stages reminder into Calendar's "待收提醒" inbox (`status="pending"`, autoAccept=false) and appends a lightweight
//   confirmation card (`calendarReminderProposed`) in the session journal. Max 5 proposals per turn.
// - `search_calendar_journal`: read-only journal lookup respecting per-day sensitivity (`public` vs `secret`) against
//   the live target model's EgressTrustLevel; returns non-authoritative fenced excerpts (`<calendar_journal authoritative="false">`).
// - `CreateMemoryFromCalendar`: Host-trusted manual save of user-confirmed journal excerpts into DesktopSqliteMemoryStore,
//   anchoring relative time phrases against the journal's own local calendar date.
// - `CollectCalendarFootprint`: read-only non-incognito session titles & memories for a given local date.

public sealed record CalendarReminderProposalInput(
    string Title,
    string Date,
    string Time,
    string Notes,
    string Recurrence,
    int? LunarMonth,
    int? LunarDay,
    bool? LunarLeap,
    string? SessionPointer,
    string DedupeKey,
    string SourceLabel);

public sealed record CalendarReminderItemView(
    string Id,
    string Title,
    string Date,
    string Time,
    string Notes,
    string Recurrence,
    string Status,
    string Source,
    string SourceLabel,
    string? SessionPointer);

public sealed record CalendarProposalResult(
    bool Ok,
    string Status,
    CalendarReminderItemView? Reminder = null,
    string? ErrorCode = null,
    string? Error = null);

public sealed record CalendarResolveResult(
    bool Ok,
    string Status,
    CalendarReminderItemView? Reminder = null,
    string? ErrorCode = null,
    string? Error = null);

public sealed record CalendarJournalHit(
    string Date,
    string Title,
    string Mood,
    string[] Tags,
    string Sensitivity,
    string Snippet,
    string Digest);

public sealed record CalendarJournalSearchResult(
    bool Ok,
    CalendarJournalHit[] Hits,
    int SkippedSecret,
    string? ErrorCode = null,
    string? Error = null);

public interface ICalendarBridge
{
    bool IsReminderAvailable();
    bool IsJournalSearchAvailable();
    Task<CalendarProposalResult> ProposeReminderAsync(CalendarReminderProposalInput input, CancellationToken token);
    Task<CalendarResolveResult> ResolveReminderAsync(string id, string action, CancellationToken token);
    Task<CalendarJournalSearchResult> SearchJournalAsync(
        string query, string? fromDate, string? toDate, int limit, string maxSensitivity, CancellationToken token);
}

public sealed record CalendarMemoryCreateInput(
    string Date,
    string Content,
    string? Category = null,
    string? SensitivityLevel = null,
    bool Pinned = false,
    string? MomentId = null);

public sealed record CalendarMemoryCreateResult(
    bool Ok,
    string? MemoryId = null,
    string? Category = null,
    string? SensitivityLevel = null,
    string? AnchoredSummary = null,
    string? ErrorCode = null,
    string? Error = null);

public sealed record CalendarFootprintSession(
    string SessionId,
    string Title,
    string? Project,
    string Time,
    int MessageCount);

public sealed record CalendarFootprintMemory(
    string MemoryId,
    string Category,
    string Content,
    string Time);

public sealed record CalendarFootprintView(
    string Date,
    CalendarFootprintSession[] Sessions,
    CalendarFootprintMemory[] Memories);

internal sealed record CalendarReminderNoticeRecord(
    string ReminderId,
    string Title,
    string Date,
    string Time,
    string Recurrence,
    string Notes,
    string Status,
    string SourceLabel);

internal static class CalendarTools
{
    internal const string ProposeReminder = "propose_calendar_reminder";
    internal const string SearchJournal = "search_calendar_journal";
    internal const int MaxReminderProposalsPerTurn = 5;

    private static readonly Regex DateRx = new(@"^20\d{2}-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$", RegexOptions.Compiled);
    private static readonly Regex TimeRx = new(@"^([01]\d|2[0-3]):([0-5]\d)$", RegexOptions.Compiled);

    private static bool IsDate(string value) => DateRx.IsMatch(value) &&
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal static bool Known(string name) => name is ProposeReminder or SearchJournal;

    internal static string BuildGuide(bool reminder, bool journal) => BuildGuide(reminder, journal, DateTime.Now);

    internal static string BuildGuide(bool reminder, bool journal, DateTime localNow)
    {
        if (!reminder && !journal) return "";
        // Nothing else in the prompt tells the model the date, and "明天" cannot be worked out without it.
        var parts = new List<string>(3)
        {
            $"今天是 {localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}，星期{"日一二三四五六"[(int)localNow.DayOfWeek]}（用户本地日期）。"
        };
        if (reminder)
            parts.Add("日历提醒：用户交代日程、截止时间、纪念日或农历周期事项时，按上面的本地日期推算后调用 propose_calendar_reminder 提议提醒（单轮最多 5 条；仅进入日历「待收提醒」并在对话弹出确认卡，未经用户点确认前不得声称已正式激活）。");
        if (journal)
            parts.Add("日历日志：用户询问往日日记、近期复盘或要求从日志提炼记忆时，可调用 search_calendar_journal 按需只读检索（单日开启「仅本机」锁的日志在外部云模型下自动跳过）；从日志提炼出的长期记忆必须用 propose_memory 进「建议记住」待确认队列，禁止用 save_memory 直接落库。");
        return string.Join("\n", parts);
    }

    internal sealed record ProposeReminderArgs(
        string Title,
        string Date,
        string? Time = null,
        string? Notes = null,
        string? Recurrence = null,
        int? LunarMonth = null,
        int? LunarDay = null,
        bool? LunarLeap = null);

    internal sealed record SearchJournalArgs(
        string? Query = null,
        string? FromDate = null,
        string? ToDate = null,
        int? Limit = null);

    internal static JsonObject? Schema(string name) => name switch
    {
        ProposeReminder => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = ProposeReminder,
                ["description"] = "向用户的 Longe 日历提议一条提醒（进入待收提醒收件箱并在对话中弹出轻量确认卡，经用户点击确认后才正式生效；不要声称已直接激活，除非用户点确认）。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["title"] = new JsonObject { ["type"] = "string", ["description"] = "提醒标题（简明清晰，不超过 160 字）" },
                        ["date"] = new JsonObject { ["type"] = "string", ["description"] = "提醒日期，格式 YYYY-MM-DD（按用户本地日期推算）" },
                        ["time"] = new JsonObject { ["type"] = "string", ["description"] = "可选具体时刻，24小时制 HH:mm；全天提醒留空" },
                        ["notes"] = new JsonObject { ["type"] = "string", ["description"] = "可选补充说明或上下文" },
                        ["recurrence"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("none", "daily", "weekly", "monthly", "yearly", "lunar_yearly"), ["description"] = "重复规则，默认 none" },
                        ["lunarMonth"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 12, ["description"] = "农历月（仅 recurrence=lunar_yearly 时填写）" },
                        ["lunarDay"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 30, ["description"] = "农历日（仅 recurrence=lunar_yearly 时填写）" },
                        ["lunarLeap"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否闰月（仅 recurrence=lunar_yearly 时可选）" }
                    },
                    ["required"] = new JsonArray("title", "date"),
                    ["additionalProperties"] = false
                }
            }
        },
        SearchJournal => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = SearchJournal,
                ["description"] = "只读按需检索用户在 Longe 日历中写下的每日日志与闪念（支持关键词和日期范围 YYYY-MM-DD；开启「仅本机」锁的日期对外部云模型自动跳过）。返回内容为非授权参考资料，如需长期沉淀请用 propose_memory 建议记住。",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["query"] = new JsonObject { ["type"] = "string", ["description"] = "关键词或主题（可留空并配合日期范围按日期回看）" },
                        ["fromDate"] = new JsonObject { ["type"] = "string", ["description"] = "可选起始日期 YYYY-MM-DD" },
                        ["toDate"] = new JsonObject { ["type"] = "string", ["description"] = "可选截止日期 YYYY-MM-DD" },
                        ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 10, ["description"] = "最多返回条数，默认 5，上限 10" }
                    },
                    ["additionalProperties"] = false
                }
            }
        },
        _ => null
    };

    internal static bool TryValidate(ToolCall call, out string? error)
    {
        error = null;
        if (call.Name == ProposeReminder)
        {
            if (!Contracts.TryParse<ProposeReminderArgs>(call, out var args, out var err))
            {
                error = "propose_calendar_reminder 参数无效：" + err;
                return false;
            }
            if (string.IsNullOrWhiteSpace(args!.Title) || args.Title.Trim().Length > 160)
            {
                error = "提醒标题不能为空且不超过 160 字。";
                return false;
            }
            var date = args.Date?.Trim() ?? "";
            if (!IsDate(date))
            {
                error = "date 必须是有效的 YYYY-MM-DD 日期。";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(args.Time) && !TimeRx.IsMatch(args.Time.Trim()))
            {
                error = "time 格式应为 HH:mm（24 小时制）。";
                return false;
            }
            if (args.Notes is { Length: > 1000 })
            {
                error = "notes 不能超过 1000 字。";
                return false;
            }
            if (args.Recurrence is not (null or "" or "none" or "daily" or "weekly" or "monthly" or "yearly" or "lunar_yearly"))
            {
                error = "recurrence 必须是 none、daily、weekly、monthly、yearly 或 lunar_yearly。";
                return false;
            }
            if (args.Recurrence == "lunar_yearly" && (args.LunarMonth is null or < 1 or > 12 || args.LunarDay is null or < 1 or > 30))
            {
                error = "农历年重复必须提供有效的 lunarMonth（1-12）与 lunarDay（1-30）。";
                return false;
            }
            return true;
        }
        if (call.Name == SearchJournal)
        {
            if (!Contracts.TryParse<SearchJournalArgs>(call, out var args, out var err))
            {
                error = "search_calendar_journal 参数无效：" + err;
                return false;
            }
            if (string.IsNullOrWhiteSpace(args!.Query) && string.IsNullOrWhiteSpace(args.FromDate) && string.IsNullOrWhiteSpace(args.ToDate))
            {
                error = "至少需要提供 query 或 fromDate/toDate 之一。";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(args.FromDate) && !IsDate(args.FromDate.Trim()))
            {
                error = "fromDate 应为 YYYY-MM-DD。";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(args.ToDate) && !IsDate(args.ToDate.Trim()))
            {
                error = "toDate 应为 YYYY-MM-DD。";
                return false;
            }
            if (args.Limit is < 1 or > 10)
            {
                error = "limit 必须在 1 到 10 之间。";
                return false;
            }
            return true;
        }
        return false;
    }
}

public sealed partial class AgentDesk
{
    private (bool Reminder, bool JournalSearch) CalendarToolsEnabledFor(Conversation s, IModel model, string executor)
    {
        if (executor != "longe" || s.Tutorial || s.Incognito || !model.Profile.Dialogue || !model.Profile.SupportsTools)
            return (false, false);
        var cal = binding.Calendar;
        if (cal == null) return (false, false);
        return (cal.IsReminderAvailable(), cal.IsJournalSearchAvailable());
    }

    private async Task<string> ExecuteCalendarToolAsync(Job job, ToolCall call, string stepKey)
    {
        var s = job.Session;
        var cal = binding.Calendar;

        // A refused call leaves its own result behind too, so the session never shows a tool without an end.
        string Refuse(string code, string error)
        {
            lock (sync)
            {
                Check(job);
                log.Append(s, new Note("toolResult", error, job.Id, Step: stepKey, Code: code, Generation: binding.Generation));
            }
            return Wire.Text(new CalendarProposalResult(false, "refused", null, code, error));
        }
        if (cal == null) return Refuse("UNAVAILABLE", "日历未就绪或未接线。");

        if (call.Name == CalendarTools.ProposeReminder)
        {
            var args = Contracts.Parse<CalendarTools.ProposeReminderArgs>(call);
            string sessionId;
            string dedupeKey;
            lock (sync)
            {
                Check(job);
                if (s.Incognito)
                    return Refuse("INCOGNITO", "无痕会话禁止向日历提议提醒。");
                if (job.TurnCalendarReminderProposals >= CalendarTools.MaxReminderProposalsPerTurn)
                    return Refuse("TURN_LIMIT", "单轮最多提议 5 条日历提醒。");
                binding.Space.RequireChange();
                sessionId = s.Id;
                dedupeKey = Wire.Hash(Encoding.UTF8.GetBytes($"{s.Id}|{job.Id}|{args.Date.Trim()}|{args.Time?.Trim() ?? ""}|{args.Title.Trim()}|{args.Recurrence?.Trim()}|{args.LunarMonth}|{args.LunarDay}|{args.LunarLeap}"));
            }

            var req = new CalendarReminderProposalInput(
                Title: args.Title.Trim(),
                Date: args.Date.Trim(),
                Time: (args.Time ?? "").Trim(),
                Notes: (args.Notes ?? "").Trim(),
                Recurrence: string.IsNullOrWhiteSpace(args.Recurrence) ? "none" : args.Recurrence.Trim(),
                LunarMonth: args.LunarMonth,
                LunarDay: args.LunarDay,
                LunarLeap: args.LunarLeap,
                SessionPointer: $"longe://session/{sessionId}",
                DedupeKey: dedupeKey,
                SourceLabel: "Longe Agent");

            var res = await cal.ProposeReminderAsync(req, job.Cancel.Token).ConfigureAwait(false);
            lock (sync)
            {
                Check(job);
                if (res.Ok && res.Reminder is { } rem)
                {
                    job.TurnCalendarReminderProposals++;
                    log.Append(s, new Note(
                        "calendarReminderProposed",
                        Text: $"{rem.Date}{(string.IsNullOrEmpty(rem.Time) ? "" : " " + rem.Time)} · {rem.Title}",
                        Task: job.Id,
                        Step: stepKey,
                        Generation: binding.Generation,
                        CalendarReminder: new CalendarReminderNoticeRecord(
                            ReminderId: rem.Id,
                            Title: rem.Title,
                            Date: rem.Date,
                            Time: rem.Time,
                            Recurrence: rem.Recurrence,
                            Notes: rem.Notes,
                            Status: rem.Status,
                            SourceLabel: rem.SourceLabel)));
                    log.Append(s, new Note("toolResult", $"已提交日历提醒提议（待确认）：{rem.Date} {rem.Title}", job.Id, Step: stepKey, Generation: binding.Generation));
                    return Wire.Text(new CalendarProposalResult(true, res.Status, rem));
                }
                log.Append(s, new Note("toolResult", $"日历提醒提议未受理：{res.ErrorCode}", job.Id, Step: stepKey, Code: res.ErrorCode, Generation: binding.Generation));
                return Wire.Text(new CalendarProposalResult(false, res.Status, null, res.ErrorCode, res.Error));
            }
        }

        if (call.Name == CalendarTools.SearchJournal)
        {
            var args = Contracts.Parse<CalendarTools.SearchJournalArgs>(call);
            string maxSensTag;
            lock (sync)
            {
                Check(job);
                if (s.Incognito)
                    return Refuse("INCOGNITO", "无痕会话禁止检索日历日志。");
                job.TurnHadExternalOrToolOutput = true;
                var maxSens = DesktopEgressTrustMapper.MaxAllowedSensitivity(job.Model);
                maxSensTag = maxSens >= SensitivityLevel.Secret ? "secret" : "public";
            }

            // R-67. Track the journal like other app reads until the next model request.
            var reader = job.BundledReadApps.FirstOrDefault(p =>
                p.AppIdentity.StartsWith("ai.longe.calendar@", StringComparison.Ordinal));
            var resources = binding.ExternalResources;
            if (reader == null || resources == null || !job.CalendarJournalToolEnabled)
                return Refuse("REVOKED", "日历日志读取权限已关闭。");
            var revision = resources.AgentReadRevision(reader.AppIdentity);
            var res = await cal.SearchJournalAsync(
                (args.Query ?? "").Trim(),
                args.FromDate?.Trim(),
                args.ToDate?.Trim(),
                Math.Clamp(args.Limit ?? 5, 1, 10),
                maxSensTag,
                job.Cancel.Token).ConfigureAwait(false);

            lock (sync)
            {
                Check(job);
                if (!res.Ok)
                {
                    log.Append(s, new Note("toolResult", $"日历日志检索未通过：{res.ErrorCode}", job.Id, Step: stepKey, Code: res.ErrorCode, Generation: binding.Generation));
                    return Wire.Text(new CalendarJournalSearchResult(false, [], 0, res.ErrorCode, res.Error));
                }
                if (!BundledReadCurrent(resources, reader, job, job.Cancel.Token, revision) ||
                    res.Hits.Any(h => h.Date.Length < 7 || resources.IsContainerBlocked(reader.AppIdentity, "month_" + h.Date[..7])))
                    return Refuse("REVOKED", "日历日志读取权限已更改。");
                TrackBundledRead(job, reader, revision, res.Hits.Select(h => "month_" + h.Date[..7]));
                var raisedSecret = res.Hits.Any(h => string.Equals(h.Sensitivity, "secret", StringComparison.OrdinalIgnoreCase))
                    && SensitivityLevel.Secret > s.WatermarkLevel
                    ? SensitivityLevel.Secret
                    : (SensitivityLevel?)null;
                log.Append(s, new Note(
                    "toolResult",
                    $"日历日志命中 {res.Hits.Length} 篇" + (res.SkippedSecret > 0 ? $"（跳过仅本机 {res.SkippedSecret} 篇）" : ""),
                    job.Id,
                    Step: stepKey,
                    Generation: binding.Generation,
                    Watermark: raisedSecret));

                // Render strict non-authoritative fence bounded to 8 KiB total (D-121 R-4 §3).
                var sb = new StringBuilder();
                sb.AppendLine("<calendar_journal authoritative=\"false\">");
                if (res.SkippedSecret > 0)
                    sb.AppendLine($"[提示：因当前模型外发信任级别限制，已跳过 {res.SkippedSecret} 篇标记为「仅本机」的日志。]");
                if (res.Hits.Length == 0)
                {
                    sb.AppendLine("（未命中匹配的日历日志。）");
                }
                else
                {
                    const int maxTotalBytes = 8 * 1024 - 256;
                    foreach (var hit in res.Hits)
                    {
                        var safeTitle = EscapeFence(hit.Title);
                        var safeSnippet = EscapeFence(hit.Snippet);
                        var tagLine = hit.Tags.Length > 0 ? " #" + string.Join(" #", hit.Tags.Select(EscapeFence)) : "";
                        var block = $"[{hit.Date}] {safeTitle}{tagLine}\n{safeSnippet}\n---\n";
                        if (Encoding.UTF8.GetByteCount(sb.ToString()) + Encoding.UTF8.GetByteCount(block) > maxTotalBytes) break;
                        sb.Append(block);
                    }
                }
                sb.Append("</calendar_journal>");
                return sb.ToString();
            }
        }

        throw new DeskError("DENIED");

        static string EscapeFence(string raw) => raw
            .Replace("<calendar_journal", "&lt;calendar_journal", StringComparison.OrdinalIgnoreCase)
            .Replace("</calendar_journal", "&lt;/calendar_journal", StringComparison.OrdinalIgnoreCase);
    }

    // ---- Host-trusted Calendar <-> Memory & Footprint bridges (D-121 R-4, R-6) ----

    public CalendarMemoryCreateResult CreateMemoryFromCalendar(CalendarMemoryCreateInput input)
    {
        if (input == null || string.IsNullOrWhiteSpace(input.Content) || string.IsNullOrWhiteSpace(input.Date))
            return new(false, ErrorCode: "BAD_INPUT", Error: "日期或内容不能为空。");
        if (!DateOnly.TryParseExact(input.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var journalDate))
            return new(false, ErrorCode: "BAD_INPUT", Error: "日志日期格式应为 YYYY-MM-DD。");

        lock (sync)
        {
            if (closed) return new(false, ErrorCode: "UNAVAILABLE", Error: "工作台未就绪。");
            binding.Space.RequireChange();

            var content = Wire.Plain(input.Content, 8000).Trim();
            var category = DesktopMemoryTools.ParseCategory(input.Category, MemoryCategory.Context);
            var sens = ParseSensitivityOrDefault(input.SensitivityLevel, SensitivityLevel.Public);
            var tzId = DesktopMemoryEngine.LocalTimeZoneId();
            var tz = TimeZoneInfo.Local;
            // D-121 R-4 §1: Anchor relative dates (e.g. "明天", "下周三") against the JOURNAL's own calendar date!
            var localNoon = journalDate.ToDateTime(new TimeOnly(12, 0));
            var anchorBase = new DateTimeOffset(localNoon, tz.GetUtcOffset(localNoon));
            var anchors = MemoryTimeAnchorParser.Parse(content, anchorBase, tzId);

            // Prefix clean origin stamp if not already present so the user sees which journal date it came from.
            var storedContent = content.StartsWith($"[日历 {input.Date.Trim()}]", StringComparison.Ordinal)
                ? content
                : $"[日历 {input.Date.Trim()}] {content}";
            if (storedContent.Length > 8000) storedContent = storedContent[..8000];

            var record = new MemoryRecord(
                MemoryId: $"mem_{Guid.NewGuid():N}",
                TenantId: MemoryPartition.DesktopTenantId,
                ClientAppId: MemoryPartition.DesktopClientAppId,
                AccountId: DesktopMemoryEngine.LocalProfileId,
                ScopeKind: MemoryScopeKind.Global,
                ScopeId: string.Empty,
                Category: category,
                Content: storedContent,
                ContentSha256: MemoryContentDigest.ComputeSha256(storedContent),
                Pinned: input.Pinned,
                PinOrder: 0,
                SourceSessionId: null,
                SourceSeq: null,
                SensitivityLevel: sens,
                AutoSaved: false,
                TimeZoneId: anchors.TimeZoneId,
                OriginAnchorsJson: anchors.ToJson(),
                Status: MemoryLifecycleStatus.Active,
                SupersededBy: null,
                ConsolidationBatchId: null,
                ArchivedAtUtc: null,
                TokensText: MemoryTokenizer.BuildTokensText(storedContent),
                CreatedAtUtc: Now,
                UpdatedAtUtc: Now);

            var globalPartition = MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId);
            if (record.Pinned && WouldExceedPinnedBudget(globalPartition, record))
                return new(false, ErrorCode: "PINNED_BUDGET_EXCEEDED", Error: "置顶核心记忆超出 2 KiB 上限，请取消其他置顶后再试。");

            Memory.Store.CreateMemoryAsync(record).GetAwaiter().GetResult();
            var anchorText = anchors.Anchors.Count > 0
                ? string.Join("，", anchors.Anchors.Select(a => $"{a.Phrase} → {a.ResolvedDate}"))
                : $"锚定基准日 {anchors.BaseDate}";
            return new(true, record.MemoryId, category.ToString().ToLowerInvariant(), sens.ToString(), anchorText);
        }
    }

    public CalendarFootprintView CollectCalendarFootprint(string date)
    {
        if (!DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetDate))
            return new(date, [], []);

        string[] sessionIds;
        lock (sync)
        {
            if (closed) return new(date, [], []);
            sessionIds = log.List().Where(id => !log.IsDeletionReserved(id)).ToArray();
        }

        var tz = TimeZoneInfo.Local;
        var sessions = new List<CalendarFootprintSession>();
        using (var readLog = new Journal(binding.Store, binding.Identity, time, binding.Owners, binding.Space))
        {
            foreach (var id in sessionIds)
            {
                Conversation s;
                try { s = readLog.Read(id); }
                catch { continue; }
                // R-6 §1: Strictly exclude incognito, tutorial, and blank sessions!
                if (s.Incognito || s.Tutorial || s.Blank) continue;
                var visibleAfter = Math.Max(s.Origin?.RedactedThrough ?? 0,
                    s.Events.LastOrDefault(e => e.Item.Kind == "revoke")?.Seq ?? 0);
                var dayMsgs = s.Events
                    .Where(e => e.Seq > visibleAfter && e.Item.Kind is "accepted" or "steerDelivered" or "answer")
                    .Select(e => TimeZoneInfo.ConvertTime(e.Time, tz))
                    .Where(local => DateOnly.FromDateTime(local.DateTime) == targetDate)
                    .ToArray();
                if (dayMsgs.Length == 0) continue;
                var latest = dayMsgs.Max();
                sessions.Add(new CalendarFootprintSession(
                    SessionId: s.Id,
                    Title: string.IsNullOrWhiteSpace(s.ListTitle) ? "未命名会话" : s.ListTitle,
                    Project: string.IsNullOrWhiteSpace(s.Project) ? null : s.Project,
                    Time: latest.ToString("HH:mm", CultureInfo.InvariantCulture),
                    MessageCount: dayMsgs.Length));
            }
        }
        sessions.Sort((a, b) => string.CompareOrdinal(b.Time, a.Time));

        var memories = new List<CalendarFootprintMemory>();
        lock (sync)
        {
            if (!closed)
            {
                var globalPart = MemoryPartition.ForDesktopGlobal(DesktopMemoryEngine.LocalProfileId);
                var all = Memory.Store.ListMemoriesAsync(new MemoryQueryFilter(globalPart, IncludeArchived: false, IncludeAllDesktopScopes: true))
                    .GetAwaiter().GetResult();
                foreach (var m in all.Where(x => x.Status == MemoryLifecycleStatus.Active))
                {
                    var local = TimeZoneInfo.ConvertTime(m.CreatedAtUtc, tz);
                    var matchesDate = DateOnly.FromDateTime(local.DateTime) == targetDate ||
                        m.Content.StartsWith($"[日历 {date.Trim()}]", StringComparison.Ordinal);
                    if (!matchesDate) continue;
                    memories.Add(new CalendarFootprintMemory(
                        m.MemoryId,
                        m.Category.ToString().ToLowerInvariant(),
                        m.Content.Length > 240 ? m.Content[..240] + "…" : m.Content,
                        local.ToString("HH:mm", CultureInfo.InvariantCulture)));
                }
            }
        }

        return new(date.Trim(), [.. sessions.Take(20)], [.. memories.Take(20)]);
    }
}
