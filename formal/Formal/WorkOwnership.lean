/-
Collaboration CR-1..CR-6 · D-25 · D-26 · D-70 · D-105 · #71.
Work item lease ownership with fencing epochs, idempotent write receipts,
R-3 terminal task handoff preservation, and cross-role atomic budget ledger.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/WorkItemOwnership.cs`、`CrossRoleBudgetLedger.cs`） | 模型 |
| --- | --- |
| `WorkOwnershipDecisions.StepLease` | `stepLease` |
| `WorkOwnershipDecisions.EvaluateLeaseWrite` | `evaluateLeaseWrite` |
| `WorkOwnershipDecisions.CanAccessScope` | `canAccessScope` |
| `WorkOwnershipDecisions.EvaluateHandoff` | `evaluateHandoff` |
| `CrossRoleBudgetDecisions.AtomicReserve` | `atomicReserve` |
| `CrossRoleBudgetDecisions.StepCharge` | `stepCharge` |
| `CrossRoleBudgetDecisions.IsUnsettled` | `isUnsettled` |

方向前提

* `LeaseEpoch` 是单个写入范围上的租约代次，不是宿主 T-15 的应用实例代次。
* `hasPendingUnknown` 表示同目标键在既有 R-7/D-25 `.pending` 目录下存在无有效 `.proof` 回执的占用。
* `watchdogOk = false` 在 `#72` 策略未终局裁定前按保守默认（fail-closed）拒绝新增付费预留。
* 本模型证明纯状态转换与不变量；真实文件系统的原子重命名、目录权限与进程崩溃恢复由 `WorkItemOwnershipTests` 与 `CrossRoleBudgetLedgerTests` 验证。
-/
namespace Formal.WorkOwnership

inductive LeaseState where
  | free | held | expired | released
  deriving DecidableEq

inductive LeaseAction where
  | claim | renew | release | expire | transfer
  deriving DecidableEq

inductive Actor where
  | exec1 | exec2 | supervisor
  deriving DecidableEq

inductive Scope where
  | scopeA | scopeB
  deriving DecidableEq

inductive OpMatch where
  | fresh | sameArgs | diffArgs
  deriving DecidableEq

structure LeaseStepResult where
  accepted : Bool
  state : LeaseState
  epoch : Nat
  holder : Option Actor
  deriving DecidableEq

inductive WriteOutcome where
  | committed
  | replayed
  | rejectedConflict
  | rejectedStaleEpoch
  | rejectedUnheld
  | rejectedUnknownPending
  | rejectedRoleDenied
  deriving DecidableEq

inductive HandoffOutcome where
  | accepted
  | deniedTerminalReopen
  | deniedMissingCheckpoint
  | deniedMissingGrant
  | deniedRole
  deriving DecidableEq

inductive BudgetChargeState where
  | pending
  | settled
  | releasedProvenAbsent
  | unknownAwaitingHuman
  | assumedByHuman
  deriving DecidableEq

inductive BudgetAction where
  | settleActual
  | releaseAbsent
  | markUnknown
  | humanAssume
  | autoReleaseAttempt
  deriving DecidableEq

inductive BudgetReserveOutcome where
  | allowReserve
  | denyInvalidAmount
  | denyRole
  | denyPaused
  | denyExhausted
  deriving DecidableEq

inductive ChargeStepOutcome where
  | toSettled
  | toReleasedAbsent
  | toUnknown
  | toAssumed
  | replayReceipt
  | conflictMismatch
  | denyAutoRelease
  | denyInvalidTransition
  deriving DecidableEq

def isWriter : Actor → Bool
  | .exec1 | .exec2 => true
  | .supervisor => false

/-- CR-1, CR-3. Lease state transition on one write scope with strictly increasing epoch on claim/transfer. -/
def stepLease
    (state : LeaseState) (epoch : Nat) (holder : Option Actor)
    (reqActor : Actor) (reqEpoch : Nat) (action : LeaseAction)
    (humanTakeover : Bool) : LeaseStepResult :=
  match state, action with
  | .free, .claim =>
      if isWriter reqActor then ⟨true, .held, epoch + 1, some reqActor⟩
      else ⟨false, state, epoch, holder⟩
  | .expired, .claim =>
      if isWriter reqActor then ⟨true, .held, epoch + 1, some reqActor⟩
      else ⟨false, state, epoch, holder⟩
  | .released, .claim =>
      if isWriter reqActor then ⟨true, .held, epoch + 1, some reqActor⟩
      else ⟨false, state, epoch, holder⟩
  | .held, .renew =>
      if isWriter reqActor && holder == some reqActor && reqEpoch == epoch then
        ⟨true, .held, epoch, holder⟩
      else ⟨false, state, epoch, holder⟩
  | .held, .release =>
      if holder == some reqActor && reqEpoch == epoch then
        ⟨true, .released, epoch, none⟩
      else ⟨false, state, epoch, holder⟩
  | .held, .expire =>
      ⟨true, .expired, epoch, none⟩
  | .held, .transfer =>
      if humanTakeover && isWriter reqActor && holder != some reqActor && reqEpoch == epoch then
        ⟨true, .held, epoch + 1, some reqActor⟩
      else ⟨false, state, epoch, holder⟩
  | _, _ => ⟨false, state, epoch, holder⟩

/-- CR-1, CR-2, R-7, D-25. Publish-point write gate enforcing role, idempotency, pending lock, holder and epoch. -/
def evaluateLeaseWrite
    (state : LeaseState) (currentEpoch reqEpoch : Nat)
    (holderMatches hasPendingUnknown : Bool)
    (opMatch : OpMatch) (actorCanWrite : Bool) : WriteOutcome :=
  if !actorCanWrite then .rejectedRoleDenied
  else match opMatch with
  | .sameArgs => .replayed
  | .diffArgs => .rejectedConflict
  | .fresh =>
      if hasPendingUnknown then .rejectedUnknownPending
      else if state != .held || !holderMatches then .rejectedUnheld
      else if reqEpoch != currentEpoch then .rejectedStaleEpoch
      else .committed

/-- CR-3. Disjoint scopes never block each other (no global lock). -/
def canAccessScope (heldScope : Scope) (heldState : LeaseState) (targetScope : Scope) : Bool :=
  if heldScope != targetScope then true
  else heldState != .held

/-- CR-4, CR-12, R-3. A terminal task never reopens; handoff requires a new request, valid #64 checkpoint ref and fresh grant. -/
def evaluateHandoff
    (taskTerminal isNewRequest hasValidCheckpoint hasFreshGrant roleCanExecute : Bool) : HandoffOutcome :=
  if !roleCanExecute then .deniedRole
  else if !isNewRequest then .deniedTerminalReopen
  else if !hasValidCheckpoint then .deniedMissingCheckpoint
  else if !hasFreshGrant then .deniedMissingGrant
  else if taskTerminal then .accepted
  else .accepted

/-- CR-5, CR-6. Atomic cross-role budget reservation (requests + tokens). Watchdog down fails closed. -/
def atomicReserve
    (reqLeft tokenLeft reqTokens : Nat)
    (roleOk watchdogOk paused validAttempt : Bool) : BudgetReserveOutcome × Nat × Nat :=
  if !validAttempt || reqTokens == 0 then (.denyInvalidAmount, reqLeft, tokenLeft)
  else if !roleOk then (.denyRole, reqLeft, tokenLeft)
  else if paused || !watchdogOk then (.denyPaused, reqLeft, tokenLeft)
  else if reqLeft == 0 || reqTokens > tokenLeft then (.denyExhausted, reqLeft, tokenLeft)
  else (.allowReserve, reqLeft - 1, tokenLeft - reqTokens)

/-- CR-5, D-26. Settlement state machine for one reserved attempt. Unknown usage never auto-releases. -/
def stepCharge
    (state : BudgetChargeState) (action : BudgetAction)
    (withinReserve receiptMatches humanConfirmed : Bool) : ChargeStepOutcome :=
  match state, action with
  | .pending, .settleActual =>
      if withinReserve && receiptMatches then .toSettled else .conflictMismatch
  | .pending, .releaseAbsent =>
      if receiptMatches then .toReleasedAbsent else .denyAutoRelease
  | .pending, .markUnknown => .toUnknown
  | .unknownAwaitingHuman, .settleActual =>
      if withinReserve && receiptMatches then .toSettled else .conflictMismatch
  | .unknownAwaitingHuman, .humanAssume =>
      if humanConfirmed then .toAssumed else .denyInvalidTransition
  | .unknownAwaitingHuman, .releaseAbsent => .denyAutoRelease
  | .unknownAwaitingHuman, .autoReleaseAttempt => .denyAutoRelease
  | .settled, .settleActual =>
      if receiptMatches then .replayReceipt else .conflictMismatch
  | .assumedByHuman, .humanAssume =>
      if humanConfirmed then .replayReceipt else .conflictMismatch
  | _, .autoReleaseAttempt => .denyAutoRelease
  | _, _ => .denyInvalidTransition

def isUnsettled : BudgetChargeState → Bool
  | .pending | .unknownAwaitingHuman => true
  | .settled | .releasedProvenAbsent | .assumedByHuman => false

-- ===== Proofs =====

theorem held_lease_blocks_competing_claim
    (epoch : Nat) (holder : Option Actor) (reqActor : Actor) (reqEpoch : Nat) (humanTakeover : Bool) :
    (stepLease .held epoch holder reqActor reqEpoch .claim humanTakeover).accepted = false := by
  rfl

theorem supervisor_cannot_claim_lease
    (state : LeaseState) (epoch reqEpoch : Nat) (holder : Option Actor) (humanTakeover : Bool) :
    (stepLease state epoch holder .supervisor reqEpoch .claim humanTakeover).accepted = false := by
  cases state <;> simp [stepLease, isWriter]

theorem expired_then_reclaimed_bumps_epoch
    (epoch : Nat) (reqActor : Actor) (reqEpoch : Nat) (humanTakeover : Bool)
    (hwriter : isWriter reqActor = true) :
    let res := stepLease .expired epoch none reqActor reqEpoch .claim humanTakeover
    res.accepted = true ∧ res.epoch = epoch + 1 ∧ res.epoch > epoch := by
  simp [stepLease, hwriter]

theorem transfer_bumps_epoch_and_replaces_holder
    (epoch : Nat) (holder : Option Actor) (reqActor : Actor) (reqEpoch : Nat)
    (h : (stepLease .held epoch holder reqActor reqEpoch .transfer true).accepted = true) :
    (stepLease .held epoch holder reqActor reqEpoch .transfer true).epoch = epoch + 1 ∧
    (stepLease .held epoch holder reqActor reqEpoch .transfer true).holder = some reqActor := by
  dsimp [stepLease] at h ⊢
  split at h
  · rename_i hcond
    rw [if_pos hcond]
    exact ⟨rfl, rfl⟩
  · simp at h

theorem stale_epoch_write_rejected
    (state : LeaseState) (currentEpoch reqEpoch : Nat) (holderMatches hasPendingUnknown : Bool)
    (hneq : reqEpoch ≠ currentEpoch) :
    evaluateLeaseWrite state currentEpoch reqEpoch holderMatches hasPendingUnknown .fresh true ≠ .committed := by
  unfold evaluateLeaseWrite
  have hb : (reqEpoch != currentEpoch) = true := by simp [hneq]
  cases hasPendingUnknown <;> cases state <;> cases holderMatches <;> simp [hb]

theorem idempotent_replay_returns_original
    (state : LeaseState) (currentEpoch reqEpoch : Nat) (holderMatches hasPendingUnknown : Bool) :
    evaluateLeaseWrite state currentEpoch reqEpoch holderMatches hasPendingUnknown .sameArgs true = .replayed := by
  simp [evaluateLeaseWrite]

theorem same_op_diff_args_rejected
    (state : LeaseState) (currentEpoch reqEpoch : Nat) (holderMatches hasPendingUnknown : Bool) :
    evaluateLeaseWrite state currentEpoch reqEpoch holderMatches hasPendingUnknown .diffArgs true = .rejectedConflict := by
  simp [evaluateLeaseWrite]

theorem pending_unknown_freezes_target
    (state : LeaseState) (currentEpoch reqEpoch : Nat) (holderMatches : Bool) :
    evaluateLeaseWrite state currentEpoch reqEpoch holderMatches true .fresh true = .rejectedUnknownPending := by
  simp [evaluateLeaseWrite]

theorem non_writer_write_denied
    (state : LeaseState) (currentEpoch reqEpoch : Nat) (holderMatches hasPendingUnknown : Bool) (opMatch : OpMatch) :
    evaluateLeaseWrite state currentEpoch reqEpoch holderMatches hasPendingUnknown opMatch false = .rejectedRoleDenied := by
  simp [evaluateLeaseWrite]

theorem disjoint_scopes_do_not_block
    (heldScope targetScope : Scope) (heldState : LeaseState) (h : heldScope ≠ targetScope) :
    canAccessScope heldScope heldState targetScope = true := by
  have hb : (heldScope != targetScope) = true := by simp [h]
  simp [canAccessScope, hb]

theorem handoff_never_reopens_without_new_request
    (hasValidCheckpoint hasFreshGrant roleCanExecute : Bool) :
    evaluateHandoff true false hasValidCheckpoint hasFreshGrant roleCanExecute ≠ .accepted := by
  cases roleCanExecute <;> cases hasValidCheckpoint <;> cases hasFreshGrant <;> simp [evaluateHandoff]

theorem handoff_requires_checkpoint_and_grant
    (taskTerminal isNewRequest hasValidCheckpoint hasFreshGrant roleCanExecute : Bool)
    (h : evaluateHandoff taskTerminal isNewRequest hasValidCheckpoint hasFreshGrant roleCanExecute = .accepted) :
    roleCanExecute = true ∧ isNewRequest = true ∧ hasValidCheckpoint = true ∧ hasFreshGrant = true := by
  cases roleCanExecute <;> cases isNewRequest <;> cases hasValidCheckpoint <;>
    cases hasFreshGrant <;> cases taskTerminal <;> simp [evaluateHandoff] at h ⊢

theorem budget_reserve_conserves_balance
    (reqLeft tokenLeft reqTokens : Nat) (roleOk watchdogOk paused validAttempt : Bool)
    (remReq remTok : Nat)
    (h : atomicReserve reqLeft tokenLeft reqTokens roleOk watchdogOk paused validAttempt =
      (.allowReserve, remReq, remTok)) :
    remReq + 1 = reqLeft ∧ remTok + reqTokens = tokenLeft := by
  unfold atomicReserve at h
  split at h
  · cases h
  split at h
  · cases h
  split at h
  · cases h
  split at h
  · cases h
  · rename_i _ _ _ hnot
    simp at h
    have hreq : reqLeft ≠ 0 := by
      intro h0
      apply hnot
      simp [h0]
    have htok : reqTokens ≤ tokenLeft := by
      cases Nat.lt_or_ge tokenLeft reqTokens with
      | inl hlt =>
          exfalso
          apply hnot
          simp [hlt]
      | inr hle => exact hle
    rcases h with ⟨h1, h2⟩
    constructor <;> omega

theorem last_slot_at_most_one_wins
    (tokenLeft reqTokens1 reqTokens2 : Nat)
    (role1 role2 watchdog1 watchdog2 paused1 paused2 valid1 valid2 : Bool)
    (remReq remTok : Nat)
    (h1 : atomicReserve 1 tokenLeft reqTokens1 role1 watchdog1 paused1 valid1 =
      (.allowReserve, remReq, remTok)) :
    (atomicReserve remReq remTok reqTokens2 role2 watchdog2 paused2 valid2).1 ≠ .allowReserve := by
  have hbal := budget_reserve_conserves_balance 1 tokenLeft reqTokens1 role1 watchdog1 paused1 valid1 remReq remTok h1
  have hzero : remReq = 0 := by omega
  subst hzero
  cases valid2 <;> cases role2 <;> cases paused2 <;> cases watchdog2 <;>
    simp [atomicReserve] <;> split <;> simp

theorem watchdog_down_fail_closed
    (reqLeft tokenLeft reqTokens : Nat) (roleOk paused validAttempt : Bool) :
    (atomicReserve reqLeft tokenLeft reqTokens roleOk false paused validAttempt).1 ≠ .allowReserve := by
  cases validAttempt <;> cases roleOk <;> cases paused <;> simp [atomicReserve] <;> split <;> simp

theorem unknown_usage_never_auto_releases
    (withinReserve receiptMatches humanConfirmed : Bool) :
    stepCharge .unknownAwaitingHuman .autoReleaseAttempt withinReserve receiptMatches humanConfirmed = .denyAutoRelease ∧
    stepCharge .unknownAwaitingHuman .releaseAbsent withinReserve receiptMatches humanConfirmed = .denyAutoRelease := by
  simp [stepCharge]

theorem unknown_usage_stays_unsettled :
    isUnsettled .unknownAwaitingHuman = true ∧ isUnsettled .pending = true := by
  simp [isUnsettled]

theorem settled_receipt_never_double_settles
    (withinReserve receiptMatches humanConfirmed : Bool) :
    stepCharge .settled .settleActual withinReserve receiptMatches humanConfirmed = .replayReceipt ∨
    stepCharge .settled .settleActual withinReserve receiptMatches humanConfirmed = .conflictMismatch := by
  cases receiptMatches <;> simp [stepCharge]

end Formal.WorkOwnership
