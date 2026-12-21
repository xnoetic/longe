using Longe.Agent.Core.Ports;
using Longe.Worker.Policy;

namespace Longe.Worker.Storage;

// D-20, D-88, D-90, R-1..R-10.
// Canonical persistence records shared by SQLite (zero-container local verification) and PostgreSQL adapter.

public enum WorkerDatabaseProvider
{
    Sqlite = 0,
    PostgreSql = 1
}

public sealed class WorkerStorageOptions
{
    public WorkerDatabaseProvider Provider { get; set; } = WorkerDatabaseProvider.Sqlite;
    public string SqliteDbPath { get; set; } = Path.Combine(Path.GetTempPath(), "longe-worker.db");
    public string? ConnectionString { get; set; }
}

public sealed record TenantRecord(
    string TenantId,
    bool CrossClientSessionRead,
    long ConfigRevision,
    DateTimeOffset UpdatedAtUtc,
    bool PersonalMcpEnabled = false);

public sealed record AccountRecord(
    string TenantId,
    string AccountId,
    WorkerAccountStatus Status,
    long AuthGeneration,
    bool AutoSaveMemory,
    DateTimeOffset UpdatedAtUtc,
    bool DataRetained = true);

public sealed record WorkerSessionRecord(
    string SessionId,
    string TenantId,
    string OriginClientAppId,
    string AccountId,
    string ProfileId,
    string Title,
    SensitivityLevel WatermarkLevel,
    bool Incognito,
    long Revision,
    bool Archived,
    string DraftText,
    long DraftVersion,
    IReadOnlyList<string> DraftAttachmentIds,
    string? ParentSessionId,
    long? ForkedThroughSeq,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record WorkerSessionEntryRecord(
    string SessionId,
    long Seq,
    string Role,
    string Kind,
    string Content,
    string PayloadJson,
    string? RequestId,
    string? RequestFingerprint,
    string? TaskId,
    string PrevHash,
    string EntryHash,
    string? MetadataJson,
    DateTimeOffset CreatedAtUtc);

public sealed record WorkerRequestReceiptRecord(
    string SessionId,
    string RequestId,
    string Fingerprint,
    string TaskId,
    long AcceptedSeq,
    string Status,
    string? ResultJson,
    DateTimeOffset CreatedAtUtc);

public sealed record WorkerAttachmentRecord(
    string AttachmentId,
    string SessionId,
    string TenantId,
    string OriginClientAppId,
    string AccountId,
    string FileName,
    string ContentType,
    byte[] ContentBytes,
    string Sha256,
    SensitivityLevel SensitivityLevel,
    bool Erased,
    DateTimeOffset CreatedAtUtc);

public sealed record WorkerMemoryRecord(
    string MemoryId,
    string TenantId,
    string ClientAppId,
    string AccountId,
    string Content,
    string? SourceSessionId,
    long? SourceSeq,
    SensitivityLevel SensitivityLevel,
    bool AutoSaved,
    bool Undone,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record WorkerDecisionRecord(
    string DecisionId,
    string SessionId,
    string TenantId,
    string OriginClientAppId,
    string AccountId,
    string ToolName,
    string TargetRef,
    string? ExpectedVersion,
    string PayloadJson,
    string PayloadSha256,
    string IdempotencyKey,
    string Status,
    DateTimeOffset CreatedAtUtc,
    long AuthGeneration = 1,
    string? LateResultJson = null,
    DateTimeOffset? UpdatedAtUtc = null);

public sealed record WorkerAuditLogRecord(
    string AuditId,
    string TenantId,
    string ActorKind,
    string ActorId,
    string Action,
    string TargetRef,
    string Outcome,
    string DetailsJson,
    DateTimeOffset CreatedAtUtc);

public sealed record WorkerEntryAppendResult(
    bool Committed,
    bool OptimisticConcurrencyConflict,
    WorkerSessionEntryRecord? Entry,
    long CurrentSeq,
    string CurrentHeadHash,
    long CurrentRevision,
    SensitivityLevel CurrentWatermark,
    string? FailureCode = null);

// --- PR 4 (F-3 Control Plane & F-4 Enterprise MCP / Lifecycle) persistence records ---

/// <summary>R-8: Envelope-encrypted secret row bound to (TenantId, AccountId, Slot) AAD.</summary>
public sealed record EncryptedSecretRecord(
    string TenantId,
    string AccountId,
    string Slot,
    byte[] WrappedDek,
    byte[] DekNonce,
    byte[] DekTag,
    byte[] Ciphertext,
    byte[] PayloadNonce,
    byte[] PayloadTag,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-4, R-6: Tenant-scoped unified skill package record.</summary>
public sealed record WorkerSkillPackageRecord(
    string TenantId,
    string SkillId,
    string Name,
    string Version,
    string Description,
    SkillTriggerMode TriggerMode,
    string Content,
    string ContentSha256,
    int ByteLength,
    bool Enabled,
    long Revision,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-4, R-6: Immutable tenant skill catalog revision snapshot.</summary>
public sealed record WorkerSkillCatalogRevisionRecord(
    string TenantId,
    long Revision,
    string Digest,
    string SnapshotJson,
    DateTimeOffset CreatedAtUtc);

/// <summary>R-4, R-5: Tenant-scoped Agent Profile holding Layer 1 prompt, white-label vars, always-on skills, aliases, and tools.</summary>
public sealed record WorkerAgentProfileRecord(
    string TenantId,
    string ProfileId,
    long CurrentRevision,
    string Layer1Prompt,
    IReadOnlyDictionary<string, string> WhiteLabelVariables,
    IReadOnlyList<string> AlwaysOnSkillIds,
    IReadOnlyList<string> AllowedModelAliases,
    IReadOnlyList<string> EnabledToolNames,
    string ContentDigest,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-4, R-5: Immutable historical Agent Profile revision.</summary>
public sealed record WorkerProfileRevisionRecord(
    string TenantId,
    string ProfileId,
    long Revision,
    string Layer1Prompt,
    IReadOnlyDictionary<string, string> WhiteLabelVariables,
    IReadOnlyList<string> AlwaysOnSkillIds,
    IReadOnlyList<string> AllowedModelAliases,
    IReadOnlyList<string> EnabledToolNames,
    string ContentDigest,
    DateTimeOffset CreatedAtUtc);

/// <summary>R-7, R-8: Tenant model provider metadata (credentials live strictly in blind secret vault).</summary>
public sealed record WorkerModelProviderRecord(
    string TenantId,
    string ProviderId,
    string TemplateId,
    string DisplayName,
    string EndpointUrl,
    string SecretSlot,
    bool Enabled,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-7: Concrete upstream model source carrying per-actual-source egress trust level and input window.</summary>
public sealed record WorkerModelSourceRecord(
    string TenantId,
    string SourceId,
    string ProviderId,
    string ModelName,
    EgressTrustLevel EgressTrustLevel,
    int EffectiveMaxInputBytes,
    int Priority,
    bool Enabled,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-7: Logical model alias pointing to ordered source IDs; effective trust is always computed dynamically.</summary>
public sealed record WorkerModelAliasRecord(
    string TenantId,
    string AliasId,
    string DisplayName,
    IReadOnlyList<string> SourceIds,
    bool Enabled,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-2, R-7, R-8, S-10: Tenant-registered enterprise controlled MCP tool descriptor.</summary>
public sealed record WorkerEnterpriseMcpToolRecord(
    string TenantId,
    string ToolName,
    string EndpointUrl,
    string Description,
    bool IsWrite,
    SensitivityLevel DefaultSensitivity,
    bool RequiresExpectedVersion,
    bool NoVersionApplicable,
    bool RequiresIdempotencyKey,
    bool Enabled,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-9, A-13a: Summary of purged account resources during permanent offboard.</summary>
public sealed record AccountPurgeSummary(
    int DeletedSessions,
    int DeletedMemories,
    int DeletedSecrets);
