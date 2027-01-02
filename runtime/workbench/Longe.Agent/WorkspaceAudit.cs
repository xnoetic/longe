using Longe.LocalStorage;
using System.Diagnostics;
using System.Text;

namespace Longe.Agent;

// D-89, #177. Controlled read-only Git workspace reconciliation snapshot.
// Never modifies the repository or acquires optional index locks. Captures dirty paths
// and lightweight file fingerprints before/after a task so TurnCheck and ColdReview can
// detect file changes made through run_command or external tools outside write_file/edit_file.
internal sealed record WorkspaceSnapshot(
    bool GitAvailable,
    string? RepoTop,
    IReadOnlyDictionary<string,string> DirtyFingerprints);

internal sealed record WorkspaceDiffSummary(
    bool GitAvailable,
    string[] ChangedPaths,
    int BeforeDirtyCount);

internal static class WorkspaceAudit
{
    private const int TimeoutMs=3000;
    private const int MaxFileHashBytes=4*1024*1024;
    private const int MaxReportedPaths=200;
    // Bound the per-snapshot hashing cost: beyond these limits a cheap size+mtime fingerprint is used.
    private const int MaxHashedFiles=2000;
    private const long MaxHashedBytes=64L*1024*1024;
    // Repository config may name programs that `git status` would run (fsmonitor hooks, clean/process
    // filters). The host runs this probe on its own, so it must never execute repo-controlled code.
    private static readonly string[] SafeConfig=
        ["-c","core.fsmonitor=false","-c","core.untrackedCache=false","-c","core.quotepath=false"];

    internal static WorkspaceSnapshot Capture(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));

        string realRoot;
        try { realRoot=ProjectFile.RootPath(projectRoot); }
        catch { return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal)); }

        var top=RunGit(realRoot,[..SafeConfig,"rev-parse","--show-toplevel"]);
        if (top==null)
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));
        var repoTop=top.Trim();
        if (repoTop.Length==0)
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));
        try { repoTop=ProjectFile.RootPath(repoTop); }
        catch { }

        // A repository that defines its own filter drivers would make `git status` run them; skip the
        // probe rather than execute them (reported like any other unavailable reconciliation).
        var repoFilters=RunGit(realRoot,[..SafeConfig,"config","--local","--includes","--name-only","--get-regexp",@"^filter\."],
            okExitCodes:[0,1]);
        if (repoFilters==null || repoFilters.Trim().Length>0)
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));

        var status=RunGit(realRoot,["--no-optional-locks",..SafeConfig,"status","--porcelain=v1","-uall","."]);
        if (status==null)
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));

        var map=new Dictionary<string,string>(StringComparer.Ordinal);
        var budget=new HashBudget();
        foreach (var rawLine in status.Split('\n'))
        {
            var line=rawLine.TrimEnd('\r');
            if (line.Length<4) continue;
            var code=line[..2];
            var pathPart=line[3..].Trim();
            if (pathPart.Length==0) continue;
            // For renames ("old -> new"), take the destination path as the active relative path.
            var arrow=pathPart.LastIndexOf(" -> ",StringComparison.Ordinal);
            if (arrow>=0) pathPart=pathPart[(arrow+4)..].Trim();
            if (pathPart.StartsWith('"') && pathPart.EndsWith('"') && pathPart.Length>=2)
                pathPart=pathPart[1..^1];

            var full=Path.GetFullPath(Path.Combine(repoTop,pathPart));
            var rel=ToRelativeUnder(realRoot,full);
            if (rel==null) continue;
            map[rel]=$"{code}:{Fingerprint(full,budget)}";
        }
        return new(true,repoTop,map);
    }

    // R-45 (#418). The base commit under this job's change: HEAD, or the tracked working tree when it is dirty.
    // `git stash create` only writes unreferenced objects; it never touches the working tree, the index or refs.
    internal static string? BaseRef(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return null;
        var head=Head(projectRoot);
        if (head==null) return null;
        var stash=RunGit(projectRoot,[..SafeConfig,"-c","core.hooksPath=/dev/null","stash","create"]);
        var hash=stash?.Trim();
        return hash is {Length:40} ? hash : head;
    }

    internal static string? Branch(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return null;
        return RunGit(projectRoot,[..SafeConfig,"rev-parse","--abbrev-ref","HEAD"])?.Trim();
    }

    internal static string? Head(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return null;
        var head=RunGit(projectRoot,[..SafeConfig,"rev-parse","HEAD"])?.Trim();
        return head is {Length:40} ? head : null;
    }

    // R-47 item 2. The job's change as a bounded unified diff against its base. No external diff or text conversion.
    internal static string? Patch(string projectRoot,string baseRef,string[] files,int maxChars=40_000)
    {
        if (files.Length==0) return "";
        var asked=files.Take(MaxReportedPaths).ToArray();
        var text=RunGit(projectRoot,["--no-optional-locks","--literal-pathspecs",..SafeConfig,"diff","--no-ext-diff","--no-textconv","--no-color",
            baseRef,"--",..asked]);
        // A file git does not track yet is part of the change, but git leaves it out of the diff.
        var added=text==null ? null : RunGit(projectRoot,["--no-optional-locks","--literal-pathspecs",..SafeConfig,"ls-files","--others","-z","--",..asked]);
        if (text==null || added==null) return null;
        foreach (var file in added.Split('\0',StringSplitOptions.RemoveEmptyEntries))
        {
            if (text.Length>maxChars) break;
            text+=NewFile(projectRoot,file,maxChars);
        }
        return text.Length<=maxChars ? text : Longe.Core.SurrogateSafeClip.KeepHead(text,maxChars)+"\n…（改动过长，已截断）";
    }

    private static string NewFile(string projectRoot,string file,int maxChars)
    {
        var head=$"diff --git a/{file} b/{file}\nnew file\n--- /dev/null\n+++ b/{file}\n";
        try
        {
            var info=new FileInfo(Path.Combine(projectRoot,file));
            if (info.LinkTarget is { } target) return head+"+（链接，指向 "+target+"）\n";
            if (LocalPathProbe.InspectKind(info.FullName)!=LocalPathEntryKind.RegularFile) return head+"+（不是普通文件）\n";
            var buffer=new byte[(int)Math.Min(info.Length,maxChars*4L)];
            int read;
            using (var stream=info.OpenRead()) read=stream.ReadAtLeast(buffer,buffer.Length,false);
            if (buffer.AsSpan(0,read).Contains((byte)0)) return head+"+（二进制文件）\n";
            var lines=Encoding.UTF8.GetString(buffer,0,read).Split('\n');
            if (lines[^1].Length==0) lines=lines[..^1];
            return head+string.Concat(lines.Select(l=>"+"+l+"\n"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return head+"+（读不到内容）\n"; }
    }

    // R-45, T-103. Files in the commits made since this turn began. A command that edits and commits leaves a clean
    // folder, so the two snapshots alone miss it. Commits with an older date came with a branch switch or a pull.
    internal static string[] CommittedSince(string projectRoot,string head,DateTimeOffset since)
    {
        var text=RunGit(projectRoot,["--no-optional-locks",..SafeConfig,"log","--no-merges","--format=","--name-only","--relative","-z",
            "--since="+since.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),head+"..HEAD"]);
        return text==null ? [] : text.Split(['\0','\n'],StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
    }

    // R-46 item 6. Extract the tracked files of the base into a fresh folder for the one comparison run.
    internal static bool Extract(string projectRoot,string baseRef,string destination)
    {
        try
        {
            var psi=new ProcessStartInfo("git")
            {
                WorkingDirectory=projectRoot,
                UseShellExecute=false,
                RedirectStandardInput=true,
                RedirectStandardOutput=true,
                RedirectStandardError=true
            };
            psi.Environment["GIT_OPTIONAL_LOCKS"]="0";
            psi.Environment["GIT_TERMINAL_PROMPT"]="0";
            foreach (var a in (string[])[..SafeConfig,"archive","--format=tar",baseRef]) psi.ArgumentList.Add(a);
            using var proc=Process.Start(psi);
            if (proc==null) return false;
            proc.StandardInput.Close();
            var error=proc.StandardError.ReadToEndAsync();
            System.Formats.Tar.TarFile.ExtractToDirectory(proc.StandardOutput.BaseStream,destination,false);
            if (!proc.WaitForExit(60_000)) { try { proc.Kill(true); } catch { } return false; }
            _=error.GetAwaiter().GetResult();
            return proc.ExitCode==0;
        }
        catch { return false; }
    }

    internal static WorkspaceDiffSummary Diff(WorkspaceSnapshot before,WorkspaceSnapshot after)
    {
        if (!before.GitAvailable || !after.GitAvailable)
            return new(false,[],0);

        var changed=new List<string>();
        foreach (var (path,fp) in after.DirtyFingerprints)
        {
            if (!before.DirtyFingerprints.TryGetValue(path,out var oldFp) || !SameFingerprint(oldFp,fp))
            {
                changed.Add(path);
            }
        }
        foreach (var path in before.DirtyFingerprints.Keys)
        {
            if (!after.DirtyFingerprints.ContainsKey(path))
                changed.Add(path);
        }
        var ordered=changed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxReportedPaths).ToArray();
        return new(true,ordered,before.DirtyFingerprints.Count);
    }

    // Fingerprints are "<status>:<kind>:<size>:<mtime>[:<sha>]". Content hashes are compared when both
    // snapshots hashed the file; otherwise size and mtime decide, so a file that fell outside the hashing
    // budget in only one snapshot is not reported as changed for that reason alone.
    private static bool SameFingerprint(string a,string b)
    {
        if (string.Equals(a,b,StringComparison.Ordinal)) return true;
        var pa=a.Split(':');
        var pb=b.Split(':');
        if (pa.Length<4 || pb.Length<4 || pa[1]!="file" || pb[1]!="file") return false;
        if (pa[0]!=pb[0] || pa[2]!=pb[2]) return false;
        return pa.Length>4 && pb.Length>4 ? pa[4]==pb[4] : pa[3]==pb[3];
    }

    private static string? ToRelativeUnder(string root,string fullPath)
    {
        string normalized;
        try { normalized=ProjectTools.Real(fullPath); }
        catch { normalized=Path.GetFullPath(fullPath); }
        var prefix=root.EndsWith('/') ? root : root+"/";
        if (!normalized.StartsWith(prefix,StringComparison.Ordinal)) return null;
        return ProjectPlan.NormalizeRelPath(normalized[prefix.Length..]);
    }

    private sealed class HashBudget
    {
        public int Files;
        public long Bytes;
    }

    private static string Fingerprint(string fullPath,HashBudget budget)
    {
        try
        {
            if (!File.Exists(fullPath)) return "deleted";
            var info=new FileInfo(fullPath);
            if (info.LinkTarget!=null) return "link:"+info.LinkTarget;
            var stat=$"file:{info.Length}:{info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            if (info.Length<=MaxFileHashBytes && budget.Files<MaxHashedFiles && budget.Bytes+info.Length<=MaxHashedBytes)
            {
                budget.Files++;
                budget.Bytes+=info.Length;
                var bytes=File.ReadAllBytes(fullPath);
                return $"{stat}:{Wire.Hash(bytes)[..16]}";
            }
            return stat;
        }
        catch
        {
            return "unreadable";
        }
    }

    private static string? RunGit(string workingDir,string[] args,int[]? okExitCodes=null)
    {
        try
        {
            var psi=new ProcessStartInfo("git")
            {
                WorkingDirectory=workingDir,
                UseShellExecute=false,
                RedirectStandardInput=true,
                RedirectStandardOutput=true,
                RedirectStandardError=true,
                StandardOutputEncoding=Encoding.UTF8,
                StandardErrorEncoding=Encoding.UTF8
            };
            psi.Environment["GIT_OPTIONAL_LOCKS"]="0";
            psi.Environment["GIT_TERMINAL_PROMPT"]="0";
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc=Process.Start(psi);
            if (proc==null) return null;
            proc.StandardInput.Close();
            var stdoutTask=proc.StandardOutput.ReadToEndAsync();
            var stderrTask=proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(TimeoutMs))
            {
                try { proc.Kill(true); } catch { }
                return null;
            }
            if (!(okExitCodes ?? [0]).Contains(proc.ExitCode)) return null;
            _ = stderrTask.GetAwaiter().GetResult();
            return stdoutTask.GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }
}
