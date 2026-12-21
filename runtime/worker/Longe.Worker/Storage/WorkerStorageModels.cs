using Longe.Agent.Core.Ports;

namespace Longe.Worker.Storage;

// D-20, D-88, D-90, R-1, R-2, R-3, R-7, R-9, R-10.
// Canonical persistence records shared by SQLite (zero-container local verification) and PostgreSQL adapter.

public enum WorkerDatabaseProvider
{
    Sqlite = 0,
    PostgreSql = 1
}

public enum WorkerAccountStatus
{
    Active = 0,
    Suspended = 1,
    Offboarded = 2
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
    DateTimeOffset UpdatedAtUtc);

public sealed record AccountRecord(
    string TenantId,
    string AccountId,
    WorkerAccountStatus Status,
    long AuthGeneration,
    bool AutoSaveMemory,
    DateTimeOffset UpdatedAtUtc);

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
    DateTimeOffset CreatedAtUtc);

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
