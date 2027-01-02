using System.Net.Sockets;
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
using Longe.Agent.Core.Ports;
using Longe.Agent.Ports;
using Longe.Core;
using Longe.Host;
using Longe.Relay;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// M18 (#426, D-141, Host R-108, Workbench R-73..R-75).
/// Full verification of transport-independent remote workbench operations, Q7 content boundaries,
/// pure-read side-effect invariance, WebSocket (/remote/v1/stream) &amp; HTTPS chunked NDJSON (/remote/v1/events)
/// 3-cursor streaming, all 6 fault injections, and #426 ask-cap clamping + Q8 local same-mode release.
/// </summary>
public sealed class RemoteWorkbenchStreamTests
{
    private sealed class ScriptedRemoteModel : IModel
    {
        private readonly ConcurrentQueue<Func<Turn, Action<string>, CancellationToken, Task<Completion>>> scripts = new();
        private int callCount;

        public ModelProfile Profile { get; } = new(
            Id: "remote-test-model",
            Label: "Remote Test Model",
            Destination: "local://test",
            External: false,
            Capacity: 128 * 1024,
            Reserve: 4096,
            SupportsTools: true,
            Dialogue: true);

        public int CallCount => Volatile.Read(ref callCount);

        public void Enqueue(Func<Turn, Action<string>, CancellationToken, Task<Completion>> handler)
            => scripts.Enqueue(handler);

        public async Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            Interlocked.Increment(ref callCount);
            if (!scripts.TryDequeue(out var handler))
                return new Completion("default-ok", [], new Usage(10, 5));
            return await handler(turn, onText, token).ConfigureAwait(false);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public string ProfileDir { get; }
        public string ProjectA { get; }
        public string ProjectB { get; }
        public string WorkspaceA { get; }
        public string WorkspaceB { get; }
        public ScriptedRemoteModel Model { get; }
        public AgentDesk Desk { get; }
        public RemoteDaemonService Service { get; }
        public HttpClient Http { get; }
        public string BaseUrl { get; }
        public string Hfp { get; }

        public Harness(int streamQueueCapacity = RemoteStreamLimits.MaxPendingQueueFrames, bool enforceAskOnlyCap = true)
        {
            ProfileDir = Path.Combine(Path.GetTempPath(), "longe-m18-wb-" + Guid.NewGuid().ToString("N"));
            DevelopmentProfile.InitializeHost(ProfileDir);
            ProjectA = Path.Combine(ProfileDir, "proj-alpha");
            ProjectB = Path.Combine(ProfileDir, "proj-beta");
            Directory.CreateDirectory(ProjectA);
            Directory.CreateDirectory(ProjectB);
            File.WriteAllText(Path.Combine(ProjectA, "README.md"), "# Alpha\nhello alpha\n");
            File.WriteAllText(Path.Combine(ProjectB, "README.md"), "# Beta\nhello beta\n");

            var storeDir = Path.Combine(ProfileDir, "workbench-sessions-v1");
            Directory.CreateDirectory(storeDir);

            Model = new ScriptedRemoteModel();
            var binding = new DeskBinding(
                "signed@owner",
                storeDir,
                1,
                "pkg-m18",
                ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
                "doc-v1",
                (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
            Desk = new AgentDesk(binding, [new PracticeModel(), Model], workspaceTools: true);
            WorkspaceA = Desk.AuthorizeProjectFolder(ProjectA);
            WorkspaceB = Desk.AuthorizeProjectFolder(ProjectB);

            var memSecrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var daemonStore = new RemoteDaemonStore(ProfileDir);
            var identity = new RemoteHostIdentityManager(ProfileDir, TimeProvider.System, memSecrets.Open);
            Service = new RemoteDaemonService(
                daemonStore,
                identity,
                borrowDesk: () => (Desk, null),
                enforceAskOnlyCap: enforceAskOnlyCap,
                streamQueueCapacity: streamQueueCapacity);

            Service.EnableAsync(new RemoteDaemonEnableInput(
                ListenAddress: "127.0.0.1:0",
                AdvertiseAddress: "127.0.0.1:17311",
                HostName: "m18-test-host",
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
                        return string.Equals(
                            RemoteDaemonPolicy.Sha256Hex(x509.PublicKey.ExportSubjectPublicKeyInfo()),
                            Hfp,
                            StringComparison.Ordinal);
                    }
                }
            });
        }

        public async Task<(string DeviceId, ECDsa Key, string Token, string HostPub)> PairAndAuthAsync(
            string deviceName,
            string role = "operator",
            string maxMode = "ask",
            string[]? allowedWorkspaces = null)
        {
            var ticket = Service.CreatePairing(new RemoteDaemonPairInput(
                Role: role,
                MaxMode: maxMode,
                AllowedWorkspaces: allowedWorkspaces,
                RequireConfirm: false));

            var code = RelayProtocol.ParsePairingFragment(ticket.Fragment);
            var codeBytes = RelayProtocol.DecodePairingCode(code);
            using var clientEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var epkC = RemoteDaemonCrypto.ExportRawUncompressedP256(clientEcdh);
            var nC = RandomNumberGenerator.GetBytes(32);
            var tlsBinding = RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Pinned, Hfp, null);
            var helloMac = RemoteDaemonCrypto.ComputeHelloMac(codeBytes, epkC, nC, Hfp, tlsBinding);

            var helloBody = JsonSerializer.Serialize(
                new RemotePairHelloInput(Convert.ToBase64String(epkC), Convert.ToBase64String(nC), Convert.ToBase64String(helloMac)),
                HostJsonContext.Strict.RemotePairHelloInput);
            using var helloRes = await Http.PostAsync(BaseUrl + "/remote/v1/pair/hello",
                new StringContent(helloBody, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, helloRes.StatusCode);
            var hello = JsonSerializer.Deserialize(await helloRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemotePairHelloResponse)!;

            var epkH = Convert.FromBase64String(hello.EpkH);
            var nH = Convert.FromBase64String(hello.NH);
            using var hostPeer = RemoteDaemonCrypto.ImportRawUncompressedP256(epkH);
            var secret = clientEcdh.DeriveRawSecretAgreement(hostPeer.PublicKey);
            var transcript = RemoteDaemonCrypto.ComputePairTranscriptHash(
                hello.HostId, Hfp, hello.TlsMode, tlsBinding, epkC, nC, epkH, nH);
            var (_, confirmC, aeadKey) = RemoteDaemonCrypto.DerivePairHandshakeSecrets(secret, codeBytes, transcript);

            var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var devicePubSpki = Convert.ToBase64String(deviceKey.ExportSubjectPublicKeyInfo());
            var popSig = Convert.ToBase64String(deviceKey.SignData(
                RemoteDaemonCrypto.BuildPairPopSigInput(hello.HostId, Hfp, transcript),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var env = JsonSerializer.SerializeToUtf8Bytes(
                new RemotePairFinishEnvelope(deviceName, devicePubSpki, popSig),
                HostJsonContext.Strict.RemotePairFinishEnvelope);
            var (nonce, ct) = RemoteDaemonCrypto.EncryptEnvelope(aeadKey, env, transcript);

            using var finRes = await Http.PostAsync(BaseUrl + "/remote/v1/pair/finish",
                new StringContent(JsonSerializer.Serialize(
                    new RemotePairFinishInput(Convert.ToBase64String(confirmC), Convert.ToBase64String(nonce), Convert.ToBase64String(ct)),
                    HostJsonContext.Strict.RemotePairFinishInput), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, finRes.StatusCode);
            var fin = JsonSerializer.Deserialize(await finRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemotePairFinishResponse)!;

            var token = await AuthTokenAsync(fin.DeviceId!, deviceKey, hello.HostPub);
            return (fin.DeviceId!, deviceKey, token, hello.HostPub);
        }

        public async Task<string> AuthTokenAsync(string deviceId, ECDsa deviceKey, string hostPub)
        {
            using var cRes = await Http.PostAsync(BaseUrl + "/remote/v1/auth/challenge",
                new StringContent(JsonSerializer.Serialize(new RemoteAuthChallengeInput(deviceId),
                    HostJsonContext.Strict.RemoteAuthChallengeInput), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, cRes.StatusCode);
            var ch = JsonSerializer.Deserialize(await cRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemoteAuthChallengeResponse)!;

            var tlsBinding = RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Pinned, Hfp, null);
            var clientNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            var devSigInput = RemoteDaemonCrypto.BuildDeviceChallengeTranscript(
                ch.HostId, deviceId, ch.SessionGen, ch.ChallengeId, ch.ChallengeNonce, clientNonce, tlsBinding);
            var devSig = Convert.ToBase64String(deviceKey.SignData(
                devSigInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

            using var vRes = await Http.PostAsync(BaseUrl + "/remote/v1/auth/verify",
                new StringContent(JsonSerializer.Serialize(
                    new RemoteAuthVerifyInput(ch.ChallengeId, deviceId, ch.SessionGen, clientNonce, devSig),
                    HostJsonContext.Strict.RemoteAuthVerifyInput), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, vRes.StatusCode);
            var v = JsonSerializer.Deserialize(await vRes.Content.ReadAsStringAsync(),
                HostJsonContext.Strict.RemoteAuthVerifyResponse)!;
            return v.SessionToken;
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> PostRemoteAsync(
            string token, string path, string operation, object input, string? requestId = null, bool confirmed = false)
        {
            var inputEl = JsonSerializer.SerializeToElement(input);
            var payload = JsonSerializer.Serialize(new
            {
                operation,
                input = inputEl,
                requestId,
                confirmed
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            return (res.StatusCode, doc.RootElement.Clone());
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> GetRemoteAsync(string token, string path)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            return (res.StatusCode, doc.RootElement.Clone());
        }

        public async Task<ClientWebSocket> ConnectWsAsync(string token)
        {
            var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var x509 = new X509Certificate2(cert);
                return string.Equals(
                    RemoteDaemonPolicy.Sha256Hex(x509.PublicKey.ExportSubjectPublicKeyInfo()),
                    Hfp, StringComparison.Ordinal);
            };
            await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{Service.BoundPort}/remote/v1/stream"), CancellationToken.None);
            await SendWsAsync(ws, new RemoteStreamClientMessage("hello", SessionToken: token));
            var helloOk = await ReceiveWsAsync(ws, TimeSpan.FromSeconds(5));
            Assert.NotNull(helloOk);
            Assert.Equal("hello_ok", helloOk!.Op);
            return ws;
        }

        public static Task SendWsAsync(ClientWebSocket ws, RemoteStreamClientMessage msg)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, HostJsonContext.Compact.RemoteStreamClientMessage);
            return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
        }

        public static async Task<RemoteStreamServerFrame?> ReceiveWsAsync(ClientWebSocket ws, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            var buf = new byte[64 * 1024];
            using var ms = new MemoryStream();
            try
            {
                while (true)
                {
                    var res = await ws.ReceiveAsync(buf, cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buf, 0, res.Count);
                    if (res.EndOfMessage)
                    {
                        var text = Encoding.UTF8.GetString(ms.ToArray());
                        return JsonSerializer.Deserialize(text, HostJsonContext.Strict.RemoteStreamServerFrame);
                    }
                }
            }
            catch (WebSocketException)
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
            try { if (Directory.Exists(ProfileDir)) Directory.Delete(ProfileDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 1. Default-Deny Whitelist Unit Tests (Port 6 + DesktopOperationPolicy)
    // =========================================================================

    [Fact]
    public void RemoteWhitelist_EnforcesClosedReadWriteSets_AndDeniesHostExclusiveOperations()
    {
        var auth = DefaultOperationWhitelistAuthorizer.Instance;
        string[] queryVerbs = ["list", "snapshot", "lookup", "search", "files", "attachment", "materialCard", "memoryList", "output"];
        string[] commandVerbs =
        [
            "create", "fork", "organize", "draft", "attach", "detach", "erase",
            "submit", "void", "steer", "stop", "answer", "route", "access",
            "compress", "memorySave", "memoryDelete"
        ];
        string[] hostExclusive =
        [
            "providers", "provider", "grant", "revoke", "select", "editor", "project", "picker",
            "webSettings", "webSettingsChange", "leadConfigure", "leadDispatch", "leadStop",
            "legionScan", "legionConfirm", "legionVerify", "legionAdopt", "taskBoard", "taskBoardAuth",
            "resourceGrant", "resourceRevoke", "resourceWriteGrant", "resourceWriteRevoke",
            "hostVerify", "hostVerifyPreview", "coldReviewStart", "normsCheckupStart", "reconcile", "connection"
        ];

        foreach (var q in queryVerbs)
        {
            Assert.True(DesktopOperationPolicy.TryMapRemote(q, isOperator: false, out var vActor, out var vOp));
            Assert.Equal(OperationActorKind.RemoteViewer, vActor);
            Assert.True(auth.IsAllowed(vActor, vOp));

            Assert.True(DesktopOperationPolicy.TryMapRemote(q, isOperator: true, out var oActor, out var oOp));
            Assert.Equal(OperationActorKind.RemoteOperator, oActor);
            Assert.True(auth.IsAllowed(oActor, oOp));
        }

        foreach (var cmd in commandVerbs)
        {
            Assert.True(DesktopOperationPolicy.TryMapRemote(cmd, isOperator: false, out var vActor, out var vOp));
            Assert.False(auth.IsAllowed(vActor, vOp), $"viewer must be denied command '{cmd}'");

            Assert.True(DesktopOperationPolicy.TryMapRemote(cmd, isOperator: true, out var oActor, out var oOp));
            Assert.True(auth.IsAllowed(oActor, oOp), $"operator must be allowed command '{cmd}'");
        }

        foreach (var forbidden in hostExclusive)
        {
            Assert.False(DesktopOperationPolicy.TryMapRemote(forbidden, isOperator: false, out _, out _),
                $"host-only '{forbidden}' must not map for viewer");
            Assert.False(DesktopOperationPolicy.TryMapRemote(forbidden, isOperator: true, out _, out _),
                $"host-only '{forbidden}' must not map for operator");
        }
    }

    // =========================================================================
    // 2. End-to-End Operator/Viewer/Workspace/Q7 + Pure-Read Zero-Side-Effects
    // =========================================================================

    [Fact]
    public async Task RemoteWorkbench_OperatorFullFlow_ViewerReadOnly_Q7Boundaries_AndPureReadZeroSideEffects()
    {
        await using var h = new Harness();
        var (_, _, opToken, _) = await h.PairAndAuthAsync("Op-Phone", role: "operator", maxMode: "ask");
        var (_, _, viewerToken, _) = await h.PairAndAuthAsync("Viewer-Tab", role: "viewer", maxMode: "ask");
        var (_, _, scopedToken, _) = await h.PairAndAuthAsync("Scoped-Op", role: "operator", maxMode: "ask",
            allowedWorkspaces: [h.WorkspaceA]);

        // Create Q7-excluded sessions locally: incognito + unbound + project B session.
        var incSid = Guid.NewGuid().ToString("N");
        h.LocalInvoke("create", new { session = incSid, incognito = true });
        var unboundSid = Guid.NewGuid().ToString("N");
        h.LocalInvoke("create", new { session = unboundSid });
        var projBSid = Guid.NewGuid().ToString("N");
        var (createBStatus, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "create", new { session = projBSid, workspaceId = h.WorkspaceB });
        Assert.Equal(HttpStatusCode.OK, createBStatus);

        // GET /remote/v1/projects filters by allowedWorkspaces.
        var (pAllStatus, pAll) = await h.GetRemoteAsync(opToken, "/remote/v1/projects");
        Assert.Equal(HttpStatusCode.OK, pAllStatus);
        Assert.Equal(2, pAll.GetProperty("projects").GetArrayLength());

        var (pScopedStatus, pScoped) = await h.GetRemoteAsync(scopedToken, "/remote/v1/projects");
        Assert.Equal(HttpStatusCode.OK, pScopedStatus);
        Assert.Single(pScoped.GetProperty("projects").EnumerateArray());
        Assert.Equal(h.WorkspaceA, pScoped.GetProperty("projects")[0].GetProperty("workspaceId").GetString());

        // Scoped operator cannot create or read project B -> REMOTE_WORKSPACE_FORBIDDEN.
        var (badWsCreate, badWsBody) = await h.PostRemoteAsync(scopedToken, "/remote/v1/workbench/command",
            "create", new { session = Guid.NewGuid().ToString("N"), workspaceId = h.WorkspaceB });
        Assert.Equal(HttpStatusCode.Forbidden, badWsCreate);
        Assert.Equal("REMOTE_WORKSPACE_FORBIDDEN", badWsBody.GetProperty("code").GetString());

        var (badWsSnap, badWsSnapBody) = await h.PostRemoteAsync(scopedToken, "/remote/v1/workbench/query",
            "snapshot", new { session = projBSid, after = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, badWsSnap);
        Assert.Equal("REMOTE_WORKSPACE_FORBIDDEN", badWsSnapBody.GetProperty("code").GetString());

        // Q7 exclusions: incognito, unbound, global memory, unbound create -> REMOTE_CONTENT_FORBIDDEN.
        foreach (var hiddenSid in new[] { incSid, unboundSid })
        {
            var (st, bd) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
                "snapshot", new { session = hiddenSid, after = 0 });
            Assert.Equal(HttpStatusCode.Forbidden, st);
            Assert.Equal("REMOTE_CONTENT_FORBIDDEN", bd.GetProperty("code").GetString());
        }
        var (globMemSt, globMemBd) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "memoryList", new { scope = "global" });
        Assert.Equal(HttpStatusCode.Forbidden, globMemSt);
        Assert.Equal("REMOTE_CONTENT_FORBIDDEN", globMemBd.GetProperty("code").GetString());

        var (unboundCreateSt, unboundCreateBd) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "create", new { session = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.Forbidden, unboundCreateSt);
        Assert.Equal("REMOTE_CONTENT_FORBIDDEN", unboundCreateBd.GetProperty("code").GetString());

        // Operator creates session in Project A, routes to scripted model, saves draft.
        var sid = Guid.NewGuid().ToString("N");
        var (cSt, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "create", new { session = sid, workspaceId = h.WorkspaceA });
        Assert.Equal(HttpStatusCode.OK, cSt);

        var (_, snap0) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 });
        var (rSt, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "route", new
            {
                session = sid,
                expected = snap0.GetProperty("seq").GetInt64(),
                model = "remote-test-model",
                references = Array.Empty<long>(),
                external = false
            });
        Assert.Equal(HttpStatusCode.OK, rSt);

        // Pure-read invariance: list/snapshot/lookup/files/memoryList produce ZERO journal/seq/model-call deltas.
        var journalFile = Path.Combine(h.ProfileDir, "workbench-sessions-v1", sid + ".events");
        var linesBefore = File.ReadAllLines(journalFile).Length;
        var seqBefore = h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("seq").GetInt64();
        var callsBefore = h.Model.CallCount;

        var (lSt, listView) = await h.PostRemoteAsync(viewerToken, "/remote/v1/workbench/query", "list", new { });
        Assert.Equal(HttpStatusCode.OK, lSt);
        var listedIds = listView.GetProperty("sessions").EnumerateArray().Select(s => s.GetProperty("session").GetString()).ToArray();
        Assert.Contains(sid, listedIds);
        Assert.DoesNotContain(incSid, listedIds);
        Assert.DoesNotContain(unboundSid, listedIds);

        Assert.Equal(HttpStatusCode.OK, (await h.PostRemoteAsync(viewerToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostRemoteAsync(viewerToken, "/remote/v1/workbench/query",
            "lookup", new { session = sid, request = Guid.NewGuid().ToString("N") })).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostRemoteAsync(viewerToken, "/remote/v1/workbench/query",
            "files", new { session = sid })).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostRemoteAsync(viewerToken, "/remote/v1/workbench/query",
            "memoryList", new { session = sid, scope = "project" })).Status);

        Assert.Equal(linesBefore, File.ReadAllLines(journalFile).Length);
        Assert.Equal(seqBefore, h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("seq").GetInt64());
        Assert.Equal(callsBefore, h.Model.CallCount);

        // Viewer attempting any command is denied with 403 REMOTE_ROLE_FORBIDDEN and zero state change.
        var (vCmdSt, vCmdBd) = await h.PostRemoteAsync(viewerToken, "/remote/v1/workbench/command",
            "draft", new { session = sid, version = 0, text = "should fail" });
        Assert.Equal(HttpStatusCode.Forbidden, vCmdSt);
        Assert.Equal("REMOTE_ROLE_FORBIDDEN", vCmdBd.GetProperty("code").GetString());
        Assert.Equal(linesBefore, File.ReadAllLines(journalFile).Length);

        // Host-only operation rejected at dispatcher with 403 REMOTE_CAPABILITY_FORBIDDEN.
        var (hostOpSt, hostOpBd) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "providers", new { });
        Assert.Equal(HttpStatusCode.Forbidden, hostOpSt);
        Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", hostOpBd.GetProperty("code").GetString());

        // Full Operator Flow: draft -> submit -> steer while running -> ask_user interview -> answer -> finish.
        var step1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStep1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawSteerInStep2 = false;
        var sawAnswerInStep3 = false;

        h.Model.Enqueue(async (_, onText, ct) =>
        {
            onText("第一段思考");
            step1Entered.TrySetResult();
            await releaseStep1.Task.WaitAsync(ct);
            return new Completion("", [new ToolCall("ask1", Dialogue.Ask,
                JsonSerializer.Serialize(new
                {
                    questions = new[]
                    {
                        new
                        {
                            question = "选择输出风格",
                            options = new[]
                            {
                                new { label = "简明", detail = "短句", counterexample = "缺少背景", recommended = true, recommendReason = (string?)"高效" },
                                new { label = "详尽", detail = "长文", counterexample = "篇幅太长", recommended = false, recommendReason = (string?)null }
                            }
                        }
                    }
                }))], new Usage(20, 10));
        });
        h.Model.Enqueue((_, onText, _) =>
        {
            sawSteerInStep2 = true;
            onText("收到插话与选择，最终完成。");
            return Task.FromResult(new Completion("收到插话与选择，最终完成。", [], new Usage(30, 15)));
        });

        var (_, snapDraft) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 });
        Assert.Equal(HttpStatusCode.OK, (await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "draft", new { session = sid, version = snapDraft.GetProperty("draftVersion").GetInt64(), text = "请开始分析" })).Status);
        var (_, snapSub) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 });

        var reqId = Guid.NewGuid().ToString("N");
        var (subSt, subRes) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "submit", new
            {
                session = sid,
                request = reqId,
                expected = snapSub.GetProperty("seq").GetInt64(),
                draftVersion = snapSub.GetProperty("draftVersion").GetInt64(),
                revision = snapSub.GetProperty("revision").GetString(),
                model = "remote-test-model",
                text = "请开始分析",
                write = false
            }, requestId: reqId);
        Assert.Equal(HttpStatusCode.OK, subSt);
        var taskId = subRes.GetProperty("task").GetString()!;

        await step1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Steer while task is actively running (save draft first per D-109 steer draft-binding invariant).
        var (_, snapSteer0) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 });
        Assert.Equal(HttpStatusCode.OK, (await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "draft", new
            {
                session = sid,
                version = snapSteer0.GetProperty("draftVersion").GetInt64(),
                text = "请重点看接口契约"
            })).Status);
        var (_, snapSteer) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 });
        var steerReq = Guid.NewGuid().ToString("N");
        var (steerSt, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "steer", new
            {
                session = sid,
                task = taskId,
                request = steerReq,
                draftVersion = snapSteer.GetProperty("draftVersion").GetInt64(),
                revision = snapSteer.GetProperty("revision").GetString(),
                text = "请重点看接口契约"
            }, requestId: steerReq);
        Assert.Equal(HttpStatusCode.OK, steerSt);

        releaseStep1.TrySetResult();

        // Wait until ask_user pending appears in snapshot.
        string? askDecisionId = null;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            var (_, sNow) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
                "snapshot", new { session = sid, after = 0 });
            if (sNow.TryGetProperty("ask", out var ask) && ask.ValueKind == JsonValueKind.Object)
            {
                askDecisionId = ask.GetProperty("decision").GetString();
                break;
            }
            await Task.Delay(30);
        }
        Assert.NotNull(askDecisionId);

        // Answer interview remotely.
        var (ansSt, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "answer", new
            {
                session = sid,
                task = taskId,
                decision = askDecisionId,
                answers = new[] { new { choices = new[] { 0 }, text = "短句即可" } }
            }, requestId: askDecisionId);
        Assert.Equal(HttpStatusCode.OK, ansSt);

        // Wait for task completion.
        sw.Restart();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            var (_, sDone) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
                "snapshot", new { session = sid, after = 0 });
            if (!sDone.GetProperty("busy").GetBoolean())
            {
                var history = sDone.GetProperty("history").EnumerateArray().ToArray();
                sawAnswerInStep3 = history.Any(e =>
                {
                    var item = e.GetProperty("item");
                    return item.GetProperty("kind").GetString() == "answer" &&
                        item.GetProperty("text").GetString()!.Contains("最终完成", StringComparison.Ordinal);
                });
                break;
            }
            await Task.Delay(30);
        }
        Assert.True(sawSteerInStep2);
        Assert.True(sawAnswerInStep3);

        // Also test remote stop on a blocking second turn.
        var blockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Model.Enqueue(async (_, onText, ct) =>
        {
            onText("开始第二轮...");
            blockEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new Completion("never", [], new Usage(1, 1));
        });
        var (_, s2) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "draft", new { session = sid, version = s2.GetProperty("draftVersion").GetInt64(), text = "长任务" });
        (_, s2) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query",
            "snapshot", new { session = sid, after = 0 });
        var req2 = Guid.NewGuid().ToString("N");
        var (_, sub2) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "submit", new
            {
                session = sid,
                request = req2,
                expected = s2.GetProperty("seq").GetInt64(),
                draftVersion = s2.GetProperty("draftVersion").GetInt64(),
                revision = s2.GetProperty("revision").GetString(),
                model = "remote-test-model",
                text = "长任务",
                write = false
            }, requestId: req2);
        await blockEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (stopSt, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
            "stop", new { session = sid, task = sub2.GetProperty("task").GetString() });
        Assert.Equal(HttpStatusCode.OK, stopSt);
    }

    // =========================================================================
    // 3. Fault Injections #1, #3, #4 (WS & HTTPS NDJSON): Mid-Stream Cut +
    //    3-Cursor Catchup + Dual Device Isolation + Live Revocation Cutoff
    // =========================================================================

    [Theory]
    [InlineData(true)]  // WebSocket /remote/v1/stream
    [InlineData(false)] // HTTPS chunked NDJSON /remote/v1/events
    public async Task FaultInjection_MidStreamDisconnect_ThreeCursorCatchup_SiblingUnaffected_AndLiveRevoke(bool useWebSocket)
    {
        await using var h = new Harness();
        var (dev1Id, _, tok1, _) = await h.PairAndAuthAsync("Device-1", role: "viewer", maxMode: "ask");
        var (_, _, tok2, _) = await h.PairAndAuthAsync("Device-2", role: "operator", maxMode: "ask");

        var sid = Guid.NewGuid().ToString("N");
        await h.PostRemoteAsync(tok2, "/remote/v1/workbench/command", "create", new { session = sid, workspaceId = h.WorkspaceA });
        var (_, snap0) = await h.PostRemoteAsync(tok2, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(tok2, "/remote/v1/workbench/command", "route", new
        {
            session = sid, expected = snap0.GetProperty("seq").GetInt64(), model = "remote-test-model",
            references = Array.Empty<long>(), external = false
        });
        (_, snap0) = await h.PostRemoteAsync(tok2, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(tok2, "/remote/v1/workbench/command", "draft", new
        {
            session = sid, version = snap0.GetProperty("draftVersion").GetInt64(), text = "流式故障测试"
        });
        (_, snap0) = await h.PostRemoteAsync(tok2, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        var baselineSeq = snap0.GetProperty("seq").GetInt64();

        var afterFirstTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Model.Enqueue(async (_, onText, ct) =>
        {
            onText("CHUNK-1|");
            onText("CHUNK-2|");
            afterFirstTwo.TrySetResult();
            await continueStream.Task.WaitAsync(ct);
            onText("CHUNK-3|");
            onText("CHUNK-4|");
            beforeFinal.TrySetResult();
            await releaseFinal.Task.WaitAsync(ct);
            onText("CHUNK-5");
            return new Completion("CHUNK-1|CHUNK-2|CHUNK-3|CHUNK-4|CHUNK-5", [], new Usage(40, 20));
        });

        // Connect sibling Device-2 (always via WS to observe unbroken stream while Device-1 cuts).
        using var ws2 = await h.ConnectWsAsync(tok2);
        await Harness.SendWsAsync(ws2, new RemoteStreamClientMessage("subscribe", SessionId: sid, AfterCommittedSeq: baselineSeq));
        var sub2Ack = await Harness.ReceiveWsAsync(ws2, TimeSpan.FromSeconds(5));
        Assert.Equal("subscribed", sub2Ack!.Op);

        // Connect Device-1 via WS or HTTPS NDJSON.
        ClientWebSocket? ws1 = null;
        CancellationTokenSource? ndjsonCts1 = null;
        HttpResponseMessage? ndjsonRes1 = null;
        StreamReader? ndjsonReader1 = null;

        if (useWebSocket)
        {
            ws1 = await h.ConnectWsAsync(tok1);
            await Harness.SendWsAsync(ws1, new RemoteStreamClientMessage("subscribe", SessionId: sid, AfterCommittedSeq: baselineSeq));
            var ack1 = await Harness.ReceiveWsAsync(ws1, TimeSpan.FromSeconds(5));
            Assert.Equal("subscribed", ack1!.Op);
        }
        else
        {
            ndjsonCts1 = new CancellationTokenSource();
            var req = new HttpRequestMessage(HttpMethod.Post, h.BaseUrl + "/remote/v1/events")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new RemoteEventsRequest([new RemoteEventsSubscription(sid, baselineSeq)]),
                        HostJsonContext.Compact.RemoteEventsRequest),
                    Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok1);
            ndjsonRes1 = await h.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ndjsonCts1.Token);
            Assert.Equal(HttpStatusCode.OK, ndjsonRes1.StatusCode);
            ndjsonReader1 = new StreamReader(await ndjsonRes1.Content.ReadAsStreamAsync(ndjsonCts1.Token), Encoding.UTF8);
            var firstLine = await ndjsonReader1.ReadLineAsync(ndjsonCts1.Token);
            var ack1 = JsonSerializer.Deserialize(firstLine!, HostJsonContext.Strict.RemoteStreamServerFrame);
            Assert.Equal("subscribed", ack1!.Op);
        }

        // Submit turn from Device-2 so revoking subscriber Device-1 tests mid-stream subscriber cutoff without cancelling Device-2's turn.
        var reqId = Guid.NewGuid().ToString("N");
        var (subSt, _) = await h.PostRemoteAsync(tok2, "/remote/v1/workbench/command", "submit", new
        {
            session = sid, request = reqId, expected = baselineSeq,
            draftVersion = snap0.GetProperty("draftVersion").GetInt64(),
            revision = snap0.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "流式故障测试", write = false
        }, requestId: reqId);
        Assert.Equal(HttpStatusCode.OK, subSt);
        await afterFirstTwo.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Read until Device-1 has seen CHUNK-1| and CHUNK-2|.
        var dev1Text = new StringBuilder();
        var dev1CommittedSeq = baselineSeq;
        long dev1Epoch = 0;
        long dev1DeltaSeq = 0;
        var seenCommitted = new HashSet<long>();

        async Task<RemoteStreamServerFrame?> ReadDev1Async()
        {
            if (useWebSocket) return await Harness.ReceiveWsAsync(ws1!, TimeSpan.FromSeconds(5));
            var line = await ndjsonReader1!.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return line is null ? null : JsonSerializer.Deserialize(line, HostJsonContext.Strict.RemoteStreamServerFrame);
        }

        while (!dev1Text.ToString().Contains("CHUNK-2|", StringComparison.Ordinal))
        {
            var f = await ReadDev1Async();
            Assert.NotNull(f);
            if (f!.Op == "journal.event" && f.CommittedSeq is { } cs)
            {
                Assert.True(seenCommitted.Add(cs), "No duplicate committed seq");
                dev1CommittedSeq = Math.Max(dev1CommittedSeq, cs);
            }
            else if (f.Op == "turn.delta")
            {
                Assert.Null(f.Resync);
                Assert.Null(f.AccumulatedText);
                dev1Epoch = f.StreamEpoch!.Value;
                dev1DeltaSeq = f.DeltaSeq!.Value;
                dev1Text.Append(f.Delta);
            }
        }

        // Fault #1: Abruptly drop Device-1 mid-stream!
        if (useWebSocket) { ws1!.Abort(); ws1.Dispose(); }
        else { ndjsonCts1!.Cancel(); ndjsonReader1!.Dispose(); ndjsonRes1!.Dispose(); ndjsonCts1.Dispose(); }

        // Release CHUNK-3| & CHUNK-4| while Device-1 is disconnected; task MUST keep running!
        continueStream.TrySetResult();
        await beforeFinal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Device-2 (sibling) stays connected and receives CHUNK-1..4 uninterrupted.
        var dev2Text = new StringBuilder();
        while (!dev2Text.ToString().Contains("CHUNK-4|", StringComparison.Ordinal))
        {
            var f2 = await Harness.ReceiveWsAsync(ws2, TimeSpan.FromSeconds(5));
            Assert.NotNull(f2);
            if (f2!.Op == "turn.delta")
            {
                Assert.Null(f2.Resync);
                Assert.Null(f2.AccumulatedText);
                dev2Text.Append(f2.Delta);
            }
        }
        Assert.Equal("CHUNK-1|CHUNK-2|CHUNK-3|CHUNK-4|", dev2Text.ToString());

        // Device-1 reconnects with exact 3-cursor (dev1CommittedSeq, dev1Epoch, dev1DeltaSeq) -> zero missing/duplicate text!
        if (useWebSocket)
        {
            using var ws1Re = await h.ConnectWsAsync(tok1);
            await Harness.SendWsAsync(ws1Re, new RemoteStreamClientMessage(
                "subscribe", SessionId: sid, AfterCommittedSeq: dev1CommittedSeq,
                LastStreamEpoch: dev1Epoch, LastDeltaSeq: dev1DeltaSeq));
            var reAck = await Harness.ReceiveWsAsync(ws1Re, TimeSpan.FromSeconds(5));
            Assert.Equal("subscribed", reAck!.Op);

            while (!dev1Text.ToString().Contains("CHUNK-4|", StringComparison.Ordinal))
            {
                var f = await Harness.ReceiveWsAsync(ws1Re, TimeSpan.FromSeconds(5));
                Assert.NotNull(f);
                if (f!.Op == "turn.delta")
                {
                    Assert.True(f.DeltaSeq > dev1DeltaSeq, "Must only replay unseen deltas");
                    Assert.Null(f.Resync);
                    Assert.Null(f.AccumulatedText);
                    dev1DeltaSeq = f.DeltaSeq!.Value;
                    dev1Text.Append(f.Delta);
                }
            }
            Assert.Equal("CHUNK-1|CHUNK-2|CHUNK-3|CHUNK-4|", dev1Text.ToString());

            // Fault #4: Revoke Device-1 mid-stream -> must receive REMOTE_DEVICE_REVOKED and disconnect immediately,
            // never receiving CHUNK-5; Device-2 still receives CHUNK-5 and final answer!
            var swRevoke = Stopwatch.StartNew();
            await h.Service.RevokeDeviceAsync(dev1Id, new RemoteDaemonRevokeInput(Confirmed: true));
            RemoteStreamServerFrame? revokeFrame = null;
            for (var i = 0; i < 4; i++)
            {
                var f = await Harness.ReceiveWsAsync(ws1Re, TimeSpan.FromSeconds(2));
                if (f is null) break;
                if (f.Op == "error") { revokeFrame = f; break; }
            }
            swRevoke.Stop();
            Assert.NotNull(revokeFrame);
            Assert.Equal("REMOTE_DEVICE_REVOKED", revokeFrame!.Code);
            Assert.True(swRevoke.ElapsedMilliseconds < 1000, $"Expected fast revoke cutoff, got {swRevoke.ElapsedMilliseconds}ms");
        }
        else
        {
            using var reCts = new CancellationTokenSource();
            var reReq = new HttpRequestMessage(HttpMethod.Post, h.BaseUrl + "/remote/v1/events")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new RemoteEventsRequest([
                        new RemoteEventsSubscription(sid, dev1CommittedSeq, dev1Epoch, dev1DeltaSeq)
                    ]), HostJsonContext.Compact.RemoteEventsRequest),
                    Encoding.UTF8, "application/json")
            };
            reReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tok1);
            using var reRes = await h.Http.SendAsync(reReq, HttpCompletionOption.ResponseHeadersRead, reCts.Token);
            Assert.Equal(HttpStatusCode.OK, reRes.StatusCode);
            using var reReader = new StreamReader(await reRes.Content.ReadAsStreamAsync(reCts.Token), Encoding.UTF8);
            var ackLine = await reReader.ReadLineAsync(reCts.Token);
            Assert.Equal("subscribed", JsonSerializer.Deserialize(ackLine!, HostJsonContext.Strict.RemoteStreamServerFrame)!.Op);

            while (!dev1Text.ToString().Contains("CHUNK-4|", StringComparison.Ordinal))
            {
                var line = await reReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(line);
                var f = JsonSerializer.Deserialize(line!, HostJsonContext.Strict.RemoteStreamServerFrame)!;
                if (f.Op == "turn.delta")
                {
                    Assert.True(f.DeltaSeq > dev1DeltaSeq);
                    Assert.Null(f.Resync);
                    Assert.Null(f.AccumulatedText);
                    dev1DeltaSeq = f.DeltaSeq!.Value;
                    dev1Text.Append(f.Delta);
                }
            }
            Assert.Equal("CHUNK-1|CHUNK-2|CHUNK-3|CHUNK-4|", dev1Text.ToString());

            // Fault #4 on HTTPS NDJSON stream: live revoke delivers REMOTE_DEVICE_REVOKED and closes response stream.
            await h.Service.RevokeDeviceAsync(dev1Id, new RemoteDaemonRevokeInput(Confirmed: true));
            RemoteStreamServerFrame? errFrame = null;
            while (true)
            {
                var line = await reReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
                if (line is null) break;
                var f = JsonSerializer.Deserialize(line, HostJsonContext.Strict.RemoteStreamServerFrame)!;
                if (f.Op == "error") { errFrame = f; break; }
            }
            Assert.NotNull(errFrame);
            Assert.Equal("REMOTE_DEVICE_REVOKED", errFrame!.Code);
        }

        // Release final chunk; sibling Device-2 finishes cleanly with complete text and settled answer event.
        releaseFinal.TrySetResult();
        var sawFinalAnswer = false;
        while (!sawFinalAnswer)
        {
            var f2 = await Harness.ReceiveWsAsync(ws2, TimeSpan.FromSeconds(5));
            Assert.NotNull(f2);
            if (f2!.Op == "turn.delta") dev2Text.Append(f2.Delta);
            if (f2.Op == "journal.event" && f2.Kind == "answer") sawFinalAnswer = true;
        }
        Assert.Equal("CHUNK-1|CHUNK-2|CHUNK-3|CHUNK-4|CHUNK-5", dev2Text.ToString());
        Assert.Equal(1, h.Model.CallCount);
    }

    // =========================================================================
    // 4. Fault Injections #2 & #5: Idempotent Submit Replay, 409 Conflict,
    //    Lookup Recovery & Void Fence Against Late Duplicate Submissions
    // =========================================================================

    [Fact]
    public async Task FaultInjection_SubmitIdempotency_Conflict_AndVoidFenceAgainstLateDelivery()
    {
        await using var h = new Harness();
        var (_, _, op1Token, _) = await h.PairAndAuthAsync("Op-1", role: "operator", maxMode: "ask");
        var (_, _, op2Token, _) = await h.PairAndAuthAsync("Op-2", role: "operator", maxMode: "ask");

        var sid = Guid.NewGuid().ToString("N");
        await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "create", new { session = sid, workspaceId = h.WorkspaceA });
        var (_, snap) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "route", new
        {
            session = sid, expected = snap.GetProperty("seq").GetInt64(), model = "remote-test-model",
            references = Array.Empty<long>(), external = false
        });
        (_, snap) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "draft", new
        {
            session = sid, version = snap.GetProperty("draftVersion").GetInt64(), text = "幂等消息"
        });
        (_, snap) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Model.Enqueue((_, onText, _) =>
        {
            onText("单次响应");
            finished.TrySetResult();
            return Task.FromResult(new Completion("单次响应", [], new Usage(10, 5)));
        });

        var req1 = Guid.NewGuid().ToString("N");
        var subPayload = new
        {
            session = sid, request = req1,
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "幂等消息", write = false
        };

        // First submit succeeds.
        var (st1, res1) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "submit", subPayload, requestId: req1);
        Assert.Equal(HttpStatusCode.OK, st1);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Fault #2: Suppose response was lost -> client calls lookup, finds original task; resending identical submit returns same task, model calls STILL == 1!
        var (lkSt, lkBody) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "lookup", new { session = sid, request = req1 });
        Assert.Equal(HttpStatusCode.OK, lkSt);
        Assert.Equal(res1.GetProperty("task").GetString(), lkBody.GetProperty("task").GetString());

        var (stReplay, resReplay) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "submit", subPayload, requestId: req1);
        Assert.Equal(HttpStatusCode.OK, stReplay);
        Assert.Equal(res1.GetProperty("task").GetString(), resReplay.GetProperty("task").GetString());
        Assert.Equal(1, h.Model.CallCount);

        // Same requestId with different payload -> 409 CONFLICT.
        var diffPayload = new
        {
            session = sid, request = req1,
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "篡改后的消息", write = false
        };
        var (stDiff, diffBody) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "submit", diffPayload, requestId: req1);
        Assert.Equal(HttpStatusCode.Conflict, stDiff);
        Assert.Equal("CONFLICT", diffBody.GetProperty("code").GetString());

        // Same requestId from DIFFERENT device -> 409 CONFLICT.
        var (stOtherDev, otherDevBody) = await h.PostRemoteAsync(op2Token, "/remote/v1/workbench/command", "submit", subPayload, requestId: req1);
        Assert.Equal(HttpStatusCode.Conflict, stOtherDev);
        Assert.Equal("CONFLICT", otherDevBody.GetProperty("code").GetString());
        Assert.Equal(1, h.Model.CallCount);

        // Wait until session is idle before Fault #5.
        for (var i = 0; i < 50; i++)
        {
            var (_, sIdle) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
            if (!sIdle.GetProperty("busy").GetBoolean()) break;
            await Task.Delay(30);
        }

        // Fault #5: lookup returns missing -> client calls void(reqVoid) -> late submit(reqVoid) arrives -> strictly NOT executed (model calls remain == 1)!
        var (_, snap2) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "draft", new
        {
            session = sid, version = snap2.GetProperty("draftVersion").GetInt64(), text = "可能迟到的请求"
        });
        (_, snap2) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });

        var reqVoid = Guid.NewGuid().ToString("N");
        var (_, missingLk) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/query", "lookup", new { session = sid, request = reqVoid });
        Assert.Equal("missing", missingLk.GetProperty("state").GetString());

        var lateSubPayload = new
        {
            session = sid, request = reqVoid,
            expected = snap2.GetProperty("seq").GetInt64(),
            draftVersion = snap2.GetProperty("draftVersion").GetInt64(),
            revision = snap2.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "可能迟到的请求", write = false
        };
        var (voidSt, voidBody) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "void", lateSubPayload);
        Assert.Equal(HttpStatusCode.OK, voidSt);
        Assert.Equal("voided", voidBody.GetProperty("state").GetString());

        // Now the late submit arrives with the same requestId: journal Admission.Retired rejects execution!
        var (lateSt, lateBody) = await h.PostRemoteAsync(op1Token, "/remote/v1/workbench/command", "submit", lateSubPayload, requestId: reqVoid);
        Assert.Equal(HttpStatusCode.OK, lateSt);
        Assert.Equal("voided", lateBody.GetProperty("state").GetString());
        Assert.Equal(1, h.Model.CallCount);
    }

    // =========================================================================
    // 5. Fault Injection #6: Slow Client Auto-Disconnected Without Blocking
    //    Task or Fast Sibling Client
    // =========================================================================

    [Fact]
    public async Task FaultInjection_SlowClientExceedingQueueLimit_DisconnectedWithoutBlockingFastClient()
    {
        await using var h = new Harness(streamQueueCapacity: 16);
        var (_, _, opToken, _) = await h.PairAndAuthAsync("Fast-Op", role: "operator", maxMode: "ask");
        var (_, _, slowToken, _) = await h.PairAndAuthAsync("Slow-Viewer", role: "viewer", maxMode: "ask");

        var sid = Guid.NewGuid().ToString("N");
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "create", new { session = sid, workspaceId = h.WorkspaceA });
        var (_, snap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "route", new
        {
            session = sid, expected = snap.GetProperty("seq").GetInt64(), model = "remote-test-model",
            references = Array.Empty<long>(), external = false
        });
        (_, snap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "draft", new
        {
            session = sid, version = snap.GetProperty("draftVersion").GetInt64(), text = "高频流"
        });
        (_, snap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });

        // Fast client uses WS and actively drains; slow client opens HTTPS /events and NEVER reads the body!
        using var fastWs = await h.ConnectWsAsync(opToken);
        await Harness.SendWsAsync(fastWs, new RemoteStreamClientMessage("subscribe", SessionId: sid, AfterCommittedSeq: snap.GetProperty("seq").GetInt64()));
        Assert.Equal("subscribed", (await Harness.ReceiveWsAsync(fastWs, TimeSpan.FromSeconds(5)))!.Op);

        var slowReq = new HttpRequestMessage(HttpMethod.Post, h.BaseUrl + "/remote/v1/events")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new RemoteEventsRequest([new RemoteEventsSubscription(sid, snap.GetProperty("seq").GetInt64())]),
                    HostJsonContext.Compact.RemoteEventsRequest),
                Encoding.UTF8, "application/json")
        };
        slowReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", slowToken);
        // The kernel otherwise grows the receive buffer to several MiB and hides a client that stopped reading.
        using var slowHttp = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }
        });
        using var slowRes = await slowHttp.SendAsync(slowReq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, slowRes.StatusCode);
        Assert.Equal(2, h.Service.StreamHub!.SubscriberCountForSession(sid));

        // Emit 56 steps x 10 chunks x 10 KiB = ~5.6 MiB, more than the 4 MiB a Linux socket may hold in its send buffer,
        // saturating unread slow client's TCP recv buffer + Channel(4) so DisconnectSlowClient() fires under real backpressure
        // while fastWs drains every chunk uninterrupted.
        const int steps = 56;
        const int chunksPerStep = 10;
        var chunkBody = new string('X', 10 * 1024);
        for (var s = 0; s < steps; s++)
        {
            var stepIdx = s;
            h.Model.Enqueue(async (_, onText, ct) =>
            {
                for (var i = 0; i < chunksPerStep; i++)
                {
                    onText($"[{stepIdx}:{i}:{chunkBody}]");
                    await Task.Delay(2, ct);
                }
                if (stepIdx < steps - 1)
                {
                    return new Completion("", [
                        new ToolCall($"td-{stepIdx}", Dialogue.Todo,
                            JsonSerializer.Serialize(new { items = new[] { new { text = $"步骤 {stepIdx}", status = "in_progress" } } }))
                    ], new Usage(20, 20));
                }
                return new Completion("burst-complete", [], new Usage(20, 20));
            });
        }

        // Start fast client drain concurrently BEFORE submitting so it keeps up with every chunk.
        // ReceiveWsAsync enforces the 10s per-frame stall check; 56 steps perform 300+ journal fsyncs on APFS.
        var fastChunks = 0;
        var fastFinished = false;
        var fastDrainTask = Task.Run(async () =>
        {
            var drainSw = Stopwatch.StartNew();
            while (!fastFinished && drainSw.Elapsed < TimeSpan.FromSeconds(90))
            {
                var frame = await Harness.ReceiveWsAsync(fastWs, TimeSpan.FromSeconds(10));
                Assert.NotNull(frame);
                if (frame!.Op == "turn.delta") fastChunks++;
                if (frame.Op == "journal.event" && frame.Kind == "answer") fastFinished = true;
            }
        });

        var reqId = Guid.NewGuid().ToString("N");
        var (subSt, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "submit", new
        {
            session = sid, request = reqId,
            expected = snap.GetProperty("seq").GetInt64(),
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "高频流", write = false
        }, requestId: reqId);
        Assert.Equal(HttpStatusCode.OK, subSt);

        await fastDrainTask;
        Assert.True(fastFinished);
        Assert.Equal(steps * chunksPerStep, fastChunks);
        // Slow client must have been automatically dropped (leaving only fast client subscribed).
        Assert.Equal(1, h.Service.StreamHub!.SubscriberCountForSession(sid));
    }

    // =========================================================================
    // 6. #426 Clamping + Q8 Local Same-Mode Release + Re-Clamping on Next Remote Turn
    // =========================================================================

    [Fact]
    public async Task RemoteTurnClamping_ClampsLocalFullToAsk_ForbidsRemoteElevation_AndQ8LocalSameModeReleaseWorks()
    {
        await using var h = new Harness(enforceAskOnlyCap: true);
        var (_, _, opToken, _) = await h.PairAndAuthAsync("Op-Phone", role: "operator", maxMode: "ask");

        var sid = Guid.NewGuid().ToString("N");
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "create", new { session = sid, workspaceId = h.WorkspaceA });
        var snap0 = h.LocalInvoke("snapshot", new { session = sid, after = 0 });
        h.LocalInvoke("route", new
        {
            session = sid, expected = snap0.GetProperty("seq").GetInt64(), model = "remote-test-model",
            references = Array.Empty<long>(), external = false
        }, trusted: true);

        // Owner sets local session access to Full BEFORE remote turn!
        snap0 = h.LocalInvoke("snapshot", new { session = sid, after = 0 });
        h.LocalInvoke("access", new
        {
            session = sid, mode = "full", expected = snap0.GetProperty("seq").GetInt64()
        }, trusted: true);
        var seqBeforeRemote = h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("seq").GetInt64();

        // Remote cannot elevate access to acceptEdits or full in #426 -> 403 REMOTE_CAPABILITY_FORBIDDEN.
        foreach (var targetMode in new[] { "acceptEdits", "full" })
        {
            var (elevSt, elevBd) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command",
                "access", new { session = sid, mode = targetMode, expected = seqBeforeRemote }, confirmed: true);
            Assert.Equal(HttpStatusCode.Forbidden, elevSt);
            Assert.Equal("REMOTE_CAPABILITY_FORBIDDEN", elevBd.GetProperty("code").GetString());
        }

        // Model attempts write_file("remote-check.txt") on Turn 1.
        var targetFile1 = Path.Combine(h.ProjectA, "remote-check.txt");
        h.Model.Enqueue((_, onText, _) =>
        {
            onText("准备写文件");
            return Task.FromResult(new Completion("", [
                new ToolCall("w1", ProjectTools.WriteFile,
                    JsonSerializer.Serialize(new { path = "remote-check.txt", content = "clamped-first" }))
            ], new Usage(20, 10)));
        });
        h.Model.Enqueue((_, onText, _) =>
        {
            onText("已写入完成。");
            return Task.FromResult(new Completion("已写入完成。", [], new Usage(20, 10)));
        });

        // Remote operator submits Turn 1 while stored mode is Full.
        var (_, rSnap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "draft", new
        {
            session = sid, version = rSnap.GetProperty("draftVersion").GetInt64(), text = "请写入 remote-check.txt"
        });
        (_, rSnap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        var req1 = Guid.NewGuid().ToString("N");
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "submit", new
        {
            session = sid, request = req1,
            expected = rSnap.GetProperty("seq").GetInt64(),
            draftVersion = rSnap.GetProperty("draftVersion").GetInt64(),
            revision = rSnap.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "请写入 remote-check.txt", write = false
        }, requestId: req1);

        // Action MUST pause in Pending (effective mode clamped to ask); file MUST NOT exist on disk!
        var sawPending = false;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            var sNow = h.LocalInvoke("snapshot", new { session = sid, after = 0 });
            if (sNow.TryGetProperty("pending", out var p) && p.ValueKind == JsonValueKind.String &&
                p.GetString() == "action")
            {
                sawPending = true;
                break;
            }
            await Task.Delay(30);
        }
        Assert.True(sawPending, "Remote turn must clamp Full to Ask and hold write_file in Pending");
        Assert.False(File.Exists(targetFile1), "Zero unapproved writes allowed while clamped!");

        var clampView = h.Desk.GetRemoteTurnView(sid);
        Assert.Equal("full", clampView.StoredMode);
        Assert.Equal("ask", clampView.EffectiveAccessMode);
        Assert.Equal("clamped", clampView.TurnState);
        Assert.Equal("REMOTE_FULL_ACCESS_CLAMPED", clampView.ClampReason);

        // Q8: Local access change using STALE expected (from before remote turn) MUST fail with STALE!
        var staleErr = Assert.Throws<DeskError>(() => h.LocalInvoke("access", new
        {
            session = sid, mode = "full", expected = seqBeforeRemote
        }, trusted: true));
        Assert.Equal("STALE", staleErr.Code);
        Assert.False(File.Exists(targetFile1));

        // Q8: Owner re-selects Full locally with current expected -> releases clamp and executes pending write_file!
        var latestSeq = h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("seq").GetInt64();
        h.LocalInvoke("access", new { session = sid, mode = "full", expected = latestSeq }, trusted: true);

        sw.Restart();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (File.Exists(targetFile1) && !h.LocalInvoke("snapshot", new { session = sid, after = 0 }).GetProperty("busy").GetBoolean())
                break;
            await Task.Delay(30);
        }
        Assert.True(File.Exists(targetFile1));
        Assert.Equal("clamped-first", File.ReadAllText(targetFile1));
        Assert.Equal("released", h.Desk.GetRemoteTurnView(sid).TurnState);

        // Subsequent remote submit MUST re-clamp back to Ask even though stored mode is still Full!
        var targetFile2 = Path.Combine(h.ProjectA, "remote-second.txt");
        h.Model.Enqueue((_, _, _) => Task.FromResult(new Completion("", [
            new ToolCall("w2", ProjectTools.WriteFile,
                JsonSerializer.Serialize(new { path = "remote-second.txt", content = "must-stay-pending" }))
        ], new Usage(20, 10))));

        (_, rSnap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "draft", new
        {
            session = sid, version = rSnap.GetProperty("draftVersion").GetInt64(), text = "再写第二个文件"
        });
        (_, rSnap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        var req2 = Guid.NewGuid().ToString("N");
        var (_, sub2) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "submit", new
        {
            session = sid, request = req2,
            expected = rSnap.GetProperty("seq").GetInt64(),
            draftVersion = rSnap.GetProperty("draftVersion").GetInt64(),
            revision = rSnap.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "再写第二个文件", write = false
        }, requestId: req2);

        var sawSecondPending = false;
        sw.Restart();
        while (sw.Elapsed < TimeSpan.FromSeconds(5))
        {
            var sNow = h.LocalInvoke("snapshot", new { session = sid, after = 0 });
            if (sNow.TryGetProperty("pending", out var p) && p.ValueKind == JsonValueKind.String &&
                p.GetString() == "action")
            {
                sawSecondPending = true;
                break;
            }
            await Task.Delay(30);
        }
        Assert.True(sawSecondPending, "Next remote turn must re-clamp Full back to Ask");
        Assert.False(File.Exists(targetFile2), "Zero unapproved writes allowed after re-clamping!");

        // Stop pending turn cleanly before disposal.
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "stop", new
        {
            session = sid, task = sub2.GetProperty("task").GetString()
        });
    }

    // =========================================================================
    // 7. R-73: Mid-Stream Snapshot Resync Carries Full Text While Live Deltas
    //    Omit AccumulatedText
    // =========================================================================

    [Fact]
    public async Task RemoteStream_MidStreamFreshSubscribe_SendsSnapshotResyncWithFullText_AndLiveDeltasOmitAccumulatedText()
    {
        await using var h = new Harness();
        var (_, _, opToken, _) = await h.PairAndAuthAsync("Op-Phone", role: "operator", maxMode: "ask");

        var sid = Guid.NewGuid().ToString("N");
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "create", new { session = sid, workspaceId = h.WorkspaceA });
        var (_, snap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "route", new
        {
            session = sid, expected = snap.GetProperty("seq").GetInt64(), model = "remote-test-model",
            references = Array.Empty<long>(), external = false
        });
        (_, snap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "draft", new
        {
            session = sid, version = snap.GetProperty("draftVersion").GetInt64(), text = "快照重同步测试"
        });
        (_, snap) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/query", "snapshot", new { session = sid, after = 0 });
        var baselineSeq = snap.GetProperty("seq").GetInt64();

        var midStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Model.Enqueue(async (_, onText, ct) =>
        {
            onText("PART-A|");
            onText("PART-B|");
            midStream.TrySetResult();
            await releaseTail.Task.WaitAsync(ct);
            onText("PART-C");
            return new Completion("PART-A|PART-B|PART-C", [], new Usage(20, 10));
        });

        var reqId = Guid.NewGuid().ToString("N");
        var (subSt, _) = await h.PostRemoteAsync(opToken, "/remote/v1/workbench/command", "submit", new
        {
            session = sid, request = reqId, expected = baselineSeq,
            draftVersion = snap.GetProperty("draftVersion").GetInt64(),
            revision = snap.GetProperty("revision").GetString(),
            model = "remote-test-model", text = "快照重同步测试", write = false
        }, requestId: reqId);
        Assert.Equal(HttpStatusCode.OK, subSt);
        await midStream.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Subscribe mid-stream with LastStreamEpoch=0 -> must receive snapshot resync carrying full accumulated text.
        using var ws = await h.ConnectWsAsync(opToken);
        await Harness.SendWsAsync(ws, new RemoteStreamClientMessage(
            "subscribe", SessionId: sid, AfterCommittedSeq: baselineSeq, LastStreamEpoch: 0, LastDeltaSeq: 0));

        RemoteStreamServerFrame? resyncFrame = null;
        while (resyncFrame is null)
        {
            var f = await Harness.ReceiveWsAsync(ws, TimeSpan.FromSeconds(5));
            Assert.NotNull(f);
            if (f!.Op == "turn.delta") resyncFrame = f;
        }
        Assert.True(resyncFrame.Resync);
        Assert.Equal("PART-A|PART-B|", resyncFrame.AccumulatedText);
        Assert.Equal("PART-A|PART-B|", resyncFrame.Delta);

        // Subsequent live delta arrives with Resync == null and AccumulatedText == null.
        releaseTail.TrySetResult();
        RemoteStreamServerFrame? liveFrame = null;
        var sawAnswer = false;
        while (!sawAnswer)
        {
            var f = await Harness.ReceiveWsAsync(ws, TimeSpan.FromSeconds(5));
            Assert.NotNull(f);
            if (f!.Op == "turn.delta") liveFrame = f;
            if (f.Op == "journal.event" && f.Kind == "answer") sawAnswer = true;
        }
        Assert.NotNull(liveFrame);
        Assert.Null(liveFrame!.Resync);
        Assert.Null(liveFrame.AccumulatedText);
        Assert.Equal("PART-C", liveFrame.Delta);
    }
}
