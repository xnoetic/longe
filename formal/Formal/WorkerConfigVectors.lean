import Formal.WorkerConfig
import Formal.ExhaustiveDomain
import Formal.VectorKit

/-!
Worker R-4, R-5, D-90 Q2 配置修订、边界只减不增与固定头发布预算模型向量清单
(`worker-config-vectors.json`)。
覆盖 `submit`、`effective_text_rev`、`effective_boundary`、`fixed_header_budget`、`publish_budget`。
-/
namespace Formal.WorkerConfig

inductive RevSample where
  | r0 | r1 | r2 | r3
  deriving DecidableEq

instance : FiniteDomain RevSample where
  all := [.r0, .r1, .r2, .r3]
  complete := by intro r; cases r <;> simp

def revNat : RevSample → Nat
  | .r0 => 0 | .r1 => 1 | .r2 => 2 | .r3 => 3

def submitDecisionName : SubmitDecision → String
  | .accept => "accept"
  | .rejectStaleCatalog => "reject_stale_catalog"
  | .rejectDigestMismatch => "reject_digest_mismatch"

def boundaryJson (p : BoundaryPolicy) : String :=
  "{" ++ String.intercalate ","
    [("\"toolAllowed\":" ++ boolJson p.toolAllowed),
     ("\"providerEnabled\":" ++ boolJson p.providerEnabled),
     ("\"sourceEgressCap\":" ++ natJson p.sourceEgressCap),
     ("\"crossClientSessionRead\":" ++ boolJson p.crossClientSessionRead),
     ("\"personalMcpEnabled\":" ++ boolJson p.personalMcpEnabled)] ++ "}"

def submitVectors : List String :=
  exhaustiveVectors (α := RevSample × RevSample × Bool) fun (sub, cur, dm) =>
    let s := revNat sub
    let c := revNat cur
    vec "submit"
      (String.intercalate "-" [natJson s, natJson c, boolJson dm])
      [("submittedCatalogRev", natJson s),
       ("currentCatalogRev", natJson c),
       ("digestMatch", boolJson dm)]
      (strJson (submitDecisionName (checkSubmit s c dm)))

example : submitVectors.length = exhaustiveCard (RevSample × RevSample × Bool) :=
  exhaustiveVectors_length _

def textRevVectors : List String :=
  ([0, 1, 2, 5].flatMap fun acc =>
    [0, 2, 7].map fun cur =>
      let turn : InFlightTurn := ⟨acc, ⟨true, true, 3, false, false⟩⟩
      let live : LiveConfig := ⟨cur, ⟨false, false, 0, true, true⟩⟩
      vec "effective_text_rev"
        s!"acc{acc}-cur{cur}"
        [("acceptedTextRev", natJson acc),
         ("currentTextRev", natJson cur)]
        (natJson (effectiveTextRev turn live)))

def mkBoundaryVec (name : String) (a c : BoundaryPolicy) : String :=
  vec "effective_boundary" name
    [("acceptedToolAllowed", boolJson a.toolAllowed),
     ("acceptedProviderEnabled", boolJson a.providerEnabled),
     ("acceptedSourceEgressCap", natJson a.sourceEgressCap),
     ("acceptedCrossClientSessionRead", boolJson a.crossClientSessionRead),
     ("acceptedPersonalMcpEnabled", boolJson a.personalMcpEnabled),
     ("currentToolAllowed", boolJson c.toolAllowed),
     ("currentProviderEnabled", boolJson c.providerEnabled),
     ("currentSourceEgressCap", natJson c.sourceEgressCap),
     ("currentCrossClientSessionRead", boolJson c.crossClientSessionRead),
     ("currentPersonalMcpEnabled", boolJson c.personalMcpEnabled)]
    (boundaryJson (effectiveBoundary a c))

def boolTag (t pr cr mcp : Bool) : String :=
  (if t then "1" else "0") ++ (if pr then "1" else "0") ++
  (if cr then "1" else "0") ++ (if mcp then "1" else "0")

def capGridAllTrueVectors : List String :=
  exhaustiveVectors (α := RevSample × RevSample) fun (ca, cc) =>
    let na := revNat ca
    let nc := revNat cc
    mkBoundaryVec s!"cap-all-{na}-{nc}"
      ⟨true, true, na, true, true⟩
      ⟨true, true, nc, true, true⟩

example : capGridAllTrueVectors.length = exhaustiveCard (RevSample × RevSample) :=
  exhaustiveVectors_length _

def capGridMixedVectors : List String :=
  exhaustiveVectors (α := RevSample × RevSample) fun (ca, cc) =>
    let na := revNat ca
    let nc := revNat cc
    mkBoundaryVec s!"cap-mix-{na}-{nc}"
      ⟨true, false, na, true, false⟩
      ⟨false, true, nc, true, true⟩

example : capGridMixedVectors.length = exhaustiveCard (RevSample × RevSample) :=
  exhaustiveVectors_length _

inductive CurrentMask where
  | allOn
  | allOff
  | noTool
  | noProvider
  | noCrossRead
  | noPersonalMcp
  deriving DecidableEq

instance : FiniteDomain CurrentMask where
  all := [.allOn, .allOff, .noTool, .noProvider, .noCrossRead, .noPersonalMcp]
  complete := by intro m; cases m <;> simp

def maskName : CurrentMask → String
  | .allOn => "all_on"
  | .allOff => "all_off"
  | .noTool => "no_tool"
  | .noProvider => "no_provider"
  | .noCrossRead => "no_cross_read"
  | .noPersonalMcp => "no_personal_mcp"

def maskPolicy (cap : Nat) : CurrentMask → BoundaryPolicy
  | .allOn => ⟨true, true, cap, true, true⟩
  | .allOff => ⟨false, false, cap, false, false⟩
  | .noTool => ⟨false, true, cap, true, true⟩
  | .noProvider => ⟨true, false, cap, true, true⟩
  | .noCrossRead => ⟨true, true, cap, false, true⟩
  | .noPersonalMcp => ⟨true, true, cap, true, false⟩

def tightenBoundaryVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × CurrentMask) fun
    (((t, pr), (cr, mcp)), cm) =>
      let a : BoundaryPolicy := ⟨t, pr, 3, cr, mcp⟩
      let c : BoundaryPolicy := maskPolicy 2 cm
      mkBoundaryVec ("tight-" ++ boolTag t pr cr mcp ++ "-" ++ maskName cm) a c

example : tightenBoundaryVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × CurrentMask) :=
  exhaustiveVectors_length _

inductive AcceptedDenyMask where
  | noTool
  | noProvider
  | noCrossRead
  | noPersonalMcp
  deriving DecidableEq

instance : FiniteDomain AcceptedDenyMask where
  all := [.noTool, .noProvider, .noCrossRead, .noPersonalMcp]
  complete := by intro m; cases m <;> simp

def denyMaskName : AcceptedDenyMask → String
  | .noTool => "no_tool"
  | .noProvider => "no_provider"
  | .noCrossRead => "no_cross_read"
  | .noPersonalMcp => "no_personal_mcp"

def denyMaskPolicy (cap : Nat) : AcceptedDenyMask → BoundaryPolicy
  | .noTool => ⟨false, true, cap, true, true⟩
  | .noProvider => ⟨true, false, cap, true, true⟩
  | .noCrossRead => ⟨true, true, cap, false, true⟩
  | .noPersonalMcp => ⟨true, true, cap, true, false⟩

def widenBoundaryVectors : List String :=
  exhaustiveVectors (α := AcceptedDenyMask × ((Bool × Bool) × (Bool × Bool))) fun
    (am, ((t, pr), (cr, mcp))) =>
      let a : BoundaryPolicy := denyMaskPolicy 1 am
      let c : BoundaryPolicy := ⟨t, pr, 3, cr, mcp⟩
      mkBoundaryVec ("widen-" ++ denyMaskName am ++ "-" ++ boolTag t pr cr mcp) a c

example : widenBoundaryVectors.length = exhaustiveCard (AcceptedDenyMask × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def fixedHeaderSamples : List (String × Nat × Nat × Nat × Nat × Nat) :=
  [ ("zero-all-valid-window", 0, 0, 0, 1000, 65536),
    ("zero-window-rejected", 0, 0, 0, 0, 65536),
    ("zero-window-nonzero-header", 100, 100, 100, 0, 65536),
    ("exact-60pct-small", 200, 200, 200, 1000, 65536),
    ("over-60pct-by-1-small", 200, 200, 201, 1000, 65536),
    ("under-60pct-by-1-small", 200, 200, 199, 1000, 65536),
    ("exact-60pct-64k-cap", 10000, 30000, 25536, 109227, 65536),
    ("exact-max-fixed-large-win", 10000, 30000, 25536, 200000, 65536),
    ("over-max-fixed-by-1-large-win", 10000, 30000, 25537, 200000, 65536),
    ("over-max-fixed-huge-win", 20000, 30000, 20000, 1000000, 65536),
    ("tight-window-8k-exact", 2000, 2000, 915, 8192, 65536),
    ("tight-window-8k-over", 2000, 2000, 916, 8192, 65536),
    ("tight-window-16k-ok", 4096, 4096, 1638, 16384, 65536),
    ("tight-window-16k-over", 4096, 4096, 1639, 16384, 65536),
    ("zero-max-fixed-zero-header", 0, 0, 0, 100, 0),
    ("zero-max-fixed-nonzero-header", 1, 0, 0, 100, 0),
    ("layer0-only-exact", 60, 0, 0, 100, 60),
    ("layer0-only-over-cap", 61, 0, 0, 1000, 60),
    ("layer1-pushes-over-pct", 30, 31, 0, 100, 1000),
    ("skills-push-over-pct", 20, 20, 21, 100, 1000),
    ("non-multiple-of-10-win-ok", 6, 0, 0, 10, 100),
    ("non-multiple-of-10-win-7-ok", 4, 0, 0, 7, 100),
    ("non-multiple-of-10-win-7-over", 5, 0, 0, 7, 100),
    ("typical-enterprise-profile-ok", 8192, 16384, 12288, 128000, 65536) ]

def fixedHeaderVectors : List String :=
  fixedHeaderSamples.map fun (name, l0, l1, sk, win, cap) =>
    vec "fixed_header_budget" name
      [("layer0Bytes", natJson l0),
       ("layer1Bytes", natJson l1),
       ("alwaysOnSkillBytes", natJson sk),
       ("effectiveMaxInputBytes", natJson win),
       ("maxFixedBytes", natJson cap)]
      (boolJson (checkFixedHeaderBudget l0 l1 sk win cap))

def publishSamples : List (String × Nat × Nat × List Nat) :=
  [ ("empty-aliases-zero-header", 0, 65536, []),
    ("empty-aliases-normal", 1024, 65536, []),
    ("single-ok-exact-60pct", 600, 65536, [1000]),
    ("single-fail-over-60pct", 601, 65536, [1000]),
    ("single-ok-exact-cap", 65536, 65536, [120000]),
    ("single-fail-over-cap", 65537, 65536, [120000]),
    ("single-fail-zero-window", 0, 65536, [0]),
    ("single-fail-zero-window-nonzero", 100, 65536, [0]),
    ("single-ok-zero-fixed-min-window", 0, 65536, [1]),
    ("single-fail-fixed-1-window-1", 1, 65536, [1]),
    ("single-ok-fixed-1-window-2", 1, 65536, [2]),
    ("two-aliases-both-ok", 10000, 65536, [32000, 128000]),
    ("two-aliases-first-overflows", 10000, 65536, [16000, 128000]),
    ("two-aliases-second-overflows", 10000, 65536, [128000, 16000]),
    ("two-aliases-both-overflow", 10000, 65536, [16000, 12000]),
    ("two-aliases-exact-boundary-second", 9600, 65536, [128000, 16000]),
    ("two-aliases-over-by-1-second", 9601, 65536, [128000, 16000]),
    ("two-aliases-second-zero", 1000, 65536, [128000, 0]),
    ("two-aliases-first-zero", 1000, 65536, [0, 128000]),
    ("three-aliases-all-ok", 24000, 65536, [40000, 64000, 200000]),
    ("three-aliases-middle-overflows", 24001, 65536, [128000, 40000, 200000]),
    ("three-aliases-last-overflows", 24001, 65536, [128000, 200000, 40000]),
    ("three-aliases-first-overflows", 24001, 65536, [40000, 128000, 200000]),
    ("three-aliases-cap-exceeded-huge-wins", 65537, 65536, [500000, 1000000, 2000000]),
    ("three-aliases-cap-exact-huge-wins", 65536, 65536, [109227, 500000, 1000000]),
    ("three-aliases-cap-exact-one-short", 65536, 65536, [109226, 500000, 1000000]),
    ("custom-cap-16k-ok", 16384, 16384, [32768, 65536]),
    ("custom-cap-16k-over-by-1", 16385, 16384, [32768, 65536]),
    ("custom-cap-0-zero-fixed-ok", 0, 0, [100, 200]),
    ("custom-cap-0-nonzero-fixed-fail", 1, 0, [100, 200]),
    ("four-aliases-min-win-8192-ok", 4915, 65536, [128000, 65536, 32768, 8192]),
    ("four-aliases-min-win-8192-fail", 4916, 65536, [128000, 65536, 32768, 8192]),
    ("duplicate-windows-ok", 6000, 65536, [10000, 10000, 10000]),
    ("duplicate-windows-fail", 6001, 65536, [10000, 10000, 10000]),
    ("zero-fixed-with-zero-in-middle", 0, 65536, [1000, 0, 2000]),
    ("small-odd-window-3-fixed-1-ok", 1, 100, [3, 10]),
    ("small-odd-window-3-fixed-2-fail", 2, 100, [3, 10]),
    ("large-enterprise-mix-ok", 48000, 65536, [80000, 128000, 200000]),
    ("large-enterprise-mix-fail", 48001, 65536, [80000, 128000, 200000]),
    ("five-aliases-last-tiny-fail", 5000, 65536, [200000, 128000, 64000, 32000, 8000]) ]

def publishVectors : List String :=
  publishSamples.map fun (name, fixed, cap, wins) =>
    vec "publish_budget" name
      [("fixedBytes", natJson fixed),
       ("maxFixedBytes", natJson cap),
       ("aliasMinWindows", listJson natJson wins)]
      (boolJson (checkProfilePublish fixed cap wins))

def vectorFile : VectorFile :=
  { fileName := "worker-config-vectors.json"
    vectors := submitVectors ++ textRevVectors ++
      capGridAllTrueVectors ++ capGridMixedVectors ++
      tightenBoundaryVectors ++ widenBoundaryVectors ++
      fixedHeaderVectors ++ publishVectors }

end Formal.WorkerConfig
