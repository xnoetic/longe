import Formal.Host
import Formal.VectorKit

namespace Formal.Host

def slots : List (String × Slot) :=
  [("fresh", .fresh), ("active", .active), ("disabled", .disabled),
   ("removed", .removed), ("repair", .repair)]

def actions : List (String × Action) :=
  [("bootstrap", .bootstrap), ("install", .install), ("upgrade", .upgrade), ("disable", .disable),
   ("uninstall", .uninstall), ("damage", .damage), ("enable", .enable),
   ("reinstall", .reinstall), ("restore", .restore), ("replace", .replace)]

def actors : List (String × Actor) := [("host", .host), ("user", .user), ("agent", .agent)]

def receipts : List (String × Seen) :=
  [("newRequest", .newRequest), ("sameReceipt", .sameReceipt),
   ("samePending", .samePending), ("conflict", .conflict)]

def verdictName : Verdict → String
  | .execute => "execute"
  | .replay => "replay"
  | .reconcile => "reconcile"
  | .reject => "reject"
  | .stale => "stale"

def outcome : Option Slot → String
  | none => "reject"
  | some .fresh => "fresh"
  | some .active => "active"
  | some .disabled => "disabled"
  | some .removed => "removed"
  | some .repair => "repair"

def bits := [false, true]

def startupCase (name : String) (s : Option Slot) : String :=
  vec "startup" name [("state", strJson name)] (strJson (startup s))

def startupVectors : List String :=
  let normal := List.map (fun (x : String × Slot) => startupCase x.1 (some x.2)) slots
  normal ++ [startupCase "unknown" none, startupCase "unreadable" none]

def homeVectors : List String :=
  let states := slots.map (fun x => (x.1, some x.2)) ++ [("unreadable", none)]
  states.flatMap fun (name, s) =>
    bits.flatMap fun trusted =>
      bits.map fun running =>
        let id := name ++ "-" ++ boolJson trusted ++ "-" ++ boolJson running
        vec "home" id [("state", strJson name), ("trusted", boolJson trusted),
          ("running", boolJson running)] (strJson (home s trusted running))

def besideVectors : List String :=
  let states := slots.map (fun x => (x.1, some x.2)) ++ [("unreadable", none)]
  ["prepare", "open", "management"].flatMap fun h =>
    states.flatMap fun (name, s) =>
      bits.map fun trusted =>
        vec "beside" (h ++ "-" ++ name ++ "-" ++ boolJson trusted) [("home", strJson h), ("state", strJson name),
          ("trusted", boolJson trusted)] (boolJson (beside h s trusted))

def lifecycleVectors : List String :=
  slots.flatMap fun (s, slot) =>
    actions.flatMap fun (a, action) =>
      actors.flatMap fun (w, actor) =>
        bits.map fun ok =>
          let target := change slot action actor ok
          let name := s ++ "-" ++ a ++ "-" ++ w ++ "-" ++ boolJson ok
          vec "transition" name [("from", strJson s), ("action", strJson a),
            ("actor", strJson w), ("ok", boolJson ok)]
            (strJson (outcome target ++ "/" ++ natJson (advance 8 target ok)))

def eligibilityVectors : List String :=
  bits.flatMap fun i =>
    bits.flatMap fun s =>
      bits.flatMap fun d =>
        bits.flatMap fun c =>
          bits.map fun r =>
            let name := String.intercalate "-" ([i,s,d,c,r].map boolJson)
            vec "admit" name [("identity", boolJson i), ("signature", boolJson s),
              ("digest", boolJson d), ("compatible", boolJson c), ("ready", boolJson r)]
              (boolJson (eligible i s d c r))

def requestVectors : List String :=
  receipts.flatMap fun (name, seen) =>
    bits.flatMap fun busy =>
      bits.flatMap fun rev =>
        bits.map fun gen =>
          let id := name ++ "-" ++ String.intercalate "-" ([busy,rev,gen].map boolJson)
          vec "gate" id [("seen", strJson name), ("busy", boolJson busy),
            ("revision", boolJson rev), ("generation", boolJson gen)]
            (strJson (verdictName (gate seen busy rev gen)))

def voidVerdictName : VoidVerdict → String
  | .void => "void"
  | .replay => "replay"
  | .reconcile => "reconcile"
  | .reject => "reject"
  | .expired => "expired"

def voidVectors : List String :=
  receipts.flatMap fun (name, seen) =>
    bits.flatMap fun busy =>
      bits.flatMap fun rev =>
        bits.map fun gen =>
          let id := name ++ "-" ++ String.intercalate "-" ([busy,rev,gen].map boolJson)
          vec "void" id [("seen", strJson name), ("busy", boolJson busy),
            ("revision", boolJson rev), ("generation", boolJson gen)]
            (strJson (voidVerdictName (voidGate seen busy rev gen)))

def callVectors : List String :=
  bits.flatMap fun i =>
    bits.flatMap fun a =>
      bits.flatMap fun g =>
        bits.flatMap fun l =>
          bits.map fun p =>
            let name := String.intercalate "-" ([i,a,g,l,p].map boolJson)
            vec "call" name [("issued", boolJson i), ("identity", boolJson a),
              ("generation", boolJson g), ("live", boolJson l), ("allowed", boolJson p)]
              (boolJson (canCall i a g l p))

def vectorFile : VectorFile :=
  { fileName := "host-vectors.json"
    vectors := startupVectors ++ homeVectors ++ besideVectors ++ lifecycleVectors ++ eligibilityVectors ++ requestVectors ++ voidVectors ++
      callVectors }

end Formal.Host
