using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.AppWorker;

namespace Longe.Shiye.Worker;

/// <summary>
/// M15-5 (#332), Shiye R-1, R-2, R-6, R-9, R-10. Private-directory multi-book note store for Shiye Notes.
/// Stores one JSON file per notebook under <c>books/&lt;bookId&gt;.json</c>, an <c>index.json</c> index,
/// and a human-readable UTF-8 text copy <c>notes.txt</c> for R-43 export. Every write uses temp-file + fsync
/// + atomic rename. Every page/interface round-trip stays strictly within 64 KiB UTF-8 JSON.
/// </summary>
internal sealed partial class ShiyeStore
{
    internal const string ResourceReadInterface = "longe.resource.read@1";
    internal const string NoteCaptureInterface = "longe.note.capture@1";
    private const int CaptureMaxBytes = 64 * 1024;
    private const int MaxDedupeKeyLength = 256;
    private const int MaxSourceKeyLength = 320;
    private const int MaxSourcePointers = 64;
    private const int MaxCaptureEntries = 32;
    private const string UncategorizedBookName = "未归类";
    internal const string ResourceWriteInterface = "longe.resource.write@1";
    internal const int MaxResourceWriteBytes = 64 * 1024;
    private const int MaxAppliedReceipts = 256;
    private const int RowRoom = 40 * 1024;
    private const int TextRoom = 44 * 1024;
    private const int ResourceRoom = 48 * 1024;
    private const int MaxSearchHits = 20;
    private const int MaxSearchQueryCodePoints = 256;
    private const int MaxSearchCursorLength = 128;
    private const int MaxUploads = 32;
    private const int MaxNoteChars = 8 * 1024 * 1024;
    private const int MaxBookName = 48;
    private const int MaxNoteTitle = 120;
    private const int MaxManuscriptTitle = 64;
    private const int MaxManuscriptAuthor = 64;
    private const int MaxManuscriptSummary = 1000;
    private const int MaxParagraphWireBytes = 44 * 1024;
    private static readonly TimeSpan UploadTtl = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions DiskJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions StrictReadJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow
    };

    private sealed class Refusal(string code, string? detail = null) : Exception(code)
    {
        internal string Code => Message;
        internal string? Detail => detail;
    }

    private sealed class IndexDoc
    {
        public int Schema { get; set; } = 2;
        public long Revision { get; set; }
        public bool MigrationDismissed { get; set; }
        public List<BookMeta> Books { get; set; } = [];
        public List<ManuscriptMeta>? Manuscripts { get; set; }
        public Dictionary<string, CaptureIndexEntry>? Captures { get; set; }
        public List<string>? AppliedReceipts { get; set; }
    }

    private sealed class CaptureIndexEntry
    {
        public string BookId { get; set; } = "";
        public string NoteId { get; set; } = "";
    }

    private sealed class BookMeta
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? SourceKey { get; set; }
        public bool IsUncategorized { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public int NoteCount { get; set; }
        public int HighlightCount { get; set; }
        public string Sensitivity { get; set; } = "public";
        public string Digest { get; set; } = "";
    }

    private sealed class BookDoc
    {
        public int Schema { get; set; } = 2;
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? SourceKey { get; set; }
        public bool IsUncategorized { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string Sensitivity { get; set; } = "public";
        public List<NoteDoc> Notes { get; set; } = [];
    }

    private sealed class CaptureEntryDoc
    {
        public string Role { get; set; } = "";
        public string Text { get; set; } = "";
    }

    private sealed class CaptureMetaDoc
    {
        public string CallerIdentity { get; set; } = "";
        public string DedupeKey { get; set; } = "";
        // M15 #337 (T-23, R-19): "highlight" vs "qa". Null on pre-#337 notes is inferred from entries/fields.
        public string? Kind { get; set; }
        public string[]? SourcePointers { get; set; }
        public string? SessionPointer { get; set; }
        public CaptureEntryDoc[]? Entries { get; set; }
        public string? Color { get; set; }
        public string? ContentVersion { get; set; }
        public bool Deleted { get; set; }
        public bool UserEdited { get; set; }
        // M15 #337 (T-24, R-19): Personal commentary written in Shiye, stored separately from captured content
        // so external thought updates and deletion marks NEVER alter or erase it.
        public string? UserNote { get; set; }
        public string? UserNoteUpdatedAt { get; set; }
        // M15 #337 (T-23, R-19): Volume & code-point coordinates extracted from primary sourcePointer for sorting.
        public string? VolumeId { get; set; }
        public int? SpanStart { get; set; }
        public int? SpanEnd { get; set; }
    }

    private sealed class NoteDoc
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public CaptureMetaDoc? Capture { get; set; }

        /// <summary>R-17: set when an accepted model proposal wrote this note, and never cleared. <c>model</c> for a
        /// note the model created, <c>model_edited</c> once both have written in it. Absent on notes written before
        /// this was recorded.</summary>
        public string? Provenance { get; set; }

        /// <summary>D-145, Shiye R-25: cached local Suban typography result for this note (null until typeset).</summary>
        public NoteSubanDoc? Suban { get; set; }
    }

    private sealed class PendingUpload(string bookId, string? noteId, int total, DateTimeOffset created)
    {
        internal string BookId { get; } = bookId;
        internal string? NoteId { get; } = noteId;
        internal int Total { get; } = total;
        internal DateTimeOffset Created { get; } = created;
        internal StringBuilder Buffer { get; } = new(Math.Min(total, 65536));
    }

    private readonly string home;
    private readonly string indexPath;
    private readonly string booksDir;
    private readonly string manuscriptsDir;
    private readonly string typesetStagingDir;
    private readonly string readablePath;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, PendingUpload> uploads = new(StringComparer.Ordinal);

    internal ShiyeStore(string home)
    {
        this.home = home;
        indexPath = Path.Combine(home, "index.json");
        booksDir = Path.Combine(home, "books");
        manuscriptsDir = Path.Combine(home, "manuscripts");
        typesetStagingDir = Path.Combine(home, "typeset-staging");
        readablePath = Path.Combine(home, "notes.txt");
        CleanupTempFiles(home);
        CleanupTempFiles(booksDir);
        CleanupTempFiles(manuscriptsDir);
        CleanupTypesetStaging(typesetStagingDir);
    }

    internal async Task<JsonElement> AnswerAsync(WorkerRequest request, CancellationToken stop)
    {
        var input = request.Input;
        if (request.Interface != null)
        {
            if (request.Interface == ResourceReadInterface)
                return await HandleResourceInterfaceAsync(request.Operation, input, stop).ConfigureAwait(false);
            if (request.Interface == NoteCaptureInterface)
            {
                if (request.Operation != "capture")
                    throw new InvalidOperationException(request.Operation);
                return await CaptureAsync(request.CallerIdentity, request.CallerTrustedProxy, input, stop).ConfigureAwait(false);
            }
            if (request.Interface == ResourceWriteInterface)
                return await HandleResourceWriteInterfaceAsync(request.Operation, input, stop).ConfigureAwait(false);
            throw new InvalidOperationException(request.Interface);
        }

        try
        {
            return request.Operation switch
            {
                "state" => await StateAsync(OptionalInt(input, "from", 0), stop).ConfigureAwait(false),
                "book" => await BookAsync(RequiredText(input, "bookId"), OptionalInt(input, "from", 0), stop).ConfigureAwait(false),
                "note" => await NoteAsync(RequiredText(input, "bookId"), RequiredText(input, "noteId"), OptionalInt(input, "from", 0), OptionalText(input, "part"), stop).ConfigureAwait(false),
                "createBook" => await CreateBookAsync(RequiredText(input, "name"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "renameBook" => OptionalText(input, "sensitivity") is { } bookSens && OptionalText(input, "name") == null
                    ? await SetBookSensitivityAsync(RequiredText(input, "bookId"), bookSens, RequiredLong(input, "revision"), stop).ConfigureAwait(false)
                    : await RenameBookAsync(RequiredText(input, "bookId"), RequiredText(input, "name"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "rebindSource" => await RebindSourceAsync(RequiredText(input, "bookId"), OptionalText(input, "sourceKey"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "deleteBook" => await DeleteBookAsync(RequiredText(input, "bookId"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "saveNote" => await SaveNoteAsync(input, stop).ConfigureAwait(false),
                "saveHighlightNote" => await SaveHighlightNoteAsync(
                    RequiredText(input, "bookId"),
                    RequiredText(input, "noteId"),
                    OptionalText(input, "userNote") ?? "",
                    RequiredLong(input, "revision"),
                    stop).ConfigureAwait(false),
                "deleteNote" => await DeleteNoteAsync(RequiredText(input, "bookId"), RequiredText(input, "noteId"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "dismissMigration" => await DismissMigrationAsync(OptionalBool(input, "dismissed", true), stop).ConfigureAwait(false),
                "migrateBook" => await MigrateBookAsync(input, stop).ConfigureAwait(false),
                "migrateNote" => await MigrateNoteAsync(input, stop).ConfigureAwait(false),
                "manuscripts" => await ManuscriptsAsync(OptionalInt(input, "from", 0), stop).ConfigureAwait(false),
                "manuscript" => await ManuscriptAsync(RequiredText(input, "manuscriptId"), OptionalInt(input, "from", 0), stop).ConfigureAwait(false),
                "volume" => await VolumeAsync(RequiredText(input, "manuscriptId"), RequiredText(input, "volumeId"), OptionalInt(input, "from", 0), stop).ConfigureAwait(false),
                "createManuscript" => await CreateManuscriptAsync(input, stop).ConfigureAwait(false),
                "copyBookToManuscript" => await CopyBookToManuscriptAsync(input, stop).ConfigureAwait(false),
                "updateManuscript" => OptionalText(input, "sensitivity") is { } msSens &&
                    OptionalText(input, "title") == null && OptionalText(input, "author") == null &&
                    OptionalText(input, "summary") == null && OptionalText(input, "coverColor") == null
                    ? await SetManuscriptSensitivityAsync(RequiredText(input, "manuscriptId"), msSens, RequiredLong(input, "revision"), stop).ConfigureAwait(false)
                    : await UpdateManuscriptAsync(input, stop).ConfigureAwait(false),
                "deleteManuscript" => await DeleteManuscriptAsync(RequiredText(input, "manuscriptId"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "createVolume" => await CreateVolumeAsync(RequiredText(input, "manuscriptId"), OptionalText(input, "title"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "saveVolume" => await SaveVolumeAsync(input, stop).ConfigureAwait(false),
                "reorderVolume" => await ReorderVolumeAsync(RequiredText(input, "manuscriptId"), RequiredText(input, "volumeId"), OptionalInt(input, "toIndex", -1), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "deleteVolume" => await DeleteVolumeAsync(RequiredText(input, "manuscriptId"), RequiredText(input, "volumeId"), RequiredLong(input, "revision"), stop).ConfigureAwait(false),
                "stageManuscriptTypeset" => await StageManuscriptTypesetAsync(RequiredText(input, "manuscriptId"), stop).ConfigureAwait(false),
                "saveTypesetResult" => await SaveTypesetResultAsync(input, stop).ConfigureAwait(false),
                "typesetResult" => await TypesetResultAsync(RequiredText(input, "manuscriptId"), OptionalText(input, "volumeId"), OptionalInt(input, "from", 0), stop).ConfigureAwait(false),
                "stageManuscriptPublish" => await StageManuscriptPublishAsync(RequiredText(input, "manuscriptId"), stop).ConfigureAwait(false),
                "manuscriptPublishDigest" => await ManuscriptPublishDigestAsync(RequiredText(input, "manuscriptId"), stop).ConfigureAwait(false),
                "savePublishReceipt" => await SavePublishReceiptAsync(input, stop).ConfigureAwait(false),
                "saveNoteSuban" => await SaveNoteSubanAsync(input, stop).ConfigureAwait(false),
                "noteSuban" => await NoteSubanAsync(RequiredText(input, "bookId"), RequiredText(input, "noteId"), OptionalText(input, "script"), OptionalInt(input, "from", 0), stop).ConfigureAwait(false),
                _ => throw new InvalidOperationException(request.Operation)
            };
        }
        catch (Refusal refusal)
        {
            return Wire(new { refused = refusal.Code, detail = refusal.Detail });
        }
    }

    // ---- longe.resource.read@1 (Host-trusted read-only resource wiring, R-2, R-3, R-6, R-7, M15 #336) ----

    private async Task<JsonElement> HandleResourceInterfaceAsync(string operation, JsonElement input, CancellationToken stop)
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

    /// <summary>D-130 / Shiye R-4: default public; missing or empty reads as public, unknown non-empty fails closed to secret.</summary>
    internal static string NormalizeSensitivity(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "public", StringComparison.OrdinalIgnoreCase)
            ? "public"
            : "secret";

    private JsonElement ListContainers(IndexDoc index)
    {
        var containers = new List<object>();
        var room = ResourceRoom;
        foreach (var b in index.Books)
        {
            var row = new { id = b.Id, name = b.Name, itemCount = b.NoteCount, updatedAt = b.UpdatedAt, sensitivity = NormalizeSensitivity(b.Sensitivity) };
            var size = Utf8WireBytes(row) + 1;
            if (room - size < 0 && containers.Count > 0) break;
            room -= size;
            containers.Add(row);
        }
        if (index.Manuscripts != null)
        {
            foreach (var m in index.Manuscripts)
            {
                var row = new { id = m.Id, name = m.Title, itemCount = m.VolumeCount, updatedAt = m.UpdatedAt, sensitivity = NormalizeSensitivity(m.Sensitivity) };
                var size = Utf8WireBytes(row) + 1;
                if (room - size < 0 && containers.Count > 0) break;
                room -= size;
                containers.Add(row);
            }
        }
        return Wire(new { containers });
    }

    private JsonElement ListItems(IndexDoc index, string? containerId)
    {
        if (!ValidId(containerId))
            return Wire(new { container = (object?)null, items = Array.Empty<object>() });
        if (LoadBookOrNull(index, containerId!) is not { } book)
            return ListManuscriptItems(index, containerId!);
        var container = new { id = book.Id, name = book.Name, itemCount = book.Notes.Count, updatedAt = book.UpdatedAt };
        var items = new List<object>();
        var room = ResourceRoom - Utf8WireBytes(container);
        foreach (var n in book.Notes)
        {
            var row = new { id = n.Id, title = n.Title, updatedAt = n.UpdatedAt, digest = NoteDigest(book.Id, n) };
            var size = Utf8WireBytes(row) + 1;
            if (room - size < 0 && items.Count > 0) break;
            room -= size;
            items.Add(row);
        }
        return Wire(new { container, items, sensitivity = NormalizeSensitivity(book.Sensitivity) });
    }

    private JsonElement ReadContainer(IndexDoc index, string? containerId)
    {
        if (!ValidId(containerId))
            return Wire(new { container = (object?)null, items = Array.Empty<object>(), digest = "" });
        if (LoadBookOrNull(index, containerId!) is not { } book)
            return ReadManuscriptContainer(index, containerId!);
        var container = new { id = book.Id, name = book.Name, itemCount = book.Notes.Count, updatedAt = book.UpdatedAt };
        var digest = BookDigest(book);
        var items = new List<object>();
        var room = ResourceRoom - Utf8WireBytes(container) - 256;
        foreach (var n in book.Notes)
        {
            var noteDigest = NoteDigest(book.Id, n);
            var excerpt = ClipExcerpt(n.Body);
            var fullEntry = new
            {
                id = n.Id,
                title = n.Title,
                body = n.Body,
                excerpt,
                updatedAt = n.UpdatedAt,
                digest = noteDigest,
                truncated = (bool?)null
            };
            var fullSize = Utf8WireBytes(fullEntry) + 1;
            if (fullSize <= room)
            {
                room -= fullSize;
                items.Add(fullEntry);
                continue;
            }
            // Fit a truncated copy with an explicit truncation notice while keeping total JSON < 64 KiB.
            var overhead = Utf8WireBytes(new
            {
                id = n.Id,
                title = n.Title,
                body = "",
                excerpt = ClipRunes(excerpt, 200),
                updatedAt = n.UpdatedAt,
                digest = noteDigest,
                truncated = true
            }) + 256;
            var availableForBody = Math.Max(0, room - overhead);
            var truncatedBody = availableForBody > 128
                ? TruncateBodyForWire(n.Body, availableForBody)
                : TruncationNotice(n.Body.Length);
            var clippedEntry = new
            {
                id = n.Id,
                title = n.Title,
                body = truncatedBody,
                excerpt = ClipRunes(excerpt, 200),
                updatedAt = n.UpdatedAt,
                digest = noteDigest,
                truncated = (bool?)true
            };
            var clippedSize = Utf8WireBytes(clippedEntry) + 1;
            if (clippedSize > room && items.Count > 0) break;
            room -= clippedSize;
            items.Add(clippedEntry);
        }
        return Wire(new { container, items, digest, sensitivity = NormalizeSensitivity(book.Sensitivity) });
    }

    private JsonElement ReadItem(IndexDoc index, JsonElement input)
    {
        var containerId = OptionalText(input, "containerId");
        var itemId = OptionalText(input, "itemId");
        var start = ParseOptionalNonNegInt(input, "start");
        var end = ParseOptionalNonNegInt(input, "end");
        var startCp = start ?? 0;
        if (end is { } endVal && endVal < startCp)
            throw new InvalidOperationException("bad_range");

        if (!ValidId(containerId) || !ValidId(itemId))
            return Wire(new { container = (object?)null, item = (object?)null, digest = "" });
        if (LoadBookOrNull(index, containerId!) is not { } book)
            return ReadManuscriptItem(index, containerId!, itemId!, startCp, end);
        var note = book.Notes.FirstOrDefault(n => n.Id == itemId);
        if (note == null)
            return Wire(new { container = (object?)null, item = (object?)null, digest = "" });

        var container = new { id = book.Id, name = book.Name, itemCount = book.Notes.Count, updatedAt = book.UpdatedAt };
        var digest = NoteDigest(book.Id, note);
        var contentDigest = ContentDigest(note.Title, note.Body);
        var excerpt = ClipExcerpt(note.Body);
        var overhead = Utf8WireBytes(new
        {
            container,
            item = new
            {
                id = note.Id,
                title = note.Title,
                body = "",
                excerpt,
                updatedAt = note.UpdatedAt,
                digest,
                contentDigest,
                truncated = true
            },
            digest,
            range = new { start = 0, end = 0 },
            totalLength = 0,
            nextStart = 0,
            sensitivity = NormalizeSensitivity(book.Sensitivity)
        }) + 512;
        var bodyBudget = Math.Max(512, ResourceRoom - overhead);

        var (slice, actualStart, actualEnd, totalLength, nextStart) =
            SliceByCodePoints(note.Body, startCp, end, bodyBudget);
        var truncated = actualStart > 0 || nextStart is not null;

        return Wire(new
        {
            container,
            item = new
            {
                id = note.Id,
                title = note.Title,
                body = slice,
                excerpt,
                updatedAt = note.UpdatedAt,
                digest,
                contentDigest,
                truncated = truncated ? (bool?)true : null
            },
            digest,
            range = new { start = actualStart, end = actualEnd },
            totalLength,
            nextStart,
            sensitivity = NormalizeSensitivity(book.Sensitivity)
        });
    }

    private JsonElement SearchResource(IndexDoc index, JsonElement input)
    {
        var containerId = OptionalText(input, "containerId");
        var rawQuery = OptionalText(input, "query");
        var query = rawQuery?.Trim() ?? "";
        if (query.Length == 0 || CountCodePoints(query) > MaxSearchQueryCodePoints || HasControlChars(query))
            throw new InvalidOperationException("bad_query");

        var rawCursor = OptionalText(input, "cursor");
        int startNoteIdx = 0;
        int startCp = 0;
        if (!string.IsNullOrEmpty(rawCursor))
        {
            if (rawCursor.Length > MaxSearchCursorLength || !TryParseSearchCursor(rawCursor, out startNoteIdx, out startCp))
                throw new InvalidOperationException("bad_cursor");
        }

        if (!ValidId(containerId))
            return Wire(new { container = (object?)null, hits = Array.Empty<object>(), nextCursor = (string?)null });
        if (LoadBookOrNull(index, containerId!) is not { } book)
            return SearchManuscriptResource(index, containerId!, query, startNoteIdx, startCp);

        var container = new { id = book.Id, name = book.Name, itemCount = book.Notes.Count, updatedAt = book.UpdatedAt };
        var hits = new List<object>();
        string? nextCursor = null;
        var room = ResourceRoom - Utf8WireBytes(container) - 512;
        var queryCpLen = CountCodePoints(query);

        for (var noteIdx = startNoteIdx; noteIdx < book.Notes.Count; noteIdx++)
        {
            var note = book.Notes[noteIdx];
            var body = note.Body;
            if (string.IsNullOrEmpty(body)) continue;

            var minCp = noteIdx == startNoteIdx ? startCp : 0;
            // Fast pre-check before walking code points when starting from 0.
            if (minCp == 0 && body.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;

            var cursorUtf16 = 0;
            var cursorCp = 0;
            if (!AdvanceToCodePoint(body, minCp, ref cursorUtf16, ref cursorCp)) continue;

            var noteDigest = NoteDigest(book.Id, note);
            var searchUtf16 = cursorUtf16;
            while (searchUtf16 < body.Length)
            {
                var foundUtf16 = body.IndexOf(query, searchUtf16, StringComparison.OrdinalIgnoreCase);
                if (foundUtf16 < 0) break;

                // Ensure found position is aligned on a valid code point boundary (never mid-surrogate).
                if (foundUtf16 > 0 && char.IsLowSurrogate(body[foundUtf16]) && char.IsHighSurrogate(body[foundUtf16 - 1]))
                {
                    searchUtf16 = foundUtf16 + 1;
                    continue;
                }

                AdvanceUtf16To(body, foundUtf16, ref cursorUtf16, ref cursorCp);
                var hitStartCp = cursorCp;
                var foundEndUtf16 = Math.Min(body.Length, foundUtf16 + query.Length);
                if (foundEndUtf16 < body.Length && char.IsLowSurrogate(body[foundEndUtf16]) && char.IsHighSurrogate(body[foundEndUtf16 - 1]))
                    foundEndUtf16++;
                AdvanceUtf16To(body, foundEndUtf16, ref cursorUtf16, ref cursorCp);
                var hitEndCp = Math.Max(hitStartCp + queryCpLen, cursorCp);

                var snippet = ExtractSentenceSnippet(body, foundUtf16, foundEndUtf16);
                var row = new
                {
                    itemId = note.Id,
                    itemTitle = note.Title,
                    start = hitStartCp,
                    end = hitEndCp,
                    snippet,
                    digest = noteDigest
                };
                var rowSize = Utf8WireBytes(row) + 1;
                if (hits.Count >= MaxSearchHits || (room - rowSize < 0 && hits.Count > 0))
                {
                    nextCursor = $"{noteIdx}:{hitStartCp}";
                    return Wire(new { container, hits, nextCursor, sensitivity = NormalizeSensitivity(book.Sensitivity) });
                }

                room -= rowSize;
                hits.Add(row);
                searchUtf16 = foundEndUtf16;
            }
        }

        return Wire(new { container, hits, nextCursor, sensitivity = NormalizeSensitivity(book.Sensitivity) });
    }

    // ---- longe.note.capture@1 (M15 #333, Shiye R-11, R-12) ----

    private async Task<JsonElement> CaptureAsync(string? callerIdentity, bool callerTrustedProxy, JsonElement input, CancellationToken stop)
    {
        if (!ValidAppIdentity(callerIdentity))
            return Wire(new { status = "refused", refused = "denied", detail = "缺少有效的调用方应用身份。" });
        if (input.ValueKind != JsonValueKind.Object)
            return Wire(new { status = "refused", refused = "bad_input", detail = "输入必须为对象。" });
        // Longe passes the input on with \uXXXX for Chinese, so count the bytes the caller sent, not the escaped ones.
        if (Utf8WireBytes(input) > CaptureMaxBytes)
            return Wire(new { status = "refused", refused = "too_large", detail = "单条内容超过 64 KiB 上限，已拒绝收进，未做截断。" });

        var dedupeKey = OptionalText(input, "dedupeKey")?.Trim();
        if (string.IsNullOrEmpty(dedupeKey) || dedupeKey.Length > MaxDedupeKeyLength || HasControlChars(dedupeKey))
            return Wire(new { status = "refused", refused = "bad_input", detail = "去重键（dedupeKey）缺失或格式无效。" });

        string? sourceKey = null;
        string? containerId = null;
        if (input.TryGetProperty("sourceKey", out var skEl) && skEl.ValueKind != JsonValueKind.Null)
        {
            if (skEl.ValueKind != JsonValueKind.String)
                return Wire(new { status = "refused", refused = "bad_input", detail = "来源书目键（sourceKey）类型无效。" });
            var rawSk = skEl.GetString()?.Trim() ?? "";
            if (rawSk.Length > 0)
            {
                if (!TryParseSourceKey(rawSk, out var providerId, out var cid))
                    return Wire(new { status = "refused", refused = "bad_source_key", detail = "来源书目键格式应为 <提供方应用身份>/<容器编号>。" });
                // R-11: Only Host-verified bundled workbench proxy may write another provider's sourceKey.
                // Every other caller may only write under its own verified <callerIdentity>/... prefix.
                if (!string.Equals(providerId, callerIdentity, StringComparison.Ordinal) && !callerTrustedProxy)
                    return Wire(new { status = "refused", refused = "forbidden_source_key", detail = "无权冒充其他应用写入其来源书目键。" });
                sourceKey = rawSk;
                containerId = cid;
            }
        }

        string? bookTitle = null;
        if (input.TryGetProperty("bookTitle", out var btEl) && btEl.ValueKind != JsonValueKind.Null)
        {
            if (btEl.ValueKind != JsonValueKind.String)
                return Wire(new { status = "refused", refused = "bad_input", detail = "书名（bookTitle）类型无效。" });
            var bt = btEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(bt)) bookTitle = bt;
        }

        var sourcePointers = new List<string>();
        var pointerLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.TryGetProperty("sourcePointers", out var spEl) && spEl.ValueKind != JsonValueKind.Null)
        {
            if (spEl.ValueKind != JsonValueKind.Array)
                return Wire(new { status = "refused", refused = "bad_input", detail = "出处指针（sourcePointers）必须为数组。" });
            foreach (var item in spEl.EnumerateArray())
            {
                if (sourcePointers.Count >= MaxSourcePointers) break;
                string? ptr = null;
                string? label = null;
                if (item.ValueKind == JsonValueKind.String)
                {
                    ptr = item.GetString()?.Trim();
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    ptr = (OptionalText(item, "pointer") ?? OptionalText(item, "uri"))?.Trim();
                    label = OptionalText(item, "label")?.Trim();
                }
                else
                {
                    return Wire(new { status = "refused", refused = "bad_input", detail = "出处指针条目格式无效。" });
                }
                if (string.IsNullOrEmpty(ptr) || ptr.Length > 512 || HasControlChars(ptr))
                    return Wire(new { status = "refused", refused = "bad_input", detail = "出处指针内容无效。" });
                if (!sourcePointers.Contains(ptr, StringComparer.Ordinal))
                    sourcePointers.Add(ptr);
                if (!string.IsNullOrEmpty(label) && !HasControlChars(label))
                    pointerLabels[ptr] = label;
            }
        }

        var deleted = false;
        if (input.TryGetProperty("deleted", out var delEl) && delEl.ValueKind != JsonValueKind.Null)
        {
            if (delEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Wire(new { status = "refused", refused = "bad_input", detail = "已删标记（deleted）类型无效。" });
            deleted = delEl.GetBoolean();
        }

        if (!input.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
            return Wire(new { status = "refused", refused = "bad_input", detail = "缺少条目列表（entries）。" });

        var entries = new List<CaptureEntryDoc>();
        foreach (var entryEl in entriesEl.EnumerateArray())
        {
            if (entryEl.ValueKind != JsonValueKind.Object)
                return Wire(new { status = "refused", refused = "bad_input", detail = "条目格式无效。" });
            var role = OptionalText(entryEl, "role")?.Trim();
            if (role is not ("question" or "answer" or "quote" or "thought"))
                return Wire(new { status = "refused", refused = "bad_input", detail = "条目角色仅支持 question、answer、quote、thought。" });
            if (!entryEl.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                return Wire(new { status = "refused", refused = "bad_input", detail = "条目正文必须为字符串。" });
            var text = textEl.GetString() ?? "";
            entries.Add(new CaptureEntryDoc { Role = role, Text = text });
            if (entries.Count > MaxCaptureEntries)
                return Wire(new { status = "refused", refused = "bad_input", detail = "条目数量超出上限。" });
        }
        if (!deleted && (entries.Count == 0 || entries.All(e => string.IsNullOrWhiteSpace(e.Text))))
            return Wire(new { status = "refused", refused = "bad_input", detail = "条目列表不能为空。" });

        var isHighlight = !entries.Any(e => e.Role is "question" or "answer");
        var captureKind = isHighlight ? "highlight" : "qa";
        var (parsedVolumeId, parsedSpanStart, parsedSpanEnd) = ParseHighlightLocation(sourcePointers);

        string? sessionPointer = null;
        if (input.TryGetProperty("sessionPointer", out var sessEl) && sessEl.ValueKind != JsonValueKind.Null)
        {
            if (sessEl.ValueKind != JsonValueKind.String)
                return Wire(new { status = "refused", refused = "bad_input", detail = "来源会话指针（sessionPointer）类型无效。" });
            var sp = sessEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(sp))
            {
                if (sp.Length > 512 || HasControlChars(sp))
                    return Wire(new { status = "refused", refused = "bad_input", detail = "来源会话指针格式无效。" });
                sessionPointer = sp;
            }
        }

        string? color = null;
        if (input.TryGetProperty("color", out var colorEl) && colorEl.ValueKind != JsonValueKind.Null)
        {
            if (colorEl.ValueKind != JsonValueKind.String)
                return Wire(new { status = "refused", refused = "bad_input", detail = "颜色（color）类型无效。" });
            var c = colorEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(c))
            {
                if (c.Length > 64 || HasControlChars(c))
                    return Wire(new { status = "refused", refused = "bad_input", detail = "颜色（color）格式无效。" });
                color = c;
            }
        }

        string? contentVersion = null;
        if (input.TryGetProperty("contentVersion", out var cvEl) && cvEl.ValueKind != JsonValueKind.Null)
        {
            if (cvEl.ValueKind == JsonValueKind.String)
                contentVersion = cvEl.GetString()?.Trim();
            else if (cvEl.ValueKind == JsonValueKind.Number)
                contentVersion = cvEl.GetRawText();
            else
                return Wire(new { status = "refused", refused = "bad_input", detail = "内容版本（contentVersion）类型无效。" });
            if (contentVersion is { Length: > 64 } || (contentVersion != null && HasControlChars(contentVersion)))
                return Wire(new { status = "refused", refused = "bad_input", detail = "内容版本（contentVersion）格式无效。" });
            if (string.IsNullOrEmpty(contentVersion)) contentVersion = null;
        }

        var title = DeriveCaptureTitle(entries);
        var body = FormatCapturedBody(entries, sourcePointers, pointerLabels, sessionPointer, deleted, null);
        if (Encoding.UTF8.GetByteCount(body) > CaptureMaxBytes ||
            Encoding.UTF8.GetByteCount(title) + Encoding.UTF8.GetByteCount(body) > CaptureMaxBytes)
        {
            return Wire(new { status = "refused", refused = "too_large", detail = "单条内容超过 64 KiB 上限，已拒绝收进，未做截断。" });
        }

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var mapKey = CaptureMapKey(callerIdentity!, dedupeKey);

            // Dedupe strictly by (callerIdentity, dedupeKey): never touch another caller's note.
            if ((FindCapturedNote(index, mapKey, callerIdentity!, dedupeKey) ??
                RecoverCapturedNote(index, mapKey, callerIdentity!, dedupeKey, sourceKey)) is { } found)
            {
                var (existingBook, existingNote) = found;
                var pointer = $"longe://note/{existingBook.Id}/{existingNote.Id}";
                var existingMeta = existingNote.Capture!;
                var existingIsHighlight = IsHighlightCapture(existingMeta);

                if (existingIsHighlight)
                {
                    // R-19 (#337): Highlights store personal UserNote separately from captured entries/color/version/deleted.
                    // A body edited directly (saveNote, an approved proposal) is never replaced; only the deletion mark is added.
                    if (existingMeta.UserEdited)
                    {
                        if (deleted && !existingMeta.Deleted)
                        {
                            existingMeta.Deleted = true;
                            existingNote.UpdatedAt = NowIso();
                            WriteBookAtomic(existingBook);
                            ReplaceMeta(index, existingBook);
                            index.Revision++;
                            WriteIndexAtomic(index);
                            WriteReadableAtomic(index);
                        }
                        return Wire(new { status = "existing", pointer });
                    }

                    // When deleted==true arrives with empty entries/pointers/metadata, keep previously captured quote/thought/metadata
                    // and only attach the deletion mark (M15-10, R-19).
                    var effEntries = (deleted && (entries.Count == 0 || entries.All(e => string.IsNullOrWhiteSpace(e.Text))) && existingMeta.Entries is { Length: > 0 })
                        ? existingMeta.Entries.ToList()
                        : entries;
                    // An update that could not read the passage again says nothing about it: keep the passage we have.
                    if (!effEntries.Any(e => e.Role == "quote") && existingMeta.Entries?.Where(e => e.Role == "quote").ToArray() is { Length: > 0 } keptQuotes)
                        effEntries = [.. keptQuotes, .. effEntries];
                    var effPointers = sourcePointers.Count > 0
                        ? sourcePointers
                        : (existingMeta.SourcePointers?.ToList() ?? []);
                    var effColor = color ?? existingMeta.Color;
                    var effVersion = contentVersion ?? existingMeta.ContentVersion;
                    var (effVol, effStart, effEnd) = ParseHighlightLocation(effPointers);
                    effVol ??= existingMeta.VolumeId;
                    effStart ??= existingMeta.SpanStart;
                    effEnd ??= existingMeta.SpanEnd;

                    var effTitle = DeriveCaptureTitle(effEntries);
                    var effBody = FormatCapturedBody(effEntries, effPointers, pointerLabels, sessionPointer ?? existingMeta.SessionPointer, deleted, existingMeta.UserNote);
                    // The incoming part was measured above, and personal words have their own limit. They must
                    // not keep a later update or a deletion mark out.
                    var pointersChanged = !StringSequenceEqual(existingMeta.SourcePointers, effPointers);
                    var entriesChanged = !EntriesEqual(existingMeta.Entries, effEntries);
                    var changed = existingNote.Title != effTitle ||
                        existingNote.Body != effBody ||
                        existingMeta.Deleted != deleted ||
                        existingMeta.Color != effColor ||
                        existingMeta.ContentVersion != effVersion ||
                        existingMeta.VolumeId != effVol ||
                        existingMeta.SpanStart != effStart ||
                        existingMeta.SpanEnd != effEnd ||
                        pointersChanged ||
                        entriesChanged;
                    if (!changed)
                        return Wire(new { status = "existing", pointer });

                    // Update ONLY captured fields; NEVER modify or clear existingMeta.UserNote or UserNoteUpdatedAt!
                    var tsHlUpdate = NowIso();
                    existingNote.Title = effTitle;
                    existingNote.Body = effBody;
                    existingNote.UpdatedAt = tsHlUpdate;
                    existingMeta.Kind = "highlight";
                    existingMeta.SourcePointers = effPointers.Count > 0 ? [.. effPointers] : null;
                    existingMeta.SessionPointer = sessionPointer ?? existingMeta.SessionPointer;
                    existingMeta.Entries = [.. effEntries];
                    existingMeta.Color = effColor;
                    existingMeta.ContentVersion = effVersion;
                    existingMeta.Deleted = deleted;
                    existingMeta.VolumeId = effVol;
                    existingMeta.SpanStart = effStart;
                    existingMeta.SpanEnd = effEnd;
                    existingBook.UpdatedAt = tsHlUpdate;
                    WriteBookAtomic(existingBook);
                    ReplaceMeta(index, existingBook);
                    index.Revision++;
                    WriteIndexAtomic(index);
                    WriteReadableAtomic(index);
                    return Wire(new { status = "updated", pointer });
                }

                // R-12 (#333): Q&A captured notes never overwrite once manually edited by the user.
                if (existingMeta.UserEdited)
                {
                    if (deleted && !existingMeta.Deleted)
                    {
                        existingMeta.Deleted = true;
                        existingNote.UpdatedAt = NowIso();
                        WriteBookAtomic(existingBook);
                        ReplaceMeta(index, existingBook);
                        index.Revision++;
                        WriteIndexAtomic(index);
                        WriteReadableAtomic(index);
                    }
                    return Wire(new { status = "existing", pointer });
                }

                // A deletion may arrive without entries. It only marks the note: its words and its kind stay.
                if (deleted && entries.All(e => string.IsNullOrWhiteSpace(e.Text)))
                {
                    if (existingMeta.Deleted) return Wire(new { status = "existing", pointer });
                    var tsMark = NowIso();
                    existingMeta.Deleted = true;
                    existingNote.Body = "[原划线已删]" + Environment.NewLine + Environment.NewLine + existingNote.Body;
                    existingNote.UpdatedAt = tsMark;
                    existingBook.UpdatedAt = tsMark;
                    WriteBookAtomic(existingBook);
                    ReplaceMeta(index, existingBook);
                    index.Revision++;
                    WriteIndexAtomic(index);
                    WriteReadableAtomic(index);
                    return Wire(new { status = "updated", pointer });
                }

                var qaChanged = existingNote.Title != title ||
                    existingNote.Body != body ||
                    existingMeta.Deleted != deleted ||
                    existingMeta.Color != color ||
                    existingMeta.ContentVersion != contentVersion;
                if (!qaChanged)
                    return Wire(new { status = "existing", pointer });

                // Update ONLY this caller's own previously captured note (never delete even when deleted==true).
                var tsUpdate = NowIso();
                existingNote.Title = title;
                existingNote.Body = body;
                existingNote.UpdatedAt = tsUpdate;
                existingMeta.Kind = captureKind;
                existingMeta.SourcePointers = sourcePointers.Count > 0 ? [.. sourcePointers] : null;
                existingMeta.SessionPointer = sessionPointer;
                existingMeta.Entries = [.. entries];
                existingMeta.Color = color;
                existingMeta.ContentVersion = contentVersion;
                existingMeta.Deleted = deleted;
                existingBook.UpdatedAt = tsUpdate;
                WriteBookAtomic(existingBook);
                ReplaceMeta(index, existingBook);
                index.Revision++;
                WriteIndexAtomic(index);
                WriteReadableAtomic(index);
                return Wire(new { status = "updated", pointer });
            }

            // Nothing was ever taken in under this key (or the user deleted it here): a deletion must not create a note.
            if (deleted)
                return Wire(new { status = "refused", refused = "not_found", detail = "拾页里没有这条，无需标注删除。" });
            if (entries.Count == 0 || entries.All(e => string.IsNullOrWhiteSpace(e.Text)))
                return Wire(new { status = "refused", refused = "bad_input", detail = "首次收进的条目列表不能为空。" });

            // Route by sourceKey (auto-create book if missing) or fall into 「未归类」.
            var ts = NowIso();
            BookDoc targetBook;
            if (sourceKey != null)
            {
                var existingMeta = index.Books.FirstOrDefault(b => string.Equals(b.SourceKey, sourceKey, StringComparison.Ordinal));
                if (existingMeta != null)
                {
                    targetBook = LoadBookRequired(index, existingMeta.Id);
                }
                else
                {
                    targetBook = new BookDoc
                    {
                        Schema = 2,
                        Id = MakeId("bk_"),
                        Name = NormalizeBookName(string.IsNullOrWhiteSpace(bookTitle) ? containerId : bookTitle),
                        SourceKey = sourceKey,
                        IsUncategorized = false,
                        CreatedAt = ts,
                        UpdatedAt = ts,
                        Notes = []
                    };
                }
            }
            else
            {
                var uncatMeta = index.Books.FirstOrDefault(b => b.IsUncategorized)
                    ?? index.Books.FirstOrDefault(b => b.SourceKey == null && b.Name == UncategorizedBookName);
                if (uncatMeta != null)
                {
                    targetBook = LoadBookRequired(index, uncatMeta.Id);
                }
                else
                {
                    targetBook = new BookDoc
                    {
                        Schema = 2,
                        Id = MakeId("bk_"),
                        Name = UncategorizedBookName,
                        SourceKey = null,
                        IsUncategorized = true,
                        CreatedAt = ts,
                        UpdatedAt = ts,
                        Notes = []
                    };
                }
            }

            var note = new NoteDoc
            {
                Id = MakeId("nt_"),
                Title = title,
                Body = body,
                CreatedAt = ts,
                UpdatedAt = ts,
                Capture = new CaptureMetaDoc
                {
                    CallerIdentity = callerIdentity!,
                    DedupeKey = dedupeKey,
                    Kind = captureKind,
                    SourcePointers = sourcePointers.Count > 0 ? [.. sourcePointers] : null,
                    SessionPointer = sessionPointer,
                    Entries = [.. entries],
                    Color = color,
                    ContentVersion = contentVersion,
                    Deleted = deleted,
                    UserEdited = false,
                    UserNote = null,
                    UserNoteUpdatedAt = null,
                    VolumeId = isHighlight ? parsedVolumeId : null,
                    SpanStart = isHighlight ? parsedSpanStart : null,
                    SpanEnd = isHighlight ? parsedSpanEnd : null
                }
            };
            targetBook.Notes.Add(note);
            targetBook.UpdatedAt = ts;
            WriteBookAtomic(targetBook);
            ReplaceMeta(index, targetBook);
            index.Captures ??= new Dictionary<string, CaptureIndexEntry>(StringComparer.Ordinal);
            index.Captures[mapKey] = new CaptureIndexEntry { BookId = targetBook.Id, NoteId = note.Id };
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            // Boundary redline: never reveal whether the notebook previously existed or any existing Shiye content.
            return Wire(new { status = "created", pointer = $"longe://note/{targetBook.Id}/{note.Id}" });
        }
        finally { gate.Release(); }
    }

    // ---- longe.resource.write@1 (M15 #338, Shiye R-14 / R-15: propose never writes; apply checks digest & writes atomically) ----

    private async Task<JsonElement> HandleResourceWriteInterfaceAsync(string operation, JsonElement input, CancellationToken stop)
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

    private (BookDoc Book, NoteDoc Note)? FindCapturedNote(IndexDoc index, string mapKey, string callerIdentity, string dedupeKey)
    {
        if (index.Captures != null && index.Captures.TryGetValue(mapKey, out var entry))
        {
            var book = LoadBookOrNull(index, entry.BookId);
            var note = book?.Notes.FirstOrDefault(n => n.Id == entry.NoteId);
            if (book != null && note?.Capture != null &&
                string.Equals(note.Capture.CallerIdentity, callerIdentity, StringComparison.Ordinal) &&
                string.Equals(note.Capture.DedupeKey, dedupeKey, StringComparison.Ordinal))
            {
                return (book, note);
            }
            index.Captures.Remove(mapKey);
        }
        return null;
    }

    // The book is written before the index. A stop between the two leaves the note in its book without an entry, and
    // the caller, who got no answer, sends it again: take that note up instead of adding a second one.
    private (BookDoc Book, NoteDoc Note)? RecoverCapturedNote(IndexDoc index, string mapKey, string callerIdentity,
        string dedupeKey, string? sourceKey)
    {
        var meta = sourceKey != null
            ? index.Books.FirstOrDefault(b => string.Equals(b.SourceKey, sourceKey, StringComparison.Ordinal))
            : index.Books.FirstOrDefault(b => b.IsUncategorized)
                ?? index.Books.FirstOrDefault(b => b.SourceKey == null && b.Name == UncategorizedBookName);
        if (meta == null) return null;
        var book = LoadBookRequired(index, meta.Id);
        var note = book.Notes.FirstOrDefault(n => n.Capture != null &&
            string.Equals(n.Capture.CallerIdentity, callerIdentity, StringComparison.Ordinal) &&
            string.Equals(n.Capture.DedupeKey, dedupeKey, StringComparison.Ordinal));
        if (note == null) return null;
        ReplaceMeta(index, book);
        index.Captures ??= new Dictionary<string, CaptureIndexEntry>(StringComparer.Ordinal);
        index.Captures[mapKey] = new CaptureIndexEntry { BookId = book.Id, NoteId = note.Id };
        index.Revision++;
        WriteIndexAtomic(index);
        return (book, note);
    }

    private static void PruneCaptureIndexForBook(IndexDoc index, string bookId)
    {
        if (index.Captures == null) return;
        foreach (var key in index.Captures.Where(kv => kv.Value.BookId == bookId).Select(kv => kv.Key).ToArray())
            index.Captures.Remove(key);
    }

    private static void PruneCaptureIndexForNote(IndexDoc index, string bookId, string noteId)
    {
        if (index.Captures == null) return;
        foreach (var key in index.Captures.Where(kv => kv.Value.BookId == bookId && kv.Value.NoteId == noteId).Select(kv => kv.Key).ToArray())
            index.Captures.Remove(key);
    }

    private static string CaptureMapKey(string callerIdentity, string dedupeKey) =>
        Sha256Hex(callerIdentity + "\0" + dedupeKey);

    private static string DeriveCaptureTitle(List<CaptureEntryDoc> entries)
    {
        var primary = entries.FirstOrDefault(e => e.Role == "question" && !string.IsNullOrWhiteSpace(e.Text))
            ?? entries.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Text));
        if (primary == null) return "摘录笔记";
        var firstLine = primary.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return NormalizeNoteTitle(firstLine.Length > 0 ? ClipChars(firstLine, 60) : "摘录笔记");
    }

    private static bool IsHighlightCapture(CaptureMetaDoc? meta)
    {
        if (meta == null) return false;
        if (string.Equals(meta.Kind, "highlight", StringComparison.Ordinal)) return true;
        if (string.Equals(meta.Kind, "qa", StringComparison.Ordinal)) return false;
        var entries = meta.Entries;
        if (entries is { Length: > 0 } && entries.Any(e => e.Role is "question" or "answer")) return false;
        return meta.Color != null || meta.ContentVersion != null || meta.Deleted ||
            (entries is { Length: > 0 } && entries.Any(e => e.Role is "quote" or "thought"));
    }

    private static (string? VolumeId, int? SpanStart, int? SpanEnd) ParseHighlightLocation(IReadOnlyList<string>? sourcePointers)
    {
        if (sourcePointers == null || sourcePointers.Count == 0) return (null, null, null);
        foreach (var raw in sourcePointers)
        {
            if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("longe://", StringComparison.Ordinal)) continue;
            var rest = raw["longe://".Length..];
            var segs = rest.Split('/');
            if (segs.Length < 3) continue;
            var itemPart = segs[2];
            if (string.IsNullOrEmpty(itemPart)) continue;
            var colon = itemPart.LastIndexOf(':');
            if (colon > 0 && colon < itemPart.Length - 1)
            {
                var vol = itemPart[..colon];
                var spanStr = itemPart[(colon + 1)..];
                var dash = spanStr.IndexOf('-');
                if (dash > 0 && dash < spanStr.Length - 1 &&
                    int.TryParse(spanStr[..dash], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var s) &&
                    int.TryParse(spanStr[(dash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var e))
                {
                    return (vol, s, e);
                }
            }
            return (itemPart, null, null);
        }
        return (null, null, null);
    }

    private static int CompareNatural(string? a, string? b)
    {
        if (a == null && b == null) return 0;
        if (a == null) return 1;
        if (b == null) return -1;
        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            var da = char.IsAsciiDigit(a[ia]);
            var db = char.IsAsciiDigit(b[ib]);
            if (da && db)
            {
                var sa = ia;
                while (ia < a.Length && char.IsAsciiDigit(a[ia])) ia++;
                var sb = ib;
                while (ib < b.Length && char.IsAsciiDigit(b[ib])) ib++;
                var na = a[sa..ia].TrimStart('0');
                var nb = b[sb..ib].TrimStart('0');
                var cmpLen = na.Length.CompareTo(nb.Length);
                if (cmpLen != 0) return cmpLen;
                var cmpDigits = string.CompareOrdinal(na, nb);
                if (cmpDigits != 0) return cmpDigits;
                var cmpRawLen = (ia - sa).CompareTo(ib - sb);
                if (cmpRawLen != 0) return cmpRawLen;
            }
            else
            {
                var cmp = a[ia].CompareTo(b[ib]);
                if (cmp != 0) return cmp;
                ia++;
                ib++;
            }
        }
        return a.Length.CompareTo(b.Length);
    }

    private static int CompareHighlights(NoteDoc a, NoteDoc b)
    {
        var ma = a.Capture;
        var mb = b.Capture;
        var (volA, startA, endA) = ma?.VolumeId != null
            ? (ma.VolumeId, ma.SpanStart, ma.SpanEnd)
            : ParseHighlightLocation(ma?.SourcePointers);
        var (volB, startB, endB) = mb?.VolumeId != null
            ? (mb.VolumeId, mb.SpanStart, mb.SpanEnd)
            : ParseHighlightLocation(mb?.SourcePointers);
        var volCmp = CompareNatural(volA, volB);
        if (volCmp != 0) return volCmp;
        var startCmp = (startA ?? int.MaxValue).CompareTo(startB ?? int.MaxValue);
        if (startCmp != 0) return startCmp;
        var endCmp = (endA ?? int.MaxValue).CompareTo(endB ?? int.MaxValue);
        if (endCmp != 0) return endCmp;
        var createdCmp = string.CompareOrdinal(a.CreatedAt, b.CreatedAt);
        if (createdCmp != 0) return createdCmp;
        return string.CompareOrdinal(a.Id, b.Id);
    }

    private static bool StringSequenceEqual(string[]? a, List<string> b)
    {
        var lenA = a?.Length ?? 0;
        if (lenA != b.Count) return false;
        for (var i = 0; i < lenA; i++)
            if (!string.Equals(a![i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }

    private static bool EntriesEqual(CaptureEntryDoc[]? a, List<CaptureEntryDoc> b)
    {
        var lenA = a?.Length ?? 0;
        if (lenA != b.Count) return false;
        for (var i = 0; i < lenA; i++)
            if (!string.Equals(a![i].Role, b[i].Role, StringComparison.Ordinal) ||
                !string.Equals(a[i].Text, b[i].Text, StringComparison.Ordinal)) return false;
        return true;
    }

    private static string ExtractEntryText(CaptureEntryDoc[]? entries, string role)
    {
        if (entries == null || entries.Length == 0) return "";
        return string.Join("\n\n", entries.Where(e => string.Equals(e.Role, role, StringComparison.Ordinal) && !string.IsNullOrEmpty(e.Text)).Select(e => e.Text));
    }

    private static string FormatCapturedBody(
        List<CaptureEntryDoc> entries,
        List<string> sourcePointers,
        Dictionary<string, string> pointerLabels,
        string? sessionPointer,
        bool deleted,
        string? userNote = null)
    {
        var sb = new StringBuilder();
        if (deleted)
        {
            sb.AppendLine("[原划线已删]");
            sb.AppendLine();
        }
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) sb.AppendLine();
            var label = entries[i].Role switch
            {
                "question" => "问",
                "answer" => "答",
                "quote" => "引文",
                "thought" => "想法",
                _ => "记录"
            };
            sb.Append("【").Append(label).AppendLine("】");
            sb.AppendLine(entries[i].Text);
        }
        if (sourcePointers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("出处：");
            foreach (var ptr in sourcePointers)
            {
                if (pointerLabels.TryGetValue(ptr, out var lbl) && !string.IsNullOrEmpty(lbl))
                    sb.Append("- ").Append(lbl).Append(" (").Append(ptr).AppendLine(")");
                else
                    sb.Append("- ").AppendLine(ptr);
            }
        }
        if (!string.IsNullOrEmpty(sessionPointer))
        {
            sb.AppendLine();
            sb.Append("来源会话：").AppendLine(sessionPointer);
        }
        return sb.ToString().TrimEnd() + UserNoteSection(userNote);
    }

    private static string UserNoteSection(string? userNote) => string.IsNullOrEmpty(userNote)
        ? ""
        : Environment.NewLine + Environment.NewLine + "【拾页个人笔记】" + Environment.NewLine + userNote;

    internal static bool ValidAppIdentity(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length is <= 65 or > 193) return false;
        var at = value.LastIndexOf('@');
        if (at <= 0 || at == value.Length - 1) return false;
        var pkg = value[..at];
        var fp = value[(at + 1)..];
        if (fp.Length != 64 || !fp.All(char.IsAsciiHexDigitLower)) return false;
        return pkg.Length is > 0 and <= 128 && pkg.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    internal static bool TryParseSourceKey(string? sourceKey, out string providerIdentity, out string containerId)
    {
        providerIdentity = "";
        containerId = "";
        if (string.IsNullOrEmpty(sourceKey) || sourceKey.Length > MaxSourceKeyLength) return false;
        var slash = sourceKey.IndexOf('/');
        if (slash <= 0 || slash == sourceKey.Length - 1 || sourceKey.IndexOf('/', slash + 1) >= 0) return false;
        var provider = sourceKey[..slash];
        var container = sourceKey[(slash + 1)..];
        if (!ValidAppIdentity(provider)) return false;
        if (container.Length is 0 or > 128 || container is "." or ".." ||
            !container.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':'))
            return false;
        providerIdentity = provider;
        containerId = container;
        return true;
    }

    private static bool HasControlChars(string text)
    {
        foreach (var c in text)
        {
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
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

        if (mode == "delete")
            return Wire(new { ok = false, code = "DELETE_FORBIDDEN", detail = "外部资源写入接口禁止删除条目。" });
        if (mode is not ("update" or "create"))
            return Wire(new { ok = false, code = "BAD_MODE", detail = "仅支持修改（update）与新增（create）。" });
        if (proposedBytes < 0 || proposedBytes > MaxResourceWriteBytes)
            return Wire(new { ok = false, code = "PAYLOAD_TOO_LARGE", detail = "单条改动不能超过 64 KiB。" });
        if (!ValidId(containerId) || !ValidId(itemId) || !ValidHexDigest(proposedDigest))
            return Wire(new { ok = false, code = "BAD_INPUT", detail = "容器编号、条目编号或改后摘要无效。" });
        if (!ValidStrictTitle(title))
            return Wire(new { ok = false, code = "BAD_INPUT", detail = "标题须为 1 至 120 字符且首尾不含空白或空字符。" });

        IndexDoc index;
        try { index = LoadIndex(); }
        catch (Refusal) { return Wire(new { ok = false, code = "CORRUPTED", detail = "笔记索引损坏。" }); }

        var book = LoadBookOrNull(index, containerId!);
        if (book == null)
            return ProposeManuscriptWrite(index, containerId!, itemId!, mode, expectedDigest, title!, proposedDigest);

        var container = new { id = book.Id, name = book.Name, itemCount = book.Notes.Count, updatedAt = book.UpdatedAt };
        if (mode == "create")
        {
            if (book.Notes.Any(n => n.Id == itemId))
                return Wire(new { ok = false, code = "CONFLICT", container, detail = "目标条目编号已存在。" });
            return Wire(new
            {
                ok = true,
                code = "OK",
                container,
                item = new { id = itemId!, title = title!, updatedAt = "", digest = "" },
                currentDigest = ""
            });
        }

        var note = book.Notes.FirstOrDefault(n => n.Id == itemId);
        if (note == null)
            return Wire(new { ok = false, code = "NOT_FOUND", container, detail = "未找到目标笔记。" });

        var currentDigest = NoteDigest(book.Id, note);
        var itemView = new { id = note.Id, title = note.Title, updatedAt = note.UpdatedAt, digest = currentDigest };
        if (!string.Equals(currentDigest, expectedDigest, StringComparison.Ordinal))
            return Wire(new { ok = false, code = "DIGEST_MISMATCH", container, item = itemView, currentDigest, detail = "条目内容已变化，请重新读取后再提议。" });
        if (string.Equals(ContentDigest(note.Title, note.Body), proposedDigest, StringComparison.Ordinal))
            return Wire(new { ok = false, code = "NO_CHANGE", container, item = itemView, currentDigest, detail = "改后内容与原文完全一致，无需写入。" });

        return Wire(new { ok = true, code = "OK", container, item = itemView, currentDigest });
    }

    private JsonElement ApplyResourceWrite(JsonElement input)
    {
        var containerId = OptionalText(input, "containerId");
        var itemId = OptionalText(input, "itemId");
        var mode = OptionalText(input, "mode") ?? "";
        var expectedDigest = OptionalText(input, "expectedDigest") ?? "";
        var proposedDigest = OptionalText(input, "proposedDigest") ?? "";
        var receiptId = OptionalText(input, "receiptId");
        var title = OptionalText(input, "title");
        var body = OptionalText(input, "body");

        if (mode == "delete")
            return Wire(new { ok = false, code = "DELETE_FORBIDDEN", detail = "外部资源写入接口禁止删除条目。" });
        if (mode is not ("update" or "create"))
            return Wire(new { ok = false, code = "BAD_MODE", detail = "仅支持修改（update）与新增（create）。" });
        if (!ValidId(containerId) || !ValidId(itemId) || !ValidId(receiptId) || !ValidHexDigest(proposedDigest))
            return Wire(new { ok = false, code = "BAD_INPUT", detail = "写入参数、回执编号或改后摘要无效。" });
        if (!ValidStrictTitle(title) || body == null || body.Contains('\0'))
            return Wire(new { ok = false, code = "BAD_INPUT", detail = "标题或正文无效。" });
        if (Encoding.UTF8.GetByteCount(body) > MaxResourceWriteBytes)
            return Wire(new { ok = false, code = "PAYLOAD_TOO_LARGE", detail = "单条改动不能超过 64 KiB。" });
        if (!string.Equals(ContentDigest(title!, body), proposedDigest, StringComparison.Ordinal))
            return Wire(new { ok = false, code = "CONTENT_MISMATCH", detail = "待写入内容与用户接受的摘要不一致。" });

        IndexDoc index;
        try { index = LoadIndex(); }
        catch (Refusal) { return Wire(new { ok = false, code = "CORRUPTED", detail = "笔记索引损坏。" }); }

        if (index.AppliedReceipts?.Contains(receiptId!, StringComparer.Ordinal) == true)
            return Wire(new { ok = false, code = "RECEIPT_SPENT", detail = "该一次性落盘回执已使用。" });

        var book = LoadBookOrNull(index, containerId!);
        if (book == null)
            return ApplyManuscriptWrite(index, containerId!, itemId!, mode, expectedDigest, proposedDigest, receiptId!, title!, body);

        var ts = NowIso();
        string previousDigest;
        NoteDoc note;
        if (mode == "update")
        {
            var existing = book.Notes.FirstOrDefault(n => n.Id == itemId);
            if (existing == null)
                return Wire(new { ok = false, code = "NOT_FOUND", detail = "未找到目标笔记。" });
            previousDigest = NoteDigest(book.Id, existing);
            if (!string.Equals(previousDigest, expectedDigest, StringComparison.Ordinal))
            {
                var curContainer = new { id = book.Id, name = book.Name, itemCount = book.Notes.Count, updatedAt = book.UpdatedAt };
                var curItem = new { id = existing.Id, title = existing.Title, updatedAt = existing.UpdatedAt, digest = previousDigest };
                return Wire(new { ok = false, code = "DIGEST_MISMATCH", container = curContainer, item = curItem, previousDigest, detail = "写入前条目摘要已变化，已拒绝覆盖。" });
            }
            if (existing.Body != body && existing.Provenance != ManuscriptProvenance.ModelWire)
                existing.Provenance = ManuscriptProvenance.ModelEditedWire;
            existing.Title = title!;
            existing.Body = body;
            existing.UpdatedAt = ts;
            // The user accepted this text. Taking the same passage in again must not put the old one back (R-12).
            if (existing.Capture != null) existing.Capture.UserEdited = true;
            note = existing;
        }
        else
        {
            if (book.Notes.Any(n => n.Id == itemId))
                return Wire(new { ok = false, code = "CONFLICT", detail = "目标条目编号已存在。" });
            previousDigest = "";
            note = new NoteDoc
            {
                Id = itemId!, Title = title!, Body = body, CreatedAt = ts, UpdatedAt = ts,
                Provenance = ManuscriptProvenance.ModelWire
            };
            book.Notes.Add(note);
        }

        book.UpdatedAt = ts;
        WriteBookAtomic(book);
        ReplaceMeta(index, book);
        index.AppliedReceipts ??= [];
        index.AppliedReceipts.Add(receiptId!);
        if (index.AppliedReceipts.Count > MaxAppliedReceipts)
            index.AppliedReceipts.RemoveRange(0, index.AppliedReceipts.Count - MaxAppliedReceipts);
        index.Revision++;
        WriteIndexAtomic(index);
        WriteReadableAtomic(index);

        var newDigest = NoteDigest(book.Id, note);
        var contentDigest = ContentDigest(note.Title, note.Body);
        if (!string.Equals(contentDigest, proposedDigest, StringComparison.Ordinal))
            return Wire(new { ok = false, code = "CONTENT_MISMATCH", previousDigest, newDigest, contentDigest, detail = "落盘内容与用户接受的摘要不一致。" });

        return Wire(new
        {
            ok = true,
            code = "OK",
            container = new { id = book.Id, name = book.Name, itemCount = book.Notes.Count, updatedAt = book.UpdatedAt },
            item = new { id = note.Id, title = note.Title, updatedAt = note.UpdatedAt, digest = newDigest },
            previousDigest,
            newDigest,
            contentDigest
        });
    }

    private static bool ValidHexDigest(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool ValidStrictTitle(string? title) =>
        title is { Length: > 0 and <= MaxNoteTitle } &&
        title == title.Trim() &&
        !title.Contains('\0');

    // ---- Page <-> Worker operations (<= 64 KiB per round-trip, chunked long notes) ----

    private async Task<JsonElement> StateAsync(int from, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var (rows, next) = Page(index.Books, from, b => new
            {
                id = b.Id,
                name = b.Name,
                sourceKey = b.SourceKey,
                isUncategorized = b.IsUncategorized ? (bool?)true : null,
                createdAt = b.CreatedAt,
                updatedAt = b.UpdatedAt,
                noteCount = b.NoteCount,
                highlightCount = b.HighlightCount,
                regularNoteCount = Math.Max(0, b.NoteCount - b.HighlightCount),
                sensitivity = NormalizeSensitivity(b.Sensitivity)
            });
            return Wire(new
            {
                revision = index.Revision,
                books = rows,
                next,
                migrationDismissed = index.MigrationDismissed
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> BookAsync(string bookId, int from, CancellationToken stop)
    {
        if (!ValidId(bookId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var book = LoadBookRequired(index, bookId);
            var regularNotes = book.Notes.Where(n => !IsHighlightCapture(n.Capture)).ToList();
            var highlightNotes = book.Notes.Where(n => IsHighlightCapture(n.Capture)).ToList();
            highlightNotes.Sort(CompareHighlights);
            var ordered = new List<NoteDoc>(book.Notes.Count);
            ordered.AddRange(regularNotes);
            ordered.AddRange(highlightNotes);
            var (rows, next) = Page(ordered, from, n =>
            {
                var isHl = IsHighlightCapture(n.Capture);
                if (!isHl)
                {
                    return new
                    {
                        id = n.Id,
                        kind = "note",
                        title = n.Title,
                        createdAt = n.CreatedAt,
                        updatedAt = n.UpdatedAt,
                        length = n.Body.Length,
                        subanState = NoteSubanState(book.Id, n),
                        subanAgentLabel = n.Suban?.AgentLabel,
                        subanProfileLabel = n.Suban?.ProfileLabel
                    };
                }
                var cap = n.Capture!;
                var (volId, sStart, sEnd) = cap.VolumeId != null
                    ? (cap.VolumeId, cap.SpanStart, cap.SpanEnd)
                    : ParseHighlightLocation(cap.SourcePointers);
                var quoteText = ExtractEntryText(cap.Entries, "quote");
                var thoughtText = ExtractEntryText(cap.Entries, "thought");
                return (object)new
                {
                    id = n.Id,
                    kind = "highlight",
                    title = n.Title,
                    createdAt = n.CreatedAt,
                    updatedAt = n.UpdatedAt,
                    length = n.Body.Length,
                    color = cap.Color,
                    contentVersion = cap.ContentVersion,
                    sourceDeleted = cap.Deleted ? (bool?)true : null,
                    sourcePointer = cap.SourcePointers?.FirstOrDefault(),
                    volumeId = volId,
                    spanStart = sStart,
                    spanEnd = sEnd,
                    quotePreview = ClipRunes(quoteText, 80),
                    thoughtPreview = ClipRunes(thoughtText, 80),
                    hasUserNote = !string.IsNullOrWhiteSpace(cap.UserNote) ? (bool?)true : null
                };
            });
            return Wire(new
            {
                revision = index.Revision,
                book = new
                {
                    id = book.Id,
                    name = book.Name,
                    sourceKey = book.SourceKey,
                    isUncategorized = book.IsUncategorized ? (bool?)true : null,
                    createdAt = book.CreatedAt,
                    updatedAt = book.UpdatedAt,
                    noteCount = book.Notes.Count,
                    highlightCount = highlightNotes.Count,
                    regularNoteCount = regularNotes.Count,
                    sensitivity = NormalizeSensitivity(book.Sensitivity)
                },
                notes = rows,
                next
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> NoteAsync(string bookId, string noteId, int from, string? part, CancellationToken stop)
    {
        if (!ValidId(bookId) || !ValidId(noteId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var book = LoadBookRequired(index, bookId);
            var note = book.Notes.FirstOrDefault(n => n.Id == noteId) ?? throw new Refusal("not_found");
            var isHl = IsHighlightCapture(note.Capture);
            var cap = note.Capture;
            var (volId, sStart, sEnd) = cap?.VolumeId != null
                ? (cap.VolumeId, cap.SpanStart, cap.SpanEnd)
                : ParseHighlightLocation(cap?.SourcePointers);
            var hlQuote = isHl && from == 0 ? ExtractEntryText(cap?.Entries, "quote") : null;
            var hlThought = isHl && from == 0 ? ExtractEntryText(cap?.Entries, "thought") : null;
            var hlUserNote = isHl && from == 0 ? (cap?.UserNote ?? "") : null;
            if (part != null)
            {
                if (!isHl) throw new Refusal("not_highlight");
                var whole = part switch
                {
                    "quote" => ExtractEntryText(cap?.Entries, "quote"),
                    "thought" => ExtractEntryText(cap?.Entries, "thought"),
                    "userNote" => cap?.UserNote,
                    _ => throw new Refusal("bad_input", "part")
                } ?? "";
                var (piece, more) = Piece(whole, Math.Max(from, 0));
                return Wire(new
                {
                    revision = index.Revision,
                    note = new { id = note.Id, digest = NoteDigest(book.Id, note) },
                    text = piece,
                    next = more,
                    totalLength = whole.Length
                });
            }
            // One answer holds 64 KiB. Fields that do not fit are read on their own through `part`.
            var separate = isHl && from == 0 && Utf8WireBytes(new { hlQuote, hlThought, hlUserNote }) > 40 * 1024;
            if (separate) hlQuote = hlThought = hlUserNote = null;
            var noteObj = new
            {
                id = note.Id,
                partsSeparate = separate ? (bool?)true : null,
                kind = isHl ? "highlight" : "note",
                title = note.Title,
                createdAt = note.CreatedAt,
                updatedAt = note.UpdatedAt,
                digest = NoteDigest(book.Id, note),
                subanState = NoteSubanState(book.Id, note),
                subanAgentLabel = !isHl ? note.Suban?.AgentLabel : null,
                subanProfileLabel = !isHl ? note.Suban?.ProfileLabel : null,
                sourcePointers = cap?.SourcePointers,
                sessionPointer = cap?.SessionPointer,
                userEdited = cap?.UserEdited == true ? (bool?)true : null,
                sourceDeleted = cap?.Deleted == true ? (bool?)true : null,
                color = isHl ? cap?.Color : null,
                contentVersion = isHl ? cap?.ContentVersion : null,
                volumeId = isHl ? volId : null,
                spanStart = isHl ? sStart : null,
                spanEnd = isHl ? sEnd : null,
                quote = hlQuote,
                thought = hlThought,
                userNote = hlUserNote,
                userNoteUpdatedAt = isHl ? cap?.UserNoteUpdatedAt : null
            };
            var textBudget = Math.Max(1024, Math.Min(TextRoom, 60 * 1024 - Utf8WireBytes(noteObj)));
            var (text, next) = Piece(note.Body, Math.Max(from, 0), textBudget);
            return Wire(new
            {
                revision = index.Revision,
                note = noteObj,
                text,
                next,
                totalLength = note.Body.Length
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> CreateBookAsync(string rawName, long expectedRevision, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var name = NormalizeBookName(rawName);
            var ts = NowIso();
            var book = new BookDoc { Schema = 2, Id = MakeId("bk_"), Name = name, CreatedAt = ts, UpdatedAt = ts, Notes = [] };
            WriteBookAtomic(book);
            index.Books.Add(MetaOf(book));
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new
            {
                revision = index.Revision,
                book = new { id = book.Id, name = book.Name, createdAt = book.CreatedAt, updatedAt = book.UpdatedAt, noteCount = 0 }
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> SetBookSensitivityAsync(string bookId, string rawSensitivity, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(bookId)) throw new Refusal("bad_id");
        var normalized = rawSensitivity.Trim().ToLowerInvariant();
        if (normalized is not ("public" or "secret")) throw new Refusal("bad_input", "密级只支持 public 或 secret。");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (expectedRevision >= 0 && index.Revision != expectedRevision) throw new Refusal("stale");
            var book = LoadBookRequired(index, bookId);
            book.Sensitivity = normalized;
            WriteBookAtomic(book);
            ReplaceMeta(index, book);
            index.Revision++;
            WriteIndexAtomic(index);
            return Wire(new
            {
                revision = index.Revision,
                book = new
                {
                    id = book.Id,
                    name = book.Name,
                    sourceKey = book.SourceKey,
                    isUncategorized = book.IsUncategorized ? (bool?)true : null,
                    createdAt = book.CreatedAt,
                    updatedAt = book.UpdatedAt,
                    noteCount = book.Notes.Count,
                    highlightCount = book.Notes.Count(n => IsHighlightCapture(n.Capture)),
                    regularNoteCount = book.Notes.Count(n => !IsHighlightCapture(n.Capture)),
                    sensitivity = NormalizeSensitivity(book.Sensitivity)
                }
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> RenameBookAsync(string bookId, string rawName, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(bookId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var book = LoadBookRequired(index, bookId);
            book.Name = NormalizeBookName(rawName);
            book.UpdatedAt = NowIso();
            WriteBookAtomic(book);
            ReplaceMeta(index, book);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new
            {
                revision = index.Revision,
                book = new
                {
                    id = book.Id,
                    name = book.Name,
                    sourceKey = book.SourceKey,
                    isUncategorized = book.IsUncategorized ? (bool?)true : null,
                    createdAt = book.CreatedAt,
                    updatedAt = book.UpdatedAt,
                    noteCount = book.Notes.Count
                }
            });
        }
        finally { gate.Release(); }
    }

    /// <summary>M15 #333, Shiye R-12. Manual user action to rebind a notebook's <c>sourceKey</c>
    /// (e.g. after a source publisher rotates keys under D-15).</summary>
    private async Task<JsonElement> RebindSourceAsync(string bookId, string? rawSourceKey, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(bookId)) throw new Refusal("bad_id");
        var trimmed = (rawSourceKey ?? "").Trim();
        string? normalized = null;
        if (trimmed.Length > 0)
        {
            if (!TryParseSourceKey(trimmed, out _, out _))
                throw new Refusal("bad_source_key", "来源书目键格式应为 <提供方应用身份>/<容器编号>。");
            normalized = trimmed;
        }
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var book = LoadBookRequired(index, bookId);
            if (normalized != null && index.Books.Any(b => b.Id != bookId && string.Equals(b.SourceKey, normalized, StringComparison.Ordinal)))
                throw new Refusal("duplicate_source_key", "另一本笔记本已关联到该来源书目键，请先解除原关联。");
            book.SourceKey = normalized;
            if (normalized != null) book.IsUncategorized = false;
            book.UpdatedAt = NowIso();
            WriteBookAtomic(book);
            ReplaceMeta(index, book);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new
            {
                revision = index.Revision,
                book = new
                {
                    id = book.Id,
                    name = book.Name,
                    sourceKey = book.SourceKey,
                    isUncategorized = book.IsUncategorized ? (bool?)true : null,
                    createdAt = book.CreatedAt,
                    updatedAt = book.UpdatedAt,
                    noteCount = book.Notes.Count
                }
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> DeleteBookAsync(string bookId, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(bookId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var removed = index.Books.RemoveAll(b => b.Id == bookId);
            if (removed == 0) throw new Refusal("not_found");
            PruneCaptureIndexForBook(index, bookId);
            index.Revision++;
            WriteIndexAtomic(index);
            var path = BookPath(bookId);
            if (File.Exists(path) && new FileInfo(path).LinkTarget == null) File.Delete(path);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> SaveNoteAsync(JsonElement input, CancellationToken stop)
    {
        var bookId = RequiredText(input, "bookId");
        var noteId = OptionalText(input, "noteId");
        var title = OptionalText(input, "title");
        var chunk = OptionalText(input, "chunk") ?? "";
        var offset = OptionalInt(input, "offset", 0);
        var total = OptionalInt(input, "total", chunk.Length);
        var uploadId = OptionalText(input, "uploadId");
        var commit = OptionalBool(input, "commit", true);
        var expectedRevision = RequiredLong(input, "revision");
        if (!ValidId(bookId) || (noteId is { Length: > 0 } && !ValidId(noteId))) throw new Refusal("bad_id");
        if (offset < 0 || total < 0 || total > MaxNoteChars || offset + chunk.Length > total) throw new Refusal("bad_chunk");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            PruneUploads();
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var book = LoadBookRequired(index, bookId);

            string body;
            if (commit && string.IsNullOrEmpty(uploadId) && offset == 0 && chunk.Length == total)
            {
                body = chunk;
            }
            else
            {
                var (id, staged) = StageChunk(uploadId, bookId, noteId, offset, total, chunk);
                if (!commit)
                    return Wire(new { revision = index.Revision, uploadId = id });
                if (staged.Buffer.Length != staged.Total)
                    throw new Refusal("incomplete");
                body = staged.Buffer.ToString();
                uploads.Remove(id);
            }

            var ts = NowIso();
            NoteDoc note;
            if (!string.IsNullOrEmpty(noteId))
            {
                var existing = book.Notes.FirstOrDefault(n => n.Id == noteId);
                if (existing != null)
                {
                    var nextTitle = NormalizeNoteTitle(title ?? existing.Title);
                    if (existing.Capture != null && (existing.Title != nextTitle || existing.Body != body))
                        existing.Capture.UserEdited = true;
                    if (existing.Provenance == ManuscriptProvenance.ModelWire && existing.Body != body)
                        existing.Provenance = ManuscriptProvenance.ModelEditedWire;
                    existing.Title = nextTitle;
                    existing.Body = body;
                    existing.UpdatedAt = ts;
                    note = existing;
                }
                else
                {
                    note = new NoteDoc { Id = noteId, Title = NormalizeNoteTitle(title), Body = body, CreatedAt = ts, UpdatedAt = ts };
                    book.Notes.Add(note);
                }
            }
            else
            {
                note = new NoteDoc { Id = MakeId("nt_"), Title = NormalizeNoteTitle(title), Body = body, CreatedAt = ts, UpdatedAt = ts };
                book.Notes.Add(note);
            }

            book.UpdatedAt = ts;
            WriteBookAtomic(book);
            ReplaceMeta(index, book);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new
            {
                revision = index.Revision,
                note = new
                {
                    id = note.Id,
                    title = note.Title,
                    createdAt = note.CreatedAt,
                    updatedAt = note.UpdatedAt,
                    digest = NoteDigest(book.Id, note),
                    length = note.Body.Length,
                    subanState = NoteSubanState(book.Id, note),
                    subanAgentLabel = note.Suban?.AgentLabel,
                    subanProfileLabel = note.Suban?.ProfileLabel
                }
            });
        }
        finally { gate.Release(); }
    }

    /// <summary>M15 #337 (T-24, R-19). Saves the user's personal commentary on a captured highlight separately
    /// from externally captured quote/thought/color/contentVersion/deleted so later external updates or deletion
    /// marks NEVER alter or erase the user's own words.</summary>
    private async Task<JsonElement> SaveHighlightNoteAsync(
        string bookId, string noteId, string rawUserNote, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(bookId) || !ValidId(noteId)) throw new Refusal("bad_id");
        if (rawUserNote.Contains('\0')) throw new Refusal("bad_input", "userNote");
        // Measured as sent: the answer carries it back.
        if (Utf8WireBytes(rawUserNote) > 40 * 1024)
            throw new Refusal("too_large", "个人补充不能超过 40 KiB。");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var book = LoadBookRequired(index, bookId);
            var note = book.Notes.FirstOrDefault(n => n.Id == noteId) ?? throw new Refusal("not_found");
            if (!IsHighlightCapture(note.Capture)) throw new Refusal("not_highlight");

            var cap = note.Capture!;
            var normalized = string.IsNullOrWhiteSpace(rawUserNote) ? null : rawUserNote.TrimEnd();
            // Replace only the personal section, so pointer labels and a directly edited body stay.
            var previous = UserNoteSection(cap.UserNote);
            var captured = previous.Length > 0 && note.Body.EndsWith(previous, StringComparison.Ordinal)
                ? note.Body[..^previous.Length]
                : note.Body;
            var nextBody = captured + UserNoteSection(normalized);

            var ts = NowIso();
            cap.Kind = "highlight";
            cap.UserNote = normalized;
            cap.UserNoteUpdatedAt = ts;
            // Intentionally keep cap.UserEdited untouched so future Dengxia thought updates & deletion marks
            // continue to refresh the captured section without touching cap.UserNote.
            note.Body = nextBody;
            note.UpdatedAt = ts;
            book.UpdatedAt = ts;
            WriteBookAtomic(book);
            ReplaceMeta(index, book);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);

            return Wire(new
            {
                revision = index.Revision,
                note = new
                {
                    id = note.Id,
                    kind = "highlight",
                    title = note.Title,
                    createdAt = note.CreatedAt,
                    updatedAt = note.UpdatedAt,
                    digest = NoteDigest(book.Id, note),
                    color = cap.Color,
                    contentVersion = cap.ContentVersion,
                    sourceDeleted = cap.Deleted ? (bool?)true : null,
                    userNote = cap.UserNote ?? "",
                    userNoteUpdatedAt = cap.UserNoteUpdatedAt
                }
            });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> DeleteNoteAsync(string bookId, string noteId, long expectedRevision, CancellationToken stop)
    {
        if (!ValidId(bookId) || !ValidId(noteId)) throw new Refusal("bad_id");
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.Revision != expectedRevision) throw new Refusal("stale");
            var book = LoadBookRequired(index, bookId);
            if (book.Notes.RemoveAll(n => n.Id == noteId) == 0) throw new Refusal("not_found");
            PruneCaptureIndexForNote(index, bookId, noteId);
            book.UpdatedAt = NowIso();
            WriteBookAtomic(book);
            ReplaceMeta(index, book);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> DismissMigrationAsync(bool dismissed, CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (index.MigrationDismissed != dismissed)
            {
                index.MigrationDismissed = dismissed;
                index.Revision++;
                WriteIndexAtomic(index);
            }
            return Wire(new { revision = index.Revision, migrationDismissed = index.MigrationDismissed });
        }
        finally { gate.Release(); }
    }

    // ---- Cross-identity migration targets (Host-mediated, R-9: idempotent + collision-preserving) ----

    private async Task<JsonElement> MigrateBookAsync(JsonElement input, CancellationToken stop)
    {
        var bookId = RequiredText(input, "bookId");
        var name = NormalizeBookName(RequiredText(input, "name"));
        var createdAt = OptionalText(input, "createdAt") ?? NowIso();
        var updatedAt = OptionalText(input, "updatedAt") ?? createdAt;
        var bookDigest = OptionalText(input, "bookDigest") ?? "";
        var noteIds = OptionalStringArray(input, "noteIds");
        var noteDigests = OptionalStringArray(input, "noteDigests");
        if (!ValidId(bookId)) throw new Refusal("bad_id");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var existingMeta = index.Books.FirstOrDefault(b => b.Id == bookId);
            if (existingMeta == null)
            {
                var book = new BookDoc { Schema = 2, Id = bookId, Name = name, CreatedAt = createdAt, UpdatedAt = updatedAt, Notes = [] };
                WriteBookAtomic(book);
                index.Books.Add(MetaOf(book));
                index.Revision++;
                WriteIndexAtomic(index);
                WriteReadableAtomic(index);
                return Wire(new { revision = index.Revision, targetBookId = book.Id, created = true, collided = false });
            }

            var existingBook = LoadBookRequired(index, bookId);
            var sharesNote = false;
            for (var i = 0; i < Math.Min(noteIds.Length, noteDigests.Length); i++)
            {
                var n = existingBook.Notes.FirstOrDefault(x => x.Id == noteIds[i]);
                if (n != null && ContentDigest(n.Title, n.Body) == noteDigests[i])
                {
                    sharesNote = true;
                    break;
                }
            }
            if (existingBook.Name == name || sharesNote)
            {
                return Wire(new { revision = index.Revision, targetBookId = existingBook.Id, created = false, collided = false });
            }

            // Genuine bookId collision with different book: allocate deterministic collision ID so both stay & repeat is idempotent.
            var collisionId = "bk_" + Sha256Hex($"book-collision:{bookId}:{name}:{bookDigest}")[..16];
            if (index.Books.Any(b => b.Id == collisionId))
            {
                return Wire(new { revision = index.Revision, targetBookId = collisionId, created = false, collided = true });
            }
            var collidedBook = new BookDoc { Schema = 2, Id = collisionId, Name = name, CreatedAt = createdAt, UpdatedAt = updatedAt, Notes = [] };
            WriteBookAtomic(collidedBook);
            index.Books.Add(MetaOf(collidedBook));
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision, targetBookId = collidedBook.Id, created = true, collided = true });
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> MigrateNoteAsync(JsonElement input, CancellationToken stop)
    {
        var bookId = RequiredText(input, "bookId");
        var sourceBookId = OptionalText(input, "sourceBookId") ?? bookId;
        var noteId = RequiredText(input, "noteId");
        var title = NormalizeNoteTitle(RequiredText(input, "title"));
        var createdAt = OptionalText(input, "createdAt") ?? NowIso();
        var updatedAt = OptionalText(input, "updatedAt") ?? createdAt;
        var chunk = OptionalText(input, "chunk") ?? "";
        var offset = OptionalInt(input, "offset", 0);
        var total = OptionalInt(input, "total", chunk.Length);
        var uploadId = OptionalText(input, "uploadId");
        var commit = OptionalBool(input, "commit", true);
        if (!ValidId(bookId) || !ValidId(noteId)) throw new Refusal("bad_id");
        if (offset < 0 || total < 0 || total > MaxNoteChars || offset + chunk.Length > total) throw new Refusal("bad_chunk");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            PruneUploads();
            var index = LoadIndex();
            var book = LoadBookRequired(index, bookId);

            string body;
            if (commit && string.IsNullOrEmpty(uploadId) && offset == 0 && chunk.Length == total)
            {
                body = chunk;
            }
            else
            {
                var (id, staged) = StageChunk(uploadId, bookId, noteId, offset, total, chunk);
                if (!commit)
                    return Wire(new { revision = index.Revision, uploadId = id, status = "staging" });
                if (staged.Buffer.Length != staged.Total)
                    throw new Refusal("incomplete");
                body = staged.Buffer.ToString();
                uploads.Remove(id);
            }

            var existing = book.Notes.FirstOrDefault(n => n.Id == noteId);
            if (existing == null)
            {
                book.Notes.Add(new NoteDoc { Id = noteId, Title = title, Body = body, CreatedAt = createdAt, UpdatedAt = updatedAt });
                WriteBookAtomic(book);
                ReplaceMeta(index, book);
                index.Revision++;
                WriteIndexAtomic(index);
                WriteReadableAtomic(index);
                return Wire(new { revision = index.Revision, targetNoteId = noteId, status = "imported" });
            }

            if (existing.Title == title && existing.Body == body)
            {
                return Wire(new { revision = index.Revision, targetNoteId = noteId, status = "skipped" });
            }

            // Same noteId with different content: keep existing untouched AND keep incoming copy with deterministic collision ID.
            var collisionId = "nt_" + Sha256Hex($"note-collision:{sourceBookId}:{noteId}:{title}:{body}")[..16];
            var existingCollision = book.Notes.FirstOrDefault(n => n.Id == collisionId);
            if (existingCollision != null && existingCollision.Title == title && existingCollision.Body == body)
            {
                return Wire(new { revision = index.Revision, targetNoteId = collisionId, status = "skipped" });
            }
            while (book.Notes.Any(n => n.Id == collisionId))
                collisionId = MakeId("nt_");
            book.Notes.Add(new NoteDoc { Id = collisionId, Title = title, Body = body, CreatedAt = createdAt, UpdatedAt = updatedAt });
            WriteBookAtomic(book);
            ReplaceMeta(index, book);
            index.Revision++;
            WriteIndexAtomic(index);
            WriteReadableAtomic(index);
            return Wire(new { revision = index.Revision, targetNoteId = collisionId, status = "collided" });
        }
        finally { gate.Release(); }
    }

    // ---- Staged chunk uploads ----

    private (string UploadId, PendingUpload Upload) StageChunk(string? uploadId, string bookId, string? noteId, int offset, int total, string chunk)
    {
        PendingUpload staged;
        string id;
        if (string.IsNullOrEmpty(uploadId))
        {
            if (offset != 0) throw new Refusal("bad_chunk");
            if (uploads.Count >= MaxUploads) throw new Refusal("busy");
            id = MakeId("up_");
            staged = new PendingUpload(bookId, noteId, total, DateTimeOffset.UtcNow);
            uploads[id] = staged;
        }
        else
        {
            id = uploadId;
            if (!uploads.TryGetValue(id, out staged!) || staged.BookId != bookId || staged.NoteId != noteId || staged.Total != total)
                throw new Refusal("bad_upload");
            if (staged.Buffer.Length != offset) throw new Refusal("bad_chunk");
        }
        staged.Buffer.Append(chunk);
        return (id, staged);
    }

    private void PruneUploads()
    {
        var cutoff = DateTimeOffset.UtcNow - UploadTtl;
        foreach (var key in uploads.Where(x => x.Value.Created < cutoff).Select(x => x.Key).ToArray())
            uploads.Remove(key);
    }

    // ---- Disk persistence (atomic temp file + fsync + rename, symlink rejection) ----

    private IndexDoc LoadIndex()
    {
        if (!File.Exists(indexPath))
        {
            if (new FileInfo(indexPath).LinkTarget != null) throw new Refusal("corrupted", "index");
            return new IndexDoc();
        }
        try
        {
            ValidateRegularFile(indexPath);
            var doc = JsonSerializer.Deserialize<IndexDoc>(File.ReadAllBytes(indexPath), StrictReadJson)
                ?? throw new InvalidDataException("null index");
            if (doc.Schema != 2 || doc.Books == null) throw new InvalidDataException("bad schema");
            return doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new Refusal("corrupted", "index");
        }
    }

    private IndexDoc LoadIndexForRead()
    {
        try { return LoadIndex(); }
        catch (Refusal) { return new IndexDoc(); }
    }

    private BookDoc? LoadBookOrNull(IndexDoc index, string bookId)
    {
        if (!index.Books.Any(b => b.Id == bookId)) return null;
        var path = BookPath(bookId);
        if (!File.Exists(path)) return null;
        try
        {
            ValidateRegularFile(path);
            var doc = JsonSerializer.Deserialize<BookDoc>(File.ReadAllBytes(path), StrictReadJson);
            if (doc is not { Schema: 2 } || doc.Id != bookId || doc.Notes == null) return null;
            return doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private BookDoc LoadBookRequired(IndexDoc index, string bookId)
    {
        if (!index.Books.Any(b => b.Id == bookId)) throw new Refusal("not_found");
        var path = BookPath(bookId);
        if (!File.Exists(path)) throw new Refusal("corrupted", bookId);
        try
        {
            ValidateRegularFile(path);
            var doc = JsonSerializer.Deserialize<BookDoc>(File.ReadAllBytes(path), StrictReadJson)
                ?? throw new InvalidDataException("null book");
            if (doc.Schema != 2 || doc.Id != bookId || doc.Notes == null) throw new InvalidDataException("bad book");
            return doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new Refusal("corrupted", bookId);
        }
    }

    private string BookPath(string bookId) => Path.Combine(booksDir, bookId + ".json");

    private void WriteBookAtomic(BookDoc book)
    {
        EnsureDirectory(home);
        EnsureDirectory(booksDir);
        WriteAtomic(BookPath(book.Id), JsonSerializer.SerializeToUtf8Bytes(book, DiskJson));
    }

    private void WriteIndexAtomic(IndexDoc index)
    {
        EnsureDirectory(home);
        WriteAtomic(indexPath, JsonSerializer.SerializeToUtf8Bytes(index, DiskJson));
    }

    /// <summary>R-10 / Host R-43. Maintains a human-readable UTF-8 text export alongside JSON files inside private/.</summary>
    private void WriteReadableAtomic(IndexDoc index)
    {
        EnsureDirectory(home);
        var sb = new StringBuilder();
        sb.AppendLine("# 拾页笔记导出");
        sb.AppendLine();
        if (index.Books.Count == 0)
        {
            sb.AppendLine("（暂无已保存的笔记本）");
        }
        else
        {
            foreach (var meta in index.Books)
            {
                var book = LoadBookOrNull(index, meta.Id);
                if (book == null) continue;
                sb.Append("## ").Append(book.Name).Append(" (").Append(book.Id).AppendLine(")");
                if (!string.IsNullOrEmpty(book.SourceKey))
                    sb.Append("来源书目键：").AppendLine(book.SourceKey);
                sb.AppendLine();
                if (book.Notes.Count == 0)
                {
                    sb.AppendLine("（本笔记本暂无笔记）");
                    sb.AppendLine();
                    continue;
                }
                foreach (var note in book.Notes)
                {
                    sb.Append("### ").Append(note.Title).Append(" (").Append(note.Id).AppendLine(")");
                    if (!string.IsNullOrEmpty(note.UpdatedAt))
                        sb.Append("更新时间：").AppendLine(note.UpdatedAt);
                    sb.AppendLine();
                    sb.AppendLine(note.Body);
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                }
            }
        }
        AppendReadableManuscripts(index, sb);
        WriteAtomic(readablePath, Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static void WriteAtomic(string targetPath, byte[] bytes)
    {
        if (new FileInfo(targetPath).LinkTarget != null)
            throw new IOException("Refusing to overwrite symlink.");
        var dir = Path.GetDirectoryName(targetPath)!;
        var tmp = Path.Combine(dir, Path.GetFileName(targetPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = OperatingSystem.IsWindows()
                ? new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                : new FileStream(tmp, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    private static void EnsureDirectory(string path)
    {
        if (new DirectoryInfo(path).LinkTarget != null) throw new IOException("Refusing symlink directory.");
        if (Directory.Exists(path)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void ValidateRegularFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget != null) throw new InvalidDataException("Invalid file.");
    }

    private static void CleanupTempFiles(string folder)
    {
        if (!Directory.Exists(folder) || new DirectoryInfo(folder).LinkTarget != null) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.tmp-*", SearchOption.TopDirectoryOnly))
            {
                if (new FileInfo(file).LinkTarget == null)
                    try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    // ---- Helpers: digests, normalization, paging, surrogate-safe chunking ----

    private static BookMeta MetaOf(BookDoc book) => new()
    {
        Id = book.Id,
        Name = book.Name,
        SourceKey = book.SourceKey,
        IsUncategorized = book.IsUncategorized,
        CreatedAt = book.CreatedAt,
        UpdatedAt = book.UpdatedAt,
        NoteCount = book.Notes.Count,
        HighlightCount = book.Notes.Count(n => IsHighlightCapture(n.Capture)),
        Sensitivity = NormalizeSensitivity(book.Sensitivity),
        Digest = BookDigest(book)
    };

    private static void ReplaceMeta(IndexDoc index, BookDoc book)
    {
        var meta = MetaOf(book);
        var idx = index.Books.FindIndex(b => b.Id == book.Id);
        if (idx >= 0) index.Books[idx] = meta;
        else index.Books.Add(meta);
    }

    internal static bool ValidId(string? id) =>
        id is { Length: > 0 and <= 80 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string MakeId(string prefix) =>
        prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private static string NowIso() => DateTimeOffset.UtcNow.ToString("O");

    private static string NormalizeBookName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) return "未命名笔记本";
        return ClipChars(trimmed, MaxBookName);
    }

    private static string NormalizeNoteTitle(string? title)
    {
        var trimmed = (title ?? "").Trim();
        if (trimmed.Length == 0) return "无标题";
        return ClipChars(trimmed, MaxNoteTitle);
    }

    private static string ClipChars(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..cut];
    }

    internal static string ContentDigest(string title, string body) =>
        Sha256Hex(title + "\0" + body);

    private static string NoteDigest(string bookId, NoteDoc note) =>
        Sha256Hex(JsonSerializer.Serialize(new[] { bookId, note.Id, note.Title, note.Body, note.UpdatedAt ?? "" }, WireJson));

    private static string BookDigest(BookDoc book) =>
        Sha256Hex(JsonSerializer.Serialize(new object[] { book.Id, book.Name, book.Notes.Select(n => NoteDigest(book.Id, n)).ToArray() }, WireJson));

    private static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string ClipExcerpt(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var collapsed = string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return ClipRunes(collapsed, 600);
    }

    private static string ClipRunes(string text, int maxRunes)
    {
        if (string.IsNullOrEmpty(text) || maxRunes <= 0) return "";
        var sb = new StringBuilder();
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= maxRunes) break;
            sb.Append(rune.ToString());
            count++;
        }
        return sb.ToString();
    }

    private static string TruncationNotice(int totalChars) =>
        $"\n\n[正文过长已截断，原文共 {totalChars} 字；完整内容请分段读取]";

    private static string TruncateBodyForWire(string body, int maxEscapedBytes)
    {
        var notice = TruncationNotice(body.Length);
        var noticeBytes = JsonEscapedByteCount(notice);
        var budget = Math.Max(0, maxEscapedBytes - noticeBytes);
        var (piece, _) = Piece(body, 0, budget);
        return piece + notice;
    }

    private static JsonElement Wire(object value) =>
        JsonSerializer.SerializeToElement(value, value.GetType(), WireJson);

    private static int Utf8WireBytes(object value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), WireJson).Length;

    private static (object[] Rows, int? Next) Page<T>(IReadOnlyList<T> items, int from, Func<T, object> project)
    {
        var rows = new List<object>();
        var room = RowRoom;
        for (var i = Math.Max(from, 0); i < items.Count; i++)
        {
            var row = project(items[i]);
            room -= Utf8WireBytes(row) + 1;
            if (room < 0 && rows.Count > 0) return ([.. rows], i);
            rows.Add(row);
        }
        return ([.. rows], null);
    }

    private static (string Text, int? Next) Piece(string text, int from, int limit = TextRoom)
    {
        from = Math.Min(Math.Max(from, 0), text.Length);
        if (from < text.Length && char.IsLowSurrogate(text[from])) from++;
        var at = from;
        var room = limit;
        for (; at < text.Length; at++)
        {
            room -= EscapedCharBytes(text[at]);
            if (room < 0) break;
        }
        if (at < text.Length && char.IsLowSurrogate(text[at])) at--;
        if (at == from && from < text.Length)
            at = char.IsHighSurrogate(text[from]) && from + 1 < text.Length ? from + 2 : from + 1;
        return (text[from..at], at < text.Length ? at : null);
    }

    private static int EscapedCharBytes(char c) => c switch
    {
        '"' or '\\' or '\n' or '\r' or '\t' or '\b' or '\f' => 2,
        < ' ' => 6,
        < (char)0x80 => 1,
        < (char)0x800 => 2,
        _ => 3
    };

    private static int JsonEscapedByteCount(string text)
    {
        var total = 0;
        foreach (var c in text) total += EscapedCharBytes(c);
        return total;
    }

    // ---- Unicode code point slicing & search helpers (M15 #336, never splits surrogate pairs) ----

    private static int? ParseOptionalNonNegInt(JsonElement input, string field)
    {
        if (!input.TryGetProperty(field, out var el) || el.ValueKind == JsonValueKind.Null) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var n) || n < 0)
            throw new InvalidOperationException("bad_" + field);
        return n;
    }

    private static int CountCodePoints(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length;)
        {
            var step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            i += step;
            count++;
        }
        return count;
    }

    private static (string Slice, int Start, int End, int TotalLength, int? NextStart) SliceByCodePoints(
        string body, int startCp, int? endCp, int maxEscapedBytes)
    {
        var totalCp = 0;
        var utf16Start = -1;
        for (var i = 0; i < body.Length;)
        {
            if (totalCp == startCp) utf16Start = i;
            var step = char.IsHighSurrogate(body[i]) && i + 1 < body.Length && char.IsLowSurrogate(body[i + 1]) ? 2 : 1;
            i += step;
            totalCp++;
        }
        if (startCp == totalCp) utf16Start = body.Length;
        if (startCp < 0 || startCp > totalCp || utf16Start < 0)
            throw new InvalidOperationException("range_out_of_bounds");

        var targetEndCp = endCp is { } e ? Math.Min(e, totalCp) : totalCp;
        if (targetEndCp < startCp)
            throw new InvalidOperationException("bad_range");

        var utf16End = utf16Start;
        var actualEndCp = startCp;
        var room = maxEscapedBytes;
        while (actualEndCp < targetEndCp && utf16End < body.Length)
        {
            var step = char.IsHighSurrogate(body[utf16End]) && utf16End + 1 < body.Length && char.IsLowSurrogate(body[utf16End + 1]) ? 2 : 1;
            var bytes = step == 2 ? 4 : EscapedCharBytes(body[utf16End]);
            if (room - bytes < 0 && actualEndCp > startCp) break;
            room -= bytes;
            utf16End += step;
            actualEndCp++;
        }

        var slice = body[utf16Start..utf16End];
        int? nextStart = actualEndCp < totalCp ? actualEndCp : null;
        return (slice, startCp, actualEndCp, totalCp, nextStart);
    }

    private static bool TryParseSearchCursor(string cursor, out int noteIdx, out int codePointOffset)
    {
        noteIdx = 0;
        codePointOffset = 0;
        var colon = cursor.IndexOf(':');
        if (colon <= 0 || colon == cursor.Length - 1 || cursor.IndexOf(':', colon + 1) >= 0) return false;
        var a = cursor[..colon];
        var b = cursor[(colon + 1)..];
        if (!a.All(char.IsAsciiDigit) || !b.All(char.IsAsciiDigit)) return false;
        return int.TryParse(a, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out noteIdx) &&
               int.TryParse(b, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out codePointOffset);
    }

    private static bool AdvanceToCodePoint(string body, int targetCp, ref int utf16Pos, ref int cpPos)
    {
        while (cpPos < targetCp && utf16Pos < body.Length)
        {
            var step = char.IsHighSurrogate(body[utf16Pos]) && utf16Pos + 1 < body.Length && char.IsLowSurrogate(body[utf16Pos + 1]) ? 2 : 1;
            utf16Pos += step;
            cpPos++;
        }
        return cpPos == targetCp;
    }

    private static void AdvanceUtf16To(string body, int targetUtf16, ref int utf16Pos, ref int cpPos)
    {
        while (utf16Pos < targetUtf16 && utf16Pos < body.Length)
        {
            var step = char.IsHighSurrogate(body[utf16Pos]) && utf16Pos + 1 < body.Length && char.IsLowSurrogate(body[utf16Pos + 1]) ? 2 : 1;
            utf16Pos += step;
            cpPos++;
        }
    }

    private static bool IsSentenceBoundary(char c) =>
        c is '\n' or '\r' or '。' or '！' or '？' or '；' or '.' or '!' or '?' or ';';

    private static string ExtractSentenceSnippet(string body, int hitStartUtf16, int hitEndUtf16)
    {
        const int maxSideCodePoints = 40;
        var left = hitStartUtf16;
        var leftCps = 0;
        while (left > 0 && leftCps < maxSideCodePoints)
        {
            var prev = left - 1;
            if (prev > 0 && char.IsLowSurrogate(body[prev]) && char.IsHighSurrogate(body[prev - 1]))
                prev--;
            if (IsSentenceBoundary(body[prev])) break;
            left = prev;
            leftCps++;
        }
        var right = hitEndUtf16;
        var rightCps = 0;
        while (right < body.Length && rightCps < maxSideCodePoints)
        {
            var ch = body[right];
            if (ch is '\n' or '\r') break;
            var step = char.IsHighSurrogate(ch) && right + 1 < body.Length && char.IsLowSurrogate(body[right + 1]) ? 2 : 1;
            right += step;
            rightCps++;
            if (step == 1 && IsSentenceBoundary(ch)) break;
        }
        var raw = body[left..right];
        var collapsed = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return ClipRunes(collapsed, 160);
    }

    private static string RequiredText(JsonElement input, string field) =>
        input.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : throw new Refusal("bad_input", field);

    private static string? OptionalText(JsonElement input, string field) =>
        input.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static long RequiredLong(JsonElement input, string field) =>
        input.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var n)
            ? n
            : throw new Refusal("bad_input", field);

    private static int OptionalInt(JsonElement input, string field, int fallback) =>
        input.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)
            ? n
            : fallback;

    private static bool OptionalBool(JsonElement input, string field, bool fallback) =>
        input.TryGetProperty(field, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    private static string[] OptionalStringArray(JsonElement input, string field) =>
        input.TryGetProperty(field, out var el) && el.ValueKind == JsonValueKind.Array
            ? el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];
}
