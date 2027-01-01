using System.Text.Json;

namespace Longe.Agent;

// Collaboration CR-24..CR-29 · D-105 · #234.
// AgentDesk composition for TaskBoard: pre-authorized dispatch, session live CAS readout,
// managed Worktree registration (#230), and human follow-up / terminal turn hooks.
// Explicit wire records keep the same camel-case fields and omission of absent values under NativeAOT.
internal sealed record TaskBoardAuthView(
    string ModelId,
    string? Effort,
    bool ExternalConfirmed,
    AccessMode AccessMode,
    bool AllowFullAccess,
    string? ProjectRoot,
    string? ProjectWorkspaceId,
    int RequestedParallel,
    bool ConfiguredByOwner,
    DateTimeOffset? ConfiguredAt);
internal sealed record TaskBoardModelChoiceView(string Id, string Label, bool External);
internal sealed record TaskBoardCardView(
    string Id,
    string Title,
    string Body,
    string Column,
    long Revision,
    int Order,
    bool Dispatching,
    bool HasActiveSession,
    string? SessionId,
    string? WorktreeWorkspaceId,
    string? WorktreePath,
    string? WorktreeBranch,
    long? PendingReviewSeq,
    DateTimeOffset? PendingReviewDueAt,
    bool NeedsYou,
    bool Anomaly,
    string? AnomalyCode,
    string? LastReply,
    bool ErrorReceipt,
    string? LastErrorCode,
    string? LastErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Owner = "user",
    string? ExternalOwnerName = null,
    string? DueDate = null,
    bool DailyAsk = false,
    bool Overdue = false,
    string? ProjectPath = null,
    string? DoneCriteria = null,
    string[]? CriteriaPointers = null,
    TaskBoardCompletionEvidence? CompletionEvidence = null,
    bool Voided = false,
    long? VoidedAtMs = null,
    string? OriginProposalId = null,
    int OriginRound = 0);
internal sealed record TaskBoardView(
    long BoardRevision,
    bool Broken,
    TaskBoardAuthView Auth,
    TaskBoardModelChoiceView[] AvailableModels,
    int EffectiveParallel,
    string? SerialDegradeReason,
    int DoingCount,
    int DebounceMs,
    TaskBoardCardView[] Cards,
    bool WorkbenchAvailable = true,
    string? WorkbenchUnavailableReason = null,
    string? LegacyPreauthResetNotice = null,
    string? LegacyCorruptPath = null,
    TaskBoardLegacyMergeOffer? LegacyMergeOffer = null,
    int OfflineMissedCount = 0);
internal sealed record TaskBoardSummaryView(
    long BoardRevision,
    int AttentionCount,
    int ReviewCount,
    int DoingCount,
    int OverdueCount);

public sealed partial class AgentDesk : ITaskBoardHostAdapter
{
    object ITaskBoardHostAdapter.SessionSync => sync;

    private TaskBoardEngine? taskBoard;
    private readonly System.Threading.Channels.Channel<Action> externalBoardNotifications =
        System.Threading.Channels.Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private int externalBoardPumpStarted;
    /// <summary>Host R-99 · #380. When Host owns the board, AgentDesk forwards phase/follow-up/auth-withdraw hooks to it.</summary>
    internal TaskBoardEngine? ExternalTaskBoard { get; set; }
    internal TaskBoardEngine ActiveTaskBoard => Board;
    private TaskBoardEngine Board => ExternalTaskBoard ?? (taskBoard ??= new TaskBoardEngine(
        log.DirectoryPath, log.Own, binding.Space, this, worktreeAllocator: taskBoardWorktrees, clock: time, debounceDelay: taskBoardDebounce));

    // Host R-99 · #380. Lock-order safe external TaskBoard read path (called outside AgentDesk.sync).
    private object TaskBoardInvokeExternal(TaskBoardInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Action)) throw new DeskError("BAD_INPUT");
        if (string.Equals(input.Actor, "agent", StringComparison.OrdinalIgnoreCase))
            throw new DeskError("ROLE_DENIED");
        var ext = ExternalTaskBoard ?? throw new DeskError("DISABLED");
        return input.Action switch
        {
            "summary" => BuildBoardSummary(ext.Snapshot()),
            "snapshot" => ToBoardDtoStatic(ext.Snapshot(), ListBoardModels(), Now.ToUnixTimeMilliseconds(), true, null),
            _ => throw new DeskError("DENIED")
        };
    }

    internal ITaskBoardWorktreeAllocator? TaskBoardWorktrees { get => taskBoardWorktrees; set => taskBoardWorktrees = value; }
    private ITaskBoardWorktreeAllocator? taskBoardWorktrees;
    private TimeSpan? taskBoardDebounce;
    internal TimeSpan? TaskBoardDebounce { get => taskBoardDebounce; set => taskBoardDebounce = value; }

    // Host R-99 · #380. Untrusted workbench page may ONLY read summary counts (or read-only snapshot).
    // All card/auth mutations belong exclusively to Host trusted routes (/api/taskboard/*).
    private object TaskBoardInvoke(TaskBoardInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Action)) throw new DeskError("BAD_INPUT");
        if (string.Equals(input.Actor, "agent", StringComparison.OrdinalIgnoreCase))
            throw new DeskError("ROLE_DENIED");

        return input.Action switch
        {
            "summary" => BuildBoardSummary(Board.Snapshot()),
            "snapshot" => ToBoardDto(Board.Snapshot()),
            _ => throw new DeskError("DENIED")
        };
    }

    private TaskBoardSummaryView BuildBoardSummary(TaskBoardSnapshot snap)
    {
        var nowMs = Now.ToUnixTimeMilliseconds();
        var activeCards = snap.Cards.Where(c => !c.Voided).ToArray();
        var attention = activeCards.Count(c => c.Column == TaskBoardColumn.Doing && (c.NeedsYou || c.Anomaly));
        var review = activeCards.Count(c => c.Column == TaskBoardColumn.Review);
        var overdue = activeCards.Count(c => c.Column is TaskBoardColumn.Todo or TaskBoardColumn.Doing && c.AskAtMs is { } a && nowMs >= a);
        return new TaskBoardSummaryView(snap.BoardRevision, attention, review, snap.DoingCount, overdue);
    }

    internal TaskBoardModelChoiceView[] ListBoardModels()
    {
        lock (sync)
        {
            if (closed) return [];
            return AllModels()
                .Where(m => m is not LocalAgent)
                .Select(m => new TaskBoardModelChoiceView(
                    m.Profile.Id,
                    m switch { RouteModel r => r.Descriptor.Name, GroupModel g => g.Profile.Label, _ => m.Profile.Label },
                    m.Profile.External)).ToArray();
        }
    }

    internal TaskBoardAuthCheck ValidateBoardPreauth(TaskBoardAuthConfig config)
    {
        lock (sync) return ((ITaskBoardHostAdapter)this).ValidatePreauth(config);
    }

    internal TaskBoardStartResult StartBoardSession(
        TaskBoardCardRecord card, TaskBoardAuthConfig config, string? effectiveRoot, string? effectiveWorkspaceId, string prompt)
    {
        lock (sync) return ((ITaskBoardHostAdapter)this).StartSession(card, config, effectiveRoot, effectiveWorkspaceId, prompt);
    }

    internal TaskBoardSessionLive ReadBoardSession(string sessionId)
    {
        lock (sync) return ((ITaskBoardHostAdapter)this).ReadSession(sessionId);
    }

    internal void RegisterBoardWorktree(ManagedWorktreeEntry entry)
    {
        lock (sync) ((ITaskBoardHostAdapter)this).RegisterWorktree(entry);
    }

    private object TaskBoardAuthInvoke(TaskBoardAuthInput input)
    {
        if (!projectTools && input.AccessMode != AccessMode.Plan && !string.IsNullOrEmpty(input.ProjectRoot))
            throw new DeskError("DENIED");
        return ToBoardDto(Board.ConfigureAuth(input));
    }

    private object RejectAgentMove(string? cardId, TaskBoardColumn target)
    {
        _ = Board.AgentAttemptMove(cardId ?? "", target);
        throw new DeskError("ROLE_DENIED");
    }

    private object ProcessDueAndSnapshot()
    {
        Board.ProcessDueDebounces();
        return ToBoardDto(Board.Snapshot());
    }

    private static TaskBoardColumn ParseBoardColumn(string? raw) => (raw ?? "").ToLowerInvariant() switch
    {
        "todo" => TaskBoardColumn.Todo,
        "doing" => TaskBoardColumn.Doing,
        "review" => TaskBoardColumn.Review,
        "done" => TaskBoardColumn.Done,
        _ => throw new DeskError("BAD_INPUT")
    };

    private TaskBoardView ToBoardDto(TaskBoardSnapshot snap) => ToBoardDtoStatic(snap, ListBoardModels(), Now.ToUnixTimeMilliseconds(), workbenchAvailable: true, workbenchUnavailableReason: null);

    internal static TaskBoardView ToBoardDtoStatic(
        TaskBoardSnapshot snap,
        TaskBoardModelChoiceView[] models,
        long nowMs,
        bool workbenchAvailable,
        string? workbenchUnavailableReason) => new(
        snap.BoardRevision,
        snap.Broken,
        new TaskBoardAuthView(
            snap.Auth.ModelId,
            snap.Auth.Effort,
            snap.Auth.ExternalConfirmed,
            snap.Auth.AccessMode,
            snap.Auth.AllowFullAccess,
            snap.Auth.ProjectRoot,
            snap.Auth.ProjectWorkspaceId,
            snap.Auth.RequestedParallel,
            snap.Auth.ConfiguredByOwner,
            snap.Auth.ConfiguredAt),
        models,
        snap.EffectiveParallel,
        snap.SerialDegradeReason,
        snap.DoingCount,
        snap.DebounceMs,
        snap.Cards.Select(c => new TaskBoardCardView(
            c.Id,
            c.Title,
            c.Body,
            c.Column.ToString().ToLowerInvariant(),
            c.Revision,
            c.Order,
            c.Dispatching,
            c.HasActiveSession,
            c.SessionId,
            c.WorktreeWorkspaceId,
            c.WorktreePath,
            c.WorktreeBranch,
            c.PendingReviewSeq,
            c.PendingReviewDueAt,
            c.NeedsYou,
            c.Anomaly,
            c.AnomalyCode,
            c.LastReply,
            c.ErrorReceipt,
            c.LastErrorCode,
            c.LastErrorMessage,
            c.CreatedAt,
            c.UpdatedAt,
            Owner: c.Owner.ToString().ToLowerInvariant(),
            ExternalOwnerName: c.ExternalOwnerName,
            DueDate: c.DueDate,
            DailyAsk: c.DailyAsk,
            Overdue: !c.Voided && c.Column != TaskBoardColumn.Done && c.AskAtMs is { } a && nowMs >= a,
            ProjectPath: c.ProjectPath,
            DoneCriteria: c.DoneCriteria,
            CriteriaPointers: c.CriteriaPointers,
            CompletionEvidence: c.CompletionEvidence,
            Voided: c.Voided,
            VoidedAtMs: c.VoidedAtMs,
            OriginProposalId: c.OriginProposalId,
            OriginRound: c.OriginRound)).ToArray(),
        WorkbenchAvailable: workbenchAvailable,
        WorkbenchUnavailableReason: workbenchUnavailableReason,
        LegacyPreauthResetNotice: snap.LegacyPreauthResetNotice,
        LegacyCorruptPath: snap.LegacyCorruptPath,
        LegacyMergeOffer: snap.LegacyMergeOffer,
        OfflineMissedCount: snap.OfflineMissedCount);

    TaskBoardAuthCheck ITaskBoardHostAdapter.ValidatePreauth(TaskBoardAuthConfig config)
    {
        if (closed) throw new DeskError("DISABLED");
        if (!config.ConfiguredByOwner)
            return new(false, false, "PREAUTH_REQUIRED", "请先在受信看板设置中预授权模型目的地与访问权限。");
        if (config.AccessMode == AccessMode.Full && !config.AllowFullAccess)
            return new(false, true, "SILENT_FULL_ACCESS_DENIED", "禁止静默赋予完全访问权限，请在受信设置中显式确认。");
        if (string.IsNullOrWhiteSpace(config.ModelId))
            return new(false, false, "MODEL", "请先在受信看板设置中选择模型。");
        var model = Resolve(config.ModelId);
        if (model == null)
            return new(false, false, "MODEL", "预授权的模型当前不可用，请重新选择。");
        if (model.Profile.External && !config.ExternalConfirmed)
            return new(false, false, "NO_ROUTE", "外部模型须先在受信看板设置中显式确认外发范围。");
        if (!string.IsNullOrEmpty(config.ProjectRoot))
        {
            try { _ = ProjectFile.RootPath(config.ProjectRoot); }
            catch (DeskError) { return new(false, false, "FOLDER", "预授权的项目目录已不存在或无权访问。"); }
        }
        return new(true, false);
    }

    TaskBoardStartResult ITaskBoardHostAdapter.StartSession(
        TaskBoardCardRecord card,
        TaskBoardAuthConfig config,
        string? effectiveRoot,
        string? effectiveWorkspaceId,
        string prompt)
    {
        try
        {
            var model = Resolve(config.ModelId) ?? throw new DeskError("MODEL");
            if (model.Profile.External && !config.ExternalConfirmed)
                throw new DeskError("NO_ROUTE");
            if (config.AccessMode == AccessMode.Full && !config.AllowFullAccess)
                throw new DeskError("SILENT_FULL_ACCESS_DENIED");
            if (string.IsNullOrWhiteSpace(prompt))
                throw new DeskError("BAD_INPUT");

            var sessionId = Wire.Id();
            var s = log.Create(sessionId, tutorial: false, project: null, incognito: false);

            if (!string.IsNullOrEmpty(effectiveRoot) && !string.IsNullOrEmpty(effectiveWorkspaceId))
            {
                var canonicalRoot = ProjectFile.RootPath(effectiveRoot);
                var actualWsId = WorktreeAutoCleanup.ComputeWorkspaceId(canonicalRoot);
                if (!string.Equals(actualWsId, effectiveWorkspaceId, StringComparison.Ordinal))
                    throw new DeskError("FOLDER");
                log.Append(s, new Note("project", Workspace: actualWsId, Project: Path.GetFileName(canonicalRoot)));
                Remember(actualWsId, canonicalRoot);
            }

            var effort = config.Effort ?? "";
            log.Append(s, new Note("route", "任务看板预授权模型：" + model.Profile.Label, Model: config.ModelId, References: [], Effort: effort));
            var view = new Access(s.Workspace, s.Model, s.Seq);
            view.BeginRoute(s.Workspace, s.Model, model.Profile.External && config.ExternalConfirmed, s.Seq);
            access[s.Id] = view;

            if (config.AccessMode != s.Mode)
            {
                var (code, label) = ProjectTools.AccessMeta(config.AccessMode);
                log.Append(s, new Note("access", "任务看板预授权访问权限：" + label, Code: code));
                view.BumpRevision();
            }

            if (!string.IsNullOrWhiteSpace(card.Title))
                log.Append(s, new Note("rename", BoardContextFence.ClipRunes(card.Title, 128)));

            var draftVersion = s.DraftVersion + 1;
            log.Append(s, new Note("draft", prompt, DraftVersion: draftVersion));

            var submission = new Submission(
                Session: s.Id,
                Request: Wire.Id(),
                Expected: s.Seq,
                DraftVersion: s.DraftVersion,
                Revision: view.Grant.Revision,
                Model: s.Model,
                Text: prompt);
            Submit(submission, retire: false, library: null, notes: null);
            return new(true, SessionId: s.Id);
        }
        catch (DeskError ex)
        {
            return new(false, ErrorCode: ex.Code, ErrorMessage: "派发失败：" + ex.Code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return new(false, ErrorCode: "STORAGE", ErrorMessage: "派发失败，本地存储异常。");
        }
    }

    TaskBoardSessionLive ITaskBoardHostAdapter.ReadSession(string sessionId)
    {
        if (!Wire.ValidId(sessionId)) return new(false, -1, false, null);
        try
        {
            var s = log.Read(sessionId);
            var running = s.Busy || active.ContainsKey(s.Id);
            var lastReply = s.OwnEvents.LastOrDefault(e => e.Item.Kind == "answer")?.Item.Text;
            var interrupted = s.Phase == JobState.Interrupted && !running;
            return new(true, s.Seq, running, lastReply, interrupted,
                Orphaned: s.Busy && !active.ContainsKey(s.Id));
        }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged journal cannot confirm completion or release a still-running job.
            return new(false, -1, active.ContainsKey(sessionId), null);
        }
    }

    void ITaskBoardHostAdapter.RegisterWorktree(ManagedWorktreeEntry entry) =>
        managedWorktrees.Upsert(entry, persist: true);

    private void NotifyTaskBoardPhase(string sessionId, JobState next, string? code, long headSeq) =>
        TryNotifyTaskBoard(() => ApplyTaskBoardPhase(sessionId, next, code, headSeq));

    private void TryNotifyTaskBoard(Action update)
    {
        if (ExternalTaskBoard != null)
        {
            if (Interlocked.CompareExchange(ref externalBoardPumpStarted, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    await foreach (var work in externalBoardNotifications.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        try { work(); }
                        catch (Exception ex) when (ex is DeskError or IOException or JsonException or UnauthorizedAccessException) { }
                    }
                });
            }
            externalBoardNotifications.Writer.TryWrite(update);
            return;
        }
        if (taskBoard == null && !File.Exists(Path.Combine(log.DirectoryPath, TaskBoardEngine.FileName)))
            return;
        // The journal transition is durable. A secondary board write must not strand the job.
        try { update(); }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void ApplyTaskBoardPhase(string sessionId, JobState next, string? code, long headSeq)
    {
        switch (next)
        {
            case JobState.Waiting:
                Board.OnSessionBlocked(sessionId);
                break;
            case JobState.Running:
                Board.OnSessionResumed(sessionId);
                break;
            case JobState.Completed:
                if (code == "NEEDS_INPUT")
                    Board.OnSessionBlocked(sessionId);
                else if (code == "STEP_LIMIT")
                    Board.OnSessionTurnEnded(sessionId, TaskBoardTurnEnd.StepLimit, headSeq, code);
                else if (code == "BUDGET")
                    Board.OnSessionTurnEnded(sessionId, TaskBoardTurnEnd.BudgetLimit, headSeq, code);
                else if (code == "ROLLBACK_UNVERIFIED")
                    Board.OnSessionTurnEnded(sessionId, TaskBoardTurnEnd.Failed, headSeq, code);
                else
                    Board.OnSessionTurnEnded(sessionId, TaskBoardTurnEnd.Completed, headSeq);
                break;
            case JobState.Failed:
                Board.OnSessionTurnEnded(sessionId,
                    code == "STEP_LIMIT" ? TaskBoardTurnEnd.StepLimit :
                    code == "BUDGET" ? TaskBoardTurnEnd.BudgetLimit :
                    TaskBoardTurnEnd.Failed,
                    headSeq, code);
                break;
            case JobState.Stopped:
                Board.OnSessionTurnEnded(sessionId, TaskBoardTurnEnd.Stopped, headSeq, code);
                break;
            case JobState.Interrupted:
                Board.OnSessionTurnEnded(sessionId, TaskBoardTurnEnd.Interrupted, headSeq, code);
                break;
            case JobState.Declined:
                Board.OnSessionTurnEnded(sessionId, TaskBoardTurnEnd.Declined, headSeq, code);
                break;
        }
    }

    private void NotifyTaskBoardFollowUp(string sessionId) =>
        TryNotifyTaskBoard(() => Board.OnHumanFollowUp(sessionId));
}
