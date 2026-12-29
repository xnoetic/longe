import Formal.ContextMeter
import Formal.VectorKit
import Formal.ExhaustiveDomain

namespace Formal.ContextMeter

abbrev Conditions := Bool × Bool × Bool × Bool × Bool × Bool

def measurement (c : Conditions) (added limit reserve capacity : Nat) : String :=
  let (route, model, unchanged, compacted, revoked, hasUsage) := c
  let m : Match := ⟨route, model, unchanged, compacted, revoked⟩
  let reported := if hasUsage then 900 else 0
  let whole := 1200 + added
  let input := used m reported whole added
  vec "measure" s!"{route}-{model}-{unchanged}-{compacted}-{revoked}-{hasUsage}-{added}-{limit}-{reserve}-{capacity}"
    [("sameRoute", boolJson route), ("sameModel", boolJson model), ("samePrefix", boolJson unchanged),
     ("compacted", boolJson compacted), ("revoked", boolJson revoked), ("reported", natJson reported),
     ("whole", natJson whole), ("added", natJson added), ("limit", natJson limit),
     ("reserve", natJson reserve), ("capacity", natJson capacity)]
    (listJson strJson [toString input, boolJson (reusable m reported), boolJson (fits input limit reserve capacity)])

def conditions : List String := exhaustiveVectors (α := Conditions) fun c => measurement c 100 1000 500 1500

example : conditions.length = exhaustiveCard Conditions := exhaustiveVectors_length _

abbrev ClockConditions := Bool × Bool × Bool × Bool

def clocks : List String := exhaustiveVectors (α := ClockConditions) fun (visible, compressed, latest, command) =>
  vec "clock" s!"clock-{visible}-{compressed}-{latest}-{command}"
    [("visible", boolJson visible), ("compressed", boolJson compressed), ("latest", boolJson latest),
     ("command", boolJson command)] (strJson (clockProjection visible compressed latest command))

example : clocks.length = exhaustiveCard ClockConditions := exhaustiveVectors_length _

/-- #309 + #299. Same measured input drives admission and the actual reply cap. -/
def dynamicCase (reported whole added capacity ceiling : Nat) (compacted : Bool) : String :=
  let m : Match := ⟨true, true, true, compacted, false⟩
  let input := used m reported whole added
  let b := ContextBudget.evaluateBudget capacity ceiling input
  vec "dynamic" s!"budget-{reported}-{whole}-{added}-{capacity}-{ceiling}-{compacted}"
    [("reported", natJson reported), ("whole", natJson whole), ("added", natJson added),
     ("capacity", natJson capacity), ("ceiling", natJson ceiling), ("compacted", boolJson compacted)]
    (listJson strJson [toString input, boolJson b.fits, toString b.effectiveMaxInput,
      toString b.effectiveMaxTokens, boolJson b.wasClamped])

def dynamicCases : List String := [
  dynamicCase 5000 6735 735 8192 4096 false, -- exactly at the input ceiling
  dynamicCase 5000 6736 736 8192 4096 false, -- one over
  dynamicCase 5000 6735 735 8192 4096 true,  -- compaction invalidates usage
  dynamicCase 0 5710 735 8192 4096 false,    -- missing usage
  dynamicCase 900 1200 0 8192 4096 false,    -- reply does not need clamping
  dynamicCase 900 1200 0 0 4096 false,       -- unknown capacity
  dynamicCase 7200 5400 10 8192 4096 false,  -- calibration can raise as well as lower
  dynamicCase 1500 9104 923 131072 8192 false]

def vectorFile : VectorFile :=
  let current : Conditions := (true, true, true, false, false, true)
  { fileName := "context-meter-vectors.json"
    vectors := conditions ++ clocks ++ [measurement current 101 1000 500 1500, measurement current 100 1000 500 1499,
      measurement current 100 999 500 1500, measurement current 0 1000 500 1500] ++ dynamicCases }

end Formal.ContextMeter
