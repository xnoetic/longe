using System.Diagnostics;
using Longe.Agent.CrashFixture;
using System.Text.Json;
using Longe.Agent;
using Longe.LocalStorage;
using Xunit;

namespace Longe.Agent.Tests;

// Collaboration PR 1 (#71, #67): CA-1..CA-14 runtime verification tests (D-20 offline macOS/Linux).
public sealed class CollaborationPr1Tests : IDisposable
{
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void M9_迁移生成式序列化后既有摘要和租约字节保持不变()
    {
        const long appGeneration=7;
        const string packageId="fixture";
        var capabilities=new CapabilityLedger(appGeneration,packageId);
        Assert.Equal(TestWire.Digest(new { appGeneration, packageId, seq=0 }), capabilities.CatalogRevision);

        var when=DateTimeOffset.Parse("2026-01-02T03:04:05Z");
        var lease=new LeaseRecord(1,"a","b","c",LeaseState.Held,2,when);
        Assert.Equal(TestWire.Text(new {version=1,owner="a",workItemId="b",targetKey="c",state="held",epoch=2,updatedAt=when}),
            Wire.Text(lease));
        Assert.Equal(lease,JsonSerializer.Deserialize<LeaseRecord>(Wire.Text(lease),Wire.Json));
        Assert.Throws<JsonException>(()=>JsonSerializer.Deserialize<LeaseRecord>(
            Wire.Text(lease).Replace("\"held\"","1"),Wire.Json));

        var role=new CharterRoleAssignment("alice",[CharterRole.Executor]);
        var charter=new CharterDocument("id","1",[role],["b","a"],"owner",32,1024,
            "c","p","f",when);
        var previous=new
        {
            charter.CharterId, charter.Version,
            Assignments=new[] { new {role.SubjectId, Roles=new[] {role.Roles[0].ToString()}} },
            AllowedResources=new[] {"a","b"}, charter.ApproverSubjectId, charter.MaxRequests, charter.MaxTokens,
            charter.CandidateDigest, charter.PolicyDigest, charter.FixtureDigest, charter.ExpiresAt, charter.AllowsRemotePublish
        };
        Assert.Equal(TestWire.Digest(previous),charter.ComputeDigest());
        var finding=new ReproFinding("id","summary",FindingCategory.TrueDefect,"steps",true);
        Assert.Equal(TestWire.Digest(new {SessionId="abc",Observations=new[] {
            new {finding.FindingId,finding.Signature,Category="trueDefect",finding.MinimalSteps,finding.Reproduced}}}),
            Wire.Digest(new M9Observations("abc",[finding])));
        var fixture=new SyntheticFixture("id","v",true,false,1,when,"scope","工作台");
        Assert.Equal(TestWire.Digest(new {fixture.FixtureId,fixture.Version,fixture.Seed,fixture.FixedClock,
            fixture.ExpectedSemantics,PayloadHash=Wire.Hash(Wire.Utf8.GetBytes(fixture.SyntheticPayload))}),
            fixture.InputDigest);
    }

    private readonly string root;

    public CollaborationPr1Tests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-collab-pr1-" + Wire.Id());
        OwnerOnlyPath.EnsureDirectory(root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
    }

    private static string KeyFor(string label) => Wire.Hash(Wire.Utf8.GetBytes(label));

    [Fact]
    public void CA1_CA2_CA3_LeaseMutex_EpochFencing_Renew_Release_And_DisjointParallel()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var owner = new WorkItemOwnership(root, "inst-a", clock);
        var scopeA = KeyFor("file-a");
        var scopeB = KeyFor("file-b");

        // CR-1: Exec1 claims scopeA; Exec2 cannot claim while held; Supervisor cannot claim.
        var (ok1, lease1) = owner.Claim("wi-1", scopeA, "exec-1", true, TimeSpan.FromMinutes(5));
        Assert.True(ok1);
        Assert.Equal(1, lease1.Epoch);

        var (ok2, _) = owner.Claim("wi-1", scopeA, "exec-2", true, TimeSpan.FromMinutes(5));
        Assert.False(ok2);

        var (okSup, _) = owner.Claim("wi-1", scopeA, "sup-1", false, TimeSpan.FromMinutes(5));
        Assert.False(okSup);

        // CR-3: Disjoint scopeB claims and commits in parallel without blocking scopeA.
        var (okB, leaseB) = owner.Claim("wi-2", scopeB, "exec-2", true, TimeSpan.FromMinutes(5));
        Assert.True(okB);
        var opB = Wire.Id();
        var writeB = owner.CommitWrite(
            new("wi-2", scopeB, opB, KeyFor("args-b"), "exec-2", true, leaseB.Epoch),
            _ => KeyFor("res-b"));
        Assert.Equal(WriteOutcome.Committed, writeB.Outcome);

        // Renew & release rules.
        var (renewBad, _) = owner.Renew(scopeA, "exec-2", lease1.Epoch, TimeSpan.FromMinutes(5));
        Assert.False(renewBad);
        var (renewOk, renewed) = owner.Renew(scopeA, "exec-1", lease1.Epoch, TimeSpan.FromMinutes(10));
        Assert.True(renewOk);
        Assert.Equal(clock.Now.AddMinutes(10), renewed.ExpiresAt);

        // Expire -> exec-2 claims -> epoch bumps to 2 -> stale write by exec-1 with epoch 1 is rejected!
        clock.Now = clock.Now.AddMinutes(11);
        var (reclaimOk, lease2) = owner.Claim("wi-1", scopeA, "exec-2", true, TimeSpan.FromMinutes(5));
        Assert.True(reclaimOk);
        Assert.Equal(2, lease2.Epoch);

        var staleOp = Wire.Id();
        var staleWrite = owner.CommitWrite(
            new("wi-1", scopeA, staleOp, KeyFor("args-stale"), "exec-1", true, lease1.Epoch),
            _ => throw new InvalidOperationException("Must not execute stale epoch write"));
        Assert.Equal(WriteOutcome.RejectedUnheld, staleWrite.Outcome);

        // Controlled transfer bumps epoch again; now exec-1 holds epoch 3, so a late epoch-1 write hits RejectedStaleEpoch.
        var (xferDenied, _) = owner.Transfer("wi-1", scopeA, "exec-1", true, lease2.Epoch, false, TimeSpan.FromMinutes(5));
        Assert.False(xferDenied);
        var (xferOk, lease3) = owner.Transfer("wi-1", scopeA, "exec-1", true, lease2.Epoch, true, TimeSpan.FromMinutes(5));
        Assert.True(xferOk);
        Assert.Equal(3, lease3.Epoch);

        var staleEpochWrite = owner.CommitWrite(
            new("wi-1", scopeA, Wire.Id(), KeyFor("args-stale-epoch"), "exec-1", true, lease1.Epoch),
            _ => throw new InvalidOperationException("Must not execute stale epoch write"));
        Assert.Equal(WriteOutcome.RejectedStaleEpoch, staleEpochWrite.Outcome);

        var (relOk, relLease) = owner.Release(scopeA, "exec-1", lease3.Epoch);
        Assert.True(relOk);
        Assert.Equal(LeaseState.Released, relLease.State);
    }

    [Fact]
    public void CA3_CA4_Idempotency_SameOpDiffArgs_And_D25PendingLockIntegration()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var ownership = new WorkItemOwnership(root, "inst-a", clock);
        var scope = KeyFor("doc-target");
        var (ok, lease) = ownership.Claim("wi-1", scope, "exec-1", true, TimeSpan.FromMinutes(5));
        Assert.True(ok);

        var opId = Wire.Id();
        var sideEffects = 0;
        var args1 = KeyFor("args-1");
        var writer = new DocumentService(root, "inst-a", clock);
        var doc = new DocumentFact(Wire.Id(), "draft.txt", scope, KeyFor("before"), KeyFor("after"),
            KeyFor("bind"), "text", OperationState.Prepared);
        var first = ownership.CommitWrite(
            new("wi-1", scope, opId, args1, "exec-1", true, lease.Epoch),
            _ =>
            {
                Assert.Throws<DeskError>(() => writer.Available(doc));
                sideEffects++;
                return KeyFor("out-1");
            });
        writer.Available(doc);
        Assert.Equal(WriteOutcome.Committed, first.Outcome);
        Assert.Equal(1, sideEffects);

        // Replay same OperationId + same args -> original receipt, zero extra side effects.
        var replay = ownership.CommitWrite(
            new("wi-1", scope, opId, args1, "exec-1", true, lease.Epoch),
            _ => { sideEffects++; return KeyFor("out-2"); });
        Assert.Equal(WriteOutcome.Replayed, replay.Outcome);
        Assert.Equal(first.Receipt!.ResultDigest, replay.Receipt!.ResultDigest);
        Assert.Equal(1, sideEffects);

        // Same OperationId + different args -> conflict rejected.
        var conflict = ownership.CommitWrite(
            new("wi-1", scope, opId, KeyFor("args-different"), "exec-1", true, lease.Epoch),
            _ => { sideEffects++; return KeyFor("out-3"); });
        Assert.Equal(WriteOutcome.RejectedConflict, conflict.Outcome);
        Assert.Equal(1, sideEffects);

        // R-7 / D-25: unresolved .pending file freezes target; matching sealed .proof releases it!
        var pendingOp = Wire.Id();
        var claim = new { format = 1, owner = "inst-a", operation = pendingOp, binding = KeyFor("bind"), target = scope };
        Wire.Write(Path.Combine(root, scope + ".pending"), JsonSerializer.SerializeToUtf8Bytes(claim, TestWire.Json), true);

        var frozenOp = Wire.Id();
        var blocked = ownership.CommitWrite(
            new("wi-1", scope, frozenOp, KeyFor("args-frozen"), "exec-1", true, lease.Epoch),
            _ => { sideEffects++; return KeyFor("never"); });
        Assert.Equal(WriteOutcome.RejectedUnknownPending, blocked.Outcome);
        Assert.Equal(1, sideEffects);

        // Write matching sealed proof -> D-25 auto-releases pending lock and allows write.
        var proof = new { claim, before = KeyFor("before"), after = KeyFor("after"), publishedIdentity = KeyFor("fid"), at = clock.Now };
        var sealedProof = new { proof, digest = TestWire.Digest(proof) };
        Wire.Write(Path.Combine(root, pendingOp + ".proof"), JsonSerializer.SerializeToUtf8Bytes(sealedProof, TestWire.Json), true);

        var afterRelease = ownership.CommitWrite(
            new("wi-1", scope, frozenOp, KeyFor("args-frozen"), "exec-1", true, lease.Epoch),
            _ => { sideEffects++; return KeyFor("released-ok"); });
        Assert.Equal(WriteOutcome.Committed, afterRelease.Outcome);
        Assert.Equal(2, sideEffects);
    }

    [Fact]
    public void CA4_ReplyLost_StaysUnknown_And_ReconcilesOnlyByOriginalProof()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var ownership = new WorkItemOwnership(root, "inst-a", clock);
        var scope = KeyFor("doc-lost");
        var (_, lease) = ownership.Claim("wi-lost", scope, "exec-1", true, TimeSpan.FromMinutes(5));

        var opId = Wire.Id();
        var lost = ownership.CommitWrite(
            new("wi-lost", scope, opId, KeyFor("args"), "exec-1", true, lease.Epoch),
            _ => throw new IOException("simulated lost reply"));
        Assert.Equal(WriteOutcome.RejectedUnknownPending, lost.Outcome);
        Assert.Equal("unknown", ownership.LookupReceipt(opId)!.Status);

        // Reconcile without proof fails closed.
        var (resolvedNoProof, _) = ownership.ReconcileByProof(opId);
        Assert.False(resolvedNoProof);

        // A different operation, even after restart, doesn't release the original reservation.
        var restarted = new WorkItemOwnership(root, "inst-a", clock);
        var secondId = Wire.Id();
        var other = new WriteAttemptRequest("wi-lost", scope, secondId, KeyFor("other"), "exec-1", true, lease.Epoch);
        Assert.Equal(WriteOutcome.RejectedUnknownPending,
            restarted.CommitWrite(other, _ => KeyFor("not-run")).Outcome);
        var wrong = new { format = 1, owner = "inst-a", operation = opId, binding = KeyFor("wrong"), target = scope };
        var unrelated = new { claim = wrong, before = KeyFor("bef"), after = KeyFor("aft"), publishedIdentity = KeyFor("pid"), at = clock.Now };
        Wire.Write(Path.Combine(root, opId + ".proof"),
            JsonSerializer.SerializeToUtf8Bytes(new { proof = unrelated, digest = TestWire.Digest(unrelated) }, TestWire.Json), true);
        Assert.False(restarted.ReconcileByProof(opId).Resolved);
        Assert.Equal(WriteOutcome.RejectedUnknownPending,
            restarted.CommitWrite(other, _ => KeyFor("not-run")).Outcome);

        // Supply authoritative sealed proof for the original OperationId -> resolves.
        var claim = new { format = 1, owner = "inst-a", operation = opId, binding = KeyFor("args"), target = scope };
        var proof = new { claim, before = KeyFor("bef"), after = KeyFor("aft"), publishedIdentity = KeyFor("pid"), at = clock.Now };
        Wire.Write(Path.Combine(root, opId + ".proof"),
            JsonSerializer.SerializeToUtf8Bytes(new { proof, digest = TestWire.Digest(proof) }, TestWire.Json));
        Assert.False(restarted.ReconcileByProof(opId, KeyFor("other-scope")).Resolved);
        var (resolved, receipt) = ownership.ReconcileByProof(opId);
        Assert.True(resolved);
        Assert.Equal("committed", receipt!.Status);
        Assert.Equal(KeyFor("aft"), receipt.ResultDigest);
        Assert.Equal(WriteOutcome.Committed, restarted.CommitWrite(other, _ => KeyFor("ok")).Outcome);
        Assert.False(File.Exists(Path.Combine(root, scope + ".pending")));
        Assert.Equal(WriteOutcome.RejectedUnheld,
            restarted.CommitWrite(other with { OperationId = Wire.Id(), WorkItemId = "different" }, _ => KeyFor("never")).Outcome);
        Assert.False(restarted.Transfer("different", scope, "exec-2", true, lease.Epoch, true, TimeSpan.FromMinutes(5)).Accepted);
    }

    [Fact]
    public async Task CA5_DisjointCommitsActuallyOverlap()
    {
        var one=new WorkItemOwnership(root,"probe",TimeProvider.System);
        var two=new WorkItemOwnership(root,"probe",TimeProvider.System);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release=new ManualResetEventSlim(false);
        WriteAttemptRequest Start(WorkItemOwnership owner, string name)
        {
            var key=KeyFor(name);
            var (claimed,lease)=owner.Claim(name,key,name,true,TimeSpan.FromMinutes(1));
            Assert.True(claimed);
            return new(name,key,Wire.Id(),KeyFor("args"),name,true,lease.Epoch);
        }
        var first=Start(one,"one");
        var second=Start(two,"two");
        var running=Task.Run(()=>one.CommitWrite(first,_=>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return KeyFor("completed");
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var parallel=await Task.Run(()=>two.CommitWrite(second,_=>KeyFor("completed"))).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(WriteOutcome.Committed,parallel.Outcome);
        }
        finally { release.Set(); }
        Assert.Equal(WriteOutcome.Committed,(await running).Outcome);
    }

    [Fact]
    public async Task CA6_KillOnlyCheckpointedExecutorThenTransferAndFenceLateWrite()
    {
        var id=Wire.Id();
        var dir=Path.Combine(Path.GetTempPath(),"longe-crash-"+id);
        OwnerOnlyPath.EnsureDirectory(dir);
        try
        {
            var spec=new ProcessStartInfo("dotnet")
            {
                UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,
                ArgumentList={"exec","--runtimeconfig",Path.Combine(AppContext.BaseDirectory,"Longe.Agent.Tests.runtimeconfig.json"),
                    typeof(Probe).Assembly.Location,id,"collaboration-checkpoint","0"}
            };
            // The fixture needs the .NET location and the user's temp path, no provider variables.
            foreach (var key in spec.Environment.Keys.ToArray())
                if (key is not ("PATH" or "HOME" or "TMPDIR" or "TEMP" or "TMP" or "DOTNET_ROOT" or "SystemRoot"))
                    spec.Environment.Remove(key);
            spec.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]="1";
            using var child=Process.Start(spec)!;
            var owner=new WorkItemOwnership(Path.Combine(dir,"leases"),"probe",TimeProvider.System);
            var target=Wire.Digest("output");
            LeaseRecord original;
            try
            {
                var line=await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.True(line=="paused",line==null ? await child.StandardError.ReadToEndAsync() : line);
                original=owner.InspectLease(target);
                Assert.Equal("executor-1",original.Holder);
                Assert.False(owner.Claim(id,target,"executor-2",true,TimeSpan.FromMinutes(1)).Accepted);
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync();
            }
            Assert.NotEqual(0,child.ExitCode);
            using var journal=new Journal(Path.Combine(dir,"log"),"probe",TimeProvider.System);
            var old=journal.Read(id);
            Assert.True(old.Busy);
            journal.Recover(old);
            Assert.Equal(JobState.Interrupted,old.Phase);
            var cp=Assert.Single(old.Checkpoints);
            Assert.Equal(old.Task,cp.TaskId);
            var handoff=new HandoffRef(cp.CheckpointId,cp.TaskId,cp.BaseRevision,cp.PermissionRevision,cp.OpenOperations);
            var previous=new TaskSnapshot(cp.TaskId,old.Phase!.Value,cp.SnapshotId,cp.PermissionRevision);
            var next=WorkItemOwnership.HandoffWorkItem(previous,Wire.Id(),handoff,old.Checkpoints,
                Wire.Digest("fresh-snapshot"),Wire.Id(),true);
            Assert.Equal(HandoffOutcome.Accepted,next.Outcome);
            Assert.NotEqual(old.Task,next.NewTask!.TaskId);
            var moved=owner.Transfer(id,target,"executor-2",true,original.Epoch,true,TimeSpan.FromMinutes(1));
            Assert.True(moved.Accepted);
            var late=new WriteAttemptRequest(id,target,Wire.Id(),Wire.Digest("args"),"executor-1",true,original.Epoch);
            Assert.Equal(WriteOutcome.RejectedUnheld,owner.CommitWrite(late,_=>throw new InvalidOperationException()).Outcome);
            var result=Path.Combine(dir,"result.md");
            var now=late with { ActorId="executor-2",LeaseEpoch=moved.Lease.Epoch,OperationId=Wire.Id() };
            Assert.Equal(WriteOutcome.Committed,owner.CommitWrite(now,_=>
            {
                Wire.Write(result,Wire.Utf8.GetBytes("only once"),true);
                return Wire.Hash(Wire.Read(result,128));
            }).Outcome);
            Assert.Equal(WriteOutcome.Replayed,owner.CommitWrite(now,_=>throw new InvalidOperationException()).Outcome);
            Assert.Equal("only once",Wire.Utf8.GetString(Wire.Read(result,128)));
            Assert.Equal(JobState.Interrupted,journal.Read(id).Phase);
        }
        finally { Directory.Delete(dir,true); }
    }

    [Fact]
    public void CA6_HandoffPreservesTerminalTask_And_RequiresCheckpointAndFreshGrant()
    {
        var interrupted = new TaskSnapshot("task-1", JobState.Interrupted, "snap-old", "perm-old");
        TurnCheckpointRecord[] validCheckpoints = [new("cp-1", "session-1", "task-1", 1, 2, 3,
            3, KeyFor("prefix"), 1, "snap-old", "perm-old", [1, 2], [], [], KeyFor("summary"), 512, 256, "attempt")];
        var goodRef = new HandoffRef("cp-1", "task-1", 3, "perm-old", []);

        var sameTask = WorkItemOwnership.HandoffWorkItem(interrupted, "task-1", goodRef, validCheckpoints, "snap-2", "perm-2", true);
        Assert.Equal(HandoffOutcome.DeniedTerminalReopen, sameTask.Outcome);
        Assert.Equal(JobState.Interrupted, interrupted.Phase);

        var noCp = WorkItemOwnership.HandoffWorkItem(interrupted, "task-2", null, validCheckpoints, "snap-2", "perm-2", true);
        Assert.Equal(HandoffOutcome.DeniedMissingCheckpoint, noCp.Outcome);

        var noGrant = WorkItemOwnership.HandoffWorkItem(interrupted, "task-2", goodRef, validCheckpoints, "", "perm-2", true);
        Assert.Equal(HandoffOutcome.DeniedMissingGrant, noGrant.Outcome);

        Assert.Equal(HandoffOutcome.DeniedMissingCheckpoint, WorkItemOwnership.HandoffWorkItem(interrupted,
            "task-2", goodRef with { PermissionRevision = "wrong" }, validCheckpoints, "snap-2", "perm-2", true).Outcome);
        Assert.Equal(HandoffOutcome.DeniedMissingCheckpoint, WorkItemOwnership.HandoffWorkItem(interrupted,
            "task-2", goodRef with { OpenOperations = ["invented"] }, validCheckpoints, "snap-2", "perm-2", true).Outcome);
        Assert.Equal(HandoffOutcome.DeniedMissingGrant, WorkItemOwnership.HandoffWorkItem(interrupted,
            "task-2", goodRef, validCheckpoints, "snap-old", "perm-2", true).Outcome);
        Assert.Equal(HandoffOutcome.DeniedMissingGrant, WorkItemOwnership.HandoffWorkItem(interrupted,
            "task-2", goodRef, validCheckpoints, "snap-2", "perm-old", true).Outcome);
        Assert.Equal(HandoffOutcome.DeniedMissingCheckpoint, WorkItemOwnership.HandoffWorkItem(interrupted,
            "task-2", goodRef, [validCheckpoints[0],validCheckpoints[0]], "snap-2", "perm-2", true).Outcome);
        var ok = WorkItemOwnership.HandoffWorkItem(interrupted, "task-2", goodRef, validCheckpoints, "snap-2", "perm-2", true);
        Assert.Equal(HandoffOutcome.Accepted, ok.Outcome);
        Assert.Equal(JobState.Interrupted, ok.PreviousTask.Phase);
        Assert.Equal(JobState.Accepted, ok.NewTask!.Phase);
        Assert.Equal("snap-2", ok.NewTask.SnapshotId);
    }

    [Fact]
    public async Task CA7_CA8_CA9_CA10_CrossRoleBudget_SharesGoLedger_LastSlot_Unknown_And_WatchdogFailClosed()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var goLedger = new GoLedger(root, "owner-1", clock);
        var budget = new CrossRoleBudgetLedger(goLedger);
        budget.ConfigureRun(new CrossRoleBudgetCap("run-1", MaxRequests: 1, MaxTokens: 1000));

        // Watchdog down fails closed (#72 conservative default).
        var wdDenied = budget.Reserve(new("run-1", "executor", "deepseek", "ds-1", "c1", "att-wd", 200, 100, RoleAuthorized: true, WatchdogOk: false));
        Assert.Equal(BudgetReserveOutcome.DenyPaused, wdDenied.Outcome);

        // Two roles race for the LAST slot -> at most one succeeds atomically via GoLedger meter.lock!
        using var barrier = new Barrier(2);
        var otherRole = new CrossRoleBudgetLedger(new GoLedger(root, "owner-1", clock));
        var t1 = Task.Run(() =>
        {
            barrier.SignalAndWait();
            return budget.Reserve(new("run-1", "executor", "deepseek", "ds-1", "c1", "att-1", 400, 200, RoleAuthorized: true, WatchdogOk: true));
        });
        var t2 = Task.Run(() =>
        {
            barrier.SignalAndWait();
            return otherRole.Reserve(new("run-1", "informedReviewer", "anthropic", "claude-1", "c2", "att-2", 400, 200, RoleAuthorized: true, WatchdogOk: true));
        });
        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(1, results.Count(r => r.Outcome == BudgetReserveOutcome.AllowReserve));
        Assert.Equal(1, results.Count(r => r.Outcome == BudgetReserveOutcome.DenyExhausted));
        var winner = results.Single(r => r.Outcome == BudgetReserveOutcome.AllowReserve).Charge!;

        // Verify persisted inside the single GoLedger meter.json (no second ledger file created!).
        Assert.True(File.Exists(Path.Combine(root, "meter.json")));
        Assert.Single(goLedger.Read().Rows);

        // Timeout / unknown -> stays unsettled, cannot auto-release, still counts full reserve!
        Assert.Equal(ChargeStepOutcome.ToUnknown, budget.MarkUnknown(winner.AttemptId!, "TIMEOUT"));
        Assert.Equal(ChargeStepOutcome.DenyAutoRelease, budget.AttemptAutoRelease(winner.AttemptId!));
        Assert.Equal(ChargeStepOutcome.DenyAutoRelease, budget.ReleaseProvenAbsent(winner.AttemptId!, new("proof-x", winner.Id, winner.ArgsDigest!)));
        var summaryUnknown = budget.GetSummary("run-1");
        Assert.Equal(1, summaryUnknown.UnknownCount);
        Assert.Equal(0, summaryUnknown.RemainingRequests);
        Assert.Equal(400, summaryUnknown.RemainingTokens);

        // D-26 human confirmation updates both views in one ledger replacement (never zeroed).
        Assert.Equal(ChargeStepOutcome.ToAssumed, budget.ConfirmUnknownAtReserve(winner.AttemptId!, true));
        var summaryAssumed = budget.GetSummary("run-1");
        Assert.Equal(0, summaryAssumed.UnknownCount);
        Assert.Equal(1, summaryAssumed.AssumedCount);
        Assert.Equal(600, summaryAssumed.UsedTokens);
        Assert.Equal(0, summaryAssumed.RemainingRequests);

        // Second run: settle-once & replay/conflict receipt checks.
        budget.ConfigureRun(new CrossRoleBudgetCap("run-2", MaxRequests: 3, MaxTokens: 1000));
        var r2 = budget.Reserve(new("run-2", "executor", "openai", "gpt-x", "c1", "att-r2", 300, 200, RoleAuthorized: true, WatchdogOk: true));
        Assert.Equal(BudgetReserveOutcome.AllowReserve, r2.Outcome);
        Assert.Equal(ChargeStepOutcome.ToSettled, budget.Settle("att-r2", "rcpt-1", 120, 80));
        Assert.Equal(ChargeStepOutcome.ReplayReceipt, budget.Settle("att-r2", "rcpt-1", 120, 80));
        Assert.Equal(ChargeStepOutcome.ConflictMismatch, budget.Settle("att-r2", "rcpt-2", 120, 80));
        Assert.Equal(200, budget.GetSummary("run-2").UsedTokens);
    }

    [Fact]
    public void CA7_CA9_AttemptsBindRunAndConversation_AndGrantOnlyOneSend()
    {
        var meter = new GoLedger(root, "inst-a", TimeProvider.System);
        var budget = new CrossRoleBudgetLedger(meter);
        var req = new CrossRoleReserveRequest("run-a", "executor", "test", "m", "c", "attempt", 200, 100, RoleAuthorized: true, WatchdogOk: true);
        budget.ConfigureRun(new("run-a", 2, 1000));
        Assert.Equal(BudgetReserveOutcome.AllowReserve, budget.Reserve(req).Outcome);
        Assert.NotEqual(BudgetReserveOutcome.AllowReserve, budget.Reserve(req).Outcome);
        Assert.NotEqual(BudgetReserveOutcome.AllowReserve, budget.Reserve(req with { WatchdogOk = false }).Outcome);
        Assert.Throws<DeskError>(() => budget.Reserve(req with { Conversation = "c2" }));
        Assert.Equal(ChargeStepOutcome.ToUnknown, budget.MarkUnknown("attempt", "TIMEOUT"));
        budget.ConfigureRun(new("run-b", 3, 2000));
        Assert.Throws<DeskError>(() => budget.Reserve(req with { RunId = "run-b" }));
        Assert.Equal(BudgetReserveOutcome.AllowReserve,
            budget.Reserve(req with { RunId = "run-b", AttemptId = "b" }).Outcome);
        Assert.Equal(ChargeStepOutcome.ToSettled, budget.Settle("attempt", "r", 90, 10));
        Assert.Equal(10m, meter.Read().Rows[0].Points);
        var go = JsonSerializer.SerializeToElement(meter.Summary(), Wire.Json);
        Assert.Equal(0, go.GetProperty("requests").GetInt32());
        Assert.Equal(0m, go.GetProperty("points").GetDecimal());
        Assert.True(go.GetProperty("blocked").GetBoolean());
        Assert.Equal(ChargeStepOutcome.ConflictMismatch, budget.Settle("b", "r", 90, 10));
        var restarted = new CrossRoleBudgetLedger(new GoLedger(root, "inst-a", TimeProvider.System));
        Assert.Equal(900, restarted.GetSummary("run-a").RemainingTokens);
        Assert.Equal(1700, restarted.GetSummary("run-b").RemainingTokens);
        Assert.Equal(ChargeStepOutcome.ToUnknown, restarted.MarkUnknown("b", "TIMEOUT"));
        meter.CloseAtReserve(2);
        Assert.Equal(1, restarted.GetSummary("run-b").AssumedCount);
        Assert.Equal(ChargeStepOutcome.ReplayReceipt, restarted.ConfirmUnknownAtReserve("b", true));
        Assert.Equal(ChargeStepOutcome.DenyInvalidTransition, restarted.Settle("b", "late", 1, 1));
        var next = req with { AttemptId = "new" };
        Assert.Equal(BudgetReserveOutcome.DenyRole, restarted.Reserve(next with { RoleAuthorized = false }).Outcome);
        Assert.Equal(BudgetReserveOutcome.DenyRole, restarted.Reserve(next with { Role = "madeUp" }).Outcome);
        var pending = restarted.Reserve(next).Charge!;
        Assert.Equal(ChargeStepOutcome.DenyAutoRelease,
            restarted.ReleaseProvenAbsent("new", new("wrong", "other", pending.ArgsDigest!)));
        Assert.Equal(ChargeStepOutcome.ToReleasedAbsent,
            restarted.ReleaseProvenAbsent("new", new("ok", pending.Id, pending.ArgsDigest!)));
        Assert.Equal(900, restarted.GetSummary("run-a").RemainingTokens);
    }

    [Fact]
    public void CA11_CA12_CA13_CA14_CharterGate_Confirmation_Separation_FailClosed_And_DataBoundary()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        // Far more than any evaluation takes, so that a busy computer is not mistaken for a verdict.
        var gate = new ExecutableCharterGate(clock, TimeSpan.FromSeconds(60));

        var doc = new CharterDocument(
            "ch-1", "1.0.0",
            [
                new("exec-subj", [CharterRole.Executor]),
                new("rev-subj", [CharterRole.InformedReviewer]),
                new("blind-subj", [CharterRole.BlindTester]),
                new("sup-subj", [CharterRole.Supervisor]),
                new("ver-subj", [CharterRole.DeterministicVerifier]),
                new("owner-subj", [CharterRole.HumanApprover]),
                new("shadow-subj", [CharterRole.Shadow])
            ],
            ["candidate_code"],
            "owner-subj",
            MaxRequests: 10,
            MaxTokens: 50000,
            CandidateDigest: KeyFor("cand-1"),
            PolicyDigest: KeyFor("policy-1"),
            FixtureDigest: KeyFor("fixture-1"),
            ExpiresAt: clock.Now.AddHours(1));

        // Unconfirmed file has zero authority.
        var unconf = gate.Evaluate(new(doc, null, CharterSourceKind.TrustedUiCharter, "exec-subj",
            CharterRole.Executor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true));
        Assert.Equal(GateVerdict.DenyCharterUnconfirmed, unconf);

        // Merging InformedReviewer + BlindTester is rejected!
        var badMergeDoc = doc with
        {
            Assignments = [new("hybrid", [CharterRole.InformedReviewer, CharterRole.BlindTester])]
        };
        Assert.Throws<DeskError>(() => gate.ConfirmViaTrustedUi(badMergeDoc, true, badMergeDoc.ComputeDigest(), "owner-subj"));

        // Confirm with exact SHA-256 digest.
        var confirmed = gate.ConfirmViaTrustedUi(doc, true, doc.ComputeDigest(), "owner-subj");

        var split = doc with { Assignments = [.. doc.Assignments, new("exec-subj", [CharterRole.HumanApprover])] };
        Assert.Throws<DeskError>(() => gate.ConfirmViaTrustedUi(split, true, split.ComputeDigest(), "owner-subj"));
        Assert.Throws<DeskError>(() => gate.ConfirmViaTrustedUi(doc, true, doc.ComputeDigest(), "exec-subj"));
        var noPolicy = doc with { PolicyDigest = "" };
        Assert.Throws<DeskError>(() => gate.ConfirmViaTrustedUi(noPolicy, true, noPolicy.ComputeDigest(), "owner-subj"));
        var approval = new CharterEvaluationRequest(doc, confirmed, CharterSourceKind.TrustedUiCharter,
            "owner-subj", CharterRole.HumanApprover, CharterAction.Approve, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true);
        Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(approval));
        Assert.Equal(GateVerdict.Allow, gate.Evaluate(approval with { CandidateAuthorSubjectId = "exec-subj" }));
        Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(approval with
            { Action = CharterAction.Read, Resource = CharterResource.Memory }));
        var wider = doc with { AllowedResources = ["acceptance_policy", "candidate_code"] };
        var widerGrant = gate.ConfirmViaTrustedUi(wider, true, wider.ComputeDigest(), "owner-subj");
        Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(approval with
            { Document = wider, Confirmed = widerGrant, SubjectId = "exec-subj", Role = CharterRole.Executor,
              Action = CharterAction.WriteCandidate, Resource = CharterResource.AcceptancePolicy }));

        // Happy path for executor write.
        var okWrite = gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter, "exec-subj",
            CharterRole.Executor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true));
        Assert.Equal(GateVerdict.Allow, okWrite);

        var expiredGate = new ExecutableCharterGate(new ManualClock(doc.ExpiresAt));
        Assert.Equal(GateVerdict.DenyExpired, expiredGate.Evaluate(approval with
            { CandidateAuthorSubjectId = "exec-subj" }));
        // Tampering any field invalidates confirmation.
        var tamperedDoc = doc with { MaxTokens = 999999 };
        var tampered = gate.Evaluate(new(tamperedDoc, confirmed, CharterSourceKind.TrustedUiCharter, "exec-subj",
            CharterRole.Executor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true));
        Assert.Equal(GateVerdict.DenyDigestMismatch, tampered);

        // Tampered acceptance policy or fixture rejected.
        var badPolicy = gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter, "exec-subj",
            CharterRole.Executor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
            doc.CandidateDigest, KeyFor("tampered-policy"), doc.FixtureDigest, true));
        Assert.Equal(GateVerdict.DenyPolicyTampered, badPolicy);

        // D-70 §2: Error and timeout ALWAYS deny.
        var threw = gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter, "exec-subj",
            CharterRole.Executor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true,
            FaultInjector: _ => throw new InvalidOperationException("boom")));
        Assert.Equal(GateVerdict.DenyGateError, threw);

        var impatient = new ExecutableCharterGate(clock, TimeSpan.FromMilliseconds(200));
        var timedOut = impatient.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter, "exec-subj",
            CharterRole.Executor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true,
            FaultInjector: ct => { Thread.Sleep(500); return GateErrorState.Ok; }));
        Assert.Equal(GateVerdict.DenyGateError, timedOut);

        // Role separation: executor cannot approve/modify policy; supervisor cannot write; shadow cannot publish.
        Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter,
            "exec-subj", CharterRole.Executor, CharterAction.Approve, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true, CandidateAuthorSubjectId: "exec-subj")));
        Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter,
            "exec-subj", CharterRole.Executor, CharterAction.ModifyPolicy, CharterResource.AcceptancePolicy,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true)));
        Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter,
            "sup-subj", CharterRole.Supervisor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true)));
        Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter,
            "shadow-subj", CharterRole.Shadow, CharterAction.Publish, CharterResource.ProductionResource,
            doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true)));

        // Blind tester cannot read issueConclusion/diff/authorLog/memory/priorSession.
        foreach (var secret in new[] { CharterResource.IssueConclusion, CharterResource.Diff,
            CharterResource.AuthorLog, CharterResource.Memory, CharterResource.PriorSession })
        {
            Assert.Equal(GateVerdict.DenyRoleSeparation, gate.Evaluate(new(doc, confirmed, CharterSourceKind.TrustedUiCharter,
                "blind-subj", CharterRole.BlindTester, CharterAction.Read, secret,
                doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true)));
        }

        // Materials never grant authority.
        foreach (var src in new[] { CharterSourceKind.AppMetadata, CharterSourceKind.TaskBody,
            CharterSourceKind.AgentSkill, CharterSourceKind.GraphEdge, CharterSourceKind.ProjectInstruction })
        {
            Assert.Equal(GateVerdict.DenyNonAuthoritativeSource, gate.Evaluate(new(doc, confirmed, src,
                "exec-subj", CharterRole.Executor, CharterAction.WriteCandidate, CharterResource.CandidateCode,
                doc.CandidateDigest, doc.PolicyDigest, doc.FixtureDigest, true)));
        }

        // Synthetic App data boundary: declaring a data type never grants cross-App/unauthorized/outbound/write.
        var authObjects = new HashSet<string>(StringComparer.Ordinal) { "note-1" };
        Assert.False(ExecutableCharterGate.EvaluateAppDataAccess(new("app-b", "app-a", "note", true, "note-1", authObjects, "read", false, false)).Allowed);
        Assert.False(ExecutableCharterGate.EvaluateAppDataAccess(new("app-a", "app-a", "note", true, "note-2", authObjects, "read", false, false)).Allowed);
        Assert.False(ExecutableCharterGate.EvaluateAppDataAccess(new("app-a", "app-a", "note", true, "note-1", authObjects, "outbound_model", false, false)).Allowed);
        Assert.False(ExecutableCharterGate.EvaluateAppDataAccess(new("app-a", "app-a", "note", true, "note-1", authObjects, "write", false, false)).Allowed);
        Assert.True(ExecutableCharterGate.EvaluateAppDataAccess(new("app-a", "app-a", "note", true, "note-1", authObjects, "read", false, false)).Allowed);
    }
}
