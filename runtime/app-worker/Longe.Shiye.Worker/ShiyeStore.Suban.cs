using System.Text.Json;

namespace Longe.Shiye.Worker;

// D-145, Shiye S-33 / S-34 / R-25. Per-note cached Suban typography output stored strictly
// inside the notebook JSON under private/. Worker performs ZERO network or model calls.

internal sealed partial class ShiyeStore
{
    private const int MaxNoteSubanChars = 2 * 1024 * 1024;

    private sealed class NoteSubanDoc
    {
        public string NoteDigest { get; set; } = "";
        public string AgentId { get; set; } = "";
        public string AgentLabel { get; set; } = "";
        public string Profile { get; set; } = "";
        public string ProfileLabel { get; set; } = "";
        public string BodyClass { get; set; } = "text modern";
        public string SubanMarkdown { get; set; } = "";
        public string HtmlHans { get; set; } = "";
        public string HtmlHant { get; set; } = "";
        public int SourceChars { get; set; }
        public int RenderedChars { get; set; }
        public bool ExactTextPreserved { get; set; }
        public string[]? Features { get; set; }
        public string TypesetAt { get; set; } = "";
    }

    private static string NoteSubanState(string bookId, NoteDoc note)
    {
        if (IsHighlightCapture(note.Capture) || note.Suban == null) return "none";
        return string.Equals(note.Suban.NoteDigest, NoteDigest(bookId, note), StringComparison.Ordinal)
            ? "ready"
            : "stale";
    }

    /// <summary>D-145, Shiye R-25. Persists a Host-rendered Suban snapshot on one note without altering
    /// <c>note.UpdatedAt</c> or <c>book.UpdatedAt</c>, so the note digest remains invariant.</summary>
    private async Task<JsonElement> SaveNoteSubanAsync(JsonElement input, CancellationToken stop)
    {
        var bookId = RequiredText(input, "bookId");
        var noteId = RequiredText(input, "noteId");
        var chunk = OptionalText(input, "chunk") ?? "";
        var offset = OptionalInt(input, "offset", 0);
        var total = OptionalInt(input, "total", chunk.Length);
        var uploadId = OptionalText(input, "uploadId");
        var commit = OptionalBool(input, "commit", true);
        if (!ValidId(bookId) || !ValidId(noteId)) throw new Refusal("bad_id");
        if (total > MaxNoteSubanChars) throw new Refusal("too_large", "素版排印结果超过 2 MiB 上限。");
        if (offset < 0 || total < 0 || offset + chunk.Length > total) throw new Refusal("bad_chunk");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            PruneUploads();
            var index = LoadIndex();
            var book = LoadBookRequired(index, bookId);
            var note = book.Notes.FirstOrDefault(n => n.Id == noteId) ?? throw new Refusal("not_found");
            if (IsHighlightCapture(note.Capture))
                throw new Refusal("bad_input", "highlight");

            string rawJson;
            if (commit && string.IsNullOrEmpty(uploadId) && offset == 0 && chunk.Length == total)
            {
                rawJson = chunk;
            }
            else
            {
                var (id, staged) = StageChunk(uploadId, bookId, $"__suban__:{noteId}", offset, total, chunk);
                if (!commit)
                    return Wire(new { revision = index.Revision, uploadId = id });
                if (staged.Buffer.Length != staged.Total)
                    throw new Refusal("incomplete");
                rawJson = staged.Buffer.ToString();
                uploads.Remove(id);
            }

            NoteSubanDoc parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<NoteSubanDoc>(rawJson, StrictReadJson)
                    ?? throw new InvalidDataException("null note suban");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new Refusal("bad_input", "note_suban");
            }

            parsed.Features ??= [];
            if (string.IsNullOrWhiteSpace(parsed.BodyClass)) parsed.BodyClass = "text modern";
            note.Suban = parsed;
            WriteBookAtomic(book);

            var currentDigest = NoteDigest(book.Id, note);
            var stale = !string.Equals(parsed.NoteDigest, currentDigest, StringComparison.Ordinal);
            return Wire(new
            {
                ok = true,
                revision = index.Revision,
                stale
            });
        }
        finally { gate.Release(); }
    }

    /// <summary>D-145, Shiye R-25. Reads the stored Suban HTML (Hans or Hant) or Suban Markdown for one note,
    /// chunked strictly within the 64 KiB worker message limit, with live stale comparison.</summary>
    private async Task<JsonElement> NoteSubanAsync(string bookId, string noteId, string? script, int from, CancellationToken stop)
    {
        if (!ValidId(bookId) || !ValidId(noteId)) throw new Refusal("bad_id");
        var mode = (script ?? "hans").Trim().ToLowerInvariant();
        if (mode is not ("hans" or "hant" or "markdown")) throw new Refusal("bad_input", "script");

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            var book = LoadBookRequired(index, bookId);
            var note = book.Notes.FirstOrDefault(n => n.Id == noteId) ?? throw new Refusal("not_found");
            var currentDigest = NoteDigest(book.Id, note);
            if (note.Suban == null)
            {
                return Wire(new
                {
                    revision = index.Revision,
                    hasResult = false,
                    stale = false,
                    currentDigest
                });
            }

            var suban = note.Suban;
            var stale = !string.Equals(suban.NoteDigest, currentDigest, StringComparison.Ordinal);
            var fullText = mode switch
            {
                "hant" => string.IsNullOrEmpty(suban.HtmlHant) ? (suban.HtmlHans ?? "") : suban.HtmlHant,
                "markdown" => suban.SubanMarkdown ?? "",
                _ => suban.HtmlHans ?? ""
            };

            if (from > 0)
            {
                var (chunk, next) = Piece(fullText, from, TextRoom);
                return Wire(new
                {
                    revision = index.Revision,
                    hasResult = true,
                    stale,
                    currentDigest,
                    noteDigest = suban.NoteDigest,
                    html = mode == "markdown" ? null : chunk,
                    markdown = mode == "markdown" ? chunk : null,
                    next,
                    totalLength = fullText.Length
                });
            }

            var metaOverhead = Utf8WireBytes(new
            {
                revision = index.Revision,
                hasResult = true,
                stale,
                currentDigest,
                noteDigest = suban.NoteDigest,
                agentId = suban.AgentId,
                agentLabel = suban.AgentLabel,
                profile = suban.Profile,
                profileLabel = suban.ProfileLabel,
                bodyClass = suban.BodyClass,
                sourceChars = suban.SourceChars,
                renderedChars = suban.RenderedChars,
                exactTextPreserved = suban.ExactTextPreserved,
                features = suban.Features ?? [],
                typesetAt = suban.TypesetAt,
                totalLength = fullText.Length
            });
            var budget = Math.Max(1024, Math.Min(TextRoom, 56 * 1024 - metaOverhead));
            var (firstChunk, firstNext) = Piece(fullText, 0, budget);
            return Wire(new
            {
                revision = index.Revision,
                hasResult = true,
                stale,
                currentDigest,
                noteDigest = suban.NoteDigest,
                agentId = suban.AgentId,
                agentLabel = suban.AgentLabel,
                profile = suban.Profile,
                profileLabel = suban.ProfileLabel,
                bodyClass = suban.BodyClass,
                sourceChars = suban.SourceChars,
                renderedChars = suban.RenderedChars,
                exactTextPreserved = suban.ExactTextPreserved,
                features = suban.Features ?? [],
                typesetAt = suban.TypesetAt,
                html = mode == "markdown" ? null : firstChunk,
                markdown = mode == "markdown" ? firstChunk : null,
                next = firstNext,
                totalLength = fullText.Length
            });
        }
        finally { gate.Release(); }
    }
}
