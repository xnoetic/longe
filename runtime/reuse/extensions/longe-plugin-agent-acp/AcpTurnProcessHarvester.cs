using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace LongePlugins.AgentAcp;

internal sealed record ProcessSnapshotEntry(
    int Pid,
    int Ppid,
    int Pgid,
    uint Uid,
    DateTimeOffset StartedAtUtc,
    string Executable);

internal sealed record HarvestPlan(
    int[] TargetPgids,
    int[] TargetPids,
    int SkippedBaselineCount,
    int SkippedWrapGuardCount);

internal sealed record HarvesterReport(
    bool Supported,
    int[] KilledPgids,
    int[] KilledPids,
    int SkippedBaselineCount,
    int SkippedWrapGuardCount,
    int[] SurvivingPids,
    string PlatformNote);

/// <summary>
/// R-54 (#231). POSIX process-tree baseline diff + independent PGID killpg Stop harvester.
/// Tracks newly created process groups (pgid != executorPgid) during a turn so that even if an
/// intermediate shell exits and reparents grandchildren to PPID=1, Stop reaps the entire group cleanly.
/// Validates process start time (&gt;= turnStartedAt floored to seconds) and current UID against PID wrap.
/// Preserves baseline resident infrastructure (app-server, long-lived MCP, node_repl).
/// Windows is explicitly marked outsideScope.
/// </summary>
internal sealed class AcpTurnProcessHarvester : IDisposable
{
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private static readonly string[] ResidentInfraTokens = ["app-server", "mcp-server", "node_repl"];

    private readonly int _executorPid;
    private readonly uint _currentUid;
    private readonly TimeSpan _gracePeriod;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, ProcessSnapshotEntry> _baseline = new();
    private readonly HashSet<int> _trackedPgids = [];
    private readonly HashSet<int> _trackedPids = [];
    private int _executorPgid;
    private DateTimeOffset _turnStartedFloorUtc;
    private Timer? _sampler;
    private bool _active;

    internal AcpTurnProcessHarvester(int executorPid, TimeSpan? gracePeriod = null)
    {
        _executorPid = executorPid;
        _currentUid = OperatingSystem.IsWindows() ? 0u : GetUid();
        _gracePeriod = gracePeriod ?? TimeSpan.FromSeconds(2);
    }

    internal static bool IsSupportedPlatform => !OperatingSystem.IsWindows();

    internal void BeginTurn(DateTimeOffset? now = null)
    {
        if (!IsSupportedPlatform || _executorPid <= 0) return;
        var started = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        // `ps lstart` has 1-second resolution: floor to the second so a child spawned within the same
        // second as turn start is never falsely rejected by the PID-wrap guard.
        var floor = new DateTimeOffset(started.Year, started.Month, started.Day,
            started.Hour, started.Minute, started.Second, TimeSpan.Zero);
        var table = CaptureProcessTable();
        lock (_gate)
        {
            _baseline.Clear();
            _trackedPgids.Clear();
            _trackedPids.Clear();
            _turnStartedFloorUtc = floor;
            _executorPgid = table.FirstOrDefault(p => p.Pid == _executorPid)?.Pgid ?? 0;
            foreach (var desc in CollectDescendants(table, _executorPid))
                _baseline[desc.Pid] = desc;
            _active = true;
            _sampler?.Dispose();
            _sampler = new Timer(_ => SampleOnce(), null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100));
        }
    }

    internal void SampleOnce()
    {
        if (!IsSupportedPlatform) return;
        lock (_gate)
        {
            if (!_active) return;
        }
        var table = CaptureProcessTable();
        lock (_gate)
        {
            if (!_active) return;
            RecordNewGroupsLocked(table);
        }
    }

    internal void EndTurn()
    {
        lock (_gate)
        {
            _active = false;
            _sampler?.Dispose();
            _sampler = null;
        }
    }

    internal async ValueTask<HarvesterReport> HarvestAsync(CancellationToken cancellation = default)
    {
        if (!IsSupportedPlatform)
            return new HarvesterReport(false, [], [], 0, 0, [], "windows_outside_scope");

        int executorPgid;
        DateTimeOffset turnFloor;
        Dictionary<int, ProcessSnapshotEntry> baselineCopy;
        HashSet<int> trackedPgids;
        HashSet<int> trackedPids;

        lock (_gate)
        {
            _active = false;
            _sampler?.Dispose();
            _sampler = null;
            var latest = CaptureProcessTable();
            RecordNewGroupsLocked(latest);
            executorPgid = _executorPgid;
            turnFloor = _turnStartedFloorUtc;
            baselineCopy = new Dictionary<int, ProcessSnapshotEntry>(_baseline);
            trackedPgids = [.. _trackedPgids];
            trackedPids = [.. _trackedPids];
        }

        var initial = CaptureProcessTable();
        var plan = EvaluateTargets(
            initial, _executorPid, executorPgid, _currentUid, turnFloor,
            baselineCopy.Keys.ToHashSet(), trackedPgids, trackedPids);

        var killedPgids = new List<int>();
        var killedPids = new List<int>();

        foreach (var pgid in plan.TargetPgids)
        {
            if (SendProcessGroupSignal(pgid, SigTerm))
                killedPgids.Add(pgid);
        }
        foreach (var pid in plan.TargetPids)
        {
            if (SendProcessSignal(pid, SigTerm))
                killedPids.Add(pid);
        }

        if (plan.TargetPgids.Length > 0 || plan.TargetPids.Length > 0)
        {
            var deadline = Environment.TickCount64 + Math.Max(50, (long)_gracePeriod.TotalMilliseconds);
            while (Environment.TickCount64 < deadline && !cancellation.IsCancellationRequested)
            {
                await Task.Delay(25, cancellation).ConfigureAwait(false);
                var checkTable = CaptureProcessTable();
                var remaining = EvaluateTargets(
                    checkTable, _executorPid, executorPgid, _currentUid, turnFloor,
                    baselineCopy.Keys.ToHashSet(), trackedPgids, trackedPids);
                if (remaining.TargetPgids.Length == 0 && remaining.TargetPids.Length == 0)
                    break;
            }

            // Re-validate UID & start time immediately before escalating to SIGKILL.
            var afterGrace = CaptureProcessTable();
            var survivorsPlan = EvaluateTargets(
                afterGrace, _executorPid, executorPgid, _currentUid, turnFloor,
                baselineCopy.Keys.ToHashSet(), trackedPgids, trackedPids);

            foreach (var pgid in survivorsPlan.TargetPgids)
            {
                SendProcessGroupSignal(pgid, SigKill);
                if (!killedPgids.Contains(pgid)) killedPgids.Add(pgid);
            }
            foreach (var pid in survivorsPlan.TargetPids)
            {
                SendProcessSignal(pid, SigKill);
                if (!killedPids.Contains(pid)) killedPids.Add(pid);
            }

            if (survivorsPlan.TargetPgids.Length > 0 || survivorsPlan.TargetPids.Length > 0)
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
        }

        var finalTable = CaptureProcessTable();
        var finalRemaining = EvaluateTargets(
            finalTable, _executorPid, executorPgid, _currentUid, turnFloor,
            baselineCopy.Keys.ToHashSet(), trackedPgids, trackedPids);
        var survivingPids = finalTable
            .Where(p => finalRemaining.TargetPids.Contains(p.Pid) || finalRemaining.TargetPgids.Contains(p.Pgid))
            .Select(p => p.Pid)
            .Distinct()
            .ToArray();

        return new HarvesterReport(
            Supported: true,
            KilledPgids: [.. killedPgids],
            KilledPids: [.. killedPids],
            SkippedBaselineCount: plan.SkippedBaselineCount,
            SkippedWrapGuardCount: plan.SkippedWrapGuardCount,
            SurvivingPids: survivingPids,
            PlatformNote: "posix_killpg");
    }

    /// <summary>
    /// Pure, deterministic target planner used for both live reaping and PID-wrap/baseline unit tests.
    /// </summary>
    internal static HarvestPlan EvaluateTargets(
        IReadOnlyList<ProcessSnapshotEntry> table,
        int executorPid,
        int executorPgid,
        uint currentUid,
        DateTimeOffset turnStartedFloorUtc,
        IReadOnlySet<int> baselinePids,
        IReadOnlySet<int> trackedPgids,
        IReadOnlySet<int> trackedPids)
    {
        var skippedBaseline = 0;
        var skippedWrap = 0;
        var currentDescendants = CollectDescendants(table, executorPid).Select(p => p.Pid).ToHashSet();

        var candidatePgids = new HashSet<int>();
        foreach (var pgid in trackedPgids)
            if (pgid > 1 && pgid != executorPgid)
                candidatePgids.Add(pgid);
        foreach (var proc in table)
            if (currentDescendants.Contains(proc.Pid) && !baselinePids.Contains(proc.Pid)
                && proc.Pgid > 1 && proc.Pgid != executorPgid)
                candidatePgids.Add(proc.Pgid);

        var safePgids = new List<int>();
        var individualPids = new HashSet<int>();

        foreach (var pgid in candidatePgids)
        {
            var members = table.Where(p => p.Pgid == pgid).ToArray();
            if (members.Length == 0) continue;

            var groupUnsafe = false;
            var hasKillable = false;
            foreach (var m in members)
            {
                if (m.Pid == executorPid || baselinePids.Contains(m.Pid) || IsResidentInfra(m.Executable))
                {
                    skippedBaseline++;
                    groupUnsafe = true;
                    continue;
                }
                if (m.Uid != currentUid || m.StartedAtUtc < turnStartedFloorUtc)
                {
                    skippedWrap++;
                    groupUnsafe = true;
                    continue;
                }
                hasKillable = true;
            }

            if (!hasKillable) continue;
            if (!groupUnsafe)
            {
                safePgids.Add(pgid);
            }
            else
            {
                // Group contains a baseline/infra or wrap-guarded process; target only validated new PIDs individually.
                foreach (var m in members)
                {
                    if (m.Pid == executorPid || baselinePids.Contains(m.Pid) || IsResidentInfra(m.Executable)) continue;
                    if (m.Uid != currentUid || m.StartedAtUtc < turnStartedFloorUtc) continue;
                    individualPids.Add(m.Pid);
                }
            }
        }

        // Handle newly added descendants or tracked PIDs sharing executorPgid (never killpg(executorPgid)!).
        var coveredPgids = safePgids.ToHashSet();
        foreach (var proc in table)
        {
            if (coveredPgids.Contains(proc.Pgid)) continue;
            if (!currentDescendants.Contains(proc.Pid) && !trackedPids.Contains(proc.Pid)) continue;
            if (proc.Pid == executorPid || baselinePids.Contains(proc.Pid) || IsResidentInfra(proc.Executable))
            {
                skippedBaseline++;
                continue;
            }
            if (proc.Uid != currentUid || proc.StartedAtUtc < turnStartedFloorUtc)
            {
                skippedWrap++;
                continue;
            }
            individualPids.Add(proc.Pid);
        }

        return new HarvestPlan([.. safePgids], [.. individualPids], skippedBaseline, skippedWrap);
    }

    internal static bool IsResidentInfra(string executable)
    {
        if (string.IsNullOrEmpty(executable)) return false;
        var name = Path.GetFileName(executable);
        foreach (var token in ResidentInfraTokens)
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private void RecordNewGroupsLocked(IReadOnlyList<ProcessSnapshotEntry> table)
    {
        foreach (var desc in CollectDescendants(table, _executorPid))
        {
            if (_baseline.ContainsKey(desc.Pid) || IsResidentInfra(desc.Executable)) continue;
            if (desc.Uid != _currentUid || desc.StartedAtUtc < _turnStartedFloorUtc) continue;
            _trackedPids.Add(desc.Pid);
            if (desc.Pgid > 1 && desc.Pgid != _executorPgid)
                _trackedPgids.Add(desc.Pgid);
        }

        // Also catch newly spawned grandchildren whose intermediate parent already exited between ticks,
        // as long as their PGID is already tracked.
        foreach (var proc in table)
        {
            if (_trackedPgids.Contains(proc.Pgid) && proc.Pgid != _executorPgid
                && proc.Pid != _executorPid && !_baseline.ContainsKey(proc.Pid)
                && !IsResidentInfra(proc.Executable)
                && proc.Uid == _currentUid && proc.StartedAtUtc >= _turnStartedFloorUtc)
            {
                _trackedPids.Add(proc.Pid);
            }
        }
    }

    internal static List<ProcessSnapshotEntry> CollectDescendants(IReadOnlyList<ProcessSnapshotEntry> table, int rootPid)
    {
        var byParent = new Dictionary<int, List<ProcessSnapshotEntry>>();
        foreach (var entry in table)
        {
            if (!byParent.TryGetValue(entry.Ppid, out var list))
                byParent[entry.Ppid] = list = [];
            list.Add(entry);
        }
        var result = new List<ProcessSnapshotEntry>();
        var queue = new Queue<int>();
        var visited = new HashSet<int> { rootPid };
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!byParent.TryGetValue(cur, out var children)) continue;
            foreach (var child in children)
            {
                if (visited.Add(child.Pid))
                {
                    result.Add(child);
                    queue.Enqueue(child.Pid);
                }
            }
        }
        return result;
    }

    internal static List<ProcessSnapshotEntry> ParsePsOutput(string output)
    {
        var list = new List<ProcessSnapshotEntry>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            // Format: pid ppid pgid uid ddd MMM d HH:mm:ss yyyy comm...
            var idx = 0;
            var tokens = new string[9];
            var ok = true;
            for (var t = 0; t < 9; t++)
            {
                while (idx < line.Length && char.IsWhiteSpace(line[idx])) idx++;
                var start = idx;
                while (idx < line.Length && !char.IsWhiteSpace(line[idx])) idx++;
                if (idx == start) { ok = false; break; }
                tokens[t] = line[start..idx];
            }
            if (!ok) continue;
            if (!int.TryParse(tokens[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) continue;
            if (!int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid)) continue;
            if (!int.TryParse(tokens[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pgid)) continue;
            if (!uint.TryParse(tokens[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid)) continue;
            var startStr = $"{tokens[4]} {tokens[5]} {tokens[6]} {tokens[7]} {tokens[8]}";
            if (!DateTime.TryParseExact(startStr,
                    ["ddd MMM d HH:mm:ss yyyy", "ddd MMM dd HH:mm:ss yyyy"],
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var localStart))
                continue;
            var comm = idx < line.Length ? line[idx..].Trim() : "";
            list.Add(new ProcessSnapshotEntry(pid, ppid, pgid, uid, localStart.ToUniversalTime(), comm));
        }
        return list;
    }

    private static List<ProcessSnapshotEntry> CaptureProcessTable()
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/ps")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-axo");
            psi.ArgumentList.Add("pid=,ppid=,pgid=,uid=,lstart=,comm=");
            psi.Environment["LC_ALL"] = "C";
            psi.Environment["LANG"] = "C";
            using var proc = Process.Start(psi);
            if (proc == null) return [];
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(); } catch { }
                return [];
            }
            return proc.ExitCode == 0 ? ParsePsOutput(stdout) : [];
        }
        catch
        {
            return [];
        }
    }

    private static bool SendProcessGroupSignal(int pgid, int signal)
    {
        if (pgid <= 1) return false;
        return Kill(-pgid, signal) == 0;
    }

    private static bool SendProcessSignal(int pid, int signal)
    {
        if (pid <= 1) return false;
        return Kill(pid, signal) == 0;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int sig);

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    public void Dispose() => EndTurn();
}
