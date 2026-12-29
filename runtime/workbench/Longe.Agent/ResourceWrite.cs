using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Longe.Agent;

// M15 #338, M15-11, D-116, D-117, Shiye R-14 / R-15, Workbench R-60.
// Write-side resource interface (longe.resource.write@1) contracts, pure policy mirrored 1-to-1 by
// formal/Formal/ResourceWrite.lean, tool schema/parser, diff metrics, and journal metadata records.

public sealed record ExternalResourceWriteProposeResult(
    bool Ok,
    string Code,
    ExternalResourceContainer? Container,
    ExternalResourceItem? Item,
    string CurrentDigest,
    string? Detail = null);

public sealed record ExternalResourceWriteApplyResult(
    bool Ok,
    string Code,
    ExternalResourceContainer? Container,
    ExternalResourceItem? Item,
    string PreviousDigest,
    string NewDigest,
    string ContentDigest,
    string? Detail = null);

internal enum ResourceGrantKind
{
    None,
    ReadOnly,
    WriteGrant
}

internal enum ResourceWriteGrantStatus
{
    Active,
    Revoked,
    Expired,
    StaleGeneration,
    WiringVoid
}

internal enum ResourceWriteOp
{
    Update,
    Create,
    Delete
}

internal enum ResourceWriteActor
{
    User,
    Agent,
    AppPage,
    Executor
}

internal enum ResourceWriteCardStatus
{
    Pending,
    Accepted,
    Applied,
    Rejected,
    Voided,
    OutcomeUnknown
}

internal enum ResourceWriteProposeVerdict
{
    ShowCard,
    DenyReadOnly,
    DenyNoWriteGrant,
    DenyDelete,
    DenyCrossContainer,
    DenyCrossExecutor,
    DenyBinding,
    DenySizeLimit,
    DenyPendingLimit,
    DenyStaleDigest
}

internal enum ResourceWriteAcceptVerdict
{
    IssueReceipt,
    DenyNonUser,
    DenyCardState,
    DenyGrantInvalid,
    DenyDigestDrift
}

internal enum ResourceWriteApplyVerdict
{
    CommitWrite,
    DenyNotAccepted,
    DenyReceiptSpent,
    DenyGrantInvalid,
    DenyOldDigestMismatch,
    DenyContentMismatch,
    DenyDelete
}

internal enum ResourceWriteReconcileOutcome
{
    ConfirmedApplied,
    ConfirmedUnchanged,
    DriftedOther,
    StillUnknown
}

/// <summary>M15 #339 Part 1, Shiye R-18. Mirrors <c>Formal.ManuscriptProvenance.MergeCardVerdict</c>.</summary>
internal enum ResourceWriteMergeCardVerdict
{
    MergeIntoExistingCard,
    CreateNewCard,
    DenySizeLimit
}

/// <summary>M15 #338, Shiye R-14 / R-15, Workbench R-60.
/// Pure decision rules replayed exhaustively against <c>formal/Formal/ResourceWrite.lean</c>.</summary>
internal static class ResourceWritePolicy
{
    internal const string InterfaceId = "longe.resource.write@1";
    internal const string ToolName = "propose_resource_write";
    internal const string WriteAction = "write";
    internal const string ToolVersion = "1.0.0";
    internal const int MaxWriteBytes = 64 * 1024;
    internal const int MaxPendingCardsPerTurn = 10;
    internal const int MaxTitleChars = 120;

    internal static bool WriteGrantValid(ResourceGrantKind kind, ResourceWriteGrantStatus status) =>
        kind == ResourceGrantKind.WriteGrant && status == ResourceWriteGrantStatus.Active;

    internal static bool WriteBindingsMatch(
        bool sameSession, bool sameAppIdentity, bool sameAppGeneration,
        bool sameContainer, bool sameExecutor, bool wiringUsable) =>
        sameSession && sameAppIdentity && sameAppGeneration &&
        sameContainer && sameExecutor && wiringUsable;

    internal static ResourceWriteProposeVerdict EvaluatePropose(
        ResourceGrantKind grantKind, bool grantActive, ResourceWriteOp op,
        bool sameContainer, bool sameExecutor, bool bindingsOk,
        bool withinSize, bool underPending, bool baseDigestOk)
    {
        if (op == ResourceWriteOp.Delete) return ResourceWriteProposeVerdict.DenyDelete;
        if (grantKind == ResourceGrantKind.ReadOnly) return ResourceWriteProposeVerdict.DenyReadOnly;
        if (grantKind == ResourceGrantKind.None || !grantActive) return ResourceWriteProposeVerdict.DenyNoWriteGrant;
        if (!sameContainer) return ResourceWriteProposeVerdict.DenyCrossContainer;
        if (!sameExecutor) return ResourceWriteProposeVerdict.DenyCrossExecutor;
        if (!bindingsOk) return ResourceWriteProposeVerdict.DenyBinding;
        if (!withinSize) return ResourceWriteProposeVerdict.DenySizeLimit;
        if (!underPending) return ResourceWriteProposeVerdict.DenyPendingLimit;
        if (!baseDigestOk) return ResourceWriteProposeVerdict.DenyStaleDigest;
        return ResourceWriteProposeVerdict.ShowCard;
    }

    internal static ResourceWriteAcceptVerdict EvaluateAccept(
        ResourceWriteActor actor, AccessMode _mode, ResourceWriteCardStatus card,
        bool grantStillValid, bool sameGeneration, bool digestMatches)
    {
        if (actor != ResourceWriteActor.User) return ResourceWriteAcceptVerdict.DenyNonUser;
        if (card != ResourceWriteCardStatus.Pending) return ResourceWriteAcceptVerdict.DenyCardState;
        if (!grantStillValid || !sameGeneration) return ResourceWriteAcceptVerdict.DenyGrantInvalid;
        if (!digestMatches) return ResourceWriteAcceptVerdict.DenyDigestDrift;
        return ResourceWriteAcceptVerdict.IssueReceipt;
    }

    internal static ResourceWriteApplyVerdict EvaluateApply(
        ResourceWriteCardStatus card, ResourceWriteOp op,
        bool receiptFresh, bool grantStillValid, bool sameGeneration,
        bool oldDigestMatches, bool appliedContentMatches)
    {
        if (op == ResourceWriteOp.Delete) return ResourceWriteApplyVerdict.DenyDelete;
        if (card != ResourceWriteCardStatus.Accepted) return ResourceWriteApplyVerdict.DenyNotAccepted;
        if (!receiptFresh) return ResourceWriteApplyVerdict.DenyReceiptSpent;
        if (!grantStillValid || !sameGeneration) return ResourceWriteApplyVerdict.DenyGrantInvalid;
        if (!oldDigestMatches) return ResourceWriteApplyVerdict.DenyOldDigestMismatch;
        if (!appliedContentMatches) return ResourceWriteApplyVerdict.DenyContentMismatch;
        return ResourceWriteApplyVerdict.CommitWrite;
    }

    internal static ResourceWriteCardStatus InvalidateInFlight(
        ResourceWriteCardStatus card, bool revoked, bool generationChanged, bool wiringBroken) =>
        card == ResourceWriteCardStatus.Pending && (revoked || generationChanged || wiringBroken)
            ? ResourceWriteCardStatus.Voided
            : card;

    internal static ResourceWriteReconcileOutcome ReconcileUnknown(
        bool probeSucceeded, bool matchesProposed, bool matchesBefore)
    {
        if (!probeSucceeded) return ResourceWriteReconcileOutcome.StillUnknown;
        if (matchesProposed) return ResourceWriteReconcileOutcome.ConfirmedApplied;
        if (matchesBefore) return ResourceWriteReconcileOutcome.ConfirmedUnchanged;
        return ResourceWriteReconcileOutcome.DriftedOther;
    }

    internal static bool IsAppliedReceipt(ResourceWriteCardStatus card, bool _modelClaimsModified) =>
        card == ResourceWriteCardStatus.Applied;

    /// <summary>M15 #339 Part 1, Shiye R-18. Replayed exhaustively against <c>Formal.ManuscriptProvenance.mergeVolumeDiffCard</c>.
    /// Same-turn edits targeting the same container/volume with an existing pending card on the same base digest
    /// merge into that single diff card rather than creating multiple cards, subject to the 64 KiB cap.</summary>
    internal static ResourceWriteMergeCardVerdict MergeVolumeDiffCard(
        bool sameTurn, bool sameContainer, bool sameItem,
        bool existingPending, bool baseDigestMatches, bool mergedWithinSize)
    {
        if (!mergedWithinSize) return ResourceWriteMergeCardVerdict.DenySizeLimit;
        if (sameTurn && sameContainer && sameItem && existingPending && baseDigestMatches)
            return ResourceWriteMergeCardVerdict.MergeIntoExistingCard;
        return ResourceWriteMergeCardVerdict.CreateNewCard;
    }
}

/// <summary>M15 #338. Durable session trace metadata for an external write diff card (never stores rejected bodies at provider).</summary>
internal sealed record ResourceWriteCardMeta(
    string CardId,
    string TaskId,
    string Step,
    string Proposer,
    string AppKey,
    string AppIdentity,
    string AppName,
    string AppPublisher,
    long AppGeneration,
    string ContainerId,
    string ContainerName,
    string ItemId,
    string Mode,
    string BeforeTitle,
    string AfterTitle,
    int BeforeChars,
    int AfterChars,
    int CharDelta,
    bool MajorChange,
    string BeforeDigest,
    string ProposedDigest,
    string Status,
    string Decision,
    // Null fields are left out of the journal, so each one needs a default or the session cannot be read back.
    string? NewDigest = null,
    string? ReceiptId = null,
    string? ReconciledState = null,
    string? Code = null,
    string? Message = null,
    int MergedEdits = 1);

internal sealed record ProposeResourceWriteArgs(
    string ContainerId,
    string Mode,
    string? ItemId,
    string? ExpectedDigest,
    string Title,
    string Body);

internal sealed record ResourceWriteContainersInput(string Session, string ProviderKey, string? Stamp = null);
internal sealed record ResourceWriteGrantInput(string Session, string ProviderKey, string ResourceId, string ResourceLabel = "", string? Executor = null, string? Choice = null);
internal sealed record ResourceWriteRevokeInput(string Session, string? GrantId = null);
internal sealed record ResourceWriteCardInput(string Session, string CardId);
internal sealed record ResourceWriteDecideInput(string Session, string CardId, bool Accept, string? ProposedDigest = null);
internal sealed record ResourceWriteReconcileInput(string Session, string CardId);

internal sealed record ResourceWriteCardSummaryView(
    string CardId,
    string TaskId,
    string Proposer,
    string AppName,
    string AppIdentity,
    string AppPublisher,
    long AppGeneration,
    string ContainerId,
    string ContainerName,
    string ItemId,
    string Mode,
    string BeforeTitle,
    string AfterTitle,
    int BeforeChars,
    int AfterChars,
    int CharDelta,
    bool MajorChange,
    string BeforeDigest,
    string ProposedDigest,
    string? NewDigest,
    string? ReceiptId,
    string Status,
    string Decision,
    bool Applied,
    string? ReconciledState = null,
    string? Code = null,
    string? Message = null,
    int MergedEdits = 1);

internal sealed record ResourceWriteCardDetailView(
    string CardId,
    string TaskId,
    string Proposer,
    string AppKey,
    string AppName,
    string AppIdentity,
    string AppPublisher,
    long AppGeneration,
    string ContainerId,
    string ContainerName,
    string ItemId,
    string Mode,
    string BeforeTitle,
    string AfterTitle,
    string BeforeBody,
    string AfterBody,
    int BeforeChars,
    int AfterChars,
    int CharDelta,
    double ChangeRatio,
    bool MajorChange,
    LineDiff.Change? Change,
    string BeforeDigest,
    string ProposedDigest,
    string? NewDigest,
    string? ReceiptId,
    string Status,
    string Decision,
    bool Applied,
    string? ReconciledState = null,
    string? Code = null,
    string? Message = null,
    int MergedEdits = 1);

internal sealed record ResourceWriteStateView(
    bool HasGrant,
    bool HasProviders,
    bool? Usable = null,
    string? Status = null,
    string? GrantId = null,
    string? AppName = null,
    string? AppIdentity = null,
    long? AppGeneration = null,
    string? ResourceId = null,
    string? ResourceLabel = null,
    string? Action = null,
    string? Executor = null,
    string? InterfaceId = null,
    string? ProviderStatus = null,
    int PendingCount = 0,
    ResourceWriteCardSummaryView[]? Cards = null);

internal sealed record RevokeResourceWriteReply(int Revoked, int VoidedCards, ResourceWriteStateView State);
internal sealed record ResourceWriteDecideReply(bool Ok, string Status, string Code, string Message, ResourceWriteCardSummaryView Card);
internal sealed record ResourceWriteReconcileReply(bool Ok, string Outcome, string Status, string Code, string Message, ResourceWriteCardSummaryView Card);

internal sealed record ResourceWriteToolSuccess(
    bool Ok,
    string Status,
    bool Applied,
    string CardId,
    string ContainerId,
    string ItemId,
    string Mode,
    string BeforeDigest,
    string ProposedDigest,
    string Message);

internal sealed record ResourceWriteToolFailure(bool Ok, bool Applied, string Code, string Error);

internal static class ResourceWriteTools
{
    internal static string ContentDigest(string title, string body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(title + "\0" + body)));

    /// <summary>M15 #339 Part 1, Shiye R-18. Deterministic 3-way line-hunk merge for combining multiple
    /// same-turn proposed edits targeting the same volume/item relative to the common disk baseline <paramref name="baseBody"/>.
    /// Hunks that share no baseline line are both kept. Where they overlap, the whole connected region takes the
    /// newer incoming version. Insertions at the edge of a replacement, or two insertions at one point, are both
    /// kept, except that an earlier insertion the incoming text already repeats is not written twice. Incoming text
    /// is never dropped. Only lines with text are aligned: the blank lines between paragraphs all look alike and
    /// would otherwise line up one paragraph with another.</summary>
    internal static string MergeSameItemBody(string baseBody, string currentAfter, string incomingAfter)
    {
        if (string.Equals(currentAfter, incomingAfter, StringComparison.Ordinal)) return incomingAfter;
        if (string.Equals(currentAfter, baseBody, StringComparison.Ordinal)) return incomingAfter;
        if (string.Equals(incomingAfter, baseBody, StringComparison.Ordinal)) return currentAfter;

        var origin = SplitText(baseBody);
        var current = SplitText(currentAfter);
        var incoming = SplitText(incomingAfter);
        var cur = DiffHunks(origin.Lines, current.Lines);
        var inc = DiffHunks(origin.Lines, incoming.Lines);

        // A kept line takes the gap after it from the side that changed it, the newer one first.
        var curGaps = GapsByBaseLine(origin, current, cur);
        var incGaps = GapsByBaseLine(origin, incoming, inc);
        var baseLines = new TextLine[origin.Lines.Length];
        for (var i = 0; i < baseLines.Length; i++)
            baseLines[i] = new(origin.Lines[i].Text, Newer(origin.Lines[i].Gap, curGaps[i], incGaps[i]));

        var merged = new List<TextLine>();
        int pos = 0, ci = 0, ii = 0;
        while (ci < cur.Count || ii < inc.Count)
        {
            // Two insertions at one point (for example two appends): keep both unless the later one is cumulative.
            if (ci < cur.Count && ii < inc.Count && cur[ci].Inserts && inc[ii].Inserts && cur[ci].BaseStart == inc[ii].BaseStart)
            {
                var earlier = cur[ci++].Replacement;
                var later = inc[ii++];
                AppendSlice(merged, baseLines, pos, later.BaseStart);
                if (!StartsWithLines(later.Replacement, earlier) && !EndsWithLines(later.Replacement, earlier))
                    merged.AddRange(earlier);
                merged.AddRange(later.Replacement);
                pos = later.BaseStart;
                continue;
            }

            // Grow one region from the first hunk until no remaining hunk of either side overlaps it.
            var fromCurrent = ii >= inc.Count || (ci < cur.Count && Precedes(cur[ci], inc[ii]));
            var first = fromCurrent ? cur[ci] : inc[ii];
            var start = first.BaseStart;
            var end = first.BaseEnd;
            int cEnd = fromCurrent ? ci + 1 : ci, iEnd = fromCurrent ? ii : ii + 1;
            while (true)
            {
                if (cEnd < cur.Count && cur[cEnd].BaseStart < end) end = Math.Max(end, cur[cEnd++].BaseEnd);
                else if (iEnd < inc.Count && inc[iEnd].BaseStart < end) end = Math.Max(end, inc[iEnd++].BaseEnd);
                else break;
            }

            AppendSlice(merged, baseLines, pos, start);
            if (iEnd == ii)
            {
                // Only the earlier proposal touched this region. Skip an insertion the touching incoming hunk repeats.
                var repeated = first.Inserts && inc.Any(h => !h.Inserts &&
                    ((h.BaseEnd == start && EndsWithLines(h.Replacement, first.Replacement)) ||
                     (h.BaseStart == start && StartsWithLines(h.Replacement, first.Replacement))));
                if (!repeated) merged.AddRange(first.Replacement);
            }
            else
            {
                var at = start;
                for (var k = ii; k < iEnd; k++)
                {
                    AppendSlice(merged, baseLines, at, inc[k].BaseStart);
                    merged.AddRange(inc[k].Replacement);
                    at = inc[k].BaseEnd;
                }
                AppendSlice(merged, baseLines, at, end);
            }
            pos = end;
            ci = cEnd;
            ii = iEnd;
        }

        AppendSlice(merged, baseLines, pos, baseLines.Length);
        return JoinText(merged, Newer(origin.Lead, current.Lead, incoming.Lead), Newer(origin.Tail, current.Tail, incoming.Tail),
            UsualGap(incoming) ?? UsualGap(current) ?? UsualGap(origin) ?? "\n");
    }

    // One line with text, and the line breaks (with any blank lines) between it and the next one. Empty for the last.
    private readonly record struct TextLine(string Text, string Gap);

    private sealed record TextLines(string Lead, TextLine[] Lines, string Tail);

    private static TextLines SplitText(string text)
    {
        List<(int Start, int End)> spans = [];
        for (var at = 0; at <= text.Length;)
        {
            var end = text.IndexOf('\n', at);
            if (end < 0) end = text.Length;
            if (!text.AsSpan(at, end - at).IsWhiteSpace()) spans.Add((at, end));
            at = end + 1;
        }
        if (spans.Count == 0) return new(text, [], "");
        var lines = new TextLine[spans.Count];
        for (var i = 0; i < lines.Length; i++)
            lines[i] = new(text[spans[i].Start..spans[i].End], i + 1 < lines.Length ? text[spans[i].End..spans[i + 1].Start] : "");
        return new(text[..spans[0].Start], lines, text[spans[^1].End..]);
    }

    private static string JoinText(List<TextLine> lines, string lead, string tail, string usualGap)
    {
        var text = new StringBuilder(lead);
        for (var i = 0; i < lines.Count; i++)
        {
            text.Append(lines[i].Text);
            if (i + 1 < lines.Count) text.Append(lines[i].Gap.Length > 0 ? lines[i].Gap : usualGap);
        }
        return text.Append(tail).ToString();
    }

    private static string? UsualGap(TextLines text) => text.Lines.Length > 1 ? text.Lines[0].Gap : null;

    private static string Newer(string origin, string current, string incoming) => incoming != origin ? incoming : current;

    private static string[] GapsByBaseLine(TextLines origin, TextLines other, List<LineHunk> hunks)
    {
        var gaps = origin.Lines.Select(l => l.Gap).ToArray();
        int at = 0, shift = 0;
        foreach (var hunk in hunks.Append(new LineHunk(gaps.Length, gaps.Length, [])))
        {
            for (; at < hunk.BaseStart; at++)
                // The last line has no gap; that says nothing about the lines the other side keeps after it.
                if (other.Lines[at + shift].Gap is { Length: > 0 } gap) gaps[at] = gap;
            at = hunk.BaseEnd;
            shift += hunk.Replacement.Length - (hunk.BaseEnd - hunk.BaseStart);
        }
        return gaps;
    }

    private readonly record struct LineHunk(int BaseStart, int BaseEnd, TextLine[] Replacement)
    {
        internal bool Inserts => BaseStart == BaseEnd;
    }

    private static bool Precedes(LineHunk a, LineHunk b) =>
        a.BaseStart < b.BaseStart || (a.BaseStart == b.BaseStart && a.BaseEnd < b.BaseEnd);

    private static bool EndsWithLines(TextLine[] full, TextLine[] suffix) =>
        suffix.Length <= full.Length && SameText(full.AsSpan(full.Length - suffix.Length), suffix);

    private static void AppendSlice(List<TextLine> target, TextLine[] source, int from, int to)
    {
        for (var i = from; i < to && i < source.Length; i++) target.Add(source[i]);
    }

    private static bool StartsWithLines(TextLine[] full, TextLine[] prefix) =>
        prefix.Length <= full.Length && SameText(full.AsSpan(0, prefix.Length), prefix);

    private static bool SameText(ReadOnlySpan<TextLine> a, ReadOnlySpan<TextLine> b)
    {
        for (var i = 0; i < a.Length; i++)
            if (!SameText(a[i], b[i])) return false;
        return true;
    }

    private static bool SameText(TextLine a, TextLine b) => string.Equals(a.Text, b.Text, StringComparison.Ordinal);

    private static List<LineHunk> DiffHunks(TextLine[] baseLines, TextLine[] otherLines)
    {
        var m = baseLines.Length;
        var n = otherLines.Length;
        var prefix = 0;
        while (prefix < m && prefix < n && SameText(baseLines[prefix], otherLines[prefix]))
            prefix++;
        var suffix = 0;
        while (suffix < m - prefix && suffix < n - prefix &&
               SameText(baseLines[m - 1 - suffix], otherLines[n - 1 - suffix]))
            suffix++;

        var midM = m - prefix - suffix;
        var midN = n - prefix - suffix;
        var matches = new List<(int B, int O)>(prefix + suffix);
        for (var i = 0; i < prefix; i++) matches.Add((i, i));

        if (midM > 0 && midN > 0 && (long)midM * midN <= 1_000_000)
        {
            var dp = new int[midM + 1, midN + 1];
            for (var i = midM - 1; i >= 0; i--)
            {
                for (var j = midN - 1; j >= 0; j--)
                {
                    if (SameText(baseLines[prefix + i], otherLines[prefix + j]))
                        dp[i, j] = dp[i + 1, j + 1] + 1;
                    else
                        dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }
            int bi = 0, oi = 0;
            while (bi < midM && oi < midN)
            {
                if (SameText(baseLines[prefix + bi], otherLines[prefix + oi]))
                {
                    matches.Add((prefix + bi, prefix + oi));
                    bi++;
                    oi++;
                }
                else if (dp[bi + 1, oi] >= dp[bi, oi + 1]) bi++;
                else oi++;
            }
        }
        for (var k = suffix - 1; k >= 0; k--)
            matches.Add((m - 1 - k, n - 1 - k));

        var hunks = new List<LineHunk>();
        var bPos = 0;
        var oPos = 0;
        for (var k = 0; k <= matches.Count; k++)
        {
            var bLim = k < matches.Count ? matches[k].B : m;
            var oLim = k < matches.Count ? matches[k].O : n;
            if (bLim > bPos || oLim > oPos)
                hunks.Add(new LineHunk(bPos, bLim, otherLines[oPos..oLim]));
            bPos = bLim + 1;
            oPos = oLim + 1;
        }
        return hunks;
    }

    internal static int CountRunes(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    internal static (int BeforeChars, int AfterChars, int CharDelta, double ChangeRatio, bool MajorChange) ComputeChangeMetrics(
        string mode, string beforeBody, string afterBody, LineDiff.Change? change)
    {
        var beforeChars = CountRunes(beforeBody);
        var afterChars = CountRunes(afterBody);
        var delta = afterChars - beforeChars;
        if (mode == "create" || beforeChars == 0)
            return (beforeChars, afterChars, delta, afterChars > 0 ? 1.0 : 0.0, true);
        var denom = Math.Max(beforeChars, afterChars);
        if (denom == 0) return (0, 0, 0, 0.0, false);

        int deletedRunes = 0, insertedRunes = 0;
        if (change != null)
        {
            foreach (var spot in change.Spots)
            {
                foreach (var row in spot.Rows)
                {
                    if (row.Mark is not ('-' or '+')) continue;
                    var changedInRow = 0;
                    for (var i = 1; i < row.Parts.Length; i += 2)
                        changedInRow += CountRunes(row.Parts[i]);
                    if (row.Mark == '-') deletedRunes += changedInRow;
                    else insertedRunes += changedInRow;
                }
            }
        }
        double ratio;
        if (change is { Hidden: > 0 })
        {
            var beforeLines = Math.Max(1, beforeBody.Split('\n').Length);
            var afterLines = Math.Max(1, afterBody.Split('\n').Length);
            var lineRatio = (double)Math.Max(change.Added, change.Removed) / Math.Max(beforeLines, afterLines);
            var runeRatio = (double)Math.Max(Math.Max(deletedRunes, insertedRunes), Math.Abs(delta)) / denom;
            ratio = Math.Clamp(Math.Max(lineRatio, runeRatio), 0.0, 1.0);
        }
        else
        {
            ratio = Math.Clamp((double)Math.Max(Math.Max(deletedRunes, insertedRunes), Math.Abs(delta)) / denom, 0.0, 1.0);
        }
        return (beforeChars, afterChars, delta, Math.Round(ratio, 4), ratio > 0.5);
    }

    internal static JsonObject Schema() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = ResourceWritePolicy.ToolName,
            ["description"] = "向当前会话已获写入授权的外部资源容器提出一条修改已有条目或新增条目的差异提议（单条不超过 64 KiB，单轮最多挂 10 张待决差异卡，禁止删除）。本工具绝不直接落盘，仅由 Longe 宿主绘制受信差异卡，须用户在受信界面逐次点击接受后才写入。",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("containerId", "mode", "title", "body"),
                ["properties"] = new JsonObject
                {
                    ["containerId"] = new JsonObject { ["type"] = "string", ["description"] = "已获得写入授权的容器稳定编号（如笔记本 bookId）" },
                    ["mode"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("update", "create"),
                        ["description"] = "update 修改已有条目，create 新增条目；禁止删除"
                    },
                    ["itemId"] = new JsonObject { ["type"] = "string", ["description"] = "mode 为 update 时必填的目标条目稳定编号（如 noteId）；create 时可省略" },
                    ["expectedDigest"] = new JsonObject { ["type"] = "string", ["description"] = "mode 为 update 时必填，读取该条目时得到的最新内容摘要 digest" },
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "改后或新增条目的标题（非空，最多 120 字符）" },
                    ["body"] = new JsonObject { ["type"] = "string", ["description"] = "改后或新增条目的完整正文（UTF-8 不超过 64 KiB）" }
                }
            }
        }
    };

    internal static bool TryParse(ToolCall call, out ProposeResourceWriteArgs? args, out string? error)
    {
        args = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "参数须为 JSON 对象。";
                return false;
            }
            string? containerId = null, mode = null, itemId = null, expectedDigest = null, title = null, body = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "containerId" or "bookId" or "resourceId":
                        if (prop.Value.ValueKind != JsonValueKind.String) { error = $"{prop.Name} 须为字符串。"; return false; }
                        if (containerId != null) { error = "容器编号字段重复。"; return false; }
                        containerId = prop.Value.GetString();
                        break;
                    case "mode" or "action":
                        if (prop.Value.ValueKind != JsonValueKind.String) { error = $"{prop.Name} 须为字符串。"; return false; }
                        if (mode != null) { error = "操作类型字段重复。"; return false; }
                        mode = prop.Value.GetString()?.Trim();
                        break;
                    case "itemId" or "noteId":
                        if (prop.Value.ValueKind is JsonValueKind.Null) { itemId = null; break; }
                        if (prop.Value.ValueKind != JsonValueKind.String) { error = $"{prop.Name} 须为字符串。"; return false; }
                        if (itemId != null) { error = "条目编号字段重复。"; return false; }
                        itemId = prop.Value.GetString();
                        break;
                    case "expectedDigest" or "baseDigest":
                        if (prop.Value.ValueKind is JsonValueKind.Null) { expectedDigest = null; break; }
                        if (prop.Value.ValueKind != JsonValueKind.String) { error = $"{prop.Name} 须为字符串。"; return false; }
                        if (expectedDigest != null) { error = "摘要字段重复。"; return false; }
                        expectedDigest = prop.Value.GetString()?.Trim();
                        break;
                    case "title":
                        if (prop.Value.ValueKind != JsonValueKind.String) { error = "title 须为字符串。"; return false; }
                        title = prop.Value.GetString();
                        break;
                    case "body":
                        if (prop.Value.ValueKind != JsonValueKind.String) { error = "body 须为字符串。"; return false; }
                        body = prop.Value.GetString();
                        break;
                    default:
                        error = $"不支持的参数字段：{prop.Name}。";
                        return false;
                }
            }
            if (!ResourceGrantTools.ValidResourceId(containerId))
            {
                error = "缺少或无效的 containerId。";
                return false;
            }
            if (string.IsNullOrWhiteSpace(mode))
            {
                error = "缺少 mode（仅允许 update 或 create）。";
                return false;
            }
            // Allow "delete" through parser so ResourceWritePolicy.EvaluatePropose emits explicit DELETE_FORBIDDEN.
            if (mode is not ("update" or "create" or "delete"))
            {
                error = "mode 仅允许 update 或 create，禁止删除。";
                return false;
            }
            if (mode == "update")
            {
                if (!ResourceGrantTools.ValidResourceId(itemId)) { error = "修改已有条目必须提供有效的 itemId。"; return false; }
                if (string.IsNullOrWhiteSpace(expectedDigest)) { error = "修改已有条目必须提供读取时的 expectedDigest。"; return false; }
            }
            else if (mode == "create" && !string.IsNullOrEmpty(itemId) && !ResourceGrantTools.ValidResourceId(itemId))
            {
                error = "提供的 itemId 格式无效。";
                return false;
            }
            if (mode != "delete")
            {
                var trimmedTitle = (title ?? "").Trim();
                if (trimmedTitle.Length == 0 || trimmedTitle.Length > ResourceWritePolicy.MaxTitleChars || trimmedTitle.Contains('\0'))
                {
                    error = $"title 须为 1 至 {ResourceWritePolicy.MaxTitleChars} 字符且不含空字符。";
                    return false;
                }
                if (body == null || body.Contains('\0'))
                {
                    error = "缺少有效的 body 正文。";
                    return false;
                }
                title = trimmedTitle;
            }
            else
            {
                title ??= "";
                body ??= "";
            }
            args = new ProposeResourceWriteArgs(containerId!, mode!, itemId, expectedDigest, title!, body!);
            return true;
        }
        catch (JsonException e)
        {
            error = e.Message;
            return false;
        }
    }

    internal static ResourceWriteOp ParseOp(string mode) => mode switch
    {
        "update" => ResourceWriteOp.Update,
        "create" => ResourceWriteOp.Create,
        _ => ResourceWriteOp.Delete
    };

    internal static string StatusName(ResourceWriteCardStatus status) => status switch
    {
        ResourceWriteCardStatus.Pending => "pending",
        ResourceWriteCardStatus.Accepted => "accepted",
        ResourceWriteCardStatus.Applied => "applied",
        ResourceWriteCardStatus.Rejected => "rejected",
        ResourceWriteCardStatus.Voided => "voided",
        ResourceWriteCardStatus.OutcomeUnknown => "outcome_unknown",
        _ => "voided"
    };

    internal static string DescribeProposeDenied(ResourceWriteProposeVerdict verdict) => verdict switch
    {
        ResourceWriteProposeVerdict.DenyDelete => "DENIED:DELETE_FORBIDDEN",
        ResourceWriteProposeVerdict.DenyReadOnly => "DENIED:READ_ONLY_GRANT",
        ResourceWriteProposeVerdict.DenyNoWriteGrant => "DENIED:NO_WRITE_GRANT",
        ResourceWriteProposeVerdict.DenyCrossContainer => "DENIED:CROSS_CONTAINER",
        ResourceWriteProposeVerdict.DenyCrossExecutor => "DENIED:EXECUTOR_MISMATCH",
        ResourceWriteProposeVerdict.DenyBinding => "STALE:BINDING_MISMATCH",
        ResourceWriteProposeVerdict.DenySizeLimit => "LIMIT:PAYLOAD_TOO_LARGE",
        ResourceWriteProposeVerdict.DenyPendingLimit => "LIMIT:PENDING_LIMIT_EXCEEDED",
        ResourceWriteProposeVerdict.DenyStaleDigest => "STALE:DIGEST_MISMATCH",
        _ => "DENIED"
    };

    internal static string DescribeProposeChinese(ResourceWriteProposeVerdict verdict) => verdict switch
    {
        ResourceWriteProposeVerdict.DenyDelete => "已拒绝：外部资源写入接口仅支持修改与新增，禁止删除条目。",
        ResourceWriteProposeVerdict.DenyReadOnly => "已拒绝：当前会话仅持有只读授权，只读授权不能用于写入，请单独申请写入授权。",
        ResourceWriteProposeVerdict.DenyNoWriteGrant => "已拒绝：当前会话没有有效的外部资源写入授权。",
        ResourceWriteProposeVerdict.DenyCrossContainer => "已拒绝：该写入授权不覆盖此容器，禁止跨容器写入。",
        ResourceWriteProposeVerdict.DenyCrossExecutor => "已拒绝：写入授权绑定原执行者，不能转交给其他执行者。",
        ResourceWriteProposeVerdict.DenyBinding => "已拒绝：会话、应用身份、安装代次或接线已变化，请重新申请写入授权。",
        ResourceWriteProposeVerdict.DenySizeLimit => "已拒绝：单条改动不能超过 64 KiB（UTF-8）。",
        ResourceWriteProposeVerdict.DenyPendingLimit => "已拒绝：单轮最多同时挂 10 张待决差异卡，请先等待用户处理现有差异卡。",
        ResourceWriteProposeVerdict.DenyStaleDigest => "已拒绝：条目内容摘要与提供方当前版本不一致，请先重新读取后再提议。",
        _ => "已拒绝：无法提出写入差异。"
    };
}
