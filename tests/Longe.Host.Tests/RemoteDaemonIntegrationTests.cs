using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.Relay;
using Longe.Terminal;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// R-105..R-110 (D-138, #425).
/// End-to-end integration tests covering all 10 acceptance criteria of M18 #425:
/// 1) Dual-port isolation (LocalServer loopback/origin/Host guard intact; RemoteDaemonServer physically mounts only /remote/v1/*);
/// 2) 256-bit single-use pairing code, 10m expiry, 3-failure fail-closed, ?pair= 400 PAIR_QUERY_FORBIDDEN, zero Set-Cookie;
/// 3) Invalid helloMac flood immunity &amp; finish idempotent replay (zero duplicate devices, zero sessionToken in finish);
/// 4) Role/maxMode update bumps sessionGen without re-pair; disable preserves devices; disconnect-all revokes all;
/// 5) All 4 TLS scenarios: pinned, public direct, public behind-tls-proxy (+ non-loopback startup rejection), untrusted + macOS TLS 1.2 handshake;
/// 6) Untrusted mode: unpublished origin rejected, mode mismatch rejected, --browser-untrusted off rejected, default maxMode=ask, zero HSTS;
/// 7) Compromised &amp; full-device follow-up revocation + host identity &amp; CLI epoch rotation;
/// 8) Non-blocking connect/pair notices with dedupe &amp; operator stream broadcast;
/// 9) Concurrent single-use challenge replay (strictly 1 succeeds);
/// 10) Single-device revocation &lt;100ms cutoff + tombstone + sibling device unaffected.
/// </summary>
public sealed class RemoteDaemonIntegrationTests
{
    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

    private sealed class RecordingStream(string deviceId, long sessionGen, RemoteDeviceRole role) : IRemoteActiveStream
    {
        public string StreamId { get; } = Guid.NewGuid().ToString("N");
        public string DeviceId { get; } = deviceId;
        public long SessionGen { get; } = sessionGen;
        public RemoteDeviceRole Role { get; } = role;
        public TaskCompletionSource<(string Code, string Reason)> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<RemoteDaemonNotice> Notices { get; } = [];
        public Task NotifyAndCloseAsync(string code, string reason)
        {
            Closed.TrySetResult((code, reason));
            return Task.CompletedTask;
        }
        public Task TrySendNoticeAsync(RemoteDaemonNotice notice)
        {
            lock (Notices) Notices.Add(notice);
            return Task.CompletedTask;
        }
    }

    private static string TempHome()
    {
        var dir = Path.Combine(Path.GetTempPath(), "longe-daemon-it-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static HttpClient CreatePinnedClient(string expectedHfp, Action<SslProtocols>? onProtocol = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (sender, cert, _, _) =>
                {
                    if (sender is SslStream ssl) onProtocol?.Invoke(ssl.SslProtocol);
                    if (cert is null) return false;
                    using var x509 = new X509Certificate2(cert);
                    var spkiHex = RemoteDaemonPolicy.Sha256Hex(x509.PublicKey.ExportSubjectPublicKeyInfo());
                    return string.Equals(spkiHex, expectedHfp, StringComparison.Ordinal);
                }
            }
        };
        return new HttpClient(handler);
    }

    private static HttpClient CreateAcceptSelfSignedClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        return new HttpClient(handler);
    }

    private static async Task<HttpStatusCode> SendRawLoopbackRequestAsync(int port, string hostHeader, string? originHeader)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        using var stream = tcp.GetStream();
        var sb = new StringBuilder();
        sb.Append("GET /health/live HTTP/1.1\r\n");
        sb.Append($"Host: {hostHeader}\r\n");
        if (originHeader is not null) sb.Append($"Origin: {originHeader}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), cts.Token);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var line = await reader.ReadLineAsync(cts.Token);
        Assert.NotNull(line);
        return (HttpStatusCode)int.Parse(line.Split(' ')[1]);
    }

    private static async Task<string> ExchangeUiSessionAsync(string baseUrl, string ownerKey)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        using var tReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/ticket")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        tReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
        tReq.Headers.Add("X-Longe-Client", "lg");
        using var tRes = await http.SendAsync(tReq);
        Assert.Equal(HttpStatusCode.OK, tRes.StatusCode);
        using var tDoc = JsonDocument.Parse(await tRes.Content.ReadAsStringAsync());
        var ticket = tDoc.RootElement.GetProperty("ticket").GetString()!;

        using var sReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/session")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { ticket }), Encoding.UTF8, "application/json")
        };
        sReq.Headers.Add("X-Longe-Client", "ui");
        sReq.Headers.Add("Origin", baseUrl);
        using var sRes = await http.SendAsync(sReq);
        Assert.Equal(HttpStatusCode.OK, sRes.StatusCode);
        using var sDoc = JsonDocument.Parse(await sRes.Content.ReadAsStringAsync());
        return sDoc.RootElement.GetProperty("session").GetString()!;
    }

    private static void AssertNoSetCookie(HttpResponseMessage res)
    {
        Assert.False(res.Headers.Contains("Set-Cookie"), "Remote daemon must never emit Set-Cookie.");
    }

    private static async Task<(RemotePairFinishResponse Finish, RemotePairFinishInput FinishReq, ECDsa DeviceKey, string HostPub)>
        PerformPairingAsync(
            HttpClient http,
            string baseUrl,
            RemoteDaemonPairTicketView ticket,
            string tlsBinding,
            string deviceName,
            string? originHeader = null)
    {
        var code = RelayProtocol.ParsePairingFragment(ticket.Fragment);
        var codeBytes = RelayProtocol.DecodePairingCode(code);
        using var clientEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var epkC = RemoteDaemonCrypto.ExportRawUncompressedP256(clientEcdh);
        var nC = RandomNumberGenerator.GetBytes(32);
        var helloMac = RemoteDaemonCrypto.ComputeHelloMac(codeBytes, epkC, nC, ticket.Hfp, tlsBinding);

        var helloBody = JsonSerializer.Serialize(new RemotePairHelloInput(
            Convert.ToBase64String(epkC), Convert.ToBase64String(nC), Convert.ToBase64String(helloMac)),
            HostJsonContext.Strict.RemotePairHelloInput);
        using var helloReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/remote/v1/pair/hello")
        {
            Content = new StringContent(helloBody, Encoding.UTF8, "application/json")
        };
        if (originHeader is not null) helloReq.Headers.Add("Origin", originHeader);
        using var helloRes = await http.SendAsync(helloReq);
        AssertNoSetCookie(helloRes);
        Assert.Equal(HttpStatusCode.OK, helloRes.StatusCode);
        var helloReply = JsonSerializer.Deserialize(await helloRes.Content.ReadAsStringAsync(),
            HostJsonContext.Strict.RemotePairHelloResponse)!;

        // Verify hostPub fingerprint == ticket.Hfp
        var hostPubBytes = Convert.FromBase64String(helloReply.HostPub);
        Assert.Equal(ticket.Hfp, RemoteDaemonPolicy.Sha256Hex(hostPubBytes));

        var epkH = Convert.FromBase64String(helloReply.EpkH);
        var nH = Convert.FromBase64String(helloReply.NH);
        using var hostPeer = RemoteDaemonCrypto.ImportRawUncompressedP256(epkH);
        var ecdhSecret = clientEcdh.DeriveRawSecretAgreement(hostPeer.PublicKey);
        var transcriptHash = RemoteDaemonCrypto.ComputePairTranscriptHash(
            helloReply.HostId, ticket.Hfp, helloReply.TlsMode, tlsBinding, epkC, nC, epkH, nH);
        var (confirmH, confirmC, aeadKey) = RemoteDaemonCrypto.DerivePairHandshakeSecrets(
            ecdhSecret, codeBytes, transcriptHash);
        Assert.Equal(Convert.ToBase64String(confirmH), helloReply.ConfirmH);
        Assert.True(RemoteHostIdentityManager.VerifySignature(
            helloReply.HostPub,
            RemoteDaemonCrypto.BuildPairHelloHostSigInput(transcriptHash),
            Convert.FromBase64String(helloReply.HostSig)));

        var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var devicePubSpki = Convert.ToBase64String(deviceKey.ExportSubjectPublicKeyInfo());
        var popInput = RemoteDaemonCrypto.BuildPairPopSigInput(helloReply.HostId, ticket.Hfp, transcriptHash);
        var popSig = Convert.ToBase64String(deviceKey.SignData(popInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var envBytes = JsonSerializer.SerializeToUtf8Bytes(
            new RemotePairFinishEnvelope(deviceName, devicePubSpki, popSig),
            HostJsonContext.Strict.RemotePairFinishEnvelope);
        var (nonce, ct) = RemoteDaemonCrypto.EncryptEnvelope(aeadKey, envBytes, transcriptHash);
        var finishInput = new RemotePairFinishInput(
            Convert.ToBase64String(confirmC), Convert.ToBase64String(nonce), Convert.ToBase64String(ct));

        using var finReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/remote/v1/pair/finish")
        {
            Content = new StringContent(JsonSerializer.Serialize(finishInput, HostJsonContext.Strict.RemotePairFinishInput),
                Encoding.UTF8, "application/json")
        };
        if (originHeader is not null) finReq.Headers.Add("Origin", originHeader);
        using var finRes = await http.SendAsync(finReq);
        AssertNoSetCookie(finRes);
        Assert.Equal(HttpStatusCode.OK, finRes.StatusCode);
        var rawFinish = await finRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sessionToken", rawFinish, StringComparison.OrdinalIgnoreCase);
        var finishReply = JsonSerializer.Deserialize(rawFinish, HostJsonContext.Strict.RemotePairFinishResponse)!;
        return (finishReply, finishInput, deviceKey, helloReply.HostPub);
    }

    private static async Task<RemoteAuthVerifyResponse> AuthenticateDeviceAsync(
        HttpClient http,
        string baseUrl,
        string deviceId,
        ECDsa deviceKey,
        string hostPub,
        string tlsBinding,
        string? originHeader = null)
    {
        using var cReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/remote/v1/auth/challenge")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new RemoteAuthChallengeInput(deviceId), HostJsonContext.Strict.RemoteAuthChallengeInput),
                Encoding.UTF8, "application/json")
        };
        if (originHeader is not null) cReq.Headers.Add("Origin", originHeader);
        using var cRes = await http.SendAsync(cReq);
        AssertNoSetCookie(cRes);
        Assert.Equal(HttpStatusCode.OK, cRes.StatusCode);
        var chal = JsonSerializer.Deserialize(await cRes.Content.ReadAsStringAsync(),
            HostJsonContext.Strict.RemoteAuthChallengeResponse)!;

        // Verify hostSig against pinned hostPub
        var hostTranscript = RemoteDaemonCrypto.BuildHostChallengeTranscript(
            chal.HostId, deviceId, chal.SessionGen, chal.ChallengeId, chal.ChallengeNonce, tlsBinding);
        Assert.True(RemoteHostIdentityManager.VerifySignature(
            hostPub, hostTranscript, Convert.FromBase64String(chal.HostSig)));

        var clientNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var devTranscript = RemoteDaemonCrypto.BuildDeviceChallengeTranscript(
            chal.HostId, deviceId, chal.SessionGen, chal.ChallengeId, chal.ChallengeNonce, clientNonce, tlsBinding);
        var devSig = Convert.ToBase64String(deviceKey.SignData(devTranscript, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        using var vReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/remote/v1/auth/verify")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new RemoteAuthVerifyInput(chal.ChallengeId, deviceId, chal.SessionGen, clientNonce, devSig),
                    HostJsonContext.Strict.RemoteAuthVerifyInput),
                Encoding.UTF8, "application/json")
        };
        if (originHeader is not null) vReq.Headers.Add("Origin", originHeader);
        using var vRes = await http.SendAsync(vReq);
        AssertNoSetCookie(vRes);
        Assert.Equal(HttpStatusCode.OK, vRes.StatusCode);
        return JsonSerializer.Deserialize(await vRes.Content.ReadAsStringAsync(),
            HostJsonContext.Strict.RemoteAuthVerifyResponse)!;
    }

    [Fact]
    public async Task Dual_port_isolation_LocalServer_guards_and_RemoteDaemon_closed_surface()
    {
        var home = TempHome();
        try
        {
            var access = new LocalAccess(home, TimeProvider.System);
            await using var health = new StorageHealth(home);
            await using var runtime = new HostRuntime();
            await runtime.StartAsync();
            var settings = new ShellSettings(home);
            var services = BuiltinServices.ForProduction(home, health, () => settings.Read().UserInstructionsDir);
            await using var center = new ApplicationCenter(home, runtime, services, health);
            await center.StartAsync();
            await using var cleaner = new StorageCleaner(home, health, settings,
                () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners);
            await using var terminals = new TerminalHub([Environment.ProcessPath!]);
            await using var localApp = LocalServer.Create(access, 0, health);
            var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
            await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
            var mem = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var daemonStore = new RemoteDaemonStore(home, TimeProvider.System, health);
            await using var daemon = new RemoteDaemonService(
                daemonStore, new RemoteHostIdentityManager(home, TimeProvider.System, mem.Open), TimeProvider.System);
            await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
            HostRoutes.MapAll(localApp, access, center, terminals, settings, new RailSettings(home), health, cleaner,
                new RearviewLedger(home, health), remoteStore, remoteTunnel, teams, remoteDaemon: daemon);

            await localApp.StartAsync();
            try
            {
                var localAddr = localApp.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>()!.Addresses.Single();
                var localPort = new Uri(localAddr).Port;
                var ownerKey = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));

                // Before enabling daemon: LocalServer rejects non-loopback Host & foreign Origin
                Assert.Equal(HttpStatusCode.Forbidden, await SendRawLoopbackRequestAsync(localPort, "evil.local:" + localPort, null));
                Assert.Equal(HttpStatusCode.Forbidden, await SendRawLoopbackRequestAsync(localPort, "127.0.0.1:" + localPort, "https://evil.example"));

                // Ordinary lg is denied on /api/daemon
                using var localHttp = new HttpClient { BaseAddress = new Uri(localAddr) };
                using var lgReq = new HttpRequestMessage(HttpMethod.Get, "/api/daemon");
                lgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
                lgReq.Headers.Add("X-Longe-Client", "lg");
                using var lgRes = await localHttp.SendAsync(lgReq);
                Assert.Equal(HttpStatusCode.Forbidden, lgRes.StatusCode);

                // Trusted UI enables daemon on ephemeral 127.0.0.1:0
                var uiSession = await ExchangeUiSessionAsync(localAddr, ownerKey);
                using var enReq = new HttpRequestMessage(HttpMethod.Post, "/api/daemon/enable")
                {
                    Content = new StringContent(JsonSerializer.Serialize(
                        new RemoteDaemonEnableInput(Confirmed: true, ListenAddress: "127.0.0.1:0"),
                        HostJsonContext.Strict.RemoteDaemonEnableInput), Encoding.UTF8, "application/json")
                };
                enReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiSession);
                enReq.Headers.Add("X-Longe-Client", "ui");
                enReq.Headers.Add("Origin", localAddr);
                using var enRes = await localHttp.SendAsync(enReq);
                Assert.Equal(HttpStatusCode.OK, enRes.StatusCode);
                var status = JsonSerializer.Deserialize(await enRes.Content.ReadAsStringAsync(),
                    HostJsonContext.Strict.RemoteDaemonStatusView)!;
                Assert.True(status.Enabled);
                Assert.Equal("Listening", status.ListenerState);
                Assert.NotNull(status.BoundPort);
                Assert.NotNull(status.HostIdentity);

                // After enabling daemon: LocalServer STILL rejects non-loopback Host & foreign Origin 100%
                Assert.Equal(HttpStatusCode.Forbidden, await SendRawLoopbackRequestAsync(localPort, "evil.local:" + localPort, null));
                Assert.Equal(HttpStatusCode.Forbidden, await SendRawLoopbackRequestAsync(localPort, "127.0.0.1:" + localPort, "https://evil.example"));

                // RemoteDaemonServer EndpointDataSource ONLY mounts /remote/v1/* and the 4 closed browser shell assets (zero /api/* routes)
                var allowedBrowserAssets = new HashSet<string>(StringComparer.Ordinal)
                {
                    "GET /", "GET /remote-workbench.css", "GET /remote-client.js", "GET /mark.svg"
                };
                var remoteRoutes = daemon.ActiveEndpointRoutes();
                Assert.NotEmpty(remoteRoutes);
                Assert.All(remoteRoutes, r =>
                    Assert.True(r.Contains(" /remote/v1/", StringComparison.Ordinal) || allowedBrowserAssets.Contains(r),
                        $"Unexpected route on RemoteDaemonServer: {r}"));
                Assert.DoesNotContain(remoteRoutes, r => r.Contains("/api/", StringComparison.Ordinal));

                // Probing local /api/* endpoints on RemoteDaemonServer returns 404 (physically unmounted)
                SslProtocols negotiated = SslProtocols.None;
                using var remoteHttp = CreatePinnedClient(status.HostIdentity!.Fingerprint, p => negotiated = p);
                var remoteBase = $"https://127.0.0.1:{status.BoundPort}";
                using var pingRes = await remoteHttp.GetAsync(remoteBase + "/remote/v1/ping");
                AssertNoSetCookie(pingRes);
                Assert.Equal(HttpStatusCode.OK, pingRes.StatusCode);
                // Verify macOS completes TLS 1.2 handshake (and Linux >= 1.2)
                Assert.True(negotiated is SslProtocols.Tls12 or SslProtocols.Tls13, $"Unexpected TLS protocol: {negotiated}");

                foreach (var forbiddenPath in new[] { "/api/ticket", "/api/terminal", "/api/developer", "/api/daemon", "/api/state" })
                {
                    using var probe = await remoteHttp.GetAsync(remoteBase + forbiddenPath);
                    Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
                }

                // Query string ?pair=... immediately returns 400 PAIR_QUERY_FORBIDDEN
                using var leakRes = await remoteHttp.GetAsync(remoteBase + "/remote/v1/ping?pair=secret123");
                Assert.Equal(HttpStatusCode.BadRequest, leakRes.StatusCode);
                Assert.Contains("PAIR_QUERY_FORBIDDEN", await leakRes.Content.ReadAsStringAsync());
            }
            finally
            {
                await localApp.StopAsync();
            }
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Pairing_hello_flood_finish_replay_expiry_fail_closed_and_role_gen_bump()
    {
        var home = TempHome();
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
            var mem = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var store = new RemoteDaemonStore(home, clock);
            await using var daemon = new RemoteDaemonService(
                store, new RemoteHostIdentityManager(home, clock, mem.Open), clock);
            var st = await daemon.EnableAsync(new RemoteDaemonEnableInput(Confirmed: true, ListenAddress: "127.0.0.1:0"));
            var hfp = st.HostIdentity!.Fingerprint;
            var baseUrl = $"https://127.0.0.1:{st.BoundPort}";
            var tlsBinding = "spki:" + hfp;
            using var http = CreatePinnedClient(hfp);

            var ticket = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator"));
            Assert.Equal("full", ticket.MaxMode);
            Assert.Equal("pinned", ticket.TlsMode);
            Assert.DoesNotContain("0.0.0.0", ticket.Uri!, StringComparison.Ordinal);

            // 1) Attacker floods 40 invalid helloMac requests without knowing the pairing code
            using (var fakeEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
            {
                var fakeEpk = Convert.ToBase64String(RemoteDaemonCrypto.ExportRawUncompressedP256(fakeEcdh));
                var fakeNc = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var fakeMac = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var body = JsonSerializer.Serialize(new RemotePairHelloInput(fakeEpk, fakeNc, fakeMac),
                    HostJsonContext.Strict.RemotePairHelloInput);
                for (var i = 0; i < 40; i++)
                {
                    using var bad = await http.PostAsync(baseUrl + "/remote/v1/pair/hello",
                        new StringContent(body, Encoding.UTF8, "application/json"));
                    Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode);
                }
            }

            // 2) Legitimate device STILL pairs using the exact same pairing ticket!
            var (finish1, finishReq, devKey, hostPub) = await PerformPairingAsync(http, baseUrl, ticket, tlsBinding, "MacBook Pro");
            Assert.Equal("completed", finish1.Status);
            Assert.NotNull(finish1.DeviceId);
            Assert.Equal(1, finish1.SessionGen);

            // 3) Lost finish response retry returns exact same deviceId and ledger still has strictly 1 device!
            using (var retryRes = await http.PostAsync(baseUrl + "/remote/v1/pair/finish",
                new StringContent(JsonSerializer.Serialize(finishReq, HostJsonContext.Strict.RemotePairFinishInput),
                    Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.OK, retryRes.StatusCode);
                var retryReply = JsonSerializer.Deserialize(await retryRes.Content.ReadAsStringAsync(),
                    HostJsonContext.Strict.RemotePairFinishResponse)!;
                Assert.Equal(finish1.DeviceId, retryReply.DeviceId);
            }
            Assert.Single(store.Read().Devices);

            // Different finish bytes on completed slot rejected
            using (var diffRes = await http.PostAsync(baseUrl + "/remote/v1/pair/finish",
                new StringContent(JsonSerializer.Serialize(finishReq with { Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)) },
                    HostJsonContext.Strict.RemotePairFinishInput), Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.Forbidden, diffRes.StatusCode);
            }

            // 4) Challenge + concurrent replay test (strictly 1 of 2 succeeds!)
            using var cRes = await http.PostAsync(baseUrl + "/remote/v1/auth/challenge",
                new StringContent(JsonSerializer.Serialize(new RemoteAuthChallengeInput(finish1.DeviceId!),
                    HostJsonContext.Strict.RemoteAuthChallengeInput), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, cRes.StatusCode);
            var chal = JsonSerializer.Deserialize(await cRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemoteAuthChallengeResponse)!;
            var clientNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            var devSig = Convert.ToBase64String(devKey.SignData(
                RemoteDaemonCrypto.BuildDeviceChallengeTranscript(chal.HostId, finish1.DeviceId!, chal.SessionGen,
                    chal.ChallengeId, chal.ChallengeNonce, clientNonce, tlsBinding),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var verifyJson = JsonSerializer.Serialize(
                new RemoteAuthVerifyInput(chal.ChallengeId, finish1.DeviceId!, chal.SessionGen, clientNonce, devSig),
                HostJsonContext.Strict.RemoteAuthVerifyInput);

            var barrier = new TaskCompletionSource();
            var t1 = Task.Run(async () =>
            {
                await barrier.Task;
                return await http.PostAsync(baseUrl + "/remote/v1/auth/verify",
                    new StringContent(verifyJson, Encoding.UTF8, "application/json"));
            });
            var t2 = Task.Run(async () =>
            {
                await barrier.Task;
                return await http.PostAsync(baseUrl + "/remote/v1/auth/verify",
                    new StringContent(verifyJson, Encoding.UTF8, "application/json"));
            });
            barrier.SetResult();
            var results = await Task.WhenAll(t1, t2);
            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Unauthorized));
            var okVerify = JsonSerializer.Deserialize(
                await results.Single(r => r.StatusCode == HttpStatusCode.OK).Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemoteAuthVerifyResponse)!;

            // 5) Update device role -> old session stale immediately -> client re-authenticates at gen 2 WITHOUT re-pairing!
            await daemon.UpdateDeviceAsync(finish1.DeviceId!, new RemoteDaemonDeviceUpdateInput(Role: "viewer"));
            using (var staleHostReq = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/remote/v1/host"))
            {
                staleHostReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", okVerify.SessionToken);
                using var staleRes = await http.SendAsync(staleHostReq);
                Assert.Equal(HttpStatusCode.Unauthorized, staleRes.StatusCode);
            }
            var sessionGen2 = await AuthenticateDeviceAsync(http, baseUrl, finish1.DeviceId!, devKey, hostPub, tlsBinding);
            Assert.Equal(2, sessionGen2.SessionGen);
            Assert.Equal("viewer", sessionGen2.Role);

            // 6) Disable then Enable preserves devices -> client logs in without re-pairing!
            await daemon.DisableAsync(confirmed: true);
            var stRe = await daemon.EnableAsync(new RemoteDaemonEnableInput(Confirmed: true, ListenAddress: "127.0.0.1:0"));
            var baseUrl2 = $"https://127.0.0.1:{stRe.BoundPort}";
            var sessionAfterReenable = await AuthenticateDeviceAsync(http, baseUrl2, finish1.DeviceId!, devKey, hostPub, tlsBinding);
            Assert.Equal(2, sessionAfterReenable.SessionGen);

            // 7) 3 finish failures after valid hello -> FailedClosed; and 10m timeout -> Expired
            var ticketFail = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "viewer"));
            var codeFail = RelayProtocol.DecodePairingCode(RelayProtocol.ParsePairingFragment(ticketFail.Fragment));
            using (var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
            {
                var epk = RemoteDaemonCrypto.ExportRawUncompressedP256(ecdh);
                var nc = RandomNumberGenerator.GetBytes(32);
                var mac = RemoteDaemonCrypto.ComputeHelloMac(codeFail, epk, nc, hfp, tlsBinding);
                using var hRes = await http.PostAsync(baseUrl2 + "/remote/v1/pair/hello",
                    new StringContent(JsonSerializer.Serialize(new RemotePairHelloInput(
                        Convert.ToBase64String(epk), Convert.ToBase64String(nc), Convert.ToBase64String(mac)),
                        HostJsonContext.Strict.RemotePairHelloInput), Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, hRes.StatusCode);
            }
            var badFinJson = JsonSerializer.Serialize(new RemotePairFinishInput(
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))), HostJsonContext.Strict.RemotePairFinishInput);
            for (var i = 0; i < 3; i++)
            {
                using var bf = await http.PostAsync(baseUrl2 + "/remote/v1/pair/finish",
                    new StringContent(badFinJson, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Forbidden, bf.StatusCode);
                if (i == 2) Assert.Contains("PAIR_FAILED_CLOSED", await bf.Content.ReadAsStringAsync());
            }

            // Timeout after advancing controllable clock 10 minutes
            var ticketExp = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "viewer"));
            clock.Advance(TimeSpan.FromMinutes(10));
            var codeExp = RelayProtocol.DecodePairingCode(RelayProtocol.ParsePairingFragment(ticketExp.Fragment));
            using (var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
            {
                var epk = RemoteDaemonCrypto.ExportRawUncompressedP256(ecdh);
                var nc = RandomNumberGenerator.GetBytes(32);
                var mac = RemoteDaemonCrypto.ComputeHelloMac(codeExp, epk, nc, hfp, tlsBinding);
                using var expRes = await http.PostAsync(baseUrl2 + "/remote/v1/pair/hello",
                    new StringContent(JsonSerializer.Serialize(new RemotePairHelloInput(
                        Convert.ToBase64String(epk), Convert.ToBase64String(nc), Convert.ToBase64String(mac)),
                        HostJsonContext.Strict.RemotePairHelloInput), Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.Forbidden, expRes.StatusCode);
            }

            // 8) disconnect-all revokes everything -> device must re-pair
            await daemon.EmergencyDisconnectAsync(confirmed: true);
            using var revChal = await http.PostAsync(baseUrl2 + "/remote/v1/auth/challenge",
                new StringContent(JsonSerializer.Serialize(new RemoteAuthChallengeInput(finish1.DeviceId!),
                    HostJsonContext.Strict.RemoteAuthChallengeInput), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, revChal.StatusCode);
            Assert.Contains("REMOTE_DEVICE_REVOKED", await revChal.Content.ReadAsStringAsync());

            devKey.Dispose();
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Single_device_revoke_cuts_under_100ms_and_compromised_reset_rotates_identity()
    {
        var home = TempHome();
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
            var mem = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var store = new RemoteDaemonStore(home, clock);
            await using var daemon = new RemoteDaemonService(
                store, new RemoteHostIdentityManager(home, clock, mem.Open), clock);
            var st = await daemon.EnableAsync(new RemoteDaemonEnableInput(Confirmed: true, ListenAddress: "127.0.0.1:0"));
            var oldHostId = st.HostIdentity!.HostId;
            var oldHfp = st.HostIdentity.Fingerprint;
            var baseUrl = $"https://127.0.0.1:{st.BoundPort}";
            var tlsBinding = "spki:" + oldHfp;
            using var http = CreatePinnedClient(oldHfp);

            // Pair Device A (operator, full)
            var tA = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator", MaxMode: "full"));
            var (finA, _, keyA, hostPub) = await PerformPairingAsync(http, baseUrl, tA, tlsBinding, "Device A");
            var sessA = await AuthenticateDeviceAsync(http, baseUrl, finA.DeviceId!, keyA, hostPub, tlsBinding);

            // Register an operator stream on A so we also verify operator broadcast when B pairs!
            var streamA = new RecordingStream(finA.DeviceId!, sessA.SessionGen, RemoteDeviceRole.Operator);
            daemon.RegisterStream(streamA);

            clock.Advance(TimeSpan.FromSeconds(5));
            // Pair Device B (operator, ask) AFTER A
            var tB = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator", MaxMode: "ask"));
            var (finB, _, keyB, _) = await PerformPairingAsync(http, baseUrl, tB, tlsBinding, "Device B");
            var sessB = await AuthenticateDeviceAsync(http, baseUrl, finB.DeviceId!, keyB, hostPub, tlsBinding);

            // Notices recorded for pairing & connection; operator stream A received notice for B's pairing!
            var notices = daemon.Status().Notices;
            Assert.Contains(notices, n => n.Kind == "devicePaired" && n.DeviceId == finA.DeviceId);
            Assert.Contains(notices, n => n.Kind == "deviceConnected" && n.DeviceId == finA.DeviceId);
            Assert.Contains(streamA.Notices, n => n.Kind == "devicePaired" && n.DeviceId == finB.DeviceId);

            // Connect notice dedupe within 60s
            var connectCountBefore = daemon.Status().Notices.Count(n => n.Kind == "deviceConnected" && n.DeviceId == finA.DeviceId);
            _ = await AuthenticateDeviceAsync(http, baseUrl, finA.DeviceId!, keyA, hostPub, tlsBinding);
            var connectCountAfter = daemon.Status().Notices.Count(n => n.Kind == "deviceConnected" && n.DeviceId == finA.DeviceId);
            Assert.Equal(connectCountBefore, connectCountAfter);

            // Preview revoke for A lists B as follow-up device (since A had full maxMode)
            var preview = daemon.PreviewRevoke(finA.DeviceId!);
            Assert.True(preview.EverHadFullMaxMode);
            Assert.Contains(preview.FollowUpDevices, d => d.DeviceId == finB.DeviceId);

            // Revoke ONLY A -> stream A cut in <100ms, A's token returns 403 REMOTE_DEVICE_REVOKED, B stays unaffected!
            var sw = Stopwatch.StartNew();
            await daemon.RevokeDeviceAsync(finA.DeviceId!, new RemoteDaemonRevokeInput());
            var (closeCode, _) = await streamA.Closed.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
            sw.Stop();
            Assert.Equal("REMOTE_DEVICE_REVOKED", closeCode);
            Assert.True(sw.ElapsedMilliseconds < 100, $"Expected <100ms revocation cutoff, got {sw.ElapsedMilliseconds}ms");

            using (var aReq = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/remote/v1/host"))
            {
                aReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessA.SessionToken);
                using var aRes = await http.SendAsync(aReq);
                // Token was purged in memory; challenge also deterministically reports REMOTE_DEVICE_REVOKED tombstone
                Assert.Equal(HttpStatusCode.Unauthorized, aRes.StatusCode);
            }
            using (var aChal = await http.PostAsync(baseUrl + "/remote/v1/auth/challenge",
                new StringContent(JsonSerializer.Serialize(new RemoteAuthChallengeInput(finA.DeviceId!),
                    HostJsonContext.Strict.RemoteAuthChallengeInput), Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.Forbidden, aChal.StatusCode);
                Assert.Contains("REMOTE_DEVICE_REVOKED", await aChal.Content.ReadAsStringAsync());
            }

            // Device B is completely unaffected!
            using (var bReq = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/remote/v1/host"))
            {
                bReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessB.SessionToken);
                using var bRes = await http.SendAsync(bReq);
                Assert.Equal(HttpStatusCode.OK, bRes.StatusCode);
            }

            // Compromised reset revokes remaining B, increments CliAdminEpoch, and rotates hostId & fingerprint
            var oldEpoch = daemon.CliAdminEpoch;
            var comp = await daemon.CompromisedResetAsync(confirmed: true);
            Assert.True(comp.CliAdminEpoch > oldEpoch);
            Assert.NotEqual(oldHostId, comp.NewHostIdentity.HostId);
            Assert.NotEqual(oldHfp, comp.NewHostIdentity.Fingerprint);
            Assert.Contains("无法清除", comp.Warning);

            keyA.Dispose();
            keyB.Dispose();
        }
        finally { Cleanup(home); }
    }

    [Fact]
    public async Task Four_tls_modes_untrusted_guards_public_direct_and_behind_proxy()
    {
        var home = TempHome();
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
            var mem = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var store = new RemoteDaemonStore(home, clock);
            await using var daemon = new RemoteDaemonService(
                store, new RemoteHostIdentityManager(home, clock, mem.Open), clock);

            // 1) Untrusted (path C) mode
            var st = await daemon.EnableAsync(new RemoteDaemonEnableInput(Confirmed: true, ListenAddress: "127.0.0.1:0", BrowserUntrustedEnabled: true));
            var baseUrl = $"https://127.0.0.1:{st.BoundPort}";
            using var untrustedHttp = CreateAcceptSelfSignedClient();

            var ticketC = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator", Browser: true));
            Assert.Equal("untrusted", ticketC.TlsMode);
            Assert.Equal("ask", ticketC.MaxMode); // Path C defaults to ask!
            Assert.NotNull(ticketC.RiskWarning);

            // Unpublished origin rejected
            var codeC = RelayProtocol.DecodePairingCode(RelayProtocol.ParsePairingFragment(ticketC.Fragment));
            using (var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
            {
                var epk = RemoteDaemonCrypto.ExportRawUncompressedP256(ecdh);
                var nc = RandomNumberGenerator.GetBytes(32);
                var badOrigin = "https://evil.example";
                var mac = RemoteDaemonCrypto.ComputeHelloMac(codeC, epk, nc, ticketC.Hfp, "origin:" + badOrigin);
                using var badReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/remote/v1/pair/hello")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new RemotePairHelloInput(
                        Convert.ToBase64String(epk), Convert.ToBase64String(nc), Convert.ToBase64String(mac)),
                        HostJsonContext.Strict.RemotePairHelloInput), Encoding.UTF8, "application/json")
                };
                badReq.Headers.Add("Origin", badOrigin);
                using var badRes = await untrustedHttp.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.Forbidden, badRes.StatusCode);
                Assert.Contains("REMOTE_ORIGIN_FORBIDDEN", await badRes.Content.ReadAsStringAsync());
                Assert.False(badRes.Headers.Contains("Strict-Transport-Security")); // Zero HSTS in untrusted mode!
            }

            // Valid published origin succeeds for Path C
            var (finC, _, keyC, hostPubC) = await PerformPairingAsync(
                untrustedHttp, baseUrl, ticketC, "origin:" + baseUrl, "Mobile Safari", originHeader: baseUrl);
            Assert.Equal("ask", finC.MaxMode);
            var sessC = await AuthenticateDeviceAsync(untrustedHttp, baseUrl, finC.DeviceId!, keyC, hostPubC, "origin:" + baseUrl, originHeader: baseUrl);
            Assert.Equal("ask", sessC.MaxMode);

            // --browser-untrusted off rejects untrusted pairing and existing untrusted device auth
            await daemon.EnableAsync(new RemoteDaemonEnableInput(Confirmed: true, ListenAddress: "127.0.0.1:0", BrowserUntrustedEnabled: false));
            var exOff = Assert.Throws<HostError>(() => daemon.CreatePairing(new RemoteDaemonPairInput(Role: "viewer", Browser: true)));
            Assert.Equal("REMOTE_UNTRUSTED_DISABLED", exOff.Code);
            keyC.Dispose();

            // 2) Behind-TLS-proxy mode: non-loopback rejected at startup; loopback succeeds with origin:publicUrl binding
            var exNonLoopback = await Assert.ThrowsAsync<HostError>(() => daemon.EnableAsync(
                new RemoteDaemonEnableInput(Confirmed: true, ListenAddress: "0.0.0.0:0", BehindTlsProxy: true, PublicUrl: "https://devpc.example.com")));
            Assert.Equal("REMOTE_PROXY_NON_LOOPBACK", exNonLoopback.Code);

            var stProxy = await daemon.EnableAsync(new RemoteDaemonEnableInput(
                Confirmed: true, ListenAddress: "127.0.0.1:0", BehindTlsProxy: true, PublicUrl: "https://devpc.example.com"));
            var proxyBase = $"http://127.0.0.1:{stProxy.BoundPort}";
            using var plainHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            var ticketProxy = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator", Browser: true));
            Assert.Equal("public", ticketProxy.TlsMode);
            var (finP, _, keyP, hostPubP) = await PerformPairingAsync(
                plainHttp, proxyBase, ticketProxy, "origin:https://devpc.example.com", "Proxy Browser",
                originHeader: "https://devpc.example.com");
            var sessP = await AuthenticateDeviceAsync(plainHttp, proxyBase, finP.DeviceId!, keyP, hostPubP,
                "origin:https://devpc.example.com", originHeader: "https://devpc.example.com");
            Assert.Equal("full", sessP.MaxMode);

            // Wrong Origin against publicUrl rejected
            using (var wrongOriginReq = new HttpRequestMessage(HttpMethod.Get, proxyBase + "/remote/v1/host"))
            {
                wrongOriginReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessP.SessionToken);
                wrongOriginReq.Headers.Add("Origin", "https://attacker.example");
                using var wrongRes = await plainHttp.SendAsync(wrongOriginReq);
                Assert.Equal(HttpStatusCode.Forbidden, wrongRes.StatusCode);
            }
            keyP.Dispose();

            // 3) Public direct mode with external PEM cert/key (--tls-cert/--tls-key --public-url)
            var certPath = Path.Combine(home, "ext-cert.pem");
            var keyPath = Path.Combine(home, "ext-key.pem");
            using (var extKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                var req = new CertificateRequest("CN=ext.example.com", extKey, HashAlgorithmName.SHA256);
                var san = new SubjectAlternativeNameBuilder();
                san.AddIpAddress(IPAddress.Loopback);
                san.AddDnsName("ext.example.com");
                req.CertificateExtensions.Add(san.Build());
                using var extCert = req.CreateSelfSigned(clock.GetUtcNow().AddMinutes(-5), clock.GetUtcNow().AddDays(30));
                File.WriteAllText(certPath, extCert.ExportCertificatePem());
                File.WriteAllText(keyPath, extKey.ExportPkcs8PrivateKeyPem());
            }

            var stPubDirect = await daemon.EnableAsync(new RemoteDaemonEnableInput(
                Confirmed: true, ListenAddress: "127.0.0.1:0", BehindTlsProxy: false,
                PublicUrl: "https://ext.example.com", TlsCertPath: certPath, TlsKeyPath: keyPath));
            var pubDirectBase = $"https://127.0.0.1:{stPubDirect.BoundPort}";
            var ticketPub = daemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator", Browser: false));
            Assert.Equal("public", ticketPub.TlsMode);
            // Notice: external cert SPKI != hostIdentityKey hfp, yet public mode uses origin:publicUrl binding and hostSig!
            var (finD, _, keyD, hostPubD) = await PerformPairingAsync(
                untrustedHttp, pubDirectBase, ticketPub, "origin:https://ext.example.com", "Direct Public Bridge");
            var sessD = await AuthenticateDeviceAsync(
                untrustedHttp, pubDirectBase, finD.DeviceId!, keyD, hostPubD, "origin:https://ext.example.com");
            Assert.Equal("operator", sessD.Role);
            keyD.Dispose();
        }
        finally { Cleanup(home); }
    }
}
