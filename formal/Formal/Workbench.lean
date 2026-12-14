/-
Workbench R-2/R-3/R-6/R-7/R-10. Decisions of a serialized writer, before any IO.
"valid" represents proof of the actor, snapshot, authority and target at this step.
"published" and "absent" are authenticated receipts for this operation ONLY.
The filesystem and the identity checks that produce these facts require their own tests.
-/
namespace Formal.Workbench

inductive Seen where
  | missing | accepted | voided
  deriving DecidableEq

inductive Answer where
  | accept | seal | replay | retired | conflict | stale | busy
  deriving DecidableEq

/-- R-2. Lookup is scoped before this function. Replay never mints a second task. -/
def request (seen : Seen) (same valid busy retire : Bool) : Answer :=
  match seen with
  | .accepted => if same then .replay else .conflict
  | .voided => if same then .retired else .conflict
  | .missing =>
    if !valid then .stale else if busy then .busy else if retire then .seal else .accept

theorem only_fresh_is_accepted (s : Seen) (same valid busy retire : Bool)
    (h : request s same valid busy retire = .accept) :
    s = .missing ∧ valid = true ∧ busy = false ∧ retire = false := by
  cases s <;> cases same <;> cases valid <;> cases busy <;> cases retire <;> simp_all [request]

theorem replay_after_acceptance (valid busy retire : Bool) :
    request .accepted true valid busy retire = .replay := by rfl

theorem no_admission_after_void (same valid busy : Bool) :
    request .voided same valid busy false ≠ .accept := by
  cases same <;> simp [request]

theorem void_and_submit_compete (same valid busy : Bool) :
    request .missing same valid busy true = .seal ↔
    request .missing same valid busy false = .accept := by
  cases valid <;> cases busy <;> simp [request]

inductive Job where
  | accepted | running | waiting | stopping | completed | declined | failed | stopped | interrupted
  deriving DecidableEq

inductive Signal where
  | start | prompt | resume | finish | decline | fail | stop | halted | interrupt
  deriving DecidableEq

/-- R-3. None means no transition. A stop request is not evidence of termination. -/
def advance : Job → Signal → Option Job
  | .accepted, .start => some .running
  | .running, .prompt => some .waiting
  | .waiting, .resume => some .running
  | .running, .finish => some .completed
  | .waiting, .decline => some .declined
  | .running, .fail | .waiting, .fail => some .failed
  | .accepted, .stop | .running, .stop | .waiting, .stop => some .stopping
  | .stopping, .halted => some .stopped
  | .accepted, .interrupt | .running, .interrupt | .waiting, .interrupt
  | .stopping, .interrupt => some .interrupted
  | _, _ => none

def finished : Job → Bool
  | .completed | .declined | .failed | .stopped | .interrupted => true
  | _ => false

theorem final_job_is_stable (j : Job) (e : Signal) (h : finished j = true) :
    advance j e = none := by
  cases j <;> cases e <;> simp_all [finished, advance]

theorem stopping_cannot_complete : advance .stopping .finish = none := by rfl

inductive Phase where
  | review | approved | prepared | issuing | rejected | expired | unknown | published | notExecuted
  deriving DecidableEq

inductive Command where
  | approve | reject | prepare | dispatch | revoke | recover | lost | provePublished | proveAbsent
  deriving DecidableEq

/-- R-6 and R-7. `issuing` must be durable before dispatch. Recovery never grants authority.
A late, trusted receipt can narrow uncertainty without invoking the file service again. -/
def step (phase : Phase) (cmd : Command) (valid : Bool) : Option Phase :=
  match phase, cmd with
  | .review, .approve => if valid then some .approved else none
  | .review, .reject => if valid then some .rejected else none
  | .approved, .prepare => if valid then some .prepared else none
  | .prepared, .dispatch => if valid then some .issuing else none
  | .review, .revoke | .approved, .revoke | .review, .recover | .approved, .recover =>
      some .expired
  | .prepared, .revoke | .prepared, .recover => some .notExecuted
  | .issuing, .lost | .issuing, .recover | .issuing, .revoke => some .unknown
  | .issuing, .provePublished | .unknown, .provePublished =>
      if valid then some .published else none
  | .issuing, .proveAbsent | .unknown, .proveAbsent =>
      if valid then some .notExecuted else none
  | _, _ => none

def applyCommand (p : Phase) (e : Command × Bool) : Phase :=
  (step p e.1 e.2).getD p

def closedToDispatch : Phase → Bool
  | .review | .approved | .prepared => false
  | _ => true

theorem dispatch_requires_approval (p : Phase) (c : Command) (v : Bool)
    (h : step p c v = some .issuing) :
    p = .prepared ∧ c = .dispatch ∧ v = true := by
  cases p <;> cases c <;> cases v <;> simp_all [step]

theorem prepare_requires_approval (p : Phase) (v : Bool) (h : step p .prepare v = some .prepared) :
    p = .approved ∧ v = true := by
  cases p <;> cases v <;> simp_all [step]

theorem approval_and_revoke_exclude (v : Bool) :
    applyCommand (applyCommand .review (.approve, v)) (.revoke, true) = .expired ∧
    applyCommand (applyCommand .review (.revoke, true)) (.approve, v) = .expired := by
  cases v <;> decide

theorem first_decision_wins :
    step .rejected .approve true = none ∧ step .approved .reject true = none := by decide

theorem unknown_requires_receipt (c : Command) (v : Bool) (p : Phase)
    (h : step .unknown c v = some p) :
    v = true ∧ ((c = .provePublished ∧ p = .published) ∨ (c = .proveAbsent ∧ p = .notExecuted)) := by
  cases c <;> cases v <;> simp_all [step]

theorem restore_does_not_grant (p : Phase) (v : Bool) :
    closedToDispatch (applyCommand p (.recover, v)) = true := by
  cases p <;> cases v <;> decide

theorem stays_closed (p : Phase) (h : closedToDispatch p = true) (c : Command) (v : Bool) :
    closedToDispatch (applyCommand p (c, v)) = true := by
  cases p <;> cases c <;> cases v <;> simp_all [closedToDispatch, applyCommand, step]

theorem closed_history_cannot_retry (es : List (Command × Bool)) (p : Phase)
    (h : closedToDispatch p = true) (valid : Bool) :
    step (es.foldl applyCommand p) .dispatch valid = none := by
  induction es generalizing p with
  | nil => cases p <;> simp_all [closedToDispatch, step]
  | cons e es ih =>
    exact ih (applyCommand p e) (stays_closed p h e.1 e.2)

theorem unknown_never_retries (es : List (Command × Bool)) (v : Bool) :
    step (es.foldl applyCommand .unknown) .dispatch v = none :=
  closed_history_cannot_retry es .unknown rfl v

theorem issued_at_most_once (es : List (Command × Bool)) (v : Bool) :
    step (es.foldl applyCommand .issuing) .dispatch v = none :=
  closed_history_cannot_retry es .issuing rfl v

theorem published_survives_stop (c : Command) (v : Bool) :
    step .published c v = none := by cases c <;> rfl

/-- R-10. Project one invocation identity out of a possibly interleaved journal.
A close is a result or an explicit interruption. Neither duplicates nor an orphan
close may be hidden by compacting a later prefix. -/
inductive PairState where
  | absent | pending | paired | invalid
  deriving DecidableEq

abbrev Edge := Nat × Bool

def observe (key : Nat) (s : PairState) (e : Edge) : PairState :=
  if key != e.1 then s else
  match s, e.2 with
  | .absent, true => .pending
  | .pending, false => .paired
  | _, _ => .invalid

def balanced (events : List Edge) : Bool :=
  events.all fun edge => decide (events.foldl (observe edge.1) .absent = .paired)

theorem compact_only_paired (events : List Edge) (edge : Edge)
    (ok : balanced events = true) (member : edge ∈ events) :
    events.foldl (observe edge.1) .absent = .paired := by
  unfold balanced at ok
  exact of_decide_eq_true ((List.all_eq_true.mp ok) edge member)

theorem malformed_pair_stays_invalid (key : Nat) (events : List Edge) :
    events.foldl (observe key) .invalid = .invalid := by
  induction events with
  | nil => rfl
  | cons e rest ih =>
    have same : observe key .invalid e = .invalid := by simp [observe]
    rw [List.foldl_cons, same, ih]

/-- Cold views carry no selection or file grant. Keep even local history strictly
after the last revocation. A prior grant or route always requires new consent. -/
def recoverFrom (last barrier : Nat) (external bound : Bool) : Nat :=
  if external || bound then last else barrier

theorem recovery_preserves_barrier (last barrier : Nat) (external bound : Bool)
    (valid : barrier ≤ last) : barrier ≤ recoverFrom last barrier external bound := by
  cases external <;> cases bound <;> simp [recoverFrom, valid]

theorem external_history_requires_consent (last barrier : Nat) (bound : Bool) :
    recoverFrom last barrier true bound = last := by simp [recoverFrom]

end Formal.Workbench
