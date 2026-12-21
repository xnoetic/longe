using System.Net;
using Longe.Worker.Policy;

namespace Longe.Worker.Tests;

// A-14, S-1, S-3, R-1 §2, R-10.
// Tenant-scoped admin boundary (same employee ID "1001" across tenant-a and tenant-b) AND
// strict admin privacy boundary (admins cannot call /v1/... or read user session content, drafts, or personal memory).
public sealed class AdminTenantScopeAndPrivacyTests
{
    [Fact]
    public async Task A14_TenantAdminCannotAccessOtherTenantSameEmployeeId_AndCannotReadUserContentOrMemory()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "1001");
        await host.SeedAccountAsync("tenant-b", "1001");

        var userAToken = host.IssueDataToken("tenant-a", "client-a", "1001");
        var userBToken = host.IssueDataToken("tenant-b", "client-a", "1001");
        var adminAToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var platformOpsToken = host.IssueAdminToken(WorkerAdminKind.PlatformOps, "ops-root", null);

        // Seed sensitive user sessions, drafts, and personal memories for both tenants' employee 1001.
        var sessA = await host.CreateSessionAsync(userAToken, title: "TenantA Employee 1001 Confidential");
        using (var d = await host.SendAsync(HttpMethod.Put, $"/v1/sessions/{sessA}/draft", userAToken, new { text = "PRIVATE_DRAFT_TENANT_A" }))
            Assert.Equal(HttpStatusCode.OK, d.StatusCode);
        using (var m = await host.SendAsync(HttpMethod.Post, "/v1/memories", userAToken, new { content = "PRIVATE_MEMORY_TENANT_A" }))
            Assert.Equal(HttpStatusCode.Created, m.StatusCode);

        var sessB = await host.CreateSessionAsync(userBToken, title: "TenantB Employee 1001 Confidential");
        using (var m = await host.SendAsync(HttpMethod.Post, "/v1/memories", userBToken, new { content = "PRIVATE_MEMORY_TENANT_B" }))
            Assert.Equal(HttpStatusCode.Created, m.StatusCode);

        // (1) Tenant A admin CAN read Tenant A account metadata and sanitized audit ONLY (zero private content).
        using (var accA = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-a/accounts/1001", adminAToken))
        {
            Assert.Equal(HttpStatusCode.OK, accA.StatusCode);
            var raw = await accA.Content.ReadAsStringAsync();
            Assert.Contains("\"accountId\":\"1001\"", raw);
            Assert.DoesNotContain("PRIVATE_DRAFT_TENANT_A", raw);
            Assert.DoesNotContain("PRIVATE_MEMORY_TENANT_A", raw);
        }

        using (var auditA = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-a/audit", adminAToken))
        {
            Assert.Equal(HttpStatusCode.OK, auditA.StatusCode);
            var raw = await auditA.Content.ReadAsStringAsync();
            Assert.DoesNotContain("PRIVATE_DRAFT_TENANT_A", raw);
            Assert.DoesNotContain("PRIVATE_MEMORY_TENANT_A", raw);
        }

        // (2) Tenant A admin CANNOT read Tenant A user's session content, draft, or personal memory -> 403 ADMIN_PRIVACY_DENIED!
        using (var readSess = await host.SendAsync(HttpMethod.Get, $"/admin/v1/tenants/tenant-a/sessions/{sessA}", adminAToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(readSess))
        {
            Assert.Equal(HttpStatusCode.Forbidden, readSess.StatusCode);
            Assert.Equal("ADMIN_PRIVACY_DENIED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        using (var readDraft = await host.SendAsync(HttpMethod.Get, $"/admin/v1/tenants/tenant-a/sessions/{sessA}/draft", adminAToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(readDraft))
        {
            Assert.Equal(HttpStatusCode.Forbidden, readDraft.StatusCode);
            Assert.Equal("ADMIN_PRIVACY_DENIED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        using (var readMem = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-a/accounts/1001/memories", adminAToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(readMem))
        {
            Assert.Equal(HttpStatusCode.Forbidden, readMem.StatusCode);
            Assert.Equal("ADMIN_PRIVACY_DENIED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Even PlatformOps CANNOT read user session content or personal memory (R-10)!
        using (var opsSess = await host.SendAsync(HttpMethod.Get, $"/admin/v1/tenants/tenant-a/sessions/{sessA}", platformOpsToken))
            Assert.Equal(HttpStatusCode.Forbidden, opsSess.StatusCode);
        using (var opsMem = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-a/accounts/1001/memories", platformOpsToken))
            Assert.Equal(HttpStatusCode.Forbidden, opsMem.StatusCode);

        // (3) Admin token CANNOT call data-plane `/v1/...` endpoints -> 403 ADMIN_TOKEN_ON_DATA_PLANE!
        using (var dpSessions = await host.SendAsync(HttpMethod.Get, "/v1/sessions", adminAToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(dpSessions))
        {
            Assert.Equal(HttpStatusCode.Forbidden, dpSessions.StatusCode);
            Assert.Equal("ADMIN_TOKEN_ON_DATA_PLANE", doc.RootElement.GetProperty("errorCode").GetString());
        }

        using (var dpSession = await host.SendAsync(HttpMethod.Get, $"/v1/sessions/{sessA}", adminAToken))
            Assert.Equal(HttpStatusCode.Forbidden, dpSession.StatusCode);

        using (var dpMem = await host.SendAsync(HttpMethod.Get, "/v1/memories", adminAToken))
            Assert.Equal(HttpStatusCode.Forbidden, dpMem.StatusCode);

        // (4) Tenant A admin CANNOT read or mutate Tenant B's same employee ID 1001 or Tenant B's policies/audit -> 404 NOT_FOUND!
        using (var crossAcc = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-b/accounts/1001", adminAToken))
            Assert.Equal(HttpStatusCode.NotFound, crossAcc.StatusCode);

        using (var crossPolicy = await host.SendAsync(
            HttpMethod.Put,
            "/admin/v1/tenants/tenant-b/policies/cross-client-session-read",
            adminAToken,
            new { enabled = true }))
            Assert.Equal(HttpStatusCode.NotFound, crossPolicy.StatusCode);

        using (var crossAudit = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-b/audit", adminAToken))
            Assert.Equal(HttpStatusCode.NotFound, crossAudit.StatusCode);

        // Verify Tenant B state remained completely unchanged (zero mutation)!
        var tenantB = await host.Store.GetTenantAsync("tenant-b");
        Assert.NotNull(tenantB);
        Assert.False(tenantB!.CrossClientSessionRead);
        var stillExists = await host.Store.GetSessionByIdAsync(sessB);
        Assert.NotNull(stillExists);
    }
}
