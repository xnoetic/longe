import Formal.Workbench

/-!
Host S-10 & Workbench R-15: Detached System Views (Subscription-Only & Generation Revocation).

Implementation mapping:
- `ViewPhase`          ↔ `Longe.Core.ViewPhase` (`host/Longe.Core/ViewRegistry.cs`)
- `ViewAction`         ↔ `Longe.Core.ViewAction` (`host/Longe.Core/ViewRegistry.cs`)
- `ViewOutcome`        ↔ `Longe.Core.ViewOutcome` (`host/Longe.Core/ViewRegistry.cs`)
- `step`               ↔ `Longe.Core.ViewLifecycle.Step` (`host/Longe.Core/ViewRegistry.cs`)
- `applyEvent`         ↔ `Longe.Core.ViewRegistry` (`Register` / `Attach` / `Close` / `RevokeApp`)

Direction premises:
- Host mints unforgeable view identities (`id`) bound to `(app, workspace, object, generation)`.
- OS window events (`attach`, `close`) may arrive out of order, late, or duplicated.
- Actual browser OS window creation, cross-window transport, and storage isolation are verified
  separately by Host integration tests and Playwright CDP window tests.
-/
namespace Formal.Views

inductive ViewPhase where
  | pending | active | closed | revoked
  deriving DecidableEq

inductive ViewAction where
  | attach | close | revoke | deliver
  deriving DecidableEq

inductive ViewOutcome where
  | accepted | alreadyActive | deniedNotAttached | deniedClosed | deniedRevoked | staleRevoked
  deriving DecidableEq

def terminal : ViewPhase → Bool
  | .closed | .revoked => true
  | .pending | .active => false

def displayed : ViewPhase → Bool
  | .active => true
  | _ => false

/-- S-10 / R-15 single-view state transition. First terminal reason wins; pending is not displayed. -/
def step (p : ViewPhase) (a : ViewAction) (genMatch : Bool) : ViewPhase × ViewOutcome :=
  match p, a with
  | .pending, .attach => if genMatch then (.active, .accepted) else (.revoked, .staleRevoked)
  | .active,  .attach => if genMatch then (.active, .alreadyActive) else (.revoked, .staleRevoked)
  | .closed,  .attach => (.closed, .deniedClosed)
  | .revoked, .attach => (.revoked, .deniedRevoked)
  | .pending, .close  => (.closed, .accepted)
  | .active,  .close  => (.closed, .accepted)
  | .closed,  .close  => (.closed, .accepted)
  | .revoked, .close  => (.revoked, .deniedRevoked)
  | .pending, .revoke => (.revoked, .accepted)
  | .active,  .revoke => (.revoked, .accepted)
  | .closed,  .revoke => (.closed, .deniedClosed)
  | .revoked, .revoke => (.revoked, .accepted)
  | .pending, .deliver => (.pending, .deniedNotAttached)
  | .active,  .deliver => if genMatch then (.active, .accepted) else (.revoked, .staleRevoked)
  | .closed,  .deliver => (.closed, .deniedClosed)
  | .revoked, .deliver => (.revoked, .deniedRevoked)

def runView (p : ViewPhase) (acts : List (ViewAction × Bool)) : ViewPhase :=
  acts.foldl (fun cur item => (step cur item.1 item.2).1) p

/-- Metadata registration (`pending`) does not count as displayed and refuses view calls. -/
theorem pending_not_displayed (gm : Bool) :
    displayed .pending = false ∧ (step .pending .deliver gm).2 = .deniedNotAttached := by
  exact ⟨rfl, rfl⟩

/-- A view call is accepted if and only if the view is active and still matches the current generation. -/
theorem deliver_requires_active_and_current (p : ViewPhase) (gm : Bool) :
    (step p .deliver gm).2 = .accepted ↔ p = .active ∧ gm = true := by
  cases p <;> cases gm <;> simp [step]

/-- Terminal views (`closed` or `revoked`) never leave their phase or lose their first terminal reason. -/
theorem terminal_view_stable (p : ViewPhase) (a : ViewAction) (gm : Bool)
    (h : terminal p = true) : (step p a gm).1 = p := by
  cases p <;> simp [terminal] at h <;> cases a <;> cases gm <;> rfl

/-- No sequence of late attach, close, revoke, or deliver callbacks can resurrect a terminal view. -/
theorem terminal_view_never_resurrects (acts : List (ViewAction × Bool)) (p : ViewPhase)
    (h : terminal p = true) :
    runView p acts = p ∧ displayed (runView p acts) = false := by
  have hstay : runView p acts = p := by
    induction acts with
    | nil => rfl
    | cons item rest ih =>
      simp only [runView, List.foldl_cons, terminal_view_stable p item.1 item.2 h]
      exact ih
  refine ⟨hstay, ?_⟩
  rw [hstay]
  cases p <;> simp [terminal, displayed] at h ⊢

structure Counters where
  tasks : Nat
  requests : Nat
  decisions : Nat
  writes : Nat
  deriving DecidableEq

structure ViewEntry where
  id : Nat
  app : Nat
  workspace : Nat
  object : Nat
  generation : Nat
  phase : ViewPhase
  deriving DecidableEq

structure SystemState where
  job : Formal.Workbench.Job
  counts : Counters
  views : List ViewEntry
  deriving DecidableEq

inductive SystemEvent where
  | openView (id app workspace object generation : Nat)
  | attachView (id currentGen : Nat)
  | closeView (id : Nat)
  | revokeApp (app : Nat) (liveGen : Option Nat)
  | executor (sig : Formal.Workbench.Signal)
  deriving DecidableEq

def isViewEvent : SystemEvent → Bool
  | .executor _ => false
  | _ => true

def updateView (id : Nat) (f : ViewEntry → ViewEntry) (views : List ViewEntry) : List ViewEntry :=
  views.map fun v => if v.id == id then f v else v

def revokeMatching (app : Nat) (liveGen : Option Nat) (views : List ViewEntry) : List ViewEntry :=
  views.map fun v =>
    if v.app == app && liveGen != some v.generation then
      { v with phase := (step v.phase .revoke false).1 }
    else v

def applyEvent (s : SystemState) : SystemEvent → SystemState
  | .openView id app ws obj gen =>
    if s.views.any (fun v => v.id == id) then s
    else { s with views := s.views ++ [{ id, app, workspace := ws, object := obj, generation := gen, phase := .pending }] }
  | .attachView id currentGen =>
    { s with views := updateView id (fun v => { v with phase := (step v.phase .attach (v.generation == currentGen)).1 }) s.views }
  | .closeView id =>
    { s with views := updateView id (fun v => { v with phase := (step v.phase .close true).1 }) s.views }
  | .revokeApp app liveGen =>
    { s with views := revokeMatching app liveGen s.views }
  | .executor sig =>
    { s with job := (Formal.Workbench.advance s.job sig).getD s.job }

def runSystem (s : SystemState) (es : List SystemEvent) : SystemState :=
  es.foldl applyEvent s

def executorSignals : List SystemEvent → List Formal.Workbench.Signal
  | [] => []
  | .executor sig :: rest => sig :: executorSignals rest
  | _ :: rest => executorSignals rest

/-- Closing one view leaves every other view untouched. -/
theorem close_only_affects_target (s : SystemState) (target : Nat) (v : ViewEntry)
    (hmem : v ∈ s.views) (hne : v.id ≠ target) :
    v ∈ (applyEvent s (.closeView target)).views := by
  simp only [applyEvent, updateView, List.mem_map]
  refine ⟨v, hmem, ?_⟩
  have hbeq : (v.id == target) = false := beq_false_of_ne hne
  simp [hbeq]

/-- Revoking an app terminates every view of that app whose generation is not the live one. -/
theorem revoke_hits_every_stale_view (s : SystemState) (app : Nat) (liveGen : Option Nat)
    (v : ViewEntry) (hmem : v ∈ (applyEvent s (.revokeApp app liveGen)).views)
    (happ : v.app = app) (hgen : liveGen ≠ some v.generation) :
    terminal v.phase = true := by
  simp only [applyEvent, revokeMatching, List.mem_map] at hmem
  rcases hmem with ⟨u, _, rfl⟩
  by_cases hcond : (u.app == app && liveGen != some u.generation) = true
  · simp only [hcond, ↓reduceIte]
    cases u.phase <;> rfl
  · simp only [hcond, Bool.false_eq_true, ↓reduceIte] at happ hgen ⊢
    have h1 : (u.app == app) = true := beq_iff_eq.mpr happ
    have h2 : (liveGen != some u.generation) = true := by
      simp [bne, beq_false_of_ne hgen]
    simp [h1, h2] at hcond

/-- Revoking one app leaves every other app's views unchanged. -/
theorem revoke_preserves_other_apps (s : SystemState) (app : Nat) (liveGen : Option Nat)
    (v : ViewEntry) (hmem : v ∈ s.views) (hne : v.app ≠ app) :
    v ∈ (applyEvent s (.revokeApp app liveGen)).views := by
  simp only [applyEvent, revokeMatching, List.mem_map]
  refine ⟨v, hmem, ?_⟩
  have hbeq : (v.app == app) = false := beq_false_of_ne hne
  simp [hbeq]

/-- R-15. Any sequence of view and executor events preserves task, request, decision and write counts. -/
theorem view_events_preserve_counts (es : List SystemEvent) (s : SystemState) :
    (runSystem s es).counts = s.counts := by
  induction es generalizing s with
  | nil => rfl
  | cons e rest ih =>
    have hstep : (applyEvent s e).counts = s.counts := by
      cases e <;> simp [applyEvent]
      split <;> rfl
    change (runSystem (applyEvent s e) rest).counts = s.counts
    rw [ih (applyEvent s e), hstep]

/-- R-15. Pure view sequences (open, attach, close, revoke) never change task state. -/
theorem view_events_preserve_job (es : List SystemEvent) (s : SystemState)
    (hview : ∀ e ∈ es, isViewEvent e = true) :
    (runSystem s es).job = s.job := by
  induction es generalizing s with
  | nil => rfl
  | cons e rest ih =>
    have he : isViewEvent e = true := hview e List.mem_cons_self
    have hrest : ∀ x ∈ rest, isViewEvent x = true := fun x hx => hview x (List.mem_cons_of_mem _ hx)
    have hstep : (applyEvent s e).job = s.job := by
      cases e with
      | openView _ _ _ _ _ => simp [applyEvent]; split <;> rfl
      | attachView _ _ => rfl
      | closeView _ => rfl
      | revokeApp _ _ => rfl
      | executor _ => simp [isViewEvent] at he
    change (runSystem (applyEvent s e) rest).job = s.job
    rw [ih (applyEvent s e) hrest, hstep]

/-- R-15. Even after closing every view, task state equals running only the executor events. -/
theorem job_driven_by_executor_only (es : List SystemEvent) (s : SystemState) :
    (runSystem s es).job = Formal.Workbench.runJob s.job (executorSignals es) := by
  induction es generalizing s with
  | nil => rfl
  | cons e rest ih =>
    change (runSystem (applyEvent s e) rest).job = Formal.Workbench.runJob s.job (executorSignals (e :: rest))
    rw [ih (applyEvent s e)]
    cases e with
    | openView id app ws obj gen =>
      have hjob : (applyEvent s (.openView id app ws obj gen)).job = s.job := by
        simp [applyEvent]; split <;> rfl
      simp only [executorSignals, hjob]
    | attachView id cur => rfl
    | closeView id => rfl
    | revokeApp app liveGen => rfl
    | executor sig => rfl

/-- Counterexample: a broken shell that treats closing a view as stopping the running task. -/
def legacyApplyEvent (s : SystemState) : SystemEvent → SystemState
  | .closeView id =>
    let closed := applyEvent s (.closeView id)
    { closed with job := (Formal.Workbench.advance closed.job .stop).getD closed.job }
  | e => applyEvent s e

theorem legacy_close_stops_job_violates_r15 :
    let init : SystemState :=
      { job := .running
        counts := { tasks := 1, requests := 1, decisions := 0, writes := 0 }
        views := [{ id := 1, app := 1, workspace := 1, object := 1, generation := 1, phase := .active }] }
    (applyEvent init (.closeView 1)).job = .running ∧
    (legacyApplyEvent init (.closeView 1)).job = .stopping := by
  exact ⟨rfl, rfl⟩

/-!
Host S-11 & Workbench S-32 (D-72, D-77): Layout recovery, terminal reconnect bounds,
display clamping, and last-window leave rules.
-/

inductive LayoutEntryKind where
  | known | unknown | forbiddenField
  deriving DecidableEq

inductive AppStatus where
  | active | absent | disabled | removed | repair
  deriving DecidableEq

inductive WorkspaceStatus where
  | valid | missing | revoked
  deriving DecidableEq

inductive RestoreOutcome where
  | restore | skipUnknown | dropForbidden | dropToManagement | fallbackFocus
  deriving DecidableEq

/-- D-72 point 2: volatile/secret fields are dropped, unknown entries are skipped,
inactive apps return to management without borrowing old authorization, and invalid
workspaces or vanished focus targets fall back safely. -/
def restoreLayout (entry : LayoutEntryKind) (app : AppStatus) (ws : WorkspaceStatus)
    (focusLive : Bool) : RestoreOutcome :=
  match entry, app, ws, focusLive with
  | .forbiddenField, _, _, _ => .dropForbidden
  | .unknown, _, _, _ => .skipUnknown
  | .known, .active, .valid, true => .restore
  | .known, .active, _, _ => .fallbackFocus
  | .known, _, _, _ => .dropToManagement

theorem forbidden_layout_always_dropped (app : AppStatus) (ws : WorkspaceStatus) (fl : Bool) :
    restoreLayout .forbiddenField app ws fl = .dropForbidden := by
  rfl

theorem unknown_layout_skipped (app : AppStatus) (ws : WorkspaceStatus) (fl : Bool) :
    restoreLayout .unknown app ws fl = .skipUnknown := by
  rfl

theorem restore_requires_active_valid_focus (e : LayoutEntryKind) (a : AppStatus)
    (ws : WorkspaceStatus) (fl : Bool)
    (h : restoreLayout e a ws fl = .restore) :
    e = .known ∧ a = .active ∧ ws = .valid ∧ fl = true := by
  cases e <;> cases a <;> cases ws <;> cases fl <;> simp_all [restoreLayout]

theorem non_active_app_drops_to_management (a : AppStatus) (ws : WorkspaceStatus) (fl : Bool)
    (h : a ≠ .active) :
    restoreLayout .known a ws fl = .dropToManagement := by
  cases a <;> cases ws <;> cases fl <;> simp_all [restoreLayout]

theorem missing_ws_or_focus_falls_back (ws : WorkspaceStatus) (fl : Bool)
    (h : ws ≠ .valid ∨ fl = false) :
    restoreLayout .known .active ws fl = .fallbackFocus := by
  cases ws <;> cases fl <;> simp_all [restoreLayout]

inductive TerminalState where
  | none | running | exited
  deriving DecidableEq

inductive TerminalRestore where
  | hidden | allowNew | reconnect | showExited
  deriving DecidableEq

/-- S-11 / R-23: unauthorized views expose no runnable terminal; live instances reconnect
only to themselves; exited terminals show ended without replaying commands. -/
def restoreTerminal (authorized : Bool) (state : TerminalState) : TerminalRestore :=
  match authorized, state with
  | false, _ => .hidden
  | true, .none => .allowNew
  | true, .running => .reconnect
  | true, .exited => .showExited

theorem unauthorized_terminal_always_hidden (st : TerminalState) :
    restoreTerminal false st = .hidden := by
  rfl

theorem exited_terminal_never_reconnects_or_spawns (auth : Bool) :
    restoreTerminal auth .exited ≠ .reconnect ∧ restoreTerminal auth .exited ≠ .allowNew := by
  cases auth <;> decide

inductive LeaveTrigger where
  | closeView | closeLastWindow | pressEsc | reopen
  deriving DecidableEq

inductive LeaveEffect where
  | unsubscribeOnly | listAndAllowDirectLeave | noSideEffect
  deriving DecidableEq

/-- D-77 / R-17: closing the last window lists running/pending items and allows direct leave
without forcing keep/stop. No leave/Esc/reopen trigger stops, approves, retries, or charges. -/
def leaveEffect : LeaveTrigger → LeaveEffect
  | .closeView => .unsubscribeOnly
  | .closeLastWindow => .listAndAllowDirectLeave
  | .pressEsc => .noSideEffect
  | .reopen => .noSideEffect

def leaveTriggersSideEffect (t : LeaveTrigger) : SystemState → SystemState :=
  fun s =>
    match leaveEffect t with
    | .unsubscribeOnly => s
    | .listAndAllowDirectLeave => s
    | .noSideEffect => s

theorem last_window_allows_direct_leave :
    leaveEffect .closeLastWindow = .listAndAllowDirectLeave := by
  rfl

theorem leave_never_stops_approves_or_retries (t : LeaveTrigger) (s : SystemState) :
    (leaveTriggersSideEffect t s).job = s.job ∧
    (leaveTriggersSideEffect t s).counts = s.counts := by
  cases t <;> simp [leaveTriggersSideEffect, leaveEffect]

/-- S-11: single-axis display clamping when monitors shrink or an external screen is detached. -/
def clampSpan (pos size displayStart displaySize : Nat) : Nat × Nat :=
  let s := min size displaySize
  let maxPos := displayStart + (displaySize - s)
  let p := min (max pos displayStart) maxPos
  (p, s)

theorem clampSpan_within_display (pos size dStart dSize : Nat) :
    let r := clampSpan pos size dStart dSize
    dStart ≤ r.1 ∧ r.1 + r.2 ≤ dStart + dSize := by
  dsimp [clampSpan]
  omega

end Formal.Views
