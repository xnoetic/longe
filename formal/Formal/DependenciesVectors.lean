import Formal.Dependencies
import Formal.AdmissionVectors

/-!
依赖模型的向量。期望值都由 `Formal.Dependencies` 算出，不手写。

* `judge`：跨应用复核。细节的次序：不满足的依赖按包里写的次序，依赖它的应用和环上的应用按全体应用的次序；
* `recheck`：启动复核，`failing` 是在用的包不再通过准入的应用。
-/
namespace Formal.Dependencies

open Formal.Admission

def ver (a b c : Nat) : Ver := ⟨a, b, c⟩

def within (lo hi : Ver) : Range := ⟨lo, hi⟩

def stName : St → String
  | .absent => "absent"
  | .active => "active"
  | .disabled => "disabled"
  | .repair => "repair"

def depJson (d : Dep) : String := objJson [("target", strJson d.target), ("range", strJson d.range.render)]

def appJson (a : App) : String :=
  objJson [("id", strJson a.id), ("state", strJson (stName a.st)), ("pending", boolJson a.pending),
    ("version", strJson a.ver.render), ("deps", listJson depJson a.deps), ("dev", boolJson a.dev)]

def worldJson (w : World) : String := listJson appJson w

def actFields : Act → List (String × String)
  | .activate x p => [("act", strJson "activate"), ("app", strJson x), ("version", strJson p.ver.render),
      ("deps", listJson depJson p.deps), ("dev", boolJson p.dev)]
  | .deactivate x r => [("act", strJson "deactivate"), ("app", strJson x), ("removed", boolJson r)]

def joined (xs : List String) : String := String.intercalate "," xs

def outText : Out → String
  | .ok => "OK"
  | .unmet ds => "DEPENDENCY_UNMET:" ++ joined (ds.map (·.target))
  | .dependedOn ids => "DEPENDED_ON:" ++ joined ids
  | .cycle ids => "DEPENDENCY_CYCLE:" ++ joined ids

def judgeCase (name : String) (w : World) (a : Act) : String :=
  vec "judge" name (("world", worldJson w) :: actFields a) (strJson (outText (judge w a)))

/-! ## b 依赖 a：两款应用的各种状态 × 各种动作 -/

def oneTwo : Range := within (ver 1 0 0) (ver 2 0 0)

def onA : Dep := ⟨"a", oneTwo⟩

def appA (st : St) (pending : Bool) (v : Ver) (dev : Bool) : App := ⟨"a", st, pending, v, [], dev⟩

def appB (st : St) (pending dev : Bool) : App := ⟨"b", st, pending, ver 1 0 0, [onA], dev⟩

def aVariants : List (String × App) :=
  [ ("a-active", appA .active false (ver 1 0 0) false),
    ("a-pending", appA .active true (ver 1 0 0) false),
    ("a-v2", appA .active false (ver 2 0 0) false),
    ("a-dev", appA .active false (ver 1 0 0) true),
    ("a-disabled", appA .disabled false (ver 1 0 0) false),
    ("a-repair", appA .repair false (ver 1 0 0) false),
    ("a-absent", appA .absent false (ver 1 0 0) false) ]

def bVariants : List (String × App) :=
  [ ("b-active", appB .active false false),
    ("b-pending", appB .disabled true false),
    ("b-disabled", appB .disabled false false),
    ("b-repair", appB .repair false false),
    ("b-dev", appB .active false true),
    ("b-absent", appB .absent false false) ]

def pairActions : List (String × Act) :=
  [ ("disable-a", .deactivate "a" false),
    ("uninstall-a", .deactivate "a" true),
    ("disable-b", .deactivate "b" false),
    ("upgrade-a-in-range", .activate "a" ⟨ver 1 5 0, [], false⟩),
    ("upgrade-a-out-of-range", .activate "a" ⟨ver 2 0 0, [], false⟩),
    ("activate-a-dev", .activate "a" ⟨ver 1 0 0, [], true⟩),
    ("activate-b", .activate "b" ⟨ver 1 0 0, [onA], false⟩),
    ("activate-b-dev", .activate "b" ⟨ver 1 0 0, [onA], true⟩),
    ("activate-b-also-c", .activate "b" ⟨ver 1 0 0, [onA, ⟨"c", oneTwo⟩], false⟩),
    ("activate-b-self", .activate "b" ⟨ver 1 0 0, [⟨"b", oneTwo⟩], false⟩) ]

def pairVectors : List String :=
  aVariants.flatMap fun (an, a) =>
    bVariants.flatMap fun (bn, b) =>
      pairActions.map fun (xn, act) => judgeCase s!"{an}-{bn}-{xn}" [a, b] act

/-! ## 依赖环 -/

def node (id : String) (st : St) (pending : Bool) (deps : List String) : App :=
  ⟨id, st, pending, ver 1 0 0, deps.map fun t => ⟨t, oneTwo⟩, false⟩

/-- c 依赖 b，b 依赖 a。 -/
def chainWith (b : App) : World := [node "a" .active false [], b, node "c" .active false ["b"]]

def cycleVectors : List String :=
  let up (x : String) (deps : List String) : Act := .activate x ⟨ver 1 1 0, deps.map fun t => ⟨t, oneTwo⟩, false⟩
  [ judgeCase "a-needs-c" (chainWith (node "b" .active false ["a"])) (up "a" ["c"]),
    judgeCase "a-needs-b" (chainWith (node "b" .active false ["a"])) (up "a" ["b"]),
    judgeCase "c-needs-a" (chainWith (node "b" .active false ["a"])) (up "c" ["b", "a"]),
    judgeCase "a-needs-c-b-disabled" (chainWith (node "b" .disabled false ["a"])) (up "a" ["c"]),
    judgeCase "a-needs-c-b-pending" (chainWith (node "b" .disabled true ["a"])) (up "a" ["c"]),
    judgeCase "a-needs-c-b-repair" (chainWith (node "b" .repair false ["a"])) (up "a" ["c"]),
    judgeCase "enable-b-closes-cycle"
      [node "a" .active false ["c"], node "b" .disabled false ["a"], node "c" .active false ["b"]]
      (up "b" ["a"]),
    judgeCase "two-independent-chains"
      [node "a" .active false [], node "b" .active false ["a"], node "x" .active false [], node "y" .active false ["x"]]
      (up "x" ["b"]) ]

/-! ## 多款依赖它的应用，各自的范围 -/

def ranged (id : String) (st : St) (lo hi : Ver) (dev : Bool) : App :=
  ⟨id, st, false, ver 1 0 0, [⟨"a", within lo hi⟩], dev⟩

def fan : World :=
  [ ⟨"a", .active, false, ver 1 4 0, [], false⟩,
    ranged "d1" .active (ver 1 0 0) (ver 2 0 0) false,
    ranged "d2" .active (ver 1 4 0) (ver 1 5 0) false,
    ranged "d3" .active (ver 1 0 0) (ver 3 0 0) false,
    ranged "d4" .disabled (ver 1 0 0) (ver 1 1 0) false,
    ranged "d5" .repair (ver 1 0 0) (ver 1 1 0) false,
    ranged "d6" .active (ver 1 0 0) (ver 2 0 0) true ]

def fanVectors : List String :=
  let up (v : Ver) (dev : Bool) : Act := .activate "a" ⟨v, [], dev⟩
  [ judgeCase "fan-1.4.5" fan (up (ver 1 4 5) false),
    judgeCase "fan-1.5.0" fan (up (ver 1 5 0) false),
    judgeCase "fan-2.0.0" fan (up (ver 2 0 0) false),
    judgeCase "fan-2.5.0-dev" fan (up (ver 2 5 0) true),
    judgeCase "fan-1.4.2-dev" fan (up (ver 1 4 2) true),
    judgeCase "fan-disable" fan (.deactivate "a" false),
    judgeCase "fan-uninstall" fan (.deactivate "a" true),
    judgeCase "fan-disable-d4" fan (.deactivate "d4" false) ]

/-! ## 同时触犯几项时的次序（待裁定 M4-28，暂按 R-17、R-19、R-21） -/

def precedenceVectors : List String :=
  let w : World := [⟨"a", .active, false, ver 1 0 0, [], false⟩, node "b" .active false ["a"]]
  [ judgeCase "unmet-before-depended-on" w (.activate "a" ⟨ver 2 0 0, [⟨"c", oneTwo⟩], false⟩),
    judgeCase "depended-on-before-cycle" w (.activate "a" ⟨ver 2 0 0, [⟨"b", oneTwo⟩], false⟩),
    judgeCase "cycle-alone" w (.activate "a" ⟨ver 1 5 0, [⟨"b", oneTwo⟩], false⟩),
    judgeCase "unmet-before-cycle" w (.activate "a" ⟨ver 1 5 0, [⟨"b", oneTwo⟩, ⟨"c", oneTwo⟩], false⟩) ]

/-! ## 启动复核 -/

def stateText (a : App) : String := s!"{a.id}={stName a.st}" ++ (if a.pending then "+pending" else "")

def recheckCase (name : String) (w : World) (failing : List String) : String :=
  let pass : App → Bool := fun a => !failing.contains a.id
  vec "recheck" name [("world", worldJson w), ("failing", listJson strJson failing)]
    (strJson (joined ((recheck pass w).map stateText)))

def recheckVectors : List String :=
  let single := [St.absent, .active, .disabled, .repair].flatMap fun st =>
    [false, true].flatMap fun pending =>
      [false, true].map fun fails =>
        recheckCase s!"{stName st}-{if pending then "pending" else "idle"}-{if fails then "fails" else "passes"}"
          [⟨"x", st, pending, ver 1 0 0, [], false⟩] (if fails then ["x"] else [])
  single ++
    [ recheckCase "depended-on-fails" (chainWith (node "b" .active false ["a"])) ["a"],
      recheckCase "middle-fails" (chainWith (node "b" .active false ["a"])) ["b"],
      recheckCase "all-fail" (chainWith (node "b" .active false ["a"])) ["a", "b", "c"] ]

def vectorFile : VectorFile :=
  { fileName := "dependencies-vectors.json"
    vectors := pairVectors ++ cycleVectors ++ fanVectors ++ precedenceVectors ++ recheckVectors }

end Formal.Dependencies
