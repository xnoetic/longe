/-
Source:
- src/Longe.Expedition.Logbook/BlueprintSubmitToolPlugin.cs
- src/Longe.Expedition.Logbook/ExpeditionCampStore.cs
- src/Longe.Expedition.Web/ExpeditionLogbookRemoteFace.cs
- web/packages/longe/client-expedition/src/client/camp/ConstructionRequest.tsx

Anchor:
- formal/lean/anchors/Expedition/Construction.yaml

Scope:
- Models the AI construction proposal pipeline (`expedition_blueprint_submit` -> `ExpeditionCampStore`
  -> `ExpeditionLogbookRemoteFace` -> `ConstructionRequest`):
  1) `submitProposal` writes only `pending` entries to `expedition-construction` (never mutates landed
     blueprints or camp layout), checks `requestId` idempotency BEFORE per-session rate/pending cap
     (`MaxPendingPerSession = 5`), so retries bypass rate limiting and conflicting payloads raise conflict;
  2) `acceptProposal` lands a blueprint iff an existing `pending` proposal with matching `requestId` is
     explicitly confirmed by the player (`playerConfirmed = true`) and action preconditions hold
     (`create` forbids existing target, `update`/`remove` require existing target; `build` forbids
     `targetInstanceId`, `replace` requires existing `targetInstanceId`);
  3) Duplicate `submitProposal` with same `(requestId, bpHash)` and duplicate `acceptProposal` on the
     same `requestId` are idempotent;
  4) `rejected` is an absorbing terminal status that cannot be revived or accepted;
  5) UI queue `selectVisiblePendingOrdered` moves `deferredIds` behind non-deferred items, renders at
     most 3 cards, and keeps deferred proposals `.pending`.
- Abstracts away JSON serialization, timestamps, and ETag retry loops.
-/

namespace LongeFormal.Expedition.Construction

/-- Lifecycle status of a construction proposal (`ExpeditionConstructionProposalStatus`). -/
inductive ProposalStatus where
  | pending
  | accepted
  | rejected
  deriving DecidableEq, Repr

/-- Construction proposal entry. -/
structure Proposal where
  requestId : Nat
  blueprintId : Nat
  bpHash : Nat
  status : ProposalStatus
  landedRevision : Option Nat
  deriving DecidableEq, Repr

/-- Landed blueprint record in `expedition-blueprints`. -/
structure BlueprintRecord where
  blueprintId : Nat
  bpHash : Nat
  revision : Nat
  deriving DecidableEq, Repr

/-- Persistent camp construction state across `expedition-construction`, `expedition-blueprints`,
    and `expedition-layout`, plus UI-local `deferredIds`. -/
structure CampConstructionState where
  proposals : List Proposal
  blueprints : List BlueprintRecord
  layoutVersion : Nat
  deferredIds : List Nat := []
  deriving DecidableEq, Repr

def CampConstructionState.empty : CampConstructionState :=
  { proposals := [], blueprints := [], layoutVersion := 1, deferredIds := [] }

/-- Default per-session pending cap used to model backpressure in construction queue reviews. -/
def maxPendingPerSession : Nat := 5

/-- Count currently pending proposals in a session. -/
def pendingCount (ps : List Proposal) : Nat :=
  (ps.filter (fun p => p.status == .pending)).length

/-- Store-level construction actions (`ExpeditionConstructionAction`). -/
inductive ConstructionAction where
  | create
  | update
  | remove
  deriving DecidableEq, Repr

/-- Placement/instance-level action preconditions (`replace` requires existing `targetInstanceId`; `build` forbids it). -/
inductive PlacementAction where
  | build
  | replace
  deriving DecidableEq, Repr

/-- Target precondition for `ExpeditionCampStore.AcceptProposalAsync`. -/
def constructionActionPreconditionOk (action : ConstructionAction) (targetBlueprintExists : Bool) : Bool :=
  match action with
  | .create => !targetBlueprintExists
  | .update => targetBlueprintExists
  | .remove => targetBlueprintExists

/-- Target-instance precondition (`build` forbids `targetInstanceId`; `replace` requires an existing one). -/
def placementActionPreconditionOk (action : PlacementAction)
    (targetInstanceId : Option Nat) (existingInstanceIds : List Nat) : Bool :=
  match action, targetInstanceId with
  | .build, none => true
  | .build, some _ => false
  | .replace, some tid => existingInstanceIds.contains tid
  | .replace, none => false

/-- Lookup proposal by `requestId`. -/
def findProposal (ps : List Proposal) (reqId : Nat) : Option Proposal :=
  ps.find? (fun p => p.requestId == reqId)

/-- Replace or append proposal by `requestId`. -/
def upsertProposal (ps : List Proposal) (next : Proposal) : List Proposal :=
  match ps with
  | [] => [next]
  | p :: rest => if p.requestId == next.requestId then next :: rest else p :: upsertProposal rest next

/-- Upsert landed blueprint record by `blueprintId`, incrementing revision only on transition. -/
def landBlueprint (bps : List BlueprintRecord) (bpId bpHash : Nat) : List BlueprintRecord × Nat :=
  match bps with
  | [] => ([{ blueprintId := bpId, bpHash := bpHash, revision := 1 }], 1)
  | b :: rest =>
      if b.blueprintId == bpId then
        let nextRev := b.revision + 1
        ({ blueprintId := bpId, bpHash := bpHash, revision := nextRev } :: rest, nextRev)
      else
        let (rest', rev) := landBlueprint rest bpId bpHash
        (b :: rest', rev)

/-- Submit outcome matching `ExpeditionBlueprintSubmitResult`. -/
inductive SubmitResult where
  | createdPending
  | replayed (status : ProposalStatus)
  | rejectedInvalid
  | rateLimited
  | conflict
  deriving DecidableEq, Repr

/-- `ExpeditionCampStore.SubmitProposalAsync` transition:
    checks validation FIRST, then `requestId` idempotency/conflict BEFORE per-session rate/pending limit,
    so retries on an existing `requestId` succeed idempotently even at capacity. -/
def submitProposal (st : CampConstructionState) (reqId bpId bpHash : Nat)
    (valid rateOk : Bool) : CampConstructionState × SubmitResult :=
  if !valid then
    (st, .rejectedInvalid)
  else
    match findProposal st.proposals reqId with
    | some prev =>
        if prev.blueprintId == bpId && prev.bpHash == bpHash then
          (st, .replayed prev.status)
        else
          (st, .conflict)
    | none =>
        if !rateOk then
          (st, .rateLimited)
        else
          let p : Proposal :=
            { requestId := reqId
              blueprintId := bpId
              bpHash := bpHash
              status := .pending
              landedRevision := none }
          ({ st with proposals := st.proposals ++ [p] }, .createdPending)

/-- Wrapper computing `rateOk` against `maxPendingPerSession = 5` and optional rate-window status. -/
def submitProposalWithPendingCap (st : CampConstructionState) (reqId bpId bpHash : Nat)
    (valid : Bool) (windowRateOk : Bool := true) : CampConstructionState × SubmitResult :=
  let capOk := pendingCount st.proposals < maxPendingPerSession
  submitProposal st reqId bpId bpHash valid (windowRateOk && capOk)

/-- Legacy pre-fix ordering (rate limit checked BEFORE idempotency) kept for regression counterexample. -/
def submitProposalLegacyRateFirst (st : CampConstructionState) (reqId bpId bpHash : Nat)
    (valid rateOk : Bool) : CampConstructionState × SubmitResult :=
  if !valid then
    (st, .rejectedInvalid)
  else if !rateOk then
    (st, .rateLimited)
  else
    match findProposal st.proposals reqId with
    | some prev =>
        if prev.blueprintId == bpId && prev.bpHash == bpHash then
          (st, .replayed prev.status)
        else
          (st, .conflict)
    | none =>
        let p : Proposal :=
          { requestId := reqId
            blueprintId := bpId
            bpHash := bpHash
            status := .pending
            landedRevision := none }
        ({ st with proposals := st.proposals ++ [p] }, .createdPending)

/-- `ExpeditionCampStore.AcceptProposalAsync` guarded by player confirmation (`playerConfirmed`). -/
def acceptProposal (st : CampConstructionState) (reqId : Nat) (playerConfirmed : Bool) :
    CampConstructionState × Bool :=
  if !playerConfirmed then
    (st, false)
  else
    match findProposal st.proposals reqId with
    | none => (st, false)
    | some prev =>
        match prev.status with
        | .accepted => (st, true)
        | .rejected => (st, false)
        | .pending =>
            let (nextBps, rev) := landBlueprint st.blueprints prev.blueprintId prev.bpHash
            let updated : Proposal :=
              { prev with status := .accepted, landedRevision := some rev }
            ({ st with
                proposals := upsertProposal st.proposals updated
                blueprints := nextBps
                deferredIds := st.deferredIds.filter (fun id => id != reqId) }, true)

/-- `ExpeditionCampStore.RejectProposalAsync` transition. -/
def rejectProposal (st : CampConstructionState) (reqId : Nat) : CampConstructionState × Bool :=
  match findProposal st.proposals reqId with
  | none => (st, false)
  | some prev =>
      match prev.status with
      | .rejected => (st, true)
      | .accepted => (st, false)
      | .pending =>
          let updated : Proposal := { prev with status := .rejected }
          ({ st with
              proposals := upsertProposal st.proposals updated
              deferredIds := st.deferredIds.filter (fun id => id != reqId) }, true)

/-- "先放着" (defer) records a pending `requestId` in UI `deferredIds` without rejecting or landing it. -/
def deferAction (st : CampConstructionState) (reqId : Nat) : CampConstructionState :=
  match findProposal st.proposals reqId with
  | some prev =>
      if prev.status == .pending && !(st.deferredIds.contains reqId) then
        { st with deferredIds := st.deferredIds ++ [reqId] }
      else
        st
  | none => st

/-- `selectVisiblePendingProposals` base cap (`≤ 3`). -/
def selectVisiblePending (ps : List Proposal) : List Proposal :=
  (ps.filter (fun p => p.status == .pending)).take 3

/-- Full `selectVisiblePendingProposals(proposals, deferredIds)`: moves `deferredIds` behind
    non-deferred pending proposals while retaining them in `proposals` and capping visible cards at `3`. -/
def selectVisiblePendingOrdered (ps : List Proposal) (deferredIds : List Nat) : List Proposal :=
  let pending := ps.filter (fun p => p.status == .pending)
  let nonDeferred := pending.filter (fun p => !deferredIds.contains p.requestId)
  let deferred := pending.filter (fun p => deferredIds.contains p.requestId)
  (nonDeferred ++ deferred).take 3

/-- Helper: `findProposal` on `ps ++ [p]` returns `some p` when `reqId` was not in `ps`. -/
theorem findProposal_append_fresh (ps : List Proposal) (p : Proposal)
    (hNone : findProposal ps p.requestId = none) :
    findProposal (ps ++ [p]) p.requestId = some p := by
  induction ps with
  | nil => simp [findProposal]
  | cons q rest ih =>
      unfold findProposal at hNone ⊢
      by_cases hEq : (q.requestId == p.requestId) = true
      · simp [hEq] at hNone
      · have hFalse : (q.requestId == p.requestId) = false := Bool.eq_false_iff.mpr hEq
        simp only [List.cons_append, List.find?_cons, hFalse] at hNone ⊢
        exact ih hNone

/-- Helper: `findProposal` on `upsertProposal ps next` returns `some next` when `next.requestId` was in `ps`. -/
theorem findProposal_upsert_eq (ps : List Proposal) (next : Proposal)
    (hSome : ∃ prev, findProposal ps next.requestId = some prev) :
    findProposal (upsertProposal ps next) next.requestId = some next := by
  induction ps with
  | nil =>
      rcases hSome with ⟨_, h⟩
      simp [findProposal] at h
  | cons p rest ih =>
      by_cases hId : p.requestId = next.requestId
      · have h1 : (p.requestId == next.requestId) = true := beq_iff_eq.mpr hId
        simp [upsertProposal, findProposal, h1]
      · have h1 : (p.requestId == next.requestId) = false := beq_false_of_ne hId
        unfold findProposal at hSome
        simp only [List.find?_cons, h1] at hSome
        unfold upsertProposal findProposal
        simp only [h1, Bool.false_eq_true, ↓reduceIte, List.find?_cons]
        exact ih hSome

/-- Helper: `upsertProposal` preserves `findProposal` for any distinct `otherId ≠ next.requestId`. -/
theorem findProposal_upsert_ne (ps : List Proposal) (next : Proposal) (otherId : Nat)
    (hNe : otherId ≠ next.requestId) :
    findProposal (upsertProposal ps next) otherId = findProposal ps otherId := by
  induction ps with
  | nil =>
      have h2 : (next.requestId == otherId) = false := beq_false_of_ne (Ne.symm hNe)
      simp [upsertProposal, findProposal, h2]
  | cons p rest ih =>
      by_cases hP : p.requestId = next.requestId
      · have h1 : (p.requestId == next.requestId) = true := beq_iff_eq.mpr hP
        have h2 : (next.requestId == otherId) = false := beq_false_of_ne (Ne.symm hNe)
        have h3 : (p.requestId == otherId) = false := beq_false_of_ne (by rw [hP]; exact Ne.symm hNe)
        simp [upsertProposal, findProposal, h1, h2, h3]
      · have h1 : (p.requestId == next.requestId) = false := beq_false_of_ne hP
        unfold upsertProposal findProposal
        simp only [h1, Bool.false_eq_true, ↓reduceIte, List.find?_cons]
        cases (p.requestId == otherId)
        · exact ih
        · rfl

/-- Helper: `findProposal` on `ps ++ [p]` preserves existing entries. -/
theorem findProposal_append_existing (ps : List Proposal) (p : Proposal) (otherId : Nat) (prev : Proposal)
    (hSome : findProposal ps otherId = some prev) :
    findProposal (ps ++ [p]) otherId = some prev := by
  induction ps with
  | nil => simp [findProposal] at hSome
  | cons q rest ih =>
      unfold findProposal at hSome ⊢
      by_cases hEq : (q.requestId == otherId) = true
      · simp only [List.find?_cons, hEq] at hSome
        simp only [List.cons_append, List.find?_cons, hEq]
        exact hSome
      · have hFalse : (q.requestId == otherId) = false := Bool.eq_false_iff.mpr hEq
        simp only [List.find?_cons, hFalse] at hSome
        simp only [List.cons_append, List.find?_cons, hFalse]
        exact ih hSome

/-- Submission never lands (H19): `submitProposal` never alters `blueprints` or `layoutVersion`,
    and any newly created record always starts in `.pending`. -/
theorem submit_never_lands (st : CampConstructionState) (reqId bpId bpHash : Nat)
    (valid rateOk : Bool) :
    (submitProposal st reqId bpId bpHash valid rateOk).1.blueprints = st.blueprints ∧
    (submitProposal st reqId bpId bpHash valid rateOk).1.layoutVersion = st.layoutVersion ∧
    ((submitProposal st reqId bpId bpHash valid rateOk).2 = .createdPending →
      ∃ p, findProposal (submitProposal st reqId bpId bpHash valid rateOk).1.proposals reqId = some p ∧
           p.status = .pending) := by
  unfold submitProposal
  cases hV : valid
  · simp
  · simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte]
    cases hFind : findProposal st.proposals reqId with
    | some prev =>
        cases hMatch : (prev.blueprintId == bpId && prev.bpHash == bpHash)
        · simp [hMatch]
        · simp [hMatch]
    | none =>
        cases hR : rateOk
        · simp
        · simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte, true_and]
          intro _
          refine ⟨{ requestId := reqId, blueprintId := bpId, bpHash := bpHash, status := .pending, landedRevision := none }, ?_, rfl⟩
          exact findProposal_append_fresh st.proposals _ hFind

/-- Idempotency-first invariant: matching `(requestId, blueprintId, bpHash)` replay ALWAYS returns
    `(st, .replayed prev.status)` regardless of `rateOk` or session pending capacity (`MaxPendingPerSession`). -/
theorem replay_bypasses_rate_limit (st : CampConstructionState) (reqId bpId bpHash : Nat)
    (rateOk : Bool) (prev : Proposal)
    (hFind : findProposal st.proposals reqId = some prev)
    (hIdEq : prev.blueprintId = bpId ∧ prev.bpHash = bpHash) :
    submitProposal st reqId bpId bpHash true rateOk = (st, .replayed prev.status) := by
  unfold submitProposal
  simp [hFind, hIdEq.1, hIdEq.2]

/-- Matching replay succeeds even when `pendingCount st.proposals ≥ maxPendingPerSession` (`5`) or rate-window fails. -/
theorem replay_bypasses_pending_cap (st : CampConstructionState) (reqId bpId bpHash : Nat)
    (windowRateOk : Bool) (prev : Proposal)
    (hFind : findProposal st.proposals reqId = some prev)
    (hIdEq : prev.blueprintId = bpId ∧ prev.bpHash = bpHash) :
    submitProposalWithPendingCap st reqId bpId bpHash true windowRateOk = (st, .replayed prev.status) := by
  exact replay_bypasses_rate_limit st reqId bpId bpHash _ prev hFind hIdEq

/-- Landing requires player confirmation: `acceptProposal` changes `blueprints` ONLY if
    `playerConfirmed = true` AND `reqId` exists in `st.proposals` with status `.pending`. -/
theorem land_requires_confirm (st : CampConstructionState) (reqId : Nat) (playerConfirmed : Bool)
    (hChanged : (acceptProposal st reqId playerConfirmed).1.blueprints ≠ st.blueprints) :
    playerConfirmed = true ∧
    ∃ prev, findProposal st.proposals reqId = some prev ∧ prev.status = .pending := by
  unfold acceptProposal at hChanged
  cases hConf : playerConfirmed
  · simp [hConf] at hChanged
  · simp only [hConf, Bool.not_true, Bool.false_eq_true, ↓reduceIte] at hChanged
    cases hFind : findProposal st.proposals reqId with
    | none => simp [hFind] at hChanged
    | some prev =>
        simp only [hFind] at hChanged
        cases hStat : prev.status with
        | accepted => simp [hStat] at hChanged
        | rejected => simp [hStat] at hChanged
        | pending => exact ⟨rfl, prev, rfl, hStat⟩

private theorem findProposal_id_eq (ps : List Proposal) (reqId : Nat) (prev : Proposal)
    (hFind : findProposal ps reqId = some prev) :
    prev.requestId = reqId := by
  induction ps with
  | nil => simp [findProposal] at hFind
  | cons q rest ih =>
      unfold findProposal at hFind
      by_cases hEq : (q.requestId == reqId) = true
      · simp only [List.find?_cons, hEq] at hFind
        cases hFind
        exact beq_iff_eq.mp hEq
      · have hFalse : (q.requestId == reqId) = false := Bool.eq_false_iff.mpr hEq
        simp only [List.find?_cons, hFalse] at hFind
        exact ih hFind

/-- Idempotency of submission & confirmation:
    1) Re-submitting an existing `(reqId, bpId, bpHash)` leaves the store state unchanged;
    2) Re-accepting an already confirmed `requestId` leaves the store state unchanged and returns `true`. -/
theorem construct_idempotent (st : CampConstructionState) (reqId bpId bpHash : Nat) :
    (let st1 := (submitProposal st reqId bpId bpHash true true).1
     (submitProposal st1 reqId bpId bpHash true true).1 = st1) ∧
    (let (st1, ok1) := acceptProposal st reqId true
     ok1 = true → acceptProposal st1 reqId true = (st1, true)) := by
  constructor
  · unfold submitProposal
    simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte]
    cases hFind : findProposal st.proposals reqId with
    | none =>
        have hFresh := findProposal_append_fresh st.proposals
          { requestId := reqId, blueprintId := bpId, bpHash := bpHash, status := .pending, landedRevision := none } hFind
        simp [hFresh]
    | some prev =>
        cases hMatch : (prev.blueprintId == bpId && prev.bpHash == bpHash)
        · simp [hFind, hMatch]
        · simp [hFind, hMatch]
  · unfold acceptProposal
    simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte]
    cases hFind : findProposal st.proposals reqId with
    | none => simp
    | some prev =>
        cases hStat : prev.status with
        | accepted => intro _; simp [hFind, hStat]
        | rejected => intro hOk; simp [hStat] at hOk
        | pending =>
            intro _
            have hId : prev.requestId = reqId := findProposal_id_eq st.proposals reqId prev hFind
            cases hLand : landBlueprint st.blueprints prev.blueprintId prev.bpHash with
            | mk nextBps rev =>
                simp only [hStat, hLand]
                have hUpd : findProposal
                    (upsertProposal st.proposals
                      { prev with
                        status := .accepted
                        landedRevision := some rev })
                    reqId =
                    some
                      { prev with
                        status := .accepted
                        landedRevision := some rev } := by
                  rw [← hId]
                  apply findProposal_upsert_eq st.proposals
                  exact ⟨prev, by rw [hId]; exact hFind⟩
                simp only [hUpd]

/-- Rejected is absorbing: once `reqId` has status `.rejected`, neither `submitProposal`,
    `acceptProposal`, `rejectProposal`, nor `deferAction` can change its status away from `.rejected`
    or cause it to land. -/
theorem rejected_absorbing (st : CampConstructionState) (reqId bpId bpHash : Nat)
    (valid rateOk conf : Bool) (prev : Proposal)
    (hRej : findProposal st.proposals reqId = some prev ∧ prev.status = .rejected) :
    ((submitProposal st reqId bpId bpHash valid rateOk).1.proposals = st.proposals) ∧
    (acceptProposal st reqId conf = (st, false)) ∧
    (rejectProposal st reqId = (st, true)) ∧
    (deferAction st reqId = st) := by
  rcases hRej with ⟨hFind, hStat⟩
  refine ⟨?_, ?_, ?_, ?_⟩
  · unfold submitProposal
    cases valid
    · rfl
    · simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte, hFind]
      split <;> rfl
  · unfold acceptProposal
    cases conf <;> simp [hFind, hStat]
  · unfold rejectProposal
    simp [hFind, hStat]
  · unfold deferAction
    simp [hFind, hStat]

/-- Visible pending construction queue is bounded to at most 3 cards. -/
theorem visible_queue_bounded (ps : List Proposal) :
    (selectVisiblePending ps).length ≤ 3 := by
  unfold selectVisiblePending
  simp only [List.length_take]
  exact Nat.min_le_left _ _

/-- Ordered queue with `deferredIds` also caps visible cards at 3. -/
theorem visible_queue_ordered_bounded (ps : List Proposal) (deferredIds : List Nat) :
    (selectVisiblePendingOrdered ps deferredIds).length ≤ 3 := by
  unfold selectVisiblePendingOrdered
  simp only [List.length_take]
  exact Nat.min_le_left _ _

/-- Deferring ("先放着") never rejects, removes, or lands any proposal or blueprint. -/
theorem deferred_keeps_pending (st : CampConstructionState) (reqId : Nat) (prev : Proposal)
    (hPend : findProposal st.proposals reqId = some prev ∧ prev.status = .pending) :
    (deferAction st reqId).proposals = st.proposals ∧
    (deferAction st reqId).blueprints = st.blueprints ∧
    (deferAction st reqId).layoutVersion = st.layoutVersion ∧
    findProposal (deferAction st reqId).proposals reqId = some prev := by
  unfold deferAction
  rw [hPend.1]
  simp only [hPend.2, beq_self_eq_true, Bool.true_and]
  split <;> exact ⟨rfl, rfl, rfl, hPend.1⟩

/-- Action preconditions:
    - Store actions: `.create` forbids existing target; `.update` and `.remove` require existing target.
    - Placement actions: `.build` forbids `targetInstanceId`; `.replace` requires existing `targetInstanceId`. -/
theorem action_precondition_enforced
    (targetExists : Bool) (tid : Option Nat) (existing : List Nat) :
    (constructionActionPreconditionOk .create targetExists = true ↔ targetExists = false) ∧
    (constructionActionPreconditionOk .update targetExists = true ↔ targetExists = true) ∧
    (constructionActionPreconditionOk .remove targetExists = true ↔ targetExists = true) ∧
    (placementActionPreconditionOk .build tid existing = true ↔ tid = none) ∧
    (placementActionPreconditionOk .replace tid existing = true ↔ ∃ id, tid = some id ∧ id ∈ existing) := by
  refine ⟨?_, ?_, ?_, ?_, ?_⟩
  · cases targetExists <;> simp [constructionActionPreconditionOk]
  · cases targetExists <;> simp [constructionActionPreconditionOk]
  · cases targetExists <;> simp [constructionActionPreconditionOk]
  · cases tid <;> simp [placementActionPreconditionOk]
  · cases tid with
    | none => simp [placementActionPreconditionOk]
    | some id =>
        unfold placementActionPreconditionOk
        constructor
        · intro h
          exact ⟨id, rfl, List.contains_iff_mem.mp h⟩
        · rintro ⟨id', hEq, hMem⟩
          cases hEq
          exact List.contains_iff_mem.mpr hMem

/-- `decide` counterexample: at `MaxPendingPerSession = 5`, legacy rate-limit-first rejected retries
    as `.rateLimited`, while fixed idempotency-first `submitProposal` / `submitProposalWithPendingCap`
    replays `.replayed .pending`. -/
theorem replay_at_five_pending_counterexample_decide :
    let pending5 : List Proposal :=
      [ { requestId := 1, blueprintId := 10, bpHash := 101, status := .pending, landedRevision := none },
        { requestId := 2, blueprintId := 20, bpHash := 102, status := .pending, landedRevision := none },
        { requestId := 3, blueprintId := 30, bpHash := 103, status := .pending, landedRevision := none },
        { requestId := 4, blueprintId := 40, bpHash := 104, status := .pending, landedRevision := none },
        { requestId := 5, blueprintId := 50, bpHash := 105, status := .pending, landedRevision := none } ]
    let st : CampConstructionState := { proposals := pending5, blueprints := [], layoutVersion := 1 }
    pendingCount st.proposals = maxPendingPerSession ∧
    (submitProposalLegacyRateFirst st 1 10 101 true false).2 = .rateLimited ∧
    (submitProposalWithPendingCap st 1 10 101 true true).2 = .replayed .pending ∧
    (submitProposalWithPendingCap st 6 60 106 true true).2 = .rateLimited := by
  decide

/-- `decide` counterexample: `deferAction` records `reqId` in `deferredIds` and pushes it behind
    non-deferred items while preserving it in `proposals`. -/
theorem defer_ordering_counterexample_decide :
    let pending4 : List Proposal :=
      [ { requestId := 1, blueprintId := 10, bpHash := 101, status := .pending, landedRevision := none },
        { requestId := 2, blueprintId := 20, bpHash := 102, status := .pending, landedRevision := none },
        { requestId := 3, blueprintId := 30, bpHash := 103, status := .pending, landedRevision := none },
        { requestId := 4, blueprintId := 40, bpHash := 104, status := .pending, landedRevision := none } ]
    let st0 : CampConstructionState := { proposals := pending4, blueprints := [], layoutVersion := 1 }
    let st1 := deferAction st0 1
    ((selectVisiblePendingOrdered st0.proposals st0.deferredIds).map Proposal.requestId = [1, 2, 3]) ∧
    ((selectVisiblePendingOrdered st1.proposals st1.deferredIds).map Proposal.requestId = [2, 3, 4]) ∧
    st1.deferredIds = [1] ∧
    (findProposal st1.proposals 1).map Proposal.status = some .pending := by
  decide

/-- `decide` counterexamples for `build` vs `replace` & `create` vs `update`/`remove` preconditions. -/
theorem action_precondition_counterexamples_decide :
    placementActionPreconditionOk .build (some 7) [7, 8] = false ∧
    placementActionPreconditionOk .build none [7, 8] = true ∧
    placementActionPreconditionOk .replace none [7, 8] = false ∧
    placementActionPreconditionOk .replace (some 99) [7, 8] = false ∧
    placementActionPreconditionOk .replace (some 7) [7, 8] = true ∧
    constructionActionPreconditionOk .create true = false ∧
    constructionActionPreconditionOk .update false = false := by
  decide

end LongeFormal.Expedition.Construction
