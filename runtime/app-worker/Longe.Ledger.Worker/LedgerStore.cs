using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.AppWorker;

namespace Longe.Ledger.Worker;

/// <summary>D-143 / Ledger R-1..R-8. Serialized worker handling chunked read/write, optimistic revision lock,
/// daily backup restore, and read-only Agent projection (longe.resource.read@1).</summary>
internal sealed partial class LedgerStore(string home)
{
    // WorkerConnection caps each JSON message at 64 KiB; 45,000 raw bytes encode to 60,000 Base64 chars.
    internal const int PartBytes = 45_000;
    internal const int MaxAccounts = 50, MaxEntries = 20_000, MaxSubscriptions = 200, MaxLedgerBytes = 8 << 20;
    private const int MaxNameRunes = 60, MaxCatRunes = 40, MaxPlanRunes = 80, MaxUploads = 4;
    private const long MaxAmountCents = 999_999_999L;
    // R-6 limits one entry, not what an account adds up to. This only keeps sums exact in the page's numbers.
    private const long MaxBalanceCents = 99_999_999_999_999L;

    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class Upload(int total)
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly byte[] Content = new byte[total];
        internal int Filled;
    }

    private readonly LedgerFiles files = new(home);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<Upload> uploads = [];
    private StoredLedger? cached;

    internal async Task<JsonElement> AnswerAsync(WorkerRequest request, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (request.Interface == ResourceRead) return ReadResource(request.Operation, request.Input);
            if (request.Interface != null) throw new InvalidOperationException(request.Interface);
            try
            {
                return Out(Answer(request.Operation, request.Input));
            }
            catch (Refused refused) { return Out(new { refused = refused.Code }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(error);
                return Out(new { refused = "storage" });
            }
        }
        finally { gate.Release(); }
    }

    private object Answer(string operation, JsonElement input) => operation switch
    {
        "meta" => Meta(),
        "readLedger" => ReadLedger(input),
        "saveLedger" => SaveLedger(input),
        "restoreCopy" => RestoreCopy(input),
        _ => throw new InvalidOperationException(operation)
    };

    private StoredLedger Current()
    {
        var current = files.ReadCurrent();
        cached = current;
        return current;
    }

    private object Meta()
    {
        var copies = files.ListCopies().Select(c => new
        {
            day = c.Day,
            updatedAt = c.UpdatedAt,
            revision = c.Revision,
            accountCount = c.AccountCount,
            entryCount = c.EntryCount
        }).ToArray();
        try
        {
            var current = Current();
            return new
            {
                revision = current.Meta.Revision,
                updatedAt = current.Meta.UpdatedAt,
                hasData = current.Meta.HasData,
                copies
            };
        }
        catch (Refused refused) when (refused.Code == "unreadable")
        {
            return new { refused = "unreadable", copies };
        }
    }

    private object ReadLedger(JsonElement input)
    {
        // The later parts of one read come from what its first part read, not from parsing the whole file again.
        var current = IntProp(input, "offset") > 0 && cached is { Meta.HasData: true } known && known.Meta.Revision == IntProp(input, "revision") ? known : Current();
        if (!current.Meta.HasData)
        {
            return new
            {
                revision = 0,
                updatedAt = "",
                hasData = false,
                chunk = "",
                total = 0
            };
        }
        var offset = IntProp(input, "offset") ?? 0;
        if (offset > 0 && IntProp(input, "revision") != current.Meta.Revision)
            throw new Refused("restart");
        var bytes = current.Content;
        if (offset < 0 || offset > bytes.Length) throw new Refused("restart");
        var take = Math.Min(PartBytes, bytes.Length - offset);
        var next = offset + take < bytes.Length ? (int?)(offset + take) : null;
        return new
        {
            revision = current.Meta.Revision,
            updatedAt = current.Meta.UpdatedAt,
            hasData = true,
            chunk = Convert.ToBase64String(bytes, offset, take),
            total = bytes.Length,
            next
        };
    }

    private object SaveLedger(JsonElement input)
    {
        var bytes = Receive(input);
        if (bytes is { Next: not null }) return new { upload = bytes.Upload, next = bytes.Next };
        var payload = bytes.Content!;

        var baseRev = IntProp(input, "base") ?? -1;
        var current = Current();
        if (baseRev != current.Meta.Revision)
        {
            // R-4: re-sending byte-identical content after a lost receipt is idempotent, not a conflict.
            if (current.Meta.HasData && current.Content.AsSpan().SequenceEqual(payload))
                return new { revision = current.Meta.Revision, updatedAt = current.Meta.UpdatedAt };
            throw new Refused("conflict");
        }

        int accountCount, entryCount;
        try { (accountCount, entryCount) = ValidatePayload(payload); }
        catch (InvalidOperationException) { throw new Refused("bad_ledger"); } // A number where text belongs, or the other way round.
        var now = DateTimeOffset.Now;
        var updatedAt = now.ToString("O", CultureInfo.InvariantCulture);
        var nextRev = current.Meta.Revision + 1;
        var saved = files.Save(nextRev, updatedAt, payload, accountCount, entryCount, now);
        cached = new(saved, payload);
        cachedResource = null;
        return new { revision = saved.Revision, updatedAt = saved.UpdatedAt };
    }

    private object RestoreCopy(JsonElement input)
    {
        var day = StrProp(input, "day");
        var saved = files.RestoreCopy(day, DateTimeOffset.Now);
        cached = null;
        cachedResource = null;
        return new { revision = saved.Revision, updatedAt = saved.UpdatedAt };
    }

    private (byte[]? Content, string? Upload, int? Next) Receive(JsonElement input)
    {
        var total = IntProp(input, "total") ?? throw new Refused("bad_ledger");
        var offset = IntProp(input, "offset") ?? throw new Refused("bad_ledger");
        if (total <= 0 || total > MaxLedgerBytes) throw new Refused(total > MaxLedgerBytes ? "too_large" : "bad_ledger");
        var chunkText = StrProp(input, "chunk");
        byte[] part;
        try { part = Convert.FromBase64String(chunkText); }
        catch (FormatException) { throw new Refused("bad_ledger"); }
        if (part.Length == 0 || offset < 0 || offset + part.Length > total) throw new Refused("bad_ledger");

        if (offset == 0 && part.Length == total) return (part, null, null);

        Upload upload;
        if (offset == 0)
        {
            while (uploads.Count >= MaxUploads) uploads.RemoveAt(0);
            upload = new Upload(total);
            uploads.Add(upload);
        }
        else
        {
            var id = StrProp(input, "upload");
            upload = uploads.FirstOrDefault(u => u.Id == id) ?? throw new Refused("restart");
            if (upload.Content.Length != total || upload.Filled != offset) throw new Refused("restart");
        }

        Buffer.BlockCopy(part, 0, upload.Content, offset, part.Length);
        upload.Filled += part.Length;
        if (upload.Filled < total) return (null, upload.Id, upload.Filled);
        uploads.Remove(upload);
        return (upload.Content, null, null);
    }

    /// <summary>R-1, R-6. Enforces strict schema, integer-cent ranges, name rules and collection caps.</summary>
    internal static (int AccountCount, int EntryCount) ValidatePayload(byte[] payload)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payload); }
        catch (JsonException) { throw new Refused("bad_ledger"); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new Refused("bad_ledger");
            if (!root.TryGetProperty("accounts", out var accountsEl) || accountsEl.ValueKind != JsonValueKind.Array)
                throw new Refused("bad_ledger");
            if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
                throw new Refused("bad_ledger");

            var accountCount = accountsEl.GetArrayLength();
            var entryCount = entriesEl.GetArrayLength();
            if (accountCount < 1 || accountCount > MaxAccounts) throw new Refused(accountCount > MaxAccounts ? "too_many" : "bad_ledger");
            if (entryCount > MaxEntries) throw new Refused("too_many");

            if (!root.TryGetProperty("budgetCap", out var capEl) || !capEl.TryGetInt64(out var cap) || cap < 0 || cap > MaxAmountCents)
                throw new Refused("bad_ledger");

            var seenAcctIds = new HashSet<long>();
            foreach (var a in accountsEl.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) throw new Refused("bad_ledger");
                if (!a.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id) || id <= 0 || !seenAcctIds.Add(id))
                    throw new Refused("bad_ledger");
                var name = a.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                if (!ValidName(name, MaxNameRunes)) throw new Refused("bad_name");
                if (!a.TryGetProperty("balance", out var bEl) || !bEl.TryGetInt64(out var bal) || bal is > MaxBalanceCents or < -MaxBalanceCents)
                    throw new Refused("bad_ledger");
                if (a.TryGetProperty("alertFloor", out var fEl) && (!fEl.TryGetInt64(out var floor) || floor < 0 || floor > MaxAmountCents))
                    throw new Refused("bad_ledger");
            }

            foreach (var e in entriesEl.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) throw new Refused("bad_ledger");
                var name = e.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                if (!ValidName(name, MaxNameRunes)) throw new Refused("bad_name");
                var cat = e.TryGetProperty("cat", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() ?? "" : "";
                if (!ValidName(cat, MaxCatRunes)) throw new Refused("bad_ledger");
                if (!e.TryGetProperty("amount", out var aEl) || !aEl.TryGetInt64(out var amt) || amt is > MaxAmountCents or < -MaxAmountCents)
                    throw new Refused("bad_ledger");
                var kind = e.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() ?? "" : "";
                if (kind is not ("exp" or "inc" or "move" or "adj")) throw new Refused("bad_ledger");
                if (!e.TryGetProperty("acct", out var acEl) || !acEl.TryGetInt64(out var aid) || aid <= 0)
                    throw new Refused("bad_ledger");
                var date = e.TryGetProperty("date", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() ?? "" : "";
                if (date.Length != 10 || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw new Refused("bad_ledger");
            }

            // D-150 / Ledger R-9: optional recurring subscriptions validation.
            if (root.TryGetProperty("subscriptions", out var subsEl))
            {
                if (subsEl.ValueKind != JsonValueKind.Array) throw new Refused("bad_ledger");
                if (subsEl.GetArrayLength() > MaxSubscriptions) throw new Refused("too_many");
                var seenSubIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var s in subsEl.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) throw new Refused("bad_ledger");
                    var sid = s.TryGetProperty("id", out var sidEl) && sidEl.ValueKind == JsonValueKind.String ? sidEl.GetString() ?? "" : "";
                    if (!ValidName(sid, 64) || !seenSubIds.Add(sid.Trim())) throw new Refused("bad_ledger");
                    var sname = s.TryGetProperty("name", out var snEl) && snEl.ValueKind == JsonValueKind.String ? snEl.GetString() ?? "" : "";
                    if (!ValidName(sname, MaxNameRunes)) throw new Refused("bad_name");
                    if (s.TryGetProperty("plan", out var spEl) && spEl.ValueKind == JsonValueKind.String)
                    {
                        var plan = spEl.GetString() ?? "";
                        if (plan.Length > 0 && !ValidOptionalText(plan, MaxPlanRunes)) throw new Refused("bad_name");
                    }
                    var cur = s.TryGetProperty("currency", out var curEl) && curEl.ValueKind == JsonValueKind.String ? curEl.GetString() ?? "" : "";
                    if (cur is not ("CNY" or "USD")) throw new Refused("bad_ledger");
                    if (!s.TryGetProperty("priceCents", out var pcEl) || !pcEl.TryGetInt64(out var pc) || pc <= 0 || pc > MaxAmountCents)
                        throw new Refused("bad_ledger");
                    if (s.TryGetProperty("rateBp", out var rbEl) && (!rbEl.TryGetInt64(out var rb) || rb < 100 || rb > 10_000_000))
                        throw new Refused("bad_ledger");
                    var cycle = s.TryGetProperty("cycle", out var cyEl) && cyEl.ValueKind == JsonValueKind.String ? cyEl.GetString() ?? "" : "";
                    if (cycle is not ("weekly" or "monthly" or "quarterly" or "yearly")) throw new Refused("bad_ledger");
                    var anchor = s.TryGetProperty("anchorDate", out var adEl) && adEl.ValueKind == JsonValueKind.String ? adEl.GetString() ?? "" : "";
                    if (!IsExactDate(anchor)) throw new Refused("bad_ledger");
                    if (!s.TryGetProperty("accountId", out var acIdEl) || !acIdEl.TryGetInt64(out var acId) || acId <= 0)
                        throw new Refused("bad_ledger");
                    var status = s.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() ?? "" : "";
                    if (status is not ("active" or "cancelled")) throw new Refused("bad_ledger");
                    if (s.TryGetProperty("remindOffsets", out var roEl))
                    {
                        if (roEl.ValueKind != JsonValueKind.Array || roEl.GetArrayLength() > 4) throw new Refused("bad_ledger");
                        foreach (var off in roEl.EnumerateArray())
                            if (!off.TryGetInt32(out var d) || d < 0 || d > 30) throw new Refused("bad_ledger");
                    }
                    if (s.TryGetProperty("remindTime", out var rtEl) && rtEl.ValueKind == JsonValueKind.String)
                    {
                        var rt = (rtEl.GetString() ?? "").Trim();
                        if (rt.Length > 0 && (rt.Length != 5 || rt[2] != ':' || !int.TryParse(rt[..2], out var hh) || !int.TryParse(rt[3..], out var mm) || hh is < 0 or > 23 || mm is < 0 or > 59))
                            throw new Refused("bad_ledger");
                    }
                    if (s.TryGetProperty("cancelledAt", out var caEl) && caEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(caEl.GetString()) && !IsExactDate(caEl.GetString()!))
                        throw new Refused("bad_ledger");
                    if (s.TryGetProperty("serviceEndMemo", out var seEl) && seEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(seEl.GetString()) && !IsExactDate(seEl.GetString()!))
                        throw new Refused("bad_ledger");
                    if (s.TryGetProperty("lastBookedCycle", out var lbEl) && lbEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(lbEl.GetString()) && !IsExactDate(lbEl.GetString()!))
                        throw new Refused("bad_ledger");
                }
            }

            return (accountCount, entryCount);
        }
    }

    private static bool IsExactDate(string value) =>
        value.Length == 10 && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static bool ValidOptionalText(string value, int maxRunes)
    {
        var count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (System.Text.Rune.IsControl(rune)) return false;
            if (++count > maxRunes) return false;
        }
        return true;
    }

    private static bool ValidName(string value, int maxRunes)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return false;
        var count = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (System.Text.Rune.IsControl(rune)) return false;
            if (++count > maxRunes) return false;
        }
        return true;
    }

    private static string StrProp(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int? IntProp(JsonElement input, string name) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static JsonElement Out(object value) => JsonSerializer.SerializeToElement(value, Wire);
}
