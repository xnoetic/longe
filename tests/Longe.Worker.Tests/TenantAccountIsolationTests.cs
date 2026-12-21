using System.Net;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Storage;
using Microsoft.Data.Sqlite;

namespace Longe.Worker.Tests;

// A-1, S-1, R-1, R-2, D-88.
// Multi-account and multi-tenant isolation, non-blocking concurrent turns, SQLite hash-chain verification,
// and data-plane operation whitelist enforcement.
public sealed class TenantAccountIsolationTests
{
    [Fact]
    public async Task A1_ConcurrentAccountsStayIsolatedAndNonBlocking_HashChainVerified()
    {
        var jiaGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jiaToolEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var slowProvider = new DelegateToolProvider(
            "corp-slow",
            [
                new ToolDescriptor("corp_slow_lookup", "Slow lookup", false, SensitivityLevel.Internal, null, false)
            ],
            async (req, _, ct) =>
            {
                jiaToolEntered.TrySetResult();
                await jiaGate.Task.WaitAsync(ct);
                return new RawToolInvocationOutput(true, "jia-slow-result", "internal");
            });

        await using var host = await WorkerTestHost.StartAsync(toolProviders: [slowProvider]);
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        await host.SeedAccountAsync("tenant-a", "emp-yi");
        await host.SeedAccountAsync("tenant-b", "emp-jia");

        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var yiToken = host.IssueDataToken("tenant-a", "client-a", "emp-yi");
        var tenantBJiaToken = host.IssueDataToken("tenant-b", "client-a", "emp-jia");

        var jiaSession = await host.CreateSessionAsync(jiaToken, title: "Jia Q4 Payroll Plan");
        var yiSession = await host.CreateSessionAsync(yiToken, title: "Yi Travel Notes");

        // Save distinct drafts for Jia and Yi.
        using (var d1 = await host.SendAsync(HttpMethod.Put, $"/v1/sessions/{jiaSession}/draft", jiaToken, new { text = "jia-secret-draft" }))
            Assert.Equal(HttpStatusCode.OK, d1.StatusCode);
        using (var d2 = await host.SendAsync(HttpMethod.Put, $"/v1/sessions/{yiSession}/draft", yiToken, new { text = "yi-private-draft" }))
            Assert.Equal(HttpStatusCode.OK, d2.StatusCode);

        // Configure model: Jia invokes slow enterprise tool; Yi responds immediately.
        host.ModelClient.SetHandler(async (req, onDelta, ct) =>
        {
            if (req.SessionId == jiaSession && !req.Messages.Any(m => m.Role == "tool"))
            {
                return new CoreModelResponse(
                    string.Empty,
                    [new CoreToolCall("c-slow-1", "corp_slow_lookup", "{}")],
                    new CoreModelUsage(12, 8));
            }

            var text = req.SessionId == jiaSession ? "jia-final-answer" : "yi-fast-answer";
            await onDelta(text, ct);
            return new CoreModelResponse(text, [], new CoreModelUsage(15, 10));
        });

        // Start Jia's slow turn and wait until it enters the blocked enterprise tool.
        using (var submitJia = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{jiaSession}/turns",
            jiaToken,
            new { requestId = "req-jia-1", userText = "核对甲的慢速任务" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, submitJia.StatusCode);
        }
        await jiaToolEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While Jia's turn is blocked in the slow tool, Yi submits and completes a full streaming turn!
        using (var submitYi = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{yiSession}/turns",
            yiToken,
            new { requestId = "req-yi-1", userText = "乙的即时问题", modelAlias = "standard-cloud" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, submitYi.StatusCode);
        }

        var yiFrames = await host.ReadSseUntilAsync(yiToken, yiSession, afterSeq: 0, f => f.EventType == "turn.completed");
        Assert.Contains(yiFrames, f => f.EventType == "turn.delta" && f.DataJson.Contains("yi-fast-answer"));
        Assert.Contains(yiFrames, f => f.EventType == "turn.completed");

        // Now release Jia's slow tool gate and wait for Jia to complete.
        jiaGate.TrySetResult();
        var jiaFrames = await host.ReadSseUntilAsync(jiaToken, jiaSession, afterSeq: 0, f => f.EventType == "turn.completed");
        Assert.Contains(jiaFrames, f => f.EventType == "turn.completed" && f.DataJson.Contains("jia-final-answer"));

        // Verify strict list & search isolation between Jia, Yi, and tenant-b's emp-jia.
        using (var yiListResp = await host.SendAsync(HttpMethod.Get, "/v1/sessions", yiToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(yiListResp))
        {
            Assert.Equal(HttpStatusCode.OK, yiListResp.StatusCode);
            var ids = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("sessionId").GetString()!).ToArray();
            Assert.Equal(new[] { yiSession }, ids);
        }

        using (var yiSearchResp = await host.SendAsync(HttpMethod.Get, "/v1/sessions/search?q=jia-secret-draft", yiToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(yiSearchResp))
        {
            Assert.Equal(HttpStatusCode.OK, yiSearchResp.StatusCode);
            Assert.Empty(doc.RootElement.EnumerateArray());
        }

        // Cross-tenant access with same employee ID -> 404 identical to nonexistent session (zero existence leak).
        using var crossTenantReal = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{jiaSession}", tenantBJiaToken);
        using var crossTenantBogus = await host.SendAsync(HttpMethod.Get, "/v1/sessions/ses_does_not_exist", tenantBJiaToken);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantReal.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantBogus.StatusCode);
        Assert.Equal(
            await crossTenantBogus.Content.ReadAsStringAsync(),
            await crossTenantReal.Content.ReadAsStringAsync());

        // Verify SQLite hash chain integrity on both sessions, then verify tamper detection.
        await host.Store.VerifySessionHashChainAsync(jiaSession);
        await host.Store.VerifySessionHashChainAsync(yiSession);

        await using (var conn = new SqliteConnection($"Data Source={host.SqliteDbPath}"))
        {
            await conn.OpenAsync();
            await using var tamper = conn.CreateCommand();
            tamper.CommandText = "UPDATE session_entries SET entry_hash = 'tampered' WHERE session_id = $sid AND seq = 1";
            tamper.Parameters.AddWithValue("$sid", yiSession);
            await tamper.ExecuteNonQueryAsync();
        }

        var ex = await Assert.ThrowsAsync<AgentCoreException>(() => host.Store.VerifySessionHashChainAsync(yiSession));
        Assert.Equal("HISTORY_BROKEN", ex.Code);
    }

    [Fact]
    public async Task A1_DataPlaneWhitelistDeniesAdminAndDesktopHostOperations_AndStaleGenerationRejected()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 2);

        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 2);
        var staleGenToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 1);

        // Ordinary data-plane token cannot invoke desktop-host-only, provider/secret edit, or admin-plane ops (A-1, R-1 §5).
        using (var r1 = await host.SendAsync(HttpMethod.Post, "/v1/desktop/directory-grant", jiaToken))
            Assert.Equal(HttpStatusCode.Forbidden, r1.StatusCode);
        using (var r2 = await host.SendAsync(HttpMethod.Put, "/v1/providers", jiaToken))
            Assert.Equal(HttpStatusCode.Forbidden, r2.StatusCode);
        using (var r3 = await host.SendAsync(HttpMethod.Put, "/v1/secrets", jiaToken))
            Assert.Equal(HttpStatusCode.Forbidden, r3.StatusCode);
        using (var r4 = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/cross-client-session-read", jiaToken, new { enabled = true }))
            Assert.Equal(HttpStatusCode.Forbidden, r4.StatusCode);

        // Stale AuthGeneration token is unconditionally rejected (R-1 §1, R-9).
        using (var stale = await host.SendAsync(HttpMethod.Get, "/v1/sessions", staleGenToken))
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);

        // Unauthenticated request is rejected.
        using (var unauth = await host.SendAsync(HttpMethod.Get, "/v1/sessions", null))
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
    }
}
