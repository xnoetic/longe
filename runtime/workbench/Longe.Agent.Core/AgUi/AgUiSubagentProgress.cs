using System.Text;
using System.Text.Json;

namespace Longe.Agent.Core.AgUi;

// M17 (#406) — Worker R-19, Workbench R-71, S-105, T-130 (aligned with #232, #233, #384, CR-33, CR-34, CR-39).
// Pure deterministic AG-UI 1.0 subagent progress projector:
// - Attributes strictly by (threadId, runId, subagentRunId) + parentRunId — NEVER guesses by agentName, arrival order, or tool output
// - Enforces monotonic per-thread run ordering so late/failed/cancelled events from older runs never overwrite newer runs
// - Preserves already-done child receipts on parent cascade stop while cancelling in-flight children and voiding pending approvals
// - Strips unauthorized subthread prose, raw tool outputs, and internal details; clamps approved summaries to <= 600 Unicode scalars
// - Strictly read-only display projection: external events cause 0 thread launches and 0 local approval mutations.

public enum AgUiSubagentStatus
{
    Starting = 0,
    Running = 1,
    NeedsYou = 2,
    Done = 3,
    OutcomeUncertain = 4,
    Failed = 5,
    Cancelled = 6,
    CascadeCancelled = 7
}

public readonly record struct AgUiSubagentKey(
    string ThreadId,
    string RunId,
    string SubagentRunId);

public sealed record AgUiSubagentEvent(
    string ThreadId,
    string RunId,
    string? SubagentRunId,
    AgUiSubagentStatus Status,
    long EventSeq,
    string? AgentName = null,
    string? ParentRunId = null,
    string? ParentSubagentRunId = null,
    bool CallerAuthorizedForSubthread = true,
    bool ServerSupportsSubagents = true,
    string? PointerUri = null,
    string? ApprovedSummary = null,
    string? SubthreadRawProse = null,
    string? RawToolOutput = null,
    string? InternalDetails = null,
    string? ApprovalId = null,
    string? ReceiptId = null,
    string? ReceiptSummary = null);

public sealed record AgUiSubagentRecord(
    AgUiSubagentKey Key,
    long RunOrder,
    string? ParentRunId,
    string? ParentSubagentRunId,
    string AgentName,
    AgUiSubagentStatus Status,
    bool Authorized,
    string? PointerUri,
    string Summary,
    string? ActiveApprovalId,
    string? ReceiptId,
    string? ReceiptSummary,
    long LastEventSeq);

public sealed record AgUiPlainProgressEntry(
    string ThreadId,
    string RunId,
    long EventSeq,
    string Text,
    bool Authorized);

public sealed record AgUiSubagentEventOutcome(
    bool Accepted,
    string Code,
    bool DuplicateReplay = false,
    bool StaleOrBlocked = false,
    bool FallbackPlainText = false,
    int LocalSideEffectsCount = 0);

public sealed record AgUiSubagentCascadeResult(
    string ThreadId,
    string RunId,
    string Reason,
    IReadOnlyList<string> PreservedDoneSubagentRunIds,
    IReadOnlyList<string> CascadeCancelledSubagentRunIds,
    IReadOnlyList<string> VoidedApprovalIds);

public sealed record AgUiThreadProgressView(
    string ThreadId,
    string? LatestRunId,
    long LatestRunOrder,
    IReadOnlyList<AgUiSubagentRecord> Subagents,
    IReadOnlyList<AgUiPlainProgressEntry> UnattributedPlainProgress,
    IReadOnlyList<string> ActiveApprovalIds,
    IReadOnlyList<string> VoidedApprovalIds);

public sealed class AgUiSubagentProgressTracker
{
    public const int MaxSummaryScalars = 600;
    private const string SessionPointerPrefix = "longe://session/";

    private readonly object sync = new();
    private readonly Dictionary<(string ThreadId, string RunId), long> runOrders = new();
    private readonly Dictionary<string, (string RunId, long Order)> latestRunByThread = new(StringComparer.Ordinal);
    private readonly HashSet<(string ThreadId, string RunId)> stoppedRuns = [];
    private readonly Dictionary<AgUiSubagentKey, AgUiSubagentRecord> records = new();
    private readonly Dictionary<string, List<AgUiPlainProgressEntry>> plainByThread = new(StringComparer.Ordinal);
    // Approval IDs are local to each run. Two unrelated conversations may use the same ID.
    private readonly HashSet<(string ThreadId, string RunId, string ApprovalId)> voidedApprovals = [];
    private readonly HashSet<string> seenEventFingerprints = new(StringComparer.Ordinal);

    public static bool IsInFlight(AgUiSubagentStatus status) =>
        status is AgUiSubagentStatus.Starting or AgUiSubagentStatus.Running or AgUiSubagentStatus.NeedsYou;

    public static bool IsTerminal(AgUiSubagentStatus status) =>
        status is AgUiSubagentStatus.Done or AgUiSubagentStatus.Failed or AgUiSubagentStatus.Cancelled or AgUiSubagentStatus.CascadeCancelled;

    public static bool IsValidSessionPointer(string? pointerUri)
    {
        if (string.IsNullOrWhiteSpace(pointerUri))
            return false;
        var trimmed = pointerUri.Trim();
        if (!trimmed.StartsWith(SessionPointerPrefix, StringComparison.Ordinal))
            return false;
        var id = trimmed[SessionPointerPrefix.Length..];
        if (id.Length == 0 || id.Length > 128)
            return false;
        foreach (var ch in id)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Clamps text to at most <paramref name="maxScalars"/> Unicode scalar values using <see cref="Rune"/>,
    /// guaranteeing UTF-16 surrogate pairs (emoji, CJK Extension B) are NEVER split.
    /// </summary>
    public static string ClampSummaryScalars(string? text, int maxScalars = MaxSummaryScalars)
    {
        if (string.IsNullOrEmpty(text) || maxScalars <= 0)
            return string.Empty;

        var total = 0;
        foreach (var _ in text.EnumerateRunes())
        {
            total++;
            if (total > maxScalars)
                break;
        }
        if (total <= maxScalars)
            return text;

        var keep = Math.Max(0, maxScalars - 1);
        var sb = new StringBuilder(Math.Min(text.Length, maxScalars * 2));
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= keep)
                break;
            sb.Append(rune.ToString());
            count++;
        }
        sb.Append('…');
        return sb.ToString();
    }

    public static int CountUnicodeScalars(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var n = 0;
        foreach (var _ in text.EnumerateRunes())
            n++;
        return n;
    }

    /// <summary>
    /// Explicitly registers a run on <paramref name="threadId"/> in monotonic arrival order.
    /// Idempotent if already registered for the same (threadId, runId).
    /// </summary>
    public long RegisterRun(string threadId, string runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        lock (sync)
        {
            return RegisterRunLocked(threadId.Trim(), runId.Trim());
        }
    }

    public AgUiSubagentEventOutcome Apply(AgUiSubagentEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        if (string.IsNullOrWhiteSpace(ev.ThreadId) || string.IsNullOrWhiteSpace(ev.RunId))
            return new(false, "INVALID_THREAD_OR_RUN", StaleOrBlocked: true);

        var threadId = ev.ThreadId.Trim();
        var runId = ev.RunId.Trim();
        var subId = string.IsNullOrWhiteSpace(ev.SubagentRunId) ? null : ev.SubagentRunId.Trim();
        var approvalId = !ev.CallerAuthorizedForSubthread || string.IsNullOrWhiteSpace(ev.ApprovalId) ? null : ev.ApprovalId.Trim();
        var receiptId = !ev.CallerAuthorizedForSubthread || string.IsNullOrWhiteSpace(ev.ReceiptId) ? null : ev.ReceiptId.Trim();

        // Notice: SubthreadRawProse, RawToolOutput, and InternalDetails are intentionally NEVER stored or read!
        var sanitizedSummary = ev.CallerAuthorizedForSubthread
            ? ClampSummaryScalars(ev.ApprovedSummary, MaxSummaryScalars)
            : string.Empty;
        var sanitizedReceiptSummary = ev.CallerAuthorizedForSubthread
            ? ClampSummaryScalars(ev.ReceiptSummary, MaxSummaryScalars)
            : string.Empty;
        var sanitizedPointer = ev.CallerAuthorizedForSubthread && IsValidSessionPointer(ev.PointerUri)
            ? ev.PointerUri!.Trim()
            : null;

        var dedupKey = $"{threadId}\u001f{runId}\u001f{subId ?? ""}\u001f{ev.EventSeq}\u001f{(int)ev.Status}\u001f{approvalId ?? ""}\u001f{receiptId ?? ""}\u001f{(ev.ServerSupportsSubagents ? "1" : "0")}";

        lock (sync)
        {
            if (!seenEventFingerprints.Add(dedupKey))
                return new(true, "DUPLICATE_REPLAY_IGNORED", DuplicateReplay: true);

            var runOrder = RegisterRunLocked(threadId, runId);

            // Voided approvals from a parent cascade stop can NEVER be resurrected by late events (CR-34, CR-39).
            if (approvalId is not null && voidedApprovals.Contains((threadId, runId, approvalId)))
                return new(false, "VOIDED_APPROVAL_BLOCKED", StaleOrBlocked: true);

            // Older run guard: once a newer run exists on the same thread, late events from an older run
            // cannot overwrite newer run records or mutate superseded older-run state.
            if (latestRunByThread.TryGetValue(threadId, out var latest) && runOrder < latest.Order)
                return new(false, "STALE_OLDER_RUN_IGNORED", StaleOrBlocked: true);

            // Parent cascade stop guard: stopped runs reject new in-flight children or late overwrites.
            if (stoppedRuns.Contains((threadId, runId)) ||
                (!string.IsNullOrWhiteSpace(ev.ParentRunId) && stoppedRuns.Contains((threadId, ev.ParentRunId.Trim()))))
            {
                return new(false, "PARENT_STOPPED_IGNORED", StaleOrBlocked: true);
            }

            // R-19 / R-71: If server does not support subagents OR subagentRunId is absent,
            // keep ordinary unattributed plain progress — NEVER guess attribution by agentName, order, or tool output!
            if (!ev.ServerSupportsSubagents || subId is null)
            {
                var list = plainByThread.TryGetValue(threadId, out var existingList)
                    ? existingList
                    : (plainByThread[threadId] = []);
                list.Add(new AgUiPlainProgressEntry(
                    ThreadId: threadId,
                    RunId: runId,
                    EventSeq: ev.EventSeq,
                    Text: sanitizedSummary,
                    Authorized: ev.CallerAuthorizedForSubthread));
                return new(true, "FALLBACK_PLAIN_PROGRESS", FallbackPlainText: true);
            }

            var key = new AgUiSubagentKey(threadId, runId, subId);
            if (records.TryGetValue(key, out var existing))
            {
                // Terminal states (Done, CascadeCancelled, Cancelled, Failed) are immutable against late events.
                if (IsTerminal(existing.Status))
                    return new(false, "TERMINAL_STATE_IMMUTABLE", StaleOrBlocked: true);

                // Strictly reject out-of-order older sequence numbers for the same subagent run.
                if (ev.EventSeq <= existing.LastEventSeq)
                    return new(false, "STALE_EVENT_SEQ_IGNORED", StaleOrBlocked: true);

                var nextApproval = ev.Status == AgUiSubagentStatus.NeedsYou ? approvalId : null;
                var nextReceiptId = ev.Status == AgUiSubagentStatus.Done ? (receiptId ?? existing.ReceiptId) : existing.ReceiptId;
                var nextReceiptSummary = ev.Status == AgUiSubagentStatus.Done
                    ? (!string.IsNullOrEmpty(sanitizedReceiptSummary) ? sanitizedReceiptSummary : existing.ReceiptSummary)
                    : existing.ReceiptSummary;

                records[key] = existing with
                {
                    Status = ev.Status,
                    Authorized = existing.Authorized && ev.CallerAuthorizedForSubthread,
                    PointerUri = ev.CallerAuthorizedForSubthread ? (sanitizedPointer ?? existing.PointerUri) : null,
                    Summary = ev.CallerAuthorizedForSubthread
                        ? (!string.IsNullOrEmpty(sanitizedSummary) ? sanitizedSummary : existing.Summary)
                        : string.Empty,
                    ActiveApprovalId = nextApproval,
                    ReceiptId = nextReceiptId,
                    ReceiptSummary = ev.CallerAuthorizedForSubthread ? nextReceiptSummary : string.Empty,
                    LastEventSeq = ev.EventSeq
                };
                return new(true, "UPDATED");
            }

            records[key] = new AgUiSubagentRecord(
                Key: key,
                RunOrder: runOrder,
                ParentRunId: string.IsNullOrWhiteSpace(ev.ParentRunId) ? null : ev.ParentRunId.Trim(),
                ParentSubagentRunId: string.IsNullOrWhiteSpace(ev.ParentSubagentRunId) ? null : ev.ParentSubagentRunId.Trim(),
                AgentName: string.IsNullOrWhiteSpace(ev.AgentName) ? "subagent" : ev.AgentName.Trim(),
                Status: ev.Status,
                Authorized: ev.CallerAuthorizedForSubthread,
                PointerUri: sanitizedPointer,
                Summary: sanitizedSummary,
                ActiveApprovalId: ev.Status == AgUiSubagentStatus.NeedsYou ? approvalId : null,
                ReceiptId: ev.Status == AgUiSubagentStatus.Done ? receiptId : null,
                ReceiptSummary: ev.Status == AgUiSubagentStatus.Done ? sanitizedReceiptSummary : null,
                LastEventSeq: ev.EventSeq);
            return new(true, "CREATED");
        }
    }

    /// <summary>
    /// CR-34 / CR-39: Parent stop cascades all in-flight children (and nested descendants) to CascadeCancelled,
    /// voids their pending approvals permanently, and preserves already-Done children and their receipts verbatim.
    /// </summary>
    public AgUiSubagentCascadeResult CascadeParentStop(string threadId, string runId, string reason = "USER_STOP")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var tid = threadId.Trim();
        var rid = runId.Trim();

        var preservedDone = new List<string>();
        var cascadeCancelled = new List<string>();
        var newlyVoided = new List<string>();

        lock (sync)
        {
            stoppedRuns.Add((tid, rid));
            foreach (var kv in records.ToArray())
            {
                var rec = kv.Value;
                if (!string.Equals(rec.Key.ThreadId, tid, StringComparison.Ordinal))
                    continue;
                var belongsToRun = string.Equals(rec.Key.RunId, rid, StringComparison.Ordinal) ||
                                   string.Equals(rec.ParentRunId, rid, StringComparison.Ordinal);
                if (!belongsToRun)
                    continue;

                if (rec.Status == AgUiSubagentStatus.Done)
                {
                    preservedDone.Add(rec.Key.SubagentRunId);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(rec.ActiveApprovalId))
                {
                    voidedApprovals.Add((rec.Key.ThreadId, rec.Key.RunId, rec.ActiveApprovalId));
                    newlyVoided.Add(rec.ActiveApprovalId);
                }

                if (IsInFlight(rec.Status))
                {
                    cascadeCancelled.Add(rec.Key.SubagentRunId);
                    records[kv.Key] = rec with
                    {
                        Status = AgUiSubagentStatus.CascadeCancelled,
                        ActiveApprovalId = null
                    };
                }
            }
        }

        preservedDone.Sort(StringComparer.Ordinal);
        cascadeCancelled.Sort(StringComparer.Ordinal);
        newlyVoided.Sort(StringComparer.Ordinal);
        return new AgUiSubagentCascadeResult(tid, rid, reason, preservedDone, cascadeCancelled, newlyVoided);
    }

    // CR-34. A host receipt may arrive after an earlier display snapshot. Record the actual
    // retractions, including approvals first created between that snapshot and the stop.
    public void RecordHostStop(AgUiSubagentCascadeResult receipt)
    {
        lock (sync)
        {
            stoppedRuns.Add((receipt.ThreadId, receipt.RunId));
            foreach (var id in receipt.VoidedApprovalIds)
                voidedApprovals.Add((receipt.ThreadId, receipt.RunId, id));
            foreach (var childId in receipt.CascadeCancelledSubagentRunIds)
            {
                var key = new AgUiSubagentKey(receipt.ThreadId, receipt.RunId, childId);
                if (records.TryGetValue(key, out var rec) && IsInFlight(rec.Status))
                    records[key] = rec with { Status = AgUiSubagentStatus.CascadeCancelled, ActiveApprovalId = null };
            }
        }
    }

    public AgUiSubagentRecord? Get(string threadId, string runId, string subagentRunId)
    {
        lock (sync)
            return records.GetValueOrDefault(new AgUiSubagentKey(threadId.Trim(), runId.Trim(), subagentRunId.Trim()));
    }

    public IReadOnlyList<AgUiSubagentRecord> GetRunRecords(string threadId, string runId)
    {
        var tid = threadId.Trim();
        var rid = runId.Trim();
        lock (sync)
        {
            return records.Values
                .Where(r => string.Equals(r.Key.ThreadId, tid, StringComparison.Ordinal) &&
                            string.Equals(r.Key.RunId, rid, StringComparison.Ordinal))
                .OrderBy(r => r.Key.SubagentRunId, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public int CountAttributedTasks(string threadId)
    {
        var tid = threadId.Trim();
        lock (sync)
            return records.Values.Count(r => string.Equals(r.Key.ThreadId, tid, StringComparison.Ordinal));
    }

    public AgUiThreadProgressView GetThreadView(string threadId)
    {
        var tid = threadId.Trim();
        lock (sync)
        {
            latestRunByThread.TryGetValue(tid, out var latest);
            var subs = records.Values
                .Where(r => string.Equals(r.Key.ThreadId, tid, StringComparison.Ordinal))
                .OrderBy(r => r.RunOrder)
                .ThenBy(r => r.Key.SubagentRunId, StringComparer.Ordinal)
                .ToArray();
            var plains = plainByThread.TryGetValue(tid, out var list) ? list.ToArray() : [];
            var activeApprovals = subs
                .Where(r => !string.IsNullOrWhiteSpace(r.ActiveApprovalId))
                .Select(r => r.ActiveApprovalId!)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            return new AgUiThreadProgressView(
                ThreadId: tid,
                LatestRunId: latest.RunId,
                LatestRunOrder: latest.Order,
                Subagents: subs,
                UnattributedPlainProgress: plains,
                ActiveApprovalIds: activeApprovals,
                VoidedApprovalIds: voidedApprovals.Where(a => a.ThreadId == tid)
                    .Select(a => a.ApprovalId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        }
    }

    /// <summary>
    /// Serializes a sanitized `longe.subagent.progress.v1` snapshot payload suitable for AG-UI 1.0 `ACTIVITY_SNAPSHOT`.
    /// Never includes raw subthread prose, raw tool output, or unauthorized pointers.
    /// </summary>
    public string BuildActivitySnapshotJson(string threadId, string runId)
    {
        var runItems = GetRunRecords(threadId, runId);
        var payload = new
        {
            version = "1.0",
            threadId = threadId.Trim(),
            runId = runId.Trim(),
            items = runItems.Select(r => new
            {
                threadId = r.Key.ThreadId,
                runId = r.Key.RunId,
                subagentRunId = r.Key.SubagentRunId,
                parentRunId = r.ParentRunId,
                parentSubagentRunId = r.ParentSubagentRunId,
                agentName = r.Authorized ? r.AgentName : null,
                status = r.Status.ToString(),
                authorized = r.Authorized,
                pointerUri = r.Authorized ? r.PointerUri : null,
                summary = r.Authorized ? r.Summary : string.Empty,
                activeApprovalId = r.Authorized ? r.ActiveApprovalId : null,
                receiptId = r.Authorized ? r.ReceiptId : null,
                receiptSummary = r.Authorized ? r.ReceiptSummary : null
            }).ToArray()
        };
        return JsonSerializer.Serialize(payload, Ports.CoreDigest.Json);
    }

    private long RegisterRunLocked(string threadId, string runId)
    {
        if (runOrders.TryGetValue((threadId, runId), out var existingOrder))
            return existingOrder;

        var nextOrder = latestRunByThread.TryGetValue(threadId, out var latest) ? latest.Order + 1 : 1;
        runOrders[(threadId, runId)] = nextOrder;
        latestRunByThread[threadId] = (runId, nextOrder);
        return nextOrder;
    }
}
