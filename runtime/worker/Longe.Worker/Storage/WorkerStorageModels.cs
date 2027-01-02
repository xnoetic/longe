using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;
using Longe.Worker.Policy;
using Longe.Worker.Routines;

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

/// <summary>R-9 §2: One atomic lifecycle step, before and after.</summary>
public sealed record WorkerAccountTransition(AccountRecord Previous, AccountRecord Current);

public enum AccountProvisionOutcome
{
    Created = 0,
    Updated = 1,
    RefusedOffboarded = 2
}

public sealed record AccountProvisionResult(AccountProvisionOutcome Outcome, AccountRecord Account);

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
    DateTimeOffset UpdatedAtUtc,
    bool AgUiReadOnly = false);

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

/// <summary>M17 (#402, R-17): Durable single-consumption state for an AG-UI / Worker `ask_user` interview interrupt.</summary>
public sealed record WorkerAgUiInterruptRecord(
    string SessionId,
    string InterruptId,
    string SourceTaskId,
    string Question,
    IReadOnlyList<string> Options,
    bool MultiSelect,
    bool AllowFreeText,
    string Status,
    string? ResumeRunId,
    string? ResumeFingerprint,
    string? InternalRequestId,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>R-15/R-17: the turn commit also publishes a question or claims one under the same session lock.</summary>
public sealed record WorkerAgUiTransition(
    WorkerPrincipal? Owner = null,
    WorkerAgUiInterruptRecord? Publish = null,
    string? AnswerTo = null);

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
    DateTimeOffset UpdatedAtUtc,
    MemoryCategory Category = MemoryCategory.Context,
    bool Pinned = false,
    int PinOrder = 0,
    string TimeZoneId = "UTC",
    string? OriginAnchorsJson = null,
    MemoryLifecycleStatus Status = MemoryLifecycleStatus.Active,
    string? SupersededBy = null,
    string? ConsolidationBatchId = null,
    DateTimeOffset? ArchivedAtUtc = null);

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
    DateTimeOffset? UpdatedAtUtc = null)
{
    // R-14. Never accept this boundary from the owner, the model or the tool.
    // Legacy pending cards have no proof that screening was disabled.
    internal bool ScreenToolReply { get; init; } = true;
}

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

/// <summary>R-3: Entry kinds that open a turn, and which of them hold the user's own words.</summary>
public static class WorkerEntryKinds
{
    public const string TurnAccepted = "turn_accepted";

    /// <summary>Selected `ask_user` options. The model wrote their text, so they never prove what the user said.</summary>
    public const string InterviewAnswer = "interview_answer";

    /// <summary>Free text the user typed into an `ask_user` card.</summary>
    public const string InterviewFreeText = "interview_free_text";

    /// <summary>What the 六辔 kernel computed from the table in the user's message (R-13).</summary>
    public const string LiupeiResult = "liupei_result";

    public static bool IsTypedByUser(string kind) => kind is TurnAccepted or InterviewFreeText;

    public static bool OpensTurn(string kind) => kind is TurnAccepted or InterviewAnswer;
}

/// <summary>One entry to append; sequence, hash and time are assigned when it is committed.</summary>
public sealed record WorkerEntryDraft(
    string Role,
    string Kind,
    string Content,
    string PayloadJson,
    string? RequestId = null,
    string? RequestFingerprint = null,
    string? TaskId = null,
    string? MetadataJson = null)
{
    // Admission-only. Never serialized, persisted, or inherited by a later turn.
    internal bool SecretWarningConfirmed { get; init; }
}

/// <summary>R-2 §1: Result of appending entries together with their turn receipt.</summary>
public sealed record WorkerTurnCommitResult(
    bool Committed,
    IReadOnlyList<WorkerSessionEntryRecord> Entries,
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

/// <summary>
/// R-4, R-5: Tenant-scoped Agent Profile holding Layer 1 prompt, white-label vars, always-on skills, aliases, and tools.
/// For <see cref="EnabledToolNames"/> and <see cref="AlwaysOnSkillIds"/>, null means "unrestricted" and exists only on the
/// implicit `default` profile of a tenant that has published nothing. A published list is taken literally: [] means none.
/// </summary>
public sealed record WorkerAgentProfileRecord(
    string TenantId,
    string ProfileId,
    long CurrentRevision,
    string Layer1Prompt,
    IReadOnlyDictionary<string, string> WhiteLabelVariables,
    IReadOnlyList<string>? AlwaysOnSkillIds,
    IReadOnlyList<string> AllowedModelAliases,
    IReadOnlyList<string>? EnabledToolNames,
    string ContentDigest,
    DateTimeOffset UpdatedAtUtc,
    PhishingDefenseMode PhishingDefenseMode = PhishingDefenseMode.Off,
    bool ExternalZeroPermission = false)
{
    /// <summary>R-4 §2: The one place that decides whether this profile lets a session use a tool.</summary>
    public bool AllowsTool(string toolName) =>
        EnabledToolNames is null || EnabledToolNames.Contains(toolName, StringComparer.Ordinal);

    /// <summary>R-5, R-6: The one place that decides whether a resident skill belongs to this profile.</summary>
    public bool BindsResidentSkill(string skillId) =>
        AlwaysOnSkillIds is null || AlwaysOnSkillIds.Contains(skillId, StringComparer.Ordinal);

    /// <summary>R-14 §1: External/zero-permission profiles always enforce Block fail-closed.</summary>
    public PhishingDefenseMode EffectivePhishingDefenseMode =>
        CredentialPhishingScreener.EffectiveMode(PhishingDefenseMode, ExternalZeroPermission);
}

/// <summary>R-4, R-5, R-14: Immutable historical Agent Profile revision.</summary>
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
    DateTimeOffset CreatedAtUtc,
    PhishingDefenseMode PhishingDefenseMode = PhishingDefenseMode.Off,
    bool ExternalZeroPermission = false);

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
    DateTimeOffset UpdatedAtUtc,
    string? InputSchemaJson = null);

/// <summary>R-9, A-13a, A-13b, M11 R-7 §3: Summary of purged account resources during permanent offboard.</summary>
public sealed record AccountPurgeSummary(
    int DeletedSessions,
    int DeletedMemories,
    int DeletedSecrets,
    int DeletedRoutines = 0,
    int DeletedPersonalMcpServers = 0,
    int DeletedPersonalByokModels = 0,
    int DeletedCandidates = 0,
    int DeletedVectors = 0);

// --- PR 5 (F-5 Phase 2: Scheduled Routines, Personal MCP Governance, Optional BYOK, Embed Auth) ---

/// <summary>F-5, R-11, S-12, A-15, A-16: Server-side scheduled personal routine definition.</summary>
public sealed record WorkerRoutineRecord(
    string RoutineId,
    string TenantId,
    string ClientAppId,
    string AccountId,
    string? TargetSessionId,
    string Name,
    string PromptText,
    string? PrecheckToolName,
    int CronOrIntervalSeconds,
    string Timezone,
    int FreshnessWindowSeconds,
    int JitterSeconds,
    string Status,
    int ConsecutiveFailures,
    DateTimeOffset? NextSlotUtc,
    DateTimeOffset? LastSlotUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    RoutineSchedule? Schedule)
{
    /// <summary>A-16: latest run, filled only when listing the owner's routines.</summary>
    public WorkerRoutineRunRecord? LastRun { get; init; }

    /// <summary>R-2 §3, R-11: the card of a draft waiting for confirmation, filled only when listing the owner's routines.</summary>
    public RoutineConfirmationCardView? ConfirmationCard { get; init; }
}

/// <summary>R-11: outcome of atomically re-checking the tenant limits while activating a routine.</summary>
public enum RoutineActivationResult { Activated, StateChanged, MaxActiveExceeded, IntervalTooShort }

/// <summary>R-11: how a finished slot changes the consecutive-failure counter.</summary>
public enum RoutineFailureEffect { Unchanged, Reset, Increment }

/// <summary>F-5, R-11, S-12, A-15, A-16: Idempotent per-(routineId, slotTimeUtc) execution record.</summary>
public sealed record WorkerRoutineRunRecord(
    string RunId,
    string RoutineId,
    DateTimeOffset SlotTimeUtc,
    string Status,
    int ModelCalls,
    int EnterpriseReads,
    string Detail,
    DateTimeOffset CreatedAtUtc,
    string? UserNotice = null);

/// <summary>F-5, R-11, S-12: Tenant-level scheduled routine governance policy.</summary>
public sealed record TenantRoutinePolicyRecord(
    string TenantId,
    int MaxActivePerAccount,
    int MinIntervalSeconds,
    int MaxConsecutiveFailures,
    int MaxConcurrentRuns,
    string Timezone,
    DateTimeOffset UpdatedAtUtc);

/// <summary>F-5, R-12, D-90 Q5 A, S-13, A-17: Employee self-service remote personal MCP server record.</summary>
public sealed record PersonalMcpServerRecord(
    string ServerId,
    string TenantId,
    string AccountId,
    string Name,
    string Transport,
    string EndpointUrl,
    string SecretSlot,
    bool Enabled,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>F-5, R-12, D-90 Q5 A, S-13, A-17: Admin-approved private CIDR exception scoped to (domain, port, cidr).</summary>
public sealed record PersonalMcpExceptionRecord(
    string ExceptionId,
    string TenantId,
    string Domain,
    int Port,
    string AllowedCidr,
    DateTimeOffset CreatedAtUtc);

/// <summary>F-5, R-12, S-13, A-17: Tenant-level optional employee BYOK policy.</summary>
public sealed record TenantByokPolicyRecord(
    string TenantId,
    bool Enabled,
    int MaxRequestsPerMinutePerAccount,
    DateTimeOffset UpdatedAtUtc);

/// <summary>F-5, R-12, S-13, A-17: Employee-owned BYOK model registration (permanently pinned to Public egress).</summary>
public sealed record PersonalByokModelRecord(
    string KeyId,
    string TenantId,
    string AccountId,
    string ProviderTemplate,
    string ModelName,
    string SecretSlot,
    bool Enabled,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>F-5, S-14, A-18: Whitelisted cross-site embed host origin for a tenant.</summary>
public sealed record TenantEmbedOriginRecord(
    string TenantId,
    string Origin,
    DateTimeOffset CreatedAtUtc);

/// <summary>F-5, R-11, A-15, A-16: Result of atomic slot reservation keyed by UNIQUE(routine_id, slot_time_utc).</summary>
public sealed record RoutineSlotClaimResult(
    bool Acquired,
    bool AlreadyTerminal,
    WorkerRoutineRunRecord? ExistingRun,
    WorkerRoutineRunRecord? ClaimedRun);
