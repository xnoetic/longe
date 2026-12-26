import Formal.Rearview
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.Rearview

instance : FiniteDomain Waypoint where
  all := [.hostBoot, .appWire, .turn, .reference, .toolRead, .toolWrite, .provider, .localAgent,
          .app, .mcp, .skill, .agent]
  complete := by intro w; cases w <;> simp

instance : FiniteDomain InputKind where
  all := (FiniteDomain.all (α := Waypoint)).map InputKind.exact ++
         [.appId, .mcpName, .skillName, .agentName, .unknown]
  complete := by
    intro k
    cases k with
    | exact w => exact List.mem_append_left _ (List.mem_map.mpr ⟨w, FiniteDomain.complete w, rfl⟩)
    | appId | mcpName | skillName | agentName | unknown => simp

instance : FiniteDomain Receipt where
  all := [.ok, .unknown, .failed]
  complete := by intro r; cases r <;> simp

instance : FiniteDomain SlotEvent where
  all := [.observeOk, .observeUnknown, .observeFail, .expire]
  complete := by intro e; cases e <;> simp

def waypointName : Waypoint → String
  | .hostBoot => "host_boot"
  | .appWire => "app_wire"
  | .turn => "turn"
  | .reference => "reference"
  | .toolRead => "tool_read"
  | .toolWrite => "tool_write"
  | .provider => "provider"
  | .localAgent => "local_agent"
  | .app => "app"
  | .mcp => "mcp"
  | .skill => "skill"
  | .agent => "agent"

def inputKindFields : InputKind → String × String
  | .exact w => ("exact", waypointName w)
  | .appId => ("appId", "third.party.app")
  | .mcpName => ("mcpName", "custom-mcp")
  | .skillName => ("skillName", "user-skill")
  | .agentName => ("agentName", "custom-agent")
  | .unknown => ("unknown", "not_in_vocab")

def receiptName : Receipt → String
  | .ok => "ok"
  | .unknown => "unknown"
  | .failed => "failed"

def eventName : SlotEvent → String
  | .observeOk => "observeOk"
  | .observeUnknown => "observeUnknown"
  | .observeFail => "observeFail"
  | .expire => "expire"

def slotText (s : Slot) : String :=
  receiptName s.mark ++ "/" ++ boolJson s.settled

def normalizeVectors : List String :=
  exhaustiveVectors (α := InputKind) fun k =>
    let (kind, raw) := inputKindFields k
    let out := match normalizeWaypoint k with
      | some w => strJson (waypointName w)
      | none => "null"
    vec "normalize" (kind ++ "-" ++ raw)
      [("kind", strJson kind), ("value", strJson raw)]
      out

example : normalizeVectors.length = exhaustiveCard InputKind := exhaustiveVectors_length _

def stepVectors : List String :=
  exhaustiveVectors (α := (Receipt × Bool) × SlotEvent) fun ((m, settled), ev) =>
    let before : Slot := ⟨m, settled⟩
    let after := stepSlot before ev
    vec "step" (String.intercalate "-" [receiptName m, boolJson settled, eventName ev])
      [("mark", strJson (receiptName m)), ("settled", boolJson settled), ("event", strJson (eventName ev))]
      (strJson (slotText after))

example : stepVectors.length = exhaustiveCard ((Receipt × Bool) × SlotEvent) := exhaustiveVectors_length _

def combineVectors : List String :=
  exhaustiveVectors (α := Receipt × Receipt) fun (a, b) =>
    vec "combine" (receiptName a ++ "-" ++ receiptName b)
      [("left", strJson (receiptName a)), ("right", strJson (receiptName b))]
      (strJson (receiptName (combineReceipt a b)))

example : combineVectors.length = exhaustiveCard (Receipt × Receipt) := exhaustiveVectors_length _

def persistVectors : List String :=
  exhaustiveVectors (α := Bool × Bool) fun (paused, full) =>
    vec "persist" (boolJson paused ++ "-" ++ boolJson full)
      [("storagePaused", boolJson paused), ("diskFull", boolJson full)]
      (boolJson (shouldPersist paused full))

example : persistVectors.length = exhaustiveCard (Bool × Bool) := exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "rearview-vectors.json"
    vectors := normalizeVectors ++ stepVectors ++ combineVectors ++ persistVectors }

end Formal.Rearview
