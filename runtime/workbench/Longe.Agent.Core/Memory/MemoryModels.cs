using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11, D-102 (1A, 2A, 3A), Memory R-1..R-8, #210.
// Shared domain models for the unified memory kernel used by both desktop Longe.Agent
// and server Longe.Worker. Strictly zero dependency on Longe.LocalStorage or database drivers.

/// <summary>Host runtime sharing the unified memory kernel (D-102 1A).</summary>
public enum MemoryHostKind
{
    Desktop = 0,
    Server = 1
}

/// <summary>Memory scope within a host partition (R-1 §2).</summary>
public enum MemoryScopeKind
{
    Global = 0,
    Project = 1
}

/// <summary>Closed four-category classification governing pinning and time decay (R-3 §1, T-3).</summary>
public enum MemoryCategory
{
    Preference = 0,
    Context = 1,
    Lesson = 2,
    Status = 3
}

/// <summary>Closed lifecycle state machine for memory entries (R-2 §3, R-7 §3).</summary>
public enum MemoryLifecycleStatus
{
    PendingCandidate = 0,
    Active = 1,
    ArchivedSuperseded = 2
}

/// <summary>Memory operations subject to partition &amp; scope isolation (R-1).</summary>
public enum MemoryOp
{
    Read = 0,
    Write = 1,
    Propose = 2,
    Promote = 3,
    Consolidate = 4,
    ArchiveSearch = 5
}

/// <summary>Actor attempting to promote a PendingCandidate to Active (R-2 §3).</summary>
public enum MemoryPromoteActor
{
    UserExplicit = 0,
    ModelTool = 1,
    RoutineJob = 2,
    Consolidator = 3
}

/// <summary>Source provenance classification for Track 1 direct-save verification (R-2 §1).</summary>
public enum MemoryWriteSourceKind
{
    UserTyped = 0,
    ToolOutput = 1,
    ExternalMcp = 2,
    AssistantReply = 3,
    InterviewOption = 4,
    Attachment = 5
}

/// <summary>Provenance origin kind attached to Track 2 pending candidates for UI warnings (R-2 §2, #211).</summary>
public enum MemorySourceOriginKind
{
    UserMultiTurn = 0,
    ToolOrExternal = 1,
    Mixed = 2
}

/// <summary>Execution mode controlling memory injection vs cold review/cold read stripping (R-4 §4).</summary>
public enum MemoryInjectionMode
{
    NormalTurn = 0,
    DesktopColdReview = 1,
    ServerColdReview = 2,
    LiupeiColdRead = 3
}

/// <summary>Snapshot layer participating in the unified live eviction gate (R-4 §2–§3).</summary>
public enum MemorySnapshotKind
{
    Pinned = 0,
    Recall = 1
}

/// <summary>
/// Hard isolation partition across server (TenantId, ClientAppId, AccountId) and desktop
/// (LocalProfile, Global | Project(ProjectIdentity)) hosts (R-1, T-2).
/// </summary>
public sealed record MemoryPartition(
    MemoryHostKind HostKind,
    string TenantId,
    string ClientAppId,
    string AccountId,
    MemoryScopeKind ScopeKind = MemoryScopeKind.Global,
    string ScopeId = "")
{
    public const string DesktopTenantId = "local-desktop";
    public const string DesktopClientAppId = "desktop-workbench";

    public static MemoryPartition ForServer(string tenantId, string clientAppId, string accountId) =>
        new(MemoryHostKind.Server, tenantId, clientAppId, accountId, MemoryScopeKind.Global, string.Empty);

    public static MemoryPartition ForDesktopGlobal(string localProfileId) =>
        new(MemoryHostKind.Desktop, DesktopTenantId, DesktopClientAppId, localProfileId, MemoryScopeKind.Global, string.Empty);

    public static MemoryPartition ForDesktopProject(string localProfileId, string projectIdentity)
    {
        if (string.IsNullOrWhiteSpace(projectIdentity))
            throw new ArgumentException("Desktop project partition requires a non-empty R-12 projectIdentity.", nameof(projectIdentity));
        return new(MemoryHostKind.Desktop, DesktopTenantId, DesktopClientAppId, localProfileId, MemoryScopeKind.Project, projectIdentity.Trim());
    }

    public bool HasSameOwnerPartition(MemoryPartition other) =>
        HostKind == other.HostKind &&
        string.Equals(TenantId, other.TenantId, StringComparison.Ordinal) &&
        string.Equals(ClientAppId, other.ClientAppId, StringComparison.Ordinal) &&
        string.Equals(AccountId, other.AccountId, StringComparison.Ordinal);

    public bool HasExactScopeMatch(MemoryPartition other) =>
        ScopeKind == other.ScopeKind &&
        string.Equals(NormalizedScopeId, other.NormalizedScopeId, StringComparison.Ordinal);

    public string NormalizedScopeId => ScopeKind == MemoryScopeKind.Project ? (ScopeId ?? string.Empty).Trim() : string.Empty;
}

/// <summary>Single resolved relative time phrase anchored to an absolute calendar date (R-3 §2, T-4).</summary>
public sealed record OriginAnchorEntry(
    string Phrase,
    string ResolvedDate);

/// <summary>Deterministic time-anchor metadata stored alongside raw content without mutating content (R-3 §2).</summary>
public sealed record OriginAnchorMetadata(
    string BaseDate,
    string TimeZoneId,
    IReadOnlyList<OriginAnchorEntry> Anchors)
{
    public string ToJson() => JsonSerializer.Serialize(this, AgentCoreJsonContext.Stored.OriginAnchorMetadata);

    public static OriginAnchorMetadata? TryParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize(json, AgentCoreJsonContext.Stored.OriginAnchorMetadata);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Canonical persistent memory record shared across desktop SQLite and server SQLite/PostgreSQL stores (§8.1).
/// </summary>
public sealed record MemoryRecord(
    string MemoryId,
    string TenantId,
    string ClientAppId,
    string AccountId,
    MemoryScopeKind ScopeKind,
    string ScopeId,
    MemoryCategory Category,
    string Content,
    string ContentSha256,
    bool Pinned,
    int PinOrder,
    string? SourceSessionId,
    long? SourceSeq,
    SensitivityLevel SensitivityLevel,
    bool AutoSaved,
    string TimeZoneId,
    string? OriginAnchorsJson,
    MemoryLifecycleStatus Status,
    string? SupersededBy,
    string? ConsolidationBatchId,
    DateTimeOffset? ArchivedAtUtc,
    string TokensText,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    public MemoryPartition ToPartition(MemoryHostKind hostKind) =>
        new(hostKind, TenantId, ClientAppId, AccountId, ScopeKind, ScopeKind == MemoryScopeKind.Project ? ScopeId : string.Empty);

    public MemorySnapshotRef ToSnapshotRef() =>
        new(MemoryId, UpdatedAtUtc, ContentSha256, SensitivityLevel);
}

/// <summary>
/// Track 2 pending candidate record stored in `memory_candidates`; strictly excluded from recall until
/// explicitly promoted by the user (R-2 §2–§3, T-6).
/// </summary>
public sealed record MemoryCandidateRecord(
    string CandidateId,
    string TenantId,
    string ClientAppId,
    string AccountId,
    MemoryScopeKind ScopeKind,
    string ScopeId,
    MemoryCategory Category,
    string Content,
    string Reason,
    MemorySourceOriginKind SourceOriginKind,
    string? SourceSessionId,
    string? SourceRefsJson,
    SensitivityLevel SensitivityLevel,
    string TimeZoneId,
    string? OriginAnchorsJson,
    DateTimeOffset ProposedAtUtc)
{
    public MemoryPartition ToPartition(MemoryHostKind hostKind) =>
        new(hostKind, TenantId, ClientAppId, AccountId, ScopeKind, ScopeKind == MemoryScopeKind.Project ? ScopeId : string.Empty);

    /// <summary>R-2 §2: True whenever candidate provenance involves external/tool/web/attachment output.</summary>
    public bool RequiresExternalOriginWarning =>
        SourceOriginKind is MemorySourceOriginKind.ToolOrExternal or MemorySourceOriginKind.Mixed;
}

/// <summary>
/// Optional semantic vector record version-isolated by (EmbeddingProvider, EmbeddingModelId, VectorDim) (R-5 §2).
/// </summary>
public sealed record MemoryVectorRecord(
    string MemoryId,
    string EmbeddingProvider,
    string EmbeddingModelId,
    int VectorDim,
    float[] Vector,
    string ContentSha256,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Reference-only snapshot entry persisted inside the session hash chain (`pinned_memory_snapshot` and
/// `memory_recall_snapshot`). NEVER stores memory prose or rendered text (R-4 §2, #212).
/// </summary>
public sealed record MemorySnapshotRef(
    string MemoryId,
    DateTimeOffset UpdatedAtUtc,
    string ContentSha256,
    SensitivityLevel SensitivityLevel,
    string? RenderSha256 = null);

/// <summary>Structured cluster member checked by `MemoryPolicyDecisions.CanConsolidateCluster` (R-7 §1–§2).</summary>
public sealed record ConsolidationClusterMember(
    MemoryPartition Partition,
    MemoryLifecycleStatus Status,
    bool Pinned,
    SensitivityLevel Level);

/// <summary>Partition-tagged entry matching `Formal.MemoryPolicy.TaggedMemoryEntry` for purge proofs (R-7 §3, D-107).</summary>
public sealed record TaggedMemoryEntry(
    string Id,
    string TenantId,
    string AccountId,
    string? SupersededBy = null);

/// <summary>Four-table model matching `Formal.MemoryPolicy.PartitionedMemoryTables` (R-7 §3, D-107).</summary>
public sealed record PartitionedMemoryTables(
    IReadOnlyList<TaggedMemoryEntry> Active,
    IReadOnlyList<TaggedMemoryEntry> Candidates,
    IReadOnlyList<TaggedMemoryEntry> Archive,
    IReadOnlyList<TaggedMemoryEntry> Vectors);

/// <summary>
/// Live verification input matching `Formal.MemoryPolicy.SnapshotReplayCheck` 1:1 (R-4 §3).
/// </summary>
public sealed record MemorySnapshotReplayCheck(
    MemorySnapshotKind Kind,
    bool Incognito,
    bool PartitionAllowed,
    bool ExistsLive,
    MemoryLifecycleStatus LiveStatus,
    bool LivePinned,
    bool HashMatches,
    SensitivityLevel LiveLevel,
    SensitivityLevel TargetModelMaxLevel);

/// <summary>
/// Deterministic content normalization and SHA-256 helpers shared by provenance verification,
/// snapshot consistency checking, and vector staleness detection (R-2, R-4, R-5).
/// </summary>
public static class MemoryContentDigest
{
    /// <summary>
    /// Collapses runs of whitespace into a single ASCII space and trims both ends (whitespace-only normalization).
    /// </summary>
    public static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Computes deterministic SHA-256 hex digest over whitespace-normalized memory content.
    /// </summary>
    public static string ComputeSha256(string? content) =>
        CoreDigest.Sha256Hex(NormalizeWhitespace(content));
}
