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

instance : FiniteDomain ReadOp where
  all := [.readContainer, .readItem, .search, .writeAttempt]
  complete := by intro o; cases o <;> simp

def readOpName : ReadOp → String
  | .readContainer => "readContainer"
  | .readItem => "readItem"
  | .search => "search"
  | .writeAttempt => "writeAttempt"

/-- Short label used only in case names. xUnit cuts a displayed string at 50 characters, and two names that agree up
to there would be counted as one case. -/
def readOpTag : ReadOp → String
  | .readContainer => "rc"
  | .readItem => "ri"
  | .search => "s"
  | .writeAttempt => "w"

def rangeVerdictName : RangeVerdict → String
  | .valid => "valid"
  | .invalidNegative => "invalid_negative"
  | .invalidOrder => "invalid_order"
  | .invalidPastEnd => "invalid_past_end"
  | .invalidSurrogateSplit => "invalid_surrogate_split"

def mergeVerdictName : ChunkMergeVerdict → String
  | .allowConcat => "allow_concat"
  | .resetOnDigestChange => "reset_on_digest_change"
  | .denyInvalidRange => "deny_invalid_range"

def probeOutcomeName : ProbeOutcome → String
  | .allow => "allow"
  | .missing => "missing"
  | .providerStopped => "provider_stopped"
  | .denyWrite => "deny_write"
  | .denyCapability => "deny_capability"

def rangeVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool)) fun
    ((sn, eg), (st, bs)) =>
      vec "checkRange"
        (String.intercalate "-" ([sn, eg, st, bs].map boolJson))
        [("startNonNeg", boolJson sn), ("endGeStart", boolJson eg),
         ("startWithinTotal", boolJson st), ("boundarySafe", boolJson bs)]
        (strJson (rangeVerdictName (checkRange sn eg st bs)))

example : rangeVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def mergeVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × Bool) fun
    ((rk, ct), sd) =>
      vec "mergeChunk"
        (String.intercalate "-" ([rk, ct, sd].map boolJson))
        [("rangeOk", boolJson rk), ("contiguous", boolJson ct),
         ("sameWholeDigest", boolJson sd)]
        (strJson (mergeVerdictName (mergeChunk rk ct sd)))

example : mergeVectors.length = exhaustiveCard ((Bool × Bool) × Bool) :=
  exhaustiveVectors_length _

def authorizeOpVectors : List String :=
  exhaustiveVectors (α := (ReadOp × (Bool × Bool)) × ((Bool × Bool) × ((Bool × Bool) × Bool))) fun
    ((op, (ga, wc)), ((sc, se), ((cs, pu), rv))) =>
      vec "authorizeOp"
        (String.intercalate "-" (readOpTag op :: ([ga, wc, sc, se, cs, pu, rv].map boolJson)))
        [("readOp", strJson (readOpName op)), ("grantActive", boolJson ga),
         ("wiringConfirmed", boolJson wc), ("sameContainer", boolJson sc),
         ("sameExecutor", boolJson se), ("capSupported", boolJson cs),
         ("providerUp", boolJson pu), ("remoteVisible", boolJson rv)]
        (strJson (probeOutcomeName (authorizeOp op ga wc sc se cs pu rv)))

example : authorizeOpVectors.length =
    exhaustiveCard ((ReadOp × (Bool × Bool)) × ((Bool × Bool) × ((Bool × Bool) × Bool))) :=
  exhaustiveVectors_length _

def exposeToolVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool)) fun
    ((ga, wc), (se, cd)) =>
      vec "exposeTool"
        (String.intercalate "-" ([ga, wc, se, cd].map boolJson))
        [("grantActive", boolJson ga), ("wiringConfirmed", boolJson wc),
         ("sameExecutor", boolJson se), ("capDeclared", boolJson cd)]
        (boolJson (exposeTool ga wc se cd))

example : exposeToolVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def deliverEgressVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) fun
    (((rv, wc), (ss, ai)), ((ag, ri), (eg, hp))) =>
      vec "deliverEgress"
        (String.intercalate "-" ([rv, wc, ss, ai, ag, ri, eg, hp].map boolJson))
        [("revoked", boolJson rv), ("wiringConfirmed", boolJson wc),
         ("sameSession", boolJson ss), ("sameAppIdentity", boolJson ai),
         ("sameAppGeneration", boolJson ag), ("sameResourceId", boolJson ri),
         ("egressAllowed", boolJson eg), ("hostPointerOnly", boolJson hp)]
        (boolJson (deliverEgress rv wc ss ai ag ri eg hp))

example : deliverEgressVectors.length =
    exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def bTag (b : Bool) : String := if b then "t" else "f"

def exposeBundledVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × ((Bool × Bool) × (Bool × Bool))) fun
    ((ib, wc), ((md, ex), (ni, dt))) =>
      vec "exposeBundledRead"
        (String.join ([ib, wc, md, ex, ni, dt].map bTag))
        [("isBundled", boolJson ib), ("wiringConfirmed", boolJson wc),
         ("modeIsDefault", boolJson md), ("isLongeExecutor", boolJson ex),
         ("notIncognito", boolJson ni), ("dialogueSupportsTools", boolJson dt)]
        (boolJson (exposeBundledRead ib wc md ex ni dt))

example : exposeBundledVectors.length = exhaustiveCard ((Bool × Bool) × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def visibleBundledVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × Bool) fun
    ((cb, s), ma) =>
      vec "visibleBundledContainer"
        (String.join ([cb, s, ma].map bTag))
        [("containerBlocked", boolJson cb), ("isSecret", boolJson s),
         ("modelAllowsSecret", boolJson ma)]
        (boolJson (visibleBundledContainer cb s ma))

example : visibleBundledVectors.length = exhaustiveCard ((Bool × Bool) × Bool) :=
  exhaustiveVectors_length _

def authorizeBundledVectors : List String :=
  exhaustiveVectors (α := (ReadOp × (Bool × Bool)) × (((Bool × Bool) × (Bool × Bool)) × (Bool × Bool))) fun
    ((op, (ib, wc)), (((md, cb), (ex, ni)), (cs, pu))) =>
      vec "authorizeBundledOp"
        (readOpTag op ++ "-" ++ String.join ([ib, wc, md, cb, ex, ni, cs, pu].map bTag))
        [("readOp", strJson (readOpName op)), ("isBundled", boolJson ib),
         ("wiringConfirmed", boolJson wc), ("modeIsDefault", boolJson md),
         ("containerBlocked", boolJson cb), ("isLongeExecutor", boolJson ex),
         ("notIncognito", boolJson ni), ("capSupported", boolJson cs),
         ("providerUp", boolJson pu)]
        (strJson (probeOutcomeName (authorizeBundledOp op ib wc md cb ex ni cs pu)))

example : authorizeBundledVectors.length =
    exhaustiveCard ((ReadOp × (Bool × Bool)) × (((Bool × Bool) × (Bool × Bool)) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def deliverBundledVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) fun
    (((wc, md), (cb, ss)), ((ai, ag), (eg, hp))) =>
      vec "deliverBundledEgress"
        (String.join ([wc, md, cb, ss, ai, ag, eg, hp].map bTag))
        [("wiringConfirmed", boolJson wc), ("modeStillDefault", boolJson md),
         ("containerBlocked", boolJson cb), ("sameSession", boolJson ss),
         ("sameAppIdentity", boolJson ai), ("sameAppGeneration", boolJson ag),
         ("egressAllowed", boolJson eg), ("hostPointerOnly", boolJson hp)]
        (boolJson (deliverBundledEgress wc md cb ss ai ag eg hp))

example : deliverBundledVectors.length =
    exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "resource-grant-vectors.json"
    vectors := bindingsVectors ++ authorizeVectors ++ deliverVectors ++ exposeVectors ++
      rangeVectors ++ mergeVectors ++ authorizeOpVectors ++ exposeToolVectors ++ deliverEgressVectors ++
      exposeBundledVectors ++ visibleBundledVectors ++ authorizeBundledVectors ++ deliverBundledVectors }

end Formal.ResourceGrant
