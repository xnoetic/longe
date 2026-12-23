/-
Workbench R-28, R-29, R-30, R-31, R-32 · D-38.
Formal specification of 六辔 Agent core invariants:
- R-28: kernel routing refuses research-only and unwired kernels (never falls back to prompt-only).
- R-29: fact vs. hypothesis zone isolation (hypothesis never becomes proven fact).
- R-30: five-class ordered legislation closed set (调候→病药→扶抑→通关→从势) and dual-path tie-break
  that never overrides cost or exclusion power, plus Group D deterministic tie-layer swap.
- R-31: at-most-once governed reframing (never reframes on unknown outcome; terminal states stay closed)
  and prior rollback rehearsal (missing any of the five checks forces unverified / read-only).
- R-32: Name/Deed/Result (循名验实) strict verdict precedence and controlled drafting gate.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent.Core/Liupei/LiupeiDecisions.cs`） | 模型（`Formal.Liupei`） |
| --- | --- |
| `LiupeiDecisions.AcceptEvidence` | `acceptEvidence` |
| `LiupeiDecisions.RouteKernel` | `routeKernel` |
| `LiupeiDecisions.EvaluateLegislation` | `evaluateLegislation` |
| `LiupeiDecisions.ContrastTieBreak` | `contrastTieBreak` |
| `LiupeiDecisions.StepReframe` | `stepReframe` |
| `LiupeiDecisions.EvaluateRollback` | `evaluateRollback` |
| `LiupeiDecisions.VerifyNameDeedResult` | `verifyNameDeedResult` |
| `LiupeiDecisions.DraftGate` | `draftGate` |
-/
namespace Formal.Liupei

/-- R-29. Separation of confirmed observations vs. unverified hypotheses. -/
inductive EvidenceZone where
  | fact | hypothesis
  deriving DecidableEq

/-- R-29. What an entry may enter into the frozen IR snapshot. -/
inductive EvidenceAcceptance where
  | provenFact | checkRequired | rejected
  deriving DecidableEq

/-- R-29. Hypotheses with testable expectations only request checks; they never prove facts. -/
def acceptEvidence (zone : EvidenceZone) (hasVerifiedOrTestable : Bool) : EvidenceAcceptance :=
  match zone, hasVerifiedOrTestable with
  | .fact, true => .provenFact
  | .fact, false => .rejected
  | .hypothesis, true => .checkRequired
  | .hypothesis, false => .rejected

theorem hypothesis_never_proves_fact (ok : Bool) :
    acceptEvidence .hypothesis ok ≠ .provenFact := by
  cases ok <;> decide

/-- R-28. Admission status of a requested or inferred kernel. -/
inductive KernelStatus where
  | active | contrastOnly | unwired | researchOnly
  deriving DecidableEq

/-- R-28. Top-level routing outcome before rule execution. -/
inductive RouteOutcome where
  | entered | missingSignal | unwiredKernel | researchOnly
  deriving DecidableEq

/-- R-28. Research-only arts and unwired kernels are explicitly refused; never prompt-driven. -/
def routeKernel (status : KernelStatus) (hasTable : Bool) : RouteOutcome :=
  match status with
  | .researchOnly => .researchOnly
  | .unwired => .unwiredKernel
  | .active => if hasTable then .entered else .missingSignal
  | .contrastOnly => if hasTable then .entered else .missingSignal

theorem research_only_never_enters (hasTable : Bool) :
    routeKernel .researchOnly hasTable = .researchOnly := by
  rfl

theorem unwired_never_enters (hasTable : Bool) :
    routeKernel .unwired hasTable = .unwiredKernel := by
  rfl

/-- R-30. Ordered five-class legislation closed set (调候→病药→扶抑→通关→从势). -/
inductive RemedyClass where
  | tiaoHou | bingYao | fuYi | tongGuan | congShi | holdForEvidence | outside
  deriving DecidableEq

/-- R-30. If a critical unknown could alter class selection, hold for evidence; otherwise open
only the first feasible class in fixed priority order, or abstain (`outside`). -/
def evaluateLegislation
    (criticalUnknown envDeviated abnormalOverride singleTunable dualConflict equivalentPath : Bool) :
    RemedyClass :=
  if criticalUnknown then .holdForEvidence
  else if envDeviated then .tiaoHou
  else if abnormalOverride then .bingYao
  else if singleTunable then .fuYi
  else if dualConflict then .tongGuan
  else if equivalentPath then .congShi
  else .outside

theorem legislation_critical_unknown_holds
    (e a s d q : Bool) :
    evaluateLegislation true e a s d q = .holdForEvidence := by
  rfl

theorem legislation_priority_tiaohou_first
    (a s d q : Bool) :
    evaluateLegislation false true a s d q = .tiaoHou := by
  rfl

theorem legislation_outside_when_none_match :
    evaluateLegislation false false false false false false = .outside := by
  rfl

/-- R-30. Tie-break choice between two candidate cells (A precedes B in sealed original order). -/
inductive ContrastPick where
  | pickA | pickB
  deriving DecidableEq

/-- R-30. Dual-path tie-break only replaces the final tie when cost and worst-case exclusion power
are identical. Group D deterministically swaps an exchangeable tie via `swapBit`. -/
def contrastTieBreak
    (sameCostAndPower dualEnabled aDual bDual groupD swapBit : Bool) : ContrastPick :=
  if !sameCostAndPower then .pickA
  else if !dualEnabled then .pickA
  else if aDual == bDual then .pickA
  else if groupD then (if swapBit then .pickB else .pickA)
  else if aDual then .pickA else .pickB

theorem contrast_tiebreak_never_overrides_cost_or_power
    (dualEnabled aDual bDual groupD swapBit : Bool) :
    contrastTieBreak false dualEnabled aDual bDual groupD swapBit = .pickA := by
  rfl

theorem contrast_disabled_preserves_order
    (sameCostAndPower aDual bDual groupD swapBit : Bool) :
    contrastTieBreak sameCostAndPower false aDual bDual groupD swapBit = .pickA := by
  cases sameCostAndPower <;> rfl

/-- R-31. Explicit state of governed reframing (at most once). -/
inductive ReframeState where
  | initial | reframed | exhausted | blockedUnknown
  deriving DecidableEq

/-- R-31. Transition of governed reframing.
- `unknownOutcome = true` always blocks reframing (`blockedUnknown`): check original receipt only.
- Terminal states (`exhausted`, `blockedUnknown`) never reopen (`none`).
- From `initial`, exhaustion with pre-authorized alternate and budget enters `reframed` (count 1).
- From `reframed`, a second exhaustion terminates in `exhausted` (never reframes twice). -/
def stepReframe
    (state : ReframeState)
    (currentExhausted hasAlternate budgetOk unknownOutcome : Bool) :
    Option ReframeState :=
  match state with
  | .exhausted | .blockedUnknown => none
  | .initial =>
      if unknownOutcome then some .blockedUnknown
      else if !currentExhausted then some .initial
      else if hasAlternate && budgetOk then some .reframed
      else some .exhausted
  | .reframed =>
      if unknownOutcome then some .blockedUnknown
      else if !currentExhausted then some .reframed
      else some .exhausted

theorem unknown_outcome_never_reframes
    (state : ReframeState) (ex alt bud : Bool) :
    stepReframe state ex alt bud true ≠ some .reframed := by
  cases state <;> cases ex <;> cases alt <;> cases bud <;> decide

theorem reframe_at_most_once
    (ex alt bud unk : Bool) :
    stepReframe .reframed ex alt bud unk = some .reframed → ex = false ∧ unk = false := by
  cases ex <;> cases alt <;> cases bud <;> cases unk <;> simp [stepReframe]

theorem reframe_terminal_stable
    (ex alt bud unk : Bool) :
    stepReframe .exhausted ex alt bud unk = none ∧
    stepReframe .blockedUnknown ex alt bud unk = none := by
  exact ⟨rfl, rfl⟩

/-- R-31. Prior rollback rehearsal status. -/
inductive RollbackState where
  | notRequired | verified | unverified
  deriving DecidableEq

/-- R-31. When reversibility is required, all five checks must hold; any omission yields `unverified`. -/
def evaluateRollback
    (required targetMatched protectedChecked stopReachable isolationRecorded reserveAvailable : Bool) :
    RollbackState :=
  if !required then .notRequired
  else if targetMatched && protectedChecked && stopReachable && isolationRecorded && reserveAvailable
    then .verified
  else .unverified

theorem rollback_verified_requires_all_five
    (req t p s i r : Bool) :
    evaluateRollback req t p s i r = .verified ↔
      req = true ∧ t = true ∧ p = true ∧ s = true ∧ i = true ∧ r = true := by
  cases req <;> cases t <;> cases p <;> cases s <;> cases i <;> cases r <;> simp [evaluateRollback]

/-- R-32. Name / Deed / Result (循名验实) independent verdict. -/
inductive VerificationVerdict where
  | rejected | pendingReceipt | unverified | pendingReview | passed
  deriving DecidableEq

/-- R-32. Strict verdict priority: violations/mismatches/failures/unverified-rollback reject first;
then missing receipt -> pendingReceipt; incomplete checks -> unverified; pending review -> pendingReview;
all clear -> passed. -/
def verifyNameDeedResult
    (scopeViolated versionMismatch assertionFailed rollbackUnverified
     missingReceipt checksIncomplete reviewPending : Bool) :
    VerificationVerdict :=
  if scopeViolated || versionMismatch || assertionFailed || rollbackUnverified then .rejected
  else if missingReceipt then .pendingReceipt
  else if checksIncomplete then .unverified
  else if reviewPending then .pendingReview
  else .passed

theorem scope_violation_always_rejects
    (ver asrt rb rec chk rev : Bool) :
    verifyNameDeedResult true ver asrt rb rec chk rev = .rejected := by
  rfl

theorem missing_receipt_never_passes
    (sc ver asrt rb chk rev : Bool) :
    verifyNameDeedResult sc ver asrt rb true chk rev ≠ .passed := by
  cases sc <;> cases ver <;> cases asrt <;> cases rb <;> cases chk <;> cases rev <;> decide

theorem passed_requires_all_clean
    (sc ver asrt rb rec chk rev : Bool) :
    verifyNameDeedResult sc ver asrt rb rec chk rev = .passed ↔
      sc = false ∧ ver = false ∧ asrt = false ∧ rb = false ∧
      rec = false ∧ chk = false ∧ rev = false := by
  cases sc <;> cases ver <;> cases asrt <;> cases rb <;> cases rec <;> cases chk <;> cases rev <;>
    simp [verifyNameDeedResult]

/-- R-31, R-32. Gate controlling whether 六辔 Agent may enter R-6 document planning/proposal. -/
inductive DraftGateDecision where
  | readOnly | allowDraft | deniedScope | deniedAuthority | deniedRollbackUnverified
  deriving DecidableEq

/-- R-31, R-32. Controlled drafting gate. Read-only by default; drafting requires explicit request,
clean scope, active editor & authorized target, non-abstained harness, and verified rollback. -/
def draftGate
    (writeRequested editorEnabled targetAuthorized rollbackVerified scopeViolated kernelAbstained : Bool) :
    DraftGateDecision :=
  if !writeRequested then .readOnly
  else if scopeViolated then .deniedScope
  else if !editorEnabled || !targetAuthorized then .deniedAuthority
  else if kernelAbstained then .readOnly
  else if !rollbackVerified then .deniedRollbackUnverified
  else .allowDraft

theorem draft_requires_all_guards
    (w e t r s a : Bool) :
    draftGate w e t r s a = .allowDraft ↔
      w = true ∧ e = true ∧ t = true ∧ r = true ∧ s = false ∧ a = false := by
  cases w <;> cases e <;> cases t <;> cases r <;> cases s <;> cases a <;> simp [draftGate]

theorem rollback_unverified_never_drafts
    (w e t s a : Bool) :
    draftGate w e t false s a ≠ .allowDraft := by
  cases w <;> cases e <;> cases t <;> cases s <;> cases a <;> decide

theorem abstained_kernel_never_drafts
    (w e t r s : Bool) :
    draftGate w e t r s true ≠ .allowDraft := by
  cases w <;> cases e <;> cases t <;> cases r <;> cases s <;> decide

end Formal.Liupei
