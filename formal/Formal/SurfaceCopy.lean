import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.SurfaceCopy

-- R-104. The caller separately verifies ownership, the original answer, the current data,
-- private storage health and (for boards) the selected target and its revision.
def allowed (valid confirmed writable toBoard selected : Bool) : Bool :=
  valid && confirmed && writable && (!toBoard || selected)

theorem needs_owner (v c w b s : Bool) (h : allowed v c w b s = true) : c = true := by
  simp only [allowed, Bool.and_eq_true] at h
  exact h.1.1.2

theorem board_requires_choice (v c w s : Bool) (h : allowed v c w true s = true) : s = true := by
  simp [allowed] at h
  exact h.2

theorem invalid_rejected (c w b s : Bool) : allowed false c w b s = false := by simp [allowed]
theorem read_only (v c b s : Bool) : allowed v c false b s = false := by simp [allowed]

def vectorFile : VectorFile :=
  { fileName := "surface-copy-vectors.json"
    vectors := exhaustiveVectors (α := Bool × Bool × Bool × Bool × Bool) fun (v,c,w,b,s) =>
      vec "copy" (String.intercalate "-" ([v,c,w,b,s].map boolJson))
        [("valid",boolJson v),("confirmed",boolJson c),("writable",boolJson w),("toBoard",boolJson b),("selected",boolJson s)]
        (boolJson (allowed v c w b s)) }
end Formal.SurfaceCopy
