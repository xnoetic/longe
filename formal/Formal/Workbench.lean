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

/-- R-2 over a whole history of one request number. The writer records the fingerprint of
the first accepted or sealed payload and compares every later payload with it. -/
structure Ask where
  fingerprint : Nat
  valid : Bool
  busy : Bool
  retire : Bool

def answerOf (seen : Seen) (kept : Option Nat) (a : Ask) : Answer :=
  request seen (kept == some a.fingerprint) a.valid a.busy a.retire

def recordAsk : Seen × Option Nat → Ask → Seen × Option Nat
  | (seen, kept), a =>
    match answerOf seen kept a with
    | .accept => (.accepted, some a.fingerprint)
    | .seal => (.voided, some a.fingerprint)
    | _ => (seen, kept)

def answers : Seen × Option Nat → List Ask → List Answer
  | _, [] => []
  | s, a :: rest => answerOf s.1 s.2 a :: answers (recordAsk s a) rest

/-- The answers that change the journal: a task is accepted or the number is sealed. -/
def mints : Answer → Bool
  | .accept | .seal => true
  | _ => false

/-- Once a number is accepted or sealed, no later delivery, retry or void changes it. -/
theorem recorded_never_mints (seen : Seen) (kept : Option Nat) (h : seen ≠ .missing) (asks : List Ask) :
    (answers (seen, kept) asks).filter mints = [] := by
  induction asks with
  | nil => rfl
  | cons a rest ih =>
    have stays : recordAsk (seen, kept) a = (seen, kept) ∧ mints (answerOf seen kept a) = false := by
      cases seen <;> simp at h <;> cases hk : (kept == some a.fingerprint) <;>
        simp [recordAsk, answerOf, request, hk, mints]
    simp only [answers, List.filter_cons, stays.2, Bool.false_eq_true, if_false, stays.1]
    exact ih

/-- R-2, S-4. Whatever arrives under one request number, in any order and any number of times,
at most one delivery accepts a task or seals the number. -/
theorem request_settles_once (kept : Option Nat) (asks : List Ask) :
    ((answers (.missing, kept) asks).filter mints).length ≤ 1 := by
  induction asks generalizing kept with
  | nil => simp [answers]
  | cons a rest ih =>
    simp only [answers]
    cases hx : answerOf .missing kept a with
    | accept =>
      have next : recordAsk (.missing, kept) a = (.accepted, some a.fingerprint) := by
        simp [recordAsk, hx]
      simp [mints, next, recorded_never_mints .accepted _ (by decide) rest]
    | «seal» =>
      have next : recordAsk (.missing, kept) a = (.voided, some a.fingerprint) := by
        simp [recordAsk, hx]
      simp [mints, next, recorded_never_mints .voided _ (by decide) rest]
    | _ =>
      have next : recordAsk (.missing, kept) a = (.missing, kept) := by simp [recordAsk, hx]
      simpa [List.filter_cons, mints, next] using ih kept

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

/-- A rejected signal leaves the task where it was. -/
def runJob (j : Job) (es : List Signal) : Job := es.foldl (fun j e => (advance j e).getD j) j

/-- R-3. No sequence of late callbacks, retries or recoveries changes a final result. -/
theorem finished_trace_stable (es : List Signal) (j : Job) (h : finished j = true) :
    runJob j es = j := by
  induction es with
  | nil => rfl
  | cons e rest ih =>
    simp only [runJob, List.foldl_cons, final_job_is_stable j e h, Option.getD_none]
    exact ih

def afterStop : Job → Bool
  | .stopping | .stopped | .interrupted => true
  | _ => false

/-- S-9. After a stop request, every sequence of signals ends stopping, stopped or interrupted.
In particular a late completion, decision or failure never overtakes the stop. -/
theorem stop_trace_stays_stopped (es : List Signal) (j : Job) (h : afterStop j = true) :
    afterStop (runJob j es) = true := by
  induction es generalizing j with
  | nil => exact h
  | cons e rest ih =>
    apply ih
    cases j <;> simp [afterStop] at h <;> cases e <;> simp [advance, afterStop]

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

/-- R-10, R-25. A cold view never takes old files via the live suffix. A valid
    conversation selection can separately carry its authorized text below. -/
def recoverFrom (last barrier : Nat) (external bound : Bool) : Nat :=
  if external || bound then last else barrier

theorem recovery_preserves_barrier (last barrier : Nat) (external bound : Bool)
    (valid : barrier ≤ last) : barrier ≤ recoverFrom last barrier external bound := by
  cases external <;> cases bound <;> simp [recoverFrom, valid]

theorem external_history_requires_consent (last barrier : Nat) (bound : Bool) :
    recoverFrom last barrier true bound = last := by simp [recoverFrom]

/-- D-136 / S-12. Durable consent is specific to the last live selection in the
    original conversation. No receipt is distinct from a matching receipt. -/
def resumeChat (current : Bool) (saved live : Option String) : Bool :=
  current && saved.isSome && saved == live

/-- An absent, replaced or withdrawn choice cannot be resumed. -/
theorem resumed_has_current_receipt (current : Bool) (saved live : Option String)
    (ok : resumeChat current saved live = true) :
    current = true ∧ ∃ stamp, saved = some stamp ∧ live = some stamp := by
  cases saved with
  | none => simp [resumeChat] at ok
  | some stamp =>
    simp [resumeChat] at ok
    exact ⟨ok.1, stamp, rfl, ok.2.symm⟩

/-- Matching choices resume without another interaction. -/
theorem resume_unchanged (stamp : String) :
    resumeChat true (some stamp) (some stamp) = true := by simp [resumeChat]

/-- D-149 / R-10. Scope of durable chat selection consent:
    - Host-vouched current bundled workbench (`bundled = true`) carries consent across
      bundled workbench upgrades (identity/generation/package changes) under its own domain.
    - Any other application (`bundled = false`, including unverified packages sharing a
      publisher key) stays bound to its exact identity, generation and package digest. -/
def chatScopeMatches (savedBundled liveBundled sameApp : Bool) : Bool :=
  if liveBundled then savedBundled else !savedBundled && sameApp

/-- Upgrading the Host-vouched bundled workbench preserves chat model scope. -/
theorem bundled_upgrade_keeps_chat_scope (sameApp : Bool) :
    chatScopeMatches true true sameApp = true := by rfl

/-- A non-bundled or unverified package with changed identity, generation or digest never matches. -/
theorem non_bundled_change_breaks_chat_scope (savedBundled : Bool) :
    chatScopeMatches savedBundled false false = false := by
  cases savedBundled <;> rfl

/-- Bundled workbench receipts and non-bundled app receipts never cross-match. -/
theorem bundled_and_non_bundled_scopes_disjoint (savedBundled liveBundled sameApp : Bool)
    (ok : chatScopeMatches savedBundled liveBundled sameApp = true) :
    savedBundled = liveBundled := by
  cases savedBundled <;> cases liveBundled <;> cases sameApp <;> simp_all [chatScopeMatches]

/-- D-136 / R-21. Scheduling or dropping a fallback never adds a destination. -/
def coveredSources (saved live : List String) : Bool :=
  !live.isEmpty && live.all (fun source => saved.contains source)

theorem resumed_sources_were_chosen (saved live : List String)
    (valid : coveredSources saved live = true) : ∀ source ∈ live, source ∈ saved := by
  simp [coveredSources] at valid
  exact valid.2

/-- R-10, #224. Selection and exact source agreement are independent of sequence bounds.
    A derived summary, sidecar or old view cannot extend this grant. -/
def mayCarry (seq revoked through : Nat) (selected matchesSource erased excluded : Bool) : Bool :=
  decide (revoked < seq ∧ seq ≤ through) && selected && matchesSource && !erased && !excluded

theorem carry_requires_live_source (seq revoked through : Nat) (selected matchesSource erased excluded : Bool)
    (ok : mayCarry seq revoked through selected matchesSource erased excluded = true) :
    revoked < seq ∧ seq ≤ through ∧ selected = true ∧ matchesSource = true ∧ erased = false ∧ excluded = false := by
  simp [mayCarry] at ok
  exact ⟨ok.1.1.1.1.1, ok.1.1.1.1.2, ok.1.1.1.2, ok.1.1.2, ok.1.2, ok.2⟩

/-- R-16, #226. Resolving a delayed failure for a send key never rejects
    an accepted row. An uncertain outcome preserves an unconfirmed row. -/
def pendingFailure (accepted uncertain : Bool) : String :=
  if accepted then "none" else if uncertain then "verify_banner" else "restore_draft"

theorem accepted_never_restores_draft (uncertain : Bool) :
    pendingFailure true uncertain = "none" := by rfl

/-- An ordinary snapshot (not an explicit reset) cannot roll the cursor back. -/
def currentCursor (epoch head incomingEpoch incomingHead : Nat) : Bool :=
  decide (epoch < incomingEpoch ∨ epoch = incomingEpoch ∧ head ≤ incomingHead)

theorem same_epoch_never_regresses (epoch head incomingHead : Nat)
    (ok : currentCursor epoch head epoch incomingHead = true) : head ≤ incomingHead := by
  simpa [currentCursor] using ok

end Formal.Workbench
