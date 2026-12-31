using System.Text.Json;

namespace Longe.Agent;

/// <summary>Host R-98 · D-122 · #379. Read-only projection of one item waiting for the owner inside Workbench.
/// Carries only the four allowed metadata fields (source, category, waitingSince, expiresAt) plus navigation IDs.</summary>
public sealed record WaitingSessionItem(
    string Id,
    string Kind,
    string CategoryLabel,
    string SourceLabel,
    long WaitingSinceMs,
    long? ExpiresAtMs,
    string SessionId,
    string? SubId = null,
    bool IsIncognito = false,
    string? StatusNote = null);

/// <summary>Host R-98 · #379. Read-only projection of taskboard anomaly / review / overdue items.</summary>
public sealed record WaitingBoardAnomalyItem(
    string CardId,
    string Title,
    string? SessionId,
    long WaitingSinceMs,
    string? AnomalyCode);

public sealed record WaitingBoardOverdueItem(
    string CardId,
    string Title,
    long WaitingSinceMs,
    bool IsUnansweredAsk,
    string? StatusNote);

public sealed record WaitingBoardSnapshot(
    bool Readable,
    string? DegradedReason,
    WaitingBoardAnomalyItem[] Anomalies,
    int ReviewCount,
    int ReviewOverdueCount,
    long? EarliestReviewSinceMs,
    WaitingBoardOverdueItem[] OverdueAsks);

/// <summary>Host R-98 · #379. Combined read-only snapshot collected from Workbench without persisting or modifying any file.</summary>
public sealed record WaitingWorkbenchSnapshot(
    WaitingSessionItem[] Items,
    string[] ActiveWaitingSessionIds,
    int BrokenSessionCount,
    WaitingBoardSnapshot Board);

public sealed partial class AgentDesk
{
    private const long ExpiredInboxRetentionMs = 7L * 86_400_000L;

    // In-memory only: cleared on restart; tracks expired/interrupted sessions already seen by the owner.
    private readonly HashSet<string> viewedExpiredSessions = new(StringComparer.Ordinal);

    /// <summary>Host R-98 · #379. Marks a 7-day expired/interrupted session row as viewed so it leaves the inbox.
    /// Never approves or mutates any session state.</summary>
    public void MarkExpiredSessionViewed(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (sync)
        {
            viewedExpiredSessions.Add(sessionId);
        }
    }

    /// <summary>Host R-98 · #379. Pure read-only collection of all waiting items inside Workbench:
    /// active questions/approvals, pending/unknown external write diff cards, 7-day unseen EXPIRED/RESTART sessions,
    /// and board anomalies/review counts. Never writes to disk, never logs titles, never mutates broken files.</summary>
    public WaitingWorkbenchSnapshot CollectWaitingWorkbench(long nowMs)
    {
        var items = new List<WaitingSessionItem>();
        var activeWaitSessions = new HashSet<string>(StringComparer.Ordinal);
        var seenWriteCardIds = new HashSet<string>(StringComparer.Ordinal);
        var brokenSessions = 0;

        lock (sync)
        {
            if (closed)
                return new WaitingWorkbenchSnapshot([], [], 0, new WaitingBoardSnapshot(true, null, [], 0, 0, null, []));

            // 1. Active in-memory pending decisions (questions, plans, document/action/web/covenant approvals).
            // Incognito sessions live in memory only and naturally vanish once closed.
            foreach (var job in active.Values)
            {
                if (job.Pending is not { } wait) continue;
                var s = job.Session;
                activeWaitSessions.Add(s.Id);
                var (kind, category) = ClassifyPendingDecision(wait.Kind);
                var sourceLabel = s.Incognito
                    ? "无痕会话"
                    : string.IsNullOrWhiteSpace(s.ListTitle) ? "未命名会话" : s.ListTitle;
                var sinceMs = wait.CreatedAt > DateTimeOffset.MinValue
                    ? wait.CreatedAt.ToUnixTimeMilliseconds()
                    : (s.Events.LastOrDefault()?.Time.ToUnixTimeMilliseconds() ?? nowMs);
                long? expiresAtMs = wait.Until < DateTimeOffset.MaxValue.AddDays(-1)
                    ? wait.Until.ToUnixTimeMilliseconds()
                    : null;
                items.Add(new WaitingSessionItem(
                    Id: $"session:{s.Id}:{wait.Id}",
                    Kind: kind,
                    CategoryLabel: category,
                    SourceLabel: sourceLabel,
                    WaitingSinceMs: sinceMs,
                    ExpiresAtMs: expiresAtMs,
                    SessionId: s.Id,
                    SubId: wait.Id,
                    IsIncognito: s.Incognito));
            }

            // 2. Live in-memory external resource write diff cards (pending / outcome_unknown).
            lock (resourceWriteSync)
            {
                foreach (var (sessionId, list) in resourceWriteCards)
                {
                    foreach (var card in list)
                    {
                        if (card.Status is not (ResourceWriteCardStatus.Pending or ResourceWriteCardStatus.OutcomeUnknown))
                            continue;
                        if (!seenWriteCardIds.Add(card.CardId)) continue;
                        var isUnknown = card.Status == ResourceWriteCardStatus.OutcomeUnknown;
                        var title = string.IsNullOrWhiteSpace(card.AfterTitle) ? card.BeforeTitle : card.AfterTitle;
                        var src = string.IsNullOrWhiteSpace(title) ? card.AppName : $"{card.AppName} · {title}";
                        items.Add(new WaitingSessionItem(
                            Id: $"write-diff:{sessionId}:{card.CardId}",
                            Kind: "resource_write_diff",
                            CategoryLabel: isUnknown ? "外写结果待核对" : "外部改写待确认",
                            SourceLabel: src,
                            WaitingSinceMs: nowMs,
                            ExpiresAtMs: null,
                            SessionId: sessionId,
                            SubId: card.CardId,
                            IsIncognito: false,
                            StatusNote: isUnknown ? "上次中断，不确定是否已写入" : null));
                    }
                }
            }

            // 3. Scan persisted sessions read-only: persisted unknown write diff cards + 7-day unseen EXPIRED/RESTART.
            foreach (var id in log.List())
            {
                Conversation s;
                try
                {
                    s = log.Read(id);
                }
                catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException)
                {
                    brokenSessions++;
                    continue;
                }

                if (s.Tutorial || s.Archived) continue;

                // Persisted outcome_unknown write diff cards (surviving restart).
                foreach (var card in ProjectWriteCards(s))
                {
                    if (card.Status is not ("pending" or "outcome_unknown")) continue;
                    if (!seenWriteCardIds.Add(card.CardId)) continue;
                    var isUnknown = card.Status == "outcome_unknown";
                    var title = string.IsNullOrWhiteSpace(card.AfterTitle) ? card.BeforeTitle : card.AfterTitle;
                    var src = string.IsNullOrWhiteSpace(title) ? card.AppName : $"{card.AppName} · {title}";
                    var stamp = s.Events.LastOrDefault(e => e.Item.ResourceWriteCard?.CardId == card.CardId)?.Time.ToUnixTimeMilliseconds()
                        ?? s.Events.LastOrDefault()?.Time.ToUnixTimeMilliseconds()
                        ?? nowMs;
                    items.Add(new WaitingSessionItem(
                        Id: $"write-diff:{s.Id}:{card.CardId}",
                        Kind: "resource_write_diff",
                        CategoryLabel: isUnknown ? "外写结果待核对" : "外部改写待确认",
                        SourceLabel: src,
                        WaitingSinceMs: stamp,
                        ExpiresAtMs: null,
                        SessionId: s.Id,
                        SubId: card.CardId,
                        IsIncognito: s.Incognito,
                        StatusNote: isUnknown ? "上次中断，不确定是否已写入" : null));
                }

                // 7-day unseen EXPIRED or RESTART interrupted waiting sessions.
                if (active.ContainsKey(s.Id) || viewedExpiredSessions.Contains(s.Id)) continue;
                var lastSubstantive = s.Events.LastOrDefault(e => e.Item.Kind is not ("read" or "unread"));
                if (lastSubstantive == null) continue;
                var isExpiredOrRestart = lastSubstantive.Item.Kind == "interrupt" &&
                    lastSubstantive.Item.Code is "EXPIRED" or "RESTART";
                if (!isExpiredOrRestart) continue;
                var readAfter = s.Events.Any(e => e.Seq > lastSubstantive.Seq && e.Item.Kind == "read");
                if (readAfter) continue;
                var eventMs = lastSubstantive.Time.ToUnixTimeMilliseconds();
                if (nowMs - eventMs > ExpiredInboxRetentionMs) continue;
                var expiredLabel = s.Incognito
                    ? "无痕会话"
                    : string.IsNullOrWhiteSpace(s.ListTitle) ? "未命名会话" : s.ListTitle;
                items.Add(new WaitingSessionItem(
                    Id: $"session-expired:{s.Id}:{lastSubstantive.Seq}",
                    Kind: "session_expired",
                    CategoryLabel: lastSubstantive.Item.Code == "EXPIRED" ? "等待已超时" : "重启中断待核对",
                    SourceLabel: expiredLabel,
                    WaitingSinceMs: eventMs,
                    ExpiresAtMs: null,
                    SessionId: s.Id,
                    SubId: lastSubstantive.Item.Code,
                    IsIncognito: s.Incognito,
                    StatusNote: lastSubstantive.Item.Code == "EXPIRED" ? "已超过等待期限" : "宿主重启时中断"));
            }

            // 4. TaskBoard fallback collection (used before Host takes over the board in #380; Host overrides via hostBoardSource).
            // Never acquire ExternalTaskBoard.sync while holding AgentDesk.sync (prevents AB-BA deadlock).
            var boardSnap = ExternalTaskBoard != null
                ? new WaitingBoardSnapshot(true, null, [], 0, 0, null, [])
                : CollectOwnTaskBoardWaiting();
            return new WaitingWorkbenchSnapshot(
                Items: items.ToArray(),
                ActiveWaitingSessionIds: activeWaitSessions.ToArray(),
                BrokenSessionCount: brokenSessions,
                Board: boardSnap);
        }
    }

    private WaitingBoardSnapshot CollectOwnTaskBoardWaiting()
    {
        try
        {
            var snap = Board.Snapshot();
            if (snap.Broken)
                return new WaitingBoardSnapshot(false, "任务看板文件损坏，无法读取", [], 0, 0, null, []);
            var anomalies = new List<WaitingBoardAnomalyItem>();
            var reviewCount = 0;
            long? earliestReview = null;
            foreach (var c in snap.Cards)
            {
                if (c.Column == TaskBoardColumn.Review)
                {
                    reviewCount++;
                    var ts = c.UpdatedAt.ToUnixTimeMilliseconds();
                    if (earliestReview == null || ts < earliestReview.Value) earliestReview = ts;
                }
                if (c.Anomaly || c.NeedsYou)
                {
                    anomalies.Add(new WaitingBoardAnomalyItem(
                        c.Id,
                        string.IsNullOrWhiteSpace(c.Title) ? "未命名卡片" : c.Title,
                        c.SessionId,
                        c.UpdatedAt.ToUnixTimeMilliseconds(),
                        c.AnomalyCode));
                }
            }
            return new WaitingBoardSnapshot(true, null, anomalies.ToArray(), reviewCount, 0, earliestReview, []);
        }
        catch (Exception ex) when (ex is IOException or JsonException or DeskError or UnauthorizedAccessException)
        {
            return new WaitingBoardSnapshot(false, "任务看板读取失败", [], 0, 0, null, []);
        }
    }

    private static (string Kind, string CategoryLabel) ClassifyPendingDecision(string decisionKind) => decisionKind switch
    {
        "question" => ("session_question", "会话提问"),
        "plan" or ProjectPlan.DecisionKind or ProjectPlan.AmendDecisionKind => ("session_approval", "计划确认"),
        "document" => ("session_approval", "文档批准"),
        "covenant" => ("session_approval", "六辔立约"),
        _ => ("session_approval", "操作批准"),
    };
}
