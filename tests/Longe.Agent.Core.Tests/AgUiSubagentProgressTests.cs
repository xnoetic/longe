using System.Text;
using System.Text.Json;
using Longe.Agent.Core.AgUi;

namespace Longe.Agent.Core.Tests;

// M17 (#406) — Worker R-19, Workbench R-71, S-105, T-130 (aligned with #232, #233, #384, CR-33/34/39).
// Exhaustive concurrency & ordering matrix verifying:
// 1. Same agent name across 2 threads, 2 subcalls in 1 run, local ID reuse across 2 runs, nested calls, replay idempotency
// 2. Parent stop cascade keeps done children + receipts, voids pending approvals (no resurrection), blocks older-run late events
// 3. Unauthorized subthread prose/raw tool outputs/internal details stripped; >600 scalar summary (with surrogate pairs) safely clamped
// 4. Missing subagentRunId or unsupported server falls back cleanly to plain progress with zero guessing and zero local side effects.
public sealed class AgUiSubagentProgressTests
{
    [Fact]
    public void AttributionMatrix_SameAgentTwoThreads_TwoSubcallsInOneRun_ReusedIdAcrossRuns_Nested_AndReplayIdempotent()
    {
        var tracker = new AgUiSubagentProgressTracker();

        // Same agent name ("合同评审员") simultaneously active in two separate threads
        var t1a = tracker.Apply(new AgUiSubagentEvent("thread-A", "run-1", "sub-1", AgUiSubagentStatus.Running, 1,
            AgentName: "合同评审员", PointerUri: "longe://session/child-a1", ApprovedSummary: "审阅合同 A 第 1 条"));
        var t2a = tracker.Apply(new AgUiSubagentEvent("thread-B", "run-1", "sub-1", AgUiSubagentStatus.Done, 1,
            AgentName: "合同评审员", PointerUri: "longe://session/child-b1", ApprovedSummary: "审阅合同 B 已完成",
            ReceiptId: "rcpt-b1", ReceiptSummary: "合同 B 结论一致"));
        Assert.True(t1a.Accepted);
        Assert.True(t2a.Accepted);

        // Two distinct subcalls of the same agent inside the SAME (thread-A, run-1) + nested child
        var t1b = tracker.Apply(new AgUiSubagentEvent("thread-A", "run-1", "sub-2", AgUiSubagentStatus.NeedsYou, 2,
            AgentName: "合同评审员", ParentRunId: "run-1", ParentSubagentRunId: "sub-1",
            PointerUri: "longe://session/child-a2", ApprovedSummary: "等待确认付款周期", ApprovalId: "appr-a2"));
        Assert.True(t1b.Accepted);

        // Reusing local subagentRunId "sub-1" in a NEW run ("run-2") on thread-A MUST NOT cross-wire with run-1!
        var r2 = tracker.Apply(new AgUiSubagentEvent("thread-A", "run-2", "sub-1", AgUiSubagentStatus.Running, 1,
            AgentName: "合同评审员", PointerUri: "longe://session/child-a-r2", ApprovedSummary: "第二轮复核进行中"));
        Assert.True(r2.Accepted);

        Assert.Equal(AgUiSubagentStatus.Running, tracker.Get("thread-A", "run-1", "sub-1")!.Status);
        Assert.Equal(AgUiSubagentStatus.NeedsYou, tracker.Get("thread-A", "run-1", "sub-2")!.Status);
        Assert.Equal("sub-1", tracker.Get("thread-A", "run-1", "sub-2")!.ParentSubagentRunId);
        Assert.Equal(AgUiSubagentStatus.Running, tracker.Get("thread-A", "run-2", "sub-1")!.Status);
        Assert.Equal("longe://session/child-a-r2", tracker.Get("thread-A", "run-2", "sub-1")!.PointerUri);
        Assert.Equal(AgUiSubagentStatus.Done, tracker.Get("thread-B", "run-1", "sub-1")!.Status);
        Assert.Equal("rcpt-b1", tracker.Get("thread-B", "run-1", "sub-1")!.ReceiptId);

        // Replay of the exact same events MUST NOT double-count tasks!
        Assert.Equal(3, tracker.CountAttributedTasks("thread-A"));
        Assert.Equal(1, tracker.CountAttributedTasks("thread-B"));
        var replay = tracker.Apply(new AgUiSubagentEvent("thread-A", "run-2", "sub-1", AgUiSubagentStatus.Running, 1,
            AgentName: "合同评审员", PointerUri: "longe://session/child-a-r2", ApprovedSummary: "第二轮复核进行中"));
        Assert.True(replay.DuplicateReplay);
        Assert.Equal(0, replay.LocalSideEffectsCount);
        Assert.Equal(3, tracker.CountAttributedTasks("thread-A"));
    }

    [Fact]
    public void ParentStopCascade_PreservesDoneReceipt_VoidsApprovalsForever_AndBlocksLateEventsFromOldRun()
    {
        var tracker = new AgUiSubagentProgressTracker();

        // Run 1: sub-done completes with receipt; sub-wait awaits approval; sub-busy is still running
        tracker.Apply(new AgUiSubagentEvent("thread-1", "run-1", "sub-done", AgUiSubagentStatus.Done, 1,
            AgentName: "法务", PointerUri: "longe://session/c-done", ApprovedSummary: "法务核查完毕",
            ReceiptId: "rcpt-done-1", ReceiptSummary: "条款二无风险"));
        tracker.Apply(new AgUiSubagentEvent("thread-1", "run-1", "sub-wait", AgUiSubagentStatus.NeedsYou, 2,
            AgentName: "财务", PointerUri: "longe://session/c-wait", ApprovedSummary: "请确认税率口径",
            ApprovalId: "appr-tax-99"));
        tracker.Apply(new AgUiSubagentEvent("thread-1", "run-1", "sub-busy", AgUiSubagentStatus.Running, 3,
            AgentName: "交付", PointerUri: "longe://session/c-busy", ApprovedSummary: "核对交付清单中"));

        // Parent stop cascades!
        var cascade = tracker.CascadeParentStop("thread-1", "run-1", "USER_STOP");
        Assert.Equal(["sub-done"], cascade.PreservedDoneSubagentRunIds);
        Assert.Equal(["sub-busy", "sub-wait"], cascade.CascadeCancelledSubagentRunIds);
        Assert.Equal(["appr-tax-99"], cascade.VoidedApprovalIds);

        // Done child keeps its receipt intact; cancelled children clear active approvals!
        var doneRec = tracker.Get("thread-1", "run-1", "sub-done")!;
        Assert.Equal(AgUiSubagentStatus.Done, doneRec.Status);
        Assert.Equal("rcpt-done-1", doneRec.ReceiptId);
        Assert.Equal("条款二无风险", doneRec.ReceiptSummary);
        Assert.Equal(AgUiSubagentStatus.CascadeCancelled, tracker.Get("thread-1", "run-1", "sub-wait")!.Status);
        Assert.Null(tracker.Get("thread-1", "run-1", "sub-wait")!.ActiveApprovalId);
        Assert.Equal(AgUiSubagentStatus.CascadeCancelled, tracker.Get("thread-1", "run-1", "sub-busy")!.Status);

        // Late event trying to resurrect voided approval MUST BE BLOCKED!
        var resurrect = tracker.Apply(new AgUiSubagentEvent("thread-1", "run-1", "sub-wait", AgUiSubagentStatus.NeedsYou, 4,
            AgentName: "财务", ApprovalId: "appr-tax-99", ApprovedSummary: "迟到的审批请求"));
        Assert.False(resurrect.Accepted);
        Assert.True(resurrect.StaleOrBlocked);
        Assert.Equal("VOIDED_APPROVAL_BLOCKED", resurrect.Code);

        // Start a brand new run-2 on thread-1 with reused local ID "sub-busy"
        var newRun = tracker.Apply(new AgUiSubagentEvent("thread-1", "run-2", "sub-busy", AgUiSubagentStatus.Running, 1,
            AgentName: "交付", PointerUri: "longe://session/c-busy-v2", ApprovedSummary: "新运行正常核对中"));
        Assert.True(newRun.Accepted);

        // Late failed/cancelled events from old run-1 MUST NOT overwrite run-2 or done child!
        var lateFail = tracker.Apply(new AgUiSubagentEvent("thread-1", "run-1", "sub-busy", AgUiSubagentStatus.Failed, 5,
            AgentName: "交付", ApprovedSummary: "旧运行超时失败"));
        var lateCancel = tracker.Apply(new AgUiSubagentEvent("thread-1", "run-1", "sub-done", AgUiSubagentStatus.Cancelled, 6,
            AgentName: "法务", ApprovedSummary: "旧运行迟到取消"));
        Assert.False(lateFail.Accepted);
        Assert.False(lateCancel.Accepted);
        Assert.Equal(AgUiSubagentStatus.Running, tracker.Get("thread-1", "run-2", "sub-busy")!.Status);
        Assert.Equal("新运行正常核对中", tracker.Get("thread-1", "run-2", "sub-busy")!.Summary);
        Assert.Equal(AgUiSubagentStatus.Done, tracker.Get("thread-1", "run-1", "sub-done")!.Status);
    }

    [Fact]
    public void AuthorizationAndSummaryClamp_StripsUnauthorizedProseAndToolOutputs_AndNeverSplitsSurrogatePairs()
    {
        var tracker = new AgUiSubagentProgressTracker();

        // Unauthorized subthread: raw prose, raw tool outputs, internal details, and pointer MUST NOT appear!
        tracker.Apply(new AgUiSubagentEvent(
            ThreadId: "thread-sec",
            RunId: "run-sec",
            SubagentRunId: "sub-secret",
            Status: AgUiSubagentStatus.Running,
            EventSeq: 1,
            AgentName: "机密审计",
            CallerAuthorizedForSubthread: false,
            PointerUri: "longe://session/secret-child-1",
            ApprovedSummary: "绝密工资明细不应可见",
            SubthreadRawProse: "PRIVATE_PROSE_BODY_999",
            RawToolOutput: "{\"apiKey\":\"sk-live-secret\"}",
            InternalDetails: "System.Exception at internal/path.cs:42"));

        var unauth = tracker.Get("thread-sec", "run-sec", "sub-secret")!;
        Assert.False(unauth.Authorized);
        Assert.Null(unauth.PointerUri);
        Assert.Equal(string.Empty, unauth.Summary);

        var snapshotJson = tracker.BuildActivitySnapshotJson("thread-sec", "run-sec");
        Assert.DoesNotContain("绝密工资明细", snapshotJson);
        Assert.DoesNotContain("PRIVATE_PROSE_BODY_999", snapshotJson);
        Assert.DoesNotContain("sk-live-secret", snapshotJson);
        Assert.DoesNotContain("internal/path.cs", snapshotJson);
        Assert.DoesNotContain("secret-child-1", snapshotJson);

        // Authorized subthread with >600 Unicode scalar values including 4-byte emoji (U+1F680 🚀) and CJK Extension B (U+20000 𠀀)
        var longText = new StringBuilder();
        for (var i = 0; i < 310; i++)
            longText.Append("🚀𠀀"); // 620 Unicode scalars, 1240 UTF-16 chars!

        tracker.Apply(new AgUiSubagentEvent(
            ThreadId: "thread-sec",
            RunId: "run-sec",
            SubagentRunId: "sub-long",
            Status: AgUiSubagentStatus.Running,
            EventSeq: 2,
            AgentName: "摘要员",
            CallerAuthorizedForSubthread: true,
            PointerUri: "longe://session/child-long",
            ApprovedSummary: longText.ToString(),
            SubthreadRawProse: "RAW_PROSE_NEVER_INCLUDED",
            RawToolOutput: "RAW_TOOL_NEVER_INCLUDED",
            InternalDetails: "INTERNAL_TRACE_NEVER_INCLUDED"));

        var clamped = tracker.Get("thread-sec", "run-sec", "sub-long")!;
        Assert.True(clamped.Authorized);
        Assert.Equal("longe://session/child-long", clamped.PointerUri);
        Assert.Equal(AgUiSubagentProgressTracker.MaxSummaryScalars, AgUiSubagentProgressTracker.CountUnicodeScalars(clamped.Summary));
        Assert.EndsWith("…", clamped.Summary);
        // Every char sequence must form valid UTF-16 / Unicode scalars (zero lone surrogates!)
        Assert.True(clamped.Summary.EnumerateRunes().All(r => r != Rune.ReplacementChar));

        var authSnapshotJson = tracker.BuildActivitySnapshotJson("thread-sec", "run-sec");
        Assert.DoesNotContain("RAW_PROSE_NEVER_INCLUDED", authSnapshotJson);
        Assert.DoesNotContain("RAW_TOOL_NEVER_INCLUDED", authSnapshotJson);
        Assert.DoesNotContain("INTERNAL_TRACE_NEVER_INCLUDED", authSnapshotJson);
        using var parsed = JsonDocument.Parse(authSnapshotJson);
        Assert.Equal(2, parsed.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void R71_SameApprovalIdInAnotherThreadOrRunSurvivesAndLatePlainProgressIsIgnored()
    {
        var tracker = new AgUiSubagentProgressTracker();
        var waiting = new AgUiSubagentEvent("A", "run1", "child", AgUiSubagentStatus.NeedsYou, 1, ApprovalId: "approval-1");
        Assert.True(tracker.Apply(waiting).Accepted);
        tracker.CascadeParentStop("A", "run1");
        Assert.True(tracker.Apply(waiting with { ThreadId = "B" }).Accepted);
        Assert.Empty(tracker.GetThreadView("B").VoidedApprovalIds);
        Assert.Equal(["approval-1"], tracker.GetThreadView("B").ActiveApprovalIds);
        Assert.True(tracker.Apply(waiting with { RunId = "run2" }).Accepted);
        Assert.False(tracker.Apply(waiting with { SubagentRunId = null, EventSeq = 2, ApprovalId = null }).Accepted);
        Assert.Empty(tracker.GetThreadView("A").UnattributedPlainProgress);
        var hidden = waiting with { ThreadId = "C", CallerAuthorizedForSubthread = false, AgentName = "保密成员" };
        Assert.True(tracker.Apply(hidden).Accepted);
        Assert.Empty(tracker.GetThreadView("C").ActiveApprovalIds);
        Assert.DoesNotContain("approval-1", tracker.BuildActivitySnapshotJson("C", "run1"));
    }

    [Fact]
    public void MissingSubagentIdOrUnsupportedServer_FallsBackToPlainProgressWithoutGuessing()
    {
        var tracker = new AgUiSubagentProgressTracker();

        // Missing subagentRunId even when AgentName matches a known agent -> MUST NOT guess attribution!
        var noId = tracker.Apply(new AgUiSubagentEvent(
            ThreadId: "thread-fb",
            RunId: "run-1",
            SubagentRunId: null,
            Status: AgUiSubagentStatus.Running,
            EventSeq: 1,
            AgentName: "合同评审员",
            ApprovedSummary: "正在比对第二期验收条款。"));
        Assert.True(noId.Accepted);
        Assert.True(noId.FallbackPlainText);
        Assert.Equal(0, noId.LocalSideEffectsCount);

        // Server does not support subagents -> falls back to plain progress even if a bogus subagentRunId string was sent!
        var unsupported = tracker.Apply(new AgUiSubagentEvent(
            ThreadId: "thread-fb",
            RunId: "run-1",
            SubagentRunId: "guessed-1",
            Status: AgUiSubagentStatus.Running,
            EventSeq: 2,
            AgentName: "合同评审员",
            ServerSupportsSubagents: false,
            ApprovedSummary: "已整理风险清单，稍后输出完整结论。"));
        Assert.True(unsupported.Accepted);
        Assert.True(unsupported.FallbackPlainText);

        var view = tracker.GetThreadView("thread-fb");
        Assert.Empty(view.Subagents);
        Assert.Equal(2, view.UnattributedPlainProgress.Count);
        Assert.Equal("正在比对第二期验收条款。", view.UnattributedPlainProgress[0].Text);
        Assert.Equal("已整理风险清单，稍后输出完整结论。", view.UnattributedPlainProgress[1].Text);
    }
}
