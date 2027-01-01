using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.AgUi;

namespace Longe.Agent.Tests;

// M17 (#406) — Real LeadCoordinatorService multi-agent execution projected onto AG-UI 1.0 subagent progress.
// Verifies 1-to-1 alignment between real Lead child receipts/cascade stops (CR-33, CR-34, CR-39, #232)
// and the AG-UI (threadId, runId, subagentRunId) progress projection + unauthorized viewer sanitization.
public sealed class LeadAgUiProgressTests
{
    private static LeadBrief MakeReadBrief(string dest, string goal) => new(
        Goal: goal,
        AcceptanceCriteria: ["输出核对结论并附真实命令观测"],
        ForbiddenPaths: [],
        BudgetCapRequests: 5,
        BudgetCapTokens: 5000,
        SeamInvariants: ["只读核对，不越权写盘"],
        Destination: dest,
        RequestedAccessMode: AccessMode.Plan,
        IsWrite: false);

    [Fact]
    public void R71_StopRespectsCompletedChildrenAndNewApprovalsSinceLastSnapshot()
    {
        var lead = new LeadCoordinatorService(Wire.Id(), "lead-audit", TimeProvider.System);
        lead.ConfigurePreGrant(new(AccessMode.Plan, ["a"], 20, 20000, true, DateTimeOffset.UtcNow), true);
        var done = Wire.Id();
        var waiting = Wire.Id();
        Assert.True(lead.Dispatch(done, MakeReadBrief("a", "复核")).Accepted);
        Assert.True(lead.Dispatch(waiting, MakeReadBrief("a", "确认")).Accepted);
        var tracker = new AgUiSubagentProgressTracker();
        LeadAgUiProgressProjection.ProjectSnapshot(lead, "run", tracker, 1);
        Assert.True(lead.VerifyCompletionReport(done, "check", "已核对", 0, "成功").Verified);
        lead.UpdateStatus(waiting, LeadChildState.NeedsYou, "待确认", needsYouApprovalId: "approval-1");
        var receipt = lead.CascadeCancel(LeadCascadeTrigger.LeadStop, "USER_STOP");
        var projection = LeadAgUiProgressProjection.ProjectCascadeReceipt(lead, "run", receipt, tracker);
        Assert.Equal([done], projection.PreservedDoneSubagentRunIds);
        Assert.Equal([waiting], projection.CascadeCancelledSubagentRunIds);
        Assert.Equal(["approval-1"], projection.VoidedApprovalIds);
        Assert.Equal(AgUiSubagentStatus.Done, tracker.Get(lead.LeadSessionId, "run", done)!.Status);
        Assert.Equal(AgUiSubagentStatus.CascadeCancelled, tracker.Get(lead.LeadSessionId, "run", waiting)!.Status);
        Assert.Equal(["approval-1"], tracker.GetThreadView(lead.LeadSessionId).VoidedApprovalIds);
    }

    [Fact]
    public void RealLeadCoordinator_ProjectsMultiAgentStatuses_Receipts_AndAtomicCascadeStopIntoAgUiView()
    {
        var leadId = Wire.Id();
        var legalId = Wire.Id();
        var finId = Wire.Id();
        var delivId = Wire.Id();

        var lead = new LeadCoordinatorService(leadId, "work_m17_406", TimeProvider.System);
        lead.ConfigurePreGrant(new LeadPreGrant(
            MaxChildAccessMode: AccessMode.Plan,
            AllowedDestinations: ["legal-agent", "finance-agent", "delivery-agent"],
            MaxBudgetRequests: 20,
            MaxBudgetTokens: 20000,
            ConfirmedByOwner: true,
            GrantedAt: DateTimeOffset.UtcNow), fromTrustedSurface: true);

        // Dispatch 3 real child sessions under the Lead
        Assert.True(lead.Dispatch(legalId, MakeReadBrief("legal-agent", "核对合同条款二")).Accepted);
        Assert.True(lead.Dispatch(finId, MakeReadBrief("finance-agent", "核对税率与付款节点")).Accepted);
        Assert.True(lead.Dispatch(delivId, MakeReadBrief("delivery-agent", "核对交付清单")).Accepted);

        // Child 1 completes with real command verification evidence -> Done + receipt
        var verify = lead.VerifyCompletionReport(
            legalId,
            commandExecuted: "contract-check --clause 2",
            observation: "条款二已核对，无违约风险",
            exitCode: 0,
            lastReply: "法务复核通过：条款二无违约风险。");
        Assert.True(verify.Verified);

        // Child 2 enters NeedsYou with real pending approval; Child 3 is actively Working
        lead.UpdateStatus(finId, LeadChildState.NeedsYou, "需要负责人确认增值税口径", needsYouApprovalId: "appr_fin_2");
        lead.UpdateStatus(delivId, LeadChildState.Working, "正在逐项核对交付验收单");

        var tracker = new AgUiSubagentProgressTracker();
        LeadAgUiProgressProjection.ProjectSnapshot(lead, "run-lead-1", tracker, eventSeq: 1);

        // Verify exact attribution, pointers, statuses, and receipts BEFORE stop
        var legalRec = tracker.Get(leadId, "run-lead-1", legalId)!;
        Assert.Equal(AgUiSubagentStatus.Done, legalRec.Status);
        Assert.Equal($"longe://session/{legalId}", legalRec.PointerUri);
        Assert.NotNull(legalRec.ReceiptId);
        Assert.Contains("无违约风险", legalRec.ReceiptSummary);

        var finRec = tracker.Get(leadId, "run-lead-1", finId)!;
        Assert.Equal(AgUiSubagentStatus.NeedsYou, finRec.Status);
        Assert.Equal("appr_fin_2", finRec.ActiveApprovalId);

        var delivRec = tracker.Get(leadId, "run-lead-1", delivId)!;
        Assert.Equal(AgUiSubagentStatus.Running, delivRec.Status);

        // Real atomic CascadeCancel on LeadCoordinatorService -> projected 1-to-1 into AG-UI tracker!
        var realReceipt = lead.CascadeCancel(LeadCascadeTrigger.LeadStop, "OWNER_STOP");
        var agUiCascade = LeadAgUiProgressProjection.ProjectCascadeReceipt(lead, "run-lead-1", realReceipt, tracker);

        Assert.Equal(realReceipt.CompletedWithReceipt, agUiCascade.PreservedDoneSubagentRunIds);
        Assert.Equal(realReceipt.CascadeCancelled, agUiCascade.CascadeCancelledSubagentRunIds);
        Assert.Equal(realReceipt.RetractedApprovalIds, agUiCascade.VoidedApprovalIds);

        // Done child STILL keeps its receipt; cancelled children have NO active approval; late resurrection blocked!
        Assert.Equal(AgUiSubagentStatus.Done, tracker.Get(leadId, "run-lead-1", legalId)!.Status);
        Assert.Equal(AgUiSubagentStatus.CascadeCancelled, tracker.Get(leadId, "run-lead-1", finId)!.Status);
        Assert.Null(tracker.Get(leadId, "run-lead-1", finId)!.ActiveApprovalId);
        Assert.Equal(AgUiSubagentStatus.CascadeCancelled, tracker.Get(leadId, "run-lead-1", delivId)!.Status);

        var lateResurrect = tracker.Apply(new AgUiSubagentEvent(
            leadId, "run-lead-1", finId, AgUiSubagentStatus.NeedsYou, 2,
            ApprovalId: "appr_fin_2", ApprovedSummary: "迟到待审"));
        Assert.False(lateResurrect.Accepted);
        Assert.Equal("VOIDED_APPROVAL_BLOCKED", lateResurrect.Code);

        // Unauthorized viewer projection strips private child summaries and pointers completely!
        var unauthTracker = new AgUiSubagentProgressTracker();
        LeadAgUiProgressProjection.ProjectSnapshot(lead, "run-unauth", unauthTracker, eventSeq: 1,
            isCallerAuthorizedForChild: c => c.ChildSessionId == legalId);
        var snapJson = unauthTracker.BuildActivitySnapshotJson(leadId, "run-unauth");
        using var doc = JsonDocument.Parse(snapJson);
        Assert.Equal(3, doc.RootElement.GetProperty("items").GetArrayLength());
        Assert.Contains($"longe://session/{legalId}", snapJson);
        Assert.DoesNotContain($"longe://session/{finId}", snapJson);
        Assert.DoesNotContain("增值税口径", snapJson);
    }
}
