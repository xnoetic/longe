/-!
# EffectScope — formal model

## Modeled source
- `src/Cordis/EffectScope.cs`:
  - `TryRunWhileHierarchyActive` (locks root → leaf, every scope on the chain must be
    `Active`), used by `RegisterEffect` / `OnDispose` and `TryAddChild`;
  - `RequestDisposal` (under `_gate`: first request creates `_disposal`, marks the tree
    unloading, snapshots and clears `_children` / `_disposers`; later requests join the
    same task), `MarkTreeUnloadingLocked` (stops descending at a non-active scope);
  - `DisposeCoreAsync` order: children in reverse → `LifecycleEvents.Dispose`
    → own disposers in reverse;
  - `IsInlineCleanupWithin` + `InvokeCleanupCallbackAsync` (`[ThreadStatic]` frame
    present only during the synchronous prefix of a cleanup callback) — F002.

## Model corrections relative to the first (never compiled) draft
- The draft checked only the target scope's own state on registration; C# checks the
  whole ancestor chain (`TryRunWhileHierarchyActive`).  Registration is now a path from
  the root, checked at every node.
- The draft's dispose order omitted the `LifecycleEvents.Dispose` emission that runs
  between the children and the scope's own disposers; it is now a `Step.event`.
- Early `Dispose()` of a registration removes it from `_disposers` (`RemoveDisposer`);
  it is modeled as removal instead of a `detached` flag.
- `MarkTreeUnloadingLocked` returns early on a non-active scope (does not descend).
- F002 is now actually modeled (the finding referred to a theorem that did not exist).

## Results
- `register_rejected_in_disposing_subtree` — once a scope has requested disposal, every
  registration (effect or child scope) targeting it or any descendant is rejected, even
  if the descendant itself was never marked (the chain check hits the disposing node).
- `disposeSteps_markTree` / `disposeSteps_markAt` — marking does not change what the
  disposal will run: combined with the previous result, the set of cleanups is frozen
  at the request (no registration can slip in and leak, none is lost).
- `requestDisposal_idempotent` — a second request joins the same task and runs no
  disposer a second time.
- `f002_post_yield_self_join_cycle` — F002 (documented constraint, not fixed): after
  the callback's first yield, `await DisposeAsync()` on its own scope joins its own
  disposal task, closing a wait-for cycle; during the synchronous prefix it does not.

## Abstracted away
- Cancellation, quiescence, invalidation callbacks, cleanup residue / retry,
  `CleanupCauseSet`, alarms, `ownsOutcome` / disposal owner, parent unlinking.
- Asynchrony of the cleanup callbacks themselves (steps are listed in the order the
  C# `await`s them; each child's disposal is awaited before the next).
-/

namespace LongeFormal.Cordis.EffectScope

inductive ScopeState where
  | active
  | unloading
  | disposed
  deriving DecidableEq, Repr

/-- A scope: diagnostic label, state, own disposers (labels, registration order)
    and children (registration order). -/
structure Scope where
  label     : String
  state     : ScopeState := .active
  disposers : List String := []
  children  : List Scope := []
  deriving Repr

-- ---------------------------------------------------------------------------
--  Registration under the hierarchy check
-- ---------------------------------------------------------------------------

/-- `TryRunWhileHierarchyActive` targeting the scope at `path` (child indices from
    this scope): every scope on the chain must be active; then `f` runs on the target. -/
def Scope.whileActive (s : Scope) (f : Scope → Scope) : List Nat → Option Scope
  | [] => if s.state = .active then some (f s) else none
  | i :: p =>
    if s.state = .active then
      match s.children[i]? with
      | some c => (c.whileActive f p).map (fun c' => { s with children := s.children.set i c' })
      | none => none
    else none

/-- `RegisterEffect` / `OnDispose` on the scope at `path`. -/
def Scope.registerAt (s : Scope) (path : List Nat) (d : String) : Option Scope :=
  s.whileActive (fun t => { t with disposers := t.disposers ++ [d] }) path

/-- `TryAddChild` on the scope at `path`. -/
def Scope.addChildAt (s : Scope) (path : List Nat) (c : Scope) : Option Scope :=
  s.whileActive (fun t => { t with children := t.children ++ [c] }) path

/-- `RemoveDisposer` (early `Dispose()` of a registration). -/
def Scope.removeDisposer (s : Scope) (i : Nat) : Scope :=
  { s with disposers := s.disposers.eraseIdx i }

-- ---------------------------------------------------------------------------
--  Marking and disposal order
-- ---------------------------------------------------------------------------

mutual
/-- `MarkTreeUnloadingLocked`: an active scope becomes unloading and recurses into its
    children; a non-active scope is left alone (and not descended into). -/
def Scope.markTree : Scope → Scope
  | ⟨l, st, ds, cs⟩ =>
    if st = .active then ⟨l, .unloading, ds, markForest cs⟩ else ⟨l, st, ds, cs⟩
/-- `foreach (var child in _children) child.MarkTreeUnloading(…)`. -/
def markForest : List Scope → List Scope
  | [] => []
  | c :: cs => c.markTree :: markForest cs
end

theorem markForest_eq_map : ∀ cs : List Scope, markForest cs = cs.map Scope.markTree
  | [] => rfl
  | c :: cs => by simp [markForest, markForest_eq_map cs]

/-- One cleanup action of `DisposeCoreAsync`. -/
inductive Step where
  | event (scope : String)     -- `LifecycleEvents.Dispose` emitted for this scope
  | disposer (label : String)  -- one own disposer callback
  deriving DecidableEq, Repr

mutual
/-- Cleanup order: children (reverse) → dispose event → own disposers (reverse). -/
def Scope.disposeSteps : Scope → List Step
  | ⟨l, _, ds, cs⟩ => forestStepsRev cs ++ [.event l] ++ ds.reverse.map .disposer
/-- `for (var i = children.Count - 1; i >= 0; i--) await children[i].DisposeAsync();` -/
def forestStepsRev : List Scope → List Step
  | [] => []
  | c :: cs => forestStepsRev cs ++ c.disposeSteps
end

theorem forestStepsRev_eq : ∀ cs : List Scope,
    forestStepsRev cs = cs.reverse.flatMap Scope.disposeSteps
  | [] => rfl
  | c :: cs => by simp [forestStepsRev, forestStepsRev_eq cs, List.flatMap_append]

/-- The cleanup order, stated with ordinary list functions. -/
theorem Scope.disposeSteps_eq (l : String) (st : ScopeState) (ds : List String) (cs : List Scope) :
    Scope.disposeSteps ⟨l, st, ds, cs⟩ =
      cs.reverse.flatMap Scope.disposeSteps ++ [.event l] ++ ds.reverse.map .disposer := by
  simp [Scope.disposeSteps, forestStepsRev_eq]

mutual
/-- Marking a tree does not change the cleanup it will run. -/
theorem disposeSteps_markTree : ∀ s : Scope, s.markTree.disposeSteps = s.disposeSteps
  | ⟨l, st, ds, cs⟩ => by
    by_cases h : st = .active
    · simp only [Scope.markTree, h, ite_true, Scope.disposeSteps, forest_markForest cs]
    · simp only [Scope.markTree, h, ite_false]
theorem forest_markForest : ∀ cs : List Scope, forestStepsRev (markForest cs) = forestStepsRev cs
  | [] => rfl
  | c :: cs => by
    simp only [markForest, forestStepsRev, forest_markForest cs, disposeSteps_markTree c]
end

/-- `RequestDisposal` on the scope at `path` (it does not check ancestors). -/
def Scope.markAt (s : Scope) : List Nat → Scope
  | [] => s.markTree
  | i :: p =>
    match s.children[i]? with
    | some c => { s with children := s.children.set i (c.markAt p) }
    | none => s

theorem getElem?_some_lt {α} {l : List α} {i : Nat} {a : α} (h : l[i]? = some a) : i < l.length := by
  rcases Nat.lt_or_ge i l.length with hi | hi
  · exact hi
  · rw [List.getElem?_eq_none hi] at h; cases h

/-- Replacing one child by a scope with the same cleanup keeps the forest cleanup. -/
theorem forestStepsRev_set : ∀ (cs : List Scope) (i : Nat) (y : Scope),
    (∀ c, cs[i]? = some c → y.disposeSteps = c.disposeSteps) →
    forestStepsRev (cs.set i y) = forestStepsRev cs
  | [], _, _, _ => rfl
  | c :: cs, 0, y, h => by
    simp only [List.set_cons_zero, forestStepsRev, h c rfl]
  | c :: cs, i + 1, y, h => by
    simp only [List.set_cons_succ, forestStepsRev]
    rw [forestStepsRev_set cs i y (fun c' hc' => h c' (by simpa using hc'))]

/-- Requesting disposal of a subtree does not change the root's cleanup either. -/
theorem disposeSteps_markAt : ∀ (q : List Nat) (s : Scope),
    (s.markAt q).disposeSteps = s.disposeSteps
  | [], s => disposeSteps_markTree s
  | i :: q, ⟨l, st, ds, cs⟩ => by
    simp only [Scope.markAt]
    split
    · rename_i c hc
      simp only [Scope.disposeSteps]
      rw [forestStepsRev_set cs i (c.markAt q)]
      intro c' hc'
      rw [hc] at hc'
      cases hc'
      exact disposeSteps_markAt q c
    · rfl

theorem whileActive_eq_none_of_not_active (s : Scope) (f : Scope → Scope) (p : List Nat)
    (h : s.state ≠ .active) : s.whileActive f p = none := by
  cases p <;> simp [Scope.whileActive, h]

theorem markTree_not_active (s : Scope) : s.markTree.state ≠ .active := by
  obtain ⟨l, st, ds, cs⟩ := s
  rw [Scope.markTree]
  split
  · simp
  · assumption

/-- **Registration during disposal is rejected**: after the scope at `q` requested
    disposal, any hierarchy-checked operation (effect registration, child scope
    attachment) targeting that scope or any scope below it fails. -/
theorem whileActive_rejected_in_disposing_subtree (f : Scope → Scope) :
    ∀ (q p : List Nat) (s : Scope), (s.markAt q).whileActive f (q ++ p) = none
  | [], p, s => by
    simp only [Scope.markAt, List.nil_append]
    exact whileActive_eq_none_of_not_active _ _ _ (markTree_not_active s)
  | i :: q, p, s => by
    simp only [Scope.markAt]
    split
    · rename_i c hc
      have hi := getElem?_some_lt hc
      simp only [List.cons_append, Scope.whileActive]
      split
      · simp only [List.getElem?_set_self hi]
        rw [whileActive_rejected_in_disposing_subtree f q p c]
        rfl
      · rfl
    · rename_i hc
      simp only [List.cons_append, Scope.whileActive]
      split
      · simp [hc]
      · rfl

theorem register_rejected_in_disposing_subtree (q p : List Nat) (s : Scope) (d : String) :
    (s.markAt q).registerAt (q ++ p) d = none :=
  whileActive_rejected_in_disposing_subtree _ q p s

theorem addChild_rejected_in_disposing_subtree (q p : List Nat) (s c : Scope) :
    (s.markAt q).addChildAt (q ++ p) c = none :=
  whileActive_rejected_in_disposing_subtree _ q p s

-- ---------------------------------------------------------------------------
--  Single-scope disposal request: snapshot and join
-- ---------------------------------------------------------------------------

/-- Runtime fields of one scope relevant to `RequestDisposal`. -/
structure Rt where
  state     : ScopeState := .active
  disposers : List String := []
  disposal  : Option Nat := none     -- `_disposal` task identity
  handed    : List String := []      -- disposers handed to `DisposeCoreAsync`, in run order
  deriving DecidableEq, Repr

/-- `RequestDisposal`: the first call snapshots + clears `_disposers` (they will run in
    reverse) and records the task; later calls return the same task. -/
def Rt.requestDisposal (r : Rt) (fresh : Nat) : Nat × Rt :=
  match r.disposal with
  | some t => (t, r)
  | none =>
    (fresh, { r with disposal := some fresh,
                     state := if r.state = .active then .unloading else r.state,
                     disposers := [],
                     handed := r.handed ++ r.disposers.reverse })

/-- `OnDispose` on a single scope (its ancestors assumed active). -/
def Rt.register (r : Rt) (d : String) : Option Rt :=
  if r.state = .active then some { r with disposers := r.disposers ++ [d] } else none

theorem requestDisposal_idempotent (r : Rt) (hfresh : r.disposal = none) (t1 t2 : Nat) :
    let a := r.requestDisposal t1
    let b := a.2.requestDisposal t2
    b.1 = a.1 ∧ b.2 = a.2 ∧ a.2.handed = r.handed ++ r.disposers.reverse := by
  simp [Rt.requestDisposal, hfresh]

theorem register_after_request_rejected (r : Rt) (hact : r.state = .active)
    (hfresh : r.disposal = none) (t : Nat) (d : String) :
    (r.requestDisposal t).2.register d = none := by
  simp [Rt.requestDisposal, Rt.register, hfresh, hact]

-- ---------------------------------------------------------------------------
--  F002: `await DisposeAsync()` after a cleanup callback yielded
-- ---------------------------------------------------------------------------

/-- Where the cleanup callback is when it calls `DisposeAsync` on its own scope. -/
inductive Phase where
  | syncPrefix   -- before `callback()` returned its ValueTask: `s_currentCleanup` set
  | afterYield   -- continuation after the first real await: frame already popped
  deriving DecidableEq, Repr

/-- `IsInlineCleanupWithin(this)` for a call from the scope's own cleanup callback:
    the `[ThreadStatic]` frame exists only in the synchronous prefix. -/
def inlineCleanup : Phase → Bool
  | .syncPrefix => true
  | .afterYield => false

/-- The AsyncLocal frame (`IsActiveCleanupWithin`) survives awaits — available to
    external lifecycle authorities but deliberately unused by the core rule. -/
def activeCleanup : Phase → Bool
  | _ => true

inductive DisposeReturn where
  | completed         -- `ValueTask.CompletedTask`
  | join (task : Nat) -- `new ValueTask(_disposal)`
  deriving DecidableEq, Repr

/-- `DisposeAsync` = `RequestDisposal(External)` then return completed if inline
    else the (possibly pre-existing) disposal task. -/
def Rt.disposeAsync (r : Rt) (phase : Phase) (fresh : Nat) : DisposeReturn :=
  let (t, _) := r.requestDisposal fresh
  if inlineCleanup phase then .completed else .join t

/-- Wait-for edges: a node is the running callback (`none`) or a task id. -/
def waitsFor (disposalTask : Nat) (ret : DisposeReturn) : List (Option Nat × Option Nat) :=
  -- `DisposeCoreAsync` awaits the callback before completing its task.
  [(some disposalTask, none)] ++
  -- The callback awaits whatever `DisposeAsync` returned.
  match ret with
  | .completed => []
  | .join t    => [(none, some t)]

def hasTwoCycle (es : List (Option Nat × Option Nat)) : Bool :=
  es.any (fun e => es.contains (e.2, e.1))

/-- **F002**: inside the scope's own running disposal (task `t`), a callback that has
    yielded and then awaits `DisposeAsync()` joins `t`, which awaits the callback —
    a wait-for cycle (silent deadlock). In the synchronous prefix there is none.
    The AsyncLocal frame would still recognize the flow (`activeCleanup`), which is
    why the suggested fail-fast fix is implementable. -/
theorem f002_post_yield_self_join_cycle (r : Rt) (t fresh : Nat) (hdisp : r.disposal = some t) :
    r.disposeAsync .afterYield fresh = .join t ∧
    hasTwoCycle (waitsFor t (r.disposeAsync .afterYield fresh)) = true ∧
    r.disposeAsync .syncPrefix fresh = .completed ∧
    hasTwoCycle (waitsFor t (r.disposeAsync .syncPrefix fresh)) = false ∧
    activeCleanup .afterYield = true := by
  simp [Rt.disposeAsync, Rt.requestDisposal, hdisp, inlineCleanup, waitsFor, hasTwoCycle,
    activeCleanup]

-- ---------------------------------------------------------------------------
--  Executable spot-checks
-- ---------------------------------------------------------------------------

example : Scope.disposeSteps { label := "s", disposers := ["A", "B"] }
    = [.event "s", .disposer "B", .disposer "A"] := by decide

example : Scope.disposeSteps
    { label := "p", disposers := ["own"],
      children := [{ label := "c1", disposers := ["x1"] }, { label := "c2", disposers := ["x2"] }] }
    = [.event "c2", .disposer "x2", .event "c1", .disposer "x1", .event "p", .disposer "own"] := by
  decide

/-- Early removal of a registration skips it. -/
example : (Scope.removeDisposer { label := "s", disposers := ["A", "B"] } 1).disposeSteps
    = [.event "s", .disposer "A"] := by decide

/-- A grandchild registration after the child requested disposal fails even though the
    grandchild itself is still `active` when the child was already non-active. -/
example :
    (Scope.registerAt
      (Scope.mk "root" .active [] [Scope.mk "c" .unloading [] [Scope.mk "g" .active [] []]])
      [0, 0] "late").isNone = true := by decide

end LongeFormal.Cordis.EffectScope
