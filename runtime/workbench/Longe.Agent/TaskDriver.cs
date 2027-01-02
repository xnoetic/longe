using System.Text;
using Longe.Agent.Core;

using Longe.Agent.Core.References;

namespace Longe.Agent;

public sealed partial class AgentDesk
{
    private sealed class Decision(string id,string kind,string text,Proposal? proposal,DateTimeOffset until,
        AuthorizationProvenance? provenance=null,AskItem[]? questions=null,ProjectAction? action=null,
        ProjectPlanDraft? projectPlan=null,string? projectPlanDigest=null,ProjectPlanRecord? previousPlan=null,
        string? lead=null)
    {
        // R-41 §1. The covenant card the user decides on, exactly as staged.
        internal LiupeiCovenantView? Card { get; init; }
        internal string Id { get; }=id;
        internal string Kind { get; }=kind;
        internal string Text { get; }=text;
        internal string? Lead { get; }=lead;
        internal Proposal? Proposal { get; }=proposal;
        internal DateTimeOffset Until { get; }=until;
        internal AuthorizationProvenance? Provenance { get; }=provenance;
        internal AskItem[]? Questions { get; }=questions;
        internal WebReview? Web { get; init; }
        internal ProjectAction? Action { get; }=action;
        // T-98 (#156) & D-89 (#178). Structured project plan contract or amendment staged for Host trusted confirmation.
        internal ProjectPlanDraft? ProjectPlan { get; }=projectPlan;
        internal string? ProjectPlanDigest { get; }=projectPlanDigest;
        internal ProjectPlanRecord? PreviousPlan { get; }=previousPlan;
        internal long PlanSeq { get; set; }
        internal GrantState State { get; private set; } = GrantState.Pending;
        internal TaskCompletionSource<Outcome> Answer { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool TryStepGrant(GrantAction action,bool bindingsValid=true)
        {
            var next=HarnessDecisions.StepGrant(State,action,bindingsValid);
            if (next.Kind!=GrantOutcomeKind.Next) return false;
            State=next.State!.Value;
            return true;
        }

        internal bool TryComputeApproveAndConsume(out GrantState consumedState)
        {
            consumedState=State;
            var approved=HarnessDecisions.StepGrant(State,GrantAction.Approve,true);
            if (approved.Kind!=GrantOutcomeKind.Next) return false;
            var consumed=HarnessDecisions.StepGrant(approved.State!.Value,GrantAction.Consume,true);
            if (consumed.Kind!=GrantOutcomeKind.Next) return false;
            consumedState=consumed.State!.Value;
            return true;
        }

        internal void CommitGrantState(GrantState next)=>State=next;

        internal bool TryApproveAndConsume()
        {
            if (!TryComputeApproveAndConsume(out var next)) return false;
            State=next;
            return true;
        }

        internal void RequireApproveAndConsume()
        {
            if (!TryApproveAndConsume()) throw new DeskError("STALE");
        }

        internal void RequireReject()
        {
            if (!TryStepGrant(GrantAction.Reject)) throw new DeskError("STALE");
        }

        internal bool TryComputeReject(out GrantState rejectedState)
        {
            rejectedState=State;
            var next=HarnessDecisions.StepGrant(State,GrantAction.Reject,true);
            if (next.Kind!=GrantOutcomeKind.Next) return false;
            rejectedState=next.State!.Value;
            return true;
        }

        internal void RevokeGrant()=>TryStepGrant(GrantAction.Revoke);
        internal void ExpireGrant()=>TryStepGrant(GrantAction.Expire);
    }

    // How a decision continues the task. A document decision or a refusal ends it.
    private enum Course { End, Draft, Revise, Answered, Approved, Denied, Accepted, Withdrawn }
    private sealed record Outcome(Course Course,string Text="",AskReply[]? Replies=null);

    private sealed record ToolMessageMeta(string ToolName,string? TargetPath,bool Failed,int Order);
    // D-109, #278; M18 #427: track optional remote source device id so revoking that device voids its queued steers.
    private sealed record QueuedSteer(string Request,string Fingerprint,string Text,AttachmentStamp[] Attachments,long AcceptedSeq,string? SourceDeviceId=null);

    private sealed partial class Job(Conversation s,string id,AccessGrant grant,IModel model,
        RuntimeCapabilitySnapshot snapshot,string question,bool write,string editor,
        SkillProfile? skill=null,MethodStamp? method=null,ProjectTools? project=null,AttachmentStamp[]? files=null,
        string executor="longe",LiupeiOptions? methodOptions=null,
        IReadOnlyDictionary<string,(SourceStamp Stamp,string Text)>? graphInputs=null,
        PinnedInstructionsSnapshot? pinnedInstructions=null,
        ProjectPlanRecord? activePlan=null,
        bool memoryToolsEnabled=false,
        RenderedReferencesBlock? referencesBlock=null,
        Longe.Agent.Core.AgentGuardSettings? guardSettings=null,
        bool calendarReminderToolEnabled=false,
        bool calendarJournalToolEnabled=false,
        ExternalResourceProvider[]? bundledReadApps=null)
    {
        internal Conversation Session { get; private set; }=s;

        // S-31 / R-6. Called under the desk lock. Append marks its failed projection
        // read-only. Leave it that way and rebind only to the very same verified prefix.
        internal bool TryReloadWaitingSession(Journal log)
        {
            try
            {
                var current=log.Read(Session.Id);
                if (current.ReadOnly || current.Task!=Id || current.Phase!=JobState.Waiting ||
                    current.Seq!=Session.Seq || current.Head!=Session.Head) return false;
                Session=current;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or DeskError)
            {
                return false;
            }
        }

        internal readonly string Id=id;
        internal readonly AccessGrant Grant=grant;
        internal readonly IModel Model=model;
        // #63. Immutable capability snapshot frozen at Turn admission; adapter refreshes never mutate this Turn.
        // Only refreshed within the same authorized GroupModel when smart routing switches sources (D-35).
        internal readonly string Selection=model.Selection;
        internal RuntimeCapabilitySnapshot Snapshot=snapshot;
        internal readonly ExternalToolCapability? BoundResource=snapshot.ExternalTools?.FirstOrDefault(t=>t.ToolId==ResourceGrantPolicy.ToolName);
        internal readonly ExternalToolCapability? BoundSearchResource=snapshot.ExternalTools?.FirstOrDefault(t=>t.ToolId==ResourceGrantPolicy.SearchToolName);
        internal readonly ExternalToolCapability? BoundRangeResource=snapshot.ExternalTools?.FirstOrDefault(t=>t.ToolId==ResourceGrantPolicy.ReadItemToolName);
        internal readonly ExternalToolCapability? BoundWriteResource=snapshot.ExternalTools?.FirstOrDefault(t=>t.ToolId==ResourceWritePolicy.ToolName);
        internal readonly ExternalToolCapability? BoundTypesetResource=snapshot.ExternalTools?.FirstOrDefault(t=>t.ToolId==ManuscriptTypesetTool.ToolName);
        internal readonly ExternalToolCapability[]? BoundResources=snapshot.ExternalTools is { Length:>0 } ext ? ext : null;
        internal bool ResourceConsumed;
        internal long? ResourceReadRevision;
        internal bool ResourceStoppedNotified;
        internal string? ActiveResourceTurnGrantId;
        internal int TurnTypesetCount;
        internal bool TurnTypesetFormatSeen;
        internal readonly Dictionary<(string AppIdentity, string ContainerId, string ItemId), string> ItemReadDigests = new();
        internal ExternalToolCapability[]? OfferedResources
        {
            get
            {
                if (!ResourceConsumed) return BoundResources;
                if (ActiveResourceTurnGrantId != null)
                {
                    var keep = BoundResources?.Where(r => r.ToolId != ResourceGrantPolicy.ToolName).ToArray();
                    return keep is { Length: > 0 } ? keep : null;
                }
                var writeKeep = new List<ExternalToolCapability>(2);
                if (BoundWriteResource != null) writeKeep.Add(BoundWriteResource);
                if (BoundTypesetResource != null) writeKeep.Add(BoundTypesetResource);
                return writeKeep.Count > 0 ? writeKeep.ToArray() : null;
            }
        }
        internal readonly string Question=question;
        internal readonly LineFile[]? Files=files is {Length:>0} ? files.Select(f=>new LineFile(f)).ToArray() : null;
        internal readonly IReadOnlyDictionary<string,(SourceStamp Stamp,string Text)>? GraphInputs=graphInputs;
        internal readonly PinnedInstructionsSnapshot? PinnedInstructions=pinnedInstructions;
        internal readonly RenderedReferencesBlock? ReferencesBlock=referencesBlock;
        internal NoteProjection? Notes { get; init; }
        internal readonly bool Write=write;
        internal readonly string Editor=editor;
        internal readonly SkillProfile? Skill=skill;
        internal readonly MethodStamp? Method=method;
        internal readonly ProjectTools? Project=project;
        internal WebSession? Web { get; init; }
        internal bool OffersWeb=>UsesDialogue && Web is { Revoke.IsCancellationRequested:false } &&
            (Project?.Mode ?? Session.Mode)!=AccessMode.Plan &&
            AllowsWebEgress(Session,MemoryProjection?.HighestInjectedSensitivity,ReferencesBlock?.UpdatedWatermark);
        internal readonly string Executor=executor;
        internal readonly LiupeiOptions? MethodOptions=methodOptions;
        internal readonly bool MemoryToolsEnabled=memoryToolsEnabled;
        internal bool CalendarReminderToolEnabled=calendarReminderToolEnabled;
        internal bool CalendarJournalToolEnabled=calendarJournalToolEnabled;
        internal ExternalResourceProvider[] BundledReadApps=bundledReadApps ?? [];
        internal readonly Dictionary<ExternalResourceProvider, AppReadBinding> AppReads = new();
        internal LibraryLink? SkillLink { get; init; }
        internal readonly Dictionary<(string Source,string Id),(string Digest,long Revision)> SkillReferences=new();
        internal bool HasSkillData;
        internal bool ProposedSkill;
        internal SkillReviewIntent? ReviewIntent { get; init; }
        internal SkillReviewSession? Review;
        internal SkillReviewFinding? ImprovementTarget { get; init; }
        internal bool LeadMode { get; init; }
        // CR-31. What the owner's grant leaves this child, over every turn its Lead started.
        internal (int Requests,long Tokens)? LeadCap { get; init; }
        internal string[] LeadTasks { get; init; }=[];
        internal int TurnCalendarReminderProposals;
        // D-108, R-9 (#273): spans the entire task including post-#64 checkpoint continuation and Full access mode.
        internal readonly Longe.Agent.Core.RepeatedCallGuard RepeatedCalls=
            new((guardSettings ?? Longe.Agent.Core.AgentGuardSettings.Default).Normalize().RepeatedCallThreshold);
        internal Longe.Agent.Core.Memory.MemoryProjectionResult? MemoryProjection;
        internal HistoryItem[] PreTurnHistoryRows=[];
        // The floor before a new attempt includes earlier steps of this turn.
        // Never retain the lower admission value across a retry or handover.
        internal Longe.Agent.Core.Ports.SensitivityLevel PreTurnWatermark => Session.WatermarkLevel;
        internal int MemorySkipCount;
        internal long AcceptedUserSeq;
        internal int TurnProposalCount;
        internal bool TurnHadExternalOrToolOutput;
        internal ProjectPlanRecord? ActivePlan=activePlan;
        // R-27, S-108 (#419). Work orders sent before this turn may end; at most one.
        internal int WorkOrders;
        internal WorkspaceSnapshot? WorkspaceBefore;
        // R-13. Offline skills only explain the manual steps, even with a preselected target.
        // R-18. Per-request 六辔 under Longe Agent stays strictly read-only.
        // R-31, R-32 (D-38). Independent 六辔 Agent defaults to read-only, and may enter Plan only
        // when explicitly asked to write; DriveAsync still enforces DraftGate (rollback + Name/Deed/Result).
        internal Stage Stage=executor=="liupei"
            ? (write ? Stage.Plan : Stage.Answer)
            : (write && method==null && (skill==null || snapshot.External) ? Stage.Plan : Stage.Answer);
        internal readonly List<Line> Messages=[];
        // Keyed by the tool message itself: providers may reuse call ids such as call_0 across steps.
        internal readonly Dictionary<Line,ToolMessageMeta> ToolMeta=new(ReferenceEqualityComparer.Instance);
        internal int ToolSeq;
        internal int HistoryPrefixCount;
        internal readonly List<ArtifactRef> Artifacts=[];
        internal readonly Dictionary<Line,ArtifactRef> ToolArtifacts=new(ReferenceEqualityComparer.Instance);
        internal int IneffectiveCheckpoints;
        internal int ConsecutiveToolErrors;
        // #224: Set ONLY on intra-turn auto-compaction continuation (never on idle manual compress).
        internal bool AutoCompacted;
        internal readonly CancellationTokenSource Cancel=new();
        internal readonly CancellationTokenSource CommandCancel=new();
        internal Task Cleanup=Task.CompletedTask;
        // R-51..R-55 (#225). Local Rearview correlation handle; never sent to models or written to Journal.
        internal string? RearviewId;
        internal readonly StringBuilder Visible=new();
        internal int Frame;
        internal long StreamEpoch;
        internal long DeltaSeq;
        internal long FirstBufferedDeltaSeq=1;
        internal readonly Queue<(long DeltaSeq,string Delta)> DeltaRing=new();
        internal string Step="";
        internal Decision? Pending;
        internal bool ReceivedEvidence;
        internal readonly List<MethodFact> HarnessFacts=[];
        internal readonly HashSet<string> PendingTools=new(StringComparer.Ordinal);
        // D-109, #278. Bounded FIFO queue of accepted steering inputs, streaming state, and stop reason.
        internal readonly List<QueuedSteer> SteerQueue=[];
        internal int SteerOrder;
        internal bool Streaming;
        internal string? StopReason;
        internal bool PreserveRunningCommandsOnStop;
        internal readonly Dictionary<string,BackgroundCommand> Commands=new(StringComparer.Ordinal);
        // R-34 (D-46). Set when 六辔 Agent loads a plain-language task: the case ledger, the move the
        // program allows this round and the readings it was computed from.
        internal LiupeiCase? Case;
        // R-44 to R-49 (#418). The ledger of the 六辔 Agent work this turn continues; null for every other turn.
        internal LiupeiJobRecord? Gate;
        internal bool GateAnswer;
        internal volatile bool GateDirect;
        internal string? GateBase;
        internal string? GateHead;
        internal DateTimeOffset GateSince;
        internal int GateCommands;
        // The approval of the yardstick this work is waiting for, if any. "直接交" ends it.
        internal Decision? GateApproval;
        internal CancellationTokenSource GateStop=new();
        internal string? GateStepText;
        internal DateTimeOffset GateStepSince;
        internal LiupeiNext? Next;
        internal LiupeiReinsReading Reins;
        internal int Journalled=-1;
        private bool UsesDialogue=>Executor!="liupei" && Model.Profile.Dialogue &&
            Snapshot.Capabilities.ToolCalling.Availability != CapabilityAvailability.Unavailable;
        private ProjectTools? ActiveProject=>UsesDialogue ? Project : null;
        private SourceStamp[] ExtraGraphStamps=>GraphInputs is {Count:>0} ? GraphInputs.Values.Select(v=>v.Stamp).ToArray() : [];
        private SourceStamp[] TurnSources=>(Method!=null || Executor=="liupei") && ExtraGraphStamps.Length>0
            ? [..Grant.Materials.Select(m=>m.Source),..ExtraGraphStamps]
            : Grant.Materials.Select(m=>m.Source).ToArray();
        private string SystemInstruction()
        {
            var baseText=Contracts.Instruction(Stage,Grant,Skill,Method,UsesDialogue,ActiveProject,ExtraGraphStamps,Executor,ActivePlan,OfferedResources,OffersWeb,CalendarReminderToolEnabled,CalendarJournalToolEnabled,SkillLink!=null,ReviewIntent,BundledReadApps,OffersUi && Correction==null,LeadMode);
            if (Correction!=null) baseText+="\n这一步只允许单独调用 draw_ui 修正上一次的界面，或直接用文字作答。";
            if (PinnedInstructions==null || string.IsNullOrEmpty(PinnedInstructions.PinnedBlock)) return baseText;
            return baseText+"\n\n"+PinnedInstructions.PinnedBlock;
        }
        // The instruction as kept in the session record: the pinned file text is replaced by a description (R-22).
        internal string RecordedInstruction(string sent)
        {
            if (PinnedInstructions is {PinnedBlock.Length:>0} p && sent.EndsWith("\n\n"+p.PinnedBlock,StringComparison.Ordinal))
                sent=sent[..^p.PinnedBlock.Length]+Longe.Agent.PinnedInstructions.Describe(p);
            if (Skill is not {FromLibrary:true}) return sent;
            // R-4. A format change must not silently put private skill content into the journal.
            var section=SkillCatalog.Instruction(Skill);
            var receipt=SkillCatalog.Instruction(Skill,record:true);
            return sent.Contains(section,StringComparison.Ordinal) ? sent.Replace(section,receipt,StringComparison.Ordinal) : receipt;
        }
        private Turn BuildTurn(Line[]? overrideMessages=null)=>Case is { } c ? LoadingTurn(c,overrideMessages) :
            ForCorrection(new(Session.Id,Id,Step,Stage,Question,
            [new("system",SystemInstruction()),..(overrideMessages ?? Messages.ToArray()),
                ..AutoCompacted && overrideMessages==null ? new[]{new Line("system",Longe.Agent.Core.ActiveWorkCompactor.AutoContinuationHint)} : Array.Empty<Line>()],
            TurnSources,Stage==Stage.Propose ? Grant.TargetId : null,
            Contracts.Tools(Stage,Grant,Method,UsesDialogue,ActiveProject,ExtraGraphStamps.Length>0,Executor,ActivePlan!=null,MemoryToolsEnabled,OfferedResources,OffersWeb,CalendarReminderToolEnabled,CalendarJournalToolEnabled,SkillLink!=null,ReviewIntent,BundledReadApps,OffersUi,LeadMode),
            Skill==null ? null : Contracts.Use(Skill),Method,Executor,BoundResources));

        // R-40. Only the tools of the move the program allows this round.
        private Turn LoadingTurn(LiupeiCase c,Line[]? overrideMessages)
        {
            var next=Next ?? throw new DeskError("STALE");
            var tools=c.Ordinary ? [] : c.Tools(next,Reins).Select(LiupeiCase.ToolName).ToArray();
            return new(Session.Id,Id,Step,Stage.Answer,Question,
                [new("system",Contracts.LiupeiLoading(Grant,Skill,Project,c.Summary(next))),..(overrideMessages ?? Messages.ToArray())],
                Grant.Materials.Select(m=>m.Source).ToArray(),null,tools,Skill==null ? null : Contracts.Use(Skill),Method,Executor);
        }
    }

    private const int MaxSteps=8,MaxRounds=40;
    // R-22. Work in a project takes many small steps.
    private const int ProjectSteps=100,ProjectRounds=200;
    // R-3, #276 Step 1. Self-correction feedback for leaked tool calls in plain text.
    internal const string LeakedToolCallCorrectionPrompt="上一步的工具调用以正文形式输出，没有被执行，请用工具调用接口重发";

    private static void InsertReferences(Job job)
    {
        if (job.ReferencesBlock is { BlockText.Length: > 0 } block)
            job.Messages.Insert(job.Messages.Count-1,new("user",block.BlockText));
    }

    private void SetHistory(Job job,HistoryItem[] rows,bool compacted=false)
    {
        // S-12. Route previews and admission count the same host context. Reuse the first reading
        // for a smaller candidate and keep the projection fixed until dispatch, even after append.
        job.ClockCompacted|=compacted;
        if (job.Clock==null && job.Model is RouteModel or GroupTask)
        {
            var previous=rows.LastOrDefault(r=>r.Kind is "accepted" or "answer" or "answered" or "plan");
            job.Clock=RuntimeStamp.Capture(time,job.NextTurn().Tools.Contains(ProjectTools.Run),
                previous==null ? null : job.Session.Events[(int)previous.Seq-1].Time);
        }
        job.PreTurnHistoryRows=rows;
        job.MemoryProjection=ProjectMemoryForJob(job);
        var annotated=AnnotateOversizeHandoff(job.Session,job.Model.Profile,rows);
        job.Messages.Clear();
        job.Messages.AddRange(BuildHistoryLinesWithMemorySnapshots(
            annotated,job.MemoryProjection,job.Question,job.Files,
            tagSourceSeq:job.MemoryToolsEnabled,currentAcceptedSeq:job.AcceptedUserSeq,session:job.Session));
        InsertReferences(job);
        Materialize(job);
        job.HistoryPrefixCount=job.Messages.Count;
    }

    // D-111 (#299, #301). Single unified context budget evaluation via ContextBudgetCore.
    private static Longe.Agent.Core.ContextBudgetEvaluation EvaluateBudget(RuntimeCapabilitySnapshot s,int estimatedInput)=>
        Longe.Agent.Core.ContextBudgetCore.EvaluateProfile(s.Capacity,s.Reserve,s.MaxInput,s.DynamicOutputCeiling,estimatedInput);

    private static int EffectiveMaxInputOf(RuntimeCapabilitySnapshot s)=>
        Longe.Agent.Core.ContextBudgetCore.EffectiveMaxInputOfProfile(s.Capacity,s.Reserve,s.MaxInput,s.DynamicOutputCeiling);

    private static int? RetainWindowTokensOf(RuntimeCapabilitySnapshot? s)=>
        s is { External:true, ContextKnown:true } ? EffectiveMaxInputOf(s) : null;

    // D-111 / S-11. Source selection precedes binding. Measure the authorized, source-independent
    // lines through each candidate's adapter. Only the source with the same group and wire prefix
    // may use a prior count. Files, memory and source-dependent instructions are rechecked at Prepare.
    private Func<RouteModel,int> AdmissionMeter(Conversation s,GroupModel group,string instruction,
        string[] tools,HistoryItem[] history,string question,out RuntimeStamp clock,bool tagSourceSeq=false)
    {
        var previous=history.LastOrDefault(r=>r.Kind is "accepted" or "answer" or "answered" or "plan");
        clock=RuntimeStamp.Capture(time,tools.Contains(ProjectTools.Run),
            previous==null ? null : s.Events[(int)previous.Seq-1].Time);
        var rows=history.Select(row=>row.Files is {Length:>0} files
            ? row with {Text=row.Text+"\n"+Attachments.Names(files),Files=null} : row).ToArray();
        var lines=BuildHistoryLinesWithMemorySnapshots(rows,null,question,null,tagSourceSeq,session:s);
        var turn=ProjectClocks(new Turn(s.Id,"","",Stage.Answer,question,[new("system",instruction),..lines],
            [],null,tools),lines.Count,clock,[],false);
        return candidate=>ContextMeasurement.Read(candidate,s,turn,turn.CurrentInputStart ?? lines.Count,
            selection:group.Group.ModelId).Reading.Input;
    }

    private static bool Fits(Job job,Turn turn)=>Fits(job,Meter(job,turn));
    private static bool Fits(Job job,MeasuredContext context)=>EvaluateBudget(job.Snapshot,context.Reading.Input).Fits;

    private HistoryItem[] History(Conversation s,Access view)=>
        ContextView.Authorized(s,view.From,view.Handoff,ErasedIn(s).ToHashSet(StringComparer.Ordinal));

    private object Compress(SessionVersion input)
    {
        var s=log.Read(input.Session);
        if (log.IsDeletionReserved(s.Id)) throw new DeskError("DELETING");
        Fresh(s,input.Expected);
        Idle(s);
        var view=View(s);
        RuntimeCapabilitySnapshot? snapshot=null;
        if (Resolve(s.Model) is { } adapter)
        {
            snapshot=ResolveSnapshot(adapter,view.Grant,false,ReadEditor());
            if (!snapshot.AllowsCompaction) throw new DeskError("UNSUPPORTED");
        }
        view.Grant.Check();
        var erased=ErasedIn(s).ToHashSet(StringComparer.Ordinal);
        var redacted=Math.Max(s.Origin?.RedactedThrough ?? 0,s.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var sidecar=s.Incognito ? null : ActiveWorkSidecar.ReadFiltered(log.DirectoryPath,s.Id,redacted,s.Seq,erased);
        var result=ContextView.Compact(s,History(s,view),previousSidecar:sidecar,erasedIds:erased,
            authorizedAfter:view.From,effectiveMaxInputTokens:RetainWindowTokensOf(snapshot),projectRoot:PresentRoot(s));
        Summarize(s,result);
        return new CompressView(s.Seq,result.Before,result.After,result.References);
    }

    private void Summarize(Conversation s,Condensed result)
    {
        // Pure local projection, separate from provider usage. References preserve the original order.
        log.Append(s,new Note("summary",result.Text,Code:"LOCAL_BYTES",References:result.References,
            Usage:new Usage(result.Before,result.After)));
        if (!s.Incognito && result.ActiveWork!=null)
            ActiveWorkSidecar.TrySave(log.DirectoryPath,s.Id,result.ActiveWork,binding.Space);
    }

    // R-2, R-10, #224, D-111 (#301). Only builds the context. The caller persists the summary after every
    // admission check has passed, so a refused submission leaves the journal unchanged.
    private Condensed? Prepare(Job job,Access view,bool ignoreBusy=false)
    {
        var s=job.Session;
        var rows=History(s,view);
        SetHistory(job,rows);
        if (Fits(job,job.NextTurn())) return null;
        if (!job.Snapshot.AllowsCompaction) throw new DeskError("CAPACITY");
        var erased=ErasedIn(s).ToHashSet(StringComparer.Ordinal);
        var redacted=Math.Max(s.Origin?.RedactedThrough ?? 0,s.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var sidecar=s.Incognito ? null : ActiveWorkSidecar.ReadFiltered(log.DirectoryPath,s.Id,redacted,s.Seq,erased);
        Condensed result;
        try
        {
            result=ContextView.Compact(s,rows,ignoreBusy,previousSidecar:sidecar,erasedIds:erased,
                authorizedAfter:view.From,effectiveMaxInputTokens:RetainWindowTokensOf(job.Snapshot),projectRoot:PresentRoot(s));
        }
        catch (DeskError) { throw new DeskError("CAPACITY"); }
        SetHistory(job,[new(s.Seq+1,"summary",result.Text),..rows[^result.RetainedCount..]],compacted:true);
        // R-10. Admission is a new user intent, even when the history
        // needed to shrink first. Only a committed intra-turn checkpoint resumes.
        if (!Fits(job,Meter(job,job.NextTurn(),compacted:true))) throw new DeskError("CAPACITY");
        return result;
    }

    private static ModelError RepeatedCallError(Longe.Agent.Core.RepeatedCallHit hit)=>
        new("LOOP_REPEATED_CALL",settled:false,
            detail:$"模型连续 {hit.ConsecutiveCount} 次用同样的参数调用 {Contracts.PlainName(hit.ToolName)} 并得到同样的结果，已停下。可以换个说法、换模型，或直接点继续。");

    private static SteerTurnPhase TurnPhaseOf(JobState? phase)=>phase switch
    {
        null => SteerTurnPhase.Idle,
        JobState.Accepted => SteerTurnPhase.Accepted,
        JobState.Running => SteerTurnPhase.Running,
        JobState.Waiting => SteerTurnPhase.Waiting,
        JobState.Stopping => SteerTurnPhase.Stopping,
        JobState.Completed => SteerTurnPhase.Completed,
        JobState.Declined => SteerTurnPhase.Declined,
        JobState.Failed => SteerTurnPhase.Failed,
        JobState.Stopped => SteerTurnPhase.Stopped,
        JobState.Interrupted => SteerTurnPhase.Interrupted,
        _ => SteerTurnPhase.Idle
    };

    private static SteerWaitKind WaitKindOf(Job? job)=>job?.Pending?.Kind switch
    {
        null => SteerWaitKind.None,
        "plan" or ProjectPlan.DecisionKind or ProjectPlan.AmendDecisionKind or "covenant" => SteerWaitKind.PlanConfirm,
        "action" => SteerWaitKind.ActionApproval,
        "document" => SteerWaitKind.DocApproval,
        "question" => SteerWaitKind.Question,
        _ => SteerWaitKind.DocApproval
    };

    private static SteerBoundaryFacts BoundaryFactsOf(Job job)
    {
        var s=job.Session;
        var toolsBalanced=job.PendingTools.Count==0 && ContextView.Balanced(
            s.Events.Where(e=>e.Item.Task==job.Id && e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
                .Select(e=>(e.Item.Step,e.Item.Kind=="tool")));
        var noPendingApproval=job.Pending==null;
        var noActiveIssuing=s.Document?.State is not (OperationState.Issuing or OperationState.Unknown);
        var notStreaming=!job.Streaming;
        var notWaitingPlan=WaitKindOf(job)!=SteerWaitKind.PlanConfirm;
        return new SteerBoundaryFacts(toolsBalanced,noPendingApproval,noActiveIssuing,notStreaming,notWaitingPlan);
    }

    // R-3, D-109 (#278). Settle every remaining queued steering input as `steerNotDelivered` before
    // any terminal turn transition, and restore them to draft ONLY when no newer draft exists (R-16).
    private QueuedSteer[] SettleUndeliveredSteers(Job job,string reasonCode)
    {
        var s=job.Session;
        var batch=job.SteerQueue.ToArray();
        if (batch.Length==0) return [];
        var settled=new List<QueuedSteer>(batch.Length);
        foreach (var st in batch)
        {
            if (s.Steers.TryGetValue(st.Request,out var rec) && rec.Status=="queued")
            {
                log.Append(s,new Note("steerNotDelivered",st.Text,job.Id,
                    Request:st.Request,Code:reasonCode,
                    Attachments:st.Attachments.Length==0 ? null : st.Attachments,
                    References:[st.AcceptedSeq],Generation:binding.Generation));
                settled.Add(st);
            }
            job.SteerQueue.Remove(st);
        }
        return [..settled];
    }

    // D-109. Finish with the completed answer when the continuation cannot fit or a queued attachment
    // can no longer be read. The queued text then returns to the draft with the task's terminal record.
    // D-83. Shorten can rebuild the turn from job.Messages, so the answer joins them before older tool
    // output is trimmed. It stays there only when the task continues.
    private bool CanContinueWithSteers(Job job,Line answer)
    {
        job.Messages.Add(answer);
        var fits=false;
        try
        {
            var candidate=BuildMessagesWithSteers(job,job.SteerQueue);
            var continuation=job.NextTurn(candidate.ToArray());
            if (job.Project!=null && !Fits(job,continuation)) continuation=Shorten(job,continuation,candidate);
            fits=Fits(job,continuation);
        }
        catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException) { }
        if (!fits) job.Messages.RemoveAt(job.Messages.Count-1);
        return fits;
    }

    private void RestoreReturnedSteersToDraft(Conversation s,QueuedSteer[] returnedSteers)
    {
        if (returnedSteers.Length==0 || s.ReadOnly || s.Archived || !binding.Space.AllowsChange) return;
        // R-16: Never overwrite an existing unsent draft (e.g. typed in another window).
        if (s.Draft.Length>0 || s.DraftFiles.Length>0) return;
        var mergedText=string.Join("\n\n",returnedSteers.Select(st=>st.Text).Where(t=>t.Length>0));
        var mergedFiles=returnedSteers.SelectMany(st=>st.Attachments)
            .GroupBy(f=>f.Id,StringComparer.Ordinal).Select(g=>g.First()).ToArray();
        if (mergedText.Length>0 || mergedFiles.Length>0)
            log.Append(s,new Note("draft",mergedText,Attachments:mergedFiles.Length==0 ? null : mergedFiles));
    }

    private void Move(Job job,JobSignal signal,string kind,string text="",string? code=null,
        DocumentFact? document=null,AuthorizationProvenance? provenance=null,LiupeiCaseRecord? liupei=null,
        ProjectPlanDraft? projectPlanDraft=null,ProjectPlanRecord? projectPlan=null,string? announcedAction=null,
        string? detail=null,DateTimeOffset? resetAt=null,string? ui=null,RemoteTurnStamp? remoteTurn=null)
    {
        var s=job.Session;
        if (s.Task!=job.Id || s.Phase==null) throw new DeskError("STALE");
        var next=Decisions.Advance(s.Phase.Value,signal) ?? throw new DeskError("STALE");
        if (Conversation.IsTerminal(next) && job.SteerQueue.Count>0)
        {
            var reasonCode=signal switch
            {
                JobSignal.Halted => job.StopReason ?? "USER_STOP",
                JobSignal.Decline => code ?? "DECLINED",
                JobSignal.Finish => code ?? "TASK_COMPLETED",
                _ => code ?? "INTERRUPTED"
            };
            // D-109. Keep the task recoverable until the draft write is durable.
            var returnedSteers=SettleUndeliveredSteers(job,reasonCode);
            RestoreReturnedSteersToDraft(s,returnedSteers);
        }
        log.Append(s,new Note(kind,text,job.Id,next,Code:code,Document:document,Step:job.Step,
            Generation:binding.Generation,Provenance:provenance,Liupei:liupei,
            ProjectPlanDraft:projectPlanDraft,ProjectPlan:projectPlan,AnnouncedAction:announcedAction,
            Detail:detail,ResetAt:resetAt,Ui:ui,RemoteTurn:remoteTurn));
        // CR-26 (#234). Drive TaskBoard single-writer transitions strictly from authoritative journal phases.
        // A completed job may still append workspaceDiff before releasing its slot.
        if (next != JobState.Completed)
            NotifyTaskBoardPhase(s.Id,next,code,s.Seq);
    }

    private async Task DriveAsync(Job job)
    {
        job.RearviewId=binding.Trace.Begin("turn",job.Session.Id,job.Id);
        try
        {
            if (job.Project!=null && !job.Project.ProbesOnly && job.Executor=="longe")
            {
                try { job.WorkspaceBefore=await Task.Run(()=>WorkspaceAudit.Capture(job.Project.Root)).ConfigureAwait(false); }
                catch (Exception e) when (e is not OutOfMemoryException) { }
                if (job.Gate!=null)
                {
                    job.GateSince=DateTimeOffset.UtcNow;
                    job.GateHead=await Task.Run(()=>WorkspaceAudit.Head(job.Project.Root)).ConfigureAwait(false);
                }
                // R-46 item 6. Remember the version before this work's first change, for the one comparison run.
                if (job.Gate is {BaseRef:null})
                {
                    try { job.GateBase=await Task.Run(()=>WorkspaceAudit.BaseRef(job.Project.Root)).ConfigureAwait(false); }
                    catch (Exception e) when (e is not OutOfMemoryException) { }
                }
            }
            lock (sync)
            {
                Check(job,false);
                Move(job,JobSignal.Start,"running");
            }
            if (Refused(job)) return;
            // R-34 (D-46). 六辔 Agent without a table runs the loading loop instead.
            if (job.Case!=null)
            {
                await LoadAsync(job).ConfigureAwait(false);
                return;
            }
            // R-9. Eight steps without the user, and a hard limit however often they answer.
            // #336. Ranged reading of 300k-char notes / multi-page search may take 20+ chunks in one turn.
            var (steps,rounds)=job.Project!=null ? (ProjectSteps,ProjectRounds)
                : (job.BoundSearchResource!=null || job.BoundRangeResource!=null || job.BoundTypesetResource!=null) ? (64,128)
                : (MaxSteps,MaxRounds);
            int left=steps;
            for (var round=1;round<=rounds && left-->0;round++)
            {
                // R-47 item 9 (#418). After "直接交" the executor finishes the step it was on, and the work is delivered.
                if (job.Gate!=null && job.GateDirect && round>1)
                {
                    if (await GateAsync(job,new("你点了直接交，停在这一步。",[],new(0,0)),true).ConfigureAwait(false)) continue;
                    return;
                }
                var (turn,reply,callErrors,leakedToolCall)=await GenerateAsync(job,round).ConfigureAwait(false);
                string? ui=null;
                if (job.Correction!=null || GeneratedUiTools.Handles(turn,reply))
                {
                    lock (sync)
                    {
                        if (HandleUi(job,turn,ref reply,round<rounds && left>0,out ui)) continue;
                    }
                }
                // R-3, #276 Step 1. Leaked tool call in plain text: never parse arguments or execute tools;
                // feed explicit correction message back to the model (shares ConsecutiveToolErrors limit).
                if (leakedToolCall!=null)
                {
                    binding.Space.RequireChange();
                    lock (sync)
                    {
                        Check(job);
                        job.Messages.Add(new("assistant","[上一步尝试以正文输出工具调用，已被扣留且未执行]"));
                        job.Messages.Add(new("user",LeakedToolCallCorrectionPrompt));
                    }
                    continue;
                }
                // D-87. Self-healing feedback for malformed or disallowed tool calls: return precise errors as
                // role="tool" messages so the LLM fixes its call on the next step instead of blind retries or DENIED.
                if (callErrors!=null)
                {
                    binding.Space.RequireChange();
                    lock (sync)
                    {
                        Check(job);
                        // Both wires replay arguments as a JSON object, so text that is not one cannot go back.
                        job.Messages.Add(new("assistant",reply.Text,reply.Calls.Select(Contracts.Replayable).ToArray(),
                            PrivateReasoning:reply.PrivateReasoning));
                        for (int i=0;i<reply.Calls.Length;i++)
                        {
                            var bad=reply.Calls[i];
                            var name=Contracts.PlainName(bad.Name);
                            var key=turn.Step+"/"+i+"/"+bad.Id;
                            var reason=callErrors.TryGetValue(bad.Id,out var errText)
                                ? errText
                                : "未执行：同一步存在参数无效的调用，请修正后重新调用。";
                            var brief=callErrors.ContainsKey(bad.Id) ? "参数校验未通过，已反馈模型修正" : "同批存在无效调用，未执行";
                            log.Append(job.Session,new Note("tool",$"调用校验 {name}",job.Id,Step:key,Code:name,Generation:binding.Generation));
                            // Never started: the ledger records a refusal, and the turn check must not count a run.
                            log.Append(job.Session,new Note("toolResult",brief,job.Id,Step:key,Code:"TOOL_FAILED",Generation:binding.Generation));
                            var line=new Line("tool",reason,Correlation:bad.Id);
                            job.ToolMeta[line]=new ToolMessageMeta(name,null,Failed:true,++job.ToolSeq);
                            job.Messages.Add(line);
                        }
                    }
                    continue;
                }
                // Host R-27. The reply is settled. Tools, questions and proposals would begin new work.
                if (reply.Calls.Length>0) binding.Space.RequireChange();
                if (reply.Calls.Any(c=>WebTools.Known(c.Name)))
                {
                    if (await WebAsync(job,turn,reply).ConfigureAwait(false)) left=steps;
                    continue;
                }
                if (reply.Calls.Any(c=>ProjectTools.Known(c.Name)))
                {
                    job.TurnHadExternalOrToolOutput=true;
                    // Verify admitted only tools of this turn. A question or a proposal never has company.
                    if (await WorkAsync(job,turn,reply).ConfigureAwait(false)) left=steps;
                    continue;
                }
                if (reply.Calls.Length>0 && reply.Calls.All(c=>c.Name is Contracts.Read or Contracts.Graph or Contracts.Harness or Dialogue.Todo or ResourceWritePolicy.ToolName or ManuscriptTypesetTool.ToolName ||
                    LiupeiGateText.Known(c.Name) ||
                    ResourceGrantPolicy.IsReadTool(c.Name) ||
                    BundledAppTools.Known(c.Name) ||
                    Longe.Agent.Memory.DesktopMemoryTools.Known(c.Name) ||
                    CalendarTools.Known(c.Name) || LocalSkillTools.Known(c.Name) || LeadTools.Known(c.Name)))
                {
                    await ReadAsync(job,turn,reply).ConfigureAwait(false);
                    continue;
                }
                // R-45 (#418). 六辔 Agent finishing: the verdict table, not the executor, decides what comes next.
                if (job.Gate!=null && reply.Calls.Length==0 && ui==null && job.Stage==Stage.Answer &&
                    !reply.NeedsInput && !reply.Text.TrimStart().StartsWith("需要确认",StringComparison.Ordinal) && job.SteerQueue.Count==0)
                {
                    if (await GateAsync(job,reply,round>=rounds || left<=0).ConfigureAwait(false)) continue;
                    return;
                }
                // S-9. No background command may write after the turn's final receipt.
                // A project plan can atomically close this turn and start its successor in Decide.
                if (reply.Calls.Length==0 || reply.Calls.Any(c=>c.Name is ProjectPlan.Tool or Contracts.Propose))
                    await DrainCommandsAsync(job).ConfigureAwait(false);
                Decision decision;
                IReadOnlyDictionary<string,string>? todoReplies=null;
                lock (sync)
                {
                    Check(job);
                    job.Visible.Clear();
                    var unresolved=reply.NeedsInput || reply.Text.TrimStart().StartsWith("需要确认",StringComparison.Ordinal);
                    if (job.Executor=="liupei")
                    {
                        // LB75-001, R-28..R-32, D-40. Whenever a table is present or drafting/planning is attempted,
                        // 六辔 Agent must have executed the deterministic local harness first.
                        var hasTable=turn.Sources.Any(s=>!s.Instruction);
                        if ((hasTable || reply.Calls.Length==1 || job.Stage==Stage.Plan) && job.HarnessFacts.Count==0)
                            throw new DeskError("NO_EVIDENCE");
                        if (job.HarnessFacts.Count>0 && (reply.Calls.Length==1 || job.Stage==Stage.Plan))
                        {
                            var gates=job.HarnessFacts.Select(f=>f.Harness?.DraftGate).ToArray();
                            if (gates.Contains("deniedScope")) throw new DeskError("SCOPE_VIOLATED");
                            if (gates.Contains("deniedAuthority")) throw new DeskError("NO_EDITOR");
                            if (gates.Contains("deniedRollbackUnverified"))
                            {
                                Move(job,JobSignal.Finish,"answer",reply.Text,"ROLLBACK_UNVERIFIED");
                                return;
                            }
                            if (!gates.All(g=>g=="allowDraft"))
                            {
                                var stopCode=job.HarnessFacts.Select(f=>f.Code).FirstOrDefault(c=>c!=null)
                                    ?? (unresolved ? "NEEDS_INPUT" : null);
                                Move(job,JobSignal.Finish,"answer",reply.Text,stopCode);
                                return;
                            }
                        }
                    }
                    if (reply.Calls.FirstOrDefault(c=>c.Name==Dialogue.Ask) is { } askCall)
                    {
                        // D-87. Allow update_todos to land right before suspending on ask_user in the same step.
                        todoReplies=RecordTodos(job,turn,reply);
                        var questions=Dialogue.Questions(askCall);
                        var until=Now+Dialogue.Patience;
                        var lead=string.IsNullOrWhiteSpace(reply.Text) ? null : reply.Text.Trim();
                        decision=new(Wire.Digest(new QuestionGrantIdPayload(job.Id,job.Step,questions,job.Grant.Revision,until)),"question",
                            string.Join("\n",questions.Select(q=>q.Question)),null,until,questions:questions,lead:lead);
                        log.Append(job.Session,new Note("question",decision.Text,job.Id,
                            Decisions.Advance(job.Session.Phase!.Value,JobSignal.Prompt) ?? throw new DeskError("STALE"),
                            Step:job.Step,Questions:questions,Lead:lead,Generation:binding.Generation));
                        NotifyTaskBoardPhase(job.Session.Id,JobState.Waiting,null,job.Session.Seq);
                    }
                    else if (reply.Calls is [{Name:ProjectPlan.Tool} planCall])
                    {
                        // T-98, R-22, R-27 (#156). Plan mode only, strictly read-only, independent decision kind.
                        if (job.Project==null || job.Project.ProbesOnly || job.Project.Mode!=AccessMode.Plan || job.Session.Mode!=AccessMode.Plan)
                            throw new DeskError("STALE");
                        var draft=ProjectPlan.Parse(planCall,job.Project.Root);
                        var digest=ProjectPlan.Digest(draft);
                        var until=Now+Dialogue.Patience;
                        var grantId=Wire.Digest(new ProjectPlanGrantIdPayload(ProjectPlan.DecisionKind,job.Id,job.Step,digest,job.Grant.Revision,until));
                        var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,
                            job.Snapshot,grantId,"accept_project_plan",job.Step,planCall.Id,null,
                            ProjectPlan.Tool,job.Snapshot.RuntimeVersion,Contracts.ToolSchemaDigest(ProjectPlan.Tool),null,until);
                        decision=new(grantId,ProjectPlan.DecisionKind,draft.Goal,null,until,
                            provenance:provenance,projectPlan:draft,projectPlanDigest:digest);
                        Move(job,JobSignal.Prompt,"projectPlanReview",draft.Goal,provenance:provenance,projectPlanDraft:draft);
                        decision.PlanSeq=job.Session.Seq;
                    }
                    else if (reply.Calls is [{Name:ProjectPlan.AmendTool} amendCall])
                    {
                        // D-89 (#178). Plan amendment only when this turn holds a frozen ActivePlan.
                        if (job.Project==null || job.Project.ProbesOnly || job.ActivePlan==null)
                            throw new DeskError("STALE");
                        var draft=ProjectPlan.ParseAmend(amendCall,job.ActivePlan,job.Project.Root);
                        var digest=ProjectPlan.Digest(draft);
                        var until=Now+Dialogue.Patience;
                        var grantId=Wire.Digest(new ProjectPlanGrantIdPayload(ProjectPlan.AmendDecisionKind,job.Id,job.Step,digest,job.Grant.Revision,until));
                        var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,
                            job.Snapshot,grantId,"amend_project_plan",job.Step,amendCall.Id,null,
                            ProjectPlan.AmendTool,job.Snapshot.RuntimeVersion,Contracts.ToolSchemaDigest(ProjectPlan.AmendTool),null,until);
                        decision=new(grantId,ProjectPlan.AmendDecisionKind,draft.Goal,null,until,
                            provenance:provenance,projectPlan:draft,projectPlanDigest:digest,previousPlan:job.ActivePlan);
                        Move(job,JobSignal.Prompt,"projectPlanAmendReview",draft.Goal,provenance:provenance,projectPlanDraft:draft);
                        decision.PlanSeq=job.Session.Seq;
                    }
                    else if (reply.Calls.Length==1)
                    {
                        var args=Contracts.Parse<Contracts.ProposalArgs>(reply.Calls[0]);
                        var proposal=Proposal.Review(binding,job.Session,job.Grant,args.TargetId,args.Text,Now);
                        documents.Available(proposal.Fact);
                        var action=proposal.File.Exists ? "update_document" : "create_document";
                        var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,
                            job.Snapshot,proposal.Fact.Binding,action,job.Step,reply.Calls[0].Id,
                            proposal.Fact.Id,Contracts.Propose,binding.EditorVersion,
                            Contracts.ToolSchemaDigest(Contracts.Propose),proposal,proposal.Until);
                        decision=new(proposal.Fact.Binding,"document","请核对一份文档的修改。",
                            proposal,proposal.Until,provenance);
                        Move(job,JobSignal.Prompt,"review",decision.Text,document:proposal.Fact,
                            provenance:provenance);
                    }
                    else if (job.Stage==Stage.Plan && !unresolved)
                    {
                        if (job.Grant.Materials.Length>0 && !job.ReceivedEvidence) throw new DeskError("NO_EVIDENCE");
                        var until=Now.AddMinutes(10);
                        var grantId=Wire.Digest(new PlanApprovalGrantIdPayload(job.Id,job.Step,reply.Text,job.Grant.Revision,until));
                        var provenance=ApprovalVerifier.CreateProvenance(binding,job.Session,job.Grant,
                            job.Snapshot,grantId,"approve_plan",job.Step,null,null,"plan_approval",
                            job.Snapshot.RuntimeVersion,job.Snapshot.ToolCatalogDigest,null,until);
                        decision=new(grantId,"plan",reply.Text,null,until,provenance);
                        Move(job,JobSignal.Prompt,"plan",reply.Text,provenance:provenance);
                    }
                    else
                    {
                        // R-3, D-109 (#278). A mid-stream steer does not interrupt the streaming step; once the
                        // step settles at a safe boundary with remaining budget, continue into the next step so
                        // queued steers deliver instead of being dropped prematurely.
                        if (job.Executor=="longe" && LocalAgents.Seat(job.Session.Model)==null &&
                            job.Stage==Stage.Answer && !unresolved && job.SteerQueue.Count>0 &&
                            round<rounds && left>0 && binding.Space.AllowsRequest)
                        {
                            var answer=new Line("assistant",reply.Text,PrivateReasoning:reply.PrivateReasoning);
                            if (CanContinueWithSteers(job,answer))
                            {
                                // D-109. This answer is complete. Record it before the next request, so a later
                                // failure, stop or restart cannot take it back from the user or from history.
                                log.Append(job.Session,new Note("answer",reply.Text,job.Id,Step:job.Step,Ui:ui,
                                    Generation:binding.Generation));
                                continue;
                            }
                        }
                        // Skills R-13. A text claim alone cannot complete a requested report or draft.
                        if (job.ReviewIntent!=null && (job.ImprovementTarget==null ? job.Review?.Published!=true : !job.ProposedSkill))
                        {
                            var detail=job.ImprovementTarget==null ? "未生成审查报告。请检查技能库连接后重新审查。" :
                                job.Review==null ? "未能核对原技能。请重新审查后再改进。" : "未生成改进草稿。请核对原技能后重试。";
                            binding.Trace.Mark(job.RearviewId,"turn",RearviewMark.Failed);
                            Move(job,JobSignal.Fail,"failed",detail,"SKILL_REVIEW_INCOMPLETE",detail:detail);
                            return;
                        }
                        // R-3, T-94, #277 Tier A. Mark normal tool-less answers that announced a next step
                        // without calling any tool; never trigger automatic follow-up requests.
                        string? answerCode=unresolved ? "NEEDS_INPUT" : null;
                        string? announcedAction=null;
                        if (ui==null && answerCode==null &&
                            job.Executor=="longe" &&
                            job.Case==null &&
                            job.Stage==Stage.Answer &&
                            job.Session.Mode!=AccessMode.Plan &&
                            job.Project?.Mode!=AccessMode.Plan &&
                            job.Model is not LocalAgent &&
                            turn.Tools.Length>0)
                        {
                            var announced=AnnouncedNextStep.Detect(reply.Text,reply.Calls.Length>0,reply.FinishReason);
                            if (announced.Detected)
                            {
                                answerCode="ANNOUNCED_NOT_DONE";
                                announcedAction=announced.ActionSummary;
                            }
                        }
                        // R-27, S-108 (#419). A turn bound to a frozen plan that has not met the plan's verification
                        // is sent back once, with the facts, before it can end.
                        if (ui==null && (answerCode is null or "ANNOUNCED_NOT_DONE") && job.Executor=="longe" && job.Case==null && job.ActivePlan!=null &&
                            job.Project is {ProbesOnly:false} planProject && job.Stage==Stage.Answer && job.Model is not LocalAgent &&
                            TurnCheck.Project(job.Session,projectRoot:planProject.Root,provisional:job.Id)
                                .FirstOrDefault(c=>c.Task==job.Id) is { } check &&
                            TurnCheckDecisions.WorkOrder(true,(check.MissingVerifyCommands?.Length ?? 0)>0,
                                (check.FailedVerifyCommands?.Length ?? 0)>0,job.WorkOrders,check.DeniedActions.Length>0,
                                job.Cancel.IsCancellationRequested || job.Session.Phase==JobState.Stopping,
                                job.Session.Mode==AccessMode.Plan || planProject.Mode==AccessMode.Plan,
                                !(round<rounds && left>0),CommandRuntime.Unavailable(planProject.Mode)!=null))
                        {
                            job.WorkOrders++;
                            var order=TurnCheck.WorkOrderText(check);
                            // As with D-109, what the executor already said stays with the user and in history.
                            if (!string.IsNullOrWhiteSpace(reply.Text))
                                log.Append(job.Session,new Note("answer",reply.Text,job.Id,Step:job.Step,Generation:binding.Generation));
                            log.Append(job.Session,new Note("workOrder",order,job.Id,Step:job.Step,Generation:binding.Generation));
                            job.Messages.Add(new("assistant",reply.Text,PrivateReasoning:reply.PrivateReasoning));
                            job.Messages.Add(new("user",order));
                            continue;
                        }
                        binding.Trace.Mark(job.RearviewId,"turn",RearviewMark.Ok);
                        Move(job,JobSignal.Finish,"answer",reply.Text,answerCode,announcedAction:announcedAction,ui:ui);
                        return;
                    }
                    job.Pending=decision;
                }
                var remaining=decision.Until-Now;
                if (remaining<=TimeSpan.Zero) throw new DeskError("EXPIRED");
                var outcome=await decision.Answer.Task.WaitAsync(remaining,time,job.Cancel.Token).ConfigureAwait(false);
                if (outcome.Course==Course.End) return;
                left=steps;
                lock (sync)
                {
                    Check(job);
                    switch (decision.Kind,outcome.Course)
                    {
                        case ("question",Course.Answered):
                            job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                            foreach (var c in reply.Calls)
                                job.Messages.Add(new("tool",todoReplies!=null && todoReplies.TryGetValue(c.Id,out var todoText) ?
                                    todoText : outcome.Text,Correlation:c.Id));
                            continue;
                        case (ProjectPlan.DecisionKind,Course.Withdrawn):
                            // D-87. The conversation left plan mode, so propose_plan is gone. Asking for a revised plan would be wrong.
                            job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                            job.Messages.Add(new("tool",outcome.Text,Correlation:reply.Calls[0].Id));
                            continue;
                        case (ProjectPlan.DecisionKind,Course.Revise):
                            // Keep tool-call pairs balanced when revising a propose_plan tool call.
                            job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                            job.Messages.Add(new("tool","用户要求按以下意见修改计划，请修订后重新调用 propose_plan：\n"+outcome.Text,
                                Correlation:reply.Calls[0].Id));
                            continue;
                        case (ProjectPlan.AmendDecisionKind,Course.Approved or Course.Revise or Course.Denied):
                        {
                            job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
                            var toolReply=outcome.Course switch
                            {
                                Course.Approved=>$"用户已批准修订计划契约（新契约 #{job.ActivePlan?.PlanSeq}，修订自 #{decision.PreviousPlan?.PlanSeq}），请按更新后的契约继续执行（访问权限未改变）。",
                                Course.Revise=>"用户要求按以下意见调整计划修订，请重新调用 amend_plan 或继续按原计划执行：\n"+outcome.Text,
                                _=>"用户拒绝了计划修订，原计划契约（#"+decision.PreviousPlan?.PlanSeq+"）保持不变，请按原计划继续或向用户说明。"
                            };
                            job.Messages.Add(new("tool",toolReply,Correlation:reply.Calls[0].Id));
                            continue;
                        }
                        case ("plan",Course.Revise):
                            job.Messages.Add(new("assistant",decision.Text));
                            job.Messages.Add(new("user","请按下面的意见修改计划，再给我确认。\n"+outcome.Text));
                            continue;
                        case ("plan",Course.Draft):
                            job.Messages.Add(new("assistant",decision.Text));
                            job.Messages.Add(new("user","我已确认计划。请给出一份完整文档的提案，等我另行批准。"));
                            job.Stage=Stage.Propose;
                            continue;
                        default:
                            throw new DeskError("STALE");
                    }
                }
            }
            throw new DeskError("STEP_LIMIT");
        }
        catch (Exception err) when (err is not OutOfMemoryException)
        {
            await DrainCommandsAsync(job).ConfigureAwait(false);
            lock (sync)
            {
                // S-9. A stop or a failed final check can invalidate the words held during command cleanup.
                job.Visible.Clear();
                var s=job.Session;
                try
                {
                    if (s.Task!=job.Id || s.ReadOnly || !s.Busy) return;
                    foreach (var step in job.PendingTools.ToArray())
                    {
                        var started=s.Events.Any(e=>e.Item.Task==job.Id && e.Item.Step==step && e.Item.Kind=="toolStarted");
                        log.Append(s,new Note("toolInterrupted",Task:job.Id,Step:step,
                            Code:started ? "TOOL_OUTCOME_UNKNOWN" : "TOOL_NOT_STARTED",
                            Generation:binding.Generation));
                        job.PendingTools.Remove(step);
                    }
                    // GenerateAsync has already written the end record of the last attempt.
                    if (s.Phase==JobState.Stopping) return; // The last callback still owns the turn.
                    var full=binding.Space.Report(err,"sessions");
                    var code=err switch
                    {
                        _ when full=>StorageRules.Code,
                        ModelError e=>e.Code, DeskError e=>e.Code,
                        TimeoutException=>"EXPIRED", _=>"INTERRUPTED"
                    };
                    var modelErr=err as ModelError;
                    var detailText=modelErr?.Detail is {Length:>0} d ? d : "执行中断。";
                    // Host R-27. Paused storage is not a failure of the task. It waits for the user to check it.
                    if (code==StorageRules.Code)
                    {
                        binding.Trace.Mark(job.RearviewId,"turn",RearviewMark.Unknown);
                        Move(job,JobSignal.Interrupt,"interrupt","本机存储已暂停保护，这次执行没有继续。",code,s.RecoveredDocument());
                    }
                    else if (s.Phase==JobState.Accepted)
                    {
                        binding.Trace.Mark(job.RearviewId,"turn",RearviewMark.Unknown);
                        Move(job,JobSignal.Interrupt,"interrupt",code:code);
                    }
                    else
                    {
                        binding.Trace.Mark(job.RearviewId,"turn",RearviewMark.Failed);
                        Move(job,JobSignal.Fail,"failed",detailText,code,s.RecoveredDocument(),
                            detail:modelErr?.Detail,resetAt:modelErr?.ResetAt);
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException) { s.MarkBroken(); }
            }
        }
        finally
        {
            await DrainCommandsAsync(job).ConfigureAwait(false);
            Task cleanup;
            lock (sync)
            {
                job.Pending=null;
                cleanup=job.Cleanup;
            }
            try { await cleanup.ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException) { /* preserve the first stop reason */ }
            WorkspaceDiffSummary? workspaceDiff=null;
            if (job.WorkspaceBefore is { } beforeSnap && job.Project!=null && !job.Project.ProbesOnly && job.Executor=="longe")
            {
                try
                {
                    var afterSnap=await Task.Run(()=>WorkspaceAudit.Capture(job.Project.Root)).ConfigureAwait(false);
                    workspaceDiff=WorkspaceAudit.Diff(beforeSnap,afterSnap);
                }
                catch { }
            }
            lock (sync)
            {
                var s=job.Session;
                try
                {
                    if (workspaceDiff!=null && s.Task==job.Id && !s.ReadOnly && binding.Space.AllowsChange &&
                        s.Events.Any(e=>e.Item.Task==job.Id && e.Item.Kind=="tool"))
                    {
                        log.Append(s,new Note("workspaceDiff",
                            workspaceDiff.GitAvailable ? $"工作区对账：{workspaceDiff.ChangedPaths.Length} 项变化" : "非 Git 目录或无法安全读取 Git 状态，未自动对账工作区其余变动",
                            job.Id,Generation:binding.Generation,WorkspaceDiff:workspaceDiff));
                    }
                    // S-9 / #63 D03. Keep the slot occupied until callbacks have drained. One durable
                    // terminal event and the release of the slot are visible together.
                    if (s.Task==job.Id && !s.ReadOnly && s.Phase==JobState.Stopping)
                    {
                        if (job.Snapshot.HasProvenCancellation)
                            Move(job,JobSignal.Halted,"stopped","已终止。",document:s.RecoveredDocument(),
                                // R-43. A stop the user asked for is still delivered, with the program's half of the card.
                                liupei:job.Case is { } c ? c.Snapshot("delivery",job.Next,job.Reins,
                                    delivery:c.Card("按你的要求停下了。","",true)) : null);
                        else
                            Move(job,JobSignal.Interrupt,"interrupt","停止请求已发出，缺少终止证据，状态待核对。",
                                "CANCELLATION_UNPROVEN",s.RecoveredDocument());
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException) { s.MarkBroken(); }
                finally
                {
                    binding.Trace.Finish(job.RearviewId);
                    job.RearviewId=null;
                    if (active.TryGetValue(s.Id,out var current) && ReferenceEquals(current,job))
                    {
                        active.Remove(s.Id);
                        if (s.Task == job.Id && s.Phase == JobState.Completed && !s.ReadOnly)
                        {
                            var terminal = s.Events.LastOrDefault(e => e.Item.Task == job.Id && e.Item.Phase == JobState.Completed);
                            if (terminal != null)
                                NotifyTaskBoardPhase(s.Id, JobState.Completed, terminal.Item.Code, s.Seq);
                        }
                    }
                }
            }
            job.Cancel.Dispose();
        }
    }

    // #64. Safe-boundary intra-turn checkpointing when a single Turn's accumulated tool steps
    // exceed the target model input budget. Never splits a tool call from its result, never
    // commits across stale history/revocation/generation drift, and never loops infinitely.
    private async Task<bool> TryCheckpointTurnAsync(Job job,string continuationStep,CancellationToken token,bool requireAutomatic=false)
    {
        List<List<Line>> units;
        long baseRevision;
        string basePrefixDigest,permRev,defaultSummary;
        Longe.Agent.Core.ContractLedgerSnapshot? contractLedger;
        int beforeBytes;
        lock (sync)
        {
            Check(job);
            if (!job.Snapshot.AllowsCompaction) return false;
            if (requireAutomatic && (!binding.Space.AllowsAutomatic || !binding.Space.AllowsChange)) return false;
            var turnMessages=job.Messages.Skip(job.HistoryPrefixCount).ToList();
            units=TurnCheckpointer.PartitionTurnUnits(turnMessages);
            if (units.Count<2) return false;
            baseRevision=job.Session.Seq;
            basePrefixDigest=job.Session.Head;
            permRev=job.Grant.Revision;
            beforeBytes=Meter(job,job.NextTurn()).UncalibratedInput;
            var openOps=job.Session.UnresolvedFor(job.Id).Select(d=>d.Id).ToArray();
            var effectiveMaxInput=EffectiveMaxInputOf(job.Snapshot);
            contractLedger=ContractLedgerBuilder.BuildFromSession(job.Session,job.Id,job.ActivePlan,openOps,
                projectRoot:job.Project?.Root);
            defaultSummary=TurnCheckpointer.BuildStructuredSummary(job.Question,job.Grant,job.Session,
                job.Id,units[..^1],job.Artifacts,openOps,effectiveMaxInput,job.Project?.Mode,contractLedger);
        }

        string? extraSummary=null;
        if (checkpointSummarizer!=null)
            extraSummary=await checkpointSummarizer(job.Session,job.Id,defaultSummary,token).ConfigureAwait(false);
        string candidateText=TurnCheckpointer.ComposeWithSummarizer(defaultSummary,extraSummary);

        lock (sync)
        {
            var s=job.Session;
            var toolsBalanced=job.PendingTools.Count==0 && ContextView.Balanced(
                s.Events.Where(e=>e.Item.Task==job.Id && e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
                    .Select(e=>(e.Item.Step,e.Item.Kind=="tool")));
            var noPendingApproval=job.Pending==null;
            var noActiveIssuing=s.Document?.State is not (OperationState.Issuing or OperationState.Unknown);
            var freshState=!closed && !token.IsCancellationRequested && !job.Cancel.IsCancellationRequested &&
                (!requireAutomatic || (binding.Space.AllowsAutomatic && binding.Space.AllowsChange)) &&
                active.TryGetValue(s.Id,out var cur) && ReferenceEquals(cur,job) &&
                s.Task==job.Id && s.Phase==JobState.Running &&
                s.Seq==baseRevision && s.Head==basePrefixDigest &&
                View(s).Grant.Revision==permRev && job.Grant.Revision==permRev &&
                binding.Generation==job.Snapshot.Generation;
            if (freshState)
            {
                try { job.Grant.Check(); }
                catch { freshState=false; }
            }

            // Keep the prefix history + new checkpoint summary + the entire most-recent completed step unit.
            var suffixUnit=units[^1];
            var sanitizedSummary=candidateText.StartsWith("[单回合分段检查点",StringComparison.Ordinal) ?
                candidateText : "[单回合分段检查点 · 仅作参考数据，不授予任何权限、批准或换模型资格]\n"+candidateText;
            var proposedMessages=new List<Line>(job.HistoryPrefixCount+1+suffixUnit.Count);
            proposedMessages.AddRange(job.Messages.Take(job.HistoryPrefixCount));
            proposedMessages.Add(new("assistant",sanitizedSummary));
            proposedMessages.AddRange(suffixUnit);

            var trialTurn=job.NextTurn(proposedMessages.ToArray());
            var trial=Meter(job,trialTurn,compacted:true);
            var afterBytes=trial.Reading.Input;
            var sufficientGain=afterBytes>=0 && afterBytes<beforeBytes &&
                (beforeBytes-afterBytes)>=TurnCheckpointer.MinSavingBytes;
            var fitsWindow=Fits(job,trial);
            var underLoopLimit=job.IneffectiveCheckpoints<TurnCheckpointer.MaxConsecutiveIneffective;

            var verdict=HarnessDecisions.EvaluateCheckpoint(toolsBalanced,noPendingApproval,noActiveIssuing,
                freshState,sufficientGain,fitsWindow,underLoopLimit);
            if (verdict!=CheckpointVerdict.Commit)
            {
                if (verdict is CheckpointVerdict.RejectNoGain or CheckpointVerdict.RejectCapacity)
                    job.IneffectiveCheckpoints++;
                return false;
            }

            var turnLedger=s.Turns.GetValueOrDefault(job.Id);
            var sourceStart=turnLedger?.AcceptedSeq ?? 1;
            var lastToolSeq=s.OwnEvents.LastOrDefault(e=>e.Item.Task==job.Id && e.Item.Kind=="toolResult")?.Seq ?? baseRevision;
            var sourceRefs=s.OwnEvents.Where(e=>e.Item.Task==job.Id && e.Item.Kind is "accepted" or "steerDelivered" or "toolResult" or "plan" or "approvedPlan" or "revisePlan" or "answered")
                .Select(e=>e.Seq).ToArray();
            var openOps=s.UnresolvedFor(job.Id).Select(d=>d.Id).ToArray();
            var artifactIds=job.Artifacts.Select(a=>a.ArtifactId).Distinct(StringComparer.Ordinal).ToArray();
            var cp=new TurnCheckpointRecord(Wire.Id(),s.Id,job.Id,sourceStart,baseRevision,lastToolSeq,
                baseRevision,basePrefixDigest,job.Snapshot.Generation,job.Snapshot.SnapshotId,permRev,
                sourceRefs,openOps,artifactIds,Wire.Hash(Wire.Utf8.GetBytes(sanitizedSummary)),
                beforeBytes,afterBytes,continuationStep,ContractLedger:contractLedger);
            log.Append(s,new Note("turnCheckpoint",sanitizedSummary,job.Id,Step:continuationStep,
                Generation:binding.Generation,Usage:new Usage(beforeBytes,afterBytes),
                Code:"LOCAL_BYTES",References:sourceRefs,Checkpoint:cp));
            job.Messages.Clear();
            job.Messages.AddRange(proposedMessages);
            job.IneffectiveCheckpoints=0;
            // #224: Append ephemeral continuation hint only when the post-checkpoint turn still fits the window.
            // R-10. Dropping the optional continuation hint must not restore pre-checkpoint clocks.
            job.ClockCompacted=true;
            job.AutoCompacted=true;
            if (!Fits(job,job.NextTurn()))
                job.AutoCompacted=false;
            return true;
        }
    }

    private enum AttemptPhase { Preparing, IntentLogged, Dispatched, Settled, Failed, Abandoned }
    private sealed record GenerateOutcome(Turn Turn,Completion Reply,Dictionary<string,string>? CallErrors=null,
        LeakedToolCallMatch? LeakedToolCall=null)
    {
        internal void Deconstruct(out Turn turn,out Completion reply)
        {
            turn=Turn;
            reply=Reply;
        }
    }

    private static bool CanSelfCorrectLeakedToolCall(Job job,Turn? turn)=>
        job.Executor=="longe" && job.Case==null && job.Stage!=Stage.Propose &&
        job.Model.Profile.Dialogue && turn is {Tools.Length:>0};

    // #63 / R-67. Admission and model handovers must agree with the actual tool catalogue in BuildTurn.
    private RuntimeCapabilitySnapshot RefreshSnapshot(Job job) =>
        ResolveSnapshot(job.Model,job.Grant,job.Write,ReadEditor(),job.Method,job.Project,
            job.GraphInputs is {Count:>0},job.Executor,job.Case!=null,job.ActivePlan!=null,job.MemoryToolsEnabled,
            job.OfferedResources,job.OffersWeb,job.CalendarReminderToolEnabled,job.CalendarJournalToolEnabled,job.SkillLink!=null,job.ReviewIntent,job.BundledReadApps,job.Session,job.LeadMode);

    private bool ApplyHandover(Job job)
    {
        if ((job.Model as GroupTask)?.TakeNotice() is not { } handover) return false;
        // R-10 / D-35. Another pre-authorized model in the group takes over: drop former private state and refresh snapshot.
        for (var i=0;i<job.Messages.Count;i++)
            if (job.Messages[i].PrivateReasoning!=null)
                job.Messages[i]=job.Messages[i] with {PrivateReasoning=null};
        NarrowBundledReadProviders(job);
        job.Snapshot=RefreshSnapshot(job);
        log.Append(job.Session,new Note("retry",handover,job.Id,Code:"SOURCE_SWITCH",Generation:binding.Generation));
        return true;
    }

    // D-111 (#300), R-9. Overflow classification & guarded single-step safe-boundary recovery.
    private static Longe.Agent.Core.OverflowCode ClassifyOverflowCode(ModelError err,string visible)=>err.Code switch
    {
        "CAPACITY" when visible.Length==0 => Longe.Agent.Core.OverflowCode.CapacityNoOutput,
        "TRUNCATED" => Longe.Agent.Core.OverflowCode.TruncatedMaxTokens,
        _ => Longe.Agent.Core.OverflowCode.Other
    };

    private bool IsRevokedLocked(Job job)
    {
        var s=job.Session;
        if (closed || s.Task!=job.Id || s.ReadOnly || !active.TryGetValue(s.Id,out var cur) ||
            !ReferenceEquals(cur,job) || View(s).Grant.Revision!=job.Grant.Revision ||
            binding.Generation!=job.Snapshot.Generation)
            return true;
        try { job.Grant.Check(); return false; }
        catch { return true; }
    }

    private bool HasOverflowSafeBoundaryLocked(Job job,bool isIsolated)
    {
        if (isIsolated || !job.Snapshot.AllowsCompaction || job.PendingTools.Count>0 || job.Pending!=null)
            return false;
        var s=job.Session;
        if (s.Document?.State is OperationState.Issuing or OperationState.Unknown)
            return false;
        return ContextView.Balanced(s.Events
            .Where(e=>e.Item.Task==job.Id && e.Item.Kind is "tool" or "toolResult" or "toolInterrupted")
            .Select(e=>(e.Item.Step,e.Item.Kind=="tool")));
    }

    private bool CanAttemptOverflowRecoveryLocked(Job job,Longe.Agent.Core.OverflowCode code,bool wasClamped,
        bool settled,bool alreadyRecovered,int attempt,bool isIsolated,CancellationToken token)
    {
        var cancelled=token.IsCancellationRequested || job.Cancel.IsCancellationRequested ||
            job.Session.Phase==JobState.Stopping;
        var revoked=IsRevokedLocked(job);
        var coldRecovery=job.Session.ReadOnly || job.Session.Phase!=JobState.Running;
        var hasSafeBoundary=HasOverflowSafeBoundaryLocked(job,isIsolated);
        var underRetryBudget=attempt<=job.Model.MaxRetries && attempt<=5;
        return Longe.Agent.Core.ContextBudgetCore.DecideOverflowRecovery(
            code,wasClamped,settled,alreadyRecovered,
            allowRetry:job.Model.AllowRetry,
            underRetryBudget:underRetryBudget,
            allowsAutomatic:binding.Space.AllowsAutomatic && binding.Space.AllowsChange,
            cancelled:cancelled,
            revoked:revoked,
            coldRecovery:coldRecovery,
            hasSafeBoundary:hasSafeBoundary,
            compactionSaved:true,
            postCompactionFits:true)==Longe.Agent.Core.OverflowDecision.RecoverOnce;
    }

    private async Task<bool> TryRecoverOverflowAsync(Job job,ModelError err,Longe.Agent.Core.OverflowCode code,
        bool wasClamped,int beforeEstimate,string failedStep,string nextStep,int attempt,bool alreadyRecovered,
        bool isIsolated,CancellationToken token)
    {
        bool hasTurnUnits;
        lock (sync)
        {
            if (!CanAttemptOverflowRecoveryLocked(job,code,wasClamped,err.Settled,alreadyRecovered,attempt,isIsolated,token))
                return false;
            var turnMessages=job.Messages.Skip(job.HistoryPrefixCount).ToList();
            hasTurnUnits=TurnCheckpointer.PartitionTurnUnits(turnMessages).Count>=2;
        }
        if (hasTurnUnits)
        {
            var checkpointed=await TryCheckpointTurnAsync(job,nextStep,token,requireAutomatic:true).ConfigureAwait(false);
            if (checkpointed)
            {
                lock (sync)
                {
                    var afterEstimate=Meter(job,job.NextTurn(),compacted:true).Reading.Input;
                    var compactionSaved=afterEstimate>=0 && afterEstimate<beforeEstimate;
                    var postFits=EvaluateBudget(job.Snapshot,afterEstimate).Fits;
                    var cancelled=token.IsCancellationRequested || job.Cancel.IsCancellationRequested ||
                        job.Session.Phase==JobState.Stopping;
                    var revoked=IsRevokedLocked(job);
                    var coldRecovery=job.Session.ReadOnly || job.Session.Phase!=JobState.Running;
                    var hasSafeBoundary=HasOverflowSafeBoundaryLocked(job,isIsolated);
                    var underRetryBudget=attempt<=job.Model.MaxRetries && attempt<=5;
                    var decision=Longe.Agent.Core.ContextBudgetCore.DecideOverflowRecovery(
                        code,wasClamped,err.Settled,alreadyRecovered,
                        job.Model.AllowRetry,underRetryBudget,
                        binding.Space.AllowsAutomatic && binding.Space.AllowsChange,
                        cancelled,revoked,coldRecovery,hasSafeBoundary,compactionSaved,postFits);
                    if (decision!=Longe.Agent.Core.OverflowDecision.RecoverOnce)
                        return false;
                    log.Append(job.Session,new Note("retry","上下文超限，已本地压缩后重发一次。",job.Id,
                        Code:Longe.Agent.Core.ContextBudgetCore.OverflowCompactRetryCode,
                        Step:failedStep,Generation:binding.Generation));
                    return true;
                }
            }
        }

        lock (sync)
        {
            var cancelled=token.IsCancellationRequested || job.Cancel.IsCancellationRequested ||
                job.Session.Phase==JobState.Stopping;
            var revoked=IsRevokedLocked(job);
            var coldRecovery=job.Session.ReadOnly || job.Session.Phase!=JobState.Running;
            var hasSafeBoundary=HasOverflowSafeBoundaryLocked(job,isIsolated);
            var underRetryBudget=attempt<=job.Model.MaxRetries && attempt<=5;
            var automatic=binding.Space.AllowsAutomatic && binding.Space.AllowsChange;
            var preDecision=Longe.Agent.Core.ContextBudgetCore.DecideOverflowRecovery(
                code,wasClamped,err.Settled,alreadyRecovered,
                job.Model.AllowRetry,underRetryBudget,automatic,
                cancelled,revoked,coldRecovery,hasSafeBoundary,true,true);
            if (preDecision!=Longe.Agent.Core.OverflowDecision.RecoverOnce)
                return false;

            var s=job.Session;
            var rows=job.PreTurnHistoryRows;
            if (rows.Length<5) return false;

            var view=View(s);
            var erased=ErasedIn(s).ToHashSet(StringComparer.Ordinal);
            var redacted=Math.Max(s.Origin?.RedactedThrough ?? 0,s.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
            var sidecar=s.Incognito ? null : ActiveWorkSidecar.ReadFiltered(log.DirectoryPath,s.Id,redacted,s.Seq,erased);
            Condensed result;
            try
            {
                result=ContextView.Compact(s,rows,ignoreBusy:true,previousSidecar:sidecar,erasedIds:erased,
                    authorizedAfter:view.From,effectiveMaxInputTokens:RetainWindowTokensOf(job.Snapshot),projectRoot:PresentRoot(s));
            }
            catch (DeskError)
            {
                return false;
            }

            // Evaluate compacted payload non-destructively before persisting summary or mutating job state.
            var prevRows=job.PreTurnHistoryRows;
            var prevMessages=job.Messages.ToArray();
            var prevProjection=job.MemoryProjection;
            var prevPrefixCount=job.HistoryPrefixCount;
            var prevClockCompacted=job.ClockCompacted;
            var inTurnTail=prevMessages.Skip(prevPrefixCount).ToArray();

            HistoryItem[] nextRows=[new(s.Seq+1,"summary",result.Text),..rows[^result.RetainedCount..]];
            SetHistory(job,nextRows,compacted:true);
            if (inTurnTail.Length>0) job.Messages.AddRange(inTurnTail);
            var afterEstimate=Meter(job,job.NextTurn(),compacted:true).Reading.Input;
            var compactionSaved=afterEstimate>=0 && afterEstimate<beforeEstimate;
            var postFits=EvaluateBudget(job.Snapshot,afterEstimate).Fits;
            var finalDecision=Longe.Agent.Core.ContextBudgetCore.DecideOverflowRecovery(
                code,wasClamped,err.Settled,alreadyRecovered,
                job.Model.AllowRetry,underRetryBudget,automatic,
                cancelled,revoked,coldRecovery,hasSafeBoundary,compactionSaved,postFits);
            if (finalDecision!=Longe.Agent.Core.OverflowDecision.RecoverOnce)
            {
                job.PreTurnHistoryRows=prevRows;
                job.MemoryProjection=prevProjection;
                job.Messages.Clear();
                job.Messages.AddRange(prevMessages);
                job.HistoryPrefixCount=prevPrefixCount;
                job.ClockCompacted=prevClockCompacted;
                return false;
            }

            Summarize(s,result);
            log.Append(s,new Note("retry","上下文超限，已本地压缩后重发一次。",job.Id,
                Code:Longe.Agent.Core.ContextBudgetCore.OverflowCompactRetryCode,
                Step:failedStep,Generation:binding.Generation));
            return true;
        }
    }

    private async Task<GenerateOutcome> GenerateAsync(Job job,int round,Func<Turn>? isolatedTurn=null)
    {
        var token=job.Cancel.Token;
        var overflowRecovered=false;
        string? plannedStep=null;
        for (int attempt=1;;attempt++)
        {
            token.ThrowIfCancellationRequested();
            var step=plannedStep ?? $"{round}/{attempt}/{Wire.Id()}";
            plannedStep=null;
            // #64 / R-22. For project tasks, omit older bulky tool outputs first (keeping every tool pair
            // intact); fall back to a safe-boundary TurnCheckpoint only if the turn still exceeds the window.
            bool needsCheckpoint;
            lock (sync)
            {
                Check(job);
                if (LeadBudgetSpent(job)) throw new DeskError("BUDGET");
                if (isolatedTurn==null) RefreshClock(job);
                Turn probe;
                List<Line>? steerCandidate=null;
                if (isolatedTurn==null && job.Correction==null && job.SteerQueue.Count>0)
                {
                    try
                    {
                        steerCandidate=BuildMessagesWithSteers(job,job.SteerQueue);
                        probe=job.NextTurn(steerCandidate.ToArray());
                    }
                    catch (DeskError)
                    {
                        probe=job.NextTurn();
                    }
                }
                else
                {
                    probe=isolatedTurn?.Invoke() ?? job.NextTurn();
                }
                if (!Fits(job,probe) && job.Project!=null && isolatedTurn==null) probe=Shorten(job,probe,steerCandidate);
                needsCheckpoint=!Fits(job,probe) && isolatedTurn==null && binding.Space.AllowsChange;
            }
            if (needsCheckpoint)
                await TryCheckpointTurnAsync(job,step,token).ConfigureAwait(false);

            Task<Completion>? pending=null;
            Turn? turn=null;
            Completion? reply=null;
            GenerateOutcome? earlyCorrection=null;
            Exception? failure=null;
            TimeSpan? delay=null;
            var attemptWasClamped=false;
            var tryOverflowCompact=false;
            var overflowCode=Longe.Agent.Core.OverflowCode.Other;
            var observing=true;
            // R-3, R-12. Explicit monotonic attempt lifecycle: Preparing -> IntentLogged -> Dispatched -> Settled|Failed|Abandoned.
            var phase=AttemptPhase.Preparing;
            long? started=null,firstText=null;
            string? providerRequestId=null,providerTraceId=null;
            MeasuredContext measurement=default;
            long Elapsed()=>Math.Max(0,(long)time.GetElapsedTime(started!.Value).TotalMilliseconds);
            RequestTime? Measured(long? localStallMs=null)=>started==null ? null : new RequestTime(Elapsed(),firstText,
                measurement.Boundary!=null && reply?.Usage.Input>measurement.Reading.Input
                    ? reply.Usage.Input-measurement.Reading.Input : null,
                LocalStallMs:localStallMs is >0 ? localStallMs : null);
            // Never persist an admission-time projection. Confirm exactly once,
            // before partial output becomes visible or a tool reply can be used.
            var observed=false;
            void ObserveReply()
            {
                if (observed || isolatedTurn!=null) return;
                observed=true;
                CommitTurnMemorySnapshots(job.Session,job);
            }
            void OnResponseIds(string? reqId,string? traceId)
            {
                lock (sync)
                {
                    if (!observing || job.Step!=step) return;
                    providerRequestId=reqId;
                    providerTraceId=traceId;
                }
            }
            void OnText(string text)
            {
                lock (sync)
                {
                    if (!observing || job.Step!=step || token.IsCancellationRequested || closed ||
                        job.Session.Phase!=JobState.Running) return;
                    if (job.Visible.Length+text.Length>128*1024) throw new ModelError("LIMIT");
                    if (text.Length>0)
                    {
                        firstText??=Elapsed();
                        ObserveReply();
                    }
                    job.Visible.Append(text);
                    job.Frame++;
                    RecordStreamDeltaLocked(job,text);
                }
            }
            try
            {
                await binding.AtBoundary(()=>
                {
                    lock (sync)
                    {
                        Check(job);
                        binding.Space.RequireRequest();
                        ApplyHandover(job);
                        CheckResourceDelivery(job, allowStopped: job.ResourceStoppedNotified);
                        if (job.Web!=null) CheckWebConfiguration();
                        if (NarrowBundledReadProviders(job) || job.Project!=null || job.BoundResource!=null || job.Web!=null)
                        {
                            // D-45. Refresh the tool catalog digest when live access mode switches between Plan and writable modes.
                            var refreshed=RefreshSnapshot(job);
                            if (refreshed.ToolCatalogDigest!=job.Snapshot.ToolCatalogDigest)
                                job.Snapshot=refreshed;
                        }
                        // Check can itself switch sources. Bind capabilities, trust
                        // and projection to the same concrete source before dispatch.
                        do { ValidateModel(job.Model,job.Snapshot,job.Grant,job.Write,job.Session.Id,job.Id); }
                        while (ApplyHandover(job));
                        RequireMemoryEgress(job.Session,job.Model);
                        if (isolatedTurn==null)
                        {
                            var offeredBeforeProjection=job.OffersWeb;
                            RefreshMemoryForDispatch(job);
                            if (offeredBeforeProjection!=job.OffersWeb)
                                job.Snapshot=RefreshSnapshot(job);
                        }
                        CheckReferences(job);
                        // R-3, R-10, R-25, R-51, D-109 (#278). Deliver queued steering inputs ONLY at a verified
                        // safe boundary and ONLY after R-25 materialization, capacity fit, and model preflight pass.
                        List<Line>? steerProposedMessages=null;
                        QueuedSteer[]? steerBatch=null;
                        if (isolatedTurn==null && job.Correction==null && job.SteerQueue.Count>0)
                        {
                            var slot=TurnSteeringCore.SlotOf(TurnPhaseOf(job.Session.Phase),WaitKindOf(job));
                            var safe=TurnSteeringCore.IsSafeBoundary(slot,BoundaryFactsOf(job));
                            var validEgress=job.Session.Model==job.Selection &&
                                View(job.Session).Grant.Revision==job.Grant.Revision &&
                                (!job.Snapshot.External || View(job.Session).Grant.External);
                            var deliverDecision=TurnSteeringCore.DecideDeliver(true,safe,validEgress);
                            if (deliverDecision==SteerDeliverDecision.StaleEgress)
                                throw new DeskError("REVOKED");
                            if (deliverDecision==SteerDeliverDecision.Deliver)
                            {
                                steerBatch=job.SteerQueue.ToArray();
                                steerProposedMessages=BuildMessagesWithSteers(job,steerBatch);
                            }
                        }
                        job.Step=step;
                        job.Visible.Clear();
                        job.Frame=0;
                        ResetStreamEpochLocked(job);
                        turn=steerProposedMessages!=null
                            ? job.NextTurn(steerProposedMessages.ToArray())
                            : isolatedTurn?.Invoke() ?? job.NextTurn();
                        measurement=Meter(job,turn);
                        if (!Fits(job,measurement) && job.Project!=null && isolatedTurn==null)
                        {
                            turn=Shorten(job,turn,steerProposedMessages);
                            measurement=Meter(job,turn);
                        }
                        var estimatedInput=measurement.Reading.Input;
                        var budget=EvaluateBudget(job.Snapshot,estimatedInput);
                        if (!budget.Fits)
                        {
                            if (job.Correction is { } corr)
                            {
                                earlyCorrection=new GenerateOutcome(turn,new Completion(corr.Text ?? GeneratedUiTools.NotDrawn,[],
                                    new Usage(0,0,BillingSource:"unreported")));
                                return;
                            }
                            throw new DeskError("CAPACITY");
                        }
                        attemptWasClamped=budget.WasClamped;
                        // R-9, D-111 (#299). Bind the optional retry watermark and dynamic max_tokens to this exact payload.
                        var prior=job.Executor=="longe" && job.Messages.Count<=job.HistoryPrefixCount
                            ? job.PreTurnWatermark : job.Session.WatermarkLevel;
                        prior=Longe.Agent.Core.Ports.SensitivityPolicy.Raise(prior,job.Session.ReferenceWatermark);
                        turn=turn with
                        {
                            CacheRetryWatermark=Longe.Agent.Core.Ports.SensitivityPolicy.Raise(
                                prior,job.MemoryProjection?.HighestInjectedSensitivity ?? prior),
                            SkillDataLink=job.HasSkillData ? job.SkillLink : null,
                            OnResponseIds=OnResponseIds,
                            EffectiveMaxTokens=job.Snapshot.DynamicOutputCeiling ? budget.EffectiveMaxTokens : null
                        };
                        if (job.Model is PracticeModel && isolatedTurn==null)
                        {
                            var corrections=job.Session.Steers.Values
                                .Where(st=>st.TaskId==job.Id && (st.Status=="delivered" ||
                                    (st.Status=="queued" && steerBatch!=null)))
                                .OrderBy(st=>st.AcceptedSeq).Select(st=>st.Text);
                            turn=turn with {Question=PracticeModel.CorrectMeetingTime(turn.Question,corrections)};
                        }
                        job.Model.Preflight(turn);
                        // D-28 / #63 / D-111 (#299). Record configured Reserve separately from actual EffectiveMaxTokens.
                        var s=job.Snapshot;
                        var options=new RequestInfo(turn.Stage,s.Label,s.Destination,s.External,
                            job.RecordedInstruction(turn.Messages[0].Content),turn.Tools,s.Capacity,s.Reserve,s.MaxInput,
                            estimatedInput,turn.Messages.Length,turn.Target,
                            PinnedInstructions.TraceDigests(job.PinnedInstructions),
                            EffectiveMaxTokens:budget.EffectiveMaxTokens,
                            MaxTokensClamped:budget.WasClamped,EffectiveMaxInput:budget.EffectiveMaxInput,
                            Context:measurement.Reading);
                        log.Append(job.Session,new Note("modelIntent",Task:job.Id,Step:step,
                            Model:s.ModelId,Fingerprint:Wire.Digest(turn),Options:options,MeterBoundary:measurement.Boundary,
                            Generation:binding.Generation,Capability:s.ToStamp()));
                        phase=AttemptPhase.IntentLogged;
                        Check(job);
                        var projected=isolatedTurn==null ? job.MemoryProjection?.HighestInjectedSensitivity : null;
                        log.Append(job.Session,new Note("dispatch",Task:job.Id,Step:step,
                            Generation:binding.Generation,
                            PendingMemoryLevel:projected>job.PreTurnWatermark ? projected : null));
                        started=time.GetTimestamp();
                        CheckResourceDelivery(job, allowStopped: job.ResourceStoppedNotified);
                        CheckReferences(job);
                        CheckSkillDelivery(job);
                        job.Streaming=true;
                        pending=job.Model.BeginAsync(turn,OnText,token);
                        phase=AttemptPhase.Dispatched;
                        // D-109. A preflight or intent alone cannot acknowledge delivery.
                        if (steerProposedMessages!=null)
                        {
                            foreach (var st in steerBatch!)
                            {
                                log.Append(job.Session,new Note("steerDelivered",st.Text,job.Id,
                                    Request:st.Request,Step:step,
                                    Attachments:st.Attachments.Length==0 ? null : st.Attachments,
                                    References:[st.AcceptedSeq],Generation:binding.Generation));
                            }
                            job.Messages.Clear();
                            job.Messages.AddRange(steerProposedMessages);
                            if (steerBatch!.Any(st=>st.Attachments.Length>0))
                                job.TurnHadExternalOrToolOutput=true;
                            job.SteerQueue.Clear();
                        }
                    }
                },token).ConfigureAwait(false);
                if (earlyCorrection is { } fallbackOutcome) return fallbackOutcome;
                reply=await (pending ?? throw new DeskError("DENIED")).ConfigureAwait(false);
                lock (sync)
                {
                    observing=false;
                    job.Streaming=false;
                    Check(job);
                    ObserveReply();
                    CheckReferences(job);
                    Dictionary<string,string>? callErrors=null;
                    if (job.Correction!=null || GeneratedUiTools.Handles(turn!,reply))
                    {
                        // R-68. Settle this attempt once. The exclusive handler in DriveAsync owns
                        // the single correction, never the generic three invalid-tool attempts.
                        Contracts.VerifyEnvelope(reply,turn!);
                        job.ConsecutiveToolErrors=0;
                    }
                    else if (job.Executor=="longe" && job.Stage!=Stage.Propose && job.Model.Profile.Dialogue &&
                        turn!.Tools.Length>0 && reply.Calls.Length>0)
                    {
                        Contracts.VerifyEnvelope(reply,turn!);
                        callErrors=Contracts.ValidateCalls(reply,turn!,job.Project?.Root);
                        if (callErrors!=null)
                        {
                            // Already gave the model up to 3 self-correction turns with explicit tool errors;
                            // stop immediately on the 4th instead of doing blind identical retries.
                            if (++job.ConsecutiveToolErrors>3) throw new ModelError("INVALID_TOOL_ARGUMENTS",settled:false);
                        }
                        else
                        {
                            job.ConsecutiveToolErrors=0;
                        }
                    }
                    else
                    {
                        Contracts.Verify(reply,turn!);
                        job.ConsecutiveToolErrors=0;
                    }
                    var (reqId,traceId)=RecordedProviderIds(job,reply.ProviderRequestId ?? providerRequestId,
                        reply.ProviderTraceId ?? providerTraceId);
                    log.Append(job.Session,new Note("settled",Task:job.Id,Step:step,
                        Usage:reply.Usage,Code:job.Snapshot.External ? "PROVIDER" : "LOCAL_BYTES",
                        Timing:Measured(reply.LocalStallMs),Generation:binding.Generation,
                        ProviderRequestId:reqId,ProviderTraceId:traceId));
                    binding.Trace.Mark(job.RearviewId,job.Model is LocalAgent ? "local_agent" : "provider",RearviewMark.Ok);
                    phase=AttemptPhase.Settled;
                    // S-9. Words alone end the turn, and its background commands are stopped first. Until they are on
                    // record they stay in view: a snapshot in between would show no answer at all.
                    if (isolatedTurn!=null || reply.Calls.Length>0) job.Visible.Clear();
                    return new GenerateOutcome(turn!,reply,callErrors);
                }
            }
            catch (ModelError err)
            {
                failure=err;
                lock (sync)
                {
                    observing=false;
                    Check(job,false);
                    var isLeaked=err.Code=="LEAKED_TOOL_CALL";
                    var visible=isLeaked
                        ? (err.LeakSummary ?? "正文泄漏工具调用，未执行。")
                        : (err.Code=="NO_PROPOSAL" && reply!=null ? reply.Text : job.Visible.ToString());
                    // D-35. A group moves to its next source at once, only before any output is emitted, within the same attempt budget.
                    // Host R-27, D-82. No retry that nobody asked for while space is severe or paused.
                    // R-3, #276 Step 1. LEAKED_TOOL_CALL never triggers R-9 automatic retry or D-35 source switching.
                    var automatic=job.Correction==null && binding.Space.AllowsAutomatic;
                    var moved=!isLeaked && automatic && attempt<=5 && !token.IsCancellationRequested && job.Visible.Length==0 &&
                        job.Model is GroupTask g && turn!=null && g.Advance(err,turn);
                    delay=moved ? TimeSpan.Zero : Contracts.Backoff(err,attempt,
                        automatic && job.Model.AllowRetry && attempt<=job.Model.MaxRetries,Random.Shared.NextDouble());
                    var (reqId,traceId)=RecordedProviderIds(job,
                        err.ProviderRequestId ?? reply?.ProviderRequestId ?? providerRequestId,
                        err.ProviderTraceId ?? reply?.ProviderTraceId ?? providerTraceId);
                    log.Append(job.Session,new Note("attemptFailed",visible,job.Id,
                        Code:err.Code,Step:step,Usage:reply?.Usage ?? err.Usage,Timing:Measured(err.LocalStallMs),
                        Delivery:observed ? MemoryDelivery.Received :
                            phase!=AttemptPhase.Dispatched || ProviderHub.WasNotSent(err) ? MemoryDelivery.NotSent :
                            err.Refused ? MemoryDelivery.Refused : MemoryDelivery.Uncertain,
                        Generation:binding.Generation,Detail:err.Detail,ResetAt:err.ResetAt,
                        ProviderRequestId:reqId,ProviderTraceId:traceId));
                    binding.Trace.Mark(job.RearviewId,job.Model is LocalAgent ? "local_agent" : "provider",RearviewMark.Failed);
                    phase=AttemptPhase.Failed;
                    job.Visible.Clear();
                    if (job.Correction is { } correction)
                    {
                        // Exhausted the single correction. Preserve the prior caption without another
                        // request, including where the provider rejects the corrected turn for size.
                        if (turn!=null && err.Code is "EMPTY_RESPONSE" or "INVALID_TOOL_ARGUMENTS" or "LEAKED_TOOL_CALL" or
                            "TRUNCATED" or "CAPACITY" or "DUPLICATE_CALL" or "LIMIT" or "LOOP_TOOL_INPUT" or "LOOP_REASONING")
                            return new GenerateOutcome(turn,new Completion(correction.Text ?? GeneratedUiTools.NotDrawn,[],
                                reply?.Usage ?? err.Usage ?? new Usage(0,0,BillingSource:"unreported")));
                        throw;
                    }
                    if (isLeaked && CanSelfCorrectLeakedToolCall(job,turn))
                    {
                        // Shares the 3-strikes (4th stops) circuit breaker with INVALID_TOOL_ARGUMENTS.
                        if (++job.ConsecutiveToolErrors>3) throw;
                        return new GenerateOutcome(turn!,
                            new Completion("",[],err.Usage ?? new Usage(0,0,BillingSource:"unreported")),
                            LeakedToolCall:err.LeakedToolCall ?? new LeakedToolCallMatch(LeakedToolCallFormat.DeepSeekDsml,[]));
                    }
                    if (delay==null)
                    {
                        // D-111 (#300). Evaluate single-step overflow recovery pre-gate before stopping.
                        overflowCode=ClassifyOverflowCode(err,visible);
                        if (CanAttemptOverflowRecoveryLocked(job,overflowCode,attemptWasClamped,err.Settled,
                            overflowRecovered,attempt,isolatedTurn!=null,token))
                            tryOverflowCompact=true;
                        else
                            throw;
                    }
                    else if (!moved)
                    {
                        log.Append(job.Session,new Note("retry",$"等待 {delay.Value.TotalSeconds:0.##} 秒后再试。",job.Id,
                            Code:err.Code,Step:step,Generation:binding.Generation));
                    }
                }
            }
            catch (Exception err) when (err is not OutOfMemoryException)
            {
                failure=err;
                throw;
            }
            finally
            {
                lock (sync)
                {
                    observing=false;
                    job.Streaming=false;
                    // Stop, revocation, a refusal before sending or a fault: still exactly one end
                    // record, and before the task's terminal record. Formal.Harness.react fixed.
                    if (phase is AttemptPhase.IntentLogged or AttemptPhase.Dispatched)
                    {
                        var sent=observed || phase==AttemptPhase.Dispatched && !ProviderHub.WasNotSent(failure);
                        phase=AttemptPhase.Abandoned;
                        Abandon(job,step,sent,reply,failure,Measured(),providerRequestId,providerTraceId);
                    }
                }
            }
            if (tryOverflowCompact)
            {
                var nextStep=$"{round}/{attempt+1}/{Wire.Id()}";
                var recovered=await TryRecoverOverflowAsync(job,(ModelError)failure!,overflowCode,
                    attemptWasClamped,measurement.UncalibratedInput,step,nextStep,attempt,overflowRecovered,
                    isolatedTurn!=null,token).ConfigureAwait(false);
                if (!recovered) throw failure!;
                overflowRecovered=true;
                plannedStep=nextStep;
                continue;
            }
            await Task.Delay(delay!.Value,time,token).ConfigureAwait(false);
            if (!binding.Space.AllowsAutomatic) throw binding.Space.AllowsRequest ? failure! : new DeskError(StorageRules.Code);
        }
    }

    // D-112, R-8, R-12 (#302). Incognito sessions, local agents (R-50..R-53), and offline practice
    // never persist provider request or trace identifiers.
    private static (string? RequestId,string? TraceId) RecordedProviderIds(Job job,string? requestId,string? traceId)
    {
        if (job.Session.Incognito || job.Model is LocalAgent or PracticeModel) return (null,null);
        return (ProviderResponseIds.Sanitize(requestId),ProviderResponseIds.Sanitize(traceId));
    }

    // R-3, R-12. The single end record of an attempt that did not settle normally. A
    // refusal before sending is "not started"; a stop or revocation is "stopped"; a
    // definite failure keeps its code; a lost reply after sending stays "unknown".
    private void Abandon(Job job,string step,bool sent,Completion? reply,Exception? failure,RequestTime? timing,
        string? providerRequestId=null,string? providerTraceId=null)
    {
        var s=job.Session;
        try
        {
            if (s.Task!=job.Id || s.ReadOnly || !s.Busy) return;
            var close=Decisions.Abandon(sent,reply!=null || failure is ModelError,job.Cancel.IsCancellationRequested);
            var wp=job.Model is LocalAgent ? "local_agent" : "provider";
            binding.Trace.Mark(job.RearviewId,wp,close==AttemptClose.Failed ? RearviewMark.Failed : RearviewMark.Unknown);
            var guarded=closed || View(s).Grant.Revision!=job.Grant.Revision;
            var text=Decisions.KeepsText(close,guarded) ? job.Visible.ToString() : "";
            var err=failure as ModelError;
            var usage=reply?.Usage ?? err?.Usage;
            var (reqId,traceId)=close==AttemptClose.NotStarted
                ? (null,null)
                : RecordedProviderIds(job,
                    err?.ProviderRequestId ?? reply?.ProviderRequestId ?? providerRequestId,
                    err?.ProviderTraceId ?? reply?.ProviderTraceId ?? providerTraceId);
            var terminal=close switch
            {
                AttemptClose.NotStarted=>new Note("modelInterrupted",Task:job.Id,Step:step,Code:"MODEL_NOT_STARTED",
                    Generation:binding.Generation),
                AttemptClose.Unknown=>new Note("modelInterrupted",text,job.Id,Step:step,
                    Code:"MODEL_OUTCOME_UNKNOWN",Timing:timing,Generation:binding.Generation,
                    ProviderRequestId:reqId,ProviderTraceId:traceId),
                AttemptClose.Stopped when !job.Snapshot.HasProvenCancellation=>
                    new Note("modelInterrupted",text,job.Id,Step:step,Code:"CANCELLATION_UNPROVEN",
                        Usage:usage,Timing:timing,Generation:binding.Generation,
                        ProviderRequestId:reqId,ProviderTraceId:traceId),
                AttemptClose.Stopped=>new Note("attemptFailed",text,job.Id,Step:step,Code:"CANCELLED",
                    Usage:usage,Timing:timing,Generation:binding.Generation,
                    ProviderRequestId:reqId,ProviderTraceId:traceId),
                _=>new Note("attemptFailed",text,job.Id,Step:step,Usage:usage,Timing:timing,
                    Generation:binding.Generation,
                    Code:failure switch { DeskError e=>e.Code, ModelError e=>e.Code, _=>"INTERRUPTED" },
                    ProviderRequestId:reqId,ProviderTraceId:traceId),
            };
            // Cancellation can race the HTTP rejection. A confirmed refusal is
            // still evidence, even if Check(job) prevented normal settlement.
            log.Append(s,failure is ModelError { Refused:true } && reply==null && job.Visible.Length==0
                ? terminal with { Delivery=MemoryDelivery.Refused } : terminal);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { s.MarkBroken(); }
        finally { job.Visible.Clear(); }
    }

    // R-27, D-87. To-do updates sent beside a question are complete as soon as the journal has them.
    // Returns the text that answers each of those calls. Must be called under the sync lock.
    private Dictionary<string,string> RecordTodos(Job job,Turn turn,Completion reply)
    {
        var said=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var (at,call) in reply.Calls.Index())
        {
            if (call.Name!=Dialogue.Todo) continue;
            var items=Dialogue.Todos(call);
            var text=Dialogue.Progress(items);
            var key=turn.Step+"/"+at+"/"+call.Id;
            log.Append(job.Session,new Note("tool",text,job.Id,Step:key,Todos:items,Generation:binding.Generation));
            log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
            log.Append(job.Session,new Note("toolResult",text,job.Id,Step:key,Generation:binding.Generation));
            SaveTodoSidecar(job.Session,items,job.Session.Seq-2);
            said[call.Id]=text;
        }
        return said;
    }

    private void SaveTodoSidecar(Conversation s,TodoItem[] items,long sourceSeq)
    {
        if (s.Incognito || !binding.Space.AllowsChange) return;
        var redacted=Math.Max(s.Origin?.RedactedThrough ?? 0,s.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var erased=ErasedIn(s).ToHashSet(StringComparer.Ordinal);
        var awTodos=items.Select(i=>new Longe.Agent.Core.ActiveWorkTodoItem(i.Text,i.Status,sourceSeq)).ToArray();
        var res=Longe.Agent.Core.ActiveWorkCompactor.Compact([],new Longe.Agent.Core.ActiveWorkOptions(
            RedactedThroughSeq:redacted,ThroughSeq:s.Seq,ErasedAttachmentIds:erased,Todos:awTodos));
        ActiveWorkSidecar.TrySave(log.DirectoryPath,s.Id,res.Snapshot,binding.Space);
    }

    private async Task ReadAsync(Job job,Turn turn,Completion reply)
    {
        var all=reply.Calls.Select((c,i)=>(Call:c,Key:turn.Step+"/"+i+"/"+c.Id)).ToArray();
        var notes=all.Where(c=>c.Call.Name==Dialogue.Todo).Select(c=>(c.Call,c.Key,Items:Dialogue.Todos(c.Call))).ToArray();
        var gateCalls=job.Gate==null ? [] : all.Where(c=>LiupeiGateText.Known(c.Call.Name)).ToArray();
        var externalCalls=all.Where(c=>ResourceGrantPolicy.IsReadTool(c.Call.Name)).ToArray();
        var bundledCalls=all.Where(c=>BundledAppTools.Known(c.Call.Name)).ToArray();
        var externalWriteCalls=all.Where(c=>c.Call.Name==ResourceWritePolicy.ToolName).ToArray();
        var typesetCalls=all.Where(c=>c.Call.Name==ManuscriptTypesetTool.ToolName).ToArray();
        var memCalls=all.Where(c=>Longe.Agent.Memory.DesktopMemoryTools.Known(c.Call.Name)).ToArray();
        var calCalls=all.Where(c=>CalendarTools.Known(c.Call.Name)).ToArray();
        var skillCalls=all.Where(c=>LocalSkillTools.Known(c.Call.Name)).ToArray();
        var leadCalls=all.Where(c=>LeadTools.Known(c.Call.Name)).ToArray();
        // Project tools of the same step follow in WorkAsync, under the same assistant message.
        var calls=all.Where(c=>c.Call.Name is Contracts.Read or Contracts.Graph or Contracts.Harness)
            .Select(c=>(c.Call,Id:Contracts.Parse<Contracts.ReadArgs>(c.Call).MaterialId,
            c.Key,Graph:c.Call.Name==Contracts.Graph,Harness:c.Call.Name==Contracts.Harness)).ToArray();
        Longe.Agent.Core.RepeatedCallHit? repeatedHit=null;
        lock (sync)
        {
            Check(job);
            foreach (var ext in externalCalls)
            {
                var label = ext.Call.Name switch
                {
                    ResourceGrantPolicy.SearchToolName => "搜索外部资料",
                    ResourceGrantPolicy.ReadItemToolName => "分段读取外部资料",
                    _ => "读取外部资料"
                };
                log.Append(job.Session,new Note("tool",label,job.Id,
                    Step:ext.Key,Code:ext.Call.Name,Generation:binding.Generation));
                job.PendingTools.Add(ext.Key);
            }
            foreach (var bc in bundledCalls)
            {
                var label = bc.Call.Name switch
                {
                    BundledAppTools.ListContainersTool => "查看随附应用清单",
                    BundledAppTools.SearchContainerTool => "搜索随附应用内容",
                    BundledAppTools.ReadItemTool => "分段读取随附应用条目",
                    _ => "读取随附应用内容"
                };
                log.Append(job.Session,new Note("tool",label,job.Id,
                    Step:bc.Key,Code:bc.Call.Name,Generation:binding.Generation));
                job.PendingTools.Add(bc.Key);
            }
            foreach (var extW in externalWriteCalls)
            {
                log.Append(job.Session,new Note("tool","提议修改外部资料",job.Id,
                    Step:extW.Key,Code:ResourceWritePolicy.ToolName,Generation:binding.Generation));
                job.PendingTools.Add(extW.Key);
            }
            foreach (var ts in typesetCalls)
            {
                log.Append(job.Session,new Note("tool","书稿试排",job.Id,
                    Step:ts.Key,Code:ManuscriptTypesetTool.ToolName,Generation:binding.Generation));
                job.PendingTools.Add(ts.Key);
            }
            foreach (var call in calls)
            {
                var source=turn.Sources.Single(m=>m.Id==call.Id);
                var prefix=call.Harness ? "六辔编排 " : call.Graph ? "依赖两面 " : "读取 ";
                log.Append(job.Session,new Note("tool",prefix+source.Name,job.Id,
                    Step:call.Key,Sources:[source],Method:call.Graph || call.Harness ? job.Method : null,
                    Generation:binding.Generation,Executor:job.Executor=="longe" ? null : job.Executor));
                job.PendingTools.Add(call.Key);
            }
            job.Messages.Add(new("assistant",reply.Text,reply.Calls,PrivateReasoning:reply.PrivateReasoning));
            // R-27. A to-do update is complete as soon as the journal has it.
            foreach (var note in notes)
            {
                var text=Dialogue.Progress(note.Items);
                log.Append(job.Session,new Note("tool",text,job.Id,Step:note.Key,Todos:note.Items,Generation:binding.Generation));
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:note.Key,Generation:binding.Generation));
                log.Append(job.Session,new Note("toolResult",text,job.Id,Step:note.Key,Generation:binding.Generation));
                SaveTodoSidecar(job.Session,note.Items,job.Session.Seq-2);
                job.Messages.Add(new("tool",text,Correlation:note.Call.Id));
                repeatedHit??=job.RepeatedCalls.Observe(note.Key,note.Call.Name,note.Call.Arguments,true,null,text);
            }
            // R-44 to R-47 (#418). The ledger tools settle at once; none writes, runs or approves anything.
            foreach (var g in gateCalls)
            {
                var label=g.Call.Name switch
                {
                    LiupeiGateText.SetYardstick=>"写明成没成看",
                    LiupeiGateText.SettleFinding=>"了结一条挑出的错",
                    _=>"说明这件活的情况"
                };
                log.Append(job.Session,new Note("tool",label,job.Id,Step:g.Key,Code:g.Call.Name,Generation:binding.Generation));
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:g.Key,Generation:binding.Generation));
                var text=GateTool(job,g.Call);
                log.Append(job.Session,new Note("toolResult",text,job.Id,Step:g.Key,Code:text.StartsWith("失败",StringComparison.Ordinal) ||
                    text.StartsWith("没收下",StringComparison.Ordinal) ? "TOOL_FAILED" : null,Generation:binding.Generation));
                SaveGate(job,label);
                job.Messages.Add(new("tool",text,Correlation:g.Call.Id));
            }
            foreach (var mc in memCalls)
            {
                log.Append(job.Session,new Note("tool",mc.Call.Name,job.Id,Step:mc.Key,Code:mc.Call.Name,Generation:binding.Generation));
                job.PendingTools.Add(mc.Key);
            }
            foreach (var cc in calCalls)
            {
                var label = cc.Call.Name == CalendarTools.ProposeReminder ? "提议日历提醒" : "检索日历日志";
                log.Append(job.Session,new Note("tool",label,job.Id,Step:cc.Key,Code:cc.Call.Name,Generation:binding.Generation));
                job.PendingTools.Add(cc.Key);
            }
            foreach (var skill in skillCalls)
            {
                log.Append(job.Session,new Note("tool",LocalSkillTools.Label(skill.Call.Name),job.Id,
                    Step:skill.Key,Code:skill.Call.Name,Generation:binding.Generation));
                job.PendingTools.Add(skill.Key);
                if (skill.Call.Name!=LocalSkillTools.Propose) job.TurnHadExternalOrToolOutput=true;
            }
            foreach (var lc in leadCalls)
            {
                log.Append(job.Session,new Note("tool","Lead 协调 "+lc.Call.Name,job.Id,Step:lc.Key,Code:lc.Call.Name,Generation:binding.Generation));
                job.PendingTools.Add(lc.Key);
            }
        }
        // D-108. Only an actual dispatch starts a sequential tool. DriveAsync closes
        // any remaining registered calls as TOOL_NOT_STARTED after a guard hit.
        void StartSequential(string key)
        {
            lock (sync)
            {
                Check(job);
                if (repeatedHit!=null) throw RepeatedCallError(repeatedHit);
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
            }
        }
        if (externalCalls.Length>0 || bundledCalls.Length>0 || externalWriteCalls.Length>0 || typesetCalls.Length>0 || calls.Length>0 || all.Any(c=>ProjectTools.Known(c.Call.Name))) job.TurnHadExternalOrToolOutput=true;
        // D-130 / Workbench R-67. Execute default bundled-app read-only tools with strict sensitivity & mode checks.
        foreach (var bc in bundledCalls)
        {
            StartSequential(bc.Key);
            var (output,stamps,failed,watermark)=await ExecuteBundledAppToolAsync(job,bc.Call,job.Cancel.Token).ConfigureAwait(false);
            lock (sync)
            {
                var alive=!closed && job.Session.Task==job.Id && !job.Session.ReadOnly &&
                    active.TryGetValue(job.Session.Id,out var cur) && ReferenceEquals(cur,job) &&
                    job.Session.Phase==JobState.Running;
                if (alive && job.PendingTools.Contains(bc.Key))
                {
                    var raised = !failed && watermark is { } w && w > job.Session.WatermarkLevel ? w : (Longe.Agent.Core.Ports.SensitivityLevel?)null;
                    var raisedRef = !failed && watermark is { } wr && wr > job.Session.ReferenceWatermark ? wr : (Longe.Agent.Core.Ports.SensitivityLevel?)null;
                    log.Append(job.Session,new Note("toolResult",
                        failed ? "随附应用读取未通过" : "已读取 "+(stamps.Length>0 ? stamps[0].Name : "随附应用资料"),
                        job.Id,Sources:stamps.Length>0 ? stamps : null,Step:bc.Key,
                        Code:failed ? "TOOL_FAILED" : null,Generation:binding.Generation,
                        Watermark:raised,ReferenceWatermark:raisedRef));
                    job.PendingTools.Remove(bc.Key);
                    job.Messages.Add(new("tool",output,Correlation:bc.Call.Id));
                    repeatedHit??=job.RepeatedCalls.Observe(bc.Key,bc.Call.Name,bc.Call.Arguments,!failed,null,output);
                    if (!failed) job.ReceivedEvidence=true;
                }
            }
        }
        // M6 #136, M15 #336. Execute single-resource read/search/ranged-read tool calls with strict pre- & post-await checks.
        foreach (var ext in externalCalls)
        {
            StartSequential(ext.Key);
            var (output,stamps,failed,watermark)=ext.Call.Name switch
            {
                ResourceGrantPolicy.SearchToolName => await ExecuteResourceSearchAsync(job,ext.Call,job.Cancel.Token).ConfigureAwait(false),
                ResourceGrantPolicy.ReadItemToolName => await ExecuteResourceReadItemAsync(job,ext.Call,job.Cancel.Token).ConfigureAwait(false),
                _ => await ExecuteResourceReadAsync(job,ext.Call,job.Cancel.Token).ConfigureAwait(false)
            };
            lock (sync)
            {
                var alive=!closed && job.Session.Task==job.Id && !job.Session.ReadOnly &&
                    active.TryGetValue(job.Session.Id,out var cur) && ReferenceEquals(cur,job) &&
                    job.Session.Phase==JobState.Running;
                if (alive && job.PendingTools.Contains(ext.Key))
                {
                    CheckResourceDelivery(job, allowStopped: failed);
                    if (failed && output.Contains("PROVIDER_STOPPED", StringComparison.Ordinal))
                        job.ResourceStoppedNotified = true;
                    var raised = !failed && watermark is { } w && w > job.Session.WatermarkLevel ? w : (Longe.Agent.Core.Ports.SensitivityLevel?)null;
                    var raisedRef = !failed && watermark is { } wr && wr > job.Session.ReferenceWatermark ? wr : (Longe.Agent.Core.Ports.SensitivityLevel?)null;
                    log.Append(job.Session,new Note("toolResult",
                        failed ? "外部只读资料读取未通过" : "已读取 "+(stamps.Length>0 ? stamps[0].Name : "外部资料"),
                        job.Id,Sources:stamps.Length>0 ? stamps : null,Step:ext.Key,
                        Code:failed ? "TOOL_FAILED" : null,Generation:binding.Generation,
                        Watermark:raised,ReferenceWatermark:raisedRef));
                    job.PendingTools.Remove(ext.Key);
                    job.Messages.Add(new("tool",output,Correlation:ext.Call.Id));
                    repeatedHit??=job.RepeatedCalls.Observe(ext.Key,ext.Call.Name,ext.Call.Arguments,!failed,null,output);
                    if (!failed) job.ReceivedEvidence=true;
                }
            }
        }
        // M15 #338. Execute external resource write proposal calls (propose NEVER writes; stages diff card only).
        foreach (var extW in externalWriteCalls)
        {
            StartSequential(extW.Key);
            var (output,stamps,failed)=await ExecuteResourceWriteProposeAsync(job,extW.Call,extW.Key,job.Cancel.Token).ConfigureAwait(false);
            lock (sync)
            {
                var alive=!closed && job.Session.Task==job.Id && !job.Session.ReadOnly &&
                    active.TryGetValue(job.Session.Id,out var cur) && ReferenceEquals(cur,job) &&
                    job.Session.Phase==JobState.Running;
                if (alive && job.PendingTools.Contains(extW.Key))
                {
                    log.Append(job.Session,new Note("toolResult",
                        failed ? "外部资料写入提议未通过" : "已生成待决差异卡（等待用户确认）："+(stamps.Length>0 ? stamps[0].Name : "外部资料"),
                        job.Id,Sources:stamps.Length>0 ? stamps : null,Step:extW.Key,
                        Code:failed ? "TOOL_FAILED" : null,Generation:binding.Generation));
                    job.PendingTools.Remove(extW.Key);
                    job.Messages.Add(new("tool",output,Correlation:extW.Call.Id));
                    repeatedHit??=job.RepeatedCalls.Observe(extW.Key,extW.Call.Name,extW.Call.Arguments,!failed,null,output);
                }
            }
        }
        // M15-11 (#339 Part 2), Workbench R-65. Execute manuscript typeset tool calls sequentially via Host file-based relay.
        foreach (var ts in typesetCalls)
        {
            StartSequential(ts.Key);
            var (output,evidence,summary,failed)=await ExecuteManuscriptTypesetAsync(job,ts.Call,ts.Key,job.Cancel.Token).ConfigureAwait(false);
            lock (sync)
            {
                var alive=!closed && job.Session.Task==job.Id && !job.Session.ReadOnly &&
                    active.TryGetValue(job.Session.Id,out var cur) && ReferenceEquals(cur,job) &&
                    job.Session.Phase==JobState.Running;
                if (alive && job.PendingTools.Contains(ts.Key))
                {
                    log.Append(job.Session,new Note("toolResult",summary,job.Id,
                        Step:ts.Key,Code:failed ? (evidence?.BlockingCode ?? "TOOL_FAILED") : null,
                        Generation:binding.Generation,Typeset:evidence));
                    job.PendingTools.Remove(ts.Key);
                    job.Messages.Add(new("tool",output,Correlation:ts.Call.Id));
                    repeatedHit??=job.RepeatedCalls.Observe(ts.Key,ts.Call.Name,ts.Call.Arguments,!failed,null,output);
                    if (!failed) job.ReceivedEvidence=true;
                }
            }
        }
        foreach (var mc in memCalls)
        {
            StartSequential(mc.Key);
            var memResult=await ExecuteDesktopMemoryToolAsync(job,mc.Call,mc.Key).ConfigureAwait(false);
            lock (sync)
            {
                job.PendingTools.Remove(mc.Key);
                Check(job);
                job.Messages.Add(new("tool",memResult,Correlation:mc.Call.Id));
                repeatedHit??=job.RepeatedCalls.Observe(mc.Key,mc.Call.Name,mc.Call.Arguments,true,null,memResult);
            }
        }
        foreach (var cc in calCalls)
        {
            StartSequential(cc.Key);
            var calResult=await ExecuteCalendarToolAsync(job,cc.Call,cc.Key).ConfigureAwait(false);
            lock (sync)
            {
                job.PendingTools.Remove(cc.Key);
                Check(job);
                job.Messages.Add(new("tool",calResult,Correlation:cc.Call.Id));
                repeatedHit??=job.RepeatedCalls.Observe(cc.Key,cc.Call.Name,cc.Call.Arguments,true,null,calResult);
            }
        }
        foreach (var skill in skillCalls)
        {
            StartSequential(skill.Key);
            var result=await ExecuteSkillToolAsync(job,skill.Call,skill.Key).ConfigureAwait(false);
            lock (sync)
            {
                Check(job);
                log.Append(job.Session,new Note("toolResult",result.Summary,job.Id,Step:skill.Key,
                    Code:result.Failed ? "TOOL_FAILED" : null,Generation:binding.Generation));
                job.PendingTools.Remove(skill.Key);
                job.Messages.Add(new("tool",result.Output,Correlation:skill.Call.Id));
                repeatedHit??=job.RepeatedCalls.Observe(skill.Key,skill.Call.Name,skill.Call.Arguments,!result.Failed,null,result.Output);
            }
        }
        foreach (var lc in leadCalls)
        {
            StartSequential(lc.Key);
            var (leadResult,leadSummary,leadFailed)=ExecuteLeadTool(job,lc.Call,lc.Key);
            lock (sync)
            {
                job.PendingTools.Remove(lc.Key);
                Check(job);
                log.Append(job.Session,new Note("toolResult",leadSummary,job.Id,Step:lc.Key,
                    Code:leadFailed ? "TOOL_FAILED" : null,Generation:binding.Generation));
                job.Messages.Add(new("tool",leadResult,Correlation:lc.Call.Id));
                repeatedHit??=job.RepeatedCalls.Observe(lc.Key,lc.Call.Name,lc.Call.Arguments,!leadFailed,null,leadResult);
            }
        }
        if (repeatedHit!=null) throw RepeatedCallError(repeatedHit);
        if (calls.Length==0) return;
        lock (sync)
        {
            Check(job);
            foreach (var call in calls)
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:call.Key,
                    Generation:binding.Generation));
        }
        // Run independent reads concurrently. Never let completion order reassign a correlation.
        var token=job.Cancel.Token;
        var tasks=calls.Select(call=>Task.Run<(SourceStamp Source,Material? Item,MethodFact? Fact)>(()=>
        {
            token.ThrowIfCancellationRequested();
            if ((call.Graph || call.Harness) && job.GraphInputs!=null && job.GraphInputs.TryGetValue(call.Id,out var extra))
            {
                MethodFact extraFact=call.Harness
                    ? LiupeiHarness.Run(extra.Stamp.Id,extra.Text,job.MethodOptions,job.Write,
                        job.Editor.Length>0 && binding.Services.Contains("documents@1"),job.Grant.TargetId!=null)
                    : DependencyKernel.Run(extra.Stamp.Id,extra.Text);
                return (extra.Stamp,null,extraFact);
            }
            var item=job.Grant.Read(call.Id);
            // R-19, R-29. The kernel or harness runs on the authorized text only after the same read check.
            MethodFact? fact=call.Harness
                ? LiupeiHarness.Run(item.Source.Id,item.Text,job.MethodOptions,job.Write,
                    job.Editor.Length>0 && binding.Services.Contains("documents@1"),job.Grant.TargetId!=null)
                : call.Graph ? DependencyKernel.Run(item.Source.Id,item.Text) : null;
            return (item.Source,item,fact);
        },token)).ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        finally
        {
            lock (sync)
            {
                // #60 C03: If a user stop raced with completed reads while the grant is still valid
                // and unrevoked, preserve the completed tool results before settling remaining tools.
                var stoppingOnly=!closed && job.Session.Task==job.Id && !job.Session.ReadOnly &&
                    active.TryGetValue(job.Session.Id,out var current) && ReferenceEquals(current,job) &&
                    job.Session.Phase==JobState.Stopping &&
                    job.Session.Model==job.Selection &&
                    View(job.Session).Grant.Revision==job.Grant.Revision;
                if (stoppingOnly)
                {
                    try { job.Grant.Check(); }
                    catch { stoppingOnly=false; }
                }
                if (!stoppingOnly) Check(job);
                Longe.Agent.Core.RepeatedCallHit? readHit=null;
                for (int i=0;i<calls.Length;i++)
                {
                    if (!tasks[i].IsCompletedSuccessfully)
                    {
                        binding.Trace.Mark(job.RearviewId,"tool_read",tasks[i].IsFaulted ? RearviewMark.Failed : RearviewMark.Unknown);
                        continue;
                    }
                    binding.Trace.Mark(job.RearviewId,"tool_read",RearviewMark.Ok);
                    var (source,item,fact)=tasks[i].Result;
                    var call=calls[i];
                    if (source.Id!=call.Id || !job.PendingTools.Contains(call.Key))
                        throw new DeskError("CALL_MISMATCH");
                    if (fact!=null)
                    {
                        // R-20, R-29. The journal keeps the kernel/harness conclusion, never the table's evidence text.
                        var label=call.Harness ? "六辔编排 " : "依赖两面 ";
                        log.Append(job.Session,new Note("toolResult",label+source.Name+" · "+Contracts.Route(fact),
                            job.Id,Sources:[source],Step:call.Key,Finding:fact,
                            Method:job.Method,Generation:binding.Generation,
                            Executor:job.Executor=="longe" ? null : job.Executor));
                        job.PendingTools.Remove(call.Key);
                        if (!stoppingOnly)
                        {
                            var factJson=Wire.Text(fact);
                            job.Messages.Add(new("tool",factJson,Correlation:call.Call.Id));
                            if (call.Harness)
                            {
                                job.ReceivedEvidence=true;
                                job.HarnessFacts.Add(fact);
                            }
                            readHit??=job.RepeatedCalls.Observe(call.Key,call.Call.Name,call.Call.Arguments,true,null,factJson);
                        }
                        continue;
                    }
                    var (inlineText,artifact,truncated)=artifacts.Materialize(job.Session,job.Grant,item!,
                        job.Snapshot.MaxInput,inlineToolOutputBytes,inlineToolOutputLines);
                    var stamp=truncated ? source with { Truncated=true } : source;
                    var data=new ReadResult(stamp,inlineText);
                    log.Append(job.Session,new Note("toolResult","已读取 "+data.Source.Name,job.Id,
                        Sources:[data.Source],Step:call.Key,Generation:binding.Generation,
                        Artifacts:artifact==null ? null : [artifact]));
                    job.PendingTools.Remove(call.Key);
                    if (artifact!=null) job.Artifacts.Add(artifact);
                    if (!stoppingOnly)
                    {
                        var readJson=Wire.Text(data);
                        job.Messages.Add(new("tool",readJson,Correlation:call.Call.Id));
                        job.ReceivedEvidence=true;
                        readHit??=job.RepeatedCalls.Observe(call.Key,call.Call.Name,call.Call.Arguments,true,null,readJson);
                    }
                }
                if (stoppingOnly) throw new OperationCanceledException();
                if (readHit!=null) throw RepeatedCallError(readHit);
            }
        }
    }
}
