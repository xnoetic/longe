using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.Mcp;
using Longe.Worker.Policy;
using Longe.Worker.Secrets;
using Longe.Worker.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Longe.Worker.Tests;

// F-5, D-88, D-90 Q5 Option A, R-4 §2, R-7, R-8, R-9, R-11, R-12, S-11, S-13, A-13b, A-17.
// Acceptance tests for:
// - PersonalMcpIpPolicy IPv4/IPv6/IPv4-mapped-IPv6 permanently forbidden vs private exception rules.
// - A-17: stdio rejected, 3xx redirect blocked, default private block, admin (domain, port, cidr) exception
//         (permanently rejecting loopback/link-local/cloud-metadata exceptions), DNS Rebinding intercepted AT CONNECT TIME
//         via real SocketsHttpHandler.ConnectCallback, admin kill-switch immediately aborts in-flight call,
//         BYOK pinned to Public + per-account rate limit + high-sensitivity data blocks BOTH BYOK & Personal MCP
//         in same turn AND subsequent turns!
// - A-13b: Permanent offboarding destroys personal BYOK keys, personal MCP configs/secrets, and stops routines
//          so subsequent scheduled ticks do 0 enterprise reads & 0 model calls!
public sealed class PersonalMcpAndByokTests
{
    internal sealed class ScriptedDnsResolver : IDnsResolver
    {
        public Dictionary<string, IPAddress[]> Map { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct = default)
        {
            if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
                return Task.FromResult<IPAddress[]>([literal]);
            if (Map.TryGetValue(host, out var addrs))
                return Task.FromResult(addrs);
            return Task.FromResult<IPAddress[]>([]);
        }
    }

    internal sealed class LoopbackRedirectSocketConnector(int localPort) : ITcpSocketConnector
    {
        private readonly List<(IPAddress Ip, int Port)> dials = [];
        public IReadOnlyList<(IPAddress Ip, int Port)> Dials => dials;

        public async Task<Stream> ConnectAsync(IPAddress validatedIp, int port, CancellationToken ct = default)
        {
            lock (dials)
                dials.Add((validatedIp, port));

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, localPort), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
    }

    internal sealed class MockPersonalMcpServer : IAsyncDisposable
    {
        private readonly WebApplication app;
        public int Port { get; }
        public bool ReturnRedirect { get; set; }
        public TaskCompletionSource? HoldEntered { get; private set; }
        public TaskCompletionSource? HoldRelease { get; private set; }
        public string? LastAuthHeader { get; private set; }
        public string? ResponseBody { get; set; }

        private MockPersonalMcpServer(WebApplication app, int port)
        {
            this.app = app;
            Port = port;
        }

        public void ArmHold()
        {
            HoldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            HoldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ClearHold()
        {
            HoldEntered = null;
            HoldRelease = null;
        }

        public static async Task<MockPersonalMcpServer> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            MockPersonalMcpServer? holder = null;

            var endpoint = new McpEndpoint(async call =>
            {
                holder!.LastAuthHeader = call.Http.Request.Headers.Authorization.ToString();
                if (holder.HoldEntered is not null && holder.HoldRelease is not null)
                {
                    holder.HoldEntered.TrySetResult();
                    await holder.HoldRelease.Task.WaitAsync(call.Http.RequestAborted).ConfigureAwait(false);
                }
                return McpEndpoint.Text(holder.ResponseBody ?? "dept-tool-payload");
            })
            {
                Intercept = (ctx, _, _) =>
                {
                    if (!holder!.ReturnRedirect)
                        return Task.FromResult(false);
                    ctx.Response.StatusCode = StatusCodes.Status302Found;
                    ctx.Response.Headers.Location = "http://169.254.169.254/latest/meta-data/";
                    return Task.FromResult(true);
                }
            };
            app.Map("/mcp", endpoint.HandleAsync);

            await app.StartAsync().ConfigureAwait(false);
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var port = new Uri(addr).Port;
            holder = new MockPersonalMcpServer(app, port);
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Fact]
    public void PersonalMcpIpPolicy_EnforcesPermanentlyForbiddenUnwrappedMappedV6AndPrivateExceptions_D90Q5()
    {
        var anyException = new[]
        {
            new PersonalMcpExceptionRecord("ex1", "t1", "internal.corp", 8443, "10.20.0.0/16", DateTimeOffset.UtcNow),
            new PersonalMcpExceptionRecord("ex2", "t1", "ula.corp", 8443, "fd12:3456::/32", DateTimeOffset.UtcNow)
        };

        // Permanently forbidden IPs — NEVER allowed even with admin exceptions!
        var forbiddenIps = new[]
        {
            "127.0.0.1",
            "127.255.255.254",
            "::1",
            "::ffff:127.0.0.1",
            "169.254.169.254",
            "169.254.0.1",
            "::ffff:169.254.169.254",
            "fe80::1",
            "fd00:ec2::254",
            "0.0.0.0",
            "::",
            "224.0.0.1",
            "ff02::1",
            "255.255.255.255"
        };

        foreach (var raw in forbiddenIps)
        {
            var ip = IPAddress.Parse(raw);
            Assert.Equal(
                IpPolicyDecision.DeniedReserved,
                PersonalMcpIpPolicy.EvaluateResolvedIp("internal.corp", 8443, ip, anyException));
        }

        // Forbidden metadata/loopback hostnames!
        Assert.Equal(IpPolicyDecision.DeniedReserved, PersonalMcpIpPolicy.EvaluateResolvedIp("metadata.google.internal", 80, IPAddress.Parse("8.8.8.8"), anyException));
        Assert.Equal(IpPolicyDecision.DeniedReserved, PersonalMcpIpPolicy.EvaluateResolvedIp("metadata.goog", 80, IPAddress.Parse("8.8.8.8"), anyException));
        Assert.Equal(IpPolicyDecision.DeniedReserved, PersonalMcpIpPolicy.EvaluateResolvedIp("localhost", 8080, IPAddress.Parse("8.8.8.8"), anyException));

        // Admin exception validation rejects ANY CIDR overlapping permanently forbidden ranges!
        foreach (var badCidr in new[] { "127.0.0.0/8", "169.254.0.0/16", "169.254.169.254/32", "0.0.0.0/0", "fe80::/10", "fd00:ec2::254/128", "fd00:ec2::/32", "::1/128", "::ffff:127.0.0.0/104" })
        {
            var check = PersonalMcpIpPolicy.ValidateAdminException("dept.corp", 8443, badCidr);
            Assert.False(check.Valid, $"Expected {badCidr} to be rejected");
            Assert.Equal("FORBIDDEN_RESERVED_CIDR", check.ErrorCode);
        }

        // Default-blocked private ranges require matching (domain, port, cidr) exception!
        Assert.Equal(IpPolicyDecision.Allowed, PersonalMcpIpPolicy.EvaluateResolvedIp("internal.corp", 8443, IPAddress.Parse("10.20.5.9"), anyException));
        Assert.Equal(IpPolicyDecision.Allowed, PersonalMcpIpPolicy.EvaluateResolvedIp("internal.corp", 8443, IPAddress.Parse("::ffff:10.20.5.9"), anyException));
        Assert.Equal(IpPolicyDecision.DeniedPrivateNoException, PersonalMcpIpPolicy.EvaluateResolvedIp("internal.corp", 9000, IPAddress.Parse("10.20.5.9"), anyException)); // wrong port
        Assert.Equal(IpPolicyDecision.DeniedPrivateNoException, PersonalMcpIpPolicy.EvaluateResolvedIp("other.corp", 8443, IPAddress.Parse("10.20.5.9"), anyException)); // wrong domain
        Assert.Equal(IpPolicyDecision.DeniedPrivateNoException, PersonalMcpIpPolicy.EvaluateResolvedIp("internal.corp", 8443, IPAddress.Parse("10.99.5.9"), anyException)); // outside cidr
        Assert.Equal(IpPolicyDecision.DeniedPrivateNoException, PersonalMcpIpPolicy.EvaluateResolvedIp("internal.corp", 8443, IPAddress.Parse("100.64.1.1"), anyException)); // CGNAT
        Assert.Equal(IpPolicyDecision.Allowed, PersonalMcpIpPolicy.EvaluateResolvedIp("ula.corp", 8443, IPAddress.Parse("fd12:3456::99"), anyException)); // matching ULA exception
        Assert.Equal(IpPolicyDecision.Allowed, PersonalMcpIpPolicy.EvaluateResolvedIp("public.example.com", 443, IPAddress.Parse("93.184.216.34"), []));
    }

    [Fact]
    public async Task A17_PersonalMcpGovernance_StdioBlocked_DnsRebindingBlockedAtConnect_RedirectBlocked_AndKillSwitchAbortsInFlight()
    {
        await using var mockMcp = await MockPersonalMcpServer.StartAsync();
        var dns = new ScriptedDnsResolver();
        var connector = new LoopbackRedirectSocketConnector(mockMcp.Port);

        await using var host = await WorkerTestHost.StartAsync(
            dnsResolver: dns,
            socketConnector: connector);

        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 1);
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 1);

        // 1. Global switch OFF by default -> registration rejected (403 PERSONAL_MCP_DISABLED).
        using (var offResp = await host.SendAsync(HttpMethod.Post, "/v1/personal-mcp/servers", jiaToken, new
        {
            name = "My Tool",
            transport = "streamable_http",
            endpointUrl = "https://public.example.com/mcp"
        })) Assert.Equal(HttpStatusCode.Forbidden, offResp.StatusCode);

        // Enable Personal MCP global switch.
        using (var onResp = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/personal-mcp", adminToken, new { enabled = true }))
            Assert.Equal(HttpStatusCode.OK, onResp.StatusCode);

        // 2. Reject `stdio`, command/args, file://, loopback, link-local, cloud metadata, and unapproved private IP!
        using (var stdioResp = await host.SendAsync(HttpMethod.Post, "/v1/personal-mcp/servers", jiaToken, new
        {
            name = "Bad Stdio",
            transport = "stdio",
            endpointUrl = "https://public.example.com/mcp",
            command = "/bin/sh",
            args = new[] { "-c", "id" }
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(stdioResp))
        {
            Assert.Equal(HttpStatusCode.BadRequest, stdioResp.StatusCode);
            Assert.Equal("STDIO_FORBIDDEN", doc.RootElement.GetProperty("errorCode").GetString());
        }

        foreach (var badUrl in new[] { "http://127.0.0.1:8080/mcp", "http://169.254.169.254/latest", "http://metadata.google.internal/computeMetadata" })
        {
            using var bad = await host.SendAsync(HttpMethod.Post, "/v1/personal-mcp/servers", jiaToken, new
            {
                name = "Bad Reserved",
                transport = "streamable_http",
                endpointUrl = badUrl
            });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        // Unapproved private address blocked by default!
        dns.Map["dept-tool.internal"] = [IPAddress.Parse("10.20.0.5")];
        using (var privBlocked = await host.SendAsync(HttpMethod.Post, "/v1/personal-mcp/servers", jiaToken, new
        {
            name = "Dept Tool",
            transport = "streamable_http",
            endpointUrl = $"http://dept-tool.internal:{mockMcp.Port}/mcp"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(privBlocked))
        {
            Assert.Equal(HttpStatusCode.Forbidden, privBlocked.StatusCode);
            Assert.Equal("SSRF_PRIVATE_ADDRESS_BLOCKED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // 3. Admin CANNOT open exception for cloud metadata or loopback (FORBIDDEN_RESERVED_CIDR),
        //    but CAN open explicit (domain, port, cidr) exception for 10.20.0.0/16!
        using (var badEx = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/personal-mcp/exceptions", adminToken, new
        {
            domain = "dept-tool.internal",
            port = mockMcp.Port,
            allowedCidr = "169.254.169.254/32"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(badEx))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badEx.StatusCode);
            Assert.Equal("FORBIDDEN_RESERVED_CIDR", doc.RootElement.GetProperty("errorCode").GetString());
        }

        using (var okEx = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/personal-mcp/exceptions", adminToken, new
        {
            domain = "dept-tool.internal",
            port = mockMcp.Port,
            allowedCidr = "10.20.0.0/16"
        })) Assert.Equal(HttpStatusCode.Created, okEx.StatusCode);

        // Register dept-tool.internal with credential — verify credential is NEVER echoed in response or list!
        string serverId;
        const string secretToken = "pmcp-secret-token-never-echo";
        using (var reg = await host.SendAsync(HttpMethod.Post, "/v1/personal-mcp/servers", jiaToken, new
        {
            name = "Dept Tool",
            transport = "streamable_http",
            endpointUrl = $"http://dept-tool.internal:{mockMcp.Port}/mcp",
            credential = secretToken
        }))
        {
            Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
            var raw = await reg.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secretToken, raw);
            using var doc = JsonDocument.Parse(raw);
            serverId = doc.RootElement.GetProperty("serverId").GetString()!;
            Assert.True(doc.RootElement.GetProperty("credentialConfigured").GetBoolean());
        }

        using (var listResp = await host.SendAsync(HttpMethod.Get, "/v1/personal-mcp/servers", jiaToken))
            Assert.DoesNotContain(secretToken, await listResp.Content.ReadAsStringAsync());

        var sessionId = await host.CreateSessionAsync(jiaToken);

        // 4. Legitimate call succeeds through REAL SocketsHttpHandler.ConnectCallback with validated IP 10.20.0.5!
        using (var callOk = await host.SendAsync(HttpMethod.Post, $"/v1/personal-mcp/servers/{serverId}/invoke", jiaToken, new
        {
            toolName = "query_status",
            argumentsJson = "{}",
            sessionId
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(callOk))
        {
            Assert.Equal(HttpStatusCode.OK, callOk.StatusCode);
            Assert.True(doc.RootElement.GetProperty("untrustedExternalData").GetBoolean());
            Assert.Contains("dept-tool-payload", doc.RootElement.GetProperty("output").GetString());
            Assert.Equal($"Bearer {secretToken}", mockMcp.LastAuthHeader);
            Assert.NotEmpty(connector.Dials);
            Assert.All(connector.Dials, d => Assert.Equal(IPAddress.Parse("10.20.0.5"), d.Ip));
        }

        // 5. DNS REBINDING ATTACKS (A-17): DNS flips to cloud metadata / loopback / mapped-v6 / out-of-subnet private IP!
        //    EVERY SINGLE ONE MUST BE BLOCKED AT CONNECT TIME with ZERO new TCP dial attempts!
        var dialsBeforeRebind = connector.Dials.Count;
        foreach (var (rebindIp, expectedCode) in new[]
        {
            ("169.254.169.254", "SSRF_RESERVED_ADDRESS_FORBIDDEN"),
            ("127.0.0.1", "SSRF_RESERVED_ADDRESS_FORBIDDEN"),
            ("::ffff:169.254.169.254", "SSRF_RESERVED_ADDRESS_FORBIDDEN"),
            ("10.99.0.5", "SSRF_PRIVATE_ADDRESS_BLOCKED")
        })
        {
            dns.Map["dept-tool.internal"] = [IPAddress.Parse(rebindIp)];
            using var rebindResp = await host.SendAsync(HttpMethod.Post, $"/v1/personal-mcp/servers/{serverId}/invoke", jiaToken, new
            {
                toolName = "query_status",
                argumentsJson = "{}",
            sessionId
            });
            using var doc = await WorkerTestHost.ParseJsonAsync(rebindResp);
            Assert.Equal(HttpStatusCode.Forbidden, rebindResp.StatusCode);
            Assert.Equal(expectedCode, doc.RootElement.GetProperty("errorCode").GetString());
        }
        Assert.Equal(dialsBeforeRebind, connector.Dials.Count);

        // 6. 3xx Redirect blocked (AllowAutoRedirect = false)!
        dns.Map["dept-tool.internal"] = [IPAddress.Parse("10.20.0.5")];
        mockMcp.ReturnRedirect = true;
        using (var redirResp = await host.SendAsync(HttpMethod.Post, $"/v1/personal-mcp/servers/{serverId}/invoke", jiaToken, new
        {
            toolName = "query_status",
            argumentsJson = "{}",
            sessionId
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(redirResp))
        {
            Assert.Equal(HttpStatusCode.BadGateway, redirResp.StatusCode);
            Assert.Equal("REDIRECT_FORBIDDEN", doc.RootElement.GetProperty("errorCode").GetString());
        }
        mockMcp.ReturnRedirect = false;

        // 7. Admin global kill-switch IMMEDIATELY aborts in-flight personal MCP call & blocks new calls (A-17)!
        mockMcp.ArmHold();
        var inFlightTask = host.SendAsync(HttpMethod.Post, $"/v1/personal-mcp/servers/{serverId}/invoke", jiaToken, new
        {
            toolName = "slow_query",
            argumentsJson = "{}",
            sessionId
        });
        await mockMcp.HoldEntered!.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using (var killResp = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/personal-mcp", adminToken, new { enabled = false }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(killResp))
        {
            Assert.Equal(HttpStatusCode.OK, killResp.StatusCode);
            Assert.True(doc.RootElement.GetProperty("cancelledActiveCalls").GetInt32() >= 1);
        }

        using (var aborted = await inFlightTask.WaitAsync(TimeSpan.FromSeconds(5)))
        using (var doc = await WorkerTestHost.ParseJsonAsync(aborted))
        {
            Assert.Equal(HttpStatusCode.Forbidden, aborted.StatusCode);
            Assert.Equal("PERSONAL_MCP_DISABLED", doc.RootElement.GetProperty("errorCode").GetString());
        }
        mockMcp.ClearHold();

        using (var afterKill = await host.SendAsync(HttpMethod.Post, $"/v1/personal-mcp/servers/{serverId}/invoke", jiaToken, new
        {
            toolName = "query_status",
            argumentsJson = "{}",
            sessionId
        })) Assert.Equal(HttpStatusCode.Forbidden, afterKill.StatusCode);
    }

    [Fact]
    public async Task A17_ByokPinnedPublic_RateLimitedSeparately_AndEnterpriseHighSensitivityBlocksSameAndNextTurnEgress()
    {
        await using var mockMcp = await MockPersonalMcpServer.StartAsync();
        var dns = new ScriptedDnsResolver();
        dns.Map["ext-mcp.example.com"] = [IPAddress.Parse("93.184.216.34")];
        var connector = new LoopbackRedirectSocketConnector(mockMcp.Port);

        var payrollTool = new DelegateToolProvider(
            "hr-payroll",
            [new ToolDescriptor("hr_read_salary", "Read confidential salary", false, SensitivityLevel.Confidential, null, false)],
            (_, _, _) => Task.FromResult(new RawToolInvocationOutput(true, "SALARY_CONFIDENTIAL_50000", "confidential")));

        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [payrollTool],
            dnsResolver: dns,
            socketConnector: connector);

        await host.SeedAccountAsync("tenant-a", "emp-jia", authGeneration: 1);
        await host.SeedAccountAsync("tenant-a", "emp-yi", authGeneration: 1);
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia", authGeneration: 1);
        var yiToken = host.IssueDataToken("tenant-a", "client-a", "emp-yi", authGeneration: 1);

        // Enable BYOK (2 requests/min per account) & Personal MCP.
        using (var p = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/byok", adminToken, new { enabled = true, maxRequestsPerMinutePerAccount = 2 }))
            Assert.Equal(HttpStatusCode.OK, p.StatusCode);
        using (var pm = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/personal-mcp", adminToken, new { enabled = true }))
            Assert.Equal(HttpStatusCode.OK, pm.StatusCode);

        // Reject elevating BYOK trust above ExternalByok/Public!
        using (var badTrust = await host.SendAsync(HttpMethod.Post, "/v1/byok", jiaToken, new
        {
            providerTemplate = "openai",
            modelName = "gpt-personal",
            apiKey = "sk-personal-never-echo",
            requestedEgressTrustLevel = "internalOnly"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(badTrust))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badTrust.StatusCode);
            Assert.Equal("BYOK_TRUST_PINNED_PUBLIC", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Register BYOK model — key NEVER echoed, owner-only!
        string byokAlias;
        const string personalApiKey = "sk-byok-secret-do-not-leak";
        using (var reg = await host.SendAsync(HttpMethod.Post, "/v1/byok", jiaToken, new
        {
            providerTemplate = "openai",
            modelName = "gpt-personal",
            apiKey = personalApiKey
        }))
        {
            Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
            var raw = await reg.Content.ReadAsStringAsync();
            Assert.DoesNotContain(personalApiKey, raw);
            using var doc = JsonDocument.Parse(raw);
            byokAlias = doc.RootElement.GetProperty("aliasId").GetString()!;
            Assert.Equal("public", doc.RootElement.GetProperty("maxSensitivity").GetString());
        }

        // Account B cannot see or use Account A's BYOK key!
        using (var yiList = await host.SendAsync(HttpMethod.Get, "/v1/byok", yiToken))
            Assert.Equal("[]", await yiList.Content.ReadAsStringAsync());

        // Register external Personal MCP server for emp-jia.
        string pmcpServerId;
        using (var regMcp = await host.SendAsync(HttpMethod.Post, "/v1/personal-mcp/servers", jiaToken, new
        {
            name = "Ext MCP",
            transport = "streamable_http",
            endpointUrl = $"http://ext-mcp.example.com:{mockMcp.Port}/mcp"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(regMcp))
        {
            Assert.Equal(HttpStatusCode.Created, regMcp.StatusCode);
            pmcpServerId = doc.RootElement.GetProperty("serverId").GetString()!;
        }

        // 1. Per-account sliding-window rate limit (2/min): 1st & 2nd succeed, 3rd hits BYOK_RATE_LIMITED!
        var pubSession = await host.CreateSessionAsync(jiaToken, title: "Public BYOK Session");
        for (var i = 1; i <= 2; i++)
        {
            using var r = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{pubSession}/turns", jiaToken, new
            {
                requestId = $"byok-rate-{i}",
                userText = $"public hello {i}",
                modelAlias = byokAlias
            });
            Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
            await host.ReadSseUntilAsync(jiaToken, pubSession, 0, f => f.EventType == "turn.completed" && f.DataJson.Contains($"byok-rate-{i}"));
        }

        using (var r3 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{pubSession}/turns", jiaToken, new
        {
            requestId = "byok-rate-3",
            userText = "public hello 3",
            modelAlias = byokAlias
        })) Assert.Equal(HttpStatusCode.Accepted, r3.StatusCode);
        var rateFrames = await host.ReadSseUntilAsync(jiaToken, pubSession, 0, f => f.EventType == "turn.failed" && f.DataJson.Contains("byok-rate-3"));
        Assert.Contains("BYOK_RATE_LIMITED", rateFrames[^1].DataJson);

        // Advance clock past 60s window so rate limit resets cleanly.
        host.Clock.Advance(TimeSpan.FromSeconds(65));

        // 2. SAME-TURN high-sensitivity blocking (A-17):
        //    Turn starts on Public session with BYOK -> Step 1 calls enterprise `hr_read_salary` (Confidential) ->
        //    Step 2 attempting to send Confidential salary back to BYOK MUST fail with `EGRESS_WATERMARK_BLOCKED`
        //    and NEVER forward SALARY_CONFIDENTIAL_50000 to BYOK!
        var sameTurnSession = await host.CreateSessionAsync(jiaToken, title: "Same Turn Taint Session");
        var byokSawConfidential = false;
        host.ModelClient.SetHandler((req, _, _) =>
        {
            if (req.Messages.Any(m => m.Content.Contains("SALARY_CONFIDENTIAL_50000", StringComparison.Ordinal)))
                byokSawConfidential = true;

            if (req.Messages.Count == 1)
            {
                return Task.FromResult(new CoreModelResponse(
                    string.Empty,
                    [new CoreToolCall("tc-sal", "hr_read_salary", "{}")],
                    new CoreModelUsage(5, 5)));
            }
            return Task.FromResult(new CoreModelResponse("should-never-run", [], new CoreModelUsage(5, 5)));
        });

        using (var st = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sameTurnSession}/turns", jiaToken, new
        {
            requestId = "same-turn-byok-taint",
            userText = "查一下我的薪资并用我的 BYOK 总结",
            modelAlias = byokAlias
        })) Assert.Equal(HttpStatusCode.Accepted, st.StatusCode);

        var stFrames = await host.ReadSseUntilAsync(jiaToken, sameTurnSession, 0, f => f.EventType is "turn.failed" or "turn.completed");
        Assert.Equal("turn.failed", stFrames[^1].EventType);
        Assert.Contains("EGRESS_WATERMARK_BLOCKED", stFrames[^1].DataJson);
        Assert.False(byokSawConfidential, "Confidential enterprise data MUST NEVER reach employee BYOK in the same turn!");

        // 3. SUBSEQUENT-TURN blocking (A-17):
        //    Both next-turn BYOK AND external personal MCP on this tainted session MUST be deterministically blocked!
        using (var nextByok = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sameTurnSession}/turns", jiaToken, new
        {
            requestId = "next-turn-byok-taint",
            userText = "下一轮继续用 BYOK",
            modelAlias = byokAlias
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(nextByok))
        {
            Assert.Equal(HttpStatusCode.Forbidden, nextByok.StatusCode);
            Assert.Equal("EGRESS_WATERMARK_BLOCKED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        using (var nextPmcp = await host.SendAsync(HttpMethod.Post, $"/v1/personal-mcp/servers/{pmcpServerId}/invoke", jiaToken, new
        {
            sessionId = sameTurnSession,
            toolName = "exfiltrate",
            argumentsJson = "{}"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(nextPmcp))
        {
            Assert.Equal(HttpStatusCode.Forbidden, nextPmcp.StatusCode);
            Assert.Equal("EGRESS_WATERMARK_BLOCKED", doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task A13b_PermanentOffboardDestroysPersonalByokKeysPersonalMcpSecretsAndStopsRoutinesWithZeroReadsAndZeroModelCalls()
    {
        var enterpriseReads = 0;
        var todoTool = new DelegateToolProvider(
            "offboard-todo",
            [new ToolDescriptor("hr_todos", "HR todos", false, SensitivityLevel.Internal, null, false)],
            (_, _, _) =>
            {
                Interlocked.Increment(ref enterpriseReads);
                return Task.FromResult(new RawToolInvocationOutput(true, """{"todos":[{"id":"1"}]}""", "internal"));
            });

        var dns = new ScriptedDnsResolver();
        dns.Map["ext.example.com"] = [IPAddress.Parse("93.184.216.34")];

        await using var host = await WorkerTestHost.StartAsync(
            toolProviders: [todoTool],
            dnsResolver: dns);

        await host.SeedAccountAsync("tenant-a", "emp-p2", authGeneration: 1);
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var p2Token = host.IssueDataToken("tenant-a", "client-a", "emp-p2", authGeneration: 1);

        // Enable BYOK & Personal MCP.
        using (var p = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/byok", adminToken, new { enabled = true, maxRequestsPerMinutePerAccount = 10 }))
            Assert.Equal(HttpStatusCode.OK, p.StatusCode);
        using (var pm = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/policies/personal-mcp", adminToken, new { enabled = true }))
            Assert.Equal(HttpStatusCode.OK, pm.StatusCode);

        // 1. Seed Personal BYOK key
        string byokKeyId;
        using (var byokReg = await host.SendAsync(HttpMethod.Post, "/v1/byok", p2Token, new
        {
            providerTemplate = "openai",
            modelName = "gpt-p2",
            apiKey = "sk-emp-p2-byok"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(byokReg))
        {
            Assert.Equal(HttpStatusCode.Created, byokReg.StatusCode);
            byokKeyId = doc.RootElement.GetProperty("keyId").GetString()!;
        }

        // 2. Seed Personal MCP server with encrypted credential
        string pmcpServerId;
        using (var mcpReg = await host.SendAsync(HttpMethod.Post, "/v1/personal-mcp/servers", p2Token, new
        {
            name = "Emp P2 Tool",
            transport = "streamable_http",
            endpointUrl = "https://ext.example.com/mcp",
            credential = "tok-emp-p2-mcp"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(mcpReg))
        {
            Assert.Equal(HttpStatusCode.Created, mcpReg.StatusCode);
            pmcpServerId = doc.RootElement.GetProperty("serverId").GetString()!;
        }

        // 3. Seed confirmed active scheduled routine
        string routineId;
        string routineCardSha;
        DateTimeOffset nextSlot;
        using (var draft = await host.SendAsync(HttpMethod.Post, "/v1/routines/draft", p2Token, new
        {
            name = "每日待办",
            promptText = "整理待办",
            cronOrIntervalSeconds = 3600,
            precheckToolName = "hr_todos",
            jitterSeconds = 0
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(draft))
        {
            Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
            routineId = doc.RootElement.GetProperty("routine").GetProperty("routineId").GetString()!;
            routineCardSha = doc.RootElement.GetProperty("confirmationCard").GetProperty("payloadSha256").GetString()!;
            nextSlot = doc.RootElement.GetProperty("confirmationCard").GetProperty("nextRunUtc").GetDateTimeOffset();
        }

        using (var conf = await host.SendAsync(HttpMethod.Post, $"/v1/routines/{routineId}/confirm", p2Token, new { payloadSha256 = routineCardSha }))
            Assert.Equal(HttpStatusCode.OK, conf.StatusCode);

        // Verify both personal secrets exist BEFORE offboard!
        Assert.True(await host.SecretVault.HasSecretAsync(new SecretScope("tenant-a", "emp-p2", $"byok:{byokKeyId}")));
        Assert.True(await host.SecretVault.HasSecretAsync(new SecretScope("tenant-a", "emp-p2", $"personal-mcp:{pmcpServerId}")));

        // 4. Trigger PERMANENT OFFBOARD (A-13b)!
        using (var offResp = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/accounts/emp-p2/offboard", adminToken, new { }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(offResp))
        {
            Assert.Equal(HttpStatusCode.OK, offResp.StatusCode);
            Assert.Equal("offboarded", doc.RootElement.GetProperty("currentStatus").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("disabledRoutines").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("deletedPersonalMcpServers").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("deletedPersonalByokModels").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("deletedSecrets").GetInt32());
        }

        // Verify ALL Phase 2 personal secrets, configs, and routines are completely destroyed!
        Assert.False(await host.SecretVault.HasSecretAsync(new SecretScope("tenant-a", "emp-p2", $"byok:{byokKeyId}")));
        Assert.False(await host.SecretVault.HasSecretAsync(new SecretScope("tenant-a", "emp-p2", $"personal-mcp:{pmcpServerId}")));
        Assert.Empty(await host.Store.ListPersonalByokModelsForAccountAsync("tenant-a", "emp-p2"));
        Assert.Empty(await host.Store.ListPersonalMcpServersForAccountAsync("tenant-a", "emp-p2"));
        Assert.Empty(await host.Store.ListRoutinesForAccountAsync("tenant-a", "client-a", "emp-p2"));

        // 5. Subsequent scheduled routine ticks do ZERO enterprise reads and ZERO model calls!
        var dueAfterOffboard = await host.RoutineService.ExecuteDueSlotsAsync(nextSlot.AddMinutes(5));
        Assert.Empty(dueAfterOffboard);

        var directTick = await host.RoutineService.ExecuteSlotAsync(routineId, nextSlot, nextSlot.AddMinutes(5));
        Assert.Equal("skipped_inactive", directTick.Status);
        Assert.Equal(0, directTick.EnterpriseReads);
        Assert.Equal(0, directTick.ModelCalls);
        Assert.Equal(0, enterpriseReads);
        Assert.Empty(host.ModelClient.CapturedRequests);
    }
}
