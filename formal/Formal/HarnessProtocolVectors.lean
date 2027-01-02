import Formal.HarnessProtocol
import Formal.VectorKit
import Formal.ExhaustiveDomain

namespace Formal.HarnessProtocol

instance : FiniteDomain TurnStage where
  all := [.empty, .accepted, .running, .waiting, .stopping, .terminal]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain TurnEventKind where
  all := [.accept, .start, .execute, .stop, .terminal, .lateReconcile]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ResourceState where
  all := [.registered, .running, .stopping, .cancelledBeforeStart, .completed, .failed, .stopped, .unknown]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ResourceAction where
  all := [.start, .stop, .complete, .fail, .halt, .loseReceipt, .cancelBeforeStart]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain CursorRelation where
  all := [.behind, .inRange, .ahead]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain GrantState where
  all := [.pending, .approved, .rejected, .expired, .revoked, .consumed]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain GrantAction where
  all := [.approve, .reject, .consume, .revoke, .expire]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain Availability where
  all := [.available, .limited, .unavailable]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain Verification where
  all := [.unverified, .verified, .failed]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain RequestedAction where
  all := [.pureChat, .readMaterial, .writeDocument, .compact, .fork, .cancel]
  complete := by intro x; cases x <;> simp

def turnStageName : TurnStage → String
  | .empty => "empty"
  | .accepted => "accepted"
  | .running => "running"
  | .waiting => "waiting"
  | .stopping => "stopping"
  | .terminal => "terminal"

def turnEventKindName : TurnEventKind → String
  | .accept => "accept"
  | .start => "start"
  | .execute => "execute"
  | .stop => "stop"
  | .terminal => "terminal"
  | .lateReconcile => "lateReconcile"

def turnVerdictName : TurnVerdict → String
  | .allow => "allow"
  | .reconcileOnly => "reconcileOnly"
  | .deny => "deny"

def resourceStateName : ResourceState → String
  | .registered => "registered"
  | .running => "running"
  | .stopping => "stopping"
  | .cancelledBeforeStart => "cancelledBeforeStart"
  | .completed => "completed"
  | .failed => "failed"
  | .stopped => "stopped"
  | .unknown => "unknown"

def resourceActionName : ResourceAction → String
  | .start => "start"
  | .stop => "stop"
  | .complete => "complete"
  | .fail => "fail"
  | .halt => "halt"
  | .loseReceipt => "loseReceipt"
  | .cancelBeforeStart => "cancelBeforeStart"

def resourceOutcomeName : ResourceOutcome → String
  | .next s => resourceStateName s
  | .replayed => "replayed"
  | .conflict => "conflict"
  | .denied => "denied"

def cursorRelationName : CursorRelation → String
  | .behind => "behind"
  | .inRange => "inRange"
  | .ahead => "ahead"

def attachOutcomeName : AttachOutcome → String
  | .delta => "delta"
  | .snapshotResync => "snapshotResync"
  | .rejectedGeneration => "rejectedGeneration"

def grantStateName : GrantState → String
  | .pending => "pending"
  | .approved => "approved"
  | .rejected => "rejected"
  | .expired => "expired"
  | .revoked => "revoked"
  | .consumed => "consumed"

def grantActionName : GrantAction → String
  | .approve => "approve"
  | .reject => "reject"
  | .consume => "consume"
  | .revoke => "revoke"
  | .expire => "expire"

def grantOutcomeName : GrantOutcome → String
  | .next s => grantStateName s
  | .replayed => "replayed"
  | .conflict => "conflict"
  | .denied => "denied"

def availabilityName : Availability → String
  | .available => "available"
  | .limited => "limited"
  | .unavailable => "unavailable"

def verificationName : Verification → String
  | .unverified => "unverified"
  | .verified => "verified"
  | .failed => "failed"

def requestedActionName : RequestedAction → String
  | .pureChat => "pureChat"
  | .readMaterial => "readMaterial"
  | .writeDocument => "writeDocument"
  | .compact => "compact"
  | .fork => "fork"
  | .cancel => "cancel"

def degradationOutcomeName : DegradationOutcome → String
  | .allow => "allow"
  | .allowDegraded => "allowDegraded"
  | .deny => "deny"

def checkpointVerdictName : CheckpointVerdict → String
  | .commit => "commit"
  | .rejectBoundary => "rejectBoundary"
  | .rejectStale => "rejectStale"
  | .rejectLoopLimit => "rejectLoopLimit"
  | .rejectNoGain => "rejectNoGain"
  | .rejectCapacity => "rejectCapacity"

def contractProjectionVerdictName : ContractProjectionVerdict → String
  | .projectAuthoritative => "projectAuthoritative"
  | .projectEmpty => "projectEmpty"
  | .blockedRevoked => "blockedRevoked"
  | .blockedEgress => "blockedEgress"

def turnEventVectors : List String :=
  exhaustiveVectors (α := TurnStage × TurnEventKind × Bool) fun (stage, kind, sameGen) =>
    vec "turnEvent" s!"{turnStageName stage}-{turnEventKindName kind}-{boolJson sameGen}"
      [("stage", strJson (turnStageName stage)),
       ("kind", strJson (turnEventKindName kind)),
       ("sameGeneration", boolJson sameGen)]
      (strJson (turnVerdictName (stepTurnEvent stage kind sameGen)))

example : turnEventVectors.length = exhaustiveCard (TurnStage × TurnEventKind × Bool) :=
  exhaustiveVectors_length _

def resourceVectors : List String :=
  exhaustiveVectors (α := ResourceState × ResourceAction × Bool × Bool) fun (st, act, ev, gen) =>
    vec "resource" s!"{resourceStateName st}-{resourceActionName act}-{boolJson ev}-{boolJson gen}"
      [("state", strJson (resourceStateName st)),
       ("action", strJson (resourceActionName act)),
       ("hasEvidence", boolJson ev),
       ("sameGeneration", boolJson gen)]
      (strJson (resourceOutcomeName (stepResource st act ev gen)))

example : resourceVectors.length = exhaustiveCard (ResourceState × ResourceAction × Bool × Bool) :=
  exhaustiveVectors_length _

def attachVectors : List String :=
  exhaustiveVectors (α := CursorRelation × Bool × Bool) fun (rel, sameGen, sameAttempt) =>
    vec "attach" s!"{cursorRelationName rel}-{boolJson sameGen}-{boolJson sameAttempt}"
      [("relation", strJson (cursorRelationName rel)),
       ("sameGeneration", boolJson sameGen),
       ("sameAttempt", boolJson sameAttempt)]
      (strJson (attachOutcomeName (attachCursor rel sameGen sameAttempt)))

example : attachVectors.length = exhaustiveCard (CursorRelation × Bool × Bool) :=
  exhaustiveVectors_length _

def grantVectors : List String :=
  exhaustiveVectors (α := GrantState × GrantAction × Bool) fun (st, act, valid) =>
    vec "grant" s!"{grantStateName st}-{grantActionName act}-{boolJson valid}"
      [("state", strJson (grantStateName st)),
       ("action", strJson (grantActionName act)),
       ("bindingsValid", boolJson valid)]
      (strJson (grantOutcomeName (stepGrant st act valid)))

example : grantVectors.length = exhaustiveCard (GrantState × GrantAction × Bool) :=
  exhaustiveVectors_length _

def capabilityVectors : List String :=
  exhaustiveVectors (α := Availability × Verification × RequestedAction × Bool)
    fun (avail, ver, act, ctx) =>
      vec "capability"
        s!"{availabilityName avail}-{verificationName ver}-{requestedActionName act}-{boolJson ctx}"
        [("availability", strJson (availabilityName avail)),
         ("verification", strJson (verificationName ver)),
         ("action", strJson (requestedActionName act)),
         ("contextKnown", boolJson ctx)]
        (strJson (degradationOutcomeName (evaluateCapability avail ver act ctx)))

example : capabilityVectors.length =
    exhaustiveCard (Availability × Verification × RequestedAction × Bool) :=
  exhaustiveVectors_length _

def checkpointVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool × Bool × Bool × Bool × Bool)
    fun (tb, np, ni, fr, sg, fw, ul) =>
      let suffix := String.intercalate "-" ([tb, np, ni, fr, sg, fw, ul].map boolJson)
      vec "checkpoint" suffix
        [("toolsBalanced", boolJson tb),
         ("noPendingApproval", boolJson np),
         ("noActiveIssuing", boolJson ni),
         ("freshState", boolJson fr),
         ("sufficientGain", boolJson sg),
         ("fitsWindow", boolJson fw),
         ("underLoopLimit", boolJson ul)]
        (strJson (checkpointVerdictName (evaluateCheckpoint tb np ni fr sg fw ul)))

example : checkpointVectors.length =
    exhaustiveCard (Bool × Bool × Bool × Bool × Bool × Bool × Bool) :=
  exhaustiveVectors_length _

def contractProjectionVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool × Bool × Bool × Bool)
    fun (hc, uw, ud, gv, eg, sc) =>
      let suffix := String.intercalate "-" ([hc, uw, ud, gv, eg, sc].map boolJson)
      vec "contractProjection" suffix
        [("hasActiveContract", boolJson hc),
         ("hasUnverifiedWrites", boolJson uw),
         ("hasUnresolvedDefects", boolJson ud),
         ("grantValid", boolJson gv),
         ("egressAllowed", boolJson eg),
         ("summarizerClaimedPass", boolJson sc)]
        (strJson (contractProjectionVerdictName (evaluateContractProjection hc uw ud gv eg sc)))

example : contractProjectionVectors.length =
    exhaustiveCard (Bool × Bool × Bool × Bool × Bool × Bool) :=
  exhaustiveVectors_length _

def effectiveVerifyVectors : List String :=
  exhaustiveVectors (α := Bool × Bool)
    fun (hv, sc) =>
      vec "effectiveVerify" s!"{boolJson hv}-{boolJson sc}"
        [("hostVerified", boolJson hv),
         ("summarizerClaimedPass", boolJson sc)]
        (boolJson (effectiveVerifyPass hv sc))

example : effectiveVerifyVectors.length =
    exhaustiveCard (Bool × Bool) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "harness-protocol-vectors.json"
    vectors := turnEventVectors ++ resourceVectors ++ attachVectors ++
      grantVectors ++ capabilityVectors ++ checkpointVectors ++
      contractProjectionVectors ++ effectiveVerifyVectors }

end Formal.HarnessProtocol
