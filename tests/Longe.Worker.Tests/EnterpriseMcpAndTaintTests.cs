using System.Net;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Tests;

// A-11, A-12, S-10, R-2 §3–§4, R-7 §2–§4, R-8 §2, D-88.
// Enterprise Controlled MCP Gateway, Watermark Propagation, Confirmation Cards, and Verbatim 403:
// - Registration enforces mandatory defaultSensitivity & write (idempotencyKey + expectedVersion|noVersionApplicable)
// - Remote HTTP strictly blocks 3xx redirects (`REDIRECT_FORBIDDEN`, 0 hits on redirect target)
// - Real-time single-use token exchange per call; 403 Forbidden propagated verbatim with zero service-account fallback (A-12)
// - Missing/invalid sensitivity tags fail closed to Secret; watermark propagates across next turn, fork, compaction, and memory
// - Write Confirmation Cards: reject -> 0 writes, tampered SHA-256 -> 409 (0 writes), concurrent version conflict ->
//   voids old card & re-issues new card with updated version, approved valid card executes ONCE!
public sealed class EnterpriseMcpAndTaintTests
{
    [Fact]
    public async Task A11_RegistrationContracts_RedirectBlocked_FailClosedWatermarkAcrossTurnForkCompactMemory_AndConfirmationCardLifecycle()
    {
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 2);

        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 2);

        // (1) Registration validation: missing defaultSensitivity -> 400 DEFAULT_SENSITIVITY_REQUIRED
        using (var noSens = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/enterprise-mcp/tools", adminToken, new
        {
            toolName = "bad_no_sens",
            endpointUrl = mcp.Endpoint("/mcp/read-normal"),
            description = "Missing sensitivity",
            isWrite = false
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(noSens))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noSens.StatusCode);
            Assert.Equal("DEFAULT_SENSITIVITY_REQUIRED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Write tool missing idempotencyKey -> 400 WRITE_CONTRACT_REQUIRED
        using (var noIdem = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/enterprise-mcp/tools", adminToken, new
        {
            toolName = "bad_write_no_idem",
            endpointUrl = mcp.Endpoint("/mcp/write-doc"),
            description = "Missing idempotencyKey",
            isWrite = true,
            defaultSensitivity = "internal",
            requiresExpectedVersion = true,
            requiresIdempotencyKey = false
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(noIdem))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noIdem.StatusCode);
            Assert.Equal("WRITE_CONTRACT_REQUIRED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Write tool missing BOTH expectedVersion and noVersionApplicable -> 400 WRITE_CONTRACT_REQUIRED
        using (var noVer = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/enterprise-mcp/tools", adminToken, new
        {
            toolName = "bad_write_no_ver",
            endpointUrl = mcp.Endpoint("/mcp/write-doc"),
            description = "Missing version contract",
            isWrite = true,
            defaultSensitivity = "internal",
            requiresExpectedVersion = false,
            noVersionApplicable = false,
            requiresIdempotencyKey = true
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(noVer))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noVer.StatusCode);
            Assert.Equal("WRITE_CONTRACT_REQUIRED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Register valid tools: redirect test, missing-tag read, invalid-tag read, and versioned write!
        foreach (var payload in new object[]
        {
            new { toolName = "mcp_redirect", endpointUrl = mcp.Endpoint("/mcp/redirect"), description = "Redirect test", isWrite = false, defaultSensitivity = "public" },
            new { toolName = "mcp_missing_tag", endpointUrl = mcp.Endpoint("/mcp/read-missing-tag"), description = "Missing tag read", isWrite = false, defaultSensitivity = "public" },
            new { toolName = "mcp_invalid_tag", endpointUrl = mcp.Endpoint("/mcp/read-invalid-tag"), description = "Invalid tag read", isWrite = false, defaultSensitivity = "public" },
            new { toolName = "mcp_update_doc", endpointUrl = mcp.Endpoint("/mcp/write-doc"), description = "Update enterprise doc", isWrite = true, defaultSensitivity = "internal", requiresExpectedVersion = true, requiresIdempotencyKey = true }
        })
        {
            using var reg = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/enterprise-mcp/tools", adminToken, payload);
            Assert.Equal(HttpStatusCode.OK, reg.StatusCode);
        }

        // (2) 3xx redirect strictly blocked (REDIRECT_FORBIDDEN, 0 hits on redirect target)!
        var redirSession = await host.CreateSessionAsync(jiaToken, title: "Redirect Check");
        var rStep = 0;
        host.ModelClient.SetHandler((_, _, _) =>
        {
            if (Interlocked.Increment(ref rStep) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("r1", "mcp_redirect", "{}")], new CoreModelUsage(5, 5)));
            return Task.FromResult(new CoreModelResponse("redirect-handled", [], new CoreModelUsage(5, 5)));
        });

        using (var subRedir = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{redirSession}/turns", jiaToken, new { requestId = "req-redir", userText = "测重定向" }))
            Assert.Equal(HttpStatusCode.Accepted, subRedir.StatusCode);
        var redirFrames = await host.ReadSseUntilAsync(jiaToken, redirSession, 0, f => f.EventType == "turn.completed");
        Assert.Contains(redirFrames, f => f.EventType == "turn.tool" && f.DataJson.Contains("REDIRECT_FORBIDDEN"));
        Assert.Equal(0, mcp.RedirectTargetHits);

        // (3) Missing sensitivity tag fails closed to Secret, and propagates across NEXT TURN, FORK, COMPACT, and MEMORY!
        var taintSession = await host.CreateSessionAsync(jiaToken, title: "Watermark Propagation");
        var tStep = 0;
        host.ModelClient.SetHandler((_, _, _) =>
        {
            if (Interlocked.Increment(ref tStep) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("m1", "mcp_missing_tag", "{}")], new CoreModelUsage(5, 5)));
            return Task.FromResult(new CoreModelResponse("read-untagged-done", [], new CoreModelUsage(5, 5)));
        });

        using (var subTaint = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{taintSession}/turns", jiaToken, new { requestId = "req-taint-1", userText = "读取薪资单" }))
            Assert.Equal(HttpStatusCode.Accepted, subTaint.StatusCode);
        var taintFrames = await host.ReadSseUntilAsync(jiaToken, taintSession, 0, f => f.EventType == "turn.completed");
        Assert.Contains(taintFrames, f => f.EventType == "turn.completed" && f.DataJson.Contains("\"watermark\":\"Secret\""));

        // Verify MockEnterpriseMcpServer received Jia's freshly exchanged single-use delegated Bearer token & authGen=2!
        var readCall = mcp.Calls.Last(c => c.Path == "/mcp/read-missing-tag");
        Assert.StartsWith("Bearer sut-tenant-a-emp-jia-g2-mcp_missing_tag-", readCall.AuthorizationHeader);

        // (3a) Next turn on `external-cloud` -> blocked (403 TAINT_BLOCKED)!
        using (var nextExt = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{taintSession}/turns", jiaToken, new
        {
            requestId = "req-taint-next-ext",
            userText = "发给外部模型",
            modelAlias = "external-cloud"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(nextExt))
        {
            Assert.Equal(HttpStatusCode.Forbidden, nextExt.StatusCode);
            Assert.Equal("TAINT_BLOCKED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // (3b) Fork session -> inherits Secret watermark -> external-cloud blocked!
        string forkedId;
        using (var fk = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{taintSession}/fork", jiaToken, new { title = "Forked Secret" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(fk))
        {
            Assert.Equal(HttpStatusCode.Created, fk.StatusCode);
            Assert.Equal("secret", doc.RootElement.GetProperty("watermarkLevel").GetString());
            forkedId = doc.RootElement.GetProperty("sessionId").GetString()!;
        }
        using (var fkExt = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{forkedId}/turns", jiaToken, new
        {
            requestId = "req-fk-ext",
            userText = "分叉后切外部模型",
            modelAlias = "external-cloud"
        })) Assert.Equal(HttpStatusCode.Forbidden, fkExt.StatusCode);

        // (3c) Compact session -> watermark stays Secret -> external-cloud STILL blocked!
        using (var cmp = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{taintSession}/compact", jiaToken, new { summaryText = "已压缩摘要" }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(cmp))
        {
            Assert.Equal(HttpStatusCode.OK, cmp.StatusCode);
            Assert.Equal("secret", doc.RootElement.GetProperty("watermarkLevel").GetString());
        }
        using (var cmpExt = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{taintSession}/turns", jiaToken, new
        {
            requestId = "req-cmp-ext",
            userText = "压缩后切外部模型",
            modelAlias = "external-cloud"
        })) Assert.Equal(HttpStatusCode.Forbidden, cmpExt.StatusCode);

        // (3d) Personal memory saved from Secret session inherits Secret -> skipped in fresh external-cloud session!
        using (var memResp = await host.SendAsync(HttpMethod.Post, "/v1/memories", jiaToken, new
        {
            content = "高敏会话保存的偏好",
            sourceSessionId = taintSession
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(memResp))
        {
            Assert.Equal(HttpStatusCode.Created, memResp.StatusCode);
            Assert.Equal("secret", doc.RootElement.GetProperty("sensitivityLevel").GetString());
        }

        var freshExtSession = await host.CreateSessionAsync(jiaToken, title: "Fresh Public Session");
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("ok", [], new CoreModelUsage(5, 5))));
        using (var extTurn = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{freshExtSession}/turns", jiaToken, new
        {
            requestId = "req-ext-skip-mem",
            userText = "普通外部问题",
            modelAlias = "external-cloud"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(extTurn))
        {
            Assert.Equal(HttpStatusCode.Accepted, extTurn.StatusCode);
            Assert.Equal(1, doc.RootElement.GetProperty("skippedHighSensitivityMemoryCount").GetInt32());
        }

        // A-11, R-7: 202 only queues the turn. Finish it before replacing the shared model script.
        var extFrames = await host.ReadSseUntilAsync(jiaToken, freshExtSession, 0, f => f.EventType == "turn.completed");
        Assert.Contains(extFrames, f => f.EventType == "turn.completed" && f.DataJson.Contains("\"watermark\":\"Public\""));

        // Also verify invalid/unrecognized sensitivity tag fails closed to Secret!
        var invalidTagSession = await host.CreateSessionAsync(jiaToken, title: "Invalid Tag Session");
        var invStep = 0;
        host.ModelClient.SetHandler((_, _, _) =>
        {
            if (Interlocked.Increment(ref invStep) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("i1", "mcp_invalid_tag", "{}")], new CoreModelUsage(5, 5)));
            return Task.FromResult(new CoreModelResponse("done", [], new CoreModelUsage(5, 5)));
        });
        using (var subInv = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{invalidTagSession}/turns", jiaToken, new { requestId = "req-inv-tag", userText = "读非法标签" }))
            Assert.Equal(HttpStatusCode.Accepted, subInv.StatusCode);
        var invFrames = await host.ReadSseUntilAsync(jiaToken, invalidTagSession, 0, f => f.EventType == "turn.completed");
        var toolFrame = Assert.Single(invFrames, f => f.EventType == "turn.tool");
        using (var tool = System.Text.Json.JsonDocument.Parse(toolFrame.DataJson))
        {
            Assert.Equal("mcp_invalid_tag", tool.RootElement.GetProperty("toolName").GetString());
            Assert.True(tool.RootElement.GetProperty("succeeded").GetBoolean());
            Assert.Equal("Secret", tool.RootElement.GetProperty("sensitivity").GetString());
        }
        Assert.Contains(invFrames, f => f.EventType == "turn.completed" && f.DataJson.Contains("\"watermark\":\"Secret\""));

        // (4) Structured Confirmation Card for enterprise write (`mcp_update_doc`):
        mcp.SetDocumentVersion("doc/42", "v1");
        var writeSession = await host.CreateSessionAsync(jiaToken, title: "Write Confirmation Test");

        var argsJson = """{"targetRef":"doc/42","expectedVersion":"v1","amount":5000}""";
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse(
            string.Empty,
            [new CoreToolCall("w1", "mcp_update_doc", argsJson)],
            new CoreModelUsage(5, 5))));

        // (4a) Reject confirmation card -> 0 enterprise writes!
        using (var subW1 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{writeSession}/turns", jiaToken, new { requestId = "req-w-1", userText = "更新单据 42（先拒绝）" }))
            Assert.Equal(HttpStatusCode.Accepted, subW1.StatusCode);
        var fW1 = await host.ReadSseUntilAsync(jiaToken, writeSession, 0, f => f.EventType == "turn.confirmationRequired");
        string rejectDecisionId, sha1;
        using (var d = System.Text.Json.JsonDocument.Parse(fW1.Single(f => f.EventType == "turn.confirmationRequired").DataJson))
        {
            rejectDecisionId = d.RootElement.GetProperty("decisionId").GetString()!;
            sha1 = d.RootElement.GetProperty("payloadSha256").GetString()!;
        }
        Assert.Equal(0, mcp.GetDocumentWriteCount("doc/42"));

        using (var rejResp = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{writeSession}/decisions/{rejectDecisionId}", jiaToken, new
        {
            approved = false,
            payloadSha256 = sha1,
            reason = "用户取消"
        })) Assert.Equal(HttpStatusCode.OK, rejResp.StatusCode);
        Assert.Equal(0, mcp.GetDocumentWriteCount("doc/42"));

        // (4b) Tampered payloadSha256 -> 409 PAYLOAD_HASH_MISMATCH, 0 enterprise writes!
        var seqAfterW1 = fW1.Last(f => f.Id.HasValue).Id!.Value;
        using (var subW2 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{writeSession}/turns", jiaToken, new { requestId = "req-w-2", userText = "再次提交更新单据 42" }))
            Assert.Equal(HttpStatusCode.Accepted, subW2.StatusCode);
        var fW2 = await host.ReadSseUntilAsync(jiaToken, writeSession, seqAfterW1, f => f.EventType == "turn.confirmationRequired");
        string v1DecisionId, v1Sha;
        using (var d = System.Text.Json.JsonDocument.Parse(fW2.Single(f => f.EventType == "turn.confirmationRequired").DataJson))
        {
            v1DecisionId = d.RootElement.GetProperty("decisionId").GetString()!;
            v1Sha = d.RootElement.GetProperty("payloadSha256").GetString()!;
            Assert.Equal("v1", d.RootElement.GetProperty("expectedVersion").GetString());
        }

        using (var tamperResp = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{writeSession}/decisions/{v1DecisionId}", jiaToken, new
        {
            approved = true,
            payloadSha256 = "0000000000000000000000000000000000000000000000000000000000000000"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(tamperResp))
        {
            Assert.Equal(HttpStatusCode.Conflict, tamperResp.StatusCode);
            Assert.Equal("PAYLOAD_HASH_MISMATCH", doc.RootElement.GetProperty("errorCode").GetString());
        }
        Assert.Equal(0, mcp.GetDocumentWriteCount("doc/42"));

        // (4c) Colleague concurrently updates `doc/42` from v1 -> v2 before approval!
        // Approving v1 card -> enterprise 409 VERSION_CONFLICT -> old card voided ("version_conflict"), NEW card auto-issued for v2!
        mcp.SetDocumentVersion("doc/42", "v2");
        string reissuedDecisionId, reissuedSha;
        using (var conflictResp = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{writeSession}/decisions/{v1DecisionId}", jiaToken, new
        {
            approved = true,
            payloadSha256 = v1Sha
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(conflictResp))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
            Assert.Equal("version_conflict", doc.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("v2", doc.RootElement.GetProperty("currentVersion").GetString());
            var newCard = doc.RootElement.GetProperty("reissuedDecision");
            reissuedDecisionId = newCard.GetProperty("decisionId").GetString()!;
            reissuedSha = newCard.GetProperty("payloadSha256").GetString()!;
            Assert.NotEqual(v1DecisionId, reissuedDecisionId);
            Assert.Equal("v2", newCard.GetProperty("expectedVersion").GetString());
            Assert.Equal("pending", newCard.GetProperty("status").GetString());
        }
        Assert.Equal("version_conflict", (await host.Store.GetDecisionByIdAsync(v1DecisionId))!.Status);
        Assert.Equal(0, mcp.GetDocumentWriteCount("doc/42"));

        // (4d) Approve NEW v2 card -> executes ONCE with expectedVersion="v2", idempotencyKey, decisionId, and single-use Bearer!
        using (var okWrite = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{writeSession}/decisions/{reissuedDecisionId}", jiaToken, new
        {
            approved = true,
            payloadSha256 = reissuedSha
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(okWrite))
        {
            Assert.Equal(HttpStatusCode.OK, okWrite.StatusCode);
            Assert.Equal("completed", doc.RootElement.GetProperty("outcome").GetString());
            Assert.Contains("committed:doc/42@", doc.RootElement.GetProperty("output").GetString()!);
        }
        Assert.Equal(1, mcp.GetDocumentWriteCount("doc/42"));
        var executedCall = mcp.Calls.Last(c => c.Path == "/mcp/write-doc");
        Assert.Equal("v2", executedCall.ExpectedVersion);
        Assert.Equal(reissuedDecisionId, executedCall.DecisionId);
        Assert.False(string.IsNullOrWhiteSpace(executedCall.IdempotencyKey));
        Assert.StartsWith("Bearer sut-tenant-a-emp-jia-g2-mcp_update_doc-", executedCall.AuthorizationHeader);

        // Re-approving the already-consumed card -> 409 DECISION_ALREADY_CONSUMED, still strictly 1 write!
        using (var doubleApprove = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{writeSession}/decisions/{reissuedDecisionId}", jiaToken, new
        {
            approved = true,
            payloadSha256 = reissuedSha
        })) Assert.Equal(HttpStatusCode.Conflict, doubleApprove.StatusCode);
        Assert.Equal(1, mcp.GetDocumentWriteCount("doc/42"));
    }

    [Fact]
    public async Task A12_EnterpriseMcp403ForbiddenPropagatedVerbatimWithZeroServiceAccountFallback()
    {
        await using var mcp = await MockEnterpriseMcpServer.StartAsync();
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");

        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia");

        using (var reg = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/enterprise-mcp/tools", adminToken, new
        {
            toolName = "finance_core_read",
            endpointUrl = mcp.Endpoint("/mcp/forbidden"),
            description = "Finance core ledger",
            isWrite = false,
            defaultSensitivity = "confidential"
        })) Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

        var sessionId = await host.CreateSessionAsync(jiaToken, title: "A-12 403 Check");
        var step = 0;
        string? observedToolError = null;
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (Interlocked.Increment(ref step) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("f1", "finance_core_read", "{}")], new CoreModelUsage(5, 5)));
            observedToolError = req.Messages.Last(m => m.Role == "tool").Content;
            return Task.FromResult(new CoreModelResponse($"权限拒绝：{observedToolError}", [], new CoreModelUsage(5, 5)));
        });

        using (var sub = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", jiaToken, new { requestId = "req-a12", userText = "查看财务核心科目" }))
            Assert.Equal(HttpStatusCode.Accepted, sub.StatusCode);

        var frames = await host.ReadSseUntilAsync(jiaToken, sessionId, 0, f => f.EventType == "turn.completed");
        Assert.Contains("企业权限不足：工号 emp-jia 无权访问财务核心科目（XENDA-403-FIN）", observedToolError);
        Assert.Contains(frames, f => f.EventType == "turn.tool" && f.DataJson.Contains("XENDA_403_FIN"));

        // Strictly ONE enterprise MCP call with Jia's delegated token (NO retry, NO service account fallback)!
        var forbiddenCall = Assert.Single(mcp.Calls, c => c.Path == "/mcp/forbidden");
        Assert.Equal("emp-jia", forbiddenCall.AccountId);
        Assert.StartsWith("Bearer sut-tenant-a-emp-jia-g1-finance_core_read-", forbiddenCall.AuthorizationHeader);
    }
}
