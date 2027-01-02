using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.AppWorker;
using Longe.LocalStorage;
using Longe.Skill.Library;
using Longe.Skill.Library.Local;
using Longe.Workspace;

namespace Longe.Skill.Worker;

/// <summary>
/// R-1..R-3, R-5, R-7. Answers for the library. Its own page may look around on this computer and change what is kept.
/// Wired pages may read enabled skills. Only the trusted Host proxy may request local references (R-11).
/// </summary>
internal sealed partial class SkillShelf
{
    // R-1. The skills that come with the workbench, by identifier and by the name people see. Kept in step by
    // tests/Longe.Skill.Worker.Tests.
    private static readonly string[] Bundled =
        ["longe-define-requirements","longe-find-holes","longe-verify-result","定需求","挑漏洞","做验收"];
    // An answer holds 64 KiB. Rows and pieces of text stay well below, so there is room for the rest of it.
    private const int RowRoom = 40 * 1024, TextRoom = 56 * 1024, Remembered = 16, Listed = 60;
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull
    };

    private readonly LocalSkillLibrary library;
    // The engine does one thing after the other. Looking around takes its time, and whoever is about to send a message
    // must not wait for it, so a second one does that. It changes nothing.
    private readonly LocalSkillLibrary lookout;
    private readonly SkillManagementIntent intent;
    private readonly string home;
    private readonly string[] homes;
    private readonly SemaphoreSlim changing = new(1,1);
    // What the user is looking at and has not taken in, newest last.
    private readonly List<Reading> looked = [];
    private SkillDiscoverySnapshot found = new([],[]);

    internal SkillShelf(string home)
    {
        this.home = home;
        var folder = Path.Combine(home,"library");
        library = new LocalSkillLibrary(folder);
        lookout = new LocalSkillLibrary(folder);
        intent = new SkillManagementIntent(SkillManagementChannel.AuthenticatedWeb,home);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        homes = [user,Canonical(user) ?? user];
        // R-3. Two versions and no more. Whatever goes wrong here, nothing was lost, and the next start tries again.
        _ = Task.Run(async () => { try { await library.PruneAsync(); } catch (Exception error) { Console.Error.WriteLine(error); } });
    }

    internal async Task<JsonElement> AnswerAsync(WorkerRequest request, CancellationToken stop)
    {
        var input = request.Input;
        string Text(string field) => input.GetProperty(field).GetString() ?? throw new ArgumentException(field);
        long Revision() => input.GetProperty("revision").GetInt64();
        var from = input.TryGetProperty("from",out var at) && at.ValueKind == JsonValueKind.Number ? Math.Max(at.GetInt32(),0) : 0;
        if (request.Interface != null)
            return Answer(request.Operation switch
            {
                "localList" when request.CallerTrustedProxy => await LocalListAsync(from,stop),
                "localRead" when request.CallerTrustedProxy => await LocalReadAsync(Text("id"),Text("digest"),from,stop),
                "list" => await OfferAsync(from,stop),
                "read" => await HandOverAsync(Text("id"),Text("digest"),Revision(),from,stop),
                _ => throw new InvalidOperationException(request.Operation),
            });
        try
        {
            return Answer(request.Operation switch
            {
                "summary" => Summary(await KeptAsync(stop),BundledLibrarySkills.ReadState(home)),
                "state" => await StateAsync(from,stop),
                "previewDraft" => await PreviewDraftAsync(Text("markdown"),stop),
                "importDraft" => await ChangeAsync(Revision(),state => ImportDraftAsync(state,Text("markdown"),Text("digest"),input.GetProperty("enable").GetBoolean(),stop),stop),
                "scan" => await ScanAsync(from,stop),
                "locations" => await AtLocationsAsync(() => LocationsAsync(from,stop),stop),
                "install" => await AtLocationsAsync(() => InstallAsync(Text("id"),Text("digest"),Revision(),Text("target"),Text("alias"),stop),stop),
                "uninstall" => await AtLocationsAsync(() => UninstallAsync(Text("id"),Text("digest"),stop),stop),
                "reinstall" => await AtLocationsAsync(() => ReinstallAsync(Text("id"),Text("digest"),stop),stop),
                "look" => await LookAsync(Text("path"),stop),
                "text" => await TextAsync(Text("digest"),from,stop),
                "check" => await CheckAsync(Text("id"),stop),
                "import" => await ChangeAsync(Revision(),state => ImportAsync(state,Text("source"),Text("digest"),input.GetProperty("enable").GetBoolean(),stop),stop),
                "enable" or "disable" => await SwitchWithBundledAsync(Revision(),Text("id"),request.Operation == "enable",stop),
                "update" => await ChangeAsync(Revision(),state => UpdateAsync(state,Text("id"),Text("digest"),stop),stop),
                "rollback" => await ChangeAsync(Revision(),state => RollbackAsync(state,Text("id"),stop),stop),
                "remove" or "restore" => await ChangeAsync(Revision(),state => SetAsideAsync(state,Text("id"),request.Operation == "remove",stop),stop),
                _ => throw new InvalidOperationException(request.Operation),
            });
        }
        catch (Refusal refusal) { return Answer(new { refused=refusal.Code,detail=refusal.Detail }); }
    }

    // ---- What an application that is wired to it may read (R-2, R-5, R-8) ----

    private long EffectiveRevision(SkillLibrarySnapshot state, BundledSkillStateDoc bundled) =>
        state.Revision + bundled.Revision;

    private async Task<object> OfferAsync(int from, CancellationToken stop)
    {
        var state = await library.ReadAsync(stop);
        var bundledState = BundledLibrarySkills.ReadState(home);
        var disabled = bundledState.DisabledIds.ToHashSet(StringComparer.Ordinal);
        var offered = new List<object>();
        foreach (var b in BundledLibrarySkills.All)
        {
            if (disabled.Contains(b.Id)) continue;
            offered.Add(new { id=b.Id,name=b.Name,description=Short(b.Description),version=b.Version,digest=b.Digest,others=0 });
        }
        foreach (var entry in Enabled(state))
        {
            if (await StoredAsync(entry,entry.Current,stop) is not { } reading) continue;
            offered.Add(new { id=entry.Identity,name=reading.Name,description=Short(reading.Description),version=reading.Version,digest=reading.Digest,others=reading.Files.Count });
        }
        var (skills,next) = await PageAsync(offered,from,item => ValueTask.FromResult<object?>(item));
        return new { revision=EffectiveRevision(state,bundledState),skills,next };
    }

    // R-5, R-8. The revision is compared with the one in force right now. Every change makes a new one, and none comes back.
    private async Task<object> HandOverAsync(string id, string digest, long revision, int from, CancellationToken stop)
    {
        var state = await library.ReadAsync(stop);
        var bundledState = BundledLibrarySkills.ReadState(home);
        if (EffectiveRevision(state,bundledState) != revision) return new { current=false };
        if (BundledLibrarySkills.FindById(id) is { } bundled)
        {
            if (bundled.Digest != digest || bundledState.DisabledIds.Contains(bundled.Id,StringComparer.Ordinal))
                return new { current=false };
            var (bText,bNext) = Piece(bundled.Body,from);
            return new { current=true,name=bundled.Name,version=bundled.Version,others=0,text=bText,next=bNext };
        }
        if (Enabled(state).FirstOrDefault(e => e.Identity == id && e.Current.Digest == digest) is not { } entry ||
            await StoredAsync(entry,entry.Current,stop) is not { } reading) return new { current=false };
        var (text,next) = Piece(reading.Body,from);
        return new { current=true,name=reading.Name,version=reading.Version,others=reading.Files.Count,text,next };
    }

    private static LibraryEntry[] Enabled(SkillLibrarySnapshot state)
    {
        var on = On(state);
        return state.Entries.Where(entry => !entry.Removed && on.Contains(entry.Identity)).ToArray();
    }

    private static HashSet<string> On(SkillLibrarySnapshot state) =>
        state.Activations.Where(a => a.Project == null).Select(a => a.Identity).ToHashSet(StringComparer.Ordinal);

    // ---- What its own page sees ----

    private static int Count(SkillLibrarySnapshot state) => state.Entries.Count(e => !e.Removed);

    private object Summary(SkillLibrarySnapshot state, BundledSkillStateDoc bundled) =>
        new { revision=EffectiveRevision(state,bundled),count=Count(state) };

    private async Task<object> StateAsync(int from, CancellationToken stop)
    {
        var state = await KeptAsync(stop);
        var bundledState = BundledLibrarySkills.ReadState(home);
        var disabled = bundledState.DisabledIds.ToHashSet(StringComparer.Ordinal);
        var on = On(state);
        var (skills,next) = await PageAsync(state.Entries,from,async entry =>
        {
            var current = await StoredAsync(entry,entry.Current,stop);
            var before = entry.Previous == null ? null : await StoredAsync(entry,entry.Previous,stop);
            return new
            {
                id=entry.Identity,name=current?.Name ?? before?.Name ?? Path.GetFileName(entry.Source.Location),
                description=Short(current?.Description ?? ""),version=current?.Version,digest=entry.Current.Digest,
                source=entry.Source.Location,place=Origin(entry),draft=entry.Source.Kind == SkillSourceKind.Workbench,
                acquired=entry.Current.AcquiredAt.ToUnixTimeMilliseconds(),
                others=current?.Files.Count ?? 0,enabled=on.Contains(entry.Identity),removed=entry.Removed,broken=current == null,
                previous=entry.Previous == null ? null : new { digest=entry.Previous.Digest,version=before?.Version,
                    acquired=entry.Previous.AcquiredAt.ToUnixTimeMilliseconds(),broken=before == null }
            };
        });
        var bundled = from == 0 ? BundledLibrarySkills.All.Select(b => new
        {
            id=b.Id,name=b.Name,description=Short(b.Description),version=b.Version,digest=b.Digest,
            enabled=!disabled.Contains(b.Id),bundled=true,others=0
        }).ToArray() : null;
        return new { revision=EffectiveRevision(state,bundledState),count=Count(state),skills,bundled,next };
    }

    private async Task<object> ScanAsync(int from, CancellationToken stop)
    {
        if (from == 0) found = await lookout.DiscoverAsync(stop);
        var (seen,state) = (found,await KeptAsync(stop));
        var names = await NamesAsync(state,stop);
        var checkedLocations = CheckedLocations(seen);
        var inventory = InventoryId(seen);
        List<object>? issues = null;
        if (from == 0)
        {
            issues = [];
            var issueRoom = 20 * 1024;
            foreach (var i in seen.Issues.Take(Listed))
            {
                var issue = new { place=Shown(i.Location),kind=i.Kind.ToString().ToLowerInvariant() };
                issueRoom -= JsonSize(issue) + 1;
                if (issueRoom < 0) break;
                issues.Add(issue);
            }
        }

        // R-9. A single skill can have hundreds of aliases. Count locations, not rows, so even
        // that skill can span pages. Adjacent fragments retain the same source and document id.
        var skills = new List<object>();
        var (at,room) = (0,RowRoom);
        foreach (var skill in seen.Skills)
        {
            var first = Math.Max(0,from - at);
            if (first >= skill.Installations.Count) { at += skill.Installations.Count; continue; }
            at += first;
            var name = skill.Declared ?? skill.Name;
            var known = Known(state,skill.Location);
            var places = new List<string>();
            var installations = new List<object>();
            var row = new
            {
                source=skill.Location,id=skill.Identity,documentDigest=skill.DocumentDigest,
                name=name.Length <= 256 ? name : Short(name,256),description=Short(skill.Description),known,
                taken=known == null && Taken(names,name,null) is var (code,_) ? code : null,
                tools=skill.Installations.Select(i => i.Provider).Distinct().ToArray(),places,installations
            };
            room -= JsonSize(row) + 1;
            for (var i = first; i < skill.Installations.Count; i++)
            {
                var entry = skill.Installations[i];
                var place = Shown(entry.Location);
                var location = InstallationRow(skill,entry,checkedLocations);
                room -= JsonSize(location) + JsonSize(place) + 2;
                if (room < 0)
                {
                    if (skills.Count == 0) throw new Refusal("size");
                    return new { skills,next=at,issues,inventory };
                }
                if (i == first) skills.Add(row);
                places.Add(place);
                installations.Add(location);
                at++;
            }
        }
        return new { skills,issues,inventory };
    }

    private async Task<object> LookAsync(string typed, CancellationToken stop)
    {
        var source = Canonical(Folder(typed)) ?? throw new Refusal("gone");
        var reading = await LookAtAsync(source,stop);
        var state = await KeptAsync(stop);
        var known = Known(state,source);
        var taken = known == null ? Taken(await NamesAsync(state,stop),reading.Name,null) : null;
        return new
        {
            source,place=Shown(source),documentDigest=reading.DocumentDigest,name=reading.Name,description=Short(reading.Description,2000),version=reading.Version,digest=reading.Digest,
            others=reading.Files.Count,size=reading.Bytes,known,taken=taken?.Code,detail=taken?.Detail
        };
    }

    private async Task<object> TextAsync(string digest, int from, CancellationToken stop)
    {
        if (BundledLibrarySkills.FindByDigest(digest) is { } bundled)
        {
            var (bText,bNext) = Piece(bundled.FullText,from);
            return new { text=bText,next=bNext };
        }
        Reading? reading;
        lock (looked) reading = looked.LastOrDefault(r => r.Digest == digest);
        if (reading == null)
            foreach (var entry in (await KeptAsync(stop)).Entries)
                foreach (var version in new[] { entry.Current,entry.Previous })
                    if (reading == null && version?.Digest == digest) reading = await StoredAsync(entry,version,stop);
        if (reading == null) throw new Refusal("changed");
        var (text,next) = Piece(reading.Text,from);
        return new { text,next };
    }

    private async Task<object> CheckAsync(string id, CancellationToken stop)
    {
        var entry = Entry(await KeptAsync(stop),id);
        if (entry.Source.Kind == SkillSourceKind.Workbench) throw new Refusal("draft");
        var there = await LookAtAsync(entry.Source.Location,stop);
        var here = await StoredAsync(entry,entry.Current,stop);
        // A damaged one cannot be compared. It can only be taken again.
        var (was,now) = (here?.Files ?? there.Files,there.Files);
        string[] added = [..now.Keys.Except(was.Keys)],gone = [..was.Keys.Except(now.Keys)],
            changed = [..now.Where(f => was.TryGetValue(f.Key,out var before) && before != f.Value).Select(f => f.Key)];
        return new
        {
            digest=there.Digest,name=there.Name,version=there.Version,others=now.Count,
            added=added.Take(Listed).ToArray(),removed=gone.Take(Listed).ToArray(),changed=changed.Take(Listed).ToArray(),
            more=Math.Max(added.Length - Listed,0) + Math.Max(gone.Length - Listed,0) + Math.Max(changed.Length - Listed,0)
        };
    }

    // ---- What only its own page can do ----

    // One change at a time, and only by someone who saw how things are. What the engine still refuses after that is a
    // folder that changed in the meantime.
    private async Task<object> ChangeAsync(long revision, Func<SkillLibrarySnapshot,Task<SkillLibrarySnapshot>> change, CancellationToken stop)
    {
        await changing.WaitAsync(stop);
        try
        {
            var state = await KeptAsync(stop);
            var bundledState = BundledLibrarySkills.ReadState(home);
            if (EffectiveRevision(state,bundledState) != revision) throw new Refusal("stale");
            return Summary(await change(state),bundledState);
        }
        catch (SkillLibraryConflictException) { throw new Refusal("changed"); }
        finally { changing.Release(); }
    }

    private async Task<object> SwitchWithBundledAsync(long revision, string id, bool on, CancellationToken stop)
    {
        if (BundledLibrarySkills.FindById(id) == null)
            return await ChangeAsync(revision,state => SwitchAsync(state,id,on,stop),stop);
        await changing.WaitAsync(stop);
        try
        {
            var state = await KeptAsync(stop);
            var bundledState = BundledLibrarySkills.ReadState(home);
            if (EffectiveRevision(state,bundledState) != revision) throw new Refusal("stale");
            var nextBundled = BundledLibrarySkills.SaveToggle(home,bundledState,id,on);
            return Summary(state,nextBundled);
        }
        finally { changing.Release(); }
    }

    private async Task<SkillLibrarySnapshot> ImportAsync(SkillLibrarySnapshot state, string source, string digest, bool enable, CancellationToken stop)
    {
        if (Known(state,source) is { } known) throw new Refusal(known);
        var reading = await LookAtAsync(source,stop);
        if (reading.Digest != digest) throw new Refusal("changed");
        await FreeAsync(state,reading.Name,null,stop);
        // The engine wants a short plain name of its own to enable by. Nobody sees it.
        return await library.AddAsync(new SkillSource(SkillSourceKind.Local,source),Guid.NewGuid().ToString("N"),digest,enable,state.Revision,intent,stop);
    }

    private async Task<SkillLibrarySnapshot> SwitchAsync(SkillLibrarySnapshot state, string id, bool on, CancellationToken stop)
    {
        var entry = Entry(state,id);
        if (!on) return await library.DisableAsync(entry.Name,userLevel:true,state.Revision,intent,stop);
        if (await StoredAsync(entry,entry.Current,stop) == null) throw new Refusal("broken");
        return await library.EnableAsync(id,entry.Name,userLevel:true,state.Revision,intent,stop);
    }

    private async Task<SkillLibrarySnapshot> UpdateAsync(SkillLibrarySnapshot state, string id, string digest, CancellationToken stop)
    {
        var entry = Entry(state,id);
        if (entry.Source.Kind == SkillSourceKind.Workbench) throw new Refusal("draft");
        var reading = await LookAtAsync(entry.Source.Location,stop);
        if (reading.Digest != digest) throw new Refusal("changed");
        await FreeAsync(state,reading.Name,id,stop);
        return await library.UpdateAsync(id,digest,state.Revision,intent,stop);
    }

    private async Task<SkillLibrarySnapshot> RollbackAsync(SkillLibrarySnapshot state, string id, CancellationToken stop)
    {
        var entry = Entry(state,id);
        if (entry.Previous == null) throw new Refusal("changed");
        var before = await StoredAsync(entry,entry.Previous,stop) ?? throw new Refusal("broken");
        await FreeAsync(state,before.Name,id,stop);
        return await library.RollbackAsync(id,state.Revision,intent,stop);
    }

    private async Task<SkillLibrarySnapshot> SetAsideAsync(SkillLibrarySnapshot state, string id, bool away, CancellationToken stop)
    {
        var entry = Entry(state,id);
        if (!away && await StoredAsync(entry,entry.Current,stop) is { } reading) await FreeAsync(state,reading.Name,id,stop);
        return await library.SetRemovedAsync(id,away,state.Revision,intent,stop);
    }

    // ---- Names, folders and what is stored ----

    // R-3. A list that cannot be read is never taken for an empty one.
    private async Task<SkillLibrarySnapshot> KeptAsync(CancellationToken stop)
    {
        try { return await library.ReadAsync(stop); }
        catch (InvalidDataException) { throw new Refusal("registry"); }
    }

    private static LibraryEntry Entry(SkillLibrarySnapshot state, string id) =>
        state.Entries.FirstOrDefault(entry => entry.Identity == id) ?? throw new Refusal("stale");

    /// <summary>One version as it came in. Null when what is stored is not that any more.</summary>
    private async Task<Reading?> StoredAsync(LibraryEntry entry, SkillRevision version, CancellationToken stop)
    {
        // A-17, A-21. The registry revision cannot vouch for the bytes on disk. Capture and verify
        // the complete folder at each disclosure, including files that will never reach the model.
        try { return Reading.Of(await library.ReadContentAsync(entry.Identity,version.Digest,stop)); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        // It was replaced between the list and this. Whoever asked holds an old list.
        catch (SkillLibraryConflictException) { return null; }
    }

    private async Task<Reading> LookAtAsync(string folder, CancellationToken stop)
    {
        var reading = await Reading.LookAsync(folder,stop);
        lock (looked)
        {
            looked.RemoveAll(r => r.Digest == reading.Digest);
            looked.Add(reading);
            if (looked.Count > Remembered) looked.RemoveAt(0);
        }
        return reading;
    }

    private async Task<(string Id,string Name,string Place)[]> NamesAsync(SkillLibrarySnapshot state, CancellationToken stop)
    {
        var names = new List<(string,string,string)>();
        foreach (var entry in state.Entries.Where(e => !e.Removed))
            if (await StoredAsync(entry,entry.Current,stop) is { } reading) names.Add((entry.Identity,reading.Name,Origin(entry)));
        return [..names];
    }

    // R-1, R-3, R-8. Upper and lower case do not make a different name.
    private static (string Code,string? Detail)? Taken((string Id,string Name,string Place)[] names, string name, string? except)
    {
        if (Bundled.Contains(name,StringComparer.OrdinalIgnoreCase) ||
            BundledLibrarySkills.ReservedNames.Contains(name,StringComparer.OrdinalIgnoreCase)) return ("bundled",null);
        var other = names.FirstOrDefault(n => n.Id != except && n.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
        return other.Id == null ? null : ("taken",other.Place);
    }

    private async Task FreeAsync(SkillLibrarySnapshot state, string name, string? except, CancellationToken stop)
    {
        if (Taken(await NamesAsync(state,stop),name,except) is var (code,detail)) throw new Refusal(code,detail);
    }

    private static string? Known(SkillLibrarySnapshot state, string source) =>
        state.Entries.FirstOrDefault(entry => entry.Source.Location == source) is { } entry ? entry.Removed ? "removed" : "known" : null;

    // What people paste: with quotes around it, as an address, starting at their own folder, or the document itself.
    private string Folder(string typed)
    {
        var path = typed.Trim();
        if (path.Length > 1 && path[0] is '"' or '\'' && path[^1] == path[0]) path = path[1..^1];
        if (path.StartsWith("file:",StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path,UriKind.Absolute,out var address)) path = address.LocalPath;
        if (path == "~" || path.StartsWith("~/",StringComparison.Ordinal)) path = homes[0] + path[1..];
        return Path.GetFileName(path) == Reading.Document ? Path.GetDirectoryName(path)! : path;
    }

    private static string? Canonical(string path)
    {
        try { return WorkspacePaths.CanonicalizeDirectory(path); }
        catch (Exception error) when (error is WorkspaceException or ArgumentException) { return null; }
    }

    private string Origin(LibraryEntry entry) => entry.Source.Kind == SkillSourceKind.Workbench ? "工作台创建" : Shown(entry.Source.Location);

    private string Shown(string path) => homes.FirstOrDefault(home => path.StartsWith(home + Path.DirectorySeparatorChar,StringComparison.Ordinal)) is { } home ?
        "~" + path[home.Length..] : path;

    private static string Short(string text, int most = 300)
    {
        var line = string.Join(' ',text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= most) return line;
        return line[..(char.IsHighSurrogate(line[most - 1]) ? most - 1 : most)] + "…";
    }

    // ---- Answers of at most 64 KiB (host R-36) ----

    private static JsonElement Answer(object value) => JsonSerializer.SerializeToElement(value,value.GetType(),Json);

    private static int JsonSize(object value) => JsonSerializer.SerializeToUtf8Bytes(value,value.GetType(),Json).Length;

    /// <summary>Rows from here on, as many as fit, and where to go on. Null rows are left out.</summary>
    private static async Task<(object[] Rows,int? Next)> PageAsync<T>(IReadOnlyList<T> items, int from, Func<T,ValueTask<object?>> show)
    {
        var (rows,room) = (new List<object>(),RowRoom);
        for (var i = from; i < items.Count; i++)
        {
            if (await show(items[i]) is not { } row) continue;
            room -= JsonSize(row) + 1;
            if (room < 0 && rows.Count > 0) return ([..rows],i);
            rows.Add(row);
        }
        return ([..rows],null);
    }

    /// <summary>The text from here on, as much as fits. What JSON has to escape takes more room than it shows.</summary>
    private static (string Text,int? Next) Piece(string text, int from)
    {
        from = Math.Min(from,text.Length);
        var (at,room) = (from,TextRoom);
        for (; at < text.Length; at++)
        {
            room -= text[at] switch
            {
                '"' or '\\' or '\n' or '\r' or '\t' or '\b' or '\f' => 2,
                < ' ' => 6,
                < (char)0x80 => 1,
                < (char)0x800 => 2,
                _ => 3,
            };
            if (room < 0) break;
        }
        if (at < text.Length && char.IsLowSurrogate(text[at])) at--;
        return (text[from..at],at < text.Length ? at : null);
    }
}
