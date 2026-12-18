/-
# Skill Export Pending Journal Recovery, Alias Observation & Discovery Budget

## 1. Corresponding C# Files & Member Anchors
- `src/Longe.Skill.Library.Local/LocalSkillExports.cs`
  - `LocalSkillExports.ExportAsync` (lines 48–52) / `RemoveAsync` (lines 86–89) /
    `RecoverAsync` (lines 103–106), all resuming the journal via `ContinueAsync` (lines 113–151)
  - `LocalSkillExports.ObserveAsync` (lines 154–157)
  - `LocalSkillExports.MatchesAsync` (lines 208–209) / `VerifyAsync` (lines 210–215)
- `src/Longe.Skill.Library.Local/LocalSkillDiscovery.cs`
  - `LocalSkillDiscovery.ScanCoreAsync` (lines 48–132, including its local function `Visit`)

## 2. Modeling Assumptions
- A skill export target path holds an optional content digest (`targetContent : Option Nat`),
  alongside an optional retired backup (`retiredContent : Option Nat`) and an authoritative
  `exports.json` state (`installedDigest : Option Nat`, `pending : Option PendingOp`).
- External edits are never silently overwritten: any mutation or recovery step checks whether the
  on-disk target digest matches the expected managed digest before retiring or overwriting it.
- On case-insensitive filesystems (macOS/Windows), alias comparison in `ObserveAsync` uses
  case-insensitive equality (`normalizeAlias`), matching `ValidateAlias`.
- In `LocalSkillDiscovery.ScanCoreAsync`, only root directories (`depth = 0`) increment
  `visitedEntries` upon entering `Visit`, because child directories (`depth > 0`) were already
  counted when their parent enumerated `entries.Length`.

## 3. What Is Abstracted Away
- Directory traversal symlinks, POSIX permissions (`0700`/`0600`), and JSON serialization.
- Concrete SHA-256 content hashes (modeled as `Nat` digests).
-/

namespace LongeFormal.Skills

/-- Pending journal operation in `exports.json` (`SkillExportPending`). -/
inductive PendingAction where
  | exportSkill (expectedOld : Option Nat) (candidateDigest : Nat)
  | removeSkill (expectedOld : Nat)
  deriving DecidableEq, Repr

/-- Export target and journal state for a single `(project, target, alias)` slot. -/
structure ExportSlotState where
  installedDigest : Option Nat
  targetOnDisk : Option Nat
  retiredOnDisk : Option Nat
  pending : Option PendingAction
  deriving DecidableEq, Repr

/-- Result of attempting an export or recovery step. -/
inductive StepResult (α : Type) where
  | ok (value : α)
  | conflict
  deriving DecidableEq, Repr

/-- Recover a pending journal operation (`LocalSkillExports.ContinueAsync`),
    refusing with `.conflict` if an external edit modified `targetOnDisk` away from
    both the old installed digest and the new candidate digest. -/
def recoverSlot (s : ExportSlotState) : StepResult ExportSlotState :=
  match s.pending with
  | none => .ok s
  | some (.exportSkill expectedOld candidate) =>
      if s.targetOnDisk == some candidate then
        .ok { installedDigest := some candidate
              targetOnDisk := some candidate
              retiredOnDisk := none
              pending := none }
      else if s.targetOnDisk == expectedOld then
        .ok { installedDigest := some candidate
              targetOnDisk := some candidate
              retiredOnDisk := none
              pending := none }
      else if s.targetOnDisk == none && s.retiredOnDisk == expectedOld then
        .ok { installedDigest := some candidate
              targetOnDisk := some candidate
              retiredOnDisk := none
              pending := none }
      else
        .conflict
  | some (.removeSkill expectedOld) =>
      if s.targetOnDisk == none then
        .ok { installedDigest := none
              targetOnDisk := none
              retiredOnDisk := none
              pending := none }
      else if s.targetOnDisk == some expectedOld then
        .ok { installedDigest := none
              targetOnDisk := none
              retiredOnDisk := none
              pending := none }
      else
        .conflict

/-- External winner preservation (`Recovery_preserves_an_external_winner_after_old_export_was_retired`):
    if `targetOnDisk` holds an external edit `ext` distinct from both `expectedOld` and `candidate`,
    `recoverSlot` returns `.conflict` and never overwrites `targetOnDisk`. -/
theorem recover_preserves_external_edit_on_export
    (s : ExportSlotState) (expectedOld : Option Nat) (candidate ext : Nat)
    (hPending : s.pending = some (.exportSkill expectedOld candidate))
    (hDisk : s.targetOnDisk = some ext)
    (hNotCand : ext ≠ candidate)
    (hNotOld : some ext ≠ expectedOld) :
    recoverSlot s = .conflict := by
  unfold recoverSlot
  rw [hPending, hDisk]
  have h1 : (some ext == some candidate) = false := by
    simp [hNotCand]
  have h2 : (some ext == expectedOld) = false := by
    cases expectedOld with
    | none => rfl
    | some old =>
      have hNe : ext ≠ old := fun h => hNotOld (by rw [h])
      simp [hNe]
  simp [h1, h2]

/-- External edit preservation during removal recovery: if `targetOnDisk` holds `ext ≠ expectedOld`,
    `recoverSlot` returns `.conflict`. -/
theorem recover_preserves_external_edit_on_remove
    (s : ExportSlotState) (expectedOld ext : Nat)
    (hPending : s.pending = some (.removeSkill expectedOld))
    (hDisk : s.targetOnDisk = some ext)
    (hNotOld : ext ≠ expectedOld) :
    recoverSlot s = .conflict := by
  unfold recoverSlot
  rw [hPending, hDisk]
  have h1 : (some ext == some expectedOld) = false := by
    simp [hNotOld]
  simp [h1]

/-- When `recoverSlot` succeeds with `.ok s'`, the pending journal entry is cleared (`s'.pending = none`). -/
theorem recoverSlot_clears_pending (s s' : ExportSlotState)
    (hOk : recoverSlot s = .ok s') :
    s'.pending = none := by
  unfold recoverSlot at hOk
  cases hp : s.pending with
  | none =>
    rw [hp] at hOk
    dsimp only at hOk
    injection hOk with hEq
    rw [← hEq, hp]
  | some act =>
    cases act with
    | exportSkill expectedOld candidate =>
      rw [hp] at hOk
      dsimp only at hOk
      split at hOk
      · injection hOk with hEq; rw [← hEq]
      · split at hOk
        · injection hOk with hEq; rw [← hEq]
        · split at hOk
          · injection hOk with hEq; rw [← hEq]
          · contradiction
    | removeSkill expectedOld =>
      rw [hp] at hOk
      dsimp only at hOk
      split at hOk
      · injection hOk with hEq; rw [← hEq]
      · split at hOk
        · injection hOk with hEq; rw [← hEq]
        · contradiction

/-- Case-folded alias matching in `ObserveAsync`: when managed alias and on-disk directory name
    have identical normalized (case-folded) keys, they deduplicate to a single observation entry. -/
def observeAliasMatched (normalize : Nat → Nat) (managedAlias diskAlias : Nat) : Bool :=
  normalize managedAlias == normalize diskAlias

theorem observeAliasMatched_refl_of_same_normalized (normalize : Nat → Nat) (a b : Nat)
    (hNorm : normalize a = normalize b) :
    observeAliasMatched normalize a b = true := by
  unfold observeAliasMatched
  simp [hNorm]

/-- Discovery entry budget accounting (`LocalSkillDiscovery.ScanCoreAsync`):
    at `depth = 0`, visiting a root increments `visitedEntries` by `1 + children.length`;
    at `depth > 0`, visiting a child directory that does not contain `SKILL.md` increments
    `visitedEntries` only by its own `grandchildren.length` (not double-counting the child itself). -/
def discoveryVisitCost (depth : Nat) (childrenCount : Nat) : Nat :=
  (if depth == 0 then 1 else 0) + childrenCount

theorem child_directory_not_double_counted (childrenCount : Nat) (depth : Nat)
    (hDepth : 0 < depth) :
    discoveryVisitCost depth childrenCount = childrenCount := by
  unfold discoveryVisitCost
  have hNe : (depth == 0) = false := by
    cases depth with
    | zero => omega
    | succ _ => rfl
  simp [hNe]

theorem root_plus_empty_categories_exact_count (numCategories : Nat) :
    discoveryVisitCost 0 numCategories + numCategories * discoveryVisitCost 1 0 = 1 + numCategories := by
  simp [discoveryVisitCost]

end LongeFormal.Skills
