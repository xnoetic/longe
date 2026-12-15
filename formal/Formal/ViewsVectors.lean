import Formal.Views
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.Views

instance : FiniteDomain ViewPhase where
  all := [.pending, .active, .closed, .revoked]
  complete := by intro p; cases p <;> simp

instance : FiniteDomain ViewAction where
  all := [.attach, .close, .revoke, .deliver]
  complete := by intro a; cases a <;> simp

def phaseName : ViewPhase → String
  | .pending => "pending"
  | .active  => "active"
  | .closed  => "closed"
  | .revoked => "revoked"

def actionName : ViewAction → String
  | .attach  => "attach"
  | .close   => "close"
  | .revoke  => "revoke"
  | .deliver => "deliver"

def outcomeName : ViewOutcome → String
  | .accepted          => "accepted"
  | .alreadyActive     => "alreadyActive"
  | .deniedNotAttached => "deniedNotAttached"
  | .deniedClosed      => "deniedClosed"
  | .deniedRevoked     => "deniedRevoked"
  | .staleRevoked      => "staleRevoked"

def stepVectors : List String :=
  exhaustiveVectors (α := ViewPhase × ViewAction × Bool) fun (p, a, gm) =>
    let (next, out) := step p a gm
    let name := phaseName p ++ "-" ++ actionName a ++ "-" ++ boolJson gm
    vec "step" name
      [("phase", strJson (phaseName p)),
       ("action", strJson (actionName a)),
       ("genMatch", boolJson gm)]
      (strJson (phaseName next ++ "/" ++ outcomeName out))

example : stepVectors.length = exhaustiveCard (ViewPhase × ViewAction × Bool) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "views-vectors.json"
    vectors := stepVectors }

end Formal.Views
