using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Calendar.Worker;

internal sealed partial class CalendarStore
{
    private const string RemindersContainerId = "reminders";

    // ---- longe.resource.read@1 (Host-trusted read-only resource wiring, D-121 R-4) ----

    private async Task<JsonElement> HandleResourceReadAsync(string operation, JsonElement input, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndexForRead();
            return operation switch
            {
                "listContainers" => ListContainers(index),
                "listItems" => ListItems(index, OptionalText(input, "containerId")),
                "readContainer" => ReadContainer(index, OptionalText(input, "containerId")),
                "readItem" => ReadItem(index, input),
                "search" => SearchResource(index, input),
                _ => throw new InvalidOperationException(operation)
            };
        }
        finally { gate.Release(); }
    }

    private JsonElement ListContainers(IndexDoc index)
    {
        var containers = new List<object>();
        var remFile = LoadRemindersForRead();
        var activeRemCount = remFile.Items.Count(r => r.Status != "pending");
        var remUpdated = remFile.Items.Count > 0 ? remFile.Items.Max(r => r.UpdatedAt) ?? "" : "";
        containers.Add(new { id = RemindersContainerId, name = "日历提醒", itemCount = activeRemCount, updatedAt = remUpdated, sensitivity = "public" });

        var byMonth = index.Days.Values
            .Where(d => d.HasBody || d.Title.Length > 0 || d.MomentCount > 0)
            .GroupBy(d => d.Date[..7], StringComparer.Ordinal)
            .OrderByDescending(g => g.Key, StringComparer.Ordinal);
        var room = ResourceRoom - 512;
        foreach (var g in byMonth)
        {
            var parts = g.Key.Split('-');
            var label = parts.Length == 2 ? $"{parts[0]}年{parts[1]}月 日志" : $"{g.Key} 日志";
            var row = new
            {
                id = "month_" + g.Key,
                name = label,
                itemCount = g.Sum(d => (d.HasBody || d.Title.Length > 0 ? 1 : 0) + (d.MomentCount > 0 ? 1 : 0)),
                updatedAt = g.Max(x => x.UpdatedAt) ?? "",
                sensitivity = g.Any(d => NormalizeSensitivity(d.Sensitivity) == "secret") ? "secret" : "public"
            };
            var sz = Utf8WireBytes(row) + 1;
            if (room - sz < 0 && containers.Count > 1) break;
            room -= sz;
            containers.Add(row);
        }
        return Wire(new { containers });
    }

    private static bool TryParseMonthContainer(string? containerId, out string monthKey)
    {
        monthKey = "";
        if (string.IsNullOrEmpty(containerId) || !containerId.StartsWith("month_", StringComparison.Ordinal))
            return false;
        var mk = containerId["month_".Length..];
        if (!MonthPattern.IsMatch(mk)) return false;
        monthKey = mk;
        return true;
    }

    /// <summary>
    /// One readable journal entry. A day gives its own prose under the date id, and its moments as a separate
    /// read-only entry, so what a confirmed write puts down is exactly what the next read gives back.
    /// </summary>
    private sealed record JournalUnit(string Id, string Title, string ListTitle, string Body, string Digest, string UpdatedAt, bool Secret);

    private const string MomentsSuffix = "-moments";

    private static string DayPlaceholderTitle(string date) => $"{date} 日志";

    private static JournalUnit? DayUnit(DayDoc day)
    {
        if (string.IsNullOrWhiteSpace(day.Title) && string.IsNullOrWhiteSpace(day.Body)) return null;
        var title = string.IsNullOrWhiteSpace(day.Title) ? DayPlaceholderTitle(day.Date) : day.Title;
        return new JournalUnit(day.Date, title,
            string.IsNullOrWhiteSpace(day.Title) ? title : $"{day.Date} · {day.Title}",
            day.Body, ContentDigest(title, day.Body), day.UpdatedAt, NormalizeSensitivity(day.Sensitivity) == "secret");
    }

    private static List<JournalUnit> JournalUnits(MonthDoc month)
    {
        var units = new List<JournalUnit>();
        foreach (var day in month.Days.Values.OrderBy(d => d.Date, StringComparer.Ordinal))
        {
            if (DayUnit(day) is { } unit) units.Add(unit);
            if (day.Moments.Count == 0) continue;
            var title = $"{day.Date} 随记";
            var body = string.Join("\n", day.Moments.Select(m => $"[{m.Time}] {m.Text}"));
            units.Add(new JournalUnit(day.Date + MomentsSuffix, title, title, body, ContentDigest(title, body),
                day.UpdatedAt, NormalizeSensitivity(day.Sensitivity) == "secret"));
        }
        return units;
    }

    private static object MonthContainer(string monthKey, IReadOnlyCollection<JournalUnit> units) => new
    {
        id = "month_" + monthKey,
        name = $"{monthKey[..4]}年{monthKey[5..]}月 日志",
        itemCount = units.Count,
        updatedAt = units.Count > 0 ? units.Max(u => u.UpdatedAt) ?? "" : ""
    };

    private static string SensitivityOf(IEnumerable<JournalUnit> units) => units.Any(u => u.Secret) ? "secret" : "public";

    private JsonElement ListItems(IndexDoc index, string? containerId)
    {
        if (containerId == RemindersContainerId)
        {
            var remFile = LoadRemindersForRead();
            var active = remFile.Items.Where(r => r.Status != "pending").OrderBy(r => r.Date, StringComparer.Ordinal).ToArray();
            var container = new { id = RemindersContainerId, name = "日历提醒", itemCount = active.Length, updatedAt = active.Length > 0 ? active.Max(r => r.UpdatedAt) ?? "" : "" };
            var items = active.Take(100).Select(r => new
            {
                id = r.Id,
                title = $"{r.Date}{(string.IsNullOrEmpty(r.Time) ? "" : " " + r.Time)} · {r.Title}",
                updatedAt = r.UpdatedAt,
                digest = ReminderDigest(r)
            }).ToArray();
            return Wire(new { container, items, sensitivity = "public" });
        }
        if (!TryParseMonthContainer(containerId, out var monthKey))
            return Wire(new { container = (object?)null, items = Array.Empty<object>(), sensitivity = "public" });

        var units = JournalUnits(LoadMonthForRead(monthKey));
        var rows = new List<object>();
        var room = ResourceRoom - 1024;
        foreach (var u in units)
        {
            var row = new { id = u.Id, title = u.ListTitle, updatedAt = u.UpdatedAt, digest = u.Digest };
            room -= Utf8WireBytes(row) + 1;
            if (room < 0 && rows.Count > 0) break;
            rows.Add(row);
        }
        return Wire(new { container = MonthContainer(monthKey, units), items = rows, sensitivity = SensitivityOf(units) });
    }

    private JsonElement ReadContainer(IndexDoc index, string? containerId)
    {
        if (containerId == RemindersContainerId)
        {
            var remFile = LoadRemindersForRead();
            var active = remFile.Items.Where(r => r.Status != "pending").OrderBy(r => r.Date, StringComparer.Ordinal).ToArray();
            var container = new { id = RemindersContainerId, name = "日历提醒", itemCount = active.Length, updatedAt = active.Length > 0 ? active.Max(r => r.UpdatedAt) ?? "" : "" };
            var items = new List<object>();
            var room = ResourceRoom - 512;
            foreach (var r in active)
            {
                var body = FormatReminderBody(r);
                var row = new
                {
                    id = r.Id,
                    title = $"{r.Date}{(string.IsNullOrEmpty(r.Time) ? "" : " " + r.Time)} · {r.Title}",
                    body,
                    excerpt = ClipRunes(body, 200),
                    updatedAt = r.UpdatedAt,
                    digest = ReminderDigest(r),
                    truncated = (bool?)null
                };
                var sz = Utf8WireBytes(row) + 1;
                if (room - sz < 0 && items.Count > 0) break;
                room -= sz;
                items.Add(row);
            }
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", active.Select(ReminderDigest)))));
            return Wire(new { container, items, digest, sensitivity = "public" });
        }

        if (!TryParseMonthContainer(containerId, out var monthKey))
            return Wire(new { container = (object?)null, items = Array.Empty<object>(), digest = "", sensitivity = "public" });

        var units = JournalUnits(LoadMonthForRead(monthKey));
        var containerObj = MonthContainer(monthKey, units);
        var monthDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", units.Select(u => u.Id + ":" + u.Digest)))));
        var list = new List<object>();
        var budget = ResourceRoom - Utf8WireBytes(containerObj) - 512;
        foreach (var u in units)
        {
            var clipped = ClipUtf8(u.Body, Math.Min(8000, Math.Max(512, budget - 300)));
            var row = new
            {
                id = u.Id,
                title = u.ListTitle,
                body = clipped,
                excerpt = ClipRunes(u.Body, 200),
                updatedAt = u.UpdatedAt,
                digest = u.Digest,
                truncated = clipped.Length < u.Body.Length ? (bool?)true : null
            };
            var sz = Utf8WireBytes(row) + 1;
            if (budget - sz < 0 && list.Count > 0) break;
            budget -= sz;
            list.Add(row);
        }
        return Wire(new { container = containerObj, items = list, digest = monthDigest, sensitivity = SensitivityOf(units) });
    }

    private JsonElement ReadItem(IndexDoc index, JsonElement input)
    {
        var containerId = OptionalText(input, "containerId");
        var itemId = OptionalText(input, "itemId");
        var startCp = OptionalNullableInt(input, "start") ?? 0;
        var endCp = OptionalNullableInt(input, "end");
        if (startCp < 0 || (endCp is { } e && e < startCp))
            throw new InvalidOperationException("bad_range");

        if (containerId == RemindersContainerId && !string.IsNullOrWhiteSpace(itemId))
        {
            var remFile = LoadRemindersForRead();
            var r = remFile.Items.FirstOrDefault(x => x.Id == itemId && x.Status != "pending");
            if (r == null) return Wire(new { container = (object?)null, item = (object?)null, digest = "", sensitivity = "public" });
            var body = FormatReminderBody(r);
            var digest = ReminderDigest(r);
            var (slice, aStart, aEnd, totalLen, nextStart) = SliceByCodePoints(body, startCp, endCp, ResourceRoom - 1024);
            var container = new { id = RemindersContainerId, name = "日历提醒", itemCount = remFile.Items.Count(x => x.Status != "pending"), updatedAt = r.UpdatedAt };
            return Wire(new
            {
                container,
                item = new
                {
                    id = r.Id,
                    title = $"{r.Date}{(string.IsNullOrEmpty(r.Time) ? "" : " " + r.Time)} · {r.Title}",
                    body = slice,
                    excerpt = ClipRunes(body, 200),
                    updatedAt = r.UpdatedAt,
                    digest,
                    contentDigest = digest,
                    truncated = (aStart > 0 || nextStart != null) ? (bool?)true : null
                },
                digest,
                range = new { start = aStart, end = aEnd },
                totalLength = totalLen,
                nextStart,
                sensitivity = "public"
            });
        }

        var units = TryParseMonthContainer(containerId, out var monthKey) ? JournalUnits(LoadMonthForRead(monthKey)) : [];
        var unit = units.FirstOrDefault(u => u.Id == itemId);
        if (unit == null)
            return Wire(new { container = (object?)null, item = (object?)null, digest = "", sensitivity = "public" });

        var (seg, sStart, sEnd, totalLength, nextStartCp) = SliceByCodePoints(unit.Body, startCp, endCp, ItemBodyRoom);
        return Wire(new
        {
            container = MonthContainer(monthKey, units),
            item = new
            {
                id = unit.Id,
                title = unit.Title,
                body = seg,
                excerpt = ClipRunes(unit.Body, 200),
                updatedAt = unit.UpdatedAt,
                digest = unit.Digest,
                contentDigest = unit.Digest,
                truncated = (sStart > 0 || nextStartCp != null) ? (bool?)true : null
            },
            digest = unit.Digest,
            range = new { start = sStart, end = sEnd },
            totalLength,
            nextStart = nextStartCp,
            sensitivity = unit.Secret ? "secret" : "public"
        });
    }

    private JsonElement SearchResource(IndexDoc index, JsonElement input)
    {
        var containerId = OptionalText(input, "containerId");
        var query = (OptionalText(input, "query") ?? "").Trim();
        if (query.Length == 0 || CountCodePoints(query) > MaxSearchQueryCodePoints || HasControlChars(query))
            throw new InvalidOperationException("bad_query");
        var rawCursor = OptionalText(input, "cursor");
        var startIdx = 0;
        if (!string.IsNullOrEmpty(rawCursor))
        {
            if (rawCursor.Length > MaxSearchCursorLength || !int.TryParse(rawCursor, NumberStyles.None, CultureInfo.InvariantCulture, out startIdx) || startIdx < 0)
                throw new InvalidOperationException("bad_cursor");
        }

        if (!TryParseMonthContainer(containerId, out var monthKey))
            return Wire(new { container = (object?)null, hits = Array.Empty<object>(), nextCursor = (string?)null, sensitivity = "public" });

        var units = JournalUnits(LoadMonthForRead(monthKey));

        var hits = new List<object>();
        string? nextCursor = null;
        var room = ResourceRoom - 1024;
        for (var i = startIdx; i < units.Count; i++)
        {
            var u = units[i];
            var pos = u.Body.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (pos < 0) continue;
            var startCp = CountCodePoints(u.Body[..pos]);
            var row = new
            {
                itemId = u.Id,
                itemTitle = u.ListTitle,
                start = startCp,
                end = startCp + CountCodePoints(query),
                snippet = ExtractSnippet(u.Body, query, 220),
                digest = u.Digest
            };
            var sz = Utf8WireBytes(row) + 1;
            if (hits.Count >= MaxSearchHits || (room - sz < 0 && hits.Count > 0))
            {
                nextCursor = i.ToString(CultureInfo.InvariantCulture);
                break;
            }
            room -= sz;
            hits.Add(row);
        }
        return Wire(new { container = MonthContainer(monthKey, units), hits, nextCursor, sensitivity = SensitivityOf(units) });
    }

    // ---- longe.resource.write@1 (Diff-confirmed journal writes) ----

    private async Task<JsonElement> HandleResourceWriteAsync(string operation, JsonElement input, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            return operation switch
            {
                "propose" => ProposeResourceWrite(input),
                "apply" => ApplyResourceWrite(input),
                _ => throw new InvalidOperationException(operation)
            };
        }
        finally { gate.Release(); }
    }

    private static JsonElement WriteRefused(string code, string detail, string? currentDigest = null) =>
        Wire(new { ok = false, code, detail, currentDigest });

    /// <summary>Checks shared by propose and apply. Null when the target and mode are usable.</summary>
    private static JsonElement? CheckWriteTarget(string? containerId, string? itemId, string mode, string? title, string proposedDigest)
    {
        if (mode == "delete") return WriteRefused("DELETE_FORBIDDEN", "外部资源写入接口禁止删除条目。");
        if (mode is not ("update" or "create")) return WriteRefused("BAD_MODE", "仅支持修改（update）与新增（create）。");
        if (!TryParseMonthContainer(containerId, out var monthKey))
            return WriteRefused("BAD_INPUT", "日志容器编号应为 month_YYYY-MM；提醒请用提醒提议。");
        if (itemId?.EndsWith(MomentsSuffix, StringComparison.Ordinal) == true)
            return WriteRefused("BAD_INPUT", "随记只能在日历里修改。");
        if (!IsRealDate(itemId) || !itemId!.StartsWith(monthKey + "-", StringComparison.Ordinal))
            return WriteRefused("BAD_INPUT", "日志条目编号须为该月内的日期（YYYY-MM-DD）；新增时请显式给出日期编号。");
        if (title is not { Length: > 0 and <= MaxDayTitleChars } || title != title.Trim() || HasControlChars(title))
            return WriteRefused("BAD_INPUT", "标题须为 1 至 120 字符，首尾不含空白，且不含换行或控制字符。");
        if (proposedDigest.Length != 64 || !proposedDigest.All(char.IsAsciiHexDigitLower))
            return WriteRefused("BAD_INPUT", "改后摘要无效。");
        return null;
    }

    private static JsonElement? CheckWriteBase(JournalUnit? current, string mode, string expectedDigest, string proposedDigest)
    {
        if (mode == "create")
            return current != null ? WriteRefused("CONFLICT", "当天已有日志，请先读取再修改。") : null;
        if (current == null) return WriteRefused("NOT_FOUND", "未找到当天的日志。");
        if (!string.Equals(current.Digest, expectedDigest, StringComparison.Ordinal))
            return WriteRefused("DIGEST_MISMATCH", "该日日志已变化，请重新读取后再提议。", current.Digest);
        return string.Equals(current.Digest, proposedDigest, StringComparison.Ordinal)
            ? WriteRefused("NO_CHANGE", "改后内容与原文完全一致，无需写入。", current.Digest)
            : null;
    }

    private JsonElement ProposeResourceWrite(JsonElement input)
    {
        var containerId = OptionalText(input, "containerId");
        var itemId = OptionalText(input, "itemId");
        var mode = OptionalText(input, "mode") ?? "";
        var expectedDigest = OptionalText(input, "expectedDigest") ?? "";
        var title = OptionalText(input, "title");
        var proposedDigest = OptionalText(input, "proposedDigest") ?? "";
        var proposedBytes = OptionalInt(input, "proposedBytes", -1);

        if (CheckWriteTarget(containerId, itemId, mode, title, proposedDigest) is { } bad) return bad;
        if (proposedBytes < 0 || proposedBytes > ItemBodyRoom)
            return WriteRefused("PAYLOAD_TOO_LARGE", "改后正文过长，请在日历里直接编辑。");

        var monthKey = itemId![..7];
        var month = LoadMonthForRead(monthKey);
        var current = month.Days.TryGetValue(itemId, out var day) ? DayUnit(day) : null;
        if (CheckWriteBase(current, mode, expectedDigest, proposedDigest) is { } refused) return refused;

        // The proposed title goes back, never the stored one: a proposal is answered before anything is read as secret.
        return Wire(new
        {
            ok = true,
            code = "OK",
            container = MonthContainer(monthKey, JournalUnits(month)),
            item = new { id = itemId, title, updatedAt = current?.UpdatedAt ?? "", digest = current?.Digest ?? "" },
            currentDigest = current?.Digest ?? ""
        });
    }

    private JsonElement ApplyResourceWrite(JsonElement input)
    {
        var containerId = OptionalText(input, "containerId");
        var itemId = OptionalText(input, "itemId");
        var mode = OptionalText(input, "mode") ?? "";
        var expectedDigest = OptionalText(input, "expectedDigest") ?? "";
        var proposedDigest = OptionalText(input, "proposedDigest") ?? "";
        var receiptId = OptionalText(input, "receiptId") ?? "";
        var title = OptionalText(input, "title");
        var body = OptionalText(input, "body");

        if (CheckWriteTarget(containerId, itemId, mode, title, proposedDigest) is { } bad) return bad;
        if (receiptId.Length is 0 or > 128 || HasControlChars(receiptId))
            return WriteRefused("BAD_INPUT", "回执编号无效。");
        if (body == null || body.Contains('\0') || body.Contains('\r'))
            return WriteRefused("BAD_INPUT", "正文无效：不能含空字符，换行请用 \\n。");
        // A body the next read cannot give back whole could never be checked against what the user accepted.
        if (WireTextBytes(body) > ItemBodyRoom)
            return WriteRefused("PAYLOAD_TOO_LARGE", "改后正文过长，请在日历里直接编辑。");
        if (!string.Equals(ContentDigest(title!, body), proposedDigest, StringComparison.Ordinal))
            return WriteRefused("CONTENT_MISMATCH", "待写入内容与用户接受的摘要不一致。");

        var index = LoadIndex();
        index.AppliedReceipts ??= [];
        if (index.AppliedReceipts.Contains(receiptId, StringComparer.Ordinal))
            return WriteRefused("RECEIPT_SPENT", "该一次性落盘回执已使用。");

        var monthKey = itemId![..7];
        var monthDoc = LoadMonth(monthKey);
        monthDoc.Days.TryGetValue(itemId, out var day);
        var current = day == null ? null : DayUnit(day);
        if (CheckWriteBase(current, mode, expectedDigest, proposedDigest) is { } refused) return refused;

        // Moments, mood, tags, links and the local-only mark stay as they are; only title and prose change.
        var now = NowIso();
        day ??= monthDoc.Days[itemId] = new DayDoc { Date = itemId, CreatedAt = now };
        day.Title = title == DayPlaceholderTitle(itemId) ? "" : title!;
        day.Body = body;
        day.UpdatedAt = now;
        day.Digest = ComputeDayDigest(day);
        index.Days[itemId] = BuildDaySummary(day);
        index.AppliedReceipts.Add(receiptId);
        if (index.AppliedReceipts.Count > MaxAppliedReceipts)
            index.AppliedReceipts.RemoveRange(0, index.AppliedReceipts.Count - MaxAppliedReceipts);

        WriteMonthAtomic(monthDoc);
        index.Revision++;
        WriteIndexAtomic(index);
        WriteReadableExportsAtomic(index, LoadRemindersForRead());

        var written = ContentDigest(title!, day.Body);
        return Wire(new
        {
            ok = true,
            code = "OK",
            container = MonthContainer(monthKey, JournalUnits(monthDoc)),
            item = new { id = itemId, title, updatedAt = now, digest = written },
            previousDigest = current?.Digest ?? "",
            newDigest = written,
            contentDigest = written
        });
    }

    // ---- longe.calendar.reminder@1 (D-121 R-4 / R-5) ----

    private async Task<JsonElement> HandleCalendarInterfaceAsync(
        string operation, string? callerIdentity, bool callerTrustedProxy, JsonElement input, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            return operation switch
            {
                "proposeReminder" => ProposeReminder(callerIdentity, callerTrustedProxy, input),
                "resolveReminder" => ResolveReminderViaInterface(callerTrustedProxy, input),
                "listUpcoming" => ListUpcoming(input),
                "searchJournal" => SearchJournalForAgent(input),
                "recordMemoryLink" => RecordMemoryLinkViaInterface(callerTrustedProxy, input),
                "syncManagedReminders" => SyncManagedReminders(callerIdentity, callerTrustedProxy, input),
                _ => throw new InvalidOperationException(operation)
            };
        }
        finally { gate.Release(); }
    }

    private JsonElement ProposeReminder(string? callerIdentity, bool callerTrustedProxy, JsonElement input)
    {
        var titleRaw = OptionalText(input, "title") ?? "";
        var title = SanitizeInline(titleRaw, MaxReminderTitleChars);
        if (title.Length == 0)
            return Wire(new { status = "refused", refused = "bad_input", detail = "提醒标题不能为空。" });

        var dateRaw = OptionalText(input, "date") ?? "";
        if (!IsRealDate(dateRaw.Trim()))
            return Wire(new { status = "refused", refused = "bad_input", detail = "日期格式应为 YYYY-MM-DD。" });
        var date = dateRaw.Trim();

        var time = (OptionalText(input, "time") ?? "").Trim();
        if (time.Length > 0 && !TimePattern.IsMatch(time))
            return Wire(new { status = "refused", refused = "bad_input", detail = "时间格式应为 HH:mm。" });

        var notes = NormalizeNewlines(OptionalText(input, "notes") ?? "").Trim();
        if (notes.Length > MaxReminderNotesChars)
            return Wire(new { status = "refused", refused = "bad_input", detail = "备注不能超过 1000 字。" });

        var recurrence = (OptionalText(input, "recurrence") ?? "none").Trim();
        if (!AllowedRecurrence.Contains(recurrence))
            return Wire(new { status = "refused", refused = "bad_input", detail = "重复规则无效。" });

        var lunarMonth = OptionalNullableInt(input, "lunarMonth");
        var lunarDay = OptionalNullableInt(input, "lunarDay");
        var lunarLeap = OptionalNullableBool(input, "lunarLeap");
        if (recurrence == "lunar_yearly" && (lunarMonth is null or < 1 or > 12 || lunarDay is null or < 1 or > 30))
            return Wire(new { status = "refused", refused = "bad_input", detail = "农历每年重复需要有效的农历月日。" });

        var sessionPointer = OptionalText(input, "sessionPointer")?.Trim();
        if (!string.IsNullOrEmpty(sessionPointer) && (sessionPointer.Length > 256 || HasControlChars(sessionPointer)))
            return Wire(new { status = "refused", refused = "bad_input", detail = "会话指针无效。" });

        var dedupeKey = OptionalText(input, "dedupeKey")?.Trim();
        if (!string.IsNullOrEmpty(dedupeKey) && (dedupeKey.Length > 256 || HasControlChars(dedupeKey)))
            return Wire(new { status = "refused", refused = "bad_input", detail = "去重键无效。" });

        var sourceLabel = SanitizeInline(OptionalText(input, "sourceLabel") ?? "Longe Agent", 64);
        if (sourceLabel.Length == 0) sourceLabel = "Longe Agent";

        // R-5 §2: Only Host-trusted confirmation proxy may pass autoAccept=true. Untrusted callers MUST be rejected.
        var autoAccept = OptionalBool(input, "autoAccept", false);
        if (autoAccept && !callerTrustedProxy)
            return Wire(new { status = "refused", refused = "denied", detail = "未经过宿主确认不能直接激活提醒。" });

        var remFile = LoadReminders();
        if (!string.IsNullOrEmpty(dedupeKey))
        {
            var existing = remFile.Items.FirstOrDefault(r =>
                string.Equals(r.DedupeKey, dedupeKey, StringComparison.Ordinal) &&
                string.Equals(r.CallerIdentity ?? "", callerIdentity ?? "", StringComparison.Ordinal));
            if (existing != null)
            {
                return Wire(new { status = "existing", reminder = ProjectReminder(existing) });
            }
        }

        // R-5 §3: Pending inbox hard cap = 50 (never silently drop older proposals).
        if (!autoAccept && remFile.Items.Count(r => r.Status == "pending") >= MaxInboxPending)
            return Wire(new { status = "refused", refused = "INBOX_FULL", detail = "日历待收提醒已满 50 条，请先处理已有待收项。" });

        if (remFile.Items.Count >= MaxRemindersTotal)
            return Wire(new { status = "refused", refused = "limit", detail = "提醒数量已达上限。" });

        var now = NowIso();
        var doc = new ReminderDoc
        {
            Id = "rem_" + Guid.NewGuid().ToString("N")[..12],
            Title = title,
            Date = date,
            Time = time,
            Notes = notes,
            Recurrence = recurrence,
            LunarMonth = recurrence == "lunar_yearly" ? lunarMonth : null,
            LunarDay = recurrence == "lunar_yearly" ? lunarDay : null,
            LunarLeap = recurrence == "lunar_yearly" ? lunarLeap : null,
            Status = autoAccept ? "active" : "pending",
            Source = "agent",
            SourceLabel = sourceLabel,
            SessionPointer = string.IsNullOrEmpty(sessionPointer) ? null : sessionPointer,
            DedupeKey = string.IsNullOrEmpty(dedupeKey) ? null : dedupeKey,
            CallerIdentity = callerIdentity,
            CreatedAt = now,
            UpdatedAt = now
        };
        remFile.Items.Add(doc);
        var index = LoadIndex();
        WriteRemindersAtomic(remFile);
        index.Revision++;
        WriteIndexAtomic(index);
        WriteReadableExportsAtomic(index, remFile);

        return Wire(new { status = autoAccept ? "accepted" : "pending", reminder = ProjectReminder(doc) });
    }

    private JsonElement ResolveReminderViaInterface(bool callerTrustedProxy, JsonElement input)
    {
        if (!callerTrustedProxy)
            return Wire(new { status = "refused", refused = "denied", detail = "仅宿主受信确认可处理待收提醒。" });

        var id = OptionalText(input, "id")?.Trim() ?? "";
        var action = OptionalText(input, "action")?.Trim() ?? "";
        if (string.IsNullOrEmpty(id) || action is not ("accept" or "dismiss"))
            return Wire(new { status = "refused", refused = "bad_input", detail = "参数无效。" });

        var remFile = LoadReminders();
        var idx = remFile.Items.FindIndex(r => r.Id == id);
        if (idx < 0)
            return Wire(new { status = "not_found", refused = "not_found", detail = "该条提醒不存在或已被处理。" });

        var item = remFile.Items[idx];
        // Never let a stale workbench card delete an already-accepted/done reminder!
        if (item.Status != "pending")
            return Wire(new { status = "accepted", reminder = ProjectReminder(item) });

        var index = LoadIndex();
        if (action == "dismiss")
        {
            remFile.Items.RemoveAt(idx);
            WriteRemindersAtomic(remFile);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableExportsAtomic(index, remFile);
            return Wire(new { status = "dismissed" });
        }

        item.Status = "active";
        item.UpdatedAt = NowIso();
        WriteRemindersAtomic(remFile);
        index.Revision++;
        WriteIndexAtomic(index);
        WriteReadableExportsAtomic(index, remFile);
        return Wire(new { status = "accepted", reminder = ProjectReminder(item) });
    }

    private JsonElement ListUpcoming(JsonElement input)
    {
        var fromDateRaw = OptionalText(input, "fromDate")?.Trim();
        var fromDate = IsRealDate(fromDateRaw)
            ? fromDateRaw!
            : DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var days = Math.Clamp(OptionalInt(input, "days", 7), 1, 31);

        var index = LoadIndexForRead();
        var remFile = LoadRemindersForRead();
        var start = DateOnly.ParseExact(fromDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);

        var room = ResourceRoom - 1024;
        object[] Fit(IEnumerable<ReminderDoc> source, string? occurrence, int share)
        {
            var rows = new List<object>();
            foreach (var r in source)
            {
                var row = ProjectReminder(r, occurrence);
                var sz = Utf8WireBytes(row) + 1;
                if (sz > share && rows.Count > 0) break;
                share -= sz;
                room -= sz;
                rows.Add(row);
            }
            return [.. rows];
        }

        var due = remFile.Items.Where(r => IsOpenOn(r, fromDate)).OrderBy(r => r.Time, StringComparer.Ordinal).ToArray();
        var waiting = remFile.Items.Where(r => r.Status == "pending").OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal).ToArray();
        // Counts cover everything; the lists hold what fits in one answer.
        var dueToday = Fit(due, fromDate, room / 3);
        var pending = Fit(waiting, null, room / 2);

        var upcoming = new List<object>();
        for (var offset = 0; offset < days && upcoming.Count < 30 && room > 0; offset++)
        {
            if (start.DayNumber + offset > DateOnly.MaxValue.DayNumber) break;
            var dStr = start.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var r in remFile.Items.Where(x => IsOpenOn(x, dStr)).OrderBy(x => x.Time, StringComparer.Ordinal))
            {
                var row = new { matchDate = dStr, id = r.Id, title = r.Title, date = r.Date, time = r.Time, source = r.Source, sourceLabel = r.SourceLabel, recurrence = r.Recurrence, advanceDays = r.AdvanceDays is > 0 ? r.AdvanceDays : (int?)null, managed = r.Managed == true ? (bool?)true : null };
                room -= Utf8WireBytes(row) + 1;
                if (upcoming.Count >= 30 || room < 0) break;
                upcoming.Add(row);
            }
        }

        index.Days.TryGetValue(fromDate, out var todayMeta);
        return Wire(new
        {
            date = fromDate,
            dueTodayCount = due.Length,
            pendingCount = waiting.Length,
            hasTodayJournal = todayMeta != null && (todayMeta.HasBody || todayMeta.MomentCount > 0),
            todayMomentCount = todayMeta?.MomentCount ?? 0,
            dueToday,
            upcoming,
            pending
        });
    }

    private JsonElement SearchJournalForAgent(JsonElement input)
    {
        var query = (OptionalText(input, "query") ?? "").Trim();
        var fromDate = OptionalText(input, "fromDate")?.Trim();
        var toDate = OptionalText(input, "toDate")?.Trim();
        var limit = Math.Clamp(OptionalInt(input, "limit", 5), 1, 10);
        if (!string.IsNullOrEmpty(fromDate) && !IsRealDate(fromDate))
            return Wire(new { hits = Array.Empty<object>(), skippedSecret = 0 });
        if (!string.IsNullOrEmpty(toDate) && !IsRealDate(toDate))
            return Wire(new { hits = Array.Empty<object>(), skippedSecret = 0 });

        var maxSens = (OptionalText(input, "maxSensitivity") ?? "public").Trim().ToLowerInvariant();
        var allowSecret = maxSens == "secret";

        var index = LoadIndexForRead();
        var candidates = index.Days.Values
            .Where(d => (d.HasBody || d.MomentCount > 0) &&
                        (string.IsNullOrEmpty(fromDate) || string.CompareOrdinal(d.Date, fromDate) >= 0) &&
                        (string.IsNullOrEmpty(toDate) || string.CompareOrdinal(d.Date, toDate) <= 0))
            .OrderByDescending(d => d.Date, StringComparer.Ordinal)
            .ToArray();

        var hits = new List<object>();
        var skippedSecret = 0;
        var monthCache = new Dictionary<string, MonthDoc>(StringComparer.Ordinal);
        var queryTerms = query.Length > 0
            ? query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

        foreach (var meta in candidates)
        {
            var isSecret = NormalizeSensitivity(meta.Sensitivity) == "secret";
            if (isSecret && !allowSecret)
            {
                // R-4 §4: Count skipped high-sensitivity dates without leaking title or prose!
                skippedSecret++;
                continue;
            }
            var monthKey = meta.Date[..7];
            if (!monthCache.TryGetValue(monthKey, out var monthDoc))
            {
                monthDoc = LoadMonthForRead(monthKey);
                monthCache[monthKey] = monthDoc;
            }
            if (!monthDoc.Days.TryGetValue(meta.Date, out var day)) continue;
            // The month file is written before the index, so its mark is the newer of the two after an interrupted save.
            isSecret |= NormalizeSensitivity(day.Sensitivity) == "secret";
            if (isSecret && !allowSecret)
            {
                skippedSecret++;
                continue;
            }

            var fullText = RenderDayPlainText(day);
            if (queryTerms.Length > 0)
            {
                var matches = queryTerms.Any(term =>
                    day.Date.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    day.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    day.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                    fullText.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (!matches) continue;
            }

            var snippet = queryTerms.Length > 0
                ? ExtractSnippet(fullText, queryTerms[0], 300)
                : ClipRunes(fullText, 300);
            snippet = ClipUtf8(snippet, 960); // strictly <= 1 KiB per hit
            hits.Add(new
            {
                date = day.Date,
                title = string.IsNullOrWhiteSpace(day.Title) ? $"{day.Date} 日志" : day.Title,
                mood = day.Mood,
                tags = day.Tags.ToArray(),
                sensitivity = isSecret ? "secret" : "public",
                snippet,
                digest = day.Digest
            });
            if (hits.Count >= limit) break;
        }

        return Wire(new { hits, skippedSecret });
    }

    private JsonElement RecordMemoryLinkViaInterface(bool callerTrustedProxy, JsonElement input)
    {
        if (!callerTrustedProxy)
            return Wire(new { status = "refused", refused = "denied", detail = "仅宿主可回写记忆印记。" });

        var dateRaw = OptionalText(input, "date")?.Trim() ?? "";
        var memoryId = SanitizeInline(OptionalText(input, "memoryId") ?? "", 96);
        if (!IsRealDate(dateRaw) || string.IsNullOrEmpty(memoryId))
            return Wire(new { status = "refused", refused = "bad_input", detail = "参数无效。" });

        var excerpt = SanitizeInline(OptionalText(input, "excerpt") ?? "", 200);
        var category = SanitizeInline(OptionalText(input, "category") ?? "context", 32);
        var momentId = OptionalText(input, "momentId")?.Trim();

        var index = LoadIndex();
        var monthDoc = LoadMonth(dateRaw[..7]);
        if (!monthDoc.Days.TryGetValue(dateRaw, out var day))
        {
            day = new DayDoc { Date = dateRaw, CreatedAt = NowIso() };
            monthDoc.Days[dateRaw] = day;
        }
        if (!day.MemoryLinks.Any(l => l.MemoryId == memoryId))
        {
            day.MemoryLinks.Add(new MemoryLinkDoc
            {
                MemoryId = memoryId,
                Excerpt = excerpt,
                Category = category,
                MomentId = string.IsNullOrEmpty(momentId) ? null : momentId,
                LinkedAt = NowIso()
            });
        }
        if (!string.IsNullOrEmpty(momentId))
        {
            var m = day.Moments.FirstOrDefault(x => x.Id == momentId);
            if (m != null) m.MemoryId = memoryId;
        }
        day.UpdatedAt = NowIso();
        day.Digest = ComputeDayDigest(day);
        index.Days[dateRaw] = BuildDaySummary(day);
        WriteMonthAtomic(monthDoc);
        index.Revision++;
        WriteIndexAtomic(index);

        return Wire(new { status = "ok", revision = index.Revision });
    }

    // D-150 / Calendar R-9: Idempotent caller-scoped sync of source-app managed recurring reminders (e.g. Ledger subscriptions).
    private JsonElement SyncManagedReminders(string? callerIdentity, bool callerTrustedProxy, JsonElement input)
    {
        if (!callerTrustedProxy || string.IsNullOrWhiteSpace(callerIdentity))
            return Wire(new { status = "refused", refused = "denied", detail = "仅宿主受信通道可同步托管提醒。" });

        if (!input.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            return Wire(new { status = "refused", refused = "bad_input", detail = "同步列表格式无效。" });

        var count = itemsEl.GetArrayLength();
        if (count > MaxManagedPerCaller)
            return Wire(new { status = "refused", refused = "limit", detail = $"单次最多同步 {MaxManagedPerCaller} 条托管提醒。" });

        var parsed = new List<(string ExternalId, string Title, string Date, string Time, string Notes, string Recurrence, int AdvanceDays, string Source, string SourceLabel, string? ManagedTarget)>(count);
        var seenExt = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in itemsEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                return Wire(new { status = "refused", refused = "bad_input", detail = "托管提醒项格式无效。" });

            var externalId = (OptionalText(el, "externalId") ?? "").Trim();
            if (externalId.Length == 0 || externalId.Length > 128 || HasControlChars(externalId) || !seenExt.Add(externalId))
                return Wire(new { status = "refused", refused = "bad_input", detail = "托管提醒标识无效或重复。" });

            var title = SanitizeInline(OptionalText(el, "title") ?? "", MaxReminderTitleChars);
            if (title.Length == 0)
                return Wire(new { status = "refused", refused = "bad_input", detail = "提醒标题不能为空。" });

            var dateRaw = (OptionalText(el, "date") ?? "").Trim();
            if (!IsRealDate(dateRaw))
                return Wire(new { status = "refused", refused = "bad_input", detail = "日期格式应为 YYYY-MM-DD。" });

            var time = (OptionalText(el, "time") ?? "").Trim();
            if (time.Length > 0 && !TimePattern.IsMatch(time))
                return Wire(new { status = "refused", refused = "bad_input", detail = "时间格式应为 HH:mm。" });

            var notes = NormalizeNewlines(OptionalText(el, "notes") ?? "").Trim();
            if (notes.Length > MaxReminderNotesChars)
                return Wire(new { status = "refused", refused = "bad_input", detail = "备注不能超过 1000 字。" });

            var recurrence = (OptionalText(el, "recurrence") ?? "none").Trim();
            if (recurrence is not ("none" or "weekly" or "monthly" or "quarterly" or "yearly"))
                return Wire(new { status = "refused", refused = "bad_input", detail = "托管提醒重复规则无效。" });

            var advanceDays = OptionalInt(el, "advanceDays", 0);
            if (advanceDays < 0 || advanceDays > MaxAdvanceDays)
                return Wire(new { status = "refused", refused = "bad_input", detail = $"提前提醒天数需在 0 至 {MaxAdvanceDays} 之间。" });

            var source = (OptionalText(el, "source") ?? "ledger").Trim();
            if (source != "ledger")
                return Wire(new { status = "refused", refused = "bad_input", detail = "来源类型无效。" });

            var sourceLabel = SanitizeInline(OptionalText(el, "sourceLabel") ?? "来自账本", 64);
            if (sourceLabel.Length == 0) sourceLabel = "来自账本";

            var managedTarget = OptionalText(el, "managedTarget")?.Trim();
            if (!string.IsNullOrEmpty(managedTarget) && (managedTarget.Length > 80 || HasControlChars(managedTarget)))
                return Wire(new { status = "refused", refused = "bad_input", detail = "目标标识无效。" });

            parsed.Add((externalId, title, dateRaw, time, notes, recurrence, advanceDays, source, sourceLabel, string.IsNullOrEmpty(managedTarget) ? null : managedTarget));
        }

        var remFile = LoadReminders();
        var index = LoadIndex();
        var existingByExt = new Dictionary<string, ReminderDoc>(StringComparer.Ordinal);
        foreach (var r in remFile.Items)
        {
            if (r.Managed == true && string.Equals(r.CallerIdentity, callerIdentity, StringComparison.Ordinal) && !string.IsNullOrEmpty(r.ExternalId))
                existingByExt[r.ExternalId] = r;
        }

        var nonOwnedCount = remFile.Items.Count - existingByExt.Count;
        if (nonOwnedCount + parsed.Count > MaxRemindersTotal)
            return Wire(new { status = "refused", refused = "limit", detail = "日历提醒数量已达上限。" });

        var now = NowIso();
        var changed = false;

        foreach (var item in parsed)
        {
            int? advOrNull = item.AdvanceDays > 0 ? item.AdvanceDays : null;
            if (existingByExt.TryGetValue(item.ExternalId, out var existing))
            {
                var dateChanged = !string.Equals(existing.Date, item.Date, StringComparison.Ordinal) ||
                                  !string.Equals(existing.Recurrence, item.Recurrence, StringComparison.Ordinal) ||
                                  existing.AdvanceDays != advOrNull;
                var wantsActive = existing.Recurrence != "none" || dateChanged;
                var nextStatus = wantsActive ? "active" : existing.Status;
                if (!string.Equals(existing.Title, item.Title, StringComparison.Ordinal) ||
                    dateChanged ||
                    !string.Equals(existing.Time, item.Time, StringComparison.Ordinal) ||
                    !string.Equals(existing.Notes, item.Notes, StringComparison.Ordinal) ||
                    !string.Equals(existing.Source, item.Source, StringComparison.Ordinal) ||
                    !string.Equals(existing.SourceLabel, item.SourceLabel, StringComparison.Ordinal) ||
                    !string.Equals(existing.ManagedTarget, item.ManagedTarget, StringComparison.Ordinal) ||
                    !string.Equals(existing.Status, nextStatus, StringComparison.Ordinal))
                {
                    existing.Title = item.Title;
                    existing.Date = item.Date;
                    existing.Time = item.Time;
                    existing.Notes = item.Notes;
                    existing.Recurrence = item.Recurrence;
                    existing.AdvanceDays = advOrNull;
                    existing.Source = item.Source;
                    existing.SourceLabel = item.SourceLabel;
                    existing.ManagedTarget = item.ManagedTarget;
                    existing.Status = nextStatus;
                    existing.UpdatedAt = now;
                    changed = true;
                }
            }
            else
            {
                remFile.Items.Add(new ReminderDoc
                {
                    Id = "rem_" + Guid.NewGuid().ToString("N")[..12],
                    Title = item.Title,
                    Date = item.Date,
                    Time = item.Time,
                    Notes = item.Notes,
                    Recurrence = item.Recurrence,
                    AdvanceDays = advOrNull,
                    Managed = true,
                    ManagedTarget = item.ManagedTarget,
                    Status = "active",
                    Source = item.Source,
                    SourceLabel = item.SourceLabel,
                    ExternalId = item.ExternalId,
                    CallerIdentity = callerIdentity,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                changed = true;
            }
        }

        var removed = remFile.Items.RemoveAll(r =>
            r.Managed == true &&
            string.Equals(r.CallerIdentity, callerIdentity, StringComparison.Ordinal) &&
            (string.IsNullOrEmpty(r.ExternalId) || !seenExt.Contains(r.ExternalId)));
        if (removed > 0) changed = true;

        if (changed)
        {
            WriteRemindersAtomic(remFile);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableExportsAtomic(index, remFile);
        }

        return Wire(new { status = "ok", synced = parsed.Count, removed, revision = index.Revision });
    }

    private static string FormatReminderBody(ReminderDoc r)
    {
        var sb = new StringBuilder();
        sb.Append(r.Date);
        if (!string.IsNullOrEmpty(r.Time)) sb.Append(' ').Append(r.Time);
        sb.Append(" · ").Append(r.Title);
        if (r.Recurrence != "none") sb.Append(" [重复: ").Append(r.Recurrence).Append(']');
        if (r.AdvanceDays is > 0) sb.Append(" [提前 ").Append(r.AdvanceDays.Value).Append(" 天]");
        if (r.Status == "done") sb.Append(" [已完成]");
        if (!string.IsNullOrWhiteSpace(r.Notes)) sb.Append('\n').Append(r.Notes);
        return sb.ToString();
    }

    private static string ReminderDigest(ReminderDoc r) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{r.Id}|{r.Date}|{r.Time}|{r.Title}|{r.Notes}|{r.Status}|{r.Recurrence}|{r.AdvanceDays ?? 0}|{r.Managed == true}")));

    private static string ContentDigest(string title, string body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(title + "\0" + body)));

    private static int CountCodePoints(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    private static (string Slice, int Start, int End, int TotalLength, int? NextStart) SliceByCodePoints(
        string text, int startCp, int? endCp, int maxUtf8Bytes)
    {
        var total = CountCodePoints(text);
        if (startCp >= total) return ("", total, total, total, null);
        var limitCp = endCp.HasValue ? Math.Min(endCp.Value, total) : total;
        var sb = new StringBuilder();
        var idx = 0;
        var actualEnd = startCp;
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (idx >= limitCp) break;
            if (idx >= startCp)
            {
                var s = rune.ToString();
                var b = WireRuneBytes(rune);
                if (bytes + b > maxUtf8Bytes && actualEnd > startCp) break;
                sb.Append(s);
                bytes += b;
                actualEnd = idx + 1;
            }
            idx++;
        }
        int? next = actualEnd < total ? actualEnd : null;
        return (sb.ToString(), startCp, actualEnd, total, next);
    }
}
