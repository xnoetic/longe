import LongeFormal.Cordis.ServiceRegistry

/-!
# Registry activation graph — formal model

## Modeled source
- `src/Cordis/Registry.cs`: `Track`, `PrepareSatisfiedPluginsLocked`,
  `RemoveRegistrationAsync` (dependent deactivation + `ConvergeAsync`),
  `SetOwnedAsync` (dependent restart + `ConvergeAsync`), `SnapshotRuntimeLocked`
  (the `FiberSnapshot.Missing` projection).
- Transitions are those of `ServiceRegistry.lean`; this module states and proves the
  activation-graph properties.
- `src/Cordis/PluginHandle.cs`：`Activate` 在入口检查父 scope；`ReconcileAsync`
  在 awaited 清理后再次检查；`ApplySafely` 将 Fork 阶段的特定 Context
  `ObjectDisposedException` 且 handle/parent 已退休的分支归类为预期取消。
  #1002 的 `guardParentDisposed` 合并这三层保护：`.ok` 只表示不把这一类
  父退休竞态作为插件 apply 故障传播，不表示 Fork 内从未抛出异常。
  假定清理成功；其它插件异常、清理失败、desired-generation 调度及完成活性
  不在该布尔模型中，由运行时测试覆盖。

## Results
- (service disappears → dependents back to pending)
  `remove_repends_running_dependent`, `remove_marks_pending_dependent`,
  `remove_leaves_non_dependents`.
- (provider unload waits for dependent cleanup) `remove_requests_exactly_running_dependents`:
  the deactivation requests `ConvergeAsync` awaits are exactly one per running
  dependent, each carrying the registration as cleanup cause (so an immediate
  re-entrant `DisposeAsync` from that cleanup is recognized as inline, not a deadlock).
- (same provider updates the instance → dependents restart)
  `setOwned_requests_exactly_running_dependents`, `setOwned_restart_bucket`;
  pending dependents are not restarted (they are not running).
- (re-registration while/after the provider is disposed) `reprovide_scenario`
  (end-to-end: remove, re-provide, late stale removal is a no-op) together with
  `remove_stale_noop` / `provide_into_aborted_batch_rejects` (ServiceRegistry.lean) and
  `register_rejected_in_disposing_subtree` (EffectScope.lean).
- `prepareSatisfied_pending_set_accurate` — `handle.Pending` of every still-pending handle is
  recomputed on publication.
- **New defect (low)** `stale_missing_counterexample`: `FiberEntry.Missing` — what
  `SnapshotFibers` / `SnapshotRuntime` report for a pending fiber — is *not* refreshed by
  `PrepareSatisfiedPluginsLocked`, so a pending fiber keeps reporting a dependency that
  is already published, contradicting the `FiberSnapshot.Missing` contract
  ("Declared dependencies not currently published").  See
  `findings/cordis-stale-pending-missing.md`.  `fixed_missing_accurate` shows the
  one-line fix (refresh `Missing` alongside `handle.Pending`) restores the contract.
-/

namespace LongeFormal.Cordis.Registry

-- ---------------------------------------------------------------------------
--  Helpers
-- ---------------------------------------------------------------------------

theorem flatMap_snd_map {α β γ} (xs : List α) (g : α → β × List γ) :
    (xs.map g).flatMap (·.2) = xs.flatMap (fun a => (g a).2) := by
  induction xs with
  | nil => rfl
  | cons x xs ih => simp [ih]

theorem mem_map_fst {α β γ} {xs : List α} {g : α → β × γ} {a : α} (h : a ∈ xs) :
    (g a).1 ∈ (xs.map g).map (·.1) := by
  simp only [List.map_map]
  exact List.mem_map.mpr ⟨a, h, rfl⟩

/-- Membership in the published set after removing every entry of `k`. -/
theorem isPublished_filter_self (r : Reg) (k : Key) :
    ({ r with services := r.services.filter (·.key != k) } : Reg).isPublished k = false := by
  simp only [Reg.isPublished, List.any_eq_false, List.mem_filter, bne_iff_ne, ne_eq,
    Bool.and_eq_true, beq_iff_eq, not_and, Bool.not_eq_true]
  intro e ⟨_, hne⟩ heq
  exact absurd heq hne

theorem removeRegistration_published (r : Reg) (k : Key) (e : Entry)
    (hfound : r.find k = some e) (hpub : e.published = true) :
    let r1 : Reg := { r with services := r.services.filter (·.key != k) }
    let rs := r1.fibers.map (removeOne r1 k e.reg)
    r.removeRegistration k e.reg = ({ r1 with fibers := rs.map (·.1) }, rs.flatMap (·.2)) := by
  simp [Reg.removeRegistration, hfound, hpub]

-- ---------------------------------------------------------------------------
--  (a) A disappearing service sends running dependents back to pending
-- ---------------------------------------------------------------------------

theorem remove_repends_running_dependent (r : Reg) (k : Key) (e : Entry) (f : Fiber)
    (hfound : r.find k = some e) (hpub : e.published = true)
    (hf : f ∈ r.fibers) (hrun : f.running = true) (hdep : k ∈ f.inject) :
    ∃ f' ∈ (r.removeRegistration k e.reg).1.fibers,
      f'.id = f.id ∧ f'.list = .pending ∧ f'.bucket = .pending ∧
      k ∈ f'.missing ∧ (∃ m, f'.pendingSet = some m ∧ k ∈ m) ∧ f'.desired = f.desired + 1 := by
  rw [removeRegistration_published r k e hfound hpub]
  have hnp : f.list ≠ .pending := by
    intro h; simp [Fiber.running, h] at hrun
  refine ⟨_, mem_map_fst hf, ?_⟩
  have hm : k ∈ ({ r with services := r.services.filter (·.key != k) } : Reg).missingDeps f := by
    simp only [Reg.missingDeps, List.mem_filter]
    exact ⟨hdep, by rw [isPublished_filter_self]; rfl⟩
  simp [removeOne, hdep, hnp, hrun, hm]

theorem remove_marks_pending_dependent (r : Reg) (k : Key) (e : Entry) (f : Fiber)
    (hfound : r.find k = some e) (hpub : e.published = true)
    (hf : f ∈ r.fibers) (hpend : f.list = .pending) (hdep : k ∈ f.inject) :
    ∃ f' ∈ (r.removeRegistration k e.reg).1.fibers,
      f'.id = f.id ∧ f'.list = .pending ∧ k ∈ f'.missing ∧
      (∃ m, f'.pendingSet = some m ∧ k ∈ m) := by
  rw [removeRegistration_published r k e hfound hpub]
  refine ⟨_, mem_map_fst hf, ?_⟩
  simp [removeOne, hdep, hpend]

theorem remove_leaves_non_dependents (r : Reg) (k : Key) (e : Entry) (f : Fiber)
    (hfound : r.find k = some e) (hpub : e.published = true)
    (hf : f ∈ r.fibers) (hdep : k ∉ f.inject) :
    f ∈ (r.removeRegistration k e.reg).1.fibers := by
  rw [removeRegistration_published r k e hfound hpub]
  have h := mem_map_fst (g := removeOne ({ r with services := r.services.filter (·.key != k) } : Reg) k e.reg) hf
  have heq : (removeOne ({ r with services := r.services.filter (·.key != k) } : Reg) k e.reg f).1 = f := by
    simp [removeOne, hdep]
  rw [heq] at h
  exact h

-- ---------------------------------------------------------------------------
--  (d) The provider's removal waits for exactly the running dependents
-- ---------------------------------------------------------------------------

theorem removeOne_requests (r' : Reg) (k : Key) (reg : RegId) : ∀ fs : List Fiber,
    fs.flatMap (fun a => (removeOne r' k reg a).2) =
      (fs.filter (fun f => f.running && f.inject.contains k)).map
        (fun f => { fiber := f.id, active := false, restart := false, cause := some reg })
  | [] => rfl
  | f :: fs => by
    simp only [List.flatMap_cons, List.filter_cons]
    rw [removeOne_requests r' k reg fs]
    by_cases hc : k ∈ f.inject <;> by_cases hp : f.list = .pending <;>
      by_cases hr : f.running = true <;> simp_all [removeOne, Fiber.running]

theorem restartOne_requests (k : Key) (reg : RegId) : ∀ fs : List Fiber,
    fs.flatMap (fun a => (restartOne k reg a).2) =
      (fs.filter (fun f => f.running && f.inject.contains k)).map
        (fun f => { fiber := f.id, active := true, restart := true, cause := some reg })
  | [] => rfl
  | f :: fs => by
    simp only [List.flatMap_cons, List.filter_cons]
    rw [restartOne_requests k reg fs]
    by_cases hc : k ∈ f.inject <;> by_cases hr : f.running = true <;> simp_all [restartOne]

/-- `ConvergeAsync(key, "remove", toDeactivate)` awaits exactly one deactivation per
    dependent that was in `_active ∪ _failed`, with this registration as cleanup cause.
    `Provide`'s scope disposer awaits `ServiceRegistration.DisposeAsync`, which awaits
    this convergence — so a provider's scope disposal waits for dependents' cleanup. -/
theorem remove_requests_exactly_running_dependents (r : Reg) (k : Key) (e : Entry)
    (hfound : r.find k = some e) (hpub : e.published = true) :
    (r.removeRegistration k e.reg).2 =
      (r.fibers.filter (fun f => f.running && f.inject.contains k)).map
        (fun f => { fiber := f.id, active := false, restart := false, cause := some e.reg }) := by
  rw [removeRegistration_published r k e hfound hpub]
  simp only [flatMap_snd_map]
  exact removeOne_requests _ k e.reg r.fibers

-- ---------------------------------------------------------------------------
--  (b) The same provider updating the instance restarts running dependents
-- ---------------------------------------------------------------------------

theorem setOwned_published (r : Reg) (k : Key) (v : Nat) (e : Entry)
    (hfound : r.find k = some e) (hdiff : e.value ≠ v) (hpub : e.published = true) :
    let r1 : Reg := { r with services := r.services.map (fun x => if x.key == k then { x with value := v } else x) }
    let rs := r1.fibers.map (restartOne k e.reg)
    r.setOwned k v e.owner = .ok ({ r1 with fibers := rs.map (·.1) }, rs.flatMap (·.2)) := by
  simp [Reg.setOwned, hfound, hdiff, hpub]

theorem setOwned_requests_exactly_running_dependents (r : Reg) (k : Key) (v : Nat) (e : Entry)
    (hfound : r.find k = some e) (hdiff : e.value ≠ v) (hpub : e.published = true) :
    (r.setOwned k v e.owner).map (·.2) = .ok
      ((r.fibers.filter (fun f => f.running && f.inject.contains k)).map
        (fun f => { fiber := f.id, active := true, restart := true, cause := some e.reg })) := by
  rw [setOwned_published r k v e hfound hdiff hpub]
  simp only [Except.map, flatMap_snd_map]
  rw [restartOne_requests]

theorem setOwned_restart_bucket (r : Reg) (k : Key) (v : Nat) (e : Entry) (f : Fiber)
    (hfound : r.find k = some e) (hdiff : e.value ≠ v) (hpub : e.published = true)
    (hf : f ∈ r.fibers) (hrun : f.running = true) (hdep : k ∈ f.inject) :
    ∃ r', r.setOwned k v e.owner = .ok r' ∧
      ∃ f' ∈ r'.1.fibers, f'.id = f.id ∧ f'.bucket = .active ∧ f'.desired = f.desired + 1 := by
  rw [setOwned_published r k v e hfound hdiff hpub]
  refine ⟨_, rfl, _, mem_map_fst hf, ?_⟩
  simp [restartOne, hdep, hrun]

/-- An unpublished (reserved) service can be updated without restarting anybody. -/
theorem setOwned_reserved_no_restart (r : Reg) (k : Key) (v : Nat) (e : Entry)
    (hfound : r.find k = some e) (hdiff : e.value ≠ v) (hpub : e.published = false) :
    ∃ r', r.setOwned k v e.owner = .ok (r', []) := by
  simp [Reg.setOwned, hfound, hdiff, hpub]

-- ---------------------------------------------------------------------------
--  Publication activates satisfied pending handles; `handle.Pending` stays accurate
-- ---------------------------------------------------------------------------

theorem prepareSatisfied_pending_set_accurate (r : Reg) (f' : Fiber)
    (hf' : f' ∈ r.prepareSatisfied.1.fibers) (hpend : f'.list = .pending) :
    ∃ f ∈ r.fibers, f'.id = f.id ∧ f'.inject = f.inject ∧ f'.pendingSet = some (r.missingDeps f)
      ∧ r.missingDeps f ≠ [] := by
  simp only [Reg.prepareSatisfied, List.map_map, List.mem_map, Function.comp_def] at hf'
  obtain ⟨f, hf, rfl⟩ := hf'
  refine ⟨f, hf, ?_⟩
  unfold prepareOne at hpend ⊢
  by_cases hp : f.list = .pending
  · by_cases hm : r.missingDeps f = []
    · simp [hp, hm] at hpend
    · simp [hp, hm]
  · simp [hp] at hpend

theorem prepareSatisfied_activates (r : Reg) (f : Fiber)
    (hf : f ∈ r.fibers) (hpend : f.list = .pending) (hsat : r.missingDeps f = []) :
    ∃ f' ∈ r.prepareSatisfied.1.fibers, f'.id = f.id ∧ f'.list = .active ∧ f'.bucket = .active ∧
      ({ fiber := f.id, active := true, restart := true, cause := none } : Request)
        ∈ r.prepareSatisfied.2 := by
  refine ⟨_, mem_map_fst (g := prepareOne r) hf, ?_, ?_, ?_, ?_⟩
  · simp [prepareOne, hpend, hsat]
  · simp [prepareOne, hpend, hsat]
  · simp [prepareOne, hpend, hsat]
  · simp only [Reg.prepareSatisfied, flatMap_snd_map, List.mem_flatMap]
    exact ⟨f, hf, by simp [prepareOne, hpend, hsat]⟩

-- ---------------------------------------------------------------------------
--  New defect: stale `FiberEntry.Missing` for pending fibers
-- ---------------------------------------------------------------------------

/-- What `SnapshotRuntimeLocked` reports as `FiberSnapshot.Missing`. -/
def snapshotMissing (r : Reg) (f : Fiber) : List Key :=
  match f.bucket with
  | .pending => f.missing
  | .failed  => r.missingDeps f
  | _        => []

/-- Contract of `FiberSnapshot.Missing`: "Declared dependencies not currently published;
    empty outside Pending". -/
def missingContract (r : Reg) : Prop :=
  ∀ f ∈ r.fibers, f.bucket = .pending → snapshotMissing r f = r.missingDeps f

instance (r : Reg) : Decidable (missingContract r) := by
  unfold missingContract; infer_instance

/-- Track a plugin injecting keys 1 and 2 (both missing), then publish key 1. -/
def staleRun : Reg :=
  let r0 : Reg := {}
  let r1 := (r0.track 0 [1, 2]).1
  match r1.provide 1 100 7 none with
  | .ok (r2, _, _) => r2
  | .error _ => r1

/-- **Defect**: after publishing key 1 the pending fiber still reports key 1 as
    missing (`FiberEntry.Missing = [1, 2]`), although `handle.Pending = [2]`. -/
theorem stale_missing_counterexample :
    staleRun.isPublished 1 = true ∧
    (staleRun.fibers.map (·.bucket)) = [.pending] ∧
    (staleRun.fibers.map (·.missing)) = [[1, 2]] ∧
    (staleRun.fibers.map (·.pendingSet)) = [some [2]] ∧
    ¬ missingContract staleRun := by
  decide

/-- The contract held before the publication (so the violation is introduced by it). -/
theorem stale_missing_contract_before : missingContract (({} : Reg).track 0 [1, 2]).1 := by
  decide

/-- Suggested fix: refresh `FiberEntry.Missing` together with `handle.Pending` in
    `PrepareSatisfiedPluginsLocked`. -/
def prepareOneFixed (r : Reg) (f : Fiber) : Fiber × List Request :=
  if f.list = .pending then
    let m := r.missingDeps f
    if m = [] then (prepareOne r f)
    else ({ f with pendingSet := some m, missing := m }, [])
  else (f, [])

/-- With the fix, every still-pending fiber's projection is exact after publication. -/
theorem fixed_missing_accurate (r : Reg) (f' : Fiber)
    (hf' : f' ∈ (r.fibers.map (prepareOneFixed r)).map (·.1))
    (hpend : f'.list = .pending) (hb : f'.bucket = .pending) :
    ∃ f ∈ r.fibers, f'.inject = f.inject ∧ f'.missing = r.missingDeps f := by
  simp only [List.map_map, List.mem_map, Function.comp_def] at hf'
  obtain ⟨f, hf, rfl⟩ := hf'
  refine ⟨f, hf, ?_⟩
  unfold prepareOneFixed prepareOne at hpend hb ⊢
  by_cases hp : f.list = .pending
  · by_cases hm : r.missingDeps f = []
    · simp [hp, hm] at hpend
    · simp [hp, hm]
  · simp [hp] at hpend

-- ---------------------------------------------------------------------------
--  (c) Re-registration end-to-end
-- ---------------------------------------------------------------------------

/-- D injects key 1.  Provider A publishes it (reg 0): D activates.  A's registration is
    removed (A's scope disposal): D goes back to pending with a deactivation request
    caused by reg 0.  Provider B re-provides key 1 (reg 1): D is re-activated with a
    restart request.  A late/duplicate removal of reg 0 is a no-op. -/
def reprovideScenario : List (List Request) × Reg :=
  let r0 : Reg := {}
  let (r1, q1) := r0.track 0 [1]
  match r1.provide 1 10 100 none with
  | .error _ => ([], r1)
  | .ok (r2, reg0, q2) =>
    let (r3, q3) := r2.removeRegistration 1 reg0
    match r3.provide 1 20 200 none with
    | .error _ => ([], r3)
    | .ok (r4, _, q4) =>
      let (r5, q5) := r4.removeRegistration 1 reg0
      ([q1, q2, q3, q4, q5], r5)

theorem reprovide_scenario :
    reprovideScenario.1 =
      [ []
      , [{ fiber := 0, active := true, restart := true, cause := none }]
      , [{ fiber := 0, active := false, restart := false, cause := some 0 }]
      , [{ fiber := 0, active := true, restart := true, cause := none }]
      , [] ] ∧
    reprovideScenario.2.isPublished 1 = true ∧
    (reprovideScenario.2.fibers.map (·.list)) = [.active] := by
  decide

-- ---------------------------------------------------------------------------
--  #1002: Nested Inject child and parent sharing an updated service key
-- ---------------------------------------------------------------------------

/-- A fiber annotated with its parent scope and current activation scope
    (`PluginHandle.ParentScope` and `PluginHandle.ActivationScope`). -/
structure ScopedFiber where
  id              : FiberId
  inject          : List Key
  running         : Bool
  disposed        : Bool
  parentScope     : ScopeId
  parentDisposed  : Bool
  activationScope : Option ScopeId
  deriving DecidableEq, Repr

/-- `HasAncestorScope`: whether `scope` or any of its `RuntimeParent` ancestors
    (given by `chain scope`, which includes `scope` itself) belongs to `scopes`. -/
def hasAncestorScope (chain : ScopeId → List ScopeId) (scope : ScopeId)
    (scopes : List ScopeId) : Bool :=
  (chain scope).any (fun s => scopes.contains s)

/-- Pre-fix `SetOwnedAsync` candidate selection (`src/Cordis/Registry.cs:709-723` before #1002):
    restarts every running handle whose `Inject` contains `k`, ignoring whether an
    enclosing activation scope is also restarting in the same batch. -/
def setOwnedCandidatesBuggy (k : Key) (fibers : List ScopedFiber) : List FiberId :=
  (fibers.filter (fun f => f.running && f.inject.contains k)).map (·.id)

/-- Active candidate handles for `SetOwnedAsync` after filtering disposed handles/parents. -/
def setOwnedCandidates (k : Key) (fibers : List ScopedFiber) : List ScopedFiber :=
  fibers.filter (fun f => f.running && !f.disposed && !f.parentDisposed && f.inject.contains k)

/-- The `restartingScopes` set collected in `SetOwnedAsync` from candidate handles'
    `ActivationScope`s. -/
def restartingScopesOf (candidates : List ScopedFiber) : List ScopeId :=
  candidates.filterMap (·.activationScope)

/-- Post-fix `SetOwnedAsync` restart targets (`src/Cordis/Registry.cs:709-731`):
    skips any candidate whose `ParentScope` descends from a restarting activation scope. -/
def setOwnedRestartTargetsFixed (chain : ScopeId → List ScopeId) (k : Key)
    (fibers : List ScopedFiber) : List FiberId :=
  let candidates := setOwnedCandidates k fibers
  let scopes := restartingScopesOf candidates
  (candidates.filter (fun f => !hasAncestorScope chain f.parentScope scopes)).map (·.id)

/-- Outcome of running a restart reconcile on a fiber whose parent scope may be
    torn down by an enclosing ancestor's restart. -/
inductive RestartReconcileOutcome where
  | ok
  | objectDisposedOnParentFork
  deriving DecidableEq, Repr

/-- When an ancestor scope in `restartingScopes` tears down during convergence, any
    nested fiber that was also scheduled for `restart: true` attempts `_parent.Fork`
    on its disposed parent scope unless guarded. -/
def simulateScheduledRestart (chain : ScopeId → List ScopeId)
    (restartingScopes : List ScopeId) (guardParentDisposed : Bool)
    (f : ScopedFiber) : RestartReconcileOutcome :=
  let parentUnloaded := f.parentDisposed || hasAncestorScope chain f.parentScope restartingScopes
  if parentUnloaded then
    if guardParentDisposed then .ok else .objectDisposedOnParentFork
  else .ok

/-- Concrete scenario from #1002:
    - Root scope is `0`.
    - Parent fiber `1` is mounted on root (`parentScope = 0`), active with
      `activationScope = some 10`, and injects service key `1`.
    - Child `Inject` fiber `2` is mounted inside parent fiber `1`'s activation scope
      (`parentScope = 10`), active with `activationScope = some 20`, and injects
      service keys `[1, 2]`. -/
def issue1002Chain : ScopeId → List ScopeId
  | 0 => [0]
  | 10 => [10, 0]
  | 20 => [20, 10, 0]
  | s => [s]

def issue1002Fibers : List ScopedFiber :=
  [ { id := 1, inject := [1], running := true, disposed := false,
      parentScope := 0, parentDisposed := false, activationScope := some 10 }
  , { id := 2, inject := [1, 2], running := true, disposed := false,
      parentScope := 10, parentDisposed := false, activationScope := some 20 } ]

/-- **Pre-fix counterexample (#1002)**:
    Updating service key `1` schedules both parent fiber `1` and nested child fiber `2`,
    and child fiber `2`'s scheduled restart hits `ObjectDisposedException` when
    parent fiber `1`'s activation scope (`10`) unloads. -/
theorem issue1002_counterexample_nested_inject_throws_disposed :
    let scheduled := setOwnedCandidatesBuggy 1 issue1002Fibers
    let scopes := restartingScopesOf (setOwnedCandidates 1 issue1002Fibers)
    scheduled = [1, 2] ∧
    (issue1002Fibers.filter (fun f => scheduled.contains f.id)).map
      (simulateScheduledRestart issue1002Chain scopes false) =
      [.ok, .objectDisposedOnParentFork] := by
  decide

/-- **Post-fix verification (#1002)**:
    1. Only the outermost restarting fiber (`1`) is scheduled by `SetOwnedAsync`;
       nested child (`2`) is skipped because its `ParentScope` (`10`) is in `restartingScopes`.
    2. Even if a reconcile races with parent-scope teardown, the `ParentScope.IsDisposed`
    protections in `PluginHandle` do not propagate this parent-Fork retirement
    failure as a plugin apply fault (assuming cleanup succeeds). -/
theorem issue1002_fixed_converges_without_disposed :
    let scheduled := setOwnedRestartTargetsFixed issue1002Chain 1 issue1002Fibers
    let scopes := restartingScopesOf (setOwnedCandidates 1 issue1002Fibers)
    scheduled = [1] ∧
    (issue1002Fibers.filter (fun f => scheduled.contains f.id)).map
      (simulateScheduledRestart issue1002Chain scopes false) = [.ok] ∧
    issue1002Fibers.map (simulateScheduledRestart issue1002Chain scopes true) =
      [.ok, .ok] := by
  decide

/-- General theorem (#1002): no fiber whose `parentScope` has an ancestor in
    `restartingScopes` is scheduled for a direct restart by `setOwnedRestartTargetsFixed`. -/
theorem setOwnedRestartTargetsFixed_excludes_descendants
    (chain : ScopeId → List ScopeId) (k : Key) (fibers : List ScopedFiber)
    (f : ScopedFiber)
    (hanc : hasAncestorScope chain f.parentScope
      (restartingScopesOf (setOwnedCandidates k fibers)) = true)
    (huniq : ∀ g ∈ setOwnedCandidates k fibers, g.id = f.id → g = f) :
    f.id ∉ setOwnedRestartTargetsFixed chain k fibers := by
  simp only [setOwnedRestartTargetsFixed, List.mem_map, List.mem_filter]
  rintro ⟨g, ⟨hg_cand, hg_noanc⟩, hg_id⟩
  have hgf : g = f := huniq g hg_cand hg_id
  subst hgf
  simp [hanc] at hg_noanc

/-- #1002 的父退休竞态抽象：`Activate` / `ReconcileAsync` 提前跳过，或
    `ApplySafely` 对 Fork 阶段特定 Context ODE 作预期取消分类。该类错误不向外
    传播；不声称 Fork 内不抛异常，也不豁免其它插件异常或清理失败。 -/
theorem simulateScheduledRestart_guarded_never_throws_disposed
    (chain : ScopeId → List ScopeId) (restartingScopes : List ScopeId) (f : ScopedFiber) :
    simulateScheduledRestart chain restartingScopes true f = .ok := by
  dsimp [simulateScheduledRestart]
  split <;> rfl

end LongeFormal.Cordis.Registry
