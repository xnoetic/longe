import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.Workbench.MaterialCard

-- R-5 / S-97. A key denotes the entire session, provider, generation, segment and digest.
structure Receipt where
  key : Nat
  consumed : Bool

def read (r : Receipt) (requested : Nat) : Option Receipt :=
  if !r.consumed && r.key == requested then some {r with consumed := true} else none

theorem read_once {r next : Receipt} {k : Nat} (h : read r k = some next) (other : Nat) :
    read next other = none := by
  unfold read at h
  split at h
  · cases h
    simp [read]
  · contradiction

theorem exact_segment {r next : Receipt} {k : Nat} (h : read r k = some next) : r.key = k := by
  simp [read] at h
  exact h.1.2

def deliver (clicked live verified egress : Bool) : Bool :=
  clicked && live && verified && egress

theorem no_click (l v e : Bool) : deliver false l v e = false := by simp [deliver]
theorem invalid (c v e : Bool) : deliver c false v e = false := by simp [deliver]

def vectorFile : VectorFile :=
  { fileName := "material-card-vectors.json"
    vectors := exhaustiveVectors (α := (Bool × Bool) × (Bool × Bool)) fun ((c,l),(v,e)) =>
      vec "deliverCard" (String.intercalate "-" ([c,l,v,e].map boolJson))
        [("clicked", boolJson c), ("live", boolJson l), ("verified", boolJson v), ("egress", boolJson e)]
        (boolJson (deliver c l v e)) }

end Formal.Workbench.MaterialCard
