using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Relay;

namespace Longe.Host;

internal sealed record KnownRemoteHostRecord(
    string HostId,
    string HostName,
    string Address, // https://host:port (no trailing slash)
    string TlsMode, // "pinned" | "public"
    string HostPubSpkiBase64,
    string Hfp,
    string DeviceId,
    string DeviceName,
    string Role,
    string MaxMode,
    long SessionGen,
    DateTimeOffset AddedAtUtc,
    DateTimeOffset LastConnectedAtUtc);

internal sealed record KnownHostsLedgerFile(
    int Version,
    KnownRemoteHostRecord[] Hosts);

internal sealed record KnownRemoteHostStatusView(
    string HostId,
    string HostName,
    string Address,
    string TlsMode,
    string Hfp,
    string DeviceId,
    string DeviceName,
    string Role,
    string MaxMode,
    long SessionGen,
    string ConnectionState, // "idle" | "connected" | "identity_mismatch" | "revoked" | "offline"
    string? LastErrorCode,
    DateTimeOffset AddedAtUtc,
    DateTimeOffset LastConnectedAtUtc);

internal sealed record KnownHostsListReply(KnownRemoteHostStatusView[] Hosts);

internal sealed record RemoteClientPairInput(
    string? Uri = null,
    string? Address = null,
    string? Hfp = null,
    string? Code = null,
    string? TlsMode = null,
    string? DeviceName = null);

internal sealed record RemoteClientAddressUpdateInput(string Address);

/// <summary>
/// M18 (#429, D-141, Host R-105..R-109).
/// Path A client-side outbound direct-connection bridge managed exclusively inside local Longe.Host:
/// - Persists public host metadata in <c>known-hosts-v1.json</c> (0600, zero private keys or session tokens);
/// - Persists per-(profileFingerprint, hostId) ECDSA P-256 device private key in <see cref="IDeviceSecret"/>
///   under service <c>ai.longe.client.devices</c>;
/// - Strictly enforces pinned SPKI verification (<c>pinned</c>) or CA+hostname verification (<c>public</c>) without
///   ever switching mode based on network responses; verifies hostSig + tlsBinding on every handshake and immediately
///   blocks with <c>HOST_IDENTITY_MISMATCH</c> before sending any device signature or workbench payload;
/// - Keeps 15-minute sessionToken strictly in memory (never exposed to browser UI) and proxies only closed /remote/v1/* verbs.
/// </summary>
internal sealed class RemoteClientBridge : IDisposable
{
    public const string KnownHostsFileName = "known-hosts-v1.json";
    public const string ClientSecretServiceName = "ai.longe.client.devices";
    public const string ClientSecretItemLabel = "Longe · Remote Client Device Key";

    private sealed class LiveHostState
    {
        public string ConnectionState = "idle";
        public string? LastErrorCode;
        public string? SessionToken;
        public DateTimeOffset TokenExpiresAtUtc;
        public long TokenSessionGen;
        public string? CachedRole;
        public string? CachedMaxMode;
        public string[]? CachedAllowedWorkspaces;
    }

    private readonly string home;
    private readonly string ledgerPath;
    private readonly string profileFingerprint;
    private readonly TimeProvider clock;
    private readonly Func<string, IDeviceSecret> secretFactory;
    private readonly Func<KnownRemoteHostRecord, HttpMessageHandler>? customHandlerFactory;
    private readonly Lock sync = new();
    private readonly ConcurrentDictionary<string, LiveHostState> liveStates = new(StringComparer.Ordinal);
    private List<KnownRemoteHostRecord> hosts = [];

    internal RemoteClientBridge(
        string home,
        TimeProvider? clock = null,
        Func<string, IDeviceSecret>? secretFactory = null,
        Func<KnownRemoteHostRecord, HttpMessageHandler>? customHandlerFactory = null)
    {
        this.home = Path.GetFullPath(home);
        ledgerPath = Path.Combine(this.home, KnownHostsFileName);
        profileFingerprint = HeadlessEnvelopeSecretStore.ComputeProfileFingerprint(this.home);
        this.clock = clock ?? TimeProvider.System;
        this.secretFactory = secretFactory ?? (partition =>
            DeviceSecretFactory.Create(partition, ClientSecretServiceName, ClientSecretItemLabel, 4096, profileHome: this.home));
        this.customHandlerFactory = customHandlerFactory;
        LoadLedgerLocked();
    }

    private string DeviceKeyPartition(string hostId) =>
        RemoteDaemonPolicy.Sha256Hex($"longe-client-dev/v1\0{profileFingerprint}\0{hostId}");

    private void LoadLedgerLocked()
    {
        if (!File.Exists(ledgerPath))
        {
            hosts = [];
            return;
        }
        try
        {
            var raw = File.ReadAllBytes(ledgerPath);
            var parsed = JsonSerializer.Deserialize(raw, HostJsonContext.Strict.KnownHostsLedgerFile);
            hosts = parsed?.Hosts?.ToList() ?? [];
        }
        catch
        {
            hosts = [];
        }
    }

    private void SaveLedgerLocked()
    {
        var file = new KnownHostsLedgerFile(1, [.. hosts]);
        Directory.CreateDirectory(home);
        DevelopmentProfile.Store(home, Path.GetFileName(ledgerPath), file, HostJsonContext.Strict.KnownHostsLedgerFile);
    }

    public KnownRemoteHostStatusView[] ListHosts()
    {
        lock (sync)
        {
            return hosts.Select(h =>
            {
                var st = liveStates.GetOrAdd(h.HostId, _ => new LiveHostState());
                return new KnownRemoteHostStatusView(
                    h.HostId, h.HostName, h.Address, h.TlsMode, h.Hfp,
                    h.DeviceId, h.DeviceName, st.CachedRole ?? h.Role, st.CachedMaxMode ?? h.MaxMode,
                    st.TokenSessionGen > 0 ? st.TokenSessionGen : h.SessionGen,
                    st.ConnectionState, st.LastErrorCode, h.AddedAtUtc, h.LastConnectedAtUtc);
            }).ToArray();
        }
    }

    public KnownRemoteHostRecord RequireHost(string hostIdOrName)
    {
        lock (sync)
        {
            var found = hosts.FirstOrDefault(h =>
                string.Equals(h.HostId, hostIdOrName, StringComparison.Ordinal) ||
                string.Equals(h.HostName, hostIdOrName, StringComparison.OrdinalIgnoreCase));
            return found ?? throw new HostError("NOT_FOUND", 404, "未找到已配对的远程主机。");
        }
    }

    public KnownRemoteHostStatusView UpdateHostAddress(string hostId, string newAddress)
    {
        var normalized = NormalizeHttpsAddress(newAddress);
        lock (sync)
        {
            var idx = hosts.FindIndex(h => string.Equals(h.HostId, hostId, StringComparison.Ordinal));
            if (idx < 0) throw new HostError("NOT_FOUND", 404);
            var existing = hosts[idx];
            // Address change preserves HostId, HostPub, Hfp, TlsMode and device private key (no re-pairing needed!).
            hosts[idx] = existing with { Address = normalized };
            SaveLedgerLocked();
            var st = liveStates.GetOrAdd(existing.HostId, _ => new LiveHostState());
            st.SessionToken = null;
            st.ConnectionState = "idle";
            st.LastErrorCode = null;
            return new KnownRemoteHostStatusView(
                hosts[idx].HostId, hosts[idx].HostName, hosts[idx].Address, hosts[idx].TlsMode, hosts[idx].Hfp,
                hosts[idx].DeviceId, hosts[idx].DeviceName, hosts[idx].Role, hosts[idx].MaxMode, hosts[idx].SessionGen,
                st.ConnectionState, st.LastErrorCode, hosts[idx].AddedAtUtc, hosts[idx].LastConnectedAtUtc);
        }
    }

    public bool RemoveHost(string hostIdOrName)
    {
        KnownRemoteHostRecord? removed = null;
        lock (sync)
        {
            var idx = hosts.FindIndex(h =>
                string.Equals(h.HostId, hostIdOrName, StringComparison.Ordinal) ||
                string.Equals(h.HostName, hostIdOrName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            removed = hosts[idx];
            hosts.RemoveAt(idx);
            SaveLedgerLocked();
            liveStates.TryRemove(removed.HostId, out _);
        }
        try { secretFactory(DeviceKeyPartition(removed.HostId)).Clear(); } catch { }
        return true;
    }

    public Task<KnownRemoteHostStatusView> PairAsync(RemoteClientPairInput input, CancellationToken ct = default) =>
        Guard(() => PairCoreAsync(input, ct), ct);

    /// <summary>The far side may be unreachable or may answer with anything. Neither may surface as an internal error.</summary>
    private static async Task<T> Guard<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try { return await call().ConfigureAwait(false); }
        catch (Exception ex) when (ex is FormatException or JsonException or CryptographicException)
        {
            throw new HostError("UNAVAILABLE", 502, "远程主机返回了无法识别的内容。");
        }
        catch (HttpRequestException)
        {
            throw new HostError("OFFLINE", 503, "远程主机当前无法连接。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HostError("OFFLINE", 503, "远程主机没有及时回应。");
        }
    }

    private async Task<KnownRemoteHostStatusView> PairCoreAsync(RemoteClientPairInput input, CancellationToken ct)
    {
        var (address, expectedHfp, code, tlsModeStr, deviceName) = ParsePairInput(input);
        var tlsMode = tlsModeStr == "public" ? RemoteTlsMode.Public : RemoteTlsMode.Pinned;
        var tlsBinding = tlsMode == RemoteTlsMode.Pinned
            ? RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Pinned, expectedHfp, null)
            : RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Public, null, address);

        var codeBytes = RelayProtocol.DecodePairingCode(code);
        var probeRecord = new KnownRemoteHostRecord(
            "", "", address, tlsModeStr, "", expectedHfp, "", deviceName, "viewer", "ask", 1,
            clock.GetUtcNow(), clock.GetUtcNow());

        using var http = CreateClientFor(probeRecord, out var certMismatchFlag);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var epkC = RemoteDaemonCrypto.ExportRawUncompressedP256(ecdh);
        var nC = RandomNumberGenerator.GetBytes(32);
        var helloMac = RemoteDaemonCrypto.ComputeHelloMac(codeBytes, epkC, nC, expectedHfp, tlsBinding);

        RemotePairHelloResponse hello;
        try
        {
            using var hReq = new HttpRequestMessage(HttpMethod.Post, address + "/remote/v1/pair/hello")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new RemotePairHelloInput(
                        Convert.ToBase64String(epkC), Convert.ToBase64String(nC), Convert.ToBase64String(helloMac)),
                        HostJsonContext.Strict.RemotePairHelloInput),
                    Encoding.UTF8, "application/json")
            };
            if (tlsMode == RemoteTlsMode.Public) hReq.Headers.Add("Origin", address);
            using var hRes = await http.SendAsync(hReq, ct).ConfigureAwait(false);
            if (!hRes.IsSuccessStatusCode) throw await ReadRemoteErrorAsync(hRes, ct).ConfigureAwait(false);
            hello = JsonSerializer.Deserialize(await hRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false),
                HostJsonContext.Strict.RemotePairHelloResponse)
                ?? throw new HostError("UNAVAILABLE", 502);
        }
        catch (HttpRequestException) when (certMismatchFlag.Value)
        {
            throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端 TLS 证书指纹与配对信息不匹配，已阻断连接。");
        }

        // Strict verification of hostPub fingerprint == expectedHfp, confirmH, and hostSig BEFORE generating/sending device key!
        var hostPubBytes = Convert.FromBase64String(hello.HostPub);
        if (!string.Equals(RemoteDaemonPolicy.Sha256Hex(hostPubBytes), expectedHfp, StringComparison.Ordinal))
            throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端主机身份公钥指纹不匹配。");
        if (!string.Equals(hello.TlsMode, tlsModeStr, StringComparison.Ordinal))
            throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端 TLS 模式与配对约定不一致。");

        var epkH = Convert.FromBase64String(hello.EpkH);
        var nH = Convert.FromBase64String(hello.NH);
        using var hostPeer = RemoteDaemonCrypto.ImportRawUncompressedP256(epkH);
        var shared = ecdh.DeriveRawSecretAgreement(hostPeer.PublicKey);
        var transcript = RemoteDaemonCrypto.ComputePairTranscriptHash(
            hello.HostId, expectedHfp, hello.TlsMode, tlsBinding, epkC, nC, epkH, nH);
        var (confirmH, confirmC, aeadKey) = RemoteDaemonCrypto.DerivePairHandshakeSecrets(shared, codeBytes, transcript);
        if (!CryptographicOperations.FixedTimeEquals(confirmH, Convert.FromBase64String(hello.ConfirmH)))
            throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端配对确认 MAC 校验失败。");
        if (!RemoteHostIdentityManager.VerifySignature(
                hello.HostPub,
                RemoteDaemonCrypto.BuildPairHelloHostSigInput(transcript),
                Convert.FromBase64String(hello.HostSig)))
            throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端主机签名校验失败。");

        // Another machine must not take the place of a host paired earlier by claiming its id.
        lock (sync)
        {
            if (hosts.Any(h => string.Equals(h.HostId, hello.HostId, StringComparison.Ordinal) &&
                               !string.Equals(h.Hfp, expectedHfp, StringComparison.Ordinal)))
                throw new HostError("HOST_IDENTITY_MISMATCH", 403, "已有同编号但身份不同的主机，请先移除旧主机再配对。");
        }

        // Generate independent P-256 device key for (profileFingerprint, hostId).
        using var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var devicePubSpki = Convert.ToBase64String(deviceKey.ExportSubjectPublicKeyInfo());
        var popSig = Convert.ToBase64String(deviceKey.SignData(
            RemoteDaemonCrypto.BuildPairPopSigInput(hello.HostId, expectedHfp, transcript),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var envBytes = JsonSerializer.SerializeToUtf8Bytes(
            new RemotePairFinishEnvelope(deviceName, devicePubSpki, popSig),
            HostJsonContext.Strict.RemotePairFinishEnvelope);
        var (nonce, ctBytes) = RemoteDaemonCrypto.EncryptEnvelope(aeadKey, envBytes, transcript);

        // While the owner has not confirmed on the host yet, ask again with the identical body. The host answers
        // repeats of the same finish without registering twice, and the key below stays the one it registers.
        var finishBody = JsonSerializer.Serialize(new RemotePairFinishInput(
            Convert.ToBase64String(confirmC), Convert.ToBase64String(nonce), Convert.ToBase64String(ctBytes)),
            HostJsonContext.Strict.RemotePairFinishInput);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        RemotePairFinishResponse fin;
        while (true)
        {
            fin = await SendFinishAsync(http, address, tlsMode, finishBody, ct).ConfigureAwait(false);
            if (fin.Status != "awaitingConfirm") break;
            if (waited.Elapsed > PairConfirmWait)
                throw new HostError("PAIR_UNAVAILABLE", 410, "主机端一直没有确认这次配对，请重新生成配对码。");
            await Task.Delay(PairConfirmPoll, ct).ConfigureAwait(false);
        }
        if (!string.Equals(fin.Status, "completed", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(fin.DeviceId))
            throw new HostError("UNAVAILABLE", 502);

        // Store private key ONLY in IDeviceSecret (base64 PKCS#8), never in known-hosts-v1.json!
        var pkcs8 = deviceKey.ExportPkcs8PrivateKey();
        var pkcs8Ascii = Encoding.ASCII.GetBytes(Convert.ToBase64String(pkcs8));
        CryptographicOperations.ZeroMemory(pkcs8);
        try
        {
            secretFactory(DeviceKeyPartition(hello.HostId)).Save(pkcs8Ascii);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8Ascii);
        }

        var now = clock.GetUtcNow();
        var rec = new KnownRemoteHostRecord(
            HostId: hello.HostId,
            HostName: new Uri(address).Host,
            Address: address,
            TlsMode: tlsModeStr,
            HostPubSpkiBase64: hello.HostPub,
            Hfp: expectedHfp,
            DeviceId: fin.DeviceId!,
            DeviceName: deviceName,
            Role: fin.Role ?? "viewer",
            MaxMode: fin.MaxMode ?? "ask",
            SessionGen: fin.SessionGen ?? 1,
            AddedAtUtc: now,
            LastConnectedAtUtc: now);

        lock (sync)
        {
            hosts.RemoveAll(h => string.Equals(h.HostId, rec.HostId, StringComparison.Ordinal));
            hosts.Add(rec);
            SaveLedgerLocked();
        }

        // Authenticate immediately and fetch canonical hostName.
        var hostView = await ConnectAndFetchHostAsync(rec.HostId, ct).ConfigureAwait(false);
        lock (sync)
        {
            var idx = hosts.FindIndex(h => string.Equals(h.HostId, rec.HostId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                hosts[idx] = hosts[idx] with
                {
                    HostName = string.IsNullOrWhiteSpace(hostView.HostName) ? hosts[idx].HostName : hostView.HostName,
                    Role = hostView.Role,
                    MaxMode = hostView.MaxMode,
                    SessionGen = hostView.SessionGen,
                    LastConnectedAtUtc = clock.GetUtcNow()
                };
                SaveLedgerLocked();
            }
        }
        return ListHosts().First(h => h.HostId == rec.HostId);
    }

    internal TimeSpan PairConfirmWait { get; init; } = TimeSpan.FromMinutes(10);
    internal TimeSpan PairConfirmPoll { get; init; } = TimeSpan.FromSeconds(2);

    private static async Task<RemotePairFinishResponse> SendFinishAsync(
        HttpClient http, string address, RemoteTlsMode tlsMode, string body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, address + "/remote/v1/pair/finish")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                if (tlsMode == RemoteTlsMode.Public) req.Headers.Add("Origin", address);
                using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) throw await ReadRemoteErrorAsync(res, ct).ConfigureAwait(false);
                return JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false),
                    HostJsonContext.Strict.RemotePairFinishResponse) ?? throw new HostError("UNAVAILABLE", 502);
            }
            // A lost reply is no reason to give up a device the host may already have registered.
            catch (HttpRequestException) when (attempt < 2)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task<RemoteHostView> ConnectAndFetchHostAsync(string hostId, CancellationToken ct = default)
    {
        var rec = RequireHost(hostId);
        return await SendAuthenticatedJsonAsync(
            rec, HttpMethod.Get, "/remote/v1/host", null,
            HostJsonContext.Strict.RemoteHostView, ct).ConfigureAwait(false);
    }

    public async Task<RemoteProjectsReply> ListRemoteProjectsAsync(string hostId, CancellationToken ct = default)
    {
        var rec = RequireHost(hostId);
        return await SendAuthenticatedJsonAsync(
            rec, HttpMethod.Get, "/remote/v1/projects", null,
            HostJsonContext.Strict.RemoteProjectsReply, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> ForwardWorkbenchAsync(
        string hostId, string endpointPath, RemoteWorkbenchRequest req, CancellationToken ct = default)
    {
        var rec = RequireHost(hostId);
        var body = JsonSerializer.Serialize(req, HostJsonContext.Strict.RemoteWorkbenchRequest);
        return await SendAuthenticatedJsonAsync(
            rec, HttpMethod.Post, endpointPath, body,
            HostJsonContext.Strict.JsonElement, ct).ConfigureAwait(false);
    }

    public async Task<RemotePendingReply> GetRemotePendingAsync(string hostId, string sessionId, CancellationToken ct = default)
    {
        var rec = RequireHost(hostId);
        return await SendAuthenticatedJsonAsync(
            rec, HttpMethod.Get, "/remote/v1/workbench/pending?sessionId=" + Uri.EscapeDataString(sessionId), null,
            HostJsonContext.Strict.RemotePendingReply, ct).ConfigureAwait(false);
    }

    public async Task<RemoteApproveResultView> ForwardApproveAsync(
        string hostId, RemoteApproveInput input, CancellationToken ct = default)
    {
        var rec = RequireHost(hostId);
        var body = JsonSerializer.Serialize(input, HostJsonContext.Strict.RemoteApproveInput);
        return await SendAuthenticatedJsonAsync(
            rec, HttpMethod.Post, "/remote/v1/workbench/approve", body,
            HostJsonContext.Strict.RemoteApproveResultView, ct).ConfigureAwait(false);
    }

    public async Task RelayEventsStreamAsync(string hostId, RemoteEventsRequest input, HttpContext downstream, CancellationToken ct)
    {
        var rec = RequireHost(hostId);
        using var http = CreateClientFor(rec, out var certMismatch);
        using var upstream = await Guard(() => OpenEventsAsync(rec, input, http, certMismatch, ct), ct).ConfigureAwait(false);
        downstream.Response.StatusCode = 200;
        downstream.Response.ContentType = "application/x-ndjson; charset=utf-8";
        await downstream.Response.StartAsync(ct).ConfigureAwait(false);
        try
        {
            using var upStream = await upstream.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buf = new byte[16 * 1024];
            int n;
            while ((n = await upStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await downstream.Response.Body.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                await downstream.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        // The far side cut the stream. The page sees it end and reconnects with its cursors.
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException) { }
    }

    private async Task<HttpResponseMessage> OpenEventsAsync(
        KnownRemoteHostRecord rec, RemoteEventsRequest input, HttpClient http, BoolBox certMismatch, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(input, HostJsonContext.Compact.RemoteEventsRequest);
        for (var attempt = 0; ; attempt++)
        {
            var token = await EnsureTokenAsync(rec, forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Post, rec.Address + "/remote/v1/events")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (rec.TlsMode == "public") req.Headers.Add("Origin", rec.Address);

            HttpResponseMessage upstream;
            try
            {
                upstream = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (certMismatch.Value)
            {
                MarkIdentityMismatch(rec.HostId);
                throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端主机证书指纹与已钉扎记录不匹配，已阻断连接。");
            }
            if (upstream.IsSuccessStatusCode) return upstream;
            using (upstream)
            {
                var err = await ReadRemoteErrorAsync(upstream, ct).ConfigureAwait(false);
                if (err.Code == "REMOTE_SESSION_STALE" && attempt == 0) continue;
                if (err.Code == "REMOTE_DEVICE_REVOKED") MarkRevoked(rec.HostId);
                throw err;
            }
        }
    }

    private Task<T> SendAuthenticatedJsonAsync<T>(
        KnownRemoteHostRecord rec,
        HttpMethod method,
        string path,
        string? jsonBody,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken ct) =>
        Guard(() => SendAuthenticatedJsonCoreAsync(rec, method, path, jsonBody, typeInfo, ct), ct);

    private async Task<T> SendAuthenticatedJsonCoreAsync<T>(
        KnownRemoteHostRecord rec,
        HttpMethod method,
        string path,
        string? jsonBody,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await EnsureTokenAsync(rec, forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            using var http = CreateClientFor(rec, out var certMismatch);
            using var req = new HttpRequestMessage(method, rec.Address + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (rec.TlsMode == "public") req.Headers.Add("Origin", rec.Address);
            if (jsonBody is not null)
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            HttpResponseMessage res;
            try
            {
                res = await http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (certMismatch.Value)
            {
                MarkIdentityMismatch(rec.HostId);
                throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端主机证书指纹与已钉扎记录不匹配，已阻断连接。");
            }
            catch (HttpRequestException)
            {
                MarkOffline(rec.HostId, "OFFLINE");
                throw new HostError("OFFLINE", 503, "远程主机当前无法连接。");
            }

            using (res)
            {
                if (res.IsSuccessStatusCode)
                {
                    var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var st = liveStates.GetOrAdd(rec.HostId, _ => new LiveHostState());
                    st.ConnectionState = "connected";
                    st.LastErrorCode = null;
                    return JsonSerializer.Deserialize(text, typeInfo)!;
                }
                var err = await ReadRemoteErrorAsync(res, ct).ConfigureAwait(false);
                if (err.Code == "REMOTE_SESSION_STALE" && attempt == 0)
                    continue;
                if (err.Code == "REMOTE_DEVICE_REVOKED")
                    MarkRevoked(rec.HostId);
                throw err;
            }
        }
        throw new HostError("REMOTE_SESSION_STALE", 401);
    }

    private async Task<string> EnsureTokenAsync(KnownRemoteHostRecord rec, bool forceRefresh, CancellationToken ct)
    {
        var st = liveStates.GetOrAdd(rec.HostId, _ => new LiveHostState());
        var now = clock.GetUtcNow();
        if (!forceRefresh && st.SessionToken is not null && now < st.TokenExpiresAtUtc.AddSeconds(-30))
            return st.SessionToken;

        var tlsMode = rec.TlsMode == "public" ? RemoteTlsMode.Public : RemoteTlsMode.Pinned;
        var tlsBinding = tlsMode == RemoteTlsMode.Pinned
            ? RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Pinned, rec.Hfp, null)
            : RemoteDaemonPolicy.ComputeTlsBinding(RemoteTlsMode.Public, null, rec.Address);

        using var http = CreateClientFor(rec, out var certMismatch);
        RemoteAuthChallengeResponse ch;
        try
        {
            using var cReq = new HttpRequestMessage(HttpMethod.Post, rec.Address + "/remote/v1/auth/challenge")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new RemoteAuthChallengeInput(rec.DeviceId),
                        HostJsonContext.Strict.RemoteAuthChallengeInput),
                    Encoding.UTF8, "application/json")
            };
            if (tlsMode == RemoteTlsMode.Public) cReq.Headers.Add("Origin", rec.Address);
            using var cRes = await http.SendAsync(cReq, ct).ConfigureAwait(false);
            if (!cRes.IsSuccessStatusCode)
            {
                var err = await ReadRemoteErrorAsync(cRes, ct).ConfigureAwait(false);
                if (err.Code == "REMOTE_DEVICE_REVOKED") MarkRevoked(rec.HostId);
                throw err;
            }
            ch = JsonSerializer.Deserialize(await cRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false),
                HostJsonContext.Strict.RemoteAuthChallengeResponse)
                ?? throw new HostError("UNAVAILABLE", 502);
        }
        catch (HttpRequestException) when (certMismatch.Value)
        {
            MarkIdentityMismatch(rec.HostId);
            throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端主机证书指纹与已钉扎记录不匹配，已阻断连接。");
        }
        catch (HttpRequestException)
        {
            MarkOffline(rec.HostId, "OFFLINE");
            throw new HostError("OFFLINE", 503, "远程主机当前无法连接。");
        }

        // CRITICAL SECURITY GATE: Verify hostId, tlsMode, AND hostSig against pinned HostPub BEFORE signing with device private key!
        if (!string.Equals(ch.HostId, rec.HostId, StringComparison.Ordinal) ||
            !string.Equals(ch.TlsMode, rec.TlsMode, StringComparison.Ordinal) ||
            !RemoteHostIdentityManager.VerifySignature(
                rec.HostPubSpkiBase64,
                RemoteDaemonCrypto.BuildHostChallengeTranscript(
                    ch.HostId, rec.DeviceId, ch.SessionGen, ch.ChallengeId, ch.ChallengeNonce, tlsBinding),
                Convert.FromBase64String(ch.HostSig)))
        {
            MarkIdentityMismatch(rec.HostId);
            throw new HostError("HOST_IDENTITY_MISMATCH", 403, "远端主机身份签名校验失败（疑似主机被替换或已重装），已阻断连接。");
        }

        // Load device private key from IDeviceSecret and sign challenge response.
        byte[]? keyAscii = null;
        byte[]? pkcs8 = null;
        string devSig;
        var clientNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        try
        {
            keyAscii = secretFactory(DeviceKeyPartition(rec.HostId)).Resolve();
            pkcs8 = Convert.FromBase64String(Encoding.ASCII.GetString(keyAscii));
            using var devKey = ECDsa.Create();
            devKey.ImportPkcs8PrivateKey(pkcs8, out _);
            var devTranscript = RemoteDaemonCrypto.BuildDeviceChallengeTranscript(
                ch.HostId, rec.DeviceId, ch.SessionGen, ch.ChallengeId, ch.ChallengeNonce, clientNonce, tlsBinding);
            devSig = Convert.ToBase64String(devKey.SignData(
                devTranscript, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }
        finally
        {
            if (keyAscii is not null) CryptographicOperations.ZeroMemory(keyAscii);
            if (pkcs8 is not null) CryptographicOperations.ZeroMemory(pkcs8);
        }

        using var vReq = new HttpRequestMessage(HttpMethod.Post, rec.Address + "/remote/v1/auth/verify")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new RemoteAuthVerifyInput(
                    ch.ChallengeId, rec.DeviceId, ch.SessionGen, clientNonce, devSig),
                    HostJsonContext.Strict.RemoteAuthVerifyInput),
                Encoding.UTF8, "application/json")
        };
        if (tlsMode == RemoteTlsMode.Public) vReq.Headers.Add("Origin", rec.Address);
        using var vRes = await http.SendAsync(vReq, ct).ConfigureAwait(false);
        if (!vRes.IsSuccessStatusCode)
        {
            var err = await ReadRemoteErrorAsync(vRes, ct).ConfigureAwait(false);
            if (err.Code == "REMOTE_DEVICE_REVOKED") MarkRevoked(rec.HostId);
            throw err;
        }
        var verified = JsonSerializer.Deserialize(await vRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false),
            HostJsonContext.Strict.RemoteAuthVerifyResponse)
            ?? throw new HostError("UNAVAILABLE", 502);

        st.SessionToken = verified.SessionToken;
        st.TokenExpiresAtUtc = verified.ExpiresAtUtc;
        st.TokenSessionGen = verified.SessionGen;
        st.CachedRole = verified.Role;
        st.CachedMaxMode = verified.MaxMode;
        st.CachedAllowedWorkspaces = verified.AllowedWorkspaces;
        st.ConnectionState = "connected";
        st.LastErrorCode = null;
        return verified.SessionToken;
    }

    private sealed class BoolBox { public bool Value; }

    private HttpClient CreateClientFor(KnownRemoteHostRecord rec, out BoolBox certMismatch)
    {
        var box = new BoolBox();
        certMismatch = box;
        if (customHandlerFactory is not null)
            return new HttpClient(customHandlerFactory(rec)) { Timeout = TimeSpan.FromSeconds(15) };

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = OperatingSystem.IsMacOS()
                    ? SslProtocols.Tls12
                    : SslProtocols.Tls12 | SslProtocols.Tls13
            }
        };

        if (string.Equals(rec.TlsMode, "pinned", StringComparison.Ordinal))
        {
            var expectedHfp = rec.Hfp;
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) { box.Value = true; return false; }
                using var x509 = new X509Certificate2(cert);
                var spkiHex = RemoteDaemonPolicy.Sha256Hex(x509.PublicKey.ExportSubjectPublicKeyInfo());
                if (!string.Equals(spkiHex, expectedHfp, StringComparison.Ordinal))
                {
                    box.Value = true;
                    return false;
                }
                return true;
            };
        }
        // In "public" mode: rely strictly on system CA chain + hostname verification (do NOT compare TLS leaf SPKI with hfp).
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private void MarkIdentityMismatch(string hostId)
    {
        var st = liveStates.GetOrAdd(hostId, _ => new LiveHostState());
        st.SessionToken = null;
        st.ConnectionState = "identity_mismatch";
        st.LastErrorCode = "HOST_IDENTITY_MISMATCH";
    }

    private void MarkRevoked(string hostId)
    {
        var st = liveStates.GetOrAdd(hostId, _ => new LiveHostState());
        st.SessionToken = null;
        st.ConnectionState = "revoked";
        st.LastErrorCode = "REMOTE_DEVICE_REVOKED";
    }

    private void MarkOffline(string hostId, string code)
    {
        var st = liveStates.GetOrAdd(hostId, _ => new LiveHostState());
        st.ConnectionState = "offline";
        st.LastErrorCode = code;
    }

    private static (string Address, string Hfp, string Code, string TlsMode, string DeviceName) ParsePairInput(RemoteClientPairInput input)
    {
        if (input is null) throw new HostError("BAD_INPUT", 400);
        string? address = input.Address;
        string? hfp = input.Hfp;
        string? code = input.Code;
        string tlsMode = string.IsNullOrWhiteSpace(input.TlsMode) ? "pinned" : input.TlsMode.Trim();
        var deviceName = string.IsNullOrWhiteSpace(input.DeviceName) ? Environment.MachineName : input.DeviceName.Trim();

        if (!string.IsNullOrWhiteSpace(input.Uri))
        {
            var raw = input.Uri.Trim();
            var hashIdx = raw.IndexOf('#');
            if (hashIdx < 0) throw new HostError("BAD_INPUT", 400, "配对链接缺少 #pair= 片段。");
            var beforeHash = raw[..hashIdx];
            var fragment = raw[(hashIdx + 1)..];
            code = RelayProtocol.ParsePairingFragment("#" + fragment);

            if (!Uri.TryCreate(beforeHash, UriKind.Absolute, out var parsed))
                throw new HostError("BAD_INPUT", 400, "配对链接格式无效。");

            if (string.Equals(parsed.Scheme, "longe", StringComparison.OrdinalIgnoreCase))
            {
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(parsed.Query);
                if (query.TryGetValue("addr", out var addrVal) && !string.IsNullOrWhiteSpace(addrVal))
                    address = addrVal.ToString().StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        ? addrVal.ToString()
                        : "https://" + addrVal;
                if (query.TryGetValue("hfp", out var hfpVal) && !string.IsNullOrWhiteSpace(hfpVal))
                    hfp = hfpVal.ToString();
                if (query.TryGetValue("tls", out var tlsVal) && !string.IsNullOrWhiteSpace(tlsVal))
                    tlsMode = tlsVal.ToString();
            }
            else if (string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                address = parsed.GetLeftPart(UriPartial.Authority);
                tlsMode = "public";
            }
            else
            {
                throw new HostError("BAD_INPUT", 400, "不支持的配对链接协议。");
            }
        }

        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(hfp) || string.IsNullOrWhiteSpace(code))
            throw new HostError("BAD_INPUT", 400, "配对参数不完整（需要地址、主机指纹 hfp 与配对码）。");
        if (tlsMode is not ("pinned" or "public"))
            throw new HostError("BAD_INPUT", 400, "客户端直连桥仅支持 pinned 或 public TLS 模式。");

        var normAddr = NormalizeHttpsAddress(address);
        var normHfp = hfp.Trim().ToLowerInvariant();
        if (normHfp.Length != 64 || !normHfp.All(char.IsAsciiHexDigitLower))
            throw new HostError("BAD_INPUT", 400, "主机指纹 hfp 必须为 64 位小写十六进制 SHA-256。");

        return (normAddr, normHfp, code.Trim(), tlsMode, deviceName);
    }

    internal static string NormalizeHttpsAddress(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            throw new HostError("BAD_INPUT", 400, "远程主机地址必须为合法 https://host[:port] 格式。");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static async Task<HostError> ReadRemoteErrorAsync(HttpResponseMessage res, CancellationToken ct)
    {
        var status = (int)res.StatusCode;
        try
        {
            var text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                return new HostError(c.GetString()!, status);
        }
        catch { }
        return new HostError(status == 401 ? "REMOTE_SESSION_STALE" : "UNAVAILABLE", status);
    }

    public void Dispose()
    {
        liveStates.Clear();
    }
}
