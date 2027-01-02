using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

// D-145, Shiye R-25. Host-trusted worker helpers for reading one saved Shiye note and
// persisting its locally rendered Suban typography snapshot (chunked <= 64 KiB, zero network in worker).

public sealed record BundledShiyeNoteSnapshot(
    string AppKey,
    long Generation,
    string BookId,
    string BookName,
    string NoteId,
    string Title,
    string Body,
    string Digest,
    bool IsHighlight);

internal sealed record ShiyeBookReadInput(string BookId, int From);

internal sealed record ShiyeNoteReadInput(string BookId, string NoteId, int From);

internal sealed record SaveNoteSubanChunkInput(
    string BookId,
    string NoteId,
    string Chunk,
    int Offset,
    int Total,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UploadId,
    bool Commit);

public sealed partial class ApplicationCenter
{
    private const int NoteSubanSaveChunkBudget = 40 * 1024;

    private (string AppKey, long Generation) ResolveActiveBundledShiye()
    {
        if (unavailable) throw new HostError("READ_ONLY");
        var shiyeId = BundledShiyeIdentity() ?? throw new HostError("NO_APP", 409);
        var shiyeKey = Key(shiyeId);
        if (!slots.TryGetValue(shiyeKey, out var slot))
            throw new HostError("NO_APP", 409);
        var state = slot.Service.Describe(out _);
        if (state.State != "active" || state.Pending != null)
            throw new HostError("PROVIDER_STOPPED", 409);
        var lease = CurrentLease(shiyeKey, slot, state) ?? throw new HostError("PROVIDER_STOPPED", 409);
        return (shiyeKey, lease.Info.Generation);
    }

    public async Task<BundledShiyeNoteSnapshot> ReadBundledShiyeNoteAsync(
        string bookId,
        string noteId,
        CancellationToken cancellationToken = default)
    {
        if (!ValidShiyeId(bookId) || !ValidShiyeId(noteId))
            throw new HostError("BAD_INPUT", 400);

        var (appKey, generation) = ResolveActiveBundledShiye();

        // Read book display name for Suban header eyebrow.
        var bookName = "拾页笔记";
        var bookPayload = JsonSerializer.SerializeToElement(
            new ShiyeBookReadInput(bookId, 0), CoreJsonContext.Strict.ShiyeBookReadInput);
        var bookReply = await CallHostWorkerAsync(appKey, generation, "book", bookPayload, cancellationToken)
            .ConfigureAwait(false);
        if (bookReply.TryGetProperty("refused", out var bookRef) && bookRef.ValueKind == JsonValueKind.String)
            throw MapShiyeWorkerRefusal(bookRef.GetString());
        if (bookReply.TryGetProperty("book", out var bookEl) && bookEl.ValueKind == JsonValueKind.Object &&
            bookEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(nameEl.GetString()))
        {
            bookName = nameEl.GetString()!;
        }

        // Read note body across chunks, restarting once if digest changes mid-read (R-2).
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var body = new StringBuilder();
            var from = 0;
            string? title = null;
            string? digest = null;
            var isHighlight = false;
            var changedMidRead = false;

            while (true)
            {
                var req = JsonSerializer.SerializeToElement(
                    new ShiyeNoteReadInput(bookId, noteId, from), CoreJsonContext.Strict.ShiyeNoteReadInput);
                var reply = await CallHostWorkerAsync(appKey, generation, "note", req, cancellationToken)
                    .ConfigureAwait(false);
                if (reply.TryGetProperty("refused", out var refEl) && refEl.ValueKind == JsonValueKind.String)
                    throw MapShiyeWorkerRefusal(refEl.GetString());

                var noteEl = reply.GetProperty("note");
                var partDigest = noteEl.TryGetProperty("digest", out var dEl) && dEl.ValueKind == JsonValueKind.String
                    ? dEl.GetString() ?? ""
                    : "";
                if (digest == null)
                {
                    digest = partDigest;
                    title = noteEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? tEl.GetString() ?? ""
                        : "";
                    isHighlight = noteEl.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String
                        && string.Equals(kEl.GetString(), "highlight", StringComparison.Ordinal);
                }
                else if (!string.Equals(digest, partDigest, StringComparison.Ordinal))
                {
                    changedMidRead = true;
                    break;
                }

                if (reply.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
                    body.Append(txtEl.GetString());

                if (reply.TryGetProperty("next", out var nextEl) && nextEl.ValueKind == JsonValueKind.Number && nextEl.TryGetInt32(out var next))
                    from = next;
                else
                    break;
            }

            if (!changedMidRead)
            {
                return new BundledShiyeNoteSnapshot(
                    AppKey: appKey,
                    Generation: generation,
                    BookId: bookId,
                    BookName: bookName,
                    NoteId: noteId,
                    Title: title ?? "",
                    Body: body.ToString(),
                    Digest: digest ?? "",
                    IsHighlight: isHighlight);
            }
        }

        throw new HostError("CONFLICT", 409);
    }

    public async Task<bool> SaveBundledShiyeNoteSubanAsync(
        string bookId,
        string noteId,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (!ValidShiyeId(bookId) || !ValidShiyeId(noteId) || string.IsNullOrEmpty(payloadJson))
            throw new HostError("BAD_INPUT", 400);

        var (appKey, generation) = ResolveActiveBundledShiye();
        var offset = 0;
        string? uploadId = null;

        while (true)
        {
            var (chunk, next) = SliceSubanChunk(payloadJson, offset);
            var commit = next == null;
            var req = JsonSerializer.SerializeToElement(
                new SaveNoteSubanChunkInput(bookId, noteId, chunk, offset, payloadJson.Length, uploadId, commit),
                CoreJsonContext.Strict.SaveNoteSubanChunkInput);
            var reply = await CallHostWorkerAsync(appKey, generation, "saveNoteSuban", req, cancellationToken)
                .ConfigureAwait(false);
            if (reply.TryGetProperty("refused", out var refEl) && refEl.ValueKind == JsonValueKind.String)
                throw MapShiyeWorkerRefusal(refEl.GetString());
            if (commit)
                return reply.TryGetProperty("stale", out var staleEl) && staleEl.ValueKind == JsonValueKind.True;
            uploadId = reply.GetProperty("uploadId").GetString();
            offset = next!.Value;
        }
    }

    private static bool ValidShiyeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 80) return false;
        foreach (var ch in id)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '_' and not '-') return false;
        return true;
    }

    private static HostError MapShiyeWorkerRefusal(string? code) => code switch
    {
        "not_found" => new HostError("NOT_FOUND", 404),
        "bad_id" or "bad_input" or "not_highlight" => new HostError("BAD_INPUT", 400),
        "too_large" => new HostError("SUBAN_RESULT_TOO_LARGE", 413),
        "busy" => new HostError("BUSY", 429),
        _ => new HostError("PROVIDER_FAILED", 502)
    };

    private static (string Chunk, int? Next) SliceSubanChunk(string text, int from)
    {
        from = Math.Min(Math.Max(from, 0), text.Length);
        if (from < text.Length && char.IsLowSurrogate(text[from])) from++;
        var at = from;
        var room = NoteSubanSaveChunkBudget;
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
}
