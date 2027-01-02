using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Longe.Relay;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// M18 (#427, D-141, Workbench R-73..R-75, Host R-108).
/// End-to-end verification of remote maxMode clamping (including multi-device strictest cap),
/// dedicated POST /remote/v1/workbench/approve with canonical payloadSha256 &amp; closed kinds,
/// concurrent dual-device atomic barrier approval (real sandbox command launched strictly once),
/// projectPlan clamping inheritance, sandboxRelax/continueInBackground/revise/M7 guards,
/// Rearview + Journal dual audit trails, and revocation linkage (steer void + turn stop +
/// pending superseded + preserved running commands + zero post-revoke local full auto-release).
/// </summary>
public sealed partial class RemoteApprovalIntegrationTests
{
    private sealed class ScriptedModel : IModel
    {
        private readonly ConcurrentQueue<Func<Turn, Action<string>, CancellationToken, Task<Completion>>> scripts = new();
        private int callCount;
        public ModelProfile Profile { get; } = new(
            Id: "remote-approve-model",
            Label: "Remote Approve Model",
            Destination: "local://approve-test",
            External: false,
            Capacity: 128 * 1024,
            Reserve: 4096,
            SupportsTools: true,
            Dialogue: true);

        public int CallCount => Volatile.Read(ref callCount);
        public void Enqueue(Func<Turn, Action<string>, CancellationToken, Task<Completion>> fn) => scripts.Enqueue(fn);

        public async Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Interlocked.Increment(ref callCount);
            if (!scripts.TryDequeue(out var fn))
                return new Completion("ok", [], new Usage(10, 5));
            return await fn(turn, onText, token).ConfigureAwait(false);
        }
    }

    private sealed class ApprovalHarness : IAsyncDisposable
    {
        public string ProfileDir { get; }
        public string ProjectDir { get; }
        public string WorkspaceId { get; }
        public ScriptedModel Model { get; }
        public AgentDesk Desk { get; }
        public RearviewLedger Rearview { get; }
        public RemoteDaemonService Service { get; }
        public HttpClient Http { get; }
        public string BaseUrl { get; }
        public string Hfp { get; }

        public ApprovalHarness()
        {
            ProfileDir = Path.Combine(Path.GetTempPath(), "longe-m18-appr-" + Guid.NewGuid().ToString("N"));
            DevelopmentProfile.InitializeHost(ProfileDir);
            ProjectDir = Path.Combine(ProfileDir, "proj-main");
            Directory.CreateDirectory(ProjectDir);
            File.WriteAllText(Path.Combine(ProjectDir, "README.md"), "# Main\nhello\n");

            var storeDir = Path.Combine(ProfileDir, "workbench-sessions-v1");
            Directory.CreateDirectory(storeDir);

            Model = new ScriptedModel();
            Rearview = new RearviewLedger(ProfileDir);
            var binding = new DeskBinding(
                "signed@owner", storeDir, 1, "pkg-m18-appr",
                ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
                "doc-v1",
                (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
            Desk = new AgentDesk(binding, [new PracticeModel(), Model, .. LocalAgents.All.Select(k => new LocalAgent(k, () => [], _ => "/bin/sh"))],
                workspaceTools: true);
            WorkspaceId = Desk.AuthorizeProjectFolder(ProjectDir);

            var memSecrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var store = new RemoteDaemonStore(ProfileDir);
            var identity = new RemoteHostIdentityManager(ProfileDir, TimeProvider.System, memSecrets.Open);
            Service = new RemoteDaemonService(
                store,
                identity,
                borrowDesk: () => (Desk, null),
                enforceAskOnlyCap: false,
                rearview: Rearview);

            Service.EnableAsync(new RemoteDaemonEnableInput(
                ListenAddress: "127.0.0.1:0",
                AdvertiseAddress: "127.0.0.1:17311",
                HostName: "m18-approve-host",
                Confirmed: true)).GetAwaiter().GetResult();

            BaseUrl = $"https://127.0.0.1:{Service.BoundPort}";
            Hfp = Service.ActiveCertSpkiSha256!;
            Http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    {
                        if (cert is null) return false;
                        using var x509 = new X509Certificate2(cert);
                        return string.Equals(RemoteDaemonPolicy.Sha256Hex(x509.PublicKey.ExportSubjectPublicKeyInfo()),
                            Hfp, StringComparison.Ordinal);
                    }
                }
            });
        }

        public async Task<(string DeviceId, ECDsa Key, string Token)> PairAndAuthAsync(
            string name, string role = "operator", string maxMode = "ask")
        {
            var ticket = Service.CreatePairing(new RemoteDaemonPairInput(
                Role: role, MaxMode: maxMode, RequireConfirm: false));
            var codeBytes = RelayProtocol.DecodePairingCode(RelayProtocol.ParsePairingFragment(ticket.Fragment));
            using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var epkC = RemoteDaemonCrypto.ExportRawUncompressedP256(ecdh);
            var nC = RandomNumberGenerator.GetBytes(32);
            var tlsBinding = RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Pinned, Hfp, null);
            var mac = RemoteDaemonCrypto.ComputeHelloMac(codeBytes, epkC, nC, Hfp, tlsBinding);

            using var hRes = await Http.PostAsync(BaseUrl + "/remote/v1/pair/hello",
                new StringContent(JsonSerializer.Serialize(
                    new RemotePairHelloInput(Convert.ToBase64String(epkC), Convert.ToBase64String(nC), Convert.ToBase64String(mac)),
                    HostJsonContext.Strict.RemotePairHelloInput), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, hRes.StatusCode);
            var hello = JsonSerializer.Deserialize(await hRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemotePairHelloResponse)!;

            using var peer = RemoteDaemonCrypto.ImportRawUncompressedP256(Convert.FromBase64String(hello.EpkH));
            var secret = ecdh.DeriveRawSecretAgreement(peer.PublicKey);
            var transcript = RemoteDaemonCrypto.ComputePairTranscriptHash(
                hello.HostId, Hfp, hello.TlsMode, tlsBinding, epkC, nC,
                Convert.FromBase64String(hello.EpkH), Convert.FromBase64String(hello.NH));
            var (_, confirmC, aeadKey) = RemoteDaemonCrypto.DerivePairHandshakeSecrets(secret, codeBytes, transcript);

            var devKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spki = Convert.ToBase64String(devKey.ExportSubjectPublicKeyInfo());
            var pop = Convert.ToBase64String(devKey.SignData(
                RemoteDaemonCrypto.BuildPairPopSigInput(hello.HostId, Hfp, transcript),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var env = JsonSerializer.SerializeToUtf8Bytes(
                new RemotePairFinishEnvelope(name, spki, pop), HostJsonContext.Strict.RemotePairFinishEnvelope);
            var (nonce, ct) = RemoteDaemonCrypto.EncryptEnvelope(aeadKey, env, transcript);

            using var fRes = await Http.PostAsync(BaseUrl + "/remote/v1/pair/finish",
                new StringContent(JsonSerializer.Serialize(
                    new RemotePairFinishInput(Convert.ToBase64String(confirmC), Convert.ToBase64String(nonce), Convert.ToBase64String(ct)),
                    HostJsonContext.Strict.RemotePairFinishInput), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, fRes.StatusCode);
            var fin = JsonSerializer.Deserialize(await fRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemotePairFinishResponse)!;

            using var cRes = await Http.PostAsync(BaseUrl + "/remote/v1/auth/challenge",
                new StringContent(JsonSerializer.Serialize(new RemoteAuthChallengeInput(fin.DeviceId!),
                    HostJsonContext.Strict.RemoteAuthChallengeInput), Encoding.UTF8, "application/json"));
            var ch = JsonSerializer.Deserialize(await cRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemoteAuthChallengeResponse)!;
            var clientNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            var devSig = Convert.ToBase64String(devKey.SignData(
                RemoteDaemonCrypto.BuildDeviceChallengeTranscript(
                    ch.HostId, fin.DeviceId!, ch.SessionGen, ch.ChallengeId, ch.ChallengeNonce, clientNonce, tlsBinding),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            using var vRes = await Http.PostAsync(BaseUrl + "/remote/v1/auth/verify",
                new StringContent(JsonSerializer.Serialize(
                    new RemoteAuthVerifyInput(ch.ChallengeId, fin.DeviceId!, ch.SessionGen, clientNonce, devSig),
                    HostJsonContext.Strict.RemoteAuthVerifyInput), Encoding.UTF8, "application/json"));
            var ver = JsonSerializer.Deserialize(await vRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemoteAuthVerifyResponse)!;
            return (fin.DeviceId!, devKey, ver.SessionToken);
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> PostWorkbenchAsync(
            string token, string path, string operation, object input, string? requestId = null, bool confirmed = false)
        {
            var payload = JsonSerializer.Serialize(new
            {
                operation,
                input = JsonSerializer.SerializeToElement(input),
                requestId,
                confirmed
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return (res.StatusCode, doc.RootElement.Clone());
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> PostApproveAsync(string token, RemoteApproveInput input)
        {
            var payload = JsonSerializer.Serialize(input, HostJsonContext.Strict.RemoteApproveInput);
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/remote/v1/workbench/approve")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return (res.StatusCode, doc.RootElement.Clone());
        }

        public async Task<RemotePendingApprovalView?> WaitForPendingAsync(string token, string sessionId, int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get,
                    $"{BaseUrl}/remote/v1/workbench/pending?sessionId={Uri.EscapeDataString(sessionId)}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var res = await Http.SendAsync(req);
                if (res.StatusCode == HttpStatusCode.OK)
                {
                    var reply = JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(),
                        HostJsonContext.Strict.RemotePendingReply);
                    if (reply?.Pending is not null) return reply.Pending;
                }
                await Task.Delay(30);
            }
            return null;
        }

        public async Task<string> CreateRoutedSessionAsync(string token, string? initialLocalAccess = null)
        {
            var sid = Guid.NewGuid().ToString("N");
            Assert.Equal(HttpStatusCode.OK, (await PostWorkbenchAsync(token, "/remote/v1/workbench/command",
                "create", new { session = sid, workspaceId = WorkspaceId })).Status);
            var (_, snap) = await PostWorkbenchAsync(token, "/remote/v1/workbench/query",
                "snapshot", new { session = sid, after = 0 });
            Assert.Equal(HttpStatusCode.OK, (await PostWorkbenchAsync(token, "/remote/v1/workbench/command",
                "route", new
                {
                    session = sid, expected = snap.GetProperty("seq").GetInt64(),
                    model = "remote-approve-model", references = Array.Empty<long>(), external = false
                })).Status);
            if (initialLocalAccess is not null)
            {
                var lSnap = LocalInvoke("snapshot", new { session = sid, after = 0 });
                LocalInvoke("access", new { session = sid, mode = initialLocalAccess, expected = lSnap.GetProperty("seq").GetInt64() }, trusted: true);
            }
            return sid;
        }

        public async Task<string> SubmitRemoteTurnAsync(string token, string sessionId, string text)
        {
            var (_, snap) = await PostWorkbenchAsync(token, "/remote/v1/workbench/query", "snapshot", new { session = sessionId, after = 0 });
            Assert.Equal(HttpStatusCode.OK, (await PostWorkbenchAsync(token, "/remote/v1/workbench/command",
                "draft", new { session = sessionId, version = snap.GetProperty("draftVersion").GetInt64(), text })).Status);
            (_, snap) = await PostWorkbenchAsync(token, "/remote/v1/workbench/query", "snapshot", new { session = sessionId, after = 0 });
            var reqId = Guid.NewGuid().ToString("N");
            var (st, body) = await PostWorkbenchAsync(token, "/remote/v1/workbench/command", "submit", new
            {
                session = sessionId, request = reqId,
                expected = snap.GetProperty("seq").GetInt64(),
                draftVersion = snap.GetProperty("draftVersion").GetInt64(),
                revision = snap.GetProperty("revision").GetString(),
                model = "remote-approve-model", text, write = false
            }, requestId: reqId);
            Assert.Equal(HttpStatusCode.OK, st);
            return body.GetProperty("task").GetString()!;
        }

        public async Task WaitIdleAsync(string sessionId, int timeoutMs = 8000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (!LocalInvoke("snapshot", new { session = sessionId, after = 0 }).GetProperty("busy").GetBoolean())
                    return;
                await Task.Delay(30);
            }
            throw new TimeoutException("Session did not become idle in time.");
        }

        public async Task<ClientWebSocket> ConnectWsAsync(string token, string sessionId)
        {
            var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var x509 = new X509Certificate2(cert);
                return string.Equals(RemoteDaemonPolicy.Sha256Hex(x509.PublicKey.ExportSubjectPublicKeyInfo()),
                    Hfp, StringComparison.Ordinal);
            };
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{Service.BoundPort}/remote/v1/stream"), CancellationToken.None);
            var hello = JsonSerializer.SerializeToUtf8Bytes(new RemoteStreamClientMessage("hello", SessionToken: token),
                HostJsonContext.Compact.RemoteStreamClientMessage);
            await ws.SendAsync(hello, WebSocketMessageType.Text, true, CancellationToken.None);
            Assert.Equal("hello_ok", (await ReceiveWsAsync(ws, TimeSpan.FromSeconds(5)))!.Op);
            var sub = JsonSerializer.SerializeToUtf8Bytes(new RemoteStreamClientMessage("subscribe", SessionId: sessionId, AfterCommittedSeq: 0),
                HostJsonContext.Compact.RemoteStreamClientMessage);
            await ws.SendAsync(sub, WebSocketMessageType.Text, true, CancellationToken.None);
            Assert.Equal("subscribed", (await ReceiveWsAsync(ws, TimeSpan.FromSeconds(5)))!.Op);
            return ws;
        }

        public static async Task<RemoteStreamServerFrame?> ReceiveWsAsync(ClientWebSocket ws, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            var buf = new byte[32 * 1024];
            using var ms = new MemoryStream();
            try
            {
                while (true)
                {
                    var res = await ws.ReceiveAsync(buf, cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buf, 0, res.Count);
                    if (res.EndOfMessage)
                        return JsonSerializer.Deserialize(Encoding.UTF8.GetString(ms.ToArray()),
                            HostJsonContext.Strict.RemoteStreamServerFrame);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                return null;
            }
        }

        public JsonElement LocalInvoke(string op, object input, bool trusted = false)
        {
            var res = Desk.Invoke(op, JsonSerializer.SerializeToElement(input), trusted);
            return JsonSerializer.SerializeToElement(res, AgentJsonContext.GetStrictTypeInfo(res.GetType()));
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Service.DisposeAsync();
            await Desk.DisposeAsync();
            Rearview.Dispose();
            try { if (Directory.Exists(ProfileDir)) Directory.Delete(ProfileDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 1. Multi-Device Strictest Cap Clamping + Remote Access Elevation Guards
    // =========================================================================

    [Fact]
    public async Task MaxModeClamping_AcceptEditsAutoWritesButClampsCommand_MultiDeviceStrictest_AndRemoteElevation()
    {
        await using var h = new ApprovalHarness();
        var (_, _, editTok) = await h.PairAndAuthAsync("Edit-Dev", role: "operator", maxMode: "acceptEdits");
        var (_, _, askTok) = await h.PairAndAuthAsync("Ask-Dev", role: "operator", maxMode: "ask");
        var (_, _, fullTok) = await h.PairAndAuthAsync("Full-Dev", role: "operator", maxMode: "full");

        var sid = await h.CreateRoutedSessionAsync(editTok, initialLocalAccess: "full");

        // Step 1: acceptEdits device triggers write_file (auto-allowed under acceptEdits) + run_command (clamped -> Pending!).
        var file1 = Path.Combine(h.ProjectDir, "auto-edit.txt");
        var file2 = Path.Combine(h.ProjectDir, "strict-clamped.txt");
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("w1", ProjectTools.WriteFile, JsonSerializer.Serialize(new { path = "auto-edit.txt", content = "by-edit-dev" })),
            new ToolCall("c1", ProjectTools.Run, JsonSerializer.Serialize(new { command = "echo ran-after-approve" }))
        ], new Usage(20, 10))));
        // Step 2: after Ask-Dev steers mid-turn and command finishes, model tries another write_file -> MUST pause Pending because strictest cap became ask!
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("w2", ProjectTools.WriteFile, JsonSerializer.Serialize(new { path = "strict-clamped.txt", content = "must-pause" }))
        ], new Usage(20, 10))));
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("all-done", [], new Usage(10, 5))));

        var taskId = await h.SubmitRemoteTurnAsync(editTok, sid, "先写文件再跑命令");

        // Wait for run_command pending; auto-edit.txt MUST already be written because acceptEdits allows file writes!
        var pendingCmd = await h.WaitForPendingAsync(editTok, sid);
        Assert.NotNull(pendingCmd);
        Assert.Equal("command", pendingCmd!.Kind);
        Assert.True(File.Exists(file1), "acceptEdits device must allow write_file while clamping run_command");
        Assert.Equal("acceptEdits", h.Desk.GetRemoteTurnView(sid).EffectiveAccessMode);

        // Remote access elevation checks:
        // a) acceptEdits device attempting to elevate to full -> 403 REMOTE_CAPABILITY_FORBIDDEN.
        var curSeq = h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("seq").GetInt64();
        var (overSt, overBd) = await h.PostWorkbenchAsync(editTok, "/remote/v1/workbench/command",
            "access", new { session = sid, mode = "full", expected = curSeq }, confirmed: true);
        Assert.Equal(HttpStatusCode.Forbidden, overSt);
        Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", overBd.GetProperty("code").GetString());

        // b) full device without confirmed=true -> 400 REMOTE_CONFIRMATION_REQUIRED.
        var (noConfSt, noConfBd) = await h.PostWorkbenchAsync(fullTok, "/remote/v1/workbench/command",
            "access", new { session = sid, mode = "full", expected = curSeq }, confirmed: false);
        Assert.Equal(HttpStatusCode.BadRequest, noConfSt);
        Assert.Equal("REMOTE_CONFIRMATION_REQUIRED", noConfBd.GetProperty("code").GetString());

        // c) stale expected -> 409 STALE_DECISION.
        var (staleSt, staleBd) = await h.PostWorkbenchAsync(fullTok, "/remote/v1/workbench/command",
            "access", new { session = sid, mode = "full", expected = 1L }, confirmed: true);
        Assert.Equal(HttpStatusCode.Conflict, staleSt);
        Assert.Equal("STALE_DECISION", staleBd.GetProperty("code").GetString());

        // Now Ask-Dev (maxMode=ask) steers mid-turn while waiting for action approval -> strictest cap tightens to ask!
        var (_, sSteer0) = await h.PostWorkbenchAsync(askTok, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostWorkbenchAsync(askTok, "/remote/v1/workbench/command", "draft",
            new { session = sid, version = sSteer0.GetProperty("draftVersion").GetInt64(), text = "请收紧到逐项确认" });
        var (_, sSteer) = await h.PostWorkbenchAsync(askTok, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        var steerReq = Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.OK, (await h.PostWorkbenchAsync(askTok, "/remote/v1/workbench/command", "steer", new
        {
            session = sid, task = taskId, request = steerReq,
            draftVersion = sSteer.GetProperty("draftVersion").GetInt64(),
            revision = sSteer.GetProperty("revision").GetString(),
            text = "请收紧到逐项确认"
        }, requestId: steerReq)).Status);
        Assert.Equal("ask", h.Desk.GetRemoteTurnView(sid).EffectiveAccessMode);

        // Re-fetch pending (seq advanced by steer) and approve the command remotely.
        var refreshedCmd = await h.WaitForPendingAsync(editTok, sid);
        Assert.NotNull(refreshedCmd);
        var (apprSt, _) = await h.PostApproveAsync(editTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, refreshedCmd!.DecisionId,
            Approve: true, ExpectedKind: "command", ExpectedSeq: refreshedCmd.ExpectedSeq,
            PayloadSha256: refreshedCmd.PayloadSha256));
        Assert.Equal(HttpStatusCode.OK, apprSt);

        // Step 2's write_file MUST now stop in Pending (because Ask-Dev tightened the turn cap to ask)!
        var pendingWrite2 = await h.WaitForPendingAsync(askTok, sid);
        Assert.NotNull(pendingWrite2);
        Assert.Equal("fileCreate", pendingWrite2!.Kind);
        Assert.False(File.Exists(file2), "Multi-device strictest cap (ask) must hold subsequent write_file in Pending");

        // Approve write_file with carried mode=acceptEdits from Ask-Dev -> 403 REMOTE_CAPABILITY_FORBIDDEN.
        var (carryOverSt, carryOverBd) = await h.PostApproveAsync(askTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pendingWrite2.DecisionId,
            Approve: true, ExpectedKind: "fileCreate", ExpectedSeq: pendingWrite2.ExpectedSeq,
            PayloadSha256: pendingWrite2.PayloadSha256, Mode: "acceptEdits", Confirmed: true));
        Assert.Equal(HttpStatusCode.Forbidden, carryOverSt);
        Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", carryOverBd.GetProperty("code").GetString());

        // Approve write_file with carried mode=acceptEdits from Edit-Dev WITHOUT confirmed=true -> 400 REMOTE_CONFIRMATION_REQUIRED.
        var (carryNoConfSt, carryNoConfBd) = await h.PostApproveAsync(editTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pendingWrite2.DecisionId,
            Approve: true, ExpectedKind: "fileCreate", ExpectedSeq: pendingWrite2.ExpectedSeq,
            PayloadSha256: pendingWrite2.PayloadSha256, Mode: "acceptEdits", Confirmed: false));
        Assert.Equal(HttpStatusCode.BadRequest, carryNoConfSt);
        Assert.Equal("REMOTE_CONFIRMATION_REQUIRED", carryNoConfBd.GetProperty("code").GetString());

        // Approve cleanly -> file written and turn finishes.
        var (ok2St, _) = await h.PostApproveAsync(editTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pendingWrite2.DecisionId,
            Approve: true, ExpectedKind: "fileCreate", ExpectedSeq: pendingWrite2.ExpectedSeq,
            PayloadSha256: pendingWrite2.PayloadSha256, Mode: "acceptEdits", Confirmed: true));
        Assert.Equal(HttpStatusCode.OK, ok2St);
        await h.WaitIdleAsync(sid);
        Assert.True(File.Exists(file2));
    }

    // =========================================================================
    // 2. Concurrent Dual-Device Atomic Barrier Approval (Real Command == 1)
    //    + Stream Broadcast + Journal & Rearview Dual Audit Trails
    // =========================================================================

    [Fact]
    public async Task ConcurrentDualDeviceApproval_RealSandboxCommandRunsStrictlyOnce_AndAuditsJournalAndRearview()
    {
        await using var h = new ApprovalHarness();
        var (dev1Id, _, tok1) = await h.PairAndAuthAsync("Phone-A", role: "operator", maxMode: "ask");
        var (_, _, tok2) = await h.PairAndAuthAsync("Laptop-B", role: "operator", maxMode: "ask");
        var (_, _, viewerTok) = await h.PairAndAuthAsync("Viewer-C", role: "viewer", maxMode: "ask");

        var sid = await h.CreateRoutedSessionAsync(tok1, initialLocalAccess: "ask");
        var counterFile = Path.Combine(h.ProjectDir, "exec-count.log");

        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("cmd-once", ProjectTools.Run,
                JsonSerializer.Serialize(new { command = "echo EXEC_MARK >> exec-count.log" }))
        ], new Usage(20, 10))));
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("done", [], new Usage(10, 5))));

        using var wsWatch = await h.ConnectWsAsync(viewerTok, sid);
        var taskId = await h.SubmitRemoteTurnAsync(tok1, sid, "运行计数命令");
        var pending = await h.WaitForPendingAsync(tok1, sid);
        Assert.NotNull(pending);
        Assert.Equal("command", pending!.Kind);

        // Guard checks BEFORE winning approval:
        // 1) Missing required binding field -> 400 REMOTE_CONFIRMATION_REQUIRED.
        var (missSt, missBd) = await h.PostApproveAsync(tok1, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pending.DecisionId,
            Approve: true, ExpectedKind: "command", ExpectedSeq: pending.ExpectedSeq, PayloadSha256: ""));
        Assert.Equal(HttpStatusCode.BadRequest, missSt);
        Assert.Equal("REMOTE_CONFIRMATION_REQUIRED", missBd.GetProperty("code").GetString());

        // 2) Tampered payloadSha256 -> 409 STALE_DECISION (leaves pending untouched).
        var (badShaSt, badShaBd) = await h.PostApproveAsync(tok1, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pending.DecisionId,
            Approve: true, ExpectedKind: "command", ExpectedSeq: pending.ExpectedSeq,
            PayloadSha256: new string('0', 64)));
        Assert.Equal(HttpStatusCode.Conflict, badShaSt);
        Assert.Equal("STALE_DECISION", badShaBd.GetProperty("code").GetString());

        // 3) Viewer trying to approve -> 403 REMOTE_ROLE_FORBIDDEN.
        var (vSt, vBd) = await h.PostApproveAsync(viewerTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pending.DecisionId,
            Approve: true, ExpectedKind: "command", ExpectedSeq: pending.ExpectedSeq, PayloadSha256: pending.PayloadSha256));
        Assert.Equal(HttpStatusCode.Forbidden, vSt);
        Assert.Equal("REMOTE_ROLE_FORBIDDEN", vBd.GetProperty("code").GetString());

        // 4) Revise -> 403 REMOTE_CAPABILITY_FORBIDDEN.
        var (revSt, revBd) = await h.PostApproveAsync(tok1, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pending.DecisionId,
            Approve: false, ExpectedKind: "command", ExpectedSeq: pending.ExpectedSeq,
            PayloadSha256: pending.PayloadSha256, Revise: "改一下命令"));
        Assert.Equal(HttpStatusCode.Forbidden, revSt);
        Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", revBd.GetProperty("code").GetString());

        // 5) Dual-device Barrier race: Phone-A and Laptop-B simultaneously approve the EXACT same pending card!
        using var barrier = new Barrier(2);
        var t1 = Task.Run(async () =>
        {
            barrier.SignalAndWait();
            return await h.PostApproveAsync(tok1, new RemoteApproveInput(
                Guid.NewGuid().ToString("N"), sid, taskId, pending.DecisionId,
                Approve: true, ExpectedKind: "command", ExpectedSeq: pending.ExpectedSeq, PayloadSha256: pending.PayloadSha256));
        });
        var t2 = Task.Run(async () =>
        {
            barrier.SignalAndWait();
            return await h.PostApproveAsync(tok2, new RemoteApproveInput(
                Guid.NewGuid().ToString("N"), sid, taskId, pending.DecisionId,
                Approve: true, ExpectedKind: "command", ExpectedSeq: pending.ExpectedSeq, PayloadSha256: pending.PayloadSha256));
        });
        var results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        // Exactly ONE winner (replayed=false) and ONE idempotent replay (replayed=true).
        Assert.Equal(1, results.Count(r => !r.Body.GetProperty("replayed").GetBoolean()));
        Assert.Equal(1, results.Count(r => r.Body.GetProperty("replayed").GetBoolean()));

        // Late opposite decision (Reject after Approved) -> 409 STALE_DECISION.
        var (lateRejSt, lateRejBd) = await h.PostApproveAsync(tok2, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pending.DecisionId,
            Approve: false, ExpectedKind: "command", ExpectedSeq: pending.ExpectedSeq, PayloadSha256: pending.PayloadSha256));
        Assert.Equal(HttpStatusCode.Conflict, lateRejSt);
        Assert.Equal("STALE_DECISION", lateRejBd.GetProperty("code").GetString());

        await h.WaitIdleAsync(sid);

        // Real sandbox command executed STRICTLY ONCE!
        Assert.True(File.Exists(counterFile));
        var lines = File.ReadAllLines(counterFile).Where(l => l.Contains("EXEC_MARK", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines);

        // Sibling WS stream must have received decisionResolved broadcast.
        var sawResolvedFrame = false;
        var sw = Stopwatch.StartNew();
        while (!sawResolvedFrame && sw.Elapsed < TimeSpan.FromSeconds(3))
        {
            var frame = await ApprovalHarness.ReceiveWsAsync(wsWatch, TimeSpan.FromSeconds(1));
            if (frame is null) break;
            if (frame.Op == "decisionResolved" && frame.PendingDecisionId == pending.DecisionId && frame.Kind == "approved")
                sawResolvedFrame = true;
        }
        Assert.True(sawResolvedFrame, "Other online devices must receive decisionResolved stream broadcast");

        // Audit trail 1: Journal contains deviceId/deviceName/gen/decision/sha256.
        var finalSnap = h.LocalInvoke("snapshot", new { session = sid, after = 0 });
        var approvalNote = finalSnap.GetProperty("history").EnumerateArray()
            .Select(e => e.GetProperty("item"))
            .First(i => i.GetProperty("kind").GetString() == "actionApproved")
            .GetProperty("text").GetString()!;
        Assert.Contains("decision=" + pending.DecisionId, approvalNote);
        Assert.Contains("sha256=" + pending.PayloadSha256[..12], approvalNote);
        Assert.Contains("gen=", approvalNote);
        Assert.True(approvalNote.Contains(dev1Id) || approvalNote.Contains("Laptop-B"));

        // Audit trail 2: RearviewLedger contains local correlation (SessionId + DecisionId) and strictly closed public 4-column waypoint!
        var rvEntries = h.Rearview.ReadEntries();
        var matched = rvEntries.FirstOrDefault(e => e.SessionId == sid && e.OperationId == pending.DecisionId);
        Assert.NotNull(matched);
        var pub = matched!.ToPublic();
        Assert.Equal(["tool_write"], pub.Chain);
        Assert.Equal("✓", pub.Mark);
        Assert.DoesNotContain("Phone-A", JsonSerializer.Serialize(pub));
        Assert.DoesNotContain("Laptop-B", JsonSerializer.Serialize(pub));
    }

    // =========================================================================
    // 3. ProjectPlan Approval Triggers Clamping + SandboxRelax + M7 Restriction
    // =========================================================================

    [Fact]
    public async Task ProjectPlanApproval_InheritsRemoteClamping_AndSandboxRelaxAndM7GuardsEnforced()
    {
        await using var h = new ApprovalHarness();
        var (_, _, askTok) = await h.PairAndAuthAsync("Ask-Op", role: "operator", maxMode: "ask");
        var (_, _, fullTok) = await h.PairAndAuthAsync("Full-Op", role: "operator", maxMode: "full");

        // Part A: ProjectPlan approval triggers clamping on derived execution turn!
        var sid = await h.CreateRoutedSessionAsync(askTok, initialLocalAccess: "plan");
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("plan1", ProjectPlan.Tool, JsonSerializer.Serialize(new
            {
                goal = "创建验证文件",
                criteria = new[] { "存在 plan-out.txt" },
                outOfScope = new[] { "不修改 README" },
                plannedFiles = new[] { "plan-out.txt" },
                verifyCommands = Array.Empty<string>()
            }))
        ], new Usage(20, 10))));
        // Derived execution turn tries write_file -> MUST stop Pending because Ask-Op approved plan with mode=ask!
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("pw1", ProjectTools.WriteFile, JsonSerializer.Serialize(new { path = "plan-out.txt", content = "from-plan" }))
        ], new Usage(20, 10))));
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("plan-finished", [], new Usage(10, 5))));

        var planTask = await h.SubmitRemoteTurnAsync(askTok, sid, "先起草计划");
        var pendingPlan = await h.WaitForPendingAsync(askTok, sid);
        Assert.NotNull(pendingPlan);
        Assert.Equal("projectPlan", pendingPlan!.Kind);

        // Missing mode on projectPlan approve -> 400 REMOTE_CONFIRMATION_REQUIRED.
        var (noModeSt, noModeBd) = await h.PostApproveAsync(askTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, planTask, pendingPlan.DecisionId,
            Approve: true, ExpectedKind: "projectPlan", ExpectedSeq: pendingPlan.ExpectedSeq,
            PayloadSha256: pendingPlan.PayloadSha256, Mode: null));
        Assert.Equal(HttpStatusCode.BadRequest, noModeSt);
        Assert.Equal("REMOTE_CONFIRMATION_REQUIRED", noModeBd.GetProperty("code").GetString());

        // Exceeding device maxMode (ask device approving plan into acceptEdits) -> 403 REMOTE_CAPABILITY_FORBIDDEN.
        var (overPlanSt, overPlanBd) = await h.PostApproveAsync(askTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, planTask, pendingPlan.DecisionId,
            Approve: true, ExpectedKind: "projectPlan", ExpectedSeq: pendingPlan.ExpectedSeq,
            PayloadSha256: pendingPlan.PayloadSha256, Mode: "acceptEdits"));
        Assert.Equal(HttpStatusCode.Forbidden, overPlanSt);
        Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", overPlanBd.GetProperty("code").GetString());

        // Approve projectPlan with mode=ask -> derived execution turn starts AND stays Clamped!
        var (planOkSt, planOkBd) = await h.PostApproveAsync(askTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, planTask, pendingPlan.DecisionId,
            Approve: true, ExpectedKind: "projectPlan", ExpectedSeq: pendingPlan.ExpectedSeq,
            PayloadSha256: pendingPlan.PayloadSha256, Mode: "ask"));
        Assert.Equal(HttpStatusCode.OK, planOkSt);
        var execTaskId = planOkBd.GetProperty("executionTaskId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(execTaskId));

        var clampState = h.Desk.GetRemoteTurnView(sid);
        Assert.Equal("clamped", clampState.TurnState);
        Assert.Equal("ask", clampState.EffectiveAccessMode);

        // Derived turn's write_file stops in Pending -> approve and finish.
        var pendingWrite = await h.WaitForPendingAsync(askTok, sid);
        Assert.NotNull(pendingWrite);
        Assert.Equal("fileCreate", pendingWrite!.Kind);
        Assert.Equal(HttpStatusCode.OK, (await h.PostApproveAsync(askTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, execTaskId, pendingWrite.DecisionId,
            Approve: true, ExpectedKind: "fileCreate", ExpectedSeq: pendingWrite.ExpectedSeq,
            PayloadSha256: pendingWrite.PayloadSha256))).Status);
        await h.WaitIdleAsync(sid);
        Assert.True(File.Exists(Path.Combine(h.ProjectDir, "plan-out.txt")));

        // Part B: M7 local external CLI session rejects remote mutations with 403 REMOTE_EXECUTOR_RESTRICTED.
        var m7Sid = Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.OK, (await h.PostWorkbenchAsync(fullTok, "/remote/v1/workbench/command",
            "create", new { session = m7Sid, workspaceId = h.WorkspaceId })).Status);
        var m7Snap = h.LocalInvoke("snapshot", new { session = m7Sid, after = 0 });
        var localAgentId = LocalAgents.Prefix + LocalAgents.All[0].Id;
        // Remote route to local external CLI is blocked directly.
        var (m7RouteSt, m7RouteBd) = await h.PostWorkbenchAsync(fullTok, "/remote/v1/workbench/command",
            "route", new
            {
                session = m7Sid, expected = m7Snap.GetProperty("seq").GetInt64(),
                model = localAgentId, references = Array.Empty<long>(), external = false
            });
        Assert.Equal(HttpStatusCode.Forbidden, m7RouteSt);
        Assert.Equal("REMOTE_EXECUTOR_RESTRICTED", m7RouteBd.GetProperty("code").GetString());

        // Even if locally routed to local external CLI (External=true), remote draft/submit/access are blocked with REMOTE_EXECUTOR_RESTRICTED.
        h.LocalInvoke("route", new
        {
            session = m7Sid, expected = m7Snap.GetProperty("seq").GetInt64(),
            model = localAgentId, references = Array.Empty<long>(), external = true
        }, trusted: true);
        var (m7DraftSt, m7DraftBd) = await h.PostWorkbenchAsync(fullTok, "/remote/v1/workbench/command",
            "draft", new { session = m7Sid, version = 0, text = "should block" });
        Assert.Equal(HttpStatusCode.Forbidden, m7DraftSt);
        Assert.Equal("REMOTE_EXECUTOR_RESTRICTED", m7DraftBd.GetProperty("code").GetString());
    }

    // =========================================================================
    // 4. Device Revocation Linkage: Void Steers, Stop Turn, Supersede Pending,
    //    Preserve Running Background Command, Zero Post-Revoke Local Auto-Release
    // =========================================================================

    [Fact]
    public async Task RevokingDevice_VoidsSteers_StopsTurn_SupersedesPending_PreservesRunningCommand_AndBlocksLocalFullRelease()
    {
        await using var h = new ApprovalHarness();
        var (revokedDevId, _, revokedTok) = await h.PairAndAuthAsync("Stolen-Phone", role: "operator", maxMode: "full");
        var (_, _, watchTok) = await h.PairAndAuthAsync("Watch-Tab", role: "viewer", maxMode: "ask");

        var sid = await h.CreateRoutedSessionAsync(revokedTok, initialLocalAccess: "ask");
        var forbiddenFile = Path.Combine(h.ProjectDir, "must-never-write-after-revoke.txt");

        // Model starts a background sleep command (approved first), then proposes a write_file that pauses Pending!
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("bg1", ProjectTools.Run,
                JsonSerializer.Serialize(new { command = "sleep 25", runInBackground = true }))
        ], new Usage(20, 10))));
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("w-rev", ProjectTools.WriteFile,
                JsonSerializer.Serialize(new { path = "must-never-write-after-revoke.txt", content = "forbidden" }))
        ], new Usage(20, 10))));

        using var wsWatch = await h.ConnectWsAsync(watchTok, sid);
        var taskId = await h.SubmitRemoteTurnAsync(revokedTok, sid, "启动后台命令再写文件");

        // Approve the background command first (full device).
        var pendingBg = await h.WaitForPendingAsync(revokedTok, sid);
        Assert.NotNull(pendingBg);
        Assert.Equal("command", pendingBg!.Kind);
        Assert.Equal(HttpStatusCode.OK, (await h.PostApproveAsync(revokedTok, new RemoteApproveInput(
            Guid.NewGuid().ToString("N"), sid, taskId, pendingBg.DecisionId,
            Approve: true, ExpectedKind: "command", ExpectedSeq: pendingBg.ExpectedSeq, PayloadSha256: pendingBg.PayloadSha256))).Status);

        // Wait until write_file pauses Pending while background sleep 25 is running.
        var pendingWrite = await h.WaitForPendingAsync(revokedTok, sid);
        Assert.NotNull(pendingWrite);
        Assert.Equal("fileCreate", pendingWrite!.Kind);

        // Queue a steer from Stolen-Phone while waiting for action approval!
        var (_, s0) = await h.PostWorkbenchAsync(revokedTok, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostWorkbenchAsync(revokedTok, "/remote/v1/workbench/command", "draft",
            new { session = sid, version = s0.GetProperty("draftVersion").GetInt64(), text = "被吊销设备的排队插话" });
        var (_, s1) = await h.PostWorkbenchAsync(revokedTok, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        var steerReq = Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.OK, (await h.PostWorkbenchAsync(revokedTok, "/remote/v1/workbench/command", "steer", new
        {
            session = sid, task = taskId, request = steerReq,
            draftVersion = s1.GetProperty("draftVersion").GetInt64(),
            revision = s1.GetProperty("revision").GetString(),
            text = "被吊销设备的排队插话"
        }, requestId: steerReq)).Status);

        // Now REVOKE Stolen-Phone!
        await h.Service.RevokeDeviceAsync(revokedDevId, new RemoteDaemonRevokeInput(Confirmed: true));
        await h.WaitIdleAsync(sid);

        // 1) Steer was voided with REMOTE_DEVICE_REVOKED, pending decision superseded, and forbiddenFile NOT written.
        Assert.False(File.Exists(forbiddenFile), "Revoked device pending write must NEVER execute");
        var snapAfter = h.LocalInvoke("snapshot", new { session = sid, after = 0 });
        var historyKinds = snapAfter.GetProperty("history").EnumerateArray()
            .Select(e => (Kind: e.GetProperty("item").GetProperty("kind").GetString(),
                          Code: e.GetProperty("item").TryGetProperty("code", out var c) ? c.GetString() : null))
            .ToArray();
        Assert.Contains(historyKinds, x => x.Kind == "steerNotDelivered" && x.Code == "REMOTE_DEVICE_REVOKED");
        Assert.Contains(historyKinds, x => x.Kind == "actionDenied" && x.Code == "REMOTE_DEVICE_REVOKED");

        // 2) Already-started background command was NOT force-killed and is listed for manual stop!
        var preserved = h.Desk.ListRevokedPreservedCommands();
        Assert.Single(preserved);
        Assert.True(preserved[0].Running, "Already-started command must NOT be force-killed on device revoke");
        var listed = Assert.Single(h.Service.PreservedCommands().Commands);
        Assert.Equal(preserved[0].ResourceId, listed.Id);
        Assert.True(listed.Running);
        Assert.Equal("NOT_FOUND", (await Assert.ThrowsAsync<HostError>(() => h.Service.StopPreservedCommandAsync("missing"))).Code);

        // 3) Owner switching local access to Full AFTER revoke MUST NOT execute the superseded write!
        h.LocalInvoke("access", new
        {
            session = sid, mode = "full", expected = snapAfter.GetProperty("seq").GetInt64()
        }, trusted: true);
        await Task.Delay(150);
        Assert.False(File.Exists(forbiddenFile), "Switching local access to Full after revoke must keep unapproved write count == 0");

        // 4) Owner manually stops the preserved background command cleanly.
        Assert.True(await h.Desk.StopRevokedPreservedCommandAsync(preserved[0].ResourceId));
        var afterStop = h.Desk.ListRevokedPreservedCommands();
        Assert.False(afterStop[0].Running);
    }
}
