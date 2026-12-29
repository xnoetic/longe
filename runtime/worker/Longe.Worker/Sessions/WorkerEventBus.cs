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

internal sealed record MemoryEventReference(string Id, DateTimeOffset Version);

public sealed record WorkerSessionEvent(
    long EventSeq,
    string SessionId,
    string EventType,
    DateTimeOffset TimestampUtc,
    string DataJson,
    WorkerEventAudience? Audience = null)
{
    // Only the key and version live in the bus. The HTTP boundary resolves the current owned row.
    internal MemoryEventReference? MemoryReference { get; init; }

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

    // Bound the number of locks regardless of the number of accounts. These serialize only
    // deletion/consumption, registration and the start of delivery for the same audience.
    private readonly SemaphoreSlim[] memoryGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<IDisposable> EnterMemoryAsync(WorkerEventAudience audience, CancellationToken ct)
    {
        var gate = memoryGates[(uint)audience.GetHashCode() % (uint)memoryGates.Length];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new MemoryLease(gate);
    }

    private sealed class MemoryLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    // Highest sequence of any dropped stream. A stream created later continues above it, so a cursor from the dropped
    // one can only match when nothing was missed, and resyncs otherwise.
    private long droppedThroughSeq;

    /// <summary>Random per-process epoch; changes on every restart because sequences are not persisted (R-2 §2).</summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N")[..12];

    public WorkerSessionEvent Publish(string sessionId, string eventType, string dataJson, WorkerEventAudience? audience = null) =>
        PublishCore(sessionId, eventType, dataJson, audience, null);

    internal WorkerSessionEvent PublishMemory(string sessionId, string eventType, WorkerEventAudience audience, MemoryEventReference reference) =>
        PublishCore(sessionId, eventType, "{}", audience, reference);

    private WorkerSessionEvent PublishCore(
        string sessionId, string eventType, string dataJson, WorkerEventAudience? audience, MemoryEventReference? reference)
    {
        while (true)
        {
            var state = Open(sessionId);
            if (state.Publish(sessionId, eventType, dataJson, clock.GetUtcNow(), audience, reference) is { } published)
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

    // Keep cursor numbering intact. Only the unsafe attempt's transient fragments expire.
    internal void ForgetTurnDeltas(string sessionId, string taskId)
    {
        if (!streams.TryGetValue(sessionId, out var stream)) return;
        stream.PurgeBuffered(evt =>
        {
            if (evt.EventType != "turn.delta") return false;
            using var data = System.Text.Json.JsonDocument.Parse(evt.DataJson);
            return data.RootElement.TryGetProperty("taskId", out var id) && id.ValueEquals(taskId);
        });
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
        private readonly Dictionary<Guid, PendingEvents> subscribers = new();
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

                // A slow subscriber can still have an entry already evicted from the replay window.
                foreach (var subscriber in subscribers.Values)
                    subscriber.Purge(predicate);
            }
            return removed;
        }

        public WorkerSessionEvent? Publish(string sessionId, string eventType, string dataJson, DateTimeOffset timestampUtc, WorkerEventAudience? audience, MemoryEventReference? reference)
        {
            WorkerSessionEvent evt;

            lock (sync)
            {
                if (closed)
                    return null;
                lastActivityUtc = timestampUtc;
                nextSeq++;
                evt = new WorkerSessionEvent(nextSeq, sessionId, eventType, timestampUtc, dataJson, audience)
                {
                    MemoryReference = reference
                };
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
            var pending = new PendingEvents(subscriber);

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

                pending.Backfill.Set(backfill);
                subscribers[id] = pending;
            }

            return new WorkerEventSubscription(
                Mode: mode,
                Epoch: epoch,
                CurrentHeadSeq: headSeq,
                BackfillEvents: pending.Backfill,
                LiveEvents: pending,
                UnsubscribeHandle: new Unsubscriber(this, id, pending.Channel, clock));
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

        private sealed class BackfillView : IReadOnlyList<WorkerSessionEvent>
        {
            private WorkerSessionEvent[] current = [];
            public void Set(IEnumerable<WorkerSessionEvent> events) => Volatile.Write(ref current, events.ToArray());
            public int Count => Volatile.Read(ref current).Length;
            public WorkerSessionEvent this[int index] => Volatile.Read(ref current)[index];
            public IEnumerator<WorkerSessionEvent> GetEnumerator() =>
                ((IEnumerable<WorkerSessionEvent>)Volatile.Read(ref current)).GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        // Publishing and purging are ordered by the stream lock. Keep the reader out only during
        // the synchronous drain, never while waiting for a frame, doing DB I/O or writing HTTP.
        private sealed class PendingEvents(WorkerEventAudience identity) : ChannelReader<WorkerSessionEvent>
        {
            private readonly object readGate = new();
            public WorkerEventAudience Identity => identity;
            public BackfillView Backfill { get; } = new();
            public Channel<WorkerSessionEvent> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<WorkerSessionEvent>();
            public override Task Completion => Channel.Reader.Completion;
            public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
                Channel.Reader.WaitToReadAsync(cancellationToken);

            public override bool TryRead([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out WorkerSessionEvent item)
            {
                lock (readGate)
                    return Channel.Reader.TryRead(out item);
            }

            public void Purge(Func<WorkerSessionEvent, bool> predicate)
            {
                if (Backfill.Any(predicate))
                    Backfill.Set(Backfill.Where(evt => !predicate(evt)));
                lock (readGate)
                {
                    var count = Channel.Reader.Count;
                    for (var i = 0; i < count && Channel.Reader.TryRead(out var evt); i++)
                        if (!predicate(evt))
                            Channel.Writer.TryWrite(evt);
                }
            }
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
