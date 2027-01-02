/-
Longe Host · R-1～R-5. Model compiled before the host implementation.
Mapping: startup → Lifecycle.Startup, change → Lifecycle.Transition,
eligible → Lifecycle.Eligible, gate → Lifecycle.RequestGate, advance → Lifecycle.Advance,
home → Lifecycle.Home, beside → Lifecycle.Beside.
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
  -- R-22. Same-version replacement: trial, receipt and a new generation.
  | replace

inductive Actor where
  | host | user | agent

inductive Seen where
  | newRequest | sameReceipt | samePending | conflict

inductive Verdict where
  | execute | replay | reconcile | reject | stale

def startup : Option Slot → String
  | some _ => "management"
  | none => "diagnostics"

-- R-1/R-9, D-27. The Longe launcher is distinct from Host startup and the
-- read-only management entry. "prepare" authorizes only the normal trial flow.
def home (s : Option Slot) (trusted running : Bool) : String :=
  match s, trusted, running with
  | some .fresh, true, false => "prepare"
  | some .active, true, true => "open"
  | _, _, _ => "management"

theorem preparation_requires_fresh (s : Option Slot) (trusted running : Bool)
    (h : home s trusted running = "prepare") :
    s = some .fresh ∧ trusted = true ∧ running = false := by
  cases s with
  | none => simp [home] at h
  | some x => cases x <;> cases trusted <;> cases running <;> simp_all [home]

theorem home_preserves_owner_choice (trusted running : Bool) :
    home (some .disabled) trusted running = "management" ∧
    home (some .removed) trusted running = "management" := by
  exact ⟨rfl, rfl⟩

def eligible (identity signature digest compatible ready : Bool) : Bool :=
  identity && signature && digest && compatible && ready

def change (s : Slot) (a : Action) (w : Actor) (ok : Bool) : Option Slot :=
  match s, a, w with
  | .fresh, .install, .user => some (if ok then .active else .repair)
  | .active, .upgrade, .user => some .active
  | .active, .replace, .user => some .active
  | .active, .disable, .user => some (if ok then .disabled else .active)
  | .active, .uninstall, .user
  | .disabled, .uninstall, .user
  | .repair, .uninstall, .user => some (if ok then .removed else s)
  | .active, .damage, .host => some (if ok then .repair else .active)
  | .disabled, .enable, .user
  | .removed, .reinstall, .user
  | .repair, .restore, .user => some (if ok then .active else s)
  | _, _, _ => none

-- R-22、R-24。仅受信界面确认的应用变更映射为 user。签名、预检本身和
-- 后台请求不能产生用户提交。来源鉴别与确认框经真实入口另验。
theorem install_requires_user (s : Slot) (a : Action) (who : Actor) (ok : Bool)
    (install : a = .install ∨ a = .upgrade ∨ a = .replace ∨ a = .reinstall ∨ a = .restore)
    (accepted : change s a who ok ≠ none) : who = .user := by
  rcases install with rfl | rfl | rfl | rfl | rfl <;> cases who <;> cases s <;> simp_all [change]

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

-- R-44, D-100. A bundled application besides the workbench. Longe installs it by itself only while the
-- workbench is open, and only if it was never installed. Like "prepare", it authorizes the normal trial flow.
def beside (home : String) (s : Option Slot) (trusted : Bool) : Bool :=
  home == "open" && decide (s = some .fresh) && trusted

theorem beside_iff (h : String) (s : Option Slot) (trusted : Bool) :
    beside h s trusted = true ↔ h = "open" ∧ s = some .fresh ∧ trusted = true := by
  simp [beside, and_assoc]

-- Any commands and boots, by anyone, in any order and with any outcome. A refused one changes nothing.
def steps : Slot → List (Action × Actor × Bool) → Slot
  | s, [] => s
  | s, (a, w, ok) :: rest => steps ((change s a w ok).getD s) rest

theorem never_fresh_again (s : Slot) (h : s ≠ .fresh) (later : List (Action × Actor × Bool)) :
    steps s later ≠ .fresh := by
  induction later generalizing s with
  | nil => exact h
  | cons x rest ih =>
    obtain ⟨a, w, ok⟩ := x
    refine ih _ ?_
    cases s <;> cases a <;> cases w <;> cases ok <;> simp_all [change]

-- R-44. One attempt, whether it succeeds or not, is the last one Longe makes by itself. What the owner
-- does afterwards, disabling and uninstalling included, never brings another.
theorem prepared_at_most_once (home : String) (ok trusted : Bool) (later : List (Action × Actor × Bool)) :
    beside home (some (steps ((change .fresh .install .user ok).getD .fresh) later)) trusted = false := by
  have h := never_fresh_again ((change .fresh .install .user ok).getD .fresh)
    (by cases ok <;> simp [change]) later
  simp [beside, h]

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

-- R-22, R-3. A same-version replacement only ever starts from and returns to `active`.
-- A failed trial keeps the current version and generation; a successful one is a new generation.
theorem replace_is_an_activation (s : Slot) (w : Actor) (ok : Bool) :
    (change s .replace w ok).isSome = true ↔ s = .active ∧ w = .user := by
  cases s <;> cases w <;> simp [change]

theorem replace_outcome (ok : Bool) (g : Nat) :
    change .active .replace .user ok = some .active ∧
    advance g (change .active .replace .user ok) ok = (if ok then g + 1 else g) := by
  cases ok <;> simp [change, advance]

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

/-
R-10. The original window could not find its request and asks the Host to void it.
Mapping: voidGate → Lifecycle.VoidGate. The Host decides on the same facts as `gate`,
inside the same exclusive update as execution. A single "not found" answer is never enough.
-/
inductive VoidVerdict where
  | void | replay | reconcile | reject | expired

def voidGate (seen : Seen) (busy sameRevision sameGeneration : Bool) : VoidVerdict :=
  match seen with
  | .sameReceipt => .replay
  | .samePending => .reconcile
  | .conflict => .reject
  | .newRequest =>
    if busy then .reconcile
    else if sameRevision && sameGeneration then .void else .expired

-- R-10. Only an unaccepted request, with nothing pending and a still-current confirmation, is voided.
theorem void_requires_unaccepted_idle_current (seen : Seen) (busy rev gen : Bool)
    (h : voidGate seen busy rev gen = .void) :
    seen = .newRequest ∧ busy = false ∧ rev = true ∧ gen = true := by
  cases seen <;> cases busy <;> cases rev <;> cases gen <;> simp_all [voidGate]

-- R-10. Voiding claims a request id exactly when that request could still execute.
theorem void_exactly_when_executable (seen : Seen) (busy rev gen : Bool) :
    voidGate seen busy rev gen = .void ↔ gate seen busy rev gen = .execute := by
  cases seen <;> cases busy <;> cases rev <;> cases gen <;> simp [voidGate, gate]

theorem pending_blocks_void (seen : Seen) (rev gen : Bool) :
    voidGate seen true rev gen ≠ .void := by
  cases seen <;> simp [voidGate]

/-
R-4, R-10. One application's journal as seen by the single writer. A receipt pairs a user
request id with `true` for an applied state change or `false` for a voided request. Execution
is taken as one atomic step here; the pending phase is the separate `busy` fact above.
Assumption: content conflicts (same id, other content) are rejected like replays and are
covered by `gate`/`voidGate` vectors, not by this ledger.
-/
structure Ledger where
  revision : Nat
  generation : Nat
  receipts : List (Nat × Bool)
  pending : Option Nat

/-- A user's confirmation carries the revision and generation it was made against. -/
structure Cmd where
  id : Nat
  revision : Nat
  generation : Nat

def Ledger.seen (l : Ledger) (id : Nat) : Seen :=
  if l.receipts.any (fun r => r.1 == id) then .sameReceipt
  else if l.pending == some id then .samePending
  else .newRequest

def submit (l : Ledger) (c : Cmd) : Ledger :=
  match gate (l.seen c.id) l.pending.isSome (c.revision == l.revision) (c.generation == l.generation) with
  | .execute => { l with revision := l.revision + 1, receipts := (c.id, true) :: l.receipts }
  | _ => l

def voidRequest (l : Ledger) (c : Cmd) : Ledger :=
  match voidGate (l.seen c.id) l.pending.isSome (c.revision == l.revision) (c.generation == l.generation) with
  | .void => { l with revision := l.revision + 1, receipts := (c.id, false) :: l.receipts }
  | _ => l

/-- State changes: applied receipts only. A voided request changes no installation state. -/
def changes (l : Ledger) : Nat := (l.receipts.filter (·.2)).length

theorem seen_never_conflict (l : Ledger) (id : Nat) : l.seen id ≠ .conflict := by
  unfold Ledger.seen
  split
  · simp
  · split <;> simp

-- R-10. Voiding never changes the installation: no applied receipt, same generation.
theorem void_changes_nothing (l : Ledger) (c : Cmd) :
    changes (voidRequest l c) = changes l ∧ (voidRequest l c).generation = l.generation := by
  unfold voidRequest
  split <;> simp [changes]

/-- The journal right after a successful void of `a`. -/
theorem void_records (l : Ledger) (a : Cmd)
    (h : voidGate (l.seen a.id) l.pending.isSome (a.revision == l.revision)
      (a.generation == l.generation) = .void) :
    voidRequest l a = ⟨l.revision + 1, l.generation, (a.id, false) :: l.receipts, l.pending⟩ := by
  unfold voidRequest
  rw [h]

-- R-10. Once voided, the original request (with any snapshot) only replays its void receipt.
theorem voided_request_never_executes (l : Ledger) (a c : Cmd) (same : c.id = a.id)
    (h : voidGate (l.seen a.id) l.pending.isSome (a.revision == l.revision)
      (a.generation == l.generation) = .void) :
    submit (voidRequest l a) c = voidRequest l a := by
  rw [void_records l a h]
  have seen : Ledger.seen ⟨l.revision + 1, l.generation, (a.id, false) :: l.receipts, l.pending⟩ c.id
      = .sameReceipt := by
    simp [Ledger.seen, same]
  unfold submit
  rw [seen]
  rfl

-- D-14 acceptance. The late original request and the re-confirmed request `b` can arrive in
-- either order after the void. Exactly one state change results either way.
theorem one_change_whichever_arrives_first (l : Ledger) (a late b : Cmd)
    (h : voidGate (l.seen a.id) l.pending.isSome (a.revision == l.revision)
      (a.generation == l.generation) = .void)
    (same : late.id = a.id) (other : b.id ≠ a.id)
    (unseen : l.receipts.any (fun r => r.1 == b.id) = false)
    (rev : b.revision = l.revision + 1) (gen : b.generation = l.generation) :
    changes (submit (submit (voidRequest l a) late) b) = changes l + 1 ∧
    changes (submit (submit (voidRequest l a) b) late) = changes l + 1 := by
  have idle : l.pending = none := by
    have busy := (void_requires_unaccepted_idle_current _ _ _ _ h).2.1
    cases hp : l.pending with
    | none => rfl
    | some _ => simp [hp] at busy
  have first : submit (voidRequest l a) late = voidRequest l a :=
    voided_request_never_executes l a late same h
  have ne : (a.id == b.id) = false := by
    simp only [beq_eq_false_iff_ne, ne_eq]
    exact fun e => other e.symm
  let voided : Ledger := ⟨l.revision + 1, l.generation, (a.id, false) :: l.receipts, l.pending⟩
  let next : Ledger := ⟨l.revision + 2, l.generation, (b.id, true) :: (a.id, false) :: l.receipts, l.pending⟩
  have fresh : voided.seen b.id = .newRequest := by
    simp [voided, Ledger.seen, ne, unseen, idle]
  have run : submit voided b = next := by
    unfold submit
    rw [fresh]
    simp [voided, next, gate, idle, rev, gen]
  have replayed : next.seen late.id = .sameReceipt := by
    simp [next, Ledger.seen, same]
  have last : submit next late = next := by
    unfold submit
    rw [replayed]
    rfl
  have counted : changes next = changes l + 1 := by
    simp [next, changes]
  refine ⟨?_, ?_⟩
  · rw [first, void_records l a h]
    exact (congrArg changes run).trans counted
  · rw [void_records l a h]
    show changes (submit (submit voided b) late) = changes l + 1
    rw [run, last]
    exact counted

-- D-14 acceptance. If the original request was accepted first (finished or still pending),
-- voiding changes nothing and the window goes back to the original receipt.
theorem accepted_request_is_not_voided (l : Ledger) (a : Cmd) (h : l.seen a.id ≠ .newRequest) :
    voidRequest l a = l ∧
    (voidGate (l.seen a.id) l.pending.isSome (a.revision == l.revision)
      (a.generation == l.generation) = .replay ∨
     voidGate (l.seen a.id) l.pending.isSome (a.revision == l.revision)
      (a.generation == l.generation) = .reconcile) := by
  have nc := seen_never_conflict l a.id
  unfold voidRequest
  cases hs : l.seen a.id <;> simp_all [voidGate]

end Formal.Host
