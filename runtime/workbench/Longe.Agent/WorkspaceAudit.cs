using System.Diagnostics;
using System.Text;

namespace Longe.Agent;

// D-87, #177. Controlled read-only Git workspace reconciliation snapshot.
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

    internal static WorkspaceSnapshot Capture(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));

        string realRoot;
        try { realRoot=ProjectFile.RootPath(projectRoot); }
        catch { return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal)); }

        var top=RunGit(realRoot,["rev-parse","--show-toplevel"]);
        if (top==null)
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));
        var repoTop=top.Trim();
        if (repoTop.Length==0)
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));
        try { repoTop=ProjectFile.RootPath(repoTop); }
        catch { }

        var status=RunGit(realRoot,["--no-optional-locks","-c","core.quotepath=false","status","--porcelain=v1","-uall","."]);
        if (status==null)
            return new(false,null,new Dictionary<string,string>(StringComparer.Ordinal));

        var map=new Dictionary<string,string>(StringComparer.Ordinal);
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
            map[rel]=$"{code}:{Fingerprint(full)}";
        }
        return new(true,repoTop,map);
    }

    internal static WorkspaceDiffSummary Diff(WorkspaceSnapshot before,WorkspaceSnapshot after)
    {
        if (!before.GitAvailable || !after.GitAvailable)
            return new(false,[],0);

        var changed=new List<string>();
        foreach (var (path,fp) in after.DirtyFingerprints)
        {
            if (!before.DirtyFingerprints.TryGetValue(path,out var oldFp) ||
                !string.Equals(oldFp,fp,StringComparison.Ordinal))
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

    private static string? ToRelativeUnder(string root,string fullPath)
    {
        string normalized;
        try { normalized=ProjectTools.Real(fullPath); }
        catch { normalized=Path.GetFullPath(fullPath); }
        var prefix=root.EndsWith('/') ? root : root+"/";
        if (!normalized.StartsWith(prefix,StringComparison.Ordinal)) return null;
        return ProjectPlan.NormalizeRelPath(normalized[prefix.Length..]);
    }

    private static string Fingerprint(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return "deleted";
            var info=new FileInfo(fullPath);
            if (info.LinkTarget!=null) return "link:"+info.LinkTarget;
            if (info.Length<=MaxFileHashBytes)
            {
                var bytes=File.ReadAllBytes(fullPath);
                return $"sha:{bytes.Length}:{Wire.Hash(bytes)[..16]}";
            }
            return $"stat:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return "unreadable";
        }
    }

    private static string? RunGit(string workingDir,string[] args)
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
            if (proc.ExitCode!=0) return null;
            _ = stderrTask.GetAwaiter().GetResult();
            return stdoutTask.GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }
}
