import Formal.ResourceGrant
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.ResourceGrant

instance : FiniteDomain GrantStatus where
  all := [.pending, .approved, .consumed, .revoked, .expired, .rejected]
  complete := by intro s; cases s <;> simp

def statusName : GrantStatus → String
  | .pending => "pending"
  | .approved => "approved"
  | .consumed => "consumed"
  | .revoked => "revoked"
  | .expired => "expired"
  | .rejected => "rejected"

def verdictName : ReadVerdict → String
  | .allowConsume => "allow_consume"
  | .denyWrite => "deny_write"
  | .denyCrossResource => "deny_cross_resource"
  | .denyCrossExecutor => "deny_cross_executor"
  | .denyBinding => "deny_binding"
  | .denyState => "deny_state"

def bindingsVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) fun
    (((ss, ai), (ag, ri)), ((ra, ex), (wu, sv))) =>
      vec "bindingsMatch"
        (String.intercalate "-" ([ss, ai, ag, ri, ra, ex, wu, sv].map boolJson))
        [("sameSession", boolJson ss), ("sameAppIdentity", boolJson ai),
         ("sameAppGeneration", boolJson ag), ("sameResourceId", boolJson ri),
         ("isReadAction", boolJson ra), ("sameExecutor", boolJson ex),
         ("wiringUsable", boolJson wu), ("snapshotValid", boolJson sv)]
        (boolJson (bindingsMatch ss ai ag ri ra ex wu sv))

example : bindingsVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def authorizeVectors : List String :=
  exhaustiveVectors (α := (GrantStatus × Bool) × (Bool × (Bool × Bool))) fun
    ((s, bk), (ra, (ri, ex))) =>
      vec "authorizeRead"
        (String.intercalate "-" [statusName s, boolJson bk, boolJson ra, boolJson ri, boolJson ex])
        [("state", strJson (statusName s)), ("bindingsOk", boolJson bk),
         ("isReadAction", boolJson ra), ("sameResourceId", boolJson ri),
         ("sameExecutor", boolJson ex)]
        (strJson (verdictName (authorizeRead s bk ra ri ex)))

example : authorizeVectors.length = exhaustiveCard ((GrantStatus × Bool) × (Bool × (Bool × Bool))) :=
  exhaustiveVectors_length _

def deliverVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × ((Bool × Bool) × (Bool × Bool))) fun
    ((rv, wu), ((ss, ai), (ag, ri))) =>
      vec "deliverResult"
        (String.intercalate "-" ([rv, wu, ss, ai, ag, ri].map boolJson))
        [("revoked", boolJson rv), ("wiringUsable", boolJson wu),
         ("sameSession", boolJson ss), ("sameAppIdentity", boolJson ai),
         ("sameAppGeneration", boolJson ag), ("sameResourceId", boolJson ri)]
        (boolJson (deliverResult rv wu ss ai ag ri))

example : deliverVectors.length = exhaustiveCard ((Bool × Bool) × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def exposeVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool)) fun
    ((gr, ri), (rv, ag)) =>
      vec "exposeContainer"
        (String.intercalate "-" ([gr, ri, rv, ag].map boolJson))
        [("granted", boolJson gr), ("sameResourceId", boolJson ri),
         ("revoked", boolJson rv), ("sameAppGeneration", boolJson ag)]
        (boolJson (exposeContainer gr ri rv ag))

example : exposeVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "resource-grant-vectors.json"
    vectors := bindingsVectors ++ authorizeVectors ++ deliverVectors ++ exposeVectors }

end Formal.ResourceGrant
