import Formal.MemoryDelivery
import Formal.WorkerTaintVectors

namespace Formal.MemoryDelivery

open Formal.WorkerTaint

instance : FiniteDomain Outcome where
  all := [.notSent, .refused, .uncertain, .received]
  complete := by intro o; cases o <;> simp

def outcomeName : Outcome → String
  | .notSent => "NotSent"
  | .refused => "Refused"
  | .uncertain => "Uncertain"
  | .received => "Received"

def deliveryVectors : List String :=
  exhaustiveVectors (α := SensLevel × SensLevel × Outcome) fun (prior, projected, result) =>
    vec "resolve_level" (String.intercalate "-" [levelName prior, levelName projected, outcomeName result])
      [("prior", natJson prior.rank), ("projected", natJson projected.rank),
       ("outcome", strJson (outcomeName result))]
      (natJson (resolveLevel prior projected result).rank)

example : deliveryVectors.length = exhaustiveCard (SensLevel × SensLevel × Outcome) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "memory-delivery-vectors.json", vectors := deliveryVectors }

end Formal.MemoryDelivery
