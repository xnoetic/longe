/-
Harness protocol enhancements (#60–#64) under workbench R-2, R-3, R-5, R-6, R-7 and R-10.

## 实现到模型的映射表

| 实现 (`runtime/workbench/Longe.Agent/HarnessProtocol.cs`) | 模型 (`Formal.HarnessProtocol`) | 规则 / 议题 |
| --- | --- | --- |
| `HarnessDecisions.StepTurnEvent` | `stepTurnEvent` | R-3 · #60 回合规范终态与代次隔离 |
| `HarnessDecisions.StepResource` | `stepResource` | R-3 / R-7 · #61 执行资源终态与证据 |
| `HarnessDecisions.AttachCursor` | `attachCursor` | R-3 · #61 单调输出游标与重新附着 |
| `HarnessDecisions.StepGrant` | `stepGrant` | R-6 / R-7 · #62 统一授权来源与一次性消费 |
| `HarnessDecisions.EvaluateCapability` | `evaluateCapability` | R-3 / R-6 / R-10 · #63 能力快照与安全降级 |
| `HarnessDecisions.EvaluateCheckpoint` | `evaluateCheckpoint` | R-5 / R-10 · #64 单回合分段检查点边界与收益 |
| `ContractProjectionDecisions.EvaluateContractProjection` | `evaluateContractProjection` | R-5 / R-10 · #64 宿主权威契约账本投影与撤权/出域门禁 |
| `ContractProjectionDecisions.EffectiveVerifyPass` | `effectiveVerifyPass` | R-10 · #64 摘要模型不可覆写宿主未过验证结论 |

## 方向前提

- `sameGeneration`、`hasEvidence`、`bindingsValid`、`contextKnown`、`toolsBalanced`、`freshState` 等布尔输入
  由可信宿主与单写入者日志经哈希链、代次门禁、文件版本校验和授权修订比对后产生，不由模型或普通页面提供。
- 密码学摘要、文件原子替换、跨进程独占锁、操作系统符号链接/硬链接防护与网络中断时序由单元测试与故障回放验证，
  不在本离散状态机模型覆盖范围内。
-/
namespace Formal.HarnessProtocol

/-! ### #60 回合规范终态与代次隔离 -/

inductive TurnStage where
  | empty | accepted | running | waiting | stopping | terminal
  deriving DecidableEq

inductive TurnEventKind where
  | accept | start | execute | stop | terminal | lateReconcile
  deriving DecidableEq

inductive TurnVerdict where
  | allow | reconcileOnly | deny
  deriving DecidableEq

/-- R-3 / #60. A turn admits execution only while running in its bound generation,
reaches a canonical terminal state at most once, and allows late reconciliation
only as non-mutating evidence after terminalization. -/
def stepTurnEvent (stage : TurnStage) (kind : TurnEventKind) (sameGeneration : Bool) : TurnVerdict :=
  match kind with
  | .lateReconcile =>
    match stage with
    | .terminal => .reconcileOnly
    | _ => .deny
  | _ =>
    if !sameGeneration then .deny
    else match stage, kind with
      | .empty, .accept => .allow
      | .accepted, .start => .allow
      | .running, .execute => .allow
      | .accepted, .stop | .running, .stop | .waiting, .stop => .allow
      | .accepted, .terminal | .running, .terminal | .waiting, .terminal | .stopping, .terminal => .allow
      | _, _ => .deny

theorem stale_generation_never_allows (stage : TurnStage) (kind : TurnEventKind) :
    stepTurnEvent stage kind false ≠ .allow := by
  cases stage <;> cases kind <;> decide

theorem terminal_turn_never_allows (kind : TurnEventKind) (sameGen : Bool) :
    stepTurnEvent .terminal kind sameGen ≠ .allow := by
  cases kind <;> cases sameGen <;> decide

theorem no_execution_without_acceptance (sameGen : Bool) :
    stepTurnEvent .empty .execute sameGen = .deny := by
  cases sameGen <;> rfl

theorem late_reconcile_only_on_terminal (stage : TurnStage) (sameGen : Bool) :
    stepTurnEvent stage .lateReconcile sameGen = .reconcileOnly ↔ stage = .terminal := by
  cases stage <;> cases sameGen <;> decide

/-! ### #61 执行资源生命周期与单调输出游标 -/

inductive ResourceState where
  | registered | running | stopping | cancelledBeforeStart | completed | failed | stopped | unknown
  deriving DecidableEq

inductive ResourceAction where
  | start | stop | complete | fail | halt | loseReceipt | cancelBeforeStart
  deriving DecidableEq

inductive ResourceOutcome where
  | next (state : ResourceState)
  | replayed
  | conflict
  | denied
  deriving DecidableEq

/-- R-3 / R-7 / #61. Completion requires authoritative evidence; duplicate identical
completion replays without new effects; conflicting completion never overwrites an
already-settled terminal resource; stale generations are always denied. -/
def stepResource (state : ResourceState) (action : ResourceAction)
    (hasEvidence sameGeneration : Bool) : ResourceOutcome :=
  if !sameGeneration then .denied
  else match state, action with
    | .registered, .start => .next .running
    | .registered, .cancelBeforeStart => .next .cancelledBeforeStart
    | .registered, .loseReceipt => .next .unknown
    | .running, .stop => .next .stopping
    | .running, .complete => if hasEvidence then .next .completed else .denied
    | .running, .fail => .next .failed
    | .running, .loseReceipt => .next .unknown
    | .stopping, .halt => if hasEvidence then .next .stopped else .next .unknown
    | .stopping, .complete => if hasEvidence then .next .completed else .denied
    | .stopping, .fail => .next .failed
    | .stopping, .loseReceipt => .next .unknown
    | .unknown, .complete => if hasEvidence then .next .completed else .denied
    | .unknown, .fail => if hasEvidence then .next .failed else .denied
    | .completed, .complete => if hasEvidence then .replayed else .denied
    | .completed, .fail => if hasEvidence then .conflict else .denied
    | .failed, .fail => if hasEvidence then .replayed else .denied
    | .failed, .complete => if hasEvidence then .conflict else .denied
    | .stopped, .complete | .stopped, .fail => if hasEvidence then .conflict else .denied
    | .cancelledBeforeStart, .complete | .cancelledBeforeStart, .fail =>
        if hasEvidence then .conflict else .denied
    | _, _ => .denied

def applyResource (s : ResourceState) (ev : ResourceAction × Bool × Bool) : ResourceState :=
  match stepResource s ev.1 ev.2.1 ev.2.2 with
  | .next s' => s'
  | _ => s

theorem resource_stale_generation_denied (s : ResourceState) (a : ResourceAction) (ev : Bool) :
    stepResource s a ev false = .denied := by
  cases s <;> cases a <;> cases ev <;> rfl

theorem resource_complete_requires_evidence (s : ResourceState) (a : ResourceAction) (ev gen : Bool)
    (h : stepResource s a ev gen = .next .completed) :
    ev = true ∧ gen = true := by
  cases s <;> cases a <;> cases ev <;> cases gen <;> simp_all [stepResource]

theorem resource_unknown_never_restarts (ev gen : Bool) :
    stepResource .unknown .start ev gen = .denied := by
  cases ev <;> cases gen <;> rfl

theorem resource_completed_never_overwritten (es : List (ResourceAction × Bool × Bool)) :
    es.foldl applyResource .completed = .completed := by
  induction es with
  | nil => rfl
  | cons e rest ih =>
    have stay : applyResource .completed e = .completed := by
      rcases e with ⟨a, ev, gen⟩
      cases a <;> cases ev <;> cases gen <;> rfl
    rw [List.foldl_cons, stay, ih]

theorem resource_halt_without_evidence_is_unknown :
    stepResource .stopping .halt false true = .next .unknown := rfl

inductive CursorRelation where
  | behind | inRange | ahead
  deriving DecidableEq

inductive AttachOutcome where
  | delta | snapshotResync | rejectedGeneration
  deriving DecidableEq

/-- #61. Reattaching with an out-of-range or mismatched-attempt cursor always forces
an explicit snapshot resync rather than silently skipping output. -/
def attachCursor (rel : CursorRelation) (sameGeneration sameAttempt : Bool) : AttachOutcome :=
  if !sameGeneration then .rejectedGeneration
  else if !sameAttempt then .snapshotResync
  else match rel with
    | .inRange => .delta
    | .behind | .ahead => .snapshotResync

theorem attach_stale_generation_rejected (rel : CursorRelation) (sameAttempt : Bool) :
    attachCursor rel false sameAttempt = .rejectedGeneration := by
  cases rel <;> cases sameAttempt <;> rfl

theorem attach_delta_iff_exact (rel : CursorRelation) (sameGen sameAttempt : Bool) :
    attachCursor rel sameGen sameAttempt = .delta ↔
      rel = .inRange ∧ sameGen = true ∧ sameAttempt = true := by
  cases rel <;> cases sameGen <;> cases sameAttempt <;> decide

/-! ### #62 统一授权来源与一次性凭证消费 -/

inductive GrantState where
  | pending | approved | rejected | expired | revoked | consumed
  deriving DecidableEq

inductive GrantAction where
  | approve | reject | consume | revoke | expire
  deriving DecidableEq

inductive GrantOutcome where
  | next (state : GrantState)
  | replayed
  | conflict
  | denied
  deriving DecidableEq

/-- R-6 / R-7 / #62. Approval, single-use consumption and publication are separate facts.
Same-decision replay returns the original receipt without re-consuming; opposite decision
conflicts; consumption requires an approved grant with all bindings valid and succeeds at most once. -/
def stepGrant (state : GrantState) (action : GrantAction) (bindingsValid : Bool) : GrantOutcome :=
  match state, action with
  | .pending, .approve => if bindingsValid then .next .approved else .denied
  | .pending, .reject => if bindingsValid then .next .rejected else .denied
  | .pending, .revoke => .next .revoked
  | .pending, .expire => .next .expired
  | .approved, .approve => if bindingsValid then .replayed else .denied
  | .approved, .reject => .conflict
  | .approved, .consume => if bindingsValid then .next .consumed else .denied
  | .approved, .revoke => .next .revoked
  | .approved, .expire => .next .expired
  | .rejected, .reject => if bindingsValid then .replayed else .denied
  | .rejected, .approve => .conflict
  | .consumed, .approve => if bindingsValid then .replayed else .denied
  | .consumed, .reject => .conflict
  | _, _ => .denied

def applyGrant (s : GrantState) (ev : GrantAction × Bool) : GrantState :=
  match stepGrant s ev.1 ev.2 with
  | .next s' => s'
  | _ => s

theorem grant_consume_requires_approved_and_valid (s : GrantState) (a : GrantAction) (v : Bool)
    (h : stepGrant s a v = .next .consumed) :
    s = .approved ∧ a = .consume ∧ v = true := by
  cases s <;> cases a <;> cases v <;> simp_all [stepGrant]

theorem grant_consumed_stays_consumed (es : List (GrantAction × Bool)) :
    es.foldl applyGrant .consumed = .consumed := by
  induction es with
  | nil => rfl
  | cons e rest ih =>
    have stay : applyGrant .consumed e = .consumed := by
      rcases e with ⟨a, v⟩
      cases a <;> cases v <;> rfl
    rw [List.foldl_cons, stay, ih]

theorem grant_consumed_never_reconsumes (es : List (GrantAction × Bool)) (v : Bool) :
    stepGrant (es.foldl applyGrant .consumed) .consume v = .denied := by
  rw [grant_consumed_stays_consumed]
  cases v <;> rfl

theorem grant_revoked_or_expired_never_consumes (s : GrantState) (h : s = .revoked ∨ s = .expired)
    (es : List (GrantAction × Bool)) (v : Bool) :
    stepGrant (es.foldl applyGrant s) .consume v = .denied := by
  have stay : ∀ t : GrantState, (t = .revoked ∨ t = .expired) →
      ∀ xs : List (GrantAction × Bool), xs.foldl applyGrant t = t := by
    intro t ht xs
    induction xs with
    | nil => rfl
    | cons e rest ih =>
      have one : applyGrant t e = t := by
        rcases ht with rfl | rfl <;> rcases e with ⟨a, b⟩ <;> cases a <;> cases b <;> rfl
      rw [List.foldl_cons, one, ih]
  rw [stay s h es]
  rcases h with rfl | rfl <;> cases v <;> rfl

theorem grant_first_decision_wins :
    stepGrant .approved .reject true = .conflict ∧
    stepGrant .rejected .approve true = .conflict ∧
    stepGrant .approved .approve true = .replayed ∧
    stepGrant .rejected .reject true = .replayed := by
  decide

/-! ### #63 能力快照冻结与显式降级 -/

inductive Availability where
  | available | limited | unavailable
  deriving DecidableEq

inductive Verification where
  | unverified | verified | failed
  deriving DecidableEq

inductive RequestedAction where
  | pureChat | readMaterial | writeDocument | compact | fork | cancel
  deriving DecidableEq

inductive DegradationOutcome where
  | allow | allowDegraded | deny
  deriving DecidableEq

/-- R-3 / R-6 / #63. Declared availability is separated from verification evidence.
Write side-effects require both `available` and `verified`; unknown context blocks
model-bound sends; cancellation without available proof degrades rather than claiming stopped. -/
def evaluateCapability (avail : Availability) (ver : Verification)
    (action : RequestedAction) (contextKnown : Bool) : DegradationOutcome :=
  match action with
  | .pureChat =>
    if !contextKnown || ver == .failed then .deny
    else match avail with
      | .available => .allow
      | .limited | .unavailable => .allowDegraded
  | .readMaterial =>
    if !contextKnown || ver == .failed then .deny
    else match avail with
      | .available => .allow
      | .limited => .allowDegraded
      | .unavailable => .deny
  | .writeDocument =>
    if contextKnown && avail == .available && ver == .verified then .allow else .deny
  | .compact | .fork =>
    if ver == .failed then .deny
    else match avail with
      | .available => .allow
      | .limited => .allowDegraded
      | .unavailable => .deny
  | .cancel =>
    if avail == .available && ver != .failed then .allow else .allowDegraded

theorem unverified_or_failed_never_authorizes_write (avail : Availability) (ver : Verification)
    (ctx : Bool) (h : ver ≠ .verified) :
    evaluateCapability avail ver .writeDocument ctx = .deny := by
  cases avail <;> cases ver <;> cases ctx <;> simp_all [evaluateCapability]

theorem unknown_context_blocks_model_actions (avail : Availability) (ver : Verification)
    (act : RequestedAction)
    (h : act = .pureChat ∨ act = .readMaterial ∨ act = .writeDocument) :
    evaluateCapability avail ver act false = .deny := by
  rcases h with rfl | rfl | rfl <;> cases avail <;> cases ver <;> rfl

theorem cancel_without_available_degrades (avail : Availability) (ver : Verification)
    (ctx : Bool) (h : avail ≠ .available) :
    evaluateCapability avail ver .cancel ctx = .allowDegraded := by
  cases avail <;> cases ver <;> cases ctx <;> simp_all [evaluateCapability]

theorem non_streaming_chat_degrades_safely (ver : Verification) (h : ver ≠ .failed) :
    evaluateCapability .unavailable ver .pureChat true = .allowDegraded := by
  cases ver <;> simp_all [evaluateCapability]

/-! ### #64 单回合分段检查点安全边界与收益门禁 -/

inductive CheckpointVerdict where
  | commit | rejectBoundary | rejectStale | rejectLoopLimit | rejectNoGain | rejectCapacity
  deriving DecidableEq

/-- R-5 / R-10 / #64. An intra-turn checkpoint may commit only at a closed tool and
approval boundary with unchanged history/permission/generation, bounded retries,
real token/byte savings, and fit within the target model window. -/
def evaluateCheckpoint (toolsBalanced noPendingApproval noActiveIssuing
    freshState sufficientGain fitsWindow underLoopLimit : Bool) : CheckpointVerdict :=
  if !toolsBalanced || !noPendingApproval || !noActiveIssuing then .rejectBoundary
  else if !freshState then .rejectStale
  else if !underLoopLimit then .rejectLoopLimit
  else if !sufficientGain then .rejectNoGain
  else if !fitsWindow then .rejectCapacity
  else .commit

theorem checkpoint_commit_iff_all_safe (tb np ni fr sg fw ul : Bool) :
    evaluateCheckpoint tb np ni fr sg fw ul = .commit ↔
      tb = true ∧ np = true ∧ ni = true ∧ fr = true ∧ sg = true ∧ fw = true ∧ ul = true := by
  cases tb <;> cases np <;> cases ni <;> cases fr <;> cases sg <;> cases fw <;> cases ul <;> decide

theorem checkpoint_unsafe_boundary_rejected (tb np ni fr sg fw ul : Bool)
    (h : tb = false ∨ np = false ∨ ni = false) :
    evaluateCheckpoint tb np ni fr sg fw ul = .rejectBoundary := by
  cases tb <;> cases np <;> cases ni <;> cases fr <;> cases sg <;> cases fw <;> cases ul <;>
    simp_all [evaluateCheckpoint]

theorem checkpoint_stale_state_never_commits (tb np ni sg fw ul : Bool) :
    evaluateCheckpoint tb np ni false sg fw ul ≠ .commit := by
  cases tb <;> cases np <;> cases ni <;> cases sg <;> cases fw <;> cases ul <;> decide

theorem checkpoint_no_gain_or_loop_limit_never_commits (tb np ni fr sg fw ul : Bool)
    (h : sg = false ∨ ul = false) :
    evaluateCheckpoint tb np ni fr sg fw ul ≠ .commit := by
  cases tb <;> cases np <;> cases ni <;> cases fr <;> cases sg <;> cases fw <;> cases ul <;>
    simp_all [evaluateCheckpoint]

/-! ### #64 宿主权威契约与未结清账状态外置投影 -/

inductive ContractProjectionVerdict where
  | projectAuthoritative | projectEmpty | blockedRevoked | blockedEgress
  deriving DecidableEq

/-- R-5 / R-10 / #64. Host-projected contract and unresolved ledger state is gated by
live authorization and egress watermark, and never altered by summarizer claims. -/
def evaluateContractProjection (hasActiveContract hasUnverifiedWrites hasUnresolvedDefects
    grantValid egressAllowed _summarizerClaimedPass : Bool) : ContractProjectionVerdict :=
  if !grantValid then .blockedRevoked
  else if !egressAllowed then .blockedEgress
  else if hasActiveContract || hasUnverifiedWrites || hasUnresolvedDefects then .projectAuthoritative
  else .projectEmpty

/-- R-10 / #64. Model summarizer text can never turn a host-unverified check into a pass. -/
def effectiveVerifyPass (hostVerified _summarizerClaimedPass : Bool) : Bool :=
  hostVerified

theorem summarizer_cannot_forge_contract_pass (claimed : Bool) :
    effectiveVerifyPass false claimed = false := by
  cases claimed <;> rfl

theorem revoked_contract_projection_blocked (hc uw ud eg sc : Bool) :
    evaluateContractProjection hc uw ud false eg sc = .blockedRevoked := by
  cases hc <;> cases uw <;> cases ud <;> cases eg <;> cases sc <;> rfl

theorem egress_exceeded_contract_projection_blocked (hc uw ud sc : Bool) :
    evaluateContractProjection hc uw ud true false sc = .blockedEgress := by
  cases hc <;> cases uw <;> cases ud <;> cases sc <;> rfl

theorem contract_projection_ignores_summarizer_claim (hc uw ud gv eg : Bool) :
    evaluateContractProjection hc uw ud gv eg true =
      evaluateContractProjection hc uw ud gv eg false := by
  cases hc <;> cases uw <;> cases ud <;> cases gv <;> cases eg <;> rfl

theorem active_ledger_projects_authoritative_iff_authorized (hc uw ud gv eg sc : Bool) :
    evaluateContractProjection hc uw ud gv eg sc = .projectAuthoritative ↔
      gv = true ∧ eg = true ∧ (hc = true ∨ uw = true ∨ ud = true) := by
  cases hc <;> cases uw <;> cases ud <;> cases gv <;> cases eg <;> cases sc <;> decide

end Formal.HarnessProtocol
