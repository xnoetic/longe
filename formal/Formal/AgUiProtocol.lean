import Formal.WorkerIsolation

/-
M17 (#399) · Worker R-15, R-16, R-17 & Workbench R-69.
AG-UI 1.0 专用只读会话受理、同号幂等重放、工具只读范围、流断线与任务绑定停止、
访谈单次消费与业务批准硬隔离，以及工作台消费外部 AG-UI 服务的受限交接与零本机副作用模型。

## 已有 Worker 模型审查与复用边界

本模型显式复用并衔接 `formal/Formal` 已有四份 Worker 模型，不重复证明已证性质：
- `Formal.WorkerIsolation`（R-1、R-10）：继续承担跨租户、跨账户、非活跃/旧代次、跨客户端写入拒收与跨端只读开关语义；本模型通过 `ownerWriteAllowed` 复用 `checkDataAccess ... .sessionWrite ... = .allow`。
- `Formal.WorkerConfig`（R-4、R-5）：继续承担在途文案修订冻结与边界收紧只减不增。
- `Formal.WorkerTaint`（R-7）：继续承担会话敏感水位单调不降、缺失密级标签 fail-closed 与按实际来源重判出域。
- `Formal.WorkerLifecycle`（R-9、R-11）：继续承担停用/离职禁行、恢复严格加代次与迟到回调仅记审计。

## 实现到模型的映射表

| 实现（`Longe.Agent.Core.AgUi.AgUiProtocolDecisions`，供 #400、#401、#402、#404 回放） | 模型 |
| --- | --- |
| R-15 AG-UI 数据面入口受理与同号幂等裁决（`EvaluateAdmission`） | `evaluateAdmission` |
| R-15 §4 专用只读会话工具目录与执行门禁（`IsToolAllowed`） | `isToolAllowed` |
| R-16 运行生命周期转移、流断线与任务绑定停止（`StepRun`） | `stepRun` |
| R-16 流中逐帧权限复核（`CanDeliverStreamFrame`） | `canDeliverStreamFrame` |
| R-17 `ask_user` 访谈中断单次消费与批准硬隔离（`EvaluateInterviewResume`） | `evaluateInterviewResume` |
| R-69 工作台外部 AG-UI 受限交接与零本机副作用（`EvaluateExternalHandoff` / `ApplyExternalEvent`） | `evaluateExternalHandoff` / `applyExternalEvent` |

## 方向前提（外部假设）

* 数据面认证层（`WorkerTokenAuthenticator`）产出的主体 `(TenantId, ClientAppId, AccountId, AuthGeneration)` 与账户实时状态不可伪造，绝不采信请求体或 `forwardedProps` 中客户端自报的身份字段。
* 底层存储事务保证会话条目、`expectedSeq`、`session_requests` 幂等回执与待答问题消费键的原子提交与唯一约束；并发执行权争夺仅允许一名提交者胜出。
* 业务只读工具自身的企业对象权限（如账户甲能否读取合同 v1）由企业侧服务结合单次委托凭据实裁（R-8、A-23），不在本纯状态模型内。
* 工作台受信确认面不被页面脚本或外部流伪造；真实外部公网端点与企业账户另须独立授权，不在本批验证范围内。
-/
namespace Formal.AgUiProtocol

open Formal.WorkerIsolation

/-! ## 1. 受理、会话归属、同号幂等与冲突（R-15） -/

/-- Outcome of checking whether `(sessionId, agui:<runId>)` already exists in `session_requests`. -/
inductive ReceiptLookup where
  | missing
  | sameFingerprint
  | diffFingerprint
  deriving DecidableEq

/-- Verdict of AG-UI `POST /v1/ag-ui` admission before starting any background work. -/
inductive AdmissionVerdict where
  | acceptNew
  | replayExisting
  | denyDisabled
  | denyUnsupportedVersion
  | denyUnauthorized
  | denyNotDedicated
  | denyUnsupportedInput
  | denyConflict
  | denyBusy
  | denyStaleOrHistoryMismatch
  deriving DecidableEq

/-- New model/turn execution delta induced by an admission verdict (1 iff `acceptNew`, else 0). -/
def admissionExecDelta : AdmissionVerdict → Nat
  | .acceptNew => 1
  | _ => 0

/-- Reusable R-1 owner-write predicate directly delegating to `Formal.WorkerIsolation.checkDataAccess`. -/
def ownerWriteAllowed
    (principal : Principal)
    (target : TargetResource)
    (accountActive : Bool)
    (currentAuthGen : Nat)
    (crossClientSessionRead : Bool) : Bool :=
  decide (checkDataAccess principal target .sessionWrite accountActive currentAuthGen crossClientSessionRead = .allow)

/-- R-15. Exact pre-acceptance ordering:
1. entry toggle; 2. protocolVersion == 1.0; 3. re-auth & owner write check (R-1);
4. dedicated AG-UI read-only session; 5. reject frontend tools / untrusted context;
6. idempotent receipt lookup BEFORE busy/expectedSeq/history;
7. busy check; 8. expectedSeq + visible history prefix match. -/
def evaluateAdmission
    (entryEnabled : Bool)
    (protocolVersionOk : Bool)
    (principalMatchesOwner : Bool)
    (isDedicatedSession : Bool)
    (hasUnsupportedInput : Bool)
    (priorReceipt : ReceiptLookup)
    (sessionBusy : Bool)
    (expectedSeqMatches : Bool)
    (historyMatches : Bool) : AdmissionVerdict :=
  if !entryEnabled then .denyDisabled
  else if !protocolVersionOk then .denyUnsupportedVersion
  else if !principalMatchesOwner then .denyUnauthorized
  else if !isDedicatedSession then .denyNotDedicated
  else if hasUnsupportedInput then .denyUnsupportedInput
  else match priorReceipt with
    | .sameFingerprint => .replayExisting
    | .diffFingerprint => .denyConflict
    | .missing =>
      if sessionBusy then .denyBusy
      else if expectedSeqMatches && historyMatches then .acceptNew
      else .denyStaleOrHistoryMismatch

/-- R-15 §1. Disabled AG-UI entry always denies and never executes or replays. -/
theorem disabled_entry_never_accepts
    (vOk ownerOk ded unsup : Bool) (rec : ReceiptLookup) (busy seqOk histOk : Bool) :
    evaluateAdmission false vOk ownerOk ded unsup rec busy seqOk histOk = .denyDisabled ∧
    admissionExecDelta (evaluateAdmission false vOk ownerOk ded unsup rec busy seqOk histOk) = 0 := by
  simp [evaluateAdmission, admissionExecDelta]

/-- R-15 §1. Unsupported protocol version is always denied before acceptance. -/
theorem unsupported_version_never_accepts
    (ownerOk ded unsup : Bool) (rec : ReceiptLookup) (busy seqOk histOk : Bool) :
    evaluateAdmission true false ownerOk ded unsup rec busy seqOk histOk = .denyUnsupportedVersion := by
  simp [evaluateAdmission]

/-- R-15 §2, R-1. Revoked, cross-tenant, cross-account, or cross-client principal cannot accept OR replay. -/
theorem unauthorized_never_accepts_or_replays
    (en vOk ded unsup : Bool) (rec : ReceiptLookup) (busy seqOk histOk : Bool) :
    let v := evaluateAdmission en vOk false ded unsup rec busy seqOk histOk
    v ≠ .acceptNew ∧ v ≠ .replayExisting ∧ admissionExecDelta v = 0 := by
  cases en <;> cases vOk <;> simp [evaluateAdmission, admissionExecDelta]

/-- R-15 §2, R-1. Cross-client principal NEVER satisfies `ownerWriteAllowed` even when `crossClientSessionRead = true`. -/
theorem cross_client_never_owner_write
    (p : Principal) (t : TargetResource) (active : Bool) (curGen : Nat) (crossRead : Bool)
    (hDiff : p.clientAppId ≠ t.originClientAppId) :
    ownerWriteAllowed p t active curGen crossRead = false := by
  unfold ownerWriteAllowed
  have h := cross_client_never_full_allow p t .sessionWrite active curGen crossRead hDiff
  simp [h]

/-- R-15 §2. Non-dedicated (ordinary) sessions are denied by the AG-UI entry. -/
theorem non_dedicated_session_never_accepts
    (unsup : Bool) (rec : ReceiptLookup) (busy seqOk histOk : Bool) :
    evaluateAdmission true true true false unsup rec busy seqOk histOk = .denyNotDedicated := by
  simp [evaluateAdmission]

/-- R-15 §3. Identical runId + identical canonical fingerprint replays with zero new executions,
even if `expectedSeq` has moved forward or the session is currently running that turn. -/
theorem same_run_same_content_replays_zero_exec
    (busy seqOk histOk : Bool) :
    let v := evaluateAdmission true true true true false .sameFingerprint busy seqOk histOk
    v = .replayExisting ∧ admissionExecDelta v = 0 := by
  simp [evaluateAdmission, admissionExecDelta]

/-- R-15 §3. Identical runId + different canonical fingerprint always yields conflict with zero new executions. -/
theorem same_run_diff_content_always_conflict
    (busy seqOk histOk : Bool) :
    let v := evaluateAdmission true true true true false .diffFingerprint busy seqOk histOk
    v = .denyConflict ∧ admissionExecDelta v = 0 := by
  simp [evaluateAdmission, admissionExecDelta]

/-- R-15. Exact characterization of admitting a brand-new AG-UI turn. -/
theorem accept_new_iff
    (en vOk ownerOk ded unsup : Bool) (rec : ReceiptLookup) (busy seqOk histOk : Bool) :
    evaluateAdmission en vOk ownerOk ded unsup rec busy seqOk histOk = .acceptNew ↔
      en = true ∧ vOk = true ∧ ownerOk = true ∧ ded = true ∧ unsup = false ∧
      rec = .missing ∧ busy = false ∧ seqOk = true ∧ histOk = true := by
  constructor
  · intro h
    cases en with
    | false => simp [evaluateAdmission] at h
    | true =>
      cases vOk with
      | false => simp [evaluateAdmission] at h
      | true =>
        cases ownerOk with
        | false => simp [evaluateAdmission] at h
        | true =>
          cases ded with
          | false => simp [evaluateAdmission] at h
          | true =>
            cases unsup with
            | true => simp [evaluateAdmission] at h
            | false =>
              cases rec with
              | sameFingerprint => simp [evaluateAdmission] at h
              | diffFingerprint => simp [evaluateAdmission] at h
              | missing =>
                cases busy with
                | true => simp [evaluateAdmission] at h
                | false =>
                  cases seqOk with
                  | false => simp [evaluateAdmission] at h
                  | true =>
                    cases histOk with
                    | false => simp [evaluateAdmission] at h
                    | true => exact ⟨rfl, rfl, rfl, rfl, rfl, rfl, rfl, rfl, rfl⟩
  · rintro ⟨rfl, rfl, rfl, rfl, rfl, rfl, rfl, rfl, rfl⟩
    rfl

/-! ## 2. 专用只读会话工具收窄（R-15 §4） -/

/-- Entry channel attempting to invoke or offer a tool on a session. -/
inductive EntryChannel where
  | agUiInitial
  | agUiResume
  | agUiRetry
  | legacyTurnEndpoint
  | legacyDecisionEndpoint
  deriving DecidableEq

/-- Closed tool/capability categories evaluated on a dedicated AG-UI read-only session. -/
inductive AgUiToolKind where
  | enterpriseReadOnly
  | askUser
  | enterpriseWrite
  | confirmationApprove
  | personalMcp
  | memorySave
  | memoryPropose
  | pastSessionSearch
  | routine
  | frontendTool
  deriving DecidableEq

/-- Whether a tool kind belongs to the first-batch business read-only allowlist. -/
def isReadOnlyAllowlisted : AgUiToolKind → Bool
  | .enterpriseReadOnly | .askUser => true
  | _ => false

/-- R-15 §4. Enforces identical read-only scope across initial turn, resume, retry, AND legacy endpoints
whenever a session is marked `dedicatedAgUiReadOnly = true`. -/
def isToolAllowed
    (dedicatedAgUiReadOnly : Bool)
    (channel : EntryChannel)
    (tool : AgUiToolKind)
    (toolAuthorizedByProfileAndGateway : Bool) : Bool :=
  if !dedicatedAgUiReadOnly then false
  else match channel with
    | .legacyDecisionEndpoint => false
    | _ => toolAuthorizedByProfileAndGateway && isReadOnlyAllowlisted tool

/-- R-15 §4. No write tool, confirmation approval, personal MCP, memory write/search, routine, or frontend tool
is EVER allowed on a dedicated AG-UI read-only session, regardless of channel (including resume, retry, or legacy routes). -/
theorem readonly_session_never_allows_side_effects
    (dedicated : Bool) (channel : EntryChannel) (tool : AgUiToolKind) (auth : Bool)
    (hNotReadOnly : isReadOnlyAllowlisted tool = false) :
    isToolAllowed dedicated channel tool auth = false := by
  cases dedicated
  · simp [isToolAllowed]
  · cases channel <;> simp [isToolAllowed, hNotReadOnly]

/-- R-15 §4. Initial turn, resume, retry, and legacy turn endpoints enforce the exact same read-only scope. -/
theorem readonly_scope_uniform_across_turn_channels
    (dedicated : Bool) (tool : AgUiToolKind) (auth : Bool) :
    isToolAllowed dedicated .agUiInitial tool auth = isToolAllowed dedicated .agUiResume tool auth ∧
    isToolAllowed dedicated .agUiInitial tool auth = isToolAllowed dedicated .agUiRetry tool auth ∧
    isToolAllowed dedicated .agUiInitial tool auth = isToolAllowed dedicated .legacyTurnEndpoint tool auth := by
  cases dedicated <;> simp [isToolAllowed]

/-- R-15 §4. Legacy confirmation decision endpoint is unconditionally denied on dedicated AG-UI sessions. -/
theorem legacy_decision_endpoint_always_denied
    (dedicated : Bool) (tool : AgUiToolKind) (auth : Bool) :
    isToolAllowed dedicated .legacyDecisionEndpoint tool auth = false := by
  cases dedicated <;> simp [isToolAllowed]

/-! ## 3. 流中断、任务绑定停止、终态单调与逐帧撤权（R-16） -/

/-- Distinct terminal outcomes separated from HTTP 200 / stream EOF (R-16 §3). -/
inductive TerminalOutcome where
  | completed
  | waitingInterview
  | cancelled
  | blocked
  | reauthRequired
  | failed
  | unknownAfterRestart
  deriving DecidableEq

/-- Authoritative backend run lifecycle phase for a session slot. -/
inductive RunPhase where
  | idle
  | running (taskId : Nat)
  | terminal (taskId : Nat) (outcome : TerminalOutcome)
  deriving DecidableEq

/-- Lifecycle events hitting an active or terminal run. -/
inductive RunEvent where
  | streamDisconnect
  | stopRequest (targetTaskId : Nat) (authorized : Bool)
  | commitTerminal (targetTaskId : Nat) (outcome : TerminalOutcome)
  deriving DecidableEq

/-- R-16. Pure lifecycle transition:
- `streamDisconnect` NEVER changes backend `RunPhase` (HTTP/SSE drop != stop).
- `stopRequest` stops ONLY if currently running AND `authorized` AND `targetTaskId == currentTaskId`.
- `commitTerminal` commits ONLY if currently running AND `targetTaskId == currentTaskId`.
- `terminal` is strictly absorbing against every late callback or stop. -/
def stepRun (phase : RunPhase) (ev : RunEvent) : RunPhase × Bool :=
  match phase, ev with
  | p, .streamDisconnect => (p, false)
  | .running tid, .stopRequest targetTid auth =>
    if auth && targetTid == tid then (.terminal tid .cancelled, true)
    else (.running tid, false)
  | .running tid, .commitTerminal targetTid outcome =>
    if targetTid == tid then (.terminal tid outcome, true)
    else (.running tid, false)
  | p, _ => (p, false)

/-- R-16 §3, R-1, R-9. Per-frame stream authorization recheck before writing any SSE frame. -/
def canDeliverStreamFrame
    (accountActive : Bool)
    (genMatches : Bool)
    (tokenNotExpired : Bool)
    (mayReadSession : Bool) : Bool :=
  accountActive && genMatches && tokenNotExpired && mayReadSession

/-- R-16 §4. Disconnecting the SSE stream never stops a running background turn. -/
theorem stream_disconnect_never_stops_running_task (tid : Nat) :
    stepRun (.running tid) .streamDisconnect = (.running tid, false) := by
  rfl

/-- R-16 §4. A late stop request carrying task A's id can NEVER stop task B. -/
theorem stale_stop_never_stops_other_task
    (currentTid staleTid : Nat) (auth : Bool) (hNe : staleTid ≠ currentTid) :
    stepRun (.running currentTid) (.stopRequest staleTid auth) = (.running currentTid, false) := by
  have hbeq : (staleTid == currentTid) = false := beq_false_of_ne hNe
  simp [stepRun, hbeq]

/-- R-16 §4. An unauthorized stop request never stops a running task. -/
theorem unauthorized_stop_never_stops_task (currentTid targetTid : Nat) :
    stepRun (.running currentTid) (.stopRequest targetTid false) = (.running currentTid, false) := by
  simp [stepRun]

/-- R-16 §3. Once a run commits any terminal outcome, no subsequent event can overwrite it. -/
theorem terminal_phase_monotonic (tid : Nat) (out : TerminalOutcome) (ev : RunEvent) :
    (stepRun (.terminal tid out) ev).1 = .terminal tid out := by
  cases ev <;> rfl

/-- R-16 §3. Any revocation, stale generation, expired token, or lost read permission blocks frame delivery. -/
theorem revoked_or_expired_stream_never_delivers
    (active genOk valid mayRead : Bool)
    (h : active = false ∨ genOk = false ∨ valid = false ∨ mayRead = false) :
    canDeliverStreamFrame active genOk valid mayRead = false := by
  rcases h with h1 | h2 | h3 | h4
  · simp [canDeliverStreamFrame, h1]
  · simp [canDeliverStreamFrame, h2]
  · simp [canDeliverStreamFrame, h3]
  · simp [canDeliverStreamFrame, h4]

/-! ## 4. 访谈中断单次消费与业务批准硬隔离（R-17） -/

/-- Persistent state of the latest `ask_user` interrupt in a dedicated AG-UI session. -/
inductive InterruptState where
  | none
  | pending (interruptId : Nat)
  | consumed (interruptId : Nat) (resumeRunId : Nat) (fingerprint : Nat)
  | cancelled (interruptId : Nat)
  | expired (interruptId : Nat)
  deriving DecidableEq

/-- Status carried in AG-UI `resume[0].status`. -/
inductive ResumeStatus where
  | resolved
  | cancelled
  deriving DecidableEq

/-- Normalized single-interrupt resume request. -/
structure ResumeInput where
  entryEnabled : Bool
  principalMatchesOwner : Bool
  targetInterruptId : Nat
  resumeRunId : Nat
  fingerprint : Nat
  status : ResumeStatus
  hasNewUserMessage : Bool
  optionValid : Bool
  multiInterrupt : Bool
  deriving DecidableEq

/-- Outcome verdict for an AG-UI interview resume attempt. -/
inductive ResumeVerdict where
  | consumeAndContinue
  | replaySameResume
  | markCancelledNoRun
  | deny
  deriving DecidableEq

/-- Result tuple separating continuation execution count from write approval count (always 0). -/
structure ResumeOutcome where
  verdict : ResumeVerdict
  nextState : InterruptState
  continuationCount : Nat
  writeApprovalCount : Nat
  deriving DecidableEq

/-- R-17. Evaluates a single interview resume attempt:
- Requires enabled entry, matching owner principal, no mixed user message, and single interrupt.
- If already `consumed` with matching `(interruptId, resumeRunId, fingerprint)`: replays original receipt with 0 new continuations.
- If `pending` with matching `interruptId`:
  - `cancelled` transitions to `cancelled` with 0 continuations;
  - `resolved` with valid option atomically consumes to `consumed` with 1 continuation.
- Write approval count is structurally 0 on EVERY branch. -/
def evaluateInterviewResume (state : InterruptState) (req : ResumeInput) : ResumeOutcome :=
  if !req.entryEnabled || !req.principalMatchesOwner || req.hasNewUserMessage || req.multiInterrupt then
    { verdict := .deny, nextState := state, continuationCount := 0, writeApprovalCount := 0 }
  else match state with
    | .consumed iid runId fp =>
      if req.targetInterruptId == iid && req.resumeRunId == runId && req.fingerprint == fp && req.status == .resolved then
        { verdict := .replaySameResume, nextState := state, continuationCount := 0, writeApprovalCount := 0 }
      else
        { verdict := .deny, nextState := state, continuationCount := 0, writeApprovalCount := 0 }
    | .pending iid =>
      if req.targetInterruptId != iid then
        { verdict := .deny, nextState := state, continuationCount := 0, writeApprovalCount := 0 }
      else match req.status with
        | .cancelled =>
          { verdict := .markCancelledNoRun, nextState := .cancelled iid, continuationCount := 0, writeApprovalCount := 0 }
        | .resolved =>
          if req.optionValid then
            { verdict := .consumeAndContinue,
              nextState := .consumed iid req.resumeRunId req.fingerprint,
              continuationCount := 1,
              writeApprovalCount := 0 }
          else
            { verdict := .deny, nextState := state, continuationCount := 0, writeApprovalCount := 0 }
    | .none | .cancelled _ | .expired _ =>
      { verdict := .deny, nextState := state, continuationCount := 0, writeApprovalCount := 0 }

/-- R-17 §3. An interview resume NEVER constitutes a business write approval on ANY input or state. -/
theorem interview_resume_never_approves_write (state : InterruptState) (req : ResumeInput) :
    (evaluateInterviewResume state req).writeApprovalCount = 0 := by
  unfold evaluateInterviewResume
  by_cases hg : (!req.entryEnabled || !req.principalMatchesOwner || req.hasNewUserMessage || req.multiInterrupt) = true
  · simp [hg]
  · simp only [hg]
    cases state with
    | none | cancelled _ | expired _ => rfl
    | consumed iid rid fp =>
      by_cases hm : (req.targetInterruptId == iid && req.resumeRunId == rid && req.fingerprint == fp && req.status == .resolved) = true <;> simp [hm]
    | pending iid =>
      by_cases hne : (req.targetInterruptId != iid) = true
      · simp [hne]
      · simp only [hne]
        cases req.status with
        | cancelled => rfl
        | resolved => cases req.optionValid <;> rfl

/-- R-17 §3. Any single resume attempt starts at most one continuation. -/
theorem resume_continuation_le_one (state : InterruptState) (req : ResumeInput) :
    (evaluateInterviewResume state req).continuationCount ≤ 1 := by
  unfold evaluateInterviewResume
  by_cases hg : (!req.entryEnabled || !req.principalMatchesOwner || req.hasNewUserMessage || req.multiInterrupt) = true
  · simp [hg]
  · simp only [hg]
    cases state with
    | none | cancelled _ | expired _ => simp
    | consumed iid rid fp =>
      by_cases hm : (req.targetInterruptId == iid && req.resumeRunId == rid && req.fingerprint == fp && req.status == .resolved) = true <;> simp [hm]
    | pending iid =>
      by_cases hne : (req.targetInterruptId != iid) = true
      · simp [hne]
      · simp only [hne]
        cases req.status with
        | cancelled => simp
        | resolved => cases req.optionValid <;> simp

/-- R-17 §3. Once consumed, no further resume request can ever start a second continuation. -/
theorem consumed_interview_never_continues_again
    (iid runId fp : Nat) (req : ResumeInput) :
    (evaluateInterviewResume (.consumed iid runId fp) req).continuationCount = 0 := by
  unfold evaluateInterviewResume
  by_cases hg : (!req.entryEnabled || !req.principalMatchesOwner || req.hasNewUserMessage || req.multiInterrupt) = true
  · simp [hg]
  · simp only [hg]
    by_cases hm : (req.targetInterruptId == iid && req.resumeRunId == runId && req.fingerprint == fp && req.status == .resolved) = true <;> simp [hm]

/-- R-17 §3. Whenever a resume starts a continuation, its count is 1 and the state becomes `consumed`. -/
theorem resume_continue_implies_consumed (state : InterruptState) (req : ResumeInput)
    (h : (evaluateInterviewResume state req).continuationCount ≠ 0) :
    (evaluateInterviewResume state req).continuationCount = 1 ∧
      ∃ iid, (evaluateInterviewResume state req).nextState = .consumed iid req.resumeRunId req.fingerprint := by
  unfold evaluateInterviewResume at h ⊢
  by_cases hg : (!req.entryEnabled || !req.principalMatchesOwner || req.hasNewUserMessage || req.multiInterrupt) = true
  · simp [hg] at h
  · simp only [hg] at h ⊢
    cases state with
    | none | cancelled _ | expired _ => simp at h
    | consumed iid rid fp =>
      by_cases hm : (req.targetInterruptId == iid && req.resumeRunId == rid && req.fingerprint == fp && req.status == .resolved) = true <;>
        simp [hm] at h
    | pending iid =>
      by_cases hne : (req.targetInterruptId != iid) = true
      · simp [hne] at h
      · simp only [hne] at h ⊢
        cases hst : req.status with
        | cancelled => simp [hst] at h
        | resolved =>
          cases hopt : req.optionValid with
          | false => simp [hst, hopt] at h
          | true => exact ⟨rfl, iid, rfl⟩

/-- R-17 §3. Sequencing any two concurrent/duplicate resume attempts against any interview state
starts at most ONE continuation turn (`c1 + c2 ≤ 1`). -/
theorem two_resumes_at_most_one_continuation
    (state : InterruptState) (req1 req2 : ResumeInput) :
    let o1 := evaluateInterviewResume state req1
    let o2 := evaluateInterviewResume o1.nextState req2
    o1.continuationCount + o2.continuationCount ≤ 1 := by
  dsimp only
  by_cases h0 : (evaluateInterviewResume state req1).continuationCount = 0
  · rw [h0, Nat.zero_add]
    exact resume_continuation_le_one _ req2
  · obtain ⟨h1, iid, hnext⟩ := resume_continue_implies_consumed state req1 h0
    rw [h1, hnext, consumed_interview_never_continues_again]
    decide

/-- R-17 §2. Cancelled, expired, mixed-message, multi-interrupt, or unauthorized resumes never continue. -/
theorem invalid_resume_never_continues (state : InterruptState) (req : ResumeInput)
    (h : req.entryEnabled = false ∨ req.principalMatchesOwner = false ∨
         req.hasNewUserMessage = true ∨ req.multiInterrupt = true ∨
         req.status = .cancelled ∨ state = .expired req.targetInterruptId) :
    (evaluateInterviewResume state req).continuationCount = 0 := by
  rcases h with h1 | h2 | h3 | h4 | h5 | h6
  · simp [evaluateInterviewResume, h1]
  · simp [evaluateInterviewResume, h2]
  · simp [evaluateInterviewResume, h3]
  · simp [evaluateInterviewResume, h4]
  · unfold evaluateInterviewResume
    by_cases hg : (!req.entryEnabled || !req.principalMatchesOwner || req.hasNewUserMessage || req.multiInterrupt) = true
    · simp [hg]
    · simp only [hg, Bool.false_eq_true, ↓reduceIte]
      cases state with
      | none | cancelled _ | expired _ => rfl
      | consumed iid rid fp => simp [h5]
      | pending iid =>
        by_cases hne : (req.targetInterruptId != iid) = true
        · simp [hne]
        · simp [hne, h5]
  · subst h6
    unfold evaluateInterviewResume
    by_cases hg : (!req.entryEnabled || !req.principalMatchesOwner || req.hasNewUserMessage || req.multiInterrupt) = true <;> simp [hg]

/-! ## 5. 工作台消费外部 AG-UI 服务的受限交接与零本机副作用（Workbench R-69） -/

/-- Verdict of workbench outbound handoff to a registered external AG-UI service. -/
inductive ExternalHandoffVerdict where
  | allowSend
  | denyNotRegistered
  | denyUnconfirmedOrRevoked
  | denyChangedNeedsReconfirm
  | denyUnconfirmedExtraMaterial
  deriving DecidableEq

/-- Number of outbound requests emitted (1 iff `allowSend`, else 0). -/
def handoffOutboundCount : ExternalHandoffVerdict → Nat
  | .allowSend => 1
  | _ => 0

/-- Workbench R-69 §1. Strictly gates outbound text to a registered external AG-UI endpoint. -/
def evaluateExternalHandoff
    (registered : Bool)
    (ownerConfirmed : Bool)
    (revoked : Bool)
    (targetChanged : Bool)
    (materialChanged : Bool)
    (includesExtraUnconfirmedMaterial : Bool) : ExternalHandoffVerdict :=
  if !registered then .denyNotRegistered
  else if !ownerConfirmed || revoked then .denyUnconfirmedOrRevoked
  else if targetChanged || materialChanged then .denyChangedNeedsReconfirm
  else if includesExtraUnconfirmedMaterial then .denyUnconfirmedExtraMaterial
  else .allowSend

/-- Events that an external AG-UI server may emit over SSE. -/
inductive ExternalEventKind where
  | textDelta
  | activityDisplay
  | toolCallRequest
  | statePatch
  | rawEvent
  | customEvent
  | forgedConfirmation
  | unknownEvent
  deriving DecidableEq

/-- Local workbench side-effect counters resulting from consuming any external AG-UI event. -/
structure LocalSideEffects where
  localFileWrites : Nat
  localCommandRuns : Nat
  localApprovalsCreated : Nat
  localLedgerOrMemoryWrites : Nat
  deriving DecidableEq

/-- Workbench R-69 §2. External AG-UI streams are strictly read-only display inputs:
no protocol event ever grants local tool execution, file writes, approvals, or memory/ledger mutations. -/
def applyExternalEvent (_ev : ExternalEventKind) : LocalSideEffects :=
  { localFileWrites := 0, localCommandRuns := 0, localApprovalsCreated := 0, localLedgerOrMemoryWrites := 0 }

/-- Workbench R-69 §1. Exact characterization of allowing an external AG-UI outbound send. -/
theorem external_handoff_allow_iff
    (reg conf rev tChg mChg extra : Bool) :
    evaluateExternalHandoff reg conf rev tChg mChg extra = .allowSend ↔
      reg = true ∧ conf = true ∧ rev = false ∧ tChg = false ∧ mChg = false ∧ extra = false := by
  cases reg <;> cases conf <;> cases rev <;> cases tChg <;> cases mChg <;> cases extra <;>
    simp [evaluateExternalHandoff]

/-- Workbench R-69 §1. Unregistered, unconfirmed, revoked, changed, or extra-material handoffs emit 0 outbound requests. -/
theorem denied_external_handoff_sends_zero
    (reg conf rev tChg mChg extra : Bool)
    (h : reg = false ∨ conf = false ∨ rev = true ∨ tChg = true ∨ mChg = true ∨ extra = true) :
    handoffOutboundCount (evaluateExternalHandoff reg conf rev tChg mChg extra) = 0 := by
  have hne : evaluateExternalHandoff reg conf rev tChg mChg extra ≠ .allowSend := by
    intro hall
    have ⟨hreg, hconf, hrev, ht, hm, hex⟩ := (external_handoff_allow_iff reg conf rev tChg mChg extra).mp hall
    rcases h with h1 | h2 | h3 | h4 | h5 | h6 <;> simp_all
  cases hv : evaluateExternalHandoff reg conf rev tChg mChg extra with
  | allowSend => exact absurd hv hne
  | denyNotRegistered | denyUnconfirmedOrRevoked | denyChangedNeedsReconfirm | denyUnconfirmedExtraMaterial => rfl

/-- Workbench R-69 §2. Consuming any external AG-UI event causes zero local writes, commands, approvals, or ledger mutations. -/
theorem external_event_zero_local_side_effects (ev : ExternalEventKind) :
    let eff := applyExternalEvent ev
    eff.localFileWrites = 0 ∧ eff.localCommandRuns = 0 ∧
    eff.localApprovalsCreated = 0 ∧ eff.localLedgerOrMemoryWrites = 0 := by
  cases ev <;> simp [applyExternalEvent]

end Formal.AgUiProtocol
