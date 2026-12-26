using Longe.Agent.Core.Memory;
using Longe.Worker.Storage;

namespace Longe.Worker.Memory;

// M11 (#216), D-102, Memory R-6, A-2, A-10.
// Server-side `ISessionArchiveSource` over `IWorkerStore` for read-only on-demand `search_past_sessions`.
// - Respects tenant `crossClientSessionRead`: when false, loads ONLY origin client sessions; when true,
//   loads cross-client sessions of the SAME (TenantId, AccountId) while stamping `OriginClientAppId`!
// - Never leaks across tenants or accounts; incognito exclusion & watermark filtering are enforced
//   deterministically by `SessionArchiveSearchService`.

public sealed class WorkerSessionArchiveSource(IWorkerStore store) : ISessionArchiveSource
{
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<IReadOnlyList<PastSessionRecord>> ListCandidateSessionsAsync(
        MemoryPartition actorPartition,
        bool crossClientSessionRead,
        bool allowCrossProjectDesktop,
        string? excludeSessionId = null,
        CancellationToken ct = default)
    {
        var sessions = await store.ListSessionsForAccountAsync(
            tenantId: actorPartition.TenantId,
            accountId: actorPartition.AccountId,
            originClientAppId: crossClientSessionRead ? null : actorPartition.ClientAppId,
            ct: ct).ConfigureAwait(false);

        var filteredSessions = sessions
            .Where(s => string.IsNullOrEmpty(excludeSessionId) || !string.Equals(s.SessionId, excludeSessionId, StringComparison.Ordinal))
            .ToArray();

        if (filteredSessions.Length == 0)
            return [];

        // Batch-load all entries for candidate sessions in a single SQL query (eliminating N+1 roundtrips).
        var entriesBySession = await store.GetEntriesForSessionsAsync(
            filteredSessions.Select(s => s.SessionId).ToArray(),
            ct).ConfigureAwait(false);

        var results = new List<PastSessionRecord>(filteredSessions.Length);
        foreach (var s in filteredSessions)
        {
            var entries = entriesBySession.TryGetValue(s.SessionId, out var list) ? list : [];
            var snippets = new List<PastSessionMessageSnippet>();
            foreach (var e in entries)
            {
                // Only index conversation messages (user/assistant/compaction_summary); never index snapshot metadata!
                if (e.Kind is WorkerEntryKinds.TurnAccepted or WorkerEntryKinds.InterviewFreeText or "assistant_message" or "compaction_summary" &&
                    !string.IsNullOrWhiteSpace(e.Content))
                {
                    var role = e.Kind is WorkerEntryKinds.TurnAccepted or WorkerEntryKinds.InterviewFreeText
                        ? "user"
                        : "assistant";
                    snippets.Add(new PastSessionMessageSnippet(e.Seq, role, e.Content, e.CreatedAtUtc));
                }
            }

            results.Add(new PastSessionRecord(
                SessionId: s.SessionId,
                Title: string.IsNullOrWhiteSpace(s.Title) ? s.SessionId : s.Title,
                OwnerPartition: MemoryPartition.ForServer(s.TenantId, s.OriginClientAppId, s.AccountId),
                Incognito: s.Incognito,
                WatermarkLevel: s.WatermarkLevel,
                UpdatedAtUtc: s.UpdatedAtUtc,
                Messages: snippets));
        }

        return results;
    }
}
