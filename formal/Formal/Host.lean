/-
Longe Host · R-1～R-5. Model compiled before the host implementation.
Mapping: startup → Lifecycle.Startup, change → Lifecycle.Transition,
eligible → Lifecycle.Eligible, gate → Lifecycle.RequestGate, advance → Lifecycle.Advance.
Assumptions: identity / revision / evidence are supplied by the trusted writer. A generation
is a monotone natural number. Files, signature verification, process lifetime and storage
atomicity need separate integration tests. Failure is confirmed; unknown is a separate case.
-/
namespace Formal.Host

inductive Slot where
  | fresh | active | disabled | removed | repair
  deriving DecidableEq

inductive Action where
  | bootstrap | install | upgrade | disable | uninstall | damage | enable | reinstall | restore

inductive Actor where
  | host | user | agent

inductive Seen where
  | newRequest | sameReceipt | samePending | conflict

inductive Verdict where
  | execute | replay | reconcile | reject | stale

def startup : Option Slot → String
  | some _ => "management"
  | none => "diagnostics"

def eligible (identity signature digest compatible ready : Bool) : Bool :=
  identity && signature && digest && compatible && ready

def change (s : Slot) (a : Action) (w : Actor) (ok : Bool) : Option Slot :=
  match s, a, w with
  | .fresh, .install, .user => some (if ok then .active else .repair)
  | .active, .upgrade, .user => some .active
  | .active, .disable, .user => some (if ok then .disabled else .active)
  | .active, .uninstall, .user
  | .disabled, .uninstall, .user
  | .repair, .uninstall, .user => some (if ok then .removed else s)
  | .active, .damage, .host => some (if ok then .repair else .active)
  | .disabled, .enable, .user
  | .removed, .reinstall, .user
  | .repair, .restore, .user => some (if ok then .active else s)
  | _, _, _ => none

def restart (s : Slot) (ok : Bool) : Slot :=
  (change s .bootstrap .host ok).getD s

def boots : Slot → List Bool → Slot
  | s, [] => s
  | s, x :: xs => boots (restart s x) xs

def advance (generation : Nat) (target : Option Slot) (ok : Bool) : Nat :=
  if ok && decide (target = some .active) then generation + 1 else generation

def gate (seen : Seen) (busy sameRevision sameGeneration : Bool) : Verdict :=
  match seen with
  | .sameReceipt => .replay
  | .samePending => .reconcile
  | .conflict => .reject
  | .newRequest =>
    if busy then .reconcile
    else if sameRevision && sameGeneration then .execute else .stale

-- R-1. An arbitrary sequence of unattended boots never revives a user-removed package.
theorem removal_survives_boots (attempts : List Bool) :
    boots .removed attempts = .removed := by
  induction attempts with
  | nil => rfl
  | cons _ _ ih => exact ih

theorem disable_survives_boots (attempts : List Bool) :
    boots .disabled attempts = .disabled := by
  induction attempts with
  | nil => rfl
  | cons _ _ ih => exact ih

theorem agent_cannot_manage (s : Slot) (a : Action) (ok : Bool) :
    change s a .agent ok = none := by
  cases s <;> cases a <;> rfl

-- R-2. A candidate lacking any one admission fact cannot become eligible.
theorem eligibility_requires_all (i s d c r : Bool) :
    eligible i s d c r = true ↔ i = true ∧ s = true ∧ d = true ∧ c = true ∧ r = true := by
  simp [eligible, Bool.and_eq_true, and_assoc]

theorem failed_upgrade_preserves_active (g : Nat) :
    change .active .upgrade .user false = some .active ∧
    advance g (change .active .upgrade .user false) false = g := by
  exact ⟨rfl, rfl⟩

-- R-3. A previous generation cannot match the instance made live by successful activation.
theorem activation_excludes_every_old_generation (old current : Nat) (h : old ≤ current) :
    old < advance current (some .active) true := by
  change old < current + 1
  omega

-- R-4. Duplicate requests and stale snapshots cannot win a second commit.
theorem execution_requires_fresh_request (seen : Seen) (busy rev gen : Bool)
    (h : gate seen busy rev gen = .execute) :
    seen = .newRequest ∧ busy = false ∧ rev = true ∧ gen = true := by
  cases seen <;> cases busy <;> cases rev <;> cases gen <;> simp_all [gate]

-- R-5. While an outcome is unknown neither a retry nor another fresh command can execute.
theorem pending_blocks_execution (seen : Seen) (rev gen : Bool) :
    gate seen true rev gen ≠ .execute := by
  cases seen <;> simp [gate]

-- R-7. The credential itself and the evidence supplied to this predicate are checked at the IO boundary.
def canCall (issued identity generation live allowed : Bool) : Bool :=
  issued && identity && generation && live && allowed

theorem invocation_needs_scope (i a g l p : Bool) :
    canCall i a g l p = true ↔ i = true ∧ a = true ∧ g = true ∧ l = true ∧ p = true := by
  simp [canCall, Bool.and_eq_true, and_assoc]

theorem different_application_denied (i g l p : Bool) :
    canCall i false g l p = false := by
  simp [canCall]

-- R-1/R-9. Even an empty machine stays empty through an arbitrary number of restarts.
theorem fresh_survives_boots (attempts : List Bool) :
    boots .fresh attempts = .fresh := by
  induction attempts with
  | nil => rfl
  | cons _ _ ih => exact ih

theorem home_is_management (s : Slot) : startup (some s) = "management" := by
  rfl

end Formal.Host
