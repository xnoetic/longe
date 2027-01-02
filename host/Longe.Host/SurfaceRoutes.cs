using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal sealed record SurfaceRequest(string Action, string? Session = null, long? AnswerSeq = null,
    string? State = null, string? Title = null, bool Confirmed = false, string? Id = null, long? Revision = null,
    string? BoardId = null, int? BoardRevision = null, string? RequestId = null);
internal sealed record SurfaceInfo(string Title, bool Incognito);
internal sealed record SurfaceSummary(string Id, string Title, long Revision);
internal sealed record SurfaceDetail(string Id, string Title, long Revision, string Ui,
    int OpenCount = 0, bool Interactive = false, bool PromptDismissed = false,
    string? InstalledAppKey = null, bool ShouldPrompt = false, bool PackAvailable = false);
internal sealed record SurfacePacked(SignedBundle Package, Preview Review, string[] RemovedButtons);
internal sealed record SurfaceList(SurfaceSummary[] Items);
internal sealed record SurfaceBoard(string Id, string Name, int Revision);
internal sealed record SurfaceTargets(SurfaceBoard[] Boards);
internal sealed record SurfaceDelivery(string BoardId, int Base, string RequestId, string Title, string Payload);
internal sealed record SurfaceDelivered(string BoardId, int Revision, string CardId);

// R-104, R-111. Only the local owner UI has this route. Application pages and the Agent receive
// neither a direct worker endpoint nor a general write or packaging permission.
internal static class SurfaceRoutes
{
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

    private static SurfaceDetail DetailOf(KeptSurface item, ApplicationCenter center)
    {
        var interactive = GeneratedUiValidator.HasEditableControls(item.Ui);
        var installedKey = center.FindInstalledPackageKey(SurfaceAppPacker.PackageIdFor(item.Id));
        // R-111. Never suggest what this machine would refuse: with developer mode off the reminder waits.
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

    private static void CheckResponse(JsonElement output)
    {
        if (output.TryGetProperty("refused",out var reason) && reason.ValueKind != JsonValueKind.Null)
            throw (reason.ValueKind == JsonValueKind.String ? reason.GetString() : "") switch
            {
                "missing" or "conflict" or "stale" => new HostError("STALE"),
                "too_many" or "too_large" or "full" => new HostError("CAPTURE_TOO_LARGE",400),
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
            case "list": return Results.Json(store.List(), types.SurfaceList);
            case "read": return Results.Json(DetailOf(store.ReadRecord(input.Id), center), types.SurfaceDetail);
            case "open": return Results.Json(DetailOf(store.OpenRecord(input.Id), center), types.SurfaceDetail);
            case "dismissPrompt": return Results.Json(store.DismissPrompt(input), types.SurfaceSummary);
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
                    throw new HostError("DENIED",403,new DeveloperModeRefusalDetail(false));
                }
                if (input.Title != null && !SurfaceStore.ValidTitle(input.Title))
                    throw new HostError("BAD_INPUT",400);
                var built = SurfaceAppPacker.Build(item, input.Title, input.State);
                var packed = center.PackLocalSnapshot(built.Snapshot);
                return Results.Json(new SurfacePacked(packed.Package, packed.Preview, built.RemovedButtons), types.SurfacePacked);
            }
            case "save": case "remove": return Results.Json(store.Update(input), types.SurfaceSummary);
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
                    Results.Json(store.Keep(input,copy),types.SurfaceSummary));
            if (input.Title != null)
            {
                if (!SurfaceStore.ValidTitle(input.Title)) throw new HostError("BAD_INPUT",400);
                title = input.Title.Trim();
            }
            var selected = BoardId(input.BoardId) && input.BoardRevision > 0;
            store.RequireWrite(input.Confirmed, true, selected);
            var request = new SurfaceDelivery(input.BoardId!,input.BoardRevision!.Value,input.RequestId!,title,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(copy)));
            var output = await center.SurfaceBoardAsync(origin.Identity,origin.Generation,true,
                JsonSerializer.SerializeToElement(request,types.SurfaceDelivery),token).ConfigureAwait(false);
            CheckResponse(output);
            if (!output.TryGetProperty("boardId",out var board) || board.ValueKind != JsonValueKind.String || board.GetString() != input.BoardId ||
                !output.TryGetProperty("revision",out var revision) || revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt32(out var next) || next <= 0 ||
                !output.TryGetProperty("cardId",out var card) || card.ValueKind != JsonValueKind.String || card.GetString() is not {Length:>0} cardId)
                throw new HostError("PROVIDER_FAILED",502);
            return Results.Json(new SurfaceDelivered(input.BoardId!,next,cardId),types.SurfaceDelivered);
        }
    }
}
