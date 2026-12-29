using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Longe.Relay;

/// <summary>
/// Outbound WebSocket envelope client connecting to a relay URL using a 128-bit routing token.
/// Carries only opaque base64 frames — never plaintext business data.
/// </summary>
public sealed class WebSocketRelayTransport : IAsyncDisposable
{
    private readonly ClientWebSocket socket = new();
    // Bind the upgrade to the destination selected by the owner, even on a redirect.
    private readonly HttpMessageInvoker http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    });
    private readonly string routingTokenHex;
    private readonly int maxEnvelopeBytes;

    public WebSocketRelayTransport(string routingTokenHex, int maxEnvelopeBytes = RelayProtocol.DefaultMaxCiphertextBytes * 2)
    {
        if (routingTokenHex is not { Length: 32 } || !routingTokenHex.All(char.IsAsciiHexDigitLower))
            throw new RelayE2EException(RelayErrorCodes.InvalidPairingCode, "Routing token must be 32 lowercase hex chars.");
        this.routingTokenHex = routingTokenHex;
        this.maxEnvelopeBytes = maxEnvelopeBytes;
    }

    public string RoutingTokenHex => routingTokenHex;

    public async Task ConnectAsync(Uri relayUri, string role, CancellationToken token)
    {
        if (relayUri.Scheme is not ("ws" or "wss"))
            throw new ArgumentException("Relay URI must use ws or wss scheme.", nameof(relayUri));
        if (role is not ("initiator" or "responder"))
            throw new ArgumentException("Role must be initiator or responder.", nameof(role));

        var builder = new UriBuilder(relayUri);
        var q = $"routingToken={routingTokenHex}&role={role}";
        builder.Query = string.IsNullOrEmpty(builder.Query) ? q : builder.Query.TrimStart('?') + "&" + q;
        await socket.ConnectAsync(builder.Uri, http, token);
    }

    public async Task SendFrameAsync(byte[] wireBytes, CancellationToken token)
    {
        var envelope = new RelayEnvelope(routingTokenHex, Convert.ToBase64String(wireBytes));
        var payload = JsonSerializer.SerializeToUtf8Bytes(envelope, RelayTunnelCodec.Wire.RelayEnvelope);
        await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, token);
    }

    public async Task<byte[]?> ReceiveFrameAsync(CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, token);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text)
                throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Relay envelope must be text JSON.");
            ms.Write(buffer, 0, result.Count);
            if (ms.Length > maxEnvelopeBytes)
                throw new RelayE2EException(RelayErrorCodes.CiphertextLimitExceeded, "Relay envelope exceeded maximum size.");
            if (result.EndOfMessage) break;
        }
        var envelope = JsonSerializer.Deserialize(ms.GetBuffer().AsSpan(0, (int)ms.Length), RelayTunnelCodec.Wire.RelayEnvelope)
            ?? throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Malformed relay envelope.");
        if (!string.Equals(envelope.RoutingToken, routingTokenHex, StringComparison.Ordinal))
            throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Envelope routing token mismatch.");
        try { return Convert.FromBase64String(envelope.FrameBase64); }
        catch (FormatException ex)
        {
            throw new RelayE2EException(RelayErrorCodes.FrameInvalid, "Malformed base64 frame in relay envelope.", ex);
        }
    }

    public async Task CloseOutputAsync(string reason, CancellationToken token)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, token);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", deadline.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            socket.Dispose();
            http.Dispose();
        }
    }
}
