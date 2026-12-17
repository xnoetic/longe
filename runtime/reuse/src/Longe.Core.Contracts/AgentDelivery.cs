namespace Longe.Core;

/// <summary>The committed destination selected by one phase-aware Agent delivery.</summary>
public enum AgentDeliveryOutcome
{
    /// <summary>The message was queued for the next step without starting an idle driver.</summary>
    QueuedNextStep,

    /// <summary>The message was queued as a follow-up turn and an idle driver was started.</summary>
    WokeNextTurn,
}

/// <summary>
/// Thread-safe budget whose permits are committed only by an actual idle Agent wake.
/// Reservations roll back when disposed before commit.
/// </summary>
public sealed class AgentWakeBudget
{
    private readonly object _gate = new();
    private int _spent;
    private long _generation;

    /// <summary>Creates a bounded wake budget.</summary>
    /// <param name="maximum">Maximum committed wakes before the next reset.</param>
    public AgentWakeBudget(int maximum)
    {
        if (maximum <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum), "wake budget must be positive");
        }

        Maximum = maximum;
    }

    /// <summary>Gets the maximum committed wakes before reset.</summary>
    public int Maximum { get; }

    /// <summary>
    /// Reserves one wake when capacity remains. Dispose the returned permit to
    /// roll back, or commit it after the Agent has durably queued and started the wake.
    /// </summary>
    /// <returns>A reservation, or <see langword="null"/> when exhausted.</returns>
    public AgentWakePermit? TryAcquire()
    {
        lock (_gate)
        {
            if (_spent >= Maximum)
            {
                return null;
            }

            _spent++;
            return new AgentWakePermit(this, _generation);
        }
    }

    /// <summary>Refills the budget for a new user-authored input chain.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _spent = 0;
            _generation++;
        }
    }

    internal void Commit(long generation)
    {
        lock (_gate)
        {
            if (generation != _generation)
            {
                _spent++;
            }
        }
    }

    internal void Rollback(long generation)
    {
        lock (_gate)
        {
            if (generation == _generation)
            {
                _spent--;
            }
        }
    }
}

/// <summary>An exactly-once reservation from an <see cref="AgentWakeBudget"/>.</summary>
public sealed class AgentWakePermit : IDisposable
{
    private AgentWakeBudget? _budget;
    private readonly long _generation;

    internal AgentWakePermit(AgentWakeBudget budget, long generation)
    {
        _budget = budget;
        _generation = generation;
    }

    /// <summary>Commits this reservation as an actual idle wake.</summary>
    public void Commit()
    {
        var budget = Interlocked.Exchange(ref _budget, null);
        budget?.Commit(_generation);
    }

    /// <summary>Rolls back this reservation unless it was already committed.</summary>
    public void Dispose()
    {
        var budget = Interlocked.Exchange(ref _budget, null);
        budget?.Rollback(_generation);
    }
}
