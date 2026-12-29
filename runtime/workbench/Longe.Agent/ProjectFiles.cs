using System.Runtime.InteropServices;
using System.Text;
using Longe.LocalStorage;

namespace Longe.Agent;

// Only the trusted parent receives ProjectInput. All references inside the sandbox are opaque.
internal sealed record ProjectInput(string Session,string Root,string[] Files,string? Target=null,
    string? Current=null,string? UserInstructions=null,bool Discover=false);
internal sealed record SelectedParts(string Id,int[] Parts);
internal sealed record GrantInput(string Session,string Selection,SelectedParts[] Materials,bool Write,bool External);
internal sealed record ProjectFile(string Root,string Name,string Path,string Parent,string Identity,string Digest,
    LocalPathIdentity? Entry,byte[] Bytes,long Modified,string RootIdentity)
{
    internal bool Exists=>Entry!=null;
    internal string Key=>Wire.Digest(new FileKeyPayload(Parent,System.IO.Path.GetFileName(Name).Normalize().ToUpperInvariant()));
    internal string Version=>Wire.Digest(new FileVersionPayload(RootIdentity,Parent,Identity,Digest,Modified));
    internal void Check()
    {
        if (Read(Root,Name,!Exists).Version!=Version) throw new DeskError("CHANGED");
    }

    internal static string RootPath(string input)
    {
        var path=Wire.Absolute(input);
        if (System.IO.Path.GetDirectoryName(path)==null ||
            path.Split('/').Any(p=>p is ".git" or ".ssh" or ".gnupg" or ".aws" or ".config" or ".kube"))
            throw new DeskError("BAD_PATH");
        LocalPathProbe.RequireOwnerControlledDirectoryChain(path);
        if (!LocalPathProbe.Inspect(path).IsTrustedOwnerDirectory) throw new DeskError("BAD_PATH");
        return path;
    }

    internal static string Relative(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length>512 || input.Any(char.IsControl) ||
            input.Contains('\\') || input.Contains(':') || input.Any(c=>char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format) ||
            input.Split('/').Any(s=>s.Length==0 || s.StartsWith('.') || s.Trim()!=s || s.EndsWith('.')))
            throw new DeskError("BAD_PATH");
        return input;
    }

    // A no-follow regular-file check does not exclude a hard-link alias. Ask the OS about
    // the actual open descriptor before reading bytes. Unknown platforms fail closed.
    [DllImport("libc",EntryPoint="fstat")]
    private static extern int MacStat(int fd,[Out] byte[] result);
    [DllImport("libc",EntryPoint="fstat$INODE64")]
    private static extern int Mac64Stat(int fd,[Out] byte[] result);
    [DllImport("libc",EntryPoint="statx")]
    private static extern int LinuxStat(int fd,string name,int flags,uint mask,[Out] byte[] result);
    // The number of names of the open file, or -1 when the system cannot say.
    private static long Names(FileStream stream)
    {
        var fd=stream.SafeFileHandle.DangerousGetHandle().ToInt32();
        var buf=new byte[512];
        if (OperatingSystem.IsMacOS())
        {
            var result=RuntimeInformation.ProcessArchitecture==Architecture.Arm64 ?
                MacStat(fd,buf) : Mac64Stat(fd,buf);
            if (result==0) return BitConverter.ToUInt16(buf,6);
        }
        else if (OperatingSystem.IsLinux())
        {
            const int atEmptyPath=0x1000;
            const uint statxNlink=4;
            if (LinuxStat(fd,"",atEmptyPath,statxNlink,buf)==0 && (BitConverter.ToUInt32(buf)&statxNlink)!=0)
                return BitConverter.ToUInt32(buf,16);
        }
        return -1;
    }

    internal static void RequireSingle(FileStream stream)
    {
        if (Names(stream)!=1) throw new DeskError("BAD_PATH");
    }

    // D-24. Tell a link apart before discovery reads it. Anything else still goes through Read.
    internal static bool Linked(string path)
    {
        var kind=LocalPathProbe.InspectKind(path);
        if (kind==LocalPathEntryKind.SymbolicLink) return true;
        if (kind!=LocalPathEntryKind.RegularFile) return false;
        using var handle=RegularFileReader.OpenRead(path);
        return Names(handle)>1;
    }

    internal static ProjectFile Read(string root,string relative,bool missing=false)
    {
        root=RootPath(root);
        var scope=LocalPathProbe.Inspect(root).Identity;
        var path=System.IO.Path.Combine(root,Relative(relative));
        if (System.IO.Path.GetExtension(path).ToLowerInvariant() is not (".md" or ".txt" or ".markdown"))
            throw new DeskError("NOT_TEXT");
        var parent=RootPath(System.IO.Path.GetDirectoryName(path)!);
        var dir=LocalPathProbe.Inspect(parent);
        var item=LocalPathProbe.Inspect(path);
        if (item.Kind==null && missing)
            return new(root,relative,path,dir.Identity,"","missing",null,[],0,scope);
        if (item.Kind!=LocalPathEntryKind.RegularFile) throw new DeskError("BAD_PATH");
        var entry=OwnerOnlyPath.CaptureFile(path,false);
        var time=File.GetLastWriteTimeUtc(path).Ticks;
        using var handle=RegularFileReader.OpenRead(path);
        OwnerOnlyPath.ValidateFile(handle,entry,false);
        RequireSingle(handle);
        var version=OwnerOnlyPath.CaptureContentVersion(handle);
        if (handle.Length>1_048_576) throw new DeskError("LIMIT");
        var data=new byte[(int)handle.Length];
        handle.ReadExactly(data);
        OwnerOnlyPath.ValidateFile(handle,entry,false);
        RequireSingle(handle);
        if (!version.Equals(OwnerOnlyPath.CaptureContentVersion(handle)) ||
            LocalPathProbe.Inspect(root).Identity!=scope || LocalPathProbe.Inspect(parent)!=dir || LocalPathProbe.Inspect(path)!=item ||
            File.GetLastWriteTimeUtc(path).Ticks!=time) throw new DeskError("CHANGED");
        return new(root,relative,path,dir.Identity,OwnerOnlyPath.DescribeIdentity(entry),Wire.Hash(data),entry,data,time,scope);
    }
}

internal sealed record Material(ProjectFile File,SourceStamp Source,string[] Parts)
{
    internal string Text=>string.Join("\n",Parts);
}

internal sealed record AccessGrant(string Workspace,string Revision,string Model,bool External,
    Material[] Materials,ProjectFile? Target,string? TargetId)
{
    internal static AccessGrant Empty(string workspace,string model) =>
        new(workspace,Wire.Id(),model,false,[],null,null);
    internal void Check()
    {
        foreach (var value in Materials) value.File.Check();
    }
    internal Material Read(string id)
    {
        var value=Materials.SingleOrDefault(p=>p.Source.Id==id) ?? throw new DeskError("DENIED");
        value.File.Check();
        return value;
    }
}

// Q6. Discover only when the user asks, in the two explicitly selected roots. Neither
// environment variables nor a process working directory participate in discovery.
internal sealed class ProjectSelection
{
    internal string Id { get; }=Wire.Id();
    internal required string Workspace { get; init; }
    internal required string Session { get; init; }
    internal required string Model { get; init; }
    internal required string Root { get; init; }
    internal required Material[] Materials { get; init; }
    internal required string[] Skipped { get; init; }
    internal required ProjectFile? Target { get; init; }
    internal required DateTimeOffset Until { get; init; }
    private static readonly string[] Instructions=["AGENTS.md","CLAUDE.md","AGENTS.local.md","CLAUDE.local.md"];

    internal object Review()=>new ProjectSelectionReviewView(
        Id,Root,Model,Until,Target?.Name,Target?.Exists,
        Materials.Select(m=>new SelectionSourceView(m.Source,m.Parts)).ToArray(),Skipped);

    private static string Decode(byte[] bytes)
    {
        string text;
        try { text=Wire.Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new DeskError("NOT_TEXT"); }
        if (text.Any(ch=>char.IsControl(ch) && ch is not ('\r' or '\t' or '\n')))
            throw new DeskError("NOT_TEXT");
        return text.TrimStart('\ufeff');
    }

    private static Material Item(ProjectFile file,string name,bool instruction,ref int budget)
    {
        var body=Decode(file.Bytes);
        var clipped=false;
        if (Wire.Utf8.GetByteCount(body)>budget)
        {
            if (!instruction) throw new DeskError("LIMIT");
            int used=0, size=0;
            foreach (var rune in body.EnumerateRunes())
            {
                if (size+rune.Utf8SequenceLength>budget) break;
                size+=rune.Utf8SequenceLength;
                used+=rune.Utf16SequenceLength;
            }
            body=body[..used];
            clipped=true;
        }
        budget-=Wire.Utf8.GetByteCount(body);
        var lines=body.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n');
        if (lines.Length>2048) throw new DeskError("LIMIT");
        return new(file,new(Wire.Id(),name,file.Digest,instruction,clipped),lines);
    }

    private static void Discover(List<Material> collected,List<string> skipped,string root,string? current,string label)
    {
        var chain=new List<string>{""};
        if (!string.IsNullOrEmpty(current))
        {
            foreach (var segment in ProjectFile.Relative(current).Split('/'))
            {
                if (chain.Count>24) throw new DeskError("LIMIT");
                var next=Path.Combine(chain[^1],segment);
                ProjectFile.RootPath(Path.Combine(root,next));
                chain.Add(next);
                if (LocalPathProbe.InspectKind(Path.Combine(root,next,".git"))!=null) chain=[next];
            }
        }
        var left=65_536;
        foreach (var folder in chain)
        {
            HashSet<string> seen=new(StringComparer.Ordinal);
            foreach (var file in Instructions)
            {
                var relative=Path.Combine(folder,file);
                var path=Path.Combine(root,relative);
                if (LocalPathProbe.InspectKind(path)==null) continue;
                // D-24. Never follow or read a linked instruction file. Name it in the preview instead.
                if (ProjectFile.Linked(path))
                {
                    skipped.Add(label+relative);
                    continue;
                }
                var candidate=ProjectFile.Read(root,relative);
                if (!seen.Add(candidate.Digest)) continue;
                if (left==0) throw new DeskError("INSTRUCTIONS_LIMIT");
                collected.Add(Item(candidate,label+relative,true,ref left));
                if (collected.Count>32) throw new DeskError("LIMIT");
            }
        }
    }

    internal static ProjectSelection Prepare(ProjectInput input,string model,string workspace,DateTimeOffset now)
    {
        var root=ProjectFile.RootPath(input.Root);
        var scope=Wire.Digest(new WorkspaceScopePayload(root,LocalPathProbe.Inspect(root).Identity));
        if (workspace.Length>0 && workspace!=scope) throw new DeskError("WORKSPACE");
        if (input.Files==null || input.Files.Length>16) throw new DeskError("LIMIT");
        List<Material> items=[];
        List<string> skipped=[];
        if (!string.IsNullOrEmpty(input.UserInstructions))
            Discover(items,skipped,ProjectFile.RootPath(input.UserInstructions),null,"用户 / ");
        if (input.Discover) Discover(items,skipped,root,input.Current,"项目 / ");
        int allowance=128*1024;
        foreach (var name in input.Files)
        {
            var file=ProjectFile.Read(root,name);
            if (items.Any(i=>i.File.Identity==file.Identity)) continue;
            items.Add(Item(file,name,false,ref allowance));
        }
        var target=string.IsNullOrWhiteSpace(input.Target) ? null : ProjectFile.Read(root,input.Target,true);
        if (target!=null && Instructions.Contains(Path.GetFileName(target.Name),StringComparer.OrdinalIgnoreCase))
            throw new DeskError("BAD_PATH");
        if (target!=null && target.Exists) _=Decode(target.Bytes);
        return new() { Root=root,Workspace=scope,Session=Wire.RequireId(input.Session),Model=model,
            Materials=items.ToArray(),Skipped=skipped.ToArray(),Target=target,Until=now.AddMinutes(10) };
    }

    internal AccessGrant Accept(GrantInput input,string current,DateTimeOffset now)
    {
        if (input.Session!=Session || input.Selection!=Id || current!=Model || now>=Until ||
            input.Materials==null || input.Materials.Length>Materials.Length ||
            input.Materials.Any(m=>m==null) || input.Materials.Select(m=>m.Id).Distinct().Count()!=input.Materials.Length)
            throw new DeskError("STALE");
        List<Material> allowed=[];
        foreach (var row in input.Materials)
        {
            var item=Materials.SingleOrDefault(m=>m.Source.Id==row.Id) ?? throw new DeskError("DENIED");
            if (row.Parts==null || row.Parts.Length==0 || row.Parts.Length>item.Parts.Length ||
                !row.Parts.SequenceEqual(row.Parts.Distinct().Order()) ||
                row.Parts.Any(n=>n<0 || n>=item.Parts.Length)) throw new DeskError("BAD_INPUT");
            item.File.Check();
            allowed.Add(item with {Parts=row.Parts.Select(n=>item.Parts[n]).ToArray()});
        }
        if (input.Write && Target==null) throw new DeskError("TARGET");
        if (input.Write) Target!.Check();
        return new(Workspace,Wire.Id(),Model,input.External,allowed.ToArray(),
            input.Write ? Target : null,input.Write ? Wire.Id() : null);
    }
}
