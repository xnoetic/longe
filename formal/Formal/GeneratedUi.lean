import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.Workbench.GeneratedUi

-- R-68, S-100 and S-101. Only a normal desktop answer can carry a drawing.
-- The runner supplies current cancellation, authority, budget and validation facts.
-- Checking each binding, authenticating the speaker, and rendering the data are separate tests.
def offer (desktop builtin dialogue answer : Bool) : Bool :=
  desktop && builtin && dialogue && answer

inductive Result where
  | discard | draw | repair | text
  deriving DecidableEq

def decide (live valid retried budget : Bool) : Result :=
  if !live then .discard
  else if valid then .draw
  else if !retried && budget then .repair
  else .text

theorem offered_iff (d b t a : Bool) : offer d b t a = true ↔
    d = true ∧ b = true ∧ t = true ∧ a = true := by
  simp [offer, Bool.and_eq_true, and_assoc]

theorem draw_iff (l v r b : Bool) : decide l v r b = .draw ↔ l = true ∧ v = true := by
  cases l <;> cases v <;> cases r <;> cases b <;> simp [decide]

theorem stopped (v r b : Bool) : decide false v r b = .discard := rfl

theorem once_only (l v b : Bool) : decide l v true b ≠ .repair := by
  cases l <;> cases v <;> simp [decide]

theorem fallback (r b : Bool) : decide true false r b = .text ↔ r = true ∨ b = false := by
  cases r <;> cases b <;> simp [decide]

def part : Result → String
  | .discard => "discard"
  | .draw => "draw"
  | .repair => "repair"
  | .text => "text"

abbrev Four := (Bool × Bool) × (Bool × Bool)
def offers : List String := exhaustiveVectors (α := Four) fun ((d,b),(t,a)) =>
  vec "offer" (String.intercalate "-" ([d,b,t,a].map boolJson))
    [("desktop",boolJson d),("builtin",boolJson b),("dialogue",boolJson t),("answer",boolJson a)]
    (boolJson (offer d b t a))

def choices : List String := exhaustiveVectors (α := Four) fun ((l,v),(r,b)) =>
  vec "decide" (String.intercalate "-" ([l,v,r,b].map boolJson))
    [("live",boolJson l),("valid",boolJson v),("retried",boolJson r),("budget",boolJson b)]
    (strJson (part (decide l v r b)))

example : offers.length = exhaustiveCard Four := exhaustiveVectors_length _
example : choices.length = exhaustiveCard Four := exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "generated-ui-vectors.json", vectors := offers ++ choices }

end Formal.Workbench.GeneratedUi
