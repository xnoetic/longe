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
    LeadGroupedSummary Grouped, LeadChildRef[] Children, LeadProgressActivity? Progress, string[]? AvailableDestinations = null);
internal sealed record LeadConfigureReply(string Id, LeadPreGrant PreGrant, string[] Tools);
internal sealed record LeadDispatchReply(bool Accepted, string Code, LeadChildRef Child, LeadGroupedSummary Grouped);
internal sealed record LeadStopReply(LeadCascadeReceipt Receipt, LeadGroupedSummary Grouped, LeadProgressActivity? Progress);
internal sealed record LegionStateView(string Session, string RoleBoundaryNote, LegionJournalEvent? Config,
    LegionSettlementReport[] Reports, bool Verifying, bool ProjectBound = false, string[]? AvailableExecutors = null);
internal sealed record LegionVerifyReply(string RunId, bool Verifying);
internal sealed record LegionTarget(string Workspace, string Branch, string Path,
    [property: System.Text.Json.Serialization.JsonIgnore] string Parent = "");
internal sealed record LegionScanReply(LegionScaffoldPreview Preview, string RoleBoundaryNote, LegionTarget[] Targets,
    string[]? AvailableExecutors = null, LegionJournalEvent? CurrentConfig = null);
internal sealed record LegionConfirmReply(LegionSquadConfig Config, string RoleBoundaryNote);

public sealed partial class AgentDesk
{
    private readonly Dictionary<string, LeadCoordinatorService> leadCoordinators = new(StringComparer.Ordinal);

    private string[] AvailableCollaborationDestinations()
    {
        var pool = new List<string> { "longe" };
        pool.AddRange(adapters.Values.OfType<LocalAgent>().Where(a => a.Running)
            .Select(a => LocalAgents.Prefix + a.Kind.Id).Order(StringComparer.Ordinal));
        return [.. pool];
    }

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
        if (cur?.TaskIds is not { Length: > 0 } tasks || cur.Status is not
            (LeadChildState.Starting or LeadChildState.Working or LeadChildState.NeedsYou)) return;
        // Only the turn this Lead started counts. The owner may also talk to the child directly.
        var task = tasks[^1];
        if (active.TryGetValue(childSessionId, out var liveJob) && liveJob.Id == task)
        {
            if (liveJob.Pending is { } pending)
                svc.UpdateStatus(childSessionId, LeadChildState.NeedsYou, pending.Text, pending.Id);
            else
                svc.UpdateStatus(childSessionId, LeadChildState.Working);
            return;
        }
        Conversation child;
        try { child = log.Read(childSessionId); }
        catch (DeskError e)
        {
            svc.UpdateStatus(childSessionId, LeadChildState.Error, "子会话已不可读。", terminalReason: e.Code);
            return;
        }
        var ended = child.Events.LastOrDefault(e => e.Item.Task == task && Conversation.Ended(e));
        if (ended == null)
        {
            if (child.Task != task || !child.Busy)
                svc.UpdateStatus(childSessionId, LeadChildState.Error, "子线程没有留下结果。", terminalReason: "CHILD_MISSING");
            return;
        }
        var reply = LeadSummaryClip.Clip(ended.Item.Text);
        switch (ended.Item.Phase)
        {
            case JobState.Completed:
                var check = TurnCheck.Project(child).LastOrDefault(c => c.Task == task);
                if (!cur.Brief.IsWrite)
                {
                    svc.VerifyCompletionReport(childSessionId, "read_only_turn",
                        string.IsNullOrWhiteSpace(reply) ? "只读任务已完成" : reply, 0, reply);
                    return;
                }
                if (cur is { EvidenceVerified: true, ArtifactDigest: not null } &&
                    check is null or { Files.Length: 0, Commands.Length: 0 })
                {
                    svc.KeepVerified(childSessionId, reply);
                    return;
                }
                var proof = LeadEvidence(check);
                svc.VerifyCompletionReport(childSessionId, proof?.Command,
                    proof == null ? null : string.IsNullOrWhiteSpace(reply) ? $"exit {proof.ExitCode}" : reply,
                    proof?.ExitCode, reply);
                return;
            case JobState.Stopped:
                svc.UpdateStatus(childSessionId, LeadChildState.Stopped, reply, terminalReason: ended.Item.Code ?? "CHILD_STOPPED");
                return;
            default:
                svc.UpdateStatus(childSessionId, LeadChildState.Error, reply, terminalReason: ended.Item.Code ?? "CHILD_FAILED");
                return;
        }
    }

    // CR-33. A command run before the last write proves nothing about it, and a later harmless
    // command does not hide one that still fails.
    internal static TurnCheckCommand? LeadEvidence(TurnCheckSummary? check)
    {
        var settled = (check?.Commands ?? []).Where(c => (c.AfterLastWrite || c.HostVerified) && c is
                { ExitCode: not null, TimedOut: false, Interrupted: false })
            .GroupBy(c => c.Command, StringComparer.Ordinal).Select(g => g.MaxBy(c => c.Seq)!).OrderBy(c => c.Seq).ToArray();
        return settled.LastOrDefault(c => c.ExitCode != 0) ?? settled.LastOrDefault();
    }

    private void SyncAllLeadChildrenLocked(LeadCoordinatorService svc)
    {
        foreach (var child in svc.ListChildren())
            SyncLeadChildLiveStateLocked(svc, child.ChildSessionId);
    }

    // CR-33. The owner reads in the child exactly what the child was told.
    internal static string LeadBriefText(LeadBrief brief, string? followUp = null)
    {
        static string List(string[] items) => items.Length == 0 ? "无" : "\n- " + string.Join("\n- ", items);
        var text = (followUp == null ? "" : "追问：" + followUp.Trim() + "\n\n原简报如下，仍然有效。\n") +
            $"目标：{brief.Goal}\n验收标准：{List(brief.AcceptanceCriteria)}\n接缝不变量：{List(brief.SeamInvariants)}\n" +
            $"不得改动的路径：{List(brief.ForbiddenPaths)}\n预算：最多 {brief.BudgetCapRequests} 次请求、{brief.BudgetCapTokens} Token。" +
            (brief.IsWrite ? "\n改完后运行验证命令，以实际输出为准。" : "\n只读，不改文件。") +
            (string.IsNullOrWhiteSpace(brief.Instruction) ? "" : "\n补充说明：" + brief.Instruction.Trim());
        return text.Length <= 32000 ? text : throw new DeskError("BRIEF_TOO_LONG");
    }

    private ManagedWorktreeEntry? LeadWorktree(Conversation lead, string path)
    {
        string wanted;
        try { wanted = WorktreeAutoCleanup.Normalize(path); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
        return managedWorktrees.Load().FirstOrDefault(w => w.IsManagedByLonge && w.CleanedAt == null &&
            w.ParentWorkspaceId == lead.Workspace && WorktreeAutoCleanup.Normalize(w.WorktreePath) == wanted);
    }

    // CR-31..CR-33. One path for the Lead's tool and the owner's surface: judge, record, then start.
    private (LeadDispatchResult Result, bool Started) DispatchLeadChildLocked(Conversation lead, LeadCoordinatorService svc,
        string childId, LeadBrief brief)
    {
        SyncAllLeadChildrenLocked(svc);
        // A child is always a new conversation. An existing one belongs to the owner.
        if (!Wire.ValidId(childId) || log.Occupied(childId)) return (new(false, "INVALID_CHILD_SESSION"), false);
        HashSet<string> registered = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(brief.WorktreePath))
        {
            if (LeadWorktree(lead, brief.WorktreePath) is not { } tree) return (new(false, "WORKTREE_NOT_FOUND"), false);
            registered.Add(WorktreeAutoCleanup.Normalize(tree.WorktreePath));
        }
        var result = svc.Dispatch(childId, brief, callerIsLead: true, registeredWorktreePaths: registered);
        if (!result.Accepted) return (result, false);
        svc.AttachExecutionHandle(childId, cancelHook: () => CancelLeadChildFromCascade(childId, "CASCADE_STOP"));
        var child = svc.BeginTask(childId, Wire.Id());
        log.Append(lead, new Note("leadBrief", $"派发子线程 {child.PointerUri}：{LeadSummaryClip.Clip(brief.Goal)}",
            LeadEvent: new LeadJournalEvent("dispatch", ChildSessionId: childId, PointerUri: child.PointerUri,
                Status: child.Status.ToString(), EffectiveMode: child.EffectiveMode, Brief: child.Brief, Child: child)));
        var failure = StartLeadChildLocked(lead, svc, child, null);
        return (result with { Accepted = failure == null, Code = failure ?? "OK", Child = svc.GetChild(childId) }, failure == null);
    }

    private string? StartLeadChildLocked(Conversation lead, LeadCoordinatorService svc, LeadChildRef child, string? followUp)
    {
        string code;
        try
        {
            LaunchLeadChildTurnLocked(lead, child, LeadBriefText(child.Brief, followUp));
            svc.UpdateStatus(child.ChildSessionId, LeadChildState.Working);
            return null;
        }
        catch (DeskError e) { code = e.Code; }
        catch (Exception e) when (e is not OutOfMemoryException) { code = "CHILD_START"; }
        var failed = svc.FailLaunch(child.ChildSessionId, code);
        log.Append(lead, new Note("leadBrief", $"子线程 {child.PointerUri} 没有启动：{code}",
            LeadEvent: new LeadJournalEvent("launchFailed", ChildSessionId: child.ChildSessionId,
                PointerUri: child.PointerUri, Status: failed.Status.ToString(), Summary: code, Child: failed)));
        return code;
    }

    // The same admission checks as Submit, in the same order. A refusal leaves no accepted turn.
    private void LaunchLeadChildTurnLocked(Conversation lead, LeadChildRef child, string prompt)
    {
        var id = child.ChildSessionId;
        var brief = child.Brief;
        binding.Space.RequireRequest();
        if (active.ContainsKey(id)) throw new DeskError("BUSY");
        var inherits = string.Equals(brief.Destination, "longe", StringComparison.Ordinal);
        var model = (inherits ? Resolve(lead) : Resolve(brief.Destination)) ?? throw new DeskError("MODEL");
        if (lead.ReferenceWatermark > ReferenceLimit(model)) throw new DeskError("WATERMARK_EXCEEDED");
        string? workspace = null, label = null;
        if (child.WorktreePath is { } path)
        {
            var tree = LeadWorktree(lead, path) ?? throw new DeskError("WORKTREE_CLEANED");
            workspace = tree.EffectiveWorkspaceId ?? tree.WorkspaceId;
            label = Path.GetFileName(tree.ParentRootPath);
            if (!workspaces.ContainsKey((workspace, false))) Remember(workspace, WorktreeAutoCleanup.Normalize(tree.WorktreePath));
        }
        else if (lead.Workspace.Length > 0)
        {
            if (NeedsWorktreeChoice(lead) != null) throw new DeskError("WORKTREE_CLEANED");
            (workspace, label) = (lead.Workspace, lead.Project);
        }

        // Check disk occupancy rather than Revision == 0 so a follow-up after an early pre-create
        // launch failure creates the child cleanly instead of failing with NO_SESSION.
        var s = log.Occupied(id) ? log.Read(id) : log.CreateChild(id, workspace, label, lead.Incognito);
        if (s.ReadOnly || s.Archived) throw new DeskError("READ_ONLY");
        if (s.Busy) throw new DeskError("BUSY");
        var (modeCode, modeLabel) = ProjectTools.AccessMeta(child.EffectiveMode);
        if (s.Mode != child.EffectiveMode)
            log.Append(s, new Note("access", "访问权限改为" + modeLabel, Code: modeCode));
        if (!string.Equals(s.Model, model.Selection, StringComparison.Ordinal))
            log.Append(s, new Note("route", "Lead 子线程选模", Model: model.Selection));

        // The owner names other destinations in the grant itself. "longe" keeps what the Lead's own route allows.
        var grant = AccessGrant.Empty(s.Workspace, model.Selection) with
        {
            External = inherits ? View(lead).Grant.External : model.Profile.External
        };
        var view = View(s);
        view.ApplyRoute(grant, s.Seq, []);
        var editor = ReadEditor();
        var snapshot = ResolveSnapshot(model, grant, false, editor, executor: "longe", uiSession: s);
        ValidateModel(model, snapshot, grant, false, s.Id);
        if (model is not GroupModel) RequireMemoryEgress(s, model);
        grant.Check();
        var project = ProjectFor(s, model, grant, false);
        if (model is LocalAgent local) model = local.In(LocalFolder(s));
        snapshot = ResolveSnapshot(model, grant, false, editor, project: project, executor: "longe", uiSession: s);
        RuntimeStamp? clock = null;
        if (model is GroupModel group)
        {
            var dialogue = group.Profile.Dialogue && snapshot.Capabilities.ToolCalling.Availability != CapabilityAvailability.Unavailable;
            var offered = dialogue ? project : null;
            var ui = GeneratedUiTools.Offered(DesktopUi, group, s, "longe", false, null, offered);
            var estimate = AdmissionMeter(s, group,
                Contracts.Instruction(Stage.Answer, grant, null, null, dialogue, offered, generatedUi: ui),
                Contracts.Tools(Stage.Answer, grant, null, dialogue, offered, generatedUi: ui),
                History(s, view), prompt, out clock, false);
            model = providers!.Start(group, s.OwnEvents.LastOrDefault(e => e.Item.Kind == "modelIntent")?.Item.Model,
                0, s.Effort, 0, estimate);
            snapshot = ResolveSnapshot(model, grant, false, editor, project: project, executor: "longe", uiSession: s);
            ValidateModel(model, snapshot, grant, false, s.Id);
            RequireMemoryEgress(s, model);
        }
        var job = new Job(s, child.TaskIds![^1], grant, model, snapshot, prompt, false,
            editor.Revision, project: project, executor: "longe", guardSettings: binding.GuardSettings?.Invoke())
        {
            Clock = clock, DesktopUi = DesktopUi, LeadMode = false, LeadTasks = child.TaskIds,
            LeadCap = (brief.BudgetCapRequests, brief.BudgetCapTokens),
            // The instruction was written by a model, so nothing in this turn counts as the owner's own words.
            TurnHadExternalOrToolOutput = true
        };
        if (LeadBudgetSpent(job)) throw new DeskError("BUDGET");
        var summary = Prepare(job, view);
        model.Preflight(job.NextTurn());
        (model as GroupTask)?.Commit();
        if (summary != null) Summarize(s, summary);
        var request = Wire.Id();
        var raised = lead.ReferenceWatermark > s.ReferenceWatermark ? lead.ReferenceWatermark : (Longe.Agent.Core.Ports.SensitivityLevel?)null;
        var accepted = log.Append(s, new Note("accepted", prompt, job.Id, JobState.Accepted, request,
            Wire.Digest(new SubmissionFingerprintPayload(binding.Identity,
                new Submission(s.Id, request, s.Seq, s.DraftVersion, grant.Revision, model.Selection, prompt))),
            Model: s.Model, Sources: [], DraftVersion: s.DraftVersion, Generation: binding.Generation,
            Capability: snapshot.ToStamp(), RuntimeContext: job.Clock, ReferenceWatermark: raised, Watermark: raised));
        job.AcceptedUserSeq = accepted.Seq;
        TagCurrentTurnUserMessage(job);
        active.Add(s.Id, job);
        var worker = Task.Run(() => DriveAsync(job));
        workers.Add(worker);
        _ = worker.ContinueWith(t => { lock (sync) workers.Remove(t); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // CR-31. A child's cap covers every turn the Lead started in it, retries included.
    private static bool LeadBudgetSpent(Job job)
    {
        if (job.LeadCap is not { } cap) return false;
        var requests = 0;
        var tokens = 0L;
        foreach (var e in job.Session.OwnEvents)
        {
            if (e.Item.Task is not { } task || !job.LeadTasks.Contains(task)) continue;
            if (e.Item.Kind == "dispatch") requests++;
            else if (e.Item is { Kind: "settled", Usage: { } used }) tokens += (long)used.Input + used.Output;
        }
        return requests >= cap.Requests || tokens >= cap.Tokens;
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
                        args.DependsOnChildIds,
                        args.Prompt);
                    var (dispatch, started) = DispatchLeadChildLocked(s, svc, args.ChildSessionId ?? Wire.Id(), brief);
                    return (System.Text.Json.JsonSerializer.Serialize(
                            new LeadToolDispatchResult(dispatch.Accepted, dispatch.Code, dispatch.Child, dispatch.EffectiveMode, started),
                            AgentJsonContext.Strict.LeadToolDispatchResult),
                        dispatch.Accepted ? $"已派发 {dispatch.Child!.PointerUri}" :
                            dispatch.Child == null ? $"派发被拒：{dispatch.Code}" : $"子线程没有启动：{dispatch.Code}", !dispatch.Accepted);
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
                    var next = svc.BeginTask(args.ChildSessionId, Wire.Id());
                    log.Append(s, new Note(
                        "leadBrief",
                        $"追问子线程 {next.PointerUri}（失效下游 {fu.InvalidatedChildIds?.Length ?? 0}）",
                        LeadEvent: new LeadJournalEvent(
                            "followUp",
                            ChildSessionId: next.ChildSessionId,
                            PointerUri: next.PointerUri,
                            Status: next.Status.ToString(),
                            FollowUpInstruction: args.Instruction.Trim(),
                            InvalidatedChildIds: fu.InvalidatedChildIds,
                            Child: next)));
                    var failure = StartLeadChildLocked(s, svc, next, args.Instruction);
                    return (System.Text.Json.JsonSerializer.Serialize(
                            new LeadToolFollowUpResult(failure == null, failure ?? "OK", svc.GetChild(next.ChildSessionId),
                                fu.InvalidatedChildIds, failure == null), AgentJsonContext.Strict.LeadToolFollowUpResult),
                        failure == null ? $"已追问 {next.ChildSessionId}，失效下游 {fu.InvalidatedChildIds?.Length ?? 0}" :
                            $"追问没有启动：{failure}", failure != null);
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
            svc = new LeadCoordinatorService(sessionId, "lead-" + sessionId, time, leadOwnership);
            // Replay existing Lead configuration/briefs/statuses from Journal on reopen.
            try
            {
                var s = log.Read(sessionId);
                var refused = s.OwnEvents.Where(e => e.Item.LeadEvent is { Action: "launchFailed" })
                    .Select(e => e.Item.LeadEvent!.Child!.TaskIds![^1]).ToHashSet(StringComparer.Ordinal);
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
                    else if (ev is { Action: "dispatch" or "followUp", Child: { } child })
                    {
                        svc.Restore(child, ev.InvalidatedChildIds);
                        svc.AttachExecutionHandle(child.ChildSessionId,
                            cancelHook: () => CancelLeadChildFromCascade(child.ChildSessionId, "CASCADE_STOP"));
                        // The child's own journal says how this turn ended. Nothing is copied into the Lead's.
                        if (!refused.Contains(child.TaskIds![^1])) SyncLeadChildLiveStateLocked(svc, child.ChildSessionId);
                    }
                    else if (ev is { Action: "launchFailed", Child: { } failed })
                        svc.FailLaunch(failed.ChildSessionId, ev.Summary ?? "CHILD_START");
                    else if (ev.Action == "cascade")
                        svc.RestoreCascade(ev.CascadeCancelled ?? [], ev.Summary ?? "REPLAY");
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
            summary, svc.ListChildren(), LeadAgUiProgressProjection.Current(s, svc), AvailableCollaborationDestinations());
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
        var (result, _) = DispatchLeadChildLocked(s, svc, Wire.RequireId(input.ChildSession), input.Brief);
        if (!result.Accepted) throw new DeskError(result.Code);
        return new LeadDispatchReply(true, result.Code, result.Child!, svc.BuildGroupedSummary());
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
        var receipt = StopLeadLocked(s, svc, trigger, input.Reason);
        return new LeadStopReply(receipt, svc.BuildGroupedSummary(), LeadAgUiProgressProjection.Current(s, svc, receipt));
    }

    // CR-34. Stopping the Lead's own turn stops what it started. With nothing running it stays an ordinary stop.
    private void StopLeadWithTurnLocked(Conversation s)
    {
        if (!IsLeadSession(s)) return;
        var svc = GetOrCreateLead(s.Id);
        SyncAllLeadChildrenLocked(svc);
        if (svc.ListChildren().Any(c => LeadLegionDecisions.IsInFlight(c.Status)))
            StopLeadLocked(s, svc, LeadCascadeTrigger.LeadStop, "USER_STOP");
    }

    private LeadCascadeReceipt StopLeadLocked(Conversation s, LeadCoordinatorService svc, LeadCascadeTrigger trigger, string reason)
    {
        var receipt = svc.CascadeCancel(trigger, reason);
        log.Append(s, new Note(
            "leadCascade",
            $"原子级联中止：已完工 {receipt.CompletedWithReceipt.Length}，已中止 {receipt.CascadeCancelled.Length}，撤回审批 {receipt.RetractedApprovalIds.Length}",
            LeadEvent: new LeadJournalEvent(
                "cascade",
                Summary: reason,
                Trigger: trigger.ToString(),
                CompletedWithReceipt: receipt.CompletedWithReceipt,
                CascadeCancelled: receipt.CascadeCancelled,
                RetractedApprovalIds: receipt.RetractedApprovalIds,
                ReapedProcessCount: receipt.ReapedProcessIds.Length)));
        return receipt;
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
            LegionFormation? form = Enum.TryParse<LegionFormation>(first.Formation, true, out var f) ? f : null;
            return LegionSquadService.BuildSettlementReport(first.RunId!, first.SquadId!, form, s.OwnEvents);
        }).ToArray();
        var projectBound = s.Workspace.Length > 0 && TryGetPresentWorkspace(s.Workspace, false, out _);
        return new LegionStateView(s.Id, LegionRoleRoster.RevRoleBoundaryNote, latestConfig, reports,
            activeHostVerifies.ContainsKey(s.Id), projectBound, AvailableCollaborationDestinations());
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
        var pool = AvailableCollaborationDestinations();
        var preview = LegionScanner.ScanProject(root, pool);
        return new LegionScanReply(preview, LegionRoleRoster.RevRoleBoundaryNote,
            LegionTargets(managedWorktrees.Load(), s.Workspace, root).ToArray(),
            pool, ProjectSquad(log, s));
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
