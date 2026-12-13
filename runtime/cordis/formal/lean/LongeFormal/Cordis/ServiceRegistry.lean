/-!
# Service registry — formal model

## Modeled source
- `src/Cordis/Registry.cs` (`Registry`), every mutation being one `lock (_gate)` section:
  - `Provide` (duplicate-key rejection, aborted-batch rejection, published vs reserved,
    `PrepareSatisfiedPluginsLocked` when published);
  - `SetOwnedAsync` (`AssertOwner`, `ReferenceEquals` early-out, restart of every
    `_active ∪ _failed` handle injecting the key, only when the entry is published);
  - `RemoveRegistrationAsync` (removes only while the registration is still the
    authoritative one — `ReferenceEquals(existing.Registration, registration)`;
    reserved: invalidate; published: `_pending` dependents get the key added to
    `handle.Pending` and `FiberEntry.Missing`, `_active ∪ _failed` dependents move to
    `_pending` with a deactivation request);
  - `Track`, `PrepareSatisfiedPluginsLocked`, `CommitPublicationBatchLocked`,
    `AbortPublicationBatchLocked`;
  - `ServiceRegistration.DisposeAsync` (single `_disposal`, later calls join) and
    `AttachToScope` (late attach after cleanup finished disposes immediately).
- `src/Cordis/Context.cs` `Provide` / `SetAsync`: both run the registry mutation as the
  `publish` action of `Scope.RegisterEffect`, i.e. under `TryRunWhileHierarchyActive`
  (see `EffectScope.lean` for the rejection during scope disposal).

## Modeling assumptions
- Service keys, registrations, scopes and fibers are `Nat` identities
  (`ReferenceEquals` = `==`).  Instance identity is a `Nat` value.
- A fiber records both the registry list it is in (`_pending` / `_active` / `_failed`,
  field `list`) and the separately maintained `FiberEntry` projection (`bucket`,
  `missing`), because C# keeps them separately and they can diverge.
- `handle.Pending` is `pendingSet`.  C# sets are modeled as lists; statements use
  membership only.
- Reconcile requests are returned, not executed; `ConvergeAsync` awaits exactly the
  returned list (plus the service event), so "waits for" = "is in the returned list".
- `DesiredGeneration` bumps are modeled as `desired + 1` per `PrepareReconcile`.

## Abstracted away
- `ReconcileAsync` execution, `_lifecycle` serialization, `Settlement` / `Predecessor`
  chains, `CaptureReconcileFailureAsync` bucket fix-ups after a reconcile completes,
  `LifecycleEvents.Service`, owner-fiber attribution, `_generation` / service generation
  counters, `Untrack` / `CompleteUntrack` retiring bookkeeping.
-/

namespace LongeFormal.Cordis.Registry

abbrev Key := Nat
abbrev RegId := Nat
abbrev ScopeId := Nat
abbrev FiberId := Nat

/-- One `_services` entry. -/
structure Entry where
  key       : Key
  value     : Nat
  reg       : RegId
  owner     : ScopeId
  published : Bool
  deriving DecidableEq, Repr

/-- Which of `_pending` / `_active` / `_failed` holds the handle (`none`: untracked). -/
inductive ListTag where
  | pending
  | active
  | failed
  | none
  deriving DecidableEq, Repr

/-- `FiberBucket` as stored in `FiberEntry.Bucket`. -/
inductive Bucket where
  | pending
  | active
  | failed
  | retiring
  deriving DecidableEq, Repr

structure Fiber where
  id         : FiberId
  inject     : List Key
  list       : ListTag
  bucket     : Bucket
  missing    : List Key          -- `FiberEntry.Missing` (what `SnapshotFibers` reports)
  pendingSet : Option (List Key) -- `handle.Pending`
  desired    : Nat               -- `DesiredGeneration`
  deriving DecidableEq, Repr

/-- A `PluginHandle.ReconcileRequest` produced under the gate. -/
structure Request where
  fiber   : FiberId
  active  : Bool
  restart : Bool
  cause   : Option RegId  -- cleanup cause registration (`CleanupCauseLease`)
  deriving DecidableEq, Repr

inductive BatchState where
  | open_
  | committed
  | aborted
  deriving DecidableEq, Repr

structure Reg where
  services : List Entry := []
  fibers   : List Fiber := []
  nextReg  : Nat := 0
  deriving DecidableEq, Repr

inductive Err where
  | duplicate
  | batchAborted
  | notProvided
  | notOwner
  deriving DecidableEq, Repr

-- ---------------------------------------------------------------------------
--  Queries
-- ---------------------------------------------------------------------------

def Reg.find (r : Reg) (k : Key) : Option Entry := r.services.find? (·.key == k)

/-- `IsPublishedLocked` / `Has`. -/
def Reg.isPublished (r : Reg) (k : Key) : Bool :=
  r.services.any (fun e => e.key == k && e.published)

/-- `MissingDependencies(handle)`. -/
def Reg.missingDeps (r : Reg) (f : Fiber) : List Key :=
  f.inject.filter (fun k => !r.isPublished k)

def Fiber.running (f : Fiber) : Bool := f.list == .active || f.list == .failed

-- ---------------------------------------------------------------------------
--  Activation-graph transitions shared by several operations
-- ---------------------------------------------------------------------------

/-- One handle of `PrepareSatisfiedPluginsLocked`. -/
def prepareOne (r : Reg) (f : Fiber) : Fiber × List Request :=
  if f.list = .pending then
    let m := r.missingDeps f
    if m = [] then
      ({ f with list := .active, bucket := .active, pendingSet := none, missing := [],
                desired := f.desired + 1 },
       [{ fiber := f.id, active := true, restart := true, cause := none }])
    else
      -- `handle.Pending = missing; continue;` — `FiberEntry.Missing` is NOT refreshed.
      ({ f with pendingSet := some m }, [])
  else (f, [])

/-- `PrepareSatisfiedPluginsLocked`. -/
def Reg.prepareSatisfied (r : Reg) : Reg × List Request :=
  let rs := r.fibers.map (prepareOne r)
  ({ r with fibers := rs.map (·.1) }, rs.flatMap (·.2))

-- ---------------------------------------------------------------------------
--  Operations
-- ---------------------------------------------------------------------------

/-- `Provide(key, instance, owner, batch)`; `batch = none` is an unbatched provide.
    Returns the new registration id with the activation requests. -/
def Reg.provide (r : Reg) (k : Key) (v : Nat) (owner : ScopeId) (batch : Option BatchState) :
    Except Err (Reg × RegId × List Request) :=
  if r.services.any (·.key == k) then .error .duplicate
  else if batch = some .aborted then .error .batchAborted
  else
    let published := batch = none ∨ batch = some .committed
    let e : Entry := { key := k, value := v, reg := r.nextReg, owner, published := decide published }
    let r1 := { r with services := r.services ++ [e], nextReg := r.nextReg + 1 }
    if published then
      let (r2, reqs) := r1.prepareSatisfied
      .ok (r2, e.reg, reqs)
    else .ok (r1, e.reg, [])

/-- One handle of the `SetOwnedAsync` restart loop. -/
def restartOne (k : Key) (reg : RegId) (f : Fiber) : Fiber × List Request :=
  if f.running && f.inject.contains k then
    ({ f with bucket := .active, missing := [], desired := f.desired + 1 },
     [{ fiber := f.id, active := true, restart := true, cause := some reg }])
  else (f, [])

/-- `SetOwnedAsync(key, instance, owner)`. -/
def Reg.setOwned (r : Reg) (k : Key) (v : Nat) (caller : ScopeId) :
    Except Err (Reg × List Request) :=
  match r.find k with
  | none => .error .notProvided
  | some e =>
    if e.owner ≠ caller then .error .notOwner
    else if e.value = v then .ok (r, [])
    else
      let r1 := { r with services := r.services.map (fun x => if x.key == k then { x with value := v } else x) }
      if !e.published then .ok (r1, [])
      else
        let rs := r1.fibers.map (restartOne k e.reg)
        .ok ({ r1 with fibers := rs.map (·.1) }, rs.flatMap (·.2))

/-- One handle of the published branch of `RemoveRegistrationAsync`; `r'` is the
    registry after the entry was removed. -/
def removeOne (r' : Reg) (k : Key) (reg : RegId) (f : Fiber) : Fiber × List Request :=
  if f.inject.contains k then
    if f.list = .pending then
      ({ f with pendingSet := some ((f.pendingSet.getD []).insert k), missing := f.missing.insert k }, [])
    else if f.running then
      let m := r'.missingDeps f
      ({ f with list := .pending, bucket := .pending, pendingSet := some m, missing := m,
                desired := f.desired + 1 },
       [{ fiber := f.id, active := false, restart := false, cause := some reg }])
    else (f, [])
  else (f, [])

/-- `RemoveRegistrationAsync(registration)` for a registration of key `k`. -/
def Reg.removeRegistration (r : Reg) (k : Key) (reg : RegId) : Reg × List Request :=
  match r.find k with
  | none => (r, [])
  | some e =>
    if e.reg ≠ reg then (r, [])     -- stale registration: not authoritative any more
    else
      let r1 := { r with services := r.services.filter (·.key != k) }
      if !e.published then (r1, [])
      else
        let rs := r1.fibers.map (removeOne r1 k reg)
        ({ r1 with fibers := rs.map (·.1) }, rs.flatMap (·.2))

/-- `Track(handle)`. -/
def Reg.track (r : Reg) (id : FiberId) (inject : List Key) : Reg × List Request :=
  let f : Fiber := { id, inject, list := .pending, bucket := .pending, missing := [],
                     pendingSet := none, desired := 0 }
  let m := r.missingDeps f
  if m = [] then
    ({ r with fibers := r.fibers ++ [{ f with list := .active, bucket := .active, desired := 1 }] },
     [{ fiber := id, active := true, restart := false, cause := none }])
  else
    ({ r with fibers := r.fibers ++ [{ f with pendingSet := some m, missing := m, desired := 1 }] }, [])

/-- `CommitPublicationBatchLocked` for the registrations `regs` of a ready batch
    (successful `TryCommitPublication` for each), then `PrepareSatisfiedPluginsLocked`. -/
def Reg.commitBatch (r : Reg) (regs : List RegId) : Reg × List Request :=
  let r1 : Reg := { r with services := r.services.map (fun (e : Entry) =>
    if regs.contains e.reg && !e.published then { e with published := true } else e) }
  r1.prepareSatisfied

/-- `AbortPublicationBatchLocked`: remove the batch's still-reserved entries. -/
def Reg.abortBatch (r : Reg) (regs : List RegId) : Reg :=
  { r with services := r.services.filter (fun (e : Entry) => !(regs.contains e.reg && !e.published)) }

-- ---------------------------------------------------------------------------
--  ServiceRegistration disposal
-- ---------------------------------------------------------------------------

/-- The part of `ServiceRegistration` relevant to disposal. -/
structure RegHandle where
  disposal        : Option Nat := none   -- `_disposal`
  cleanupFinished : Bool := false
  scopeAttached   : Bool := false
  removals        : Nat := 0             -- times `RemoveRegistrationAsync` was started
  deriving DecidableEq, Repr

/-- `DisposeAsync`: the first call starts removal; later calls join the same task. -/
def RegHandle.dispose (h : RegHandle) (fresh : Nat) : Nat × RegHandle :=
  match h.disposal with
  | some t => (t, h)
  | none => (fresh, { h with disposal := some fresh, removals := h.removals + 1 })

/-- `AttachToScope`: returns whether the scope registration is disposed immediately. -/
def RegHandle.attachToScope (h : RegHandle) : Bool × RegHandle :=
  if h.cleanupFinished then (true, h) else (false, { h with scopeAttached := true })

-- ---------------------------------------------------------------------------
--  Service-level properties
-- ---------------------------------------------------------------------------

theorem provide_duplicate_rejects (r : Reg) (k : Key) (v : Nat) (o : ScopeId)
    (b : Option BatchState) (hdup : r.services.any (·.key == k) = true) :
    r.provide k v o b = .error .duplicate := by
  simp [Reg.provide, hdup]

theorem provide_into_aborted_batch_rejects (r : Reg) (k : Key) (v : Nat) (o : ScopeId)
    (hnew : r.services.any (·.key == k) = false) :
    r.provide k v o (some .aborted) = .error .batchAborted := by
  simp [Reg.provide, hnew]

/-- A reservation (provide inside an open batch) is invisible and activates nobody. -/
theorem reserved_invisible (r : Reg) (k : Key) (v : Nat) (o : ScopeId)
    (hnew : r.services.any (·.key == k) = false) (hpub : r.isPublished k = false) :
    let r' : Reg := { r with services := r.services ++ [⟨k, v, r.nextReg, o, false⟩],
                             nextReg := r.nextReg + 1 }
    r.provide k v o (some .open_) = .ok (r', r.nextReg, []) ∧ r'.isPublished k = false := by
  refine ⟨by simp [Reg.provide, hnew], ?_⟩
  simp only [Reg.isPublished, List.any_append, List.any_cons, List.any_nil, Bool.and_false,
    Bool.or_false] at hpub ⊢
  exact hpub

/-- Committing a batch publishes every reserved entry of the batch. -/
theorem commitBatch_publishes (r : Reg) (regs : List RegId) (e : Entry)
    (he : e ∈ r.services) (hreg : regs.contains e.reg = true) :
    (r.commitBatch regs).1.isPublished e.key = true := by
  simp only [Reg.commitBatch, Reg.prepareSatisfied, Reg.isPublished, List.any_eq_true]
  refine ⟨if regs.contains e.reg && !e.published then { e with published := true } else e,
    List.mem_map.mpr ⟨e, he, rfl⟩, ?_⟩
  have hm : e.reg ∈ regs := by simpa using hreg
  cases hp : e.published <;> simp [hm, hp]

/-- Aborting a batch publishes nothing and removes exactly its reservations. -/
theorem abortBatch_publishes_nothing (r : Reg) (regs : List RegId) (k : Key) :
    (r.abortBatch regs).isPublished k = true → r.isPublished k = true := by
  simp only [Reg.abortBatch, Reg.isPublished, List.any_eq_true, List.mem_filter]
  rintro ⟨e, ⟨he, _⟩, hk⟩
  exact ⟨e, he, hk⟩

theorem abortBatch_removes_reservations (r : Reg) (regs : List RegId) (e : Entry)
    (hreg : regs.contains e.reg = true) (hres : e.published = false) :
    e ∉ (r.abortBatch regs).services := by
  simp only [List.contains_iff_mem] at hreg
  simp [Reg.abortBatch, hreg, hres]

theorem setOwned_non_owner_fails (r : Reg) (k : Key) (v : Nat) (caller : ScopeId) (e : Entry)
    (hfound : r.find k = some e) (hown : e.owner ≠ caller) :
    r.setOwned k v caller = .error .notOwner := by
  simp [Reg.setOwned, hfound, hown]

theorem setOwned_same_instance_noop (r : Reg) (k : Key) (v : Nat) (caller : ScopeId) (e : Entry)
    (hfound : r.find k = some e) (hown : e.owner = caller) (hsame : e.value = v) :
    r.setOwned k v caller = .ok (r, []) := by
  simp [Reg.setOwned, hfound, hown, hsame]

/-- **Re-registration safety**: a late removal of a registration that is no longer
    authoritative for its key (the key was re-provided by a new registration) changes
    nothing and deactivates nobody. -/
theorem remove_stale_noop (r : Reg) (k : Key) (reg : RegId) (e : Entry)
    (hfound : r.find k = some e) (hstale : e.reg ≠ reg) :
    r.removeRegistration k reg = (r, []) := by
  simp [Reg.removeRegistration, hfound, hstale]

theorem dispose_idempotent (h : RegHandle) (t1 t2 : Nat) :
    let a := h.dispose t1
    let b := a.2.dispose t2
    b.1 = a.1 ∧ b.2 = a.2 ∧ b.2.removals ≤ h.removals + 1 := by
  cases hd : h.disposal <;> simp [RegHandle.dispose, hd]

theorem attach_after_cleanup_disposes (h : RegHandle) (hf : h.cleanupFinished = true) :
    (h.attachToScope).1 = true := by
  simp [RegHandle.attachToScope, hf]

-- Executable spot-checks.
example :
    (match (({} : Reg).provide 1 10 7 none) with
     | .ok (r, _, _) => r.isPublished 1 && (r.provide 1 11 8 none).toOption.isNone
     | .error _ => false) = true := by decide

end LongeFormal.Cordis.Registry
