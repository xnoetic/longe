import Formal.AgUiProtocol
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
M17 (#399) AG-UI 1.0 协议模型向量清单 (`ag-ui-protocol-vectors.json`)。
期望值全部由 `Formal.AgUiProtocol` 算出，供 #400、#401、#402、#404 真实实现回放对拍：
- `admission`：受理、归属、版本、专用会话、幂等重放、异参冲突、忙/过期校验
- `tool_scope`：专用只读会话全入口（首轮/续答/重试/旧回合/旧确认）工具收窄（穷尽）
- `run_lifecycle`：流中断、任务绑定停止与终态单调（含 A 迟到停止 B 与迟到回调反例）
- `stream_frame`：流中逐帧权限复核（穷尽）
- `interview_resume`：访谈中断单次消费、并发重放、取消/过期/混入新指令与零写批准隔离
- `external_handoff`：工作台消费外部 AG-UI 受限交接门禁（穷尽）
- `external_event`：外部 AG-UI 事件零本机副作用（穷尽）
-/
namespace Formal.AgUiProtocol

private def objJson (pairs : List (String × String)) : String :=
  "{" ++ String.intercalate "," (pairs.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

instance : FiniteDomain ReceiptLookup where
  all := [.missing, .sameFingerprint, .diffFingerprint]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain EntryChannel where
  all := [.agUiInitial, .agUiResume, .agUiRetry, .legacyTurnEndpoint, .legacyDecisionEndpoint]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain AgUiToolKind where
  all := [.enterpriseReadOnly, .askUser, .enterpriseWrite, .confirmationApprove,
          .personalMcp, .memorySave, .memoryPropose, .pastSessionSearch, .routine, .frontendTool]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain TerminalOutcome where
  all := [.completed, .waitingInterview, .cancelled, .blocked, .reauthRequired, .failed, .unknownAfterRestart]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ResumeStatus where
  all := [.resolved, .cancelled]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ExternalEventKind where
  all := [.textDelta, .activityDisplay, .toolCallRequest, .statePatch,
          .rawEvent, .customEvent, .forgedConfirmation, .unknownEvent]
  complete := by intro x; cases x <;> simp

def receiptLookupName : ReceiptLookup → String
  | .missing => "missing"
  | .sameFingerprint => "same_fingerprint"
  | .diffFingerprint => "diff_fingerprint"

def admissionVerdictName : AdmissionVerdict → String
  | .acceptNew => "accept_new"
  | .replayExisting => "replay_existing"
  | .denyDisabled => "deny_disabled"
  | .denyUnsupportedVersion => "deny_unsupported_version"
  | .denyUnauthorized => "deny_unauthorized"
  | .denyNotDedicated => "deny_not_dedicated"
  | .denyUnsupportedInput => "deny_unsupported_input"
  | .denyConflict => "deny_conflict"
  | .denyBusy => "deny_busy"
  | .denyStaleOrHistoryMismatch => "deny_stale_or_history_mismatch"

def entryChannelName : EntryChannel → String
  | .agUiInitial => "ag_ui_initial"
  | .agUiResume => "ag_ui_resume"
  | .agUiRetry => "ag_ui_retry"
  | .legacyTurnEndpoint => "legacy_turn_endpoint"
  | .legacyDecisionEndpoint => "legacy_decision_endpoint"

def toolKindName : AgUiToolKind → String
  | .enterpriseReadOnly => "enterprise_read_only"
  | .askUser => "ask_user"
  | .enterpriseWrite => "enterprise_write"
  | .confirmationApprove => "confirmation_approve"
  | .personalMcp => "personal_mcp"
  | .memorySave => "memory_save"
  | .memoryPropose => "memory_propose"
  | .pastSessionSearch => "past_session_search"
  | .routine => "routine"
  | .frontendTool => "frontend_tool"

def terminalOutcomeName : TerminalOutcome → String
  | .completed => "completed"
  | .waitingInterview => "waiting_interview"
  | .cancelled => "cancelled"
  | .blocked => "blocked"
  | .reauthRequired => "reauth_required"
  | .failed => "failed"
  | .unknownAfterRestart => "unknown_after_restart"

def runPhaseJson : RunPhase → String
  | .idle => objJson [("kind", strJson "idle")]
  | .running tid => objJson [("kind", strJson "running"), ("taskId", natJson tid)]
  | .terminal tid out =>
    objJson [("kind", strJson "terminal"), ("taskId", natJson tid), ("outcome", strJson (terminalOutcomeName out))]

def resumeStatusName : ResumeStatus → String
  | .resolved => "resolved"
  | .cancelled => "cancelled"

def resumeVerdictName : ResumeVerdict → String
  | .consumeAndContinue => "consume_and_continue"
  | .replaySameResume => "replay_same_resume"
  | .markCancelledNoRun => "mark_cancelled_no_run"
  | .deny => "deny"

def interruptStateJson : InterruptState → String
  | .none => objJson [("kind", strJson "none")]
  | .pending iid => objJson [("kind", strJson "pending"), ("interruptId", natJson iid)]
  | .consumed iid rid fp =>
    objJson [("kind", strJson "consumed"), ("interruptId", natJson iid),
             ("resumeRunId", natJson rid), ("fingerprint", natJson fp)]
  | .cancelled iid => objJson [("kind", strJson "cancelled"), ("interruptId", natJson iid)]
  | .expired iid => objJson [("kind", strJson "expired"), ("interruptId", natJson iid)]

def externalHandoffVerdictName : ExternalHandoffVerdict → String
  | .allowSend => "allow_send"
  | .denyNotRegistered => "deny_not_registered"
  | .denyUnconfirmedOrRevoked => "deny_unconfirmed_or_revoked"
  | .denyChangedNeedsReconfirm => "deny_changed_needs_reconfirm"
  | .denyUnconfirmedExtraMaterial => "deny_unconfirmed_extra_material"

def externalEventName : ExternalEventKind → String
  | .textDelta => "text_delta"
  | .activityDisplay => "activity_display"
  | .toolCallRequest => "tool_call_request"
  | .statePatch => "state_patch"
  | .rawEvent => "raw_event"
  | .customEvent => "custom_event"
  | .forgedConfirmation => "forged_confirmation"
  | .unknownEvent => "unknown_event"

/-- Representative admission scenarios covering every gate, ordering precedence, revocation-before-replay,
idempotent replay during busy/moved-seq, and conflict counterexamples. -/
inductive AdmissionCase where
  | freshAccept
  | disabledEntry
  | disabledEvenIfReplay
  | unsupportedVersion
  | revokedCannotAccept
  | revokedCannotReplay
  | nonDedicatedDenied
  | frontendToolsDenied
  | replaySameContentIdle
  | replaySameContentWhileBusyAndSeqMoved
  | conflictDiffContent
  | busyNewRunDenied
  | staleExpectedSeqDenied
  | historyMismatchDenied
  deriving DecidableEq

instance : FiniteDomain AdmissionCase where
  all := [.freshAccept, .disabledEntry, .disabledEvenIfReplay, .unsupportedVersion,
          .revokedCannotAccept, .revokedCannotReplay, .nonDedicatedDenied, .frontendToolsDenied,
          .replaySameContentIdle, .replaySameContentWhileBusyAndSeqMoved, .conflictDiffContent,
          .busyNewRunDenied, .staleExpectedSeqDenied, .historyMismatchDenied]
  complete := by intro c; cases c <;> simp

def admissionCaseName : AdmissionCase → String
  | .freshAccept => "fresh_accept"
  | .disabledEntry => "disabled_entry"
  | .disabledEvenIfReplay => "disabled_even_if_replay"
  | .unsupportedVersion => "unsupported_version"
  | .revokedCannotAccept => "revoked_cannot_accept"
  | .revokedCannotReplay => "revoked_cannot_replay"
  | .nonDedicatedDenied => "non_dedicated_denied"
  | .frontendToolsDenied => "frontend_tools_denied"
  | .replaySameContentIdle => "replay_same_content_idle"
  | .replaySameContentWhileBusyAndSeqMoved => "replay_same_content_while_busy_and_seq_moved"
  | .conflictDiffContent => "conflict_diff_content"
  | .busyNewRunDenied => "busy_new_run_denied"
  | .staleExpectedSeqDenied => "stale_expected_seq_denied"
  | .historyMismatchDenied => "history_mismatch_denied"

def admissionCaseArgs : AdmissionCase → Bool × Bool × Bool × Bool × Bool × ReceiptLookup × Bool × Bool × Bool
  | .freshAccept => (true, true, true, true, false, .missing, false, true, true)
  | .disabledEntry => (false, true, true, true, false, .missing, false, true, true)
  | .disabledEvenIfReplay => (false, true, true, true, false, .sameFingerprint, false, true, true)
  | .unsupportedVersion => (true, false, true, true, false, .missing, false, true, true)
  | .revokedCannotAccept => (true, true, false, true, false, .missing, false, true, true)
  | .revokedCannotReplay => (true, true, false, true, false, .sameFingerprint, false, true, true)
  | .nonDedicatedDenied => (true, true, true, false, false, .missing, false, true, true)
  | .frontendToolsDenied => (true, true, true, true, true, .missing, false, true, true)
  | .replaySameContentIdle => (true, true, true, true, false, .sameFingerprint, false, true, true)
  | .replaySameContentWhileBusyAndSeqMoved => (true, true, true, true, false, .sameFingerprint, true, false, false)
  | .conflictDiffContent => (true, true, true, true, false, .diffFingerprint, false, true, true)
  | .busyNewRunDenied => (true, true, true, true, false, .missing, true, true, true)
  | .staleExpectedSeqDenied => (true, true, true, true, false, .missing, false, false, true)
  | .historyMismatchDenied => (true, true, true, true, false, .missing, false, true, false)

def admissionVectors : List String :=
  exhaustiveVectors (α := AdmissionCase) fun c =>
    let (en, vOk, ownerOk, ded, unsup, rec, busy, seqOk, histOk) := admissionCaseArgs c
    let verdict := evaluateAdmission en vOk ownerOk ded unsup rec busy seqOk histOk
    vec "admission" (admissionCaseName c)
      [("entryEnabled", boolJson en),
       ("protocolVersionOk", boolJson vOk),
       ("principalMatchesOwner", boolJson ownerOk),
       ("isDedicatedSession", boolJson ded),
       ("hasUnsupportedInput", boolJson unsup),
       ("priorReceipt", strJson (receiptLookupName rec)),
       ("sessionBusy", boolJson busy),
       ("expectedSeqMatches", boolJson seqOk),
       ("historyMatches", boolJson histOk)]
      (objJson [("verdict", strJson (admissionVerdictName verdict)),
                ("execDelta", natJson (admissionExecDelta verdict))])

example : admissionVectors.length = exhaustiveCard AdmissionCase :=
  exhaustiveVectors_length _

def toolScopeVectors : List String :=
  exhaustiveVectors (α := (Bool × EntryChannel) × (AgUiToolKind × Bool)) fun ((ded, ch), (tool, auth)) =>
    let allowed := isToolAllowed ded ch tool auth
    vec "tool_scope"
      (String.intercalate "-" [boolJson ded, entryChannelName ch, toolKindName tool, boolJson auth])
      [("dedicatedAgUiReadOnly", boolJson ded),
       ("channel", strJson (entryChannelName ch)),
       ("toolKind", strJson (toolKindName tool)),
       ("toolAuthorized", boolJson auth)]
      (boolJson allowed)

example : toolScopeVectors.length = exhaustiveCard ((Bool × EntryChannel) × (AgUiToolKind × Bool)) :=
  exhaustiveVectors_length _

inductive RunLifecycleCase where
  | runningStreamDisconnect
  | runningAuthorizedStopMatchingTask
  | runningStaleStopOtherTask
  | runningUnauthorizedStop
  | runningCommitCompleted
  | runningCommitWaitingInterview
  | runningCommitReauthRequired
  | runningCommitUnknownAfterRestart
  | runningCommitWrongTaskIgnored
  | terminalIgnoresLateCompleted
  | terminalIgnoresLateStop
  | terminalIgnoresStreamDisconnect
  | idleIgnoresStop
  deriving DecidableEq

instance : FiniteDomain RunLifecycleCase where
  all := [.runningStreamDisconnect, .runningAuthorizedStopMatchingTask, .runningStaleStopOtherTask,
          .runningUnauthorizedStop, .runningCommitCompleted, .runningCommitWaitingInterview,
          .runningCommitReauthRequired, .runningCommitUnknownAfterRestart, .runningCommitWrongTaskIgnored,
          .terminalIgnoresLateCompleted, .terminalIgnoresLateStop, .terminalIgnoresStreamDisconnect,
          .idleIgnoresStop]
  complete := by intro c; cases c <;> simp

def runLifecycleCaseName : RunLifecycleCase → String
  | .runningStreamDisconnect => "running_stream_disconnect"
  | .runningAuthorizedStopMatchingTask => "running_authorized_stop_matching_task"
  | .runningStaleStopOtherTask => "running_stale_stop_other_task"
  | .runningUnauthorizedStop => "running_unauthorized_stop"
  | .runningCommitCompleted => "running_commit_completed"
  | .runningCommitWaitingInterview => "running_commit_waiting_interview"
  | .runningCommitReauthRequired => "running_commit_reauth_required"
  | .runningCommitUnknownAfterRestart => "running_commit_unknown_after_restart"
  | .runningCommitWrongTaskIgnored => "running_commit_wrong_task_ignored"
  | .terminalIgnoresLateCompleted => "terminal_ignores_late_completed"
  | .terminalIgnoresLateStop => "terminal_ignores_late_stop"
  | .terminalIgnoresStreamDisconnect => "terminal_ignores_stream_disconnect"
  | .idleIgnoresStop => "idle_ignores_stop"

def runLifecycleCaseArgs : RunLifecycleCase → RunPhase × RunEvent
  | .runningStreamDisconnect => (.running 2, .streamDisconnect)
  | .runningAuthorizedStopMatchingTask => (.running 2, .stopRequest 2 true)
  | .runningStaleStopOtherTask => (.running 2, .stopRequest 1 true)
  | .runningUnauthorizedStop => (.running 2, .stopRequest 2 false)
  | .runningCommitCompleted => (.running 2, .commitTerminal 2 .completed)
  | .runningCommitWaitingInterview => (.running 2, .commitTerminal 2 .waitingInterview)
  | .runningCommitReauthRequired => (.running 2, .commitTerminal 2 .reauthRequired)
  | .runningCommitUnknownAfterRestart => (.running 2, .commitTerminal 2 .unknownAfterRestart)
  | .runningCommitWrongTaskIgnored => (.running 2, .commitTerminal 1 .completed)
  | .terminalIgnoresLateCompleted => (.terminal 2 .cancelled, .commitTerminal 2 .completed)
  | .terminalIgnoresLateStop => (.terminal 2 .completed, .stopRequest 2 true)
  | .terminalIgnoresStreamDisconnect => (.terminal 2 .completed, .streamDisconnect)
  | .idleIgnoresStop => (.idle, .stopRequest 1 true)

def runEventJson : RunEvent → String
  | .streamDisconnect => objJson [("kind", strJson "stream_disconnect")]
  | .stopRequest tid auth =>
    objJson [("kind", strJson "stop_request"), ("targetTaskId", natJson tid), ("authorized", boolJson auth)]
  | .commitTerminal tid out =>
    objJson [("kind", strJson "commit_terminal"), ("targetTaskId", natJson tid),
             ("outcome", strJson (terminalOutcomeName out))]

def runLifecycleVectors : List String :=
  exhaustiveVectors (α := RunLifecycleCase) fun c =>
    let (phase, ev) := runLifecycleCaseArgs c
    let (nextPhase, applied) := stepRun phase ev
    vec "run_lifecycle" (runLifecycleCaseName c)
      [("phase", runPhaseJson phase),
       ("event", runEventJson ev)]
      (objJson [("nextPhase", runPhaseJson nextPhase),
                ("applied", boolJson applied)])

example : runLifecycleVectors.length = exhaustiveCard RunLifecycleCase :=
  exhaustiveVectors_length _

def streamFrameVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool)) fun ((active, genOk), (valid, mayRead)) =>
    let allow := canDeliverStreamFrame active genOk valid mayRead
    vec "stream_frame"
      (String.intercalate "-" [boolJson active, boolJson genOk, boolJson valid, boolJson mayRead])
      [("accountActive", boolJson active),
       ("genMatches", boolJson genOk),
       ("tokenNotExpired", boolJson valid),
       ("mayReadSession", boolJson mayRead)]
      (boolJson allow)

example : streamFrameVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × Bool)) :=
  exhaustiveVectors_length _

inductive InterviewResumeCase where
  | pendingValidResolve
  | pendingCancelNoRun
  | pendingInvalidOptionDenied
  | pendingWrongInterruptIdDenied
  | pendingMixedNewMessageDenied
  | pendingMultiInterruptDenied
  | pendingDisabledEntryDenied
  | pendingUnauthorizedDenied
  | consumedExactReplay
  | consumedDifferentRunIdDenied
  | consumedDifferentFingerprintDenied
  | cancelledCannotContinue
  | expiredCannotContinue
  | noneCannotContinue
  deriving DecidableEq

instance : FiniteDomain InterviewResumeCase where
  all := [.pendingValidResolve, .pendingCancelNoRun, .pendingInvalidOptionDenied,
          .pendingWrongInterruptIdDenied, .pendingMixedNewMessageDenied, .pendingMultiInterruptDenied,
          .pendingDisabledEntryDenied, .pendingUnauthorizedDenied, .consumedExactReplay,
          .consumedDifferentRunIdDenied, .consumedDifferentFingerprintDenied, .cancelledCannotContinue,
          .expiredCannotContinue, .noneCannotContinue]
  complete := by intro c; cases c <;> simp

def interviewResumeCaseName : InterviewResumeCase → String
  | .pendingValidResolve => "pending_valid_resolve"
  | .pendingCancelNoRun => "pending_cancel_no_run"
  | .pendingInvalidOptionDenied => "pending_invalid_option_denied"
  | .pendingWrongInterruptIdDenied => "pending_wrong_interrupt_id_denied"
  | .pendingMixedNewMessageDenied => "pending_mixed_new_message_denied"
  | .pendingMultiInterruptDenied => "pending_multi_interrupt_denied"
  | .pendingDisabledEntryDenied => "pending_disabled_entry_denied"
  | .pendingUnauthorizedDenied => "pending_unauthorized_denied"
  | .consumedExactReplay => "consumed_exact_replay"
  | .consumedDifferentRunIdDenied => "consumed_different_run_id_denied"
  | .consumedDifferentFingerprintDenied => "consumed_different_fingerprint_denied"
  | .cancelledCannotContinue => "cancelled_cannot_continue"
  | .expiredCannotContinue => "expired_cannot_continue"
  | .noneCannotContinue => "none_cannot_continue"

def interviewResumeCaseArgs : InterviewResumeCase → InterruptState × ResumeInput
  | .pendingValidResolve =>
    (.pending 10, ⟨true, true, 10, 2, 777, .resolved, false, true, false⟩)
  | .pendingCancelNoRun =>
    (.pending 10, ⟨true, true, 10, 2, 777, .cancelled, false, true, false⟩)
  | .pendingInvalidOptionDenied =>
    (.pending 10, ⟨true, true, 10, 2, 777, .resolved, false, false, false⟩)
  | .pendingWrongInterruptIdDenied =>
    (.pending 10, ⟨true, true, 9, 2, 777, .resolved, false, true, false⟩)
  | .pendingMixedNewMessageDenied =>
    (.pending 10, ⟨true, true, 10, 2, 777, .resolved, true, true, false⟩)
  | .pendingMultiInterruptDenied =>
    (.pending 10, ⟨true, true, 10, 2, 777, .resolved, false, true, true⟩)
  | .pendingDisabledEntryDenied =>
    (.pending 10, ⟨false, true, 10, 2, 777, .resolved, false, true, false⟩)
  | .pendingUnauthorizedDenied =>
    (.pending 10, ⟨true, false, 10, 2, 777, .resolved, false, true, false⟩)
  | .consumedExactReplay =>
    (.consumed 10 2 777, ⟨true, true, 10, 2, 777, .resolved, false, true, false⟩)
  | .consumedDifferentRunIdDenied =>
    (.consumed 10 2 777, ⟨true, true, 10, 3, 777, .resolved, false, true, false⟩)
  | .consumedDifferentFingerprintDenied =>
    (.consumed 10 2 777, ⟨true, true, 10, 2, 888, .resolved, false, true, false⟩)
  | .cancelledCannotContinue =>
    (.cancelled 10, ⟨true, true, 10, 3, 777, .resolved, false, true, false⟩)
  | .expiredCannotContinue =>
    (.expired 10, ⟨true, true, 10, 2, 777, .resolved, false, true, false⟩)
  | .noneCannotContinue =>
    (.none, ⟨true, true, 10, 2, 777, .resolved, false, true, false⟩)

def interviewResumeVectors : List String :=
  exhaustiveVectors (α := InterviewResumeCase) fun c =>
    let (st, req) := interviewResumeCaseArgs c
    let out := evaluateInterviewResume st req
    vec "interview_resume" (interviewResumeCaseName c)
      [("state", interruptStateJson st),
       ("entryEnabled", boolJson req.entryEnabled),
       ("principalMatchesOwner", boolJson req.principalMatchesOwner),
       ("targetInterruptId", natJson req.targetInterruptId),
       ("resumeRunId", natJson req.resumeRunId),
       ("fingerprint", natJson req.fingerprint),
       ("status", strJson (resumeStatusName req.status)),
       ("hasNewUserMessage", boolJson req.hasNewUserMessage),
       ("optionValid", boolJson req.optionValid),
       ("multiInterrupt", boolJson req.multiInterrupt)]
      (objJson [("verdict", strJson (resumeVerdictName out.verdict)),
                ("nextState", interruptStateJson out.nextState),
                ("continuationCount", natJson out.continuationCount),
                ("writeApprovalCount", natJson out.writeApprovalCount)])

example : interviewResumeVectors.length = exhaustiveCard InterviewResumeCase :=
  exhaustiveVectors_length _

def externalHandoffVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool × Bool) × (Bool × Bool × Bool)) fun
    ((reg, conf, rev), (tChg, mChg, extra)) =>
      let v := evaluateExternalHandoff reg conf rev tChg mChg extra
      vec "external_handoff"
        (String.intercalate "-" [boolJson reg, boolJson conf, boolJson rev, boolJson tChg, boolJson mChg, boolJson extra])
        [("registered", boolJson reg),
         ("ownerConfirmed", boolJson conf),
         ("revoked", boolJson rev),
         ("targetChanged", boolJson tChg),
         ("materialChanged", boolJson mChg),
         ("includesExtraUnconfirmedMaterial", boolJson extra)]
        (objJson [("verdict", strJson (externalHandoffVerdictName v)),
                  ("outboundCount", natJson (handoffOutboundCount v))])

example : externalHandoffVectors.length = exhaustiveCard ((Bool × Bool × Bool) × (Bool × Bool × Bool)) :=
  exhaustiveVectors_length _

def externalEventVectors : List String :=
  exhaustiveVectors (α := ExternalEventKind) fun ev =>
    let eff := applyExternalEvent ev
    vec "external_event" (externalEventName ev)
      [("eventKind", strJson (externalEventName ev))]
      (objJson [("localFileWrites", natJson eff.localFileWrites),
                ("localCommandRuns", natJson eff.localCommandRuns),
                ("localApprovalsCreated", natJson eff.localApprovalsCreated),
                ("localLedgerOrMemoryWrites", natJson eff.localLedgerOrMemoryWrites)])

example : externalEventVectors.length = exhaustiveCard ExternalEventKind :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "ag-ui-protocol-vectors.json"
    vectors := admissionVectors ++ toolScopeVectors ++ runLifecycleVectors ++
               streamFrameVectors ++ interviewResumeVectors ++
               externalHandoffVectors ++ externalEventVectors }

end Formal.AgUiProtocol
