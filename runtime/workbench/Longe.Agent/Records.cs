using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;
using Longe.LocalStorage;

namespace Longe.Agent;

// These fields are supplied by the composition root, never by an application or a model.
public sealed record DeskBinding(string Identity, string Store, long Generation, string PackageHash,
    string[] Services, string EditorVersion, Func<Action,CancellationToken,Task> AtBoundary,
    string? EffectStore=null, ProviderStore? Providers=null, IReadOnlyList<string>? Owners=null)
{
    internal IStorageGate Space=>Storage ?? OpenStorage.Instance;
    public IStorageGate? Storage { get; init; }
    // R-51..R-55 (#225). Optional closed-vocabulary local Rearview sink; never enters model context.
    internal IRearviewSink Trace=>Rearview ?? NullRearviewSink.Instance;
    public IRearviewSink? Rearview { get; init; }
    // D-83, #153. Explicitly owner-authorized user-level instruction directory from Host trusted settings.
    // Null/empty means unconfigured; AgentDesk never reads env vars or scans ~/.claude / ~/.agents.
    public Func<string?>? UserInstructionsDir { get; init; }
    // R-50, R-53, D-101. Package ids of the applications running now, and the agent the owner chose to keep the
    // desk. Only the Host fills these in, and only for the bundled workbench.
    public Func<IReadOnlyCollection<string>>? RunningApps { get; init; }
    public Func<string?>? Steward { get; init; }
    // M6 #136, D-105. Host-trusted bridge for longe.resource.read@1 wired providers.
    public IExternalResourceBridge? ExternalResources { get; init; }
    // D-121. Host-trusted bridge for bundled Calendar reminders & journal search.
    public ICalendarBridge? Calendar { get; init; }
    public ILibrarySource? LibrarySource { get; init; }
    // #228, #334, Host R-56..R-59, R-87. Optional structured reference resolver, live extension registry provider, and model sensitivity cap.
    public ReferenceRegistry? ReferenceRegistry { get; init; }
    public Func<ReferenceRegistry>? ReferenceRegistryProvider { get; init; }
    public Func<ParsedReference, (ReferenceAccessContext Context, ReferenceTargetObject Target)?>? ReferenceResolver { get; init; }
    public Func<string, bool, SensitivityLevel>? ModelMaxSensitivity { get; init; }
    // D-108 (#273, #274). Live runtime guard & stream watchdog thresholds from Host trusted settings.
    public Func<Longe.Agent.Core.AgentGuardSettings>? GuardSettings { get; init; }
    // D-149, R-10, R-22. True only when the Host verified both the publisher identity and exact
    // digest of its bundled workbench catalogue entry. Never supplied by an application or model.
    public bool BundledWorkbench { get; init; }
}
// R-8, D-41, D-59. Only the Host names this place, and only for the workbench bundled with it. Earlier lists
// the partitions the same bundled workbench used under older development signatures.
public sealed record ProviderStore(string Folder, IReadOnlyList<EarlierStore> Earlier);
public sealed record EarlierStore(string Identity, string Store);

internal static class Wire
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive=false, AllowDuplicateProperties=false, MaxDepth=24,
        RespectRequiredConstructorParameters=true, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        NumberHandling=JsonNumberHandling.Strict, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull,
        Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters={new AccessModeJson()},
        TypeInfoResolver=AgentJsonContext.Default
    };
    internal static readonly UTF8Encoding Utf8 = new(false,true);
    internal static string Text(object item)=>
        JsonSerializer.Serialize(item,AgentJsonContext.GetStrictTypeInfo(item.GetType()));
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string Digest(object item)=>
        Hash(JsonSerializer.SerializeToUtf8Bytes(item,AgentJsonContext.GetStrictTypeInfo(item.GetType())));
    internal static string Id() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    internal static bool ValidId(string? v) => v is { Length:32 } && v.All(char.IsAsciiHexDigitLower);
    internal static string RequireId(string? v) => ValidId(v) ? v! : throw new DeskError("BAD_INPUT");
    internal static T Input<T>(this JsonElement value) where T:class
    {
        var info=AgentJsonContext.GetStrictTypeInfo<T>();
        try { return value.Deserialize(info) ?? throw new DeskError("BAD_INPUT"); }
        catch (JsonException) { throw new DeskError("BAD_INPUT"); }
    }
    internal static string Plain(string? text, int max, bool empty=false)
    {
        if (text == null || text.Length>max || (!empty && string.IsNullOrWhiteSpace(text)) || text.Contains('\0'))
            throw new DeskError("BAD_INPUT");
        _ = Utf8.GetByteCount(text);
        return text;
    }

    // System-owned aliases on macOS are normalized once. Do not resolve a user-selected symlink.
    internal static string Absolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.Split('/').Any(p=>p is "." or "..") || path.Any(char.IsControl))
            throw new DeskError("BAD_PATH");
        if (OperatingSystem.IsMacOS() && (path.StartsWith("/var/",StringComparison.Ordinal) ||
            path.StartsWith("/tmp/",StringComparison.Ordinal))) path="/private"+path;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    internal static void Write(string path, byte[] bytes, bool newOnly=false) =>
        AtomicFile.WriteAsync(path,(s,ct)=>s.WriteAsync(bytes,ct),
            AtomicFilePermissions.OwnerOnly,newOnly ? AtomicFileTargetExpectation.Missing :
            AtomicFileTargetExpectation.Any).AsTask().GetAwaiter().GetResult();

    internal static byte[] Read(string path, int max)
    {
        var identity=OwnerOnlyPath.CaptureFile(path,false);
        using var input=RegularFileReader.OpenRead(path);
        OwnerOnlyPath.ValidateFile(input,identity,false);
        if (input.Length>max) throw new DeskError("LIMIT");
        byte[] contents=new byte[(int)input.Length];
        input.ReadExactly(contents);
        if (input.ReadByte()!=-1) throw new DeskError("CHANGED");
        OwnerOnlyPath.ValidateFile(input,identity,false);
        return contents;
    }
}

internal sealed record SourceStamp(string Id, string Name, string Digest, bool Instruction, bool Truncated);
/// <summary>M15 #333 / #335. Authoritative provenance of one material attached to a turn (never taken from model output text).</summary>
public sealed record TurnMaterialSource(
    string ProviderIdentity,
    string ContainerId,
    string BookTitle,
    string Pointer,
    string? ProviderName = null,
    bool AuthorizedToShiye = false);
internal sealed record DocumentFact(string Id, string Target, string TargetKey, string Before,
    string After, string Binding, string Format, OperationState State);
internal sealed record Usage(int Input, int Output, int Reasoning=0, decimal? Allowance=null,
    int CacheRead=0,int Write5m=0,int Write1h=0,decimal? ListCost=null,string? BillingSource=null);
// S-10, S-17. Only the public, locally constructed part of a request is retained.
// In particular no tool payload, document body, credential or model-private field.
internal sealed record RequestInfo(Stage Stage, string Label, string Destination, bool External,
    string Instruction, string[] Tools, int Capacity, int Reserve, int MaxInput,
    int EstimatedInput, int MessageCount, string? TargetId=null, string[]? Instructions=null,
    int? EffectiveMaxTokens=null, bool? MaxTokensClamped=null, int? EffectiveMaxInput=null,
    Core.ContextReading? Context=null);
internal sealed record RequestTime(long ElapsedMs, long? FirstTextMs=null, int? InputOverrun=null, long? LocalStallMs=null);
internal sealed record Branch(string Parent,long Through,long RedactedThrough,string Title);
internal sealed record ProjectRelation(string Parent,string Child,int Distance);
internal sealed record Note(string Kind, string Text="", string? Task=null, JobState? Phase=null,
    string? Request=null, string? Fingerprint=null, string? Model=null, string? Workspace=null,
    string? Code=null, DocumentFact? Document=null, string? Step=null, Usage? Usage=null,
    SourceStamp[]? Sources=null, long[]? References=null, long? DraftVersion=null, string? Project=null,
    RequestInfo? Options=null, RequestTime? Timing=null, Branch? Origin=null, ProjectRelation[]? Links=null,
    ContextBoundary? MeterBoundary=null, RuntimeStamp? RuntimeContext=null,
    SkillStamp? Skill=null, MethodStamp? Method=null, MethodFact? Finding=null,
    TodoItem[]? Todos=null, AskItem[]? Questions=null, string? Lead=null, AttachmentStamp[]? Attachments=null,
    long? Generation=null, CapabilityStamp? Capability=null,
    AuthorizationProvenance? Provenance=null, ArtifactRef[]? Artifacts=null,
    TurnCheckpointRecord? Checkpoint=null, string? Effort=null,
    string? Executor=null, LiupeiOptions? MethodOptions=null,
    // R-34, R-41..R-43. 六辔 Agent's case ledger: names, claims, locations and digests, never evidence text.
    LiupeiCaseRecord? Liupei=null,
    // T-98, R-22, R-27 (#156). Longe Agent project plan contract draft & accepted record.
    ProjectPlanDraft? ProjectPlanDraft=null,
    ProjectPlanRecord? ProjectPlan=null,
    // D-89 (#175-#178). Workspace reconciliation, host independent verification, cold review audit/citations,
    // deviation attribution, and independent cold review triage (never enters ContextView.CanShare).
    WorkspaceDiffSummary? WorkspaceDiff=null,
    HostVerifyRecord? HostVerify=null,
    ColdReviewMeta? ColdReviewMeta=null,
    DeviationAttributionRecord? Deviation=null,
    ColdReviewTriageRecord? Triage=null,
    // M11 (#215), R-1, R-4. Reference-only memory snapshots & metadata notices (NEVER stores memory prose in .events!).
    bool? Incognito=null,
    Longe.Agent.Core.Ports.SensitivityLevel? Watermark=null,
    Longe.Agent.Core.Memory.MemorySnapshotRef[]? MemorySnapshot=null,
    MemoryNoticeRecord? MemoryNotice=null,
    // M6 #136, D-71 §7, D-105. Opaque metadata for single-resource grants (never stores note bodies).
    ResourceGrantMeta? ResourceGrant=null,
    int? CommandCursor=null,
    // M15 #338. Durable trace metadata for external write diff cards (proposer, target, digests, user decision).
    ResourceWriteCardMeta? ResourceWriteCard=null,
    // #228, Host R-58. Ordered URI pointers ONLY (never 600-char card summaries) + monotonic sensitivity watermark.
    string[]? ReferencedUris=null,
    SensitivityLevel? ReferenceWatermark=null,
    // R-3, T-94 (#277 Tier A). Short summary of an announced-but-unexecuted next step on terminal answer.
    string? AnnouncedAction=null,
    // D-108 (#273, #274, #275). Closed-set Longe-formatted summary & optional quota recovery time (NEVER upstream raw text, R-8).
    string? Detail=null,
    DateTimeOffset? ResetAt=null,
    bool? ProjectInput=null,
    long? MemoryAnchorSeq=null,
    SensitivityLevel? PendingMemoryLevel=null,
    MemoryDelivery? Delivery=null,
    // D-112, R-8, R-12 (#302). Sanitized provider request & trace ids recorded on attempt end records
    // (always null for incognito sessions, local agents, and practice models; never sent to models).
    string? ProviderRequestId=null,
    string? ProviderTraceId=null,
    // M15 #333 / #335. Authoritative material provenance attached to this turn (never parsed from model prose).
    TurnMaterialSource[]? MaterialSources=null, SegmentStamp[]? Segments=null,
    // #232, #233 (CR-30..CR-39). Structured Lead coordinator and Legion squad events on the single Journal.
    LeadJournalEvent? LeadEvent=null,
    LegionJournalEvent? LegionEvent=null,
    // M15-11 (#339 Part 2), Workbench R-65. Manuscript typeset evidence (format version, digest, issue count, in-place action hint; never body prose).
    TypesetEvidenceRecord? Typeset=null,
    // D-121. Lightweight confirmation card metadata for Agent-proposed calendar reminders.
    CalendarReminderNoticeRecord? CalendarReminder=null,
    // Skills R-10. User-visible draft only. Never a skill selection, a library write or a grant.
    SkillProposal? SkillProposal=null,
    // Skills R-13. Only report findings confirmed against the job's local catalogue.
    SkillReviewReport? SkillReview=null,
    // R-68. Validated rendering data belongs to a completed answer, separate from its shareable text.
    string? Ui=null,
    // S-12. An opaque binding only. No key, address, prompt, file or pending operation.
    ChatChoice? ChatReceipt=null, bool? EffortOnly=null,
    // M18 (D-141, Workbench R-74, #426/#427). Persisted remote turn clamping & local release metadata.
    RemoteTurnStamp? RemoteTurn=null,
    // R-44 to R-49 (#418). Snapshot of the 六辔 Agent work ledger: names, commands, locations and digests only.
    LiupeiJobRecord? LiupeiJob=null);

public sealed record RemoteTurnStamp(
    string Kind,
    string? DeviceId=null,
    string? DeviceName=null,
    long Gen=0,
    string? Cap=null,
    long Seq=0);
internal sealed record MemoryNoticeRecord(
    string Kind,
    string? MemoryId=null,
    string? CandidateId=null,
    long? SourceSeq=null,
    string? Category=null,
    string? ScopeKind=null,
    string? ScopeId=null,
    string? SensitivityLevel=null,
    string? SourceOriginKind=null,
    int? SkippedCount=null);
internal sealed record HostVerifyRecord(string Command,bool TimedOut,bool Failed,string Duration,int? ExitCode=null);
internal sealed record ColdReviewCitation(string Path,bool Verified,string Reason,string? Quote=null);
internal sealed record ColdReviewMeta(string OriginKind,string OriginLabel,bool SameOrigin,
    string[]? TruncatedFiles=null,ColdReviewCitation[]? Citations=null);
internal sealed record DeviationAttributionRecord(string Task,string Path,string Kind,string? Note=null);
internal sealed record ColdReviewTriageRecord(string ReviewId,string Task,string Status,string? Reason=null);
internal sealed record Entry(long Seq, DateTimeOffset Time, Note Item);

// D-109, #278. Lifecycle of one accepted in-turn steering input: queued -> delivered | notDelivered.
internal sealed class SteerRecord(string requestId,string taskId,string? fingerprint,string text,
    AttachmentStamp[] attachments,long acceptedSeq)
{
    internal string RequestId { get; } = requestId;
    internal string TaskId { get; } = taskId;
    internal string? Fingerprint { get; } = fingerprint;
    internal string Text { get; } = text;
    internal AttachmentStamp[] Attachments { get; } = attachments;
    internal long AcceptedSeq { get; } = acceptedSeq;
    internal string Status { get; private set; } = "queued";
    internal string? DeliveredStep { get; private set; }
    internal long? SettledSeq { get; private set; }
    internal string? NotDeliveredCode { get; private set; }
    internal string StateKind => Status switch
    {
        "delivered" => "steerDelivered",
        "notDelivered" => "steerNotDelivered",
        _ => "steerAccepted"
    };
    internal void MarkDelivered(string? step,long seq)
    {
        Status="delivered";
        DeliveredStep=step;
        SettledSeq=seq;
    }
    internal void MarkNotDelivered(string? code,long seq)
    {
        Status="notDelivered";
        NotDeliveredCode=code;
        SettledSeq=seq;
    }
}

// Memory is only a projection. Monotonic sequence, workspace binding and hash chain belong to disk.
internal sealed class Conversation(string id)
{
    internal string Id { get; } = Wire.RequireId(id);
    internal string Head { get; set; } = "";
    internal List<Entry> Events { get; } = [];
    internal long Seq => Events.Count;
    internal string Title { get; private set; } = "新会话";
    internal string Workspace { get; private set; } = "";
    internal string Model { get; private set; } = "";
    internal string Executor { get; private set; } = "longe";
    /// <summary>Chosen with the model: a level, empty to follow the model, null in older records.</summary>
    internal string? Effort { get; private set; }
    internal string? Project { get; private set; }
    internal bool Tutorial { get; private set; }
    internal Branch? Origin { get; private set; }
    internal bool Pinned { get; private set; }
    internal bool Unread { get; private set; }
    internal bool Archived { get; private set; }
    // M11 (#215): Single-session incognito mode, monotonic watermark, user-controlled cross-project search,
    // reference-only memory snapshots, and latest compaction summary boundary for dedup reset.
    internal bool Incognito { get; private set; }
    private SensitivityLevel confirmedLevel = SensitivityLevel.Public;
    private (string Step, SensitivityLevel Level)? pendingMemory;
    // Other readers (including archive search) must fail closed during an unresolved dispatch.
    internal SensitivityLevel WatermarkLevel => pendingMemory is { } pending
        ? SensitivityPolicy.Raise(confirmedLevel,pending.Level) : confirmedLevel;
    internal bool CrossProjectArchiveSearch { get; private set; }
    internal List<Longe.Agent.Core.Memory.MemorySnapshotRecord> MemorySnapshots { get; } = [];
    internal long? LastSummarySeq { get; private set; }
    internal long ClockCutoff { get; private set; }
    // R-22, D-36, D-40. The owner's choice for this conversation (default: ask). A branch keeps it.
    internal AccessMode Mode { get; private set; }=AccessMode.Ask;
    // M18 (D-141, Workbench R-74, #426/#427). Persisted remote turn clamping/release state.
    internal RemoteTurnStamp? RemoteTurn { get; private set; }
    internal bool IsRemoteTurnClamped => RemoteTurn?.Kind == "clamped";
    internal long LatestRemoteSeq => RemoteTurn?.Kind == "clamped" ? RemoteTurn.Seq : 0;
    internal bool Named { get; private set; }
    internal bool HasTurns=>Task!=null || Origin!=null;
    internal IEnumerable<Entry> OwnEvents=>Events.Skip((int)(Origin?.Through ?? 0));
    // R-12, D-33. Nothing was sent here yet. It is the composer's place, not history to list.
    // An archived or damaged record stays reachable, so no text is ever lost without a trace.
    internal bool Blank=>!HasTurns && !Archived && !ReadOnly;
    internal static bool Ended(Entry e)=>e.Item.Phase is JobState.Completed or JobState.Declined
        or JobState.Stopped or JobState.Interrupted or JobState.Failed;
    internal static bool IsTerminal(JobState? phase)=>phase is JobState.Completed or JobState.Declined
        or JobState.Stopped or JobState.Interrupted or JobState.Failed;
    internal string ListTitle => !Named && Title=="新会话" && !string.IsNullOrWhiteSpace(Draft)
        ? string.Concat(Draft.Trim().Split('\n')[0].EnumerateRunes().Take(34)) : Title;
    internal string Draft { get; private set; } = "";
    internal long DraftVersion { get; private set; }
    internal AttachmentStamp[] DraftFiles { get; private set; } = [];
    internal string? Task { get; private set; }
    internal JobState? Phase { get; private set; }
    internal DocumentFact? Document { get; private set; }
    // T-98 (#156). Active frozen project plan contract (reference + Turn Check comparison baseline).
    internal ProjectPlanRecord? ActiveProjectPlan { get; private set; }
    // #228, Host R-58. Monotonic sensitivity watermark raised when high-sensitivity reference cards are injected.
    internal SensitivityLevel ReferenceWatermark { get; private set; } = SensitivityLevel.Public;
    internal bool Busy => Phase is JobState.Accepted or JobState.Running or JobState.Waiting or JobState.Stopping;
    internal bool Torn { get; private set; }
    internal bool Broken { get; private set; }
    internal bool ReadOnly => Torn || Broken;
    internal void MarkTorn() => Torn = true;
    internal void MarkBroken() => Broken = true;
    internal readonly Dictionary<string,Note> Requests=new(StringComparer.Ordinal);
    internal readonly Dictionary<string,TurnLedger> Turns=new(StringComparer.Ordinal);
    internal readonly Dictionary<string,SteerRecord> Steers=new(StringComparer.Ordinal);
    internal readonly Dictionary<string,ExecutionResourceSnapshot> Resources=new(StringComparer.Ordinal);
    internal readonly Dictionary<string,GrantLedger> Grants=new(StringComparer.Ordinal);
    internal readonly List<TurnCheckpointRecord> Checkpoints=[];

    // #60. Pure pre-validation run BEFORE writing to disk so an invalid transition never
    // persists a corrupt frame to the authoritative journal.
    internal void Validate(Entry frame)
    {
        var note=frame.Item;
        if (note == null || frame.Seq!=Seq+1 || string.IsNullOrWhiteSpace(note.Kind) ||
            (frame.Seq==1)!=(note.Kind=="created")) throw new DeskError("HISTORY_BROKEN");
        if (note.Kind=="access" && note.Code is not ("plan" or "read" or "ask" or "acceptEdits" or "full"))
            throw new DeskError("HISTORY_BROKEN");
        if (note.Kind=="agent" && note.Code is not ("longe" or "liupei"))
            throw new DeskError("HISTORY_BROKEN");
        if (note.Executor!=null && note.Executor is not ("longe" or "liupei"))
            throw new DeskError("HISTORY_BROKEN");
        if (note.Kind=="created")
        {
            if (note.Origin is { } origin &&
                (origin.Through is <2 or >int.MaxValue || !Wire.ValidId(origin.Parent) || origin.Parent==Id ||
                 origin.RedactedThrough<0 || origin.RedactedThrough>origin.Through))
                throw new DeskError("HISTORY_BROKEN");
            return;
        }
        if (frame.Seq<=Origin?.Through)
        {
            if (frame.Seq==Origin.Through && !Ended(frame)) throw new DeskError("HISTORY_BROKEN");
            return;
        }
        if (note.Workspace != null && Workspace.Length!=0 && Workspace!=note.Workspace)
            throw new DeskError("WORKSPACE");
        if (note.Kind=="route" && note.Model==null) throw new DeskError("HISTORY_BROKEN");
        if (note.Kind is "accepted" or "voided")
        {
            if (!Wire.ValidId(note.Request) || Requests.ContainsKey(note.Request!))
                throw new DeskError("HISTORY_BROKEN");
            if (note.Kind=="accepted" && !string.IsNullOrEmpty(note.Task) && Turns.ContainsKey(note.Task))
                throw new DeskError("HISTORY_BROKEN");
        }
        // R-2, R-3, D-109 (#278). Turn-steering journal invariants mirrored from Formal.TurnSteering.
        if (note.Kind=="steerAccepted")
        {
            if (!Wire.ValidId(note.Request) || Requests.ContainsKey(note.Request!) ||
                string.IsNullOrEmpty(note.Task) || note.Task!=Task || !Turns.TryGetValue(note.Task, out var steerTurn) ||
                IsTerminal(steerTurn.Phase) || steerTurn.Phase==JobState.Stopping)
                throw new DeskError("HISTORY_BROKEN");
            if (note.Generation!=null && steerTurn.Generation!=null && note.Generation!=steerTurn.Generation)
                throw new DeskError("HISTORY_BROKEN");
            if (Steers.Values.Count(st=>st.TaskId==note.Task && st.Status=="queued")>=Longe.Agent.Core.TurnSteeringCore.MaxQueue)
                throw new DeskError("HISTORY_BROKEN");
        }
        else if (note.Kind=="steerDelivered")
        {
            if (!Wire.ValidId(note.Request) || !Steers.TryGetValue(note.Request!, out var st) ||
                st.TaskId!=note.Task || st.Status!="queued" || string.IsNullOrEmpty(note.Step) ||
                string.IsNullOrEmpty(note.Task) || !Turns.TryGetValue(note.Task, out var steerTurn) ||
                steerTurn.Phase!=JobState.Running)
                throw new DeskError("HISTORY_BROKEN");
            if (note.Generation!=null && steerTurn.Generation!=null && note.Generation!=steerTurn.Generation)
                throw new DeskError("HISTORY_BROKEN");
        }
        else if (note.Kind=="steerNotDelivered")
        {
            if (!Wire.ValidId(note.Request) || !Steers.TryGetValue(note.Request!, out var st) ||
                st.TaskId!=note.Task || st.Status!="queued")
                throw new DeskError("HISTORY_BROKEN");
        }
        if (note.Phase!=null)
        {
            var effectiveTask=note.Kind=="accepted" ? note.Task : Task;
            if (effectiveTask==null || note.Task!=effectiveTask) throw new DeskError("HISTORY_BROKEN");
            if (note.Kind=="accepted")
            {
                if (note.Phase!=JobState.Accepted) throw new DeskError("HISTORY_BROKEN");
            }
            else if (Turns.TryGetValue(effectiveTask, out var turn))
            {
                var from=turn.Phase;
                var to=note.Phase.Value;
                if (IsTerminal(from) || to==JobState.Accepted || to==from)
                    throw new DeskError("HISTORY_BROKEN");
                if (from==JobState.Stopping && to is not (JobState.Stopped or JobState.Interrupted))
                    throw new DeskError("HISTORY_BROKEN");
                if (from==JobState.Waiting && to==JobState.Completed)
                    throw new DeskError("HISTORY_BROKEN");
                if (from is JobState.Accepted or JobState.Running && to==JobState.Declined)
                    throw new DeskError("HISTORY_BROKEN");
                // R-3, D-109 (#278). Every queued steering input must be settled before a turn ends.
                if (IsTerminal(to) && Steers.Values.Any(st=>st.TaskId==effectiveTask && st.Status=="queued"))
                    throw new DeskError("HISTORY_BROKEN");
            }
        }
        if (note.Task!=null && note.Kind!="accepted" && Turns.TryGetValue(note.Task, out var existing))
        {
            var stage=HarnessDecisions.StageOf(existing.Phase);
            var sameGen=note.Generation==null || existing.Generation==null || note.Generation==existing.Generation;
            if (note.Kind is "modelIntent" or "dispatch" or "tool" or "toolStarted" or "commandBackground")
            {
                if (HarnessDecisions.StepTurnEvent(stage, TurnEventKind.Execute, sameGen) != TurnVerdict.Allow)
                    throw new DeskError("HISTORY_BROKEN");
            }
            else if (note.Kind=="receipt" && stage==TurnStage.Terminal)
            {
                if (HarnessDecisions.StepTurnEvent(stage, TurnEventKind.LateReconcile, sameGen) != TurnVerdict.ReconcileOnly)
                    throw new DeskError("HISTORY_BROKEN");
            }
            else if (note.Phase!=null && note.Kind is not ("interrupt" or "toolInterrupted" or "modelInterrupted"))
            {
                var evKind=IsTerminal(note.Phase) ? TurnEventKind.Terminal :
                    note.Phase==JobState.Running && existing.Phase==JobState.Accepted ? TurnEventKind.Start :
                    note.Phase==JobState.Stopping ? TurnEventKind.Stop : (TurnEventKind?)null;
                if (evKind!=null && HarnessDecisions.StepTurnEvent(stage, evKind.Value, sameGen) != TurnVerdict.Allow)
                    throw new DeskError("HISTORY_BROKEN");
            }
        }
    }

    internal void Apply(Entry frame, string hash)
    {
        Validate(frame);
        var note=frame.Item;
        // A dispatch contains no memory prose. Recovery writes modelInterrupted for
        // any unmatched dispatch. Keep the possible level unless non-delivery is proven.
        if (note.Kind=="dispatch" && note.PendingMemoryLevel is { } level && note.Step is { } step)
            pendingMemory=(step,level);
        else if (pendingMemory is { } pending && note.Step==pending.Step &&
            note.Kind is "settled" or "attemptFailed" or "modelInterrupted")
        {
            var outcome=note.Delivery ?? (note.Kind=="settled" ? MemoryDelivery.Received :
                note.Code=="MODEL_NOT_STARTED" ? MemoryDelivery.NotSent : MemoryDelivery.Uncertain);
            confirmedLevel=MemoryDeliveryPolicy.Resolve(confirmedLevel,pending.Level,outcome);
            pendingMemory=null;
        }
        if (note.Kind=="access") Mode=note.Code switch
        {
            "plan" or "read"=>AccessMode.Plan, "ask"=>AccessMode.Ask,
            "acceptEdits"=>AccessMode.AcceptEdits, _=>AccessMode.Full
        };
        if (note.RemoteTurn is { } remoteTurn)
            RemoteTurn=remoteTurn;
        else if (note.Kind=="accepted")
            RemoteTurn=null;
        if (note.ReferenceWatermark is { } wm)
            ReferenceWatermark=SensitivityPolicy.Raise(ReferenceWatermark,wm);
        // S-12. Rebuild this boundary from durable facts for both live and inherited prefixes.
        if (note.Kind is "summary" or "turnCheckpoint") ClockCutoff=frame.Seq;
        if (note.Kind=="agent") Executor=note.Code ?? "longe";
        // D-27. Older records used the local script implicitly. No new conversation does.
        if (note.Kind=="created")
        {
            Model=note.Model ?? "practice";
            Tutorial=Model=="practice";
            Incognito=note.Incognito==true;
            if (note.Watermark.HasValue)
                confirmedLevel=SensitivityPolicy.Raise(confirmedLevel,note.Watermark.Value);
            Origin=note.Origin;
            if (Origin!=null)
            {
                Title=Origin.Title;
                Named=true;
            }
        }
        else if (frame.Seq<=Origin?.Through)
        {
            // S-1, S-17. An inherited prefix is evidence, never a request, grant, effect or live draft.
            if (note.Watermark.HasValue)
                confirmedLevel=SensitivityPolicy.Raise(confirmedLevel,note.Watermark.Value);
            if (note.Kind=="summary") LastSummarySeq=frame.Seq;
            if (note.Kind==Longe.Agent.Core.Memory.MemorySnapshotCodec.PinnedSnapshotEntryKind && note.MemorySnapshot is {Length:>0})
                MemorySnapshots.Add(new(note.MemoryAnchorSeq ?? frame.Seq,Longe.Agent.Core.Memory.MemorySnapshotKind.Pinned,note.MemorySnapshot));
            else if (note.Kind==Longe.Agent.Core.Memory.MemorySnapshotCodec.RecallSnapshotEntryKind && note.MemorySnapshot is {Length:>0})
                MemorySnapshots.Add(new(note.MemoryAnchorSeq ?? frame.Seq,Longe.Agent.Core.Memory.MemorySnapshotKind.Recall,note.MemorySnapshot));
            Events.Add(frame);
            Head=hash;
            return;
        }
        if (note.Watermark.HasValue)
            confirmedLevel=SensitivityPolicy.Raise(confirmedLevel,note.Watermark.Value);
        switch (note.Kind)
        {
            case "rename": Title=note.Text; Named=true; break;
            case "pin": Pinned=true; break;
            case "unpin": Pinned=false; break;
            case "unread": Unread=true; break;
            case "read": Unread=false; break;
            case "archive": Archived=true; break;
            case "restore": Archived=false; break;
            case "summary": LastSummarySeq=frame.Seq; break;
            case "memoryScope": CrossProjectArchiveSearch=note.Text=="cross"; break;
            case Longe.Agent.Core.Memory.MemorySnapshotCodec.PinnedSnapshotEntryKind when note.MemorySnapshot is {Length:>0}:
                MemorySnapshots.Add(new(note.MemoryAnchorSeq ?? frame.Seq,Longe.Agent.Core.Memory.MemorySnapshotKind.Pinned,note.MemorySnapshot));
                break;
            case Longe.Agent.Core.Memory.MemorySnapshotCodec.RecallSnapshotEntryKind when note.MemorySnapshot is {Length:>0}:
                MemorySnapshots.Add(new(note.MemoryAnchorSeq ?? frame.Seq,Longe.Agent.Core.Memory.MemorySnapshotKind.Recall,note.MemorySnapshot));
                break;
        }
        if (note.Workspace != null)
        {
            Workspace=note.Workspace;
            Project=note.Project ?? Project;
        }
        if (note.Kind=="route")
        {
            Model=note.Model ?? throw new DeskError("HISTORY_BROKEN");
            Effort=note.Effort;
        }
        if (note.Kind=="draft" ||
            (note.Kind is "accepted" or "steerAccepted" && note.DraftVersion==DraftVersion && Draft==note.Text &&
             DraftFiles.Select(f=>f.Id).SequenceEqual((note.Attachments ?? []).Select(f=>f.Id))))
        {
            Draft=note.Kind=="draft" ? note.Text : "";
            DraftFiles=note.Kind=="draft" ? note.Attachments ?? [] : [];
            DraftVersion=frame.Seq;
        }
        if (note.Kind=="steerAccepted")
        {
            Requests.Add(note.Request!,note);
            Steers[note.Request!]=new SteerRecord(note.Request!,note.Task!,note.Fingerprint,note.Text,
                note.Attachments ?? [],frame.Seq);
        }
        else if (note.Kind=="steerDelivered" && note.Request!=null && Steers.TryGetValue(note.Request, out var deliveredSteer))
        {
            deliveredSteer.MarkDelivered(note.Step,frame.Seq);
        }
        else if (note.Kind=="steerNotDelivered" && note.Request!=null && Steers.TryGetValue(note.Request, out var returnedSteer))
        {
            returnedSteer.MarkNotDelivered(note.Code,frame.Seq);
        }
        if (note.Kind is "accepted" or "voided")
        {
            Requests.Add(note.Request!,note);
            if (note.Kind=="accepted")
            {
                if (!Named && Title=="新会话")
                    Title=string.Concat((note.Text.Trim() is {Length:>0} said ? said : note.Attachments?[0].Name ?? Title)
                        .Split('\n')[0].EnumerateRunes().Take(34));
                if (note.Executor!=null) Executor=note.Executor;
                Task=note.Task;
                Document=null;
                if (note.Task!=null)
                {
                    Turns[note.Task]=new TurnLedger(note.Task,note.Request,note.Fingerprint,
                        note.Generation,note.Capability?.SnapshotId,frame.Seq);
                }
            }
        }
        if (note.Phase!=null)
        {
            Phase=note.Phase;
            if (note.Task!=null && Turns.TryGetValue(note.Task, out var turn))
                turn.Transition(note.Phase.Value, frame.Seq, note.Code);
        }
        if (note.Document!=null && note.Task==Task) Document=note.Document;
        if (note.Kind is "projectPlanAccepted" or "projectPlanAmended" && note.ProjectPlan is { } acceptedPlan)
            ActiveProjectPlan=acceptedPlan;
        ProjectResource(frame, note);
        ProjectGrant(frame, note);
        if (note.Kind=="turnCheckpoint" && note.Checkpoint is { } cp) Checkpoints.Add(cp);
        Events.Add(frame);
        Head=hash;
    }

    private void ProjectResource(Entry frame, Note note)
    {
        if (note.Task==null) return;
        var turnGen=Turns.GetValueOrDefault(note.Task)?.Generation ?? note.Generation;
        var sameGen=note.Generation==null || turnGen==null || note.Generation==turnGen;
        if (note.Kind=="stopping")
        {
            foreach (var key in Resources.Keys.ToArray())
            {
                var r=Resources[key];
                if (r.TaskId==note.Task && r.State==ResourceState.Running)
                {
                    var stepped=HarnessDecisions.StepResource(r.State,ResourceAction.Stop,true,sameGen);
                    if (stepped.Kind==ResourceOutcomeKind.Next)
                        Resources[key]=r with { State=stepped.State!.Value, OutputCursor=r.Kind=="backgroundCommand" ? r.OutputCursor : frame.Seq };
                }
            }
        }
        if (!string.IsNullOrEmpty(note.Step))
        {
            if (note.Kind=="commandBackground")
            {
                var id=note.Step;
                if (!sameGen || !Wire.ValidId(id) || Resources.ContainsKey(id)) throw new DeskError("HISTORY_BROKEN");
                Resources[id]=new ExecutionResourceSnapshot(id,"backgroundCommand",Id,note.Task,
                    ResourceState.Running,0,false,Step:id,Generation:turnGen);
            }
            else if (note.Kind=="commandEnd")
            {
                var id=note.Step;
                if (!sameGen || !Resources.TryGetValue(id,out var prior) || prior.Kind!="backgroundCommand" || prior.TaskId!=note.Task ||
                    prior.State is not (ResourceState.Running or ResourceState.Stopping)) throw new DeskError("HISTORY_BROKEN");
                var state=note.Code switch
                {
                    "EXITED"=>ResourceState.Completed, "FAILED"=>ResourceState.Failed,
                    "STOPPED"=>ResourceState.Stopped, _=>ResourceState.Unknown
                };
                Resources[id]=prior with {State=state,OutputCursor=note.CommandCursor ?? 0,
                    CompletionEvidence=note.Code,Artifacts=note.Artifacts};
            }
            else if (note.Kind is "modelIntent" or "dispatch" or "settled" or "attemptFailed" or "modelInterrupted")
            {
                var id=$"model:{note.Task}:{note.Step}";
                if (note.Kind=="modelIntent")
                {
                    if (Resources.TryGetValue(id, out var prior))
                        Resources[id]=prior with { ConflictDetected=true };
                    else
                        Resources[id]=new ExecutionResourceSnapshot(id,"modelAttempt",Id,note.Task,
                            ResourceState.Registered,frame.Seq,false,Step:note.Step,Generation:turnGen);
                }
                else if (Resources.TryGetValue(id, out var existing))
                {
                    var current=existing;
                    if (note.Kind=="attemptFailed" && note.Code=="CANCELLED" && current.State==ResourceState.Running)
                    {
                        var stopping=HarnessDecisions.StepResource(current.State,ResourceAction.Stop,true,sameGen);
                        if (stopping.Kind==ResourceOutcomeKind.Next)
                            current=current with { State=stopping.State!.Value };
                    }
                    var (act, ev, evidence)=note.Kind switch
                    {
                        "dispatch"=>(ResourceAction.Start,true,(string?)null),
                        "settled"=>(ResourceAction.Complete,true,"settled"),
                        "attemptFailed" when note.Code=="CANCELLED" && current.State==ResourceState.Registered=>
                            (ResourceAction.CancelBeforeStart,true,"cancelled"),
                        "attemptFailed" when note.Code=="CANCELLED"=>
                            (ResourceAction.Halt,note.Code!="CANCELLATION_UNPROVEN","cancelled"),
                        "attemptFailed"=>(ResourceAction.Fail,true,note.Code ?? "failed"),
                        "modelInterrupted" when note.Code=="MODEL_NOT_STARTED"=>
                            (ResourceAction.CancelBeforeStart,true,"notStarted"),
                        "modelInterrupted" when note.Code=="CANCELLATION_UNPROVEN" && current.State==ResourceState.Stopping=>
                            (ResourceAction.Halt,false,"cancellationUnproven"),
                        _ => (ResourceAction.LoseReceipt,false,note.Code ?? "unknown")
                    };
                    var res=HarnessDecisions.StepResource(current.State,act,ev,sameGen);
                    Resources[id]=res.Kind switch
                    {
                        ResourceOutcomeKind.Next => current with { State=res.State!.Value, OutputCursor=frame.Seq,
                            CompletionEvidence=evidence ?? current.CompletionEvidence },
                        ResourceOutcomeKind.Conflict => current with { ConflictDetected=true },
                        _ => current
                    };
                }
            }
            else if (note.Kind is "tool" or "toolStarted" or "toolResult" or "toolInterrupted")
            {
                var id=$"tool:{note.Task}:{note.Step}";
                if (note.Kind=="tool")
                {
                    if (Resources.TryGetValue(id, out var prior))
                        Resources[id]=prior with { ConflictDetected=true };
                    else
                        Resources[id]=new ExecutionResourceSnapshot(id,"toolCall",Id,note.Task,
                            ResourceState.Registered,frame.Seq,false,Step:note.Step,Generation:turnGen);
                }
                else if (Resources.TryGetValue(id, out var existing))
                {
                    var (act, ev, evidence)=note.Kind switch
                    {
                        "toolStarted"=>(ResourceAction.Start,true,(string?)null),
                        "toolResult" when existing.State==ResourceState.Registered && note.Code=="TOOL_FAILED"=>
                            (ResourceAction.CancelBeforeStart,true,"refused"),
                        "toolResult" when note.Code=="TOOL_FAILED"=>(ResourceAction.Fail,true,"toolFailed"),
                        "toolResult"=>(ResourceAction.Complete,true,"toolResult"),
                        "toolInterrupted" when note.Code=="TOOL_NOT_STARTED"=>(ResourceAction.CancelBeforeStart,true,"notStarted"),
                        _ => (ResourceAction.LoseReceipt,false,note.Code ?? "unknown")
                    };
                    var res=HarnessDecisions.StepResource(existing.State,act,ev,sameGen);
                    Resources[id]=res.Kind switch
                    {
                        ResourceOutcomeKind.Next => existing with { State=res.State!.Value, OutputCursor=frame.Seq,
                            CompletionEvidence=evidence ?? existing.CompletionEvidence,
                            Artifacts=note.Artifacts ?? existing.Artifacts },
                        ResourceOutcomeKind.Conflict => existing with { ConflictDetected=true },
                        _ => existing
                    };
                }
            }
        }
        if (note.Document is { } doc)
        {
            var id=$"doc:{doc.Id}";
            var mapped=doc.State switch
            {
                OperationState.Review or OperationState.Approved or OperationState.Prepared => ResourceState.Registered,
                OperationState.Issuing => ResourceState.Running,
                OperationState.Published => ResourceState.Completed,
                OperationState.Unknown => ResourceState.Unknown,
                _ => ResourceState.CancelledBeforeStart
            };
            var evidence=doc.State switch
            {
                OperationState.Published => "receipt",
                OperationState.NotExecuted => "notExecuted",
                OperationState.Rejected => "rejected",
                OperationState.Expired => "expired",
                OperationState.Unknown => "unknown",
                _ => (string?)null
            };
            if (!Resources.TryGetValue(id, out var existingDoc))
            {
                Resources[id]=new ExecutionResourceSnapshot(id,"documentPublication",Id,note.Task,
                    mapped,frame.Seq,false,Step:note.Step,OperationId:doc.Id,Generation:turnGen,
                    CompletionEvidence:evidence);
            }
            else if (mapped==existingDoc.State)
            {
                Resources[id]=existingDoc with { OutputCursor=frame.Seq, CompletionEvidence=evidence ?? existingDoc.CompletionEvidence };
            }
            else
            {
                var docAction=doc.State switch
                {
                    OperationState.Issuing => (ResourceAction.Start, true),
                    OperationState.Published => (ResourceAction.Complete, true),
                    OperationState.Unknown => (ResourceAction.LoseReceipt, false),
                    OperationState.NotExecuted when existingDoc.State is ResourceState.Running or ResourceState.Unknown => (ResourceAction.Fail, true),
                    OperationState.Rejected or OperationState.Expired or OperationState.NotExecuted => (ResourceAction.CancelBeforeStart, true),
                    _ => (ResourceAction.LoseReceipt, false)
                };
                var res=HarnessDecisions.StepResource(existingDoc.State, docAction.Item1, docAction.Item2, sameGen);
                Resources[id]=res.Kind switch
                {
                    ResourceOutcomeKind.Next => existingDoc with { State=res.State!.Value, OutputCursor=frame.Seq,
                        CompletionEvidence=evidence ?? existingDoc.CompletionEvidence },
                    ResourceOutcomeKind.Conflict => existingDoc with { ConflictDetected=true },
                    _ => existingDoc
                };
            }
        }
    }

    private void ProjectGrant(Entry frame, Note note)
    {
        if (note.Provenance is not { } prov) return;
        var isDoc=prov.OperationId!=null;
        var kind=isDoc ? "document" : note.Kind switch
        {
            "covenantAccepted" or "covenantReturned"=>"covenant",
            "projectPlanReview" or "projectPlanAccepted" or "reviseProjectPlan"=>ProjectPlan.DecisionKind,
            "projectPlanAmendReview" or "projectPlanAmended" or "projectPlanAmendDeclined" or "reviseProjectPlanAmend"=>ProjectPlan.AmendDecisionKind,
            "actionReview" or "actionApproved" or "actionDenied"=>"action",
            _ when prov.ToolId==ProjectPlan.Tool=>ProjectPlan.DecisionKind,
            _ when prov.ToolId==ProjectPlan.AmendTool=>ProjectPlan.AmendDecisionKind,
            _=>"plan"
        };
        if (note.Kind is "plan" or "review" or "actionReview" or "projectPlanReview" or "projectPlanAmendReview")
        {
            if (!Grants.ContainsKey(prov.GrantId))
                Grants[prov.GrantId]=new GrantLedger(prov.GrantId,prov.GrantFingerprint,prov.TaskId,
                    kind,GrantState.Pending,null,frame.Seq,prov.OperationId,prov);
            return;
        }
        if (note.Kind is "approvedPlan" or "confirmed" or "covenantAccepted" or "projectPlanAccepted" or
            "actionApproved" or "projectPlanAmended")
        {
            if (!Grants.TryGetValue(prov.GrantId, out var ledger))
            {
                ledger=new GrantLedger(prov.GrantId,prov.GrantFingerprint,prov.TaskId,
                    kind,GrantState.Pending,null,frame.Seq,prov.OperationId,prov);
                Grants[prov.GrantId]=ledger;
            }
            if (ledger.TryApply(GrantAction.Approve, frame.Seq, prov))
                ledger.TryApply(GrantAction.Consume, frame.Seq, prov);
        }
        else if (note.Kind is "declined" or "actionDenied" or "projectPlanAmendDeclined")
        {
            if (!Grants.TryGetValue(prov.GrantId, out var ledger))
            {
                ledger=new GrantLedger(prov.GrantId,prov.GrantFingerprint,prov.TaskId,
                    kind,GrantState.Pending,null,frame.Seq,prov.OperationId,prov);
                Grants[prov.GrantId]=ledger;
            }
            var action=note.Code=="ACCESS_CHANGED" ? GrantAction.Revoke : GrantAction.Reject;
            ledger.TryApply(action, frame.Seq, prov);
        }
        else if (note.Kind is "revisePlan" or "reviseProjectPlan" or "reviseProjectPlanAmend" or "covenantReturned")
        {
            if (Grants.TryGetValue(prov.GrantId, out var ledger))
                ledger.TryApply(GrantAction.Revoke, frame.Seq, prov);
        }
    }

    internal DocumentFact[] UnresolvedFor(string? taskId)=>
        OwnEvents.Where(e=>e.Item.Document!=null && (taskId==null || e.Item.Task==taskId))
            .GroupBy(e=>e.Item.Document!.Id)
            .Select(g=>g.Last().Item.Document!)
            .Where(d=>d.State is OperationState.Unknown or OperationState.Issuing)
            .ToArray();

    internal DocumentFact? RecoveredDocument()
    {
        if (Document is not { } fact) return null;
        var next=Decisions.Step(fact.State,OperationCommand.Recover,false);
        return next==null ? fact : fact with { State=next.Value };
    }
}
