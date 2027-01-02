import Formal.LiupeiReins
import Formal.VectorKit

namespace Formal.LiupeiReins

def bits : List Bool := [false, true]

def bit (b : Bool) : String := if b then "1" else "0"

def bitString (bs : List Bool) : String := String.join (bs.map bit)

def triageName : Triage → String
  | .nonEntry => "nonEntry"
  | .fixture => "fixture"
  | .plain => "plain"

def triageCases : List (String × Triage) :=
  [("nonEntry", .nonEntry), ("fixture", .fixture), ("plain", .plain)]

def routeName : Route → String
  | .measured => "measured"
  | .human => "human"
  | .coldRead => "coldRead"

def relationName : Relation → String
  | .hypothesis false => "hypothesis"
  | .hypothesis true => "hypothesisColdReadUsed"
  | .fact r => "fact-" ++ routeName r
  | .refuted => "refuted"

def relationCases : List Relation :=
  [.hypothesis false, .hypothesis true, .fact .measured, .fact .human, .fact .coldRead, .refuted]

def coldAnswerName : ColdAnswer → String
  | .holds => "holds"
  | .fails => "fails"
  | .unclear => "unclear"

def eventCases : List (String × List (String × String) × PromotionEvent) :=
  (bits.flatMap fun f => bits.map fun m =>
    ("measure-" ++ bit f ++ bit m,
     [("event", strJson "measure"), ("expectationFirst", boolJson f), ("hit", boolJson m)],
     PromotionEvent.measure f m)) ++
  (bits.map fun y =>
    ("confirm-" ++ bit y, [("event", strJson "confirm"), ("yes", boolJson y)], PromotionEvent.confirm y)) ++
  (bits.flatMap fun d =>
    [ColdAnswer.holds, ColdAnswer.fails, ColdAnswer.unclear].map fun a =>
      ("coldRead-" ++ bit d ++ "-" ++ coldAnswerName a,
       [("event", strJson "coldRead"), ("byDrafter", boolJson d), ("answer", strJson (coldAnswerName a))],
       PromotionEvent.coldRead d a)) ++
  [("resubmitVerbatim", [("event", strJson "resubmitVerbatim")], PromotionEvent.resubmitVerbatim)]

def triageVectors : List String :=
  bits.flatMap fun n => bits.map fun t =>
    vec "triage" (bitString [n, t])
      [("nonEntryTopic", boolJson n), ("hasTable", boolJson t)]
      (strJson (triageName (triage n t)))

def kernelMayRunVectors : List String :=
  triageCases.map fun (tName, t) =>
    vec "kernelMayRun" tName
      [("triage", strJson tName)]
      (boolJson (kernelMayRun t))

def promoteVectors : List String :=
  relationCases.flatMap fun rel => eventCases.map fun (eName, fields, e) =>
    vec "promote" (relationName rel ++ "-" ++ eName)
      ([("relation", strJson (relationName rel))] ++ fields)
      (optJson (fun r => strJson (relationName r)) (promote rel e))

def vectorFile : VectorFile :=
  { fileName := "liupei-reins-vectors.json"
    vectors := triageVectors ++ kernelMayRunVectors ++ promoteVectors }

end Formal.LiupeiReins
