using System.Text;
using Longe.Agent.Core;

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

        internal void RevokeGrant()=>TryStepGrant(GrantAction.Revoke);
        internal void ExpireGrant()=>TryStepGrant(GrantAction.Expire);
    }

    // How a decision continues the task. A document decision or a refusal ends it.
    private enum Course { End, Draft, Revise, Answered, Approved, Denied, Accepted, Withdrawn }
    private sealed record Outcome(Course Course,string Text="",AskReply[]? Replies=null);

    private sealed record ToolMessageMeta(string ToolName,string? TargetPath,bool Failed,int Order);
    // D-109, #278. Accepted in-turn steering input waiting for the next safe boundary.
    private sealed record QueuedSteer(string Request,string Fingerprint,string Text,AttachmentStamp[] Attachments,long AcceptedSeq);

    private sealed class Job(Conversation s,string id,AccessGrant grant,IModel model,
        RuntimeCapabilitySnapshot snapshot,string question,bool write,string editor,
        SkillProfile? skill=null,MethodStamp? method=null,ProjectTools? project=null,AttachmentStamp[]? files=null,
        string executor="longe",LiupeiOptions? methodOptions=null,
        IReadOnlyDictionary<string,(SourceStamp Stamp,string Text)>? graphInputs=null,
        PinnedInstructionsSnapshot? pinnedInstructions=null,
        ProjectPlanRecord? activePlan=null,
        bool memoryToolsEnabled=false)
    {
        internal readonly Conversation Session=s;
        internal readonly string Id=id;
        internal readonly AccessGrant Grant=grant;
        internal readonly IModel Model=model;
        // #63. Immutable capability snapshot frozen at Turn admission; adapter refreshes never mutate this Turn.
        // Only refreshed within the same authorized GroupModel when smart routing switches sources (D-35).
        internal readonly string Selection=model.Selection;
        internal RuntimeCapabilitySnapshot Snapshot=snapshot;
        internal readonly string Question=question;
        internal readonly LineFile[]? Files=files is {Length:>0} ? files.Select(f=>new LineFile(f)).ToArray() : null;
        internal readonly IReadOnlyDictionary<string,(SourceStamp Stamp,string Text)>? GraphInputs=graphInputs;
        internal readonly PinnedInstructionsSnapshot? PinnedInstructions=pinnedInstructions;
        internal readonly bool Write=write;
        internal readonly string Editor=editor;
        internal readonly SkillProfile? Skill=skill;
        internal readonly MethodStamp? Method=method;
        internal readonly ProjectTools? Project=project;
        internal readonly string Executor=executor;
        internal readonly LiupeiOptions? MethodOptions=methodOptions;
        internal readonly bool MemoryToolsEnabled=memoryToolsEnabled;
        internal Longe.Agent.Core.Memory.MemoryProjectionResult? MemoryProjection;
        internal HistoryItem[] PreTurnHistoryRows=[];
        internal long TurnStartSeq;
        internal Longe.Agent.Core.Ports.SensitivityLevel PreTurnWatermark;
        internal long AcceptedUserSeq;
        internal int TurnProposalCount;
        internal bool TurnHadExternalOrToolOutput;
        internal ProjectPlanRecord? ActivePlan=activePlan;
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
        internal Task Cleanup=Task.CompletedTask;
        // R-51..R-55 (#225). Local Rearview correlation handle; never sent to models or written to Journal.
        internal string? RearviewId;
        internal readonly StringBuilder Visible=new();
        internal int Frame;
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
        // R-34 (D-46). Set when 六辔 Agent loads a plain-language task: the case ledger, the move the
        // program allows this round and the readings it was computed from.
        internal LiupeiCase? Case;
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
            var baseText=Contracts.Instruction(Stage,Grant,Skill,Method,UsesDialogue,ActiveProject,ExtraGraphStamps,Executor,ActivePlan);
            if (PinnedInstructions==null || string.IsNullOrEmpty(PinnedInstructions.PinnedBlock)) return baseText;
            return baseText+"\n\n"+PinnedInstructions.PinnedBlock;
        }
        // The instruction as kept in the session record: the pinned file text is replaced by a description (R-22).
        internal string RecordedInstruction(string sent)=>
            PinnedInstructions is {PinnedBlock.Length:>0} p && sent.EndsWith("\n\n"+p.PinnedBlock,StringComparison.Ordinal)
                ? sent[..^p.PinnedBlock.Length]+Longe.Agent.PinnedInstructions.Describe(p)
                : sent;
        internal Turn NextTurn(Line[]? overrideMessages=null)=>Case is { } c ? LoadingTurn(c,overrideMessages) :
            new(Session.Id,Id,Step,Stage,Question,
            [new("system",SystemInstruction()),..(overrideMessages ?? Messages.ToArray()),
                ..AutoCompacted && overrideMessages==null ? new[]{new Line("system",Longe.Agent.Core.ActiveWorkCompactor.AutoContinuationHint)} : Array.Empty<Line>()],
            TurnSources,Stage==Stage.Propose ? Grant.TargetId : null,
            Contracts.Tools(Stage,Grant,Method,UsesDialogue,ActiveProject,ExtraGraphStamps.Length>0,Executor,ActivePlan!=null,MemoryToolsEnabled),
            Skill==null ? null : Contracts.Use(Skill),Method,Executor);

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

    private void SetHistory(Job job,HistoryItem[] rows)
    {
        job.PreTurnHistoryRows=rows;
        job.MemoryProjection=ProjectMemoryForJob(job);
        job.Messages.Clear();
        job.Messages.AddRange(BuildHistoryLinesWithMemorySnapshots(
            rows,job.MemoryProjection,job.Question,job.Files,
            tagSourceSeq:job.MemoryToolsEnabled,currentAcceptedSeq:job.AcceptedUserSeq,session:job.Session));
        Materialize(job);
        job.HistoryPrefixCount=job.Messages.Count;
    }

    private static bool Fits(Job job,Turn turn)
    {
        var s=job.Snapshot;
        var bytes=job.Model.Measure(turn);
        return bytes>=0 && bytes<=s.MaxInput && (long)bytes+s.Reserve<=s.Capacity;
    }

    private HistoryItem[] History(Conversation s,Access view)=>
        ContextView.Authorized(s,view.From,view.Handoff,ErasedIn(s).ToHashSet(StringComparer.Ordinal));

    private object Compress(SessionVersion input)
    {
        var s=log.Read(input.Session);
        Fresh(s,input.Expected);
        Idle(s);
        var view=View(s);
        if (Resolve(s.Model) is { } adapter &&
            !ResolveSnapshot(adapter,view.Grant,false,ReadEditor()).AllowsCompaction)
            throw new DeskError("UNSUPPORTED");
        view.Grant.Check();
        var erased=ErasedIn(s).ToHashSet(StringComparer.Ordinal);
        var redacted=Math.Max(s.Origin?.RedactedThrough ?? 0,s.Events.LastOrDefault(e=>e.Item.Kind=="revoke")?.Seq ?? 0);
        var sidecar=s.Incognito ? null : ActiveWorkSidecar.ReadFiltered(log.DirectoryPath,s.Id,redacted,s.Seq,erased);
        var result=ContextView.Compact(s,History(s,view),previousSidecar:sidecar,erasedIds:erased,authorizedAfter:view.From);
        Summarize(s,result);
        return new {s.Seq,result.Before,result.After,result.References};
    }

    private void Summarize(Conversation s,Condensed result)
    {
        // Pure local projection, separate from provider usage. References preserve the original order.
        log.Append(s,new Note("summary",result.Text,Code:"LOCAL_BYTES",References:result.References,
            Usage:new Usage(result.Before,result.After)));
        if (!s.Incognito && result.ActiveWork!=null)
            ActiveWorkSidecar.TrySave(log.DirectoryPath,s.Id,result.ActiveWork,binding.Space);
    }

    // R-2, R-10, #224. Only builds the context. The caller persists the summary after every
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
        try { result=ContextView.Compact(s,rows,ignoreBusy,previousSidecar:sidecar,erasedIds:erased,authorizedAfter:view.From); }
        catch (DeskError) { throw new DeskError("CAPACITY"); }
        SetHistory(job,[new(s.Seq+1,"summary",result.Text),..rows[^2..]]);
        // R-10. Admission is a new user intent, even when the history
        // needed to shrink first. Only a committed intra-turn checkpoint resumes.
        if (!Fits(job,job.NextTurn())) throw new DeskError("CAPACITY");
        return result;
    }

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

    private void RestoreReturnedSteersToDraft(Conversation s,QueuedSteer[] returnedSteers)
    {
        if (returnedSteers.Length==0 || s.ReadOnly || s.Archived || !binding.Space.AllowsChange) return;
        // R-16: Never overwrite an existing unsent draft (e.g. typed in another window).
        if (s.Draft.Length>0 || s.DraftFiles.Length>0) return;
        var mergedText=string.Join("\n\n",returnedSteers.Select(st=>st.Text).Where(t=>t.Length>0));
        if (mergedText.Length>32000) mergedText=mergedText[..32000];
        var mergedFiles=returnedSteers.SelectMany(st=>st.Attachments)
            .GroupBy(f=>f.Id,StringComparer.Ordinal).Select(g=>g.First())
            .Take(Attachments.MaxCount).ToArray();
        if (mergedText.Length>0 || mergedFiles.Length>0)
            log.Append(s,new Note("draft",mergedText,Attachments:mergedFiles.Length==0 ? null : mergedFiles));
    }

    private void Move(Job job,JobSignal signal,string kind,string text="",string? code=null,
        DocumentFact? document=null,AuthorizationProvenance? provenance=null,LiupeiCaseRecord? liupei=null,
        ProjectPlanDraft? projectPlanDraft=null,ProjectPlanRecord? projectPlan=null)
    {
        var s=job.Session;
        if (s.Task!=job.Id || s.Phase==null) throw new DeskError("STALE");
        var next=Decisions.Advance(s.Phase.Value,signal) ?? throw new DeskError("STALE");
        QueuedSteer[]? returnedSteers=null;
        if (Conversation.IsTerminal(next) && job.SteerQueue.Count>0)
        {
            var reasonCode=signal switch
            {
                JobSignal.Halted => job.StopReason ?? "USER_STOP",
                JobSignal.Decline => code ?? "DECLINED",
                JobSignal.Finish => code ?? "TASK_COMPLETED",
                _ => code ?? "INTERRUPTED"
            };
            returnedSteers=SettleUndeliveredSteers(job,reasonCode);
        }
        log.Append(s,new Note(kind,text,job.Id,next,Code:code,Document:document,Step:job.Step,
            Generation:binding.Generation,Provenance:provenance,Liupei:liupei,
            ProjectPlanDraft:projectPlanDraft,ProjectPlan:projectPlan));
        if (returnedSteers is {Length:>0})
            RestoreReturnedSteersToDraft(s,returnedSteers);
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
            var (steps,rounds)=job.Project==null ? (MaxSteps,MaxRounds) : (ProjectSteps,ProjectRounds);
            int left=steps;
            for (var round=1;round<=rounds && left-->0;round++)
            {
                var (turn,reply,callErrors)=await GenerateAsync(job,round).ConfigureAwait(false);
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
                if (reply.Calls.Any(c=>ProjectTools.Known(c.Name)))
                {
                    job.TurnHadExternalOrToolOutput=true;
                    // Verify admitted only tools of this turn. A question or a proposal never has company.
                    if (await WorkAsync(job,turn,reply).ConfigureAwait(false)) left=steps;
                    continue;
                }
                if (reply.Calls.Length>0 && reply.Calls.All(c=>c.Name is Contracts.Read or Contracts.Graph or Contracts.Harness or Dialogue.Todo ||
                    Longe.Agent.Memory.DesktopMemoryTools.Known(c.Name)))
                {
                    await ReadAsync(job,turn,reply).ConfigureAwait(false);
                    continue;
                }
                Decision decision;
                IReadOnlyDictionary<string,string>? todoReplies=null;
                lock (sync)
                {
                    Check(job);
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
                        decision=new(Wire.Digest(new {job.Id,job.Step,questions,job.Grant.Revision,until}),"question",
                            string.Join("\n",questions.Select(q=>q.Question)),null,until,questions:questions,lead:lead);
                        log.Append(job.Session,new Note("question",decision.Text,job.Id,
                            Decisions.Advance(job.Session.Phase!.Value,JobSignal.Prompt) ?? throw new DeskError("STALE"),
                            Step:job.Step,Questions:questions,Lead:lead,Generation:binding.Generation));
                    }
                    else if (reply.Calls is [{Name:ProjectPlan.Tool} planCall])
                    {
                        // T-98, R-22, R-27 (#156). Plan mode only, strictly read-only, independent decision kind.
                        if (job.Project==null || job.Project.ProbesOnly || job.Project.Mode!=AccessMode.Plan || job.Session.Mode!=AccessMode.Plan)
                            throw new DeskError("STALE");
                        var draft=ProjectPlan.Parse(planCall,job.Project.Root);
                        var digest=ProjectPlan.Digest(draft);
                        var until=Now+Dialogue.Patience;
                        var grantId=Wire.Digest(new {kind=ProjectPlan.DecisionKind,job.Id,job.Step,digest,job.Grant.Revision,until});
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
                        var grantId=Wire.Digest(new {kind=ProjectPlan.AmendDecisionKind,job.Id,job.Step,digest,job.Grant.Revision,until});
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
                        var grantId=Wire.Digest(new {job.Id,job.Step,reply.Text,job.Grant.Revision,until});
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
                            job.Messages.Add(new("assistant",reply.Text,PrivateReasoning:reply.PrivateReasoning));
                            continue;
                        }
                        binding.Trace.Mark(job.RearviewId,"turn",RearviewMark.Ok);
                        Move(job,JobSignal.Finish,"answer",reply.Text,unresolved ? "NEEDS_INPUT" : null);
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
            lock (sync)
            {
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
                        Move(job,JobSignal.Fail,"failed","执行中断。",code,s.RecoveredDocument());
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException) { s.MarkBroken(); }
            }
        }
        finally
        {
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
                    if (active.TryGetValue(s.Id,out var current) && ReferenceEquals(current,job)) active.Remove(s.Id);
                }
            }
            job.Cancel.Dispose();
        }
    }

    // #64. Safe-boundary intra-turn checkpointing when a single Turn's accumulated tool steps
    // exceed the target model input budget. Never splits a tool call from its result, never
    // commits across stale history/revocation/generation drift, and never loops infinitely.
    private async Task<bool> TryCheckpointTurnAsync(Job job,string continuationStep,CancellationToken token)
    {
        List<List<Line>> units;
        long baseRevision;
        string basePrefixDigest,permRev,defaultSummary;
        int beforeBytes;
        lock (sync)
        {
            Check(job);
            if (!job.Snapshot.AllowsCompaction) return false;
            var turnMessages=job.Messages.Skip(job.HistoryPrefixCount).ToList();
            units=TurnCheckpointer.PartitionTurnUnits(turnMessages);
            if (units.Count<2) return false;
            baseRevision=job.Session.Seq;
            basePrefixDigest=job.Session.Head;
            permRev=job.Grant.Revision;
            beforeBytes=job.Model.Measure(job.NextTurn());
            var openOps=job.Session.UnresolvedFor(job.Id).Select(d=>d.Id).ToArray();
            var effectiveMaxInput=job.Snapshot.Capacity>job.Snapshot.Reserve
                ? Math.Min(job.Snapshot.MaxInput,job.Snapshot.Capacity-job.Snapshot.Reserve)
                : job.Snapshot.MaxInput;
            defaultSummary=TurnCheckpointer.BuildStructuredSummary(job.Question,job.Grant,job.Session,
                job.Id,units[..^1],job.Artifacts,openOps,effectiveMaxInput,job.Project?.Mode);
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
            var afterBytes=job.Model.Measure(trialTurn);
            var sufficientGain=afterBytes>=0 && afterBytes<beforeBytes &&
                (beforeBytes-afterBytes)>=TurnCheckpointer.MinSavingBytes;
            var fitsWindow=afterBytes>=0 && afterBytes<=job.Snapshot.MaxInput &&
                (long)afterBytes+job.Snapshot.Reserve<=job.Snapshot.Capacity;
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
                beforeBytes,afterBytes,continuationStep);
            log.Append(s,new Note("turnCheckpoint",sanitizedSummary,job.Id,Step:continuationStep,
                Generation:binding.Generation,Usage:new Usage(beforeBytes,afterBytes),
                Code:"LOCAL_BYTES",References:sourceRefs,Checkpoint:cp));
            job.Messages.Clear();
            job.Messages.AddRange(proposedMessages);
            job.IneffectiveCheckpoints=0;
            // #224: Append ephemeral continuation hint only when the post-checkpoint turn still fits the window.
            job.AutoCompacted=true;
            if (!Fits(job,job.NextTurn()))
                job.AutoCompacted=false;
            return true;
        }
    }

    private enum AttemptPhase { Preparing, IntentLogged, Dispatched, Settled, Failed, Abandoned }
    private sealed record GenerateOutcome(Turn Turn,Completion Reply,Dictionary<string,string>? CallErrors=null)
    {
        internal void Deconstruct(out Turn turn,out Completion reply)
        {
            turn=Turn;
            reply=Reply;
        }
    }

    private void ApplyHandover(Job job)
    {
        if ((job.Model as GroupTask)?.TakeNotice() is not { } handover) return;
        // R-10 / D-35. Another pre-authorized model in the group takes over: drop former private state and refresh snapshot.
        for (var i=0;i<job.Messages.Count;i++)
            if (job.Messages[i].PrivateReasoning!=null)
                job.Messages[i]=job.Messages[i] with {PrivateReasoning=null};
        job.Snapshot=ResolveSnapshot(job.Model,job.Grant,job.Write,ReadEditor(),job.Method,job.Project,
            job.GraphInputs is {Count:>0},job.Executor,job.Case!=null,job.ActivePlan!=null,job.MemoryToolsEnabled);
        // M11 R-1 §2 / R-4 §3 / D-107 #1: Re-evaluate desktop EgressTrustLevel & unified live eviction gate on failover
        // without duplicating job.Question or wiping in-turn assistant/tool messages!
        ReprojectMemoryOnHandover(job);
        log.Append(job.Session,new Note("retry",handover,job.Id,Code:"SOURCE_SWITCH",Generation:binding.Generation));
    }

    private async Task<GenerateOutcome> GenerateAsync(Job job,int round,Func<Turn>? isolatedTurn=null)
    {
        var token=job.Cancel.Token;
        for (int attempt=1;;attempt++)
        {
            token.ThrowIfCancellationRequested();
            var step=$"{round}/{attempt}/{Wire.Id()}";
            // #64 / R-22. For project tasks, omit older bulky tool outputs first (keeping every tool pair
            // intact); fall back to a safe-boundary TurnCheckpoint only if the turn still exceeds the window.
            bool needsCheckpoint;
            lock (sync)
            {
                Check(job);
                Turn probe;
                Line? steerTail=null;
                if (isolatedTurn==null && job.SteerQueue.Count>0)
                {
                    try
                    {
                        var cand=BuildMessagesWithSteers(job,job.SteerQueue,job.Session.Seq+1);
                        steerTail=cand[^1];
                        probe=job.NextTurn(cand.ToArray());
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
                if (!Fits(job,probe) && job.Project!=null && isolatedTurn==null) probe=Shorten(job,probe,steerTail);
                needsCheckpoint=!Fits(job,probe) && isolatedTurn==null && binding.Space.AllowsChange;
            }
            if (needsCheckpoint)
                await TryCheckpointTurnAsync(job,step,token).ConfigureAwait(false);

            Task<Completion>? pending=null;
            Turn? turn=null;
            Completion? reply=null;
            Exception? failure=null;
            TimeSpan? delay=null;
            var observing=true;
            // R-3, R-12. Explicit monotonic attempt lifecycle: Preparing -> IntentLogged -> Dispatched -> Settled|Failed|Abandoned.
            var phase=AttemptPhase.Preparing;
            long? started=null,firstText=null;
            long Elapsed()=>Math.Max(0,(long)time.GetElapsedTime(started!.Value).TotalMilliseconds);
            RequestTime? Measured()=>started==null ? null : new RequestTime(Elapsed(),firstText);
            void OnText(string text)
            {
                lock (sync)
                {
                    if (!observing || job.Step!=step || token.IsCancellationRequested || closed ||
                        job.Session.Phase!=JobState.Running) return;
                    if (job.Visible.Length+text.Length>128*1024) throw new ModelError("LIMIT");
                    if (text.Length>0) firstText??=Elapsed();
                    job.Visible.Append(text);
                    job.Frame++;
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
                        if (job.Project!=null)
                        {
                            // D-45. Refresh the tool catalog digest when live access mode switches between Plan and writable modes.
                            var refreshed=ResolveSnapshot(job.Model,job.Grant,job.Write,ReadEditor(),job.Method,job.Project,
                                job.GraphInputs is {Count:>0},job.Executor,job.Case!=null,job.ActivePlan!=null,job.MemoryToolsEnabled);
                            if (refreshed.ToolCatalogDigest!=job.Snapshot.ToolCatalogDigest)
                                job.Snapshot=refreshed;
                        }
                        ValidateModel(job.Model,job.Snapshot,job.Grant,job.Write,job.Session.Id,job.Id);
                        if ((job.Model as GroupTask)?.TakeNotice() is { } checkedHandover)
                        {
                            // GroupTask.Check may have failed over during ValidateModel; scrub R-10 private state and refresh snapshot immediately.
                            for (var i=0;i<job.Messages.Count;i++)
                                if (job.Messages[i].PrivateReasoning!=null)
                                    job.Messages[i]=job.Messages[i] with {PrivateReasoning=null};
                            job.Snapshot=ResolveSnapshot(job.Model,job.Grant,job.Write,ReadEditor(),job.Method,job.Project,
                                job.GraphInputs is {Count:>0},job.Executor,job.Case!=null);
                            log.Append(job.Session,new Note("retry",checkedHandover,job.Id,Code:"SOURCE_SWITCH",Generation:binding.Generation));
                            ValidateModel(job.Model,job.Snapshot,job.Grant,job.Write,job.Session.Id,job.Id);
                        }
                        // R-3, R-10, R-25, R-51, D-109 (#278). Deliver queued steering inputs ONLY at a verified
                        // safe boundary and ONLY after R-25 materialization, capacity fit, and model preflight pass.
                        List<Line>? steerProposedMessages=null;
                        QueuedSteer[]? steerBatch=null;
                        if (isolatedTurn==null && job.SteerQueue.Count>0)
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
                                steerProposedMessages=BuildMessagesWithSteers(job,steerBatch,job.Session.Seq+1);
                            }
                        }
                        job.Step=step;
                        job.Visible.Clear();
                        job.Frame=0;
                        // R-9. Bind the optional retry to this exact payload, including isolated 六辔 steps.
                        var prior=job.Executor=="longe" && job.Messages.Count<=job.HistoryPrefixCount
                            ? job.PreTurnWatermark : job.Session.WatermarkLevel;
                        var retryWatermark=Longe.Agent.Core.Ports.SensitivityPolicy.Raise(
                            prior,job.MemoryProjection?.HighestInjectedSensitivity ?? prior);
                        if (steerProposedMessages!=null)
                        {
                            var trialTurn=job.NextTurn(steerProposedMessages.ToArray());
                            if (!Fits(job,trialTurn) && job.Project!=null)
                            {
                                _=Shorten(job,trialTurn,steerProposedMessages[^1]);
                                steerProposedMessages=BuildMessagesWithSteers(job,steerBatch!,job.Session.Seq+1);
                                trialTurn=job.NextTurn(steerProposedMessages.ToArray());
                            }
                            if (!Fits(job,trialTurn)) throw new DeskError("CAPACITY");
                            trialTurn=trialTurn with { CacheRetryWatermark=retryWatermark };
                            job.Model.Preflight(trialTurn);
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
                            turn=trialTurn;
                        }
                        else
                        {
                            turn=isolatedTurn?.Invoke() ?? job.NextTurn();
                            if (!Fits(job,turn) && job.Project!=null && isolatedTurn==null) turn=Shorten(job,turn);
                            if (!Fits(job,turn)) throw new DeskError("CAPACITY");
                            turn=turn with { CacheRetryWatermark=retryWatermark };
                            job.Model.Preflight(turn);
                        }
                        // D-28 / #63. Capture the actual step from the frozen capability snapshot.
                        var s=job.Snapshot;
                        var options=new RequestInfo(turn.Stage,s.Label,s.Destination,s.External,
                            job.RecordedInstruction(turn.Messages[0].Content),turn.Tools,s.Capacity,s.Reserve,s.MaxInput,
                            job.Model.Measure(turn),turn.Messages.Length,turn.Target,
                            PinnedInstructions.TraceDigests(job.PinnedInstructions));
                        log.Append(job.Session,new Note("modelIntent",Task:job.Id,Step:step,
                            Model:s.ModelId,Fingerprint:Wire.Digest(turn),Options:options,
                            Generation:binding.Generation,Capability:s.ToStamp()));
                        phase=AttemptPhase.IntentLogged;
                        Check(job);
                        log.Append(job.Session,new Note("dispatch",Task:job.Id,Step:step,
                            Generation:binding.Generation));
                        started=time.GetTimestamp();
                        job.Streaming=true;
                        pending=job.Model.BeginAsync(turn,OnText,token);
                        phase=AttemptPhase.Dispatched;
                    }
                },token).ConfigureAwait(false);
                reply=await (pending ?? throw new DeskError("DENIED")).ConfigureAwait(false);
                lock (sync)
                {
                    observing=false;
                    job.Streaming=false;
                    Check(job);
                    Dictionary<string,string>? callErrors=null;
                    if (job.Executor=="longe" && job.Stage!=Stage.Propose && job.Model.Profile.Dialogue &&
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
                    log.Append(job.Session,new Note("settled",Task:job.Id,Step:step,
                        Usage:reply.Usage,Code:job.Snapshot.External ? "PROVIDER" : "LOCAL_BYTES",
                        Timing:Measured(),Generation:binding.Generation));
                    binding.Trace.Mark(job.RearviewId,job.Model is LocalAgent ? "local_agent" : "provider",RearviewMark.Ok);
                    phase=AttemptPhase.Settled;
                    job.Visible.Clear();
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
                    var visible=err.Code=="NO_PROPOSAL" && reply!=null ? reply.Text : job.Visible.ToString();
                    // D-35. A group moves to its next source at once, only before any output is emitted, within the same attempt budget.
                    // Host R-27, D-82. No retry that nobody asked for while space is severe or paused.
                    var automatic=binding.Space.AllowsAutomatic;
                    var moved=automatic && attempt<=5 && !token.IsCancellationRequested && job.Visible.Length==0 &&
                        job.Model is GroupTask g && turn!=null && g.Advance(err,turn);
                    delay=moved ? TimeSpan.Zero : Contracts.Backoff(err,attempt,
                        automatic && job.Model.AllowRetry && attempt<=job.Model.MaxRetries,Random.Shared.NextDouble());
                    log.Append(job.Session,new Note("attemptFailed",visible,job.Id,
                        Code:err.Code,Step:step,Usage:reply?.Usage ?? err.Usage,Timing:Measured(),
                        Generation:binding.Generation));
                    binding.Trace.Mark(job.RearviewId,job.Model is LocalAgent ? "local_agent" : "provider",RearviewMark.Failed);
                    phase=AttemptPhase.Failed;
                    job.Visible.Clear();
                    if (delay==null) throw;
                    if (!moved) log.Append(job.Session,new Note("retry",$"等待 {delay.Value.TotalSeconds:0.##} 秒后再试。",job.Id,
                        Code:err.Code,Step:step,Generation:binding.Generation));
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
                        var sent=phase==AttemptPhase.Dispatched;
                        phase=AttemptPhase.Abandoned;
                        Abandon(job,step,sent,reply,failure,Measured());
                    }
                }
            }
            await Task.Delay(delay!.Value,time,token).ConfigureAwait(false);
            if (!binding.Space.AllowsAutomatic) throw binding.Space.AllowsRequest ? failure! : new DeskError(StorageRules.Code);
        }
    }

    // R-3, R-12. The single end record of an attempt that did not settle normally. A
    // refusal before sending is "not started"; a stop or revocation is "stopped"; a
    // definite failure keeps its code; a lost reply after sending stays "unknown".
    private void Abandon(Job job,string step,bool sent,Completion? reply,Exception? failure,RequestTime? timing)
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
            var usage=reply?.Usage ?? (failure as ModelError)?.Usage;
            log.Append(s,close switch
            {
                AttemptClose.NotStarted=>new Note("modelInterrupted",Task:job.Id,Step:step,Code:"MODEL_NOT_STARTED",
                    Generation:binding.Generation),
                AttemptClose.Unknown=>new Note("modelInterrupted",text,job.Id,Step:step,
                    Code:"MODEL_OUTCOME_UNKNOWN",Timing:timing,Generation:binding.Generation),
                AttemptClose.Stopped when !job.Snapshot.HasProvenCancellation=>
                    new Note("modelInterrupted",text,job.Id,Step:step,Code:"CANCELLATION_UNPROVEN",
                        Usage:usage,Timing:timing,Generation:binding.Generation),
                AttemptClose.Stopped=>new Note("attemptFailed",text,job.Id,Step:step,Code:"CANCELLED",
                    Usage:usage,Timing:timing,Generation:binding.Generation),
                _=>new Note("attemptFailed",text,job.Id,Step:step,Usage:usage,Timing:timing,
                    Generation:binding.Generation,
                    Code:failure switch { DeskError e=>e.Code, ModelError e=>e.Code, _=>"INTERRUPTED" }),
            });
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
        var memCalls=all.Where(c=>Longe.Agent.Memory.DesktopMemoryTools.Known(c.Call.Name)).ToArray();
        // Project tools of the same step follow in WorkAsync, under the same assistant message.
        var calls=all.Where(c=>c.Call.Name!=Dialogue.Todo && !ProjectTools.Known(c.Call.Name) && !Longe.Agent.Memory.DesktopMemoryTools.Known(c.Call.Name)).Select(c=>(c.Call,Id:Contracts.Parse<Contracts.ReadArgs>(c.Call).MaterialId,
            c.Key,Graph:c.Call.Name==Contracts.Graph,Harness:c.Call.Name==Contracts.Harness)).ToArray();
        lock (sync)
        {
            Check(job);
            foreach (var call in calls)
            {
                var source=turn.Sources.Single(m=>m.Id==call.Id);
                var prefix=call.Harness ? "六辔编排 " : call.Graph ? "依赖两面 " : "读取 ";
                log.Append(job.Session,new Note("tool",prefix+source.Name,job.Id,
                    Step:call.Key,Sources:[source],Method:call.Graph || call.Harness ? job.Method : null,
                    Generation:binding.Generation,Executor:job.Executor=="longe" ? null : job.Executor));
                job.PendingTools.Add(call.Key);
            }
            foreach (var call in calls)
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:call.Key,
                    Generation:binding.Generation));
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
            }
            foreach (var mc in memCalls)
            {
                log.Append(job.Session,new Note("tool",mc.Call.Name,job.Id,Step:mc.Key,Code:mc.Call.Name,Generation:binding.Generation));
                log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:mc.Key,Generation:binding.Generation));
            }
        }
        foreach (var mc in memCalls)
        {
            var memResult=await ExecuteDesktopMemoryToolAsync(job,mc.Call,mc.Key).ConfigureAwait(false);
            lock (sync)
            {
                Check(job);
                job.Messages.Add(new("tool",memResult,Correlation:mc.Call.Id));
            }
        }
        if (calls.Length==0) return;
        // Reading external materials, dependency graphs, or harness outputs taints subsequent propose_memory calls (R-2 §2).
        job.TurnHadExternalOrToolOutput=true;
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
                            job.Messages.Add(new("tool",Wire.Text(fact),Correlation:call.Call.Id));
                            if (call.Harness)
                            {
                                job.ReceivedEvidence=true;
                                job.HarnessFacts.Add(fact);
                            }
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
                        job.Messages.Add(new("tool",Wire.Text(data),Correlation:call.Call.Id));
                        job.ReceivedEvidence=true;
                    }
                }
                if (stoppingOnly) throw new OperationCanceledException();
            }
        }
    }
}
