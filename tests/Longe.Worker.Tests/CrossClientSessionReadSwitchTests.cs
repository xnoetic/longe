using System.Net;
using System.Text;
using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

// A-3, S-3, R-1, R-4, D-90 Q2.
// Cross-account zero-existence-leak denial (sessionId, draftVersion, decisionId) AND
// controlled same-account cross-client read-only switch (OFF -> invisible, ON -> read-only with originClientAppId,
// all mutations 403 CROSS_CLIENT_READ_ONLY, OFF again -> immediately denied on next read).
public sealed class CrossClientSessionReadSwitchTests
{
    [Fact]
    public async Task A3_CrossAccountAccessToSessionDraftDecisionAndEventsDeniedWithZeroExistenceLeak()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        await host.SeedAccountAsync("tenant-a", "emp-yi");

        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var yiToken = host.IssueDataToken("tenant-a", "client-a", "emp-yi");

        var jiaSession = await host.CreateSessionAsync(jiaToken, title: "Jia Private Session");
        using (var d = await host.SendAsync(HttpMethod.Put, $"/v1/sessions/{jiaSession}/draft", jiaToken, new { text = "secret draft" }))
            Assert.Equal(HttpStatusCode.OK, d.StatusCode);

        // Seed a real pending confirmation decision owned by Jia.
        var decisionId = "dec_jia_real_1";
        await host.Store.SaveDecisionAsync(new WorkerDecisionRecord(
            DecisionId: decisionId,
            SessionId: jiaSession,
            TenantId: "tenant-a",
            OriginClientAppId: "client-a",
            AccountId: "emp-jia",
            ToolName: "erp_write",
            TargetRef: "order/1",
            ExpectedVersion: "v1",
            PayloadJson: """{"id":"1"}""",
            PayloadSha256: CoreDigest.CanonicalJsonSha256("""{"id":"1"}"""),
            IdempotencyKey: "ik-1",
            Status: "pending",
            CreatedAtUtc: host.Clock.GetUtcNow()));

        // Baseline 404 body for a non-existent session.
        using var baselineResp = await host.SendAsync(HttpMethod.Get, "/v1/sessions/ses_nonexistent", yiToken);
        var baselineBody = await baselineResp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, baselineResp.StatusCode);

        // Yi tries snapshot, SSE events, fork, draft save, and decision approval using Jia's REAL IDs -> ALL 404 with zero leak!
        using (var rGet = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{jiaSession}", yiToken))
        {
            Assert.Equal(HttpStatusCode.NotFound, rGet.StatusCode);
            Assert.Equal(baselineBody, await rGet.Content.ReadAsStringAsync());
        }
        using (var rSse = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{jiaSession}/events?afterSeq=0", yiToken))
            Assert.Equal(HttpStatusCode.NotFound, rSse.StatusCode);
        using (var rFork = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{jiaSession}/fork", yiToken, new { }))
            Assert.Equal(HttpStatusCode.NotFound, rFork.StatusCode);
        using (var rDraft = await host.SendAsync(HttpMethod.Put, $"/v1/sessions/{jiaSession}/draft", yiToken, new { text = "hijack", expectedDraftVersion = 1 }))
            Assert.Equal(HttpStatusCode.NotFound, rDraft.StatusCode);
        using (var rDec = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{jiaSession}/decisions/{decisionId}",
            yiToken,
            new { approved = true, payloadSha256 = CoreDigest.CanonicalJsonSha256("""{"id":"1"}""") }))
        {
            Assert.Equal(HttpStatusCode.NotFound, rDec.StatusCode);
        }

        // Jia's decision remains untouched in pending state.
        var stillPending = await host.Store.GetDecisionByIdAsync(decisionId);
        Assert.Equal("pending", stillPending!.Status);
    }

    [Fact]
    public async Task A3_CrossClientSessionReadSwitch_OffInvisible_OnReadOnlyAllWrites403_OffImmediatelyDenies()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");

        var clientAToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var clientBToken = host.IssueDataToken("tenant-a", "client-b", "emp-jia");
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");

        // Create session, draft, attachment, turn, and pending decision on Client A.
        var sessionA = await host.CreateSessionAsync(clientAToken, title: "HR Offer Review Alpha");
        using (var draft = await host.SendAsync(HttpMethod.Put, $"/v1/sessions/{sessionA}/draft", clientAToken, new { text = "draft on client A" }))
            Assert.Equal(HttpStatusCode.OK, draft.StatusCode);

        string attId;
        using (var attResp = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionA}/attachments",
            clientAToken,
            new { fileName = "note.txt", contentType = "text/plain", contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("hello")), sensitivityLevel = "internal" }))
        using (var attDoc = await WorkerTestHost.ParseJsonAsync(attResp))
        {
            Assert.Equal(HttpStatusCode.Created, attResp.StatusCode);
            attId = attDoc.RootElement.GetProperty("attachmentId").GetString()!;
        }

        using (var turnResp = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionA}/turns",
            clientAToken,
            new { requestId = "req-a3-1", userText = "ClientA unique keyword ZEBRA99" }))
            Assert.Equal(HttpStatusCode.Accepted, turnResp.StatusCode);
        await host.ReadSseUntilAsync(clientAToken, sessionA, 0, f => f.EventType == "turn.completed");

        var decisionId = "dec_client_a_1";
        await host.Store.SaveDecisionAsync(new WorkerDecisionRecord(
            decisionId, sessionA, "tenant-a", "client-a", "emp-jia",
            "hr_write", "offer/1", "v1", """{"ok":true}""",
            CoreDigest.CanonicalJsonSha256("""{"ok":true}"""), "ik-a", "pending", host.Clock.GetUtcNow()));

        // (1) Default crossClientSessionRead == false -> Client B sees NOTHING (list/search empty, read/export 404).
        using (var listOff = await host.SendAsync(HttpMethod.Get, "/v1/sessions", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(listOff))
            Assert.Empty(doc.RootElement.EnumerateArray());

        using (var searchOff = await host.SendAsync(HttpMethod.Get, "/v1/sessions/search?q=ZEBRA99", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(searchOff))
            Assert.Empty(doc.RootElement.EnumerateArray());

        using (var readOff = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionA}", clientBToken))
            Assert.Equal(HttpStatusCode.NotFound, readOff.StatusCode);

        using (var exportOff = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionA}/export", clientBToken))
            Assert.Equal(HttpStatusCode.NotFound, exportOff.StatusCode);

        // (2) Admin enables crossClientSessionRead == true.
        using (var toggleOn = await host.SendAsync(
            HttpMethod.Put,
            "/admin/v1/tenants/tenant-a/policies/cross-client-session-read",
            adminToken,
            new { enabled = true }))
        {
            Assert.Equal(HttpStatusCode.OK, toggleOn.StatusCode);
        }

        // Client B can now list, search, read, and export with originClientAppId="client-a" & readOnlyCrossClient=true!
        using (var listOn = await host.SendAsync(HttpMethod.Get, "/v1/sessions", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(listOn))
        {
            Assert.Equal(HttpStatusCode.OK, listOn.StatusCode);
            var item = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal(sessionA, item.GetProperty("sessionId").GetString());
            Assert.Equal("client-a", item.GetProperty("originClientAppId").GetString());
            Assert.True(item.GetProperty("readOnlyCrossClient").GetBoolean());
        }

        using (var searchOn = await host.SendAsync(HttpMethod.Get, "/v1/sessions/search?q=ZEBRA99", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(searchOn))
        {
            var item = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal("client-a", item.GetProperty("originClientAppId").GetString());
            Assert.True(item.GetProperty("readOnlyCrossClient").GetBoolean());
        }

        using (var readOn = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionA}", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(readOn))
        {
            Assert.Equal(HttpStatusCode.OK, readOn.StatusCode);
            var sess = doc.RootElement.GetProperty("session");
            Assert.Equal("client-a", sess.GetProperty("originClientAppId").GetString());
            Assert.True(sess.GetProperty("readOnlyCrossClient").GetBoolean());
        }

        using (var exportOn = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionA}/export", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(exportOn))
        {
            Assert.Equal(HttpStatusCode.OK, exportOn.StatusCode);
            Assert.True(doc.RootElement.GetProperty("session").GetProperty("readOnlyCrossClient").GetBoolean());
        }

        // ALL write/mutation operations from Client B on Client A's session MUST return 403 CROSS_CLIENT_READ_ONLY!
        var mutationCalls = new Func<Task<HttpResponseMessage>>[]
        {
            () => host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionA}/turns", clientBToken, new { requestId = "r-b1", userText = "continue from B" }),
            () => host.SendAsync(HttpMethod.Put, $"/v1/sessions/{sessionA}/draft", clientBToken, new { text = "overwrite from B" }),
            () => host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionA}/attachments", clientBToken, new { fileName = "x.txt", contentType = "text/plain", contentBase64 = "YQ==" }),
            () => host.SendAsync(HttpMethod.Delete, $"/v1/sessions/{sessionA}/attachments/{attId}", clientBToken),
            () => host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionA}/fork", clientBToken, new { }),
            () => host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionA}/stop", clientBToken),
            () => host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionA}/decisions/{decisionId}", clientBToken, new { approved = true, payloadSha256 = CoreDigest.CanonicalJsonSha256("""{"ok":true}""") }),
            () => host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionA}/cold-review", clientBToken, new { reviewerModelAlias = "internal-default" })
        };

        foreach (var call in mutationCalls)
        {
            using var resp = await call();
            using var doc = await WorkerTestHost.ParseJsonAsync(resp);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Equal("CROSS_CLIENT_READ_ONLY", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // (3) Admin toggles crossClientSessionRead back to false -> IMMEDIATE denial on next read/list/search/export (R-4)!
        using (var toggleOff = await host.SendAsync(
            HttpMethod.Put,
            "/admin/v1/tenants/tenant-a/policies/cross-client-session-read",
            adminToken,
            new { enabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, toggleOff.StatusCode);
        }

        using (var listAfterOff = await host.SendAsync(HttpMethod.Get, "/v1/sessions", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(listAfterOff))
            Assert.Empty(doc.RootElement.EnumerateArray());

        using (var searchAfterOff = await host.SendAsync(HttpMethod.Get, "/v1/sessions/search?q=ZEBRA99", clientBToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(searchAfterOff))
            Assert.Empty(doc.RootElement.EnumerateArray());

        using (var readAfterOff = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionA}", clientBToken))
            Assert.Equal(HttpStatusCode.NotFound, readAfterOff.StatusCode);

        using (var exportAfterOff = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionA}/export", clientBToken))
            Assert.Equal(HttpStatusCode.NotFound, exportAfterOff.StatusCode);
    }
}
