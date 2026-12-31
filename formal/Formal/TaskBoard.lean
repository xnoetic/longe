/-
Collaboration CR-24..CR-28 · D-105 · #234.
TaskBoard four-column single-writer state machine (strictly distinct from repo `board/board.py`):
- Zero duplicate dispatch for the same card
- Human-exclusive `done` and `todo` (Agent never self-moves)
- Only normal `completed` arms the 4-second debounce; abnormal terminals stay in `doing` with anomaly
- 4-second debounce expiry performs atomic CAS on `session.HeadSeq == completedSeq && !session.TurnRunning`
- Failed `todo -> doing` start atomically rolls back to `todo` with error receipt
- Two-window concurrent operations resolve to one authoritative winner (`rejectedStale` for loser)
- `review -> doing` human rework prioritized without triggering extra auto-fill; `parallel` quota respected
- Git write boards degrade to serial (`effectiveParallel = 1`) when non-Git or worktree creation fails

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/TaskBoard.cs`） | 模型 |
| --- | --- |
| `TaskBoardDecisions.StepCard` | `stepCard` |
| `TaskBoardDecisions.EffectiveParallel` | `effectiveParallel` |
| `TaskBoardDecisions.IsAbnormalTurnEnd` | `isAbnormalTurnEnd` |
| `TaskBoardDecisions.CountDoingQuota` | `countDoingQuota` |

方向前提

* 本模型证明纯状态转换与不变量；真实 `taskboard-v1.json` 原子写入、`writer.lock`、4 秒计时器回调、
  真实 Git Worktree 分配、`[Board context]` 围栏清洗及宿主通道白名单由 `TaskBoardTests`、`TaskBoardHostTests`
  与浏览器端到端测试验证。
* 4 秒防抖时长、标题长度上限等未独立分配 `D-xx` 的工程默认值登记于 `semantics/collaboration/open-questions.md`。
-/
namespace Formal.TaskBoard

inductive Column where
  | todo | doing | review | done
  deriving DecidableEq

inductive TurnEnd where
  | completed | failed | stopped | interrupted | declined | stepLimit | budgetLimit
  deriving DecidableEq

inductive CardOp where
  | startDispatch
  | confirmStarted
  | abortStartFailed
  | turnEnded (endKind : TurnEnd)
  | debounceTick
  | setBlocked
  | clearBlocked
  | humanFollowUp
  | humanMove (target : Column)
  | agentMove (target : Column)
  deriving DecidableEq

structure CardState where
  column : Column
  revision : Nat
  dispatching : Bool
  hasActiveSession : Bool
  pendingReviewSeq : Option Nat
  needsYou : Bool
  anomaly : Bool
  errorReceipt : Bool
  deriving DecidableEq

structure DispatchEnv where
  preauthorized : Bool
  silentFullAccess : Bool
  autoFill : Bool
  doingCount : Nat
  effectiveParallel : Nat
  expectedRev : Nat
  sessionHeadSeq : Nat
  turnRunning : Bool
  deriving DecidableEq

inductive StepOutcome where
  | applied
  | rejectedStale
  | rejectedRoleDenied
  | rejectedAlreadyDispatched
  | rejectedPreauth
  | rejectedQuota
  | rejectedInvalidTransition
  | casAborted
  deriving DecidableEq

structure StepResult where
  outcome : StepOutcome
  card : CardState
  triggersAutoFill : Bool
  deriving DecidableEq

def isAbnormalTurnEnd : TurnEnd → Bool
  | .completed => false
  | .failed | .stopped | .interrupted | .declined | .stepLimit | .budgetLimit => true

/-- CR-28. Effective concurrency cap. Write tasks on non-Git dirs or when worktree creation fails degrade to 1. -/
def effectiveParallel (requested : Nat) (isGitRepo canCreateWorktree isWriteTask : Bool) : Nat :=
  let base := if requested == 0 then 1 else requested
  if !isWriteTask then base
  else if isGitRepo && canCreateWorktree then base
  else 1

def countDoingQuota (cols : List Column) : Nat :=
  cols.filter (· == .doing) |>.length

/-- CR-24..CR-27. Single-writer transition function for one TaskBoard card. -/
def stepCard (s : CardState) (op : CardOp) (env : DispatchEnv) : StepResult :=
  match op with
  | .agentMove _ =>
      ⟨.rejectedRoleDenied, s, false⟩
  | .startDispatch =>
      if env.expectedRev != s.revision then
        ⟨.rejectedStale, s, false⟩
      else if s.dispatching || s.hasActiveSession then
        ⟨.rejectedAlreadyDispatched, s, false⟩
      else if s.column != .todo then
        ⟨.rejectedInvalidTransition, s, false⟩
      else if !env.preauthorized || env.silentFullAccess then
        ⟨.rejectedPreauth, s, false⟩
      else if env.doingCount >= env.effectiveParallel then
        ⟨.rejectedQuota, s, false⟩
      else
        ⟨.applied, { s with
          column := .doing
          revision := s.revision + 1
          dispatching := true
          hasActiveSession := false
          pendingReviewSeq := none
          needsYou := false
          anomaly := false
          errorReceipt := false }, false⟩
  | .confirmStarted =>
      if s.hasActiveSession then
        ⟨.rejectedAlreadyDispatched, s, false⟩
      else if s.column == .doing && s.dispatching then
        ⟨.applied, { s with
          revision := s.revision + 1
          dispatching := false
          hasActiveSession := true
          pendingReviewSeq := none
          anomaly := false }, false⟩
      else
        ⟨.rejectedInvalidTransition, s, false⟩
  | .abortStartFailed =>
      if s.column == .doing && s.dispatching then
        ⟨.applied, { s with
          column := .todo
          revision := s.revision + 1
          dispatching := false
          hasActiveSession := false
          pendingReviewSeq := none
          needsYou := false
          anomaly := false
          errorReceipt := true }, false⟩
      else
        ⟨.rejectedInvalidTransition, s, false⟩
  | .turnEnded endKind =>
      if s.column == .doing && s.hasActiveSession && !s.dispatching then
        match endKind with
        | .completed =>
            ⟨.applied, { s with
              revision := s.revision + 1
              pendingReviewSeq := some env.sessionHeadSeq
              needsYou := false
              anomaly := false }, false⟩
        | _ =>
            ⟨.applied, { s with
              revision := s.revision + 1
              pendingReviewSeq := none
              needsYou := false
              anomaly := true }, false⟩
      else
        ⟨.rejectedInvalidTransition, s, false⟩
  | .debounceTick =>
      match s.column, s.pendingReviewSeq with
      | .doing, some completedSeq =>
          if env.sessionHeadSeq == completedSeq && !env.turnRunning then
            ⟨.applied, { s with
              column := .review
              revision := s.revision + 1
              pendingReviewSeq := none
              needsYou := false
              anomaly := false }, true⟩
          else
            ⟨.casAborted, { s with
              revision := s.revision + 1
              pendingReviewSeq := none }, false⟩
      | _, _ =>
          ⟨.rejectedInvalidTransition, s, false⟩
  | .setBlocked =>
      if s.column == .doing && s.hasActiveSession then
        ⟨.applied, { s with
          revision := s.revision + 1
          pendingReviewSeq := none
          needsYou := true }, false⟩
      else
        ⟨.rejectedInvalidTransition, s, false⟩
  | .clearBlocked =>
      if s.column == .doing && s.needsYou then
        ⟨.applied, { s with
          revision := s.revision + 1
          needsYou := false }, false⟩
      else
        ⟨.rejectedInvalidTransition, s, false⟩
  | .humanFollowUp =>
      if env.expectedRev != s.revision then
        ⟨.rejectedStale, s, false⟩
      else match s.column with
      | .review =>
          ⟨.applied, { s with
            column := .doing
            revision := s.revision + 1
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | .doing =>
          ⟨.applied, { s with
            revision := s.revision + 1
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | _ =>
          ⟨.rejectedInvalidTransition, s, false⟩
  | .humanMove target =>
      if env.expectedRev != s.revision then
        ⟨.rejectedStale, s, false⟩
      else match s.column, target with
      | .doing, .todo =>
          ⟨.applied, { s with
            column := .todo
            revision := s.revision + 1
            dispatching := false
            hasActiveSession := false
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, true⟩
      | .review, .todo =>
          ⟨.applied, { s with
            column := .todo
            revision := s.revision + 1
            dispatching := false
            hasActiveSession := false
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | .review, .doing =>
          if !s.hasActiveSession then ⟨.rejectedInvalidTransition, s, false⟩
          else ⟨.applied, { s with
            column := .doing
            revision := s.revision + 1
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | .review, .done =>
          ⟨.applied, { s with
            column := .done
            revision := s.revision + 1
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | .doing, .done =>
          if s.dispatching then
            ⟨.rejectedInvalidTransition, s, false⟩
          else
            ⟨.applied, { s with
              column := .done
              revision := s.revision + 1
              pendingReviewSeq := none
              needsYou := false
              anomaly := false }, true⟩
      | .todo, .done =>
          ⟨.applied, { s with
            column := .done
            revision := s.revision + 1
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | .done, .todo =>
          ⟨.applied, { s with
            column := .todo
            revision := s.revision + 1
            dispatching := false
            hasActiveSession := false
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | .done, .review =>
          ⟨.applied, { s with
            column := .review
            revision := s.revision + 1
            pendingReviewSeq := none
            needsYou := false
            anomaly := false }, false⟩
      | _, _ =>
          ⟨.rejectedInvalidTransition, s, false⟩

-- ===== Proofs =====

def isUserOp : CardOp → Bool
  | .startDispatch | .humanFollowUp | .humanMove _ => true
  | _ => false

theorem no_duplicate_dispatch_when_active_or_dispatching
    (s : CardState) (env : DispatchEnv)
    (hrev : env.expectedRev = s.revision)
    (hdup : s.dispatching = true ∨ s.hasActiveSession = true) :
    stepCard s .startDispatch env = ⟨.rejectedAlreadyDispatched, s, false⟩ := by
  have hb : (env.expectedRev != s.revision) = false := by simp [hrev]
  rcases hdup with hd | ha
  · simp [stepCard, hb, hd]
  · simp [stepCard, hb, ha]

theorem confirm_started_rejects_duplicate_session
    (s : CardState) (env : DispatchEnv) (hactive : s.hasActiveSession = true) :
    (stepCard s .confirmStarted env).outcome = .rejectedAlreadyDispatched := by
  simp [stepCard, hactive]

theorem agent_cannot_move_to_done (s : CardState) (env : DispatchEnv) :
    stepCard s (.agentMove .done) env = ⟨.rejectedRoleDenied, s, false⟩ := by
  rfl

theorem agent_cannot_move_anywhere (s : CardState) (target : Column) (env : DispatchEnv) :
    stepCard s (.agentMove target) env = ⟨.rejectedRoleDenied, s, false⟩ := by
  rfl

theorem abnormal_turn_end_never_enters_review
    (s : CardState) (endKind : TurnEnd) (env : DispatchEnv)
    (hcol : s.column = .doing)
    (habn : isAbnormalTurnEnd endKind = true) :
    let r := stepCard s (.turnEnded endKind) env
    r.card.column = .doing ∧
    r.card.pendingReviewSeq = none ∨ r.outcome = .rejectedInvalidTransition := by
  cases endKind <;> simp [isAbnormalTurnEnd] at habn
  all_goals
    cases ha : s.hasActiveSession <;> cases hd : s.dispatching <;>
      simp [stepCard, hcol, ha, hd]

theorem abnormal_turn_end_marks_anomaly
    (s : CardState) (endKind : TurnEnd) (env : DispatchEnv)
    (habn : isAbnormalTurnEnd endKind = true)
    (happ : (stepCard s (.turnEnded endKind) env).outcome = .applied) :
    (stepCard s (.turnEnded endKind) env).card.column = .doing ∧
    (stepCard s (.turnEnded endKind) env).card.anomaly = true ∧
    (stepCard s (.turnEnded endKind) env).card.pendingReviewSeq = none := by
  have hcol : s.column = .doing := by
    cases endKind <;> simp [isAbnormalTurnEnd] at habn <;>
      cases hc : s.column <;> cases ha : s.hasActiveSession <;> cases hd : s.dispatching <;>
      simp [stepCard, hc, ha, hd] at happ ⊢
  cases endKind <;> simp [isAbnormalTurnEnd] at habn <;>
    cases ha : s.hasActiveSession <;> cases hd : s.dispatching <;>
    simp [stepCard, hcol, ha, hd] at happ ⊢

theorem completed_turn_end_arms_debounce_not_review
    (s : CardState) (env : DispatchEnv)
    (hcol : s.column = .doing) :
    (stepCard s (.turnEnded .completed) env).card.column = .doing := by
  cases ha : s.hasActiveSession <;> cases hd : s.dispatching <;>
    simp [stepCard, hcol, ha, hd]

theorem debounce_cas_mismatch_aborts
    (s : CardState) (env : DispatchEnv) (completedSeq : Nat)
    (hcol : s.column = .doing)
    (hpend : s.pendingReviewSeq = some completedSeq)
    (hmis : env.sessionHeadSeq ≠ completedSeq ∨ env.turnRunning = true) :
    let r := stepCard s .debounceTick env
    r.outcome = .casAborted ∧ r.card.column = .doing ∧
    r.card.pendingReviewSeq = none ∧ r.triggersAutoFill = false := by
  rcases hmis with hseq | hrun
  · have hb : (env.sessionHeadSeq == completedSeq) = false := by simp [hseq]
    simp [stepCard, hcol, hpend, hb]
  · simp [stepCard, hcol, hpend, hrun]

theorem debounce_enters_review_only_on_exact_cas
    (s : CardState) (env : DispatchEnv)
    (hcol : s.column ≠ .review)
    (hres : (stepCard s .debounceTick env).card.column = .review) :
    s.column = .doing ∧
    (∃ seq, s.pendingReviewSeq = some seq ∧ env.sessionHeadSeq = seq ∧ env.turnRunning = false) ∧
    (stepCard s .debounceTick env).triggersAutoFill = true := by
  cases hc : s.column <;> cases hp : s.pendingReviewSeq <;> simp [stepCard, hc, hp] at hres hcol ⊢
  rename_i seq
  by_cases hcas : env.sessionHeadSeq = seq ∧ env.turnRunning = false
  · rcases hcas with ⟨hs, hr⟩
    simp [hs, hr]
  · by_cases hs : env.sessionHeadSeq = seq
    · have hr : env.turnRunning = true := by
        cases hrt : env.turnRunning
        · exact False.elim (hcas ⟨hs, hrt⟩)
        · rfl
      simp [hs, hr] at hres
    · simp [hs] at hres

theorem start_failure_rolls_back_to_todo_with_receipt
    (s : CardState) (env : DispatchEnv)
    (hcol : s.column = .doing) (hd : s.dispatching = true) :
    let r := stepCard s .abortStartFailed env
    r.outcome = .applied ∧ r.card.column = .todo ∧ r.card.dispatching = false ∧
    r.card.hasActiveSession = false ∧ r.card.errorReceipt = true := by
  simp [stepCard, hcol, hd]

theorem applied_user_op_bumps_revision
    (s : CardState) (op : CardOp) (env : DispatchEnv)
    (huser : isUserOp op = true)
    (happ : (stepCard s op env).outcome = .applied) :
    (stepCard s op env).card.revision = s.revision + 1 := by
  cases op <;> simp [isUserOp] at huser
  case startDispatch =>
    simp only [stepCard] at happ ⊢
    by_cases h1 : (env.expectedRev != s.revision) = true; · simp [h1] at happ
    by_cases h2 : (s.dispatching || s.hasActiveSession) = true; · simp [h1, h2] at happ
    by_cases h3 : (s.column != .todo) = true; · simp [h1, h2, h3] at happ
    by_cases h4 : (!env.preauthorized || env.silentFullAccess) = true; · simp [h1, h2, h3, h4] at happ
    by_cases h5 : env.doingCount >= env.effectiveParallel; · simp [h1, h2, h3, h4, h5] at happ
    simp [h1, h2, h3, h4, h5]
  case humanFollowUp =>
    simp only [stepCard] at happ ⊢
    by_cases h1 : (env.expectedRev != s.revision) = true; · simp [h1] at happ
    cases hc : s.column <;> simp [h1, hc] at happ ⊢
  case humanMove target =>
    simp only [stepCard] at happ ⊢
    by_cases h1 : (env.expectedRev != s.revision) = true; · simp [h1] at happ
    cases hc : s.column <;> cases target <;> simp [h1, hc] at happ ⊢
    all_goals cases hd : s.dispatching <;> cases hs : s.hasActiveSession <;> simp [hd, hs] at happ ⊢

theorem stale_revision_rejects_user_op
    (s : CardState) (op : CardOp) (env : DispatchEnv)
    (huser : isUserOp op = true)
    (hstale : env.expectedRev ≠ s.revision) :
    stepCard s op env = ⟨.rejectedStale, s, false⟩ := by
  have hb : (env.expectedRev != s.revision) = true := by simp [hstale]
  cases op <;> simp [isUserOp] at huser
  · simp [stepCard, hb]
  · simp [stepCard, hb]
  · simp [stepCard, hb]

theorem concurrent_two_windows_single_winner
    (s : CardState) (op1 op2 : CardOp) (env1 env2 : DispatchEnv)
    (hu1 : isUserOp op1 = true) (hu2 : isUserOp op2 = true)
    (hsame : env1.expectedRev = env2.expectedRev)
    (hwin : (stepCard s op1 env1).outcome = .applied) :
    let s1 := (stepCard s op1 env1).card
    stepCard s1 op2 env2 = ⟨.rejectedStale, s1, false⟩ := by
  have hrev1 : env1.expectedRev = s.revision := by
    cases hd : decide (env1.expectedRev = s.revision)
    · have hne : env1.expectedRev ≠ s.revision := by
        intro heq
        simp [heq] at hd
      have hs := stale_revision_rejects_user_op s op1 env1 hu1 hne
      rw [hs] at hwin
      cases hwin
    · simpa using hd
  have hbump : (stepCard s op1 env1).card.revision = s.revision + 1 :=
    applied_user_op_bumps_revision s op1 env1 hu1 hwin
  have hstale2 : env2.expectedRev ≠ (stepCard s op1 env1).card.revision := by omega
  exact stale_revision_rejects_user_op _ op2 env2 hu2 hstale2

theorem rework_from_review_prioritized_without_autofill
    (s : CardState) (env : DispatchEnv)
    (hcol : s.column = .review)
    (hrev : env.expectedRev = s.revision) :
    let r := stepCard s .humanFollowUp env
    r.outcome = .applied ∧ r.card.column = .doing ∧
    r.card.pendingReviewSeq = none ∧ r.triggersAutoFill = false := by
  have hb : (env.expectedRev != s.revision) = false := by simp [hrev]
  simp [stepCard, hcol, hb]

theorem autofill_dispatch_never_exceeds_quota
    (s : CardState) (env : DispatchEnv)
    (hfull : env.doingCount >= env.effectiveParallel) :
    (stepCard s .startDispatch env).outcome ≠ .applied := by
  simp only [stepCard]
  split
  · simp
  split
  · simp
  split
  · simp
  split
  · simp
  · simp [hfull]

theorem preauth_required_and_no_silent_full_access
    (s : CardState) (env : DispatchEnv)
    (hbad : env.preauthorized = false ∨ env.silentFullAccess = true) :
    (stepCard s .startDispatch env).outcome ≠ .applied := by
  simp only [stepCard]
  split
  · simp
  split
  · simp
  split
  · simp
  · rcases hbad with hnp | hsf
    · simp [hnp]
    · simp [hsf]

theorem human_move_todo_to_doing_must_use_dispatch
    (s : CardState) (env : DispatchEnv)
    (hcol : s.column = .todo) (hrev : env.expectedRev = s.revision) :
    stepCard s (.humanMove .doing) env = ⟨.rejectedInvalidTransition, s, false⟩ := by
  have hb : (env.expectedRev != s.revision) = false := by simp [hrev]
  simp [stepCard, hcol, hb]

theorem non_git_or_no_worktree_write_degrades_serial
    (requested : Nat) (isGitRepo canCreateWorktree : Bool)
    (hdeg : isGitRepo = false ∨ canCreateWorktree = false) :
    effectiveParallel requested isGitRepo canCreateWorktree true = 1 := by
  rcases hdeg with hng | hnw
  · simp [effectiveParallel, hng]
  · simp [effectiveParallel, hnw]

theorem done_only_by_human
    (s : CardState) (op : CardOp) (env : DispatchEnv)
    (hnot : s.column ≠ .done)
    (hdone : (stepCard s op env).card.column = .done) :
    op = .humanMove .done := by
  cases op with
  | agentMove target =>
      simp [stepCard] at hdone
      exact False.elim (hnot hdone)
  | startDispatch =>
      simp only [stepCard] at hdone
      by_cases h1 : (env.expectedRev != s.revision) = true; · simp [h1] at hdone; exact False.elim (hnot hdone)
      by_cases h2 : (s.dispatching || s.hasActiveSession) = true; · simp [h1, h2] at hdone; exact False.elim (hnot hdone)
      by_cases h3 : (s.column != .todo) = true; · simp [h1, h2, h3] at hdone; exact False.elim (hnot hdone)
      by_cases h4 : (!env.preauthorized || env.silentFullAccess) = true; · simp [h1, h2, h3, h4] at hdone; exact False.elim (hnot hdone)
      by_cases h5 : env.doingCount >= env.effectiveParallel; · simp [h1, h2, h3, h4, h5] at hdone; exact False.elim (hnot hdone)
      simp [h1, h2, h3, h4, h5] at hdone
  | confirmStarted =>
      simp only [stepCard] at hdone
      by_cases h1 : s.hasActiveSession = true; · simp [h1] at hdone; exact False.elim (hnot hdone)
      by_cases h2 : (s.column == .doing && s.dispatching) = true <;> simp [h1, h2] at hdone <;> exact False.elim (hnot hdone)
  | abortStartFailed =>
      simp only [stepCard] at hdone
      by_cases h1 : (s.column == .doing && s.dispatching) = true
      · simp [h1] at hdone
      · simp [h1] at hdone; exact False.elim (hnot hdone)
  | turnEnded endKind =>
      simp only [stepCard] at hdone
      by_cases h1 : (s.column == .doing && s.hasActiveSession && !s.dispatching) = true
      · cases endKind <;> simp [h1] at hdone <;> exact False.elim (hnot hdone)
      · simp [h1] at hdone; exact False.elim (hnot hdone)
  | debounceTick =>
      cases hc : s.column <;> cases hp : s.pendingReviewSeq <;> simp [stepCard, hc, hp] at hdone hnot
      rename_i seq
      split at hdone <;> cases hdone
  | setBlocked =>
      simp only [stepCard] at hdone
      by_cases h1 : (s.column == .doing && s.hasActiveSession) = true <;> simp [h1] at hdone <;> exact False.elim (hnot hdone)
  | clearBlocked =>
      simp only [stepCard] at hdone
      by_cases h1 : (s.column == .doing && s.needsYou) = true <;> simp [h1] at hdone <;> exact False.elim (hnot hdone)
  | humanFollowUp =>
      simp only [stepCard] at hdone
      by_cases h1 : (env.expectedRev != s.revision) = true
      · simp [h1] at hdone; exact False.elim (hnot hdone)
      · cases hc : s.column <;> simp [h1, hc] at hdone hnot
  | humanMove target =>
      simp only [stepCard] at hdone
      by_cases h1 : (env.expectedRev != s.revision) = true
      · simp [h1] at hdone; exact False.elim (hnot hdone)
      · cases hc : s.column <;> cases target <;> cases hs : s.hasActiveSession <;> simp [h1, hc, hs] at hdone hnot ⊢

-- ===== #380 扩展：三态归属（user / agent / external）、项目匹配、并发名额与兄弟标题过滤 =====

inductive CardOwner where
  | user
  | agent
  | external
  deriving DecidableEq, Repr

structure OwnedCardState where
  owner : CardOwner
  card : CardState
  deriving DecidableEq

structure OwnedDispatchEnv where
  env : DispatchEnv
  projectMatches : Bool
  deriving DecidableEq

/-- CR-25 / CR-27 / R-99. 非 Agent 卡的纯列移动转换：绝不触发派发或会话。 -/
def stepNonAgentCard (card : CardState) (op : CardOp) (env : DispatchEnv) : StepResult :=
  match op with
  | .agentMove _ => ⟨.rejectedRoleDenied, card, false⟩
  | .startDispatch => ⟨.rejectedRoleDenied, card, false⟩
  | .humanMove target =>
      if env.expectedRev != card.revision then
        ⟨.rejectedStale, card, false⟩
      else if card.column == target then
        ⟨.rejectedInvalidTransition, card, false⟩
      else
        ⟨.applied, { card with
          column := target
          revision := card.revision + 1
          dispatching := false
          hasActiveSession := false
          pendingReviewSeq := none
          needsYou := false
          anomaly := false }, false⟩
  | _ => ⟨.rejectedInvalidTransition, card, false⟩

/-- CR-25 / CR-27 / R-99. 三态归属单步转换：非 Agent 卡永不派发，拖入 doing 仅换列且零会话；Agent 卡须项目匹配。 -/
def stepOwnedCard (s : OwnedCardState) (op : CardOp) (oenv : OwnedDispatchEnv) : StepResult :=
  if s.owner == .agent then
    match op with
    | .startDispatch =>
        if !oenv.projectMatches then ⟨.rejectedPreauth, s.card, false⟩
        else stepCard s.card op oenv.env
    | _ => stepCard s.card op oenv.env
  else
    stepNonAgentCard s.card op oenv.env

/-- 对任意操作序列运行归属感知状态机。 -/
def runOwned (s : OwnedCardState) : List (CardOp × OwnedDispatchEnv) → OwnedCardState
  | [] => s
  | (op, env) :: rest =>
      let r := stepOwnedCard s op env
      runOwned { s with card := r.card } rest

/-- CR-27 / R-99. 并发配额只统计 Agent 卡片；user 与 external 卡片停在 doing 不占名额。 -/
def countAgentDoingQuota (cards : List (CardOwner × Column)) : Nat :=
  (cards.filter fun p => p.1 == .agent && p.2 == .doing).length

/-- CR-29 / R-99. `[Board context]` 兄弟标题只包含未完成的 Agent 卡片。 -/
def includeSiblingTitle (owner : CardOwner) (col : Column) : Bool :=
  owner == .agent && col != .done

theorem non_agent_step_never_dispatches
    (s : OwnedCardState) (op : CardOp) (oenv : OwnedDispatchEnv)
    (hnon : s.owner ≠ .agent)
    (hclean : s.card.dispatching = false ∧ s.card.hasActiveSession = false) :
    let r := stepOwnedCard s op oenv
    r.card.dispatching = false ∧ r.card.hasActiveSession = false ∧ r.triggersAutoFill = false := by
  rcases hclean with ⟨hd, ha⟩
  have hne : (s.owner == .agent) = false := by
    cases ho : s.owner <;> simp [ho] at hnon ⊢
  unfold stepOwnedCard
  simp only [hne, Bool.false_eq_true, ↓reduceIte]
  cases op with
  | humanMove target =>
      unfold stepNonAgentCard
      by_cases h1 : (oenv.env.expectedRev != s.card.revision) = true
      · simp [h1, hd, ha]
      · by_cases h2 : (s.card.column == target) = true <;> simp [h1, h2, hd, ha]
  | agentMove _ => simp [stepNonAgentCard, hd, ha]
  | startDispatch => simp [stepNonAgentCard, hd, ha]
  | confirmStarted => simp [stepNonAgentCard, hd, ha]
  | abortStartFailed => simp [stepNonAgentCard, hd, ha]
  | turnEnded _ => simp [stepNonAgentCard, hd, ha]
  | debounceTick => simp [stepNonAgentCard, hd, ha]
  | setBlocked => simp [stepNonAgentCard, hd, ha]
  | clearBlocked => simp [stepNonAgentCard, hd, ha]
  | humanFollowUp => simp [stepNonAgentCard, hd, ha]

theorem non_agent_trace_never_dispatches
    (trace : List (CardOp × OwnedDispatchEnv)) (s : OwnedCardState)
    (hnon : s.owner ≠ .agent)
    (hclean : s.card.dispatching = false ∧ s.card.hasActiveSession = false) :
    let fin := runOwned s trace
    fin.card.dispatching = false ∧ fin.card.hasActiveSession = false := by
  induction trace generalizing s with
  | nil => exact hclean
  | cons head tail ih =>
      rcases head with ⟨op, oenv⟩
      have hstep := non_agent_step_never_dispatches s op oenv hnon hclean
      exact ih { s with card := (stepOwnedCard s op oenv).card } hnon ⟨hstep.1, hstep.2.1⟩

theorem non_agent_never_consumes_quota
    (owner : CardOwner) (col : Column) (rest : List (CardOwner × Column))
    (hnon : owner ≠ .agent) :
    countAgentDoingQuota ((owner, col) :: rest) = countAgentDoingQuota rest := by
  cases owner with
  | agent => exact False.elim (hnon rfl)
  | user => simp [countAgentDoingQuota]
  | external => simp [countAgentDoingQuota]

theorem project_mismatch_rejects_agent_dispatch
    (s : OwnedCardState) (oenv : OwnedDispatchEnv)
    (hagent : s.owner = .agent) (hmis : oenv.projectMatches = false) :
    stepOwnedCard s .startDispatch oenv = ⟨.rejectedPreauth, s.card, false⟩ := by
  unfold stepOwnedCard
  simp [hagent, hmis]

theorem sibling_titles_agent_only (owner : CardOwner) (col : Column)
    (hnon : owner ≠ .agent) :
    includeSiblingTitle owner col = false := by
  cases owner with
  | agent => exact False.elim (hnon rfl)
  | user => rfl
  | external => rfl

end Formal.TaskBoard
