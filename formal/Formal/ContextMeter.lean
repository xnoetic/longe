import Formal.ContextBudget

/-
工作台 S-11 / R-10 (#309)。只证明基准能否复用、增量和输入预算的关系。
提供方报告的真实性、请求前缀比较、分项展示和日志边界另由协议与回放检查。
- 同一来源、模型、已计入内容，且没有整理或撤销，才可沿用最近一次成功输入。
- 固定预留按快照检查。动态路线将本次估计交给 D-111 计算上限，校准不能侵占安全余量。
-/
namespace Formal.ContextMeter

structure Match where
  sameRoute : Bool
  sameModel : Bool
  samePrefix : Bool
  compacted : Bool
  revoked : Bool

def reusable (m : Match) (reported : Nat) : Bool :=
  m.sameRoute && m.sameModel && m.samePrefix && !m.compacted && !m.revoked && reported > 0

def used (m : Match) (reported whole added : Nat) : Nat :=
  if reusable m reported then reported + added else whole

def fits (input limit reserve capacity : Nat) : Bool :=
  decide (input ≤ limit ∧ input + reserve ≤ capacity)

theorem changed_discards_report (m : Match) (reported whole added : Nat)
    (changed : m.sameRoute = false ∨ m.sameModel = false ∨ m.samePrefix = false ∨
               m.compacted = true ∨ m.revoked = true) : used m reported whole added = whole := by
  rcases changed with h | h | h | h | h <;> simp [used, reusable, h]

theorem missing_uses_whole (m : Match) (whole added : Nat) : used m 0 whole added = whole := by
  simp [used, reusable]

theorem anchored_counts_delta (m : Match) (reported a b x y : Nat) (h : reusable m reported)
    (more : x ≤ y) : used m reported a x ≤ used m reported b y := by
  simp [used, h, more]

theorem fits_preserves_reply (input limit reserve capacity : Nat)
    (h : fits input limit reserve capacity) : input + reserve ≤ capacity := by
  exact (of_decide_eq_true h).2

/-- R-10, D-111. If a calibrated request fits, the reported prefix, the new input,
actual reply allowance and safety margin fit in the same window. -/
theorem anchored_budget (m : Match) (reported whole added capacity ceiling : Nat)
    (h : reusable m reported)
    (ok : (ContextBudget.evaluateBudget capacity ceiling (used m reported whole added)).fits) :
    let b := ContextBudget.evaluateBudget capacity ceiling (used m reported whole added)
    b.outputFloor ≤ b.effectiveMaxTokens ∧
    reported + added + b.effectiveMaxTokens + b.safetyMargin ≤ capacity := by
  have room := ContextBudget.fits_implies_within_capacity _ _ _ ok
  refine ⟨ContextBudget.fits_implies_output_at_least_floor _ _ _ ok, ?_⟩
  simpa only [used, if_pos h] using room

/-- S-12 / R-10 (#311). A compacted input contains only its most recent clock.
The active tool set, not the historical permission, governs platform disclosure. -/
def clockProjection (visible compressed latest command : Bool) : String :=
  if !visible || (compressed && !latest) then "omit"
  else if command then "platform" else "time"

theorem compact_drops_old_clock (visible command : Bool) :
    clockProjection visible true false command = "omit" := by simp [clockProjection]

theorem no_command_no_platform (visible compressed latest : Bool) :
    clockProjection visible compressed latest false ≠ "platform" := by
  unfold clockProjection
  split <;> decide

end Formal.ContextMeter
