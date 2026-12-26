import Formal.TurnSteering
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.TurnSteering

instance : FiniteDomain ExecutorKind where
  all := [.longe, .liupei, .localAgent]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain SeenSteer where
  all := [.missing, .same, .conflict]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain SteerSlot where
  all := [.idle, .accepted, .running, .waitingPlanConfirm, .waitingActionApproval,
          .waitingDocApproval, .waitingQuestion, .stopping, .terminal]
  complete := by intro x; cases x <;> simp

def executorName : ExecutorKind → String
  | .longe => "longe"
  | .liupei => "liupei"
  | .localAgent => "localAgent"

def phaseName : TurnPhase → String
  | .idle => "idle"
  | .accepted => "accepted"
  | .running => "running"
  | .waiting => "waiting"
  | .stopping => "stopping"
  | .completed => "completed"
  | .declined => "declined"
  | .failed => "failed"
  | .stopped => "stopped"
  | .interrupted => "interrupted"

def waitName : WaitKind → String
  | .none => "none"
  | .planConfirm => "planConfirm"
  | .actionApproval => "actionApproval"
  | .docApproval => "docApproval"
  | .question => "question"

def slotName : SteerSlot → String
  | .idle => "idle"
  | .accepted => "accepted"
  | .running => "running"
  | .waitingPlanConfirm => "waitingPlanConfirm"
  | .waitingActionApproval => "waitingActionApproval"
  | .waitingDocApproval => "waitingDocApproval"
  | .waitingQuestion => "waitingQuestion"
  | .stopping => "stopping"
  | .terminal => "terminal"

def seenName : SeenSteer → String
  | .missing => "missing"
  | .same => "same"
  | .conflict => "conflict"

def acceptVerdictName : AcceptVerdict → String
  | .accepted => "accepted"
  | .replayed => "replayed"
  | .conflict => "conflict"
  | .unsupportedExecutor => "unsupportedExecutor"
  | .waitingPlanConfirm => "waitingPlanConfirm"
  | .waitingDecision => "waitingDecision"
  | .notRunning => "notRunning"
  | .stale => "stale"
  | .queueFull => "queueFull"

def deliverDecisionName : DeliverDecision → String
  | .deliver => "deliver"
  | .empty => "empty"
  | .unsafeBoundary => "unsafeBoundary"
  | .staleEgress => "staleEgress"

def decideAcceptVectors : List String :=
  exhaustiveVectors (α := ((SeenSteer × ExecutorKind) × SteerSlot) × (Bool × Bool)) fun
    (((seen, exec), slot), (validBinding, queueFull)) =>
      let res := decideAccept seen exec slot validBinding queueFull
      vec "decideAccept"
        (String.intercalate "-" [seenName seen, executorName exec, slotName slot,
          boolJson validBinding, boolJson queueFull])
        [("seen", strJson (seenName seen)),
         ("executor", strJson (executorName exec)),
         ("slot", strJson (slotName slot)),
         ("validBinding", boolJson validBinding),
         ("queueFull", boolJson queueFull)]
        (strJson (acceptVerdictName res))

example : decideAcceptVectors.length =
    exhaustiveCard (((SeenSteer × ExecutorKind) × SteerSlot) × (Bool × Bool)) :=
  exhaustiveVectors_length _

def safeBoundaryVectors : List String :=
  exhaustiveVectors (α := (SteerSlot × (Bool × Bool)) × ((Bool × Bool) × Bool)) fun
    ((slot, (tb, npa)), ((nai, ns), nwp)) =>
      let b : BoundaryFacts := ⟨tb, npa, nai, ns, nwp⟩
      vec "isSafeBoundary"
        (String.intercalate "-" [slotName slot, boolJson tb, boolJson npa,
          boolJson nai, boolJson ns, boolJson nwp])
        [("slot", strJson (slotName slot)),
         ("toolsBalanced", boolJson tb),
         ("noPendingApproval", boolJson npa),
         ("noActiveIssuing", boolJson nai),
         ("notStreaming", boolJson ns),
         ("notWaitingPlan", boolJson nwp)]
        (boolJson (isSafeBoundary slot b))

example : safeBoundaryVectors.length =
    exhaustiveCard ((SteerSlot × (Bool × Bool)) × ((Bool × Bool) × Bool)) :=
  exhaustiveVectors_length _

def decideDeliverVectors : List String :=
  exhaustiveVectors (α := (Bool × Bool) × Bool) fun
    ((hasQueued, safeBoundary), validEgress) =>
      vec "decideDeliver"
        (String.intercalate "-" [boolJson hasQueued, boolJson safeBoundary, boolJson validEgress])
        [("hasQueued", boolJson hasQueued),
         ("safeBoundary", boolJson safeBoundary),
         ("validEgress", boolJson validEgress)]
        (strJson (deliverDecisionName (decideDeliver hasQueued safeBoundary validEgress)))

example : decideDeliverVectors.length = exhaustiveCard ((Bool × Bool) × Bool) :=
  exhaustiveVectors_length _

def boundaryJson (b : BoundaryFacts) : String :=
  "{" ++ String.intercalate ","
    [ "\"toolsBalanced\":" ++ boolJson b.toolsBalanced
    , "\"noPendingApproval\":" ++ boolJson b.noPendingApproval
    , "\"noActiveIssuing\":" ++ boolJson b.noActiveIssuing
    , "\"notStreaming\":" ++ boolJson b.notStreaming
    , "\"notWaitingPlan\":" ++ boolJson b.notWaitingPlan ] ++ "}"

def eventJson : SteerEvent → String
  | .accept req vb =>
      "{\"kind\":\"accept\",\"requestId\":" ++ natJson req.requestId ++
      ",\"fingerprint\":" ++ natJson req.fingerprint ++
      ",\"validBinding\":" ++ boolJson vb ++ "}"
  | .deliver b st ve =>
      "{\"kind\":\"deliver\",\"boundary\":" ++ boundaryJson b ++
      ",\"step\":" ++ natJson st ++
      ",\"validEgress\":" ++ boolJson ve ++ "}"
  | .setPhase p w =>
      "{\"kind\":\"setPhase\",\"phase\":" ++ strJson (phaseName p) ++
      ",\"wait\":" ++ strJson (waitName w) ++ "}"
  | .terminate tp =>
      "{\"kind\":\"terminate\",\"phase\":" ++ strJson (phaseName tp) ++ "}"

def authorityJson (a : Authority) : String :=
  "{" ++ String.intercalate ","
    [ "\"accessMode\":" ++ natJson a.accessMode
    , "\"approvedGrants\":" ++ natJson a.approvedGrants
    , "\"modelId\":" ++ natJson a.modelId
    , "\"destinationId\":" ++ natJson a.destinationId ] ++ "}"

def deliveredItemJson (item : SteerInput × Nat) : String :=
  "{\"requestId\":" ++ natJson item.1.requestId ++ ",\"step\":" ++ natJson item.2 ++ "}"

def stateSummaryJson (s : TurnState) : String :=
  "{" ++ String.intercalate ","
    [ "\"phase\":" ++ strJson (phaseName s.phase)
    , "\"wait\":" ++ strJson (waitName s.wait)
    , "\"authority\":" ++ authorityJson s.authority
    , "\"queue\":" ++ listJson (fun e => natJson e.requestId) s.queue
    , "\"delivered\":" ++ listJson deliveredItemJson s.delivered
    , "\"notDelivered\":" ++ listJson (fun e => natJson e.requestId) s.notDelivered
    , "\"newTurnsStarted\":" ++ natJson s.newTurnsStarted ] ++ "}"

def safeB : BoundaryFacts := ⟨true, true, true, true, true⟩
def openToolsB : BoundaryFacts := ⟨false, true, true, true, true⟩
def streamingB : BoundaryFacts := ⟨true, true, true, false, true⟩
def pendingApprovalB : BoundaryFacts := ⟨true, false, true, true, true⟩
def issuingB : BoundaryFacts := ⟨true, true, false, true, true⟩
def planConfirmB : BoundaryFacts := ⟨true, true, true, true, false⟩

def baseAuth : Authority := ⟨1, 0, 7, 3⟩

def traceCase (name : String) (exec : ExecutorKind) (es : List SteerEvent) : String :=
  let initial := initTurn exec baseAuth
  let final := run initial es
  vec "trace" name
    [("executor", strJson (executorName exec)),
     ("authority", authorityJson baseAuth),
     ("events", listJson eventJson es)]
    (stateSummaryJson final)

def traceVectors : List String :=
  [ traceCase "deliver_after_tool_closes" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .deliver openToolsB 2 true
      , .deliver safeB 2 true
      , .terminate .completed ]
  , traceCase "deliver_after_stream_finishes" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .deliver streamingB 2 true
      , .deliver safeB 2 true
      , .terminate .completed ]
  , traceCase "merge_fifo_order" .longe
      [ .setPhase .running .none
      , .accept ⟨10, 201⟩ true
      , .accept ⟨20, 202⟩ true
      , .accept ⟨30, 203⟩ true
      , .deliver safeB 2 true
      , .terminate .completed ]
  , traceCase "action_approval_queues_without_escalating" .longe
      [ .setPhase .running .none
      , .setPhase .waiting .actionApproval
      , .accept ⟨1, 101⟩ true
      , .deliver pendingApprovalB 2 true
      , .deliver safeB 2 true
      , .setPhase .running .none
      , .deliver safeB 2 true
      , .terminate .completed ]
  , traceCase "plan_confirm_rejects_steer" .longe
      [ .setPhase .running .none
      , .setPhase .waiting .planConfirm
      , .accept ⟨1, 101⟩ true
      , .deliver planConfirmB 2 true
      , .terminate .declined ]
  , traceCase "doc_approval_and_question_reject_steer" .longe
      [ .setPhase .running .none
      , .setPhase .waiting .docApproval
      , .accept ⟨1, 101⟩ true
      , .setPhase .waiting .question
      , .accept ⟨2, 102⟩ true
      , .terminate .completed ]
  , traceCase "local_agent_and_liupei_rejected" .localAgent
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .terminate .completed ]
  , traceCase "liupei_rejected" .liupei
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .terminate .completed ]
  , traceCase "idempotent_replay_and_conflict" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .accept ⟨1, 101⟩ true
      , .accept ⟨1, 999⟩ true
      , .deliver safeB 2 true
      , .accept ⟨1, 101⟩ true
      , .accept ⟨1, 999⟩ true
      , .terminate .completed ]
  , traceCase "bounded_queue_four_then_refill" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 11⟩ true
      , .accept ⟨2, 12⟩ true
      , .accept ⟨3, 13⟩ true
      , .accept ⟨4, 14⟩ true
      , .accept ⟨5, 15⟩ true
      , .deliver safeB 2 true
      , .accept ⟨5, 15⟩ true
      , .deliver safeB 3 true
      , .terminate .completed ]
  , traceCase "stop_returns_all_queued_to_draft" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .accept ⟨2, 102⟩ true
      , .setPhase .stopping .none
      , .accept ⟨3, 103⟩ true
      , .terminate .stopped ]
  , traceCase "fail_returns_remaining_keeps_delivered" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .deliver safeB 2 true
      , .accept ⟨2, 102⟩ true
      , .accept ⟨3, 103⟩ true
      , .terminate .failed ]
  , traceCase "complete_before_boundary_returns_draft" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .deliver issuingB 2 true
      , .terminate .completed ]
  , traceCase "interrupt_crash_recovery_returns_draft" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .terminate .interrupted ]
  , traceCase "stale_egress_blocks_delivery_until_stop" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ true
      , .deliver safeB 2 false
      , .terminate .stopped ]
  , traceCase "stale_binding_rejected" .longe
      [ .setPhase .running .none
      , .accept ⟨1, 101⟩ false
      , .terminate .completed ] ]

def vectorFile : VectorFile :=
  { fileName := "turn-steering-vectors.json"
    vectors := decideAcceptVectors ++ safeBoundaryVectors ++ decideDeliverVectors ++ traceVectors }

end Formal.TurnSteering
