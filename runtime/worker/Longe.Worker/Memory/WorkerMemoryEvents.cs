using System.Text.Json;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Sessions;

namespace Longe.Worker.Memory;

public sealed partial class WorkerMemoryService
{
    private static WorkerEventAudience AudienceOf(AuthenticatedDataPrincipal principal) =>
        new(principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId);

    private void WithdrawCandidate(WorkerEventAudience audience, string candidateId) =>
        eventBus.PurgeBufferedEvents(evt => evt.EventType == "memoryProposed" &&
            evt.Audience == audience && evt.MemoryReference?.Id == candidateId);

    // A delete can win between a successful save and publication. Never re-register a stale notice.
    internal async Task PublishNoticeAsync(
        AuthenticatedDataPrincipal principal, string sessionId, string type, MemoryEventReference reference, CancellationToken ct)
    {
        var audience = AudienceOf(principal);
        using var lease = await eventBus.EnterMemoryAsync(audience, ct).ConfigureAwait(false);
        if (await ResolveNoticeAsync(PartitionOf(principal), sessionId, type, reference, ct).ConfigureAwait(false) is not null)
            eventBus.PublishMemory(sessionId, type, audience, reference);
    }

    // A subscriber may already have dequeued the event (or captured an old enumerator) at deletion.
    // Re-read the authoritative row just before starting the HTTP write. A write already handed to
    // the socket cannot be recalled, and a slow socket must not block deletion or other subscribers.
    internal async Task<bool> SendNoticeAsync(
        AuthenticatedDataPrincipal principal, WorkerSessionEvent evt, Func<Task<bool>> mayRead,
        Func<string, Task<bool>> startWrite, CancellationToken ct)
    {
        var audience = AudienceOf(principal);
        if (audience != evt.Audience || evt.MemoryReference is not { } reference)
            return true;

        Task<bool> pending;
        using (await eventBus.EnterMemoryAsync(audience, ct).ConfigureAwait(false))
        {
            // Waiting behind a delete or edit can outlive this stream's account generation.
            if (!await mayRead().ConfigureAwait(false))
                return false;
            var payload = await ResolveNoticeAsync(PartitionOf(principal), evt.SessionId, evt.EventType, reference, ct).ConfigureAwait(false);
            if (payload is null)
                return true;
            ct.ThrowIfCancellationRequested();
            pending = startWrite(JsonSerializer.Serialize(payload, CoreDigest.Json));
        }
        return await pending.ConfigureAwait(false);
    }

    // PostgreSQL persists UTC timestamps at microsecond resolution. Accept only the
    // original instant or its truncation, never a later version of an edited row.
    private static bool SameVersion(DateTimeOffset stored, DateTimeOffset issued) =>
        stored == issued || (stored.UtcTicks % TimeSpan.TicksPerMicrosecond == 0 &&
            (issued - stored).Ticks is > 0 and < TimeSpan.TicksPerMicrosecond);

    private async Task<object?> ResolveNoticeAsync(
        MemoryPartition actor, string sessionId, string type, MemoryEventReference reference, CancellationToken ct)
    {
        if (type == "memorySaved")
        {
            var saved = await memoryStore.GetMemoryByIdAsync(reference.Id, ct).ConfigureAwait(false);
            if (saved is not { Status: MemoryLifecycleStatus.Active, AutoSaved: true } ||
                saved.SourceSessionId != sessionId || !SameVersion(saved.UpdatedAtUtc, reference.Version) ||
                !saved.ToPartition(MemoryHostKind.Server).HasSameOwnerPartition(actor))
                return null;
            return new
            {
                memoryId = saved.MemoryId,
                sourceSessionId = saved.SourceSessionId,
                sourceSeq = saved.SourceSeq,
                content = saved.Content,
                category = saved.Category.ToString().ToLowerInvariant(),
                sensitivityLevel = saved.SensitivityLevel.ToString(),
                autoSaved = true,
                undoEndpoint = $"/v1/memories/{saved.MemoryId}/undo"
            };
        }

        if (type != "memoryProposed")
            return null;
        var cand = await memoryStore.GetCandidateByIdAsync(reference.Id, ct).ConfigureAwait(false);
        if (cand is null || cand.SourceSessionId != sessionId || !SameVersion(cand.ProposedAtUtc, reference.Version) ||
            !cand.ToPartition(MemoryHostKind.Server).HasSameOwnerPartition(actor))
            return null;
        return new
        {
            candidateId = cand.CandidateId,
            sourceSessionId = cand.SourceSessionId,
            category = cand.Category.ToString().ToLowerInvariant(),
            content = cand.Content,
            reason = cand.Reason,
            sourceOriginKind = cand.SourceOriginKind.ToString(),
            requiresExternalOriginWarning = cand.RequiresExternalOriginWarning,
            externalOriginWarningText = cand.RequiresExternalOriginWarning ? MemoryPolicyDecisions.ExternalOriginWarningText : null,
            sensitivityLevel = cand.SensitivityLevel.ToString(),
            proposedAtUtc = cand.ProposedAtUtc,
            promoteEndpoint = $"/v1/memories/candidates/{cand.CandidateId}/promote",
            ignoreEndpoint = $"/v1/memories/candidates/{cand.CandidateId}"
        };
    }
}
