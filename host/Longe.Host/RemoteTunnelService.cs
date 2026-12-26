using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Relay;

namespace Longe.Host;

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
/// R-51..R-54 (D-104, #247). Outbound-only relayE2E/v1 tunnel host service.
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
        string? relayUrl,
        DateTimeOffset expiresUtc,
        CancellationTokenSource cts)
    {
        public string PairingId { get; } = pairingId;
        public string RoutingTokenHex { get; } = routingTokenHex;
        public string PairingCode { get; } = pairingCode;
        public string? RelayUrl { get; } = relayUrl;
        public DateTimeOffset ExpiresUtc { get; } = expiresUtc;
        public CancellationTokenSource Cts { get; } = cts;
        public Task? Loop { get; set; }
    }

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
        "readState", "readSessions", "sendMessage", "approveConfirmedCard"
    ];

    public IReadOnlyList<ActiveTunnelView> ActiveSessions() =>
        active.Values.Where(t => !t.Session.IsClosed)
            .Select(t => new ActiveTunnelView(t.SessionId, t.Identity.DeviceId, t.DeviceName, t.Identity.SessionGen, t.ConnectedUtc))
            .OrderBy(t => t.ConnectedUtc)
            .ToArray();

    /// <summary>R-54. Generate >= 128-bit CSPRNG pairing ticket (256-bit default) and start outbound relay listener when relayUrl is supplied.</summary>
    public PairingTicket CreatePairing(string? relayUrl)
    {
        if (!store.Read().Enabled)
            throw new HostError("REMOTE_ACCESS_DISABLED", 403);

        Uri? relayUri = null;
        if (!string.IsNullOrWhiteSpace(relayUrl))
        {
            if (!Uri.TryCreate(relayUrl.Trim(), UriKind.Absolute, out relayUri) ||
                relayUri.Scheme is not ("ws" or "wss"))
                throw new HostError("BAD_INPUT", 400);
            store.SetEnabled(true, relayUri.ToString());
        }

        var pairingCode = RelayProtocol.GeneratePairingCode(RelayProtocol.DefaultPairingCodeBytes);
        var routingTokenHex = RelayProtocol.DeriveRoutingTokenHex(pairingCode);
        var fragment = RelayProtocol.BuildPairingFragment(pairingCode);
        var pairingId = "pair-" + routingTokenHex[..12];
        var expires = time.GetUtcNow().AddMinutes(10);
        var cts = new CancellationTokenSource();
        var slot = new PendingPairing(pairingId, routingTokenHex, pairingCode, relayUri?.ToString(), expires, cts);
        pending[pairingId] = slot;

        if (relayUri != null)
            slot.Loop = Task.Run(() => ServeOutboundPairingAsync(slot, relayUri));

        return new PairingTicket(pairingId, routingTokenHex, fragment, relayUri?.ToString(), expires);
    }

    public Task<RemoteAccessState> RevokeDeviceAsync(string deviceId) => DisconnectMatchingAsync(deviceId, emergency: false);

    public Task<RemoteAccessState> EmergencyDisconnectAsync() => DisconnectMatchingAsync(null, emergency: true);

    private async Task<RemoteAccessState> DisconnectMatchingAsync(string? deviceId, bool emergency)
    {
        // Step 1: Atomically mark revoked + increment generation FIRST so any in-flight request fails immediately.
        var nextState = emergency ? store.EmergencyDisconnect() : store.RevokeDevice(deviceId!);

        if (emergency)
        {
            foreach (var slot in pending.Values.ToArray())
            {
                if (pending.TryRemove(slot.PairingId, out var removed))
                    await removed.Cts.CancelAsync();
            }
        }

        // Step 2: Emit n_r-bound one-shot MSG_CONTROL_NOTICE (NoticeRevoked) and tear down live tunnels immediately.
        var targets = active.Values
            .Where(t => emergency || string.Equals(t.Identity.DeviceId, deviceId, StringComparison.Ordinal))
            .ToArray();
        foreach (var tunnel in targets)
        {
            active.TryRemove(tunnel.SessionId, out _);
            var sentClose = false;
            try
            {
                if (!tunnel.Session.IsClosed)
                {
                    var notice = tunnel.Session.CreateControlNotice(RelayProtocol.NoticeRevoked);
                    // Close logical session before awaiting network I/O so no concurrent response can follow.
                    tunnel.Session.Close(RelayCloseReason.Revoked);
                    await tunnel.SendLock.WaitAsync();
                    try
                    {
                        using var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await tunnel.Transport.SendFrameAsync(notice, sendCts.Token);
                        // Send a graceful WebSocket Close frame behind the notice instead of aborting
                        // the pending ReceiveAsync via CTS cancellation (which can reset TCP before delivery).
                        await tunnel.Transport.CloseOutputAsync("revoked", sendCts.Token);
                        sentClose = true;
                    }
                    finally { tunnel.SendLock.Release(); }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException or RelayE2EException)
            {
            }
            finally
            {
                // Close logical session; ServeOutboundPairingAsync owns sole disposal
                // of Transport, Session, SendLock, and Cts after its loop exits.
                tunnel.Session.Close(RelayCloseReason.Revoked);
                if (!sentClose)
                {
                    try { await tunnel.Cts.CancelAsync(); }
                    catch (ObjectDisposedException) { }
                }
            }
            try
            {
                await tunnel.Exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                try { await tunnel.Cts.CancelAsync(); }
                catch (ObjectDisposedException) { }
                try { await tunnel.Exited.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (TimeoutException) { }
            }
        }

        return nextState;
    }

    private async Task ServeOutboundPairingAsync(PendingPairing slot, Uri relayUri)
    {
        LiveTunnel? live = null;
        try
        {
            await using var transport = new WebSocketRelayTransport(slot.RoutingTokenHex);
            await transport.ConnectAsync(relayUri, "responder", slot.Cts.Token);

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

            if (!store.Read().Enabled) return;
            var deviceName = string.IsNullOrWhiteSpace(authMsg.DeviceName) ? "远端设备" : authMsg.DeviceName.Trim();
            if (deviceName.Length > 80) deviceName = deviceName[..80];
            var fp = string.IsNullOrWhiteSpace(authMsg.Token)
                ? RemoteAccessPolicy.HashPayloadSha256(session.TranscriptFull)[..16]
                : RemoteAccessPolicy.HashPayloadSha256(authMsg.Token)[..16];

            // Reject re-use of an explicitly revoked deviceId on a pending pairing if caller supplies one.
            var requestedId = authMsg.DeviceId;
            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                var prior = store.Read().Devices.FirstOrDefault(d => string.Equals(d.DeviceId, requestedId, StringComparison.Ordinal));
                if (prior is { Revoked: true })
                {
                    await transport.SendFrameAsync(RelayTunnelCodec.EncryptAuth(session, new TunnelMessage
                    {
                        Type = "auth_error",
                        Code = "REMOTE_DEVICE_REVOKED"
                    }), slot.Cts.Token);
                    return;
                }
            }

            var record = store.RegisterPairedDevice(deviceName, fp, requestedId);
            var identity = new RemoteTunnelIdentity(record.DeviceId, record.Generation, Active: true);
            pending.TryRemove(slot.PairingId, out _);

            var sessionId = "tun-" + Guid.NewGuid().ToString("N")[..12];
            live = new LiveTunnel(sessionId, identity, record.DeviceName, time.GetUtcNow(), transport, session, slot.Cts);
            active[sessionId] = live;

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
                if (req.Type != "http_req") continue;

                var response = await DispatchInternalAsync(identity, req);
                store.TouchDevice(identity.DeviceId, identity.SessionGen);
                var resWire = RelayTunnelCodec.EncryptBusiness(session, response);
                await SendEncryptedAsync(live, resWire, slot.Cts.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.WebSockets.WebSocketException or RelayE2EException or JsonException or HostError)
        {
        }
        finally
        {
            pending.TryRemove(slot.PairingId, out _);
            if (live != null)
            {
                active.TryRemove(live.SessionId, out _);
                live.Session.Close(RelayCloseReason.LocalClose);
                // Ensure any concurrent revocation send has released SendLock before disposing it.
                await live.SendLock.WaitAsync();
                live.SendLock.Release();
                live.SendLock.Dispose();
                live.Exited.TrySetResult();
            }
            slot.Cts.Dispose();
        }
    }

    private static async Task SendEncryptedAsync(LiveTunnel tunnel, byte[] wire, CancellationToken token)
    {
        await tunnel.SendLock.WaitAsync(token);
        try
        {
            if (tunnel.Session.IsClosed) return;
            await tunnel.Transport.SendFrameAsync(wire, token);
        }
        finally { tunnel.SendLock.Release(); }
    }

    /// <summary>
    /// R-52/R-53. Isolated internal dispatch for RemoteTunnel(deviceId, sessionGen).
    /// NEVER forwards through loopback HTTP with ui/lg credentials.
    /// </summary>
    internal Task<TunnelMessage> DispatchInternalAsync(RemoteTunnelIdentity identity, TunnelMessage request)
    {
        var method = (request.Method ?? "GET").ToUpperInvariant();
        var rawPath = request.Path ?? "";
        var path = rawPath.Split('?', 2)[0].TrimEnd('/').ToLowerInvariant();
        var bodyBytes = string.IsNullOrEmpty(request.BodyBase64) ? [] : DecodeBody(request.BodyBase64);
        var payloadHash = RemoteAccessPolicy.HashPayloadSha256(bodyBytes);

        var (capability, hasSideEffect, requestedMode, cardId, targetVersion) =
            ClassifyRequest(method, path, request.Headers, bodyBytes);

        var decision = store.AuthorizeRemote(
            identity,
            capability,
            requestedMode,
            hasSideEffect,
            cardId,
            targetVersion,
            payloadHash);

        if (decision == RemoteDecision.DenyNeedsConfirmation)
        {
            var card = store.CreatePendingCard(identity.DeviceId, identity.SessionGen, $"{method} {path}", targetVersion ?? "1", payloadHash);
            return Task.FromResult(JsonResponse(request.Id, 403, new
            {
                code = "REMOTE_CONFIRMATION_REQUIRED",
                banner = RemoteAccessPolicy.RestrictedBanner,
                confirmationCard = card
            }));
        }

        if (decision is not (RemoteDecision.Allow or RemoteDecision.AllowConfirmed))
        {
            var (status, code) = RemoteAccessPolicy.ToHttpError(decision);
            return Task.FromResult(JsonResponse(request.Id, status, new
            {
                code,
                banner = RemoteAccessPolicy.RestrictedBanner,
                caller = new { kind = "remoteTunnel", deviceId = identity.DeviceId, sessionGen = identity.SessionGen }
            }));
        }

        return Task.FromResult(ExecuteAllowed(request.Id, identity, method, path, decision, cardId, targetVersion, payloadHash));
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
        if (method == "GET" && path == "/api/remote/status")
        {
            return JsonResponse(reqId, 200, new
            {
                banner = RemoteAccessPolicy.RestrictedBanner,
                caller = "remoteTunnel",
                deviceId = identity.DeviceId,
                sessionGen = identity.SessionGen,
                accessMode = "ask",
                allowedCapabilities = AllowedCapabilityNames,
                forbiddenCapabilities = ForbiddenCapabilityNames
            });
        }
        if (method == "GET" && path == "/api/state")
        {
            return JsonResponse(reqId, 200, new
            {
                banner = RemoteAccessPolicy.RestrictedBanner,
                accessMode = "ask",
                state = center.State()
            });
        }
        if (method == "GET" && path == "/api/catalogue")
        {
            return JsonResponse(reqId, 200, new
            {
                banner = RemoteAccessPolicy.RestrictedBanner,
                catalogue = center.Catalogue()
            });
        }
        if (decision == RemoteDecision.AllowConfirmed)
        {
            return JsonResponse(reqId, 200, new
            {
                ok = true,
                banner = RemoteAccessPolicy.RestrictedBanner,
                accessMode = "ask",
                cardId,
                targetVersion,
                payloadHash
            });
        }
        return JsonResponse(reqId, 403, new
        {
            code = "REMOTE_CAPABILITY_FORBIDDEN",
            banner = RemoteAccessPolicy.RestrictedBanner
        });
    }

    private static (RemoteCapability Cap, bool HasSideEffect, RemoteAccessMode RequestedMode, string? CardId, string? TargetVersion)
        ClassifyRequest(string method, string path, Dictionary<string, string>? headers, byte[] bodyBytes)
    {
        var requestedMode = RemoteAccessMode.Ask;
        string? cardId = null;
        string? targetVersion = null;
        string? action = null;
        string? operation = null;
        var mentionsKeyField = false;

        if (headers != null && headers.TryGetValue("X-Longe-Mode", out var hdrMode) &&
            string.Equals(hdrMode, "fullAccess", StringComparison.OrdinalIgnoreCase))
            requestedMode = RemoteAccessMode.FullAccess;

        if (bodyBytes.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String &&
                        string.Equals(m.GetString(), "fullAccess", StringComparison.OrdinalIgnoreCase))
                        requestedMode = RemoteAccessMode.FullAccess;
                    if (root.TryGetProperty("accessMode", out var am) && am.ValueKind == JsonValueKind.String &&
                        string.Equals(am.GetString(), "fullAccess", StringComparison.OrdinalIgnoreCase))
                        requestedMode = RemoteAccessMode.FullAccess;
                    if (root.TryGetProperty("cardId", out var cid) && cid.ValueKind == JsonValueKind.String)
                        cardId = cid.GetString();
                    if (root.TryGetProperty("targetVersion", out var tv) && tv.ValueKind == JsonValueKind.String)
                        targetVersion = tv.GetString();
                    if (root.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String)
                        action = act.GetString()?.ToLowerInvariant();
                    if (root.TryGetProperty("operation", out var op) && op.ValueKind == JsonValueKind.String)
                        operation = op.GetString()?.ToLowerInvariant();
                    mentionsKeyField = root.TryGetProperty("apiKey", out _) || root.TryGetProperty("key", out _) && path.Contains("model", StringComparison.Ordinal);
                }
            }
            catch (JsonException)
            {
            }
        }

        if (path == "/api/terminal" || path.StartsWith("/api/terminal/", StringComparison.Ordinal))
            return (RemoteCapability.TerminalHub, true, requestedMode, cardId, targetVersion);
        if (path == "/api/developer" || path.StartsWith("/api/developer/", StringComparison.Ordinal))
            return (RemoteCapability.DeveloperPack, true, requestedMode, cardId, targetVersion);
        if (path == "/api/actions")
            return (action is "uninstall" or "disable" ? RemoteCapability.AppUninstall : RemoteCapability.AppInstall,
                true, requestedMode, cardId, targetVersion);
        if (path == "/api/picker" || path.StartsWith("/api/picker/", StringComparison.Ordinal) ||
            path == "/api/preferences/instructions-folder")
            return (RemoteCapability.AddFolderGrant, true, requestedMode, cardId, targetVersion);
        if (path == "/api/usage" || path.StartsWith("/api/usage/", StringComparison.Ordinal) ||
            (path is "/api/service" or "/api/authority" &&
             (operation is "providers" or "models" or "apikey" or "secret" or "usage" || mentionsKeyField)))
            return (RemoteCapability.EditModelKey, true, requestedMode, cardId, targetVersion);
        if (path is "/api/service" or "/api/authority" && operation is "folder" or "picker")
            return (RemoteCapability.AddFolderGrant, true, requestedMode, cardId, targetVersion);
        if (method == "GET" && path is "/api/remote/status" or "/api/state" or "/api/catalogue")
            return (RemoteCapability.ReadState, false, requestedMode, cardId, targetVersion);
        if (method == "POST" && path is "/api/call" or "/api/remote/write")
            return (RemoteCapability.ApproveConfirmedCard, true, requestedMode, cardId, targetVersion);
        return (RemoteCapability.RemoteSettingsAdmin, true, requestedMode, cardId, targetVersion);
    }

    private static byte[] DecodeBody(string base64)
    {
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return []; }
    }

    private static TunnelMessage JsonResponse(string? id, int status, object payload) => new()
    {
        Type = "http_res",
        Id = id,
        Status = status,
        Headers = new() { ["content-type"] = "application/json; charset=utf-8" },
        BodyBase64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload, DevelopmentProfile.Json))
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var slot in pending.Values.ToArray())
        {
            if (pending.TryRemove(slot.PairingId, out var removed))
                await removed.Cts.CancelAsync();
        }
        foreach (var tunnel in active.Values.ToArray())
        {
            if (active.TryRemove(tunnel.SessionId, out var removed))
            {
                removed.Session.Close(RelayCloseReason.LocalClose);
                try { await removed.Cts.CancelAsync(); }
                catch (ObjectDisposedException) { }
                try { await removed.Exited.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { }
            }
        }
    }
}
