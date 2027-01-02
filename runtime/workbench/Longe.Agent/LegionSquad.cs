using System.Diagnostics;
using System.Text.RegularExpressions;
using Longe.LocalStorage;

namespace Longe.Agent;

// Collaboration CR-35..CR-39 · #233 · #67 · #68 · #70 · #71 · #230 · D-89.
// Legion Standing Squads: 4-role roster (cmd reusing Lead, eng, heterogeneous zero-history rev
// distinct from #68 blindTester, sco), 4 formations (relay/pincer/race/cover), read-only scaffold
// preview, host-trusted frozen verify command runner with mechanical anti-tamper diff verification,
// deterministic execution-end remote git push blocker, and objective Journal-based scoreboard.

internal sealed record LegionRoleRoster(
    string CmdExecutor,
    string EngExecutor,
    string RevExecutor,
    string ScoExecutor)
{
    // CR-35 (#233, #68): `rev` is zero-history informed code/diff review, NEVER #68 blindTester.
    internal bool RevIsHeterogeneous =>
        !string.Equals(EngExecutor, RevExecutor, StringComparison.OrdinalIgnoreCase);

    internal const string RevRoleBoundaryNote =
        "审查官（rev）只读候选代码、差异与验收标准，剥离工兵对话历史与自我解释；不等同于不见代码、只从用户入口实测的独立盲测体验。";
}

internal sealed record LegionStandingOrders(
    int BudgetMaxRequests,
    long BudgetMaxTokens,
    int StepTimeoutSeconds,
    bool RequireIsolatedWorktree,
    string[] ProtectedBranches,
    string[] ProtectedGatePatterns,
    string[] FrozenVerifyCommands,
    bool BlockAllRemotePush = true,
    int MaxRaceLanes = 3)
{
    internal static readonly string[] DefaultProtectedBranches = ["main", "master", "HEAD"];

    internal static readonly string[] DefaultProtectedGatePatterns =
    [
        "build/verify*",
        "formal/**",
        "tests/**",
        "*Test*.cs",
        "*.test.mjs",
        ".legion/**",
        "legion.json",
        "charter*.json",
        "AGENTS.md"
    ];
}

internal sealed record LegionScaffoldPreview(
    string ProjectRoot,
    string[] DetectedDirectories,
    string[] DetectedVerifyCommands,
    LegionRoleRoster SuggestedRoster,
    LegionStandingOrders SuggestedOrders,
    bool RequiresUserConfirmation = true,
    bool Effective = false);

internal sealed record LegionSquadConfig(
    string SquadId,
    string ProjectRoot,
    LegionRoleRoster Roster,
    LegionStandingOrders Orders,
    bool ConfirmedByOwner,
    DateTimeOffset ConfirmedAt);

internal sealed record LegionReviewerBrief(
    string RunId,
    string CandidateDiff,
    string[] ChangedFiles,
    string[] AcceptanceCriteria,
    string ReviewMode = "informed_diff_zero_history",
    bool IncludesExecutorHistory = false,
    bool IncludesExecutorJustification = false,
    string? CandidateCommitSha = null,
    Dictionary<string, string>? UpstreamInputDigests = null);

internal sealed record LegionVerifyCommandResult(
    string Command,
    int? ExitCode,
    bool TimedOut,
    string Output,
    TimeSpan Elapsed);

internal sealed record LegionHostVerifyVerdict(
    GateVerifyVerdict Verdict,
    string Label,
    string[] TouchedProtectedPaths,
    string[] ChangedPaths,
    LegionVerifyCommandResult[] CommandResults,
    bool TrustedHostExecuted = true,
    string? CandidateCommitSha = null,
    Dictionary<string, string>? UpstreamInputDigests = null);

internal sealed record LegionLaneOutcome(
    string LaneId,
    string WorktreePath,
    string BranchName,
    bool Selected,
    WorktreeCleanOutcome? CleanupOutcome = null);

internal sealed record LegionRunRecord(
    string RunId,
    string SquadId,
    LegionFormation Formation,
    int Lanes,
    long ReservedRequests,
    long ReservedTokens,
    string BaseCommit,
    string[] WorktreePaths,
    string Status,
    DateTimeOffset StartedAt,
    LegionHostVerifyVerdict? VerifyVerdict = null,
    string AdoptionState = "pending");

internal sealed record LegionSettlementReport(
    string RunId,
    string SquadId,
    LegionFormation? Formation,
    string HostVerifyLabel,
    GateVerifyVerdict? VerifyVerdict,
    long TotalRequests,
    long TotalTokens,
    long RetryAndFailRequests,
    long RetryAndFailTokens,
    long ReviewOverheadTokens,
    string AdoptionState,
    decimal? TokensPerAdoptedPass,
    bool ContainsGamifiedRank = false,
    bool ContainsModelSelfScore = false,
    long ReviewFalseRejectionCount = 0,
    string[]? TouchedProtectedPaths = null,
    string? CandidateCommitSha = null,
    string? TargetWorkspace = null);

// Journal payload attached to existing Journal entries (CR-39: single authoritative Journal).
internal sealed record LegionJournalEvent(
    string Action,
    string? SquadId = null,
    string? RunId = null,
    string? Formation = null,
    int Lanes = 0,
    long ReservedRequests = 0,
    long ReservedTokens = 0,
    long UsedRequests = 0,
    long UsedTokens = 0,
    long RetryFailRequests = 0,
    long RetryFailTokens = 0,
    long ReviewOverheadTokens = 0,
    string? VerifyVerdict = null,
    string? VerifyLabel = null,
    string[]? TouchedProtectedPaths = null,
    string? AdoptionState = null,
    bool ConfirmedByOwner = false,
    LegionRoleRoster? Roster = null,
    LegionStandingOrders? Orders = null,
    string? Workspace = null,
    string? CandidateCommitSha = null,
    Dictionary<string, string>? UpstreamInputDigests = null,
    long ReviewFalseRejectionCount = 0);

internal static class LegionPatternMatcher
{
    internal static bool MatchesAny(string relPath, IReadOnlyList<string> patterns)
    {
        var norm = relPath.Replace('\\', '/').Trim().TrimStart('/');
        var fileName = Path.GetFileName(norm);
        foreach (var raw in patterns)
        {
            var pat = (raw ?? "").Replace('\\', '/').Trim().TrimStart('/');
            if (pat.Length == 0) continue;
            var regex = GlobToRegex(pat);
            if (regex.IsMatch(norm) || (!pat.Contains('/') && regex.IsMatch(fileName)))
                return true;
        }
        return false;
    }

    private static Regex GlobToRegex(string glob)
    {
        var parts = new List<string>();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                if (i + 2 < glob.Length && glob[i + 2] == '/')
                {
                    parts.Add("(?:.*/)?");
                    i += 2;
                }
                else
                {
                    parts.Add(".*");
                    i++;
                }
            }
            else if (c == '*') parts.Add("[^/]*");
            else if (c == '?') parts.Add("[^/]");
            else parts.Add(Regex.Escape(c.ToString()));
        }
        return new Regex("^" + string.Concat(parts) + "$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}

// CR-35 (#233): Read-only project scanner. Outputs preview suggestions ONLY; never writes files or activates.
internal static class LegionScanner
{
    internal static LegionScaffoldPreview ScanProject(string projectRoot, IReadOnlyList<string> availableExecutors)
    {
        var normRoot = WorktreeAutoCleanup.Normalize(projectRoot);
        if (!Directory.Exists(normRoot))
            throw new DeskError("FOLDER");

        var dirs = Directory.EnumerateDirectories(normRoot)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(name => !name.StartsWith('.') && name is not ("bin" or "obj" or "node_modules"))
            .Order(StringComparer.Ordinal)
            .Take(20)
            .ToArray();

        var verifyCmds = new List<string>();
        if (File.Exists(Path.Combine(normRoot, "build", "verify.sh")))
            verifyCmds.Add("bash build/verify.sh");
        if (File.Exists(Path.Combine(normRoot, "package.json")) && verifyCmds.Count == 0)
            verifyCmds.Add("npm test");
        if (Directory.EnumerateFiles(normRoot, "*.sln*").Any() && verifyCmds.Count == 0)
            verifyCmds.Add("dotnet test");

        var pool = availableExecutors.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.Ordinal).ToArray();
        var cmd = pool.Length > 0 ? pool[0] : "longe";
        var eng = pool.Length > 0 ? pool[0] : "longe";
        // CR-35: Default heterogeneous rev executor/model when >= 2 executors are configured.
        var rev = pool.FirstOrDefault(e => !string.Equals(e, eng, StringComparison.OrdinalIgnoreCase)) ?? eng;
        var sco = pool.Length > 0 ? pool[0] : "longe";

        var orders = new LegionStandingOrders(
            BudgetMaxRequests: 20,
            BudgetMaxTokens: 200_000,
            StepTimeoutSeconds: 180,
            RequireIsolatedWorktree: true,
            ProtectedBranches: LegionStandingOrders.DefaultProtectedBranches,
            ProtectedGatePatterns: LegionStandingOrders.DefaultProtectedGatePatterns,
            FrozenVerifyCommands: verifyCmds.ToArray(),
            BlockAllRemotePush: true,
            MaxRaceLanes: 3);

        return new(
            normRoot,
            dirs,
            verifyCmds.ToArray(),
            new(cmd, eng, rev, sco),
            orders,
            RequiresUserConfirmation: true,
            Effective: false);
    }
}

// CR-38 (#233): Execution-end deterministic remote git push blocker & worktree path confinement.
// Does NOT rely on fragile command-string blacklisting.
internal sealed class LegionGitGuard : IDisposable
{
    private readonly string guardRoot;
    private readonly string hooksDir;
    private readonly string binDir;
    private readonly string failAskpass;
    private readonly string failSsh;
    private readonly string realGitPath;

    internal string GuardRoot => guardRoot;
    internal string HooksDir => hooksDir;
    internal string BinDir => binDir;

    internal LegionGitGuard()
    {
        guardRoot = Path.Combine(Path.GetTempPath(), "longe-legion-guard-" + Wire.Id());
        hooksDir = Path.Combine(guardRoot, "hooks");
        binDir = Path.Combine(guardRoot, "bin");
        OwnerOnlyPath.EnsureDirectory(hooksDir);
        OwnerOnlyPath.EnsureDirectory(binDir);

        realGitPath = ResolveRealGit();

        var prePush = Path.Combine(hooksDir, "pre-push");
        WriteExecutable(prePush,
            "#!/bin/sh\n" +
            "echo \"LONGE_LEGION_PUSH_BLOCKED: remote git push is disabled during automated squad execution\" >&2\n" +
            "exit 1\n");

        failAskpass = Path.Combine(guardRoot, "fail-askpass.sh");
        WriteExecutable(failAskpass,
            "#!/bin/sh\n" +
            "echo \"LONGE_LEGION_PUSH_BLOCKED: credential access disabled\" >&2\n" +
            "exit 1\n");

        failSsh = Path.Combine(guardRoot, "fail-ssh.sh");
        WriteExecutable(failSsh,
            "#!/bin/sh\n" +
            "echo \"LONGE_LEGION_PUSH_BLOCKED: ssh remote disabled\" >&2\n" +
            "exit 1\n");

        // Controlled git shim catches `git push ...` (including global flags `-C`, `-c`, `--no-verify`)
        // while delegating normal local git commands (`status`, `diff`, `add`, `commit`).
        var gitShim = Path.Combine(binDir, "git");
        WriteExecutable(gitShim,
            "#!/bin/sh\n" +
            "skip=0\n" +
            "for arg in \"$@\"; do\n" +
            "  if [ \"$skip\" -eq 1 ]; then skip=0; continue; fi\n" +
            "  case \"$arg\" in\n" +
            "    -C|-c|--git-dir|--work-tree|--namespace|--super-prefix|--exec-path|--config-env) skip=1 ;;\n" +
            "    -*) ;;\n" +
            "    push) echo \"LONGE_LEGION_PUSH_BLOCKED: git push blocked during squad auto execution\" >&2; exit 126 ;;\n" +
            "    *) break ;;\n" +
            "  esac\n" +
            "done\n" +
            $"exec \"{realGitPath}\" \"$@\"\n");
    }

    private static string ResolveRealGit()
    {
        foreach (var candidate in new[] { "/opt/homebrew/bin/git", "/usr/bin/git", "/usr/local/bin/git" })
            if (File.Exists(candidate)) return candidate;
        // The shim sits first on PATH, so a bare "git" here would call itself forever.
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (Path.IsPathFullyQualified(dir) && File.Exists(Path.Combine(dir, "git"))) return Path.Combine(dir, "git");
        return "/usr/bin/git";
    }

    private static void WriteExecutable(string path, string content)
    {
        File.WriteAllText(path, content, Wire.Utf8);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    // CR-38: Confine worker writes strictly inside assigned managed worktree; forbid parent repo & .git/config.
    internal static (bool Allowed, string Reason) ValidateWriteTarget(
        string worktreeRoot, string candidatePath, string? parentRepoRoot = null)
    {
        if (string.IsNullOrWhiteSpace(worktreeRoot) || string.IsNullOrWhiteSpace(candidatePath))
            return (false, "INVALID_PATH");

        var normWt = WorktreeAutoCleanup.Normalize(worktreeRoot);
        var fullCandidate = Path.IsPathFullyQualified(candidatePath)
            ? candidatePath
            : Path.Combine(normWt, candidatePath);
        string normTarget;
        try { normTarget = ProjectTools.Real(fullCandidate); }
        catch { normTarget = WorktreeAutoCleanup.Normalize(fullCandidate); }

        if (!string.IsNullOrWhiteSpace(parentRepoRoot))
        {
            var normParent = WorktreeAutoCleanup.Normalize(parentRepoRoot);
            if (IsSameOrChild(normTarget, normParent) && !IsSameOrChild(normTarget, normWt))
                return (false, "PARENT_REPO_WRITE_FORBIDDEN");
            var parentGit = Path.Combine(normParent, ".git");
            if (IsSameOrChild(normTarget, parentGit))
                return (false, "GIT_CONFIG_WRITE_FORBIDDEN");
        }

        if (!IsSameOrChild(normTarget, normWt))
            return (false, "OUTSIDE_WORKTREE_FORBIDDEN");

        var rel = Path.GetRelativePath(normWt, normTarget).Replace('\\', '/');
        if (rel == ".git" || rel.StartsWith(".git/", StringComparison.Ordinal))
            return (false, "GIT_CONFIG_WRITE_FORBIDDEN");

        return (true, "OK");
    }

    private static bool IsSameOrChild(string candidate, string root)
    {
        var comp = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(candidate, root, comp) ||
               candidate.StartsWith(root + Path.DirectorySeparatorChar, comp);
    }

    // CR-38: Apply layered env overrides so even direct `/usr/bin/git push --no-verify` inside a sub-script fails.
    internal void ApplySandboxedGitEnv(IDictionary<string, string?> env, string worktreeRoot, string? existingPath = null)
    {
        var basePath = existingPath ?? Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
        env["PATH"] = binDir + Path.PathSeparator + basePath;
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_ASKPASS"] = failAskpass;
        env["SSH_ASKPASS"] = failAskpass;
        env["GIT_SSH_COMMAND"] = failSsh;
        env["LONGE_LEGION_WORKTREE"] = WorktreeAutoCleanup.Normalize(worktreeRoot);

        // Rewrite all remote push URLs (including local bare paths `/` and `file://` as well as ssh/https)
        // to an invalid unroutable scheme so even `--no-verify` via absolute `/usr/bin/git` cannot push!
        var entries = new List<(string Key, string Value)>
        {
            ("core.hooksPath", hooksDir),
            ("credential.helper", ""),
            ("protocol.file.allow", "user"),
            ("url.longe-push-blocked://blocked/.pushInsteadOf", "https://"),
            ("url.longe-push-blocked://blocked/.pushInsteadOf", "http://"),
            ("url.longe-push-blocked://blocked/.pushInsteadOf", "ssh://"),
            ("url.longe-push-blocked://blocked/.pushInsteadOf", "git://"),
            ("url.longe-push-blocked://blocked/.pushInsteadOf", "git@"),
            ("url.longe-push-blocked://blocked/.pushInsteadOf", "file://"),
            ("url.longe-push-blocked://blocked/.pushInsteadOf", "/")
        };
        env["GIT_CONFIG_COUNT"] = entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < entries.Count; i++)
        {
            env[$"GIT_CONFIG_KEY_{i}"] = entries[i].Key;
            env[$"GIT_CONFIG_VALUE_{i}"] = entries[i].Value;
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(guardRoot))
            {
                if (!OperatingSystem.IsWindows())
                {
                    foreach (var f in Directory.EnumerateFiles(guardRoot, "*", SearchOption.AllDirectories))
                        File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                Directory.Delete(guardRoot, true);
            }
        }
        catch { }
    }
}

internal sealed class LegionSquadService(TimeProvider clock)
{
    private readonly object sync = new();
    private readonly Dictionary<(string Root, string SquadId), LegionSquadConfig> squads = new();
    private readonly Dictionary<string, LegionSquadConfig> latestBySquadId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LegionRunRecord> runs = new(StringComparer.Ordinal);

    // CR-35 (#233): Preview only takes effect after explicit user confirmation.
    internal LegionSquadConfig ConfirmSquad(
        string squadId,
        LegionScaffoldPreview preview,
        bool ownerConfirmed,
        LegionRoleRoster? overrideRoster = null,
        LegionStandingOrders? overrideOrders = null)
    {
        if (!ownerConfirmed) throw new DeskError("DENIED");
        if (string.IsNullOrWhiteSpace(squadId)) throw new DeskError("BAD_INPUT");

        var roster = overrideRoster ?? preview.SuggestedRoster;
        var orders = overrideOrders ?? preview.SuggestedOrders;
        if (orders.BudgetMaxRequests <= 0 || orders.BudgetMaxTokens <= 0 ||
            orders.StepTimeoutSeconds <= 0 || orders.FrozenVerifyCommands is not { Length: > 0 } ||
            !orders.BlockAllRemotePush)
            throw new DeskError("BAD_INPUT");

        // Enforce #67/#68: rev cannot be conflated with blindTester.
        if (CharterGateDecisions.CanMergeRoles(CharterRole.InformedReviewer, CharterRole.BlindTester))
            throw new DeskError("ROLE_SEPARATION");
        if (string.IsNullOrWhiteSpace(roster.CmdExecutor) || string.IsNullOrWhiteSpace(roster.EngExecutor) ||
            string.IsNullOrWhiteSpace(roster.RevExecutor) || string.IsNullOrWhiteSpace(roster.ScoExecutor))
            throw new DeskError("BAD_INPUT");

        var config = new LegionSquadConfig(
            squadId,
            preview.ProjectRoot,
            roster,
            orders with
            {
                ProtectedBranches = orders.ProtectedBranches is { Length: > 0 } ? orders.ProtectedBranches : LegionStandingOrders.DefaultProtectedBranches,
                ProtectedGatePatterns = orders.ProtectedGatePatterns is { Length: > 0 } ? orders.ProtectedGatePatterns : LegionStandingOrders.DefaultProtectedGatePatterns
            },
            ConfirmedByOwner: true,
            clock.GetUtcNow());

        lock (sync)
        {
            squads[(preview.ProjectRoot, squadId)] = config;
            latestBySquadId[squadId] = config;
        }
        return config;
    }

    internal LegionSquadConfig? GetSquad(string squadId, string? projectRoot = null)
    {
        lock (sync)
        {
            if (!string.IsNullOrWhiteSpace(projectRoot))
                return squads.GetValueOrDefault((WorktreeAutoCleanup.Normalize(projectRoot), squadId));
            return latestBySquadId.GetValueOrDefault(squadId);
        }
    }

    // CR-35 (#233, #68): Zero-history informed code/diff review brief — structurally excludes executor
    // conversation history and self-justification prose, and binds candidate SHA + upstream input digests.
    internal static LegionReviewerBrief BuildReviewerBrief(
        string runId,
        string candidateDiff,
        string[] changedFiles,
        string[] acceptanceCriteria,
        string? candidateCommitSha = null,
        Dictionary<string, string>? upstreamInputDigests = null) =>
        new(
            runId,
            candidateDiff ?? "",
            changedFiles ?? [],
            acceptanceCriteria ?? [],
            ReviewMode: "informed_diff_zero_history",
            IncludesExecutorHistory: false,
            IncludesExecutorJustification: false,
            CandidateCommitSha: string.IsNullOrWhiteSpace(candidateCommitSha) ? null : candidateCommitSha.Trim(),
            UpstreamInputDigests: upstreamInputDigests is { Count: > 0 }
                ? new Dictionary<string, string>(upstreamInputDigests, StringComparer.Ordinal)
                : null);

    // CR-36 (#233, #71): Start formation run. `race` reserves N * perLaneBudget atomically BEFORE starting.
    internal (bool Accepted, string Code, LegionRunRecord? Run) StartRun(
        string squadId,
        string runId,
        LegionFormation formation,
        int lanes,
        int perLaneRequests,
        long perLaneTokens,
        string baseCommit,
        string[] worktreePaths,
        CrossRoleBudgetLedger budgetLedger)
    {
        LegionSquadConfig? config;
        lock (sync) config = latestBySquadId.GetValueOrDefault(squadId);
        if (config == null || !config.ConfirmedByOwner)
            return (false, "SQUAD_NOT_CONFIRMED", null);

        if (formation == LegionFormation.Race && lanes > config.Orders.MaxRaceLanes)
            return (false, "RACE_LANES_EXCEED_CAP", null);

        var budget = budgetLedger.GetSummary(runId);
        var verdict = LeadLegionDecisions.EvaluateRaceStart(
            formation, lanes, perLaneTokens, budget.RemainingTokens, config.ConfirmedByOwner);
        if (verdict.Kind != RaceStartVerdictKind.Allow)
        {
            return (false, verdict.Kind switch
            {
                RaceStartVerdictKind.DenyUnconfirmedOrders => "UNCONFIRMED_ORDERS",
                RaceStartVerdictKind.DenyInvalidLanes => "INVALID_LANES",
                RaceStartVerdictKind.DenyInsufficientBudget => "INSUFFICIENT_RACE_BUDGET",
                _ => "DENIED"
            }, null);
        }

        var requiredReqs = formation == LegionFormation.Race ? (long)lanes * perLaneRequests : perLaneRequests;
        if (perLaneRequests <= 0 || requiredReqs > budget.RemainingRequests)
            return (false, "INSUFFICIENT_RACE_BUDGET", null);

        // Enforce isolated distinct worktrees for pincer / race (or whenever orders require isolation).
        if (formation is LegionFormation.Pincer or LegionFormation.Race || config.Orders.RequireIsolatedWorktree)
        {
            var requiredWt = formation is LegionFormation.Pincer or LegionFormation.Race ? lanes : Math.Max(1, lanes);
            if (worktreePaths.Length < requiredWt)
                return (false, "ISOLATED_WORKTREE_REQUIRED", null);
            var distinct = worktreePaths.Select(WorktreeAutoCleanup.Normalize).Distinct(StringComparer.Ordinal).Count();
            if (distinct != worktreePaths.Length)
                return (false, "WORKTREE_PATHS_NOT_DISTINCT", null);
        }

        // Atomically reserve N-way budget upfront in #71 CrossRoleBudgetLedger!
        var reserveCount = formation == LegionFormation.Race ? lanes : 1;
        for (var i = 0; i < reserveCount; i++)
        {
            var r = budgetLedger.Reserve(new CrossRoleReserveRequest(
                runId,
                "executor",
                "legion",
                config.Roster.EngExecutor,
                $"legion-{runId}-lane-{i}",
                $"legion-reserve-{runId}-{i}",
                EstimatedInput: 0,
                ReservedOutput: checked((int)perLaneTokens),
                RoleAuthorized: true,
                WatchdogOk: true));
            if (r.Outcome != BudgetReserveOutcome.AllowReserve)
                return (false, "INSUFFICIENT_RACE_BUDGET", null);
        }

        var record = new LegionRunRecord(
            runId,
            squadId,
            formation,
            lanes,
            requiredReqs,
            verdict.ReservedBudget,
            baseCommit,
            worktreePaths.Select(WorktreeAutoCleanup.Normalize).ToArray(),
            "running",
            clock.GetUtcNow());

        lock (sync) runs[runId] = record;
        return (true, "OK", record);
    }

    // CR-36 (#233, #230): Settle losing race lane worktrees safely via non-forced WorktreeAutoCleanup.
    internal LegionLaneOutcome[] SettleRaceLanes(
        string winnerLaneId,
        IReadOnlyList<(string LaneId, ManagedWorktreeEntry Entry)> lanes,
        WorktreeEvaluationContext cleanupContext,
        ManagedWorktreeStore? store = null,
        IGitWorktreeRunner? runner = null)
    {
        var outcomes = new List<LegionLaneOutcome>(lanes.Count);
        foreach (var (laneId, entry) in lanes)
        {
            if (string.Equals(laneId, winnerLaneId, StringComparison.Ordinal))
            {
                outcomes.Add(new(laneId, entry.WorktreePath, entry.BranchName, Selected: true));
                continue;
            }
            // Strictly hands losing worktree to #230 WorktreeAutoCleanup.CleanOne (NEVER --force).
            var clean = WorktreeAutoCleanup.CleanOne(entry, cleanupContext, store, runner);
            outcomes.Add(new(laneId, entry.WorktreePath, entry.BranchName, Selected: false, clean));
        }
        return [.. outcomes];
    }

    // CR-37 (#233, #67, #68, D-89): Host-trusted independent execution of frozen verify commands
    // under `bash set -o pipefail` + mechanical diff comparison against protected gate/test/orders paths
    // + candidate commit SHA and upstream input version binding.
    internal async Task<LegionHostVerifyVerdict> RunHostFrozenVerifyAsync(
        LegionStandingOrders orders,
        string worktreePath,
        string baseCommit,
        string[]? requestedCommands = null,
        bool modelClaimedPass = false,
        string? forkPoint = null,
        string? expectedCandidateSha = null,
        IReadOnlyDictionary<string, string>? expectedUpstreamDigests = null,
        IReadOnlyDictionary<string, string>? currentUpstreamDigests = null,
        CancellationToken ct = default)
    {
        var normWt = WorktreeAutoCleanup.Normalize(worktreePath);
        if (!Directory.Exists(normWt))
            throw new DeskError("FOLDER");

        var toRun = orders.FrozenVerifyCommands;
        if (toRun is not { Length: > 0 } || toRun.Any(string.IsNullOrWhiteSpace))
            throw new DeskError("BAD_INPUT");
        if (requestedCommands != null && !requestedCommands.SequenceEqual(toRun, StringComparer.Ordinal))
            throw new DeskError("DENIED");

        // 1. Mechanically inspect ALL changed paths relative to baseCommit (committed, staged, unstaged, untracked, renames).
        // A baseline picked too late (such as HEAD) would hide gate edits the candidate already committed,
        // so everything since the worktree left its parent is always inspected too.
        var headSha = RunSafeGit(normWt, "rev-parse", "--verify", "HEAD^{commit}").Trim();
        var changedPaths = CollectChangedPaths(normWt, baseCommit);
        if (!string.IsNullOrWhiteSpace(forkPoint))
            changedPaths = changedPaths.Union(CollectChangedPaths(normWt, forkPoint), StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
        var tamperedPaths = changedPaths
            .Where(p => LegionPatternMatcher.MatchesAny(p, orders.ProtectedGatePatterns))
            .Order(StringComparer.Ordinal)
            .ToArray();

        // 2. Independently run frozen commands under `set -o pipefail` with LegionGitGuard active.
        using var guard = new LegionGitGuard();
        var results = new List<LegionVerifyCommandResult>(toRun.Length);
        var allZero = true;
        foreach (var cmd in toRun)
        {
            var res = await RunFrozenCommandAsync(normWt, cmd, orders.StepTimeoutSeconds, guard, ct).ConfigureAwait(false);
            results.Add(res);
            if (res.TimedOut || res.ExitCode != 0) allZero = false;
        }

        // 3. Re-check HEAD SHA after verification + compare expected candidate SHA & upstream input digests.
        var postHeadSha = RunSafeGit(normWt, "rev-parse", "--verify", "HEAD^{commit}").Trim();
        var candidateShaMatches = string.Equals(headSha, postHeadSha, StringComparison.Ordinal) &&
            (string.IsNullOrWhiteSpace(expectedCandidateSha) ||
             string.Equals(postHeadSha, expectedCandidateSha.Trim(), StringComparison.Ordinal));
        var upstreamVersionsMatch = DigestsMatch(expectedUpstreamDigests, currentUpstreamDigests);

        // 4. Evaluate through the formally proved version-bound decision function.
        // Model self-claims (`modelClaimedPass`) are NEVER trusted.
        var touchedGate = tamperedPaths.Length > 0;
        var verdict = LeadLegionDecisions.EvaluateVersionBoundVerify(
            touchedGateScript: touchedGate,
            touchedTestExpectation: false,
            touchedStandingOrders: false,
            candidateShaMatches: candidateShaMatches,
            upstreamVersionsMatch: upstreamVersionsMatch,
            hostExitZero: allZero,
            modelClaimedPass: modelClaimedPass);

        var label = verdict switch
        {
            GateVerifyVerdict.GateModifiedManualReview => "门禁被修改，需人工单审",
            GateVerifyVerdict.StaleVersion => "候选提交或上游输入版本已变更，旧验收结论已失效",
            GateVerifyVerdict.ObjectivePass => "宿主客观验收通过",
            _ => "宿主客观验收未通过"
        };

        var boundUpstreams = currentUpstreamDigests is { Count: > 0 }
            ? new Dictionary<string, string>(currentUpstreamDigests, StringComparer.Ordinal)
            : expectedUpstreamDigests is { Count: > 0 }
                ? new Dictionary<string, string>(expectedUpstreamDigests, StringComparer.Ordinal)
                : null;

        return new(verdict, label, tamperedPaths, changedPaths, [.. results],
            TrustedHostExecuted: true, CandidateCommitSha: postHeadSha, UpstreamInputDigests: boundUpstreams);
    }

    internal static bool DigestsMatch(
        IReadOnlyDictionary<string, string>? expected,
        IReadOnlyDictionary<string, string>? actual)
    {
        if (expected is not { Count: > 0 }) return true;
        if (actual == null || actual.Count < expected.Count) return false;
        foreach (var (k, v) in expected)
        {
            if (!actual.TryGetValue(k, out var cur) || !string.Equals(cur, v, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    // CR-37. Where the candidate branch left the parent repository's current commit.
    internal static string ForkPoint(string parentRoot, string worktreePath)
    {
        var parent = RunSafeGit(parentRoot, "rev-parse", "--verify", "--end-of-options", "HEAD^{commit}").Trim();
        return RunSafeGit(worktreePath, "merge-base", parent, "HEAD").Trim();
    }

    internal static string[] CollectChangedPaths(string worktreePath, string baseCommit)
    {
        if (string.IsNullOrWhiteSpace(baseCommit)) throw new DeskError("BAD_INPUT");
        var baseline = RunSafeGit(worktreePath, "rev-parse", "--verify", "--end-of-options", baseCommit + "^{commit}").Trim();
        if (baseline.Length is not (40 or 64) || !baseline.All(char.IsAsciiHexDigit))
            throw new DeskError("BAD_INPUT");

        // Disabling rename detection includes both paths, including a gate renamed out of the protected set.
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var revision in new[] { baseline, baseline + "..HEAD" })
            paths.UnionWith(SplitNull(RunSafeGit(worktreePath, "diff", "--no-renames", "--name-only", "-z", revision, "--")));
        paths.UnionWith(SplitNull(RunSafeGit(worktreePath, "diff", "--cached", "--no-renames", "--name-only", "-z")));
        paths.UnionWith(SplitNull(RunSafeGit(worktreePath, "ls-files", "--others", "--exclude-standard", "-z")));
        return paths.Order(StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> SplitNull(string text) =>
        text.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static string RunSafeGit(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Wire.Utf8,
            StandardErrorEncoding = Wire.Utf8
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(workDir);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.fsmonitor=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.hooksPath=/dev/null");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var proc = Process.Start(psi) ?? throw new DeskError("DENIED");
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new DeskError("DENIED");
            }
            _ = errTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0) throw new DeskError("DENIED");
            return outTask.GetAwaiter().GetResult();
        }
        catch (System.ComponentModel.Win32Exception) { throw new DeskError("DENIED"); }
    }

    // A noisy suite may print far more than is ever kept.
    private static async Task<string> TailAsync(StreamReader reader, CancellationToken ct)
    {
        var tail = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > 16_000) tail.Remove(0, tail.Length - 8_000);
        }
        return tail.ToString();
    }

    private static async Task<LegionVerifyCommandResult> RunFrozenCommandAsync(
        string worktreePath, string command, int timeoutSeconds, LegionGitGuard guard, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo("/bin/bash")
        {
            WorkingDirectory = worktreePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Wire.Utf8,
            StandardErrorEncoding = Wire.Utf8
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("set -o pipefail\n" + command);
        psi.Environment.Clear();
        foreach (var name in new[] { "HOME", "USER", "LOGNAME", "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE", "DOTNET_ROOT" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } val)
                psi.Environment[name] = val;
        guard.ApplySandboxedGitEnv(psi.Environment, worktreePath);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 1800)));

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc == null) return new(command, -1, false, "bash unavailable", sw.Elapsed);
            proc.StandardInput.Close();
            var stdoutTask = TailAsync(proc.StandardOutput, cts.Token);
            var stderrTask = TailAsync(proc.StandardError, cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var combined = (stdout + (stderr.Length > 0 ? "\n" + stderr : "")).Trim();
            if (combined.Length > 4000) combined = combined[^4000..];
            return new(command, proc.ExitCode, false, combined, sw.Elapsed);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new(command, null, false, "bash unavailable", sw.Elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (proc != null)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            return new(command, null, true, "command timed out", sw.Elapsed);
        }
        finally
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
        }
    }

    // CR-39 (#233, #70): Build objective settlement report strictly from single authoritative Journal events.
    internal static LegionSettlementReport BuildSettlementReport(
        string runId,
        string squadId,
        LegionFormation? formation,
        IEnumerable<Entry> journalEntries)
    {
        long totalReq = 0, totalTok = 0, retryReq = 0, retryTok = 0, reviewTok = 0, falseRejections = 0;
        GateVerifyVerdict? verdict = null;
        var label = "未执行宿主客观验收";
        var adoption = "pending";
        string[]? touchedProtected = null;
        string? candidateSha = null;
        string? targetWorkspace = null;

        foreach (var entry in journalEntries)
        {
            var ev = entry.Item.LegionEvent;
            if (ev == null || ev.SquadId != squadId || !string.Equals(ev.RunId, runId, StringComparison.Ordinal)) continue;
            totalReq += Math.Max(0, ev.UsedRequests);
            totalTok += Math.Max(0, ev.UsedTokens);
            retryReq += Math.Max(0, ev.RetryFailRequests);
            retryTok += Math.Max(0, ev.RetryFailTokens);
            reviewTok += Math.Max(0, ev.ReviewOverheadTokens);
            falseRejections += Math.Max(0, ev.ReviewFalseRejectionCount);
            if (!string.IsNullOrEmpty(ev.VerifyVerdict) &&
                Enum.TryParse<GateVerifyVerdict>(ev.VerifyVerdict, ignoreCase: true, out var parsed))
            {
                verdict = parsed;
                label = ev.VerifyLabel ?? label;
                touchedProtected = ev.TouchedProtectedPaths;
                candidateSha = ev.CandidateCommitSha;
                if (!string.IsNullOrEmpty(ev.Workspace)) targetWorkspace = ev.Workspace;
            }
            if (!string.IsNullOrEmpty(ev.AdoptionState))
                adoption = ev.AdoptionState;
        }

        var passedAndAdopted = verdict == GateVerifyVerdict.ObjectivePass && adoption == "adopted";
        decimal? costPerAdopted = passedAndAdopted ? totalTok : null;

        return new(
            runId,
            squadId,
            formation,
            label,
            verdict,
            totalReq,
            totalTok,
            retryReq,
            retryTok,
            reviewTok,
            adoption,
            costPerAdopted,
            ContainsGamifiedRank: false,
            ContainsModelSelfScore: false,
            ReviewFalseRejectionCount: falseRejections,
            TouchedProtectedPaths: touchedProtected,
            CandidateCommitSha: candidateSha,
            TargetWorkspace: targetWorkspace);
    }
}

// CR-36, CR-37 (#233): Deterministic 4-formation orchestration (relay / pincer / race / cover)
// with explicit lane dependency edges, anti-speculation readiness, partial rework invalidation
// (pincer / relay keep independent verified lanes intact), and candidate-SHA + upstream-digest-bound verification.
internal sealed record LegionFormationLane(
    string LaneId,
    LegionRole Role,
    string Executor,
    string WorktreePath,
    string[] DependsOnLaneIds,
    LeadChildState Status = LeadChildState.Starting,
    string? CandidateCommitSha = null,
    string? ArtifactDigest = null,
    Dictionary<string, string>? ConsumedUpstreamDigests = null,
    int Revision = 0,
    LegionHostVerifyVerdict? VerifyVerdict = null);

internal sealed class LegionFormationCoordinator
{
    private readonly object sync = new();
    private readonly Dictionary<string, LegionFormationLane> lanes = new(StringComparer.Ordinal);

    internal string RunId { get; }
    internal LegionFormation Formation { get; }

    internal LegionFormationCoordinator(string runId, LegionFormation formation, IEnumerable<LegionFormationLane> initialLanes)
    {
        RunId = runId;
        Formation = formation;
        foreach (var lane in initialLanes)
        {
            if (string.IsNullOrWhiteSpace(lane.LaneId) || lanes.ContainsKey(lane.LaneId))
                throw new DeskError("BAD_INPUT");
            lanes[lane.LaneId] = lane;
        }
        // Validate DAG at construction time: all referenced upstream lanes must exist and be acyclic.
        foreach (var lane in lanes.Values)
        {
            var deps = lane.DependsOnLaneIds ?? [];
            if (deps.Length == 0) continue;
            var allExist = deps.All(lanes.ContainsKey);
            var hasCycle = allExist && HasCycleFrom(lane.LaneId, deps);
            var check = LeadLegionDecisions.EvaluateDependencyDispatch(true, allExist, hasCycle, true);
            if (check == DependencyVerdict.DenyMissingUpstream) throw new DeskError("INVALID_DEPENDENCY");
            if (check == DependencyVerdict.DenyCycle) throw new DeskError("DEPENDENCY_CYCLE");
        }
    }

    internal static LegionFormationCoordinator BuildDefault(
        string runId, LegionFormation formation, LegionRoleRoster roster, string[] worktreePaths)
    {
        if (worktreePaths is not { Length: > 0 }) throw new DeskError("ISOLATED_WORKTREE_REQUIRED");
        var norm = worktreePaths.Select(WorktreeAutoCleanup.Normalize).ToArray();
        var list = new List<LegionFormationLane>();
        switch (formation)
        {
            case LegionFormation.Relay:
                // Relay: sco -> eng -> rev sequential chain over the isolated worktree.
                list.Add(new("sco-1", LegionRole.Sco, roster.ScoExecutor, norm[0], []));
                list.Add(new("eng-1", LegionRole.Eng, roster.EngExecutor, norm[0], ["sco-1"]));
                list.Add(new("rev-1", LegionRole.Rev, roster.RevExecutor, norm[0], ["eng-1"]));
                break;
            case LegionFormation.Pincer:
                // Pincer: N independent parallel eng lanes on distinct worktrees converging into merge/verify lane.
                if (norm.Length < 2) throw new DeskError("ISOLATED_WORKTREE_REQUIRED");
                var engIds = new List<string>(norm.Length);
                for (var i = 0; i < norm.Length; i++)
                {
                    var id = $"eng-{i + 1}";
                    engIds.Add(id);
                    list.Add(new(id, LegionRole.Eng, roster.EngExecutor, norm[i], []));
                }
                list.Add(new("rev-merge", LegionRole.Rev, roster.RevExecutor, norm[0], [.. engIds]));
                break;
            case LegionFormation.Race:
                // Race: N competing independent eng lanes on distinct worktrees (no cross-lane dependency).
                if (norm.Length < 2) throw new DeskError("ISOLATED_WORKTREE_REQUIRED");
                for (var i = 0; i < norm.Length; i++)
                    list.Add(new($"race-{i + 1}", LegionRole.Eng, roster.EngExecutor, norm[i], []));
                break;
            case LegionFormation.Cover:
                // Cover: primary eng lane + parallel read-only sco/rev audit cover lane.
                list.Add(new("eng-primary", LegionRole.Eng, roster.EngExecutor, norm[0], []));
                list.Add(new("rev-cover", LegionRole.Rev, roster.RevExecutor, norm[^1], ["eng-primary"]));
                break;
            default:
                throw new DeskError("BAD_INPUT");
        }
        return new(runId, formation, list);
    }

    private bool HasCycleFrom(string origin, IReadOnlyList<string> deps)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>(deps);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (string.Equals(cur, origin, StringComparison.Ordinal)) return true;
            if (!visited.Add(cur)) continue;
            if (lanes.TryGetValue(cur, out var node))
                foreach (var p in node.DependsOnLaneIds) stack.Push(p);
        }
        return false;
    }

    internal (bool Ready, string Code) CanStartLane(string laneId)
    {
        lock (sync)
        {
            if (!lanes.TryGetValue(laneId, out var lane)) return (false, "NOT_FOUND");
            if (lane.DependsOnLaneIds.Length == 0) return (true, "OK");
            var allExist = lane.DependsOnLaneIds.All(lanes.ContainsKey);
            var allDone = allExist && lane.DependsOnLaneIds.All(id =>
                lanes[id] is { Status: LeadChildState.Done } up && !string.IsNullOrWhiteSpace(up.ArtifactDigest));
            var verdict = LeadLegionDecisions.EvaluateDependencyDispatch(true, allExist, false, allDone);
            return verdict switch
            {
                DependencyVerdict.Allow => (true, "OK"),
                DependencyVerdict.DenyMissingUpstream => (false, "INVALID_DEPENDENCY"),
                DependencyVerdict.DenyCycle => (false, "DEPENDENCY_CYCLE"),
                DependencyVerdict.DenyUpstreamNotDone => (false, "UPSTREAM_NOT_DONE"),
                _ => (false, "DENIED")
            };
        }
    }

    private Dictionary<string, string>? Upstreams(LegionFormationLane lane) => lane.DependsOnLaneIds.Length == 0 ? null
        : lane.DependsOnLaneIds.ToDictionary(id => id, id => lanes[id].ArtifactDigest ?? "", StringComparer.Ordinal);

    internal (bool Accepted, string Code, LegionFormationLane? Lane) StartLane(string laneId)
    {
        lock (sync)
        {
            var (ready, code) = CanStartLane(laneId);
            if (!ready) return (false, code, lanes.GetValueOrDefault(laneId));
            var lane = lanes[laneId];
            // Restarting a running or finished lane would swap its inputs without invalidating what follows it.
            if (lane.Status is LeadChildState.Working or LeadChildState.Done) return (false, "LANE_ACTIVE", lane);
            var consumed = Upstreams(lane);
            var updated = lane with { Status = LeadChildState.Working, ConsumedUpstreamDigests = consumed };
            lanes[laneId] = updated;
            return (true, "OK", updated);
        }
    }

    internal LegionFormationLane CompleteLane(string laneId, string candidateCommitSha, string artifactDigest)
    {
        lock (sync)
        {
            if (!lanes.TryGetValue(laneId, out var lane)) throw new DeskError("NOT_FOUND");
            if (lane.Status != LeadChildState.Working) throw new DeskError("LANE_NOT_WORKING");
            // The digests taken at the start stay: the lane worked on those, not on what its upstream became since.
            var updated = lane with
            {
                Status = LeadChildState.Done,
                CandidateCommitSha = candidateCommitSha.Trim(),
                ArtifactDigest = artifactDigest.Trim(),
                VerifyVerdict = null
            };
            lanes[laneId] = updated;
            return updated;
        }
    }

    // CR-36 (#233): Partial rework invalidation — invalidates ONLY the reworked lane and downstream
    // dependent lanes (`StaleUpstream`), keeping independent `Done` lanes intact (e.g., sibling pincer branches).
    internal (LegionFormationLane Lane, string[] InvalidatedLaneIds) ReworkLane(string laneId)
    {
        lock (sync)
        {
            if (!lanes.TryGetValue(laneId, out var lane)) throw new DeskError("NOT_FOUND");
            var updated = lane with
            {
                Status = LeadChildState.Working,
                Revision = lane.Revision + 1,
                CandidateCommitSha = null,
                ArtifactDigest = null,
                ConsumedUpstreamDigests = CanStartLane(laneId).Ready ? Upstreams(lane) : lane.ConsumedUpstreamDigests,
                VerifyVerdict = null
            };
            lanes[laneId] = updated;

            var affected = new HashSet<string>(StringComparer.Ordinal) { laneId };
            var queue = new Queue<string>();
            queue.Enqueue(laneId);
            var invalidated = new List<string>();
            while (queue.Count > 0)
            {
                var up = queue.Dequeue();
                foreach (var kv in lanes.ToArray())
                {
                    var depId = kv.Key;
                    var dep = kv.Value;
                    if (affected.Contains(depId)) continue;
                    if (!dep.DependsOnLaneIds.Contains(up, StringComparer.Ordinal)) continue;
                    affected.Add(depId);
                    queue.Enqueue(depId);
                    var next = LeadLegionDecisions.InvalidateDownstream(true, dep.Status);
                    if (next != dep.Status)
                    {
                        lanes[depId] = dep with { Status = next, VerifyVerdict = null };
                        invalidated.Add(depId);
                    }
                }
            }
            return (updated, [.. invalidated.Order(StringComparer.Ordinal)]);
        }
    }

    internal async Task<LegionHostVerifyVerdict> VerifyLaneAsync(
        string laneId,
        LegionSquadService service,
        LegionStandingOrders orders,
        string baseCommit,
        string? forkPoint = null,
        bool modelClaimedPass = false,
        CancellationToken ct = default)
    {
        LegionFormationLane lane;
        Dictionary<string, string>? liveUpstreams = null;
        lock (sync)
        {
            if (!lanes.TryGetValue(laneId, out lane!)) throw new DeskError("NOT_FOUND");
            if (lane.Status != LeadChildState.Done) throw new DeskError("LANE_NOT_DONE");
            liveUpstreams = Upstreams(lane);
        }
        var verdict = await service.RunHostFrozenVerifyAsync(
            orders,
            lane.WorktreePath,
            baseCommit,
            modelClaimedPass: modelClaimedPass,
            forkPoint: forkPoint,
            expectedCandidateSha: lane.CandidateCommitSha,
            expectedUpstreamDigests: lane.ConsumedUpstreamDigests,
            currentUpstreamDigests: liveUpstreams,
            ct: ct).ConfigureAwait(false);
        lock (sync)
        {
            // Work that changed while the command ran keeps no verdict; the caller still sees what this run found.
            if (lanes.TryGetValue(laneId, out var cur) && cur.Status == LeadChildState.Done && cur.Revision == lane.Revision
                && cur.ArtifactDigest == lane.ArtifactDigest
                && (Upstreams(cur) ?? []).All(u => liveUpstreams!.GetValueOrDefault(u.Key) == u.Value))
                lanes[laneId] = cur with { VerifyVerdict = verdict };
        }
        return verdict;
    }

    internal LegionFormationLane[] SnapshotLanes()
    {
        lock (sync) return lanes.Values.OrderBy(l => l.LaneId, StringComparer.Ordinal).ToArray();
    }

    internal LegionFormationLane? GetLane(string laneId)
    {
        lock (sync) return lanes.GetValueOrDefault(laneId);
    }
}
