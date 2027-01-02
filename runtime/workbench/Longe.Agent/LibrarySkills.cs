using System.Text;
using System.Text.Json;
using Longe.Agent.Ports;
using Longe.Agent.Core.Ports;

namespace Longe.Agent;

// Only the composition root can provide this port. The model and the page never get a loader.
public sealed record LibraryLink(string Provider,long Generation,long Serial,long Barrier,bool LocalAccess=false);
public interface ILibrarySource
{
    LibraryLink? Current();
    Task<JsonElement> ReadAsync(LibraryLink link,string operation,JsonElement input);
    object AtBoundary(LibraryLink link,Func<bool,object> finish);
}

internal static class LibrarySkillRules
{
    internal static bool Admit(bool sameWire,bool sameRevision,bool currentDigest,bool issued,bool unused)=>
        sameWire && sameRevision && currentDigest && issued && unused;
    internal static bool Publish(bool sameWire,bool sameRevision,bool latest)=>sameWire && sameRevision && latest;
    // Skills R-11, Formal.LibrarySkill.deliverReference. Reading a reference never issues a SkillChoice.
    internal static bool DeliverReference(bool sameWire,bool sameDigest,bool permitted)=>permitted && sameWire && sameDigest;
}

internal sealed record LibraryOffer(string Id,string Label,string Version,string Digest,string Description,
    string Catalog,LibrarySelection Library)
{
    internal SkillChoice Choice=>new(Id,Digest,Catalog,Library);
}

public sealed partial class AgentDesk
{
    internal sealed record LibraryQuery(bool Library,string View);
    private sealed record PreparedLibrary(LibraryLink Link,string? View=null,string? Refresh=null,LibraryOffer[]? Rows=null,
        SkillChoice? Choice=null,SkillProfile? Skill=null);

    // Per-window refreshes cancel only older reads from that window. Tokens are short lived,
    // never journals, and are consumed under the same desk lock as the accepted request.
    private readonly Dictionary<string,(string Refresh,long Order)> libraryQueries=new(StringComparer.Ordinal);
    private long queryOrder;
    private readonly Dictionary<string,LibraryOffer> issuedLibrary=new(StringComparer.Ordinal);
    private readonly Queue<string> libraryOrder=new();
    private const int TicketLimit=16384, DocumentLimit=128*1024;

    public async Task<Func<object>> PrepareLibraryAsync(string operation,JsonElement input)
    {
        var result=await ReadLibraryAsync(operation,input).ConfigureAwait(false);
        return ()=>InvokePrepared(operation,input,false,result);
    }

    private async Task<PreparedLibrary?> ReadLibraryAsync(string operation,JsonElement input)
    {
        if (operation is not ("skills" or "submit") ||
            !DesktopOperationPolicy.TryMap(operation,false,out var actor,out var kind) ||
            !operationAuthorizer.IsAllowed(actor,kind)) throw new DeskError("DENIED");
        var source=binding.LibrarySource;
        if (source==null) return null;
        LibraryOffer? issued=null;
        string? view=null;
        var refresh=Wire.Id();
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            if (operation=="skills")
            {
                view=Wire.RequireId(input.Input<LibraryQuery>().View);
                // A closed window may lose its lease between the successful read and publication.
                // Retire only the oldest outstanding query and reject its delayed result below.
                if (libraryQueries.Count>=256 && !libraryQueries.ContainsKey(view))
                    libraryQueries.Remove(libraryQueries.MinBy(row=>row.Value.Order).Key);
                libraryQueries[view]=(refresh,++queryOrder);
            }
            else
            {
                var submitted=input.Input<Submission>();
                if (submitted.Skill?.Library is not { } origin || !Wire.ValidId(origin.Ticket) ||
                    !issuedLibrary.TryGetValue(origin.Ticket,out issued) || issued.Choice!=submitted.Skill)
                    return null;
            }
        }
        var prepared=false;
        try
        {
            if (source.Current() is not { } link) return null;
            var ready=view!=null
                ? new PreparedLibrary(link,view,refresh,await ReadOffers(source,link).ConfigureAwait(false))
                : new PreparedLibrary(link,Choice:issued!.Choice,Skill:await ReadSelected(source,link,issued).ConfigureAwait(false));
            prepared=true;
            return ready;
        }
        catch (Exception e) when (e is DeskError or InvalidDataException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            // Optional provider unavailable. A library choice remains in the original payload,
            // so Submit either finds the original receipt or returns STALE, never a plain task.
            return null;
        }
        finally
        {
            // At most one outstanding publication per window. Failed requests must also free their place.
            if (view!=null && !prepared)
                lock (sync) if (libraryQueries.GetValueOrDefault(view).Refresh==refresh) libraryQueries.Remove(view);
        }
    }

    private string LibraryRevision(LibraryLink link,long revision)=>Wire.Digest(new LibraryCatalogDigest(
        binding.Identity,binding.Generation,binding.PackageHash,link.Provider,link.Generation,link.Serial,revision));

    private static string Field(JsonElement item,string key)=>item.GetProperty(key).GetString() ?? throw new InvalidDataException();
    private static string Edition(JsonElement item)=>item.TryGetProperty("version",out var v) ? v.GetString() ?? "" : "";
    private static int? Next(JsonElement item,int from)
    {
        if (!item.TryGetProperty("next",out var n) || n.ValueKind==JsonValueKind.Null) return null;
        var next=n.GetInt32();
        return next>from ? next : throw new InvalidDataException();
    }

    private async Task<LibraryOffer[]> ReadOffers(ILibrarySource source,LibraryLink link)
    {
        var rows=new List<LibraryOffer>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        long? revision=null;
        var from=0;
        for (var page=0;page<TicketLimit;page++)
        {
            var reply=await source.ReadAsync(link,"list",JsonSerializer.SerializeToElement(new LibraryListRequest(from), AgentJsonContext.Strict.LibraryListRequest)).ConfigureAwait(false);
            var received=reply.GetProperty("revision").GetInt64();
            revision??=received;
            if (revision!=received || received<0) throw new InvalidDataException();
            var catalog=LibraryRevision(link,received);
            foreach (var row in reply.GetProperty("skills").EnumerateArray())
            {
                var id=Field(row,"id");
                var digest=Field(row,"digest");
                var version=Edition(row);
                if (id.Length!=64 || !id.All(char.IsAsciiHexDigit) || digest.Length!=64 ||
                    !digest.All(char.IsAsciiHexDigit) || !ids.Add(id) || rows.Count>=TicketLimit) throw new InvalidDataException();
                rows.Add(new(id,Field(row,"name"),version,digest,Field(row,"description"),catalog,
                    new(link.Provider,received,version,Wire.Id())));
            }
            if (Next(reply,from) is not { } next) return [..rows];
            from=next;
        }
        throw new InvalidDataException();
    }

    private async Task<SkillProfile> ReadSelected(ILibrarySource source,LibraryLink link,LibraryOffer offer)
    {
        var revision=offer.Library.Revision;
        if (link.Provider!=offer.Library.Provider || LibraryRevision(link,revision)!=offer.Catalog) throw new InvalidDataException();
        var body=new StringBuilder();
        var from=0;
        // The worker cuts at 56 KiB of escaped text. A maximum-sized all-escaped
        // SKILL.md fits in at most fifteen pages. Reject gaps, loops and oversized answers.
        for (var page=0;page<16;page++)
        {
            var reply=await source.ReadAsync(link,"read",JsonSerializer.SerializeToElement(
                new LibraryReadRequest(offer.Id,offer.Digest,revision,from), AgentJsonContext.Strict.LibraryReadRequest)).ConfigureAwait(false);
            if (!reply.GetProperty("current").GetBoolean() || Field(reply,"name")!=offer.Label ||
                Edition(reply)!=offer.Version) throw new InvalidDataException();
            body.Append(Field(reply,"text"));
            if (body.Length>DocumentLimit) throw new InvalidDataException();
            if (Next(reply,from) is not { } next)
            {
                var text=body.ToString();
                if (Wire.Utf8.GetByteCount(text)>DocumentLimit) throw new InvalidDataException();
                var outline=text.Split('\n').Where(line=>line.StartsWith("## ",StringComparison.Ordinal))
                    .Take(16).Select(line=>line[3..].Trim()).ToArray();
                return new(offer.Id,offer.Label,offer.Version,offer.Digest,offer.Description,[],text,outline,FromLibrary:true);
            }
            if (next!=body.Length) throw new InvalidDataException();
            from=next;
        }
        throw new InvalidDataException();
    }

    // Called under sync, after the second mount/credential check.
    private object Present(PreparedLibrary result)
    {
        var latest=result.View!=null && libraryQueries.GetValueOrDefault(result.View).Refresh==result.Refresh;
        if (latest) libraryQueries.Remove(result.View!);
        return binding.LibrarySource!.AtBoundary(result.Link,live=>
        {
            if (!LibrarySkillRules.Publish(live,result.Rows!=null,latest)) return skills.Describe();
            foreach (var row in result.Rows!)
            {
                while (libraryOrder.Count>=TicketLimit) issuedLibrary.Remove(libraryOrder.Dequeue());
                issuedLibrary.Add(row.Library.Ticket,row);
                libraryOrder.Enqueue(row.Library.Ticket);
            }
            return skills.Describe(result.Rows);
        });
    }

    private object LibrarySubmit(Submission input,bool retire,PreparedLibrary? ready,NoteProjection? notes)
    {
        if (retire || ready?.Choice?.Library is not { } claim) return Submit(input,retire,null,notes);
        return binding.LibrarySource!.AtBoundary(ready.Link,live=>
        {
            var allowed=LibrarySkillRules.Admit(live,ready.Choice.Catalog==LibraryRevision(ready.Link,claim.Revision),
                ready.Skill!=null && ready.Skill.Digest==input.Skill?.Digest,ready.Choice==input.Skill,
                issuedLibrary.TryGetValue(claim.Ticket,out var offered) && offered.Choice==ready.Choice);
            return Submit(input,false,allowed ? ready : null,notes);
        });
    }
}
