using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Longe.Whiteboard.Worker;

/// <summary>Why the store does not do something. The page turns the code into a sentence.</summary>
internal sealed class Refused(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

internal sealed class BoardIndex
{
    public int Schema { get; set; } = BoardFiles.Schema;
    public string Active { get; set; } = "";
    public List<BoardEntry> Boards { get; set; } = [];
    public JsonElement? Prefs { get; set; }
    public string SweptOn { get; set; } = "";
}

internal sealed class BoardEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public int Revision { get; set; }
    public int Items { get; set; }
    public string Sensitivity { get; set; } = "public";
    // R-14. Keep the public count independent of cards omitted from the Agent projection.
    public int Surfaces { get; set; }
    public string? DeletedAt { get; set; }
}

/// <summary>One board as it is on disk. <c>Content</c> is the page's own JSON, byte for byte.</summary>
internal sealed record StoredBoard(BoardEntry Entry, byte[] Content);

/// <summary>The private folder of the whiteboard. A board's own file is the truth about its content and revision,
/// the index about order, what is deleted and which board was open last.
/// <code>
/// index.json   boards/{id}.json   copies/{id}/{day}.json   assets/{sha256}.{ext}   text/{name}-{id}.md
/// </code></summary>
internal sealed partial class BoardFiles
{
    internal const int Schema = 1, KeptDeleted = 30;
    private const int KeptCopies = 7, DeletedDays = 30, UnusedAssetDays = 3, HeaderBytes = 4096;
    private static readonly JsonSerializerOptions Disk = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        WriteIndented = true
    };

    private readonly string home, boards, copies, assets, texts;
    private BoardIndex index = new();
    // Whiteboard R-2. A later Longe wrote this folder. This one neither reads nor changes it.
    private bool newer;

    internal BoardFiles(string home)
    {
        this.home = home;
        boards = Path.Combine(home, "boards");
        copies = Path.Combine(home, "copies");
        assets = Path.Combine(home, "assets");
        texts = Path.Combine(home, "text");
        Load();
        if (newer) return;
        foreach (var part in new[] { home, boards, assets, texts }.SelectMany(at => Directory.EnumerateFiles(at, "*.part"))
            .Concat(Directory.EnumerateFiles(copies, "*.part", SearchOption.AllDirectories))) Drop(part);
    }

    /// <summary>The index was unreadable and has been made again from the boards that are there.</summary>
    internal bool Repaired { get; private set; }

    internal BoardIndex Index => newer ? throw new Refused("newer") : index;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();
    [GeneratedRegex("^[0-9a-f]{64}\\.[a-z0-9]{1,8}$")]
    private static partial Regex AssetPattern();
    [GeneratedRegex("[0-9a-f]{64}\\.[a-z0-9]{1,8}")]
    private static partial Regex AssetInText();
    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}$")]
    private static partial Regex DayPattern();
    // Not all of \p{C}: the halves of an emoji or a rare character belong to it, and the name would lose them.
    [GeneratedRegex("[\\\\/:*?\"<>|\\p{Cc}\\p{Cf}\\p{Co}\\p{Cn}]+")]
    private static partial Regex UnsafeInFileName();

    internal static bool ValidId(string? id) => id != null && IdPattern().IsMatch(id);

    /// <summary>D-130 / Whiteboard R-10: default public; missing or empty reads as public, unknown non-empty fails closed to secret.</summary>
    internal static string NormalizeSensitivity(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "public", StringComparison.OrdinalIgnoreCase)
            ? "public"
            : "secret";

    // ---- Index ----

    private void Load()
    {
        var path = Path.Combine(home, "index.json");
        if (File.Exists(path))
        {
            try
            {
                // R-2. A future index may use a different shape. Check before decoding it or cleaning up its files.
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
                if (root.TryGetProperty("schema", out var schema) && schema.ValueKind == JsonValueKind.Number &&
                    schema.TryGetInt32(out var version) && version > Schema)
                {
                    newer = true;
                    return;
                }
                var read = root.Deserialize<BoardIndex>(Disk) ?? throw new JsonException();
                read.Boards.RemoveAll(entry => !ValidId(entry?.Id));
                foreach (var entry in read.Boards) entry.Sensitivity = NormalizeSensitivity(entry.Sensitivity);
                index = read;
            }
            catch (JsonException)
            {
                File.Move(path, Path.Combine(home, $"index.unreadable-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json"), overwrite: true);
                Repaired = true;
            }
        }
        foreach (var folder in new[] { boards, copies, assets, texts }) Directory.CreateDirectory(folder);
        // A board is written before the index, so after a power cut the board may be one step ahead, or new.
        foreach (var file in Directory.EnumerateFiles(boards, "*.json").Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!ValidId(id)) continue;
            var known = index.Boards.FirstOrDefault(entry => entry.Id == id);
            if (Header(file) is { } header)
            {
                if (known == null) index.Boards.Add(header);
                else (known.Name, known.Revision, known.Items, known.Surfaces, known.UpdatedAt, known.Sensitivity) = (header.Name, header.Revision, header.Items, header.Surfaces, header.UpdatedAt, header.Sensitivity);
            }
            else if (known == null) index.Boards.Add(new BoardEntry { Id = id });
        }
        // The file goes first when a board is given up, so what is left of it has nothing to bring back.
        index.Boards.RemoveAll(entry => entry.DeletedAt != null && !File.Exists(Path.Combine(boards, entry.Id + ".json")));
    }

    /// <summary>All of the change is kept, or none of it.</summary>
    internal void Change(Action<BoardIndex> change)
    {
        var next = JsonSerializer.Deserialize<BoardIndex>(JsonSerializer.SerializeToUtf8Bytes(Index, Disk), Disk)!;
        change(next);
        WriteIndex(next);
        index = next;
    }

    private void WriteIndex(BoardIndex value) => Write(Path.Combine(home, "index.json"), JsonSerializer.SerializeToUtf8Bytes(value, Disk));

    // ---- Boards ----

    internal StoredBoard Read(string id) => ReadFile(Path.Combine(boards, id + ".json"));

    internal void Save(BoardEntry entry, byte[] content)
    {
        var buffer = new ArrayBufferWriter<byte>(content.Length + 512);
        using (var json = new Utf8JsonWriter(buffer, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            // The header stays in front of the content: it is read without the rest.
            json.WriteStartObject();
            json.WriteNumber("schema", Schema);
            json.WriteString("id", entry.Id);
            json.WriteString("name", entry.Name);
            json.WriteString("createdAt", entry.CreatedAt);
            json.WriteString("updatedAt", entry.UpdatedAt);
            json.WriteNumber("revision", entry.Revision);
            json.WriteNumber("items", entry.Items);
            json.WriteString("sensitivity", NormalizeSensitivity(entry.Sensitivity));
            if (entry.Surfaces > 0) json.WriteNumber("surfaces", entry.Surfaces);
            json.WritePropertyName("board");
            json.WriteRawValue(content, skipInputValidation: true);
            json.WriteEndObject();
        }
        Write(Path.Combine(boards, entry.Id + ".json"), buffer.WrittenSpan);
        // R-1, R-3. The file is committed. A stale index must never let the next writer reuse the old revision.
        // Only this derived part of the index is recoverable by Load. Index-only updates still go through Change.
        var place = index.Boards.FindIndex(other => other.Id == entry.Id);
        if (place < 0) index.Boards.Add(entry);
        else index.Boards[place] = entry;
        try { WriteIndex(index); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(error.Message); }
    }

    private static StoredBoard ReadFile(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            if (root.GetProperty("schema").GetInt32() > Schema) throw new Refused("newer");
            var content = root.GetProperty("board");
            // R-2. A file can be good JSON and still not hold a board. That is no empty board.
            if (!Whole(content)) throw new JsonException();
            return new(new BoardEntry
            {
                Id = root.GetProperty("id").GetString()!,
                Name = root.GetProperty("name").GetString() ?? "",
                CreatedAt = root.GetProperty("createdAt").GetString() ?? "",
                UpdatedAt = root.GetProperty("updatedAt").GetString() ?? "",
                Revision = root.GetProperty("revision").GetInt32(),
                Items = root.GetProperty("items").GetInt32(),
                Sensitivity = root.TryGetProperty("sensitivity", out var sens) && sens.ValueKind == JsonValueKind.String
                    ? NormalizeSensitivity(sens.GetString())
                    : "public",
                Surfaces = root.TryGetProperty("surfaces", out var count) ? count.GetInt32() : 0
            }, JsonMarshal.GetRawUtf8Value(content).ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new Refused("unreadable");
        }
    }

    // One from a later Longe is not broken, only not for this one.
    private static bool Readable(string path)
    {
        try { return ReadFile(path) != null; }
        catch (Refused refused) { return refused.Code == "newer"; }
    }

    /// <summary>What stands in front of the content, or null when it cannot be read.</summary>
    private static BoardEntry? Header(string path)
    {
        try
        {
            var start = new byte[HeaderBytes];
            int length;
            using (var file = File.OpenRead(path)) length = file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            var json = new Utf8JsonReader(start.AsSpan(0, length), isFinalBlock: false, default);
            var entry = new BoardEntry();
            while (json.Read())
            {
                if (json.TokenType != JsonTokenType.PropertyName) continue;
                var name = json.GetString();
                if (name == "board") return ValidId(entry.Id) ? entry : null;
                json.Read();
                switch (name)
                {
                    case "schema" when json.GetInt32() > Schema: return null;
                    case "id": entry.Id = json.GetString()!; break;
                    case "name": entry.Name = json.GetString() ?? ""; break;
                    case "createdAt": entry.CreatedAt = json.GetString() ?? ""; break;
                    case "updatedAt": entry.UpdatedAt = json.GetString() ?? ""; break;
                    case "revision": entry.Revision = json.GetInt32(); break;
                    case "items": entry.Items = json.GetInt32(); break;
                    case "sensitivity": entry.Sensitivity = NormalizeSensitivity(json.GetString()); break;
                    case "surfaces": entry.Surfaces = json.GetInt32(); break;
                }
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    // ---- Daily copies, R-4 ----

    /// <summary>Before the first change on a new day: keeps the board as the last day left it, under that day.</summary>
    internal void KeepCopy(BoardEntry entry, DateTimeOffset now)
    {
        if (entry.Items == 0 || Day(entry.UpdatedAt) is not { } day || string.CompareOrdinal(day, Day(now)) >= 0) return;
        var folder = Path.Combine(copies, entry.Id);
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, day + ".json");
        if (File.Exists(copy) && Readable(copy)) return;
        Write(copy, File.ReadAllBytes(Path.Combine(boards, entry.Id + ".json")));
        foreach (var old in CopyFiles(entry.Id).Skip(KeptCopies)) Drop(old);
    }

    internal IEnumerable<(string Day, BoardEntry Entry)> Copies(string id) =>
        CopyFiles(id).Select(file => (Path.GetFileNameWithoutExtension(file), Header(file)))
            .Where(copy => copy.Item2 != null).Select(copy => (copy.Item1, copy.Item2!));

    internal StoredBoard ReadCopy(string id, string day) =>
        DayPattern().IsMatch(day) ? ReadFile(Path.Combine(copies, id, day + ".json")) : throw new Refused("missing");

    private IEnumerable<string> CopyFiles(string id)
    {
        var folder = Path.Combine(copies, id);
        return Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.json").Where(file => DayPattern().IsMatch(Path.GetFileNameWithoutExtension(file))).OrderDescending(StringComparer.Ordinal)
            : [];
    }

    private static string Day(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Day(string at) =>
        DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? Day(time) : null;

    // ---- Pictures and files, R-7 ----

    internal string SaveAsset(byte[] content, string extension)
    {
        var asset = $"{Convert.ToHexStringLower(SHA256.HashData(content))}.{extension}";
        if (!AssetPattern().IsMatch(asset)) throw new Refused("bad_asset");
        var path = Path.Combine(assets, asset);
        // Used again, so the sweep leaves it alone until the board that uses it is saved.
        if (File.Exists(path)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        else Write(path, content);
        return asset;
    }

    internal FileStream OpenAsset(string asset)
    {
        var path = Path.Combine(assets, asset);
        if (!AssetPattern().IsMatch(asset) || !File.Exists(path)) throw new Refused("missing");
        return File.OpenRead(path);
    }

    // ---- The copy a person can read, R-11 ----

    internal void SaveText(BoardEntry entry, string markdown)
    {
        try
        {
            var tail = Tail(entry.Id);
            // A file name holds 255 bytes, and the tail and the ".part" of the write go with it.
            var length = tail.Length + 5;
            var name = string.Concat(UnsafeInFileName().Replace(entry.Name, " ").Trim(' ', '.').EnumerateRunes().TakeWhile(rune => (length += rune.Utf8SequenceLength) <= 255));
            var file = Path.Combine(texts, (name.Length == 0 ? "board" : name) + tail);
            Write(file, Encoding.UTF8.GetBytes(markdown));
            foreach (var old in Directory.GetFiles(texts, "*" + tail).Where(other => other != file)) Drop(old);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(error.Message); }
    }

    private void DropText(string id)
    {
        foreach (var file in Directory.GetFiles(texts, "*" + Tail(id))) Drop(file);
    }

    // ---- What is no longer needed ----

    /// <summary>The files first: a board whose file is still there would come back with the next start.</summary>
    internal void Forget(string id)
    {
        _ = Index;
        File.Delete(Path.Combine(boards, id + ".json"));
        if (Directory.Exists(Path.Combine(copies, id))) Directory.Delete(Path.Combine(copies, id), recursive: true);
        DropText(id);
        Change(next => next.Boards.RemoveAll(entry => entry.Id == id));
    }

    /// <summary>R-5, R-7. Once a day: boards deleted long ago, and pictures and files that nothing uses.</summary>
    internal void Sweep(DateTimeOffset now)
    {
        if (Index.SweptOn == Day(now)) return;
        var expired = Index.Boards.Where(entry => entry.DeletedAt != null).OrderByDescending(entry => entry.DeletedAt, StringComparer.Ordinal)
            .Where((entry, place) => place >= KeptDeleted ||
                !DateTimeOffset.TryParse(entry.DeletedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ||
                now - at > TimeSpan.FromDays(DeletedDays)).Select(entry => entry.Id).ToList();
        foreach (var id in expired) Forget(id);
        SweepAssets(now);
        Change(next => next.SweptOn = Day(now));
    }

    private void SweepAssets(DateTimeOffset now)
    {
        var old = Directory.GetFiles(assets).Where(file => now - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(UnusedAssetDays)).ToList();
        if (old.Count == 0) return;
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(boards, "*.json").Concat(Directory.EnumerateFiles(copies, "*.json", SearchOption.AllDirectories)))
        {
            try
            {
                foreach (Match found in AssetInText().Matches(Encoding.UTF8.GetString(ReadFile(file).Content))) used.Add(found.Value);
            }
            // What a broken board uses is not known, so nothing is thrown away.
            catch (Refused) { return; }
        }
        foreach (var file in old.Where(file => !used.Contains(Path.GetFileName(file)))) Drop(file);
    }

    private static string Tail(string id) => $"-{(id.StartsWith("b-", StringComparison.Ordinal) ? id[2..] : id)}.md";

    /// <summary>Three lists of things that each have a name of their own.</summary>
    internal static bool Whole(JsonElement board)
    {
        if (board.ValueKind != JsonValueKind.Object) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return new[] { "frames", "cards", "edges" }.All(list => board.TryGetProperty(list, out var all) && all.ValueKind == JsonValueKind.Array &&
            all.EnumerateArray().All(one => one.ValueKind == JsonValueKind.Object && one.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                ValidId(id.GetString()) && ids.Add(id.GetString()!)));
    }

    // ---- Files ----

    // R-1. Whoever reads the file finds the content from before or the one from after, never half of it.
    private static void Write(string path, ReadOnlySpan<byte> content)
    {
        var part = path + ".part";
        try
        {
            using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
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
