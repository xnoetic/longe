using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

// M15 #332, Shiye R-9, D-8, D-116. Host-orchestrated explicit cross-identity migration from legacy pure-page Shiye
// (draft.json, 24,000-char limit) into bundled worker-backed Shiye (private directory). Never grants any app cross-app
// read access, never treats corrupted legacy text as empty, never mutates the legacy app or carries over grants/wirings.

public sealed record LegacyShiyeBookSummary(string Id, string Name, int NoteCount);

public sealed record LegacyShiyeSourceView(
    string Key,
    string Identity,
    string Name,
    string Publisher,
    string State,
    long Revision,
    bool Readable,
    bool Corrupted,
    string? Error,
    int BookCount,
    int NoteCount,
    LegacyShiyeBookSummary[] Books);

public sealed record ShiyeMigrationTargetView(
    string Key,
    string Identity,
    string Name,
    string Publisher,
    bool Ready);

public sealed record ShiyeMigrationStatusView(
    bool Available,
    ShiyeMigrationTargetView? Target,
    LegacyShiyeSourceView[] Sources);

public sealed record ShiyeMigrateRequest(string SourceKey, string TargetKey);

public sealed record ShiyeMigrateResult(
    bool Ok,
    bool Corrupted,
    string? Error,
    string SourceKey,
    string TargetKey,
    int BooksImported,
    int BooksSkipped,
    int BooksCollided,
    int NotesImported,
    int NotesSkipped,
    int NotesCollided);

internal sealed record LegacyShiyeBook(string Id, string Name, string CreatedAt, string UpdatedAt, LegacyShiyeNote[] Notes);
internal sealed record LegacyShiyeNote(string Id, string Title, string Body, string CreatedAt, string UpdatedAt);
internal sealed record LegacyShiyeParseResult(bool Ok, LegacyShiyeBook[] Books, string? Error);

internal sealed record MigrateBookPayload(
    string BookId,
    string Name,
    string CreatedAt,
    string UpdatedAt,
    string BookDigest,
    string[] NoteIds,
    string[] NoteDigests);

internal sealed record MigrateNotePayload(
    string BookId,
    string SourceBookId,
    string NoteId,
    string Title,
    string CreatedAt,
    string UpdatedAt,
    string Chunk,
    int Offset,
    int Total,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UploadId,
    bool Commit);

/// <summary>R-9 (#332). Strict parser for legacy Shiye <c>draft.json</c>. Rejects ANY corrupted syntax, wrong schema,
/// missing required field, unknown property, duplicate key, or invalid identifier so damaged text is NEVER treated as empty.</summary>
public static class LegacyShiyeParser
{
    private static readonly JsonDocumentOptions StrictOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16
    };

    private static bool ValidId(string? id) =>
        id is { Length: > 0 and <= 80 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static LegacyShiyeParseResult Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new(false, [], "旧拾页文本为空白或格式不完整，已拦下迁移，未生成空笔记本。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, StrictOptions);
        }
        catch (JsonException)
        {
            return new(false, [], "旧拾页文本 JSON 语法损坏，无法解析。已拦下迁移，未生成空笔记本；请先原样导出旧文本。");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(false, [], "旧拾页根节点不是 JSON 对象，已拦下迁移。");

            var rootKeys = new HashSet<string>(StringComparer.Ordinal);
            var hasSchema = false;
            var hasBooks = false;
            JsonElement booksEl = default;
            foreach (var prop in root.EnumerateObject())
            {
                if (!rootKeys.Add(prop.Name))
                    return new(false, [], $"旧拾页根节点存在重复字段「{prop.Name}」，已拦下迁移。");
                switch (prop.Name)
                {
                    case "schema":
                        if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var ver) || ver != 1)
                            return new(false, [], "旧拾页数据版本号不是 schema: 1，已拦下迁移。");
                        hasSchema = true;
                        break;
                    case "books":
                        if (prop.Value.ValueKind != JsonValueKind.Array)
                            return new(false, [], "旧拾页 books 字段不是数组，已拦下迁移。");
                        booksEl = prop.Value;
                        hasBooks = true;
                        break;
                    default:
                        return new(false, [], $"旧拾页根节点包含未知字段「{prop.Name}」，已拦下迁移。");
                }
            }
            if (!hasSchema || !hasBooks)
                return new(false, [], "旧拾页缺少必需字段 schema 或 books，已拦下迁移。");

            var books = new List<LegacyShiyeBook>();
            var seenBookIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var bookEl in booksEl.EnumerateArray())
            {
                if (bookEl.ValueKind != JsonValueKind.Object)
                    return new(false, [], "旧拾页笔记本条目不是 JSON 对象，已拦下迁移。");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                string? id = null, name = null, createdAt = "", updatedAt = "";
                var hasNotes = false;
                JsonElement notesEl = default;
                foreach (var prop in bookEl.EnumerateObject())
                {
                    if (!keys.Add(prop.Name))
                        return new(false, [], $"旧拾页笔记本存在重复字段「{prop.Name}」，已拦下迁移。");
                    switch (prop.Name)
                    {
                        case "id":
                            if (prop.Value.ValueKind != JsonValueKind.String)
                                return new(false, [], "旧拾页笔记本 id 类型错误，已拦下迁移。");
                            id = prop.Value.GetString();
                            break;
                        case "name":
                            if (prop.Value.ValueKind != JsonValueKind.String)
                                return new(false, [], "旧拾页笔记本 name 类型错误，已拦下迁移。");
                            name = prop.Value.GetString();
                            break;
                        case "createdAt":
                            if (prop.Value.ValueKind != JsonValueKind.String)
                                return new(false, [], "旧拾页笔记本 createdAt 类型错误，已拦下迁移。");
                            createdAt = prop.Value.GetString() ?? "";
                            break;
                        case "updatedAt":
                            if (prop.Value.ValueKind != JsonValueKind.String)
                                return new(false, [], "旧拾页笔记本 updatedAt 类型错误，已拦下迁移。");
                            updatedAt = prop.Value.GetString() ?? "";
                            break;
                        case "notes":
                            if (prop.Value.ValueKind != JsonValueKind.Array)
                                return new(false, [], "旧拾页笔记本 notes 字段不是数组，已拦下迁移。");
                            notesEl = prop.Value;
                            hasNotes = true;
                            break;
                        default:
                            return new(false, [], $"旧拾页笔记本包含未知字段「{prop.Name}」，已拦下迁移。");
                    }
                }
                if (!ValidId(id) || name == null || !hasNotes)
                    return new(false, [], "旧拾页笔记本缺少合法 id、name 或 notes 字段，已拦下迁移。");
                if (!seenBookIds.Add(id!))
                    return new(false, [], $"旧拾页存在重复的笔记本编号「{id}」，已拦下迁移。");

                var notes = new List<LegacyShiyeNote>();
                var seenNoteIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var noteEl in notesEl.EnumerateArray())
                {
                    if (noteEl.ValueKind != JsonValueKind.Object)
                        return new(false, [], "旧拾页笔记条目不是 JSON 对象，已拦下迁移。");
                    var nKeys = new HashSet<string>(StringComparer.Ordinal);
                    string? nId = null, nTitle = null, nBody = null, nCreated = "", nUpdated = "";
                    foreach (var prop in noteEl.EnumerateObject())
                    {
                        if (!nKeys.Add(prop.Name))
                            return new(false, [], $"旧拾页笔记存在重复字段「{prop.Name}」，已拦下迁移。");
                        switch (prop.Name)
                        {
                            case "id":
                                if (prop.Value.ValueKind != JsonValueKind.String)
                                    return new(false, [], "旧拾页笔记 id 类型错误，已拦下迁移。");
                                nId = prop.Value.GetString();
                                break;
                            case "title":
                                if (prop.Value.ValueKind != JsonValueKind.String)
                                    return new(false, [], "旧拾页笔记 title 类型错误，已拦下迁移。");
                                nTitle = prop.Value.GetString();
                                break;
                            case "body":
                                if (prop.Value.ValueKind != JsonValueKind.String)
                                    return new(false, [], "旧拾页笔记 body 类型错误，已拦下迁移。");
                                nBody = prop.Value.GetString();
                                break;
                            case "createdAt":
                                if (prop.Value.ValueKind != JsonValueKind.String)
                                    return new(false, [], "旧拾页笔记 createdAt 类型错误，已拦下迁移。");
                                nCreated = prop.Value.GetString() ?? "";
                                break;
                            case "updatedAt":
                                if (prop.Value.ValueKind != JsonValueKind.String)
                                    return new(false, [], "旧拾页笔记 updatedAt 类型错误，已拦下迁移。");
                                nUpdated = prop.Value.GetString() ?? "";
                                break;
                            default:
                                return new(false, [], $"旧拾页笔记包含未知字段「{prop.Name}」，已拦下迁移。");
                        }
                    }
                    if (!ValidId(nId) || nTitle == null || nBody == null)
                        return new(false, [], "旧拾页笔记缺少合法 id、title 或 body 字段，已拦下迁移。");
                    if (!seenNoteIds.Add(nId!))
                        return new(false, [], $"旧拾页同一笔记本中存在重复笔记编号「{nId}」，已拦下迁移。");
                    notes.Add(new LegacyShiyeNote(nId!, nTitle, nBody, nCreated, nUpdated));
                }
                books.Add(new LegacyShiyeBook(id!, name, createdAt, updatedAt, [.. notes]));
            }
            return new(true, [.. books], null);
        }
    }
}

public sealed partial class ApplicationCenter
{
    public const string ShiyePackageId = "ai.longe.biji";
    public const string LegacyShiyePackageId = "ai.longe.shiye";
    private const int MigrateChunkBudget = 36 * 1024;

    private static bool IsLegacyShiyeIdentity(string id) =>
        id.StartsWith(LegacyShiyePackageId + "@", StringComparison.Ordinal) ||
        id.StartsWith(ShiyePackageId + "@", StringComparison.Ordinal);

    private string? BundledShiyeIdentity()
    {
        if (extensions == null) return null;
        foreach (var item in extensions.Included)
        {
            var pkg = Admitted(item);
            if (pkg?.Application?.PackageId == ShiyePackageId)
                return pkg.Owner;
        }
        return null;
    }

    /// <summary>R-9 (#332). Trusted Host-only inspection of legacy-identity Shiye installations that hold saved
    /// <c>draft.json</c> content eligible for explicit user-confirmed migration to bundled Shiye.</summary>
    public ShiyeMigrationStatusView ShiyeMigrationStatus()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var bundledId = BundledShiyeIdentity();
        ShiyeMigrationTargetView? target = null;
        if (bundledId != null)
        {
            var targetKey = Key(bundledId);
            if (slots.TryGetValue(targetKey, out var targetSlot))
            {
                var st = targetSlot.Service.Describe(out var meta);
                var lease = CurrentLease(targetKey, targetSlot, st);
                var ready = lease?.Worker != null && Answers(targetSlot.Worker.Current(lease.Info.Generation), false);
                target = new ShiyeMigrationTargetView(targetKey, bundledId, meta?.Name ?? targetSlot.Label.Name,
                    st.Publisher ?? "", ready);
            }
        }

        var sources = new List<LegacyShiyeSourceView>();
        foreach (var pair in slots.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var slot = pair.Value;
            var id = slot.Label.Identity;
            if (!IsLegacyShiyeIdentity(id)) continue;
            if (bundledId != null && id == bundledId) continue;
            if (extensions?.Retired(id) == true) continue;
            if (Included(id) != null) continue;
            try
            {
                var st = slot.Service.Describe(out var meta);
                var draft = slot.Service.Export();
                if (draft.Revision == 0 && draft.Text.Length == 0) continue;
                var parsed = LegacyShiyeParser.Parse(draft.Text);
                if (parsed.Ok)
                {
                    var bookSummaries = parsed.Books.Select(b => new LegacyShiyeBookSummary(b.Id, b.Name, b.Notes.Length)).ToArray();
                    sources.Add(new LegacyShiyeSourceView(
                        pair.Key, id, meta?.Name ?? slot.Label.Name, st.Publisher ?? "", st.State, draft.Revision,
                        Readable: true, Corrupted: false, Error: null,
                        BookCount: parsed.Books.Length,
                        NoteCount: parsed.Books.Sum(b => b.Notes.Length),
                        Books: bookSummaries));
                }
                else
                {
                    sources.Add(new LegacyShiyeSourceView(
                        pair.Key, id, meta?.Name ?? slot.Label.Name, st.Publisher ?? "", st.State, draft.Revision,
                        Readable: false, Corrupted: true, Error: parsed.Error,
                        BookCount: 0, NoteCount: 0, Books: []));
                }
            }
            catch (Exception ex) when (BadFile(ex) || ex is HostError)
            {
                sources.Add(new LegacyShiyeSourceView(
                    pair.Key, id, slot.Label.Name, "", "repair", 0,
                    Readable: false, Corrupted: true,
                    Error: "无法读取旧拾页保存文件，已拦下迁移。",
                    BookCount: 0, NoteCount: 0, Books: []));
            }
        }
        return new ShiyeMigrationStatusView(sources.Count > 0, target, [.. sources]);
    }

    /// <summary>R-9 (#332). Trusted Host-mediated cross-identity migration from one legacy pure-page Shiye slot
    /// to bundled worker-backed Shiye. Strictly validates legacy text first, never writes empty books on corruption,
    /// streams each book and note within 64 KiB, preserves legacy app untouched, and never carries over grants/wirings.</summary>
    public async Task<ShiyeMigrateResult> MigrateLegacyShiyeAsync(ShiyeMigrateRequest request, CancellationToken token = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (request == null || !IsKey(request.SourceKey) || !IsKey(request.TargetKey) || request.SourceKey == request.TargetKey)
            throw new HostError("BAD_INPUT", 400);
        storage?.Require(StorageWork.Change);

        var bundledId = BundledShiyeIdentity() ?? throw new HostError("NO_APP", 404);
        if (Key(bundledId) != request.TargetKey) throw new HostError("DENIED", 403);

        var sourceSlot = Resolve(request.SourceKey);
        if (!IsLegacyShiyeIdentity(sourceSlot.Label.Identity) ||
            sourceSlot.Label.Identity == bundledId || Included(sourceSlot.Label.Identity) != null)
            throw new HostError("DENIED", 403);

        var targetSlot = Resolve(request.TargetKey);
        var targetState = targetSlot.Service.State();
        var targetLease = CurrentLease(request.TargetKey, targetSlot, targetState)
            ?? throw new HostError("PROVIDER_STOPPED", 409);
        if (targetLease.Worker == null || !Answers(targetSlot.Worker.Current(targetLease.Info.Generation), false))
            throw new HostError("PROVIDER_STOPPED", 409);

        // Read legacy draft strictly read-only; never touch legacy app files, wiring or grants.
        var draft = sourceSlot.Service.Export();
        if (draft.Revision == 0 && draft.Text.Length == 0)
            throw new HostError("NO_DATA", 404);

        var parsed = LegacyShiyeParser.Parse(draft.Text);
        if (!parsed.Ok)
        {
            return new ShiyeMigrateResult(
                Ok: false, Corrupted: true, Error: parsed.Error,
                SourceKey: request.SourceKey, TargetKey: request.TargetKey,
                BooksImported: 0, BooksSkipped: 0, BooksCollided: 0,
                NotesImported: 0, NotesSkipped: 0, NotesCollided: 0);
        }

        int booksImported = 0, booksSkipped = 0, booksCollided = 0;
        int notesImported = 0, notesSkipped = 0, notesCollided = 0;

        foreach (var book in parsed.Books)
        {
            token.ThrowIfCancellationRequested();
            var sampleNotes = book.Notes.Take(128).ToArray();
            var noteIds = sampleNotes.Select(n => n.Id).ToArray();
            var noteDigests = sampleNotes.Select(n => ContentDigest(n.Title, n.Body)).ToArray();
            var bookDigest = Sha256Hex(string.Join("|", book.Id, book.Name, string.Join(",", noteDigests)));

            var bookInput = JsonSerializer.SerializeToElement(
                new MigrateBookPayload(book.Id, book.Name, book.CreatedAt, book.UpdatedAt, bookDigest, noteIds, noteDigests),
                CoreJsonContext.Strict.MigrateBookPayload);
            var bookReply = await CallHostWorkerAsync(request.TargetKey, targetLease.Info.Generation, "migrateBook", bookInput, token)
                .ConfigureAwait(false);
            if (bookReply.TryGetProperty("refused", out var refBook) && refBook.ValueKind == JsonValueKind.String)
                throw new HostError("PROVIDER_FAILED", 502);

            var targetBookId = bookReply.GetProperty("targetBookId").GetString() ?? book.Id;
            var created = bookReply.TryGetProperty("created", out var cr) && cr.ValueKind == JsonValueKind.True;
            var collided = bookReply.TryGetProperty("collided", out var co) && co.ValueKind == JsonValueKind.True;
            if (created)
            {
                booksImported++;
                if (collided) booksCollided++;
            }
            else
            {
                booksSkipped++;
            }

            foreach (var note in book.Notes)
            {
                token.ThrowIfCancellationRequested();
                var status = await SendMigratedNoteAsync(request.TargetKey, targetLease.Info.Generation,
                    targetBookId, book.Id, note, token).ConfigureAwait(false);
                switch (status)
                {
                    case "imported": notesImported++; break;
                    case "skipped": notesSkipped++; break;
                    case "collided": notesImported++; notesCollided++; break;
                }
            }
        }

        return new ShiyeMigrateResult(
            Ok: true, Corrupted: false, Error: null,
            SourceKey: request.SourceKey, TargetKey: request.TargetKey,
            BooksImported: booksImported, BooksSkipped: booksSkipped, BooksCollided: booksCollided,
            NotesImported: notesImported, NotesSkipped: notesSkipped, NotesCollided: notesCollided);
    }

    private async Task<string> SendMigratedNoteAsync(string targetKey, long targetGeneration,
        string targetBookId, string sourceBookId, LegacyShiyeNote note, CancellationToken token)
    {
        var body = note.Body;
        var offset = 0;
        string? uploadId = null;
        while (true)
        {
            var (chunk, next) = SliceMigrationChunk(body, offset);
            var isLast = next == null;
            var payload = JsonSerializer.SerializeToElement(
                new MigrateNotePayload(targetBookId, sourceBookId, note.Id, note.Title, note.CreatedAt, note.UpdatedAt,
                    chunk, offset, body.Length, uploadId, isLast),
                CoreJsonContext.Strict.MigrateNotePayload);
            var reply = await CallHostWorkerAsync(targetKey, targetGeneration, "migrateNote", payload, token)
                .ConfigureAwait(false);
            if (reply.TryGetProperty("refused", out var refNote) && refNote.ValueKind == JsonValueKind.String)
                throw new HostError("PROVIDER_FAILED", 502);
            if (isLast)
                return reply.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String
                    ? st.GetString()!
                    : "imported";
            uploadId = reply.GetProperty("uploadId").GetString();
            offset = next!.Value;
        }
    }

    private async Task<JsonElement> CallHostWorkerAsync(string key, long expectedGeneration, string operation,
        JsonElement input, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        InterfaceOperation structure;
        lock (crossApp)
        {
            if (IsUnavailable) throw new HostError("READ_ONLY");
            if (Worker(key, expectedGeneration) is not { } target ||
                !Answers(target.Worker.Current(expectedGeneration), false))
                throw new HostError("PROVIDER_STOPPED", 409);
            structure = target.Lease.Worker?.Operations.FirstOrDefault(o => o.Name == operation)
                ?? throw new HostError("INTERFACE_NOT_DECLARED", 400);
            if (!Shaped(input, structure.Input) || !Written(input))
                throw new HostError("BAD_INPUT", 400);
            if (structure.Effect == "write") storage?.Require(StorageWork.Change);
            target.Worker.Call(null, operation, input.Clone(), WiringLimit, (end, output) =>
            {
                if (end == WorkerEnd.Answered && output is { } value && Shaped(value, structure.Output))
                    tcs.TrySetResult(value.Clone());
                else if (end == WorkerEnd.Refused)
                    tcs.TrySetException(new HostError("PROVIDER_STOPPED", 409));
                else
                    tcs.TrySetException(new HostError("PROVIDER_FAILED", 502));
            });
        }
        try { return await tcs.Task.WaitAsync(WiringLimit, token).ConfigureAwait(false); }
        catch (TimeoutException) { throw new HostError("PROVIDER_FAILED", 504); }
    }

    private static (string Chunk, int? Next) SliceMigrationChunk(string text, int from)
    {
        from = Math.Min(Math.Max(from, 0), text.Length);
        if (from < text.Length && char.IsLowSurrogate(text[from])) from++;
        var at = from;
        var room = MigrateChunkBudget;
        for (; at < text.Length; at++)
        {
            room -= text[at] switch
            {
                '"' or '\\' or '\n' or '\r' or '\t' or '\b' or '\f' => 2,
                < ' ' => 6,
                < (char)0x80 => 1,
                < (char)0x800 => 2,
                _ => 3
            };
            if (room < 0) break;
        }
        if (at < text.Length && char.IsLowSurrogate(text[at])) at--;
        if (at == from && from < text.Length)
            at = char.IsHighSurrogate(text[from]) && from + 1 < text.Length ? from + 2 : from + 1;
        return (text[from..at], at < text.Length ? at : null);
    }

    private static string ContentDigest(string title, string body) =>
        Sha256Hex(title + "\0" + body);

    private static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
