import Formal.MemorySelection
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.MemorySelection

instance : FiniteDomain Category where
  all := [.preference, .context, .lesson, .status]
  complete := by intro c; cases c <;> simp

def categoryName : Category → String
  | .preference => "Preference"
  | .context => "Context"
  | .lesson => "Lesson"
  | .status => "Status"

def dedupVectors : List String :=
  exhaustiveVectors (α := Category × Category × Bool) fun (a, b, same) =>
    let other := if same then "report" else "other"
    vec "dedup" (String.intercalate "-" [categoryName a, categoryName b, boolJson same])
      [("a", strJson (categoryName a)), ("b", strJson (categoryName b)), ("other", strJson other)]
      (boolJson (decide (dedupKey a "report" = dedupKey b other)))

def pinVectors : List String :=
  [["m"], ["a", "m", "z"], ["a", "z"], []].map fun ids =>
    vec "pin" ("seen-" ++ String.intercalate "-" ids)
      [("seen", listJson strJson ids)] (boolJson (appendPin ids "m"))

def summaryVectors : List String :=
  [none, some 4, some 5, some 6].map fun boundary =>
    vec "summary" ("boundary-" ++ optJson natJson boundary)
      [("seq", natJson 5), ("boundary", optJson natJson boundary)]
      (boolJson (postSummary 5 boundary))

def vectorFile : VectorFile :=
  { fileName := "memory-selection-vectors.json", vectors := dedupVectors ++ pinVectors ++ summaryVectors }

end Formal.MemorySelection
