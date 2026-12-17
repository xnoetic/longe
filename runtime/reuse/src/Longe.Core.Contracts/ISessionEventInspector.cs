namespace Longe.Core;

/// <summary>
/// Optional fail-fast observer of a session event immediately before it commits.
/// Implementations may throw to reject the candidate.
/// </summary>
public interface ISessionEventInspector
{
    /// <summary>Inspects one candidate event against prior committed state.</summary>
    /// <param name="session">The session that is about to accept the event.</param>
    /// <param name="sessionEvent">The candidate event with its assigned sequence.</param>
    void Inspect(ISession session, SessionEvent sessionEvent);
}
