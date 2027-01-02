using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal sealed record KeptSurface(
    string Id, string Title, long Revision, string Ui, string RequestId,
    int OpenCount = 0, bool PromptDismissed = false)
{
    internal SurfaceSummary Summary() => new(Id, Title, Revision);
}
internal sealed record KeptSurfaces(int Schema, KeptSurface[] Items);

// R-104, R-111, A-193..A-195, A-204..A-206. The app model, credentials and source session are not part of a desk copy.
// The Host holds the exclusive profile lease; this gate orders windows within that one writer.
internal sealed class SurfaceStore(string home, StorageHealth health)
{
    internal const string FileName = "desk-surfaces-v1.json";
    private const int MaxBytes = 16 * 1024 * 1024;
    private readonly object gate = new();

    internal static bool ValidRequestId(string? id) => id is { Length: > 0 and <= 96 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    internal static bool ValidTitle(string? title) => !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl) &&
        title.EnumerateRunes().Count() <= 60;

    internal bool Writable => !health.Snapshot.AdmissionPaused;

    internal void RequireWrite(bool confirmed, bool board = false, bool selected = false)
    {
        if (!SurfaceCopyPolicy.Allowed(true, confirmed, Writable, board, selected))
        {
            if (!confirmed) throw new HostError("CONFIRM_REQUIRED");
            if (board && !selected) throw new HostError("BAD_INPUT",400);
            throw new HostError("STORAGE_PAUSED");
        }
        health.Require(StorageWork.Change);
    }

    private KeptSurface[] Load()
    {
        try
        {
            if (!ProductionProfile.HasMarker(home, FileName)) return [];
            var record = DevelopmentProfile.Load(home,FileName,MaxBytes,HostJsonContext.Strict.KeptSurfaces);
            if (record is not { Schema:1, Items:not null }) throw new HostError("READ_ONLY");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var requests = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in record.Items)
            {
                if (item == null || !Guid.TryParseExact(item.Id,"N",out _) || !ids.Add(item.Id) ||
                    !ValidTitle(item.Title) || !ValidRequestId(item.RequestId) || !requests.Add(item.RequestId) ||
                    item.Revision is <= 0 or >= 9007199254740991L || item.OpenCount < 0 || item.Ui == null)
                    throw new HostError("READ_ONLY");
                using var doc = JsonDocument.Parse(item.Ui);
                if (!GeneratedUiValidator.TryValidate(doc.RootElement,out _,out _)) throw new HostError("READ_ONLY");
            }
            return record.Items;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        { throw new HostError("READ_ONLY"); }
    }

    private void Commit(KeptSurface[] items)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new KeptSurfaces(1,items), HostJsonContext.Strict.KeptSurfaces);
        if (bytes.Length > MaxBytes) throw new HostError("CAPTURE_TOO_LARGE",400);
        health.Require(StorageWork.Change);
        try { DevelopmentProfile.Write(home,FileName,bytes); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new HostError(health.Report(e,"applications") ? "STORAGE_PAUSED" : "READ_ONLY"); }
    }

    internal SurfaceList List()
    {
        lock (gate) return new(Load().Select(x => x.Summary()).ToArray());
    }

    internal KeptSurface[] ListRecords()
    {
        lock (gate) return Load();
    }

    internal SurfaceDetail Read(string? id)
    {
        var item = ReadRecord(id);
        return new(item.Id, item.Title, item.Revision, item.Ui, item.OpenCount,
            GeneratedUiValidator.HasEditableControls(item.Ui), item.PromptDismissed);
    }

    internal KeptSurface ReadRecord(string? id)
    {
        lock (gate) return Load().FirstOrDefault(x => x.Id == id) ?? throw new HostError("STALE");
    }

    // R-111. Only explicit opening from the desk list increments OpenCount. Revision stays unchanged
    // so an open editor in another window is not invalidated merely by reading the same kept item.
    internal KeptSurface OpenRecord(string? id)
    {
        lock (gate)
        {
            var items = Load();
            var index = Array.FindIndex(items, x => x.Id == id);
            if (index < 0) throw new HostError("STALE");
            var item = items[index];
            if (!Writable) return item;
            var nextCount = item.OpenCount < int.MaxValue ? item.OpenCount + 1 : item.OpenCount;
            var updated = item with { OpenCount = nextCount };
            items[index] = updated;
            try { Commit(items); return updated; }
            catch (HostError) { return item; }
        }
    }

    internal SurfaceSummary DismissPrompt(SurfaceRequest input) => DismissPromptRecord(input).Summary();

    internal KeptSurface DismissPromptRecord(SurfaceRequest input)
    {
        lock (gate)
        {
            RequireWrite(input.Confirmed);
            var items = Load();
            var index = Array.FindIndex(items, x => x.Id == input.Id);
            if (index < 0 || (input.Revision != null && items[index].Revision != input.Revision))
                throw new HostError("STALE");
            var item = items[index];
            if (!item.PromptDismissed)
            {
                items[index] = item with { PromptDismissed = true };
                Commit(items);
            }
            return items[index];
        }
    }

    internal SurfaceSummary Keep(SurfaceRequest input, string ui) => KeepRecord(input, ui).Summary();

    internal KeptSurface KeepRecord(SurfaceRequest input, string ui)
    {
        if (!ValidTitle(input.Title) || !ValidRequestId(input.RequestId)) throw new HostError("BAD_INPUT",400);
        lock (gate)
        {
            RequireWrite(input.Confirmed);
            var items = Load();
            var title = input.Title!.Trim();
            if (items.FirstOrDefault(x => x.RequestId == input.RequestId) is { } prior)
                return prior.Title == title && prior.Ui == ui ? prior : throw new HostError("STALE");
            var item = new KeptSurface(Guid.NewGuid().ToString("N"),title,1,ui,input.RequestId!);
            Commit([item, ..items]);
            return item;
        }
    }

    internal SurfaceSummary Update(SurfaceRequest input) => UpdateRecord(input).Summary();

    internal KeptSurface UpdateRecord(SurfaceRequest input)
    {
        lock (gate)
        {
            RequireWrite(input.Confirmed);
            var items = Load();
            var index = Array.FindIndex(items,x => x.Id == input.Id);
            if (index < 0 || items[index].Revision != input.Revision) throw new HostError("STALE");
            var item = items[index];
            if (input.Action == "remove")
            {
                Commit(items.Where(x => x.Id != input.Id).ToArray());
                return item;
            }
            if (input.Action != "save" || input.State == null) throw new HostError("BAD_INPUT",400);
            var updated = GeneratedUiValidator.CopyWithValues(item.Ui,input.State);
            items[index] = item with { Revision = item.Revision + 1, Ui = updated };
            Commit(items);
            return items[index];
        }
    }
}
