namespace Longe.Agent;

// Collaboration CR-30..CR-39 · #232 · #233.
// AgentDesk surface wiring for Lead Coordinator mode and Legion Standing Squads.
// All records persist on the single authoritative Journal (no second log).
internal sealed record LeadConfigureInput(
    string Session,
    AccessMode MaxChildAccessMode,
    string[] AllowedDestinations,
    int MaxBudgetRequests,
    long MaxBudgetTokens,
    bool ConfirmedByOwner,
    bool AllowParallelWorktrees = true,
    bool AllowDisjointLeases = true);

internal sealed record LeadDispatchInput(
    string Session,
    string ChildSession,
    LeadBrief Brief);

internal sealed record LeadStopInput(
    string Session,
    string Trigger = "lead_stop",
    string Reason = "USER_STOP");

internal sealed record LegionScanInput(string Session);

internal sealed record LegionConfirmInput(
    string Session,
    string SquadId,
    LegionRoleRoster Roster,
    LegionStandingOrders Orders,
    bool ConfirmedByOwner);

internal sealed record LegionVerifyInput(
    string Session,
    string? SquadId = null,
    string? RunId = null,
    string? BaseCommit = null,
    string[]? Commands = null,
    string? TargetWorkspace = null,
    bool Stop = false);

internal sealed record LegionAdoptInput(
    string Session,
    string SquadId,
    string RunId,
    string AdoptionState);

internal sealed record LeadStateView(string Session, string[] Tools, LeadPreGrant? PreGrant, bool Stopped,
    LeadGroupedSummary Grouped, LeadChildRef[] Children, LeadProgressActivity? Progress);
internal sealed record LeadConfigureReply(string Id, LeadPreGrant PreGrant, string[] Tools);
internal sealed record LeadDispatchReply(bool Accepted, string Code, LeadChildRef Child, LeadGroupedSummary Grouped);
internal sealed record LeadStopReply(LeadCascadeReceipt Receipt, LeadGroupedSummary Grouped, LeadProgressActivity? Progress);
internal sealed record LegionStateView(string Session, string RoleBoundaryNote, LegionJournalEvent? Config,
    LegionSettlementReport[] Reports, bool Verifying);
internal sealed record LegionVerifyReply(string RunId, bool Verifying);
internal sealed record LegionTarget(string Workspace, string Branch, string Path,
    [property: System.Text.Json.Serialization.JsonIgnore] string Parent = "");
internal sealed record LegionScanReply(LegionScaffoldPreview Preview, string RoleBoundaryNote, LegionTarget[] Targets);
internal sealed record LegionConfirmReply(LegionSquadConfig Config, string RoleBoundaryNote);

public sealed partial class AgentDesk
{
    private readonly Dictionary<string, LeadCoordinatorService> leadCoordinators = new(StringComparer.Ordinal);
    private readonly LegionSquadService legionSquads = new(TimeProvider.System);

    private LeadCoordinatorService GetOrCreateLead(string sessionId)
    {
        if (!leadCoordinators.TryGetValue(sessionId, out var svc))
        {
            svc = new LeadCoordinatorService(sessionId, "lead-" + sessionId, TimeProvider.System);
            // Replay existing Lead configuration/briefs/statuses from Journal on reopen.
            try
            {
                var s = log.Read(sessionId);
                foreach (var entry in s.OwnEvents)
                {
                    var ev = entry.Item.LeadEvent;
                    if (ev == null) continue;
                    if (ev.Action == "configure" && ev.CeilingMode is { } ceil && ev.AllowedDestinations is { Length: > 0 } dests &&
                        ev.MaxBudgetRequests > 0 && ev.MaxBudgetTokens > 0)
                    {
                        svc.ConfigurePreGrant(new LeadPreGrant(
                            ceil, dests, ev.MaxBudgetRequests, ev.MaxBudgetTokens, true, entry.Time,
                            ev.AllowParallelWorktrees, ev.AllowDisjointLeases), fromTrustedSurface: true);
                    }
                    else if (ev.Action == "dispatch" && ev.ChildSessionId is { Length: > 0 } cid && ev.Brief is { } brief)
                    {
                        svc.Dispatch(cid, brief, callerIsLead: true);
                    }
                    else if (ev.Action == "status" && ev.ChildSessionId is { Length: > 0 } sid &&
                             Enum.TryParse<LeadChildState>(ev.Status, ignoreCase: true, out var st))
                    {
                        svc.UpdateStatus(sid, st, ev.Summary);
                    }
                    else if (ev.Action == "cascade" && Enum.TryParse<LeadCascadeTrigger>(ev.Trigger, ignoreCase: true, out var trig))
                    {
                        svc.CascadeCancel(trig, ev.Summary ?? "REPLAY");
                    }
                }
            }
            catch (DeskError) { }
            leadCoordinators[sessionId] = svc;
        }
        return svc;
    }

    private object LeadState(SessionInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        var svc = GetOrCreateLead(s.Id);
        var summary = svc.BuildGroupedSummary();
        return new LeadStateView(s.Id, LeadToolCatalog.AllowedNames, svc.PreGrant, svc.IsStopped,
            summary, svc.ListChildren(), LeadAgUiProgressProjection.Current(s, svc));
    }

    private object LeadConfigure(LeadConfigureInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        var svc = GetOrCreateLead(s.Id);
        var grant = svc.ConfigurePreGrant(
            new LeadPreGrant(
                input.MaxChildAccessMode,
                input.AllowedDestinations,
                input.MaxBudgetRequests,
                input.MaxBudgetTokens,
                input.ConfirmedByOwner,
                Now,
                input.AllowParallelWorktrees,
                input.AllowDisjointLeases),
            fromTrustedSurface: true);
        log.Append(s, new Note(
            "leadBrief",
            $"已预授子线程权限上限：{ProjectTools.AccessMeta(grant.MaxChildAccessMode).Label}",
            LeadEvent: new LeadJournalEvent(
                "configure",
                CeilingMode: grant.MaxChildAccessMode,
                AllowedDestinations: grant.AllowedDestinations,
                MaxBudgetRequests: grant.MaxBudgetRequests,
                MaxBudgetTokens: grant.MaxBudgetTokens,
                AllowParallelWorktrees: grant.AllowParallelWorktrees,
                AllowDisjointLeases: grant.AllowDisjointLeases)));
        return new LeadConfigureReply(s.Id, grant, LeadToolCatalog.AllowedNames);
    }

    private object LeadDispatch(LeadDispatchInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        var svc = GetOrCreateLead(s.Id);
        var registered = managedWorktrees.Load()
            .Where(w => w.IsManagedByLonge && w.CleanedAt == null && w.ParentWorkspaceId == s.Workspace)
            .Select(w => WorktreeAutoCleanup.Normalize(w.WorktreePath))
            .ToHashSet(StringComparer.Ordinal);
        var result = svc.Dispatch(input.ChildSession, input.Brief, callerIsLead: true, registeredWorktreePaths: registered);
        if (!result.Accepted)
            throw new DeskError(result.Code);
        log.Append(s, new Note(
            "leadBrief",
            $"派发子线程 {result.Child!.PointerUri}：{LeadSummaryClip.Clip(input.Brief.Goal)}",
            LeadEvent: new LeadJournalEvent(
                "dispatch",
                ChildSessionId: result.Child.ChildSessionId,
                PointerUri: result.Child.PointerUri,
                Status: result.Child.Status.ToString(),
                EffectiveMode: result.EffectiveMode,
                Brief: input.Brief)));
        return new LeadDispatchReply(result.Accepted, result.Code, result.Child, svc.BuildGroupedSummary());
    }

    private object LeadStop(LeadStopInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        var svc = GetOrCreateLead(s.Id);
        var trigger = input.Trigger switch
        {
            "budget_exhausted" => LeadCascadeTrigger.BudgetExhausted,
            "watchdog_halt" => LeadCascadeTrigger.WatchdogHalt,
            _ => LeadCascadeTrigger.LeadStop
        };
        var receipt = svc.CascadeCancel(trigger, input.Reason);
        log.Append(s, new Note(
            "leadCascade",
            $"原子级联中止：已完工 {receipt.CompletedWithReceipt.Length}，已中止 {receipt.CascadeCancelled.Length}，撤回审批 {receipt.RetractedApprovalIds.Length}",
            LeadEvent: new LeadJournalEvent(
                "cascade",
                Summary: input.Reason,
                Trigger: trigger.ToString(),
                CompletedWithReceipt: receipt.CompletedWithReceipt,
                CascadeCancelled: receipt.CascadeCancelled,
                RetractedApprovalIds: receipt.RetractedApprovalIds,
                ReapedProcessCount: receipt.ReapedProcessIds.Length)));
        return new LeadStopReply(receipt, svc.BuildGroupedSummary(), LeadAgUiProgressProjection.Current(s, svc, receipt));
    }

    // CR-35. Share only confirmed project configuration, never another session's run receipts.
    internal static LegionJournalEvent? ProjectSquad(Journal journal, Conversation session, string? squadId = null)
    {
        if (session.Workspace.Length == 0) return null;
        Entry? latest = null;
        foreach (var id in journal.List())
        {
            if (journal.IsDeletionReserved(id)) continue;
            Conversation source;
            if (id == session.Id) source = session;
            else
            {
                if (session.Incognito || session.Tutorial) continue;
                try { source = journal.Read(id); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError or System.Text.Json.JsonException)
                {
                    continue;
                }
                if (source.Incognito || source.Tutorial || source.Workspace != session.Workspace) continue;
            }
            var confirmed = source.OwnEvents.LastOrDefault(e =>
                e.Item.LegionEvent is { Action: "confirm", ConfirmedByOwner: true } config &&
                config.Workspace == session.Workspace && (squadId == null || config.SquadId == squadId));
            if (confirmed != null && (latest == null || confirmed.Time >= latest.Time)) latest = confirmed;
        }
        return latest?.Item.LegionEvent;
    }

    private object LegionState(SessionInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        var events = s.OwnEvents.Where(e => e.Item.LegionEvent != null).Select(e => e.Item.LegionEvent!).ToArray();
        var latestConfig = ProjectSquad(log, s);
        var runs = events.Where(e => !string.IsNullOrEmpty(e.RunId) && !string.IsNullOrEmpty(e.SquadId))
            .DistinctBy(e => (e.SquadId, e.RunId));
        var reports = runs.Select(first =>
        {
            var form = Enum.TryParse<LegionFormation>(first.Formation, true, out var f) ? f : LegionFormation.Relay;
            return LegionSquadService.BuildSettlementReport(first.RunId!, first.SquadId!, form, s.OwnEvents);
        }).ToArray();
        return new LegionStateView(s.Id, LegionRoleRoster.RevRoleBoundaryNote, latestConfig, reports,
            activeHostVerifies.ContainsKey(s.Id));
    }

    // CR-37. Resolve owner selections against the live registry, never a client path.
    internal static IEnumerable<LegionTarget> LegionTargets(IEnumerable<ManagedWorktreeEntry> trees,
        string workspace, string root)
    {
        foreach (var tree in trees)
        {
            if (!tree.IsManagedByLonge || tree.CleanedAt != null) continue;
            var target = tree.EffectiveWorkspaceId ?? tree.WorkspaceId;
            var path = WorktreeAutoCleanup.Normalize(tree.WorktreePath);
            var parent = WorktreeAutoCleanup.Normalize(tree.ParentRootPath);
            var current = WorktreeAutoCleanup.Normalize(root);
            if (!(workspace == target && current == path) &&
                !(workspace == tree.ParentWorkspaceId && current == parent)) continue;
            if (WorktreeAutoCleanup.TrustedRoot(parent, tree.ParentWorkspaceId) &&
                WorktreeAutoCleanup.TrustedRoot(path, target) && WorktreeAutoCleanup.TrustedLink(parent, path))
                yield return new LegionTarget(target, tree.BranchName, path, parent);
        }
    }

    private object LegionScan(LegionScanInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        if (s.Workspace.Length == 0 || !TryGetPresentWorkspace(s.Workspace, false, out var root))
            throw new DeskError("FOLDER");
        var pool = new List<string> { "longe" };
        pool.AddRange(adapters.Values.OfType<LocalAgent>().Where(a => a.Running).Select(a => LocalAgents.Prefix + a.Kind.Id));
        var preview = LegionScanner.ScanProject(root, pool);
        return new LegionScanReply(preview, LegionRoleRoster.RevRoleBoundaryNote,
            LegionTargets(managedWorktrees.Load(), s.Workspace, root).ToArray());
    }

    private object LegionConfirm(LegionConfirmInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (s.Workspace.Length == 0 || !TryGetPresentWorkspace(s.Workspace, false, out var root))
            throw new DeskError("FOLDER");
        var preview = new LegionScaffoldPreview(root, [], input.Orders.FrozenVerifyCommands, input.Roster, input.Orders);
        var config = legionSquads.ConfirmSquad(input.SquadId, preview, input.ConfirmedByOwner, input.Roster, input.Orders);
        log.Append(s, new Note(
            "legionConfig",
            $"已确认 Legion 小队 {config.SquadId}（rev 异构：{config.Roster.RevIsHeterogeneous}）",
            LegionEvent: new LegionJournalEvent(
                "confirm",
                SquadId: config.SquadId,
                ConfirmedByOwner: true,
                Roster: config.Roster,
                Workspace: s.Workspace,
                Orders: config.Orders)));
        return new LegionConfirmReply(config, LegionRoleRoster.RevRoleBoundaryNote);
    }

    // CA-49. A settlement key must never inherit adoption from another worktree.
    internal static void RequireLegionRunTarget(IEnumerable<Entry> entries, string squadId, string runId, string target)
    {
        if (entries.Any(e => e.Item.LegionEvent is { Action: "verify" } receipt &&
            receipt.SquadId == squadId && receipt.RunId == runId && receipt.Workspace != target))
            throw new DeskError("LEGION_RUN_TARGET_CONFLICT");
    }

    private object LegionVerify(LegionVerifyInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        if (input.Stop)
        {
            CancelHostVerify(s.Id);
            return new LegionVerifyReply("", activeHostVerifies.ContainsKey(s.Id));
        }
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (!projectTools || s.Tutorial) throw new DeskError("DENIED");
        if (s.Busy || IsSessionBusy(s.Id)) throw new DeskError("BUSY");
        binding.Space.RequireRequest();
        // CR-35/31: squad names (especially "default") are reused across projects.
        var saved = ProjectSquad(log, s, input.SquadId ?? throw new DeskError("BAD_INPUT"));
        if (saved?.Orders == null) throw new DeskError("NOT_FOUND");
        if (string.IsNullOrWhiteSpace(input.RunId)) throw new DeskError("BAD_INPUT");
        if (s.Workspace.Length == 0 || !TryGetPresentWorkspace(s.Workspace, false, out var root))
            throw new DeskError("FOLDER");
        var target = LegionTargets(managedWorktrees.Load(), s.Workspace, root)
            .FirstOrDefault(t => t.Workspace == (input.TargetWorkspace ?? s.Workspace));
        if (target == null) throw new DeskError("DENIED");
        RequireLegionRunTarget(s.OwnEvents, input.SquadId, input.RunId, target.Workspace);
        if (input.Commands != null && !input.Commands.SequenceEqual(saved.Orders.FrozenVerifyCommands, StringComparer.Ordinal))
            throw new DeskError("DENIED");
        // CR-37. The suite can take many minutes, so it never runs under the desk lock.
        var run = new HostVerifyRun(Wire.Id());
        activeHostVerifies[s.Id] = run;
        var worker = Task.Run(() => RunLegionVerifyAsync(s, saved.Orders, target, input.SquadId, input.RunId, input.BaseCommit, run));
        workers.Add(worker);
        _ = worker.ContinueWith(t => { lock (sync) { workers.Remove(t); } }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new LegionVerifyReply(run.RunId, true);
    }

    private async Task RunLegionVerifyAsync(Conversation s, LegionStandingOrders orders, LegionTarget target,
        string squadId, string runId, string? baseCommit, HostVerifyRun run)
    {
        var token = run.Cancel.Token;
        try
        {
            LegionHostVerifyVerdict? verdict = null;
            try
            {
                var fork = LegionSquadService.ForkPoint(target.Parent, target.Path);
                verdict = await legionSquads.RunHostFrozenVerifyAsync(orders, target.Path,
                    string.IsNullOrWhiteSpace(baseCommit) ? fork : baseCommit.Trim(), forkPoint: fork, ct: token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or
                InvalidOperationException or System.ComponentModel.Win32Exception) { }
            lock (sync)
            {
                if (closed || token.IsCancellationRequested) return;
                // An unfinished rerun must not leave an earlier pass standing.
                var label = verdict?.Label ?? "宿主客观验收未能完成，请核对基线提交和工作树。";
                try
                {
                    log.Append(s, new Note(
                        "legionVerify",
                        label,
                        LegionEvent: new LegionJournalEvent(
                            "verify",
                            SquadId: squadId,
                            RunId: runId,
                            Workspace: target.Workspace,
                            VerifyVerdict: (verdict?.Verdict ?? GateVerifyVerdict.ObjectiveFail).ToString(),
                            VerifyLabel: label,
                            TouchedProtectedPaths: verdict?.TouchedProtectedPaths)));
                }
                catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException) { }
            }
        }
        finally
        {
            lock (sync)
            {
                run.MarkFinished();
                if (activeHostVerifies.TryGetValue(s.Id, out var live) && ReferenceEquals(live, run))
                    activeHostVerifies.Remove(s.Id);
                run.Cancel.Dispose();
            }
        }
    }

    private object LegionAdopt(LegionAdoptInput input)
    {
        var s = log.Read(Wire.RequireId(input.Session));
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (input.AdoptionState is not ("adopted" or "rejected" or "pending"))
            throw new DeskError("BAD_INPUT");
        if (!s.OwnEvents.Any(e => e.Item.LegionEvent is { Action: "verify" } ev &&
            ev.SquadId == input.SquadId && ev.RunId == input.RunId))
            throw new DeskError("NOT_FOUND");
        log.Append(s, new Note(
            "legionReport",
            $"小队交付采纳状态：{input.AdoptionState}",
            LegionEvent: new LegionJournalEvent(
                "adopt",
                SquadId: input.SquadId,
                RunId: input.RunId,
                AdoptionState: input.AdoptionState)));
        return LegionState(new SessionInput(s.Id));
    }
}
