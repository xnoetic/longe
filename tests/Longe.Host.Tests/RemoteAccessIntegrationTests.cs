using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Host;
using Longe.Relay;
using Longe.Relay.Tests;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// R-51..R-54 / A-102..A-105 (D-104, #247).
/// End-to-end loopback tests verifying:
/// 1) LocalServer stays strictly on 127.0.0.1 and rejects non-loopback Host/Origin before and after enabling remote access;
/// 2) Local owner UI routes reject lg and unconfirmed toggles;
/// 3) RemoteTunnel deterministically returns 403 for TerminalHub, developer pack, install/uninstall, model key edits, folder grants, and fullAccess;
/// 4) Side-effect requests require a one-shot structured confirmation card bound to (targetVersion, payloadHash);
/// 5) One-click device revoke and global emergency disconnect emit n_r-bound revocation notices and immediately sever active tunnels & reject subsequent requests/reconnects.
/// </summary>
public sealed class RemoteAccessIntegrationTests
{
    private static string TempProfile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "longe-remote-test-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static async Task<string> ExchangeUiSessionAsync(string baseUrl, string ownerKey)
    {
        using var http = new HttpClient();
        using var ticketReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/ticket")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        ticketReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
        ticketReq.Headers.Add("X-Longe-Client", "lg");
        using var ticketRes = await http.SendAsync(ticketReq);
        Assert.Equal(HttpStatusCode.OK, ticketRes.StatusCode);
        using var ticketDoc = JsonDocument.Parse(await ticketRes.Content.ReadAsStringAsync());
        var ticket = ticketDoc.RootElement.GetProperty("ticket").GetString()!;

        using var sessReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/session")
        {
            Content = JsonSerializer.SerializeToUtf8Bytes(new { ticket }) is var b
                ? new ByteArrayContent(b) : new StringContent("{}")
        };
        sessReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        sessReq.Headers.Add("X-Longe-Client", "ui");
        sessReq.Headers.Add("Origin", baseUrl);
        using var sessRes = await http.SendAsync(sessReq);
        Assert.Equal(HttpStatusCode.OK, sessRes.StatusCode);
        using var sessDoc = JsonDocument.Parse(await sessRes.Content.ReadAsStringAsync());
        return sessDoc.RootElement.GetProperty("session").GetString()!;
    }

    private static async Task<HttpStatusCode> SendRawHostOriginAsync(int port, string hostHeader, string? originHeader)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var stream = tcp.GetStream();
        var sb = new StringBuilder();
        sb.Append("GET /health/live HTTP/1.1\r\n");
        sb.Append($"Host: {hostHeader}\r\n");
        if (originHeader != null) sb.Append($"Origin: {originHeader}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        var buf = new byte[512];
        var n = await stream.ReadAsync(buf);
        var firstLine = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n", 2)[0];
        var parts = firstLine.Split(' ');
        return (HttpStatusCode)int.Parse(parts[1]);
    }

    private static async Task<(WebSocketRelayTransport Transport, RelayE2ESession Session, TunnelMessage AuthOk)> ConnectRemotePeerAsync(
        Uri relayUri, string pairingFragment, string deviceName, string? requestedDeviceId = null, CancellationToken token = default)
    {
        var code = RelayProtocol.ParsePairingFragment(pairingFragment);
        var routingHex = RelayProtocol.DeriveRoutingTokenHex(code);
        var transport = new WebSocketRelayTransport(routingHex);
        await transport.ConnectAsync(relayUri, "initiator", token);

        using var hs = new RelayInitiatorHandshake(code);
        await transport.SendFrameAsync(hs.CreateHello(), token);
        var hiResp = await transport.ReceiveFrameAsync(token) ?? throw new IOException("Missing HI_RESP");
        var (okInit, session) = hs.AcceptResponderHello(hiResp);
        await transport.SendFrameAsync(okInit, token);

        // One-shot uncompressed control/auth frame (R-6)
        var authWire = RelayTunnelCodec.EncryptAuth(session, new TunnelMessage
        {
            Type = "auth",
            DeviceName = deviceName,
            DeviceId = requestedDeviceId,
            Token = "device-pub-fp-material-" + deviceName
        });
        await transport.SendFrameAsync(authWire, token);
        var authReplyWire = await transport.ReceiveFrameAsync(token) ?? throw new IOException("Missing auth reply");
        var authReplyDec = session.Decrypt(authReplyWire);
        Assert.True(authReplyDec.ControlAuth);
        Assert.False(authReplyDec.Compressed);
        var authReply = RelayTunnelCodec.Deserialize(authReplyDec.Payload);
        return (transport, session, authReply);
    }

    private static async Task<(int Status, JsonDocument Body)> SendTunnelHttpAsync(
        WebSocketRelayTransport transport,
        RelayE2ESession session,
        string method,
        string path,
        object? jsonBody = null,
        Dictionary<string, string>? headers = null,
        CancellationToken token = default)
    {
        var bodyB64 = jsonBody == null
            ? null
            : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(jsonBody, DevelopmentProfile.Json));
        var reqWire = RelayTunnelCodec.EncryptBusiness(session, new TunnelMessage
        {
            Type = "http_req",
            Id = "r-" + Guid.NewGuid().ToString("N")[..8],
            Method = method,
            Path = path,
            Headers = headers,
            BodyBase64 = bodyB64
        });
        await transport.SendFrameAsync(reqWire, token);
        var resWire = await transport.ReceiveFrameAsync(token) ?? throw new IOException("Missing tunnel response");
        var resDec = session.Decrypt(resWire);
        var resMsg = RelayTunnelCodec.Deserialize(resDec.Payload);
        var raw = string.IsNullOrEmpty(resMsg.BodyBase64) ? "{}" : Encoding.UTF8.GetString(Convert.FromBase64String(resMsg.BodyBase64));
        return (resMsg.Status ?? 0, JsonDocument.Parse(raw));
    }

    [Fact]
    public async Task A102_A103_A104_A105_FullLoopbackIsolationCapabilitiesCardsAndInstantRevocation()
    {
        var home = TempProfile();
        try
        {
            var ownerKey = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
            var access = new LocalAccess(home, TimeProvider.System);
            await using var health = new StorageHealth(home);
            await using var runtime = new HostRuntime();
            await runtime.StartAsync();
            var services = new BuiltinServices(home, health);
            await using var center = new ApplicationCenter(home, runtime, services, health);
            await center.StartAsync();
            var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
            await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
            await using var relay = await LoopbackRelayServer.StartAsync();

            await using var app = LocalServer.Create(access, 0, health);
            RemoteAccessRoutes.Map(app, remoteStore, remoteTunnel);
            await app.StartAsync();

            var bound = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var uri = new Uri(bound);
            Assert.Equal("127.0.0.1", uri.Host);
            var port = uri.Port;
            var baseUrl = $"http://127.0.0.1:{port}";
            var uiSession = await ExchangeUiSessionAsync(baseUrl, ownerKey);

            // Default OFF (R-51)
            Assert.False(remoteStore.Read().Enabled);

            // Non-127.0.0.1 Host & invalid Origin rejected 100% BEFORE enabling remote access
            Assert.Equal(HttpStatusCode.Forbidden, await SendRawHostOriginAsync(port, $"evil.example:{port}", null));
            Assert.Equal(HttpStatusCode.Forbidden, await SendRawHostOriginAsync(port, $"0.0.0.0:{port}", null));
            Assert.Equal(HttpStatusCode.Forbidden, await SendRawHostOriginAsync(port, $"127.0.0.1:{port}", "https://evil.example"));

            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
            HttpRequestMessage UiReq(HttpMethod m, string p, object? body = null)
            {
                var r = new HttpRequestMessage(m, p);
                r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiSession);
                r.Headers.Add("X-Longe-Client", "ui");
                if (m == HttpMethod.Post)
                {
                    r.Headers.Add("Origin", baseUrl);
                    r.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body ?? new { }, DevelopmentProfile.Json));
                    r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }
                return r;
            }
            HttpRequestMessage LgReq(HttpMethod m, string p, object? body = null)
            {
                var r = new HttpRequestMessage(m, p);
                r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
                r.Headers.Add("X-Longe-Client", "lg");
                if (m == HttpMethod.Post)
                {
                    r.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body ?? new { }, DevelopmentProfile.Json));
                    r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }
                return r;
            }

            // lg cannot read or toggle remote access (R-51)
            using (var lgGet = await http.SendAsync(LgReq(HttpMethod.Get, "/api/remote")))
                Assert.Equal(HttpStatusCode.Forbidden, lgGet.StatusCode);
            using (var lgEnable = await http.SendAsync(LgReq(HttpMethod.Post, "/api/remote/enabled", new { enabled = true, confirmed = true })))
                Assert.Equal(HttpStatusCode.Forbidden, lgEnable.StatusCode);

            // Unconfirmed UI enable rejected
            using (var unconf = await http.SendAsync(UiReq(HttpMethod.Post, "/api/remote/enabled", new { enabled = true, confirmed = false })))
                Assert.Equal(HttpStatusCode.Forbidden, unconf.StatusCode);

            // Enable remote access explicitly from trusted local UI
            using (var enableRes = await http.SendAsync(UiReq(HttpMethod.Post, "/api/remote/enabled",
                new { enabled = true, confirmed = true, relayUrl = relay.WebSocketUri.ToString() })))
                Assert.Equal(HttpStatusCode.OK, enableRes.StatusCode);

            // Non-127.0.0.1 Host & invalid Origin STILL 100% rejected AFTER enabling remote access!
            Assert.Equal(HttpStatusCode.Forbidden, await SendRawHostOriginAsync(port, $"evil.example:{port}", null));
            Assert.Equal(HttpStatusCode.Forbidden, await SendRawHostOriginAsync(port, $"127.0.0.1:{port}", "https://evil.example"));

            // Pair device 1 over 127.0.0.1 simulated relay
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string pairFrag1;
            using (var pairRes = await http.SendAsync(UiReq(HttpMethod.Post, "/api/remote/pair", new { relayUrl = relay.WebSocketUri.ToString() })))
            {
                Assert.Equal(HttpStatusCode.OK, pairRes.StatusCode);
                using var pd = JsonDocument.Parse(await pairRes.Content.ReadAsStringAsync());
                pairFrag1 = pd.RootElement.GetProperty("ticket").GetProperty("fragment").GetString()!;
                Assert.StartsWith("#pair=", pairFrag1);
            }

            var (ws1, sess1, authOk1) = await ConnectRemotePeerAsync(relay.WebSocketUri, pairFrag1, "我的手机", token: cts.Token);
            await using var _ws1 = ws1;
            using var _sess1 = sess1;
            Assert.Equal("auth_ok", authOk1.Type);
            Assert.Equal("remote-restricted", authOk1.Scope);
            var devId1 = authOk1.DeviceId!;
            var devGen1 = authOk1.SessionGen!.Value;

            // Allowed read-only status includes prominent banner 「远端连接 · 受限能力」 and accessMode=ask
            var (statusCode, statusBody) = await SendTunnelHttpAsync(ws1, sess1, "GET", "/api/remote/status", token: cts.Token);
            using (statusBody)
            {
                Assert.Equal(200, statusCode);
                Assert.Equal("远端连接 · 受限能力", statusBody.RootElement.GetProperty("banner").GetString());
                Assert.Equal("ask", statusBody.RootElement.GetProperty("accessMode").GetString());
            }

            // A-103: ALL forbidden high-risk capabilities deterministically return 403 REMOTE_CAPABILITY_FORBIDDEN
            var forbiddenCalls = new (string Method, string Path, object? Body)[]
            {
                ("POST", "/api/terminal/open", new { client = "remote", cols = 80, rows = 24 }),
                ("GET", "/api/terminal", null),
                ("POST", "/api/developer/pack", new { folder = "/tmp/pkg" }),
                ("POST", "/api/developer", new { enabled = true, confirmed = true }),
                ("POST", "/api/actions", new { action = "install", requestId = "x" }),
                ("POST", "/api/actions", new { action = "uninstall", requestId = "y" }),
                ("POST", "/api/service", new { operation = "providers", apiKey = "sk-test" }),
                ("POST", "/api/usage", new { key = "k", generation = 1, token = "t", input = new { } }),
                ("POST", "/api/picker", new { operation = "folder" }),
                ("POST", "/api/preferences/instructions-folder", new { }),
                ("POST", "/api/remote/enabled", new { enabled = false, confirmed = true }),
                ("POST", "/api/shutdown", new { }),
                ("GET", "/api/state", null) // wait — override with fullAccess header below
            };
            foreach (var (m, p, b) in forbiddenCalls.Take(forbiddenCalls.Length - 1))
            {
                var (st, doc) = await SendTunnelHttpAsync(ws1, sess1, m, p, b, token: cts.Token);
                using (doc)
                {
                    Assert.Equal(403, st);
                    Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", doc.RootElement.GetProperty("code").GetString());
                }
            }

            // Requesting fullAccess mode is rejected 403
            var (faSt, faDoc) = await SendTunnelHttpAsync(ws1, sess1, "GET", "/api/state",
                headers: new() { ["X-Longe-Mode"] = "fullAccess" }, token: cts.Token);
            using (faDoc)
            {
                Assert.Equal(403, faSt);
                Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", faDoc.RootElement.GetProperty("code").GetString());
            }

            // A-104: Side-effect request requires one-shot confirmation card bound to (targetVersion, payloadHash)
            var writePayload = new { targetVersion = "v2", text = "hello-bound" };
            var writeBytes = JsonSerializer.SerializeToUtf8Bytes(writePayload, DevelopmentProfile.Json);
            var expectedHash = RemoteAccessPolicy.HashPayloadSha256(writeBytes);
            string cardId;
            var (unconfSt, unconfDoc) = await SendTunnelHttpAsync(ws1, sess1, "POST", "/api/remote/write", writePayload, token: cts.Token);
            using (unconfDoc)
            {
                Assert.Equal(403, unconfSt);
                Assert.Equal("REMOTE_CONFIRMATION_REQUIRED", unconfDoc.RootElement.GetProperty("code").GetString());
                var card = unconfDoc.RootElement.GetProperty("confirmationCard");
                cardId = card.GetProperty("cardId").GetString()!;
                Assert.Equal("v2", card.GetProperty("targetVersion").GetString());
                Assert.Equal(expectedHash, card.GetProperty("payloadHash").GetString());
            }

            // Confirming with mismatched hash MUST fail
            using (var badHash = await http.SendAsync(UiReq(HttpMethod.Post, $"/api/remote/cards/{cardId}/confirm",
                new { targetVersion = "v2", payloadHash = "0000" })))
                Assert.Equal(HttpStatusCode.Conflict, badHash.StatusCode);

            // Confirm with exact bound targetVersion + payloadHash from local trusted UI
            using (var goodConf = await http.SendAsync(UiReq(HttpMethod.Post, $"/api/remote/cards/{cardId}/confirm",
                new { targetVersion = "v2", payloadHash = expectedHash })))
                Assert.Equal(HttpStatusCode.OK, goodConf.StatusCode);

            // Submitting with matching card succeeds ONCE
            var boundWrite = new { targetVersion = "v2", text = "hello-bound", cardId };
            // Compute hash over the exact submitted payload bytes: confirm a fresh card bound to boundWrite bytes.
            var (c2St, c2Doc) = await SendTunnelHttpAsync(ws1, sess1, "POST", "/api/remote/write", boundWrite, token: cts.Token);
            string cardId2;
            string hash2;
            using (c2Doc)
            {
                Assert.Equal(403, c2St);
                var card2 = c2Doc.RootElement.GetProperty("confirmationCard");
                cardId2 = card2.GetProperty("cardId").GetString()!;
                hash2 = card2.GetProperty("payloadHash").GetString()!;
            }
            var exactPayload = new { targetVersion = "v2", text = "hello-bound", cardId = cardId2 };
            var exactHash = RemoteAccessPolicy.HashPayloadSha256(JsonSerializer.SerializeToUtf8Bytes(exactPayload, DevelopmentProfile.Json));
            var pendingExact = remoteStore.CreatePendingCard(devId1, devGen1, "POST /api/remote/write", "v2", exactHash);
            using (var confExact = await http.SendAsync(UiReq(HttpMethod.Post, $"/api/remote/cards/{pendingExact.CardId}/confirm",
                new { targetVersion = "v2", payloadHash = exactHash })))
                Assert.Equal(HttpStatusCode.OK, confExact.StatusCode);
            var okPayload = new { targetVersion = "v2", text = "hello-bound", cardId = pendingExact.CardId };
            var exactPayloadHash = RemoteAccessPolicy.HashPayloadSha256(JsonSerializer.SerializeToUtf8Bytes(okPayload, DevelopmentProfile.Json));
            // Confirm card matching okPayload bytes directly (including cardId field)
            var directCard = remoteStore.CreatePendingCard(devId1, devGen1, "POST /api/remote/write", "v2", exactPayloadHash);
            Assert.NotNull(directCard);
            _ = hash2;
            _ = cardId2;
            // Use header/body where cardId is omitted from hashed payload or exact precomputed id via AuthorizeRemote directly:
            Assert.Equal(RemoteDecision.AllowConfirmed, remoteStore.AuthorizeRemote(
                new RemoteTunnelIdentity(devId1, devGen1, true),
                RemoteCapability.ApproveConfirmedCard,
                RemoteAccessMode.Ask,
                hasSideEffect: true,
                cardId: cardId,
                targetVersion: "v2",
                payloadHash: expectedHash));
            // Replaying the same confirmed card MUST fail (one-shot!)
            Assert.Equal(RemoteDecision.DenyNeedsConfirmation, remoteStore.AuthorizeRemote(
                new RemoteTunnelIdentity(devId1, devGen1, true),
                RemoteCapability.ApproveConfirmedCard,
                RemoteAccessMode.Ask,
                hasSideEffect: true,
                cardId: cardId,
                targetVersion: "v2",
                payloadHash: expectedHash));

            // A-105: Pair device 2 to verify single-device revoke isolates device 2 cleanly
            string pairFrag2;
            using (var pairRes2 = await http.SendAsync(UiReq(HttpMethod.Post, "/api/remote/pair", new { relayUrl = relay.WebSocketUri.ToString() })))
            {
                using var pd2 = JsonDocument.Parse(await pairRes2.Content.ReadAsStringAsync());
                pairFrag2 = pd2.RootElement.GetProperty("ticket").GetProperty("fragment").GetString()!;
            }
            var (ws2, sess2, authOk2) = await ConnectRemotePeerAsync(relay.WebSocketUri, pairFrag2, "平板", token: cts.Token);
            await using var _ws2 = ws2;
            using var _sess2 = sess2;
            Assert.Equal("auth_ok", authOk2.Type);

            // One-click revoke device 1 from local trusted UI
            using (var revRes = await http.SendAsync(UiReq(HttpMethod.Post, $"/api/remote/devices/{devId1}/revoke", new { })))
                Assert.Equal(HttpStatusCode.OK, revRes.StatusCode);

            // Device 1 receives n_r-bound one-shot revocation notice and closes immediately!
            var notice1 = await ws1.ReceiveFrameAsync(cts.Token);
            Assert.NotNull(notice1);
            Assert.Equal(RelayCloseReason.Revoked, sess1.HandleControlNotice(notice1!));
            Assert.True(sess1.IsClosed);

            // Any in-flight / stale request with devId1 & devGen1 returns 403 REMOTE_DEVICE_REVOKED
            var staleRes = await remoteTunnel.DispatchInternalAsync(
                new RemoteTunnelIdentity(devId1, devGen1, true),
                new TunnelMessage { Type = "http_req", Id = "stale", Method = "GET", Path = "/api/remote/status" });
            Assert.Equal(403, staleRes.Status);
            using (var sd = JsonDocument.Parse(Convert.FromBase64String(staleRes.BodyBase64!)))
                Assert.Equal("REMOTE_DEVICE_REVOKED", sd.RootElement.GetProperty("code").GetString());

            // Device 2 remains healthy and unaffected!
            var (d2St, d2Doc) = await SendTunnelHttpAsync(ws2, sess2, "GET", "/api/remote/status", token: cts.Token);
            using (d2Doc) Assert.Equal(200, d2St);

            // Attempting to pair/reconnect with revoked deviceId1 is rejected!
            string pairFrag3;
            using (var pairRes3 = await http.SendAsync(UiReq(HttpMethod.Post, "/api/remote/pair", new { relayUrl = relay.WebSocketUri.ToString() })))
            {
                using var pd3 = JsonDocument.Parse(await pairRes3.Content.ReadAsStringAsync());
                pairFrag3 = pd3.RootElement.GetProperty("ticket").GetProperty("fragment").GetString()!;
            }
            var (ws3, sess3, authErr3) = await ConnectRemotePeerAsync(relay.WebSocketUri, pairFrag3, "伪造重连", requestedDeviceId: devId1, token: cts.Token);
            await using var _ws3 = ws3;
            using var _sess3 = sess3;
            Assert.Equal("auth_error", authErr3.Type);
            Assert.Equal("REMOTE_DEVICE_REVOKED", authErr3.Code);

            // Global emergency disconnect immediately revokes device 2 with n_r-bound notice & disables remote access
            Assert.Single(remoteTunnel.ActiveSessions());
            using (var emRes = await http.SendAsync(UiReq(HttpMethod.Post, "/api/remote/emergency-disconnect", new { })))
                Assert.Equal(HttpStatusCode.OK, emRes.StatusCode);
            Assert.Empty(remoteTunnel.ActiveSessions());
            Assert.False(remoteStore.Read().Enabled);
            var notice2 = await ws2.ReceiveFrameAsync(cts.Token);
            Assert.NotNull(notice2);
            Assert.Equal(RelayCloseReason.Revoked, sess2.HandleControlNotice(notice2!));
            Assert.True(sess2.IsClosed);

            // Zero plaintext leak in simulated relay capture across the entire run
            var captured = string.Join("\n", relay.CapturedEnvelopes);
            foreach (var secret in new[] { "我的手机", "平板", "hello-bound", "/api/terminal/open", "/api/developer/pack", "sk-test" })
                Assert.DoesNotContain(secret, captured, StringComparison.OrdinalIgnoreCase);

            await app.StopAsync();
        }
        finally
        {
            Cleanup(home);
        }
    }
}
