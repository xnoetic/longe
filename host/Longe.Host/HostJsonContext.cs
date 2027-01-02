using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Longe.Core;
using Longe.Terminal;

namespace Longe.Host;

internal sealed record WorktreePreviewPayload(WorktreeCandidateView[] Worktrees, bool DryRun);
internal sealed record EndpointRecord(int Port, string Instance);
internal sealed record ErrorPayload(string Code);
internal sealed record ErrorDetailPayload(string Code, JsonElement Detail);
internal sealed record HealthPayload(bool Ok, string Environment, string Instance, string? Version, string Revision, string? Proof);
internal sealed record WhoAmIPayload(string Subject, string Environment, string Instance, string Client);
internal sealed record WindowRegistration(string WindowId, int WindowCount);
internal sealed record WindowClosed(int WindowCount);
internal sealed record TicketPayload(string Ticket);
internal sealed record FreezePayload(string Text, int Lines, int Bytes);
internal sealed record PickerPayload(string Prompt);
internal sealed record PipeHandoff(int Port, string Instance, string Version, string Ticket);
internal sealed record StartupErrorPayload(string Error, bool ReadOnly, string Message);
internal sealed record StopPayload(int Requested, int Remaining);
internal sealed record PendingOpPayload(string Key, string Name, string? Action);
internal sealed record ActiveTerminalPayload(string Id, string Shell, string Folder, string? Workspace);
internal sealed record TaskStatusPayload(Longe.Agent.ActiveTaskSummary[] ActiveTasks, PendingOpPayload[] PendingOps,
    ActiveTerminalPayload[] ActiveTerminals, bool CanQuitImmediately);
internal sealed record OkPayload(bool Ok);
internal sealed record FolderPayload(string Folder);
internal sealed record RootPayload(string Root);
internal sealed record TextPayload(string Text);
internal sealed record CallDataPayload(string Text, long Revision);
internal sealed record ViewRegisteredPayload(ViewSummary View, string Ticket);
internal sealed record ShelfItemPayload(
    string Id, string PackageId, string Name, string Version, string[] Capabilities,
    string? Agent, bool? Ready, string? Destination);
internal sealed record TerminalListPayload(
    IReadOnlyList<ShellChoice> Shells, string? Shell, AssistView Assist, string Home);
internal sealed record TerminalShellUpdatedPayload(string? Shell, IReadOnlyList<ShellChoice> Shells);
internal sealed record TerminalActionPayload(string Action);
internal sealed record TerminalEnablePayload(string Action, string? Model, string? Destination);
internal sealed record TerminalFolderQueryPayload(string Session);
internal sealed record UsageErrorDetailPayload(string Code, string Message);
internal sealed record UsageErrorPayload(string Code, string Message, UsageErrorDetailPayload Error);
internal sealed record WiringMessage(
    string Op, string? Session = null, string? Page = null, string? Key = null,
    long Generation = 0, string? Token = null, long Id = 0, string? Interface = null,
    string? Operation = null, string? Input = null, string? Connection = null, string? Output = null);
internal sealed record WiringFrame(
    string Kind, string? Page = null, long? Id = null, string? Interface = null,
    string? Operation = null, string? Input = null, string? Output = null, string? Error = null,
    string? CallerIdentity = null);
internal sealed record NoteCapturePrepareInput(string Session, long AnswerSeq);
internal sealed record NoteCaptureSourceAppView(string ProviderIdentity, string AppName, string Publisher);
internal sealed record NoteCapturePrepareResponse(
    bool Ok,
    bool TooLarge,
    string ShiyeState,
    string? ShiyeKey,
    string ShiyeName,
    string ShiyePublisher,
    bool Incognito,
    string TargetBookLabel,
    string? SourceKey,
    NoteCaptureSourceAppView[] UnsharedSources);
internal sealed record NoteCaptureExecuteInput(
    string Session,
    long AnswerSeq,
    bool ConfirmInstall = false,
    bool ConfirmEnable = false,
    bool ConfirmWire = false,
    bool ConfirmUnsharedSources = false,
    bool ConfirmIncognito = false);
internal sealed record NoteCaptureExecuteResponse(string Status, string Pointer, string ShiyeKey);
internal sealed record CalendarReminderResolveInput(string Id, string Action);
internal sealed record CalendarProposeReminderWire(
    string Title,
    string Date,
    string Time,
    string Notes,
    string Recurrence,
    int? LunarMonth,
    int? LunarDay,
    bool? LunarLeap,
    string? SessionPointer,
    string DedupeKey,
    string SourceLabel,
    bool AutoAccept);
internal sealed record CalendarResolveReminderWire(string Id, string Action);
internal sealed record CalendarSearchJournalWire(string Query, string? FromDate, string? ToDate, int Limit, string MaxSensitivity);
internal sealed record CalendarRecordMemoryLinkWire(string Date, string MemoryId, string Excerpt, string Category, string? MomentId);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    NumberHandling = JsonNumberHandling.Strict,
    RespectRequiredConstructorParameters = true)]
// Host-local DTOs
[JsonSerializable(typeof(Team.TeamLocalStatus))]
[JsonSerializable(typeof(Team.TeamLocalText))]
[JsonSerializable(typeof(Team.TeamDecisionCancelled))]
[JsonSerializable(typeof(Team.TeamFailure))]
[JsonSerializable(typeof(Team.TeamConnect))]
[JsonSerializable(typeof(Team.TeamPrivateTurn))]
[JsonSerializable(typeof(Team.TeamSnapshot))]
[JsonSerializable(typeof(Team.TeamPreview))]
[JsonSerializable(typeof(Team.TeamReview))]
[JsonSerializable(typeof(Longe.Agent.Core.Team.TeamInviteIssueResponse))]
[JsonSerializable(typeof(Longe.Agent.Core.Team.TeamSlotView))]
[JsonSerializable(typeof(Longe.Agent.Core.Team.TeamMemberView))]
[JsonSerializable(typeof(Longe.Agent.Core.Team.TeamSharedObjectView))]
[JsonSerializable(typeof(Longe.Agent.Core.Team.TeamParticipationPolicyDto))]
[JsonSerializable(typeof(Team.TeamRoutes.Decision), TypeInfoPropertyName = "TeamRouteDecision")]
[JsonSerializable(typeof(Team.TeamRoutes.Target), TypeInfoPropertyName = "TeamRouteTarget")]
[JsonSerializable(typeof(Team.TeamRoutes.Quote), TypeInfoPropertyName = "TeamRouteQuote")]
[JsonSerializable(typeof(Team.TeamRoutes.ObjectKey), TypeInfoPropertyName = "TeamRouteObjectKey")]
[JsonSerializable(typeof(Team.TeamRoutes.Policy), TypeInfoPropertyName = "TeamRoutePolicy")]
[JsonSerializable(typeof(Team.TeamRoutes.Empty), TypeInfoPropertyName = "TeamRouteEmpty")]
[JsonSerializable(typeof(RemoteAccessState))]
[JsonSerializable(typeof(RemoteHostIdentityRecord))]
[JsonSerializable(typeof(RemoteDaemonConfigRecord))]
[JsonSerializable(typeof(RemoteDaemonDeviceRecord))]
[JsonSerializable(typeof(RemoteDaemonDeviceRecord[]))]
[JsonSerializable(typeof(RemoteDaemonLedgerState))]
[JsonSerializable(typeof(RemoteDaemonNotice))]
[JsonSerializable(typeof(RemoteDaemonNotice[]))]
[JsonSerializable(typeof(RemotePingPayload))]
[JsonSerializable(typeof(RemotePairHelloInput))]
[JsonSerializable(typeof(RemotePairHelloResponse))]
[JsonSerializable(typeof(RemotePairFinishInput))]
[JsonSerializable(typeof(RemotePairFinishEnvelope))]
[JsonSerializable(typeof(RemotePairFinishResponse))]
[JsonSerializable(typeof(RemoteAuthChallengeInput))]
[JsonSerializable(typeof(RemoteAuthChallengeResponse))]
[JsonSerializable(typeof(RemoteAuthVerifyInput))]
[JsonSerializable(typeof(RemoteAuthVerifyResponse))]
[JsonSerializable(typeof(RemoteCapabilityProjection))]
[JsonSerializable(typeof(RemoteHostView))]
[JsonSerializable(typeof(RemoteDaemonActiveSessionView))]
[JsonSerializable(typeof(RemoteDaemonActiveSessionView[]))]
[JsonSerializable(typeof(RemoteDaemonPendingPairingView))]
[JsonSerializable(typeof(RemoteDaemonStatusView))]
[JsonSerializable(typeof(RemoteDaemonEnableInput))]
[JsonSerializable(typeof(RemoteDaemonDisableInput))]
[JsonSerializable(typeof(RemoteDaemonPairInput))]
[JsonSerializable(typeof(RemoteDaemonPairTicketView))]
[JsonSerializable(typeof(RemoteDaemonPairConfirmInput))]
[JsonSerializable(typeof(RemoteDaemonDeviceUpdateInput))]
[JsonSerializable(typeof(RemoteDaemonRevokePreviewView))]
[JsonSerializable(typeof(RemoteDaemonRevokeInput))]
[JsonSerializable(typeof(RemotePreservedCommandsView))]
[JsonSerializable(typeof(RemoteDaemonDisconnectAllInput))]
[JsonSerializable(typeof(RemoteDaemonCompromisedResultView))]
[JsonSerializable(typeof(RemoteWorkbenchRequest))]
[JsonSerializable(typeof(RemoteProjectsReply))]
[JsonSerializable(typeof(Longe.Agent.RemoteProjectSummary))]
[JsonSerializable(typeof(Longe.Agent.RemoteProjectSummary[]))]
[JsonSerializable(typeof(RemoteStreamClientMessage))]
[JsonSerializable(typeof(RemoteEventsSubscription))]
[JsonSerializable(typeof(RemoteEventsSubscription[]))]
[JsonSerializable(typeof(RemoteEventsRequest))]
[JsonSerializable(typeof(RemoteStreamServerFrame))]
[JsonSerializable(typeof(RemoteEnabledInput))]
[JsonSerializable(typeof(RemotePairInput))]
[JsonSerializable(typeof(RemoteConfirmCardInput))]
[JsonSerializable(typeof(RemoteStatus))]
[JsonSerializable(typeof(RemoteTicketReply))]
[JsonSerializable(typeof(RemoteCardReply))]
[JsonSerializable(typeof(RemoteTransportError))]
[JsonSerializable(typeof(RemoteDenied))]
[JsonSerializable(typeof(RemoteChallenge))]
[JsonSerializable(typeof(RemoteSummary))]
[JsonSerializable(typeof(RemoteGrant))]
[JsonSerializable(typeof(RemoteCapabilities))]
[JsonSerializable(typeof(ReferenceRoutes.PointerPayload))]
[JsonSerializable(typeof(ReferenceRoutes.PointerRequest))]
[JsonSerializable(typeof(ReferenceRoutes.ResolveBody))]
[JsonSerializable(typeof(Longe.Agent.Core.References.ReferenceResolveResponse))]
[JsonSerializable(typeof(WorktreePreviewPayload))]
[JsonSerializable(typeof(RailGroupView))]
[JsonSerializable(typeof(ResourceListInput))]
[JsonSerializable(typeof(ResourceContainerInput))]
[JsonSerializable(typeof(ResourceItemInput))]
[JsonSerializable(typeof(CalendarSummaryReminderView))]
[JsonSerializable(typeof(CalendarSummaryView))]
[JsonSerializable(typeof(CalendarWiringStatus))]
[JsonSerializable(typeof(LedgerCalendarStatusView))]
[JsonSerializable(typeof(LedgerCalendarSyncResult))]
[JsonSerializable(typeof(AgentAccessContainerView))]
[JsonSerializable(typeof(AgentAccessEntryView))]
[JsonSerializable(typeof(AgentAccessAgentView))]
[JsonSerializable(typeof(AgentAccessSnapshotView))]
[JsonSerializable(typeof(AgentAccessModeInput))]
[JsonSerializable(typeof(AgentContainerAccessInput))]
[JsonSerializable(typeof(AgentTurnOffUnusedInput))]
[JsonSerializable(typeof(CalendarReminderResolveInput))]
[JsonSerializable(typeof(CalendarProposeReminderWire))]
[JsonSerializable(typeof(CalendarResolveReminderWire))]
[JsonSerializable(typeof(CalendarSearchJournalWire))]
[JsonSerializable(typeof(CalendarRecordMemoryLinkWire))]
[JsonSerializable(typeof(Longe.Agent.CalendarMemoryCreateInput))]
[JsonSerializable(typeof(Longe.Agent.CalendarMemoryCreateResult))]
[JsonSerializable(typeof(Longe.Agent.CalendarFootprintSession))]
[JsonSerializable(typeof(Longe.Agent.CalendarFootprintMemory))]
[JsonSerializable(typeof(Longe.Agent.CalendarFootprintView))]
[JsonSerializable(typeof(Longe.Agent.CalendarReminderItemView))]
[JsonSerializable(typeof(Longe.Agent.CalendarResolveResult))]
[JsonSerializable(typeof(CalendarVibeAccountInfo))]
[JsonSerializable(typeof(CalendarVibeAccountInfo[]))]
[JsonSerializable(typeof(CalendarVibeStatusView))]
[JsonSerializable(typeof(CalendarVibePersonInput))]
[JsonSerializable(typeof(CalendarVibePersonInput[]))]
[JsonSerializable(typeof(CalendarVibeFilterInput))]
[JsonSerializable(typeof(CalendarVibeQueryInput))]
[JsonSerializable(typeof(CalendarVibeOpenInput))]
[JsonSerializable(typeof(CalendarVibeOpenResult))]
[JsonSerializable(typeof(CalendarVibeAccountStatus))]
[JsonSerializable(typeof(CalendarVibeAccountStatus[]))]
[JsonSerializable(typeof(CalendarVibeItem))]
[JsonSerializable(typeof(CalendarVibeItem[]))]
[JsonSerializable(typeof(CalendarVibePersonSummary))]
[JsonSerializable(typeof(CalendarVibePersonSummary[]))]
[JsonSerializable(typeof(CalendarVibeRepoSummary))]
[JsonSerializable(typeof(CalendarVibeRepoSummary[]))]
[JsonSerializable(typeof(CalendarVibeSummary))]
[JsonSerializable(typeof(CalendarVibeQueryResult))]
[JsonSerializable(typeof(CalendarVibeRawItem))]
[JsonSerializable(typeof(CalendarVibeRawItem[]))]
[JsonSerializable(typeof(CalendarVibeAccountCacheEntry))]
[JsonSerializable(typeof(ResourceItemRangeInput))]
[JsonSerializable(typeof(ResourceSearchInput))]
[JsonSerializable(typeof(ResourceWriteProposeInput))]
[JsonSerializable(typeof(ResourceWriteApplyInput))]
[JsonSerializable(typeof(BuiltinServices.Parcel))]
[JsonSerializable(typeof(LocalServer.Exchange))]
[JsonSerializable(typeof(LocalServer.ShutdownRequest))]
[JsonSerializable(typeof(HostLifecycleSnapshot))]
[JsonSerializable(typeof(EndpointRecord))]
[JsonSerializable(typeof(ErrorPayload))]
[JsonSerializable(typeof(ErrorDetailPayload))]
[JsonSerializable(typeof(HealthPayload))]
[JsonSerializable(typeof(WhoAmIPayload))]
[JsonSerializable(typeof(TicketPayload))]
[JsonSerializable(typeof(SessionGrant))]
[JsonSerializable(typeof(FreezePayload))]
[JsonSerializable(typeof(RearviewSummary))]
[JsonSerializable(typeof(AppWorkerRoutes.WorkerRetry))]
[JsonSerializable(typeof(WorkerView))]
[JsonSerializable(typeof(PickerPayload))]
[JsonSerializable(typeof(PipeHandoff))]
[JsonSerializable(typeof(StartupErrorPayload))]
[JsonSerializable(typeof(StopPayload))]
[JsonSerializable(typeof(TaskStatusPayload))]
[JsonSerializable(typeof(PipeFrame))]
[JsonSerializable(typeof(OkPayload))]
[JsonSerializable(typeof(FolderPayload))]
[JsonSerializable(typeof(RootPayload))]
[JsonSerializable(typeof(TextPayload))]
[JsonSerializable(typeof(CallDataPayload))]
[JsonSerializable(typeof(ViewRegisteredPayload))]
[JsonSerializable(typeof(ShelfItemPayload))]
[JsonSerializable(typeof(Longe.Agent.CommandEnvironmentView))]
[JsonSerializable(typeof(ShelfItemPayload[]))]
[JsonSerializable(typeof(DeskRoutes.Pick))]
[JsonSerializable(typeof(BuiltinServices.Distribution))]
[JsonSerializable(typeof(ShellPreferences))]
[JsonSerializable(typeof(ShellPreferencesPatch))]
[JsonSerializable(typeof(AppUiStyleView))]
[JsonSerializable(typeof(AppUiStylePatch))]
[JsonSerializable(typeof(RailView))]
[JsonSerializable(typeof(StorageScanInput))]
[JsonSerializable(typeof(StorageCleanInput))]
[JsonSerializable(typeof(StorageLastCleanup))]
[JsonSerializable(typeof(StorageOverview))]
[JsonSerializable(typeof(StorageCategorySummary))]
[JsonSerializable(typeof(ArchivedAttachmentCandidate))]
[JsonSerializable(typeof(StorageScanResult))]
[JsonSerializable(typeof(StorageCleanResult))]
[JsonSerializable(typeof(StorageAuditResult))]
[JsonSerializable(typeof(StorageDeleteSessionInput))]
[JsonSerializable(typeof(StorageDeleteSessionResult))]
[JsonSerializable(typeof(TerminalPreferences))]
[JsonSerializable(typeof(TerminalProject))]
[JsonSerializable(typeof(OpenTerminal))]
[JsonSerializable(typeof(TerminalInput))]
[JsonSerializable(typeof(TerminalSize))]
[JsonSerializable(typeof(TerminalClaim))]
[JsonSerializable(typeof(TerminalRef))]
[JsonSerializable(typeof(TerminalSources))]
[JsonSerializable(typeof(TerminalShellChoice))]
[JsonSerializable(typeof(TerminalModel))]
[JsonSerializable(typeof(TerminalListPayload))]
[JsonSerializable(typeof(TerminalShellUpdatedPayload))]
[JsonSerializable(typeof(TerminalActionPayload))]
[JsonSerializable(typeof(TerminalEnablePayload))]
[JsonSerializable(typeof(TerminalFolderQueryPayload))]
[JsonSerializable(typeof(TerminalView))]
[JsonSerializable(typeof(AssistView))]
[JsonSerializable(typeof(TerminalFrame))]
[JsonSerializable(typeof(ShellChoice))]
[JsonSerializable(typeof(UsageErrorDetailPayload))]
[JsonSerializable(typeof(UsageErrorPayload))]
[JsonSerializable(typeof(WiringMessage))]
[JsonSerializable(typeof(WiringFrame))]
[JsonSerializable(typeof(SurfaceRequest))]
[JsonSerializable(typeof(SurfaceInfo))]
[JsonSerializable(typeof(SurfaceSummary))]
[JsonSerializable(typeof(SurfaceDetail))]
[JsonSerializable(typeof(SurfacePacked))]
[JsonSerializable(typeof(SurfaceList))]
[JsonSerializable(typeof(SurfaceBoard[]))]
[JsonSerializable(typeof(SurfaceTargets))]
[JsonSerializable(typeof(SurfaceDelivery))]
[JsonSerializable(typeof(SurfaceDelivered))]
[JsonSerializable(typeof(KeptSurfaces))]
[JsonSerializable(typeof(NoteCapturePrepareInput))]
[JsonSerializable(typeof(NoteCaptureSourceAppView))]
[JsonSerializable(typeof(NoteCapturePrepareResponse))]
[JsonSerializable(typeof(NoteCaptureExecuteInput))]
[JsonSerializable(typeof(NoteCaptureExecuteResponse))]
// Core DTOs flowing through Host HTTP endpoints
[JsonSerializable(typeof(CenterView))]
[JsonSerializable(typeof(StorageHealthSnapshot))]
[JsonSerializable(typeof(CatalogueEntry))]
[JsonSerializable(typeof(CatalogueEntry[]))]
[JsonSerializable(typeof(AppSummary))]
[JsonSerializable(typeof(AppLabel))]
[JsonSerializable(typeof(AppSource))]
[JsonSerializable(typeof(AppRewrite))]
[JsonSerializable(typeof(ApplicationManifest))]
[JsonSerializable(typeof(ServiceRequest))]
[JsonSerializable(typeof(SignedBundle))]
[JsonSerializable(typeof(Receipt))]
[JsonSerializable(typeof(Preview))]
[JsonSerializable(typeof(PackView))]
[JsonSerializable(typeof(PackRequest))]
[JsonSerializable(typeof(Packed))]
[JsonSerializable(typeof(Decision))]
[JsonSerializable(typeof(TrialPage))]
[JsonSerializable(typeof(VoidRequest))]
[JsonSerializable(typeof(OpenedApplication))]
[JsonSerializable(typeof(AppCall))]
[JsonSerializable(typeof(AppScratchpadRequest))]
[JsonSerializable(typeof(AppScratchpadResult))]
[JsonSerializable(typeof(ViewsSnapshot))]
[JsonSerializable(typeof(ViewSummary))]
[JsonSerializable(typeof(LayoutDocument))]
[JsonSerializable(typeof(WorkspaceLayoutSettings.LayoutDocumentWire))]
[JsonSerializable(typeof(LayoutSaveRequest))]
[JsonSerializable(typeof(LayoutRestoreRequest))]
[JsonSerializable(typeof(LayoutRestoreResult))]
[JsonSerializable(typeof(WindowRegistration))]
[JsonSerializable(typeof(WindowClosed))]
[JsonSerializable(typeof(WindowPresenceCloseRequest))]
[JsonSerializable(typeof(WindowLeaveSummary))]
[JsonSerializable(typeof(ViewOpenRequest))]
[JsonSerializable(typeof(ViewCloseRequest))]
[JsonSerializable(typeof(WiringView))]
[JsonSerializable(typeof(WorkbenchModulesView))]
[JsonSerializable(typeof(WiringChange))]
[JsonSerializable(typeof(WiringConnection))]
[JsonSerializable(typeof(WiringConnection[]))]
[JsonSerializable(typeof(Draft))]
[JsonSerializable(typeof(LegacyShiyeBookSummary))]
[JsonSerializable(typeof(LegacyShiyeSourceView))]
[JsonSerializable(typeof(ShiyeMigrationTargetView))]
[JsonSerializable(typeof(ShiyeMigrationStatusView))]
[JsonSerializable(typeof(ShiyeMigrateRequest))]
[JsonSerializable(typeof(ShiyeMigrateResult))]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(IncompatibleContractDetail))]
[JsonSerializable(typeof(DataVersionChangedDetail))]
[JsonSerializable(typeof(TakeoverLine))]
[JsonSerializable(typeof(TakeoverLine[]))]
[JsonSerializable(typeof(DependencyIssue))]
[JsonSerializable(typeof(DependencyIssue[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(ConfirmRule))]
[JsonSerializable(typeof(ConfirmRule[]))]
[JsonSerializable(typeof(ManifestGraphQlQuery))]
[JsonSerializable(typeof(ManifestGraphQlQuery[]))]
[JsonSerializable(typeof(WeakenedConfirmItem))]
[JsonSerializable(typeof(WeakenedConfirmItem[]))]
[JsonSerializable(typeof(GitHubInstallationSummary))]
[JsonSerializable(typeof(GitHubInstallationSummary[]))]
[JsonSerializable(typeof(GitHubInstallationsView))]
[JsonSerializable(typeof(GitHubEraseMarkerLedger))]
[JsonSerializable(typeof(GitHubDraftCountView))]
[JsonSerializable(typeof(GitHubActionInput))]
[JsonSerializable(typeof(GitHubActionExecuteRequest))]
[JsonSerializable(typeof(GitHubActionProposeRequest))]
[JsonSerializable(typeof(GitHubActionConfirmRequest))]
[JsonSerializable(typeof(GitHubActionCancelRequest))]
[JsonSerializable(typeof(GitHubActionReconcileRequest))]
[JsonSerializable(typeof(GitHubActionTicketView))]
[JsonSerializable(typeof(GitHubActionTicketView[]))]
[JsonSerializable(typeof(GitHubActionResultView))]
[JsonSerializable(typeof(GitHubActionRecordView))]
[JsonSerializable(typeof(GitHubActionRecordView[]))]
[JsonSerializable(typeof(GitHubActionPendingView))]
[JsonSerializable(typeof(PersistedGitHubActionRecord))]
[JsonSerializable(typeof(PersistedGitHubActionRecord[]))]
[JsonSerializable(typeof(GitHubActionLedgerRecord))]
[JsonSerializable(typeof(GitHubMaterialPrepareRequest))]
[JsonSerializable(typeof(GitHubMaterialPrepareView))]
[JsonSerializable(typeof(GitHubMergeGhCheckView))]
[JsonSerializable(typeof(NetworkDestination))]
[JsonSerializable(typeof(NetworkDestination[]))]
[JsonSerializable(typeof(WidenedPathItem))]
[JsonSerializable(typeof(WidenedMethodItem))]
[JsonSerializable(typeof(NetworkWidening))]
[JsonSerializable(typeof(AppNetworkRequest))]
[JsonSerializable(typeof(AppNetworkResponse))]
[JsonSerializable(typeof(NetworkDiagnosticRecord))]
[JsonSerializable(typeof(NetworkDiagnosticsView))]
[JsonSerializable(typeof(LoopbackAllowlistView))]
[JsonSerializable(typeof(LoopbackAllowlistChange))]
[JsonSerializable(typeof(AccountSlot))]
[JsonSerializable(typeof(AccountSlot[]))]
[JsonSerializable(typeof(NormalizedAccountSlot))]
[JsonSerializable(typeof(NormalizedAccountSlot[]))]
[JsonSerializable(typeof(WidenedAccountScopesItem))]
[JsonSerializable(typeof(WidenedAccountPathsItem))]
[JsonSerializable(typeof(WidenedAccountMethodsItem))]
[JsonSerializable(typeof(ChangedAccountIdentityItem))]
[JsonSerializable(typeof(AccountWidening))]
[JsonSerializable(typeof(AccountStatusView))]
[JsonSerializable(typeof(AccountStatusRequest))]
[JsonSerializable(typeof(AccountConsentPromptView))]
[JsonSerializable(typeof(AccountAppGrantView))]
[JsonSerializable(typeof(AccountGroupView))]
[JsonSerializable(typeof(AccountLoginStatusView))]
[JsonSerializable(typeof(AccountsStateView))]
[JsonSerializable(typeof(AccountTargetRequest))]
[JsonSerializable(typeof(AccountSignOutRequest))]
[JsonSerializable(typeof(AccountLoginStartResponse))]
[JsonSerializable(typeof(AccountSignOutResult))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Longe.Agent.TransferPreviewRequest))]
[JsonSerializable(typeof(Longe.Agent.TransferApproveRequest))]
[JsonSerializable(typeof(Longe.Agent.TransferSessionView))]
[JsonSerializable(typeof(M3Routes.TransferIdInput))]
[JsonSerializable(typeof(M3Routes.TransferRejectInput))]
[JsonSerializable(typeof(M3Routes.TransferRecomputeInput))]
[JsonSerializable(typeof(ManuscriptTypesetStatusInput))]
[JsonSerializable(typeof(ManuscriptTypesetConsentInput))]
[JsonSerializable(typeof(ManuscriptTypesetRunInput))]
[JsonSerializable(typeof(ManuscriptTypesetStatusView))]
[JsonSerializable(typeof(ManuscriptTypesetIssue))]
[JsonSerializable(typeof(ManuscriptTypesetPreview))]
[JsonSerializable(typeof(ManuscriptTypesetResult))]
[JsonSerializable(typeof(PublishGroupOption))]
[JsonSerializable(typeof(PublishReceiptGroup))]
[JsonSerializable(typeof(PublishReceiptView))]
[JsonSerializable(typeof(PublishPreflightInput))]
[JsonSerializable(typeof(PublishPreflightView))]
[JsonSerializable(typeof(PublishExecuteInput))]
[JsonSerializable(typeof(PublishUnknownDetail))]
[JsonSerializable(typeof(PublishExecuteResult))]
[JsonSerializable(typeof(PublishReconcileInput))]
[JsonSerializable(typeof(PublishReconcileResult))]
[JsonSerializable(typeof(PublishCancelInput))]
[JsonSerializable(typeof(PublishGroupsPrepareInput))]
[JsonSerializable(typeof(PublishGroupsPrepareView))]
[JsonSerializable(typeof(PublishGroupsExecuteInput))]
[JsonSerializable(typeof(PublishWithdrawPrepareInput))]
[JsonSerializable(typeof(PublishWithdrawPrepareView))]
[JsonSerializable(typeof(PublishWithdrawExecuteInput))]
[JsonSerializable(typeof(PublishActionResult))]
[JsonSerializable(typeof(RemotePendingReply))]
[JsonSerializable(typeof(Longe.Agent.RemoteApproveInput))]
[JsonSerializable(typeof(Longe.Agent.RemotePendingApprovalView))]
[JsonSerializable(typeof(Longe.Agent.RemoteApproveResultView))]
[JsonSerializable(typeof(LocalProjectAddInput))]
[JsonSerializable(typeof(LocalProjectAddReply))]
[JsonSerializable(typeof(LocalProjectRemoveInput))]
[JsonSerializable(typeof(LocalModelKeySetInput))]
[JsonSerializable(typeof(LocalModelKeyClearInput))]
[JsonSerializable(typeof(KnownRemoteHostRecord))]
[JsonSerializable(typeof(KnownRemoteHostRecord[]))]
[JsonSerializable(typeof(KnownHostsLedgerFile))]
[JsonSerializable(typeof(KnownRemoteHostStatusView))]
[JsonSerializable(typeof(KnownRemoteHostStatusView[]))]
[JsonSerializable(typeof(KnownHostsListReply))]
[JsonSerializable(typeof(RemoteClientPairInput))]
[JsonSerializable(typeof(RemoteClientAddressUpdateInput))]
[JsonSerializable(typeof(Longe.Agent.SubanAgentDescriptor))]
[JsonSerializable(typeof(Longe.Agent.SubanAgentDescriptor[]))]
[JsonSerializable(typeof(SubanRecentAgentEntry))]
[JsonSerializable(typeof(SubanRecentAgentEntry[]))]
[JsonSerializable(typeof(SubanAgentCacheState))]
[JsonSerializable(typeof(SubanAgentsStateResponse))]
[JsonSerializable(typeof(SubanAgentPreferenceInput))]
[JsonSerializable(typeof(NoteSubanTypesetInput))]
[JsonSerializable(typeof(PersistedNoteSubanPayload))]
[JsonSerializable(typeof(NoteSubanTypesetResponse))]
internal sealed partial class HostJsonContext : JsonSerializerContext
{
    private static HostJsonContext? strictInstance;
    private static HostJsonContext? compactInstance;
    private static HostJsonContext? pipeInstance;
    private static HostJsonContext? webInstance;

    internal static HostJsonContext Strict => strictInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    });

    internal static HostJsonContext Compact => compactInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });

    // Shell and Host ship separately; an additive frame field must not break the other side.
    internal static HostJsonContext Pipe => pipeInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });

    internal static HostJsonContext Web => webInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    internal static JsonTypeInfo ResolveStrict(Type type) =>
        Strict.GetTypeInfo(type)
        ?? CoreJsonContext.Strict.GetTypeInfo(type)
        ?? throw new NotSupportedException($"Type '{type.FullName}' is not registered in HostJsonContext or CoreJsonContext.");

    internal static JsonTypeInfo ResolveCompact(Type type) =>
        Compact.GetTypeInfo(type)
        ?? CoreJsonContext.Strict.GetTypeInfo(type)
        ?? throw new NotSupportedException($"Type '{type.FullName}' is not registered in HostJsonContext Compact or CoreJsonContext.");
}
