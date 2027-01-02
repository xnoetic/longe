import Formal.LiupeiGate
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.LiupeiGate

instance : FiniteDomain Gauge where
  all := [.notMeasured, .pass, .newFail, .noResult]
  complete := by intro g; cases g <;> simp

instance : FiniteDomain Review where
  all := [.notReviewed, .reviewed, .unavailable]
  complete := by intro r; cases r <;> simp

instance : FiniteDomain GaugeClass where
  all := [.notMeasured, .newFail, .other]
  complete := by intro g; cases g <;> simp

def gaugeName : Gauge → String
  | .notMeasured => "not_measured"
  | .pass => "pass"
  | .newFail => "new_fail"
  | .noResult => "no_result"

def reviewName : Review → String
  | .notReviewed => "not_reviewed"
  | .reviewed => "reviewed"
  | .unavailable => "unavailable"

def className : GaugeClass → String
  | .notMeasured => "not_measured"
  | .newFail => "new_fail"
  | .other => "other"

def moveName : Move → String
  | .answer => "answer"
  | .deliverStuck => "deliver_stuck"
  | .setYardstick => "set_yardstick"
  | .fixFinding => "fix_finding"
  | .measureQuick => "measure_quick"
  | .fixQuick => "fix_quick"
  | .review => "review"
  | .measureFull => "measure_full"
  | .fixFull => "fix_full"
  | .deliverDone => "deliver_done"
  | .deliverMissing => "deliver_missing"

def decideVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool)) × (GaugeClass × GaugeClass))
    fun (((c, i), (a, st)), ((y, o), (w, m)), (q, f)) =>
      vec "decide"
        (String.intercalate "-" ([c, i, a, st, y, o, w, m].map boolJson ++ [className q, className f]))
        [("changed", boolJson c), ("irreversible", boolJson i), ("answerOnly", boolJson a),
         ("stuck", boolJson st), ("hasYardstick", boolJson y), ("openHeavy", boolJson o),
         ("needsReview", boolJson w), ("allMet", boolJson m),
         ("quick", strJson (className q)), ("full", strJson (className f))]
        (strJson (moveName (decide c i a st y o w m q f)))

example : decideVectors.length =
    exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool)) × (GaugeClass × GaugeClass)) :=
  exhaustiveVectors_length _

def allMetVectors : List String :=
  exhaustiveVectors (α := (Gauge × Gauge) × (Review × (Bool × (Bool × Bool)))) fun ((q, f), (r, (o, (d, l)))) =>
    vec "allMet"
      (String.intercalate "-" [gaugeName q, gaugeName f, reviewName r, boolJson o, boolJson d, boolJson l])
      [("quick", strJson (gaugeName q)), ("full", strJson (gaugeName f)), ("review", strJson (reviewName r)),
       ("openHeavy", boolJson o), ("disputed", boolJson d), ("mustLook", boolJson l)]
      (boolJson (allMet q f r o d l))

example : allMetVectors.length = exhaustiveCard ((Gauge × Gauge) × (Review × (Bool × (Bool × Bool)))) :=
  exhaustiveVectors_length _

def classVectors : List String :=
  exhaustiveVectors (α := Gauge) fun g =>
    vec "gaugeClass" (gaugeName g) [("gauge", strJson (gaugeName g))] (strJson (className (gaugeClass g)))

def rounds : List Nat := [0, 1, 2, 3, 4]

def needsReviewVectors : List String :=
  (FiniteDomain.all (α := Review)).flatMap fun r => rounds.map fun n =>
    vec "needsReview" s!"{reviewName r}-{n}" [("review", strJson (reviewName r)), ("rounds", natJson n)]
      (boolJson (needsReview r n))

def afterChangeVectors : List String :=
  exhaustiveVectors (α := Bool × ((Gauge × Gauge) × Review)) fun (rb, ((q, f), r)) =>
    let (q', f', r') := afterChange rb q f r
    vec "afterChange"
      (String.intercalate "-" [boolJson rb, gaugeName q, gaugeName f, reviewName r])
      [("rebaseOnly", boolJson rb), ("quick", strJson (gaugeName q)), ("full", strJson (gaugeName f)),
       ("review", strJson (reviewName r))]
      (strJson (gaugeName q' ++ "/" ++ gaugeName f' ++ "/" ++ reviewName r'))

def acceptVectors : List String :=
  exhaustiveVectors (α := Bool × (Bool × Bool)) fun (u, (k, c)) =>
    vec "acceptYardstick" (String.intercalate "-" [boolJson u, boolJson k, boolJson c])
      [("userAction", boolJson u), ("keepsAll", boolJson k), ("allClean", boolJson c)]
      (boolJson (acceptYardstick u k c))

def nextRoundVectors : List String :=
  rounds.map fun n => vec "nextRound" s!"{n}" [("rounds", natJson n)] (natJson (nextRound n))

def repeatVectors : List String :=
  rounds.flatMap fun n => (FiniteDomain.all (α := Bool × Bool)).map fun (same, rebutted) =>
    vec "repeatStuck" s!"{n}-{boolJson same}-{boolJson rebutted}"
      [("round", natJson n), ("sameHeavyStillThere", boolJson same), ("rebutted", boolJson rebutted)]
      (boolJson (repeatStuck n same rebutted))

def decideQuietVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool)) × (GaugeClass × GaugeClass))
    fun (((ag, c), (i, a)), ((st, y), (w, m)), (q, f)) =>
      vec "decideQuiet"
        (String.intercalate "-" ([ag, c, i, a, st, y, w, m].map boolJson ++ [className q, className f]))
        [("alwaysReviewGreen", boolJson ag), ("changed", boolJson c), ("irreversible", boolJson i),
         ("answerOnly", boolJson a), ("stuck", boolJson st), ("hasYardstick", boolJson y),
         ("needsReview", boolJson w), ("allMet", boolJson m),
         ("quick", strJson (className q)), ("full", strJson (className f))]
        (strJson (moveName (decideQuiet ag c i a st y w m q f)))

example : decideQuietVectors.length =
    exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool)) × (GaugeClass × GaugeClass)) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "liupei-gate-vectors.json"
    vectors := decideVectors ++ decideQuietVectors ++ allMetVectors ++ classVectors ++ needsReviewVectors ++
      afterChangeVectors ++ acceptVectors ++ nextRoundVectors ++ repeatVectors }

end Formal.LiupeiGate
