namespace Cordis;

/// <summary>
/// Provider-neutral listener visibility predicate for the shared event bus.
/// A listener registered with a filter is invoked only when the predicate
/// accepts the dispatch: it receives the emitting context (the dispatch
/// target, <c>null</c> when the emitter did not supply one) and the context
/// that owns the listener. Visibility is decided before the listener runs;
/// a filter that throws fails the whole dispatch instead of silently
/// skipping the listener.
/// </summary>
public sealed class DispatchFilter
{
    private readonly Func<Context?, Context?, bool> _predicate;

    private DispatchFilter(Func<Context?, Context?, bool> predicate)
    {
        _predicate = predicate;
    }

    internal Func<Context?, Context?, bool> Predicate => _predicate;

    /// <summary>Creates a filter from a visibility predicate.</summary>
    /// <param name="predicate">
    /// Receives the dispatch target and the listener-owning context; returns
    /// whether the listener may run.
    /// </param>
    public static DispatchFilter From(Func<Context?, Context?, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new DispatchFilter(predicate);
    }

    /// <summary>
    /// Visible when the dispatch target is the owning context itself, one of
    /// its transitive forks, or when either side is unavailable (raw
    /// subscriptions and untargeted emissions stay visible).
    /// </summary>
    public static DispatchFilter SelfAndDescendants()
        => new((target, owner) =>
            target is null || owner is null || owner.IsAncestorOf(target));
}
