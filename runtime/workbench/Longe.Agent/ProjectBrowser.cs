using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// R-24. The sandboxed page asks by opaque number only. It never names a path.
internal sealed record FilesInput(string Session,string? Node=null,bool Ignored=false);
internal sealed record FindInput(string Session,string Query,int Tag=0);
internal sealed record PreviewInput(string Session,string Node);
// Ends one request with a reason the owner can read. It carries no path.
internal sealed class FolderRefusal(string reason) : Exception(reason);

// S-50, S-51. Read-only view of one chosen folder. It knows nothing about conversations or
// grants, and nothing it returns is written down. Names leave it; contents only on Preview.
internal sealed class ProjectBrowser(string root,string workspace)
{
    internal const int MaxEntries=2000,MaxVisited=50_000,MaxResults=50,MaxText=2*1024*1024,MaxImage=8*1024*1024;
    private static readonly TimeSpan MaxWalk=TimeSpan.FromMilliseconds(1500);
    // The same folders R-5 never reads from.
    private static readonly string[] Private=[".git",".ssh",".gnupg",".aws",".config",".kube"];

    internal sealed record Row(string Path,string Name,string Kind,bool Ignored=false,string? Why=null);
    internal sealed record Level(Row[] Rows,bool Truncated,int Hidden);
    internal sealed record Catalog(Row[] Rows,bool Partial);
    internal sealed record Content(string Path,long Size,string Kind,string? Reason=null,long? Limit=null,
        string? Text=null,string? Mime=null,string? Data=null);

    private static string Join(string folder,string name)=>folder.Length==0 ? name : folder+"/"+name;
    private static bool Usable(string path)=>path.Length<=512 && path.Split('/').All(part=>
        part.Length>0 && part is not ("." or "..") && part.Trim()==part &&
        !part.Any(c=>char.IsControl(c) || c is '\\' or ':' or '�' ||
            char.GetUnicodeCategory(c)==UnicodeCategory.Format));

    // Still the folder the owner chose, at the same place with the same identity.
    internal bool Present()
    {
        try
        {
            return ProjectFile.RootPath(root)==root &&
                Wire.Digest(new WorkspaceScopePayload(root,LocalPathProbe.Inspect(root).Identity))==workspace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeskError) { return false; }
    }

    // Every level is a real folder the owner controls. A link anywhere on the way refuses.
    private (string Path,LocalPathProbeResult Entry) Folder(string relative)
    {
        var path=relative.Length==0 ? root : Path.Combine(root,relative);
        if (relative.Length>0 && !Usable(relative)) throw new FolderRefusal("name");
        for (var at=relative;at.Length>0;at=Parent(at))
        {
            var kind=LocalPathProbe.InspectKind(Path.Combine(root,at));
            if (kind==null) throw new FolderRefusal("missing");
            if (kind==LocalPathEntryKind.SymbolicLink) throw new FolderRefusal("link");
            if (kind!=LocalPathEntryKind.Directory) throw new FolderRefusal("notFolder");
        }
        try { ProjectFile.RootPath(path); }
        catch (Exception e) when (e is DeskError or UnauthorizedAccessException) { throw new FolderRefusal("denied"); }
        return (path,LocalPathProbe.Inspect(path));
    }
    internal static string Parent(string relative)=>relative.LastIndexOf('/') is var at and >0 ? relative[..at] : "";

    private static List<(string Name,bool Folder,bool Link)> Names(string path,int max,out bool more)
    {
        var rows=new List<(string,bool,bool)>();
        more=false;
        foreach (var row in new FileSystemEnumerable<(string,bool,bool)>(path,
            (ref FileSystemEntry e)=>(e.FileName.ToString(),e.IsDirectory,(e.Attributes&FileAttributes.ReparsePoint)!=0),
            new EnumerationOptions {AttributesToSkip=0,IgnoreInaccessible=false}))
        {
            if (rows.Count==max) { more=true;break; }
            rows.Add(row);
        }
        return rows;
    }

    private static string? IgnoreText(string folder)
    {
        var path=Path.Combine(folder,IgnoreRules.FileName);
        try
        {
            if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.RegularFile) return null;
            using var file=RegularFileReader.OpenRead(path);
            ProjectFile.RequireSingle(file);
            if (file.Length>IgnoreRules.MaxBytes) return null;
            var data=new byte[(int)file.Length];
            file.ReadExactly(data);
            return Wire.Utf8.GetString(data).TrimStart('﻿');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DeskError or DecoderFallbackException)
        { return null; }
    }

    private static Row Describe(string folder,string path,(string Name,bool Folder,bool Link) entry,bool ignored)
    {
        var at=Join(folder,entry.Name);
        if (entry.Link) return new(at,entry.Name,"link",ignored);
        if (entry.Folder && Private.Contains(entry.Name,StringComparer.OrdinalIgnoreCase)) return new(at,entry.Name,"other",ignored,"private");
        if (!Usable(at)) return new(at,entry.Name,"other",ignored,"name");
        if (entry.Folder) return new(at,entry.Name,"folder",ignored);
        return LocalPathProbe.InspectKind(Path.Combine(path,entry.Name))==LocalPathEntryKind.RegularFile ?
            new(at,entry.Name,"file",ignored) : new(at,entry.Name,"other",ignored,"special");
    }

    internal Level List(string relative,bool showIgnored)
    {
        var rules=IgnoreRules.None;
        var inside=false;
        // Rules of the folders above apply here, and everything below an ignored folder is ignored.
        var above=relative.Length==0 ? [] : relative.Split('/');
        for (int i=0;i<above.Length;i++)
        {
            var parent=string.Join('/',above[..i]);
            rules=rules.Enter(parent,IgnoreText(Folder(parent).Path));
            inside|=rules.Hides(string.Join('/',above[..(i+1)]),above[i],true);
        }
        var before=Folder(relative);
        rules=rules.Enter(relative,IgnoreText(before.Path));
        List<(string Name,bool Folder,bool Link)> names;
        bool more;
        try { names=Names(before.Path,MaxVisited,out more); }
        catch (UnauthorizedAccessException) { throw new FolderRefusal("denied"); }
        catch (IOException) { throw new FolderRefusal("missing"); }
        int hidden=0;
        var rows=new List<((string Name,bool Folder,bool Link) Entry,bool Ignored)>();
        foreach (var entry in names)
        {
            if (entry.Name.Equals(".git",StringComparison.OrdinalIgnoreCase)) continue;
            var ignored=inside || rules.Hides(Join(relative,entry.Name),entry.Name,entry is {Folder:true,Link:false});
            if (ignored && !showIgnored) { hidden++;continue; }
            rows.Add((entry,ignored));
        }
        var shown=rows.OrderByDescending(r=>r.Entry is {Folder:true,Link:false})
            .ThenBy(r=>r.Entry.Name,StringComparer.OrdinalIgnoreCase).ThenBy(r=>r.Entry.Name,StringComparer.Ordinal)
            .Take(MaxEntries).Select(r=>Describe(relative,before.Path,r.Entry,r.Ignored)).ToArray();
        if (Folder(relative).Entry!=before.Entry) throw new FolderRefusal("changed");
        return new(shown,more || rows.Count>MaxEntries,hidden);
    }

    // Breadth first, so a very large project still offers everything near its top.
    internal Catalog Walk()
    {
        var clock=Stopwatch.StartNew();
        var rows=new List<Row>();
        var waiting=new Queue<(string Folder,IgnoreRules Rules)>([("",IgnoreRules.None)]);
        int visited=0;
        while (waiting.TryDequeue(out var next))
        {
            List<(string Name,bool Folder,bool Link)> names;
            IgnoreRules rules;
            bool more;
            try
            {
                var folder=Folder(next.Folder);
                rules=next.Rules.Enter(next.Folder,IgnoreText(folder.Path));
                names=Names(folder.Path,MaxVisited-visited,out more);
                if (Folder(next.Folder).Entry!=folder.Entry) continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FolderRefusal) { continue; }
            visited+=names.Count;
            foreach (var entry in names.OrderBy(n=>n.Name,StringComparer.Ordinal))
            {
                if (clock.Elapsed>MaxWalk) return new([..rows],true);
                if (entry.Link || entry.Folder && Private.Contains(entry.Name,StringComparer.OrdinalIgnoreCase)) continue;
                var path=Join(next.Folder,entry.Name);
                if (!Usable(path) || rules.Hides(path,entry.Name,entry.Folder)) continue;
                rows.Add(new(path,entry.Name,entry.Folder ? "folder" : "file"));
                if (entry.Folder) waiting.Enqueue((path,rules));
            }
            if (more || visited>=MaxVisited) return new([..rows],more || waiting.Count>0);
        }
        return new([..rows],false);
    }

    private static string Fold(string text)=>text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
    private static bool Dotted(string path)=>path.StartsWith('.') || path.Contains("/.",StringComparison.Ordinal);

    // The old workbench's order: exact name, start of name, inside name, inside path, letters in order.
    internal static Row[] Match(Row[] rows,string query)
    {
        while (query.StartsWith("./",StringComparison.Ordinal)) query=query[2..];
        var term=Fold(query.TrimStart('/'));
        if (term.Length==0 || term.EndsWith('/'))
        {
            var folder=term.TrimEnd('/');
            return rows.Where(r=>Fold(Parent(r.Path))==folder && (Dotted(folder) || !r.Name.StartsWith('.')))
                .OrderByDescending(r=>r.Kind=="folder").ThenBy(r=>r.Name,StringComparer.OrdinalIgnoreCase)
                .Take(MaxResults).ToArray();
        }
        int Score(Row row)
        {
            if (Dotted(row.Path) && !Dotted(term)) return 0;
            var name=Fold(row.Name);
            var path=Fold(row.Path);
            int score=name==term || path==term ? 1000 : name.StartsWith(term,StringComparison.Ordinal) ? 900 :
                name.Contains(term,StringComparison.Ordinal) ? 700 : path.Contains(term,StringComparison.Ordinal) ? 500 : 0;
            if (score==0)
            {
                int at=0;
                foreach (var c in path) if (at<term.Length && c==term[at]) at++;
                if (at<term.Length) return 0;
                score=300;
            }
            return score+(row.Kind=="folder" ? 25 : 0);
        }
        var found=rows.Select(row=>(Row:row,Score:Score(row))).Where(x=>x.Score>0).ToArray();
        // Letters merely in order are a last resort. Next to a real match they are only noise.
        if (found.Any(x=>x.Score>=500)) found=[..found.Where(x=>x.Score>=500)];
        return found.OrderByDescending(x=>x.Score).ThenBy(x=>x.Row.Path,StringComparer.Ordinal)
            .Take(MaxResults).Select(x=>x.Row).ToArray();
    }

    private static string? Image(ReadOnlySpan<byte> d)=>
        d.Length>8 && d[0]==0x89 && d[1..].StartsWith("PNG\r\n"u8) ? "image/png" :
        d.StartsWith((ReadOnlySpan<byte>)[0xff,0xd8,0xff]) ? "image/jpeg" :
        d.StartsWith("GIF87a"u8) || d.StartsWith("GIF89a"u8) ? "image/gif" :
        d.Length>12 && d.StartsWith("RIFF"u8) && d[8..].StartsWith("WEBP"u8) ? "image/webp" :
        d.Length>26 && d.StartsWith("BM"u8) && d[6..].StartsWith((ReadOnlySpan<byte>)[0,0,0,0]) ? "image/bmp" :
        d.Length>22 && d.StartsWith((ReadOnlySpan<byte>)[0,0,1,0]) ? "image/x-icon" : null;

    internal Content Open(string relative)
    {
        long size=0;
        Content Refuse(string reason,long? limit=null)=>new(relative,size,"unavailable",reason,limit);
        try
        {
            if (!Usable(relative)) return Refuse("name");
            var parent=Folder(Parent(relative));
            var path=Path.Combine(root,relative);
            var item=LocalPathProbe.Inspect(path);
            if (item.Kind==null) return Refuse("missing");
            if (item.Kind==LocalPathEntryKind.SymbolicLink) return Refuse("link");
            if (item.Kind!=LocalPathEntryKind.RegularFile) return Refuse("special");
            var entry=OwnerOnlyPath.CaptureFile(path,false);
            using var handle=RegularFileReader.OpenRead(path);
            OwnerOnlyPath.ValidateFile(handle,entry,false);
            try { ProjectFile.RequireSingle(handle); }
            catch (DeskError) { return Refuse("alias"); }
            var version=OwnerOnlyPath.CaptureContentVersion(handle);
            size=handle.Length;
            var data=new byte[(int)Math.Min(size,size>MaxImage ? 8192 : MaxImage)];
            handle.ReadExactly(data);
            OwnerOnlyPath.ValidateFile(handle,entry,false);
            if (!version.Equals(OwnerOnlyPath.CaptureContentVersion(handle)) || LocalPathProbe.Inspect(path)!=item ||
                Folder(Parent(relative)).Entry!=parent.Entry || !Present()) return Refuse("changed");
            // The bytes decide. A name cannot turn a program into a picture.
            if (Image(data) is { } mime) return size>MaxImage ? Refuse("large",MaxImage) :
                new(relative,size,"image",Mime:mime,Data:Convert.ToBase64String(data));
            if (data.AsSpan(0,Math.Min(data.Length,8192)).Contains((byte)0)) return Refuse("binary");
            if (size>MaxText) return Refuse("large",MaxText);
            string text;
            try { text=Wire.Utf8.GetString(data).TrimStart('﻿'); }
            catch (DecoderFallbackException) { return Refuse("binary"); }
            if (text.Contains('\0')) return Refuse("binary");
            if (relative.EndsWith(".svg",StringComparison.OrdinalIgnoreCase) && text.Contains("<svg",StringComparison.OrdinalIgnoreCase))
                return new(relative,size,"image",Text:text,Mime:"image/svg+xml",Data:Convert.ToBase64String(data));
            return new(relative,size,"text",Text:text);
        }
        catch (FolderRefusal e) { return Refuse(e.Message); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return Refuse("missing"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Refuse("denied"); }
    }
}

public sealed partial class AgentDesk
{
    private const int MaxNodes=100_000;
    private readonly byte[] nodeKey=RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string,(string Workspace,string Path)> nodes=new(StringComparer.Ordinal);
    private readonly object nodeGate=new();
    private (string Workspace,long At,ProjectBrowser.Catalog Files)? walked;

    private static bool Browses(string operation,bool trusted)=>(trusted,operation) is
        (false,"files") or (false,"find") or (true,"preview");

    // Disk work never holds the desk's lock, so a running task keeps its own pace.
    private JsonElement Browse(string operation,JsonElement input)
    {
        try
        {
            object payload=operation switch
            {
                "files"=>Files(input.Input<FilesInput>()),
                "find"=>Find(input.Input<FindInput>()),
                _=>Preview(input.Input<PreviewInput>())
            };
            return JsonSerializer.SerializeToElement(payload,AgentJsonContext.GetStrictTypeInfo(payload.GetType()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or NotSupportedException) { throw new DeskError("STORAGE"); }
    }

    // S-53. Either the folder chosen in this run, or why there is none.
    private (ProjectBrowser? Folder,string Workspace,string? Reason) Place(string session)
    {
        string root,workspace;
        bool tutorial;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            var s=log.Read(session);
            workspace=s.Workspace;
            tutorial=s.Tutorial;
            if (s.ReadOnly || s.Archived) return (null,workspace,"readOnly");
            if (workspace.Length==0) return (null,workspace,"unbound");
            if (!workspaces.TryGetValue((workspace,tutorial),out var known)) return (null,workspace,"closed");
            root=known.Root;
        }
        var folder=new ProjectBrowser(root,workspace);
        if (folder.Present())
        {
            lock (sync)
            {
                // D-87. Put back in its place, the bound folder opens again. A revocation meanwhile wins.
                if (closed) throw new DeskError("DENIED");
                if (!MarkWorkspacePresent(workspace,tutorial,root)) return (null,workspace,"closed");
            }
            return (folder,workspace,null);
        }
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            // Only transition an active binding to Moved; never resurrect a revoked workspace.
            if (!workspaces.TryGetValue((workspace,tutorial),out var current) || current.Root!=root)
                return (null,workspace,"closed");
            MarkWorkspaceMoved(workspace,tutorial,root);
        }
        return (null,workspace,"moved");
    }

    private string Issue(string workspace,string path)
    {
        var id=Convert.ToHexStringLower(HMACSHA256.HashData(nodeKey,Wire.Utf8.GetBytes(workspace+"\n"+path)))[..32];
        lock (nodeGate)
        {
            if (nodes.Count>=MaxNodes) nodes.Clear();
            nodes[id]=(workspace,path);
        }
        return id;
    }
    private string Resolve(string workspace,string node)
    {
        lock (nodeGate)
            return nodes.TryGetValue(Wire.RequireId(node),out var known) && known.Workspace==workspace ? known.Path :
                throw new DeskError("STALE");
    }
    private BrowserEntryView Present(string workspace,ProjectBrowser.Row row,bool trail=false)
    {
        List<string>? parents=null;
        if (trail)
        {
            parents=[];
            for (var at=ProjectBrowser.Parent(row.Path);at.Length>0;at=ProjectBrowser.Parent(at))
                parents.Insert(0,Issue(workspace,at));
        }
        return new BrowserEntryView(row.Kind is "file" or "folder" ? Issue(workspace,row.Path) : null,row.Name,row.Path,row.Kind,
            row.Ignored ? true : null,row.Why,parents?.ToArray());
    }

    private object Files(FilesInput input)
    {
        var (folder,workspace,reason)=Place(input.Session);
        if (folder==null) return new BrowserUnavailableView(reason!);
        // Reading the top level again is how the page refreshes. Search then starts afresh too.
        if (input.Node==null) lock (nodeGate) walked=null;
        var path=input.Node==null ? "" : Resolve(workspace,input.Node);
        try
        {
            var level=folder.List(path,input.Ignored);
            return new BrowserFilesView(workspace,path,level.Rows.Select(r=>Present(workspace,r)).ToArray(),level.Truncated,level.Hidden);
        }
        catch (FolderRefusal e) { return new BrowserFailureView(workspace,path,e.Message); }
    }

    private object Find(FindInput input)
    {
        var query=Wire.Plain(input.Query,160,true).Trim();
        var (folder,workspace,reason)=Place(input.Session);
        if (folder==null) return new BrowserFindUnavailableView(reason!,input.Tag);
        ProjectBrowser.Catalog? files=null;
        lock (nodeGate)
            if (walked is { } last && last.Workspace==workspace && Stopwatch.GetElapsedTime(last.At).TotalSeconds<4) files=last.Files;
        if (files==null)
        {
            files=folder.Walk();
            lock (nodeGate) walked=(workspace,Stopwatch.GetTimestamp(),files);
        }
        return new BrowserFindResultsView(workspace,ProjectBrowser.Match(files.Rows,query).Select(r=>Present(workspace,r,true)).ToArray(),
            files.Partial,input.Tag);
    }

    // Only the owner's page can ask for contents. They are returned once and never recorded.
    private object Preview(PreviewInput input)
    {
        var (folder,workspace,reason)=Place(input.Session);
        if (folder==null) return new ProjectBrowser.Content("",0,"unavailable",reason);
        return folder.Open(Resolve(workspace,input.Node));
    }
}
