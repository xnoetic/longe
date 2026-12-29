/-
Workbench D-111 · R-9 · R-10 · #299 · #300 · #301.
Unified context window budget with dynamic per-request max_tokens, bounded single-step
overflow compaction recovery, and budgeted recent-tail retention.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent.Core/ContextBudgetCore.cs`） | 模型 |
| --- | --- |
| `ContextBudgetCore.DeclaredCeiling` | `declaredCeiling` |
| `ContextBudgetCore.OutputFloor` | `outputFloor` |
| `ContextBudgetCore.SafetyMargin` | `safetyMargin` |
| `ContextBudgetCore.FixedHeadroom` | `fixedHeadroom` |
| `ContextBudgetCore.EffectiveMaxInput` | `effectiveMaxInput` |
| `ContextBudgetCore.EvaluateBudget` | `evaluateBudget` |
| `ContextBudgetCore.OverflowEntryAllowed` | `overflowEntryAllowed` |
| `ContextBudgetCore.DecideOverflowRecovery` | `decideOverflowRecovery` |
| `ContextBudgetCore.ComputeRetainBudgetTokens` | `computeRetainBudgetTokens` |
| `ContextBudgetCore.SelectRetainedTailCount` | `selectRetainedTailCount` |

方向前提

* `capacity = 0` 表示目标模型窗口容量未知；运行时同时拦截负数容量与负数输入估算，本模型在 `Nat` 上证明所有非负情形的算术边界与安全不变量。
* `estimatedInput` 由本机估算器产生，存在与真实提供方分词器之间的误差；`safetyMargin` 覆盖常规保护带，而真实超限由 `#300` 溢出恢复单次兜底。
* `hasSafeBoundary` 与 `RetainRow.safeSplitBefore` 由运行时通过 `ContextView.Balanced` 与审批/提交状态核查产生，本模型证明只要边界标记不安全，算法绝不在该位置切分或发起恢复。
* 本模型不证明外部模型提供方会遵守请求中的 `max_tokens` 字段，也不证明真实计费配额与网络传输可靠性；后者另由回环集成测试核对。
-/
namespace Formal.ContextBudget

def maxDeclaredOutputCap : Nat := 65536
def outputFloorCap : Nat := 2048
def safetyMarginCap : Nat := 4096
def fixedHeadroomCap : Nat := 16384
def maxRetainBudgetTokens : Nat := 32768

/-- D-111 (#299). Declared output ceiling `O = min(declaredMaxOutput, 65536, W)` (at least 1 when `W > 0`). -/
def declaredCeiling (capacity declaredMaxOutput : Nat) : Nat :=
  if capacity = 0 then 0 else max 1 (min declaredMaxOutput (min maxDeclaredOutputCap capacity))

/-- D-111 (#299). Output floor `min(O, min(2048, max(1, W / 4)))`, keeping Anthropic thinking budget >= 1024 on normal windows. -/
def outputFloor (capacity declaredMaxOutput : Nat) : Nat :=
  if capacity = 0 then 0
  else min (declaredCeiling capacity declaredMaxOutput) (min outputFloorCap (max 1 (capacity / 4)))

/-- D-111 (#299). Local token estimator safety margin `min(4096, W / 20)`. -/
def safetyMargin (capacity : Nat) : Nat :=
  if capacity = 0 then 0 else min safetyMarginCap (capacity / 20)

/-- D-111 (#299). Fixed input headroom `min(16384, max(outputFloor + safetyMargin, W / 4))`. -/
def fixedHeadroom (capacity declaredMaxOutput : Nat) : Nat :=
  if capacity = 0 then 0
  else min fixedHeadroomCap (max (outputFloor capacity declaredMaxOutput + safetyMargin capacity) (capacity / 4))

/-- D-111 (#299). Effective input ceiling `min(W * 9 / 10, W - fixedHeadroom)`. -/
def effectiveMaxInput (capacity declaredMaxOutput : Nat) : Nat :=
  if capacity = 0 then 0
  else min (capacity * 9 / 10) (capacity - fixedHeadroom capacity declaredMaxOutput)

structure BudgetEval where
  declaredCeiling : Nat
  outputFloor : Nat
  safetyMargin : Nat
  fixedHeadroom : Nat
  effectiveMaxInput : Nat
  fits : Bool
  effectiveMaxTokens : Nat
  wasClamped : Bool
  deriving DecidableEq

/-- D-111 (#299). Single pure budget evaluation shared by TaskDriver, GroupPicker/GroupTask, and RouteModel. -/
def evaluateBudget (capacity declaredMaxOutput estimatedInput : Nat) : BudgetEval :=
  if capacity = 0 then
    { declaredCeiling := 0
      outputFloor := 0
      safetyMargin := 0
      fixedHeadroom := 0
      effectiveMaxInput := 0
      fits := false
      effectiveMaxTokens := 0
      wasClamped := false }
  else
    let o := declaredCeiling capacity declaredMaxOutput
    let floor := outputFloor capacity declaredMaxOutput
    let margin := safetyMargin capacity
    let headroom := fixedHeadroom capacity declaredMaxOutput
    let maxIn := effectiveMaxInput capacity declaredMaxOutput
    let fits := decide (estimatedInput ≤ maxIn ∧ estimatedInput + margin + floor ≤ capacity)
    let eff := if fits then min o (capacity - estimatedInput - margin) else 0
    let clamped := fits && decide (eff < o)
    { declaredCeiling := o
      outputFloor := floor
      safetyMargin := margin
      fixedHeadroom := headroom
      effectiveMaxInput := maxIn
      fits := fits
      effectiveMaxTokens := eff
      wasClamped := clamped }

inductive OverflowCode where
  | capacityNoOutput
  | truncatedMaxTokens
  | other
  deriving DecidableEq

inductive OverflowDecision where
  | recoverOnce
  | stop
  deriving DecidableEq

/-- D-111 (#300). Only provider-confirmed zero-output CAPACITY or settled TRUNCATED after clamping may enter recovery. -/
def overflowEntryAllowed (code : OverflowCode) (wasClamped settled : Bool) : Bool :=
  match code with
  | .capacityNoOutput => true
  | .truncatedMaxTokens => wasClamped && settled
  | .other => false

/-- D-111 (#300). Decide whether an overflow error may trigger a single safe-boundary compaction retry. -/
def decideOverflowRecovery
    (code : OverflowCode)
    (wasClamped settled alreadyRecovered allowRetry underRetryBudget
     allowsAutomatic cancelled revoked coldRecovery hasSafeBoundary
     compactionSaved postCompactionFits : Bool) : OverflowDecision :=
  if overflowEntryAllowed code wasClamped settled &&
     !alreadyRecovered &&
     allowRetry &&
     underRetryBudget &&
     allowsAutomatic &&
     !cancelled &&
     !revoked &&
     !coldRecovery &&
     hasSafeBoundary &&
     compactionSaved &&
     postCompactionFits
  then .recoverOnce
  else .stop

/-- D-111 (#301). Recent-tail retention token budget `min(effectiveMaxInput * 16 / 100, 32768)`. -/
def computeRetainBudgetTokens (effectiveMaxInput : Nat) : Nat :=
  min (effectiveMaxInput * 16 / 100) maxRetainBudgetTokens

structure RetainRow where
  tokens : Nat
  safeSplitBefore : Bool
  deriving DecidableEq

def tailTokens (rows : List RetainRow) (splitIdx : Nat) : Nat :=
  (rows.drop splitIdx).foldl (fun acc r => acc + r.tokens) 0

def isSafeSplitIndex (rows : List RetainRow) (splitIdx : Nat) : Bool :=
  match rows[splitIdx]? with
  | some row => decide (1 ≤ splitIdx ∧ splitIdx + 2 ≤ rows.length) && row.safeSplitBefore
  | none => false

def searchSafeSplit (rows : List RetainRow) (budgetTokens : Nat) : Nat → Nat → Option Nat
  | _, 0 => none
  | idx, fuel + 1 =>
    if isSafeSplitIndex rows idx && decide (tailTokens rows idx ≤ budgetTokens) then
      some idx
    else
      searchSafeSplit rows budgetTokens (idx + 1) fuel

/-- D-111 (#301). Select how many recent rows to keep verbatim:
- requires at least 3 rows (at least 1 compressible row + at least 2 retained rows),
- falls back to last 2 rows when `budgetTokens = 0` or when even the last 2 rows exceed budget,
- never cuts at an index whose `safeSplitBefore` is false (returns 0 if no safe split exists). -/
def selectRetainedTailCount (rows : List RetainRow) (budgetTokens : Nat) : Nat :=
  if rows.length < 3 then 0
  else if budgetTokens = 0 then
    if isSafeSplitIndex rows (rows.length - 2) then 2 else 0
  else
    match searchSafeSplit rows budgetTokens 1 (rows.length - 2) with
    | some splitIdx => rows.length - splitIdx
    | none => if isSafeSplitIndex rows (rows.length - 2) then 2 else 0

-- ============================================================================
-- Theorems (#299, #300, #301)
-- ============================================================================

theorem unknown_capacity_never_fits (declaredMaxOutput estimatedInput : Nat) :
    (evaluateBudget 0 declaredMaxOutput estimatedInput).fits = false ∧
    (evaluateBudget 0 declaredMaxOutput estimatedInput).effectiveMaxTokens = 0 ∧
    (evaluateBudget 0 declaredMaxOutput estimatedInput).wasClamped = false := by
  simp [evaluateBudget]

theorem fits_implies_output_at_least_floor
    (capacity declaredMaxOutput estimatedInput : Nat)
    (hFits : (evaluateBudget capacity declaredMaxOutput estimatedInput).fits = true) :
    (evaluateBudget capacity declaredMaxOutput estimatedInput).outputFloor ≤
      (evaluateBudget capacity declaredMaxOutput estimatedInput).effectiveMaxTokens := by
  cases capacity with
  | zero =>
    simp [evaluateBudget] at hFits
  | succ w =>
    simp only [evaluateBudget, Nat.succ_ne_zero, ↓reduceIte] at hFits ⊢
    simp only [hFits, ↓reduceIte]
    have hCond : estimatedInput ≤ effectiveMaxInput (w + 1) declaredMaxOutput ∧
        estimatedInput + safetyMargin (w + 1) + outputFloor (w + 1) declaredMaxOutput ≤ w + 1 := by
      simpa [decide_eq_true_eq] using hFits
    have hFloorLeO : outputFloor (w + 1) declaredMaxOutput ≤ declaredCeiling (w + 1) declaredMaxOutput := by
      simp [outputFloor]
      exact Nat.min_le_left _ _
    omega

theorem fits_implies_within_capacity
    (capacity declaredMaxOutput estimatedInput : Nat)
    (hFits : (evaluateBudget capacity declaredMaxOutput estimatedInput).fits = true) :
    estimatedInput +
      (evaluateBudget capacity declaredMaxOutput estimatedInput).effectiveMaxTokens +
      (evaluateBudget capacity declaredMaxOutput estimatedInput).safetyMargin ≤ capacity := by
  cases capacity with
  | zero =>
    simp [evaluateBudget] at hFits
  | succ w =>
    simp only [evaluateBudget, Nat.succ_ne_zero, ↓reduceIte] at hFits ⊢
    simp only [hFits, ↓reduceIte]
    have hCond : estimatedInput ≤ effectiveMaxInput (w + 1) declaredMaxOutput ∧
        estimatedInput + safetyMargin (w + 1) + outputFloor (w + 1) declaredMaxOutput ≤ w + 1 := by
      simpa [decide_eq_true_eq] using hFits
    omega

theorem effective_never_exceeds_declared (capacity declaredMaxOutput estimatedInput : Nat) :
    (evaluateBudget capacity declaredMaxOutput estimatedInput).effectiveMaxTokens ≤
      declaredCeiling capacity declaredMaxOutput := by
  cases capacity with
  | zero =>
    simp [evaluateBudget, declaredCeiling]
  | succ w =>
    simp only [evaluateBudget, Nat.succ_ne_zero, ↓reduceIte]
    split
    · omega
    · exact Nat.zero_le _

theorem effective_never_exceeds_positive_declared
    (capacity declaredMaxOutput estimatedInput : Nat)
    (hPos : 0 < declaredMaxOutput) :
    (evaluateBudget capacity declaredMaxOutput estimatedInput).effectiveMaxTokens ≤ declaredMaxOutput := by
  have h1 := effective_never_exceeds_declared capacity declaredMaxOutput estimatedInput
  cases capacity with
  | zero =>
    simp [declaredCeiling] at h1
    omega
  | succ w =>
    simp only [declaredCeiling, Nat.succ_ne_zero, ↓reduceIte] at h1
    omega

theorem clamped_iff_below_declared (capacity declaredMaxOutput estimatedInput : Nat) :
    (evaluateBudget capacity declaredMaxOutput estimatedInput).wasClamped = true ↔
      (evaluateBudget capacity declaredMaxOutput estimatedInput).fits = true ∧
      (evaluateBudget capacity declaredMaxOutput estimatedInput).effectiveMaxTokens <
        (evaluateBudget capacity declaredMaxOutput estimatedInput).declaredCeiling := by
  cases capacity with
  | zero =>
    simp [evaluateBudget]
  | succ w =>
    simp [evaluateBudget]

theorem unclamped_truncation_always_stops
    (settled alreadyRecovered allowRetry underRetryBudget allowsAutomatic
     cancelled revoked coldRecovery hasSafeBoundary compactionSaved postCompactionFits : Bool) :
    decideOverflowRecovery .truncatedMaxTokens false settled alreadyRecovered allowRetry
      underRetryBudget allowsAutomatic cancelled revoked coldRecovery hasSafeBoundary
      compactionSaved postCompactionFits = .stop := by
  simp [decideOverflowRecovery, overflowEntryAllowed]

theorem second_overflow_in_step_always_stops
    (code : OverflowCode)
    (wasClamped settled allowRetry underRetryBudget allowsAutomatic
     cancelled revoked coldRecovery hasSafeBoundary compactionSaved postCompactionFits : Bool) :
    decideOverflowRecovery code wasClamped settled true allowRetry underRetryBudget
      allowsAutomatic cancelled revoked coldRecovery hasSafeBoundary compactionSaved
      postCompactionFits = .stop := by
  simp [decideOverflowRecovery]

theorem no_saving_never_resends
    (code : OverflowCode)
    (wasClamped settled alreadyRecovered allowRetry underRetryBudget allowsAutomatic
     cancelled revoked coldRecovery hasSafeBoundary postCompactionFits : Bool) :
    decideOverflowRecovery code wasClamped settled alreadyRecovered allowRetry underRetryBudget
      allowsAutomatic cancelled revoked coldRecovery hasSafeBoundary false
      postCompactionFits = .stop := by
  simp [decideOverflowRecovery]

theorem post_compaction_unfit_never_resends
    (code : OverflowCode)
    (wasClamped settled alreadyRecovered allowRetry underRetryBudget allowsAutomatic
     cancelled revoked coldRecovery hasSafeBoundary compactionSaved : Bool) :
    decideOverflowRecovery code wasClamped settled alreadyRecovered allowRetry underRetryBudget
      allowsAutomatic cancelled revoked coldRecovery hasSafeBoundary compactionSaved
      false = .stop := by
  simp [decideOverflowRecovery]

theorem guarded_state_never_recovers
    (code : OverflowCode)
    (wasClamped settled alreadyRecovered allowRetry underRetryBudget allowsAutomatic
     cancelled revoked coldRecovery hasSafeBoundary compactionSaved postCompactionFits : Bool)
    (hGuard :
      cancelled = true ∨ revoked = true ∨ allowsAutomatic = false ∨
      coldRecovery = true ∨ allowRetry = false ∨ underRetryBudget = false ∨
      hasSafeBoundary = false) :
    decideOverflowRecovery code wasClamped settled alreadyRecovered allowRetry underRetryBudget
      allowsAutomatic cancelled revoked coldRecovery hasSafeBoundary compactionSaved
      postCompactionFits = .stop := by
  rcases hGuard with h | h | h | h | h | h | h <;> simp [decideOverflowRecovery, h]

theorem recover_iff
    (code : OverflowCode)
    (wasClamped settled alreadyRecovered allowRetry underRetryBudget allowsAutomatic
     cancelled revoked coldRecovery hasSafeBoundary compactionSaved postCompactionFits : Bool) :
    decideOverflowRecovery code wasClamped settled alreadyRecovered allowRetry underRetryBudget
      allowsAutomatic cancelled revoked coldRecovery hasSafeBoundary compactionSaved
      postCompactionFits = .recoverOnce ↔
      ((code = .capacityNoOutput ∨ (code = .truncatedMaxTokens ∧ wasClamped = true ∧ settled = true)) ∧
       alreadyRecovered = false ∧
       allowRetry = true ∧
       underRetryBudget = true ∧
       allowsAutomatic = true ∧
       cancelled = false ∧
       revoked = false ∧
       coldRecovery = false ∧
       hasSafeBoundary = true ∧
       compactionSaved = true ∧
       postCompactionFits = true) := by
  unfold decideOverflowRecovery
  cases code <;>
    simp [overflowEntryAllowed, Bool.and_eq_true, and_assoc]

theorem retain_budget_bounded (effectiveMaxInput : Nat) :
    computeRetainBudgetTokens effectiveMaxInput ≤ maxRetainBudgetTokens ∧
    computeRetainBudgetTokens effectiveMaxInput ≤ effectiveMaxInput * 16 / 100 := by
  simp only [computeRetainBudgetTokens]
  omega

theorem isSafeSplitIndex_bounds (rows : List RetainRow) (splitIdx : Nat)
    (h : isSafeSplitIndex rows splitIdx = true) :
    1 ≤ splitIdx ∧ splitIdx + 2 ≤ rows.length := by
  simp only [isSafeSplitIndex] at h
  cases hAt : rows[splitIdx]? with
  | none =>
    simp [hAt] at h
  | some row =>
    simp only [hAt, Bool.and_eq_true, decide_eq_true_eq] at h
    exact h.1

theorem searchSafeSplit_sound (rows : List RetainRow) (budgetTokens idx fuel splitIdx : Nat)
    (h : searchSafeSplit rows budgetTokens idx fuel = some splitIdx) :
    isSafeSplitIndex rows splitIdx = true ∧ tailTokens rows splitIdx ≤ budgetTokens := by
  induction fuel generalizing idx with
  | zero =>
    simp [searchSafeSplit] at h
  | succ k ih =>
    simp only [searchSafeSplit] at h
    split at h
    · rename_i hCond
      injection h with hEq
      subst hEq
      simpa [Bool.and_eq_true, decide_eq_true_eq] using hCond
    · exact ih (idx + 1) h

theorem retain_never_splits_unbalanced_boundary
    (rows : List RetainRow) (budgetTokens : Nat)
    (hPos : 0 < selectRetainedTailCount rows budgetTokens) :
    isSafeSplitIndex rows (rows.length - selectRetainedTailCount rows budgetTokens) = true := by
  simp only [selectRetainedTailCount] at hPos ⊢
  split at hPos
  · omega
  · split at hPos
    · split at hPos
      · rename_i hNotLt hBud hSafe
        simp only [hNotLt, ↓reduceIte, hBud, hSafe]
      · omega
    · rename_i hNotLt hBud
      simp only [hNotLt, ↓reduceIte, hBud]
      cases hSearch : searchSafeSplit rows budgetTokens 1 (rows.length - 2) with
      | none =>
        simp only [hSearch] at hPos ⊢
        split at hPos
        · rename_i hSafe
          simp only [hSafe, ↓reduceIte]
        · omega
      | some splitIdx =>
        have hSound := searchSafeSplit_sound rows budgetTokens 1 (rows.length - 2) splitIdx hSearch
        have hBounds := isSafeSplitIndex_bounds rows splitIdx hSound.1
        have hSub : rows.length - (rows.length - splitIdx) = splitIdx := by omega
        rw [hSub]
        exact hSound.1

end Formal.ContextBudget
