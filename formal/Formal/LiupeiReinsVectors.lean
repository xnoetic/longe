import Formal.LiupeiReins
import Formal.VectorKit

namespace Formal.LiupeiReins

def bits : List Bool := [false, true]

def bit (b : Bool) : String := if b then "1" else "0"

def bitString (bs : List Bool) : String := String.join (bs.map bit)

/-- 所有 `n` 位布尔组合，按二进制递增。 -/
def boolCombos : Nat → List (List Bool)
  | 0 => [[]]
  | n + 1 => (boolCombos n).flatMap fun rest => bits.map fun b => rest ++ [b]

def triageName : Triage → String
  | .nonEntry => "nonEntry"
  | .fixture => "fixture"
  | .ordinary => "ordinary"
  | .loading => "loading"

def triageCases : List (String × Triage) :=
  [("nonEntry", .nonEntry), ("fixture", .fixture), ("ordinary", .ordinary), ("loading", .loading)]

def toolCases : List (String × Tool) :=
  [("findFiles", .findFiles), ("searchText", .searchText), ("readFile", .readFile),
   ("readMaterial", .readMaterial), ("runHarness", .runHarness),
   ("stageSnapshot", .stageSnapshot), ("updateTodos", .updateTodos), ("askUser", .askUser),
   ("proposeEdit", .proposeEdit),
   ("runCommand", .runCommand), ("writeFile", .writeFile), ("editFile", .editFile),
   ("unclassified", .unclassified)]

def cellName : Cell → String
  | .look => "look"
  | .wait => "wait"
  | .report => "report"
  | .ask => "ask"
  | .trial => "trial"
  | .land => "land"
  | .irreversible => "irreversible"
  | .forbidden => "forbidden"

def cellCases : List (String × Cell) :=
  [("look", .look), ("wait", .wait), ("report", .report), ("ask", .ask), ("trial", .trial),
   ("land", .land), ("irreversible", .irreversible), ("forbidden", .forbidden)]

/-- 读数写成六位：时、位、人、势、变、验，1 为放。 -/
def reinsString (r : Reins) : String :=
  bitString [r.time, r.position, r.human, r.momentum, r.change, r.verify]

def reinsOf : List Bool → Reins
  | [t, p, h, m, c, v] => { time := t, position := p, human := h, momentum := m, change := c, verify := v }
  | _ => { time := false, position := false, human := false, momentum := false, change := false, verify := false }

def covenantName : Covenant → String
  | .none => "none"
  | .drafted => "drafted"
  | .returned => "returned"
  | .locked => "locked"

def covenantCases : List (String × Covenant) :=
  [("none", .none), ("drafted", .drafted), ("returned", .returned), ("locked", .locked)]

def covenantEventCases : List (String × CovenantEvent) :=
  [("stageDraft", .stageDraft), ("accept", .accept), ("returnWithComments", .returnWithComments),
   ("userAmend", .userAmend)]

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

def entryKindCases : List (String × EntryKind) :=
  [("quote", .quote), ("receipt", .receipt), ("userAnswer", .userAnswer),
   ("relation", .relation), ("modelClaim", .modelClaim)]

def badgeName : Badge → String
  | .published => "published"
  | .stopped => "stopped"
  | .copyChecked => "copyChecked"
  | .draft => "draft"
  | .pending => "pending"

def optOrigin : Option Nat → String
  | none => "-"
  | some n => toString n

/-- 不超过三条依据，原件取自 {无, 0, 1}。 -/
def originLists : List (List (Option Nat)) :=
  let alphabet : List (Option Nat) := [none, some 0, some 1]
  let rec go : Nat → List (List (Option Nat))
    | 0 => [[]]
    | n + 1 => [[]] ++ (go n).flatMap fun rest => alphabet.map fun a => a :: rest
  dedupLists (go 3)
where
  dedupLists (xs : List (List (Option Nat))) : List (List (Option Nat)) :=
    xs.foldl (fun acc x => if acc.contains x then acc else acc ++ [x]) []

def triageVectors : List String :=
  bits.flatMap fun n => bits.flatMap fun s => bits.map fun d =>
    vec "triage" (bitString [n, s, d])
      [("nonEntryTopic", boolJson n), ("sealedTable", boolJson s), ("decided", boolJson d)]
      (strJson (triageName (triage n s d)))

def kernelMayRunVectors : List String :=
  triageCases.flatMap fun (tName, t) => bits.map fun l =>
    vec "kernelMayRun" (tName ++ "-" ++ bit l)
      [("triage", strJson tName), ("covenantLocked", boolJson l)]
      (boolJson (kernelMayRun t l))

def cellOfVectors : List String :=
  toolCases.flatMap fun (tName, t) => bits.map fun tic =>
    vec "cellOf" (tName ++ "-" ++ bit tic)
      [("tool", strJson tName), ("targetInCovenant", boolJson tic)]
      (optJson (fun c => strJson (cellName c)) (cellOf t tic))

/-- 试与落两格对六条读数穷举；其余各格只取全放与全收两头，它们本不看缰绳。 -/
def cellOpenVectors : List String :=
  cellCases.flatMap fun (cName, c) =>
    let reinsSet := if c == .trial || c == .land then boolCombos 6 else
      [[false, false, false, false, false, false], [true, true, true, true, true, true]]
    reinsSet.flatMap fun rs => bits.flatMap fun lr => bits.map fun b =>
      let r := reinsOf rs
      vec "cellOpen" (cName ++ "-" ++ reinsString r ++ "-" ++ bit lr ++ bit b)
        [("cell", strJson cName), ("reins", strJson (reinsString r)),
         ("lookReady", boolJson lr), ("budgetOk", boolJson b)]
        (boolJson (cellOpen c r lr b))

def offeredVectors : List String :=
  toolCases.flatMap fun (tName, t) => bits.flatMap fun tic =>
    [[false, false, false, false, false, false], [true, true, true, true, true, true],
     [true, true, true, true, true, false]].flatMap fun rs => bits.flatMap fun lr => bits.map fun b =>
      let r := reinsOf rs
      vec "offered" (tName ++ "-" ++ bit tic ++ "-" ++ reinsString r ++ "-" ++ bit lr ++ bit b)
        [("tool", strJson tName), ("targetInCovenant", boolJson tic), ("reins", strJson (reinsString r)),
         ("lookReady", boolJson lr), ("budgetOk", boolJson b)]
        (boolJson (offered t tic r lr b))

def caseStateOf (bs : List Bool) : CaseState :=
  let g (i : Nat) : Bool := bs.getD i false
  { crossSectionStale := g 0, covenantLocked := g 1, verifiedCandidate := g 2,
    budgetForOneVerification := g 3, planMode := g 4, writableTargetLocked := g 5,
    rollbackIssued := g 6, cardPending := g 7, questionPending := g 8, awaitingApproval := g 9,
    kernelAbstained := g 10, legislationHold := g 11, explanationsUnseparated := g 12,
    unknownOutcome := g 13, reframeExhausted := g 14 }

def caseFieldNames : List String :=
  ["crossSectionStale", "covenantLocked", "verifiedCandidate", "budgetForOneVerification",
   "planMode", "writableTargetLocked", "rollbackIssued", "cardPending", "questionPending",
   "awaitingApproval", "kernelAbstained", "legislationHold", "explanationsUnseparated",
   "unknownOutcome", "reframeExhausted"]

/-- 每条缰绳在它自己的输入上穷举，其余输入取全假与全真两头。 -/
def readGroups : List (String × List Nat) :=
  [("time", [0, 1, 2, 3]), ("position", [4, 5, 6]), ("human", [7, 8, 9]),
   ("momentum", [1, 10, 11, 12]), ("change", [13, 14]), ("verify", [2])]

def readVectors : List String :=
  readGroups.flatMap fun (gName, idxs) =>
    bits.flatMap fun rest =>
      (boolCombos idxs.length).map fun combo =>
        let bs := (List.range 15).map fun i =>
          match idxs.idxOf? i with
          | some k => combo.getD k false
          | none => rest
        vec "read" (gName ++ "-" ++ bit rest ++ "-" ++ bitString combo)
          (caseFieldNames.zipWith (fun name b => (name, boolJson b)) bs)
          (strJson (reinsString (readReins (caseStateOf bs))))

def covenantStepVectors : List String :=
  covenantCases.flatMap fun (cName, c) => covenantEventCases.map fun (eName, e) =>
    vec "covenantStep" (cName ++ "-" ++ eName)
      [("state", strJson cName), ("event", strJson eName)]
      (optJson (fun s => strJson (covenantName s)) (covenantStep c e))

def passVectors : List String :=
  let vs := [0, 1, 2]
  vs.flatMap fun pc => vs.flatMap fun pt => vs.flatMap fun cc => vs.map fun ct =>
    vec "passStillValid" (s!"{pc}{pt}-{cc}{ct}")
      [("passedCovenant", natJson pc), ("passedTestSet", natJson pt),
       ("currentCovenant", natJson cc), ("currentTestSet", natJson ct)]
      (boolJson (passStillValid ⟨pc, pt⟩ ⟨cc, ct⟩))

def promoteVectors : List String :=
  relationCases.flatMap fun rel => eventCases.map fun (eName, fields, e) =>
    vec "promote" (relationName rel ++ "-" ++ eName)
      ([("relation", strJson (relationName rel))] ++ fields)
      (optJson (fun r => strJson (relationName r)) (promote rel e))

def factZoneVectors : List String :=
  entryKindCases.flatMap fun (kName, k) => bits.map fun a =>
    vec "entersFactZone" (kName ++ "-" ++ bit a)
      [("kind", strJson kName), ("authoritative", boolJson a)]
      (boolJson (entersFactZone k a))

def reserveVectors : List String :=
  (List.range 6).map fun cap =>
    vec "reserve" (toString cap) [("cap", natJson cap)] (natJson (reserve cap))

def probeVectors : List String :=
  (List.range 6).flatMap fun cap => (List.range 6).flatMap fun e => (List.range 4).map fun v =>
    vec "probeAllowed" (s!"{cap}-{e}-{v}")
      [("cap", natJson cap), ("usedExplore", natJson e), ("usedVerify", natJson v)]
      (boolJson (probeAllowed cap e v))

def badgeVectors : List String :=
  (boolCombos 4).map fun bs =>
    let g (i : Nat) : Bool := bs.getD i false
    vec "badge" (bitString bs)
      [("landedReceipt", boolJson (g 0)), ("userStopped", boolJson (g 1)),
       ("verifiedUnlanded", boolJson (g 2)), ("candidateUnverified", boolJson (g 3))]
      (strJson (badgeName (badge (g 0) (g 1) (g 2) (g 3))))

def sourceVectors : List String :=
  originLists.map fun os =>
    vec "independentSources" ("[" ++ String.intercalate "," (os.map optOrigin) ++ "]")
      [("origins", listJson (optJson natJson) os)]
      (natJson (independentSources os))

def currentVectors : List String :=
  [0, 1, 2].flatMap fun a => [0, 1, 2].map fun b =>
    vec "stillCurrent" (s!"{a}-{b}")
      [("readDigest", natJson a), ("nowDigest", natJson b)]
      (boolJson (stillCurrent a b))

def vectorFile : VectorFile :=
  { fileName := "liupei-reins-vectors.json"
    vectors := triageVectors ++ kernelMayRunVectors ++ cellOfVectors ++ cellOpenVectors ++
               offeredVectors ++ readVectors ++ covenantStepVectors ++ passVectors ++
               promoteVectors ++ factZoneVectors ++ reserveVectors ++ probeVectors ++
               badgeVectors ++ sourceVectors ++ currentVectors }

end Formal.LiupeiReins
