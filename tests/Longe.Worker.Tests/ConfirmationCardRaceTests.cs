using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.Policy;

namespace Longe.Worker.Tests;

// A-11, A-13a, S-10, S-11, R-2 §3–§4, R-9 §3.
// Confirmation card hardening:
// - Concurrent approvals of one card: atomic pending -> executing claim, exactly ONE enterprise write, others 409.
// - Suspend landing during the async token exchange: card voided, ZERO enterprise writes (R-9).
// - Tools requiring expectedVersion never get a card without one (self-heal error to the model).
// - VERSION_CONFLICT re-card rebinds expectedVersion INSIDE the payload and its SHA-256; no current version -> no card.
// - Offboarding clears the business payload of decisions while keeping redacted reconciliation fields.
public sealed class ConfirmationCardRaceTests
{
    private const string Tenant = "tenant-a";
    private const string Account = "emp-jia";

    private sealed record CardContext(
        MockEnterpriseMcpServer Mcp,
        WorkerTestHost Host,
        string AdminToken,
        string DataToken,
        string SessionId);

    private static async Task<CardContext> StartAsync(string toolName = "mcp_update_doc", string endpoint = "/mcp/write-doc")
    {
        var mcp = await MockEnterpriseMcpServer.StartAsync();
        var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync(Tenant, Account, authGeneration: 1);
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", Tenant);
        var dataToken = host.IssueDataToken(Tenant, "client-a", Account, authGeneration: 1);

        using (var reg = await host.SendAsync(HttpMethod.Post, $"/admin/v1/tenants/{Tenant}/enterprise-mcp/tools", adminToken, new
        {
            toolName,
            endpointUrl = mcp.Endpoint(endpoint),
            description = "Update enterprise doc",
            isWrite = true,
            defaultSensitivity = "internal",
            requiresExpectedVersion = true,
            requiresIdempotencyKey = true
        })) Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

        var sessionId = await host.CreateSessionAsync(dataToken, title: "Card Race");
        return new CardContext(mcp, host, adminToken, dataToken, sessionId);
    }

    private static async Task<(string DecisionId, string Sha, long Seq)> RequestCardAsync(
        CardContext c, string argsJson, string requestId, long afterSeq = 0, string toolName = "mcp_update_doc")
    {
        c.Host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse(
            string.Empty, [new CoreToolCall($"call-{requestId}", toolName, argsJson)], new CoreModelUsage(5, 5))));

        using (var sub = await c.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{c.SessionId}/turns", c.DataToken, new { requestId, userText = "更新单据" }))
            Assert.Equal(HttpStatusCode.Accepted, sub.StatusCode);

        var frames = await c.Host.ReadSseUntilAsync(c.DataToken, c.SessionId, afterSeq, f => f.EventType == "turn.confirmationRequired");
        using var d = JsonDocument.Parse(frames.Last(f => f.EventType == "turn.confirmationRequired").DataJson);
        return (d.RootElement.GetProperty("decisionId").GetString()!,
            d.RootElement.GetProperty("payloadSha256").GetString()!,
            frames.Last(f => f.Id.HasValue).Id!.Value);
    }

    private static Task<HttpResponseMessage> ApproveAsync(CardContext c, string decisionId, string sha) =>
        c.Host.SendAsync(HttpMethod.Post, $"/v1/sessions/{c.SessionId}/decisions/{decisionId}", c.DataToken, new
        {
            approved = true,
            payloadSha256 = sha
        });

    [Theory]
    [InlineData("relax")]
    [InlineData("tighten")]
    [InlineData("during")]
    [InlineData("dispatch")]
    [InlineData("escaped")]
    [InlineData("object")]
    [InlineData("conflict")]
    [InlineData("forbidden")]
    [InlineData("warn")]
    [InlineData("off")]
    public async Task A22_ConfirmedWriteScreensReplyWithoutChangingOutcome(string scenario)
    {
        var c = await StartAsync(endpoint: scenario == "forbidden" ? "/mcp/write-forbidden" : "/mcp/write-doc");
        await using var mcp = c.Mcp;
        await using var host = c.Host;
        async Task ProfileAsync(string mode)
        {
            using var response = await host.SendAsync(HttpMethod.Post, $"/admin/v1/tenants/{Tenant}/profiles/default/publish",
                c.AdminToken, new { phishingDefenseMode = mode, allowedModelAliases = new[] { "internal-default" },
                    enabledToolNames = new[] { "mcp_update_doc" } });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        const string target = "doc/22";
        const string unsafeText = MockEnterpriseMcpServer.UnsafeReply;
        const string marker = "CARD_RESPONSE_MARKER";
        mcp.SetDocumentVersion(target, "v1");
        if (scenario == "object")
            mcp.WriteLabel = unsafeText;
        else
            mcp.WriteResult = scenario switch
            {
                "escaped" => JsonSerializer.Serialize(new { result = new[] { unsafeText } }),
                "warn" => MockEnterpriseMcpServer.RiskyReply,
                _ => unsafeText
            };
        var initiallyOff = scenario is "tighten" or "during" or "dispatch" or "off";
        await ProfileAsync(initiallyOff ? "off" : "warnConfirm");
        var (id, sha, seq) = await RequestCardAsync(c, """{"targetRef":"doc/22","expectedVersion":"v1"}""", "card-screen");
        if (scenario is "relax" or "tighten" or "dispatch")
            await ProfileAsync(scenario == "relax" ? "off" : "block");
        if (scenario == "conflict") mcp.SetDocumentVersion(target, unsafeText);
        HttpResponseMessage response;
        if (scenario is "during" or "dispatch")
        {
            var (entered, release) = mcp.ArmWriteHold();
            var pending = ApproveAsync(c, id, sha);
            try
            {
                await entered.WaitAsync(TimeSpan.FromSeconds(20));
                await ProfileAsync(scenario == "during" ? "block" : "off");
            }
            finally { release.TrySetResult(); }
            response = await pending;
        }
        else response = await ApproveAsync(c, id, sha);
        using var reply = response;
        var forbidden = scenario == "forbidden";
        var conflict = scenario == "conflict";
        var done = !forbidden && !conflict;
        Assert.Equal(forbidden ? HttpStatusCode.Forbidden : conflict ? HttpStatusCode.Conflict : HttpStatusCode.OK, reply.StatusCode);
        var decision = (await host.Store.GetDecisionByIdAsync(id))!;
        Assert.Equal(forbidden ? "failed" : conflict ? "version_conflict" : "completed", decision.Status);
        var entries = await host.Store.GetEntriesAsync(c.SessionId, 0);
        var audits = await host.Store.ListAuditLogsAsync(Tenant, 50);
        var surfaces = await reply.Content.ReadAsStringAsync() + JsonSerializer.Serialize(new { decision, entries, audits });
        if (done)
        {
            var frames = await host.ReadSseUntilAsync(c.DataToken, c.SessionId, seq, f => f.EventType == "decision.completed");
            surfaces += JsonSerializer.Serialize(frames);
            var result = Assert.Single(entries, e => e.Kind == "tool_result");
            Assert.Equal(scenario switch
            {
                "warn" => CredentialPhishingScreener.InboundToolWarningPrefix + "\n" + MockEnterpriseMcpServer.RiskyReply,
                "off" => unsafeText,
                _ => CredentialPhishingScreener.InboundToolBlockReplacement
            }, result.Content);
            Assert.Equal(SensitivityLevel.Internal, (await host.Store.GetSessionByIdAsync(c.SessionId))!.WatermarkLevel);
        }
        if (conflict) Assert.Single(entries, e => e.Kind == "confirmation_requested");
        if (scenario != "off")
        {
            Assert.DoesNotContain(marker, surfaces, StringComparison.Ordinal);
            Assert.Contains(audits, a => a.Action == (scenario == "warn" ? "phishing.tool_warning" : "phishing.tool_blocked"));
        }
        using var duplicate = await ApproveAsync(c, id, sha);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(done ? 1 : 0, mcp.GetDocumentWriteCount(target));
    }

    // R-2 §3, A-11: Two concurrent approvals of the same card -> exactly one enterprise write.
    [Fact]
    public async Task A11_ConcurrentApprovals_AtomicClaim_ExactlyOneEnterpriseWrite()
    {
        var c = await StartAsync();
        await using var mcp = c.Mcp;
        await using var host = c.Host;
        mcp.SetDocumentVersion("doc/7", "v1");
        var (decisionId, sha, _) = await RequestCardAsync(c, """{"targetRef":"doc/7","expectedVersion":"v1"}""", "req-race");

        // Hold the FIRST token exchange so the second approval races through the whole pre-dispatch window.
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchanges = 0;
        host.TokenExchange.BeforeIssue = async (_, _) =>
        {
            if (Interlocked.Increment(ref exchanges) == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
        };

        var first = ApproveAsync(c, decisionId, sha);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        using (var second = await ApproveAsync(c, decisionId, sha))
        using (var doc = await WorkerTestHost.ParseJsonAsync(second))
        {
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            Assert.Equal("DECISION_ALREADY_CONSUMED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // A concurrent reject of the claimed card is refused too (R-2 §3).
        using (var reject = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{c.SessionId}/decisions/{decisionId}", c.DataToken, new
        {
            approved = false,
            payloadSha256 = sha
        })) Assert.Equal(HttpStatusCode.Conflict, reject.StatusCode);

        releaseFirst.TrySetResult();
        using (var firstResp = await first)
        using (var doc = await WorkerTestHost.ParseJsonAsync(firstResp))
        {
            Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
            Assert.Equal("completed", doc.RootElement.GetProperty("outcome").GetString());
        }

        Assert.Equal(1, Volatile.Read(ref exchanges));
        Assert.Equal(1, mcp.TotalWriteCalls);
        Assert.Equal(1, mcp.GetDocumentWriteCount("doc/7"));

        // Unhooked burst of parallel approvals on a fresh card -> still exactly one write.
        host.TokenExchange.BeforeIssue = null;
        var burstCtx = c with { SessionId = await host.CreateSessionAsync(c.DataToken, title: "Card Burst") };
        var (burstId, burstSha, _) = await RequestCardAsync(burstCtx, """{"targetRef":"doc/8","expectedVersion":"v1"}""", "req-burst");
        var burst = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ApproveAsync(burstCtx, burstId, burstSha)));
        try
        {
            Assert.Single(burst, r => r.StatusCode == HttpStatusCode.OK);
            Assert.All(burst.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        }
        finally
        {
            foreach (var r in burst) r.Dispose();
        }
        Assert.Equal(1, mcp.GetDocumentWriteCount("doc/8"));
    }

    // R-9, A-13a: Suspend lands while the token exchange is in progress -> card voided, ZERO enterprise writes.
    [Fact]
    public async Task A13a_SuspendDuringTokenExchange_VoidsCard_ZeroEnterpriseWrites()
    {
        var c = await StartAsync();
        await using var mcp = c.Mcp;
        await using var host = c.Host;
        var (decisionId, sha, _) = await RequestCardAsync(c, """{"targetRef":"doc/9","expectedVersion":"v1"}""", "req-susp");

        var suspended = 0;
        host.TokenExchange.BeforeIssue = async (_, _) =>
        {
            if (Interlocked.Exchange(ref suspended, 1) == 0)
            {
                using var susp = await host.SendAsync(HttpMethod.Post, $"/admin/v1/tenants/{Tenant}/accounts/{Account}/suspend", c.AdminToken, new { });
                Assert.Equal(HttpStatusCode.OK, susp.StatusCode);
            }
        };

        using (var resp = await ApproveAsync(c, decisionId, sha))
        using (var doc = await WorkerTestHost.ParseJsonAsync(resp))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            Assert.Equal("ACCOUNT_INACTIVE", doc.RootElement.GetProperty("errorCode").GetString());
        }

        Assert.Equal(1, Volatile.Read(ref suspended));
        Assert.Equal(0, mcp.TotalWriteCalls);
        Assert.Equal("voided", (await host.Store.GetDecisionByIdAsync(decisionId))!.Status);
        var audits = await host.Store.ListAuditLogsAsync(Tenant);
        Assert.Contains(audits, a => a.Action == "write.voided_before_dispatch" && a.DetailsJson.Contains(decisionId));
    }

    // R-2 §3, A-11: Missing required expectedVersion -> no card is created, model receives a self-heal error.
    [Fact]
    public async Task A11_MissingRequiredExpectedVersion_NoCard_SelfHealErrorToModel()
    {
        var c = await StartAsync();
        await using var mcp = c.Mcp;
        await using var host = c.Host;

        var step = 0;
        string? secondStepToolOutput = null;
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (Interlocked.Increment(ref step) == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("nv1", "mcp_update_doc", """{"targetRef":"doc/10"}""")], new CoreModelUsage(5, 5)));
            secondStepToolOutput = JsonSerializer.Serialize(req.Messages, CoreDigest.Json);
            return Task.FromResult(new CoreModelResponse("will-reread-version", [], new CoreModelUsage(5, 5)));
        });

        using (var sub = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{c.SessionId}/turns", c.DataToken, new { requestId = "req-nover", userText = "更新单据 10" }))
            Assert.Equal(HttpStatusCode.Accepted, sub.StatusCode);
        var frames = await host.ReadSseUntilAsync(c.DataToken, c.SessionId, 0, f => f.EventType == "turn.completed" || f.EventType == "turn.confirmationRequired");

        Assert.DoesNotContain(frames, f => f.EventType == "turn.confirmationRequired");
        Assert.Empty(await host.Store.ListDecisionsForSessionAsync(c.SessionId));
        Assert.NotNull(secondStepToolOutput);
        Assert.Contains("expectedVersion", secondStepToolOutput);
        Assert.Equal(0, mcp.TotalWriteCalls);
    }

    // R-2 §4, S-10, A-11: Re-issued card binds the NEW version inside the payload and recomputes its SHA-256.
    [Fact]
    public async Task A11_VersionConflictReissue_RebindsPayloadVersionAndHash()
    {
        var c = await StartAsync();
        await using var mcp = c.Mcp;
        await using var host = c.Host;
        mcp.SetDocumentVersion("doc/11", "v1");
        var (decisionId, sha, _) = await RequestCardAsync(c, """{"targetRef":"doc/11","expectedVersion":"v1","amount":7}""", "req-rebind");

        mcp.SetDocumentVersion("doc/11", "v5");
        string newId, newSha;
        using (var conflict = await ApproveAsync(c, decisionId, sha))
        using (var doc = await WorkerTestHost.ParseJsonAsync(conflict))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var card = doc.RootElement.GetProperty("reissuedDecision");
            newId = card.GetProperty("decisionId").GetString()!;
            newSha = card.GetProperty("payloadSha256").GetString()!;
            Assert.Equal("v5", card.GetProperty("expectedVersion").GetString());
        }

        var reissued = (await host.Store.GetDecisionByIdAsync(newId))!;
        var announced = await host.ReadSseUntilAsync(c.DataToken, c.SessionId, 0, f => f.EventType == "turn.confirmationRequired" && f.DataJson.Contains(newId, StringComparison.Ordinal));
        using (var evt = JsonDocument.Parse(announced[^1].DataJson))
            Assert.Equal(reissued.PayloadJson, evt.RootElement.GetProperty("payloadJson").GetString());
        Assert.NotEqual(sha, newSha);
        using (var payload = JsonDocument.Parse(reissued.PayloadJson))
        {
            Assert.Equal("v5", payload.RootElement.GetProperty("expectedVersion").GetString());
            Assert.Equal(7, payload.RootElement.GetProperty("amount").GetInt32());
        }
        Assert.Equal(CoreDigest.CanonicalJsonSha256(reissued.PayloadJson), reissued.PayloadSha256);

        using (var ok = await ApproveAsync(c, newId, newSha))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var executed = mcp.Calls.Last(x => x.Path == "/mcp/write-doc");
        Assert.Equal("v5", executed.ExpectedVersion);
        Assert.Contains("\"expectedVersion\":\"v5\"", executed.ArgumentsJson);
        Assert.Equal(1, mcp.GetDocumentWriteCount("doc/11"));
    }

    // R-2 §4: Enterprise VERSION_CONFLICT without a current version -> old card voided, NO card re-issued.
    [Fact]
    public async Task A11_VersionConflictWithoutCurrentVersion_StopsWithoutReissue()
    {
        var c = await StartAsync(toolName: "mcp_update_doc_nv", endpoint: "/mcp/write-doc-noversion");
        await using var mcp = c.Mcp;
        await using var host = c.Host;
        var (decisionId, sha, _) = await RequestCardAsync(c, """{"targetRef":"doc/12","expectedVersion":"v1"}""", "req-nv", toolName: "mcp_update_doc_nv");

        using (var conflict = await ApproveAsync(c, decisionId, sha))
        using (var doc = await WorkerTestHost.ParseJsonAsync(conflict))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("version_conflict", doc.RootElement.GetProperty("outcome").GetString());
            Assert.True(!doc.RootElement.TryGetProperty("reissuedDecision", out var r) || r.ValueKind == JsonValueKind.Null);
        }

        var decisions = await host.Store.ListDecisionsForSessionAsync(c.SessionId);
        Assert.Single(decisions);
        Assert.Equal("version_conflict", decisions[0].Status);
    }

    // R-9 §2, R-10, A-13a: Offboarding clears decisions' business payload, keeping redacted reconciliation fields.
    [Fact]
    public async Task A13a_Offboard_ClearsDecisionPayload_KeepsReconciliationFields()
    {
        var c = await StartAsync();
        await using var mcp = c.Mcp;
        await using var host = c.Host;
        var (decisionId, _, _) = await RequestCardAsync(c, """{"targetRef":"doc/13","expectedVersion":"v1","note":"OFFBOARD_BUSINESS_SECRET"}""", "req-off");
        var before = (await host.Store.GetDecisionByIdAsync(decisionId))!;
        Assert.Contains("OFFBOARD_BUSINESS_SECRET", before.PayloadJson);

        using (var off = await host.SendAsync(HttpMethod.Post, $"/admin/v1/tenants/{Tenant}/accounts/{Account}/offboard", c.AdminToken, new { }))
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);

        var after = (await host.Store.GetDecisionByIdAsync(decisionId))!;
        Assert.DoesNotContain("OFFBOARD_BUSINESS_SECRET", after.PayloadJson);
        Assert.Equal("{}", after.PayloadJson);
        Assert.Equal(before.ToolName, after.ToolName);
        Assert.Equal(before.TargetRef, after.TargetRef);
        Assert.Equal(before.IdempotencyKey, after.IdempotencyKey);
        Assert.Equal("voided", after.Status);
    }
}
