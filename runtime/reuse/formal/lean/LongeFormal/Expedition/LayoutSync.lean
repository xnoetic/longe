/-
Source: web/packages/longe/client-expedition/src/client/layout-sync.ts, src/Longe.Expedition.Logbook/ExpeditionCampStore.cs, src/Longe.Expedition.Web/ExpeditionLogbookRemoteFace.cs
Anchor: formal/lean/anchors/Expedition/LayoutSync.yaml
Scope: Pure constructive formalization of G16 per-mode camp layout synchronization and optimistic CAS (`expedition/layout/put`): no-lost-update complementarity on concurrent writes (`no_lost_update`), strict revision monotonicity (`revision_monotone`), per-mode partition isolation (`mode_isolation`), and fail-closed validation on oversize (>256 KiB) or dangerous payloads.

## Modeling Assumptions
- `SyncMode` enumerates isolated layout partition keys (`expedition`, `meeting`, `writing`).
- `HostStore` is modeled as a total function `SyncMode → Option LayoutRecord`.
- Layout payloads carry `version`, UTF-8 byte size `bytes`, structural/dangerous-key flags (`hasForbiddenField`, `coordsValid`), and an opaque content tag `tag : Nat`.
- Concurrent writers both observe the same initial host `expectedRevision` and submit sequentially to the CAS store.

## What Is Abstracted Away
- JSON serialization, `SemaphoreSlim` async mutex scheduling, storage etags, and 250ms client debounce timers.
- Device identity string formatting (`ResolveUpdatedBy`) and recent 5-item history summary strings.
-/

namespace LongeFormal.Expedition.LayoutSync

/-- Mode partition keys (`expedition` is active now; `meeting`/`writing` are isolated future modes). -/
inductive SyncMode where
  | expedition
  | meeting
  | writing
  deriving DecidableEq, Repr

/-- Maximum UTF-8 payload byte size (256 KiB = 262,144 bytes). -/
def maxLayoutBytes : Nat := 256 * 1024

/-- Abstracted camp layout v2 payload with size & safety invariants. -/
structure LayoutPayload where
  version : Nat
  bytes : Nat
  hasForbiddenField : Bool
  coordsValid : Bool
  tag : Nat
  deriving DecidableEq, Repr

/-- Stored authoritative layout record (`ExpeditionLayoutRecord`). -/
structure LayoutRecord where
  mode : SyncMode
  revision : Nat
  layout : LayoutPayload
  historyCount : Nat
  deriving DecidableEq, Repr

/-- Per-mode partitioned host store. -/
abbrev HostStore := SyncMode → Option LayoutRecord

/-- Result of a host `PutLayoutAsync` CAS attempt. -/
inductive PutResult where
  | ok (saved : LayoutRecord) (nextStore : HostStore)
  | conflict (hostRevision : Nat) (preservedLocal : LayoutPayload)
  | invalid

/-- Combined validation guard matching `ExpeditionCampStore.ValidateLayout` and `layout-sync.ts:validateLayout`. -/
def isValidLayout (p : LayoutPayload) : Bool :=
  p.version == 2 && p.bytes ≤ maxLayoutBytes && !p.hasForbiddenField && p.coordsValid

/-- Bounded revision history counter (retains up to 5 recent snapshots). -/
def nextHistoryCount (prev : Nat) : Nat :=
  if prev + 1 ≤ 5 then prev + 1 else 5

/-- Update `HostStore` at a single mode key `m`, leaving all other modes untouched. -/
def updateMode (store : HostStore) (m : SyncMode) (rec : LayoutRecord) : HostStore :=
  fun k => if k == m then some rec else store k

/-- Host CAS write matching `ExpeditionCampStore.PutLayoutAsync`. -/
def putLayout (store : HostStore) (mode : SyncMode) (payload : LayoutPayload)
    (expectedRevision : Option Nat) : PutResult :=
  if !isValidLayout payload then
    .invalid
  else
    match store mode with
    | none =>
      match expectedRevision with
      | some (_ + 1) => .conflict 0 payload
      | _ =>
        let nextRec : LayoutRecord :=
          { mode := mode
            revision := 1
            layout := payload
            historyCount := 0 }
        .ok nextRec (updateMode store mode nextRec)
    | some existing =>
      if expectedRevision == some existing.revision then
        let nextRec : LayoutRecord :=
          { mode := mode
            revision := existing.revision + 1
            layout := payload
            historyCount := nextHistoryCount existing.historyCount }
        .ok nextRec (updateMode store mode nextRec)
      else
        .conflict existing.revision payload

/-- Client conflict state capturing both host revision and un-discarded local payload. -/
structure ClientPendingConflict where
  hostRevision : Nat
  localLayout : LayoutPayload
  deriving DecidableEq, Repr

/-- Outcome for one client write into client state: either synced or enters explicit conflict (never silent loss). -/
inductive ClientSyncOutcome where
  | synced (revision : Nat)
  | needsResolution (conflict : ClientPendingConflict)
  | rejectedInvalid
  deriving DecidableEq, Repr

/-- Convert `PutResult` into client outcome (conflict preserves local payload for 3-way user choice). -/
def toClientOutcome : PutResult → ClientSyncOutcome
  | .ok saved _ => .synced saved.revision
  | .conflict hostRev localVal => .needsResolution { hostRevision := hostRev, localLayout := localVal }
  | .invalid => .rejectedInvalid

/-- G16 (CAS at-most-one & complementary outcomes):
    Given two valid concurrent writes `p₁, p₂` that both observed the same initial host state
    (`expectedRevision = (store mode).map LayoutRecord.revision`),
    the first write succeeds and bumps revision, while the second write MUST conflict
    with `preservedLocal = p₂` — neither silently overwriting `p₁` nor silently discarding `p₂`. -/
theorem no_lost_update (store : HostStore) (mode : SyncMode) (p₁ p₂ : LayoutPayload)
    (hValid₁ : isValidLayout p₁ = true) (hValid₂ : isValidLayout p₂ = true) :
    let observedRev := (store mode).map LayoutRecord.revision
    match putLayout store mode p₁ observedRev with
    | .ok saved₁ store₁ =>
      let res₂ := putLayout store₁ mode p₂ observedRev
      (∃ conflict, toClientOutcome res₂ = .needsResolution conflict ∧
        conflict.hostRevision = saved₁.revision ∧
        conflict.localLayout = p₂) ∧
      store₁ mode = some saved₁
    | _ => False := by
  dsimp only
  cases hcur : store mode with
  | none =>
    simp [putLayout, hValid₁, hValid₂, hcur, updateMode, toClientOutcome]
  | some cur =>
    simp [putLayout, hValid₁, hValid₂, hcur, updateMode, toClientOutcome]

/-- G16: Every successful `putLayout` strictly advances `revision` (1 on creation, `cur.revision + 1` on update). -/
theorem revision_monotone (store : HostStore) (mode : SyncMode) (p : LayoutPayload)
    (expectedRev : Option Nat) (saved : LayoutRecord) (store' : HostStore)
    (hOk : putLayout store mode p expectedRev = .ok saved store') :
    match store mode with
    | none => saved.revision = 1
    | some prev => saved.revision = prev.revision + 1 ∧ prev.revision < saved.revision := by
  unfold putLayout at hOk
  by_cases hv : isValidLayout p = true
  · simp only [hv, Bool.not_true, Bool.false_eq_true, ↓reduceIte] at hOk
    cases hcur : store mode with
    | none =>
      simp only [hcur] at hOk
      cases expectedRev with
      | none =>
        simp at hOk
        obtain ⟨rfl, _⟩ := hOk
        rfl
      | some n =>
        cases n with
        | zero =>
          simp at hOk
          obtain ⟨rfl, _⟩ := hOk
          rfl
        | succ k =>
          simp at hOk
    | some prev =>
      simp only [hcur] at hOk
      by_cases heq : (expectedRev == some prev.revision) = true
      · simp only [heq, ↓reduceIte] at hOk
        injection hOk with hSaved _
        rw [← hSaved]
        exact ⟨rfl, Nat.lt_succ_self _⟩
      · simp [heq] at hOk
  · simp [hv] at hOk

/-- Stale revisions (`expected ≠ some cur.revision`) are always rejected with `conflict`. -/
theorem stale_revision_rejected (store : HostStore) (mode : SyncMode) (p : LayoutPayload)
    (cur : LayoutRecord) (expectedRev : Option Nat)
    (hValid : isValidLayout p = true)
    (hCur : store mode = some cur)
    (hStale : expectedRev ≠ some cur.revision) :
    putLayout store mode p expectedRev = .conflict cur.revision p := by
  unfold putLayout
  have hneq : (expectedRev == some cur.revision) = false := by
    simpa [beq_iff_eq] using hStale
  simp [hValid, hCur, hneq]

/-- G16: Writing to `mode₁` never alters the layout record stored in any distinct `mode₂ ≠ mode₁`. -/
theorem mode_isolation (store : HostStore) (mode₁ mode₂ : SyncMode) (p : LayoutPayload)
    (expectedRev : Option Nat) (saved : LayoutRecord) (store' : HostStore)
    (hNeq : mode₂ ≠ mode₁)
    (hOk : putLayout store mode₁ p expectedRev = .ok saved store') :
    store' mode₂ = store mode₂ := by
  unfold putLayout at hOk
  by_cases hv : isValidLayout p = true
  · simp only [hv, Bool.not_true, Bool.false_eq_true, ↓reduceIte] at hOk
    have hupd : (mode₂ == mode₁) = false := by simpa [beq_iff_eq] using hNeq
    cases hcur : store mode₁ with
    | none =>
      simp only [hcur] at hOk
      cases expectedRev with
      | none =>
        simp at hOk
        obtain ⟨_, rfl⟩ := hOk
        simp [updateMode, hupd]
      | some n =>
        cases n with
        | zero =>
          simp at hOk
          obtain ⟨_, rfl⟩ := hOk
          simp [updateMode, hupd]
        | succ k =>
          simp at hOk
    | some prev =>
      simp only [hcur] at hOk
      by_cases heq : (expectedRev == some prev.revision) = true
      · simp only [heq, ↓reduceIte] at hOk
        injection hOk with _ hst
        rw [← hst]
        simp [updateMode, hupd]
      · simp [heq] at hOk
  · simp [hv] at hOk

/-- Payloads exceeding 256 KiB or carrying forbidden script/HTML keys fail closed without modifying store. -/
theorem oversize_or_forbidden_rejected (store : HostStore) (mode : SyncMode) (p : LayoutPayload)
    (expectedRev : Option Nat)
    (hBad : p.bytes > maxLayoutBytes ∨ p.hasForbiddenField = true) :
    putLayout store mode p expectedRev = .invalid := by
  have hnot : isValidLayout p = false := by
    unfold isValidLayout
    rcases hBad with hbig | hforb
    · have hle : ¬ (p.bytes ≤ maxLayoutBytes) := Nat.not_le_of_gt hbig
      simp [hle]
    · simp [hforb]
  simp [putLayout, hnot]

end LongeFormal.Expedition.LayoutSync
