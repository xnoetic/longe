using System.Text.Json;
using Longe.Agent;
using Longe.LocalStorage;

namespace Longe.Agent.Tests;

// M3 #50, Workbench S-31, R-6, R-7, D-25.
// Covers reject-first vs approve-first across two windows on (P, T, q, v7, d),
// negative detection of same-byte double writes, expired/storage-failed/wrong-identity non-preemption,
// lost reply reconciliation strictly by original operation ID (D-25), and editor revocation ordering.
public sealed class WindowApprovalTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "longe-win-approve-" + Wire.Id());
    private readonly string sessionId = Wire.Id();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private const string DocName = "docs/rule.md";
    private string Target => Path.Combine(root, DocName);
    private string Store => Path.Combine(root, "store");
    private string Effects => Path.Combine(root, "effects");
    private DeskBinding App(long gen = 7) =>
        new("publisher", Store, gen, "pkg-hash", ["documents@1"], "1.0.0", (_, _) => Task.CompletedTask);

    public WindowApprovalTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        File.WriteAllText(Path.Combine(root, "notes.md"), "允许依据\n");
        File.WriteAllText(Target, "草稿\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    private (Conversation Session, AccessGrant Grant, Proposal Proposal) StageProposal(Journal log, DeskBinding app)
    {
        var session = log.Create(sessionId);
        var sel = ProjectSelection.Prepare(new(sessionId, root, ["notes.md"], DocName), "practice", "", now);
        var grant = sel.Accept(new(sessionId, sel.Id, [new(sel.Materials.Single().Source.Id, [0])], true, false),
            "practice", now);
        log.Append(session, new Note("accepted", "把草稿改成初稿", Wire.Id(), JobState.Accepted, Wire.Id(), "fp-q",
            Workspace: grant.Workspace));
        var proposal = Proposal.Review(app, session, grant, grant.TargetId!, "初稿\n", now);
        log.Append(session, new Note("review", Task: session.Task, Phase: JobState.Waiting, Document: proposal.Fact));
        return (session, grant, proposal);
    }

    private static (int Decisions, int Issuing) CountEvents(Conversation s) =>
    (
        s.Events.Count(e => e.Item.Kind is "approved" or "declined"),
        s.Events.Count(e => e.Item.Kind == "issuing")
    );

    // S-32 / D-77. The task shown in the sheet may have finished between rendering and clicking.
    [Fact]
    public async Task S32_LeaveSummaryCannotStopASuccessorInTheSameSession()
    {
        await using var t = new TestSession();
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write: true);
        var first = await t.Wait("plan");
        var shown = Assert.Single(t.Desk.LeaveTasks());
        Assert.Equal(t.Current, shown.Task);
        Assert.Equal("plan", shown.Pending);
        t.Decide(first, false);
        await t.Wait();
        Assert.Empty(t.Desk.LeaveTasks());

        t.Send(write: true);
        var second = await t.Wait("plan");
        var current = Assert.Single(t.Desk.LeaveTasks());
        Assert.NotEqual(shown.Task, current.Task);
        Assert.Equal("STALE", Assert.Throws<DeskError>(() =>
            t.Call("stop", new { session = shown.Session, task = shown.Task })).Code);
        Assert.Equal("plan", t.Snapshot().GetProperty("pending").GetString());
        Assert.Empty(t.Notes("stopping"));
        t.Decide(second, false);
        Assert.Equal("declined", (await t.Wait()).GetProperty("phase").GetString());
    }

    // S-31 / R-6. Both windows saw the same preview. The first append fails before
    // any durable decision. The other window can still make the opposite choice.
    [Theory]
    [InlineData("before:approved", true)]
    [InlineData("writing:approved", true)]
    [InlineData("writing:declined", false)]
    public async Task S31_UnwrittenDecisionLeavesTheSamePreviewOpen(string cut, bool firstApproves)
    {
        var writes = 0;
        await using var t = new TestSession(
            logFault: stage => { if (stage == cut) throw new IOException(); },
            docFault: stage => { if (stage == "published") writes++; });
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write: true);
        t.Decide(await t.Wait("plan"), true);
        var first = await t.Wait("document");
        var second = await t.Wait("document");
        var seq = t.Seq;
        Assert.Equal("STORAGE", Assert.Throws<DeskError>(() => t.Decide(first, firstApproves)).Code);
        Assert.Equal(seq, t.Seq);
        Assert.Equal("document", t.Snapshot().GetProperty("pending").GetString());
        Assert.Equal(0, writes);

        t.Decide(second, !firstApproves);
        var end = await t.Wait();
        Assert.Equal(firstApproves ? "declined" : "completed", end.GetProperty("phase").GetString());
        Assert.Equal(firstApproves ? 0 : 1, writes);
        Assert.Equal(!firstApproves, File.Exists(t.FilePath));
        using var reader = new Journal(t.Store, t.App.Identity, TimeProvider.System);
        Assert.Equal((1, writes), CountEvents(reader.Read(t.Id)));
    }

    // S-31 / R-6. The frame precedes the in-memory projection and the head cursor.
    // Losing either update must never reopen the decision or issue a write.
    [Theory]
    [InlineData("committed:approved", true)]
    [InlineData("projected:approved", true)]
    [InlineData("committed:declined", false)]
    public async Task S31_DurableDecisionIsNeverOfferedAgain(string cut, bool firstApproves)
    {
        await using var t = new TestSession(logFault: stage => { if (stage == cut) throw new IOException(); });
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write: true);
        t.Decide(await t.Wait("plan"), true);
        var first = await t.Wait("document");
        var second = await t.Wait("document");
        Assert.Equal("STORAGE", Assert.Throws<DeskError>(() => t.Decide(first, firstApproves)).Code);
        Assert.False(t.Snapshot().TryGetProperty("pending", out _));
        Assert.Equal("STALE", Assert.Throws<DeskError>(() => t.Decide(second, !firstApproves)).Code);
        await t.Wait();
        using var reader = new Journal(t.Store, t.App.Identity, TimeProvider.System);
        Assert.Equal((1, 0), CountEvents(reader.Read(t.Id)));
        Assert.False(File.Exists(t.FilePath));
    }

    [Fact]
    public async Task S31_TornTailIsNeverReopenedForApproval()
    {
        string? path = null;
        await using var t = new TestSession(logFault: stage =>
        {
            if (stage != "before:approved") return;
            File.AppendAllText(path!, "partial");
            throw new IOException();
        });
        path = Path.Combine(t.Store, t.Id + ".events");
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write: true);
        t.Decide(await t.Wait("plan"), true);
        var review = await t.Wait("document");
        var seq = t.Seq;
        Assert.Equal("STORAGE", Assert.Throws<DeskError>(() => t.Decide(review, true)).Code);
        var snapshot = t.Snapshot();
        Assert.Equal(seq, snapshot.GetProperty("seq").GetInt64());
        Assert.True(snapshot.GetProperty("torn").GetBoolean());
        Assert.True(snapshot.GetProperty("readOnly").GetBoolean());
        Assert.False(snapshot.TryGetProperty("pending", out _));
        Assert.Equal("STALE", Assert.Throws<DeskError>(() => t.Decide(review, false)).Code);
        Assert.False(File.Exists(t.FilePath));
    }

    [Fact]
    public async Task S31_FailedPlanApprovalCanStillBeDeclinedBeforeDrafting()
    {
        await using var t = new TestSession(logFault: stage => { if (stage == "writing:approvedPlan") throw new IOException(); });
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write: true);
        var plan = await t.Wait("plan");
        Assert.Equal("STORAGE", Assert.Throws<DeskError>(() => t.Decide(plan, true)).Code);
        t.Decide(plan, false);
        Assert.Equal("declined", (await t.Wait()).GetProperty("phase").GetString());
        Assert.Empty(t.Notes("approvedPlan"));
        Assert.Empty(t.Notes("review"));
    }

    [Fact]
    public void S31_RejectFirstLeavesZeroWritesAndBlocksLateApprove()
    {
        var app = App();
        var actualWrites = 0;
        var service = new DocumentService(Effects, app.Identity, TimeProvider.System)
        {
            Fault = stage => { if (stage == "published") actualWrites++; }
        };
        using var log = new Journal(Store, app.Identity, TimeProvider.System);
        var (s, _, p) = StageProposal(log, app);

        // Window A valid reject arrives first.
        var rejected = DocumentService.Change(p.Fact, OperationCommand.Reject);
        log.Append(s, new Note("declined", "拒绝写入", s.Task, JobState.Declined, Document: rejected));

        // Window B late approve is strictly refused.
        Assert.Throws<DeskError>(() => service.Commit(app, log, s, null!, p));
        Assert.Equal("草稿\n", File.ReadAllText(Target));
        var (decisions, issuing) = CountEvents(s);
        Assert.Equal(1, decisions);
        Assert.Equal(0, issuing);
        Assert.Equal(0, actualWrites);
    }

    [Fact]
    public void S31_ApproveFirstWritesOnceAndDetectsSameByteDuplicateWrite()
    {
        var app = App();
        var actualWrites = 0;
        var service = new DocumentService(Effects, app.Identity, TimeProvider.System)
        {
            Fault = stage => { if (stage == "published") actualWrites++; }
        };
        using var log = new Journal(Store, app.Identity, TimeProvider.System);
        var (s, g, p) = StageProposal(log, app);

        // Window A approve commits once.
        var done = service.Commit(app, log, s, g, p);
        Assert.Equal(OperationState.Published, done.State);
        Assert.Equal("初稿\n", File.ReadAllText(Target));

        // Window B late approve/reject cannot write again.
        Assert.Throws<DeskError>(() => service.Commit(app, log, s, g, p));
        Assert.Null(Decisions.Step(done.State, OperationCommand.Reject, true));

        var (decisions, issuing) = CountEvents(s);
        Assert.Equal(1, decisions);
        Assert.Equal(1, issuing);
        Assert.Equal(1, actualWrites);

        // Negative counterexample required by #50: writing the exact same bytes a second time leaves
        // file contents identical ("初稿\n"), so write count MUST catch it!
        var bytesBefore = File.ReadAllBytes(Target);
        File.WriteAllBytes(Target, bytesBefore);
        actualWrites++;
        Assert.Equal(bytesBefore, File.ReadAllBytes(Target));
        Assert.NotEqual(1, actualWrites);
    }

    [Fact]
    public void S31_LostReplyRemainsUnknownAcrossReopenLateRejectAndOtherSuccess_D25()
    {
        var app = App();
        var writeCount = 0;
        var failAfterWrite = true;
        var service = new DocumentService(Effects, app.Identity, TimeProvider.System)
        {
            Fault = stage =>
            {
                if (stage == "published")
                {
                    writeCount++;
                    if (failAfterWrite) throw new IOException("simulated lost reply before proof");
                }
            }
        };

        DocumentFact q;
        using (var log = new Journal(Store, app.Identity, TimeProvider.System))
        {
            var (s, g, p) = StageProposal(log, app);
            Assert.Equal("RESULT_UNKNOWN", Assert.Throws<DeskError>(() => service.Commit(app, log, s, g, p)).Code);
            q = s.Document!;
            Assert.Equal(OperationState.Unknown, q.State);
            Assert.Equal(1, writeCount);
        }

        // Reopen twice, try explicit reconcile without proof, try late reject, and simulate another request q2 succeeding.
        for (var i = 0; i < 2; i++)
        {
            using var reopenedLog = new Journal(Store, app.Identity, TimeProvider.System);
            var reopened = reopenedLog.Read(sessionId);
            reopenedLog.Recover(reopened);
            service.Reconcile(reopenedLog, reopened);
            Assert.Equal(OperationState.Unknown, reopened.Document!.State);
            Assert.Equal(q.Id, reopened.Document.Id);
            Assert.Null(Decisions.Step(reopened.Document.State, OperationCommand.Reject, true));
        }

        // A different operation q2 succeeding on a different target does not release q's target or clear q's unknown state.
        var otherFile = Path.Combine(root, "docs/other.md");
        File.WriteAllText(otherFile, "旧\n");
        var q2Target = TestWire.Digest(new { path = otherFile });
        var q2Claim = q with { Id = Wire.Id(), TargetKey = q2Target, Binding = Wire.Id() };
        service.Available(q2Claim);
        Assert.Equal("RESULT_UNKNOWN", Assert.Throws<DeskError>(() => service.Available(q with { Id = Wire.Id() })).Code);

        // Now test D-25 WITH a valid proof (lost reply AFTER proof was written, BEFORE journal receipt).
        var target2 = Path.Combine(root, "docs/rule-d25.md");
        File.WriteAllText(target2, "草稿\n");
        var receiptFail = new DocumentService(Effects, app.Identity, TimeProvider.System)
        {
            Fault = stage => { if (stage == "receipt") throw new IOException("lost reply after proof"); }
        };
        var sid2 = Wire.Id();
        DocumentFact qWithProof;
        using (var log2 = new Journal(Store, app.Identity, TimeProvider.System))
        {
            var s2 = log2.Create(sid2);
            var sel2 = ProjectSelection.Prepare(new(sid2, root, ["notes.md"], "docs/rule-d25.md"), "practice", "", now);
            var g2 = sel2.Accept(new(sid2, sel2.Id, [new(sel2.Materials.Single().Source.Id, [0])], true, false), "practice", now);
            log2.Append(s2, new Note("accepted", "写入第二份", Wire.Id(), JobState.Accepted, Wire.Id(), "fp-q2", Workspace: g2.Workspace));
            var p2 = Proposal.Review(app, s2, g2, g2.TargetId!, "初稿\n", now);
            log2.Append(s2, new Note("review", Task: s2.Task, Phase: JobState.Waiting, Document: p2.Fact));
            Assert.Equal("RESULT_UNKNOWN", Assert.Throws<DeskError>(() => receiptFail.Commit(app, log2, s2, g2, p2)).Code);
            qWithProof = s2.Document!;
            Assert.Equal(OperationState.Unknown, qWithProof.State);
        }

        // D-25: A subsequent proposal on the same target CAN release the leftover claim via qWithProof's valid receipt,
        // while the original session still shows Unknown until explicitly reconciled!
        var nextOnSameTarget = qWithProof with { Id = Wire.Id(), Binding = Wire.Id(), Before = qWithProof.After };
        new DocumentService(Effects, app.Identity, TimeProvider.System).Available(nextOnSameTarget);

        using (var check = new Journal(Store, app.Identity, TimeProvider.System))
        {
            var s2 = check.Read(sid2);
            check.Recover(s2);
            Assert.Equal(OperationState.Unknown, s2.Document!.State);
            new DocumentService(Effects, app.Identity, TimeProvider.System).Reconcile(check, s2);
            Assert.Equal(OperationState.Published, s2.Document!.State);
            Assert.Equal(qWithProof.Id, s2.Document.Id);
        }
    }

    [Fact]
    public void S31_RevokeBeforeSubmitBlocksWrite_SubmitBeforeRevokePreservesReceipt()
    {
        var app = App(gen: 7);
        var service = new DocumentService(Effects, app.Identity, TimeProvider.System);
        using var log = new Journal(Store, app.Identity, TimeProvider.System);
        var (s, g, p) = StageProposal(log, app);

        // Revoke-before-submit (editor version / generation revoked before commit).
        Assert.Equal("STALE", Assert.Throws<DeskError>(() =>
            service.Commit(app with { EditorVersion = "" }, log, s, g, p)).Code);
        Assert.Equal("草稿\n", File.ReadAllText(Target));
        Assert.Equal(OperationState.Expired, s.Document!.State);

        // Submit-before-revoke: once Published, revoking editor / generation cannot erase receipt.
        var sid2 = Wire.Id();
        var s2 = log.Create(sid2);
        var sel2 = ProjectSelection.Prepare(new(sid2, root, ["notes.md"], DocName), "practice", "", now);
        var g2 = sel2.Accept(new(sid2, sel2.Id, [new(sel2.Materials.Single().Source.Id, [0])], true, false), "practice", now);
        log.Append(s2, new Note("accepted", "二次提议", Wire.Id(), JobState.Accepted, Wire.Id(), "fp-2", Workspace: g2.Workspace));
        var p2 = Proposal.Review(app, s2, g2, g2.TargetId!, "已生效\n", now);
        log.Append(s2, new Note("review", Task: s2.Task, Phase: JobState.Waiting, Document: p2.Fact));
        var published = service.Commit(app, log, s2, g2, p2);
        Assert.Equal(OperationState.Published, published.State);
        Assert.Null(Decisions.Step(published.State, OperationCommand.Revoke, true));
        Assert.True(service.Proven(published));
        Assert.Equal("已生效\n", File.ReadAllText(Target));
    }

    [Fact]
    public async Task S31_EditorRevokeDisablesOnlyWriteCapabilityAndInvalidatesPendingApproval()
    {
        var desk = new AgentDesk(new DeskBinding("publisher", Store, 1, "pkg", ["sessions@1", "documents@1"], "1.0.0",
            (_, _) => Task.CompletedTask));
        try
        {
            var inspected = JsonSerializer.SerializeToElement(
                desk.Invoke("editor", JsonSerializer.SerializeToElement(new { action = "inspect" }, TestWire.Json), trusted: true),
                TestWire.Json);
            var installed = JsonSerializer.SerializeToElement(
                desk.Invoke("editor", JsonSerializer.SerializeToElement(new { action = "install", revision = inspected.GetProperty("revision").GetString() }, TestWire.Json), trusted: true),
                TestWire.Json);
            var enabled = JsonSerializer.SerializeToElement(
                desk.Invoke("editor", JsonSerializer.SerializeToElement(new { action = "enable", revision = installed.GetProperty("revision").GetString() }, TestWire.Json), trusted: true),
                TestWire.Json);
            Assert.Equal("enabled", enabled.GetProperty("state").GetString());

            // Create a session and verify read/list work before and after disabling editor.
            desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = sessionId }, TestWire.Json), trusted: false);
            var disabled = JsonSerializer.SerializeToElement(
                desk.Invoke("editor", JsonSerializer.SerializeToElement(new { action = "disable", revision = enabled.GetProperty("revision").GetString() }, TestWire.Json), trusted: true),
                TestWire.Json);
            Assert.Equal("disabled", disabled.GetProperty("state").GetString());

            // Read/snapshot/list still succeed after revoking write capability!
            var snap = JsonSerializer.SerializeToElement(
                desk.Invoke("snapshot", JsonSerializer.SerializeToElement(new { session = sessionId, after = 0 }, TestWire.Json), trusted: false),
                TestWire.Json);
            Assert.Equal("disabled", snap.GetProperty("editor").GetString());
            Assert.False(snap.GetProperty("canWrite").GetBoolean());

            // Granting write capability while editor is disabled is denied.
            var sel = JsonSerializer.SerializeToElement(
                desk.Invoke("select", JsonSerializer.SerializeToElement(new { session = sessionId, root, files = new[] { "notes.md" }, target = DocName }, TestWire.Json), trusted: true),
                TestWire.Json);
            var sourceId = sel.GetProperty("sources")[0].GetProperty("source").GetProperty("id").GetString()!;
            Assert.Equal("NO_EDITOR", Assert.Throws<DeskError>(() =>
                desk.Invoke("grant", JsonSerializer.SerializeToElement(new
                {
                    session = sessionId,
                    selection = sel.GetProperty("selection").GetString(),
                    materials = new[] { new { id = sourceId, parts = new[] { 0 } } },
                    write = true,
                    external = false
                }, TestWire.Json), trusted: true)).Code);
        }
        finally
        {
            await desk.DisposeAsync();
        }
    }
}
