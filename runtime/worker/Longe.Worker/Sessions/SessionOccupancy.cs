using System.Collections.Concurrent;

namespace Longe.Worker.Sessions;

public enum SessionOccupant { Turn, Routine }

/// <summary>
/// R-2, R-11, A-15: One run per session at a time. A user turn and a routine run take the same place, so their results
/// never interleave. Held in memory, because one process serves one SQLite database.
/// </summary>
public sealed class SessionOccupancy
{
    private readonly ConcurrentDictionary<string, Lease> held = new(StringComparer.Ordinal);

    /// <summary>Returns the lease, or null while something else runs in the session.</summary>
    public IDisposable? TryEnter(string sessionId, SessionOccupant occupant)
    {
        var lease = new Lease(this, sessionId, occupant);
        return held.TryAdd(sessionId, lease) ? lease : null;
    }

    public SessionOccupant? Current(string sessionId) =>
        held.TryGetValue(sessionId, out var lease) ? lease.Occupant : null;

    private sealed class Lease(SessionOccupancy owner, string sessionId, SessionOccupant occupant) : IDisposable
    {
        public SessionOccupant Occupant { get; } = occupant;

        // Removes only itself, so disposing twice cannot free a later occupant.
        public void Dispose() => owner.held.TryRemove(new KeyValuePair<string, Lease>(sessionId, this));
    }
}

/// <summary>Per-session mutual exclusion (S-1, A-1) that keeps nothing for sessions nobody is waiting on.</summary>
internal sealed class SessionLockTable
{
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public int Count
    {
        get { lock (entries) return entries.Count; }
    }

    public async Task<IDisposable> AcquireAsync(string sessionId, CancellationToken ct)
    {
        Entry entry;
        lock (entries)
        {
            if (!entries.TryGetValue(sessionId, out entry!))
                entries[sessionId] = entry = new Entry();
            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Leave(sessionId, entry);
            throw;
        }
        return new Holder(this, sessionId, entry);
    }

    private void Leave(string sessionId, Entry entry)
    {
        lock (entries)
        {
            if (--entry.Users == 0)
                entries.Remove(sessionId);
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class Holder(SessionLockTable table, string sessionId, Entry entry) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            entry.Gate.Release();
            table.Leave(sessionId, entry);
        }
    }
}
