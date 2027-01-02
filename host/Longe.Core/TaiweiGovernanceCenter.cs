using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Longe.Core;

/// <summary>Host R-102 · D-122 · #376. Taiwei's three v1 offices (separate Longe identities).</summary>
public enum TaiweiOfficeId
{
    Tianguan, // 天官冢宰
    Dongguan, // 冬官司空
    Qiuguan,  // 秋官司寇
}

public enum TaiweiActionKind
{
    ColdReview,
    HostVerifyPlanned,
    CreateBoardCard,
    ExternalSend,
    Payment,
    GitMerge,
    DeleteResource,
    ExternalPublish,
    InstallApp,
    ChangeAuth,
}

public sealed record ThinkingWindowEnvModel(
    bool TaiweiEnabled,
    bool WindowConfigured,
    bool WithinWindow,
    int BudgetRemaining,
    long TokenRemaining,
    bool ReadOnlyIdentity);

public sealed record TaiweiLifecycleModel(
    bool Bundled,
    bool AutoInstallFlag,
    bool Enabled,
    bool Uninstalled,
    int OpenProposals);

/// <summary>Pure decision core mirroring <c>Formal.TaiweiGovernance</c> 1:1.</summary>
public static class TaiweiGovernanceDecisions
{
    public static bool CanVerify(TaiweiOfficeId executor, TaiweiOfficeId verifier) =>
        executor != verifier && verifier == TaiweiOfficeId.Qiuguan;

    public static bool CanCloseOut(bool isUser) => isUser;

    public static bool CanPreapprove(TaiweiActionKind action) =>
        action is TaiweiActionKind.ColdReview or TaiweiActionKind.HostVerifyPlanned;

    public static bool CanExecuteDirect(TaiweiActionKind action, bool officeGranted, bool preapproved, bool taintedRound) =>
        officeGranted && preapproved && CanPreapprove(action) && !taintedRound;

    public static bool CanRunThinkingCall(ThinkingWindowEnvModel env) =>
        env.TaiweiEnabled && env.WindowConfigured && env.WithinWindow &&
        env.ReadOnlyIdentity && env.BudgetRemaining > 0 && env.TokenRemaining > 0;

    public static bool CanScanExternalGit(bool hostRunning, bool projectSelected) =>
        hostRunning && projectSelected;

    public static bool ShouldAutoInstall(TaiweiLifecycleModel lc) => lc.Bundled && lc.AutoInstallFlag;

    public static bool WakeAllowed(TaiweiLifecycleModel lc) => lc.Enabled && !lc.Uninstalled;

    public static TaiweiLifecycleModel DisableOrUninstall(TaiweiLifecycleModel lc, bool uninstall) =>
        lc with { Enabled = false, Uninstalled = lc.Uninstalled || uninstall, OpenProposals = 0 };
}

// ===== Persisted & API DTOs =====

public sealed record OfficeAuthorityRecord(
    string OfficeId,       // "tianguan" | "dongguan" | "qiuguan"
    string DisplayName,
    string ScopeSummary,
    bool Granted,
    string[] PreapprovedActions); // subset of ["cold_review", "host_verify_planned"]

public sealed record ThinkingWindowConfig(
    bool Enabled,
    string[] WindowSlots,  // up to 2 "HH:mm-HH:mm" slots in local time
    string? ModelId,
    int DailyRequestCap,
    long DailyTokenCap,
    string? LastBudgetDate,
    int RequestsUsedToday,
    long TokensUsedToday);

public sealed record ExternalGitProjectWatch(
    string ProjectKey,
    string DisplayName,
    string DirectoryPath,
    bool Enabled,
    long LastScannedAtMs,
    int LastChangedFileCount,
    int LastLocalCommitCount,
    string? LastSnapshotHash); // hash of counts/HEADs only — never stores paths or content

public sealed record TaiweiGovernanceLedger(
    int Schema,
    long Revision,
    OfficeAuthorityRecord[] Offices,
    ThinkingWindowConfig ThinkingWindow,
    ExternalGitProjectWatch[] WatchedGitProjects);

public sealed record OfficeAuthorityPatch(
    string OfficeId,
    bool Granted,
    string[]? PreapprovedActions = null);

public sealed record ThinkingWindowPatch(
    bool Enabled,
    string[]? WindowSlots = null,
    string? ModelId = null,
    int? DailyRequestCap = null,
    long? DailyTokenCap = null);

public sealed record ExternalGitWatchInput(
    string ProjectKey,
    string DisplayName,
    string DirectoryPath,
    bool Enabled);

public sealed record ExternalGitScanOutcome(
    string ProjectKey,
    int WorkingTreeChangeCount,
    int LocalOnlyCommitCount,
    int TotalChangeCount,
    bool ChangedSinceLastScan,
    string SnapshotHash);

/// <summary>Host R-102 · D-122 · #376. Owns Taiwei office identities/grants/preapprovals,
/// thinking window budget gate, and external Git 30-minute count-only watcher.</summary>
public sealed class TaiweiGovernanceCenter
{
    public const string LedgerFile = "taiwei-governance-v1.json";
    public const long ExternalGitIntervalMs = 30 * 60_000L;

    private readonly Lock gate = new();
    private readonly string home;
    private readonly TimeProvider clock;
    private readonly TimeZoneInfo timeZone;
    private readonly StorageHealth? storage;
    private TaiweiGovernanceLedger ledger;

    public TaiweiGovernanceCenter(string home, TimeProvider? clock = null, TimeZoneInfo? timeZone = null, StorageHealth? storage = null)
    {
        this.home = home;
        this.clock = clock ?? TimeProvider.System;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
        this.storage = storage;
        ledger = LoadLedger();
    }

    public TaiweiGovernanceLedger ReadState()
    {
        lock (gate)
        {
            RollThinkingDayLocked(clock.GetUtcNow());
            return ledger;
        }
    }

    /// <summary>R-102. Updates one office's authority exclusively from Longe's trusted UI; rejects forbidden preapprovals.</summary>
    public OfficeAuthorityRecord UpdateOfficeAuthority(OfficeAuthorityPatch patch)
    {
        if (patch.OfficeId is not ("tianguan" or "dongguan" or "qiuguan"))
            throw new HostError("BAD_INPUT", 400);

        var requestedPre = (patch.PreapprovedActions ?? []).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var act in requestedPre)
        {
            var parsed = ParseAction(act);
            if (parsed == null || !TaiweiGovernanceDecisions.CanPreapprove(parsed.Value))
                throw new HostError("PREAPPROVAL_FORBIDDEN", 403);
        }

        lock (gate)
        {
            var list = ledger.Offices.ToList();
            var idx = list.FindIndex(o => o.OfficeId == patch.OfficeId);
            var updated = list[idx] with
            {
                Granted = patch.Granted,
                PreapprovedActions = patch.Granted ? requestedPre : [],
            };
            list[idx] = updated;
            ledger = ledger with { Offices = [.. list] };
            SaveLedgerLocked();
            return updated;
        }
    }

    public bool IsOfficeGranted(string officeId)
    {
        lock (gate) return ledger.Offices.Any(o => o.OfficeId == officeId && o.Granted);
    }

    /// <summary>R-102. Evaluates separation of execution and verification (winter builds, autumn verifies; never self-verify).</summary>
    public bool CanOfficeVerify(TaiweiOfficeId executor, TaiweiOfficeId verifier) =>
        TaiweiGovernanceDecisions.CanVerify(executor, verifier) &&
        IsOfficeGranted(verifier.ToString().ToLowerInvariant());

    /// <summary>R-102. Evaluates whether an office may execute a preapproved action directly (tainted rounds always return false).</summary>
    public bool CanOfficeExecuteDirect(string officeId, TaiweiActionKind action, bool taintedRound)
    {
        lock (gate)
        {
            var office = ledger.Offices.FirstOrDefault(o => o.OfficeId == officeId);
            if (office == null) return false;
            var actionKey = ActionToName(action);
            var pre = office.PreapprovedActions.Contains(actionKey, StringComparer.Ordinal);
            return TaiweiGovernanceDecisions.CanExecuteDirect(action, office.Granted, pre, taintedRound);
        }
    }

    /// <summary>R-102. Configures daily thinking window slots (1–2), single model and request/token caps (off by default).</summary>
    public ThinkingWindowConfig ConfigureThinkingWindow(ThinkingWindowPatch patch)
    {
        var slots = (patch.WindowSlots ?? []).Where(IsValidSlot).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var reqCap = Math.Clamp(patch.DailyRequestCap ?? 4, 0, 50);
        var tokCap = Math.Clamp(patch.DailyTokenCap ?? 50_000L, 0, 2_000_000L);
        if (patch.Enabled && (slots.Length == 0 || string.IsNullOrWhiteSpace(patch.ModelId) || reqCap <= 0 || tokCap <= 0))
            throw new HostError("BAD_INPUT", 400);

        lock (gate)
        {
            RollThinkingDayLocked(clock.GetUtcNow());
            var cur = ledger.ThinkingWindow;
            var next = cur with
            {
                Enabled = patch.Enabled,
                WindowSlots = slots,
                ModelId = patch.Enabled ? patch.ModelId!.Trim() : cur.ModelId,
                DailyRequestCap = reqCap,
                DailyTokenCap = tokCap,
            };
            ledger = ledger with { ThinkingWindow = next };
            SaveLedgerLocked();
            return next;
        }
    }

    /// <summary>R-102. Reserves one read-only thinking-window call; rejects immediately when disabled, outside slot, or budget exhausted.</summary>
    public bool TryConsumeThinkingCall(bool taiweiEnabled, bool readOnlyIdentity, long estimatedTokens, out string reasonCode)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            RollThinkingDayLocked(now);
            var cfg = ledger.ThinkingWindow;
            var within = cfg.Enabled && IsWithinConfiguredWindow(now, cfg.WindowSlots);
            var reqRemaining = Math.Max(0, cfg.DailyRequestCap - cfg.RequestsUsedToday);
            var tokRemaining = Math.Max(0, cfg.DailyTokenCap - cfg.TokensUsedToday);
            var env = new ThinkingWindowEnvModel(
                TaiweiEnabled: taiweiEnabled,
                WindowConfigured: cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.ModelId) && cfg.WindowSlots.Length > 0,
                WithinWindow: within,
                BudgetRemaining: reqRemaining,
                TokenRemaining: tokRemaining,
                ReadOnlyIdentity: readOnlyIdentity);

            if (!TaiweiGovernanceDecisions.CanRunThinkingCall(env) || estimatedTokens > tokRemaining)
            {
                reasonCode = "THINKING_WINDOW_CLOSED";
                return false;
            }

            ledger = ledger with
            {
                ThinkingWindow = cfg with
                {
                    RequestsUsedToday = cfg.RequestsUsedToday + 1,
                    TokensUsedToday = cfg.TokensUsedToday + Math.Max(1, estimatedTokens),
                },
            };
            SaveLedgerLocked();
            reasonCode = "OK";
            return true;
        }
    }

    /// <summary>R-102 (Owner choice #3). Enables/disables external Git monitoring for a user-selected project.</summary>
    public ExternalGitProjectWatch SetExternalGitWatch(ExternalGitWatchInput input)
    {
        if (string.IsNullOrWhiteSpace(input.ProjectKey) || string.IsNullOrWhiteSpace(input.DirectoryPath))
            throw new HostError("BAD_INPUT", 400);
        lock (gate)
        {
            var list = ledger.WatchedGitProjects.ToList();
            var idx = list.FindIndex(p => p.ProjectKey == input.ProjectKey);
            ExternalGitProjectWatch item;
            if (idx >= 0)
            {
                item = list[idx] with
                {
                    DisplayName = string.IsNullOrWhiteSpace(input.DisplayName) ? list[idx].DisplayName : input.DisplayName.Trim(),
                    DirectoryPath = input.DirectoryPath,
                    Enabled = input.Enabled,
                };
                list[idx] = item;
            }
            else
            {
                item = new ExternalGitProjectWatch(
                    input.ProjectKey.Trim(),
                    string.IsNullOrWhiteSpace(input.DisplayName) ? Path.GetFileName(input.DirectoryPath) : input.DisplayName.Trim(),
                    input.DirectoryPath,
                    input.Enabled,
                    LastScannedAtMs: 0,
                    LastChangedFileCount: 0,
                    LastLocalCommitCount: 0,
                    LastSnapshotHash: null);
                list.Add(item);
            }
            ledger = ledger with { WatchedGitProjects = [.. list] };
            SaveLedgerLocked();
            return item;
        }
    }

    /// <summary>R-102 (Owner choice #3). Scans selected Git projects (worktrees + local-only commits, excluding pulled remote commits).
    /// Counts only; NEVER stores file paths or file content. Emits <c>project.files_changed</c> (<c>external_git</c>) on change.</summary>
    public ExternalGitScanOutcome[] ScanExternalGitProjects(EventCatalogCenter? eventCatalog = null, bool forceScan = false)
    {
        ExternalGitProjectWatch[] targets;
        var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        lock (gate)
        {
            targets = ledger.WatchedGitProjects
                .Where(p => TaiweiGovernanceDecisions.CanScanExternalGit(true, p.Enabled))
                .Where(p => forceScan || p.LastScannedAtMs == 0 || nowMs - p.LastScannedAtMs >= ExternalGitIntervalMs)
                .ToArray();
        }

        var outcomes = new List<ExternalGitScanOutcome>();
        foreach (var proj in targets)
        {
            var scan = InspectGitCountsOnly(proj.DirectoryPath);
            if (scan == null) continue;
            var (wtFiles, localCommits, digest) = scan.Value;
            var total = wtFiles + localCommits;
            bool changed;
            lock (gate)
            {
                var list = ledger.WatchedGitProjects.ToList();
                var idx = list.FindIndex(p => p.ProjectKey == proj.ProjectKey);
                if (idx < 0) continue;
                var prev = list[idx];
                changed = total > 0 && prev.LastSnapshotHash != digest;
                list[idx] = prev with
                {
                    LastScannedAtMs = nowMs,
                    LastChangedFileCount = wtFiles,
                    LastLocalCommitCount = localCommits,
                    LastSnapshotHash = digest,
                };
                ledger = ledger with { WatchedGitProjects = [.. list] };
                SaveLedgerLocked();
            }

            var outcome = new ExternalGitScanOutcome(proj.ProjectKey, wtFiles, localCommits, total, changed, digest);
            outcomes.Add(outcome);

            if (changed && eventCatalog != null)
            {
                eventCatalog.EmitEvent(new HostEventEnvelope(
                    EventId: "",
                    Kind: "project.files_changed",
                    OccurredAtMs: nowMs,
                    Pointer: $"longe://project/{proj.ProjectKey}",
                    ProjectKey: proj.ProjectKey,
                    ChangedFiles: true,
                    ChangedFileCount: total,
                    ChangeSource: "external_git"), isIncognito: false);
            }
        }
        return [.. outcomes];
    }

    /// <summary>Inspects a Git repo + all its worktrees for uncommitted file counts and local commits not reachable from any remote ref.
    /// Returns only counts and an opaque SHA-256 fingerprint—zero paths or content escape this method.</summary>
    internal static (int WorkingTreeFiles, int LocalOnlyCommits, string OpaqueHash)? InspectGitCountsOnly(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        var wtOut = RunGit(dir, "worktree", "list", "--porcelain");
        if (wtOut == null) return null;

        var worktrees = new List<string>();
        foreach (var line in wtOut.Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                var p = line["worktree ".Length..].Trim();
                if (Directory.Exists(p)) worktrees.Add(p);
            }
        }
        if (worktrees.Count == 0) worktrees.Add(dir);

        var totalWtFiles = 0;
        var localCommitShas = new HashSet<string>(StringComparer.Ordinal);
        var hashInput = new StringBuilder();

        foreach (var wt in worktrees)
        {
            var status = RunGit(wt, "status", "--porcelain=v1", "-uall");
            if (status != null)
            {
                var lines = status.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                totalWtFiles += lines.Length;
                // Hash the status output without storing or returning any path.
                hashInput.Append("wt:").Append(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(status)))).Append(';');
            }

            // Local-only commits: commits reachable from HEAD that are NOT reachable from any refs/remotes/* (excludes pulled remote commits).
            var localCommits = RunGit(wt, "rev-list", "HEAD", "--not", "--remotes");
            if (localCommits != null)
            {
                foreach (var sha in localCommits.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var s = sha.Trim();
                    if (s.Length >= 7) localCommitShas.Add(s);
                }
            }
        }

        foreach (var sha in localCommitShas.Order(StringComparer.Ordinal))
            hashInput.Append("c:").Append(sha).Append(';');

        var opaqueHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput.ToString())))[..16];
        return (totalWtFiles, localCommitShas.Count, opaqueHash);
    }

    internal static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>R-102 · S-104 · #376. Runs a short-lived local git inspection command with bounded timeout.</summary>
    internal static string? RunGit(string cwd, params string[] args) =>
        RunGit(cwd, DefaultGitTimeout, args);

    internal static string? RunGit(string cwd, TimeSpan timeout, params string[] args)
    {
        var gitArgs = new string[args.Length + 3];
        gitArgs[0] = "--no-optional-locks";
        gitArgs[1] = "-c";
        gitArgs[2] = "core.fsmonitor=false";
        args.CopyTo(gitArgs, 3);
        return RunProcess("git", cwd, gitArgs, timeout);
    }

    /// <summary>R-102 · S-104 · #376. Runs a subprocess synchronously via a ThreadPool offload so callers on a
    /// single-threaded <see cref="SynchronizationContext"/> cannot deadlock, while concurrently draining stdout/stderr
    /// and enforcing <paramref name="timeout"/> via process-tree termination.</summary>
    internal static string? RunProcess(
        string fileName,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) return null;
        return Task.Run(() => RunProcessAsync(fileName, workingDirectory, arguments, timeout))
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>R-102 · S-104 · #376. Concurrently drains stdout and stderr while waiting for exit under a strict
    /// timeout. Kills the entire process tree on timeout/cancellation and observes cancelled reader tasks to avoid
    /// pipe deadlocks, handle leaks, and unobserved task exceptions.</summary>
    internal static async Task<string?> RunProcessAsync(
        string fileName,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero || cancellationToken.IsCancellationRequested) return null;

        Process? proc = null;
        CancellationTokenSource? cts = null;
        Task<string>? stdoutTask = null;
        Task? stderrTask = null;
        var completed = false;

        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);

            proc = Process.Start(psi);
            if (proc == null) return null;

            try { proc.StandardInput.Close(); } catch { }

            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            // Drain stdout and stderr concurrently before awaiting exit so large stderr/stdout output
            // cannot fill OS pipe buffers and deadlock the child process.
            stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            stderrTask = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, cts.Token);

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.WaitAsync(cts.Token).ConfigureAwait(false);
            await stderrTask.WaitAsync(cts.Token).ConfigureAwait(false);

            completed = true;
            return proc.ExitCode == 0 ? stdout : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (proc != null)
            {
                if (!completed)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    try
                    {
                        using var reapCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                        await proc.WaitForExitAsync(reapCts.Token).ConfigureAwait(false);
                    }
                    catch { }
                }

                await Task.WhenAll(
                    ObserveAndIgnoreAsync(stdoutTask),
                    ObserveAndIgnoreAsync(stderrTask)).ConfigureAwait(false);
                proc.Dispose();
            }

            cts?.Dispose();
        }
    }

    private static async Task ObserveAndIgnoreAsync(Task? task)
    {
        if (task == null) return;
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            if (!task.IsCompleted)
            {
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private static bool IsValidSlot(string? slot)
    {
        if (string.IsNullOrWhiteSpace(slot)) return false;
        var parts = slot.Trim().Split('-');
        if (parts.Length != 2) return false;
        return TimeOnly.TryParseExact(parts[0], "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var s) &&
               TimeOnly.TryParseExact(parts[1], "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var e) &&
               s < e;
    }

    private bool IsWithinConfiguredWindow(DateTimeOffset nowUtc, string[] slots)
    {
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, timeZone).DateTime);
        foreach (var slot in slots)
        {
            var parts = slot.Split('-');
            if (parts.Length == 2 &&
                TimeOnly.TryParseExact(parts[0], "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var s) &&
                TimeOnly.TryParseExact(parts[1], "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var e) &&
                local >= s && local <= e)
                return true;
        }
        return false;
    }

    private void RollThinkingDayLocked(DateTimeOffset nowUtc)
    {
        var today = TimeZoneInfo.ConvertTime(nowUtc, timeZone).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (ledger.ThinkingWindow.LastBudgetDate != today)
        {
            ledger = ledger with
            {
                ThinkingWindow = ledger.ThinkingWindow with
                {
                    LastBudgetDate = today,
                    RequestsUsedToday = 0,
                    TokensUsedToday = 0,
                },
            };
        }
    }

    public static TaiweiActionKind? ParseAction(string? name) => name switch
    {
        "cold_review" => TaiweiActionKind.ColdReview,
        "host_verify_planned" => TaiweiActionKind.HostVerifyPlanned,
        "create_board_card" => TaiweiActionKind.CreateBoardCard,
        "external_send" => TaiweiActionKind.ExternalSend,
        "payment" => TaiweiActionKind.Payment,
        "git_merge" => TaiweiActionKind.GitMerge,
        "delete_resource" => TaiweiActionKind.DeleteResource,
        "external_publish" => TaiweiActionKind.ExternalPublish,
        "install_app" => TaiweiActionKind.InstallApp,
        "change_auth" => TaiweiActionKind.ChangeAuth,
        _ => null,
    };

    public static string ActionToName(TaiweiActionKind action) => action switch
    {
        TaiweiActionKind.ColdReview => "cold_review",
        TaiweiActionKind.HostVerifyPlanned => "host_verify_planned",
        TaiweiActionKind.CreateBoardCard => "create_board_card",
        TaiweiActionKind.ExternalSend => "external_send",
        TaiweiActionKind.Payment => "payment",
        TaiweiActionKind.GitMerge => "git_merge",
        TaiweiActionKind.DeleteResource => "delete_resource",
        TaiweiActionKind.ExternalPublish => "external_publish",
        TaiweiActionKind.InstallApp => "install_app",
        TaiweiActionKind.ChangeAuth => "change_auth",
        _ => "unknown",
    };

    private static OfficeAuthorityRecord[] DefaultOffices() =>
    [
        new("tianguan", "天官冢宰", "统筹、分派、督办、每日简报", false, []),
        new("dongguan", "冬官司空", "代码、文档、书稿修改与试排备卡", false, []),
        new("qiuguan",  "秋官司寇", "评审、核验、越权与异常（不改东西）", false, []),
    ];

    private TaiweiGovernanceLedger LoadLedger()
    {
        var path = Path.Combine(home, LedgerFile);
        if (!File.Exists(path)) return EmptyLedger();
        try
        {
            var loaded = DevelopmentProfile.Load<TaiweiGovernanceLedger>(home, LedgerFile, 512 * 1024);
            return loaded.Schema == 1 ? loaded : EmptyLedger();
        }
        catch { return EmptyLedger(); }
    }

    private static TaiweiGovernanceLedger EmptyLedger() => new(
        Schema: 1, Revision: 0,
        Offices: DefaultOffices(),
        ThinkingWindow: new ThinkingWindowConfig(false, [], null, 4, 50_000, null, 0, 0),
        WatchedGitProjects: []);

    private void SaveLedgerLocked()
    {
        ledger = ledger with { Revision = ledger.Revision + 1 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ledger, CoreJsonContext.Strict.TaiweiGovernanceLedger);
        if (storage != null) storage.Save(() => { DevelopmentProfile.Write(home, LedgerFile, bytes); return true; });
        else DevelopmentProfile.Write(home, LedgerFile, bytes);
    }
}
