using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Longe.Ledger.Worker;

/// <summary>Structured business or storage refusal translated to Chinese by the page.</summary>
internal sealed class Refused(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

internal sealed record LedgerMeta(int Revision, string UpdatedAt, bool HasData, int AccountCount, int EntryCount);

internal sealed record StoredLedger(LedgerMeta Meta, byte[] Content);

internal sealed record CopyInfo(string Day, string UpdatedAt, int Revision, int AccountCount, int EntryCount);

/// <summary>D-143 / Ledger R-2..R-5, R-7. Private folder layout:
/// <code>
/// ledger.json   copies/{yyyy-MM-dd}.json   export/transactions.csv   export/ledger-summary.md
/// </code>
/// Every write uses temp-file + fsync + atomic replace. Corrupted or future-schema files are never replaced with empty data.</summary>
internal sealed partial class LedgerFiles
{
    internal const int Schema = 1;
    private const int KeptCopies = 7;

    private readonly string home, ledgerPath, copiesDir, exportDir;

    internal LedgerFiles(string home)
    {
        this.home = home;
        ledgerPath = Path.Combine(home, "ledger.json");
        copiesDir = Path.Combine(home, "copies");
        exportDir = Path.Combine(home, "export");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(copiesDir);
        Directory.CreateDirectory(exportDir);
        foreach (var part in new[] { home, copiesDir, exportDir }.SelectMany(dir => Directory.EnumerateFiles(dir, "*.part")))
            Drop(part);
    }

    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}$")]
    private static partial Regex DayPattern();

    internal bool Exists => File.Exists(ledgerPath);

    /// <summary>Reads the current ledger, or returns an empty placeholder ONLY when no file exists yet.</summary>
    internal StoredLedger ReadCurrent()
    {
        if (!File.Exists(ledgerPath))
            return new(new(0, "", HasData: false, 0, 0), []);
        return ReadFile(ledgerPath);
    }

    /// <summary>Atomically writes ledger.json, keeping a daily snapshot before the first write on a new local day.</summary>
    internal LedgerMeta Save(int nextRevision, string updatedAt, byte[] ledgerContent, int accountCount, int entryCount, DateTimeOffset now)
    {
        if (File.Exists(ledgerPath))
        {
            var prev = ReadFile(ledgerPath);
            KeepDailyCopy(prev.Meta, now);
        }
        var meta = new LedgerMeta(nextRevision, updatedAt, HasData: true, accountCount, entryCount);
        WriteEnvelope(ledgerPath, meta, ledgerContent);
        WriteHumanExports(ledgerContent, updatedAt);
        return meta;
    }

    /// <summary>Restores a verified daily snapshot into ledger.json. If current ledger.json is unreadable, preserves it aside.</summary>
    internal LedgerMeta RestoreCopy(string day, DateTimeOffset now)
    {
        if (!DayPattern().IsMatch(day)) throw new Refused("missing");
        var copyPath = Path.Combine(copiesDir, day + ".json");
        if (!File.Exists(copyPath)) throw new Refused("missing");
        var snapshot = ReadFile(copyPath);

        var nextRevision = snapshot.Meta.Revision + 1;
        if (File.Exists(ledgerPath))
        {
            try
            {
                var current = ReadFile(ledgerPath);
                nextRevision = Math.Max(current.Meta.Revision, snapshot.Meta.Revision) + 1;
                KeepDailyCopy(current.Meta, now);
            }
            catch (Refused refused) when (refused.Code == "newer")
            {
                throw;
            }
            catch (Refused)
            {
                var aside = Path.Combine(home, $"ledger.unreadable-{now.UtcDateTime:yyyyMMdd-HHmmss}.json");
                File.Move(ledgerPath, aside, overwrite: true);
            }
        }

        var updatedAt = now.ToString("O", CultureInfo.InvariantCulture);
        var meta = new LedgerMeta(nextRevision, updatedAt, HasData: true, snapshot.Meta.AccountCount, snapshot.Meta.EntryCount);
        WriteEnvelope(ledgerPath, meta, snapshot.Content);
        WriteHumanExports(snapshot.Content, updatedAt);
        return meta;
    }

    internal List<CopyInfo> ListCopies()
    {
        var list = new List<CopyInfo>();
        if (!Directory.Exists(copiesDir)) return list;
        foreach (var file in Directory.GetFiles(copiesDir, "*.json").OrderDescending(StringComparer.Ordinal))
        {
            var day = Path.GetFileNameWithoutExtension(file);
            if (!DayPattern().IsMatch(day)) continue;
            try
            {
                var snap = ReadFile(file);
                list.Add(new(day, snap.Meta.UpdatedAt, snap.Meta.Revision, snap.Meta.AccountCount, snap.Meta.EntryCount));
            }
            catch (Refused) { /* skip unreadable backup file without blocking others */ }
        }
        return list;
    }

    private void KeepDailyCopy(LedgerMeta previous, DateTimeOffset now)
    {
        if (!previous.HasData || LocalDay(previous.UpdatedAt) is not { } prevDay) return;
        if (string.CompareOrdinal(prevDay, LocalDay(now)) >= 0) return;
        var target = Path.Combine(copiesDir, prevDay + ".json");
        if (File.Exists(target))
        {
            try { _ = ReadFile(target); return; }
            catch (Refused) { /* overwrite broken copy */ }
        }
        WriteAtomic(target, File.ReadAllBytes(ledgerPath));
        foreach (var stale in Directory.GetFiles(copiesDir, "*.json")
            .Where(f => DayPattern().IsMatch(Path.GetFileNameWithoutExtension(f)))
            .OrderDescending(StringComparer.Ordinal)
            .Skip(KeptCopies))
        {
            Drop(stale);
        }
    }

    private static void WriteEnvelope(string path, LedgerMeta meta, byte[] ledgerContent)
    {
        var buffer = new ArrayBufferWriter<byte>(ledgerContent.Length + 256);
        using (var writer = new Utf8JsonWriter(buffer, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", Schema);
            writer.WriteNumber("revision", meta.Revision);
            writer.WriteString("updatedAt", meta.UpdatedAt);
            writer.WriteNumber("accountCount", meta.AccountCount);
            writer.WriteNumber("entryCount", meta.EntryCount);
            writer.WritePropertyName("ledger");
            writer.WriteRawValue(ledgerContent, skipInputValidation: true);
            writer.WriteEndObject();
        }
        WriteAtomic(path, buffer.WrittenSpan);
    }

    internal static StoredLedger ReadFile(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (!root.TryGetProperty("schema", out var schemaEl) || schemaEl.ValueKind != JsonValueKind.Number || !schemaEl.TryGetInt32(out var schema))
                throw new JsonException();
            if (schema > Schema) throw new Refused("newer");
            if (schema < 1) throw new JsonException();
            if (!root.TryGetProperty("revision", out var revEl) || !revEl.TryGetInt32(out var revision) || revision < 0)
                throw new JsonException();
            var updatedAt = root.TryGetProperty("updatedAt", out var updEl) && updEl.ValueKind == JsonValueKind.String ? updEl.GetString() ?? "" : "";
            if (!root.TryGetProperty("ledger", out var ledgerEl) || ledgerEl.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            if (!ledgerEl.TryGetProperty("accounts", out var accts) || accts.ValueKind != JsonValueKind.Array ||
                !ledgerEl.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                throw new JsonException();

            var raw = JsonMarshal.GetRawUtf8Value(ledgerEl).ToArray();
            return new(new(revision, updatedAt, HasData: true, accts.GetArrayLength(), entries.GetArrayLength()), raw);
        }
        catch (Refused) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new Refused("unreadable");
        }
    }

    /// <summary>Ledger R-7. Writes human-readable CSV and Markdown snapshots for Host R-43 export zip. Best-effort: never fails save.</summary>
    private void WriteHumanExports(byte[] ledgerContent, string updatedAt)
    {
        try
        {
            using var doc = JsonDocument.Parse(ledgerContent);
            var root = doc.RootElement;
            var accounts = new Dictionary<long, (string Name, string Type, long Balance, bool InNet, bool InBudget)>();
            if (root.TryGetProperty("accounts", out var acctsEl) && acctsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in acctsEl.EnumerateArray())
                {
                    if (!a.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) continue;
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var type = a.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
                    var bal = a.TryGetProperty("balance", out var bEl) && bEl.TryGetInt64(out var b) ? b : 0L;
                    var inNet = !a.TryGetProperty("inNet", out var inEl) || inEl.ValueKind != JsonValueKind.False;
                    var inBudget = !a.TryGetProperty("inBudget", out var ibEl) || ibEl.ValueKind != JsonValueKind.False;
                    accounts[id] = (name, type, bal, inNet, inBudget);
                }
            }

            // 1. transactions.csv (UTF-8 with BOM for Excel compatibility, formula-injection hardened)
            var csv = new StringBuilder();
            csv.Append('\uFEFF');
            csv.AppendLine("日期,名称,类型,分类,金额(元),账户,对方账户,备注");
            long totalInc = 0, totalExp = 0;
            var entryRows = new List<(string Date, string Name, string Kind, string Cat, long Amount, string Acct)>();
            if (root.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in entriesEl.EnumerateArray())
                {
                    var date = e.TryGetProperty("date", out var dEl) ? dEl.GetString() ?? "" : "";
                    var name = e.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var kind = e.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? "exp" : "exp";
                    var cat = e.TryGetProperty("cat", out var cEl) ? cEl.GetString() ?? "" : "";
                    var amt = e.TryGetProperty("amount", out var aEl) && aEl.TryGetInt64(out var av) ? av : 0L;
                    var acctId = e.TryGetProperty("acct", out var acEl) && acEl.TryGetInt64(out var aid) ? aid : 0L;
                    var peerId = e.TryGetProperty("peerAcct", out var pEl) && pEl.TryGetInt64(out var pid) ? pid : 0L;
                    var note = e.TryGetProperty("note", out var noEl) ? noEl.GetString() ?? "" : "";
                    var acctName = accounts.TryGetValue(acctId, out var aInfo) ? aInfo.Name : $"#{acctId}";
                    var peerName = peerId > 0 && accounts.TryGetValue(peerId, out var pInfo) ? pInfo.Name : "";
                    var kindLabel = kind == "inc" ? "收入" : kind == "move" ? "内部划转" : kind == "adj" ? "余额校准" : "支出";
                    if (kind == "inc" && amt > 0) totalInc += amt;
                    else if (kind == "exp" && amt < 0) totalExp += -amt;

                    csv.AppendLine(string.Join(",",
                        CsvCell(date), CsvCell(name), CsvCell(kindLabel), CsvCell(cat),
                        FmtYuan(amt), CsvCell(acctName), CsvCell(peerName), CsvCell(note)));
                    entryRows.Add((date, name, kindLabel, cat, amt, acctName));
                }
            }
            WriteAtomic(Path.Combine(exportDir, "transactions.csv"), Encoding.UTF8.GetBytes(csv.ToString()));

            // 2. ledger-summary.md
            var md = new StringBuilder();
            md.AppendLine("# 账本导出汇总");
            md.AppendLine();
            md.AppendLine($"更新时间：{updatedAt}");
            md.AppendLine();
            var netAssets = accounts.Values.Where(a => a.InNet).Sum(a => a.Balance) + GoalSaved(root);
            var budgetCap = root.TryGetProperty("budgetCap", out var capEl) && capEl.TryGetInt64(out var cap) ? cap : 1_000_000L;
            md.AppendLine($"- 计入总资产余额（含存钱计划已划入）：¥{FmtYuan(netAssets)}");
            md.AppendLine($"- 月度预算上限：¥{FmtYuan(budgetCap)}");
            md.AppendLine($"- 全部账户累计收入：¥{FmtYuan(totalInc)} · 累计支出：¥{FmtYuan(totalExp)} · 条目数：{entryRows.Count}");
            md.AppendLine();
            md.AppendLine("## 账户列表");
            md.AppendLine();
            md.AppendLine("| 账户 | 类型 | 余额(元) | 计入总资产 | 计入预算 |");
            md.AppendLine("| --- | --- | ---: | --- | --- |");
            foreach (var a in accounts.Values)
            {
                md.AppendLine($"| {MdCell(a.Name)} | {MdCell(a.Type)} | {FmtYuan(a.Balance)} | {(a.InNet ? "是" : "否")} | {(a.InBudget ? "是" : "否")} |");
            }
            if (root.TryGetProperty("subscriptions", out var subsEl) && subsEl.ValueKind == JsonValueKind.Array && subsEl.GetArrayLength() > 0)
            {
                md.AppendLine();
                md.AppendLine("## 周期订阅");
                md.AppendLine();
                md.AppendLine("| 订阅名称 | 状态 | 周期 | 原价 | 折合人民币(元) | 锚定扣款日 | 日历提醒 |");
                md.AppendLine("| --- | --- | --- | ---: | ---: | --- | --- |");
                foreach (var s in subsEl.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    var sname = s.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
                    var st = s.TryGetProperty("status", out var stEl) && stEl.ValueEquals("cancelled") ? "已取消" : "生效中";
                    var cy = s.TryGetProperty("cycle", out var cyEl) ? cyEl.GetString() ?? "monthly" : "monthly";
                    var cyLbl = cy switch { "weekly" => "每周", "quarterly" => "每季", "yearly" => "每年", _ => "每月" };
                    var cur = s.TryGetProperty("currency", out var curEl) ? curEl.GetString() ?? "CNY" : "CNY";
                    var pc = s.TryGetProperty("priceCents", out var pcEl) && pcEl.TryGetInt64(out var pcv) ? pcv : 0L;
                    var rb = s.TryGetProperty("rateBp", out var rbEl) && rbEl.TryGetInt64(out var rbv) ? rbv : 72500L;
                    var cny = cur == "USD" ? (long)Math.Round(pc * (rb / 10000m), MidpointRounding.AwayFromZero) : pc;
                    var orig = cur == "USD" ? "$" + FmtYuan(pc) : "¥" + FmtYuan(pc);
                    var anchor = s.TryGetProperty("anchorDate", out var adEl) ? adEl.GetString() ?? "" : "";
                    var synced = !s.TryGetProperty("syncToCalendar", out var syEl) || syEl.ValueKind != JsonValueKind.False;
                    md.AppendLine($"| {MdCell(sname)} | {st} | {cyLbl} | {orig} | {FmtYuan(cny)} | {anchor} | {(st == "生效中" && synced ? "已联动" : "未联动")} |");
                }
            }
            WriteAtomic(Path.Combine(exportDir, "ledger-summary.md"), Encoding.UTF8.GetBytes(md.ToString()));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
        }
    }

    /// <summary>T-6. What the plan put aside left an account but still belongs to the owner.</summary>
    internal static long GoalSaved(JsonElement ledger) =>
        ledger.TryGetProperty("goal", out var goal) && goal.ValueKind == JsonValueKind.Object &&
        goal.TryGetProperty("saved", out var saved) && saved.ValueKind == JsonValueKind.Number && saved.TryGetInt64(out var cents) ? cents : 0;

    internal static string FmtYuan(long cents)
    {
        var sign = cents < 0 ? "-" : "";
        var abs = Math.Abs(cents);
        return $"{sign}{abs / 100}.{abs % 100:D2}";
    }

    private static string CsvCell(string raw)
    {
        var s = raw ?? "";
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            s = "'" + s;
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return s;
    }

    private static string MdCell(string raw) => (raw ?? "").Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string LocalDay(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? LocalDay(string at) =>
        DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? LocalDay(parsed) : null;

    private static void WriteAtomic(string path, ReadOnlySpan<byte> content)
    {
        var part = path + ".part";
        try
        {
            using (var stream = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(part, path, overwrite: true);
        }
        catch
        {
            Drop(part);
            throw;
        }
    }

    private static void Drop(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(error.Message); }
    }
}
