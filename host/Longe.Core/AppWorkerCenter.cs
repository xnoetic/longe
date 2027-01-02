using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Core;

// F-12, R-37..R-43. Applications that bring a worker. The worker answers for its application, is started when
// something needs it, and follows the installation record. It never changes that record.
public sealed partial class ApplicationCenter
{
    // R-67. A lock can change without advancing content revisions or restarting the app.
    // A read issued before that change must not be delivered afterwards, even if unlocked again.
    private readonly Dictionary<string, long> agentReadRevisions = new(StringComparer.Ordinal);

    public long AgentReadRevision(string appIdentity)
    {
        lock (agentAccessGate) return agentReadRevisions.GetValueOrDefault(appIdentity);
    }

    private void InvalidateAgentReads(string appIdentity)
    {
        lock (agentAccessGate) agentReadRevisions[appIdentity] = agentReadRevisions.GetValueOrDefault(appIdentity) + 1;
    }

    // The scenarios shorten these.
    internal WorkerLimits WorkerLimits { get; init; } = WorkerLimits.Default;
    internal TimeSpan RestLimit { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>R-31, R-39 (answers). With a worker, whether a page is open does not matter.</summary>
    public static bool Answers(WorkerState? worker, bool paged) => worker?.Serving ?? paged;

    private AppWorker Watch(string key, string identity, Func<HostService> record) => new(Path.Combine(directory,key),
        extensions?.Place(home,identity,Path.Combine(directory,key)) ?? Path.Combine(directory,key),
        digest => extensions?.Included.Select(p => p.Program).FirstOrDefault(p => p != null && VerifiedPackage.Hash(p) == digest),
        () => record().Programs(),WorkerLimits,error => storage?.Report(error,"applications"));

    // R-37. A worker is accepted only together with the program its signed manifest names.
    private static VerifiedPackage Complete(BundledPackage item, HostFacts facts)
    {
        var package = VerifiedPackage.Inspect(item.Bundle,item.PublicKey,Signer.Bundled,facts);
        return package.Application?.Worker is not { } worker || WorkerArchive.Read(item.Program,worker) != null ?
            package : throw new HostError("BAD_PACKAGE",400);
    }

    // R-38, R-42. After the record settled. The folder is there from the moment the application is enabled, so
    // what its owner exports is an archive even when the worker was never needed.
    private void Supervise(string key, Slot slot)
    {
        var lease = CurrentLease(key,slot,slot.Service.State());
        slot.Worker.Follow(lease?.Info.Generation ?? 0,lease?.Worker);
        slot.Worker.Settle();
        if (lease?.Worker == null || storage?.Snapshot.AdmissionPaused == true) return;
        try { slot.Worker.Furnish(); }
        catch (Exception error) when (BadFile(error)) { storage?.Report(error,"applications"); }
    }

    // R-38. The same step that accepts an operation takes the version in use out of service.
    private static void Quiesce(Slot slot)
    {
        if (slot.Service.WiringNode() is not { State:"active",Pending:false }) slot.Worker.Follow(0,null);
    }

    // R-39. The worker that answers for this generation and what its package opens. Null: a page has to.
    private (AppWorker Worker,AppLease Lease)? Worker(string key, long generation) =>
        slots.TryGetValue(key,out var slot) && slot.Worker.Current(generation) != null &&
        runtime.Lookup(key) is { Worker: not null } lease && lease.Info.Generation == generation ? (slot.Worker,lease) : null;

    /// <summary>R-39. An application's page asks its own worker. It cannot name another application, and no other
    /// application can reach these operations.</summary>
    public async Task<JsonElement> CallWorkerAsync(WiringPage page, string operation, JsonElement input)
    {
        Flight flight;
        lock (crossApp)
        {
            var user = Caller(page);
            // R-104. Only the verified Host proxy may ask for desk-to-board operations.
            if (operation is "surfaceBoards" or "receiveSurface") throw new HostError("DENIED",403);
            var structure = page.Lease.Worker?.Operations.FirstOrDefault(o => o.Name == operation) ??
                throw new HostError("INTERFACE_NOT_DECLARED");
            if (Worker(page.Key,page.Generation) is not { } own || !Answers(own.Worker.Current(page.Generation),false))
                throw new HostError("PROVIDER_STOPPED");
            var appIdentity = slots.TryGetValue(page.Key, out var ownSlot) ? ownSlot.Label.Identity : "";
            var effectiveInput = InjectGitHubWorkerPartition(appIdentity, input);
            flight = Fly(page,user.Id,null,own.Worker,null,"",structure,effectiveInput);
        }
        var changesLock = operation is "setSensitivity" ||
            operation is "saveDay" or "renameBook" or "updateManuscript" && input.TryGetProperty("sensitivity", out _);
        if (!changesLock) return await LandAsync(flight);
        InvalidateAgentReads(flight.User);
        try { return await LandAsync(flight); }
        finally { InvalidateAgentReads(flight.User); }
    }

    // R-36, R-40. Runs on the supervisor's own thread, holding none of its locks. A call that ended earlier,
    // because its wiring or its page went away, takes nothing from this.
    private void AnswerWorker(Flight flight, WorkerEnd end, JsonElement? output)
    {
        lock (crossApp)
        {
            libraryWrites.Remove(flight.Id);
            if (!flights.ContainsKey(flight.Id)) return;
            var reason = Why(flight);
            if (end == WorkerEnd.Dropped || end == WorkerEnd.Answered && reason != null)
            {
                End(flight,reason ?? new("provider","generation",[]));
                return;
            }
            flights.Remove(flight.Id);
            if (end == WorkerEnd.Answered && output is { } value && Shaped(value,flight.Operation.Output))
                flight.Done.TrySetResult(value);
            else flight.Done.TrySetException(end == WorkerEnd.Refused ? new HostError("PROVIDER_STOPPED") : new HostError("PROVIDER_FAILED",502));
        }
    }

    /// <summary>R-40. Only the owner's own click. One more try, and the answer says whether it came up.</summary>
    public async Task<WorkerView> RetryWorkerAsync(string key)
    {
        if (IsUnavailable) throw new HostError("READ_ONLY");
        var worker = Resolve(key).Worker;
        if (worker.View() == null) throw new HostError("NO_APP",404);
        await worker.RetryAsync();
        return worker.View() ?? throw new HostError("NO_APP",404);
    }

    // R-43. Its private folder holds something, or there is one and its page saved text to go with it.
    private static bool Keeps(Slot slot, bool saved)
    {
        if (new DirectoryInfo(slot.Worker.Home) is not { Exists:true,LinkTarget:null } folder) return false;
        try { return saved || folder.EnumerateFileSystemInfos().Any(); }
        // Nobody can look into it. The export says so, and the application stays on its owner's list.
        catch (Exception error) when (BadFile(error)) { return true; }
    }

    /// <summary>R-43. Everything the worker stored, as it is, with the saved text beside it. Never starts the
    /// worker. A running one first finishes what it has in hand and stops. <c>open</c> is called when the files
    /// are at rest, so a refusal before that is still an ordinary answer.</summary>
    public Task ExportFilesAsync(string key, Func<Stream> open, CancellationToken token = default) =>
        ExportFilesAsync(key,() => Task.FromResult(open()),token);

    /// <summary>R-43. Async <c>open</c> overload so the HTTP endpoint can flush response headers as soon as
    /// packing starts. Never writes a ZIP central directory / EOCD if reading any file fails.</summary>
    public async Task ExportFilesAsync(string key, Func<Task<Stream>> open, CancellationToken token = default)
    {
        var slot = Resolve(key);
        var draft = slot.Service.Export();
        if (!Keeps(slot,draft.Revision > 0)) throw new HostError("NO_DATA",404);
        await slot.Exporting.WaitAsync(token);
        try
        {
            await slot.Worker.HoldAsync().WaitAsync(token);
            await using var rest = await RestAsync(slot.Worker.LockFile,token);
            var folder = slot.Worker.Home;
            if (LocalPathProbe.InspectKind(folder) != LocalPathEntryKind.Directory) throw new HostError("NO_DATA",404);
            // Enumerate before starting the stream so an unreadable private directory fails cleanly before headers go out.
            var entries = Files(folder,"files/").ToArray();
            var archive = await ZipArchive.CreateAsync(await open(),ZipArchiveMode.Create,leaveOpen:true,entryNameEncoding:null,token);
            foreach (var (path,name) in entries)
            {
                await using var source = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,64 * 1024,useAsync:true);
                var entry = archive.CreateEntry(name,CompressionLevel.Fastest);
                if (File.GetLastWriteTime(path) is { Year: >= 1980 and <= 2107 } written) entry.LastWriteTime = written;
                await using var target = await entry.OpenAsync(token);
                await source.CopyToAsync(target,token);
            }
            if (draft.Text.Length > 0)
            {
                await using var content = await archive.CreateEntry("content.txt",CompressionLevel.Fastest).OpenAsync(token);
                await content.WriteAsync(Encoding.UTF8.GetBytes(draft.Text),token);
            }
            // Write the ZIP central directory / EOCD only after every entry succeeded; on error the stream stays incomplete.
            await archive.DisposeAsync();
        }
        finally
        {
            slot.Worker.Release();
            slot.Exporting.Release();
        }
    }

    // A worker left behind by a Longe that was killed may still be writing. It holds this lock until it is gone.
    private async Task<FileStream> RestAsync(string path, CancellationToken token)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try { return DevelopmentProfile.Hold(path); }
            catch (IOException) when (waited.Elapsed < RestLimit) { }
            catch (IOException) { throw new HostError("UNAVAILABLE",503); }
            await Task.Delay(50,token);
        }
    }

    // Links and special files are neither followed nor packed.
    private static IEnumerable<(string Path,string Name)> Files(string folder, string prefix)
    {
        foreach (var path in Directory.GetFileSystemEntries(folder).Order(StringComparer.Ordinal))
        {
            var name = prefix + Path.GetFileName(path);
            switch (LocalPathProbe.InspectKind(path))
            {
                case LocalPathEntryKind.RegularFile:
                    yield return (path,name);
                    break;
                case LocalPathEntryKind.Directory:
                    foreach (var inner in Files(path,name + "/")) yield return inner;
                    break;
            }
        }
    }
}
