using System.Net;
using Longe.Agent.Core;
using Longe.Worker.Policy;

namespace Longe.Worker.Tests;

// A-5, S-5, R-1 §4, R-3 §1, D-90 Q2.
// Personal memory is strictly partitioned by (TenantId, ClientAppId, AccountId) — NEVER shared across
// accounts AND NEVER shared across client apps even when `crossClientSessionRead == true`!
public sealed class PersonalMemoryClientIsolationTests
{
    [Fact]
    public async Task A5_PersonalMemoryNeverCrossesAccountsOrClientsEvenWhenCrossClientSessionReadIsEnabled()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        await host.SeedAccountAsync("tenant-a", "emp-yi");

        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaClientA = host.IssueDataToken("tenant-a", "client-a", "emp-jia");
        var jiaClientB = host.IssueDataToken("tenant-a", "client-b", "emp-jia");
        var yiClientA = host.IssueDataToken("tenant-a", "client-a", "emp-yi");

        // Admin explicitly turns ON crossClientSessionRead!
        using (var toggleOn = await host.SendAsync(
            HttpMethod.Put,
            "/admin/v1/tenants/tenant-a/policies/cross-client-session-read",
            adminToken,
            new { enabled = true }))
            Assert.Equal(HttpStatusCode.OK, toggleOn.StatusCode);

        // Jia creates a session on Client A and auto-saves + manually saves personal memories.
        var sessionA = await host.CreateSessionAsync(jiaClientA, title: "Client A HR Session");
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (req.SessionId == sessionA && !req.Messages.Any(m => m.Role == "tool"))
            {
                return Task.FromResult(new CoreModelResponse(
                    string.Empty,
                    [new CoreToolCall("m1", "save_memory", WorkerTestHost.SaveMemoryArgs(req, "CLIENT_A_ONLY_PREFERENCE_ALPHA"))],
                    new CoreModelUsage(10, 5)));
            }
            return Task.FromResult(new CoreModelResponse("CLIENT_A_SESSION_CONTENT_BETA", [], new CoreModelUsage(10, 5)));
        });

        using (var t1 = await host.SendAsync(
            HttpMethod.Post,
            $"/v1/sessions/{sessionA}/turns",
            jiaClientA,
            new { requestId = "req-a5-1", userText = "记住 CLIENT_A_ONLY_PREFERENCE_ALPHA" }))
            Assert.Equal(HttpStatusCode.Accepted, t1.StatusCode);
        await host.ReadSseUntilAsync(jiaClientA, sessionA, 0, f => f.EventType == "turn.completed");

        string memAId;
        using (var listA = await host.SendAsync(HttpMethod.Get, "/v1/memories", jiaClientA))
        using (var doc = await WorkerTestHost.ParseJsonAsync(listA))
        {
            var item = Assert.Single(doc.RootElement.EnumerateArray());
            memAId = item.GetProperty("memoryId").GetString()!;
        }

        // Verify Client B CAN read Client A's session (confirming crossClientSessionRead is truly ON),
        // yet Client B's personal memory list is EMPTY and direct memory patch/delete is DENIED!
        using (var sessionReadFromB = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessionA}", jiaClientB))
            Assert.Equal(HttpStatusCode.OK, sessionReadFromB.StatusCode);

        using (var memListB = await host.SendAsync(HttpMethod.Get, "/v1/memories", jiaClientB))
        using (var doc = await WorkerTestHost.ParseJsonAsync(memListB))
            Assert.Empty(doc.RootElement.EnumerateArray());

        using (var patchFromB = await host.SendAsync(HttpMethod.Patch, $"/v1/memories/{memAId}", jiaClientB, new { content = "tamper" }))
            Assert.Equal(HttpStatusCode.NotFound, patchFromB.StatusCode);

        // Account Yi on Client A also sees EMPTY personal memory list.
        using (var memListYi = await host.SendAsync(HttpMethod.Get, "/v1/memories", yiClientA))
        using (var doc = await WorkerTestHost.ParseJsonAsync(memListYi))
            Assert.Empty(doc.RootElement.EnumerateArray());

        // New sessions for Jia on Client B AND Yi on Client A must have ZERO Client A memories & ZERO Client A session text!
        host.ModelClient.ClearCaptured();
        var sessionB = await host.CreateSessionAsync(jiaClientB, title: "Client B Fresh");
        var sessionYi = await host.CreateSessionAsync(yiClientA, title: "Yi Fresh");

        using (var tb = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionB}/turns", jiaClientB, new { requestId = "req-b", userText = "你好 B" }))
            Assert.Equal(HttpStatusCode.Accepted, tb.StatusCode);
        await host.ReadSseUntilAsync(jiaClientB, sessionB, 0, f => f.EventType == "turn.completed");

        using (var ty = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionYi}/turns", yiClientA, new { requestId = "req-y", userText = "你好 乙" }))
            Assert.Equal(HttpStatusCode.Accepted, ty.StatusCode);
        await host.ReadSseUntilAsync(yiClientA, sessionYi, 0, f => f.EventType == "turn.completed");

        Assert.Equal(2, host.ModelClient.CapturedRequests.Count);
        foreach (var req in host.ModelClient.CapturedRequests)
        {
            Assert.DoesNotContain("CLIENT_A_ONLY_PREFERENCE_ALPHA", req.SystemPrompt);
            Assert.DoesNotContain("CLIENT_A_SESSION_CONTENT_BETA", req.SystemPrompt);
            Assert.All(req.Messages, m => Assert.DoesNotContain("CLIENT_A_SESSION_CONTENT_BETA", m.Content));
        }
    }
}
