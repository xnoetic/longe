using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Longe.Worker.Sessions;

// D-88, R-2 §2, S-2, A-2.
// Per-session broadcast event bus supporting HarnessProtocol AttachCursor semantics
// (`Delta` vs `SnapshotResync`) and decoupled SSE client lifecycles (disconnect NEVER stops a running turn).
// Event sequence numbers live in memory only, so every bus instance carries a random per-process `Epoch`.
// SSE ids are `epoch:seq`; a cursor from another epoch (e.g. before a restart) is forced to SnapshotResync
// instead of silently receiving renumbered events (R-2 §2).
// Events may carry an audience (R-1, R-3, D-90 Q2): such events (e.g. `memorySaved`) are delivered only to
// subscribers of the same (TenantId, ClientAppId, AccountId), never to cross-client read-only viewers.

public sealed class WorkerEventBusOptions
{
    public int MaxBufferedEventsPerSession { get; set; } = 512;

    /// <summary>How often an open stream sends a comment line, so both ends notice a half-open connection.</summary>
    public TimeSpan StreamHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Buffered events of a session nobody watches are dropped this long after its last activity.</summary>
    public TimeSpan IdleStreamRetention { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>At most this many unwatched sessions keep buffered events; the longest idle ones go first.</summary>
    public int MaxIdleStreams { get; set; } = 1000;
}

public enum WorkerCursorMode
{
    Delta = 0,
    SnapshotResync = 1
}

/// <summary>Identity of an event stream subscriber / restricted event audience (R-1: TenantId, ClientAppId, AccountId).</summary>
public sealed record WorkerEventAudience(string TenantId, string ClientAppId, string AccountId);

public sealed record WorkerSessionEvent(
    long EventSeq,
    string SessionId,
    string EventType,
    DateTimeOffset TimestampUtc,
    string DataJson,
    WorkerEventAudience? Audience = null)
{
    public bool IsVisibleTo(WorkerEventAudience subscriber) => Audience is null || Audience == subscriber;
}

/// <summary>SSE cursor `epoch:seq` (R-2 §2). A bare number is accepted but carries no epoch.</summary>
public readonly record struct WorkerEventCursor(string? Epoch, long Seq)
{
    public static string Format(string epoch, long seq) => $"{epoch}:{seq}";

    /// <summary>Parses `epoch:seq` or a bare `seq`; returns false for malformed input.</summary>
    public static bool TryParse(string? raw, out WorkerEventCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            cursor = new WorkerEventCursor(null, 0);
            return true;
        }

        var text = raw.Trim();
        var colon = text.LastIndexOf(':');
        var epoch = colon < 0 ? null : text[..colon];
        var seqText = colon < 0 ? text : text[(colon + 1)..];
        if ((epoch is not null && epoch.Length == 0) ||
            !long.TryParse(seqText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq))
            return false;

        cursor = new WorkerEventCursor(epoch, seq);
        return true;
    }
}

public sealed record WorkerEventSubscription(
    WorkerCursorMode Mode,
    string Epoch,
    long CurrentHeadSeq,
    IReadOnlyList<WorkerSessionEvent> BackfillEvents,
    ChannelReader<WorkerSessionEvent> LiveEvents,
    IDisposable UnsubscribeHandle) : IDisposable
{
    public void Dispose() => UnsubscribeHandle.Dispose();
}

public sealed class WorkerEventBus(WorkerEventBusOptions? options = null, TimeProvider? timeProvider = null)
{
    private readonly int maxBuffered = Math.Max(1, options?.MaxBufferedEventsPerSession ?? 512);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan idleRetention = options?.IdleStreamRetention ?? TimeSpan.FromMinutes(15);
    private readonly int maxIdleStreams = Math.Max(0, options?.MaxIdleStreams ?? 1000);
    private readonly ConcurrentDictionary<string, SessionStreamState> streams = new(StringComparer.Ordinal);

    // Highest sequence of any dropped stream. A stream created later continues above it, so a cursor from the dropped
    // one can only match when nothing was missed, and resyncs otherwise.
    private long droppedThroughSeq;

    /// <summary>Random per-process epoch; changes on every restart because sequences are not persisted (R-2 §2).</summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N")[..12];

    public WorkerSessionEvent Publish(string sessionId, string eventType, string dataJson, WorkerEventAudience? audience = null)
    {
        while (true)
        {
            var state = Open(sessionId);
            if (state.Publish(sessionId, eventType, dataJson, clock.GetUtcNow(), audience) is { } published)
                return published;
            streams.TryRemove(new KeyValuePair<string, SessionStreamState>(sessionId, state));
        }
    }

    /// <summary>Sessions that currently hold buffered events or subscribers.</summary>
    public int StreamCount => streams.Count;

    /// <summary>Drops a session's buffered events and ends its subscriptions (R-9 §2).</summary>
    public void Remove(string sessionId)
    {
        if (streams.TryGetValue(sessionId, out var state))
            Drop(sessionId, state, onlyIfUnwatched: false);
    }

    /// <summary>
    /// Removes matching buffered events (e.g. `memorySaved` or `memoryProposed` after user undo/delete/ignore)
    /// across all active session buffers while preserving monotonic event sequence numbers (Probe W4).
    /// </summary>
    public int PurgeBufferedEvents(Func<WorkerSessionEvent, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var removed = 0;
        foreach (var state in streams.Values)
            removed += state.PurgeBuffered(predicate);
        return removed;
    }

    /// <summary>Drops the buffered events of idle, unwatched sessions, so message text does not stay in memory.</summary>
    public void DropIdleStreams()
    {
        var cutoff = clock.GetUtcNow() - idleRetention;
        var idle = streams
            .Select(s => (s.Key, State: s.Value, Activity: s.Value.LastActivityIfUnwatched))
            .Where(s => s.Activity.HasValue)
            .OrderByDescending(s => s.Activity)
            .ToArray();
        for (var i = 0; i < idle.Length; i++)
        {
            if (i >= maxIdleStreams || idle[i].Activity <= cutoff)
                Drop(idle[i].Key, idle[i].State, onlyIfUnwatched: true);
        }
    }

    private void Drop(string sessionId, SessionStreamState state, bool onlyIfUnwatched)
    {
        if (state.Close(onlyIfUnwatched, RaiseDroppedThrough))
            streams.TryRemove(new KeyValuePair<string, SessionStreamState>(sessionId, state));
    }

    private void RaiseDroppedThrough(long seq)
    {
        var current = Interlocked.Read(ref droppedThroughSeq);
        while (seq > current)
        {
            var seen = Interlocked.CompareExchange(ref droppedThroughSeq, seq, current);
            if (seen == current)
                return;
            current = seen;
        }
    }

    private SessionStreamState Open(string sessionId) =>
        streams.GetOrAdd(sessionId, _ => new SessionStreamState(maxBuffered, Interlocked.Read(ref droppedThroughSeq), clock.GetUtcNow()));

    /// <summary>
    /// Attaches a cursor at <paramref name="afterSeq"/> per HarnessProtocol R-2 §2:
    /// returns <see cref="WorkerCursorMode.Delta"/> with missed events when the cursor falls inside
    /// the retained window, or <see cref="WorkerCursorMode.SnapshotResync"/> when the cursor is ahead
    /// of head or older than the retained buffer, or when the cursor names another <see cref="Epoch"/>, whatever its
    /// sequence, or is a bare non-zero number (sequence numbers from another epoch are meaningless here). An empty or
    /// bare zero cursor is a first attach.
    /// </summary>
    public WorkerEventSubscription Subscribe(string sessionId, WorkerEventCursor cursor, WorkerEventAudience subscriber)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        var epochMismatch = cursor.Epoch is null ? cursor.Seq != 0 : !string.Equals(cursor.Epoch, Epoch, StringComparison.Ordinal);
        while (true)
        {
            var state = Open(sessionId);
            if (state.Subscribe(cursor.Seq, epochMismatch, Epoch, subscriber, clock) is { } subscription)
                return subscription;
            streams.TryRemove(new KeyValuePair<string, SessionStreamState>(sessionId, state));
        }
    }

    public long GetCurrentHeadSeq(string sessionId) =>
        streams.TryGetValue(sessionId, out var state) ? state.CurrentHeadSeq : Interlocked.Read(ref droppedThroughSeq);

    private sealed class SessionStreamState(int maxBuffered, long firstSeqAfter, DateTimeOffset createdAtUtc)
    {
        private readonly object sync = new();
        private readonly LinkedList<WorkerSessionEvent> buffer = new();
        private readonly Dictionary<Guid, (Channel<WorkerSessionEvent> Channel, WorkerEventAudience Identity)> subscribers = new();
        private long nextSeq = firstSeqAfter;
        private long evictedThroughSeq = firstSeqAfter;
        private DateTimeOffset lastActivityUtc = createdAtUtc;
        private bool closed;

        public DateTimeOffset? LastActivityIfUnwatched
        {
            get
            {
                lock (sync)
                    return subscribers.Count == 0 ? lastActivityUtc : null;
            }
        }

        /// <summary>False when the stream was already closed or is being watched. The sequence is reported before anyone can open a successor.</summary>
        public bool Close(bool onlyIfUnwatched, Action<long> reportHead)
        {
            Channel<WorkerSessionEvent>[] channels;
            lock (sync)
            {
                if (closed || (onlyIfUnwatched && subscribers.Count > 0))
                    return false;
                closed = true;
                reportHead(nextSeq);
                buffer.Clear();
                channels = [..subscribers.Values.Select(s => s.Channel)];
                subscribers.Clear();
            }
            foreach (var channel in channels)
                channel.Writer.TryComplete();
            return true;
        }

        public long CurrentHeadSeq
        {
            get
            {
                lock (sync)
                    return nextSeq;
            }
        }

        public int PurgeBuffered(Func<WorkerSessionEvent, bool> predicate)
        {
            var removed = 0;
            lock (sync)
            {
                var node = buffer.First;
                while (node is not null)
                {
                    var next = node.Next;
                    if (predicate(node.Value))
                    {
                        buffer.Remove(node);
                        removed++;
                    }
                    node = next;
                }
            }
            return removed;
        }

        public WorkerSessionEvent? Publish(string sessionId, string eventType, string dataJson, DateTimeOffset timestampUtc, WorkerEventAudience? audience)
        {
            WorkerSessionEvent evt;

            lock (sync)
            {
                if (closed)
                    return null;
                lastActivityUtc = timestampUtc;
                nextSeq++;
                evt = new WorkerSessionEvent(nextSeq, sessionId, eventType, timestampUtc, dataJson, audience);
                buffer.AddLast(evt);
                while (buffer.Count > maxBuffered)
                {
                    var dropped = buffer.First!.Value;
                    buffer.RemoveFirst();
                    evictedThroughSeq = dropped.EventSeq;
                }

                // Inside the lock: a reader drops an event that arrives behind a later number. Writing never blocks.
                foreach (var sub in subscribers.Values.Where(sub => evt.IsVisibleTo(sub.Identity)))
                    sub.Channel.Writer.TryWrite(evt);
            }

            return evt;
        }

        public WorkerEventSubscription? Subscribe(long afterSeq, bool forceResync, string epoch, WorkerEventAudience subscriber, TimeProvider clock)
        {
            var id = Guid.NewGuid();
            var channel = Channel.CreateUnbounded<WorkerSessionEvent>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

            WorkerCursorMode mode;
            long headSeq;
            List<WorkerSessionEvent> backfill;

            lock (sync)
            {
                if (closed)
                    return null;
                headSeq = nextSeq;
                var needsResync = forceResync ||
                                  afterSeq < 0 ||
                                  afterSeq > headSeq ||
                                  (evictedThroughSeq > 0 && afterSeq < evictedThroughSeq);

                if (needsResync)
                {
                    mode = WorkerCursorMode.SnapshotResync;
                    backfill = [];
                }
                else
                {
                    mode = WorkerCursorMode.Delta;
                    backfill = [];
                    foreach (var evt in buffer)
                    {
                        if (evt.EventSeq > afterSeq && evt.IsVisibleTo(subscriber))
                            backfill.Add(evt);
                    }
                }

                subscribers[id] = (channel, subscriber);
            }

            return new WorkerEventSubscription(
                Mode: mode,
                Epoch: epoch,
                CurrentHeadSeq: headSeq,
                BackfillEvents: backfill,
                LiveEvents: channel.Reader,
                UnsubscribeHandle: new Unsubscriber(this, id, channel, clock));
        }

        private void Unsubscribe(Guid id, Channel<WorkerSessionEvent> channel, DateTimeOffset now)
        {
            lock (sync)
            {
                subscribers.Remove(id);
                lastActivityUtc = now;
            }
            channel.Writer.TryComplete();
        }

        private sealed class Unsubscriber(SessionStreamState state, Guid id, Channel<WorkerSessionEvent> channel, TimeProvider clock) : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    state.Unsubscribe(id, channel, clock.GetUtcNow());
            }
        }
    }
}

/// <summary>Runs <see cref="WorkerEventBus.DropIdleStreams"/> once a minute.</summary>
public sealed class WorkerEventBusSweeper(WorkerEventBus bus) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                bus.DropIdleStreams();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
