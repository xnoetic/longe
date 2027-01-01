using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Host;

/// <summary>Host R-99 · Collaboration CR-25..CR-29 · D-122 · #380.
/// Host-owned TaskBoard residing directly in <c>&lt;home&gt;/taskboard-v1.json</c>, completely independent of Workbench
/// availability. Bridges dynamically to active <see cref="AgentDesk"/> when dispatching Agent cards, performs safe
/// one-time atomic migration from legacy <c>workbench-sessions-v1/taskboard-v1.json</c> (preserving the legacy file),
/// and drives pure-rule 「催一次、问一次」 reminders &amp; global notifications with zero model calls.</summary>
internal sealed class HostTaskBoard : IDisposable
{
    private const string LegacyFolder = "workbench-sessions-v1";
    private readonly string home;
    private readonly string legacyPath;
    private readonly Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk;
    private readonly NotificationCenter notifications;
    private readonly TimeProvider clock;
    private readonly TimeZoneInfo timeZone;
    private readonly HostBoardAdapter adapter;
    private readonly TaskBoardEngine engine;
    private readonly ITimer? reminderTimer;
    private int disposed;

    internal TaskBoardEngine Engine => engine;
    internal string LegacyPath => legacyPath;

    internal HostTaskBoard(
        string home,
        StorageHealth? health,
        Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk,
        NotificationCenter notifications,
        TimeProvider? clock = null,
        TimeZoneInfo? timeZone = null,
        bool enableReminderTimer = true,
        Action<string, string, string?, int>? onBoardEvent = null)
    {
        this.home = home;
        this.legacyPath = Path.Combine(home, LegacyFolder, TaskBoardEngine.FileName);
        this.borrowDesk = borrowDesk;
        this.notifications = notifications;
        this.clock = clock ?? TimeProvider.System;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
        adapter = new HostBoardAdapter(borrowDesk);
        IStorageGate gate = health != null ? new HostStorageGate(health) : OpenStorage.Instance;
        engine = new TaskBoardEngine(home, () => { }, gate, adapter, clock: this.clock)
        {
            DeadlineScheduler = ScheduleDeadline,
            OnBoardEvent = onBoardEvent,
        };
        engine.MigrateFromLegacyIfNeeded(legacyPath);
        // Evaluate missed deadlines on startup (offline-missed merge banner, zero model calls).
        _ = EvaluateRemindersAsync(detectOfflineMissed: true);

        if (enableReminderTimer)
        {
            reminderTimer = this.clock.CreateTimer(
                _ => { _ = EvaluateRemindersAsync(detectOfflineMissed: false); },
                null,
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(1));
        }
    }

    private (bool AlreadyExpired, long? RemindAtMs, long AskAtMs)? ScheduleDeadline(string? dueSpec, long createdAtMs)
    {
        var sched = ReminderPolicyDecisions.ComputeLocalSchedule(dueSpec, createdAtMs, timeZone);
        if (sched == null) return null;
        return (sched.Value.Kind == DeadlineKind.AlreadyExpired, sched.Value.RemindAtMs, sched.Value.AskAtMs);
    }

    internal TaskBoardView SnapshotView()
    {
        var snap = engine.Snapshot();
        var (wbAvailable, models, reason) = InspectWorkbench();
        return AgentDesk.ToBoardDtoStatic(snap, models, clock.GetUtcNow().ToUnixTimeMilliseconds(), wbAvailable, reason);
    }

    internal TaskBoardView ConfigureAuth(TaskBoardAuthInput input)
    {
        var (wbAvailable, _, reason) = InspectWorkbench();
        if (!wbAvailable) throw new HostError("WORKBENCH_UNAVAILABLE", 409, reason);
        var snap = engine.ConfigureAuth(input);
        var (_, models, _) = InspectWorkbench();
        return AgentDesk.ToBoardDtoStatic(snap, models, clock.GetUtcNow().ToUnixTimeMilliseconds(), true, null);
    }

    internal async Task<TaskBoardView> ExecuteOpAsync(TaskBoardInput input, CancellationToken token = default)
    {
        if (input == null || string.IsNullOrWhiteSpace(input.Action))
            throw new HostError("BAD_INPUT", 400);
        if (string.Equals(input.Actor, "agent", StringComparison.OrdinalIgnoreCase))
            throw new HostError("ROLE_DENIED", 403);

        TaskBoardSnapshot snap;
        var triggerNotify = false;
        switch (input.Action)
        {
            case "snapshot":
                snap = engine.Snapshot();
                break;
            case "createCard":
            {
                var owner = ParseOwner(input.Owner, TaskBoardCardOwner.User);
                snap = engine.CreateCard(
                    input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400),
                    input.Title ?? "",
                    input.Body,
                    owner: owner,
                    externalOwnerName: input.ExternalOwnerName,
                    dueDate: input.DueDate,
                    dailyAsk: input.DailyAsk ?? false,
                    projectPath: input.ProjectPath,
                    doneCriteria: input.DoneCriteria,
                    criteriaPointers: input.CriteriaPointers,
                    originProposalId: input.OriginProposalId,
                    originRound: input.OriginRound);
                triggerNotify = !string.IsNullOrWhiteSpace(input.DueDate);
                break;
            }
            case "updateCard":
            {
                TaskBoardCardOwner? owner = string.IsNullOrWhiteSpace(input.Owner) ? null : ParseOwner(input.Owner, TaskBoardCardOwner.User);
                snap = engine.UpdateCard(
                    input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400),
                    input.CardId ?? "",
                    input.ExpectedCardRevision ?? throw new HostError("BAD_INPUT", 400),
                    input.Title ?? "",
                    input.Body,
                    owner: owner,
                    externalOwnerName: input.ExternalOwnerName,
                    setDueDate: input.DueDate != null,
                    dueDate: input.DueDate,
                    dailyAsk: input.DailyAsk,
                    setProjectPath: input.ProjectPath != null,
                    projectPath: input.ProjectPath,
                    setDoneCriteria: input.DoneCriteria != null,
                    doneCriteria: input.DoneCriteria,
                    setCriteriaPointers: input.CriteriaPointers != null,
                    criteriaPointers: input.CriteriaPointers,
                    confirmExternalSwitch: input.ConfirmExternalSwitch);
                triggerNotify = input.DueDate != null;
                break;
            }
            case "deleteCard":
                snap = engine.DeleteCard(
                    input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400),
                    input.CardId ?? "",
                    input.ExpectedCardRevision ?? throw new HostError("BAD_INPUT", 400));
                break;
            case "voidCard":
                snap = engine.VoidCard(
                    input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400),
                    input.CardId ?? "",
                    input.ExpectedCardRevision ?? throw new HostError("BAD_INPUT", 400));
                break;
            case "restoreCard":
                snap = engine.RestoreCard(
                    input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400),
                    input.CardId ?? "",
                    input.ExpectedCardRevision ?? throw new HostError("BAD_INPUT", 400));
                break;
            case "startCard":
            {
                var (wbAvailable, _, reason) = InspectWorkbench();
                if (!wbAvailable) throw new HostError("WORKBENCH_UNAVAILABLE", 409, reason);
                snap = engine.StartCard(
                    input.ExpectedBoardRevision,
                    input.CardId ?? "",
                    input.ExpectedCardRevision ?? throw new HostError("BAD_INPUT", 400));
                break;
            }
            case "moveCard":
            {
                var target = ParseColumn(input.TargetColumn);
                TaskBoardCompletionEvidence? evidence = null;
                if (target == TaskBoardColumn.Done)
                {
                    var ptrs = (input.EvidencePointers ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray();
                    var cmdOut = string.IsNullOrWhiteSpace(input.EvidenceCommandOutput) ? null : input.EvidenceCommandOutput.Trim();
                    var noEv = input.EvidenceNoEvidence || (ptrs.Length == 0 && cmdOut == null);
                    evidence = new TaskBoardCompletionEvidence(clock.GetUtcNow().ToUnixTimeMilliseconds(), ptrs, cmdOut, noEv);
                }
                snap = engine.MoveCard(
                    input.ExpectedBoardRevision,
                    input.CardId ?? "",
                    input.ExpectedCardRevision ?? throw new HostError("BAD_INPUT", 400),
                    target,
                    evidence);
                break;
            }
            case "disposeOverdue":
                snap = DisposeOverdueCard(input);
                break;
            case "mergeLegacy":
                snap = engine.MergeLegacyNewCards(input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400), legacyPath);
                break;
            case "dismissLegacyMerge":
                snap = engine.DismissLegacyMerge(input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400), legacyPath);
                break;
            case "clearOfflineBanner":
                engine.ClearOfflineMissedCount();
                snap = engine.Snapshot();
                break;
            case "evaluateReminders":
                await EvaluateRemindersAsync(detectOfflineMissed: false, token).ConfigureAwait(false);
                snap = engine.Snapshot();
                break;
            case "processDue":
                engine.ProcessDueDebounces();
                snap = engine.Snapshot();
                break;
            default:
                throw new HostError("BAD_INPUT", 400);
        }

        if (triggerNotify)
        {
            await EvaluateRemindersAsync(detectOfflineMissed: false, token).ConfigureAwait(false);
            snap = engine.Snapshot();
        }
        var (avail, models, unavailReason) = InspectWorkbench();
        return AgentDesk.ToBoardDtoStatic(snap, models, clock.GetUtcNow().ToUnixTimeMilliseconds(), avail, unavailReason);
    }

    private TaskBoardSnapshot DisposeOverdueCard(TaskBoardInput input)
    {
        var boardRev = input.ExpectedBoardRevision ?? throw new HostError("BAD_INPUT", 400);
        var cardId = input.CardId ?? throw new HostError("BAD_INPUT", 400);
        var cardRev = input.ExpectedCardRevision ?? throw new HostError("BAD_INPUT", 400);
        var snap = engine.Snapshot();
        var card = snap.Cards.FirstOrDefault(c => string.Equals(c.Id, cardId, StringComparison.Ordinal))
            ?? throw new HostError("NOT_FOUND", 404);

        return (input.Disposition ?? "").ToLowerInvariant() switch
        {
            "reschedule" => engine.UpdateCard(boardRev, cardId, cardRev, card.Title, card.Body,
                setDueDate: true, dueDate: string.IsNullOrWhiteSpace(input.DueDate) ? throw new HostError("BAD_INPUT", 400) : input.DueDate),
            "void" => engine.VoidCard(boardRev, cardId, cardRev),
            "assign_agent" => engine.UpdateCard(boardRev, cardId, cardRev, card.Title, card.Body,
                owner: TaskBoardCardOwner.Agent, confirmExternalSwitch: input.ConfirmExternalSwitch),
            "split" => SplitCard(boardRev, card, cardRev, input.SplitSubTitle, input.DueDate),
            _ => throw new HostError("BAD_INPUT", 400)
        };
    }

    private TaskBoardSnapshot SplitCard(long boardRev, TaskBoardCardRecord card, long cardRev, string? subTitle, string? newDue)
    {
        var nextTitle = string.IsNullOrWhiteSpace(subTitle) ? card.Title + "（拆分）" : subTitle.Trim();
        var after = engine.CreateCard(boardRev, nextTitle, card.Body,
            owner: card.Owner, externalOwnerName: card.ExternalOwnerName, dueDate: newDue,
            dailyAsk: card.DailyAsk, projectPath: card.ProjectPath, doneCriteria: card.DoneCriteria, criteriaPointers: card.CriteriaPointers);
        if (!string.IsNullOrWhiteSpace(newDue))
            after = engine.UpdateCard(after.BoardRevision, card.Id, cardRev, card.Title, card.Body, setDueDate: true, dueDate: newDue);
        return after;
    }

    /// <summary>Host R-99 · D-122 · #380. Evaluates pure-rule reminders and dispatches merged global notifications (0 model calls).</summary>
    internal async Task<TaskBoardReminderTrigger[]> EvaluateRemindersAsync(bool detectOfflineMissed = false, CancellationToken token = default)
    {
        var now = clock.GetUtcNow();
        var nowMin = now.ToUnixTimeMilliseconds() / 60_000;
        var localNow = TimeZoneInfo.ConvertTime(now, timeZone);
        var todayDay = localNow.Year * 10000L + localNow.Month * 100L + localNow.Day;

        var triggers = engine.EvaluateReminders(inp =>
        {
            var col = inp.Voided ? ReminderColumnLite.Voided : inp.Column switch
            {
                TaskBoardColumn.Todo => ReminderColumnLite.Todo,
                TaskBoardColumn.Doing => ReminderColumnLite.Doing,
                TaskBoardColumn.Review => ReminderColumnLite.Review,
                TaskBoardColumn.Done => ReminderColumnLite.Done,
                _ => ReminderColumnLite.Todo
            };
            var st = new ReminderEvalState(
                col, inp.DeadlineKey,
                inp.RemindAtMs.HasValue ? inp.RemindAtMs.Value / 60_000 : null,
                inp.AskAtMs / 60_000,
                inp.RemindedDeadlineKey, inp.AskedDeadlineKey, inp.DailyAsk, inp.LastDailyAskDay);
            var r = ReminderPolicyDecisions.StepReminder(st, nowMin, todayDay, inp.CreatedAlreadyExpired);
            return new TaskBoardReminderStepResult(
                r.State.RemindedKey, r.State.AskedKey, r.State.LastDailyAskDay,
                r.EmittedRemind, r.EmittedAsk, r.SuppressNotification);
        }, detectOfflineMissed);

        var toNotify = triggers
            .Where(t => !t.SuppressNotification)
            .Select(t => (t.IsAsk ? NotificationKind.Ask : NotificationKind.Remind, (string?)t.Title))
            .ToArray();
        if (toNotify.Length > 0)
            await notifications.NotifyBatchAsync(toNotify, token).ConfigureAwait(false);
        await notifications.FlushDeferredMorningAsync(token).ConfigureAwait(false);
        return triggers;
    }

    /// <summary>Host R-98 / R-99. Projects board anomalies, collapsed review summary (including review overdue count),
    /// and overdue asks into the read-only Waiting Inbox without ever modifying corrupt files.</summary>
    internal WaitingBoardSnapshot CollectForWaitingInbox()
    {
        var snap = engine.Snapshot();
        if (snap.Broken)
            return new WaitingBoardSnapshot(false, "任务看板文件损坏，无法读取", [], 0, 0, null, []);

        var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var anomalies = new List<WaitingBoardAnomalyItem>();
        var overdueAsks = new List<WaitingBoardOverdueItem>();
        var reviewCount = 0;
        var reviewOverdueCount = 0;
        long? earliestReview = null;

        foreach (var c in snap.Cards)
        {
            if (c.Voided) continue;
            var isOverdue = c.AskAtMs is { } askAt && nowMs >= askAt;
            if (c.Column == TaskBoardColumn.Review)
            {
                reviewCount++;
                if (isOverdue) reviewOverdueCount++;
                var ts = c.UpdatedAt.ToUnixTimeMilliseconds();
                if (earliestReview == null || ts < earliestReview.Value) earliestReview = ts;
                continue;
            }
            if (c.Column == TaskBoardColumn.Done) continue;

            if (c.Anomaly || c.NeedsYou)
            {
                anomalies.Add(new WaitingBoardAnomalyItem(
                    c.Id,
                    string.IsNullOrWhiteSpace(c.Title) ? "未命名卡片" : c.Title,
                    c.SessionId,
                    c.UpdatedAt.ToUnixTimeMilliseconds(),
                    c.AnomalyCode));
            }
            if (isOverdue && c.AskedDeadlineKey == c.DeadlineKey)
            {
                overdueAsks.Add(new WaitingBoardOverdueItem(
                    c.Id,
                    string.IsNullOrWhiteSpace(c.Title) ? "未命名卡片" : c.Title,
                    c.AskAtMs!.Value,
                    IsUnansweredAsk: true,
                    StatusNote: c.DueDate != null ? $"原期限 {c.DueDate}" : "已过期限"));
            }
        }
        return new WaitingBoardSnapshot(true, null, anomalies.ToArray(), reviewCount, reviewOverdueCount, earliestReview, overdueAsks.ToArray());
    }

    /// <summary>Host R-87 · #380. Read-only lookup for <c>longe://task_card/&lt;cardId&gt;</c> pointer resolution.</summary>
    internal TaskBoardCardRecord? FindCard(string cardId)
    {
        var snap = engine.Snapshot();
        return snap.Broken ? null : snap.Cards.FirstOrDefault(c => string.Equals(c.Id, cardId, StringComparison.Ordinal));
    }

    private (bool Available, TaskBoardModelChoiceView[] Models, string? Reason) InspectWorkbench()
    {
        if (borrowDesk == null) return (false, [], "Agent 工作台未启用，不能开工派发；看板仍可查看、编辑与提醒。");
        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk == null) return (false, [], "Agent 工作台未启用，不能开工派发；看板仍可查看、编辑与提醒。");
            return (true, desk.ListBoardModels(), null);
        }
    }

    private static TaskBoardCardOwner ParseOwner(string? raw, TaskBoardCardOwner fallback) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "" => fallback,
        "user" => TaskBoardCardOwner.User,
        "agent" => TaskBoardCardOwner.Agent,
        "external" => TaskBoardCardOwner.External,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    private static TaskBoardColumn ParseColumn(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "todo" => TaskBoardColumn.Todo,
        "doing" => TaskBoardColumn.Doing,
        "review" => TaskBoardColumn.Review,
        "done" => TaskBoardColumn.Done,
        _ => throw new HostError("BAD_INPUT", 400)
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        reminderTimer?.Dispose();
        engine.Dispose();
    }

    private sealed class HostStorageGate(StorageHealth health) : IStorageGate
    {
        public bool AllowsRequest => health.Admits(StorageWork.Request);
        public bool AllowsAutomatic => health.Admits(StorageWork.Automatic);
        public bool AllowsChange => health.Admits(StorageWork.Change);
        public bool Report(Exception error, string area) => health.Report(error, area);
    }

    private sealed class HostBoardAdapter(Func<(AgentDesk? Desk, IDisposable? Lease)>? borrowDesk) : ITaskBoardHostAdapter
    {
        public object SessionSync { get; } = new();

        public TaskBoardAuthCheck ValidatePreauth(TaskBoardAuthConfig config)
        {
            if (borrowDesk == null)
                return new(false, false, "WORKBENCH_UNAVAILABLE", "Agent 工作台未启用，不能开工派发。");
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk == null)
                    return new(false, false, "WORKBENCH_UNAVAILABLE", "Agent 工作台未启用，不能开工派发。");
                return desk.ValidateBoardPreauth(config);
            }
        }

        public TaskBoardStartResult StartSession(
            TaskBoardCardRecord card, TaskBoardAuthConfig config, string? effectiveRoot, string? effectiveWorkspaceId, string prompt)
        {
            if (borrowDesk == null)
                return new(false, ErrorCode: "WORKBENCH_UNAVAILABLE", ErrorMessage: "Agent 工作台未启用，不能开工派发。");
            var (desk, lease) = borrowDesk();
            using (lease)
            {
                if (desk == null)
                    return new(false, ErrorCode: "WORKBENCH_UNAVAILABLE", ErrorMessage: "Agent 工作台未启用，不能开工派发。");
                return desk.StartBoardSession(card, config, effectiveRoot, effectiveWorkspaceId, prompt);
            }
        }

        public TaskBoardSessionLive ReadSession(string sessionId)
        {
            if (borrowDesk == null) return new(false, -1, false, null);
            var (desk, lease) = borrowDesk();
            using (lease) return desk?.ReadBoardSession(sessionId) ?? new(false, -1, false, null);
        }

        public void RegisterWorktree(ManagedWorktreeEntry entry)
        {
            if (borrowDesk == null) return;
            var (desk, lease) = borrowDesk();
            using (lease) desk?.RegisterBoardWorktree(entry);
        }
    }
}
