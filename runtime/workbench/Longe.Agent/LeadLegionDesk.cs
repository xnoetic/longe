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
    LeadGroupedSummary Grouped, LeadChildRef[] Children);
internal sealed record LeadConfigureReply(string Id, LeadPreGrant PreGrant, string[] Tools);
internal sealed record LeadDispatchReply(bool Accepted, string Code, LeadChildRef Child, LeadGroupedSummary Grouped);
internal sealed record LeadStopReply(LeadCascadeReceipt Receipt, LeadGroupedSummary Grouped);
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

    private static bool IsLeadSession(Conversation s) =>
        !s.Tutorial && s.OwnEvents.Any(e => e.Item.LeadEvent is { Action: "configure" });

    private void CancelLeadChildFromCascade(string childSessionId, string reason)
    {
        lock (sync)
        {
            if (active.TryGetValue(childSessionId, out var childJob))
                Cancel(childJob, reason);
        }
    }

    private void SyncLeadChildLiveStateLocked(LeadCoordinatorService svc, string childSessionId)
    {
        var cur = svc.GetChild(childSessionId);
        if (cur == null || cur.Status == LeadChildState.CascadeCancelled) return;
        if (active.TryGetValue(childSessionId, out var liveJob))
        {
            if (liveJob.Pending is { } pending)
                svc.UpdateStatus(childSessionId, LeadChildState.NeedsYou, pending.Text, pending.Id);
            else if (cur.Status is LeadChildState.Starting or LeadChildState.Idle or LeadChildState.NeedsYou)
                svc.UpdateStatus(childSessionId, LeadChildState.Working);
            return;
        }
        Conversation? childSession = null;
        try { childSession = log.Read(childSessionId); }
        catch (DeskError) { return; }
        if (childSession == null || childSession.Busy) return;
        var lastTurn = childSession.Events.LastOrDefault(Conversation.Ended);
        if (lastTurn == null) return;
        var clipped = LeadSummaryClip.Clip(lastTurn.Item.Text);
        if (cur.Status is LeadChildState.Starting or LeadChildState.Working or LeadChildState.NeedsYou)
        {
            if (lastTurn.Item.Phase == JobState.Completed)
            {
                var checks = TurnCheck.Project(childSession);
                var latestCheck = checks.LastOrDefault(c => c.Task == lastTurn.Item.Task);
                var lastCmd = latestCheck?.Commands.LastOrDefault();
                if (lastCmd != null && lastCmd.ExitCode.HasValue && !lastCmd.TimedOut && !lastCmd.Interrupted)
                {
                    svc.VerifyCompletionReport(childSessionId, lastCmd.Command,
                        string.IsNullOrWhiteSpace(clipped) ? $"exit {lastCmd.ExitCode}" : clipped,
                        lastCmd.ExitCode, clipped);
                }
                else if (!cur.Brief.IsWrite)
                {
                    svc.VerifyCompletionReport(childSessionId, "read_only_turn",
                        string.IsNullOrWhiteSpace(clipped) ? "只读任务已完成" : clipped, 0, clipped);
                }
                else
                {
                    svc.VerifyCompletionReport(childSessionId, null, null, null, clipped);
                }
            }
            else if (lastTurn.Item.Phase is JobState.Failed or JobState.Interrupted)
            {
                svc.UpdateStatus(childSessionId, LeadChildState.Error, clipped, terminalReason: lastTurn.Item.Code ?? "CHILD_FAILED");
            }
            else if (lastTurn.Item.Phase == JobState.Stopped)
            {
                svc.UpdateStatus(childSessionId, LeadChildState.Stopped, clipped, terminalReason: lastTurn.Item.Code ?? "CHILD_STOPPED");
            }
        }
    }

    private void SyncAllLeadChildrenLocked(LeadCoordinatorService svc)
    {
        foreach (var child in svc.ListChildren())
            SyncLeadChildLiveStateLocked(svc, child.ChildSessionId);
    }

    private bool TryLaunchLeadChildTurnLocked(Job parentJob, string childSessionId, LeadBrief brief, AccessMode effectiveMode, string prompt)
    {
        IModel? childModel = string.Equals(brief.Destination, "longe", StringComparison.Ordinal)
            ? parentJob.Model
            : Resolve(brief.Destination);
        if (childModel == null || active.ContainsKey(childSessionId)) return false;

        var childSession = log.Create(childSessionId, project: parentJob.Session.Workspace.Length > 0 ? parentJob.Session : null);
        if (childSession.ReadOnly || childSession.Archived || childSession.Busy) return false;

        var (modeCode, modeLabel) = ProjectTools.AccessMeta(effectiveMode);
        if (childSession.Mode != effectiveMode)
            log.Append(childSession, new Note("access", "访问权限改为" + modeLabel, Code: modeCode));
        if (!string.Equals(childSession.Model, childModel.Selection, StringComparison.Ordinal))
            log.Append(childSession, new Note("route", "Lead 子线程选模", Model: childModel.Selection));

        var childGrant = AccessGrant.Empty(childSession.Workspace, childModel.Selection) with { External = parentJob.Grant.External };
        var childView = View(childSession);
        childView.ApplyRoute(childGrant, childSession.Seq, []);

        var editor = ReadEditor();
        var childProject = ProjectFor(childSession, childModel, childGrant, false);
        var childSnapshot = ResolveSnapshot(childModel, childGrant, false, editor, project: childProject,
            executor: "longe", uiSession: childSession, leadMode: false);
        var childJob = new Job(childSession, Wire.Id(), childGrant, childModel, childSnapshot, prompt, false,
            editor.Revision, project: childProject, executor: "longe", guardSettings: binding.GuardSettings?.Invoke())
        {
            DesktopUi = DesktopUi,
            LeadMode = false
        };
        var summary = Prepare(childJob, childView);
        childModel.Preflight(childJob.NextTurn());
        if (summary != null) Summarize(childSession, summary);
        var reqId = Wire.Id();
        var acceptedEntry = log.Append(childSession, new Note("accepted", prompt, childJob.Id, JobState.Accepted,
            reqId, Wire.Digest(new SubmissionFingerprintPayload(binding.Identity, new Submission(childSession.Id, reqId, childSession.Seq, childSession.DraftVersion, childGrant.Revision, childModel.Selection, prompt))),
            Model: childSession.Model, Sources: [], DraftVersion: childSession.DraftVersion,
            Generation: binding.Generation, Capability: childSnapshot.ToStamp(), RuntimeContext: childJob.Clock));
        childJob.AcceptedUserSeq = acceptedEntry.Seq;
        TagCurrentTurnUserMessage(childJob);
        active.Add(childSession.Id, childJob);
        var worker = Task.Run(() => DriveAsync(childJob));
        workers.Add(worker);
        _ = worker.ContinueWith(t => { lock (sync) workers.Remove(t); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return true;
    }

    // CR-30..CR-34 (#232): Live 5-tool Lead Coordinator executor (decompose / dispatch / read_child_status / follow_up / summarize).
    private (string Output, string Summary, bool Failed) ExecuteLeadTool(Job job, ToolCall call, string stepKey)
    {
        _ = stepKey;
        lock (sync)
        {
            var s = job.Session;
            var svc = GetOrCreateLead(s.Id);
            switch (call.Name)
            {
                case LeadTools.Decompose:
                {
                    var args = Contracts.Parse<LeadDecomposeArgs>(call);
                    log.Append(s, new Note(
                        "leadBrief",
                        $"拆解子任务（{args.Subtasks.Length} 项）：{LeadSummaryClip.Clip(args.Goal)}",
                        LeadEvent: new LeadJournalEvent("decompose", Summary: LeadSummaryClip.Clip(args.Goal))));
                    var res = new LeadToolDecomposeResult(true, "OK", args.Goal, args.Subtasks);
                    return (System.Text.Json.JsonSerializer.Serialize(res, AgentJsonContext.Strict.LeadToolDecomposeResult),
                        $"已拆解 {args.Subtasks.Length} 项子任务", false);
                }
                case LeadTools.Dispatch:
                {
                    var args = Contracts.Parse<LeadDispatchToolArgs>(call);
                    SyncAllLeadChildrenLocked(svc);
                    var childId = Wire.ValidId(args.ChildSessionId) ? args.ChildSessionId! : Wire.Id();
                    var brief = new LeadBrief(
                        args.Goal,
                        args.AcceptanceCriteria,
                        args.ForbiddenPaths,
                        args.BudgetCapRequests,
                        args.BudgetCapTokens,
                        args.SeamInvariants,
                        args.Destination,
                        args.RequestedAccessMode,
                        args.IsWrite,
                        args.WorktreePath,
                        args.LeasePaths,
                        args.DependsOnChildIds);
                    var registered = managedWorktrees.Load()
                        .Where(w => w.IsManagedByLonge && w.CleanedAt == null && w.ParentWorkspaceId == s.Workspace)
                        .Select(w => WorktreeAutoCleanup.Normalize(w.WorktreePath))
                        .ToHashSet(StringComparer.Ordinal);
                    var dispatch = svc.Dispatch(childId, brief, callerIsLead: true, registeredWorktreePaths: registered);
                    if (!dispatch.Accepted)
                    {
                        var failRes = new LeadToolDispatchResult(false, dispatch.Code);
                        return (System.Text.Json.JsonSerializer.Serialize(failRes, AgentJsonContext.Strict.LeadToolDispatchResult),
                            $"派发被拒：{dispatch.Code}", true);
                    }
                    svc.AttachExecutionHandle(childId, cancelHook: () => CancelLeadChildFromCascade(childId, "CASCADE_STOP"));
                    var childPrompt = string.IsNullOrWhiteSpace(args.Prompt)
                        ? $"目标：{brief.Goal}\n验收标准：{string.Join("；", brief.AcceptanceCriteria)}\n接缝不变量：{string.Join("；", brief.SeamInvariants)}"
                        : args.Prompt.Trim();
                    var started = false;
                    try
                    {
                        started = TryLaunchLeadChildTurnLocked(job, childId, brief, dispatch.EffectiveMode!.Value, childPrompt);
                        if (started) svc.UpdateStatus(childId, LeadChildState.Working);
                    }
                    catch (DeskError) { started = false; }
                    var latestChild = svc.GetChild(childId) ?? dispatch.Child!;
                    log.Append(s, new Note(
                        "leadBrief",
                        $"派发子线程 {latestChild.PointerUri}：{LeadSummaryClip.Clip(brief.Goal)}",
                        LeadEvent: new LeadJournalEvent(
                            "dispatch",
                            ChildSessionId: latestChild.ChildSessionId,
                            PointerUri: latestChild.PointerUri,
                            Status: latestChild.Status.ToString(),
                            EffectiveMode: dispatch.EffectiveMode,
                            Brief: brief)));
                    var okRes = new LeadToolDispatchResult(true, "OK", latestChild, dispatch.EffectiveMode, started);
                    return (System.Text.Json.JsonSerializer.Serialize(okRes, AgentJsonContext.Strict.LeadToolDispatchResult),
                        $"已派发 {latestChild.PointerUri}", false);
                }
                case LeadTools.ReadChildStatus:
                {
                    var args = Contracts.Parse<LeadReadChildStatusArgs>(call);
                    if (!string.IsNullOrWhiteSpace(args.ChildSessionId))
                    {
                        SyncLeadChildLiveStateLocked(svc, args.ChildSessionId);
                        var ch = svc.GetChild(args.ChildSessionId);
                        var stRes = ch != null
                            ? new LeadToolStatusResult(true, "OK", Child: ch)
                            : new LeadToolStatusResult(false, "NO_SESSION");
                        return (System.Text.Json.JsonSerializer.Serialize(stRes, AgentJsonContext.Strict.LeadToolStatusResult),
                            ch != null ? $"子线程 {ch.ChildSessionId}：{ch.Status}" : "未找到子线程", ch == null);
                    }
                    SyncAllLeadChildrenLocked(svc);
                    var all = svc.ListChildren();
                    var listRes = new LeadToolStatusResult(true, "OK", Children: all);
                    return (System.Text.Json.JsonSerializer.Serialize(listRes, AgentJsonContext.Strict.LeadToolStatusResult),
                        $"已读取 {all.Length} 个子线程状态", false);
                }
                case LeadTools.FollowUp:
                {
                    var args = Contracts.Parse<LeadFollowUpToolArgs>(call);
                    SyncAllLeadChildrenLocked(svc);
                    var fu = svc.FollowUp(args.ChildSessionId, args.Instruction, args.InvalidateOutput ?? true);
                    if (!fu.Accepted)
                    {
                        var failFu = new LeadToolFollowUpResult(false, fu.Code, fu.Child, fu.InvalidatedChildIds);
                        return (System.Text.Json.JsonSerializer.Serialize(failFu, AgentJsonContext.Strict.LeadToolFollowUpResult),
                            $"追问被拒：{fu.Code}", true);
                    }
                    var restarted = false;
                    try
                    {
                        restarted = TryLaunchLeadChildTurnLocked(job, args.ChildSessionId, fu.Child!.Brief, fu.Child.EffectiveMode, args.Instruction.Trim());
                    }
                    catch (DeskError) { restarted = false; }
                    log.Append(s, new Note(
                        "leadBrief",
                        $"追问子线程 {fu.Child!.PointerUri}（失效下游 {fu.InvalidatedChildIds?.Length ?? 0}）",
                        LeadEvent: new LeadJournalEvent(
                            "followUp",
                            ChildSessionId: fu.Child.ChildSessionId,
                            PointerUri: fu.Child.PointerUri,
                            Status: fu.Child.Status.ToString(),
                            FollowUpInstruction: LeadSummaryClip.Clip(args.Instruction),
                            InvalidatedChildIds: fu.InvalidatedChildIds)));
                    var okFu = new LeadToolFollowUpResult(true, "OK", fu.Child, fu.InvalidatedChildIds, restarted);
                    return (System.Text.Json.JsonSerializer.Serialize(okFu, AgentJsonContext.Strict.LeadToolFollowUpResult),
                        $"已追问 {fu.Child.ChildSessionId}，失效下游 {fu.InvalidatedChildIds?.Length ?? 0}", false);
                }
                case LeadTools.Summarize:
                {
                    SyncAllLeadChildrenLocked(svc);
                    var grouped = svc.BuildGroupedSummary();
                    var sumRes = new LeadToolSummarizeResult(true, grouped);
                    return (System.Text.Json.JsonSerializer.Serialize(sumRes, AgentJsonContext.Strict.LeadToolSummarizeResult),
                        $"已汇总：待介入 {grouped.NeedsYou.Length} / 进行中 {grouped.InProgress.Length} / 已完成 {grouped.Completed.Length} / 未核验 {grouped.Unverified.Length}", false);
                }
                default:
                    throw new DeskError("DENIED");
            }
        }
    }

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
                        svc.AttachExecutionHandle(cid, cancelHook: () => CancelLeadChildFromCascade(cid, "CASCADE_STOP"));
                    }
                    else if (ev.Action == "evidence" && ev.ChildSessionId is { Length: > 0 } evidCid)
                    {
                        svc.VerifyCompletionReport(evidCid, ev.EvidenceCommand, ev.Summary, ev.EvidenceExitCode, ev.Summary, ev.ArtifactDigest);
                    }
                    else if (ev.Action == "followUp" && ev.ChildSessionId is { Length: > 0 } fuCid)
                    {
                        svc.FollowUp(fuCid, ev.FollowUpInstruction ?? ev.Summary ?? "follow-up", invalidateOutput: true);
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
        SyncAllLeadChildrenLocked(svc);
        var summary = svc.BuildGroupedSummary();
        return new LeadStateView(s.Id, LeadToolCatalog.AllowedNames, svc.PreGrant, svc.IsStopped,
            summary, svc.ListChildren());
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
        svc.AttachExecutionHandle(result.Child!.ChildSessionId,
            cancelHook: () => CancelLeadChildFromCascade(result.Child.ChildSessionId, "CASCADE_STOP"));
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
        SyncAllLeadChildrenLocked(svc);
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
        return new LeadStopReply(receipt, svc.BuildGroupedSummary());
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
                            TouchedProtectedPaths: verdict?.TouchedProtectedPaths,
                            CandidateCommitSha: verdict?.CandidateCommitSha,
                            UpstreamInputDigests: verdict?.UpstreamInputDigests)));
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
