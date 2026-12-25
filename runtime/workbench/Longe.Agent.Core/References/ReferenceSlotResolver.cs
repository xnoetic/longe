namespace Longe.Agent.Core.References;

// #228, Host R-55, T-66. Pure single-writer logical slotId resolver mirroring Formal.References.resolveSlot.
// Preserves S-11 / S-12 append-only immutable Journal hash chain: never mutates Entry.Seq and NEVER
// crosses a Fork to another sessionId.

public sealed record JournalSlotEvent(
    long Seq,
    string SessionId,
    long SlotId,
    bool IsRetryOrAttemptFailed,
    bool IsCompacted);

public static class ReferenceSlotResolver
{
    /// <summary>R-55. Resolve a logical slot strictly within <paramref name="targetSessionId"/>,
    /// ignoring retry/attemptFailed events and compaction seq shifts.</summary>
    public static JournalSlotEvent? Resolve(
        string targetSessionId,
        long targetSlotId,
        IEnumerable<JournalSlotEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        foreach (var ev in events)
        {
            if (string.Equals(ev.SessionId, targetSessionId, StringComparison.Ordinal) &&
                ev.SlotId == targetSlotId &&
                !ev.IsRetryOrAttemptFailed)
            {
                return ev;
            }
        }
        return null;
    }

    /// <summary>R-55. Derive deterministic logical turn slot projections from an immutable
    /// single-chain session log without writing or rewriting any Journal entry.</summary>
    public static IReadOnlyList<JournalSlotEvent> ProjectSession(
        string sessionId,
        IEnumerable<(long Seq, string Kind, bool IsCompacted)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var slots = new List<JournalSlotEvent>();
        long currentSlot = 0;
        foreach (var (seq, kind, isCompacted) in entries)
        {
            if (kind == "accepted")
            {
                currentSlot++;
                slots.Add(new(seq, sessionId, currentSlot, IsRetryOrAttemptFailed: false, IsCompacted: isCompacted));
            }
            else if (kind is "retry" or "attemptFailed")
            {
                slots.Add(new(seq, sessionId, currentSlot, IsRetryOrAttemptFailed: true, IsCompacted: isCompacted));
            }
        }
        return slots;
    }
}
