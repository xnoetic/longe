using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Longe.Agent;

// Digest payloads (exact property names and declaration order preserve SHA-256 determinism).
internal sealed record WorkspaceScopePayload(string Root, string Identity);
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
    string ToolCatalogDigest, int Capacity, int Reserve, int MaxInput,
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
internal sealed record UsagePlacePayload(string Identity, string Folder, string UsageAccount);

// Small wire helper records.
internal sealed record MaterialRefInfo(string MaterialId, string Name, string Purpose);
internal sealed record GraphRefInfo(string MaterialId, string Name);

// Export records (Journal.Export).
internal sealed record ExportEvent(
    long Seq, DateTimeOffset Time, string Kind, string? Task, string? Request, JobState? Phase, string? Model,
    string Text, string? Code, SourceStamp[]? Sources, Usage? Usage, DocumentFact? Document, long[]? References,
    string? Step, RequestInfo? Options, RequestTime? Timing, SkillStamp? Skill, MethodStamp? Method,
    MethodFact? Finding, TodoItem[]? Todos, AskItem[]? Questions, AttachmentStamp[]? Attachments,
    long? Generation, CapabilityStamp? Capability, AuthorizationProvenance? Provenance,
    ArtifactRef[]? Artifacts, TurnCheckpointRecord? Checkpoint, string? Executor,
    LiupeiOptions? MethodOptions, LiupeiCaseRecord? Liupei);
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
internal sealed record SessionSeqView(string Session, long Seq);
internal sealed record SeqRevisionView(long Seq, string Revision);
internal sealed record SeqPhaseView(long Seq, JobState? Phase);
internal sealed record PhaseView(JobState? Phase);
internal sealed record DraftVersionView(long DraftVersion, long Seq);
internal sealed record DraftAttachmentsView(long DraftVersion, long Seq, AttachmentStamp[] Attachments);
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
internal sealed record SkillCatalogView(string Catalog, SkillSummaryView[] Skills);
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
    int MaxInput, string Source, string Provider, string ProviderLabel, string ModelName, string ModelId,
    string? Description, string[] ReasoningEfforts, string? DefaultReasoningEffort, bool? Disabled = null,
    string? Key = null, bool? Suspended = null, bool? Hidden = null, RouteGroupSourceView[]? Sources = null);
internal sealed record SeatPreviewView(string Id, string Label, string Destination, bool Ready);
internal sealed record HandoffPreviewView(
    long Seq, string Model, string? Effort, bool Authorized, string? Default, string? DefaultEffort,
    bool HasProviders, RouteModelView[] Models, RuntimeCapabilitySnapshot[] Snapshots,
    SeatPreviewView[] Seats, HistoryItem[] History, long[]? Kept, SourceStamp[] Sources);
internal sealed record RouteResultView(long Seq, string Revision, CapabilityStamp Snapshot);
internal sealed record CriteriaCountsView(int Total, int Command, int ColdReview, int Manual);
internal sealed record ReviewView(
    string Kind, string Decision, string Text, DateTimeOffset Until, string Model,
    LiupeiCovenantView? Card = null, SourceStamp[]? Sources = null,
    string? Tool = null, string? Target = null, bool? Create = null,
    string? Before = null, string? After = null, string? Command = null, int? Seconds = null,
    LineDiff.Change? Change = null, string? Folder = null, AccessMode? Access = null,
    long? PlanSeq = null, long? SupersedesPlanSeq = null, string? Reason = null,
    string? Digest = null, long? ExpectedSeq = null, string? PermissionRevision = null,
    long? Generation = null, ProjectPlanDraft? Draft = null, ProjectPlanRecord? PreviousPlan = null,
    PlanDiffSummary? Diff = null, CriteriaCountsView? CriteriaCounts = null,
    InstructionHealthView? Instructions = null,
    string? Original = null, string? Proposed = null, int? Bytes = null, DocumentFact? Fact = null,
    AuthorizationProvenance? Provenance = null);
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
    bool? Broken = null);
internal sealed record SessionListView(
    LocalAgentView[] Locals, string Steward, ModelNamingView? Model,
    SessionListRowView[] Sessions, ProjectEdgeView[] ProjectTree);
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
internal sealed record SnapshotView(
    string Session, long Seq, string Title, string Draft, long DraftVersion,
    AttachmentStamp[] Attachments, string[] Erased, bool? Images, string Model, bool Tutorial,
    string Executor, ModelNamingView Naming, string Label, string? Destination, bool? External,
    bool Authorized, bool ReadOnly, bool Archived, bool Pinned, Branch? Origin, bool HasTurns,
    int? Capacity, int? Reserve, bool Torn, string? Task, JobState? Phase, bool Orphan,
    DocumentFact? Document, DocumentFact[] Unresolved, bool Busy, string? Pending,
    AskWaitView? Ask, PendingProjectPlanView? PendingProjectPlan,
    PendingProjectPlanAmendView? PendingProjectPlanAmend, ProjectPlanRecord? ActivePlan,
    string? Action, AccessMode? Access, string Agent, bool Folder, string Stream, int StreamCursor,
    long Frame, string? Attempt, long Generation, CapabilityStamp? Capability, TurnView? Turn,
    TurnCheckSummary[] TurnChecks, bool HostVerifying, DeliveryMetricsSummary DeliveryMetrics,
    InstructionHealthView? Instructions, SkillCriteriaLink[] SkillCriteria,
    ColdReviewView[] ColdReviews, NormsCheckupView[] NormsCheckups,
    ExecutionResourceSnapshot[] Resources, TurnCheckpointRecord[] Checkpoints,
    string? Project, string Workspace, bool Bound, string Revision,
    JsonObject[]? ToolSchemas, ExecutorView[]? Executors, SourceStamp[] Sources, string? Target,
    AgentDesk.EditorState Editor, bool CanWrite, Entry[] History, long Through, long[] Available);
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
    long? Generation, string? SnapshotId, DocumentFact[] Unresolved);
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
    string Name, string ProviderLabel, string[] Efforts, string? Block);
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
    string Id, string Model, string Name, string? Description, int ContextWindow, int MaxTokens,
    string[] Input, string[] ReasoningEfforts, string? DefaultReasoningEffort, bool DefaultEnabled,
    bool Visible, bool Disabled, bool Enabled);
internal sealed record ProviderItemView(
    string Route, string Label, string? DisplayName, string Kind, string Api, string BaseUrl,
    string? DefaultBaseUrl, bool BaseUrlEditable, int MaxRetries, string? Template, bool Suspended,
    bool HasCustomModels, bool HasCatalogDefault, int DisableOverrideCount, int VisibilityOverrideCount,
    string Key, JsonNode? Profile, ProviderDiscoveryView? Discovery, ProviderModelView[] Models);
internal sealed record ProviderTemplateView(
    string Id, string Name, string Api, string BaseUrl, bool NeedsBaseUrl, bool BaseUrlEditable,
    bool RequiresApiKey, string? DocsUrl, string? RegionHint, int Models, bool Added);
internal sealed record ProviderKindView(string Id, string Name, string Api, string? BaseUrl, bool Added);
internal sealed record ProviderDirectoryView(
    bool Available, string? Issue, string? Rejected, ProviderDefaultView? Default,
    ProviderGroupView[] Groups, ProviderItemView[] Providers, ProviderTemplateView[] Templates,
    ProviderKindView[] Kinds);
internal sealed record UsageOkResponse(bool Ok);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    NumberHandling = JsonNumberHandling.Strict,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
// Inputs
[JsonSerializable(typeof(SessionInput))]
[JsonSerializable(typeof(CreateInput))]
[JsonSerializable(typeof(NodInput))]
[JsonSerializable(typeof(PageInput))]
[JsonSerializable(typeof(RequestRef))]
[JsonSerializable(typeof(DraftInput))]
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
[JsonSerializable(typeof(LiupeiStageArgs))]
// Persisted records & internal wire types
[JsonSerializable(typeof(AgentDesk.Editor))]
[JsonSerializable(typeof(AgentDesk.EditorState))]
[JsonSerializable(typeof(DocumentService.Reservation))]
[JsonSerializable(typeof(DocumentService.Proof))]
[JsonSerializable(typeof(DocumentService.SealedProof))]
[JsonSerializable(typeof(GoLedger.Checked))]
[JsonSerializable(typeof(Charging))]
[JsonSerializable(typeof(ArtifactStore.Meta))]
[JsonSerializable(typeof(Journal.Envelope))]
[JsonSerializable(typeof(Journal.Frame))]
[JsonSerializable(typeof(Journal.Cursor))]
[JsonSerializable(typeof(AnthropicMessagesWire.Thought[]))]
[JsonSerializable(typeof(SuggestionRecord))]
[JsonSerializable(typeof(TodoItem[]))]
[JsonSerializable(typeof(ReadResult))]
[JsonSerializable(typeof(MethodFact))]
[JsonSerializable(typeof(Completion))]
[JsonSerializable(typeof(Turn))]
[JsonSerializable(typeof(Line[]))]
[JsonSerializable(typeof(HarnessTable))]
[JsonSerializable(typeof(ProjectPlanDraft))]
[JsonSerializable(typeof(ProjectPlanRecord))]
[JsonSerializable(typeof(ProjectBrowser.Content))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonObject[]))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonElement))]
// Digest payloads
[JsonSerializable(typeof(WorkspaceScopePayload))]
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
[JsonSerializable(typeof(BrowserUnavailableView))]
[JsonSerializable(typeof(BrowserFilesView))]
[JsonSerializable(typeof(BrowserFailureView))]
[JsonSerializable(typeof(BrowserFindUnavailableView))]
[JsonSerializable(typeof(BrowserFindResultsView))]
[JsonSerializable(typeof(ProviderDirectoryView))]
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
