using System.Diagnostics;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// R-55 (#230). Safe, default-off automatic/manual cleanup guard for Longe-managed local Git worktrees.
// Enforces 5 conservative admission checks, strictly non-forced `git worktree remove <path>` (NEVER --force),
// preserves Git branches and `.events` hash chains (parent re-homing lives solely in Host metadata),
// and requires explicit two-choice confirmation before unarchived write tasks may touch the workspace.
public sealed record ManagedWorktreeEntry(
    string WorkspaceId,
    string WorktreePath,
    string ParentWorkspaceId,
    string ParentRootPath,
    string BranchName,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSessionActivityAt = null,
    DateTimeOffset? CleanedAt = null,
    string[]? ParentRehomedSessionIds = null,
    string ResumeTarget = "prompt",
    bool IsManagedByLonge = true,
    string? EffectiveWorkspaceId = null,
    string? EffectiveRootPath = null,
    Dictionary<string, long>? ParentConsentSessions = null);

public enum WorktreeBlockReason
{
    Eligible,
    NotManaged,
    InvalidOrRemotePath,
    MissingParentRepo,
    NotRegisteredInParent,
    MissingOnDisk,
    AlreadyCleaned,
    ActiveOrUnarchivedSession,
    DamagedSessionPresent,
    QuietPeriodNotElapsed,
    DetachedHead,
    BranchMissing,
    TerminalOrToolBusy,
    GitInspectFailed,
    DirtyOrRefused
}

public sealed record WorktreeGitResult(int ExitCode, string StdOut, string StdErr);

public interface IGitWorktreeRunner
{
    WorktreeGitResult ListWorktrees(string parentRoot);
    WorktreeGitResult SymbolicRefHead(string worktreePath);
    WorktreeGitResult BranchExists(string parentRoot, string branchName);
    bool IsClean(string worktreePath);
    WorktreeGitResult RemoveNonForced(string parentRoot, string worktreePath);
    WorktreeGitResult AddExistingBranch(string parentRoot, string worktreePath, string branchName);
}

internal sealed class GitWorktreeRunner : IGitWorktreeRunner
{
    private static readonly string[] SafeEnv = ["HOME", "USER", "LOGNAME", "PATH", "TMPDIR", "LANG", "LC_ALL"];

    private static WorktreeGitResult Run(string workDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Wire.Utf8,
            StandardErrorEncoding = Wire.Utf8
        };
        // Never execute repository fsmonitor programs or hooks during inspection/cleanup.
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(workDirectory);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.fsmonitor=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.hooksPath=/dev/null");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.untrackedCache=false");
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment.Clear();
        foreach (var name in SafeEnv)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                psi.Environment[name] = value;
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_NO_LAZY_FETCH"] = "1";
        try
        {
            using var process = Process.Start(psi);
            if (process == null) return new(-1, "", "git unavailable");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new(-1, "", "git timeout");
            }
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            return new(process.ExitCode, stdout, stderr);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new(-1, "", "git error");
        }
    }

    public WorktreeGitResult ListWorktrees(string parentRoot) =>
        Run(parentRoot, "worktree", "list", "--porcelain", "-z");

    public WorktreeGitResult SymbolicRefHead(string worktreePath) =>
        Run(worktreePath, "symbolic-ref", "--quiet", "HEAD");

    public WorktreeGitResult BranchExists(string parentRoot, string branchName) =>
        Run(parentRoot, "show-ref", "--verify", "--quiet", "refs/heads/" + branchName);

    public bool IsClean(string worktreePath)
    {
        // A normal worktree remove happily deletes ignored files. Also distrust index flags
        // that can hide tracked edits from status. NUL records keep path bytes out of parsing.
        var flags = Run(worktreePath, "ls-files", "-v", "-z");
        if (flags.ExitCode != 0 || flags.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Any(record => !record.StartsWith("H ", StringComparison.Ordinal))) return false;
        var status = Run(worktreePath, "status", "--porcelain=v1", "-z", "--untracked-files=normal",
            "--ignored=matching", "--ignore-submodules=none");
        return status.ExitCode == 0 && status.StdOut.Length == 0;
    }

    // R-55: STRICTLY non-forced. Never pass --force or -f.
    public WorktreeGitResult RemoveNonForced(string parentRoot, string worktreePath) =>
        IsClean(worktreePath)
            ? Run(parentRoot, "worktree", "remove", "--", worktreePath)
            : new WorktreeGitResult(-1, "", "unverified worktree");

    public WorktreeGitResult AddExistingBranch(string parentRoot, string worktreePath, string branchName) =>
        Run(parentRoot, "worktree", "add", "--", worktreePath, branchName);
}

public sealed record WorktreeSessionSnapshot(
    string SessionId,
    string WorkspaceId,
    bool Archived,
    bool Busy,
    DateTimeOffset LastActiveAt);

public sealed record WorktreeEvaluationContext(
    DateTimeOffset Now,
    TimeSpan QuietPeriod,
    IReadOnlyList<WorktreeSessionSnapshot> Sessions,
    IReadOnlyCollection<string> ActiveSessionIds,
    IReadOnlyCollection<string> ActiveTerminalFolders,
    IReadOnlyCollection<string> ActiveToolFolders,
    bool AnyDamagedSession = false);

public sealed record WorktreeEvaluation(
    ManagedWorktreeEntry Entry,
    bool Eligible,
    WorktreeBlockReason Reason,
    string? CurrentBranch,
    long EstimatedBytes,
    string Detail);

public sealed record WorktreeCleanOutcome(
    string WorkspaceId,
    string WorktreePath,
    string BranchName,
    bool Removed,
    bool Skipped,
    WorktreeBlockReason Reason,
    long FreedBytes,
    string Message,
    string[] RehomedSessionIds);

public sealed class ManagedWorktreeStore
{
    public const string FileName = "managed-worktrees-v1.json";
    private readonly string path;
    private readonly Lock gate = new();
    private List<ManagedWorktreeEntry>? memory;

    public ManagedWorktreeStore(string storeDirectory)
    {
        path = Path.Combine(Wire.Absolute(storeDirectory), "connection", FileName);
    }

    public string FilePath => path;

    public IReadOnlyList<ManagedWorktreeEntry> Load()
    {
        lock (gate)
        {
            if (memory != null) return memory.ToArray();
            try
            {
                if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile)
                {
                    memory = [];
                    return [];
                }
                var raw = Wire.Read(path, 2 * 1024 * 1024);
                var loaded = JsonSerializer.Deserialize(raw, AgentJsonContext.GetStrictTypeInfo<List<ManagedWorktreeEntry>>());
                memory = loaded?.Where(e => e is { IsManagedByLonge: true } &&
                    !string.IsNullOrWhiteSpace(e.WorkspaceId) && !string.IsNullOrWhiteSpace(e.ParentWorkspaceId) &&
                    !string.IsNullOrWhiteSpace(e.BranchName) && Path.IsPathFullyQualified(e.WorktreePath ?? "") &&
                    Path.IsPathFullyQualified(e.ParentRootPath ?? "")).ToList() ?? [];
                return memory.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DeskError)
            {
                memory = [];
                return [];
            }
        }
    }

    public ManagedWorktreeEntry? FindByWorkspace(string workspaceId)
    {
        if (string.IsNullOrEmpty(workspaceId)) return null;
        var entry = Load().FirstOrDefault(e => e.WorkspaceId == workspaceId ||
            (e.EffectiveWorkspaceId == workspaceId && e.EffectiveRootPath == WorktreeAutoCleanup.Normalize(e.WorktreePath)));
        if (entry is not { CleanedAt: null }) return entry;
        // Cleanup under STORAGE_PAUSED cannot depend on writing a second file. An old registry
        // plus a missing directory also occurs after an interrupted cleanup. Ask again on restart.
        try
        {
            if (LocalPathProbe.InspectKind(entry.WorktreePath) == null)
                return entry with { CleanedAt = entry.LastSessionActivityAt ?? entry.CreatedAt, ParentConsentSessions = [] };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return entry;

    }

    public void Upsert(ManagedWorktreeEntry entry, bool persist = true)
    {
        lock (gate)
        {
            var list = Load().ToList();
            var idx = list.FindIndex(e => string.Equals(e.WorkspaceId, entry.WorkspaceId, StringComparison.Ordinal));
            if (idx >= 0) list[idx] = entry;
            else list.Add(entry);
            if (persist) SaveLocked(list);
            memory = list;
        }
    }

    public void ReplaceAll(IReadOnlyList<ManagedWorktreeEntry> entries, bool persist = true)
    {
        lock (gate)
        {
            var list = entries.ToList();
            if (persist) SaveLocked(list);
            memory = list;
        }
    }

    public bool TryPersist()
    {
        lock (gate)
        {
            if (memory == null) return true;
            try
            {
                SaveLocked(memory);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError)
            {
                return false;
            }
        }
    }

    private void SaveLocked(List<ManagedWorktreeEntry> entries)
    {
        OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
        Wire.Write(path, JsonSerializer.SerializeToUtf8Bytes(entries, AgentJsonContext.GetStrictTypeInfo<List<ManagedWorktreeEntry>>()));
    }
}

public static class WorktreeAutoCleanup
{
    public static readonly TimeSpan DefaultQuietPeriod = TimeSpan.FromMinutes(60);
    public const int DefaultQuietMinutes = 60;
    public const int MinQuietMinutes = 15;
    public const int MaxQuietMinutes = 10_080;

    public static WorktreeEvaluation Evaluate(
        ManagedWorktreeEntry entry,
        WorktreeEvaluationContext context,
        IGitWorktreeRunner? runner = null)
    {
        runner ??= new GitWorktreeRunner();

        // Check 1: Managed ownership, local valid path, explicit parent repository, registered linked worktree.
        if (!entry.IsManagedByLonge)
            return Deny(entry, WorktreeBlockReason.NotManaged, "非 Longe 托管工作树，跳过。");
        if (entry.CleanedAt != null)
            return Deny(entry, WorktreeBlockReason.AlreadyCleaned, "已清理并保留分支。");
        if (IsRemoteOrInvalidPath(entry.WorktreePath) || IsRemoteOrInvalidPath(entry.ParentRootPath))
            return Deny(entry, WorktreeBlockReason.InvalidOrRemotePath, "路径无效或为远端路径，跳过。");

        var wtPath = Normalize(entry.WorktreePath);
        var parentPath = Normalize(entry.ParentRootPath);
        if (string.Equals(wtPath, parentPath, StringComparison.Ordinal))
            return Deny(entry, WorktreeBlockReason.InvalidOrRemotePath, "工作树路径与父项目相同，跳过。");
        if (LocalPathProbe.InspectKind(parentPath) != LocalPathEntryKind.Directory)
            return Deny(entry, WorktreeBlockReason.MissingParentRepo, "父项目目录不存在，跳过。");
        if (LocalPathProbe.InspectKind(wtPath) != LocalPathEntryKind.Directory)
            return Deny(entry, WorktreeBlockReason.MissingOnDisk, "工作树目录已不在磁盘上。");

        if (!TrustedRoot(parentPath, entry.ParentWorkspaceId) ||
            !TrustedRoot(wtPath, entry.EffectiveWorkspaceId ?? entry.WorkspaceId) ||
            !TrustedLink(parentPath, wtPath))
            return Deny(entry, WorktreeBlockReason.NotRegisteredInParent, "父项目或工作树的目录身份与登记不符，跳过。");

        var listed = runner.ListWorktrees(parentPath);
        if (listed.ExitCode != 0)
            return Deny(entry, WorktreeBlockReason.GitInspectFailed, "无法读取父项目工作树列表，保守跳过。");
        if (!ParseRegisteredWorktrees(listed.StdOut).Contains(wtPath))
            return Deny(entry, WorktreeBlockReason.NotRegisteredInParent, "未在父项目 git worktree 登记中，跳过。");

        // Check 2: All linked sessions archived (or deleted) and idle with zero running/pending tasks.
        if (context.AnyDamagedSession)
            return Deny(entry, WorktreeBlockReason.DamagedSessionPresent, "存在不可读会话日志，无法确认归档状态，保守跳过。");

        var linked = context.Sessions
            .Where(s => s.WorkspaceId == entry.WorkspaceId || s.WorkspaceId == entry.EffectiveWorkspaceId)
            .ToArray();
        foreach (var session in linked)
        {
            if (!session.Archived || session.Busy || context.ActiveSessionIds.Contains(session.SessionId))
                return Deny(entry, WorktreeBlockReason.ActiveOrUnarchivedSession, "仍有关联未归档或运行中的会话，跳过。");
        }

        // Check 3: Both creation time and most recent session activity must be older than quiet period (default 60 min).
        var latestActivity = entry.LastSessionActivityAt ?? entry.CreatedAt;
        foreach (var session in linked)
            if (session.LastActiveAt > latestActivity) latestActivity = session.LastActiveAt;
        var referenceTime = latestActivity > entry.CreatedAt ? latestActivity : entry.CreatedAt;
        if (context.Now - entry.CreatedAt < context.QuietPeriod || context.Now - referenceTime < context.QuietPeriod)
            return Deny(entry, WorktreeBlockReason.QuietPeriodNotElapsed, "尚未满静默保护期，跳过。");

        // Check 4: HEAD must point to a named local branch (never detached HEAD, preventing GC of dangling commits).
        var head = runner.SymbolicRefHead(wtPath);
        if (head.ExitCode != 0)
            return Deny(entry, WorktreeBlockReason.DetachedHead, "当前处于分离头指针（detached HEAD），保守跳过以防悬空提交被回收。");
        var headRef = head.StdOut.Trim();
        const string headsPrefix = "refs/heads/";
        if (!headRef.StartsWith(headsPrefix, StringComparison.Ordinal) || headRef.Length <= headsPrefix.Length)
            return Deny(entry, WorktreeBlockReason.DetachedHead, "HEAD 未指向具名本地分支，跳过。");
        var branchName = headRef[headsPrefix.Length..];
        if (branchName != entry.BranchName || runner.BranchExists(parentPath, branchName).ExitCode != 0)
            return Deny(entry, WorktreeBlockReason.BranchMissing, "本地分支不存在，保守跳过。");

        // Check 5: No active TerminalHub (D-42) or running tool using this worktree as cwd (or subdir).
        foreach (var folder in context.ActiveTerminalFolders)
            if (IsSameOrChild(folder, wtPath))
                return Deny(entry, WorktreeBlockReason.TerminalOrToolBusy, "仍有活跃终端位于该工作树目录，跳过。", branchName);
        foreach (var folder in context.ActiveToolFolders)
            if (IsSameOrChild(folder, wtPath))
                return Deny(entry, WorktreeBlockReason.TerminalOrToolBusy, "仍有运行中工具占用该工作树目录，跳过。", branchName);

        if (!runner.IsClean(wtPath))
            return Deny(entry, WorktreeBlockReason.DirtyOrRefused,
                "有本地改动、未跟踪或被忽略的文件，或无法确认工作树状态。已保留。", branchName);
        var bytes = MeasureDirectoryBytes(wtPath);
        return new WorktreeEvaluation(entry, true, WorktreeBlockReason.Eligible, branchName, bytes,
            $"可安全清理（保留分支 {branchName}）。");
    }

    // Re-verifies all 5 checks immediately before calling non-forced `git worktree remove <path>`.
    // Never mutates `.events` journal hash chain; updates metadata layer only.
    public static WorktreeCleanOutcome CleanOne(
        ManagedWorktreeEntry entry,
        WorktreeEvaluationContext context,
        ManagedWorktreeStore? store = null,
        IGitWorktreeRunner? runner = null,
        bool persistMetadata = true)
    {
        runner ??= new GitWorktreeRunner();
        var check = Evaluate(entry, context, runner);
        if (!check.Eligible)
            return new(entry.WorkspaceId, entry.WorktreePath, entry.BranchName, false, true, check.Reason, 0, check.Detail, []);

        var wtPath = Normalize(entry.WorktreePath);
        var parentPath = Normalize(entry.ParentRootPath);
        var beforeBytes = check.EstimatedBytes;

        // STRICTLY non-forced removal. Dirty or untracked files are refused natively by Git.
        if (!TrustedRoot(parentPath, entry.ParentWorkspaceId) ||
            !TrustedRoot(wtPath, entry.EffectiveWorkspaceId ?? entry.WorkspaceId) ||
            !TrustedLink(parentPath, wtPath) ||
            runner.SymbolicRefHead(wtPath) is not { ExitCode: 0 } head ||
            head.StdOut.Trim() != "refs/heads/" + entry.BranchName)
            return new(entry.WorkspaceId, entry.WorktreePath, entry.BranchName, false, true,
                WorktreeBlockReason.GitInspectFailed, 0, "工作树状态发生变化，已保留。", []);
        var removed = runner.RemoveNonForced(parentPath, wtPath);
        if (removed.ExitCode != 0)
            return new(entry.WorkspaceId, entry.WorktreePath, check.CurrentBranch ?? entry.BranchName,
                false, true, WorktreeBlockReason.DirtyOrRefused, 0,
                "工作树含未提交修改、未跟踪文件或被 Git 拒绝，已原样保留。", []);

        var rehomed = context.Sessions
            .Where(s => s.WorkspaceId == entry.WorkspaceId || s.WorkspaceId == entry.EffectiveWorkspaceId)
            .Select(s => s.SessionId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var branch = check.CurrentBranch ?? entry.BranchName;
        var updated = entry with
        {
            BranchName = branch,
            CleanedAt = context.Now,
            ParentRehomedSessionIds = rehomed,
            ResumeTarget = "prompt",
            ParentConsentSessions = []
        };
        store?.Upsert(updated, persist: persistMetadata);
        return new(entry.WorkspaceId, entry.WorktreePath, branch, true, false, WorktreeBlockReason.Eligible,
            beforeBytes, $"已清理工作树，分支「{branch}」完整保留，会话日志零改动。", rehomed);
    }

    public static string ComputeWorkspaceId(string rootPath)
    {
        var norm = Normalize(rootPath);
        return Wire.Digest(new WorkspaceScopePayload(norm, LocalPathProbe.Inspect(norm).Identity));
    }

    public static bool RebuildFromBranch(
        ManagedWorktreeEntry entry,
        ManagedWorktreeStore store,
        IGitWorktreeRunner? runner = null,
        bool persistMetadata = true)
    {
        runner ??= new GitWorktreeRunner();
        if (string.IsNullOrWhiteSpace(entry.BranchName) || IsRemoteOrInvalidPath(entry.WorktreePath) || IsRemoteOrInvalidPath(entry.ParentRootPath))
            return false;
        var wtPath = Normalize(entry.WorktreePath);
        var parentPath = Normalize(entry.ParentRootPath);
        if (!entry.IsManagedByLonge || !TrustedRoot(parentPath, entry.ParentWorkspaceId) ||
            !TrustedParent(wtPath) || LocalPathProbe.InspectKind(wtPath) != null ||
            entry.BranchName.StartsWith('-') || entry.BranchName.Any(char.IsControl)) return false;
        if (runner.BranchExists(parentPath, entry.BranchName).ExitCode != 0) return false;
        if (runner.AddExistingBranch(parentPath, wtPath, entry.BranchName).ExitCode != 0) return false;
        var newWorkspaceId = ComputeWorkspaceId(wtPath);
        if (!TrustedRoot(wtPath, newWorkspaceId) || !TrustedLink(parentPath, wtPath) ||
            runner.SymbolicRefHead(wtPath) is not { ExitCode: 0 } head ||
            head.StdOut.Trim() != "refs/heads/" + entry.BranchName) return false;
        store.Upsert(entry with
        {
            CleanedAt = null,
            LastSessionActivityAt = DateTimeOffset.UtcNow,
            ResumeTarget = "prompt",
            EffectiveWorkspaceId = newWorkspaceId,
            EffectiveRootPath = wtPath
        }, persist: persistMetadata);
        return true;
    }

    internal static bool TrustedRoot(string path, string workspace)
    {
        try
        {
            var full = Normalize(path);
            return ProjectFile.RootPath(full) == full && ComputeWorkspaceId(full) == workspace;
        }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TrustedParent(string path)
    {
        try
        {
            return Path.GetDirectoryName(path) is { } parent && ProjectFile.RootPath(parent) == parent;
        }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool TrustedLink(string parent, string tree)
    {
        // Never run Git in a replacement directory, a nested unrelated repository, or
        // a worktree whose .git file now redirects to an unrelated project.
        try
        {
            var link = Path.Combine(tree, ".git");
            var data = Wire.Utf8.GetString(Wire.Read(link, 8192)).TrimEnd('\n', '\r');
            if (!data.StartsWith("gitdir: ", StringComparison.Ordinal) ||
                !Path.IsPathFullyQualified(data[8..])) return false;
            var admin = Normalize(data[8..]);
            if (Path.GetDirectoryName(admin) != Path.Combine(parent, ".git", "worktrees")) return false;
            LocalPathProbe.RequireOwnerControlledDirectoryChain(admin);
            var reverse = Wire.Utf8.GetString(Wire.Read(Path.Combine(admin, "gitdir"), 8192)).TrimEnd('\n', '\r');
            var common = Wire.Utf8.GetString(Wire.Read(Path.Combine(admin, "commondir"), 8192)).TrimEnd('\n', '\r');
            return Path.IsPathFullyQualified(reverse) && Normalize(reverse) == link && common == "../.." &&
                LocalPathProbe.InspectKind(Path.Combine(admin, "locked")) == null;
        }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static WorktreeEvaluation Deny(
        ManagedWorktreeEntry entry,
        WorktreeBlockReason reason,
        string detail,
        string? branch = null) =>
        new(entry, false, reason, branch, 0, detail);

    private static bool IsRemoteOrInvalidPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (path.Contains("://", StringComparison.Ordinal) || path.Contains('\0')) return true;
        if (!Path.IsPathFullyQualified(path)) return true;
        return path.Split('/', '\\').Any(p => p is "..");
    }

    internal static string Normalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsMacOS())
        {
            if (full.StartsWith("/var/", StringComparison.Ordinal) || full.StartsWith("/tmp/", StringComparison.Ordinal))
                full = "/private" + full;
        }
        return full;
    }

    private static bool IsSameOrChild(string candidate, string root)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate)) return false;
        var normCandidate = Normalize(candidate);
        var normRoot = Normalize(root);
        var comparison = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(normCandidate, normRoot, comparison) ||
               normCandidate.StartsWith(normRoot + Path.DirectorySeparatorChar, comparison);
    }

    internal static HashSet<string> ParseRegisteredWorktrees(string porcelainOutput)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in porcelainOutput.Split('\0'))
        {
            if (!rawLine.StartsWith("worktree ", StringComparison.Ordinal)) continue;
            var value = rawLine["worktree ".Length..];
            if (value.Length > 0 && Path.IsPathFullyQualified(value))
                paths.Add(Normalize(value));
        }
        return paths;
    }

    public static long MeasureDirectoryBytes(string path)
    {
        long total = 0;
        try
        {
            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (LocalPathProbe.InspectKind(cur) != LocalPathEntryKind.Directory) continue;
                foreach (var f in Directory.EnumerateFiles(cur, "*", SearchOption.TopDirectoryOnly))
                {
                    if (LocalPathProbe.InspectKind(f) != LocalPathEntryKind.RegularFile) continue;
                    var info = new FileInfo(f);
                    if (info.LinkTarget == null) total += info.Length;
                }
                foreach (var d in Directory.EnumerateDirectories(cur, "*", SearchOption.TopDirectoryOnly))
                {
                    if (LocalPathProbe.InspectKind(d) != LocalPathEntryKind.Directory) continue;
                    stack.Push(d);
                }
            }
        }
        catch { }
        return total;
    }
}
