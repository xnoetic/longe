import Formal.Liupei
import Formal.VectorKit

namespace Formal.Liupei

def bits : List Bool := [false, true]

def zoneCases : List (String × EvidenceZone) :=
  [("fact", .fact), ("hypothesis", .hypothesis)]

def acceptanceName : EvidenceAcceptance → String
  | .provenFact => "provenFact"
  | .checkRequired => "checkRequired"
  | .rejected => "rejected"

def kernelStatusCases : List (String × KernelStatus) :=
  [("active", .active), ("contrastOnly", .contrastOnly),
   ("unwired", .unwired), ("researchOnly", .researchOnly)]

def routeName : RouteOutcome → String
  | .entered => "entered"
  | .missingSignal => "missingSignal"
  | .unwiredKernel => "unwiredKernel"
  | .researchOnly => "researchOnly"

def remedyName : RemedyClass → String
  | .tiaoHou => "tiaoHou"
  | .bingYao => "bingYao"
  | .fuYi => "fuYi"
  | .tongGuan => "tongGuan"
  | .congShi => "congShi"
  | .holdForEvidence => "holdForEvidence"
  | .outside => "outside"

def pickName : ContrastPick → String
  | .pickA => "pickA"
  | .pickB => "pickB"

def reframeCases : List (String × ReframeState) :=
  [("initial", .initial), ("reframed", .reframed),
   ("exhausted", .exhausted), ("blockedUnknown", .blockedUnknown)]

def reframeName : ReframeState → String
  | .initial => "initial"
  | .reframed => "reframed"
  | .exhausted => "exhausted"
  | .blockedUnknown => "blockedUnknown"

def rollbackName : RollbackState → String
  | .notRequired => "notRequired"
  | .verified => "verified"
  | .unverified => "unverified"

def verdictName : VerificationVerdict → String
  | .rejected => "rejected"
  | .pendingReceipt => "pendingReceipt"
  | .unverified => "unverified"
  | .pendingReview => "pendingReview"
  | .passed => "passed"

def draftGateName : DraftGateDecision → String
  | .readOnly => "readOnly"
  | .allowDraft => "allowDraft"
  | .deniedScope => "deniedScope"
  | .deniedAuthority => "deniedAuthority"
  | .deniedRollbackUnverified => "deniedRollbackUnverified"

def suffix (bs : List Bool) : String :=
  String.intercalate "-" (bs.map boolJson)

def evidenceVectors : List String :=
  zoneCases.flatMap fun (zName, z) =>
    bits.map fun ok =>
      vec "evidence" (zName ++ "-" ++ boolJson ok)
        [("zone", strJson zName), ("ok", boolJson ok)]
        (strJson (acceptanceName (acceptEvidence z ok)))

def routeVectors : List String :=
  kernelStatusCases.flatMap fun (sName, s) =>
    bits.map fun hasTable =>
      vec "route" (sName ++ "-" ++ boolJson hasTable)
        [("status", strJson sName), ("hasTable", boolJson hasTable)]
        (strJson (routeName (routeKernel s hasTable)))

def legislationVectors : List String :=
  bits.flatMap fun unk =>
    bits.flatMap fun env =>
      bits.flatMap fun ovr =>
        bits.flatMap fun tun =>
          bits.flatMap fun dual =>
            bits.map fun eqp =>
              vec "legislation" (suffix [unk, env, ovr, tun, dual, eqp])
                [("criticalUnknown", boolJson unk), ("envDeviated", boolJson env),
                 ("abnormalOverride", boolJson ovr), ("singleTunable", boolJson tun),
                 ("dualConflict", boolJson dual), ("equivalentPath", boolJson eqp)]
                (strJson (remedyName (evaluateLegislation unk env ovr tun dual eqp)))

def contrastTieVectors : List String :=
  bits.flatMap fun same =>
    bits.flatMap fun en =>
      bits.flatMap fun aDual =>
        bits.flatMap fun bDual =>
          bits.flatMap fun gd =>
            bits.map fun sw =>
              vec "contrastTie" (suffix [same, en, aDual, bDual, gd, sw])
                [("sameCostAndPower", boolJson same), ("dualEnabled", boolJson en),
                 ("aDual", boolJson aDual), ("bDual", boolJson bDual),
                 ("groupD", boolJson gd), ("swapBit", boolJson sw)]
                (strJson (pickName (contrastTieBreak same en aDual bDual gd sw)))

def reframeVectors : List String :=
  reframeCases.flatMap fun (sName, s) =>
    bits.flatMap fun ex =>
      bits.flatMap fun alt =>
        bits.flatMap fun bud =>
          bits.map fun unk =>
            vec "reframe" (sName ++ "-" ++ suffix [ex, alt, bud, unk])
              [("state", strJson sName), ("currentExhausted", boolJson ex),
               ("hasAlternate", boolJson alt), ("budgetOk", boolJson bud),
               ("unknownOutcome", boolJson unk)]
              (strJson (((stepReframe s ex alt bud unk).map reframeName).getD "denied"))

def rollbackVectors : List String :=
  bits.flatMap fun req =>
    bits.flatMap fun tm =>
      bits.flatMap fun pc =>
        bits.flatMap fun sr =>
          bits.flatMap fun ir =>
            bits.map fun ra =>
              vec "rollback" (suffix [req, tm, pc, sr, ir, ra])
                [("required", boolJson req), ("targetMatched", boolJson tm),
                 ("protectedChecked", boolJson pc), ("stopReachable", boolJson sr),
                 ("isolationRecorded", boolJson ir), ("reserveAvailable", boolJson ra)]
                (strJson (rollbackName (evaluateRollback req tm pc sr ir ra)))

def verifyVectors : List String :=
  bits.flatMap fun sc =>
    bits.flatMap fun ver =>
      bits.flatMap fun asrt =>
        bits.flatMap fun rb =>
          bits.flatMap fun rec =>
            bits.flatMap fun chk =>
              bits.map fun rev =>
                vec "verify" (suffix [sc, ver, asrt, rb, rec, chk, rev])
                  [("scopeViolated", boolJson sc), ("versionMismatch", boolJson ver),
                   ("assertionFailed", boolJson asrt), ("rollbackUnverified", boolJson rb),
                   ("missingReceipt", boolJson rec), ("checksIncomplete", boolJson chk),
                   ("reviewPending", boolJson rev)]
                  (strJson (verdictName (verifyNameDeedResult sc ver asrt rb rec chk rev)))

def draftGateVectors : List String :=
  bits.flatMap fun w =>
    bits.flatMap fun e =>
      bits.flatMap fun t =>
        bits.flatMap fun r =>
          bits.flatMap fun s =>
            bits.map fun a =>
              vec "draftGate" (suffix [w, e, t, r, s, a])
                [("writeRequested", boolJson w), ("editorEnabled", boolJson e),
                 ("targetAuthorized", boolJson t), ("rollbackVerified", boolJson r),
                 ("scopeViolated", boolJson s), ("kernelAbstained", boolJson a)]
                (strJson (draftGateName (draftGate w e t r s a)))

def vectorFile : VectorFile :=
  { fileName := "liupei-vectors.json"
    vectors := evidenceVectors ++ routeVectors ++ legislationVectors ++ contrastTieVectors ++
               reframeVectors ++ rollbackVectors ++ verifyVectors ++ draftGateVectors }

end Formal.Liupei
