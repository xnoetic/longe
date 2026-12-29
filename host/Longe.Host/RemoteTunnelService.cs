using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Relay;

namespace Longe.Host;

internal sealed record RemoteTransportError(string Code);
internal sealed record RemoteDenied(string Code, string Banner);
internal sealed record RemoteChallenge(string Code, string Banner, RemoteConfirmationCard ConfirmationCard);
internal sealed record RemoteSummary(string Banner, string AccessMode, int ApplicationCount);
internal sealed record RemoteGrant(bool Authorized, bool Applied, string Banner, string AccessMode,
    string? CardId, string? TargetVersion, string PayloadHash);
internal sealed record RemoteCapabilities(string Banner, string Caller, string DeviceId, long SessionGen,
    string AccessMode, string[] AllowedCapabilities, string[] ForbiddenCapabilities);

internal sealed record PairingTicket(
    string PairingId,
    string RoutingTokenHex,
    string Fragment,
    string? RelayUrl,
    DateTimeOffset ExpiresUtc);

internal sealed record ActiveTunnelView(
    string SessionId,
    string DeviceId,
    string DeviceName,
    long SessionGen,
    DateTimeOffset ConnectedUtc);

/// <summary>
/// R-73..R-76 (D-104, #247). Outbound-only relayE2E/v1 tunnel host service.
/// Never listens on any non-loopback socket and never reuses local ui/lg authority.
/// </summary>
internal sealed class RemoteTunnelService(RemoteAccessStore store, ApplicationCenter center, TimeProvider? clock = null) : IAsyncDisposable
{
    private sealed class LiveTunnel(
        string sessionId,
        RemoteTunnelIdentity identity,
        string deviceName,
        DateTimeOffset connectedUtc,
        WebSocketRelayTransport transport,
        RelayE2ESession session,
        CancellationTokenSource cts)
    {
        public string SessionId { get; } = sessionId;
        public RemoteTunnelIdentity Identity { get; } = identity;
        public string DeviceName { get; } = deviceName;
        public DateTimeOffset ConnectedUtc { get; } = connectedUtc;
        public WebSocketRelayTransport Transport { get; } = transport;
        public RelayE2ESession Session { get; } = session;
        public CancellationTokenSource Cts { get; } = cts;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PendingPairing(
        string pairingId,
        string routingTokenHex,
        string pairingCode,
        long generation,
        DateTimeOffset expiresUtc,
        CancellationTokenSource cts)
    {
        public string PairingId { get; } = pairingId;
        public string RoutingTokenHex { get; } = routingTokenHex;
        public string PairingCode { get; } = pairingCode;
        public long Generation { get; } = generation;
        public DateTimeOffset ExpiresUtc { get; } = expiresUtc;
        public CancellationTokenSource Cts { get; } = cts;
        public TaskCompletionSource<bool> Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Loop { get; set; }
    }

    private readonly Lock admission = new();
    private bool stopping;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, LiveTunnel> active = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingPairing> pending = new(StringComparer.Ordinal);

    private static readonly string[] ForbiddenCapabilityNames =
    [
        "terminalHub", "developerPack", "appInstall", "appUninstall",
        "editModelKey", "addFolderGrant", "remoteSettingsAdmin"
    ];

    private static readonly string[] AllowedCapabilityNames =
    [
        "readState", "requestLocalConfirmation"
    ];

    public IReadOnlyList<ActiveTunnelView> ActiveSessions() =>
        active.Values.Where(t => !t.Session.IsClosed)
            .Select(t => new ActiveTunnelView(t.SessionId, t.Identity.DeviceId, t.DeviceName, t.Identity.SessionGen, t.ConnectedUtc))
            .OrderBy(t => t.ConnectedUtc)
            .ToArray();

    public string? PendingId()
    {
        lock (admission) return pending.Values.FirstOrDefault(p => !p.Cts.IsCancellationRequested &&
            p.ExpiresUtc > time.GetUtcNow())?.PairingId;
    }

    public void CancelPairing(string id)
    {
        lock (admission)
        {
            if (pending.TryRemove(id, out var old)) old.Cts.Cancel();
        }
    }

    public void Enable(string? relayUrl)
    {
        lock (admission)
        {
            if (stopping) throw new HostError("REMOTE_ACCESS_DISABLED",403);
            if (!store.Read().Enabled) store.SetEnabled(true, relayUrl);
        }
    }

    // R-76. An explicit, local, single-use ticket. Creating a ticket can never re-enable access.
    public async Task<PairingTicket> CreatePairingAsync(string? relayUrl, CancellationToken cancellation = default)
    {
        PendingPairing slot;
        Uri address;
        lock (admission)
        {
            var current = store.Read();
            if (stopping || !current.Enabled) throw new HostError("REMOTE_ACCESS_DISABLED", 403);
            address = RemoteAccessStore.RelayEndpoint(relayUrl);
            foreach (var previous in pending.Values.ToArray()) CancelPairing(previous.PairingId);
            var code = RelayProtocol.GeneratePairingCode(RelayProtocol.DefaultPairingCodeBytes);
            var routing = RelayProtocol.DeriveRoutingTokenHex(code);
            var id = "pair-" + Guid.NewGuid().ToString("N");
            var ttl = TimeSpan.FromMinutes(10);
            var expires = time.GetUtcNow().Add(ttl);
            slot = new PendingPairing(id, routing, code, current.EmergencyGeneration, expires,
                new CancellationTokenSource(ttl, time));
            pending[id] = slot;
            slot.Loop = Task.Run(() => ServeOutboundPairingAsync(slot, address));
        }

        // Never expose a code for a failed connection, a superseded request or a revoked generation.
        var delivered = false;
        try
        {
            if (!await slot.Connected.Task.WaitAsync(TimeSpan.FromSeconds(8), time, cancellation))
                throw new HostError("UNAVAILABLE", 503);
            lock (admission)
            {
                cancellation.ThrowIfCancellationRequested();
                if (stopping || !pending.TryGetValue(slot.PairingId, out var live) || live != slot ||
                    slot.Cts.IsCancellationRequested || time.GetUtcNow() >= slot.ExpiresUtc)
                    throw new HostError("UNAVAILABLE", 503);
                var ticket = new PairingTicket(slot.PairingId, slot.RoutingTokenHex,
                    RelayProtocol.BuildPairingFragment(slot.PairingCode), address.AbsoluteUri, slot.ExpiresUtc);
                delivered = true;
                return ticket;
            }
        }
        catch (TimeoutException) { throw new HostError("UNAVAILABLE", 503); }
        finally { if (!delivered) CancelPairing(slot.PairingId); }
    }

    public Task<RemoteAccessState> RevokeDeviceAsync(string deviceId) => DisconnectMatchingAsync(deviceId, emergency: false);

    public Task<RemoteAccessState> EmergencyDisconnectAsync() => DisconnectMatchingAsync(null, emergency: true);

    private async Task<RemoteAccessState> DisconnectMatchingAsync(string? deviceId, bool emergency)
    {
        RemoteAccessState nextState;
        Task[] exits;
        HostError? error = null;
        lock (admission)
        {
            try { nextState = emergency ? store.EmergencyDisconnect() : store.RevokeDevice(deviceId!); }
            catch (HostError failure) when (failure.Code == "STORAGE_PAUSED")
            {
                // A failed disk write disables all volatile authority. Tell the owner it was not durable.
                nextState = store.Read();
                error = failure;
                emergency = true;
            }
            if (emergency)
                foreach (var slot in pending.Values.ToArray()) CancelPairing(slot.PairingId);

            // All logical revocations precede any wait for a slow socket or an unresponsive relay.
            exits = active.Values.Where(t => emergency || t.Identity.DeviceId == deviceId).ToArray()
                .Select(RevokeAsync).ToArray();
        }
        await Task.WhenAll(exits);
        if (error != null) throw error;
        return nextState;
    }

    private async Task RevokeAsync(LiveTunnel tunnel)
    {
        active.TryRemove(tunnel.SessionId, out _);
        try
        {
            if (tunnel.Session.IsClosed) return;
            var notice = tunnel.Session.CreateControlNotice(RelayProtocol.NoticeRevoked);
            tunnel.Session.Close(RelayCloseReason.Revoked);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await tunnel.SendLock.WaitAsync(timeout.Token);
            try
            {
                await tunnel.Transport.SendFrameAsync(notice, timeout.Token);
                await tunnel.Transport.CloseOutputAsync("revoked", timeout.Token);
            }
            finally { tunnel.SendLock.Release(); }
            await tunnel.Exited.Task.WaitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
            or System.Net.WebSockets.WebSocketException or RelayE2EException or InvalidOperationException) { }
        finally
        {
            tunnel.Session.Close(RelayCloseReason.Revoked);
            if (!tunnel.Exited.Task.IsCompleted)
                try { await tunnel.Cts.CancelAsync(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task ServeOutboundPairingAsync(PendingPairing slot, Uri relayUri)
    {
        LiveTunnel? live = null;
        try
        {
            await using var transport = new WebSocketRelayTransport(slot.RoutingTokenHex);
            await transport.ConnectAsync(relayUri, "responder", slot.Cts.Token);
            slot.Connected.TrySetResult(true);

            using var hs = new RelayResponderHandshake(slot.PairingCode);
            var hiInit = await transport.ReceiveFrameAsync(slot.Cts.Token);
            if (hiInit == null) return;
            var hiResp = hs.AcceptInitiatorHello(hiInit);
            await transport.SendFrameAsync(hiResp, slot.Cts.Token);

            var okInit = await transport.ReceiveFrameAsync(slot.Cts.Token);
            if (okInit == null) return;
            using var session = hs.AcceptInitiatorOk(okInit);

            // R-6. First frame MUST be uncompressed FLAG_CONTROL_AUTH carrying device metadata.
            var authWire = await transport.ReceiveFrameAsync(slot.Cts.Token);
            if (authWire == null) return;
            var authDec = session.Decrypt(authWire);
            if (!authDec.ControlAuth || authDec.Compressed) return;
            var authMsg = RelayTunnelCodec.Deserialize(authDec.Payload);
            if (authMsg.Type != "auth") return;

            // Hash only the authenticated initiator public key. An arbitrary token is not a key.
            var fingerprint = RemoteAccessPolicy.HashPayloadSha256(hiInit.AsSpan(2, RelayProtocol.PublicKeyBytes));
            var deviceName = string.IsNullOrWhiteSpace(authMsg.DeviceName) ? "远端设备" : authMsg.DeviceName.Trim();
            RemoteDeviceRecord record;
            try
            {
                lock (admission)
                {
                    if (stopping || !pending.TryRemove(slot.PairingId, out var current) ||
                        current != slot || slot.Cts.IsCancellationRequested || time.GetUtcNow() >= slot.ExpiresUtc)
                        return;
                    slot.Cts.CancelAfter(Timeout.InfiniteTimeSpan);
                    record = store.RegisterPairedDevice(deviceName, fingerprint, slot.Generation, authMsg.DeviceId);
                    var sessionId = "tun-" + Guid.NewGuid().ToString("N");
                    live = new LiveTunnel(sessionId, new(record.DeviceId, record.Generation), record.DeviceName,
                        time.GetUtcNow(), transport, session, slot.Cts);
                    active[sessionId] = live;
                }
            }
            catch (HostError denied)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await transport.SendFrameAsync(RelayTunnelCodec.EncryptAuth(session, new TunnelMessage
                {
                    Type = "auth_error", Code = denied.Code
                }), timeout.Token);
                return;
            }
            var identity = live.Identity;
            await SendEncryptedAsync(live, RelayTunnelCodec.EncryptAuth(session, new TunnelMessage
            {
                Type = "auth_ok",
                DeviceId = record.DeviceId,
                SessionGen = record.Generation,
                Scope = "remote-restricted"
            }), slot.Cts.Token);

            while (!slot.Cts.IsCancellationRequested && !session.IsClosed)
            {
                var wire = await transport.ReceiveFrameAsync(slot.Cts.Token);
                if (wire == null) break;
                var dec = session.Decrypt(wire);
                var req = RelayTunnelCodec.Deserialize(dec.Payload);
                if (req.Type != "http_req") return;
                var hasConfirmation = req.Headers?.Keys.Any(k =>
                    k.Equals("X-Longe-Confirmation", StringComparison.OrdinalIgnoreCase)) == true;
                if (hasConfirmation && (!dec.ControlAuth || dec.Compressed)) return;

                var response = await DispatchInternalAsync(identity, req);
                store.TouchDevice(identity.DeviceId, identity.SessionGen);
                var resWire = RelayTunnelCodec.EncryptBusiness(session, response);
                await SendEncryptedAsync(live, resWire, slot.Cts.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException or HttpRequestException or RelayE2EException or JsonException or HostError or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            lock (admission)
            {
                slot.Connected.TrySetResult(false);
                pending.TryRemove(slot.PairingId, out _);
                if (live != null)
                {
                    active.TryRemove(live.SessionId, out _);
                    store.EndSession(live.Identity);
                    live.Session.Close(RelayCloseReason.LocalClose);
                    live.Exited.TrySetResult();
                }
                slot.Cts.Dispose();
            }
        }
    }

    private async Task SendEncryptedAsync(LiveTunnel tunnel, byte[] wire, CancellationToken token)
    {
        await tunnel.SendLock.WaitAsync(token);
        try
        {
            Task send;
            lock (admission)
            {
                if (stopping || tunnel.Session.IsClosed || !active.ContainsKey(tunnel.SessionId) ||
                    store.AuthorizeRemote(tunnel.Identity, RemoteCapability.ReadState, RemoteAccessMode.Ask)
                        != RemoteDecision.Allow) return;
                send = tunnel.Transport.SendFrameAsync(wire, token);
            }
            await send;
        }
        finally { tunnel.SendLock.Release(); }
    }

    /// <summary>
    /// R-74/R-75. Isolated internal dispatch for RemoteTunnel(deviceId, sessionGen).
    /// NEVER forwards through loopback HTTP with ui/lg credentials.
    /// </summary>
    internal Task<TunnelMessage> DispatchInternalAsync(RemoteTunnelIdentity identity, TunnelMessage request)
    {
        lock (admission)
        {
            try { return Task.FromResult(Dispatch(identity, request)); }
            catch (HostError error)
            {
                return Task.FromResult(JsonResponse(request.Id, error.HttpStatus, new RemoteTransportError(error.Code)));
            }
        }
    }

    private TunnelMessage Dispatch(RemoteTunnelIdentity identity, TunnelMessage request)
    {
        // No local bearer ticket or arbitrary URL is accepted, parsed or forwarded.
        var method = request.Method ?? "";
        var path = request.Path ?? "";
        var action = method + " " + path;
        var write = action is "POST /api/remote/write" or "POST /api/call";
        var read = action is "GET /api/remote/status" or "GET /api/state" or "GET /api/catalogue";
        var cap = read ? RemoteCapability.ReadState :
            write ? RemoteCapability.ApproveConfirmedCard : RemoteCapability.RemoteSettingsAdmin;
        string? id = null;
        string? target = null;
        var mode = RemoteAccessMode.Ask;
        string hash = "";
        var valid = request.Type == "http_req" && request.Token == null && request.DeviceId == null &&
            request.SessionGen == null && request.Scope == null;
        var headers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in request.Headers ?? [])
        {
            if (!headers.Add(key)) valid = false;
            if (string.Equals(key, "X-Longe-Mode", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(value, "ask", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(value, "readOnly", StringComparison.OrdinalIgnoreCase))
                    mode = RemoteAccessMode.FullAccess;
                if (write && !string.Equals(value, "ask", StringComparison.OrdinalIgnoreCase)) valid = false;
            }
            else if (write && string.Equals(key, "X-Longe-Confirmation", StringComparison.OrdinalIgnoreCase))
            {
                id = value;
                if (string.IsNullOrWhiteSpace(id) || id.Length > 80) valid = false;
            }
            else if (!string.Equals(key, "Content-Type", StringComparison.OrdinalIgnoreCase) ||
                     value != "application/json") valid = false;
        }

        if (write)
        {
            try
            {
                // Hash the exact request body. Confirmation is a transport header and can be
                // added without changing a single byte of the reviewed payload.
                if (request.BodyBase64 is not { Length: > 0 and <= 65536 }) valid = false;
                else
                {
                    var bytes = Convert.FromBase64String(request.BodyBase64);
                    using var doc = JsonDocument.Parse(bytes);
                    var model = doc.RootElement;
                    var fields = new HashSet<string>(StringComparer.Ordinal);
                    if (model.ValueKind != JsonValueKind.Object) valid = false;
                    else
                    {
                        foreach (var field in model.EnumerateObject())
                        {
                            if (!fields.Add(field.Name) || field.Value.ValueKind != JsonValueKind.String ||
                                field.Name is not ("targetVersion" or "text")) { valid = false; break; }
                            if (field.Name == "targetVersion") target = field.Value.GetString();
                            if (field.Name == "text" && string.IsNullOrWhiteSpace(field.Value.GetString())) valid = false;
                        }
                        valid &= fields.Count == 2 && target != null;
                        hash = RemoteAccessPolicy.HashPayloadSha256(bytes);
                    }
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
            {
                valid = false;
            }
        }
        else if (!string.IsNullOrEmpty(request.BodyBase64)) valid = false;
        if (!valid) cap = RemoteCapability.RemoteSettingsAdmin;
        var decision = store.AuthorizeRemote(identity, cap, mode, write, id, target, hash, action);
        if (decision == RemoteDecision.DenyNeedsConfirmation && id == null)
        {
            var card = store.CreatePendingCard(identity.DeviceId, identity.SessionGen, action, target!, hash);
            return JsonResponse(request.Id, 403, new RemoteChallenge("REMOTE_CONFIRMATION_REQUIRED",
                RemoteAccessPolicy.RestrictedBanner, card));
        }
        if (decision is not (RemoteDecision.Allow or RemoteDecision.AllowConfirmed))
        {
            var (status, code) = RemoteAccessPolicy.ToHttpError(decision);
            return JsonResponse(request.Id, status, new RemoteDenied(code, RemoteAccessPolicy.RestrictedBanner));
        }
        return ExecuteAllowed(request.Id, identity, method, path, decision, id, target, hash);
    }

    private TunnelMessage ExecuteAllowed(
        string? reqId,
        RemoteTunnelIdentity identity,
        string method,
        string path,
        RemoteDecision decision,
        string? cardId,
        string? targetVersion,
        string payloadHash)
    {
        const string mode = "ask";
        var banner = RemoteAccessPolicy.RestrictedBanner;
        if (method == "GET" && path == "/api/remote/status")
            return JsonResponse(reqId, 200, new RemoteCapabilities(banner, "remoteTunnel", identity.DeviceId,
                identity.SessionGen, mode, AllowedCapabilityNames, ForbiddenCapabilityNames));
        if (method == "GET" && path == "/api/state")
            return JsonResponse(reqId, 200, new RemoteSummary(banner, mode, center.State().Applications.Length));
        if (method == "GET" && path == "/api/catalogue")
            return JsonResponse(reqId, 200, new RemoteSummary(banner, mode, center.Catalogue().Length));
        // Authorization is only a receipt. It never executes a local command or file write.
        if (decision == RemoteDecision.AllowConfirmed)
            return JsonResponse(reqId, 200, new RemoteGrant(true, false, banner, mode, cardId, targetVersion, payloadHash));
        return JsonResponse(reqId, 403, new RemoteDenied("REMOTE_CAPABILITY_FORBIDDEN", banner));
    }

    private static TunnelMessage JsonResponse(string? id, int status, object payload) => new()
    {
        Type = "http_res",
        Id = id,
        Status = status,
        Headers = new() { ["content-type"] = "application/json; charset=utf-8" },
        BodyBase64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload, HostJsonContext.ResolveStrict(payload.GetType())))
    };

    public async ValueTask DisposeAsync()
    {
        Task[] exits;
        lock (admission)
        {
            stopping = true;
            exits = pending.Values.Select(slot => slot.Loop ?? Task.CompletedTask)
                .Concat(active.Values.Select(t => t.Exited.Task)).ToArray();
            foreach (var slot in pending.Values.ToArray()) CancelPairing(slot.PairingId);
            foreach (var tunnel in active.Values.ToArray())
            {
                tunnel.Session.Close(RelayCloseReason.LocalClose);
                tunnel.Cts.Cancel();
            }
        }
        try { await Task.WhenAll(exits).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { }
    }
}
