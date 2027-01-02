using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal sealed record SurfaceRequest(string Action, string? Session = null, long? AnswerSeq = null,
    string? State = null, string? Title = null, bool Confirmed = false, string? Id = null, long? Revision = null,
    string? BoardId = null, int? BoardRevision = null, string? RequestId = null,
    bool CreateBoard = false, string? BoardName = null);
internal sealed record SurfaceInfo(string Title, bool Incognito);
internal sealed record SurfaceSummary(string Id, string Title, long Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Preview = null,
    int OpenCount = 0, bool Interactive = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InstalledAppKey = null,
    bool ShouldPrompt = false, bool PackAvailable = false);
internal sealed record SurfaceDetail(string Id, string Title, long Revision, string Ui,
    int OpenCount = 0, bool Interactive = false, bool PromptDismissed = false,
    string? InstalledAppKey = null, bool ShouldPrompt = false, bool PackAvailable = false);
internal sealed record SurfacePacked(SignedBundle Package, Preview Review, string[] RemovedButtons);
internal sealed record SurfaceList(SurfaceSummary[] Items);
internal sealed record SurfaceBoard(string Id, string Name, int Revision);
internal sealed record SurfaceTargets(SurfaceBoard[] Boards);
internal sealed record SurfaceDelivery(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BoardId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Base,
    string RequestId, string Title, string Payload,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CreateBoard = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BoardName = null);
internal sealed record SurfaceDelivered(string BoardId, int Revision, string CardId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BoardName = null);

// R-104, R-111, D-150. Only the local owner UI has this route. Application pages and the Agent receive
// neither a direct worker endpoint nor a general write or packaging permission.
internal static class SurfaceRoutes
{
    private const int MaxBoardNameLength = 80;

    internal static void Map(WebApplication app, ApplicationCenter center, string home, StorageHealth health,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrow)
    {
        var store = new SurfaceStore(home, health);
        app.MapPost("/api/surfaces", async (SurfaceRequest input, HttpRequest request, CancellationToken token) =>
        {
            if (request.Headers["X-Longe-Client"] != "ui") throw new HostError("DENIED",403);
            if (input == null) throw new HostError("BAD_INPUT",400);
            try { return await Handle(input, store, center, borrow, token).ConfigureAwait(false); }
            catch (DeskError e) { throw new HostError(e.Code,e.Code == "BAD_INPUT" ? 400 : 409); }
        });
    }

    private static SurfaceSummary SummaryOf(KeptSurface item, ApplicationCenter center)
    {
        var interactive = GeneratedUiValidator.HasEditableControls(item.Ui);
        var installedKey = center.FindInstalledPackageKey(SurfaceAppPacker.PackageIdFor(item.Id));
        var packAvailable = center.CanLocalPack();
        var shouldPrompt = packAvailable &&
            SurfaceAppPolicy.ShouldPrompt(interactive, item.OpenCount, item.PromptDismissed, installedKey != null);
        return new SurfaceSummary(item.Id, item.Title, item.Revision,
            GeneratedUiValidator.Summarize(item.Ui), item.OpenCount, interactive, installedKey, shouldPrompt, packAvailable);
    }

    private static SurfaceDetail DetailOf(KeptSurface item, ApplicationCenter center)
    {
        var interactive = GeneratedUiValidator.HasEditableControls(item.Ui);
        var installedKey = center.FindInstalledPackageKey(SurfaceAppPacker.PackageIdFor(item.Id));
        // R-111. Never suggest what this profile cannot pack (e.g. a read-only profile).
        var packAvailable = center.CanLocalPack();
        var shouldPrompt = packAvailable &&
            SurfaceAppPolicy.ShouldPrompt(interactive, item.OpenCount, item.PromptDismissed, installedKey != null);
        return new SurfaceDetail(item.Id, item.Title, item.Revision, item.Ui,
            item.OpenCount, interactive, item.PromptDismissed, installedKey, shouldPrompt, packAvailable);
    }

    private static string TitleOf(string ui)
    {
        using var doc = JsonDocument.Parse(ui);
        foreach (var node in doc.RootElement.GetProperty("createSurface").GetProperty("components").EnumerateArray())
        {
            foreach (var key in new[] {"title","label","text"})
                if (node.TryGetProperty(key,out var property) && property.ValueKind == JsonValueKind.String &&
                    property.GetString()?.Trim() is {Length:>0} text && !text.Any(char.IsControl))
                    return string.Concat(text.EnumerateRunes().Take(60));
        }
        return "Agent 画的界面";
    }

    private static bool BoardId(string? id) => id is {Length:14} && id.StartsWith("b-",StringComparison.Ordinal) &&
        id.AsSpan(2).IndexOfAnyExcept("0123456789abcdef") < 0;

    internal static bool ValidBoardName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var runes = raw.Trim().EnumerateRunes().ToList();
        return runes.Count is > 0 and <= MaxBoardNameLength && !runes.Any(rune =>
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse &&
            rune.Value != 0x200D);
    }

    private static void CheckResponse(JsonElement output)
    {
        if (output.TryGetProperty("refused",out var reason) && reason.ValueKind != JsonValueKind.Null)
            throw (reason.ValueKind == JsonValueKind.String ? reason.GetString() : "") switch
            {
                "missing" or "conflict" or "stale" => new HostError("STALE"),
                "too_many" or "too_large" or "full" => new HostError("CAPTURE_TOO_LARGE",400),
                "bad_name" or "bad_input" or "bad_surface" => new HostError("BAD_INPUT",400),
                "denied" => new HostError("DENIED",403),
                "storage" or "unreadable" => new HostError("READ_ONLY"),
                _ => new HostError("PROVIDER_FAILED",502)
            };
    }

    internal static async Task<IResult> Handle(SurfaceRequest input, SurfaceStore store, ApplicationCenter center,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrow, CancellationToken token)
    {
        var types = HostJsonContext.Strict;
        token.ThrowIfCancellationRequested();
        switch (input.Action)
        {
            case "list": return Results.Json(new SurfaceList(store.ListRecords().Select(x => SummaryOf(x, center)).ToArray()), types.SurfaceList);
            case "read": return Results.Json(DetailOf(store.ReadRecord(input.Id), center), types.SurfaceDetail);
            case "open": return Results.Json(DetailOf(store.OpenRecord(input.Id), center), types.SurfaceDetail);
            case "dismissPrompt": return Results.Json(SummaryOf(store.DismissPromptRecord(input), center), types.SurfaceSummary);
            case "pack":
            {
                var item = store.ReadRecord(input.Id);
                if (input.Revision != null && item.Revision != input.Revision) throw new HostError("STALE");
                var interactive = GeneratedUiValidator.HasEditableControls(item.Ui);
                var packAvailable = center.CanLocalPack();
                if (!SurfaceAppPolicy.CanPack(true, true, interactive, store.Writable, packAvailable))
                {
                    if (!interactive) throw new HostError("BAD_INPUT",400);
                    if (!store.Writable) throw new HostError("STORAGE_PAUSED");
                    throw new HostError("READ_ONLY");
                }
                if (input.Title != null && !SurfaceStore.ValidTitle(input.Title))
                    throw new HostError("BAD_INPUT",400);
                var built = SurfaceAppPacker.Build(item, input.Title, input.State);
                var packed = center.PackLocalSnapshot(built.Snapshot);
                return Results.Json(new SurfacePacked(packed.Package, packed.Preview, built.RemovedButtons), types.SurfacePacked);
            }
            case "save": case "remove": return Results.Json(SummaryOf(store.UpdateRecord(input), center), types.SurfaceSummary);
            case "boards":
                using (var empty = JsonDocument.Parse("{}"))
                {
                    var reply = await center.SurfaceBoardAsync(null,null,false,empty.RootElement,token).ConfigureAwait(false);
                    CheckResponse(reply);
                    if (!reply.TryGetProperty("boards",out var list)) throw new HostError("PROVIDER_FAILED",502);
                    var boards = list.Deserialize(types.SurfaceBoardArray);
                    if (boards == null || boards.Any(b => b == null || !BoardId(b.Id) || b.Revision <= 0 || string.IsNullOrWhiteSpace(b.Name)))
                        throw new HostError("PROVIDER_FAILED",502);
                    return Results.Json(new SurfaceTargets(boards),types.SurfaceTargets);
                }
            case "prepare": case "keep": case "send": break;
            default: throw new HostError("BAD_INPUT",400);
        }
        if (input.Session == null || input.AnswerSeq is not > 0 || input.State == null) throw new HostError("BAD_INPUT",400);
        if (borrow == null) throw new HostError("NO_APP",409);
        var (desk, lease) = borrow();
        using (lease)
        {
            if (desk == null) throw new HostError("NO_APP",409);
            // Re-read on commit. The prepared result is a preview, never an authorization.
            var origin = desk.SurfaceAnswer(input.Session,input.AnswerSeq.Value);
            var copy = GeneratedUiValidator.CopyWithValues(origin.Ui,input.State);
            var title = TitleOf(copy);
            token.ThrowIfCancellationRequested();
            if (input.Action == "prepare")
                return center.FromSurfaceAnswer(origin.Identity,origin.Generation,() =>
                    Results.Json(new SurfaceInfo(title,origin.Incognito),types.SurfaceInfo));
            if (!SurfaceStore.ValidRequestId(input.RequestId)) throw new HostError("BAD_INPUT",400);
            if (input.Action == "keep")
                return center.FromSurfaceAnswer(origin.Identity,origin.Generation,() =>
                    Results.Json(SummaryOf(store.KeepRecord(input,copy), center),types.SurfaceSummary));
            if (input.Title != null)
            {
                if (!SurfaceStore.ValidTitle(input.Title)) throw new HostError("BAD_INPUT",400);
                title = input.Title.Trim();
            }
            // R-104, D-150. Either an existing board (with revision) or an explicit new board name, never both or neither.
            var existingTarget = !input.CreateBoard && BoardId(input.BoardId) && input.BoardRevision > 0 &&
                string.IsNullOrEmpty(input.BoardName);
            var newBoardTarget = input.CreateBoard && string.IsNullOrEmpty(input.BoardId) &&
                input.BoardRevision == null && ValidBoardName(input.BoardName);
            var selected = existingTarget || newBoardTarget;
            store.RequireWrite(input.Confirmed, true, selected);
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(copy));
            var newBoardName = newBoardTarget ? input.BoardName!.Trim() : null;
            var request = newBoardTarget
                ? new SurfaceDelivery(null, null, input.RequestId!, title, payload, true, newBoardName)
                : new SurfaceDelivery(input.BoardId!, input.BoardRevision!.Value, input.RequestId!, title, payload);
            var output = await center.SurfaceBoardAsync(origin.Identity,origin.Generation,true,
                JsonSerializer.SerializeToElement(request,types.SurfaceDelivery),token).ConfigureAwait(false);
            CheckResponse(output);
            if (!output.TryGetProperty("boardId",out var board) || board.ValueKind != JsonValueKind.String ||
                board.GetString() is not { } deliveredBoardId || !BoardId(deliveredBoardId) ||
                (!newBoardTarget && deliveredBoardId != input.BoardId) ||
                !output.TryGetProperty("revision",out var revision) || revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt32(out var next) || next <= 0 ||
                !output.TryGetProperty("cardId",out var card) || card.ValueKind != JsonValueKind.String || card.GetString() is not {Length:>0} cardId)
                throw new HostError("PROVIDER_FAILED",502);
            return Results.Json(new SurfaceDelivered(deliveredBoardId,next,cardId,newBoardName),types.SurfaceDelivered);
        }
    }
}
