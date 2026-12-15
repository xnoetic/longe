import Formal.Harness
import Formal.WorkbenchVectors
import Formal.VectorKit
import Formal.ExhaustiveDomain

namespace Formal.Harness
open Formal.Workbench

def closeName : Close → String
  | .settled => "settled"
  | .failed => "failed"
  | .stopped => "stopped"
  | .notStarted => "notStarted"
  | .unknown => "unknown"

instance : FiniteDomain Close where
  all := [.settled, .failed, .stopped, .notStarted, .unknown]
  complete := by intro c; cases c <;> simp

instance : FiniteDomain Job where
  all := [.accepted, .running, .waiting, .stopping, .completed, .declined, .failed, .stopped, .interrupted]
  complete := by intro j; cases j <;> simp

instance : FiniteDomain Rec where
  all := .intent :: ((FiniteDomain.all (α := Close)).map Rec.close ++ (FiniteDomain.all (α := Job)).map Rec.phase)
  complete := by
    intro r
    cases r with
    | intent => exact List.mem_cons_self
    | close c =>
      apply List.mem_cons_of_mem
      exact List.mem_append_left _ (List.mem_map.mpr ⟨c, FiniteDomain.complete c, rfl⟩)
    | phase j =>
      apply List.mem_cons_of_mem
      exact List.mem_append_right _ (List.mem_map.mpr ⟨j, FiniteDomain.complete j, rfl⟩)

def recName : Rec → String
  | .intent => "intent"
  | .close c => "close:" ++ closeName c
  | .phase j => "phase:" ++ jobName j

def trackName (t : Track) : String := boolJson t.live ++ "/" ++ jobName t.phase

-- Every combination the driver can face when an attempt ends without settling.
def abandonVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool) fun (sent, definite, cancelled) =>
    vec "abandon" (String.intercalate "-" ([sent, definite, cancelled].map boolJson))
      [("sent", boolJson sent), ("definite", boolJson definite), ("cancelled", boolJson cancelled)]
      (strJson (closeName (abandon sent definite cancelled)))

example : abandonVectors.length = exhaustiveCard (Bool × Bool × Bool) := exhaustiveVectors_length _

def keepVectors : List String :=
  exhaustiveVectors (α := Close × Bool) fun (c, guarded) =>
    vec "keepsText" (closeName c ++ "-" ++ boolJson guarded)
      [("close", strJson (closeName c)), ("guarded", boolJson guarded)]
      (boolJson (keepsText c guarded))

example : keepVectors.length = exhaustiveCard (Close × Bool) := exhaustiveVectors_length _

-- One step of the journal checker from every reader state on every record.
def followVectors : List String :=
  exhaustiveVectors (α := (Bool × Job) × Rec) fun ((live, phase), r) =>
    vec "follow" (trackName ⟨live, phase⟩ ++ "-" ++ recName r)
      [("live", boolJson live), ("phase", strJson (jobName phase)), ("record", strJson (recName r))]
      (strJson (((follow ⟨live, phase⟩ r).map trackName).getD "denied"))

example : followVectors.length = exhaustiveCard ((Bool × Job) × Rec) := exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "harness-vectors.json"
    vectors := abandonVectors ++ keepVectors ++ followVectors }

end Formal.Harness