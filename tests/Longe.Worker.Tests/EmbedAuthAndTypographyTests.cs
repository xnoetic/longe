using System.Net;
using System.Text.RegularExpressions;
using Longe.Worker.Policy;

namespace Longe.Worker.Tests;

// F-5, S-14, R-1, R-9, A-18, DESIGN.md.
// Backend acceptance tests for cross-site cookieless embed authentication, strict CSP frame-ancestors,
// URL `?ticket=` rejection, atomic one-time `jti` replay protection, zero Set-Cookie headers,
// and static DESIGN.md typography compliance on `workbench.css`.
public sealed class EmbedAuthAndTypographyTests
{
    [Fact]
    public async Task A18_EmbedExchangeOriginWhitelist_OneTimeJtiReplayRejected_ZeroCookies_AndStrictCsp()
    {
        await using var host = await WorkerTestHost.StartAsync(embedSessionLifetime: TimeSpan.FromMinutes(2));
        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 1);

        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        const string allowedOrigin = "https://hr.enterprise.example";
        const string evilOrigin = "https://evil.unlisted.example";

        // 1. Wildcard origin in admin whitelist MUST be rejected!
        using (var wildResp = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/embed-origins", adminToken, new
        {
            origins = new[] { "*" }
        })) Assert.Equal(HttpStatusCode.BadRequest, wildResp.StatusCode);

        // Configure valid tenant embed origin whitelist.
        using (var setOrig = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/embed-origins", adminToken, new
        {
            origins = new[] { allowedOrigin }
        })) Assert.Equal(HttpStatusCode.OK, setOrig.StatusCode);

        // 2. Unlisted origin ticket exchange -> 403 EMBED_ORIGIN_DENIED!
        var evilTicket = host.Tokens.IssueEmbedTicket("tenant-a", "client-web", "emp-jia", authGeneration: 1, hostOrigin: evilOrigin);
        using (var evilEx = await host.SendAsync(HttpMethod.Post, "/v1/embed/exchange", null, new
        {
            ticket = evilTicket,
            hostOrigin = evilOrigin
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(evilEx))
        {
            Assert.Equal(HttpStatusCode.Forbidden, evilEx.StatusCode);
            Assert.Equal("EMBED_ORIGIN_DENIED", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.False(evilEx.Headers.Contains("Set-Cookie"));
        }

        // 3. Valid whitelisted origin ticket -> 200 OK, memory-only Bearer token, ZERO Set-Cookie!
        var goodTicket = host.Tokens.IssueEmbedTicket("tenant-a", "client-web", "emp-jia", authGeneration: 1, hostOrigin: allowedOrigin);
        string bearer;
        using (var goodEx = await host.SendAsync(HttpMethod.Post, "/v1/embed/exchange", null, new
        {
            ticket = goodTicket,
            hostOrigin = allowedOrigin
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(goodEx))
        {
            Assert.Equal(HttpStatusCode.OK, goodEx.StatusCode);
            Assert.False(goodEx.Headers.Contains("Set-Cookie"));
            Assert.Equal("no-store", goodEx.Headers.CacheControl?.ToString());
            bearer = doc.RootElement.GetProperty("accessToken").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(bearer));
            Assert.Equal("emp-jia", doc.RootElement.GetProperty("principal").GetProperty("accountId").GetString());
        }

        // Exchanged Bearer token accesses data-plane cleanly!
        using (var sessionsResp = await host.SendAsync(HttpMethod.Get, "/v1/sessions", bearer))
            Assert.Equal(HttpStatusCode.OK, sessionsResp.StatusCode);

        // 4. Atomic one-time `jti` consumption: replaying the exact same ticket -> 401 TICKET_ALREADY_USED!
        using (var replayResp = await host.SendAsync(HttpMethod.Post, "/v1/embed/exchange", null, new
        {
            ticket = goodTicket,
            hostOrigin = allowedOrigin
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(replayResp))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, replayResp.StatusCode);
            Assert.Equal("TICKET_ALREADY_USED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // 5. Expired embed ticket (> 60s clock advance) -> 401 TOKEN_EXPIRED!
        var expiringTicket = host.Tokens.IssueEmbedTicket("tenant-a", "client-web", "emp-jia", authGeneration: 1, hostOrigin: allowedOrigin, lifetime: TimeSpan.FromSeconds(30));
        host.Clock.Advance(TimeSpan.FromSeconds(45));
        using (var expResp = await host.SendAsync(HttpMethod.Post, "/v1/embed/exchange", null, new
        {
            ticket = expiringTicket,
            hostOrigin = allowedOrigin
        })) Assert.Equal(HttpStatusCode.Unauthorized, expResp.StatusCode);

        // 6. `?ticket=` or `?token=` in `/workbench/` URL -> 400 TICKET_IN_URL_FORBIDDEN!
        foreach (var badUrl in new[] { "/workbench/?ticket=abc", "/workbench/index.html?token=xyz", "/workbench/embed-config?ticket=123" })
        {
            using var resp = await host.Client.GetAsync(badUrl);
            using var doc = await WorkerTestHost.ParseJsonAsync(resp);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Equal("TICKET_IN_URL_FORBIDDEN", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // 7. `/workbench/?tenantId=tenant-a` returns HTML with strict CSP (`frame-ancestors 'self' https://hr.enterprise.example`),
        //    `Referrer-Policy: no-referrer`, and ZERO Set-Cookie headers!
        using (var pageResp = await host.Client.GetAsync("/workbench/?tenantId=tenant-a"))
        {
            Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
            Assert.False(pageResp.Headers.Contains("Set-Cookie"));
            Assert.True(pageResp.Headers.TryGetValues("Content-Security-Policy", out var cspVals));
            var csp = string.Join("; ", cspVals);
            Assert.Contains("default-src 'self'", csp);
            Assert.Contains("script-src 'self'", csp);
            Assert.Contains("style-src 'self'", csp);
            Assert.Contains($"frame-ancestors 'self' {allowedOrigin}", csp);
            Assert.DoesNotContain(evilOrigin, csp);
            Assert.DoesNotContain("*", csp);
            var html = await pageResp.Content.ReadAsStringAsync();
            Assert.Contains("workbench.css", html);
            Assert.Contains("workbench.js", html);
        }

        // 8. Static assets served with zero cookies.
        using (var cssResp = await host.Client.GetAsync("/workbench/workbench.css"))
        {
            Assert.Equal(HttpStatusCode.OK, cssResp.StatusCode);
            Assert.False(cssResp.Headers.Contains("Set-Cookie"));
        }
        using (var jsResp = await host.Client.GetAsync("/workbench/workbench.js"))
        {
            Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
            Assert.False(jsResp.Headers.Contains("Set-Cookie"));
            var js = await jsResp.Content.ReadAsStringAsync();
            var codeOnly = Regex.Replace(js, @"//[^\n]*|/\*[\s\S]*?\*/", string.Empty);
            Assert.DoesNotContain("document.cookie", codeOnly);
            Assert.DoesNotContain("localStorage", codeOnly);
            Assert.DoesNotContain("sessionStorage", codeOnly);
        }
    }

    [Fact]
    public void WorkbenchCss_SatisfiesDesignMdTypographyInvariants()
    {
        var cssPath = WorkerApplication.ResolveWorkbenchAssetPath("workbench.css");
        Assert.NotNull(cssPath);
        var css = File.ReadAllText(cssPath!);

        // Must declare all canonical DESIGN.md tokens & root typography properties.
        foreach (var token in new[]
        {
            "--font-sans:", "--font-mono:", "--font-serif:",
            "--text-xs: 0.75rem", "--text-sm: 0.8125rem", "--text-base: 0.875rem",
            "--text-md: 1rem", "--text-lg: 1.125rem", "--text-xl: 1.5rem",
            "--weight-regular: 400", "--weight-medium: 500", "--weight-semibold: 600",
            "--leading-tight: 1.35", "--leading-ui: 1.55", "--leading-reading: 1.7",
            "font-size: 16px", "font-family: var(--font-sans)", "line-height: var(--leading-ui)",
            "[data-theme=\"dark\"]"
        })
        {
            Assert.Contains(token, css);
        }

        // Strictly forbid @font-face and negative letter-spacing!
        Assert.DoesNotContain("@font-face", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex(@"letter-spacing\s*:\s*-", RegexOptions.IgnoreCase), css);
    }
}
