namespace Longe.Agent;

/// <summary>Host R-100 · D-122 · #381. Strictly content-free structured signal emitted by AgentDesk
/// into Longe Host's <c>EventCatalogCenter</c>. Never carries session titles, file paths, commands,
/// prompts or answer body text; incognito sessions never emit any signal.</summary>
public sealed record AgentDeskEventSignal(
    string Kind,
    string Pointer,
    bool IsIncognito,
    string? ProjectKey = null,
    string? TerminalState = null,
    bool? ChangedFiles = null,
    bool? RanCheckAfterWrite = null,
    string? WaitingKind = null,
    int? ChangedFileCount = null,
    string? ChangeSource = null,
    string? CheckKind = null,
    bool? CheckPassed = null,
    int? UnresolvedFindingCount = null);

public sealed record WorkbenchEventSnapshotSignals(
    AgentDeskEventSignal[] WaitingSessions,
    AgentDeskEventSignal[] UncheckedEditedSessions,
    AgentDeskEventSignal[] UnresolvedChecks);

public sealed partial class AgentDesk
{
    /// <summary>Host R-100 · #381. Bound by Longe Host composition root to forward content-free workbench events.</summary>
    public Action<AgentDeskEventSignal>? OnHostEventSignal { get; set; }

    private void PostHostSignal(AgentDeskEventSignal signal)
    {
        if (signal.IsIncognito) return;
        var handler = OnHostEventSignal;
        if (handler == null) return;
        _ = Task.Run(() =>
        {
            try { handler(signal); }
            catch { /* Secondary event emission must never disrupt Workbench execution. */ }
        });
    }

    private void EmitTurnEndedSignal(Conversation s, string? taskId, JobState terminal, string? code)
    {
        if (s.Incognito || OnHostEventSignal == null) return;
        var projectKey = string.IsNullOrWhiteSpace(s.Workspace) ? null : s.Workspace;
        var pointer = $"longe://session/{s.Id}";
        var terminalState = terminal switch
        {
            JobState.Completed when string.Equals(code, "STEP_LIMIT", StringComparison.OrdinalIgnoreCase) => "step_limit",
            JobState.Completed when string.Equals(code, "BUDGET_LIMIT", StringComparison.OrdinalIgnoreCase) => "budget_limit",
            JobState.Completed => "completed",
            JobState.Stopped => "stopped",
            JobState.Interrupted => "interrupted",
            JobState.Declined => "declined",
            _ => "failed"
        };

        // Count changed files only (never paths or content) and whether a check ran after the last edit.
        var changedCount = 0;
        long lastWriteSeq = 0;
        long lastCheckSeq = 0;
        foreach (var ev in s.Events)
        {
            if (ev.Item.Kind == "workspaceDiff" && ev.Item.WorkspaceDiff is { } diff &&
                (taskId == null || ev.Item.Task == taskId))
            {
                changedCount = Math.Max(changedCount, diff.ChangedPaths.Length);
                if (diff.ChangedPaths.Length > 0 && ev.Seq > lastWriteSeq) lastWriteSeq = ev.Seq;
            }
            else if (ev.Item.Kind == "tool" && ev.Item.Code is "write_file" or "edit_file" or "apply_patch")
            {
                if (taskId == null || ev.Item.Task == taskId)
                    changedCount = Math.Max(changedCount, 1);
                if (ev.Seq > lastWriteSeq) lastWriteSeq = ev.Seq;
            }
            else if (ev.Item.Kind is "hostVerifyResult" or "coldReviewResult")
            {
                if (ev.Seq > lastCheckSeq) lastCheckSeq = ev.Seq;
            }
        }

        var changedFiles = changedCount > 0;
        var ranCheckAfterWrite = !changedFiles || lastCheckSeq > lastWriteSeq;
        PostHostSignal(new AgentDeskEventSignal(
            Kind: "turn.completed",
            Pointer: pointer,
            IsIncognito: false,
            ProjectKey: projectKey,
            TerminalState: terminalState,
            ChangedFiles: changedFiles,
            RanCheckAfterWrite: ranCheckAfterWrite));

        if (changedFiles)
        {
            PostHostSignal(new AgentDeskEventSignal(
                Kind: "project.files_changed",
                Pointer: projectKey != null ? $"longe://project/{projectKey}" : pointer,
                IsIncognito: false,
                ProjectKey: projectKey,
                ChangedFiles: true,
                ChangedFileCount: changedCount,
                ChangeSource: "workbench_turn"));
        }
    }

    private void EmitTurnWaitingSignal(Conversation s, string waitingKind)
    {
        if (s.Incognito || OnHostEventSignal == null) return;
        PostHostSignal(new AgentDeskEventSignal(
            Kind: "turn.waiting",
            Pointer: $"longe://session/{s.Id}",
            IsIncognito: false,
            ProjectKey: string.IsNullOrWhiteSpace(s.Workspace) ? null : s.Workspace,
            WaitingKind: waitingKind));
    }

    private void EmitCheckCompletedSignal(Conversation s, string checkKind, bool passed, int unresolvedFindingCount)
    {
        if (s.Incognito || OnHostEventSignal == null) return;
        PostHostSignal(new AgentDeskEventSignal(
            Kind: "check.completed",
            Pointer: $"longe://session/{s.Id}",
            IsIncognito: false,
            ProjectKey: string.IsNullOrWhiteSpace(s.Workspace) ? null : s.Workspace,
            CheckKind: checkKind,
            CheckPassed: passed,
            UnresolvedFindingCount: Math.Max(0, unresolvedFindingCount)));
    }

    /// <summary>Host R-100 · #381. Builds content-free current-state snapshot signals when a user consents to
    /// an event subscription (never backfills old events from disabled period; skips incognito &amp; excluded projects).</summary>
    public WorkbenchEventSnapshotSignals CollectEventSnapshotSignals(IReadOnlySet<string> excludedProjects)
    {
        lock (sync)
        {
            var waiting = new List<AgentDeskEventSignal>();
            var uncheckedEdited = new List<AgentDeskEventSignal>();
            var unresolvedChecks = new List<AgentDeskEventSignal>();
            if (closed) return new([], [], []);

            foreach (var sid in log.List())
            {
                Conversation? s;
                try { s = log.Read(sid); }
                catch { continue; }
                if (s == null || s.ReadOnly || s.Archived || s.Incognito) continue;
                var proj = string.IsNullOrWhiteSpace(s.Workspace) ? null : s.Workspace;
                if (proj != null && excludedProjects.Contains(proj)) continue;
                var ptr = $"longe://session/{s.Id}";

                if (s.Phase == JobState.Waiting)
                {
                    waiting.Add(new AgentDeskEventSignal(
                        Kind: "turn.waiting",
                        Pointer: ptr,
                        IsIncognito: false,
                        ProjectKey: proj,
                        WaitingKind: "approval"));
                }

                long lastWriteSeq = 0;
                long lastCheckSeq = 0;
                var lastCheckFailed = false;
                string? lastCheckKind = null;
                foreach (var ev in s.Events)
                {
                    if ((ev.Item.Kind == "workspaceDiff" && ev.Item.WorkspaceDiff is { ChangedPaths.Length: > 0 }) ||
                        (ev.Item.Kind == "tool" && ev.Item.Code is "write_file" or "edit_file" or "apply_patch"))
                    {
                        if (ev.Seq > lastWriteSeq) lastWriteSeq = ev.Seq;
                    }
                    else if (ev.Item.Kind == "hostVerifyResult" && ev.Item.HostVerify is { } hv)
                    {
                        if (ev.Seq > lastCheckSeq)
                        {
                            lastCheckSeq = ev.Seq;
                            lastCheckFailed = hv.Failed || hv.TimedOut;
                            lastCheckKind = "host_verify";
                        }
                    }
                    else if (ev.Item.Kind == "coldReviewResult")
                    {
                        if (ev.Seq > lastCheckSeq)
                        {
                            lastCheckSeq = ev.Seq;
                            lastCheckFailed = false;
                            lastCheckKind = "cold_review";
                        }
                    }
                }

                if (lastWriteSeq > 0 && lastCheckSeq < lastWriteSeq)
                {
                    uncheckedEdited.Add(new AgentDeskEventSignal(
                        Kind: "turn.completed",
                        Pointer: ptr,
                        IsIncognito: false,
                        ProjectKey: proj,
                        TerminalState: "completed",
                        ChangedFiles: true,
                        RanCheckAfterWrite: false));
                }

                if (lastCheckFailed && lastCheckKind != null)
                {
                    unresolvedChecks.Add(new AgentDeskEventSignal(
                        Kind: "check.completed",
                        Pointer: ptr,
                        IsIncognito: false,
                        ProjectKey: proj,
                        CheckKind: lastCheckKind,
                        CheckPassed: false,
                        UnresolvedFindingCount: 1));
                }
            }

            return new([.. waiting], [.. uncheckedEdited], [.. unresolvedChecks]);
        }
    }
}
