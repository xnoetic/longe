using Longe.Agent.Core.Ports;
using Longe.Worker.Storage;

namespace Longe.Worker.Tests;

/// <summary>Minimal rows for tests that start from an existing database.</summary>
internal static class TestRecords
{
    public static WorkerSessionRecord Session(string sessionId, DateTimeOffset now) =>
        new(sessionId, WorkerScenario.Tenant, "client-a", WorkerScenario.Account, "default", "t",
            SensitivityLevel.Public, Incognito: false, Revision: 0, Archived: false, DraftText: string.Empty, DraftVersion: 0,
            DraftAttachmentIds: [], ParentSessionId: null, ForkedThroughSeq: null, CreatedAtUtc: now, UpdatedAtUtc: now);

    public static WorkerDecisionRecord Decision(string decisionId, string sessionId, string status, DateTimeOffset now) =>
        new(decisionId, sessionId, WorkerScenario.Tenant, "client-a", WorkerScenario.Account, "w1", "doc/1", "v1",
            "{}", CoreDigest.CanonicalJsonSha256("{}"), "idem-1", status, now, AuthGeneration: 1, UpdatedAtUtc: now);
}
