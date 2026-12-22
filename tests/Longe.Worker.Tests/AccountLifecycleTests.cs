using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Secrets;
using Longe.Worker.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

// A-13a, S-11, R-9, D-90 Q1 Option A.
// Two-state account lifecycle:
// 1. Temporary Suspend (reversible): cancels active turns, voids pending cards, retains sessions & memories;
//    Restore increments AuthGeneration + 1 so pre-suspend tokens, cards, and callbacks remain permanently rejected
//    while fresh gen+1 token sees retained data!
// 2. Permanent Offboard (irreversible): cancels active turns, voids pending cards, purges sessions/memories/secrets,
//    rejects restore with 409 ACCOUNT_OFFBOARDED_IRREVERSIBLE, reports already-dispatched in-flight write in
//    `unknownWrites` reconciliation receipt, and settles late HTTP response strictly via AuditOnly without resuming turn!
public sealed class AccountLifecycleTests
{
    [Fact]
    public async Task A13a_SuspendRestoreWithGenBump_AndIrreversibleOffboardWithUnknownInFlightWriteLateAuditOnlyReconciliation()
    {
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 1);

        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var adminTenantB = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-b", "tenant-b");
        var gen1Token = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 1);

        // Register enterprise write tool for confirmation cards & in-flight write reconciliation.
        using (var reg = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/enterprise-mcp/tools", adminToken, new
        {
            toolName = "erp_submit_po",
            endpointUrl = mcp.Endpoint("/mcp/write-doc"),
            description = "Submit PO",
            isWrite = true,
            defaultSensitivity = "internal",
            requiresExpectedVersion = true,
            requiresIdempotencyKey = true
        })) Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

        // Cross-tenant admin CANNOT suspend/restore/offboard Tenant A's account (R-1 §2, A-14) -> 404!
        using (var crossSusp = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/accounts/emp-jia/suspend", adminTenantB, new { }))
            Assert.Equal(HttpStatusCode.NotFound, crossSusp.StatusCode);

        // =========================================================================
        // PART 1: Temporary Suspend (Retains Data) -> Restore (AuthGeneration + 1)
        // =========================================================================
        var session1 = await host.CreateSessionAsync(gen1Token, title: "Jia Retained Session");
        using (var mem1 = await host.SendAsync(HttpMethod.Post, "/v1/memories", gen1Token, new { content = "JIA_RETAINED_MEMORY" }))
            Assert.Equal(HttpStatusCode.Created, mem1.StatusCode);

        // Seed a pending confirmation card bound to gen=1.
        var preSuspendCardId = "dec_presuspend_g1";
        var cardSha = CoreDigest.CanonicalJsonSha256("""{"targetRef":"doc/1","expectedVersion":"v1"}""");
        await host.Store.SaveDecisionAsync(new WorkerDecisionRecord(
            DecisionId: preSuspendCardId,
            SessionId: session1,
            TenantId: "tenant-a",
            OriginClientAppId: "client-a",
            AccountId: "emp-jia",
            ToolName: "erp_submit_po",
            TargetRef: "doc/1",
            ExpectedVersion: "v1",
            PayloadJson: """{"targetRef":"doc/1","expectedVersion":"v1"}""",
            PayloadSha256: cardSha,
            IdempotencyKey: "ik-pre-suspend-1",
            Status: "pending",
            CreatedAtUtc: host.Clock.GetUtcNow(),
            AuthGeneration: 1));

        // Start a long-running active turn under gen=1.
        var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ModelClient.SetHandler(async (_, _, ct) =>
        {
            turn1Entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new CoreModelResponse("never", [], new CoreModelUsage(1, 1));
        });
        using (var sub1 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session1}/turns", gen1Token, new { requestId = "req-susp-1", userText = "休假前运行中的长回合" }))
            Assert.Equal(HttpStatusCode.Accepted, sub1.StatusCode);
        await turn1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Admin suspends emp-jia!
        using (var suspResp = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/accounts/emp-jia/suspend", adminToken, new { }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(suspResp))
        {
            Assert.Equal(HttpStatusCode.OK, suspResp.StatusCode);
            Assert.Equal("suspended", doc.RootElement.GetProperty("currentStatus").GetString());
            Assert.True(doc.RootElement.GetProperty("dataRetained").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("cancelledActiveTurns").GetInt32() >= 1);
            Assert.Equal(1, doc.RootElement.GetProperty("voidedPendingCards").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("deletedSessions").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("deletedMemories").GetInt32());
        }

        // While suspended: gen=1 token rejected (401), pending card is voided, data still retained in store!
        using (var blockedWhileSusp = await host.SendAsync(HttpMethod.Get, "/v1/sessions", gen1Token))
            Assert.Equal(HttpStatusCode.Unauthorized, blockedWhileSusp.StatusCode);
        Assert.Equal("voided", (await host.Store.GetDecisionByIdAsync(preSuspendCardId))!.Status);

        // Admin restores emp-jia -> status = active, authGeneration strictly bumps 1 -> 2, data retained!
        using (var restResp = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/accounts/emp-jia/restore", adminToken, new { }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(restResp))
        {
            Assert.Equal(HttpStatusCode.OK, restResp.StatusCode);
            Assert.Equal("active", doc.RootElement.GetProperty("currentStatus").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("previousAuthGeneration").GetInt64());
            Assert.Equal(2, doc.RootElement.GetProperty("currentAuthGeneration").GetInt64());
            Assert.True(doc.RootElement.GetProperty("dataRetained").GetBoolean());
        }

        // Pre-suspend gen=1 token STILL permanently rejected after restore (401 STALE_AUTH_GENERATION)!
        using (var oldGenRejected = await host.SendAsync(HttpMethod.Get, "/v1/sessions", gen1Token))
        using (var doc = await WorkerTestHost.ParseJsonAsync(oldGenRejected))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldGenRejected.StatusCode);
            Assert.Equal("STALE_AUTH_GENERATION", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Fresh gen=2 token works and sees retained session & retained personal memory!
        var gen2Token = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 2);
        using (var sessAfterRestore = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{session1}", gen2Token))
            Assert.Equal(HttpStatusCode.OK, sessAfterRestore.StatusCode);
        using (var memAfterRestore = await host.SendAsync(HttpMethod.Get, "/v1/memories", gen2Token))
            Assert.Contains("JIA_RETAINED_MEMORY", await memAfterRestore.Content.ReadAsStringAsync());

        // Pre-suspend card (gen=1) STILL rejected even when submitted with fresh gen=2 token!
        using (var oldCardResp = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session1}/decisions/{preSuspendCardId}", gen2Token, new
        {
            approved = true,
            payloadSha256 = cardSha
        })) Assert.Equal(HttpStatusCode.Conflict, oldCardResp.StatusCode);

        // =========================================================================
        // PART 2: Permanent Offboard with In-Flight Write + Late Callback (AuditOnly)
        // =========================================================================

        // Seed a personal secret for emp-jia to verify offboard destroys personal secrets too!
        await host.Store.UpsertEncryptedSecretAsync(new EncryptedSecretRecord(
            "tenant-a", "emp-jia", "personal-byok",
            [1, 2, 3], [1, 2, 3], [1, 2, 3], [1, 2, 3], [1, 2, 3], [1, 2, 3], host.Clock.GetUtcNow()));
        Assert.True(await host.Store.HasEncryptedSecretAsync("tenant-a", "emp-jia", "personal-byok"));

        // Create a second session for an in-flight turn + pending card + an ALREADY-DISPATCHED (`Executing`) write!
        var session2 = await host.CreateSessionAsync(gen2Token, title: "Offboard Active Session");
        var pendingCardId = "dec_offboard_pending";
        var inFlightCardId = "dec_offboard_inflight";
        var inFlightPayload = """{"targetRef":"doc/po-777","expectedVersion":"v1","amount":9900}""";
        var inFlightSha = CoreDigest.CanonicalJsonSha256(inFlightPayload);

        await host.Store.SaveDecisionAsync(new WorkerDecisionRecord(
            pendingCardId, session2, "tenant-a", "client-a", "emp-jia",
            "erp_submit_po", "doc/po-888", "v1", """{"targetRef":"doc/po-888","expectedVersion":"v1"}""",
            CoreDigest.CanonicalJsonSha256("""{"targetRef":"doc/po-888","expectedVersion":"v1"}"""),
            "ik-pending-888", "pending", host.Clock.GetUtcNow(), AuthGeneration: 2));

        await host.Store.SaveDecisionAsync(new WorkerDecisionRecord(
            inFlightCardId, session2, "tenant-a", "client-a", "emp-jia",
            "erp_submit_po", "doc/po-777", "v1", inFlightPayload,
            inFlightSha, "ik-inflight-777", "pending", host.Clock.GetUtcNow(), AuthGeneration: 2));

        // Start an active turn on session1.
        var turn2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.ModelClient.SetHandler(async (_, _, ct) =>
        {
            turn2Entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new CoreModelResponse("never", [], new CoreModelUsage(1, 1));
        });
        using (var sub2 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session1}/turns", gen2Token, new { requestId = "req-off-turn", userText = "离职瞬间在途回合" }))
            Assert.Equal(HttpStatusCode.Accepted, sub2.StatusCode);
        await turn2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Arm MockEnterpriseMcpServer to hold `doc/po-777` write on the wire while we trigger Offboard!
        mcp.SetDocumentVersion("doc/po-777", "v1");
        var (writeOnWire, releaseLateWrite) = mcp.ArmWriteHold();

        var approveTask = host.SendAsync(HttpMethod.Post, $"/v1/sessions/{session2}/decisions/{inFlightCardId}", gen2Token, new
        {
            approved = true,
            payloadSha256 = inFlightSha
        });
        // Wait until the write HTTP request has ALREADY left the wire and reached MockEnterpriseMcpServer (`Issuing`/`Executing`)!
        await writeOnWire.WaitAsync(TimeSpan.FromSeconds(5));

        var modelCallsBeforeOffboard = host.ModelClient.CapturedRequests.Count;

        // Admin triggers PERMANENT OFFBOARD while turn is active, `pendingCardId` is pending, and `inFlightCardId` is Executing on the wire!
        using (var offResp = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/accounts/emp-jia/offboard", adminToken, new { }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(offResp))
        {
            Assert.Equal(HttpStatusCode.OK, offResp.StatusCode);
            Assert.Equal("offboarded", doc.RootElement.GetProperty("currentStatus").GetString());
            Assert.Equal(3, doc.RootElement.GetProperty("currentAuthGeneration").GetInt64());
            Assert.False(doc.RootElement.GetProperty("dataRetained").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("cancelledActiveTurns").GetInt32() >= 1);
            Assert.Equal(1, doc.RootElement.GetProperty("voidedPendingCards").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("deletedSessions").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("deletedMemories").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("deletedSecrets").GetInt32());

            // Reconciliation receipt MUST list the in-flight Unknown write with toolName, targetRef, idempotencyKey!
            var unknowns = doc.RootElement.GetProperty("unknownWrites").EnumerateArray().ToArray();
            var item = Assert.Single(unknowns);
            Assert.Equal(inFlightCardId, item.GetProperty("decisionId").GetString());
            Assert.Equal("erp_submit_po", item.GetProperty("toolName").GetString());
            Assert.Equal("doc/po-777", item.GetProperty("targetRef").GetString());
            Assert.Equal("ik-inflight-777", item.GetProperty("idempotencyKey").GetString());
            Assert.Equal("unknown", item.GetProperty("status").GetString());
        }

        // Caller's approve request unblocks promptly with 409 WRITE_OUTCOME_UNKNOWN!
        using (var approveResp = await approveTask.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.Conflict, approveResp.StatusCode);
        }

        // Verify ALL sessions, memories, and personal secrets were purged!
        Assert.Empty(await host.Store.ListSessionsForAccountAsync("tenant-a", "emp-jia"));
        Assert.Empty(await host.Store.ListMemoriesAsync("tenant-a", "client-a", "emp-jia"));
        Assert.False(await host.Store.HasEncryptedSecretAsync("tenant-a", "emp-jia", "personal-byok"));
        Assert.Equal("voided", (await host.Store.GetDecisionByIdAsync(pendingCardId))!.Status);

        // Permanent Offboard is IRREVERSIBLE -> Restore MUST return 409 ACCOUNT_OFFBOARDED_IRREVERSIBLE!
        using (var irrev = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/accounts/emp-jia/restore", adminToken, new { }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(irrev))
        {
            Assert.Equal(HttpStatusCode.Conflict, irrev.StatusCode);
            Assert.Equal("ACCOUNT_OFFBOARDED_IRREVERSIBLE", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Both gen=2 AND gen=3 tokens are rejected!
        using (var g2Blocked = await host.SendAsync(HttpMethod.Get, "/v1/sessions", gen2Token))
            Assert.Equal(HttpStatusCode.Unauthorized, g2Blocked.StatusCode);
        var gen3Token = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 3);
        using (var g3Blocked = await host.SendAsync(HttpMethod.Get, "/v1/sessions", gen3Token))
            Assert.Equal(HttpStatusCode.Unauthorized, g3Blocked.StatusCode);

        // Now release MockEnterpriseMcpServer's delayed "committed" HTTP response (simulating late callback)!
        releaseLateWrite.TrySetResult();

        // Poll audit log briefly until `write.late_callback_reconciled` is recorded (typically <50ms).
        WorkerAuditLogRecord? reconciledAudit = null;
        for (var i = 0; i < 40; i++)
        {
            var logs = await host.Store.ListAuditLogsAsync("tenant-a", 100);
            reconciledAudit = logs.FirstOrDefault(l => l.Action == "write.late_callback_reconciled");
            if (reconciledAudit is not null)
                break;
            await Task.Delay(50);
        }

        Assert.NotNull(reconciledAudit);
        Assert.Equal("committed", reconciledAudit!.Outcome);
        Assert.Equal("doc/po-777", reconciledAudit.TargetRef);
        Assert.Contains("ik-inflight-777", reconciledAudit.DetailsJson);
        Assert.Contains(inFlightCardId, reconciledAudit.DetailsJson);

        // Decision row reflects AuditOnly terminal state (`late_committed`), ZERO new model calls, ZERO session resurrection!
        var settledDecision = await host.Store.GetDecisionByIdAsync(inFlightCardId);
        Assert.Equal("late_committed", settledDecision!.Status);
        Assert.Equal(modelCallsBeforeOffboard, host.ModelClient.CapturedRequests.Count);
        Assert.Empty(await host.Store.ListSessionsForAccountAsync("tenant-a", "emp-jia"));
    }
}
