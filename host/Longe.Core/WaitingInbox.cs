using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>Host R-98 · D-122 · #379. Caller kinds for the read-only Waiting Inbox boundary.</summary>
public enum WaitingInboxCaller
{
    TrustedUi,
    DesktopQuit,
    SandboxApp,
    WorkbenchPage,
    RemoteTunnel,
}

/// <summary>Host R-98 · D-122 · #379. Source category of one item waiting for the owner's decision.</summary>
public enum WaitingItemKind
{
    SessionQuestion,
    SessionApproval,
    ResourceWriteDiff,
    SessionExpired,
    BoardAnomaly,
    BoardReviewGroup,
    BoardOverdueAsk,
    AppPendingOp,
    WiringReconfirm,
    PublishUnknown,
    AppProposal,
    ProposalLoopAlert,
}

/// <summary>Pure decision core mirroring <c>Formal.WaitingInbox</c> 1:1.</summary>
public static class WaitingInboxDecisions
{
    public sealed record RawRankItem(
        long Id,
        WaitingItemKind Kind,
        bool HasMatchingSessionWait,
        long? ExpiresAtUnixMs,
        long WaitingSinceUnixMs,
        bool IsUnansweredAsk,
        bool IsIncognito);

    /// <summary>R-98 (canRead). Only trusted UI and desktop quit channel may read the inbox.</summary>
    public static bool CanRead(WaitingInboxCaller caller) => caller is WaitingInboxCaller.TrustedUi or WaitingInboxCaller.DesktopQuit;

    /// <summary>R-98 (shouldPersist). Inbox items are always derived on demand and never persisted.</summary>
    public static bool ShouldPersist(RawRankItem _) => false;

    /// <summary>R-98 (includeRawItem). Deduplicates board anomaly overlapping with a session wait and collapses review rows.</summary>
    public static bool IncludeRawItem(WaitingItemKind kind, bool hasMatchingSessionWait) => kind switch
    {
        WaitingItemKind.BoardReviewGroup => false,
        WaitingItemKind.BoardAnomaly => !hasMatchingSessionWait,
        _ => true,
    };

    /// <summary>R-98 (priorityTier). 0 = expiring, 1 = normal waiting, 2 = unanswered ask (bottom).</summary>
    public static int PriorityTier(long? expiresAtUnixMs, bool isUnansweredAsk) =>
        isUnansweredAsk ? 2 : expiresAtUnixMs.HasValue ? 0 : 1;

    /// <summary>R-98 (rankBefore). Expiring items ordered earliest-expiry first; normal oldest-first; unanswered asks last.</summary>
    public static bool RankBefore(RawRankItem a, RawRankItem b)
    {
        var ta = PriorityTier(a.ExpiresAtUnixMs, a.IsUnansweredAsk);
        var tb = PriorityTier(b.ExpiresAtUnixMs, b.IsUnansweredAsk);
        if (ta != tb) return ta < tb;
        var ka = a.ExpiresAtUnixMs.HasValue && !a.IsUnansweredAsk ? a.ExpiresAtUnixMs.Value : a.WaitingSinceUnixMs;
        var kb = b.ExpiresAtUnixMs.HasValue && !b.IsUnansweredAsk ? b.ExpiresAtUnixMs.Value : b.WaitingSinceUnixMs;
        if (ka != kb) return ka < kb;
        return a.Id < b.Id;
    }

    /// <summary>R-98 (reviewSummaryCount). Any positive number of review cards collapses into one summary row.</summary>
    public static int? ReviewSummaryCount(int count) => count <= 0 ? null : count;
}

/// <summary>One read-only item in the owner's 「等你拍板」 inbox (R-98, #379).
/// Contains only the four metadata fields (source, category, waitingSince, expiresAt) plus navigation target—never commands, diffs or body text.</summary>
public sealed record WaitingInboxItem(
    string Id,
    string Kind,
    string CategoryLabel,
    string SourceLabel,
    string SourceKind,
    long WaitingSinceMs,
    long? ExpiresAtMs,
    string TargetKind,
    string TargetId,
    string? SubId = null,
    int? Count = null,
    int? OverdueCount = null,
    bool IsUnansweredAsk = false,
    bool IsIncognito = false,
    string? StatusNote = null,
    string? ProposalDraftPreview = null,
    string? Consequence = null,
    string? Destination = null,
    string[]? EvidencePointers = null);

/// <summary>Degraded source notice when one underlying store cannot be read (R-98, never modifies broken files).</summary>
public sealed record WaitingInboxDegradedSource(string SourceId, string SourceLabel, string Reason);

/// <summary>Full read-only snapshot of 「等你拍板」 derived on demand without persisting to disk.</summary>
public sealed record WaitingInboxSnapshot(
    long GeneratedAtMs,
    int TotalCount,
    WaitingInboxItem[] Items,
    WaitingInboxDegradedSource[] DegradedSources,
    bool HasApproveAction = false);

/// <summary>Request to mark an expired/interrupted session row as viewed so it disappears from the inbox.</summary>
public sealed record WaitingInboxAckInput(string SessionId);

/// <summary>Check whether an inbox item is still pending (returns alreadyHandled=true when resolved in another window).</summary>
public sealed record WaitingInboxCheckInput(string ItemId);

public sealed record WaitingInboxCheckResult(bool StillPending, bool AlreadyHandled, string Message);

/// <summary>Pure projection helper that deduplicates, summarizes review cards, sorts and isolates degraded sources (R-98).</summary>
public static class WaitingInboxAggregator
{
    public sealed record RawEntry(
        WaitingInboxItem Item,
        WaitingItemKind Kind,
        bool HasMatchingSessionWait = false);

    public static WaitingInboxSnapshot Build(
        IEnumerable<RawEntry> entries,
        int reviewCardCount,
        int reviewOverdueCount,
        long? earliestReviewSinceMs,
        IEnumerable<WaitingInboxDegradedSource> degradedSources,
        long nowMs)
    {
        var kept = new List<(long Seq, WaitingInboxDecisions.RawRankItem Rank, WaitingInboxItem Item)>();
        long seq = 0;
        foreach (var e in entries)
        {
            if (!WaitingInboxDecisions.IncludeRawItem(e.Kind, e.HasMatchingSessionWait)) continue;
            seq++;
            kept.Add((seq, new WaitingInboxDecisions.RawRankItem(
                seq, e.Kind, e.HasMatchingSessionWait, e.Item.ExpiresAtMs, e.Item.WaitingSinceMs,
                e.Item.IsUnansweredAsk, e.Item.IsIncognito), e.Item));
        }

        if (WaitingInboxDecisions.ReviewSummaryCount(reviewCardCount) is { } reviewCount)
        {
            seq++;
            var note = reviewOverdueCount > 0
                ? $"{reviewCount} 张待验收（其中 {reviewOverdueCount} 张已过期）"
                : $"{reviewCount} 张待验收";
            var summaryItem = new WaitingInboxItem(
                Id: "board:review-summary",
                Kind: "board_review_group",
                CategoryLabel: "看板待验收",
                SourceLabel: "任务看板",
                SourceKind: "taskboard",
                WaitingSinceMs: earliestReviewSinceMs ?? nowMs,
                ExpiresAtMs: null,
                TargetKind: "taskboard_review",
                TargetId: "review",
                Count: reviewCount,
                OverdueCount: reviewOverdueCount > 0 ? reviewOverdueCount : null,
                StatusNote: note);
            kept.Add((seq, new WaitingInboxDecisions.RawRankItem(
                seq, WaitingItemKind.BoardReviewGroup, false, null, summaryItem.WaitingSinceMs, false, false), summaryItem));
        }

        // Deterministic insertion sort using the exact verified comparator WaitingInboxDecisions.RankBefore.
        var sorted = new List<(long Seq, WaitingInboxDecisions.RawRankItem Rank, WaitingInboxItem Item)>(kept.Count);
        foreach (var item in kept)
        {
            var idx = 0;
            while (idx < sorted.Count && !WaitingInboxDecisions.RankBefore(item.Rank, sorted[idx].Rank))
                idx++;
            sorted.Insert(idx, item);
        }

        var items = sorted.Select(x => x.Item).ToArray();
        var degraded = degradedSources.ToArray();
        return new WaitingInboxSnapshot(
            GeneratedAtMs: nowMs,
            TotalCount: items.Length,
            Items: items,
            DegradedSources: degraded,
            HasApproveAction: false);
    }
}
