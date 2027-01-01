using Longe.Agent.Core.AgUi;

namespace Longe.Agent;

// M17 (#406) — Workbench R-71, S-105, T-130 (aligned with #232, #233, #384, CR-33, CR-34, CR-39).
// Projects live LeadCoordinatorService children and real atomic cascade receipts into the
// AG-UI 1.0 subagent progress view keyed strictly by (threadId, runId, subagentRunId).
// Read-only projection: never launches child threads, never alters approvals, and never exposes
// unauthorized subthread prose or raw tool outputs.
internal static class LeadAgUiProgressProjection
{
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
        return tracker.CascadeParentStop(coordinator.LeadSessionId, runId, receipt.Reason);
    }
}
