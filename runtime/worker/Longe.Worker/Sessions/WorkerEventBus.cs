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
    private readonly ConcurrentDictionary<string, SessionStreamState> streams = new(StringComparer.Ordinal);

    /// <summary>Random per-process epoch; changes on every restart because sequences are not persisted (R-2 §2).</summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N")[..12];

    public WorkerSessionEvent Publish(string sessionId, string eventType, string dataJson, WorkerEventAudience? audience = null)
    {
        var state = streams.GetOrAdd(sessionId, _ => new SessionStreamState(maxBuffered));
        return state.Publish(sessionId, eventType, dataJson, clock.GetUtcNow(), audience);
    }

    /// <summary>
    /// Attaches a cursor at <paramref name="afterSeq"/> per HarnessProtocol R-2 §2:
    /// returns <see cref="WorkerCursorMode.Delta"/> with missed events when the cursor falls inside
    /// the retained window, or <see cref="WorkerCursorMode.SnapshotResync"/> when the cursor is ahead
    /// of head or older than the retained buffer, or when a non-zero cursor does not carry this process's
    /// <see cref="Epoch"/> (sequence numbers from another epoch are meaningless here).
    /// </summary>
    public WorkerEventSubscription Subscribe(string sessionId, WorkerEventCursor cursor, WorkerEventAudience subscriber)
    {
        ArgumentNullException.ThrowIfNull(subscriber);
        var state = streams.GetOrAdd(sessionId, _ => new SessionStreamState(maxBuffered));
        var epochMismatch = cursor.Seq != 0 && !string.Equals(cursor.Epoch, Epoch, StringComparison.Ordinal);
        return state.Subscribe(cursor.Seq, epochMismatch, Epoch, subscriber);
    }

    public long GetCurrentHeadSeq(string sessionId) =>
        streams.TryGetValue(sessionId, out var state) ? state.CurrentHeadSeq : 0;

    private sealed class SessionStreamState(int maxBuffered)
    {
        private readonly object sync = new();
        private readonly LinkedList<WorkerSessionEvent> buffer = new();
        private readonly Dictionary<Guid, (Channel<WorkerSessionEvent> Channel, WorkerEventAudience Identity)> subscribers = new();
        private long nextSeq;
        private long evictedThroughSeq;

        public long CurrentHeadSeq
        {
            get
            {
                lock (sync)
                    return nextSeq;
            }
        }

        public WorkerSessionEvent Publish(string sessionId, string eventType, string dataJson, DateTimeOffset timestampUtc, WorkerEventAudience? audience)
        {
            WorkerSessionEvent evt;
            List<Channel<WorkerSessionEvent>> targets;

            lock (sync)
            {
                nextSeq++;
                evt = new WorkerSessionEvent(nextSeq, sessionId, eventType, timestampUtc, dataJson, audience);
                buffer.AddLast(evt);
                while (buffer.Count > maxBuffered)
                {
                    var dropped = buffer.First!.Value;
                    buffer.RemoveFirst();
                    evictedThroughSeq = dropped.EventSeq;
                }

                targets = [..subscribers.Values.Where(sub => evt.IsVisibleTo(sub.Identity)).Select(sub => sub.Channel)];
            }

            foreach (var ch in targets)
                ch.Writer.TryWrite(evt);

            return evt;
        }

        public WorkerEventSubscription Subscribe(long afterSeq, bool forceResync, string epoch, WorkerEventAudience subscriber)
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
                UnsubscribeHandle: new Unsubscriber(this, id, channel));
        }

        private void Unsubscribe(Guid id, Channel<WorkerSessionEvent> channel)
        {
            lock (sync)
                subscribers.Remove(id);
            channel.Writer.TryComplete();
        }

        private sealed class Unsubscriber(SessionStreamState state, Guid id, Channel<WorkerSessionEvent> channel) : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    state.Unsubscribe(id, channel);
            }
        }
    }
}
