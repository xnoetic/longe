import Formal.WorkOwnership
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.WorkOwnership

instance : FiniteDomain LeaseState where
  all := [.free, .held, .expired, .released]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain LeaseAction where
  all := [.claim, .renew, .release, .expire, .transfer]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain Actor where
  all := [.exec1, .exec2, .supervisor]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain Scope where
  all := [.scopeA, .scopeB]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain OpMatch where
  all := [.fresh, .sameArgs, .diffArgs]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain BudgetChargeState where
  all := [.pending, .settled, .releasedProvenAbsent, .unknownAwaitingHuman, .assumedByHuman]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain BudgetAction where
  all := [.settleActual, .releaseAbsent, .markUnknown, .humanAssume, .autoReleaseAttempt]
  complete := by intro x; cases x <;> simp

def leaseStateName : LeaseState → String
  | .free => "free" | .held => "held" | .expired => "expired" | .released => "released"

def leaseActionName : LeaseAction → String
  | .claim => "claim" | .renew => "renew" | .release => "release" | .expire => "expire" | .transfer => "transfer"

def actorName : Actor → String
  | .exec1 => "exec1" | .exec2 => "exec2" | .supervisor => "supervisor"

def scopeName : Scope → String
  | .scopeA => "scopeA" | .scopeB => "scopeB"

def opMatchName : OpMatch → String
  | .fresh => "fresh" | .sameArgs => "sameArgs" | .diffArgs => "diffArgs"

def writeOutcomeName : WriteOutcome → String
  | .committed => "committed"
  | .replayed => "replayed"
  | .rejectedConflict => "rejected_conflict"
  | .rejectedStaleEpoch => "rejected_stale_epoch"
  | .rejectedUnheld => "rejected_unheld"
  | .rejectedUnknownPending => "rejected_unknown_pending"
  | .rejectedRoleDenied => "rejected_role_denied"

def handoffOutcomeName : HandoffOutcome → String
  | .accepted => "accepted"
  | .deniedTerminalReopen => "denied_terminal_reopen"
  | .deniedMissingCheckpoint => "denied_missing_checkpoint"
  | .deniedMissingGrant => "denied_missing_grant"
  | .deniedRole => "denied_role"

def chargeStateName : BudgetChargeState → String
  | .pending => "pending"
  | .settled => "settled"
  | .releasedProvenAbsent => "released_proven_absent"
  | .unknownAwaitingHuman => "unknown_awaiting_human"
  | .assumedByHuman => "assumed_by_human"

def budgetActionName : BudgetAction → String
  | .settleActual => "settle_actual"
  | .releaseAbsent => "release_absent"
  | .markUnknown => "mark_unknown"
  | .humanAssume => "human_assume"
  | .autoReleaseAttempt => "auto_release_attempt"

def reserveOutcomeName : BudgetReserveOutcome → String
  | .allowReserve => "allow_reserve"
  | .denyInvalidAmount => "deny_invalid_amount"
  | .denyRole => "deny_role"
  | .denyPaused => "deny_paused"
  | .denyExhausted => "deny_exhausted"

def chargeStepName : ChargeStepOutcome → String
  | .toSettled => "to_settled"
  | .toReleasedAbsent => "to_released_absent"
  | .toUnknown => "to_unknown"
  | .toAssumed => "to_assumed"
  | .replayReceipt => "replay_receipt"
  | .conflictMismatch => "conflict_mismatch"
  | .denyAutoRelease => "deny_auto_release"
  | .denyInvalidTransition => "deny_invalid_transition"

def leaseStepVectors : List String :=
  let cases : List (LeaseState × Nat × Option Actor × Actor × Nat × LeaseAction × Bool) :=
    [ (.free, 0, none, .exec1, 0, .claim, false),
      (.free, 0, none, .supervisor, 0, .claim, false),
      (.held, 1, some .exec1, .exec2, 1, .claim, false),
      (.held, 1, some .exec1, .exec1, 1, .renew, false),
      (.held, 1, some .exec1, .exec1, 0, .renew, false),
      (.held, 1, some .exec1, .exec2, 1, .renew, false),
      (.held, 1, some .exec1, .exec1, 1, .release, false),
      (.held, 1, some .exec1, .exec2, 1, .release, false),
      (.held, 1, some .exec1, .exec1, 1, .expire, false),
      (.expired, 1, none, .exec2, 1, .claim, false),
      (.released, 2, none, .exec1, 2, .claim, false),
      (.held, 3, some .exec1, .exec2, 3, .transfer, true),
      (.held, 3, some .exec1, .exec2, 3, .transfer, false),
      (.held, 3, some .exec1, .exec2, 2, .transfer, true),
      (.held, 3, some .exec1, .exec1, 3, .transfer, true),
      (.held, 3, some .exec1, .supervisor, 3, .transfer, true),
      (.free, 0, none, .exec1, 0, .release, false),
      (.expired, 1, none, .exec1, 1, .renew, false) ]
  cases.zipIdx.map fun ((st, ep, h, ra, re, act, ht), idx) =>
    let r := stepLease st ep h ra re act ht
    let holderStr := optJson (fun a => strJson (actorName a)) h
    let expected := strJson (boolJson r.accepted ++ "/" ++ leaseStateName r.state ++ "/" ++
      toString r.epoch ++ "/" ++ (match r.holder with | some a => actorName a | none => "none"))
    vec "stepLease" s!"case-{idx}"
      [("state", strJson (leaseStateName st)), ("epoch", natJson ep), ("holder", holderStr),
       ("reqActor", strJson (actorName ra)), ("reqEpoch", natJson re),
       ("action", strJson (leaseActionName act)), ("humanTakeover", boolJson ht)]
      expected

def leaseWriteVectors : List String :=
  let cases : List (LeaseState × Nat × Nat × Bool × Bool × OpMatch × Bool) :=
    [ (.held, 2, 2, true, false, .fresh, true),
      (.held, 2, 1, true, false, .fresh, true),
      (.held, 2, 2, false, false, .fresh, true),
      (.expired, 2, 2, true, false, .fresh, true),
      (.released, 2, 2, true, false, .fresh, true),
      (.free, 0, 0, true, false, .fresh, true),
      (.held, 2, 2, true, true, .fresh, true),
      (.held, 2, 2, true, true, .sameArgs, true),
      (.held, 2, 1, false, true, .sameArgs, true),
      (.held, 2, 2, true, false, .diffArgs, true),
      (.held, 2, 1, false, true, .diffArgs, true),
      (.held, 2, 2, true, false, .fresh, false),
      (.held, 2, 2, true, false, .sameArgs, false) ]
  cases.zipIdx.map fun ((st, ce, re, hm, pu, om, acw), idx) =>
    vec "evaluateLeaseWrite" s!"case-{idx}"
      [("state", strJson (leaseStateName st)), ("currentEpoch", natJson ce), ("reqEpoch", natJson re),
       ("holderMatches", boolJson hm), ("hasPendingUnknown", boolJson pu),
       ("opMatch", strJson (opMatchName om)), ("actorCanWrite", boolJson acw)]
      (strJson (writeOutcomeName (evaluateLeaseWrite st ce re hm pu om acw)))

def scopeVectors : List String :=
  exhaustiveVectors (α := (Scope × LeaseState) × Scope) fun ((hs, st), ts) =>
    vec "canAccessScope" s!"{scopeName hs}-{leaseStateName st}-{scopeName ts}"
      [("heldScope", strJson (scopeName hs)), ("heldState", strJson (leaseStateName st)),
       ("targetScope", strJson (scopeName ts))]
      (boolJson (canAccessScope hs st ts))

def handoffVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × Bool) fun (((tt, nr), (cp, gr)), rc) =>
    vec "evaluateHandoff"
      (String.intercalate "-" ([tt, nr, cp, gr, rc].map boolJson))
      [("taskTerminal", boolJson tt), ("isNewRequest", boolJson nr),
       ("hasValidCheckpoint", boolJson cp), ("hasFreshGrant", boolJson gr),
       ("roleCanExecute", boolJson rc)]
      (strJson (handoffOutcomeName (evaluateHandoff tt nr cp gr rc)))

def reserveVectors : List String :=
  let cases : List (Nat × Nat × Nat × Bool × Bool × Bool × Bool) :=
    [ (1, 100, 60, true, true, false, true),
      (0, 100, 60, true, true, false, true),
      (2, 50, 60, true, true, false, true),
      (2, 100, 0, true, true, false, true),
      (2, 100, 60, true, true, false, false),
      (2, 100, 60, false, true, false, true),
      (2, 100, 60, true, false, false, true),
      (2, 100, 60, true, true, true, true),
      (1, 100, 100, true, true, false, true) ]
  cases.zipIdx.map fun ((rl, tl, rt, ro, wo, p, va), idx) =>
    let (out, remR, remT) := atomicReserve rl tl rt ro wo p va
    vec "atomicReserve" s!"case-{idx}"
      [("reqLeft", natJson rl), ("tokenLeft", natJson tl), ("reqTokens", natJson rt),
       ("roleOk", boolJson ro), ("watchdogOk", boolJson wo), ("paused", boolJson p), ("validAttempt", boolJson va)]
      (strJson s!"{reserveOutcomeName out}/{remR}/{remT}")

def chargeStepVectors : List String :=
  let cases : List (BudgetChargeState × BudgetAction × Bool × Bool × Bool) :=
    [ (.pending, .settleActual, true, true, false),
      (.pending, .settleActual, false, true, false),
      (.pending, .settleActual, true, false, false),
      (.pending, .releaseAbsent, true, true, false),
      (.pending, .releaseAbsent, true, false, false),
      (.pending, .markUnknown, true, true, false),
      (.pending, .autoReleaseAttempt, true, true, false),
      (.unknownAwaitingHuman, .settleActual, true, true, false),
      (.unknownAwaitingHuman, .settleActual, true, false, false),
      (.unknownAwaitingHuman, .humanAssume, true, false, true),
      (.unknownAwaitingHuman, .humanAssume, true, false, false),
      (.unknownAwaitingHuman, .releaseAbsent, true, true, true),
      (.unknownAwaitingHuman, .autoReleaseAttempt, true, true, true),
      (.settled, .settleActual, true, true, false),
      (.settled, .settleActual, true, false, false),
      (.settled, .autoReleaseAttempt, true, true, false),
      (.assumedByHuman, .humanAssume, true, false, true),
      (.assumedByHuman, .humanAssume, true, false, false),
      (.releasedProvenAbsent, .settleActual, true, true, false) ]
  cases.zipIdx.map fun ((st, act, wr, rm, hc), idx) =>
    vec "stepCharge" s!"case-{idx}"
      [("state", strJson (chargeStateName st)), ("action", strJson (budgetActionName act)),
       ("withinReserve", boolJson wr), ("receiptMatches", boolJson rm), ("humanConfirmed", boolJson hc)]
      (strJson (chargeStepName (stepCharge st act wr rm hc)))

def unsettledVectors : List String :=
  exhaustiveVectors (α := BudgetChargeState) fun st =>
    vec "isUnsettled" (chargeStateName st)
      [("state", strJson (chargeStateName st))]
      (boolJson (isUnsettled st))

def vectorFile : VectorFile :=
  { fileName := "work-ownership-vectors.json"
    vectors := leaseStepVectors ++ leaseWriteVectors ++ scopeVectors ++
      handoffVectors ++ reserveVectors ++ chargeStepVectors ++ unsettledVectors }

end Formal.WorkOwnership
