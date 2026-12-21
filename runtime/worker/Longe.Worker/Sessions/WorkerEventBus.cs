using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Longe.Worker.Sessions;

// D-88, R-2 §2, S-2, A-2.
// Per-session broadcast event bus supporting HarnessProtocol AttachCursor semantics
// (`Delta` vs `SnapshotResync`) and decoupled SSE client lifecycles (disconnect NEVER stops a running turn).

public sealed class WorkerEventBusOptions
{
    public int MaxBufferedEventsPerSession { get; set; } = 512;
}

public enum WorkerCursorMode
{
    Delta = 0,
    SnapshotResync = 1
}

public sealed record WorkerSessionEvent(
    long EventSeq,
    string SessionId,
    string EventType,
    DateTimeOffset TimestampUtc,
    string DataJson);

public sealed record WorkerEventSubscription(
    WorkerCursorMode Mode,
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

    public WorkerSessionEvent Publish(string sessionId, string eventType, string dataJson)
    {
        var state = streams.GetOrAdd(sessionId, _ => new SessionStreamState(maxBuffered));
        return state.Publish(sessionId, eventType, dataJson, clock.GetUtcNow());
    }

    /// <summary>
    /// Attaches a cursor at <paramref name="afterSeq"/> per HarnessProtocol R-2 §2:
    /// returns <see cref="WorkerCursorMode.Delta"/> with missed events when the cursor falls inside
    /// the retained window, or <see cref="WorkerCursorMode.SnapshotResync"/> when the cursor is ahead
    /// of head or older than the retained buffer.
    /// </summary>
    public WorkerEventSubscription Subscribe(string sessionId, long afterSeq)
    {
        var state = streams.GetOrAdd(sessionId, _ => new SessionStreamState(maxBuffered));
        return state.Subscribe(afterSeq);
    }

    public long GetCurrentHeadSeq(string sessionId) =>
        streams.TryGetValue(sessionId, out var state) ? state.CurrentHeadSeq : 0;

    private sealed class SessionStreamState(int maxBuffered)
    {
        private readonly object sync = new();
        private readonly LinkedList<WorkerSessionEvent> buffer = new();
        private readonly Dictionary<Guid, Channel<WorkerSessionEvent>> subscribers = new();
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

        public WorkerSessionEvent Publish(string sessionId, string eventType, string dataJson, DateTimeOffset timestampUtc)
        {
            WorkerSessionEvent evt;
            List<Channel<WorkerSessionEvent>> targets;

            lock (sync)
            {
                nextSeq++;
                evt = new WorkerSessionEvent(nextSeq, sessionId, eventType, timestampUtc, dataJson);
                buffer.AddLast(evt);
                while (buffer.Count > maxBuffered)
                {
                    var dropped = buffer.First!.Value;
                    buffer.RemoveFirst();
                    evictedThroughSeq = dropped.EventSeq;
                }

                targets = [..subscribers.Values];
            }

            foreach (var ch in targets)
                ch.Writer.TryWrite(evt);

            return evt;
        }

        public WorkerEventSubscription Subscribe(long afterSeq)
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
                var needsResync = afterSeq < 0 ||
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
                        if (evt.EventSeq > afterSeq)
                            backfill.Add(evt);
                    }
                }

                subscribers[id] = channel;
            }

            return new WorkerEventSubscription(
                Mode: mode,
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
