import Formal.LiupeiGate
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.LiupeiGate

instance : FiniteDomain Freshness where
  all := [.fresh, .stale, .unavailable]
  complete := by intro f; cases f <;> simp

instance : FiniteDomain Gauge where
  all := [.notMeasured, .pass, .newFail, .noResult]
  complete := by intro g; cases g <;> simp

instance : FiniteDomain Review where
  all := [.notReviewed, .reviewed, .unavailable]
  complete := by intro r; cases r <;> simp

instance : FiniteDomain GaugeClass where
  all := [.notMeasured, .newFail, .other]
  complete := by intro g; cases g <;> simp

instance : FiniteDomain OutAction where
  all := [.none, .pending, .ranUnverified, .verified]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain OutClass where
  all := [.none, .pendingBlocked, .pendingReady, .pendingOverride, .ranUnverified, .verified]
  complete := by intro o; cases o <;> simp

instance : FiniteDomain WorkOut where
  all := [.none, .pendingBlocked, .pendingReady]
  complete := by intro o; cases o <;> simp

def freshnessName : Freshness → String
  | .fresh => "fresh"
  | .stale => "stale"
  | .unavailable => "unavailable"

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

def outActionName : OutAction → String
  | .none => "none"
  | .pending => "pending"
  | .ranUnverified => "ran_unverified"
  | .verified => "verified"

def outClassName : OutClass → String
  | .none => "none"
  | .pendingBlocked => "pending_blocked"
  | .pendingReady => "pending_ready"
  | .pendingOverride => "pending_override"
  | .ranUnverified => "ran_unverified"
  | .verified => "verified"

def workOutName : WorkOut → String
  | .none => "none"
  | .pendingBlocked => "pending_blocked"
  | .pendingReady => "pending_ready"

def moveName : Move → String
  | .answer => "answer"
  | .deliverStuck => "deliver_stuck"
  | .reread => "reread"
  | .setYardstick => "set_yardstick"
  | .fixFinding => "fix_finding"
  | .measureQuick => "measure_quick"
  | .fixQuick => "fix_quick"
  | .review => "review"
  | .measureFull => "measure_full"
  | .fixFull => "fix_full"
  | .runIrreversible => "run_irreversible"
  | .verifyIrreversible => "verify_irreversible"
  | .deliverDone => "deliver_done"
  | .deliverMissing => "deliver_missing"

def optMoveName : Option Move → String
  | none => "none"
  | some m => moveName m

def outClassVectors : List String :=
  exhaustiveVectors (α := OutAction × (Bool × (Bool × Bool))) fun (o, (m, (a, ov))) =>
    vec "outClass"
      (String.intercalate "-" [outActionName o, boolJson m, boolJson a, boolJson ov])
      [("out", strJson (outActionName o)), ("allMet", boolJson m),
       ("authorized", boolJson a), ("overrideOnce", boolJson ov)]
      (strJson (outClassName (outClass o m a ov)))

example : outClassVectors.length = exhaustiveCard (OutAction × (Bool × (Bool × Bool))) :=
  exhaustiveVectors_length _

def decideTopVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × (OutClass × Bool))) fun ((c, a), (st, (o, m))) =>
    vec "decideTop"
      (String.intercalate "-" [boolJson c, boolJson a, boolJson st, outClassName o, boolJson m])
      [("changed", boolJson c), ("answerOnly", boolJson a), ("stuck", boolJson st),
       ("out", strJson (outClassName o)), ("allMet", boolJson m)]
      (strJson (optMoveName (decideTop c a st o m)))

example : decideTopVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × (OutClass × Bool))) :=
  exhaustiveVectors_length _

def decideWorkVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × (Bool × Bool))) × (WorkOut × (GaugeClass × GaugeClass)))
    fun (((sl, y), (oh, (w, m))), (o, (q, f))) =>
      vec "decideWork"
        (String.intercalate "-" ([sl, y, oh, w, m].map boolJson ++ [workOutName o, className q, className f]))
        [("stale", boolJson sl), ("hasYardstick", boolJson y), ("openHeavy", boolJson oh),
         ("needsReview", boolJson w), ("allMet", boolJson m), ("out", strJson (workOutName o)),
         ("quick", strJson (className q)), ("full", strJson (className f))]
        (strJson (moveName (decideWork sl y oh w m o q f)))

example : decideWorkVectors.length =
    exhaustiveCard (((Bool × Bool) × (Bool × (Bool × Bool))) × (WorkOut × (GaugeClass × GaugeClass))) :=
  exhaustiveVectors_length _

def decideQuietWorkVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × (WorkOut × (GaugeClass × GaugeClass)))
    fun (((ag, y), (w, m)), (o, (q, f))) =>
      vec "decideQuietWork"
        (String.intercalate "-" ([ag, y, w, m].map boolJson ++ [workOutName o, className q, className f]))
        [("alwaysReviewGreen", boolJson ag), ("hasYardstick", boolJson y),
         ("needsReview", boolJson w), ("allMet", boolJson m), ("out", strJson (workOutName o)),
         ("quick", strJson (className q)), ("full", strJson (className f))]
        (strJson (moveName (decideQuietWork ag y w m o q f)))

example : decideQuietWorkVectors.length =
    exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × (WorkOut × (GaugeClass × GaugeClass))) :=
  exhaustiveVectors_length _

def allMetVectors : List String :=
  exhaustiveVectors (α := Freshness × ((Gauge × Gauge) × (Review × (Bool × (Bool × Bool)))))
    fun (fr, ((q, f), (r, (o, (d, l))))) =>
      vec "allMet"
        (String.intercalate "-" [freshnessName fr, gaugeName q, gaugeName f, reviewName r, boolJson o, boolJson d, boolJson l])
        [("freshness", strJson (freshnessName fr)), ("quick", strJson (gaugeName q)), ("full", strJson (gaugeName f)),
         ("review", strJson (reviewName r)), ("openHeavy", boolJson o), ("disputed", boolJson d), ("mustLook", boolJson l)]
        (boolJson (allMet fr q f r o d l))

example : allMetVectors.length =
    exhaustiveCard (Freshness × ((Gauge × Gauge) × (Review × (Bool × (Bool × Bool))))) :=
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
  exhaustiveVectors (α := (Bool × Bool) × ((Gauge × Gauge) × (Review × Bool))) fun ((rb, ir), ((q, f), (r, ov))) =>
    let (q', f', r', ov') := afterChange rb ir q f r ov
    vec "afterChange"
      (String.intercalate "-" [boolJson rb, boolJson ir, gaugeName q, gaugeName f, reviewName r, boolJson ov])
      [("rebaseOnly", boolJson rb), ("fromIrreversible", boolJson ir),
       ("quick", strJson (gaugeName q)), ("full", strJson (gaugeName f)),
       ("review", strJson (reviewName r)), ("overrideOnce", boolJson ov)]
      (strJson (gaugeName q' ++ "/" ++ gaugeName f' ++ "/" ++ reviewName r' ++ "/" ++ boolJson ov'))

example : afterChangeVectors.length =
    exhaustiveCard ((Bool × Bool) × ((Gauge × Gauge) × (Review × Bool))) :=
  exhaustiveVectors_length _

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

def vectorFile : VectorFile :=
  { fileName := "liupei-gate-vectors.json"
    vectors := outClassVectors ++ decideTopVectors ++ decideWorkVectors ++ decideQuietWorkVectors ++
      allMetVectors ++ classVectors ++ needsReviewVectors ++ afterChangeVectors ++
      acceptVectors ++ nextRoundVectors ++ repeatVectors }

end Formal.LiupeiGate
