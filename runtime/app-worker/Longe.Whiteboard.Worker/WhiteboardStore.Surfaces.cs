using System.Text.Json;
using Longe.Agent;
using Longe.AppWorker;

namespace Longe.Whiteboard.Worker;

internal sealed partial class WhiteboardStore
{
    // R-14, R-104, D-150. Only the Host can attach this verified workbench identity and proxy flag.
    // TransferSurface runs under the same gate as page edits and deletion.
    private object TransferSurface(WorkerRequest request)
    {
        const string caller = "ai.longe.workbench@";
        if (request.Interface != null || !request.CallerTrustedProxy || request.CallerIdentity is not { } identity ||
            !identity.StartsWith(caller, StringComparison.Ordinal) || identity.Length == caller.Length)
            throw new Refused("denied");
        if (request.Operation == "surfaceBoards")
            return new { boards = Live(files.Index).Where(b => b.Revision > 0).Select(b => new { b.Id, b.Name, b.Revision }) };

        var input = request.Input;
        var requestId = Text(input, "requestId");
        var title = Text(input, "title").Trim();
        var createBoard = Flag(input, "createBoard");
        if (requestId.Length is 0 or > 96 || requestId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) ||
            title.Length is 0 or > 512 || title.Any(char.IsControl))
            throw new Refused("bad_input");
        var ui = DecodeSurface(input);

        if (createBoard)
        {
            if (Text(input, "boardId").Length > 0 || Number(input, "base") != null)
                throw new Refused("bad_input");
            var boardName = Name(input, "boardName");
            // Deterministic id from requestId guarantees idempotent replay without creating a duplicate board.
            var newBoardId = "b-" + Digest("board", requestId)[..12];
            var newCardId = "c-" + Digest(newBoardId, requestId)[..32];
            var newReceipt = Digest(newCardId, Text(input, "title"), ui);
            if (files.Index.Boards.FirstOrDefault(b => b.Id == newBoardId) is { } existingBoard)
            {
                if (existingBoard.DeletedAt != null || existingBoard.Name != boardName) throw new Refused("conflict");
                using var existingDoc = JsonDocument.Parse(Content(existingBoard));
                foreach (var cardItem in existingDoc.RootElement.GetProperty("cards").EnumerateArray())
                {
                    if (Text(cardItem, "id") == newCardId && Text(cardItem, "kind") == "surface" &&
                        Text(cardItem, "receipt") == newReceipt)
                        return new { boardId = existingBoard.Id, revision = existingBoard.Revision, cardId = newCardId };
                }
                throw new Refused("conflict");
            }
            Room();
            var newCard = JsonSerializer.SerializeToUtf8Bytes(
                new { id = newCardId, kind = "surface", title, ui, receipt = newReceipt, x = -220, y = -208, w = 440, h = 416 }, Wire);
            var newContent = AppendCard(Blank, newCard, false);
            var now = Stamp(DateTimeOffset.Now);
            Store(new() { Id = newBoardId, Name = boardName, CreatedAt = now, UpdatedAt = now, Revision = 1, Items = 1, Surfaces = 1, Sensitivity = "public" }, newContent);
            return new { boardId = newBoardId, revision = 1, cardId = newCardId };
        }

        if (Text(input, "boardName").Length > 0 || Number(input, "base") is not > 0)
            throw new Refused("bad_input");
        var target = Live(Text(input, "boardId"));
        var current = Content(target);
        using var doc = JsonDocument.Parse(current);
        var cards = doc.RootElement.GetProperty("cards");
        // A replay must not compare mutable form values. The receipt travels with the original card,
        // never with an independent copy or the source conversation. A deleted card leaves a stale base.
        var cardId = "c-" + Digest(target.Id, requestId)[..32];
        var receipt = Digest(cardId, Text(input, "title"), ui);
        // The origin is the centre of an empty board, not the top-left corner of the viewport.
        var empty = cards.GetArrayLength() == 0;
        var x = empty ? -220 : 0;
        foreach (var existing in cards.EnumerateArray())
        {
            if (Text(existing, "id") == cardId)
            {
                if (Text(existing, "kind") != "surface" || Text(existing, "receipt") != receipt) throw new Refused("conflict");
                return new { boardId = target.Id, target.Revision, cardId };
            }
            if (Number(existing, "x") is { } left)
                x = Math.Max(x, Math.Clamp(left, -1_000_000, 1_000_000) + Math.Clamp(Number(existing, "w") ?? 264, 120, 2400) + 32);
        }
        if (Number(input, "base") != target.Revision) throw new Refused("conflict");
        if (x > 1_000_000) throw new Refused("too_large");
        var card = JsonSerializer.SerializeToUtf8Bytes(new { id = cardId, kind = "surface", title, ui, receipt, x, y = empty ? -208 : 0, w = 440, h = 416 }, Wire);
        var content = AppendCard(current, card, cards.GetArrayLength() != 0);
        Commit(target, content);
        return new { boardId = target.Id, revision = Live(target.Id).Revision, cardId };
    }

    // Keep existing board bytes intact, including fields this version of the page cannot display.
    private static byte[] AppendCard(byte[] original, byte[] card, bool separated)
    {
        int length = original.Length + card.Length + (separated ? 1 : 0);
        if (length > MaxBoardBytes) throw new Refused("too_large");
        var reader = new Utf8JsonReader(original);
        while (reader.Read())
        {
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("cards")) continue;
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) break;
            reader.Skip();
            var end = (int)reader.TokenStartIndex;
            var result = new byte[length];
            original.AsSpan(0, end).CopyTo(result);
            original.AsSpan(end).CopyTo(result.AsSpan(end + length - original.Length));
            if (separated) result[end++] = (byte)',';
            card.CopyTo(result, end);
            return result;
        }
        throw new Refused("bad_board");
    }

    // Same closed grammar at receipt and before rendering data from disk, a backup or the clipboard.
    private static string DecodeSurface(JsonElement input)
    {
        var raw = Text(input, "payload");
        if (raw.Length is 0 or > 43692) throw new Refused("bad_surface");
        try
        {
            var bytes = Convert.FromBase64String(raw);
            if (bytes.Length > 32 * 1024) throw new Refused("bad_surface");
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (GeneratedUiValidator.TryValidate(doc.RootElement, out var ui, out _)) return ui;
        }
        catch (Exception e) when (e is JsonException or FormatException) { }
        throw new Refused("bad_surface");
    }
}
