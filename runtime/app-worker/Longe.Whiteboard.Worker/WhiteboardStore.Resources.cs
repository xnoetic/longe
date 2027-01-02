using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Whiteboard.Worker;

/// <summary>Whiteboard R-10. What the Agent reads: a board is a container, each section and non-interactive card is an item.
/// It never writes. A board that cannot be read fails the request instead of looking empty (R-2).</summary>
internal sealed partial class WhiteboardStore
{
    private const string ResourceRead = "longe.resource.read@1";
    private const int AnswerBytes = 48 * 1024, MaxHits = 20, MaxQueryRunes = 256, ListedTitleRunes = 60, ExcerptRunes = 160, SnippetRunes = 40;
    private static string SensitivityOf(BoardEntry entry) => BoardFiles.NormalizeSensitivity(entry.Sensitivity);

    private sealed record Item(string Id, string Title, string Body, string Digest, string ContentDigest);

    private sealed record Readable(string Id, int Revision, string Name, List<Item> Items, string Digest);

    private Readable? read;

    private JsonElement ReadResource(string operation, JsonElement input)
    {
        if (operation == "listContainers") return Out(new { containers = Live(files.Index).Select(Container) });
        var entry = Live(files.Index).FirstOrDefault(entry => entry.Id == Text(input, "containerId"));
        return operation switch
        {
            "listItems" => entry == null ? Out(new { container = (object?)null, items = Array.Empty<object>() }) : ListItems(entry),
            "readContainer" => entry == null ? Out(new { container = (object?)null, items = Array.Empty<object>(), digest = "" }) : ReadContainer(entry),
            "readItem" => ReadItem(entry, input),
            "search" => Search(entry, input),
            _ => throw new InvalidOperationException(operation)
        };
    }

    private Readable Read(BoardEntry entry)
    {
        if (read is { } known && known.Id == entry.Id && known.Revision == entry.Revision && known.Name == entry.Name) return known;
        var items = BoardText.Items(Content(entry), forAgent: true).Select(item =>
            new Item(item.Id, item.Title, item.Body, Digest(item.Id, item.Title, item.Body), Digest(item.Title, item.Body))).ToList();
        return read = new(entry.Id, entry.Revision, entry.Name, items, Digest([entry.Id, entry.Name, .. items.Select(item => item.Digest)]));
    }

    private JsonElement ListItems(BoardEntry entry)
    {
        var room = AnswerBytes;
        var items = Read(entry).Items.Select(item => (object)new { item.Id, title = Clip(item.Title, ListedTitleRunes), entry.UpdatedAt, item.Digest })
            .TakeWhile(row => (room -= Size(row)) >= 0).ToList();
        return Out(new { container = Container(entry), items, sensitivity = SensitivityOf(entry) });
    }

    /// <summary>Whole items as long as they fit, then the beginning of one more. The container says how many there are.</summary>
    private JsonElement ReadContainer(BoardEntry entry)
    {
        var board = Read(entry);
        var room = AnswerBytes;
        var items = new List<object>();
        foreach (var item in board.Items)
        {
            var row = Row(item.Body, null);
            if (Size(row) > room)
            {
                var some = room - Size(Row("", true));
                if (some < 512) break;
                items.Add(Row(Slice(item.Body, 0, null, some).Text, true));
                break;
            }
            room -= Size(row);
            items.Add(row);

            object Row(string body, bool? truncated) => new { item.Id, item.Title, body, excerpt = Clip(item.Body, ExcerptRunes), entry.UpdatedAt, item.Digest, truncated };
        }
        return Out(new { container = Container(entry), items, digest = board.Digest, sensitivity = SensitivityOf(entry) });
    }

    private JsonElement ReadItem(BoardEntry? entry, JsonElement input)
    {
        int start = Position(input, "start") ?? 0;
        var end = Position(input, "end");
        if (end < start) throw new InvalidOperationException("bad_range");
        if (entry == null || Read(entry).Items.FirstOrDefault(item => item.Id == Text(input, "itemId")) is not { } item)
            return Out(new { container = (object?)null, item = (object?)null, digest = "" });
        var part = Slice(item.Body, start, end, AnswerBytes);
        return Out(new
        {
            container = Container(entry),
            item = new
            {
                item.Id, item.Title, body = part.Text, excerpt = Clip(item.Body, ExcerptRunes), entry.UpdatedAt, item.Digest, item.ContentDigest,
                truncated = start > 0 || part.End < part.Total ? (bool?)true : null
            },
            item.Digest,
            range = new { start, end = part.End },
            totalLength = part.Total,
            nextStart = part.End < part.Total ? (int?)part.End : null,
            sensitivity = SensitivityOf(entry)
        });
    }

    /// <summary>Positions are counted in Unicode code points. The cursor names the item and the place to go on from, so a change
    /// elsewhere on the board does not move it.</summary>
    private JsonElement Search(BoardEntry? entry, JsonElement input)
    {
        var query = Text(input, "query").Trim();
        if (query.Length == 0 || query.EnumerateRunes().Count() > MaxQueryRunes || query.Any(char.IsControl)) throw new InvalidOperationException("bad_query");
        if (entry == null) return Out(new { container = (object?)null, hits = Array.Empty<object>() });

        var hits = new List<object>();
        var room = AnswerBytes;
        var items = Read(entry).Items;
        int from = 0, place = 0;
        if (Text(input, "cursor") is { Length: > 0 } cursor)
        {
            var end = cursor.LastIndexOf(':');
            from = end < 0 ? -1 : items.FindIndex(item => item.Id == cursor[..end]);
            if (from < 0 || !int.TryParse(cursor[(end + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out place)) throw new InvalidOperationException("bad_cursor");
        }
        for (var at = from; at < items.Count; at++, place = 0)
        {
            var (item, body) = (items[at], items[at].Body);
            for (var found = IndexOf(body, query, Units(body, place)); found >= 0; found = IndexOf(body, query, found + query.Length))
            {
                var start = Runes(body.AsSpan(0, found));
                var hit = new { itemId = item.Id, itemTitle = item.Title, start, end = start + Runes(body.AsSpan(found, query.Length)), snippet = Snippet(body, found, query.Length), item.Digest };
                if (hits.Count == MaxHits || Size(hit) > room)
                    return Out(new { container = Container(entry), hits, nextCursor = $"{item.Id}:{start}", sensitivity = SensitivityOf(entry) });
                room -= Size(hit);
                hits.Add(hit);
            }
        }
        return Out(new { container = Container(entry), hits, sensitivity = SensitivityOf(entry) });
    }

    private static object Container(BoardEntry entry) => new { entry.Id, entry.Name, itemCount = entry.Items - entry.Surfaces, entry.UpdatedAt, sensitivity = SensitivityOf(entry) };

    // ---- Text in code points: a cut never goes through the middle of a character ----

    private static int IndexOf(string body, string query, int from) => from > body.Length ? -1 : body.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);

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

    private static string Clip(string text, int runes) => Units(text, runes) is var end && end < text.Length ? text[..end] + "…" : text;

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
            // JSON escapes these with a backslash.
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
        return Number(input, name) is { } number and >= 0 ? number : throw new InvalidOperationException("bad_range");
    }

    private static int Size(object row) => JsonSerializer.SerializeToUtf8Bytes(row, Wire).Length + 1;

    private static string Digest(params string[] parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))));
}
