import Formal.Storage
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.Storage

instance : FiniteDomain Reading where
  all := [.unread, .normal, .notice, .severe, .exhausted]
  complete := by intro r; cases r <;> simp

instance : FiniteDomain Status where
  all := [.unknown, .normal, .notice, .severe, .paused]
  complete := by intro s; cases s <;> simp

instance : FiniteDomain Check where
  all := [.ok, .full, .failed]
  complete := by intro c; cases c <;> simp

instance : FiniteDomain Work where
  all := [.read, .settle, .cleanup, .request, .change, .automatic]
  complete := by intro w; cases w <;> simp

def readingName : Reading → String
  | .unread => "unread" | .normal => "normal" | .notice => "notice"
  | .severe => "severe" | .exhausted => "exhausted"

def statusName : Status → String
  | .unknown => "unknown" | .normal => "normal" | .notice => "notice"
  | .severe => "severe" | .paused => "paused"

def checkName : Check → String
  | .ok => "ok" | .full => "full" | .failed => "failed"

def workName : Work → String
  | .read => "read" | .settle => "settle" | .cleanup => "cleanup"
  | .request => "request" | .change => "change" | .automatic => "automatic"

def stateText (s : State) : String :=
  boolJson s.latched ++ "/" ++ readingName s.seen ++ "/" ++ toString s.faults ++ "/" ++ statusName (status s)

def admitVectors : List String :=
  exhaustiveVectors (α := Status × Work) fun (s, w) =>
    vec "admits" (statusName s ++ "-" ++ workName w)
      [("status", strJson (statusName s)), ("work", strJson (workName w))]
      (boolJson (admits s w))

example : admitVectors.length = exhaustiveCard (Status × Work) := exhaustiveVectors_length _

def eventVector (latched : Bool) (seen : Reading) (kind : String) (e : Event)
    (reading : String) (check : String) (since : Nat) (flag : Bool) : String :=
  vec "step" (String.intercalate "-" [boolJson latched, readingName seen, kind, reading, check, toString since, boolJson flag])
    [("latched", boolJson latched), ("seen", strJson (readingName seen)), ("event", strJson kind),
     ("reading", strJson reading), ("check", strJson check), ("since", toString since), ("kept", boolJson flag)]
    (strJson (stateText (step ⟨latched, seen, 1⟩ e)))

def probeVectors : List String :=
  exhaustiveVectors (α := Bool × Reading × Reading) fun (l, s, r) =>
    eventVector l s "probe" (.probe r) (readingName r) "ok" 1 false

def fullVectors : List String :=
  exhaustiveVectors (α := Bool × Reading) fun (l, s) =>
    eventVector l s "full" .full "unread" "ok" 1 false

def restartVectors : List String :=
  exhaustiveVectors (α := Bool × Reading × Bool) fun (l, s, k) =>
    eventVector l s "restart" (.restart k) "unread" "ok" 1 k

-- `current` false is a check that began before the latest write failure.
def recheckVectors : List String :=
  exhaustiveVectors (α := (Bool × Reading) × Bool × Reading × Check) fun ((l, s), current, r, c) =>
    let since := if current then 1 else 0
    eventVector l s "recheck" (.recheck since r c) (readingName r) (checkName c) since false

-- Each line at one byte below, exactly on and one byte above, on a large, a small and a tiny disk.
def sizes : List Nat := [1000000000000, 64000000000, 4000000000]
def classifyInputs : List (Nat × Nat) :=
  (sizes.flatMap fun total =>
    ([pauseLine, severeLine total, noticeLine total].eraseDups).flatMap fun line =>
      [(line - 1, total), (line, total), (line + 1, total)]) ++
  (sizes.map fun total => (0, total)) ++ (sizes.map fun total => (total, total)) ++
  [(0, 0), (1, 0), (64000000001, 64000000000)]

def classifyVectors : List String :=
  classifyInputs.eraseDups.map fun (free, total) =>
    vec "classify" (toString free ++ "-of-" ++ toString total)
      [("free", toString free), ("total", toString total)]
      (strJson (readingName (classify free total)))

def newerVectors : List String :=
  ([1, 2].flatMap fun g => [1, 2].flatMap fun r => [1, 2].flatMap fun g' => [1, 2].map fun r' => (g, r, g', r')).map
    fun (g, r, g', r') =>
      vec "newer" (String.intercalate "-" ([g, r, g', r'].map toString))
        [("generation", toString g), ("revision", toString r),
         ("nextGeneration", toString g'), ("nextRevision", toString r')]
        (boolJson (newer g r g' r'))

def vectorFile : VectorFile :=
  { fileName := "storage-vectors.json"
    vectors := admitVectors ++ probeVectors ++ fullVectors ++ restartVectors ++ recheckVectors ++
      classifyVectors ++ newerVectors }

end Formal.Storage
