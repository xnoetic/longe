using System.Text.Json;

namespace Longe.Core;

// R-104 / S-109, S-111. This is not an Agent capability, a new wiring, or a general-purpose
// worker proxy. The Host resolves both signed identities; the caller cannot pick an application.
public sealed partial class ApplicationCenter
{
    private const string SurfaceBoardPackage = "ai.longe.whiteboard";

    private string SurfaceWorkbench(string? source, long? generation)
    {
        if (IsUnavailable) throw new HostError("READ_ONLY");
        var identity = BundledWorkbenchIdentity();
        if (identity == null || source != null && source != identity ||
            !slots.TryGetValue(Key(identity), out var slot) || slot.Label.Identity != identity)
            throw new HostError("DENIED",403);
        var node = slot.Service.WiringNode(serving:true);
        if (node.State != "active" || node.Pending || generation != null && generation != node.Generation ||
            runtime.Lookup(Key(identity))?.Info.Generation != node.Generation) throw new HostError("STALE");
        return identity;
    }

    internal T FromSurfaceAnswer<T>(string source, long generation, Func<T> act)
    {
        lock (crossApp)
        {
            _ = SurfaceWorkbench(source, generation);
            return act();
        }
    }

    internal async Task<JsonElement> SurfaceBoardAsync(string? source, long? generation, bool send,
        JsonElement input, CancellationToken token)
    {
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = send ? "receiveSurface" : "surfaceBoards";
        lock (crossApp)
        {
            token.ThrowIfCancellationRequested();
            if (send && (source == null || generation == null)) throw new HostError("DENIED",403);
            string workbench = SurfaceWorkbench(source,generation);
            var board = extensions?.Included.Select(Admitted).FirstOrDefault(p => p?.Application?.PackageId == SurfaceBoardPackage);
            if (board == null || !slots.TryGetValue(Key(board.Owner), out var slot) || slot.Label.Identity != board.Owner)
                throw new HostError("NO_APP",404);
            var node = slot.Service.WiringNode(serving:true);
            if (node.State is "removed" or "fresh") throw new HostError("NO_APP",404);
            if (node.State == "disabled") throw new HostError("DISABLED");
            if (node.State != "active" || node.Pending || Worker(Key(board.Owner), node.Generation) is not { } target ||
                !Answers(target.Worker.Current(node.Generation),false)) throw new HostError("PROVIDER_STOPPED");
            var descriptor = target.Lease.Worker?.Operations.SingleOrDefault(op => op.Name == operation);
            if (descriptor == null || descriptor.Effect != (send ? "write" : "read"))
                throw new HostError("INTERFACE_NOT_DECLARED",400);
            if (!Shaped(input,descriptor.Input) || !Written(input)) throw new HostError("BAD_INPUT",400);
            if (send) storage?.Require(StorageWork.Change);
            target.Worker.Call(null, operation, input.Clone(), WiringLimit, (end,output) =>
            {
                if (end == WorkerEnd.Answered && output is { } value && Shaped(value,descriptor.Output))
                    done.TrySetResult(value.Clone());
                else done.TrySetException(end == WorkerEnd.Refused ? new HostError("PROVIDER_STOPPED") : new HostError("PROVIDER_FAILED",502));
            }, callerIdentity:workbench, callerTrustedProxy:true);
        }
        try { return await done.Task.WaitAsync(WiringLimit,token).ConfigureAwait(false); }
        catch (TimeoutException) { throw new HostError("PROVIDER_FAILED",504); }
    }
}
