/-!
# Cordis event dispatch — formal model

## Modeled source
- `src/Cordis/Events.cs` (`EventService`):
  - `Add` (registration order, `prepend` = insert before the first hook of the
    same name), `Remove` / `Subscription.Dispose` / `Off`;
  - `Snapshot` (name + visibility filter evaluated once, before any listener runs);
  - `EmitCoreAsync`, `SerialAsync`, `BailAsync`, `ParallelAsync`, `WaterfallAsync`;
  - `TryClaim` / `Hook.TryClaimOnce` (F001 fix: `Interlocked.CompareExchange` on
    `_retired` shared with explicit removal, then `Remove`) and `InvokeRaw` / `InvokeTracedAsync`
    (a lost claim returns `null` without calling the callback);
  - `IsBailed` (`value is not null and not false`).

## What is modeled
- **Concurrency.**  `Sys` is a shared bus (`_hooks`, the set of claimed once-hooks,
  a log of callback invocations) plus any number of in-flight dispatches.  A run is an
  *arbitrary* sequence of events `Ev`: registrations, removals, new dispatches taking a
  snapshot, and single steps of any dispatch.  Every interleaving of the C# threads at
  claim granularity is such a sequence: the only shared-state access inside a dispatch
  step is the atomic `TryClaim` (CAS + `Remove` under `_gate`); snapshots are taken
  under `_gate`.  Callback bodies are opaque; their effect is summarized by `Outcome`.
- **Two claim semantics.** `claimLegacy` is the pre-fix `InvokeRaw`
  (`if (hook.Once) Remove(hook); return hook.Callback(args);`) and `claimFixed` is the
  current code.  Both are plugged into the *same* dispatch machine.
- `SerialAsync` and `BailAsync(string, …)` are byte-for-byte identical loops in C#, so
  both are `Mode.serial`.
- `ParallelAsync` starts all listeners in order (each `CaptureFailureAsync` claims
  synchronously when started) and aggregates failures in listener order
  (`Task.WhenAll` preserves order), so it is modeled as a sequential walk that never
  stops early and collects failure tags.
- Waterfall is modeled separately (`wfFixed`), because its listeners wrap `next`.

## Results
- `legacy_once_double_fire` — F001 counterexample (pre-fix code): two dispatches that
  both snapshot the same once hook invoke it twice (`decide`).
- `fixed_once_at_most_once` — for **every** event sequence (any interleaving, any
  number of dispatches, any modes, registrations and removals interleaved) each once
  hook's callback is invoked at most once.
- `dispatch_loser_is_absent` — for every dispatch in every reachable state of the fixed
  system, once the dispatch stops, its result equals the sequential reference dispatch
  over its snapshot with exactly the lost hooks deleted.  Covers emit, serial **and
  bail**, and parallel.  The core lemma is `Acc.feed_null`: the C# `null` returned by
  a losing claim is neutral for every mode.
- `wf_loser_is_absent` — waterfall with `continue` on a lost claim equals the reference
  waterfall over the winners; `wf_null_substitution_is_not_absent` shows that
  returning `null` (as `InvokeRaw` does for the other modes) would *not* be equivalent
  for waterfall — justifying the special case in `WaterfallAsync.Next`.
- `f003_terminal_reruns` — F003 counterexample of the pre-#1077 `Next` (shared
  `Interlocked` index, no terminal guard): a listener that calls `next` twice runs the
  terminal twice (index-faithful model of the legacy `Next`).
- `wf_terminal_at_most_once` — #1077 fix (single-use per-position continuations,
  second call throws): for every listener count and every adversarial sequence of
  continuation calls the terminal runs at most once; `wf_fixed_double_next_rejected` /
  `wf_fixed_no_skip` are the regressions of the two F003 counterexamples.

## Abstracted away
- Tracing (`IEventTracer`: it claims before timing, so a loser produces no trace and
  the claim point is the same), `EmitContained` error routing, `invocationScope`,
  `DispatchFilter` internals (a per-hook `visible` flag evaluated at snapshot time;
  a throwing filter fails the dispatch before any listener runs), argument casting.
- Callback bodies are opaque and do not themselves emit; a re-entrant emit from inside
  a callback is just another dispatch whose steps interleave with ours, which the
  arbitrary event sequence already covers.
-/

namespace LongeFormal.Cordis.Events

/-- Abstract listener return value: `null`, `false`, or any other value. -/
inductive Value where
  | none
  | fls
  | val (n : Nat)
  deriving DecidableEq, Repr

/-- The C# bail predicate `value is not null and not false`. -/
def Value.isBailed : Value → Bool
  | .val _ => true
  | _      => false

/-- Outcome of one callback invocation. -/
inductive Outcome where
  | ok (v : Value)
  | throw (tag : Nat)
  deriving DecidableEq, Repr

/-- Identity of one `Hook` object (`new Hook { … }` in `Add`). -/
abbrev HookId := Nat

/-- A hook as stored in `_hooks`. `once`, `outcome` and `visible` are fixed at
    registration (init-only properties / a pure filter in the model). -/
structure Hook where
  id      : HookId
  name    : String
  once    : Bool
  outcome : Outcome
  visible : Bool := true
  deriving DecidableEq, Repr

-- ---------------------------------------------------------------------------
--  Registration and snapshot
-- ---------------------------------------------------------------------------

/-- `Add`: append, or with `prepend` insert before the first hook of the same name. -/
def addHook (hooks : List Hook) (h : Hook) (prepend : Bool) : List Hook :=
  if prepend then
    match hooks.findIdx? (·.name == h.name) with
    | some i => hooks.insertIdx i h
    | none   => hooks ++ [h]
  else hooks ++ [h]

/-- `Snapshot`: hooks of `name` accepted by their visibility filter, in list order. -/
def snapshot (hooks : List Hook) (name : String) : List Hook :=
  hooks.filter (fun h => h.name == name && h.visible)

-- ---------------------------------------------------------------------------
--  Sequential reference semantics (one dispatch, no concurrency)
-- ---------------------------------------------------------------------------

/-- Dispatch modes. `serial` is both `SerialAsync` and `BailAsync` (identical loops). -/
inductive Mode where
  | emit
  | serial
  | parallel
  deriving DecidableEq, Repr

/-- Final result of a dispatch: normal completion (with the returned value for
    serial/bail; `none` = `null` for emit/parallel), the first exception, or the
    `AggregateException` of `ParallelAsync`. -/
inductive DResult where
  | ok (v : Value)
  | threw (tag : Nat)
  | aggregate (tags : List Nat)
  deriving DecidableEq, Repr

/-- Loop state of one dispatch: still iterating (with the parallel failures
    collected so far) or finished. -/
inductive Acc where
  | running (failures : List Nat)
  | done (r : DResult)
  deriving DecidableEq, Repr

/-- Feed one listener outcome to the dispatch loop of mode `m`. -/
def Acc.feed (m : Mode) : Acc → Outcome → Acc
  | .done r, _ => .done r
  | .running fs, o =>
    match m, o with
    | .emit,     .throw t => .done (.threw t)
    | .emit,     .ok _    => .running fs
    | .serial,   .throw t => .done (.threw t)
    | .serial,   .ok v    => if v.isBailed then .done (.ok v) else .running fs
    | .parallel, .throw t => .running (fs ++ [t])
    | .parallel, .ok _    => .running fs

/-- Loop exit: `return null` for serial/bail, no result for emit, and the
    aggregate for parallel when any listener failed. -/
def Acc.finish : Acc → DResult
  | .done r         => r
  | .running []     => .ok .none
  | .running (t :: ts) => .aggregate (t :: ts)

def Acc.isDone : Acc → Bool
  | .done _    => true
  | .running _ => false

/-- Feed a whole list of listeners. -/
def feedAll (m : Mode) (a : Acc) (hs : List Hook) : Acc :=
  hs.foldl (fun a h => a.feed m h.outcome) a

/-- Reference dispatch over a list of listeners (every listener exists and runs). -/
def dispatch (m : Mode) (hs : List Hook) : DResult :=
  (feedAll m (.running []) hs).finish

/-- **Key lemma**: the `null` returned for a lost claim is neutral in every mode —
    ignored by emit/parallel and not a bail for serial/bail. -/
theorem Acc.feed_null (m : Mode) (a : Acc) : a.feed m (.ok .none) = a := by
  cases a <;> cases m <;> rfl

theorem Acc.feed_done (m : Mode) (r : DResult) (o : Outcome) :
    (Acc.done r).feed m o = .done r := rfl

theorem feedAll_append (m : Mode) (a : Acc) (xs ys : List Hook) :
    feedAll m a (xs ++ ys) = feedAll m (feedAll m a xs) ys := by
  simp [feedAll, List.foldl_append]

theorem feedAll_done (m : Mode) (r : DResult) (hs : List Hook) :
    feedAll m (.done r) hs = .done r := by
  induction hs with
  | nil => rfl
  | cons h hs ih => simpa [feedAll, List.foldl_cons, Acc.feed_done] using ih

-- ---------------------------------------------------------------------------
--  Shared bus state and the two claim semantics
-- ---------------------------------------------------------------------------

/-- Shared state of the bus. `claimed` holds the ids claimed by once listeners (explicit removal is represented by absence from hooks);
    `log` records every callback invocation in order (the observable effect). -/
structure Shared where
  hooks   : List Hook := []
  claimed : List HookId := []
  log     : List Hook := []
  nextId  : Nat := 0
  deriving Repr

/-- Pre-#1513 code: `TryClaim` + `InvokeRaw(…, claimed)`.
    Returns whether the callback ran (won) and the new shared state. -/
def claimBeforeRemovalFix (s : Shared) (h : Hook) : Bool × Shared :=
  if h.once then
    if h.id ∈ s.claimed then (false, s)  -- CAS lost: behave as if absent
    else (true, { s with claimed := h.id :: s.claimed,
                         hooks   := s.hooks.filter (·.id != h.id),
                         log     := s.log ++ [h] })
  else (true, { s with log := s.log ++ [h] })

/-- #1513: checking the retired bit at claim time is equivalent to checking
    membership by exact hook identity, including contenders for a once claim. -/
def claimFixed (s : Shared) (h : Hook) : Bool × Shared :=
  if h ∈ s.hooks then claimBeforeRemovalFix s h else (false, s)

/-- Pre-fix code (F001): `if (hook.Once) Remove(hook); return hook.Callback(args);`. -/
def claimLegacy (s : Shared) (h : Hook) : Bool × Shared :=
  (true, { s with hooks := (if h.once then s.hooks.filter (·.id != h.id) else s.hooks),
                  log   := s.log ++ [h] })

/-- A claim semantics: given the shared state and a hook reached by a dispatch,
    report whether the callback ran and the new shared state. -/
abbrev ClaimSem := Shared → Hook → Bool × Shared

-- ---------------------------------------------------------------------------
--  In-flight dispatches and the concurrent system
-- ---------------------------------------------------------------------------

/-- One in-flight dispatch: its detached snapshot, the listeners not yet reached,
    the loop state and the trace of (listener, claim-won) pairs reached so far. -/
structure Proc where
  mode  : Mode
  snap  : List Hook
  todo  : List Hook
  acc   : Acc
  trace : List (Hook × Bool)
  deriving Repr

/-- Hooks of a trace that actually ran (won their claim). -/
def winners (tr : List (Hook × Bool)) : List Hook :=
  tr.filterMap (fun p => if p.2 then some p.1 else none)

/-- A fresh dispatch with snapshot `hs`. -/
def Proc.start (m : Mode) (hs : List Hook) : Proc :=
  { mode := m, snap := hs, todo := hs, acc := .running [], trace := [] }

/-- One step of a dispatch: reach the next listener, claim it, and feed either its
    outcome (won) or `null` (lost, `ValueTasks.Null`) to the loop.  A finished
    dispatch does nothing — in particular it claims nothing more. -/
def Proc.step (claim : ClaimSem) (p : Proc) (s : Shared) : Proc × Shared :=
  match p.acc, p.todo with
  | .done _, _ => (p, s)
  | .running _, [] => (p, s)
  | .running _, h :: rest =>
    let r := claim s h
    let o := if r.1 then h.outcome else .ok .none
    ({ p with todo := rest, acc := p.acc.feed p.mode o, trace := p.trace ++ [(h, r.1)] }, r.2)

/-- A dispatch has stopped when its loop finished or no listener is left. -/
def Proc.stopped (p : Proc) : Prop := p.acc.isDone = true ∨ p.todo = []

/-- Events of a run. -/
inductive Ev where
  | add (name : String) (once : Bool) (outcome : Outcome) (visible : Bool) (prepend : Bool)
  | remove (id : HookId)          -- `Subscription.Dispose` / `Off`
  | start (m : Mode) (name : String)  -- a dispatch takes its snapshot
  | step (i : Nat)                -- dispatch `i` reaches its next listener
  deriving Repr

structure Sys where
  shared : Shared := {}
  procs  : List Proc := []
  deriving Repr

def Sys.apply (claim : ClaimSem) (sys : Sys) : Ev → Sys
  | .add name once o vis pre =>
    let h : Hook := { id := sys.shared.nextId, name, once, outcome := o, visible := vis }
    { sys with shared := { sys.shared with hooks := addHook sys.shared.hooks h pre,
                                            nextId := sys.shared.nextId + 1 } }
  | .remove id =>
    { sys with shared := { sys.shared with hooks := sys.shared.hooks.filter (·.id != id) } }
  | .start m name =>
    { sys with procs := sys.procs ++ [Proc.start m (snapshot sys.shared.hooks name)] }
  | .step i =>
    match sys.procs[i]? with
    | none => sys
    | some p =>
      let r := p.step claim sys.shared
      { shared := r.2, procs := sys.procs.set i r.1 }

def run (claim : ClaimSem) (evs : List Ev) (sys : Sys := {}) : Sys :=
  evs.foldl (Sys.apply claim) sys

/-- Number of invocations of once-hook `id`'s callback in a log. -/
def onceCount (log : List Hook) (id : HookId) : Nat :=
  log.countP (fun h => h.once && h.id == id)

-- ---------------------------------------------------------------------------
--  F001 counterexample (pre-fix code)
-- ---------------------------------------------------------------------------

/-- Register one once hook, start two dispatches (both snapshot it), step both. -/
def f001Run : List Ev :=
  [.add "e" true (.ok (.val 1)) true false, .start .emit "e", .start .emit "e", .step 0, .step 1]

/-- **F001 (pre-fix)**: the once hook's callback runs twice. -/
theorem legacy_once_double_fire :
    onceCount (run claimLegacy f001Run).shared.log 0 = 2 := by decide

/-- The same interleaving under the fixed code runs it once; the second dispatch
    completes normally as if the listener did not exist. -/
theorem fixed_f001_run :
    onceCount (run claimFixed f001Run).shared.log 0 = 1 ∧
    ((run claimFixed f001Run).procs.map (·.acc)) =
      [.running [], .running []] ∧
    ((run claimFixed f001Run).procs.map (·.trace.map (·.2))) = [[true], [false]] := by
  decide

/-- Also for a serial dispatch racing an emit: the serial loser returns `null`,
    exactly what it returns with no listener. -/
example :
    let r := run claimFixed
      [.add "e" true (.ok (.val 7)) true false, .start .emit "e", .start .serial "e",
       .step 0, .step 1]
    onceCount r.shared.log 0 = 1 ∧ (r.procs.map (·.acc.finish)) = [.ok .none, .ok .none] := by
  decide

-- ---------------------------------------------------------------------------
--  At-most-once under every interleaving (fixed code)
-- ---------------------------------------------------------------------------

/-- Invariant: a once hook appears in the log at most once, and only if claimed. -/
def OnceInv (s : Shared) : Prop :=
  ∀ id, onceCount s.log id ≤ (if id ∈ s.claimed then 1 else 0)

theorem onceCount_append_single (log : List Hook) (h : Hook) (id : HookId) :
    onceCount (log ++ [h]) id = onceCount log id + (if h.once && h.id == id then 1 else 0) := by
  simp [onceCount, List.countP_append]

theorem claimFixed_inv (s : Shared) (h : Hook) (hs : OnceInv s) :
    OnceInv (claimFixed s h).2 := by
  intro id
  unfold claimFixed
  split
  case isFalse => exact hs id
  unfold claimBeforeRemovalFix
  by_cases ho : h.once = true
  · by_cases hc : h.id ∈ s.claimed
    · simp only [ho, hc, ite_true]; exact hs id
    · simp only [ho, hc, ite_true, ite_false]
      rw [onceCount_append_single]
      have hid := hs id
      by_cases he : h.id = id
      · subst he
        simp only [hc, ite_false] at hid
        simp [ho]
        omega
      · have hne : (h.id == id) = false := by simp [he]
        simp only [ho, hne, Bool.and_false, Bool.false_eq_true, ite_false, Nat.add_zero,
          List.mem_cons]
        have : (id = h.id ∨ id ∈ s.claimed) ↔ id ∈ s.claimed := by
          constructor
          · rintro (h1 | h1)
            · exact absurd h1.symm he
            · exact h1
          · exact Or.inr
        simp only [this]
        exact hid
  · have hf : h.once = false := by simpa using ho
    simp only [hf, Bool.false_eq_true, ite_false]
    rw [onceCount_append_single]
    simp [hf]
    exact hs id

theorem Proc.step_shared (claim : ClaimSem) (p : Proc) (s : Shared) :
    (p.step claim s).2 = s ∨ ∃ h, (p.step claim s).2 = (claim s h).2 := by
  unfold Proc.step
  split
  · exact Or.inl rfl
  · exact Or.inl rfl
  · exact Or.inr ⟨_, rfl⟩

theorem Sys.apply_inv (sys : Sys) (e : Ev) (hs : OnceInv sys.shared) :
    OnceInv (sys.apply claimFixed e).shared := by
  cases e with
  | add => exact hs
  | remove => exact hs
  | start => exact hs
  | step i =>
    simp only [Sys.apply]
    split
    · exact hs
    · rename_i p _
      rcases Proc.step_shared claimFixed p sys.shared with h | ⟨h', h⟩
      · rw [h]; exact hs
      · rw [h]; exact claimFixed_inv _ _ hs

theorem run_inv (evs : List Ev) (sys : Sys) (hs : OnceInv sys.shared) :
    OnceInv (run claimFixed evs sys).shared := by
  induction evs generalizing sys with
  | nil => exact hs
  | cons e evs ih => exact ih _ (Sys.apply_inv sys e hs)

/-- **F001 fixed**: under any interleaving of registrations, removals, dispatch
    snapshots and dispatch steps (all modes), every once hook's callback is
    invoked at most once. -/
theorem fixed_once_at_most_once (evs : List Ev) (id : HookId) :
    onceCount (run claimFixed evs).shared.log id ≤ 1 := by
  have h := run_inv evs {} (by intro id; simp [onceCount])
  have := h id
  split at this <;> omega

/-- The same bound for *any* linearized sequence of `TryClaim` calls, whatever
    dispatch issued them — including `WaterfallAsync.Next` (which calls `TryClaim`
    before `InvokeTracedAsync(…, claimed: true)`), `EmitContained` and the traced path. -/
theorem claims_at_most_once (hs : List Hook) (id : HookId) :
    onceCount (hs.foldl (fun s h => (claimFixed s h).2) ({} : Shared)).log id ≤ 1 := by
  have key : ∀ (hs : List Hook) (s : Shared), OnceInv s →
      OnceInv (hs.foldl (fun s h => (claimFixed s h).2) s) := by
    intro hs
    induction hs with
    | nil => intro s h; exact h
    | cons h hs ih => intro s hs'; exact ih _ (claimFixed_inv s h hs')
  have := key hs {} (by intro id; simp [onceCount]) id
  split at this <;> omega

-- ---------------------------------------------------------------------------
--  A lost claim is equivalent to the listener being absent (fixed code)
-- ---------------------------------------------------------------------------

/-- Per-dispatch invariant: the loop state is the reference loop fed only with the
    winners, and the trace plus the remaining listeners is exactly the snapshot. -/
def ProcInv (p : Proc) : Prop :=
  p.acc = feedAll p.mode (.running []) (winners p.trace) ∧
  p.trace.map (·.1) ++ p.todo = p.snap

theorem winners_append_single (tr : List (Hook × Bool)) (h : Hook) (b : Bool) :
    winners (tr ++ [(h, b)]) = winners tr ++ (if b then [h] else []) := by
  cases b <;> simp [winners, List.filterMap_append]

theorem Proc.step_inv (claim : ClaimSem) (p : Proc) (s : Shared) (hp : ProcInv p) :
    ProcInv (p.step claim s).1 := by
  obtain ⟨hacc, hsnap⟩ := hp
  unfold Proc.step
  split
  · exact ⟨hacc, hsnap⟩
  · exact ⟨hacc, hsnap⟩
  · rename_i fs h rest hacc' htodo
    refine ⟨?_, ?_⟩
    · simp only
      rw [winners_append_single]
      cases hb : (claim s h).1
      · simp only [Bool.false_eq_true, ite_false, List.append_nil]
        rw [Acc.feed_null]; exact hacc
      · simp only [ite_true]
        rw [feedAll_append, ← hacc]
        simp [feedAll]
    · simp only [List.map_append, List.map_cons, List.map_nil, List.append_assoc,
        List.singleton_append]
      rw [htodo] at hsnap
      exact hsnap

theorem Sys.apply_procInv (claim : ClaimSem) (sys : Sys) (e : Ev)
    (hs : ∀ p ∈ sys.procs, ProcInv p) : ∀ p ∈ (sys.apply claim e).procs, ProcInv p := by
  cases e with
  | add => exact hs
  | remove => exact hs
  | start m name =>
    intro p hp
    simp only [Sys.apply, List.mem_append, List.mem_singleton] at hp
    rcases hp with hp | hp
    · exact hs p hp
    · subst hp; exact ⟨rfl, by simp [Proc.start]⟩
  | step i =>
    simp only [Sys.apply]
    split
    · exact hs
    · rename_i p hget
      intro q hq
      have hpmem : p ∈ sys.procs := List.mem_of_getElem? hget
      rcases List.mem_or_eq_of_mem_set hq with hq | hq
      · exact hs q hq
      · subst hq; exact Proc.step_inv claim p _ (hs p hpmem)

theorem run_procInv (claim : ClaimSem) (evs : List Ev) (sys : Sys)
    (hs : ∀ p ∈ sys.procs, ProcInv p) : ∀ p ∈ (run claim evs sys).procs, ProcInv p := by
  induction evs generalizing sys with
  | nil => exact hs
  | cons e evs ih => exact ih _ (Sys.apply_procInv claim sys e hs)

/-- The snapshot with exactly the lost listeners deleted. -/
def Proc.snapWithoutLosers (p : Proc) : List Hook := winners p.trace ++ p.todo

/-- **Loser ≡ absent** (emit, serial, bail, parallel): in every reachable state of
    the fixed system, every stopped dispatch returns what the sequential reference
    dispatch returns on its snapshot with exactly the lost once-hooks removed. -/
theorem dispatch_loser_is_absent (evs : List Ev) (p : Proc)
    (hp : p ∈ (run claimFixed evs).procs) (hstop : p.stopped) :
    p.acc.finish = dispatch p.mode p.snapWithoutLosers ∧
    p.trace.map (·.1) ++ p.todo = p.snap := by
  obtain ⟨hacc, hsnap⟩ := run_procInv claimFixed evs {} (by simp) p hp
  refine ⟨?_, hsnap⟩
  unfold dispatch Proc.snapWithoutLosers
  rw [feedAll_append, ← hacc]
  rcases hstop with hd | ht
  · cases hA : p.acc with
    | running fs => rw [hA] at hd; simp [Acc.isDone] at hd
    | done r => rw [feedAll_done]
  · rw [ht]; rfl

/-- The same statement holds for the pre-fix code (where nobody ever loses), so the
    *only* behavioral difference introduced by the fix is which dispatch runs a
    once hook — never how a dispatch treats the listeners it does run. -/
theorem legacy_never_loses (evs : List Ev) (p : Proc)
    (hp : p ∈ (run claimLegacy evs).procs) : ∀ x ∈ p.trace, x.2 = true := by
  have key : ∀ (evs : List Ev) (sys : Sys),
      (∀ q ∈ sys.procs, ∀ x ∈ q.trace, x.2 = true) →
      ∀ q ∈ (run claimLegacy evs sys).procs, ∀ x ∈ q.trace, x.2 = true := by
    intro evs
    induction evs with
    | nil => intro sys h; exact h
    | cons e evs ih =>
      intro sys h
      apply ih
      cases e with
      | add => exact h
      | remove => exact h
      | start m name =>
        intro q hq
        simp only [Sys.apply, List.mem_append, List.mem_singleton] at hq
        rcases hq with hq | hq
        · exact h q hq
        · subst hq; simp [Proc.start]
      | step i =>
        simp only [Sys.apply]
        split
        · exact h
        · rename_i p' hget
          intro q hq
          rcases List.mem_or_eq_of_mem_set hq with hq | hq
          · exact h q hq
          · subst hq
            unfold Proc.step
            split
            · exact h p' (List.mem_of_getElem? hget)
            · exact h p' (List.mem_of_getElem? hget)
            · intro x hx
              simp only [List.mem_append, List.mem_singleton] at hx
              rcases hx with hx | hx
              · exact h p' (List.mem_of_getElem? hget) x hx
              · subst hx; rfl
  exact key evs {} (by simp) p hp

-- ---------------------------------------------------------------------------
--  Waterfall
-- ---------------------------------------------------------------------------

/-- A waterfall listener: either short-circuits with its own outcome (never calls
    `next`), or calls `next` exactly once and maps the downstream result
    (pass-through, transform, catch or rethrow). Multiple `next` calls: see F003. -/
inductive WBody where
  | short (o : Outcome)
  | around (wrap : Outcome → Outcome)

/-- Run one listener around the downstream chain. -/
def WBody.run : WBody → Outcome → Outcome
  | .short o, _      => o
  | .around f, inner => f inner

/-- Reference waterfall: listeners compose around `terminal` in list order. -/
def wfSpec (terminal : Outcome) : List WBody → Outcome
  | []      => terminal
  | b :: bs => b.run (wfSpec terminal bs)

/-- Current `WaterfallAsync.Next`: a listener whose claim is lost is skipped with
    `continue` — the chain proceeds to the next listener / terminal. The Bool is the
    claim outcome (always `true` for non-once hooks). -/
def wfFixed (terminal : Outcome) : List (WBody × Bool) → Outcome
  | []                => terminal
  | (_, false) :: bs  => wfFixed terminal bs
  | (b, true) :: bs   => b.run (wfFixed terminal bs)

def wWinners (xs : List (WBody × Bool)) : List WBody :=
  xs.filterMap (fun p => if p.2 then some p.1 else none)

/-- **Waterfall loser ≡ absent.** -/
theorem wf_loser_is_absent (terminal : Outcome) (xs : List (WBody × Bool)) :
    wfFixed terminal xs = wfSpec terminal (wWinners xs) := by
  induction xs with
  | nil => rfl
  | cons x xs ih =>
    obtain ⟨b, w⟩ := x
    cases w <;> simp [wfFixed, wWinners, wfSpec, ih] <;> rfl

/-- The alternative the C# comment rejects: treating a lost waterfall claim like
    `InvokeRaw` does (return `null` from that position) truncates the chain. -/
def wfNullSubst (terminal : Outcome) : List (WBody × Bool) → Outcome
  | []                => terminal
  | (_, false) :: _   => .ok .none
  | (b, true) :: bs   => b.run (wfNullSubst terminal bs)

theorem wf_null_substitution_is_not_absent :
    wfNullSubst (.ok (.val 42)) [(.short (.ok (.val 1)), false)] = .ok .none ∧
    wfSpec (.ok (.val 42)) (wWinners [(.short (.ok (.val 1)), false)]) = .ok (.val 42) := by
  decide

-- ---------------------------------------------------------------------------
--  F003 (pre-#1077 code): index-faithful model of the legacy `WaterfallAsync.Next`
-- ---------------------------------------------------------------------------

/-- Listener body for the index model: call `next` `k` times in sequence and
    return the last result (`k = 0` returns `ret`). -/
structure WIdx where
  calls : Nat
  ret   : Outcome := .ok .none
  deriving Repr

structure WState where
  index    : Int := -1      -- `var index = -1`
  termRuns : Nat := 0       -- times `terminal()` ran
  invoked  : List Nat := [] -- listener positions invoked
  deriving Repr

mutual
/-- `Next()` with explicit fuel (the C# recursion is bounded by listener behavior). -/
def wNext (hooks : List WIdx) (terminal : Outcome) : Nat → WState → Outcome × WState
  | 0, s => (.ok .none, s)
  | fuel + 1, s =>
    let i := s.index + 1
    let s := { s with index := i }
    if i ≥ hooks.length then (terminal, { s with termRuns := s.termRuns + 1 })
    else
      match hooks[i.toNat]? with
      | none => (terminal, s)
      | some h => wCallNextN hooks terminal fuel h.calls h.ret
          { s with invoked := s.invoked ++ [i.toNat] }
/-- A listener calling `next` `k` times. -/
def wCallNextN (hooks : List WIdx) (terminal : Outcome) : Nat → Nat → Outcome → WState → Outcome × WState
  | 0, _, last, s => (last, s)
  | _ + 1, 0, last, s => (last, s)
  | fuel + 1, k + 1, _, s =>
    let r := wNext hooks terminal fuel s
    wCallNextN hooks terminal fuel k r.1 r.2
end

/-- **F003**: one listener that calls `next` twice runs the terminal twice. -/
theorem f003_terminal_reruns :
    (wNext [{ calls := 2 }] (.ok (.val 42)) 10 {}).2.termRuns = 2 := by decide

/-- …and with two listeners the second `next` of the first listener skips the
    second listener and re-runs the terminal. -/
theorem f003_skips_and_reruns :
    let s := (wNext [{ calls := 2 }, { calls := 1 }] (.ok (.val 42)) 10 {}).2
    s.termRuns = 2 ∧ s.invoked = [0, 1] := by decide

-- ---------------------------------------------------------------------------
--  F003 fix (#1077): single-use per-position continuations
-- ---------------------------------------------------------------------------

/-! `WaterfallAsync` after #1077: `CreateNext(position)` hands every listener invocation its
own continuation that enters `position` (listener `i` receives the token `i + 1`; the
dispatch itself consumes token `0`).  Each token is claimed with
`Interlocked.Exchange(ref consumed, 1)`; a second call throws `InvalidOperationException`
without advancing.  Entering position `n = hooks.Count` runs the terminal.

The model below lets an adversary call **any** issued token **any** number of times in
**any** order (covering sequential re-calls, stored continuations called after the
listener returned, and concurrent calls — each claim is atomic).  A token is issued only
once its listener position was entered (`k = 0` or `k - 1 ∈ entered`). -/

structure WFix where
  consumed : List Nat := []   -- tokens whose single claim succeeded
  entered  : List Nat := []   -- listener positions invoked
  termRuns : Nat := 0         -- times `terminal()` ran
  rejected : Nat := 0         -- second calls that threw
  deriving Repr

/-- Token `k` is issued: the dispatch's own token, or the token handed to listener `k - 1`. -/
def WFix.issued (s : WFix) (k : Nat) : Bool := k == 0 || s.entered.contains (k - 1)

/-- One call of continuation token `k` against `n` listeners (`CreateNext(k)` invoked). -/
def wfCall (n : Nat) (s : WFix) (k : Nat) : WFix :=
  if k > n || !s.issued k then s                 -- no such continuation exists
  else if s.consumed.contains k then { s with rejected := s.rejected + 1 }
  else
    let s := { s with consumed := k :: s.consumed }
    if k = n then { s with termRuns := s.termRuns + 1 }
    else { s with entered := k :: s.entered }

def wfRun (n : Nat) (calls : List Nat) : WFix := calls.foldl (wfCall n) {}

/-- Invariant: the terminal ran once exactly when token `n` was consumed, otherwise never. -/
def WFix.Inv (n : Nat) (s : WFix) : Prop := s.termRuns = if n ∈ s.consumed then 1 else 0

theorem wfCall_inv (n : Nat) (s : WFix) (k : Nat) (h : s.Inv n) : (wfCall n s k).Inv n := by
  unfold wfCall WFix.Inv at *
  by_cases hk : (k > n || !s.issued k) = true
  · simp only [hk, ite_true]; exact h
  · simp only [hk, ite_false, Bool.false_eq_true]
    by_cases hc : s.consumed.contains k = true
    · simp only [hc, ite_true]; exact h
    · simp only [hc, ite_false, Bool.false_eq_true]
      have hk' : k ∉ s.consumed := by simpa using hc
      by_cases hn : k = n
      · subst hn
        simp only [ite_true, List.mem_cons, true_or, ite_true]
        simp only [hk', ite_false] at h
        omega
      · simp only [hn, ite_false, List.mem_cons]
        have : (n = k ∨ n ∈ s.consumed) ↔ n ∈ s.consumed := by
          constructor
          · rintro (h' | h')
            · exact absurd h'.symm hn
            · exact h'
          · exact Or.inr
        simp only [this]
        exact h

theorem wfRun_inv_from (n : Nat) (calls : List Nat) (s : WFix) (h : s.Inv n) :
    (calls.foldl (wfCall n) s).Inv n := by
  induction calls generalizing s with
  | nil => exact h
  | cons k ks ih => exact ih _ (wfCall_inv n s k h)

/-- **#1077 terminal-once**: for every listener count and every adversarial sequence of
    continuation calls, the terminal runs at most once. -/
theorem wf_terminal_at_most_once (n : Nat) (calls : List Nat) : (wfRun n calls).termRuns ≤ 1 := by
  have h := wfRun_inv_from n calls {} (by simp [WFix.Inv])
  unfold WFix.Inv at h
  unfold wfRun
  split at h <;> omega

/-- Regression of `f003_terminal_reruns`: one listener (`n = 1`) calling its `next` twice —
    the dispatch consumes token 0, the listener calls token 1 twice. The terminal runs
    once and the second call is rejected. -/
theorem wf_fixed_double_next_rejected :
    let s := wfRun 1 [0, 1, 1]
    s.termRuns = 1 ∧ s.rejected = 1 := by decide

/-- Regression of `f003_skips_and_reruns`: with two listeners, the first listener's second
    `next` (token 1 again) neither skips the second listener nor re-runs the terminal. -/
theorem wf_fixed_no_skip :
    let s := wfRun 2 [0, 1, 2, 1]
    s.termRuns = 1 ∧ s.rejected = 1 ∧ s.entered = [1, 0] := by decide

-- ---------------------------------------------------------------------------
--  Executable spot-checks of the reference semantics
-- ---------------------------------------------------------------------------

private def hk (id : Nat) (o : Outcome) : Hook := { id, name := "e", once := false, outcome := o }

example : dispatch .serial [hk 0 (.ok .fls), hk 1 (.ok .none), hk 2 (.ok (.val 1))] = .ok (.val 1) := by decide
example : dispatch .serial [hk 0 (.ok (.val 1)), hk 1 (.throw 7)] = .ok (.val 1) := by decide
example : dispatch .serial [hk 0 (.throw 7), hk 1 (.ok (.val 1))] = .threw 7 := by decide
example : dispatch .serial [] = .ok .none := by decide
example : dispatch .emit [hk 0 (.ok (.val 1)), hk 1 (.throw 7), hk 2 (.throw 8)] = .threw 7 := by decide
example : dispatch .parallel [hk 0 (.throw 7), hk 1 (.ok (.val 1)), hk 2 (.throw 8)] = .aggregate [7, 8] := by decide
example : dispatch .parallel [hk 0 (.ok (.val 1))] = .ok .none := by decide

/-- `prepend` inserts before the first hook of the same name only. -/
example :
    (addHook [hk 0 (.ok .none), { hk 1 (.ok .none) with name := "f" }]
      { hk 2 (.ok .none) with name := "f" } true).map (·.id) = [0, 2, 1] := by decide

/-- A snapshot taken after a once hook was claimed (and removed) no longer contains it. -/
example :
    let r := run claimFixed
      [.add "e" true (.ok (.val 1)) true false, .start .emit "e", .step 0, .start .emit "e"]
    (r.procs.map (·.snap.length)) = [1, 0] := by decide

private def activeRemoval : List Ev :=
  [.add "e" false (.ok .none) true false, .add "e" false (.throw 9) true false,
   .add "e" false (.ok .none) true false, .start .emit "e", .step 0,
   .remove 1, .step 0, .step 0]

theorem stale_callback_before_removal_fix :
    (run claimBeforeRemovalFix activeRemoval).shared.log.map (·.id) = [0, 1] := by decide

theorem removal_continues_dispatch :
    (run claimFixed activeRemoval).shared.log.map (·.id) = [0, 2] := by decide

theorem removal_prevents_claim (sys : Sys) (h : Hook) :
    let after := (sys.apply claimFixed (.remove h.id)).shared
    claimFixed after h = (false, after) := by
  simp [claimFixed, Sys.apply]

end LongeFormal.Cordis.Events
