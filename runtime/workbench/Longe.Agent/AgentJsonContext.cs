using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Longe.Agent;

// Digest payloads (exact property names and declaration order preserve SHA-256 determinism).
// M9. These type names never reach the wire. The fields retain the original order,
// spelling, optional defaults and enum representation used by existing receipts.
internal sealed record M9InitialCatalog(long AppGeneration, string PackageId, int Seq);
internal sealed record M9ActiveCapability(string CapabilityId, string Version, string ContentDigest, string Scope);
internal sealed record M9Catalog(long AppGeneration, string PackageId, int Seq, M9ActiveCapability[] Active);
internal sealed record M9Graph(CapabilityGraphNode[] Nodes, CapabilityGraphEdge[] Edges);
internal sealed record M9ReservationArgs(string RunId, string Role, string ProviderId, string ModelId,
    string Conversation, int EstimatedInput, int ReservedOutput);
internal sealed record M9Role(string SubjectId, string[] Roles);
internal sealed record M9Charter(string CharterId, string Version, M9Role[] Assignments, string[] AllowedResources,
    string ApproverSubjectId, int MaxRequests, long MaxTokens, string CandidateDigest, string PolicyDigest, string FixtureDigest,
    DateTimeOffset ExpiresAt, bool AllowsRemotePublish);
internal sealed record M9ReplayEvent(long Seq, string OperationId, string TaskId, string Kind, string OutcomeCode, string OutputDigest);
internal sealed record M9Fixture(string FixtureId, string Version, int Seed, DateTimeOffset FixedClock,
    string ExpectedSemantics, string PayloadHash);
internal sealed record M9Evidence(string BundleId, string CandidateSha, string InputDigest, string PermissionRevision,
    string Environment, string ExecutedScope, NegativeCaseResult[] NegativeCases, bool AssertionsPassed, string[] MissingEvidence,
    string OutputDigest, int ExternalRequests);
internal sealed record M9MeetingCase(int Item1, int Item2, int Item3, bool Item4, string Item5);
internal sealed record M9Observations(string SessionId, ReproFinding[] Observations);
internal sealed record M9MeetingResult(bool Reproduced, string WrongDigest, bool WrongRejected, string CandidateSha,
    bool FixedPassed, bool Recovered);
internal sealed record M9ShadowReceiptPayload(long Seq, string EntryId, string TaskId, decimal QuotedShadowCost,
    decimal EstimatedSavings, decimal ActualSpend, decimal RealRevenue, string PreviousDigest);
internal sealed class LeaseStateJson() : JsonStringEnumConverter<LeaseState>(JsonNamingPolicy.CamelCase, false);
internal sealed class FindingCategoryJson() : JsonStringEnumConverter<FindingCategory>(JsonNamingPolicy.CamelCase, false);

internal sealed record WorkspaceScopePayload(string Root, string Identity);
internal sealed record CommandBindingPayload(string Command, string Directory, string Identity);
internal sealed record FileKeyPayload(string Parent, string Name);
internal sealed record FileVersionPayload(string RootIdentity, string Parent, string Identity, string Digest, long Modified);
internal sealed record ProposalStampPayload(
    string Actor, string Identity, long Generation, string PackageHash, string EditorVersion,
    string Workspace, string Revision, string Id, string? Task, string Operation, string? TargetId,
    string Name, string RootIdentity, string Parent, string Version, string Digest, string After,
    DateTimeOffset Until);
internal sealed record CapabilityContractDigestPayload(
    string RuntimeId, string RuntimeVersion, string ProviderId, string Id, string Destination,
    bool External, string ProtocolId, string ProtocolVersion, string AdapterBuild,
    string ToolCatalogDigest, int Capacity, int Reserve, int MaxInput, bool DynamicOutputCeiling,
    CapabilityEntry Streaming, CapabilityEntry Cancellation, CapabilityEntry Resume,
    CapabilityEntry ToolCalling, CapabilityEntry ApprovalBridge, CapabilityEntry Compaction,
    CapabilityEntry ContextWindow, CapabilityEntry UsageAccounting, CapabilityEntry FilePreview,
    CapabilityEntry BackgroundExecution, CapabilityEntry Fork);
internal sealed record CapabilitySnapshotDigestPayload(
    string Identity, long Generation, string PackageHash, string ContractDigest);
internal sealed record CommandArtifactIdPayload(
    string Identity, string Session, string Step, string Command, string ContentDigest);
internal sealed record MaterialArtifactIdPayload(
    string Identity, string Session, string Revision, string SourceId, string SourceDigest, string ContentDigest);
internal sealed record ApprovalFingerprintPayload(
    int SchemaVersion, string Subject, string Identity, long Generation, string PackageHash,
    string Session, string? Task, string Step, string? ToolCallId, string? OperationId,
    string ToolId, string ToolVersion, string ToolSchemaDigest, string Action,
    string Workspace, string? RootIdentity, string? OriginalVersion, string? OriginalDigest,
    string? CandidateDigest, string PermissionRevision, string SnapshotId, string GrantId,
    DateTimeOffset Until);
internal sealed record BundledSkillDigestItem(string Id, string Version, string Digest, string[] Outputs);
internal sealed record BundledSkillDescriptorPayload(string PackageHash, BundledSkillDigestItem[] Skills);
internal sealed record SkillCatalogDigestItem(string Id, string Version, string Digest);
internal sealed record SkillCatalogDigestPayload(long Generation, string Package, SkillCatalogDigestItem[] Skills);
internal sealed record SubmissionFingerprintPayload(string Identity, Submission Input);
internal sealed record SteerFingerprintPayload(string Identity, string Kind, SteerInput Input);
internal sealed record PlanExecFingerprintPayload(
    string Id, string ExecReqId, string Decision, string? Digest, AccessMode NextMode, string Model);
internal sealed record QuestionGrantIdPayload(
    string Id, string Step, AskItem[] Questions, string Revision, DateTimeOffset Until);
internal sealed record ProjectPlanGrantIdPayload(
    string Kind, string Id, string Step, string Digest, string Revision, DateTimeOffset Until);
internal sealed record PlanApprovalGrantIdPayload(
    string Id, string Step, string Text, string Revision, DateTimeOffset Until);
internal sealed record ActionGrantIdPayload(
    string Id, string Key, ProjectAction Action, string Revision, DateTimeOffset Until);
internal sealed record CovenantGrantIdPayload(
    string Id, string Step, LiupeiCovenantView Card, string Revision, DateTimeOffset Until);
internal sealed record LiupeiRelationDigestPayload(
    string From, string To, string Effect, string Claim, string? Check, LiupeiStageExpect? Expect, string[] Quotes);
internal sealed record GoPartitionPayload(string Identity, string Folder, string Api);
internal sealed record GoConversationIdPayload(string Identity, string Store, string Session, string Provider);
internal sealed record ProviderPlacePayload(string Identity, string Folder, string Provider);
internal sealed record ContextPrefixPayload(int Version,string Wire,string[] Images);
internal sealed record ContextRoutePayload(string Selection,string RouteFingerprint,long KeyRevision);
internal sealed record UsagePlacePayload(string Identity, string Folder, string UsageAccount);

// Small wire helper records.
internal sealed record MaterialRefInfo(string MaterialId, string Name, string Purpose);
internal sealed record GraphRefInfo(string MaterialId, string Name);

// Export records (Journal.Export).
internal sealed record ExportEvent(
    long Seq, DateTimeOffset Time, string Kind, string? Task, string? Request, JobState? Phase, string? Model,
    string Text, string? Code, SourceStamp[]? Sources, Usage? Usage, DocumentFact? Document, long[]? References,
    string? Step, RequestInfo? Options, RequestTime? Timing,
    string? ProviderRequestId, string? ProviderTraceId, SkillStamp? Skill, MethodStamp? Method,
    MethodFact? Finding, RuntimeStamp? RuntimeContext, TodoItem[]? Todos, AskItem[]? Questions, AttachmentStamp[]? Attachments,
    long? Generation, CapabilityStamp? Capability, AuthorizationProvenance? Provenance,
    ArtifactRef[]? Artifacts, TurnCheckpointRecord? Checkpoint, string? Executor,
    LiupeiOptions? MethodOptions, LiupeiCaseRecord? Liupei,
    string[]? ReferencedUris, Longe.Agent.Core.Ports.SensitivityLevel? ReferenceWatermark,
    string? AnnouncedAction=null);
internal sealed record ExportProjection(
    int Version, string Owner, string Session, long Sequence, string Digest, string Status,
    string Title, string Draft, AttachmentStamp[]? DraftAttachments, string Model, string Workspace,
    string? Project, Branch? Origin, bool Pinned, bool Archived, ExportEvent[] Events);
internal sealed record ExportEntry(string Sha256, ExportProjection Snapshot);
internal sealed record ExportError(int Version, string Session, string Error);

// Typed Invoke / Browse / Describe views.
internal sealed record AvailabilityView(bool Available);
internal sealed record SeqView(long Seq);
internal sealed record CompressView(long Seq, int Before, int After, long[] References);
internal sealed record SessionSeqView(string Session, long Seq,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] long? DraftVersion = null);
internal sealed record SeqRevisionView(long Seq, string Revision);
internal sealed record SeqPhaseView(long Seq, JobState? Phase);
internal sealed record PhaseView(JobState? Phase);
internal sealed record DraftVersionView(long DraftVersion, long Seq);
internal sealed record DraftAttachmentsView(long DraftVersion, long Seq, AttachmentStamp[] Attachments,
    Dictionary<string, ImageDimensionView>? AttachmentDimensions);
internal sealed record ImageDimensionView(int Width, int Height);
internal sealed record UploadProgressView(int Received);
internal sealed record ErasedView(long Seq, string[] Erased);
internal sealed record AttachmentChunkView(string Type, long Size, string Data, long? Next);
internal sealed record CurrentFolderView(string? Root = null);
internal sealed record MaterialView(SourceStamp Source, string Text);
internal sealed record ArtifactView(ArtifactRef Reference, string Text);
internal sealed record NodView(string Agent);
internal sealed record PracticeFolderView(string Root, string[] Files, string Target);
internal sealed record PublicationView(DocumentFact Fact, string Text);
internal sealed record SearchMatchView(string Session, long? At);
internal sealed record SearchResultsView(SearchMatchView[] Matches, int Tag);
internal sealed record ReferenceView(string Title, HistoryItem[] Items);
internal sealed record SelectionSourceView(SourceStamp Source, string[] Parts);
internal sealed record ProjectSelectionReviewView(
    string Selection, string Root, string Model, DateTimeOffset Until, string? Target, bool? Exists,
    SelectionSourceView[] Sources, string[] Skipped);
internal sealed record SkillSummaryView(
    string Id, string Label, string Version, string Digest, string Description, string[] Outputs);
internal sealed record SkillCatalogView(string Catalog, SkillSummaryView[] Skills, LibraryOffer[]? Library=null);
internal sealed record OutputView(string? Text, string? ArtifactId, string? Status);
internal sealed record HostVerifyPreviewView(
    string Session, string Task, long PlanSeq, string Goal, string Folder, string[] Commands);
internal sealed record HostVerifyStartView(string RunId, string Task, string[] Commands);
internal sealed record DeviationAttributionView(long Seq, string Task, string Path, string Kind, string? Note);
internal sealed record ColdReviewTriageView(long Seq, string ReviewId, string Task, string Status, string? Reason);
internal sealed record ColdReviewCommandView(string Command, string Brief, bool Failed);
internal sealed record ColdReviewPreviewView(
    string Session, string Task, string Goal, string[] Files, string[] UnregisteredFiles,
    bool HasPlan, bool IsPlanDraft, long? PlanSeq, string? PlanGoal, ColdReviewCommandView[] Commands,
    bool Degraded, string? DegradedWarning, string[] TruncatedFiles, string? Blocked, string? BlockReason,
    string[] MissingFiles, ColdReviewCandidate[] Models);
internal sealed record ColdReviewStartView(
    string ReviewId, string Task, string Model, string Label, bool Degraded,
    string OriginKind, string OriginLabel, bool SameOrigin);
internal sealed record NormsCheckupFileView(
    string Scope, string RelativePath, int RawBytes, bool SkippedLink, int? LastModifiedDays);
internal sealed record NormsCheckupPreviewView(
    string Session, NormsCheckupFileView[] Files, string[] StalePaths,
    PinnedRuleConflict[] Conflicts, ColdReviewCandidate[] Models);
internal sealed record NormsCheckupStartView(string CheckupId, string Model, string Label);
internal sealed record ColdReviewStopView(bool Stopped, string? ReviewId = null);
internal sealed record SuggestionOfferView(RouteModelView[] Models, string? Default);
internal sealed record SuggestionDisabledView(bool Enabled, string? Issue = null);
internal sealed record SuggestionEnabledView(bool Enabled, string Grant, string Id, string Label, string Destination);
internal sealed record GoCalibrationView(string First, string Second);
internal sealed record GoAttemptView(
    int Number, int Job, int Conversation, string Stage, string Model, string Plan, string Protocol,
    DateTimeOffset? ReservedAt, int ReservedInput, int ReservedOutput, decimal ReservedPoints,
    string State, Usage? Actual, decimal? Points, string? Error, long? FirstTextMs, long? ElapsedMs,
    bool Missing, decimal? BalanceCost);
internal sealed record GoSummaryView(
    int Requests, GoAttemptView[] Attempts, int Input, int Output, decimal Points, bool Blocked);
internal sealed record GoClientStatusView(
    bool Available, string Status, string? Issue, string? Plan, string Destination, GoWindows? Windows,
    string[] Models, GoCalibrationView Calibration, string? Armed, string? Stage, DateTimeOffset? Until,
    bool InFlight, GoSummaryView Meter);
internal sealed record RouteGroupSourceView(string Name, string ProviderLabel, string Destination);
internal sealed record RouteModelView(
    string Id, string Label, string Destination, bool External, int Capacity, int Reserve, bool SupportsTools,
    int MaxInput, bool Images, int MaxImageDimension, string Source, string Provider, string ProviderLabel, string ModelName, string ModelId,
    string? Description, string[] ReasoningEfforts, string? DefaultReasoningEffort, bool? Disabled = null,
    string? Key = null, bool? Suspended = null, bool? Hidden = null, RouteGroupSourceView[]? Sources = null);
internal sealed record SeatPreviewView(string Id, string Label, string Destination, bool Ready);
internal sealed record HandoffPreviewView(
    long Seq, string Model, string? Effort, bool Authorized, string? Default, string? DefaultEffort,
    bool HasProviders, RouteModelView[] Models, RuntimeCapabilitySnapshot[] Snapshots,
    SeatPreviewView[] Seats, HistoryItem[] History, long[]? Kept, SourceStamp[] Sources);
internal sealed record RouteResultView(long Seq, string Revision, CapabilityStamp Snapshot);
internal sealed record CriteriaCountsView(int Total, int Command, int ColdReview, int Manual);
internal sealed record ReviewUsageHint(int Count, long Input, long Output);
internal sealed record ReviewView(
    string Kind, string Decision, string Text, DateTimeOffset Until, string Model,
    LiupeiCovenantView? Card = null, SourceStamp[]? Sources = null,
    string? Tool = null, string? Target = null, bool? Create = null,
    string? Before = null, string? After = null, string? Command = null, int? Seconds = null,
    string? Workdir = null, string? Shell = null, bool? Background = null, string? EscalationReason = null,
    bool? ContinueInBackground = null, string? WriteScope = null,
    LineDiff.Change? Change = null, string? Folder = null, AccessMode? Access = null,
    long? PlanSeq = null, long? SupersedesPlanSeq = null, string? Reason = null,
    string? Digest = null, long? ExpectedSeq = null, string? PermissionRevision = null,
    long? Generation = null, ProjectPlanDraft? Draft = null, ProjectPlanRecord? PreviousPlan = null,
    PlanDiffSummary? Diff = null, CriteriaCountsView? CriteriaCounts = null,
    InstructionHealthView? Instructions = null,
    string? Original = null, string? Proposed = null, int? Bytes = null, DocumentFact? Fact = null,
    AuthorizationProvenance? Provenance = null,
    string? Workspace = null, string? Project = null, ReviewUsageHint? UsageHint = null);
internal sealed record DecideResultView(
    long Seq, JobState? Phase, DocumentFact? Document, bool Replayed,
    AuthorizationProvenance? Provenance, string? ExecutionRequestId = null,
    string? ExecutionTaskId = null, string? Mode = null);
internal sealed record ModelNamingView(string Id, string Name, string? Provider, bool Group, string? Effort);
internal sealed record LocalAgentView(string Id, string Label, string Description, bool Ready);
internal sealed record ProjectEdgeView(string Parent, string Child);
internal sealed record SessionListRowView(
    string Session, string Title, bool ReadOnly, long? Seq = null, DateTimeOffset? Updated = null,
    DateTimeOffset? Created = null, string? Workspace = null, string? Project = null, bool? Tutorial = null,
    bool? Pinned = null, bool? Unread = null, bool? Archived = null, string? Agent = null,
    string? Task = null, bool? Orphan = null, long? Boundary = null, string? Alias = null,
    DateTimeOffset? AliasTime = null, string? Grouped = null, DateTimeOffset? GroupTime = null,
    bool? Busy = null, bool? HasDraft = null, bool? Blank = null, string? Pending = null,
    bool? Broken = null, string? ParentWorkspace = null, string? ParentProject = null,
    string? WorktreeState = null, string? WorktreeBranch = null, string? GroupId = null, string[]? TagIds = null,
    string? PendingGroupId = null, string[]? PendingTagIds = null, string? ModelLabel = null);
internal sealed record DetachmentView(string Session, string GroupId, string GroupName);
internal sealed record SessionListView(
    LocalAgentView[] Locals, string Steward, ModelNamingView? Model,
    SessionListRowView[] Sessions, ProjectEdgeView[] ProjectTree, long OrgRevision, bool OrganizationBroken,
    DetachmentView[] ReconciledDetachments, SessionTagRecord[] Tags, SessionGroupRecord[] Groups);
internal sealed record TurnView(
    string TaskId, long AcceptedSeq, long? StartedSeq, long? StoppingSeq, long? TerminalSeq,
    JobState Phase, string? TerminalCode, long? Generation, string? SnapshotId);
internal sealed record AskWaitView(string Decision, DateTimeOffset Until, string? Lead, AskItem[] Questions);
internal sealed record PendingProjectPlanView(
    string Decision, long PlanSeq, string? Digest, DateTimeOffset Until, ProjectPlanDraft Draft);
internal sealed record PendingProjectPlanAmendView(
    string Decision, long PlanSeq, long SupersedesPlanSeq, string? Reason, string? Digest,
    DateTimeOffset Until, ProjectPlanDraft Draft, PlanDiffSummary Diff);
internal sealed record ExecutorView(string Id, string Label, string Description);
internal sealed record MemorySnapshotView(bool Incognito, bool AutoSaveEnabled, bool CrossProjectArchiveSearch,
    string Watermark, int PendingCandidateCount, string ActiveScopeKind, string ActiveScopeId);
internal sealed record SnapshotView(
    string Session, long Seq, string Title, string Draft, long DraftVersion,
    AttachmentStamp[] Attachments, Dictionary<string, ImageDimensionView>? AttachmentDimensions,
    string[] Erased, bool? Images, int? MaxImageDimension, string Model, bool Tutorial,
    string Executor, ModelNamingView Naming, string Label, string? Destination, bool? External,
    bool Authorized, bool ReadOnly, bool Archived, bool Pinned, Branch? Origin, bool HasTurns,
    int? Capacity, int? Reserve, bool Torn, string? Task, JobState? Phase, bool Orphan,
    DocumentFact? Document, DocumentFact[] Unresolved, bool Busy, string? Pending,
    bool CanSteer, int SteerQueuedCount, int SteerQueueLimit,
    AskWaitView? Ask, PendingProjectPlanView? PendingProjectPlan,
    PendingProjectPlanAmendView? PendingProjectPlanAmend, ProjectPlanRecord? ActivePlan,
    string? Action, int BackgroundCount, bool HasBackground, AccessMode? Access, string Agent, bool Folder,
    WorktreeCleanedView? WorktreeCleaned, string Stream, int StreamCursor,
    long Frame, string? Attempt, long Generation, CapabilityStamp? Capability, ResourceGrantStateView Resource, ResourceWriteStateView ResourceWrite, TurnView? Turn,
    TurnCheckSummary[] TurnChecks, bool HostVerifying, DeliveryMetricsSummary DeliveryMetrics,
    InstructionHealthView? Instructions, SkillCriteriaLink[] SkillCriteria,
    ColdReviewView[] ColdReviews, bool ModelReselectRequired, NormsCheckupView[] NormsCheckups,
    MemorySnapshotView Memory, ExecutionResourceSnapshot[] Resources, TurnCheckpointRecord[] Checkpoints,
    string? Project, string Workspace, bool Bound, string Revision,
    JsonObject[]? ToolSchemas, ExecutorView[]? Executors, SourceStamp[] Sources, string? Target,
    AgentDesk.EditorState Editor, bool CanWrite, Entry[] History, long Through, long[] Available,
    LiupeiJobRecord? LiupeiJob=null, string? LiupeiStep=null, DateTimeOffset? LiupeiSince=null);
// S-9, R-22. Return only the user-visible command and status, never the process or its environment.
internal sealed record BackgroundCommandView(string ResourceId, string Command, DateTimeOffset Started,
    string Status, string Scope, bool Running);
internal sealed record BackgroundListView(BackgroundCommandView[] Commands);
internal sealed record ReattachCommandView(
    string ResourceId, string Outcome, bool Resync, long Generation, ResourceState State, int Cursor,
    string? Delta, string? Text, bool More, long Seq, long DroppedBytes, string Notice);
internal sealed record ReattachDeltaView(
    string ResourceId, string Outcome, bool Resync, long Generation, ResourceState State,
    int Cursor, string Delta, long Frame, long Seq);
internal sealed record ReattachLiveResyncView(
    string ResourceId, string Outcome, bool Resync, long Generation, ResourceState State,
    int Cursor, string Text, long Frame, long Seq);
internal sealed record ReattachRecordedResyncView(
    string ResourceId, string Outcome, bool Resync, long Generation, ResourceState State,
    long Cursor, string? CompletionEvidence, bool ConflictDetected, ArtifactRef[]? Artifacts, long Seq);
internal sealed record LookupView(
    string Request, string State, string? Task, long? DraftVersion, long Seq,
    long? AcceptedSeq, JobState? Phase, long? TerminalSeq, string? TerminalCode,
    long? Generation, string? SnapshotId, DocumentFact[] Unresolved,
    string? PromotedGroupId, string? GroupAttachSkipped, long? OrgRevision);
internal sealed record SteerLookupView(
    string Request, string State, string SteerStatus, string? Task, long? DraftVersion, long Seq,
    long AcceptedSeq, string? DeliveredStep, long? SettledSeq, string? NotDeliveredCode,
    JobState? Phase, long? TerminalSeq, string? TerminalCode,
    long? Generation, string? SnapshotId, DocumentFact[] Unresolved);
internal sealed record WorktreeCleanedView(string ParentWorkspace, string Branch);
internal sealed record BrowserEntryView(
    string? Id, string Name, string Path, string Kind, bool? Ignored, string? Why, string[]? Parents);
internal sealed record BrowserUnavailableView(string Reason);
internal sealed record BrowserFilesView(
    string Workspace, string Path, BrowserEntryView[] Entries, bool Truncated, int Hidden);
internal sealed record BrowserFailureView(string Workspace, string Path, string Failure);
internal sealed record BrowserFindUnavailableView(string Reason, int Tag);
internal sealed record BrowserFindResultsView(
    string Workspace, BrowserEntryView[] Matches, bool Partial, int Tag);
internal sealed record ProviderGroupSourceView(
    string Id, string Provider, string Model, bool Off, int Weight, string Tier, string? Effort,
    string Name, string ProviderLabel, string[] Efforts, string? Block, DateTimeOffset? Until=null);
internal sealed record ProviderGroupHoursView(int From, int To, int[] Days, string Group, string? Name);
internal sealed record ProviderGroupTraceView(
    string Id, string Name, string ProviderLabel, string State, string Why, DateTimeOffset? Until);
internal sealed record ProviderGroupPreviewView(string? Via, ProviderGroupTraceView[] Trace);
internal sealed record ProviderGroupView(
    string Id, string ModelId, string Name, string? Note, string Strategy, string? Effort,
    bool AutoSwitch, string[] Efforts, bool Ready, ProviderGroupSourceView[] Sources,
    ProviderGroupHoursView[] Hours, ProviderGroupPreviewView Preview);
internal sealed record ProviderDefaultView(string Provider, string Model, string? ReasoningEffort, string Id);
internal sealed record ProviderDiscoveryView(string State, string[] Models, string? Issue);
internal sealed record ProviderModelView(
    string Id, string Model, string Name, string? Description, int ContextWindow, int MaxTokens, int MaxImageDimension,
    string[] Input, string[] ReasoningEfforts, string? DefaultReasoningEffort, bool DefaultEnabled,
    bool Visible, bool Disabled, bool Enabled);
internal sealed record RefusedFallbackView(string Route, string Model, string ModelName, string WireModel,
    string[] Fields, JsonObject CompatPatch, bool UsageUnreported, string Notice);
internal sealed record ProviderItemView(
    string Route, string Label, string? DisplayName, string Kind, string Api, string BaseUrl,
    string? DefaultBaseUrl, bool BaseUrlEditable, int MaxRetries, int? DefaultMaxImageDimension, string? Template, bool Suspended,
    string EgressTrustLevel, bool IsLoopback, bool HasCustomModels, bool HasCatalogDefault, int DisableOverrideCount, int VisibilityOverrideCount,
    string Key, JsonNode? Profile, RefusedFallbackView[] RefusedFallbacks, ProviderDiscoveryView? Discovery, ProviderModelView[] Models);
internal sealed record ProviderTemplateView(
    string Id, string Name, string Api, string BaseUrl, bool NeedsBaseUrl, bool BaseUrlEditable,
    bool RequiresApiKey, string? DocsUrl, string? RegionHint, int? DefaultMaxImageDimension, int Models, bool Added);
internal sealed record ProviderKindView(string Id, string Name, string Api, string? BaseUrl, bool Added);
internal sealed record ProviderDirectoryView(
    bool Available, string? Issue, string? Rejected, ProviderDefaultView? Default,
    ProviderGroupView[] Groups, ProviderItemView[] Providers, ProviderTemplateView[] Templates,
    ProviderKindView[] Kinds);
internal sealed record UsageOkResponse(bool Ok);

internal sealed record LibraryCatalogDigest(string Identity, long Generation, string PackageHash,
    string Provider, long ProviderGeneration, long Serial, long Revision);
internal sealed record LibraryReadRequest(string Id, string Digest, long Revision, int From);
internal sealed record LibraryListRequest(int From);
internal sealed record ExternalContractDigest(string ContractDigest, ExternalToolCapability[] ExternalTools);
internal sealed record ExternalCapabilityDigest(long Generation, string ContractDigest, ExternalToolCapability[] ExternalTools);
internal sealed record ExternalGrantDigest(int SchemaVersion, string Subject, string WorkbenchIdentity, long WorkbenchGeneration,
    string Session, string AppIdentity, long AppGeneration, string ResourceId, string ResourceAction, string Executor,
    string InterfaceId, string ProviderDigest, string ToolId, string ToolVersion, string ToolSchemaDigest,
    string PermissionRevision, string SnapshotId, string GrantId, DateTimeOffset Until);
internal sealed record ResourceToolArgument(string ResourceId, string Action);
internal sealed record ResourceToolContext(string Tool, string Provider, string AppIdentity, long AppGeneration,
    string ResourceId, string Label, string Action);
internal sealed record ResourceReadFailure(bool Ok, string Code, string? Error);
internal sealed record ResourceDigestChangedFailure(bool Ok, string Code, string Error, string CurrentDigest, int TotalLength);
internal sealed record ResourceReadSource(string Provider, string AppIdentity, long AppGeneration,
    string InterfaceId, string GrantId, string BookId, string BookName, string Digest);
// Truncated is only written when true. OmittedItems counts the items the provider had no room to return.
internal sealed record ResourceReadRow(string Id, string Title, string Body, string Digest, string? Pointer = null,
    bool? Truncated = null);
internal sealed record ResourceReadSuccess(bool Ok, ResourceReadSource Source, ResourceReadRow[] Items, string? Sensitivity = null,
    int? OmittedItems = null);
internal sealed record ResourceSearchHitRow(string ItemId, string ItemTitle, int Start, int End,
    string Snippet, string Digest, string? Pointer);
internal sealed record ResourceSearchSuccess(bool Ok, ResourceReadSource Source, string Query,
    ResourceSearchHitRow[] Hits, string? NextCursor, string Sensitivity);
internal sealed record ResourceReadItemSuccess(bool Ok, ResourceReadSource Source, string ItemId,
    string Title, string Body, ExternalResourceRange Range, int TotalLength, int? NextStart,
    string Digest, string ContentDigest, string? Pointer, string Sensitivity);

internal sealed record OrgRevisionReply(long OrgRevision);
internal sealed record OrgTagReply(SessionTagRecord Tag, long OrgRevision);
internal sealed record OrgDeleteReply(long OrgRevision, int AffectedSessions);
internal sealed record OrgGroupReply(SessionGroupRecord Group, long OrgRevision);
internal sealed record OrgRemoveReply(long OrgRevision, bool Disbanded, string GroupId);
internal sealed record OrgDisbandReply(long OrgRevision, GroupDisbandSnapshot Snapshot);
internal sealed record OrgFailure(string Session, string Code);
internal sealed record OrgArchiveReply(List<string> Archived, List<OrgFailure> Failed,
    List<string> Remaining, string? Stopped, long OrgRevision);
internal sealed record OrgForkReply(string Session, long Seq, string? GroupId, string? GroupAttachSkipped, long OrgRevision);
internal sealed record OrgLinkReply(long Seq, bool Detached, string? DetachedFromGroupId, string? DetachedFromGroupName,
    bool GroupDisbanded, bool OrganizationSyncPending, long OrgRevision);
internal sealed record NoteSummary(string Id, string Title, string Uri);
internal sealed record NoteList(string Status, string? ProviderKey, string? AppName,
    string? BookId, string? BookName, NoteSummary[] Items, bool? HasWorker = null);

internal sealed record ResourceChoiceDigest(string Id, long Seq, string Executor, string Model,
    ModelProfile? Profile, ExternalResourceProvider Provider);
internal sealed record ResourceIdentityDigest(string AppIdentity, string ResourceId);
internal sealed record ProviderChoiceView(string AppKey, string AppIdentity, string AppName, string Publisher,
    long AppGeneration, string InterfaceId, string StatusCode, bool Usable, bool? ProviderUp = null, string? Stamp = null,
    bool? HasWorker = null, bool? IsBundled = null, bool? SupportsSearch = null, bool? SupportsRange = null);
internal sealed record ResourceChoicesView(string Session, string Executor, bool ExternalModel,
    string ModelLabel, ProviderChoiceView[] Providers);
internal sealed record ResourceContainersView(ProviderChoiceView Provider, ExternalResourceContainer[] Containers,
    string Choice);
internal sealed record ResourceGrantStateView(bool HasGrant, bool HasProviders, bool? Usable = null,
    string? Status = null, string? GrantId = null, string? AppName = null, string? AppIdentity = null,
    long? AppGeneration = null, string? ResourceId = null, string? ResourceLabel = null, string? Action = null,
    string? Executor = null, string? InterfaceId = null, string? ProviderStatus = null);
internal sealed record RevokeResourceReply(int Revoked, ResourceGrantStateView State);
internal sealed record WorktreeResumeView(long Seq, string ParentWorkspace, string ParentRoot, string Branch);
internal sealed record WorktreeChoiceView(bool Ok, string Choice, string? Branch = null, string? Path = null,
    string? ParentWorkspace = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    NumberHandling = JsonNumberHandling.Strict,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
// Inputs
[JsonSerializable(typeof(LeadConfigureInput))]
[JsonSerializable(typeof(LeadDispatchInput))]
[JsonSerializable(typeof(LeadStopInput))]
[JsonSerializable(typeof(LegionScanInput))]
[JsonSerializable(typeof(LegionConfirmInput))]
[JsonSerializable(typeof(LegionVerifyInput))]
[JsonSerializable(typeof(LegionAdoptInput))]
[JsonSerializable(typeof(LeadStateView))]
[JsonSerializable(typeof(LeadConfigureReply))]
[JsonSerializable(typeof(LeadDispatchReply))]
[JsonSerializable(typeof(LeadStopReply))]
[JsonSerializable(typeof(LegionStateView))]
[JsonSerializable(typeof(LegionScanReply))]
[JsonSerializable(typeof(LegionConfirmReply))]
[JsonSerializable(typeof(LegionVerifyReply))]
[JsonSerializable(typeof(Core.ActiveWorkSnapshot))]
[JsonSerializable(typeof(Core.ContractLedgerSnapshot))]
[JsonSerializable(typeof(Core.ContractVerifyItem))]
[JsonSerializable(typeof(Core.UnresolvedDefectAnchor))]
[JsonSerializable(typeof(Core.ContractVerifyStatus))]
[JsonSerializable(typeof(Core.ContractProjectionVerdict))]
[JsonSerializable(typeof(MemoryListInput))]
[JsonSerializable(typeof(MemorySaveInput))]
[JsonSerializable(typeof(MemoryDeleteInput))]
[JsonSerializable(typeof(MemoryMaintainInput))]
[JsonSerializable(typeof(Memory.DesktopMemoryTools.SearchPastSessionsArgs))]
[JsonSerializable(typeof(Memory.DesktopMemoryTools.SaveMemoryArgs))]
[JsonSerializable(typeof(Memory.DesktopMemoryTools.ProposeMemoryArgs))]
[JsonSerializable(typeof(CalendarTools.ProposeReminderArgs))]
[JsonSerializable(typeof(CalendarTools.SearchJournalArgs))]
[JsonSerializable(typeof(CalendarReminderProposalInput))]
[JsonSerializable(typeof(CalendarReminderItemView))]
[JsonSerializable(typeof(CalendarProposalResult))]
[JsonSerializable(typeof(CalendarResolveResult))]
[JsonSerializable(typeof(CalendarJournalHit))]
[JsonSerializable(typeof(CalendarJournalSearchResult))]
[JsonSerializable(typeof(CalendarMemoryCreateInput))]
[JsonSerializable(typeof(CalendarMemoryCreateResult))]
[JsonSerializable(typeof(CalendarFootprintSession))]
[JsonSerializable(typeof(CalendarFootprintMemory))]
[JsonSerializable(typeof(CalendarFootprintView))]
[JsonSerializable(typeof(CalendarReminderNoticeRecord))]
[JsonSerializable(typeof(MemoryListView))]
[JsonSerializable(typeof(MemoryMutationView))]
[JsonSerializable(typeof(MemorySettingsView))]
[JsonSerializable(typeof(MemoryExportView))]
[JsonSerializable(typeof(MemoryMarkdownView))]
[JsonSerializable(typeof(ConsolidateMemoriesView))]
[JsonSerializable(typeof(RestoreMemoriesView))]
[JsonSerializable(typeof(SessionInput))]
[JsonSerializable(typeof(CreateInput))]
[JsonSerializable(typeof(NodInput))]
[JsonSerializable(typeof(PageInput))]
[JsonSerializable(typeof(RequestRef))]
[JsonSerializable(typeof(DraftInput))]
[JsonSerializable(typeof(MaterialQuery))]
[JsonSerializable(typeof(MaterialStatus))]
[JsonSerializable(typeof(Submission))]
[JsonSerializable(typeof(StopInput))]
[JsonSerializable(typeof(ReviewInput))]
[JsonSerializable(typeof(EditorInput))]
[JsonSerializable(typeof(RouteInput))]
[JsonSerializable(typeof(SessionVersion))]
[JsonSerializable(typeof(AttachInput))]
[JsonSerializable(typeof(DetachInput))]
[JsonSerializable(typeof(AttachmentRef))]
[JsonSerializable(typeof(EraseInput))]
[JsonSerializable(typeof(ProjectInput))]
[JsonSerializable(typeof(GrantInput))]
[JsonSerializable(typeof(OrganizeInput))]
[JsonSerializable(typeof(ForkInput))]
[JsonSerializable(typeof(SearchInput))]
[JsonSerializable(typeof(ReferenceInput))]
[JsonSerializable(typeof(ProjectLink))]
[JsonSerializable(typeof(MaterialRef))]
[JsonSerializable(typeof(AnswerInput))]
[JsonSerializable(typeof(AccessInput))]
[JsonSerializable(typeof(OutputInput))]
[JsonSerializable(typeof(FilesInput))]
[JsonSerializable(typeof(FindInput))]
[JsonSerializable(typeof(PreviewInput))]
[JsonSerializable(typeof(ReattachInput))]
[JsonSerializable(typeof(ArtifactInput))]
[JsonSerializable(typeof(HostVerifyInput))]
[JsonSerializable(typeof(DeviationAttributionInput))]
[JsonSerializable(typeof(LiupeiJobInput))]
[JsonSerializable(typeof(LiupeiJobView))]
[JsonSerializable(typeof(ColdReviewTriageInput))]
[JsonSerializable(typeof(ColdReviewPreviewInput))]
[JsonSerializable(typeof(ColdReviewStartInput))]
[JsonSerializable(typeof(NormsCheckupPreviewInput))]
[JsonSerializable(typeof(NormsCheckupStartInput))]
[JsonSerializable(typeof(SuggestionInput))]
[JsonSerializable(typeof(GoAction))]
[JsonSerializable(typeof(ProviderAction))]
// Tool arguments
[JsonSerializable(typeof(Contracts.ReadArgs), TypeInfoPropertyName = "ContractsReadArgs")]
[JsonSerializable(typeof(Contracts.ProposalArgs))]
[JsonSerializable(typeof(Dialogue.TodoArgs))]
[JsonSerializable(typeof(Dialogue.AskArgs))]
[JsonSerializable(typeof(ProjectPlan.RawPlanArgs))]
[JsonSerializable(typeof(ProjectTools.FindArgs))]
[JsonSerializable(typeof(ProjectTools.SearchArgs))]
[JsonSerializable(typeof(ProjectTools.ReadArgs), TypeInfoPropertyName = "ProjectReadArgs")]
[JsonSerializable(typeof(ProjectTools.ReadToolOutputArgs))]
[JsonSerializable(typeof(ProjectTools.WriteArgs))]
[JsonSerializable(typeof(ProjectTools.EditArgs))]
[JsonSerializable(typeof(ProjectTools.RunArgs))]
[JsonSerializable(typeof(ProjectTools.JobArgs))]
[JsonSerializable(typeof(Core.CommandSpec))]
[JsonSerializable(typeof(BackgroundInput))]
[JsonSerializable(typeof(BackgroundListView))]
[JsonSerializable(typeof(ReattachCommandView))]
[JsonSerializable(typeof(WebTools.QueryArgs))]
[JsonSerializable(typeof(WebTools.FetchArgs))]
[JsonSerializable(typeof(WebSettingsInput))]
[JsonSerializable(typeof(WebConfiguration))]
[JsonSerializable(typeof(WebKeyScope))]
[JsonSerializable(typeof(WebApprovalPayload))]
[JsonSerializable(typeof(WebSettingsView))]
[JsonSerializable(typeof(WebReviewView))]
[JsonSerializable(typeof(WebResultPayload))]
[JsonSerializable(typeof(WebFailurePayload))]
[JsonSerializable(typeof(LiupeiStageArgs))]
// Persisted records & internal wire types
[JsonSerializable(typeof(AgentDesk.Editor))]
[JsonSerializable(typeof(AgentDesk.EditorState))]
[JsonSerializable(typeof(AgentDesk.LibraryQuery))]
[JsonSerializable(typeof(DocumentService.Reservation))]
[JsonSerializable(typeof(DocumentService.Proof))]
[JsonSerializable(typeof(DocumentService.SealedProof))]
[JsonSerializable(typeof(M9InitialCatalog))]
[JsonSerializable(typeof(M9Catalog))]
[JsonSerializable(typeof(M9Graph))]
[JsonSerializable(typeof(M9ReservationArgs))]
[JsonSerializable(typeof(M9Charter))]
[JsonSerializable(typeof(M9ReplayEvent))]
[JsonSerializable(typeof(M9Fixture))]
[JsonSerializable(typeof(M9Evidence))]
[JsonSerializable(typeof(M9MeetingCase[]))]
[JsonSerializable(typeof(M9Observations))]
[JsonSerializable(typeof(M9MeetingResult))]
[JsonSerializable(typeof(RecordedReceiptEvent[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(LeaseRecord))]
[JsonSerializable(typeof(OperationReceipt))]
[JsonSerializable(typeof(WorkItemOwnership.PendingReservation))]
[JsonSerializable(typeof(WorkItemOwnership.PublishedProof))]
[JsonSerializable(typeof(WorkItemOwnership.SealedPublishedProof))]
[JsonSerializable(typeof(EvidenceBundle))]
[JsonSerializable(typeof(GoLedger.Checked))]
[JsonSerializable(typeof(Charging))]
[JsonSerializable(typeof(ArtifactStore.Meta))]
[JsonSerializable(typeof(Journal.Envelope))]
[JsonSerializable(typeof(Journal.Frame))]
[JsonSerializable(typeof(Journal.Cursor))]
[JsonSerializable(typeof(Journal.DeletionMarker))]
[JsonSerializable(typeof(TurnMaterialSource))]
[JsonSerializable(typeof(TurnMaterialSource[]))]
[JsonSerializable(typeof(AnthropicMessagesWire.Thought[]))]
[JsonSerializable(typeof(SuggestionRecord))]
[JsonSerializable(typeof(TodoItem[]))]
[JsonSerializable(typeof(ReadResult))]
[JsonSerializable(typeof(MethodFact))]
[JsonSerializable(typeof(Completion))]
[JsonSerializable(typeof(Turn))]
[JsonSerializable(typeof(ContextRoutePayload))]
[JsonSerializable(typeof(ContextPrefixPayload))]
[JsonSerializable(typeof(ContextBoundary))]
[JsonSerializable(typeof(Core.ContextReading))]
[JsonSerializable(typeof(Core.ContextParts))]
[JsonSerializable(typeof(RuntimeStamp))]
[JsonSerializable(typeof(ToolCall[]))]
[JsonSerializable(typeof(AttachmentStamp))]
[JsonSerializable(typeof(Line[]))]
[JsonSerializable(typeof(HarnessTable))]
[JsonSerializable(typeof(ProjectPlanDraft))]
[JsonSerializable(typeof(ProjectPlanRecord))]
[JsonSerializable(typeof(ProjectBrowser.Content))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(TransferScopePayload))]
[JsonSerializable(typeof(TransferBindingPayload))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonObject[]))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonElement))]
// Digest payloads
[JsonSerializable(typeof(WorkspaceScopePayload))]
[JsonSerializable(typeof(CommandBindingPayload))]
[JsonSerializable(typeof(LiupeiJobRecord))]
[JsonSerializable(typeof(LiupeiCheck))]
[JsonSerializable(typeof(LiupeiCheckResult))]
[JsonSerializable(typeof(LiupeiFinding))]
[JsonSerializable(typeof(LiupeiGateText.YardstickArgs))]
[JsonSerializable(typeof(LiupeiGateText.CheckArgs))]
[JsonSerializable(typeof(LiupeiGateText.SettleArgs))]
[JsonSerializable(typeof(LiupeiGateText.HoldArgs))]
[JsonSerializable(typeof(LiupeiReviewAnswer))]
[JsonSerializable(typeof(LiupeiReviewItem))]
[JsonSerializable(typeof(LiupeiDisputeAnswer))]
[JsonSerializable(typeof(FileKeyPayload))]
[JsonSerializable(typeof(FileVersionPayload))]
[JsonSerializable(typeof(ProposalStampPayload))]
[JsonSerializable(typeof(CapabilityContractDigestPayload))]
[JsonSerializable(typeof(CapabilitySnapshotDigestPayload))]
[JsonSerializable(typeof(CommandArtifactIdPayload))]
[JsonSerializable(typeof(MaterialArtifactIdPayload))]
[JsonSerializable(typeof(ApprovalFingerprintPayload))]
[JsonSerializable(typeof(BundledSkillDescriptorPayload))]
[JsonSerializable(typeof(SkillCatalogDigestPayload))]
[JsonSerializable(typeof(SubmissionFingerprintPayload))]
[JsonSerializable(typeof(SteerInput))]
[JsonSerializable(typeof(SteerFingerprintPayload))]
[JsonSerializable(typeof(PlanExecFingerprintPayload))]
[JsonSerializable(typeof(QuestionGrantIdPayload))]
[JsonSerializable(typeof(ProjectPlanGrantIdPayload))]
[JsonSerializable(typeof(PlanApprovalGrantIdPayload))]
[JsonSerializable(typeof(ActionGrantIdPayload))]
[JsonSerializable(typeof(CovenantGrantIdPayload))]
[JsonSerializable(typeof(LiupeiRelationDigestPayload))]
[JsonSerializable(typeof(GoPartitionPayload))]
[JsonSerializable(typeof(GoConversationIdPayload))]
[JsonSerializable(typeof(ProviderPlacePayload))]
[JsonSerializable(typeof(UsagePlacePayload))]
// Wire helpers & exports
[JsonSerializable(typeof(MaterialRefInfo[]))]
[JsonSerializable(typeof(GraphRefInfo[]))]
[JsonSerializable(typeof(ExportProjection))]
[JsonSerializable(typeof(ExportEntry))]
[JsonSerializable(typeof(ExportError))]
// Views
[JsonSerializable(typeof(AvailabilityView))]
[JsonSerializable(typeof(SeqView))]
[JsonSerializable(typeof(CompressView))]
[JsonSerializable(typeof(SessionSeqView))]
[JsonSerializable(typeof(SeqRevisionView))]
[JsonSerializable(typeof(SeqPhaseView))]
[JsonSerializable(typeof(PhaseView))]
[JsonSerializable(typeof(DraftVersionView))]
[JsonSerializable(typeof(DraftAttachmentsView))]
[JsonSerializable(typeof(UploadProgressView))]
[JsonSerializable(typeof(ErasedView))]
[JsonSerializable(typeof(AttachmentChunkView))]
[JsonSerializable(typeof(CurrentFolderView))]
[JsonSerializable(typeof(MaterialView))]
[JsonSerializable(typeof(ArtifactView))]
[JsonSerializable(typeof(NodView))]
[JsonSerializable(typeof(PracticeFolderView))]
[JsonSerializable(typeof(PublicationView))]
[JsonSerializable(typeof(SearchResultsView))]
[JsonSerializable(typeof(ReferenceView))]
[JsonSerializable(typeof(ProjectSelectionReviewView))]
[JsonSerializable(typeof(SkillCatalogView))]
[JsonSerializable(typeof(OutputView))]
[JsonSerializable(typeof(HostVerifyPreviewView))]
[JsonSerializable(typeof(HostVerifyStartView))]
[JsonSerializable(typeof(DeviationAttributionView))]
[JsonSerializable(typeof(ColdReviewTriageView))]
[JsonSerializable(typeof(ColdReviewPreviewView))]
[JsonSerializable(typeof(ColdReviewStartView))]
[JsonSerializable(typeof(NormsCheckupPreviewView))]
[JsonSerializable(typeof(NormsCheckupStartView))]
[JsonSerializable(typeof(ColdReviewStopView))]
[JsonSerializable(typeof(SuggestionOfferView))]
[JsonSerializable(typeof(SuggestionDisabledView))]
[JsonSerializable(typeof(SuggestionEnabledView))]
[JsonSerializable(typeof(GoSummaryView))]
[JsonSerializable(typeof(GoClientStatusView))]
[JsonSerializable(typeof(RouteModelView))]
[JsonSerializable(typeof(HandoffPreviewView))]
[JsonSerializable(typeof(RouteResultView))]
[JsonSerializable(typeof(ReviewView))]
[JsonSerializable(typeof(DecideResultView))]
[JsonSerializable(typeof(SessionListView))]
[JsonSerializable(typeof(SnapshotView))]
[JsonSerializable(typeof(ReattachDeltaView))]
[JsonSerializable(typeof(ReattachLiveResyncView))]
[JsonSerializable(typeof(ReattachRecordedResyncView))]
[JsonSerializable(typeof(LookupView))]
[JsonSerializable(typeof(SteerLookupView))]
[JsonSerializable(typeof(BrowserUnavailableView))]
[JsonSerializable(typeof(BrowserFilesView))]
[JsonSerializable(typeof(BrowserFailureView))]
[JsonSerializable(typeof(BrowserFindUnavailableView))]
[JsonSerializable(typeof(BrowserFindResultsView))]
[JsonSerializable(typeof(ProviderDirectoryView))]
[JsonSerializable(typeof(LibraryCatalogDigest))]
[JsonSerializable(typeof(LibraryReadRequest))]
[JsonSerializable(typeof(LibraryListRequest))]
[JsonSerializable(typeof(LocalSkillTools.SkillListArgs))]
[JsonSerializable(typeof(LocalSkillTools.SkillReadArgs))]
[JsonSerializable(typeof(LocalSkillReadRequest))]
[JsonSerializable(typeof(LocalSkillListResult))]
[JsonSerializable(typeof(LocalSkillReadResult))]
[JsonSerializable(typeof(SkillProposal))]
[JsonSerializable(typeof(LocalSkillTools.SkillReviewArgs))]
[JsonSerializable(typeof(LocalSkillTools.PublishSkillReviewArgs))]
[JsonSerializable(typeof(SkillReviewIntent))]
[JsonSerializable(typeof(SkillReviewReport))]
[JsonSerializable(typeof(SkillReviewPage))]
[JsonSerializable(typeof(SkillReviewRow))]
[JsonSerializable(typeof(SkillToolStatus))]
[JsonSerializable(typeof(ExternalContractDigest))]
[JsonSerializable(typeof(ExternalCapabilityDigest))]
[JsonSerializable(typeof(ExternalGrantDigest))]
[JsonSerializable(typeof(ResourceToolArgument))]
[JsonSerializable(typeof(ResourceToolContext))]
[JsonSerializable(typeof(ResourceReadFailure))]
[JsonSerializable(typeof(ResourceDigestChangedFailure))]
[JsonSerializable(typeof(ResourceReadSource))]
[JsonSerializable(typeof(ResourceReadRow))]
[JsonSerializable(typeof(ResourceReadSuccess))]
[JsonSerializable(typeof(ResourceSearchHitRow))]
[JsonSerializable(typeof(ResourceSearchSuccess))]
[JsonSerializable(typeof(ResourceReadItemSuccess))]
[JsonSerializable(typeof(ExternalResourceRange))]
[JsonSerializable(typeof(ExternalResourceSearchHit))]
[JsonSerializable(typeof(ExternalResourceSearchResult))]
[JsonSerializable(typeof(SearchResourceArgs))]
[JsonSerializable(typeof(ReadResourceItemArgs))]
[JsonSerializable(typeof(List<ManagedWorktreeEntry>))]
[JsonSerializable(typeof(OrganizationCatalogFile))]
[JsonSerializable(typeof(ResourceToolContext[]))]
[JsonSerializable(typeof(LibraryOffer[]))]
[JsonSerializable(typeof(OrgRevisionReply))]
[JsonSerializable(typeof(OrgTagReply))]
[JsonSerializable(typeof(OrgDeleteReply))]
[JsonSerializable(typeof(OrgGroupReply))]
[JsonSerializable(typeof(OrgRemoveReply))]
[JsonSerializable(typeof(OrgDisbandReply))]
[JsonSerializable(typeof(OrgFailure))]
[JsonSerializable(typeof(OrgArchiveReply))]
[JsonSerializable(typeof(OrgForkReply))]
[JsonSerializable(typeof(OrgLinkReply))]
[JsonSerializable(typeof(NoteSummary))]
[JsonSerializable(typeof(NoteList))]
[JsonSerializable(typeof(OrganizationInput))]
[JsonSerializable(typeof(ResourceChoiceDigest))]
[JsonSerializable(typeof(ResourceIdentityDigest))]
[JsonSerializable(typeof(ProviderChoiceView))]
[JsonSerializable(typeof(ResourceChoicesView))]
[JsonSerializable(typeof(ResourceContainersView))]
[JsonSerializable(typeof(ResourceGrantStateView))]
[JsonSerializable(typeof(RevokeResourceReply))]
[JsonSerializable(typeof(WorktreeResumeView))]
[JsonSerializable(typeof(WorktreeChoiceView))]
[JsonSerializable(typeof(ResourceProvidersInput))]
[JsonSerializable(typeof(ResourceContainersInput))]
[JsonSerializable(typeof(ResourceGrantInput))]
[JsonSerializable(typeof(ResourceRevokeInput))]
[JsonSerializable(typeof(ResourceStatusInput))]
[JsonSerializable(typeof(ReadResourceArgs))]
[JsonSerializable(typeof(ExternalResourceProvider))]
[JsonSerializable(typeof(ExternalResourceContainer[]))]
[JsonSerializable(typeof(ExternalResourceListResult))]
[JsonSerializable(typeof(ExternalResourceReadResult))]
[JsonSerializable(typeof(ExternalResourceItemResult))]
[JsonSerializable(typeof(ResourceGrantMeta))]
[JsonSerializable(typeof(ResourceWriteCardMeta))]
[JsonSerializable(typeof(ProposeResourceWriteArgs))]
[JsonSerializable(typeof(ResourceWriteContainersInput))]
[JsonSerializable(typeof(ResourceWriteGrantInput))]
[JsonSerializable(typeof(ResourceWriteRevokeInput))]
[JsonSerializable(typeof(ResourceWriteCardInput))]
[JsonSerializable(typeof(ResourceWriteDecideInput))]
[JsonSerializable(typeof(ResourceWriteReconcileInput))]
[JsonSerializable(typeof(ResourceWriteCardSummaryView))]
[JsonSerializable(typeof(ResourceWriteCardDetailView))]
[JsonSerializable(typeof(ResourceWriteStateView))]
[JsonSerializable(typeof(RevokeResourceWriteReply))]
[JsonSerializable(typeof(ResourceWriteDecideReply))]
[JsonSerializable(typeof(ResourceWriteReconcileReply))]
[JsonSerializable(typeof(ResourceWriteToolSuccess))]
[JsonSerializable(typeof(ResourceWriteToolFailure))]
[JsonSerializable(typeof(ExternalResourceWriteProposeResult))]
[JsonSerializable(typeof(ExternalResourceWriteApplyResult))]
[JsonSerializable(typeof(WorktreeChoiceInput))]
[JsonSerializable(typeof(NoteReferencesInput))]
[JsonSerializable(typeof(ResolveReferenceInput))]
[JsonSerializable(typeof(Longe.Agent.Core.References.ReferenceResolveResponse))]
// #234. TaskBoard four-column single-writer contracts.
[JsonSerializable(typeof(TaskBoardInput))]
[JsonSerializable(typeof(TaskBoardAuthInput))]
[JsonSerializable(typeof(TaskBoardEngine.PersistedBoard))]
[JsonSerializable(typeof(TaskBoardView))]
[JsonSerializable(typeof(TaskBoardAuthView))]
[JsonSerializable(typeof(TaskBoardModelChoiceView))]
[JsonSerializable(typeof(TaskBoardCardView))]
[JsonSerializable(typeof(ExternalManuscriptTypesetIssue))]
[JsonSerializable(typeof(ExternalManuscriptTypesetStatus))]
[JsonSerializable(typeof(ExternalManuscriptTypesetResult))]
[JsonSerializable(typeof(TypesetEvidenceRecord))]
[JsonSerializable(typeof(ManuscriptTypesetArgs))]
[JsonSerializable(typeof(ManuscriptTypesetToolSuccess))]
[JsonSerializable(typeof(ManuscriptTypesetToolFailure))]
// M17 (#404). External AG-UI 1.0 Workbench consumer contracts.
[JsonSerializable(typeof(ExternalAgUiCapabilityManifest))]
[JsonSerializable(typeof(ExternalAgUiEndpoint))]
[JsonSerializable(typeof(ExternalAgUiDisplayRecord))]
[JsonSerializable(typeof(ExternalAgUiStopOutcome))]
[JsonSerializable(typeof(ExternalAgUiListInput))]
[JsonSerializable(typeof(ExternalAgUiRegisterInput))]
[JsonSerializable(typeof(ExternalAgUiSendInput))]
[JsonSerializable(typeof(ExternalAgUiStopInput))]
[JsonSerializable(typeof(ExternalAgUiListReply))]
[JsonSerializable(typeof(ListAppContainersArgs))]
[JsonSerializable(typeof(ReadAppContainerArgs))]
[JsonSerializable(typeof(SearchAppContainerArgs))]
[JsonSerializable(typeof(ReadAppItemArgs))]
[JsonSerializable(typeof(BundledAppContainerRow))]
[JsonSerializable(typeof(BundledAppListSuccess))]
[JsonSerializable(typeof(BundledAppReadSource))]
[JsonSerializable(typeof(BundledAppReadSuccess))]
[JsonSerializable(typeof(BundledAppSearchSuccess))]
[JsonSerializable(typeof(BundledAppReadItemSuccess))]
// #70. Capability economy, bidirectional error-rate comparison, emergence sandbox & shadow economy ledger.
[JsonSerializable(typeof(HeteroRecordVerdict))]
[JsonSerializable(typeof(EmergenceVerdict))]
[JsonSerializable(typeof(ShadowEconomyVerdict))]
[JsonSerializable(typeof(M9ShadowReceiptPayload))]
[JsonSerializable(typeof(CapabilityAuthoritativeSnapshot))]
[JsonSerializable(typeof(ShadowCostEntry))]
[JsonSerializable(typeof(ArmCostSummary))]
[JsonSerializable(typeof(HeterogeneousBenchmarkCase))]
[JsonSerializable(typeof(HeterogeneousArmSpec))]
[JsonSerializable(typeof(HeterogeneousCaseOutcome))]
[JsonSerializable(typeof(HeterogeneousComparisonReport))]
[JsonSerializable(typeof(EmergenceRoleAssignment))]
[JsonSerializable(typeof(EmergenceDivisionSpec))]
[JsonSerializable(typeof(EmergenceSandboxReport))]
[JsonSerializable(typeof(ShadowBudgetCap))]
[JsonSerializable(typeof(ShadowEconomyEntry))]
[JsonSerializable(typeof(ShadowEconomyReceipt))]
[JsonSerializable(typeof(ShadowEconomySummary))]
// #232 / #233. Lead 5-tool contracts, dependency/rework invalidation & Legion version-bound lanes.
[JsonSerializable(typeof(DependencyVerdict))]
[JsonSerializable(typeof(LeadFollowUpResult))]
[JsonSerializable(typeof(LeadDecomposeSubtask))]
[JsonSerializable(typeof(LeadDecomposeArgs))]
[JsonSerializable(typeof(LeadDispatchToolArgs))]
[JsonSerializable(typeof(LeadReadChildStatusArgs))]
[JsonSerializable(typeof(LeadFollowUpToolArgs))]
[JsonSerializable(typeof(LeadSummarizeToolArgs))]
[JsonSerializable(typeof(LeadToolDecomposeResult))]
[JsonSerializable(typeof(LeadToolDispatchResult))]
[JsonSerializable(typeof(LeadToolStatusResult))]
[JsonSerializable(typeof(LeadToolFollowUpResult))]
[JsonSerializable(typeof(LeadToolSummarizeResult))]
[JsonSerializable(typeof(LegionFormationLane))]
[JsonSerializable(typeof(RemoteTurnStamp))]
[JsonSerializable(typeof(RemoteCreateSessionInput))]
[JsonSerializable(typeof(RemoteProjectSummary))]
[JsonSerializable(typeof(RemoteProjectSummary[]))]
[JsonSerializable(typeof(RemoteDeltaChunk))]
[JsonSerializable(typeof(RemoteDeltaChunk[]))]
[JsonSerializable(typeof(RemoteCommittedEvent))]
[JsonSerializable(typeof(RemoteCommittedEvent[]))]
[JsonSerializable(typeof(RemoteStreamCatchup))]
[JsonSerializable(typeof(RemoteTurnClampView))]
[JsonSerializable(typeof(RemoteApproveInput))]
[JsonSerializable(typeof(RemotePendingApprovalView))]
[JsonSerializable(typeof(RemoteApproveResultView))]
[JsonSerializable(typeof(RemoteRevokeImpactView))]
[JsonSerializable(typeof(HeadlessVaultConfigRecord))]
[JsonSerializable(typeof(HeadlessVaultBlobRecord))]
[JsonSerializable(typeof(SecretBackendStateRecord))]
internal sealed partial class AgentJsonContext : JsonSerializerContext
{
    private static AgentJsonContext? strictInstance;
    private static AgentJsonContext? indentedInstance;

    internal static AgentJsonContext Strict => strictInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new AccessModeJson() },
    });

    internal static AgentJsonContext Indented => indentedInstance ??= new(new JsonSerializerOptions
    {
        WriteIndented = true,
    });

    internal static JsonTypeInfo GetStrictTypeInfo(Type type) =>
        Strict.GetTypeInfo(type)
            ?? throw new NotSupportedException($"Type '{type.FullName}' is not registered in AgentJsonContext.");

    internal static JsonTypeInfo<T> GetStrictTypeInfo<T>() =>
        Strict.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
            ?? throw new NotSupportedException($"Type '{typeof(T).FullName}' is not registered in AgentJsonContext.");
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(UsageSnapshot))]
[JsonSerializable(typeof(UsageAccount))]
[JsonSerializable(typeof(UsageOkResponse))]
[JsonSerializable(typeof(UsageService.AccountsFile))]
[JsonSerializable(typeof(UsageService.LinksFile))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class UsageJsonContext : JsonSerializerContext
{
    private static UsageJsonContext? responseInstance;
    private static UsageJsonContext? storeInstance;

    internal static UsageJsonContext Response => responseInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    internal static UsageJsonContext Store => storeInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
    });

    internal static JsonTypeInfo GetResponseTypeInfo(Type type) =>
        Response.GetTypeInfo(type)
            ?? throw new NotSupportedException($"Type '{type.FullName}' is not registered in UsageJsonContext.");
}
