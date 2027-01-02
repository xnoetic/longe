using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

internal sealed record RemoteStreamClientMessage(
    string Op,
    string? SessionToken = null,
    string? SessionId = null,
    long AfterCommittedSeq = 0,
    long LastStreamEpoch = 0,
    long LastDeltaSeq = 0);

internal sealed record RemoteEventsSubscription(
    string SessionId,
    long AfterCommittedSeq = 0,
    long LastStreamEpoch = 0,
    long LastDeltaSeq = 0);

internal sealed record RemoteEventsRequest(RemoteEventsSubscription[] Subscriptions);

internal sealed record RemoteStreamServerFrame(
    string Op,
    string? SessionId = null,
    string? TaskId = null,
    long? CommittedSeq = null,
    long? StreamEpoch = null,
    long? DeltaSeq = null,
    string? Delta = null,
    string? AccumulatedText = null,
    bool? Resync = null,
    string? Kind = null,
    string? Phase = null,
    string? Text = null,
    string? Code = null,
    string? PendingKind = null,
    string? PendingDecisionId = null,
    string? Reason = null,
    RemoteDaemonNotice? Notice = null);

/// <summary>
/// M18 (D-141, #426). Reference-counted multiplex stream hub serving BOTH:
/// 1) <c>GET /remote/v1/stream</c> (WebSocket with 5s hello, seamless reauth, 3-cursor catchup);
/// 2) <c>POST /remote/v1/events</c> (HTTPS chunked NDJSON fallback with identical frames, cursors &amp; limits).
/// Disconnecting any subscriber only decrements its reference count and NEVER cancels running AgentDesk turns.
/// Slow clients exceeding <see cref="RemoteStreamLimits.MaxPendingQueueFrames"/> are disconnected cleanly without
/// blocking the model stream or other subscribers.
/// </summary>
internal sealed class RemoteStreamHub : IDisposable
{
    private sealed class Subscriber : IRemoteActiveStream
    {
        private readonly RemoteStreamHub hub;
        private readonly CancellationTokenSource cts;
        private readonly Channel<string> outbound;
        private readonly Lock stateLock = new();
        private string token;
        private LiveRemoteSession session;
        private readonly HashSet<string> subscribedSessions = new(StringComparer.Ordinal);
        private int closed;

        public string StreamId { get; } = "str-" + Guid.NewGuid().ToString("N");
        public string DeviceId { get { lock (stateLock) return session.DeviceId; } }
        public long SessionGen { get { lock (stateLock) return session.SessionGen; } }
        public RemoteDeviceRole Role { get { lock (stateLock) return session.Role; } }
        public ChannelReader<string> Reader => outbound.Reader;
        public CancellationToken Token => cts.Token;

        public Subscriber(RemoteStreamHub hub, string sessionToken, LiveRemoteSession session, int queueCapacity, CancellationToken requestAborted)
        {
            this.hub = hub;
            token = sessionToken;
            this.session = session;
            cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            outbound = Channel.CreateBounded<string>(new BoundedChannelOptions(queueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        }

        public (string Token, LiveRemoteSession Session) CurrentAuth()
        {
            lock (stateLock) return (token, session);
        }

        public void UpdateAuth(string newToken, LiveRemoteSession newSession)
        {
            lock (stateLock)
            {
                token = newToken;
                session = newSession;
            }
        }

        public void AddSession(string sessionId)
        {
            lock (stateLock) subscribedSessions.Add(sessionId);
        }

        public void RemoveSession(string sessionId)
        {
            lock (stateLock) subscribedSessions.Remove(sessionId);
        }

        public string[] SnapshotSessions()
        {
            lock (stateLock) return [.. subscribedSessions];
        }

        public bool IsSubscribedTo(string sessionId)
        {
            lock (stateLock) return subscribedSessions.Contains(sessionId);
        }

        public bool EnqueueFrame(RemoteStreamServerFrame frame)
        {
            if (Volatile.Read(ref closed) != 0) return false;
            var json = JsonSerializer.Serialize(frame, HostJsonContext.Compact.RemoteStreamServerFrame);
            if (Encoding.UTF8.GetByteCount(json) > RemoteStreamLimits.MaxFrameBytes)
            {
                // Oversized single delta forces client snapshot resync instead of exceeding contract frame ceiling.
                var truncated = new RemoteStreamServerFrame(
                    Op: "error",
                    SessionId: frame.SessionId,
                    Code: "FRAME_LIMIT_EXCEEDED",
                    Reason: "单帧超出契约上限，请按游标重新拉取快照。");
                json = JsonSerializer.Serialize(truncated, HostJsonContext.Compact.RemoteStreamServerFrame);
            }
            if (!outbound.Writer.TryWrite(json))
            {
                // Slow client exceeded MaxPendingQueueFrames -> cut this subscriber cleanly without blocking others!
                DisconnectSlowClient();
                return false;
            }
            return true;
        }

        private void DisconnectSlowClient()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            outbound.Writer.TryComplete();
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            hub.DetachSubscriber(this);
        }

        public Task NotifyAndCloseAsync(string code, string reason)
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return Task.CompletedTask;
            var json = JsonSerializer.Serialize(
                new RemoteStreamServerFrame(Op: "error", Code: code, Reason: reason),
                HostJsonContext.Compact.RemoteStreamServerFrame);
            // Best-effort enqueue terminal notice before closing channel.
            outbound.Writer.TryWrite(json);
            outbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public Task TrySendNoticeAsync(RemoteDaemonNotice notice)
        {
            EnqueueFrame(new RemoteStreamServerFrame(Op: "notice", Notice: notice));
            return Task.CompletedTask;
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            outbound.Writer.TryComplete();
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            hub.DetachSubscriber(this);
            cts.Dispose();
        }
    }

    private readonly RemoteDaemonService daemon;
    private readonly RemoteWorkbenchDispatcher dispatcher;
    private readonly Func<(AgentDesk? Desk, IDisposable? Lease)> borrowDesk;
    private readonly int queueCapacity;
    private readonly Lock deskHookLock = new();
    private readonly ConcurrentDictionary<string, Subscriber> subscribers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> sessionRefs = new(StringComparer.Ordinal);
    private AgentDesk? hookedDesk;

    internal RemoteStreamHub(
        RemoteDaemonService daemon,
        RemoteWorkbenchDispatcher dispatcher,
        Func<(AgentDesk? Desk, IDisposable? Lease)> borrowDesk,
        int queueCapacity = RemoteStreamLimits.MaxPendingQueueFrames)
    {
        this.daemon = daemon;
        this.dispatcher = dispatcher;
        this.borrowDesk = borrowDesk;
        this.queueCapacity = Math.Max(4, queueCapacity);
    }

    internal int SubscriberCountForSession(string sessionId) =>
        sessionRefs.TryGetValue(sessionId, out var set) ? set.Count : 0;

    private void EnsureDeskHooked(AgentDesk desk)
    {
        lock (deskHookLock)
        {
            if (ReferenceEquals(hookedDesk, desk)) return;
            if (hookedDesk is not null)
            {
                hookedDesk.OnRemoteDelta -= HandleDelta;
                hookedDesk.OnRemoteCommitted -= HandleCommitted;
                hookedDesk.OnRemoteDecisionResolved -= BroadcastDecisionResolved;
            }
            hookedDesk = desk;
            desk.OnRemoteDelta += HandleDelta;
            desk.OnRemoteCommitted += HandleCommitted;
            desk.OnRemoteDecisionResolved += BroadcastDecisionResolved;
        }
    }

    private void HandleDelta(RemoteDeltaChunk chunk)
    {
        if (!sessionRefs.TryGetValue(chunk.SessionId, out var ids) || ids.IsEmpty) return;
        var frame = new RemoteStreamServerFrame(
            Op: "turn.delta",
            SessionId: chunk.SessionId,
            TaskId: chunk.TaskId,
            StreamEpoch: chunk.StreamEpoch,
            DeltaSeq: chunk.DeltaSeq,
            Delta: chunk.Delta,
            AccumulatedText: chunk.IsSnapshotResync ? chunk.AccumulatedText : null,
            Resync: chunk.IsSnapshotResync ? true : null);
        BroadcastToSession(chunk.SessionId, ids.Keys, frame);
    }

    private void HandleCommitted(RemoteCommittedEvent ev)
    {
        if (!sessionRefs.TryGetValue(ev.SessionId, out var ids) || ids.IsEmpty) return;
        var frame = new RemoteStreamServerFrame(
            Op: "journal.event",
            SessionId: ev.SessionId,
            TaskId: ev.TaskId,
            CommittedSeq: ev.CommittedSeq,
            Kind: ev.Kind,
            Phase: ev.Phase,
            Text: ev.Text,
            Code: ev.Code,
            PendingKind: ev.PendingKind,
            PendingDecisionId: ev.PendingDecisionId);
        BroadcastToSession(ev.SessionId, ids.Keys, frame);
    }

    public void BroadcastDecisionResolved(string sessionId, string decisionId, string status, string byDeviceName)
    {
        if (!sessionRefs.TryGetValue(sessionId, out var ids) || ids.IsEmpty) return;
        var frame = new RemoteStreamServerFrame(
            Op: "decisionResolved",
            SessionId: sessionId,
            PendingDecisionId: decisionId,
            Kind: status,
            Text: byDeviceName);
        BroadcastToSession(sessionId, ids.Keys, frame);
    }

    private void BroadcastToSession(string sessionId, IEnumerable<string> subIds, RemoteStreamServerFrame frame)
    {
        foreach (var id in subIds)
        {
            if (!subscribers.TryGetValue(id, out var sub) || !sub.IsSubscribedTo(sessionId)) continue;
            // Re-verify (deviceId, sessionGen) liveness BEFORE every outbound frame!
            var (tok, _) = sub.CurrentAuth();
            try
            {
                daemon.AuthenticateToken(tok, RemoteDaemonCapability.StreamEvents);
            }
            catch (HostError err)
            {
                _ = sub.NotifyAndCloseAsync(err.Code, "会话已失效。");
                continue;
            }
            sub.EnqueueFrame(frame);
        }
    }

    private void AttachSession(Subscriber sub, string sessionId)
    {
        sub.AddSession(sessionId);
        var set = sessionRefs.GetOrAdd(sessionId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        set[sub.StreamId] = 0;
    }

    private void DetachSession(Subscriber sub, string sessionId)
    {
        sub.RemoveSession(sessionId);
        if (sessionRefs.TryGetValue(sessionId, out var set))
            set.TryRemove(sub.StreamId, out _);
    }

    private void DetachSubscriber(Subscriber sub)
    {
        subscribers.TryRemove(sub.StreamId, out _);
        daemon.UnregisterStream(sub.StreamId);
        foreach (var sid in sub.SnapshotSessions())
        {
            if (sessionRefs.TryGetValue(sid, out var set))
                set.TryRemove(sub.StreamId, out _);
        }
    }

    private void SubscribeAndSendCatchup(
        Subscriber sub,
        string sessionId,
        long afterCommittedSeq,
        long lastStreamEpoch,
        long lastDeltaSeq)
    {
        var (desk, lease) = borrowDesk();
        using (lease)
        {
            if (desk is null) throw new HostError("UNAVAILABLE", 503);
            EnsureDeskHooked(desk);
            dispatcher.EnsureRevocationHook(desk);
            var (_, liveSession) = sub.CurrentAuth();
            try
            {
                // Run AttachSession + catchup enqueue atomically inside AgentDesk.sync so zero live deltas/events
                // can interleave before catchup or slip between snapshot and subscription.
                desk.ReadStreamCatchup(
                    sessionId, afterCommittedSeq, lastStreamEpoch, lastDeltaSeq,
                    dispatcher.BuildCallerContext(liveSession),
                    onLocked: catchup =>
                    {
                        sub.EnqueueFrame(new RemoteStreamServerFrame(
                            Op: "subscribed",
                            SessionId: sessionId,
                            CommittedSeq: catchup.CurrentCommittedSeq,
                            StreamEpoch: catchup.ActiveStreamEpoch,
                            DeltaSeq: catchup.ActiveDeltaSeq));

                        foreach (var ev in catchup.CommittedEvents)
                        {
                            sub.EnqueueFrame(new RemoteStreamServerFrame(
                                Op: "journal.event",
                                SessionId: ev.SessionId,
                                TaskId: ev.TaskId,
                                CommittedSeq: ev.CommittedSeq,
                                Kind: ev.Kind,
                                Phase: ev.Phase,
                                Text: ev.Text,
                                Code: ev.Code,
                                PendingKind: ev.PendingKind,
                                PendingDecisionId: ev.PendingDecisionId));
                        }

                        foreach (var d in catchup.Deltas)
                        {
                            sub.EnqueueFrame(new RemoteStreamServerFrame(
                                Op: "turn.delta",
                                SessionId: d.SessionId,
                                TaskId: d.TaskId,
                                StreamEpoch: d.StreamEpoch,
                                DeltaSeq: d.DeltaSeq,
                                Delta: d.Delta,
                                AccumulatedText: d.IsSnapshotResync ? d.AccumulatedText : null,
                                Resync: d.IsSnapshotResync ? true : null));
                        }

                        AttachSession(sub, sessionId);
                    });
            }
            catch (DeskError ex)
            {
                throw RemoteWorkbenchDispatcher.MapDeskError(ex);
            }
        }
    }

    // =========================================================================
    // 1. WebSocket Endpoint: GET /remote/v1/stream
    // =========================================================================

    public async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await LocalServer.Error("BAD_INPUT", 400).ExecuteAsync(context);
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync();
        Subscriber? sub = null;
        try
        {
            // 5-second hello timeout (Spec 6.1 & #426)
            using var helloCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            helloCts.CancelAfter(TimeSpan.FromSeconds(5));
            var helloText = await ReceiveTextFrameAsync(ws, helloCts.Token);
            if (helloText is null)
            {
                await SafeCloseWsAsync(ws, WebSocketCloseStatus.PolicyViolation, "HELLO_REQUIRED");
                return;
            }
            RemoteStreamClientMessage? hello;
            try { hello = JsonSerializer.Deserialize(helloText, HostJsonContext.Strict.RemoteStreamClientMessage); }
            catch (JsonException)
            {
                await SendWsJsonAsync(ws, new RemoteStreamServerFrame(Op: "error", Code: "BAD_INPUT"), context.RequestAborted);
                await SafeCloseWsAsync(ws, WebSocketCloseStatus.PolicyViolation, "BAD_INPUT");
                return;
            }
            if (hello is not { Op: "hello" } || string.IsNullOrWhiteSpace(hello.SessionToken))
            {
                await SendWsJsonAsync(ws, new RemoteStreamServerFrame(Op: "error", Code: "REMOTE_SESSION_STALE"), context.RequestAborted);
                await SafeCloseWsAsync(ws, WebSocketCloseStatus.PolicyViolation, "HELLO_REQUIRED");
                return;
            }

            LiveRemoteSession liveSession;
            try
            {
                liveSession = daemon.AuthenticateToken(hello.SessionToken, RemoteDaemonCapability.StreamEvents, context.Request);
            }
            catch (HostError err)
            {
                await SendWsJsonAsync(ws, new RemoteStreamServerFrame(Op: "error", Code: err.Code), context.RequestAborted);
                await SafeCloseWsAsync(ws, WebSocketCloseStatus.PolicyViolation, err.Code);
                return;
            }

            sub = new Subscriber(this, hello.SessionToken, liveSession, queueCapacity, context.RequestAborted);
            subscribers[sub.StreamId] = sub;
            daemon.RegisterStream(sub);

            sub.EnqueueFrame(new RemoteStreamServerFrame(
                Op: "hello_ok",
                Kind: RemoteDaemonPolicy.FormatRole(liveSession.Role),
                CommittedSeq: liveSession.SessionGen));

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(sub.Token);
            var writerTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var json in sub.Reader.ReadAllAsync(sub.Token))
                    {
                        var bytes = Encoding.UTF8.GetBytes(json);
                        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, sub.Token);
                    }
                    // Send a clean CloseOutput frame and briefly allow the client to drain the final error/close frames
                    // before cancelling readCts and disposing the underlying socket (avoids TCP RST truncating REMOTE_DEVICE_REVOKED).
                    await SafeCloseWsAsync(ws, WebSocketCloseStatus.NormalClosure, "closed");
                    await Task.Delay(50);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                    await SafeCloseWsAsync(ws, WebSocketCloseStatus.PolicyViolation, "disconnected");
                }
                finally
                {
                    try { readCts.Cancel(); } catch (ObjectDisposedException) { }
                }
            });

            while (!readCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var incoming = await ReceiveTextFrameAsync(ws, readCts.Token);
                if (incoming is null) break;
                RemoteStreamClientMessage? msg;
                try { msg = JsonSerializer.Deserialize(incoming, HostJsonContext.Strict.RemoteStreamClientMessage); }
                catch (JsonException)
                {
                    sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "error", Code: "BAD_INPUT"));
                    continue;
                }
                if (msg is null) continue;

                switch (msg.Op)
                {
                    case "reauth":
                        if (string.IsNullOrWhiteSpace(msg.SessionToken))
                        {
                            sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "error", Code: "BAD_INPUT"));
                            break;
                        }
                        try
                        {
                            var renewed = daemon.AuthenticateToken(msg.SessionToken, RemoteDaemonCapability.StreamEvents, context.Request);
                            sub.UpdateAuth(msg.SessionToken, renewed);
                            sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "reauth_ok", CommittedSeq: renewed.SessionGen));
                        }
                        catch (HostError err)
                        {
                            await sub.NotifyAndCloseAsync(err.Code, "续期失败。");
                        }
                        break;

                    case "subscribe":
                        if (string.IsNullOrWhiteSpace(msg.SessionId))
                        {
                            sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "error", Code: "BAD_INPUT"));
                            break;
                        }
                        try
                        {
                            var (tok, _) = sub.CurrentAuth();
                            daemon.AuthenticateToken(tok, RemoteDaemonCapability.StreamEvents, context.Request);
                            SubscribeAndSendCatchup(sub, msg.SessionId, msg.AfterCommittedSeq, msg.LastStreamEpoch, msg.LastDeltaSeq);
                        }
                        catch (HostError err)
                        {
                            sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "error", SessionId: msg.SessionId, Code: err.Code));
                            if (err.Code is "REMOTE_DEVICE_REVOKED" or "REMOTE_SESSION_STALE" or "REMOTE_ACCESS_DISABLED")
                                await sub.NotifyAndCloseAsync(err.Code, "鉴权已失效。");
                        }
                        break;

                    case "unsubscribe":
                        if (!string.IsNullOrWhiteSpace(msg.SessionId))
                        {
                            DetachSession(sub, msg.SessionId);
                            sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "unsubscribed", SessionId: msg.SessionId));
                        }
                        break;

                    case "ping":
                        sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "pong"));
                        break;

                    default:
                        sub.EnqueueFrame(new RemoteStreamServerFrame(Op: "error", Code: "BAD_INPUT"));
                        break;
                }
            }

            sub.Close();
            try { await writerTask; } catch { }
        }
        catch (OperationCanceledException)
        {
            await SafeCloseWsAsync(ws, WebSocketCloseStatus.PolicyViolation, "timeout");
        }
        finally
        {
            // Disconnecting only removes this subscriber; NEVER cancels any AgentDesk task!
            sub?.Close();
        }
    }

    // =========================================================================
    // 2. HTTPS Chunked NDJSON Fallback Endpoint: POST /remote/v1/events
    // =========================================================================

    public async Task HandleEventsAsync(HttpContext context, RemoteEventsRequest input)
    {
        var liveSession = daemon.AuthenticateRequest(context.Request, RemoteDaemonCapability.StreamEvents);
        var token = context.Request.Headers.Authorization.ToString()[7..].Trim();
        if (input?.Subscriptions is not { Length: >= 1 and <= 32 })
        {
            await LocalServer.Error("BAD_INPUT", 400).ExecuteAsync(context);
            return;
        }

        var sub = new Subscriber(this, token, liveSession, queueCapacity, context.RequestAborted);
        subscribers[sub.StreamId] = sub;
        daemon.RegisterStream(sub);
        try
        {
            // Validate and subscribe to all requested sessions before committing 200 streaming headers.
            foreach (var s in input.Subscriptions)
            {
                if (string.IsNullOrWhiteSpace(s.SessionId))
                    throw new HostError("BAD_INPUT", 400);
                SubscribeAndSendCatchup(sub, s.SessionId, s.AfterCommittedSeq, s.LastStreamEpoch, s.LastDeltaSeq);
            }

            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/x-ndjson; charset=utf-8";
            await context.Response.StartAsync(sub.Token);

            await foreach (var json in sub.Reader.ReadAllAsync(sub.Token))
            {
                var line = Encoding.UTF8.GetBytes(json + "\n");
                await context.Response.Body.WriteAsync(line, sub.Token);
                await context.Response.Body.FlushAsync(sub.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            // Disconnecting only removes this subscriber; NEVER cancels any AgentDesk task!
            sub.Close();
        }
    }

    private static async Task<string?> ReceiveTextFrameAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text) return null;
            ms.Write(buffer, 0, result.Count);
            if (ms.Length > RemoteStreamLimits.MaxFrameBytes)
                throw new HostError("BAD_INPUT", 400);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static Task SendWsJsonAsync(WebSocket ws, RemoteStreamServerFrame frame, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return Task.CompletedTask;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, HostJsonContext.Compact.RemoteStreamServerFrame);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static async Task SafeCloseWsAsync(WebSocket ws, WebSocketCloseStatus status, string desc)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await ws.CloseOutputAsync(status, desc, cts.Token);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        foreach (var sub in subscribers.Values.ToArray()) sub.Close();
        lock (deskHookLock)
        {
            if (hookedDesk is not null)
            {
                hookedDesk.OnRemoteDelta -= HandleDelta;
                hookedDesk.OnRemoteCommitted -= HandleCommitted;
                hookedDesk.OnRemoteDecisionResolved -= BroadcastDecisionResolved;
                hookedDesk = null;
            }
        }
    }
}
