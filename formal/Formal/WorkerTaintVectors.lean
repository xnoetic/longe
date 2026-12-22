import Formal.WorkerTaint
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
Worker R-7, R-3, R-12, D-90 Q3/Q4 高敏水位与按源重判出域模型向量清单
(`worker-taint-vectors.json`)。
覆盖 `classify_tool`、`session_ingest`、`turn_start`、`memory_filter`、`alias_level`、`egress`、`cold_review`。
-/
namespace Formal.WorkerTaint

instance : FiniteDomain SensLevel where
  all := [.l0Public, .l1Internal, .l2Confidential, .l3Secret]
  complete := by intro l; cases l <;> simp

def levelName : SensLevel → String
  | .l0Public => "l0_public"
  | .l1Internal => "l1_internal"
  | .l2Confidential => "l2_confidential"
  | .l3Secret => "l3_secret"

def optLevelName : Option SensLevel → String
  | none => "none"
  | some l => levelName l

def optLevelJson : Option SensLevel → String :=
  optJson (fun l => strJson (levelName l))

def classifyToolVectors : List String :=
  exhaustiveVectors (α := SensLevel × Option SensLevel × Bool) fun (defLvl, rtTag, valid) =>
    vec "classify_tool"
      (String.intercalate "-" [levelName defLvl, optLevelName rtTag, boolJson valid])
      [("declaredDefault", strJson (levelName defLvl)),
       ("runtimeTag", optLevelJson rtTag),
       ("tagValid", boolJson valid)]
      (strJson (levelName (classifyToolOutput defLvl rtTag valid)))

example : classifyToolVectors.length = exhaustiveCard (SensLevel × Option SensLevel × Bool) :=
  exhaustiveVectors_length _

def sessionIngestVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel) fun (cur, inc) =>
    vec "session_ingest"
      (levelName cur ++ "-" ++ levelName inc)
      [("currentLevel", strJson (levelName cur)),
       ("incomingLevel", strJson (levelName inc))]
      (strJson (levelName (sessionIngest cur inc)))

example : sessionIngestVectors.length = exhaustiveCard (SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def turnStartVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel × SensLevel) fun (sess, mem, att) =>
    vec "turn_start"
      (String.intercalate "-" [levelName sess, levelName mem, levelName att])
      [("sessionLevel", strJson (levelName sess)),
       ("maxInjectedMemoryLevel", strJson (levelName mem)),
       ("maxAttachmentLevel", strJson (levelName att))]
      (strJson (levelName (turnStartLevel sess mem att)))

example : turnStartVectors.length = exhaustiveCard (SensLevel × SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def memoryFilterVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel) fun (mem, target) =>
    vec "memory_filter"
      (levelName mem ++ "-" ++ levelName target)
      [("memLevel", strJson (levelName mem)),
       ("targetModelMaxLevel", strJson (levelName target))]
      (boolJson (memoryInjectable mem target))

example : memoryFilterVectors.length = exhaustiveCard (SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def aliasEmptyAndSingleVectors : List String :=
  let emptyVec :=
    vec "alias_level" "empty"
      [("sourceLevels", listJson (fun l => strJson (levelName l)) [])]
      (optLevelJson (aliasEffectiveLevel []))
  let singleVecs :=
    exhaustiveVectors (α := SensLevel) fun l =>
      vec "alias_level" ("single-" ++ levelName l)
        [("sourceLevels", listJson (fun x => strJson (levelName x)) [l])]
        (optLevelJson (aliasEffectiveLevel [l]))
  emptyVec :: singleVecs

def aliasPairVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel) fun (a, b) =>
    vec "alias_level" ("pair-" ++ levelName a ++ "-" ++ levelName b)
      [("sourceLevels", listJson (fun x => strJson (levelName x)) [a, b])]
      (optLevelJson (aliasEffectiveLevel [a, b]))

example : aliasPairVectors.length = exhaustiveCard (SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def aliasMultiSamples : List (String × List SensLevel) :=
  [ ("tri-l3-l2-l1", [.l3Secret, .l2Confidential, .l1Internal]),
    ("tri-l3-l2-l0", [.l3Secret, .l2Confidential, .l0Public]),
    ("tri-l0-l3-l3", [.l0Public, .l3Secret, .l3Secret]),
    ("tri-l3-l0-l3", [.l3Secret, .l0Public, .l3Secret]),
    ("tri-l3-l3-l0", [.l3Secret, .l3Secret, .l0Public]),
    ("tri-l3-l3-l3", [.l3Secret, .l3Secret, .l3Secret]),
    ("tri-l2-l2-l2", [.l2Confidential, .l2Confidential, .l2Confidential]),
    ("tri-l1-l2-l3", [.l1Internal, .l2Confidential, .l3Secret]),
    ("tri-l2-l1-l3", [.l2Confidential, .l1Internal, .l3Secret]),
    ("tri-l2-l3-l1", [.l2Confidential, .l3Secret, .l1Internal]),
    ("tri-l3-l2-l2", [.l3Secret, .l2Confidential, .l2Confidential]),
    ("tri-l1-l1-l0", [.l1Internal, .l1Internal, .l0Public]),
    ("quad-asc", [.l0Public, .l1Internal, .l2Confidential, .l3Secret]),
    ("quad-desc", [.l3Secret, .l2Confidential, .l1Internal, .l0Public]),
    ("quad-high-only", [.l3Secret, .l2Confidential, .l3Secret, .l2Confidential]),
    ("quad-internal-min", [.l3Secret, .l2Confidential, .l1Internal, .l2Confidential]) ]

def aliasMultiVectors : List String :=
  aliasMultiSamples.map fun (name, ls) =>
    vec "alias_level" name
      [("sourceLevels", listJson (fun x => strJson (levelName x)) ls)]
      (optLevelJson (aliasEffectiveLevel ls))

def egressVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel × Bool) fun (turnLvl, srcMax, isExt) =>
    vec "egress"
      (String.intercalate "-" [levelName turnLvl, levelName srcMax, boolJson isExt])
      [("turnLevel", strJson (levelName turnLvl)),
       ("actualSourceMaxLevel", strJson (levelName srcMax)),
       ("isExternalPersonalMcp", boolJson isExt)]
      (boolJson (canEgress turnLvl srcMax isExt))

example : egressVectors.length = exhaustiveCard (SensLevel × SensLevel × Bool) :=
  exhaustiveVectors_length _

def coldReviewVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel) fun (sess, revMax) =>
    vec "cold_review"
      (levelName sess ++ "-" ++ levelName revMax)
      [("sessionLevel", strJson (levelName sess)),
       ("reviewModelMaxLevel", strJson (levelName revMax))]
      (boolJson (canColdReview sess revMax))

example : coldReviewVectors.length = exhaustiveCard (SensLevel × SensLevel) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "worker-taint-vectors.json"
    vectors := classifyToolVectors ++ sessionIngestVectors ++ turnStartVectors ++
      memoryFilterVectors ++ aliasEmptyAndSingleVectors ++ aliasPairVectors ++
      aliasMultiVectors ++ egressVectors ++ coldReviewVectors }

end Formal.WorkerTaint
