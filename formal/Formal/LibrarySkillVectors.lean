import Formal.LibrarySkill
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.LibrarySkill

def admissionVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool) × Bool) fun
    ((w, r), (d, i), u) =>
      vec "acceptSelection" (String.intercalate "-" ([w, r, d, i, u].map boolJson))
        [("sameWire", boolJson w), ("sameRevision", boolJson r), ("currentDigest", boolJson d),
         ("issued", boolJson i), ("unused", boolJson u)] (boolJson (acceptSelection w r d i u))

def publicationVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool) fun (w, r, l) =>
    vec "publish" (String.intercalate "-" ([w, r, l].map boolJson))
      [("sameWire", boolJson w), ("sameRevision", boolJson r), ("latest", boolJson l)] (boolJson (publish w r l))

example : admissionVectors.length = exhaustiveCard ((Bool × Bool) × (Bool × Bool) × Bool) := exhaustiveVectors_length _
example : publicationVectors.length = exhaustiveCard (Bool × Bool × Bool) := exhaustiveVectors_length _

def referenceVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool) fun (w, d, p) =>
    vec "deliverReference" (String.intercalate "-" ([w, d, p].map boolJson))
      [("sameWire", boolJson w), ("sameDigest", boolJson d), ("permitted", boolJson p)]
      (boolJson (deliverReference w d p))

example : referenceVectors.length = exhaustiveCard (Bool × Bool × Bool) := exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "library-skill-vectors.json", vectors := admissionVectors ++ publicationVectors ++ referenceVectors }

end Formal.LibrarySkill
