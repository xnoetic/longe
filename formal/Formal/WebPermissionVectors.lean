import Formal.WebPermission
import Formal.VectorKit
import Formal.ExhaustiveDomain

namespace Formal.WebPermission

def decisionName : Decision → String
  | .deny => "Deny"
  | .askSession => "AskSession"
  | .askOnce => "AskOnce"
  | .allow => "Allow"

def decisionVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × ((Bool × Bool) × (Bool × Bool))) fun
    ((c, e), ((f, p), (s, g))) =>
      vec "decideWeb" (String.intercalate "-" ([c,e,f,p,s,g].map boolJson))
        [("configured", boolJson c), ("eligible", boolJson e), ("current", boolJson f),
         ("readProject", boolJson p), ("sessionGrant", boolJson s), ("exactGrant", boolJson g)]
        (strJson (decisionName (decideWeb c e f p s g)))

example : decisionVectors.length = exhaustiveCard ((Bool × Bool) × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "web-permission-vectors.json", vectors := decisionVectors }

end Formal.WebPermission
