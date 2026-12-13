namespace Cordis.Scripting;

public sealed partial class DynamicPackageRegistry
{
    private sealed class ParticipantRegistration : IDisposable
    {
        private DynamicPackageRegistry? _owner;

        public ParticipantRegistration(
            DynamicPackageRegistry owner,
            IDynamicPackagePublicationParticipant participant)
        {
            _owner = owner;
            Participant = participant;
        }

        public IDynamicPackagePublicationParticipant Participant { get; }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.RemoveParticipant(this);
    }

    private sealed class LegacyPublicationParticipant(
        Func<DynamicPackagePublication, ValueTask> callback)
        : IDynamicPackagePublicationParticipant
    {
        public ValueTask PrepareAsync(DynamicPackagePublication publication)
            => ValueTask.CompletedTask;

        public ValueTask CommitAsync(DynamicPackagePublication publication)
            => callback(publication);

        public ValueTask RollbackAsync(DynamicPackagePublication publication)
            => callback(InvertPublication(publication));
    }

    /// <summary>
    /// Backward-compatible client-half participant seam. Each subscriber is
    /// treated as a transactional participant whose rollback receives the
    /// inverse publication. New integrations should use
    /// <see cref="RegisterPublicationParticipant"/> when rollback differs from
    /// applying the inverse fact.
    /// </summary>
    public event Func<DynamicPackagePublication, ValueTask>? PublicationChanged
    {
        add
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_participantsGate)
            {
                _publicationChanged += value;
            }
        }
        remove
        {
            if (value is null)
            {
                return;
            }

            lock (_participantsGate)
            {
                _publicationChanged -= value;
            }
        }
    }

    /// <summary>
    /// Registers an authoritative publication transaction participant. The
    /// returned idempotent lease removes this exact registration.
    /// </summary>
    /// <param name="participant">Participant to prepare, commit, and compensate.</param>
    /// <returns>An idempotent registration lease.</returns>
    public IDisposable RegisterPublicationParticipant(
        IDynamicPackagePublicationParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        var registration = new ParticipantRegistration(this, participant);
        lock (_participantsGate)
        {
            ThrowIfDisposed();
            _participants.Add(registration);
        }

        return registration;
    }

    private async ValueTask CommitPublicationAsync(
        IDynamicPackagePublicationParticipant[] participants,
        DynamicPackagePublication? publication)
    {
        var prepared = await PreparePublicationAsync(participants, publication).ConfigureAwait(false);
        await CommitPreparedPublicationAsync(prepared, publication).ConfigureAwait(false);
    }

    private static async ValueTask<IDynamicPackagePublicationParticipant[]> PreparePublicationAsync(
        IDynamicPackagePublicationParticipant[] participants,
        DynamicPackagePublication? publication)
    {
        if (publication is null)
        {
            return [];
        }

        var prepared = new List<IDynamicPackagePublicationParticipant>(participants.Length);
        try
        {
            foreach (var participant in participants)
            {
                await participant.PrepareAsync(publication).ConfigureAwait(false);
                prepared.Add(participant);
            }
        }
        catch (Exception prepareFailure)
        {
            var failure = await RollbackPublicationAsync(
                prepared,
                publication,
                prepareFailure).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }

        return [.. prepared];
    }

    private static async ValueTask CommitPreparedPublicationAsync(
        IDynamicPackagePublicationParticipant[] prepared,
        DynamicPackagePublication? publication)
    {
        if (publication is null)
        {
            return;
        }

        try
        {
            foreach (var participant in prepared)
            {
                await participant.CommitAsync(publication).ConfigureAwait(false);
            }
        }
        catch (Exception commitFailure)
        {
            var failure = await RollbackPublicationAsync(
                [.. prepared],
                publication,
                commitFailure).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
    }

    private static async ValueTask<Exception> RollbackPublicationAsync(
        List<IDynamicPackagePublicationParticipant> participants,
        DynamicPackagePublication publication,
        Exception primaryFailure)
    {
        List<Exception>? rollbackFailures = null;
        for (var index = participants.Count - 1; index >= 0; index--)
        {
            try
            {
                await participants[index].RollbackAsync(publication).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                (rollbackFailures ??= []).Add(failure);
            }
        }

        if (rollbackFailures is null)
        {
            return primaryFailure;
        }

        var combined = new AggregateException(
            "Dynamic package publication failed and compensation also failed.",
            new[] { primaryFailure }.Concat(rollbackFailures));
        s_compensationFailures.Add(combined, new object());
        return combined;
    }

    private IDynamicPackagePublicationParticipant[] CapturePublicationParticipants()
    {
        lock (_participantsGate)
        {
            var legacy = _publicationChanged?.GetInvocationList()
                .Cast<Func<DynamicPackagePublication, ValueTask>>()
                .Select(callback =>
                    (IDynamicPackagePublicationParticipant)new LegacyPublicationParticipant(callback))
                ?? [];
            return [.. legacy, .. _participants.Select(item => item.Participant)];
        }
    }

    private void RemoveParticipant(ParticipantRegistration registration)
    {
        lock (_participantsGate)
        {
            _participants.Remove(registration);
        }
    }

    private static DynamicPackagePublication? CreatePublication(
        string pluginId,
        DynamicPackageVersion version,
        string? runId,
        bool published)
        => version.ClientSource is null
            ? null
            : new DynamicPackagePublication
            {
                PluginId = pluginId,
                Version = version.Version,
                ClientSource = version.ClientSource,
                RunId = runId,
                Published = published,
            };

    private static DynamicPackagePublication InvertPublication(
        DynamicPackagePublication publication)
        => publication with { Published = !publication.Published };

    private static bool IsPublicationCompensationFailure(Exception failure)
        => s_compensationFailures.TryGetValue(failure, out _);
}
