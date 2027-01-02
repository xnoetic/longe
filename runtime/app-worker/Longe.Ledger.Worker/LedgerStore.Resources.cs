using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Ledger.Worker;

/// <summary>D-143 / Ledger R-8. Read-only Agent projection through <c>longe.resource.read@1</c> with sensitivity="secret".
/// Exposes one container (<c>ledger-main</c>) containing <c>overview</c>, <c>budgets</c>, and one item per month (<c>month-YYYY-MM</c>).
/// Corrupted files fail the request instead of pretending to be empty (R-3, R-8).</summary>
internal sealed partial class LedgerStore
{
    private const string ResourceRead = "longe.resource.read@1", ContainerId = "ledger-main", ContainerName = "账本", Sensitivity = "secret";
    private const int AnswerBytes = 48 * 1024, MaxHits = 20, MaxQueryRunes = 256, ExcerptRunes = 160, SnippetRunes = 40;

    private sealed record ResourceItem(string Id, string Title, string Body, string Digest, string ContentDigest);
    private sealed record ResourceSnapshot(int Revision, string UpdatedAt, List<ResourceItem> Items, string Digest);

    private ResourceSnapshot? cachedResource;

    private JsonElement ReadResource(string operation, JsonElement input)
    {
        var snap = BuildResourceSnapshot();
        if (operation == "listContainers")
        {
            return Out(new
            {
                containers = new[]
                {
                    new { id = ContainerId, name = ContainerName, itemCount = snap.Items.Count, updatedAt = snap.UpdatedAt }
                }
            });
        }

        var cid = StrProp(input, "containerId");
        var matched = cid == ContainerId;
        return operation switch
        {
            "listItems" => !matched ? Out(new { container = (object?)null, items = Array.Empty<object>() }) : ListItems(snap),
            "readContainer" => !matched ? Out(new { container = (object?)null, items = Array.Empty<object>(), digest = "" }) : ReadContainer(snap),
            "readItem" => ReadItem(matched ? snap : null, input),
            "search" => Search(matched ? snap : null, input),
            _ => throw new InvalidOperationException(operation)
        };
    }

    private ResourceSnapshot BuildResourceSnapshot()
    {
        // Calling Current() throws Refused("unreadable" | "newer") if disk file is corrupted/newer,
        // which propagates as a failed worker call so Agent never sees a fake empty ledger.
        var current = Current();
        if (cachedResource is { } known && known.Revision == current.Meta.Revision && known.UpdatedAt == current.Meta.UpdatedAt)
            return known;

        var items = new List<ResourceItem>();
        if (!current.Meta.HasData)
        {
            var body = "账本尚未记录任何收支明细。";
            items.Add(MakeItem("overview", "账本总览", body));
        }
        else
        {
            using var doc = JsonDocument.Parse(current.Content);
            var root = doc.RootElement;
            var accts = new Dictionary<long, (string Name, string Type, long Balance, bool InNet, bool InBudget, long AlertFloor)>();
            if (root.TryGetProperty("accounts", out var acctsEl) && acctsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in acctsEl.EnumerateArray())
                {
                    if (!a.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) continue;
                    accts[id] = (
                        a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "",
                        a.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "",
                        a.TryGetProperty("balance", out var bEl) && bEl.TryGetInt64(out var bal) ? bal : 0L,
                        !a.TryGetProperty("inNet", out var inEl) || inEl.ValueKind != JsonValueKind.False,
                        !a.TryGetProperty("inBudget", out var ibEl) || ibEl.ValueKind != JsonValueKind.False,
                        a.TryGetProperty("alertFloor", out var fEl) && fEl.TryGetInt64(out var fl) ? fl : 0L
                    );
                }
            }

            // 1. overview
            var saved = LedgerFiles.GoalSaved(root);
            var netAssets = accts.Values.Where(a => a.InNet).Sum(a => a.Balance) + saved;
            var ov = new StringBuilder();
            ov.AppendLine($"计入总资产合计：¥{LedgerFiles.FmtYuan(netAssets)}");
            if (saved != 0) ov.AppendLine($"其中存钱计划已划入：¥{LedgerFiles.FmtYuan(saved)}");
            ov.AppendLine($"账户数：{accts.Count}");
            ov.AppendLine();
            foreach (var a in accts.Values)
                ov.AppendLine($"- {a.Name}（{a.Type}）：¥{LedgerFiles.FmtYuan(a.Balance)}｜计入总资产={(a.InNet ? "是" : "否")}｜计入预算={(a.InBudget ? "是" : "否")}｜余额提醒线=¥{LedgerFiles.FmtYuan(a.AlertFloor)}");
            if (root.TryGetProperty("subscriptions", out var subsEl) && subsEl.ValueKind == JsonValueKind.Array)
            {
                var activeSubs = new List<(string Name, string Cycle, string Orig, long Cny, string Anchor)>();
                foreach (var s in subsEl.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    if (s.TryGetProperty("status", out var stEl) && stEl.ValueEquals("cancelled")) continue;
                    var sname = s.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
                    var cy = s.TryGetProperty("cycle", out var cyEl) ? cyEl.GetString() ?? "monthly" : "monthly";
                    var cyLbl = cy switch { "weekly" => "每周", "quarterly" => "每季", "yearly" => "每年", _ => "每月" };
                    var cur = s.TryGetProperty("currency", out var curEl) ? curEl.GetString() ?? "CNY" : "CNY";
                    var pc = s.TryGetProperty("priceCents", out var pcEl) && pcEl.TryGetInt64(out var pcv) ? pcv : 0L;
                    var rb = s.TryGetProperty("rateBp", out var rbEl) && rbEl.TryGetInt64(out var rbv) ? rbv : 72500L;
                    var cny = cur == "USD" ? (long)Math.Round(pc * (rb / 10000m), MidpointRounding.AwayFromZero) : pc;
                    var orig = cur == "USD" ? "$" + LedgerFiles.FmtYuan(pc) : "¥" + LedgerFiles.FmtYuan(pc);
                    var anchor = s.TryGetProperty("anchorDate", out var adEl) ? adEl.GetString() ?? "" : "";
                    activeSubs.Add((sname, cyLbl, orig, cny, anchor));
                }
                if (activeSubs.Count > 0)
                {
                    ov.AppendLine();
                    ov.AppendLine($"生效周期订阅：{activeSubs.Count} 项");
                    foreach (var sub in activeSubs)
                        ov.AppendLine($"- {sub.Name}（{sub.Cycle}）：{sub.Orig}（约 ¥{LedgerFiles.FmtYuan(sub.Cny)}）｜锚定日 {sub.Anchor}");
                }
            }
            items.Add(MakeItem("overview", "账户总览与净资产", ov.ToString().TrimEnd()));

            // 2. budgets
            var budgetCap = root.TryGetProperty("budgetCap", out var capEl) && capEl.TryGetInt64(out var cap) ? cap : 1_000_000L;
            var bud = new StringBuilder();
            bud.AppendLine($"月度总预算上限：¥{LedgerFiles.FmtYuan(budgetCap)}");
            if (root.TryGetProperty("catBudgets", out var cbEl) && cbEl.ValueKind == JsonValueKind.Object)
            {
                bud.AppendLine();
                foreach (var prop in cbEl.EnumerateObject())
                {
                    // R-1. The page scales every category with the monthly cap (10,000.00 is the base). Say the same numbers.
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var cents))
                        bud.AppendLine($"- {prop.Name}：¥{LedgerFiles.FmtYuan((long)Math.Round(cents * (budgetCap / 1_000_000m), MidpointRounding.AwayFromZero))}");
                }
            }
            items.Add(MakeItem("budgets", "月度与分类预算", bud.ToString().TrimEnd()));

            // 3. Per-month summaries & entries (newest month first)
            var byMonth = new SortedDictionary<string, List<(string Date, string Name, string Kind, string Cat, long Amount, string Acct, bool InBudget)>>(
                Comparer<string>.Create((a, b) => string.CompareOrdinal(b, a)));
            if (root.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in entriesEl.EnumerateArray())
                {
                    var date = e.TryGetProperty("date", out var dEl) ? dEl.GetString() ?? "" : "";
                    if (date.Length < 7) continue;
                    var ym = date[..7];
                    var name = e.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var kind = e.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? "exp" : "exp";
                    var cat = e.TryGetProperty("cat", out var cEl) ? cEl.GetString() ?? "" : "";
                    var amt = e.TryGetProperty("amount", out var aEl) && aEl.TryGetInt64(out var av) ? av : 0L;
                    var aid = e.TryGetProperty("acct", out var acEl) && acEl.TryGetInt64(out var idv) ? idv : 0L;
                    var acctInfo = accts.TryGetValue(aid, out var ai) ? ai : (Name: $"#{aid}", Type: "", Balance: 0L, InNet: true, InBudget: true, AlertFloor: 0L);
                    if (!byMonth.TryGetValue(ym, out var rows)) byMonth[ym] = rows = [];
                    rows.Add((date, name, kind, cat, amt, acctInfo.Name, acctInfo.InBudget));
                }
            }

            foreach (var (ym, rows) in byMonth)
            {
                long inc = 0, exp = 0;
                var catExp = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var r in rows)
                {
                    if (r.Kind is "move" or "adj" || !r.InBudget) continue;
                    if (r.Kind == "inc" && r.Amount > 0) inc += r.Amount;
                    else if (r.Kind == "exp" && r.Amount < 0)
                    {
                        var spend = -r.Amount;
                        exp += spend;
                        catExp[r.Cat] = catExp.GetValueOrDefault(r.Cat) + spend;
                    }
                }
                var net = inc - exp;
                var sb = new StringBuilder();
                sb.AppendLine($"月份：{ym}");
                sb.AppendLine($"收入：¥{LedgerFiles.FmtYuan(inc)}｜支出：¥{LedgerFiles.FmtYuan(exp)}｜净结余：¥{LedgerFiles.FmtYuan(net)}");
                if (catExp.Count > 0)
                {
                    sb.AppendLine("分类支出：" + string.Join("，", catExp.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} ¥{LedgerFiles.FmtYuan(kv.Value)}")));
                }
                sb.AppendLine();
                sb.AppendLine("明细：");
                foreach (var r in rows.OrderByDescending(x => x.Date, StringComparer.Ordinal))
                {
                    var tag = r.Kind == "move" ? "内部划转" : r.Kind == "adj" ? "余额校准" : r.Kind == "inc" ? "收入" : "支出";
                    sb.AppendLine($"- {r.Date}｜{r.Name}｜{tag}｜{r.Cat}｜¥{LedgerFiles.FmtYuan(r.Amount)}｜{r.Acct}");
                }
                items.Add(MakeItem("month-" + ym, $"{ym} 月度账单", sb.ToString().TrimEnd()));
            }
        }

        var containerDigest = Digest([ContainerId, ContainerName, .. items.Select(i => i.Digest)]);
        return cachedResource = new(current.Meta.Revision, current.Meta.UpdatedAt, items, containerDigest);
    }

    private JsonElement ListItems(ResourceSnapshot snap)
    {
        var room = AnswerBytes;
        var rows = snap.Items.Select(item => (object)new { item.Id, item.Title, updatedAt = snap.UpdatedAt, item.Digest })
            .TakeWhile(row => (room -= Size(row)) >= 0).ToList();
        return Out(new { container = ContainerObj(snap), items = rows, sensitivity = Sensitivity });
    }

    private JsonElement ReadContainer(ResourceSnapshot snap)
    {
        var room = AnswerBytes;
        var rows = new List<object>();
        foreach (var item in snap.Items)
        {
            var row = Row(item.Body, null);
            if (Size(row) > room)
            {
                var some = room - Size(Row("", true));
                if (some < 512) break;
                rows.Add(Row(Slice(item.Body, 0, null, some).Text, true));
                break;
            }
            room -= Size(row);
            rows.Add(row);

            object Row(string body, bool? truncated) => new { item.Id, item.Title, body, excerpt = Clip(item.Body, ExcerptRunes), updatedAt = snap.UpdatedAt, item.Digest, truncated };
        }
        return Out(new { container = ContainerObj(snap), items = rows, digest = snap.Digest, sensitivity = Sensitivity });
    }

    private JsonElement ReadItem(ResourceSnapshot? snap, JsonElement input)
    {
        var start = Position(input, "start") ?? 0;
        var end = Position(input, "end");
        if (end < start) throw new InvalidOperationException("bad_range");
        var itemId = StrProp(input, "itemId");
        if (snap == null || snap.Items.FirstOrDefault(i => i.Id == itemId) is not { } item)
            return Out(new { container = (object?)null, item = (object?)null, digest = "" });

        var part = Slice(item.Body, start, end, AnswerBytes);
        return Out(new
        {
            container = ContainerObj(snap),
            item = new
            {
                item.Id, item.Title, body = part.Text, excerpt = Clip(item.Body, ExcerptRunes), updatedAt = snap.UpdatedAt,
                item.Digest, item.ContentDigest,
                truncated = start > 0 || part.End < part.Total ? (bool?)true : null
            },
            item.Digest,
            range = new { start, end = part.End },
            totalLength = part.Total,
            nextStart = part.End < part.Total ? (int?)part.End : null,
            sensitivity = Sensitivity
        });
    }

    private JsonElement Search(ResourceSnapshot? snap, JsonElement input)
    {
        var query = StrProp(input, "query").Trim();
        if (query.Length == 0 || query.EnumerateRunes().Count() > MaxQueryRunes || query.Any(char.IsControl))
            throw new InvalidOperationException("bad_query");
        if (snap == null) return Out(new { container = (object?)null, hits = Array.Empty<object>() });

        var hits = new List<object>();
        var room = AnswerBytes;
        int from = 0, place = 0;
        if (StrProp(input, "cursor") is { Length: > 0 } cursor)
        {
            var sep = cursor.LastIndexOf(':');
            from = sep < 0 ? -1 : snap.Items.FindIndex(item => item.Id == cursor[..sep]);
            if (from < 0 || !int.TryParse(cursor[(sep + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out place))
                throw new InvalidOperationException("bad_cursor");
        }

        for (var at = from; at < snap.Items.Count; at++, place = 0)
        {
            var item = snap.Items[at];
            var body = item.Body;
            for (var found = IndexOf(body, query, Units(body, place)); found >= 0; found = IndexOf(body, query, found + query.Length))
            {
                var start = Runes(body.AsSpan(0, found));
                var hit = new { itemId = item.Id, itemTitle = item.Title, start, end = start + Runes(body.AsSpan(found, query.Length)), snippet = Snippet(body, found, query.Length), item.Digest };
                if (hits.Count == MaxHits || Size(hit) > room)
                    return Out(new { container = ContainerObj(snap), hits, nextCursor = $"{item.Id}:{start}", sensitivity = Sensitivity });
                room -= Size(hit);
                hits.Add(hit);
            }
        }
        return Out(new { container = ContainerObj(snap), hits, sensitivity = Sensitivity });
    }

    private static ResourceItem MakeItem(string id, string title, string body) =>
        new(id, title, body, Digest(id, title, body), Digest(title, body));

    private static object ContainerObj(ResourceSnapshot snap) =>
        new { id = ContainerId, name = ContainerName, itemCount = snap.Items.Count, updatedAt = snap.UpdatedAt };

    private static int IndexOf(string body, string query, int from) =>
        from > body.Length ? -1 : body.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);

    private static int Runes(ReadOnlySpan<char> text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    private static int Units(string text, int runes)
    {
        var at = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (runes-- == 0) return at;
            at += rune.Utf16SequenceLength;
        }
        return text.Length;
    }

    private static string Clip(string text, int runes) =>
        Units(text, runes) is var end && end < text.Length ? text[..end] + "…" : text;

    private static string Snippet(string body, int found, int length)
    {
        var line = body.LastIndexOf('\n', Math.Max(0, found - 1), Math.Max(0, found)) + 1;
        var before = Runes(body.AsSpan(line, found - line)) - SnippetRunes;
        if (before > 0) line += Units(body[line..found], before);
        var tail = body.IndexOf('\n', found + length) is var end and >= 0 ? end : body.Length;
        return $"{(before > 0 ? "…" : "")}{body[line..(found + length)]}{Clip(body[(found + length)..tail], SnippetRunes)}".Trim();
    }

    private static (string Text, int End, int Total) Slice(string body, int start, int? end, int room)
    {
        var total = Runes(body);
        if (start > total) throw new InvalidOperationException("range_out_of_bounds");
        var from = Units(body, start);
        int to = from, at = start;
        foreach (var rune in body.AsSpan(from).EnumerateRunes())
        {
            room -= rune.Value is '"' or '\\' or '\n' or '\r' or '\t' ? 2 : rune.Value < ' ' ? 6 : rune.Utf8SequenceLength;
            if (at == end || room < 0) break;
            to += rune.Utf16SequenceLength;
            at++;
        }
        return (body[from..to], at, total);
    }

    private static int? Position(JsonElement input, string name)
    {
        if (!input.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return IntProp(input, name) is { } number and >= 0 ? number : throw new InvalidOperationException("bad_range");
    }

    private static int Size(object row) => JsonSerializer.SerializeToUtf8Bytes(row, Wire).Length + 1;

    private static string Digest(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))));
}
