using System.Text.Json;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Storage;

// D-88, R-1, R-2, R-7. Full Port 1 (IAgentStoragePort) adapter bridging Longe.Worker's IWorkerStore
// into Longe.Agent.Core without any Longe.LocalStorage dependency.

public sealed class WorkerStorageGate : IStorageGatePort
{
    private volatile int state = (int)StorageGateState.Open;

    public StorageGateState State => (StorageGateState)state;
    public bool IsPaused => State == StorageGateState.Paused;

    public StorageGateDecision CheckWrite(string operation)
    {
        var current = State;
        return current == StorageGateState.Paused
            ? new StorageGateDecision(false, current, "STORAGE_PAUSED", $"存储闸门已暂停，拒绝写入操作 {operation}。")
            : new StorageGateDecision(true, current);
    }

    public bool ReportWriteFailure(Exception error, string domain)
    {
        Interlocked.Exchange(ref state, (int)StorageGateState.Degraded);
        return false;
    }

    public void SetState(StorageGateState nextState) => Interlocked.Exchange(ref state, (int)nextState);
}

public sealed class WorkerCoreStorageAdapter : IAgentStoragePort
{
    public WorkerCoreStorageAdapter(IWorkerStore store, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var clock = timeProvider ?? TimeProvider.System;
        Gate = new WorkerStorageGate();
        Sessions = new WorkerCoreSessionStore(store, clock);
        Artifacts = new WorkerCoreArtifactStore(store, clock);
        ProviderSettings = new WorkerCoreProviderSettingsStore(store);
    }

    public IStorageGatePort Gate { get; }
    public IAgentSessionStore Sessions { get; }
    public IAgentArtifactStore Artifacts { get; }
    public IAgentProviderSettingsStore ProviderSettings { get; }

    // D-88: Desktop controlled document store is intentionally null on Longe Worker Phase 1.
    public IAgentDocumentStore? Documents => null;

    private sealed class WorkerCoreSessionStore(IWorkerStore store, TimeProvider clock) : IAgentSessionStore
    {
        public async Task<AgentSessionSnapshot> CreateSessionAsync(
            AgentPartitionKey partition,
            string sessionId,
            CancellationToken ct = default)
        {
            var now = clock.GetUtcNow();
            var created = await store.CreateSessionAsync(
                new WorkerSessionRecord(
                    SessionId: sessionId,
                    TenantId: partition.TenantId,
                    OriginClientAppId: partition.ClientAppId,
                    AccountId: partition.AccountId,
                    ProfileId: "default",
                    Title: string.Empty,
                    WatermarkLevel: SensitivityLevel.Public,
                    Incognito: false,
                    Revision: 1,
                    Archived: false,
                    DraftText: string.Empty,
                    DraftVersion: 0,
                    DraftAttachmentIds: [],
                    ParentSessionId: null,
                    ForkedThroughSeq: null,
                    CreatedAtUtc: now,
                    UpdatedAtUtc: now),
                ct).ConfigureAwait(false);

            return ToSnapshot(created, [], readOnly: false);
        }

        public async Task<AgentSessionSnapshot?> GetSnapshotAsync(
            AgentPartitionKey partition,
            string sessionId,
            long afterSeq = 0,
            CancellationToken ct = default)
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null || !MatchesOrigin(partition, session))
                return null;

            var entries = await store.GetEntriesAsync(sessionId, afterSeq, ct).ConfigureAwait(false);
            return ToSnapshot(session, entries, readOnly: session.Archived);
        }

        public async Task<IReadOnlyList<AgentSessionSnapshot>> ListSessionsAsync(
            AgentPartitionKey partition,
            CancellationToken ct = default)
        {
            var sessions = await store.ListSessionsForAccountAsync(
                partition.TenantId,
                partition.AccountId,
                partition.ClientAppId,
                ct).ConfigureAwait(false);

            var result = new List<AgentSessionSnapshot>(sessions.Count);
            foreach (var s in sessions)
            {
                var entries = await store.GetEntriesAsync(s.SessionId, 0, ct).ConfigureAwait(false);
                result.Add(ToSnapshot(s, entries, readOnly: s.Archived));
            }
            return result;
        }

        public async Task<SessionAppendResult> AppendEntryAsync(
            AgentPartitionKey partition,
            string sessionId,
            long expectedRevision,
            string kind,
            string payloadJson,
            string? requestId = null,
            string? requestFingerprint = null,
            string? taskId = null,
            SensitivityLevel? raiseWatermark = null,
            CancellationToken ct = default)
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null || !MatchesOrigin(partition, session))
            {
                return new SessionAppendResult(
                    Committed: false,
                    OptimisticConcurrencyConflict: false,
                    Entry: null,
                    CurrentSeq: 0,
                    CurrentHeadHash: SessionHashChain.GenesisHash,
                    CurrentRevision: 0,
                    FailureCode: "NO_SESSION");
            }

            var (role, content) = ExtractRoleAndContent(kind, payloadJson);
            var appended = await store.AppendEntryAsync(
                sessionId: sessionId,
                expectedRevision: expectedRevision,
                role: role,
                kind: kind,
                content: content,
                payloadJson: payloadJson,
                requestId: requestId,
                requestFingerprint: requestFingerprint,
                taskId: taskId,
                metadataJson: null,
                raiseWatermark: raiseWatermark,
                ct: ct).ConfigureAwait(false);

            return new SessionAppendResult(
                Committed: appended.Committed,
                OptimisticConcurrencyConflict: appended.OptimisticConcurrencyConflict,
                Entry: appended.Entry is null ? null : ToCoreEntry(appended.Entry),
                CurrentSeq: appended.CurrentSeq,
                CurrentHeadHash: appended.CurrentHeadHash,
                CurrentRevision: appended.CurrentRevision,
                FailureCode: appended.FailureCode);
        }

        public async Task<IdempotentRequestReceipt?> LookupRequestAsync(
            AgentPartitionKey partition,
            string sessionId,
            string requestId,
            CancellationToken ct = default)
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null || !MatchesOrigin(partition, session))
                return null;

            var receipt = await store.LookupRequestReceiptAsync(sessionId, requestId, ct).ConfigureAwait(false);
            return receipt is null
                ? null
                : new IdempotentRequestReceipt(
                    receipt.RequestId,
                    receipt.Fingerprint,
                    receipt.TaskId,
                    receipt.AcceptedSeq,
                    receipt.Status,
                    receipt.ResultJson);
        }

        public async Task<IdempotentRequestReceipt> CommitRequestReceiptAsync(
            AgentPartitionKey partition,
            string sessionId,
            IdempotentRequestReceipt receipt,
            CancellationToken ct = default)
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null || !MatchesOrigin(partition, session))
                throw new AgentCoreException("NO_SESSION", "会话不存在或无权访问。");

            await store.UpsertRequestReceiptAsync(
                new WorkerRequestReceiptRecord(
                    SessionId: sessionId,
                    RequestId: receipt.RequestId,
                    Fingerprint: receipt.RequestFingerprint,
                    TaskId: receipt.TaskId,
                    AcceptedSeq: receipt.AcceptedSeq,
                    Status: receipt.Status,
                    ResultJson: receipt.ResultJson,
                    CreatedAtUtc: clock.GetUtcNow()),
                ct).ConfigureAwait(false);

            return receipt;
        }

        public async Task<AgentSessionDraft> SaveDraftAsync(
            AgentPartitionKey partition,
            string sessionId,
            long expectedDraftVersion,
            string text,
            IReadOnlyList<string>? attachmentIds = null,
            CancellationToken ct = default)
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null || !MatchesOrigin(partition, session))
                throw new AgentCoreException("NO_SESSION", "会话不存在或无权访问。");

            var saved = await store.SaveDraftAsync(sessionId, expectedDraftVersion, text, attachmentIds, ct).ConfigureAwait(false);
            return new AgentSessionDraft(saved.DraftVersion, saved.DraftText, saved.DraftAttachmentIds);
        }

        public async Task<AgentSessionSnapshot> ForkSessionAsync(
            AgentPartitionKey partition,
            string sourceSessionId,
            string targetSessionId,
            long throughSeq,
            CancellationToken ct = default)
        {
            var source = await store.GetSessionByIdAsync(sourceSessionId, ct).ConfigureAwait(false);
            if (source is null || !MatchesOrigin(partition, source))
                throw new AgentCoreException("NO_SESSION", "源会话不存在或无权访问。");

            var forked = await store.ForkSessionAsync(sourceSessionId, targetSessionId, null, throughSeq, ct).ConfigureAwait(false);
            var entries = await store.GetEntriesAsync(targetSessionId, 0, ct).ConfigureAwait(false);
            return ToSnapshot(forked, entries, readOnly: false);
        }

        public async Task VerifyHashChainAsync(
            AgentPartitionKey partition,
            string sessionId,
            CancellationToken ct = default)
        {
            var session = await store.GetSessionByIdAsync(sessionId, ct).ConfigureAwait(false);
            if (session is null || !MatchesOrigin(partition, session))
                throw new AgentCoreException("NO_SESSION", "会话不存在或无权访问。");

            await store.VerifySessionHashChainAsync(sessionId, ct).ConfigureAwait(false);
        }

        private static bool MatchesOrigin(AgentPartitionKey partition, WorkerSessionRecord session) =>
            string.Equals(partition.TenantId, session.TenantId, StringComparison.Ordinal) &&
            string.Equals(partition.ClientAppId, session.OriginClientAppId, StringComparison.Ordinal) &&
            string.Equals(partition.AccountId, session.AccountId, StringComparison.Ordinal);

        private static AgentSessionEntry ToCoreEntry(WorkerSessionEntryRecord e) =>
            new(e.Seq, e.CreatedAtUtc, e.Kind, e.PayloadJson, e.PrevHash, e.EntryHash, e.RequestId, e.RequestFingerprint, e.TaskId);

        private static AgentSessionSnapshot ToSnapshot(
            WorkerSessionRecord session,
            IReadOnlyList<WorkerSessionEntryRecord> entries,
            bool readOnly)
        {
            var coreEntries = entries.Select(ToCoreEntry).ToArray();
            var headSeq = coreEntries.Length == 0 ? 0 : coreEntries[^1].Seq;
            var headHash = coreEntries.Length == 0 ? SessionHashChain.GenesisHash : coreEntries[^1].EntryHash;
            return new AgentSessionSnapshot(
                SessionId: session.SessionId,
                OriginPartition: new AgentPartitionKey(session.TenantId, session.OriginClientAppId, session.AccountId),
                Seq: headSeq,
                HeadHash: headHash,
                Revision: session.Revision,
                SensitivityWatermark: session.WatermarkLevel,
                Archived: session.Archived,
                ReadOnly: readOnly,
                Draft: new AgentSessionDraft(session.DraftVersion, session.DraftText, session.DraftAttachmentIds),
                Entries: coreEntries,
                ParentSessionId: session.ParentSessionId,
                ForkedThroughSeq: session.ForkedThroughSeq);
        }

        private static (string Role, string Content) ExtractRoleAndContent(string kind, string payloadJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(payloadJson);
                if (kind == "turn_accepted" &&
                    doc.RootElement.TryGetProperty("userText", out var userProp) &&
                    userProp.ValueKind == JsonValueKind.String)
                    return ("user", userProp.GetString()!);

                if (kind == "assistant_message" &&
                    doc.RootElement.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                    return ("assistant", textProp.GetString()!);

                if (kind == "tool_result")
                {
                    if (doc.RootElement.TryGetProperty("output", out var outProp) &&
                        outProp.ValueKind == JsonValueKind.String)
                        return ("tool", outProp.GetString()!);
                    return ("tool", payloadJson);
                }

                if (kind == WorkerEntryKinds.LiupeiResult)
                    return ("tool", payloadJson);
            }
            catch (JsonException)
            {
                // Fall back to system role with raw payload text.
            }

            return ("system", payloadJson);
        }
    }

    private sealed class WorkerCoreArtifactStore(IWorkerStore store, TimeProvider clock) : IAgentArtifactStore
    {
        public async Task<StoredArtifactMeta> PutAsync(
            AgentPartitionKey partition,
            string sessionId,
            string artifactId,
            string mediaType,
            ReadOnlyMemory<byte> content,
            SensitivityLevel sensitivity = SensitivityLevel.Internal,
            string? name = null,
            CancellationToken ct = default)
        {
            var bytes = content.ToArray();
            var sha = CoreDigest.Sha256Hex(bytes);
            await store.PutAttachmentAsync(
                new WorkerAttachmentRecord(
                    AttachmentId: artifactId,
                    SessionId: sessionId,
                    TenantId: partition.TenantId,
                    OriginClientAppId: partition.ClientAppId,
                    AccountId: partition.AccountId,
                    FileName: name ?? artifactId,
                    ContentType: mediaType,
                    ContentBytes: bytes,
                    Sha256: sha,
                    SensitivityLevel: sensitivity,
                    Erased: false,
                    CreatedAtUtc: clock.GetUtcNow()),
                ct).ConfigureAwait(false);

            return new StoredArtifactMeta(artifactId, sessionId, mediaType, sha, bytes.LongLength, false, sensitivity, name);
        }

        public async Task<StoredArtifactContent?> ReadAsync(
            AgentPartitionKey partition,
            string sessionId,
            string artifactId,
            CancellationToken ct = default)
        {
            var att = await store.GetAttachmentByIdAsync(artifactId, ct).ConfigureAwait(false);
            if (att is null || att.Erased ||
                !string.Equals(att.SessionId, sessionId, StringComparison.Ordinal) ||
                !string.Equals(att.TenantId, partition.TenantId, StringComparison.Ordinal) ||
                !string.Equals(att.OriginClientAppId, partition.ClientAppId, StringComparison.Ordinal) ||
                !string.Equals(att.AccountId, partition.AccountId, StringComparison.Ordinal))
                return null;

            var meta = new StoredArtifactMeta(
                att.AttachmentId,
                att.SessionId,
                att.ContentType,
                att.Sha256,
                att.ContentBytes.LongLength,
                att.Erased,
                att.SensitivityLevel,
                att.FileName);
            return new StoredArtifactContent(meta, att.ContentBytes);
        }

        public async Task<bool> EraseAsync(
            AgentPartitionKey partition,
            string sessionId,
            string artifactId,
            CancellationToken ct = default)
        {
            var att = await store.GetAttachmentByIdAsync(artifactId, ct).ConfigureAwait(false);
            if (att is null ||
                !string.Equals(att.SessionId, sessionId, StringComparison.Ordinal) ||
                !string.Equals(att.TenantId, partition.TenantId, StringComparison.Ordinal) ||
                !string.Equals(att.OriginClientAppId, partition.ClientAppId, StringComparison.Ordinal) ||
                !string.Equals(att.AccountId, partition.AccountId, StringComparison.Ordinal))
                return false;

            return await store.EraseAttachmentAsync(artifactId, ct).ConfigureAwait(false);
        }
    }

    private sealed class WorkerCoreProviderSettingsStore(IWorkerStore store) : IAgentProviderSettingsStore
    {
        public async Task<ProviderSettingsSnapshot> GetSettingsAsync(string tenantId, CancellationToken ct = default)
        {
            var (revision, json) = await store.GetProviderSettingsAsync(tenantId, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return new ProviderSettingsSnapshot(revision, [], []);

            return JsonSerializer.Deserialize<ProviderSettingsSnapshot>(json, CoreDigest.Json)
                ?? new ProviderSettingsSnapshot(revision, [], []);
        }

        public async Task<ProviderSettingsSnapshot> SaveSettingsAsync(
            string tenantId,
            long expectedRevision,
            ProviderSettingsSnapshot next,
            CancellationToken ct = default)
        {
            var json = JsonSerializer.Serialize(next, CoreDigest.Json);
            var nextRev = await store.SaveProviderSettingsAsync(tenantId, expectedRevision, json, ct).ConfigureAwait(false);
            return next with { Revision = nextRev };
        }
    }
}
