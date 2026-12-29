import Formal.ResourceWrite
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.ResourceWrite

instance : FiniteDomain GrantKind where
  all := [.none, .readOnly, .writeGrant]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain WriteGrantStatus where
  all := [.active, .revoked, .expired, .staleGeneration, .wiringVoid]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain AccessMode where
  all := [.plan, .ask, .acceptEdits, .full]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain WriteOp where
  all := [.update, .create, .delete]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain Actor where
  all := [.user, .agent, .appPage, .executor]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain CardStatus where
  all := [.pending, .accepted, .applied, .rejected, .voided, .outcomeUnknown]
  complete := by intro x; cases x <;> simp

def grantKindName : GrantKind → String
  | .none => "none"
  | .readOnly => "read_only"
  | .writeGrant => "write_grant"

def writeGrantStatusName : WriteGrantStatus → String
  | .active => "active"
  | .revoked => "revoked"
  | .expired => "expired"
  | .staleGeneration => "stale_generation"
  | .wiringVoid => "wiring_void"

def accessModeName : AccessMode → String
  | .plan => "plan"
  | .ask => "ask"
  | .acceptEdits => "accept_edits"
  | .full => "full"

def writeOpName : WriteOp → String
  | .update => "update"
  | .create => "create"
  | .delete => "delete"

def actorName : Actor → String
  | .user => "user"
  | .agent => "agent"
  | .appPage => "app_page"
  | .executor => "executor"

def cardStatusName : CardStatus → String
  | .pending => "pending"
  | .accepted => "accepted"
  | .applied => "applied"
  | .rejected => "rejected"
  | .voided => "voided"
  | .outcomeUnknown => "outcome_unknown"

def proposeVerdictName : ProposeVerdict → String
  | .showCard => "show_card"
  | .denyReadOnly => "deny_read_only"
  | .denyNoWriteGrant => "deny_no_write_grant"
  | .denyDelete => "deny_delete"
  | .denyCrossContainer => "deny_cross_container"
  | .denyCrossExecutor => "deny_cross_executor"
  | .denyBinding => "deny_binding"
  | .denySizeLimit => "deny_size_limit"
  | .denyPendingLimit => "deny_pending_limit"
  | .denyStaleDigest => "deny_stale_digest"

def acceptVerdictName : AcceptVerdict → String
  | .issueReceipt => "issue_receipt"
  | .denyNonUser => "deny_non_user"
  | .denyCardState => "deny_card_state"
  | .denyGrantInvalid => "deny_grant_invalid"
  | .denyDigestDrift => "deny_digest_drift"

def applyVerdictName : ApplyVerdict → String
  | .commitWrite => "commit_write"
  | .denyNotAccepted => "deny_not_accepted"
  | .denyReceiptSpent => "deny_receipt_spent"
  | .denyGrantInvalid => "deny_grant_invalid"
  | .denyOldDigestMismatch => "deny_old_digest_mismatch"
  | .denyContentMismatch => "deny_content_mismatch"
  | .denyDelete => "deny_delete"

def reconcileName : ReconcileOutcome → String
  | .confirmedApplied => "confirmed_applied"
  | .confirmedUnchanged => "confirmed_unchanged"
  | .driftedOther => "drifted_other"
  | .stillUnknown => "still_unknown"

def writeGrantValidVectors : List String :=
  exhaustiveVectors (α := GrantKind × WriteGrantStatus) fun (k, s) =>
    vec "writeGrantValid"
      (String.intercalate "-" [grantKindName k, writeGrantStatusName s])
      [("grantKind", strJson (grantKindName k)), ("grantStatus", strJson (writeGrantStatusName s))]
      (boolJson (writeGrantValid k s))

example : writeGrantValidVectors.length = exhaustiveCard (GrantKind × WriteGrantStatus) :=
  exhaustiveVectors_length _

def writeBindingsVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × (Bool × Bool)) fun
    (((ss, ai), (ag, sc)), (se, wu)) =>
      vec "writeBindingsMatch"
        (String.intercalate "-" ([ss, ai, ag, sc, se, wu].map boolJson))
        [("sameSession", boolJson ss), ("sameAppIdentity", boolJson ai),
         ("sameAppGeneration", boolJson ag), ("sameContainer", boolJson sc),
         ("sameExecutor", boolJson se), ("wiringUsable", boolJson wu)]
        (boolJson (writeBindingsMatch ss ai ag sc se wu))

example : writeBindingsVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def evaluateProposeVectors : List String :=
  exhaustiveVectors (α := ((GrantKind × Bool) × WriteOp) × (((Bool × Bool) × (Bool × Bool)) × (Bool × Bool))) fun
    (((gk, ga), op), (((sc, se), (bk, ws)), (up, bd))) =>
      vec "evaluatePropose"
        (String.intercalate "-"
          ([grantKindName gk, boolJson ga, writeOpName op] ++ ([sc, se, bk, ws, up, bd].map boolJson)))
        [("grantKind", strJson (grantKindName gk)), ("grantActive", boolJson ga),
         ("writeOp", strJson (writeOpName op)), ("sameContainer", boolJson sc),
         ("sameExecutor", boolJson se), ("bindingsOk", boolJson bk),
         ("withinSize", boolJson ws), ("underPending", boolJson up),
         ("baseDigestOk", boolJson bd)]
        (strJson (proposeVerdictName (evaluatePropose gk ga op sc se bk ws up bd)))

example : evaluateProposeVectors.length =
    exhaustiveCard (((GrantKind × Bool) × WriteOp) × (((Bool × Bool) × (Bool × Bool)) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def evaluateAcceptVectors : List String :=
  exhaustiveVectors (α := ((Actor × AccessMode) × CardStatus) × ((Bool × Bool) × Bool)) fun
    (((a, m), c), ((gv, sg), dm)) =>
      vec "evaluateAccept"
        (String.intercalate "-"
          [actorName a, accessModeName m, cardStatusName c, boolJson gv, boolJson sg, boolJson dm])
        [("actor", strJson (actorName a)), ("mode", strJson (accessModeName m)),
         ("card", strJson (cardStatusName c)), ("grantStillValid", boolJson gv),
         ("sameGeneration", boolJson sg), ("digestMatches", boolJson dm)]
        (strJson (acceptVerdictName (evaluateAccept a m c gv sg dm)))

example : evaluateAcceptVectors.length =
    exhaustiveCard (((Actor × AccessMode) × CardStatus) × ((Bool × Bool) × Bool)) :=
  exhaustiveVectors_length _

def evaluateApplyVectors : List String :=
  exhaustiveVectors (α := (CardStatus × WriteOp) × (((Bool × Bool) × (Bool × Bool)) × Bool)) fun
    ((c, op), (((rf, gv), (sg, od)), ac)) =>
      vec "evaluateApply"
        (String.intercalate "-"
          ([cardStatusName c, writeOpName op] ++ ([rf, gv, sg, od, ac].map boolJson)))
        [("card", strJson (cardStatusName c)), ("writeOp", strJson (writeOpName op)),
         ("receiptFresh", boolJson rf), ("grantStillValid", boolJson gv),
         ("sameGeneration", boolJson sg), ("oldDigestMatches", boolJson od),
         ("appliedContentMatches", boolJson ac)]
        (strJson (applyVerdictName (evaluateApply c op rf gv sg od ac)))

example : evaluateApplyVectors.length =
    exhaustiveCard ((CardStatus × WriteOp) × (((Bool × Bool) × (Bool × Bool)) × Bool)) :=
  exhaustiveVectors_length _

def invalidateVectors : List String :=
  exhaustiveVectors (α := (CardStatus × Bool) × (Bool × Bool)) fun ((c, rv), (gc, wb)) =>
    vec "invalidateInFlight"
      (String.intercalate "-" [cardStatusName c, boolJson rv, boolJson gc, boolJson wb])
      [("card", strJson (cardStatusName c)), ("revoked", boolJson rv),
       ("generationChanged", boolJson gc), ("wiringBroken", boolJson wb)]
      (strJson (cardStatusName (invalidateInFlight c rv gc wb)))

example : invalidateVectors.length = exhaustiveCard ((CardStatus × Bool) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def reconcileVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × Bool) fun ((ps, mp), mb) =>
    vec "reconcileUnknown"
      (String.intercalate "-" ([ps, mp, mb].map boolJson))
      [("probeSucceeded", boolJson ps), ("matchesProposed", boolJson mp),
       ("matchesBefore", boolJson mb)]
      (strJson (reconcileName (reconcileUnknown ps mp mb)))

example : reconcileVectors.length = exhaustiveCard ((Bool × Bool) × Bool) :=
  exhaustiveVectors_length _

def appliedReceiptVectors : List String :=
  exhaustiveVectors (α := CardStatus × Bool) fun (c, claim) =>
    vec "isAppliedReceipt"
      (String.intercalate "-" [cardStatusName c, boolJson claim])
      [("card", strJson (cardStatusName c)), ("modelClaimsModified", boolJson claim)]
      (boolJson (isAppliedReceipt c claim))

example : appliedReceiptVectors.length = exhaustiveCard (CardStatus × Bool) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "resource-write-vectors.json"
    vectors := writeGrantValidVectors ++ writeBindingsVectors ++ evaluateProposeVectors ++
      evaluateAcceptVectors ++ evaluateApplyVectors ++ invalidateVectors ++
      reconcileVectors ++ appliedReceiptVectors }

end Formal.ResourceWrite
