import Formal.ManuscriptProvenance
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.ManuscriptProvenance

instance : FiniteDomain Provenance where
  all := [.human, .modelEdited, .model]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain DiffDecision where
  all := [.pending, .accepted, .rejected, .voided, .outcomeUnknown]
  complete := by intro x; cases x <;> simp

def provenanceName : Provenance → String
  | .human => "human"
  | .modelEdited => "model_edited"
  | .model => "model"

def decisionName : DiffDecision → String
  | .pending => "pending"
  | .accepted => "accepted"
  | .rejected => "rejected"
  | .voided => "voided"
  | .outcomeUnknown => "outcome_unknown"

def mergeCardVerdictName : MergeCardVerdict → String
  | .mergeIntoExistingCard => "merge_into_existing_card"
  | .createNewCard => "create_new_card"
  | .denySizeLimit => "deny_size_limit"

def mergeVectors : List String :=
  exhaustiveVectors (α := Provenance × Provenance) fun (a, b) =>
    vec "merge"
      (String.intercalate "-" [provenanceName a, provenanceName b])
      [("a", strJson (provenanceName a)), ("b", strJson (provenanceName b))]
      (strJson (provenanceName (merge a b)))

example : mergeVectors.length = exhaustiveCard (Provenance × Provenance) :=
  exhaustiveVectors_length _

def splitVectors : List String :=
  exhaustiveVectors (α := Provenance) fun p =>
    let (l, r) := split p
    vec "split"
      (provenanceName p)
      [("provenance", strJson (provenanceName p))]
      (listJson strJson [provenanceName l, provenanceName r])

example : splitVectors.length = exhaustiveCard Provenance :=
  exhaustiveVectors_length _

def userEditVectors : List String :=
  exhaustiveVectors (α := Provenance × Bool) fun (p, changed) =>
    vec "onUserEdit"
      (String.intercalate "-" [provenanceName p, boolJson changed])
      [("provenance", strJson (provenanceName p)), ("changed", boolJson changed)]
      (strJson (provenanceName (onUserEdit p changed)))

example : userEditVectors.length = exhaustiveCard (Provenance × Bool) :=
  exhaustiveVectors_length _

def userNewVectors : List String :=
  exhaustiveVectors (α := Bool) fun isPaste =>
    vec "onUserNew"
      (boolJson isPaste)
      [("isPaste", boolJson isPaste)]
      (strJson (provenanceName (onUserNew isPaste)))

example : userNewVectors.length = exhaustiveCard Bool :=
  exhaustiveVectors_length _

def userPasteIntoVectors : List String :=
  exhaustiveVectors (α := Provenance × Bool) fun (p, nonEmpty) =>
    vec "onUserPasteInto"
      (String.intercalate "-" [provenanceName p, boolJson nonEmpty])
      [("provenance", strJson (provenanceName p)), ("nonEmpty", boolJson nonEmpty)]
      (strJson (provenanceName (onUserPasteInto p nonEmpty)))

example : userPasteIntoVectors.length = exhaustiveCard (Provenance × Bool) :=
  exhaustiveVectors_length _

def modelInsertVectors : List String :=
  exhaustiveVectors (α := DiffDecision) fun d =>
    vec "onModelInsert"
      (decisionName d)
      [("decision", strJson (decisionName d))]
      (optJson (fun p => strJson (provenanceName p)) (onModelInsert d))

example : modelInsertVectors.length = exhaustiveCard DiffDecision :=
  exhaustiveVectors_length _

def modelEditVectors : List String :=
  exhaustiveVectors (α := (Provenance × DiffDecision) × Bool) fun ((p, d), changed) =>
    let (nextP, mutated) := onModelEdit p d changed
    vec "onModelEdit"
      (String.intercalate "-" [provenanceName p, decisionName d, boolJson changed])
      [("provenance", strJson (provenanceName p)),
       ("decision", strJson (decisionName d)),
       ("changed", boolJson changed)]
      ("{\"provenance\":" ++ strJson (provenanceName nextP) ++ ",\"mutated\":" ++ boolJson mutated ++ "}")

example : modelEditVectors.length = exhaustiveCard ((Provenance × DiffDecision) × Bool) :=
  exhaustiveVectors_length _

def hasModelVectors : List String :=
  exhaustiveVectors (α := Provenance) fun p =>
    vec "hasModelInvolvement"
      (provenanceName p)
      [("provenance", strJson (provenanceName p))]
      (boolJson (hasModelInvolvement p))

example : hasModelVectors.length = exhaustiveCard Provenance :=
  exhaustiveVectors_length _

def mergeVolumeCardVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × (Bool × Bool)) fun
    (((st, sc), (si, ep)), (bd, ws)) =>
      vec "mergeVolumeDiffCard"
        (String.intercalate "-" ([st, sc, si, ep, bd, ws].map boolJson))
        [("sameTurn", boolJson st), ("sameContainer", boolJson sc),
         ("sameItem", boolJson si), ("existingPending", boolJson ep),
         ("baseDigestMatches", boolJson bd), ("mergedWithinSize", boolJson ws)]
        (strJson (mergeCardVerdictName (mergeVolumeDiffCard st sc si ep bd ws)))

example : mergeVolumeCardVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "manuscript-provenance-vectors.json"
    vectors := mergeVectors ++ splitVectors ++ userEditVectors ++ userNewVectors ++
      userPasteIntoVectors ++ modelInsertVectors ++ modelEditVectors ++
      hasModelVectors ++ mergeVolumeCardVectors }

end Formal.ManuscriptProvenance
