using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Longe.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Longe.Relay.Tests;

/// <summary>
/// Test-only zero-knowledge simulated relay bound strictly to 127.0.0.1 (D-21).
/// Pairs initiator and responder solely by 128-bit routingToken, forwards opaque text envelopes,
/// and records every raw forwarded payload for zero-plaintext inspection.
/// </summary>
public sealed class LoopbackRelayServer : IAsyncDisposable
{
    private sealed class Room
    {
        public readonly object Gate = new();
        public WebSocket? Initiator;
        public WebSocket? Responder;
        public readonly SemaphoreSlim InitiatorSend = new(1, 1);
        public readonly SemaphoreSlim ResponderSend = new(1, 1);
        public readonly Queue<byte[]> PendingForInitiator = new();
        public readonly Queue<byte[]> PendingForResponder = new();
    }

    private readonly WebApplication app;
    private readonly ConcurrentQueue<string> capturedEnvelopes;

    private LoopbackRelayServer(WebApplication app, Uri wsUri, ConcurrentQueue<string> capturedEnvelopes)
    {
        this.app = app;
        WebSocketUri = wsUri;
        this.capturedEnvelopes = capturedEnvelopes;
    }

    public Uri WebSocketUri { get; }

    public IReadOnlyCollection<string> CapturedEnvelopes => capturedEnvelopes.ToArray();

    /// <summary>D-21. Refuse any non-loopback host/address outright.</summary>
    public static void EnsureLoopbackAddress(IPAddress address)
    {
        if (!IPAddress.IsLoopback(address))
            throw new InvalidOperationException("D-21: Simulated relay must bind strictly to 127.0.0.1 loopback.");
    }

    public static async Task<LoopbackRelayServer> StartAsync(IPAddress? bindAddress = null, int port = 0)
    {
        var ip = bindAddress ?? IPAddress.Loopback;
        EnsureLoopbackAddress(ip);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            EnvironmentName = "LocalRelayTest"
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(ip, port);
        });
        var app = builder.Build();
        app.UseWebSockets();

        var rooms = new ConcurrentDictionary<string, Room>(StringComparer.Ordinal);
        var captured = new ConcurrentQueue<string>();

        // A redirect would silently connect to a destination the local user did not choose.
        app.MapGet("/wrong-relay", (HttpContext ctx) => Results.Redirect("/relay" + ctx.Request.QueryString));

        app.MapGet("/relay", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            var routingToken = ctx.Request.Query["routingToken"].ToString();
            var role = ctx.Request.Query["role"].ToString();
            if (routingToken is not { Length: 32 } || !routingToken.All(char.IsAsciiHexDigitLower) ||
                role is not ("initiator" or "responder"))
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var room = rooms.GetOrAdd(routingToken, _ => new Room());
            List<byte[]> backlog = [];
            lock (room.Gate)
            {
                if (role == "initiator")
                {
                    room.Initiator = ws;
                    while (room.PendingForInitiator.Count > 0) backlog.Add(room.PendingForInitiator.Dequeue());
                }
                else
                {
                    room.Responder = ws;
                    while (room.PendingForResponder.Count > 0) backlog.Add(room.PendingForResponder.Dequeue());
                }
            }
            foreach (var queued in backlog)
            {
                var ownLock = role == "initiator" ? room.InitiatorSend : room.ResponderSend;
                await ownLock.WaitAsync(ctx.RequestAborted);
                try { await ws.SendAsync(queued, WebSocketMessageType.Text, endOfMessage: true, ctx.RequestAborted); }
                finally { ownLock.Release(); }
            }

            var buffer = new byte[16 * 1024];
            try
            {
                while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, ctx.RequestAborted);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            var ownLock = role == "initiator" ? room.InitiatorSend : room.ResponderSend;
                            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
                            closeCts.CancelAfter(TimeSpan.FromSeconds(2));
                            await ownLock.WaitAsync(closeCts.Token);
                            try
                            {
                                if (ws.State == WebSocketState.CloseReceived)
                                    await ws.CloseOutputAsync(
                                        result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                                        result.CloseStatusDescription ?? "closed",
                                        closeCts.Token);
                            }
                            finally { ownLock.Release(); }
                            return;
                        }
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    var rawBytes = ms.ToArray();
                    captured.Enqueue(Encoding.UTF8.GetString(rawBytes));

                    WebSocket? peer;
                    SemaphoreSlim? peerLock = null;
                    lock (room.Gate)
                    {
                        peer = role == "initiator" ? room.Responder : room.Initiator;
                        if (peer == null || peer.State != WebSocketState.Open)
                        {
                            var q = role == "initiator" ? room.PendingForResponder : room.PendingForInitiator;
                            q.Enqueue(rawBytes);
                            peer = null;
                        }
                        else
                        {
                            peerLock = role == "initiator" ? room.ResponderSend : room.InitiatorSend;
                        }
                    }
                    if (peer != null && peerLock != null)
                    {
                        // Never bind peer forwarding to sender's RequestAborted: a sender that transmits
                        // a revocation notice and immediately closes must not abort delivery to its peer.
                        using var forwardCts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
                        forwardCts.CancelAfter(TimeSpan.FromSeconds(5));
                        await peerLock.WaitAsync(forwardCts.Token);
                        try
                        {
                            if (peer.State == WebSocketState.Open)
                                await peer.SendAsync(rawBytes, WebSocketMessageType.Text, endOfMessage: true, forwardCts.Token);
                        }
                        finally { peerLock.Release(); }
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
            }
            finally
            {
                lock (room.Gate)
                {
                    if (role == "initiator" && ReferenceEquals(room.Initiator, ws)) room.Initiator = null;
                    if (role == "responder" && ReferenceEquals(room.Responder, ws)) room.Responder = null;
                }
            }
        });

        await app.StartAsync();
        var bound = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        var uri = new Uri(bound);
        if (uri.Host != "127.0.0.1")
        {
            await app.StopAsync();
            await app.DisposeAsync();
            throw new InvalidOperationException("D-21: Relay unexpectedly bound outside 127.0.0.1.");
        }
        return new LoopbackRelayServer(app, new Uri($"ws://127.0.0.1:{uri.Port}/relay"), captured);
    }

    public void ClearCaptured()
    {
        while (capturedEnvelopes.TryDequeue(out _)) { }
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
