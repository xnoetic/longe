/-
Source: web/packages/longe/client-expedition/src/client/sound.ts, src/Longe.Expedition.Logbook/ExpeditionCampStore.cs, src/Longe.Expedition.Logbook/ExpeditionStorage.cs, src/Longe.Expedition.Web/ExpeditionLogbookRemoteFace.cs
Anchor: formal/lean/anchors/Expedition/ShowPreferences.yaml
Scope: Pure constructive formalization of G17 synchronized show & audio preferences (`expedition-player`): system reduced-motion capping (`system_caps`), non-escalation on system cap release (`cap_release_keeps_saved`), sound-off absorption (`sound_off_absorbs`), display level monotonicity (`level_monotone`), CAS revision monotonicity (`player_cas_monotone`), and volume clamping `[0, 100]`.

## Modeling Assumptions
- `DisplayLevel` has total order `off (0) ≤ reduced (1) ≤ full (2)`.
- `ShowPreferences` models `{ level, fxLow, sound, volume }` matching `ExpeditionShowPreferences` and `ExpeditionStorageDomains.IsValidPreferences`.
- `ShowPreferencesController` transitions model `onMediaChange`, `update`, and host CAS `PutPlayerAsync`.

## What Is Abstracted Away
- `localStorage` serialization, `matchMedia` browser listeners, and `SemaphoreSlim` mutex locking.
- `AudioContext` synthesis waveforms (`CUE_RECIPES`) and RPC network error retries.
-/

namespace LongeFormal.Expedition.ShowPreferences

/-- Display level (`off ⊑ reduced ⊑ full`). -/
inductive DisplayLevel where
  | off
  | reduced
  | full
  deriving DecidableEq, Repr

/-- Global sound switch (`on | off`). -/
inductive SoundSwitch where
  | on
  | off
  deriving DecidableEq, Repr

/-- Whitelisted real cue events. -/
inductive SoundCueEvent where
  | verdict
  | verdictRejected
  | scheduleDelivered
  | blueprintLanded
  deriving DecidableEq, Repr

/-- Visual animation primitives governed by display level. -/
inductive VisualAnimation where
  | particles
  | flicker
  | sway
  | transitionFade
  deriving DecidableEq, Repr

/-- Player preferences matching `ExpeditionShowPreferences`. -/
structure ShowPreferences where
  level : DisplayLevel
  fxLow : Bool
  sound : SoundSwitch
  volume : Nat
  deriving DecidableEq, Repr

/-- Controller runtime state matching `ShowPreferencesState`. -/
structure ControllerState where
  saved : ShowPreferences
  prefersReducedMotion : Bool
  effectiveLevel : DisplayLevel
  revision : Nat
  deriving DecidableEq, Repr

/-- Rank display level numerically (`off = 0, reduced = 1, full = 2`). -/
def levelRank : DisplayLevel → Nat
  | .off => 0
  | .reduced => 1
  | .full => 2

/-- Ordering relation `l₁ ⊑ l₂`. -/
def levelLe (l₁ l₂ : DisplayLevel) : Bool :=
  decide (levelRank l₁ ≤ levelRank l₂)

/-- Authoritative `displayLevel` evaluator (`sound.ts:displayLevel`). -/
def displayLevel (saved : DisplayLevel) (prefersReducedMotion : Bool) : DisplayLevel :=
  if !prefersReducedMotion then saved
  else match saved with
    | .off => .off
    | _ => .reduced

/-- Normalize preferences: clamps volume into `[0, 100]` (`normalizeShowPreferences`). -/
def normalizePreferences (p : ShowPreferences) : ShowPreferences :=
  { p with volume := if p.volume > 100 then 100 else p.volume }

/-- Validation predicate matching `ExpeditionStorageDomains.IsValidPreferences`. -/
def isValidPreferences (p : ShowPreferences) : Bool :=
  decide (p.volume ≤ 100)

/-- System `matchMedia` change transition (`ShowPreferencesController.onMediaChange`):
    updates `prefersReducedMotion` and `effectiveLevel` WITHOUT mutating `saved`. -/
def onMediaChange (st : ControllerState) (nextReduced : Bool) : ControllerState :=
  { st with
    prefersReducedMotion := nextReduced
    effectiveLevel := displayLevel st.saved.level nextReduced }

/-- Active visual animation set per display level. -/
def visualAnimations : DisplayLevel → List VisualAnimation
  | .off => []
  | .reduced => [.transitionFade]
  | .full => [.particles, .flicker, .sway, .transitionFade]

/-- Audio playback tracker (`SoundPlayer.play` count, `AudioContext` creation count, and last cue). -/
structure AudioCounters where
  audioContextCount : Nat
  playCount : Nat
  lastCue : Option SoundCueEvent := none
  deriving DecidableEq, Repr

/-- Attempt to play a single cue event under current `sound` switch and `volume`. -/
def stepSoundCue (sound : SoundSwitch) (volume : Nat) (acc : AudioCounters) (ev : SoundCueEvent) : AudioCounters :=
  match sound with
  | .off => acc
  | .on =>
    if volume == 0 then acc
    else { audioContextCount := 1, playCount := acc.playCount + 1, lastCue := some ev }

/-- Run an entire sequence of cue events from an initial counter state. -/
def runSoundEvents (sound : SoundSwitch) (volume : Nat) (init : AudioCounters) (evs : List SoundCueEvent) :
    AudioCounters :=
  evs.foldl (stepSoundCue sound volume) init

/-- Stored host `expedition-player` record. -/
structure PlayerRecord where
  revision : Nat
  preferences : ShowPreferences
  deriving DecidableEq, Repr

/-- Host CAS result for `PutPlayerAsync`. -/
inductive PutPlayerResult where
  | invalid
  | conflict (hostRevision : Nat)
  | ok (record : PlayerRecord)
  deriving DecidableEq, Repr

/-- Host CAS write matching `ExpeditionCampStore.PutPlayerAsync`. -/
def putPlayer (existing : Option PlayerRecord) (prefs : ShowPreferences) (expectedRev : Option Nat) :
    PutPlayerResult :=
  if !isValidPreferences prefs then
    .invalid
  else
    match existing with
    | none =>
      match expectedRev with
      | some (_ + 1) => .conflict 0
      | _ => .ok { revision := 1, preferences := prefs }
    | some cur =>
      if expectedRev == some cur.revision then
        .ok { revision := cur.revision + 1, preferences := prefs }
      else
        .conflict cur.revision

/-- G17: When `prefersReducedMotion = true`, effective level is capped at `reduced` for any saved value. -/
theorem system_caps (saved : ShowPreferences) :
    levelLe (displayLevel saved.level true) .reduced = true := by
  cases saved.level <;> decide

/-- G17: Round-trip capping and releasing system `prefers-reduced-motion` (`→ true → false`)
    preserves `saved` unchanged, caps during `true`, and restores `saved.level` on release without
    ever downgrading `afterCap.effectiveLevel` past `released.effectiveLevel`. -/
theorem cap_release_keeps_saved (st : ControllerState) :
    let afterCap := onMediaChange st true
    let released := onMediaChange afterCap false
    afterCap.saved = st.saved ∧
    levelLe afterCap.effectiveLevel .reduced = true ∧
    released.saved = st.saved ∧
    released.effectiveLevel = st.saved.level ∧
    levelLe afterCap.effectiveLevel released.effectiveLevel = true := by
  rcases st with ⟨⟨lvl, fxLow, snd, vol⟩, _, _, _⟩
  cases lvl <;> simp [onMediaChange, displayLevel, levelLe, levelRank]

/-- G17: When `sound = .off`, any sequence of cue events produces 0 play calls and 0 new `AudioContext`s. -/
theorem sound_off_absorbs (volume : Nat) (evs : List SoundCueEvent) :
    runSoundEvents .off volume { audioContextCount := 0, playCount := 0, lastCue := none } evs =
    { audioContextCount := 0, playCount := 0, lastCue := none } := by
  unfold runSoundEvents
  have hgen : ∀ (acc : AudioCounters) (xs : List SoundCueEvent),
      xs.foldl (stepSoundCue .off volume) acc = acc := by
    intro acc xs
    induction xs with
    | nil => rfl
    | cons _ rest ih => simp [List.foldl, stepSoundCue, ih]
  exact hgen { audioContextCount := 0, playCount := 0, lastCue := none } evs

/-- G17: Lowering display level only shrinks or preserves the active visual animation set. -/
theorem level_monotone (l₁ l₂ : DisplayLevel) (hLe : levelLe l₁ l₂ = true) :
    ∀ anim ∈ visualAnimations l₁, anim ∈ visualAnimations l₂ := by
  cases l₁ <;> cases l₂ <;> simp_all [levelLe, levelRank, visualAnimations] <;> decide

/-- CAS `putPlayer` strictly advances revision and rejects any stale expected revision. -/
theorem player_cas_monotone (existing : Option PlayerRecord) (prefs : ShowPreferences)
    (expectedRev : Option Nat) (rec : PlayerRecord)
    (hOk : putPlayer existing prefs expectedRev = .ok rec) :
    match existing with
    | none => rec.revision = 1
    | some prev => rec.revision = prev.revision + 1 ∧ prev.revision < rec.revision := by
  unfold putPlayer at hOk
  by_cases hv : isValidPreferences prefs = true
  · simp only [hv, Bool.not_true, Bool.false_eq_true, ↓reduceIte] at hOk
    cases existing with
    | none =>
      cases expectedRev with
      | none =>
        simp only [PutPlayerResult.ok.injEq] at hOk
        exact congrArg PlayerRecord.revision hOk.symm
      | some n =>
        cases n with
        | zero =>
          simp only [PutPlayerResult.ok.injEq] at hOk
          exact congrArg PlayerRecord.revision hOk.symm
        | succ _ => simp at hOk
    | some prev =>
      simp only at hOk
      by_cases heq : (expectedRev == some prev.revision) = true
      · simp only [heq, ↓reduceIte, PutPlayerResult.ok.injEq] at hOk
        have hRev : rec.revision = prev.revision + 1 := congrArg PlayerRecord.revision hOk.symm
        exact ⟨hRev, by rw [hRev]; exact Nat.lt_succ_self _⟩
      · simp [heq] at hOk
  · simp [hv] at hOk

/-- Normalized volume always lies within `[0, 100]` and passes `isValidPreferences`. -/
theorem volume_bounded_0_100 (p : ShowPreferences) :
    (normalizePreferences p).volume ≤ 100 ∧
    isValidPreferences (normalizePreferences p) = true := by
  unfold normalizePreferences isValidPreferences
  by_cases h : p.volume > 100
  · simp [h]
  · simp [h]; omega

end LongeFormal.Expedition.ShowPreferences
