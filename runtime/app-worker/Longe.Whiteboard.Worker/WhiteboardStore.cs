using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.AppWorker;

namespace Longe.Whiteboard.Worker;

/// <summary>What the page and, through <c>longe.resource.read@1</c>, the Agent can ask of the whiteboards. One request
/// at a time: all windows share this process, and two of them may save the same board. Rules: semantics/whiteboard.</summary>
internal sealed partial class WhiteboardStore(string home)
{
    // A request and an answer hold 64 KiB. This many bytes are 60,000 characters of Base64.
    internal const int PartBytes = 45_000;
    internal const int MaxBoards = 100, MaxItems = 2_000, MaxBoardBytes = 8 << 20, MaxAssetBytes = 20 << 20;
    private const int MaxNameLength = 60, MaxPrefsBytes = 8 * 1024, MaxUploads = 4;
    private static readonly byte[] Blank = """{"frames":[],"cards":[],"edges":[]}"""u8.ToArray();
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

    private readonly BoardFiles files = new(home);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<Upload> uploads = [];
    // The board that is being read part by part, or was saved last.
    private (string Id, int Revision, byte[] Content)? last;
    private DateOnly swept;

    internal async Task<JsonElement> AnswerAsync(WorkerRequest request, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (request.Interface == ResourceRead) return ReadResource(request.Operation, request.Input);
            if (request.Interface != null) throw new InvalidOperationException(request.Interface);
            try
            {
                if (request.Operation is "surfaceBoards" or "receiveSurface") return Out(TransferSurface(request));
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
        "state" => State(),
        "validateSurface" => new { valid = DecodeSurface(input).Length != 0 },
        "readBoard" => ReadBoard(input),
        "saveBoard" => SaveBoard(input),
        "createBoard" => CreateBoard(input),
        "copyBoard" => CopyBoard(input),
        "renameBoard" => RenameBoard(input),
        "setSensitivity" => SetSensitivity(input),
        "deleteBoard" => DeleteBoard(input),
        "restoreBoard" => RestoreBoard(input),
        "forgetBoard" => ForgetBoard(input),
        "copies" => Copies(input),
        "setActive" => SetActive(input),
        "savePrefs" => SavePrefs(input),
        "saveAsset" => SaveAsset(input),
        "readAsset" => ReadAsset(input),
        _ => throw new InvalidOperationException(operation)
    };

    // ---- Boards ----

    private object State()
    {
        var index = files.Index;
        if (DateOnly.FromDateTime(DateTime.Now) is var today && swept != today)
        {
            swept = today;
            _ = SweepAsync();
        }
        return new
        {
            boards = Live(index).Select(Row),
            deleted = index.Boards.Where(entry => entry.DeletedAt != null).OrderByDescending(entry => entry.DeletedAt, StringComparer.Ordinal).Take(BoardFiles.KeptDeleted).Select(Row),
            active = Live(index).Any(entry => entry.Id == index.Active) ? index.Active : Live(index).FirstOrDefault()?.Id,
            prefs = index.Prefs,
            repaired = files.Repaired ? (bool?)true : null
        };
    }

    private async Task SweepAsync()
    {
        // The board on the screen comes first.
        await Task.Delay(TimeSpan.FromSeconds(5));
        await gate.WaitAsync();
        try { files.Sweep(DateTimeOffset.Now); }
        catch (Exception error) when (error is Refused or IOException or UnauthorizedAccessException) { Console.Error.WriteLine(error.Message); }
        finally { gate.Release(); }
    }

    private object ReadBoard(JsonElement input)
    {
        var entry = Live(Text(input, "boardId"));
        var offset = Number(input, "offset") ?? 0;
        // A board that was saved while it was being read is read again from the start.
        if (offset > 0 && Number(input, "revision") != entry.Revision) throw new Refused("restart");
        var content = Content(entry);
        if (offset < 0 || offset > content.Length) throw new Refused("restart");
        var end = Math.Min(content.Length, offset + PartBytes);
        return new { board = Row(entry), chunk = Convert.ToBase64String(content, offset, end - offset), total = content.Length, next = end < content.Length ? (int?)end : null };
    }

    private object SaveBoard(JsonElement input)
    {
        var id = Text(input, "boardId");
        Live(id);
        if (Receive(input, MaxBoardBytes, out var more) is not { } content) return more!;
        var entry = Live(id);
        var before = Content(entry);
        // R-3. The answer to an earlier try may have been lost, so the same content again is no conflict.
        if (content.AsSpan().SequenceEqual(before)) return new { board = Row(entry) };
        if (Number(input, "base") != entry.Revision) throw new Refused("conflict");
        return Commit(entry, content);
    }

    // R-1, R-3, R-14. User edits and received cards share one atomic write and daily-copy path.
    private object Commit(BoardEntry entry, byte[] content)
    {
        var id = entry.Id;
        var (items, surfaces) = Check(content);
        var now = DateTimeOffset.Now;
        files.KeepCopy(entry, now);
        return new { board = Store(new() { Id = entry.Id, Name = entry.Name, CreatedAt = entry.CreatedAt, UpdatedAt = Stamp(now), Revision = entry.Revision + 1, Items = items, Surfaces = surfaces, Sensitivity = BoardFiles.NormalizeSensitivity(entry.Sensitivity) }, content) };
    }

    private object CreateBoard(JsonElement input)
    {
        if (Flag(input, "onlyIfNone") && Live(files.Index).FirstOrDefault() is { } first) return new { board = Row(first) };
        var name = Name(input);
        var content = Blank;
        if (input.TryGetProperty("chunk", out var chunk) && chunk.ValueKind == JsonValueKind.String)
        {
            if (Receive(input, MaxBoardBytes, out var more) is not { } received) return more!;
            content = received;
        }
        // R-3, R-10. A draft saved under a new name may come from a stale window. Use the
        // stricter lock on the draft and the source as it stands when the last chunk arrives.
        var sourceId = Text(input, "sourceBoardId");
        var sensitivity = "public";
        if (sourceId.Length > 0)
        {
            var source = files.Index.Boards.FirstOrDefault(entry => entry.Id == sourceId);
            if (source == null || SensitivityOf(source) == "secret" || Flag(input, "localOnly")) sensitivity = "secret";
        }
        return new { board = Add(name, content, sensitivity) };
    }

    private object CopyBoard(JsonElement input)
    {
        var entry = files.Index.Boards.FirstOrDefault(entry => entry.Id == Text(input, "boardId")) ?? throw new Refused("missing");
        var day = Text(input, "day");
        // R-2, R-4, R-10. An automatic backup or a restored daily copy keeps its original protection.
        var copy = day.Length > 0 ? files.ReadCopy(entry.Id, day) : null;
        var sensitivity = copy != null && SensitivityOf(copy.Entry) == "secret" ? "secret" : SensitivityOf(entry);
        return new { board = Add(Name(input), copy?.Content ?? Content(entry), sensitivity) };
    }

    private object RenameBoard(JsonElement input)
    {
        var entry = Live(Text(input, "boardId"));
        var name = Name(input);
        var renamed = new BoardEntry { Id = entry.Id, Name = name, CreatedAt = entry.CreatedAt, UpdatedAt = entry.UpdatedAt, Revision = entry.Revision, Items = entry.Items, Surfaces = entry.Surfaces, Sensitivity = BoardFiles.NormalizeSensitivity(entry.Sensitivity) };
        return new { board = Store(renamed, Content(entry)) };
    }

    private object SetSensitivity(JsonElement input)
    {
        var entry = Live(Text(input, "boardId"));
        var raw = Text(input, "sensitivity").Trim().ToLowerInvariant();
        if (raw is not ("public" or "secret")) throw new Refused("bad_sensitivity");
        var updated = new BoardEntry { Id = entry.Id, Name = entry.Name, CreatedAt = entry.CreatedAt, UpdatedAt = entry.UpdatedAt, Revision = entry.Revision, Items = entry.Items, Surfaces = entry.Surfaces, Sensitivity = raw };
        return new { board = Store(updated, Content(entry)) };
    }

    private object DeleteBoard(JsonElement input)
    {
        var id = Live(Text(input, "boardId")).Id;
        files.Change(next => next.Boards.First(entry => entry.Id == id).DeletedAt = Stamp(DateTimeOffset.Now));
        return State();
    }

    private object RestoreBoard(JsonElement input)
    {
        var id = Deleted(input).Id;
        Room();
        files.Change(next => next.Boards.First(entry => entry.Id == id).DeletedAt = null);
        return State();
    }

    private object ForgetBoard(JsonElement input)
    {
        files.Forget(Deleted(input).Id);
        return State();
    }

    private object Copies(JsonElement input)
    {
        var id = Text(input, "boardId");
        if (files.Index.Boards.All(entry => entry.Id != id)) throw new Refused("missing");
        return new { copies = files.Copies(id).Select(copy => new { day = copy.Day, items = copy.Entry.Items, updatedAt = copy.Entry.UpdatedAt }) };
    }

    private object SetActive(JsonElement input)
    {
        var id = Live(Text(input, "boardId")).Id;
        if (files.Index.Active != id) files.Change(next => next.Active = id);
        return new { active = id };
    }

    private object SavePrefs(JsonElement input)
    {
        if (!input.TryGetProperty("prefs", out var prefs) || prefs.ValueKind != JsonValueKind.Object ||
            JsonSerializer.SerializeToUtf8Bytes(prefs, Wire).Length > MaxPrefsBytes) throw new Refused("bad_prefs");
        files.Change(next => next.Prefs = prefs);
        return new { prefs };
    }

    // ---- Pictures and files ----

    private object SaveAsset(JsonElement input) =>
        Receive(input, MaxAssetBytes, out var more) is { } content
            ? new { asset = files.SaveAsset(content, Text(input, "extension")), total = content.Length } : more!;

    private object ReadAsset(JsonElement input)
    {
        using var file = files.OpenAsset(Text(input, "asset"));
        var offset = Number(input, "offset") ?? 0;
        if (offset < 0 || offset > file.Length) throw new Refused("restart");
        var part = new byte[(int)Math.Min(PartBytes, file.Length - offset)];
        file.Position = offset;
        file.ReadExactly(part);
        var end = offset + part.Length;
        return new { chunk = Convert.ToBase64String(part), total = file.Length, next = end < file.Length ? (int?)end : null };
    }

    // ---- What the operations share ----

    private object Add(string name, byte[] content, string sensitivity)
    {
        Room();
        var (items, surfaces) = Check(content);
        var now = Stamp(DateTimeOffset.Now);
        return Store(new() { Id = "b-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)), Name = name, CreatedAt = now, UpdatedAt = now, Revision = 1, Items = items, Surfaces = surfaces, Sensitivity = sensitivity }, content);
    }

    /// <summary>The board first, then the index, then the copy to read. After a power cut in between the board counts.</summary>
    private object Store(BoardEntry entry, byte[] content)
    {
        files.Save(entry, content);
        last = (entry.Id, entry.Revision, content);
        files.SaveText(entry, BoardText.Markdown(entry.Name, BoardText.Items(content)));
        return Row(entry);
    }

    private byte[] Content(BoardEntry entry)
    {
        if (last is { } known && known.Id == entry.Id && known.Revision == entry.Revision) return known.Content;
        var content = files.Read(entry.Id).Content;
        last = (entry.Id, entry.Revision, content);
        return content;
    }

    /// <summary>One part of something longer. Parts come in order, and null says that more are to follow. What was sent
    /// before this process was started again is gone: then the page sends everything once more.</summary>
    private byte[]? Receive(JsonElement input, int limit, out object? more)
    {
        more = null;
        int offset = Number(input, "offset") ?? 0, total = Number(input, "total") ?? -1;
        if (total > limit) throw new Refused("too_large");
        var part = Convert.FromBase64String(Text(input, "chunk"));
        Upload upload;
        if (offset == 0)
        {
            if (part.Length == total) return part;
            if (total < part.Length) throw new Refused("restart");
            uploads.Add(upload = new(total));
            if (uploads.Count > MaxUploads) uploads.RemoveAt(0);
        }
        else upload = uploads.FirstOrDefault(one => one.Id == Text(input, "upload")) ?? throw new Refused("restart");
        if (upload.Filled != offset || upload.Content.Length != total || part.Length == 0 || part.Length > total - offset) throw new Refused("restart");
        part.CopyTo(upload.Content, offset);
        upload.Filled += part.Length;
        if (upload.Filled == total)
        {
            uploads.Remove(upload);
            return upload.Content;
        }
        more = new { upload = upload.Id, next = upload.Filled };
        return null;
    }

    /// <summary>R-1, R-6. Only what the page can show again is stored. Counts the sections and the things on the board.</summary>
    private static (int Items, int Surfaces) Check(byte[] content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (!BoardFiles.Whole(document.RootElement)) throw new Refused("bad_board");
            int Count(string list) => document.RootElement.GetProperty(list).GetArrayLength();
            var items = Count("frames") + Count("cards");
            if (items + Count("edges") > MaxItems) throw new Refused("too_many");
            var surfaces = document.RootElement.GetProperty("cards").EnumerateArray().Count(c => Text(c, "kind") == "surface");
            return (items, surfaces);
        }
        catch (JsonException) { throw new Refused("bad_board"); }
    }

    private void Room()
    {
        if (Live(files.Index).Count() >= MaxBoards) throw new Refused("full");
    }

    private static IEnumerable<BoardEntry> Live(BoardIndex index) => index.Boards.Where(entry => entry.DeletedAt == null);

    private BoardEntry Live(string id) => Live(files.Index).FirstOrDefault(entry => entry.Id == id) ?? throw new Refused("missing");

    private BoardEntry Deleted(JsonElement input) =>
        files.Index.Boards.FirstOrDefault(entry => entry.Id == Text(input, "boardId") && entry.DeletedAt != null) ?? throw new Refused("missing");

    // All rows and the settings are one answer. With the longest names they still fit into it.
    private static object Row(BoardEntry entry) => new { entry.Id, entry.Name, entry.UpdatedAt, entry.Revision, entry.Items, sensitivity = BoardFiles.NormalizeSensitivity(entry.Sensitivity), entry.DeletedAt };

    private static string Name(JsonElement input, string field = "name")
    {
        var name = Text(input, field).Trim();
        var runes = name.EnumerateRunes().ToList();
        return runes.Count is 0 or > MaxNameLength || runes.Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse && rune.Value != 0x200D) ? throw new Refused("bad_name") : name;
    }

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string Text(JsonElement input, string name) => BoardText.Text(input, name);

    private static bool Flag(JsonElement input, string name) => input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static int? Number(JsonElement input, string name) =>
        input.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static JsonElement Out(object answer) => JsonSerializer.SerializeToElement(answer, Wire);
}
