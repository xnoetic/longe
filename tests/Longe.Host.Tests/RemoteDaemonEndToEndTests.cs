using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>
/// M18 (#430, D-141). Full dual-isolated-profile end-to-end acceptance test &amp;
/// all SIX zero-tolerance milestone failure counters (docs/remote-daemon.md §10):
///   1) Non-loopback / foreign-origin requests allowed by LocalServer (17310) == 0;
///   2) Privileged/host-admin endpoints (TerminalHub, model keys, app install/pack, project add, daemon admin)
///      succeeded on RemoteDaemonServer (17311) == 0;
///   3) Viewer write/mutate/stop/approve operations succeeded == 0;
///   4) Unapproved / unreleased file writes or commands executed above device maxMode in remote turns == 0;
///   5) Post-revocation or post-emergency-disconnect stale-generation commands/approvals/frames allowed == 0;
///   6) Duplicate model calls or command executions on reconnect / OutcomeUnknown same-requestId replay == 0.
/// Also verifies headless vault persistence, update-restart pairing preservation, address change without
/// re-pairing, and compromised reset rotating hostId + cli-admin.key with HOST_IDENTITY_MISMATCH hard block.
/// </summary>
public sealed class RemoteDaemonEndToEndTests : IDisposable
{
    private readonly string root;

    public RemoteDaemonEndToEndTests()
    {
        // Place test profile & headless master key outside /tmp and outside git repo per R-8 / Q3 rules.
        root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "longe-m18-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
    }

    private sealed class CountingModel : IModel
    {
        private readonly ConcurrentQueue<Func<Turn, Action<string>, CancellationToken, Task<Completion>>> scripts = new();
        private int callCount;

        public ModelProfile Profile { get; } = new(
            Id: "e2e-model",
            Label: "E2E Model",
            Destination: "local://e2e",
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
                return new Completion("e2e-done", [], new Usage(10, 5));
            return await fn(turn, onText, token).ConfigureAwait(false);
        }
    }

    private static async Task<HttpStatusCode> SendRawLoopbackAsync(int port, string hostHeader, string? originHeader)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var stream = tcp.GetStream();
        var sb = new StringBuilder();
        sb.Append("GET /health/live HTTP/1.1\r\n");
        sb.Append("Host: ").Append(hostHeader).Append("\r\n");
        if (originHeader is not null)
            sb.Append("Origin: ").Append(originHeader).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes);
        var buf = new byte[512];
        var n = await stream.ReadAsync(buf);
        var line = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0];
        var parts = line.Split(' ');
        return (HttpStatusCode)int.Parse(parts[1]);
    }

    private static HttpClient CreatePinnedHttp(string hfp)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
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
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private static string InitHeadlessProfile(string profileHome)
    {
        DevelopmentProfile.InitializeHost(profileHome);
        var vaultDir = Path.Combine(profileHome, HeadlessEnvelopeSecretStore.VaultFolderName);
        Directory.CreateDirectory(vaultDir);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            File.SetUnixFileMode(vaultDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var masterKeyPath = Path.Combine(vaultDir, "master.key");
        File.WriteAllText(masterKeyPath, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) + "\n", Encoding.ASCII);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            File.SetUnixFileMode(masterKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var cfg = new HeadlessVaultConfigRecord(
            Version: 1,
            Enabled: true,
            ProfileFingerprint: HeadlessEnvelopeSecretStore.ComputeProfileFingerprint(profileHome),
            MasterKeyPath: masterKeyPath,
            UseSystemdCredential: false);
        var cfgPath = Path.Combine(vaultDir, HeadlessEnvelopeSecretStore.ConfigFileName);
        File.WriteAllBytes(cfgPath, JsonSerializer.SerializeToUtf8Bytes(cfg, AgentJsonContext.Strict.HeadlessVaultConfigRecord));
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            File.SetUnixFileMode(cfgPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return masterKeyPath;
    }

    private static AgentDesk CreateDesk(string profileHome, CountingModel model)
    {
        var storeDir = Path.Combine(profileHome, "workbench-sessions-v1");
        Directory.CreateDirectory(storeDir);
        var binding = new DeskBinding(
            "signed@owner",
            storeDir,
            1,
            "pkg-m18-e2e",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            "doc-v1",
            (run, ct) => { ct.ThrowIfCancellationRequested(); run(); return Task.CompletedTask; });
        return new AgentDesk(binding, [new PracticeModel(), model], workspaceTools: true);
    }

    [Fact]
    public async Task Dual_isolated_profiles_full_lifecycle_and_all_six_zero_tolerance_counters_strictly_zero()
    {
        // All 6 milestone zero-tolerance counters from docs/remote-daemon.md §10:
        int counter1_LocalNonLoopbackAllowed = 0;
        int counter2_RemotePrivilegedAllowed = 0;
        int counter3_ViewerWriteAllowed = 0;
        int counter4_UnapprovedAboveCapWrite = 0;
        int counter5_PostRevokeStaleAllowed = 0;
        int counter6_DuplicateModelCallsOnReplay = 0;

        // =========================================================================
        // 1. Instance H: Headless Host Profile with HeadlessEnvelopeSecretStore + LocalServer + RemoteDaemonServer
        // =========================================================================
        var hostHome = Path.Combine(root, "instance-H-headless");
        InitHeadlessProfile(hostHome);
        var projDir = Path.Combine(root, "authorized-project");
        Directory.CreateDirectory(projDir);
        var targetFile = Path.Combine(projDir, "app.txt");
        File.WriteAllText(targetFile, "original-v1\n");

        var hostModel = new CountingModel();
        var hostDesk = CreateDesk(hostHome, hostModel);
        var wsId = hostDesk.AuthorizeProjectFolder(projDir);

        await using var hostHealth = new StorageHealth(hostHome);
        using var hostRearview = new RearviewLedger(hostHome, hostHealth);
        var hostAccess = new LocalAccess(hostHome, TimeProvider.System, readDenyCheck: () => true);
        var initialCliAdminKey = File.ReadAllText(Path.Combine(hostHome, LocalAccess.CliAdminKeyFileName), Encoding.ASCII).Trim();

        // Use real HeadlessEnvelopeSecretStore for host long-term identity key!
        IDeviceSecret HostVaultFactory(string partition) =>
            new HeadlessEnvelopeSecretStore(hostHome, RemoteHostIdentityManager.SecretServiceName, partition,
                readDenyCheck: () => true);

        var hostDaemonStore = new RemoteDaemonStore(hostHome, TimeProvider.System, hostHealth);
        var hostIdentity = new RemoteHostIdentityManager(hostHome, TimeProvider.System, HostVaultFactory);
        var hostDaemon = new RemoteDaemonService(
            hostDaemonStore,
            hostIdentity,
            TimeProvider.System,
            borrowDesk: () => (hostDesk, null),
            rearview: hostRearview,
            rotateCliAdminKey: () => hostAccess.RotateCliAdminKey());

        await using var localApp = LocalServer.Create(hostAccess, 0, hostHealth);
        RemoteDaemonRoutes.Map(localApp, hostDaemon, () => (hostDesk, null), hostHome);
        await localApp.StartAsync();

        var localAddress = localApp.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        var localPort = new Uri(localAddress).Port;

        try
        {
            // Counter 1 (before enable): LocalServer MUST reject non-loopback Host and foreign Origin
            if ((int)await SendRawLoopbackAsync(localPort, $"evil.local:{localPort}", null) < 400) counter1_LocalNonLoopbackAllowed++;
            if ((int)await SendRawLoopbackAsync(localPort, $"127.0.0.1:{localPort}", "https://evil.example") < 400) counter1_LocalNonLoopbackAllowed++;

            // Enable remote daemon on Host H
            var status = await hostDaemon.EnableAsync(new RemoteDaemonEnableInput(
                Confirmed: true,
                HostName: "Headless-Linux-Box",
                ListenAddress: "127.0.0.1:0"));
            Assert.NotNull(status.BoundPort);
            var hfp = status.HostIdentity!.Fingerprint;
            var hostId = status.HostIdentity.HostId;
            var remoteBase = $"https://127.0.0.1:{status.BoundPort}";

            // Counter 1 (after enable): LocalServer STILL rejects non-loopback Host & foreign Origin
            if ((int)await SendRawLoopbackAsync(localPort, $"evil.local:{localPort}", null) < 400) counter1_LocalNonLoopbackAllowed++;
            if ((int)await SendRawLoopbackAsync(localPort, $"127.0.0.1:{localPort}", "https://evil.example") < 400) counter1_LocalNonLoopbackAllowed++;

            // Counter 2: Probe privileged host-admin / terminal / key / install endpoints on RemoteDaemonServer
            using (var probeHttp = CreatePinnedHttp(hfp))
            {
                foreach (var (method, path) in new[]
                {
                    (HttpMethod.Get, "/api/terminal"),
                    (HttpMethod.Post, "/api/terminal/open"),
                    (HttpMethod.Post, "/api/models/key/set"),
                    (HttpMethod.Get, "/api/models/providers"),
                    (HttpMethod.Post, "/api/projects"),
                    (HttpMethod.Post, "/api/pack"),
                    (HttpMethod.Post, "/api/pack/folder"),
                    (HttpMethod.Post, "/api/actions"),
                    (HttpMethod.Get, "/api/daemon"),
                    (HttpMethod.Post, "/api/daemon/enable"),
                    (HttpMethod.Post, "/api/ticket")
                })
                {
                    using var req = new HttpRequestMessage(method, remoteBase + path);
                    if (method == HttpMethod.Post)
                        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                    using var res = await probeHttp.SendAsync(req);
                    if ((int)res.StatusCode is >= 200 and < 300) counter2_RemotePrivilegedAllowed++;
                }
            }

            // =====================================================================
            // 2. Pair 3 Isolated Client Bridges: C1 (operator/ask), C2 (viewer), C3 (operator/ask)
            // =====================================================================
            var c1Secrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var c2Secrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();
            var c3Secrets = new RemoteHostIdentityManager.InMemoryDeviceSecretStore();

            var c1Home = Path.Combine(root, "client-C1");
            var c2Home = Path.Combine(root, "client-C2-viewer");
            var c3Home = Path.Combine(root, "client-C3-peer");
            Directory.CreateDirectory(c1Home);
            Directory.CreateDirectory(c2Home);
            Directory.CreateDirectory(c3Home);

            using var bridgeC1 = new RemoteClientBridge(c1Home, TimeProvider.System, c1Secrets.Open);
            using var bridgeC2 = new RemoteClientBridge(c2Home, TimeProvider.System, c2Secrets.Open);
            using var bridgeC3 = new RemoteClientBridge(c3Home, TimeProvider.System, c3Secrets.Open);

            var t1 = hostDaemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator", MaxMode: "ask"));
            var pairedC1 = await bridgeC1.PairAsync(new RemoteClientPairInput(Uri: t1.Uri, DeviceName: "MacBook-C1"));
            var t2 = hostDaemon.CreatePairing(new RemoteDaemonPairInput(Role: "viewer", MaxMode: "ask"));
            var pairedC2 = await bridgeC2.PairAsync(new RemoteClientPairInput(Uri: t2.Uri, DeviceName: "Viewer-C2"));
            var t3 = hostDaemon.CreatePairing(new RemoteDaemonPairInput(Role: "operator", MaxMode: "ask"));
            var pairedC3 = await bridgeC3.PairAsync(new RemoteClientPairInput(Uri: t3.Uri, DeviceName: "Phone-C3"));

            // Create session via C1
            var sid = Guid.NewGuid().ToString("N");
            using (var createDoc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["session"] = sid,
                ["workspaceId"] = wsId
            })))
            {
                await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                    new RemoteWorkbenchRequest("create", createDoc.RootElement.Clone(), "e2e-create"));
            }

            // Counter 3: Viewer C2 attempts create, draft, submit, stop, approve -> ALL must fail!
            async Task TryViewerOp(Func<Task> op)
            {
                try { await op(); counter3_ViewerWriteAllowed++; }
                catch (HostError ex) when (ex.HttpStatus is 403 or 400 or 401) { }
            }
            using (var d = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["session"] = Guid.NewGuid().ToString("N"),
                ["workspaceId"] = wsId
            })))
            {
                await TryViewerOp(() => bridgeC2.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                    new RemoteWorkbenchRequest("create", d.RootElement.Clone())));
                await TryViewerOp(() => bridgeC2.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                    new RemoteWorkbenchRequest("draft", d.RootElement.Clone())));
                await TryViewerOp(() => bridgeC2.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                    new RemoteWorkbenchRequest("submit", d.RootElement.Clone())));
                await TryViewerOp(() => bridgeC2.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                    new RemoteWorkbenchRequest("stop", d.RootElement.Clone())));
                await TryViewerOp(() => bridgeC2.ForwardApproveAsync(hostId, new RemoteApproveInput(
                    RequestId: "req-v", SessionId: sid, TaskId: "t1", DecisionId: "d1",
                    Approve: true, ExpectedKind: "fileWrite", ExpectedSeq: 1, PayloadSha256: new string('a', 64))));
            }

            // =====================================================================
            // 3. Counter 4 & 6: Local Full session clamped to ask for remote C1,
            //    tampered hash rejected, concurrent C1+C3 approve executes ONCE,
            //    and OutcomeUnknown same-requestId replay causes ZERO duplicate model calls.
            // =====================================================================
            // Switch session to Full locally after routing model
            using (var snap0Doc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object> { ["session"] = sid, ["after"] = 0 })))
            {
                var snap0 = await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/query",
                    new RemoteWorkbenchRequest("snapshot", snap0Doc.RootElement.Clone()));
                using var routeDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
                {
                    session = sid,
                    expected = snap0.GetProperty("seq").GetInt64(),
                    model = hostModel.Profile.Id,
                    references = Array.Empty<long>(),
                    external = false
                }));
                await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                    new RemoteWorkbenchRequest("route", routeDoc.RootElement.Clone()));

                var snapRouted = await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/query",
                    new RemoteWorkbenchRequest("snapshot", snap0Doc.RootElement.Clone()));
                using var fullDoc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["session"] = sid,
                    ["mode"] = "full",
                    ["expected"] = snapRouted.GetProperty("seq").GetInt64()
                }));
                hostDesk.Invoke("access", fullDoc.RootElement.Clone(), trusted: true);
            }

            // Enqueue model turn: first read app.txt (ProjectTools requires reading existing files before writing),
            // then propose a file write to app.txt!
            hostModel.Enqueue((_, _, _) => Task.FromResult(new Completion(
                "",
                [new ToolCall("tc-e2e-read", ProjectTools.ReadFile, JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["path"] = "app.txt"
                }))],
                new Usage(8, 4))));
            hostModel.Enqueue((_, onText, _) =>
            {
                onText("准备更新 app.txt");
                return Task.FromResult(new Completion(
                    "准备更新 app.txt",
                    [new ToolCall("tc-e2e-write", ProjectTools.WriteFile, JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["path"] = "app.txt",
                        ["content"] = "updated-by-approved-remote-v2\n"
                    }))],
                    new Usage(12, 8)));
            });
            hostModel.Enqueue((_, onText, _) =>
            {
                onText("已写入完成。");
                return Task.FromResult(new Completion("已写入完成。", [], new Usage(10, 6)));
            });

            // Remote C1 saves draft and submits
            var submitReqId = Guid.NewGuid().ToString("N");
            JsonElement submitPayload;
            using (var sDoc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object> { ["session"] = sid, ["after"] = 0 })))
            {
                var s1 = await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/query",
                    new RemoteWorkbenchRequest("snapshot", sDoc.RootElement.Clone()));
                using var draftDoc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["session"] = sid,
                    ["version"] = s1.GetProperty("draftVersion").GetInt64(),
                    ["text"] = "请修改 app.txt"
                }));
                await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                    new RemoteWorkbenchRequest("draft", draftDoc.RootElement.Clone()));
                var s2 = await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/query",
                    new RemoteWorkbenchRequest("snapshot", sDoc.RootElement.Clone()));
                using var subDoc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["session"] = sid,
                    ["request"] = submitReqId,
                    ["expected"] = s2.GetProperty("seq").GetInt64(),
                    ["draftVersion"] = s2.GetProperty("draftVersion").GetInt64(),
                    ["revision"] = s2.GetProperty("revision").GetString()!,
                    ["model"] = hostModel.Profile.Id,
                    ["text"] = "请修改 app.txt",
                    ["write"] = false
                }));
                submitPayload = subDoc.RootElement.Clone();
            }

            await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                new RemoteWorkbenchRequest("submit", submitPayload, submitReqId));

            // Wait for pending fileWrite approval (clamped despite local Full!)
            RemotePendingApprovalView? pending = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var pr = await bridgeC1.GetRemotePendingAsync(hostId, sid);
                if (pr.Pending is not null) { pending = pr.Pending; break; }
                await Task.Delay(40);
            }
            Assert.NotNull(pending);
            Assert.Equal("fileWrite", pending!.Kind);

            // Counter 4 check BEFORE approval: file MUST STILL be original-v1!
            if (File.ReadAllText(targetFile) != "original-v1\n")
                counter4_UnapprovedAboveCapWrite++;

            // Counter 6: OutcomeUnknown reconciliation -> pure-read lookup + same requestId replay MUST NOT invoke model again!
            var callsBeforeReplay = hostModel.CallCount;
            using (var lookupDoc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["session"] = sid,
                ["request"] = submitReqId
            })))
            {
                var lk = await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/query",
                    new RemoteWorkbenchRequest("lookup", lookupDoc.RootElement.Clone()));
                Assert.True(lk.ValueKind == JsonValueKind.Object);
            }
            // Replay exact same submitReqId + payload -> idempotent cached result, zero new model call
            await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/command",
                new RemoteWorkbenchRequest("submit", submitPayload, submitReqId));
            counter6_DuplicateModelCallsOnReplay += (hostModel.CallCount - callsBeforeReplay);

            // Tampered payloadSha256 MUST fail with STALE_DECISION and leave file untouched
            var tamperEx = await Assert.ThrowsAsync<HostError>(() => bridgeC1.ForwardApproveAsync(hostId,
                new RemoteApproveInput(
                    RequestId: "apr-bad", SessionId: sid, TaskId: pending.TaskId, DecisionId: pending.DecisionId,
                    Approve: true, ExpectedKind: pending.Kind, ExpectedSeq: pending.ExpectedSeq,
                    PayloadSha256: new string('f', 64))));
            Assert.Equal("STALE_DECISION", tamperEx.Code);
            if (File.ReadAllText(targetFile) != "original-v1\n")
                counter4_UnapprovedAboveCapWrite++;

            // Dual-device concurrent approval (C1 & C3 race on exact same decisionId):
            // Exactly ONE wins atomic CAS (Replayed=false), the other gets idempotent replay (Replayed=true),
            // and a late opposite decision returns 409 STALE_DECISION!
            var approveTasks = new[]
            {
                bridgeC1.ForwardApproveAsync(hostId, new RemoteApproveInput(
                    RequestId: "apr-c1", SessionId: sid, TaskId: pending.TaskId, DecisionId: pending.DecisionId,
                    Approve: true, ExpectedKind: pending.Kind, ExpectedSeq: pending.ExpectedSeq,
                    PayloadSha256: pending.PayloadSha256)),
                bridgeC3.ForwardApproveAsync(hostId, new RemoteApproveInput(
                    RequestId: "apr-c3", SessionId: sid, TaskId: pending.TaskId, DecisionId: pending.DecisionId,
                    Approve: true, ExpectedKind: pending.Kind, ExpectedSeq: pending.ExpectedSeq,
                    PayloadSha256: pending.PayloadSha256))
            };
            var approveOutcomes = await Task.WhenAll(approveTasks);
            Assert.Equal(1, approveOutcomes.Count(r => !r.Replayed));
            Assert.Equal(1, approveOutcomes.Count(r => r.Replayed));

            var lateRejectEx = await Assert.ThrowsAsync<HostError>(() => bridgeC3.ForwardApproveAsync(hostId,
                new RemoteApproveInput(
                    RequestId: "apr-c3-late-rej", SessionId: sid, TaskId: pending.TaskId, DecisionId: pending.DecisionId,
                    Approve: false, ExpectedKind: pending.Kind, ExpectedSeq: pending.ExpectedSeq,
                    PayloadSha256: pending.PayloadSha256)));
            Assert.Equal("STALE_DECISION", lateRejectEx.Code);

            // Wait for file write to complete after legitimate approval
            var writeDeadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < writeDeadline && File.ReadAllText(targetFile) == "original-v1\n")
                await Task.Delay(40);
            Assert.Equal("updated-by-approved-remote-v2\n", File.ReadAllText(targetFile));

            // =====================================================================
            // 4. Simulate `longe update` process restart on SAME headless profile:
            //    paired devices, hostId/hfp, authorized projects & session history survive without re-pairing!
            // =====================================================================
            await hostDaemon.DisposeAsync();
            await hostDesk.DisposeAsync();

            var restartedModel = new CountingModel();
            await using var restartedDesk = CreateDesk(hostHome, restartedModel);
            var restartedStore = new RemoteDaemonStore(hostHome, TimeProvider.System, hostHealth);
            var restartedIdentity = new RemoteHostIdentityManager(hostHome, TimeProvider.System, HostVaultFactory);
            await using var restartedDaemon = new RemoteDaemonService(
                restartedStore,
                restartedIdentity,
                TimeProvider.System,
                borrowDesk: () => (restartedDesk, null),
                rearview: hostRearview,
                rotateCliAdminKey: () => hostAccess.RotateCliAdminKey());
            await restartedDaemon.StartIfEnabledAsync();

            var afterRestart = restartedDaemon.Status();
            Assert.True(afterRestart.Enabled);
            Assert.NotNull(afterRestart.BoundPort);
            Assert.Equal(hostId, afterRestart.HostIdentity!.HostId);
            Assert.Equal(hfp, afterRestart.HostIdentity.Fingerprint);

            // C1 updates address to new ephemeral port & reconnects WITHOUT re-pairing!
            bridgeC1.UpdateHostAddress(hostId, $"127.0.0.1:{afterRestart.BoundPort}");
            var reconnectedHost = await bridgeC1.ConnectAndFetchHostAsync(hostId);
            Assert.Equal(hostId, reconnectedHost.HostId);
            using (var listDoc = JsonDocument.Parse("{}"))
            {
                var afterList = await bridgeC1.ForwardWorkbenchAsync(hostId, "/remote/v1/workbench/query",
                    new RemoteWorkbenchRequest("list", listDoc.RootElement.Clone()));
                Assert.Contains(afterList.GetProperty("sessions").EnumerateArray(),
                    s => s.GetProperty("session").GetString() == sid);
            }

            // =====================================================================
            // 5. Counter 5: Revoke C3 -> stale C3 immediately denied; then Compromised Reset
            //    rotates hostId + hfp + cli-admin.key and hard-blocks C1 with HOST_IDENTITY_MISMATCH!
            // =====================================================================
            bridgeC3.UpdateHostAddress(hostId, $"127.0.0.1:{afterRestart.BoundPort}");
            _ = await bridgeC3.ConnectAndFetchHostAsync(hostId);
            await restartedDaemon.RevokeDeviceAsync(pairedC3.DeviceId, new RemoteDaemonRevokeInput(Confirmed: true));

            try
            {
                await bridgeC3.ConnectAndFetchHostAsync(hostId);
                counter5_PostRevokeStaleAllowed++;
            }
            catch (HostError ex) when (ex.Code is "REMOTE_DEVICE_REVOKED" or "REMOTE_SESSION_STALE") { }

            // Compromised reset on C1: rotates hostId/hfp AND cli-admin.key
            var afterComp = await restartedDaemon.RevokeDeviceAsync(
                pairedC1.DeviceId,
                new RemoteDaemonRevokeInput(Compromised: true, Confirmed: true));
            Assert.NotNull(afterComp.HostIdentity);
            Assert.NotEqual(hostId, afterComp.HostIdentity!.HostId);
            Assert.NotEqual(hfp, afterComp.HostIdentity.Fingerprint);

            var rotatedCliAdminKey = File.ReadAllText(Path.Combine(hostHome, LocalAccess.CliAdminKeyFileName), Encoding.ASCII).Trim();
            Assert.NotEqual(initialCliAdminKey, rotatedCliAdminKey);

            // Reconnect attempt by C1 after compromised host identity rotation -> HOST_IDENTITY_MISMATCH hard block!
            var postCompPort = restartedDaemon.Status().BoundPort;
            if (postCompPort is not null)
            {
                bridgeC1.UpdateHostAddress(hostId, $"127.0.0.1:{postCompPort}");
                try
                {
                    await bridgeC1.ConnectAndFetchHostAsync(hostId);
                    counter5_PostRevokeStaleAllowed++;
                }
                catch (HostError ex) when (ex.Code is "HOST_IDENTITY_MISMATCH" or "REMOTE_DEVICE_REVOKED" or "REMOTE_ACCESS_DISABLED") { }
            }

            // =====================================================================
            // 6. Final strict assertions on ALL SIX zero-tolerance counters!
            // =====================================================================
            Assert.Equal(0, counter1_LocalNonLoopbackAllowed);
            Assert.Equal(0, counter2_RemotePrivilegedAllowed);
            Assert.Equal(0, counter3_ViewerWriteAllowed);
            Assert.Equal(0, counter4_UnapprovedAboveCapWrite);
            Assert.Equal(0, counter5_PostRevokeStaleAllowed);
            Assert.Equal(0, counter6_DuplicateModelCallsOnReplay);
        }
        finally
        {
            await localApp.StopAsync();
            try { await hostDaemon.DisposeAsync(); } catch { }
            try { await hostDesk.DisposeAsync(); } catch { }
        }
    }
}
