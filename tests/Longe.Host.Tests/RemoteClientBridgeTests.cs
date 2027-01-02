using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// M18 (#429, D-141, Host R-105..R-109).
/// Integration tests for:
/// 1) Path A RemoteClientBridge: pairing via longe:// URI, 0600 known-hosts-v1.json with ZERO private keys/tokens,
///    device private key stored strictly in IDeviceSecret, workbench forwarding &amp; NDJSON event relay;
/// 2) Host impersonation / MITM defense: pinned cert replacement &amp; public forged hostSig both hard-block with
///    HOST_IDENTITY_MISMATCH BEFORE sending any device signature or workbench payload;
/// 3) Host address change (UpdateHostAddress) seamlessly reconnects without re-pairing;
/// 4) Local /api/remote-bridge/* access isolation (denies lg; workbench forwarding strictly UI-only; host registry allows ui/cli-admin);
/// 5) RemoteDaemonServer zero-install browser shell static routes (GET /, /remote-workbench.css, /remote-client.js, /mark.svg)
///    with strict non-inline CSP, no-store, no-referrer, X-Frame-Options: DENY, zero Set-Cookie.
/// </summary>
public sealed class RemoteClientBridgeTests : IDisposable
{
    private readonly string root;

    public RemoteClientBridgeTests()
    {
        root = Path.Combine(Path.GetTempPath(), "longe-m18-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
    }

    private (string Home, RemoteDaemonService Service, RemoteHostIdentityManager.InMemoryDeviceSecretStore Secrets, AgentDesk Desk, string ProjectDir) CreateHostHarness(string name)
    {
        var home = Path.Combine(root, name);
        DevelopmentProfile.InitializeHost(home);
        var projDir = Path.Combine(home, "proj-alpha");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(projDir, "README.md"), "# Alpha Project\n");

        var secrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
        var store = new RemoteDaemonStore(home, TimeProvider.System);
        var identity = new RemoteHostIdentityManager(home, TimeProvider.System, secrets.Open);
        var storeDir = Path.Combine(home, "workbench-sessions-v1");
        Directory.CreateDirectory(storeDir);
        var binding = new DeskBinding(
            "signed@owner",
            storeDir,
            1,
            "pkg-m18",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
        var desk = new AgentDesk(binding, [new PracticeModel()], workspaceTools: true);
        desk.AuthorizeProjectFolder(projDir);

        var service = new RemoteDaemonService(
            store, identity, TimeProvider.System,
            borrowDesk: () => (desk, null));
        return (home, service, secrets, desk, projDir);
    }

    [Fact]
    public async Task PathA_pair_forward_address_update_and_zero_plaintext_key_persistence()
    {
        var (_, hostService, _, hostDesk, _) = CreateHostHarness("host-a");
        await using var _s = hostService;
        await using var _d = hostDesk;

        var status = await hostService.EnableAsync(new RemoteDaemonEnableInput(
            Confirmed: true,
            HostName: "Workstation-A",
            ListenAddress: "127.0.0.1:0"));
        Assert.NotNull(status.BoundPort);
        var ticket = hostService.CreatePairing(new RemoteDaemonPairInput(Role: "operator", MaxMode: "ask"));
        Assert.NotNull(ticket.Uri);

        var clientHome = Path.Combine(root, "client-a");
        Directory.CreateDirectory(clientHome);
        var clientSecrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
        using var bridge = new RemoteClientBridge(clientHome, TimeProvider.System, clientSecrets.Open);

        // Pair via longe://pair?addr=...&tls=pinned&hfp=...#pair=...
        var paired = await bridge.PairAsync(new RemoteClientPairInput(Uri: ticket.Uri, DeviceName: "MacBook-A"));
        Assert.Equal("Workstation-A", paired.HostName);
        Assert.Equal("pinned", paired.TlsMode);
        Assert.Equal("operator", paired.Role);
        Assert.Equal("ask", paired.MaxMode);
        Assert.Equal("connected", paired.ConnectionState);

        // Verify known-hosts-v1.json exists, has 0600 mode on Unix, and contains ZERO private keys or session tokens
        var ledgerPath = Path.Combine(clientHome, RemoteClientBridge.KnownHostsFileName);
        Assert.True(File.Exists(ledgerPath));
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            var mode = File.GetUnixFileMode(ledgerPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
        var ledgerText = File.ReadAllText(ledgerPath);
        Assert.DoesNotContain("PRIVATE KEY", ledgerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pkcs8", ledgerText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sessionToken", ledgerText, StringComparison.OrdinalIgnoreCase);

        // Fetch host & projects via bridge
        var hostView = await bridge.ConnectAndFetchHostAsync(paired.HostId);
        Assert.Equal("Workstation-A", hostView.HostName);
        var projects = await bridge.ListRemoteProjectsAsync(paired.HostId);
        Assert.Single(projects.Projects);
        var wsId = projects.Projects[0].WorkspaceId;

        // Forward workbench command (create session) & query (list)
        var sid = Guid.NewGuid().ToString("N");
        using var createInput = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["session"] = sid,
            ["workspaceId"] = wsId
        }));
        var created = await bridge.ForwardWorkbenchAsync(
            paired.HostId,
            "/remote/v1/workbench/command",
            new RemoteWorkbenchRequest("create", createInput.RootElement.Clone(), "req-create-1"));
        Assert.True(created.ValueKind == JsonValueKind.Object);
        using var emptyInput = JsonDocument.Parse("{}");
        var listedSessions = await bridge.ForwardWorkbenchAsync(
            paired.HostId,
            "/remote/v1/workbench/query",
            new RemoteWorkbenchRequest("list", emptyInput.RootElement.Clone()));
        Assert.Contains(listedSessions.GetProperty("sessions").EnumerateArray(),
            s => s.GetProperty("session").GetString() == sid);

        // Restart host on a brand-new ephemeral port -> UpdateHostAddress without re-pairing!
        await hostService.DisableAsync(confirmed: true);
        var restarted = await hostService.EnableAsync(new RemoteDaemonEnableInput(
            Confirmed: true,
            HostName: "Workstation-A",
            ListenAddress: "127.0.0.1:0"));
        Assert.NotNull(restarted.BoundPort);
        Assert.NotEqual(status.BoundPort, restarted.BoundPort);

        var updated = bridge.UpdateHostAddress(paired.HostId, $"127.0.0.1:{restarted.BoundPort}");
        Assert.Equal($"https://127.0.0.1:{restarted.BoundPort}", updated.Address);

        var reconnected = await bridge.ConnectAndFetchHostAsync(paired.HostId);
        Assert.Equal(paired.HostId, reconnected.HostId);
        Assert.Equal("Workstation-A", reconnected.HostName);

        // Remove host cleans ledger & secret
        Assert.True(bridge.RemoveHost(paired.HostId));
        Assert.Empty(bridge.ListHosts());
    }

    [Fact]
    public async Task PathA_waits_for_host_confirmation_and_reauthenticates_after_a_permission_change()
    {
        var (_, hostService, _, hostDesk, _) = CreateHostHarness("host-confirm");
        await using var _s = hostService;
        await using var _d = hostDesk;
        await hostService.EnableAsync(new RemoteDaemonEnableInput(
            Confirmed: true, HostName: "Workstation-C", ListenAddress: "127.0.0.1:0"));
        var clientHome = Path.Combine(root, "client-confirm");
        Directory.CreateDirectory(clientHome);
        var secrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
        using var bridge = new RemoteClientBridge(clientHome, TimeProvider.System, secrets.Open);

        async Task<(Task<KnownRemoteHostStatusView> Pairing, string Id)> StartAsync()
        {
            var ticket = hostService.CreatePairing(new RemoteDaemonPairInput(Role: "operator", MaxMode: "ask", RequireConfirm: true));
            var pairing = bridge.PairAsync(new RemoteClientPairInput(Uri: ticket.Uri, DeviceName: "Laptop"));
            for (var i = 0; i < 200 && hostService.Status().PendingPairing?.PendingDeviceName is null; i++) await Task.Delay(25);
            Assert.Equal("Laptop", hostService.Status().PendingPairing?.PendingDeviceName);
            Assert.False(pairing.IsCompleted, "the client must wait for the owner");
            Assert.Empty(hostService.Status().Devices);
            return (pairing, ticket.PairingId);
        }

        var (rejected, rejectedId) = await StartAsync();
        hostService.ConfirmPairing(rejectedId, approve: false);
        await Assert.ThrowsAsync<HostError>(() => rejected);
        Assert.Empty(hostService.Status().Devices);
        Assert.Empty(bridge.ListHosts());

        var (accepted, acceptedId) = await StartAsync();
        hostService.ConfirmPairing(acceptedId, approve: true);
        var host = await accepted.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("connected", host.ConnectionState);

        // The change ends every open session of the device. The bridge signs in again without pairing again.
        await bridge.ListRemoteProjectsAsync(host.HostId);
        var device = Assert.Single(hostService.Status().Devices);
        await hostService.UpdateDeviceAsync(device.DeviceId, new RemoteDaemonDeviceUpdateInput(Role: "viewer"));
        Assert.Single((await bridge.ListRemoteProjectsAsync(host.HostId)).Projects);
        Assert.Equal("viewer", (await bridge.ConnectAndFetchHostAsync(host.HostId)).Role);
    }

    [Fact]
    public async Task PathA_pinned_cert_replacement_and_forged_hostSig_hard_block_with_HOST_IDENTITY_MISMATCH()
    {
        // Start Host 1 and pair client
        var (_, host1, _, desk1, _) = CreateHostHarness("host-real");
        await using var _s1 = host1;
        await using var _d1 = desk1;
        var st1 = await host1.EnableAsync(new RemoteDaemonEnableInput(Confirmed: true, HostName: "RealHost", ListenAddress: "127.0.0.1:0"));
        var ticket = host1.CreatePairing(new RemoteDaemonPairInput(Role: "operator", MaxMode: "ask"));

        var clientHome = Path.Combine(root, "client-mitm");
        Directory.CreateDirectory(clientHome);
        var clientSecrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
        using var bridge = new RemoteClientBridge(clientHome, TimeProvider.System, clientSecrets.Open);
        var paired = await bridge.PairAsync(new RemoteClientPairInput(Uri: ticket.Uri, DeviceName: "Traveler"));

        // Start Host 2 (different long-term host identity & self-signed cert) simulating MITM / reinstalled host
        var (_, host2, _, desk2, _) = CreateHostHarness("host-impostor");
        await using var _s2 = host2;
        await using var _d2 = desk2;
        var st2 = await host2.EnableAsync(new RemoteDaemonEnableInput(Confirmed: true, HostName: "Impostor", ListenAddress: "127.0.0.1:0"));

        // Point existing pinned record to Host 2's port (same hostId, different TLS leaf cert SPKI)
        bridge.UpdateHostAddress(paired.HostId, $"127.0.0.1:{st2.BoundPort}");

        var ex = await Assert.ThrowsAsync<HostError>(() => bridge.ConnectAndFetchHostAsync(paired.HostId));
        Assert.Equal("HOST_IDENTITY_MISMATCH", ex.Code);
        var listed = Assert.Single(bridge.ListHosts());
        Assert.Equal("identity_mismatch", listed.ConnectionState);
        Assert.Equal("HOST_IDENTITY_MISMATCH", listed.LastErrorCode);

        // Now test public-mode forged hostSig: client MUST abort before ever sending /auth/verify (zero device signatures sent!)
        var verifyRequestsSent = 0;
        var fakePublicHandler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/remote/v1/auth/verify")
            {
                verifyRequestsSent++;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (req.RequestUri.AbsolutePath == "/remote/v1/auth/challenge")
            {
                var forged = new RemoteAuthChallengeResponse(
                    HostId: paired.HostId,
                    ChallengeId: "chl-forged",
                    ChallengeNonce: Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                    SessionGen: 1,
                    TlsMode: "public",
                    ExpiresAtUtc: DateTimeOffset.UtcNow.AddSeconds(60),
                    HostSig: Convert.ToBase64String(new byte[64])); // all-zero forged signature!
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(forged, HostJsonContext.Strict.RemoteAuthChallengeResponse),
                        Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var pubHome = Path.Combine(root, "client-pub-forged");
        Directory.CreateDirectory(pubHome);
        var pubRec = new KnownRemoteHostRecord(
            paired.HostId, "PublicHost", "https://longe.example.test", "public",
            st1.HostIdentity!.PublicKeySpkiBase64, st1.HostIdentity.Fingerprint,
            paired.DeviceId, "Client", "operator", "ask", 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        File.WriteAllBytes(
            Path.Combine(pubHome, RemoteClientBridge.KnownHostsFileName),
            JsonSerializer.SerializeToUtf8Bytes(new KnownHostsLedgerFile(1, [pubRec]), HostJsonContext.Strict.KnownHostsLedgerFile));

        using var pubBridge = new RemoteClientBridge(pubHome, TimeProvider.System, clientSecrets.Open, _ => fakePublicHandler);
        var ex2 = await Assert.ThrowsAsync<HostError>(() => pubBridge.ConnectAndFetchHostAsync(paired.HostId));
        Assert.Equal("HOST_IDENTITY_MISMATCH", ex2.Code);
        Assert.Equal(0, verifyRequestsSent);
    }

    [Fact]
    public async Task Local_remote_bridge_routes_isolate_ui_cli_admin_and_deny_lg()
    {
        var home = Path.Combine(root, "local-iso");
        DevelopmentProfile.InitializeHost(home);
        var access = new LocalAccess(home, TimeProvider.System, readDenyCheck: () => true);
        var ownerKey = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
        var cliAdminKey = File.ReadAllText(Path.Combine(home, LocalAccess.CliAdminKeyFileName), Encoding.ASCII).Trim();
        var uiSession = access.Exchange(access.Issue()!)!;

        var secrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
        using var bridge = new RemoteClientBridge(home, TimeProvider.System, secrets.Open);
        await using var app = LocalServer.Create(access, 0);
        RemoteClientBridgeRoutes.Map(app, bridge);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };

            // 1) Ordinary lg is strictly denied (403) even on host registry listing
            using (var lgReq = new HttpRequestMessage(HttpMethod.Get, "/api/remote-bridge/hosts"))
            {
                lgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
                lgReq.Headers.Add("X-Longe-Client", "lg");
                using var lgRes = await http.SendAsync(lgReq);
                Assert.Equal(HttpStatusCode.Forbidden, lgRes.StatusCode);
            }

            // 2) cli-admin MAY read /api/remote-bridge/hosts, MUST be rejected on /connect (401/403)
            using (var cliHosts = new HttpRequestMessage(HttpMethod.Get, "/api/remote-bridge/hosts"))
            {
                cliHosts.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cliAdminKey);
                cliHosts.Headers.Add("X-Longe-Client", "cli-admin");
                using var res = await http.SendAsync(cliHosts);
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }
            using (var cliConnect = new HttpRequestMessage(HttpMethod.Post, "/api/remote-bridge/hosts/host-1/connect"))
            {
                cliConnect.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cliAdminKey);
                cliConnect.Headers.Add("X-Longe-Client", "cli-admin");
                cliConnect.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var res = await http.SendAsync(cliConnect);
                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            }

            // 3) Trusted UI MAY read /api/remote-bridge/hosts
            using (var uiReq = new HttpRequestMessage(HttpMethod.Get, "/api/remote-bridge/hosts"))
            {
                uiReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiSession);
                uiReq.Headers.Add("X-Longe-Client", "ui");
                uiReq.Headers.Add("Origin", address);
                using var res = await http.SendAsync(uiReq);
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task RemoteDaemonServer_serves_strict_browser_shell_with_zero_inline_csp_and_no_cookies()
    {
        var (_, hostService, _, hostDesk, _) = CreateHostHarness("host-web");
        await using var _s = hostService;
        await using var _d = hostDesk;
        var st = await hostService.EnableAsync(new RemoteDaemonEnableInput(
            Confirmed: true,
            HostName: "BrowserHost",
            ListenAddress: "127.0.0.1:0",
            BrowserUntrustedEnabled: true));
        var hfp = st.HostIdentity!.Fingerprint;
        var baseUrl = $"https://127.0.0.1:{st.BoundPort}";

        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    using var x = new X509Certificate2(cert);
                    return RemoteDaemonPolicy.Sha256Hex(x.PublicKey.ExportSubjectPublicKeyInfo()) == hfp;
                }
            }
        };
        using var http = new HttpClient(handler);

        foreach (var (path, expectedMime) in new[]
        {
            ("/", "text/html"),
            ("/remote-workbench.css", "text/css"),
            ("/remote-client.js", "text/javascript"),
            ("/mark.svg", "image/svg+xml")
        })
        {
            using var res = await http.GetAsync(baseUrl + path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.StartsWith(expectedMime, res.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase);
            Assert.False(res.Headers.Contains("Set-Cookie"), $"Route {path} must never emit Set-Cookie.");
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
            Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
            Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
            var csp = res.Headers.GetValues("Content-Security-Policy").Single();
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
            Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
        }

        // ?pair= in query string on / must still be rejected with 400 PAIR_QUERY_FORBIDDEN!
        using var leak = await http.GetAsync(baseUrl + "/?pair=leaked");
        Assert.Equal(HttpStatusCode.BadRequest, leak.StatusCode);
        Assert.Contains("PAIR_QUERY_FORBIDDEN", await leak.Content.ReadAsStringAsync());
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
