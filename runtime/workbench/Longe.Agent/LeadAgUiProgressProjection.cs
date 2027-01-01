using Longe.Agent.Core.AgUi;

namespace Longe.Agent;

// M17 (#406) — Workbench R-71, S-105, T-130 (aligned with #232, #233, #384, CR-33, CR-34, CR-39).
// Projects live LeadCoordinatorService children and real atomic cascade receipts into the
// AG-UI 1.0 subagent progress view keyed strictly by (threadId, runId, subagentRunId).
// Read-only projection: never launches child threads, never alters approvals, and never exposes
// unauthorized subthread prose or raw tool outputs.
internal sealed record LeadProgressItem(string ThreadId, string RunId, string SubagentRunId,
    string Status, string? PointerUri, string Summary, string? ReceiptId);
internal sealed record LeadProgressActivity(string ActivityType, string ThreadId, string RunId, LeadProgressItem[] Items);

internal static class LeadAgUiProgressProjection
{
    // R-71. Read the signed desk's existing Lead journal. A persisted configure entry starts a
    // grant generation. Never infer a child from an agent name or move older work under a new grant.
    internal static LeadProgressActivity? Current(Conversation session, LeadCoordinatorService coordinator,
        LeadCascadeReceipt? stop = null)
    {
        var configure = session.OwnEvents.LastOrDefault(e => e.Item.LeadEvent?.Action == "configure");
        if (configure == null) return null;
        var dispatched = session.OwnEvents.Where(e => e.Seq > configure.Seq && e.Item.LeadEvent?.Action == "dispatch")
            .Select(e => e.Item.LeadEvent!.ChildSessionId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (dispatched.Count == 0) return null;
        var runId = $"lead-{configure.Seq}";
        var tracker = new AgUiSubagentProgressTracker();
        ProjectSnapshot(coordinator, runId, tracker, session.Seq, child => dispatched.Contains(child.ChildSessionId));
        if (stop != null) ProjectCascadeReceipt(coordinator, runId, stop, tracker);
        var items = tracker.GetRunRecords(session.Id, runId)
            .Where(r => r.Authorized && dispatched.Contains(r.Key.SubagentRunId))
            .Select(r => new LeadProgressItem(r.Key.ThreadId, r.Key.RunId, r.Key.SubagentRunId,
                r.Status.ToString(), r.PointerUri, r.Summary, r.ReceiptId)).ToArray();
        return new(AgUiProtocolConstants.SubagentProgressActivityType, session.Id, runId, items);
    }

    internal static AgUiSubagentStatus MapLeadChildState(LeadChildState state, bool evidenceVerified, bool evidenceMissing) => state switch
    {
        LeadChildState.Starting => AgUiSubagentStatus.Starting,
        LeadChildState.Working => AgUiSubagentStatus.Running,
        LeadChildState.NeedsYou => AgUiSubagentStatus.NeedsYou,
        LeadChildState.Done when evidenceVerified => AgUiSubagentStatus.Done,
        LeadChildState.Done => AgUiSubagentStatus.OutcomeUncertain,
        LeadChildState.Idle when evidenceMissing => AgUiSubagentStatus.OutcomeUncertain,
        LeadChildState.Idle => AgUiSubagentStatus.OutcomeUncertain,
        LeadChildState.Error or LeadChildState.Missing => AgUiSubagentStatus.Failed,
        LeadChildState.Stopped => AgUiSubagentStatus.Cancelled,
        LeadChildState.CascadeCancelled => AgUiSubagentStatus.CascadeCancelled,
        _ => AgUiSubagentStatus.OutcomeUncertain
    };

    /// <summary>
    /// Projects all current <see cref="LeadChildRef"/> records of <paramref name="coordinator"/>
    /// into <paramref name="tracker"/> under (threadId = LeadSessionId, runId, subagentRunId = ChildSessionId).
    /// </summary>
    internal static IReadOnlyList<AgUiSubagentEventOutcome> ProjectSnapshot(
        LeadCoordinatorService coordinator,
        string runId,
        AgUiSubagentProgressTracker tracker,
        long eventSeq,
        Func<LeadChildRef, bool>? isCallerAuthorizedForChild = null)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(tracker);

        tracker.RegisterRun(coordinator.LeadSessionId, runId);
        var outcomes = new List<AgUiSubagentEventOutcome>();
        foreach (var child in coordinator.ListChildren())
        {
            var authorized = isCallerAuthorizedForChild?.Invoke(child) ?? true;
            var mappedStatus = MapLeadChildState(child.Status, child.EvidenceVerified, child.EvidenceMissing);
            var receiptId = mappedStatus == AgUiSubagentStatus.Done
                ? $"lead-receipt:{child.ChildSessionId}:{child.TerminalReason ?? "VERIFIED"}"
                : null;
            var receiptSummary = mappedStatus == AgUiSubagentStatus.Done
                ? child.EvidenceObservation ?? child.LastReplySummary
                : null;

            var ev = new AgUiSubagentEvent(
                ThreadId: coordinator.LeadSessionId,
                RunId: runId,
                SubagentRunId: child.ChildSessionId,
                Status: mappedStatus,
                EventSeq: eventSeq,
                AgentName: child.Brief.Destination,
                ParentRunId: runId,
                CallerAuthorizedForSubthread: authorized,
                ServerSupportsSubagents: true,
                PointerUri: child.PointerUri,
                ApprovedSummary: child.LastReplySummary,
                ApprovalId: child.NeedsYouApprovalId,
                ReceiptId: receiptId,
                ReceiptSummary: receiptSummary);
            outcomes.Add(tracker.Apply(ev));
        }

        return outcomes;
    }

    /// <summary>
    /// Projects a real <see cref="LeadCascadeReceipt"/> from <see cref="LeadCoordinatorService.CascadeCancel"/>
    /// into the AG-UI subagent progress tracker so preserved receipts, cascade cancellations, and voided approvals
    /// match the original executor receipt 1-to-1 (CR-34, CR-39).
    /// </summary>
    internal static AgUiSubagentCascadeResult ProjectCascadeReceipt(
        LeadCoordinatorService coordinator,
        string runId,
        LeadCascadeReceipt receipt,
        AgUiSubagentProgressTracker tracker)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(tracker);
        // Do not infer stop outcomes from a stale UI frame. Re-read the coordinator's frozen
        // children: a child might have finished (or requested approval) since the last snapshot.
        var threadId = coordinator.LeadSessionId;
        ProjectSnapshot(coordinator, runId, tracker, long.MaxValue,
            child => tracker.Get(threadId, runId, child.ChildSessionId)?.Authorized ?? false);
        var result = new AgUiSubagentCascadeResult(threadId, runId, receipt.Reason,
            receipt.CompletedWithReceipt, receipt.CascadeCancelled, receipt.RetractedApprovalIds);
        tracker.RecordHostStop(result);
        return result;
    }
}
