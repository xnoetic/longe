using System.Text.Json;

namespace Longe.Core;

public sealed record LibraryWire(string Provider, long ProviderGeneration, long Serial, long Barrier, bool LocalAccess=false);

public sealed partial class ApplicationCenter
{
    public const string LibraryInterface = "ai.longe.skills.library@1";
    private readonly HashSet<long> libraryWrites = [];
    private long libraryBarrier;

    // R-2, R-5. Only the actual signed pair from the distribution. The default plan identifies the pair,
    // never supplies consent. Disconnecting it and explicitly reconnecting it mints a different serial.
    private (LibraryWire Wire, WiringCall Call, AppWorker Worker, AppLease Lease)? Library(string key, long generation)
    {
        if (unavailable || wiring == null || extensions == null || libraryWrites.Count != 0 ||
            !slots.TryGetValue(key,out var slot) || runtime.Lookup(key)?.Info.Generation != generation) return null;
        var user = slot.Service.WiringNode() with { Serving = true };
        if (user.Generation != generation) return null;
        var pair = extensions.DefaultWirings.FirstOrDefault(x => x.User == user.Id && x.Interface == LibraryInterface);
        if (pair == null || wiring.Consents.FirstOrDefault(c => c.Link == pair) is not { } consent ||
            !consent.Scope.Contains("list") || !consent.Scope.Contains("read")) return null;
        var provider = Side(pair.Provider,provider:true);
        if (Wiring.Begin(user,provider,wiring,consent) is not { } call ||
            Worker(Key(provider.Id),provider.Generation) is not { } target) return null;
        // Skills R-11. A pre-existing list/read consent never authorizes scanning local directories.
        var use = user.Use(LibraryInterface)!;
        var offer = target.Lease.Provides.FirstOrDefault(x => x.Interface == LibraryInterface);
        bool CanRead(string operation) => consent.Scope.Contains(operation) && use.Scope.Contains(operation) &&
            offer?.Operations.Any(x => x.Name == operation && x.Effect == "read") == true;
        var local = CanRead("localList") && CanRead("localRead");
        return (new(provider.Id,provider.Generation,consent.Serial,libraryBarrier,local),call,target.Worker,target.Lease);
    }

    public LibraryWire? LibraryFor(string key, long generation)
    {
        lock (crossApp) return Library(key,generation)?.Wire;
    }

    // Called under the current workbench slot, then the desk lock. No await or model call under crossApp.
    public object AtLibraryBoundary(string key, long generation, LibraryWire wire, Func<bool,object> run)
    {
        lock (crossApp) return run(Library(key,generation)?.Wire == wire);
    }

    public Task<JsonElement> ReadLibraryAsync(string key, long generation, LibraryWire wire, string operation, JsonElement input)
    {
        Flight flight;
        lock (crossApp)
        {
            var local = operation is "localList" or "localRead";
            if (operation is not ("list" or "read") && !(local && wire.LocalAccess) ||
                Library(key,generation) is not { } now ||
                now.Wire != wire || now.Lease.Provides.FirstOrDefault(x => x.Interface == LibraryInterface)?
                    .Operations.FirstOrDefault(x => x.Name == operation && x.Effect == "read") is not { } spec)
                throw new HostError("REVOKED",403);
            flight = Fly(null,now.Call.Consent.User,null,now.Worker,now.Call,LibraryInterface,spec,input,callerTrustedProxy:local);
        }
        return LandAsync(flight);
    }
}
