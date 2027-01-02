using System.Text.Json;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal sealed class HostLibrarySource(ApplicationCenter center,string key,long generation) : ILibrarySource
{
    public LibraryLink? Current()=>center.LibraryFor(key,generation) is { } w
        ? new(w.Provider,w.ProviderGeneration,w.Serial,w.Barrier,w.LocalAccess) : null;

    private static LibraryWire Wire(LibraryLink link)=>new(link.Provider,link.Generation,link.Serial,link.Barrier,link.LocalAccess);

    public async Task<JsonElement> ReadAsync(LibraryLink link,string operation,JsonElement input)
    {
        try { return await center.ReadLibraryAsync(key,generation,Wire(link),operation,input).ConfigureAwait(false); }
        catch (HostError e) { throw new DeskError(e.Code); }
    }

    public object AtBoundary(LibraryLink link,Func<bool,object> finish)=>
        center.AtLibraryBoundary(key,generation,Wire(link),finish);
}
