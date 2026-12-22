namespace Longe.Agent.Core.Ports;

// D-88, R-1, R-2, R-4, R-7, R-8. Port 1: Storage & Gate Port.
// Replaces direct Longe.LocalStorage dependencies in Journal, ArtifactStore, Attachments,
// ProviderHub settings, DocumentService, and IStorageGate with portable contracts.

public enum StorageGateState
{
    Open = 0,
    Degraded = 1,
    Paused = 2
}

public sealed record StorageGateDecision(
    bool Allowed,
    StorageGateState State,
    string? ReasonCode = null,
    string? Message = null);

/// <summary>
/// Port 1a: Storage health gate (mirrors desktop Host R-26/R-27 IStorageGate without Longe.LocalStorage).
/// </summary>
public interface IStorageGatePort
{
    StorageGateState State { get; }
    bool IsPaused { get; }
    StorageGateDecision CheckWrite(string operation);
    bool ReportWriteFailure(Exception error, string domain);
}

/// <summary>
/// Multi-account / multi-client partition key (R-1, D-90 Q2).
/// Desktop single-user instances use <see cref="LocalDesktop"/>.
/// </summary>
public sealed record AgentPartitionKey(string TenantId, string ClientAppId, string AccountId)
{
    public static AgentPartitionKey LocalDesktop(string identity = "desktop") =>
        new("local-desktop", "desktop-workbench", identity);
}

/// <summary>
/// Hash-chained session journal entry enforcing monotonic seq and tamper detection (R-2).
/// </summary>
public sealed record AgentSessionEntry(
    long Seq,
    DateTimeOffset Timestamp,
    string Kind,
    string PayloadJson,
    string PrevHash,
    string EntryHash,
    string? RequestId = null,
    string? RequestFingerprint = null,
    string? TaskId = null);

public sealed record AgentSessionDraft(
    long Version,
    string Text,
    IReadOnlyList<string> AttachmentIds);

public sealed record AgentSessionSnapshot(
    string SessionId,
    AgentPartitionKey OriginPartition,
    long Seq,
    string HeadHash,
    long Revision,
    SensitivityLevel SensitivityWatermark,
    bool Archived,
    bool ReadOnly,
    AgentSessionDraft Draft,
    IReadOnlyList<AgentSessionEntry> Entries,
    string? ParentSessionId = null,
    long? ForkedThroughSeq = null);

public sealed record IdempotentRequestReceipt(
    string RequestId,
    string RequestFingerprint,
    string TaskId,
    long AcceptedSeq,
    string Status,
    string? ResultJson = null);

public sealed record SessionAppendResult(
    bool Committed,
    bool OptimisticConcurrencyConflict,
    AgentSessionEntry? Entry,
    long CurrentSeq,
    string CurrentHeadHash,
    long CurrentRevision,
    string? FailureCode = null);

/// <summary>
/// Canonical hash-chain computation shared by session store implementations (R-2).
/// </summary>
public static class SessionHashChain
{
    public const string GenesisHash = "";

    public static string ComputeEntryHash(
        string sessionId,
        long seq,
        string prevHash,
        string kind,
        string payloadJson,
        string? requestId = null,
        string? taskId = null) =>
        CoreDigest.ObjectSha256(new
        {
            v = 1,
            sessionId,
            seq,
            prevHash,
            kind,
            payloadJson,
            requestId,
            taskId
        });

    public static void VerifyChain(string sessionId, IReadOnlyList<AgentSessionEntry> entries)
    {
        var prev = GenesisHash;
        long expectedSeq = 1;
        foreach (var entry in entries)
        {
            if (entry.Seq != expectedSeq)
                throw new AgentCoreException("HISTORY_BROKEN", $"Non-monotonic seq at {entry.Seq}; expected {expectedSeq}.");
            if (!string.Equals(entry.PrevHash, prev, StringComparison.Ordinal))
                throw new AgentCoreException("HISTORY_BROKEN", $"Hash chain broken at seq {entry.Seq}.");
            var expectedHash = ComputeEntryHash(sessionId, entry.Seq, prev, entry.Kind, entry.PayloadJson, entry.RequestId, entry.TaskId);
            if (!string.Equals(entry.EntryHash, expectedHash, StringComparison.Ordinal))
                throw new AgentCoreException("HISTORY_BROKEN", $"Entry hash mismatch at seq {entry.Seq}.");
            prev = entry.EntryHash;
            expectedSeq++;
        }
    }
}

/// <summary>
/// Port 1b: Session journal & snapshot persistence with monotonic seq, hash-chain integrity,
/// idempotent requestId lookup/commit, optimistic concurrency revision, drafts, and forks (R-1, R-2, R-7).
/// </summary>
public interface IAgentSessionStore
{
    Task<AgentSessionSnapshot> CreateSessionAsync(
        AgentPartitionKey partition,
        string sessionId,
        CancellationToken ct = default);

    Task<AgentSessionSnapshot?> GetSnapshotAsync(
        AgentPartitionKey partition,
        string sessionId,
        long afterSeq = 0,
        CancellationToken ct = default);

    Task<IReadOnlyList<AgentSessionSnapshot>> ListSessionsAsync(
        AgentPartitionKey partition,
        CancellationToken ct = default);

    Task<SessionAppendResult> AppendEntryAsync(
        AgentPartitionKey partition,
        string sessionId,
        long expectedRevision,
        string kind,
        string payloadJson,
        string? requestId = null,
        string? requestFingerprint = null,
        string? taskId = null,
        SensitivityLevel? raiseWatermark = null,
        CancellationToken ct = default);

    Task<IdempotentRequestReceipt?> LookupRequestAsync(
        AgentPartitionKey partition,
        string sessionId,
        string requestId,
        CancellationToken ct = default);

    Task<IdempotentRequestReceipt> CommitRequestReceiptAsync(
        AgentPartitionKey partition,
        string sessionId,
        IdempotentRequestReceipt receipt,
        CancellationToken ct = default);

    Task<AgentSessionDraft> SaveDraftAsync(
        AgentPartitionKey partition,
        string sessionId,
        long expectedDraftVersion,
        string text,
        IReadOnlyList<string>? attachmentIds = null,
        CancellationToken ct = default);

    Task<AgentSessionSnapshot> ForkSessionAsync(
        AgentPartitionKey partition,
        string sourceSessionId,
        string targetSessionId,
        long throughSeq,
        CancellationToken ct = default);

    Task VerifyHashChainAsync(
        AgentPartitionKey partition,
        string sessionId,
        CancellationToken ct = default);
}

public sealed record StoredArtifactMeta(
    string ArtifactId,
    string SessionId,
    string MediaType,
    string Sha256,
    long ByteLength,
    bool Erased,
    SensitivityLevel Sensitivity = SensitivityLevel.Internal,
    string? Name = null);

public sealed record StoredArtifactContent(
    StoredArtifactMeta Meta,
    byte[] Bytes);

/// <summary>
/// Port 1c: Scoped attachment & tool-output artifact storage with explicit erasure (R-1, R-7).
/// </summary>
public interface IAgentArtifactStore
{
    Task<StoredArtifactMeta> PutAsync(
        AgentPartitionKey partition,
        string sessionId,
        string artifactId,
        string mediaType,
        ReadOnlyMemory<byte> content,
        SensitivityLevel sensitivity = SensitivityLevel.Internal,
        string? name = null,
        CancellationToken ct = default);

    Task<StoredArtifactContent?> ReadAsync(
        AgentPartitionKey partition,
        string sessionId,
        string artifactId,
        CancellationToken ct = default);

    Task<bool> EraseAsync(
        AgentPartitionKey partition,
        string sessionId,
        string artifactId,
        CancellationToken ct = default);
}

public sealed record ProviderConfigRecord(
    string ProviderId,
    string DisplayName,
    string Protocol,
    string BaseUrl,
    EgressTrustLevel EgressTrust,
    bool Enabled,
    IReadOnlyDictionary<string, string>? Headers = null);

public sealed record ModelAliasSource(
    string ProviderId,
    string ModelId,
    EgressTrustLevel EgressTrust,
    int EffectiveMaxInputBytes,
    int ReserveOutputBytes = 4096,
    bool Enabled = true);

/// <summary>
/// Logical model alias whose effective egress trust is computed strictly as the minimum across
/// all backing sources (R-7) and whose fixed-header publish window uses the minimum input budget (R-5).
/// </summary>
public sealed record LogicalModelAlias(
    string AliasId,
    string DisplayName,
    IReadOnlyList<ModelAliasSource> Sources)
{
    public EgressTrustLevel EffectiveEgressTrust =>
        Sources.Count == 0 ? EgressTrustLevel.ExternalByok : Sources.Min(s => s.EgressTrust);

    public SensitivityLevel EffectiveMaxSensitivity =>
        SensitivityPolicy.MaxAllowedSensitivityFor(EffectiveEgressTrust);

    public int MinEffectiveMaxInputBytes =>
        Sources.Count == 0 ? 0 : Sources.Min(s => s.EffectiveMaxInputBytes);
}

public sealed record ProviderSettingsSnapshot(
    long Revision,
    IReadOnlyList<ProviderConfigRecord> Providers,
    IReadOnlyList<LogicalModelAlias> Aliases,
    string? DefaultAliasId = null);

/// <summary>
/// Port 1d: Provider configuration and logical model alias repository (R-4, R-7, R-8).
/// Never stores raw secret credentials; secrets live exclusively in <see cref="ISecretVaultPort"/>.
/// </summary>
public interface IAgentProviderSettingsStore
{
    Task<ProviderSettingsSnapshot> GetSettingsAsync(string tenantId, CancellationToken ct = default);

    Task<ProviderSettingsSnapshot> SaveSettingsAsync(
        string tenantId,
        long expectedRevision,
        ProviderSettingsSnapshot next,
        CancellationToken ct = default);
}

public sealed record DocumentContent(
    string TargetId,
    string Content,
    string VersionToken,
    string Sha256);

/// <summary>
/// Port 1e: Optional controlled document store contract.
/// Implemented on Desktop Host; null/disabled on Longe Worker Phase 1 (D-88).
/// </summary>
public interface IAgentDocumentStore
{
    Task<DocumentContent?> ReadDocumentAsync(
        AgentPartitionKey partition,
        string targetId,
        CancellationToken ct = default);

    Task<DocumentContent> PublishDocumentAsync(
        AgentPartitionKey partition,
        string targetId,
        string expectedVersionToken,
        string content,
        string idempotencyKey,
        CancellationToken ct = default);
}

/// <summary>
/// Port 1 aggregate: Storage & Gate Port injected into <see cref="CoreAgentEngine"/>.
/// </summary>
public interface IAgentStoragePort
{
    IStorageGatePort Gate { get; }
    IAgentSessionStore Sessions { get; }
    IAgentArtifactStore Artifacts { get; }
    IAgentProviderSettingsStore ProviderSettings { get; }
    IAgentDocumentStore? Documents { get; }
}
